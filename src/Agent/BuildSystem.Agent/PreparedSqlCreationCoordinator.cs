using System.Data.Common;
using BuildSystem.Agent.Tools;

namespace BuildSystem.Agent;

/// <summary>Internal composition only. Callers must supply trusted, pinned observers and a
/// mode-aware server start exchange before execution. No worker or CLI is registered here.</summary>
internal sealed class PreparedSqlCreationCoordinator(
    AgentJournal journal, SqlTargetNamespaceGuard guard, RacInfobaseCreationRecipe builder,
    RacInfobaseCreationInvocation rac, TargetCreationOneShotOptions pins, TimeProvider clock)
{
    internal async Task<Guid?> RunAsync(TargetCreationIntent intent, TargetCreationPermitBinding permit,
        long reservedBytes, RacInfobaseCreationCredentials credentials,
        Func<CancellationToken, Task<TargetCreationExecutionClaimGrant>> claimOnce,
        Func<CancellationToken, Task> demandPairedAbsence, Func<CancellationToken, Task> demandRacAbsence,
        Func<CancellationToken, Task<DbConnection>> openTargetReader, string machine, string instance,
        int timeoutSeconds, CancellationToken ct)
    {
        TargetCreationRecord? owned = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!pins.Enabled || pins.TrustedAgentId != permit.AgentId || pins.EndpointMappingId != permit.EndpointMappingId ||
                pins.CanonicalClusterId != intent.CanonicalClusterId || pins.CanonicalSqlServerId != intent.CanonicalSqlServerId ||
                pins.RacObservationMappingId == Guid.Empty || pins.SqlObservationMappingId == Guid.Empty ||
                journal.GetTargetCreationIntent(intent.OperationId)?.Intent != intent ||
                journal.GetTargetCreationPermitBinding(intent.OperationId) != permit || timeoutSeconds is < 1 or > 60)
                return null;
            var plan = SqlPreparedDatabaseCreationPlan.Create(intent.ReservationId, reservedBytes);
            RacInfobaseCreationScope scope = new(intent.OperationId, permit.PermitId, permit.AttemptId,
                intent.ReservationId, intent.TargetIncarnationId, intent.CanonicalClusterId, intent.CanonicalSqlServerId,
                permit.EndpointMappingId!.Value);
            builder.Validate(scope, credentials);
            var binding = new SqlPreparedDatabaseBinding(scope, reservedBytes);
            var begun = journal.TryBeginPreparedTargetCreation(permit, 1, reservedBytes);
            if (!begun.NewlyRecorded) return null;
            owned = begun.Record;

            var lockScope = new SqlTargetNamespaceScope(scope.OperationId, scope.AttemptId, scope.ReservationId,
                scope.CanonicalSqlServerId, pins.SqlObservationMappingId);
            await using var lease = await guard.AcquireAsync(lockScope, ct).ConfigureAwait(false);
            await lease.CheckHeldAsync(ct).ConfigureAwait(false);
            await demandPairedAbsence(ct).ConfigureAwait(false);
            await lease.CheckHeldAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var started = clock.GetTimestamp();
            var claim = await claimOnce(ct).ConfigureAwait(false);
            if (claim is null || claim.PreparedReservedBytes != reservedBytes || claim.ClaimId == Guid.Empty ||
                claim.TargetIntent != intent || claim.ScopeBinding != permit || !claim.ServerIssued || !claim.NewlyIssued ||
                !claim.Executable || claim.RetryAllowed || !claim.ScheduledJobsMustRemainBlocked ||
                claim.IssuedAt < permit.IssuedAt || claim.ExpiresAt != permit.StartBefore ||
                claim.IssuedAt.Offset != TimeSpan.Zero || claim.ExpiresAt.Offset != TimeSpan.Zero)
                return null;
            var deadline = new ProcessLaunchDeadline(clock, started, claim.ExpiresAt - claim.IssuedAt);
            using var duration = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var remaining = claim.ExpiresAt - claim.IssuedAt - clock.GetElapsedTime(started);
            deadline.DemandNotExpired();
            duration.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);

            Task DemandLocal(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (journal.GetTargetCreationIntent(intent.OperationId) != owned ||
                    journal.GetTargetCreationPermitBinding(intent.OperationId) != permit)
                    throw new InvalidOperationException("PreparedSqlAttemptChanged");
                return Task.CompletedTask;
            }
            Task Reconcile()
            {
                if (owned is not null)
                {
                    journal.QuarantineTargetCreation(intent.OperationId, owned.Revision, "OutcomeUnknown");
                    owned = null;
                }
                return Task.CompletedTask;
            }
            // Ownership is transferred to the kernel only after it asks for the hold. The outer
            // lease also disposes on pre-kernel failures. The lease's disposal is idempotent.
            var hold = new PreparedDatabasePhysicalHold(binding, plan, lease, rac, deadline, machine, instance,
                timeoutSeconds, openTargetReader, DemandLocal, demandPairedAbsence, demandRacAbsence, Reconcile);
            return await PreparedDatabaseAttempt.RunAsync(new SingleHold(hold), binding, plan, builder,
                credentials, deadline, duration.Token).ConfigureAwait(false);
        }
        catch (Exception) { return null; }
        finally
        {
            // In-flight remains non-retryable even if reconciliation persistence fails.
            if (owned is not null)
            {
                try { journal.QuarantineTargetCreation(intent.OperationId, owned.Revision, "OutcomeUnknown"); }
                catch (Exception) { }
            }
        }
    }

    private sealed class SingleHold(IPreparedDatabaseAttemptHold hold) : IPreparedDatabaseAttemptSource
    {
        private int taken;
        public Task<IPreparedDatabaseAttemptHold> BeginOnceAsync(SqlPreparedDatabaseBinding binding, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (binding != hold.Binding || Interlocked.Exchange(ref taken, 1) != 0)
                throw new InvalidOperationException("PreparedSqlAttemptUnavailable");
            return Task.FromResult(hold);
        }
    }
}
