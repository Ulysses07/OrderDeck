using Microsoft.Extensions.DependencyInjection;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Iys;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Iys;

public class IysConsentVerifyJobTests
{
    private sealed class FakeIysClient : IIysClient
    {
        public Dictionary<string, IysConsentStatus> Answer { get; set; } = new();

        /// <summary>Yanıtın <c>code</c> alanı; "0" dışı Netgsm'in isteği işlemediği demek.</summary>
        public string Code { get; set; } = "0";

        /// <summary>Verilirse <see cref="Answer"/>/<see cref="Code"/> yerine bu
        /// cevaplar — çağrıya (parti mi, tek mi) göre farklı yanıt için.</summary>
        public Func<IReadOnlyList<string>, IysSearchResult>? SearchBehavior { get; set; }

        public List<IReadOnlyList<string>> SearchCalls { get; } = new();
        public List<IysAccountContext> SearchAccounts { get; } = new();

        /// <summary>Marka kodu → o markada fırlatılacak hata.</summary>
        public Dictionary<string, Exception> ThrowByBrand { get; } = new();

        public int AddCalls { get; private set; }

        public Task<IysAddResult> AddAsync(
            IysAccountContext account, IReadOnlyList<IysConsentRecord> items,
            CancellationToken ct = default)
        {
            AddCalls++;
            return Task.FromResult(new IysAddResult("0", "{}", true));
        }

        public Task<IysSearchResult> SearchAsync(
            IysAccountContext account, IReadOnlyList<string> recipients,
            CancellationToken ct = default)
        {
            SearchAccounts.Add(account);
            SearchCalls.Add(recipients);
            if (ThrowByBrand.TryGetValue(account.BrandCode, out var ex)) throw ex;
            if (SearchBehavior is not null) return Task.FromResult(SearchBehavior(recipients));
            return Task.FromResult(new IysSearchResult(Code, $"{{\"code\":\"{Code}\"}}", Answer));
        }
    }

    /// <summary>
    /// Bir markanın <c>SaveChangesAsync</c>'ini BİR KEZ patlatır: gerçek
    /// hayatta kirli change tracker'ı bırakan yol budur. Tek kez olması şart —
    /// sonraki markanın kaydını da patlatsaydı sızıntı zaten oluşamaz, test
    /// yanlış sebeple yeşil kalırdı.
    /// </summary>
    private sealed class FailOnceOnSaveInterceptor : SaveChangesInterceptor
    {
        public string? FailBrand { get; set; }

