using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Banka havalesi onayı S3d (spec 2026-10-10 §4.6.2-3, §14): <c>PaymentShipmentStepOrders.Excluded</c>
    /// (<c>bit NOT NULL DEFAULT 0</c>), kartta aday olup seçilmeyen donmuş satırın işareti; onu yazan ve okuyan S3d'dir
    /// (<c>decide</c>, koşucu ve bağ devri).
    ///
    /// <para><b>Yalnız genişletir.</b> Deploy'un otomatik geri alması imajı döndürür, göçü döndürmez: S3b imajı sütunu bilmez,
    /// INSERT'ini kalıcı DB varsayılanı karşılar, okuması sütunları adıyla seçer. Var olan satırlar 0 alır, geri doldurma yok.
    /// Tablo prod'da boştur (merge öncesi sorgu 1): kısa bir Sch-M kilidi; ONLINE yok (prod SQL Server Express). <c>Down</c>
    /// kullanılmaz.</para>
    /// </summary>
    public partial class BankShippingStepsS3d : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Excluded",
                table: "PaymentShipmentStepOrders",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Excluded",
                table: "PaymentShipmentStepOrders");
        }
    }
}
