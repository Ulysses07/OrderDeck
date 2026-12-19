using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary><see cref="ApiFactory"/> + <c>SalesSync</c> ayarları dolu (Ws yayımlanmış, KVKK boşaltması açık). İade kuralının
/// masaüstü alt sınırı da aynı sürüm (iade planı G15): kuralı açılmış lisans örnekleri kitin WPF başlığıyla yazar.</summary>
public sealed class SalesSyncConfiguredApiFactory : ApiFactory
{
    public const string MinClientVersion = "0.9.11";

    protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
    {
        ["SalesSync:MinClientVersion"] = MinClientVersion,
        ["SalesSync:ScrubOrderTextOnPurge"] = "true",
        [OrderReturnsConfiguredApiFactory.ConfigKey] = MinClientVersion,
    };
}

/// <summary>
/// <c>POST sales/hello</c> ve <c>GET sales/state</c> — spec 2026-10-13 §4.5 (InMemory). hello kopya satırını
/// ekler ya da günceller: <c>PreviousReplicaId</c> bir kez yazılır, donanım parmak izinde ilk yazan kazanır, geçiş
/// bayrakları ilk <c>true</c>'da damgalanır ve silinmez. state lisansın kipini, ayarları, devredilmemiş oturumları
/// ve eski sürüm makineleri döner; kalp atışı kopya satırına yazılır, oturum satırına dokunmaz.
/// </summary>
public sealed class LicensesSalesControllerTests
    : IClassFixture<SalesSyncConfiguredApiFactory>, IClassFixture<ApiFactory>
{
    private const string WpfUserAgent = "OrderDeck-WPF/0.9.11";

    private readonly SalesSyncConfiguredApiFactory _configured;
    private readonly ApiFactory _defaults;

    public LicensesSalesControllerTests(SalesSyncConfiguredApiFactory configured, ApiFactory defaults)
    {
        _configured = configured;
        _defaults = defaults;
    }

    // ── hello ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Hello_kopyayi_kaydeder_tekrarlari_upsert_eder()
    {
        var (client, licenseId) = await SetupAsync(_configured);
        var replicaId = Guid.NewGuid();
        var firstPrevious = Guid.NewGuid();
        var firstFingerprint = NewFingerprint();
        var startedAt = DateTimeOffset.UtcNow;

        (await HelloAsync(client, licenseId, Hello(replicaId) with
        {
            PreviousReplicaId = firstPrevious,
            MachineName = "PC-A",
            HardwareFingerprint = firstFingerprint,
            FeatureLevel = 1,
            ReportedShipping = new(500m, 60m),
            BackfillCompleted = false,
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var created = await ReplicaAsync(_configured, licenseId, replicaId);
        created.Should().NotBeNull();
        created!.FirstSeenAt.Should().BeOnOrAfter(startedAt);
        created.LastSeenAt.Should().Be(created.FirstSeenAt);
        created.MachineName.Should().Be("PC-A");
        created.HardwareFingerprint.Should().Be(firstFingerprint);
        created.FeatureLevel.Should().Be(1);
        created.Protocol.Should().Be(2);
        created.ClientVersion.Should().Be("0.9.11");
        created.SeenMode.Should().Be(SalesSyncMode.Off);
        created.PreviousReplicaId.Should().Be(firstPrevious);
        created.ReportedThreshold.Should().Be(500m);
        created.ReportedFee.Should().Be(60m);
        created.BackfillCompletedAt.Should().BeNull("false bayrak damgalamaz");
        created.PaymentHistoryCompletedAt.Should().BeNull();

        // İkinci hello: makine adı, yetenek düzeyi ve kargo güncellenir; önceki kimlik ve parmak izi kalır.
        (await HelloAsync(client, licenseId, Hello(replicaId) with
        {
            PreviousReplicaId = Guid.NewGuid(),
            MachineName = "PC-A2",
            HardwareFingerprint = NewFingerprint(),
            FeatureLevel = 3,
            ReportedShipping = new(750m, null),
            BackfillCompleted = true,
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var second = await ReplicaAsync(_configured, licenseId, replicaId);
        second!.FirstSeenAt.Should().Be(created.FirstSeenAt);
        second.PreviousReplicaId.Should().Be(firstPrevious, "geri yükleme zinciri bir kez yazılır");
        second.HardwareFingerprint.Should().Be(firstFingerprint, "parmak izinde ilk yazan kazanır (klon uyarısı)");
        second.MachineName.Should().Be("PC-A2");
        second.FeatureLevel.Should().Be(3);
        second.ReportedThreshold.Should().Be(750m);
        second.ReportedFee.Should().BeNull("kopya ücreti boş bildirdi");
        second.BackfillCompletedAt.Should().NotBeNull();
        var backfillStamp = second.BackfillCompletedAt;

        // Üçüncü: geri doldurma bayrağı false gelse de damga silinmez; kargo verilmezse saklanan kalır.
        (await HelloAsync(client, licenseId, Hello(replicaId) with
        {
            FeatureLevel = 3,
            BackfillCompleted = false,
            PaymentHistoryCompleted = true,
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var third = await ReplicaAsync(_configured, licenseId, replicaId);
        third!.BackfillCompletedAt.Should().Be(backfillStamp);
        third.PaymentHistoryCompletedAt.Should().NotBeNull();
        third.ReportedThreshold.Should().Be(750m);
        third.MachineName.Should().Be("PC-A2", "verilmeyen makine adı saklananı silmez");
        var paymentStamp = third.PaymentHistoryCompletedAt;

        // Dördüncü: bayrak yeniden true — ilk damga yerinde.
        (await HelloAsync(client, licenseId, Hello(replicaId) with
        {
            FeatureLevel = 3,
            BackfillCompleted = true,
            PaymentHistoryCompleted = true,
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var fourth = await ReplicaAsync(_configured, licenseId, replicaId);
        fourth!.BackfillCompletedAt.Should().Be(backfillStamp);
        fourth.PaymentHistoryCompletedAt.Should().Be(paymentStamp);
    }

    /// <summary>Kopya satırı ilk v2 push'uyla açılmış olabilir (yetenek düzeyi 0, parmak izi boş); hello onu
    /// tamamlar, ilk görülme anına dokunmaz.</summary>
    [Fact]
    public async Task Hello_push_ile_acilmis_satiri_tamamlar()
    {
        var (client, licenseId) = await SetupAsync(_configured);
        var replicaId = Guid.NewGuid();
        (await SendAsync(client, HttpMethod.Post, $"/api/v1/licenses/{licenseId}/orders/sync",
            new { orders = Array.Empty<object>(), replicaId, protocol = 2, seenMode = 0 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var pushed = await ReplicaAsync(_configured, licenseId, replicaId);
        pushed!.FeatureLevel.Should().Be(0);
        pushed.HardwareFingerprint.Should().BeNull();

        var fingerprint = NewFingerprint();
        (await HelloAsync(client, licenseId, Hello(replicaId) with { HardwareFingerprint = fingerprint, FeatureLevel = 3 }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var helloed = await ReplicaAsync(_configured, licenseId, replicaId);
        helloed!.FirstSeenAt.Should().Be(pushed.FirstSeenAt);
        helloed.HardwareFingerprint.Should().Be(fingerprint);
        helloed.FeatureLevel.Should().Be(3);
    }

    [Fact]
    public async Task Hello_baskasinin_lisansina_404_ve_kopya_acmaz()
    {
        var (_, foreignLicenseId) = await SetupAsync(_configured);
        var (client, _) = await SetupAsync(_configured);
        var replicaId = Guid.NewGuid();

        (await HelloAsync(client, foreignLicenseId, Hello(replicaId)))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await ReplicaAsync(_configured, foreignLicenseId, replicaId)).Should().BeNull();
    }

    public static TheoryData<string> InvalidHellos => new()
    {
        "protokolsuz", "protokol-1", "bos-kopya", "kipsiz", "yetenek-yok", "yetenek-tasma",
        "onceki-kendisi", "onceki-bos", "uzun-makine-adi", "negatif-ucret",
    };

    [Theory]
    [MemberData(nameof(InvalidHellos))]
    public async Task Hello_gecersiz_govde_400_ve_kopya_acmaz(string variant)
    {
        var (client, licenseId) = await SetupAsync(_configured);
        var replicaId = Guid.NewGuid();
        var valid = Hello(replicaId);
        var body = variant switch
        {
            "protokolsuz" => valid with { Protocol = null },
            "protokol-1" => valid with { Protocol = 1 },
            "bos-kopya" => valid with { ReplicaId = Guid.Empty },
            "kipsiz" => valid with { SeenMode = null },
            "yetenek-yok" => valid with { FeatureLevel = null },
            "yetenek-tasma" => valid with { FeatureLevel = 256 },
            "onceki-kendisi" => valid with { PreviousReplicaId = replicaId },
            "onceki-bos" => valid with { PreviousReplicaId = Guid.Empty },
            "uzun-makine-adi" => valid with { MachineName = new string('M', 129) },
            "negatif-ucret" => valid with { ReportedShipping = new(500m, -1m) },
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

        (await HelloAsync(client, licenseId, body)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var scope = _configured.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.WpfReplicas.AnyAsync(r => r.LicenseId == licenseId)).Should().BeFalse();
    }

    // ── state ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task State_kipi_ve_ayarlari_doner()
    {
        var (client, licenseId) = await SetupAsync(_configured);

        var state = await StateAsync(client, licenseId);

        state.Mode.Should().Be(0);
        state.ModeChangedAt.Should().BeNull();
        state.MinClientVersion.Should().Be(SalesSyncConfiguredApiFactory.MinClientVersion);
        state.ScrubOrderTextOnPurge.Should().BeTrue();
        state.ForceEndSilenceMinutes.Should().Be(15, "ayar verilmedi: varsayılan Y7 eşiği");
        state.Shipping.Should().BeNull("lisans geneli kargo ayarı hiç yazılmadı (satır yok); dolu hâli ShippingSettingsTests'te");
        state.LiveSessions.Should().BeEmpty();
        state.LegacyMachines.Should().BeEmpty();
    }

    [Fact]
    public async Task State_ayarsiz_sunucuda_alt_surum_tanimsiz_bosaltma_acik()
    {
        var (client, licenseId) = await SetupAsync(_defaults);

        var state = await StateAsync(client, licenseId);

        state.MinClientVersion.Should().BeNull("boş ayar tanımsızdır: kapı kapalı");
        state.ScrubOrderTextOnPurge.Should().BeTrue("KVKK boşaltması varsayılan açık (sahip kararı 8, 2026-10-23)");
    }

    /// <summary>Prod'da ayar compose ortamından gelir: <c>.env</c>'de satır yoksa da açık kalmalı (karar 8). Varsayılan
    /// "true" ZORUNLU, boş dize DEĞİL: bool binder'ı boşu çeviremez.</summary>
    [Fact]
    public void Compose_bosaltma_varsayilani_acik()
    {
        var compose = File.ReadAllText(FindRepoFile("deploy/docker-compose.yml"));

        compose.Should().Contain(
            "SalesSync__ScrubOrderTextOnPurge: \"${SalesSync__ScrubOrderTextOnPurge:-true}\"",
            "deploy/docker-compose.yml license-server environment: bloğunda ayarın varsayılanı açık olmalı");
    }

    /// <summary>Prod <c>.env</c>'de eski örnekten kalmış <c>=false</c> satırı compose varsayılanını ezer: boşaltma görünmeden
    /// kapalı kalmasın, açılışta uyarı yazılır (karar 8). Açıkken yazılmaz.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Bosaltma_kapaliysa_acilista_uyari_yazilir(bool scrub, bool warned)
    {
        var logs = new CapturingLoggerProvider();
        using var factory = new ScrubConfiguredApiFactory(scrub);
        using var app = factory.WithWebHostBuilder(b => b.ConfigureLogging(l => l.AddProvider(logs)));

        _ = app.Services; // host'u kurar: açılış kodu koşar

        logs.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("SalesSync:ScrubOrderTextOnPurge kapalı"))
            .Should().Be(warned);
    }

    private sealed class ScrubConfiguredApiFactory(bool scrub) : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:ScrubOrderTextOnPurge"] = scrub ? "true" : "false",
        };
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(Entries);

        public void Dispose() { }

        private sealed class Logger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>Yalnız devredilmemiş oturumlar (<c>ReleasedAt</c> NULL) ve yalnız bu lisansınkiler; hâl
    /// <c>EndedAt</c>'ten, sahibin son görülmesi kopya satırından.</summary>
    [Fact]
    public async Task State_yalniz_devredilmemis_oturumlari_hali_ve_sahip_sinyaliyle_doner()
    {
        var (client, licenseId) = await SetupAsync(_configured);
        var (_, otherLicenseId) = await SetupAsync(_configured);
        var ownerReplica = Guid.NewGuid();
        var ownerSeenAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        var now = DateTimeOffset.UtcNow;

        using (var scope = _configured.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfReplicas.Add(new WpfReplica
            {
                LicenseId = licenseId, ReplicaId = ownerReplica, Protocol = 2,
                FirstSeenAt = ownerSeenAt.AddDays(-1), LastSeenAt = ownerSeenAt,
            });
            await db.SaveChangesAsync();
        }

        var live = await SeedSessionAsync(_configured, licenseId, s =>
        {
            s.StartedAt = now.AddHours(-1);
            s.OwnerReplicaId = ownerReplica;
            s.OwnerMachineName = "PC-A";
        });
        var handingOver = await SeedSessionAsync(_configured, licenseId, s =>
        {
            s.StartedAt = now.AddHours(-5);
            s.EndedAt = now.AddHours(-4);
            s.OwnerReplicaId = Guid.NewGuid();
            s.OwnerMachineName = "PC-B";
            s.UnsentLabelCount = 3;
        });
        await SeedSessionAsync(_configured, licenseId, s =>
        {
            s.StartedAt = now.AddDays(-2);
            s.EndedAt = now.AddDays(-2).AddHours(2);
            s.ReleasedAt = now.AddDays(-2).AddHours(3);
        });
        await SeedSessionAsync(_configured, otherLicenseId, s => s.StartedAt = now.AddMinutes(-30));

        var state = await StateAsync(client, licenseId);

        state.LiveSessions.Select(s => s.Id).Should().Equal(handingOver, live);
        var liveDto = state.LiveSessions.Single(s => s.Id == live);
        liveDto.State.Should().Be("live");
        liveDto.EndedAt.Should().BeNull();
        liveDto.OwnerMachineName.Should().Be("PC-A");
        liveDto.OwnerLastSeenAt.Should().Be(ownerSeenAt);
        liveDto.Title.Should().Be("Yayın");
        var handingOverDto = state.LiveSessions.Single(s => s.Id == handingOver);
        handingOverDto.State.Should().Be("handing-over");
        handingOverDto.UnsentLabelCount.Should().Be(3);
        handingOverDto.OwnerMachineName.Should().Be("PC-B");
        handingOverDto.OwnerLastSeenAt.Should().BeNull("sahibin kopya satırı yok");
    }

    /// <summary>state çağrısı kalp atışıdır: kopya satırı ilerler, oturum satırı değişmez (rowversion ve akış her
    /// 30 sn'de bir ilerlemesin). Yanıttaki sahip sinyali bu isteğin kalp atışını içerir.</summary>
    [Fact]
    public async Task State_kalp_atisi_kopyayi_ilerletir_oturuma_dokunmaz()
    {
        var (client, licenseId) = await SetupAsync(_configured);
        var replicaId = Guid.NewGuid();
        using (var scope = _configured.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfReplicas.Add(new WpfReplica
            {
                LicenseId = licenseId, ReplicaId = replicaId, Protocol = 2,
                FirstSeenAt = DateTimeOffset.UtcNow.AddDays(-1), LastSeenAt = DateTimeOffset.UtcNow.AddHours(-1),
            });
            await db.SaveChangesAsync();
        }
        var sessionUpdatedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var sessionId = await SeedSessionAsync(_configured, licenseId, s =>
        {
            s.OwnerReplicaId = replicaId;
            s.UpdatedAt = sessionUpdatedAt;
        });
        var before = DateTimeOffset.UtcNow;

        var state = await StateAsync(client, licenseId, $"?replicaId={replicaId}&seenMode=0");

        var replica = await ReplicaAsync(_configured, licenseId, replicaId);
        replica!.LastSeenAt.Should().BeOnOrAfter(before);
        replica.SeenMode.Should().Be(SalesSyncMode.Off);
        replica.ClientVersion.Should().Be("0.9.11");
        state.LiveSessions.Single().OwnerLastSeenAt.Should().Be(replica.LastSeenAt);
        using (var scope = _configured.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.StreamSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId))
                .UpdatedAt.Should().Be(sessionUpdatedAt);
        }
    }

    /// <summary>Kalp atışsız state (kopya kimliği yok) bir kopya satırı açmaz; yarım kalp atışı 400.</summary>
    [Theory]
    [InlineData("", HttpStatusCode.OK)]
    [InlineData("?replicaId=@ID", HttpStatusCode.BadRequest)]
    [InlineData("?seenMode=0", HttpStatusCode.BadRequest)]
    [InlineData("?replicaId=@ID&seenMode=2", HttpStatusCode.BadRequest)]
    public async Task State_kalp_atisi_parametreleri(string query, HttpStatusCode expected)
    {
        var (client, licenseId) = await SetupAsync(_configured);

        var resp = await SendAsync(client, HttpMethod.Get,
            $"/api/v1/licenses/{licenseId}/sales/state{query.Replace("@ID", Guid.NewGuid().ToString())}");

        resp.StatusCode.Should().Be(expected);
        using var scope = _configured.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.WpfReplicas.AnyAsync(r => r.LicenseId == licenseId)).Should().BeFalse();
    }

    [Fact]
    public async Task State_baskasinin_lisansina_404()
    {
        var (_, foreignLicenseId) = await SetupAsync(_configured);
        var (client, _) = await SetupAsync(_configured);

        (await SendAsync(client, HttpMethod.Get, $"/api/v1/licenses/{foreignLicenseId}/sales/state"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// <c>offBroadcastReady</c> (plan 2026-12-18 D15): masaüstü "Ürün ekle"yi sunucunun açılış kapısıyla
    /// (<see cref="OrderDeck.LicenseServer.Services.Sync.OffBroadcastGate"/>) açar — mod On, açılış damgası dolu ve
    /// <c>OffBroadcast:MinClientVersion</c> ayrıştırılabilir. Biri eksikse false; damga kalsa da mod Off kapıyı kapatır.
    /// </summary>
    [Fact]
    public async Task State_HazirBilgisi()
    {
        using var factory = new OffBroadcastConfiguredApiFactory();
        var (client, licenseId) = await SetupAsync(factory);
        var stamp = DateTimeOffset.UtcNow.AddDays(-1);

        (await StateAsync(client, licenseId)).OffBroadcastReady.Should().BeFalse("mod Off, damga boş");

        await SetOffBroadcastAsync(factory, licenseId, SalesSyncMode.On, enabledAt: null);
        (await StateAsync(client, licenseId)).OffBroadcastReady.Should().BeFalse("damga boş");

        await SetOffBroadcastAsync(factory, licenseId, SalesSyncMode.On, stamp);
        var ready = await StateAsync(client, licenseId);
        ready.Mode.Should().Be(1);
        ready.OffBroadcastReady.Should().BeTrue("mod On, damga dolu, alt sürüm ayrıştırılabilir");

        await SetOffBroadcastAsync(factory, licenseId, SalesSyncMode.Off, stamp);
        (await StateAsync(client, licenseId)).OffBroadcastReady.Should().BeFalse("mod Off: damga kalsa da kapı kapalı");

        // OffBroadcast:MinClientVersion tanımsız fabrika: damga ve mod tamam olsa da kapı kapalı.
        var (other, otherLicense) = await SetupAsync(_configured);
        await SetOffBroadcastAsync(_configured, otherLicense, SalesSyncMode.On, stamp);
        (await StateAsync(other, otherLicense)).OffBroadcastReady.Should().BeFalse("alt sürüm tanımsız");
    }

    /// <summary><see cref="ApiFactory"/> + satış senkronunun ve yayın dışı satışın alt sürümleri tanımlı.</summary>
    private sealed class OffBroadcastConfiguredApiFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            ["OffBroadcast:MinClientVersion"] = "0.9.20",
        };
    }

    private static async Task SetOffBroadcastAsync(
        ApiFactory factory, Guid licenseId, SalesSyncMode mode, DateTimeOffset? enabledAt)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = await db.Licenses.SingleAsync(l => l.Id == licenseId);
        license.SalesSyncMode = mode;
        license.OffBroadcastSalesEnabledAt = enabledAt;
        await db.SaveChangesAsync();
    }

    /// <summary>Alt sürüm tanımlıyken eski makine: son 14 günde görülmüş, devre dışı olmayan ve sürümü bilinmeyen ya
    /// da alt sınırın altındaki etkinleştirme.</summary>
    [Fact]
    public async Task State_eski_makineler_alt_surumle_ayrilir()
    {
        var (client, licenseId) = await SetupAsync(_configured);
        var now = DateTimeOffset.UtcNow;
        await SeedActivationAsync(_configured, licenseId, "PC-ESKI", "0.9.10", now.AddDays(-1));
        await SeedActivationAsync(_configured, licenseId, "PC-SURUMSUZ", null, now.AddDays(-2));
        await SeedActivationAsync(_configured, licenseId, "PC-WS", "0.9.11", now.AddDays(-1));
        await SeedActivationAsync(_configured, licenseId, "PC-YENI", "0.9.12", now.AddHours(-1));
        await SeedActivationAsync(_configured, licenseId, "PC-KAPALI", "0.9.9", now.AddDays(-1), deactivated: true);
        await SeedActivationAsync(_configured, licenseId, "PC-UZAK", "0.9.9", now.AddDays(-20));

        var state = await StateAsync(client, licenseId);

        state.LegacyMachines.Select(m => m.MachineName).Should().Equal("PC-ESKI", "PC-SURUMSUZ");
        state.LegacyMachines[0].AppVersion.Should().Be("0.9.10");
        state.LegacyMachines[1].AppVersion.Should().BeNull();
    }

    /// <summary>Alt sürüm tanımsızken (Ws yayımlanmadı) sürümle ayrılamaz: aynı parmak izinde v2 konuşmuş kopyası
    /// olmayan etkinleştirme eskidir.</summary>
    [Fact]
    public async Task State_eski_makineler_alt_surum_yokken_v2_kopyayla_ayrilir()
    {
        var (client, licenseId) = await SetupAsync(_defaults);
        var now = DateTimeOffset.UtcNow;
        await SeedActivationAsync(_defaults, licenseId, "PC-ESKI", "0.9.10", now.AddDays(-1));
        var wsFingerprint = await SeedActivationAsync(_defaults, licenseId, "PC-WS", "0.9.11", now.AddHours(-2));
        await SeedActivationAsync(_defaults, licenseId, "PC-KAPALI", "0.9.10", now.AddDays(-1), deactivated: true);
        using (var scope = _defaults.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfReplicas.Add(new WpfReplica
            {
                LicenseId = licenseId, ReplicaId = Guid.NewGuid(), Protocol = 2, HardwareFingerprint = wsFingerprint,
                FirstSeenAt = now.AddDays(-1), LastSeenAt = now.AddHours(-2),
            });
            await db.SaveChangesAsync();
        }

        var state = await StateAsync(client, licenseId);

        state.LegacyMachines.Select(m => m.MachineName).Should().Equal("PC-ESKI");
    }

    // ── bank ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Sales_state_WpfScopeVerified_yalniz_panel_lisansinda_true()
    {
        using var factory = new ApiFactory();
        var (client, tenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var (_, otherTenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var now = DateTimeOffset.UtcNow;
        var foreign = await AddLicenseAsync(factory, otherTenant, now.AddDays(-4));
        var bankless = await AddLicenseAsync(factory, tenant, now.AddDays(-3));
        var panel = await AddLicenseAsync(factory, tenant, now.AddDays(-2));
        var other = await AddLicenseAsync(factory, tenant, now.AddDays(-1));
        foreach (var license in new[] { foreign, panel, other })
            await SeedBankAsync(factory, license, connected: true);
        await SeedTransferAsync(factory, panel, PaymentMatchDecision.Awaiting, decidedAt: null);
        await SeedTransferAsync(factory, other, PaymentMatchDecision.Unmatched, decidedAt: null);

        foreach (var (license, verified, awaiting, unmatched) in new[] { (panel, true, 1, 0), (other, false, 0, 1) })
        {
            using var response = await SendAsync(client, HttpMethod.Get, $"/api/v1/licenses/{license}/sales/state");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var state = await response.Content.ReadFromJsonAsync<JsonElement>();
            var count = state.GetProperty("bank");
            count.TryGetProperty("wpfScopeVerified", out var scopeVerified).Should().BeTrue();
            scopeVerified.GetBoolean().Should().Be(verified);
            (count.GetProperty("awaiting").GetInt32(), count.GetProperty("unmatched").GetInt32()).Should().Be((awaiting, unmatched));
            state.GetProperty("supportsShipmentSubset").GetBoolean().Should().BeTrue();
        }

        using var banklessResponse = await SendAsync(client, HttpMethod.Get, $"/api/v1/licenses/{bankless}/sales/state");
        banklessResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var banklessState = await banklessResponse.Content.ReadFromJsonAsync<JsonElement>();
        banklessState.GetProperty("bank").ValueKind.Should().Be(JsonValueKind.Null);
        banklessState.GetProperty("bankCountFailed").GetBoolean().Should().BeFalse();
        banklessState.GetProperty("supportsShipmentSubset").GetBoolean().Should().BeTrue();
        banklessState.Deserialize<StateBody>(JsonSerializerOptions.Web)!.Mode.Should().Be(0);
    }

    /// <summary>
    /// Eklemeli <c>bank</c> alanı (banka havalesi spec'i 2026-10-10 §6, §8; S3a planı Görev 15, Karar 16): isteğin kendi lisansının
    /// sayacı (kiracının panel lisansı kuralı değil), sahip penceresiyle, okuma denetimi yazmadan; alan yanıtın sonundadır.
    /// Bağlantısız ve <c>Since</c>'siz lisansta null; bağlantılı ama <c>Since</c>'siz lisansta (bayrak hiç açılmamış:
    /// hiçbir lisansta sorular açık değil, prod'daki tek hâl) dolu ve <c>off</c>; bağlantısız ama <c>Since</c>'li, bayrağı açık
    /// lisansta <c>stopped</c>; <c>enabled</c> lisansta soru sayısı ve sahibin 30 günlük Onaylananlar'ı (<c>revertable</c>).
    /// Sayaç düşerse alan null, eski alanlar aynen döner (30 sn'lik kalp atışı banka yüzünden düşmez); uyarı logu yalnız lisans
    /// Id'sini ve istisna türünü taşır.
    /// </summary>
    [Fact]
    public async Task Sales_state_bank_alanini_tasir_bankasiz_lisansta_null_sayac_duserse_eski_alanlar_doner()
    {
        var (client, bankless) = await SetupAsync(_defaults);
        var raw = await SendAsync(client, HttpMethod.Get, $"/api/v1/licenses/{bankless}/sales/state");
        raw.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = System.Text.Json.JsonDocument.Parse(await raw.Content.ReadAsStringAsync()))
        {
            // Eklemeli alanlar sonda: önce bank, ardından yayın dışı hazır bilgisi (plan 2026-12-18 D15).
            doc.RootElement.EnumerateObject().Select(p => p.Name).TakeLast(2).Should()
                .Equal(["bank", "offBroadcastReady"], "alanlar sona eklenir");
            doc.RootElement.GetProperty("bank").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null,
                "bağlantısız ve Since'siz lisansta null");
        }

        var (connectedClient, connectedOnly) = await SetupAsync(_defaults);
        await SeedBankAsync(_defaults, connectedOnly, connected: true, questions: false);
        (await GateAsync(_defaults, connectedOnly)).Should().Be(BankQuestionState.Off, "ön koşul: bayrak hiç açılmamış");
        (await StateAsync(connectedClient, connectedOnly)).Bank.Should().Be(new BankCountDto(Enabled: false, Stopped: false,
            Revertable: false, Awaiting: 0, Unmatched: 0, LastBankDataAt: null, StuckCount: 0, ShippingPending: 0, FeedStale: false,
            WpfScopeVerified: true),
            "bağlantılı ama Since'siz lisans: alan dolu, off");

        var (stoppedClient, stopped) = await SetupAsync(_defaults);
        await SeedBankAsync(_defaults, stopped, connected: false);
        (await StateAsync(stoppedClient, stopped)).Bank.Should().Be(new BankCountDto(Enabled: false, Stopped: true,
            Revertable: false, Awaiting: 0, Unmatched: 0, LastBankDataAt: null, StuckCount: 0, ShippingPending: 0, FeedStale: false,
            WpfScopeVerified: true),
            "bağlantısız ama Since'li, bayrağı açık lisans");

        var (enabledClient, enabled) = await SetupAsync(_defaults);
        await SeedBankAsync(_defaults, enabled, connected: true);
        (await GateAsync(_defaults, enabled)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        await SeedTransferAsync(_defaults, enabled, PaymentMatchDecision.Awaiting, decidedAt: null);
        await SeedTransferAsync(_defaults, enabled, PaymentMatchDecision.ClosedByReceipt, DateTimeOffset.UtcNow.AddDays(-29));
        var bank = (await StateAsync(enabledClient, enabled)).Bank;
        bank.Should().NotBeNull();
        (bank!.Enabled, bank.Stopped, bank.Awaiting, bank.Revertable).Should().Be((true, false, 1, true),
            "sahip penceresi 30 gün: −29 günlük kapanış geri alınabilir");
        using (var scope = _defaults.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().BankDecisionEvents
                .CountAsync(e => e.LicenseId == enabled)).Should().Be(0, "sales/state okuma denetimi yazmaz");

        using var broken = new BrokenBankCounterApiFactory();
        var (brokenClient, brokenLicense) = await SetupAsync(broken);
        await SeedBankAsync(broken, brokenLicense, connected: true);

        using var fallbackRaw = await SendAsync(brokenClient, HttpMethod.Get, $"/api/v1/licenses/{brokenLicense}/sales/state");
        fallbackRaw.StatusCode.Should().Be(HttpStatusCode.OK);
        var fallbackWire = await fallbackRaw.Content.ReadFromJsonAsync<JsonElement>();
        var fallback = fallbackWire.Deserialize<StateBody>(JsonSerializerOptions.Web)!;

        fallback.Bank.Should().BeNull("sayaç düştü");
        fallbackWire.GetProperty("bankCountFailed").GetBoolean().Should().BeTrue();
        fallbackWire.GetProperty("supportsShipmentSubset").GetBoolean().Should().BeTrue();
        (fallback.Mode, fallback.ForceEndSilenceMinutes, fallback.ScrubOrderTextOnPurge).Should().Be((0, 15, true),
            "eski alanlar aynen döner");
        fallback.LiveSessions.Should().BeEmpty();
        fallback.LegacyMachines.Should().BeEmpty();
        var warning = broken.Logs.Entries
            .Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains(brokenLicense.ToString())).Subject;
        warning.Message.Should().Contain(nameof(InvalidOperationException))
            .And.NotContain(BrokenBankOptions.Message, "istisna metni loga yazılmaz (yalnız Id ve tür)");
    }

    /// <summary>Banka sayacını düşüren fabrika: <c>sales/state</c>'in okuyucusu banka ayarını okurken atar; günlükleri toplar.</summary>
    private sealed class BrokenBankCounterApiFactory : ApiFactory
    {
        public CapturingLoggerProvider Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureLogging(l => l.AddProvider(Logs));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<BankTransferReader>();
                services.AddScoped(sp => new BankTransferReader(
                    sp.GetRequiredService<LicenseDbContext>(), sp.GetRequiredService<PaymentMatcher>(),
                    sp.GetRequiredService<BankPaymentTraces>(), sp.GetRequiredService<PaymentExpectationReader>(),
                    new BrokenBankOptions(), sp.GetRequiredService<ILogger<BankTransferReader>>()));
            });
        }
    }

    private sealed class BrokenBankOptions : IOptions<BankOptions>
    {
        public const string Message = "banka ayari okunamadi (test)";

        public BankOptions Value => throw new InvalidOperationException(Message);
    }

    /// <summary><paramref name="questions"/> ise lisansın havale sorularını açar (bayrak, <c>Since</c> üç gün önce; değilse ikisine
    /// dokunmaz); <paramref name="connected"/> ise eşleştirmeye açık bir bağlantı ekler. Kimlik alanları üretilir.</summary>
    private static async Task SeedBankAsync(ApiFactory factory, Guid licenseId, bool connected, bool questions = true)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = await db.Licenses.SingleAsync(l => l.Id == licenseId);
        if (questions)
        {
            license.BankQuestionsEnabled = true;
            license.BankQuestionsSince = now.AddDays(-3);
        }
        if (connected)
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
        await db.SaveChangesAsync();
    }

    /// <summary>Gelen hareket ve karar katmanındaki satırı (kaydeder).</summary>
    private static async Task SeedTransferAsync(ApiFactory factory, Guid licenseId, PaymentMatchDecision decision,
        DateTimeOffset? decidedAt)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 100m, Currency = "TL", OccurredAt = at,
            Description = "EFT", TransactionCode = "FT", FetchedAt = at,
        };
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Decision = decision, DecisionRevision = 1, DecidedAt = decidedAt, CreatedAt = at, UpdatedAt = at,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<BankQuestionState> GateAsync(ApiFactory factory, Guid licenseId)
    {
        using var scope = factory.Services.CreateScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), licenseId, bank,
            CancellationToken.None)).State;
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record HelloBody(
        Guid? ReplicaId,
        Guid? PreviousReplicaId,
        string? MachineName,
        string? HardwareFingerprint,
        int? Protocol,
        int? FeatureLevel,
        int? SeenMode,
        ShippingBody? ReportedShipping,
        bool? BackfillCompleted,
        bool? PaymentHistoryCompleted);

    private sealed record ShippingBody(decimal? Threshold, decimal? Fee);

    private sealed record StateBody(
        int Mode,
        DateTimeOffset? ModeChangedAt,
        string? MinClientVersion,
        List<LiveSessionBody> LiveSessions,
        object? Shipping,
        bool ScrubOrderTextOnPurge,
        int ForceEndSilenceMinutes,
        List<LegacyMachineBody> LegacyMachines,
        BankCountDto? Bank,
        bool OffBroadcastReady);

    private sealed record LiveSessionBody(
        Guid Id, string? Title, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, string? OwnerMachineName,
        DateTimeOffset? OwnerLastSeenAt, string State, int? UnsentLabelCount);

    private sealed record LegacyMachineBody(string? MachineName, string? AppVersion, DateTimeOffset LastSeenAt);

    private static HelloBody Hello(Guid replicaId) => new(
        ReplicaId: replicaId,
        PreviousReplicaId: null,
        MachineName: null,
        HardwareFingerprint: null,
        Protocol: 2,
        FeatureLevel: 1,
        SeenMode: 0,
        ReportedShipping: null,
        BackfillCompleted: null,
        PaymentHistoryCompleted: null);

    private static string NewFingerprint() => $"fp-{Guid.NewGuid():N}";

    private static Task<HttpResponseMessage> HelloAsync(HttpClient client, Guid licenseId, HelloBody body) =>
        SendAsync(client, HttpMethod.Post, $"/api/v1/licenses/{licenseId}/sales/hello", body);

    private static async Task<StateBody> StateAsync(HttpClient client, Guid licenseId, string query = "")
    {
        var resp = await SendAsync(client, HttpMethod.Get, $"/api/v1/licenses/{licenseId}/sales/state{query}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<StateBody>())!;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType());
        request.Headers.UserAgent.ParseAdd(WpfUserAgent);
        return client.SendAsync(request);
    }

    private static async Task<WpfReplica?> ReplicaAsync(ApiFactory factory, Guid licenseId, Guid replicaId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.WpfReplicas.AsNoTracking()
            .SingleOrDefaultAsync(r => r.LicenseId == licenseId && r.ReplicaId == replicaId);
    }

    private static async Task<Guid> SeedSessionAsync(ApiFactory factory, Guid licenseId, Action<StreamSession> shape)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var session = new StreamSession
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            Title = "Yayın",
            StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Platforms = "youtube",
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        shape(session);
        db.StreamSessions.Add(session);
        await db.SaveChangesAsync();
        return session.Id;
    }

    /// <returns>Üretilen donanım parmak izi.</returns>
    private static async Task<string> SeedActivationAsync(
        ApiFactory factory, Guid licenseId, string machineName, string? appVersion, DateTimeOffset lastSeenAt,
        bool deactivated = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var fingerprint = NewFingerprint();
        db.Activations.Add(new Activation
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            HardwareFingerprint = fingerprint,
            MachineName = machineName,
            AppVersion = appVersion,
            ActivatedAt = lastSeenAt.AddDays(-30),
            LastSeenAt = lastSeenAt,
            DeactivatedAt = deactivated ? lastSeenAt : null,
        });
        await db.SaveChangesAsync();
        return fingerprint;
    }

    private static async Task<(HttpClient Client, Guid LicenseId)> SetupAsync(ApiFactory factory)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        return (client, await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow));
    }

    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId, DateTimeOffset issuedAt)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = "LDK-SATIS-" + Guid.NewGuid().ToString("N"),
            CustomerId = customerId,
            SkuCode = "STD",
            ActivationSlots = 5,
            IssuedAt = issuedAt,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>Testler bin klasöründen koşuyor; repo kökünü yukarı yürüyerek buluyoruz (ObifinDataControllerGateTests gibi).</summary>
    private static string FindRepoFile(string relativePath)
    {
        var parts = relativePath.Split('/');
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, Path.Combine(parts));
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException(
            $"{relativePath} bulunamadı ({AppContext.BaseDirectory} klasöründen yukarı arandı). " +
            "Dosya taşındıysa bu testi güncelle; testi silme.");
    }
}
