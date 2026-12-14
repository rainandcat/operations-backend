using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Operations.Data;

internal static class Reads
{
    public static IResult Ok<T>(T data, DateTimeOffset? updatedAt = null) =>
        Results.Ok(new { data, updatedAt = updatedAt ?? DateTimeOffset.UtcNow });
    private static IResult Missing() => Results.Json(new { code = "NOT_FOUND" }, statusCode: 404);
    private static IResult Invalid() => Results.Json(new { code = "VALIDATION_ERROR" }, statusCode: 400);

    private static string Actor(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier)!;
    private static IQueryable<Customer> Own(OperationsDb db, ClaimsPrincipal user)
    {
        var actor = Actor(user);
        return db.Customers.Where(c => c.UserId == actor);
    }

    private static string Money(decimal amount) => amount.ToString("0.00##", CultureInfo.InvariantCulture);
    public static object Review(ReviewCase r) => new { r.Id, r.CustomerId, r.Status, r.Summary, r.SubmittedAt, r.ReviewedAt };
    private static object CustomerView(Customer c) => new { c.Id, c.DisplayName, c.Status, c.JoinedAt, c.LastActiveAt };
    private static object ActivityView(Activity a, bool manager) => manager
        ? new { a.Id, a.CustomerId, a.Kind, a.Status, amount = Money(a.Amount), a.CurrencyCode, a.OccurredAt }
        : new { a.Id, a.Kind, a.Status, amount = Money(a.Amount), a.CurrencyCode, a.OccurredAt };

    public static async Task<IResult> Session(ClaimsPrincipal user, string scheme, OperationsDb db, CancellationToken ct)
    {
        if (scheme == "manager")
        {
            string[] permissions = user.IsInRole("reviewer")
                ? ["view_customers", "view_activities", "review_cases"] : ["view_customers", "view_activities"];
            return Ok(new { actorId = Actor(user), displayName = user.Identity!.Name, permissions });
        }

        var customer = await Own(db, user).Select(c => new { accountId = c.Id, c.DisplayName }).SingleOrDefaultAsync(ct);
        return customer is null ? Missing() : Ok(customer);
    }

    public static void Map(RouteGroupBuilder client, RouteGroupBuilder manager)
    {
        client.MapGet("/wallet/overview", async (ClaimsPrincipal user, OperationsDb db, CancellationToken ct) =>
        {
            var row = await (from customer in Own(db, user)
                             join wallet in db.WalletBalances on customer.Id equals wallet.CustomerId
                             orderby wallet.CurrencyCode
                             select new { customer.Id, customer.DisplayName, Wallet = wallet }).FirstOrDefaultAsync(ct);
            return row is null ? Missing() : Ok(new { accountId = row.Id, row.DisplayName,
                totalBalance = Money(row.Wallet.TotalBalance), row.Wallet.CurrencyCode, row.Wallet.UpdatedAt }, row.Wallet.UpdatedAt);
        });

        client.MapGet("/activities", (HttpRequest request, ClaimsPrincipal user, OperationsDb db, CancellationToken ct) =>
            Activities(request, db.Activities.Where(a => Own(db, user).Any(c => c.Id == a.CustomerId)), false, ct));
        manager.MapGet("/activities", (HttpRequest request, OperationsDb db, CancellationToken ct) =>
            Activities(request, db.Activities, true, ct));
        client.MapGet("/activities/{id}", (string id, ClaimsPrincipal user, OperationsDb db, CancellationToken ct) =>
            ActivityDetail(id, db.Activities.Where(a => Own(db, user).Any(c => c.Id == a.CustomerId)), false, ct));
        manager.MapGet("/activities/{id}", (string id, OperationsDb db, CancellationToken ct) =>
            ActivityDetail(id, db.Activities, true, ct));

        client.MapGet("/notifications", async (HttpRequest request, ClaimsPrincipal user, OperationsDb db, CancellationToken ct) =>
        {
            if (!TryPage(request, out var page, out var size) ||
                !Allowed(request, "kind", ["activity", "account", "system"], out var kind))
                return Invalid();

            var query = db.Notifications.Where(n => Own(db, user).Any(c => c.Id == n.CustomerId));
            if (kind is not null) query = query.Where(n => n.Kind == kind);
            return await Page(query.OrderByDescending(n => n.CreatedAt).ThenBy(n => n.Id), page, size,
                n => new { n.Id, n.Kind, n.Title, n.Body, n.CreatedAt, n.ReadAt }, ct);
        });

        manager.MapGet("/customers", Customers);
        manager.MapGet("/customers/{id}", async (string id, OperationsDb db, CancellationToken ct) =>
        {
            var customer = await db.Customers.SingleOrDefaultAsync(c => c.Id == id, ct);
            return customer is null ? Missing() : Ok(CustomerView(customer));
        });
        manager.MapGet("/reviews", async (OperationsDb db, CancellationToken ct) =>
            Ok((await db.ReviewCases.OrderByDescending(r => r.SubmittedAt).ThenBy(r => r.Id).ToArrayAsync(ct))
                .Select(Review).ToArray())).RequireAuthorization("review_cases");
        manager.MapGet("/dashboard", async (OperationsDb db, CancellationToken ct) =>
        {
            var summary = await db.DashboardSummary.SingleAsync(s => s.Id == 1, ct);
            var recent = await db.Activities.OrderByDescending(a => a.OccurredAt).ThenBy(a => a.Id).Take(5).ToArrayAsync(ct);
            return Ok(new
            {
                summary = new { customerCount = await db.Customers.CountAsync(ct),
                    activityCount = await db.Activities.CountAsync(ct), summary.PendingReviewCount, summary.UpdatedAt },
                recentActivity = recent.Select(a => ActivityView(a, true))
            }, summary.UpdatedAt);
        });
    }

