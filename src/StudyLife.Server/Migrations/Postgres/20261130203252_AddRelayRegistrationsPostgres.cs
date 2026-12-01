using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace StudyLife.Server.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AddRelayRegistrationsPostgres : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RelayRegistrations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AuthUserId = table.Column<int>(type: "integer", nullable: false),
                    AuthSessionId = table.Column<int>(type: "integer", nullable: false),
                    Ticket = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    TicketExpiresAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    ContentKey = table.Column<byte[]>(type: "bytea", maxLength: 32, nullable: false),
                    ContentKeyId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DeviceRef = table.Column<string>(type: "character varying(43)", maxLength: 43, nullable: true),
                    DeviceName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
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
