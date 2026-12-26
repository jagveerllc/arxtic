using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.Users
{
    /// <inheritdoc />
    public partial class NotificationsPage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "NotificationsSeenAt",
                table: "Users",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NotificationsSeenAt",
                table: "Users");
        }
    }
}
