namespace SqlServerMcp.Sql;

/// <summary>
/// 业务语义词典：中文业务词 → 表/列。
///
/// 存在的意义：AI 听到「应收账款」「上个月卖了多少」，不知道对应哪张表。
/// db-semantic-mcp 用 LLM + 向量搜索解决，成本是一次 API 往返 + 需要 LLM key。
/// 这里用静态词典，零成本、零延迟、结果可预测——对固定业务域（雨诺 ERP）更合适。
///
/// 每条映射都标注了来源：verified（实测确认）/ inferred（命名推断）。
/// </summary>
public static class SemanticDictionary
{
    public const string Verified = "verified";
    public const string Inferred = "inferred";

    /// <summary>一个业务概念 → 一组表/列，带权重与证据。</summary>
    public sealed record Concept(
        string Term,
        string[] Aliases,
        string Category,
        string Source,
        string Note,
        Entry[] Entries);

    /// <summary>概念到具体表/列的落点。Weight 越高排序越靠前。</summary>
    public sealed record Entry(string Table, string? Column, int Weight);

    /// <summary>
    /// 词典。按类别组织，便于维护。
    ///
    /// 维护规则：新增条目必须能回答「为什么是这个表」。禁止凭表名臆测。
    /// </summary>
    public static readonly Concept[] Concepts =
    [
        // ══════════ 销售 ══════════
        new(
            Term: "销售额",
            Aliases: ["营业额", "营收", "销售收入", "流水", "卖了多少", "销售金额", "amount", "sales"],
            Category: "销售",
            Source: Verified,
            Note: "POS 销售必须用明细表 AmountTax。主表 Amount 对 71.7% 的 OMS 单恒为 0。",
            Entries:
            [
                new("POSSellOutDetail", "AmountTax", 100),
                new("POSSellOut", "Amount", 30),
                new("ONLINE_ORDERDETAIL", null, 60),
                new("JS_ORDERDETAIL", null, 55),
            ]),
        new(
            Term: "销量",
            Aliases: ["数量", "卖出多少件", "销售数量", "quantity", "qty"],
            Category: "销售",
            Source: Verified,
            Note: "POSSellOutDetail.SingleQuantity 是唯一验证过的数量字段。",
            Entries:
            [
                new("POSSellOutDetail", "SingleQuantity", 100),
                new("ONLINE_ORDERDETAIL", null, 55),
                new("JS_ORDERDETAIL", null, 50),
            ]),
        new(
            Term: "订单数",
            Aliases: ["单量", "多少单", "笔数", "订单数量", "orders"],
            Category: "销售",
            Source: Verified,
            Note: "按 Guid 去重计数，不要用 COUNT(*)，明细表一行是一个商品。",
            Entries:
            [
                new("POSSellOut", "Guid", 100),
                new("ONLINE_ORDER", "GUID", 70),
                new("JS_ORDER", "GUID", 65),
            ]),
        new(
            Term: "退货",
            Aliases: ["退款", "退货率", "退单", "return", "refund"],
            Category: "销售",
            Source: Verified,
            Note: "关键陷阱：AmountTax < 0 的 91.7% 是 VIP 抵用券，不是退货。" +
                  "真实退货需加 AND MaterielGuid NOT LIKE 'VIP%'。",
            Entries:
            [
                new("POSSellOutDetail", "AmountTax", 100),
                new("POSSellOutDetail", "MaterielGuid", 90),
            ]),
        new(
            Term: "优惠券",
            Aliases: ["抵用券", "代金券", "VIP券", "赠品", "coupon", "voucher"],
            Category: "销售",
            Source: Verified,
            Note: "通过 MaterielGuid LIKE 'VIP%' 识别，占负数行 91.7%（418 万行 / -7925 万）。",
            Entries:
            [
                new("POSSellOutDetail", "MaterielGuid", 100),
                new("POSSellOutDetail", "AmountTax", 90),
            ]),

        // ══════════ 商品 ══════════
        new(
            Term: "商品",
            Aliases: ["产品", "货品", "SKU", "品项", "物料", "product", "item", "sku"],
            Category: "商品",
            Source: Verified,
            Note: "ORGANIZATIONMATERIELINFO 是机构×商品关系表（156 万行）。" +
                  "关联用 MATERIELCODE，不是 MATERIELGUID（后者 0 匹配）。",
            Entries:
            [
                new("ORGANIZATIONMATERIELINFO", "MATERIELCODE", 100),
                new("POSSellOutDetail", "MaterielGuid", 90),
            ]),
        new(
            Term: "商品价格",
            Aliases: ["零售价", "会员价", "价格", "单价", "price"],
            Category: "商品",
            Source: Verified,
            Note: "价格在机构×商品维度，同一商品在不同门店价格可能不同。",
            Entries:
            [
                new("ORGANIZATIONMATERIELINFO", "RETAILPRICE", 100),
                new("ORGANIZATIONMATERIELINFO", "MEMBERPRICE", 95),
                new("POSSellOutDetail", "RetailPrice", 50),
            ]),
        new(
            Term: "商品编码",
            Aliases: ["货号", "商品编号", "条码", "barcode", "code"],
            Category: "商品",
            Source: Verified,
            Note: "商品有三种标识：MATERIELCODE（业务主键）、HH（货号）、TJBH（统计编号）。",
            Entries:
            [
                new("ORGANIZATIONMATERIELINFO", "MATERIELCODE", 100),
                new("ORGANIZATIONMATERIELINFO", "HH", 80),
                new("POSSellOutDetail", "MaterielGuid", 85),
            ]),

        // ══════════ 门店/机构 ══════════
        new(
            Term: "门店",
            Aliases: ["店铺", "分店", "机构", "组织", "连锁店", "store", "shop", "branch", "org"],
            Category: "门店",
            Source: Verified,
            Note: "Organization 1,641 行（含总部/加盟/直营）。Guid 唯一但无索引，大结果集 JOIN 会走扫描。",
            Entries:
            [
                new("Organization", "Guid", 100),
                new("Organization", "Name", 95),
                new("POSSellOut", "BranchGuid", 90),
            ]),
        new(
            Term: "仓库",
            Aliases: ["库存地点", "库房", "warehouse", "stock location"],
            Category: "门店",
            Source: Verified,
            Note: "严重陷阱：POSSellOut.WarehouseGuid 全表只有一个值 '1'，不能作为仓库维度。" +
                  "仓库维度请改用 BranchGuid。",
            Entries:
            [
                new("SUBWAREHOUSE", "GUID", 100),
                new("STOCKBALANCE", "BRANCHGUID", 80),
            ]),
        new(
            Term: "营业员",
            Aliases: ["店员", "操作员", "收银员", "员工", "销售员", "operator", "staff", "employee"],
            Category: "人员",
            Source: Verified,
            Note: "POSSellOut.OperatorGuid → Operators.Guid 实测 99.6% 匹配（749/752）。" +
                  "注意 Employees 表是空的，不要用。",
            Entries:
            [
                new("Operators", "Guid", 100),
                new("Operators", "Name", 95),
                new("POSSellOut", "OperatorGuid", 90),
            ]),
        new(
            Term: "客户",
            Aliases: ["会员", "顾客", "消费者", "customer", "member", "vip"],
            Category: "客户",
            Source: Verified,
            Note: "本库无法做客户维度分析：POSSellOut.CustomerGuid 与任何客户表 0 匹配，" +
                  "VIPCODE/MemberGuid 全为空。GL_CUSTOM 有数据但挂不上。",
            Entries:
            [
                new("GL_CUSTOM", "Guid", 70),
                new("POSSellOut", "CustomerGuid", 30),
            ]),

        // ══════════ 渠道 ══════════
        new(
            Term: "线上订单",
            Aliases: ["电商", "网单", "OMS", "线上销售", "online order"],
            Category: "渠道",
            Source: Verified,
            Note: "ONLINE_ORDER ↔ ONLINE_ORDERDETAIL 通过 MAINGUID 100.0000% 匹配（1791 万行）。" +
                  "2026 全年 118,125,165.79 / 3,720,803 单。",
            Entries:
            [
                new("ONLINE_ORDER", "GUID", 100),
                new("ONLINE_ORDERDETAIL", "MAINGUID", 95),
                new("ONLINE_ORDER", "ORDERNO", 85),
            ]),
        new(
            Term: "极速达",
            Aliases: ["京东", "JS", "即时配送", "闪购", "美团"],
            Category: "渠道",
            Source: Verified,
            Note: "JS_ORDER ↔ JS_ORDERDETAIL 通过 MAINGUID 99.9998% 匹配。" +
                  "2026 全年 52,172,662.07 / 2,489,131 单。",
            Entries:
            [
                new("JS_ORDER", "GUID", 100),
                new("JS_ORDERDETAIL", "MAINGUID", 95),
                new("JS_ORDER", "ORDERNO", 85),
            ]),
        new(
            Term: "线下销售",
            Aliases: ["POS", "门店销售", "收银", "线下门店", "pos sale"],
            Category: "渠道",
            Source: Verified,
            Note: "2026 全年 1,022,923.23 / 12,833 单（门店自提/散单，占比很小）。",
            Entries:
            [
                new("POSSellOut", "Guid", 100),
                new("POSSellOutDetail", "SellOutGuid", 95),
            ]),

        // ══════════ 单据 ══════════
        new(
            Term: "单据",
            Aliases: ["单号", "凭单", "票据", "bill", "document", "voucher"],
            Category: "单据",
            Source: Verified,
            Note: "POSSellOut.BillNo 是单号。注意 Guid 以 'OMS_' 开头的 812 万张单主表金额恒为 0。",
            Entries:
            [
                new("POSSellOut", "BillNo", 100),
                new("POSSellOut", "Guid", 95),
                new("ONLINE_ORDER", "ORDERNO", 90),
                new("JS_ORDER", "ORDERNO", 85),
            ]),
        new(
            Term: "单据日期",
            Aliases: ["销售日期", "业务日期", "开单时间", "日期", "date", "bill date"],
            Category: "单据",
            Source: Verified,
            Note: "时间过滤首选 POSSellOut.BillDate。本库约 5.78 亿行，务必带日期范围。",
            Entries:
            [
                new("POSSellOut", "BillDate", 100),
                new("POSSellOut", "BillTime", 90),
                new("POSSellOutDetail", "BillDate", 85),
            ]),
        new(
            Term: "明细",
            Aliases: ["行项目", "商品明细", "明细行", "detail", "line item"],
            Category: "单据",
            Source: Verified,
            Note: "POSSellOutDetail.SellOutGuid → POSSellOut.Guid 实测 99.98% 匹配。",
            Entries:
            [
                new("POSSellOutDetail", "SellOutGuid", 100),
                new("ONLINE_ORDERDETAIL", "MAINGUID", 90),
                new("JS_ORDERDETAIL", "MAINGUID", 85),
            ]),

        // ══════════ 库存 ══════════
        new(
            Term: "库存",
            Aliases: ["存货", "结存", "库存量", "stock", "inventory"],
            Category: "库存",
            Source: Inferred,
            Note: "STOCKBALANCE 只有 5 个字段（HH/BRANCHGUID/SL/ISTRAN/TRANDATE），" +
                  "口径未验证（快照 or 流水未知）。使用前需抽样确认。",
            Entries:
            [
                new("STOCKBALANCE", "SL", 100),
                new("STOCKBALANCE", "HH", 90),
                new("subphkck", null, 50),
            ]),
        new(
            Term: "配货",
            Aliases: ["配货单", "调拨", "distribution"],
            Category: "库存",
            Source: Verified,
            Note: "SUBPHK 是独立台账（754 万行，DH 去重 754 万 = 明细级）。" +
                  "与 SUBFHD 无关联，DH 格式不同，切勿互相 JOIN。",
            Entries:
            [
                new("SUBPHK", "DH", 100),
                new("SUBPHK", "SUBBH", 85),
            ]),
        new(
            Term: "发货",
            Aliases: ["出库", "发货单", "发货明细", "shipment", "delivery"],
            Category: "库存",
            Source: Verified,
            Note: "SUBFHD 是明细级台账（2,681 万行，DH 去重等于行数）。" +
                  "SUBBH → Organization.Guid 实测 100% 匹配。",
            Entries:
            [
                new("SUBFHD", "DH", 100),
                new("SUBFHD", "SUBBH", 95),
            ]),
        new(
            Term: "入库",
            Aliases: ["采购入库", "收货", "inbound", "receiving"],
            Category: "采购",
            Source: Inferred,
            Note: "SUBRKD 是入库台账。口径未验证。",
            Entries:
            [
                new("SUBRKD", null, 100),
            ]),
        new(
            Term: "采购",
            Aliases: ["采购单", "进货", "purchase", "procurement"],
            Category: "采购",
            Source: Inferred,
            Note: "StockOrderForm / StockOrderFormDetail 是采购单据。口径未验证。",
            Entries:
            [
                new("StockOrderForm", null, 100),
                new("StockOrderFormDetail", null, 95),
            ]),

        // ══════════ 财务 ══════════
        new(
            Term: "应付",
            Aliases: ["应付账款", "欠款", "payable", "AP"],
            Category: "财务",
            Source: Inferred,
            Note: "GL_SUPER 只有 92 行。财务模块数据可能不完整。",
            Entries:
            [
                new("GL_SUPER", null, 100),
            ]),
        new(
            Term: "客户档案",
            Aliases: ["客户资料", "往来单位", "customer master"],
            Category: "财务",
            Source: Inferred,
            Note: "GL_CUSTOM 有数据，但与 POS 销售单无关联（CustomerGuid 0 匹配）。",
            Entries:
            [
                new("GL_CUSTOM", "Guid", 100),
                new("GL_CUSTOM", "Name", 95),
            ]),

        // ══════════ 配置/字典 ══════════
        new(
            Term: "字典",
            Aliases: ["数据字典", "枚举", "参数配置", "dictionary", "enum"],
            Category: "配置",
            Source: Inferred,
            Note: "DataItem 是通用字典表。BillType 等枚举的具体含义未验证。",
            Entries:
            [
                new("DataItem", null, 100),
            ]),
    ];

