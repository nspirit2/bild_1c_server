namespace BuildSystem.Agent.Tools;

// Trusted host boundary. BeginOnce must validate the current, mode-bound server claim, durably
// consume the attempt before allowing writes, and acquire the shared namespace lock. A replay
// must not return a hold. Disposal must settle to reconciliation, not release the reservation.
internal interface IPreparedDatabaseAttemptSource
{
    Task<IPreparedDatabaseAttemptHold> BeginOnceAsync(SqlPreparedDatabaseBinding binding, CancellationToken ct);
}

// All methods run under one held namespace. Write ports must recheck the hold and deadline at
// their own invocation boundary and must await physical completion (never detach on cancellation).
// Reads are fresh; a failed/ambiguous CREATE never permits adoption, registration, or retry.
internal interface IPreparedDatabaseAttemptHold : IAsyncDisposable
{
    SqlPreparedDatabaseBinding Binding { get; }
    Task DemandCurrentAsync(CancellationToken ct);
    Task DemandPairedAbsenceAsync(CancellationToken ct);
    Task<SqlPreparedDatabaseEvidence> CreateOnceAsync(SqlPreparedDatabaseCreationPlan plan, Guid marker,
        ProcessLaunchDeadline deadline, CancellationToken ct);
    Task<(SqlPreparedDatabaseEvidence Evidence, IReadOnlyCollection<SqlPreparedDatabaseFile> Files)> ObserveAsync(Guid readId, CancellationToken ct);
    Task DemandRacAbsenceAsync(CancellationToken ct);
    Task DemandRacRegistrationAsync(Guid id, CancellationToken ct);
    Task<Guid> RegisterOnceAsync(RacInfobaseCreationCommandRecipe recipe, ProcessLaunchDeadline deadline, CancellationToken ct);
}

/// <summary>Unwired sequencing kernel. The result is only a RAC acknowledgement, never Ready or permission to retry.</summary>
internal static class PreparedDatabaseAttempt
{
    public static async Task<Guid?> RunAsync(IPreparedDatabaseAttemptSource source, SqlPreparedDatabaseBinding binding,
        SqlPreparedDatabaseCreationPlan plan, RacInfobaseCreationRecipe builder, RacInfobaseCreationCredentials credentials,
        ProcessLaunchDeadline deadline, CancellationToken ct)
    {
        if (source is null || builder is null || credentials is null || deadline is null || plan is null ||
            binding?.Scope is not { } scope || scope.ReservationId != plan.ReservationId ||
            binding.ReservedBytes != plan.ReservedBytes || scope.OperationId == Guid.Empty || scope.PermitId == Guid.Empty ||
            scope.AttemptId == Guid.Empty || scope.TargetIncarnationId == Guid.Empty || scope.CanonicalClusterId == Guid.Empty ||
            scope.CanonicalSqlServerId == Guid.Empty || scope.EndpointMappingId == Guid.Empty)
            return null;

        void Check()
        {
            ct.ThrowIfCancellationRequested();
            deadline.DemandNotExpired();
        }

        try
        {
            Check();
            builder.Validate(scope, credentials);
            Guid acknowledgement;
            await using (var hold = await source.BeginOnceAsync(binding, ct).ConfigureAwait(false))
            {
                async Task DemandCurrentAsync()
                {
                    if (hold is null || hold.Binding != binding) throw new InvalidOperationException();
                    Check();
                    await hold.DemandCurrentAsync(ct).ConfigureAwait(false);
                    if (hold.Binding != binding) throw new InvalidOperationException();
                    Check();
                }

                await DemandCurrentAsync().ConfigureAwait(false);
                await hold.DemandPairedAbsenceAsync(ct).ConfigureAwait(false);
                await DemandCurrentAsync().ConfigureAwait(false);
                var marker = Guid.NewGuid();
                var created = await hold.CreateOnceAsync(plan, marker, deadline, ct).ConfigureAwait(false);
                if (created is null || created.Binding != binding || created.PreparationMarker != marker) return null;
                await DemandCurrentAsync().ConfigureAwait(false);
                await hold.DemandRacAbsenceAsync(ct).ConfigureAwait(false);
                Check();
                var readId = Guid.NewGuid();
                var (observed, files) = await hold.ObserveAsync(readId, ct).ConfigureAwait(false);
                if (observed is null || observed.ReadId != readId) return null;
                var recipe = builder.PrepareRegistration(binding, plan, created, observed, files, credentials);
                await DemandCurrentAsync().ConfigureAwait(false);
                acknowledgement = await hold.RegisterOnceAsync(recipe, deadline, ct).ConfigureAwait(false);
                // No retry even if the result is uncertain or the namespace/claim was lost.
                await DemandCurrentAsync().ConfigureAwait(false);
                if (acknowledgement == Guid.Empty) return null;
                await hold.DemandRacRegistrationAsync(acknowledgement, ct).ConfigureAwait(false);
                await DemandCurrentAsync().ConfigureAwait(false);
                var finalReadId = Guid.NewGuid();
                var (afterRegistration, finalFiles) = await hold.ObserveAsync(finalReadId, ct).ConfigureAwait(false);
                if (afterRegistration is null || afterRegistration.ReadId != finalReadId || finalReadId == readId ||
                    !SqlPreparedDatabaseContinuity.Matches(binding, plan, created, afterRegistration, finalFiles)) return null;
                await DemandCurrentAsync().ConfigureAwait(false);
            }
            Check();
            return acknowledgement != Guid.Empty ? acknowledgement : null;
        }
        catch (Exception) { return null; } // Do not leak credentials or provider diagnostics.
    }
}
