using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedDatabaseContinuityTests
{
    private static readonly RacInfobaseCreationScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly SqlPreparedDatabaseCreationPlan Plan = SqlPreparedDatabaseCreationPlan.Create(Scope.ReservationId, 16 * 1024 * 1024);
    private static readonly SqlPreparedDatabaseBinding Binding = new(Scope, Plan.ReservedBytes);
    private static readonly SqlPreparedDatabaseEvidence Created = new(Binding, Guid.NewGuid(), Guid.NewGuid(),
        new(Plan.DatabaseName, 7, new DateTime(2026, 12, 8), "ONLINE"), new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
    private static readonly SqlPreparedDatabaseEvidence Observed = Created with { ReadId = Guid.NewGuid() };
    private static readonly SqlPreparedDatabaseFile[] Files = [new(1, 0, 0, 1024, 1024, 1024, false), new(2, 1, 0, 1024, 1024, 1024, false)];

    [Fact]
    public void Matches_only_a_distinct_correlated_read_with_the_expected_layout()
    {
        Assert.True(SqlPreparedDatabaseContinuity.Matches(Binding, Plan, Created, Observed, Files));
        Assert.False(SqlPreparedDatabaseContinuity.Matches(Binding, Plan, Created, Created, Files));
        Assert.True(SqlPreparedDatabaseContinuity.Matches(Binding, Plan, Created, Observed,
            [Files[0] with { SizePages = 4096, MaxSizePages = 0 }, Files[1] with { MaxSizePages = -1 }]));
        Assert.False(SqlPreparedDatabaseContinuity.Matches(Binding, Plan, Created, Observed,
            [Files[0], Files[1] with { Growth = 2048 }]));
    }

    [Fact]
    public void Rejects_swapped_attempt_mapping_budget_marker_and_database_identity()
    {
        foreach (var other in new[]
        {
            Observed with { Binding = Binding with { Scope = Scope with { AttemptId = Guid.NewGuid() } } },
            Observed with { Binding = Binding with { Scope = Scope with { EndpointMappingId = Guid.NewGuid() } } },
            Observed with { Binding = Binding with { ReservedBytes = Binding.ReservedBytes + 1 } },
            Observed with { PreparationMarker = Guid.NewGuid() },
            Observed with { ReadId = Guid.Empty },
            Observed with { Database = Observed.Database with { Name = Plan.DatabaseName.ToUpperInvariant() } },
            Observed with { Database = Observed.Database with { DatabaseId = 8 } },
            Observed with { Database = Observed.Database with { CreateDate = Observed.Database.CreateDate.AddSeconds(1) } },
            Observed with { Database = Observed.Database with { State = "OFFLINE" } },
            Observed with { Recovery = Observed.Recovery with { RecoveryForkGuid = Guid.NewGuid() } }
        })
            Assert.False(SqlPreparedDatabaseContinuity.Matches(Binding, Plan, Created, other, Files));
    }

    [Fact]
    public void Matching_evidence_with_missing_required_identity_still_fails()
    {
        foreach (var bad in new[]
        {
            Created with { PreparationMarker = Guid.Empty },
            Created with { Database = Created.Database with { DatabaseId = 4 } },
            Created with { Recovery = Created.Recovery with { FamilyGuid = Guid.Empty } },
            Created with { Binding = Binding with { Scope = Scope with { PermitId = Guid.Empty } } }
        })
            Assert.False(SqlPreparedDatabaseContinuity.Matches(bad.Binding, Plan, bad, bad with { ReadId = Guid.NewGuid() }, Files));
    }
}
