using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CampusPulse.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class EarlierEmail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "earlier_email",
                table: "users",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "earlier_email_until",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            // Accounts whose email changed in the last 14 days: the address before the first of those changes.
            migrationBuilder.Sql("""
                UPDATE users u SET earlier_email = first.email, earlier_email_until = latest.changed_at + interval '14 days'
                FROM (SELECT DISTINCT ON (user_id) user_id, email FROM previous_emails
                      WHERE changed_at > now() - interval '14 days' ORDER BY user_id, changed_at) first
                JOIN (SELECT user_id, max(changed_at) AS changed_at FROM previous_emails GROUP BY user_id) latest USING (user_id)
                WHERE u.id = first.user_id;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "earlier_email",
                table: "users");

            migrationBuilder.DropColumn(
                name: "earlier_email_until",
                table: "users");
        }
    }
}
