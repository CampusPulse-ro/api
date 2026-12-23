using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CampusPulse.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OwnPreviews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The previews so far don't say whose they are, or were found by a linked file's address alone: the cache starts empty
            // (a file is converted again when it is asked for; the PDFs without a row go within the hour).
            migrationBuilder.Sql("DELETE FROM document_previews; DELETE FROM campus_virtual_file_contents;");

            migrationBuilder.AddColumn<Guid>(
                name: "user_id",
                table: "document_previews",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_document_previews_user_id",
                table: "document_previews",
                column: "user_id");

            migrationBuilder.AddForeignKey(
                name: "fk_document_previews_users_user_id",
                table: "document_previews",
                column: "user_id",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_document_previews_users_user_id",
                table: "document_previews");

            migrationBuilder.DropIndex(
                name: "ix_document_previews_user_id",
                table: "document_previews");

            migrationBuilder.DropColumn(
                name: "user_id",
                table: "document_previews");
        }
    }
}
