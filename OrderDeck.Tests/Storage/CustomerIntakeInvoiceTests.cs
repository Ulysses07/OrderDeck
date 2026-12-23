using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Kayıt formunun şirket adına fatura bloğunun masaüstünde uygulanması (spec 2026-12-23 §8, §9; plan Görev 7). Formda vergi
/// no doluysa blok kişinin formdaki BÜTÜN kimlik satırlarına bütün olarak yazılır, damga formun gönderim anı
/// (<c>SubmittedAt</c>); vergi no boşsa bloğa dokunulmaz. Taze bilgisayarın doldurması (U14) yalnız boş ve damgasız bloğu
/// doldurur, damga yazmaz. KVKK boşaltması bloğun sekiz parçasını boşaltır, damgasını bırakır. Damgalar unix ms.
/// </summary>
public sealed class CustomerIntakeInvoiceTests : IDisposable
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";
    private const string OtherTitle = "Deneme Ticaret A.Ş.";
    private const string FullName = "Örnek Müşteri";

    /// <summary>Formun iki kimliği: Instagram ve TikTok. İkinci yazımın kimlik anahtarı birincininkinden farklı.</summary>
    private const string IgHandle = "ornek_hesap";
    private const string TtHandle = "ornekhesap";

    /// <summary>Bloğun sekiz parçası (damga ayrı), göç 056'nın kolonları.</summary>
    private static readonly string[] BlockColumns =
    {
        "InvoiceTitle", "InvoiceTaxNumber", "InvoiceTaxOffice", "InvoiceEInvoiceDeclared",
        "InvoiceAddressSameAsShipping", "InvoiceCity", "InvoiceDistrict", "InvoiceAddress",
    };

    // Form gönderim anları (unix ms). Yalnız sıra önemli; hepsi bugünden eski.
    private static readonly long T1 = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly long T2 = T1 + 3_600_000;
    private static readonly long T3 = T2 + 3_600_000;

    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _repo;

    public CustomerIntakeInvoiceTests()
    {
        new MigrationRunner(_db).Run();
        _repo = new CustomerRepository(_db);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Ayrı fatura adresli, e-fatura beyanlı şirket bloğu: iki bayrak da formun varsayılanının tersi.</summary>
    private static InvoiceBlock SeparateAddress(string taxNumber) => new(
        Title, taxNumber, "Kadıköy", EInvoiceDeclared: true, AddressSameAsShipping: false,
        City: "İzmir", District: "Konak", Address: "Atatürk Cd. 1");

    /// <summary>Fatura adresi kargo adresiyle aynı blok (il, ilçe, adres boş).</summary>
    private static InvoiceBlock SameAddress(string taxNumber, string title = Title, string taxOffice = "Kadıköy") => new(
        title, taxNumber, taxOffice, EInvoiceDeclared: false, AddressSameAsShipping: true,
        City: null, District: null, Address: null);

    /// <summary>Instagram + TikTok kimlikli form. Dönen: formun grubu.</summary>
    private string Form(long at, InvoiceBlock? invoice, string? tckn = null, IntakeApplyMode mode = IntakeApplyMode.Stamped,
        string? phone = null)
        => FormFor(new[] { ("instagram", IgHandle), ("tiktok", TtHandle) }, at, invoice, tckn, mode, phone);

    private string FormFor((string Platform, string Username)[] identities, long at, InvoiceBlock? invoice,
        string? tckn = null, IntakeApplyMode mode = IntakeApplyMode.Stamped, string? phone = null)
        => _repo.UpsertPersonFromIntake(
            identities.Select(i => (i.Platform, i.Username, (string?)null)).ToList(),
            FullName, "Kargo Sk. 3", phone: phone, email: null, tckn, whatsAppConsent: false, smsConsent: false,
            nowUnix: 1000, formId: Guid.NewGuid(), submittedAtMs: at, mode: mode, invoice: invoice);

    /// <summary>Sohbetten açılmış gibi, bloksuz satır.</summary>
    private string Chat(string platform, string username)
    {
        var id = Guid.NewGuid().ToString("N");
        _repo.Insert(new Customer(id, platform, username, DisplayName: username, AvatarUrl: null,
            FirstSeenAt: 1, LastSeenAt: 1, IsBlacklisted: false, BlacklistReason: null, Notes: null,
            TotalLabelsPrinted: 0, TotalAmount: 0m, BlacklistedAt: null, Address: null, Phone: null));
        return id;
    }

    private string IdOf(string platform, string username) => _repo.FindByPlatformAndUsername(platform, username)!.Id;

    /// <summary>Formun iki kimlik satırı.</summary>
    private string[] Rows() => new[] { IdOf("instagram", IgHandle), IdOf("tiktok", TtHandle) };

    private object? Column(string id, string column)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<object?>($"SELECT {column} FROM Customer WHERE Id = @id", new { id });
    }

    private long? Stamp(string id, string column = "InvoiceChangedAt")
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long?>($"SELECT {column} FROM Customer WHERE Id = @id", new { id });
    }

    private long Seq(string id)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long>("SELECT SyncSeq FROM Customer WHERE Id = @id", new { id });
    }

    private IEnumerable<string> Pushed(long sinceSeq)
        => new CustomerSyncRepository(_db).GetForPush(sinceSeq, 100).Select(r => r.Id);

    private int GuardRows()
    {
        using var c = _db.Open();
        return c.ExecuteScalar<int>("SELECT COUNT(*) FROM SyncApplyGuard");
    }

    /// <summary>"Şirket faturasını kaldır"ın bıraktığı hâl: sekiz parça boş, açık damga (damgalı boş blok).</summary>
    private void Remove(string id, long at)
    {
        using var c = _db.Open();
        c.Execute(@"UPDATE Customer SET InvoiceTitle = NULL, InvoiceTaxNumber = NULL, InvoiceTaxOffice = NULL,
                        InvoiceEInvoiceDeclared = NULL, InvoiceAddressSameAsShipping = NULL,
                        InvoiceCity = NULL, InvoiceDistrict = NULL, InvoiceAddress = NULL, InvoiceChangedAt = @at
                    WHERE Id = @id", new { id, at });
    }

    [Fact]
    public void Kurumsal_form_blogu_formdaki_butun_kimlik_satirlarina_formun_damgasiyla_yazar()
    {
        // Önce Bireysel form: iki kimlik satırı açılır, TCKN T1 damgalı.
        var tckn = TestTckn.NewValid();
        Form(T1, invoice: null, tckn: tckn);
        var block = SeparateAddress(TestVkn.NewValid());

        // Kurumsal formda TCKN alanı gönderilmez (spec §6). Üçüncü kimliğin (Facebook) satırını Kurumsal form açar.
        FormFor(new[] { ("instagram", IgHandle), ("tiktok", TtHandle), ("facebook", IgHandle) }, T2, block);
        var opened = IdOf("facebook", IgHandle);

        foreach (var id in Rows().Append(opened))
        {
            var c = _repo.GetById(id)!;
            c.Invoice.Should().Be(block, "blok formdaki her kimlik satırına bütün yazılır");
            c.InvoiceChangedAt.Should().Be(T2, "damga formun gönderim anı, işleme anı değil");
            c.FullName.Should().Be(FullName, "unvan Ad Soyad'a yazılmaz (termal etiket, WhatsApp adı)");
            Stamp(id, "FullNameChangedAt").Should().Be(T2, "Kurumsal formun Ad Soyad'ı yine yazılır");
        }

        // Takma ad yalnız boşken yazılır (IntakeUpdateSql): Bireysel formun açtığı satırlarda zaten dolu. Unvanın takma
        // ada sızmadığı ancak Kurumsal formun açtığı satırda görülür.
        _repo.GetById(opened)!.DisplayName.Should().Be(FullName, "unvan takma ada yazılmaz");

        foreach (var id in Rows())
        {
            _repo.GetById(id)!.Tckn.Should().Be(tckn, "Kurumsal formda TCKN yok: kayıtlı TCKN'ye dokunulmaz");
            Stamp(id, "TcknChangedAt").Should().Be(T1);
        }
    }

    [Fact]
    public void Vergi_nosu_olmayan_form_kayitli_bloga_dokunmaz()
    {
        var block = SeparateAddress(TestVkn.NewValid());
        Form(T1, block);

        // Bireysel seçimi "değişiklik yok" demektir, "şirket faturasından vazgeçtim" değil (spec §6). Vergi nosu boş blok
        // da blok değildir: öbür parçaları dolu olsa da yazılmaz.
        Form(T2, invoice: null, tckn: TestTckn.NewValid());
        Form(T3, new InvoiceBlock(OtherTitle, "  ", "Beşiktaş", EInvoiceDeclared: false, AddressSameAsShipping: true,
            City: null, District: null, Address: null));

        foreach (var id in Rows())
        {
            _repo.GetById(id)!.Invoice.Should().Be(block);
            Stamp(id).Should().Be(T1, "bloğa dokunulmadı");
            Stamp(id, "TcknChangedAt").Should().Be(T2, "formun öbür birimleri yine yazılır");
            Stamp(id, "AddressChangedAt").Should().Be(T3);
        }
    }

    [Fact]
    public void Yeni_kurumsal_form_blogu_butun_degistirir_eski_fatura_adresi_kalmaz()
    {
        // Review Focus 1: önce ayrı fatura adresi; sonra yeni unvan ve vergi dairesiyle "kargo adresiyle aynı". Çağıran
        // "aynı" ile eski parçaları da taşısa yazar onları boş yazar (InvoiceBlock.ColumnsOf, yazar sözleşmesi).
        var vkn = TestVkn.NewValid();
        var separate = SeparateAddress(vkn);
        Form(T1, separate);
        var renewed = SameAddress(vkn, title: OtherTitle, taxOffice: "Beşiktaş");

        Form(T2, renewed with { City = separate.City, District = separate.District, Address = separate.Address });

        foreach (var id in Rows())
        {
            foreach (var column in new[] { "InvoiceCity", "InvoiceDistrict", "InvoiceAddress" })
                Column(id, column).Should().BeNull($"{column}: eski fatura adresi kalmaz, blok bütün yazılır");
            Column(id, "InvoiceAddressSameAsShipping").Should().Be(1L);
            Column(id, "InvoiceEInvoiceDeclared").Should().Be(0L, "beyan da yeni formun");
            Column(id, "InvoiceTitle").Should().Be(OtherTitle);
            Column(id, "InvoiceTaxOffice").Should().Be("Beşiktaş");
            _repo.GetById(id)!.Invoice.Should().Be(renewed, "karışık blok kalmaz");
            Stamp(id).Should().Be(T2);
        }
    }

    [Fact]
    public void Eski_damgali_form_daha_yeni_blogu_ezmez()
    {
        var newer = SeparateAddress(TestVkn.NewValid());
        Form(T2, newer);

        // Geç açılan bilgisayarın oynattığı eski form da, eşit damgalı yankı da (kural 4) bloğu değiştirmez.
        Form(T1, SameAddress(TestVkn.NewValid()));
        Form(T2, SameAddress(TestVkn.NewValid(), title: OtherTitle));

        foreach (var id in Rows())
        {
            _repo.GetById(id)!.Invoice.Should().Be(newer);
            Stamp(id).Should().Be(T2);
        }

        // Kaldırılmış blok (damgalı boş) da bir değerdir: kaldırmadan önce gönderilmiş form onu geri getirmez.
        foreach (var id in Rows())
            Remove(id, T3);

        Form(T2 + 1, SeparateAddress(TestVkn.NewValid()));

        foreach (var id in Rows())
        {
            foreach (var column in BlockColumns)
                Column(id, column).Should().BeNull($"{column}: kaldırma formdan yeni");
            Stamp(id).Should().Be(T3);
        }
    }

    [Fact]
    public void Doldurma_kipi_yalniz_bos_ve_damgasiz_blogu_doldurur_damga_yazmaz()
    {
        var empty = Chat("instagram", IgHandle);              // boş ve damgasız blok
        var removed = Chat("tiktok", TtHandle);               // kaldırılmış blok: sekiz parça boş, damga T2
        Remove(removed, T2);
        var first = SeparateAddress(TestVkn.NewValid());

        FormFor(new[] { ("instagram", IgHandle), ("tiktok", TtHandle), ("facebook", IgHandle) }, T1, first,
            mode: IntakeApplyMode.FillOnly);

        var filled = _repo.GetById(empty)!;
        filled.Invoice.Should().Be(first, "boş ve damgasız blok bütün doldurulur");
        filled.InvoiceChangedAt.Should().BeNull("doldurma damga yazmaz");
        var opened = _repo.FindByPlatformAndUsername("facebook", IgHandle)!;
        opened.Invoice.Should().Be(first, "doldurmanın açtığı satır bloğu taşır");
        opened.InvoiceChangedAt.Should().BeNull("kilit altında açıldı: damgasız");
        foreach (var column in BlockColumns)
            Column(removed, column).Should().BeNull($"{column}: damgalı boş (kaldırılmış) blok doldurulmaz");
        Stamp(removed).Should().Be(T2);

        // Damgasız dolu blok da yalnız boşken dolar: oynatmanın sonraki formu onu değiştirmez.
        FormFor(new[] { ("instagram", IgHandle) }, T1 + 1, SameAddress(TestVkn.NewValid(), title: OtherTitle),
            mode: IntakeApplyMode.FillOnly);

        _repo.GetById(empty)!.Invoice.Should().Be(first);
        Stamp(empty).Should().BeNull();
        GuardRows().Should().Be(0);
    }

    [Theory]
    [InlineData(IntakeApplyMode.Stamped)]
    [InlineData(IntakeApplyMode.FillOnly)]
    public void Telefonla_gruba_cekilen_formdisi_satira_blok_yazilmaz(IntakeApplyMode mode)
    {
        // Blok yalnız formdaki kimlik satırlarına yazılır (spec §8): formun telefonuyla gruba çekilen öbür satırı kişi
        // düzeyi okuma (InvoiceBlockRule) kapsar. Telefonla gruplama iki kipte de o satıra yalnız grubu yazar.
        var phone = TestPhone.NewE164();
        var chat = Chat("facebook", IgHandle);                          // formda olmayan kimlik, formun telefonu
        _repo.UpdatePhone(chat, phone).Should().Be(1);
        var block = SeparateAddress(TestVkn.NewValid());

        var groupId = Form(T1, block, mode: mode, phone: phone);

        _repo.GetById(chat)!.GroupId.Should().Be(groupId, "ön koşul: sohbet satırı telefonla formun grubuna çekildi");
        foreach (var column in BlockColumns.Append("InvoiceChangedAt"))
            Column(chat, column).Should().BeNull($"{mode}: {column} formda olmayan satıra yazılmaz");
        foreach (var id in Rows())
            _repo.GetById(id)!.Invoice.Should().Be(block, "ön koşul: formun satırları bloğu taşır");
    }

    [Fact]
    public void Silinmis_satira_ve_mezar_tasli_yeni_satira_blok_yazilmaz()
    {
        var purged = Chat("instagram", IgHandle);
        _repo.ScrubPersonalData(purged);                               // satır silinmiş (PurgedAt); mezar taşı yok
        _repo.RecordPurge("tiktok", TtHandle, purgedAtUnix: 5000);     // yerelde satır yok: karar mezar taşında

        Form(T1, SeparateAddress(TestVkn.NewValid()));

        var reborn = IdOf("tiktok", TtHandle);
        Column(reborn, "PurgedAt").Should().Be(5000L, "ön koşul: mezar taşlı kimliğin satırı boş doğdu");
        foreach (var id in new[] { purged, reborn })
            foreach (var column in BlockColumns)
                Column(id, column).Should().BeNull($"{column}: silinen kişiye fatura bilgisi yazılmaz");
        Stamp(purged).Should().BeNull("silinmiş satıra hiç yazılmadı");
    }

    [Theory]
    [InlineData("ScrubPersonalData")]
    [InlineData("RecordPurge")]
    [InlineData("ApplyPurgedCanonical")]
    public void KVKK_bosaltmasi_fatura_blogunu_bosaltir(string path)
    {
        string id;
        if (path == "ApplyPurgedCanonical")
        {
            id = OpenPurgedCanonicalWithBlock();
        }
        else
        {
            Form(T1, SeparateAddress(TestVkn.NewValid()));
            id = IdOf("instagram", IgHandle);
            _repo.GetById(id)!.Invoice.Should().NotBeNull("ön koşul: formun bloğu yazıldı");
            if (path == "ScrubPersonalData")
                _repo.ScrubPersonalData(id).Should().Be(1);
            else
                _repo.RecordPurge("instagram", IgHandle, purgedAtUnix: 5000).Should().Be(1);
        }

        foreach (var column in BlockColumns)
            Column(id, column).Should().BeNull($"{path}: {column} kişisel veri gibi işlenir (spec §10), boşaltılır");
        var stamp = Stamp(id);
        stamp.Should().NotBeNull($"{path}: damga boşaltılmaz, öbür birimlerin damgaları gibi kalır");
        if (path != "ScrubPersonalData")
            stamp.Should().Be(T1, $"{path} kilit altında: akıştan inen silme düzenleme değildir, damga ilerlemez");
    }

    /// <summary>
    /// <see cref="CustomerSyncRepository.ApplyPurgedCanonical"/>'ın açtığı silinmiş asıl kayıt (göç 055): yerelde onu
    /// bekleyen farklı anahtarlı kopya var; asıl kayıt silinmiş satır olarak açılır ve <c>ScrubAsPurgedSql</c> ile boşaltılır.
    /// Akış bu satırı bugün bloksuz açar: testin kendi tetikleyicisi satır eklenirken bloğu (damga T1) yazar ki ortak
    /// boşaltma atamalarının bu yolda da bloğu boşalttığı görülsün. Kalan T1 damgası tetikleyicinin çalıştığını kanıtlar.
    /// </summary>
    private string OpenPurgedCanonicalWithBlock()
    {
        var sync = new CustomerSyncRepository(_db);
        var copy = Chat("instagram", TtHandle);                        // anahtarı asıl kaydınkinden (IgHandle) farklı
        var canonical = Guid.NewGuid().ToString("N");
        sync.ApplyFeedRedirect(copy, canonical, pushWatermark: long.MaxValue, nowUnix: 2000)
            .Should().Be(FeedApplyResult.Ignored, "ön koşul: hedef yerelde yok, yönlendirme bekletilir");
        using (var c = _db.Open())
            c.Execute($@"CREATE TRIGGER test_sunucu_blogu AFTER INSERT ON Customer WHEN new.Id = '{canonical}'
                         BEGIN
                             UPDATE Customer SET InvoiceTitle = '{Title}', InvoiceTaxNumber = '{TestVkn.NewValid()}',
                                    InvoiceTaxOffice = 'Kadıköy', InvoiceEInvoiceDeclared = 1,
                                    InvoiceAddressSameAsShipping = 0, InvoiceCity = 'İzmir', InvoiceDistrict = 'Konak',
                                    InvoiceAddress = 'Atatürk Cd. 1', InvoiceChangedAt = {T1}
                              WHERE Id = new.Id;
                         END;");

        sync.ApplyPurgedCanonical(canonical, "instagram", IgHandle, purgedAtUnix: 5000, pushWatermark: long.MaxValue,
                nowUnix: 2000)
            .Should().Be(FeedApplyResult.Rekeyed, "ön koşul: bekleyen kopya silinmiş asıl kayda taşındı");
        Column(canonical, "PurgedAt").Should().Be(5000L);
        return canonical;
    }

    [Fact]
    public void Yalniz_blogu_yazilan_satir_gonderime_girer()
    {
        // Damgalı kip: öbür birimleri aynı damgalı form (eski sürümün bloğu bilmeden uyguladığı form yeniden uygulanınca)
        // yalnız damgasız boş bloğu yazar. Burada kanıtlanan bloğun formun damgasıyla yazılmasıdır, gönderim değil:
        // IntakeUpdateSql bütün birim kolonlarını SET'te taşıdığı için satırı her uygulamada (eşit damgalı yankıda bile)
        // gönderime koyar. Yalnız blok kolonlarını yazan bir yazımın gönderime girmesini göç 056'nın Customer_syncseq_au
        // listesi sağlar (CustomerInvoiceBlockMigrationTests.Yalniz_blok_degisince_blok_damgalanir_ve_SyncSeq_ilerler).
        Form(T1, invoice: null);
        var stamped = IdOf("instagram", IgHandle);
        var block = SeparateAddress(TestVkn.NewValid());

        Form(T1, block);

        _repo.GetById(stamped)!.Invoice.Should().Be(block, "öbür birimleri eşit damgalı formda da boş blok yazılır");
        Stamp(stamped).Should().Be(T1);

        // Doldurma kipi: satır yalnız en az bir birimi doluyorsa eşleşir (değişmeyen satır gönderilmez). Tek doldurulan
        // birimi blok olan satır da eşleşmeli.
        var identity = new[] { ("facebook", IgHandle) };
        FormFor(identity, T1, invoice: null, mode: IntakeApplyMode.FillOnly);
        var filled = IdOf("facebook", IgHandle);
        var seq = Seq(filled);
        FormFor(identity, T1, invoice: null, mode: IntakeApplyMode.FillOnly);
        Seq(filled).Should().Be(seq, "ön koşul: doldurulacak başka birim kalmadı");

        FormFor(identity, T1, SeparateAddress(TestVkn.NewValid()), mode: IntakeApplyMode.FillOnly);

        _repo.GetById(filled)!.Invoice.Should().NotBeNull();
        Seq(filled).Should().BeGreaterThan(seq, "yalnız bloğu dolan satır da gönderime girer");
        Pushed(seq).Should().Contain(filled);
        GuardRows().Should().Be(0);
    }
}
