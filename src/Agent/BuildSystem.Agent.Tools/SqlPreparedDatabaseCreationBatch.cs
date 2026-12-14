using System.Globalization;

namespace BuildSystem.Agent.Tools;

/// <summary>Builds inert SQL text for the separate prepared-database path. It does not open a
/// connection or authorize execution. A trusted caller must hold the namespace guard, verify the
/// physical endpoint and current claim, and treat any uncertain execution as reconciliation only.</summary>
internal static class SqlPreparedDatabaseCreationBatch
{
    // DB_CHAINING OFF on the target alone cannot override the server-wide switch.
    internal const string DemandChainingOff = """
        IF NOT EXISTS (SELECT 1 FROM sys.configurations WHERE name = N'cross db ownership chaining'
            AND TRY_CONVERT(int, value_in_use) = 0 AND TRY_CONVERT(int, value) = 0)
            THROW 51000, 'Prepared database requires cross-database ownership chaining off.', 1;
        """;

    public static string Build(SqlPreparedDatabaseCreationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var name = plan.DatabaseName; // Only the fixed prefix and a GUID in N format.
        // SQL Server supplies the physical directories, not the agent or the permit. Escape them
        // as SQL string literals inside the dynamic batch; QUOTENAME would truncate at 128 chars.
        return string.Create(CultureInfo.InvariantCulture, $"""
            IF @preparationMarker IS NULL OR @preparationMarker = '00000000-0000-0000-0000-000000000000'
                THROW 51000, 'Missing prepared database marker.', 1;
            IF DB_NAME() <> N'master' OR @@TRANCOUNT <> 0 OR (@@OPTIONS & 2) <> 0
                THROW 51000, 'Invalid prepared database context.', 1;
            IF @expectedSpid IS NULL OR @@SPID <> @expectedSpid
                THROW 51000, 'Prepared database session mismatch.', 1;
            IF ISNULL(APPLOCK_MODE(N'public',N'BuildSystem:target-creation:{name}',N'Session'), N'NoLock') <> N'Exclusive'
                THROW 51000, 'Prepared database namespace not held.', 1;
            IF EXISTS (SELECT 1 FROM sys.databases WHERE name = N'{name}')
                THROW 51000, 'Prepared database target already exists.', 1;
            {DemandChainingOff}
            IF ISNULL(TRY_CONVERT(int, SERVERPROPERTY('IsIntegratedSecurityOnly')), 1) <> 0
                THROW 51000, 'Prepared registration requires SQL authentication.', 1;
            DECLARE @authenticatedSid varbinary(85) = @registrationSid;
            SET @registrationSid = NULL;
            SELECT @registrationSid = sid FROM sys.sql_logins
                WHERE name COLLATE Latin1_General_100_BIN2 = @registrationLogin AND DATALENGTH(sid) = 16;
            IF ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION'), 0) <> 1
                OR @registrationSid IS NULL OR @authenticatedSid IS NULL
                OR DATALENGTH(@authenticatedSid) <> 16 OR @authenticatedSid <> @registrationSid
                OR NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'public' AND type = 'R')
                OR EXISTS (
                    SELECT 1 FROM sys.server_permissions AS p
                    JOIN sys.server_principals AS r ON r.principal_id = p.grantee_principal_id
                    WHERE r.name = N'public' AND r.type = 'R' AND p.state <> 'D'
                      AND NOT (p.state = 'G' AND ((p.class = 105 AND p.permission_name = N'CONNECT')
                          OR (p.class = 100 AND p.permission_name = N'VIEW ANY DATABASE'))))
                OR NOT EXISTS (
                    SELECT 1 FROM sys.sql_logins AS l
                    WHERE l.name COLLATE Latin1_General_100_BIN2 = @registrationLogin
                      AND DATALENGTH(l.name) = DATALENGTH(@registrationLogin)
                      AND l.sid = @registrationSid
                      AND l.sid <> 0x01 AND l.is_disabled = 0 AND l.is_policy_checked = 1
                      AND NOT EXISTS (SELECT 1 FROM sys.server_role_members AS m WHERE m.member_principal_id = l.principal_id)
                      AND EXISTS (SELECT 1 FROM sys.server_permissions AS p WHERE p.grantee_principal_id = l.principal_id
                          AND p.class = 100 AND p.permission_name = N'CONNECT SQL' AND p.state = 'G')
                      AND NOT EXISTS (SELECT 1 FROM sys.server_permissions AS p WHERE p.grantee_principal_id = l.principal_id
                          AND (p.class <> 100 OR p.permission_name <> N'CONNECT SQL' OR p.state <> 'G')))
                THROW 51000, 'Prepared registration login not admitted.', 1;
            IF ISNULL(HAS_DBACCESS(N'model'), 0) <> 1
                OR NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id = 3 AND state = 0
                    AND is_trustworthy_on = 0 AND is_db_chaining_on = 0)
                OR EXISTS (SELECT 1 FROM sys.databases WHERE owner_sid = @registrationSid)
                OR EXISTS (SELECT 1 FROM model.sys.database_principals
                    WHERE sid = @registrationSid OR name = N'bs_rac_user')
                OR EXISTS (SELECT 1 FROM model.sys.database_permissions p
                    JOIN model.sys.database_principals u ON u.principal_id = p.grantee_principal_id
                    WHERE u.name = N'guest' AND p.class = 0 AND p.permission_name = N'CONNECT' AND p.state IN ('G','W'))
                OR EXISTS (SELECT 1 FROM sys.server_trigger_events e
                    JOIN sys.server_triggers t ON t.object_id = e.object_id
                    WHERE e.type_desc = N'CREATE_DATABASE' AND t.is_disabled = 0)
                THROW 51000, 'Prepared database isolation preflight failed.', 31;
            IF (SELECT COUNT(*) FROM sys.master_files WHERE database_id = 3) <> 2
                OR NOT EXISTS (SELECT 1 FROM sys.master_files WHERE database_id = 3 AND file_id = 1
                    AND type = 0 AND size BETWEEN 1 AND {plan.InitialSizeMiB * 128})
                OR NOT EXISTS (SELECT 1 FROM sys.master_files WHERE database_id = 3 AND file_id = 2
                    AND type = 1 AND size BETWEEN 1 AND {plan.InitialSizeMiB * 128})
                THROW 51000, 'Prepared database model layout is incompatible.', 1;
            DECLARE @data nvarchar(4000) = CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultDataPath')),
                    @log nvarchar(4000) = CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultLogPath'));
            IF NULLIF(@data, N'') IS NULL OR NULLIF(@log, N'') IS NULL
                THROW 51000, 'Prepared database directories unavailable.', 1;
            DECLARE @dataFile nvarchar(max) = CONVERT(nvarchar(max), @data) +
                    CASE WHEN RIGHT(@data, 1) = N'\' THEN N'' ELSE N'\' END + N'{name}.mdf',
                    @logFile nvarchar(max) = CONVERT(nvarchar(max), @log) +
                    CASE WHEN RIGHT(@log, 1) = N'\' THEN N'' ELSE N'\' END + N'{name}_log.ldf';
            DECLARE @ddl nvarchar(max) = N'CREATE DATABASE [{name}]
                ON PRIMARY (NAME = N''{name}'', FILENAME = N''' + REPLACE(@dataFile, N'''', N'''''') +
                N''', SIZE = {plan.InitialSizeMiB}MB, FILEGROWTH = {plan.FileGrowthMiB}MB)
                LOG ON (NAME = N''{name}_log'', FILENAME = N''' + REPLACE(@logFile, N'''', N'''''') +
                N''', SIZE = {plan.InitialSizeMiB}MB, FILEGROWTH = {plan.FileGrowthMiB}MB)
                COLLATE Cyrillic_General_CI_AS;';
            BEGIN TRY
                DECLARE @createResult int;
                EXEC @createResult = sys.sp_executesql @ddl;
                IF ISNULL(@createResult, -1) <> 0
                    THROW 51000, 'Prepared database creation did not complete.', 1;
                IF @@SPID <> @expectedSpid
                    THROW 51000, 'Prepared database session mismatch.', 1;
                IF ISNULL(APPLOCK_MODE(N'public',N'BuildSystem:target-creation:{name}',N'Session'), N'NoLock') <> N'Exclusive'
                    THROW 51000, 'Prepared database namespace not held.', 1;
                DECLARE @markerResult int;
                EXEC @markerResult = [{name}].sys.sp_addextendedproperty
                    @name = N'{SqlPreparedDatabaseReadback.MarkerPropertyName}', @value = @preparationMarker;
                IF ISNULL(@markerResult, -1) <> 0
                    THROW 51000, 'Prepared database marker was not recorded.', 1;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """);
    }
}
