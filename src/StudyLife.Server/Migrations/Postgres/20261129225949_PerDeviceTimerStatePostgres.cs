using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class PerDeviceTimerStatePostgres : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // One focus timer per device (sign-in session) instead of one per user. The existing
            // per-user row keeps its state and gets no session (AuthSessionId NULL): it does not
            // know which device wrote it, so it becomes the user's session-less "unknown device"
            // timer - an add-on's API key reads and writes it while it is the representative
            // timer, and the first device that writes its own timer takes it over
            // (DeviceTimers.GetOrCreateForCallerAsync), so it never lingers next to the device
            // timers. Same handling as the session-less Live Activity tokens of
            // PerDeviceLiveActivityTokens. The legacy LiveActivityPushToken column (always null
            // and unused since that migration, kept one release for the rolling deploy) is
            // dropped in the same step.

            migrationBuilder.DropIndex(
                name: "IX_TimerState_AuthUserId",
                table: "TimerState");

            migrationBuilder.DropColumn(
                name: "LiveActivityPushToken",
                table: "TimerState");

            migrationBuilder.AddColumn<int>(
                name: "AuthSessionId",
                table: "TimerState",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TimerState_AuthSessionId",
                table: "TimerState",
                column: "AuthSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_TimerState_AuthUserId_AuthSessionId",
                table: "TimerState",
                columns: new[] { "AuthUserId", "AuthSessionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TimerState_AuthUserId_Sessionless",
                table: "TimerState",
                column: "AuthUserId",
                unique: true,
                filter: "\"AuthSessionId\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TimerState_AuthSessionId",
                table: "TimerState");

            migrationBuilder.DropIndex(
                name: "IX_TimerState_AuthUserId_AuthSessionId",
                table: "TimerState");

            migrationBuilder.DropIndex(
                name: "IX_TimerState_AuthUserId_Sessionless",
                table: "TimerState");

            migrationBuilder.DropColumn(
                name: "AuthSessionId",
                table: "TimerState");

            migrationBuilder.AddColumn<string>(
                name: "LiveActivityPushToken",
                table: "TimerState",
                type: "text",
                nullable: true);

            // Back to one row per user: keep each user's newest row before the unique index
            // returns.
            migrationBuilder.Sql("""
                DELETE FROM "TimerState" WHERE "Id" NOT IN (SELECT MAX("Id") FROM "TimerState" GROUP BY "AuthUserId");
                """);

            migrationBuilder.CreateIndex(
                name: "IX_TimerState_AuthUserId",
                table: "TimerState",
                column: "AuthUserId",
                unique: true);
        }
    }
}
