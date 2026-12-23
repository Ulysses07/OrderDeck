using System.Net;
using System.Reflection;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage.Monitoring;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin geç yazım süpürmesi (<see cref="UsernameFixSweepJob"/>; spec 2026-12-22 §10 "Geç yazım süpürmesi", plan
/// Görev 8), InMemory. Düzeltmeden sonra T'ye düşmüş referanslar (sipariş, kargo dosyası, bakiye ve hareketi, ödeme) T'nin
/// güncel asıl kaydına taşınır, R sonradan başka bir kayda birleştiyse onunkine. Taşınan Shopper bağı asıl kaydın güncel
/// telefonuna karşı yeniden kanıtlanır (spec §12). Süpürme tekrarlanabilir; kopya olmayan Id'ye hiçbir şey yazmaz. Başarılı
/// düzeltme süpürmeyi beş dakika sonrasına bir kez, hemen süpürmeden önce zamanlar; zamanlanmış iş üç kez yeniden denenir.
/// Zamanlama ya da hemen süpürme düşerse yanıt 200 kalır, uygulama tek uyarı yazar.
/// Geç yazımlar düzeltmenin commit'inden sonra doğrudan veritabanına yazılır: kilit almayan bir yazıcının T'yi commit'ten
/// önce çözüp sonra yazması gibi. Bakiye Ekle'nin düzeltmeyle yarışının kendisi gerçek SQL'de
/// (<see cref="UsernameFixLateWritesRelationalTests"/>). Kapatma anahtarı açıktır. Kişisel veri yoktur: adlar kimliklerden
/// üretilir, telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
public sealed class UsernameFixSweepJobTests : IClassFixture<UsernameFixSweepJobTests.EnabledFactory>
{
    /// <summary>Kapatma anahtarının yapılandırma anahtarı (ortamda <c>CustomerUsernameFix__Enabled</c>).</summary>
    private const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

    private readonly EnabledFactory _factory;

    public UsernameFixSweepJobTests(EnabledFactory factory)
    {
        _factory = factory;
        // Fabrika sınıfın testlerince paylaşılır: önceki testten kurulu kalmış kanca bu testi etkilemesin.
        _factory.Hook.Disarm();
    }

    /// <summary>Kapatma anahtarı açık <see cref="ApiFactory"/>; kayıt kancası (<see cref="RaceSaveHook"/>) yalnız kurulunca
    /// tetiklenir, günlük satırları toplanır (<see cref="LogRecorderProvider"/>).</summary>
    public sealed class EnabledFactory : ApiFactory
    {
        public RaceSaveHook Hook { get; } = new();

        public LogRecorderProvider Log { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [EnabledKey] = "true" };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureLogging(l => l.AddProvider(Log));
        }
    }

    /// <summary><see cref="EnabledFactory"/> gibi, ama Hangfire istemcisi kuyruğa alamaz: zamanlama
    /// <see cref="BackgroundJobClientException"/> atar, sarılan nedenin iletisi üretilir (<see cref="CauseMessage"/>). Testin
    /// kendi örneğidir.</summary>
    private sealed class FailingScheduleFactory : ApiFactory
    {
        public static readonly string CauseMessage = $"kuyruk-arizasi-{Guid.NewGuid():N}";

        public RaceSaveHook Hook { get; } = new();

        public LogRecorderProvider Log { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [EnabledKey] = "true" };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureLogging(l => l.AddProvider(Log));
            builder.ConfigureTestServices(s =>
            {
                s.RemoveAll<IBackgroundJobClient>();
                s.AddSingleton<IBackgroundJobClient, FailingJobClient>();
            });
        }

        private sealed class FailingJobClient : IBackgroundJobClient
        {
            public string Create(Job job, IState state) =>
                throw new BackgroundJobClientException("Zamanlama başarısız.", new InvalidOperationException(CauseMessage));

            public bool ChangeState(string jobId, IState state, string expectedState) => true;
        }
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
    /// (sipariş ve dosyanın <c>UpdatedAt</c>'i, bakiye satırının jetonu). Koruma gözlenebilir: iş taşımaya hiç girmeden
    /// "atlandı" satırını yazar. Taşımanın kendisi de T → T'de hiçbir şey yazmazdı; satır olmasa koruma kalksa da bu test yeşil
    /// kalırdı.
    /// </summary>
    [Fact]
    public async Task Kopya_olmayan_Id_icin_supurme_hicbir_sey_yazmaz()
    {
        var kit = await CreateAsync(_factory);
        var row = await kit.RowAsync(phone: NewPhone());
        var unknown = Guid.NewGuid();
        await LateWritesAsync(kit, row);
        var before = await StoredAsync(kit);

        await SweepAsync(kit, row.Id);
        await SweepAsync(kit, unknown);

        (await StoredAsync(kit)).Should().BeEquivalentTo(before, "asıl kaydın ve bilinmeyen Id'nin süpürmesi yazmaz");
        (await kit.ReloadAsync(row)).MergedIntoId.Should().BeNull();
        foreach (var id in new[] { row.Id, unknown })
            SweepEntriesOf(id).Should().ContainSingle(e => e.Level == LogLevel.Information && e.Message.Contains("atlandı"),
                "kopya olmayan Id'nin süpürmesi taşımaya girmeden atlanır");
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

    /// <summary>
    /// Süpürmenin taşıdığı Shopper bağı asıl kaydın güncel telefonuna karşı yeniden kanıtlanır (spec §12, B11; düzeltmenin
    /// kuralı): düzeltmeden sonra R'nin telefonu itişle değişti, kilit almayan bağlama yolları T'ye iki bağ yazdı. R'nin yeni
    /// telefonunu doğrulamış Shopper'ın bağı ve dekontu R'ye geçer. Eski telefonla (T'nin ve R'nin düzeltmedeki telefonu)
    /// doğrulamış Shopper'ın bağı beklemeye düşer, müşterisini o bağdan almış dekontu müşterisiz kalır.
    /// </summary>
    [Fact]
    public async Task Tasinan_bag_asil_kaydin_guncel_telefonuna_karsi_yeniden_kanitlanir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var oldPhone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, oldPhone);
        var real = await kit.RowAsync(realName);
        await FixAsync(kit, wrong, real);
        (await kit.ReloadAsync(real)).Phone.Should().Be(oldPhone, "ön koşul: R'nin telefonu düzeltmede T'den geldi");
        var newPhone = NewPhone(oldPhone);
        await kit.UpdateAsync(real, r => r.Phone = newPhone);
        var proving = await kit.ShopperAsync(newPhone);
        var stale = await kit.ShopperAsync(oldPhone);
        var provingLink = await kit.LinkAsync(proving, wrong.Platform, wrong.Username, wrong.Id);
        var staleLink = await kit.LinkAsync(stale, wrong.Platform, wrong.Username, wrong.Id);
        var provingReceipt = await kit.ShopperPaymentAsync(proving, wrong.Id);
        var staleReceipt = await kit.ShopperPaymentAsync(stale, wrong.Id);

        await SweepAsync(kit, wrong.Id);

        (await kit.LinkTargetsAsync(provingLink, staleLink)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [provingLink] = real.Id, [staleLink] = null },
            "R'nin güncel telefonunu kanıtlayan bağ R'ye geçer, kanıtlamayan beklemeye düşer");
        (await kit.PaymentCustomersAsync(provingReceipt, staleReceipt)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [provingReceipt] = real.Id, [staleReceipt] = null },
            "müşterisini kesilen bağdan almış dekont müşterisiz kalır");
    }

    /// <summary>
    /// Önce zamanlama, sonra hemen süpürme: hemen süpürme kaydını yaparken gecikmeli iş zaten kuyruktadır, süreç o sırada
    /// ölse de commit edilmiş düzeltmenin kalıcı yedeği kalır. Hemen süpürme kanca K2'nin T'ye yazdığı geç siparişi taşır:
    /// kancanın onu tanıdığı kayıt odur.
    /// </summary>
    [Fact]
    public async Task Is_hemen_supurmeden_once_kuyruga_alinir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        int? scheduledAtSweep = null;
        var late = OnImmediateSweepSave(kit, wrong, () =>
        {
            scheduledAtSweep = SweepSchedules(wrong.Id).Count;
            return Task.CompletedTask;
        });

        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, body));

        late.Id.Should().NotBeNull("kanca düzeltmenin T'yi yazan kaydında geç siparişi yazdı");
        scheduledAtSweep.Should().Be(1, "gecikmeli iş hemen süpürmenin kaydından önce kuyruğa alındı");
        (await kit.Sales.OrderAsync(late.Id!.Value)).CustomerId.Should().Be(Hex(real), "hemen süpürme geç siparişi taşıdı");
    }

    /// <summary>
    /// Hemen süpürme iptal edilirse (<see cref="OperationCanceledException"/>) bu ayrı ve düşük seviyeli (Information) bir
    /// günlük satırıdır, uyarı değildir: düzeltme commit edilmiştir, zamanlanmış iş taşımayı tekrarlar. Yanıt 200 kalır, iş
    /// kuyruktadır; geç sipariş T'de kalır.
    /// </summary>
    [Fact]
    public async Task Hemen_supurmenin_iptali_uyari_degil_dusuk_seviyeli_gunluktur()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        var cancelled = false;
        var late = OnImmediateSweepSave(kit, wrong, () =>
        {
            cancelled = true;
            return Task.FromException(new OperationCanceledException());
        });

        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, body));

        cancelled.Should().BeTrue("kanca hemen süpürmenin kaydını iptal etti");
        SweepSchedules(wrong.Id).Should().ContainSingle("iptal zamanlanmış işi etkilemez");
        (await kit.Sales.OrderAsync(late.Id!.Value)).CustomerId.Should().Be(Hex(wrong), "iptal edilen süpürme yazmadı");
        var entries = ServiceEntriesOf(wrong.Id);
        entries.Where(e => e.Level >= LogLevel.Warning).Should().BeEmpty("iptal uyarı değildir");
        entries.Should().ContainSingle(e => e.Level == LogLevel.Information && e.Message.Contains("iptal edildi"),
            "iptalin kendi satırı");
    }

    /// <summary>
    /// Hemen süpürmenin kaydı jeton çakışmasıyla düşer (plan Görev 8: "İkisinin hatası günlüğe yazılır, 200'ü bozmaz"): kanca
    /// K2 T'ye geç bir sipariş yazar, hemen süpürmenin o siparişi taşıyan kaydından hemen önce rakip bir yazım siparişin jetonunu
    /// (<c>SyncVersion</c>) ilerletir. Düzeltme commit edilmiştir: yanıt 200, T R'nin kopyası. Uygulama tek bir uyarı yazar:
    /// T'nin Id'si ve hatanın türüyle, istisna nesnesi ve iletisi olmadan. Zamanlanmış iş yine kuyruktadır, taşımayı o tekrarlar.
    /// </summary>
    [Fact]
    public async Task Hemen_supurme_dusunce_200_kalir_tek_uyari_is_kuyrukta()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        LateOrder late = null!;
        late = OnImmediateSweepSave(kit, wrong, () => kit.Sales.WithDbAsync(async db =>
            (await db.Orders.SingleAsync(o => o.Id == late.Id)).SyncVersion++));

        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, body));

        late.Id.Should().NotBeNull("kanca düzeltmenin T'yi yazan kaydında geç siparişi yazdı");
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id, "düzeltme commit edildi");
        SweepSchedules(wrong.Id).Should().ContainSingle("zamanlanmış süpürme yine kuyrukta");
        var warning = ServiceEntriesOf(wrong.Id).Where(e => e.Level >= LogLevel.Warning).Should().ContainSingle(
            "hemen süpürmenin düşüşü tek uyarıdır").Subject;
        warning.Message.Should().Contain("hemen süpürmesi düştü").And.Contain(nameof(DbUpdateConcurrencyException));
        warning.Message.Should().NotContain("expected to affect", "istisnanın iletisi günlüğe yazılmaz");
        warning.Exception.Should().BeNull("istisna nesnesi günlüğe verilmez");
    }

    /// <summary>
    /// Zamanlama atar (Hangfire istemcisi kuyruğa alamaz; plan Görev 8): düzeltme commit edilmiştir, yanıt 200 kalır. Uygulama
    /// tek bir uyarı yazar: T'nin Id'si ve sarılan nedenin türüyle (<see cref="BackgroundJobClientException"/>'ın kendisi
    /// değil), istisna nesnesi ve iletisi olmadan. Hemen süpürme yine koşar: kanca K2'nin T'ye yazdığı geç sipariş R'ye taşınır.
    /// </summary>
    [Fact]
    public async Task Zamanlama_atinca_200_kalir_tek_uyari_hemen_supurme_yine_kosar()
    {
        using var factory = new FailingScheduleFactory();
        var kit = await CreateAsync(factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        var late = OnImmediateSweepSave(factory.Hook, kit, wrong, () => Task.CompletedTask);

        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, body));

        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id, "düzeltme commit edildi");
        late.Id.Should().NotBeNull("kanca düzeltmenin T'yi yazan kaydında geç siparişi yazdı");
        (await kit.Sales.OrderAsync(late.Id!.Value)).CustomerId.Should().Be(Hex(real), "hemen süpürme yine koştu");
        var warning = EntriesOf(factory.Log, typeof(UsernameFixService), wrong.Id)
            .Where(e => e.Level >= LogLevel.Warning).Should().ContainSingle("zamanlamanın düşüşü tek uyarıdır").Subject;
        warning.Message.Should().Contain("kuyruğa alınamadı").And.Contain(nameof(InvalidOperationException));
        warning.Message.Should().NotContain(FailingScheduleFactory.CauseMessage, "istisnanın iletisi günlüğe yazılmaz");
        warning.Exception.Should().BeNull("istisna nesnesi günlüğe verilmez");
    }

    /// <summary>
    /// Zamanlanmış süpürmenin tekrar sayısı açıkça yazılıdır (spec §20; <c>BankJobsDiTests</c> deseni): iş üç kez yeniden
    /// denenir, sonra başarısız olur. Hangfire'ın küresel varsayılanı (10 deneme, saatlere yayılan) devreye girmez.
    /// </summary>
    [Fact]
    public void Zamanlanmis_supurme_uc_kez_yeniden_denenir_sonra_basarisiz_olur()
    {
        var retry = typeof(UsernameFixSweepJob).GetCustomAttribute<AutomaticRetryAttribute>();

        retry.Should().NotBeNull("tekrar sayısı küresel varsayılana bırakılmaz");
        (retry!.Attempts, retry.OnAttemptsExceeded).Should().Be((3, AttemptsExceededAction.Fail));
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

    /// <summary>Kancanın T'ye yazdığı geç siparişin Id'si (<see cref="OnImmediateSweepSave"/>); kanca tetiklenmediyse boş.</summary>
    private sealed class LateOrder
    {
        public Guid? Id { get; set; }
    }

    /// <summary>
    /// Düzeltmenin hemen süpürmesinin kaydına <paramref name="action"/>'ı kurar. Kanca K2: düzeltmenin T'yi yazan ikinci
    /// kaydının hemen önünde T'ye geç bir sipariş yazılır (taşımanın okumasından sonra gelen yazım); o siparişi taşıyan kayıt
    /// hemen süpürmenin kaydıdır, eylem onun önünde koşar.
    /// </summary>
    private LateOrder OnImmediateSweepSave(UsernameFixTestKit kit, WpfCustomerProjection wrong, Func<Task> action) =>
        OnImmediateSweepSave(_factory.Hook, kit, wrong, action);

    /// <summary><see cref="OnImmediateSweepSave(UsernameFixTestKit, WpfCustomerProjection, Func{Task})"/>, verilen fabrikanın
    /// kancasıyla.</summary>
    private static LateOrder OnImmediateSweepSave(
        RaceSaveHook hook, UsernameFixTestKit kit, WpfCustomerProjection wrong, Func<Task> action)
    {
        var late = new LateOrder();
        OnSave(hook, saving => Writes(saving, wrong.Id), async _ =>
        {
            var order = await kit.OrderAsync(wrong);
            late.Id = order.Id;
            OnSave(hook, saving => Moves<Order>(saving, order.Id), _ => action());
        });
        return late;
    }

    /// <summary>Kancayı <paramref name="match"/>'i tutan ilk kayda kurar; araya giren öbür kayıtlar kancayı yeniden kurar ve
    /// geçer.</summary>
    private void OnSave(Func<DbContext, bool> match, Func<DbContext, Task> action) => OnSave(_factory.Hook, match, action);

    private static void OnSave(RaceSaveHook hook, Func<DbContext, bool> match, Func<DbContext, Task> action)
    {
        Func<DbContext, Task>? arm = null;
        arm = saving =>
        {
            if (match(saving)) return action(saving);
            hook.Once(arm!);
            return Task.CompletedTask;
        };
        hook.Once(arm);
    }

    /// <summary>Kaydedilmekte olan bağlam bu satırı yazıyor mu (izlenen değişiklik; <c>Entries</c> değişiklikleri algılar).</summary>
    private static bool Writes(DbContext saving, Guid customerId) =>
        saving.ChangeTracker.Entries<WpfCustomerProjection>()
            .Any(e => e.State == EntityState.Modified && e.Entity.Id == customerId);

    /// <summary>Kaydedilmekte olan bağlam bu siparişi ya da dosyayı taşıyor mu (müşterisi değişiyor).</summary>
    private static bool Moves<TEntity>(DbContext saving, Guid id) where TEntity : class =>
        saving.ChangeTracker.Entries<TEntity>()
            .Any(e => e.State == EntityState.Modified && Equals(e.Property("Id").CurrentValue, id)
                      && e.Property("CustomerId").IsModified);

    /// <summary>Uygulama servisinin T'yi anan günlük satırları.</summary>
    private List<LogEntry> ServiceEntriesOf(Guid wrongId) => EntriesOf(_factory.Log, typeof(UsernameFixService), wrongId);

    /// <summary>Süpürme işinin T'yi anan günlük satırları.</summary>
    private List<LogEntry> SweepEntriesOf(Guid wrongId) => EntriesOf(_factory.Log, typeof(UsernameFixSweepJob), wrongId);

    /// <summary>Verilen kategorinin Id'yi anan günlük satırları.</summary>
    private static List<LogEntry> EntriesOf(LogRecorderProvider log, Type category, Guid id) =>
        log.Entries.Where(e => e.Category == category.FullName && e.Message.Contains(id.ToString())).ToList();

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
