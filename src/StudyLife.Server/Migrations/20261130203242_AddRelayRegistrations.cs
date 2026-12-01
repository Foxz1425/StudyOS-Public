using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddRelayRegistrations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RelayRegistrations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    AuthSessionId = table.Column<int>(type: "INTEGER", nullable: false),
                    Ticket = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    TicketExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ContentKey = table.Column<byte[]>(type: "BLOB", maxLength: 32, nullable: false),
                    ContentKeyId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    DeviceRef = table.Column<string>(type: "TEXT", maxLength: 43, nullable: true),
                    DeviceName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RelayRegistrations", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RelayRegistrations_AuthSessionId",
                table: "RelayRegistrations",
                column: "AuthSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_RelayRegistrations_AuthUserId_AuthSessionId",
                table: "RelayRegistrations",
                columns: new[] { "AuthUserId", "AuthSessionId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RelayRegistrations");
        }
    }
}
