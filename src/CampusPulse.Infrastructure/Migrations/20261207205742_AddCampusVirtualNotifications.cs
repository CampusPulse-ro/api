using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CampusPulse.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCampusVirtualNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "assignments_handed_in",
                table: "campus_virtual_courses",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "assignments_total",
                table: "campus_virtual_courses",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "counted_at",
                table: "campus_virtual_courses",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "quizzes_attempted",
                table: "campus_virtual_courses",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "quizzes_total",
                table: "campus_virtual_courses",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "campus_virtual_poll_states",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    active_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    messages_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    popups_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    announcements_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    grades_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    counts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    messages_seen_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    announcements_seen_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    popups_seen_until = table.Column<long>(type: "bigint", nullable: true),
                    unread_messages = table.Column<int>(type: "integer", nullable: false),
                    grades_soon = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_campus_virtual_poll_states", x => x.user_id);
                    table.ForeignKey(
                        name: "fk_campus_virtual_poll_states_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "notification_settings",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    messages = table.Column<bool>(type: "boolean", nullable: false),
                    grades = table.Column<bool>(type: "boolean", nullable: false),
                    announcements = table.Column<bool>(type: "boolean", nullable: false),
                    campus_virtual = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_notification_settings", x => x.user_id);
                    table.ForeignKey(
                        name: "fk_notification_settings_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "notifications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    source_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    course_id = table.Column<long>(type: "bigint", nullable: true),
                    title = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    body = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    target = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_notifications", x => x.id);
                    table.ForeignKey(
                        name: "fk_notifications_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_notifications_user_id_created_at",
                table: "notifications",
                columns: new[] { "user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_notifications_user_id_source_key",
                table: "notifications",
                columns: new[] { "user_id", "source_key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "campus_virtual_poll_states");

            migrationBuilder.DropTable(
                name: "notification_settings");

            migrationBuilder.DropTable(
                name: "notifications");

            migrationBuilder.DropColumn(
                name: "assignments_handed_in",
                table: "campus_virtual_courses");

            migrationBuilder.DropColumn(
                name: "assignments_total",
                table: "campus_virtual_courses");

            migrationBuilder.DropColumn(
                name: "counted_at",
                table: "campus_virtual_courses");

            migrationBuilder.DropColumn(
                name: "quizzes_attempted",
                table: "campus_virtual_courses");

            migrationBuilder.DropColumn(
                name: "quizzes_total",
                table: "campus_virtual_courses");
        }
    }
}
