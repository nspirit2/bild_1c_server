-- Read only. Run in an isolated test database as the dedicated RAC SQL login itself.
-- Supply @expectedReservation uniqueidentifier and @expectedLogin nvarchar(128) as parameters.
-- Do not run with an administrator's connection, EXECUTE AS, or a shared target.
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
   OR NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE principal_id = USER_ID()
                  AND principal_id > 4 AND type = 'S' AND authentication_type = 1 AND sid = SUSER_SID())
    THROW 51000, 'Unexpected test catalog or principal.', 1;

IF ISNULL(IS_SRVROLEMEMBER('sysadmin'), 1) <> 0 OR ISNULL(IS_MEMBER('db_owner'), 1) <> 0
   OR ISNULL(IS_MEMBER('db_securityadmin'), 1) <> 0 OR ISNULL(IS_MEMBER('db_ddladmin'), 1) <> 0
   OR ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'CONTROL SERVER'), 1) <> 0
   OR ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY DATABASE'), 1) <> 0
   OR ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE'), 1) <> 0
   OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CONTROL'), 1) <> 0
   OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER'), 1) <> 0
   OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'TAKE OWNERSHIP'), 1) <> 0
   OR ISNULL(HAS_PERMS_BY_NAME(N'dbo', 'USER', 'IMPERSONATE'), 1) <> 0
   OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER ANY ROLE'), 1) <> 0
    THROW 51000, 'Excessive or unverifiable registration rights.', 1;

-- Neither an allow decision nor a proof that this 1C release supports the resulting role.
SELECT N'NoListedElevatedRights' AS Diagnostic,
       HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE') AS CanCreateTable,
       HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE VIEW') AS CanCreateView,
       HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE PROCEDURE') AS CanCreateProcedure;
