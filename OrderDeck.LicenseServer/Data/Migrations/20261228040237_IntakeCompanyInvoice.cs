using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Şirket adına fatura (genişletme, spec 2026-12-23 §7). IntakeFormSubmissions'a fatura bloğunun sekiz boş
    /// bırakılabilir sütununu ekler: unvan, şifreli vergi no (TcknProtector; şifreli metin kırpılmaz), vergi dairesi,
    /// e-fatura beyanı, "kargo adresiyle aynı", fatura ili, ilçesi ve adresi. Veri doldurmaz, varsayılan değer koymaz,
    /// mevcut sütun ve indekslere dokunmaz; eski gönderimler faturasız kalır, eski imaj yeni sütunları yok sayar. Deploy'un
    /// otomatik geri dönüşü göçü geri almaz; <c>Down</c> elle çalıştırılmaz.
    /// </summary>
    public partial class IntakeCompanyInvoice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InvoiceAddress",
                table: "IntakeFormSubmissions",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "InvoiceAddressSameAsShipping",
                table: "IntakeFormSubmissions",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceCity",
                table: "IntakeFormSubmissions",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceDistrict",
                table: "IntakeFormSubmissions",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "InvoiceEInvoiceDeclared",
                table: "IntakeFormSubmissions",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceTaxNumberProtected",
                table: "IntakeFormSubmissions",
                type: "nvarchar(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceTaxOffice",
                table: "IntakeFormSubmissions",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceTitle",
                table: "IntakeFormSubmissions",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InvoiceAddress",
                table: "IntakeFormSubmissions");

            migrationBuilder.DropColumn(
                name: "InvoiceAddressSameAsShipping",
                table: "IntakeFormSubmissions");

            migrationBuilder.DropColumn(
                name: "InvoiceCity",
                table: "IntakeFormSubmissions");

            migrationBuilder.DropColumn(
                name: "InvoiceDistrict",
                table: "IntakeFormSubmissions");

            migrationBuilder.DropColumn(
                name: "InvoiceEInvoiceDeclared",
                table: "IntakeFormSubmissions");

            migrationBuilder.DropColumn(
                name: "InvoiceTaxNumberProtected",
                table: "IntakeFormSubmissions");

            migrationBuilder.DropColumn(
                name: "InvoiceTaxOffice",
                table: "IntakeFormSubmissions");

            migrationBuilder.DropColumn(
                name: "InvoiceTitle",
                table: "IntakeFormSubmissions");
        }
    }
}
