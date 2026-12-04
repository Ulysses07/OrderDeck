using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Sync ucu eşzamanlılık çakışmasında partiyi 409'la reddetmez, BİR KEZ taze
/// okumayla baştan uygular (A5 — A4 kalite incelemesi: çakışmanın tipik
/// kaynağı birleştiricinin dokunduğu bir sipariş satırı). IBAN tekiline
/// çarpan kayıt da öyle (banka havalesi S3b planı Karar 21, tasarım §9).
///
/// <para>Gerçek SQL Server şart: InMemory'de kayıt işlemi yok — çakışan bir
/// SaveChanges'in o ana kadar uyguladığı satırlar geri alınmaz ve yeniden
/// deneme, yarım kalmış bir ara durumu görürdü. Burada ilk denemenin kopya
/// satırı da sipariş taşıması da işlemle birlikte geri alınır; testin
/// kanıtladığı şey yeniden denemenin ikisini de taze okumayla bir kez daha
/// yapması. Testcontainers kullandığı için canlı yayın sırasında
/// ÇALIŞTIRILMAZ.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class WpfCustomerSyncRetryTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private readonly RivalOrderWriteInterceptor _rival = new();
    private readonly RivalIbanWriteInterceptor _ibanRival = new();
    private RetryRelationalFactory _factory = null!;

    public WpfCustomerSyncRetryTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        var cs = await _sql.CreateDatabaseAsync();
        _rival.ConnectionString = cs;
        _ibanRival.ConnectionString = cs;
        _factory = new RetryRelationalFactory(cs, _rival, _ibanRival);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private sealed record RedirectBody(Guid Id, Guid CanonicalId);
    private sealed record SyncBody(int Synced, int RetroactiveMatches, List<RedirectBody> Redirects);

    private static object Item(Guid id, string username) => new
    {
        id, platform = "tiktok", username, updatedAt = DateTimeOffset.UtcNow, format = 2,
    };

    [Fact]
    public async Task Tasinan_siparis_eszamanli_degisirse_parti_bir_kez_yeniden_uygulanir()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedLicenseAsync(customerId);
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        (await client.PostAsJsonAsync(url, new { customers = new[] { Item(a, "mehmet") } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // B bilgisayarı bu kişiye kendi Id'siyle (b) daha önce sipariş göndermiş.
        var orderId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(new Order
            {
                Id = orderId, LicenseId = licenseId, CustomerId = b.ToString("N"),
                Platform = "tiktok", Username = "Mehmet", MessageText = "A1", Price = 10m,
                AddedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        // b kopya olarak bağlanırken birleştirici siparişi asıl kayda taşır.
        // Sync okuduktan SONRA, kaydetmeden ÖNCE eşzamanlı bir orders/sync aynı
        // siparişi günceller (fiyat + SyncVersion++): ilk kayıt çakışır.
        _rival.Arm(orderId, rivalPrice: 25m);

        var resp = await client.PostAsJsonAsync(url, new { customers = new[] { Item(b, "Mehmet") } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "tek çakışma bir kez taze okumayla yeniden denenir");
        _rival.Fired.Should().BeTrue("rakip yazım gerçekten araya girdi");
        _rival.SavesWithMovedOrder.Should().Be(2, "ilk kayıt çakıştı, yeniden deneme indi");
        var body = await resp.Content.ReadFromJsonAsync<SyncBody>();
        body!.Synced.Should().Be(1);
        body.Redirects.Should().ContainSingle("ilk denemenin yönlendirmesi yanıtta birikmemeli")
            .Which.Should().Be(new RedirectBody(b, a));

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var order = await vdb.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
        order.CustomerId.Should().Be(a.ToString("N"), "yeniden deneme siparişi asıl kayda taşıdı");
        order.Price.Should().Be(25m, "eşzamanlı yazanın değeri kaldı: taşıma taze satıra uygulandı");
        order.SyncVersion.Should().Be(1, "birleştirici jetonu artırmaz; değer rakibin yazdığı");
        // Kopya varsayılan sorgulardan gizli (A5b) — burada açıkça istenir.
        var rows = await vdb.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.LicenseId == licenseId).ToListAsync();
        rows.Should().HaveCount(2, "ilk denemenin kopya satırı geri alındı, yeniden deneme bir kez ekledi");
        rows.Single(p => p.Id == b).MergedIntoId.Should().Be(a);
    }

    /// <summary>
    /// Karar 21 (tasarım §9): devralmada geçici satırın (S) IBAN bağı yayıncının yeni satırına (W) taşınır. Senkron okuduktan
    /// SONRA, kaydetmeden ÖNCE başka bir yazım W'ye aynı özetli bağ öğretir: ilk kayıt geniş IBAN tekiline
    /// (<see cref="CustomerIbanIndex"/>) 2601'le çarpar, işlem geri alınır. Parti taze okumayla bir kez daha uygulanır;
    /// birleştirici bu kez ikizi görür ve tek bağa indirir (eski bağ kalır, CustomerIdentityMerger.PreferBond). Yakalanmasa
    /// 500 dönerdi, istemci aynı partiyi sonsuza dek yeniden gönderirdi. Yapay: bugünkü akışlarda bu hataya yalnız birleştirme
    /// işi çarpar, senkron için savunmadır.
    /// </summary>
    [Fact]
    public async Task Iban_tekiline_eszamanli_ogretilen_cift_yeniden_denemede_tekillesir_200()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedLicenseAsync(customerId);
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var username = $"u-{Guid.NewGuid():N}";
        var provisionalId = Guid.NewGuid();
        var bondId = Guid.NewGuid();
        var learnedAt = DateTimeOffset.UtcNow.AddDays(-10);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            // Shopper'ın açtığı geçici satır ve dekont onayıyla öğrenilmiş bağı.
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = provisionalId, LicenseId = licenseId, Platform = "tiktok", Username = username,
                CreatedByShopper = true, UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = bondId, LicenseId = licenseId, WpfCustomerId = provisionalId, IbanHash = hash, IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = learnedAt, LastConfirmedAt = learnedAt,
            });
            await db.SaveChangesAsync();
        }
        var w = Guid.NewGuid();
        _ibanRival.Arm(licenseId, w, hash);

        // Harf farkı bilerek: devralma kimlik anahtarıyla eşleşir (IdentityKeyOf küçük harfe indirir).
        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { Item(w, username.ToUpperInvariant()) } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        _ibanRival.Fired.Should().BeTrue("rakip yazım gerçekten araya girdi");
        _ibanRival.Violations.Should().Be(1, "ilk kayıt IBAN tekiline çarptı, yeniden deneme indi");
        (await resp.Content.ReadFromJsonAsync<SyncBody>())!.Redirects.Should().BeEmpty("devralmada W asıl kayıt");

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var bond = (await vdb.CustomerIbanMemories.AsNoTracking()
                .Where(m => m.LicenseId == licenseId && m.IbanHash == hash).ToListAsync())
            .Should().ContainSingle("yeniden deneme ikizi tekilleştirdi").Subject;
        bond.WpfCustomerId.Should().Be(w);
        bond.Id.Should().Be(bondId, "eski bağ kalır: Id'si ve öğreten havalesi değişmez");
        (await vdb.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == provisionalId))
            .MergedIntoId.Should().Be(w, "geçici satır yayıncının satırına devredildi");
    }

    private async Task<Guid> SeedLicenseAsync(Guid customerId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            // LicenseKey HasMaxLength(40) — gerçek SQL'de tam Guid taşar.
            LicenseKey = "sync-retry-" + Guid.NewGuid().ToString("N")[..12],
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = now,
            ExpiresAt = now.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>
    /// İzleyicide taşınmış (Modified) hedef sipariş varken koşan her kaydetmeyi
    /// sayar; İLKİNDE siparişi AYRI bir bağlamdan günceller — gerçek bir
    /// eşzamanlı orders/sync yazımı gibi fiyatı değiştirip SyncVersion'ı artırır.
    /// SavingChangesAsync, EF kayıt işlemini açmadan ÖNCE koşar: rakip yazım
    /// commit olur, sync'in UPDATE'i eski jetonla 0 satıra düşer →
    /// DbUpdateConcurrencyException → işlem geri alınır. Rakip bağlam bu
    /// interceptor'ı taşımaz, kendini yeniden tetiklemez.
    /// </summary>
    private sealed class RivalOrderWriteInterceptor : SaveChangesInterceptor
    {
        private Guid? _orderId;
        private decimal _rivalPrice;
        private int _fired;
        private int _saves;

        public string ConnectionString { get; set; } = "";
        public bool Fired => Volatile.Read(ref _fired) == 1;
        public int SavesWithMovedOrder => Volatile.Read(ref _saves);

        public void Arm(Guid orderId, decimal rivalPrice)
        {
            _rivalPrice = rivalPrice;
            _orderId = orderId;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_orderId is { } id
                && eventData.Context is { } ctx
                && ctx.ChangeTracker.Entries<Order>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.Id == id))
            {
                Interlocked.Increment(ref _saves);
                if (Interlocked.Exchange(ref _fired, 1) == 0)
                {
                    await using var rival = new LicenseDbContext(
                        new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(ConnectionString).Options);
                    var order = await rival.Orders.SingleAsync(o => o.Id == id, cancellationToken);
                    order.Price = _rivalPrice;
                    order.SyncVersion++;
                    order.UpdatedAt = DateTimeOffset.UtcNow;
                    await rival.SaveChangesAsync(cancellationToken);
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Bağı W'ye taşıyan kayıtta (izleyicide WpfCustomerId'si W olan değişmiş bir IBAN bağı) EF kayıt işlemini açmadan ÖNCE,
    /// AYRI bir bağlamdan W'ye aynı özetli bağ yazar: okumadan sonra eşzamanlı öğretilen çift. Rakip commit olur, taşımanın
    /// UPDATE'i geniş tekile 2601'le çarpar, işlem geri alınır. Tek sefer; rakip bağlam bu kesmeciyi taşımaz. Çarpmaları
    /// SaveChangesFailedAsync sayar: tekil ihlali (jeton çakışmasının tersine) o olaya uğrar.
    /// </summary>
    private sealed class RivalIbanWriteInterceptor : SaveChangesInterceptor
    {
        private (Guid LicenseId, Guid WpfCustomerId, string IbanHash)? _target;
        private int _fired;
        private int _violations;

        public string ConnectionString { get; set; } = "";
        public bool Fired => Volatile.Read(ref _fired) == 1;
        public int Violations => Volatile.Read(ref _violations);

        public void Arm(Guid licenseId, Guid wpfCustomerId, string ibanHash) => _target = (licenseId, wpfCustomerId, ibanHash);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_target is { } t
                && eventData.Context is { } ctx
                && ctx.ChangeTracker.Entries<CustomerIbanMemory>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.WpfCustomerId == t.WpfCustomerId)
                && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await using var rival = new LicenseDbContext(
                    new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(ConnectionString).Options);
                var now = DateTimeOffset.UtcNow;
                rival.CustomerIbanMemories.Add(new CustomerIbanMemory
                {
                    Id = Guid.NewGuid(), LicenseId = t.LicenseId, WpfCustomerId = t.WpfCustomerId, IbanHash = t.IbanHash,
                    IbanMasked = "TR..", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = now, LastConfirmedAt = now,
                });
                await rival.SaveChangesAsync(cancellationToken);
            }

            return result;
        }

        public override Task SaveChangesFailedAsync(
            DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is DbUpdateException ex && CustomerIbanIndex.IsViolation(ex))
                Interlocked.Increment(ref _violations);
            return Task.CompletedTask;
        }
    }

    private sealed class RetryRelationalFactory(string connectionString, params IInterceptor[] interceptors)
        : RelationalApiFactory(connectionString)
    {
        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt)
            => opt.AddInterceptors(interceptors);
    }
}
