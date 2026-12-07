using McpServer.Workspaces;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Npgsql;

namespace McpServer.Handoffs;

internal static class TurnbookApi
{
    internal static void AddTurnbook(this IServiceCollection services)
    {
        services.AddSingleton<TurnbookStore>();
        services.AddSingleton<Accounts>();
        services.AddSingleton<TurnbookAdmin>();
        services.AddScoped<ShiftAgents>();
        services.AddRateLimiter(o =>
        {
            o.AddPolicy("turnbook-auth", ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "proxy", _ => new()
                { PermitLimit = 24, Window = TimeSpan.FromMinutes(1) }));
            o.AddPolicy("turnbook-requests", ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "proxy", _ => new()
                { PermitLimit = 360, Window = TimeSpan.FromMinutes(1) }));
        });
    }

    internal static async Task MapTurnbook(this WebApplication app)
    {
        await TurnbookStore.InitializeAsync(app.Services.GetRequiredService<NpgsqlDataSource>());
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api/turnbook"))
            {
                if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                    limit.MaxRequestBodySize = 96 * 1024;
                if (!HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Headers["X-Turnbook-Request"] != "1")
                { ctx.Response.StatusCode = 403; return; }
            }
            await next();
        });
        var api = app.MapGroup("/api/turnbook");
        foreach (var mode in new[] { "signup", "login", "recover" })
            api.MapPost("/" + mode, (Credentials body, HttpContext ctx, Accounts accounts, CancellationToken ct) =>
                accounts.Enter(ctx, body, mode, ct)).RequireRateLimiting("turnbook-auth");
        TurnbookAdmin.Map(api);
        var member = api.MapGroup("").RequireRateLimiting("turnbook-requests");
        member.AddEndpointFilter(async (call, next) =>
        {
            var ctx = call.HttpContext;
            var user = await ctx.RequestServices.GetRequiredService<Accounts>().Identify(ctx, ctx.RequestAborted);
            if (user == null) return Results.Problem(statusCode: 401, detail: "Sign in to open your team board.");
            ctx.Items["turnbook-user"] = user;
            return await next(call);
        });
        member.MapGet("/me", (HttpContext ctx, TurnbookStore s, CancellationToken ct) => s.Home(User(ctx), ct));
        member.MapPost("/logout", async (HttpContext ctx, Accounts a, CancellationToken ct) =>
        { await a.Logout(ctx, ct); return Results.NoContent(); });
        member.MapPost("/boards", async (NewBoard body, HttpContext ctx, TurnbookStore s, CancellationToken ct) =>
            new { id = await s.Create(User(ctx), body.Value, body.TeamId, body.TeamName, ct) });
        member.MapPost("/join", async (Name body, HttpContext ctx, TurnbookStore s, CancellationToken ct) =>
            new { id = await s.Join(body.Value, User(ctx), ct) });
        var boards = member.MapGroup("/boards/{id:guid}");
        boards.MapGet("", (Guid id, HttpContext ctx, TurnbookStore s, CancellationToken ct) => s.Get(id, User(ctx), ct));
        boards.MapGet("/history/{receipt:guid}", (Guid id, Guid receipt, HttpContext ctx, TurnbookStore s, CancellationToken ct) =>
            s.History(id, receipt, User(ctx), ct));
        boards.MapPost("/invite", async (Guid id, HttpContext ctx, TurnbookStore s, WorkspaceConfig cfg, CancellationToken ct) =>
            new { url = cfg.PublicBaseUrl + "/#invite=" + await s.Invite(id, User(ctx), ct) });
        boards.MapPost("/items", async (Guid id, ItemsBody body, HttpContext ctx, TurnbookStore s, CancellationToken ct) =>
        {
            if (body.Items is not { Count: >= 1 and <= 6 } || body.Items.Any(i => i == null))
                throw new WorkspaceError(400, "Add one to six items at a time.");
            await s.Change(id, User(ctx), body.Revision, (b, members, _) =>
            { foreach (var item in body.Items) b.SaveItem(null, item, members); return null; }, ct);
            return Results.NoContent();
        });
        boards.MapPut("/items/{item:guid}", async (Guid id, Guid item, EditBody body, HttpContext ctx, TurnbookStore s, CancellationToken ct) =>
        {
            if (body.Item == null) throw new WorkspaceError(400, "Include the item to edit.");
            await s.Change(id, User(ctx), body.Revision, (b, members, _) =>
            { b.SaveItem(item, body.Item, members); return null; }, ct);
            return Results.NoContent();
        });
        boards.MapPost("/publish", async (Guid id, PublishBody body, HttpContext ctx, TurnbookStore s, CancellationToken ct) =>
        {
            var user = User(ctx);
            await s.Change(id, user, body.Revision, (b, members, _) =>
            { b.Publish(user, body.To, body.Note, members); return null; }, ct);
            return Results.NoContent();
        });
        foreach (var action in new[] { "accept", "recall" })
            boards.MapPost("/" + action, async (Guid id, Version body, HttpContext ctx, TurnbookStore s, CancellationToken ct) =>
            {
                var user = User(ctx);
                await s.Change(id, user, body.Revision, (b, _, owner) => b.Close(user, owner, action == "accept"), ct);
                return Results.NoContent();
            });
        boards.MapPost("/remove-member", async (Guid id, ManageBody body, HttpContext ctx, TurnbookStore s, CancellationToken ct) =>
        { await s.RemoveMember(id, User(ctx), body.Revision, body.Value, ct); return Results.NoContent(); });
        boards.MapPost("/delete", async (Guid id, ManageBody body, HttpContext ctx, TurnbookStore s, CancellationToken ct) =>
        { await s.Delete(id, User(ctx), body.Revision, body.Value, ct); return Results.NoContent(); });
        boards.MapPost("/draft", (Guid id, Name body, HttpContext ctx, ShiftAgents agents, CancellationToken ct) =>
            agents.Draft(id, User(ctx), body.Value, ct));
        api.MapGet("/features", (ShiftAgents agents) => new { drafting = agents.Enabled });
    }

    private static string User(HttpContext ctx) => (string)ctx.Items["turnbook-user"]!;
    internal sealed record NewBoard(string Value, Guid? TeamId, string? TeamName);
    internal sealed record Name(string Value);
    internal sealed record Version(int Revision);
    internal sealed record ItemsBody(int Revision, List<ItemInput> Items);
    internal sealed record EditBody(int Revision, ItemInput Item);
    internal sealed record ManageBody(int Revision, string Value);
    internal sealed record PublishBody(int Revision, string To, string Note);
}
