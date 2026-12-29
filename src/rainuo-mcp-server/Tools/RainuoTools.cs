using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tools;

/// <summary>
/// 雨诺 ERP 专属工具。核心增量是一个语义 lint（inspect_sql）与三个知识查询工具，
/// 把 VERIFIED_FACTS 的实测结论变成模型可直接消费的接口。
/// </summary>
[McpServerToolType]
public static class RainuoTools
{
    [McpServerTool(Name = "inspect_sql", ReadOnly = true)]
    [Description(
        "对一条 T-SQL 做语义审查（不执行、不连库）。专门拦截本库实测的陷阱：" +
        "（1）MaterielGuid 应关联 MATERIELCODE 而非 MATERIELGUID，后者必定 0 行；" +
        "（2）POSSellOut.CustomerGuid 与任何客户表 0 匹配，本库无客户维度；" +
        "（3）SUBPHK 与 SUBFHD 不是主从表，互相 JOIN 得 0 行；" +
        "（4）POSSellOut.Amount 对 71.7% 的 OMS 单恒为 0；" +
        "（5）AmountTax<0 的 91.7% 是 VIP 抵用券不是退货；" +
        "（6）WarehouseGuid 全表只有一个值 '1'；" +
        "（7）引用空表；" +
        "（8）大表缺少过滤条件。 " +
        "生成任何 SQL 后都应先调用本工具，把 error 级问题改掉再执行。")]
    public static CallToolResult InspectSql(
        SqlInspector inspector,
        [Description("待审查的 T-SQL 语句（单条 SELECT/WITH）。")] string sql)
    {
        try
        {
            var report = inspector.Inspect(sql);
            return JsonResult(new
            {
                ok = report.Ok,
                parseError = report.ParseError,
                findings = report.Findings.Select(f => new
                {
                    severity = f.Severity,
                    code = f.Code,
                    message = f.Message,
                    suggestion = f.Suggestion,
                    evidence = f.Evidence,
                    line = f.Line,
                    column = f.Column
                }),
                tables = report.Tables,
                columns = report.Columns,
                sqlHash = report.SqlHash,
                hint = report.Ok
                    ? "未发现阻断性问题。warning 级仍可能影响口径准确性，请在回答中说明所用口径。"
                    : "存在 error 级问题，按 suggestion 修正后重新审查。"
            });
        }
        catch (Exception ex)
        {
            return ErrorResult("INSPECT_FAILED", ex.Message, null);
        }
    }

