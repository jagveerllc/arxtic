using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.Sources
{
    /// <inheritdoc />
    public partial class SeveralGoogleAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutsideAccounts_OwnerId_Provider",
                table: "OutsideAccounts");

            migrationBuilder.CreateIndex(
                name: "IX_OutsideAccounts_OwnerId_Provider",
                table: "OutsideAccounts",
                columns: new[] { "OwnerId", "Provider" },
                unique: true,
                filter: "\"Provider\" <> 'google'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutsideAccounts_OwnerId_Provider",
                table: "OutsideAccounts");

            migrationBuilder.CreateIndex(
                name: "IX_OutsideAccounts_OwnerId_Provider",
                table: "OutsideAccounts",
                columns: new[] { "OwnerId", "Provider" },
                unique: true);
        }
    }
}
