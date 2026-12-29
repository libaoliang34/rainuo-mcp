using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Security;

namespace SqlServerMcp.Http;

/// <summary>
/// JWT 校验器。支持 RS256/ES256 通过 JWKS 取公钥，HS256 用共享密钥。
///
/// 刻意不做的事：不信任 token 里的任何声明前，先验证签名与 exp/nbf/iss/aud。
/// 只做最小实现，避免引入重依赖；如需完整 OIDC 支持可替换为
/// Microsoft.IdentityModel.JsonWebTokens。
/// </summary>
public sealed class JwtValidator
{
    private readonly HttpAuthOptions _options;
    private readonly ILogger<JwtValidator> _logger;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _jwksLock = new(1, 1);
    private Dictionary<string, JsonElement> _jwksKeys = new(StringComparer.Ordinal);
    private DateTimeOffset _jwksFetchedAt = DateTimeOffset.MinValue;

    public JwtValidator(HttpAuthOptions options, ILogger<JwtValidator> logger, HttpClient httpClient)
    {
        _options = options;
        _logger = logger;
        _httpClient = httpClient;
    }

    /// <summary>
    /// 校验并返回 payload。失败抛 SqlMcpException（401 语义）。
    /// </summary>
    public async Task<JsonElement> ValidateAsync(string token, CancellationToken cancellationToken)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            throw Unauthorized("Token is not a well-formed JWT.");
        }

        var headerJson = Base64UrlDecode(parts[0]);
        var payloadJson = Base64UrlDecode(parts[1]);
        var signature = Base64UrlDecodeBytes(parts[2]);

        using var headerDoc = JsonDocument.Parse(headerJson);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var header = headerDoc.RootElement.Clone();
        var payload = payloadDoc.RootElement.Clone();

        // ---- 1. 算法 ----
        var alg = header.TryGetProperty("alg", out var algEl) ? algEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(alg) || string.Equals(alg, "none", StringComparison.OrdinalIgnoreCase))
        {
            throw Unauthorized("JWT algorithm 'none' or missing is not accepted.");
        }

        // ---- 2. 时间与 issuer ----
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var skew = 60;

        if (payload.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var expValue) && now - skew > expValue)
        {
            throw Unauthorized("Token has expired.");
        }

        if (payload.TryGetProperty("nbf", out var nbf) && nbf.TryGetInt64(out var nbfValue) && now + skew < nbfValue)
        {
            throw Unauthorized("Token is not valid yet.");
        }

        if (!string.IsNullOrWhiteSpace(_options.Issuer))
        {
            var iss = payload.TryGetProperty("iss", out var issEl) ? issEl.GetString() : null;
            if (!string.Equals(iss?.TrimEnd('/'), _options.Issuer.TrimEnd('/'), StringComparison.Ordinal))
            {
                throw Unauthorized($"Token issuer mismatch: '{iss}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(_options.Audience))
        {
            var audOk = ParseAudience(payload).Contains(_options.Audience, StringComparer.Ordinal);
            if (!audOk)
            {
                throw Unauthorized("Token audience mismatch.");
            }
        }

        // ---- 3. 签名 ----
        var signingInput = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);

        if (alg.StartsWith("HS", StringComparison.OrdinalIgnoreCase))
        {
            var secret = Environment.GetEnvironmentVariable("RAINUO_JWT_HMAC_SECRET");
            if (string.IsNullOrWhiteSpace(secret))
            {
                throw Unauthorized("HS* token received but RAINUO_JWT_HMAC_SECRET is not configured.");
            }

            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            var expected = hmac.ComputeHash(signingInput);
            if (!CryptographicOperations.FixedTimeEquals(expected, signature))
            {
                throw Unauthorized("Invalid token signature.");
            }
        }
        else
        {
            var kid = header.TryGetProperty("kid", out var kidEl) ? kidEl.GetString() : null;
            var key = await GetSigningKeyAsync(kid, cancellationToken);
            if (!VerifyAsymmetric(alg, key, signingInput, signature))
            {
                throw Unauthorized("Invalid token signature.");
            }
        }

        return payload;
    }

    private static IEnumerable<string> ParseAudience(JsonElement payload)
    {
        if (!payload.TryGetProperty("aud", out var aud))
        {
            yield break;
        }

        if (aud.ValueKind == JsonValueKind.String)
        {
            var s = aud.GetString();
            if (!string.IsNullOrWhiteSpace(s))
            {
                yield return s;
            }
        }
        else if (aud.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in aud.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        yield return s;
                    }
                }
            }
        }
    }

    private async Task<JsonElement> GetSigningKeyAsync(string? kid, CancellationToken cancellationToken)
    {
        // 缓存 300 秒；kid 未命中时强制刷新一次（限频 10 秒）。
        if (_jwksKeys.Count > 0
            && (DateTimeOffset.UtcNow - _jwksFetchedAt).TotalSeconds < 300
            && (kid is null || _jwksKeys.ContainsKey(kid)))
        {
            return kid is null ? _jwksKeys.Values.First() : _jwksKeys[kid];
        }

        await _jwksLock.WaitAsync(cancellationToken);
        try
        {
            if (_jwksKeys.Count > 0
                && (DateTimeOffset.UtcNow - _jwksFetchedAt).TotalSeconds < 10
                && (kid is null || _jwksKeys.ContainsKey(kid)))
            {
                return kid is null ? _jwksKeys.Values.First() : _jwksKeys[kid];
            }

            await RefreshJwksAsync(cancellationToken);

            if (_jwksKeys.Count == 0)
            {
                throw Unauthorized("JWKS contains no usable signing key.");
            }

            return kid is null || !_jwksKeys.TryGetValue(kid, out var key)
                ? _jwksKeys.Values.First()
                : key;
        }
        finally
        {
            _jwksLock.Release();
        }
    }

    private async Task RefreshJwksAsync(CancellationToken cancellationToken)
    {
        var uri = _options.JwksUri;
        if (string.IsNullOrWhiteSpace(uri) && !string.IsNullOrWhiteSpace(_options.Issuer))
        {
            uri = _options.Issuer.TrimEnd('/') + "/.well-known/openid-configuration";
            using var disco = await _httpClient.GetAsync(uri, cancellationToken);
            disco.EnsureSuccessStatusCode();
            using var discoDoc = JsonDocument.Parse(await disco.Content.ReadAsStringAsync(cancellationToken));
            uri = discoDoc.RootElement.TryGetProperty("jwks_uri", out var jwks)
                ? jwks.GetString()
                : null;
        }

        if (string.IsNullOrWhiteSpace(uri))
        {
            throw Unauthorized("Cannot resolve JWKS URI. Set jwksUri or issuer in config.");
        }

        _logger.LogInformation("Refreshing JWKS from {Uri}", uri);
        using var response = await _httpClient.GetAsync(uri, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

        var keys = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("keys", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var k in arr.EnumerateArray())
            {
                var kid = k.TryGetProperty("kid", out var kidEl) ? kidEl.GetString() : null;
                keys[kid ?? $"__idx{index}"] = k.Clone();
                index++;
            }
        }

        _jwksKeys = keys;
        _jwksFetchedAt = DateTimeOffset.UtcNow;
    }

    private static bool VerifyAsymmetric(string alg, JsonElement key, byte[] signingInput, byte[] signature)
    {
        try
        {
            var kty = key.TryGetProperty("kty", out var ktyEl) ? ktyEl.GetString() : null;

            if (string.Equals(kty, "RSA", StringComparison.OrdinalIgnoreCase))
            {
                var n = key.GetProperty("n").GetString();
                var e = key.GetProperty("e").GetString();
                if (n is null || e is null)
                {
                    return false;
                }

                using var rsa = RSA.Create();
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = Base64UrlDecodeBytes(n),
                    Exponent = Base64UrlDecodeBytes(e)
                });

                var hash = alg.ToUpperInvariant() switch
                {
                    "RS256" => HashAlgorithmName.SHA256,
                    "RS384" => HashAlgorithmName.SHA384,
                    "RS512" => HashAlgorithmName.SHA512,
                    _ => HashAlgorithmName.SHA256
                };

                return rsa.VerifyData(signingInput, signature, hash, RSASignaturePadding.Pkcs1);
            }

            if (string.Equals(kty, "EC", StringComparison.OrdinalIgnoreCase))
            {
                var x = key.GetProperty("x").GetString();
                var y = key.GetProperty("y").GetString();
                var crv = key.TryGetProperty("crv", out var crvEl) ? crvEl.GetString() : "P-256";
                if (x is null || y is null)
                {
                    return false;
                }

                using var ecdsa = ECDsa.Create();
                ecdsa.ImportParameters(new ECParameters
                {
                    Curve = crv switch
                    {
                        "P-384" => ECCurve.NamedCurves.nistP384,
                        "P-521" => ECCurve.NamedCurves.nistP521,
                        _ => ECCurve.NamedCurves.nistP256
                    },
                    Q = new ECPoint
                    {
                        X = Base64UrlDecodeBytes(x),
                        Y = Base64UrlDecodeBytes(y)
                    }
                });

                var hash = alg.ToUpperInvariant() switch
                {
                    "ES384" => HashAlgorithmName.SHA384,
                    "ES512" => HashAlgorithmName.SHA512,
                    _ => HashAlgorithmName.SHA256
                };

                return ecdsa.VerifyData(signingInput, signature, hash);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string Base64UrlDecode(string input) =>
        Encoding.UTF8.GetString(Base64UrlDecodeBytes(input));

    private static byte[] Base64UrlDecodeBytes(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 1: s += "==="; break;
        }

        return Convert.FromBase64String(s);
    }

    private static SqlMcpException Unauthorized(string detail) =>
        new(
            ErrorCodes.CredentialReadFailed,
            "Bearer token validation failed.",
            detail,
            "请检查 MCP 客户端传入的 Authorization: Bearer <token> 是否有效且未过期。");
}
