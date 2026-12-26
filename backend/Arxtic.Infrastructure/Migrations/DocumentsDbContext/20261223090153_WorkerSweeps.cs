using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.Documents
{
    /// <inheritdoc />
    public partial class WorkerSweeps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_documents_updated_at",
                table: "documents");

            migrationBuilder.AddColumn<Guid>(
                name: "told_version_id",
                table: "weekly_reports",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_documents_deleted_at",
                table: "documents",
                column: "deleted_at",
                filter: "deleted_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_document_projections_updated_at_document_id",
                table: "document_projections",
                columns: new[] { "updated_at", "document_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_documents_deleted_at",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_document_projections_updated_at_document_id",
                table: "document_projections");

            migrationBuilder.DropColumn(
                name: "told_version_id",
                table: "weekly_reports");

            migrationBuilder.CreateIndex(
                name: "IX_documents_updated_at",
                table: "documents",
                column: "updated_at",
                filter: "purging");
        }
    }
}
