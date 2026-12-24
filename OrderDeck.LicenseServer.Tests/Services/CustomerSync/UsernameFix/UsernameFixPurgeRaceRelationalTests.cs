using System.Net;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.ShopperPayments;
using OrderDeck.LicenseServer.Services.Shoppers;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// KVKK silmesi ile yazım düzeltmesinin serileşmesi gerçek SQL Server'da (bütün dal düzeltmesi W8A madde 1, w8 incelemesi
/// R2-1). Düzeltme müşteri kilidinden ÖNCE lisansın banka karar kilidini paylaşımlı kipte alır, silme aynı kaynağı özel tutar
/// (<c>BankDecisionAppLock</c>): düzeltme silmenin okuması ile kaydı arasına giremez.
/// <list type="bullet">
///   <item>Silme kilidi tutarken gelen düzeltme bekler; silme commit edince R'yi silinmiş ve değişmiş okur, 409 alır. R'ye
///   T'nin alanları yazılmaz, T'nin IBAN bağı R'ye taşınmaz (T'de kalır).</item>
///   <item>Düzeltme kilidi tutarken gelen silme bekler; düzeltme commit edince silme R'nin düzeltmeden gelen alanlarını ve
///   T'den R'ye taşınan IBAN bağını da görür ve siler.</item>
/// </list>
/// Rakip istek, ötekinin bir kaydının hemen önünde (<see cref="RaceSaveHook"/>) arka planda başlar; beklemesi SQL Server'dan
/// okunur (<see cref="AppLockWaiterProbe"/>). Silme ayrı bir bağlamla, uygulamanın servisinden kurulur; düzeltme uçtan.
/// Kilit bütçesi geniştir (<see cref="WideLockTimeout"/>): bekleyen düzeltme yük altında yanlış nedenle <c>busy</c> almasın.
/// Önce sonuç, en sonda bekleme iddia edilir. Kapatma anahtarı açıktır. Testcontainers kullandığı için canlı yayın sırasında
/// ÇALIŞTIRILMAZ. Kimlikler, özetler ve metinler üretilir, telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixPurgeRaceRelationalTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private PurgeRaceFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixPurgeRaceRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new PurgeRaceFactory(_cs);
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Ortak yarış fabrikası (<see cref="UsernameFixRaceFactory"/>) ve geniş kilit bütçesi.</summary>
    private sealed class PurgeRaceFactory(string connectionString) : UsernameFixRaceFactory(connectionString)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?>(base.ExtraConfig.Concat(WideLockConfig));
    }

    /// <summary>
    /// Silme kilidi tutarken düzeltme gelir: silme R'yi okudu, kaydından hemen önce (kanca) T → R düzeltmesi gönderilir.
    /// Düzeltme silmenin karar kilidinde bekler; silme R'yi (telefonu ve adı boş okunan sohbet satırı) siler ve commit eder.
    /// Düzeltme kilit altında R'yi silinmiş ve sürümü değişmiş okur: 409 <c>stale</c>, hiçbir şey yazılmaz. Kilit olmasaydı
    /// düzeltme silmenin okumasından sonra commit eder, T'nin telefonu ve adı silinmiş R'de, T'den taşınan IBAN bağı R'de
    /// kalırdı (silme okuduğu kümeyi siler).
    /// </summary>
    [Fact]
    public async Task Silme_kilidi_tutarken_gelen_duzeltme_bekler_silinen_R_ye_yazmaz()
    {
        var s = await SeedAsync();
        var body = await _kit.FixBodyAsync(s.Wrong, s.Real);
        var purgeHook = new RaceSaveHook();
        Task<HttpResponseMessage>? fix = null;
        var fixWaited = false;
        purgeHook.Once(async () =>
        {
            fix = _kit.PostFixAsync(s.Wrong.Id, body);
            fixWaited = await WaitsOnLockAsync(fix);
        });

        var result = await PurgeAsync(s.ShopperId, purgeHook);
        fix.Should().NotBeNull("kanca düzeltmeyi silmenin kaydından önce gönderdi");
        using var resp = await fix!.WaitAsync(WaitLimit);

        result.Should().NotBeNull();
        var real = await _kit.ReloadAsync(s.Real);
        real.PurgedAt.Should().NotBeNull("silme R'yi sildi");
        (real.Phone, real.FullName).Should().Be(((string?)null, (string?)null),
            "düzeltmenin T'den dolduracağı alanlar silinen R'ye yazılmadı");
        (await BondOwnersAsync(s.IbanHash)).Should().Equal([s.Wrong.Id],
            "T'nin IBAN bağı R'ye taşınmadı: düzeltme silmeden sonra okudu ve reddedildi");
        (await _kit.ReloadAsync(s.Wrong)).MergedIntoId.Should().BeNull("düzeltme hiçbir şey yazmadı");
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        (await SalesCommandTestKit.ProblemAsync(resp)).GetProperty("title").GetString().Should().Be("stale",
            "R önizlemeden sonra değişti (silindi)");
        fixWaited.Should().BeTrue("düzeltme silmenin karar kilidinde bekledi");
    }

    /// <summary>
    /// Düzeltme kilidi tutarken silme gelir: düzeltmenin ilk kaydından (R) hemen önce (kanca) R'ye bağlı Shopper'ın silmesi
    /// başlar ve düzeltmenin karar kilidinde bekler. Düzeltme R'ye T'nin telefonunu ve adını yazar, T'nin IBAN bağını R'ye
    /// taşır, commit eder (200). Silme kilidi alınca kapsamını yeniden okur: R'nin düzeltmeden gelen alanları ve taşınan bağ
    /// da silinir. Kilit olmasaydı silme beklemez, R'yi düzeltmeden önce siler ve düzeltmenin ilk kaydı R'nin silinmiş
    /// jetonunda düşerdi (409).
    /// </summary>
    [Fact]
    public async Task Duzeltme_karar_kilidini_tutarken_silme_bekler_duzeltmenin_yazdiklarini_da_siler()
    {
        var s = await SeedAsync();
        var body = await _kit.FixBodyAsync(s.Wrong, s.Real);
        Task<ShopperPurgeResult?>? purge = null;
        var (atRealSave, purgeWaited) = (false, false);
        _factory.Hook.Once(async first =>
        {
            atRealSave = first.ChangeTracker.Entries<WpfCustomerProjection>()
                .Any(e => e.State == EntityState.Modified && e.Entity.Id == s.Real.Id);
            purge = Task.Run(() => PurgeAsync(s.ShopperId, hook: null));
            purgeWaited = await WaitsOnLockAsync(purge);
        });

        using var resp = await _kit.PostFixAsync(s.Wrong.Id, body);
        purge.Should().NotBeNull("kanca silmeyi düzeltmenin ilk kaydından önce başlattı");
        var result = await purge!.WaitAsync(WaitLimit);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        result.Should().NotBeNull();
        (await _kit.ReloadAsync(s.Wrong)).MergedIntoId.Should().Be(s.Real.Id, "düzeltme commit etti");
        var real = await _kit.ReloadAsync(s.Real);
        real.PurgedAt.Should().NotBeNull("silme R'yi sildi");
        (real.Phone, real.FullName).Should().Be(((string?)null, (string?)null),
            "düzeltmenin T'den R'ye yazdığı telefon ve ad da silindi");
        (await BondOwnersAsync(s.IbanHash)).Should().BeEmpty("T'den R'ye taşınan IBAN bağı silindi");
        atRealSave.Should().BeTrue("kanca düzeltmenin R'yi yazan ilk kaydında tetiklendi");
        purgeWaited.Should().BeTrue("silme düzeltmenin karar kilidinde bekledi");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Düzeltmenin T'si (telefonu, adı ve IBAN bağı var), R'si (sohbet satırı: telefonu ve adı yok) ve R'ye bağlı,
    /// silinecek Shopper. R'nin adıyla bağlıdır; telefonu T'ninkinden farklıdır.</summary>
    private sealed record Seed(WpfCustomerProjection Wrong, WpfCustomerProjection Real, Guid ShopperId, string IbanHash);

    private async Task<Seed> SeedAsync()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone, shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        await kit.Sales.WithDbAsync(db =>
        {
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, WpfCustomerId = wrong.Id, IbanHash = hash,
                IbanMasked = "TR**", LearnedFrom = IbanMemorySource.HumanApproval,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-3),
            });
            return Task.CompletedTask;
        });
        var shopper = await kit.ShopperAsync(NewPhone(phone));
        await kit.LinkAsync(shopper, real.Platform, real.Username, real.Id);
        return new Seed(wrong, real, shopper, hash);
    }

    /// <summary>Uygulamanın silme servisi, ayrı bir bağlamla (silme talepleri sayfasının yaptığı gibi); kanca verilirse
    /// silmenin kaydının hemen önünde koşar.</summary>
    private async Task<ShopperPurgeResult?> PurgeAsync(Guid shopperId, IInterceptor? hook)
    {
        await using var db = NewDb(hook);
        var purge = new ShopperPurgeService(db, new StubShopperPaymentStorage(), Options.Create(new SalesSyncOptions()),
            NullLogger<ShopperPurgeService>.Instance);
        return await purge.PurgeAsync(shopperId, CancellationToken.None);
    }

    /// <summary>Verilen özetin IBAN bağlarının müşterileri.</summary>
    private Task<List<Guid>> BondOwnersAsync(string hash) =>
        _kit.Sales.ReadDbAsync(db => db.CustomerIbanMemories.AsNoTracking()
            .Where(m => m.LicenseId == _kit.LicenseId && m.IbanHash == hash)
            .Select(m => m.WpfCustomerId)
            .ToListAsync());

    /// <summary>İstek bitmeden bu veritabanında bekleyen bir uygulama kilidi isteği görüldü mü; istek bekleyen görülmeden
    /// biterse false.</summary>
    private async Task<bool> WaitsOnLockAsync(Task request)
    {
        using var stop = new CancellationTokenSource();
        var probe = AppLockWaiterProbe.WaitForWaiterAsync(_cs, WaitLimit, stop.Token);
        if (await Task.WhenAny(probe, request) == probe) return await probe;
        stop.Cancel();
        try
        {
            await probe;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SqlException)
        {
            // Yoklama durduruldu; sonuç zaten belli.
        }
        return false;
    }

    private LicenseDbContext NewDb(IInterceptor? interceptor)
    {
        var opt = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_cs);
        if (interceptor is not null) opt.AddInterceptors(interceptor);
        return new LicenseDbContext(opt.Options);
    }
}
