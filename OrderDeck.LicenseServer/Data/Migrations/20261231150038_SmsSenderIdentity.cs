using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <inheritdoc />
    public partial class SmsSenderIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "NatureLabel",
                table: "SmsCampaigns",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SenderBrandCode",
                table: "SmsCampaigns",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SenderIdentityLine",
                table: "SmsCampaigns",
                type: "nvarchar(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SmsSenderIdentities",
                columns: table => new
                {
                    NetgsmAccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    MersisNo = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    FullName = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    Vkn = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    TcknProtected = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    ContactPhone = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    BrandCode = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SmsSenderIdentities", x => x.NetgsmAccountId);
                    table.CheckConstraint("CK_SmsSenderIdentities_Kind", "([Kind] = N'Tacir' AND [MersisNo] IS NOT NULL) OR ([Kind] = N'Esnaf' AND [FullName] IS NOT NULL AND ([Vkn] IS NOT NULL OR [TcknProtected] IS NOT NULL))");
                    table.ForeignKey(
                        name: "FK_SmsSenderIdentities_NetgsmAccounts_NetgsmAccountId",
                        column: x => x.NetgsmAccountId,
                        principalTable: "NetgsmAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SmsSenderIdentities");

            migrationBuilder.DropColumn(
                name: "NatureLabel",
                table: "SmsCampaigns");

            migrationBuilder.DropColumn(
                name: "SenderBrandCode",
                table: "SmsCampaigns");

            migrationBuilder.DropColumn(
                name: "SenderIdentityLine",
                table: "SmsCampaigns");
        }
    }
}
