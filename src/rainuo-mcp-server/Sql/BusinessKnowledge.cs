namespace SqlServerMcp.Sql;

/// <summary>
/// 雨诺 ERP 业务知识库：把 _data/VERIFIED_FACTS.md 的实测结论固化进服务端。
///
/// 每条规则都来自真实 SQL 执行验证，不是命名推测。标注了 evidence 字段，
/// 便于审计与后续复核。这是本服务区别于通用 SQL Server MCP 的核心价值。
/// </summary>
public sealed class BusinessKnowledge
{
    /// <summary>一个字段/关联的实测结论。</summary>
    public sealed record Fact(
        string Key,
        string Severity,
        string Message,
        string? Suggestion = null,
        string? Evidence = null);

    public const string SeverityError = "error";
    public const string SeverityWarning = "warning";
    public const string SeverityInfo = "info";

    /// <summary>已知必定返回 0 行的关联。命中即 error。</summary>
    public static readonly Fact[] BrokenJoins =
    [
        new(
            Key: "POSSellOutDetail.MaterielGuid->ORGANIZATIONMATERIELINFO.MATERIELGUID",
            Severity: SeverityError,
            Message: "POSSellOutDetail.MaterielGuid 存的是商品编码（MATERIELCODE），不是 GUID。用 MATERIELGUID 关联必定返回 0 行。",
            Suggestion: "改为 m.MATERIELCODE = d.MaterielGuid",
            Evidence: "实测 14,247 个去重值：匹配 MATERIELCODE 14,244 (99.98%)，匹配 MATERIELGUID 0 (0%)"),
        new(
            Key: "POSSellOut.CustomerGuid->GL_CUSTOM.Guid",
            Severity: SeverityError,
            Message: "POSSellOut.CustomerGuid 与 GL_CUSTOM.Guid 匹配率为 0，该列不是客户档案号。",
            Suggestion: "本库无可用客户维度；如需客户统计请先向业务方确认数据来源。",
            Evidence: "11,332,257 行 → 11,291,932 个去重值，其中 11,278,097 个仅出现一次；与 GL_CUSTOM/CustomerAddress/CUSTOMEMPLOYEES/cwysyeCustomer/Organization 全部 0 匹配"),
        new(
            Key: "SUBPHK.DH->SUBFHD.DH",
            Severity: SeverityError,
            Message: "SUBPHK 与 SUBFHD 不是主从表：两表 DH 格式不同（前者 GUID/KHDH 前缀，后者纯数字），0 匹配。",
            Suggestion: "两表按独立台账分别查询，不要互相 JOIN。",
            Evidence: "SUBFHD 26,811,114 行 / DH 去重 26,811,114；SUBPHK 7,539,480 行 / DH 去重 7,539,480；交叉匹配 0"),
    ];

    /// <summary>会静默算错金额/口径的写法。命中即 warning。</summary>
    public static readonly Fact[] MetricTraps =
    [
        new(
            Key: "POSSellOut.Amount",
            Severity: SeverityWarning,
            Message: "POSSellOut.Amount 对 'OMS_' 前缀的单据（812 万行，占 71.7%）恒为 0，用它统计销售额会漏掉大部分数据。",
            Suggestion: "一律改用 POSSellOutDetail.AmountTax。",
            Evidence: "OMS_ 前缀 8,119,303 行主表 Amount 全为 0；明细 AmountTax 有值"),
        new(
            Key: "AmountTax<0",
            Severity: SeverityWarning,
            Message: "AmountTax < 0 不等于退货：91.7% 的负数行是 VIP 抵用券抵扣（MaterielGuid LIKE 'VIP%'），真实退货仅占 8.3%。",
            Suggestion: "统计真实退货请加条件：AmountTax < 0 AND MaterielGuid NOT LIKE 'VIP%'。",
            Evidence: "VIP% 负数 4,180,933 行 / -79,250,075.07；其他负数 376,897 行 / -10,070,967.75"),
        new(
            Key: "POSSellOut.WarehouseGuid",
            Severity: SeverityWarning,
            Message: "POSSellOut.WarehouseGuid 全表只有一个值 '1'，不能作为仓库维度分组。",
            Suggestion: "仓库/门店维度请使用 BranchGuid 关联 Organization。",
            Evidence: "COUNT(DISTINCT WarehouseGuid) = 1"),
        new(
            Key: "POSSellOut.VIPCODE",
            Severity: SeverityWarning,
            Message: "POSSellOut.VIPCODE 与 MemberGuid 全表为空，无法用于会员分析。",
            Suggestion: "会员维度数据不在本库，需另行确认数据来源。",
            Evidence: "COUNT(NULLIF(VIPCODE,'')) = 0，MemberGuid 同样为空"),
    ];

    /// <summary>三个销售额口径。回答「销售额」时必须区分。</summary>
    public sealed record SalesCaliber(string Name, string Sql, string Amount, string Note);

    public static readonly SalesCaliber[] SalesCalibers =
    [
        new("毛销售额", "SUM(AmountTax) WHERE AmountTax > 0", "260,643,414.24", "仅正数行，不含优惠券抵扣"),
        new("实收销售额", "SUM(AmountTax)", "171,320,437.26", "全部行相加，最贴近实际收款"),
        new("优惠券抵扣", "SUM(AmountTax) WHERE MaterielGuid LIKE 'VIP%'", "-79,250,075.07", "不是退货，是抵用券"),
        new("真实退货", "SUM(AmountTax) WHERE AmountTax < 0 AND MaterielGuid NOT LIKE 'VIP%'", "-10,070,967.75", "退货率约 3.9%"),
    ];

