using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BuildSystem.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ObservationClosure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ObservationClosures",
                columns: table => new
                {
                    EnvironmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RestoreIntentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReservationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EvidenceReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ActorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ObservationClosures", x => x.EnvironmentId);
                    table.CheckConstraint("CK_ObservationClosures_ClosedAtUtc", "DATEPART(TZOFFSET,[ClosedAt]) = 0");
                    table.ForeignKey(
                        name: "FK_ObservationClosures_AspNetUsers_ActorId",
                        column: x => x.ActorId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ObservationClosures_EnvironmentReservations_ReservationId",
                        column: x => x.ReservationId,
                        principalTable: "EnvironmentReservations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ObservationClosures_RestoreIntents_RestoreIntentId",
                        column: x => x.RestoreIntentId,
                        principalTable: "RestoreIntents",
                        principalColumn: "RestoreIntentId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ObservationClosures_TargetObservationReceipts_EvidenceReceiptId",
                        column: x => x.EvidenceReceiptId,
                        principalTable: "TargetObservationReceipts",
                        principalColumn: "ReceiptId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ObservationClosures_TestEnvironments_EnvironmentId",
                        column: x => x.EnvironmentId,
                        principalTable: "TestEnvironments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.Sql("""
                EXEC(N'CREATE TRIGGER [dbo].[TR_ObservationClosures_Immutable]
                    ON [dbo].[ObservationClosures] AFTER UPDATE, DELETE AS
                    BEGIN
                        SET NOCOUNT ON;
                        THROW 51000, ''Observation closure receipts are immutable.'', 1;
                    END');
                """);

            migrationBuilder.CreateIndex(
                name: "IX_ObservationClosures_ActorId",
                table: "ObservationClosures",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_ObservationClosures_EvidenceReceiptId",
                table: "ObservationClosures",
                column: "EvidenceReceiptId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ObservationClosures_ReservationId",
                table: "ObservationClosures",
                column: "ReservationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ObservationClosures_RestoreIntentId",
                table: "ObservationClosures",
                column: "RestoreIntentId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM [dbo].[ObservationClosures]) THROW 51000, 'Cannot downgrade with recorded observation closures.', 1;");
            migrationBuilder.DropTable(
                name: "ObservationClosures");
        }
    }
}
