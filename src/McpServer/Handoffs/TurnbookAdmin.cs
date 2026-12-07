using System.Security.Cryptography;
using System.Text;
using McpServer.Workspaces;
using Npgsql;
using static McpServer.Handoffs.TurnbookStore;

namespace McpServer.Handoffs;

internal sealed class TurnbookAdmin(NpgsqlDataSource db, IConfiguration env, WorkspaceConfig config)
{
    private const string Cookie = "turnbook.operator";
    private CookieOptions Options => new() { HttpOnly = true, Secure = config.PublicBaseUrl.StartsWith("https://"),
        SameSite = SameSiteMode.Strict, Path = "/api/turnbook/admin", MaxAge = TimeSpan.FromHours(4) };
    private string? Password => env["TURNBOOK_ADMIN_PASSWORD"] is { Length: >= 32 and <= 128 } value ? value : null;

    // Rotating the environment secret invalidates every issued operator session.
    private byte[] Digest(string token) => HMACSHA256.HashData(Encoding.UTF8.GetBytes(Password!), Encoding.UTF8.GetBytes(token));

    internal static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/admin");
        admin.MapPost("/login", (HttpContext ctx, AdminLogin input, TurnbookAdmin service) =>
            service.Login(ctx, input)).RequireRateLimiting("turnbook-auth");
        var secured = admin.MapGroup("").RequireRateLimiting("turnbook-requests");
        secured.AddEndpointFilter(async (call, next) =>
        {
            var service = call.HttpContext.RequestServices.GetRequiredService<TurnbookAdmin>();
            if (!await service.SignedIn(call.HttpContext)) return Results.Unauthorized();
            return await next(call);
        });
        secured.MapGet("/overview", (int? page, TurnbookAdmin service, CancellationToken ct) => service.Overview(page ?? 0, ct));
        secured.MapGet("/boards/{id:guid}", async (Guid id, TurnbookAdmin service, TurnbookStore store, CancellationToken ct) =>
            await store.Get(id, await service.Owner(id, ct), ct));
        secured.MapGet("/boards/{id:guid}/history/{receipt:guid}", async (Guid id, Guid receipt, TurnbookAdmin service, TurnbookStore store, CancellationToken ct) =>
            await store.History(id, receipt, await service.Owner(id, ct), ct));
        secured.MapPost("/users/{handle}/sign-out", async (string handle, TurnbookAdmin service, CancellationToken ct) =>
        {
            await using var cmd = service.Source.CreateCommand("DELETE FROM tb_sessions WHERE handle=$1");
            cmd.Parameters.AddWithValue(handle);
            return Results.Ok(new { revoked = await cmd.ExecuteNonQueryAsync(ct) });
        });
        secured.MapPost("/logout", (HttpContext ctx, TurnbookAdmin service) => service.Logout(ctx));
    }

    private NpgsqlDataSource Source => db;
    private sealed record AdminLogin(string Username, string Password);

    private async Task<IResult> Login(HttpContext ctx, AdminLogin input)
    {
        if (Password is not string secret || input.Username != "admin" || input.Password is not { Length: >= 32 and <= 128 } ||
            !CryptographicOperations.FixedTimeEquals(WorkspaceConfig.Hash(secret), WorkspaceConfig.Hash(input.Password)))
            return Results.Unauthorized();
        var token = WorkspaceConfig.NewKey();
        await using var c = await db.OpenConnectionAsync(ctx.RequestAborted);
        await using var tx = await c.BeginTransactionAsync(ctx.RequestAborted);
        await using var clean = Sql(c, "DELETE FROM tb_admin_sessions WHERE expires<=now()");
        await clean.ExecuteNonQueryAsync(ctx.RequestAborted);
        await using var issue = Sql(c, "INSERT INTO tb_admin_sessions VALUES($1,now()+interval '4 hours')", Digest(token));
        await issue.ExecuteNonQueryAsync(ctx.RequestAborted);
        await tx.CommitAsync(ctx.RequestAborted);
        ctx.Response.Cookies.Append(Cookie, token, Options);
        return Results.NoContent();
    }

    private async Task<bool> SignedIn(HttpContext ctx)
    {
        if (Password == null || ctx.Request.Cookies[Cookie] is not { Length: 64 } token) return false;
        await using var c = await db.OpenConnectionAsync(ctx.RequestAborted);
        await using var cmd = Sql(c, "SELECT 1 FROM tb_admin_sessions WHERE digest=$1 AND expires>now()", Digest(token));
        return await cmd.ExecuteScalarAsync(ctx.RequestAborted) != null;
    }

    private async Task<IResult> Logout(HttpContext ctx)
    {
        await using var c = await db.OpenConnectionAsync(ctx.RequestAborted);
        await using var cmd = Sql(c, "DELETE FROM tb_admin_sessions WHERE digest=$1", Digest(ctx.Request.Cookies[Cookie]!));
        await cmd.ExecuteNonQueryAsync(ctx.RequestAborted);
        ctx.Response.Cookies.Delete(Cookie, Options);
        return Results.NoContent();
    }

    private async Task<string> Owner(Guid board, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var cmd = Sql(c, "SELECT owner FROM tb_boards WHERE id=$1", board);
        return await cmd.ExecuteScalarAsync(ct) as string ?? throw new WorkspaceError(404, "Board not found.");
    }

    private async Task<object> Overview(int page, CancellationToken ct)
    {
        if (page is < 0 or > 1000000) throw new WorkspaceError(400, "Invalid page.");
        const int pageSize = 50;
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await using var cmd = Sql(c, """
            SELECT (SELECT count(*) FROM tb_users), (SELECT count(*) FROM tb_teams), count(*),
                count(*) FILTER (WHERE state->'pending'->>'from' IS NOT NULL) FROM tb_boards
            """);
        long users, teams, boardCount, pending;
        await using (var row = await cmd.ExecuteReaderAsync(ct))
        {
            await row.ReadAsync(ct);
            (users, teams, boardCount, pending) = (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3));
        }
        await using var boards = Sql(c, """
            SELECT b.id,t.name,b.state->>'name',b.owner FROM tb_boards b JOIN tb_teams t ON t.id=b.team_id
            ORDER BY t.name,t.id,b.state->>'name',b.id LIMIT $1 OFFSET $2
            """, pageSize, page * pageSize);
        var directory = new List<object>();
        await using (var row = await boards.ExecuteReaderAsync(ct))
            while (await row.ReadAsync(ct))
                directory.Add(new { id = row.GetGuid(0), team = row.GetString(1), name = row.GetString(2), owner = row.GetString(3) });
        await using var people = Sql(c, "SELECT handle FROM tb_users ORDER BY handle LIMIT $1 OFFSET $2", pageSize, page * pageSize);
        var handles = new List<string>();
        await using (var row = await people.ExecuteReaderAsync(ct))
            while (await row.ReadAsync(ct)) handles.Add(row.GetString(0));
        await tx.CommitAsync(ct);
        return new { users, teams, boardCount, pending, directory, handles, hasNext = (page + 1) * pageSize < Math.Max(users, boardCount) };
    }
}
