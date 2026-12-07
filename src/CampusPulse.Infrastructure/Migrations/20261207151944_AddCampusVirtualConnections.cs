using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CampusPulse.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCampusVirtualConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "campus_virtual_connections",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    ciphertext = table.Column<byte[]>(type: "bytea", nullable: true),
                    nonce = table.Column<byte[]>(type: "bytea", nullable: true),
                    key_version = table.Column<int>(type: "integer", nullable: true),
                    moodle_user_id = table.Column<long>(type: "bigint", nullable: false),
                    moodle_username = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    moodle_full_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    connected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    refused_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_campus_virtual_connections", x => x.user_id);
                    table.CheckConstraint("ck_campus_virtual_connections_token_or_refused", "(ciphertext IS NOT NULL AND nonce IS NOT NULL AND key_version IS NOT NULL AND refused_at IS NULL) OR (ciphertext IS NULL AND nonce IS NULL AND key_version IS NULL AND refused_at IS NOT NULL)");
                    table.ForeignKey(
                        name: "fk_campus_virtual_connections_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "campus_virtual_connections");
        }
    }
}
