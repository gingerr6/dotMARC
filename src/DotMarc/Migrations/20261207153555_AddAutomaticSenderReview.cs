using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AddAutomaticSenderReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutoReviewEnabled",
                table: "SourceSuggestionSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "AutoReviewPracticeMode",
                table: "SourceSuggestionSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsAutomatic",
                table: "SenderApprovals",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Reason",
                table: "SenderApprovals",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SenderReviewRuns",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StartedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StartedBy = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    PracticeMode = table.Column<bool>(type: "boolean", nullable: false),
                    DomainsChecked = table.Column<int>(type: "integer", nullable: false),
                    Approved = table.Column<int>(type: "integer", nullable: false),
                    Forwarders = table.Column<int>(type: "integer", nullable: false),
                    LeftForReview = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SenderReviewRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SenderReviewItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SenderReviewRunId = table.Column<int>(type: "integer", nullable: false),
                    DomainId = table.Column<int>(type: "integer", nullable: false),
                    DomainName = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    SenderKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SenderLabel = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    Volume = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DecidedBy = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SenderReviewItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SenderReviewItems_SenderReviewRuns_SenderReviewRunId",
                        column: x => x.SenderReviewRunId,
                        principalTable: "SenderReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.UpdateData(
                table: "SourceSuggestionSettings",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "AutoReviewEnabled", "AutoReviewPracticeMode" },
                values: new object[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_SenderReviewItems_DomainId_SenderKey",
                table: "SenderReviewItems",
                columns: new[] { "DomainId", "SenderKey" });

            migrationBuilder.CreateIndex(
                name: "IX_SenderReviewItems_SenderReviewRunId",
                table: "SenderReviewItems",
                column: "SenderReviewRunId");

            migrationBuilder.CreateIndex(
                name: "IX_SenderReviewRuns_StartedUtc",
                table: "SenderReviewRuns",
                column: "StartedUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SenderReviewItems");

            migrationBuilder.DropTable(
                name: "SenderReviewRuns");

            migrationBuilder.DropColumn(
                name: "AutoReviewEnabled",
                table: "SourceSuggestionSettings");

            migrationBuilder.DropColumn(
                name: "AutoReviewPracticeMode",
                table: "SourceSuggestionSettings");

            migrationBuilder.DropColumn(
                name: "IsAutomatic",
                table: "SenderApprovals");

            migrationBuilder.DropColumn(
                name: "Reason",
                table: "SenderApprovals");

            migrationBuilder.UpdateData(
                table: "BackupSettings",
                keyColumn: "Id",
                keyValue: 1,
                column: "NotifyRecipients",
                value: new List<string>());
        }
    }
}
