using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.Documents
{
    /// <summary>Nothing has used <c>share_group_members.added_by_user_id</c> since 0.29.0.</summary>
    public partial class DropUnusedColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Safe since 0.29.0
            migrationBuilder.Sql("ALTER TABLE share_group_members DROP COLUMN added_by_user_id;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE share_group_members ADD COLUMN added_by_user_id uuid NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';");
        }
    }
}
