using System.Data.Common;
using System.Text.Json;
using BuildSystem.Application;
using BuildSystem.Contracts;
using BuildSystem.Domain;
using BuildSystem.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace BuildSystem.IntegrationTests;

// Opt-in disposable metadata SQL only. No target SQL, RAC, restore worker or external mutations.
public sealed class SqlTargetCreationOperationTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string Hash = new('A', 64);
    internal sealed record Seed(Actor Admin, Actor Owner, Guid Project, Guid Pool, OrderReceipt Order,
        AgentCredential Credential, StageLeaseGrant Grant, ReportStagedArtifact Report,
        RestoreIntentReceipt Restore, TargetCreationOperationOptions Options);

    // Local fixture: the restore-intent and observation preparation helpers are intentionally private.
    // All stage and restore pins originate from the standard control services, not fabricated ledger rows.
    internal static async Task<Seed> PrepareAsync(SqlServerTestDatabase sql, bool stageOnly = false,
        TargetCreationPermitOptions? prepared = null)
    {
        var budget = prepared is null ? 100L : 32L * 1024 * 1024;
        await sql.ApplyMigrationsAsync();
        var admin = new Actor(Guid.NewGuid(), true); var owner = new Actor(Guid.NewGuid(), false);
        var project = Guid.NewGuid(); var pool = Guid.NewGuid(); var root = Guid.NewGuid();
        var archive = Guid.NewGuid(); var version = Guid.NewGuid(); var agent = Guid.NewGuid();
        var cluster = Guid.NewGuid(); var server = Guid.NewGuid();
        await using var db = sql.NewContext();
        db.Users.AddRange(new BuildSystemUser { Id = admin.UserId, UserName = "admin-" + admin.UserId.ToString("N"),
                NormalizedUserName = "ADMIN-" + admin.UserId.ToString("N") },
            new BuildSystemUser { Id = owner.UserId, UserName = "owner-" + owner.UserId.ToString("N"),
                NormalizedUserName = "OWNER-" + owner.UserId.ToString("N") });
        var role = await db.Roles.SingleOrDefaultAsync(r => r.NormalizedName == "ADMINISTRATOR")
            ?? new IdentityRole<Guid> { Id = Guid.NewGuid(), Name = "Administrator", NormalizedName = "ADMINISTRATOR" };
        if (db.Entry(role).State == EntityState.Detached) db.Roles.Add(role);
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = admin.UserId, RoleId = role.Id });
        db.Projects.Add(new Project { Id = project, Name = "creation-ledger", IsolationPolicyId = "isolated", PreparationProfileVersion = "v1" });
        db.ProjectMemberships.Add(new ProjectMembership { UserId = owner.UserId, ProjectId = project });
        db.ArchiveRoots.Add(new ArchiveRoot { Id = root, Enabled = true, AgentScopeId = agent,
            IsolationPolicyId = "isolated", MaxArchiveBytes = 10000, MaxStagingBytes = 10000 });
        db.ArchiveRootProjects.Add(new ArchiveRootProject { RootId = root, ProjectId = project });
        db.DiskArchives.Add(new DiskArchive { Id = archive, RootId = root, RelativePath = "creation-ledger.dt" });
        db.DiskArchiveVersions.Add(new DiskArchiveVersion { Id = version, ArchiveId = archive,
            Sha256 = Hash, SizeBytes = 10, Format = "dt", State = "Ready", EstimatedDbBytes = budget });
        db.EnvironmentPools.Add(new EnvironmentPool { Id = pool, Enabled = true,
            ClusterId = cluster, SqlServerId = server, AgentScopeId = agent,
            IsolationPolicyId = "isolated", CapacityBytes = Math.Max(100000, 2 * budget), MaxEnvironmentBytes = Math.Max(10000, budget),
            MaxStagingBytes = 10000, MaxConcurrentProvisioning = 5, SupportsDt = true,
            IsolationVerified = !stageOnly && prepared is null, ScheduledJobsSuppressionVerified = !stageOnly,
            ResourceLimitVerified = !stageOnly && prepared is null });
        db.ProjectPools.Add(new ProjectPool { ProjectId = project, PoolId = pool, Enabled = true });
        db.EnvironmentQuotas.Add(new EnvironmentQuota { SubjectId = owner.UserId, MaxActiveEnvironments = 5,
            MaxConcurrentProvisioning = 5, MaxStorageBytes = Math.Max(100000, 2 * budget), MaxTtlDays = 30 });
        await db.SaveChangesAsync();
        var control = new SqlAgentControl(db);
        var ticket = await control.CreateEnrollmentAsync(admin, new(agent, "creation-worker", pool), Ct);
        await control.RegisterAsync(new(agent, ticket.EnrollmentId, ticket.Token, "creation-worker"), Ct);
        var credential = await control.ApproveAsync(admin, agent, Ct);
        var order = await new SqlEnvironmentOrders(db, prepared).CreateAsync(owner, "creation-order",
            new CreateEnvironmentRequest(project, "creation", "archive", new(version), 7)
                { Mode = stageOnly ? "archive-stage-only" : "archive" }, Ct);
        var grant = Assert.IsType<StageLeaseGrant>(await new SqlArchiveStageControl(db,
            new ArchiveStageOptions { Enabled = true }).PollAsync(credential.Token, Ct));
        var report = new ReportStagedArtifact(grant.JobId, grant.FencingToken, grant.Plan.ReservationId,
            version, Guid.NewGuid(), Hash, 10, "dt");
        await new SqlArtifactReceipts(db).ReportAsync(credential.Token, report, Ct);
        await new SqlStageCompletion(db, new ArchiveStageOptions { Enabled = true })
            .CompleteAsync(credential.Token, new(grant.JobId, grant.FencingToken, report.ArtifactId), Ct);
        var restore = await new SqlRestoreIntents(db, new RestoreIntentOptions { Enabled = true,
            CanonicalMappings = new() { [pool] = new(cluster, server) } })
            .RequestAsync(owner, order.EnvironmentId, new(order.JobId, report.ArtifactId), Ct);
        return new(admin, owner, project, pool, order, credential, grant, report, restore,
            new TargetCreationOperationOptions { Enabled = true,
                CanonicalMappings = new() { [pool] = new(cluster, server) } });
    }

    private static async Task<TargetCreationOperationReceipt> RegisterAsync(SqlServerTestDatabase sql, Seed seed,
        Actor? actor = null, TargetCreationOperationOptions? options = null, Guid? expected = null)
    {
        await using var db = sql.NewContext();
        return await new SqlTargetCreationOperations(db, options ?? seed.Options).RegisterAsync(actor ?? seed.Admin,
            seed.Order.EnvironmentId, expected ?? seed.Restore.RestoreIntentId, Ct);
    }
    private static async Task<TargetCreationOperationReceipt> GetAsync(SqlServerTestDatabase sql, Seed seed,
        Guid operation, Actor? actor = null, TargetCreationOperationOptions? options = null)
    {
        await using var db = sql.NewContext();
        ITargetCreationOperationReads reads = new SqlTargetCreationOperations(db, options ?? seed.Options);
        return await reads.GetAsync(actor ?? seed.Admin, operation, Ct);
    }
    private static async Task<TargetCreationOperationAuditView> AuditTimelineAsync(SqlServerTestDatabase sql, Seed seed,
        Guid operation, Actor? actor = null, TargetCreationOperationOptions? options = null)
    {
        await using var db = sql.NewContext();
        ITargetCreationOperationReads reads = new SqlTargetCreationOperations(db, options ?? seed.Options);
        return await reads.GetAuditAsync(actor ?? seed.Admin, operation, Ct);
    }
    private static async Task<TargetCreationOperationReceipt> BeginAsync(SqlServerTestDatabase sql, Seed seed,
        Guid operation, long revision, Guid attempt, Actor? actor = null)
    {
        await using var db = sql.NewContext();
        return await new SqlTargetCreationOperations(db, seed.Options)
            .BeginAttemptAsync(actor ?? seed.Admin, operation, revision, attempt, Ct);
    }
    private static async Task<TargetCreationOperationReceipt> QuarantineAsync(SqlServerTestDatabase sql, Seed seed,
        Guid operation, long revision, TargetCreationQuarantineReason reason = TargetCreationQuarantineReason.OutcomeUnknown,
        Actor? actor = null)
    {
        await using var db = sql.NewContext();
        return await new SqlTargetCreationOperations(db, seed.Options)
            .QuarantineAsync(actor ?? seed.Admin, operation, revision, reason, Ct);
    }
    private static async Task RejectedAsync(Func<Task<TargetCreationOperationReceipt>> action, int status = 409)
        => Assert.Equal(status, (await Assert.ThrowsAsync<RequestRejectedException>(action)).StatusCode);
    private static async Task<int> AuditsAsync(SqlServerTestDatabase sql)
    {
        await using var db = sql.NewContext(); return await db.AuditEvents.CountAsync();
    }

    private static async Task<string> LedgerAsync(SqlServerTestDatabase sql)
    {
        await using var db = sql.NewContext();
        await db.TargetCreationOperations.LoadAsync();
        return JsonSerializer.Serialize(db.ChangeTracker.Entries()
            .Select(e => JsonSerializer.Serialize(e.Properties.OrderBy(p => p.Metadata.Name)
                .ToDictionary(p => p.Metadata.Name, p => p.CurrentValue))).OrderBy(s => s).ToArray());
    }

    // Include every scalar and rowversion: ledger writes must not alter leases, holds, stage or environment state.
    private static async Task<string> LifecycleAsync(SqlServerTestDatabase sql)
    {
        await using var db = sql.NewContext();
        await db.EnvironmentJobs.LoadAsync(); await db.AgentLeases.LoadAsync();
        await db.StagedArtifacts.LoadAsync(); await db.TestEnvironments.LoadAsync();
        await db.EnvironmentReservations.LoadAsync(); await db.EnvironmentQuotas.LoadAsync();
        await db.EnvironmentRequests.LoadAsync(); await db.StagingAllocationReleases.LoadAsync();
        await db.RestoreIntents.LoadAsync();
        return JsonSerializer.Serialize(db.ChangeTracker.Entries()
            .Select(e => e.Metadata.Name + ":" + JsonSerializer.Serialize(e.Properties.OrderBy(p => p.Metadata.Name)
                .ToDictionary(p => p.Metadata.Name, p => p.CurrentValue)))
            .OrderBy(s => s).ToArray());
    }
    private static string Pins(TargetCreationOperationReceipt receipt) => JsonSerializer.Serialize(new
    {
        receipt.OperationId, receipt.RestoreIntentId, receipt.EnvironmentId, receipt.StageJobId,
        receipt.ReservationId, receipt.ArtifactId, receipt.AgentId, receipt.TargetIncarnationId,
        receipt.CanonicalClusterId, receipt.CanonicalSqlServerId, receipt.InfobaseName, receipt.SqlDbName
    });
    private static void Nonexecuting(TargetCreationOperationReceipt receipt)
    {
        Assert.False(receipt.Executable); Assert.True(receipt.ScheduledJobsMustRemainBlocked);
    }

    // This simulates a lost commit acknowledgement, NOT a real network failure. EF invokes this
    // callback only after the provider's actual CommitAsync has returned; no commit is suppressed.
    // Each instance is attached to one ledger-only context, created after all setup transactions.
    private sealed class PostCommitTimeout : DbTransactionInterceptor
    {
        private int armed;
        public int PhysicalCommitReturnedCount { get; private set; }
        public int FaultCount { get; private set; }

        public void Arm() => armed = 1;

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            PhysicalCommitReturnedCount++;
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                FaultCount++;
                throw new TimeoutException("Test-only simulated post-commit acknowledgement loss.");
            }
            return Task.CompletedTask;
        }
    }

    private static BuildSystemDbContext FaultContext(SqlServerTestDatabase sql, PostCommitTimeout fault)
        => new(new DbContextOptionsBuilder<BuildSystemDbContext>()
            // SQL Server's native retry strategy recognizes TimeoutException; retain the fixture's
            // retry count and transient lock code, but remove retry delay for deterministic tests.
            .UseSqlServer(sql.ConnectionString, options => options.EnableRetryOnFailure(3, TimeSpan.Zero, new[] { 51001 }))
            .AddInterceptors(fault).Options);

    private static void AssertPostCommitFault(PostCommitTimeout fault)
    {
        Assert.Equal(1, fault.FaultCount);
        // Quarantine's retry rejects the stale revision before committing a second transaction.
        Assert.True(fault.PhysicalCommitReturnedCount >= 1);
    }

    [SqlServerFact]
    public async Task Permit_issue_uses_sql_utc_five_minute_window_without_changing_pins_or_lifecycle_and_replays_once()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permitId = Guid.NewGuid(); var attemptId = Guid.NewGuid();
        var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
        await using var db = sql.NewContext();
        var service = new SqlTargetCreationPermits(db, new TargetCreationPermitOptions { Enabled = true }, seed.Options);
        var lower = await db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync();
        var issued = await service.IssueAsync(seed.Admin, operation.OperationId, operation.Revision, permitId, attemptId, Ct);
        var upper = await db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync();
        Assert.Equal(permitId, issued.PermitId); Assert.Equal(operation.OperationId, issued.OperationId);
        Assert.Equal(attemptId, issued.AttemptId); Assert.Equal(TargetCreationPermitState.Prepared, issued.State);
        Assert.Equal(1L, issued.Revision); Assert.True(issued.NewlyRecorded); Assert.Null(issued.StartedAt);
        Assert.InRange(issued.IssuedAt, lower, upper); Assert.Equal(TimeSpan.Zero, issued.IssuedAt.Offset);
        Assert.Equal(issued.IssuedAt.AddMinutes(5), issued.StartBefore);
        Assert.False(issued.Executable); Assert.True(issued.ScheduledJobsMustRemainBlocked);
        var replay = await service.IssueAsync(seed.Admin, operation.OperationId, operation.Revision, permitId, attemptId, Ct);
        Assert.False(replay.NewlyRecorded); Assert.Equal(issued.PermitId, replay.PermitId);
        Assert.Equal(issued.IssuedAt, replay.IssuedAt); Assert.Equal(issued.StartBefore, replay.StartBefore);
        var row = await db.TargetCreationPermits.AsNoTracking().SingleAsync();
        Assert.Equal(permitId, row.PermitId); Assert.Equal(operation.OperationId, row.OperationId);
        Assert.Equal(attemptId, row.AttemptId); Assert.Equal(operation.Revision, row.ExpectedOperationRevision);
        Assert.Equal(Pins(operation), Pins(await GetAsync(sql, seed, operation.OperationId)));
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
        Assert.Equal(audits + 1, await AuditsAsync(sql));
    }

    private static SqlTargetCreationPermits Permits(BuildSystemDbContext db, Seed seed)
        => new(db, new TargetCreationPermitOptions { Enabled = true }, seed.Options);

    private static SqlTargetCreationPermits AgentPermits(BuildSystemDbContext db, Seed seed)
        => new(db, new TargetCreationPermitOptions { Enabled = true, AgentStartEnabled = true }, seed.Options);

    private static async Task PermitRejectedAsync(Func<Task> action, int status = 409)
        => Assert.Equal(status, (await Assert.ThrowsAsync<RequestRejectedException>(action)).StatusCode);

    [SqlServerFact]
    public async Task Concurrent_permit_issue_has_one_new_receipt_and_rejects_a_different_permit_for_the_same_operation()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await using var left = sql.NewContext(); await using var right = sql.NewContext();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Issue(BuildSystemDbContext db, bool[] newly, int index)
        {
            await ready.Task;
            var receipt = await Permits(db, seed).IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
            Assert.Equal(permit, receipt.PermitId); Assert.Equal(attempt, receipt.AttemptId);
            newly[index] = receipt.NewlyRecorded;
        }
        var results = new bool[2]; var tasks = new[] { Issue(left, results, 0), Issue(right, results, 1) };
        ready.SetResult(true); await Task.WhenAll(tasks);
        Assert.Single(results, value => value); Assert.Single(results, value => !value);
        await using var verify = sql.NewContext();
        await PermitRejectedAsync(() => Permits(verify, seed).IssueAsync(seed.Admin, operation.OperationId, 1, Guid.NewGuid(), attempt, Ct));
        Assert.Single(await verify.TargetCreationPermits.AsNoTracking().ToListAsync());
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Permit_start_atomically_records_the_same_attempt_once_and_exact_replay_survives_expiry()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        await using var db = sql.NewContext(); var service = Permits(db, seed);
        await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        var started = await service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct);
        Assert.True(started.NewlyRecorded); Assert.Equal(TargetCreationPermitState.StartRecorded, started.State);
        Assert.Equal(2L, started.Revision); Assert.Equal(attempt, started.AttemptId); Assert.NotNull(started.StartedAt);
        Assert.InRange(started.StartedAt!.Value, started.IssuedAt, started.StartBefore.AddTicks(-1));
        Assert.False(started.Executable); Assert.True(started.ScheduledJobsMustRemainBlocked);
        var begun = await GetAsync(sql, seed, operation.OperationId);
        Assert.Equal(TargetCreationOperationState.AttemptRecorded, begun.State); Assert.Equal(2L, begun.Revision);
        Assert.Equal(attempt, begun.AttemptId); Assert.Equal(1L, begun.AttemptExpectedRevision);
        Assert.Equal(Pins(operation), Pins(begun)); Nonexecuting(begun);
        Assert.Equal(audits + 2, await AuditsAsync(sql));
        var replay = await service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct);
        Assert.False(replay.NewlyRecorded); Assert.Equal(started.StartedAt, replay.StartedAt);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [TargetCreationPermits] SET [IssuedAt] = DATEADD(day, -1, [IssuedAt]), [StartBefore] = DATEADD(day, -1, [StartBefore]), [StartedAt] = DATEADD(day, -1, [StartedAt]) WHERE [PermitId] = {permit}", Ct);
        var expiredReplay = await service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct);
        Assert.False(expiredReplay.NewlyRecorded); Assert.Equal(2L, expiredReplay.Revision);
        Assert.Equal(started.StartedAt.Value.AddDays(-1), expiredReplay.StartedAt);
        Assert.Equal(audits + 2, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Expired_prepared_permit_rejects_first_start_and_every_renewal_without_operation_mutation()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        await using var db = sql.NewContext(); var service = Permits(db, seed);
        await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [TargetCreationPermits] SET [IssuedAt] = DATEADD(day, -1, [IssuedAt]), [StartBefore] = DATEADD(day, -1, [StartBefore]) WHERE [PermitId] = {permit}", Ct);
        var ledger = await LedgerAsync(sql); var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await PermitRejectedAsync(() => service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct));
        var exactReplay = await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        Assert.False(exactReplay.NewlyRecorded); Assert.Equal(permit, exactReplay.PermitId);
        Assert.True(exactReplay.StartBefore < DateTimeOffset.UtcNow);
        await PermitRejectedAsync(() => service.IssueAsync(seed.Admin, operation.OperationId, 1, Guid.NewGuid(), Guid.NewGuid(), Ct));
        var row = await db.TargetCreationPermits.AsNoTracking().SingleAsync();
        Assert.Equal(TargetCreationPermitState.Prepared, row.State); Assert.Equal(1L, row.Revision); Assert.Null(row.StartedAt);
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
        Assert.Equal(audits, await AuditsAsync(sql));
    }

    [SqlServerFact]
    public async Task Permit_revoke_retains_prepared_and_started_attempts_and_only_allows_a_previously_recorded_exact_replay()
    {
        foreach (var startFirst in new[] { false, true })
        {
            await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
            var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
            await using var db = sql.NewContext(); var service = Permits(db, seed);
            var receipt = await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
            if (startFirst) receipt = await service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct);
            var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
            var revoked = await service.RevokeAsync(seed.Admin, permit, receipt.Revision, Ct);
            Assert.Equal(TargetCreationPermitState.Revoked, revoked.State); Assert.Equal(receipt.Revision + 1, revoked.Revision);
            Assert.Equal(attempt, revoked.AttemptId); Assert.Equal(receipt.StartedAt, revoked.StartedAt);
            Assert.False(revoked.Executable); Assert.True(revoked.ScheduledJobsMustRemainBlocked);
            await PermitRejectedAsync(() => service.RevokeAsync(seed.Admin, permit, revoked.Revision, Ct));
            if (startFirst)
            {
                var replay = await service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct);
                Assert.False(replay.NewlyRecorded); Assert.Equal(TargetCreationPermitState.Revoked, replay.State);
                await QuarantineAsync(sql, seed, operation.OperationId, 2);
                await PermitRejectedAsync(() => service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct));
                audits++; // Explicit operation quarantine adds its own audit, not a permit-start replay.
            }
            else
                await PermitRejectedAsync(() => service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct));
            if (!startFirst) Assert.Equal(ledger, await LedgerAsync(sql));
            Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
        }
    }

    [SqlServerFact]
    public async Task Permit_admin_role_precedes_lookup_and_current_pool_admission_blocks_issue_and_start_replays_but_not_read_or_revoke()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        await using var db = sql.NewContext(); var service = Permits(db, seed);
        await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        await service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct);
        foreach (var actor in new[] { seed.Owner, new Actor(seed.Owner.UserId, true) })
        {
            await PermitRejectedAsync(() => service.IssueAsync(actor, Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(), Ct), 403);
            await PermitRejectedAsync(() => service.RecordStartAsync(actor, Guid.NewGuid(), 1, attempt, Ct), 403);
            await PermitRejectedAsync(() => service.RevokeAsync(actor, Guid.NewGuid(), 1, Ct), 403);
            await PermitRejectedAsync(() => service.GetAsync(actor, Guid.NewGuid(), Ct), 403);
        }
        await db.EnvironmentPools.Where(p => p.Id == seed.Pool).ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await PermitRejectedAsync(() => service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct));
        await PermitRejectedAsync(() => service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct));
        var read = await service.GetAsync(seed.Admin, permit, Ct); Assert.Equal(2L, read.Revision);
        var revoked = await service.RevokeAsync(seed.Admin, permit, 2, Ct);
        Assert.Equal(TargetCreationPermitState.Revoked, revoked.State);
        await db.UserRoles.Where(r => r.UserId == seed.Admin.UserId).ExecuteDeleteAsync();
        await PermitRejectedAsync(() => service.IssueAsync(seed.Admin, Guid.NewGuid(), 1, Guid.NewGuid(), attempt, Ct), 403);
        await PermitRejectedAsync(() => service.RecordStartAsync(seed.Admin, Guid.NewGuid(), 1, attempt, Ct), 403);
        await PermitRejectedAsync(() => service.RevokeAsync(seed.Admin, Guid.NewGuid(), 1, Ct), 403);
        await PermitRejectedAsync(() => service.GetAsync(seed.Admin, Guid.NewGuid(), Ct), 403);
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Permit_ef_guards_and_sql_constraints_preserve_anchors_terminal_state_unique_fk_and_hard_flags()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        var otherSeed = await PrepareAsync(sql); var otherOperation = await RegisterAsync(sql, otherSeed);
        await using (var db = sql.NewContext())
            await Permits(db, seed).IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        var mutations = new Action<CreationPermitRecord>[]
        {
            r => r.AttemptId = Guid.NewGuid(), r => r.OperationId = Guid.NewGuid(),
            r => { r.IssuedAt = r.IssuedAt.AddDays(-1); r.StartBefore = r.StartBefore.AddDays(-1); },
            r => r.Executable = true, r => r.ScheduledJobsMustRemainBlocked = false
        };
        foreach (var mutate in mutations)
        {
            await using var db = sql.NewContext(); var row = await db.TargetCreationPermits.SingleAsync(); mutate(row);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        await using (var db = sql.NewContext())
        {
            db.TargetCreationPermits.Remove(await db.TargetCreationPermits.SingleAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        var invalidSql = new FormattableString[]
        {
            $"UPDATE [TargetCreationPermits] SET [Executable] = 1 WHERE [PermitId] = {permit}",
            $"UPDATE [TargetCreationPermits] SET [ScheduledJobsMustRemainBlocked] = 0 WHERE [PermitId] = {permit}",
            $"UPDATE [TargetCreationPermits] SET [State] = N'StartRecorded', [Revision] = 2, [StartedAt] = [IssuedAt], [StartExpectedRevision] = NULL WHERE [PermitId] = {permit}",
            $"UPDATE [TargetCreationPermits] SET [State] = N'Revoked', [Revision] = 3, [StartedAt] = [IssuedAt], [StartExpectedRevision] = NULL WHERE [PermitId] = {permit}",
            $"UPDATE [TargetCreationPermits] SET [StartBefore] = DATEADD(second, 1, [StartBefore]) WHERE [PermitId] = {permit}",
            $"UPDATE [TargetCreationPermits] SET [OperationId] = {Guid.NewGuid()} WHERE [PermitId] = {permit}",
            $"DELETE FROM [TargetCreationOperations] WHERE [OperationId] = {operation.OperationId}"
        };
        foreach (var statement in invalidSql)
        {
            await using var db = sql.NewContext();
            var error = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(statement, Ct));
            Assert.Equal(547, error.Number);
        }
        // Bypass EF insertion guards: both operation and attempt identities have independent unique indexes.
        foreach (var duplicateOperation in new[] { true, false })
        {
            await using var db = sql.NewContext();
            var duplicateOperationId = duplicateOperation ? operation.OperationId : otherOperation.OperationId;
            var otherAttempt = duplicateOperation ? Guid.NewGuid() : attempt;
            var error = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [TargetCreationPermits] ([PermitId], [OperationId], [AttemptId], [ExpectedOperationRevision], [IssuedAt], [StartBefore], [State], [Revision], [Executable], [ScheduledJobsMustRemainBlocked]) SELECT {Guid.NewGuid()}, {duplicateOperationId}, {otherAttempt}, 1, [IssuedAt], [StartBefore], N'Prepared', 1, 0, 1 FROM [TargetCreationPermits] WHERE [PermitId] = {permit}", Ct));
            Assert.Contains(error.Number, new[] { 2601, 2627 });
        }
        await using (var db = sql.NewContext())
        {
            var service = Permits(db, seed); await service.RecordStartAsync(seed.Admin, permit, 1, attempt, Ct);
            await service.RevokeAsync(seed.Admin, permit, 2, Ct);
        }
        await using (var db = sql.NewContext())
        {
            var row = await db.TargetCreationPermits.SingleAsync();
            row.State = TargetCreationPermitState.Prepared; row.Revision = 1; row.StartedAt = null; row.StartExpectedRevision = null;
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        // A legacy ledger write with a different attempt cannot make this permit appear startable.
        var divergentPermit = Guid.NewGuid(); var pinnedAttempt = Guid.NewGuid();
        await using (var db = sql.NewContext())
            await Permits(db, otherSeed).IssueAsync(otherSeed.Admin, otherOperation.OperationId, 1,
                divergentPermit, pinnedAttempt, Ct);
        await BeginAsync(sql, otherSeed, otherOperation.OperationId, 1, Guid.NewGuid());
        await using (var db = sql.NewContext())
        {
            var service = Permits(db, otherSeed);
            await PermitRejectedAsync(() => service.GetAsync(otherSeed.Admin, divergentPermit, Ct));
            await PermitRejectedAsync(() => service.RecordStartAsync(otherSeed.Admin, divergentPermit, 1, pinnedAttempt, Ct));
            await PermitRejectedAsync(() => service.RevokeAsync(otherSeed.Admin, divergentPermit, 1, Ct));
        }
        Assert.Equal(audits + 5, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Permit_start_post_actual_commit_timeout_retries_to_exact_replay_without_duplicate_attempt_or_audit()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        await using (var db = sql.NewContext())
            await Permits(db, seed).IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        var audits = await AuditsAsync(sql); var before = await LifecycleAsync(sql);
        var fault = new PostCommitTimeout(); await using var retryDb = FaultContext(sql, fault);
        fault.Arm(); var result = await Permits(retryDb, seed).RecordStartAsync(seed.Admin, permit, 1, attempt, Ct);
        Assert.False(result.NewlyRecorded); Assert.Equal(2L, result.Revision); Assert.Equal(attempt, result.AttemptId);
        Assert.Equal(TargetCreationPermitState.StartRecorded, result.State);
        Assert.False(result.Executable); Assert.True(result.ScheduledJobsMustRemainBlocked);
        Assert.Equal(1, fault.FaultCount); Assert.Equal(2, fault.PhysicalCommitReturnedCount);
        await using var verify = sql.NewContext(); var row = await verify.TargetCreationPermits.SingleAsync();
        Assert.Equal(result.StartedAt, row.StartedAt); Assert.Equal(attempt, row.AttemptId); Assert.Equal(2L, row.Revision);
        var begun = await GetAsync(sql, seed, operation.OperationId);
        Assert.Equal(2L, begun.Revision); Assert.Equal(attempt, begun.AttemptId); Assert.Equal(Pins(operation), Pins(begun));
        Assert.Equal(audits + 2, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Assigned_agent_permit_start_atomically_records_both_ledgers_and_exact_replay_is_metadata_only()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        await using var db = sql.NewContext(); var service = AgentPermits(db, seed);
        await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        ITargetCreationPermitAgentStarts starts = service;
        var started = await starts.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct);
        Assert.True(started.NewlyRecorded); Assert.Equal(TargetCreationPermitState.StartRecorded, started.State);
        Assert.Equal(2L, started.Revision); Assert.Equal(attempt, started.AttemptId);
        Assert.Equal(1L, started.StartExpectedRevision); Assert.NotNull(started.StartedAt);
        Assert.InRange(started.StartedAt!.Value, started.IssuedAt, started.StartBefore.AddTicks(-1));
        Assert.False(started.Executable); Assert.True(started.ScheduledJobsMustRemainBlocked);
        var begun = await GetAsync(sql, seed, operation.OperationId);
        Assert.Equal(TargetCreationOperationState.AttemptRecorded, begun.State); Assert.Equal(2L, begun.Revision);
        Assert.Equal(attempt, begun.AttemptId); Assert.Equal(1L, begun.AttemptExpectedRevision);
        Assert.Equal(Pins(operation), Pins(begun)); Nonexecuting(begun);
        var replay = await starts.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct);
        Assert.False(replay.NewlyRecorded); Assert.Equal(started.StartedAt, replay.StartedAt);
        Assert.Equal(2L, replay.Revision); Nonexecuting(replay.Operation);
        await PermitRejectedAsync(() => starts.RecordAgentStartAsync(seed.Credential.Token, permit, 1, Guid.NewGuid(), Ct));
        await PermitRejectedAsync(() => starts.RecordAgentStartAsync(seed.Credential.Token, permit, 2, attempt, Ct));
        var row = await db.TargetCreationPermits.AsNoTracking().SingleAsync();
        Assert.Equal(started.StartedAt, row.StartedAt); Assert.Equal(2L, row.Revision);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.TargetId == operation.OperationId && e.Action == "TargetCreationAttemptRecorded"));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.TargetId == permit && e.Action == "TargetCreationPermitStartRecorded"));
        var startAudits = await db.AuditEvents.AsNoTracking().Where(e =>
            e.TargetId == operation.OperationId && e.Action == "TargetCreationAttemptRecorded" ||
            e.TargetId == permit && e.Action == "TargetCreationPermitStartRecorded").ToListAsync();
        Assert.Equal(2, startAudits.Count);
        Assert.All(startAudits, e => Assert.Equal(seed.Credential.AgentId, e.ActorId));
        Assert.Equal(audits + 2, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Agent_permit_start_authenticates_before_existence_and_rechecks_rotated_and_revoked_tokens()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        await using var db = sql.NewContext(); var service = AgentPermits(db, seed);
        await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
        foreach (var token in new[] { "", "invalid-token", new string('x', 257) })
            foreach (var id in new[] { permit, Guid.NewGuid() })
                await PermitRejectedAsync(() => service.RecordAgentStartAsync(token, id, 1, attempt, Ct), 401);
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
        var rotated = await new SqlAgentControl(db).RotateAsync(seed.Admin, seed.Credential.AgentId, Ct);
        foreach (var id in new[] { permit, Guid.NewGuid() })
            await PermitRejectedAsync(() => service.RecordAgentStartAsync(seed.Credential.Token, id, 1, attempt, Ct), 401);
        var started = await service.RecordAgentStartAsync(rotated.Token, permit, 1, attempt, Ct);
        Assert.True(started.NewlyRecorded); Assert.Equal(2L, started.Revision);
        await new SqlAgentControl(db).RevokeAsync(seed.Admin, seed.Credential.AgentId, Ct);
        ledger = await LedgerAsync(sql); audits = await AuditsAsync(sql);
        foreach (var id in new[] { permit, Guid.NewGuid() })
            await PermitRejectedAsync(() => service.RecordAgentStartAsync(rotated.Token, id, 1, attempt, Ct), 401);
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
        Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Other_approved_agent_cannot_start_a_real_permit_and_only_authenticated_calls_observe_missing_permits()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        var other = await PrepareAsync(sql);
        await using var db = sql.NewContext(); var service = AgentPermits(db, seed);
        await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
        await PermitRejectedAsync(() => service.RecordAgentStartAsync(other.Credential.Token, permit, 1, attempt, Ct), 403);
        foreach (var token in new[] { seed.Credential.Token, other.Credential.Token })
            await PermitRejectedAsync(() => service.RecordAgentStartAsync(token, Guid.NewGuid(), 1, attempt, Ct), 404);
        var row = await db.TargetCreationPermits.AsNoTracking().SingleAsync();
        Assert.Equal(TargetCreationPermitState.Prepared, row.State); Assert.Equal(1L, row.Revision); Assert.Null(row.StartedAt);
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
        Assert.Equal(audits, await AuditsAsync(sql));
    }

    [SqlServerFact]
    public async Task Agent_permit_start_rechecks_membership_and_pool_before_replay_and_quarantine_blocks_history()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        await using var db = sql.NewContext(); var service = AgentPermits(db, seed);
        await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        await service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct);
        var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
        await db.ProjectMemberships.Where(m => m.UserId == seed.Owner.UserId && m.ProjectId == seed.Project).ExecuteDeleteAsync();
        await PermitRejectedAsync(() => service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct));
        Assert.Equal(2L, (await service.GetAsync(seed.Admin, permit, Ct)).Revision);
        db.ProjectMemberships.Add(new ProjectMembership { UserId = seed.Owner.UserId, ProjectId = seed.Project });
        await db.SaveChangesAsync();
        await db.EnvironmentPools.Where(p => p.Id == seed.Pool).ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
        await PermitRejectedAsync(() => service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct));
        Assert.Equal(2L, (await service.GetAsync(seed.Admin, permit, Ct)).Revision);
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
        await db.EnvironmentPools.Where(p => p.Id == seed.Pool).ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, true));
        Assert.False((await service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct)).NewlyRecorded);
        await QuarantineAsync(sql, seed, operation.OperationId, 2);
        ledger = await LedgerAsync(sql); audits = await AuditsAsync(sql);
        await PermitRejectedAsync(() => service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct));
        Assert.Equal(2L, (await service.GetAsync(seed.Admin, permit, Ct)).Revision);
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
        Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Agent_permit_start_deadline_blocks_first_start_but_expired_revoked_exact_history_never_records_fresh_work()
    {
        foreach (var startFirst in new[] { false, true })
        {
            await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
            var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
            await using var db = sql.NewContext(); var service = AgentPermits(db, seed);
            await service.IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
            if (startFirst) await service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [TargetCreationPermits] SET [IssuedAt] = DATEADD(day, -1, [IssuedAt]), [StartBefore] = DATEADD(day, -1, [StartBefore]), [StartedAt] = DATEADD(day, -1, [StartedAt]) WHERE [PermitId] = {permit}", Ct);
            var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
            if (startFirst)
            {
                var expired = await service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct);
                Assert.False(expired.NewlyRecorded); Assert.Equal(2L, expired.Revision);
            }
            else
                await PermitRejectedAsync(() => service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct));
            var revoked = await service.RevokeAsync(seed.Admin, permit, startFirst ? 2 : 1, Ct);
            if (startFirst)
            {
                var replay = await service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct);
                Assert.False(replay.NewlyRecorded); Assert.Equal(TargetCreationPermitState.Revoked, replay.State);
                Assert.Equal(3L, replay.Revision); Assert.Equal(revoked.StartedAt, replay.StartedAt);
                Assert.Equal(revoked.StartBefore, replay.StartBefore);
                Assert.False(replay.Executable); Assert.True(replay.ScheduledJobsMustRemainBlocked);
            }
            else
                await PermitRejectedAsync(() => service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct));
            await PermitRejectedAsync(() => service.RecordAgentStartAsync(seed.Credential.Token, permit, 1, Guid.NewGuid(), Ct));
            await PermitRejectedAsync(() => service.RecordAgentStartAsync(seed.Credential.Token, permit, revoked.Revision, attempt, Ct));
            Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
            Assert.Equal(audits + 1, await AuditsAsync(sql));
        }
    }

    [SqlServerFact]
    public async Task Agent_permit_start_native_retry_after_actual_commit_returns_exact_history_with_two_audits_and_one_attempt()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var operation = await RegisterAsync(sql, seed); var permit = Guid.NewGuid(); var attempt = Guid.NewGuid();
        await using (var db = sql.NewContext())
            await Permits(db, seed).IssueAsync(seed.Admin, operation.OperationId, 1, permit, attempt, Ct);
        var audits = await AuditsAsync(sql); var before = await LifecycleAsync(sql);
        var fault = new PostCommitTimeout(); await using var retryDb = FaultContext(sql, fault);
        fault.Arm(); var result = await AgentPermits(retryDb, seed)
            .RecordAgentStartAsync(seed.Credential.Token, permit, 1, attempt, Ct);
        Assert.False(result.NewlyRecorded); Assert.Equal(2L, result.Revision); Assert.Equal(attempt, result.AttemptId);
        Assert.Equal(TargetCreationPermitState.StartRecorded, result.State); Assert.NotNull(result.StartedAt);
        Assert.False(result.Executable); Assert.True(result.ScheduledJobsMustRemainBlocked); Nonexecuting(result.Operation);
        Assert.Equal(1, fault.FaultCount); Assert.Equal(2, fault.PhysicalCommitReturnedCount);
        await using var verify = sql.NewContext(); var row = await verify.TargetCreationPermits.SingleAsync();
        Assert.Equal(result.StartedAt, row.StartedAt); Assert.Equal(attempt, row.AttemptId); Assert.Equal(2L, row.Revision);
        Assert.Equal(1, await verify.TargetCreationOperations.CountAsync(o => o.AttemptId == attempt));
        var begun = await GetAsync(sql, seed, operation.OperationId);
        Assert.Equal(2L, begun.Revision); Assert.Equal(attempt, begun.AttemptId); Assert.Equal(Pins(operation), Pins(begun));
        Assert.Equal(1, await verify.AuditEvents.CountAsync(e => e.TargetId == operation.OperationId && e.Action == "TargetCreationAttemptRecorded"));
        Assert.Equal(1, await verify.AuditEvents.CountAsync(e => e.TargetId == permit && e.Action == "TargetCreationPermitStartRecorded"));
        Assert.Equal(audits + 2, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Audit_returns_real_three_event_metadata_timeline_after_admission_revocation_without_mutation()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed);
        var begun = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, Guid.NewGuid());
        await QuarantineAsync(sql, seed, begun.OperationId, begun.Revision);
        await using (var db = sql.NewContext())
            await db.EnvironmentPools.Where(p => p.Id == seed.Pool).ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
        var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
        var view = await AuditTimelineAsync(sql, seed, registered.OperationId);
        Assert.Equal(registered.OperationId, view.OperationId); Assert.False(view.Truncated);
        Assert.False(view.Executable); Assert.True(view.ScheduledJobsMustRemainBlocked);
        Assert.Equal(new[] { "TargetCreationQuarantined", "TargetCreationAttemptRecorded", "TargetCreationRegistered" },
            view.Events.Select(e => e.Action));
        await using (var db = sql.NewContext())
        {
            var expected = await db.AuditEvents.AsNoTracking().Where(e => e.TargetId == registered.OperationId)
                .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                .Select(e => new TargetCreationOperationAuditEntry(e.Id, e.ActorId, e.Action, e.CreatedAt)).ToListAsync();
            Assert.Equal(expected, view.Events);
        }
        Assert.All(view.Events, e => { Assert.NotEqual(Guid.Empty, e.Id); Assert.Equal(seed.Admin.UserId, e.ActorId); });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(view));
        Assert.Equal(new[] { "Action", "ActorId", "CreatedAt", "Id" },
            json.RootElement.GetProperty("Events")[0].EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
        Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Audit_excludes_unrelated_targets_actions_alternate_case_and_trailing_spaces()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed);
        await using (var db = sql.NewContext())
        {
            foreach (var action in new[] { "OtherAction", "targetcreationregistered", "TARGETCREATIONATTEMPTRECORDED",
                "TargetCreationQuarantined ", "TargetCreationRegistered ", "TargetCreationAttemptRecorded " })
                db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), ActorId = seed.Admin.UserId,
                    TargetId = registered.OperationId, Action = action, CreatedAt = DateTimeOffset.UtcNow.AddDays(1) });
            for (var i = 0; i < 60; i++) // Exclusions must happen before Take(51), not after materialization.
                db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), ActorId = seed.Admin.UserId,
                    TargetId = registered.OperationId, Action = "TargetCreationRegistered ", CreatedAt = DateTimeOffset.UtcNow.AddDays(1) });
            db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), ActorId = seed.Admin.UserId,
                TargetId = Guid.NewGuid(), Action = "TargetCreationRegistered", CreatedAt = DateTimeOffset.UtcNow.AddDays(1) });
            await db.SaveChangesAsync();
        }
        var view = await AuditTimelineAsync(sql, seed, registered.OperationId);
        Assert.Equal("TargetCreationRegistered", Assert.Single(view.Events).Action); Assert.False(view.Truncated);
    }

    [SqlServerFact]
    public async Task Audit_limits_to_fifty_and_uses_sql_guid_order_for_timestamp_ties_stably()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed);
        var timestamp = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var db = sql.NewContext())
        {
            for (var i = 0; i < 55; i++)
                db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), ActorId = seed.Admin.UserId,
                    TargetId = registered.OperationId, Action = "TargetCreationRegistered", CreatedAt = timestamp });
            await db.SaveChangesAsync();
        }
        List<TargetCreationOperationAuditEntry> expected;
        await using (var db = sql.NewContext())
            expected = await db.AuditEvents.AsNoTracking().Where(e => e.TargetId == registered.OperationId)
                .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Take(50)
                .Select(e => new TargetCreationOperationAuditEntry(e.Id, e.ActorId, e.Action, e.CreatedAt)).ToListAsync();
        var view = await AuditTimelineAsync(sql, seed, registered.OperationId);
        Assert.True(view.Truncated); Assert.Equal(50, view.Events.Count); Assert.Equal(expected, view.Events);
        Assert.Equal(view.Events, (await AuditTimelineAsync(sql, seed, registered.OperationId)).Events);
        Assert.All(view.Events, e => Assert.Equal(timestamp, e.CreatedAt));
    }

    [SqlServerFact]
    public async Task Audit_requires_enabled_valid_id_and_current_database_admin_before_lookup()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed);
        var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
        async Task RejectAuditAsync(Guid id, int status, string code, Actor? actor = null, TargetCreationOperationOptions? options = null)
        {
            var error = await Assert.ThrowsAsync<RequestRejectedException>(() => AuditTimelineAsync(sql, seed, id, actor, options));
            Assert.Equal(status, error.StatusCode); Assert.Equal(code, error.Code);
        }
        await RejectAuditAsync(registered.OperationId, 409, "TargetCreationDisabled", options: new());
        await RejectAuditAsync(Guid.Empty, 400, "InvalidTargetCreation");
        await RejectAuditAsync(Guid.NewGuid(), 404, "TargetCreationNotFound");
        foreach (var actor in new[] { seed.Owner, new Actor(seed.Owner.UserId, true), new Actor(seed.Admin.UserId, false) })
        {
            await RejectAuditAsync(registered.OperationId, 403, "TargetCreationForbidden", actor);
            await RejectAuditAsync(Guid.NewGuid(), 403, "TargetCreationForbidden", actor);
        }
        await using (var db = sql.NewContext())
            await db.UserRoles.Where(r => r.UserId == seed.Admin.UserId).ExecuteDeleteAsync();
        await RejectAuditAsync(registered.OperationId, 403, "TargetCreationForbidden");
        await RejectAuditAsync(Guid.NewGuid(), 403, "TargetCreationForbidden");
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
        Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Get_reads_registered_attempt_and_terminal_snapshots_without_audit_or_lifecycle_changes()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed);
        async Task AssertSnapshotAsync(TargetCreationOperationReceipt expected)
        {
            var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
            var actual = await GetAsync(sql, seed, expected.OperationId);
            Assert.Equal(Pins(expected), Pins(actual)); Assert.Equal(expected.State, actual.State);
            Assert.Equal(expected.Revision, actual.Revision); Assert.Equal(expected.AttemptId, actual.AttemptId);
            Assert.Equal(expected.AttemptExpectedRevision, actual.AttemptExpectedRevision);
            Assert.Equal(expected.QuarantineReason, actual.QuarantineReason);
            Assert.False(actual.NewlyRecorded); Nonexecuting(actual);
            Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
            Assert.Equal(before, await LifecycleAsync(sql));
        }
        await AssertSnapshotAsync(registered);
        var begun = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, Guid.NewGuid());
        await AssertSnapshotAsync(begun);
        var terminal = await QuarantineAsync(sql, seed, begun.OperationId, begun.Revision,
            TargetCreationQuarantineReason.Cancelled);
        await AssertSnapshotAsync(terminal);
    }

    [SqlServerFact]
    public async Task Get_allows_revoked_bindings_and_mapping_drift_while_exact_begin_replay_is_denied()
    {
        // Each change is independent, so a prior revocation cannot mask a later admission regression.
        foreach (var change in new[] { "project-pool", "pool", "project", "membership", "agent", "mapping" })
        {
            await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
            var registered = await RegisterAsync(sql, seed); var attempt = Guid.NewGuid();
            var begun = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt);
            var options = seed.Options;
            await using (var db = sql.NewContext())
            {
                switch (change)
                {
                    case "project-pool":
                        await db.ProjectPools.Where(p => p.ProjectId == seed.Project && p.PoolId == seed.Pool)
                            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
                        break;
                    case "pool":
                        await db.EnvironmentPools.Where(p => p.Id == seed.Pool)
                            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
                        break;
                    case "project":
                        await db.Projects.Where(p => p.Id == seed.Project)
                            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
                        break;
                    case "membership":
                        await db.ProjectMemberships.Where(p => p.UserId == seed.Owner.UserId && p.ProjectId == seed.Project)
                            .ExecuteDeleteAsync();
                        break;
                    case "agent":
                        await new SqlAgentControl(db).RevokeAsync(seed.Admin, seed.Credential.AgentId, Ct);
                        break;
                    case "mapping":
                        options = new TargetCreationOperationOptions { Enabled = true,
                            CanonicalMappings = new() { [seed.Pool] = new(Guid.NewGuid(), Guid.NewGuid()) } };
                        break;
                }
            }
            var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
            var read = await GetAsync(sql, seed, begun.OperationId, options: options);
            Assert.Equal(Pins(begun), Pins(read)); Assert.Equal(begun.State, read.State);
            Assert.Equal(begun.Revision, read.Revision); Assert.Equal(attempt, read.AttemptId);
            Assert.Equal(begun.AttemptExpectedRevision, read.AttemptExpectedRevision);
            Assert.Null(read.QuarantineReason); Assert.False(read.NewlyRecorded); Nonexecuting(read);
            await using (var db = sql.NewContext())
                await RejectedAsync(() => new SqlTargetCreationOperations(db, options)
                    .BeginAttemptAsync(seed.Admin, registered.OperationId, registered.Revision, attempt, Ct));
            Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
            Assert.Equal(before, await LifecycleAsync(sql));
        }
    }

    [SqlServerFact]
    public async Task Get_requires_enabled_valid_id_and_current_database_admin_before_disclosing_missing_operations()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed);
        var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
        async Task AssertRejectedAsync(Func<Task<TargetCreationOperationReceipt>> action, int status, string code)
        {
            var error = await Assert.ThrowsAsync<RequestRejectedException>(action);
            Assert.Equal(status, error.StatusCode); Assert.Equal(code, error.Code);
        }
        await AssertRejectedAsync(() => GetAsync(sql, seed, registered.OperationId, options: new()), 409, "TargetCreationDisabled");
        await AssertRejectedAsync(() => GetAsync(sql, seed, Guid.Empty), 400, "InvalidTargetCreation");
        await AssertRejectedAsync(() => GetAsync(sql, seed, Guid.NewGuid()), 404, "TargetCreationNotFound");
        foreach (var actor in new[] { seed.Owner, new Actor(seed.Owner.UserId, true), new Actor(seed.Admin.UserId, false) })
        {
            await AssertRejectedAsync(() => GetAsync(sql, seed, registered.OperationId, actor), 403, "TargetCreationForbidden");
            await AssertRejectedAsync(() => GetAsync(sql, seed, Guid.NewGuid(), actor), 403, "TargetCreationForbidden");
        }
        await using (var db = sql.NewContext())
            await db.UserRoles.Where(r => r.UserId == seed.Admin.UserId).ExecuteDeleteAsync();
        await AssertRejectedAsync(() => GetAsync(sql, seed, registered.OperationId), 403, "TargetCreationForbidden");
        await AssertRejectedAsync(() => GetAsync(sql, seed, Guid.NewGuid()), 403, "TargetCreationForbidden");
        Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
        Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Get_rejects_malformed_retained_names_and_ids_without_audit_or_mutation()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed);
        var corruptions = new (FormattableString Corrupt, FormattableString Restore)[]
        {
            ($"UPDATE [RestoreIntents] SET [SqlDbName] = N'invalid_retained_name' WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}",
             $"UPDATE [RestoreIntents] SET [SqlDbName] = {seed.Restore.SqlDbName} WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}"),
            ($"UPDATE [RestoreIntents] SET [InfobaseName] = N'invalid_retained_name' WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}",
             $"UPDATE [RestoreIntents] SET [InfobaseName] = {seed.Restore.InfobaseName} WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}"),
            ($"UPDATE [RestoreIntents] SET [TargetIncarnation] = {Guid.Empty} WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}",
             $"UPDATE [RestoreIntents] SET [TargetIncarnation] = {seed.Restore.TargetIncarnation} WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}"),
            ($"UPDATE [RestoreIntents] SET [CanonicalClusterId] = {Guid.Empty} WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}",
             $"UPDATE [RestoreIntents] SET [CanonicalClusterId] = {seed.Restore.CanonicalClusterId} WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}"),
            ($"UPDATE [RestoreIntents] SET [CanonicalSqlServerId] = {Guid.Empty} WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}",
             $"UPDATE [RestoreIntents] SET [CanonicalSqlServerId] = {seed.Restore.CanonicalSqlServerId} WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}")
        };
        foreach (var corruption in corruptions)
        {
            await using (var db = sql.NewContext())
                Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(corruption.Corrupt, Ct));
            var before = await LifecycleAsync(sql); var ledger = await LedgerAsync(sql); var audits = await AuditsAsync(sql);
            var error = await Assert.ThrowsAsync<RequestRejectedException>(() => GetAsync(sql, seed, registered.OperationId));
            Assert.Equal(409, error.StatusCode); Assert.Equal("TargetCreationMismatch", error.Code);
            Assert.Equal(ledger, await LedgerAsync(sql)); Assert.Equal(audits, await AuditsAsync(sql));
            Assert.Equal(before, await LifecycleAsync(sql));
            await using (var db = sql.NewContext())
                Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(corruption.Restore, Ct));
        }
    }

    [SqlServerFact]
    public async Task Registration_post_commit_timeout_retries_to_the_durable_row_without_duplicate_audit()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        var fault = new PostCommitTimeout();
        TargetCreationOperationReceipt result;
        await using (var db = FaultContext(sql, fault))
        {
            fault.Arm();
            result = await new SqlTargetCreationOperations(db, seed.Options)
                .RegisterAsync(seed.Admin, seed.Order.EnvironmentId, seed.Restore.RestoreIntentId, Ct);
        }
        AssertPostCommitFault(fault);
        Assert.True(fault.PhysicalCommitReturnedCount >= 2); // Initial write plus retry's read-only replay commit.
        Assert.False(result.NewlyRecorded); Assert.Equal(TargetCreationOperationState.Registered, result.State);
        Assert.Equal(1L, result.Revision); Assert.Null(result.AttemptId);
        Assert.Null(result.AttemptExpectedRevision); Assert.Null(result.QuarantineReason); Nonexecuting(result);
        Assert.NotEqual(Guid.Empty, result.OperationId);
        Assert.Equal(seed.Restore.RestoreIntentId, result.RestoreIntentId);
        Assert.Equal(seed.Order.EnvironmentId, result.EnvironmentId); Assert.Equal(seed.Order.JobId, result.StageJobId);
        Assert.Equal(seed.Grant.Plan.ReservationId, result.ReservationId); Assert.Equal(seed.Report.ArtifactId, result.ArtifactId);
        Assert.Equal(seed.Credential.AgentId, result.AgentId); Assert.Equal(seed.Restore.TargetIncarnation, result.TargetIncarnationId);
        Assert.Equal(seed.Restore.CanonicalClusterId, result.CanonicalClusterId);
        Assert.Equal(seed.Restore.CanonicalSqlServerId, result.CanonicalSqlServerId);
        Assert.Equal(seed.Restore.InfobaseName, result.InfobaseName); Assert.Equal(seed.Restore.SqlDbName, result.SqlDbName);
        var replay = await RegisterAsync(sql, seed);
        Assert.False(replay.NewlyRecorded); Assert.Equal(Pins(result), Pins(replay)); Nonexecuting(replay);
        await using var verify = sql.NewContext();
        var row = Assert.Single(await verify.TargetCreationOperations.AsNoTracking().ToListAsync());
        Assert.Equal(result.OperationId, row.OperationId); Assert.Equal(result.RestoreIntentId, row.RestoreIntentId);
        Assert.Equal(result.State, row.State); Assert.Equal(result.Revision, row.Revision);
        Assert.Single(await verify.AuditEvents.Where(a => a.Action == "TargetCreationRegistered" && a.TargetId == result.OperationId).ToListAsync());
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Begin_post_commit_timeout_retries_the_same_attempt_without_duplicate_audit()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        var attempt = Guid.NewGuid(); var fault = new PostCommitTimeout();
        TargetCreationOperationReceipt result;
        await using (var db = FaultContext(sql, fault))
        {
            fault.Arm();
            result = await new SqlTargetCreationOperations(db, seed.Options)
                .BeginAttemptAsync(seed.Admin, registered.OperationId, 1, attempt, Ct);
        }
        AssertPostCommitFault(fault);
        Assert.True(fault.PhysicalCommitReturnedCount >= 2); // Initial write plus retry's read-only replay commit.
        Assert.False(result.NewlyRecorded); Assert.Equal(TargetCreationOperationState.AttemptRecorded, result.State);
        Assert.Equal(2L, result.Revision); Assert.Equal(attempt, result.AttemptId);
        Assert.Equal((long?)1, result.AttemptExpectedRevision); Assert.Null(result.QuarantineReason);
        Assert.Equal(Pins(registered), Pins(result)); Nonexecuting(result);
        var replay = await BeginAsync(sql, seed, registered.OperationId, 1, attempt);
        Assert.False(replay.NewlyRecorded); Assert.Equal(Pins(result), Pins(replay));
        Assert.Equal(result.State, replay.State); Assert.Equal(result.Revision, replay.Revision);
        Assert.Equal(attempt, replay.AttemptId); Assert.Equal(result.AttemptExpectedRevision, replay.AttemptExpectedRevision);
        Nonexecuting(replay);
        await using var verify = sql.NewContext();
        var row = Assert.Single(await verify.TargetCreationOperations.AsNoTracking().ToListAsync());
        Assert.Equal(result.OperationId, row.OperationId); Assert.Equal(result.RestoreIntentId, row.RestoreIntentId);
        Assert.Equal(result.State, row.State); Assert.Equal(2L, row.Revision);
        Assert.Equal(attempt, row.AttemptId); Assert.Equal((long?)1, row.AttemptExpectedRevision);
        Assert.Single(await verify.AuditEvents.Where(a => a.Action == "TargetCreationAttemptRecorded" && a.TargetId == result.OperationId).ToListAsync());
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Quarantine_post_commit_timeout_retry_rejects_but_preserves_terminal_row_and_attempt_replay()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var attempt = Guid.NewGuid();
        var begun = await BeginAsync(sql, seed, registered.OperationId, 1, attempt);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql); var fault = new PostCommitTimeout();
        await using (var db = FaultContext(sql, fault))
        {
            fault.Arm();
            var error = await Assert.ThrowsAsync<RequestRejectedException>(() => new SqlTargetCreationOperations(db, seed.Options)
                .QuarantineAsync(seed.Admin, registered.OperationId, 2, TargetCreationQuarantineReason.OutcomeUnknown, Ct));
            Assert.Equal(409, error.StatusCode); Assert.Equal("RevisionConflict", error.Code);
        }
        AssertPostCommitFault(fault);
        await using (var verify = sql.NewContext())
        {
            var row = Assert.Single(await verify.TargetCreationOperations.AsNoTracking().ToListAsync());
            Assert.Equal(registered.OperationId, row.OperationId); Assert.Equal(registered.RestoreIntentId, row.RestoreIntentId);
            Assert.Equal(TargetCreationOperationState.ReconciliationRequired, row.State); Assert.Equal(3L, row.Revision);
            Assert.Equal(TargetCreationQuarantineReason.OutcomeUnknown, row.QuarantineReason);
            Assert.Equal(attempt, row.AttemptId); Assert.Equal((long?)1, row.AttemptExpectedRevision);
            Assert.False(row.Executable); Assert.True(row.ScheduledJobsMustRemainBlocked);
            Assert.Single(await verify.AuditEvents.Where(a => a.Action == "TargetCreationQuarantined" && a.TargetId == registered.OperationId).ToListAsync());
        }
        var replay = await BeginAsync(sql, seed, registered.OperationId, 1, attempt);
        Assert.False(replay.NewlyRecorded); Assert.Equal(TargetCreationOperationState.ReconciliationRequired, replay.State);
        Assert.Equal(3L, replay.Revision); Assert.Equal(TargetCreationQuarantineReason.OutcomeUnknown, replay.QuarantineReason);
        Assert.Equal(attempt, replay.AttemptId); Assert.Equal(begun.AttemptExpectedRevision, replay.AttemptExpectedRevision);
        Assert.Equal(Pins(registered), Pins(replay)); Nonexecuting(replay);
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, 3, Guid.NewGuid()));
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Registration_is_default_off_without_ledger_audit_or_lifecycle_changes()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await RejectedAsync(() => RegisterAsync(sql, seed, options: new()));
        await using var db = sql.NewContext();
        Assert.Empty(await db.TargetCreationOperations.ToListAsync());
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Observation_only_stage_cannot_be_promoted_to_creation_even_with_a_restore_intent()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql, stageOnly: true);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await using (var db = sql.NewContext())
        {
            Assert.Equal("ObserveArchiveStage", (await db.EnvironmentJobs.SingleAsync()).Kind);
            Assert.Single(await db.RestoreIntents.ToListAsync());
        }
        await RejectedAsync(() => RegisterAsync(sql, seed));
        await using (var db = sql.NewContext()) Assert.Empty(await db.TargetCreationOperations.ToListAsync());
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Registration_replay_retains_one_pinned_nonexecuting_operation_and_one_audit()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        var first = await RegisterAsync(sql, seed); var replay = await RegisterAsync(sql, seed);
        Assert.Equal(Pins(first), Pins(replay)); Assert.NotEqual(Guid.Empty, first.OperationId);
        Assert.NotEqual(first.RestoreIntentId, first.OperationId);
        Assert.Equal(seed.Restore.RestoreIntentId, first.RestoreIntentId);
        Assert.Equal(seed.Order.EnvironmentId, first.EnvironmentId); Assert.Equal(seed.Order.JobId, first.StageJobId);
        Assert.Equal(seed.Grant.Plan.ReservationId, first.ReservationId); Assert.Equal(seed.Report.ArtifactId, first.ArtifactId);
        Assert.Equal(seed.Credential.AgentId, first.AgentId); Assert.Equal(seed.Restore.TargetIncarnation, first.TargetIncarnationId);
        Assert.Equal(seed.Restore.CanonicalClusterId, first.CanonicalClusterId);
        Assert.Equal(seed.Restore.CanonicalSqlServerId, first.CanonicalSqlServerId);
        Assert.Equal(seed.Restore.InfobaseName, first.InfobaseName); Assert.Equal(seed.Restore.SqlDbName, first.SqlDbName);
        Assert.Equal(TargetCreationOperationState.Registered, first.State); Assert.Equal(1L, first.Revision);
        Assert.Equal(first.State, replay.State); Assert.Equal(first.Revision, replay.Revision);
        Assert.Null(first.AttemptId); Assert.Null(first.AttemptExpectedRevision); Assert.Null(first.QuarantineReason);
        Nonexecuting(first); Nonexecuting(replay);
        await using var db = sql.NewContext(); Assert.Single(await db.TargetCreationOperations.ToListAsync());
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Begin_is_revision_CAS_and_exact_replay_after_quarantine_is_not_new_or_executable()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var before = await LifecycleAsync(sql); var registered = await RegisterAsync(sql, seed);
        var audits = await AuditsAsync(sql); var attempt = Guid.NewGuid();
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, registered.Revision + 1, attempt));
        var begun = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt);
        Assert.True(begun.NewlyRecorded); Assert.Equal(TargetCreationOperationState.AttemptRecorded, begun.State);
        Assert.Equal(registered.Revision + 1, begun.Revision); Assert.Equal(attempt, begun.AttemptId);
        Assert.Equal((long?)registered.Revision, begun.AttemptExpectedRevision); Assert.Equal(Pins(registered), Pins(begun));
        var replay = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt);
        Assert.False(replay.NewlyRecorded); Assert.Equal(begun.Revision, replay.Revision); Nonexecuting(replay);
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, registered.Revision, Guid.NewGuid()));
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, begun.Revision, attempt));
        var quarantined = await QuarantineAsync(sql, seed, registered.OperationId, begun.Revision);
        Assert.Equal(TargetCreationOperationState.ReconciliationRequired, quarantined.State);
        Assert.Equal(begun.Revision + 1, quarantined.Revision);
        Assert.Equal(TargetCreationQuarantineReason.OutcomeUnknown, quarantined.QuarantineReason);
        replay = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt);
        Assert.False(replay.NewlyRecorded); Assert.Equal(quarantined.State, replay.State);
        Assert.Equal(quarantined.Revision, replay.Revision); Assert.Equal(quarantined.QuarantineReason, replay.QuarantineReason);
        Assert.Equal(attempt, replay.AttemptId); Assert.Equal(Pins(registered), Pins(replay)); Nonexecuting(replay);
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, quarantined.Revision, Guid.NewGuid()));
        await RejectedAsync(() => QuarantineAsync(sql, seed, registered.OperationId, quarantined.Revision));
        Assert.Equal(audits + 2, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Two_contexts_competing_for_different_attempts_record_exactly_one_winner()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await using var leftDb = sql.NewContext(); await using var rightDb = sql.NewContext();
        var left = new SqlTargetCreationOperations(leftDb, seed.Options);
        var right = new SqlTargetCreationOperations(rightDb, seed.Options);
        var leftAttempt = Guid.NewGuid(); var rightAttempt = Guid.NewGuid();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<(TargetCreationOperationReceipt? Receipt, RequestRejectedException? Error)> CompeteAsync(
            SqlTargetCreationOperations service, Guid attempt)
        {
            await ready.Task;
            try { return (await service.BeginAttemptAsync(seed.Admin, registered.OperationId, registered.Revision, attempt, Ct), null); }
            catch (RequestRejectedException error) { return (null, error); }
        }
        var tasks = new[] { CompeteAsync(left, leftAttempt), CompeteAsync(right, rightAttempt) };
        ready.SetResult(true); var results = await Task.WhenAll(tasks);
        var winner = Assert.Single(results, r => r.Receipt is not null).Receipt!;
        Assert.True(winner.NewlyRecorded); Nonexecuting(winner);
        Assert.Equal(409, Assert.Single(results, r => r.Error is not null).Error!.StatusCode);
        Assert.Contains(winner.AttemptId!.Value, new[] { leftAttempt, rightAttempt });
        Assert.Equal(registered.Revision + 1, winner.Revision);
        var replay = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, winner.AttemptId.Value);
        Assert.False(replay.NewlyRecorded); Assert.Equal(winner.Revision, replay.Revision);
        await using var db = sql.NewContext(); Assert.Single(await db.TargetCreationOperations.ToListAsync());
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Owner_and_spoofed_admin_are_denied_and_current_database_role_is_rechecked()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await RejectedAsync(() => RegisterAsync(sql, seed, seed.Owner), 403);
        await RejectedAsync(() => RegisterAsync(sql, seed, new Actor(seed.Owner.UserId, true)), 403);
        var registered = await RegisterAsync(sql, seed); var attempt = Guid.NewGuid();
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt, seed.Owner), 403);
        await RejectedAsync(() => QuarantineAsync(sql, seed, registered.OperationId, registered.Revision, actor: seed.Owner), 403);
        await using (var db = sql.NewContext())
            await db.UserRoles.Where(r => r.UserId == seed.Admin.UserId).ExecuteDeleteAsync();
        await RejectedAsync(() => RegisterAsync(sql, seed), 403);
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt), 403);
        await RejectedAsync(() => QuarantineAsync(sql, seed, registered.OperationId, registered.Revision), 403);
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Current_agent_binding_is_rechecked_before_begin_and_before_exact_attempt_replay()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var attempt = Guid.NewGuid();
        await using (var db = sql.NewContext())
            await new SqlAgentControl(db).RevokeAsync(seed.Admin, seed.Credential.AgentId, Ct);
        var audits = await AuditsAsync(sql); var before = await LifecycleAsync(sql);
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt));
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));

        // A second independently staged environment exercises denial of an otherwise exact recorded-attempt replay.
        await using var replaySql = await SqlServerTestDatabase.CreateAsync(); var replaySeed = await PrepareAsync(replaySql);
        var operation = await RegisterAsync(replaySql, replaySeed); var replayAttempt = Guid.NewGuid();
        await BeginAsync(replaySql, replaySeed, operation.OperationId, operation.Revision, replayAttempt);
        await using (var db = replaySql.NewContext())
            await new SqlAgentControl(db).RevokeAsync(replaySeed.Admin, replaySeed.Credential.AgentId, Ct);
        audits = await AuditsAsync(replaySql); before = await LifecycleAsync(replaySql);
        await RejectedAsync(() => BeginAsync(replaySql, replaySeed, operation.OperationId, operation.Revision, replayAttempt));
        Assert.Equal(audits, await AuditsAsync(replaySql)); Assert.Equal(before, await LifecycleAsync(replaySql));
    }

    [SqlServerFact]
    public async Task Quarantine_is_allowed_after_project_pool_disable_without_rebinding_or_releasing_holds()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var attempt = Guid.NewGuid();
        var begun = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt);
        await using (var db = sql.NewContext())
            await db.ProjectPools.Where(p => p.ProjectId == seed.Project && p.PoolId == seed.Pool)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt));
        var quarantined = await QuarantineAsync(sql, seed, registered.OperationId, begun.Revision,
            TargetCreationQuarantineReason.Cancelled);
        Assert.Equal(TargetCreationOperationState.ReconciliationRequired, quarantined.State);
        Assert.Equal(TargetCreationQuarantineReason.Cancelled, quarantined.QuarantineReason);
        Assert.Equal(begun.Revision + 1, quarantined.Revision); Assert.Equal(Pins(registered), Pins(quarantined));
        Assert.Equal(begun.AttemptId, quarantined.AttemptId); Assert.Equal(begun.AttemptExpectedRevision, quarantined.AttemptExpectedRevision);
        Nonexecuting(quarantined);
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Sql_constraint_rejects_quarantine_without_a_reason_instead_of_accepting_SQL_unknown()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await using (var db = sql.NewContext())
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE [TargetCreationOperations] SET [State] = N'ReconciliationRequired', [Revision] = 2, [QuarantineReason] = NULL WHERE [OperationId] = {registered.OperationId}", Ct));
            Assert.Equal(547, error.Number);
        }
        var replay = await RegisterAsync(sql, seed);
        Assert.Equal(TargetCreationOperationState.Registered, replay.State); Assert.Equal(registered.Revision, replay.Revision);
        Assert.Null(replay.QuarantineReason); Assert.Equal(Pins(registered), Pins(replay));
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Revoked_owner_membership_blocks_registration_and_exact_replay_but_not_quarantine()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var attempt = Guid.NewGuid();
        var begun = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt);
        await using (var db = sql.NewContext())
            await db.ProjectMemberships.Where(x => x.UserId == seed.Owner.UserId && x.ProjectId == seed.Project).ExecuteDeleteAsync();
        var audits = await AuditsAsync(sql);
        await RejectedAsync(() => RegisterAsync(sql, seed));
        await RejectedAsync(() => BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt));
        Assert.Equal(audits, await AuditsAsync(sql));
        var terminal = await QuarantineAsync(sql, seed, begun.OperationId, begun.Revision);
        Assert.Equal(TargetCreationOperationState.ReconciliationRequired, terminal.State);
        Assert.Equal(Pins(registered), Pins(terminal)); Nonexecuting(terminal);
    }

    [SqlServerFact]
    public async Task Quarantine_rejects_malformed_retained_names_before_mutation_or_audit()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed);
        await using (var db = sql.NewContext())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [RestoreIntents] SET [SqlDbName] = N'invalid_retained_name' WHERE [RestoreIntentId] = {seed.Restore.RestoreIntentId}", Ct);
        var audits = await AuditsAsync(sql); var before = await LifecycleAsync(sql);
        await RejectedAsync(() => QuarantineAsync(sql, seed, registered.OperationId, registered.Revision));
        await using var verify = sql.NewContext(); var row = await verify.TargetCreationOperations.SingleAsync();
        Assert.Equal(TargetCreationOperationState.Registered, row.State); Assert.Equal(1L, row.Revision);
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Concurrent_registration_in_two_contexts_records_one_operation_and_one_audit()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await using var leftDb = sql.NewContext(); await using var rightDb = sql.NewContext();
        var left = new SqlTargetCreationOperations(leftDb, seed.Options);
        var right = new SqlTargetCreationOperations(rightDb, seed.Options);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<TargetCreationOperationReceipt> CompeteAsync(SqlTargetCreationOperations service)
        {
            await ready.Task;
            return await service.RegisterAsync(seed.Admin, seed.Order.EnvironmentId, seed.Restore.RestoreIntentId, Ct);
        }
        var tasks = new[] { CompeteAsync(left), CompeteAsync(right) };
        ready.SetResult(true); var results = await Task.WhenAll(tasks);
        var recorded = Assert.Single(results, r => r.NewlyRecorded);
        var replay = Assert.Single(results, r => !r.NewlyRecorded);
        Assert.NotEqual(Guid.Empty, recorded.OperationId); Assert.Equal(Pins(recorded), Pins(replay));
        Assert.Equal(seed.Restore.RestoreIntentId, recorded.RestoreIntentId);
        foreach (var receipt in results)
        {
            Assert.Equal(TargetCreationOperationState.Registered, receipt.State); Assert.Equal(1L, receipt.Revision);
            Assert.Null(receipt.AttemptId); Assert.Null(receipt.AttemptExpectedRevision); Assert.Null(receipt.QuarantineReason);
            Nonexecuting(receipt);
        }
        await using var verify = sql.NewContext(); var row = Assert.Single(await verify.TargetCreationOperations.ToListAsync());
        Assert.Equal(recorded.OperationId, row.OperationId); Assert.Equal(seed.Restore.RestoreIntentId, row.RestoreIntentId);
        Assert.Equal(audits + 1, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Quarantine_before_begin_rejects_every_begin_including_a_repeated_unrecorded_attempt()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var before = await LifecycleAsync(sql);
        var terminal = await QuarantineAsync(sql, seed, registered.OperationId, registered.Revision);
        Assert.Equal(TargetCreationOperationState.ReconciliationRequired, terminal.State);
        Assert.Equal(registered.Revision + 1, terminal.Revision);
        Assert.Null(terminal.AttemptId); Assert.Null(terminal.AttemptExpectedRevision); Nonexecuting(terminal);
        var audits = await AuditsAsync(sql); var attempt = Guid.NewGuid();
        await RejectedAsync(() => BeginAsync(sql, seed, terminal.OperationId, registered.Revision, attempt));
        await RejectedAsync(() => BeginAsync(sql, seed, terminal.OperationId, registered.Revision, attempt));
        await RejectedAsync(() => BeginAsync(sql, seed, terminal.OperationId, terminal.Revision, attempt));
        await RejectedAsync(() => BeginAsync(sql, seed, terminal.OperationId, terminal.Revision, Guid.NewGuid()));
        await using var verify = sql.NewContext(); var row = await verify.TargetCreationOperations.SingleAsync();
        Assert.Equal(terminal.State, row.State); Assert.Equal(terminal.Revision, row.Revision);
        Assert.Equal(terminal.QuarantineReason, row.QuarantineReason); Assert.Equal(terminal.RestoreIntentId, row.RestoreIntentId);
        Assert.Null(row.AttemptId); Assert.Null(row.AttemptExpectedRevision);
        Assert.False(row.Executable); Assert.True(row.ScheduledJobsMustRemainBlocked);
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task SaveChanges_rejects_attempt_reset_replacement_and_terminal_reopening()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var attempt = Guid.NewGuid();
        var begun = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt);
        var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        await using (var db = sql.NewContext())
        {
            var row = await db.TargetCreationOperations.SingleAsync();
            row.State = TargetCreationOperationState.Registered; row.Revision = 1;
            row.AttemptId = null; row.AttemptExpectedRevision = null;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Equal("Creation ledger transition is not permitted.", error.Message);
        }
        await using (var db = sql.NewContext())
        {
            var row = await db.TargetCreationOperations.SingleAsync();
            // Otherwise valid quarantine must not replace the already recorded attempt identity.
            row.State = TargetCreationOperationState.ReconciliationRequired; row.Revision = begun.Revision + 1;
            row.QuarantineReason = TargetCreationQuarantineReason.OutcomeUnknown; row.AttemptId = Guid.NewGuid();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Equal("Creation ledger transition is not permitted.", error.Message);
        }
        var replay = await BeginAsync(sql, seed, registered.OperationId, registered.Revision, attempt);
        Assert.False(replay.NewlyRecorded); Assert.Equal(begun.Revision, replay.Revision); Assert.Equal(attempt, replay.AttemptId);
        Assert.Equal(audits, await AuditsAsync(sql));
        var terminal = await QuarantineAsync(sql, seed, begun.OperationId, begun.Revision);
        audits = await AuditsAsync(sql);
        await using (var db = sql.NewContext())
        {
            var row = await db.TargetCreationOperations.SingleAsync();
            row.State = TargetCreationOperationState.AttemptRecorded; row.Revision = begun.Revision; row.QuarantineReason = null;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Equal("Creation ledger transition is not permitted.", error.Message);
        }
        await using var verify = sql.NewContext(); var retained = await verify.TargetCreationOperations.SingleAsync();
        Assert.Equal(terminal.State, retained.State); Assert.Equal(terminal.Revision, retained.Revision);
        Assert.Equal(attempt, retained.AttemptId); Assert.Equal(terminal.AttemptExpectedRevision, retained.AttemptExpectedRevision);
        Assert.Equal(terminal.QuarantineReason, retained.QuarantineReason);
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task SaveChanges_rejects_each_hard_safety_flag_change_even_during_a_valid_transition()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        foreach (var executable in new[] { true, false })
        {
            await using var db = sql.NewContext(); var row = await db.TargetCreationOperations.SingleAsync();
            row.State = TargetCreationOperationState.AttemptRecorded; row.Revision = registered.Revision + 1;
            row.AttemptId = Guid.NewGuid(); row.AttemptExpectedRevision = registered.Revision;
            if (executable) row.Executable = true;
            else row.ScheduledJobsMustRemainBlocked = false;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Equal("Creation operation anchors and safety flags are immutable.", error.Message);
        }
        var replay = await RegisterAsync(sql, seed);
        Assert.Equal(registered.State, replay.State); Assert.Equal(registered.Revision, replay.Revision);
        Assert.Null(replay.AttemptId); Assert.Null(replay.AttemptExpectedRevision); Nonexecuting(replay);
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task Sql_constraints_reject_hard_flag_changes_and_malformed_attempt_shapes()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        var attempt = Guid.NewGuid();
        var mutations = new (FormattableString Sql, string Constraint)[]
        {
            ($"UPDATE [TargetCreationOperations] SET [Executable] = 1 WHERE [OperationId] = {registered.OperationId}", "CK_TargetCreationOperations_NonExecutable"),
            ($"UPDATE [TargetCreationOperations] SET [ScheduledJobsMustRemainBlocked] = 0 WHERE [OperationId] = {registered.OperationId}", "CK_TargetCreationOperations_JobsBlocked"),
            ($"UPDATE [TargetCreationOperations] SET [State] = N'AttemptRecorded', [Revision] = 2, [AttemptId] = {Guid.Empty}, [AttemptExpectedRevision] = 1 WHERE [OperationId] = {registered.OperationId}", "CK_TargetCreationOperations_Ids"),
            ($"UPDATE [TargetCreationOperations] SET [AttemptId] = {attempt}, [AttemptExpectedRevision] = 1 WHERE [OperationId] = {registered.OperationId}", "CK_TargetCreationOperations_RevisionState"),
            ($"UPDATE [TargetCreationOperations] SET [State] = N'AttemptRecorded', [Revision] = 2, [AttemptId] = {attempt}, [AttemptExpectedRevision] = NULL WHERE [OperationId] = {registered.OperationId}", "CK_TargetCreationOperations_RevisionState")
        };
        foreach (var mutation in mutations)
        {
            await using var db = sql.NewContext();
            var error = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(mutation.Sql, Ct));
            Assert.Equal(547, error.Number); Assert.Contains(mutation.Constraint, error.Message);
        }
        var replay = await RegisterAsync(sql, seed);
        Assert.Equal(Pins(registered), Pins(replay)); Assert.Equal(registered.State, replay.State);
        Assert.Equal(registered.Revision, replay.Revision); Assert.Null(replay.AttemptId);
        Assert.Null(replay.AttemptExpectedRevision); Assert.Null(replay.QuarantineReason); Nonexecuting(replay);
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }

    [SqlServerFact]
    public async Task SaveChanges_rejects_deletion_and_anchor_rewrites_of_the_persisted_operation()
    {
        await using var sql = await SqlServerTestDatabase.CreateAsync(); var seed = await PrepareAsync(sql);
        var registered = await RegisterAsync(sql, seed); var before = await LifecycleAsync(sql); var audits = await AuditsAsync(sql);
        // Other pins live in the existing immutable restore intent; this row anchors them by FK.
        await using (var db = sql.NewContext())
        {
            var row = await db.TargetCreationOperations.SingleAsync();
            db.Entry(row).Property("RestoreIntentId").CurrentValue = Guid.NewGuid();
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        await using (var db = sql.NewContext())
        {
            db.TargetCreationOperations.Remove(await db.TargetCreationOperations.SingleAsync());
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        var replay = await RegisterAsync(sql, seed); Assert.Equal(Pins(registered), Pins(replay));
        Assert.Equal(registered.Revision, replay.Revision); Assert.Equal(registered.State, replay.State);
        Assert.Equal(audits, await AuditsAsync(sql)); Assert.Equal(before, await LifecycleAsync(sql));
    }
}
