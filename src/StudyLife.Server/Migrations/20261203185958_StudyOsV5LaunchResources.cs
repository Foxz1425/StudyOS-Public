using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class StudyOsV5LaunchResources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PlanDayStates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Date = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Mode = table.Column<string>(type: "TEXT", nullable: false),
                    ShiftMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    Note = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanDayStates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanLaunchTasks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    TaskKey = table.Column<string>(type: "TEXT", nullable: false),
                    SessionId = table.Column<int>(type: "INTEGER", nullable: true),
                    SubjectId = table.Column<string>(type: "TEXT", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: false),
                    TaskType = table.Column<string>(type: "TEXT", nullable: false),
                    Instructions = table.Column<string>(type: "TEXT", nullable: false),
                    CompletionEvidence = table.Column<string>(type: "TEXT", nullable: false),
                    StarterMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    EntryState = table.Column<string>(type: "TEXT", nullable: false),
                    AttemptState = table.Column<string>(type: "TEXT", nullable: false),
                    AnswerUnlockedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ActualMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    CorrectCount = table.Column<int>(type: "INTEGER", nullable: true),
                    TotalCount = table.Column<int>(type: "INTEGER", nullable: true),
                    RawScore = table.Column<decimal>(type: "TEXT", nullable: true),
                    Blocker = table.Column<string>(type: "TEXT", nullable: true),
                    VideoResumeSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanLaunchTasks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanResourceAssets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    RootKey = table.Column<string>(type: "TEXT", nullable: false),
                    SubjectId = table.Column<string>(type: "TEXT", nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    MediaKind = table.Column<string>(type: "TEXT", nullable: false),
                    EvidenceState = table.Column<string>(type: "TEXT", nullable: false),
                    BindingState = table.Column<string>(type: "TEXT", nullable: false),
                    FileUrl = table.Column<string>(type: "TEXT", nullable: true),
                    FolderUrl = table.Column<string>(type: "TEXT", nullable: true),
                    LocalPath = table.Column<string>(type: "TEXT", nullable: true),
                    FileName = table.Column<string>(type: "TEXT", nullable: true),
                    ContentType = table.Column<string>(type: "TEXT", nullable: true),
                    SizeBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    VerifiedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    MatchKeywordsJson = table.Column<string>(type: "TEXT", nullable: false),
                    FolderHintJson = table.Column<string>(type: "TEXT", nullable: false),
                    Note = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanResourceAssets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanResourceRoots",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    SubjectId = table.Column<string>(type: "TEXT", nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    CloudBreadcrumbJson = table.Column<string>(type: "TEXT", nullable: false),
                    BreadcrumbStatus = table.Column<string>(type: "TEXT", nullable: false),
                    FolderUrl = table.Column<string>(type: "TEXT", nullable: true),
                    BindingState = table.Column<string>(type: "TEXT", nullable: false),
                    Note = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanResourceRoots", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanTaskAssets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    TaskKey = table.Column<string>(type: "TEXT", nullable: false),
                    SessionId = table.Column<int>(type: "INTEGER", nullable: true),
                    AssetKey = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                    UnlockRule = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanTaskAssets", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlanDayStates_AuthUserId_Date",
                table: "PlanDayStates",
                columns: new[] { "AuthUserId", "Date" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanLaunchTasks_AuthUserId_SessionId",
                table: "PlanLaunchTasks",
                columns: new[] { "AuthUserId", "SessionId" });

            migrationBuilder.CreateIndex(
                name: "IX_PlanLaunchTasks_AuthUserId_TaskKey",
                table: "PlanLaunchTasks",
                columns: new[] { "AuthUserId", "TaskKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanResourceAssets_AuthUserId_Key",
                table: "PlanResourceAssets",
                columns: new[] { "AuthUserId", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanResourceRoots_AuthUserId_Key",
                table: "PlanResourceRoots",
                columns: new[] { "AuthUserId", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanTaskAssets_AuthUserId_TaskKey_AssetKey_Role",
                table: "PlanTaskAssets",
                columns: new[] { "AuthUserId", "TaskKey", "AssetKey", "Role" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlanDayStates");

            migrationBuilder.DropTable(
                name: "PlanLaunchTasks");

            migrationBuilder.DropTable(
                name: "PlanResourceAssets");

            migrationBuilder.DropTable(
                name: "PlanResourceRoots");

            migrationBuilder.DropTable(
                name: "PlanTaskAssets");
        }
    }
}
