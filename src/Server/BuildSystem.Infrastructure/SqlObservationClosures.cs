using System.Data;
using BuildSystem.Application;
using Microsoft.EntityFrameworkCore;

namespace BuildSystem.Infrastructure;

public sealed record ObservationClosureReceipt(Guid EnvironmentId, Guid RestoreIntentId,
    Guid ReservationId, Guid EvidenceReceiptId, DateTimeOffset ClosedAt, bool NewlyRecorded);

/// <summary>Closes only observation metadata. Does not read or modify the physical target or archive.</summary>
public sealed class SqlObservationClosures(BuildSystemDbContext db, bool enabled = false)
{
    private readonly SqlTargetCreationOperations locks = new(db, new());

    public Task<ObservationClosureReceipt> CloseAsync(Actor actor, Guid environmentId,
        Guid restoreIntentId, Guid evidenceReceiptId, CancellationToken ct)
    {
        if (!enabled) throw new RequestRejectedException(409, "ObservationClosureDisabled");
        if (environmentId == Guid.Empty || restoreIntentId == Guid.Empty || evidenceReceiptId == Guid.Empty)
            throw new RequestRejectedException(400, "InvalidObservationClosure");
        if (actor is null || actor.UserId == Guid.Empty) throw NotFound();

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            var hint = await (from env in db.TestEnvironments.AsNoTracking()
                              join intent in db.RestoreIntents.AsNoTracking() on env.Id equals intent.EnvironmentId
                              where env.Id == environmentId && intent.RestoreIntentId == restoreIntentId
                              select new { env.OwnerId, env.PoolId, intent.RootId }).SingleOrDefaultAsync(ct);

            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await locks.Lock("BuildSystem:agent-control", ct);
            if (hint is not null)
            {
                await locks.Lock("BuildSystem:owner:" + hint.OwnerId.ToString("N"), ct);
                await locks.Lock("BuildSystem:root:" + hint.RootId.ToString("N"), ct);
                await locks.Lock("BuildSystem:pool:" + hint.PoolId.ToString("N"), ct);
            }
            var admin = from m in db.UserRoles join r in db.Roles on m.RoleId equals r.Id
                        where m.UserId == actor.UserId && r.NormalizedName == "ADMINISTRATOR" select m.UserId;
            var e = await db.TestEnvironments.AsTracking().SingleOrDefaultAsync(e => e.Id == environmentId &&
                db.Users.Any(u => u.Id == actor.UserId) &&
                (admin.Any() || (e.OwnerId == actor.UserId && db.ProjectMemberships.Any(m =>
                    m.UserId == actor.UserId && m.ProjectId == e.ProjectId))), ct) ?? throw NotFound();
            var i = await db.RestoreIntents.AsNoTracking().SingleOrDefaultAsync(i => i.RestoreIntentId == restoreIntentId &&
                i.EnvironmentId == environmentId, ct);
            if (hint is null || i is null || e.OwnerId != hint.OwnerId || e.PoolId != hint.PoolId || i.RootId != hint.RootId ||
                i.ReservationId != e.ReservationId || i.PoolId != e.PoolId || i.RequestId != e.RequestId)
                throw Mismatch();
            var root = await (from q in db.EnvironmentRequests join v in db.DiskArchiveVersions on q.ArchiveVersionId equals v.Id
                              join a in db.DiskArchives on v.ArchiveId equals a.Id
                              where q.Id == e.RequestId select (Guid?)a.RootId).SingleOrDefaultAsync(ct);
            if (root != hint.RootId) throw Mismatch();

            var c = await db.ObservationClosures.AsNoTracking().SingleOrDefaultAsync(c => c.EnvironmentId == e.Id, ct);
            bool newlyRecorded = c is null;
            if (c is null)
            {
                if (e.State != "Requested" || !e.HasUnsettledProvisioningOperation ||
                    !await db.EnvironmentRequests.AnyAsync(q => q.Id == e.RequestId && q.State == "Pending", ct) ||
                    !await db.TargetObservationReceipts.AnyAsync(r => r.ReceiptId == evidenceReceiptId &&
                        db.TargetObservations.Any(o => o.ObservationRequestId == r.ObservationRequestId &&
                            o.RestoreIntentId == restoreIntentId), ct)) throw Mismatch();
                var now = await db.Database.SqlQuery<DateTimeOffset>(
                    $"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(ct);
                c = new() { EnvironmentId = e.Id, RestoreIntentId = restoreIntentId, ReservationId = e.ReservationId,
                    EvidenceReceiptId = evidenceReceiptId, ActorId = actor.UserId, ClosedAt = now };
                db.ObservationClosures.Add(c);
                e.State = "ObservationClosed";
                e.HasUnsettledProvisioningOperation = false;
                await db.SaveChangesAsync(ct);
            }
            // Revalidate the exact same predicate used for quota relief before making any change durable.
            if (c.RestoreIntentId != restoreIntentId || c.EvidenceReceiptId != evidenceReceiptId || c.ReservationId != e.ReservationId ||
                !await ObservationClosureProof.Confirmed(db).AnyAsync(x => x.EnvironmentId == e.Id, ct)) throw Mismatch();
            await tx.CommitAsync(ct);
            return new ObservationClosureReceipt(e.Id, restoreIntentId, c.ReservationId, evidenceReceiptId, c.ClosedAt, newlyRecorded);
        });
    }

    private static RequestRejectedException NotFound() => new(404, "ObservationClosureNotFound");
    private static RequestRejectedException Mismatch() => new(409, "ObservationClosureMismatch");
}
