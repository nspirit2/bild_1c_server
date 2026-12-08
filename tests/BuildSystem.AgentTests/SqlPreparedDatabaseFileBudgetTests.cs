using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedDatabaseFileBudgetTests
{
    private static readonly SqlPreparedDatabaseFile Rows = new(1, 0, 0, 1, 4, 1, false);
    private static readonly SqlPreparedDatabaseFile Log = new(2, 1, 0, 1, 2, 0, false);
    private const int Page = SqlPreparedDatabaseFileBudget.PageBytes;

    [Fact]
    public void Charges_maximum_of_every_file_including_secondary_and_log()
    {
        SqlPreparedDatabaseFile[] files = [Rows, Log, Rows with { FileId = 3 }];
        Assert.True(SqlPreparedDatabaseFileBudget.IsWithinReservation(files, 10 * Page));
        Assert.False(SqlPreparedDatabaseFileBudget.IsWithinReservation(files, 10 * Page - 1));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(long.MaxValue)]
    public void Fails_closed_on_missing_unbounded_or_overflowing_maximum(long max)
    {
        Assert.False(SqlPreparedDatabaseFileBudget.IsWithinReservation([Rows, Log with { MaxSizePages = max }], long.MaxValue));
    }

    [Fact]
    public void Rejects_ambiguous_or_incomplete_inventory()
    {
        foreach (var bad in new[] { Log with { FileId = 1 }, Log with { FileId = 0 }, Log with { Type = 0 },
                     Log with { Type = 2 }, Log with { State = 1 }, Log with { SizePages = 0 },
                     Log with { SizePages = 3 }, Log with { IsPercentGrowth = true }, Log with { Growth = -1 } })
            Assert.False(SqlPreparedDatabaseFileBudget.IsWithinReservation([Rows, bad], 100 * Page));
        Assert.False(SqlPreparedDatabaseFileBudget.IsWithinReservation([Log, Log with { FileId = 3 }], 100 * Page));
        Assert.False(SqlPreparedDatabaseFileBudget.IsWithinReservation([Rows], long.MaxValue));
        Assert.False(SqlPreparedDatabaseFileBudget.IsWithinReservation([Rows, Log], long.MinValue));
    }
}
