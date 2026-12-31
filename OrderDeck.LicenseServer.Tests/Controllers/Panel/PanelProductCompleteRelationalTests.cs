using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Licenses;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Controllers.Panel.PanelProductCompleteTests;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Tek ekran kayıt ucunun gerçek SQL Server'daki (RCSI açık) iddiaları: istek başına tek barkod ayırması, işlemin
/// içinde yazılan Giriş hareketlerinin masaüstü stok çekmesinde görünmesi, aynı kimliğin eşzamanlı ve geç tekrarında
/// tek kart (<see cref="CommandGate"/> isteği seçilen komutta durdurur). InMemory işlem, kilit ve benzersiz indeks
/// uygulamaz; bunlar burada kanıtlanır. Her sınıf örneği kendi veritabanını açar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelProductCompleteRelationalTests(SqlServerContainerFixture sql) : IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private CompleteFactory _factory = null!;
    private Shop _shop = null!;

    public async Task InitializeAsync()
    {
        _factory = new CompleteFactory(await sql.CreateDatabaseAsync());
        using (var scope = _factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
        _shop = await OpenShopAsync(_factory);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task YeniLisans_DortBeden_TekAyirma()
    {
        var productId = Guid.NewGuid();
        var resp = await _shop.Owner.PostAsJsonAsync(Complete, Bedenli(productId, ("S", 3), ("M", 5), ("L", 4), ("XL", 2)));
        resp.StatusCode.Should().Be(HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.BarcodeCounters.AsNoTracking().SingleAsync(c => c.LicenseId == _shop.LicenseId)).Next.Should().Be(6);
        (await db.ProductVariants.AsNoTracking().Where(v => v.ProductId == productId).Select(v => v.Barcode).ToListAsync())
            .Should().BeEquivalentTo(Enumerable.Range(1, 4).Select(n => BarcodeAllocator.Format(n)));
        // Sayaç satırı olmayan lisansta beden ve ürün barkodu ihtiyacı tek ayırmada (barkod tasarımı §7).
        (await db.ProductTargetBarcodes.AsNoTracking().SingleAsync(t => t.ProductId == productId)).Barcode
            .Should().Be(BarcodeAllocator.Format(5));
    }

    [Fact]
    public async Task GirisSatirlari_MasaustuCekmesindeGorunur()
    {
        var (sized, plain) = (Guid.NewGuid(), Guid.NewGuid());
        var created = await (await _shop.Owner.PostAsJsonAsync(Complete, Bedenli(sized, ("S", 3), ("M", 0), ("L", 4)))).Content.ReadFromJsonAsync<JsonElement>(Web);
        (await _shop.Owner.PostAsJsonAsync(Complete, Bedensiz(plain, 6))).StatusCode.Should().Be(HttpStatusCode.Created);
        var ids = created.GetProperty("variants").EnumerateArray().ToDictionary(v => v.GetProperty("axis1Value").GetString()!, v => v.GetProperty("id").GetGuid());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var pull = new LicensesWpfStockPullController(db, new StockBalanceService(db), new Saat(DateTimeOffset.UtcNow.AddMinutes(2)))
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(TenantClaims.PrincipalType, "customer"), new Claim(TenantClaims.TenantCustomerId, _shop.CustomerId.ToString())])) } },
        };
        var page = (LicensesWpfStockPullController.StockBalancePullResponse)((OkObjectResult)await pull.BalancesSince(_shop.LicenseId, DateTimeOffset.UnixEpoch, Guid.Empty)).Value!;
        page.Balances.Should().BeEquivalentTo(new LicensesWpfStockPullController.StockBalancePullItem[] { new(sized, ids["S"], 3), new(sized, ids["L"], 4), new(plain, null, 6) });
    }

    [Fact]
    public async Task AyniKimlik_KilitMesgul_409SonraTekrar200()
    {
        var productId = Guid.NewGuid();
        var body = Bedenli(productId, ("S", 1));
        var (reached, release) = _factory.Gate.PauseBefore(CommandGate.FirstWrite);
        var first = _shop.Owner.PostAsJsonAsync(Complete, body);                         // kilit alındı, ilk yazımda duruyor
        await reached.WaitAsync(Limit);
        await ExpectAsync(await _shop.Owner.PostAsJsonAsync(Complete, body), new(HttpStatusCode.Conflict, "product-create-in-progress", null,
            "Bu ürünün kaydı sürüyor. Birkaç saniye sonra “Tekrar dene”ye bas; ürün iki kez açılmaz."));
        release();
        (await first.WaitAsync(Limit)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _shop.Owner.PostAsJsonAsync(Complete, body)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CountsAsync(_factory, productId)).Should().Be((1, 1, 1, 0, 0, 1));
    }

    /// <remarks>
    /// Bu test tasarımın sırasıyla (önce günlük, sonra kart) da yeşil kalır: kodlu gövdede geç istek kodun sahibini
    /// kendisi bulup tekrara döner. Okuma sırasını (önce kart, sonra günlük; planın kurucu kararı) asıl sabitleyen
    /// <see cref="AyniKimlik_GunlukOkumasindanSonraKazananYazar_200"/>'ün kodsuz satırıdır.
    /// </remarks>
    [Fact]
    public async Task AyniKimlik_TekrarAramasiArasindaKazananYazar_200()
    {
        var productId = Guid.NewGuid();
        var body = With(Bedenli(productId, ("S", 1)), "broadcastCode", "NAR");
        var (reached, release) = _factory.Gate.PauseAfter(CommandGate.Reads("Products"));
        var late = _shop.Owner.PostAsJsonAsync(Complete, body);                          // B: kart okuması "yok" döndü, durdu
        await reached.WaitAsync(Limit);
        (await _shop.Owner.PostAsJsonAsync(Complete, body)).StatusCode.Should().Be(HttpStatusCode.Created);   // A yazdı
        release();
        var resp = await late.WaitAsync(Limit);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await CountsAsync(_factory, productId)).Should().Be((1, 1, 1, 1, 0, 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AyniKimlik_GunlukOkumasindanSonraKazananYazar_200(bool kodlu)
    {
        var productId = Guid.NewGuid();
        var body = Bedenli(productId, ("S", 1));
        if (kodlu) body["broadcastCode"] = "NAR";
        var (reached, release) = _factory.Gate.PauseAfter(CommandGate.Reads("SalesCommandLogs"));
        var late = _shop.Owner.PostAsJsonAsync(Complete, body);                          // B: kart ve günlük "yok"
        await reached.WaitAsync(Limit);
        (await _shop.Owner.PostAsJsonAsync(Complete, body)).StatusCode.Should().Be(HttpStatusCode.Created);
        release();
        (await late.WaitAsync(Limit)).StatusCode.Should().Be(HttpStatusCode.OK);         // kodlu: kodun sahibi bu kimlik; kodsuz: PK_Products → günlük
        (await CountsAsync(_factory, productId)).Should().Be((1, 1, 1, kodlu ? 1 : 0, 0, 1));
    }

    [Fact]
    public async Task KayipYanit_CommittenSonraAyniIstek200()
    {
        var productId = Guid.NewGuid();
        var body = With(Bedenli(productId, ("S", 2), ("M", null)), "broadcastCode", "GECE");
        (await _shop.Owner.PostAsJsonAsync(Complete, body)).StatusCode.Should().Be(HttpStatusCode.Created);
        var before = await CountsAsync(_factory, productId);
        (await _shop.Owner.PostAsJsonAsync(Complete, body)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CountsAsync(_factory, productId)).Should().Be(before);
    }

    [Fact]
    public async Task IkiEsZamanliKayit_IkiKartFarkliSkOrtakBarkodYok()
    {
        _factory.Gate.Barrier(CommandGate.FirstWrite, parties: 2);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var results = await Task.WhenAll(_shop.Owner.PostAsJsonAsync(Complete, Bedenli(a, ("S", 1), ("M", 2))),
            _shop.Owner.PostAsJsonAsync(Complete, Bedenli(b, ("S", 1), ("L", 1), ("XL", null)))).WaitAsync(Limit);
        results.Select(r => r.StatusCode).Should().Equal(HttpStatusCode.Created, HttpStatusCode.Created);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.Products.AsNoTracking().Where(p => p.LicenseId == _shop.LicenseId).Select(p => p.Code).ToListAsync())
            .Should().BeEquivalentTo(new[] { "SK00001", "SK00002" });
        (await db.ProductVariants.AsNoTracking().Where(v => v.LicenseId == _shop.LicenseId).Select(v => v.Barcode).ToListAsync())
            .Concat(await db.ProductTargetBarcodes.AsNoTracking().Where(t => t.LicenseId == _shop.LicenseId).Select(t => t.Barcode).ToListAsync())
            .Should().OnlyHaveUniqueItems().And.HaveCount(7);
        (await db.BarcodeCounters.AsNoTracking().SingleAsync(c => c.LicenseId == _shop.LicenseId)).Next.Should().Be(8);
    }

    [Fact]
    public async Task KayitVeTopluBeden_AyniAnda_YinelenenBarkodYok()
    {
        var other = await OldSellerCardAsync(_shop.Owner, "Örnek Şal", "Siyah");
        _factory.Gate.Barrier(CommandGate.VariantWrite, parties: 2);
        var create = _shop.Owner.PostAsJsonAsync(Complete, Bedenli(Guid.NewGuid(), ("S", null), ("M", null), ("L", null), ("XL", null)));
        var bulk = _shop.Owner.PostAsJsonAsync($"/api/panel/products/{other.Id}/variants/bulk",
            new { items = new[] { new { axis1Value = "Mavi", isActive = true }, new { axis1Value = "Yeşil", isActive = true } } });
        var (created, added) = ((await create.WaitAsync(Limit)), (await bulk.WaitAsync(Limit)));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        added.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Conflict);
        if (added.StatusCode == HttpStatusCode.Conflict)
            (await added.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("title").GetString().Should().Be("barcode-counter-busy");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.ProductVariants.AsNoTracking().Where(v => v.LicenseId == _shop.LicenseId).Select(v => v.Barcode).ToListAsync())
            .Concat(await db.ProductTargetBarcodes.AsNoTracking().Where(t => t.LicenseId == _shop.LicenseId).Select(t => t.Barcode).ToListAsync())
            .Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task KodYarisi_KayitKaybeder_HicbirSatirKalmaz()
    {
        var rival = await OldSellerCardAsync(_shop.Owner, "Örnek Etek", "Siyah");      // varyantı sayacı açtı
        var counter = await ReadCounterAsync();                                            // (Next, RowVersion)
        var productId = Guid.NewGuid();
        var key = $"{BroadcastMediaKeys.ProductPhotoPrefix(_shop.LicenseId, productId)}{Guid.NewGuid():N}.img";
        _factory.BroadcastMedia.Seed(key, 1024, "image/jpeg");                            // fotoğraf satırının da geri alındığı görülsün
        var (reached, release) = _factory.Gate.PauseBefore(CommandGate.FirstWrite);
        var create = _shop.Owner.PostAsJsonAsync(Complete,
            With(With(Bedenli(productId, ("S", 1)), "broadcastCode", "NAR"), "photos", new JsonArray(Foto(key, 800, 600))));
        await reached.WaitAsync(Limit);
        (await _shop.Owner.PutAsJsonAsync($"/api/panel/products/{rival.Id}/broadcast-codes", new { sellerAxisValue = "Siyah", code = "NAR" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        release();
        await ExpectAsync(await create.WaitAsync(Limit), new(HttpStatusCode.Conflict, "broadcast-code-taken", "broadcastCode",
            $"“NAR” kodu daha önce “{rival.Code} Örnek Etek” (Siyah için) ürününe verilmiş. Başka bir kod yaz."));
        await NothingWrittenAsync(_factory, productId);
        var after = await ReadCounterAsync();
        after.Next.Should().Be(counter.Next);
        after.RowVersion.Should().Equal(counter.RowVersion);
    }

    [Fact]
    public async Task KodYarisi_PutKaybeder_EskiMetinle409()
    {
        var rival = await OldSellerCardAsync(_shop.Owner, "Örnek Etek", "Siyah");
        var (reached, release) = _factory.Gate.PauseBefore(CommandGate.CodeOnlyWrite);
        var put = _shop.Owner.PutAsJsonAsync($"/api/panel/products/{rival.Id}/broadcast-codes", new { sellerAxisValue = "Siyah", code = "NAR" });
        await reached.WaitAsync(Limit);                                                    // eski uç ön denetimi geçti, INSERT'ten önce duruyor
        var resp = await _shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(Guid.NewGuid(), ("S", 1)), "broadcastCode", "NAR"));
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await resp.Content.ReadFromJsonAsync<JsonElement>(Web);
        release();
        await ExpectAsync(await put.WaitAsync(Limit), new(HttpStatusCode.Conflict, "broadcast-code-taken", null,
            $"'NAR' kodu '{created.GetProperty("code").GetString()} {created.GetProperty("name").GetString()}' ürününe ayrılmış. Kod tek başına devredilemez; boşaltmak için o ürünü arşivle (kodları silinir) ya da hiç stok hareketi yoksa sil."));
        using var scope = _factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().ProductBroadcastCodes.AsNoTracking()
            .CountAsync(c => c.LicenseId == _shop.LicenseId && c.CodeNormalized == "NAR")).Should().Be(1);
    }

    [Fact]
    public async Task Kilitlenme_IlkDenemedeKurban_IkinciBasarir()
    {
        _factory.Gate.DeadlockOnce(CommandGate.FirstWrite);
        var productId = Guid.NewGuid();
        var resp = await _shop.Owner.PostAsJsonAsync(Complete, Bedenli(productId, ("S", 2)));
        resp.StatusCode.Should().Be(HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        _factory.Gate.Injected.Should().Be(1);
        (await CountsAsync(_factory, productId)).Should().Be((1, 1, 1, 0, 0, 1));
    }

    /// <summary>
    /// Uygulamanın karşılaştırması "M" ile tam genişlikli "Ｍ"yi ayırır, veritabanı harmanlaması (genişlik duyarsız)
    /// aynı sayar: bekçi benzersiz beden indeksi. İhlal denenmeden ikinci yazımın yoluyla reddedilir, işlem geri alınır,
    /// sayaç kıpırdamaz.
    /// </summary>
    [Fact]
    public async Task HarmanlamaTekrari_BedenIndeksiReddeder_HicbirSatirKalmaz()
    {
        await OldSellerCardAsync(_shop.Owner, "Örnek Etek", "Siyah");                     // varyantı sayacı açtı
        var counter = await ReadCounterAsync();
        var productId = Guid.NewGuid();
        await ExpectAsync(await _shop.Owner.PostAsJsonAsync(Complete, Bedenli(productId, ("M", 1), ("Ｍ", null))),
            new(HttpStatusCode.BadRequest, "duplicate-size", "sizes[1].value", "“M” ile “Ｍ” aynı beden sayılıyor. Birini çıkar."));
        await NothingWrittenAsync(_factory, productId);
        var after = await ReadCounterAsync();
        after.Next.Should().Be(counter.Next);
        after.RowVersion.Should().Equal(counter.RowVersion);
    }

    /// <summary>
    /// Fotoğraf anahtarı başka bir kartın satırında (eşzamanlı yazımın sonucu): bekçi anahtarın benzersiz indeksi.
    /// İhlal denenmeden o öğenin yoluyla reddedilir, hiçbir satır kalmaz.
    /// </summary>
    [Fact]
    public async Task FotografAnahtariAlinmis_IndeksReddeder_HicbirSatirKalmaz()
    {
        var rival = await OldSellerCardAsync(_shop.Owner, "Örnek Etek", "Siyah");
        var productId = Guid.NewGuid();
        var key = $"{BroadcastMediaKeys.ProductPhotoPrefix(_shop.LicenseId, productId)}{Guid.NewGuid():N}.img";
        _factory.BroadcastMedia.Seed(key, 1024, "image/jpeg");
        await SeedPhotoAsync(_factory, _shop.LicenseId, rival.Id, key);
        await ExpectAsync(await _shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(productId, ("S", 1)), "photos", new JsonArray(Foto(key, null, null)))),
            new(HttpStatusCode.BadRequest, "invalid-photo-key", "photos[0]", "1. fotoğraf bu ürüne ait değil. Çıkarıp yeniden ekle."));
        await NothingWrittenAsync(_factory, productId);
    }

    /// <summary>Lisansın barkod sayacı: sıradaki numara ve damga (ayrı kapsamda, izlemesiz).</summary>
    private async Task<(long Next, byte[] RowVersion)> ReadCounterAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var counter = await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().BarcodeCounters.AsNoTracking()
            .SingleAsync(c => c.LicenseId == _shop.LicenseId);
        return (counter.Next, counter.RowVersion);
    }

    /// <summary>Kayıt ucunun gerçek SQL fabrikası; bağlamın komutları <see cref="Gate"/>'ten geçer.</summary>
    private sealed class CompleteFactory(string connection) : RelationalApiFactory(connection)
    {
        public CommandGate Gate { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Gate);
    }

    /// <summary>
    /// Komut kapısı: seçilen EF komutunda isteği durdurur (<see cref="PauseBefore"/>, <see cref="PauseAfter"/>), ilk
    /// eşleşenleri birbirine bekletir (<see cref="Barrier"/>) ya da bir kez kilitlenme kurbanı yapar
    /// (<see cref="DeadlockOnce"/>). Her bekleme en çok <see cref="Limit"/> sürer (emsal
    /// <c>AutoBarcodeRelationalTests.RaceAsync</c>): kırmızı koşuda <c>release()</c>'ten önce düşen iddia isteği askıda
    /// bırakmaz. Emsaller <c>AutoBarcodeRelationalTests.WriteProbe</c>, <c>PersonBalanceDrawDeadlockTests.DeadlockOnce</c>.
    /// </summary>
    private sealed class CommandGate : DbCommandInterceptor
    {
        private Pause? _before;
        private Pause? _after;
        private Rendezvous? _barrier;
        private Func<DbCommand, CommandEventData, bool>? _deadlock;
        private int _injected;

        /// <summary>Kartın yazımı: <c>SaveChanges</c> komutu, izleyicide <c>Added</c> bir <see cref="Product"/> var.</summary>
        public static bool FirstWrite(DbCommand command, CommandEventData data) => Adds<Product>(data);

        /// <summary>Beden yazımı: <c>SaveChanges</c> komutu, izleyicide <c>Added</c> bir <see cref="ProductVariant"/> var.</summary>
        public static bool VariantWrite(DbCommand command, CommandEventData data) => Adds<ProductVariant>(data);

        /// <summary>
        /// Kodun tek başına yazımı (eski <c>PUT broadcast-codes</c>): <c>SaveChanges</c> komutu, izleyicide <c>Added</c>
        /// bir <see cref="ProductBroadcastCode"/> var, <c>Added</c> <see cref="Product"/> yok.
        /// </summary>
        public static bool CodeOnlyWrite(DbCommand command, CommandEventData data) =>
            Adds<ProductBroadcastCode>(data) && !Adds<Product>(data);

        /// <summary>Tablodan okuyan komut: metninde <c>FROM [table]</c> geçer.</summary>
        public static Func<DbCommand, CommandEventData, bool> Reads(string table) =>
            (command, _) => command.CommandText.Contains($"FROM [{table}]", StringComparison.Ordinal);

        /// <summary><see cref="DeadlockOnce"/>'ın fırlattığı kilitlenme sayısı.</summary>
        public int Injected => Volatile.Read(ref _injected);

        /// <summary>İlk eşleşen komut gönderilmeden durur: <c>Reached</c> tamamlanır, <c>Release</c>'e dek bekler.</summary>
        public (Task Reached, Action Release) PauseBefore(Func<DbCommand, CommandEventData, bool> when) => Arm(ref _before, when);

        /// <summary>İlk eşleşen komut yürüdükten sonra, okuyucu dönmeden durur.</summary>
        public (Task Reached, Action Release) PauseAfter(Func<DbCommand, CommandEventData, bool> when) => Arm(ref _after, when);

        /// <summary>İlk <paramref name="parties"/> eşleşme gönderilmeden birbirini bekler; sonrakiler geçer.</summary>
        public void Barrier(Func<DbCommand, CommandEventData, bool> when, int parties) =>
            Volatile.Write(ref _barrier, new Rendezvous(when, parties));

        /// <summary>İlk eşleşen komutta bir kez SQL Server kilitlenme kurbanı hatası (1205); komut sunucuya gitmez.</summary>
        public void DeadlockOnce(Func<DbCommand, CommandEventData, bool> when) => Volatile.Write(ref _deadlock, when);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowDeadlockOnce(command, eventData);
            await Hold(ref _before, command, eventData);
            if (Volatile.Read(ref _barrier) is { } barrier && barrier.When(command, eventData)) await barrier.ArriveAsync();
            return result;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            await Hold(ref _after, command, eventData);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrowDeadlockOnce(command, eventData);
            return ValueTask.FromResult(result);
        }

        private static bool Adds<T>(CommandEventData data) where T : class =>
            data.CommandSource == CommandSource.SaveChanges && data.Context is LicenseDbContext db
            && db.ChangeTracker.Entries<T>().Any(e => e.State == EntityState.Added);

        private static (Task Reached, Action Release) Arm(ref Pause? slot, Func<DbCommand, CommandEventData, bool> when)
        {
            var pause = new Pause(when);
            Volatile.Write(ref slot, pause);
            return (pause.Reached.Task, () => pause.Released.TrySetResult());
        }

        /// <summary>Yalnız ilk eşleşen komut durur: kapıyı alan, yuvayı boşaltandır.</summary>
        private static Task Hold(ref Pause? slot, DbCommand command, CommandEventData data)
        {
            if (Volatile.Read(ref slot) is not { } pause || !pause.When(command, data)) return Task.CompletedTask;
            if (Interlocked.CompareExchange(ref slot, null, pause) != pause) return Task.CompletedTask;
            pause.Reached.TrySetResult();
            return pause.Released.Task.WaitAsync(Limit);
        }

        private void ThrowDeadlockOnce(DbCommand command, CommandEventData data)
        {
            if (Volatile.Read(ref _deadlock) is not { } when || !when(command, data)) return;
            if (Interlocked.CompareExchange(ref _deadlock, null, when) != when) return;
            Interlocked.Increment(ref _injected);
            throw SqlExceptionFactory.Create(1205, "Transaction was deadlocked and has been chosen as the deadlock victim.");
        }

        private sealed class Pause(Func<DbCommand, CommandEventData, bool> when)
        {
            public Func<DbCommand, CommandEventData, bool> When { get; } = when;
            public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class Rendezvous(Func<DbCommand, CommandEventData, bool> when, int parties)
        {
            private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _arrived;

            public Func<DbCommand, CommandEventData, bool> When { get; } = when;

            public Task ArriveAsync()
            {
                var arrived = Interlocked.Increment(ref _arrived);
                if (arrived > parties) return Task.CompletedTask;
                if (arrived == parties) _all.TrySetResult();
                return _all.Task.WaitAsync(Limit);
            }
        }
    }

    /// <summary>Sabit saat: stok çekmesinin 60 saniyelik kararlılık ufku testte beklenmeden geçilir.</summary>
    private sealed class Saat(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
