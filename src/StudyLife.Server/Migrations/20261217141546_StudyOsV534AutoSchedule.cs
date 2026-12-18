using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class StudyOsV534AutoSchedule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PlanAutoScheduleStates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    FirstEnabledAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    EnabledAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    PausedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastRunAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastStatus = table.Column<string>(type: "TEXT", nullable: false),
                    LastMessage = table.Column<string>(type: "TEXT", nullable: false),
                    LastHorizonEnd = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastChangeSetId = table.Column<int>(type: "INTEGER", nullable: true),
                    DraftTakeoverAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RunLeaseUntil = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RunLeaseOwner = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanAutoScheduleStates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlanAutoScheduleStates_AuthUserId",
                table: "PlanAutoScheduleStates",
                column: "AuthUserId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlanAutoScheduleStates");
        }
    }
}
