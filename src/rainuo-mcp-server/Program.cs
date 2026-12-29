using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using SqlServerMcp;
using SqlServerMcp.Configuration;
using SqlServerMcp.Http;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Security;
using SqlServerMcp.Sql;
using SqlServerMcp.Tools;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

var boot = BootstrapOptions.FromArgs(args);

if (boot.ShowHelp)
{
    Console.Out.WriteLine(BootstrapOptions.HelpText);
    return 0;
}

// 传输协议：http（默认，Docker 部署）/ stdio（本地开发）
var useHttp = !string.Equals(boot.Transport, "stdio", StringComparison.OrdinalIgnoreCase);

// stdio 模式下 stdout 属于 MCP 协议，任何日志都必须走 stderr 或文件。
var logToConsole = useHttp;

SqlServerMcpOptions options;
try
{
    options = SqlServerMcpOptions.Load(boot.ConfigPath, allowMissingCredentialTarget: useHttp);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"CONFIG_INVALID: {ex.Message}");
    return 2;
}

Directory.CreateDirectory(options.Runtime.LogDirectory);
Directory.CreateDirectory(options.Runtime.CacheDirectory);
Directory.CreateDirectory(options.Runtime.TempDirectory);
if (options.Deployment.IsEnabled && !string.IsNullOrWhiteSpace(options.Deployment.ResolvedBackupDirectory))
{
    Directory.CreateDirectory(options.Deployment.ResolvedBackupDirectory);
}

var loggerConfig = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .WriteTo.File(
        Path.Combine(options.Runtime.LogDirectory, "rainuo_mcp-.log"),
        rollingInterval: RollingInterval.Day,
        fileSizeLimitBytes: options.Logging.MaxFileSizeMb * 1024L * 1024L,
        retainedFileCountLimit: options.Logging.MaxRetainedFiles,
        rollOnFileSizeLimit: true,
        shared: true,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}");

if (logToConsole)
{
    loggerConfig = loggerConfig.WriteTo.Console(
        outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}");
}

Log.Logger = loggerConfig.CreateLogger();

try
{
    var httpOptions = HttpHostOptions.FromEnvironment(
        options,
        boot.Url,
        boot.AuthMode,
        boot.CorsOrigins);

    if (useHttp)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });

        builder.WebHost.UseUrls(SplitUrls(httpOptions.Url));
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog(Log.Logger, dispose: true);

        RegisterCoreServices(builder.Services, options, httpOptions, useHttp);
        ConfigureMcp(builder.Services, useHttp, options);

        var app = builder.Build();
        HttpPipeline.Map(app, httpOptions);

        Log.Information(
            "[rainuo-mcp] transport=http urls={Urls} auth={Auth} stateless=true",
            string.Join(";", SplitUrls(httpOptions.Url)),
            httpOptions.Auth.IsEnabled ? httpOptions.Auth.Mode : "none");

        await app.RunAsync();
        return 0;
    }
    else
    {
        var builder = McpHost.CreateBuilder(args);
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog(Log.Logger, dispose: true);

        RegisterCoreServices(builder.Services, options, httpOptions, useHttp);
        ConfigureMcp(builder.Services, useHttp, options);

        Log.Information("[rainuo-mcp] transport=stdio auth=static");
        await builder.Build().RunAsync();
        return 0;
    }
}
catch (Exception ex)
{
    Log.Fatal(ex, "Rainuo MCP terminated unexpectedly");
    Console.Error.WriteLine($"UNKNOWN_ERROR: {ex.Message}");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

static string[] SplitUrls(string url) =>
    url.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

/// <summary>
/// 核心服务注册。HTTP 与 stdio 共用，唯一差异是凭据提供者。
/// </summary>
static void RegisterCoreServices(
    IServiceCollection services,
    SqlServerMcpOptions options,
    HttpHostOptions httpOptions,
    bool useHttp)
{
    services.AddSingleton(options);
    services.AddSingleton(httpOptions.Auth);
    services.AddSingleton<SecretResolver, EnvironmentSecretResolver>();
    services.AddSingleton<SqlConnectionFactory>();
    services.AddSingleton<ReadonlySqlGuard>();
    services.AddSingleton<DdlDeploymentSqlGuard>();
    services.AddSingleton<SqlMetadataService>();
    services.AddSingleton<SqlServerToolService>();
    services.AddSingleton<BusinessKnowledge>();
    services.AddSingleton<SqlInspector>();
    services.AddSingleton<SampleDataPolicy>();
    services.AddSingleton<SchemaSearchService>();

    // 凭据提供者：jwt（请求级多租户） vs static/none（服务端单一账号）
    //
    // 关键：static 模式下 token 只是访问闸门，数据库账号仍来自服务端环境变量，
    // 因此必须用 StaticCredentialProvider，不能用请求级 provider。
    if (useHttp && httpOptions.Auth.IsJwt)
    {
        services.AddSingleton<ICredentialProvider, RequestScopedCredentialProvider>();
    }
    else
    {
        // 模式名只用于错误提示准确性：误报 "stdio" 会把排障引向错误方向。
        var mode = useHttp
            ? (httpOptions.Auth.IsStatic ? "static" : "none")
            : "stdio";

        var fallback = StaticCredentialFallback.Resolve(options, mode);
        services.AddSingleton<ICredentialProvider>(_ => fallback);
    }

    if (useHttp && httpOptions.Auth.IsJwt)
    {
        services.AddHttpClient<JwtValidator>();
    }
}

/// <summary>
/// MCP Server 配置。传输方式与工具过滤在这里统一决定。
/// </summary>
static void ConfigureMcp(
    Microsoft.Extensions.DependencyInjection.IServiceCollection services,
    bool useHttp,
    SqlServerMcpOptions options)
{
    var mcpBuilder = services
        .AddMcpServer(o =>
        {
            o.ServerInfo = new() { Name = "rainuo-mcp", Version = "1.0.0" };
            o.ServerInstructions = McpHost.ServerInstructions;
        });

    if (useHttp)
    {
        // stateless 是硬要求：会话不能绑定"开会话的那份凭据"。
        mcpBuilder.WithHttpTransport(o =>
        {
            o.Stateless = true;
            o.PerSessionExecutionContext = false;
        });
    }
    else
    {
        mcpBuilder.WithStdioServerTransport();
    }

    mcpBuilder.ConfigureToolCallFilter();
    mcpBuilder.ConfigureToolWhitelist();
    SqlServerDeploymentTools.ConfigureServerTools(mcpBuilder, options);
}
