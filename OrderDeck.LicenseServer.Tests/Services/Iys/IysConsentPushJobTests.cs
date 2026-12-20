using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Iys;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Iys;

public class IysConsentPushJobTests
{
    private sealed class FakeIysClient : IIysClient
    {
        public List<IReadOnlyList<IysConsentRecord>> AddCalls { get; } = new();
        public List<IysAccountContext> AddAccounts { get; } = new();
        public Func<IReadOnlyList<IysConsentRecord>, IysAddResult>? AddBehavior { get; set; }
        public Exception? ThrowOnAdd { get; set; }

        /// <summary>Marka kodu → o markada fırlatılacak hata. Marka yalıtımı testleri için.</summary>
        public Dictionary<string, Exception> ThrowByBrand { get; } = new();

        public Task<IysAddResult> AddAsync(
            IysAccountContext account, IReadOnlyList<IysConsentRecord> items,
            CancellationToken ct = default)
        {
            AddAccounts.Add(account);
            AddCalls.Add(items);
            if (ThrowByBrand.TryGetValue(account.BrandCode, out var brandEx)) throw brandEx;
            if (ThrowOnAdd is not null) throw ThrowOnAdd;
            return Task.FromResult(AddBehavior?.Invoke(items)
                ?? new IysAddResult("0", "{\"code\":\"0\"}", Queued: true));
        }

        public Task<IysSearchResult> SearchAsync(
            IysAccountContext account, IReadOnlyList<string> recipients,
            CancellationToken ct = default)
            => Task.FromResult(new IysSearchResult("0", "{}", new Dictionary<string, IysConsentStatus>()));
    }

    /// <summary>
    /// Bir markanın <c>SaveChangesAsync</c>'ini BİR KEZ patlatır: gerçek
    /// hayatta kirli change tracker'ı bırakan yol budur. Tek kez olması şart —
    /// sonraki markanın kaydını da patlatsaydı sızıntı zaten oluşamaz, test
    /// yanlış sebeple yeşil kalırdı. (Doğrulama işindeki ikizinin aynısı.)
    /// </summary>
    private sealed class FailOnceOnSaveInterceptor : SaveChangesInterceptor
    {
        private bool _fired;

        public string? FailBrand { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken ct = default)
        {
            if (!_fired && FailBrand is not null
                && eventData.Context!.ChangeTracker.Entries<IysConsentEvent>()
                    .Any(e => e.State == EntityState.Added && e.Entity.BrandCode == FailBrand))
            {
                _fired = true;
                throw new InvalidOperationException("veritabanı yazımı düştü");
            }

            return base.SavingChangesAsync(eventData, result, ct);
        }
    }

    private static readonly Guid LicenseA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid LicenseB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string BrandA = "731734";
    private const string BrandB = "763208";

    // Tek sağlayıcı: ProtectPassword ile korunan metni aynı anahtarla çözebilmek
    // için testler boyunca paylaşılıyor. Her yeni Ephemeral örneği yeni anahtar üretir.
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    private static NetgsmAccountService Accounts(LicenseDbContext db) => new(db, Protection);

    private static LicenseDbContext NewDb(string? name = null, params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase(name ?? $"iys-push-{Guid.NewGuid():N}")
            .AddInterceptors(interceptors).Options);

    private static IysConsentPushJob Job(LicenseDbContext db, IIysClient client)
        => new(db, client, Accounts(db), Options.Create(new NetgsmOptions()),
            NullLogger<IysConsentPushJob>.Instance);

