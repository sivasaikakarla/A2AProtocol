using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using McpServer.Agents;
using McpServer.Handoffs;
using McpServer.ErrorHandling;
using Microsoft.AspNetCore.RateLimiting;
using ModelContextProtocol.AspNetCore;
using Npgsql;
using Pgvector;

namespace McpServer.Workspaces;

internal static class WorkspaceHost
{
    public static async Task RunAsync(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var config = WorkspaceConfig.Load(builder.Configuration);
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = DocumentReader.MaxBytes);
        builder.Services.AddSingleton(config);
        await WorkspaceStore.InitializeAsync(config.ConnectionString);
        builder.Services.AddSingleton(_ =>
        {
            var source = new NpgsqlDataSourceBuilder(config.ConnectionString);
            source.UseVector();
            return source.Build();
        });
        builder.Services.AddSingleton<WorkspaceStore>();
        builder.Services.Configure<NvidiaConfig>(o =>
        {
            builder.Configuration.GetSection("Nvidia").Bind(o);
            o.ApiKey = builder.Configuration["NVIDIA_API_KEY"] ?? "";
            o.ChatModel = builder.Configuration["NVIDIA_CHAT_MODEL"] ?? o.ChatModel;
            o.EmbeddingModel = builder.Configuration["NVIDIA_EMBEDDING_MODEL"] ?? o.EmbeddingModel;
            o.FallbackModel = builder.Configuration["NVIDIA_FALLBACK_MODEL"] ?? o.ChatModel;
        });
        builder.Services.AddHttpClient<NvidiaLlmClient>(c => c.Timeout = TimeSpan.FromSeconds(45));
        builder.Services.AddScoped<DocumentResearch>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMcpServer().WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<WorkspaceTools>();
        builder.Services.AddSingleton(_ => new ConcurrencyLimiter(new() { PermitLimit = 16, QueueLimit = 0 }));
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            options.AddPolicy("workspace", ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Request.RouteValues["workspaceId"]?.ToString() ?? "provision", _ => new()
                {
                    PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
                }));
        });

        builder.Services.AddTurnbook();
        var app = builder.Build();
        app.UseRouting();
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.ContentSecurityPolicy = "default-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            if (ctx.Request.Headers.TryGetValue("Origin", out var origin) && origin != config.PublicBaseUrl)
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            try { await next(); }
            catch (WorkspaceError e) { await Problem(ctx, e.Status, e.Message); }
            catch (BadHttpRequestException e) { await Problem(ctx, e.StatusCode, "Invalid request body or parameters."); }
            catch (LlmProviderException) { await Problem(ctx, 502, "The inference provider failed. Retry later."); }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            { await Problem(ctx, 504, "The operation timed out. Retry shortly."); }
            catch (Exception e) when (!ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested)
            {
                app.Logger.LogError("Workspace request {TraceId} failed with {ExceptionType}.", ctx.TraceIdentifier, e.GetType().Name);
                await Problem(ctx, 500, $"The request failed. Reference {ctx.TraceIdentifier}.");
            }
        });
        app.Use(async (ctx, next) =>
        {
            var permission = ctx.GetEndpoint()?.Metadata.GetMetadata<Permission>();
            if (permission == null) { await next(); return; }
            using var lease = ctx.RequestServices.GetRequiredService<ConcurrencyLimiter>().AttemptAcquire();
            if (!lease.IsAcquired) { await Problem(ctx, 429, "The service is busy. Retry shortly."); return; }
            var header = ctx.Request.Headers.Authorization.ToString();
            if (!AuthenticationHeaderValue.TryParse(header, out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                auth.Parameter is not { Length: > 0 and <= 512 } key)
            { await Deny(ctx); return; }
            var allowed = permission.Level == Access.Provision
                ? CryptographicOperations.FixedTimeEquals(WorkspaceConfig.Hash(key), config.ProvisionHash)
                : await ctx.RequestServices.GetRequiredService<WorkspaceStore>()
                    .AuthorizeAsync(Id(ctx), key, permission.Level, ctx.RequestAborted);
            if (!allowed) { await Deny(ctx); return; }
            await next();
        });
        app.UseRateLimiter();
        await app.MapTurnbook();
        app.MapGet("/", (IWebHostEnvironment env) => Results.File(Path.Combine(env.WebRootPath, "turnbook", "index.html"), "text/html"));
        app.MapGet("/admin", () => Results.Redirect("/admin/index.html"));
        app.UseStaticFiles();
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", async (NpgsqlDataSource db, CancellationToken ct) =>
        {
            await using var cmd = db.CreateCommand("SELECT 1 FROM ws_spaces LIMIT 1");
            await cmd.ExecuteScalarAsync(ct);
            return Results.Ok(new { status = "ready" });
        });

        app.MapPost("/v1/workspaces", async (WorkspaceStore store, CancellationToken ct) =>
        {
            var ownerKey = WorkspaceConfig.NewKey();
            var readerKey = WorkspaceConfig.NewKey();
            var id = await store.CreateAsync(ownerKey, readerKey, ct);
            return Results.Created($"/v1/workspaces/{id}", new { id, ownerKey, readerKey, mcp = ClientConfig(config, id) });
        }).WithMetadata(new Permission(Access.Provision)).RequireRateLimiting("workspace");

        var group = app.MapGroup("/v1/workspaces/{workspaceId:guid}").RequireRateLimiting("workspace");
        group.MapGet("/connection", async (Guid workspaceId, DocumentResearch research, WorkspaceStore store, HttpContext ctx, CancellationToken ct) => new
        {
            id = workspaceId, researchEnabled = research.HasModel, mcp = ClientConfig(config, workspaceId),
            canManage = await store.AuthorizeAsync(workspaceId,
                AuthenticationHeaderValue.Parse(ctx.Request.Headers.Authorization.ToString()).Parameter!, Access.Manage, ct)
        }).WithMetadata(new Permission(Access.Read));
        group.MapGet("/documents", (Guid workspaceId, WorkspaceStore store, CancellationToken ct) =>
            store.DocumentsAsync(workspaceId, ct)).WithMetadata(new Permission(Access.Read));
        group.MapPost("/documents", async (Guid workspaceId, string filename, HttpRequest req, DocumentResearch research, CancellationToken ct) =>
        {
            var name = DocumentReader.ValidateName(filename);
            using var body = new MemoryStream();
            await req.Body.CopyToAsync(body, ct);
            var result = await research.UploadAsync(workspaceId, name, body.ToArray(), ct);
            return Results.Json(result.Document, statusCode: result.Created ? 201 : 200);
        }).WithMetadata(new Permission(Access.Manage));
        group.MapDelete("/documents/{documentId:guid}", async (Guid workspaceId, Guid documentId, WorkspaceStore store, CancellationToken ct) =>
        {
            await store.DeleteAsync(workspaceId, documentId, ct);
            return Results.NoContent();
        }).WithMetadata(new Permission(Access.Manage));
        group.MapDelete("", async (Guid workspaceId, WorkspaceStore store, CancellationToken ct) =>
        {
            await store.DeleteAsync(workspaceId, null, ct);
            return Results.NoContent();
        }).WithMetadata(new Permission(Access.Manage));
        group.MapPost("/reader-key", async (Guid workspaceId, WorkspaceStore store, CancellationToken ct) =>
            new { readerKey = await store.RotateReaderAsync(workspaceId, ct) }).WithMetadata(new Permission(Access.Manage));
        group.MapPost("/search", (Guid workspaceId, Question body, DocumentResearch research, CancellationToken ct) =>
            research.SearchAsync(workspaceId, body.Query, ct)).WithMetadata(new Permission(Access.Read));
        group.MapPost("/research", (Guid workspaceId, Question body, DocumentResearch research, CancellationToken ct) =>
            research.ResearchAsync(workspaceId, body.Query, ct)).WithMetadata(new Permission(Access.Read));
        app.MapMcp("/v1/workspaces/{workspaceId:guid}/mcp").WithMetadata(new Permission(Access.Read)).RequireRateLimiting("workspace");
        await app.RunAsync();
    }

    public static Guid Id(HttpContext ctx) => Guid.Parse((string)ctx.Request.RouteValues["workspaceId"]!);

    private static object ClientConfig(WorkspaceConfig config, Guid id) => new
    {
        inputs = new[] { new { type = "promptString", id = "workspaceReaderKey", description = "Workspace reader key", password = true } },
        servers = new { documents = new { type = "http", url = $"{config.PublicBaseUrl}/v1/workspaces/{id}/mcp",
            headers = new { Authorization = "Bearer ${input:workspaceReaderKey}" } } }
    };

    private static Task Deny(HttpContext ctx)
    {
        ctx.Response.Headers.WWWAuthenticate = "Bearer";
        return Problem(ctx, 401, "A valid bearer key for this operation is required.");
    }

    private static Task Problem(HttpContext ctx, int status, string detail) =>
        Results.Problem(detail: detail, statusCode: status).ExecuteAsync(ctx);
}
