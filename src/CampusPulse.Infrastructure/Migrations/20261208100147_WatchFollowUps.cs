using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CampusPulse.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class WatchFollowUps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Every watch before this one was asked for by its student (the entity's default; EF always writes the value, so
            // this default only fills the existing rows).
            migrationBuilder.AddColumn<bool>(
                name: "asked",
                table: "campus_virtual_watches",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "quizzes_at",
                table: "campus_virtual_poll_states",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "asked",
                table: "campus_virtual_watches");

            migrationBuilder.DropColumn(
                name: "quizzes_at",
                table: "campus_virtual_poll_states");
        }
    }
}
