using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Security;

namespace SqlServerMcp.Infrastructure;

/// <summary>
/// 连接工厂。凭据来源已改为请求级注入（ICredentialProvider），
/// 不再绑定 Windows 凭据管理器或进程级缓存，以满足多租户隔离。
/// 连接串按 (租户, 账号, 库) 三元组缓存，不同租户永不共享。
/// </summary>
public sealed class SqlConnectionFactory
{
    internal const string ConnectionFailedHint =
        "Stop retrying on SQL_CONNECTION_FAILED and immediately ask the user to check intranet/VPN connectivity. 连接失败时停止重试，立即提醒用户检查内网/VPN 状态。Check server/database config, network reachability, and the tenant credential provided in the request.";

    internal const string ReadWriteConnectionFailedHint =
        "Stop retrying on SQL_CONNECTION_FAILED and immediately ask the user to check intranet/VPN connectivity. 连接失败时停止重试，立即提醒用户检查内网/VPN 状态。Check server/database config, writableDatabases policy, network reachability, and the tenant credential.";

    private static readonly AsyncLocal<string?> AmbientDatabase = new();
    private readonly SqlServerMcpOptions _options;
    private readonly ICredentialProvider _credentialProvider;
    private readonly SemaphoreSlim _connectionStringLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _cachedConnectionStrings = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _cachedReadWriteConnectionStrings = new(StringComparer.OrdinalIgnoreCase);

    public SqlConnectionFactory(SqlServerMcpOptions options, ICredentialProvider credentialProvider)
    {
        _options = options;
        _credentialProvider = credentialProvider;
    }

    /// <summary>
    /// 兼容构造函数：接收上游的 Windows 凭据读取器。
    /// 供 stdio 本地模式与既有测试使用；HTTP 多租户请用上面的重载。
    /// </summary>
    public SqlConnectionFactory(SqlServerMcpOptions options, IWindowsCredentialReader credentialReader)
        : this(options, new WindowsCredentialProviderAdapter(
            credentialReader,
            options.CredentialTarget,
            options.Server,
            options.AllowedDatabases))
    {
    }

    public int CredentialReadCount { get; private set; }

    public string? CachedUserName { get; private set; }

    public string CurrentDatabase => _options.ResolveAllowedDatabase(AmbientDatabase.Value);

    public IDisposable UseDatabase(string? database)
    {
        var resolved = _options.ResolveAllowedDatabase(database, AmbientDatabase.Value);
        var prior = AmbientDatabase.Value;
        AmbientDatabase.Value = resolved;
        return new DatabaseScope(prior);
    }

