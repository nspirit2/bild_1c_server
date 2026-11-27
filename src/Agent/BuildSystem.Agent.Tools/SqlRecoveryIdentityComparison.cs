namespace BuildSystem.Agent.Tools;

public enum SqlRecoveryIdentityComparisonResult
{
    Unavailable,
    ScopeMismatch,
    ReusedObservationId,
    CatalogChanged,
    CatalogMatches
}

/// <summary>
/// Compares two already obtained SQL snapshots. Matching catalog values neither establish
/// freshness or provenance of either snapshot, nor prove ownership or permit restoration.
/// </summary>
public static class SqlRecoveryIdentityComparison
{
    public static SqlRecoveryIdentityComparisonResult Compare(SqlDatabaseRecoveryObservation? baseline,
        SqlDatabaseRecoveryObservation? current)
    {
        if (baseline?.Presence.Database is not { } first || current?.Presence.Database is not { } second ||
            baseline.RecoveryIdentity is null || current.RecoveryIdentity is null)
            return SqlRecoveryIdentityComparisonResult.Unavailable;

        var originalScope = baseline.Presence.Scope;
        var newScope = current.Presence.Scope;
        if ((originalScope with { ObservationId = newScope.ObservationId }) != newScope)
            return SqlRecoveryIdentityComparisonResult.ScopeMismatch;
        if (originalScope.ObservationId == newScope.ObservationId)
            return SqlRecoveryIdentityComparisonResult.ReusedObservationId;

        return first == second && baseline.RecoveryIdentity == current.RecoveryIdentity
            ? SqlRecoveryIdentityComparisonResult.CatalogMatches
            : SqlRecoveryIdentityComparisonResult.CatalogChanged;
    }
}
