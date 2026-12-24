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
/// bekleyen kopyaya da ulaşır. Bütün dal düzeltmesi: bekleyen kopya hiçbir asıl kaydın kimlik sahibi sayılmaz (madde 30); silme
/// kararı kopya bağlanmadan önce inse de kopya bağlanınca boşalır (madde 31). Damgalar unix ms, görülme anları unix s.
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

        _sync.ApplyPurgedCanonical(real, Platform, RealName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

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
    /// Aynı anahtarlı kopyada sonuç değişmez: yönlendirme R'den önce gelir; R inince kopya R'ye taşınır
    /// (<see cref="FeedApplyResult.Rekeyed"/>), bekleyen satır kalmaz. Yol değişti: bekleyen yönlendirmeli kopya artık kimlik
    /// sahibi değildir (madde 30, T19W K2); yönlendirme bekletilirken yerel kimliği emekliye ayrıldı, R'ye bekleyen satırıyla
    /// taşınır (<c>ApplyPending</c>), kimlik sahibi yoluyla değil.
    /// </summary>
    [Fact]
    public void Ayni_anahtarli_bekleyen_kopya_hedef_inince_bekleyen_satiriyla_tasinir()
    {
        const string sameKey = "Ornek_Hesap";
        CustomerIdentity.KeyOf(sameKey).Should().Be(CustomerIdentity.KeyOf(RealName), "ön koşul: anahtar aynı");
        var copy = Local(sameKey);
        SeedRefs(copy, sameKey);
        var real = NewId();
        _sync.ApplyFeedRedirect(copy, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed,
            "bekleyen satır yolu (madde 30)");

        Exists(copy).Should().BeFalse();
        Refs(real).Should().Be(4);
        RedirectOf(copy).Should().Be(real);
        PendingCount().Should().Be(0);
    }

    // ── Bekleyen kopya kimlik sahibi sayılmaz (madde 30, T19W K2, KVKK) ──

    /// <summary>
    /// Madde 30 (a): T bekliyor (T → R, R yerelde yok). Sonra T'nin yazımını taşıyan BAŞKA bir asıl kayıt C akıştan iner: eski
    /// yazımla kayıt olmuş gerçek öbür hesap (spec §11, S5). Bekleyen yönlendirmeli T, kopya olduğu bilinen satırdır ve hiçbir asıl
    /// kaydın kimlik sahibi sayılmaz: yönlendirme bekletilirken T'nin yerel kimliği emekliye ayrıldı (kullanıcı adı ve anahtarı
    /// işaretli, tekil indekse çarpmaz, hiçbir eşleşmeye girmez). C ayrı satır olarak eklenir; T'ye, verisine ve bekleyen
    /// yönlendirmesine dokunulmaz. Eski yazımın yerel sahibi artık C'dir.
    /// </summary>
    [Fact]
    public void Bekleyen_kopya_baska_asil_kaydin_kimlik_sahibi_sayilmaz_C_ayri_satir_eklenir()
    {
        var (wrong, real, wrongPhone) = PendingCopy();
        var (other, otherFullName, otherPhone) = (NewId(), $"ad-{NewId()}", TestPhone.NewE164());

        _sync.ApplyServerCustomer(ServerPerson(other, WrongName, otherFullName, otherPhone), Pushed, Now)
            .Should().Be(FeedApplyResult.Inserted, "bekleyen kopya C'nin kimlik sahibi değil: C ayrı satır olarak eklenir");

        Exists(wrong).Should().BeTrue("T'ye dokunulmaz");
        Refs(wrong).Should().Be(4, "T'nin etiketi, dosyası, çekiliş katılımı ve ödeme işi T'de kalır");
        Text(wrong, "Phone").Should().Be(wrongPhone, "T'nin kişisel verisi C'ye geçmez");
        PendingOf(wrong).Should().Be(real, "T R'yi beklemeyi sürdürür");
        RedirectOf(wrong).Should().BeNull("T hiçbir asıl kayda taşınmadı");
        Text(wrong, "Username").Should().NotBe(WrongName, "T'nin yerel kimliği emekliye ayrıldı");
        Text(wrong, "IdentityKey").Should().NotBe(CustomerIdentity.KeyOf(WrongName));
        Text(other, "Username").Should().Be(WrongName);
        Refs(other).Should().Be(0, "T'nin başvuruları C'ye geçmez");
        (Text(other, "FullName"), Text(other, "Phone")).Should().Be((otherFullName, otherPhone), "C'nin verisi yalnız kendisinin");
        _customers.FindByPlatformAndUsername(Platform, WrongName)!.Id.Should().Be(other, "eski yazımın yerel sahibi C");
    }

    /// <summary>Madde 30 (b): (a)'dan sonra R iner: T bugünkü yolla R'ye taşınır (verisi ve kişisel birimleri R'de), C'ye dokunulmaz.</summary>
    [Fact]
    public void Bekleyen_kopya_C_den_sonra_inen_R_ye_tasinir_C_ye_dokunulmaz()
    {
        var (wrong, real, wrongPhone) = PendingCopy();
        var (other, otherFullName, otherPhone) = (NewId(), $"ad-{NewId()}", TestPhone.NewE164());
        _sync.ApplyServerCustomer(ServerPerson(other, WrongName, otherFullName, otherPhone), Pushed, Now)
            .Should().Be(FeedApplyResult.Inserted);

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        Exists(wrong).Should().BeFalse("T yerelde silinir");
        Refs(real).Should().Be(4, "T'nin etiketi, kargo dosyası, çekiliş katılımı ve ödeme işi R'ye geçer");
        Text(real, "Phone").Should().Be(wrongPhone, "T'nin kişisel birimleri R'ye (aynı kişi)");
        Text(real, "Username").Should().Be(RealName);
        RedirectOf(wrong).Should().Be(real);
        PendingCount().Should().Be(0);
        Refs(other).Should().Be(0, "C'ye dokunulmaz");
        (Text(other, "Username"), Text(other, "FullName"), Text(other, "Phone")).Should().Be((WrongName, otherFullName, otherPhone));
    }

    /// <summary>
    /// Madde 30 (c): (a)'dan sonra R'nin son hâli KVKK silmesi: karar T'yi bekleyen tablodan bulur, T boşalır ve silinmiş R'ye
    /// taşınır. C, T'nin eski yazımını taşısa da R'nin kişisi değildir: ad eşlemesi de bekleyen tablo da onu bulmaz, C'ye dokunulmaz.
    /// </summary>
    [Fact]
    public void Bekleyen_kopya_C_den_sonra_R_silinmis_inerse_T_bosalir_C_ye_dokunulmaz()
    {
        var (wrong, real, _) = PendingCopy();
        var (other, otherFullName, otherPhone) = (NewId(), $"ad-{NewId()}", TestPhone.NewE164());
        _sync.ApplyServerCustomer(ServerPerson(other, WrongName, otherFullName, otherPhone), Pushed, Now)
            .Should().Be(FeedApplyResult.Inserted);
        ScrubOrderTextOn();
        const long purgedAt = Now - 60;

        _customers.RecordPurge(Platform, RealName, purgedAt, out _, out _, customerId: real);
        _sync.ApplyPurgedCanonical(real, Platform, RealName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        Exists(wrong).Should().BeFalse("T silinmiş R'ye taşındı");
        Refs(real).Should().Be(4);
        Stamp(real, "PurgedAt").Should().Be(purgedAt);
        Text(real, "Phone").Should().BeNull("silinmiş asıl kayda kişisel veri taşınmaz");
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @real AND MessageText = ''", new { real }).Should().Be(1,
            "T'nin etiket metni silme kuralıyla boşalır");
        Stamp(other, "PurgedAt").Should().BeNull("C'ye dokunulmaz");
        (Text(other, "Username"), Text(other, "FullName"), Text(other, "Phone")).Should().Be((WrongName, otherFullName, otherPhone));
        Text(other, "DisplayName").Should().NotBe("[Silindi]");
    }

    /// <summary>
    /// Madde 30, kuralın kendisi: bekleyen satırı olan kaynak, adı emekliye ayrılmamış olsa da (ör. emeklilikten önceki bir yazımla
    /// kalmış bekleyen satır) kimlik sahibi sayılmaz. C, T'nin anahtarıyla (harf farkıyla) iner: ayrı satır olarak eklenir, T'ye
    /// dokunulmaz.
    /// </summary>
    [Fact]
    public void Bekleyen_satiri_olan_kaynak_adi_emekli_olmasa_da_kimlik_sahibi_sayilmaz()
    {
        const string spelled = "OrnekHesap";
        CustomerIdentity.KeyOf(spelled).Should().Be(CustomerIdentity.KeyOf(WrongName), "ön koşul: C ile aynı anahtar");
        var wrong = Local(spelled);
        SeedRefs(wrong, spelled);
        var real = NewId();
        using (var c = _db.Open())
            c.Execute("INSERT INTO CustomerPendingRedirect (FromId, ToId, At) VALUES (@wrong, @real, 1)", new { wrong, real });
        var other = NewId();

        _sync.ApplyServerCustomer(Server(other, WrongName), Pushed, Now).Should().Be(FeedApplyResult.Inserted);

        Exists(wrong).Should().BeTrue("bekleyen kaynak C'nin kimlik sahibi değil");
        Refs(wrong).Should().Be(4);
        Refs(other).Should().Be(0);
        PendingOf(wrong).Should().Be(real);
    }

    /// <summary>
    /// Madde 30 (d): aynı anahtarlı OLAĞAN kopya (aynı kimlikte, bekleyen yönlendirmesi olmayan yerel satır; harf farkı ya da birebir
    /// ad) bugünkü yolda kalır: asıl kayıt inince satır kimlik sahibi olarak taşınır (U4, <see cref="FeedApplyResult.Rekeyed"/>).
    /// Emeklilik yalnız bekleyen yönlendirmeli kopyayadır.
    /// </summary>
    [Theory]
    [InlineData("Ornek_Hesap")]
    [InlineData(RealName)]
    public void Ayni_anahtarli_olagan_kopya_kimlik_sahibi_olarak_tasinir(string localName)
    {
        CustomerIdentity.KeyOf(localName).Should().Be(CustomerIdentity.KeyOf(RealName), "ön koşul: anahtar aynı");
        var holder = Local(localName);
        SeedRefs(holder, localName);
        var real = NewId();

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed,
            "kimlik sahibi yolu (U4)");

        Exists(holder).Should().BeFalse();
        Refs(real).Should().Be(4);
        RedirectOf(holder).Should().Be(real);
        Text(real, "Username").Should().Be(RealName);
        PendingCount().Should().Be(0);
    }

    // ── Gönderimin yanıtı da bekletir (madde 73, W7D kaygı 4) ──────────────

    /// <summary>
    /// Madde 73 (a): T gönderildi, gönderimin yanıtı T → R der, R yerelde yok. İstemci T'nin kopya olduğunu öğrendi: madde 30'un
    /// kuralıyla yönlendirme aynı işlemde bekletilir (göç 055) ve T'nin yerel kimliği emekliye ayrılır. Sonuç yine
    /// <see cref="RekeyResult.TargetMissing"/>: T, kişisel verisi ve başvuruları yerinde, hiçbir asıl kayda taşınmadı; kilit altında
    /// yazıldığı için T yeniden gönderime konmaz.
    /// </summary>
    [Fact]
    public void Gonderim_yaniti_hedefi_yerelde_yoksa_yonlendirmeyi_bekletir_T_nin_kimligi_emekli()
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        var phone = Text(wrong, "Phone");
        var seq = Seq(wrong);
        var real = NewId();

        _sync.RekeyToLocal(wrong, real, Pushed, Now).Should().Be(RekeyResult.TargetMissing);

        PendingOf(wrong).Should().Be(real, "yönlendirme bekletilir: R inince bekleyen satırıyla taşınır");
        Text(wrong, "Username").Should().Be(CustomerIdentity.RetiredUsernameOf(WrongName, wrong), "T'nin yerel kimliği emekliye ayrıldı");
        Text(wrong, "IdentityKey").Should().Be(CustomerIdentity.KeyOf(CustomerIdentity.RetiredUsernameOf(WrongName, wrong)));
        Exists(wrong).Should().BeTrue();
        Refs(wrong).Should().Be(4, "T'nin etiketi, dosyası, çekiliş katılımı ve ödeme işi yerinde");
        Text(wrong, "Phone").Should().Be(phone);
        RedirectOf(wrong).Should().BeNull("hiçbir asıl kayda taşınmadı");
        Seq(wrong).Should().Be(seq, "kilit altında: damga ve SyncSeq yazılmaz, T yeniden gönderime konmaz");
    }

    /// <summary>
    /// Madde 73 (b): (a)'dan sonra T'nin yazımını taşıyan BAŞKA bir asıl kayıt C akıştan iner (eski yazımla kayıtlı gerçek öbür hesap,
    /// spec §11, S5). Gönderimin yanıtının beklettiği T kimlik sahibi sayılmaz: C ayrı satır olarak eklenir, T'ye, verisine ve bekleyen
    /// yönlendirmesine dokunulmaz.
    /// </summary>
    [Fact]
    public void Gonderim_yanitinin_beklettigi_kopya_C_nin_kimlik_sahibi_sayilmaz_C_ayri_satir_eklenir()
    {
        var (wrong, real, wrongPhone) = PendingByPushResponse();
        var (other, otherFullName, otherPhone) = (NewId(), $"ad-{NewId()}", TestPhone.NewE164());

        _sync.ApplyServerCustomer(ServerPerson(other, WrongName, otherFullName, otherPhone), Pushed, Now)
            .Should().Be(FeedApplyResult.Inserted, "bekleyen kopya C'nin kimlik sahibi değil: C ayrı satır olarak eklenir");

        Exists(wrong).Should().BeTrue("T'ye dokunulmaz");
        Refs(wrong).Should().Be(4, "T'nin etiketi, dosyası, çekiliş katılımı ve ödeme işi T'de kalır");
        Text(wrong, "Phone").Should().Be(wrongPhone, "T'nin kişisel verisi C'ye geçmez");
        PendingOf(wrong).Should().Be(real, "T R'yi beklemeyi sürdürür");
        RedirectOf(wrong).Should().BeNull("T hiçbir asıl kayda taşınmadı");
        Text(other, "Username").Should().Be(WrongName);
        Refs(other).Should().Be(0, "T'nin başvuruları C'ye geçmez");
        (Text(other, "FullName"), Text(other, "Phone")).Should().Be((otherFullName, otherPhone), "C'nin verisi yalnız kendisinin");
    }

    /// <summary>Madde 73 (c): (b)'den sonra R iner: T bekleyen satırıyla R'ye taşınır (verisi ve kişisel birimleri R'de), C'ye
    /// dokunulmaz.</summary>
    [Fact]
    public void Gonderim_yanitinin_beklettigi_kopya_C_den_sonra_inen_R_ye_tasinir_C_ye_dokunulmaz()
    {
        var (wrong, real, wrongPhone) = PendingByPushResponse();
        var (other, otherFullName, otherPhone) = (NewId(), $"ad-{NewId()}", TestPhone.NewE164());
        _sync.ApplyServerCustomer(ServerPerson(other, WrongName, otherFullName, otherPhone), Pushed, Now)
            .Should().Be(FeedApplyResult.Inserted);

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed,
            "R açılır ve bekleyen yönlendirme aynı işlemde uygulanır");

        Exists(wrong).Should().BeFalse("T yerelde silinir");
        Refs(real).Should().Be(4, "T'nin etiketi, kargo dosyası, çekiliş katılımı ve ödeme işi R'ye geçer");
        Text(real, "Phone").Should().Be(wrongPhone, "T'nin kişisel birimleri R'ye (aynı kişi)");
        Text(real, "Username").Should().Be(RealName);
        RedirectOf(wrong).Should().Be(real);
        PendingCount().Should().Be(0);
        Refs(other).Should().Be(0, "C'ye dokunulmaz");
        (Text(other, "Username"), Text(other, "FullName"), Text(other, "Phone")).Should().Be((WrongName, otherFullName, otherPhone));
    }

    /// <summary>
    /// W7I inceleme S1 (madde 73): gönderimin yanıtı T → R der, R yerelde yok, ama T parti okunduktan SONRA değişti
    /// (<see cref="RekeyResult.Deferred"/>). İstemci yine de T'nin kopya olduğunu öğrendi: akıştaki ertelenen yönlendirme gibi
    /// yönlendirme bekletilir ve T'nin yerel kimliği emekliye ayrılır; T gönderim kuyruğunda kalır. T'nin yazımını taşıyan başka bir
    /// asıl kayıt (C) sonra inerse T onun kimlik sahibi sayılmaz: C'nin silme kararı T'yi (R'nin kişisini ve gönderilmemiş
    /// düzenlemesini) boşaltmaz, C'nin kaydı ayrı satır olarak eklenir ve akış durmaz.
    /// </summary>
    [Theory]
    [InlineData("silme")]
    [InlineData("kayit")]
    public void Gonderim_yaniti_ertelense_de_yonlendirme_bekletilir_ayni_yazimli_C_T_yi_almaz(string arrival)
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        var phone = Text(wrong, "Phone");
        var batchMax = Seq(wrong) - 1;                     // T, gönderilen parti okunduktan sonra değişti
        var real = NewId();

        _sync.RekeyToLocal(wrong, real, batchMax, Now).Should().Be(RekeyResult.Deferred);

        PendingOf(wrong).Should().Be(real, "yönlendirme bekletilir: R inince ya da sonraki yanıtla taşınır");
        Text(wrong, "Username").Should().Be(CustomerIdentity.RetiredUsernameOf(WrongName, wrong), "T'nin yerel kimliği emekliye ayrıldı");
        Seq(wrong).Should().Be(batchMax + 1, "kilit altında: SyncSeq yazılmaz, T gönderim kuyruğunda kalır");

        var other = NewId();
        if (arrival == "silme")
        {
            _customers.RecordPurge(Platform, WrongName, Now - 60, out _, out _, customerId: other);
            Stamp(wrong, "PurgedAt").Should().BeNull("C'nin silme kararı T'ye uygulanmaz: T, R'nin kişisi");
            Text(wrong, "Phone").Should().Be(phone);
        }
        else
        {
            _sync.ApplyServerCustomer(ServerPerson(other, WrongName, $"ad-{NewId()}", TestPhone.NewE164()), batchMax, Now)
                .Should().Be(FeedApplyResult.Inserted, "T, C'nin kimlik sahibi değil: C ayrı satır, akış durmaz");
            Refs(other).Should().Be(0, "T'nin başvuruları C'ye geçmez");
        }
        Exists(wrong).Should().BeTrue();
        Refs(wrong).Should().Be(4);
        PendingOf(wrong).Should().Be(real);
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
    /// Bekleyen kopya R indiğinde gönderilmemiş (SyncSeq filigranın üstünde): Deferred kuralı — taşınmaz, satırı bekler ve kaynak
    /// yeniden gönderime konur (W8D madde 31); kopyanın gönderimi yönlendirmeyi getirir ve yanıt taşır (S7), gönderilmemiş
    /// düzenlemesi kaybolmaz.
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
        Seq(wrong).Should().BeGreaterThan(queued,
            "tutulan kaynak yeniden gönderime konur: filigran sayfa başında okunduktan sonra bir gönderim onu götürmüş ve yanıtı "
            + "hedefi bulamamış olsa da sonraki gönderim götürür (W8D madde 31)");
        PendingOf(wrong).Should().Be(real, "satır bekler");
        _sync.RekeyToLocal(wrong, real, pushedThroughSeq: Pushed, Now).Should().Be(RekeyResult.Rekeyed,
            "gönderimin yanıtı taşır");
        Exists(wrong).Should().BeFalse();
        _customers.GetById(real)!.Notes.Should().Be(note, "kopyanın düzenlemesi asıl kayda geçer");
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// W8D madde 31 (w8 inceleme R4-1): bekleyen kopya kalıcı takılmaz. Akış sayfası gönderim filigranını sayfa başında okur (W0);
    /// T bekler (R yerelde yok) ve W0'a göre gönderilmemiştir (ör. telefonla gruplama). Sayfa uygulanırken müşteri akışının tur
    /// kilidini almayan bir gönderim (zamanlayıcı, satış ya da ödeme ön gönderimi) T'yi götürür; yanıtı T → R der, R henüz yerelde
    /// değildir (<see cref="RekeyResult.TargetMissing"/>) ve filigran T'nin üstüne çıkar. Sayfa sonra R'yi ekler: T, W0'a göre
    /// gönderilmemiş sayılıp tutulur ve yeniden gönderime konur; sonraki gönderimin yanıtı R'yi yerelde bulur, T'yi taşır.
    /// İlerletilmeseydi T bir daha gönderilmez, akış da yönlendirmeyi yeniden vermezdi: kişi o bilgisayarda iki satırda kalırdı.
    /// </summary>
    [Fact]
    public void Sayfa_uygulanirken_araya_giren_gonderim_hedefi_bulamazsa_kopya_sonraki_gonderimde_tasinir()
    {
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "ön koşul: R yerelde yok, T bekler");
        var pageWatermark = Seq(wrong);                      // sayfa başında okunan filigran (W0)
        var note = $"not-{NewId()}";
        _customers.UpdateNotes(wrong, note);
        Seq(wrong).Should().BeGreaterThan(pageWatermark, "ön koşul: T'nin düzenlemesi W0'a göre gönderilmedi");

        var interleaved = _sync.GetForPush(pageWatermark, 100);
        interleaved.Should().Contain(r => r.Id == wrong, "ön koşul: araya giren gönderim T'yi götürür");
        var pushedThrough = interleaved.Max(r => r.SyncSeq);
        _sync.RekeyToLocal(wrong, real, pushedThrough, Now).Should().Be(RekeyResult.TargetMissing,
            "yanıt T → R der, R henüz yerelde yok");

        _sync.ApplyServerCustomer(Server(real, RealName), pageWatermark, Now).Should().Be(FeedApplyResult.Inserted,
            "sayfa W0 ile uygulanır: T gönderilmemiş sayılır, taşınmaz");

        Exists(wrong).Should().BeTrue();
        PendingOf(wrong).Should().Be(real);
        Seq(wrong).Should().BeGreaterThan(pushedThrough, "tutulan kaynak yeniden gönderime konur");
        var next = _sync.GetForPush(pushedThrough, 100);
        next.Should().Contain(r => r.Id == wrong, "sonraki gönderim T'yi götürür");
        _sync.RekeyToLocal(wrong, real, next.Max(r => r.SyncSeq), Now).Should().Be(RekeyResult.Rekeyed,
            "yanıt R'yi artık yerelde bulur ve taşır");
        Exists(wrong).Should().BeFalse();
        Refs(real).Should().Be(4, "T'nin etiketi, dosyası, çekiliş katılımı ve ödeme işi R'ye geçer");
        _customers.GetById(real)!.Notes.Should().Be(note, "T'nin düzenlemesi asıl kayda geçer");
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

    // ── Silme kararı taşınamayan kopyayı da izler (T19W inceleme K1, K3, K4) ──

    /// <summary>
    /// R yerelde; T'nin yönlendirmesi (akıştan ya da gönderimin yanıtından) T'yi hemen taşıyamaz: T ödeme akışında (U13) ya da
    /// gönderilmemiş, partiden sonra değişmiş (S7, M-7). Taşımayı gönderimin yanıtı yapacak; arada R'nin KVKK silmesi inerse karar
    /// T'yi bekleyen satırından bulur (ad ve anahtar eşlemesi bulmaz): kişisel alanlar ve ayar açıkken etiket metni aynı kuralla
    /// boşalır. Silinmiş satır gönderilmez (C6): silinmiş T'yi silinmiş R'ye silme öğesi taşır; ödeme akışı sürerken öğe meşgul
    /// döner, kira bitince taşır.
    /// </summary>
    [Theory]
    [InlineData("akis-odeme-akisinda")]
    [InlineData("akis-gonderilmemis")]
    [InlineData("yanit-odeme-akisinda")]
    [InlineData("yanit-partiden-sonra-degisti")]
    public async Task Hedefi_yerelde_ertelenen_kopyaya_silme_karari_ulasir_kopya_silinmis_asil_kayda_tasinir(string mode)
    {
        var real = NewId();
        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Inserted);
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        ScrubOrderTextOn();
        var lease = mode.EndsWith("odeme-akisinda", StringComparison.Ordinal) ? await _busy.EnterAsync(wrong) : null;

        switch (mode)
        {
            case "akis-odeme-akisinda":
                _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Deferred);
                break;
            case "akis-gonderilmemis":
                _sync.ApplyFeedRedirect(wrong, real, Seq(wrong) - 1, Now).Should().Be(FeedApplyResult.Deferred);
                break;
            case "yanit-odeme-akisinda":
                _sync.RekeyToLocal(wrong, real, Pushed, Now).Should().Be(RekeyResult.Busy);
                break;
            default:
                _sync.RekeyToLocal(wrong, real, Seq(wrong) - 1, Now).Should().Be(RekeyResult.Deferred);
                break;
        }
        Exists(wrong).Should().BeTrue("ön koşul: taşıma ertelendi");
        PendingOf(wrong).Should().Be(real, "kopya taşınana kadar bekleyen satır kalır: arada inen silme onu bulsun");

        const long purgedAt = Now - 60;
        _customers.RecordPurge(Platform, RealName, purgedAt, out var changed, out var labelTexts, customerId: real);

        changed.Should().BeTrue();
        labelTexts.Should().Be(1, "ayar açıkken kopyanın etiket metni de boşalır");
        Stamp(wrong, "PurgedAt").Should().Be(purgedAt, "silme kararı ertelenen kopyaya ulaşır");
        foreach (var column in new[] { "FullName", "Phone", "Email", "Tckn", "Address" })
            Text(wrong, column).Should().BeNull($"{column}: T'nin kişisel alanı silme kuralıyla boşalır");

        if (lease is not null)
        {
            _sync.ApplyPurgedCanonical(real, Platform, RealName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Busy,
                "kopya ödeme akışında: silme öğesi sonraki turda yeniden uygulanır");
            Exists(wrong).Should().BeTrue();
            lease.Dispose();
        }
        _sync.ApplyPurgedCanonical(real, Platform, RealName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed,
            "silinmiş kopya gönderilmez (C6): onu silinmiş asıl kayda silme öğesi taşır");

        Exists(wrong).Should().BeFalse();
        Refs(real).Should().Be(4);
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @real AND MessageText = ''", new { real }).Should().Be(1);
        Text(real, "Phone").Should().BeNull("silinmiş asıl kayda kişisel veri taşınmaz");
        RedirectOf(wrong).Should().Be(real);
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// W8D madde 32 (w8 inceleme R4-2, KVKK): ters sıra — R yerelde ve önce silinir (silme öğesi uygulandı), T'nin yönlendirmesi
    /// (akıştan ya da gönderimin yanıtından) SONRA gelir ve taşıma ertelenir: T gönderilmemiş ya da partiden sonra değişmiş (S7, M-7)
    /// ya da ödeme akışında (U13). Silinmiş asıl kayda bağlanan kopya bağlandığı işlemde boşalır (madde 31'in kuralı yerel hedefte de):
    /// kişisel alanlar, ayar açıkken etiket metni; <c>PurgedAt</c> R'ninki, T'nin yazımına mezar taşı yazılmaz. Boşaltma çağırana
    /// sayılır. Kopya silinmiş sayılır: gönderim onu eler (C6), silinmiş kişinin verisi tele çıkmaz. Kural aynı yerde olduğu için T'yi
    /// yerel silinmiş R'ye zincirle bağlayan yönlendirme de (T, yerelde olmayan X'i bekler; X → R iner, T ödeme akışında olduğu için
    /// taşınamaz) T'yi aynı işlemde boşaltır.
    /// <para>Taşıma aynı oturumda (bütün dal düzeltmesi W9D madde 19, W8D inceleme K1, S1). Meşgul olmayan ertelenen dallarda
    /// (gönderilmemiş, partiden sonra değişmiş) ertelemenin gerekçesi boşaltmayla kalkar: boşalan T aynı işlemde silinmiş R'ye taşınır,
    /// bekleyen satır silinir; taşıma boşaltmayı ikinci kez saymaz. Meşgul dalda bekleyen satır kalır: yerel bakım kira sürerken hedefi
    /// tutar, kira bitince sonraki turda yalnız tutulan hedefi yeniden dener ve T'yi taşır.</para>
    /// <para>W10D madde 10 (W9D inceleme K4): ertelenen dallar meşgul denetiminden önce gelir; T hem gönderilmemiş (ya da partiden sonra
    /// değişmiş) hem ödeme akışındaysa taşınmaz (U13): sonuç <c>Deferred</c>, T boşalır, bekleyen satırı kalır ve silinmiş sayıldığı için
    /// Bump'sız tutulur (SyncSeq değişmez); kira bitince yerel bakım taşır.</para>
    /// </summary>
    [Theory]
    [InlineData("akis-gonderilmemis")]
    [InlineData("akis-odeme-akisinda")]
    [InlineData("akis-gonderilmemis-odeme-akisinda")]
    [InlineData("yanit-partiden-sonra-degisti")]
    [InlineData("yanit-odeme-akisinda")]
    [InlineData("yanit-partiden-sonra-degisti-odeme-akisinda")]
    [InlineData("zincir-odeme-akisinda")]
    public async Task Yerelde_silinmis_asil_kayda_ertelenen_kopya_baglandigi_islemde_bosalir_gonderilmez(string mode)
    {
        var real = NewId();
        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Inserted);
        ScrubOrderTextOn();
        const long purgedAt = Now - 60;
        _customers.RecordPurge(Platform, RealName, purgedAt, out _, out _, customerId: real);
        Stamp(real, "PurgedAt").Should().Be(purgedAt, "ön koşul: R yerelde silinmiş");
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        Stamp(wrong, "PurgedAt").Should().BeNull("ön koşul: karar inişinde T R'ye bağlı değildi");
        var phone = Text(wrong, "Phone");
        var middle = NewId();
        if (mode.StartsWith("zincir", StringComparison.Ordinal))
            _sync.ApplyFeedRedirect(wrong, middle, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "ön koşul: T, yerelde olmayan X'i bekler");
        using var lease = mode.EndsWith("odeme-akisinda", StringComparison.Ordinal) ? await _busy.EnterAsync(wrong) : null;
        var deferredBusy = mode is "akis-gonderilmemis-odeme-akisinda" or "yanit-partiden-sonra-degisti-odeme-akisinda";
        var seqBefore = Seq(wrong);

        int copies, labelTexts;
        switch (mode)
        {
            case "zincir-odeme-akisinda":
                _sync.ApplyFeedRedirect(middle, real, Pushed, Now, out copies, out labelTexts).Should().Be(FeedApplyResult.Ignored,
                    "X → R: T ödeme akışında, taşınmaz");
                break;
            case "akis-gonderilmemis":
                _sync.ApplyFeedRedirect(wrong, real, Seq(wrong) - 1, Now, out copies, out labelTexts)
                    .Should().Be(FeedApplyResult.Rekeyed, "boşalan kopya aynı işlemde taşınır (W9D madde 19)");
                break;
            case "akis-odeme-akisinda":
                _sync.ApplyFeedRedirect(wrong, real, Pushed, Now, out copies, out labelTexts).Should().Be(FeedApplyResult.Deferred);
                break;
            case "akis-gonderilmemis-odeme-akisinda":
                _sync.ApplyFeedRedirect(wrong, real, Seq(wrong) - 1, Now, out copies, out labelTexts).Should().Be(
                    FeedApplyResult.Deferred, "gönderilmemiş dal meşgul denetiminden önce gelir; ödeme akışındaki T yine taşınmaz (U13)");
                break;
            case "yanit-partiden-sonra-degisti":
                _sync.RekeyToLocal(wrong, real, Seq(wrong) - 1, Now, out copies, out labelTexts)
                    .Should().Be(RekeyResult.Rekeyed, "boşalan kopya aynı işlemde taşınır (W9D madde 19)");
                break;
            case "yanit-partiden-sonra-degisti-odeme-akisinda":
                _sync.RekeyToLocal(wrong, real, Seq(wrong) - 1, Now, out copies, out labelTexts).Should().Be(RekeyResult.Deferred,
                    "M-7 dalı meşgul denetiminden önce gelir; ödeme akışındaki T yine taşınmaz (U13)");
                break;
            default:
                _sync.RekeyToLocal(wrong, real, Pushed, Now, out copies, out labelTexts).Should().Be(RekeyResult.Busy);
                break;
        }

        (copies, labelTexts).Should().Be((1, 1),
            "kopya ve etiketinin metni bağlandığı işlemde boşaldı, çağırana sayıldı; aynı işlemdeki taşıma ikinci kez saymaz");
        Count("SELECT COUNT(*) FROM Customer WHERE Phone = @phone", new { phone }).Should().Be(0, "T'nin kişisel verisi yerelde kalmaz");
        Count("SELECT COUNT(*) FROM CustomerPurgeTombstone WHERE Username = @name", new { name = WrongName })
            .Should().Be(0, "T'nin yazımına mezar taşı yazılmaz");
        _sync.GetForPush(0, 1000).Should().NotContain(r => r.Id == wrong && r.Fields.PurgedAt == null,
            "silinmiş sayılır: gönderim satırı eler (C6), kişisel verisi tele çıkmaz");
        if (lease is null)
        {
            // Meşgul olmayan ertelenen dal (W9D madde 19): taşıma oturum içinde, bağlandığı işlemde.
            Exists(wrong).Should().BeFalse("boşalan kopya aynı işlemde silinmiş R'ye taşındı");
            PendingOf(wrong).Should().BeNull("bekleyen satır silindi");
            RedirectOf(wrong).Should().Be(real);
            Refs(real).Should().Be(4, "T'nin etiketi, dosyası, çekiliş katılımı ve ödeme işi R'de");
            Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @real AND MessageText = ''", new { real }).Should().Be(1,
                "ayar açıkken taşınan etiketin metni boş");
            Text(real, "Phone").Should().BeNull("silinmiş asıl kayda kişisel veri taşınmaz");
            return;
        }

        Stamp(wrong, "PurgedAt").Should().Be(purgedAt, "PurgedAt olarak R'ninki yazılır");
        foreach (var column in new[] { "FullName", "Phone", "Email", "Tckn", "Address" })
            Text(wrong, column).Should().BeNull($"{column}: T'nin kişisel alanı silme kuralıyla boşalır");
        Text(wrong, "DisplayName").Should().Be("[Silindi]");
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @wrong AND MessageText = ''", new { wrong }).Should().Be(1,
            "ayar açıkken kopyanın etiket metni de");
        Exists(wrong).Should().BeTrue();
        PendingOf(wrong).Should().Be(real, "meşgul dal: bekleyen satır kalır");
        if (deferredBusy)
            Seq(wrong).Should().Be(seqBefore, "ertelenen dalda silinmiş sayılan T Bump'sız tutulur: yeniden gönderime konmaz");

        // Meşgul dal (W9D madde 19, 22a): silinmiş kopyayı gönderimin yanıtı taşıyamaz (C6). Yerel bakım kira sürerken hedefi tutar;
        // kira bitince sonraki turda yalnız tutulan hedef yeniden denenir (aday taraması yinelenmez: arada takılan başka satıra
        // dokunulmaz) ve kopya taşınır, boşaltma ikinci kez sayılmaz.
        var first = _sync.ApplyStrandedPending(Pushed, Now);
        first.Moved.Should().Be(0, "kira sürüyor");
        first.HeldBusy.Should().Equal(new[] { real }, "kira sürüyor: hedef tutulur");
        Exists(wrong).Should().BeTrue();
        lease.Dispose();
        var strandedTarget = Local(ThirdName);
        var strandedCopy = Local(WrongName + "2");
        PendingRow(strandedCopy, strandedTarget);

        var retry = _sync.ApplyStrandedPending(Pushed, Now, first.HeldBusy);

        (retry.Moved, retry.CopiesScrubbed, retry.LabelTextsScrubbed, retry.Skipped).Should().Be((1, 0, 0, 0),
            "tutulan hedefin kopyası taşındı; boşaltması bağlanırken sayılmıştı");
        retry.HeldBusy.Should().BeEmpty("tutulan hedef kalmadı");
        Exists(wrong).Should().BeFalse("kira bitti: kopya silinmiş R'ye taşındı");
        PendingOf(wrong).Should().BeNull();
        Refs(real).Should().Be(4);
        Text(real, "Phone").Should().BeNull("silinmiş asıl kayda kişisel veri taşınmaz");
        (Exists(strandedCopy), PendingOf(strandedCopy)).Should().Be((true, strandedTarget),
            "yalnız tutulan hedef yeniden denendi: arada takılan satır bakımın taramasına kalır");
    }

    /// <summary>
    /// Bütün dal düzeltmesi W10D madde 7 (W9D inceleme S2, K6): ertelenen dalın sonucu öğenin KENDİ kopyasına bağlıdır. R yerelde
    /// silinmiş; R'yi bekleyen boş bir kopya U takılı (ödeme akışındayken bağlanıp boşaldı, kirası bitti). T'nin yönlendirmesi (akıştan
    /// ya da gönderimin yanıtından) ertelenen dala düşer: T gönderilmemiş ya da partiden sonra değişmiş ve ödeme akışında. T aynı
    /// işlemde boşalır ve tutulur, U ise taşınır. Sonuç <c>Rekeyed</c> değil <c>Deferred</c>: T taşınmadı, bekleyen satırı durur.
    /// </summary>
    [Theory]
    [InlineData("akis")]
    [InlineData("yanit")]
    public async Task Ertelenen_dalda_ayni_hedefin_baska_kopyasi_tasinsa_da_tutulan_kopyanin_sonucu_Deferred(string path)
    {
        var real = NewId();
        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Inserted);
        const long purgedAt = Now - 60;
        _customers.RecordPurge(Platform, RealName, purgedAt, out _, out _, customerId: real);
        var other = Local(WrongName + "2");
        Personal(other);
        using (await _busy.EnterAsync(other))
            _sync.RekeyToLocal(other, real, Pushed, Now).Should().Be(RekeyResult.Busy, "ön koşul: U ödeme akışındayken bağlandı");
        Stamp(other, "PurgedAt").Should().Be(purgedAt, "ön koşul: U boşaldı");
        PendingOf(other).Should().Be(real, "ön koşul: U takılı bekliyor");
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        using var lease = await _busy.EnterAsync(wrong);

        if (path == "akis")
            _sync.ApplyFeedRedirect(wrong, real, Seq(wrong) - 1, Now).Should().Be(FeedApplyResult.Deferred,
                "T taşınmadı: aynı hedefi bekleyen başka bir kopyanın taşınması sonucu değiştirmez");
        else
            _sync.RekeyToLocal(wrong, real, Seq(wrong) - 1, Now).Should().Be(RekeyResult.Deferred,
                "T taşınmadı: aynı hedefi bekleyen başka bir kopyanın taşınması sonucu değiştirmez");

        Exists(other).Should().BeFalse("aynı işlemde U silinmiş R'ye taşındı");
        RedirectOf(other).Should().Be(real);
        Exists(wrong).Should().BeTrue("ödeme akışındaki T taşınmaz (U13)");
        PendingOf(wrong).Should().Be(real, "T'nin bekleyen satırı durur");
        Stamp(wrong, "PurgedAt").Should().Be(purgedAt, "T bağlandığı işlemde silme kuralıyla boşaldı");
    }

    /// <summary>
    /// Bütün dal düzeltmesi W9D madde 20 (W8D inceleme K2; R4-2 bütün yollarda): yerel bakımın hedef senaryosu — eski sürüm R'yi
    /// bekleyen satırı uygulamadan açtı ve silmeyi yalnız ad ve anahtarla uyguladı, karar emekli kopyaya ulaşmadı. Hedef yerelde
    /// silinmiş, kaynak silinmemiş; kaynak gönderilmemiş ya da ödeme akışında. Kaynak tutma kararından ÖNCE silme kuralıyla boşalır
    /// (kişisel alanlar, ayar açıkken etiket metni; <c>PurgedAt</c> hedefinki) ve sayılır. Böylece silinmiş sayılır: ödeme akışındaysa
    /// Bump'sız tutulur (yeniden gönderime konmaz), değilse filigrana bakılmadan taşınır. Gönderilecek yükte kaynağın kişisel verisi yok.
    /// </summary>
    [Theory]
    [InlineData("gonderilmemis")]
    [InlineData("mesgul")]
    public async Task Yerel_bakimda_silinmis_hedefin_silinmemis_kaynagi_tutma_kararindan_once_bosalir_gonderilmez(string mode)
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        ScrubOrderTextOn();
        var (phone, fullName) = (Text(wrong, "Phone"), Text(wrong, "FullName"));
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "ön koşul: R yerelde yok, T bekler");
        Local(RealName, real);
        const long purgedAt = Now - 60;
        _customers.RecordPurge(Platform, RealName, purgedAt);
        Stamp(real, "PurgedAt").Should().Be(purgedAt, "ön koşul: R yerelde silinmiş");
        Stamp(wrong, "PurgedAt").Should().BeNull("ön koşul: karar emekli kopyaya ulaşmadı");
        var before = Seq(wrong);
        using var lease = mode == "mesgul" ? await _busy.EnterAsync(wrong) : null;

        var result = _sync.ApplyStrandedPending(mode == "gonderilmemis" ? before - 1 : Pushed, Now);

        (result.CopiesScrubbed, result.LabelTextsScrubbed).Should().Be((1, 1),
            "kaynak ve etiketinin metni tutma kararından önce silme kuralıyla boşaldı, bir kez sayıldı");
        _sync.GetForPush(0, 1000).Should().NotContain(r => r.Fields.Phone == phone || r.Fields.FullName == fullName,
            "gönderilecek yükte kaynağın kişisel verisi yok");
        Count("SELECT COUNT(*) FROM Customer WHERE Phone = @phone", new { phone }).Should().Be(0);
        if (lease is null)
        {
            result.Moved.Should().Be(1, "silinmiş sayılan kaynak filigrana bakılmadan taşınır");
            result.HeldBusy.Should().BeEmpty();
            Exists(wrong).Should().BeFalse();
            PendingCount().Should().Be(0);
            Refs(real).Should().Be(4);
            Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @real AND MessageText = ''", new { real }).Should().Be(1);
            return;
        }
        result.Moved.Should().Be(0, "ödeme akışındaki kaynak taşınmaz");
        result.HeldBusy.Should().Equal(new[] { real }, "kira bitince hedef yeniden denenir");
        Stamp(wrong, "PurgedAt").Should().Be(purgedAt, "PurgedAt olarak R'ninki yazılır");
        foreach (var column in new[] { "FullName", "Phone", "Email", "Tckn", "Address" })
            Text(wrong, column).Should().BeNull($"{column}: kaynağın kişisel alanı silme kuralıyla boşalır");
        Text(wrong, "DisplayName").Should().Be("[Silindi]");
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @wrong AND MessageText = ''", new { wrong }).Should().Be(1,
            "ayar açıkken kaynağın etiket metni de");
        Seq(wrong).Should().Be(before, "silinmiş kaynak Bump'sız tutulur: yeniden gönderime konmaz");
        PendingOf(wrong).Should().Be(real, "kira bitince taşınır");
    }

    /// <summary>
    /// Bütün dal düzeltmesi W10D madde 11a (W9D inceleme K5; W9D madde 20'nin satış taslağı yolu): R'yi yerelde satış akışının SİLİNMİŞ
    /// taslağı açar (<c>PurgedAt</c> dolu); R'yi bekleyen silinmemiş, gönderilmemiş bir kopya T var (bu yol filigranı bilmez). Taslağın
    /// boşaltması bekleyenlerin uygulanmasından ÖNCE koşar: T tutma kararından önce silme kuralıyla boşalır, silinmiş sayılır ve ödeme
    /// akışında olmadığı için aynı işlemde silinmiş R'ye taşınır. Sıra ters olsaydı T kişisel verisiyle yeniden gönderime konurdu.
    /// </summary>
    [Fact]
    public void Satis_akisinin_silinmis_taslagini_bekleyen_silinmemis_kopya_once_bosalir_sonra_tasinir()
    {
        var (wrong, real, phone) = PendingCopy();
        var fullName = Text(wrong, "FullName");
        Stamp(wrong, "PurgedAt").Should().BeNull("ön koşul: kopya silinmemiş");
        const long purgedAt = Now - 60;
        var session = new SalesFeedSession(NewId(), "Akşam yayını", StartedAt: 1_790_980_000, EndedAt: 1_790_985_000,
            Platforms: [Platform], Notes: null, OwnerMachineName: "PC-B", ReleasedAt: 1_790_990_000);
        var order = new SalesFeedOrder(NewId(), session.Id, real, Platform, RealName, DisplayName: null,
            MessageText: "A1 aldım", Code: "A1", Price: 150m, AddedAt: 1_790_980_060, PrintedAt: null, CancelledAt: null,
            CancelReason: null, IsShippingFee: false, IsBackupPromoted: false, IsTentativeBackup: false, ProductId: null,
            ProductVariantId: null, Version: 1, ParentLabelId: null, ShipmentId: null, PrintBatchId: null, PrintSeq: null,
            PriceCorrectedAt: null, PaidPrice: null);

        new SalesFeedRepository(_db, _busy).ApplyItem(new SalesFeedItem(SalesFeedItemKind.Order, 1, null, order, null),
                [session], [new SalesFeedCustomerDraft(real, Platform, RealName, DisplayName: null, PurgedAt: purgedAt)],
                new SalesFeedApplyOptions(ApplyShipments: false, CountCatchUpOverwrite: false), Now, Guid.NewGuid())
            .Status.Should().Be(SalesFeedApplyStatus.Applied);

        Stamp(real, "PurgedAt").Should().Be(purgedAt, "taslak silinmiş açıldı");
        Exists(wrong).Should().BeFalse("boşalan kopya silinmiş sayılır: filigrana bakılmadan aynı işlemde taşındı");
        PendingOf(wrong).Should().BeNull();
        RedirectOf(wrong).Should().Be(real);
        Refs(real).Should().Be(5, "T'nin dört başvurusu ve satış akışının etiketi");
        Count("SELECT COUNT(*) FROM Customer WHERE Phone = @phone OR FullName = @fullName", new { phone, fullName })
            .Should().Be(0, "T'nin kişisel verisi yerelde kalmaz, silinmiş R'ye de taşınmadı");
        _sync.GetForPush(0, 1000).Should().NotContain(r => r.Fields.Phone == phone || r.Fields.FullName == fullName,
            "gönderilecek yükte T'nin kişisel verisi yok");
    }

    /// <summary>
    /// Bütün dal düzeltmesi W10D madde 11b (W9D inceleme K5; W9D madde 20'nin asıl kayıt ekleme yolu): akıştan inen R'nin adı bir mezar
    /// taşıyla eşleşir (silinmiş kimlik dirilmez), R eklenirken boşalır. R'yi bekleyen silinmemiş kopya T ödeme akışında (U13). Mezar
    /// taşı boşaltması bekleyenlerin uygulanmasından ÖNCE koşar: T tutma kararından önce silme kuralıyla boşalır (<c>PurgedAt</c>
    /// R'ninki), silinmiş sayıldığı için Bump'sız tutulur ve kişisel verisiyle yeniden gönderime girmez. Bu yolun tuttuğu hedef çağırana
    /// dönmez: taşımayı bir sonraki süreç açılışındaki yerel bakım yapar (karar W9D S1/K1).
    /// </summary>
    [Fact]
    public async Task Mezar_tasiyla_bosalan_asil_kaydi_bekleyen_odeme_akisindaki_kopya_once_bosalir_bumpsiz_tutulur()
    {
        var (wrong, real, phone) = PendingCopy();
        var fullName = Text(wrong, "FullName");
        const long purgedAt = Now - 60;
        _customers.RecordPurge(Platform, RealName, purgedAt);          // R yerelde yokken: yalnız mezar taşı
        Stamp(wrong, "PurgedAt").Should().BeNull("ön koşul: karar emekli kopyaya ulaşmadı");
        var before = Seq(wrong);

        using (await _busy.EnterAsync(wrong))
        {
            _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Inserted,
                "ödeme akışındaki kopya taşınmaz");

            Stamp(real, "PurgedAt").Should().Be(purgedAt, "ön koşul: R eklenirken mezar taşıyla boşaldı");
            Stamp(wrong, "PurgedAt").Should().Be(purgedAt, "PurgedAt olarak R'ninki yazılır");
            foreach (var column in new[] { "FullName", "Phone", "Email", "Tckn", "Address" })
                Text(wrong, column).Should().BeNull($"{column}: T'nin kişisel alanı tutma kararından önce silme kuralıyla boşalır");
            Seq(wrong).Should().Be(before, "silinmiş sayılan T Bump'sız tutulur: yeniden gönderime konmaz");
            PendingOf(wrong).Should().Be(real);
            _sync.GetForPush(0, 1000).Should().NotContain(r => r.Fields.Phone == phone || r.Fields.FullName == fullName,
                "gönderilecek yükte T'nin kişisel verisi yok");
        }

        _sync.ApplyStrandedPending(Pushed, Now).Moved.Should().Be(1, "sonraki süreç açılışındaki yerel bakım silinmiş T'yi taşır");
        Exists(wrong).Should().BeFalse();
        Refs(real).Should().Be(4);
        Text(real, "Phone").Should().BeNull("silinmiş asıl kayda kişisel veri taşınmaz");
    }

    /// <summary>
    /// Bütün dal düzeltmesi W9D madde 22(b) (W8D inceleme K5 b): yerel bakımın hedefi yerelde (eski sürüm R'yi bekleyen satırı
    /// uygulamadan açtı); kaynak gönderilmemiş (filigranın üstünde) ya da ödeme akışında. Kaynak taşınmaz, satırı bekler ve yeniden
    /// gönderime konur (SyncSeq artar); sonraki gönderim kaynağı götürür, yanıtı hedefi yerelde bulur ve taşır.
    /// </summary>
    [Theory]
    [InlineData("gonderilmemis")]
    [InlineData("mesgul")]
    public async Task Yerel_bakim_gonderilmemis_ya_da_odeme_akisindaki_kaynagi_tutar_yeniden_gonderime_koyar_yanit_tasir(string mode)
    {
        var (wrong, real, _) = PendingCopy();
        Local(RealName, real);
        var before = Seq(wrong);
        var lease = mode == "mesgul" ? await _busy.EnterAsync(wrong) : null;

        var result = _sync.ApplyStrandedPending(mode == "gonderilmemis" ? before - 1 : Pushed, Now);

        result.Moved.Should().Be(0, "kaynak tutulur");
        result.HeldBusy.Should().Equal(mode == "mesgul" ? new[] { real } : Array.Empty<string>(),
            "yalnız ödeme akışı yüzünden tutulan hedef sonraki turlarda yeniden denenir");
        Exists(wrong).Should().BeTrue();
        PendingOf(wrong).Should().Be(real, "satır bekler");
        Seq(wrong).Should().BeGreaterThan(before, "tutulan kaynak yeniden gönderime konur");
        lease?.Dispose();
        var next = _sync.GetForPush(before, 100);
        next.Should().Contain(r => r.Id == wrong, "sonraki gönderim kaynağı götürür");
        _sync.RekeyToLocal(wrong, real, next.Max(r => r.SyncSeq), Now).Should().Be(RekeyResult.Rekeyed,
            "yanıt hedefi yerelde bulur ve taşır");
        Exists(wrong).Should().BeFalse();
        Refs(real).Should().Be(4);
        PendingCount().Should().Be(0);
    }

    /// <summary>
    /// Kural ihlal edilemez: yönlendirme zinciri bekleyen kopyayı silme kararı ÖNCEDEN inmiş (kopyayı o an tanımayan) bir asıl
    /// kayda bağlar (T → R bekler, R hiç inmedi, sonra R → S; S yerelde silinmiş). Kopya silinmiş S'ye taşınırken etiketinin ve
    /// belirsiz gönderiminin metni aynı işlemde silme kararının kuralıyla boşalır (yalnız ayar açıkken, W2-02): satış akışı var
    /// olan etiketin metnini yazmaz, o an boşalmasa hiç boşalmazdı. Ayar kapalıyken metne dokunulmaz.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Zincirin_bagladigi_silinmis_asil_kayda_tasinan_etiketin_metni_silme_kuraliyla_bosalir(bool scrubOrderText)
    {
        var final = NewId();
        _sync.ApplyServerCustomer(Server(final, ThirdName), Pushed, Now).Should().Be(FeedApplyResult.Inserted);
        if (scrubOrderText) ScrubOrderTextOn();
        _customers.RecordPurge(Platform, ThirdName, Now - 60, out _, out _, customerId: final);
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        var label = LabelOf(wrong);
        PushAttempt(label);
        var middle = NewId();
        _sync.ApplyFeedRedirect(wrong, middle, Pushed, Now).Should().Be(FeedApplyResult.Ignored);

        _sync.ApplyFeedRedirect(middle, final, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed,
            "R → S: R'yi bekleyen kopya yerelde silinmiş S'ye taşınır");

        Exists(wrong).Should().BeFalse();
        Refs(final).Should().Be(4);
        Text(final, "Phone").Should().BeNull("silinmiş asıl kayda kişisel veri taşınmaz");
        var expected = scrubOrderText ? "" : "A1";
        Count("SELECT COUNT(*) FROM Label WHERE Id = @label AND CustomerId = @final AND MessageText = @expected",
            new { label, final, expected }).Should().Be(1, "taşınan etiketin metni silme kuralıyla");
        AttemptText(label).Should().Be(expected, "belirsiz gönderimdeki metin de aynı kuralla");
    }

    /// <summary>
    /// Silme kararının bekleyen zinciri: T → R bekler, R yerelde ama kendisi de S'yi bekler (S hiç inmedi). S'nin silme kararı R'yi
    /// ve R üzerinden T'yi bulur.
    /// </summary>
    [Fact]
    public void Silme_karari_bekleyen_ara_kayit_uzerinden_zincirin_ilk_kopyasina_ulasir()
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        var (real, final) = (NewId(), NewId());
        var unpushed = Seq(wrong) - 1;
        _sync.ApplyFeedRedirect(wrong, real, unpushed, Now).Should().Be(FeedApplyResult.Deferred);
        _sync.ApplyServerCustomer(Server(real, RealName), unpushed, Now).Should().Be(FeedApplyResult.Inserted,
            "ön koşul: gönderilmemiş kopya R inince taşınmaz, bekler");
        _sync.ApplyFeedRedirect(real, final, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "S yerelde yok: R de bekler");
        (PendingOf(wrong), PendingOf(real)).Should().Be((real, final), "ön koşul: zincir bekleyen tabloda");

        _customers.RecordPurge(Platform, ThirdName, Now - 60, out _, out _, customerId: final);

        Stamp(real, "PurgedAt").Should().NotBeNull("R, S'nin bekleyen kopyası");
        Stamp(wrong, "PurgedAt").Should().NotBeNull("T → R → S: T de S'nin kopyası");
        Text(wrong, "Phone").Should().BeNull();
    }

    /// <summary>
    /// Bekleyen satırın hedefi sonradan yerelde başka bir asıl kayda taşındı (T → X bekler; X yerelde R'ye taşındı, kalıcı
    /// yönlendirme X → R): silme kararı hedefi yönlendirme tablosundan çözer (U12), R'nin silinmesi T'ye ulaşır.
    /// </summary>
    [Fact]
    public void Silme_karari_bekleyen_hedefi_yonlendirme_tablosundan_cozer()
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        var (middle, real) = (NewId(), NewId());
        var unpushed = Seq(wrong) - 1;
        _sync.ApplyFeedRedirect(wrong, middle, unpushed, Now).Should().Be(FeedApplyResult.Deferred);
        _sync.ApplyServerCustomer(Server(middle, ThirdName), unpushed, Now).Should().Be(FeedApplyResult.Inserted);
        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Inserted);
        _sync.ApplyFeedRedirect(middle, real, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed, "X yerelde R'ye taşınır");
        (PendingOf(wrong), RedirectOf(middle)).Should().Be((middle, real), "ön koşul: bekleyen satır hâlâ X'i gösterir");

        _customers.RecordPurge(Platform, RealName, Now - 60, out _, out _, customerId: real);

        Stamp(wrong, "PurgedAt").Should().NotBeNull("X → R: T, R'nin kopyası");
        Text(wrong, "Phone").Should().BeNull();
    }

    /// <summary>
    /// Silinmiş asıl kayıt yerelde açılmaz, yerelde onun kimlik sahibi varsa (aynı anahtarlı ayrı satır; karar onu adla boşalttı):
    /// bekleyen kopya boşalmış kalır, satırı da kalır. Açılmayan asıl kaydın Id'si silinmiş asıl kayıt olarak hatırlanır (madde 31,
    /// W7D inceleme S4): sonra ona bağlanan başka bir kopya da bağlandığı işlemde boşalır.
    /// </summary>
    [Fact]
    public void Silinmis_asil_kaydin_kimlik_sahibi_yerelde_varsa_asil_kayit_acilmaz_kopya_bosalmis_kalir_sonra_baglanan_de_bosalir()
    {
        const string sameKey = "Ornek_Hesap";
        CustomerIdentity.KeyOf(sameKey).Should().Be(CustomerIdentity.KeyOf(RealName), "ön koşul: anahtar aynı");
        var holder = Local(sameKey);
        Personal(holder);
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        const long purgedAt = Now - 60;

        _customers.RecordPurge(Platform, RealName, purgedAt, out _, out _, customerId: real);
        _sync.ApplyPurgedCanonical(real, Platform, RealName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Unchanged);

        Exists(real).Should().BeFalse("kimlik sahibi yerelde: silinmiş asıl kayıt açılmaz");
        (Stamp(holder, "PurgedAt"), Stamp(wrong, "PurgedAt")).Should().Be((purgedAt, purgedAt), "ikisi de boşaldı");
        Refs(wrong).Should().Be(4, "kopya yerinde kalır");
        PendingOf(wrong).Should().Be(real, "bekleyen satır kalır");
        PurgedCanonicalAt(real).Should().Be(purgedAt, "açılmayan silinmiş asıl kayıt hatırlanır (madde 31)");

        var late = Local(ThirdName);
        Personal(late);
        _sync.ApplyFeedRedirect(late, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);

        Stamp(late, "PurgedAt").Should().Be(purgedAt, "sonra bağlanan başka bir kopya da bağlandığı işlemde boşalır");
        foreach (var column in new[] { "FullName", "Phone", "Email", "Tckn", "Address" })
            Text(late, column).Should().BeNull($"{column}: sonra bağlanan kopyanın kişisel alanı silme kuralıyla boşalır");
        Exists(real).Should().BeFalse();
    }

    /// <summary>
    /// W7D inceleme K4/S4 (madde 31): silinmiş asıl kaydı bekleyen satırın kaynağı yerelde kalmamış. Silme öğesi asıl kaydı açar ama
    /// taşınacak kopya bulamaz: açılan satır kaldırılır, kaynağı olmayan bekleyen satır silinir ve Id silinmiş asıl kayıt olarak
    /// hatırlanır (işlem bu kez kalıcıdır). Sonra kişisel alanlı yeni bir yerel kopya ona bağlanınca aynı işlemde silme kuralıyla
    /// boşalır (kişisel alanlar, ayar açıkken etiket metni).
    /// </summary>
    [Fact]
    public void Kaynagi_kalmamis_bekleyen_satirda_silinmis_asil_kayit_acilmaz_hatirlanir_sonra_baglanan_kopya_bosalir()
    {
        var real = NewId();
        using (var c = _db.Open())
            c.Execute("INSERT INTO CustomerPendingRedirect (FromId, ToId, At) VALUES (@gone, @real, 1)", new { gone = NewId(), real });
        const long purgedAt = Now - 60;
        _customers.RecordPurge(Platform, RealName, purgedAt, out _, out _, customerId: real);

        _sync.ApplyPurgedCanonical(real, Platform, RealName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Unchanged,
            "taşınacak kopya yok");

        Exists(real).Should().BeFalse("açılan satır kaldırılır");
        PendingCount().Should().Be(0, "kaynağı kalmamış bekleyen satır silinir");
        PurgedCanonicalAt(real).Should().Be(purgedAt, "Id silinmiş asıl kayıt olarak hatırlanır");

        var late = Local(WrongName);
        Personal(late);
        SeedRefs(late);
        ScrubOrderTextOn();
        _sync.ApplyFeedRedirect(late, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);

        Stamp(late, "PurgedAt").Should().Be(purgedAt, "silinmiş asıl kayda sonra bağlanan kopya aynı işlemde boşalır");
        foreach (var column in new[] { "FullName", "Phone", "Email", "Tckn", "Address" })
            Text(late, column).Should().BeNull($"{column}: kopyanın kişisel alanı silme kuralıyla boşalır");
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @late AND MessageText = ''", new { late }).Should().Be(1,
            "ayar açıkken kopyanın etiket metni de");
        PendingOf(late).Should().Be(real);
        Exists(real).Should().BeFalse();
    }

    /// <summary>
    /// Silme anında tek bekleyen kopya ödeme akışında (U13): karar kopyayı boşaltır ama taşıma olmaz — açılan asıl kayıt geri
    /// alınır, sonuç meşgul (akış öğede kalır). Kira bitince aynı öğe asıl kaydı silinmiş satır olarak açar ve kopyayı taşır.
    /// </summary>
    [Fact]
    public async Task Silme_aninda_odeme_akisindaki_tek_kopya_asil_kaydi_acmaz_kira_bitince_tasinir()
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        const long purgedAt = Now - 60;
        var lease = await _busy.EnterAsync(wrong);

        _customers.RecordPurge(Platform, RealName, purgedAt, out _, out _, customerId: real);
        _sync.ApplyPurgedCanonical(real, Platform, RealName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Busy);

        Exists(real).Should().BeFalse("hiçbir kopya taşınamadı: açılan satır geri alındı");
        Stamp(wrong, "PurgedAt").Should().Be(purgedAt, "karar yine de uygulandı");
        Refs(wrong).Should().Be(4);
        PendingOf(wrong).Should().Be(real);

        lease.Dispose();
        _sync.ApplyPurgedCanonical(real, Platform, RealName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        Exists(wrong).Should().BeFalse();
        Stamp(real, "PurgedAt").Should().Be(purgedAt);
        Refs(real).Should().Be(4);
        PendingCount().Should().Be(0);
    }

    // ── Silme kararı bağlamadan önce inerse (madde 31, T19W K7) ───────────

    /// <summary>
    /// Madde 31: zincirin son asıl kaydı S'nin silme öğesi, kopyanın S'ye bağlanmasından ÖNCE iner (sunucu sırasına güvenilmez:
    /// silinmişliği ve zincirin yeniden yönlendirmesini tek kayıtta yazan iş rowversion sırasını sabitlemez). Karar inişinde T S'ye
    /// bağlı değil: ad eşlemesi de bekleyen tablo da onu bulmaz, S'yi bekleyen kopya olmadığı için S yerelde açılmaz. S'nin Id'si
    /// yerelde silinmiş asıl kayıt olarak hatırlanır; sonra T → S gelince T aynı işlemde silme kuralıyla boşalır (kişisel alanlar,
    /// ayar açıkken etiket metni). Kopya gönderilmemişken de (ertelenen dal) aynı; T'nin yazımına mezar taşı yazılmaz.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Silme_ogesi_baglamadan_once_inerse_kopya_baglaninca_bosalir(bool copyPushed)
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        ScrubOrderTextOn();
        var final = NewId();
        const long purgedAt = Now - 60;
        _customers.RecordPurge(Platform, ThirdName, purgedAt, out _, out _, customerId: final);
        _sync.ApplyPurgedCanonical(final, Platform, ThirdName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Unchanged,
            "S'yi bekleyen kopya yok: S yerelde açılmaz");
        Stamp(wrong, "PurgedAt").Should().BeNull("ön koşul: karar inişinde T S'ye bağlı değil");

        _sync.ApplyFeedRedirect(wrong, final, copyPushed ? Pushed : Seq(wrong) - 1, Now)
            .Should().Be(copyPushed ? FeedApplyResult.Ignored : FeedApplyResult.Deferred);

        Stamp(wrong, "PurgedAt").Should().Be(purgedAt, "silinmiş asıl kayda bağlanan kopya aynı işlemde boşalır");
        foreach (var column in new[] { "FullName", "Phone", "Email", "Tckn", "Address" })
            Text(wrong, column).Should().BeNull($"{column}: T'nin kişisel alanı silme kuralıyla boşalır");
        Text(wrong, "DisplayName").Should().Be("[Silindi]");
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @wrong AND MessageText = ''", new { wrong }).Should().Be(1,
            "ayar açıkken kopyanın etiket metni de");
        Count("SELECT COUNT(*) FROM CustomerPurgeTombstone WHERE Username = @name", new { name = WrongName })
            .Should().Be(0, "T'nin yazımına mezar taşı yazılmaz");
        PendingOf(wrong).Should().Be(final);
        Exists(final).Should().BeFalse();
    }

    /// <summary>
    /// Madde 31, zincir: T → R bekler (R hiç inmedi); S'nin silme öğesi R → S'den ÖNCE iner. Karar T'yi bulmaz (bekleyen satır yerelde
    /// olmayan R'yi gösterir); R → S gelince bekleyen satır S'ye yönelir ve T aynı işlemde boşalır. Düzleşmiş T → S de gelir: T boş kalır.
    /// </summary>
    [Fact]
    public void Zincirde_silme_ogesi_ara_kaydin_baglanmasindan_once_inerse_kopya_bosalir()
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        ScrubOrderTextOn();
        var (middle, final) = (NewId(), NewId());
        _sync.ApplyFeedRedirect(wrong, middle, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "R yerelde yok: T bekler");
        const long purgedAt = Now - 60;
        _customers.RecordPurge(Platform, ThirdName, purgedAt, out _, out _, customerId: final);
        _sync.ApplyPurgedCanonical(final, Platform, ThirdName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Unchanged);
        Stamp(wrong, "PurgedAt").Should().BeNull("ön koşul: karar inişinde T'nin zinciri S'ye varmıyor");

        _sync.ApplyFeedRedirect(middle, final, Pushed, Now).Should().Be(FeedApplyResult.Ignored);

        Stamp(wrong, "PurgedAt").Should().Be(purgedAt, "R → S: zincirin bağladığı T aynı işlemde boşalır");
        foreach (var column in new[] { "FullName", "Phone", "Email", "Tckn", "Address" })
            Text(wrong, column).Should().BeNull($"{column}: T'nin kişisel alanı silme kuralıyla boşalır");
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @wrong AND MessageText = ''", new { wrong }).Should().Be(1);
        PendingOf(wrong).Should().Be(final);

        _sync.ApplyFeedRedirect(wrong, final, Pushed, Now).Should().Be(FeedApplyResult.Ignored);
        Stamp(wrong, "PurgedAt").Should().Be(purgedAt);
        Text(wrong, "Phone").Should().BeNull();
        Exists(final).Should().BeFalse();
    }

    /// <summary>
    /// Madde 72 (W7D inceleme K5): geç bağlanan kopyanın KVKK boşaltması çağırana sayılır. Kopyayı silme kararı önceden inmiş (yerelde
    /// açılmamış) asıl kayda bağlayan her yol boşalan kopya ve metni boşalan etiket sayısını verir: akıştaki yönlendirme (kopya
    /// gönderilmemişken ertelenen dalı dahil), gönderimin yanıtı (madde 73; kopya partiden sonra değiştiyse ertelenen dalı dahil,
    /// W7I inceleme S1, K6) ve bekleyen satırı yeni hedefe yönelten zincir yönlendirmesi. Çağıran servis sayıları turun günlüğüne
    /// yazar. Tekrarı yeni bir şey yapmaz ve sayılmaz.
    /// </summary>
    [Theory]
    [InlineData("akis")]
    [InlineData("akis-gonderilmemis")]
    [InlineData("yanit")]
    [InlineData("yanit-partiden-sonra-degisti")]
    [InlineData("zincir")]
    public void Gec_baglanan_kopyanin_bosaltilmasi_cagirana_sayilir_tekrari_sayilmaz(string path)
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        ScrubOrderTextOn();
        var unpushed = Seq(wrong) - 1;                     // kopya gönderilmemiş / partiden sonra değişmiş
        var (middle, final) = (NewId(), NewId());
        if (path == "zincir")
            _sync.ApplyFeedRedirect(wrong, middle, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "ön koşul: T, yerelde olmayan R'yi bekler");
        const long purgedAt = Now - 60;
        _customers.RecordPurge(Platform, ThirdName, purgedAt, out _, out _, customerId: final);
        _sync.ApplyPurgedCanonical(final, Platform, ThirdName, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Unchanged,
            "ön koşul: asıl kayıt yerelde açılmadı, silinmiş asıl kayıt olarak hatırlandı");
        Stamp(wrong, "PurgedAt").Should().BeNull("ön koşul: karar inişinde kopya ona bağlı değil");

        (int Copies, int LabelTexts) Bind()
        {
            int copies, labelTexts;
            switch (path)
            {
                case "akis":
                    _sync.ApplyFeedRedirect(wrong, final, Pushed, Now, out copies, out labelTexts).Should().Be(FeedApplyResult.Ignored);
                    break;
                case "akis-gonderilmemis":
                    _sync.ApplyFeedRedirect(wrong, final, unpushed, Now, out copies, out labelTexts)
                        .Should().Be(FeedApplyResult.Deferred);
                    break;
                case "yanit":
                    _sync.RekeyToLocal(wrong, final, Pushed, Now, out copies, out labelTexts).Should().Be(RekeyResult.TargetMissing);
                    break;
                case "yanit-partiden-sonra-degisti":
                    _sync.RekeyToLocal(wrong, final, unpushed, Now, out copies, out labelTexts).Should().Be(RekeyResult.Deferred);
                    break;
                default:
                    _sync.ApplyFeedRedirect(middle, final, Pushed, Now, out copies, out labelTexts).Should().Be(FeedApplyResult.Ignored);
                    break;
            }
            return (copies, labelTexts);
        }

        Bind().Should().Be((1, 1), "kopya ve etiketinin metni bu bağlamayla silme kuralıyla boşaldı");
        Stamp(wrong, "PurgedAt").Should().Be(purgedAt);
        Text(wrong, "Phone").Should().BeNull();
        Bind().Should().Be((0, 0), "tekrarı yeni bir şey yapmaz ve sayılmaz");
    }

    /// <summary>
    /// W7I inceleme S2, K4 (madde 72'nin amacı): kopya yerelde VAR OLAN silinmiş asıl kayda taşınırken etiket metni silme kuralıyla
    /// boşalır (T19W inceleme K1). Bu boşaltma da çağırana sayılır: akıştaki yönlendirme, gönderimin yanıtı ve bekleyen satırı yerel
    /// hedefe bağlayan zincir yönlendirmesi (S'nin silme öğesi R → S'den önce indi, karar T'yi bulmadı). Kopyanın kişisel verisi de
    /// düşer (silinmiş kayda yazılmaz, kopya satırı silinir): silme kuralının bu kopyaya uygulanışıdır, o da sayılır (W8D madde 34,
    /// w7b W7I R1).
    /// </summary>
    [Theory]
    [InlineData("akis")]
    [InlineData("yanit")]
    [InlineData("zincir")]
    public void Yerelde_silinmis_asil_kayda_tasinan_kopya_ve_etiket_metni_cagirana_sayilir(string path)
    {
        var final = NewId();
        _sync.ApplyServerCustomer(Server(final, ThirdName), Pushed, Now).Should().Be(FeedApplyResult.Inserted);
        ScrubOrderTextOn();
        _customers.RecordPurge(Platform, ThirdName, Now - 60, out _, out _, customerId: final);
        Stamp(final, "PurgedAt").Should().NotBeNull("ön koşul: asıl kayıt yerelde silinmiş");
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        var middle = NewId();
        if (path == "zincir")
            _sync.ApplyFeedRedirect(wrong, middle, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "ön koşul: T, yerelde olmayan R'yi bekler");

        int copies, labelTexts;
        switch (path)
        {
            case "akis":
                _sync.ApplyFeedRedirect(wrong, final, Pushed, Now, out copies, out labelTexts).Should().Be(FeedApplyResult.Rekeyed);
                break;
            case "yanit":
                _sync.RekeyToLocal(wrong, final, Pushed, Now, out copies, out labelTexts).Should().Be(RekeyResult.Rekeyed);
                break;
            default:
                _sync.ApplyFeedRedirect(middle, final, Pushed, Now, out copies, out labelTexts).Should().Be(FeedApplyResult.Rekeyed,
                    "R → S: R'yi bekleyen kopya yerelde silinmiş S'ye taşınır");
                break;
        }

        (copies, labelTexts).Should().Be((1, 1),
            "kopya taşınıp silindi, kişisel verisi silinmiş kayda yazılmadı; etiketinin metni silme kuralıyla boşaldı; ikisi de sayıldı");
        Exists(wrong).Should().BeFalse();
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @final AND MessageText = ''", new { final }).Should().Be(1);
        Text(final, "Phone").Should().BeNull("silinmiş asıl kayda kişisel veri taşınmaz");
    }

    // ── Bekleyen satırlar tablo taranmadan okunur (W7I inceleme K1) ───────

    /// <summary>
    /// W7I inceleme K1: asıl kayıt yerelde açılınca bekleyen satırlar tablo taranmadan, yalnız hedefe çözülebilenler dizinle okunarak
    /// uygulanır. Sonuç eski tam taramayla (her satırın hedefi ileri çözümle, U12) birebir aynı: zincirsiz (T → R), kalıcı
    /// yönlendirmeli (T → X, X → R), çözümün derinlik sınırında (8 adım taşınır, 9 adım taşınmaz), taşınan kopyayı bekleyen (sonraki
    /// geçişte gelir), kaynağı kalmamış (satırı silinir) ve ilgisiz bekleyen satır.
    /// </summary>
    [Fact]
    public void Bekleyen_satirlar_yalniz_hedefe_cozulenlerden_okunur_sonuc_eski_tam_taramayla_ayni()
    {
        var real = NewId();
        var chain = RedirectChainTo(real, hops: 9);        // chain[k]: R'ye k + 1 adım
        var direct = Local("dogrudan_kopya");
        var viaRedirect = Local("zincirli_kopya");
        var atLimit = Local("sinirdaki_kopya");
        var beyondLimit = Local("sinir_otesi_kopya");
        var dependent = Local("bagimli_kopya");
        var unrelated = Local("ilgisiz_kopya");
        var (gone, elsewhere) = (NewId(), NewId());
        PendingRow(direct, real);
        PendingRow(viaRedirect, chain[0]);
        PendingRow(atLimit, chain[7]);
        PendingRow(beyondLimit, chain[8]);
        PendingRow(dependent, direct);
        PendingRow(unrelated, elsewhere);
        PendingRow(gone, real);
        OldScanSelects(real).Should().BeEquivalentTo(new[] { direct, viaRedirect, atLimit, gone },
            "ön koşul: eski tam taramanın ilk geçişte seçtikleri (hedefi ileri çözümle R'ye varan satırlar)");

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        foreach (var moved in new[] { direct, viaRedirect, atLimit, dependent })
        {
            Exists(moved).Should().BeFalse("taşındı");
            RedirectOf(moved).Should().Be(real);
        }
        (Exists(beyondLimit), PendingOf(beyondLimit)).Should().Be((true, chain[8]), "9 adım: ileri çözüm R'ye varmaz, satır bekler");
        (Exists(unrelated), PendingOf(unrelated)).Should().Be((true, elsewhere), "ilgisiz satıra dokunulmaz");
        PendingOf(gone).Should().BeNull("kaynağı kalmamış satır silinir");
        PendingCount().Should().Be(2);
    }

    /// <summary>
    /// W7I inceleme K1: silme kararının bekleyen kopya araması (<c>CustomerRepository.PendingCopiesOf</c>) tabloyu taramaz, asıl
    /// kayıttan geriye yürür. Bulduğu küme eski tam taramanın kümesiyle birebir aynı (her satırın hedefinden ileri yürüyüş: önce
    /// kalıcı yönlendirme, çözülen Id bekleyen bir kaynaksa onun hedefi): zincirsiz, kalıcı yönlendirmeli, bekleyen ara kayıt
    /// üzerinden, ikisi birden, derinlik sınırında; sınır ötesi, döngü ve ilgisiz satırlar dışarıda.
    /// </summary>
    [Fact]
    public void Silme_kararinin_bekleyen_kopya_aramasi_eski_tam_taramayla_ayni_kumeyi_bulur()
    {
        var canonical = NewId();
        var chain = RedirectChainTo(canonical, hops: 9);
        var direct = Local("dogrudan_kopya");
        var viaRedirect = Local("zincirli_kopya");
        var viaPending = Local("bekleyen_ara_kopya");
        var mixed = Local("karma_kopya");
        var atLimit = Local("sinirdaki_kopya");
        var beyondLimit = Local("sinir_otesi_kopya");
        var (loopA, loopB) = (Local("dongu_a"), Local("dongu_b"));
        var unrelated = Local("ilgisiz_kopya");
        var dangling = Local("ilgisiz_ara_kopya");
        var (hop, elsewhere) = (NewId(), NewId());
        PendingRow(direct, canonical);
        PendingRow(viaRedirect, chain[0]);
        PendingRow(viaPending, direct);                    // bekleyen kaynak üzerinden
        RedirectRow(hop, viaPending);
        PendingRow(mixed, hop);                            // kalıcı yönlendirme, sonra bekleyen kaynak
        PendingRow(atLimit, chain[7]);
        PendingRow(beyondLimit, chain[8]);
        PendingRow(loopA, loopB);
        PendingRow(loopB, loopA);
        PendingRow(unrelated, elsewhere);
        PendingRow(dangling, unrelated);
        var copies = new[] { direct, viaRedirect, viaPending, mixed, atLimit };
        OldPendingCopiesOf(canonical).Should().BeEquivalentTo(copies, "ön koşul: eski tam taramanın kümesi");

        _customers.RecordPurge(Platform, "silinen_hesap", Now - 60, out _, out _, customerId: canonical);

        using var c = _db.Open();
        c.Query<string>("SELECT Id FROM Customer WHERE PurgedAt IS NOT NULL").Should().BeEquivalentTo(copies,
            "karar yalnız eski taramanın bulduğu kopyaları boşaltır");
    }

    // ── Emekli ad yalnız yerel bir işarettir (W7D inceleme K1, K3, S3) ────

    /// <summary>
    /// W7D inceleme K1 (KVKK, R12-D01'in gerilemesi): aynı kimlikli YouTube kopyası T (kullanıcı adı kanal kimliği, görünen adı
    /// @tanıtıcı) R'yi bekler, R yerelde yok; bekleyen satır yazılırken T'nin yerel kimliği emekliye ayrıldı. Akış R'nin silme
    /// öğesini getirir (pull servisinin sırası: karar, sonra silinmiş asıl kaydın açılışı). Karar tanıtıcı köprüsünü emekli
    /// kopyanın özgün adıyla da okur: tanıtıcıya mezar taşı yazılır. Silmeden önce kabul edilmiş ama sonra uygulanan, kanal
    /// kimliği taşımayan form tanıtıcı adına satır açar ve o satır boşaltılmış doğar.
    /// </summary>
    [Fact]
    public void Emekli_ayni_kimlikli_YouTube_kopyasinin_taniticisi_silme_kararina_girer_sonraki_form_bosalir()
    {
        var channel = "UC" + NewId()[..22];
        var copy = NewId();
        _customers.Insert(new Customer(copy, "youtube", channel, "@ornekhesap", AvatarUrl: null,
            FirstSeenAt: 100, LastSeenAt: 200, IsBlacklisted: false, BlacklistReason: null, Notes: null,
            TotalLabelsPrinted: 0, TotalAmount: 0m, BlacklistedAt: null, Address: null, Phone: null));
        var real = NewId();
        _sync.ApplyFeedRedirect(copy, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "ön koşul: R yerelde yok, kopya bekler");
        Text(copy, "Username").Should().NotBe(channel, "ön koşul: kopyanın yerel kimliği emekliye ayrıldı");
        const long purgedAt = Now - 60;

        _customers.RecordPurge("youtube", channel, purgedAt, out _, out _, customerId: real);
        _sync.ApplyPurgedCanonical(real, "youtube", channel, purgedAt, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        Count("SELECT COUNT(*) FROM CustomerPurgeTombstone WHERE Platform = 'youtube' AND Username = 'ornekhesap'")
            .Should().Be(1, "tanıtıcı köprüsü emekli kopyanın özgün adıyla okunur (R12-D01)");
        _customers.UpsertPersonFromIntake(new (string, string, string?)[] { ("youtube", "OrnekHesap", null) },
            $"ad-{NewId()}", $"adres-{NewId()}", TestPhone.NewE164(), email: null, tckn: null, whatsAppConsent: false,
            smsConsent: true, nowUnix: Now, formId: Guid.NewGuid(), submittedAtMs: (Now - 3_600) * 1_000);
        Count(@"SELECT COUNT(*) FROM Customer WHERE Platform = 'youtube'
                  AND (Phone IS NOT NULL OR FullName IS NOT NULL OR Address IS NOT NULL)")
            .Should().Be(0, "silinen kanalın tanıtıcısı adına korunmasız kişisel veri satırı doğmaz");
    }

    /// <summary>
    /// W7D inceleme K1'in karşı kontrolü: tanıtıcı köprüsü yalnız silinen kimliğin emekli kopyasını okur. Farklı anahtarlı
    /// emekli kopyanın (başka yazım) görünen adına mezar taşı yazılmaz.
    /// </summary>
    [Fact]
    public void Farkli_kimlikli_emekli_kopyanin_gorunen_adi_silme_kararina_girmez()
    {
        var channel = "UC" + NewId()[..22];
        var other = "UC" + NewId()[..22];
        var copy = NewId();
        _customers.Insert(new Customer(copy, "youtube", other, "@baskahesap", AvatarUrl: null,
            FirstSeenAt: 100, LastSeenAt: 200, IsBlacklisted: false, BlacklistReason: null, Notes: null,
            TotalLabelsPrinted: 0, TotalAmount: 0m, BlacklistedAt: null, Address: null, Phone: null));
        var real = NewId();
        _sync.ApplyFeedRedirect(copy, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored);

        _customers.RecordPurge("youtube", channel, Now - 60, out _, out _, customerId: NewId());

        Count("SELECT COUNT(*) FROM CustomerPurgeTombstone WHERE Platform = 'youtube' AND Username = 'baskahesap'")
            .Should().Be(0, "başka kimliğin görünen adı kararın kapsamında değil");
    }

    /// <summary>
    /// W7D inceleme K3: emekli ad cihazdan çıkmaz. Bekleyen kopya gönderime düşerse (ödeme akışı yüzünden yeniden gönderime kondu,
    /// kopya düzenlendi ya da gönderim imleci lisans değişince ya da sunucu yedekten dönünce baştan alındı) özgün adıyla gider:
    /// Id'yi bilen sunucu adı zaten yok sayar, bilmeyen sunucu emekli adla yeni bir asıl kayıt açmaz. Yerel satır emekli adını korur.
    /// </summary>
    [Fact]
    public void Emekli_kopya_gonderimde_ozgun_adiyla_gider_yerel_satir_emekli_kalir()
    {
        var (wrong, _, _) = PendingCopy();
        Text(wrong, "Username").Should().NotBe(WrongName, "ön koşul: yerel kimlik emekli");

        _sync.GetForPush(0, 100).Single(r => r.Id == wrong).Username.Should().Be(WrongName, "tele özgün ad çıkar");

        Text(wrong, "Username").Should().NotBe(WrongName, "yerel satır emekli adını korur");
    }

    /// <summary>
    /// W7D inceleme S3: emekli adın değişmezleri, ertelenen dalda (kopya gönderilmemiş, hedef yerelde yok). Ad sunucu sınırını
    /// aşmaz (önek gerekirse kırpılır), <c>"#" + Id</c> ile biter, vekil çifti bölünmez, satır gönderilebilir kalır; ikinci bekletme
    /// adı değiştirmez. Gönderim özgün adı götürür; özgün ad sınıra sığmak için kırpıldıysa (95 karakterden uzun) kırpılmış önek.
    /// </summary>
    [Theory]
    [InlineData(95, false)]
    [InlineData(96, false)]
    [InlineData(128, false)]
    [InlineData(96, true)]    // 94 ve 95. birimler bir vekil çifti: kesim çiftin önünden
    public void Emekli_ad_sunucu_sinirini_asmaz_vekil_ciftini_bolmez_tekrari_zararsiz(int length, bool surrogateAtCut)
    {
        var name = surrogateAtCut
            ? new string('a', length - 2) + "\uD83D\uDE00"
            : new string('a', length);
        name.Length.Should().Be(length, "ön koşul");
        var wrong = Local(name);
        var real = NewId();

        _sync.ApplyFeedRedirect(wrong, real, pushWatermark: Seq(wrong) - 1, Now).Should().Be(FeedApplyResult.Deferred);

        var retired = Text(wrong, "Username")!;
        retired.Length.Should().BeLessThanOrEqualTo(ServerCustomerRule.MaxUsernameLength);
        retired.Should().EndWith("#" + wrong);
        HasLoneSurrogate(retired).Should().BeFalse("vekil çifti bölünmez");
        ServerCustomerRule.IsServerAcceptable(Platform, retired).Should().BeTrue("satırın sunucu sınırı emeklilikle değişmez");
        name.Should().StartWith(retired[..^(wrong.Length + 1)], "önek özgün adın başıdır");

        _sync.ApplyFeedRedirect(wrong, real, pushWatermark: Seq(wrong) - 1, Now).Should().Be(FeedApplyResult.Deferred);
        Text(wrong, "Username").Should().Be(retired, "tekrarı zararsız: emekli ad değişmez");

        var pushed = _sync.GetForPush(0, 100).Single(r => r.Id == wrong).Username;
        ServerCustomerRule.IsServerAcceptable(Platform, pushed).Should().BeTrue();
        if (length <= ServerCustomerRule.MaxUsernameLength - (wrong.Length + 1))
            pushed.Should().Be(name, "sığan ad özgün hâliyle gider");
        else
            pushed.Should().Be(retired[..^(wrong.Length + 1)], "kırpılmış ad öneğiyle gider");
        PendingOf(wrong).Should().Be(real);
    }

    // ── Kurulum ve okuma ─────────────────────────────────────────────────

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Yerel bir müşteri satırı (asıl kayıt), verilen adla (ve verildiyse o Id'yle).</summary>
    private string Local(string username, string? id = null)
    {
        id ??= NewId();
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

    /// <summary>Kişisel birimleri damgalı sunucu asıl kaydı (madde 30'un C'si: eski yazımla kayıtlı gerçek öbür hesap).</summary>
    private static ServerCustomer ServerPerson(string id, string username, string fullName, string phone) =>
        new(id, Platform, username, CreatedByShopper: false, new CustomerSyncState
        {
            Username = username, FullName = fullName, FullNameChangedAt = T1, Phone = phone, PhoneChangedAt = T1,
        });

    /// <summary>Madde 30'un başlangıcı: formdan açılmış yerel T (kişisel alanlar, dört başvuru), yönlendirmesi T → R bekliyor
    /// (R yerelde yok).</summary>
    private (string Wrong, string Real, string? WrongPhone) PendingCopy()
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        var real = NewId();
        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Ignored, "ön koşul: R yerelde yok, T bekler");
        return (wrong, real, Text(wrong, "Phone"));
    }

    /// <summary>Madde 73'ün başlangıcı: <see cref="PendingCopy"/> gibi, ama yönlendirmeyi gönderimin yanıtı getirdi (T gönderildi,
    /// R yerelde yok).</summary>
    private (string Wrong, string Real, string? WrongPhone) PendingByPushResponse()
    {
        var wrong = Local(WrongName);
        Personal(wrong);
        SeedRefs(wrong);
        var real = NewId();
        _sync.RekeyToLocal(wrong, real, Pushed, Now).Should().Be(RekeyResult.TargetMissing, "ön koşul: R yerelde yok");
        return (wrong, real, Text(wrong, "Phone"));
    }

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

    /// <summary>Ham bekleyen satır (göç 055): kaynağın yerel kimliği emekliye ayrılmaz, yalnız tablo.</summary>
    private void PendingRow(string fromId, string toId)
    {
        using var c = _db.Open();
        c.Execute("INSERT INTO CustomerPendingRedirect (FromId, ToId, At) VALUES (@fromId, @toId, 1)", new { fromId, toId });
    }

    /// <summary>Ham kalıcı yönlendirme (göç 045, U12).</summary>
    private void RedirectRow(string fromId, string toId)
    {
        using var c = _db.Open();
        c.Execute("INSERT INTO CustomerRedirect (FromId, ToId, At) VALUES (@fromId, @toId, 1)", new { fromId, toId });
    }

    /// <summary>Kısaltılmamış kalıcı yönlendirme zinciri (eski bir sürümden kalmış gibi): <c>chain[k]</c>, <paramref name="target"/>'a
    /// k + 1 adım.</summary>
    private string[] RedirectChainTo(string target, int hops)
    {
        var chain = Enumerable.Range(0, hops).Select(_ => NewId()).ToArray();
        for (var k = 0; k < hops; k++) RedirectRow(chain[k], k == 0 ? target : chain[k - 1]);
        return chain;
    }

    /// <summary>İleri çözüm, eski tam taramaların ölçütü: <c>CustomerIdSql.Resolve</c>'un birebir kopyası (8 adım; sınıf iç).</summary>
    private string ResolveRef(string id)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string>(@"SELECT COALESCE((
            WITH RECURSIVE hop(Id, Depth) AS (
                SELECT ToId, 1 FROM CustomerRedirect WHERE FromId = @id
                UNION ALL
                SELECT r.ToId, hop.Depth + 1
                  FROM CustomerRedirect r JOIN hop ON r.FromId = hop.Id
                 WHERE hop.Depth < 8)
            SELECT Id FROM hop ORDER BY Depth DESC LIMIT 1), @id)", new { id })!;
    }

    private List<(string FromId, string ToId)> PendingRows()
    {
        using var c = _db.Open();
        return c.Query<(string FromId, string ToId)>("SELECT FromId, ToId FROM CustomerPendingRedirect").ToList();
    }

    /// <summary>W7I'dan önceki <c>ApplyPending</c>'in ilk geçişi: bütün tablo, hedefi ileri çözümle <paramref name="targetId"/>'ye
    /// varan satırlar.</summary>
    private List<string> OldScanSelects(string targetId)
        => PendingRows().Where(p => ResolveRef(p.ToId) == targetId).Select(p => p.FromId).ToList();

    /// <summary>W7I'dan önceki <c>CustomerRepository.PendingCopiesOf</c>, birebir: bütün tablo, her satırın hedefinden ileri
    /// yürüyüş (önce kalıcı yönlendirme; çözülen Id bekleyen bir kaynaksa onun hedefinden sürer).</summary>
    private List<string> OldPendingCopiesOf(string canonicalId)
    {
        var next = PendingRows().ToDictionary(p => p.FromId, p => p.ToId, StringComparer.Ordinal);
        var canonical = ResolveRef(canonicalId);
        var copies = new List<string>();
        foreach (var (fromId, toId) in next)
        {
            var at = toId;
            for (var hop = 0; hop <= next.Count; hop++)
            {
                at = ResolveRef(at);
                if (string.Equals(at, canonical, StringComparison.Ordinal))
                {
                    copies.Add(fromId);
                    break;
                }
                if (!next.TryGetValue(at, out var after)) break;
                at = after;
            }
        }
        return copies;
    }

    /// <summary>Silinmiş asıl kayıt kaydı (göç 055, madde 31): hatırlanan silme anı, yoksa null.</summary>
    private long? PurgedCanonicalAt(string id)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long?>("SELECT PurgedAt FROM CustomerPurgedCanonical WHERE Id = @id", new { id });
    }

    /// <summary>Eşi olmayan UTF-16 vekil birimi var mı (bölünmüş vekil çifti).</summary>
    private static bool HasLoneSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return true;
                i++;
            }
            else if (char.IsLowSurrogate(s[i])) return true;
        }
        return false;
    }

    /// <summary>Sunucunun KVKK etiket metni ayarının yerel kopyası açık (sunucunun varsayılanı, sahip kararı 8).</summary>
    private void ScrubOrderTextOn()
    {
        using var c = _db.Open();
        c.Execute("UPDATE SalesSyncState SET ScrubOrderText = 1 WHERE Id = 1");
    }

    private string LabelOf(string customerId)
    {
        using var c = _db.Open();
        return c.QuerySingle<string>("SELECT Id FROM Label WHERE CustomerId = @customerId", new { customerId });
    }

    /// <summary>Etiketin belirsiz gönderim kaydı (sonucu alınamamış itiş): metni etiketinkiyle aynı.</summary>
    private void PushAttempt(string labelId)
    {
        using var c = _db.Open();
        c.Execute("INSERT INTO Settings (Key, Value) VALUES ('push-attempt:' || @labelId, json_object('DisplayName', 'takma', 'MessageText', 'A1'))",
            new { labelId });
    }

    private string? AttemptText(string labelId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string?>("SELECT json_extract(Value, '$.MessageText') FROM Settings WHERE Key = 'push-attempt:' || @labelId",
            new { labelId });
    }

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
