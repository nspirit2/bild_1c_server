using BuildSystem.Application;
using BuildSystem.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BuildSystem.ApiTests;

public sealed class PreparedSqlPermitBarrierTests
{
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
