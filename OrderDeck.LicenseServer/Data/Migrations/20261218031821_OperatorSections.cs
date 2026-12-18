using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderDeck.LicenseServer.Data.Migrations
{
    /// <summary>
    /// Eleman bölüm maskesi (genişletme). İki boş bırakılabilir sütun ekler ve mevcut elemanları bugünkü
    /// erişimleriyle bir kez doldurur. Kutucukları açmaz (<c>OperatorSectionsEnabledAt</c> boş kalır), varsayılan
    /// değer koymaz: eski imajın sonradan eklediği satır null kalır ve erişim vermez. Deploy'un otomatik geri
    /// dönüşü göçü geri almaz; <c>Down</c> elle çalıştırılmaz.
    /// </summary>
    public partial class OperatorSections : Migration
    {
        /// <summary>
        /// Rolden ilk doldurma: yalnız null satır, birebir rol ('staff' 511, 'stock' 12, diğer 0), yalnız
        /// kutucukları açılmamış lisans. Aynı deyim <c>deploy/scripts/operator-sections-backfill.sql</c>'de
        /// tekrar için durur (yayın sırası 3); test ikisini karşılaştırır.
        /// </summary>
        public const string BackfillSql = """
            UPDATE o
            SET o.SectionMask = CASE
                    WHEN o.Role COLLATE Latin1_General_BIN2 = N'staff' AND DATALENGTH(o.Role) = DATALENGTH(N'staff') THEN 511
                    WHEN o.Role COLLATE Latin1_General_BIN2 = N'stock' AND DATALENGTH(o.Role) = DATALENGTH(N'stock') THEN 12
                    ELSE 0
                END
            FROM dbo.OperatorUsers AS o
            JOIN dbo.Licenses AS l WITH (READCOMMITTEDLOCK) ON l.Id = o.LicenseId
            WHERE o.SectionMask IS NULL
              AND l.OperatorSectionsEnabledAt IS NULL;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SectionMask",
                table: "OperatorUsers",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OperatorSectionsEnabledAt",
                table: "Licenses",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_OperatorUsers_SectionMask",
                table: "OperatorUsers",
                sql: "[SectionMask] IS NULL OR ([SectionMask] >= 0 AND [SectionMask] <= 511)");

            migrationBuilder.Sql(BackfillSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_OperatorUsers_SectionMask",
                table: "OperatorUsers");

            migrationBuilder.DropColumn(
                name: "SectionMask",
                table: "OperatorUsers");

            migrationBuilder.DropColumn(
                name: "OperatorSectionsEnabledAt",
                table: "Licenses");
        }
    }
}
