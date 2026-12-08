using System.Globalization;
using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedDatabaseCreationBatchTests
{
    [Fact]
    public void Batch_checks_context_and_absence_and_uses_only_bounded_creation()
    {
        var plan = SqlPreparedDatabaseCreationPlan.Create(Guid.Parse("89abcdef-0123-4567-89ab-cdef12345678"), 1024L * 1024 * 1024);
        var sql = SqlPreparedDatabaseCreationBatch.Build(plan);
        Assert.Contains("DB_NAME() <> N'master' OR @@TRANCOUNT <> 0 OR (@@OPTIONS & 2) <> 0", sql);
        Assert.Contains("SELECT 1 FROM sys.databases WHERE name = N'bs_test_89abcdef0123456789abcdef12345678'", sql);
        Assert.Contains("CREATE DATABASE [bs_test_89abcdef0123456789abcdef12345678]", sql);
        Assert.Contains("InstanceDefaultDataPath", sql);
        Assert.Contains("InstanceDefaultLogPath", sql);
        Assert.Contains("REPLACE(@dataFile, N'''', N'''''')", sql);
        Assert.Contains("REPLACE(@logFile, N'''', N'''''')", sql);
        Assert.Contains("SIZE = 8MB, MAXSIZE = 768MB, FILEGROWTH = 8MB", sql);
        Assert.Contains("SIZE = 8MB, MAXSIZE = 256MB, FILEGROWTH = 8MB", sql);
        Assert.DoesNotContain("DROP DATABASE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ALTER DATABASE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Batch_does_not_depend_on_the_current_culture()
    {
        var plan = SqlPreparedDatabaseCreationPlan.Create(Guid.NewGuid(), 32L * 1024 * 1024);
        var expected = SqlPreparedDatabaseCreationBatch.Build(plan);
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            Assert.Equal(expected, SqlPreparedDatabaseCreationBatch.Build(plan));
        }
        finally { CultureInfo.CurrentCulture = original; }
    }
}
