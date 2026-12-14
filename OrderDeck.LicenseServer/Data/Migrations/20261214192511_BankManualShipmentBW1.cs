using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>Elle gir adaylarının ödeme isteği geçmişi için lisans ve sipariş indeksi.</summary>
    public partial class BankManualShipmentBW1 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_PaymentRequestRecordOrders_LicenseId_OrderId",
                table: "PaymentRequestRecordOrders",
                columns: new[] { "LicenseId", "OrderId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PaymentRequestRecordOrders_LicenseId_OrderId",
                table: "PaymentRequestRecordOrders");
        }
    }
}
