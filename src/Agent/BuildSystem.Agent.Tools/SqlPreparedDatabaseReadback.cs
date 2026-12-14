using System.Data;
using System.Data.Common;

namespace BuildSystem.Agent.Tools;

/// <summary>One read-only batch on the prepared catalog. Does not open a connection, establish
/// provenance or verify the namespace hold. The caller must enforce those boundaries.</summary>
internal static class SqlPreparedDatabaseReadback
{
    internal const string MarkerPropertyName = "BuildSystem.PreparedDatabaseMarker";
    internal const string Query = SqlPreparedDatabaseCreationBatch.DemandChainingOff + "\n" + $$"""
        SELECT CONVERT(nvarchar(128),SERVERPROPERTY('MachineName')),
               COALESCE(CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName')),N'MSSQLSERVER'),
               d.name,d.database_id,d.create_date,d.state_desc,r.database_guid,r.family_guid,r.recovery_fork_guid,
               TRY_CONVERT(uniqueidentifier,CONVERT(nvarchar(36),
                   CASE WHEN SQL_VARIANT_PROPERTY(p.value,'BaseType') = N'uniqueidentifier' THEN p.value END)),
               d.collation_name,d.is_read_only,d.is_trustworthy_on,d.is_db_chaining_on,d.source_database_id
        FROM sys.databases AS d
        JOIN sys.database_recovery_status AS r ON r.database_id = d.database_id
        LEFT JOIN sys.extended_properties AS p ON p.class = 0 AND p.major_id = 0 AND p.minor_id = 0
            AND p.name COLLATE Latin1_General_100_BIN2 = N'{{MarkerPropertyName}}'
            AND DATALENGTH(p.name) = DATALENGTH(N'{{MarkerPropertyName}}')
        WHERE d.database_id = DB_ID();
        """ + "\n" + SqlPreparedDatabaseFileReader.Query;

    internal static async Task<(SqlPreparedDatabaseEvidence Evidence, IReadOnlyCollection<SqlPreparedDatabaseFile> Files)> ReadAsync(
        DbConnection connection, SqlPreparedDatabaseBinding binding, SqlPreparedDatabaseCreationPlan plan,
        Guid readId, string expectedMachine, string expectedInstance, int timeoutSeconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateScope(binding, plan, readId, expectedMachine, expectedInstance);
        if (connection.State != ConnectionState.Open ||
            !string.Equals(connection.Database, plan.DatabaseName, StringComparison.Ordinal) || timeoutSeconds is < 1 or > 60)
            throw new InvalidOperationException("PreparedDatabaseReadbackMismatch");
        (SqlPreparedDatabaseEvidence Evidence, IReadOnlyCollection<SqlPreparedDatabaseFile> Files) result;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = Query;
            command.CommandType = CommandType.Text;
            command.CommandTimeout = timeoutSeconds;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            result = await ParseAsync(reader, binding, plan, readId, expectedMachine, expectedInstance, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    internal static async Task<(SqlPreparedDatabaseEvidence Evidence, IReadOnlyCollection<SqlPreparedDatabaseFile> Files)> ParseAsync(
        DbDataReader reader, SqlPreparedDatabaseBinding binding, SqlPreparedDatabaseCreationPlan plan,
        Guid readId, string expectedMachine, string expectedInstance, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateScope(binding, plan, readId, expectedMachine, expectedInstance);
        if (reader.FieldCount != 15 || !await reader.ReadAsync(ct).ConfigureAwait(false) ||
            reader.GetValue(0) is not string machine || !string.Equals(machine, expectedMachine, StringComparison.OrdinalIgnoreCase) ||
            reader.GetValue(1) is not string instance || !string.Equals(instance, expectedInstance, StringComparison.OrdinalIgnoreCase) ||
            reader.GetValue(2) is not string name || !string.Equals(name, plan.DatabaseName, StringComparison.Ordinal) ||
            reader.GetValue(3) is not int id || id <= 4 || reader.GetValue(4) is not DateTime created || created == default ||
            reader.GetValue(5) is not string state || state != "ONLINE" ||
            reader.GetValue(6) is not Guid databaseGuid || databaseGuid == Guid.Empty ||
            reader.GetValue(7) is not Guid family || family == Guid.Empty ||
            reader.GetValue(8) is not Guid fork || fork == Guid.Empty ||
            reader.GetValue(9) is not Guid marker || marker == Guid.Empty ||
            reader.GetValue(10) is not "Cyrillic_General_CI_AS" || reader.GetValue(11) is not false ||
            reader.GetValue(12) is not false || reader.GetValue(13) is not false || !reader.IsDBNull(14) ||
            await reader.ReadAsync(ct).ConfigureAwait(false) || !await reader.NextResultAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException("PreparedDatabaseReadbackMismatch");

        var files = await SqlPreparedDatabaseFileReader.ReadAsync(reader, plan, ct).ConfigureAwait(false);
        return (new(binding, readId, marker, new(name, id, created, state), new(databaseGuid, family, fork)), files);
    }

    private static void ValidateScope(SqlPreparedDatabaseBinding binding, SqlPreparedDatabaseCreationPlan plan,
        Guid readId, string expectedMachine, string expectedInstance)
    {
        if (binding?.Scope is not { } scope || plan is null || readId == Guid.Empty ||
            !ValidName(expectedMachine) || !ValidName(expectedInstance) ||
            scope.ReservationId != plan.ReservationId || binding.ReservedBytes != plan.ReservedBytes ||
            scope.OperationId == Guid.Empty || scope.PermitId == Guid.Empty || scope.AttemptId == Guid.Empty ||
            scope.TargetIncarnationId == Guid.Empty || scope.CanonicalClusterId == Guid.Empty ||
            scope.CanonicalSqlServerId == Guid.Empty || scope.EndpointMappingId == Guid.Empty)
            throw new InvalidOperationException("PreparedDatabaseReadbackMismatch");
    }

    private static bool ValidName(string? name) => name is { Length: > 0 and <= 128 } &&
        !char.IsWhiteSpace(name[0]) && !char.IsWhiteSpace(name[^1]) && !name.Any(char.IsControl);
}
