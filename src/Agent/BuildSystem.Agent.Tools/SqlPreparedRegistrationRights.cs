using System.Data;
using System.Data.Common;

namespace BuildSystem.Agent.Tools;

internal static class SqlPreparedRegistrationRights
{
    // Run as the authenticated login itself, never under an administrator or EXECUTE AS.
    internal static async Task<byte[]> PreflightAsync(DbConnection connection, string login, int timeout, CancellationToken ct)
    {
        if (connection.State != ConnectionState.Open || connection.Database != "master" || timeout is < 1 or > 60 ||
            string.IsNullOrWhiteSpace(login) || login.Length > 128) throw Unavailable();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = timeout;
        command.CommandText = """
            IF DB_ID() <> 1 OR ORIGINAL_LOGIN() COLLATE Latin1_General_100_BIN2 <> @login
              OR DATALENGTH(ORIGINAL_LOGIN()) <> DATALENGTH(@login)
              OR SUSER_SNAME() COLLATE Latin1_General_100_BIN2 <> @login
              OR ISNULL(IS_SRVROLEMEMBER('sysadmin'), 1) <> 0
              OR ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DATABASE'), 0) <> 1
              OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL, 'SERVER')
                         WHERE permission_name NOT IN ('CONNECT SQL', 'VIEW ANY DATABASE'))
              OR EXISTS (SELECT 1 FROM sys.databases d WHERE d.database_id > 4
                  AND (d.state <> 0 OR d.user_access <> 0 OR ISNULL(HAS_DBACCESS(d.name), 1) <> 0))
              THROW 51000, 'Prepared login isolation preflight failed.', 24;
            SELECT SUSER_SID();
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@login";
        parameter.DbType = DbType.String;
        parameter.Size = 128;
        parameter.Value = login;
        command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.FieldCount != 1 ||
            reader.GetValue(0) is not byte[] { Length: 16 } sid || sid.All(b => b == 0) ||
            await reader.ReadAsync(ct).ConfigureAwait(false) || await reader.NextResultAsync(ct).ConfigureAwait(false))
            throw Unavailable();
        ct.ThrowIfCancellationRequested();
        return sid.ToArray();
    }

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
              AND default_schema_name = N'dbo')
          OR NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND owner_sid <> @sid
              AND is_trustworthy_on = 0 AND is_db_chaining_on = 0)
          THROW 51000, 'Prepared registration principal mismatch.', 21;

        IF ISNULL(IS_SRVROLEMEMBER('sysadmin'), 1) <> 0
          OR ISNULL(IS_MEMBER('db_owner'), 0) <> 1
          OR NOT EXISTS (SELECT 1 FROM sys.database_role_members m
              JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
              WHERE r.name = N'db_owner' AND r.is_fixed_role = 1 AND m.member_principal_id = USER_ID())
          OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL, 'SERVER')
                     WHERE permission_name NOT IN ('CONNECT SQL', 'VIEW ANY DATABASE'))
          OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'), 0) <> 1
          OR ISNULL(HAS_PERMS_BY_NAME(N'dbo', 'SCHEMA', 'ALTER'), 0) <> 1
          THROW 51000, 'Prepared registration rights mismatch.', 22;
        IF ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DATABASE'), 0) <> 1
          OR EXISTS (SELECT 1 FROM sys.databases d WHERE d.database_id > 4 AND d.database_id <> @databaseId
              AND (d.state <> 0 OR d.user_access <> 0 OR ISNULL(HAS_DBACCESS(d.name), 1) <> 0))
          THROW 51000, 'Prepared registration database isolation not verified.', 23;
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
