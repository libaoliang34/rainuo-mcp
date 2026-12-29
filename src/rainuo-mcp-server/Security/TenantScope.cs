using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Security;

/// <summary>
/// 一次 MCP 请求内的租户凭据。由 HTTP 层的 Bearer token 解析得到，
/// 通过 AsyncLocal 绑定到当前请求的执行上下文，绝不缓存到连接或进程级单例。
/// </summary>
public sealed record TenantCredential(
    string TenantId,
    string UserName,
    string Password,
    string Server,
    string[] AllowedDatabases,
    string[] Roles)
{
    public bool HasRole(string role) =>
        Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 请求级凭据作用域。AsyncLocal 保证并发请求之间互不可见，
/// 单条 MCP 长连接跨多个用户时不会串数据。
/// </summary>
public static class TenantScope
{
    private static readonly AsyncLocal<TenantCredential?> Current = new();

    public static TenantCredential? Credential => Current.Value;

    public static bool HasTenant => Current.Value is not null;

    /// <summary>
    /// 在当前执行上下文绑定租户凭据，返回的 IDisposable 用于恢复上一个值。
    /// </summary>
    public static IDisposable Use(TenantCredential credential)
    {
        var prior = Current.Value;
        Current.Value = credential;
        return new Scope(prior);
    }

    public static TenantCredential Require()
    {
        return Current.Value ?? throw new SqlMcpException(
            ErrorCodes.CredentialNotFound,
            "No tenant credential bound to the current request.",
            null,
            "本服务要求每个请求携带 Bearer token。请检查 MCP 客户端是否在 Authorization 头传入了有效凭据。");
    }

    public static string RequireRole(string role)
    {
        var tenant = Require();
        if (!tenant.HasRole(role))
        {
            throw new SqlMcpException(
                ErrorCodes.CredentialReadFailed,
                $"Tenant '{tenant.TenantId}' does not hold required role '{role}'.",
                null,
                "缺少所需角色，请联系管理员在身份提供方中授权。这不是 SQL 或配置问题。");
        }

        return tenant.TenantId;
    }

    private sealed class Scope(TenantCredential? prior) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            Current.Value = prior;
            _disposed = true;
        }
    }
}

/// <summary>
/// 凭据来源抽象。Windows 凭据管理器实现仅用于本地 stdio 开发；
/// HTTP 部署使用请求级注入，绝不从磁盘或凭据管理器读取。
/// </summary>
public interface ICredentialProvider
{
    /// <summary>为指定数据库解析可用凭据。</summary>
    TenantCredential Resolve(string? database);
}

/// <summary>
/// 请求级凭据提供者：只读 TenantScope，不做任何磁盘/凭据管理器访问。
/// 这是多租户隔离的核心：一条连接活数小时，凭据必须绑请求而非绑连接。
/// </summary>
public sealed class RequestScopedCredentialProvider : ICredentialProvider
{
    public TenantCredential Resolve(string? database)
    {
        var tenant = TenantScope.Require();
        if (string.IsNullOrWhiteSpace(tenant.Server))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Tenant credential is missing the server address.",
                null,
                "Bearer token 中缺少数据库服务器地址声明。");
        }

        if (!string.IsNullOrWhiteSpace(database)
            && tenant.AllowedDatabases.Length > 0
            && !tenant.AllowedDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                $"Tenant '{tenant.TenantId}' is not allowed to access database '{database}'.",
                null,
                $"该租户允许的库：{string.Join(", ", tenant.AllowedDatabases)}");
        }

        return tenant;
    }
}

/// <summary>
/// 单账号凭据提供者：用于本地 stdio 开发与单租户部署。
/// 从配置文件读取唯一账号，所有请求共享。
/// </summary>
public sealed class StaticCredentialProvider(string server, string userName, string password, string[] allowedDatabases)
    : ICredentialProvider
{
    public TenantCredential Resolve(string? database)
    {
        return new TenantCredential("static", userName, password, server, allowedDatabases, ["reader"]);
    }
}