    public async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        return await OpenConnectionAsync(CurrentDatabase, cancellationToken);
    }

    public async Task<SqlConnection> OpenConnectionAsync(string? database, CancellationToken cancellationToken)
    {
        var connectionString = await GetConnectionStringAsync(database, cancellationToken);
        var connection = new SqlConnection(connectionString);

        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (SqlException ex)
        {
            await connection.DisposeAsync();
            throw new SqlMcpException(
                ErrorCodes.SqlConnectionFailed,
                "Failed to connect to SQL Server.",
                ex.Message,
                ConnectionFailedHint,
                ex);
        }
    }

    public async Task<SqlConnection> OpenReadWriteConnectionAsync(string writableDatabase, CancellationToken cancellationToken)
    {
        var connectionString = await GetReadWriteConnectionStringAsync(writableDatabase, cancellationToken);
        var connection = new SqlConnection(connectionString);

        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (SqlException ex)
        {
            await connection.DisposeAsync();
            throw new SqlMcpException(
                ErrorCodes.SqlConnectionFailed,
                "Failed to open ReadWrite deployment connection to SQL Server.",
                ex.Message,
                ReadWriteConnectionFailedHint,
                ex);
        }
    }

    public async Task<string> GetConnectionStringAsync(CancellationToken cancellationToken)
    {
        return await GetConnectionStringAsync(CurrentDatabase, cancellationToken);
    }

    public async Task<string> GetConnectionStringAsync(string? database, CancellationToken cancellationToken)
    {
        var targetDatabase = _options.ResolveAllowedDatabase(database, AmbientDatabase.Value);
        var credential = _credentialProvider.Resolve(targetDatabase);

        // 缓存键必须包含租户与账号，否则 B 会拿到 A 的数据且不报错。
        var cacheKey = BuildCacheKey(credential, targetDatabase);

        if (_cachedConnectionStrings.TryGetValue(cacheKey, out var cachedConnectionString))
        {
            return cachedConnectionString;
        }

        await _connectionStringLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedConnectionStrings.TryGetValue(cacheKey, out cachedConnectionString))
            {
                return cachedConnectionString;
            }

            CachedUserName = credential.UserName;
            CredentialReadCount++;

            var builder = new SqlConnectionStringBuilder
            {
                DataSource = string.IsNullOrWhiteSpace(credential.Server) ? _options.Server : credential.Server,
                InitialCatalog = targetDatabase,
                UserID = credential.UserName,
                Password = credential.Password,
                ConnectTimeout = _options.Limits.ConnectTimeoutSeconds,
                Encrypt = _options.Connection.Encrypt,
                TrustServerCertificate = _options.Connection.TrustServerCertificate,
                Pooling = true,
                ApplicationName = "Rainuo Mcp"
            };

            if (string.Equals(_options.Connection.ApplicationIntent, "ReadOnly", StringComparison.OrdinalIgnoreCase))
            {
                builder.ApplicationIntent = ApplicationIntent.ReadOnly;
            }

            var built = builder.ConnectionString;
            _cachedConnectionStrings[cacheKey] = built;
            return built;
        }
        finally
        {
            _connectionStringLock.Release();
        }
    }

    public async Task<string> GetReadWriteConnectionStringAsync(string writableDatabase, CancellationToken cancellationToken)
    {
        var targetDatabase = _options.ResolveWritableDatabase(writableDatabase);
        var credential = _credentialProvider.Resolve(targetDatabase);
        var cacheKey = BuildCacheKey(credential, targetDatabase);

        if (_cachedReadWriteConnectionStrings.TryGetValue(cacheKey, out var cachedConnectionString))
        {
            return cachedConnectionString;
        }

        await _connectionStringLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedReadWriteConnectionStrings.TryGetValue(cacheKey, out cachedConnectionString))
            {
                return cachedConnectionString;
            }

            CachedUserName = credential.UserName;
            CredentialReadCount++;

            var builder = new SqlConnectionStringBuilder
            {
                DataSource = string.IsNullOrWhiteSpace(credential.Server) ? _options.Server : credential.Server,
                InitialCatalog = targetDatabase,
                UserID = credential.UserName,
                Password = credential.Password,
                ConnectTimeout = _options.Limits.ConnectTimeoutSeconds,
                Encrypt = _options.Connection.Encrypt,
                TrustServerCertificate = _options.Connection.TrustServerCertificate,
                ApplicationIntent = ApplicationIntent.ReadWrite,
                Pooling = true,
                ApplicationName = "Rainuo Mcp Deploy"
            };

            var built = builder.ConnectionString;
            _cachedReadWriteConnectionStrings[cacheKey] = built;
            return built;
        }
        finally
        {
            _connectionStringLock.Release();
        }
    }

    public void Reload()
    {
        _cachedConnectionStrings.Clear();
        _cachedReadWriteConnectionStrings.Clear();
        CachedUserName = null;

        // 凭据提供者若带缓存（如 Windows 凭据适配器），一并失效，
        // 否则改密码后 Reload 不会重新读取。
        if (_credentialProvider is WindowsCredentialProviderAdapter adapter)
        {
            adapter.Reset();
        }

        SqlConnection.ClearAllPools();
    }

    private static string BuildCacheKey(TenantCredential credential, string database)
    {
        // 密码不入键（避免密钥材料驻留内存字典），但同一租户换账号会失效。
        return $"{credential.TenantId}\u0001{credential.Server}\u0001{credential.UserName}\u0001{database}";
    }

    private sealed class DatabaseScope(string? priorDatabase) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            AmbientDatabase.Value = priorDatabase;
        }
    }
}
