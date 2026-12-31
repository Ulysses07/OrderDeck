using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Müşteri projeksiyonunda fatura bloğu (genişletme, şirket adına fatura spec 2026-12-23 §9). WpfCustomerProjections'a
    /// tek damgalı yeni senkron biriminin dokuz boş bırakılabilir sütununu ekler: unvan, şifreli vergi no (TcknProtector;
    /// şifreli metin kırpılmaz), vergi dairesi, e-fatura beyanı, "kargo adresiyle aynı", fatura ili, ilçesi, adresi ve bloğun
    /// damgası. Veri doldurmaz, varsayılan değer koymaz, mevcut sütun ve indekslere dokunmaz; mevcut müşteriler bloksuz ve
    /// damgasız kalır, eski imaj yeni sütunları yok sayar. Deploy'un otomatik geri dönüşü göçü geri almaz; <c>Down</c> elle
    /// çalıştırılmaz.
    /// </summary>
    public partial class CustomerInvoiceBlock : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InvoiceAddress",
                table: "WpfCustomerProjections",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "InvoiceAddressSameAsShipping",
                table: "WpfCustomerProjections",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "InvoiceChangedAt",
                table: "WpfCustomerProjections",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceCity",
                table: "WpfCustomerProjections",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceDistrict",
                table: "WpfCustomerProjections",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "InvoiceEInvoiceDeclared",
                table: "WpfCustomerProjections",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceTaxNumberProtected",
                table: "WpfCustomerProjections",
                type: "nvarchar(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceTaxOffice",
                table: "WpfCustomerProjections",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceTitle",
                table: "WpfCustomerProjections",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InvoiceAddress",
                table: "WpfCustomerProjections");

            migrationBuilder.DropColumn(
                name: "InvoiceAddressSameAsShipping",
                table: "WpfCustomerProjections");

            migrationBuilder.DropColumn(
                name: "InvoiceChangedAt",
                table: "WpfCustomerProjections");

            migrationBuilder.DropColumn(
                name: "InvoiceCity",
                table: "WpfCustomerProjections");

            migrationBuilder.DropColumn(
                name: "InvoiceDistrict",
                table: "WpfCustomerProjections");

            migrationBuilder.DropColumn(
                name: "InvoiceEInvoiceDeclared",
                table: "WpfCustomerProjections");

            migrationBuilder.DropColumn(
                name: "InvoiceTaxNumberProtected",
                table: "WpfCustomerProjections");

            migrationBuilder.DropColumn(
                name: "InvoiceTaxOffice",
                table: "WpfCustomerProjections");

            migrationBuilder.DropColumn(
                name: "InvoiceTitle",
                table: "WpfCustomerProjections");
        }
    }
}
