using BuildSystem.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace BuildSystem.ApiTests;

public sealed class SqlModelTests
{
    private static BuildSystemDbContext Context() => new(new DbContextOptionsBuilder<BuildSystemDbContext>()
        .UseSqlServer("Server=unused;Database=unused;Integrated Security=true").Options);

    [Fact]
    public void MigrationAndCurrentModelMatchWithoutConnectingToSql()
    {
        using var db = Context();
        Assert.NotEmpty(db.Database.GetMigrations());
        Assert.False(db.Database.HasPendingModelChanges());
    }
    [Fact]
    public void Prepared_budget_is_nullable_and_rollback_refuses_to_discard_pins()
    {
        using var db = Context();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261123074152_PendingArchiveCancellations";
        const string current = "20261208140000_PreparedCreationPermitBudget";
        var up = migrator.GenerateScript(previous, current, MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("ADD [PreparedReservedBytes] bigint NULL", up);
        Assert.Contains("CK_TargetCreationPermits_PreparedBudget", up);
        var down = migrator.GenerateScript(current, previous);
        Assert.Contains("[PreparedReservedBytes] IS NOT NULL", down);
        Assert.Contains("THROW 51000", down);
        Assert.True(down.IndexOf("THROW 51000", StringComparison.Ordinal) <
            down.IndexOf("DROP COLUMN [PreparedReservedBytes]", StringComparison.Ordinal));
    }

    [Fact]
    public void MigrationGeneratesSqlWithAtomicityConstraints()
    {
        using var db = Context();
        var sql = db.GetService<IMigrator>().GenerateScript();
        Assert.Contains("CREATE TABLE [EnvironmentRequests]", sql);
        Assert.Contains("Latin1_General_100_BIN2", sql);
        Assert.Contains("[RowVersion] rowversion", sql);
        Assert.Contains("CREATE UNIQUE INDEX [IX_EnvironmentRequests_OwnerId_IdempotencyKey]", sql);
        Assert.Contains("CREATE UNIQUE INDEX [IX_EnvironmentReservations_SqlServerId_SqlDbName]", sql);
    }
}
// end
