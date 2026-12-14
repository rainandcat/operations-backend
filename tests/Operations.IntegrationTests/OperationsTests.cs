using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Operations.Data;
using Operations.Worker;
using Xunit;

public sealed class OperationsTests : IAsyncLifetime
{
    private const string Manager = "/api/v1/manager";
    private const string Client = "/api/v1/client";
    private const string Decision = Manager + "/reviews/R-1001/decision";
    private readonly string password = Guid.NewGuid().ToString("N");
    private readonly WebApplicationFactory<DatabaseReady> app;
    private readonly string connection;
    private bool created;

    public OperationsTests()
    {
        var sql = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPERATIONS_TEST_SQL")
            ?? "Server=localhost;Integrated Security=True;TrustServerCertificate=True");
        if (sql.DataSource is not ("localhost" or "127.0.0.1" or "localhost,1433"))
            throw new InvalidOperationException("Only a local test SQL Server is supported.");
        sql.InitialCatalog = "OperationsTests_" + Guid.NewGuid().ToString("N");
        sql.Pooling = false;
        connection = sql.ConnectionString;
        app = new WebApplicationFactory<DatabaseReady>().WithWebHostBuilder(b => b
            .UseEnvironment("Development")
            .UseSetting("ConnectionStrings:Operations", connection)
            .UseSetting("Logging:LogLevel:Default", "Critical"));
    }

    private OperationsDb Db() => new(new DbContextOptionsBuilder<OperationsDb>().UseSqlServer(connection).Options);

    private async Task Seed(OperationsDb db)
    {
        var config = new ConfigurationManager { ["Operations:DemoPassword"] = password };
        await DemoSeed.Run(db, new PasswordHasher<User>(), config);
    }

    public async Task InitializeAsync()
    {
        await using var db = Db();
        await db.Database.MigrateAsync();
        created = true;
        await Seed(db);
    }

    public async Task DisposeAsync()
    {
        await app.DisposeAsync();
        if (!created) return;
        await using var db = Db();
        await db.Database.EnsureDeletedAsync();
    }

    private HttpClient Browser() => app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

    private static async Task Token(HttpClient http, string area)
    {
        var response = await http.GetFromJsonAsync<JsonElement>(area + "/session/antiforgery");
        http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        http.DefaultRequestHeaders.Add("X-CSRF-Token", response.GetProperty("data").GetProperty("token").GetString());
    }

    private async Task<HttpClient> Login(string login, string area = Manager)
    {
        var http = Browser();
        await Token(http, area);
        (await http.PostAsJsonAsync(area + "/session", new { login, password })).EnsureSuccessStatusCode();
        await Token(http, area);
        return http;
    }

    [Fact]
    public async Task MigrationAndSeedAreRepeatable()
    {
        await using var db = Db();
        await db.Database.MigrateAsync();
        await Seed(db);
        Assert.Equal(15, await db.Users.CountAsync());
        Assert.Equal(12, await db.Customers.CountAsync());
        Assert.Equal(75, await db.Activities.CountAsync());
        Assert.Equal(15, await db.ReviewCases.CountAsync());
        Assert.Equal(25, await db.Notifications.CountAsync());
        Assert.Equal(7, (await db.DashboardSummary.SingleAsync()).PendingReviewCount);
    }

    [Fact]
    public async Task HealthAndOpenApiAreReachable()
    {
        using var http = Browser();
        Assert.Equal("Healthy", await http.GetStringAsync("/health/live"));
        Assert.Equal("Healthy", await http.GetStringAsync("/health/ready"));
        Assert.Contains("Swagger UI", await http.GetStringAsync("/swagger/index.html"));
        var spec = await http.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        Assert.True(spec.GetProperty("paths").GetProperty(Manager + "/reviews/{id}/decision").TryGetProperty("post", out _));
    }

    [Fact]
    public async Task CookieScopeAndMemberOwnership()
    {
        using var http = await Login("member1", Client);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(Manager + "/customers")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Client + "/activities/A-1003")).StatusCode);
        var wallet = (await http.GetFromJsonAsync<JsonElement>(Client + "/wallet/overview")).GetProperty("data");
        Assert.Equal("1950.50", wallet.GetProperty("totalBalance").GetString());
        Assert.Equal("USD", wallet.GetProperty("currencyCode").GetString());
        using var op = await Login("operator");
        var path = "/activities/A-1002";
        var own = (await http.GetFromJsonAsync<JsonElement>(Client + path)).GetProperty("data");
        var staff = (await op.GetFromJsonAsync<JsonElement>(Manager + path)).GetProperty("data");
        Assert.Equal(own.GetProperty("amount").GetString(), staff.GetProperty("amount").GetString());
        Assert.False(own.TryGetProperty("customerId", out _));
        Assert.Equal("C-1001", staff.GetProperty("customerId").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync(Client + "/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(Client + path)).StatusCode);
    }

    [Fact]
    public async Task TiedTimesUseStableIdOrderAndEmptyFiltersReturnZero()
    {
        await using var db = Db();
        await db.Activities.ExecuteUpdateAsync(s => s.SetProperty(a => a.OccurredAt, DateTimeOffset.UnixEpoch));
        using var http = await Login("member1", Client);
        for (var page = 1; page <= 2; page++)
        {
            var list = await http.GetFromJsonAsync<JsonElement>(Client + "/activities?pageSize=1&page=" + page);
            Assert.Equal("A-100" + page, list.GetProperty("data")[0].GetProperty("id").GetString());
        }
        var empty = await http.GetFromJsonAsync<JsonElement>(Client + "/activities?kind=transfer");
        Assert.Equal(0, empty.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(Client + "/activities?page=0")).StatusCode);
    }

    [Fact]
    public async Task ReviewerAndCsrfAreRequired()
    {
        using var anonymous = Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Manager + "/reviews")).StatusCode);
        using var op = await Login("operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync(Manager + "/reviews")).StatusCode);
        var body = new { decision = "approve" };
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync(Decision, body)).StatusCode);
        using var reviewer = await Login("reviewer1");
        reviewer.DefaultRequestHeaders.Remove("X-CSRF-Token");
        Assert.Equal(HttpStatusCode.BadRequest, (await reviewer.PostAsJsonAsync(Decision, body)).StatusCode);
        await using var db = Db();
        Assert.Empty(await db.OutboxEvents.ToListAsync());
        Assert.Equal(7, await db.ReviewCases.CountAsync(c => c.Status == "pending"));
    }

    [Fact]
    public async Task OnlyOneReviewerCommits()
    {
        using var a = await Login("reviewer1");
        using var b = await Login("reviewer2");
        var results = await Task.WhenAll(a.PostAsJsonAsync(Decision, new { decision = "approve" }),
            b.PostAsJsonAsync(Decision, new { decision = "reject" }));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        await using var db = Db();
        var row = await db.ReviewCases.SingleAsync(r => r.Id == "R-1001");
        Assert.Equal(results[0].IsSuccessStatusCode ? "U-2002" : "U-2003", row.ReviewerId);
        Assert.Equal(results[0].IsSuccessStatusCode ? "approved" : "rejected", row.Status);
        Assert.NotNull(row.ReviewedAt);
        Assert.Equal(row.Id, (await db.OutboxEvents.SingleAsync()).ReviewCaseId);
        Assert.Single(await db.Notifications.Where(n => n.Title == "Review decision").ToListAsync());
        using var owner = await Login("member2", Client);
        using var other = await Login("member1", Client);
        Assert.Contains("R-1001", await owner.GetStringAsync(Client + "/notifications?kind=account"));
        Assert.DoesNotContain("R-1001", await other.GetStringAsync(Client + "/notifications?kind=account"));
        using var fresh = await Login("reviewer1");
        var reviews = await fresh.GetFromJsonAsync<JsonElement>(Manager + "/reviews");
        Assert.Equal(row.Status, reviews.GetProperty("data").EnumerateArray()
            .Single(r => r.GetProperty("id").GetString() == row.Id).GetProperty("status").GetString());
    }

    [Fact]
    public async Task FailedOutboxInsertRollsBackDecision()
    {
        using var http = await Login("reviewer1");
        await using var db = Db();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE OutboxEvents ADD CONSTRAINT RejectEvent CHECK (1=0)");
        var body = new { decision = "request_info" };
        Assert.Equal(HttpStatusCode.InternalServerError, (await http.PostAsJsonAsync(Decision, body)).StatusCode);
        Assert.Equal("pending", (await db.ReviewCases.SingleAsync(r => r.Id == "R-1001")).Status);
        Assert.Empty(await db.OutboxEvents.ToListAsync());
        Assert.False(await db.Notifications.AnyAsync(n => n.Title == "Review decision"));
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE OutboxEvents DROP CONSTRAINT RejectEvent");
        (await http.PostAsJsonAsync(Decision, body)).EnsureSuccessStatusCode();
        Assert.Equal("needs_info", (await db.ReviewCases.AsNoTracking().SingleAsync(r => r.Id == "R-1001")).Status);
    }

    private async Task<Guid?> Consume()
    {
        await using var db = Db();
        return await DashboardProcessor.ProcessNextAsync(db, default);
    }

    [Fact]
    public async Task WorkerRollbackRecoveryAndReplayCountOnce()
    {
        using var http = await Login("reviewer2");
        await using var db = Db();
        var before = await db.DashboardSummary.AsNoTracking().SingleAsync();
        (await http.PostAsJsonAsync(Decision, new { decision = "approve" })).EnsureSuccessStatusCode();
        var id = (await db.OutboxEvents.AsNoTracking().SingleAsync()).Id;
        Assert.Equal(6, await db.ReviewCases.CountAsync(r => r.Status == "pending"));
        Assert.Equal(before, await db.DashboardSummary.AsNoTracking().SingleAsync());
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE ProcessedEvents ADD CONSTRAINT RejectReceipt CHECK (1=0)");
        await Assert.ThrowsAsync<DbUpdateException>(() => Consume());
        Assert.Equal(before, await db.DashboardSummary.AsNoTracking().SingleAsync());
        Assert.Null((await db.OutboxEvents.AsNoTracking().SingleAsync()).ProcessedAt);
        Assert.Empty(await db.ProcessedEvents.ToListAsync());
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE ProcessedEvents DROP CONSTRAINT RejectReceipt");
        await db.OutboxEvents.ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, (DateTimeOffset?)null));
        Assert.Equal(id, await Consume());
        var after = await db.DashboardSummary.AsNoTracking().SingleAsync();
        Assert.Equal(6, after.PendingReviewCount);
        Assert.True(after.UpdatedAt > before.UpdatedAt);
        await db.OutboxEvents.ExecuteUpdateAsync(s => s.SetProperty(e => e.ProcessedAt, (DateTimeOffset?)null));
        Assert.Equal(id, await Consume());
        Assert.Null(await Consume());
        Assert.Equal(after, await db.DashboardSummary.AsNoTracking().SingleAsync());
        Assert.Equal(id, (await db.ProcessedEvents.SingleAsync()).Id);
        Assert.NotNull((await db.OutboxEvents.SingleAsync()).ProcessedAt);
    }

    [Fact]
    public async Task UpgradePreservesUnconsumedEvents()
    {
        using var http = await Login("reviewer1");
        (await http.PostAsJsonAsync(Decision, new { decision = "approve" })).EnsureSuccessStatusCode();
        await using var db = Db();
        var id = await db.OutboxEvents.Select(e => e.Id).SingleAsync();
        await db.GetService<IMigrator>().MigrateAsync("20261204000100_InitialOperations");
        await db.Database.MigrateAsync();
        await Seed(db);
        var original = await db.OutboxEvents.SingleAsync();
        Assert.Equal(0, original.FailureCount);
        Assert.Null(original.DeadLetteredAt);
        Assert.Equal(id, await Consume());
        Assert.Equal(6, (await db.DashboardSummary.SingleAsync()).PendingReviewCount);
    }

    [Fact]
    public async Task PoisonEventIsIsolatedAndCanOnlyBeRequeuedOnce()
    {
        using var http = await Login("reviewer1");
        await using var db = Db();
        var body = new { decision = "approve" };
        (await http.PostAsJsonAsync(Decision, body)).EnsureSuccessStatusCode();
        var id = (await db.OutboxEvents.AsNoTracking().SingleAsync()).Id;
        var bad = db.OutboxEvents.Where(e => e.Id == id);
        await bad.ExecuteUpdateAsync(s => s.SetProperty(e => e.Kind, "FutureVersion"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Consume());
        var failed = await bad.AsNoTracking().SingleAsync();
        Assert.Equal(1, failed.FailureCount);
        Assert.NotNull(failed.NextAttemptAt);
        await bad.ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Null(await Consume());
        for (var i = 1; i < DashboardProcessor.MaxFailures; i++)
        {
            await bad.ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, (DateTimeOffset?)null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Consume());
        }
        var dead = await bad.AsNoTracking().SingleAsync();
        Assert.NotNull(dead.DeadLetteredAt);
        Assert.Equal(DashboardProcessor.MaxFailures, dead.FailureCount);
        Assert.Null(dead.NextAttemptAt);
        Assert.Null(dead.ProcessedAt);
        Assert.Equal(nameof(InvalidOperationException), dead.LastErrorType);
        (await http.PostAsJsonAsync(Decision.Replace("1001", "1002"), body)).EnsureSuccessStatusCode();
        Assert.NotNull(await Consume());
        Assert.Equal(6, (await db.DashboardSummary.AsNoTracking().SingleAsync()).PendingReviewCount);
        await bad.ExecuteUpdateAsync(s => s.SetProperty(e => e.Kind, ReviewDecided.Kind));
        Assert.Equal(1, await DashboardProcessor.ReplayAsync(db, id, default));
        Assert.Equal(0, await DashboardProcessor.ReplayAsync(db, id, default));
        Assert.Equal(id, await Consume());
        Assert.Equal(0, await DashboardProcessor.ReplayAsync(db, id, default));
        Assert.Equal(5, (await db.DashboardSummary.AsNoTracking().SingleAsync()).PendingReviewCount);
        Assert.Equal(2, await db.ProcessedEvents.CountAsync());
        Assert.Equal(2, await db.Notifications.CountAsync(n => n.Title == "Review decision"));
    }
}