    [McpServerTool(Name = "search_schema", ReadOnly = true)]
    [Description(
        "用中文业务词搜索对应的表和字段。解决「AI 不知道业务词对应哪张表」的问题。" +
        "支持：销售额 / 销量 / 订单数 / 退货 / 优惠券 / 商品 / 商品价格 / 门店 / 仓库 / " +
        "营业员 / 客户 / 线上订单 / 极速达 / 线下销售 / 单据 / 明细 / 库存 / 配货 / 发货 / " +
        "入库 / 采购 / 应付 / 字典。 " +
        "返回每个命中概念的候选表、相关度、以及实测证据（source=verified 表示已实测确认）。 " +
        "表不存在或为空的会明确告警。不确定表名时先用本工具，不要靠猜。")]
    public static async Task<CallToolResult> SearchSchema(
        SchemaSearchService service,
        [Description("业务关键词，如「销售额」「门店」「退货」「应收账款」")] string keyword,
        [Description("可选：只返回指定类别。销售 | 商品 | 门店 | 人员 | 客户 | 渠道 | 单据 | 库存 | 采购 | 财务 | 配置")] string? category = null,
        [Description("最多返回几个概念，默认 3，上限 10。")] int limit = 3,
        [Description("是否同时返回字段类型信息，默认 false。")] bool includeColumns = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await service.SearchAsync(keyword, category, limit, includeColumns, cancellationToken);
            return JsonResult(result);
        }
        catch (SqlMcpException ex)
        {
            return ErrorResult(ex.ErrorCode, ex.Message, ex.Detail);
        }
        catch (Exception ex)
        {
            return ErrorResult("SEARCH_FAILED", ex.Message, null);
        }
    }

    [McpServerTool(Name = "get_business_rules", ReadOnly = true)]
    [Description(
        "查询雨诺库的业务统计口径。topic 可选：sales（销售额三个口径）、return（退货判定）、" +
        "product（商品维度）、store（门店维度）、channel（渠道拆分）、all（全部）。" +
        "回答任何涉及金额/数量的问题前都应先查本工具，避免用错口径。")]
    public static CallToolResult GetBusinessRules(
        [Description("口径主题：sales | return | product | store | channel | all")] string topic = "all")
    {
        var t = (topic ?? "all").Trim().ToLowerInvariant();

        var sales = BusinessKnowledge.SalesCalibers.Select(c => new
        {
            name = c.Name,
            sql = c.Sql,
            amount2026 = c.Amount,
            note = c.Note
        });

        var result = new Dictionary<string, object?>
        {
            ["topic"] = t,
            ["caliberWarning"] = "三个口径相差约 9,000 万。回答「销售额」时必须说明用的是哪个，否则用户会误判。"
        };

        if (t is "sales" or "all")
        {
            result["salesCalibers"] = sales;
            result["totalOrders2026"] = 6_222_754;
            result["totalQuantity2026"] = 14_667_191;
        }

        if (t is "return" or "all")
        {
            result["returnRule"] = new
            {
                wrong = "AmountTax < 0 视为退货 —— 错误，91.7% 是 VIP 抵用券",
                correct = "AmountTax < 0 AND MaterielGuid NOT LIKE 'VIP%'",
                vipCoupon = new { rows = 4_180_933, amount = -79_250_075.07, share = "91.7%" },
                realReturn = new { rows = 376_897, amount = -10_070_967.75, share = "8.3%" },
                mixedOrders = 4_351_004
            };
        }

        if (t is "product" or "all")
        {
            result["productRule"] = new
            {
                joinOn = "ORGANIZATIONMATERIELINFO.MATERIELCODE = POSSellOutDetail.MaterielGuid",
                matchRate = "99.98% (14244/14247)",
                wrongApproach = "MATERIELGUID = MaterielGuid —— 实测 0 行",
                priceFields = new[] { "RETAILPRICE", "MEMBERPRICE" },
                note = "ORGANIZATIONMATERIELINFO 是机构×商品关系表，唯一键 MATERIELCODE+BRANCHGUID"
            };
        }

        if (t is "store" or "all")
        {
            result["storeRule"] = new
            {
                joinOn = "Organization.Guid = POSSellOut.BranchGuid",
                matchRate = "100% (579/579)",
                organizationGuidsAreUnique = true,
                organizationGuidIndexed = false,
                warnedOn = "Organization.Guid 无索引，大结果集 JOIN 会走扫描",
                warehouseFieldUnusable = "POSSellOut.WarehouseGuid 全表只有一个值 '1'，不能用"
            };
        }

        if (t is "channel" or "all")
        {
            result["channelRule"] = new
            {
                channel2026 = new[]
                {
                    new { channel = "线上 OMS", amount = 118_125_165.79, orders = 3_720_803, tables = "ONLINE_ORDER / ONLINE_ORDERDETAIL" },
                    new { channel = "线上 JS（极速达/京东）", amount = 52_172_662.07, orders = 2_489_131, tables = "JS_ORDER / JS_ORDERDETAIL" },
                    new { channel = "线下 POS", amount = 1_022_923.23, orders = 12_833, tables = "POSSellOut / POSSellOutDetail" }
                },
                detailJoin = new
                {
                    online = "ONLINE_ORDERDETAIL.MAINGUID = ONLINE_ORDER.GUID（100.0000%）",
                    js = "JS_ORDERDETAIL.MAINGUID = JS_ORDER.GUID（99.9998%）",
                    pos = "POSSellOutDetail.SellOutGuid = POSSellOut.Guid（99.98%）"
                }
            };
        }

        return JsonResult(result);
    }

    [McpServerTool(Name = "get_pitfalls", ReadOnly = true)]
    [Description(
        "返回本库全部已实测确认的陷阱清单，按危害分级（error=必定得 0 行 / warning=会算错数）。" +
        "开始分析一个不熟悉的业务域前先读一遍，可避免绝大多数返工。")]
    public static CallToolResult GetPitfalls(
        [Description("只返回指定级别：error | warning | all")] string severity = "all")
    {
        var level = (severity ?? "all").Trim().ToLowerInvariant();

        IEnumerable<object> Select(BusinessKnowledge.Fact[] facts, string kind) =>
            facts.Where(f => level is "all" || f.Severity.Equals(level, StringComparison.OrdinalIgnoreCase))
                 .Select(f => (object)new
                 {
                     kind,
                     key = f.Key,
                     severity = f.Severity,
                     message = f.Message,
                     suggestion = f.Suggestion,
                     evidence = f.Evidence
                 });

        var items = Select(BusinessKnowledge.BrokenJoins, "broken_join")
            .Concat(Select(BusinessKnowledge.MetricTraps, "metric_trap"))
            .ToList();

        return JsonResult(new
        {
            total = items.Count,
            databaseScale = new
            {
                tables = 2119,
                columns = 61343,
                totalRows = 578_015_967,
                sizeGb = 275,
                emptyTables = 1511,
                nonEmptyTables = 608,
                emptyRatio = "71.3%"
            },
            items,
            otherKnownTraps = new[]
            {
                "SUBFHD 26,811,114 行、DH 也 26,811,114 个去重值 —— 是明细级台账，不是单据头",
                "SUBPHK 7,539,480 行，同上；与 SUBFHD 的 DH 格式不同（GUID/KHDH vs 纯数字）",
                "SUBPHK.DH → PHK.DH 仅 14.9% 匹配，不可靠",
                "Organization.Guid 唯一（1641=1641）但无索引，仅有 Code_Organization(Code) 唯一索引",
                "无 PK 但命名 PK_* 的索引在若干表上是唯一索引而非 PK 约束",
                "全文检索在本库不可用；AI_read 无 VIEW DEFINITION，读不到视图/函数源码"
            }
        });
    }

    [McpServerTool(Name = "describe_rainuo_env", ReadOnly = true)]
    [Description(
        "返回当前连接环境与库的整体形态：服务器版本、库名、登录名、表/列/行数总量、" +
        "核心表清单与用途、渠道划分。第一次接触本库时先调用它建立整体认知。")]
    public static async Task<CallToolResult> DescribeRainuoEnv(
        SqlServerToolService service,
        [Description("可选：允许访问的库名，省略则用配置默认库。")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return await service.TestConnectionAsync(cancellationToken, database);
    }

    private static CallToolResult JsonResult(object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = json }],
            IsError = false
        };
    }

    private static CallToolResult ErrorResult(string code, string message, string? hint)
    {
        var json = JsonSerializer.Serialize(new
        {
            ok = false,
            errorCode = code,
            message,
            hint
        }, JsonOptions);

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = json }],
            IsError = true
        };
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