        /// <summary>Testin öncülü: patlama gerçekten oldu mu. Olmadıysa (ör. o
        /// markanın turu hiç olay eklemediyse) test yanlış sebeple yeşildir.</summary>
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken ct = default)
        {
            if (!Fired && FailBrand is not null
                && eventData.Context!.ChangeTracker.Entries<IysConsentEvent>()
                    .Any(e => e.State == EntityState.Added && e.Entity.BrandCode == FailBrand))
            {
                Fired = true;
                throw new InvalidOperationException("veritabanı yazımı düştü");
            }

            return base.SavingChangesAsync(eventData, result, ct);
        }
    }

    private static readonly string Phone = TestPhone.NewE164();
    private static readonly Guid LicenseA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid LicenseB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string BrandA = "731734";
    private const string BrandB = "763208";

    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    private static NetgsmAccountService Accounts(LicenseDbContext db) => new(db, Protection);

    private static LicenseDbContext NewDb(params IInterceptor[] interceptors)
        => NewDb($"iys-verify-{Guid.NewGuid():N}", interceptors);

    /// <summary>Adı verilen InMemory veritabanına ikinci bir context açar —
    /// yazımın gerçekten kalıcı olduğunu temiz bir context'ten okuyarak
    /// doğrulamak için (aynı context identity-map yüzünden totoloji olur).</summary>
    private static LicenseDbContext NewDb(string name, params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase(name)
            .AddInterceptors(interceptors).Options);

    private static IysConsentVerifyJob Job(LicenseDbContext db, IIysClient client)
        => new(db, client, Accounts(db), NullLogger<IysConsentVerifyJob>.Instance, TimeSpan.Zero);

    /// <summary>A ve B markalarının alıcıları: aynı üretilen gövde, farklı son hane —
    /// iki numara kesin farklı.</summary>
    private static (string A, string B) TwoPhones()
    {
        var govde = TestPhone.NewNational()[..9];
        return ($"+90{govde}1", $"+90{govde}2");
    }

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

    private static IysConsent Pushed(
        string phone, string brandCode, DateTimeOffset? nextVerifyAt = null, int attempts = 0)
    {
        var now = DateTimeOffset.UtcNow;
        return new IysConsent
        {
            Id = Guid.NewGuid(),
            BrandCode = brandCode,
            ChannelType = "MESAJ",
            RecipientType = "BIREYSEL",
            Recipient = phone,
            Status = IysConsentStatus.Onay,
            ConsentDate = now.AddMinutes(-30),
            PushState = IysPushState.Pushed,
            PushDeadline = now.AddDays(3),
            LastPushedAt = now.AddMinutes(-20),
            VerifyAttempts = attempts,
            NextVerifyAt = nextVerifyAt ?? now.AddMinutes(-1),
            LastLocalEventAt = now.AddMinutes(-30),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static async Task<LicenseDbContext> SeedPushedAsync(
        DateTimeOffset? nextVerifyAt = null, int attempts = 0, string? name = null)
    {
        var db = NewDb(name ?? $"iys-verify-{Guid.NewGuid():N}");
        SeedAccount(db, LicenseA, BrandA);
        db.IysConsents.Add(Pushed(Phone, BrandA, nextVerifyAt, attempts));
        await db.SaveChangesAsync();
        return db;
    }

    [Fact]
    public async Task ONAY_donerse_Confirmed_olur()
    {
        using var db = await SeedPushedAsync();
        var client = new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Onay } };

        await Job(db, client).RunAsync();

        var row = await db.IysConsents.SingleAsync();
        row.LastVerifiedStatus.Should().Be(IysConsentStatus.Onay);
        row.LastVerifiedAt.Should().NotBeNull();
        row.PushState.Should().Be(IysPushState.Confirmed);
        IysConsentGate.CanSend(row).Should().BeTrue();
    }

    /// <summary>
    /// 2026-10-22 prod olayı uçtan uca: randevusu gelen TEK kayıt tek alıcılı
    /// /iys/search'e gider ve Netgsm <c>query</c>'yi NESNE döndürür. Sahte
    /// yalnız HTTP katmanında — gerçek istemci yanıtı okumalı ve kayıt
    /// Confirmed olmalı. Eskiden Unknown sayılıyor, takvim tükeniyor, kurtarma
    /// son tarih geçince Expired yazıyordu (24 kayıt, hepsi İYS'de ONAY).
    /// </summary>
    [Fact]
    public async Task Tek_kayitlik_tur_gercek_istemciyle_nesne_yanitindan_Confirmed_olur()
    {
        using var db = await SeedPushedAsync();
        var handler = new NetgsmIysSearchHandler { Statuses = { [Phone] = "ONAY" } };
        var client = new NetgsmIysClient(new HttpClient(handler),
            Options.Create(new NetgsmOptions()), NullLogger<NetgsmIysClient>.Instance);

        await Job(db, client).RunAsync();

        handler.Requests.Should().ContainSingle().Which.Should().Equal(Phone);
        var row = await db.IysConsents.SingleAsync();
        row.LastVerifiedStatus.Should().Be(IysConsentStatus.Onay);
        row.PushState.Should().Be(IysPushState.Confirmed);
        row.NextVerifyAt.Should().BeNull();
        IysConsentGate.CanSend(row).Should().BeTrue();
    }

    /// <summary>
    /// <c>iys-reverify</c> onarımı son tarihi GEÇMİŞ kaydı Pushed'a döndürür.
    /// Doğrulama işi <see cref="IysConsent.PushDeadline"/>'a bakmaz: İYS ONAY
    /// diyorsa onay İYS'de zaten süresinde kayıtlı demektir, kayıt Confirmed
    /// olur ve gönderim açılır.
    /// </summary>
    [Fact]
    public async Task Son_tarihi_gecmis_Pushed_kayit_ONAY_gelirse_Confirmed_olur()
    {
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        var row = Pushed(Phone, BrandA);
        row.PushDeadline = DateTimeOffset.UtcNow.AddDays(-2);
        db.IysConsents.Add(row);
        await db.SaveChangesAsync();
        var client = new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Onay } };

        await Job(db, client).RunAsync();

        row = await db.IysConsents.SingleAsync();
        row.PushState.Should().Be(IysPushState.Confirmed);
        row.LastError.Should().BeNull();
        IysConsentGate.CanSend(row).Should().BeTrue();
    }

    /// <summary>
    /// Onarımın döngüsü SONLU olmalı: son tarihi geçmiş, Pushed'a döndürülmüş
    /// kaydı İYS doğrulamazsa takvim (4 sorgu) tükenir → Failed; kurtarma
    /// son tarih geçtiği için Pending'e DEĞİL Expired'a çevirir; push işi
    /// Expired'ı taramaz — eski consentDate ile yeniden İTİLMEZ (H467 riski).
    /// </summary>
    [Fact]
    public async Task Son_tarihi_gecmis_Pushed_kayit_dogrulanamazsa_yeniden_itilmeden_Expired_da_biter()
    {
        var dbName = $"iys-verify-{Guid.NewGuid():N}";
        using var db = NewDb(dbName);
        SeedAccount(db, LicenseA, BrandA);
        var row = Pushed(Phone, BrandA);
        row.PushDeadline = DateTimeOffset.UtcNow.AddDays(-2);
        db.IysConsents.Add(row);
        await db.SaveChangesAsync();
        // İYS'nin "ONAY değil" cevabı RET'tir — kayıtsız numaraya da RET der
        // (2026-09-17 ölçümü). Cevapsızlık (alıcı yanıtta yok) takvimi tüketmez,
        // bkz. Okunamayan_cevap_takvimi_hic_tuketmez_kayit_Failed_a_dusmez.
        var client = new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Ret } };

        for (var i = 0; i < IysVerifySchedule.Backoff.Length; i++)
        {
            row = await db.IysConsents.SingleAsync();
            row.PushState.Should().Be(IysPushState.Pushed, $"{i}. sorgudan önce takvim sürüyor");
            row.NextVerifyAt = DateTimeOffset.UtcNow.AddMinutes(-1);   // randevuyu getir
            await db.SaveChangesAsync();
            await Job(db, client).RunAsync();
        }

        row = await db.IysConsents.SingleAsync();
        row.PushState.Should().Be(IysPushState.Failed);
        row.LastError.Should().StartWith("iys-not-confirmed");
        row.NextVerifyAt.Should().BeNull();
        client.SearchCalls.Should().HaveCount(IysVerifySchedule.Backoff.Length);

        // Kurtarmanın bekleme süresi geçmiş gibi.
        row.UpdatedAt = DateTimeOffset.UtcNow - IysConsentRecoveryJob.FailedRetryGrace - TimeSpan.FromMinutes(1);
        await db.SaveChangesAsync();
        await new IysConsentRecoveryJob(db, NullLogger<IysConsentRecoveryJob>.Instance).RunAsync();

        row = await db.IysConsents.SingleAsync();
        row.PushState.Should().Be(IysPushState.Expired, "son tarih geçmiş — Pending'e dönmez");
        row.LastError.Should().Be("push-deadline-passed");

        await new IysConsentPushJob(db, client, Accounts(db),
            Options.Create(new NetgsmOptions()), NullLogger<IysConsentPushJob>.Instance).RunAsync();
        await Job(db, client).RunAsync();

        client.AddCalls.Should().Be(0, "son tarihi geçmiş onay İYS'ye yeniden itilmez");
        client.SearchCalls.Should().HaveCount(IysVerifySchedule.Backoff.Length,
            "Expired kayıt doğrulama işince de taranmaz — döngü burada biter");
        using var fresh = NewDb(dbName);
        (await fresh.IysConsents.SingleAsync()).PushState.Should().Be(IysPushState.Expired);
    }

    [Fact]
    public async Task RET_beyani_icin_RET_cevabi_Confirmed_yapar()
    {
        // İYS "kayıt yok" ile "reddetti"yi ayıramaz; RET beyanı için ikisi de
        // aynı sonuca çıkar (gönderim yok). RET satırı Confirmed'a ULAŞABİLMELİ:
        // aksi hâlde takvim tükenir, Failed olur, kurtarma yeniden iter ve satır
        // pencere dolana dek admin "sorunlu" listesinde döner — İYS kabul etmişken.
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        var row = Pushed(Phone, BrandA);
        row.Status = IysConsentStatus.Ret;
        db.IysConsents.Add(row);
        await db.SaveChangesAsync();
        var client = new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Ret } };

        await Job(db, client).RunAsync();

        row = await db.IysConsents.SingleAsync();
        row.LastVerifiedStatus.Should().Be(IysConsentStatus.Ret);
        row.PushState.Should().Be(IysPushState.Confirmed,
            "İYS beyanımızla aynı şeyi söylüyor — kabul");
        row.NextVerifyAt.Should().BeNull("doğrulama bitti, randevu kalmaz");
        row.LastError.Should().BeNull();
        IysConsentGate.CanSend(row).Should().BeFalse("Confirmed RET gönderim izni DEĞİLDİR");
    }

    [Fact]
    public async Task RET_beyani_icin_ONAY_cevabi_beklemeye_devam_eder()
    {
        // İYS reddi henüz işlememiş: hâlâ ONAY diyor. Kabul yok, takvim ilerler.
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        var row = Pushed(Phone, BrandA);
        row.Status = IysConsentStatus.Ret;
        db.IysConsents.Add(row);
        await db.SaveChangesAsync();
        var client = new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Onay } };

        await Job(db, client).RunAsync();

        row = await db.IysConsents.SingleAsync();
        row.LastVerifiedStatus.Should().Be(IysConsentStatus.Onay, "İYS'nin cevabı olduğu gibi yazılır");
        row.PushState.Should().Be(IysPushState.Pushed, "beyanla eşleşmedi — kabul yok");
        row.NextVerifyAt.Should().NotBeNull("bir sonraki randevu alınır");
        row.VerifyAttempts.Should().Be(1, "bekleme yolu takvimi ilerletir, no-op değil");
        row.LastError.Should().BeNull();
        IysConsentGate.CanSend(row).Should().BeFalse("yerel Status Ret — kapı kapalı");
    }

    /// <summary>
    /// Cevapsızlık İYS'nin cevabı DEĞİLDİR. İYS kayıtsız numaraya da RET satırı
    /// döner (2026-09-17 ölçümü); code "0" yanıtında hiç görünmeyen alıcı, ya da
    /// durumu okunamayan satır (Unknown), okuma/biçim hatasıdır. Eskiden ikisi de
    /// "ONAY demedi" sayılıp takvimi tüketiyordu: 24 onayı kaybettiren mekanizma
    /// buydu (tetikleyici tek alıcılı nesne yanıtıydı). Şimdi o satır geçici hata
    /// gibi ertelenir: randevu ileri, VerifyAttempts ve İYS durumu yerinde, olay
    /// yok. Aynı partinin okunan satırı normal işlenir.
    /// </summary>
    [Theory]
    [InlineData(false)]   // alıcı yanıtta hiç yok
    [InlineData(true)]    // satır var ama durumu okunamadı
    public async Task Okunamayan_alici_cevapsiz_sayilir_takvimi_tuketmez_partinin_okunani_islenir(
        bool satirVarDurumOkunamadi)
    {
        var name = $"iys-verify-{Guid.NewGuid():N}";
        var (okunan, okunamayan) = TwoPhones();
        var log = new LogRecorder<IysConsentVerifyJob>();
        using (var db = NewDb(name))
        {
            SeedAccount(db, LicenseA, BrandA);
            db.IysConsents.Add(Pushed(okunan, BrandA));
            db.IysConsents.Add(Pushed(okunamayan, BrandA));
            await db.SaveChangesAsync();
            var client = new FakeIysClient { Answer = { [okunan] = IysConsentStatus.Onay } };
            if (satirVarDurumOkunamadi) client.Answer[okunamayan] = IysConsentStatus.Unknown;

            await new IysConsentVerifyJob(db, client, Accounts(db), log, TimeSpan.Zero).RunAsync();

            client.SearchCalls[0].Should().BeEquivalentTo(new[] { okunan, okunamayan },
                "ikisi aynı partide soruldu");
            client.SearchCalls.Skip(1).Should().ContainSingle()
                .Which.Should().Equal(new[] { okunamayan },
                    "okunamayan satır aynı koşuda TEK BAŞINA bir kez daha sorulur");
        }

        using var fresh = NewDb(name);
        var rows = await fresh.IysConsents.AsNoTracking().ToDictionaryAsync(c => c.Recipient);
        rows[okunan].PushState.Should().Be(IysPushState.Confirmed, "okunan satır normal işlenir");

        var row = rows[okunamayan];
        row.PushState.Should().Be(IysPushState.Pushed);
        row.VerifyAttempts.Should().Be(0, "takvim İYS'nin CEVABINI bekler; cevapsızlık onu tüketmez");
        row.LastVerifiedStatus.Should().BeNull("İYS bir şey söylemedi — yazılacak durum yok");
        row.LastVerifiedAt.Should().BeNull();
        row.NextVerifyAt.Should().BeAfter(DateTimeOffset.UtcNow)
            .And.BeOnOrBefore(DateTimeOffset.UtcNow + IysConsentVerifyJob.TransientRetryDelay,
                "geçici hata gibi kısa erteleme");
        row.LastError.Should().BeNull();
        IysConsentGate.CanSend(row).Should().BeFalse("fail-closed");

        (await fresh.IysConsentEvents.Select(e => e.Recipient).ToListAsync())
            .Should().Equal(new[] { okunan }, "cevapsız satır için SearchResult olayı yazılmaz");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Error,
            "okuma hatası görünür olmalı — 24 onayın kaybının yarısı sessizlikti");
        var (ulusalA, ulusalB) = (okunan[3..], okunamayan[3..]);
        log.Entries.Should().NotContain(e => e.Message.Contains(ulusalA) || e.Message.Contains(ulusalB),
            "günlüğe telefon yazılmaz (KVKK)");
    }

    /// <summary>
    /// code ≠ "0" (oran sınırı, istemcinin kendi bastığı "parse-error", boş
    /// gövde): Netgsm isteği işlemedi, satırlara güvenilmez — bütün parti
    /// cevapsızdır, ağ hatasıyla aynı yoldan ertelenir.
    /// </summary>
    [Theory]
    [InlineData("80")]
    [InlineData("parse-error")]
    [InlineData("")]
    public async Task Kod_sifir_degilse_parti_cevapsiz_sayilir_takvim_tuketilmez(string code)
    {
        var name = $"iys-verify-{Guid.NewGuid():N}";
        using (var db = await SeedPushedAsync(name: name))
        {
            // Satır ONAY olsa bile: kod başarısızsa yanıtın içeriği kanıt değil.
            var client = new FakeIysClient { Code = code, Answer = { [Phone] = IysConsentStatus.Onay } };

            await Job(db, client).RunAsync();
        }

        using var fresh = NewDb(name);
        var row = await fresh.IysConsents.AsNoTracking().SingleAsync();
        row.PushState.Should().Be(IysPushState.Pushed);
        row.VerifyAttempts.Should().Be(0);
        row.LastVerifiedStatus.Should().BeNull();
        row.NextVerifyAt.Should().BeAfter(DateTimeOffset.UtcNow)
            .And.BeOnOrBefore(DateTimeOffset.UtcNow + IysConsentVerifyJob.TransientRetryDelay);
        IysConsentGate.CanSend(row).Should().BeFalse();
        (await fresh.IysConsentEvents.CountAsync()).Should().Be(0);
    }

    /// <summary>
    /// Mekanizmanın kendisi: okunamayan yanıt kaç kez gelirse gelsin takvim
    /// tükenmez, kayıt Failed'a düşmez, kurtarma onu Expired yapamaz. Eskiden
    /// 4 okunamayan yanıt → Failed → (son tarih geçmişse) Expired idi.
    /// </summary>
    [Fact]
    public async Task Okunamayan_cevap_takvimi_hic_tuketmez_kayit_Failed_a_dusmez()
    {
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        var row = Pushed(Phone, BrandA);
        row.PushDeadline = DateTimeOffset.UtcNow.AddDays(-2);
        db.IysConsents.Add(row);
        await db.SaveChangesAsync();
        var client = new FakeIysClient(); // code "0", alıcı yanıtta yok

        for (var i = 0; i <= IysVerifySchedule.Backoff.Length; i++)
        {
            row = await db.IysConsents.SingleAsync();
            row.NextVerifyAt = DateTimeOffset.UtcNow.AddMinutes(-1);   // randevuyu getir
            await db.SaveChangesAsync();
            await Job(db, client).RunAsync();
        }

        client.SearchCalls.Should().HaveCount(IysVerifySchedule.Backoff.Length + 1);
        row = await db.IysConsents.SingleAsync();
        row.PushState.Should().Be(IysPushState.Pushed);
        row.VerifyAttempts.Should().Be(0);
        row.LastError.Should().BeNull();

        row.UpdatedAt = DateTimeOffset.UtcNow - IysConsentRecoveryJob.FailedRetryGrace - TimeSpan.FromMinutes(1);
        await db.SaveChangesAsync();
        await new IysConsentRecoveryJob(db, NullLogger<IysConsentRecoveryJob>.Instance).RunAsync();
        (await db.IysConsents.SingleAsync()).PushState.Should().Be(IysPushState.Pushed,
            "kurtarma yalnız Failed'a bakar; cevapsız kayıt Expired'a sürüklenmez");
    }

    [Fact]
    public async Task DI_kapsayicisi_isi_istege_bagli_bekleme_parametresiyle_kurar()
    {
        // Program.cs işi AddScoped ile kaydeder, Hangfire oradan çözer. Kurucudaki
        // isteğe bağlı TimeSpan? kayıtlı bir servis değil; kapsayıcı varsayılanı
        // kullanmazsa iş prod'da hiç başlamaz — ve hiçbir birim testi bunu görmez.
        var services = new ServiceCollection();
        services.AddDbContext<LicenseDbContext>(o =>
            o.UseInMemoryDatabase($"iys-verify-di-{Guid.NewGuid():N}"));
        services.AddSingleton<IIysClient>(new FakeIysClient());
        services.AddSingleton(Protection);
        services.AddScoped<NetgsmAccountService>();
        services.AddLogging();
        services.AddScoped<IysConsentVerifyJob>();

        await using var sp = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using var scope = sp.CreateAsyncScope();

        var job = scope.ServiceProvider.GetRequiredService<IysConsentVerifyJob>();
        await job.RunAsync();   // hesap yok → sessiz no-op
    }

    /// <summary>Üç ayrı numara: aynı üretilen gövde, farklı son hane.</summary>
    private static string[] Phones(int count)
    {
        var govde = TestPhone.NewNational()[..9];
        return Enumerable.Range(0, count).Select(i => $"+90{govde}{i}").ToArray();
    }

    /// <summary>
    /// Netgsm'in 2026-12-13 → 20 prod davranışı: içinde İYS'ye hiç girmemiş bir
    /// numara bulunan ÇOK alıcılı sorguda <c>query</c> dizisinden tek satır
    /// okunamıyor; aynı numaralar tek başına sorulunca nesne yanıtı okunuyor.
    /// </summary>
    private static Func<IReadOnlyList<string>, IysSearchResult> ZehirliParti(
        string zehirli, params string[] onayli)
        => recipients =>
        {
            var answer = new Dictionary<string, IysConsentStatus>();
            if (recipients.Count == 1 && onayli.Contains(recipients[0]))
                answer[recipients[0]] = IysConsentStatus.Onay;
            return new IysSearchResult("0", "{\"code\":\"0\"}", answer);
        };

    /// <summary>
    /// 2026-12-20 prod olayı: İYS'ye hiç girmemiş TEK numara, doğrulama partisini
    /// 7 gün okunamaz yaptı — 14 geçerli onay her 5 dakikada yeniden sorulup
    /// hiç doğrulanamadı. Çok alıcılı yanıtta okunamayan satırlar aynı koşuda
    /// tek tek sorulur; zehirli numara yalnız kendini bekletir.
    /// </summary>
    [Fact]
    public async Task Okunamayan_cok_alicili_partide_satirlar_tek_tek_sorulur_zehirli_numara_digerlerini_kilitlemez()
    {
        var name = $"iys-verify-{Guid.NewGuid():N}";
        var p = Phones(3);
        var (a, b, zehirli) = (p[0], p[1], p[2]);
        var client = new FakeIysClient { SearchBehavior = ZehirliParti(zehirli, a, b) };
        using (var db = NewDb(name))
        {
            SeedAccount(db, LicenseA, BrandA);
            db.IysConsents.AddRange(Pushed(a, BrandA), Pushed(b, BrandA), Pushed(zehirli, BrandA));
            await db.SaveChangesAsync();

            await Job(db, client).RunAsync();
        }

        client.SearchCalls[0].Should().HaveCount(3, "önce parti halinde sorulur");
        client.SearchCalls.Skip(1).Should().OnlyContain(c => c.Count == 1)
            .And.HaveCount(3, "okunamayan her satır tek başına bir kez");

        using var fresh = NewDb(name);
        var rows = await fresh.IysConsents.AsNoTracking().ToDictionaryAsync(c => c.Recipient);
        rows[a].PushState.Should().Be(IysPushState.Confirmed);
        rows[b].PushState.Should().Be(IysPushState.Confirmed);
        rows[zehirli].PushState.Should().Be(IysPushState.Pushed, "cevapsız kalan ertelenir, düşmez");
        rows[zehirli].VerifyAttempts.Should().Be(0);
    }

    [Fact]
    public async Task Tek_tek_sorgu_kosu_basina_sinirli_kalani_sonraki_kosuya_kalir()
    {
        // Netgsm ~10 istek/dk: parti başına 20 tekli sorgu oran sınırına çarpar
        // ve push işinin kotasını da yer. Fazlası ertelenir, sonraki koşuda sıra alır.
        // Hepsi tek başına okunur, parti halinde hiçbiri: kaç tanesinin
        // onaylandığı doğrudan sınırı gösterir (sıralamadan bağımsız).
        var p = Phones(IysConsentVerifyJob.MaxSingleFallbackPerBrandPerRun + 3);
        var client = new FakeIysClient { SearchBehavior = ZehirliParti(zehirli: "", p) };
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        db.IysConsents.AddRange(p.Select(x => Pushed(x, BrandA)));
        await db.SaveChangesAsync();

        await Job(db, client).RunAsync();

        client.SearchCalls.Should().HaveCount(1 + IysConsentVerifyJob.MaxSingleFallbackPerBrandPerRun);
        (await db.IysConsents.CountAsync(c => c.PushState == IysPushState.Confirmed))
            .Should().Be(IysConsentVerifyJob.MaxSingleFallbackPerBrandPerRun);
    }

    [Fact]
    public async Task Kod_sifir_degilse_tek_tek_sorulmaz()
    {
        // code ≠ 0 Netgsm'in isteği işlemediği demek (çoğu kez oran sınırı):
        // üstüne tekli sorgu yağdırmak durumu kötüleştirir.
        var p = Phones(2);
        var client = new FakeIysClient { Code = "80" };
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        db.IysConsents.AddRange(p.Select(x => Pushed(x, BrandA)));
        await db.SaveChangesAsync();

        await Job(db, client).RunAsync();

        client.SearchCalls.Should().ContainSingle();
    }

    /// <summary>
    /// Sınırsız 5 dk ertelemesi 7 gün boyunca 2.000'e yakın sorgu ve günde ~170
    /// görülmeyen hata satırı üretti; admin sayfasında hiçbir iz yoktu. Push'tan
    /// <see cref="IysConsentVerifyJob.UnansweredAlarmAfter"/> sonra hâlâ
    /// cevapsız kayıt: görünür hata notu + seyrek deneme. Durumu DEĞİŞMEZ —
    /// İYS cevap verince kendiliğinden doğrulanır (kayıp yok, fail-closed).
    /// </summary>
    [Fact]
    public async Task Uzun_suredir_cevapsiz_kayit_isaretlenir_ve_seyrek_sorulur()
    {
        var name = $"iys-verify-{Guid.NewGuid():N}";
        var log = new LogRecorder<IysConsentVerifyJob>();
        using (var db = NewDb(name))
        {
            SeedAccount(db, LicenseA, BrandA);
            var row = Pushed(Phone, BrandA);
            row.LastPushedAt = DateTimeOffset.UtcNow - IysConsentVerifyJob.UnansweredAlarmAfter
                               - TimeSpan.FromMinutes(1);
            db.IysConsents.Add(row);
            await db.SaveChangesAsync();

            await new IysConsentVerifyJob(db, new FakeIysClient(), Accounts(db), log, TimeSpan.Zero)
                .RunAsync();
        }

        using var fresh = NewDb(name);
        var r = await fresh.IysConsents.AsNoTracking().SingleAsync();
        r.PushState.Should().Be(IysPushState.Pushed);
        r.VerifyAttempts.Should().Be(0);
        r.LastError.Should().StartWith(IysConsentVerifyJob.UnansweredErrorPrefix);
        r.NextVerifyAt.Should().BeAfter(DateTimeOffset.UtcNow + IysConsentVerifyJob.TransientRetryDelay,
            "tavan: artık 5 dakikada bir değil");
        r.NextVerifyAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow + IysConsentVerifyJob.UnansweredSlowDelay);
        log.Entries.Should().Contain(e => e.Level == LogLevel.Error
                                          && e.Message.Contains("saattir"));
    }

    [Fact]
    public async Task Cevapsiz_isaretli_kayit_sonra_dogrulanirsa_not_temizlenir()
    {
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        var row = Pushed(Phone, BrandA);
        row.LastError = IysConsentVerifyJob.UnansweredErrorPrefix + " önceki koşu";
        db.IysConsents.Add(row);
        await db.SaveChangesAsync();

        await Job(db, new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Onay } }).RunAsync();

        var r = await db.IysConsents.SingleAsync();
        r.PushState.Should().Be(IysPushState.Confirmed);
        r.LastError.Should().BeNull();
    }

    [Fact]
    public async Task RET_donerse_yerel_ONAY_ezilmez_ama_gonderim_kesilir()
    {
        using var db = await SeedPushedAsync();
        var client = new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Ret } };

        await Job(db, client).RunAsync();

        var row = await db.IysConsents.SingleAsync();
        row.Status.Should().Be(IysConsentStatus.Onay, "kişinin bize verdiği onay ispat olarak durur");
        row.LastVerifiedStatus.Should().Be(IysConsentStatus.Ret);
        IysConsentGate.CanSend(row).Should().BeFalse();
    }

    [Fact]
    public async Task Randevusu_gelmemis_kayit_sorgulanmaz()
    {
        using var db = await SeedPushedAsync(nextVerifyAt: DateTimeOffset.UtcNow.AddHours(1));
        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        client.SearchCalls.Should().BeEmpty(
            "İYS işleme anlık değil; erken sorgu işlenmemiş kaydı RET sanar");
    }

    [Fact]
    public async Task ONAY_gelmezse_bir_sonraki_randevu_alinir()
    {
        using var db = await SeedPushedAsync(attempts: 0);
        var client = new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Ret } };

        await Job(db, client).RunAsync();

        var row = await db.IysConsents.SingleAsync();
        row.VerifyAttempts.Should().Be(1);
        row.NextVerifyAt.Should().NotBeNull();
        row.PushState.Should().Be(IysPushState.Pushed, "takvim bitmeden karar kesinleşmez");
    }

    [Fact]
    public async Task Takvim_tukenince_Failed_olur_ve_admin_listesine_duser()
    {
        using var db = await SeedPushedAsync(attempts: 3);
        var client = new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Ret } };

        await Job(db, client).RunAsync();

        var row = await db.IysConsents.SingleAsync();
        row.PushState.Should().Be(IysPushState.Failed);
        row.NextVerifyAt.Should().BeNull();
        row.LastError.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Sonuc_olay_tablosuna_yazilir()
    {
        using var db = await SeedPushedAsync();
        var client = new FakeIysClient { Answer = { [Phone] = IysConsentStatus.Onay } };

        await Job(db, client).RunAsync();

        var ev = await db.IysConsentEvents
            .SingleAsync(e => e.EventType == IysConsentEventType.SearchResult);
        ev.Status.Should().Be(IysConsentStatus.Onay);
        ev.ApiResponseCode.Should().Be("0");
        ev.LicenseId.Should().Be(LicenseA, "kanıt kiracıya bağlanabilmeli");
        ev.BrandCode.Should().Be(BrandA);
    }

    [Fact]
    public async Task Marka_turu_yalniz_kendi_numaralarini_sorar_ve_kendi_kotasini_alir()
    {
        // Spec sözleşme #12. İki markanın kuyruğu da EŞİT öncelikli (aynı eski
        // randevu) ve tam kotalık; kayıtlar dönüşümlü ekleniyor ki global sıranın
        // ilk MaxPerBrandPerRun'ı iki markayı da içersin.
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        SeedAccount(db, LicenseB, BrandB);

        var old = DateTimeOffset.UtcNow.AddHours(-2);
        var aPhones = new List<string>();
        var bPhones = new List<string>();
        // Üretilen ortak önek + marka hanesi + sıra no: iki liste kesişmez.
        var onek = TestPhone.NewNational()[..6];
        for (var i = 0; i < IysConsentVerifyJob.MaxPerBrandPerRun; i++)
        {
            aPhones.Add($"+90{onek}1{i:D3}");
            bPhones.Add($"+90{onek}2{i:D3}");
            db.IysConsents.Add(Pushed(aPhones[i], BrandA, nextVerifyAt: old));
            db.IysConsents.Add(Pushed(bPhones[i], BrandB, nextVerifyAt: old));
        }
        await db.SaveChangesAsync();

        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        var askedForA = new List<string>();
        var askedForB = new List<string>();
        for (var i = 0; i < client.SearchCalls.Count; i++)
            (client.SearchAccounts[i].BrandCode == BrandA ? askedForA : askedForB)
                .AddRange(client.SearchCalls[i]);

        askedForA.Should().OnlyContain(p => aPhones.Contains(p),
            "onay MARKA bazlıdır: aynı numara A'da ONAY, B'de RET olabilir. "
            + "B'nin numarası A'nın kimliğiyle sorulursa A'nın cevabı B'nin "
            + "satırına yazılır — hiçbir hata fırlamaz, sessiz veri bozulması olur");
        askedForB.Should().OnlyContain(p => bPhones.Contains(p), "aynısı ters yönde");

        // Distinct: sahte istemci kimseyi yanıtlamıyor, okunamayan satırların bir
        // kısmı tek başına yeniden soruluyor (zehirli parti yalıtımı). Kota
        // sorulan KAYIT sayısıdır, istek sayısı değil.
        askedForA.Distinct().Should().HaveCount(IysConsentVerifyJob.MaxPerBrandPerRun);
        askedForB.Distinct().Should().HaveCount(IysConsentVerifyJob.MaxPerBrandPerRun,
            "koşu sınırı marka BAŞINA uygulanır; ortak havuz olsaydı B, A'nın "
            + "kuyruğunun arkasında yarım kotayla kalırdı (hat başı tıkanması)");
    }

    [Fact]
    public async Task Dusen_marka_turunun_kirli_kayitlari_sonraki_markayla_yazilmaz()
    {
        // Bütün marka turları aynı scoped DbContext'i paylaşıyor. A'nın
        // SaveChangesAsync'i patlarsa A'nın eklediği olaylar change tracker'da
        // askıda kalır; temizlenmezse B'nin turu SaveChanges dediğinde onlar da
        // yazılır — A'nın BAŞARISIZ turu B'nin turunda commit edilmiş olur.
        var fail = new FailOnceOnSaveInterceptor { FailBrand = BrandA };
        using var db = NewDb(fail);
        SeedAccount(db, LicenseA, BrandA);
        SeedAccount(db, LicenseB, BrandB);
        var (telefonA, telefonB) = TwoPhones();
        db.IysConsents.Add(Pushed(telefonA, BrandA));
        db.IysConsents.Add(Pushed(telefonB, BrandB));
        await db.SaveChangesAsync();

        // A da CEVAP almalı: cevapsız satır olay eklemez, o zaman A'nın kaydı
        // patlamaz ve test yanlış sebeple yeşil kalır.
        var client = new FakeIysClient
        {
            Answer = { [telefonA] = IysConsentStatus.Ret, [telefonB] = IysConsentStatus.Onay },
        };

        await Job(db, client).RunAsync();

        fail.Fired.Should().BeTrue("öncül: A'nın kaydı gerçekten patladı");
        var leaked = await db.IysConsentEvents.CountAsync(e => e.BrandCode == BrandA);
        leaked.Should().Be(0,
            "A'nın kaydedilemeyen doğrulama olayı B'nin SaveChanges'ine binerek "
            + "veritabanına girmemeli (çapraz kiracı yazma)");

        var b = await db.IysConsents.SingleAsync(c => c.BrandCode == BrandB);
        b.PushState.Should().Be(IysPushState.Confirmed,
            "B'nin kendi turu A'nın arızasından bağımsız tamamlanmalı");
    }

    [Fact]
    public async Task Onceki_marka_patlasa_bile_cozulemeyen_sifrenin_hatasi_kalici_yazilir()
    {
        // Yukarıdaki Clear() düzeltmesinin doğurduğu SIRALAMAYA BAĞLI sessiz
        // kayıp. A'nın SaveChanges'i düşünce catch bloğu change tracker'ı
        // boşaltıyor; hesap listesi tracked gelseydi B'nin hesap nesnesi de
        // detach olur, "şifre çözülemedi" yazımı hiçbir hata vermeden
        // kaybolurdu — LastError'ın var olma sebebi olan görünürlük tam da
        // arıza anında yok olurdu.
        var name = $"iys-verify-{Guid.NewGuid():N}";
        var t0 = DateTimeOffset.UtcNow.AddHours(-1);
        var fail = new FailOnceOnSaveInterceptor { FailBrand = BrandA };

        using (var db = NewDb(name, fail))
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

            var (telefonA, telefonB) = TwoPhones();
            db.IysConsents.Add(Pushed(telefonA, BrandA));
            db.IysConsents.Add(Pushed(telefonB, BrandB));
            await db.SaveChangesAsync();

            // A CEVAP almalı ki turu olay eklesin ve kaydı patlasın (öncül).
            await Job(db, new FakeIysClient { Answer = { [telefonA] = IysConsentStatus.Ret } }).RunAsync();
            fail.Fired.Should().BeTrue("öncül: A'nın kaydı gerçekten patladı");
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
    public async Task Gecici_hata_randevuyu_ILERI_alir_ama_takvimi_tuketmez()
    {
        // Randevunun DİSKE indiğini doğrulamak zorundayız. İşi koşturan
        // context'ten okumak identity-map totolojisidir: hata yolundaki
        // SaveChangesAsync silinse bile bellekteki nesne ileri alınmış
        // görünür, test yeşil kalır. Oysa gerçek hayatta değer kalıcı
        // olmazsa SONRAKİ koşu aynı kayıtları yeniden seçer — düzeltmenin
        // tam olarak önlemek için var olduğu hat başı tıkanması geri gelir.
        var name = $"iys-verify-{Guid.NewGuid():N}";
        using (var db = await SeedPushedAsync(name: name))
        {
            var client = new FakeIysClient();
            client.ThrowByBrand[BrandA] = new HttpRequestException("ağ");

            await Job(db, client).RunAsync();
        }

        using var fresh = NewDb(name);
        var row = await fresh.IysConsents.AsNoTracking().SingleAsync();
        row.NextVerifyAt.Should().BeAfter(DateTimeOffset.UtcNow,
            "randevu olduğu yerde kalırsa aynı kayıt her koşuda ilk sırayı kapar");
        row.VerifyAttempts.Should().Be(0,
            "VerifyAttempts İYS cevabını bekleme takvimidir; ağ hatası onu tüketmemeli");
        row.PushState.Should().Be(IysPushState.Pushed);
        row.UpdatedAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow,
            "UpdatedAt randevu değil dokunulma damgasıdır; geleceğe yazılırsa "
            + "satırı zaman aralığına göre süzen her sorgu yanılır");

        // Gerçek sonucu da sına: ertelenen randevu yüzünden SONRAKİ koşu bu
        // kaydı hiç sormamalı. İddianın kendisi bu; damga yalnız aracı.
        using var second = NewDb(name);
        var again = new FakeIysClient();
        await Job(second, again).RunAsync();
        again.SearchCalls.Should().BeEmpty(
            "ertelenen kayıt bir sonraki koşuda sıra kapmamalı");
    }

    [Fact]
    public async Task Sorgu_kendi_markasinin_kimligiyle_gider()
    {
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        SeedAccount(db, LicenseB, BrandB);
        var (telefonA, telefonB) = TwoPhones();
        db.IysConsents.Add(Pushed(telefonA, BrandA));
        db.IysConsents.Add(Pushed(telefonB, BrandB));
        await db.SaveChangesAsync();

        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        client.SearchAccounts.Should().HaveCount(2);
        for (var i = 0; i < client.SearchCalls.Count; i++)
        {
            var expectedPhone = client.SearchAccounts[i].BrandCode == BrandA
                ? telefonA : telefonB;
            client.SearchCalls[i].Should().Equal(expectedPhone);
        }
    }

    [Fact]
    public async Task Bir_yayincinin_yapilandirma_hatasi_digerini_durdurmaz()
    {
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        SeedAccount(db, LicenseB, BrandB);
        var (telefonA, telefonB) = TwoPhones();
        db.IysConsents.Add(Pushed(telefonA, BrandA));
        db.IysConsents.Add(Pushed(telefonB, BrandB));
        await db.SaveChangesAsync();

        var client = new FakeIysClient { Answer = { [telefonB] = IysConsentStatus.Onay } };
        client.ThrowByBrand[BrandA] = new IysConfigurationException("60", "marka kodu");

        await Job(db, client).RunAsync();

        var b = await db.IysConsents.SingleAsync(c => c.BrandCode == BrandB);
        b.PushState.Should().Be(IysPushState.Confirmed, "B, A'nın bozuk ayarından etkilenmemeli");
    }

    [Fact]
    public async Task Sifresi_cozulemeyen_hesap_Verified_kalir_turu_atlanir_digeri_sorulmaya_devam_eder()
    {
        // Push işiyle aynı karar: anahtar arızasında hesabı Failed işaretlemek
        // geri alınamaz (Failed → Verified dönen kod yolu yok, collector markayı
        // yalnız Verified hesaptan çözer). Turu atla, durumu koru, arızayı yaz.
        using var db = NewDb();
        SeedAccount(db, LicenseA, BrandA);
        SeedAccount(db, LicenseB, BrandB);

        // Başka bir anahtarla korunan metin: bu sağlayıcı onu çözemez.
        var foreign = new EphemeralDataProtectionProvider()
            .CreateProtector("OrderDeck.Netgsm.Password.v1")
            .Protect($"pw-{Guid.NewGuid():N}");
        var broken = await db.NetgsmAccounts.SingleAsync(a => a.LicenseId == LicenseA);
        broken.PasswordProtected = foreign;

        var (telefonA, telefonB) = TwoPhones();
        db.IysConsents.Add(Pushed(telefonA, BrandA));
        db.IysConsents.Add(Pushed(telefonB, BrandB));
        await db.SaveChangesAsync();

        var client = new FakeIysClient { Answer = { [telefonB] = IysConsentStatus.Onay } };

        await Job(db, client).RunAsync();

        var acct = await db.NetgsmAccounts.SingleAsync(a => a.LicenseId == LicenseA);
        acct.Status.Should().Be(NetgsmAccountStatus.Verified,
            "geçici anahtar arızası o yayıncının yeni onay toplamasını da durdurmamalı");
        acct.LastError.Should().NotBeNullOrEmpty("arıza panelde görünür olmalı");

        client.SearchAccounts.Select(a => a.BrandCode).Should().NotContain(BrandA);
        var b = await db.IysConsents.SingleAsync(c => c.BrandCode == BrandB);
        b.PushState.Should().Be(IysPushState.Confirmed,
            "B, A'nın anahtar sorunundan etkilenmemeli");
    }

    [Fact]
    public async Task Hic_dogrulanmis_hesap_yokken_TEK_bir_sorgu_bile_gitmez()
    {
        // Push işinin kardeşi (bkz. IysConsentPushJobTests): boru hattı KAPALI
        // doğuyor. Bu değişiklik prod'a hiçbir NetgsmAccount satırı yazmadan
        // çıkıyor; satır elle açılana kadar İYS'ye tek bir istek bile gitmemeli.
        //
        // Randevusu GELMİŞ kayıtlar var — yani iş "yapacak iş yok" diye değil,
        // "kimin kimliğiyle soracağımı bilmiyorum" diye susuyor. Markayı kaydın
        // kendisinden türeten ("BrandCode zaten satırda yazıyor, hesap turuna ne
        // gerek var?") her sadeleştirme bu testi kırar: o marka için ONAY/RET
        // cevabı bir BAŞKA yayıncının kimliğiyle sorulur ve gelen yanlış cevap
        // hiçbir hata fırlatmadan doğru satıra yazılır.
        using var db = NewDb();
        db.IysConsents.Add(Pushed(TestPhone.NewE164(), BrandA));
        db.IysConsents.Add(Pushed(TestPhone.NewE164(), BrandB));
        await db.SaveChangesAsync();

        var client = new FakeIysClient();

        await Job(db, client).RunAsync();

        client.SearchCalls.Should().BeEmpty();
        (await db.IysConsents.AsNoTracking().ToListAsync())
            .Should().OnlyContain(c => c.PushState == IysPushState.Pushed,
                "kayıtlar randevusunu koruyarak beklemeli; kurulum bitince sorulacaklar");
    }
}
