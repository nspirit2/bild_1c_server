-- Read only. Use a fresh connection as the dedicated RAC SQL login to the newly
-- created database on an isolated test instance. Never use EXECUTE AS or a shared target.
-- Bind @expectedReservation uniqueidentifier, @expectedLogin nvarchar(128), and
-- @expectedSid varbinary(85) (the original 16-byte SID pinned before CREATE).
SET NOCOUNT ON;
DECLARE @expectedName nvarchar(128) = N'bs_test_' + LOWER(REPLACE(CONVERT(nvarchar(36), @expectedReservation), N'-', N''));
IF @expectedReservation IS NULL OR @expectedReservation = '00000000-0000-0000-0000-000000000000'
   OR DB_ID() <= 4 OR DB_NAME() COLLATE Latin1_General_100_BIN2 <> @expectedName
   OR DATALENGTH(DB_NAME()) <> DATALENGTH(@expectedName)
   OR NULLIF(@expectedLogin, N'') IS NULL OR ORIGINAL_LOGIN() IS NULL OR SUSER_SNAME() IS NULL
   OR ORIGINAL_LOGIN() COLLATE Latin1_General_100_BIN2 <> @expectedLogin
   OR SUSER_SNAME() COLLATE Latin1_General_100_BIN2 <> @expectedLogin
   OR DATALENGTH(ORIGINAL_LOGIN()) <> DATALENGTH(@expectedLogin)
   OR DATALENGTH(SUSER_SNAME()) <> DATALENGTH(@expectedLogin)
   OR ISNULL(DATALENGTH(@expectedSid), 0) <> 16 OR @expectedSid = 0x00000000000000000000000000000000
   OR ISNULL(SUSER_SID(), 0x) <> @expectedSid
   OR NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE principal_id = USER_ID()
                  AND principal_id > 4 AND name COLLATE Latin1_General_100_BIN2 = N'bs_rac_user'
                  AND type = 'S' AND authentication_type = 1 AND sid = @expectedSid
                  AND default_schema_name COLLATE Latin1_General_100_BIN2 = N'dbo')
   OR NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND owner_sid <> @expectedSid)
    THROW 51000, 'Unexpected test catalog, principal, default schema or database owner.', 1;

IF ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
   OR NOT EXISTS (SELECT 1 FROM sys.database_role_members AS m
                  JOIN sys.database_principals AS r ON r.principal_id = m.role_principal_id
                  WHERE m.member_principal_id = USER_ID() AND r.name = N'db_owner'
                    AND r.type = 'R' AND r.is_fixed_role = 1)
    THROW 51000, 'Required direct membership in db_owner not observed.', 1;

-- CONNECT SQL and the built-in public VIEW ANY DATABASE baseline are not admin rights.
-- The trusted observer must separately verify server-wide metadata and grants to public;
-- this diagnostic is limited to the running login's token and visible permissions.
IF ISNULL(IS_SRVROLEMEMBER(N'sysadmin'), 1) <> 0
   OR EXISTS (SELECT 1 FROM sys.login_token WHERE type = N'SERVER ROLE' AND name <> N'public')
   OR NOT EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL, N'SERVER') WHERE permission_name = N'CONNECT SQL')
   OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL, N'SERVER')
              WHERE permission_name NOT IN (N'CONNECT SQL', N'VIEW ANY DATABASE'))
   OR EXISTS (SELECT 1 FROM sys.server_permissions WHERE grantee_principal_id = SUSER_ID()
              AND NOT (class = 100 AND permission_name = N'CONNECT SQL' AND state = 'G'))
    THROW 51000, 'Excessive or unverifiable server rights.', 1;

IF ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DATABASE'), 0) <> 1
   OR EXISTS (SELECT 1 FROM sys.databases d WHERE d.database_id > 4 AND d.database_id <> DB_ID()
              AND (d.state <> 0 OR d.user_access <> 0 OR ISNULL(HAS_DBACCESS(d.name), 1) <> 0))
    THROW 51000, 'Other database access or incomplete visibility.', 23;

-- A point-in-time diagnostic, not proof of isolation, external quotas or readiness.
SELECT N'DirectDbOwnerObserved' AS Diagnostic;