    private static async Task<IResult> Customers(HttpRequest request, OperationsDb db, CancellationToken ct)
    {
        if (!TryPage(request, out var page, out var size) ||
            !Allowed(request, "status", ["active", "restricted", "pending_review"], out var status) ||
            !Allowed(request, "sort", ["joined_oldest", "name_asc"], out var sort))
            return Invalid();

        var search = request.Query["search"].ToString().Trim();
        if (search.Length > 256) return Invalid();
        IQueryable<Customer> query = db.Customers;
        if (status is not null) query = query.Where(c => c.Status == status);
        if (search.Length > 0) query = query.Where(c => c.Id.Contains(search) || c.DisplayName.Contains(search));
        var sorted = sort == "name_asc" ? query.OrderBy(c => c.DisplayName) : query.OrderBy(c => c.JoinedAt);
        return await Page(sorted.ThenBy(c => c.Id), page, size, CustomerView, ct);
    }

    private static async Task<IResult> Activities(HttpRequest request, IQueryable<Activity> query,
        bool manager, CancellationToken ct)
    {
        if (!TryPage(request, out var page, out var size) ||
            !Allowed(request, "kind", ["credit", "debit", "transfer"], out var kind) ||
            !Allowed(request, "status", ["pending", "completed", "declined"], out var status) ||
            !Allowed(request, "sort", ["newest", "oldest"], out var sort) || (!manager && status is not null))
            return Invalid();

        if (kind is not null) query = query.Where(a => a.Kind == kind);
        if (status is not null) query = query.Where(a => a.Status == status);
        var ordered = sort == "oldest" ? query.OrderBy(a => a.OccurredAt) : query.OrderByDescending(a => a.OccurredAt);
        return await Page(ordered.ThenBy(a => a.Id), page, size, a => ActivityView(a, manager), ct);
    }

    private static async Task<IResult> ActivityDetail(string id, IQueryable<Activity> query, bool manager, CancellationToken ct)
    {
        var row = await query.SingleOrDefaultAsync(a => a.Id == id, ct);
        return row is null ? Missing() : Ok(ActivityView(row, manager));
    }

    private static bool Allowed(HttpRequest request, string key, string[] values, out string? value)
    {
        var raw = request.Query[key];
        value = raw.FirstOrDefault();
        return value is null || (raw.Count == 1 && values.Contains(value));
    }

    private static bool TryPage(HttpRequest request, out int page, out int size)
    {
        size = 10;
        return Positive(request, "page", 1, 1_000_000, out page) && Positive(request, "pageSize", 10, 100, out size);
    }

    private static bool Positive(HttpRequest request, string key, int fallback, int maximum, out int value)
    {
        value = fallback;
        var raw = request.Query[key];
        return raw.Count == 0 || (raw.Count == 1 &&
            int.TryParse(raw[0], NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value > 0 && value <= maximum);
    }

    private static async Task<IResult> Page<T>(IQueryable<T> query, int page, int pageSize, Func<T, object> view,
        CancellationToken ct)
    {
        var total = await query.CountAsync(ct);
        var rows = await query.Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        return Results.Ok(new { data = rows.Select(view), updatedAt = DateTimeOffset.UtcNow, page, pageSize, total });
    }
}
