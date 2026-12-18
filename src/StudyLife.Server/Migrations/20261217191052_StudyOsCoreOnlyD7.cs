using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class StudyOsCoreOnlyD7 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastSuccessHorizonEnd",
                table: "PlanAutoScheduleStates",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastSuccessRunAt",
                table: "PlanAutoScheduleStates",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ReminderDeviceAuthorizations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    DeviceKey = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Scope = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Label = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Platform = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastUsedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RevokedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RevokedReason = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReminderDeviceAuthorizations", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReminderDeviceAuthorizations_AuthUserId_DeviceKey",
                table: "ReminderDeviceAuthorizations",
                columns: new[] { "AuthUserId", "DeviceKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReminderDeviceAuthorizations_TokenHash",
                table: "ReminderDeviceAuthorizations",
                column: "TokenHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReminderDeviceAuthorizations");

            migrationBuilder.DropColumn(
                name: "LastSuccessHorizonEnd",
                table: "PlanAutoScheduleStates");

            migrationBuilder.DropColumn(
                name: "LastSuccessRunAt",
                table: "PlanAutoScheduleStates");
        }
    }
}
