using System.Data.Common;
using BuildSystem.Agent.Tools;

namespace BuildSystem.Agent;

/// <summary>Internal composition only. Callers must supply trusted, pinned observers and a
/// mode-aware server start exchange before execution. No worker or CLI is registered here.</summary>
internal sealed class PreparedSqlCreationCoordinator(
    AgentJournal journal, SqlTargetNamespaceGuard guard, RacInfobaseCreationRecipe builder,
    RacInfobaseCreationInvocation rac, TargetCreationOneShotOptions pins, TimeProvider clock,
    Func<RacInfobaseCreationCredentials, bool, CancellationToken, Task<DbConnection>> openRegistrationReader,
    Func<Guid, Guid, Guid, CancellationToken, Task> demandRacRegistration)
{
    internal async Task<Guid?> RunWithTransportAsync(TargetCreationIntent intent, TargetCreationPermitBinding permit,
        long reservedBytes, PreparedSqlLoginPin login, TargetCreationCredentialHttpClient credentials,
        TargetCreationPermitHttpClient permits, TargetCreationExecutionClaimHttpClient claims,
        Func<CancellationToken, Task> demandPairedAbsence, Func<CancellationToken, Task> demandRacAbsence,
        Func<CancellationToken, Task<DbConnection>> openTargetReader, string machine, string instance,
        int timeoutSeconds, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!MatchesHost(intent, permit, timeoutSeconds) ||
                journal.GetTargetCreationIntent(intent.OperationId) is not { State: TargetCreationState.IntentRecorded, Revision: 1 } initial ||
                initial.Intent != intent)
                return null;
            var metadata = await permits.GetPreparedSqlAsync(intent, permit, reservedBytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (metadata.TargetIntent != intent || metadata.ScopeBinding != permit) return null;
            journal.SavePreparedTargetCreationPermitBinding(intent, permit, reservedBytes);

            async Task<TargetCreationExecutionClaimGrant> StartAndClaim(CancellationToken token)
            {
                var start = await permits.RecordPreparedSqlStartAsync(intent, permit, reservedBytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!start.NewlyRecorded || start.TargetIntent != intent || start.ScopeBinding != permit)
                    throw new InvalidOperationException("PreparedSqlStartNotFresh");
                return await claims.ClaimPreparedSqlAsync(intent, permit, reservedBytes, token).ConfigureAwait(false);
            }

            async Task<RacInfobaseCreationCredentials> Resolve(CancellationToken token)
            {
                var request = new TargetCreationCredentialRequest(permit.PermitId, 2, permit.AttemptId,
                    permit.CredentialId!.Value, permit.EndpointMappingId!.Value);
                using var delivered = await credentials.ResolvePreparedSqlAsync(request, reservedBytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var secrets = delivered.ReadSecrets();
                login.DemandMatch(secrets.SqlUser);
                return new(secrets.ClusterUser, secrets.ClusterPassword, secrets.SqlUser, secrets.SqlPassword);
            }

            return await RunAsync(intent, permit, reservedBytes, Resolve, StartAndClaim,
                demandPairedAbsence, demandRacAbsence, openTargetReader, machine, instance, timeoutSeconds, ct).ConfigureAwait(false);
        }
        catch (Exception) { return null; }
    }

    private bool MatchesHost(TargetCreationIntent intent, TargetCreationPermitBinding permit, int timeoutSeconds) =>
        pins.Enabled && pins.TrustedAgentId == permit.AgentId && pins.EndpointMappingId == permit.EndpointMappingId &&
        pins.CanonicalClusterId == intent.CanonicalClusterId && pins.CanonicalSqlServerId == intent.CanonicalSqlServerId &&
        pins.RacObservationMappingId != Guid.Empty && pins.SqlObservationMappingId != Guid.Empty &&
        timeoutSeconds is >= 1 and <= 60;

    internal async Task<Guid?> RunAsync(TargetCreationIntent intent, TargetCreationPermitBinding permit,
        long reservedBytes, Func<CancellationToken, Task<RacInfobaseCreationCredentials>> resolveCredentials,
        Func<CancellationToken, Task<TargetCreationExecutionClaimGrant>> claimOnce,
        Func<CancellationToken, Task> demandPairedAbsence, Func<CancellationToken, Task> demandRacAbsence,
        Func<CancellationToken, Task<DbConnection>> openTargetReader, string machine, string instance,
        int timeoutSeconds, CancellationToken ct)
    {
        TargetCreationRecord? owned = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!MatchesHost(intent, permit, timeoutSeconds) ||
                journal.GetTargetCreationIntent(intent.OperationId)?.Intent != intent ||
                journal.GetTargetCreationPermitBinding(intent.OperationId) != permit)
                return null;
            var plan = SqlPreparedDatabaseCreationPlan.Create(intent.ReservationId, reservedBytes);
            RacInfobaseCreationScope scope = new(intent.OperationId, permit.PermitId, permit.AttemptId,
                intent.ReservationId, intent.TargetIncarnationId, intent.CanonicalClusterId, intent.CanonicalSqlServerId,
                permit.EndpointMappingId!.Value);
            var binding = new SqlPreparedDatabaseBinding(scope, reservedBytes);
            var begun = journal.TryBeginPreparedTargetCreation(permit, 1, reservedBytes);
            if (!begun.NewlyRecorded) return null;
            owned = begun.Record;

            var bridge = TargetCreationScopeBridge.Prepare(begun.Record, permit, pins.TrustedAgentId,
                pins.CanonicalClusterId, pins.CanonicalSqlServerId, pins.EndpointMappingId,
                pins.RacObservationMappingId, pins.SqlObservationMappingId);
            if (bridge.CreationScope != scope) throw new InvalidOperationException("PreparedSqlScopeMismatch");
            var lockScope = bridge.NamespaceScope;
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
            var credentials = await resolveCredentials(duration.Token).ConfigureAwait(false);
            duration.Token.ThrowIfCancellationRequested();
            deadline.DemandNotExpired();
            builder.Validate(scope, credentials);
            // Ownership is transferred to the kernel only after it asks for the hold. The outer
            // lease also disposes on pre-kernel failures. The lease's disposal is idempotent.
            var hold = new PreparedDatabasePhysicalHold(binding, plan, lease, rac, deadline, credentials.SqlUser, machine, instance,
                timeoutSeconds, openTargetReader, (preflight, token) => openRegistrationReader(credentials, preflight, token),
                DemandLocal, demandPairedAbsence, demandRacAbsence,
                (id, token) => demandRacRegistration(permit.AttemptId, claim.ClaimId, id, token), Reconcile);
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
