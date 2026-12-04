using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class StudyOsV53AiTeachingCore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiCoachMessages",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    AiCoachSessionId = table.Column<int>(type: "INTEGER", nullable: false),
                    Sequence = table.Column<int>(type: "INTEGER", nullable: false),
                    Author = table.Column<string>(type: "TEXT", nullable: false),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PromptTokens = table.Column<int>(type: "INTEGER", nullable: true),
                    CompletionTokens = table.Column<int>(type: "INTEGER", nullable: true),
                    ClientMessageId = table.Column<string>(type: "TEXT", nullable: true),
                    ContextJson = table.Column<string>(type: "TEXT", nullable: true),
                    ProposalJson = table.Column<string>(type: "TEXT", nullable: true),
                    MasteryJson = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiCoachMessages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AiCoachSessions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    RoleId = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    TaskKey = table.Column<string>(type: "TEXT", nullable: true),
                    CalendarSessionId = table.Column<int>(type: "INTEGER", nullable: true),
                    Topic = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastMessageAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    MessageCount = table.Column<int>(type: "INTEGER", nullable: false),
                    ArchivedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiCoachSessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AiTeachingSummaries",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AuthUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    AiCoachSessionId = table.Column<int>(type: "INTEGER", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", nullable: false),
                    RoleId = table.Column<string>(type: "TEXT", nullable: false),
                    SubjectId = table.Column<string>(type: "TEXT", nullable: false),
                    TaskKey = table.Column<string>(type: "TEXT", nullable: true),
                    Topic = table.Column<string>(type: "TEXT", nullable: false),
                    StudentQuestionsJson = table.Column<string>(type: "TEXT", nullable: false),
                    StudentFeedback = table.Column<string>(type: "TEXT", nullable: false),
                    StudentNote = table.Column<string>(type: "TEXT", nullable: false),
                    AiWeakPointsJson = table.Column<string>(type: "TEXT", nullable: false),
                    AiRecommendationsJson = table.Column<string>(type: "TEXT", nullable: false),
                    EvidenceJson = table.Column<string>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    Model = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiTeachingSummaries", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AiCoachMessages_AuthUserId_AiCoachSessionId_ClientMessageId",
                table: "AiCoachMessages",
                columns: new[] { "AuthUserId", "AiCoachSessionId", "ClientMessageId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AiCoachMessages_AuthUserId_AiCoachSessionId_Sequence",
                table: "AiCoachMessages",
                columns: new[] { "AuthUserId", "AiCoachSessionId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AiCoachSessions_AuthUserId_ArchivedAt",
                table: "AiCoachSessions",
                columns: new[] { "AuthUserId", "ArchivedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AiCoachSessions_AuthUserId_RoleId_LastMessageAt",
                table: "AiCoachSessions",
                columns: new[] { "AuthUserId", "RoleId", "LastMessageAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AiTeachingSummaries_AuthUserId_IdempotencyKey",
                table: "AiTeachingSummaries",
                columns: new[] { "AuthUserId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AiTeachingSummaries_AuthUserId_SubjectId_CreatedAt",
                table: "AiTeachingSummaries",
                columns: new[] { "AuthUserId", "SubjectId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AiCoachMessages");

            migrationBuilder.DropTable(
                name: "AiCoachSessions");

            migrationBuilder.DropTable(
                name: "AiTeachingSummaries");
        }
    }
}
