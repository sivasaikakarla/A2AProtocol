using Npgsql;
using NpgsqlTypes;
using Pgvector;

namespace McpServer.Workspaces;

internal sealed class WorkspaceStore(NpgsqlDataSource db)
{
    public static async Task InitializeAsync(string connection)
    {
        await using var direct = new NpgsqlConnection(connection);
        await direct.OpenAsync();
        await using var tx = await direct.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(19370755);
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TABLE IF NOT EXISTS ws_spaces (
                id uuid PRIMARY KEY, owner_hash bytea NOT NULL, reader_hash bytea NOT NULL);
            CREATE TABLE IF NOT EXISTS ws_documents (
                id uuid PRIMARY KEY, workspace uuid NOT NULL REFERENCES ws_spaces ON DELETE CASCADE,
                name text NOT NULL, digest bytea NOT NULL, passages integer NOT NULL,
                UNIQUE(workspace, digest));
            CREATE TABLE IF NOT EXISTS ws_passages (
                document uuid NOT NULL REFERENCES ws_documents ON DELETE CASCADE,
                page integer NOT NULL, ordinal integer NOT NULL, body text NOT NULL,
                model text, embedding vector(1024), PRIMARY KEY(document, ordinal));
            CREATE INDEX IF NOT EXISTS ws_passage_words ON ws_passages USING gin(to_tsvector('english',body));
            """, direct, tx);
        await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    public async Task<Guid> CreateAsync(string owner, string reader, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await using var cmd = db.CreateCommand("INSERT INTO ws_spaces VALUES ($1,$2,$3)");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(WorkspaceConfig.Hash(owner));
        cmd.Parameters.AddWithValue(WorkspaceConfig.Hash(reader));
        await cmd.ExecuteNonQueryAsync(ct);
        return id;
    }

    public async Task<bool> AuthorizeAsync(Guid id, string key, Access level, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT EXISTS(SELECT FROM ws_spaces WHERE id=$1 AND
                (owner_hash=$2 OR ($3 AND reader_hash=$2)))
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(WorkspaceConfig.Hash(key));
        cmd.Parameters.AddWithValue(level == Access.Read);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<string> RotateReaderAsync(Guid id, CancellationToken ct)
    {
        var key = WorkspaceConfig.NewKey();
        await using var cmd = db.CreateCommand("UPDATE ws_spaces SET reader_hash=$2 WHERE id=$1");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(WorkspaceConfig.Hash(key));
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw Missing();
        return key;
    }

    public async Task<List<IndexDocument>> DocumentsAsync(Guid id, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("SELECT id,name,passages FROM ws_documents WHERE workspace=$1 ORDER BY name,id");
        cmd.Parameters.AddWithValue(id);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        var docs = new List<IndexDocument>();
        while (await rows.ReadAsync(ct)) docs.Add(ReadDocument(rows));
        return docs;
    }

    public async Task DeleteAsync(Guid id, Guid? document, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(document.HasValue
            ? "DELETE FROM ws_documents WHERE workspace=$1 AND id=$2"
            : "DELETE FROM ws_spaces WHERE id=$1");
        cmd.Parameters.AddWithValue(id);
        if (document.HasValue) cmd.Parameters.AddWithValue(document.Value);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw Missing();
    }

    public async Task<IndexDocument?> ExistingAsync(Guid id, byte[] digest, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("SELECT id,name,passages FROM ws_documents WHERE workspace=$1 AND digest=$2");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(digest);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct) ? ReadDocument(rows) : null;
    }

    public async Task<(IndexDocument Document, bool Created)> SaveAsync(Guid id, string name, byte[] digest,
        List<Passage> passages, string? model, float[][]? vectors, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // Serialize the quota check and duplicate detection only during the short write transaction.
        await using var guard = new NpgsqlCommand("SELECT id FROM ws_spaces WHERE id=$1 FOR UPDATE", conn, tx);
        guard.Parameters.AddWithValue(id);
        if (await guard.ExecuteScalarAsync(ct) == null) throw Missing();
        await using var quota = new NpgsqlCommand("SELECT count(*) FROM ws_documents WHERE workspace=$1", conn, tx);
        quota.Parameters.AddWithValue(id);
        var count = (long)(await quota.ExecuteScalarAsync(ct))!;
        var doc = new IndexDocument(Guid.NewGuid(), name, passages.Count);
        await using var add = new NpgsqlCommand("""
            INSERT INTO ws_documents(id,workspace,name,digest,passages) VALUES($1,$2,$3,$4,$5)
            ON CONFLICT(workspace,digest) DO UPDATE SET digest=excluded.digest
            RETURNING id,name,passages
            """, conn, tx);
        add.Parameters.AddWithValue(doc.Id);
        add.Parameters.AddWithValue(id);
        add.Parameters.AddWithValue(name);
        add.Parameters.AddWithValue(digest);
        add.Parameters.AddWithValue(passages.Count);
        await using (var rows = await add.ExecuteReaderAsync(ct))
        {
            await rows.ReadAsync(ct);
            var stored = ReadDocument(rows);
            if (stored.Id != doc.Id) return (stored, false);
        }
        if (count >= 100) throw new WorkspaceError(409, "This workspace already contains 100 documents.");
        using var batch = new NpgsqlBatch(conn, tx);
        for (var i = 0; i < passages.Count; i++)
        {
            var passage = passages[i];
            var insert = new NpgsqlBatchCommand("INSERT INTO ws_passages VALUES ($1,$2,$3,$4,$5,$6)");
            insert.Parameters.AddWithValue(doc.Id);
            insert.Parameters.AddWithValue(passage.Page);
            insert.Parameters.AddWithValue(passage.Number);
            insert.Parameters.AddWithValue(passage.Text);
            insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)model ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter { DataTypeName = "vector", Value = vectors == null ? DBNull.Value : new Vector(vectors[i]) });
            batch.BatchCommands.Add(insert);
        }
        await batch.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return (doc, true);
    }

    public async Task<List<Source>> SearchAsync(Guid id, string question, string? model, float[]? vector, CancellationToken ct)
    {
        // Reciprocal rank fusion lets exact identifiers and semantic matches contribute independently.
        await using var cmd = db.CreateCommand("""
            WITH corpus AS NOT MATERIALIZED (
                SELECT p.*, d.name FROM ws_documents d JOIN ws_passages p ON p.document=d.id WHERE d.workspace=$1
            ), terms AS (
                SELECT replace(plainto_tsquery('english',$2)::text,' & ',' | ')::tsquery AS q
            ), lexical AS (
                SELECT document,ordinal,ts_rank_cd(to_tsvector('english',body),q) AS rank
                FROM corpus,terms WHERE to_tsvector('english',body) @@ q
                ORDER BY rank DESC,document,ordinal LIMIT 20
            ), semantic AS (
                SELECT document,ordinal,embedding <=> $3 AS distance
                FROM corpus WHERE model=$4 AND embedding IS NOT NULL AND $3 IS NOT NULL
                ORDER BY distance,document,ordinal LIMIT 20
            ), ranks AS (
                SELECT document,ordinal,row_number() OVER (ORDER BY rank DESC,document,ordinal) AS pos FROM lexical
                UNION ALL
                SELECT document,ordinal,row_number() OVER (ORDER BY distance,document,ordinal) AS pos FROM semantic
            ), best AS (
                SELECT document,ordinal,sum(1.0/(60+pos)) AS score FROM ranks
                GROUP BY document,ordinal ORDER BY score DESC,document,ordinal LIMIT 6
            )
            SELECT c.document,c.name,c.page,c.ordinal,c.body FROM best JOIN corpus c USING(document,ordinal)
            ORDER BY best.score DESC,c.document,c.ordinal
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(question);
        cmd.Parameters.Add(new NpgsqlParameter { DataTypeName = "vector", Value = vector == null ? DBNull.Value : new Vector(vector) });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)model ?? DBNull.Value });
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        var sources = new List<Source>();
        while (await rows.ReadAsync(ct))
            sources.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetInt32(2), rows.GetInt32(3), rows.GetString(4)));
        return sources;
    }

    private static IndexDocument ReadDocument(NpgsqlDataReader row) => new(row.GetGuid(0), row.GetString(1), row.GetInt32(2));
    private static WorkspaceError Missing() => new(404, "Workspace or document was not found.");
}
