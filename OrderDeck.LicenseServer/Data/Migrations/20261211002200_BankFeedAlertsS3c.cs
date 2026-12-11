using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Banka havalesi onayı S3c (spec 2026-10-10 §14 "Gözlem"; S3c planı Karar 8): <c>BankFeedAlerts</c>, besleme bekçisinin
    /// (<c>bank-feed-watchdog</c>) kalıcı tekilleştirmesi. Birincil anahtar (<c>LicenseId</c>, <c>Reason</c>), <c>Reason</c>
    /// <c>nvarchar(16)</c> dize, <c>LastSentAt</c>; <c>Licenses</c>'a kaskad FK (KVKK silmesi lisansı silince satırlar gider).
    /// Kişisel veri yok.
    ///
    /// <para><b>Yalnız genişletir.</b> Deploy'un otomatik geri alması imajı döndürür, göçü döndürmez: önceki imaj tabloyu bilmez,
    /// okumaz, yazmaz. Var olan sütun ya da indeks değişmez; FK kurulurken <c>Licenses</c>'ta çok kısa bir şema kilidi olası.
    /// ONLINE yok (prod SQL Server Express). <c>Down</c> kullanılmaz.</para>
    /// </summary>
    public partial class BankFeedAlertsS3c : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BankFeedAlerts",
                columns: table => new
                {
                    LicenseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    LastSentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BankFeedAlerts", x => new { x.LicenseId, x.Reason });
                    table.ForeignKey(
                        name: "FK_BankFeedAlerts_Licenses_LicenseId",
                        column: x => x.LicenseId,
                        principalTable: "Licenses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BankFeedAlerts");
        }
    }
}
