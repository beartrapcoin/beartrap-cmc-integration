using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BearTrap.CmcIntegration.Data.Migrations;

[DbContext(typeof(CmcDbContext))]
[Migration("20261209000100_InitialCmcState")]
public sealed class InitialCmcState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE "CmcAutomaticScanBudgets" (
                "UtcDay" TEXT NOT NULL PRIMARY KEY, "CreditsUsed" INTEGER NOT NULL,
                "UsageUnknown" INTEGER NOT NULL, "LeaseId" TEXT NULL, "NextScanUnix" INTEGER NOT NULL,
                "PendingStartedUnix" INTEGER NULL, "PendingUtcDay" TEXT NULL,
                "LastError" TEXT NULL, "LastErrorUnix" INTEGER NULL
            );
            CREATE TABLE "CmcPublicScanBudget" (
                "Id" INTEGER NOT NULL PRIMARY KEY CHECK ("Id" = 1), "UtcDay" TEXT NOT NULL,
                "CreditsUsed" INTEGER NOT NULL, "UsageUnknown" INTEGER NOT NULL,
                "RecentScansJson" TEXT NOT NULL
            );
            CREATE TABLE "ScannerTelegramDeliveries" (
                "AlertSource" TEXT NOT NULL, "AlertIdentity" TEXT NOT NULL,
                "DestinationChatId" TEXT NOT NULL, "State" TEXT NOT NULL,
                "AttemptCount" INTEGER NOT NULL, "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL, "NextAttemptAtUtc" TEXT NULL,
                "ClaimId" TEXT NULL, "MessageId" INTEGER NULL, "LastError" TEXT NULL,
                PRIMARY KEY ("AlertSource", "AlertIdentity", "DestinationChatId")
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            DROP TABLE "ScannerTelegramDeliveries";
            DROP TABLE "CmcPublicScanBudget";
            DROP TABLE "CmcAutomaticScanBudgets";
            """);
}
