using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Operations.Data;

[DbContext(typeof(OperationsDb))]
[Migration("20261214000200_OutboxRetries")]
public sealed class OutboxRetries : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.AddColumn<int>("FailureCount", "OutboxEvents", nullable: false, defaultValue: 0);
        migration.AddColumn<DateTimeOffset>("NextAttemptAt", "OutboxEvents", nullable: true);
        migration.AddColumn<DateTimeOffset>("DeadLetteredAt", "OutboxEvents", nullable: true);
        migration.AddColumn<string>("LastErrorType", "OutboxEvents", nullable: true);
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.DropColumn("FailureCount", "OutboxEvents");
        migration.DropColumn("NextAttemptAt", "OutboxEvents");
        migration.DropColumn("DeadLetteredAt", "OutboxEvents");
        migration.DropColumn("LastErrorType", "OutboxEvents");
    }
}
