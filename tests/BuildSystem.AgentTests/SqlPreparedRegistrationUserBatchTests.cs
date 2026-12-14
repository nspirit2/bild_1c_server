using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedRegistrationUserBatchTests
{
    [Fact]
    public void Mapping_requires_session_identity_marker_and_budget_before_granting_local_permissions()
    {
        var plan = SqlPreparedDatabaseCreationPlan.Create(Guid.NewGuid(), 32L * 1024 * 1024);
        var sql = SqlPreparedRegistrationUserBatch.Build(plan);
        string[] ordered = [
            "@@SPID <> @expectedSpid",
            $"APPLOCK_MODE(N'public',N'BuildSystem:target-creation:{plan.DatabaseName}',N'Session')",
            "WHERE sid = @expectedSid AND is_disabled = 0",
            $"USE [{plan.DatabaseName}];",
            "BEGIN TRANSACTION;",
            "TRY_CONVERT(uniqueidentifier,value) = @preparationMarker",
            "d.owner_sid <> @expectedSid",
            "r.recovery_fork_guid = @forkGuid",
            "file_id = 1 AND type = 0 AND max_size = 3072",
            "file_id = 2 AND type = 1 AND max_size = 1024",
            "name = N'bs_rac_user' OR sid = @expectedSid",
            "QUOTENAME(@registrationLogin)",
            "EXEC sys.sp_executesql @mapping;",
            "authentication_type = 1 AND sid = @expectedSid",
            "CREATE SCHEMA [bs_rac] AUTHORIZATION [bs_rac_user];",
            "GRANT CONNECT, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION TO [bs_rac_user];",
            "COMMIT TRANSACTION;",
            "IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;",
        ];
        var offset = 0;
        foreach (var fragment in ordered)
        {
            var next = sql.IndexOf(fragment, offset, StringComparison.Ordinal);
            Assert.True(next >= 0, $"Missing or out-of-order fragment: {fragment}");
            offset = next + fragment.Length;
        }
        foreach (var prohibited in new[] { "ALTER DATABASE", "CREATE LOGIN", "ALTER LOGIN", "ALTER ROLE", "db_owner", "GRANT CONTROL", "WITH GRANT OPTION" })
            Assert.DoesNotContain(prohibited, sql, StringComparison.OrdinalIgnoreCase);
    }
}
