using FluentAssertions;
using OrderDeck.App.Services.IntakeForm;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace OrderDeck.Tests.Services.IntakeForm;

public sealed class IntakeFormSyncHostedServiceTests
{
    private sealed class FakeClock : IClock
    {
        public long UnixNow() => 1714521600L;
        public DateTimeOffset Now => DateTimeOffset.FromUnixTimeSeconds(1714521600L);
    }

    /// <summary>R9-D02: servis lisans anahtarı olmadan HTTP'ye hiç çıkmıyor;
    /// periyodik döngü testleri çağrı sayısını saydığı için anahtar şart.</summary>
    private sealed class StubLicenseProvider : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey => "LDK-HOSTED-TEST";
    }

    // Tests use a deterministic TaskCompletionSource ("twoCallsObserved")
    // instead of the previous Task.Delay(250). The fixed delay was tight
    // enough that a slow Windows GitHub runner under resource contention
    // could trigger only 1 of the ≥2 expected callbacks before cancellation
    // (CI-only flake reproed on 2026-05-08). Now: each test waits until the
    // handler has actually fired ≥2 times, with a 5s watchdog timeout that
    // catches a genuinely-broken hosted service (vs. just a slow runner).

    /// <summary>Form senkronunun isteği (<c>limit=50</c>); backfill'inki <c>limit=100</c>. Testler
    /// yalnız form senkronunu sayar — backfill de her turda istek atabildiği için toplam sayı
    /// SyncOnceAsync'in koştuğunu kanıtlamaz.</summary>
    private static bool IsFormSync(HttpRequestMessage req)
        => req.RequestUri!.Query.Contains("limit=50", StringComparison.Ordinal);

    [Fact]
    public async Task Hosted_service_calls_SyncOnceAsync_periodically()
    {
        int callCount = 0;
        var twoCallsObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (!IsFormSync(req)) return FakeHttpMessageHandler.Json(200, "[]");
            var c = Interlocked.Increment(ref callCount);
            if (c >= 2) twoCallsObserved.TrySetResult();
            return FakeHttpMessageHandler.Json(200, "[]");
        });

        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CustomerRepository(db);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://test.local") };
        var api = new LicenseApiClient(http, new OrderDeck.Licensing.Api.LicenseTokenStore());
        var sync = new IntakeFormSyncService(api, repo, new SyncCursorRepository(db),
            new StubLicenseProvider(), new FakeClock(),
            NullLogger<IntakeFormSyncService>.Instance);
        var hosted = new IntakeFormSyncHostedService(sync,
            NullLogger<IntakeFormSyncHostedService>.Instance,
            TimeSpan.FromMilliseconds(50));

        using var cts = new CancellationTokenSource();
        await hosted.StartAsync(cts.Token);
        // Wait for the handler to have fired ≥2 times instead of a fixed
        // delay. 5s watchdog covers slow CI runners under contention.
        await twoCallsObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        try { await hosted.StopAsync(CancellationToken.None); } catch { }

        callCount.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Hosted_service_continues_after_sync_throws()
    {
        int callCount = 0;
        var twoCallsObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (!IsFormSync(req)) return FakeHttpMessageHandler.Json(200, "[]");
            var c = Interlocked.Increment(ref callCount);
            if (c >= 2) twoCallsObserved.TrySetResult();
            // HttpRequestException'ı istemci LicenseApiNetworkException'a çevirir ve servis yutar —
            // SyncOnceAsync'in gerçekten FIRLATMASI için istemcinin sarmadığı bir hata.
            if (c == 1) throw new InvalidOperationException("form senkronu bir kez patlar");
            return FakeHttpMessageHandler.Json(200, "[]");
        });

        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CustomerRepository(db);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://test.local") };
        var api = new LicenseApiClient(http, new OrderDeck.Licensing.Api.LicenseTokenStore());
        var sync = new IntakeFormSyncService(api, repo, new SyncCursorRepository(db),
            new StubLicenseProvider(), new FakeClock(),
            NullLogger<IntakeFormSyncService>.Instance);
        var hosted = new IntakeFormSyncHostedService(sync,
            NullLogger<IntakeFormSyncHostedService>.Instance,
            TimeSpan.FromMilliseconds(50));

        using var cts = new CancellationTokenSource();
        await hosted.StartAsync(cts.Token);
        // İlk call throw, 2. call success — wait for both deterministically.
        await twoCallsObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        try { await hosted.StopAsync(CancellationToken.None); } catch { }

        callCount.Should().BeGreaterThanOrEqualTo(2);
    }

    // ── tek seferlik fatura yetişmesi (plan 2026-12-23 Görev 9; F3 incelemesi T9 S3/K2) ──

    private const string NameBackfillMarker = "intake-fullname-backfill";

    /// <summary>İsteğin türü: form senkronu (<c>limit=50</c>), ad backfill'i (düzenekte yarıda başlar, kaldığı yerden sürer:
    /// <c>sinceId</c> taşır) ya da fatura yetişmesi (baştan: <c>since</c> yok).</summary>
    private static string Kind(HttpRequestMessage req)
        => IsFormSync(req) ? "form"
            : req.RequestUri!.Query.Contains("sinceId=", StringComparison.Ordinal) ? "ad"
            : "fatura";

    /// <summary>Ad backfill'i yarıda (işaret satırında kaldığı yer), fatura yetişmesi başlamamış veritabanı.</summary>
    private static InMemorySqlite DbWithPendingBackfills()
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        new SyncCursorRepository(db).Upsert(NameBackfillMarker, new StubLicenseProvider().CurrentLicenseKey!, seq: 1,
            updatedAt: DateTimeOffset.Parse("2026-04-30T12:00:00Z"), lastId: Guid.NewGuid());
        return db;
    }

    private static IntakeFormSyncHostedService Hosted(InMemorySqlite db, FakeHttpMessageHandler handler, TimeSpan interval)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://test.local") };
        var api = new LicenseApiClient(http, new OrderDeck.Licensing.Api.LicenseTokenStore());
        var sync = new IntakeFormSyncService(api, new CustomerRepository(db), new SyncCursorRepository(db),
            new StubLicenseProvider(), new FakeClock(), NullLogger<IntakeFormSyncService>.Instance);
        return new IntakeFormSyncHostedService(sync, NullLogger<IntakeFormSyncHostedService>.Instance, interval);
    }

    [Fact]
    public async Task Fatura_yetismesi_baslangicta_ad_backfillinden_hemen_sonra_kosar()
    {
        // Aralık uzun: döngünün ilk turu (form senkronu) test boyunca gelmez, iki istek de başlangıcın.
        var twoBackfills = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backfills = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (!IsFormSync(req) && Interlocked.Increment(ref backfills) >= 2) twoBackfills.TrySetResult();
            return FakeHttpMessageHandler.Json(200, "[]");
        });
        using var db = DbWithPendingBackfills();
        var hosted = Hosted(db, handler, TimeSpan.FromMinutes(10));

        using var cts = new CancellationTokenSource();
        await hosted.StartAsync(cts.Token);
        await twoBackfills.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        try { await hosted.StopAsync(CancellationToken.None); } catch { }

        handler.Requests.Select(Kind).Should().Equal(new[] { "ad", "fatura" },
            "başlangıçta, döngüden önce: ad backfill'i, hemen ardından fatura yetişmesi");
    }

    [Fact]
    public async Task Fatura_yetismesi_her_turda_ad_backfillinden_sonra_kosar_hatasi_ad_backfillini_ve_form_senkronunu_durdurmaz()
    {
        // Fatura yetişmesi her çağrıda patlar (istemcinin sarmadığı hata: servisten fırlar). Başlangıçta ad backfill'i hız
        // sınırına takılır (yarıda kalır), fatura yetişmesi patlar. Döngünün ilk turunda form senkronu, ad backfill'i (biter) ve
        // fatura yetişmesi (yine patlar) sırayla koşar; ikinci turun form senkronu da gelir.
        var twoFormSyncs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var formSyncs = 0;
        var nameBackfills = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            switch (Kind(req))
            {
                case "form":
                    if (Interlocked.Increment(ref formSyncs) >= 2) twoFormSyncs.TrySetResult();
                    return FakeHttpMessageHandler.Json(200, "[]");
                case "ad":
                    return Interlocked.Increment(ref nameBackfills) == 1
                        ? FakeHttpMessageHandler.Empty(429)
                        : FakeHttpMessageHandler.Json(200, "[]");
                default:
                    throw new InvalidOperationException("fatura yetişmesi patlar");
            }
        });
        using var db = DbWithPendingBackfills();
        var hosted = Hosted(db, handler, TimeSpan.FromMilliseconds(50));

        using var cts = new CancellationTokenSource();
        await hosted.StartAsync(cts.Token);
        await twoFormSyncs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        try { await hosted.StopAsync(CancellationToken.None); } catch { }

        handler.Requests.Select(Kind).Take(6).Should().Equal(new[] { "ad", "fatura", "form", "ad", "fatura", "form" },
            "başlangıçta ve döngünün her turunda fatura yetişmesi ad backfill'inden hemen sonra; hatası sonrakileri durdurmaz");
        new SyncCursorRepository(db).Get(NameBackfillMarker, new StubLicenseProvider().CurrentLicenseKey!)!.Seq
            .Should().Be(2, "fatura yetişmesinin başlangıçtaki hatası ad backfill'ini durdurmadı: ilk turda bitti");
    }
}
