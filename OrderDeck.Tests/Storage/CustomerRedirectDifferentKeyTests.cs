using System;
using System.Linq;
using Dapper;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Farklı anahtarlı yönlendirme (yazım düzeltmesi spec 2026-12-22 §9 son paragraf, §11; plan Görev 19 ve ek birimi T19W). Sunucunun
/// yazım düzeltmesi T'yi ("ornekhesap") R'nin ("ornek_hesap") kopyası yapar; kopya kendi kullanıcı adını ve kimlik anahtarını korur,
/// anahtarı asılınkinden farklıdır. Yerelde T, R'nin kimlik sahibi değildir (<c>ReadHolders</c> aynı anahtarı arar): R akıştan
/// inince T'ye kimlik yoluyla dokunulmaz, T yalnız kendi yönlendirmesiyle (<see cref="CustomerSyncRepository.ApplyFeedRedirect"/> →
/// <c>RekeyCore</c>) R'ye taşınır. İlk iki test bugünkü (0.9.15) yolu sabitler: R yönlendirmeden önce iner. Sonrakiler R'nin akıştaki
/// son hâli yönlendirmeden SONRA geldiğinde (R bu bilgisayara hiç inmemişken düzeltme, R sonra yeniden yazıldı ya da silindi):
/// yönlendirme bekletilir (göç 055), R sunucu Id'siyle hangi yoldan açılırsa açılsın aynı işlemde uygulanır, R'nin silme kararı
/// bekleyen kopyaya da ulaşır. Damgalar unix ms, görülme anları unix s.
/// </summary>
public sealed class CustomerRedirectDifferentKeyTests : IDisposable
{
    private const string Platform = "instagram";
    private const string WrongName = "ornekhesap";
    private const string RealName = "ornek_hesap";
    private const string ThirdName = "ornek.hesap";   // üçüncü, ayrı anahtar (zincirin son asıl kaydı)

    private const long Now = 1_791_000_000;          // unix s (FirstSeen/LastSeen)
    private const long T1 = 1_759_312_800_000;       // birim damgaları (unix ms)
    private const long T2 = T1 + 3_600_000;
    private const long T3 = T1 + 7_200_000;
    private const long Pushed = long.MaxValue;       // "her yerel satır gönderildi" filigranı

    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _customers;
    private readonly CustomerBusySet _busy = new();
    private readonly CustomerSyncRepository _sync;

    public CustomerRedirectDifferentKeyTests()
    {
        new MigrationRunner(_db).Run();
        _customers = new CustomerRepository(_db);
        _sync = new CustomerSyncRepository(_db, _busy);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>
    /// Formdan açılmış yerel T'nin etiketi, kargo dosyası, çekiliş katılımı ve ödeme işi var. Akış önce R'yi indirir: anahtarları
    /// farklı olduğu için T R'nin kimlik sahibi sayılmaz, R eklenir ve T'ye dokunulmaz. Sonra T'nin yönlendirmesi (T → R) gelir:
    /// T'nin bütün başvuruları R'ye geçer, T yerelde silinir, kalıcı yönlendirme yazılır; T'nin Id'si yerelde R'ye çözülür.
    /// </summary>
    [Fact]
    public void Farkli_anahtarli_yonlendirme_etiket_dosya_ve_cekilisi_R_ye_tasir_T_yi_siler()
    {
        CustomerIdentity.KeyOf(WrongName).Should().NotBe(CustomerIdentity.KeyOf(RealName), "ön koşul: anahtarlar farklı");
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var real = NewId();

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Inserted,
            "T R'nin kimlik sahibi değil: R kimlik sahibi taşınmadan eklenir");
        Exists(wrong).Should().BeTrue("R'nin inişi farklı anahtarlı T'ye dokunmaz");
        Refs(wrong).Should().Be(4, "ön koşul: T'nin etiketi, dosyası, çekiliş katılımı ve ödeme işi yerinde");

        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        Exists(wrong).Should().BeFalse("T yerelde silinir");
        RedirectOf(wrong).Should().Be(real, "kalıcı yönlendirme yazılır");
        Refs(real).Should().Be(4, "etiket, kargo dosyası, çekiliş katılımı ve ödeme işi R'ye geçer");
        Refs(wrong).Should().Be(0);
        _customers.GetById(wrong)!.Id.Should().Be(real, "T'nin Id'siyle gelen okuma ve yazım R'ye düşer (U12)");
        Text(real, "Username").Should().Be(RealName, "R'nin adı kalır");
    }

