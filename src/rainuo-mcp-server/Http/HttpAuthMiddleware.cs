using System.Text.Json;
using Microsoft.Extensions.Logging;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Security;

namespace SqlServerMcp.Http;

/// <summary>
/// HTTP 鉴权中间件。职责只有三件：
///   1. 从 Authorization 头取出 Bearer token
///   2. 校验（static 比对 / JWT 验签）
///   3. 解析成 TenantCredential 并绑定到当前请求的 AsyncLocal
///
/// 刻意不做的事：不把凭据写进任何单例、静态字典或连接对象。
/// 这是「一条 MCP 连接活数小时、跨几十个会话」场景下不串数据的前提。
/// </summary>
public sealed class HttpAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly HttpAuthOptions _options;
    private readonly JwtValidator? _jwtValidator;
    private readonly SecretResolver _secretResolver;
    private readonly ILogger<HttpAuthMiddleware> _logger;

    public HttpAuthMiddleware(
        RequestDelegate next,
        HttpAuthOptions options,
        SecretResolver secretResolver,
        ILogger<HttpAuthMiddleware> logger,
        JwtValidator? jwtValidator = null)
    {
        _next = next;
        _options = options;
        _secretResolver = secretResolver;
        _logger = logger;
        _jwtValidator = jwtValidator;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // 健康检查与元信息端点不鉴权，供 Docker/K8s 探针使用。
        if (context.Request.Path.StartsWithSegments("/health")
            || context.Request.Path.StartsWithSegments("/readyz"))
        {
            await _next(context);
            return;
        }

        if (!_options.IsEnabled)
        {
            await _next(context);
            return;
        }

        var header = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (string.IsNullOrWhiteSpace(header)
            || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            if (_options.RequireCredential)
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized,
                    "缺少 Authorization: Bearer <token> 请求头。");
                return;
            }

            await _next(context);
            return;
        }

        var token = header[prefix.Length..].Trim();

        TenantCredential credential;
        try
        {
            credential = await BuildCredentialAsync(token, context.RequestAborted);
        }
        catch (SqlMcpException ex)
        {
            _logger.LogWarning("Auth rejected: {Message} / {Detail}", ex.Message, ex.Detail);
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized,
                $"{ex.Message} {ex.Detail}".Trim());
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected auth failure");
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized,
                "凭据校验异常，请检查身份提供方配置。");
            return;
        }

        using (TenantScope.Use(credential))
        {
            context.Items["rainuo.tenant"] = credential.TenantId;
            await _next(context);
        }
    }

    private async Task<TenantCredential> BuildCredentialAsync(string token, CancellationToken cancellationToken)
    {
        if (_options.IsStatic)
        {
            if (!ConstantTimeEquals.FixedTimeEquals(token, _options.StaticToken))
            {
                throw new SqlMcpException(
                    ErrorCodes.CredentialReadFailed,
                    "Static bearer token mismatch.",
                    null,
                    "预共享 token 不正确。请核对 MCP_API_TOKEN 配置。");
            }

            var user = Environment.GetEnvironmentVariable("RAINUO_DB_USER") ?? "AI_read";
            var password = Environment.GetEnvironmentVariable("RAINUO_DB_PASSWORD")
                ?? throw new SqlMcpException(
                    ErrorCodes.CredentialNotFound,
                    "RAINUO_DB_PASSWORD is not configured.",
                    null,
                    "static 鉴权模式需要在服务端设置数据库密码环境变量。");
            var server = Environment.GetEnvironmentVariable("RAINUO_DB_SERVER") ?? string.Empty;
            var dbs = (Environment.GetEnvironmentVariable("RAINUO_DB_ALLOWED_DATABASES") ?? "MYT")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            return new TenantCredential("static", user, password, server, dbs, ["reader"]);
        }

        if (_options.IsJwt)
        {
            if (_jwtValidator is null)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "JWT auth mode is enabled but no validator is registered.",
                    null,
                    "服务端配置错误，请联系管理员。");
            }

            var payload = await _jwtValidator.ValidateAsync(token, cancellationToken);
            var identity = BearerIdentityParser.ParseFromJwtPayload(payload, _secretResolver);
            return identity.ToCredential();
        }

        throw new SqlMcpException(
            ErrorCodes.ConfigInvalid,
            $"Unknown auth mode '{_options.Mode}'.",
            null,
            "authMode 仅支持 none / static / jwt。");
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        var body = JsonSerializer.Serialize(new
        {
            ok = false,
            errorCode = "UNAUTHORIZED",
            message
        });
        await context.Response.WriteAsync(body);
    }
}
