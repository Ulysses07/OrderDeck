using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Banka havalesi onayı S3a (spec 2026-10-10 §4.6.1-2, §14): istekteki fiyat (<c>PaymentRequestRecordOrders.PriceAtRequest</c>)
    /// ve kargo değerleri (<c>PaymentRequestRecords</c>'ın <c>ShippingThresholdAtRequest</c>, <c>ShippingFeeAtRequest</c>,
    /// <c>RecipientPaysAtRequest</c>), dördü de NULL; <c>PaymentShipmentStepOrders.RecordId</c> NULL'a izin verir (boşu S3d yazar).
    ///
    /// <para><b>Yalnız genişletir.</b> Deploy'un otomatik geri alması imajı döndürür, göçü döndürmez: S2b imajı yeni sütunları
    /// vermez (NULL kalır) ve adım siparişini okumaz. Geri doldurma yok: S3a öncesi kayıtta değer bilinemez. Tek
    /// <c>AlterColumn</c> prod'da boş tabloda ve indekste olmayan sütunda koşar; ONLINE yok (prod SQL Server Express).
    /// <c>Down</c> kullanılmaz.</para>
    /// </summary>
    public partial class BankExpectationsS3a : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "RecordId",
                table: "PaymentShipmentStepOrders",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AddColumn<bool>(
                name: "RecipientPaysAtRequest",
                table: "PaymentRequestRecords",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ShippingFeeAtRequest",
                table: "PaymentRequestRecords",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ShippingThresholdAtRequest",
                table: "PaymentRequestRecords",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PriceAtRequest",
                table: "PaymentRequestRecordOrders",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RecipientPaysAtRequest",
                table: "PaymentRequestRecords");

            migrationBuilder.DropColumn(
                name: "ShippingFeeAtRequest",
                table: "PaymentRequestRecords");

            migrationBuilder.DropColumn(
                name: "ShippingThresholdAtRequest",
                table: "PaymentRequestRecords");

            migrationBuilder.DropColumn(
                name: "PriceAtRequest",
                table: "PaymentRequestRecordOrders");

            migrationBuilder.AlterColumn<Guid>(
                name: "RecordId",
                table: "PaymentShipmentStepOrders",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);
        }
    }
}
