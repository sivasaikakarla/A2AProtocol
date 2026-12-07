using Npgsql;
using System.Security.Cryptography;
using System.Text;

namespace McpServer.Workspaces;

internal sealed record WorkspaceConfig(byte[] ProvisionHash, string PublicBaseUrl, string ConnectionString)
{
    public static WorkspaceConfig Load(IConfiguration config)
    {
        var provisionKey = config["WORKSPACE_PROVISION_KEY"];
        if (string.IsNullOrWhiteSpace(provisionKey) || provisionKey.Length is < 32 or > 512)
            throw new InvalidOperationException("Set WORKSPACE_PROVISION_KEY to 32–512 random characters.");

        var url = config["PUBLIC_BASE_URL"] ?? config["RENDER_EXTERNAL_URL"];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/" ||
            uri.Query != "" || uri.Fragment != "" || uri.UserInfo != "" ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback))
            throw new InvalidOperationException("Set PUBLIC_BASE_URL to an HTTPS origin or an HTTP loopback origin.");

        var connection = config["WORKSPACE_DB"];
        if (string.IsNullOrWhiteSpace(connection) && config["WORKSPACE_DATABASE_URL"] is { Length: > 0 } databaseUrl)
        {
            const string invalid = "Invalid PostgreSQL URL. Use WORKSPACE_DB for other driver options.";
            if (!Uri.TryCreate(databaseUrl, UriKind.Absolute, out var db) || db.Scheme is not ("postgresql" or "postgres") ||
                db.Host.Length == 0 || db.Fragment.Length != 0 || db.AbsolutePath.Trim('/').Length == 0)
                throw new InvalidOperationException(invalid);
            var credentials = db.UserInfo.Split(':', 2);
            if (credentials.Length != 2 || credentials.Any(string.IsNullOrEmpty)) throw new InvalidOperationException(invalid);
            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = db.Host, Port = db.Port > 0 ? db.Port : 5432,
                Database = Uri.UnescapeDataString(db.AbsolutePath.TrimStart('/')),
                Username = Uri.UnescapeDataString(credentials[0]), Password = Uri.UnescapeDataString(credentials[1])
            };
            foreach (var option in Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(db.Query))
            {
                if (option.Value.Count != 1) throw new InvalidOperationException(invalid);
                switch (option.Key, option.Value[0])
                {
                    case ("sslmode", "require" or "verify-full"): builder.SslMode = SslMode.VerifyFull; break;
                    case ("channel_binding", "require"): builder.ChannelBinding = ChannelBinding.Require; break;
                    default: throw new InvalidOperationException(invalid);
                }
            }
            connection = builder.ConnectionString;
        }
        if (string.IsNullOrWhiteSpace(connection))
        {
            string Required(string name) => config[name] ?? throw new InvalidOperationException($"Set {name} or WORKSPACE_DB.");
            connection = new NpgsqlConnectionStringBuilder
            {
                Host = Required("PGHOST"), Database = Required("PGDATABASE"),
                Username = Required("PGUSER"), Password = Required("PGPASSWORD"),
                Port = int.Parse(config["PGPORT"] ?? "5432")
            }.ConnectionString;
        }
        return new(Hash(provisionKey), uri.GetLeftPart(UriPartial.Authority), connection);
    }

    public static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));
    public static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}

internal enum Access { Provision, Manage, Read }
internal sealed record Permission(Access Level);
internal sealed record IndexDocument(Guid Id, string Name, int Passages);
internal sealed record Passage(int Page, int Number, string Text);
internal sealed record Source(Guid DocumentId, string File, int Page, int Passage, string Text);
internal sealed record Question(string Query);
internal sealed class WorkspaceError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
