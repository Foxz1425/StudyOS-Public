using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class PerDeviceLiveActivityTokens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LiveActivityTokens",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    AuthSessionId = table.Column<int>(type: "INTEGER", nullable: true),
                    Token = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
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

            // Existing per-user tokens: keep each one as one device's row. The old column does not
            // say which device it came from, so the row gets no session (AuthSessionId NULL) - it
            // is pushed to like any other, is replaced as soon as a session registers the same
            // token, and otherwise ends with an APNs "invalid token" answer or the retention
            // cleanup (UpdatedAt = now, so a running activity keeps its token for two days). The
            // legacy column stays for one release (rolling deploy) but is emptied, so no token
            // exists twice.
            migrationBuilder.Sql("""
                INSERT INTO "LiveActivityTokens" ("AuthUserId", "AuthSessionId", "Token", "UpdatedAt")
                SELECT "AuthUserId", NULL, "LiveActivityPushToken", CURRENT_TIMESTAMP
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
