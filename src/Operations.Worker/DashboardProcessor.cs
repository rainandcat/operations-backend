using Microsoft.EntityFrameworkCore;
using Operations.Data;

namespace Operations.Worker;

public static class DashboardProcessor
{
    public const int MaxFailures = 5;

    public static Task<int> ReplayAsync(OperationsDb db, Guid id, CancellationToken ct) =>
        db.OutboxEvents.Where(e => e.Id == id && e.DeadLetteredAt != null && e.ProcessedAt == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(e => e.DeadLetteredAt, (DateTimeOffset?)null)
                .SetProperty(e => e.NextAttemptAt, (DateTimeOffset?)null)
                .SetProperty(e => e.LastErrorType, (string?)null)
                .SetProperty(e => e.FailureCount, 0), ct);

    public static async Task<Guid?> ProcessNextAsync(OperationsDb db, CancellationToken ct,
        Action<OutboxEvent>? onClaim = null)
    {
        OutboxEvent? claimed = null;
        try
        {
            return await ConsumeAsync(db, ct, e =>
            {
                claimed = e;
                onClaim?.Invoke(e);
            });
        }
        catch (Exception ex) when (claimed != null && !ct.IsCancellationRequested)
        {
            // The consumption transaction has rolled back. Do not overwrite another worker's progress.
            db.ChangeTracker.Clear();
            var count = claimed.FailureCount + 1;
            var now = DateTimeOffset.UtcNow;
            DateTimeOffset? dead = count >= MaxFailures ? now : null;
            DateTimeOffset? retry = dead == null ? now.AddSeconds(1 << (count - 1)) : null;
            var error = ex.GetType().Name;
            await db.OutboxEvents
                .Where(e => e.Id == claimed.Id && e.ProcessedAt == null && e.DeadLetteredAt == null &&
                            e.FailureCount == claimed.FailureCount && e.NextAttemptAt == claimed.NextAttemptAt)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(e => e.FailureCount, count)
                    .SetProperty(e => e.NextAttemptAt, retry)
                    .SetProperty(e => e.DeadLetteredAt, dead)
                    .SetProperty(e => e.LastErrorType, error), ct);
            throw;
        }
    }

    private static async Task<Guid?> ConsumeAsync(OperationsDb db, CancellationToken ct,
        Action<OutboxEvent>? onClaim = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var pending = await db.OutboxEvents.FromSqlRaw("""
            SELECT TOP (1) * FROM OutboxEvents WITH (UPDLOCK, ROWLOCK)
            WHERE ProcessedAt IS NULL AND DeadLetteredAt IS NULL
              AND (NextAttemptAt IS NULL OR NextAttemptAt <= SYSUTCDATETIME())
            ORDER BY CreatedAt, Id
            """).ToListAsync(ct);
        var message = pending.SingleOrDefault();
        if (message is null) return null;

        onClaim?.Invoke(message);
        var now = DateTimeOffset.UtcNow;

        if (message.Kind != ReviewDecided.Kind)
            throw new InvalidOperationException("Unsupported outbox event kind.");

        if (!await db.ProcessedEvents.AnyAsync(e => e.Id == message.Id, ct))
        {
            var updated = await db.DashboardSummary.Where(s => s.Id == 1 && s.PendingReviewCount > 0)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.PendingReviewCount, s => s.PendingReviewCount - 1)
                    .SetProperty(s => s.UpdatedAt, now), ct);
            if (updated != 1) throw new InvalidOperationException("Dashboard pending count is inconsistent.");
            db.ProcessedEvents.Add(new ProcessedEvent(message.Id, now));
        }

        message.ProcessedAt = now;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return message.Id;
    }
}
