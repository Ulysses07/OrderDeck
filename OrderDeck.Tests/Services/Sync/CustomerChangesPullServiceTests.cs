using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Services.Sync;

/// <summary>
/// Müşteri değişiklik akışı (Bölüm C7, kural 8). Eski <c>since</c> ingest'inin KVKK sözleşmesi
/// korunur: silinen kişi yerelde boşaltılır (satır silinmez, mali kayıt ve kara liste kalır),
/// yerelde hiç olmayan kişi için "[Silindi]" kartı açılmaz.
/// </summary>
public sealed class CustomerChangesPullServiceTests
{
    private sealed class FakeLicenseProvider : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey { get; set; }
    }

    /// <summary>Her okumada geri çağrı — arka plan işinin turlarını sinyalle izlemek için.</summary>
    private sealed class CallbackLicenseProvider(Func<string?> get) : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey => get();
    }

    private sealed class FixedClock : IClock
    {
        public long UnixNow() => 1_791_000_000L;
    }

    /// <summary>Kurulan hata (ya da geri çağrı), fabrikanın SONRAKİ ilk <c>Open</c>'ında bir kez
    /// fırlatılır/koşar (yalnız senkron deposunun fabrikası sarılır).</summary>
    private sealed class FaultyFactory(IDbConnectionFactory inner) : IDbConnectionFactory
    {
        private Exception? _next;
        private Action? _onNext;

        public void FailNextOpen(Exception ex) => _next = ex;

        public void OnNextOpen(Action action) => _onNext = action;

        public System.Data.IDbConnection Open()
        {
            Interlocked.Exchange(ref _onNext, null)?.Invoke();
            var ex = Interlocked.Exchange(ref _next, null);
            if (ex is not null) throw ex;
            return inner.Open();
        }
    }

    /// <summary>Günlük satırları: düzey, biçimlenmiş metin, istisna (yığın izi var mı).</summary>
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    private static readonly Guid LicenseId = Guid.NewGuid();
    private static readonly string Lisans = $"lisans-{Guid.NewGuid():N}";
    private static readonly Guid LicenseId2 = Guid.NewGuid();
    private static readonly string Lisans2 = $"lisans-{Guid.NewGuid():N}";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset T1 = new(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);

    /// <param name="Faults">Senkron deposunun fabrikası.</param>
    /// <param name="CursorFaults">İmleç deposunun (<see cref="Cursors"/>, iki servisin ortak imleç deposu) fabrikası.</param>
    private sealed record Fixture(
        CustomerChangesPullService Svc, WpfCustomerProjectionSyncService Push,
        CustomerRepository Customers, SyncCursorRepository Cursors, SyncStatusTracker Tracker,
        InMemorySqlite Db, FakeHttpMessageHandler Http, List<WpfCustomerSyncRequest> Pushed,
        FaultyFactory Faults, FakeLicenseProvider License, RecordingLogger<CustomerChangesPullService> Log,
        FaultyFactory CursorFaults) : IDisposable
    {
        public long FeedCursor => Cursors.Get(CustomerChangesPullService.CursorName, Lisans)?.Seq ?? 0L;
        public int Posts => Http.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/wpf-customers/sync"));
        public int Pulls => Http.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/wpf-customers/changes"));

        public int Count(string sql, object? p = null)
        {
            using var c = Db.Open();
            return c.ExecuteScalar<int>(sql, p);
        }

        public void Dispose() => Db.Dispose();
    }

    /// <param name="changes">(lisans Id'si, afterSeq) → sayfa yanıtı.</param>
    /// <param name="sync">Gönderim yanıtı (varsayılan: yönlendirmesiz).</param>
    /// <param name="licenseProvider">Verilirse servisler bunu okur (<see cref="Fixture.License"/> kullanılmaz).</param>
    /// <param name="before055">Verilirse veritabanı önce göç 054'e kadar kurulur ve bu geri çağrı önceki sürümün dünyasını ekler;
    /// sonra kalan göçler koşar (055'li ilk açılış).</param>
    private static Fixture Build(Func<Guid, long, HttpResponseMessage> changes, Func<HttpResponseMessage>? sync = null,
        bool license = true, CustomerBusySet? busy = null, ICurrentLicenseProvider? licenseProvider = null,
        Action<InMemorySqlite>? before055 = null)
    {
        var db = new InMemorySqlite();
        if (before055 is not null)
        {
            new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(54)).Run();
            before055(db);
        }
        new MigrationRunner(db).Run();
        var customers = new CustomerRepository(db);
        var faults = new FaultyFactory(db);
        var syncRepo = new CustomerSyncRepository(faults, busy);
        var cursorFaults = new FaultyFactory(db);
        var cursors = new SyncCursorRepository(cursorFaults);
        var pushed = new List<WpfCustomerSyncRequest>();
        var http = new FakeHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/me/licenses")
                return FakeHttpMessageHandler.Json(200,
                    $"[{{\"id\":\"{LicenseId}\",\"licenseKey\":\"{Lisans}\"}},{{\"id\":\"{LicenseId2}\",\"licenseKey\":\"{Lisans2}\"}}]");
            if (path.EndsWith("/wpf-customers/changes"))
                return changes(LicenseOf(req), AfterSeq(req));
            if (path.EndsWith("/wpf-customers/sync"))
            {
                lock (pushed)
                    pushed.Add(JsonSerializer.Deserialize<WpfCustomerSyncRequest>(
                        req.Content!.ReadAsStringAsync().GetAwaiter().GetResult(), Web)!);
                return sync?.Invoke()
                    ?? FakeHttpMessageHandler.Json(200, """{"synced":1,"retroactiveMatches":0,"redirects":[]}""");
            }
            return FakeHttpMessageHandler.Empty(404);
        });
        var api = new LicenseApiClient(new HttpClient(http) { BaseAddress = new Uri("https://test.local") }, new LicenseTokenStore());
        var fake = new FakeLicenseProvider { CurrentLicenseKey = license ? Lisans : null };
        var lic = licenseProvider ?? fake;
        var clock = new FixedClock();
        var tracker = new SyncStatusTracker();
        var push = new WpfCustomerProjectionSyncService(api, syncRepo, cursors, lic, clock,
            NullLogger<WpfCustomerProjectionSyncService>.Instance, tracker);
        var log = new RecordingLogger<CustomerChangesPullService>();
        var svc = new CustomerChangesPullService(api, customers, syncRepo, cursors, push, lic, clock, tracker, log);
        return new Fixture(svc, push, customers, cursors, tracker, db, http, pushed, faults, fake, log, cursorFaults);
    }

    private static Fixture Build(Func<long, HttpResponseMessage> changes, Func<HttpResponseMessage>? sync = null,
        bool license = true, CustomerBusySet? busy = null, ICurrentLicenseProvider? licenseProvider = null)
        => Build((_, after) => changes(after), sync, license, busy, licenseProvider);

    private static Fixture Build(Func<long, string> changes, Func<string>? sync = null, bool license = true,
        CustomerBusySet? busy = null, ICurrentLicenseProvider? licenseProvider = null, Action<InMemorySqlite>? before055 = null)
        => Build((_, after) => FakeHttpMessageHandler.Json(200, changes(after)),
            sync is null ? null : () => FakeHttpMessageHandler.Json(200, sync()),
            license, busy, licenseProvider, before055);

    /// <summary><c>/api/v1/licenses/{id}/wpf-customers/changes</c></summary>
    private static Guid LicenseOf(HttpRequestMessage r) => Guid.Parse(r.RequestUri!.AbsolutePath.Split('/')[4]);

    private static long AfterSeq(HttpRequestMessage r)
        => long.Parse(Regex.Match(r.RequestUri!.Query, @"afterSeq=(-?\d+)").Groups[1].Value);

    private static string Page(long next, params WpfCustomerChangeItem[] items)
        => JsonSerializer.Serialize(new WpfCustomerChangesPage(items, next), Web);

    private static string ResetPage(long next, params WpfCustomerChangeItem[] items)
        => JsonSerializer.Serialize(new WpfCustomerChangesPage(items, next, CursorReset: true), Web);

    /// <summary>Boş asıl kayıt satırı; testler `with` ile doldurur.</summary>
    private static WpfCustomerChangeItem Item(Guid id, string username, long seq) => new(
        id, "tiktok", username, null, null,
        null, null, null, null, null, null,
        null, null, null, null, false, null,
        null, null, null, null, null, null,
        false, null, false, null,
        false, null, null, null, null, null,
        seq);

    private static WpfCustomerChangeItem Alias(Guid id, string username, Guid target, long seq)
        => Item(id, username, seq) with { MergedIntoId = target };

    private static string LocalRow(Fixture fx, string username, Guid? id = null)
    {
        var key = (id ?? Guid.NewGuid()).ToString("N");
        fx.Customers.Insert(new Customer(key, "tiktok", username, "takma", null, 100, 200,
            false, null, null, 3, 450m, null, null, null));
        return key;
    }

    /// <summary>Ham varlık denetimi: <c>GetById</c> yönlendirmeyi izler (U12, C8).</summary>
    private static bool Exists(Fixture fx, string id)
    {
        using var c = fx.Db.Open();
        return c.ExecuteScalar<int>("SELECT COUNT(*) FROM Customer WHERE Id = @id", new { id }) == 1;
    }

    private static long MaxSyncSeq(Fixture fx)
    {
        using var c = fx.Db.Open();
        return c.ExecuteScalar<long>("SELECT COALESCE(MAX(SyncSeq), 0) FROM Customer");
    }

    /// <summary>Senkron deposunun bundan sonraki <paramref name="nth"/>'inci bağlantı açılışı bir kez fırlatır (1: bir sonraki).</summary>
    private static void FailOpen(FaultyFactory faults, int nth, Exception ex)
        => faults.OnNextOpen(() =>
        {
            if (nth == 1) faults.FailNextOpen(ex);
            else FailOpen(faults, nth - 1, ex);
        });

    // ── temel ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Lisans_yoksa_istek_yapilmaz()
    {
        using var fx = Build(_ => Page(0), license: false);
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.NoLicense);
        fx.Http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Bos_sayfaya_kadar_sayfalar_imleci_yazar_ve_durum_izleyicisine_isler()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using var fx = Build(after => after switch
        {
            0 => Page(5, Item(a, "ornek_a", 5)),
            5 => Page(9, Item(b, "ornek_b", 9)),
            _ => Page(after),
        });

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        fx.Customers.GetById(a.ToString("N")).Should().NotBeNull();
        fx.Customers.GetById(b.ToString("N")).Should().NotBeNull();
        fx.FeedCursor.Should().Be(9);
        fx.Pulls.Should().Be(3, "dolu olmayan sayfa son sayılmaz — boş sayfaya kadar");
        fx.Tracker.IsInitialCatchUpDone.Should().BeTrue();
    }

    [Fact]
    public async Task Baska_bilgisayarin_musterisi_tum_birimleriyle_damgalariyla_iner()
    {
        var id = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(7, Item(id, "ornek", 7) with
            {
                FullName = "Örnek Müşteri", FullNameChangedAt = T1,
                City = "İzmir", District = "Bornova", AddressChangedAt = T1.AddMinutes(1),
                IsBlacklisted = true, BlacklistReason = "ödemedi", BlacklistedAt = T1, BlacklistChangedAt = T1,
            })
            : Page(after));

        await fx.Svc.PullOnceAsync(CancellationToken.None);

        var c = fx.Customers.GetById(id.ToString("N"))!;
        c.FullName.Should().Be("Örnek Müşteri");
        c.City.Should().Be("İzmir");
        c.IsBlacklisted.Should().BeTrue();
        c.BlacklistedAt.Should().Be(T1.ToUnixTimeSeconds());
        using var conn = fx.Db.Open();
        conn.ExecuteScalar<long?>("SELECT AddressChangedAt FROM Customer WHERE Id = @id", new { id = id.ToString("N") })
            .Should().Be(T1.AddMinutes(1).ToUnixTimeMilliseconds());
    }

    /// <summary>Satırın fatura bloğu kolonları (ham): sekiz parça ve damga.</summary>
    private sealed record InvoiceColumnsRow
    {
        public string? InvoiceTitle { get; init; }
        public string? InvoiceTaxNumber { get; init; }
        public string? InvoiceTaxOffice { get; init; }
        public long? InvoiceEInvoiceDeclared { get; init; }
        public long? InvoiceAddressSameAsShipping { get; init; }
        public string? InvoiceCity { get; init; }
        public string? InvoiceDistrict { get; init; }
        public string? InvoiceAddress { get; init; }
        public long? InvoiceChangedAt { get; init; }
    }

    /// <summary>
    /// Çekiş yönünün aynası (plan 2026-12-23 Görev 8): akış öğesini yerel duruma çeviren eşleme (<c>ToServerCustomer</c>)
    /// ve satırı yazan üç yolun ayrı kolon listeleri (ekleme <c>InsertFromServer</c>, güncelleme <c>WriteFields</c>, kimlik
    /// sahibi taşıması: ekleme + okuma + birleştirme + güncelleme) derleyiciden kaçar; birinde unutulan fatura alanı bloğu
    /// sessizce düşürür. Sunucu satırında dokuz parça dolu (ayrı fatura adresi, beyan işaretli): dokuz kolon birebir okunur.
    /// </summary>
    [Theory]
    [InlineData("yerelde yok")]
    [InlineData("yerelde var")]
    [InlineData("kimlik sahibi")]
    public async Task Akistaki_tam_fatura_blogu_her_yolda_dokuz_kolonuyla_iner(string path)
    {
        var id = Guid.NewGuid();
        var vkn = TestVkn.NewValid();
        var at = T1.AddMinutes(2);
        using var fx = Build(after => after == 0
            ? Page(7, Item(id, "ornek", 7) with
            {
                InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumber = vkn, InvoiceTaxOffice = "Kadıköy",
                InvoiceEInvoiceDeclared = true, InvoiceAddressSameAsShipping = false,
                InvoiceCity = "İzmir", InvoiceDistrict = "Bornova", InvoiceAddress = "Fatura Cd. 1", InvoiceChangedAt = at,
            })
            : Page(after));
        string? holder = null;
        switch (path)
        {
            case "yerelde var": LocalRow(fx, "ornek", id); break;
            case "kimlik sahibi": holder = LocalRow(fx, "Ornek"); break;   // aynı kimlik, başka Id: turun gönderimi götürür
        }

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        if (holder is not null) Exists(fx, holder).Should().BeFalse("ön koşul: kimlik sahibi asıl kayda taşındı");
        using var conn = fx.Db.Open();
        conn.QuerySingle<InvoiceColumnsRow>(
                @"SELECT InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared, InvoiceAddressSameAsShipping,
                         InvoiceCity, InvoiceDistrict, InvoiceAddress, InvoiceChangedAt
                  FROM Customer WHERE Id = @id", new { id = id.ToString("N") })
            .Should().Be(new InvoiceColumnsRow
            {
                InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumber = vkn, InvoiceTaxOffice = "Kadıköy",
                InvoiceEInvoiceDeclared = 1, InvoiceAddressSameAsShipping = 0,
                InvoiceCity = "İzmir", InvoiceDistrict = "Bornova", InvoiceAddress = "Fatura Cd. 1",
                InvoiceChangedAt = at.ToUnixTimeMilliseconds(),
            }, $"{path}: blok dokuz kolonuyla, sunucunun damgasıyla iner");
    }

    [Fact]
    public async Task Eklenen_satir_turun_sonunda_hemen_gonderilir()
    {
        // U2: sunucudan eklenen satırın tek yankısı 60 sn'lik gönderim turunu beklemez.
        var id = Guid.NewGuid();
        using var fx = Build(after => after == 0 ? Page(4, Item(id, "ornek", 4)) : Page(after));

        await fx.Svc.PullOnceAsync(CancellationToken.None);

        fx.Pushed.SelectMany(p => p.Customers).Should().Contain(i => i.Id == id);
        fx.Push.Watermark(Lisans).Should().Be(MaxSyncSeq(fx));
    }

    [Fact]
    public async Task Hata_imleci_son_uygulanan_ogede_birakir()
    {
        var a = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(5, Item(a, "ornek", 5))
            : throw new HttpRequestException("ağ yok"));      // ikinci sayfa düşer

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        fx.FeedCursor.Should().Be(5);
        fx.Tracker.IsInitialCatchUpDone.Should().BeFalse();
    }

    [Fact]
    public async Task Hiz_siniri_429_turu_basarisiz_sayar_ilerleme_sayfa_basina_kalir()
    {
        // C5 incelemesi: sunucu IP başına dakikada ~100 istek kabul eder; ilk büyük yetişme 429'a
        // takılabilir. Tur başarısız, imleç son tamamlanan sayfada — sonraki tur oradan sürer.
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var limited = true;
        using var fx = Build(after => after switch
        {
            0 => FakeHttpMessageHandler.Json(200, Page(5, Item(a, "ornek_a", 5))),
            5 when limited => FakeHttpMessageHandler.Empty(429),
            5 => FakeHttpMessageHandler.Json(200, Page(8, Item(b, "ornek_b", 8))),
            _ => FakeHttpMessageHandler.Json(200, Page(after)),
        });

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);
        fx.FeedCursor.Should().Be(5);
        fx.Tracker.IsInitialCatchUpDone.Should().BeFalse();

        limited = false;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        fx.Customers.GetById(b.ToString("N")).Should().NotBeNull();
        fx.FeedCursor.Should().Be(8);
        fx.Http.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/wpf-customers/changes")
                                    && AfterSeq(r) == 0).Should().Be(1, "tamamlanan sayfa yeniden istenmez");
    }

    // ── KVKK (eski ingest'in sözleşmesi + kural 8) ──────────────────────

    [Fact]
    public async Task Silinen_kisi_yerelde_bosaltilir_mali_kayit_ve_kara_liste_kalir()
    {
        var id = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(3, Item(id, "SILINEN", 3) with { PurgedAt = T1 })
            : Page(after));
        var local = id.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "silinen", "Örnek M.", "https://cdn.example/a.jpg",
            1000, 2000, true, "ödeme yapmadı", null, 3, 450m, 1500, "Adres", TestPhone.NewE164(),
            Email: "ornek@example.test", FullName: "Örnek Müşteri", City: "Ankara"));

        await fx.Svc.PullOnceAsync(CancellationToken.None);

        var c = fx.Customers.GetById(local)!;
        c.FullName.Should().BeNull();
        c.Phone.Should().BeNull();
        c.DisplayName.Should().Be("[Silindi]");
        c.TotalAmount.Should().Be(450m);
        c.IsBlacklisted.Should().BeTrue("silme talebi kara listeden çıkmanın yolu olmamalı");
        c.LastSeenAt.Should().Be(2000);
    }

    [Fact]
    public async Task Yerelde_hic_olmayan_silinen_kisi_icin_kart_acilmaz_ama_karar_kalir()
    {
        var id = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(3, Item(id, "hicgormedigimiz", 3) with { PurgedAt = T1 })
            : Page(after));

        await fx.Svc.PullOnceAsync(CancellationToken.None);

        fx.Customers.GetById(id.ToString("N")).Should().BeNull();
        // Sonradan açılan satır (sohbet) mezar taşına takılır.
        var later = LocalRow(fx, "hicgormedigimiz");
        fx.Customers.GetById(later)!.DisplayName.Should().Be("[Silindi]");
    }

    [Fact]
    public async Task Gecici_kaydin_silinmesi_kimlige_yayilmaz_miras_satiri_donusur()
    {
        var squatter = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(3, Item(squatter, "ornek", 3) with { PurgedAt = T1, CreatedByShopper = true })
            : Page(after));
        var real = LocalRow(fx, "Ornek");                        // gerçek müşteri, aynı kimlik, başka Id
        var phone = TestPhone.NewE164();
        fx.Customers.UpdatePhone(real, phone);
        // Eski ingest'in geçici Id'yle açtığı miras satırı (başka harf yazımıyla), damgasız beyan.
        using (var scope = SyncApplyScope.Begin(fx.Db))
        {
            scope.Execute(@"INSERT INTO Customer (Id, Platform, Username, IdentityKey, DisplayName, FirstSeenAt, LastSeenAt, Phone)
                            VALUES (@id, 'tiktok', 'ORNEK', 'ornek', 'Beyan Ad', 1, 1, @claim)",
                new { id = squatter.ToString("N"), claim = TestPhone.NewE164() });
            scope.Commit();
        }

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        fx.Customers.GetById(real)!.Phone.Should().Be(phone, "sahiplenenin silmesi gerçek müşteriyi silmez");
        Exists(fx, squatter.ToString("N")).Should().BeFalse("miras satırı yeni yerel Id'ye dönüştü (U9)");
        using var conn = fx.Db.Open();
        conn.ExecuteScalar<int>("SELECT COUNT(*) FROM CustomerPurgeTombstone").Should().Be(0);
        conn.ExecuteScalar<string?>("SELECT Phone FROM Customer WHERE Username = 'ORNEK'").Should().BeNull(
            "silinmiş geçici satırın beyanı bilinmez → beyan olabilen damgasız birimler düşer");
        conn.ExecuteScalar<int>("SELECT COUNT(*) FROM Customer WHERE PurgedAt IS NOT NULL").Should().Be(0);
        var converted = conn.ExecuteScalar<string>("SELECT Id FROM Customer WHERE Username = 'ORNEK'")!;
        fx.Pushed.Last().Customers.Should().Contain(i => i.Id == Guid.ParseExact(converted, "N"),
            "U2: dönüştürülen satırın yeni Id'si hemen gider — sunucu devralır (S8)");
    }

    [Fact]
    public async Task Kopya_satiri_once_yonlendirmedir_PurgedAt_tasisa_bile_mezar_tasi_sayilmaz()
    {
        // Sunucu kopyayı PurgedAt'siz gönderiyor (S12); bu, eski/bozuk bir yanıta karşı savunma.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(4, Alias(copy, "ornek", canonical, 4) with { PurgedAt = T1 })
            : Page(after));
        var local = LocalRow(fx, "ornek", copy);

        await fx.Svc.PullOnceAsync(CancellationToken.None);

        fx.Customers.GetById(local)!.DisplayName.Should().Be("takma");
        using var conn = fx.Db.Open();
        conn.ExecuteScalar<int>("SELECT COUNT(*) FROM CustomerPurgeTombstone").Should().Be(0);
    }

    // ── KVKK metin boşaltması (spec 2026-10-13 §9, ayara bağlı; W2-02) ──

    /// <summary>Kişinin bir etiketi: <paramref name="remote"/> ise başka bilgisayarın devredilmiş, akıştan inmiş
    /// yayınında (<c>Authority = 'server'</c>), değilse bu bilgisayarın canlı yayınında. Onaylı (SyncedAt dolu).</summary>
    private static string SoldLabel(Fixture fx, string customerId, string username, bool remote)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var labelId = Guid.NewGuid().ToString("N");
        using var scope = SyncApplyScope.Begin(fx.Db);
        scope.Execute(
            @"INSERT INTO StreamSession (Id, Title, StartedAt, EndedAt, Platforms, SyncedAt, Origin, Authority, ReleasedAt)
              VALUES (@sessionId, 'yayın', 100, @endedAt, '[""tiktok""]', 300, @origin, @authority, @endedAt)",
            new
            {
                sessionId, endedAt = remote ? 200L : (long?)null,
                origin = remote ? "remote" : "local", authority = remote ? "server" : "local",
            });
        scope.Execute(
            @"INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, DisplayName, MessageText, Code, Price,
                                 AddedAt, Revision, SyncedAt, StockSyncedAt, ServerVersion)
              VALUES (@labelId, @sessionId, @customerId, 'tiktok', @username, 'Takma Ad', 'MAVI XL aldım', 'A1', 150,
                      150, 2, 300, 300, 4)",
            new { labelId, sessionId, customerId, username });
        scope.Commit();
        return labelId;
    }

    private sealed record LabelTextRow(
        string? DisplayName, string MessageText, string? Code, string CustomerId, long Revision, long? SyncedAt);

    private static LabelTextRow LabelText(Fixture fx, string labelId)
    {
        using var c = fx.Db.Open();
        var r = c.QuerySingle<(string?, string, string?, string, long, long?)>(
            "SELECT DisplayName, MessageText, Code, CustomerId, Revision, SyncedAt FROM Label WHERE Id = @labelId",
            new { labelId });
        return new LabelTextRow(r.Item1, r.Item2, r.Item3, r.Item4, r.Item5, r.Item6);
    }

    private static void SetScrubOrderText(Fixture fx, bool on)
    {
        using var c = fx.Db.Open();
        c.Execute("UPDATE SalesSyncState SET ScrubOrderText = @v WHERE Id = 1", new { v = on ? 1 : 0 });
    }

    [Fact]
    public async Task Ayar_acikken_akistan_inen_silme_kisinin_kendi_ve_uzak_etiket_metnini_bosaltir_gunluk_yalniz_sayi()
    {
        var id = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(3, Item(id, "SILINEN", 3) with { PurgedAt = T1 })
            : Page(after));
        var victim = LocalRow(fx, "silinen", id);
        var bystander = LocalRow(fx, "baska");
        var own = SoldLabel(fx, victim, "silinen", remote: false);
        var remote = SoldLabel(fx, victim, "silinen", remote: true);
        var untouched = SoldLabel(fx, bystander, "baska", remote: true);
        SetScrubOrderText(fx, true);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        foreach (var label in new[] { own, remote })
            LabelText(fx, label).Should().Be(new LabelTextRow(null, "", "A1", victim, 2, 300),
                "takma ad ve yorum boşalır; kod, CustomerId, Revision ve SyncedAt kalır (gönderilmez)");
        LabelText(fx, untouched).Should().Be(new LabelTextRow("Takma Ad", "MAVI XL aldım", "A1", bystander, 2, 300));
        fx.Log.Entries.Should().ContainSingle(e => e.Message.Contains("KVKK metin boşaltma: 2"));
        fx.Log.Entries.Should().NotContain(e => e.Message.Contains("silinen", StringComparison.OrdinalIgnoreCase)
                                                || e.Message.Contains("MAVI") || e.Message.Contains("Takma"),
            "günlük yalnız sayı taşır");
    }

    [Fact]
    public async Task Ayar_acikken_takilan_sayfanin_ilerisindeki_silme_de_etiket_metnini_bosaltir()
    {
        var canonical = Guid.NewGuid();
        var purged = Guid.NewGuid();
        var busy = new CustomerBusySet();
        using var fx = Build(after => after == 0
            ? Page(9, Item(canonical, "ornek", 5), Item(purged, "silinecek", 9) with { PurgedAt = T1 })
            : Page(after), busy: busy);
        var holder = LocalRow(fx, "Ornek");
        var victim = LocalRow(fx, "silinecek");
        var label = SoldLabel(fx, victim, "silinecek", remote: true);
        SetScrubOrderText(fx, true);
        using var lease = await busy.EnterAsync(holder);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);

        LabelText(fx, label).Should().Be(new LabelTextRow(null, "", "A1", victim, 2, 300),
            "takılan öğeyi beklemeden uygulanan silme de etiket metnini boşaltır");
        fx.FeedCursor.Should().Be(0);
    }

    [Fact]
    public async Task Ayar_kapaliyken_akistan_inen_silme_etiketlere_dokunmaz()
    {
        var id = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(3, Item(id, "silinen", 3) with { PurgedAt = T1 })
            : Page(after));
        var victim = LocalRow(fx, "silinen", id);
        var own = SoldLabel(fx, victim, "silinen", remote: false);
        var remote = SoldLabel(fx, victim, "silinen", remote: true);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        fx.Customers.GetById(victim)!.DisplayName.Should().Be("[Silindi]");
        foreach (var label in new[] { own, remote })
            LabelText(fx, label).Should().Be(new LabelTextRow("Takma Ad", "MAVI XL aldım", "A1", victim, 2, 300),
                "ayar kapalı (üretim, §11): bugünkü politika — etiket metnine dokunulmaz");
        fx.Log.Entries.Should().NotContain(e => e.Message.Contains("KVKK metin boşaltma"));
    }

    // ── yönlendirme, kimlik sahipleri, durma (U4, U5) ───────────────────

    [Fact]
    public async Task Gonderilmemis_kimlik_sahibi_once_gonderilir_sonra_asil_kayda_tasinir_ayni_turda()
    {
        var canonical = Guid.NewGuid();
        var holder = Guid.NewGuid();
        var pushes = 0;
        using var fx = Build(
            after => after == 0
                ? Page(7, Item(canonical, "ornek", 7) with { FullName = "Örnek Müşteri", FullNameChangedAt = T1 })
                : Page(after),
            // Turun başındaki gönderim düşer → sahip gönderilmemiş kalır → akış durur (U5), gönderim
            // yeniden koşar, akış aynı turda sürer.
            sync: () => Interlocked.Increment(ref pushes) == 1
                ? throw new HttpRequestException("ağ yok")
                : $$"""{"synced":1,"retroactiveMatches":0,"redirects":[{"id":"{{holder}}","canonicalId":"{{canonical}}"}]}""");
        var local = LocalRow(fx, "Ornek", holder);
        using (var conn = fx.Db.Open())
        {
            conn.Execute("INSERT INTO StreamSession (Id, StartedAt) VALUES ('s1', 1)");
            // Basılmış: W1-03'ten beri taşıma asıl kaydın toplamını taşınan etiketlerden türetir.
            conn.Execute(@"INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Price, AddedAt, PrintedAt)
                           VALUES ('l1', 's1', @local, 'tiktok', 'Ornek', 'A1', 450, 1, 2)", new { local });
        }

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        pushes.Should().BeGreaterThanOrEqualTo(2, "durma: sahip önce gönderildi");
        Exists(fx, local).Should().BeFalse();
        var c = fx.Customers.GetById(canonical.ToString("N"))!;
        c.FullName.Should().Be("Örnek Müşteri");
        (c.TotalLabelsPrinted, c.TotalAmount).Should().Be((1, 450m), "taşınan etiketten türetilir (sayaç 3/450 değil)");
        using var q = fx.Db.Open();
        q.ExecuteScalar<string>("SELECT CustomerId FROM Label WHERE Id = 'l1'").Should().Be(canonical.ToString("N"));
        fx.FeedCursor.Should().Be(7);
        fx.Tracker.IsInitialCatchUpDone.Should().BeTrue();
    }

    [Fact]
    public async Task Durma_sonrasi_gonderim_sahibi_goturemezse_tur_biter_akis_yeniden_istenmez()
    {
        // C6: gönderim HTTP hatasında fırlatmaz, imleci ilerletmeden döner. Durmadan sonraki
        // gönderim filigranı ilerletmediyse ikinci deneme aynı öğede yine durur — istek harcamadan
        // tur biter, imleç o öğede kalır.
        var canonical = Guid.NewGuid();
        using var fx = Build(
            after => FakeHttpMessageHandler.Json(200, after == 0 ? Page(7, Item(canonical, "ornek", 7)) : Page(after)),
            sync: () => FakeHttpMessageHandler.Empty(503));
        var holder = LocalRow(fx, "Ornek");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Stalled);

        fx.Pulls.Should().Be(1, "gönderim sahibi götüremedi — akış aynı turda yeniden istenmez");
        fx.Posts.Should().Be(2, "turun başı + durma sonrası");
        fx.FeedCursor.Should().Be(0);
        Exists(fx, holder).Should().BeTrue("gönderilmemiş sahip taşınmaz (U5)");
        Exists(fx, canonical.ToString("N")).Should().BeFalse();
        fx.Tracker.IsInitialCatchUpDone.Should().BeFalse("durma yetişme sayılmaz");
    }

    [Fact]
    public async Task Kopya_satiri_hedefinden_once_gelirse_hedef_gelince_tasinir()
    {
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(8, Alias(copy, "ornek", canonical, 4), Item(canonical, "Ornek", 8) with { Notes = "sunucu notu" })
            : Page(after));
        var local = LocalRow(fx, "ornek", copy);
        await fx.Push.SyncOnceAsync(CancellationToken.None);   // kopya daha önce gönderilmiş (S7)

        await fx.Svc.PullOnceAsync(CancellationToken.None);

        Exists(fx, local).Should().BeFalse();
        fx.Customers.GetById(canonical.ToString("N"))!.Notes.Should().Be("sunucu notu");
    }

    [Fact]
    public async Task Farkli_anahtarli_kopyanin_hedefi_sonra_silinmis_inerse_kopya_bosalir_ve_silinmis_asil_kayda_tasinir()
    {
        // Yazım düzeltmesi (spec 2026-12-22 §9 son paragraf, göç 055): kopyanın anahtarı asılınkinden farklı, yönlendirmesi asıl
        // kayıttan önce gelir; asıl kaydın son hâli KVKK silmesi ve bu bilgisayara hiç inmedi. Silme kararı bekleyen kopyaya da
        // ulaşır: asıl kayıt silinmiş satır olarak açılır, kopyanın etiketi ona taşınır, kişisel verisi kalmaz.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(6, Alias(copy, "ornekhesap", canonical, 4), Item(canonical, "ornek_hesap", 6) with { PurgedAt = T1 })
            : Page(after));
        var local = copy.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));
        using (var conn = fx.Db.Open())
        {
            conn.Execute("INSERT INTO StreamSession (Id, StartedAt) VALUES ('s1', 1)");
            conn.Execute(@"INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Price, AddedAt)
                           VALUES (@id, 's1', @local, 'tiktok', 'ornekhesap', 'A1', 10, 1)",
                new { id = Guid.NewGuid().ToString("N"), local });
        }

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        var real = canonical.ToString("N");
        Exists(fx, local).Should().BeFalse("kopya silinmiş asıl kayda taşındı");
        var c = fx.Customers.GetById(local)!;
        c.Id.Should().Be(real, "kopyanın Id'si asıl kayda çözülür (U12)");
        c.Phone.Should().BeNull();
        c.FullName.Should().BeNull();
        c.DisplayName.Should().Be("[Silindi]");
        fx.Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @real", new { real }).Should().Be(1);
        fx.Count("SELECT COUNT(*) FROM CustomerPendingRedirect").Should().Be(0);
    }

    [Fact]
    public async Task Gec_baglanan_kopyanin_KVKK_bosaltmasi_turun_gunlugunde_ayri_satirda_sayilir_yalniz_sayi()
    {
        // Bütün dal düzeltmesi madde 72 (W7D inceleme K5): asıl kaydın silme öğesi kopyanın ona bağlanmasından ÖNCE iner; asıl
        // kayıt yerelde açılmaz, Id'si hatırlanır (madde 31). Sonraki turda kopyanın yönlendirmesi gelir ve kopya bağlandığı
        // işlemde silme kuralıyla boşalır. Bu boşaltma o turun günlüğünde kendi satırında sayılır (silme kararı sayısına
        // eklenmez: o sayı öğe sırasına bağlı olurdu, W7I inceleme K3) ve etiket metni sayımına girer.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var redirectArrived = false;
        using var fx = Build(after => after switch
        {
            0 => Page(6, Item(canonical, "ornek_hesap", 6) with { PurgedAt = T1 }),
            6 when redirectArrived => Page(8, Alias(copy, "ornekhesap", canonical, 8)),
            _ => Page(after),
        });
        var local = copy.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));
        var label = SoldLabel(fx, local, "ornekhesap", remote: true);
        SetScrubOrderText(fx, true);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        fx.Customers.GetById(local)!.Phone.Should().NotBeNull("ön koşul: silme kararı inişinde kopya asıl kayda bağlı değil");
        var before = fx.Log.Entries.Count;

        redirectArrived = true;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        var c = fx.Customers.GetById(local)!;
        (c.Phone, c.FullName).Should().Be(((string?)null, (string?)null), "kopya bağlandığı işlemde silme kuralıyla boşalır");
        LabelText(fx, label).MessageText.Should().Be("", "ayar açıkken kopyanın etiket metni de");
        var round = fx.Log.Entries.Skip(before).ToList();
        round.Should().ContainSingle(e => e.Message.Contains("KVKK silme: 1 geç bağlanan kopya"),
            "geç bağlanan kopyanın boşaltılması turun günlüğünde görünür");
        round.Should().NotContain(e => e.Message.Contains("silme kararı uygulandı"),
            "bu turda yeni silme kararı inmedi: geç bağlanan kopya karar sayısına eklenmez");
        round.Should().ContainSingle(e => e.Message.Contains("KVKK metin boşaltma: 1"));
        round.Should().NotContain(e => e.Message.Contains(local) || e.Message.Contains(canonical.ToString("N")),
            "günlük yalnız sayı taşır");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Silme_karari_sayimi_ayni_sayfada_silme_ogesi_ile_yonlendirmenin_sirasina_bagli_degil(bool purgeFirst)
    {
        // W7I inceleme K3: sunucunun silme işi silinmişliği ve zincirin yönlendirmesini tek kayıtta yazar, rowversion sırası sabit
        // değil. Asıl kaydın silme öğesi ile kopyanın yönlendirmesi aynı sayfada iki sırayla gelir; son hâl aynı (kopyanın kişisel
        // verisi boşaldı). "Silme kararı" satırı iki sırada da 1 der. Silme öğesi önce gelirse kopya bağlandığı işlemde boşalır
        // (geç bağlanan kopya): bu kendi satırında sayılır, karar sayısına eklenmez.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var purge = Item(canonical, "ornek_hesap", purgeFirst ? 4 : 6) with { PurgedAt = T1 };
        var alias = Alias(copy, "ornekhesap", canonical, purgeFirst ? 6 : 4);
        var items = purgeFirst ? new[] { purge, alias } : new[] { alias, purge };
        using var fx = Build(after => after == 0 ? Page(6, items) : Page(after));
        var local = copy.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        var c = fx.Customers.GetById(local)!;
        (c.Phone, c.FullName).Should().Be(((string?)null, (string?)null), "son hâl aynı: kopyanın kişisel verisi boşaldı");
        fx.Log.Entries.Should().ContainSingle(e => e.Message.Contains("silme kararı uygulandı"))
            .Which.Message.Should().Contain("KVKK silme: 1 silme kararı uygulandı", "karar sayısı öğe sırasına bağlı değil");
        fx.Log.Entries.Count(e => e.Message.Contains("geç bağlanan kopya")).Should().Be(purgeFirst ? 1 : 0,
            "kopya yalnız silme öğesi önce geldiyse bağlandığı işlemde boşalır");
    }

    [Fact]
    public async Task Yerelde_silinmis_asil_kayda_zincirle_tasinan_kopyanin_etiket_metni_turun_sayimina_girer()
    {
        // W7I inceleme S2: T, yerelde olmayan R'yi bekler; S yerelde. S'nin silme öğesi R → S zincir yönlendirmesinden ÖNCE iner:
        // karar T'yi bulmaz (T'nin bekleyen satırı R'yi gösterir). R → S inince T silinmiş S'ye taşınır ve etiket metni silme
        // kuralıyla boşalır (T19W inceleme K1); bu boşaltma turun KVKK metin boşaltma sayımına girer.
        var copy = Guid.NewGuid();
        var middle = Guid.NewGuid();
        var final = Guid.NewGuid();
        var stage = 0;
        using var fx = Build(after => (stage, after) switch
        {
            (0, 0) => Page(4, Alias(copy, "ornekhesap", middle, 2), Item(final, "ornek.hesap", 4)),
            (1, 4) => Page(6, Item(final, "ornek.hesap", 6) with { PurgedAt = T1 }),
            (2, 6) => Page(8, Alias(middle, "ornek_hesap", final, 8)),
            _ => Page(after),
        });
        var local = copy.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));
        var label = SoldLabel(fx, local, "ornekhesap", remote: true);
        SetScrubOrderText(fx, true);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        stage = 1;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        LabelText(fx, label).MessageText.Should().Be("MAVI XL aldım", "ön koşul: S'nin silme kararı T'yi bulmadı");
        var before = fx.Log.Entries.Count;
        stage = 2;

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, local).Should().BeFalse("T silinmiş S'ye taşındı");
        LabelText(fx, label).Should().Be(new LabelTextRow(null, "", "A1", final.ToString("N"), 2, 300),
            "taşınan etiketin metni silme kuralıyla boşaldı");
        fx.Log.Entries.Skip(before).Should().ContainSingle(e => e.Message.Contains("KVKK metin boşaltma: 1"),
            "taşımadaki boşaltma da turun sayımına girer");
    }

    [Fact]
    public async Task Bekleyen_kopya_odeme_akisindayken_asil_kaydin_silmesi_ogede_kalir_kira_bitince_kopyayi_tasir()
    {
        // T19W inceleme K3: silme anında bekleyen kopya ödeme akışında (U13). Karar kopyayı boşaltır; taşıma olmadığı için öğe
        // meşgul döner, imleç öğede kalır — silinmiş kopya gönderilmez (C6), taşımayı sonradan başka bir yol yapmazdı. Kira
        // bitince aynı öğe kopyayı silinmiş asıl kayda taşır.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var busy = new CustomerBusySet();
        var purge = Item(canonical, "ornek_hesap", 6) with { PurgedAt = T1 };
        using var fx = Build(after => after switch
        {
            0 => Page(6, Alias(copy, "ornekhesap", canonical, 4), purge),
            4 => Page(6, purge),
            _ => Page(after),
        }, busy: busy);
        var local = copy.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));
        var lease = await busy.EnterAsync(local);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);

        fx.FeedCursor.Should().Be(4, "silme öğesinde kalır");
        Exists(fx, local).Should().BeTrue();
        fx.Customers.GetById(local)!.Phone.Should().BeNull("karar kopyaya ulaştı");
        Exists(fx, canonical.ToString("N")).Should().BeFalse("taşıma olmadı: açılan satır geri alındı");

        lease.Dispose();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, local).Should().BeFalse("kopya silinmiş asıl kayda taşındı");
        fx.Customers.GetById(local)!.Id.Should().Be(canonical.ToString("N"));
        fx.Count("SELECT COUNT(*) FROM CustomerPendingRedirect").Should().Be(0);
        fx.FeedCursor.Should().Be(6);
    }

    [Fact]
    public async Task Takilan_akisin_ilerisindeki_silme_bekleyen_kopyayi_bosaltir_tasimaz_imlec_varinca_tasir()
    {
        // T19W inceleme K4: bekleyen kopyanın (göç 055) asıl kaydının silmesi takılan öğenin ilerisinde (I-1). Erken uygulanan
        // karar kopyayı boşaltır ama taşımaz (öğenin kendi sırası değil); imleç öğeye varınca kopya silinmiş asıl kayda taşınır.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var other = Guid.NewGuid();
        var busy = new CustomerBusySet();
        using var fx = Build(after => after switch
        {
            0 => Page(4, Alias(copy, "ornekhesap", canonical, 4)),
            4 => Page(9, Item(other, "ornek", 5), Item(canonical, "ornek_hesap", 9) with { PurgedAt = T1 }),
            _ => Page(after),
        }, busy: busy);
        var local = copy.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));
        var holder = LocalRow(fx, "Ornek");
        var lease = await busy.EnterAsync(holder);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);

        var early = fx.Customers.GetById(local)!;
        early.Id.Should().Be(local, "erken silme kopyayı taşımaz");
        (early.Phone, early.FullName).Should().Be(((string?)null, (string?)null), "erken silme bekleyen kopyayı boşaltır");
        Exists(fx, canonical.ToString("N")).Should().BeFalse();
        fx.Count("SELECT COUNT(*) FROM CustomerPendingRedirect").Should().Be(1);
        fx.FeedCursor.Should().Be(4);

        lease.Dispose();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, local).Should().BeFalse("imleç öğeye varınca kopya silinmiş asıl kayda taşınır");
        fx.Customers.GetById(local)!.Id.Should().Be(canonical.ToString("N"));
        fx.Count("SELECT COUNT(*) FROM CustomerPendingRedirect").Should().Be(0);
        fx.FeedCursor.Should().Be(9);
    }

    [Theory]
    [InlineData("durma")]
    [InlineData("mesgul")]
    public async Task Takilan_ogenin_ilerisinde_erken_uygulanan_silme_karari_tam_bir_kez_sayilir(string block)
    {
        // W8D madde 33 (w8 inceleme R4-3): T, R'yi bekler (R yerelde yok). Sayfada takılan bir öğe — gönderilmemiş kimlik sahibi
        // (durma, U5: ikinci geçiş aynı turda) ya da ödeme akışındaki kimlik sahibi (meşgul, U13: sonraki tur) — ilerisinde R'nin
        // silme öğesi. Erken uygulanan karar T'yi boşaltır; imleç öğeye varınca silme sırasıyla yeniden uygulanır: karar yeni bir şey
        // yapmaz, silinmiş R açılır ve T ona taşınır. Karar günlükte tam bir kez sayılır; taşınan kopya kendi satırında.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var other = Guid.NewGuid();
        var busy = new CustomerBusySet();
        var posts = 0;
        using var fx = Build(after => FakeHttpMessageHandler.Json(200, after switch
            {
                0 => Page(4, Alias(copy, "ornekhesap", canonical, 4)),
                4 => Page(9, Item(other, "ornek", 5), Item(canonical, "ornek_hesap", 9) with { PurgedAt = T1 }),
                _ => Page(after),
            }),
            // Durma: turun başındaki gönderim düşer, kimlik sahibi gönderilmemiş kalır; durmadan sonraki gönderim götürür.
            sync: () => block == "durma" && Interlocked.Increment(ref posts) == 1
                ? FakeHttpMessageHandler.Empty(503)
                : FakeHttpMessageHandler.Json(200, """{"synced":1,"retroactiveMatches":0,"redirects":[]}"""),
            busy: busy);
        var local = copy.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));
        var holder = LocalRow(fx, "Ornek");
        var lease = block == "mesgul" ? await busy.EnterAsync(holder) : null;

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(
            block == "durma" ? CustomerPullOutcome.CaughtUp : CustomerPullOutcome.Busy);
        if (lease is not null)
        {
            fx.Customers.GetById(local)!.Phone.Should().BeNull("ön koşul: erken uygulanan karar T'yi boşalttı");
            lease.Dispose();
            (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        }

        Exists(fx, local).Should().BeFalse("imleç öğeye varınca kopya silinmiş asıl kayda taşındı");
        fx.Customers.GetById(local)!.Id.Should().Be(canonical.ToString("N"));
        fx.Log.Entries.Where(e => e.Message.Contains("silme kararı uygulandı")).Should().ContainSingle(
                "erken uygulanan karar imleç varınca yeniden sayılmaz")
            .Which.Message.Should().Contain("KVKK silme: 1 silme kararı uygulandı");
        fx.Log.Entries.Where(e => e.Message.Contains("silinmiş asıl kayda taşınan kopya")).Should().ContainSingle(
                "taşınan kopya karar sayısına girmez, kendi satırında")
            .Which.Message.Should().Contain("KVKK silme: 1 silinmiş asıl kayda taşınan kopya");
    }

    [Fact]
    public async Task Kendi_sirasinda_mesgul_kalan_silme_karari_indigi_turda_bir_kez_sayilir()
    {
        // W8D madde 33 (w8 inceleme R4-3 doğrulayıcı notu): silme anında bekleyen kopya ödeme akışında (U13). Karar kopyayı boşaltır;
        // taşıma olmadığı için öğe meşgul döner, akış öğede kalır. Karar indiği turda sayılır. Kira bitince aynı öğe yeni bir karar
        // vermez, yalnız kopyayı silinmiş asıl kayda taşır: o tur karar saymaz, taşınan kopyayı kendi satırında yazar.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var busy = new CustomerBusySet();
        var purge = Item(canonical, "ornek_hesap", 6) with { PurgedAt = T1 };
        using var fx = Build(after => after switch
        {
            0 => Page(6, Alias(copy, "ornekhesap", canonical, 4), purge),
            4 => Page(6, purge),
            _ => Page(after),
        }, busy: busy);
        var local = copy.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));
        var lease = await busy.EnterAsync(local);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);
        var landed = fx.Log.Entries.ToList();
        fx.Customers.GetById(local)!.Phone.Should().BeNull("ön koşul: karar kopyaya ulaştı");
        lease.Dispose();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        var later = fx.Log.Entries.Skip(landed.Count).ToList();

        Exists(fx, local).Should().BeFalse("kira bitince kopya silinmiş asıl kayda taşındı");
        landed.Should().ContainSingle(e => e.Message.Contains("silme kararı uygulandı"),
                "karar öğe meşgul dönse de indiği turda sayılır")
            .Which.Message.Should().Contain("KVKK silme: 1 silme kararı uygulandı");
        later.Should().NotContain(e => e.Message.Contains("silme kararı uygulandı"), "kararın tekrarı yeni bir şey yapmaz");
        later.Should().ContainSingle(e => e.Message.Contains("KVKK silme: 1 silinmiş asıl kayda taşınan kopya"),
            "taşınan kopya kendi satırında");
    }

    [Fact]
    public async Task Yerelde_silinmis_asil_kayda_tasinan_kopyanin_KVKK_etkisi_turun_gunlugunde_tek_satirda_gorunur()
    {
        // W8D madde 34 (w7b W7I R1, kaygı 2): S yerelde açık ve silinmiş (silme öğesi önceki turda indi, kopyayı tanımıyordu);
        // kopyanın yönlendirmesi sonra gelir ve kopya silinmiş S'ye taşınır. Kopyanın kişisel verisi düşer (silinmiş kayda
        // yazılmaz, kopya satırı silinir): silme kuralının kopyaya uygulanışıdır. Ayar kapalıyken de (etiket metni boşalmaz) turun
        // günlüğünde tek satırda görünür — geç bağlanan kopya satırı; yeni karar değildir, taşınan kopya satırına da girmez.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var redirectArrived = false;
        using var fx = Build(after => after switch
        {
            0 => Page(6, Item(canonical, "ornek_hesap", 6) with { PurgedAt = T1 }),
            6 when redirectArrived => Page(8, Alias(copy, "ornekhesap", canonical, 8)),
            _ => Page(after),
        });
        var local = copy.ToString("N");
        var real = LocalRow(fx, "ornek_hesap", canonical);
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        fx.Customers.GetById(real)!.DisplayName.Should().Be("[Silindi]", "ön koşul: S yerelde silinmiş");
        fx.Customers.GetById(local)!.Phone.Should().NotBeNull("ön koşul: karar kopyayı tanımıyordu");
        var before = fx.Log.Entries.Count;

        redirectArrived = true;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, local).Should().BeFalse("kopya silinmiş S'ye taşındı");
        var c = fx.Customers.GetById(local)!;
        (c.Id, c.Phone, c.FullName).Should().Be((real, (string?)null, (string?)null), "silinmiş asıl kayda kişisel veri taşınmaz");
        fx.Log.Entries.Skip(before).Where(e => e.Message.Contains("KVKK")).Should().ContainSingle(
                "taşınan kopyanın KVKK etkisi turun günlüğünde tek satırda")
            .Which.Message.Should().Contain("KVKK silme: 1 geç bağlanan kopya");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Yerel_bakim_hedefi_yerelde_olan_takili_bekleyen_satiri_surec_basina_bir_kez_uygular(bool purgedTarget)
    {
        // W8D madde 31 (w8 inceleme R4-1; T19W kaygı 2 (iii)): bekleyen yönlendirmenin hedefi yerelde açık ama satır uygulanmamış —
        // ör. önceki sürüme dönüşte o sürüm hedefi bekleyen satırı uygulamadan açtı; silindiyse kararı yalnız ad ve anahtarla eşledi,
        // emekli kopyaya ulaşmadı. Satırı kendiliğinden tetikleyen yol yoktu: süreç başına bir kez koşan yerel bakım adımı onu
        // uygular. Silinmiş hedefe taşıma kopyanın kişisel verisini düşürür; günlükte yalnız sayı.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        using var fx = Build(after => Page(after));
        var local = copy.ToString("N");
        var real = canonical.ToString("N");
        fx.Customers.Insert(new Customer(local, "tiktok", "ornekhesap", "takma", null, 100, 200, false, null, null, 0, 0m,
            null, "Adres", TestPhone.NewE164(), FullName: $"ad-{Guid.NewGuid():N}"));
        var label = SoldLabel(fx, local, "ornekhesap", remote: true);
        SetScrubOrderText(fx, true);
        new CustomerSyncRepository(fx.Db).ApplyFeedRedirect(local, real, long.MaxValue, 1_791_000_000)
            .Should().Be(FeedApplyResult.Ignored, "ön koşul: R yerelde yok, T bekler");
        LocalRow(fx, "ornek_hesap", canonical);                  // eski sürüm R'yi bekleyen satırı uygulamadan açtı
        if (purgedTarget) fx.Customers.RecordPurge("tiktok", "ornek_hesap", 1_790_000_000);
        await fx.Push.SyncOnceAsync(CancellationToken.None);     // T gönderilmiş: filigranın altında
        fx.Count("SELECT COUNT(*) FROM CustomerPendingRedirect").Should().Be(1, "ön koşul: satır takılı");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, local).Should().BeFalse("yerel bakım bekleyen satırı uyguladı: T R'ye taşındı");
        fx.Customers.GetById(local)!.Id.Should().Be(real);
        fx.Count("SELECT COUNT(*) FROM CustomerPendingRedirect").Should().Be(0);
        var row = LabelText(fx, label);
        row.CustomerId.Should().Be(real, "T'nin etiketi R'ye geçti");
        var sweep = fx.Log.Entries.Should().ContainSingle(e => e.Message.Contains("Yerel bakım")).Which;
        sweep.Message.Should().Contain("1 bekleyen kopya");
        sweep.Message.Should().NotContain(local).And.NotContain(real, "günlük yalnız sayı taşır");
        if (purgedTarget)
        {
            fx.Customers.GetById(real)!.Phone.Should().BeNull("silinmiş asıl kayda kişisel veri taşınmaz");
            row.MessageText.Should().Be("", "ayar açıkken taşınan etiketin metni silme kuralıyla boşalır");
            sweep.Message.Should().Contain("KVKK: 1 kopya").And.Contain("1 etiketin metni");
        }
        else
        {
            row.MessageText.Should().Be("MAVI XL aldım", "silinmemiş asıl kayıtta etiket metnine dokunulmaz");
            sweep.Message.Should().Contain("KVKK: 0 kopya");
        }

        // Süreç başına bir kez: ikinci turda yeni takılı satır bakımda uygulanmaz.
        var stuck = LocalRow(fx, "ornekhesap2");
        using (var conn = fx.Db.Open())
            conn.Execute("INSERT INTO CustomerPendingRedirect (FromId, ToId, At) VALUES (@stuck, @real, 1)", new { stuck, real });
        await fx.Push.SyncOnceAsync(CancellationToken.None);
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        Exists(fx, stuck).Should().BeTrue("bakım adımı süreç başına bir kez koşar");
        fx.Log.Entries.Count(e => e.Message.Contains("Yerel bakım")).Should().Be(1);
    }

    [Fact]
    public async Task Yerel_bakim_odeme_akisi_yuzunden_tuttugu_hedefi_sonraki_turlarda_yalniz_onun_icin_yeniden_dener()
    {
        // Bütün dal düzeltmesi W9D madde 19, 24 (W8D inceleme K1, K7): yerel bakımın hedefi yerelde, ama kaynak ödeme akışında (U13):
        // taşınamaz, hedef tutulur ve bayrak kurulmaz. Kira bitince sonraki turda yalnız tutulan hedef yeniden denenir, kopya taşınır;
        // bütün aday taraması yinelenmez (arada takılan başka bir satır bu süreçte bakımda uygulanmaz). Tutulan hedef kalmayınca bayrak
        // kurulur: bakım bu süreçte yeniden koşmaz.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var busy = new CustomerBusySet();
        using var fx = Build(after => Page(after), busy: busy);
        var local = LocalRow(fx, "ornekhesap", copy);
        var real = canonical.ToString("N");
        new CustomerSyncRepository(fx.Db).ApplyFeedRedirect(local, real, long.MaxValue, 1_791_000_000)
            .Should().Be(FeedApplyResult.Ignored, "ön koşul: R yerelde yok, T bekler");
        LocalRow(fx, "ornek_hesap", canonical);                  // eski sürüm R'yi bekleyen satırı uygulamadan açtı
        await fx.Push.SyncOnceAsync(CancellationToken.None);     // T gönderilmiş: filigranın altında
        var lease = await busy.EnterAsync(local);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        Exists(fx, local).Should().BeTrue("ödeme akışındaki kaynak taşınmaz, hedef tutulur");

        var stuck = LocalRow(fx, "ornekhesap2");
        var other = LocalRow(fx, "baska_hesap");
        using (var conn = fx.Db.Open())
            conn.Execute("INSERT INTO CustomerPendingRedirect (FromId, ToId, At) VALUES (@stuck, @other, 1)", new { stuck, other });
        await fx.Push.SyncOnceAsync(CancellationToken.None);
        lease.Dispose();

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, local).Should().BeFalse("kira bitti: tutulan hedef yeniden denendi, T R'ye taşındı");
        fx.Customers.GetById(local)!.Id.Should().Be(real);
        Exists(fx, stuck).Should().BeTrue("yalnız tutulan hedef yeniden denenir: bütün aday taraması yinelenmez");
        fx.Log.Entries.Should().ContainSingle(e => e.Message.Contains("Yerel bakım"))
            .Which.Message.Should().Contain("1 bekleyen kopya");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        Exists(fx, stuck).Should().BeTrue("tutulan hedef kalmadı: bayrak kuruldu, bakım bu süreçte yeniden koşmaz");
        fx.Log.Entries.Count(e => e.Message.Contains("Yerel bakım")).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Yerel_bakimda_uygulanamayan_hedef_geri_alinir_atlanir_obur_hedef_tasinir_gunlukte_sayi_ve_yigin_izi(bool badFirst)
    {
        // Bütün dal düzeltmesi W9D madde 21 (W8D inceleme K3): yerel bakımın hedefleri tek tek uygulanır (hedef başına SAVEPOINT). Bir
        // hedefin uygulaması fırlatırsa — burada silinmiş hedefin kopyasının etiketine ait belirsiz gönderim kaydı bozuk JSON, ayar
        // açıkken metin boşaltması onu okur — yalnız o hedef geri alınır ve atlanır, öbürü taşınır. Günlükte atlanan hedef sayısı ve
        // serinin ilk hatasının yığın izi; Id yok. W10D madde 9 (W9D inceleme K3): hedefler Id'lerinin ordinal sırasıyla uygulanır,
        // iki sıra da koşar. İyi hedef önce gelince geri alma, onun bırakılmış (RELEASE) yazımlarını bozmamalı.
        var (first, second) = OrdinalPair();
        var (goodTarget, badTarget) = badFirst ? (second, first) : (first, second);
        using var fx = Build(after => Page(after));
        SetScrubOrderText(fx, true);
        var repo = new CustomerSyncRepository(fx.Db);
        var goodCopy = LocalRow(fx, "ornekhesap");
        repo.ApplyFeedRedirect(goodCopy, goodTarget.ToString("N"), long.MaxValue, 1_791_000_000)
            .Should().Be(FeedApplyResult.Ignored, "ön koşul: R1 yerelde yok, T1 bekler");
        LocalRow(fx, "ornek_hesap", goodTarget);                 // eski sürüm R1'i bekleyen satırı uygulamadan açtı
        var badCopy = LocalRow(fx, "ornekhesap2");
        repo.ApplyFeedRedirect(badCopy, badTarget.ToString("N"), long.MaxValue, 1_791_000_000)
            .Should().Be(FeedApplyResult.Ignored, "ön koşul: R2 yerelde yok, T2 bekler");
        LocalRow(fx, "ornek_hesap2", badTarget);
        fx.Customers.RecordPurge("tiktok", "ornek_hesap2", 1_790_000_000);   // R2 yerelde silinmiş, karar T2'ye ulaşmadı
        var label = SoldLabel(fx, badCopy, "ornekhesap2", remote: true);
        BrokenAttempt(fx, label);
        await fx.Push.SyncOnceAsync(CancellationToken.None);     // iki kopya da gönderilmiş

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, goodCopy).Should().BeFalse("öbür hedef uygulandı: T1 R1'e taşındı");
        fx.Customers.GetById(goodCopy)!.Id.Should().Be(goodTarget.ToString("N"));
        Exists(fx, badCopy).Should().BeTrue("uygulanamayan hedef geri alındı ve atlandı");
        fx.Count("SELECT COUNT(*) FROM CustomerPendingRedirect WHERE FromId = @badCopy", new { badCopy }).Should().Be(1);
        LabelText(fx, label).MessageText.Should().Be("MAVI XL aldım", "atlanan hedefin yazımları geri alındı");
        var skipped = fx.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("Yerel bakım")).Which;
        skipped.Message.Should().Contain("1 hedef");
        skipped.Exception.Should().BeOfType<SqliteException>("serinin ilk hatasında yığın izi: bozuk belirsiz gönderim kaydı");
        skipped.Message.Should().NotContain(badCopy).And.NotContain(badTarget.ToString("N"), "günlük yalnız sayı taşır");
        fx.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information && e.Message.Contains("Yerel bakım"))
            .Which.Message.Should().Contain("1 bekleyen kopya");
    }

    [Fact]
    public async Task Yerel_bakim_adimi_firlatinca_bayrak_kurulmaz_sonraki_turda_yeniden_denenir_yigin_izi_seride_bir_kez()
    {
        // Bütün dal düzeltmesi W9D madde 22(c), 21 (W8D inceleme K5 c, K3): bakım adımı fırlatırsa (burada adayları okuyan bağlantı
        // açılamaz) bayrak kurulmaz; sonraki turda adım yeniden koşar ve takılı satırı uygular. Hata serisinde yığın izi bir kez
        // (akış servisindeki N-2 deseni).
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        using var fx = Build(after => Page(after));
        var local = LocalRow(fx, "ornekhesap", copy);
        var real = canonical.ToString("N");
        new CustomerSyncRepository(fx.Db).ApplyFeedRedirect(local, real, long.MaxValue, 1_791_000_000)
            .Should().Be(FeedApplyResult.Ignored, "ön koşul: R yerelde yok, T bekler");
        LocalRow(fx, "ornek_hesap", canonical);                  // eski sürüm R'yi bekleyen satırı uygulamadan açtı
        await fx.Push.SyncOnceAsync(CancellationToken.None);

        // Senkron deposunun bağlantıları turda sırayla: kimlik anahtarı onarımı (yalnız ilk tur), kalmış kilit satırı temizliği, bakımın
        // aday okuması. İlk turda üçüncüsü, ikinci turda ikincisi düşer.
        FailOpen(fx.Faults, 3, new InvalidOperationException("enjekte bakım hatası"));
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        FailOpen(fx.Faults, 2, new InvalidOperationException("enjekte bakım hatası"));
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        Exists(fx, local).Should().BeTrue("bakım iki turda da düştü");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, local).Should().BeFalse("bayrak kurulmamıştı: üçüncü turda bakım koştu, T R'ye taşındı");
        var failures = fx.Log.Entries.Where(e => e.Message.Contains("yerel bakımı")).ToList();
        failures.Should().HaveCount(2, "bakım iki turda düştü");
        failures.Should().OnlyContain(e => e.Level == LogLevel.Warning);
        failures[0].Exception.Should().NotBeNull("serinin ilk hatasında yığın izi");
        failures[1].Exception.Should().BeNull("aynı seride yığın izi yinelenmez");
        fx.Log.Entries.Should().ContainSingle(e => e.Message.Contains("Yerel bakım"))
            .Which.Message.Should().Contain("1 bekleyen kopya");
    }

    [Fact]
    public async Task Yerel_bakimin_atlama_uyarisi_hata_turunu_yazar_yigin_izi_adim_hatasindan_ayri_seride_bir_kez()
    {
        // Bütün dal düzeltmesi W10D madde 8 (W9D inceleme K2): hedef atlama uyarısı her zaman hata türünü yazar (SQLite hatasında kodu
        // da). Atlama serisinin bayrağı, adımın bütünüyle düştüğü hata serisininkinden ayrıdır; iki seride de yığın izi serinin ilk
        // uyarısında bir kez. Turlar: (1) adım düşer; (2) bir hedef bozuk belirsiz gönderim kaydı yüzünden atlanır, öbürünün kaynağı
        // ödeme akışında olduğu için tutulur; (3) tutulan hedefin yeniden denemesinde adım düşer; (4) kira bitti, tutulan hedef de bozuk
        // kayıt yüzünden atlanır. Günlükte Id yok.
        var busy = new CustomerBusySet();
        using var fx = Build(after => Page(after), busy: busy);
        SetScrubOrderText(fx, true);
        var repo = new CustomerSyncRepository(fx.Db);
        var badCopy = LocalRow(fx, "ornekhesap2");
        var badTarget = Guid.NewGuid();
        repo.ApplyFeedRedirect(badCopy, badTarget.ToString("N"), long.MaxValue, 1_791_000_000)
            .Should().Be(FeedApplyResult.Ignored, "ön koşul: R2 yerelde yok, T2 bekler");
        LocalRow(fx, "ornek_hesap2", badTarget);
        fx.Customers.RecordPurge("tiktok", "ornek_hesap2", 1_790_000_000);   // R2 yerelde silinmiş, karar T2'ye ulaşmadı
        BrokenAttempt(fx, SoldLabel(fx, badCopy, "ornekhesap2", remote: true));
        var heldCopy = LocalRow(fx, "ornekhesap3");
        var heldTarget = Guid.NewGuid();
        repo.ApplyFeedRedirect(heldCopy, heldTarget.ToString("N"), long.MaxValue, 1_791_000_000)
            .Should().Be(FeedApplyResult.Ignored, "ön koşul: R3 yerelde yok, T3 bekler");
        LocalRow(fx, "ornek_hesap3", heldTarget);
        fx.Customers.RecordPurge("tiktok", "ornek_hesap3", 1_790_000_000, out _, out _, customerId: heldTarget.ToString("N"));
        fx.Count("SELECT COUNT(*) FROM Customer WHERE Id = @heldCopy AND PurgedAt IS NOT NULL", new { heldCopy })
            .Should().Be(1, "ön koşul: R3'ün kararı bekleyen T3'ü de boşalttı");
        BrokenAttempt(fx, SoldLabel(fx, heldCopy, "ornekhesap3", remote: true));
        var lease = await busy.EnterAsync(heldCopy);

        FailOpen(fx.Faults, 3, new InvalidOperationException("enjekte bakım hatası"));
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);      // (1)
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);      // (2)
        FailOpen(fx.Faults, 2, new InvalidOperationException("enjekte bakım hatası"));
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);      // (3)
        lease.Dispose();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);      // (4)

        (Exists(fx, badCopy), Exists(fx, heldCopy)).Should().Be((true, true), "ön koşul: iki hedef de geri alındı ve atlandı");
        var failures = fx.Log.Entries.Where(e => e.Message.Contains("yerel bakımı")).ToList();
        failures.Should().HaveCount(2, "adım (1) ve (3) turlarında bütünüyle düştü");
        failures.Should().OnlyContain(e => e.Exception != null,
            "araya giren atlama adım hatası serisini sürdürmez: (3) yeni bir seridir, yığın izi yazılır");
        var skips = fx.Log.Entries.Where(e => e.Message.Contains("hedefin bekleyen kopyaları uygulanamadı")).ToList();
        skips.Should().HaveCount(2, "(2) ve (4) turlarında birer hedef atlandı");
        skips.Should().OnlyContain(e => e.Level == LogLevel.Warning);
        skips[0].Exception.Should().BeOfType<SqliteException>("adım hatası serisi atlama serisinin ilk yığın izini bastırmaz");
        skips[1].Exception.Should().BeNull("atlama serisinde yığın izi bir kez");
        skips.Should().OnlyContain(e => e.Message.Contains("(ilk hata: SqliteException, SQLite 1)"),
            "atlama uyarısı yığın izi olsun olmasın hata türünü ve SQLite kodunu (bozuk JSON: SQLITE_ERROR) yazar");
        skips.Should().OnlyContain(e => !e.Message.Contains(badCopy) && !e.Message.Contains(badTarget.ToString("N"))
                && !e.Message.Contains(heldCopy) && !e.Message.Contains(heldTarget.ToString("N")),
            "günlük yalnız sayı ve hata türü taşır");
    }

    /// <summary>Etiketin bozuk JSON'lu belirsiz gönderim kaydı: ayar açıkken silinmiş asıl kaydın kopyasının metin boşaltması onu okur
    /// ve fırlatır (o hedefin uygulaması düşer).</summary>
    private static void BrokenAttempt(Fixture fx, string labelId)
    {
        using var conn = fx.Db.Open();
        conn.Execute("INSERT INTO Settings (Key, Value) VALUES ('push-attempt:' || @labelId, '{bozuk')", new { labelId });
    }

    /// <summary>İki yeni Guid, <c>"N"</c> biçimlerinin ordinal sırasıyla: yerel bakımın hedefleri bu sırayla uygulanır.</summary>
    private static (Guid First, Guid Second) OrdinalPair()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        return string.CompareOrdinal(a.ToString("N"), b.ToString("N")) < 0 ? (a, b) : (b, a);
    }

    [Fact]
    public async Task Goc055_ilk_acilista_eski_surumun_gectigi_yonlendirme_yeniden_okunur_oksuz_kopya_tasinir()
    {
        // Bütün dal düzeltmesi madde 32 (T19W S5): 055'siz sürüm farklı anahtarlı kopyanın yönlendirmesini (T → R) hedef yerelde
        // yokken kalıcı olarak geçti; R sonra ayrı satır olarak indi, T öksüz kaldı ve imleç ikisinin de ötesinde. 055'li ilk
        // açılışta akış bir kez baştan okunur: yeniden okunan yönlendirme T'yi R'ye taşır. Gönderim imleci geri sarılmaz: önceden
        // gönderilmiş yerel satırlar yeniden gönderilmez. İkinci açılışta akış yeniden baştan okunmaz.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        var local = copy.ToString("N");
        var real = canonical.ToString("N");
        long pushedBefore = 0;
        using var fx = Build(after => after switch
        {
            0 => Page(9, Alias(copy, "ornekhesap", canonical, 4), Item(canonical, "ornek_hesap", 9)),
            _ => Page(after),
        }, before055: db =>
        {
            // Önceki sürümün satırları ham SQL'le (Insert'in yazdığı dolu kolonlar, kalanlar varsayılan): bu sürümün deposu
            // göç 056'nın fatura kolonlarını da yazar (Insert'in mezar taşı boşaltması), 054 şemasında o kolonlar yok.
            using var c = db.Open();
            foreach (var (id, username) in new[] { (local, "ornekhesap"), (real, "ornek_hesap"), (unrelated.ToString("N"), "baska_musteri") })
                c.Execute(@"INSERT INTO Customer (Id, Platform, Username, IdentityKey, DisplayName, FirstSeenAt, LastSeenAt)
                            VALUES (@id, 'tiktok', @username, @key, 'takma', 100, 200)",
                    new { id, username, key = CustomerIdentity.KeyOrNull(username) });
            c.Execute("INSERT INTO StreamSession (Id, StartedAt) VALUES ('s1', 1)");
            c.Execute(@"INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Price, AddedAt)
                        VALUES (@id, 's1', @local, 'tiktok', 'ornekhesap', 'A1', 10, 1)", new { id = Guid.NewGuid().ToString("N"), local });
            pushedBefore = c.ExecuteScalar<long>("SELECT MAX(SyncSeq) FROM Customer");
            var cursors = new SyncCursorRepository(db);
            cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 9);             // akış ikisinin de ötesinde
            cursors.Upsert(WpfCustomerProjectionSyncService.CursorName, Lisans, seq: pushedBefore);
            // Fatura bloğu için geri sarma (plan 2026-12-23 Görev 9) yapılmış: akışı yeniden okutan yalnız 055'in geri sarması.
            cursors.Upsert(InvoiceRewindMarker, Lisans, seq: 1);
        });
        Exists(fx, local).Should().BeTrue("ön koşul: önceki sürümün öksüz kopyası");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, local).Should().BeFalse("yeniden okunan yönlendirme öksüz kopyayı asıl kayda taşır");
        fx.Customers.GetById(local)!.Id.Should().Be(real);
        fx.Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @real", new { real }).Should().Be(1, "kopyanın etiketi R'de");
        fx.FeedCursor.Should().Be(9);
        fx.Pushed.SelectMany(p => p.Customers).Select(i => i.Id).Should().NotContain(unrelated,
            "gönderim imleci geri sarılmadı: önceden gönderilmiş yerel satır yeniden gönderilmez");
        fx.Push.Watermark(Lisans).Should().BeGreaterThanOrEqualTo(pushedBefore);

        new MigrationRunner(fx.Db).Run();                                       // ikinci açılış
        fx.FeedCursor.Should().Be(9, "akış bir kez baştan okunur, ikinci açılışta değil");
    }

    // ── fatura bloğu için bir kerelik geri sarma (plan 2026-12-23 Görev 9) ──────────

    /// <summary>Lisans başına işaret, Seq 1 = yapıldı. Kalıcı ad: değişirse her bilgisayar akışı bir kez daha baştan okurdu.</summary>
    private const string InvoiceRewindMarker = "customer-changes-invoice-rewind";

    private const string InvoiceRewindLog = "fatura bloğu için bir kez baştan";

    /// <summary><paramref name="from"/>'uncu istekten sonraki ilk akış isteğinin afterSeq'i.</summary>
    private static long FirstPullAfter(Fixture fx, int from = 0)
        => AfterSeq(fx.Http.Requests.Skip(from).First(r => r.RequestUri!.AbsolutePath.EndsWith("/wpf-customers/changes")));

    /// <summary><paramref name="from"/>'uncu istekten sonraki akış isteklerinin afterSeq'leri, sırayla.</summary>
    private static List<long> Pulls(Fixture fx, int from = 0)
        => fx.Http.Requests.Skip(from).Where(r => r.RequestUri!.AbsolutePath.EndsWith("/wpf-customers/changes"))
            .Select(AfterSeq).ToList();

    [Fact]
    public async Task Akis_fatura_icin_bir_kez_bastan_alinir_gonderim_imleci_degismez()
    {
        // Spec 2026-12-23 §8 tek seferlik yetişme: önceki sürüm akıştaki fatura bloğunu bilmeden geçti (satırda blok yok, imleç
        // öğenin ötesinde). Yeni sürümün ilk turunda akış bir kez baştan okunur, blok iner. İlk sayfa kayıtlı imleçle istenir
        // (sunucunun sıfırlaması görülsün, F3 incelemesi T9 K1); sıfırlama gelmezse imleç 0 kaydedilir, akış 0'dan istenir.
        // RequestFullResyncAsync değildir: gönderim imleci geri sarılmaz (yerel satırlar yeniden gönderilmez); akış hata
        // kayıtları, form imleci ve oynatma işareti (U14) değişmez. İkinci tur kaydedilen imleçten sürer.
        const string title = "Örnek Tekstil Ltd. Şti.";
        var id = Guid.NewGuid();
        var vkn = TestVkn.NewValid();
        using var fx = Build(after => after switch
        {
            0 => Page(9, Item(id, "ornek", 9) with
            {
                InvoiceTitle = title, InvoiceTaxNumber = vkn, InvoiceTaxOffice = "Kadıköy",
                InvoiceEInvoiceDeclared = true, InvoiceAddressSameAsShipping = true, InvoiceChangedAt = T1,
            }),
            _ => Page(after),
        });
        var local = LocalRow(fx, "ornek", id);                     // önceki sürümün indirdiği satır: blok yok
        var pushedBefore = MaxSyncSeq(fx);
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 9);
        fx.Cursors.Upsert(WpfCustomerProjectionSyncService.CursorName, Lisans, seq: pushedBefore);
        fx.Cursors.Upsert("intake-form-in", Lisans, seq: 42);
        fx.Cursors.Upsert("intake-form-replay", Lisans, seq: 2);
        using (var c = fx.Db.Open())
            c.Execute("INSERT INTO CustomerFeedFailure (ItemId, ChangeSeq, Attempts, LastError, FirstFailedAt, SkippedAt) " +
                      "VALUES (@id, 3, 5, 'x', 100, 200)", new { id = Guid.NewGuid().ToString("N") });
        fx.Customers.GetById(local)!.Invoice.Should().BeNull("ön koşul: önceki sürüm bloğu indirmedi");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Pulls(fx).Take(2).Should().Equal(new long[] { 9, 0 },
            "ilk sayfa kayıtlı imleçle; sunucu sıfırlamadı: akış bir kez baştan okunur (o turda bir fazla istek)");
        fx.Customers.GetById(local)!.Invoice.Should().Be(new InvoiceBlock(title, vkn, "Kadıköy", EInvoiceDeclared: true,
            AddressSameAsShipping: true, City: null, District: null, Address: null), "önceki sürümün geçtiği blok indi");
        fx.FeedCursor.Should().Be(9);
        fx.Push.Watermark(Lisans).Should().Be(pushedBefore, "gönderim imleci geri sarılmaz");
        fx.Posts.Should().Be(0, "önceden gönderilmiş yerel satırlar yeniden gönderilmez");
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(1, "akış hata kayıtları silinmez");
        fx.Cursors.Get("intake-form-in", Lisans)!.Seq.Should().Be(42);
        fx.Cursors.Get("intake-form-replay", Lisans)!.Seq.Should().Be(2);
        (fx.Cursors.Get(InvoiceRewindMarker, Lisans)?.Seq).Should().Be(1);
        fx.Log.Entries.Should().ContainSingle(e => e.Message.Contains(InvoiceRewindLog))
            .Which.Level.Should().Be(LogLevel.Information);

        var requests = fx.Http.Requests.Count;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        FirstPullAfter(fx, requests).Should().Be(9, "bir kez: ikinci tur kaydedilen imleçten sürer");
        fx.Log.Entries.Count(e => e.Message.Contains(InvoiceRewindLog)).Should().Be(1, "günlük bir kez");
    }

    [Fact]
    public async Task Taze_kurulumda_geri_sarma_yok_isaret_yazilir()
    {
        // Taze kurulumda akış imleci yok: akış zaten baştan okunur, geri sarılacak bir şey yok. İşaret yine ilk turda yazılır;
        // yazılmasaydı sonraki tur ilk turun imlecini önceki sürümden kalmış sanıp akışı bir kez daha baştan okuturdu.
        var a = Guid.NewGuid();
        using var fx = Build(after => after == 0 ? Page(5, Item(a, "ornek_a", 5)) : Page(after));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        (fx.Cursors.Get(InvoiceRewindMarker, Lisans)?.Seq).Should().Be(1);
        fx.FeedCursor.Should().Be(5);
        fx.Log.Entries.Should().NotContain(e => e.Message.Contains(InvoiceRewindLog), "geri sarılan imleç yok");

        var requests = fx.Http.Requests.Count;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        FirstPullAfter(fx, requests).Should().Be(5, "işaret ilk turda yazıldı: akış bir daha baştan okunmaz");
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(null)]
    public async Task Imlec_zaten_sifirsa_ya_da_bossa_yalniz_isaret_yazilir(long? seq)
    {
        // F3 incelemesi (T9 S4/K4): imleç satırı var ama Seq'i zaten 0 (055 aynı sürümde geri sardı) ya da boş: akış zaten baştan
        // okunur. İmleç yeniden yazılmaz, "imleç 0 → 0" bilgi satırı ve fazladan istek yok; yalnız işaret yazılır.
        var a = Guid.NewGuid();
        using var fx = Build(after => after == 0 ? Page(5, Item(a, "ornek_a", 5)) : Page(after));
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: seq);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        (fx.Cursors.Get(InvoiceRewindMarker, Lisans)?.Seq).Should().Be(1);
        fx.Log.Entries.Should().NotContain(e => e.Message.Contains(InvoiceRewindLog), "geri sarılacak imleç yok");
        Pulls(fx).Should().Equal(new long[] { 0, 5 }, "akış zaten baştan okunuyor: geri sarma isteği yok");
        fx.Customers.GetById(a.ToString("N")).Should().NotBeNull();
        fx.FeedCursor.Should().Be(5);
    }

    [Fact]
    public async Task Isaret_beklerken_sunucu_imleci_sifirlarsa_gonderim_de_geri_sarilir_isaret_yazilir()
    {
        // F3 incelemesi (T9 K1): geri sarma beklerken turun ilk sayfası KAYITLI imleçle istenir. Sunucu yedekten döndüyse
        // sıfırlamasını (CursorReset) bu turda da görür: akış ve gönderim baştan, sunucunun kaybetmiş olabileceği, önceden
        // gönderilmiş yerel satırlar yeniden gider. Ardından işaret yazılır; ayrıca bir geri sarma isteği atılmaz.
        var a = Guid.NewGuid();
        using var fx = Build(after => after switch
        {
            999 => ResetPage(5, Item(a, "ornek_a", 5)),      // sunucu yedekten döndü
            _ => Page(after),
        });
        var earlier = LocalRow(fx, "daha_once_gonderilen");
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 999);
        fx.Cursors.Upsert(WpfCustomerProjectionSyncService.CursorName, Lisans, seq: MaxSyncSeq(fx));
        fx.Cursors.Get(InvoiceRewindMarker, Lisans).Should().BeNull("ön koşul: geri sarma bekliyor");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Pulls(fx).Should().Equal(new long[] { 999, 5 }, "ilk sayfa kayıtlı imleçle; sıfırlanan sayfa zaten baştan");
        fx.Pushed.SelectMany(p => p.Customers).Should().Contain(i => i.Id == Guid.ParseExact(earlier, "N"),
            "yedekten dönen sunucuya önceden gönderilmiş satırlar da yeniden gider");
        fx.Customers.GetById(a.ToString("N")).Should().NotBeNull("sıfırlanan sayfa uygulanır");
        fx.FeedCursor.Should().Be(5);
        (fx.Cursors.Get(InvoiceRewindMarker, Lisans)?.Seq).Should().Be(1, "sunucunun sıfırlaması geri sarmayı da karşıladı");
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeTrue("sıfırlanan sayfa akışı baştan okudu");

        var requests = fx.Http.Requests.Count;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        FirstPullAfter(fx, requests).Should().Be(5, "ikinci tur kaydedilen imleçten sürer");
    }

    [Fact]
    public async Task Geri_sarmanin_yerel_yazimi_duserse_tur_dusmez_sonraki_tur_yeniden_dener()
    {
        // F3 incelemesi (T9 S2): geri sarmanın yerel yazımı (imleç 0 ve işaret, tek işlemde; F5D K4) düşerse tur düşmez: uyarı günlüğe yazılır,
        // tur kayıtlı imleçten sürer. İşaret yazılmadığı için sonraki tur geri sarar, önceki sürümün geçtiği blok iner.
        var id = Guid.NewGuid();
        Fixture? fixture = null;
        var faulty = true;
        using var fx = fixture = Build(after =>
        {
            if (after == 9 && faulty)
            {
                faulty = false;
                // Sayfa yanıtından sonraki ilk imleç bağlantısı = geri sarmanın tek işlemli yazımı (UpsertSeqPair: imleç ve işaret birlikte).
                fixture!.CursorFaults.FailNextOpen(new SqliteException("disk I/O error", 10));
            }
            return after == 0
                ? Page(9, Item(id, "ornek", 9) with
                {
                    InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumber = TestVkn.NewValid(), InvoiceTaxOffice = "Kadıköy",
                    InvoiceEInvoiceDeclared = false, InvoiceAddressSameAsShipping = true, InvoiceChangedAt = T1,
                })
                : Page(after);
        });
        var local = LocalRow(fx, "ornek", id);                     // önceki sürümün indirdiği satır: blok yok
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 9);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp,
            "geri sarmanın yazım hatası turu düşürmez");

        Pulls(fx).Should().Equal(new long[] { 9 }, "tur kayıtlı imleçten sürdü");
        fx.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("geri sarması"))
            .Which.Exception.Should().BeOfType<SqliteException>();
        fx.Cursors.Get(InvoiceRewindMarker, Lisans).Should().BeNull("işaret yazılmadı: sonraki tur yeniden dener");
        fx.FeedCursor.Should().Be(9);
        fx.Customers.GetById(local)!.Invoice.Should().BeNull("ön koşul: geri sarılmadı");

        var requests = fx.Http.Requests.Count;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Pulls(fx, requests).Take(2).Should().Equal(new long[] { 9, 0 }, "sonraki tur geri sarar");
        (fx.Cursors.Get(InvoiceRewindMarker, Lisans)?.Seq).Should().Be(1);
        fx.Customers.GetById(local)!.Invoice.Should().NotBeNull("önceki sürümün geçtiği blok indi");
        fx.FeedCursor.Should().Be(9);
    }

    /// <summary>Önceki sürümün bilmeden geçtiği fatura bloklu asıl kayıt (seq 9).</summary>
    private static WpfCustomerChangeItem InvoiceItem(Guid id, string vkn) => Item(id, "ornek", 9) with
    {
        InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumber = vkn, InvoiceTaxOffice = "Kadıköy",
        InvoiceEInvoiceDeclared = true, InvoiceAddressSameAsShipping = true, InvoiceChangedAt = T1,
    };

    [Fact]
    public async Task Geri_sarmanin_imleci_yazilamayan_tur_akisi_bastan_okumadigi_icin_ilk_yetisme_sayilmaz()
    {
        // F4D S1 (plan Görev 9 F4 kararı): geri sarma bekliyorken imleç yazımı düştü, tur akışı 0'dan okumadı (kayıtlı imleçten
        // sürdü). Tur yine CaughtUp biter ama izleyicinin ilk tam yetişme işareti konmaz, yalnız yetişme ilerlemesi yazılır: U14
        // beklemesi (MustWaitForFeed: fatura yetişmesi, form senkronu) ve yayın başlatma sorusu geri sarılan akış okunana dek sürer,
        // başka bilgisayarın kaldırdığı blok eski formla geri yazılmaz (Review Focus 4). Sonraki tur geri sarar, akışı baştan okur:
        // işaret konur.
        var id = Guid.NewGuid();
        var vkn = TestVkn.NewValid();
        Action<FaultyFactory>? inject = null;
        Fixture? fixture = null;
        using var fx = fixture = Build(after =>
        {
            if (after == 9) { var act = inject; inject = null; act?.Invoke(fixture!.CursorFaults); }
            return after == 0 ? Page(9, InvoiceItem(id, vkn)) : Page(after);
        });
        var local = LocalRow(fx, "ornek", id);                     // önceki sürümün indirdiği satır: blok yok
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 9);
        fx.Cursors.Upsert(WpfCustomerProjectionSyncService.CursorName, Lisans, seq: MaxSyncSeq(fx));
        // Sayfa yanıtından sonraki ilk imleç bağlantısı = geri sarmanın tek işlemli yazımı (UpsertSeqPair: imleç ve işaret birlikte).
        inject = f => f.FailNextOpen(new SqliteException("disk I/O error", 10));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Pulls(fx).Should().Equal(new long[] { 9 }, "ön koşul: imleç yazılamadı, tur kayıtlı imleçten sürdü");
        fx.Posts.Should().Be(0, "ön koşul: gönderim parti göndermedi, yetişme ilerlemesini akış turu yazdı");
        fx.Customers.GetById(local)!.Invoice.Should().BeNull("ön koşul: geri sarılmadı");
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeFalse("geri sarılan akış okunmadı: ilk tam yetişme sayılmaz");
        fx.Tracker.LastCatchUpProgressAt.Should().NotBeNull("yetişme sürüyor: durum satırı 'Güncelleniyor…' der");

        var requests = fx.Http.Requests.Count;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Pulls(fx, requests).Take(2).Should().Equal(new long[] { 9, 0 }, "sonraki tur geri sarar, akışı baştan okur");
        fx.Customers.GetById(local)!.Invoice.Should().NotBeNull("önceki sürümün geçtiği blok indi");
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeTrue("geri sarılan akış boş sayfaya kadar okundu");
        fx.Tracker.LastCatchUpProgressAt.Should().BeNull("tam yetişme ilerlemeyi siler");
    }

    [Fact]
    public async Task Geri_sarmada_imlec_ve_isaret_tek_islemde_yazilir_isaret_duserse_imlec_de_yazilmaz()
    {
        // F5D K4 (plan Görev 9 F4 kararı, F5 incelemesiyle güncel): imleç 0 ve işaret TEK İŞLEMDE yazılır. İşaretin eklenmesi işlemin
        // içinde düşerse (test veritabanındaki tetikleyici) imleç 0 da geri alınır: akış imleci kayıtlı değerinde, işaret yok; tur kayıtlı
        // imleçten sürer ve ilk tam yetişme sayılmaz. "İmleç 0, işaret yok" yarım durumu oluşmaz (F4D K1'in "imleç yazıldı, işaret
        // düştü → tur yine 0'dan okur" kolunun yerini alır). Tetikleyici kalkınca sonraki tur geri sarar, akışı baştan okur, işaret konur.
        const string trigger = "test_isaret_yazimi_duser";
        var id = Guid.NewGuid();
        var vkn = TestVkn.NewValid();
        using var fx = Build(after => after == 0 ? Page(9, InvoiceItem(id, vkn)) : Page(after));
        var local = LocalRow(fx, "ornek", id);                     // önceki sürümün indirdiği satır: blok yok
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 9);
        fx.Cursors.Get(InvoiceRewindMarker, Lisans).Should().BeNull("ön koşul: işaret satırı yok, yazımı bir ekleme");
        using (var c = fx.Db.Open())
            c.Execute($"""
                CREATE TRIGGER {trigger} BEFORE INSERT ON SyncCursor WHEN NEW.Name = '{InvoiceRewindMarker}'
                BEGIN SELECT RAISE(ABORT, 'test: işaretin eklenmesi düşer'); END;
                """);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp,
            "geri sarmanın yazım hatası turu düşürmez");

        Pulls(fx).Should().Equal(new long[] { 9 }, "işlem geri alındı: tur kayıtlı imleçten sürdü");
        fx.FeedCursor.Should().Be(9, "işaret düşünce imleç 0 da yazılmadı (tek işlem)");
        fx.Cursors.Get(InvoiceRewindMarker, Lisans).Should().BeNull("işaretin yazımı düştü");
        fx.Customers.GetById(local)!.Invoice.Should().BeNull("ön koşul: geri sarılmadı");
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeFalse("geri sarılan akış okunmadı: ilk tam yetişme sayılmaz");
        var warning = fx.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("geri sarması")).Which;
        warning.Exception.Should().BeOfType<SqliteException>();
        warning.Message.Should().Contain("kayıtlı imleçten sürer").And.Contain("ilk tam yetişme sayılmaz");

        using (var c = fx.Db.Open())
            c.Execute($"DROP TRIGGER {trigger}");
        var requests = fx.Http.Requests.Count;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Pulls(fx, requests).Take(2).Should().Equal(new long[] { 9, 0 }, "sonraki tur geri sarar, akışı baştan okur");
        (fx.Cursors.Get(InvoiceRewindMarker, Lisans)?.Seq).Should().Be(1);
        fx.Customers.GetById(local)!.Invoice.Should().NotBeNull("önceki sürümün geçtiği blok indi");
        fx.FeedCursor.Should().Be(9);
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeTrue("geri sarılan akış boş sayfaya kadar okundu");
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(null)]
    public async Task Imlec_zaten_sifirken_isaretin_yazimi_duserse_uyari_bunu_ayri_soyler_tur_yetisir(long? seq)
    {
        // F5D K2 (plan Görev 9 F4 kararı, F5 incelemesiyle güncel): imleç zaten 0 ya da boş (sunucunun sıfırladığı sayfa da böyle):
        // geri sarılacak imleç yok, yalnız işaret yazılır. Onun hatası turu düşürmez ve akış bu tur zaten baştan okunuyor: uyarı bunu
        // ayrı iletiyle söyler ("kayıtlı imleçten sürer" demez), tur CaughtUp biter, ilk tam yetişme sayılır. İşaret sonraki turda yazılır.
        var a = Guid.NewGuid();
        Action<FaultyFactory>? inject = null;
        Fixture? fixture = null;
        using var fx = fixture = Build(after =>
        {
            if (after == 0) { var act = inject; inject = null; act?.Invoke(fixture!.CursorFaults); }
            return after == 0 ? Page(5, Item(a, "ornek_a", 5)) : Page(after);
        });
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: seq);
        // Sayfa yanıtından sonraki ilk imleç bağlantısı = işaretin yazımı.
        inject = f => f.FailNextOpen(new SqliteException("disk I/O error", 10));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp,
            "işaretin yazım hatası turu düşürmez");

        Pulls(fx).Should().Equal(new long[] { 0, 5 }, "akış bu tur zaten baştan okundu");
        fx.Cursors.Get(InvoiceRewindMarker, Lisans).Should().BeNull("ön koşul: işaretin yazımı düştü");
        fx.Customers.GetById(a.ToString("N")).Should().NotBeNull();
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeTrue("akış bu tur baştan okundu: ilk tam yetişme sayılır");
        var warning = fx.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("geri sarması")).Which;
        warning.Exception.Should().BeOfType<SqliteException>("serinin ilk uyarısında yığın izi");
        warning.Message.Should().Contain("işareti yazılamadı (SqliteException, SQLite 10)")
            .And.Contain("akış bu tur zaten baştan okunuyor").And.NotContain("kayıtlı imleçten");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        (fx.Cursors.Get(InvoiceRewindMarker, Lisans)?.Seq).Should().Be(1, "işaret sonraki turda yazıldı");
    }

    [Fact]
    public async Task Durmadan_sonraki_ikinci_gecis_geri_sarmayi_yaparsa_tur_ilk_tam_yetisme_sayilir()
    {
        // F5D K3: U5'in ikinci geçişi geri sarma bayrağını YENİDEN hesaplar. İlk geçişte geri sarmanın yazımı düştü (geçiş kayıtlı
        // imleçten sürdü) ve akış gönderilmemiş kimlik sahibinde durdu; durmadan sonraki gönderim sahibi götürdü (filigran ilerledi).
        // İkinci geçişte işaret hâlâ bekliyor: geri sarma bu kez yazılır, akış 0'dan boş sayfaya okunur. Tur ilk tam yetişme sayılır;
        // ilk geçişin bayrağı ikinci geçişe taşınsaydı U14 beklemesi (MustWaitForFeed) bir tur daha boşuna sürerdi.
        var canonical = Guid.NewGuid();
        var holder = Guid.NewGuid();
        var pushes = 0;
        Action<FaultyFactory>? inject = null;
        Fixture? fixture = null;
        using var fx = fixture = Build(
            after =>
            {
                if (after == 5) { var act = inject; inject = null; act?.Invoke(fixture!.CursorFaults); }
                return after < 7 ? Page(7, Item(canonical, "ornek", 7)) : Page(after);
            },
            // Turun başındaki gönderim düşer → sahip gönderilmemiş kalır → akış durur (U5); durmadan sonraki gönderim sahibi götürür.
            sync: () => Interlocked.Increment(ref pushes) == 1
                ? throw new HttpRequestException("ağ yok")
                : $$"""{"synced":1,"retroactiveMatches":0,"redirects":[{"id":"{{holder}}","canonicalId":"{{canonical}}"}]}""");
        var local = LocalRow(fx, "Ornek", holder);
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 5);
        // İlk geçişin sayfa yanıtından sonraki ilk imleç bağlantısı = geri sarmanın yazımı.
        inject = f => f.FailNextOpen(new SqliteException("disk I/O error", 10));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Pulls(fx).Should().Equal(new long[] { 5, 5, 0, 7 },
            "ilk geçiş kayıtlı imleçten sürüp durdu; ikinci geçiş geri sardı ve akışı baştan boş sayfaya okudu");
        fx.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("geri sarması"),
            "ön koşul: ilk geçişte geri sarmanın yazımı düştü");
        pushes.Should().BeGreaterThanOrEqualTo(2, "ön koşul: durmadan sonraki gönderim sahibi götürdü");
        Exists(fx, local).Should().BeFalse("ön koşul: sahip asıl kayda taşındı");
        (fx.Cursors.Get(InvoiceRewindMarker, Lisans)?.Seq).Should().Be(1, "ikinci geçişte geri sarma yazıldı");
        fx.FeedCursor.Should().Be(7);
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeTrue("ikinci geçiş akışı baştan okudu: bayrak yeniden hesaplanır");
        fx.Tracker.LastCatchUpProgressAt.Should().BeNull("tam yetişme ilerlemeyi siler");
    }

    [Fact]
    public async Task Geri_sarma_yazim_hatasinin_yigin_izi_kendi_serisinde_bir_kez_isaret_yazilinca_seri_kapanir()
    {
        // F4D K2 (plan Görev 9 F4 kararı; sınıfın N-2 deseni): geri sarmanın yazım hatası art arda iki turda. Yığın izi yalnız serinin
        // ilk uyarısında; sonraki uyarı hata türünü (SQLite hatasında kodu da) yazar. Seri ortam hatası serisinden ayrıdır (CaughtUp
        // biten ilk tur onu kapatır, bunu kapatmaz) ve işaret yazılınca kapanır: sonraki yeni hata (burada öbür lisansın geri sarması)
        // yine yığın iziyle yazılır.
        Action<FaultyFactory>? inject = null;
        Fixture? fixture = null;
        using var fx = fixture = Build(after =>
        {
            if (after == 9) { var act = inject; inject = null; act?.Invoke(fixture!.CursorFaults); }
            return Page(after);
        });
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 9);
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans2, seq: 9);
        // Sayfa yanıtından sonraki ilk imleç bağlantısı = geri sarmanın tek işlemli yazımı (UpsertSeqPair: imleç ve işaret birlikte).
        void FailRewindWrite() => inject = f => f.FailNextOpen(new SqliteException("disk I/O error", 10));

        FailRewindWrite();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);   // seri başlar
        FailRewindWrite();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);   // seri sürer
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);   // işaret yazılır
        (fx.Cursors.Get(InvoiceRewindMarker, Lisans)?.Seq).Should().Be(1, "ön koşul: geri sarma tamamlandı");
        fx.License.CurrentLicenseKey = Lisans2;
        FailRewindWrite();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);   // yeni seri

        var warnings = fx.Log.Entries.Where(e => e.Message.Contains("geri sarması")).ToList();
        warnings.Should().HaveCount(3, "geri sarmanın yazımı üç turda düştü").And.OnlyContain(e => e.Level == LogLevel.Warning);
        warnings[0].Exception.Should().BeOfType<SqliteException>("serinin ilk hatasında yığın izi");
        warnings[1].Exception.Should().BeNull("aynı seride yığın izi yinelenmez");
        warnings[1].Message.Should().Contain("SqliteException, SQLite 10", "yığın izsiz uyarı hata türünü ve SQLite kodunu yazar");
        warnings[2].Exception.Should().BeOfType<SqliteException>("işaret yazılınca seri kapandı: yeni hata yine yığın iziyle");
    }

    [Fact]
    public async Task Gecici_asil_kayit_yerelde_acilmaz_yerel_kimlik_sahibine_tasinmaz()
    {
        var squatter = Guid.NewGuid();
        var lone = Guid.NewGuid();
        using var fx = Build(after => after == 0
            ? Page(6, Item(squatter, "ORNEK", 5) with { Phone = TestPhone.NewE164(), CreatedByShopper = true },
                      Item(lone, "baskasi", 6) with { FullName = "Beyan Ad", CreatedByShopper = true })
            : Page(after));
        var real = LocalRow(fx, "ornek");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, real).Should().BeTrue("kural 7: gerçek müşteri sahiplenenin kaydına taşınmaz");
        Exists(fx, squatter.ToString("N")).Should().BeFalse();
        Exists(fx, lone.ToString("N")).Should().BeFalse("yerelde kimlik sahibi olmasa da geçici satır açılmaz");
        fx.FeedCursor.Should().Be(6);
    }

    // ── tur düzeni, zehirli öğe, meşgul müşteri, kilit artığı ───────────

    [Fact]
    public async Task Her_tur_cekmeden_once_gonderir()
    {
        using var fx = Build(after => Page(after));
        LocalRow(fx, "ornek");

        await fx.Svc.PullOnceAsync(CancellationToken.None);

        var calls = fx.Http.Requests.Select(r => r.RequestUri!.AbsolutePath)
            .Where(p => !p.EndsWith("/me/licenses", StringComparison.Ordinal)).ToList();
        calls.First().Should().EndWith("/wpf-customers/sync", "gönderim çekmeden önce koşar");
        calls.Should().Contain(p => p.EndsWith("/wpf-customers/changes", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gonderimin_yerel_hatasi_turu_basarisiz_sayar_akisi_durdurmaz()
    {
        // C6 incelemesi: gönderim HTTP hatasında fırlatmaz ama yerel SQLite hatası (GetForPush)
        // çıkabilir. Hata turu başarısız sayar; akış yine uygulanır (KVKK silmeleri bir gönderim
        // hatasının arkasında beklemez) ve yetişme kaydı akışın kendisine bakar.
        var id = Guid.NewGuid();
        using var fx = Build(after => after == 0 ? Page(4, Item(id, "ornek", 4)) : Page(after));
        // Bozuk yerel satır: INTEGER kolonda metin — gönderim okuması (eşleme) her seferinde düşer.
        using (var scope = SyncApplyScope.Begin(fx.Db))
        {
            scope.Execute(@"INSERT INTO Customer (Id, Platform, Username, IdentityKey, FirstSeenAt, LastSeenAt)
                            VALUES (@id, 'tiktok', 'bozuk', 'bozuk', 'x', 1)", new { id = Guid.NewGuid().ToString("N") });
            scope.Commit();
        }

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        fx.Customers.GetById(id.ToString("N")).Should().NotBeNull("akış gönderim hatasına rağmen uygulandı");
        fx.FeedCursor.Should().Be(4);
        fx.Tracker.IsInitialCatchUpDone.Should().BeTrue("akış boş sayfaya kadar uygulandı");
        fx.Posts.Should().Be(0);
    }

    [Fact]
    public async Task Zehirli_oge_bes_turda_atlanir_kayit_kalir_sonraki_degisiklikte_silinir()
    {
        var poison = Guid.NewGuid();
        var ok = Guid.NewGuid();
        var phase = 1;
        using var fx = Build(after => (phase, after) switch
        {
            (1, 0) => Page(6, Item(poison, "zehir", 5), Item(ok, "saglam", 6)),
            (2, 6) => Page(9, Item(poison, "zehir", 9) with { Notes = "düzeldi" }),
            _ => Page(after),
        });
        using (var c = fx.Db.Open())
            c.Execute("CREATE TRIGGER zehir BEFORE INSERT ON Customer WHEN new.Username = 'zehir' BEGIN SELECT RAISE(ABORT, 'zehir'); END");

        for (var tour = 1; tour < CustomerChangesPullService.MaxAttemptsBeforeSkip; tour++)
        {
            (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed, $"tur {tour}");
            fx.FeedCursor.Should().Be(0, "atlamak sessiz veri kaybı olurdu — önce yeniden denenir");
        }
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, ok.ToString("N")).Should().BeTrue("zehirli öğe arkasındakileri sonsuza dek bekletmez");
        fx.FeedCursor.Should().Be(6);
        using (var c = fx.Db.Open())
            c.ExecuteScalar<long?>("SELECT SkippedAt FROM CustomerFeedFailure WHERE ItemId = @id", new { id = poison.ToString("N") })
                .Should().NotBeNull("kayıt kalır → durum satırında kalıcı uyarı (D2)");

        using (var c = fx.Db.Open()) c.Execute("DROP TRIGGER zehir");
        phase = 2;
        await fx.Svc.PullOnceAsync(CancellationToken.None);

        fx.Customers.GetById(poison.ToString("N"))!.Notes.Should().Be("düzeldi");
        using var conn = fx.Db.Open();
        conn.ExecuteScalar<int>("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(0,
            "aynı satırın sonraki değişikliği uygulandı — uyarı kalkar");
    }

    [Theory]
    [InlineData(5)]    // SQLITE_BUSY
    [InlineData(6)]    // SQLITE_LOCKED
    [InlineData(8)]    // SQLITE_READONLY
    [InlineData(10)]   // SQLITE_IOERR
    [InlineData(13)]   // SQLITE_FULL
    [InlineData(14)]   // SQLITE_CANTOPEN
    [InlineData(266)]  // SQLITE_IOERR_READ (genişletilmiş kod — birincil kod 10)
    public async Task Kilit_cekismesi_ve_ortam_hatalari_deneme_sayilmaz_tur_basarisiz_sonraki_tur_ayni_ogeden(int sqliteErrorCode)
    {
        // U10 + C7 incelemesi M-1: kilit çekişmesi ve yerel ortam hataları öğeye özgü değildir —
        // zehirli öğe sayacına yazılmaz (yoksa yoğun bir yayında beş çekişme ya da dolu bir disk
        // sağlam bir öğeyi atlatırdı).
        var id = Guid.NewGuid();
        Fixture? fixture = null;
        var contended = true;
        using var fx = fixture = Build(after =>
        {
            if (after == 0 && contended)
                // Sayfa yanıtından sonraki ilk depo bağlantısı = öğenin uygulama işlemi.
                fixture!.Faults.FailNextOpen(new SqliteException("database is locked", sqliteErrorCode));
            return FakeHttpMessageHandler.Json(200, after == 0 ? Page(4, Item(id, "ornek", 4)) : Page(after));
        });

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        fx.FeedCursor.Should().Be(0);
        Exists(fx, id.ToString("N")).Should().BeFalse();
        using (var c = fx.Db.Open())
            c.ExecuteScalar<int>("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(0, "çekişme deneme sayılmaz");

        contended = false;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        Exists(fx, id.ToString("N")).Should().BeTrue();
        fx.FeedCursor.Should().Be(4);
    }

    [Fact]
    public async Task Odeme_akisindaki_musteri_akisi_o_ogede_birakir_sonraki_turda_surer()
    {
        var canonical = Guid.NewGuid();
        var busy = new CustomerBusySet();
        using var fx = Build(after => after == 0 ? Page(7, Item(canonical, "ornek", 7)) : Page(after), busy: busy);
        var holder = LocalRow(fx, "Ornek");
        var lease = await busy.EnterAsync(holder);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);
        fx.FeedCursor.Should().Be(0);
        Exists(fx, holder).Should().BeTrue("ödeme akışı süren müşteri taşınmaz (U13)");
        fx.Tracker.IsInitialCatchUpDone.Should().BeFalse();
        fx.Pulls.Should().Be(1, "meşgul müşteri aynı turda yeniden denenmez");

        lease.Dispose();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        Exists(fx, holder).Should().BeFalse();
        fx.FeedCursor.Should().Be(7);
    }

    [Fact]
    public async Task Kalmis_kilit_satiri_her_turda_gonderimden_once_temizlenir()
    {
        // U15: kalmış kilit satırı bütün damgalamayı ve gönderimi sessizce kapatır; turun başındaki
        // gönderimin taşımaları da (SyncApplyScope ikinci kilit satırına çarpar) düşerdi.
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        using var fx = Build(after => Page(after),
            sync: () => $$"""{"synced":1,"retroactiveMatches":0,"redirects":[{"id":"{{copy}}","canonicalId":"{{canonical}}"}]}""");
        LocalRow(fx, "Ornek", canonical);
        var local = LocalRow(fx, "ornek", copy);
        using (var c = fx.Db.Open()) c.Execute("INSERT INTO SyncApplyGuard (Id) VALUES (1)");

        await fx.Svc.PullOnceAsync(CancellationToken.None);

        using var conn = fx.Db.Open();
        conn.ExecuteScalar<int>("SELECT COUNT(*) FROM SyncApplyGuard").Should().Be(0);
        Exists(fx, local).Should().BeFalse("gönderimin taşıması kilit artığına çarpmadı");
    }

    // ── imleç sıfırlama ─────────────────────────────────────────────────

    [Fact]
    public async Task CursorReset_akis_imlecini_sifirlar_gonderimi_geri_sarar_ve_devam_eder()
    {
        var a = Guid.NewGuid();
        using var fx = Build(after => after switch
        {
            999 => ResetPage(5, Item(a, "ornek_a", 5)),      // sunucu yedekten döndü
            _ => Page(after),
        });
        var earlier = LocalRow(fx, "daha_once_gonderilen");
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 999);
        fx.Cursors.Upsert(WpfCustomerProjectionSyncService.CursorName, Lisans, seq: MaxSyncSeq(fx));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        fx.Customers.GetById(a.ToString("N")).Should().NotBeNull("sıfırlanan sayfa da uygulanır");
        fx.FeedCursor.Should().Be(5);
        fx.Pushed.SelectMany(p => p.Customers).Should().Contain(i => i.Id == Guid.ParseExact(earlier, "N"),
            "yedekten dönen sunucuya önceden gönderilmiş satırlar da yeniden gider");
        fx.Push.Watermark(Lisans).Should().Be(MaxSyncSeq(fx));
    }

    [Fact]
    public async Task CursorReset_daha_once_gonderilmis_kimlik_sahibiyle_tek_turda_yakinsar()
    {
        // Geri sarılan gönderim filigranı (0) sahibi "gönderilmemiş" yapar → durma → gönderim sahibi
        // yeniden götürür → akış aynı turda baştan sürer ve taşır.
        var canonical = Guid.NewGuid();
        using var fx = Build(after => after switch
        {
            999 => ResetPage(5, Item(canonical, "ornek", 5)),
            0 => Page(5, Item(canonical, "ornek", 5)),
            _ => Page(after),
        });
        var holder = LocalRow(fx, "Ornek");
        await fx.Push.SyncOnceAsync(CancellationToken.None);   // sahip daha önce gönderilmiş
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 999);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, holder).Should().BeFalse();
        Exists(fx, canonical.ToString("N")).Should().BeTrue();
        fx.FeedCursor.Should().Be(5);
    }

    [Fact]
    public async Task Ertelenen_kopya_satiri_imleci_gecer_sonraki_gonderim_yonlendirmeyi_getirir()
    {
        // U5: akıştaki kopya satırının yerel kopyası gönderilmemişse durma gerekmez — o satırın
        // gönderimi yönlendirmeyi zaten döndürür (S7).
        var copy = Guid.NewGuid();
        var canonical = Guid.NewGuid();
        var posts = 0;
        using var fx = Build(
            after => FakeHttpMessageHandler.Json(200, after == 0 ? Page(4, Alias(copy, "ornek", canonical, 4)) : Page(after)),
            sync: () => Interlocked.Increment(ref posts) == 1
                ? FakeHttpMessageHandler.Empty(503)                   // turun başındaki gönderim düşer
                : FakeHttpMessageHandler.Json(200,
                    $$"""{"synced":2,"retroactiveMatches":0,"redirects":[{"id":"{{copy}}","canonicalId":"{{canonical}}"}]}"""));
        LocalRow(fx, "Ornek", canonical);
        var local = LocalRow(fx, "ornek", copy);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        fx.FeedCursor.Should().Be(4, "ertelenen kopya satırı akışı durdurmaz");
        Exists(fx, local).Should().BeTrue();

        await fx.Push.SyncOnceAsync(CancellationToken.None);

        Exists(fx, local).Should().BeFalse("gönderimin yanıtındaki yönlendirme taşıdı");
        Exists(fx, canonical.ToString("N")).Should().BeTrue();
    }

    // ── lisans değişimi (M-3, M-10) ─────────────────────────────────────

    [Fact]
    public async Task Lisans_degisince_yeni_lisansin_akisi_bastan_baslar()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using var fx = Build((license, after) => FakeHttpMessageHandler.Json(200, (license == LicenseId, after) switch
        {
            (true, 0) => Page(6, Item(a, "ornek_a", 6)),
            (false, 0) => Page(3, Item(b, "ornek_b", 3)),
            _ => Page(after),
        }));
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        fx.License.CurrentLicenseKey = Lisans2;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        AfterSeq(fx.Http.Requests.First(r => r.RequestUri!.AbsolutePath.EndsWith("/wpf-customers/changes") && LicenseOf(r) == LicenseId2))
            .Should().Be(0, "imleç lisansa bağlı — önceki lisansın imleci kullanılmaz");
        fx.Customers.GetById(b.ToString("N")).Should().NotBeNull();
        fx.Cursors.Get(CustomerChangesPullService.CursorName, Lisans2)!.Seq.Should().Be(3);
        fx.FeedCursor.Should().Be(6, "önceki lisansın imleci yerinde kalır");
    }

    [Fact]
    public async Task Lisans_degisince_onceki_lisansin_akis_hata_kayitlari_ve_takilma_durumu_silinir()
    {
        var poison = Guid.NewGuid();
        using var fx = Build((license, after) => FakeHttpMessageHandler.Json(200,
            license == LicenseId && after == 0 ? Page(5, Item(poison, "zehir", 5)) : Page(after)));
        using (var c = fx.Db.Open())
            c.Execute("CREATE TRIGGER zehir BEFORE INSERT ON Customer WHEN new.Username = 'zehir' BEGIN SELECT RAISE(ABORT, 'zehir'); END");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(1);

        fx.License.CurrentLicenseKey = Lisans2;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(0,
            "kayıtlar lisansa bağlı değil — önceki lisansın öğesi yeni lisansın durum satırında uyarı olarak kalmaz");
        fx.Tracker.BlockedOn.Should().BeNull();
    }

    [Fact]
    public async Task Lisans_degisince_yetisme_durumu_sifirlanir_yeni_lisans_kendi_akisini_bekler()
    {
        // Form oynatmasının işareti lisansa bağlı, yetişme süreç içi: yeni lisansın oynatması ÖNCEKİ
        // lisansın yetişmesiyle başlamamalı (C10 incelemesi).
        using var fx = Build((license, after) => license == LicenseId
            ? FakeHttpMessageHandler.Json(200, Page(after))
            : FakeHttpMessageHandler.Json(500, "{}"));
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeTrue();

        fx.License.CurrentLicenseKey = Lisans2;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        fx.Tracker.IsInitialCatchUpDone.Should().BeFalse("yeni lisansın akışı henüz yetişmedi");
        fx.Tracker.LastPullOkAt.Should().BeNull();
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans2).Should().BeFalse();
    }

    [Fact]
    public async Task Lisans_calisirken_ilk_kez_gorulunce_izleme_ve_gonderim_ilerlemesi_yeniden_baslar()
    {
        // N-3: deneme sürümünde saatlerce açık kalan uygulamaya giriş yapıldı. İzleme kuruluştan
        // ölçülseydi durum satırı yeni girişte "Çevrimdışı" / "Gönderilemiyor" gösterirdi.
        using var fx = Build(after => Page(after), license: false);
        fx.Tracker.RegisterPush("odeme");
        var started = fx.Tracker.TrackingSince;
        fx.Tracker.MarkPushOk("odeme", started);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.NoLicense);
        fx.Tracker.TrackingSince.Should().Be(started, "lisans yokken izleme başlamaz");

        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > started);
        var login = DateTimeOffset.UtcNow;
        fx.License.CurrentLicenseKey = Lisans;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        var s = fx.Tracker.Snapshot();
        s.TrackingSince.Should().BeOnOrAfter(login);
        s.PushOkAt!["odeme"].Should().BeNull("lisanssız dönemin gönderim ilerlemesi yeni izlemeyi anlatmaz");
        s.PushOkAt[WpfCustomerProjectionSyncService.PushStatusName].Should().BeOnOrAfter(login,
            "turun kendi gönderimi izleme başladıktan SONRA yazılır");
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeTrue();
    }

    [Fact]
    public async Task Cikis_sonrasi_ayni_lisansla_giriste_izleme_yeniden_baslar_yetisme_korunur()
    {
        // D3 incelemesi: çıkış (lisans yok) → aynı hesapla giriş. Aradaki lisanssız süre durum
        // satırında "Çevrimdışı"/"Gönderilemiyor" sayılmasın; yetişme bilgisi aynı lisansın — korunur.
        var feedFails = false;
        using var fx = Build(after => feedFails ? FakeHttpMessageHandler.Json(500, "{}") : FakeHttpMessageHandler.Json(200, Page(after)));
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        fx.Tracker.RegisterPush("odeme");
        var started = fx.Tracker.TrackingSince;
        fx.Tracker.MarkPushOk("odeme", DateTimeOffset.UtcNow);

        fx.License.CurrentLicenseKey = null;                       // çıkış
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.NoLicense);
        fx.Tracker.TrackingSince.Should().Be(started);

        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > started);
        var login = DateTimeOffset.UtcNow;
        fx.License.CurrentLicenseKey = Lisans;                     // aynı hesapla giriş
        feedFails = true;                                          // bu tur yetişemez
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        var restarted = fx.Tracker.TrackingSince;
        restarted.Should().BeOnOrAfter(login);
        fx.Tracker.Snapshot().PushOkAt!["odeme"].Should().BeNull();
        fx.Tracker.IsInitialCatchUpDoneFor(Lisans).Should().BeTrue("aynı lisansın yetişmesi silinmez");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);
        fx.Tracker.TrackingSince.Should().Be(restarted, "boşluksuz sonraki tur yeniden başlatmaz");
    }

    [Fact]
    public async Task Ilk_turda_izleme_yeniden_baslar_sonraki_turlarda_baslamaz_hata_kayitlari_kalir()
    {
        // N-3: açılışın ilk turu da "ilk görülme" — ama kalıcı uyarılar (U10) yeniden başlatmada
        // silinmez: yalnız lisans DEĞİŞİMİ siler (M-3).
        using var fx = Build(after => Page(after));
        using (var c = fx.Db.Open())
            c.Execute("INSERT INTO CustomerFeedFailure (ItemId, ChangeSeq, Attempts, LastError, FirstFailedAt, SkippedAt) " +
                      "VALUES (@id, 3, 5, 'x', 100, 200)", new { id = Guid.NewGuid().ToString("N") });
        fx.Tracker.RegisterPush("odeme");
        var started = fx.Tracker.TrackingSince;
        fx.Tracker.MarkPushOk("odeme", started);
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > started);
        var firstRound = DateTimeOffset.UtcNow;

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        var restarted = fx.Tracker.TrackingSince;
        restarted.Should().BeOnOrAfter(firstRound);
        fx.Tracker.Snapshot().PushOkAt!["odeme"].Should().BeNull();

        var later = DateTimeOffset.UtcNow;
        fx.Tracker.MarkPushOk("odeme", later);
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        fx.Tracker.TrackingSince.Should().Be(restarted, "aynı lisansın sonraki turu izlemeyi yeniden başlatmaz");
        fx.Tracker.Snapshot().PushOkAt!["odeme"].Should().Be(later);
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(1,
            "atlanan öğe kaydı süreçler arası kalıcı uyarıdır — ilk görülme onu silmez");
    }

    // ── takılan öğe: KVKK silmeleri beklemez, uzun takılma görünür (I-1) ─

    [Fact]
    public async Task Takilan_sayfanin_ilerisindeki_KVKK_silmeleri_yine_uygulanir_imlec_ilerlemez()
    {
        var canonical = Guid.NewGuid();
        var other = Guid.NewGuid();
        var purged = Guid.NewGuid();
        var busy = new CustomerBusySet();
        using var fx = Build(after => after == 0
            ? Page(9, Item(canonical, "ornek", 5), Item(other, "baska", 7), Item(purged, "silinecek", 9) with { PurgedAt = T1 })
            : Page(after), busy: busy);
        var holder = LocalRow(fx, "Ornek");
        var victim = LocalRow(fx, "silinecek");
        using var lease = await busy.EnterAsync(holder);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);

        fx.Customers.GetById(victim)!.DisplayName.Should().Be("[Silindi]",
            "ilgisiz kişinin KVKK silmesi takılan öğeyi beklemez");
        Exists(fx, other.ToString("N")).Should().BeFalse("silme dışındaki öğeler sıralarını bekler");
        fx.FeedCursor.Should().Be(0, "imleç takılan öğede kalır");
        fx.Log.Entries.Should().ContainSingle(e => e.Message.Contains("KVKK silme: 1"));
    }

    [Fact]
    public async Task Erken_uygulanan_silme_takilan_eski_kayitla_geri_acilmaz()
    {
        // Silme işlemlerinin sıradan bağımsızlığı: k'de X kimliğinin asıl kaydı (takılı), k+2'de aynı
        // kimliğe düşen bir silme. Silme erken uygulanır; takılma çözülünce k'deki kayıt sonradan
        // uygulanır — kişiyi geri açmamalı. Sunucu bu sayfayı üretemez (filtreli tekil indeks bir
        // kimliğe tek asıl kayıt bırakır, PR-2); test yalnız erken silmenin sonradan gelen yazımla
        // bozulmadığını sınar.
        var canonical = Guid.NewGuid();
        var other = Guid.NewGuid();
        var purgedRecord = Guid.NewGuid();
        var phone = TestPhone.NewE164();
        var busy = new CustomerBusySet();
        using var fx = Build(after => after == 0
            ? Page(9,
                Item(canonical, "ornek", 5) with { FullName = "Örnek Müşteri", FullNameChangedAt = T1, Phone = phone, PhoneChangedAt = T1 },
                Item(other, "baska", 7),
                Item(purgedRecord, "ORNEK", 9) with { PurgedAt = T1 })
            : Page(after), busy: busy);
        var holder = LocalRow(fx, "Ornek");
        var lease = await busy.EnterAsync(holder);

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);
        fx.Customers.GetById(holder)!.DisplayName.Should().Be("[Silindi]", "silme takılmayı beklemeden uygulandı");
        lease.Dispose();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        using var conn = fx.Db.Open();
        var row = conn.QuerySingle<(string? FullName, string? Phone, string? DisplayName, long? PurgedAt)>(
            "SELECT FullName, Phone, DisplayName, PurgedAt FROM Customer WHERE Id = @id", new { id = canonical.ToString("N") });
        row.PurgedAt.Should().NotBeNull("mezar taşı sonradan eklenen asıl kaydı da boş doğurur");
        row.FullName.Should().BeNull();
        row.Phone.Should().BeNull();
        row.DisplayName.Should().Be("[Silindi]");
        fx.FeedCursor.Should().Be(9);
    }

    [Fact]
    public async Task Uzun_sure_takilan_oge_esikte_bir_kez_uyarilir_izleyicide_gorunur_uygulaninca_kalkar()
    {
        var canonical = Guid.NewGuid();
        var busy = new CustomerBusySet();
        using var fx = Build(after => after == 0 ? Page(7, Item(canonical, "ornek", 7)) : Page(after), busy: busy);
        var holder = LocalRow(fx, "Ornek");
        var lease = await busy.EnterAsync(holder);
        var id = canonical.ToString("N");
        var threshold = CustomerChangesPullService.BlockedRoundsBeforeWarning;
        int Warnings() => fx.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(id));

        for (var round = 1; round < threshold; round++)
        {
            (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);
            fx.Tracker.BlockedOn.Should().BeNull($"tur {round}: eşiğin altında");
        }
        fx.Log.Entries.Should().NotContain(e => e.Level >= LogLevel.Information, "eşiğin altındaki takılma sessiz (Debug)");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);
        Warnings().Should().Be(1);
        fx.Tracker.BlockedOn.Should().NotBeNull();
        fx.Tracker.BlockedOn!.ItemId.Should().Be(id);
        fx.Tracker.BlockedOn.Reason.Should().Be(SyncBlockReason.Busy);
        fx.Tracker.BlockedOn.Since.Should().BeOnOrBefore(DateTimeOffset.UtcNow);
        fx.Tracker.BlockedOn.LastSeenAt.Should().BeOnOrAfter(fx.Tracker.BlockedOn.Since);
        var atThreshold = fx.Tracker.BlockedOn;

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);
        Warnings().Should().Be(1, "tek uyarı — her turda yinelenmez");
        fx.Tracker.BlockedOn.Should().NotBeSameAs(atThreshold,
            "I-2: takılma her turda tazelenir — tazelenmeyen takılma durum satırında çevrimdışını gizlemez");
        fx.Tracker.BlockedOn!.LastSeenAt.Should().BeOnOrAfter(atThreshold.LastSeenAt);
        fx.Tracker.BlockedOn.Since.Should().Be(atThreshold.Since, "aynı takılma");

        lease.Dispose();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        fx.Tracker.BlockedOn.Should().BeNull("öğe uygulandı");
    }

    // ── öğeye özgü olmayan hatalar (M-1), günlük (M-2, M-4, M-8) ────────

    [Fact]
    public async Task Tur_ortasinda_sizan_kilit_satiri_deneme_sayilmaz_temizlenip_oge_uygulanir()
    {
        var a = Guid.NewGuid();
        Fixture? fixture = null;
        var leaked = false;
        using var fx = fixture = Build(after =>
        {
            if (!leaked)
            {
                // Başka bir yolun tur başındaki temizlikten SONRA sızdırdığı kilit satırı.
                leaked = true;
                using var c = fixture!.Db.Open();
                c.Execute("INSERT INTO SyncApplyGuard (Id) VALUES (1)");
            }
            return after == 0 ? Page(4, Item(a, "ornek", 4)) : Page(after);
        });

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, a.ToString("N")).Should().BeTrue();
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(0, "öğeye özgü değil — deneme sayılmaz");
        fx.Count("SELECT COUNT(*) FROM SyncApplyGuard").Should().Be(0);
        fx.Log.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("SyncApplyGuard"));
    }

    [Fact]
    public async Task Kalmis_satiri_bulunamayan_kilit_cakismasi_silindi_demez_oge_yeniden_denenir()
    {
        // N-3: genişletilmiş kod (SQLITE_CONSTRAINT_PRIMARYKEY 1555) da tanınır; temizlik 0 satır
        // sildiyse günlük "silindi" demez.
        var a = Guid.NewGuid();
        Fixture? fixture = null;
        var injected = false;
        using var fx = fixture = Build(after =>
        {
            if (after == 0 && !injected)
            {
                injected = true;
                fixture!.Faults.FailNextOpen(new SqliteException("UNIQUE constraint failed: SyncApplyGuard.Id", 1555));
            }
            return FakeHttpMessageHandler.Json(200, after == 0 ? Page(4, Item(a, "ornek", 4)) : Page(after));
        });

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        Exists(fx, a.ToString("N")).Should().BeTrue();
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(0);
        var error = fx.Log.Entries.Single(e => e.Level == LogLevel.Error);
        error.Message.Should().Contain("bulunamadı").And.NotContain("silindi");
    }

    [Fact]
    public async Task Ogeye_ozgu_bozulma_hatasi_deneme_sayilir_sinirda_atlanir_arkasi_uygulanir()
    {
        // N-1: SQLITE_CORRUPT çoğu zaman öğeye özgüdür (ör. FTS5 dış içerik dizini YALNIZ bu satır için
        // tutarsız → CORRUPT_VTAB 267). Geçici sayılsaydı akış kayıtsız, takılma durumu ve ileri silme
        // olmadan sonsuza dek dururdu.
        var broken = Guid.NewGuid();
        var other = Guid.NewGuid();
        var purged = Guid.NewGuid();
        Fixture? fixture = null;
        using var fx = fixture = Build(after =>
        {
            if (after == 0)
                fixture!.Faults.FailNextOpen(new SqliteException("database disk image is malformed", 267));
            return FakeHttpMessageHandler.Json(200, after == 0
                ? Page(8, Item(broken, "bozuk", 4), Item(other, "saglam", 6), Item(purged, "silinecek", 8) with { PurgedAt = T1 })
                : Page(after));
        });
        var victim = LocalRow(fx, "silinecek");

        for (var round = 1; round < CustomerChangesPullService.MaxAttemptsBeforeSkip; round++)
        {
            (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed, $"tur {round}");
            fx.FeedCursor.Should().Be(0);
        }
        fx.Count("SELECT Attempts FROM CustomerFeedFailure WHERE ItemId = @id", new { id = broken.ToString("N") })
            .Should().Be(CustomerChangesPullService.MaxAttemptsBeforeSkip - 1, "bozulma deneme sayılır (U10)");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure WHERE ItemId = @id AND SkippedAt IS NOT NULL",
            new { id = broken.ToString("N") }).Should().Be(1, "kayıt kalır → durum satırında kalıcı uyarı (D2)");
        Exists(fx, other.ToString("N")).Should().BeTrue();
        fx.Customers.GetById(victim)!.DisplayName.Should().Be("[Silindi]");
        fx.FeedCursor.Should().Be(8);
        fx.Log.Entries.Should().Contain(e => e.Level == LogLevel.Error
                                             && e.Message.Contains("integrity_check") && e.Message.Contains("'rebuild'"));
        fx.Log.Entries.Where(e => e.Level == LogLevel.Error && e.Message.Contains("SQLITE_CORRUPT"))
            .Select(e => e.Exception is not null).Should().Equal(new[] { true, false, false, false },
                "yığın izi yalnız ilk denemede (M-2)");
    }

    [Fact]
    public async Task Ortam_hatasi_serisinde_yigin_izi_bir_kez_basarili_turdan_sonra_yeniden()
    {
        // N-2: disk dolu gibi bir ortam hatası her 30 sn'de bir yığın izi yazmaz.
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var phase = 1;
        Fixture? fixture = null;
        using var fx = fixture = Build(after =>
        {
            if ((phase == 1 && after == 0) || (phase == 3 && after == 4))
                fixture!.Faults.FailNextOpen(new SqliteException("database or disk is full", 13));
            return FakeHttpMessageHandler.Json(200, (phase, after) switch
            {
                (1 or 2, 0) => Page(4, Item(a, "ornek_a", 4)),
                (3, 4) => Page(8, Item(b, "ornek_b", 8)),
                _ => Page(after),
            });
        });

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);
        phase = 2;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        phase = 3;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        fx.Log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Exception is not null)
            .Should().Equal(new[] { true, false, true });
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(0);
    }

    [Fact]
    public async Task Kilit_yeniden_girisi_programlama_hatasidir_deneme_sayilmaz_bir_kez_hata_yazilir()
    {
        var a = Guid.NewGuid();
        Fixture? fixture = null;
        var inject = true;
        using var fx = fixture = Build(after =>
        {
            if (after == 0 && inject)
                fixture!.Faults.FailNextOpen(new CustomerBusySetReentrancyException("enjekte yeniden giriş"));
            return FakeHttpMessageHandler.Json(200, after == 0 ? Page(4, Item(a, "ornek", 4)) : Page(after));
        });

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(0);
        fx.Log.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(1);

        inject = false;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        Exists(fx, a.ToString("N")).Should().BeTrue();
    }

    [Fact]
    public async Task Ayni_ogenin_tekrarlanan_hatasi_yigin_izi_olmadan_tek_satir()
    {
        var poison = Guid.NewGuid();
        using var fx = Build(after => after == 0 ? Page(5, Item(poison, "zehir", 5)) : Page(after));
        using (var c = fx.Db.Open())
            c.Execute("CREATE TRIGGER zehir BEFORE INSERT ON Customer WHEN new.Username = 'zehir' BEGIN SELECT RAISE(ABORT, 'zehir'); END");

        await fx.Svc.PullOnceAsync(CancellationToken.None);
        await fx.Svc.PullOnceAsync(CancellationToken.None);

        fx.Log.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains(poison.ToString("N")))
            .Select(e => e.Exception is not null)
            .Should().Equal(new[] { true, false }, "yığın izi yalnız (Id, ChangeSeq) çiftinin ilk hatasında");
    }

    [Fact]
    public async Task CursorReset_tekrarinda_uygulanmis_silmeler_yeniden_gunluge_yazilmaz()
    {
        var known = Guid.NewGuid();
        var unseen = Guid.NewGuid();
        WpfCustomerChangeItem[] Items() =>
        [
            Item(known, "silinen", 3) with { PurgedAt = T1 },
            Item(unseen, "hic_gorulmemis", 4) with { PurgedAt = T1 },
        ];
        using var fx = Build(after => after switch
        {
            0 => Page(4, Items()),
            999 => ResetPage(4, Items()),
            _ => Page(after),
        });
        LocalRow(fx, "silinen");

        await fx.Svc.PullOnceAsync(CancellationToken.None);
        fx.Log.Entries.Should().ContainSingle(e => e.Message.Contains("KVKK silme: 2"),
            "satır boşaltıldı + yerelde olmayan kişi için yeni mezar taşı");

        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 999);
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        fx.Log.Entries.Count(e => e.Message.Contains("KVKK silme")).Should().Be(1,
            "yeniden oynatılan silmeler yeni bir şey yapmadı — sahaya inme kanıtı yinelenmez");
    }

    [Fact]
    public async Task Cevrimdisiyken_yigin_izi_yalniz_ilk_hatada_sunucuya_ulasinca_sifirlanir()
    {
        var offline = true;
        using var fx = Build(after => offline ? throw new HttpRequestException("ağ yok") : Page(after));

        await fx.Svc.PullOnceAsync(CancellationToken.None);
        await fx.Svc.PullOnceAsync(CancellationToken.None);
        offline = false;
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        offline = true;
        await fx.Svc.PullOnceAsync(CancellationToken.None);

        fx.Log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Exception is not null)
            .Should().Equal(new[] { true, false, true });
    }

    // ── iptal, sayfa sınırı (M-6, M-7) ──────────────────────────────────

    [Fact]
    public async Task Iptal_edilince_imlec_son_uygulanan_ogede_kaydedilir()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using var cts = new CancellationTokenSource();
        Fixture? fixture = null;
        using var fx = fixture = Build(after =>
        {
            // Sayfa yanıtından sonraki ilk depo bağlantısı = ilk öğenin uygulaması: öğe uygulanır,
            // iptal ikinci öğeden önce görülür.
            if (after == 0) fixture!.Faults.OnNextOpen(cts.Cancel);
            return FakeHttpMessageHandler.Json(200,
                after == 0 ? Page(5, Item(a, "ornek_a", 3), Item(b, "ornek_b", 5)) : Page(after));
        });

        var act = () => fx.Svc.PullOnceAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Exists(fx, a.ToString("N")).Should().BeTrue();
        Exists(fx, b.ToString("N")).Should().BeFalse();
        fx.FeedCursor.Should().Be(3, "uygulanan öğe yeniden istenmesin");
    }

    [Fact]
    public async Task Tur_basina_sayfa_siniri_kalan_sonraki_turda_surer()
    {
        var max = CustomerChangesPullService.MaxPagesPerRound;
        using var fx = Build(after => after <= max
            ? Page(after + 1, Item(Guid.NewGuid(), $"ornek_{after}", after + 1))
            : Page(after));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.MorePending);
        fx.Pulls.Should().Be(max);
        fx.FeedCursor.Should().Be(max);
        fx.Tracker.IsInitialCatchUpDone.Should().BeFalse("sayfa sınırı yetişme sayılmaz");
        fx.Tracker.LastCatchUpProgressAt.Should().NotBeNull(
            "D2: sayfa sınırına takılan bilgisayar 'yetişiyor' görünür, çevrimdışı değil");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        fx.FeedCursor.Should().Be(max + 1);
        fx.Tracker.IsInitialCatchUpDone.Should().BeTrue();
        fx.Tracker.LastCatchUpProgressAt.Should().BeNull();
    }

    [Fact]
    public async Task Sayfa_uygulanip_hiz_sinirina_takilan_tur_yetisme_ilerlemesi_sayilir()
    {
        // M-2: tur başarısız bitti ama akış ilerledi — bilgisayar yetişiyor, çevrimdışı değil.
        using var fx = Build((_, after) => after == 0
            ? FakeHttpMessageHandler.Json(200, Page(5, Item(Guid.NewGuid(), "ornek", 5)))
            : FakeHttpMessageHandler.Json(429, "{}"));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        fx.FeedCursor.Should().Be(5);
        fx.Tracker.LastCatchUpProgressAt.Should().NotBeNull("akış bu turda ilerledi");
        fx.Tracker.IsInitialCatchUpDone.Should().BeFalse();
    }

    [Fact]
    public async Task Akistan_once_uzun_resend_basarili_partiler_cevrimdisi_degil_guncelleniyor_gosterir()
    {
        // Son inceleme M-1: ilk kurulumun biçim-2 TAM gönderimi akışın ilk sayfasından ÖNCE koşar
        // (yukarıdaki TryPushAsync çağrısı). Binlerce yerel müşteri varsa bu resend üç dakikayı
        // geçebilir; akış bu turda hız sınırına (429) çarpıp hiç ilerlemese ve kendi M-2 yolunu
        // tetiklemese de, gönderimin GERÇEK partileri yetişme ilerlemesi saymalı — durum satırı
        // bayat TrackingSince'e rağmen "Çevrimdışı" değil "Güncelleniyor…" göstermeli (sunucuya
        // gerçekten ulaşılıyor).
        const int localRows = 700; // BatchSize (500) → iki parti
        using var fx = Build(_ => FakeHttpMessageHandler.Empty(429)); // akış bu turda hiç ilerlemez
        for (var i = 1; i <= localRows; i++) LocalRow(fx, $"resend_{i}");

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        fx.Posts.Should().Be(2, "700 yerel satır iki partiye bölünür, ikisi de akıştan ÖNCE gider");
        fx.Tracker.IsInitialCatchUpDone.Should().BeFalse("akış bu turda hiç ilerlemedi");
        var snapshot = fx.Tracker.Snapshot();
        snapshot.LastCatchUpProgressAt.Should().NotBeNull(
            "akıştan önceki resend'in gerçek partileri gitti — bağlantı var, yetişme sayılır");

        var now = DateTimeOffset.UtcNow;
        SyncStatusFormatter.Format(0, snapshot with { TrackingSince = now.AddMinutes(-10) }, now)
            .Should().BeEquivalentTo(new { Text = "Güncelleniyor…", Healthy = false },
                "resend sürerken durum satırı 'Çevrimdışı' göstermemeli");
    }

    [Fact]
    public async Task Gonderim_hep_duserken_cekme_basarili_durum_satiri_gonderilemiyor_der()
    {
        // I-3: akış her turda boş sayfaya yetişiyor, gönderim her turda 500 — "Gönderiliyor (1)"
        // sağlıklı görünürdü; satır diğer bilgisayarlara hiç ulaşmıyor.
        using var fx = Build(after => FakeHttpMessageHandler.Json(200, Page(after)),
            sync: () => FakeHttpMessageHandler.Json(500, "{}"));
        LocalRow(fx, "ornek_musteri");

        for (var round = 0; round < 3; round++)
            (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);

        var s = fx.Tracker.Snapshot();
        s.LastPullOkAt.Should().NotBeNull();
        s.PushOkAt![WpfCustomerProjectionSyncService.PushStatusName].Should().BeNull();
        var pending = new SyncPendingCounter(new SyncOutboxRepository(fx.Db), fx.Cursors, fx.License).Count();
        pending.Should().Be(1);

        // Üç dakikadan sonra (izleme 10 dk önce başlamış; çekme hâlâ taze):
        var now = s.LastPullOkAt!.Value;
        SyncStatusFormatter.Format(pending, s with { TrackingSince = now.AddMinutes(-10) }, now)
            .Should().BeEquivalentTo(new { Text = "Gönderilemiyor — 1 değişiklik bekliyor", Healthy = false });
    }

    [Fact]
    public async Task Ilerlemeyen_basarisiz_tur_yetisme_ilerlemesi_yazmaz()
    {
        using var fx = Build((_, _) => FakeHttpMessageHandler.Json(500, "{}"));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed);

        fx.Tracker.LastCatchUpProgressAt.Should().BeNull("imleç yerinde — yetişme yok, çevrimdışı sayacı işler");
    }

    // ── D5b: tam yeniden eşitleme (destek eylemi) ────────────────────────

    [Fact]
    public async Task Tam_yeniden_esitleme_imlecleri_sifirlar_atlanan_ogeyi_yeniden_uygular()
    {
        var poison = Guid.NewGuid();
        var ok = Guid.NewGuid();
        using var fx = Build(after => after == 0 ? Page(6, Item(poison, "zehir", 5), Item(ok, "saglam", 6)) : Page(after));
        using (var c = fx.Db.Open())
            c.Execute("CREATE TRIGGER zehir BEFORE INSERT ON Customer WHEN new.Username = 'zehir' BEGIN SELECT RAISE(ABORT, 'zehir'); END");
        for (var tour = 1; tour <= CustomerChangesPullService.MaxAttemptsBeforeSkip; tour++)
            await fx.Svc.PullOnceAsync(CancellationToken.None);
        Exists(fx, poison.ToString("N")).Should().BeFalse("beşinci turda atlandı (U10)");
        fx.FeedCursor.Should().Be(6);
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure WHERE SkippedAt IS NOT NULL").Should().Be(1);

        // Form imleci ve oynatma işareti (U14) sıfırlanmaz: bilgisayar damgalı kipte kalır.
        fx.Cursors.Upsert("intake-form-in", Lisans, seq: 42);
        fx.Cursors.Upsert("intake-form-replay", Lisans, seq: 2);

        using (var c = fx.Db.Open()) c.Execute("DROP TRIGGER zehir");     // hatanın nedeni giderildi
        var posts = fx.Posts;

        (await fx.Svc.RequestFullResyncAsync(CancellationToken.None)).Should().BeTrue();

        fx.FeedCursor.Should().Be(0);
        fx.Push.Watermark(Lisans).Should().Be(0);
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(0,
            "C7 incelemesi: hata kayıtları silinir — uygulama kapalıyken lisans değiştiyse kalan eski kayıtlar dahil");
        fx.Cursors.Get("intake-form-in", Lisans)!.Seq.Should().Be(42);
        fx.Cursors.Get("intake-form-replay", Lisans)!.Seq.Should().Be(2);
        fx.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning
            && e.Message.StartsWith("Destek: müşteri senkronu baştan alınıyor", StringComparison.Ordinal));

        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        Exists(fx, poison.ToString("N")).Should().BeTrue("akış baştan uygulandı — atlanan öğe de");
        fx.Posts.Should().BeGreaterThan(posts, "bütün müşteriler yeniden gönderildi");
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(0, "uygulanan öğenin uyarısı geri gelmez");
    }

    [Fact]
    public async Task Tam_yeniden_esitlemeden_sonra_hala_uygulanamayan_oge_bes_turda_yeniden_atlanir()
    {
        // Hata kayıtları silindiği için deneme sayımı baştan başlar (C7 incelemesi kararı): öğe ilk
        // denemede değil beşinci turda yeniden atlanır, arkasındaki akış o sürede bekler, sonra imleç
        // öğenin ötesine geçer ve kalıcı uyarı geri gelir.
        var poison = Guid.NewGuid();
        var ok = Guid.NewGuid();
        using var fx = Build(after => after == 0 ? Page(6, Item(poison, "zehir", 5), Item(ok, "saglam", 6)) : Page(after));
        using (var c = fx.Db.Open())
            c.Execute("CREATE TRIGGER zehir BEFORE INSERT ON Customer WHEN new.Username = 'zehir' BEGIN SELECT RAISE(ABORT, 'zehir'); END");
        for (var tour = 1; tour <= CustomerChangesPullService.MaxAttemptsBeforeSkip; tour++)
            await fx.Svc.PullOnceAsync(CancellationToken.None);
        fx.FeedCursor.Should().Be(6);

        (await fx.Svc.RequestFullResyncAsync(CancellationToken.None)).Should().BeTrue();

        for (var tour = 1; tour < CustomerChangesPullService.MaxAttemptsBeforeSkip; tour++)
        {
            (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Failed, $"tur {tour}");
            fx.FeedCursor.Should().Be(0, "deneme sayımı baştan — öğe henüz atlanmaz");
        }
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
        fx.FeedCursor.Should().Be(6, "beşinci turda atlandı, imleç öğenin ötesinde");
        Exists(fx, poison.ToString("N")).Should().BeFalse();
        Exists(fx, ok.ToString("N")).Should().BeTrue();
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure WHERE SkippedAt IS NOT NULL").Should().Be(1,
            "kalıcı uyarı geri gelir");
    }

    [Fact]
    public async Task Tam_yeniden_esitleme_lisans_yoksa_hicbir_seyi_sifirlamaz()
    {
        using var fx = Build(after => Page(after), license: false);
        fx.Cursors.Upsert(CustomerChangesPullService.CursorName, Lisans, seq: 7);
        using (var c = fx.Db.Open())
            c.Execute("INSERT INTO CustomerFeedFailure (ItemId, ChangeSeq, Attempts, LastError, FirstFailedAt, SkippedAt) " +
                      "VALUES (@id, 3, 5, 'x', 100, 200)", new { id = Guid.NewGuid().ToString("N") });

        (await fx.Svc.RequestFullResyncAsync(CancellationToken.None)).Should().BeFalse();

        fx.FeedCursor.Should().Be(7);
        fx.Count("SELECT COUNT(*) FROM CustomerFeedFailure").Should().Be(1);
    }

    [Fact]
    public async Task Tam_yeniden_esitleme_takilma_durumunu_temizler()
    {
        // Takılma durumu yalnız bellekte (C7 incelemesi): sıfırlamadan sonra "bekliyor" satırı eski
        // imlecin öğesini anlatmaz. Öğe hâlâ takılıysa sonraki turlar eşikten yeniden kurar.
        var canonical = Guid.NewGuid();
        var busy = new CustomerBusySet();
        using var fx = Build(after => after == 0 ? Page(7, Item(canonical, "ornek", 7)) : Page(after), busy: busy);
        var holder = LocalRow(fx, "Ornek");
        using var lease = await busy.EnterAsync(holder);
        for (var round = 1; round <= CustomerChangesPullService.BlockedRoundsBeforeWarning; round++)
            (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);
        fx.Tracker.BlockedOn.Should().NotBeNull();

        (await fx.Svc.RequestFullResyncAsync(CancellationToken.None)).Should().BeTrue();

        fx.Tracker.BlockedOn.Should().BeNull();
        (await fx.Svc.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.Busy);
        fx.Tracker.BlockedOn.Should().BeNull("takılma sayımı baştan — eşiğin altında");
    }

    [Fact]
    public async Task Tam_yeniden_esitleme_suren_turu_bekler_turun_imlec_yazimi_sifirlamayi_ezmez()
    {
        // Tur kilidi: zamanlayıcının turu sayfa sonunda imleci yazar — sıfırlama turun ortasına
        // girseydi o yazım sıfırlamayı ezerdi (akış baştan uygulanmaz, atlanan öğe geri gelmezdi).
        var a = Guid.NewGuid();
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var first = 0;
        using var fx = Build(after =>
        {
            if (after == 0 && Interlocked.Increment(ref first) == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
            return after == 0 ? Page(6, Item(a, "ornek_a", 6)) : Page(after);
        });

        var tour = Task.Run(() => fx.Svc.PullOnceAsync(CancellationToken.None));
        Task<bool>? resync = null;
        try
        {
            entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("tur akış sayfasını istedi");
            resync = Task.Run(() => fx.Svc.RequestFullResyncAsync(CancellationToken.None));
            await Task.Delay(200);
            resync.IsCompleted.Should().BeFalse("süren tur bitmeden imleçler sıfırlanmaz");
        }
        finally
        {
            release.Set();
        }

        (await tour.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(CustomerPullOutcome.CaughtUp);
        (await resync!.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        fx.FeedCursor.Should().Be(0, "sıfırlama turun imleç yazımından SONRA");
        fx.Push.Watermark(Lisans).Should().Be(0);
    }

    // ── arka plan işi (M-10) ────────────────────────────────────────────

    [Fact]
    public async Task Arka_plan_isi_acilista_ritmi_beklemeden_bir_tur_kosar()
    {
        var firstRound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fx = Build(after => Page(after), licenseProvider: new CallbackLicenseProvider(() =>
        {
            firstRound.TrySetResult();
            return null;
        }));
        using var hosted = new CustomerChangesPullHostedService(
            fx.Svc, NullLogger<CustomerChangesPullHostedService>.Instance, TimeSpan.FromHours(1));

        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await firstRound.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Arka_plan_isi_turun_hatasindan_sonra_dongu_surer()
    {
        var calls = 0;
        var secondRound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fx = Build(after => Page(after), licenseProvider: new CallbackLicenseProvider(() =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("enjekte tur hatası");
            secondRound.TrySetResult();
            return null;
        }));
        using var hosted = new CustomerChangesPullHostedService(
            fx.Svc, NullLogger<CustomerChangesPullHostedService>.Instance, TimeSpan.FromMilliseconds(10));

        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await secondRound.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
        hosted.ExecuteTask!.IsFaulted.Should().BeFalse();
    }
}
