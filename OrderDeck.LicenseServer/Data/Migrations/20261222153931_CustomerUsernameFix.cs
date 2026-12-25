using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Yanlış yazılmış adı düzelt (genişletme, spec 2026-12-22 §9, §13, §17). Takma ad, düzeltme kaydı ve kaydın
    /// gönderim listesi için üç yeni tablo ve indeksleri ekler; lisans, platform ve anahtar başına tek kaldırılmamış
    /// takma adı süzgeçli tekil indeks koyar. Veri doldurmaz, varsayılan değer koymaz, mevcut sütun ve indekslere
    /// dokunmaz; projeksiyonun yeni eşzamanlılık jetonu (<c>MergedIntoId</c>) şemaya yansımaz. Tablolar boş başlar.
    /// Deploy'un otomatik geri dönüşü göçü geri almaz; <c>Down</c> elle çalıştırılmaz.
    /// </summary>
    public partial class CustomerUsernameFix : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CustomerUsernameAliases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LicenseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Platform = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    IdentityKey = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Username = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    SourceCustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TargetCustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedByCustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedByOperatorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RemovedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RemovedByOperatorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ConflictSeenAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ConflictSubmissionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerUsernameAliases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CustomerUsernameAliases_Licenses_LicenseId",
                        column: x => x.LicenseId,
                        principalTable: "Licenses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CustomerUsernameFixRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LicenseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WrongCustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RealCustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ActorCustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ActorOperatorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Orders = table.Column<int>(type: "int", nullable: false),
                    Shipments = table.Column<int>(type: "int", nullable: false),
                    Links = table.Column<int>(type: "int", nullable: false),
                    BalanceTransactions = table.Column<int>(type: "int", nullable: false),
                    Balances = table.Column<int>(type: "int", nullable: false),
                    IbanMemories = table.Column<int>(type: "int", nullable: false),
                    PaymentMatches = table.Column<int>(type: "int", nullable: false),
                    WaConversations = table.Column<int>(type: "int", nullable: false),
                    Payments = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerUsernameFixRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CustomerUsernameFixRecords_Licenses_LicenseId",
                        column: x => x.LicenseId,
                        principalTable: "Licenses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CustomerUsernameFixSubmissions",
                columns: table => new
                {
                    FixRecordId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IntakeFormSubmissionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerUsernameFixSubmissions", x => new { x.FixRecordId, x.IntakeFormSubmissionId });
                    table.ForeignKey(
                        name: "FK_CustomerUsernameFixSubmissions_CustomerUsernameFixRecords_FixRecordId",
                        column: x => x.FixRecordId,
                        principalTable: "CustomerUsernameFixRecords",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CustomerUsernameAliases_LicenseId_TargetCustomerId",
                table: "CustomerUsernameAliases",
                columns: new[] { "LicenseId", "TargetCustomerId" });

            migrationBuilder.CreateIndex(
                name: "UX_CustomerUsernameAliases_Identity",
                table: "CustomerUsernameAliases",
                columns: new[] { "LicenseId", "Platform", "IdentityKey" },
                unique: true,
                filter: "[RemovedAt] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerUsernameFixRecords_LicenseId_RealCustomerId",
                table: "CustomerUsernameFixRecords",
                columns: new[] { "LicenseId", "RealCustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_CustomerUsernameFixRecords_LicenseId_WrongCustomerId",
                table: "CustomerUsernameFixRecords",
                columns: new[] { "LicenseId", "WrongCustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_CustomerUsernameFixSubmissions_IntakeFormSubmissionId",
                table: "CustomerUsernameFixSubmissions",
                column: "IntakeFormSubmissionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CustomerUsernameAliases");

            migrationBuilder.DropTable(
                name: "CustomerUsernameFixSubmissions");

            migrationBuilder.DropTable(
                name: "CustomerUsernameFixRecords");
        }
    }
}
