using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedDatabaseCreationPlanTests
{
    private const long MiB = 1024 * 1024;
    private static readonly Guid Reservation = Guid.Parse("deadbeef-0123-4567-89ab-cdef12345678");

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(1024)]
    [InlineData(2097152)]
    public void Preserves_exact_name_and_reservation_with_fixed_initial_size_and_growth(long total)
    {
        var budget = total * MiB + MiB - 1;
        var plan = SqlPreparedDatabaseCreationPlan.Create(Reservation, budget);
        Assert.Equal(Reservation, plan.ReservationId);
        Assert.Equal("bs_test_deadbeef0123456789abcdef12345678", plan.DatabaseName);
        Assert.Equal(budget, plan.ReservedBytes);
        Assert.Equal(8, plan.InitialSizeMiB);
        Assert.Equal(8, plan.FileGrowthMiB);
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

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(1023L)]
    [InlineData(4096L)]
    [InlineData(long.MaxValue)]
    public void Ignores_max_size_and_allows_files_to_grow_beyond_reserved_bytes(long max)
    {
        var plan = SqlPreparedDatabaseCreationPlan.Create(Reservation, 16 * MiB);
        var data = new SqlPreparedDatabaseFile(1, 0, 0, 8 * 128, max, 8 * 128, false);
        var log = new SqlPreparedDatabaseFile(2, 1, 0, 8 * 128, max, 8 * 128, false);
        Assert.True(plan.MatchesFileLayout([log, data]));
        Assert.True(plan.MatchesFileLayout([data with { SizePages = 32 * 128 }, log with { SizePages = 24 * 128 }]));
    }

    [Fact]
    public void Requires_only_online_primary_and_log_with_exact_ids_minimum_size_and_fixed_growth()
    {
        var plan = SqlPreparedDatabaseCreationPlan.Create(Reservation, 16 * MiB);
        var data = new SqlPreparedDatabaseFile(1, 0, 0, 1024, -1, 1024, false);
        var log = new SqlPreparedDatabaseFile(2, 1, 0, 1024, 0, 1024, false);
        Assert.True(plan.MatchesFileLayout([data, log]));
        Assert.False(plan.MatchesFileLayout([data]));
        Assert.False(plan.MatchesFileLayout([data, log, data with { FileId = 3 }]));
        Assert.False(plan.MatchesFileLayout([data, data]));
        Assert.False(plan.MatchesFileLayout([log, log]));
        Assert.False(plan.MatchesFileLayout([data with { FileId = 2 }, log with { FileId = 1 }]));
        foreach (var file in new[] { data, log })
        {
            var other = file == data ? log : data;
            foreach (var invalid in new[] { file with { FileId = 3 }, file with { Type = 2 }, file with { State = 1 },
                file with { SizePages = 1023 }, file with { Growth = 0 }, file with { Growth = 2048 },
                file with { IsPercentGrowth = true } })
                Assert.False(plan.MatchesFileLayout([invalid, other]));
        }
    }
}
