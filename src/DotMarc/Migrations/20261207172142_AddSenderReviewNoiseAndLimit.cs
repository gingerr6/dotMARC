using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AddSenderReviewNoiseAndLimit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AutoReviewMaxAiQuestions",
                table: "SourceSuggestionSettings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "SpoofingNoise",
                table: "SenderReviewRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "DmarcPassVolume",
                table: "SenderReviewItems",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.UpdateData(
                table: "SourceSuggestionSettings",
                keyColumn: "Id",
                keyValue: 1,
                column: "AutoReviewMaxAiQuestions",
                value: 1000);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoReviewMaxAiQuestions",
                table: "SourceSuggestionSettings");

            migrationBuilder.DropColumn(
                name: "SpoofingNoise",
                table: "SenderReviewRuns");

            migrationBuilder.DropColumn(
                name: "DmarcPassVolume",
                table: "SenderReviewItems");

            migrationBuilder.UpdateData(
                table: "BackupSettings",
                keyColumn: "Id",
                keyValue: 1,
                column: "NotifyRecipients",
                value: new List<string>());
        }
    }
}
