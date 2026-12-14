using System.Data;
using System.Data.Common;
using System.Globalization;

namespace BuildSystem.Agent.Tools;

/// <summary>Inert candidate for an isolated registration test. Not an execution permit.
/// The SID must be pinned before CREATE, not discovered from the login after CREATE.</summary>
internal static class SqlPreparedRegistrationUserBatch
{
    internal static void Bind(DbCommand command, SqlPreparedDatabaseCreationPlan plan, int spid,
        int databaseId, SqlDatabaseRecoveryIdentity recovery, Guid marker, string login, byte[] sid)
    {
        if (command.Parameters.Count != 0 || spid <= 0 || databaseId <= 4 || recovery is null ||
            recovery.DatabaseGuid == Guid.Empty || recovery.FamilyGuid == Guid.Empty ||
            recovery.RecoveryForkGuid == Guid.Empty || marker == Guid.Empty ||
            string.IsNullOrWhiteSpace(login) || login.Length > 128 || sid is not { Length: 16 } || sid.All(b => b == 0))
            throw new InvalidOperationException("PreparedRegistrationPinsUnavailable");
        command.CommandType = CommandType.Text;
        command.CommandText = Build(plan);
        Add("@expectedSpid", DbType.Int32, spid);
        Add("@databaseId", DbType.Int32, databaseId);
        Add("@databaseGuid", DbType.Guid, recovery.DatabaseGuid);
        Add("@familyGuid", DbType.Guid, recovery.FamilyGuid);
        Add("@forkGuid", DbType.Guid, recovery.RecoveryForkGuid);
        Add("@registrationLogin", DbType.String, login, 128);
        Add("@expectedSid", DbType.Binary, sid.ToArray(), 16);
        Add("@preparationMarker", DbType.Guid, marker);

        void Add(string name, DbType type, object value, int size = 0)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.DbType = type;
            if (size != 0) parameter.Size = size;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    internal static string Build(SqlPreparedDatabaseCreationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var name = plan.DatabaseName;
        return string.Create(CultureInfo.InvariantCulture, $"""
            IF DB_NAME() <> N'master' THROW 51000, 'Prepared registration session unavailable.', 11;
            IF @@TRANCOUNT <> 0 OR (@@OPTIONS & 2) <> 0 THROW 51000, 'Prepared registration session unavailable.', 12;
            IF @expectedSpid IS NULL OR @@SPID <> @expectedSpid THROW 51000, 'Prepared registration session unavailable.', 13;
            IF ISNULL(APPLOCK_MODE(N'public',N'BuildSystem:target-creation:{name}',N'Session'),N'NoLock') <> N'Exclusive'
                THROW 51000, 'Prepared registration session unavailable.', 14;
            {SqlPreparedDatabaseCreationBatch.DemandChainingOff}
            IF @expectedSid IS NULL OR DATALENGTH(@expectedSid) <> 16 OR @registrationLogin IS NULL
                OR NOT EXISTS (SELECT 1 FROM sys.sql_logins WHERE sid = @expectedSid AND is_disabled = 0
                    AND is_policy_checked = 1 AND name COLLATE Latin1_General_100_BIN2 = @registrationLogin
                    AND DATALENGTH(name) = DATALENGTH(@registrationLogin))
                THROW 51000, 'Prepared registration identity unavailable.', 1;
            USE [{name}];
            BEGIN TRY
                BEGIN TRANSACTION;
                IF @preparationMarker IS NULL OR @preparationMarker = '00000000-0000-0000-0000-000000000000'
                    OR NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND major_id = 0 AND minor_id = 0
                        AND name COLLATE Latin1_General_100_BIN2 = N'{SqlPreparedDatabaseReadback.MarkerPropertyName}'
                        AND DATALENGTH(name) = DATALENGTH(N'{SqlPreparedDatabaseReadback.MarkerPropertyName}')
                        AND SQL_VARIANT_PROPERTY(value,'BaseType') = N'uniqueidentifier'
                        AND TRY_CONVERT(uniqueidentifier,value) = @preparationMarker)
                    THROW 51000, 'Prepared registration target mismatch: marker.', 2;
                IF NOT EXISTS (SELECT 1 FROM sys.databases d JOIN sys.database_recovery_status r ON d.database_id = r.database_id
                        WHERE d.database_id = DB_ID() AND d.database_id = @databaseId AND d.database_id > 4
                        AND d.name COLLATE Latin1_General_100_BIN2 = N'{name}' AND d.owner_sid <> @expectedSid
                        AND d.state = 0 AND d.is_read_only = 0 AND d.is_trustworthy_on = 0 AND d.is_db_chaining_on = 0
                        AND d.collation_name = N'Cyrillic_General_CI_AS' AND d.source_database_id IS NULL
                        AND r.database_guid = @databaseGuid AND r.family_guid = @familyGuid AND r.recovery_fork_guid = @forkGuid)
                    THROW 51000, 'Prepared registration target mismatch.', 1;
                IF (SELECT COUNT(*) FROM sys.database_files) <> 2
                    OR (SELECT COUNT(*) FROM sys.database_files WHERE state = 0 AND is_percent_growth = 0
                        AND size BETWEEN {plan.InitialSizeMiB * 128} AND max_size AND growth = {plan.FileGrowthMiB * 128}
                        AND ((file_id = 1 AND type = 0 AND max_size = {plan.DataMaxMiB * 128})
                          OR (file_id = 2 AND type = 1 AND max_size = {plan.LogMaxMiB * 128}))) <> 2
                    THROW 51000, 'Prepared registration file mismatch.', 1;
                IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'bs_rac_user' OR sid = @expectedSid)
                    THROW 51000, 'Prepared registration already mapped.', 1;
                DECLARE @mapping nvarchar(max) = N'CREATE USER [bs_rac_user] FOR LOGIN ' + QUOTENAME(@registrationLogin)
                    + N' WITH DEFAULT_SCHEMA = [dbo];';
                EXEC sys.sp_executesql @mapping;
                IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'bs_rac_user'
                    AND type = 'S' AND authentication_type = 1 AND sid = @expectedSid AND default_schema_name = N'dbo')
                    THROW 51000, 'Prepared registration SID mismatch.', 1;
                ALTER ROLE [db_owner] ADD MEMBER [bs_rac_user];
                IF NOT EXISTS (SELECT 1 FROM sys.database_role_members m
                    JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
                    JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
                    WHERE r.name = N'db_owner' AND r.is_fixed_role = 1
                      AND u.name = N'bs_rac_user' AND u.sid = @expectedSid)
                    THROW 51000, 'Prepared registration role mismatch.', 1;
                COMMIT TRANSACTION;
            END TRY
            BEGIN CATCH
                IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                USE [master];
                THROW;
            END CATCH;
            USE [master];
            """);
    }
}
