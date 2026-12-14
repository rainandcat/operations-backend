using Operations.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Operations.Data;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddDbContext<OperationsDb>(options =>
    options.UseSqlServer(OperationsDb.ConnectionString(builder.Configuration)));
builder.Services.AddHostedService<DashboardWorker>();
using var host = builder.Build();
if (args.Length > 0 && args[0] == "--replay")
{
    if (args.Length != 2 || !Guid.TryParse(args[1], out var id))
        throw new ArgumentException("Usage: --replay <event-guid>");
    await using var scope = host.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<OperationsDb>();
    var updated = await DashboardProcessor.ReplayAsync(db, id, default);
    Console.WriteLine(updated == 1 ? $"Requeued {id}" : $"No dead letter found for {id}");
    Environment.ExitCode = updated == 1 ? 0 : 1;
    return;
}
await host.RunAsync();

internal sealed class DashboardWorker(IServiceScopeFactory scopes, ILogger<DashboardWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            Guid? eventId = null;
            var retryCount = 0;
            double? waitingSeconds = null;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<OperationsDb>();
                var processed = await DashboardProcessor.ProcessNextAsync(db, ct, message =>
                {
                    eventId = message.Id;
                    retryCount = message.FailureCount;
                    waitingSeconds = (DateTimeOffset.UtcNow - message.CreatedAt).TotalSeconds;
                });
                if (processed is null)
                {
                    failures = 0;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }
                logger.LogInformation("Processed event {EventId} after {WaitingSeconds:F2}s with {RetryCount} retries",
                    eventId, waitingSeconds, retryCount);
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                if (eventId.HasValue)
                {
                    logger.LogWarning("Event {EventId} failed on attempt {Attempt} of {Limit} ({ErrorType})",
                        eventId, retryCount + 1, DashboardProcessor.MaxFailures, error.GetType().Name);
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
                    continue;
                }
                failures = Math.Min(failures + 1, 30);
                logger.LogWarning("Outbox attempt {RetryCount} failed for {EventId} after {WaitingSeconds:F2}s ({ErrorType})",
                    failures, eventId, waitingSeconds, error.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, failures - 1))), ct);
            }
        }
    }
}
