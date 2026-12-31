using System;
using System.Linq;
using System.Text.RegularExpressions;
using Dapper;
using FluentAssertions;
using FluentAssertions.Execution;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Göç 056: müşteri satırına şirket adına fatura bloğu (sekiz parça + tek damga <c>InvoiceChangedAt</c>) ve 045
/// tetikleyicilerinin bloğu kapsayacak biçimde yeniden kurulması (spec 2026-12-23 §8). Göçün KENDİSİNİ sınar
/// (<see cref="CustomerUnitStampsMigrationTests"/> deseni): 055 dünyası kurulup veri ekildikten sonra 056 gerçek
/// satırlar üstünde.
/// </summary>
public sealed class CustomerInvoiceBlockMigrationTests
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";

    /// <summary>045'in on iki birim damgası: blok değişince hiçbiri değişmez.</summary>
    private static readonly string[] OtherStampColumns =
    {
        "FullNameChangedAt", "DisplayNameChangedAt", "GroupIdChangedAt", "AddressChangedAt",
        "RecipientPaysChangedAt", "PhoneChangedAt", "EmailChangedAt", "TcknChangedAt",
        "WhatsAppConsentChangedAt", "SmsConsentChangedAt", "BlacklistChangedAt", "NotesChangedAt",
    };

    private static (InMemorySqlite Db, CustomerRepository Repo) Fresh()
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        return (db, new CustomerRepository(db));
    }

    private static long? InvoiceStamp(InMemorySqlite db, string id)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long?>("SELECT InvoiceChangedAt FROM Customer WHERE Id = @id", new { id });
    }

    private static long SyncSeqOf(InMemorySqlite db, string id)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>("SELECT SyncSeq FROM Customer WHERE Id = @id", new { id });
    }

    private static long?[] OtherStamps(InMemorySqlite db, string id)
    {
        using var c = db.Open();
        return OtherStampColumns
            .Select(col => c.ExecuteScalar<long?>($"SELECT {col} FROM Customer WHERE Id = @id", new { id }))
            .ToArray();
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static Customer Chat(string id, string username) => new(
        id, "tiktok", username, DisplayName: "takma", AvatarUrl: null,
        FirstSeenAt: 1, LastSeenAt: 1, IsBlacklisted: false, BlacklistReason: null, Notes: null,
        TotalLabelsPrinted: 0, TotalAmount: 0m, BlacklistedAt: null, Address: null, Phone: null);

    /// <summary>Ayrı fatura adresli tam blok, açık damga 42 ile (tetikleyici basmaz).</summary>
    private static void WriteFullBlock(InMemorySqlite db, string id)
    {
        using var c = db.Open();
        c.Execute(@"UPDATE Customer
                       SET InvoiceTitle = @title, InvoiceTaxNumber = @vkn, InvoiceTaxOffice = 'Kadıköy',
                           InvoiceEInvoiceDeclared = 0, InvoiceAddressSameAsShipping = 0,
                           InvoiceCity = 'İzmir', InvoiceDistrict = 'Konak', InvoiceAddress = 'Atatürk Cd. 1',
                           InvoiceChangedAt = 42
                     WHERE Id = @id", new { id, title = Title, vkn = TestVkn.NewValid() });
    }

    /// <summary>İki bayrağı NULL dolu blok (unvan, vergi no, daire), açık damga 42 ile (tetikleyici basmaz).</summary>
    private static void WriteBlockWithNullFlags(InMemorySqlite db, string id)
    {
        using var c = db.Open();
        c.Execute(@"UPDATE Customer
                       SET InvoiceTitle = @title, InvoiceTaxNumber = @vkn, InvoiceTaxOffice = 'Kadıköy',
                           InvoiceChangedAt = 42
                     WHERE Id = @id", new { id, title = Title, vkn = TestVkn.NewValid() });
    }

    /// <summary>İki bayrağı verilen ham sayılarla dolu blok (unvan, vergi no, daire), açık damga 42 ile (tetikleyici
    /// basmaz).</summary>
    private static void WriteBlockWithFlags(InMemorySqlite db, string id, long declared, long sameAsShipping)
    {
        using var c = db.Open();
        c.Execute(@"UPDATE Customer
                       SET InvoiceTitle = @title, InvoiceTaxNumber = @vkn, InvoiceTaxOffice = 'Kadıköy',
                           InvoiceEInvoiceDeclared = @declared, InvoiceAddressSameAsShipping = @sameAsShipping,
                           InvoiceChangedAt = 42
                     WHERE Id = @id", new { id, title = Title, vkn = TestVkn.NewValid(), declared, sameAsShipping });
    }

    [Fact]
    public void Goc_dokuz_kolonu_ekler_mevcut_satiri_damgalamaz()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(55)).Run();
        using var conn = db.Open();
        conn.Execute(@"INSERT INTO Customer (Id, Platform, Username, FullName, FirstSeenAt, LastSeenAt,
                           Address, City, District, Tckn, Notes)
                       VALUES ('old1', 'instagram', 'ornek_hesap', 'Örnek Müşteri', 1, 5,
                               'Atatürk Cd. 1', 'İzmir', 'Konak', @tckn, 'not')", new { tckn = TestTckn.NewValid() });
        var columns = SchemaDigest.Columns(conn);
        var before = SchemaDigest.Of(conn, columns);

        new MigrationRunner(db).Run();

        conn.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1").Should().Be(56);
        conn.Query<(string Name, string Type, long NotNull, string? Default)>(
                @"SELECT name, type, ""notnull"", dflt_value FROM pragma_table_info('Customer')
                   WHERE name LIKE 'Invoice%' ORDER BY cid")
            .Should().Equal(
                new (string, string, long, string?)[]
                {
                    ("InvoiceTitle", "TEXT", 0, null), ("InvoiceTaxNumber", "TEXT", 0, null),
                    ("InvoiceTaxOffice", "TEXT", 0, null), ("InvoiceEInvoiceDeclared", "INTEGER", 0, null),
                    ("InvoiceAddressSameAsShipping", "INTEGER", 0, null), ("InvoiceCity", "TEXT", 0, null),
                    ("InvoiceDistrict", "TEXT", 0, null), ("InvoiceAddress", "TEXT", 0, null),
                    ("InvoiceChangedAt", "INTEGER", 0, null),
                }, "dokuz nullable kolon, varsayılansız (genişletme)");
        conn.QuerySingle<int>(@"SELECT (InvoiceTitle IS NULL) + (InvoiceTaxNumber IS NULL) + (InvoiceTaxOffice IS NULL)
                                     + (InvoiceEInvoiceDeclared IS NULL) + (InvoiceAddressSameAsShipping IS NULL)
                                     + (InvoiceCity IS NULL) + (InvoiceDistrict IS NULL) + (InvoiceAddress IS NULL)
                                  FROM Customer WHERE Id = 'old1'")
            .Should().Be(8, "göç geri doldurmaz: TCKN ya da kargo adresi bloğa kopyalanmaz");
        conn.ExecuteScalar<long?>("SELECT InvoiceChangedAt FROM Customer WHERE Id = 'old1'")
            .Should().BeNull("göç damga UYDURMAZ");
        SchemaDigest.Of(conn, columns).Should().Be(before,
            "yalnız ekleyici: var olan kolonların içeriği (birim damgaları ve SyncSeq dahil) değişmez");
    }

    [Fact]
    public void Vergi_nolu_eklenen_satirin_blogu_damgalanir_bos_blok_damgalanmaz()
    {
        var (db, repo) = Fresh();
        using var _d = db;
        var before = NowMs();
        using (var c = db.Open())
        {
            c.Execute(@"INSERT INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt,
                            InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared, InvoiceAddressSameAsShipping)
                        VALUES ('dolu', 'instagram', 'ornek_hesap', 1, 1, @title, @vkn, 'Kadıköy', 0, 1)",
                new { title = Title, vkn = TestVkn.NewValid() });
            // Vergi nosu boş blok boştur: öbür parçaları dolu olsa da damgalanmaz.
            c.Execute(@"INSERT INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt,
                            InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared,
                            InvoiceAddressSameAsShipping, InvoiceCity)
                        VALUES ('bos', 'instagram', 'ornekhesap', 1, 1, @title, '   ', 'Kadıköy', 1, 0, 'İzmir')",
                new { title = Title });
        }
        repo.Insert(Chat("sohbet", $"izleyici-{Guid.NewGuid():N}"));
        var after = NowMs();

        InvoiceStamp(db, "dolu").Should().BeInRange(before - 1000, after + 1000);
        InvoiceStamp(db, "bos").Should().BeNull("vergi nosuz blok boştur — damgalansaydı kaldırma olarak yayılırdı");
        InvoiceStamp(db, "sohbet").Should().BeNull("bloksuz satır");
    }

    [Fact]
    public void Yalniz_blok_degisince_blok_damgalanir_ve_SyncSeq_ilerler()
    {
        var (db, repo) = Fresh();
        using var _d = db;
        repo.Insert(Chat("c1", "ornek_hesap") with { Address = "Kargo Sk. 3", City = "Ankara", District = "Çankaya" });
        WriteFullBlock(db, "c1");
        var others = OtherStamps(db, "c1");
        var seq = SyncSeqOf(db, "c1");
        var before = NowMs();

        using (var c = db.Open())
            c.Execute("UPDATE Customer SET InvoiceTaxOffice = 'Beşiktaş' WHERE Id = 'c1'");

        InvoiceStamp(db, "c1").Should().BeInRange(before - 1000, NowMs() + 1000);
        OtherStamps(db, "c1").Should().Equal(others, "yalnız blok birimi değişti");
        SyncSeqOf(db, "c1").Should().BeGreaterThan(seq, "yalnız bloğu değişen satır da sunucuya gider (spec §8)");

        // Bloğun her parçası tek başına, iki yazımla. (1) Değeri değiştirmek: parça Customer_stamp_invoice_au'nun
        // "UPDATE OF" listesinde ve WHEN'inde, damgalanır. Bu yazımda SyncSeq'in ilerlemesi Customer_syncseq_au'nun
        // listesini KANITLAMAZ: damga tetikleyicisinin iç UPDATE'i InvoiceChangedAt'i yazar, o da listede. (2) Parçayı
        // kendi değeriyle yazmak (SET x = x) damga tetikleyicisini atlatır: değer aynı, WHEN tutmaz, InvoiceChangedAt
        // yazılmaz. SyncSeq yine ilerliyorsa bunu yalnız Customer_syncseq_au'nun "UPDATE OF" listesi açıklar.
        var parts = new (string Column, object Value)[]
        {
            ("InvoiceTitle", "Örnek Tekstil 2 Ltd. Şti."), ("InvoiceTaxNumber", TestVkn.NewValid()),
            ("InvoiceTaxOffice", "Beşiktaş"), ("InvoiceEInvoiceDeclared", 1), ("InvoiceAddressSameAsShipping", 1),
            ("InvoiceCity", "Ankara"), ("InvoiceDistrict", "Çankaya"), ("InvoiceAddress", "Kızılay Mh. 2"),
        };
        foreach (var (column, value) in parts)
        {
            var id = $"p-{column}";
            repo.Insert(Chat(id, $"izleyici-{Guid.NewGuid():N}"));
            WriteFullBlock(db, id);
            var partSeq = SyncSeqOf(db, id);

            using (var c = db.Open())
                c.Execute($"UPDATE Customer SET {column} = @value WHERE Id = @id", new { id, value });

            InvoiceStamp(db, id).Should().BeGreaterThan(42, $"{column} bloğun parçası");
            SyncSeqOf(db, id).Should().BeGreaterThan(partSeq, $"{column} değişince satır gönderilir");

            var stamp = InvoiceStamp(db, id);
            var sameValueSeq = SyncSeqOf(db, id);
            using (var c = db.Open())
                c.Execute($"UPDATE Customer SET {column} = {column} WHERE Id = @id", new { id });

            InvoiceStamp(db, id).Should().Be(stamp, $"{column} kendi değeriyle yazıldı: düzenleme değil, damga yazılmaz");
            SyncSeqOf(db, id).Should().BeGreaterThan(sameValueSeq,
                $"{column} Customer_syncseq_au'nun \"UPDATE OF\" listesinde (damga yazılmadan ilerlemeyi yalnız liste açıklar)");
        }

        // Yalnız damgası ilerleyen blok da gönderilir (değer aynı, form daha yeni).
        var stampSeq = SyncSeqOf(db, "c1");
        using (var c = db.Open())
            c.Execute("UPDATE Customer SET InvoiceChangedAt = InvoiceChangedAt + 1 WHERE Id = 'c1'");
        SyncSeqOf(db, "c1").Should().BeGreaterThan(stampSeq, "damga da gönderim sayacının listesinde");
    }

    [Fact]
    public void Bosu_bosla_degistirmek_blogu_damgalamaz()
    {
        // Vergi nosu iki yanda da boşken blok boştur: parçaların boştan boşa ya da boştan doluya geçişi düzenleme
        // değil. Damgalansaydı taze damgalı boş blok kaldırma olarak öbür bilgisayarlara yayılırdı. NULL → 0 beyan ve
        // NULL → 1 "aynı adres" etkisiz yazım örneğidir: bayrağın okunan değeri değişmez, "değişti" ölçütü zaten tutmaz.
        // Son iki satır bayrağı okunan değerden farklıya geçirir: "değişti" ölçütü tutar, satır yalnız vergi no kapısı
        // yüzünden damgasız kalır. Satırlar tek kapsamda denetlenir: kapı kalkarsa düşen her satır ayrı görünür.
        var (db, repo) = Fresh();
        using var _d = db;
        var transitions = new[]
        {
            "InvoiceTitle = ''", "InvoiceTitle = 'x'", "InvoiceEInvoiceDeclared = 0",
            "InvoiceAddressSameAsShipping = 1", "InvoiceTaxNumber = '   '",
            "InvoiceEInvoiceDeclared = 1", "InvoiceAddressSameAsShipping = 0",
        };
        using (new AssertionScope())
        {
            foreach (var set in transitions)
            {
                var id = $"t-{Array.IndexOf(transitions, set)}";
                repo.Insert(Chat(id, $"izleyici-{Guid.NewGuid():N}"));

                using (var c = db.Open())
                    c.Execute($"UPDATE Customer SET {set} WHERE Id = @id", new { id });

                InvoiceStamp(db, id).Should().BeNull($"{set}: vergi no NULL iken blok boştur");
            }
        }

        // Ön koşulun kanıtı: tetikleyici canlı. Vergi nosu gelince blok damgalanır; dolu → boş gerçek bir silmedir.
        using (var c = db.Open())
            c.Execute("UPDATE Customer SET InvoiceTaxNumber = @vkn WHERE Id = 't-1'", new { vkn = TestVkn.NewValid() });
        var filled = InvoiceStamp(db, "t-1");
        filled.Should().NotBeNull();
        using (var c = db.Open())
            c.Execute("UPDATE Customer SET InvoiceTaxNumber = '' WHERE Id = 't-1'");
        InvoiceStamp(db, "t-1").Should().BeGreaterThan(filled!.Value, "dolu → boş gerçek bir düzenleme");
    }

    [Fact]
    public void Dolu_blokta_NULL_bayragi_varsayilan_degerle_yazmak_damgalamaz()
    {
        // Bayraklar FromColumns'un okumasıyla karşılaştırılır: NULL beyan "hayır" (0), NULL "aynı adres" "evet" (1)
        // okunur. NULL → 0 ve NULL → 1 okunan bloğu değiştirmez; taze "şimdi" damgası basılsaydı son yazan kazanır
        // kuralıyla öbür bilgisayarın gerçek düzenlemesini yenebilirdi.
        var (db, repo) = Fresh();
        using var _d = db;
        repo.Insert(Chat("c1", "ornek_hesap"));
        WriteBlockWithNullFlags(db, "c1");
        var block = repo.GetById("c1")!.Invoice;
        block.Should().NotBeNull();

        using (var c = db.Open())
            c.Execute("UPDATE Customer SET InvoiceEInvoiceDeclared = 0, InvoiceAddressSameAsShipping = 1 WHERE Id = 'c1'");

        repo.GetById("c1")!.Invoice.Should().Be(block, "iki hâl de aynı blok okunur");
        InvoiceStamp(db, "c1").Should().Be(42, "aynı okunan bloğa taze damga basılmaz");
    }

    [Fact]
    public void Dolu_blokta_NULL_bayraktan_okunandan_farkli_degere_gecis_damgalanir()
    {
        // Ölçüt körleşmedi: NULL beyan → 1 ve NULL "aynı adres" → 0 okunan bloğu değiştirir, gerçek düzenlemedir.
        var (db, repo) = Fresh();
        using var _d = db;
        foreach (var (id, set) in new[]
                 {
                     ("beyan", "InvoiceEInvoiceDeclared = 1"), ("adres", "InvoiceAddressSameAsShipping = 0"),
                 })
        {
            repo.Insert(Chat(id, $"izleyici-{Guid.NewGuid():N}"));
            WriteBlockWithNullFlags(db, id);
            var block = repo.GetById(id)!.Invoice;
            var before = NowMs();

            using (var c = db.Open())
                c.Execute($"UPDATE Customer SET {set} WHERE Id = @id", new { id });

            repo.GetById(id)!.Invoice.Should().NotBe(block, $"{set}: okunan blok değişti");
            InvoiceStamp(db, id).Should().BeInRange(before - 1000, NowMs() + 1000, $"{set} gerçek bir düzenleme");
        }
    }

    [Fact]
    public void Dolu_blokta_bayragi_ayni_dogruluk_degerli_baska_sayiyla_yazmak_damgalamaz()
    {
        // Masaüstü bayrağı doğruluk değeriyle okur (CustomerRepository.Flag: value != 0): ham SQL'in yazdığı 2, 1 ile
        // aynı bloğu okutur. Ölçüt sayıları karşılaştırsaydı aynı okunan bloğa taze damga basılırdı (NULL → varsayılan
        // kuralının aynısı).
        var (db, repo) = Fresh();
        using var _d = db;
        foreach (var (id, set) in new[]
                 {
                     ("beyan", "InvoiceEInvoiceDeclared = 2"), ("adres", "InvoiceAddressSameAsShipping = 2"),
                 })
        {
            repo.Insert(Chat(id, $"izleyici-{Guid.NewGuid():N}"));
            WriteBlockWithFlags(db, id, declared: 1, sameAsShipping: 1);
            var block = repo.GetById(id)!.Invoice;
            block.Should().NotBeNull();

            using (var c = db.Open())
                c.Execute($"UPDATE Customer SET {set} WHERE Id = @id", new { id });

            repo.GetById(id)!.Invoice.Should().Be(block, $"{set}: 1 ile aynı doğruluk değeri, aynı blok okunur");
            InvoiceStamp(db, id).Should().Be(42, $"{set}: aynı okunan bloğa taze damga basılmaz");
        }
    }

    [Fact]
    public void Dolu_blokta_bayragin_dogruluk_degerini_degistirmek_damgalanir()
    {
        // Ölçüt körleşmedi: beyan 0 → 1 ve "aynı adres" 1 → 0 okunan bloğu değiştirir, gerçek düzenlemedir.
        var (db, repo) = Fresh();
        using var _d = db;
        foreach (var (id, set) in new[]
                 {
                     ("beyan", "InvoiceEInvoiceDeclared = 1"), ("adres", "InvoiceAddressSameAsShipping = 0"),
                 })
        {
            repo.Insert(Chat(id, $"izleyici-{Guid.NewGuid():N}"));
            WriteBlockWithFlags(db, id, declared: 0, sameAsShipping: 1);
            var block = repo.GetById(id)!.Invoice;
            var before = NowMs();

            using (var c = db.Open())
                c.Execute($"UPDATE Customer SET {set} WHERE Id = @id", new { id });

            repo.GetById(id)!.Invoice.Should().NotBe(block, $"{set}: okunan blok değişti");
            InvoiceStamp(db, id).Should().BeInRange(before - 1000, NowMs() + 1000, $"{set} gerçek bir düzenleme");
        }
    }

    [Fact]
    public void Ileri_damgali_blokta_duzenleme_damgayi_bir_ilerletir()
    {
        // Saati ileri bir bilgisayardan inmiş blok damgası yerelde dururken yapılan düzenleme onu YENMELİ (045'in "+1"i):
        // "şimdi" basılsaydı gördüğü damganın gerisinde, eski damga basılsaydı onunla berabere kalır; düzenleme yenemezdi.
        var (db, repo) = Fresh();
        using var _d = db;
        repo.Insert(Chat("c1", "ornek_hesap"));
        var future = NowMs() + 86_400_000;
        using (var c = db.Open())
            c.Execute(@"UPDATE Customer
                           SET InvoiceTitle = @title, InvoiceTaxNumber = @vkn, InvoiceTaxOffice = 'Kadıköy',
                               InvoiceEInvoiceDeclared = 0, InvoiceAddressSameAsShipping = 1, InvoiceChangedAt = @future
                         WHERE Id = 'c1'", new { title = Title, vkn = TestVkn.NewValid(), future });
        InvoiceStamp(db, "c1").Should().Be(future, "açık damga ezilmez");

        using (var c = db.Open())
            c.Execute("UPDATE Customer SET InvoiceTaxOffice = 'Beşiktaş' WHERE Id = 'c1'");

        InvoiceStamp(db, "c1").Should().Be(future + 1);
    }

    [Fact]
    public void Acikca_yazilan_blok_damgasi_ezilmez()
    {
        var (db, repo) = Fresh();
        using var _d = db;
        repo.Insert(Chat("c1", "ornek_hesap"));
        using (var c = db.Open())
        {
            // Formun yazımı: blok formun damgasıyla (SubmittedAt), tetikleyici "şimdi" basmaz.
            c.Execute(@"UPDATE Customer
                           SET InvoiceTitle = @title, InvoiceTaxNumber = @vkn, InvoiceTaxOffice = 'Kadıköy',
                               InvoiceEInvoiceDeclared = 1, InvoiceAddressSameAsShipping = 1, InvoiceChangedAt = 42
                         WHERE Id = 'c1'", new { title = Title, vkn = TestVkn.NewValid() });
            // Eklemede açık damga da kalır.
            c.Execute(@"INSERT INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt,
                            InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceChangedAt)
                        VALUES ('c2', 'instagram', 'ornekhesap', 1, 1, @title, @vkn, 'Kadıköy', 77)",
                new { title = Title, vkn = TestVkn.NewValid() });
        }

        InvoiceStamp(db, "c1").Should().Be(42);
        InvoiceStamp(db, "c2").Should().Be(77);

        // Kaldırma: sekiz parça boş + açık, daha yeni damga (damgalı boş blok).
        using (var c = db.Open())
            c.Execute(@"UPDATE Customer
                           SET InvoiceTitle = NULL, InvoiceTaxNumber = NULL, InvoiceTaxOffice = NULL,
                               InvoiceEInvoiceDeclared = NULL, InvoiceAddressSameAsShipping = NULL,
                               InvoiceCity = NULL, InvoiceDistrict = NULL, InvoiceAddress = NULL, InvoiceChangedAt = 99
                         WHERE Id = 'c1'");
        InvoiceStamp(db, "c1").Should().Be(99);
    }

    [Fact]
    public void Kilit_altinda_blok_yazimi_damgalamaz_ve_SyncSeq_ilerletmez()
    {
        var (db, repo) = Fresh();
        using var _d = db;
        repo.Insert(Chat("c1", "ornek_hesap"));
        var seq = SyncSeqOf(db, "c1");

        using (var scope = SyncApplyScope.Begin(db))
        {
            scope.Execute(@"UPDATE Customer
                               SET InvoiceTitle = @title, InvoiceTaxNumber = @vkn, InvoiceTaxOffice = 'Kadıköy',
                                   InvoiceEInvoiceDeclared = 0, InvoiceAddressSameAsShipping = 1
                             WHERE Id = 'c1'", new { title = Title, vkn = TestVkn.NewValid() });
            scope.Execute(@"INSERT INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt,
                                InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice)
                            VALUES ('s1', 'instagram', 'ornekhesap', 1, 1, @title, @vkn, 'Kadıköy')",
                new { title = Title, vkn = TestVkn.NewValid() });
            scope.Commit();
        }

        InvoiceStamp(db, "c1").Should().BeNull("sunucudan inen ya da taze bilgisayarın doldurduğu blok düzenleme değil");
        InvoiceStamp(db, "s1").Should().BeNull();
        SyncSeqOf(db, "c1").Should().Be(seq, "sunucudan inen blok yankı olarak geri gönderilmez");
        using var conn = db.Open();
        conn.ExecuteScalar<int>("SELECT COUNT(*) FROM SyncApplyGuard").Should().Be(0);
    }

    [Fact]
    public void Goc_yalniz_yerlesik_SQL_kullanir()
    {
        // Önceki sürüm (uygulama fonksiyonlarını kaydetmeyen ikili) şema 56'da çalışmalı: tetikleyici bir uygulama
        // fonksiyonu çağırsaydı o sürümde Customer'a bütün yazımlar düşerdi.
        var appFunction = new Regex(@"\bod_[a-z_]+\s*\(", RegexOptions.IgnoreCase);
        var script = EmbeddedMigrationScripts.UpTo(56).Single(s => s.Version == 56).Sql;
        appFunction.IsMatch(script).Should().BeFalse("056 metni uygulama fonksiyonu çağırmaz");

        var (db, _) = Fresh();
        using var _d = db;
        using var conn = db.Open();
        conn.Query<string>(@"SELECT sql FROM sqlite_master WHERE type = 'trigger'
                              AND name IN ('Customer_stamp_ai', 'Customer_stamp_invoice_au', 'Customer_syncseq_au')")
            .Should().HaveCount(3)
            .And.OnlyContain(sql => !appFunction.IsMatch(sql), "yeniden kurulan tetikleyiciler yalnız yerleşik SQL");
    }
}
