using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// İade paketi, bekleyen değişim notu ve iptalde stok sınıfı (genişletme, iade planı 2026-12-16 G10). Orders,
    /// Licenses ve Activations'a boş bırakılabilir sütunlar, Orders ile CustomerBalanceTransactions'a lisans sınırlı
    /// bağlar için (LicenseId, Id) tekil kısıtı, iki yeni tablo ve indeksleri ekler; veri doldurmaz, varsayılan değer
    /// koymaz, mevcut sütun ve indekslere dokunmaz. Eski siparişler sınıfsız ve iadesiz, lisanslar kapalı, cihazlar
    /// sürüm kanıtsız kalır. Deploy'un otomatik geri dönüşü göçü geri almaz; <c>Down</c> elle çalıştırılmaz.
    /// </summary>
    public partial class OrderReturns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RefundDamaged",
                table: "Orders",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReturnBatchId",
                table: "Orders",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReturnEligibleAmount",
                table: "Orders",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "ReturnedAs",
                table: "Orders",
                type: "tinyint",
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "StockCancellation",
                table: "Orders",
                type: "tinyint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StockCancellationEnabledAt",
                table: "Licenses",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SalesSyncQueueEmpty",
                table: "Activations",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OrderReturnsVersionAt",
                table: "Activations",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_Orders_LicenseId_Id",
                table: "Orders",
                columns: new[] { "LicenseId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_CustomerBalanceTransactions_LicenseId_Id",
                table: "CustomerBalanceTransactions",
                columns: new[] { "LicenseId", "Id" });

            migrationBuilder.CreateTable(
                name: "OrderUndoReceipts",
                columns: table => new
                {
                    LicenseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReplicaId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OperationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SyncVersion = table.Column<int>(type: "int", nullable: false),
                    CancelAccepted = table.Column<bool>(type: "bit", nullable: false),
                    IgnoredJson = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderUndoReceipts", x => new { x.LicenseId, x.OrderId, x.ReplicaId, x.OperationId });
                    table.ForeignKey(
                        name: "FK_OrderUndoReceipts_Orders_LicenseId_OrderId",
                        columns: x => new { x.LicenseId, x.OrderId },
                        principalTable: "Orders",
                        principalColumns: new[] { "LicenseId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReturnBatches",
                columns: table => new
                {
                    LicenseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WpfCustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OperatorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    OurFault = table.Column<bool>(type: "bit", nullable: false),
                    ShippingFee = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    SettingsVersion = table.Column<int>(type: "int", nullable: false),
                    Original = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    ReturnFee = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    Credit = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    StockDelta = table.Column<int>(type: "int", nullable: false),
                    WasteZeroCount = table.Column<int>(type: "int", nullable: false),
                    WasteMinusOneCount = table.Column<int>(type: "int", nullable: false),
                    CreditTransactionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    MessageText = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    TemplateName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    TemplateLanguageCode = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    TemplateParams = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    SenderAccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SenderWabaId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    SenderPhoneNumberId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    MessageStatus = table.Column<byte>(type: "tinyint", nullable: true),
                    MessageClaimId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    MessageClaimExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    MessageSendStartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ProviderMessageId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    MessageVersion = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReturnBatches", x => new { x.LicenseId, x.Id });
                    table.ForeignKey(
                        name: "FK_ReturnBatches_CustomerBalanceTransactions_LicenseId_CreditTransactionId",
                        columns: x => new { x.LicenseId, x.CreditTransactionId },
                        principalTable: "CustomerBalanceTransactions",
                        principalColumns: new[] { "LicenseId", "Id" });
                    table.ForeignKey(
                        name: "FK_ReturnBatches_Licenses_LicenseId",
                        column: x => x.LicenseId,
                        principalTable: "Licenses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PendingExchanges",
                columns: table => new
                {
                    LicenseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SourceOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WpfCustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductVariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Size = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: true),
                    Color = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Status = table.Column<byte>(type: "tinyint", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ClosedByOperatorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendingExchanges", x => new { x.LicenseId, x.Id });
                    table.ForeignKey(
                        name: "FK_PendingExchanges_Licenses_LicenseId",
                        column: x => x.LicenseId,
                        principalTable: "Licenses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PendingExchanges_Orders_LicenseId_SourceOrderId",
                        columns: x => new { x.LicenseId, x.SourceOrderId },
                        principalTable: "Orders",
                        principalColumns: new[] { "LicenseId", "Id" });
                    table.ForeignKey(
                        name: "FK_PendingExchanges_ReturnBatches_LicenseId_BatchId",
                        columns: x => new { x.LicenseId, x.BatchId },
                        principalTable: "ReturnBatches",
                        principalColumns: new[] { "LicenseId", "Id" });
                });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_LicenseId_ReturnBatchId",
                table: "Orders",
                columns: new[] { "LicenseId", "ReturnBatchId" },
                filter: "[ReturnBatchId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PendingExchanges_LicenseId_BatchId",
                table: "PendingExchanges",
                columns: new[] { "LicenseId", "BatchId" });

            migrationBuilder.CreateIndex(
                name: "IX_PendingExchanges_LicenseId_SourceOrderId",
                table: "PendingExchanges",
                columns: new[] { "LicenseId", "SourceOrderId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PendingExchanges_Open_LicenseId_CreatedAt_Id",
                table: "PendingExchanges",
                columns: new[] { "LicenseId", "CreatedAt", "Id" },
                filter: "[Status] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_PendingExchanges_Open_LicenseId_ProductId_ProductVariantId",
                table: "PendingExchanges",
                columns: new[] { "LicenseId", "ProductId", "ProductVariantId" },
                filter: "[Status] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_ReturnBatches_LicenseId_CreditTransactionId",
                table: "ReturnBatches",
                columns: new[] { "LicenseId", "CreditTransactionId" },
                unique: true,
                filter: "[CreditTransactionId] IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_Orders_ReturnBatches_LicenseId_ReturnBatchId",
                table: "Orders",
                columns: new[] { "LicenseId", "ReturnBatchId" },
                principalTable: "ReturnBatches",
                principalColumns: new[] { "LicenseId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Orders_ReturnBatches_LicenseId_ReturnBatchId",
                table: "Orders");

            migrationBuilder.DropTable(
                name: "OrderUndoReceipts");

            migrationBuilder.DropTable(
                name: "PendingExchanges");

            migrationBuilder.DropTable(
                name: "ReturnBatches");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_Orders_LicenseId_Id",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_LicenseId_ReturnBatchId",
                table: "Orders");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_CustomerBalanceTransactions_LicenseId_Id",
                table: "CustomerBalanceTransactions");

            migrationBuilder.DropColumn(
                name: "RefundDamaged",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ReturnBatchId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ReturnEligibleAmount",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ReturnedAs",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "StockCancellation",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "StockCancellationEnabledAt",
                table: "Licenses");

            migrationBuilder.DropColumn(
                name: "SalesSyncQueueEmpty",
                table: "Activations");

            migrationBuilder.DropColumn(
                name: "OrderReturnsVersionAt",
                table: "Activations");
        }
    }
}
