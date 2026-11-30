using BuildSystem.Agent.Execution;

namespace BuildSystem.Agent.Tools;

public enum TargetRegistrationRecoveryCheckResult
{
    Unavailable,
    RegistrationMismatch,
    RecoveryScopeMismatch,
    ReusedObservationId,
    CatalogChanged,
    CatalogMatches
}

/// <summary>
/// Diagnostic composition only. No clock, provenance verification, emptiness or session check,
/// ownership transition, or restore authority. The caller must not adopt a manually registered target.
/// </summary>
public static class TargetRegistrationRecoveryCheck
{
    public static TargetRegistrationRecoveryCheckResult Compare(TargetRegistrationAssessmentScope expected,
        InfobaseRegistrationReadbackResult? rac, SqlDatabaseRecoveryObservation? baseline,
        SqlDatabaseRecoveryObservation? current)
    {
        if (rac is null || baseline?.RecoveryIdentity is null || current?.RecoveryIdentity is null)
            return TargetRegistrationRecoveryCheckResult.Unavailable;

        try
        {
            // The very same SQL read must participate in both checks; do not accept a separate
            // presence-only result describing a potentially different instance under the same name.
            TargetRegistrationAssessment.Assess(expected, rac, current.Presence);
        }
        catch (TargetRegistrationAssessmentException)
        {
            return TargetRegistrationRecoveryCheckResult.RegistrationMismatch;
        }

        if (baseline.Presence.Scope.ObservationId == expected.RegistrationScope.ObservationId)
            return TargetRegistrationRecoveryCheckResult.ReusedObservationId;
        return SqlRecoveryIdentityComparison.Compare(baseline, current) switch
        {
            SqlRecoveryIdentityComparisonResult.ScopeMismatch => TargetRegistrationRecoveryCheckResult.RecoveryScopeMismatch,
            SqlRecoveryIdentityComparisonResult.ReusedObservationId => TargetRegistrationRecoveryCheckResult.ReusedObservationId,
            SqlRecoveryIdentityComparisonResult.CatalogChanged => TargetRegistrationRecoveryCheckResult.CatalogChanged,
            SqlRecoveryIdentityComparisonResult.CatalogMatches => TargetRegistrationRecoveryCheckResult.CatalogMatches,
            _ => TargetRegistrationRecoveryCheckResult.Unavailable
        };
    }
}
