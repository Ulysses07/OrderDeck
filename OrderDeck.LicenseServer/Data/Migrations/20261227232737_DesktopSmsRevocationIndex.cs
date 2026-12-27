using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Masaüstünden bildirilen SMS reddinin tekrar anahtarı: <c>IysConsentEvents</c>'e
    /// <c>(LicenseId, SourceId)</c> üstünde, yalnız <c>SourceTable = 'DesktopSmsRevocation'</c>
    /// satırlarını kapsayan filtreli tekil indeks (genişletme). Mevcut satırların hiçbiri filtreye
    /// girmez — o değeri bu sürüme kadar yazan yol yoktu; veri doldurmaz, mevcut sütun ve
    /// indekslere dokunmaz. Eski imaj indeksi görmez (o değeri yazmaz), bu yüzden deploy'un
    /// otomatik geri dönüşü güvenli; <c>Down</c> elle çalıştırılmaz.
    /// </summary>
    public partial class DesktopSmsRevocationIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_IysConsentEvents_DesktopSmsRevocation",
                table: "IysConsentEvents",
                columns: new[] { "LicenseId", "SourceId" },
                unique: true,
                filter: "[SourceTable] = N'DesktopSmsRevocation'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_IysConsentEvents_DesktopSmsRevocation",
                table: "IysConsentEvents");
        }
    }
}
