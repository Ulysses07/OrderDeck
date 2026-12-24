using Dapper;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Dönem raporu sorgusu (muhasebe Excel'ini besleyen kaynak). Fatura tutarını
/// doğrudan etkilediği için sınırlar ve hariç tutma kuralları tek tek test edilir.
/// </summary>
public class LabelRepositoryPeriodTests
{
    private const long From = 1_000;   // dönem başı (dahil)
    private const long To = 2_000;     // dönem sonu (hariç)

    private static (InMemorySqlite Db, LabelRepository Labels, CustomerRepository Customers) Fx()
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        new SessionRepository(db).Insert(
            new StreamSession("s1", null, 100, null, new[] { "instagram" }, null));
        return (db, new LabelRepository(db), new CustomerRepository(db));
    }

    private static Customer Cust(
        string id, string platform = "instagram", string username = "@a",
        string? fullName = null, string? phone = null, string? address = null,
        string? groupId = null, string? tckn = null, long lastSeenAt = 100,
        string? city = null, string? district = null, string? displayName = null) =>
        new(id, platform, username, DisplayName: displayName, AvatarUrl: null,
            FirstSeenAt: 100, LastSeenAt: lastSeenAt, IsBlacklisted: false,
            BlacklistReason: null, Notes: null, TotalLabelsPrinted: 0, TotalAmount: 0m,
            BlacklistedAt: null, Address: address, Phone: phone,
            GroupId: groupId, Tckn: tckn, FullName: fullName,
            City: city, District: district);

    private static Label Lbl(
        string id, string customerId, decimal price, long? printedAt,
        string platform = "instagram", bool shippingFee = false,
        bool tentative = false) =>
        new(id, "s1", customerId, platform, "@a", "ürün", "KOD", price,
            AddedAt: 500, PrintedAt: printedAt,
            IsTentativeBackup: tentative, IsShippingFee: shippingFee);

    [Fact]
    public void Period_includes_only_labels_printed_inside_the_range()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        customers.Insert(Cust("c1"));

        labels.Insert(Lbl("before", "c1", 10m, printedAt: From - 1));
        labels.Insert(Lbl("start", "c1", 20m, printedAt: From));       // alt sınır DAHİL
        labels.Insert(Lbl("inside", "c1", 30m, printedAt: 1_500));
        labels.Insert(Lbl("end", "c1", 40m, printedAt: To));           // üst sınır HARİÇ
        labels.Insert(Lbl("after", "c1", 50m, printedAt: To + 1));

        var rows = labels.GetPeriodAccountRows(From, To);

        rows.Should().ContainSingle();
        rows[0].OrderCount.Should().Be(2);
        rows[0].TotalAmount.Should().Be(50m);
    }

    [Fact]
    public void Period_excludes_unprinted_cancelled_and_tentative_labels()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        customers.Insert(Cust("c1"));

        labels.Insert(Lbl("ok", "c1", 100m, printedAt: 1_500));
        labels.Insert(Lbl("unprinted", "c1", 100m, printedAt: null));
        labels.Insert(Lbl("tentative", "c1", 100m, printedAt: 1_500, tentative: true));
        // Insert CancelledAt yazmaz — iptal ayrı UPDATE ile yapılır.
        labels.Insert(Lbl("cancelled", "c1", 100m, printedAt: 1_500));
        labels.MarkCancelled(new[] { "cancelled" }, 1_600, "müşteri vazgeçti");

        var rows = labels.GetPeriodAccountRows(From, To);

        rows.Should().ContainSingle();
        rows[0].OrderCount.Should().Be(1);
        rows[0].TotalAmount.Should().Be(100m);
    }

    [Fact]
    public void Period_includes_shipping_fee_rows_in_the_total()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        customers.Insert(Cust("c1"));

        labels.Insert(Lbl("urun", "c1", 100m, printedAt: 1_500));
        labels.Insert(Lbl("kargo", "c1", 25m, printedAt: 1_500, shippingFee: true));

        var rows = labels.GetPeriodAccountRows(From, To);

        rows[0].TotalAmount.Should().Be(125m);
    }

    [Fact]
    public void Period_carries_invoice_fields_from_the_customer_row()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        var telefon = TestPhone.NewE164();
        var tckn = TestTckn.NewValid();
        customers.Insert(Cust("c1", fullName: "Örnek Müşteri", phone: telefon,
            address: "Moda Cad. 5", tckn: tckn,
            city: "İstanbul", district: "Kadıköy"));
        labels.Insert(Lbl("l1", "c1", 100m, printedAt: 1_500));

        var row = labels.GetPeriodAccountRows(From, To).Single();

        row.FullName.Should().Be("Örnek Müşteri");
        row.Phone.Should().Be(telefon);
        row.Address.Should().Be("Moda Cad. 5");
        row.Tckn.Should().Be(tckn);
        // e-Fatura şablonu il/ilçeyi ayrı sütunda istiyor.
        row.City.Should().Be("İstanbul");
        row.District.Should().Be("Kadıköy");
    }

    [Fact]
    public void Period_returns_one_row_per_platform_account()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        customers.Insert(Cust("c1", platform: "instagram", groupId: "g1"));
        customers.Insert(Cust("c2", platform: "youtube", username: "UCxx", groupId: "g1"));

        labels.Insert(Lbl("l1", "c1", 100m, printedAt: 1_500, platform: "instagram"));
        labels.Insert(Lbl("l2", "c2", 200m, printedAt: 1_500, platform: "youtube"));

        var rows = labels.GetPeriodAccountRows(From, To);

        rows.Should().HaveCount(2);
        rows.Select(r => r.GroupId).Should().AllBe("g1");
    }

    [Fact]
    public void Period_splits_the_same_account_into_one_row_per_day()
    {
        // Fatura günlük kesildiği için sorgu gün bazında gruplamalı.
        // Saatler öğle vaktine ayarlı: yerel/UTC farkı gün sınırını kaydırmasın.
        const long day1Noon = 1_782_511_200;  // 2026-07-07 12:00 UTC
        const long day1Late = day1Noon + 3600;
        const long day2Noon = day1Noon + 86_400;

        var (db, labels, customers) = Fx();
        using var _ = db;
        customers.Insert(Cust("c1"));

        labels.Insert(Lbl("a", "c1", 100m, printedAt: day1Noon));
        labels.Insert(Lbl("b", "c1", 50m, printedAt: day1Late));
        labels.Insert(Lbl("c", "c1", 70m, printedAt: day2Noon));

        var rows = labels.GetPeriodAccountRows(day1Noon, day2Noon + 3600);

        rows.Should().HaveCount(2);
        rows.Select(r => r.Day).Distinct().Should().HaveCount(2);

        var first = rows.Single(r => r.TotalAmount == 150m);
        first.OrderCount.Should().Be(2);
        first.LastPrintedAt.Should().Be(day1Late);   // fatura saati günün son etiketi
    }

    [Fact]
    public void Period_is_empty_when_nothing_printed_in_range()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        customers.Insert(Cust("c1"));
        labels.Insert(Lbl("l1", "c1", 100m, printedAt: To + 500));

        labels.GetPeriodAccountRows(From, To).Should().BeEmpty();
    }

    // Plan 2026-12-18 W02: "son yayın" okuyucuları yayın dışı günü dışarıda bırakır, dönem raporu bırakmaz — basılmış
    // yayın dışı satış da faturalanır. Sorgu oturuma bakmaz; bu test o kuralın korunduğunu sınar.
    [Fact]
    public void DonemRaporu_YayinDisiSatisiSayar()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        customers.Insert(Cust("c1"));
        new SessionRepository(db).Insert(
            new StreamSession("yd", "Yayın dışı satışlar — 18.12", 900, 2_900, System.Array.Empty<string>(), null));

        labels.Insert(Lbl("yayin", "c1", 100m, printedAt: 1_500));
        labels.Insert(Lbl("yayin-disi", "c1", 40m, printedAt: 1_600) with { SessionId = "yd" });
        labels.Insert(Lbl("yayin-disi-basilmamis", "c1", 70m, printedAt: null) with { SessionId = "yd" });
        using (var c = db.Open())
            c.Execute(
                @"UPDATE StreamSession SET Origin = 'remote', Authority = 'server', ReleasedAt = 950,
                         OffBroadcastDay = '2026-12-18'
                  WHERE Id = 'yd'");

        var row = labels.GetPeriodAccountRows(From, To).Single();

        row.OrderCount.Should().Be(2, "basılmış yayın dışı satış dönemde sayılır, basılmamış sayılmaz");
        row.TotalAmount.Should().Be(140m);
    }

    // ---- Şirket adına fatura adayları (spec 2026-12-23 §8; plan Görev 11) ----
    // Dönemde alışverişi olan satırların kişilerinin (ham GroupId eşitliği ya da grupsuz satırın kendisi) silinmemiş BÜTÜN
    // satırları, dönemde etiketi olmayanlar dahil; blok, damga (unix ms) ve Ad Soyad'la.

    private const string Title = "Örnek Tekstil Ltd. Şti.";

    // Blok damgaları (unix ms). Yalnız sıra önemli.
    private static readonly long T1 = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly long T2 = T1 + 3_600_000;

    private static InvoiceBlock Company() => new(
        Title, TestVkn.NewValid(), "Kadıköy", EInvoiceDeclared: false, AddressSameAsShipping: true,
        City: null, District: null, Address: null);

    /// <summary>Bloğu yazar sözleşmesinin değerleriyle (<see cref="InvoiceBlock.ColumnsOf"/>) ve açık damgayla yazar.</summary>
    private static void SetInvoice(InMemorySqlite db, string id, InvoiceBlock block, long changedAt)
    {
        var v = InvoiceBlock.ColumnsOf(block);
        using var c = db.Open();
        c.Execute(
            @"UPDATE Customer SET
                InvoiceTitle = @Title, InvoiceTaxNumber = @TaxNumber, InvoiceTaxOffice = @TaxOffice,
                InvoiceEInvoiceDeclared = @EInvoiceDeclared, InvoiceAddressSameAsShipping = @AddressSameAsShipping,
                InvoiceCity = @City, InvoiceDistrict = @District, InvoiceAddress = @Address,
                InvoiceChangedAt = @changedAt
              WHERE Id = @id",
            new
            {
                id, changedAt, v.Title, v.TaxNumber, v.TaxOffice, v.EInvoiceDeclared, v.AddressSameAsShipping,
                v.City, v.District, v.Address,
            });
    }

    [Fact]
    public void Fatura_adaylari_donemde_alisverisi_olmayan_grup_uyesini_okur()
    {
        // Form Instagram'dan (blok, Ad Soyad, kargo adresi ve e-posta o satırda, Görev 7'nin yazarı); alışveriş aynı
        // gruptaki adsız, adressiz ve e-postasız TikTok hesabından. Instagram satırının dönemde etiketi yok.
        const string email = "ornek@example.com";
        var (db, labels, customers) = Fx();
        using var _ = db;
        var block = Company();
        var group = customers.UpsertPersonFromIntake(
            new[] { ("instagram", "ornek_hesap", (string?)null) }, "Örnek Müşteri", "Moda Cad. 5", phone: null,
            email: email, tckn: null, whatsAppConsent: false, smsConsent: false, nowUnix: 1_000, formId: Guid.NewGuid(),
            submittedAtMs: T1, city: "İstanbul", district: "Kadıköy", invoice: block);
        var ig = customers.FindByPlatformAndUsername("instagram", "ornek_hesap")!.Id;
        customers.Insert(Cust("tt", platform: "tiktok", username: "ornekhesap", groupId: group));
        labels.Insert(Lbl("l1", "tt", 100m, printedAt: 1_500, platform: "tiktok"));

        var candidates = labels.GetPeriodInvoiceCandidates(From, To);

        candidates.Should().BeEquivalentTo(new[]
        {
            new InvoiceBlockCandidate(ig, group, block, T1, "Örnek Müşteri", "Moda Cad. 5", "İstanbul", "Kadıköy", email),
            new InvoiceBlockCandidate("tt", group, Block: null, ChangedAt: null),
        });
        PeriodReportBuilder.InvoicesByPerson(candidates)[group]
            .Should().Be(new PersonInvoice(block, "Örnek Müşteri", "Moda Cad. 5", "İstanbul", "Kadıköy", email));

        // Ekranın okuması aynı iki sonucu tek görüntüden verir.
        var source = labels.GetPeriodReportSource(From, To);
        source.Candidates.Should().BeEquivalentTo(candidates);
        source.Rows.Should().BeEquivalentTo(labels.GetPeriodAccountRows(From, To)).And.ContainSingle();
    }

    [Fact]
    public void Fatura_adaylari_silinmis_satiri_ve_baska_kisiyi_okumaz()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        // Kişi g1: blok "ig"de. "yt" daha yeni damgalı ama silinmiş (KVKK): değerleri boşalır, damgası kalır; aday
        // verilseydi o damga kaldırma okunur, canlı blok gizlenirdi. Silinmiş satırın dönemde alışverişi de var.
        customers.Insert(Cust("ig", platform: "instagram", username: "ornek_hesap", groupId: "g1",
            fullName: "Örnek Müşteri"));
        customers.Insert(Cust("tt", platform: "tiktok", username: "ornekhesap", groupId: "g1"));
        customers.Insert(Cust("yt", platform: "youtube", username: "ornekkanal", groupId: "g1"));
        var block = Company();
        SetInvoice(db, "ig", block, T1);
        SetInvoice(db, "yt", Company(), T2);
        using (var conn = db.Open())
            conn.Execute("UPDATE Customer SET PurgedAt = 1700 WHERE Id = 'yt'");
        labels.Insert(Lbl("l-tt", "tt", 100m, printedAt: 1_500, platform: "tiktok"));
        labels.Insert(Lbl("l-yt", "yt", 50m, printedAt: 1_500, platform: "youtube"));

        // Başka kişiler, hepsi bloklu: dönemde alışverişi yok (dönem dışı, iptal, onaylanmamış yedek) ya da hiç etiketi yok.
        customers.Insert(Cust("b1", username: "deneme_bir", groupId: "g2"));
        customers.Insert(Cust("b2", username: "deneme_iki", groupId: "g2"));
        customers.Insert(Cust("c1", username: "deneme_uc"));
        customers.Insert(Cust("d1", username: "deneme_dort"));
        customers.Insert(Cust("e1", username: "deneme_bes"));
        foreach (var id in new[] { "b1", "b2", "c1", "d1", "e1" })
            SetInvoice(db, id, Company(), T1);
        labels.Insert(Lbl("l-b1", "b1", 100m, printedAt: To));               // üst sınır hariç
        labels.Insert(Lbl("l-c1", "c1", 100m, printedAt: 1_500));
        labels.MarkCancelled(new[] { "l-c1" }, 1_600, "müşteri vazgeçti");
        labels.Insert(Lbl("l-d1", "d1", 100m, printedAt: 1_500, tentative: true));

        var candidates = labels.GetPeriodInvoiceCandidates(From, To);

        candidates.Select(c => c.CustomerId).Should().BeEquivalentTo(new[] { "ig", "tt" });
        PeriodReportBuilder.InvoicesByPerson(candidates)["g1"].Block.Should().Be(block);
        // Silinmiş satırın alışverişi dönem satırlarında kalır (tutar); aday değildir.
        labels.GetPeriodAccountRows(From, To).Select(r => r.CustomerId).Should().BeEquivalentTo(new[] { "tt", "yt" });
    }

    // ── Emekli kopya (göç 055, bütün dal düzeltmesi madde 71; W7D inceleme R1) ──
    // Bekleyen yönlendirmeli kopyanın yerel kullanıcı adı "<ad>#<Id>" olur (CustomerSyncRepository.UpsertPending). Bu ad yalnız
    // yerel bir işarettir: rapor satırı özgün adı taşır (CustomerIdentity.UnretiredUsernameOf). Kişi anahtarı GroupId/CustomerId'dir,
    // addan etkilenmez.

    private const long SyncNow = 1_791_000_000;

    /// <summary>Kopyanın yönlendirmesi asıl kayıttan önce iner (asıl kayıt yerelde yok): yönlendirme bekletilir, kopyanın yerel
    /// kimliği emekliye ayrılır — üretimdeki yol.</summary>
    private static void Retire(InMemorySqlite db, string customerId)
    {
        new CustomerSyncRepository(db).ApplyFeedRedirect(customerId, Guid.NewGuid().ToString("N"), pushWatermark: long.MaxValue,
            nowUnix: SyncNow).Should().Be(FeedApplyResult.Ignored, "ön koşul: asıl kayıt yerelde yok, yönlendirme bekletilir");
        using var c = db.Open();
        c.ExecuteScalar<string>("SELECT Username FROM Customer WHERE Id = @customerId", new { customerId })
            .Should().EndWith(CustomerIdentity.RetiredSeparator + customerId, "ön koşul: yerel kimlik emekli");
    }

    [Fact]
    public void DonemRaporu_EmekliYouTubeKopyasindaKanalKimligiYerineTaniticiyiBasar()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        var channel = "UC" + Guid.NewGuid().ToString("N")[..22];
        var copy = Guid.NewGuid().ToString("N");
        customers.Insert(Cust(copy, platform: "youtube", username: channel, displayName: "@ornekhesap"));
        labels.Insert(Lbl("l1", copy, 100m, printedAt: 1_500, platform: "youtube"));
        Retire(db, copy);

        var row = labels.GetPeriodAccountRows(From, To).Single();
        var person = PeriodReportBuilder.Build(new[] { row }).Single();

        row.Username.Should().Be(channel, "rapor satırı özgün adı (kanal kimliği) taşır, emekli adı değil");
        person.PersonKey.Should().Be(copy, "kişi anahtarı CustomerId: addan etkilenmez");
        person.Accounts.Should().Be("youtube/@ornekhesap",
            "\"Platform / Kullanıcı\" sütununa kanal kimliğinin tamamı ve \"#<Id>\" değil, görünen @tanıtıcı yazılır");
    }

    [Fact]
    public void DonemRaporu_EmekliInstagramKopyasininAdiniDiyezsizBasar()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        var copy = Guid.NewGuid().ToString("N");
        customers.Insert(Cust(copy, username: "ornek_hesap"));
        labels.Insert(Lbl("l1", copy, 100m, printedAt: 1_500));
        Retire(db, copy);

        var row = labels.GetPeriodAccountRows(From, To).Single();
        var person = PeriodReportBuilder.Build(new[] { row }).Single();

        row.Username.Should().Be("ornek_hesap");
        person.Accounts.Should().Be("instagram/ornek_hesap");
        person.DisplayLabel.Should().Be("ornek_hesap", "adı ve görünen adı olmayan kişinin etiketi de özgün addır");
    }

    [Fact]
    public void DonemRaporu_OlaganSatirinAdinaDokunmaz()
    {
        var (db, labels, customers) = Fx();
        using var _ = db;
        var channel = "UC" + Guid.NewGuid().ToString("N")[..22];
        var youtube = Guid.NewGuid().ToString("N");
        var instagram = Guid.NewGuid().ToString("N");
        customers.Insert(Cust(youtube, platform: "youtube", username: channel, displayName: "@ornekhesap"));
        customers.Insert(Cust(instagram, username: "ornek_hesap"));
        labels.Insert(Lbl("l1", youtube, 100m, printedAt: 1_500, platform: "youtube"));
        labels.Insert(Lbl("l2", instagram, 50m, printedAt: 1_500));

        var rows = labels.GetPeriodAccountRows(From, To);
        var people = PeriodReportBuilder.Build(rows);

        rows.Single(r => r.CustomerId == youtube).Username.Should().Be(channel);
        rows.Single(r => r.CustomerId == instagram).Username.Should().Be("ornek_hesap");
        people.Single(p => p.PersonKey == youtube).Accounts.Should().Be("youtube/@ornekhesap");
        people.Single(p => p.PersonKey == instagram).Accounts.Should().Be("instagram/ornek_hesap");
    }
}
