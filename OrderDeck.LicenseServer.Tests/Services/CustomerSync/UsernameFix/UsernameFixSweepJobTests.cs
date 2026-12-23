using System.Net;
using FluentAssertions;
using Hangfire;
using Hangfire.Storage.Monitoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin geç yazım süpürmesi (<see cref="UsernameFixSweepJob"/>; spec 2026-12-22 §10 "Geç yazım süpürmesi", plan
/// Görev 8), InMemory. Düzeltmeden sonra T'ye düşmüş referanslar (sipariş, kargo dosyası, bakiye ve hareketi, ödeme) T'nin
/// güncel asıl kaydına taşınır, R sonradan başka bir kayda birleştiyse onunkine. Süpürme tekrarlanabilir; kopya olmayan Id'ye
/// hiçbir şey yazmaz. Başarılı düzeltme süpürmeyi beş dakika sonrasına bir kez zamanlar. Geç yazımlar düzeltmenin
/// commit'inden sonra doğrudan veritabanına yazılır: kilit almayan bir yazıcının T'yi commit'ten önce çözüp sonra yazması
/// gibi. Bakiye Ekle'nin düzeltmeyle yarışının kendisi gerçek SQL'de (<see cref="UsernameFixLateWritesRelationalTests"/>).
/// Kapatma anahtarı açıktır. Kişisel veri yoktur: adlar kimliklerden üretilir, telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
public sealed class UsernameFixSweepJobTests : IClassFixture<UsernameFixSweepJobTests.EnabledFactory>
{
    /// <summary>Kapatma anahtarının yapılandırma anahtarı (ortamda <c>CustomerUsernameFix__Enabled</c>).</summary>
    private const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

    private readonly EnabledFactory _factory;

    public UsernameFixSweepJobTests(EnabledFactory factory) => _factory = factory;

    /// <summary>Kapatma anahtarı açık <see cref="ApiFactory"/>.</summary>
    public sealed class EnabledFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [EnabledKey] = "true" };
    }

    /// <summary>
    /// Süpürme tekrarlanabilir (spec §10: "İkisi de tekrarlanabilir"): ilk koşu T'ye düşmüş geç yazımları R'ye taşır, ikinci
    /// koşu taşınacak bir şey bulmaz. Sonuç aynı kalır, bakiye iki kez eklenmez.
    /// </summary>
    [Fact]
    public async Task Supurme_iki_kez_kosunca_sonuc_degismez()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await kit.BalanceAsync(real, 50m);
        await FixAsync(kit, wrong, real);
        await LateWritesAsync(kit, wrong);

        await SweepAsync(kit, wrong.Id);
        var once = await PlacesAsync(kit, wrong, real);

        once.Should().BeEquivalentTo(
            new Places([Hex(real)], [Hex(real)], [real.Id], [real.Id],
                new Dictionary<Guid, decimal> { [wrong.Id] = 0m, [real.Id] = 70m }),
            "ilk koşu geç yazımları R'ye taşır");

        await SweepAsync(kit, wrong.Id);

        (await PlacesAsync(kit, wrong, real)).Should().BeEquivalentTo(once,
            "ikinci koşu taşınacak bir şey bulmaz: referanslar yerinde, bakiye iki kez eklenmez");
    }

    /// <summary>
    /// Review Focus 5: düzeltmeden sonra R başka bir kayda (S) birleşti; T'nin zinciri T → R → S. Süpürme T'nin güncel asıl
    /// kaydını zincirle çözer ve geç yazımları S'ye taşır, kopya olan R'ye değil.
    /// </summary>
    [Fact]
    public async Task Supurme_R_baska_kayda_birlesmisse_guncel_asil_kayda_tasir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var survivor = await kit.RowAsync();
        await kit.BalanceAsync(survivor, 40m);
        await FixAsync(kit, wrong, real);
        await kit.UpdateAsync(real, r =>
        {
            r.ScrubPersonal();
            r.MergedIntoId = survivor.Id;
        });
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id, "ön koşul: T'nin zinciri R'den geçer");
        await LateWritesAsync(kit, wrong);

        await SweepAsync(kit, wrong.Id);

        (await PlacesAsync(kit, wrong, real, survivor)).Should().BeEquivalentTo(
            new Places([Hex(survivor)], [Hex(survivor)], [survivor.Id], [survivor.Id],
                new Dictionary<Guid, decimal> { [wrong.Id] = 0m, [survivor.Id] = 60m }),
            "geç yazımlar T'nin güncel asıl kaydına (S) taşınır; R'de bakiye satırı açılmaz");
    }

    /// <summary>
    /// Süpürme yalnız kopya için çalışır: asıl kaydın ya da bilinmeyen bir Id'nin süpürmesi hiçbir satır yazmaz, damga dahil
    /// (sipariş ve dosyanın <c>UpdatedAt</c>'i, bakiye satırının jetonu).
    /// </summary>
    [Fact]
    public async Task Kopya_olmayan_Id_icin_supurme_hicbir_sey_yazmaz()
    {
        var kit = await CreateAsync(_factory);
        var row = await kit.RowAsync(phone: NewPhone());
        await LateWritesAsync(kit, row);
        var before = await StoredAsync(kit);

        await SweepAsync(kit, row.Id);
        await SweepAsync(kit, Guid.NewGuid());

        (await StoredAsync(kit)).Should().BeEquivalentTo(before, "asıl kaydın ve bilinmeyen Id'nin süpürmesi yazmaz");
        (await kit.ReloadAsync(row)).MergedIntoId.Should().BeNull();
    }

    /// <summary>
    /// Başarılı düzeltme süpürmeyi beş dakika sonrasına bir kez zamanlar (spec §10, §20): iş lisansı ve T'yi taşır, Hangfire'ın
    /// kendi kapsamında koşar. Aynı isteğin tekrarı (ilk sonucu alır, hiçbir şey yazmaz) yeni iş zamanlamaz.
    /// </summary>
    [Fact]
    public async Task Basarili_duzeltme_5_dakika_sonrasina_bir_is_zamanlar()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        var before = DateTime.UtcNow;

        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, body));
        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, body));

        var scheduled = SweepSchedules(wrong.Id);
        scheduled.Should().ContainSingle("başarılı düzeltme süpürmeyi bir kez zamanlar; tekrarı zamanlamaz");
        scheduled[0].Job.Method.Name.Should().Be(nameof(UsernameFixSweepJob.RunAsync));
        scheduled[0].Job.Args.Take(2).Should().Equal(new object[] { kit.LicenseId, wrong.Id }, "iş lisansı ve T'yi taşır");
        scheduled[0].EnqueueAt.Should().BeOnOrAfter(before + UsernameFixSweepJob.Delay, "beş dakika sonrasına");
        scheduled[0].EnqueueAt.Should().BeBefore(DateTime.UtcNow + UsernameFixSweepJob.Delay + TimeSpan.FromMinutes(1));
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Lisansın referanslarının kaydedilmiş yerleri (<see cref="PlacesAsync"/>).</summary>
    /// <param name="Orders">Siparişlerin müşterisi ("N" hex).</param>
    /// <param name="Files">Kargo dosyalarının müşterisi ("N" hex).</param>
    /// <param name="Transactions">Bakiye hareketlerinin müşterisi.</param>
    /// <param name="Payments">Ödemelerin müşterisi.</param>
    /// <param name="Balances">Verilen satırların bakiye satırları: müşteri → tutar (satırı olmayan yok).</param>
    private sealed record Places(
        IReadOnlyList<string> Orders, IReadOnlyList<string> Files, IReadOnlyList<Guid> Transactions,
        IReadOnlyList<Guid?> Payments, IReadOnlyDictionary<Guid, decimal> Balances);

    /// <summary>Lisansın satırlarının kaydedilmiş hâli, izlenmeden (<see cref="StoredAsync"/>).</summary>
    private sealed record Stored(
        IReadOnlyList<Order> Orders, IReadOnlyList<Shipment> Files, IReadOnlyList<CustomerBalance> Balances,
        IReadOnlyList<CustomerBalanceTransaction> Transactions, IReadOnlyList<Payment> Payments);

    /// <summary>T → R düzeltmesi, panelin akışıyla (önizleme, sonra gönderim); 200 beklenir.</summary>
    private static async Task FixAsync(UsernameFixTestKit kit, WpfCustomerProjection wrong, WpfCustomerProjection real) =>
        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

    /// <summary>
    /// Satıra düşmüş geç yazımlar, kilit almayan yazıcıların bıraktığı gibi: 100'lük bir sipariş ve onu taşıyan açık kargo
    /// dosyası, 20'lik bakiye (satırın bakiye satırı yoktu: yeni satır) ve onun hareketi, onaylı bir ödeme.
    /// </summary>
    private static async Task LateWritesAsync(UsernameFixTestKit kit, WpfCustomerProjection row)
    {
        var order = await kit.OrderAsync(row);
        await kit.FileAsync(row, ShipmentStatus.Pending, order);
        await kit.BalanceAsync(row, 20m);
        await kit.BalanceTransactionAsync(row, 20m);
        await kit.PaymentAsync(row);
    }

    /// <summary>Süpürmenin koşusu (Hangfire'ın yapacağı gibi kendi DI kapsamında).</summary>
    private async Task SweepAsync(UsernameFixTestKit kit, Guid wrongId)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<UsernameFixSweepJob>()
            .RunAsync(kit.LicenseId, wrongId, CancellationToken.None);
    }

    /// <summary>Lisansın sipariş, dosya, hareket ve ödemelerinin müşterileri; verilen satırların bakiyeleri.</summary>
    private static Task<Places> PlacesAsync(UsernameFixTestKit kit, params WpfCustomerProjection[] rows)
    {
        var ids = rows.Select(r => r.Id).ToList();
        return kit.Sales.ReadDbAsync(async db => new Places(
            await db.Orders.AsNoTracking().Where(o => o.LicenseId == kit.LicenseId).Select(o => o.CustomerId).ToListAsync(),
            await db.Shipments.AsNoTracking().Where(s => s.LicenseId == kit.LicenseId).Select(s => s.CustomerId).ToListAsync(),
            await db.CustomerBalanceTransactions.AsNoTracking().Where(t => t.LicenseId == kit.LicenseId)
                .Select(t => t.WpfCustomerId).ToListAsync(),
            await db.Payments.AsNoTracking().Where(p => p.LicenseId == kit.LicenseId).Select(p => p.WpfCustomerId).ToListAsync(),
            await db.CustomerBalances.AsNoTracking()
                .Where(b => b.LicenseId == kit.LicenseId && ids.Contains(b.WpfCustomerId))
                .ToDictionaryAsync(b => b.WpfCustomerId, b => b.Balance)));
    }

    /// <summary>Lisansın siparişleri, dosyaları, bakiye satırları, hareketleri ve ödemeleri, bütün alanlarıyla.</summary>
    private static Task<Stored> StoredAsync(UsernameFixTestKit kit) =>
        kit.Sales.ReadDbAsync(async db => new Stored(
            await db.Orders.AsNoTracking().Where(o => o.LicenseId == kit.LicenseId).ToListAsync(),
            await db.Shipments.AsNoTracking().Where(s => s.LicenseId == kit.LicenseId).ToListAsync(),
            await db.CustomerBalances.AsNoTracking().Where(b => b.LicenseId == kit.LicenseId).ToListAsync(),
            await db.CustomerBalanceTransactions.AsNoTracking().Where(t => t.LicenseId == kit.LicenseId).ToListAsync(),
            await db.Payments.AsNoTracking().Where(p => p.LicenseId == kit.LicenseId).ToListAsync()));

    /// <summary>T için Hangfire'a zamanlanmış süpürmeler.</summary>
    private List<ScheduledJobDto> SweepSchedules(Guid wrongId) =>
        _factory.Services.GetRequiredService<JobStorage>().GetMonitoringApi().ScheduledJobs(0, 1000)
            .Where(j => j.Value.Job?.Type == typeof(UsernameFixSweepJob) && j.Value.Job.Args.Contains((object)wrongId))
            .Select(j => j.Value)
            .ToList();

    private static async Task ExpectOkAsync(Task<HttpResponseMessage> request)
    {
        using var resp = await request;
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }
}
