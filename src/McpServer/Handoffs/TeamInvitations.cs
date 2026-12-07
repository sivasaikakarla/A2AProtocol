using McpServer.Workspaces;
using Npgsql;
using static McpServer.Handoffs.TurnbookStore;

namespace McpServer.Handoffs;

internal sealed class TeamInvitations(NpgsqlDataSource db)
{
    internal static void Map(RouteGroupBuilder member)
    {
        string User(HttpContext ctx) => (string)ctx.Items["turnbook-user"]!;
        member.MapGet("/teams/{id:guid}/members", (Guid id, HttpContext ctx, TeamInvitations s, CancellationToken ct) =>
            s.Roster(id, User(ctx), ct));
        member.MapGet("/boards/{id:guid}/invitees", (Guid id, HttpContext ctx, TeamInvitations s, CancellationToken ct) =>
            s.BoardChoices(id, User(ctx), ct));
        member.MapPost("/teams/{id:guid}/invitations", async (Guid id, TurnbookApi.Name body, HttpContext ctx, TeamInvitations s, CancellationToken ct) =>
        { await s.Invite(id, false, User(ctx), body.Value, ct); return Results.NoContent(); });
        member.MapPost("/boards/{id:guid}/invitations", async (Guid id, TurnbookApi.Name body, HttpContext ctx, TeamInvitations s, CancellationToken ct) =>
        { await s.Invite(id, true, User(ctx), body.Value, ct); return Results.NoContent(); });
        member.MapPost("/invitations/{id:guid}/accept", (Guid id, HttpContext ctx, TeamInvitations s, CancellationToken ct) =>
            s.Respond(id, User(ctx), true, ct));
        member.MapPost("/invitations/{id:guid}/decline", (Guid id, HttpContext ctx, TeamInvitations s, CancellationToken ct) =>
            s.Respond(id, User(ctx), false, ct));
    }

    private async Task<List<string>> Roster(Guid id, string user, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var cmd = Sql(c, """
            SELECT handle FROM tb_team_members WHERE team=$1 AND EXISTS
                (SELECT FROM tb_team_members WHERE team=$1 AND handle=$2) ORDER BY handle
            """, id, user);
        var handles = new List<string>();
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct)) handles.Add(rows.GetString(0));
        if (handles.Count == 0) throw new WorkspaceError(404, "Team not found.");
        return handles;
    }

    private async Task<object> BoardChoices(Guid board, string user, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var cmd = Sql(c, """
            SELECT t.id,m.handle, EXISTS(SELECT FROM tb_members WHERE board=b.id AND handle=m.handle),
                   EXISTS(SELECT FROM tb_invitations WHERE board=b.id AND recipient=m.handle AND expires>now())
            FROM tb_boards b JOIN tb_teams t ON t.id=b.team_id JOIN tb_team_members m ON m.team=t.id
            WHERE b.id=$1 AND EXISTS(SELECT FROM tb_members WHERE board=b.id AND handle=$2) ORDER BY m.handle
            """, board, user);
        var people = new List<object>();
        Guid? teamId = null;
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            teamId = rows.GetGuid(0);
            people.Add(new { handle = rows.GetString(1), onBoard = rows.GetBoolean(2), pending = rows.GetBoolean(3) });
        }
        if (teamId == null) throw new WorkspaceError(404, "Board not found.");
        return new { teamId, people };
    }

    private async Task Invite(Guid id, bool board, string sender, string value, CancellationToken ct)
    {
        var target = Board.Field(value?.Trim().TrimStart('@'), 32, "Username").ToLowerInvariant();
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var scope = board ? "SELECT team_id FROM tb_boards WHERE id=$1 FOR UPDATE" :
            "SELECT id FROM tb_teams WHERE id=$1 AND owner=$2 FOR UPDATE";
        await using var guard = board ? Sql(c, scope, id) : Sql(c, scope, id, sender);
        if (await guard.ExecuteScalarAsync(ct) is not Guid team) throw new WorkspaceError(404, "Invitation scope not found.");
        if (board)
        {
            await using var member = Sql(c, "SELECT 1 FROM tb_members WHERE board=$1 AND handle=$2", id, sender);
            if (await member.ExecuteScalarAsync(ct) == null) throw new WorkspaceError(404, "Board not found.");
            await using var eligible = Sql(c, """
                SELECT 1 FROM tb_team_members WHERE team=$1 AND handle=$2
                AND NOT EXISTS(SELECT FROM tb_members WHERE board=$3 AND handle=$2)
                """, team, target, id);
            if (await eligible.ExecuteScalarAsync(ct) == null)
                throw new WorkspaceError(400, "Choose a teammate who has joined this team and still needs board access.");
        }
        else
        {
            await using var eligible = Sql(c, """
                SELECT 1 FROM tb_users WHERE handle=$1 AND NOT EXISTS(SELECT FROM tb_team_members WHERE team=$2 AND handle=$1)
                """, target, team);
            if (await eligible.ExecuteScalarAsync(ct) == null)
                throw new WorkspaceError(400, "Enter the username of an existing account that has not joined this team.");
        }
        await using var invite = Sql(c, """
            INSERT INTO tb_invitations(id,team,board,sender,recipient,expires)
            VALUES($1,$2,$3::uuid,$4,$5,now()+interval '2 days')
            ON CONFLICT(team,board,recipient) DO UPDATE SET id=excluded.id,sender=excluded.sender,expires=excluded.expires
            WHERE tb_invitations.expires<=now()
            """, Guid.NewGuid(), team, board ? (object)id : DBNull.Value, sender, target);
        await invite.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<object> Respond(Guid id, string recipient, bool accept, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        Guid team;
        Guid? board;
        await using var find = Sql(c, "SELECT team,board FROM tb_invitations WHERE id=$1 AND recipient=$2 AND expires>now()", id, recipient);
        await using (var row = await find.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) throw Missing();
            team = row.GetGuid(0);
            board = row.IsDBNull(1) ? null : row.GetGuid(1);
        }
        // Use the same lock order as issuing an invitation or removing a board member.
        await using var guard = board.HasValue ? Sql(c, "SELECT id FROM tb_boards WHERE id=$1 FOR UPDATE", board.Value) :
            Sql(c, "SELECT id FROM tb_teams WHERE id=$1 FOR UPDATE", team);
        if (await guard.ExecuteScalarAsync(ct) == null) throw Missing();
        await using var consume = Sql(c, "DELETE FROM tb_invitations WHERE id=$1 AND recipient=$2 AND expires>now() RETURNING sender", id, recipient);
        if (await consume.ExecuteScalarAsync(ct) is not string sender) throw Missing();
        if (accept && board.HasValue)
        {
            await using var join = Sql(c, """
                INSERT INTO tb_members(board,handle) SELECT $1,$2
                WHERE EXISTS(SELECT FROM tb_team_members WHERE team=$3 AND handle=$2)
                AND EXISTS(SELECT FROM tb_members WHERE board=$1 AND handle=$4) ON CONFLICT DO NOTHING
                """, board.Value, recipient, team, sender);
            if (await join.ExecuteNonQueryAsync(ct) == 0) throw Missing();
            await using var bump = Sql(c, "UPDATE tb_boards SET revision=revision+1 WHERE id=$1", board.Value);
            await bump.ExecuteNonQueryAsync(ct);
        }
        else if (accept)
        {
            await using var join = Sql(c, "INSERT INTO tb_team_members VALUES($1,$2) ON CONFLICT DO NOTHING", team, recipient);
            await join.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new { teamId = team, boardId = board };
    }

    private static WorkspaceError Missing() => new(404, "This invitation is no longer available.");
}