    /// <summary>
    /// Review Focus 2, masaüstü tarafı (spec §8): yerelde R kendi grubunda (adı ve grubu T1 damgalı); formdan açılmış T'nin adı ve
    /// grup birimi (formun <c>formId</c>'si ya da "Ayır"ın damgalı boşu) R'ninkinden yeni (T2). Düzeltme R'nin seçilen birimlerini
    /// ve grubunu taze damgalar (T3 &gt; T2) ve R akıştan bu damgalarla iner. T'nin yönlendirmesi T'nin birimlerini R'ye damga
    /// kuralıyla katar: T'nin damgası R'ninkini geçemez, R'nin adı ve grubu aynı kalır ve R kendi Id'siyle bu hâliyle yeniden
    /// gönderilir. Kontrol: aynı yerel hâlde R taze damgasız (T1) inseydi T'nin adı ve grup birimi R'ye geçerdi.
    /// </summary>
    [Theory]
    [InlineData("formId")]
    [InlineData("null")]
    public void Yerel_T_nin_yeni_damgali_adi_ve_grubu_R_nin_taze_damgasini_gecemez(string wrongGroup)
    {
        var realGroup = NewId();
        var formGroup = wrongGroup == "formId" ? NewId() : null;
        var (realFullName, formFullName) = ($"ad-{NewId()}", $"ad-{NewId()}");
        var real = Local(RealName);
        Stamped(real, realFullName, T1, realGroup, T1);
        var wrong = Local(WrongName);
        Stamped(wrong, formFullName, T2, formGroup, T2);
        var fresh = new CustomerSyncState
        {
            Username = RealName, FullName = realFullName, FullNameChangedAt = T3, GroupId = realGroup, GroupIdChangedAt = T3,
        };
        _sync.ApplyServerCustomer(new ServerCustomer(real, Platform, RealName, CreatedByShopper: false, fresh), Pushed, Now)
            .Should().Be(FeedApplyResult.Updated, "ön koşul: R düzeltmenin taze damgasıyla iner");

        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        (Text(real, "FullName"), Stamp(real, "FullNameChangedAt")).Should().Be((realFullName, T3),
            "T'nin daha eski damgalı adı R'nin taze damgasını geçemez");
        (Text(real, "GroupId"), Stamp(real, "GroupIdChangedAt")).Should().Be((realGroup, T3),
            "T'nin grup birimi R'yi kendi grubundan çıkaramaz");
        var pushed = _sync.GetForPush(0, 100).Single(r => r.Id == real);
        (pushed.Fields.FullName, pushed.Fields.GroupId, pushed.Fields.GroupIdChangedAt).Should().Be(
            (realFullName, realGroup, T3), "R kendi Id'siyle bu hâliyle yeniden gönderilir: sunucuda da grubunda kalır");

        // Kontrol: taze damga olmasaydı.
        var controlReal = Local(RealName + "2");
        Stamped(controlReal, realFullName, T1, realGroup, T1);
        var controlWrong = Local(WrongName + "2");
        Stamped(controlWrong, formFullName, T2, formGroup, T2);
        var stale = new CustomerSyncState
        {
            Username = RealName + "2", FullName = realFullName, FullNameChangedAt = T1, GroupId = realGroup,
            GroupIdChangedAt = T1,
        };
        _sync.ApplyServerCustomer(new ServerCustomer(controlReal, Platform, RealName + "2", CreatedByShopper: false, stale),
            Pushed, Now).Should().Be(FeedApplyResult.Unchanged);
        _sync.ApplyFeedRedirect(controlWrong, controlReal, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);
        (Text(controlReal, "FullName"), Text(controlReal, "GroupId")).Should().Be((formFullName, formGroup),
            "kontrol: taze damgasız R'ye T'nin daha yeni damgalı adı ve grup birimi geçer");
    }

