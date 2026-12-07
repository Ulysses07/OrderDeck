using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Banka havalesi onayı S3b (spec 2026-10-10 §2.5, §14; S3b planı Karar 20): dar IBAN tekili
    /// <c>IX_CustomerIbanMemories_LicenseId_IbanHash</c> düşer, bir IBAN birden çok müşteriye bağlanabilir. Tekil olan S2a'nın geniş
    /// indeksidir (<c>LicenseId, IbanHash, WpfCustomerId</c>): aynı müşteriye ikinci bağ yine 2601 alır.
    /// <c>PaymentExpectationAllocations.ReversedAt</c> eşzamanlılık jetonu olur; şema işlemi yoktur, yalnız model anlık görüntüsü
    /// değişir.
    ///
    /// <para><b>Genişletme değil gevşetme.</b> Deploy'un otomatik geri alması imajı döndürür, göçü döndürmez: S3b'den dönülen S3a
    /// imajı çok bağa hazırdır (S2a planı Karar 1: kişi düzeyi okuyucu özetin bütün bağlarını kişiye toplar). Tekilleştirme yok
    /// (dar indeks dururken çift oluşamazdı); bağlara ve onları öğreten kararlara dokunulmaz. ONLINE yok (prod SQL Server Express):
    /// <c>DROP INDEX</c> kısa bir Sch-M kilidi alır. <c>Down</c> kullanılmaz.</para>
    /// </summary>
    public partial class BankSharedIbanS3b : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CustomerIbanMemories_LicenseId_IbanHash",
                table: "CustomerIbanMemories");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_CustomerIbanMemories_LicenseId_IbanHash",
                table: "CustomerIbanMemories",
                columns: new[] { "LicenseId", "IbanHash" },
                unique: true);
        }
    }
}
