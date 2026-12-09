using Microsoft.EntityFrameworkCore;

namespace BuildSystem.Infrastructure;

/// <summary>Historical closure only: neither an execution grant nor a release of staging bytes.</summary>
public sealed class ObservationClosureRecord
{
    public Guid EnvironmentId { get; set; }
    public Guid RestoreIntentId { get; set; }
    public Guid ReservationId { get; set; }
    public Guid EvidenceReceiptId { get; set; }
    public Guid ActorId { get; set; }
    public DateTimeOffset ClosedAt { get; set; }
}

public sealed partial class BuildSystemDbContext
{
    public DbSet<ObservationClosureRecord> ObservationClosures => Set<ObservationClosureRecord>();

    private static void ConfigureObservationClosureModel(ModelBuilder b)
    {
        var row = b.Entity<ObservationClosureRecord>();
        row.HasKey(x => x.EnvironmentId);
        row.Property(x => x.EnvironmentId).ValueGeneratedNever();
        row.HasIndex(x => x.RestoreIntentId).IsUnique();
        row.HasIndex(x => x.ReservationId).IsUnique();
        row.HasIndex(x => x.EvidenceReceiptId).IsUnique();
        row.HasOne<EnvironmentRecord>().WithMany().HasForeignKey(x => x.EnvironmentId).OnDelete(DeleteBehavior.Restrict);
        row.HasOne<RestoreIntentRecord>().WithMany().HasForeignKey(x => x.RestoreIntentId).OnDelete(DeleteBehavior.Restrict);
        row.HasOne<EnvironmentReservation>().WithMany().HasForeignKey(x => x.ReservationId).OnDelete(DeleteBehavior.Restrict);
        row.HasOne<TargetObservationReceiptRecord>().WithMany().HasForeignKey(x => x.EvidenceReceiptId).OnDelete(DeleteBehavior.Restrict);
        row.HasOne<BuildSystemUser>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        row.ToTable(t =>
        {
            t.HasTrigger("TR_ObservationClosures_Immutable");
            t.HasCheckConstraint("CK_ObservationClosures_ClosedAtUtc", "DATEPART(TZOFFSET,[ClosedAt]) = 0");
        });
    }
}
