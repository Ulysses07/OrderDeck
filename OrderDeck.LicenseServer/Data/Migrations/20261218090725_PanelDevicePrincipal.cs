using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Panel bildirim cihazının doğrulanmış oturuma bağı (genişletme, Y18). Üç boş bırakılabilir sütun ekler; veri
    /// doldurmaz, varsayılan değer koymaz. Mevcut satırlar ve eski imajın sonradan yazdığı satırlar pasif kalır
    /// (üçü de null): kimin kaydettiği bilinmediği için yeniden kayıt olmadan hiçbir oturuma bağlanmaz. Filtreli
    /// tekil indeks yalnız etkin satırlarda adres başına bir bağ ister; pasif eski kopyalar onu engellemez. Deploy'un
    /// otomatik geri dönüşü göçü geri almaz; <c>Down</c> elle çalıştırılmaz.
    /// </summary>
    public partial class PanelDevicePrincipal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "BindingId",
                table: "PushDevices",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OperatorId",
                table: "PushDevices",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RegisteredAsOwner",
                table: "PushDevices",
                type: "bit",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PushDevices_PushToken_Bound",
                table: "PushDevices",
                column: "PushToken",
                unique: true,
                filter: "[RegisteredAsOwner] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PushDevices_Principal",
                table: "PushDevices",
                sql: "([RegisteredAsOwner] IS NULL AND [OperatorId] IS NULL AND [BindingId] IS NULL) OR ([RegisteredAsOwner] IS NOT NULL AND [RegisteredAsOwner] = 1 AND [OperatorId] IS NULL) OR ([RegisteredAsOwner] IS NOT NULL AND [RegisteredAsOwner] = 0 AND [OperatorId] IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PushDevices_PushToken_Bound",
                table: "PushDevices");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PushDevices_Principal",
                table: "PushDevices");

            migrationBuilder.DropColumn(
                name: "BindingId",
                table: "PushDevices");

            migrationBuilder.DropColumn(
                name: "OperatorId",
                table: "PushDevices");

            migrationBuilder.DropColumn(
                name: "RegisteredAsOwner",
                table: "PushDevices");
        }
    }
}
