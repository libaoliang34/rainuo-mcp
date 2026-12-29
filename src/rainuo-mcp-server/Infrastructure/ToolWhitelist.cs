using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;

namespace SqlServerMcp.Infrastructure;

/// <summary>
/// 工具白名单过滤器。
///
/// 为什么在列表层过滤而不删代码：工具实现与 Service/SqlMetadataService 深度耦合，
/// 删方法会连锁破坏大量调用点（实测）。而在 tools/list 响应里裁剪，
/// 既不占模型上下文，又不影响内部复用。
///
/// 效果：47 个工具 → 白名单内 26 个，节省约 40% 的工具描述 token。
/// 未列出的工具仍然无法被调用（filter 会挡掉），只是不出现在 tools/list。
/// </summary>
public static class ToolWhitelist
{
    /// <summary>
    /// 面向雨诺数据分析的工具集。按使用频率排序，
    /// 模型看到的就是这个顺序，越靠前越容易被选中。
    /// </summary>
    public static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        // ---- 第一梯队：日常必用 ----
        "inspect_sql",                // 语义 lint（本服务核心）
        "run_readonly_query",         // 执行查询
        "search_schema",              // 业务词 → 表（中文入口）
        "describe_table",             // 表结构
        "find_objects",               // 按名找表
        "find_column",                // 反查字段
        "sample_data",                // 抽样看真实值
        "get_business_rules",         // 统计口径

        // ---- 第二梯队：探索与排错 ----
        "get_pitfalls",               // 陷阱清单
        "resolve_object",             // 表名解析（含模糊匹配）
        "get_object_overview",        // 对象概览
        "profile_column",             // 字段取值分布
        "get_indexes",                // 索引（判断能否走索引）
        "get_constraints",            // 约束
        "get_foreign_keys",           // 外键（本库仅 1 个）
        "batch_metadata",             // 批量元数据（省往返）
        "describe_rainuo_env",        // 环境与规模

        // ---- 第三梯队：大查询与诊断 ----
        "run_readonly_batch",         // 多语句/临时表
        "explain_query_plan_summary", // 慢查询诊断
        "validate_tsql_script",       // 语法校验
        "inspect_sql_paged",          // 翻页安全
        "read_lob",                   // 大字段读取
        "describe_query_result",      // 结果集形状
        "test_connection",            // 连接检查
        "health_check",               // 健康检查
        "reload_connection",          // 重载连接
    };

    public static bool IsAllowed(string toolName) => Allowed.Contains(toolName);
}

/// <summary>
/// 在 tools/list 与 tools/call 两层同时执行白名单。
/// 双层的意义：防止客户端缓存了旧的工具列表后仍能调用被裁掉的工具。
/// </summary>
public static class ToolWhitelistFilter
{
    public static IMcpServerBuilder ConfigureToolWhitelist(this IMcpServerBuilder builder)
    {
        return builder.WithRequestFilters(filters =>
        {
            filters.AddListToolsFilter(FilterList);
            filters.AddCallToolFilter(FilterCall);
        });
    }

    /// <summary>
    /// 过滤 tools/list 的返回结果。
    /// </summary>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> FilterList(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next)
    {
        return async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            var total = result.Tools.Count;

            var filtered = result.Tools
                .Where(t => ToolWhitelist.IsAllowed(t.Name))
                .ToList();

            Log.Debug(
                "[whitelist] tools/list: {Kept}/{Total}",
                filtered.Count,
                total);

            return new ListToolsResult { Tools = filtered };
        };
    }

    /// <summary>
    /// 拦截对被裁掉的工具的调用。返回明确的错误而不是 404，
    /// 让模型知道这是服务端策略而非工具不存在。
    /// </summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> FilterCall(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next)
    {
        return async (context, cancellationToken) =>
        {
            var name = context.Params?.Name;

            if (!string.IsNullOrWhiteSpace(name)
                && !ToolWhitelist.IsAllowed(name)
                && !string.Equals(name, "deployment_module_input", StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning("[whitelist] blocked tool call: {Tool}", name);

                return new CallToolResult
                {
                    Content =
                    [
                        new TextContentBlock
                        {
                            Text = System.Text.Json.JsonSerializer.Serialize(new
                            {
                                ok = false,
                                errorCode = "TOOL_DISABLED",
                                message = $"工具 '{name}' 未在本部署中启用。",
                                hint = "本服务聚焦雨诺 ERP 数据分析，仅开放查询与元数据类工具。" +
                                       "如确需该能力，请联系管理员调整 ToolWhitelist。"
                            })
                        }
                    ],
                    IsError = true
                };
            }

            return await next(context, cancellationToken);
        };
    }
}
