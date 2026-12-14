using Microsoft.EntityFrameworkCore;
using Operations.Data;

namespace Operations.Worker;

public static class DashboardProcessor
{
    public static async Task<Guid?> ProcessNextAsync(OperationsDb db, CancellationToken ct,
        Action<OutboxEvent>? onClaim = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var pending = await db.OutboxEvents.FromSqlRaw("""
            SELECT TOP (1) * FROM OutboxEvents WITH (UPDLOCK, ROWLOCK)
            WHERE ProcessedAt IS NULL ORDER BY CreatedAt, Id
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
