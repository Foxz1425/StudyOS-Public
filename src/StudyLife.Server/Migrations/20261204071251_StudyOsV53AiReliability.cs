using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class StudyOsV53AiReliability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AiGenerationAttemptedAt",
                table: "AiTeachingSummaries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LastSummarizedMessageId",
                table: "AiTeachingSummaries",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProcessingStartedAt",
                table: "AiCoachMessages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Status",
                table: "AiCoachMessages",
                type: "TEXT",
                nullable: false,
                defaultValue: "completed");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AiGenerationAttemptedAt",
                table: "AiTeachingSummaries");

            migrationBuilder.DropColumn(
                name: "LastSummarizedMessageId",
                table: "AiTeachingSummaries");

            migrationBuilder.DropColumn(
                name: "ProcessingStartedAt",
                table: "AiCoachMessages");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "AiCoachMessages");
        }
    }
}
