using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.Pipeline
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "document_deletion_ledger",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    baseline_words = table.Column<int>(type: "integer", nullable: false),
                    deleted_words = table.Column<int>(type: "integer", nullable: false),
                    since = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_document_deletion_ledger", x => x.document_id);
                });

            migrationBuilder.CreateTable(
                name: "model_call_counts",
                columns: table => new
                {
                    workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    caller = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    calls = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_model_call_counts", x => new { x.workspace_id, x.caller, x.day });
                });

            migrationBuilder.CreateTable(
                name: "section_deletion_ledger",
                columns: table => new
                {
                    section_id = table.Column<Guid>(type: "uuid", nullable: false),
                    baseline_words = table.Column<int>(type: "integer", nullable: false),
                    deleted_words = table.Column<int>(type: "integer", nullable: false),
                    since = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_section_deletion_ledger", x => x.section_id);
                });

            migrationBuilder.CreateTable(
                name: "section_runs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    section_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: true),
                    trigger = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    inputs = table.Column<string>(type: "jsonb", nullable: true),
                    inputs_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    model_provider = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    model_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    prompt_tokens = table.Column<long>(type: "bigint", nullable: false),
                    output_tokens = table.Column<long>(type: "bigint", nullable: false),
                    suggestion_id = table.Column<Guid>(type: "uuid", nullable: true),
                    error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_section_runs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "UpdateJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    Trigger = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ScheduledFor = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    LockedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    MaxAttempts = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HeartbeatAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ErrorMessage = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Phase = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    Postponements = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UpdateJobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_section_runs_job_id",
                table: "section_runs",
                column: "job_id");

            migrationBuilder.CreateIndex(
                name: "IX_section_runs_section_id_started_at",
                table: "section_runs",
                columns: new[] { "section_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "IX_UpdateJobs_Kind_TargetId_Active",
                table: "UpdateJobs",
                columns: new[] { "Kind", "TargetId" },
                unique: true,
                filter: "\"Status\" IN ('Queued', 'Running')");

            migrationBuilder.CreateIndex(
                name: "IX_UpdateJobs_Kind_TargetId_CreatedAtUtc",
                table: "UpdateJobs",
                columns: new[] { "Kind", "TargetId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_UpdateJobs_Status",
                table: "UpdateJobs",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_UpdateJobs_TargetId",
                table: "UpdateJobs",
                column: "TargetId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "document_deletion_ledger");

            migrationBuilder.DropTable(
                name: "model_call_counts");

            migrationBuilder.DropTable(
                name: "section_deletion_ledger");

            migrationBuilder.DropTable(
                name: "section_runs");

            migrationBuilder.DropTable(
                name: "UpdateJobs");
        }
    }
}
