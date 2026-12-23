using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Hangfire;
using Hangfire.Storage.Monitoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Düzeltmeyle yarışan geç yazım gerçek SQL Server'da (spec 2026-12-22 §10 "Geç yazım süpürmesi", §18; plan Görev 8): panelin
/// Bakiye Ekle'si (<c>manual-adjustment</c>, uygulama kilidi almaz) T'yi asıl kayıt diye çözmüşken düzeltme commit eder.
/// <list type="bullet">
///   <item>T'nin bakiye satırı varsa Bakiye Ekle'nin kaydı jetona çarpar; yeniden deneme asıl kaydı yeniden çözer, delta R'ye
///   düşer.</item>
///   <item>Yoksa ekleme jetonla korunmaz, çakışmaz: para kopyada kalır, süpürme taşır. Kayıt düzeltmenin taşımasından sonra
///   ama commit'inden önce geldiyse commit'ten hemen sonraki süpürme, commit'ten sonra geldiyse beş dakika sonrasına
///   zamanlanan süpürme (Hangfire'ın koşusu; testte iş doğrudan çağrılır).</item>
/// </list>
/// Rakip istek, düzeltmenin ya da Bakiye Ekle'nin bir kaydının hemen önünde, ayrı istekte koşar (<see cref="RaceSaveHook"/>).
/// Kapatma anahtarı açıktır. Testcontainers kullandığı için canlı yayın sırasında ÇALIŞTIRILMAZ. Kimlikler ve metinler
/// üretilir, telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixLateWritesRelationalTests : IAsyncLifetime
{
    private const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

    /// <summary>Kancanın içindeki istek hiç gönderilmediyse kalan değer (durum 0): iddia onu yakalar.</summary>
    private static readonly (HttpStatusCode Status, string Body) NotSent = (0, "kancadaki istek gönderilmedi");

    private readonly SqlServerContainerFixture _sql;
    private EnabledRelationalFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixLateWritesRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new EnabledRelationalFactory(await _sql.CreateDatabaseAsync());
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Kapatma anahtarı açık <see cref="RelationalApiFactory"/>; yarış kancası (<see cref="RaceSaveHook"/>) yalnız
    /// kurulunca tetiklenir.</summary>
    private sealed class EnabledRelationalFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public RaceSaveHook Hook { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [EnabledKey] = "true" };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }

    /// <summary>
    /// T'nin bakiye satırı varken: Bakiye Ekle T'nin satırını okudu, kaydından hemen önce düzeltme commit eder (T'nin bakiyesi
    /// R'ye eklenir, satırı 0'lanır). İlk deneme T'nin satırının jetonuna çarpar; yeniden deneme izleyiciyi temizler, asıl
    /// kaydı yeniden çözer ve hareketi de deltayı da R'ye yazar: R = T + R + ekleme, T 0.
    /// </summary>
    [Fact]
    public async Task Bakiye_satiri_varken_yarisan_Bakiye_Ekle_R_ye_yazilir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await kit.BalanceAsync(wrong, 30m);
        await kit.BalanceAsync(real, 50m);
        var body = await kit.FixBodyAsync(wrong, real);
        var atAdjustmentSave = false;
        var fixedWith = NotSent;
        _factory.Hook.Once(async saving =>
        {
            atAdjustmentSave = AddsAdjustment(saving, wrong.Id);
            fixedWith = await ReadAsync(kit.PostFixAsync(wrong.Id, body));
        });

        await ExpectOkAsync(AdjustAsync(wrong, 20m));

        atAdjustmentSave.Should().BeTrue("kanca Bakiye Ekle'nin T'ye yazan kaydında tetiklendi");
        fixedWith.Status.Should().Be(HttpStatusCode.OK, fixedWith.Body);
        _factory.Hook.ConcurrencyFailures.Should().Be(1, "ilk deneme T'nin 0'lanmış satırının jetonuna çarptı");
        (await BalancesAsync(wrong, real)).Should().Be((0m, 100m), "yeniden çözme: R = T + R + ekleme");
        (await AdjustmentsAsync()).Should().Equal([(real.Id, 20m)], "hareket de R'ye yazılır");
    }

    /// <summary>
    /// T'nin bakiye satırı yokken, kayıt düzeltmenin commit'inden sonra: Bakiye Ekle T'yi asıl kayıt diye çözdü ve yeni satır
    /// açıyor; kaydından hemen önce düzeltme commit eder (commit'ten hemen sonraki süpürmesi dahil). Ekleme jetonla korunmaz,
    /// yeniden deneme olmaz: para ve hareket kopyada kalır. Düzeltmenin beş dakika sonrasına zamanladığı süpürme (testte
    /// doğrudan çağrılır) ikisini R'ye taşır: R = R + ekleme, T 0.
    /// </summary>
    [Fact]
    public async Task Bakiye_satiri_yokken_kopyaya_kalan_para_supurmeyle_R_ye_gecer()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await kit.BalanceAsync(real, 50m);
        var body = await kit.FixBodyAsync(wrong, real);
        var atRowInsert = false;
        var fixedWith = NotSent;
        _factory.Hook.Once(async saving =>
        {
            atRowInsert = OpensBalanceRow(saving, wrong.Id);
            fixedWith = await ReadAsync(kit.PostFixAsync(wrong.Id, body));
        });

        await ExpectOkAsync(AdjustAsync(wrong, 20m));

        atRowInsert.Should().BeTrue("kanca Bakiye Ekle'nin T'ye bakiye satırı açan kaydında tetiklendi");
        fixedWith.Status.Should().Be(HttpStatusCode.OK, fixedWith.Body);
        _factory.Hook.ConcurrencyFailures.Should().Be(0, "yeni satır eklemesi jetonla korunmaz, yeniden deneme olmaz");
        (await BalancesAsync(wrong, real)).Should().Be((20m, 50m),
            "ön koşul: para kopyada kaldı, commit'ten hemen sonraki süpürme kayıttan önce koştu");
        SweepSchedules(wrong.Id).Should().ContainSingle("düzeltme süpürmeyi beş dakika sonrasına zamanladı");

        await SweepAsync(wrong);

        (await BalancesAsync(wrong, real)).Should().Be((0m, 70m), "süpürme kopyadaki parayı R'ye taşır");
        (await AdjustmentsAsync()).Should().Equal([(real.Id, 20m)], "hareket de R'ye taşınır");
    }

    /// <summary>
    /// T'nin bakiye satırı yokken, kayıt düzeltmenin taşımasından sonra ama commit'inden önce, kanca K2: düzeltme T'nin
    /// referanslarını okudu ve taşıdı, R'yi ilk kayıtla yazdı; T'yi yazan ikinci kayıttan hemen önce Bakiye Ekle T'yi (henüz asıl
    /// kayıt) çözer ve yeni bakiye satırını commit eder. Düzeltmenin taşıması onu görmedi; commit'ten hemen sonraki süpürme
    /// taşır: yanıt döndüğünde para ve hareket R'dedir, zamanlanan koşu beklenmez.
    /// </summary>
    [Fact]
    public async Task Duzeltmenin_tasimasindan_sonra_gelen_para_hemen_supurmeyle_R_ye_gecer()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await kit.BalanceAsync(real, 50m);
        var body = await kit.FixBodyAsync(wrong, real);
        var (firstWritesRealOnly, secondWritesWrong) = (false, false);
        var adjustedWith = NotSent;
        _factory.Hook.Once(first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            _factory.Hook.Once(async second =>
            {
                secondWritesWrong = Writes(second, wrong.Id);
                adjustedWith = await ReadAsync(AdjustAsync(wrong, 20m));
            });
            return Task.CompletedTask;
        });

        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, body));

        (firstWritesRealOnly, secondWritesWrong).Should().Be((true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu, T'yi yazan ikinci kayıttan hemen önce koştu");
        adjustedWith.Status.Should().Be(HttpStatusCode.OK, adjustedWith.Body);
        (await BalancesAsync(wrong, real)).Should().Be((0m, 70m), "commit'ten hemen sonraki süpürme parayı R'ye taşıdı");
        (await AdjustmentsAsync()).Should().Equal([(real.Id, 20m)], "hareket de R'ye taşındı");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Panelin Bakiye Ekle'si (<c>manual-adjustment</c>, artı tutar), kiracının istemcisiyle; açıklama üretilir.</summary>
    private Task<HttpResponseMessage> AdjustAsync(WpfCustomerProjection row, decimal amount) =>
        _kit.Sales.Client.PostAsJsonAsync($"/api/panel/customers/{row.Id}/balance/manual-adjustment",
            new { amount, reason = $"ekle-{Guid.NewGuid():N}" });

    /// <summary>Kaydedilmekte olan bağlam bu satıra Bakiye Ekle hareketi ekliyor mu.</summary>
    private static bool AddsAdjustment(DbContext saving, Guid customerId) =>
        saving.ChangeTracker.Entries<CustomerBalanceTransaction>().Any(e => e.State == EntityState.Added
            && e.Entity.WpfCustomerId == customerId && e.Entity.Kind == PersonBalance.KindManualAdjustment);

    /// <summary>Kaydedilmekte olan bağlam bu satıra yeni bir bakiye satırı açıyor mu.</summary>
    private static bool OpensBalanceRow(DbContext saving, Guid customerId) =>
        saving.ChangeTracker.Entries<CustomerBalance>()
            .Any(e => e.State == EntityState.Added && e.Entity.WpfCustomerId == customerId);

    /// <summary>Kaydedilmekte olan bağlam bu satırı yazıyor mu (izlenen değişiklik; <c>Entries</c> değişiklikleri algılar).</summary>
    private static bool Writes(DbContext saving, Guid customerId) =>
        saving.ChangeTracker.Entries<WpfCustomerProjection>()
            .Any(e => e.State == EntityState.Modified && e.Entity.Id == customerId);

    /// <summary>T'nin ve R'nin bakiye tutarları (satırı yoksa 0).</summary>
    private Task<(decimal Wrong, decimal Real)> BalancesAsync(WpfCustomerProjection wrong, WpfCustomerProjection real) =>
        _kit.Sales.ReadDbAsync(async db =>
        {
            var balances = await db.CustomerBalances.AsNoTracking()
                .Where(b => b.LicenseId == _kit.LicenseId && (b.WpfCustomerId == wrong.Id || b.WpfCustomerId == real.Id))
                .ToDictionaryAsync(b => b.WpfCustomerId, b => b.Balance);
            return (balances.GetValueOrDefault(wrong.Id), balances.GetValueOrDefault(real.Id));
        });

    /// <summary>Lisansın Bakiye Ekle hareketleri: müşterisi ve tutarı.</summary>
    private async Task<List<(Guid Customer, decimal Amount)>> AdjustmentsAsync() =>
        (await _kit.Sales.ReadDbAsync(db => db.CustomerBalanceTransactions.AsNoTracking()
            .Where(t => t.LicenseId == _kit.LicenseId && t.Kind == PersonBalance.KindManualAdjustment)
            .Select(t => new { t.WpfCustomerId, t.Amount })
            .ToListAsync()))
        .Select(t => (t.WpfCustomerId, t.Amount))
        .ToList();

    /// <summary>T için Hangfire'a zamanlanmış süpürmeler.</summary>
    private List<ScheduledJobDto> SweepSchedules(Guid wrongId) =>
        _factory.Services.GetRequiredService<JobStorage>().GetMonitoringApi().ScheduledJobs(0, 1000)
            .Where(j => j.Value.Job?.Type == typeof(UsernameFixSweepJob) && j.Value.Job.Args.Contains((object)wrongId))
            .Select(j => j.Value)
            .ToList();

    /// <summary>Zamanlanmış süpürmenin koşusu (Hangfire'ın yapacağı gibi kendi DI kapsamında).</summary>
    private async Task SweepAsync(WpfCustomerProjection wrong)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<UsernameFixSweepJob>()
            .RunAsync(_kit.LicenseId, wrong.Id, CancellationToken.None);
    }

    /// <summary>Yanıtın durumu ve gövdesi; yanıt kapatılır.</summary>
    private static async Task<(HttpStatusCode Status, string Body)> ReadAsync(Task<HttpResponseMessage> request)
    {
        using var resp = await request;
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private static async Task ExpectOkAsync(Task<HttpResponseMessage> request)
    {
        var (status, body) = await ReadAsync(request);
        status.Should().Be(HttpStatusCode.OK, body);
    }
}
