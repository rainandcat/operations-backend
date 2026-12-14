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
                var processed = await DashboardProcessor.ProcessNextAsync(db, ct, message =>
                {
                    eventId = message.Id;
                    waitingSeconds = (DateTimeOffset.UtcNow - message.CreatedAt).TotalSeconds;
                });
                if (processed is null)
                {
                    failures = 0;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }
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
