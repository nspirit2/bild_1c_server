using System.Data.Common;

namespace BuildSystem.Agent.Tools;

/// <summary>Reads the fixed two-file catalog shape on an already-open target connection.
/// The caller must independently verify the endpoint, catalog identity and held namespace.
/// </summary>
internal static class SqlPreparedDatabaseFileReader
{
    internal const string Query = """
        SELECT file_id, CONVERT(int,type), CONVERT(int,state), CONVERT(bigint,size),
               CONVERT(bigint,max_size), CONVERT(bigint,growth), is_percent_growth
        FROM sys.database_files;
        """;

    internal static async Task<IReadOnlyCollection<SqlPreparedDatabaseFile>> ReadAsync(
        DbDataReader reader, SqlPreparedDatabaseCreationPlan plan, CancellationToken ct)
    {
        if (reader.FieldCount != 7) throw Invalid();
        var files = new SqlPreparedDatabaseFile[2];
        for (var index = 0; index < files.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) ||
                reader.GetValue(0) is not int id || reader.GetValue(1) is not int type ||
                reader.GetValue(2) is not int state || reader.GetValue(3) is not long size ||
                reader.GetValue(4) is not long maxSize || reader.GetValue(5) is not long growth ||
                reader.GetValue(6) is not bool percent)
                throw Invalid();
            files[index] = new(id, type, state, size, maxSize, growth, percent);
        }
        if (await reader.ReadAsync(ct).ConfigureAwait(false) || await reader.NextResultAsync(ct).ConfigureAwait(false) ||
            !plan.MatchesFileLayout(files))
            throw Invalid();
        ct.ThrowIfCancellationRequested();
        return Array.AsReadOnly(files);
    }

    private static InvalidOperationException Invalid() => new("PreparedDatabaseFileCatalogMismatch");
}
