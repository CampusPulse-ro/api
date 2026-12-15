using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CampusPulse.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CampusVirtualAssignmentExtensions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "campus_virtual_assignment_extensions",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    assignment_id = table.Column<long>(type: "bigint", nullable: false),
                    cmid = table.Column<long>(type: "bigint", nullable: false),
                    course_id = table.Column<long>(type: "bigint", nullable: false),
                    extension_due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cutoff_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_campus_virtual_assignment_extensions", x => new { x.user_id, x.assignment_id });
                    table.ForeignKey(
                        name: "fk_campus_virtual_assignment_extensions_campus_virtual_connect",
                        column: x => x.user_id,
                        principalTable: "campus_virtual_connections",
                        principalColumn: "user_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_campus_virtual_assignment_extensions_user_id_cmid",
                table: "campus_virtual_assignment_extensions",
                columns: new[] { "user_id", "cmid" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "campus_virtual_assignment_extensions");
        }
    }
}
