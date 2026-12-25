using System;
using Dapper;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Göç 056'nın geri dönüş KVKK savunması (<c>Customer_purge_invoice_au</c>; plan 2026-12-23 Görev 6 adım 4a). Önceki sürüm
/// şema 56'da çalışır (koşucusu şema sürümünü aşmayan göçlerini atlar) ve fatura bloğunu bilmez: KVKK silmesinin boşaltma
/// listesinde blok yoktur, blok silinen satırda kalırdı. Tetikleyici <c>PurgedAt</c> yazılınca aynı satırın sekiz blok
/// parçasını boşaltır. Burada sahadaki son sürümün (v0.9.15) <c>PurgedAt</c> yazan ve kişisel veriyi boşaltan bütün
/// Customer SQL'leri (<see cref="V0915"/>) dolu bloklu satırda, o sürümdeki bağlamlarıyla koşulur. v0.9.15 bağlantıya
/// bugünküyle aynı uygulama fonksiyonlarını kaydeder (<c>SqliteSearchFunctions</c> o etiketten beri değişmedi): test
/// bağlantısı eski ikilinin bağlantısının yerine geçer. Bu sürümün silme yolları bloğu aynı UPDATE'te boşaltır, orada
/// tetikleyicinin koşulu tutmaz: bunu tetikleyici düşürülmüş veritabanında
/// <see cref="CustomerIntakeInvoiceTests.KVKK_bosaltmasi_fatura_blogunu_bosaltir"/> ve <see cref="KvkkScrubParityTests"/> sınar.
/// </summary>
public sealed class CustomerInvoiceBlockMigrationRollbackTests
{
    private const string Platform = "instagram";
    private const string Username = "ornek_hesap";
    private const long Stamp = 42;
    private const long PurgedAtUnix = 5000;

    /// <summary>Bloğun sekiz değer kolonu (damga ayrı).</summary>
    private static readonly string[] BlockColumns =
    {
        "InvoiceTitle", "InvoiceTaxNumber", "InvoiceTaxOffice", "InvoiceEInvoiceDeclared",
        "InvoiceAddressSameAsShipping", "InvoiceCity", "InvoiceDistrict", "InvoiceAddress",
    };

