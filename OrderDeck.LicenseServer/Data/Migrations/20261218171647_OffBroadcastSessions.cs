using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Yayın dışı satış günü ve açılış damgası (genişletme, D02). İki boş bırakılabilir sütun ve süzgeçli tekil indeks
    /// ekler; veri doldurmaz, varsayılan değer koymaz, mevcut indekslere dokunmaz. Mevcut yayınlar ve eski imajın
    /// sonradan yazdığı satırlar günsüz kalır, lisanslar kapalı kalır. İndeks yalnız günü dolu satırlarda lisans ve gün
    /// başına bir oturum ister. Deploy'un otomatik geri dönüşü göçü geri almaz; <c>Down</c> elle çalıştırılmaz.
    /// </summary>
    public partial class OffBroadcastSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "OffBroadcastDay",
                table: "StreamSessions",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OffBroadcastSalesEnabledAt",
                table: "Licenses",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_StreamSessions_LicenseId_OffBroadcastDay",
                table: "StreamSessions",
                columns: new[] { "LicenseId", "OffBroadcastDay" },
                unique: true,
                filter: "[OffBroadcastDay] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StreamSessions_LicenseId_OffBroadcastDay",
                table: "StreamSessions");

            migrationBuilder.DropColumn(
                name: "OffBroadcastDay",
                table: "StreamSessions");

            migrationBuilder.DropColumn(
                name: "OffBroadcastSalesEnabledAt",
                table: "Licenses");
        }
    }
}
