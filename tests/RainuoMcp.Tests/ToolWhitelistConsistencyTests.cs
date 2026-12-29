using System.Reflection;
using ModelContextProtocol.Server;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

/// <summary>
/// 工具白名单一致性测试。
///
/// 为什么需要：ToolWhitelist 用的是字符串常量，写错一个字母不会编译报错，
/// 只会在运行时静默失效——工具明明注册了却不出现，或者白名单里的名字永远匹配不到。
/// 这组测试把这类错误前移到测试期。
/// </summary>
public sealed class ToolWhitelistConsistencyTests
{
    /// <summary>
    /// 收集所有 [McpServerToolType] 类里的工具名。
    /// 命名规则与 MCP C# SDK 一致：
    ///   - 显式 [McpServerTool(Name = "x")] 用该 Name
    ///   - 否则用方法名的 snake_case（SDK 默认行为）
    /// </summary>
    private static Dictionary<string, Type> CollectRegisteredToolNames()
    {
        var assembly = typeof(ToolWhitelist).Assembly;
        var result = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);

        var toolTypes = assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null);

        foreach (var type in toolTypes)
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            {
                var attr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attr is null)
                {
                    continue;
                }

                var name = attr.Name ?? ToSnakeCase(method.Name);
                result[name] = method.ReturnType;
            }
        }

        return result;
    }

    private static string ToSnakeCase(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length + 8);

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && name[i - 1] != '_')
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    [Fact]
    public void EveryWhitelistedTool_IsActuallyRegistered()
    {
        var registered = CollectRegisteredToolNames();

        var missing = ToolWhitelist.Allowed
            .Where(name => !registered.ContainsKey(name))
            .OrderBy(name => name)
            .ToArray();

        Assert.True(
            missing.Length == 0,
            "白名单中存在实际未注册的工具（写错名字会导致静默失效）：" +
            string.Join(", ", missing));
    }

    [Fact]
    public void Whitelist_DoesNotContainDuplicates_AndIsCaseInsensitiveDeduped()
    {
        // HashSet 构造时已去重，这里断言数量与源声明一致，
        // 防止将来误改成 List 后引入重复项。
        Assert.Equal(ToolWhitelist.Allowed.Count, ToolWhitelist.Allowed.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Whitelist_AllNamesAreLowerSnakeCase()
    {
        var bad = ToolWhitelist.Allowed
            .Where(name => name != name.ToLowerInvariant() || name.Contains('-') || name.Contains(' '))
            .ToArray();

        Assert.True(bad.Length == 0, "白名单项必须是小写 snake_case：" + string.Join(", ", bad));
    }

    [Fact]
    public void EveryWhitelistedTool_HasNonEmptyDescription()
    {
        var assembly = typeof(ToolWhitelist).Assembly;

        var described = assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(m => new
            {
                Name = m.GetCustomAttribute<McpServerToolAttribute>()!.Name ?? ToSnakeCase(m.Name),
                Description = m.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()?.Description
            })
            .Where(x => ToolWhitelist.Allowed.Contains(x.Name))
            .ToArray();

        // 白名单里的工具都必须在注册表里找到（上一条已断言），
        // 这条确保每个都有描述——AI 靠描述决定调用哪个工具。
        Assert.Equal(ToolWhitelist.Allowed.Count, described.Length);

        var noDescription = described
            .Where(x => string.IsNullOrWhiteSpace(x.Description))
            .Select(x => x.Name)
            .OrderBy(n => n)
            .ToArray();

        Assert.True(noDescription.Length == 0,
            "以下工具缺少 Description，AI 无法判断何时使用：" + string.Join(", ", noDescription));
    }

    [Fact]
    public void CoreRainuoTools_AreAllWhitelisted()
    {
        // 这些是雨诺场景的核心能力，被误删/改名会导致产品能力缺失，
        // 用断言锁住，防止将来重构时静默丢失。
        string[] mustHave =
        [
            "search_schema",      // 业务词 → 表
            "inspect_sql",        // 语义 lint
            "run_readonly_query", // 执行查询
            "describe_table",     // 表结构
            "sample_data",        // 抽样
            "get_business_rules", // 口径
            "get_pitfalls",       // 陷阱
        ];

        var missing = mustHave.Where(n => !ToolWhitelist.Allowed.Contains(n)).ToArray();

        Assert.True(missing.Length == 0, "核心工具从白名单中丢失：" + string.Join(", ", missing));
    }

    [Fact]
    public void Whitelist_ExcludesDbaOnlyTools()
    {
        // 明确断言这些 DBA 诊断工具不应暴露给数据分析场景。
        // 如果将来有人把它们加回白名单，这条会失败并提醒确认意图。
        string[] mustNotHave =
        [
            "get_query_store_summary",
            "get_query_store_plan",
            "compare_modules",
            "deploy_tsql_script",
            "inspect_report_payload",
        ];

        var present = mustNotHave.Where(n => ToolWhitelist.Allowed.Contains(n)).ToArray();

        Assert.True(present.Length == 0,
            "以下 DBA 工具不应出现在数据分析白名单中：" + string.Join(", ", present));
    }
}
