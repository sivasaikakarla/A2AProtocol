using McpServer.Workspaces;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using static McpServer.Handoffs.TurnbookStore;

namespace McpServer.Handoffs;

internal sealed class Accounts(NpgsqlDataSource db, WorkspaceConfig config)
{
    private const string Cookie = "turnbook.session";
    private readonly PasswordHasher<string> hasher = new();
    private readonly string dummyHash = new PasswordHasher<string>().HashPassword("", WorkspaceConfig.NewKey());
    private CookieOptions Options => new() { HttpOnly = true, Secure = config.PublicBaseUrl.StartsWith("https://"),
        SameSite = SameSiteMode.Strict, Path = "/api/turnbook", MaxAge = TimeSpan.FromDays(30) };

    public async Task<object> Enter(HttpContext ctx, Credentials input, string mode, CancellationToken ct)
    {
        var user = Board.Field(input.Handle, 32, "Username").ToLowerInvariant();
        if (user.Length < 3 || user.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-')))
            throw new WorkspaceError(400, "Use 3–32 letters, digits, dashes or underscores for your username.");
        var password = input.Password;
        if (password == null || password.Length is < 12 or > 128)
            throw new WorkspaceError(400, "Use a password of 12–128 characters.");
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        string? recovery = null;
        if (mode == "signup")
        {
            recovery = WorkspaceConfig.NewKey();
            await using var add = Sql(c, "INSERT INTO tb_users VALUES($1,$2,$3) ON CONFLICT DO NOTHING",
                user, hasher.HashPassword(user, password), WorkspaceConfig.Hash(recovery));
            if (await add.ExecuteNonQueryAsync(ct) != 1) throw new WorkspaceError(409, "That username is already in use.");
        }
        else if (mode == "recover")
        {
            recovery = WorkspaceConfig.NewKey();
            await using var reset = Sql(c, "UPDATE tb_users SET password_hash=$3,recovery_hash=$4 WHERE handle=$1 AND recovery_hash=$2",
                user, WorkspaceConfig.Hash(Board.Field(input.Recovery, 64, "Recovery code")), hasher.HashPassword(user, password), WorkspaceConfig.Hash(recovery));
            if (await reset.ExecuteNonQueryAsync(ct) != 1) throw new WorkspaceError(401, "Username or recovery code is incorrect.");
            await using var revoke = Sql(c, "DELETE FROM tb_sessions WHERE handle=$1", user);
            await revoke.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var find = Sql(c, "SELECT password_hash FROM tb_users WHERE handle=$1 FOR UPDATE", user);
            var hash = await find.ExecuteScalarAsync(ct) as string;
            if (hasher.VerifyHashedPassword(user, hash ?? dummyHash, password) == PasswordVerificationResult.Failed || hash == null)
                throw new WorkspaceError(401, "Username or password is incorrect.");
        }
        var token = WorkspaceConfig.NewKey();
        await using var clean = Sql(c, """
            DELETE FROM tb_sessions WHERE expires<=now() OR digest IN
                (SELECT digest FROM tb_sessions WHERE handle=$1 ORDER BY expires DESC OFFSET 9)
            """, user);
        await clean.ExecuteNonQueryAsync(ct);
        await using var session = Sql(c, "INSERT INTO tb_sessions VALUES($1,$2,now()+interval '30 days')", WorkspaceConfig.Hash(token), user);
        await session.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        ctx.Response.Cookies.Append(Cookie, token, Options);
        return new { user, recovery };
    }

    public async Task<string?> Identify(HttpContext ctx, CancellationToken ct)
    {
        if (ctx.Request.Cookies[Cookie] is not { Length: 64 } token) return null;
        await using var c = await db.OpenConnectionAsync(ct);
        await using var cmd = Sql(c, "SELECT handle FROM tb_sessions WHERE digest=$1 AND expires>now()", WorkspaceConfig.Hash(token));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task Logout(HttpContext ctx, CancellationToken ct)
    {
        if (ctx.Request.Cookies[Cookie] is { Length: 64 } token)
        {
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = Sql(c, "DELETE FROM tb_sessions WHERE digest=$1", WorkspaceConfig.Hash(token));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        ctx.Response.Cookies.Delete(Cookie, Options);
    }
}
internal sealed record Credentials(string Handle, string Password, string? Recovery);