    private static void SeedAccount(
        LicenseDbContext db, Guid licenseId, string brandCode,
        DateTimeOffset? createdAt = null)
    {
        var stamp = createdAt ?? DateTimeOffset.UtcNow;
        db.NetgsmAccounts.Add(new NetgsmAccount
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            UserCode = $"user-{Guid.NewGuid():N}",
            PasswordProtected = Accounts(db).ProtectPassword($"pw-{Guid.NewGuid():N}"),
            Header = "ORDERDECK",
            BrandCode = brandCode,
            Status = NetgsmAccountStatus.Verified,
            CreatedAt = stamp,
            UpdatedAt = stamp,
        });
        db.SaveChanges();
    }

    private static IysConsent Pending(string phone, string brandCode = BrandA) => new()
    {
        Id = Guid.NewGuid(),
        BrandCode = brandCode,
        ChannelType = "MESAJ",
        RecipientType = "BIREYSEL",
        Recipient = phone,
        Status = IysConsentStatus.Onay,
        ConsentDate = DateTimeOffset.UtcNow,
        SourceCode = "HS_WEB",
        PushState = IysPushState.Pending,
        PushDeadline = DateTimeOffset.UtcNow.AddDays(3),
        LastLocalEventAt = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task Ret_kaydi_kendi_tarihiyle_beyan_edilir_eski_onay_tarihiyle_degil()
    {
        // Onaydan sonra gelen RET: satırın ConsentDate'i hâlâ onay tarihi. İYS
        // "yeni beyanın tarihi mevcut izinden SONRA olmalı" der; RET'i onayın
        // tarihiyle göndermek reddedilir ya da yanlış tarihle kayda geçer.
        // RET'in tarihi LastLocalEventAt'tir.
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        var onayAt = DateTimeOffset.UtcNow.AddDays(-5);
        var retAt = DateTimeOffset.UtcNow.AddHours(-1);
        var row = Pending(TestPhone.NewE164());
        row.Status = IysConsentStatus.Ret;
        row.ConsentDate = onayAt;
        row.LastLocalEventAt = retAt;
        row.PushDeadline = DateTimeOffset.UtcNow.AddDays(3);
        db.IysConsents.Add(row);
        await db.SaveChangesAsync();

        var fake = new FakeIysClient();
        await Job(db, fake).RunAsync();

        fake.AddCalls.Should().HaveCount(1);
        var record = fake.AddCalls[0].Single();
        record.Status.Should().Be(IysConsentStatus.Ret);
        record.ConsentDate.Should().Be(retAt,
            "RET'in beyan tarihi reddin anıdır; onay tarihi gönderilseydi İYS " +
            "'mevcut izinden sonra olmalı' kuralına takılır ya da yanlış tarih kaydederdi");
    }

    private static async Task<LicenseDbContext> SeedAsync(int count)
    {
        var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        // Üretilen ortak önek + sıra no: her kayıt ayrı alıcı.
        var onek = TestPhone.NewNational()[..7];
        for (var i = 0; i < count; i++)
            db.IysConsents.Add(Pending($"+90{onek}{i:D3}"));
        await db.SaveChangesAsync();
        return db;
    }

    [Fact]
    public async Task Hic_dogrulanmis_hesap_yokken_TEK_bir_istek_bile_gitmez()
    {
        // Boru hattı KAPALI doğuyor: bu değişiklik prod'a hiçbir NetgsmAccount
        // satırı yazmadan çıkıyor ve satır açılana kadar tek bir İYS isteği bile
        // olmamalı. Bekleyen kayıtlar VAR — yani iş "yapacak iş yok" diye değil,
        // "kimin adına konuşacağımı bilmiyorum" diye susuyor. Markayı kaydın
        // kendisinden (ya da global bir ayardan) türeten her "yardımcı"
        // değişiklik bu testi kırar; kapıyı açma kararı elle NetgsmAccount
        // satırı açmaktır.
        using var db = NewDb();
        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandA));
        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandB));
        await db.SaveChangesAsync();

        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        client.AddCalls.Should().BeEmpty();
        (await db.IysConsents.AsNoTracking().ToListAsync())
            .Should().OnlyContain(c => c.PushState == IysPushState.Pending,
                "kayıtlar olduğu yerde beklemeli; kurulum bitince itilecekler");
    }

    [Fact]
    public async Task Code_sifir_Confirmed_YAPMAZ_yalnizca_Pushed()
    {
        // 2026-09-17'de 284 kaydı kaybettiren hata tam olarak buydu:
        // "code 0" kuyruğa alındı demek, kabul edildi değil. Kabul kararını
        // yalnız IysConsentVerifyJob (/iys/search) verebilir.
        using var db = await SeedAsync(1);
        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        var row = await db.IysConsents.SingleAsync();
        row.PushState.Should().Be(IysPushState.Pushed);
        row.PushState.Should().NotBe(IysPushState.Confirmed);
        row.LastVerifiedStatus.Should().BeNull("İYS'ye henüz sorulmadı");
        row.NextVerifyAt.Should().NotBeNull("doğrulama randevusu alınmalı");
    }

    /// <summary>Aynı üretilen gövde, farklı son hane — iki numara kesin farklı.</summary>
    private static (string A, string B) TwoPhones()
    {
        var govde = TestPhone.NewNational()[..9];
        return ($"+90{govde}1", $"+90{govde}2");
    }

    private static async Task<LicenseDbContext> SeedPairAsync(string a, string b)
    {
        var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        db.IysConsents.AddRange(Pending(a), Pending(b));
        await db.SaveChangesAsync();
        return db;
    }

    [Fact]
    public async Task Code_sifir_partide_erroritem_kalemi_Pushed_olmaz_Expired_olur()
    {
        // 2026-12-12 prod olayı: parti code 0 döndü ama bir numara erroritem'daydı.
        // Pushed sayılan bu kayıt İYS'de hiç yoktu; doğrulama partisine girip
        // aynı markanın 14 geçerli onayını 7 gün kilitledi. Netgsm aynı kalemi
        // 46 kez code 70 ile reddetmişti — kalıcı veri hatası, yeniden denemek boşuna.
        var (gecerli, hatali) = TwoPhones();
        using var db = await SeedPairAsync(gecerli, hatali);
        var client = new FakeIysClient
        {
            AddBehavior = _ => new IysAddResult("0", "{\"code\":\"0\"}", Queued: true,
                Rejected: new[] { hatali }),
        };

        await Job(db, client).RunAsync();

        var ok = await db.IysConsents.SingleAsync(c => c.Recipient == gecerli);
        ok.PushState.Should().Be(IysPushState.Pushed);
        ok.NextVerifyAt.Should().NotBeNull();

        var bad = await db.IysConsents.SingleAsync(c => c.Recipient == hatali);
        bad.PushState.Should().Be(IysPushState.Expired,
            "İYS'ye gitmedi; Pushed sayılırsa doğrulama partisini zehirler");
        bad.NextVerifyAt.Should().BeNull();
        bad.LastPushedAt.Should().BeNull();
        bad.LastError.Should().Contain("erroritem");
    }

    [Fact]
    public async Task Hatali_kodlu_partide_erroritem_kalemi_Expired_digerleri_yeniden_denenir()
    {
        // code 70 + erroritem: partinin geri kalanı Failed (kurtarma işi 20 dk
        // sonra yeniden kuyruğa alır, bu kez bozuk kalem olmadan); bozuk kalem
        // Expired — eskiden 46 kez aynı hatayla geri dönüyordu.
        var (gecerli, hatali) = TwoPhones();
        using var db = await SeedPairAsync(gecerli, hatali);
        var client = new FakeIysClient
        {
            AddBehavior = _ => new IysAddResult("70", "{\"code\":\"70\"}", Queued: false,
                Rejected: new[] { hatali }),
        };

        await Job(db, client).RunAsync();

        (await db.IysConsents.SingleAsync(c => c.Recipient == gecerli))
            .PushState.Should().Be(IysPushState.Failed);
        (await db.IysConsents.SingleAsync(c => c.Recipient == hatali))
            .PushState.Should().Be(IysPushState.Expired);
    }

    [Fact]
    public async Task Eslenemeyen_erroritem_varsa_partiye_guvenilmez_hepsi_Failed()
    {
        // Hangi kalemin düştüğü bilinmiyor: hiçbirine "kuyruğa alındı" demek
        // güvenli değil. Failed → kurtarma yeniden dener; refid mükerrer
        // bildirimi zararsız kılar.
        var (a, b) = TwoPhones();
        using var db = await SeedPairAsync(a, b);
        var client = new FakeIysClient
        {
            AddBehavior = _ => new IysAddResult("0", "{\"code\":\"0\"}", Queued: true,
                UnmatchedErrorItems: 1),
        };

        await Job(db, client).RunAsync();

        var rows = await db.IysConsents.ToListAsync();
        rows.Should().OnlyContain(c => c.PushState == IysPushState.Failed);
        rows.Should().OnlyContain(c => c.LastError!.Contains("erroritem"));
    }

    [Fact]
    public async Task Ham_yanit_olay_tablosuna_yazilir()
    {
        using var db = await SeedAsync(1);

        await Job(db, new FakeIysClient()).RunAsync();

        var ev = await db.IysConsentEvents
            .SingleAsync(e => e.EventType == IysConsentEventType.PushAttempt);
        ev.ApiResponseCode.Should().Be("0");
        ev.ApiResponseBody.Should().Contain("code");
    }

    [Fact]
    public async Task Bekleyenler_yirmiserli_partilenir()
    {
        using var db = await SeedAsync(45);
        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        client.AddCalls.Select(c => c.Count).Should().Equal(20, 20, 5);
    }

    [Fact]
    public async Task Gecici_hata_Failed_birakir_deadline_icinde_yeniden_denenir()
    {
        using var db = await SeedAsync(1);
        var client = new FakeIysClient { ThrowOnAdd = new HttpRequestException("ağ") };

        await Job(db, client).RunAsync();

        var row = await db.IysConsents.SingleAsync();
        row.PushState.Should().Be(IysPushState.Failed);
        row.LastError.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Son_tarihi_gecmis_kayit_itilmez_Expired_olur()
    {
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        var row = Pending(TestPhone.NewE164());
        row.PushDeadline = DateTimeOffset.UtcNow.AddHours(-1);
        db.IysConsents.Add(row);
        await db.SaveChangesAsync();
        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        client.AddCalls.Should().BeEmpty("süresi dolmuş kayıt İYS'ye gönderilmez");
        (await db.IysConsents.SingleAsync()).PushState.Should().Be(IysPushState.Expired);
    }

    [Fact]
    public async Task Yapilandirma_hatasi_yalniz_o_markanin_kalan_partilerini_durdurur()
    {
        // Tek markanın 45 kaydı: ilk parti yapılandırma hatasıyla düşünce o
        // markanın kalan partileri denenmez (hepsi aynı hatayla düşecek),
        // ama iş ARTIK FIRLATMIYOR — döngü diğer markalara devam etmeli.
        using var db = await SeedAsync(45);
        var client = new FakeIysClient();
        client.ThrowByBrand[BrandA] = new IysConfigurationException("60", "marka kodu");

        await Job(db, client).RunAsync();

        client.AddCalls.Should().HaveCount(1, "ilk partiden sonra bu marka için durmalı");
        (await db.IysConsents.CountAsync(c => c.PushState == IysPushState.Pending))
            .Should().Be(45, "ayar hatası kayıt başına kalıcı yara olarak yazılmaz");
    }

    [Fact]
    public async Task Bir_yayincinin_bozuk_ayari_digerinin_pushunu_durdurmaz()
    {
        // Spec sözleşme #3. Bu test bugünkü davranışın TERSİNİ istiyor.
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        SeedAccount(db, LicenseB, BrandB);
        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandA));
        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandB));
        await db.SaveChangesAsync();

        var client = new FakeIysClient();
        client.ThrowByBrand[BrandA] = new IysConfigurationException("60", "marka kodu");

        await Job(db, client).RunAsync();

        var a = await db.IysConsents.SingleAsync(c => c.BrandCode == BrandA);
        var b = await db.IysConsents.SingleAsync(c => c.BrandCode == BrandB);
        a.PushState.Should().Be(IysPushState.Pending, "A'nın ayarı bozuk, kaydı bekliyor");
        b.PushState.Should().Be(IysPushState.Pushed, "B, A'nın hatasından etkilenmemeli");
    }

    [Fact]
    public async Task Her_parti_kendi_markasinin_kimligiyle_gider()
    {
        // Spec sözleşme #11'in push ucu: istek markası = itilen satırın markası.
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        SeedAccount(db, LicenseB, BrandB);
        // Aynı üretilen gövde, farklı son hane: iki alıcı kesin farklı.
        var govde = TestPhone.NewNational()[..9];
        var telefonA = $"+90{govde}1";
        var telefonB = $"+90{govde}2";
        db.IysConsents.Add(Pending(telefonA, BrandA));
        db.IysConsents.Add(Pending(telefonB, BrandB));
        await db.SaveChangesAsync();

        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        client.AddAccounts.Should().HaveCount(2);
        for (var i = 0; i < client.AddCalls.Count; i++)
        {
            var brand = client.AddAccounts[i].BrandCode;
            var expectedPhone = brand == BrandA ? telefonA : telefonB;
            client.AddCalls[i].Select(r => r.Recipient).Should().Equal(expectedPhone);
        }
    }

    [Fact]
    public async Task Dogrulanmamis_hesabin_kayitlari_itilmez()
    {
        // Fail-closed: hesap Verified değilse o markanın adına konuşamayız.
        using var db = NewDb();
        db.NetgsmAccounts.Add(new NetgsmAccount
        {
            Id = Guid.NewGuid(),
            LicenseId = LicenseA,
            UserCode = $"user-{Guid.NewGuid():N}",
            PasswordProtected = Accounts(db).ProtectPassword($"pw-{Guid.NewGuid():N}"),
            Header = "ORDERDECK",
            BrandCode = BrandA,
            Status = NetgsmAccountStatus.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandA));
        await db.SaveChangesAsync();

        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        client.AddCalls.Should().BeEmpty();
        (await db.IysConsents.SingleAsync()).PushState.Should().Be(IysPushState.Pending);
    }

    [Fact]
    public async Task Sifresi_cozulemeyen_hesap_Verified_kalir_turu_atlanir_digeri_itilmeye_devam_eder()
    {
        // Anahtar döndüyse ya da anahtar dizini bağlanmadıysa şifre çözülemez.
        // Fırlatmak diğer yayıncıları susturur; hesabı Failed işaretlemek ise
        // geri alınamaz: Failed → Verified dönen kod yolu yok ve collector
        // markayı yalnız Verified hesaptan çözdüğü için o yayıncının yeni
        // onayları satır bile açmaz. Doğru davranış: turu atla, durumu koru.
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        SeedAccount(db, LicenseB, BrandB);

        // Başka bir anahtarla korunan metin: bu sağlayıcı onu çözemez.
        var foreign = new EphemeralDataProtectionProvider()
            .CreateProtector("OrderDeck.Netgsm.Password.v1")
            .Protect($"pw-{Guid.NewGuid():N}");
        var broken = await db.NetgsmAccounts.SingleAsync(a => a.LicenseId == LicenseA);
        broken.PasswordProtected = foreign;

        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandA));
        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandB));
        await db.SaveChangesAsync();

        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        var acct = await db.NetgsmAccounts.SingleAsync(a => a.LicenseId == LicenseA);
        acct.Status.Should().Be(NetgsmAccountStatus.Verified,
            "geçici bir anahtar arızası kalıcı ve geri alınamaz onay kaybına dönüşmemeli: "
            + "hesap Failed'a düşerse geri döndüren kod yolu yok ve o yayıncı için yeni "
            + "onaylar hiç kaydedilmez; Verified kalırsa anahtar geri geldiğinde "
            + "sistem kendiliğinden düzelir");
        acct.LastError.Should().NotBeNullOrEmpty("arıza panelde görünür olmalı");

        var a = await db.IysConsents.SingleAsync(c => c.BrandCode == BrandA);
        var b = await db.IysConsents.SingleAsync(c => c.BrandCode == BrandB);
        a.PushState.Should().Be(IysPushState.Pending, "A itilmedi");
        b.PushState.Should().Be(IysPushState.Pushed, "B, A'nın anahtar sorunundan etkilenmemeli");
    }

    [Fact]
    public async Task Onceki_marka_patlasa_bile_cozulemeyen_sifrenin_hatasi_kalici_yazilir()
    {
        // SIRALAMAYA BAĞLI sessiz kayıp. A'nın turu düşünce catch bloğu
        // ChangeTracker.Clear() çağırıyor (çapraz kiracı sızıntısını kapatan
        // düzeltme). Hesap listesi tracked gelseydi o temizlik SIRADAKİ markanın
        // hesap nesnesini de detach ederdi; B'nin "şifre çözülemedi" yazımı
        // hiçbir hata vermeden kaybolur, arıza panelde hiç görünmezdi. Kayıp
        // yalnız bu sırayla oluşur — sıra ters olsaydı testler yeşil kalırdı.
        var name = $"iys-push-{Guid.NewGuid():N}";
        var t0 = DateTimeOffset.UtcNow.AddHours(-1);

        using (var db = NewDb(name))
        {
            // A önce dönmeli: sıra CreatedAt'e göre, eşit damgaya güvenmiyoruz.
            SeedAccount(db, LicenseA, BrandA, createdAt: t0);
            SeedAccount(db, LicenseB, BrandB, createdAt: t0.AddMinutes(1));

            // B'nin şifresi başka bir anahtarla korunmuş: bu sağlayıcı çözemez.
            var foreign = new EphemeralDataProtectionProvider()
                .CreateProtector("OrderDeck.Netgsm.Password.v1")
                .Protect($"pw-{Guid.NewGuid():N}");
            var brokenB = await db.NetgsmAccounts.SingleAsync(a => a.LicenseId == LicenseB);
            brokenB.PasswordProtected = foreign;

            db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandA));
            db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandB));
            await db.SaveChangesAsync();

            var client = new FakeIysClient();
            client.ThrowByBrand[BrandA] = new IysConfigurationException("60", "marka kodu");

            await Job(db, client).RunAsync();
        }

        // TEMİZ context'ten oku: aynı context'ten okumak EF identity-map
        // totolojisi olur, bellekteki nesneyi doğrular, satırı değil.
        using var fresh = NewDb(name);
        var acct = await fresh.NetgsmAccounts.SingleAsync(a => a.LicenseId == LicenseB);
        acct.LastError.Should().NotBeNullOrEmpty(
            "LastError'ın tek amacı arızayı operatöre göstermek; önceki markanın "
            + "düşmesi bu görünürlüğü sessizce yok edemez");
        acct.Status.Should().Be(NetgsmAccountStatus.Verified,
            "anahtar arızası hesabı kapatmaz (yerleşik karar)");
    }

    [Fact]
    public async Task Olaya_kiracinin_lisansi_ve_markasi_yazilir()
    {
        using var db = NewDb();
        SeedAccount(db, LicenseB, BrandB);
        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandB));
        await db.SaveChangesAsync();

        await Job(db, new FakeIysClient()).RunAsync();

        var ev = await db.IysConsentEvents
            .SingleAsync(e => e.EventType == IysConsentEventType.PushAttempt);
        ev.LicenseId.Should().Be(LicenseB);
        ev.BrandCode.Should().Be(BrandB);
    }

    [Fact]
    public async Task Dusen_marka_turunun_kirli_kayitlari_sonraki_markayla_yazilmaz()
    {
        // Doğrulama işindeki ikizinin push tarafı. Bütün marka turları aynı
        // scoped DbContext'i paylaşıyor: A'nın SaveChangesAsync'i patlarsa
        // A'nın eklediği olaylar change tracker'da askıda kalır ve
        // temizlenmezse B'nin turu SaveChanges dediğinde ONLAR DA yazılır.
        // Sonuç, kaydedilmemesi gereken bir turun başka bir kiracının
        // işlemine binerek kalıcılaşması — üstelik hiçbir hata fırlatmadan.
        var fail = new FailOnceOnSaveInterceptor { FailBrand = BrandA };
        using var db = NewDb(name: null, fail);
        SeedAccount(db, LicenseA, BrandA, createdAt: DateTimeOffset.UtcNow.AddHours(-1));
        SeedAccount(db, LicenseB, BrandB);
        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandA));
        db.IysConsents.Add(Pending(TestPhone.NewE164(), BrandB));
        await db.SaveChangesAsync();

        await Job(db, new FakeIysClient()).RunAsync();

        (await db.IysConsentEvents.CountAsync(e => e.BrandCode == BrandA)).Should().Be(0,
            "A'nın kaydedilemeyen push olayı B'nin SaveChanges'ine binerek "
            + "veritabanına girmemeli (çapraz kiracı yazma)");

        var b = await db.IysConsents.SingleAsync(c => c.BrandCode == BrandB);
        b.PushState.Should().Be(IysPushState.Pushed,
            "B'nin kendi turu A'nın arızasından bağımsız tamamlanmalı");
    }
}
