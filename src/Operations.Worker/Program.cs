using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Operations.Data;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDbContext<OperationsDb>(options =>
    options.UseSqlServer(OperationsDb.ConnectionString(builder.Configuration)));
builder.Services.AddHostedService<DashboardWorker>();
using var host = builder.Build();
await host.RunAsync();

internal sealed class DashboardWorker(IServiceScopeFactory scopes, ILogger<DashboardWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            Guid? eventId = null;
            double? waitingSeconds = null;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<OperationsDb>();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var pending = await db.OutboxEvents.FromSqlRaw("""
                    SELECT TOP (1) * FROM OutboxEvents WITH (UPDLOCK, ROWLOCK)
                    WHERE ProcessedAt IS NULL ORDER BY CreatedAt, Id
                    """).ToListAsync(ct);
                var message = pending.SingleOrDefault();
                if (message is null)
                {
                    await transaction.CommitAsync(ct);
                    failures = 0;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }

                eventId = message.Id;
                var now = DateTimeOffset.UtcNow;
                waitingSeconds = (now - message.CreatedAt).TotalSeconds;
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
                logger.LogInformation("Processed event {EventId} after {WaitingSeconds:F2}s with {RetryCount} retries",
                    eventId, waitingSeconds, failures);
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                failures = Math.Min(failures + 1, 30);
                logger.LogWarning("Outbox attempt {RetryCount} failed for {EventId} after {WaitingSeconds:F2}s ({ErrorType})",
                    failures, eventId, waitingSeconds, error.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, failures - 1))), ct);
            }
        }
    }
}
