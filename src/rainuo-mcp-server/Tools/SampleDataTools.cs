using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Configuration;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tools;

/// <summary>
/// 数据抽样工具。移植自 db-semantic-mcp 的 sample_data，并补上本库特有约束：
///   - 只返回前 N 行（硬上限 20），避免大表全表扫描拖垮生产库
///   - 列级脱敏：phone/id_card/password/token 等一律 [REDACTED]
///   - 表名正则校验，防止模型臆造表名拿到误导性空结果
/// </summary>
[McpServerToolType]
public static partial class SampleDataTools
{
    [McpServerTool(Name = "sample_data", ReadOnly = true)]
    [Description(
        "从指定表取少量真实数据样本，用于确认字段的实际取值（比任何文档都可靠）。" +
        "返回做了列级脱敏：phone/mobile/email/id_card/password/token/bank 等字段替换为 [REDACTED]。" +
        "默认 5 行，硬上限 20 行。建议在不确定某字段含义时先看 3~5 行再写 SQL。")]
    public static async Task<CallToolResult> SampleData(
        SqlServerToolService service,
        SampleDataPolicy policy,
        [Description("表名，不带 schema（默认 dbo），如 POSSellOutDetail。")] string table,
        [Description("返回行数，默认 5。受服务端 sampleData.maxRows 硬性限制。")] int? limit = null,
        [Description("可选：从 allowedDatabases 指定库。")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(table))
        {
            return Fail("INVALID_ARGUMENT", "table 不能为空。", null);
        }

        if (!SafeIdentifier().IsMatch(table))
        {
            return Fail(
                "INVALID_ARGUMENT",
                $"表名 '{table}' 含非法字符。",
                "只允许字母、数字、下划线、$、#。schema 固定为 dbo，不需要传。");
        }

        var effective = policy.EffectiveLimit(limit);
        var sql = $"SELECT TOP {effective} * FROM [{table}]";

        var result = await service.RunReadonlyQueryAsync(
            sql: sql,
            maxRows: effective,
            cancellationToken: cancellationToken,
            database: database);

        var text = result.Content?.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            return Fail("NO_RESULT", "查询未返回内容。", "确认表名与库名是否正确。");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch
        {
            // 非 JSON（如 SQL_GUARD 错误信封）原样透传。
            return result;
        }

        if (node is JsonObject obj && obj.ContainsKey("errorCode"))
        {
            return result;
        }

        var rows = ExtractRows(node);
        var payload = policy.BuildResponse(table, rows, rows.Count >= effective);
        return Ok(payload);
    }

    /// <summary>
    /// 从 run_readonly_query 的响应中提取行（对象数组或数组数组两种形状）。
    /// </summary>
    private static List<Dictionary<string, object?>> ExtractRows(JsonNode? node)
    {
        var rows = new List<Dictionary<string, object?>>();

        if (node is not JsonObject root || root["rows"] is not JsonArray arr)
        {
            return rows;
        }

        // 列名可能来自 columns 数组（数组行）或行对象自身（对象行）
        var columnNames = new List<string>();
        if (root["columns"] is JsonArray cols)
        {
            foreach (var col in cols)
            {
                var name = col?["name"]?.GetValue<string>() ?? $"col{columnNames.Count}";
                columnNames.Add(name);
            }
        }

        foreach (var item in arr)
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            if (item is JsonObject objRow)
            {
                foreach (var (key, value) in objRow)
                {
                    row[key] = JsonToObject(value);
                }
            }
            else if (item is JsonArray arrRow)
            {
                for (var i = 0; i < arrRow.Count; i++)
                {
                    var key = i < columnNames.Count ? columnNames[i] : $"col{i}";
                    row[key] = JsonToObject(arrRow[i]);
                }
            }

            if (row.Count > 0)
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    private static object? JsonToObject(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        return node.GetValueKind() switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => node.GetValue<string>(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => node.ToJsonString(),
            _ => node.ToJsonString()
        };
    }

    [McpServerTool(Name = "inspect_sql_paged", ReadOnly = true)]
    [Description(
        "语义审查 + 分页安全校验。在 inspect_sql 基础上增加：当 offset > 0 时必须存在 ORDER BY，" +
        "否则翻页会漏行或重复行（行数表面正确，是最危险的静默错误）。")]
    public static CallToolResult InspectSqlPaged(
        SqlInspector inspector,
        [Description("待审查的 T-SQL。")] string sql,
        [Description("翻页起始偏移，默认 0。大于 0 时必须有 ORDER BY。")] int offset = 0)
    {
        try
        {
            var report = inspector.Inspect(sql);
            var findings = report.Findings
                .Select(f => (object)new
                {
                    severity = f.Severity,
                    code = f.Code,
                    message = f.Message,
                    suggestion = f.Suggestion,
                    evidence = f.Evidence,
                    line = f.Line,
                    column = f.Column
                })
                .ToList();

            if (offset > 0 && !OrderByPattern().IsMatch(sql))
            {
                findings.Add(new
                {
                    severity = BusinessKnowledge.SeverityWarning,
                    code = "UNSTABLE_PAGING",
                    message = "offset > 0 但查询缺少 ORDER BY，翻页可能漏行或重复行。",
                    suggestion = "为外层查询添加 ORDER BY <唯一键>，或改用 keyset 分页（WHERE id > last_id ORDER BY id）。",
                    evidence = (string?)null,
                    line = (int?)null,
                    column = (int?)null
                });
            }

            return Ok(new
            {
                ok = report.Ok,
                parseError = report.ParseError,
                findings,
                tables = report.Tables,
                columns = report.Columns,
                sqlHash = report.SqlHash,
                offset
            });
        }
        catch (Exception ex)
        {
            return Fail("INSPECT_FAILED", ex.Message, null);
        }
    }

    private static CallToolResult Ok(object payload) => new()
    {
        Content = [new TextContentBlock { Text = JsonSerializer.Serialize(payload, JsonOptions) }],
        IsError = false
    };

    private static CallToolResult Fail(string code, string message, string? hint) => new()
    {
        Content =
        [
            new TextContentBlock
            {
                Text = JsonSerializer.Serialize(new { ok = false, errorCode = code, message, hint }, JsonOptions)
            }
        ],
        IsError = true
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_$#]*$")]
    private static partial Regex SafeIdentifier();

    [GeneratedRegex(@"\bORDER\s+BY\b", RegexOptions.IgnoreCase)]
    private static partial Regex OrderByPattern();
}
