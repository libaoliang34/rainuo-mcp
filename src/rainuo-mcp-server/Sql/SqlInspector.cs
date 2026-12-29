using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

/// <summary>
/// 语义 lint：把雨诺库的实测陷阱变成工具级拦截。
///
/// 只读 SQL 语法树，不执行查询、不连数据库（除非调用方要求验证表存在）。
/// 这是本服务相对通用 SQL Server MCP 的核心增量。
/// </summary>
public sealed class SqlInspector
{
    private readonly SqlServerMcpOptions _options;

    public SqlInspector(SqlServerMcpOptions options)
    {
        _options = options;
    }

    public sealed record Finding(
        string Severity,
        string Code,
        string Message,
        string? Suggestion,
        string? Evidence,
        int? Line = null,
        int? Column = null);

    public sealed record InspectionReport(
        bool Ok,
        string? ParseError,
        IReadOnlyList<Finding> Findings,
        IReadOnlyList<string> Tables,
        IReadOnlyList<string> Columns,
        string? SqlHash);

    public InspectionReport Inspect(string sql)
    {
        var parser = new TSql150Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(sql), out var errors);

        if (errors is { Count: > 0 })
        {
            var first = errors[0];
            var syntaxFindings = errors.Select(e => new Finding(
                BusinessKnowledge.SeverityError,
                "SYNTAX",
                e.Message,
                null,
                null,
                e.Line,
                e.Column)).ToList();

            return new InspectionReport(false, first.Message, syntaxFindings, [], [], null);
        }

        var collector = new ShapeCollector();
        fragment.Accept(collector);

        // ScriptDom 的访问顺序是先 FROM 后 SELECT 表达式，但聚合函数里的列
        // 可能在别名登记前就被访问。这里补一次补全：把所有列引用按最终别名表重解析。
        collector.RebuildColumnRefs();

        var findings = new List<Finding>();

        // ---- 1. 语义陷阱：必定得 0 行的关联写法 ----
        foreach (var fact in BusinessKnowledge.MatchBrokenJoins(collector.TableNames, collector.ColumnRefs))
        {
            findings.Add(new Finding(
                fact.Severity, "BROKEN_JOIN", fact.Message, fact.Suggestion, fact.Evidence));
        }

        // ---- 2. 口径陷阱：会静默算错的金额字段 ----
        foreach (var fact in BusinessKnowledge.MatchTraps(collector.TableNames, collector.ColumnRefs))
        {
            findings.Add(new Finding(
                fact.Severity, "METRIC_TRAP", fact.Message, fact.Suggestion, fact.Evidence));
        }

        // ---- 3. 负数当退货的写法 ----
        if (collector.HasNegativeAmountComparison)
        {
            findings.Add(new Finding(
                BusinessKnowledge.SeverityWarning,
                "NEGATIVE_AMOUNT_AS_RETURN",
                "用 AmountTax < 0 判定退货会误判：91.7% 的负数行是 VIP 抵用券抵扣。",
                "改为：AmountTax < 0 AND MaterielGuid NOT LIKE 'VIP%'",
                "VIP% 负数 4,180,933 行 / -79,250,075.07（91.7%）；真实退货 376,897 行 / -10,070,967.75"));
        }

        // ---- 4. 引用空表 ----
        foreach (var table in collector.TableNames)
        {
            if (BusinessKnowledge.KnownEmptyTables.Contains(table))
            {
                findings.Add(new Finding(
                    BusinessKnowledge.SeverityWarning,
                    "EMPTY_TABLE",
                    $"表 '{table}' 实测 0 行，查询必定返回空结果。",
                    "确认是否用错了表；该模块（如 GSP 医药质量）在本库未启用。",
                    "元数据 row_count = 0"));
            }
        }

        // ---- 5. 大表无过滤条件 ----
        var unbounded = collector.TableNames
            .Where(t => BusinessKnowledge.LargeTables.ContainsKey(t))
            .Where(t => !collector.HasWhereClause && !collector.HasTop)
            .ToList();

        foreach (var table in unbounded)
        {
            var rows = BusinessKnowledge.LargeTables[table];
            if (rows < 1_000_000)
            {
                continue;
            }

            findings.Add(new Finding(
                BusinessKnowledge.SeverityWarning,
                "FULL_SCAN_RISK",
                $"表 '{table}' 有 {rows:N0} 行，且查询缺少 WHERE/TOP 限制，可能全表扫描。",
                "先加日期或 ID 范围过滤；聚合统计请确认走索引。",
                "库总计 578,015,967 行 / ≈275 GB"));
        }

        // ---- 6. 缺少稳定排序的分页 ----
        if (collector.HasOffset && !collector.HasOrderBy)
        {
            findings.Add(new Finding(
                BusinessKnowledge.SeverityWarning,
                "UNSTABLE_PAGING",
                "OFFSET 分页在缺少 ORDER BY 时可能漏行或重复行。",
                "为外层查询添加 ORDER BY <唯一键>。",
                null));
        }

        // ---- 7. 金额字段未指定口径 ----
        if (collector.HasAmountAggregate && !collector.MentionsVipFilter)
        {
            findings.Add(new Finding(
                BusinessKnowledge.SeverityInfo,
                "SALES_CALIBER_UNSPECIFIED",
                "本次聚合未区分销售额口径。三个口径相差约 9,000 万，回答时必须说明用的是哪个。",
                "毛销售额 260,643,414.24 / 实收 171,320,437.26 / 优惠券抵扣 -79,250,075.07 / 真实退货 -10,070,967.75（2026 全年实测）",
                null));
        }

