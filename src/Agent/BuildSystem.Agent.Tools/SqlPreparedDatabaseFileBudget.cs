namespace BuildSystem.Agent.Tools;

/// <summary>Raw sys.database_files metadata; size, max_size and fixed growth are in 8 KiB pages.</summary>
public readonly record struct SqlPreparedDatabaseFile(int FileId, int Type, int State,
    long SizePages, long MaxSizePages, long Growth, bool IsPercentGrowth);

/// <summary>
/// Validates the storage boundary of a proposed prepared database. Does not establish ownership,
/// freshness, permissions, CPU/I/O isolation or authority to register the database in RAC.
/// </summary>
public static class SqlPreparedDatabaseFileBudget
{
    public const int PageBytes = 8192;

    public static bool IsWithinReservation(IReadOnlyCollection<SqlPreparedDatabaseFile> files, long reservedBytes)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (reservedBytes < 2 * PageBytes || files.Count < 2) return false;

        // Work in pages and subtract before adding: malicious or damaged metadata cannot overflow.
        var remainingPages = reservedBytes / PageBytes;
        var seenIds = new HashSet<int>();
        var hasRows = false;
        var hasLog = false;
        foreach (var file in files)
        {
            if (file.FileId <= 0 || !seenIds.Add(file.FileId) || file.Type is not (0 or 1) || file.State != 0 ||
                file.SizePages <= 0 || file.MaxSizePages < file.SizePages || file.MaxSizePages > remainingPages ||
                file.Growth < 0 || file.IsPercentGrowth)
                return false;

            // SQL can only grow fixed-size files to MAXSIZE. A zero growth increment is valid.
            remainingPages -= file.MaxSizePages;
            hasRows |= file.Type == 0;
            hasLog |= file.Type == 1;
        }
        return hasRows && hasLog;
    }
}
