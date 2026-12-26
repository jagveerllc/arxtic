using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.LiveSections
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "live_sections",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    instruction = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    mode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    changes = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    rhythm_kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    rhythm_time = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    rhythm_weekday = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    rhythm_time_zone = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    add_position = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ai_model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    paused = table.Column<bool>(type: "boolean", nullable: false),
                    paused_for_limit = table.Column<bool>(type: "boolean", nullable: false),
                    detached_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    stale_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    pending_suggestions = table.Column<int>(type: "integer", nullable: false),
                    run_started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    last_inputs_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    last_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    last_run_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_changed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    kept_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    inputs_changed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    inputs_changed_by = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    inputs_changed_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    due_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    upstream_depth = table.Column<int>(type: "integer", nullable: false),
                    placed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_live_sections", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "project_channels",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    format = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    url_ciphertext = table.Column<string>(type: "text", nullable: false),
                    url_hint = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    secret_ciphertext = table.Column<string>(type: "text", nullable: false),
                    event_mask = table.Column<int>(type: "integer", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_delivered_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_failed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_channels", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "workspace_templates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    brief = table.Column<string>(type: "text", nullable: true),
                    content = table.Column<string>(type: "jsonb", nullable: false),
                    sections = table.Column<string>(type: "jsonb", nullable: false),
                    source_document_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspace_templates", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "live_section_inputs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    section_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: true),
                    upstream_section_id = table.Column<Guid>(type: "uuid", nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    last_snapshot_id = table.Column<Guid>(type: "uuid", nullable: true),
                    last_seen_snapshot_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_live_section_inputs", x => x.id);
                    table.CheckConstraint("ck_live_section_inputs_target", "(source_id IS NOT NULL) <> (upstream_section_id IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_live_section_inputs_live_sections_section_id",
                        column: x => x.section_id,
                        principalTable: "live_sections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_live_section_inputs_live_sections_upstream_section_id",
                        column: x => x.upstream_section_id,
                        principalTable: "live_sections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "live_section_items",
                columns: table => new
                {
                    section_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_key = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    suggestion_id = table.Column<Guid>(type: "uuid", nullable: true),
                    first_seen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    added_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_live_section_items", x => new { x.section_id, x.item_key });
                    table.ForeignKey(
                        name: "FK_live_section_items_live_sections_section_id",
                        column: x => x.section_id,
                        principalTable: "live_sections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "notifications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    section_id = table.Column<Guid>(type: "uuid", nullable: true),
                    thread_id = table.Column<Guid>(type: "uuid", nullable: true),
                    comment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    suggestion_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    body = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    read_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_notifications", x => x.id);
                    table.ForeignKey(
                        name: "FK_notifications_live_sections_section_id",
                        column: x => x.section_id,
                        principalTable: "live_sections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "suggestions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    section_id = table.Column<Guid>(type: "uuid", nullable: true),
                    run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    author_kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    author_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    author_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    summary = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    blocks = table.Column<string>(type: "jsonb", nullable: false),
                    accepted_blocks = table.Column<string>(type: "jsonb", nullable: false),
                    rejected_blocks = table.Column<string>(type: "jsonb", nullable: false),
                    direct = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    resolved_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    resolved_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_suggestions", x => x.id);
                    table.ForeignKey(
                        name: "FK_suggestions_live_sections_section_id",
                        column: x => x.section_id,
                        principalTable: "live_sections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "channel_deliveries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    channel_id = table.Column<Guid>(type: "uuid", nullable: false),
                    @event = table.Column<string>(name: "event", type: "character varying(20)", maxLength: 20, nullable: false),
                    payload = table.Column<string>(type: "character varying(16000)", maxLength: 16000, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    send_after = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    sent_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_channel_deliveries", x => x.id);
                    table.ForeignKey(
                        name: "FK_channel_deliveries_project_channels_channel_id",
                        column: x => x.channel_id,
                        principalTable: "project_channels",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "suggestion_edits",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    suggestion_id = table.Column<Guid>(type: "uuid", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    block = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    op = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    markdown = table.Column<string>(type: "text", nullable: true),
                    verdict = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    reasons = table.Column<string>(type: "jsonb", nullable: false),
                    citations = table.Column<string>(type: "jsonb", nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    conflict_reason = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    blocks = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_suggestion_edits", x => x.id);
                    table.ForeignKey(
                        name: "FK_suggestion_edits_suggestions_suggestion_id",
                        column: x => x.suggestion_id,
                        principalTable: "suggestions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_channel_deliveries_channel_id_created_at",
                table: "channel_deliveries",
                columns: new[] { "channel_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_channel_deliveries_send_after_created_at",
                table: "channel_deliveries",
                columns: new[] { "send_after", "created_at" },
                filter: "sent_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_live_section_inputs_section_id",
                table: "live_section_inputs",
                column: "section_id");

            migrationBuilder.CreateIndex(
                name: "IX_live_section_inputs_source_id",
                table: "live_section_inputs",
                column: "source_id");

            migrationBuilder.CreateIndex(
                name: "IX_live_section_inputs_upstream_section_id",
                table: "live_section_inputs",
                column: "upstream_section_id");

            migrationBuilder.CreateIndex(
                name: "IX_live_sections_document_id",
                table: "live_sections",
                column: "document_id");

            migrationBuilder.CreateIndex(
                name: "IX_live_sections_due_at",
                table: "live_sections",
                column: "due_at",
                filter: "due_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_live_sections_workspace_id_status",
                table: "live_sections",
                columns: new[] { "workspace_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_notifications_document_id",
                table: "notifications",
                column: "document_id");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_section_id",
                table: "notifications",
                column: "section_id");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_thread_id",
                table: "notifications",
                column: "thread_id",
                filter: "thread_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_user_id_created_at",
                table: "notifications",
                columns: new[] { "user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_notifications_user_id_workspace_id_created_at",
                table: "notifications",
                columns: new[] { "user_id", "workspace_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_project_channels_project_id",
                table: "project_channels",
                column: "project_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_project_channels_workspace_id",
                table: "project_channels",
                column: "workspace_id");

            migrationBuilder.CreateIndex(
                name: "IX_suggestion_edits_suggestion_id",
                table: "suggestion_edits",
                column: "suggestion_id");

            migrationBuilder.CreateIndex(
                name: "IX_suggestions_document_id_status",
                table: "suggestions",
                columns: new[] { "document_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_suggestions_section_id_status",
                table: "suggestions",
                columns: new[] { "section_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_workspace_templates_workspace_id_created_at",
                table: "workspace_templates",
                columns: new[] { "workspace_id", "created_at" });

            // One unread notification per person, kind and subject. EF can't say it: the optional ids are compared through
            // COALESCE. NotificationRepository.UnreadSubjectIndex names it.
            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX ux_notifications_unread_subject ON notifications (
                    user_id, kind, document_id,
                    COALESCE(section_id, '00000000-0000-0000-0000-000000000000'::uuid),
                    COALESCE(thread_id, '00000000-0000-0000-0000-000000000000'::uuid),
                    COALESCE(suggestion_id, '00000000-0000-0000-0000-000000000000'::uuid))
                WHERE read_at IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "channel_deliveries");

            migrationBuilder.DropTable(
                name: "live_section_inputs");

            migrationBuilder.DropTable(
                name: "live_section_items");

            migrationBuilder.DropTable(
                name: "notifications");

            migrationBuilder.DropTable(
                name: "suggestion_edits");

            migrationBuilder.DropTable(
                name: "workspace_templates");

            migrationBuilder.DropTable(
                name: "project_channels");

            migrationBuilder.DropTable(
                name: "suggestions");

            migrationBuilder.DropTable(
                name: "live_sections");
        }
    }
}
