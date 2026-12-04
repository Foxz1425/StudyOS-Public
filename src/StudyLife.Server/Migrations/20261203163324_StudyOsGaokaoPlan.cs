using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class StudyOsGaokaoPlan : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiChangeSets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    RequestText = table.Column<string>(type: "TEXT", nullable: false),
                    Model = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                    ValidationJson = table.Column<string>(type: "TEXT", nullable: true),
                    PromptTokens = table.Column<int>(type: "INTEGER", nullable: true),
                    CompletionTokens = table.Column<int>(type: "INTEGER", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    AppliedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RolledBackAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiChangeSets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AiEndpoints",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    BaseUrl = table.Column<string>(type: "TEXT", nullable: false),
                    Model = table.Column<string>(type: "TEXT", nullable: false),
                    ProtectedApiKey = table.Column<string>(type: "TEXT", nullable: false),
                    ApiKeyHint = table.Column<string>(type: "TEXT", nullable: false),
                    TimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    ConsentGivenAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastTestAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastTestStatus = table.Column<string>(type: "TEXT", nullable: true),
                    LastTestMessage = table.Column<string>(type: "TEXT", nullable: true),
                    TotalPromptTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    TotalCompletionTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiEndpoints", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExamResults",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: true),
                    CourseName = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    ExamDate = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RawScore = table.Column<decimal>(type: "TEXT", nullable: true),
                    ScaledScore = table.Column<decimal>(type: "TEXT", nullable: true),
                    Rank = table.Column<int>(type: "INTEGER", nullable: true),
                    PaperDifficulty = table.Column<string>(type: "TEXT", nullable: true),
                    Note = table.Column<string>(type: "TEXT", nullable: true),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExamResults", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LessonProgress",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: false),
                    CurriculumItemId = table.Column<int>(type: "INTEGER", nullable: true),
                    ResourceTitle = table.Column<string>(type: "TEXT", nullable: false),
                    PositionSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    TotalSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    IsCompleted = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LessonProgress", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MasteryRecords",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: false),
                    CourseName = table.Column<string>(type: "TEXT", nullable: false),
                    Topic = table.Column<string>(type: "TEXT", nullable: false),
                    Level = table.Column<string>(type: "TEXT", nullable: false),
                    Evidence = table.Column<string>(type: "TEXT", nullable: false),
                    CorrectCount = table.Column<int>(type: "INTEGER", nullable: true),
                    TotalCount = table.Column<int>(type: "INTEGER", nullable: true),
                    AssessedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MasteryRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanCurriculumItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    PlanProfileId = table.Column<int>(type: "INTEGER", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: false),
                    ExternalId = table.Column<string>(type: "TEXT", nullable: false),
                    FolderNumber = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Usage = table.Column<string>(type: "TEXT", nullable: false),
                    TargetWeek = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    VerifiedTotalDurationMinutes = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanCurriculumItems", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanGoals",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    PlanWeekId = table.Column<int>(type: "INTEGER", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: false),
                    CourseName = table.Column<string>(type: "TEXT", nullable: false),
                    TopicScope = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Mastery = table.Column<string>(type: "TEXT", nullable: false),
                    VerifiedLessonIds = table.Column<string>(type: "TEXT", nullable: false),
                    Task = table.Column<string>(type: "TEXT", nullable: true),
                    Acceptance = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanGoals", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanImports",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    PlanProfileId = table.Column<int>(type: "INTEGER", nullable: true),
                    SeedSchema = table.Column<string>(type: "TEXT", nullable: false),
                    SeedSchemaVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    SeedHash = table.Column<string>(type: "TEXT", nullable: false),
                    SourceVersion = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    SummaryJson = table.Column<string>(type: "TEXT", nullable: false),
                    ErrorJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    AppliedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanImports", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanPhases",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    PlanProfileId = table.Column<int>(type: "INTEGER", nullable: false),
                    Order = table.Column<int>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    StartDate = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndDate = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Goal = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanPhases", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanProfiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    StudyProgramId = table.Column<int>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Timezone = table.Column<string>(type: "TEXT", nullable: false),
                    PlannedStart = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExamFirstDay = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExamDateStatus = table.Column<string>(type: "TEXT", nullable: false),
                    TargetScore = table.Column<int>(type: "INTEGER", nullable: false),
                    TargetKind = table.Column<string>(type: "TEXT", nullable: false),
                    ReferenceTotalScore = table.Column<int>(type: "INTEGER", nullable: false),
                    HistoricalRecoveryLow = table.Column<int>(type: "INTEGER", nullable: false),
                    HistoricalRecoveryHigh = table.Column<int>(type: "INTEGER", nullable: false),
                    StandardWeeklyMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    LowLoadWeeklyMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    SundayRest = table.Column<bool>(type: "INTEGER", nullable: false),
                    AvailabilityConfirmed = table.Column<bool>(type: "INTEGER", nullable: false),
                    AvailabilityNote = table.Column<string>(type: "TEXT", nullable: true),
                    MonthlyCheckpointsJson = table.Column<string>(type: "TEXT", nullable: false),
                    RulesJson = table.Column<string>(type: "TEXT", nullable: false),
                    MasteryScaleJson = table.Column<string>(type: "TEXT", nullable: false),
                    PendingVerificationJson = table.Column<string>(type: "TEXT", nullable: false),
                    SourceVersion = table.Column<string>(type: "TEXT", nullable: false),
                    SeedHash = table.Column<string>(type: "TEXT", nullable: false),
                    SeedSchemaVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanProfiles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanSubjects",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    PlanProfileId = table.Column<int>(type: "INTEGER", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    TeacherMain = table.Column<string>(type: "TEXT", nullable: false),
                    TeacherSupplementary = table.Column<string>(type: "TEXT", nullable: false),
                    Strategy = table.Column<string>(type: "TEXT", nullable: false),
                    TeacherStatus = table.Column<string>(type: "TEXT", nullable: false),
                    CatalogStatus = table.Column<string>(type: "TEXT", nullable: false),
                    WeeklyStandardMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    WeeklyLowLoadMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    ReferenceScore = table.Column<int>(type: "INTEGER", nullable: false),
                    TargetJanuary = table.Column<int>(type: "INTEGER", nullable: false),
                    TargetFebruary = table.Column<int>(type: "INTEGER", nullable: false),
                    TargetApril = table.Column<int>(type: "INTEGER", nullable: false),
                    TargetGaokao = table.Column<int>(type: "INTEGER", nullable: false),
                    FirstRound = table.Column<string>(type: "TEXT", nullable: false),
                    SecondRound = table.Column<string>(type: "TEXT", nullable: false),
                    Assessment = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanSubjects", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanTimetables",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    PlanProfileId = table.Column<int>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    IsoWeekdays = table.Column<string>(type: "TEXT", nullable: false),
                    StandardMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    Note = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanTimetables", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanTimetableSlots",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    PlanTimetableId = table.Column<int>(type: "INTEGER", nullable: false),
                    Order = table.Column<int>(type: "INTEGER", nullable: false),
                    Period = table.Column<string>(type: "TEXT", nullable: false),
                    StartTime = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    EndTime = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    Minutes = table.Column<int>(type: "INTEGER", nullable: false),
                    Label = table.Column<string>(type: "TEXT", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: true),
                    TaskType = table.Column<string>(type: "TEXT", nullable: false),
                    Optional = table.Column<bool>(type: "INTEGER", nullable: false),
                    CountsTowardStandardLoad = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanTimetableSlots", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanWeeks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    PlanProfileId = table.Column<int>(type: "INTEGER", nullable: false),
                    Code = table.Column<string>(type: "TEXT", nullable: false),
                    SourceLabel = table.Column<string>(type: "TEXT", nullable: false),
                    StartDate = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndDate = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Order = table.Column<int>(type: "INTEGER", nullable: false),
                    IsBuffer = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanWeeks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AiChangeSets_AuthUserId_Status_CreatedAt",
                table: "AiChangeSets",
                columns: new[] { "AuthUserId", "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AiEndpoints_AuthUserId",
                table: "AiEndpoints",
                column: "AuthUserId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExamResults_AuthUserId_ExamDate",
                table: "ExamResults",
                columns: new[] { "AuthUserId", "ExamDate" });

            migrationBuilder.CreateIndex(
                name: "IX_LessonProgress_AuthUserId_CourseId_CurriculumItemId",
                table: "LessonProgress",
                columns: new[] { "AuthUserId", "CourseId", "CurriculumItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_MasteryRecords_AuthUserId_CourseId_Topic",
                table: "MasteryRecords",
                columns: new[] { "AuthUserId", "CourseId", "Topic" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanCurriculumItems_AuthUserId_PlanProfileId_ExternalId",
                table: "PlanCurriculumItems",
                columns: new[] { "AuthUserId", "PlanProfileId", "ExternalId" });

            migrationBuilder.CreateIndex(
                name: "IX_PlanGoals_AuthUserId_PlanWeekId_CourseId",
                table: "PlanGoals",
                columns: new[] { "AuthUserId", "PlanWeekId", "CourseId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanImports_AuthUserId_SeedHash",
                table: "PlanImports",
                columns: new[] { "AuthUserId", "SeedHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanPhases_AuthUserId_PlanProfileId_Order",
                table: "PlanPhases",
                columns: new[] { "AuthUserId", "PlanProfileId", "Order" });

            migrationBuilder.CreateIndex(
                name: "IX_PlanProfiles_AuthUserId_SeedHash",
                table: "PlanProfiles",
                columns: new[] { "AuthUserId", "SeedHash" });

            migrationBuilder.CreateIndex(
                name: "IX_PlanProfiles_AuthUserId_Status",
                table: "PlanProfiles",
                columns: new[] { "AuthUserId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PlanSubjects_AuthUserId_PlanProfileId_CourseId",
                table: "PlanSubjects",
                columns: new[] { "AuthUserId", "PlanProfileId", "CourseId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanTimetables_AuthUserId_PlanProfileId",
                table: "PlanTimetables",
                columns: new[] { "AuthUserId", "PlanProfileId" });

            migrationBuilder.CreateIndex(
                name: "IX_PlanTimetableSlots_AuthUserId_PlanTimetableId_Order",
                table: "PlanTimetableSlots",
                columns: new[] { "AuthUserId", "PlanTimetableId", "Order" });

            migrationBuilder.CreateIndex(
                name: "IX_PlanWeeks_AuthUserId_PlanProfileId_Order",
                table: "PlanWeeks",
                columns: new[] { "AuthUserId", "PlanProfileId", "Order" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AiChangeSets");

            migrationBuilder.DropTable(
                name: "AiEndpoints");

            migrationBuilder.DropTable(
                name: "ExamResults");

            migrationBuilder.DropTable(
                name: "LessonProgress");

            migrationBuilder.DropTable(
                name: "MasteryRecords");

            migrationBuilder.DropTable(
                name: "PlanCurriculumItems");

            migrationBuilder.DropTable(
                name: "PlanGoals");

            migrationBuilder.DropTable(
                name: "PlanImports");

            migrationBuilder.DropTable(
                name: "PlanPhases");

            migrationBuilder.DropTable(
                name: "PlanProfiles");

            migrationBuilder.DropTable(
                name: "PlanSubjects");

            migrationBuilder.DropTable(
                name: "PlanTimetables");

            migrationBuilder.DropTable(
                name: "PlanTimetableSlots");

            migrationBuilder.DropTable(
                name: "PlanWeeks");
        }
    }
}
