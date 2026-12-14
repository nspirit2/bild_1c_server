using System.Data;
using System.Data.Common;

namespace BuildSystem.Agent.Tools;

internal static class SqlPreparedRegistrationRights
{
    // Run as the authenticated login itself, never under an administrator or EXECUTE AS.
    internal const string CheckSql = """
        SET NOCOUNT ON;
        IF DB_ID() <> @databaseId OR DB_ID() <= 4
          OR DB_NAME() COLLATE Latin1_General_100_BIN2 <> @catalog
          OR DATALENGTH(DB_NAME()) <> DATALENGTH(@catalog)
          OR ORIGINAL_LOGIN() COLLATE Latin1_General_100_BIN2 <> @login
          OR DATALENGTH(ORIGINAL_LOGIN()) <> DATALENGTH(@login)
          OR SUSER_SNAME() COLLATE Latin1_General_100_BIN2 <> @login
          OR ISNULL(SUSER_SID(), 0x) <> @sid
          OR NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE principal_id = USER_ID()
              AND name = N'bs_rac_user' AND sid = @sid AND type = 'S' AND authentication_type = 1
              AND default_schema_name = N'bs_rac')
          OR NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'bs_rac' AND principal_id = USER_ID())
          THROW 51000, 'Prepared registration principal mismatch.', 21;

        IF ISNULL(IS_SRVROLEMEMBER('sysadmin'), 1) <> 0
          OR ISNULL(IS_MEMBER('db_owner'), 1) <> 0
          OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL, 'SERVER')
                     WHERE permission_name NOT IN ('CONNECT SQL', 'VIEW ANY DATABASE'))
          OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL, 'DATABASE')
                     WHERE permission_name NOT IN ('CONNECT', 'CREATE TABLE', 'CREATE VIEW', 'CREATE PROCEDURE',
                         'CREATE FUNCTION', 'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION', 'VIEW ANY COLUMN MASTER KEY DEFINITION'))
          OR (SELECT COUNT(*) FROM sys.fn_my_permissions(NULL, 'DATABASE')
              WHERE permission_name IN ('CONNECT', 'CREATE TABLE', 'CREATE VIEW', 'CREATE PROCEDURE', 'CREATE FUNCTION')) <> 5
          OR ISNULL(HAS_PERMS_BY_NAME(N'bs_rac', 'SCHEMA', 'ALTER'), 0) <> 1
          OR ISNULL(HAS_PERMS_BY_NAME(N'dbo', 'USER', 'IMPERSONATE'), 1) <> 0
          OR EXISTS (SELECT 1 FROM sys.schemas s CROSS APPLY sys.fn_my_permissions(QUOTENAME(s.name), 'SCHEMA') p
                     WHERE s.name <> N'bs_rac' AND p.permission_name IN ('ALTER', 'CONTROL', 'TAKE OWNERSHIP',
                           'INSERT', 'UPDATE', 'DELETE', 'EXECUTE'))
          THROW 51000, 'Prepared registration rights mismatch.', 22;
        SELECT CONVERT(int, 1);
        """;

    internal static async Task DemandAsync(DbConnection connection, string catalog, int databaseId, string login,
        byte[] sid, int timeoutSeconds, CancellationToken ct)
    {
        if (connection.State != ConnectionState.Open || databaseId <= 4 || sid.Length != 16 ||
            !string.Equals(connection.Database, catalog, StringComparison.Ordinal))
            throw Unavailable();
        await using var command = connection.CreateCommand();
        command.CommandText = CheckSql;
        command.CommandTimeout = timeoutSeconds;
        Add("@catalog", DbType.String, catalog, 128);
        Add("@databaseId", DbType.Int32, databaseId);
        Add("@login", DbType.String, login, 128);
        Add("@sid", DbType.Binary, sid.ToArray(), 16);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.FieldCount != 1 ||
            reader.GetValue(0) is not int value || value != 1 || await reader.ReadAsync(ct).ConfigureAwait(false) ||
            await reader.NextResultAsync(ct).ConfigureAwait(false)) throw Unavailable();
        ct.ThrowIfCancellationRequested();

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

    private static InvalidOperationException Unavailable() => new("PreparedRegistrationRightsUnavailable");
}
