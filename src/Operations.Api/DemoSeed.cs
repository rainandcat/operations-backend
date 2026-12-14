using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Operations.Data;

internal static class DemoSeed
{
    public static async Task Run(OperationsDb db, IPasswordHasher<User> hasher, IConfiguration config)
    {
        var password = config["Operations:DemoPassword"];
        if (string.IsNullOrWhiteSpace(password) || password.Length < 12)
            throw new InvalidOperationException("Set Operations:DemoPassword to a local demo password of at least 12 characters.");

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        if (await db.Users.AnyAsync(u => u.Id == "U-1001"))
        {
            await transaction.CommitAsync();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        AddUser("U-1001", "MEMBER1", "Demo Member One", "member");
        AddUser("U-1002", "MEMBER2", "Demo Member Two", "member");
        AddUser("U-2001", "OPERATOR", "Demo Operator", "operator");
        AddUser("U-2002", "REVIEWER1", "Demo Reviewer One", "reviewer");
        AddUser("U-2003", "REVIEWER2", "Demo Reviewer Two", "reviewer");

        db.Customers.AddRange(
            new Customer("C-1001", "U-1001", "Demo Member One", "active", now.AddDays(-35), now),
            new Customer("C-1002", "U-1002", "Demo Member Two", "pending_review", now.AddDays(-22), now));
        db.WalletBalances.AddRange(new WalletBalance("C-1001", "USD", 1950.50m, now),
            new WalletBalance("C-1002", "USD", 780m, now));
        db.Activities.AddRange(
            new Activity("A-1001", "C-1001", "credit", "completed", 2000m, "USD", now.AddDays(-2)),
            new Activity("A-1002", "C-1001", "debit", "completed", 49.50m, "USD", now.AddDays(-1)),
            new Activity("A-1003", "C-1002", "transfer", "pending", 100m, "USD", now));
        db.Notifications.Add(new Notification("N-1001", "C-1001", "activity", "Deposit received",
            "Your demo deposit was credited.", now, null));

        var cases = new[]
        {
            MakeCase("R-1001", "C-1002", "pending"),
            MakeCase("R-1002", "C-1001", "pending"),
            MakeCase("R-1003", "C-1001", "approved"),
            MakeCase("R-1004", "C-1002", "needs_info"),
            MakeCase("R-1005", "C-1002", "rejected")
        };
        db.ReviewCases.AddRange(cases);
        db.DashboardSummary.Add(new DashboardSummary(1, cases.Count(c => c.Status == "pending"), now));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        void AddUser(string id, string login, string name, string role)
        {
            var user = new User(id, login, name, role, "");
            db.Users.Add(user with { PasswordHash = hasher.HashPassword(user, password) });
        }

        ReviewCase MakeCase(string id, string customer, string status) => new()
        {
            Id = id, CustomerId = customer, Status = status, Summary = "Fictional account review",
            SubmittedAt = now.AddDays(-3), ReviewedAt = status == "pending" ? null : now.AddDays(-1),
            ReviewerId = status == "pending" ? null : "U-2002"
        };
    }
}
