using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace StudyLife.Server.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class PerDeviceLiveActivityTokensPostgres : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LiveActivityTokens",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AuthUserId = table.Column<int>(type: "integer", nullable: false),
                    AuthSessionId = table.Column<int>(type: "integer", nullable: true),
                    Token = table.Column<string>(type: "text", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LiveActivityTokens", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LiveActivityTokens_AuthSessionId",
                table: "LiveActivityTokens",
                column: "AuthSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_LiveActivityTokens_AuthUserId_AuthSessionId",
                table: "LiveActivityTokens",
                columns: new[] { "AuthUserId", "AuthSessionId" },
                unique: true);

            // Existing per-user tokens: kept as one device's row each, without a session (see the
            // SQLite twin PerDeviceLiveActivityTokens for the reasoning), then the legacy column
            // is emptied.
            migrationBuilder.Sql("""
                INSERT INTO "LiveActivityTokens" ("AuthUserId", "AuthSessionId", "Token", "UpdatedAt")
                SELECT "AuthUserId", NULL, "LiveActivityPushToken", (NOW() AT TIME ZONE 'UTC')
                FROM "TimerState"
                WHERE "LiveActivityPushToken" IS NOT NULL AND "LiveActivityPushToken" <> '';
                """);
            migrationBuilder.Sql("""
                UPDATE "TimerState" SET "LiveActivityPushToken" = NULL WHERE "LiveActivityPushToken" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LiveActivityTokens");
        }
    }
}
