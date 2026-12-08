using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BuildSystem.Infrastructure.Migrations;

public partial class PreparedCreationPermitBudget : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(name: "PreparedReservedBytes", table: "TargetCreationPermits",
            type: "bigint", nullable: true);
        migrationBuilder.AddCheckConstraint(name: "CK_TargetCreationPermits_PreparedBudget",
            table: "TargetCreationPermits",
            sql: "[PreparedReservedBytes] IS NULL OR ([PreparedReservedBytes] BETWEEN 16777216 AND 2199024304127 AND [CredentialId] IS NOT NULL AND [EndpointMappingId] IS NOT NULL)");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Never reinterpret a prepared-mode permit as a legacy permit during rollback.
        migrationBuilder.Sql("EXEC(N'IF EXISTS (SELECT 1 FROM [TargetCreationPermits] WHERE [PreparedReservedBytes] IS NOT NULL) THROW 51000, ''Prepared creation permits prevent downgrade.'', 1;');");
        migrationBuilder.DropCheckConstraint(name: "CK_TargetCreationPermits_PreparedBudget", table: "TargetCreationPermits");
        migrationBuilder.DropColumn(name: "PreparedReservedBytes", table: "TargetCreationPermits");
    }
}
