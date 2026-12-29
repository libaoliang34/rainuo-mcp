using Microsoft.Data.SqlClient;
using System.Data;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

/// <summary>
/// schema 语义搜索。移植并改造 db-semantic-mcp 的 search_schema：
///
/// 原实现用 LLM + 向量搜索（需 LLM key、一次 API 往返、结果不稳定）。
/// 雨诺是固定业务域，用静态语义词典 + 真实元数据校验，做到：
///   - 零 LLM 依赖，毫秒级响应
///   - 结果可预测、可审计（每条都写明证据来源）
///   - 表不存在或行数为 0 时明确告警，而不是返回误导性空结果
/// </summary>
public sealed class SchemaSearchService
{
    private readonly SqlServerMcpOptions _options;
    private readonly SqlConnectionFactory _connectionFactory;

    public SchemaSearchService(SqlServerMcpOptions options, SqlConnectionFactory connectionFactory)
    {
        _options = options;
        _connectionFactory = connectionFactory;
    }

    public sealed record TableMeta(string Name, long RowCount, int ColumnCount, bool Exists);

    public sealed record ColumnMeta(string Table, string Name, string DataType, bool Nullable);

    /// <summary>
    /// 语义搜索。返回概念命中的表/列，并用真实元数据补全行数、字段类型。
    /// </summary>
    public async Task<object> SearchAsync(
        string keyword,
        string? category,
        int limit,
        bool includeColumns,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "keyword is required.",
                null,
                "请传入业务词，例如「销售额」「门店」「退货」「应收账款」。");
        }

        var matches = SemanticDictionary.Match(keyword).ToList();

        if (!string.IsNullOrWhiteSpace(category))
        {
            var cat = category.Trim();
            matches = matches
                .Where(m => m.Concept.Category.Equals(cat, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        matches = matches.Take(Math.Clamp(limit, 1, 10)).ToList();

        // 收集所有需要校验的表，一次性查元数据（避免 N 次往返）
        var tableNames = matches
            .SelectMany(m => m.Concept.Entries.Select(e => e.Table))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var meta = tableNames.Count > 0
            ? await LoadTableMetaAsync(tableNames, cancellationToken)
            : [];

        var results = matches.Select(m => new
        {
            term = m.Concept.Term,
            category = m.Concept.Category,
            aliases = m.Concept.Aliases,
            source = m.Concept.Source,
            evidence = m.Concept.Note,
            relevanceScore = m.Score,
            targets = m.Concept.Entries
                .Select(e =>
                {
                    meta.TryGetValue(e.Table, out var t);
                    var exists = t?.Exists == true;
                    var empty = exists && t!.RowCount == 0;

                    return new
                    {
                        table = e.Table,
                        column = e.Column,
                        weight = e.Weight,
                        exists,
                        rowCount = t?.RowCount,
                        columnCount = t?.ColumnCount,
                        // 明确标注风险，避免 AI 直接拿去用
                        warning = !exists
                            ? "该表在库中不存在，映射可能有误"
                            : empty
                                ? "该表 0 行（未启用或空表），查询必定返回空"
                                : null
                    };
                })
                .Where(x => x.exists || x.warning is not null)
                .OrderByDescending(x => x.weight)
                .ToArray()
        }).ToArray();

        var allTables = results
            .SelectMany(r => r.targets.Select(t => t.table))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new
        {
            keyword,
            category,
            matchCount = results.Length,
            results,
            suggestedTables = allTables,
            totalConceptsInDictionary = SemanticDictionary.ConceptCount,
            hint = results.Length == 0
                ? "词典未命中。请尝试：销售额 / 销量 / 订单数 / 退货 / 商品 / 门店 / 营业员 / 线上订单 / 明细 / 库存。"
                : allTables.Length > 0
                    ? $"建议先用 describe_table 查看 {allTables[0]} 的完整字段，再用 inspect_sql 校验 SQL。"
                    : "命中的表都不存在或为空，请换其他关键词。"
        };
    }

    /// <summary>
    /// 批量查表的行数与字段数。一次查询覆盖所有表。
    /// </summary>
    private async Task<Dictionary<string, TableMeta>> LoadTableMetaAsync(
        IReadOnlyList<string> tableNames, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, TableMeta>(StringComparer.OrdinalIgnoreCase);

        // 参数化表名，避免拼接注入
        var parameters = new List<SqlParameter>();
        var inClause = new List<string>();
        for (var i = 0; i < tableNames.Count; i++)
        {
            var p = $"@t{i}";
            inClause.Add(p);
            parameters.Add(new SqlParameter(p, SqlDbType.NVarChar, 128) { Value = tableNames[i] });
        }

        var sql = $"""
                   SELECT
                       t.name AS table_name,
                       SUM(CASE WHEN p.index_id IN (0,1) THEN p.rows ELSE 0 END) AS row_count,
                       (SELECT COUNT(*) FROM sys.columns c WHERE c.object_id = t.object_id) AS column_count
                   FROM sys.tables t
                   JOIN sys.partitions p ON p.object_id = t.object_id
                   WHERE t.name IN ({string.Join(",", inClause)})
                   GROUP BY t.name, t.object_id;
                   """;

        using var scope = _connectionFactory.UseDatabase(null);
        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);

        foreach (var p in parameters)
        {
            command.Parameters.Add(p);
        }

        command.CommandTimeout = Math.Min(_options.Limits.CommandTimeoutSeconds, 30);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            result[name] = new TableMeta(
                Name: name,
                RowCount: reader.IsDBNull(1) ? 0 : Convert.ToInt64(reader.GetValue(1)),
                ColumnCount: reader.GetInt32(2),
                Exists: true);
        }

        // 未查到的表标记为不存在
        foreach (var name in tableNames)
        {
            if (!result.ContainsKey(name))
            {
                result[name] = new TableMeta(name, 0, 0, Exists: false);
            }
        }

        return result;
    }
}
