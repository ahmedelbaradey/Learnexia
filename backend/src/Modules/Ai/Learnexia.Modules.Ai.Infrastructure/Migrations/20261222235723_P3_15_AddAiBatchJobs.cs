using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Learnexia.Modules.Ai.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class P3_15_AddAiBatchJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiBatchJobs",
                schema: "ai",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    JobKind = table.Column<short>(type: "smallint", nullable: false),
                    Status = table.Column<short>(type: "smallint", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProviderBatchId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ModelId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    RequestCount = table.Column<int>(type: "integer", nullable: false),
                    SucceededCount = table.Column<int>(type: "integer", nullable: false),
                    ErroredCount = table.Column<int>(type: "integer", nullable: false),
                    ExpiredCount = table.Column<int>(type: "integer", nullable: false),
                    CanceledCount = table.Column<int>(type: "integer", nullable: false),
                    PersistedCount = table.Column<int>(type: "integer", nullable: false),
                    SkippedCount = table.Column<int>(type: "integer", nullable: false),
                    RejectedCount = table.Column<int>(type: "integer", nullable: false),
                    EstimatedCostUsd = table.Column<decimal>(type: "numeric(12,6)", nullable: true),
                    ActualCostUsd = table.Column<decimal>(type: "numeric(12,6)", nullable: true),
                    TriggerSource = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TriggeredByUserId = table.Column<int>(type: "integer", nullable: true),
                    ScopeJson = table.Column<string>(type: "jsonb", nullable: false),
                    SubmittedAtUtc = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    LastPolledAtUtc = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    EndedAtUtc = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    PollAttempts = table.Column<int>(type: "integer", nullable: false),
                    LastErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiBatchJobs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AiBatchJobItems",
                schema: "ai",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    CustomId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ItemKind = table.Column<short>(type: "smallint", nullable: false),
                    PayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                    Status = table.Column<short>(type: "smallint", nullable: false),
                    ResultRef = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProcessedAtUtc = table.Column<DateTime>(type: "timestamptz", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiBatchJobItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AiBatchJobItems_AiBatchJobs_JobId",
                        column: x => x.JobId,
                        principalSchema: "ai",
                        principalTable: "AiBatchJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AiBatchJobItems_IdempotencyKey",
                schema: "ai",
                table: "AiBatchJobItems",
                column: "IdempotencyKey");

            migrationBuilder.CreateIndex(
                name: "UX_AiBatchJobItems_IdempotencyKey_InFlight",
                schema: "ai",
                table: "AiBatchJobItems",
                column: "IdempotencyKey",
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "UX_AiBatchJobItems_JobId_CustomId",
                schema: "ai",
                table: "AiBatchJobItems",
                columns: new[] { "JobId", "CustomId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AiBatchJobs_Status_LastPolledAtUtc",
                schema: "ai",
                table: "AiBatchJobs",
                columns: new[] { "Status", "LastPolledAtUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_AiBatchJobs_ProviderBatchId",
                schema: "ai",
                table: "AiBatchJobs",
                column: "ProviderBatchId",
                unique: true,
                filter: "\"ProviderBatchId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AiBatchJobItems",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "AiBatchJobs",
                schema: "ai");
        }
    }
}
