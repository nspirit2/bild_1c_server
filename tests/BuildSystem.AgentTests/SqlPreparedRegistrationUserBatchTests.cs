using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedRegistrationUserBatchTests
{
    [Fact]
    public void Bind_copies_sid_and_rejects_reuse_without_opening_a_connection()
    {
        using var command = new Microsoft.Data.SqlClient.SqlCommand();
        var plan = SqlPreparedDatabaseCreationPlan.Create(Guid.NewGuid(), 32L * 1024 * 1024);
        var recovery = new SqlDatabaseRecoveryIdentity(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var sid = Guid.NewGuid().ToByteArray();
        var original = sid.ToArray();
        const string login = "ci_synthetic_registration";
        void Bind(byte[] bytes) => SqlPreparedRegistrationUserBatch.Bind(command, plan, 51, 7, recovery,
            Guid.NewGuid(), login, bytes);
        Assert.Throws<InvalidOperationException>(() => Bind(new byte[16]));
        Assert.Throws<InvalidOperationException>(() => Bind(new byte[17]));
        Assert.Empty(command.Parameters);
        Bind(sid);
        Array.Clear(sid);
        Assert.Equal(original, Assert.IsType<byte[]>(command.Parameters["@expectedSid"].Value));
        Assert.Equal(login, command.Parameters["@registrationLogin"].Value);
        Assert.DoesNotContain(login, command.CommandText);
        Assert.Throws<InvalidOperationException>(() => Bind(original));
        Assert.Equal(8, command.Parameters.Count);
        Assert.Null(command.Connection);
    }

    [Fact]
    public void Mapping_requires_session_identity_marker_and_budget_before_adding_db_owner()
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
            "CREATE USER [bs_rac_user] FOR LOGIN ",
            "QUOTENAME(@registrationLogin)",
            "WITH DEFAULT_SCHEMA = [dbo];",
            "EXEC sys.sp_executesql @mapping;",
            "authentication_type = 1 AND sid = @expectedSid",
            "ALTER ROLE [db_owner] ADD MEMBER [bs_rac_user];",
            "sys.database_role_members",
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
        foreach (var prohibited in new[] { "ALTER DATABASE", "CREATE LOGIN", "ALTER LOGIN", "ALTER SERVER ROLE", "CREATE SCHEMA", "[bs_rac]", "GRANT " })
            Assert.DoesNotContain(prohibited, sql, StringComparison.OrdinalIgnoreCase);
    }
}
