using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.LiveSections
{
    /// <summary>
    /// Nothing uses <c>live_sections.last_run_id</c> any more. It stays while the version before still reads it; a later
    /// release drops it.
    /// </summary>
    public partial class UnusedColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
