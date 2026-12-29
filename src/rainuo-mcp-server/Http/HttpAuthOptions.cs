using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Security;

namespace SqlServerMcp.Http;

/// <summary>
/// MCP over HTTP 的鉴权设置。
///
/// 两种模式：
///   jwt    —— 校验 Keycloak / 任意 OIDC 签发的 JWT（生产推荐，支持多租户）
///   static —— 单一预共享 Bearer token（单租户、内部测试）
///
/// 关键约束（来自 hermes 生产经验）：必须以 stateless_http 方式工作。
/// </summary>
public sealed class HttpAuthOptions
{
    public const string ModeNone = "none";
    public const string ModeStatic = "static";
    public const string ModeJwt = "jwt";

    public string Mode { get; init; } = ModeNone;

    /// <summary>static 模式下的期望 token。</summary>
    public string? StaticToken { get; init; }

    /// <summary>JWT 模式的 issuer（如 https://sso.example.com/realms/ebmedical）。</summary>
    public string? Issuer { get; init; }

    /// <summary>JWT 模式的 audience。为空则不校验 aud。</summary>
    public string? Audience { get; init; }

    /// <summary>JWKS endpoint。为空时从 issuer 的 .well-known 推导。</summary>
    public string? JwksUri { get; init; }

    /// <summary>是否要求每个请求都携带凭据。生产必须为 true。</summary>
    public bool RequireCredential { get; init; } = true;

    public bool IsEnabled => !string.Equals(Mode, ModeNone, StringComparison.OrdinalIgnoreCase);
    public bool IsJwt => string.Equals(Mode, ModeJwt, StringComparison.OrdinalIgnoreCase);
    public bool IsStatic => string.Equals(Mode, ModeStatic, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 从 Bearer token 解析出的租户身份。
/// </summary>
public sealed record BearerIdentity(
    string TenantId,
    string UserName,
    string Password,
    string Server,
    string[] AllowedDatabases,
    string[] Roles)
{
    public TenantCredential ToCredential() =>
        new(TenantId, UserName, Password, Server, AllowedDatabases, Roles);
}

/// <summary>
/// Bearer token → 租户凭据 的解析器。
///
/// 设计要点：token 里承载的必须是「数据库账号的引用」而不是明文密码。
/// 生产部署请让 IdP 在 claim 中下发 db_user，密码由服务端按用户名查
/// 环境变量/密钥管理服务（此处提供 <see cref="SecretResolver"/> 扩展点）。
/// 测试环境可用 claim 内嵌密码。
/// </summary>
public static class BearerIdentityParser
{
    public const string ClaimTenantId = "tenant_id";
    public const string ClaimDbUser = "db_user";
    public const string ClaimDbPassword = "db_password";
    public const string ClaimDbServer = "db_server";
    public const string ClaimAllowedDatabases = "db_allowed_databases";
    public const string ClaimRoles = "roles";
    public const string ClaimRealmAccess = "realm_access";

    /// <summary>
    /// 从已验证的 JWT payload（JSON）解析身份。
    /// </summary>
    public static BearerIdentity ParseFromJwtPayload(JsonElement payload, SecretResolver secretResolver)
    {
        var tenantId = ReadString(payload, ClaimTenantId) ?? ReadString(payload, "sub") ?? "unknown";
        var dbUser = ReadString(payload, ClaimDbUser);
        var server = ReadString(payload, ClaimDbServer) ?? string.Empty;

        if (string.IsNullOrWhiteSpace(dbUser))
        {
            throw new SqlMcpException(
                ErrorCodes.CredentialNotFound,
                "Bearer token does not carry a database user claim.",
                $"missing claim: {ClaimDbUser}",
                $"请让身份提供方在 token 中加入 '{ClaimDbUser}' claim（值为数据库登录名）。");
        }

        // 优先用 claim 内的密码（仅限测试），否则回落到密钥解析器。
        var password = ReadString(payload, ClaimDbPassword)
            ?? secretResolver.ResolvePassword(tenantId, dbUser);

        if (string.IsNullOrWhiteSpace(password))
        {
            throw new SqlMcpException(
                ErrorCodes.CredentialNotFound,
                $"No database password available for user '{dbUser}'.",
                null,
                "服务端未配置该账号的密码。请设置 RAINUO_DB_PASSWORD_<USER> 环境变量或接入密钥管理服务。");
        }

        var allowedDbs = ReadStringArray(payload, ClaimAllowedDatabases);
        var roles = ReadRoles(payload);

        return new BearerIdentity(tenantId, dbUser, password, server, allowedDbs, roles);
    }

    private static string? ReadString(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static string[] ReadStringArray(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var value))
        {
            return [];
        }

        var list = new List<string>();
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                list.AddRange(value.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                break;
            case JsonValueKind.String:
                var raw = value.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    list.AddRange(raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }

                break;
        }

        return [.. list];
    }

    /// <summary>
    /// 兼容 Keycloak 的两种角色位置：顶层 roles 与 realm_access.roles。
    /// </summary>
    private static string[] ReadRoles(JsonElement payload)
    {
        var direct = ReadStringArray(payload, ClaimRoles);
        if (direct.Length > 0)
        {
            return direct;
        }

        if (payload.TryGetProperty(ClaimRealmAccess, out var realm) && realm.ValueKind == JsonValueKind.Object)
        {
            return ReadStringArray(realm, "roles");
        }

        return [];
    }
}

/// <summary>
/// 密码来源扩展点。默认从环境变量读取，生产可换成 Vault / KMS。
/// 命名约定：RAINUO_DB_PASSWORD_{大写的数据库用户名}。
/// </summary>
public interface SecretResolver
{
    string? ResolvePassword(string tenantId, string dbUser);
}

public sealed class EnvironmentSecretResolver : SecretResolver
{
    public string? ResolvePassword(string tenantId, string dbUser)
    {
        var key = "RAINUO_DB_PASSWORD_" + dbUser.ToUpperInvariant().Replace('.', '_').Replace('-', '_');

        var direct = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        // 单账号部署常用：一个全局密码给所有租户。
        return Environment.GetEnvironmentVariable("RAINUO_DB_PASSWORD");
    }
}

public static class ConstantTimeEquals
{
    public static bool FixedTimeEquals(string? a, string? b)
    {
        if (a is null || b is null)
        {
            return false;
        }

        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);

        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
