using System.Globalization;
using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedDatabaseCreationBatchTests
{
    [Fact]
    public void Batch_checks_context_and_absence_and_leaves_file_maxima_to_sql_server()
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
        Assert.Equal(2, sql.Split("SIZE = 8MB, FILEGROWTH = 8MB", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("MAXSIZE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("max_size", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DROP DATABASE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ALTER DATABASE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Marker_is_parameterized_and_only_added_after_successful_create_under_same_lock()
    {
        var plan = SqlPreparedDatabaseCreationPlan.Create(Guid.NewGuid(), 32L * 1024 * 1024);
        // Raw string literals preserve source line endings (CRLF on Windows checkouts).
        var sql = SqlPreparedDatabaseCreationBatch.Build(plan).ReplaceLineEndings("\n");
        var expectedOrder = new[]
        {
            "IF @preparationMarker IS NULL",
            $"APPLOCK_MODE(N'public',N'BuildSystem:target-creation:{plan.DatabaseName}',N'Session')",
            "IF EXISTS (SELECT 1 FROM sys.databases",
            "IF NOT EXISTS (SELECT 1 FROM sys.configurations WHERE name = N'cross db ownership chaining'",
            "AND TRY_CONVERT(int, value_in_use) = 0 AND TRY_CONVERT(int, value) = 0)",
            "THROW 51000, 'Prepared database requires cross-database ownership chaining off.', 1;",
            "IF ISNULL(TRY_CONVERT(int, SERVERPROPERTY('IsIntegratedSecurityOnly')), 1) <> 0",
            "THROW 51000, 'Prepared registration requires SQL authentication.'",
            "IF ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION'), 0) <> 1",
            "OR NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'public' AND type = 'R')",
            "WHERE r.name = N'public' AND r.type = 'R' AND p.state <> 'D'",
            "AND NOT (p.state = 'G' AND ((p.class = 105 AND p.permission_name = N'CONNECT')",
            "OR (p.class = 100 AND p.permission_name = N'VIEW ANY DATABASE')",
            "WHERE l.name COLLATE Latin1_General_100_BIN2 = @registrationLogin",
            "AND l.sid <> 0x01 AND l.is_disabled = 0 AND l.is_policy_checked = 1",
            "AND NOT EXISTS (SELECT 1 FROM sys.server_role_members",
            "AND EXISTS (SELECT 1 FROM sys.server_permissions",
            "AND NOT EXISTS (SELECT 1 FROM sys.server_permissions",
            "AND (p.class <> 100 OR p.permission_name <> N'CONNECT SQL' OR p.state <> 'G')",
            "THROW 51000, 'Prepared registration login not admitted.', 1;",
            "IF ISNULL(HAS_DBACCESS(N'model'), 0) <> 1",
            "AND is_trustworthy_on = 0 AND is_db_chaining_on = 0",
            "FROM sys.databases WHERE owner_sid = @registrationSid",
            "FROM model.sys.database_principals",
            "WHERE sid = @registrationSid OR name = N'bs_rac_user'",
            "WHERE u.name = N'guest' AND p.class = 0 AND p.permission_name = N'CONNECT' AND p.state IN ('G','W')",
            "WHERE e.type_desc = N'CREATE_DATABASE' AND t.is_disabled = 0",
            "THROW 51000, 'Prepared database isolation preflight failed.', 31;",
            "IF (SELECT COUNT(*) FROM sys.master_files WHERE database_id = 3) <> 2",
            "AND type = 0 AND size BETWEEN 1 AND 1024",
            "AND type = 1 AND size BETWEEN 1 AND 1024",
            "THROW 51000, 'Prepared database model layout is incompatible.', 1;",
            "DECLARE @ddl nvarchar(max) = N'CREATE DATABASE",
            "BEGIN TRY",
            "EXEC @createResult = sys.sp_executesql @ddl;",
            "IF ISNULL(@createResult, -1) <> 0",
            $"APPLOCK_MODE(N'public',N'BuildSystem:target-creation:{plan.DatabaseName}',N'Session')",
            $"EXEC @markerResult = [{plan.DatabaseName}].sys.sp_addextendedproperty",
            $"@name = N'{SqlPreparedDatabaseReadback.MarkerPropertyName}', @value = @preparationMarker;",
            "IF ISNULL(@markerResult, -1) <> 0",
            "BEGIN CATCH\n    THROW;"
        };
        var offset = 0;
        foreach (var token in expectedOrder)
        {
            var index = sql.IndexOf(token, offset, StringComparison.Ordinal);
            Assert.True(index >= offset, $"Missing or out-of-order fragment: {token}");
            offset = index + token.Length;
        }
        Assert.DoesNotContain("sp_updateextendedproperty", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sp_dropextendedproperty", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Readback_rechecks_server_chaining_without_changing_configuration()
    {
        var query = SqlPreparedDatabaseReadback.Query;
        Assert.StartsWith(SqlPreparedDatabaseCreationBatch.DemandChainingOff, query, StringComparison.Ordinal);
        Assert.DoesNotContain("sp_configure", query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RECONFIGURE", query, StringComparison.OrdinalIgnoreCase);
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
