using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddProductTargetBarcodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProductTargetBarcodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LicenseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SellerAxisName = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false, collation: "Latin1_General_100_BIN2"),
                    SellerAxisValue = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: true),
                    SellerAxisValueNorm = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Barcode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductTargetBarcodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProductTargetBarcodes_Products_ProductId",
                        column: x => x.ProductId,
                        principalTable: "Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProductTargetBarcodes_LicenseId_Barcode",
                table: "ProductTargetBarcodes",
                columns: new[] { "LicenseId", "Barcode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProductTargetBarcodes_ProductId_SellerAxisName_SellerAxisValueNorm",
                table: "ProductTargetBarcodes",
                columns: new[] { "ProductId", "SellerAxisName", "SellerAxisValueNorm" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProductTargetBarcodes");
        }
    }
}
