using BuildSystem.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace BuildSystem.Infrastructure;

public sealed class BuildSystemUser : IdentityUser<Guid>;

public sealed class Project { public Guid Id { get; set; } public string Name { get; set; } = ""; public bool Enabled { get; set; } = true; public string PreparationProfileVersion { get; set; } = ""; public string IsolationPolicyId { get; set; } = ""; }
public sealed class ProjectMembership { public Guid UserId { get; set; } public Guid ProjectId { get; set; } public string Role { get; set; } = "Developer"; }
public sealed class ArchiveRoot { public Guid Id { get; set; } public bool Enabled { get; set; } public Guid AgentScopeId { get; set; } public string IsolationPolicyId { get; set; } = ""; public long MaxArchiveBytes { get; set; } public long MaxStagingBytes { get; set; } }
public sealed class ArchiveRootProject { public Guid RootId { get; set; } public Guid ProjectId { get; set; } }
public sealed class DiskArchive { public Guid Id { get; set; } public Guid RootId { get; set; } public string RelativePath { get; set; } = ""; }
public sealed class DiskArchiveVersion { public Guid Id { get; set; } public Guid ArchiveId { get; set; } public string Sha256 { get; set; } = ""; public long SizeBytes { get; set; } public string Format { get; set; } = ""; public string State { get; set; } = "Unavailable"; public long EstimatedDbBytes { get; set; } }
public sealed class EnvironmentPool { public bool SupportsDt { get; set; } public bool SupportsBak { get; set; } public bool IsolationVerified { get; set; } public bool ScheduledJobsSuppressionVerified { get; set; } public bool ResourceLimitVerified { get; set; } public Guid Id { get; set; } public Guid ClusterId { get; set; } public Guid SqlServerId { get; set; } public Guid AgentScopeId { get; set; } public bool Enabled { get; set; } public string IsolationPolicyId { get; set; } = ""; public long CapacityBytes { get; set; } public long MaxEnvironmentBytes { get; set; } public long MaxStagingBytes { get; set; } public int MaxConcurrentProvisioning { get; set; } }
public sealed class ProjectPool { public Guid ProjectId { get; set; } public Guid PoolId { get; set; } public bool Enabled { get; set; } }
public sealed class EnvironmentQuota { public Guid SubjectId { get; set; } public int MaxActiveEnvironments { get; set; } public int MaxConcurrentProvisioning { get; set; } public long MaxStorageBytes { get; set; } public int MaxTtlDays { get; set; } }
public sealed class EnvironmentRequest { public Guid Id { get; set; } public Guid OwnerId { get; set; } public Guid ProjectId { get; set; } public Guid EnvironmentId { get; set; } public Guid JobId { get; set; } public Guid ArchiveVersionId { get; set; } public string IdempotencyKey { get; set; } = ""; public string PayloadHash { get; set; } = ""; public string DisplayName { get; set; } = ""; public string State { get; set; } = "Pending"; public int TtlDays { get; set; } public DateTimeOffset CreatedAt { get; set; } }
public sealed class EnvironmentReservation { public Guid Id { get; set; } public Guid OwnerId { get; set; } public Guid PoolId { get; set; } public Guid SqlServerId { get; set; } public Guid ClusterId { get; set; } public string SqlDbName { get; set; } = ""; public string InfobaseName { get; set; } = ""; public long ReservedBytes { get; set; } public long StagingBytes { get; set; } public string State { get; set; } = "Held"; }
public sealed class EnvironmentRecord { public bool HasUnsettledProvisioningOperation { get; set; } = true; public Guid Id { get; set; } public Guid RequestId { get; set; } public Guid OwnerId { get; set; } public Guid ProjectId { get; set; } public Guid PoolId { get; set; } public Guid ReservationId { get; set; } public string DisplayName { get; set; } = ""; public string State { get; set; } = "Requested"; public DateTimeOffset? ExpiresAt { get; set; } public byte[] RowVersion { get; set; } = []; }
public sealed class EnvironmentJob { public Guid Id { get; set; } public Guid RequestId { get; set; } public Guid EnvironmentId { get; set; } public string Kind { get; set; } = "ProvisionArchive"; public string State { get; set; } = "Pending"; public string SnapshotJson { get; set; } = ""; public DateTimeOffset CreatedAt { get; set; } }
public sealed class AuditEvent { public Guid Id { get; set; } public Guid ActorId { get; set; } public string Action { get; set; } = ""; public Guid TargetId { get; set; } public DateTimeOffset CreatedAt { get; set; } }

