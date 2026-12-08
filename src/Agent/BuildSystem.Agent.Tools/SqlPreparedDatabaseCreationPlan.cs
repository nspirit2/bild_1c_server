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
    public long DataMaxMiB { get; }
    public long LogMaxMiB { get; }
    public int InitialSizeMiB => InitialMiB;
    public int FileGrowthMiB => GrowthMiB;

    private SqlPreparedDatabaseCreationPlan(Guid reservationId, long reservedBytes, long totalMiB)
    {
        ReservationId = reservationId;
        ReservedBytes = reservedBytes;
        LogMaxMiB = Math.Max(InitialMiB, totalMiB / 4);
        DataMaxMiB = totalMiB - LogMaxMiB;
    }

    public static SqlPreparedDatabaseCreationPlan Create(Guid reservationId, long reservedBytes)
    {
        if (reservationId == Guid.Empty) throw new ArgumentException("Invalid reservation.", nameof(reservationId));
        var totalMiB = reservedBytes / MiB;
        // Both files must fit their initial size. Keep file limits below SQL's 2 TiB log limit.
        if (totalMiB < 2 * InitialMiB || totalMiB > 2L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(reservedBytes), "Unsupported prepared database storage budget.");
        return new(reservationId, reservedBytes, totalMiB);
    }

    /// <summary>Strict comparison with the planned two-file layout; not a continuity or identity check.</summary>
    public bool MatchesFileLayout(IReadOnlyCollection<SqlPreparedDatabaseFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count != 2 || !SqlPreparedDatabaseFileBudget.IsWithinReservation(files, ReservedBytes))
            return false;
        foreach (var file in files)
        {
            var maxMiB = file.Type == 0 ? DataMaxMiB : LogMaxMiB;
            if (file.MaxSizePages != maxMiB * PagesPerMiB || file.SizePages < InitialMiB * PagesPerMiB ||
                file.Growth != GrowthMiB * PagesPerMiB)
                return false;
        }
        return true;
    }

    public override string ToString() => "SqlPreparedDatabaseCreationPlan [not executable]";
}
