namespace BuildSystem.Agent.Tools;

/// <summary>Local plan only. Does not confer SQL permissions, authorize execution or prove ownership.</summary>
public sealed class SqlPreparedDatabaseCreationPlan
{
    private const int PagesPerMiB = 128;
    private const int InitialMiB = 8;
    private const int GrowthMiB = 8;
    private const long MiB = 1024 * 1024;

    public Guid ReservationId { get; }
    public string DatabaseName => $"bs_test_{ReservationId:N}";
    public long ReservedBytes { get; }
    public int InitialSizeMiB => InitialMiB;
    public int FileGrowthMiB => GrowthMiB;

    private SqlPreparedDatabaseCreationPlan(Guid reservationId, long reservedBytes)
    {
        ReservationId = reservationId;
        ReservedBytes = reservedBytes;
    }

    public static SqlPreparedDatabaseCreationPlan Create(Guid reservationId, long reservedBytes)
    {
        if (reservationId == Guid.Empty) throw new ArgumentException("Invalid reservation.", nameof(reservationId));
        var totalMiB = reservedBytes / MiB;
        // Match the API reservation range; this accounting value is not a SQL file cap.
        if (totalMiB < 2 * InitialMiB || totalMiB > 2L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(reservedBytes), "Unsupported prepared database storage budget.");
        return new(reservationId, reservedBytes);
    }

    /// <summary>Strict comparison with the planned two-file layout; not a continuity or identity check.</summary>
    public bool MatchesFileLayout(IReadOnlyCollection<SqlPreparedDatabaseFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count != 2) return false;
        var data = false;
        var log = false;
        foreach (var file in files)
        {
            if (file.State != 0 || file.IsPercentGrowth || file.SizePages < InitialMiB * PagesPerMiB ||
                file.Growth != GrowthMiB * PagesPerMiB) return false;
            if (file.FileId == 1 && file.Type == 0) data = true;
            else if (file.FileId == 2 && file.Type == 1) log = true;
            else return false;
        }
        return data && log;
    }

    public override string ToString() => "SqlPreparedDatabaseCreationPlan [not executable]";
}
