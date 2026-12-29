using SqlServerMcp.Configuration;

namespace SqlServerMcp;

/// <summary>
/// 启动参数。刻意手写解析而不用 System.CommandLine：
/// 依赖越少，容器镜像越小，启动越快。
/// </summary>
public sealed class BootstrapOptions
{
    public string ConfigPath { get; private init; } = string.Empty;
    public string Transport { get; private init; } = "http";
    public string Url { get; private init; } = "http://0.0.0.0:8080";
    public string AuthMode { get; private init; } = string.Empty;
    public string[] CorsOrigins { get; private init; } = [];
    public bool ShowHelp { get; private init; }

    public const string HelpText = """
        rainuo-mcp — 雨诺 ERP (SQL Server) 只读 MCP 服务

        用法:
          rainuo_mcp [选项]

        选项:
          --config <path>        配置文件路径（默认 ./rainuo_mcp.json 或 config/rainuo_mcp.json）
          --transport <mode>     http（默认）| stdio
          --url <urls>           监听地址，分号分隔（默认 http://0.0.0.0:8080）
          --auth <mode>          none | static | jwt（默认读配置或环境变量）
          --cors <origins>       允许的跨域来源，逗号分隔
          -h, --help             显示帮助

        环境变量（优先级高于配置文件）:
          RAINUO_TRANSPORT                  http | stdio
          RAINUO_URL                        监听地址
          RAINUO_AUTH_MODE                  none | static | jwt
          RAINUO_API_TOKEN                  static 模式的预共享 token
          RAINUO_DB_SERVER                  数据库服务器，如 47.120.45.111,1433
          RAINUO_DB_USER                    数据库登录名
          RAINUO_DB_PASSWORD                数据库密码
          RAINUO_DB_ALLOWED_DATABASES       允许访问的库，逗号分隔
          RAINUO_JWT_ISSUER                 jwt 模式的 issuer
          RAINUO_JWT_AUDIENCE               jwt 模式的 audience
          RAINUO_JWT_JWKS_URI               jwt 模式的 JWKS 地址
          RAINUO_JWT_HMAC_SECRET            HS256 共享密钥（仅测试）
          RAINUO_CORS_ORIGINS               允许的跨域来源

        示例:
          # 生产：HTTP + JWT
          rainuo_mcp --transport http --url http://0.0.0.0:8080 --auth jwt --config /etc/rainuo/rainuo_mcp.json

          # 本地开发：stdio + 静态账号
          RAINUO_DB_USER=AI_read RAINUO_DB_PASSWORD=xxx rainuo_mcp --transport stdio
        """;

    public static BootstrapOptions FromArgs(string[] args)
    {
        string? config = null;
        string transport = Environment.GetEnvironmentVariable("RAINUO_TRANSPORT") ?? "http";
        string url = Environment.GetEnvironmentVariable("RAINUO_URL") ?? "http://0.0.0.0:8080";
        string auth = Environment.GetEnvironmentVariable("RAINUO_AUTH_MODE") ?? string.Empty;
        string cors = Environment.GetEnvironmentVariable("RAINUO_CORS_ORIGINS") ?? string.Empty;
        var help = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;

            switch (arg.ToLowerInvariant())
            {
                case "--config":
                    config = Next();
                    break;
                case "--transport":
                    transport = Next() ?? transport;
                    break;
                case "--url":
                    url = Next() ?? url;
                    break;
                case "--auth":
                    auth = Next() ?? auth;
                    break;
                case "--cors":
                    cors = Next() ?? cors;
                    break;
                case "-h":
                case "--help":
                    help = true;
                    break;
            }
        }

        return new BootstrapOptions
        {
            ConfigPath = Path.GetFullPath(config ?? DefaultConfigPath()),
            Transport = transport.Trim(),
            Url = url.Trim(),
            AuthMode = auth.Trim().ToLowerInvariant(),
            CorsOrigins = cors.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            ShowHelp = help
        };
    }

    /// <summary>
    /// 默认配置查找顺序：CWD → config/ → 程序目录 → /etc/rainuo/。
    /// </summary>
    public static string DefaultConfigPath()
    {
        var candidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), "rainuo_mcp.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "config", "rainuo_mcp.json"),
            Path.Combine(AppContext.BaseDirectory, "rainuo_mcp.json"),
            "/etc/rainuo/rainuo_mcp.json"
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // 都没找到时返回第一个，让 Load 给出准确报错路径。
        return candidates[0];
    }
}
