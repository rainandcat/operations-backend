using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Operations.Data;

public sealed class OperationsDb(DbContextOptions<OperationsDb> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<WalletBalance> WalletBalances => Set<WalletBalance>();
    public DbSet<Activity> Activities => Set<Activity>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<ReviewCase> ReviewCases => Set<ReviewCase>();
    public DbSet<DashboardSummary> DashboardSummary => Set<DashboardSummary>();
    public DbSet<OutboxEvent> OutboxEvents => Set<OutboxEvent>();
    public DbSet<ProcessedEvent> ProcessedEvents => Set<ProcessedEvent>();

    public static string ConnectionString(IConfiguration configuration) =>
        configuration.GetConnectionString("Operations")
        ?? throw new InvalidOperationException("Set ConnectionStrings:Operations to the Operations database.");

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<DashboardSummary>().Property(x => x.Id).ValueGeneratedNever();
        model.Entity<ProcessedEvent>().Property(x => x.Id).ValueGeneratedNever();
        model.Entity<OutboxEvent>().Property(x => x.Id).ValueGeneratedNever();
        model.Entity<User>().HasIndex(x => x.Login).IsUnique();
        model.Entity<User>().Property(x => x.Login).HasMaxLength(256);
        model.Entity<Customer>().HasIndex(x => x.UserId).IsUnique();
        model.Entity<Customer>().HasOne<User>().WithOne().HasForeignKey<Customer>(x => x.UserId);
        model.Entity<WalletBalance>().Property(x => x.CurrencyCode).HasMaxLength(8);
        model.Entity<WalletBalance>().HasKey(x => new { x.CustomerId, x.CurrencyCode });
        model.Entity<WalletBalance>().HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        model.Entity<WalletBalance>().Property(x => x.TotalBalance).HasPrecision(19, 4);
        model.Entity<Activity>().HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        model.Entity<Activity>().HasIndex(x => new { x.CustomerId, x.OccurredAt });
        model.Entity<Activity>().Property(x => x.Amount).HasPrecision(19, 4);
        model.Entity<Notification>().HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        model.Entity<Notification>().HasIndex(x => new { x.CustomerId, x.CreatedAt });
        model.Entity<ReviewCase>().HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        model.Entity<ReviewCase>().HasOne<User>().WithMany().HasForeignKey(x => x.ReviewerId)
            .OnDelete(DeleteBehavior.NoAction);
        model.Entity<OutboxEvent>().HasOne<ReviewCase>().WithMany().HasForeignKey(x => x.ReviewCaseId);
        model.Entity<OutboxEvent>().HasIndex(x => x.ReviewCaseId).IsUnique();
        model.Entity<OutboxEvent>().HasIndex(x => new { x.ProcessedAt, x.CreatedAt });
    }
}

public sealed record User(string Id, string Login, string DisplayName, string Role, string PasswordHash);
public sealed record Customer(string Id, string UserId, string DisplayName, string Status,
    DateTimeOffset JoinedAt, DateTimeOffset? LastActiveAt);
public sealed record WalletBalance(string CustomerId, string CurrencyCode, decimal TotalBalance, DateTimeOffset UpdatedAt);
public sealed record Activity(string Id, string CustomerId, string Kind, string Status,
    decimal Amount, string CurrencyCode, DateTimeOffset OccurredAt);
public sealed record Notification(string Id, string CustomerId, string Kind, string Title,
    string Body, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);
public sealed class ReviewCase
{
    public required string Id { get; init; }
    public required string CustomerId { get; init; }
    public required string Status { get; init; }
    public required string Summary { get; init; }
    public DateTimeOffset SubmittedAt { get; init; }
    public DateTimeOffset? ReviewedAt { get; init; }
    public string? ReviewerId { get; init; }
}
public sealed record DashboardSummary(int Id, int PendingReviewCount, DateTimeOffset UpdatedAt);
public sealed class OutboxEvent
{
    public Guid Id { get; init; }
    public required string ReviewCaseId { get; init; }
    public required string Kind { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public int FailureCount { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? DeadLetteredAt { get; set; }
    public string? LastErrorType { get; set; }
}
public sealed record ProcessedEvent(Guid Id, DateTimeOffset ProcessedAt);

public static class ReviewDecided
{
    public const string Kind = "ReviewDecided";
}
