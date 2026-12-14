using System.Data;
using BuildSystem.Agent.Tools;
using Microsoft.Data.SqlClient;
using Xunit;

namespace BuildSystem.AgentTests;

// Only the job-local disposable SQL Server service may run this fixture.
// Its container owns the lifetime of the random database and login; never drop by name.
public sealed class SqlPreparedRegistrationContainerTests
{
    private sealed class ContainerFactAttribute : FactAttribute
    {
        public ContainerFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("BS_MAPPING_CI") != "job-service")
                Skip = "Requires the SQL integration job's disposable service.";
        }
    }

    [ContainerFact]
    public async Task Maps_db_owner_only_in_fresh_database_and_detects_role_loss()
    {
        Assert.Equal("true", Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        Assert.Equal("true", Environment.GetEnvironmentVariable("BUILDSYSTEM_TEST_SQL_ALLOW_CREATE"));
        var container = Environment.GetEnvironmentVariable("BS_MAPPING_CONTAINER") ?? "";
        Assert.Matches("^[0-9a-f]{64}$", container);
        var cs = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("BUILDSYSTEM_TEST_SQL"))
            { Pooling = false, ConnectRetryCount = 0 };
        Assert.Equal("localhost,1433", cs.DataSource);
        Assert.Equal("master", cs.InitialCatalog);
        await using var master = new SqlConnection(cs.ConnectionString);
        await master.OpenAsync();
        await using var command = master.CreateCommand();
        command.CommandText = "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('MachineName'))";
        Assert.Equal(container[..12], (string?)await command.ExecuteScalarAsync(), ignoreCase: true);

        var plan = SqlPreparedDatabaseCreationPlan.Create(Guid.NewGuid(), 128L * 1024 * 1024);
        var name = plan.DatabaseName;
        var login = $"rac_{Guid.NewGuid():N}";
        var password = $"Ci!7{Guid.NewGuid():N}";
        var marker = Guid.NewGuid();
        command.CommandText = $"CREATE LOGIN [{login}] WITH PASSWORD=N'{password}', CHECK_POLICY=ON;";
        await command.ExecuteNonQueryAsync();
        command.CommandText = $"SELECT SUSER_SID(N'{login}')";
        var sid = Assert.IsType<byte[]>(await command.ExecuteScalarAsync());
        Assert.Equal(16, sid.Length);
        // Pre-existing sibling with the same naming convention, only in the disposable service.
        var sibling = $"bs_test_{Guid.NewGuid():N}";
        var sentinel = Guid.NewGuid();
        command.CommandText = $"CREATE DATABASE [{sibling}];";
        await command.ExecuteNonQueryAsync();
        command.CommandText = $"""
            CREATE TABLE [{sibling}].dbo.control_row (Id uniqueidentifier NOT NULL PRIMARY KEY);
            INSERT INTO [{sibling}].dbo.control_row VALUES ('{sentinel:D}');
            SELECT database_guid FROM sys.database_recovery_status WHERE database_id = DB_ID(N'{sibling}');
            """;
        var siblingGuid = Assert.IsType<Guid>(await command.ExecuteScalarAsync());
        async Task AssertSiblingIntact()
        {
            await using var verify = master.CreateCommand();
            verify.CommandText = $"""
                SELECT r.database_guid, c.Id,
                    (SELECT COUNT(*) FROM [{sibling}].sys.database_principals WHERE sid = @sid OR name = N'bs_rac_user'),
                    (SELECT COUNT(*) FROM model.sys.database_principals WHERE sid = @sid OR name = N'bs_rac_user')
                FROM sys.database_recovery_status r CROSS JOIN [{sibling}].dbo.control_row c
                WHERE r.database_id = DB_ID(N'{sibling}');
                """;
            verify.Parameters.Add("@sid", SqlDbType.VarBinary, 16).Value = sid;
            await using var row = await verify.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal(siblingGuid, row.GetGuid(0));
            Assert.Equal(sentinel, row.GetGuid(1));
            Assert.Equal(0, row.GetInt32(2));
            Assert.Equal(0, row.GetInt32(3));
            Assert.False(await row.ReadAsync());
        }
        await AssertSiblingIntact();
        command.CommandText = $"""
            DECLARE @rc int;
            EXEC @rc=sys.sp_getapplock @Resource=N'BuildSystem:target-creation:{name}', @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=0;
            IF @rc < 0 THROW 51000, 'Missing fixture lock.', 1;
            SELECT CONVERT(int, @@SPID);
            """;
        var spid = Assert.IsType<int>(await command.ExecuteScalarAsync());
        await using var create = master.CreateCommand();
        // Exercise the agent batch, adapting only the four path separator literals for Linux.
        var windowsBatch = SqlPreparedDatabaseCreationBatch.Build(plan);
        const string separator = @"N'\'";
        Assert.Equal(5, windowsBatch.Split(separator, StringSplitOptions.None).Length);
        create.CommandText = windowsBatch.Replace(separator, "N'/'", StringComparison.Ordinal);
        create.Parameters.Add("@expectedSpid", SqlDbType.Int).Value = spid;
        create.Parameters.Add("@preparationMarker", SqlDbType.UniqueIdentifier).Value = marker;
        create.Parameters.Add("@registrationLogin", SqlDbType.NVarChar, 128).Value = login;
        var captured = create.Parameters.Add("@registrationSid", SqlDbType.VarBinary, 85);
        captured.Direction = ParameterDirection.InputOutput;
        var preflight = new SqlConnectionStringBuilder(cs.ConnectionString) { UserID = login, Password = password };
        async Task<byte[]> Authenticate()
        {
            await using var fresh = new SqlConnection(preflight.ConnectionString);
            await fresh.OpenAsync();
            return await SqlPreparedRegistrationRights.PreflightAsync(fresh, login, 15, default);
        }
        var authenticated = await Authenticate();
        Assert.Equal(sid, authenticated);
        captured.Value = Guid.NewGuid().ToByteArray();
        var changed = await Assert.ThrowsAsync<SqlException>(() => create.ExecuteNonQueryAsync());
        Assert.Contains("login not admitted", changed.Message);
        command.CommandText = $"SELECT COUNT(*) FROM sys.databases WHERE name=N'{name}'";
        Assert.Equal(0, await command.ExecuteScalarAsync());
        captured.Value = authenticated;
        try { await create.ExecuteNonQueryAsync(); }
        catch (SqlException error)
        {
            throw new InvalidOperationException($"MappingSqlFailure:{error.Number}:{error.LineNumber}:{error.State}");
        }
        var pinnedSid = Assert.IsType<byte[]>(captured.Value).ToArray();
        Assert.Equal(sid, pinnedSid);
        var duplicate = await Assert.ThrowsAsync<SqlException>(() => create.ExecuteNonQueryAsync());
        Assert.Equal(51000, duplicate.Number);
        Assert.Contains("target already exists", duplicate.Message);
        var binding = new SqlPreparedDatabaseBinding(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            plan.ReservationId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), plan.ReservedBytes);
        var observer = new SqlConnectionStringBuilder(cs.ConnectionString) { InitialCatalog = name };
        async Task<SqlPreparedDatabaseEvidence> Observe(SqlPreparedDatabaseEvidence? original = null)
        {
            await using var independent = new SqlConnection(observer.ConnectionString);
            await independent.OpenAsync();
            Assert.NotEqual(spid, independent.ServerProcessId);
            var readId = Guid.NewGuid();
            var (evidence, files) = await SqlPreparedDatabaseReadback.ReadAsync(independent, binding, plan,
                readId, container[..12], "MSSQLSERVER", 15, default);
            Assert.Equal(readId, evidence.ReadId);
            Assert.Equal(marker, evidence.PreparationMarker);
            Assert.True(plan.MatchesFileLayout(files));
            if (original is not null)
                Assert.True(SqlPreparedDatabaseContinuity.Matches(binding, plan, original, evidence, files));
            return evidence;
        }
        var created = await Observe();
        await using var mapping = master.CreateCommand();
        SqlPreparedRegistrationUserBatch.Bind(mapping, plan, spid, created.Database.DatabaseId,
            created.Recovery, marker, login, pinnedSid);
        var sidPin = mapping.Parameters["@expectedSid"];
        var markerPin = mapping.Parameters["@preparationMarker"];
        sidPin.Value = Guid.NewGuid().ToByteArray();
        async Task Reject(string reason)
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => mapping.ExecuteNonQueryAsync());
            Assert.Equal(51000, ex.Number);
            Assert.Contains(reason, ex.Message);
            Assert.Equal("master", master.Database);
            await using var verify = master.CreateCommand();
            verify.CommandText = $"""
                SELECT CASE WHEN DB_NAME() = N'master' AND @@TRANCOUNT = 0 AND @@SPID = @originalSpid
                    AND APPLOCK_MODE(N'public',N'BuildSystem:target-creation:{name}',N'Session') = N'Exclusive'
                    THEN 1 ELSE 0 END;
                """;
            verify.Parameters.Add("@originalSpid", SqlDbType.Int).Value = mapping.Parameters["@expectedSpid"].Value;
            Assert.Equal(1, await verify.ExecuteScalarAsync());
        }
        await Reject("identity unavailable");
        sidPin.Value = pinnedSid;
        markerPin.Value = Guid.NewGuid();
        await Reject("target mismatch: marker");
        markerPin.Value = marker;
        var forkPin = mapping.Parameters["@forkGuid"];
        var originalFork = forkPin.Value;
        forkPin.Value = Guid.NewGuid();
        await Reject("target mismatch");
        forkPin.Value = originalFork;
        // The unmodified SQL Server defaults must pass both independent readback and mapping.
        Assert.DoesNotContain("MAXSIZE", create.CommandText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("max_size", mapping.CommandText, StringComparison.OrdinalIgnoreCase);
        await Observe(created);
        try { await mapping.ExecuteNonQueryAsync(); }
        catch (SqlException error)
        {
            // Do not publish provider text, the connection string or generated credentials.
            throw new InvalidOperationException($"MappingSqlFailure:{error.Number}:{error.LineNumber}:{error.State}");
        }
        await Reject("already mapped");
        var notDedicated = await Assert.ThrowsAsync<SqlException>(Authenticate);
        Assert.Equal(51000, notDedicated.Number);
        Assert.Equal(24, notDedicated.State);
        var mapped = await Observe(created);
        cs.InitialCatalog = name;
        cs.UserID = login;
        cs.Password = password;
        async Task AssertProfile(SqlConnection connection)
        {
            await using var probe = connection.CreateCommand();
            probe.CommandText = """
                SELECT USER_NAME(), SCHEMA_NAME(), IS_MEMBER('db_owner'), IS_SRVROLEMEMBER('sysadmin'),
                    CASE WHEN EXISTS (SELECT 1 FROM sys.database_role_members
                        WHERE role_principal_id = DATABASE_PRINCIPAL_ID(N'db_owner')
                          AND member_principal_id = USER_ID()) THEN 1 ELSE 0 END,
                    HAS_DBACCESS(@sibling);
                """;
            probe.Parameters.Add("@sibling", SqlDbType.NVarChar, 128).Value = sibling;
            await using var row = await probe.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal("bs_rac_user", row.GetString(0));
            Assert.Equal("dbo", row.GetString(1));
            Assert.Equal(1, row.GetInt32(2));
            Assert.Equal(0, row.GetInt32(3));
            Assert.Equal(1, row.GetInt32(4));
            Assert.Equal(0, row.GetInt32(5));
        }
        await using var registration = new SqlConnection(cs.ConnectionString);
        await registration.OpenAsync();
        await AssertProfile(registration);
        var databaseId = (int)mapping.Parameters["@databaseId"].Value;
        async Task Check(byte[] expected)
        {
            await using var fresh = new SqlConnection(cs.ConnectionString);
            await fresh.OpenAsync();
            await SqlPreparedRegistrationRights.DemandAsync(fresh, name, databaseId, login, expected, 15, default);
        }
        try { await Check(sid); }
        catch (SqlException error)
        {
            throw new InvalidOperationException($"MappingSqlFailure:{error.Number}:{error.LineNumber}:{error.State}");
        }
        var mismatch = await Assert.ThrowsAsync<SqlException>(() => Check(Guid.NewGuid().ToByteArray()));
        Assert.Equal(51000, mismatch.Number);
        Assert.Equal(21, mismatch.State);
        await using (var probe = registration.CreateCommand())
        {
            probe.CommandText = "CREATE TABLE [dbo].[mapping_probe] (Id int NOT NULL);";
            await probe.ExecuteNonQueryAsync();
        }
        await registration.CloseAsync();
        await registration.OpenAsync();
        await AssertProfile(registration);
        await registration.CloseAsync();
        await Check(pinnedSid);
        var after = await Observe(created);
        Assert.NotEqual(mapped.ReadId, after.ReadId);
        await AssertSiblingIntact();
        // Negative fixture only: simulate a reused SQL login after the isolation assertions.
        command.CommandText = $"USE [{sibling}]; CREATE USER [fixture_reused] FOR LOGIN [{login}]; USE [master];";
        await command.ExecuteNonQueryAsync();
        var reused = await Assert.ThrowsAsync<SqlException>(() => Check(pinnedSid));
        Assert.Equal(51000, reused.Number);
        Assert.Equal(23, reused.State);
        command.CommandText = $"USE [{sibling}]; DROP USER [fixture_reused]; USE [master];";
        await command.ExecuteNonQueryAsync();
        await AssertSiblingIntact();
        await Check(pinnedSid);
        command.CommandText = $"USE [{name}]; ALTER ROLE [db_owner] DROP MEMBER [bs_rac_user]; USE [master];";
        await command.ExecuteNonQueryAsync();
        var missingRole = await Assert.ThrowsAsync<SqlException>(() => Check(pinnedSid));
        Assert.Equal(51000, missingRole.Number);
        Assert.Equal(22, missingRole.State);
    }
}
