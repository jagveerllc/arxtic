using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.LiveSections
{
    /// <inheritdoc />
    public partial class NotificationsPage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_notifications_user_id_workspace_id_created_at",
                table: "notifications");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_notifications_user_id_workspace_id_created_at",
                table: "notifications",
                columns: new[] { "user_id", "workspace_id", "created_at" });
        }
    }
}
