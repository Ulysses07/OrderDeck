using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Services.Sync;

public class StockSyncServiceTests
{
    // FakeLicenseProvider / RecordingLogger kalıpları
    // CatalogSyncServiceTests ve CustomerChangesPullServiceTests içinde
    // private nested class olarak tanımlı; burada da aynı şekilde tanımlıyoruz.

    private sealed class FakeLicenseProvider : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey { get; set; }

        public FakeLicenseProvider(string? key) => CurrentLicenseKey = key;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get { lock (_entries) return _entries.ToList(); }
        }

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static StockSyncService Build(
        InMemorySqlite db,
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        StockBalanceProvider provider,
        string? licenseKey = "LDK-TEST")
    {
        var http = new HttpClient(new FakeHttpMessageHandler(responder))
        { BaseAddress = new Uri("https://test.local") };
        var api = new LicenseApiClient(http, new LicenseTokenStore());
        return new StockSyncService(
            api, new StockBalanceRepository(db), provider,
            new FakeLicenseProvider(licenseKey), new FakeClock(),
            new RecordingLogger<StockSyncService>());
    }

    private const string LicenseId = "44444444-4444-4444-4444-444444444444";

    private static int _pageCursor;

    private static HttpResponseMessage Route(
        HttpRequestMessage req, params string[] stockPages)
    {
        var path = req.RequestUri!.PathAndQuery;
        if (path.Contains("/me/licenses"))
            return FakeHttpMessageHandler.Json(200,
                $$"""[{"id":"{{LicenseId}}","licenseKey":"LDK-TEST"}]""");

        // Sayfa sırası çağrı sırasına göre; testler tek veya iki sayfa veriyor.
        var index = Math.Min(_pageCursor++, stockPages.Length - 1);
        return FakeHttpMessageHandler.Json(200, stockPages[index]);
    }

    [Fact]
    public async Task Writes_balances_and_advances_cursor()
    {
        _pageCursor = 0;
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new StockBalanceRepository(db);
        var provider = new StockBalanceProvider(repo, new LabelRepository(db));

        const string page = """
            {"balances":[{"productId":"11111111-1111-1111-1111-111111111111",
                          "productVariantId":null,"quantity":5}],
             "cursorCreatedAt":"2026-08-15T10:00:00+00:00",
             "cursorId":"33333333-3333-3333-3333-333333333333",
             "hasMore":false}
            """;
        var svc = Build(db, req => Route(req, page), provider);
        var fired = 0;
        provider.BalancesChanged += (_, __) => fired++;

        var written = await svc.SyncOnceAsync(CancellationToken.None);

        written.Should().Be(1);
        fired.Should().Be(1);
        repo.GetForProduct("11111111111111111111111111111111")
            .Should().ContainSingle().Which.Quantity.Should().Be(5);
        repo.GetCursor().Id.Should().Be(Guid.Parse("33333333-3333-3333-3333-333333333333"));
    }

    [Fact]
    public async Task Follows_hasMore_across_pages()
    {
        _pageCursor = 0;
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new StockBalanceRepository(db);
        var provider = new StockBalanceProvider(repo, new LabelRepository(db));

        const string first = """
            {"balances":[{"productId":"11111111-1111-1111-1111-111111111111",
                          "productVariantId":null,"quantity":5}],
             "cursorCreatedAt":"2026-08-15T10:00:00+00:00",
             "cursorId":"33333333-3333-3333-3333-333333333333",
             "hasMore":true}
            """;
        const string second = """
            {"balances":[{"productId":"22222222-2222-2222-2222-222222222222",
                          "productVariantId":null,"quantity":9}],
             "cursorCreatedAt":"2026-08-15T10:01:00+00:00",
             "cursorId":"66666666-6666-6666-6666-666666666666",
             "hasMore":false}
            """;
        var svc = Build(db, req => Route(req, first, second), provider);

        var written = await svc.SyncOnceAsync(CancellationToken.None);

        written.Should().Be(2);
        repo.GetForProduct("22222222222222222222222222222222").Should().ContainSingle();
        repo.GetCursor().Id.Should().Be(Guid.Parse("66666666-6666-6666-6666-666666666666"));
    }

    [Fact]
    public async Task Raises_BalancesChanged_only_when_something_was_written()
    {
        _pageCursor = 0;
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new StockBalanceRepository(db);
        var provider = new StockBalanceProvider(repo, new LabelRepository(db));
        var fired = 0;
        provider.BalancesChanged += (_, __) => fired++;

        const string empty = """
            {"balances":[],"cursorCreatedAt":"2026-08-15T10:00:00+00:00",
             "cursorId":"33333333-3333-3333-3333-333333333333","hasMore":false}
            """;
        var svc = Build(db, req => Route(req, empty), provider);

        await svc.SyncOnceAsync(CancellationToken.None);

        fired.Should().Be(0);
    }

    /// <summary>
    /// Bu servisin kardeşi <c>CatalogSyncService</c>'ten ayrıldığı TEK nokta:
    /// katalog yarım listeyi hiç yazmıyor (anlık görüntü, eksiği ürün siler),
    /// stok ise defter olduğu için her sayfa kendi başına doğru — ikinci sayfa
    /// patlasa bile birincisi kalıcı ve imleç onun sonunda duruyor.
    ///
    /// Ölçüldü: bu davranışı hiçbir test tutmuyordu; sayfa döngüsü
    /// <c>ApplyPage</c>'i toplayıp döngü sonunda tek seferde yazacak şekilde
    /// bozulduğunda paketin geri kalanı yeşil kalıyor.
    /// </summary>
    [Fact]
    public async Task Keeps_the_first_page_when_the_second_one_fails()
    {
        _pageCursor = 0;
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new StockBalanceRepository(db);
        var provider = new StockBalanceProvider(repo, new LabelRepository(db));

        const string first = """
            {"balances":[{"productId":"11111111-1111-1111-1111-111111111111",
                          "productVariantId":null,"quantity":5}],
             "cursorCreatedAt":"2026-08-15T10:00:00+00:00",
             "cursorId":"33333333-3333-3333-3333-333333333333",
             "hasMore":true}
            """;

        var stockCalls = 0;
        var svc = Build(db, req =>
        {
            if (req.RequestUri!.PathAndQuery.Contains("/me/licenses"))
                return FakeHttpMessageHandler.Json(200,
                    $$"""[{"id":"{{LicenseId}}","licenseKey":"LDK-TEST"}]""");

            if (stockCalls++ == 0) return FakeHttpMessageHandler.Json(200, first);
            throw new HttpRequestException("ikinci sayfada ağ koptu");
        }, provider);

        var written = await svc.SyncOnceAsync(CancellationToken.None);

        written.Should().Be(1);
        repo.GetForProduct("11111111111111111111111111111111")
            .Should().ContainSingle().Which.Quantity.Should().Be(5);
        repo.GetCursor().Id.Should().Be(Guid.Parse("33333333-3333-3333-3333-333333333333"));
    }

    /// <summary>
    /// R10-D03: imleç ve replika hedef lisansa bağlı olmalı. Eskiden
    /// CatalogStockCursor tek global satırdı; A lisansıyla ilerleyen imleç,
    /// B'ye geçince B'nin daha ESKİ stok geçmişini sunucu filtresinin altında
    /// bırakıyordu (denetim deneyi: B'nin 7'lik ürünü iki normal turda da
    /// gelmedi, A'nın bayat bakiyesi yerelde kaldı). Sunucu tarafı kusursuz —
    /// yanlış imleç meşru olarak gönderiliyordu. Sözleşme: hedef değişince
    /// kontrollü tam yeniden kurulum (replika sıfırla + imleç başa).
    /// </summary>
    [Fact]
    public async Task Lisans_degisince_replika_yeniden_kurulur_ve_yeni_hedefin_eski_gecmisi_cekilir()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new StockBalanceRepository(db);
        var provider = new StockBalanceProvider(repo, new LabelRepository(db));

        const string idA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string idB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        const string productA = "11111111111111111111111111111111";
        const string productB = "22222222222222222222222222222222";

        HttpResponseMessage Respond(HttpRequestMessage req)
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains("/me/licenses"))
                return FakeHttpMessageHandler.Json(200,
                    $$"""
                    [{"id":"{{idA}}","licenseKey":"LDK-A"},
                     {"id":"{{idB}}","licenseKey":"LDK-B"}]
                    """);

            if (path.Contains(idA))
                // A'nın hareketi "dün": imleci düne taşır.
                return FakeHttpMessageHandler.Json(200, """
                    {"balances":[{"productId":"11111111-1111-1111-1111-111111111111",
                                  "productVariantId":null,"quantity":1}],
                     "cursorCreatedAt":"2026-09-14T10:00:00+00:00",
                     "cursorId":"33333333-3333-3333-3333-333333333333",
                     "hasMore":false}
                    """);

            // B: sunucu davranışının aynısı — imleç epoch ise eski (2 gün
            // önceki) hareket görünür, imleç ileride ise sayfa boş döner ve
            // gelen imleç aynen iade edilir.
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
            var since = DateTimeOffset.Parse(query["since"]!,
                System.Globalization.CultureInfo.InvariantCulture);
            if (since == DateTimeOffset.MinValue)
                return FakeHttpMessageHandler.Json(200, """
                    {"balances":[{"productId":"22222222-2222-2222-2222-222222222222",
                                  "productVariantId":null,"quantity":7}],
                     "cursorCreatedAt":"2026-09-13T10:00:00+00:00",
                     "cursorId":"66666666-6666-6666-6666-666666666666",
                     "hasMore":false}
                    """);
            return FakeHttpMessageHandler.Json(200,
                $$"""
                {"balances":[],
                 "cursorCreatedAt":"{{query["since"]}}",
                 "cursorId":"{{query["sinceId"]}}",
                 "hasMore":false}
                """);
        }

        var http = new HttpClient(new FakeHttpMessageHandler(Respond))
        { BaseAddress = new Uri("https://test.local") };
        var api = new LicenseApiClient(http, new LicenseTokenStore());
        var license = new FakeLicenseProvider("LDK-A");
        var svc = new StockSyncService(api, repo, provider, license, new FakeClock(),
            new RecordingLogger<StockSyncService>());

        (await svc.SyncOnceAsync(CancellationToken.None)).Should().Be(1);
        repo.GetForProduct(productA).Should().ContainSingle();

        license.CurrentLicenseKey = "LDK-B";
        var writtenForB = await svc.SyncOnceAsync(CancellationToken.None);

        writtenForB.Should().Be(1, "B'nin eski geçmişi A imlecinin altında kalmamalı");
        repo.GetForProduct(productB)
            .Should().ContainSingle().Which.Quantity.Should().Be(7);
        repo.GetForProduct(productA)
            .Should().BeEmpty("eski hedefin replika satırları yeni hedefe taşınmamalı");
    }

    [Fact]
    public async Task Does_nothing_without_a_license_key()
    {
        _pageCursor = 0;
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new StockBalanceRepository(db);
        var provider = new StockBalanceProvider(repo, new LabelRepository(db));
        var svc = Build(db, _ => throw new InvalidOperationException("çağrılmamalıydı"),
            provider, licenseKey: null);

        (await svc.SyncOnceAsync(CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task Swallows_network_failures()
    {
        _pageCursor = 0;
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new StockBalanceRepository(db);
        var provider = new StockBalanceProvider(repo, new LabelRepository(db));
        var svc = Build(db, req => req.RequestUri!.PathAndQuery.Contains("/me/licenses")
            ? FakeHttpMessageHandler.Json(200, $$"""[{"id":"{{LicenseId}}","licenseKey":"LDK-TEST"}]""")
            : throw new HttpRequestException("ağ yok"), provider);

        // Yayın sırasında ağ kopması normaldir; senkron sessizce 0 döner ve
        // imleç yerinde kalır — bir sonraki tur kaldığı yerden devam eder.
        (await svc.SyncOnceAsync(CancellationToken.None)).Should().Be(0);
        repo.GetCursor().Id.Should().Be(Guid.Empty);
    }

    // ── S23: bekleme yalnız eşikten sonra başlayan başarılı turun son sayfasında biter ──
    //
    // Onay anı + 60 sn sunucu seçim gecikmesi + 60 sn çekme aralığı = 120 sn. Tur
    // başlangıcı bu eşiği GEÇMELİ ve tur son sayfasıyla (HasMore=false) bitmelidir.
    // Kart = son mutlak replika − bekleyen etiketler; en çok geçici bir eksik, asla fazla.

    private sealed class FakeClock : IClock
    {
        public long Now;
        public long UnixNow() => Now;
    }

    /// <summary>Anahtar her atandığında nesil artar (A → B → A de iki değişimdir).</summary>
    private sealed class SelectionProvider : ICurrentLicenseProvider
    {
        private string? _key;
        private long _generation = 1;

        public SelectionProvider(string key) => _key = key;

        public string? CurrentLicenseKey
        {
            get => _key;
            set { _key = value; _generation++; }
        }

        public (string? Key, long Generation) GetLicenseSelection() => (_key, _generation);
    }

    private sealed class Waits : IDisposable
    {
        private int _cursor;

        public InMemorySqlite Db { get; }
        public FakeClock Clock { get; } = new();
        public string KeyA { get; }
        public string KeyB { get; } = $"lisans-{Guid.NewGuid():N}";
        public Guid IdA { get; } = Guid.NewGuid();
        public Guid IdB { get; } = Guid.NewGuid();
        public string Pid { get; }
        public SelectionProvider License { get; }
        public StockBalanceRepository Replica { get; private set; } = null!;
        public LabelRepository Labels { get; private set; } = null!;
        public StockBalanceProvider Provider { get; private set; } = null!;
        public StockSyncService Svc { get; private set; } = null!;
        public int Http;
        public Func<Guid, CancellationToken, HttpResponseMessage> OnStock { get; set; } =
            (_, _) => throw new InvalidOperationException("stok sayfası tanımlanmadı");

        public Waits(InMemorySqlite? db = null, string? keyA = null, string? pid = null)
        {
            KeyA = keyA ?? $"lisans-{Guid.NewGuid():N}";
            Pid = pid ?? Guid.NewGuid().ToString("N");
            License = new SelectionProvider(KeyA);
            if (db is null)
            {
                db = new InMemorySqlite();
                new MigrationRunner(db).Run();
                new SessionRepository(db).Insert(
                    new StreamSession("s1", null, 100, null, new[] { "instagram" }, null));
                new CustomerRepository(db).Insert(
                    new Customer("c1", "instagram", "@a", null, null, 100, 100,
                        false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
            }
            Db = db;
            Reopen();
        }

        /// <summary>Uygulamanın yeniden açılışı: aynı veritabanı, yeni nesneler.</summary>
        public void Reopen()
        {
            Replica = new StockBalanceRepository(Db);
            Labels = new LabelRepository(Db);
            Provider = new StockBalanceProvider(Replica, Labels);
            var http = new HttpClient(new FakeHttpMessageHandler((req, ct) => Task.FromResult(Respond(req, ct))))
            { BaseAddress = new Uri("https://test.local") };
            Svc = new StockSyncService(new LicenseApiClient(http, new LicenseTokenStore()),
                Replica, Provider, License, Clock, new RecordingLogger<StockSyncService>());
        }

        private HttpResponseMessage Respond(HttpRequestMessage req, CancellationToken ct)
        {
            Interlocked.Increment(ref Http);
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains("/me/licenses"))
                return FakeHttpMessageHandler.Json(200, $$"""
                    [{"id":"{{IdA}}","licenseKey":"{{KeyA}}"},{"id":"{{IdB}}","licenseKey":"{{KeyB}}"}]
                    """);
            return OnStock(path.Contains(IdA.ToString()) ? IdA : IdB, ct);
        }

        /// <summary>Mutlak bakiye sayfası; imleç her sayfada ilerler.</summary>
        public HttpResponseMessage Page(bool more = false, params (string Pid, string? Vid, int Q)[] rows)
        {
            var at = DateTimeOffset.UnixEpoch.AddMinutes(++_cursor);
            var items = string.Join(",", rows.Select(r =>
                $$"""{"productId":"{{Guid.ParseExact(r.Pid, "N")}}","productVariantId":{{(r.Vid is null ? "null" : $"\"{Guid.ParseExact(r.Vid, "N")}\"")}},"quantity":{{r.Q}}}"""));
            return FakeHttpMessageHandler.Json(200, $$"""
                {"balances":[{{items}}],"cursorCreatedAt":"{{at:O}}","cursorId":"{{Guid.NewGuid()}}","hasMore":{{(more ? "true" : "false")}}}
                """);
        }

        public HttpResponseMessage Page(int quantity) => Page(false, (Pid, null, quantity));

        public Task<int> Round(long startedAt, Func<HttpResponseMessage> stock)
        {
            Clock.Now = startedAt;
            OnStock = (_, _) => stock();
            return Svc.SyncOnceAsync(CancellationToken.None);
        }

        public void SeedReplica(int quantity)
        {
            Replica.EnsureTarget(KeyA);
            Replica.ApplyPage([new CatalogStockBalance(Pid, null, quantity)],
                new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()), KeyA).Should().BeTrue();
        }

        public string Sell(string? variant = null, bool settled = false, bool tentative = false, string? parent = null)
        {
            var id = Guid.NewGuid().ToString("N");
            Labels.Insert(new Label(id, "s1", "c1", "instagram", "@a", "mesaj", "A12", 100m, 150, 200,
                ParentLabelId: parent, IsTentativeBackup: tentative, SyncedAt: settled ? 500 : null,
                ProductId: Pid, ProductVariantId: variant));
            return id;
        }

        public void Ack(string id, long at, Guid? license = null) =>
            Labels.MarkSynced(id, at, Labels.GetById(id)!.Revision, license ?? IdA);

        public int Card => Provider.ForProduct(Pid).Total;
        public int Pending => Labels.GetPendingStockDeltas(Pid).Sum(d => d.PendingCount);

        public int Waiting
        {
            get
            {
                using var c = Db.Open();
                return c.ExecuteScalar<int>("SELECT COUNT(*) FROM Label WHERE StockWaitLicenseId IS NOT NULL");
            }
        }

        public string? WaitOwner(string id)
        {
            using var c = Db.Open();
            return c.ExecuteScalar<string?>("SELECT StockWaitLicenseId FROM Label WHERE Id = @id", new { id });
        }

        public void Dispose() => Db.Dispose();
    }

    /// <summary>20'lik replikada onaylanmış (beklemede) tek satış: kart 19.</summary>
    private static Waits SoldAndAcked(long ackAt = 1000)
    {
        var w = new Waits();
        w.SeedReplica(20);
        var id = w.Sell();
        w.Ack(id, ackAt);
        w.Card.Should().Be(19);
        w.WaitOwner(id).Should().Be(w.IdA.ToString("N"));
        return w;
    }

    [Fact]
    public async Task OnayArti120_BaslangicVeSonSayfaGerekir()
    {
        // 1119'da başlayıp 1125'te biten tur ve tam 1120'de başlayan tur: eşik geçilmedi.
        // Bitiş saatine bakan uygulama 1119 turunu yanlışlıkla kapatırdı.
        foreach (var (start, get) in new[] { (1119L, 20), (1119L, 19), (1120L, 20), (1120L, 19) })
        {
            using var w = SoldAndAcked();
            (await w.Round(start, () => { w.Clock.Now = 1125; return w.Page(get); })).Should().Be(1);
            w.Waiting.Should().Be(1, $"{start}'de başlayan tur onay + 120'yi geçmedi");
            w.Pending.Should().Be(1);
            w.Card.Should().Be(get - 1, $"erken GET {get}: kart son mutlak replika − bekleyen");
        }

        using (var w = SoldAndAcked())
        {
            await w.Round(1121, () => w.Page(19));
            w.Card.Should().Be(19);
            w.Pending.Should().Be(0);
            w.Waiting.Should().Be(0);
        }

        // Önceki erken tur 19'u zaten yazmış; uygun turun son sayfası boş.
        using (var w = SoldAndAcked())
        {
            await w.Round(1119, () => w.Page(19));
            w.Card.Should().Be(18);
            var seen = new List<int>();
            w.Provider.BalancesChanged += (_, _) => seen.Add(w.Card);

            (await w.Round(1121, () => w.Page())).Should().Be(0);

            w.Card.Should().Be(19);
            seen.Should().Equal(new[] { 19 }, "bekleme kapanışı tek başına değişikliktir");
        }
    }

    [Fact]
    public async Task DusukGet_YeniSatisiGizlemez()
    {
        // İlk beklemeyi kapatan GET 17 getirir (başka yerden satışlar).
        using (var w = SoldAndAcked())
        {
            await w.Round(1121, () => w.Page(17));
            w.Card.Should().Be(17);

            var second = w.Sell();
            w.Card.Should().Be(16, "çevrimdışı ikinci satış");
            w.Reopen();
            w.Card.Should().Be(16);
            await w.Round(1200, () => w.Page());
            w.Card.Should().Be(16, "boş GET yeni satışı gizlemez");
            await w.Round(1300, () => w.Page(17));
            w.Card.Should().Be(16, "aynı 17'nin tekrarı yeni satışı gizlemez");

            w.Ack(second, 1400);
            await w.Round(1450, () => w.Page(16));
            w.Card.Should().Be(15, "ikinci satış onaylandı, uygun tur henüz yok: geçici bir eksik");
            await w.Round(1521, () => w.Page(16));
            w.Card.Should().Be(16);
            w.Pending.Should().Be(0);
        }

        // GET 17 ilk süreden ÖNCE geldi: aynı satış için geçici bir eksik.
        using (var w = SoldAndAcked())
        {
            await w.Round(1100, () => w.Page(17));
            w.Card.Should().Be(16);
            var second = w.Sell();
            w.Card.Should().Be(15, "yeni satış sayıyı yine bir azaltır");
            await w.Round(1121, () => w.Page());
            w.Card.Should().Be(16, "ilk bekleme kapandı");

            w.Ack(second, 1200);
            await w.Round(1321, () => w.Page(16));
            w.Card.Should().Be(16);
            w.Pending.Should().Be(0);
        }
    }

    [Fact]
    public async Task SilinenVaryant_GenelEksiBir_KaliciCiftDususYok()
    {
        using var w = new Waits();
        w.Replica.EnsureTarget(w.KeyA);
        var v = Guid.NewGuid().ToString("N");
        // Hareketsiz V'ye çevrimdışı satış: V'nin replika satırı yok.
        var id = w.Sell(variant: v);
        w.Card.Should().Be(-1);

        // V sunucuda silindi, satış gönderildi; sunucu düşümü genele −1 yazdı.
        w.Ack(id, 1000);
        await w.Round(1050, () => w.Page(-1));
        w.Card.Should().Be(-2, "uygun tur gelene dek geçici bir eksik");
        await w.Round(1121, () => w.Page(-1));
        w.Card.Should().Be(-1);
        w.Pending.Should().Be(0);
        w.Labels.GetById(id)!.ProductVariantId.Should().Be(v, "tarihsel ürün bağı değişmez");

        w.Reopen();
        await w.Round(1200, () => w.Page());
        w.Card.Should().Be(-1, "kalıcı çift düşüm yok");

        // İptal: kendi süresi sonunda toplam 0.
        w.Labels.MarkCancelled([id], 1250, CancelReasonCodes.Customer);
        w.Card.Should().Be(-1);
        w.Ack(id, 1300);
        await w.Round(1400, () => w.Page(-1));
        w.Card.Should().Be(-1);
        w.Waiting.Should().Be(1);
        await w.Round(1421, () => w.Page(0));
        w.Card.Should().Be(0);
        w.Pending.Should().Be(0);

        // Geri alma: kendi süresi sonunda toplam −1.
        w.Labels.Uncancel([id]);
        w.Card.Should().Be(-1);
        w.Ack(id, 1500);
        await w.Round(1600, () => w.Page(0));
        w.Card.Should().Be(-1);
        await w.Round(1621, () => w.Page(-1));
        w.Card.Should().Be(-1);
        w.Pending.Should().Be(0);
        w.Waiting.Should().Be(0);
    }

    [Fact]
    public async Task EskiBekleyen_ModOff_SahipDegisimi()
    {
        // Dolu 049: replika 20 (A ile çekilmiş), gönderilmemiş 1 satış.
        var db = new InMemorySqlite();
        new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(49)).Run();
        var keyA = $"lisans-{Guid.NewGuid():N}";
        var pid = Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid().ToString("N");
        using (var c = db.Open())
            c.Execute("""
                INSERT INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt)
                VALUES ('c1', 'instagram', @username, 1, 1);
                INSERT INTO StreamSession (Id, StartedAt) VALUES ('s1', 1);
                INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Price, AddedAt,
                                   ProductId, StockSyncedAt, SyncedAt)
                VALUES (@id, 's1', 'c1', 'instagram', @username, '', 90, 1, @pid, NULL, NULL);
                INSERT INTO CatalogStockBalance (ProductId, ProductVariantId, Quantity) VALUES (@pid, NULL, 20);
                UPDATE CatalogStockCursor SET LicenseKey = @keyA WHERE Id = 1;
                """, new { id, pid, keyA, username = $"izleyici-{Guid.NewGuid():N}" });
        new MigrationRunner(db).Run();

        using var w = new Waits(db, keyA, pid);
        w.Card.Should().Be(19, "ilk çevrimdışı açılış");
        await w.Round(5000, () => throw new HttpRequestException("ağ yok"));
        w.Card.Should().Be(19);
        await w.Round(5010, () => FakeHttpMessageHandler.Json(200, "null"));
        w.Card.Should().Be(19, "bozuk gövde");
        await w.Round(5020, () => w.Page(20));
        w.Card.Should().Be(19, "sahipsiz bekleyen hiçbir turla kapanmaz");

        // A'nın Mod Off onayı.
        w.Labels.MarkSyncedBatch([new LabelPushAck(id, w.Labels.GetById(id)!.Revision, null)], 6000, w.IdA)
            .Should().Be(1);
        w.WaitOwner(id).Should().Be(w.IdA.ToString("N"));

        // B'nin boş turu A'nın beklemesini kapatmaz.
        w.License.CurrentLicenseKey = w.KeyB;
        await w.Round(7000, () => w.Page());
        w.WaitOwner(id).Should().Be(w.IdA.ToString("N"));

        // A'nın turu uçuştayken A → B → A.
        w.License.CurrentLicenseKey = w.KeyA;
        await w.Round(8000, () =>
        {
            w.License.CurrentLicenseKey = w.KeyB;
            w.License.CurrentLicenseKey = w.KeyA;
            return w.Page(19);
        });
        w.WaitOwner(id).Should().Be(w.IdA.ToString("N"), "uçuşta seçim değişti");

        await w.Round(9000, () => w.Page(19));
        w.Card.Should().Be(19);
        w.Pending.Should().Be(0);
        w.Waiting.Should().Be(0);
    }

    [Fact]
    public async Task IkinciSayfaHatasi_IlkSayfaKalir_KapanisYok()
    {
        using var w = SoldAndAcked();
        var other = Guid.NewGuid().ToString("N");
        w.Replica.ApplyPage([new CatalogStockBalance(other, null, 4)],
            new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()), w.KeyA).Should().BeTrue();
        var calls = 0;

        await w.Round(1200, () => calls++ == 0
            ? w.Page(true, (other, null, 7))
            : throw new HttpRequestException("ikinci sayfada ağ koptu"));

        w.Replica.GetForProduct(other).Should().ContainSingle().Which.Quantity.Should().Be(7);
        w.Waiting.Should().Be(1, "tur son sayfaya varmadı");
        w.Card.Should().Be(19);

        await w.Round(1260, () => w.Page(19));
        w.Waiting.Should().Be(0, "sonraki tam tur beklemeyi bitirir");
        w.Card.Should().Be(19);
    }

    [Theory]
    [InlineData("sayfa-tavani")]
    [InlineData("bozuk-govde")]
    [InlineData("ag-hatasi")]
    [InlineData("iptal")]
    [InlineData("sahip-degisimi")]
    [InlineData("nesil-degisimi")]
    public async Task SonSayfaOlmadan_BeklemeKapanmaz(string ariza)
    {
        using var w = SoldAndAcked();
        using var cts = new CancellationTokenSource();
        w.Clock.Now = 1200;
        w.OnStock = (_, _) =>
        {
            switch (ariza)
            {
                case "sayfa-tavani": return w.Page(true, (w.Pid, null, 19));
                case "bozuk-govde": return FakeHttpMessageHandler.Json(200, "null");
                case "ag-hatasi": throw new HttpRequestException("ağ yok");
                case "iptal": cts.Cancel(); return w.Page(19);
                case "sahip-degisimi": w.License.CurrentLicenseKey = w.KeyB; return w.Page(19);
                default: w.License.CurrentLicenseKey = w.KeyA; return w.Page(19);
            }
        };

        try { await w.Svc.SyncOnceAsync(cts.Token); }
        catch (OperationCanceledException) when (ariza == "iptal") { }

        w.Waiting.Should().Be(1);
        w.Pending.Should().Be(1);
        w.Card.Should().BeLessThanOrEqualTo(19, "asla fazla");
    }

    [Fact]
    public async Task TurSurerkenIptal_YeniRevizyonBekler_ArtisYalnizUygunTurda()
    {
        using var w = SoldAndAcked();
        var label = LabelIds(w).Single();

        // Uygun tur uçuştayken iptal: yeni revizyonun onayı yok, eski tur kapatamaz.
        await w.Round(1200, () =>
        {
            w.Labels.MarkCancelled([label], 1201, CancelReasonCodes.Customer);
            return w.Page(19);
        });
        w.Labels.GetById(label)!.CancelledAt.Should().NotBeNull();
        w.Pending.Should().Be(1);
        w.Card.Should().BeLessThanOrEqualTo(19, "iptal onaylanmadan artış yok");

        w.Ack(label, 1300);
        await w.Round(1400, () => w.Page(20));
        w.Waiting.Should().Be(1, "iptalin kendi eşiği 1420");
        w.Card.Should().BeLessThan(20, "19 → 20 artışı yalnız uygun turun sonunda");
        await w.Round(1421, () => w.Page(20));
        w.Card.Should().Be(20);
        w.Pending.Should().Be(0);
    }

    private static IReadOnlyList<string> LabelIds(Waits w)
    {
        using var c = w.Db.Open();
        return c.Query<string>("SELECT Id FROM Label ORDER BY rowid").ToList();
    }

    [Theory]
    [InlineData("iptal")]
    [InlineData("geri-al")]
    [InlineData("iptal-geri-al")]
    [InlineData("yedek")]
    public async Task YerlesmisSatistanDegisim_YeniEsiktenOnceKapanmaz_GercekDegereVarir(string degisim)
    {
        using var w = new Waits();
        // Yerleşik satış: onaylı, beklemesi kapanmış, düşümü replikada (20 → 19).
        var main = w.Sell(settled: true);
        string? backup = null;
        if (degisim == "geri-al")
        {
            w.Labels.MarkCancelled([main], 600, CancelReasonCodes.Customer);
            w.Ack(main, 700);
            using var c = w.Db.Open();
            c.Execute("UPDATE Label SET StockWaitLicenseId = NULL WHERE Id = @main", new { main });
        }
        if (degisim == "yedek") backup = w.Sell(tentative: true, settled: true, parent: main);
        var before = degisim == "geri-al" ? 20 : 19;
        w.SeedReplica(before);
        w.Card.Should().Be(before);

        int expected;
        switch (degisim)
        {
            case "iptal":
                w.Labels.MarkCancelled([main], 2000, CancelReasonCodes.Customer);
                expected = 20;
                break;
            case "geri-al":
                w.Labels.Uncancel([main]);
                expected = 19;
                break;
            case "iptal-geri-al":
                w.Labels.MarkCancelled([main], 2000, CancelReasonCodes.Customer);
                w.Labels.Uncancel([main]);
                expected = 19;
                break;
            default:
                w.Labels.MarkCancelled([main], 2000, CancelReasonCodes.Customer);
                w.Labels.ConfirmTentativeBackups([backup!]);
                expected = 19;
                break;
        }
        w.Card.Should().BeLessThanOrEqualTo(expected, "asla fazla");
        w.Card.Should().BeGreaterThanOrEqualTo(expected - 1, "en çok bir eksik");

        w.Ack(main, 2100);
        if (backup is not null) w.Ack(backup, 2100);
        await w.Round(2200, () => w.Page(before));
        w.Waiting.Should().BeGreaterThan(0, "yeni eşikten önceki tur 0 bekleme kapatır");
        w.Card.Should().BeLessThanOrEqualTo(expected);

        await w.Round(2221, () => w.Page(expected));
        w.Card.Should().Be(expected, "geçici eksik uygun turla gerçek değere döner");
        w.Pending.Should().Be(0);
        w.Waiting.Should().Be(0);
    }

    /// <summary>
    /// İade planı G21: sunucuda fiziksel dönüşü işlenmiş yerleşik satış (replika 19) yerelde iptal edilir,
    /// G20'nin v1 <c>order-returned</c> reddi iptali geri alır. Düzeltme yanıt anında (2100) ve isteğin
    /// lisansıyla tek bekleyen düşüm açar; aynı yanıtın tekrarı süreyi uzatmaz. Panel iadesi yalnız
    /// sunucudan çekilir (mutlak 20). Tam +120'de başlayan, erken başlayıp geç biten, yarım kalan ve seçimi
    /// uçuşta değişen tur beklemeyi kapatmaz; yalnız 2220'den sonra başlayan tam turun boş son sayfası
    /// kapatır. Sonraki turda aynı mutlak bakiyenin tekrarı toplamı değiştirmez.
    /// </summary>
    [Fact]
    public async Task G20Duzeltmesi_YalnizUygunTurKapatir_SonrakiTurSabit()
    {
        using var w = new Waits();
        var main = w.Sell(settled: true);
        w.SeedReplica(19);
        w.Labels.GetPendingStockDeltas(w.Pid).Should().BeEmpty("yerleşik satışın düşümü replikada");
        w.Card.Should().Be(19);

        // Yerel iptal (iade sonrası, sunucudan habersiz): düşüm replikada kalır, kart yükselmez.
        w.Labels.MarkCancelled([main], 2000, CancelReasonCodes.Customer);
        w.Labels.GetPendingStockDeltas(w.Pid).Should().BeEmpty();
        w.Card.Should().Be(19);
        w.Labels.HasUnsynced().Should().BeTrue();

        // G20: v1 yanıtı iptali reddeder, güncel sunucu satırı iptalsiz.
        var verdict = new LabelPushVerdict(main, w.Labels.GetById(main)!.Revision, LabelPushVerdictKind.Rejected,
            [SalesPushUnits.Cancel], "order-returned",
            new LabelServerState(Version: 3, Price: 100m, PriceCorrectedAt: null, PaidPrice: null,
                CancelledAt: null, CancelReason: null, IsTentativeBackup: false, ShipmentId: null,
                PrintedAt: 200, PrintBatchId: null, PrintSeq: null));
        var apply = new SalesPushApply(w.Db, w.Provider);
        var result = apply.Apply(verdict, 2100, w.IdA);
        result.Status.Should().Be(LabelPushApplyStatus.Applied);
        result.ChangedUnits.Should().Equal(SalesPushUnits.Cancel);
        w.Labels.GetById(main)!.CancelledAt.Should().BeNull();
        w.Labels.HasUnsynced().Should().BeFalse("iletim onayı kuyruğu boşaltır");
        w.Labels.GetPendingStockDeltas(w.Pid).Should().Equal(new PendingStockDelta(w.Pid, null, 1));
        w.WaitOwner(main).Should().Be(w.IdA.ToString("N"), "isteğin lisansı");
        StockSyncedAt(w, main).Should().Be(2100, "yanıt anı");

        apply.Apply(verdict, 2150, w.IdA).Status.Should().Be(LabelPushApplyStatus.AlreadyAcknowledged);
        StockSyncedAt(w, main).Should().Be(2100, "yinelenen yanıt süreyi uzatmaz");

        // Erken tur: sunucunun mutlak 20'si (satış −1, dönüş +1) gelir, düşüm bir kez sürer.
        await w.Round(2200, () => w.Page(20));
        w.Card.Should().Be(19);
        w.Waiting.Should().Be(1);

        // Tam onay + 120'de başlayan tur kapatmaz.
        await w.Round(2220, () => w.Page(20));
        w.Waiting.Should().Be(1, "2220 eşiği geçmez");

        // Erken başlayıp geç biten tur kapatmaz: başlangıç sayılır.
        await w.Round(2219, () => { w.Clock.Now = 2300; return w.Page(20); });
        w.Waiting.Should().Be(1, "tur 2219'da başladı");

        // Yarım kalan tur kapatmaz.
        var calls = 0;
        await w.Round(2300, () => calls++ == 0
            ? w.Page(true, (w.Pid, null, 20))
            : throw new HttpRequestException("ikinci sayfada ağ koptu"));
        w.Waiting.Should().Be(1, "son sayfaya varılmadı");

        // Seçimi uçuşta değişen tur kapatmaz.
        await w.Round(2300, () =>
        {
            w.License.CurrentLicenseKey = w.KeyB;
            w.License.CurrentLicenseKey = w.KeyA;
            return w.Page(20);
        });
        w.Waiting.Should().Be(1, "lisans seçimi uçuşta değişti");
        w.Card.Should().Be(19, "eksik hiçbir ara turda ikiye çıkmaz");

        // Uygun tam tur: boş son sayfa da geçerli.
        await w.Round(2400, () => w.Page());
        w.Waiting.Should().Be(0);
        w.Labels.GetPendingStockDeltas(w.Pid).Should().BeEmpty();
        w.Card.Should().Be(20, "mutlak bakiye dönüşü taşır, yerel düşüm kalktı");

        // Sonraki turlar: aynı mutlak bakiyenin tekrarı ve boş sayfa toplamı değiştirmez.
        await w.Round(2500, () => w.Page(20));
        await w.Round(2600, () => w.Page(20));
        await w.Round(2700, () => w.Page());
        w.Card.Should().Be(20);
        w.Replica.GetForProduct(w.Pid).Should().ContainSingle().Which.Quantity.Should().Be(20);
        w.Labels.GetPendingStockDeltas(w.Pid).Should().BeEmpty();
        StockSyncedAt(w, main).Should().Be(2100, "kapanan bekleme yerleşik kalır");
    }

    private static long? StockSyncedAt(Waits w, string id)
    {
        using var c = w.Db.Open();
        return c.ExecuteScalar<long?>("SELECT StockSyncedAt FROM Label WHERE Id = @id", new { id });
    }

    [Fact]
    public async Task BesYuzBirBekleyen_SayfalamaDisindaHttpYok()
    {
        using var w = new Waits();
        w.SeedReplica(1000);
        var ids = Enumerable.Range(0, 501).Select(_ => w.Sell()).ToList();
        foreach (var id in ids) w.Ack(id, 1000);
        w.Card.Should().Be(499);

        await w.Round(1121, () => w.Page(499));

        w.Http.Should().Be(2, "lisans çözümü + tek stok sayfası");
        w.Waiting.Should().Be(0);
        w.Card.Should().Be(499);
        await w.Round(1200, () => w.Page());
        w.Http.Should().Be(3, "lisans önbellekte, yalnız sayfa");
    }
}
