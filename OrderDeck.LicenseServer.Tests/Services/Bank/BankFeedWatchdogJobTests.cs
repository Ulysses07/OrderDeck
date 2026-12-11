using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Observability;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Besleme bekçisi (banka havalesi spec'i 2026-10-10 §14 "Gözlem", §2.7; S3c planı Görev 8, Karar 7-8): yalnız sorular açık
/// (<c>enabled</c>) lisansta bayat beslemeyi, takılı hareketi ve kalıcı bağlantı hatasını lisans × neden başına günde bir kez
/// yöneticiye yazar; tekilleştirme kalıcı tabloda (<see cref="BankFeedAlert"/>), işaret gönderimden sonra; gövdede kişisel veri ve
/// Obifin'in hata metni yok. Her test taze InMemory deposu; banka anahtarı, kimlikler, adres ve hata metni üretilir.
/// </summary>
public sealed class BankFeedWatchdogJobTests
{
    /// <summary>Geçerli banka anahtarı (üretilir) ve 30 dakikalık bayatlık eşiği.</summary>
    private static readonly BankOptions Bank = new()
    {
        HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", StaleFeedAfterMinutes = 30,
    };

    /// <summary>09:41 UTC.</summary>
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 9, 41, 0, TimeSpan.Zero);

    /// <summary>Sabit saat (<c>DataDestructionDigestJobTests</c> deseni). İş yalnız <see cref="TimeProvider.GetUtcNow"/>'u okur;
    /// gövdedeki anların UTC yazıldığını <see cref="E_posta_lisans_basina_satir_kisisel_veri_ve_LastError_metni_yok"/>'un UTC+3
    /// ofsetli son çekimi kanıtlar.</summary>
    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    [Fact]
    public async Task Enabled_lisans_yoksa_e_posta_yok()
    {
        var root = new InMemoryDatabaseRoot();
        await using (var seed = NewDb(root))
        {
            // Bayrağı kapalı, bağlantısı bayat ve hatalı; bayraklı ama bağlantısı durdurulmuş; bayraklı ama bağlantısız.
            await AddLicenseAsync(seed, flag: false, status: ObifinConnectionStatus.Failed, lastPolled: null,
                lastError: $"obifin-{Guid.NewGuid():N}");
            await AddLicenseAsync(seed, status: ObifinConnectionStatus.Disabled, lastPolled: null);
            await AddLicenseAsync(seed, status: null);
        }
        var email = new TestEmailSender();

        await using var db = NewDb(root);
        var sent = await Job(db, email, new FixedClock(T0)).RunAsync();

        sent.Should().Be(0);
        email.Sent.Should().BeEmpty("sorular açık lisans yok (§2.7)");
        (await db.BankFeedAlerts.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Bayat_besleme_bos_ya_da_esikten_eski_uyarir_sayacin_feedStaleiyle_ayni_esik()
    {
        var root = new InMemoryDatabaseRoot();
        Guid fresh, old, empty;
        await using (var seed = NewDb(root))
        {
            fresh = await AddLicenseAsync(seed, lastPolled: T0.AddMinutes(-29));
            old = await AddLicenseAsync(seed, lastPolled: T0.AddMinutes(-31));
            empty = await AddLicenseAsync(seed, lastPolled: null);
        }
        var email = new TestEmailSender();

        await using var db = NewDb(root);
        var sent = await Job(db, email, new FixedClock(T0)).RunAsync();

        sent.Should().Be(2, "29 dakikalık veri eşiğin içinde");
        var body = email.Sent.Should().ContainSingle().Subject.PlainBody;
        body.Should().Contain($"lisans {old:D}: stale ·").And.Contain($"lisans {empty:D}: stale ·")
            .And.NotContain(fresh.ToString("D"));
        (await db.BankFeedAlerts.AsNoTracking().Select(a => new { a.LicenseId, a.Reason, a.LastSentAt }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new { LicenseId = old, Reason = BankFeedAlertReason.Stale, LastSentAt = T0 },
                new { LicenseId = empty, Reason = BankFeedAlertReason.Stale, LastSentAt = T0 },
            });

        // Sayacın feedStale'i aynı eşikle aynı kararı verir (takılı hareket yok: bayatlık kolu tek başına).
        var reader = BankServiceGraph.Build(db, Bank).Reader;
        (await reader.CountAsync(fresh, staff: false, T0, CancellationToken.None)).FeedStale.Should().BeFalse();
        (await reader.CountAsync(old, staff: false, T0, CancellationToken.None)).FeedStale.Should().BeTrue();
        (await reader.CountAsync(empty, staff: false, T0, CancellationToken.None)).FeedStale.Should().BeTrue();
    }

    [Fact]
    public async Task Takili_hareket_uyarir()
    {
        var root = new InMemoryDatabaseRoot();
        Guid license;
        await using (var seed = NewDb(root))
        {
            license = await AddLicenseAsync(seed, lastPolled: T0.AddMinutes(-5));
            await AddStuckTransactionAsync(seed, license, fetchedAt: T0.AddMinutes(-16));
        }
        var email = new TestEmailSender();

        await using var db = NewDb(root);
        var sent = await Job(db, email, new FixedClock(T0)).RunAsync();

        sent.Should().Be(1);
        email.Sent.Should().ContainSingle().Which.PlainBody.Should()
            .Contain($"lisans {license:D}: stuck · son banka verisi {T0.AddMinutes(-5):yyyy-MM-dd HH:mm} UTC · takılı 1 · bağlantı verified");
        (await db.BankFeedAlerts.AsNoTracking().SingleAsync()).Reason.Should().Be(BankFeedAlertReason.Stuck);
    }

    [Fact]
    public async Task Baglanti_hatasi_yalniz_Failed_ya_da_Unverified_de_gecici_hata_uyarmaz()
    {
        var root = new InMemoryDatabaseRoot();
        Guid verified, failed, unverified;
        await using (var seed = NewDb(root))
        {
            verified = await AddLicenseAsync(seed, status: ObifinConnectionStatus.Verified, lastPolled: T0.AddMinutes(-5),
                lastError: $"obifin-{Guid.NewGuid():N}");
            failed = await AddLicenseAsync(seed, status: ObifinConnectionStatus.Failed, lastPolled: T0.AddMinutes(-5),
                lastError: $"obifin-{Guid.NewGuid():N}");
            unverified = await AddLicenseAsync(seed, status: ObifinConnectionStatus.Unverified, lastPolled: T0.AddMinutes(-5),
                lastError: $"obifin-{Guid.NewGuid():N}");
        }
        var email = new TestEmailSender();

        await using var db = NewDb(root);
        var sent = await Job(db, email, new FixedClock(T0)).RunAsync();

        sent.Should().Be(2, "Verified'daki hata geçicidir: sonraki başarılı çekim temizler, kalıcıysa bayatlık kolu yakalar");
        var body = email.Sent.Should().ContainSingle().Subject.PlainBody;
        body.Should().Contain($"lisans {failed:D}: connection ·").And.Contain("bağlantı failed")
            .And.Contain($"lisans {unverified:D}: connection ·").And.Contain("bağlantı unverified")
            .And.NotContain(verified.ToString("D"));
        (await db.BankFeedAlerts.AsNoTracking().Select(a => new { a.LicenseId, a.Reason }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new { LicenseId = failed, Reason = BankFeedAlertReason.Connection },
                new { LicenseId = unverified, Reason = BankFeedAlertReason.Connection },
            });
    }

    [Fact]
    public async Task E_posta_lisans_basina_satir_kisisel_veri_ve_LastError_metni_yok()
    {
        var root = new InMemoryDatabaseRoot();
        var lastError = $"obifin-{Guid.NewGuid():N}";
        // Son çekim UTC+3 ofsetiyle saklanır (07:41 UTC = 10:41 +03): gövde anı UTC'ye çevirip yazmalı.
        var polled = T0.AddHours(-2).ToOffset(TimeSpan.FromHours(3));
        Guid first, second;
        await using (var seed = NewDb(root))
        {
            first = await AddLicenseAsync(seed, status: ObifinConnectionStatus.Failed, lastPolled: polled, lastError: lastError);
            second = await AddLicenseAsync(seed, status: ObifinConnectionStatus.Unverified, lastPolled: null);
        }
        var email = new TestEmailSender();
        var log = new LogRecorder<BankFeedWatchdogJob>();

        await using var db = NewDb(root);
        var sent = await Job(db, email, new FixedClock(T0), log: log).RunAsync();

        sent.Should().Be(2);
        var mail = email.Sent.Should().ContainSingle("koşu başına tek e-posta").Subject;
        mail.Subject.Should().Be(BankFeedWatchdogJob.Subject).And.Be("[OrderDeck] Banka beslemesi uyarısı");
        var lines = new Dictionary<Guid, string>
        {
            [first] = $"lisans {first:D}: stale, connection · son banka verisi 2026-12-10 07:41 UTC · takılı 0 · bağlantı failed",
            [second] = $"lisans {second:D}: stale · son banka verisi yok · takılı 0 · bağlantı unverified",
        };
        mail.PlainBody.Split('\n').Should().Equal(
            new[] { "Banka beslemesi bekçisi — 2026-12-10 09:41 UTC — eşik 30 dk; ayrıntı admin/obifin" }
                .Concat(lines.Keys.Order().Select(id => lines[id])),
            "ilk satır an ve eşik; sonra lisans başına tek satır, Id sırasıyla");
        mail.PlainBody.Should().NotContain(lastError, "Obifin'in serbest hata metni e-postaya girmez");
        mail.HtmlBody.Should().NotContain(lastError);

        var warnings = log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
        warnings.Should().BeEquivalentTo(new[]
        {
            $"Bank feed watchdog alert (license={first}, reasons=stale, connection, stuck=0, connection=failed)",
            $"Bank feed watchdog alert (license={second}, reasons=stale, stuck=0, connection=unverified)",
        });
        warnings.Should().OnlyContain(w => !w.Contains(lastError));
    }

    [Fact]
    public async Task Ayni_lisans_ve_neden_23_5_saat_icinde_ikinci_kez_gitmez_suresi_gecince_gider_yeni_neden_hemen_gider()
    {
        // Her adım yeni bağlam ve yeni iş örneği: yeniden başlatma ve deploy tekilleştirmeyi sıfırlamaz, durum yalnız tabloda.
        var root = new InMemoryDatabaseRoot();
        Guid license;
        await using (var seed = NewDb(root))
            license = await AddLicenseAsync(seed, lastPolled: null);
        var email = new TestEmailSender();

        async Task<int> RunAtAsync(DateTimeOffset at)
        {
            await using var db = NewDb(root);
            return await Job(db, email, new FixedClock(at)).RunAsync();
        }

        async Task<Dictionary<BankFeedAlertReason, DateTimeOffset>> MarksAsync()
        {
            await using var db = NewDb(root);
            return await db.BankFeedAlerts.AsNoTracking().Where(a => a.LicenseId == license)
                .ToDictionaryAsync(a => a.Reason, a => a.LastSentAt);
        }

        // t0: stale gider.
        (await RunAtAsync(T0)).Should().Be(1);
        email.Sent.Should().ContainSingle().Which.PlainBody.Should().Contain($"lisans {license:D}: stale ·");
        (await MarksAsync()).Should().BeEquivalentTo(new Dictionary<BankFeedAlertReason, DateTimeOffset>
        {
            [BankFeedAlertReason.Stale] = T0,
        });

        // t0+1 sa: takılı hareket doğar; yalnız stuck gider (stale'in 24 saati dolmadı).
        await using (var seed = NewDb(root))
            await AddStuckTransactionAsync(seed, license, fetchedAt: T0.AddMinutes(30));
        (await RunAtAsync(T0.AddHours(1))).Should().Be(1);
        email.Sent.Should().HaveCount(2);
        email.Sent.Where(m => m.PlainBody.Contains($"lisans {license:D}: stuck ·")).Should().ContainSingle();
        (await MarksAsync()).Should().BeEquivalentTo(new Dictionary<BankFeedAlertReason, DateTimeOffset>
        {
            [BankFeedAlertReason.Stale] = T0,
            [BankFeedAlertReason.Stuck] = T0.AddHours(1),
        });

        // t0+23 sa: iki neden de süreli; e-posta yok.
        (await RunAtAsync(T0.AddHours(23))).Should().Be(0);
        email.Sent.Should().HaveCount(2);

        // Tam t0+24 sa: stale yeniden gider; stuck'ın 23 saati 23,5 saatlik en kısa aralığı doldurmadı.
        (await RunAtAsync(T0.AddHours(24))).Should().Be(1);
        email.Sent.Should().HaveCount(3);
        email.Sent.Where(m => m.PlainBody.Contains($"lisans {license:D}: stale ·")).Should().HaveCount(2);
        (await MarksAsync()).Should().BeEquivalentTo(new Dictionary<BankFeedAlertReason, DateTimeOffset>
        {
            [BankFeedAlertReason.Stale] = T0.AddHours(24),
            [BankFeedAlertReason.Stuck] = T0.AddHours(1),
        });
    }

    [Fact]
    public async Task Tekrar_uyari_birkac_saniye_erken_baslayan_24_saat_kosusunda_gider_23_5_saatten_once_gitmez()
    {
        // Hangfire koşuyu tam :12:00.000'da başlatmaz: işaret koşunun başındaki an, ertesi günün koşusu birkaç saniye erken
        // başlayabilir. Pay olmadan uyarı bir saat kayar (25 saat) ve saat sürekli ileri kayardı (kontrolcü kararı 15).
        var root = new InMemoryDatabaseRoot();
        Guid license;
        await using (var seed = NewDb(root))
            license = await AddLicenseAsync(seed, lastPolled: null);
        var email = new TestEmailSender();

        async Task<int> RunAtAsync(DateTimeOffset at)
        {
            await using var db = NewDb(root);
            return await Job(db, email, new FixedClock(at)).RunAsync();
        }

        async Task<DateTimeOffset> StaleMarkAsync()
        {
            await using var db = NewDb(root);
            return (await db.BankFeedAlerts.AsNoTracking()
                .SingleAsync(a => a.LicenseId == license && a.Reason == BankFeedAlertReason.Stale)).LastSentAt;
        }

        (await RunAtAsync(T0.AddSeconds(4))).Should().Be(1, "ilk koşu birkaç saniye geç başladı");

        // 23 saat ve 23,5 saatin hemen öncesi: aynı durum için ikinci uyarı yok (§14 "günde bir kez").
        (await RunAtAsync(T0.AddHours(23))).Should().Be(0);
        (await RunAtAsync(T0.AddHours(23).AddMinutes(30).AddSeconds(3))).Should().Be(0, "23,5 saat dolmadı");
        email.Sent.Should().ContainSingle();

        // Ertesi günün koşusu ilkinden birkaç saniye erken başlar: yine de gider.
        var nextDay = T0.AddHours(24).AddSeconds(-2);
        (await RunAtAsync(nextDay)).Should().Be(1, "24. saatin koşusu birkaç saniye erken başlasa da gider");
        email.Sent.Should().HaveCount(2);
        (await StaleMarkAsync()).Should().Be(nextDay);

        // Saat kaymaz: bir sonraki günün yine birkaç saniye erken başlayan koşusu da gider.
        (await RunAtAsync(nextDay.AddHours(24).AddSeconds(-3))).Should().Be(1);
        email.Sent.Should().HaveCount(3);
    }

    [Fact]
    public async Task Tekrar_esigi_sinir_dahil_tam_23_5_saatte_gider()
    {
        // Eşik LastSentAt <= now − RepeatAfter + RepeatSlack: tam 23,5 saatte gider (sınır dahil), bir saniye öncesinde gitmez.
        var root = new InMemoryDatabaseRoot();
        await using (var seed = NewDb(root))
            await AddLicenseAsync(seed, lastPolled: null);
        var email = new TestEmailSender();

        async Task<int> RunAtAsync(DateTimeOffset at)
        {
            await using var db = NewDb(root);
            return await Job(db, email, new FixedClock(at)).RunAsync();
        }

        (await RunAtAsync(T0)).Should().Be(1);
        (await RunAtAsync(T0.AddHours(23.5).AddSeconds(-1))).Should().Be(0, "sınırın bir saniye öncesi");
        (await RunAtAsync(T0.AddHours(23.5))).Should().Be(1, "tam 23,5 saat: sınır dahil");
        email.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task Gonderim_duserse_isaret_yazilmaz_is_duser_sonraki_kosu_yeniden_gonderir()
    {
        var root = new InMemoryDatabaseRoot();
        Guid license;
        await using (var seed = NewDb(root))
            license = await AddLicenseAsync(seed, lastPolled: null);

        // SMTP hatası: iş düşer, işaret yazılmaz.
        var email = new TestEmailSender { FailWith = _ => new InvalidOperationException("smtp benzetimi") };
        await using (var db = NewDb(root))
        {
            var run = () => Job(db, email, new FixedClock(T0)).RunAsync();
            await run.Should().ThrowAsync<InvalidOperationException>();
        }
        email.Sent.Should().BeEmpty();
        await using (var db = NewDb(root))
            (await db.BankFeedAlerts.AsNoTracking().CountAsync()).Should().Be(0, "gönderilmeyen e-posta işaretlenmez");

        // Boş adres: uyarı varken iş düşer (imha özetiyle aynı), işaret yazılmaz.
        var noAddress = new TestEmailSender();
        await using (var db = NewDb(root))
        {
            var run = () => Job(db, noAddress, new FixedClock(T0.AddMinutes(5)), withAddress: false).RunAsync();
            await run.Should().ThrowAsync<InvalidOperationException>();
        }
        noAddress.Sent.Should().BeEmpty();
        await using (var db = NewDb(root))
            (await db.BankFeedAlerts.AsNoTracking().CountAsync()).Should().Be(0);

        // Sonraki koşu: gönderim düzelir, e-posta gider ve işaret yazılır.
        email.FailWith = null;
        await using (var db = NewDb(root))
            (await Job(db, email, new FixedClock(T0.AddHours(1))).RunAsync()).Should().Be(1);
        email.Sent.Should().ContainSingle().Which.PlainBody.Should().Contain($"lisans {license:D}: stale ·");
        await using (var db = NewDb(root))
            (await db.BankFeedAlerts.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(new
            {
                LicenseId = license, Reason = BankFeedAlertReason.Stale, LastSentAt = T0.AddHours(1),
            });
    }

    [Fact]
    public async Task Duzelen_durum_e_posta_uretmez_satir_kalir()
    {
        var root = new InMemoryDatabaseRoot();
        Guid license;
        await using (var seed = NewDb(root))
            license = await AddLicenseAsync(seed, lastPolled: null);
        var email = new TestEmailSender();
        await using (var db = NewDb(root))
            (await Job(db, email, new FixedClock(T0)).RunAsync()).Should().Be(1);

        // Taze veri gelir: 24 saat sonra bile e-posta yok ("düzeldi" e-postası yok), satır durur.
        var later = T0.AddHours(25);
        await using (var db = NewDb(root))
        {
            var connection = await db.ObifinConnections.SingleAsync(c => c.LicenseId == license);
            connection.LastPolledAt = later.AddMinutes(-5);
            await db.SaveChangesAsync();
        }
        await using (var db = NewDb(root))
            (await Job(db, email, new FixedClock(later)).RunAsync()).Should().Be(0);

        email.Sent.Should().ContainSingle();
        await using (var db = NewDb(root))
            (await db.BankFeedAlerts.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(new
            {
                LicenseId = license, Reason = BankFeedAlertReason.Stale, LastSentAt = T0,
            });
    }

    private static LicenseDbContext NewDb(InMemoryDatabaseRoot root) =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase("bank-feed-watchdog", root).Options);

    private static AdminJobAlerts Alerts(TestEmailSender email, bool withAddress)
        => new(email, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [AdminJobAlerts.AlertEmailKey] = withAddress ? $"ops-{Guid.NewGuid():N}@example.test" : "",
        }).Build(), NullLogger<AdminJobAlerts>.Instance);

    private static BankFeedWatchdogJob Job(LicenseDbContext db, TestEmailSender email, TimeProvider clock,
        bool withAddress = true, ILogger<BankFeedWatchdogJob>? log = null)
        => new(db, BankServiceGraph.Build(db, Bank).Reader, Alerts(email, withAddress), Options.Create(Bank),
            log ?? NullLogger<BankFeedWatchdogJob>.Instance, clock);

    /// <summary>Lisans (bayrak, <see cref="T0"/>'dan 60 gün önceki <c>Since</c>, üretilmiş kiracı) ve isteğe bağlı Obifin bağlantısı
    /// (<paramref name="status"/> null ise yok); varsayılanlarla <c>enabled</c>, bağlantı Verified. Hesap satırı yok: son banka verisi
    /// bağlantının son çekimidir. Kaydeder, lisans Id'sini döner.</summary>
    private static async Task<Guid> AddLicenseAsync(LicenseDbContext db, bool flag = true,
        ObifinConnectionStatus? status = ObifinConnectionStatus.Verified, DateTimeOffset? lastPolled = null,
        string? lastError = null)
    {
        var license = Guid.NewGuid();
        db.Licenses.Add(new License
        {
            Id = license, CustomerId = Guid.NewGuid(), LicenseKey = $"bfw-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = T0.AddDays(-90), ExpiresAt = T0.AddDays(30), BankQuestionsEnabled = flag,
            BankQuestionsSince = T0.AddDays(-60),
        });
        if (status is { } s)
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = license, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = s, LastPolledAt = lastPolled, LastError = lastError, CreatedAt = T0.AddDays(-90), UpdatedAt = T0,
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return license;
    }

    /// <summary>Takılı hareket: <c>Since</c>'ten yeni, gelen, tutarı sıfır olmayan, satırı karar katmanına girmemiş
    /// (<see cref="PaymentMatchDecision.None"/>); çekimi <paramref name="fetchedAt"/>.</summary>
    private static async Task AddStuckTransactionAsync(LicenseDbContext db, Guid license, DateTimeOffset fetchedAt)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 10m, Currency = "TL",
            OccurredAt = fetchedAt.AddMinutes(-1), FetchedAt = fetchedAt,
        };
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, Layer = PaymentMatchLayer.NameAmount,
            Status = PaymentMatchStatus.Proposed, Decision = PaymentMatchDecision.None, CreatedAt = fetchedAt,
            UpdatedAt = fetchedAt,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }
}
