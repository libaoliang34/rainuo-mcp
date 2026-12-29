using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Tests;

public sealed class ToolRegistrationTests
{
    [Fact]
    public void AllRegisteredToolsRemainReadOnly()
    {
        var toolMethods = typeof(SqlServerMcpTools)
            .GetMethods()
            .Select(method => new
            {
                Method = method,
                Attribute = method.GetCustomAttributes(inherit: false)
                    .SingleOrDefault(attribute => attribute.GetType().Name == "McpServerToolAttribute")
            })
            .Where(item => item.Attribute is not null)
            .ToArray();

        Assert.Equal(19, toolMethods.Length);  // 白名单内的上游工具数
        Assert.Contains(toolMethods, tool => tool.Method.Name == nameof(SqlServerMcpTools.RunReadonlyQuery));
        foreach (var tool in toolMethods)
        {
            var readOnlyProperty = tool.Attribute!.GetType().GetProperty("ReadOnly");
            Assert.NotNull(readOnlyProperty);
            Assert.Equal(true, readOnlyProperty.GetValue(tool.Attribute));
        }
    }

    [Fact]
    public void ConfigureServerTools_DoesNotExposeDeploymentToolWhenDisabled()
    {
        var prodOptions = new SqlServerMcpOptions
        {
            Server = "prod-sql.example,1433",
            Database = "AppDb",
            AllowedDatabases = ["AppDb", "IntegrationDb", "AuditLogDb"],
            CredentialTarget = "sqlserver-mcp/prod"
        };

        using var provider = BuildProvider(prodOptions);
        var tools = provider.GetServices<McpServerTool>().ToArray();

        Assert.Equal(26, tools.Length);  // 19 上游 + 7 雨诺专属
        Assert.DoesNotContain(tools, t => t.ProtocolTool.Name == "deploy_tsql_script");
        Assert.All(tools, t => Assert.Equal(true, t.ProtocolTool.Annotations?.ReadOnlyHint));
    }

    [Fact]
    public void ConfigureServerTools_ExposesDeploymentToolOnlyWhenEnabledWithWritableDatabases()
    {
        var testOptions = new SqlServerMcpOptions
        {
            Server = "dev-sql.example,1433",
            Database = "AppDb_Dev",
            AllowedDatabases = ["AppDb_Dev", "AppDb_Archive", "AppDb_Test", "IntegrationDb_Dev"],
            CredentialTarget = "sqlserver-mcp/AppDb_Dev",
            Deployment = new DeploymentOptions
            {
                AllowModuleDeployment = true,
                AllowAdditiveTableDdl = true,
                WritableDatabases = ["AppDb_Dev", "AppDb_Test"]
            }
        };

        using var provider = BuildProvider(testOptions);
        var tools = provider.GetServices<McpServerTool>().ToArray();

        Assert.Equal(27, tools.Length);
        var deployTool = Assert.Single(tools, t => t.ProtocolTool.Name == "deploy_tsql_script");
        Assert.Equal(false, deployTool.ProtocolTool.Annotations?.ReadOnlyHint);
    }

    private static ServiceProvider BuildProvider(SqlServerMcpOptions options)
    {
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton<IWindowsCredentialReader, StubCredentialReader>();
        services.AddSingleton<SqlConnectionFactory>();
        services.AddSingleton<ReadonlySqlGuard>();
        services.AddSingleton<DdlDeploymentSqlGuard>();
        services.AddSingleton<SqlMetadataService>();
        services.AddSingleton<SqlServerToolService>();
        services.AddSingleton<ILogger>(new LoggerConfiguration().CreateLogger());

        var builder = services.AddMcpServer(o => o.ServerInstructions = McpHost.ServerInstructions).ConfigureToolCallFilter();
        SqlServerDeploymentTools.ConfigureServerTools(builder, options);
        return services.BuildServiceProvider();
    }

    private sealed class StubCredentialReader : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target)
            => throw new InvalidOperationException("Unexpected credential access during tool registration.");
    }
}
