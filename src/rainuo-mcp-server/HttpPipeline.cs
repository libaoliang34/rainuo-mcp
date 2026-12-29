using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlServerMcp.Configuration;
using SqlServerMcp.Http;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Security;
using SqlServerMcp.Sql;
using SqlServerMcp.Tools;

namespace SqlServerMcp;

/// <summary>
/// HTTP 宿主参数。与 SqlServerMcpOptions 分离，因为监听地址/鉴权属于部署形态，
/// 数据库配置属于业务域，两者生命周期不同。
/// </summary>
public sealed class HttpHostOptions
{
    public required string Url { get; init; }
    public required HttpAuthOptions Auth { get; init; }
    public string[] CorsOrigins { get; init; } = [];
    public string McpPath { get; init; } = "/mcp";
    public string HealthPath { get; init; } = "/health";

    public static HttpHostOptions FromEnvironment(
        SqlServerMcpOptions options,
        string url,
        string authModeArg,
        string[] corsOrigins)
    {
        var mode = !string.IsNullOrWhiteSpace(authModeArg)
            ? authModeArg
            : Environment.GetEnvironmentVariable("RAINUO_AUTH_MODE") ?? HttpAuthOptions.ModeNone;

        var auth = new HttpAuthOptions
        {
            Mode = mode.Trim().ToLowerInvariant(),
            StaticToken = Environment.GetEnvironmentVariable("RAINUO_API_TOKEN"),
            Issuer = Environment.GetEnvironmentVariable("RAINUO_JWT_ISSUER"),
            Audience = Environment.GetEnvironmentVariable("RAINUO_JWT_AUDIENCE"),
            JwksUri = Environment.GetEnvironmentVariable("RAINUO_JWT_JWKS_URI"),
            RequireCredential = !string.Equals(
                Environment.GetEnvironmentVariable("RAINUO_AUTH_OPTIONAL"),
                "1",
                StringComparison.Ordinal)
        };

        // static 模式但没配 token → 视为配置错误，早失败好过运行时 401 风暴。
        if (auth.IsStatic && string.IsNullOrWhiteSpace(auth.StaticToken))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "authMode=static requires RAINUO_API_TOKEN.",
                null,
                "请设置 RAINUO_API_TOKEN 环境变量，或改用 --auth jwt。");
        }

        if (auth.IsJwt && string.IsNullOrWhiteSpace(auth.Issuer) && string.IsNullOrWhiteSpace(auth.JwksUri))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "authMode=jwt requires RAINUO_JWT_ISSUER or RAINUO_JWT_JWKS_URI.",
                null,
                "请设置 JWT issuer 或直接给出 JWKS 地址。");
        }

        return new HttpHostOptions
        {
            Url = url,
            Auth = auth,
            CorsOrigins = corsOrigins
        };
    }
}

public static class WebHostBuilder
{
    public static WebApplicationBuilder CreateBuilder(string[] args, HttpHostOptions httpOptions)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });

        builder.WebHost.UseUrls(httpOptions.Url.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        return builder;
    }
}

