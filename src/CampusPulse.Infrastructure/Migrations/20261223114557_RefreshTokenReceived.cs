using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CampusPulse.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RefreshTokenReceived : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "received_at",
                table: "refresh_tokens",
                type: "timestamp with time zone",
                nullable: true);

            // Tokens handed out before this was noted keep the rule they were handed out under (a minute).
            migrationBuilder.Sql("UPDATE refresh_tokens SET received_at = created_at;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "received_at",
                table: "refresh_tokens");
        }
    }
}
