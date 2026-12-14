using System.Data.Common;

namespace BuildSystem.Agent.Tools;

/// <summary>Physical half of the prepared attempt. Only the trusted host may construct it after
/// verifying the claim, consuming the journal slot and acquiring the original namespace lease.
/// Transfer exclusive ownership to the sequencing kernel; do not call or dispose concurrently.
/// The reconcile callback must leave the journal non-retryable even after acknowledgement.</summary>
internal sealed class PreparedDatabasePhysicalHold(
    SqlPreparedDatabaseBinding binding,
    SqlPreparedDatabaseCreationPlan plan,
    SqlTargetNamespaceLease lease,
    RacInfobaseCreationInvocation rac,
    ProcessLaunchDeadline deadline,
    string registrationLogin, string expectedMachine, string expectedInstance, int readTimeoutSeconds,
    Func<CancellationToken, Task<DbConnection>> openTargetReader,
    Func<bool, CancellationToken, Task<DbConnection>> openRegistrationReader,
    Func<CancellationToken, Task> demandCurrentClaim,
    Func<CancellationToken, Task> demandPairedAbsence,
    Func<CancellationToken, Task> demandRacAbsence,
    Func<Guid, CancellationToken, Task> demandRacRegistration,
    Func<Task> reconcile) : IPreparedDatabaseAttemptHold
{
    private int dispatched;
    private int registered;
    private byte[]? expectedSid;
    private int databaseId;
    private int closed;
    public SqlPreparedDatabaseBinding Binding => binding;

    public async Task DemandCurrentAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scope = binding.Scope;
        if (Volatile.Read(ref closed) != 0 || scope.OperationId != lease.Scope.OperationId ||
            scope.AttemptId != lease.Scope.AttemptId || scope.ReservationId != lease.Scope.ReservationId ||
            scope.CanonicalSqlServerId != lease.Scope.CanonicalSqlServerId || scope.EndpointMappingId != lease.Scope.EndpointMappingId)
            throw Rejected();
        deadline.DemandNotExpired();
        await demandCurrentClaim(ct).ConfigureAwait(false);
        await lease.CheckHeldAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        deadline.DemandNotExpired();
    }

    public Task DemandPairedAbsenceAsync(CancellationToken ct) => demandPairedAbsence(ct);
    public Task DemandRacAbsenceAsync(CancellationToken ct) => demandRacAbsence(ct);
    public Task DemandRacRegistrationAsync(Guid id, CancellationToken ct) => demandRacRegistration(id, ct);

    public async Task<SqlPreparedDatabaseEvidence> CreateOnceAsync(SqlPreparedDatabaseCreationPlan requested,
        Guid marker, ProcessLaunchDeadline launchDeadline, CancellationToken ct)
    {
        if (!ReferenceEquals(plan, requested) || !ReferenceEquals(deadline, launchDeadline) ||
            Interlocked.Exchange(ref dispatched, 1) != 0) throw Rejected();
        await DemandCurrentAsync(ct).ConfigureAwait(false);
        byte[] authenticatedSid;
        await using (var master = await openRegistrationReader(true, ct).ConfigureAwait(false))
            authenticatedSid = await SqlPreparedRegistrationRights.PreflightAsync(master, registrationLogin,
                readTimeoutSeconds, ct).ConfigureAwait(false);
        await DemandCurrentAsync(ct).ConfigureAwait(false);
        expectedSid = await lease.CreatePreparedDatabaseOnceAsync(binding, plan, marker, registrationLogin,
            authenticatedSid, deadline, ct).ConfigureAwait(false);
        var result = await ObserveAsync(Guid.NewGuid(), ct).ConfigureAwait(false);
        if (result.Evidence.PreparationMarker != marker || !plan.MatchesFileLayout(result.Files)) throw Rejected();
        await DemandCurrentAsync(ct).ConfigureAwait(false);
        await lease.MapPreparedUserOnceAsync(result.Evidence, deadline, ct).ConfigureAwait(false);
        await DemandCurrentAsync(ct).ConfigureAwait(false);
        databaseId = result.Evidence.Database.DatabaseId;
        Volatile.Write(ref dispatched, 2);
        return result.Evidence;
    }

    public async Task<(SqlPreparedDatabaseEvidence Evidence, IReadOnlyCollection<SqlPreparedDatabaseFile> Files)> ObserveAsync(
        Guid readId, CancellationToken ct)
    {
        await DemandCurrentAsync(ct).ConfigureAwait(false);
        (SqlPreparedDatabaseEvidence Evidence, IReadOnlyCollection<SqlPreparedDatabaseFile> Files) result;
        // The trusted factory independently opens the pinned catalog with TLS and no reconnect.
        await using (var connection = await openTargetReader(ct).ConfigureAwait(false))
            result = await SqlPreparedDatabaseReadback.ReadAsync(connection, binding, plan, readId,
                expectedMachine, expectedInstance, readTimeoutSeconds, ct).ConfigureAwait(false);
        await DemandCurrentAsync(ct).ConfigureAwait(false);
        return result;
    }

    public async Task<Guid> RegisterOnceAsync(RacInfobaseCreationCommandRecipe recipe,
        ProcessLaunchDeadline launchDeadline, CancellationToken ct)
    {
        if (Volatile.Read(ref dispatched) != 2 || !ReferenceEquals(deadline, launchDeadline) ||
            recipe.Scope != binding.Scope || recipe.CreatesDatabase ||
            Interlocked.Exchange(ref registered, 1) != 0) throw Rejected();
        return await WithRightsChecksAsync(DemandCurrentAsync, DemandRightsAsync, async token =>
        {
            var result = await rac.RegisterPreparedAsync(recipe, deadline, token).ConfigureAwait(false);
            return result.Kind == RacInfobaseCreationOutcomeKind.AcknowledgementObserved && result.Scope == binding.Scope &&
                result.ReportedInfobaseId is { } id ? id : Guid.Empty;
        }, ct).ConfigureAwait(false);
    }

    internal static async Task<Guid> WithRightsChecksAsync(Func<CancellationToken, Task> current,
        Func<CancellationToken, Task> rights, Func<CancellationToken, Task<Guid>> register, CancellationToken ct)
    {
        async Task VerifyAsync()
        {
            ct.ThrowIfCancellationRequested();
            await current(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await rights(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await current(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        await VerifyAsync().ConfigureAwait(false);
        var acknowledgement = await register(ct).ConfigureAwait(false);
        await VerifyAsync().ConfigureAwait(false);
        return acknowledgement != Guid.Empty ? acknowledgement : throw Rejected();
    }

    private async Task DemandRightsAsync(CancellationToken ct)
    {
        var sid = expectedSid ?? throw Rejected();
        await using (var connection = await openRegistrationReader(false, ct).ConfigureAwait(false))
            await SqlPreparedRegistrationRights.DemandAsync(connection, plan.DatabaseName, databaseId,
                registrationLogin, sid, readTimeoutSeconds, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        try { await reconcile().ConfigureAwait(false); }
        finally { await lease.DisposeAsync().ConfigureAwait(false); }
    }

    private static InvalidOperationException Rejected() => new("PreparedDatabasePhysicalHoldUnavailable");
}
