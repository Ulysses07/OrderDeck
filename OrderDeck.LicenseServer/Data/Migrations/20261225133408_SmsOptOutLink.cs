using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <inheritdoc />
    public partial class SmsOptOutLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SenderHeader",
                table: "SmsCampaigns",
                type: "nvarchar(11)",
                maxLength: 11,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OptOutCode",
                table: "SmsCampaignRecipients",
                type: "nvarchar(8)",
                maxLength: 8,
                nullable: true,
                collation: "Latin1_General_100_BIN2");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OptedOutAt",
                table: "SmsCampaignRecipients",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SmsCampaignRecipients_OptOutCode",
                table: "SmsCampaignRecipients",
                column: "OptOutCode",
                unique: true,
                filter: "[OptOutCode] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SmsCampaignRecipients_OptOutCode",
                table: "SmsCampaignRecipients");

            migrationBuilder.DropColumn(
                name: "SenderHeader",
                table: "SmsCampaigns");

            migrationBuilder.DropColumn(
                name: "OptOutCode",
                table: "SmsCampaignRecipients");

            migrationBuilder.DropColumn(
                name: "OptedOutAt",
                table: "SmsCampaignRecipients");
        }
    }
}