    /// <summary>
    /// 按中文/英文关键词匹配业务概念。返回按相关度降序。
    /// </summary>
    public static IEnumerable<(Concept Concept, int Score)> Match(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            yield break;
        }

        var q = keyword.Trim().ToLowerInvariant();

        // 拆词：中文按字切、英文按空格切，双向包含都算命中。
        var tokens = q
            .Split([' ', ',', '，', '、', '。', '?', '？'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length > 0)
            .ToArray();

        var scored = new List<(Concept, int)>();

        foreach (var concept in Concepts)
        {
            var score = 0;

            // 主词完全相等 → 最高分
            if (concept.Term.Equals(q, StringComparison.OrdinalIgnoreCase))
            {
                score += 1000;
            }
            else if (concept.Term.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || q.Contains(concept.Term, StringComparison.OrdinalIgnoreCase))
            {
                score += 500;
            }

            // 别名命中
            foreach (var alias in concept.Aliases)
            {
                if (alias.Equals(q, StringComparison.OrdinalIgnoreCase))
                {
                    score += 600;
                }
                else if (alias.Contains(q, StringComparison.OrdinalIgnoreCase)
                         || q.Contains(alias, StringComparison.OrdinalIgnoreCase))
                {
                    score += 300;
                }
            }

            // 多词查询时逐词累加
            foreach (var token in tokens)
            {
                if (token.Length < 2)
                {
                    continue;
                }

                if (concept.Term.Contains(token, StringComparison.OrdinalIgnoreCase)
                    || concept.Aliases.Any(a => a.Contains(token, StringComparison.OrdinalIgnoreCase)))
                {
                    score += 100;
                }
            }

            // 实测确认的概念优先于推断
            if (score > 0 && concept.Source == Verified)
            {
                score += 50;
            }

            if (score > 0)
            {
                scored.Add((concept, score));
            }
        }

        foreach (var item in scored.OrderByDescending(x => x.Item2))
        {
            yield return item;
        }
    }

    public static int ConceptCount => Concepts.Length;
}
