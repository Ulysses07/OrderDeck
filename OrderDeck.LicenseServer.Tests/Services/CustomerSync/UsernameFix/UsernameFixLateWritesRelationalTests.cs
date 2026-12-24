using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Hangfire;
using Hangfire.Storage.Monitoring;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Düzeltmeyle yarışan geç yazım gerçek SQL Server'da (spec 2026-12-22 §10 "Geç yazım süpürmesi", §18; plan Görev 8): panelin
/// Bakiye Ekle'si (<c>manual-adjustment</c>, uygulama kilidi almaz) T'yi asıl kayıt diye çözmüşken düzeltme commit eder.
/// <list type="bullet">
///   <item>Düzeltme bakiye okumasından önce commit ettiyse okumadan sonraki yeniden çözme onu görür, delta R'ye düşer.</item>
///   <item>Sonra commit ettiyse ve T'nin bakiye satırı varsa Bakiye Ekle'nin kaydı jetona çarpar; yeniden deneme asıl kaydı
///   yeniden çözer, delta R'ye düşer.</item>
///   <item>Yoksa ekleme jetonla korunmaz, çakışmaz: para kopyada kalır, süpürme taşır. Kayıt düzeltmenin taşımasından sonra
///   ama commit'inden önce geldiyse commit'ten hemen sonraki süpürme, commit'ten sonra geldiyse beş dakika sonrasına
///   zamanlanan süpürme (Hangfire'ın koşusu; testte iş doğrudan çağrılır).</item>
/// </list>
/// Süpürme taşıdığı Shopper bağını asıl kaydın güncel telefonuna karşı yeniden kanıtlar; hedefi commit'ten önce asıl kayıt
/// değilse iş atar ve hiçbir şey yazmaz; karar ya da müşteri kilidini üretim bütçesinde alamazsa <c>SalesCommandRejection</c>
/// atar, geç yazım T'de kalır (Hangfire yeniden dener). Rakip istek, düzeltmenin, Bakiye Ekle'nin ya da süpürmenin bir kaydının ya da
/// okumasının hemen önünde, ayrı istekte koşar (<see cref="RaceSaveHook"/>, <see cref="ReadQueryHook"/>). Kapatma anahtarı
/// açıktır. Testcontainers kullandığı için canlı yayın sırasında ÇALIŞTIRILMAZ. Kimlikler ve metinler üretilir, telefonlar
/// <see cref="TestPhone"/>'dan.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixLateWritesRelationalTests : IAsyncLifetime
{
    /// <summary>Kancanın içindeki istek hiç gönderilmediyse kalan değer (durum 0): iddia onu yakalar.</summary>
    private static readonly (HttpStatusCode Status, string Body) NotSent = (0, "kancadaki istek gönderilmedi");

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private UsernameFixRaceFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixLateWritesRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new UsernameFixRaceFactory(_cs);
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _factory.Queries.Disarm();
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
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

    /// <summary>
    /// Düzeltme Bakiye Ekle'nin çözümü ile bakiye okuması arasında commit eder (okuma kancası, bakiye satırının okumasının
    /// hemen önü). Okunan satır T'nin 0'lanmış ve damgası ilerlemiş satırıdır ya da T'nin hiç satırı yoktur: kayıt jetona
    /// çarpmaz, jeton yeniden denemesi olmaz. Okumadan sonraki yeniden çözme T'nin asıl kaydını R bulur; izleyici temizlenir,
    /// hareket de delta da R'ye yazılır. T'ye bakiye satırı açılmaz, para kopyada kalmaz, süpürme beklenmez.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bakiye_okumasindan_once_commit_eden_duzeltmede_Bakiye_Ekle_R_ye_yazilir(bool wrongHasRow)
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        if (wrongHasRow) await kit.BalanceAsync(wrong, 30m);
        await kit.BalanceAsync(real, 50m);
        var body = await kit.FixBodyAsync(wrong, real);
        var fixedWith = NotSent;
        _factory.Queries.Arm(
            when: sql => sql.Contains("FROM [CustomerBalances]", StringComparison.Ordinal),
            before: async () => fixedWith = await ReadAsync(kit.PostFixAsync(wrong.Id, body)));

        await ExpectOkAsync(AdjustAsync(wrong, 20m));

        fixedWith.Status.Should().Be(HttpStatusCode.OK, fixedWith.Body);
        _factory.Hook.ConcurrencyFailures.Should().Be(0, "okunan satır birleşmenin damgasını taşır: jeton çakışmaz");
        (await BalancesAsync(wrong, real)).Should().Be((0m, wrongHasRow ? 100m : 70m),
            "yeniden çözme: delta R'ye, R = (T) + R + ekleme");
        (await AdjustmentsAsync()).Should().Equal([(real.Id, 20m)], "hareket de R'ye yazılır");
        (await HasBalanceRowAsync(wrong)).Should().Be(wrongHasRow, "kopyaya bakiye satırı açılmaz");
    }

    /// <summary>
    /// Yeniden çözme jeton bütçesinden yemez (bütün dal düzeltmesi W7H madde 66). Düzeltme Bakiye Ekle'nin çözümü ile bakiye
    /// okuması arasında commit eder (okuma kancası); okumadan sonraki yeniden çözme T'nin asıl kaydını R bulur, deneme R'yle
    /// baştan kurulur. Sonra Bakiye Ekle'nin R'ye yazan iki kaydının her birinden hemen önce (kanca) başka bir Bakiye Ekle R'nin
    /// satırına yazar: iki kayıt da jetona çarpar. Jeton bütçesi (üç deneme) yalnız çakışmada ilerler: üçüncü kayıt geçer, istek
    /// 200 alır. Yeniden çözme bir deneme sayılsaydı ikinci çakışma son denemede olur, istek 500 ile düşerdi.
    /// R = T + R + iki rakip + ekleme, T 0; bütün hareketler R'de.
    /// </summary>
    [Fact]
    public async Task Yeniden_cozme_ve_iki_jeton_cakismasindan_sonra_Bakiye_Ekle_R_ye_yazilir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await kit.BalanceAsync(wrong, 30m);
        await kit.BalanceAsync(real, 50m);
        var body = await kit.FixBodyAsync(wrong, real);
        var fixedWith = NotSent;
        var (firstAtRealSave, secondAtRealSave) = (false, false);
        var rivals = new List<(HttpStatusCode Status, string Body)>();
        _factory.Queries.Arm(
            when: sql => sql.Contains("FROM [CustomerBalances]", StringComparison.Ordinal),
            before: async () =>
            {
                fixedWith = await ReadAsync(kit.PostFixAsync(wrong.Id, body));
                _factory.Hook.Once(async first =>
                {
                    firstAtRealSave = AddsAdjustment(first, real.Id);
                    rivals.Add(await ReadAsync(AdjustAsync(real, 5m)));
                    _factory.Hook.Once(async second =>
                    {
                        secondAtRealSave = AddsAdjustment(second, real.Id);
                        rivals.Add(await ReadAsync(AdjustAsync(real, 5m)));
                    });
                });
            });

        await ExpectOkAsync(AdjustAsync(wrong, 20m));

        fixedWith.Status.Should().Be(HttpStatusCode.OK, fixedWith.Body);
        (firstAtRealSave, secondAtRealSave).Should().Be((true, true),
            "iki kanca da Bakiye Ekle'nin yeniden çözmeden sonra R'ye yazan kayıtlarında tetiklendi");
        rivals.Select(r => r.Status).Should().Equal([HttpStatusCode.OK, HttpStatusCode.OK], "iki rakip yazım da geçti");
        _factory.Hook.ConcurrencyFailures.Should().Be(2, "Bakiye Ekle'nin R'ye yazan ilk iki kaydı jetona çarptı");
        (await BalancesAsync(wrong, real)).Should().Be((0m, 110m), "R = T + R + iki rakip + ekleme");
        (await AdjustmentsAsync()).Should().BeEquivalentTo(new[] { (real.Id, 20m), (real.Id, 5m), (real.Id, 5m) },
            "bütün hareketler R'de");
    }

    /// <summary>
    /// Süpürmenin kestiği bağın arada gelen dekontu (spec §12; kesmenin okuma→kayıt penceresi): düzeltmeden sonra R'nin
    /// telefonu değişti; eski telefonla doğrulanmış Shopper T'ye bağlandı ve bir dekont gönderdi. Süpürme bağı R'nin güncel
    /// telefonuna karşı kanıtlayamaz, beklemeye alır. Kaydından hemen önce (kanca) aynı Shopper T'ye yeni bir dekont commit
    /// eder. İzlenen boşaltma önceki dekontu, kayıttan sonraki küme UPDATE'i (aynı işlemde) arada geleni müşterisiz bırakır.
    /// </summary>
    [Fact]
    public async Task Supurmenin_kestigi_baga_arada_gelen_dekont_da_bosalir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var oldPhone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, oldPhone);
        var real = await kit.RowAsync(realName);
        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        await kit.UpdateAsync(real, r => r.Phone = NewPhone(oldPhone));
        var shopper = await kit.ShopperAsync(oldPhone);
        var link = await kit.LinkAsync(shopper, wrong.Platform, wrong.Username, wrong.Id);
        var earlier = await kit.ShopperPaymentAsync(shopper, wrong.Id);
        Guid? arrived = null;
        _factory.Hook.Once(async () => arrived = await kit.ShopperPaymentAsync(shopper, wrong.Id));

        await SweepAsync(wrong);

        arrived.Should().NotBeNull("kanca süpürmenin kaydından hemen önce dekontu gönderdi");
        (await kit.LinkTargetsAsync(link)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [link] = null }, "bağ R'nin güncel telefonunu kanıtlamıyor");
        (await kit.PaymentCustomersAsync(earlier, arrived!.Value)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [earlier] = null, [arrived.Value] = null },
            "önceki dekontu izlenen boşaltma, arada geleni kayıttan sonraki küme UPDATE'i boşaltır");
    }

    /// <summary>
    /// Süpürmenin hedefi commit'ten önce yeniden çözülür (spec §10; Review Focus 5): T'nin güncel asıl kaydı R çözüldükten
    /// sonra, süpürmenin kaydından hemen önce (kanca) R başka bir kayda (S) birleşir. Süpürme yazdıktan sonra hedefinin artık
    /// kopya olduğunu görür ve atar: işlem geri alınır, geç yazımlar T'de kalır, kopya olan R'ye hiçbir şey yazılmaz.
    /// Hangfire'ın yeniden denemesi gibi ikinci koşu taze çözümle onları S'ye taşır.
    /// </summary>
    [Fact]
    public async Task Supurmenin_hedefi_arada_birlesirse_is_atar_hicbir_sey_yazmaz()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var survivor = await kit.RowAsync();
        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        var late = await kit.OrderAsync(wrong);
        await kit.BalanceAsync(wrong, 20m);
        var mergedBeforeSave = false;
        _factory.Hook.Once(async () =>
        {
            await kit.UpdateAsync(real, r =>
            {
                r.ScrubPersonal();
                r.MergedIntoId = survivor.Id;
            });
            mergedBeforeSave = true;
        });

        var first = () => SweepAsync(wrong);
        await first.Should().ThrowAsync<InvalidOperationException>("hedef commit'ten önce kopya oldu");

        mergedBeforeSave.Should().BeTrue("kanca R'yi süpürmenin kaydından hemen önce birleştirdi");
        (await kit.Sales.OrderAsync(late.Id)).CustomerId.Should().Be(Hex(wrong), "işlem geri alındı: geç sipariş T'de");
        (await BalancesAsync(wrong, real)).Should().Be((20m, 0m), "kopya olan R'ye bakiye yazılmadı");
        (await HasBalanceRowAsync(real)).Should().BeFalse("R'ye bakiye satırı açılmadı");

        await SweepAsync(wrong);

        (await kit.Sales.OrderAsync(late.Id)).CustomerId.Should().Be(Hex(survivor), "yeniden deneme güncel asıl kayda taşır");
        (await BalancesAsync(wrong, survivor)).Should().Be((0m, 20m));
    }

    /// <summary>
    /// Süpürmenin zaman aşımı kolu, üretim bütçesiyle (bütün dal düzeltmesi W8A madde 8, w7b W7E S2/K1): düzeltmeden sonra T'ye
    /// geç bir sipariş düşer. Süpürme önce lisansın banka karar kilidini paylaşımlı, sonra asıl kaydın (R) müşteri kilidini özel
    /// kipte ister (W8A madde 1). Test, işleminde ya R'nin müşteri kilidini paylaşımlı (R'yi güncelleyen bir itiş gibi) ya da
    /// lisansın karar kilidini özel (KVKK silmesi gibi) tutar. Süpürme kendi DI kapsamında koşar (Hangfire'ın koşusu gibi) ve
    /// kilitte bekler; bütçe (<see cref="CustomerUsernameFixOptions.LockTimeout"/>, üretimde 2 sn) dolunca
    /// <see cref="SalesCommandRejection"/> atar: işlem geri alınır, sipariş T'de kalır, Hangfire işi yeniden dener. Süre SQL
    /// Server'ın saatiyle ölçülür: bütçeden kısa değildir, kilidin 5 sn'lik varsayılanını beklemez. Kilit bırakılınca ikinci koşu
    /// siparişi R'ye taşır.
    /// </summary>
    [Theory]
    [InlineData("musteri")]
    [InlineData("karar")]
    public async Task Supurme_kilidi_dolunca_SalesCommandRejection_atar_siparis_T_de_kalir_ikinci_kosu_tasir(string held)
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await ExpectOkAsync(kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        var late = await kit.OrderAsync(wrong);

        Exception? thrown;
        TimeSpan total, afterSeen;
        var waited = false;
        await using (await HeldLock.AcquireAsync(_cs, held == "musteri"
                         ? SalesCommandLock.CustomerResource(kit.LicenseId, real.Id)
                         : BankDecisionAppLock.Resource(kit.LicenseId),
                         held == "musteri" ? SalesCommandLock.SharedMode : SalesCommandLock.ExclusiveMode))
        {
            var start = await SqlServerClock.NowAsync(_cs);
            var sweep = SweepAsync(wrong);
            waited = await WaitsOnLockAsync(sweep);
            var seen = await SqlServerClock.NowAsync(_cs);
            thrown = await Record.ExceptionAsync(() => sweep.WaitAsync(WaitLimit));
            var end = await SqlServerClock.NowAsync(_cs);
            (total, afterSeen) = (end - start, end - seen);
        }

        thrown.Should().BeOfType<SalesCommandRejection>("süpürme kilidi bütçesinde alamadı; istisna çağırana (Hangfire'a) çıkar");
        (await kit.Sales.OrderAsync(late.Id)).CustomerId.Should().Be(Hex(wrong), "işlem geri alındı: geç sipariş T'de");
        total.Should().BeGreaterThanOrEqualTo(UsernameFixService.CustomerLockTimeout - TimeSpan.FromMilliseconds(100),
            "süpürme kilidi üretim bütçesi dolana dek bekledi (sunucunun saatiyle)");
        afterSeen.Should().BeLessThan(SalesCommandLock.DefaultTimeout - TimeSpan.FromMilliseconds(500),
            "bütçe kısadır: 5 sn'lik varsayılan değil");
        waited.Should().BeTrue("süpürme testin tuttuğu kilitte bekledi");

        await SweepAsync(wrong);

        (await kit.Sales.OrderAsync(late.Id)).CustomerId.Should().Be(Hex(real), "kilit bırakılınca ikinci koşu siparişi taşır");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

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

    /// <summary>Testin kendi işleminde tuttuğu uygulama kilidi (üretimdeki yardımcıyla); çıkış işlemi geri alır, kilit
    /// bırakılır.</summary>
    private sealed class HeldLock : IAsyncDisposable
    {
        private readonly LicenseDbContext _db;
        private readonly IDbContextTransaction _transaction;

        private HeldLock(LicenseDbContext db, IDbContextTransaction transaction) => (_db, _transaction) = (db, transaction);

        public static async Task<HeldLock> AcquireAsync(string connectionString, string resource, string mode)
        {
            var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);
            var held = new HeldLock(db, await db.Database.BeginTransactionAsync());
            try
            {
                await SalesCommandLock.AcquireAsync(db, resource, SalesCommandLock.DefaultTimeout, CancellationToken.None, mode);
                return held;
            }
            catch
            {
                await held.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _transaction.RollbackAsync();
            await _transaction.DisposeAsync();
            await _db.DisposeAsync();
        }
    }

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

    /// <summary>Satırın bakiye satırı var mı (tutarından bağımsız).</summary>
    private Task<bool> HasBalanceRowAsync(WpfCustomerProjection row) =>
        _kit.Sales.ReadDbAsync(db => db.CustomerBalances.AsNoTracking()
            .AnyAsync(b => b.LicenseId == _kit.LicenseId && b.WpfCustomerId == row.Id));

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
