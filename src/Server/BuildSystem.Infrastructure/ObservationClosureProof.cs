using BuildSystem.Contracts;

namespace BuildSystem.Infrastructure;

internal static class ObservationClosureProof
{
    // Historical evidence of settlement, not a live check for target presence. Staging is still held.
    internal static IQueryable<ObservationClosureRecord> Confirmed(BuildSystemDbContext db) =>
        from c in db.ObservationClosures
        join e in db.TestEnvironments on c.EnvironmentId equals e.Id
        join r in db.EnvironmentReservations on c.ReservationId equals r.Id
        join i in db.RestoreIntents on c.RestoreIntentId equals i.RestoreIntentId
        join q in db.EnvironmentRequests on e.RequestId equals q.Id
        join j in db.EnvironmentJobs on i.StageJobId equals j.Id
        join a in db.StagedArtifacts on i.ArtifactId equals a.ArtifactId
        join receipt in db.TargetObservationReceipts on c.EvidenceReceiptId equals receipt.ReceiptId
        join observation in db.TargetObservations on receipt.ObservationRequestId equals observation.ObservationRequestId
        where e.State == "ObservationClosed" && !e.HasUnsettledProvisioningOperation && e.ExpiresAt == null &&
              r.State == "Held" && r.StagingBytes > 0 && r.Id == e.ReservationId && r.OwnerId == e.OwnerId && r.PoolId == e.PoolId &&
              i.EnvironmentId == e.Id && i.ReservationId == r.Id && i.PoolId == r.PoolId && i.RequestId == q.Id &&
              !i.Executable && i.ScheduledJobsMustRemainBlocked &&
              q.State == "Pending" && q.EnvironmentId == e.Id && q.OwnerId == e.OwnerId && q.ProjectId == e.ProjectId && q.JobId == j.Id &&
              j.RequestId == q.Id && j.EnvironmentId == e.Id && j.Kind == "ObserveArchiveStage" && j.State == "StageCompleted" &&
              a.State == "ContentVerified" && a.JobId == j.Id && a.ReservationId == r.Id && a.AgentId == i.AgentId &&
              a.FencingToken == i.FencingToken && a.SizeBytes == r.StagingBytes &&
              observation.RestoreIntentId == i.RestoreIntentId && observation.EnvironmentId == e.Id &&
              observation.StageJobId == j.Id && observation.ReservationId == r.Id && observation.AgentId == i.AgentId &&
              observation.FencingToken == i.FencingToken && observation.TargetIncarnationId == i.TargetIncarnation &&
              observation.CanonicalClusterId == i.CanonicalClusterId && observation.CanonicalSqlServerId == i.CanonicalSqlServerId &&
              !observation.Executable && observation.ScheduledJobsMustRemainBlocked &&
              receipt.Outcome == (int)TargetObservationOutcome.BothObservedAbsent && !receipt.Executable &&
              receipt.ScheduledJobsMustRemainBlocked && receipt.ObservedAt >= observation.RequestedAt &&
              receipt.AcceptedAt >= receipt.ObservedAt && c.ClosedAt >= receipt.AcceptedAt &&
              db.AgentLeases.Any(l => l.JobId == j.Id && l.State == "Completed" && l.AgentId == i.AgentId && l.FencingToken == i.FencingToken) &&
              !db.AgentLeases.Any(l => l.JobId == j.Id && l.State != "Completed") &&
              !db.TargetCreationOperations.Any(o => o.RestoreIntentId == i.RestoreIntentId) &&
              !db.StageRetirementIntents.Any(s => s.EnvironmentId == e.Id || s.JobId == j.Id || s.ReservationId == r.Id) &&
              !db.StagingAllocationReleases.Any(s => s.ReservationId == r.Id)
        select c;
}
