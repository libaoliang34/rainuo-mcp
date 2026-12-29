using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Security;

/// <summary>
/// 兼容层：把上游 sqlserver-mcp 的 <see cref="IWindowsCredentialReader"/> 适配成
/// <see cref="ICredentialProvider"/>。
///
/// 存在的意义：上游 33 个测试文件里有 12 个用 fake 的 IWindowsCredentialReader
/// 构造 SqlConnectionFactory。这些测试仍然有效（它们验证的是连接串构造、缓存、
/// 凭据读取计数等行为），没必要因为架构改造而全部丢弃。
///
/// 生产路径不使用本类：HTTP 多租户走 RequestScopedCredentialProvider，
/// stdio 走 StaticCredentialProvider。
/// </summary>
public sealed class WindowsCredentialProviderAdapter : ICredentialProvider
{
    private readonly IWindowsCredentialReader _reader;
    private readonly string _credentialTarget;
    private readonly string _server;
    private readonly string[] _allowedDatabases;
    private TenantCredential? _cached;

    public WindowsCredentialProviderAdapter(
        IWindowsCredentialReader reader,
        string credentialTarget,
        string server,
        string[] allowedDatabases)
    {
        _reader = reader;
        _credentialTarget = credentialTarget;
        _server = server;
        _allowedDatabases = allowedDatabases;
    }

    /// <summary>凭据读取次数，供测试断言缓存行为。</summary>
    public int ReadCount { get; private set; }

    public TenantCredential Resolve(string? database)
    {
        // 与上游语义一致：凭据只读一次，后续复用内存副本，
        // 直到 SqlConnectionFactory.Reload() 触发新实例或显式 Reset()。
        if (_cached is not null)
        {
            return _cached;
        }

        var credential = _reader.ReadGenericCredential(_credentialTarget);
        ReadCount++;

        _cached = new TenantCredential(
            TenantId: "windows-credential",
            UserName: credential.UserName,
            Password: credential.Password,
            Server: _server,
            AllowedDatabases: _allowedDatabases,
            Roles: ["reader"]);

        return _cached;
    }

    /// <summary>清空缓存，让下次 Resolve 重新读取凭据。</summary>
    public void Reset() => _cached = null;
}
