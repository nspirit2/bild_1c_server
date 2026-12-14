using System.Globalization;

namespace BuildSystem.Agent.Tools;

/// <summary>Inert candidate for an isolated registration test. Not an execution permit.
/// The SID must be pinned before CREATE, not discovered from the login after CREATE.</summary>
internal static class SqlPreparedRegistrationUserBatch
{
    internal static string Build(SqlPreparedDatabaseCreationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var name = plan.DatabaseName;
        return string.Create(CultureInfo.InvariantCulture, $"""
            IF DB_NAME() <> N'master' OR @@TRANCOUNT <> 0 OR (@@OPTIONS & 2) <> 0
                OR @expectedSpid IS NULL OR @@SPID <> @expectedSpid
                OR ISNULL(APPLOCK_MODE(N'public',N'BuildSystem:target-creation:{name}',N'Session'),N'NoLock') <> N'Exclusive'
                THROW 51000, 'Prepared registration session unavailable.', 1;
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
                    OR SCHEMA_ID(N'bs_rac') IS NOT NULL
                    THROW 51000, 'Prepared registration already mapped.', 1;
                DECLARE @mapping nvarchar(max) = N'CREATE USER [bs_rac_user] FOR LOGIN ' + QUOTENAME(@registrationLogin)
                    + N' WITH DEFAULT_SCHEMA = [bs_rac];';
                EXEC sys.sp_executesql @mapping;
                IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'bs_rac_user'
                    AND type = 'S' AND authentication_type = 1 AND sid = @expectedSid AND default_schema_name = N'bs_rac')
                    THROW 51000, 'Prepared registration SID mismatch.', 1;
                EXEC sys.sp_executesql N'CREATE SCHEMA [bs_rac] AUTHORIZATION [bs_rac_user];';
                GRANT CONNECT, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION TO [bs_rac_user];
                IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'bs_rac' AND principal_id = USER_ID(N'bs_rac_user'))
                    THROW 51000, 'Prepared registration schema mismatch.', 1;
                COMMIT TRANSACTION;
            END TRY
            BEGIN CATCH
                IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                THROW;
            END CATCH;
            USE [master];
            """);
    }
}
