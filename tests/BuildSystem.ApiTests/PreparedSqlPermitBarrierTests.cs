using BuildSystem.Application;
using BuildSystem.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BuildSystem.ApiTests;

public sealed class PreparedSqlPermitBarrierTests
{
    [Theory]
    [InlineData(false, true, true, 33554432L, "PreparedSqlPermitDisabled")]
    [InlineData(true, false, true, 33554432L, "TargetCreationPermitDisabled")]
    [InlineData(true, true, true, 33554432L, "TargetCreationPermitDisabled", false)]
    [InlineData(true, true, true, 0L, "InvalidTargetCreationPermit")]
    public void Prepared_start_rejects_disabled_or_invalid_requests_before_sql(
        bool prepared, bool credentials, bool start, long budget, string code, bool enabled = true)
    {
        using var db = new BuildSystemDbContext(new DbContextOptionsBuilder<BuildSystemDbContext>().Options);
        var service = new SqlTargetCreationPermits(db, new()
        {
            Enabled = enabled, CredentialBindingEnabled = credentials, PreparedSqlEnabled = prepared, AgentStartEnabled = start
        }, new() { Enabled = true });
        var error = Assert.Throws<RequestRejectedException>(() =>
        {
            _ = service.RecordPreparedSqlAgentStartAsync("unused", Guid.NewGuid(), 1, Guid.NewGuid(), budget, default);
        });
        Assert.Equal(code, error.Code);
    }

    [Theory]
    [InlineData(false, true, 33554432L, "TargetCreationExecutionClaimDisabled")]
    [InlineData(true, false, 33554432L, "TargetCreationExecutionClaimDisabled")]
    [InlineData(true, true, 0L, "InvalidTargetCreationExecutionClaim")]
    public async Task Prepared_claim_checks_both_switches_and_budget_before_sql(
        bool claimEnabled, bool permitEnabled, long budget, string code)
    {
        using var db = new BuildSystemDbContext(new DbContextOptionsBuilder<BuildSystemDbContext>().Options);
        var claims = new SqlTargetCreationExecutionClaims(db,
            new() { Enabled = true, PreparedSqlEnabled = claimEnabled },
            new() { Enabled = true, AgentStartEnabled = true, CredentialBindingEnabled = true, PreparedSqlEnabled = permitEnabled },
            new() { Enabled = true }, new() { Enabled = true });
        var error = await Assert.ThrowsAsync<RequestRejectedException>(() => claims.ClaimPreparedSqlAsync(
            "unused", Guid.NewGuid(), 2, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), budget, default));
        Assert.Equal(code, error.Code);
    }

    [Theory]
    [InlineData(false, true, 33554432L, "TargetCreationCredentialResolutionDisabled")]
    [InlineData(true, false, 33554432L, "TargetCreationCredentialResolutionDisabled")]
    [InlineData(true, true, 0L, "InvalidTargetCreationCredentialResolution")]
    public async Task Prepared_credential_resolution_checks_mode_and_budget_before_sql(
        bool resolutionEnabled, bool permitEnabled, long budget, string code)
    {
        using var db = new BuildSystemDbContext(new DbContextOptionsBuilder<BuildSystemDbContext>().Options);
        var resolver = new SqlTargetCreationCredentialResolver(db,
            new() { Enabled = true, AgentStartEnabled = true, CredentialBindingEnabled = true, PreparedSqlEnabled = permitEnabled },
            new() { Enabled = true }, null!, new() { Enabled = true },
            new() { Enabled = true, PreparedSqlEnabled = resolutionEnabled });
        var error = await Assert.ThrowsAsync<RequestRejectedException>(() => resolver.ResolvePreparedSqlAsync(
            "unused", Guid.NewGuid(), 2, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), budget, default));
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void Prepared_read_has_a_separate_default_off_gate()
    {
        using var db = new BuildSystemDbContext(new DbContextOptionsBuilder<BuildSystemDbContext>().Options);
        var service = new SqlTargetCreationPermits(db, new()
        {
            Enabled = true, CredentialBindingEnabled = true, AgentReadEnabled = true
        }, new() { Enabled = true });
        var error = Assert.Throws<RequestRejectedException>(() =>
        {
            _ = service.GetPreparedSqlForAgentAsync("unused", Guid.NewGuid(), default);
        });
        Assert.Equal("PreparedSqlPermitDisabled", error.Code);
    }

    [Theory]
    [InlineData(false, true, true, "TargetCreationPermitDisabled")]
    [InlineData(true, false, true, "TargetCreationPermitDisabled")]
    [InlineData(true, true, false, "PreparedSqlPermitDisabled")]
    [InlineData(true, true, true, "InvalidTargetCreationPermit")]
    public void Prepared_issuance_checks_switches_and_credential_pins_before_sql(
        bool enabled, bool credentialBinding, bool prepared, string code)
    {
        using var db = new BuildSystemDbContext(new DbContextOptionsBuilder<BuildSystemDbContext>().Options);
        var service = new SqlTargetCreationPermits(db, new()
        {
            Enabled = enabled, CredentialBindingEnabled = credentialBinding, PreparedSqlEnabled = prepared
        }, new() { Enabled = true });
        var error = Assert.Throws<RequestRejectedException>(() =>
        {
            _ = service.IssuePreparedSqlAsync(new Actor(Guid.NewGuid(), true), Guid.NewGuid(), 1,
                Guid.NewGuid(), Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), default);
        });
        Assert.Equal(code, error.Code);
    }
}
