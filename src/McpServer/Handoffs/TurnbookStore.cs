using System.Text.Json;
using McpServer.Workspaces;
using Npgsql;

namespace McpServer.Handoffs;

internal sealed class TurnbookStore(NpgsqlDataSource db)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static NpgsqlCommand Sql(NpgsqlConnection connection, string query, params object[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = query;
        foreach (var value in values) command.Parameters.AddWithValue(value);
        return command;
    }

    internal static async Task InitializeAsync(NpgsqlDataSource source)
    {
        await using var c = await source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using var cmd = Sql(c, """
            SELECT pg_advisory_xact_lock(19370756);
            CREATE TABLE IF NOT EXISTS tb_users (
                handle text PRIMARY KEY, password_hash text NOT NULL, recovery_hash bytea NOT NULL);
            CREATE TABLE IF NOT EXISTS tb_sessions (
                digest bytea PRIMARY KEY, handle text NOT NULL REFERENCES tb_users, expires timestamptz NOT NULL);
            CREATE INDEX IF NOT EXISTS tb_session_user ON tb_sessions(handle,expires DESC);
            CREATE INDEX IF NOT EXISTS tb_session_expiry ON tb_sessions(expires);
            CREATE TABLE IF NOT EXISTS tb_boards (
                id uuid PRIMARY KEY, owner text NOT NULL REFERENCES tb_users, revision integer NOT NULL DEFAULT 1,
                state jsonb NOT NULL, invite_hash bytea UNIQUE, invite_expires timestamptz);
            CREATE TABLE IF NOT EXISTS tb_teams (
                id uuid PRIMARY KEY, name text NOT NULL, owner text NOT NULL REFERENCES tb_users);
            ALTER TABLE tb_boards ADD COLUMN IF NOT EXISTS team_id uuid REFERENCES tb_teams;
            INSERT INTO tb_teams(id,name,owner)
                SELECT id,state->>'name',owner FROM tb_boards WHERE team_id IS NULL ON CONFLICT DO NOTHING;
            UPDATE tb_boards SET team_id=id WHERE team_id IS NULL;
            ALTER TABLE tb_boards ALTER COLUMN team_id SET NOT NULL;
            CREATE INDEX IF NOT EXISTS tb_team_boards ON tb_boards(team_id);
            CREATE TABLE IF NOT EXISTS tb_admin_sessions (digest bytea PRIMARY KEY, expires timestamptz NOT NULL);
            CREATE TABLE IF NOT EXISTS tb_members (
                board uuid REFERENCES tb_boards ON DELETE CASCADE, handle text REFERENCES tb_users,
                PRIMARY KEY(board,handle));
            CREATE INDEX IF NOT EXISTS tb_member_boards ON tb_members(handle);
            CREATE TABLE IF NOT EXISTS tb_team_members (
                team uuid NOT NULL REFERENCES tb_teams ON DELETE CASCADE, handle text NOT NULL REFERENCES tb_users,
                PRIMARY KEY(team,handle));
            CREATE INDEX IF NOT EXISTS tb_team_member_teams ON tb_team_members(handle);
            INSERT INTO tb_team_members SELECT DISTINCT b.team_id,m.handle FROM tb_members m JOIN tb_boards b ON b.id=m.board
                ON CONFLICT DO NOTHING;
            CREATE TABLE IF NOT EXISTS tb_invitations (
                id uuid PRIMARY KEY, team uuid NOT NULL REFERENCES tb_teams ON DELETE CASCADE,
                board uuid REFERENCES tb_boards ON DELETE CASCADE, sender text NOT NULL REFERENCES tb_users,
                recipient text NOT NULL REFERENCES tb_users, expires timestamptz NOT NULL,
                UNIQUE NULLS NOT DISTINCT(team,board,recipient));
            CREATE INDEX IF NOT EXISTS tb_invitation_inbox ON tb_invitations(recipient,expires);
            CREATE TABLE IF NOT EXISTS tb_history (
                board uuid REFERENCES tb_boards ON DELETE CASCADE, id uuid NOT NULL, closed timestamptz NOT NULL,
                receipt jsonb NOT NULL, PRIMARY KEY(board,id));
            CREATE INDEX IF NOT EXISTS tb_history_latest ON tb_history(board,closed DESC);
            CREATE TABLE IF NOT EXISTS tb_ai_usage (
                day date NOT NULL, bucket text NOT NULL, calls integer NOT NULL, PRIMARY KEY(day,bucket));
            """);
        await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    public async Task<Guid> Create(string user, string name, Guid? teamId, string? teamName, CancellationToken ct)
    {
        var board = new Board { Name = Board.Field(name, 64, "Board name"), Lead = user };
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using var guard = Sql(c, "SELECT handle FROM tb_users WHERE handle=$1 FOR UPDATE", user);
        await guard.ExecuteScalarAsync(ct);
        await using var count = Sql(c, "SELECT count(*) FROM tb_boards WHERE owner=$1", user);
        if ((long)(await count.ExecuteScalarAsync(ct))! >= 20) throw new WorkspaceError(409, "You already own 20 boards.");
        if (teamId is null)
        {
            teamId = Guid.NewGuid();
            await using var team = Sql(c, "INSERT INTO tb_teams VALUES($1,$2,$3)", teamId.Value,
                Board.Field(teamName ?? board.Name, 64, "Team name"), user);
            await team.ExecuteNonQueryAsync(ct);
            await using var membership = Sql(c, "INSERT INTO tb_team_members VALUES($1,$2)", teamId.Value, user);
            await membership.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var team = Sql(c, "SELECT id FROM tb_teams WHERE id=$1 AND owner=$2", teamId.Value, user);
            if (await team.ExecuteScalarAsync(ct) is null) throw new WorkspaceError(404, "Team not found.");
        }
        var id = Guid.NewGuid();
        await using var create = Sql(c, "INSERT INTO tb_boards(id,owner,state,team_id) VALUES($1,$2,$3::jsonb,$4)", id, user, JsonSerializer.Serialize(board, Json), teamId.Value);
        await create.ExecuteNonQueryAsync(ct);
        await using var member = Sql(c, "INSERT INTO tb_members VALUES($1,$2)", id, user);
        await member.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task<object> Home(string user, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var teams = new List<object>();
        await using var roster = Sql(c, """
            SELECT t.id,t.name,t.owner FROM tb_team_members m JOIN tb_teams t ON t.id=m.team
            WHERE m.handle=$1 ORDER BY lower(t.name),t.id
            """, user);
        await using (var rows = await roster.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct))
                teams.Add(new { id = rows.GetGuid(0), name = rows.GetString(1), canManage = rows.GetString(2) == user });

        var boards = new List<object>();
        await using var cmd = Sql(c, """
            SELECT b.id,b.state->>'name',b.team_id,b.state->>'lead',b.state->'pending'->>'from',b.state->'pending'->>'to'
            FROM tb_members m JOIN tb_boards b ON b.id=m.board WHERE m.handle=$1 ORDER BY lower(b.state->>'name'),b.id
            """, user);
        await using (var rows = await cmd.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct))
            {
                var from = rows.IsDBNull(4) ? null : rows.GetString(4);
                var to = rows.IsDBNull(5) ? null : rows.GetString(5);
                boards.Add(new { id = rows.GetGuid(0), name = rows.GetString(1), teamId = rows.GetGuid(2), lead = rows.GetString(3),
                    from, to, canPickUp = from != null && from != user && (string.IsNullOrEmpty(to) || to == user) });
            }

        var invitations = new List<object>();
        await using var inbox = Sql(c, """
            SELECT i.id,t.name,b.state->>'name',i.sender FROM tb_invitations i JOIN tb_teams t ON t.id=i.team
            LEFT JOIN tb_boards b ON b.id=i.board WHERE i.recipient=$1 AND i.expires>now() ORDER BY i.expires,i.id
            """, user);
        await using (var rows = await inbox.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct))
                invitations.Add(new { id = rows.GetGuid(0), team = rows.GetString(1),
                    board = rows.IsDBNull(2) ? null : rows.GetString(2), sender = rows.GetString(3) });
        await tx.CommitAsync(ct);
        return new { user, teams, boards, invitations };
    }

    private sealed record View(string Owner, int Revision, Board State, string[] Members);
    private static async Task<View> Load(NpgsqlConnection c, Guid id, string user, bool locked, CancellationToken ct)
    {
        var sql = """
            SELECT b.owner,b.revision,b.state::text,ARRAY(SELECT handle FROM tb_members WHERE board=b.id ORDER BY handle)
            FROM tb_boards b WHERE b.id=$1 AND EXISTS(SELECT FROM tb_members WHERE board=b.id AND handle=$2)
            """;
        await using var cmd = Sql(c, locked ? sql + " FOR UPDATE OF b" : sql, id, user);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) throw Missing();
        return new(rows.GetString(0), rows.GetInt32(1), JsonSerializer.Deserialize<Board>(rows.GetString(2), Json)!, rows.GetFieldValue<string[]>(3));
    }

    public async Task<object> Get(Guid id, string user, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var view = await Load(c, id, user, false, ct);
        await using var cmd = Sql(c, """
            SELECT id,receipt->'packet'->>'from',receipt->>'by',receipt->>'outcome',closed
            FROM tb_history WHERE board=$1 ORDER BY closed DESC,id LIMIT 30
            """, id);
        var history = new List<object>();
        await using (var rows = await cmd.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct))
                history.Add(new { id = rows.GetGuid(0), from = rows.GetString(1), by = rows.GetString(2),
                    outcome = rows.GetString(3), closed = rows.GetDateTime(4) });
        await tx.CommitAsync(ct);
        return new { id, view.Owner, view.Revision, view.State, view.Members, history };
    }

    public async Task<Receipt> History(Guid id, Guid receipt, string user, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var cmd = Sql(c, """
            SELECT receipt::text FROM tb_history h JOIN tb_members m ON m.board=h.board
            WHERE h.board=$1 AND h.id=$2 AND m.handle=$3
            """, id, receipt, user);
        var raw = await cmd.ExecuteScalarAsync(ct) as string ?? throw Missing();
        return JsonSerializer.Deserialize<Receipt>(raw, Json)!;
    }

    public async Task Change(Guid id, string user, int revision, Func<Board,string[],string,Receipt?> edit, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var view = await Load(c, id, user, true, ct);
        if (view.Revision != revision) throw new WorkspaceError(409, "The board changed. Review the latest board and try again.");
        var receipt = edit(view.State, view.Members, view.Owner);
        if (receipt != null)
        {
            await using var log = Sql(c, "INSERT INTO tb_history VALUES($1,$2,$3,$4::jsonb)",
                id, receipt.Packet.Id, receipt.Closed, JsonSerializer.Serialize(receipt, Json));
            await log.ExecuteNonQueryAsync(ct);
        }
        await using var update = Sql(c, "UPDATE tb_boards SET state=$2::jsonb,revision=revision+1 WHERE id=$1",
            id, JsonSerializer.Serialize(view.State, Json));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task RemoveMember(Guid id, string user, int revision, string target, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var view = await Load(c, id, user, true, ct);
        if (view.Owner != user) throw new WorkspaceError(403, "Only the creator can manage board members.");
        if (revision != view.Revision) throw new WorkspaceError(409, "The board changed. Reopen board settings.");
        view.State.Editable();
        if (target == user || !view.Members.Contains(target)) throw new WorkspaceError(400, "Choose another member.");
        await using var remove = Sql(c, "DELETE FROM tb_members WHERE board=$1 AND handle=$2", id, target);
        await remove.ExecuteNonQueryAsync(ct);
        await using var retract = Sql(c, "DELETE FROM tb_invitations WHERE board=$1 AND sender=$2", id, target);
        await retract.ExecuteNonQueryAsync(ct);
        if (view.State.Lead == target) view.State.Lead = user;
        view.State.Items = view.State.Items.Select(i => i.Owner == target ? i with { Owner = "" } : i).ToList();
        await using var save = Sql(c, """
            UPDATE tb_boards SET state=$2::jsonb,revision=revision+1,invite_hash=NULL,invite_expires=NULL WHERE id=$1
            """, id, JsonSerializer.Serialize(view.State, Json));
        await save.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task Delete(Guid id, string user, int revision, string name, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var cmd = Sql(c, "DELETE FROM tb_boards WHERE id=$1 AND owner=$2 AND revision=$3 AND state->>'name'=$4",
            id, user, revision, Board.Field(name, 64, "Board name"));
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new WorkspaceError(409, "Check the board name and refresh your creator session.");
    }

    public async Task ReserveDraft(Guid id, string user, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var view = await Load(c, id, user, true, ct);
        view.State.Editable();
        await using var clean = Sql(c, "DELETE FROM tb_ai_usage WHERE day < (now() AT TIME ZONE 'UTC')::date-1");
        await clean.ExecuteNonQueryAsync(ct);
        foreach (var (bucket, limit) in new[] { ("service", 40), (id.ToString(), 5) })
        {
            await using var charge = Sql(c, """
                INSERT INTO tb_ai_usage VALUES ((now() AT TIME ZONE 'UTC')::date,$1,1)
                ON CONFLICT(day,bucket) DO UPDATE SET calls=tb_ai_usage.calls+1 WHERE tb_ai_usage.calls < $2
                """, bucket, limit);
            if (await charge.ExecuteNonQueryAsync(ct) == 0) throw new WorkspaceError(429, "The daily AI draft allowance is used. You can still add items manually.");
        }
        await tx.CommitAsync(ct);
    }

    private static WorkspaceError Missing() => new(404, "Board or handoff not found.");
}