        // ---- 8. SELECT * ----
        if (collector.HasSelectStar)
        {
            findings.Add(new Finding(
                BusinessKnowledge.SeverityInfo,
                "SELECT_STAR",
                "SELECT * 会带出全部字段（POSSellOut 有 91 列），浪费上下文且易触发结果截断。",
                "显式列出所需字段。",
                null));
        }

        var ok = findings.All(f => f.Severity != BusinessKnowledge.SeverityError);

        return new InspectionReport(
            ok,
            null,
            findings,
            collector.TableNames.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList(),
            collector.ColumnNames.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList(),
            ComputeHash(sql));
    }

    private static string ComputeHash(string sql)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(sql));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    /// <summary>
    /// 从语法树收集形状特征。刻意只做浅层遍历：
    /// 深层谓词分析容易误报，而误报会让模型忽略所有告警。
    /// </summary>
    private sealed class ShapeCollector : TSqlFragmentVisitor
    {
        public HashSet<string> TableNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ColumnNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<(string Table, string Column)> ColumnRefs { get; } = [];

        /// <summary>别名 → 真实表名。没有它，`m.MATERIELGUID` 这种写法无法判定属于哪张表。</summary>
        public Dictionary<string, string> AliasToTable { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool HasWhereClause { get; private set; }
        public bool HasTop { get; private set; }
        public bool HasOrderBy { get; private set; }
        public bool HasOffset { get; private set; }
        public bool HasSelectStar { get; private set; }
        public bool HasNegativeAmountComparison { get; private set; }
        public bool HasAmountAggregate { get; private set; }
        public bool MentionsVipFilter { get; private set; }

        public override void ExplicitVisit(NamedTableReference node)
        {
            if (node.SchemaObject is not null)
            {
                var table = node.SchemaObject.BaseIdentifier.Value;
                TableNames.Add(table);

                var alias = node.Alias?.Value;
                if (!string.IsNullOrWhiteSpace(alias))
                {
                    AliasToTable[alias] = table;
                    AliasToTable[table] = table;
                }
            }

            base.ExplicitVisit(node);
        }

        /// <summary>把 SQL 里出现的限定符解析成真实表名。</summary>
        private IEnumerable<string> ResolveQualifier(string qualifier)
        {
            if (AliasToTable.TryGetValue(qualifier, out var mapped))
            {
                yield return mapped;
                yield break;
            }

            if (TableNames.Contains(qualifier))
            {
                yield return qualifier;
                yield break;
            }

            // 数据库名.表名 三段式的第二段，或此前未见的写法：全部候选都试一遍。
            foreach (var t in TableNames)
            {
                yield return t;
            }
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            var name = node.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
            if (!string.IsNullOrWhiteSpace(name))
            {
                ColumnNames.Add(name);

                if (node.MultiPartIdentifier is { Count: >= 2 })
                {
                    var qualifier = node.MultiPartIdentifier.Identifiers[^2].Value;
                    RawRefs.Add((qualifier, name));
                }
                else
                {
                    RawRefs.Add((string.Empty, name));
                }
            }

            base.ExplicitVisit(node);
        }

        /// <summary>
        /// 原始列引用（限定符可能是别名，也可能是空）。
        /// 遍历结束后统一用它重建 <see cref="ColumnRefs"/>，
        /// 避免"列先于 FROM 被访问"导致的漏判。
        /// </summary>
        public List<(string Qualifier, string Column)> RawRefs { get; } = [];

        public void RebuildColumnRefs()
        {
            ColumnRefs.Clear();

            foreach (var (qualifier, column) in RawRefs)
            {
                if (string.IsNullOrEmpty(qualifier))
                {
                    foreach (var table in TableNames)
                    {
                        ColumnRefs.Add((table, column));
                    }
                }
                else
                {
                    foreach (var table in ResolveQualifier(qualifier))
                    {
                        ColumnRefs.Add((table, column));
                    }
                }
            }
        }

        public override void ExplicitVisit(WhereClause node)
        {
            HasWhereClause = true;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(TopRowFilter node)
        {
            HasTop = true;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(OrderByClause node)
        {
            HasOrderBy = true;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(OffsetClause node)
        {
            HasOffset = true;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SelectStarExpression node)
        {
            HasSelectStar = true;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            var fn = node.FunctionName?.Value?.ToUpperInvariant();
            if (fn is "SUM" or "AVG")
            {
                if (node.Parameters.Any(p =>
                        p is ColumnReferenceExpression c
                        && c.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value is { } col
                        && col.Contains("Amount", StringComparison.OrdinalIgnoreCase)))
                {
                    HasAmountAggregate = true;
                }
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(BooleanComparisonExpression node)
        {
            // 检测 Amount... < 0 这类判定
            if (node.ComparisonType is BooleanComparisonType.LessThan)
            {
                var left = node.FirstExpression as ColumnReferenceExpression;
                var colName = left?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                if (colName is not null
                    && colName.Contains("Amount", StringComparison.OrdinalIgnoreCase)
                    && node.SecondExpression is IntegerLiteral { Value: "0" })
                {
                    HasNegativeAmountComparison = true;
                }
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(LikePredicate node)
        {
            if (node.FirstExpression is ColumnReferenceExpression c
                && c.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value is { } col
                && col.Contains("Materiel", StringComparison.OrdinalIgnoreCase))
            {
                MentionsVipFilter = true;
            }

            base.ExplicitVisit(node);
        }
    }
}