    // ── Bekleyen yönlendirme: R yönlendirmeden sonra iner (göç 055) ──────

    /// <summary>
    /// Görev 19'un bulgusu (kapandı): R'nin akıştaki son hâli T'nin yönlendirmesinden sonra. Yönlendirme R yerelde yokken gelir ve
    /// bekletilir, akış durmaz; R inince aynı işlemde T'nin etiketi, kargo dosyası, çekiliş katılımı ve ödeme işi R'ye geçer, T
    /// silinir, kalıcı yönlendirme yazılır, bekleyen satır kalmaz.
    /// </summary>
    [Fact]
    public void Hedefi_sonra_inen_farkli_anahtarli_yonlendirme_bekletilir_hedef_inince_tasinir()
    {
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var real = NewId();

        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored,
            "R henüz yerelde yok: akış durmaz, yönlendirme bekletilir");
        Exists(wrong).Should().BeTrue();

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed,
            "R açılır ve bekleyen yönlendirme aynı işlemde uygulanır");

        Exists(wrong).Should().BeFalse("T yerelde silinir");
        Refs(real).Should().Be(4, "etiket, kargo dosyası, çekiliş katılımı ve ödeme işi R'ye geçer");
        Refs(wrong).Should().Be(0);
        RedirectOf(wrong).Should().Be(real, "kalıcı yönlendirme yazılır");
        _customers.GetById(wrong)!.Id.Should().Be(real, "T'nin Id'siyle gelen okuma ve yazım R'ye düşer (U12)");
        Text(real, "Username").Should().Be(RealName, "R'nin adı kalır");
        PendingCount().Should().Be(0, "uygulanan bekleyen satır silinir");
    }

    /// <summary>
    /// Review Focus 2'nin bekleyen yoldaki eşi: T'nin adı ve grup birimi (T2) R'nin düzeltmede taze damgalanan birimlerinden (T3)
    /// eski. R bu damgalarla yönlendirmeden sonra iner; bekleyen yönlendirme T'nin birimlerini damga kuralıyla katar: R'nin adı ve
    /// grubu aynı kalır ve R bu hâliyle kendi Id'siyle gönderilir.
    /// </summary>
    [Fact]
    public void Bekleyen_yonlendirmede_T_nin_damgasi_sonra_inen_R_nin_taze_damgasini_gecemez()
    {
        var realGroup = NewId();
        var (realFullName, formFullName) = ($"ad-{NewId()}", $"ad-{NewId()}");
        var wrong = Local(WrongName);
        Stamped(wrong, formFullName, T2, NewId(), T2);
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        var fresh = new CustomerSyncState
        {
            Username = RealName, FullName = realFullName, FullNameChangedAt = T3, GroupId = realGroup, GroupIdChangedAt = T3,
        };

        _sync.ApplyServerCustomer(new ServerCustomer(real, Platform, RealName, CreatedByShopper: false, fresh), Pushed, Now)
            .Should().Be(FeedApplyResult.Rekeyed);

        Exists(wrong).Should().BeFalse();
        (Text(real, "FullName"), Stamp(real, "FullNameChangedAt")).Should().Be((realFullName, T3),
            "T'nin daha eski damgalı adı R'nin taze damgasını geçemez");
        (Text(real, "GroupId"), Stamp(real, "GroupIdChangedAt")).Should().Be((realGroup, T3),
            "T'nin grup birimi R'yi kendi grubundan çıkaramaz");
        var pushed = _sync.GetForPush(0, 100).Single(r => r.Id == real);
        (pushed.Fields.FullName, pushed.Fields.GroupId, pushed.Fields.GroupIdChangedAt).Should().Be(
            (realFullName, realGroup, T3), "R kendi Id'siyle bu hâliyle gönderilir");
    }

    /// <summary>Aynı hedefe iki bekleyen kopya (iki ayrı yanlış yazım): R inince ikisi de aynı işlemde R'ye taşınır.</summary>
    [Fact]
    public void Ayni_hedefe_bekleyen_iki_kopya_hedef_inince_birlikte_tasinir()
    {
        var first = Local(WrongName);
        var second = Local(ThirdName);
        SeedRefs(first);
        SeedRefs(second, ThirdName);
        var real = NewId();
        _sync.ApplyFeedRedirect(first, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        _sync.ApplyFeedRedirect(second, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        (Exists(first), Exists(second)).Should().Be((false, false));
        Refs(real).Should().Be(8, "iki kopyanın dörder başvurusu");
        (RedirectOf(first), RedirectOf(second)).Should().Be((real, real));
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// R'nin akıştaki son hâli KVKK silmesi (yönlendirmeden sonra silindi, bu bilgisayara hiç inmedi). Akış servisinin silme öğesi
    /// sırasıyla (<c>CustomerChangesPullService.ApplyPurge</c>): karar bekleyen kopyaya da ulaşır — T'nin kişisel alanları aynı
    /// kuralla boşalır, T'nin yazımına mezar taşı yazılmaz (spec §11: o yazım başka bir gerçek hesabın adı olabilir); sonra R silinmiş
    /// satır olarak açılır ve T'nin verisi ona taşınır, T silinir, bekleyen satır kalmaz.
    /// </summary>
    [Fact]
    public void Hedefi_silinmis_inen_bekleyen_kopya_bosalir_verisi_silinmis_asil_kayda_tasinir()
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        const long purgedAt = Now - 60;
        using (var c = _db.Open())
            c.Execute("UPDATE SalesSyncState SET ScrubOrderText = 1 WHERE Id = 1");   // sunucunun varsayılanı (sahip kararı 8)

        _customers.RecordPurge(Platform, RealName, purgedAt, out var changed, out var labelTexts, customerId: real);

        changed.Should().BeTrue("kopya bu kararla boşaldı");
        labelTexts.Should().Be(1, "ayar açıkken kopyanın etiket metni de aynı kuralla boşalır");
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @wrong AND MessageText = ''", new { wrong }).Should().Be(1);
        Stamp(wrong, "PurgedAt").Should().Be(purgedAt, "T de boşalır");
        foreach (var column in new[] { "FullName", "Phone", "Email", "Tckn", "Address" })
            Text(wrong, column).Should().BeNull($"{column}: T'nin kişisel alanı silme kuralıyla boşalır");
        Text(wrong, "DisplayName").Should().Be("[Silindi]");
        Count("SELECT COUNT(*) FROM CustomerPurgeTombstone WHERE Username = @name", new { name = WrongName })
            .Should().Be(0, "T'nin yazımına mezar taşı yazılmaz");

        _sync.ApplyPurgedCanonical(real, Platform, RealName, purgedAt, Pushed, Now).Should().Be(1);

        Exists(wrong).Should().BeFalse("T yerelde silinir");
        Refs(real).Should().Be(4, "T'nin verisi silinmiş asıl kayda taşınır");
        Stamp(real, "PurgedAt").Should().Be(purgedAt);
        Text(real, "Phone").Should().BeNull("silinmiş asıl kayda kişisel veri taşınmaz");
        Text(real, "DisplayName").Should().Be("[Silindi]");
        Text(real, "Username").Should().Be(RealName);
        RedirectOf(wrong).Should().Be(real);
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// Aynı anahtarlı kopyada bugünkü yol değişmez: yönlendirme R'den önce gelir; R inince kopya R'nin kimlik sahibi olarak taşınır
    /// (U4, <see cref="FeedApplyResult.Rekeyed"/>), bekleyen satır kalmaz.
    /// </summary>
    [Fact]
    public void Ayni_anahtarli_kopyada_kimlik_sahibi_yolu_degismez_bekleyen_satir_kalmaz()
    {
        const string sameKey = "Ornek_Hesap";
        CustomerIdentity.KeyOf(sameKey).Should().Be(CustomerIdentity.KeyOf(RealName), "ön koşul: anahtar aynı");
        var copy = Local(sameKey);
        SeedRefs(copy, sameKey);
        var real = NewId();
        _sync.ApplyFeedRedirect(copy, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed,
            "kimlik sahibi yolu (U4)");

        Exists(copy).Should().BeFalse();
        Refs(real).Should().Be(4);
        RedirectOf(copy).Should().Be(real);
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// Zincir T → R, R → S; R bu bilgisayara hiç inmedi (düzeltmeden sonra S'ye birleşti): R'nin yönlendirmesi R'yi bekleyen kopyayı
    /// S'ye yöneltir; S inince T S'ye taşınır.
    /// </summary>
    [Fact]
    public void Zincirde_yerelde_olmayan_ara_kayit_bekleyeni_son_asil_kayda_yoneltir()
    {
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var (middle, final) = (NewId(), NewId());
        _sync.ApplyFeedRedirect(wrong, middle, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        _sync.ApplyFeedRedirect(middle, final, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "R yerelde yok");

        _sync.ApplyServerCustomer(Server(final, ThirdName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        Exists(wrong).Should().BeFalse();
        Refs(final).Should().Be(4);
        RedirectOf(wrong).Should().Be(final);
        _customers.GetById(wrong)!.Id.Should().Be(final);
        PendingCount().Should().Be(0);
    }

    /// <summary>Zincirin son asıl kaydı yerelde zaten varken R → S iner (R hiç inmedi): R'yi bekleyen kopya hemen S'ye taşınır.</summary>
    [Fact]
    public void Zincirin_son_asil_kaydi_yerelde_varsa_bekleyen_hemen_tasinir()
    {
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var (middle, final) = (NewId(), NewId());
        _sync.ApplyServerCustomer(Server(final, ThirdName), Pushed, Now).Should().Be(FeedApplyResult.Inserted);
        _sync.ApplyFeedRedirect(wrong, middle, Pushed, Now).Should().Be(FeedApplyResult.Ignored);

        _sync.ApplyFeedRedirect(middle, final, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed,
            "S yerelde: R'yi bekleyen kopya aynı işlemde taşınır");

        Exists(wrong).Should().BeFalse();
        Refs(final).Should().Be(4);
        RedirectOf(wrong).Should().Be(final);
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// Zincir T → R, R → S, her adımda hedef henüz yokken: T R'ye taşınır, R'nin yönlendirmesi de S yokken bekletilir; S inince R
    /// (T'den taşınan verisiyle) S'ye geçer, T'nin kalıcı yönlendirmesi S'ye kısalır.
    /// </summary>
    [Fact]
    public void Bekleyeni_almis_asil_kayit_da_bekletilirse_zincir_son_asil_kayitta_birlesir()
    {
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var (real, final) = (NewId(), NewId());
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);
        _sync.ApplyFeedRedirect(real, final, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "S henüz yerelde yok");
        Exists(real).Should().BeTrue();

        _sync.ApplyServerCustomer(Server(final, ThirdName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        (Exists(wrong), Exists(real)).Should().Be((false, false));
        Refs(final).Should().Be(4);
        (RedirectOf(wrong), RedirectOf(real)).Should().Be((final, final), "zincir kısalır (U12)");
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// Hedefi hiç gelmeyen bekleyen yönlendirme akışı durdurmaz: arkasındaki asıl kayıt ve yönlendirme uygulanır (hiçbir sonuç durma
    /// ya da meşgul değil); bekleyen kopya verisiyle yerinde kalır.
    /// </summary>
    [Fact]
    public void Hedefi_hic_gelmeyen_bekleyen_yonlendirme_akisi_durdurmaz()
    {
        var lonely = Local(WrongName);
        SeedRefs(lonely);
        _sync.ApplyFeedRedirect(lonely, NewId(), Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        var other = NewId();
        var copy = Local("baska_hesap_kopya");

        _sync.ApplyServerCustomer(Server(other, "baska_hesap"), Pushed, Now).Should().Be(FeedApplyResult.Inserted);
        _sync.ApplyFeedRedirect(copy, other, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        Exists(copy).Should().BeFalse();
        Exists(lonely).Should().BeTrue();
        Refs(lonely).Should().Be(4);
        PendingCount().Should().Be(1, "yalnız hedefi gelmeyen kopyanın satırı kalır");
    }

    /// <summary>
    /// Kopya gönderilmemişken gelen yönlendirme ertelenir (S7) ama hedef yoksa yine bekletilir: gönderimin yanıtı da hedefi bulamaz
    /// (<see cref="RekeyResult.TargetMissing"/>); R sonra inince kopya taşınır.
    /// </summary>
    [Fact]
    public void Gonderilmemis_kopyanin_yonlendirmesi_hedef_yoksa_da_bekletilir()
    {
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var real = NewId();

        _sync.ApplyFeedRedirect(wrong, real, pushWatermark: Seq(wrong) - 1, Now).Should().Be(FeedApplyResult.Deferred,
            "kopya gönderilmemiş: gönderimi yönlendirmeyi getirir (S7)");
        _sync.RekeyToLocal(wrong, real, pushedThroughSeq: Pushed, Now).Should().Be(RekeyResult.TargetMissing,
            "gönderimin yanıtı yönlendirmeyi getirir ama R henüz yerelde yok");

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        Exists(wrong).Should().BeFalse();
        Refs(real).Should().Be(4);
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// Bekleyen kopya R indiğinde gönderilmemiş (SyncSeq filigranın üstünde): bugünkü Deferred kuralı — taşınmaz, satırı bekler;
    /// kopyanın gönderimi yönlendirmeyi getirir ve yanıt taşır (S7), gönderilmemiş düzenlemesi kaybolmaz.
    /// </summary>
    [Fact]
    public void Hedef_indiginde_gonderilmemis_bekleyen_kopya_tasinmaz_gonderim_yaniti_tasir()
    {
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        var watermark = Seq(wrong);
        var note = $"not-{NewId()}";
        _customers.UpdateNotes(wrong, note);
        Seq(wrong).Should().BeGreaterThan(watermark, "ön koşul: kopyanın düzenlemesi gönderilmedi");
        var queued = Seq(wrong);

        _sync.ApplyServerCustomer(Server(real, RealName), watermark, Now).Should().Be(FeedApplyResult.Inserted,
            "gönderilmemiş kopya taşınmaz");

        Exists(wrong).Should().BeTrue();
        Seq(wrong).Should().Be(queued, "zaten gönderim kuyruğunda: yeniden ilerletilmez");
        PendingOf(wrong).Should().Be(real, "satır bekler");
        _sync.RekeyToLocal(wrong, real, pushedThroughSeq: Pushed, Now).Should().Be(RekeyResult.Rekeyed,
            "gönderimin yanıtı taşır");
        Exists(wrong).Should().BeFalse();
        _customers.GetById(real)!.Notes.Should().Be(note, "kopyanın düzenlemesi asıl kayda geçer");
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// Bekleyen kopya R indiğinde ödeme akışında (U13): bugünkü Requeue sözleşmesi — taşınmaz, aynı işlemde yeniden gönderime konur;
    /// R yine açılır, akış durmaz. Kira bitince gönderimin yanıtı taşır.
    /// </summary>
    [Fact]
    public async Task Odeme_akisindaki_bekleyen_kopya_hedef_inince_yeniden_gonderime_konur_sonra_tasinir()
    {
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        var before = Seq(wrong);

        using (await _busy.EnterAsync(wrong))
        {
            _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Inserted,
                "ödeme akışındaki kopya taşınmaz");
            Exists(wrong).Should().BeTrue();
            Seq(wrong).Should().BeGreaterThan(before, "yeniden gönderime konur: yanıt yönlendirmeyi getirir (S7)");
        }

        _sync.RekeyToLocal(wrong, real, pushedThroughSeq: Pushed, Now).Should().Be(RekeyResult.Rekeyed);
        Exists(wrong).Should().BeFalse();
        Refs(real).Should().Be(4);
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// R'yi yerelde satış akışının müşteri taslağı açar (R'nin bu bilgisayarda olmayan siparişi): bekleyen kopya aynı işlemde ele
    /// alınır. Bu yol gönderim filigranını bilmez: kopya yeniden gönderime konur, yanıtın yönlendirmesi taşır (S7).
    /// </summary>
    [Fact]
    public void Satis_taslagi_hedefi_acinca_bekleyen_kopya_yeniden_gonderime_konur_yanit_tasir()
    {
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        var before = Seq(wrong);
        var session = new SalesFeedSession(NewId(), "Akşam yayını", StartedAt: 1_790_980_000, EndedAt: 1_790_985_000,
            Platforms: [Platform], Notes: null, OwnerMachineName: "PC-B", ReleasedAt: 1_790_990_000);
        var order = new SalesFeedOrder(NewId(), session.Id, real, Platform, RealName, DisplayName: null,
            MessageText: "A1 aldım", Code: "A1", Price: 150m, AddedAt: 1_790_980_060, PrintedAt: null, CancelledAt: null,
            CancelReason: null, IsShippingFee: false, IsBackupPromoted: false, IsTentativeBackup: false, ProductId: null,
            ProductVariantId: null, Version: 1, ParentLabelId: null, ShipmentId: null, PrintBatchId: null, PrintSeq: null,
            PriceCorrectedAt: null, PaidPrice: null);

        new SalesFeedRepository(_db, _busy).ApplyItem(new SalesFeedItem(SalesFeedItemKind.Order, 1, null, order, null),
                [session], [new SalesFeedCustomerDraft(real, Platform, RealName, DisplayName: null, PurgedAt: null)],
                new SalesFeedApplyOptions(ApplyShipments: false, CountCatchUpOverwrite: false), Now, Guid.NewGuid())
            .Status.Should().Be(SalesFeedApplyStatus.Applied);

        Exists(real).Should().BeTrue("taslak açıldı");
        Exists(wrong).Should().BeTrue("filigran bu yolda bilinmez: kopya burada taşınmaz");
        Seq(wrong).Should().BeGreaterThan(before, "yeniden gönderime konur: yanıt yönlendirmeyi getirir (S7)");

        _sync.RekeyToLocal(wrong, real, pushedThroughSeq: Pushed, Now).Should().Be(RekeyResult.Rekeyed);
        Exists(wrong).Should().BeFalse();
        Refs(real).Should().Be(5, "T'nin dört başvurusu ve satış akışının etiketi");
        PendingCount().Should().Be(0);
    }

    // ── Kurulum ve okuma ─────────────────────────────────────────────────

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Yerel bir müşteri satırı (asıl kayıt), verilen adla.</summary>
    private string Local(string username)
    {
        var id = NewId();
        _customers.Insert(new Customer(id, Platform, username, DisplayName: null, AvatarUrl: null,
            FirstSeenAt: 100, LastSeenAt: 200, IsBlacklisted: false, BlacklistReason: null, Notes: null,
            TotalLabelsPrinted: 0, TotalAmount: 0m, BlacklistedAt: null, Address: null, Phone: null));
        return id;
    }

    /// <summary>Formdan gelmiş gibi kişisel alanlar (üretilmiş değerlerle; olağan düzenleme, damgalanır).</summary>
    private void Personal(string id)
    {
        using var c = _db.Open();
        c.Execute(@"UPDATE Customer SET FullName = @fullName, Phone = @phone, Email = @email, Tckn = @tckn, Address = @address
                    WHERE Id = @id",
            new
            {
                id, fullName = $"ad-{NewId()}", phone = TestPhone.NewE164(), email = $"e-{NewId()}@example.test",
                tckn = TestTckn.NewValid(), address = $"adres-{NewId()}",
            });
    }

    /// <summary>Satırın adı ve grup birimi verilen damgalarla, kilit altında (damga tetikleyicisi çalışmaz).</summary>
    private void Stamped(string id, string fullName, long fullNameAt, string? groupId, long groupIdAt)
    {
        using var scope = SyncApplyScope.Begin(_db);
        scope.Execute(@"UPDATE Customer SET FullName = @fullName, FullNameChangedAt = @fullNameAt,
                                            GroupId = @groupId, GroupIdChangedAt = @groupIdAt
                        WHERE Id = @id", new { id, fullName, fullNameAt, groupId, groupIdAt });
        scope.Commit();
    }

    /// <summary>Müşteriye bağlı her tablodan bir satır (etiket, kargo dosyası, çekiliş katılımı, ödeme işi). Katılımcı çekilişte
    /// platform + adla tekildir: ikinci müşteri kendi adıyla eklenir.</summary>
    private void SeedRefs(string customerId, string username = WrongName)
    {
        using var c = _db.Open();
        c.Execute("INSERT OR IGNORE INTO StreamSession (Id, StartedAt) VALUES ('s1', 1)");
        c.Execute(@"INSERT OR IGNORE INTO Giveaway (Id, SessionId, Keyword, DurationSeconds, WinnerCount, RandomSeed, StartedAt)
                    VALUES ('g1', 's1', 'k', 60, 1, 'seed', 1)");
        c.Execute(@"INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Price, AddedAt)
                    VALUES (@id, 's1', @customerId, @platform, @username, 'A1', 10, 1)",
            new { id = NewId(), customerId, platform = Platform, username });
        c.Execute("INSERT INTO Shipment (Id, CustomerId, CreatedAt) VALUES (@id, @customerId, 1)",
            new { id = NewId(), customerId });
        c.Execute(@"INSERT INTO GiveawayParticipant (Id, GiveawayId, CustomerId, Platform, Username, EnteredAt)
                    VALUES (@id, 'g1', @customerId, @platform, @username, 1)",
            new { id = NewId(), customerId, platform = Platform, username });
        c.Execute(@"INSERT INTO PaymentJob (Id, CustomerId, ScopeKey, ProductTotal, State, CreatedAt, UpdatedAt)
                    VALUES (@id, @customerId, 'cumulative', '100', 'created', 1, 1)", new { id = NewId(), customerId });
    }

    private static ServerCustomer Server(string id, string username) =>
        new(id, Platform, username, CreatedByShopper: false, new CustomerSyncState { Username = username });

    /// <summary>Ham varlık denetimi (<c>GetById</c> yönlendirmeyi izler).</summary>
    private bool Exists(string id) => Count("SELECT COUNT(*) FROM Customer WHERE Id = @id", new { id }) == 1;

    private int Refs(string customerId) =>
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @customerId", new { customerId })
      + Count("SELECT COUNT(*) FROM Shipment WHERE CustomerId = @customerId", new { customerId })
      + Count("SELECT COUNT(*) FROM GiveawayParticipant WHERE CustomerId = @customerId", new { customerId })
      + Count("SELECT COUNT(*) FROM PaymentJob WHERE CustomerId = @customerId", new { customerId });

    private string? RedirectOf(string fromId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string?>("SELECT ToId FROM CustomerRedirect WHERE FromId = @fromId", new { fromId });
    }

    /// <summary>Bekleyen yönlendirme (göç 055): kaynağın beklediği hedef.</summary>
    private string? PendingOf(string fromId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string?>("SELECT ToId FROM CustomerPendingRedirect WHERE FromId = @fromId", new { fromId });
    }

    private int PendingCount() => Count("SELECT COUNT(*) FROM CustomerPendingRedirect");

    private long Seq(string id)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long>("SELECT SyncSeq FROM Customer WHERE Id = @id", new { id });
    }

    private string? Text(string id, string column)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string?>($"SELECT {column} FROM Customer WHERE Id = @id", new { id });
    }

    private long? Stamp(string id, string column)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long?>($"SELECT {column} FROM Customer WHERE Id = @id", new { id });
    }

    private int Count(string sql, object? p = null)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<int>(sql, p);
    }
}
