using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class StudyOsCoreOnlyFeedback : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CoreOnlyFeedbackRecords",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    LessonId = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    PlanVersion = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    LessonStartsAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LessonEndsAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    SubjectId = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Teacher = table.Column<string>(type: "TEXT", maxLength: 120, nullable: true),
                    Topic = table.Column<string>(type: "TEXT", maxLength: 400, nullable: false),
                    RegistrationKind = table.Column<int>(type: "INTEGER", nullable: true),
                    ActualMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    Completed = table.Column<bool>(type: "INTEGER", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CorrectCount = table.Column<int>(type: "INTEGER", nullable: true),
                    TotalCount = table.Column<int>(type: "INTEGER", nullable: true),
                    RawScore = table.Column<decimal>(type: "TEXT", nullable: true),
                    SelfFeedback = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    SelfNote = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Blocker = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    VideoResumeSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    ConfirmedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastSubmissionId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    LastSubmissionFingerprint = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CoreOnlyFeedbackRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CoreOnlyFeedbackSubmissions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    SubmissionId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    LessonId = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    Fingerprint = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    RecordRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    RecordedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CoreOnlyFeedbackSubmissions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CoreOnlyFeedbackRecords_AuthUserId_LessonId",
                table: "CoreOnlyFeedbackRecords",
                columns: new[] { "AuthUserId", "LessonId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CoreOnlyFeedbackSubmissions_AuthUserId_SubmissionId",
                table: "CoreOnlyFeedbackSubmissions",
                columns: new[] { "AuthUserId", "SubmissionId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CoreOnlyFeedbackRecords");

            migrationBuilder.DropTable(
                name: "CoreOnlyFeedbackSubmissions");
        }
    }
}
