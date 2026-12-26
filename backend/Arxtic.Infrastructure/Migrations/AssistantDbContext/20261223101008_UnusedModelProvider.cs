using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.Assistant
{
    /// <summary>
    /// Nothing uses <c>assistant_runs.model_provider</c> any more. It stays while the version before still writes it; a later
    /// release drops it.
    /// </summary>
    public partial class UnusedModelProvider : Migration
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
