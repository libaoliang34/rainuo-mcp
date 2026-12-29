using System.Text.Json;
using System.Text.RegularExpressions;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

/// <summary>
/// sample_data 的响应脱敏策略，移植自 db-semantic-mcp 的 sample_data_policy。
///
/// 为什么需要：雨诺库里有会员、员工、客户的真实数据。AI 抽样时
/// 一旦把身份证/手机号/密码带进对话上下文，就无法撤回。
/// 策略顺序：allow 白名单 → deny 排除 → redact 打码。
/// </summary>
public sealed partial class SampleDataPolicy
{
    private readonly SampleDataPolicyOptions _options;

    public SampleDataPolicy(SqlServerMcpOptions options)
    {
        _options = options.SampleData;
    }

    public int MaxRows => _options.MaxRows;
    public int MaxBytes => _options.MaxBytes;

    /// <summary>默认打码字段：手写 glob 保留在配置里可覆盖。</summary>
    public static readonly string[] DefaultRedactPatterns =
    [
        "*password*", "*passwd*", "*pwd*", "*token*", "*secret*",
        "*api_key*", "*access_key*", "*phone*", "*mobile*", "*email*",
        "*id_card*", "*idcard*", "*ssn*", "*bank*", "*account*"
    ];

    public int EffectiveLimit(int? requested)
    {
        var limit = requested ?? _options.DefaultLimit;
        if (limit < 1)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "limit must be greater than 0.",
                null,
                "请传 1..MaxRows 之间的整数。");
        }

        return Math.Min(limit, _options.MaxRows);
    }

    /// <summary>
    /// 对结果集应用脱敏，并按字节预算持续裁剪直至满足上限。
    /// </summary>
    public object BuildResponse(string table, IReadOnlyList<Dictionary<string, object?>> rows, bool limitTruncated)
    {
        var filtered = rows.Take(_options.MaxRows).Select(FilterRow).ToList();
        var truncated = limitTruncated || rows.Count > _options.MaxRows;

        var response = Response(table, filtered, truncated);

        while (filtered.Count > 0 && JsonSize(response) > _options.MaxBytes)
        {
            filtered.RemoveAt(filtered.Count - 1);
            truncated = true;
            response = Response(table, filtered, truncated);
        }

        if (JsonSize(response) > _options.MaxBytes)
        {
            response = Response(table, [], true);
        }

        return response;
    }

    private static object Response(string table, List<Dictionary<string, object?>> rows, bool truncated) => new
    {
        rows,
        _meta = new
        {
            table,
            returned = rows.Count,
            truncated,
            redactedPatterns = SampleDataPolicyOptions.ResolvedRedactPatterns
        }
    };

    private Dictionary<string, object?> FilterRow(Dictionary<string, object?> row)
    {
        var filtered = new Dictionary<string, object?>(row.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var (column, value) in row)
        {
            if (!IsAllowed(column))
            {
                continue;
            }

            filtered[column] = Matches(column, SampleDataPolicyOptions.ResolvedRedactPatterns)
                ? "[REDACTED]"
                : value;
        }

        return filtered;
    }

    private bool IsAllowed(string column)
    {
        var allow = _options.AllowColumns;
        if (allow.Length > 0 && !Matches(column, allow))
        {
            return false;
        }

        return !Matches(column, _options.DenyColumns);
    }

    private static bool Matches(string column, string[] patterns)
    {
        foreach (var pattern in patterns)
        {
            if (GlobMatch(column, pattern))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 大小写不敏感的 glob（只支持 * 和 ?），与 db-semantic-mcp 的 fnmatchcase 语义对齐。
    /// </summary>
    internal static bool GlobMatch(string input, string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        var regex = "^" + Regex.Escape(pattern)
            .Replace(@"\*", ".*")
            .Replace(@"\?", ".") + "$";

        return Regex.IsMatch(input, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static int JsonSize(object value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, SizeOptions).Length;

    private static readonly JsonSerializerOptions SizeOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

/// <summary>
/// sample_data 配置，挂在 SqlServerMcpOptions 下。
/// 全部字段有安全默认值，不配置即可用。
/// </summary>
public sealed class SampleDataPolicyOptions
{
    /// <summary>默认返回行数。</summary>
    public int DefaultLimit { get; set; } = 5;

    /// <summary>允许返回的最大行数。</summary>
    public int MaxRows { get; set; } = 20;

    /// <summary>序列化后的大致字节上限。</summary>
    public int MaxBytes { get; set; } = 50_000;

    /// <summary>allow 白名单 glob，空表示不限制。</summary>
    public string[] AllowColumns { get; set; } = [];

    /// <summary>deny 排除 glob，优先级高于 allow。</summary>
    public string[] DenyColumns { get; set; } = [];

    /// <summary>redact 打码 glob。为空时用内置默认。</summary>
    public string[] RedactColumns { get; set; } =
        [.. SampleDataPolicy.DefaultRedactPatterns];

    public static string[] ResolvedRedactPatterns { get; set; } = [.. SampleDataPolicy.DefaultRedactPatterns];

    public void Normalize()
    {
        DefaultLimit = Math.Clamp(DefaultLimit, 1, 200);
        MaxRows = Math.Clamp(MaxRows, DefaultLimit, 500);
        MaxBytes = Math.Clamp(MaxBytes, 1_000, 5_000_000);

        if (RedactColumns.Length == 0)
        {
            RedactColumns = [.. SampleDataPolicy.DefaultRedactPatterns];
        }

        ResolvedRedactPatterns = RedactColumns;
    }
}
