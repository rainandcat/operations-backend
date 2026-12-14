using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Operations.Data;

[DbContext(typeof(OperationsDb))]
[Migration("20261204000100_InitialOperations")]
public sealed class InitialOperations : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.Sql("""
            CREATE TABLE [DashboardSummary] (
                [Id] int NOT NULL,
                [PendingReviewCount] int NOT NULL,
                [UpdatedAt] datetimeoffset NOT NULL,
                CONSTRAINT [PK_DashboardSummary] PRIMARY KEY ([Id])
            );
            """);

        migration.Sql("""
            CREATE TABLE [ProcessedEvents] (
                [Id] uniqueidentifier NOT NULL,
                [ProcessedAt] datetimeoffset NOT NULL,
                CONSTRAINT [PK_ProcessedEvents] PRIMARY KEY ([Id])
            );
            """);

        migration.Sql("""
            CREATE TABLE [Users] (
                [Id] nvarchar(450) NOT NULL,
                [Login] nvarchar(256) NOT NULL,
                [DisplayName] nvarchar(max) NOT NULL,
                [Role] nvarchar(max) NOT NULL,
                [PasswordHash] nvarchar(max) NOT NULL,
                CONSTRAINT [PK_Users] PRIMARY KEY ([Id])
            );
            """);

        migration.Sql("""
            CREATE TABLE [Customers] (
                [Id] nvarchar(450) NOT NULL,
                [UserId] nvarchar(450) NOT NULL,
                [DisplayName] nvarchar(max) NOT NULL,
                [Status] nvarchar(max) NOT NULL,
                [JoinedAt] datetimeoffset NOT NULL,
                [LastActiveAt] datetimeoffset NULL,
                CONSTRAINT [PK_Customers] PRIMARY KEY ([Id]),
                CONSTRAINT [FK_Customers_Users_UserId] FOREIGN KEY ([UserId]) REFERENCES [Users] ([Id]) ON DELETE CASCADE
            );
            """);

        migration.Sql("""
            CREATE TABLE [Activities] (
                [Id] nvarchar(450) NOT NULL,
                [CustomerId] nvarchar(450) NOT NULL,
                [Kind] nvarchar(max) NOT NULL,
                [Status] nvarchar(max) NOT NULL,
                [Amount] decimal(19,4) NOT NULL,
                [CurrencyCode] nvarchar(max) NOT NULL,
                [OccurredAt] datetimeoffset NOT NULL,
                CONSTRAINT [PK_Activities] PRIMARY KEY ([Id]),
                CONSTRAINT [FK_Activities_Customers_CustomerId] FOREIGN KEY ([CustomerId]) REFERENCES [Customers] ([Id]) ON DELETE CASCADE
            );
            """);

        migration.Sql("""
            CREATE TABLE [Notifications] (
                [Id] nvarchar(450) NOT NULL,
                [CustomerId] nvarchar(450) NOT NULL,
                [Kind] nvarchar(max) NOT NULL,
                [Title] nvarchar(max) NOT NULL,
                [Body] nvarchar(max) NOT NULL,
                [CreatedAt] datetimeoffset NOT NULL,
                [ReadAt] datetimeoffset NULL,
                CONSTRAINT [PK_Notifications] PRIMARY KEY ([Id]),
                CONSTRAINT [FK_Notifications_Customers_CustomerId] FOREIGN KEY ([CustomerId]) REFERENCES [Customers] ([Id]) ON DELETE CASCADE
            );
            """);

        migration.Sql("""
            CREATE TABLE [ReviewCases] (
                [Id] nvarchar(450) NOT NULL,
                [CustomerId] nvarchar(450) NOT NULL,
                [Status] nvarchar(max) NOT NULL,
                [Summary] nvarchar(max) NOT NULL,
                [SubmittedAt] datetimeoffset NOT NULL,
                [ReviewedAt] datetimeoffset NULL,
                [ReviewerId] nvarchar(450) NULL,
                CONSTRAINT [PK_ReviewCases] PRIMARY KEY ([Id]),
                CONSTRAINT [FK_ReviewCases_Customers_CustomerId] FOREIGN KEY ([CustomerId]) REFERENCES [Customers] ([Id]) ON DELETE CASCADE,
                CONSTRAINT [FK_ReviewCases_Users_ReviewerId] FOREIGN KEY ([ReviewerId]) REFERENCES [Users] ([Id])
            );
            """);

        migration.Sql("""
            CREATE TABLE [WalletBalances] (
                [CustomerId] nvarchar(450) NOT NULL,
                [CurrencyCode] nvarchar(8) NOT NULL,
                [TotalBalance] decimal(19,4) NOT NULL,
                [UpdatedAt] datetimeoffset NOT NULL,
                CONSTRAINT [PK_WalletBalances] PRIMARY KEY ([CustomerId], [CurrencyCode]),
                CONSTRAINT [FK_WalletBalances_Customers_CustomerId] FOREIGN KEY ([CustomerId]) REFERENCES [Customers] ([Id]) ON DELETE CASCADE
            );
            """);

        migration.Sql("""
            CREATE TABLE [OutboxEvents] (
                [Id] uniqueidentifier NOT NULL,
                [ReviewCaseId] nvarchar(450) NOT NULL,
                [Kind] nvarchar(max) NOT NULL,
                [CreatedAt] datetimeoffset NOT NULL,
                [ProcessedAt] datetimeoffset NULL,
                CONSTRAINT [PK_OutboxEvents] PRIMARY KEY ([Id]),
                CONSTRAINT [FK_OutboxEvents_ReviewCases_ReviewCaseId] FOREIGN KEY ([ReviewCaseId]) REFERENCES [ReviewCases] ([Id]) ON DELETE CASCADE
            );
            """);

        migration.Sql("""
            CREATE INDEX [IX_Activities_CustomerId_OccurredAt] ON [Activities] ([CustomerId], [OccurredAt]);
            """);

        migration.Sql("""
            CREATE UNIQUE INDEX [IX_Customers_UserId] ON [Customers] ([UserId]);
            """);

        migration.Sql("""
            CREATE INDEX [IX_Notifications_CustomerId_CreatedAt] ON [Notifications] ([CustomerId], [CreatedAt]);
            """);

        migration.Sql("""
            CREATE INDEX [IX_OutboxEvents_ProcessedAt_CreatedAt] ON [OutboxEvents] ([ProcessedAt], [CreatedAt]);
            """);

        migration.Sql("""
            CREATE UNIQUE INDEX [IX_OutboxEvents_ReviewCaseId] ON [OutboxEvents] ([ReviewCaseId]);
            """);

        migration.Sql("""
            CREATE INDEX [IX_ReviewCases_CustomerId] ON [ReviewCases] ([CustomerId]);
            """);

        migration.Sql("""
            CREATE INDEX [IX_ReviewCases_ReviewerId] ON [ReviewCases] ([ReviewerId]);
            """);

        migration.Sql("""
            CREATE UNIQUE INDEX [IX_Users_Login] ON [Users] ([Login]);
            """);
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.DropTable("Activities");
        migration.DropTable("Notifications");
        migration.DropTable("WalletBalances");
        migration.DropTable("OutboxEvents");
        migration.DropTable("ProcessedEvents");
        migration.DropTable("DashboardSummary");
        migration.DropTable("ReviewCases");
        migration.DropTable("Customers");
        migration.DropTable("Users");
    }
}
