using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedDatabaseCreationPlanTests
{
    private const long MiB = 1024 * 1024;
    private static readonly Guid Reservation = Guid.Parse("deadbeef-0123-4567-89ab-cdef12345678");

    [Theory]
    [InlineData(16, 8, 8)]
    [InlineData(17, 9, 8)]
    [InlineData(1024, 768, 256)]
    [InlineData(2097152, 1572864, 524288)]
    public void Derives_exact_name_and_bounded_layout(long total, long data, long log)
    {
        var budget = total * MiB + MiB - 1;
        var plan = SqlPreparedDatabaseCreationPlan.Create(Reservation, budget);
        Assert.Equal(Reservation, plan.ReservationId);
        Assert.Equal("bs_test_deadbeef0123456789abcdef12345678", plan.DatabaseName);
        Assert.Equal(budget, plan.ReservedBytes);
        Assert.Equal(data, plan.DataMaxMiB);
        Assert.Equal(log, plan.LogMaxMiB);
        Assert.True((plan.DataMaxMiB + plan.LogMaxMiB) * MiB <= budget);
    }

    [Theory]
    [InlineData(long.MinValue)]
    [InlineData(0L)]
    [InlineData(16 * MiB - 1)]
    [InlineData(2097153 * MiB)]
    [InlineData(long.MaxValue)]
    public void Rejects_unsupported_budgets(long bytes) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlPreparedDatabaseCreationPlan.Create(Reservation, bytes));

    [Fact]
    public void Rejects_missing_reservation() =>
        Assert.Throws<ArgumentException>(() => SqlPreparedDatabaseCreationPlan.Create(Guid.Empty, 16 * MiB));

    [Fact]
    public void Matches_only_the_planned_file_ceiling_and_fixed_growth()
    {
        var plan = SqlPreparedDatabaseCreationPlan.Create(Reservation, 1024 * MiB);
        var data = new SqlPreparedDatabaseFile(1, 0, 0, 8 * 128, 768 * 128, 8 * 128, false);
        var log = new SqlPreparedDatabaseFile(2, 1, 0, 8 * 128, 256 * 128, 8 * 128, false);
        Assert.True(plan.MatchesFileLayout([log, data]));
        Assert.True(plan.MatchesFileLayout([data with { SizePages = 16 * 128 }, log]));
        Assert.False(plan.MatchesFileLayout([data with { SizePages = 7 * 128 }, log]));
        Assert.False(plan.MatchesFileLayout([data, log with { MaxSizePages = -1 }]));
        Assert.False(plan.MatchesFileLayout([data, log with { MaxSizePages = 255 * 128 }]));
        Assert.False(plan.MatchesFileLayout([data, log with { Growth = 0 }]));
        Assert.False(plan.MatchesFileLayout([data, log with { IsPercentGrowth = true }]));
        Assert.False(plan.MatchesFileLayout([data, log, data with { FileId = 3 }]));
    }
}
