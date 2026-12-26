using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.LiveSections
{
    /// <summary>Nothing has used <c>live_sections.last_run_id</c> since 0.29.0.</summary>
    public partial class DropUnusedColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Safe since 0.29.0
            migrationBuilder.Sql("ALTER TABLE live_sections DROP COLUMN last_run_id;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE live_sections ADD COLUMN last_run_id uuid;");
        }
    }
}