    [Theory]
    [InlineData(nameof(V0915.ScrubIfTombstoned))]
    [InlineData(nameof(V0915.ScrubAsPurged))]
    [InlineData(nameof(V0915.ScrubPersonalData))]
    [InlineData(nameof(V0915.RecordPurge))]
    public void Onceki_surumun_KVKK_silmesi_sema_56da_fatura_blogunu_bosaltir(string path)
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var id = Guid.NewGuid().ToString("N");
        using (var c = db.Open())
        {
            c.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1").Should().Be(56);
            // Bu sürümün yazdığı dolu blok (ayrı fatura adresi, beyanlı), damgası açık.
            c.Execute(@"INSERT INTO Customer (Id, Platform, Username, DisplayName, FullName, Phone, FirstSeenAt, LastSeenAt,
                            InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared,
                            InvoiceAddressSameAsShipping, InvoiceCity, InvoiceDistrict, InvoiceAddress, InvoiceChangedAt)
                        VALUES (@id, @Platform, @Username, @Username, 'Örnek Müşteri', @phone, 1, 1,
                                'Örnek Tekstil Ltd. Şti.', @vkn, 'Kadıköy', 1, 0,
                                'İzmir', 'Konak', 'Atatürk Cd. 1', @Stamp)",
                new { id, Platform, Username, phone = TestPhone.NewE164(), vkn = TestVkn.NewValid(), Stamp });
            if (path == nameof(V0915.ScrubIfTombstoned))
                c.Execute("INSERT INTO CustomerPurgeTombstone (Platform, Username, PurgedAt) VALUES (@Platform, @Username, @PurgedAtUnix)",
                    new { Platform, Username, PurgedAtUnix });
        }

        // v0.9.15'teki bağlamları: satış taslağının silinmiş asıl kaydı (EnsureSalesDraft), akıştan inen KVKK kararı
        // (RecordPurge) ve var olan satırda mezar taşı boşaltması (yalnız yerel taşımada, RekeyCore; öbür çağrıları yeni
        // açılan, bloksuz satırda) kilit altında; ScrubPersonalData kendi bağlantısında.
        var guarded = path != nameof(V0915.ScrubPersonalData);
        var scrubbed = path switch
        {
            nameof(V0915.ScrubIfTombstoned) => Run(db, guarded, V0915.ScrubIfTombstoned, new { id }),
            nameof(V0915.ScrubAsPurged) => Run(db, guarded, V0915.ScrubAsPurged, new { id, purgedAt = PurgedAtUnix }),
            nameof(V0915.ScrubPersonalData) => Run(db, guarded, V0915.ScrubPersonalData, new { id, now = PurgedAtUnix }),
            nameof(V0915.RecordPurge) => Run(db, guarded, V0915.RecordPurge, new
            {
                platform = Platform, spelling = Username, purgedAtUnix = PurgedAtUnix,
                key = CustomerIdentity.KeyOrNull(Username),
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(path)),
        };

        scrubbed.Should().Be(1, $"ön koşul: {path} satırı boşalttı");
        using var conn = db.Open();
        conn.QuerySingle<(string DisplayName, string? FullName, string? Phone, long? PurgedAt)>(
                "SELECT DisplayName, FullName, Phone, PurgedAt FROM Customer WHERE Id = @id", new { id })
            .Should().Be(("[Silindi]", (string?)null, (string?)null, (long?)PurgedAtUnix),
                "ön koşul: önceki sürümün boşaltması şema 56'da da çalışır");
        foreach (var column in BlockColumns)
            conn.ExecuteScalar<object?>($"SELECT {column} FROM Customer WHERE Id = @id", new { id })
                .Should().BeNull($"{path}: {column} kişisel veri gibi işlenir, bloğu bilmeyen sürümün silmesi de boşaltır");
        var stamp = conn.ExecuteScalar<long?>("SELECT InvoiceChangedAt FROM Customer WHERE Id = @id", new { id });
        if (guarded)
            stamp.Should().Be(Stamp, $"{path}: tetikleyici damgaya dokunmaz; kilit altında damga tetikleyicisi de çalışmaz");
        else
            stamp.Should().NotBeNull($"{path}: damga boşaltılmaz, öbür birimlerin damgaları gibi kalır");
    }

    /// <summary>v0.9.15 metnini kilit altında (<see cref="SyncApplyScope"/>) ya da kendi bağlantısında koşar. Dönen:
    /// güncellenen satır sayısı.</summary>
    private static int Run(InMemorySqlite db, bool guarded, string sql, object param)
    {
        if (!guarded)
        {
            using var c = db.Open();
            return c.Execute(sql, param);
        }

        using var scope = SyncApplyScope.Begin(db);
        var rows = scope.Execute(sql, param);
        scope.Commit();
        return rows;
    }

    /// <summary>v0.9.15'in <c>PurgedAt</c> yazan ve kişisel veriyi boşaltan Customer SQL'leri, BİREBİR (<c>git show
    /// v0.9.15:OrderDeck.Core/Storage/Repositories/CustomerRepository.cs</c>: <c>ScrubAssignments</c>,
    /// <c>ScrubIfTombstonedSql</c>, <c>ScrubAsPurgedSql</c>, <c>ScrubPersonalData</c>, <c>RecordPurge</c>; Id çözümü
    /// <c>CustomerIdSql.Resolve</c>'un o etiketteki şablonu). O sürümde kişisel veriyi boşaltan başka Customer SQL'i yok:
    /// <c>ScrubAssignments</c>'ın dört kullanımı da <c>PurgedAt</c>'i aynı UPDATE'te yazar. Sahadaki son sürüm değişirse
    /// metinler o sürümden yenilenir.</summary>
    private static class V0915
    {
        private const string ScrubAssignments = @"
        DisplayName     = '[Silindi]',
        FullName        = NULL,
        Address         = NULL,
        City            = NULL,
        District        = NULL,
        Phone           = NULL,
        Email           = NULL,
        Tckn            = NULL,
        AvatarUrl       = NULL,
        WhatsAppConsent = 0,
        SmsConsent      = 0";

        public const string ScrubIfTombstoned = @"
        UPDATE Customer
        SET " + ScrubAssignments + @",
            PurgedAt = COALESCE(PurgedAt, (
                SELECT MIN(t.PurgedAt) FROM CustomerPurgeTombstone t
                WHERE t.Platform = Customer.Platform
                  AND (t.Username = Customer.Username OR t.IdentityKey = Customer.IdentityKey)))
        WHERE Id = @id
          AND EXISTS (
                SELECT 1 FROM CustomerPurgeTombstone t
                WHERE t.Platform = Customer.Platform
                  AND (t.Username = Customer.Username OR t.IdentityKey = Customer.IdentityKey))";

        public const string ScrubAsPurged = @"
        UPDATE Customer
        SET " + ScrubAssignments + @",
            PurgedAt = COALESCE(PurgedAt, @purgedAt)
        WHERE Id = @id";

        /// <summary><c>CustomerIdSql.Resolve("@id")</c>: şablon v0.9.15'teki, parametre <c>ScrubPersonalData</c>'nınki.</summary>
        private const string IdParameter = "@id";

        private const string ResolvedId = $@"COALESCE((
            WITH RECURSIVE hop(Id, Depth) AS (
                SELECT ToId, 1 FROM CustomerRedirect WHERE FromId = {IdParameter}
                UNION ALL
                SELECT r.ToId, hop.Depth + 1
                  FROM CustomerRedirect r JOIN hop ON r.FromId = hop.Id
                 WHERE hop.Depth < 8)
            SELECT Id FROM hop ORDER BY Depth DESC LIMIT 1), {IdParameter})";

        public const string ScrubPersonalData =
            "UPDATE Customer SET " + ScrubAssignments + @",
                  PurgedAt        = COALESCE(PurgedAt, @now)
              WHERE Id = " + ResolvedId;

        public const string RecordPurge =
                "UPDATE Customer SET " + ScrubAssignments + @",
                      PurgedAt        = COALESCE(PurgedAt, @purgedAtUnix)
                  WHERE Platform = @platform
                    AND (Username = @spelling COLLATE NOCASE OR IdentityKey = @key)";
    }
}
