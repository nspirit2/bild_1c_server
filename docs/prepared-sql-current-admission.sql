-- Read-only snapshot for the current stand. A diagnostic only, never permission to run.
-- Connect directly to BuildSystem using Integrated Security with validated TLS.
SET NOCOUNT ON;
IF ISNULL(UPPER(CONVERT(nvarchar(128),SERVERPROPERTY('MachineName'))),N'') <> N'SK-CICD-1C-01'
   OR SERVERPROPERTY('InstanceName') IS NOT NULL OR DB_NAME() <> N'BuildSystem'
   THROW 51000, 'Metadata endpoint mismatch.', 1;
IF ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'VIEW ANY DEFINITION'),0) <> 1
   OR ISNULL(HAS_DBACCESS(N'model'),0) <> 1
   THROW 51000, 'Insufficient catalog visibility.', 1;
DECLARE @pool uniqueidentifier='a287e145-959c-47ed-b12c-68d72833f94b';
DECLARE @login sysname=N'bs_prepared_rac_smoke';
SELECT SYSUTCDATETIME() AS CheckedUtc, p.Enabled, p.IsolationVerified,
       p.ResourceLimitVerified, p.ScheduledJobsSuppressionVerified,
       l.is_disabled AS LoginDisabled, l.is_policy_checked AS PasswordPolicy,
       DATALENGTH(l.sid) AS LoginSidBytes,
       CONVERT(int, SERVERPROPERTY('IsIntegratedSecurityOnly')) AS WindowsAuthOnly,
       (SELECT COUNT(*) FROM sys.server_permissions AS g WHERE g.grantee_principal_id=l.principal_id
        AND g.class=100 AND g.permission_name=N'CONNECT SQL' AND g.state='G') AS DirectConnectSql,
       (SELECT COUNT(*) FROM sys.configurations WHERE name=N'cross db ownership chaining'
        AND TRY_CONVERT(int,value)=0 AND TRY_CONVERT(int,value_in_use)=0) AS ChainingOff,
       (SELECT COUNT(*) FROM sys.master_files WHERE database_id=3) AS ModelFiles,
       (SELECT COUNT(*) FROM sys.master_files WHERE database_id=3 AND size BETWEEN 1 AND 1024
        AND ((file_id=1 AND type=0) OR (file_id=2 AND type=1))) AS ModelFilesWithinPlan,
       (SELECT COUNT(*) FROM sys.server_permissions AS g
        JOIN sys.server_principals AS r ON r.principal_id=g.grantee_principal_id
        WHERE r.name=N'public' AND r.type='R' AND g.state<>'D'
          AND NOT (g.state='G' AND ((g.class=105 AND g.permission_name=N'CONNECT')
            OR (g.class=100 AND g.permission_name=N'VIEW ANY DATABASE')))) AS UnexpectedPublicGrants,
       (SELECT COUNT(*) FROM sys.databases WHERE database_id=3 AND state=0
        AND is_trustworthy_on=0 AND is_db_chaining_on=0) AS ModelIsolationOk,
       (SELECT COUNT(*) FROM sys.databases WHERE owner_sid=l.sid) AS OwnedDatabases,
       (SELECT COUNT(*) FROM model.sys.database_principals AS u
        WHERE u.sid=l.sid OR u.name=N'bs_rac_user') AS InheritedMappings,
       (SELECT COUNT(*) FROM model.sys.database_permissions AS g
        JOIN model.sys.database_principals AS u ON u.principal_id=g.grantee_principal_id
        WHERE u.name=N'guest' AND g.class=0 AND g.permission_name=N'CONNECT'
          AND g.state IN ('G','W')) AS GuestConnectGrants,
       (SELECT COUNT(*) FROM sys.server_trigger_events AS e
        JOIN sys.server_triggers AS t ON t.object_id=e.object_id
        WHERE e.type_desc=N'CREATE_DATABASE' AND t.is_disabled=0) AS CreateTriggerCount,
       (SELECT COUNT(*) FROM sys.server_role_members AS m WHERE m.member_principal_id=l.principal_id) AS ExplicitRoles,
       (SELECT COUNT(*) FROM sys.server_permissions AS g WHERE g.grantee_principal_id=l.principal_id
        AND (g.class<>100 OR g.permission_name<>N'CONNECT SQL' OR g.state<>'G')) AS OtherDirectPermissions
FROM dbo.EnvironmentPools AS p CROSS JOIN sys.sql_logins AS l
WHERE p.Id=@pool AND l.name COLLATE Latin1_General_100_BIN2=@login AND DATALENGTH(l.name)=DATALENGTH(@login);
IF @@ROWCOUNT<>1 THROW 51000, 'Missing pool or login.', 1;
-- Do not grant guest access or add the login to model. Neither a template mapping nor
-- a database trigger establishes a safe, reservation-specific authorization mechanism.
