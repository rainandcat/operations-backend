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
        var now = DateTimeOffset.UtcNow;
        if (!await db.Users.AnyAsync(u => u.Id == "U-1001"))
        {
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
        }

        // Extend older demo databases without resetting decisions or consuming pending events.
        if (!await db.Users.AnyAsync(u => u.Id == "U-1003"))
        {
            for (int i = 3; i <= 12; i++)
            {
                var id = $"C-{1000 + i}";
                var name = $"Demo Member {i:00}";
                AddUser($"U-{1000 + i}", $"MEMBER{i}", name, "member");
                db.Customers.Add(new Customer(id, $"U-{1000 + i}", name,
                    i % 3 == 0 ? "restricted" : "active", now.AddDays(-20 - i), now.AddHours(-i)));
                db.WalletBalances.Add(new WalletBalance(id, "USD", 100m * i, now));
            }

            for (int i = 0; i < 72; i++)
            {
                var member = i % 12;
                var round = i / 12;
                var kind = member == 0 || round % 3 != 2
                    ? (round % 2 == 0 ? "credit" : "debit") : "transfer";
                db.Activities.Add(new Activity($"A-{1004 + i}", $"C-{1001 + member}", kind,
                    round == 4 ? "declined" : "completed", 10m + i, "USD", now.AddHours(-80 - i)));
            }
            for (int i = 0; i < 24; i++)
            {
                db.Notifications.Add(new Notification($"N-{1002 + i}", $"C-{1001 + i % 2}",
                    i % 4 < 2 ? "system" : "account", $"Demo update {i + 1}",
                    "Your demo account summary is available.", now.AddHours(-i - 1), null));
            }
            for (int i = 0; i < 10; i++)
                db.ReviewCases.Add(MakeCase($"R-{1006 + i}", $"C-{1003 + i}", i < 5 ? "pending" : "approved"));

            await db.DashboardSummary.Where(s => s.Id == 1).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.PendingReviewCount, s => s.PendingReviewCount + 5)
                .SetProperty(s => s.UpdatedAt, now));
        }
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
