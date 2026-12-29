using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class VersionInfoTests
{
    [Fact]
    public void GetServerVersion_ReturnsAssemblyVersion()
    {
        var expected = typeof(SqlMetadataService).Assembly.GetName().Version?.ToString();

        Assert.NotNull(expected);
        Assert.Equal(expected, SqlMetadataService.GetServerVersion());
        // rainuo-mcp 以 1.0.0.0 起步，不再跟随上游 sqlserver-mcp 的 2.x
        Assert.Equal("1.0.0.0", expected);
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", SqlMetadataService.GetServerVersion());
    }
}