public static class HttpPipeline
{
    public static void Map(WebApplication app, HttpHostOptions httpOptions)
    {
        // ---- 探针端点：不鉴权，供 Docker HEALTHCHECK / K8s probe ----
        app.MapGet(httpOptions.HealthPath, (SqlConnectionFactory factory) =>
        {
            return Results.Ok(new
            {
                status = "ok",
                service = "rainuo-mcp",
                transport = "http",
                stateless = true,
                authMode = httpOptions.Auth.IsEnabled ? httpOptions.Auth.Mode : "none",
                time = DateTimeOffset.UtcNow
            });
        });

        // 就绪探针：验证服务能否解析到凭据。必须与 /health 一样不鉴权——
        // 探针由 Docker/K8s 发起，不可能携带 Bearer token。
        app.MapGet("/readyz", (ICredentialProvider provider) =>
        {
            try
            {
                // jwt 模式：凭据随每个请求的 token 而来，服务本身已就绪，
                // 无请求上下文时解析失败属正常，不应判为 not-ready。
                if (httpOptions.Auth.IsJwt)
                {
                    return Results.Ok(new
                    {
                        status = "ready",
                        mode = "jwt",
                        note = "凭据由每个请求的 Bearer token 提供",
                        issuer = httpOptions.Auth.Issuer
                    });
                }

                // static / none 模式：账号来自服务端配置，可直接验证。
                var tenant = provider.Resolve(null);
                return Results.Ok(new
                {
                    status = "ready",
                    mode = httpOptions.Auth.IsStatic ? "static" : "none",
                    tenant = tenant.TenantId,
                    user = tenant.UserName,
                    databases = tenant.AllowedDatabases
                });
            }
            catch (Exception ex)
            {
                return Results.Json(
                    new { status = "not-ready", reason = ex.Message },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // ---- 鉴权中间件 ----
        app.UseMiddleware<HttpAuthMiddleware>();

        // ---- CORS（可选）----
        if (httpOptions.CorsOrigins.Length > 0)
        {
            app.UseCors(policy => policy
                .WithOrigins(httpOptions.CorsOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders("Mcp-Session-Id"));
        }

        // ---- MCP endpoint ----
        app.MapMcp(httpOptions.McpPath);
    }
}

/// <summary>
/// stdio / static / none 模式下的单账号凭据回退。
/// 从环境变量取唯一账号，所有请求共享。
/// </summary>
public static class StaticCredentialFallback
{
    /// <param name="mode">
    /// 当前运行模式，仅用于生成准确的错误提示：
    /// stdio / static / none。错误的模式描述会把排障引向歧路。
    /// </param>
    public static StaticCredentialProvider Resolve(SqlServerMcpOptions options, string mode = "stdio")
    {
        var user = Environment.GetEnvironmentVariable("RAINUO_DB_USER");
        var password = Environment.GetEnvironmentVariable("RAINUO_DB_PASSWORD");
        var server = Environment.GetEnvironmentVariable("RAINUO_DB_SERVER") ?? options.Server;
        var dbs = Environment.GetEnvironmentVariable("RAINUO_DB_ALLOWED_DATABASES");

        var allowed = string.IsNullOrWhiteSpace(dbs)
            ? options.AllowedDatabases
            : dbs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
        {
            var missing = string.Join(" / ", new[]
            {
                string.IsNullOrWhiteSpace(user) ? "RAINUO_DB_USER" : null,
                string.IsNullOrWhiteSpace(password) ? "RAINUO_DB_PASSWORD" : null,
            }.Where(x => x is not null));

            var hint = mode switch
            {
                "static" =>
                    $"""
                     当前为 --auth static 模式：token 只是访问闸门，数据库账号仍需服务端提供。
                     缺少环境变量：{missing}

                     在 .env 或容器环境变量中补充：
                       RAINUO_DB_USER=AI_read
                       RAINUO_DB_PASSWORD=<密码>

                     若要走请求级多租户，改用 --auth jwt。
                     """,
                "none" =>
                    $"""
                     当前为 --auth none 模式（无鉴权，仅限本机开发）。
                     缺少环境变量：{missing}

                     补充：
                       RAINUO_DB_USER=AI_read
                       RAINUO_DB_PASSWORD=<密码>
                     """,
                _ =>
                    $"""
                     当前为 stdio 模式（本地单账号）。
                     缺少环境变量：{missing}

                     补充：
                       export RAINUO_DB_USER=AI_read
                       export RAINUO_DB_PASSWORD=<密码>
                     """
            };

            throw new SqlMcpException(
                ErrorCodes.CredentialNotFound,
                $"auth mode '{mode}' requires a fixed database account, but {missing} is not set.",
                null,
                hint);
        }

        return new StaticCredentialProvider(server, user, password, allowed);
    }
}
