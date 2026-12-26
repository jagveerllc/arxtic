using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.Documents
{
    /// <summary>
    /// Nothing uses <c>share_group_members.added_by_user_id</c> any more. It gets a default, so that new rows can leave it
    /// out while the version before still reads it; a later release drops it.
    /// </summary>
    public partial class UnusedColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE share_group_members ALTER COLUMN added_by_user_id SET DEFAULT '00000000-0000-0000-0000-000000000000';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE share_group_members ALTER COLUMN added_by_user_id DROP DEFAULT;");
        }
    }
}