public sealed partial class BuildSystemDbContext(DbContextOptions<BuildSystemDbContext> options)
    : IdentityDbContext<BuildSystemUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectMembership> ProjectMemberships => Set<ProjectMembership>();
    public DbSet<ArchiveRoot> ArchiveRoots => Set<ArchiveRoot>();
    public DbSet<ArchiveRootProject> ArchiveRootProjects => Set<ArchiveRootProject>();
    public DbSet<DiskArchive> DiskArchives => Set<DiskArchive>();
    public DbSet<DiskArchiveVersion> DiskArchiveVersions => Set<DiskArchiveVersion>();
    public DbSet<EnvironmentPool> EnvironmentPools => Set<EnvironmentPool>();
    public DbSet<ProjectPool> ProjectPools => Set<ProjectPool>();
    public DbSet<EnvironmentQuota> EnvironmentQuotas => Set<EnvironmentQuota>();
    public DbSet<EnvironmentRequest> EnvironmentRequests => Set<EnvironmentRequest>();
    public DbSet<EnvironmentReservation> EnvironmentReservations => Set<EnvironmentReservation>();
    public DbSet<EnvironmentRecord> TestEnvironments => Set<EnvironmentRecord>();
    public DbSet<EnvironmentJob> EnvironmentJobs => Set<EnvironmentJob>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<TargetRegistrationEvidenceRecord> TargetRegistrationEvidenceReceipts => Set<TargetRegistrationEvidenceRecord>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        GuardImmutableSnapshots();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        GuardImmutableSnapshots();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void GuardImmutableSnapshots()
    {
        ChangeTracker.DetectChanges();
        GuardCreationPermits();
        GuardCreationExecutionClaims();
        GuardPendingArchiveCancellations();
        if (ChangeTracker.Entries<ObservationClosureRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Observation closure receipts are immutable.");
        if (ChangeTracker.Entries<TargetRegistrationEvidenceRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Target registration evidence receipts are immutable.");
        GuardTargetCredentials();
        if (ChangeTracker.Entries<TargetObservationReceiptRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Target observation receipts are immutable.");
        if (ChangeTracker.Entries<TargetObservationRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Target observation assignments are immutable.");
        if (ChangeTracker.Entries<CreationOperationRecord>().Any(x => x.State == EntityState.Deleted ||
            x.State == EntityState.Modified && (x.Property(nameof(CreationOperationRecord.OperationId)).IsModified ||
                x.Property(nameof(CreationOperationRecord.RestoreIntentId)).IsModified ||
                x.Property(nameof(CreationOperationRecord.Executable)).IsModified ||
                x.Property(nameof(CreationOperationRecord.ScheduledJobsMustRemainBlocked)).IsModified)))
            throw new InvalidOperationException("Creation operation anchors and safety flags are immutable.");
        foreach (var entry in ChangeTracker.Entries<CreationOperationRecord>().Where(x => x.State == EntityState.Modified))
        {
            var original = (CreationOperationRecord)entry.OriginalValues.ToObject();
            var current = entry.Entity;
            var fromRegistered = original.State == BuildSystem.Domain.TargetCreationOperationState.Registered && original.Revision == 1 &&
                original.AttemptId is null && original.AttemptExpectedRevision is null && original.QuarantineReason is null;
            var fromAttempt = original.State == BuildSystem.Domain.TargetCreationOperationState.AttemptRecorded && original.Revision == 2 &&
                original.AttemptId is not null && original.AttemptId != Guid.Empty && original.AttemptExpectedRevision == 1 && original.QuarantineReason is null;
            var toAttempt = fromRegistered && current.State == BuildSystem.Domain.TargetCreationOperationState.AttemptRecorded &&
                current.AttemptId is not null && current.AttemptId != Guid.Empty && current.AttemptExpectedRevision == 1 && current.QuarantineReason is null;
            var toQuarantine = (fromRegistered || fromAttempt) && current.State == BuildSystem.Domain.TargetCreationOperationState.ReconciliationRequired &&
                current.AttemptId == original.AttemptId && current.AttemptExpectedRevision == original.AttemptExpectedRevision &&
                current.QuarantineReason is not null && Enum.IsDefined(current.QuarantineReason.Value);
            if (current.Revision != original.Revision + 1 || !(toAttempt || toQuarantine))
                throw new InvalidOperationException("Creation ledger transition is not permitted.");
        }
        if (ChangeTracker.Entries<RestoreIntentRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Restore intents and retained holds are immutable.");
        if (ChangeTracker.Entries<StagingAllocationReleaseRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Staging allocation releases are immutable.");
        if (ChangeTracker.Entries<StageCleanupResultRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Stage cleanup results are immutable.");
        if (ChangeTracker.Entries<StageCleanupAuthorizationRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Stage cleanup authorizations are immutable.");
        if (ChangeTracker.Entries<StageRetirementIntent>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Stage retirement intents are immutable.");
        if (ChangeTracker.Entries<StagedArtifact>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Staged artifact receipts are immutable.");
        foreach (var entry in ChangeTracker.Entries<EnvironmentJob>().Where(x => x.State == EntityState.Modified))
            if (new[] { nameof(EnvironmentJob.SnapshotJson), nameof(EnvironmentJob.Kind), nameof(EnvironmentJob.RequestId), nameof(EnvironmentJob.EnvironmentId) }
                .Any(name => entry.Property(name).IsModified))
                throw new InvalidOperationException("Provisioning intent snapshots are immutable.");
        foreach (var entry in ChangeTracker.Entries<DiskArchiveVersion>().Where(x => x.State == EntityState.Modified))
            if (new[] { nameof(DiskArchiveVersion.ArchiveId), nameof(DiskArchiveVersion.Sha256), nameof(DiskArchiveVersion.SizeBytes), nameof(DiskArchiveVersion.Format), nameof(DiskArchiveVersion.EstimatedDbBytes) }
                .Any(name => entry.Property(name).IsModified))
                throw new InvalidOperationException("Archive versions are immutable; publish a new version.");
    }

    private static void ConfigureTargetRegistrationEvidenceModel(ModelBuilder b)
    {
        var row = b.Entity<TargetRegistrationEvidenceRecord>();
        row.HasKey(x => x.ClaimId);
        row.Property(x => x.ClaimId).ValueGeneratedNever();
        row.HasIndex(x => x.OperationId).IsUnique();
        row.HasIndex(x => x.AttemptId).IsUnique();
        row.HasIndex(x => x.RacObservationId).IsUnique();
        row.HasIndex(x => x.SqlObservationId).IsUnique();
        row.HasOne<TargetCreationExecutionClaim>().WithMany().HasForeignKey(x => x.ClaimId).OnDelete(DeleteBehavior.Restrict);
        row.HasOne<CreationOperationRecord>().WithMany().HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Restrict);
        row.Property(x => x.RegistrationProfileId).HasMaxLength(64).UseCollation("Latin1_General_100_BIN2");
        row.Property(x => x.InfobaseName).HasMaxLength(128).UseCollation("Latin1_General_100_BIN2");
        row.Property(x => x.SqlServer).HasMaxLength(255).UseCollation("Latin1_General_100_BIN2");
        row.Property(x => x.DatabaseName).HasMaxLength(128).UseCollation("Latin1_General_100_BIN2");
        row.Property(x => x.SqlCreateDate).HasMaxLength(33).UseCollation("Latin1_General_100_BIN2");
        row.Property(x => x.SqlState).HasMaxLength(16).UseCollation("Latin1_General_100_BIN2");
        row.Property(x => x.AcceptedAt).HasPrecision(7);
        row.ToTable("TargetRegistrationEvidenceRecords", t =>
        {
            t.HasTrigger("TR_TargetRegistrationEvidenceRecords_AppendOnly");
            t.UseSqlOutputClause(false);
            t.HasCheckConstraint("CK_TargetRegistrationEvidenceRecords_Positive", "[SqlDatabaseId] > 0 AND [FencingToken] > 0");
            t.HasCheckConstraint("CK_TargetRegistrationEvidenceRecords_DistinctObservations", "[RacObservationId] <> [SqlObservationId]");
            t.HasCheckConstraint("CK_TargetRegistrationEvidenceRecords_Profile", "[RegistrationProfileId] = N'rac-registration-8.3.22.2557-v1' AND DATALENGTH([RegistrationProfileId]) = 62");
            t.HasCheckConstraint("CK_TargetRegistrationEvidenceRecords_SqlState", "[SqlState] = N'ONLINE' AND DATALENGTH([SqlState]) = 12");
            t.HasCheckConstraint("CK_TargetRegistrationEvidenceRecords_CreateDate", "LEN([SqlCreateDate]) BETWEEN 1 AND 33");
            t.HasCheckConstraint("CK_TargetRegistrationEvidenceRecords_AcceptedAt", "DATEPART(TZOFFSET, [AcceptedAt]) = 0");
            t.HasCheckConstraint("CK_TargetRegistrationEvidenceRecords_Names", "LEN([InfobaseName]) > 0 AND LEN([SqlServer]) > 0 AND LEN([DatabaseName]) > 0");
            t.HasCheckConstraint("CK_TargetRegistrationEvidenceRecords_Ids", "[ClaimId] <> '00000000-0000-0000-0000-000000000000' AND [OperationId] <> '00000000-0000-0000-0000-000000000000' AND [AgentId] <> '00000000-0000-0000-0000-000000000000' AND [AttemptId] <> '00000000-0000-0000-0000-000000000000' AND [PermitId] <> '00000000-0000-0000-0000-000000000000' AND [CredentialId] <> '00000000-0000-0000-0000-000000000000' AND [CreationEndpointMappingId] <> '00000000-0000-0000-0000-000000000000' AND [RestoreIntentId] <> '00000000-0000-0000-0000-000000000000' AND [TargetIncarnationId] <> '00000000-0000-0000-0000-000000000000' AND [ReservationId] <> '00000000-0000-0000-0000-000000000000' AND [CanonicalClusterId] <> '00000000-0000-0000-0000-000000000000' AND [CanonicalSqlServerId] <> '00000000-0000-0000-0000-000000000000' AND [ReportedInfobaseId] <> '00000000-0000-0000-0000-000000000000' AND [RacObservationId] <> '00000000-0000-0000-0000-000000000000' AND [SqlObservationId] <> '00000000-0000-0000-0000-000000000000' AND [RacEndpointMappingId] <> '00000000-0000-0000-0000-000000000000' AND [SqlEndpointMappingId] <> '00000000-0000-0000-0000-000000000000'");
        });
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        ConfigureAgentModel(b);
        ConfigureArtifactModel(b);
        ConfigureStageRetirementModel(b);
        ConfigureRestoreIntentModel(b);
        ConfigureCreationOperationModel(b);
        ConfigureCreationPermitModel(b);
        ConfigureCreationExecutionClaimModel(b);
        ConfigureTargetRegistrationEvidenceModel(b);
        ConfigureTargetCredentials(b);
        ConfigureTargetObservationModel(b);
        ConfigureTargetObservationReceiptModel(b);
        ConfigureStageCleanupModel(b);
        ConfigureStageCleanupResultModel(b);
        ConfigureStagingAllocationReleaseModel(b);
        ConfigurePendingArchiveCancellationModel(b);
        ConfigureObservationClosureModel(b);
        b.Entity<ProjectMembership>().HasKey(x => new { x.UserId, x.ProjectId });
        b.Entity<ArchiveRootProject>().HasKey(x => new { x.RootId, x.ProjectId });
        b.Entity<ProjectPool>().HasKey(x => new { x.ProjectId, x.PoolId });
        b.Entity<EnvironmentQuota>().HasKey(x => x.SubjectId);
        b.Entity<EnvironmentRequest>().HasIndex(x => new { x.OwnerId, x.IdempotencyKey }).IsUnique();
        b.Entity<EnvironmentRequest>().Property(x => x.IdempotencyKey).UseCollation("Latin1_General_100_BIN2").HasMaxLength(128);
        b.Entity<EnvironmentRequest>().Property(x => x.PayloadHash).HasMaxLength(64);
        b.Entity<EnvironmentReservation>().HasIndex(x => new { x.SqlServerId, x.SqlDbName }).IsUnique();
        b.Entity<EnvironmentReservation>().HasIndex(x => new { x.ClusterId, x.InfobaseName }).IsUnique();
        b.Entity<EnvironmentRecord>().HasIndex(x => x.RequestId).IsUnique();
        b.Entity<EnvironmentRecord>().HasIndex(x => x.ReservationId).IsUnique();
        b.Entity<EnvironmentRecord>().Property(x => x.RowVersion).IsRowVersion();
        b.Entity<DiskArchive>().HasIndex(x => new { x.RootId, x.RelativePath }).IsUnique();
        b.Entity<DiskArchiveVersion>().HasIndex(x => new { x.ArchiveId, x.Sha256 }).IsUnique();
        b.Entity<EnvironmentJob>().HasIndex(x => x.RequestId).IsUnique();
        b.Entity<ArchiveRoot>().Property(x => x.IsolationPolicyId).HasMaxLength(128);
        b.Entity<EnvironmentPool>().Property(x => x.IsolationPolicyId).HasMaxLength(128);
        b.Entity<Project>().Property(x => x.IsolationPolicyId).HasMaxLength(128);
        b.Entity<Project>().Property(x => x.PreparationProfileVersion).HasMaxLength(128);
        b.Entity<DiskArchiveVersion>().Property(x => x.Sha256).HasMaxLength(64);
        b.Entity<DiskArchiveVersion>().Property(x => x.Format).HasMaxLength(16);
        b.Entity<EnvironmentReservation>().Property(x => x.SqlDbName).HasMaxLength(128);
        b.Entity<EnvironmentReservation>().Property(x => x.InfobaseName).HasMaxLength(128);
        b.Entity<DiskArchive>().Property(x => x.RelativePath).HasMaxLength(400).UseCollation("Latin1_General_100_CI_AS_KS_WS");
        b.Entity<ProjectMembership>().HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProjectMembership>().HasOne<BuildSystemUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ArchiveRootProject>().HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ArchiveRootProject>().HasOne<ArchiveRoot>().WithMany().HasForeignKey(x => x.RootId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DiskArchive>().HasOne<ArchiveRoot>().WithMany().HasForeignKey(x => x.RootId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DiskArchiveVersion>().HasOne<DiskArchive>().WithMany().HasForeignKey(x => x.ArchiveId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProjectPool>().HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProjectPool>().HasOne<EnvironmentPool>().WithMany().HasForeignKey(x => x.PoolId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentQuota>().HasOne<BuildSystemUser>().WithMany().HasForeignKey(x => x.SubjectId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentRequest>().HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentRequest>().HasOne<BuildSystemUser>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentRequest>().HasOne<DiskArchiveVersion>().WithMany().HasForeignKey(x => x.ArchiveVersionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentReservation>().HasOne<EnvironmentPool>().WithMany().HasForeignKey(x => x.PoolId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentReservation>().HasOne<BuildSystemUser>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentRecord>().HasOne<EnvironmentRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentRecord>().HasOne<EnvironmentReservation>().WithMany().HasForeignKey(x => x.ReservationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentJob>().HasOne<EnvironmentRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EnvironmentJob>().HasOne<EnvironmentRecord>().WithMany().HasForeignKey(x => x.EnvironmentId).OnDelete(DeleteBehavior.Restrict);
        // Request receipt IDs deliberately have no reverse FK: avoid circular insert dependencies.
    }
}