    /// <summary>核心表清单与用途（用于发现空表、提示正确入口）。</summary>
    public static readonly Dictionary<string, string> TablePurposes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["POSSellOut"] = "POS 销售单头（1,133 万行）。金额字段不可靠，用明细。",
        ["POSSellOutDetail"] = "POS 销售单明细。金额统计的唯一正确来源 AmountTax。",
        ["Organization"] = "门店/机构主数据（1,641 行，Guid 唯一但无索引）。",
        ["ORGANIZATIONMATERIELINFO"] = "机构-商品关系表（156 万行）。商品主数据，含价格。",
        ["ONLINE_ORDER"] = "线上订单头（OMS）。与明细 MAINGUID 100% 匹配。",
        ["ONLINE_ORDERDETAIL"] = "线上订单明细。MAINGUID → ONLINE_ORDER.GUID 100.0000%。",
        ["JS_ORDER"] = "极速达/京东订单头。MAINGUID 匹配 99.9998%。",
        ["JS_ORDERDETAIL"] = "极速达/京东订单明细。",
        ["Operators"] = "操作员/营业员。OperatorGuid 匹配 99.6%。",
        ["SUBFHD"] = "发货出库台账（2,681 万行，明细级，非单据头）。",
        ["SUBPHK"] = "配货台账（754 万行，明细级）。与 SUBFHD 无关。",
        ["STOCKBALANCE"] = "库存快照（245 万行，仅 5 字段）。口径未验证。",
        ["GL_CUSTOM"] = "客户档案。与 POS 销售单无关联。",
    };

    /// <summary>已知空表（0 行）。引用时应告警。</summary>
    public static readonly HashSet<string> KnownEmptyTables = new(StringComparer.OrdinalIgnoreCase)
    {
        // GSP 医药质量模块整块未启用
        "GSP_GOODSQC", "GSP_ENTQUALIFY", "GSP_CUSTQUALIFY", "GSP_QUALIFY", "GSP_CHECK",
        "GSP_MEASURE", "GSP_MAINTAIN", "GSP_SALEQC", "GSP_STOCKQC", "GSP_TRANQC",
        "Employees", "Departments", "CUSTOMEMPLOYEES", "cwysyeCustomer"
    };

    /// <summary>大表清单，用于提示全表扫描风险。</summary>
    public static readonly Dictionary<string, long> LargeTables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VW_RM_SUBPHKBF"] = 94_345_060,
        ["JS_ORDERDETAIL_TMP"] = 40_055_977,
        ["JS_APILOG"] = 39_066_039,
        ["SUBFHD"] = 26_811_114,
        ["ONLINE_ORDERDETAIL"] = 17_911_437,
        ["POSSellOut"] = 11_332_257,
        ["POSSellOutDetail"] = 11_302_527,
        ["SUBPHK"] = 7_539_480,
        ["JS_ORDERDETAIL"] = 5_823_134,
        ["STOCKBALANCE"] = 2_450_406,
        ["ORGANIZATIONMATERIELINFO"] = 1_566_710,
    };

    /// <summary>
    /// 陷阱是否命中。key 支持三种写法：
    ///   表名.字段名     —— 该表的该字段出现即命中
    ///   AmountTax&lt;0    —— 特殊表达式，由调用方判断
    ///   任意字符串       —— 仅作为标识，不参与自动匹配
    /// </summary>
    public static IEnumerable<Fact> MatchTraps(
        IReadOnlySet<string> tableNames,
        IReadOnlySet<(string Table, string Column)> columns)
    {
        foreach (var fact in MetricTraps)
        {
            var (table, column) = SplitKey(fact.Key);
            if (table is null)
            {
                continue;
            }

            var hit = columns.Any(c =>
                string.Equals(c.Column, column, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Table, table, StringComparison.OrdinalIgnoreCase));

            if (hit)
            {
                yield return fact;
            }
        }
    }

    public static IEnumerable<Fact> MatchBrokenJoins(
        IReadOnlySet<string> tableNames,
        IReadOnlySet<(string Table, string Column)> columns)
    {
        foreach (var fact in BrokenJoins)
        {
            var (table, column) = SplitKey(fact.Key);
            if (table is null)
            {
                continue;
            }

            // 触发条件：查询里出现了该表，且引用了这个错误关联列。
            // 无需两侧表都在场——只写一侧就已经是错误写法。
            var hit = columns.Any(c =>
                string.Equals(c.Column, column, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Table, table, StringComparison.OrdinalIgnoreCase));

            if (hit)
            {
                yield return fact;
            }
        }
    }

    /// <summary>
    /// 从 Fact.Key 解析出「源表.源列」。
    /// Key 形如 "POSSellOutDetail.MaterielGuid->ORGANIZATIONMATERIELINFO.MATERIELGUID"，
    /// 或 "POSSellOut.Amount"，或 "AmountTax&lt;0"（不参与自动匹配）。
    /// </summary>
    private static (string? Table, string Column) SplitKey(string key)
    {
        if (key.Contains('<') || key.Contains('>'))
        {
            // "AmountTax<0" 之类，没有表名前缀，跳过自动匹配。
            // 但 "A.B->C.D" 是合法的关联键，需要先剥掉箭头右侧。
            if (!key.Contains("->"))
            {
                return (null, key);
            }
        }

        // 只取箭头左侧（源侧），右侧是目标表，不参与本表匹配。
        var left = key.Contains("->") ? key[..key.IndexOf("->", StringComparison.Ordinal)] : key;
        var idx = left.LastIndexOf('.');
        if (idx <= 0)
        {
            return (null, left);
        }

        return (left[..idx], left[(idx + 1)..]);
    }
}
