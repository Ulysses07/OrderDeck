using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin uygulaması gerçek SQL Server'da (spec 2026-12-22 §10, §12, §13, §18; plan Görev 7 dilim A, B ve C):
/// rowversion sırası (R önce, T sonra), taşınan siparişlerin ve dosyaların satış akışına R'nin Id'siyle yeniden girmesi, sürüm
/// belirteci, önizlemeden sonra değişen R ve üye telefonu, kilit altında değişen kilit kümesi, müşteri, kargo ve takma ad
/// anahtarı kilitlerinin zaman aşımı (409 <c>busy</c>), düzeltmenin kilidinde bekleyen <c>begin</c> ile geri doldurmanın zaman
/// aşımı (409 <c>in-progress-elsewhere</c>), kilitli yeniden okumanın işlem şartı, kanıtı düşen bağın arada gelen dekontu, ikinci
/// kaydı düşen düzeltmenin hiçbir iz bırakmaması. Kilit bütçeleri üretimdekidir; zaman aşımının süresi SQL Server'ın saatiyle
/// ölçülür.
/// Rakip kilitler testin kendi işleminde, üretimdeki yardımcılarla (<see cref="SalesCommandLock"/>) tutulur; rakip yazımlar
/// ayrı bağlamdan ve sırayla, gerekirse düzeltmenin kayıtlarından birinin hemen önünde (<see cref="RaceSaveHook"/>). Kapatma
/// anahtarı açıktır. Testcontainers kullandığı için canlı yayın sırasında ÇALIŞTIRILMAZ. Kimlikler ve metinler üretilir,
/// telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixApplyRelationalTests : IAsyncLifetime
{
    private const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private EnabledRelationalFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixApplyRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new EnabledRelationalFactory(_cs);
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Kapatma anahtarı açık <see cref="RelationalApiFactory"/>; yarış kancası (<see cref="RaceSaveHook"/>) ve okuma
    /// kancası (<see cref="ReadQueryHook"/>) yalnız kurulunca tetiklenir. Satış senkronunun sürüm kapısı kitin WPF başlığını
    /// kabul eder (<c>begin</c> masaüstünün isteğidir). Kilit bütçeleri üretimdekidir.</summary>
    private sealed class EnabledRelationalFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public RaceSaveHook Hook { get; } = new();

        public ReadQueryHook Queries { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            [EnabledKey] = "true",
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook, Queries);
    }

    /// <summary>
    /// Önce R, sonra T yazılır (spec §10 adım 5; gerçek rowversion): T'nin ChangeSeq'i R'ninkinden büyüktür, her bilgisayar R'yi
    /// T'nin yönlendirmesinden önce alır ve yönlendirmeyi "hedef yok" diye yok saymaz. Test iki Id sırasında da koşar: EF tek
    /// kayıtta aynı tablonun UPDATE'lerini anahtar sırasıyla yazar (<c>CustomerMergeCoreRelationalTests</c>); R'yi ayrı ilk
    /// kayıtla yazan seçenek düşerse T'nin anahtarı küçükken T önce yazılır ve test düşer.
    /// </summary>
    [Theory]
    [InlineData("T-kucuk")]
    [InlineData("R-kucuk")]
    public async Task T_nin_ChangeSeqi_R_ninkinden_buyuk(string smallerKey)
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var (smaller, larger) = a.CompareTo(b) < 0 ? (a, b) : (b, a);
        var (wrongId, realId) = smallerKey == "T-kucuk" ? (smaller, larger) : (larger, smaller);
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r =>
        {
            r.Id = wrongId;
            r.FullName = $"ad-{Guid.NewGuid():N}";
        });
        var real = await kit.RowAsync(realName, shape: r => r.Id = realId);
        var realBefore = (await kit.ReloadAsync(real)).ChangeSeq;

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        var (wrongAfter, realAfter) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));
        wrongAfter.MergedIntoId.Should().Be(real.Id);
        realAfter.ChangeSeq.Should().BeGreaterThan(realBefore, "R yazıldı");
        wrongAfter.ChangeSeq.Should().BeGreaterThan(realAfter.ChangeSeq, "T, R'den sonra kaydedilir");
    }

    /// <summary>
    /// Taşınan siparişlerin ve dosyaların ChangeSeq'i ilerler (S6, spec §7): satış akışı (<c>sales/changes</c>) onları R'nin
    /// <c>CustomerId</c>'siyle yeniden verir. R'nin dokunulmayan siparişi yeniden verilmez.
    /// </summary>
    [Fact]
    public async Task Tasinan_siparis_ve_dosyalar_satis_akisina_R_Idsiyle_yeniden_girer()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var moved = new[] { await kit.OrderAsync(wrong), await kit.OrderAsync(wrong) };
        var file = await kit.FileAsync(wrong, ShipmentStatus.Pending, moved[0]);
        var realOrder = await kit.OrderAsync(real);
        var before = await FeedAsync(afterSeq: 0);
        before.Items.Select(i => i.Order?.Id).Should().Contain(new Guid?[] { moved[0].Id, moved[1].Id, realOrder.Id },
            "ön koşul: siparişler devredilmiş yayında, akışta");

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        var after = await FeedAsync(before.NextAfterSeq);
        after.Items.Where(i => i.Kind == SalesChangeItem.KindOrder).Select(i => (i.Order!.Id, i.Order.CustomerId))
            .Should().BeEquivalentTo(moved.Select(o => (o.Id, Hex(real))), "T'nin siparişleri R'nin Id'siyle yeniden iner");
        after.Items.Where(i => i.Kind == SalesChangeItem.KindShipment).Select(i => (i.Shipment!.Id, i.Shipment.CustomerId))
            .Should().BeEquivalentTo(new[] { (file.Id, Hex(real)) }, "T'nin dosyası R'nin Id'siyle yeniden iner");
    }

    /// <summary>
    /// Önizlemeden sonra T ya da R yazıldıysa (sürüm belirteci tutmuyor) 409 <c>stale</c>, hiçbir şey yazılmaz; yenilenen
    /// önizlemenin belirteçleriyle aynı düzeltme 200 alır.
    /// </summary>
    [Fact]
    public async Task Bayat_surum_stale()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);

        var staleWrong = await kit.FixBodyAsync(wrong, real);
        await kit.UpdateAsync(wrong, r => r.Notes = $"not-{Guid.NewGuid():N}");
        await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, staleWrong), "stale");

        var staleReal = await kit.FixBodyAsync(wrong, real);
        await kit.UpdateAsync(real, r => r.DisplayName = $"takma-{Guid.NewGuid():N}");
        var wrongBefore = await kit.ReloadAsync(wrong);
        await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, staleReal), "stale");

        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "stale hiçbir şey yazmaz");
        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id);
    }

    /// <summary>
    /// Review Focus 5: önizleme açıkken R silinir ya da başka bir kayda birleşirse uygulama 409 <c>stale</c> verir ve hiçbir
    /// satır değişmez (T de R de önizleme sonrasındaki hâlinde kalır).
    /// </summary>
    [Theory]
    [InlineData("silinen")]
    [InlineData("birlesen")]
    public async Task Onizlemeden_sonra_silinen_ya_da_birlesen_R_stale_ve_yazim_yok(string change)
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        var survivor = await kit.RowAsync();
        var body = await kit.FixBodyAsync(wrong, real);
        if (change == "silinen")
            await kit.UpdateAsync(real, r => r.MarkPurged(DateTimeOffset.UtcNow));
        else
            await kit.UpdateAsync(real, r =>
            {
                r.ScrubPersonal();
                r.MergedIntoId = survivor.Id;
            });
        var (wrongBefore, realBefore) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));

        await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, body), "stale");

        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T'ye hiçbir şey yazılmaz");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R'ye hiçbir şey yazılmaz");
    }

    /// <summary>
    /// Kişi düzeyi telefon denetimi kilit altında yeniden yapılır (spec §10 adım 3, S3): önizlemede R'nin grubundaki üye T'nin
    /// telefonunu taşıyordu (S3 c, uygun); önizlemeden sonra üyenin telefonu değişir. T'nin ve R'nin sürümleri tutar, uygulama 409
    /// <c>not-eligible</c> ve yalnız <c>phones-differ</c> verir.
    /// </summary>
    [Fact]
    public async Task Onizlemeden_sonra_degisen_uye_telefonu_not_eligible_phones_differ()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var group = $"g-{Guid.NewGuid():N}";
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName, group: group);
        var member = await kit.RowAsync(phone: phone, group: group, platform: "youtube");
        (await kit.PreviewAsync(wrong, real)).Eligible.Should().BeTrue("ön koşul: üye T'nin telefonunu taşıyor (S3 c)");
        var body = await kit.FixBodyAsync(wrong, real);

        await kit.UpdateAsync(member, r => r.Phone = NewPhone(phone));
        var problem = await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, body), "not-eligible");

        problem.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Equal("phones-differ");
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull();
    }

    /// <summary>
    /// Kilit kümesi kilit altında yeniden okunur (spec §10 adım 1 ve 3): küme kilitten önce okunur, kilitten sonra yeniden;
    /// değiştiyse 409 <c>stale</c>. Kanca, kilitli yeniden okumanın ilk komutunun (<c>HOLDLOCK</c>) hemen önünde ayrı bir
    /// bağlamdan R'nin grubuna yeni, canlı, asıl bir üye ekler (itiş yeni satırı kilitsiz ekler: eklenen satır kilit kümesinde
    /// değildir). T'nin ve R'nin sürümleri tutar, ret kodu yok; değişen yalnız kümedir. Düzeltme kilitlemediği bir üyeye (kara
    /// liste yayılımı, kişinin telefonu) dayanmaz: hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task Kilit_kumesi_degisince_stale_ve_yazim_yok()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var listedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r =>
            (r.IsBlacklisted, r.BlacklistReason, r.BlacklistedAt, r.BlacklistChangedAt) =
            (true, $"sebep-{Guid.NewGuid():N}", listedAt, listedAt));
        var real = await kit.RowAsync(realName, group: group);
        var body = await kit.FixBodyAsync(wrong, real);
        var (wrongBefore, realBefore) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));
        WpfCustomerProjection? joined = null;
        _factory.Queries.Arm(
            sql => sql.Contains("HOLDLOCK", StringComparison.Ordinal)
                   && sql.Contains("[WpfCustomerProjections]", StringComparison.Ordinal),
            async () => joined = await kit.RowAsync(group: group, platform: "youtube"));

        await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, body), "stale");

        joined.Should().NotBeNull("kanca kilitli yeniden okumanın hemen önünde R'nin grubuna üye ekledi");
        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T ilk hâlinde");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R ilk hâlinde");
        (await kit.ReloadAsync(joined!)).IsBlacklisted.Should().BeFalse(
            "T'nin kara listesi kilitlenmemiş üyeye yayılmaz: küme değişince hiçbir şey yazılmaz");
        var traces = await kit.Sales.ReadDbAsync(async db => new
        {
            Aliases = await db.CustomerUsernameAliases.CountAsync(a => a.LicenseId == kit.LicenseId),
            Records = await db.CustomerUsernameFixRecords.CountAsync(r => r.LicenseId == kit.LicenseId),
        });
        traces.Should().BeEquivalentTo(new { Aliases = 0, Records = 0 }, "stale hiçbir iz bırakmaz");
    }

    /// <summary>
    /// Müşteri kilidi (spec §10 adım 1): T'nin kaynağını bir itiş paylaşımlı tutarken düzeltmenin özel kilidi o kaynakta bekler
    /// (SQL Server'dan okunur), üretim bütçesi (2 sn; itişin 5 sn'si değil) dolunca 409 <c>busy</c>; hiçbir şey yazılmaz. Kilit
    /// bırakılınca aynı istek 200 alır (yeniden denemek güvenli). Süre sınayıcının saatiyle ölçülmez: kilit süresini
    /// konteynerin saati sayar, o saat kayabilir. İki uç da SQL Server'ın saatiyle okunur (<see cref="TimedBusyAsync"/>).
    /// </summary>
    [Fact]
    public async Task Musteri_kilidi_dolunca_busy()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);

        HttpResponseMessage resp;
        await using (await LockHolder.CustomersAsync(_cs, kit.LicenseId, [wrong.Id], SalesCommandLock.SharedMode))
            resp = await TimedBusyAsync(() => kit.PostFixAsync(wrong.Id, body), UsernameFixService.CustomerLockTimeout,
                "düzeltme T'nin müşteri kilidinde bekler");

        await ExpectConflictAsync(resp, "busy");
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull("busy hiçbir şey yazmaz");
        await OkAsync(await kit.PostFixAsync(wrong.Id, body));
    }

    /// <summary>
    /// T'nin yazımının anahtar kilidi (spec §9 #7, §13): bir form alınışı o anahtarı paylaşımlı tutarken düzeltme, müşteri ve
    /// kargo kilitlerini aldıktan sonra üçüncü kilitte bekler; üretim bütçesi dolunca öbür iki kilidin zaman aşımı gibi 409
    /// <c>busy</c>. Hiçbir şey yazılmaz: T ve R ilk hâlinde, takma ad, kayıt, liste ve denetim yok. Kilit bırakılınca aynı istek
    /// 200 alır.
    /// </summary>
    [Fact]
    public async Task Takma_ad_anahtari_kilidi_dolunca_busy()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        var (wrongBefore, realBefore) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));

        HttpResponseMessage resp;
        await using (await LockHolder.KeyAsync(_cs, kit.LicenseId, wrong.Platform,
                         WpfCustomerProjection.IdentityKeyOf(wrong.Username), SalesCommandLock.SharedMode))
            resp = await TimedBusyAsync(() => kit.PostFixAsync(wrong.Id, body), UsernameFixService.CustomerLockTimeout,
                "düzeltme T'nin yazımının anahtar kilidinde bekler");

        await ExpectConflictAsync(resp, "busy");
        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T ilk hâlinde");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R ilk hâlinde");
        var traces = await kit.Sales.ReadDbAsync(async db => new
        {
            Aliases = await db.CustomerUsernameAliases.CountAsync(a => a.LicenseId == kit.LicenseId),
            Records = await db.CustomerUsernameFixRecords.CountAsync(r => r.LicenseId == kit.LicenseId),
            Audits = await db.AuditLogs.CountAsync(a => a.AdminId == kit.TenantId
                && a.EventType == AuditEvents.CustomerUsernameFix),
        });
        traces.Should().BeEquivalentTo(new { Aliases = 0, Records = 0, Audits = 0 }, "busy hiçbir iz bırakmaz");
        await OkAsync(await kit.PostFixAsync(wrong.Id, body));
    }

    /// <summary>
    /// Ödeme isteğinin <c>begin</c>'i ve geri doldurması T'nin müşteri kilidini paylaşımlı kipte ister (spec §10): bir düzeltme
    /// T'yi özel kipte tutarken (burada testin kendi işlemi) üretim bütçesi (2 sn; ödeme isteği kilitlerinin 5 sn'si değil)
    /// dolunca yolun bugünkü meşgul yanıtı döner: 409 <c>in-progress-elsewhere</c>. Hiçbir şey yazılmaz (kayıt ve üye satırı
    /// yok); istemci yeniden gönderir, kilit bırakılınca aynı istek yazılır.
    /// </summary>
    [Theory]
    [InlineData("begin")]
    [InlineData("geri-doldurma")]
    public async Task Duzeltmenin_kilidinde_zaman_asimi_409_in_progress_elsewhere_yazim_yok(string path)
    {
        var kit = _kit;
        var wrong = await kit.RowAsync(phone: NewPhone());
        var recordId = Guid.NewGuid();
        Func<Task<HttpResponseMessage>> send = path == "begin"
            ? () => kit.Requests.BeginAsync(PaymentRequestTestKit.Body(recordId, Guid.NewGuid(), Hex(wrong), [Hex(wrong)]))
            : () => kit.Requests.BackfillAsync(PaymentRequestTestKit.BackfillBody(Guid.NewGuid(),
                PaymentRequestTestKit.BackfillItem(recordId, Hex(wrong), [Hex(wrong)], DateTimeOffset.UtcNow.AddHours(-1),
                    netAmount: 100m)));

        HttpResponseMessage resp;
        await using (await LockHolder.CustomersAsync(_cs, kit.LicenseId, [wrong.Id], SalesCommandLock.ExclusiveMode))
            resp = await TimedBusyAsync(send, PaymentRequestRules.CustomerLockTimeout,
                "istek T'nin müşteri kilidinde bekler");

        await ExpectConflictAsync(resp, "in-progress-elsewhere");
        (await kit.Requests.RecordAsync(recordId)).Should().BeNull("meşgul yanıt hiçbir şey yazmaz");
        (await kit.Requests.ChildRowsAsync(recordId)).Should().Be((0, 0), "üye ve sipariş satırı da yok");
        await OkAsync(await send());
        (await kit.Requests.RecordAsync(recordId)).Should().NotBeNull("kilit bırakılınca aynı istek yazılır");
    }

    /// <summary>
    /// Kargo kilidi (spec §10 adım 2): T'nin kargo kaynağını kişi kapsamlı bir komut tutarken düzeltme o kaynakta bekler,
    /// kilidin bekleme sınırı (<see cref="SalesCommandLock.DefaultTimeout"/>) dolunca 409 <c>busy</c> alır ve hiçbir şey
    /// yazmaz; kilit bırakılınca aynı istek 200 alır.
    /// </summary>
    [Fact]
    public async Task Kargo_kilidi_dolunca_busy()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        HttpResponseMessage resp;
        await using (await LockHolder.ShipmentAsync(_cs, kit.LicenseId, Hex(wrong)))
        {
            var post = kit.PostFixAsync(wrong.Id, body);
            (await WaitsOnLockAsync(post)).Should().BeTrue("düzeltme T'nin kargo kilidinde bekler");
            resp = await post.WaitAsync(WaitLimit);
        }

        await ExpectConflictAsync(resp, "busy");
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull("busy hiçbir şey yazmaz");
        await OkAsync(await kit.PostFixAsync(wrong.Id, body));
    }

    /// <summary>
    /// Kilitli yeniden okumanın ön koşulu (spec §10 adım 3): yalnız açık bir işlemin içinde. İşlemsiz <c>HOLDLOCK</c> okuduğu
    /// kilidi ifadenin sonunda bırakır, kilit altındaki denetimi korumazdı; okuma bu yüzden atar.
    /// </summary>
    [Fact]
    public async Task Kilitli_yeniden_okuma_yalniz_acik_islemde()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var reader = scope.ServiceProvider.GetRequiredService<UsernameFixSubjectReader>();
        var held = () => reader.ReadAsync(kit.TenantId, wrong.Id, real.Id, hold: true, CancellationToken.None);

        await held.Should().ThrowAsync<InvalidOperationException>("işlem yokken kilitli okuma yapılmaz");

        await using var transaction = await db.Database.BeginTransactionAsync();
        (await held()).Should().BeOfType<UsernameFixSubjectResult.Found>();
        await transaction.RollbackAsync();
    }

    /// <summary>
    /// Kanıt kaybının okuma→kayıt penceresi (spec §12; banka havalesi S3b planı Karar 22), kanca K2: bağı R'yi kanıtlamayan
    /// Shopper'ın yeni dekontu, düzeltme R'yi ilk kayıtla yazdıktan sonra ve T'yi yazan ikinci kayıttan önce commit olur;
    /// müşterisini veritabanında hâlâ T'de duran bağdan almıştır (T). İzlenen boşaltma onu görmez; ikinci kayıttan sonraki küme
    /// UPDATE'i, aynı işlemde, onu da boşaltır. Önceden var olan dekont izlenen boşaltmayla boşalır, bağ beklemeye düşer.
    /// </summary>
    [Fact]
    public async Task Kesilen_baga_arada_gelen_dekont_da_bosalir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var shopper = await kit.ShopperAsync(NewPhone(phone));
        var link = await kit.LinkAsync(shopper, wrong.Platform, wrongName, wrong.Id);
        var earlier = await kit.ShopperPaymentAsync(shopper, wrong.Id);
        var body = await kit.FixBodyAsync(wrong, real);
        var (firstWritesRealOnly, secondWritesWrong) = (false, false);
        Guid? arrived = null;
        _factory.Hook.Once(first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            _factory.Hook.Once(async second =>
            {
                secondWritesWrong = Writes(second, wrong.Id);
                arrived = await kit.ShopperPaymentAsync(shopper, wrong.Id);
            });
            return Task.CompletedTask;
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        (firstWritesRealOnly, secondWritesWrong).Should().Be((true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu, T'yi yazan ikinci kayıttan hemen önce koştu");
        (await kit.LinkTargetsAsync(link)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [link] = null }, "bağ R'nin yeni telefonunu kanıtlamıyor");
        (await kit.PaymentCustomersAsync(earlier, arrived!.Value)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [earlier] = null, [arrived.Value] = null },
            "önceki dekontu izlenen boşaltma, arada geleni ikinci kayıttan sonraki küme UPDATE'i boşaltır");
    }

    /// <summary>
    /// Kanıtlayan taşınan bağ bu işlemde R'ye geçer, süpürmeye kalmaz (spec §12): birleştirme çekirdeğinin bağ okumasından
    /// sonra, yeniden kanıtın okumasından önce T'ye commit olan bağ izleyicide taze örnektir, değeri T'dir. Shopper'ın telefonu
    /// R'yi kanıtlıyorsa (T'nin telefonu R'ye geçti) bağ ikinci kayıtta R'ye yazılır. Kanca: R'yi yazan ilk kayıtta okuma kancası
    /// kurulur; yeniden kanıtın Shopper'la birleşen bağ okumasından hemen önce ayrı bir bağlam bağı ekler, sonra ikinci kaydın
    /// kancası kurulur. Commit'ten sonraki hemen süpürme de T'de kalan bağı R'ye taşırdı; kanıt bu yüzden ikinci kaydın
    /// izleyicisidir. Yerleşim de iddia edilir: kaydın taşınan bağ sayısı 0'dır, bağı çekirdek değil yeniden kanıt taşıdı. Kanca
    /// çekirdeğin bağ okumasından önce tetiklenseydi çekirdek bağı kendisi taşır (sayı 1), test ayırt ediciliğini sessizce
    /// yitirirdi.
    /// </summary>
    [Fact]
    public async Task Arada_T_ye_baglanan_kanitlayan_bag_ayni_islemde_R_ye_gecer()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var shopper = await kit.ShopperAsync(phone);
        var body = await kit.FixBodyAsync(wrong, real);
        Guid? late = null;
        var (firstWritesRealOnly, secondWritesLateToReal) = (false, false);
        _factory.Hook.Once(first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            _factory.Queries.Arm(
                sql => sql.Contains("[ShopperBroadcasterLinks]", StringComparison.Ordinal)
                       && sql.Contains("[Shoppers]", StringComparison.Ordinal),
                async () =>
                {
                    late = await kit.LinkAsync(shopper, wrong.Platform, wrongName, wrong.Id);
                    _factory.Hook.Once(second =>
                    {
                        secondWritesLateToReal = second.ChangeTracker.Entries<ShopperBroadcasterLink>().Any(e =>
                            e.Entity.Id == late && e.State == EntityState.Modified && e.Entity.WpfCustomerId == real.Id);
                        return Task.CompletedTask;
                    });
                });
            return Task.CompletedTask;
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        firstWritesRealOnly.Should().BeTrue("kanca R'yi yazan ilk kayıtta kuruldu");
        late.Should().NotBeNull("bağ yeniden kanıtın bağ okumasından hemen önce T'ye commit oldu");
        (await kit.Sales.ReadDbAsync(db => db.CustomerUsernameFixRecords.AsNoTracking()
                .Where(r => r.LicenseId == kit.LicenseId && r.WrongCustomerId == wrong.Id)
                .Select(r => r.Links)
                .SingleAsync()))
            .Should().Be(0, "yerleşim: bağ çekirdeğin bağ okumasından sonra geldi, çekirdek taşımadı (kanca erken tetiklenseydi 1)");
        secondWritesLateToReal.Should().BeTrue("arada gelen kanıtlayan bağ ikinci kayıtta R'ye yazılır");
        (await kit.LinkTargetsAsync(late!.Value)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [late.Value] = real.Id }, "bağ R'de");
    }

    /// <summary>
    /// Bekleyen bağların okuması kilit altında küçük kalır (spec §12): bağlarda anahtar kolonu olmadığı için adaylar lisansın
    /// R'nin platformundaki bütün bekleyen bağlarıdır; izlenmeden okunur, anahtar ve telefon kanıtı bellekte süzülür, yalnız
    /// tutanlar Id ile izlenerek yüklenir. Kanca K2: ikinci kaydın izleyicisinde bağlardan yalnız R'ye bağlanan durur; başka
    /// adla bekleyen ve R'nin adıyla bekleyip telefonu R'yi kanıtlamayan bağ izlenmez (ikinci kaydın değişiklik taraması onlara
    /// uğramaz) ve beklemede kalır.
    /// </summary>
    [Fact]
    public async Task Bekleyen_baglardan_yalniz_baglanan_izlenir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var otherPhone = NewPhone(phone);
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var bound = await kit.LinkAsync(await kit.ShopperAsync(phone), real.Platform, realName, boundTo: null);
        var otherName = await kit.LinkAsync(await kit.ShopperAsync(otherPhone), real.Platform,
            $"baska_{Guid.NewGuid():N}", boundTo: null);
        var unproven = await kit.LinkAsync(await kit.ShopperAsync(NewPhone(phone, otherPhone)), real.Platform, realName,
            boundTo: null);
        var body = await kit.FixBodyAsync(wrong, real);
        var firstWritesRealOnly = false;
        List<(Guid Id, EntityState State, Guid? Target)>? tracked = null;
        _factory.Hook.Once(first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            _factory.Hook.Once(second =>
            {
                tracked = second.ChangeTracker.Entries<ShopperBroadcasterLink>()
                    .Select(e => (e.Entity.Id, e.State, e.Entity.WpfCustomerId))
                    .ToList();
                return Task.CompletedTask;
            });
            return Task.CompletedTask;
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        firstWritesRealOnly.Should().BeTrue("kanca R'yi yazan ilk kayıtta kuruldu, ikinci kayıtta koştu");
        tracked.Should().Equal(new[] { (bound, EntityState.Modified, (Guid?)real.Id) },
            "ikinci kaydın izleyicisinde bağlardan yalnız R'ye bağlanan durur");
        (await kit.LinkTargetsAsync(bound, otherName, unproven)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [bound] = real.Id, [otherName] = null, [unproven] = null },
            "yalnız R'nin adıyla bekleyen ve R'yi kanıtlayan bağ bağlanır");
    }

    /// <summary>
    /// Kalıcı kaydın anı (<c>At</c>) ile takma adın <c>CreatedAt</c>'i eşittir ve ikinci kayıttan hemen önce alınır (spec
    /// §9 #8, §13): KVKK 3b silmesi <c>At</c>'i "anahtar o ana dek yalnız T'deydi" sınırı sayar (<c>CreatedAt &lt; At</c>).
    /// Düzeltmenin başındaki an alınsaydı, eşleştiricinin düzeltme koşarken T'nin anahtarıyla yazdığı satır sınırın dışında
    /// kalırdı; sınırı geç almak güvenli yöndür (commit'ten önce o anahtarda başka asıl kayıt doğamaz). Kanca K1: R'yi yazan ilk
    /// kayıttan hemen önce saat okunur ve okuma kancası kurulur; kancanın tuttuğu, ilk kayıttan sonraki ilk gönderim okuması
    /// düzeltmenin gönderim taramasıdır (<see cref="UsernameFixForms.MatchingAsync"/>), saat o komuttan hemen önce yeniden
    /// okunur. Kaydın anı taramadan sonradır (yalnız ilk kayıttan sonra değil: birleştirmeden hemen sonra, yeniden kanıttan ve
    /// taramadan önce alınan an düşerdi) ve denetim satırının anından sonra değildir.
    /// </summary>
    [Fact]
    public async Task Kayit_ve_takma_ad_ani_ikinci_kayittan_hemen_once_alinir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        var firstWritesRealOnly = false;
        var beforeFirst = DateTimeOffset.MaxValue;
        DateTimeOffset? beforeScan = null;
        _factory.Hook.Once(first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            beforeFirst = DateTimeOffset.UtcNow;
            _factory.Queries.Arm(sql => sql.Contains("[IntakeFormSubmissions]", StringComparison.Ordinal), () =>
            {
                beforeScan = DateTimeOffset.UtcNow;
                return Task.CompletedTask;
            });
            return Task.CompletedTask;
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        firstWritesRealOnly.Should().BeTrue("kanca R'yi yazan ilk kayıttan önce koştu");
        beforeScan.Should().NotBeNull("gönderim taraması R'yi yazan ilk kayıttan sonra koştu");
        var written = await kit.Sales.ReadDbAsync(async db => new
        {
            Record = await db.CustomerUsernameFixRecords.AsNoTracking()
                .SingleAsync(r => r.LicenseId == kit.LicenseId && r.WrongCustomerId == wrong.Id),
            Alias = await db.CustomerUsernameAliases.AsNoTracking()
                .SingleAsync(a => a.LicenseId == kit.LicenseId && a.SourceCustomerId == wrong.Id),
            AuditAt = await db.AuditLogs.AsNoTracking()
                .Where(a => a.AdminId == kit.TenantId && a.EventType == AuditEvents.CustomerUsernameFix)
                .Select(a => a.OccurredAt)
                .SingleAsync(),
        });
        written.Alias.CreatedAt.Should().Be(written.Record.At, "takma ad ve kayıt aynı anı taşır");
        written.Record.At.Should().BeAfter(beforeFirst, "an R'yi yazan ilk kayıttan sonra alınır");
        written.Record.At.Should().BeAfter(beforeScan!.Value, "an gönderim taramasından sonra, ikinci kayıttan hemen önce alınır");
        written.Record.At.Should().BeOnOrBefore(written.AuditAt, "an ikinci kaydın denetim satırından önce alınır");
    }

    /// <summary>
    /// Düzeltmenin atomikliği denetim servisinin sözleşmesine dayanır (<see cref="IAuditService"/>: çağıranın işleminde
    /// kaydeder, istisnayı yutmaz): ikinci kayıt denetim satırının kaydıdır. Servis bir gün kaydetmezse (istisnayı yutan "en iyi
    /// çaba" sürümü gibi) T'nin yönlendirmesi, taşınanlar, takma ad ve kayıt izleyicide kalır, commit yalnız R'nin ilk kaydını
    /// yazardı. Koruma: denetimden sonra izleyicide değişiklik kalmışsa istisna; istek 500, işlem geri alınır: R ve T ilk
    /// hâlinde, takma ad ve kayıt yok. Kaydetmeyen denetim, aynı veritabanını kullanan kopya host'a konur.
    /// </summary>
    [Fact]
    public async Task Denetim_kaydetmezse_duzeltme_geri_alinir_yarim_yazim_yok()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        var (wrongBefore, realBefore) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));

        HttpStatusCode status;
        Exception? root = null;
        await using (var host = _factory.WithWebHostBuilder(b =>
                         b.ConfigureTestServices(s => s.AddScoped<IAuditService, UnsavedAudit>())))
        {
            using var client = host.CreateClient();
            client.DefaultRequestHeaders.Authorization = kit.Sales.Client.DefaultRequestHeaders.Authorization;
            try
            {
                using var resp = await kit.PostFixAsync(wrong.Id, body, client);
                status = resp.StatusCode;
            }
            catch (Exception e)
            {
                // TestServer işlenmemiş istisnayı istemciye fırlatır; prod'da 500.
                (status, root) = (HttpStatusCode.InternalServerError, e.GetBaseException());
            }
        }

        status.Should().Be(HttpStatusCode.InternalServerError, "kaydetmeyen denetim düzeltmeyi yarım commit ettirmez");
        root.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("ikinci kayd");
        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T ilk hâlinde");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R'nin ilk kaydı da geri alınır");
        var traces = await kit.Sales.ReadDbAsync(async db => new
        {
            Aliases = await db.CustomerUsernameAliases.CountAsync(a => a.LicenseId == kit.LicenseId),
            Records = await db.CustomerUsernameFixRecords.CountAsync(r => r.LicenseId == kit.LicenseId),
        });
        traces.Should().BeEquivalentTo(new { Aliases = 0, Records = 0 }, "takma ad ve kayıt yazılmaz");
    }

    /// <summary>
    /// Takma ad, kalıcı kayıt, gönderim listesi ve denetim satırı düzeltmenin geri kalanıyla tek işlemdedir (spec §10 adım 6,
    /// §13), kanca K2: R'yi yazan ilk kayıttan sonra ikinci kayıt (denetim satırının kendi kaydı; T'yi ve dört izi birlikte
    /// yazar) düşer. İstek 500 olur; işlem geri alınır: R, T ve T'nin siparişi ilk hâlinde, takma ad, kayıt, liste ve denetim
    /// satırı yok.
    /// </summary>
    [Fact]
    public async Task Ikinci_kayit_dusunce_hicbir_sey_yazilmaz()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone, shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        var order = await kit.OrderAsync(wrong);
        var form = await kit.FormAsync(phone, s => s.InstagramUsername = wrongName);
        var body = await kit.FixBodyAsync(wrong, real);
        var (wrongBefore, realBefore, orderBefore) =
            (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real), await StoredOrderAsync(order.Id));
        var injected = new InvalidOperationException($"k2-{Guid.NewGuid():N}");
        var (firstWritesRealOnly, secondCarriesAll) = (false, false);
        _factory.Hook.Once(first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            _factory.Hook.Once(second =>
            {
                secondCarriesAll = Writes(second, wrong.Id) && Adds<CustomerUsernameAlias>(second)
                    && Adds<CustomerUsernameFixRecord>(second) && Adds<CustomerUsernameFixSubmission>(second)
                    && Adds<AuditLogEntry>(second);
                return Task.FromException(injected);
            });
            return Task.CompletedTask;
        });

        HttpStatusCode status;
        Exception? root = null;
        try
        {
            using var resp = await kit.PostFixAsync(wrong.Id, body);
            status = resp.StatusCode;
        }
        catch (Exception e)
        {
            // TestServer işlenmemiş istisnayı istemciye fırlatır; prod'da 500.
            (status, root) = (HttpStatusCode.InternalServerError, e.GetBaseException());
        }

        status.Should().Be(HttpStatusCode.InternalServerError);
        root.Should().BeSameAs(injected, "düşen, kancanın ikinci kayıtta attığı istisnadır");
        (firstWritesRealOnly, secondCarriesAll).Should().Be((true, true),
            "ilk kayıt yalnız R'yi yazdı; ikinci kayıt T'yi, takma adı, kaydı, listeyi ve denetim satırını birlikte taşıyordu");
        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T ilk hâlinde");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R'nin ilk kaydı da geri alınır");
        (await StoredOrderAsync(order.Id)).Should().BeEquivalentTo(orderBefore, "T'nin siparişi taşınmaz");
        var traces = await kit.Sales.ReadDbAsync(async db => new
        {
            Aliases = await db.CustomerUsernameAliases.CountAsync(a => a.LicenseId == kit.LicenseId),
            Records = await db.CustomerUsernameFixRecords.CountAsync(r => r.LicenseId == kit.LicenseId),
            Listed = await db.CustomerUsernameFixSubmissions.CountAsync(s => s.IntakeFormSubmissionId == form.Id),
            Audits = await db.AuditLogs.CountAsync(a => a.EventType == AuditEvents.CustomerUsernameFix),
        });
        traces.Should().BeEquivalentTo(new { Aliases = 0, Records = 0, Listed = 0, Audits = 0 },
            "takma ad, kayıt, liste ve denetim yazılmaz");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Kaydedilmekte olan bağlam bu satırı yazıyor mu (izlenen değişiklik; <c>Entries</c> değişiklikleri algılar).</summary>
    private static bool Writes(DbContext saving, Guid customerId) =>
        saving.ChangeTracker.Entries<WpfCustomerProjection>()
            .Any(e => e.State == EntityState.Modified && e.Entity.Id == customerId);

    /// <summary>Kaydedilmekte olan bağlam bu türden yeni bir satır ekliyor mu.</summary>
    private static bool Adds<TEntity>(DbContext saving) where TEntity : class =>
        saving.ChangeTracker.Entries<TEntity>().Any(e => e.State == EntityState.Added);

    /// <summary>Siparişin kaydedilmiş hâli, izlenmeden.</summary>
    private Task<Order> StoredOrderAsync(Guid orderId) =>
        _kit.Sales.ReadDbAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId));

    private static JsonElement Parse(string raw) => JsonSerializer.Deserialize<JsonElement>(raw, Web);

    private static async Task<JsonElement> OkAsync(HttpResponseMessage resp)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            return Parse(raw);
        }
    }

    /// <summary>409 ve ProblemDetails başlığı <paramref name="title"/>; gövde döner.</summary>
    private static async Task<JsonElement> ExpectConflictAsync(HttpResponseMessage resp, string title)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
            var problem = Parse(raw);
            problem.GetProperty("title").GetString().Should().Be(title, raw);
            return problem;
        }
    }

    /// <summary>
    /// İsteğin bir uygulama kilidinde beklediğini SQL Server'dan okur (<see cref="AppLockWaiterProbe"/>); istek beklemeden
    /// biterse false. Sabit süre varsayılmaz.
    /// </summary>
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

    /// <summary>
    /// Zaman aşımı testlerinin ölçümü: istek testin tuttuğu kilitte bekler (SQL Server'dan görülür) ve yanıt döner. Süre SQL
    /// Server'ın saatiyle okunur, kilit süresini sayan saatle: istekten önceki okumadan yanıta kadar en az
    /// <paramref name="budget"/> (bütçe doldu); bekleyen görüldükten yanıta kadar 4,5 sn'den az (bütçe kısadır,
    /// <see cref="SalesCommandLock.DefaultTimeout"/>'un 5 sn'si değil; kilit öncesi iş bu ölçüme girmez).
    /// </summary>
    private async Task<HttpResponseMessage> TimedBusyAsync(
        Func<Task<HttpResponseMessage>> send, TimeSpan budget, string waitsBecause)
    {
        var start = await SqlServerClock.NowAsync(_cs);
        var request = send();
        (await WaitsOnLockAsync(request)).Should().BeTrue(waitsBecause);
        var seen = await SqlServerClock.NowAsync(_cs);
        var resp = await request.WaitAsync(WaitLimit);
        var end = await SqlServerClock.NowAsync(_cs);
        (end - start).Should().BeGreaterThanOrEqualTo(budget - TimeSpan.FromMilliseconds(100),
            "istek kilidi üretim bütçesi dolana dek bekledi (sunucunun saatiyle)");
        (end - seen).Should().BeLessThan(SalesCommandLock.DefaultTimeout - TimeSpan.FromMilliseconds(500),
            "bütçe kısadır: 5 sn'lik varsayılan değil");
        return resp;
    }

    /// <summary>Satış akışının bir sayfası (uçtaki sahiplik denetimi dışında aynı okuma).</summary>
    private async Task<SalesChangesPage> FeedAsync(long afterSeq)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SalesChangesFeed>()
            .ReadAsync(_kit.LicenseId, afterSeq, SalesChangesFeed.MaxTake, CancellationToken.None);
    }

    /// <summary>Kaydetmeyen denetim servisi: istisnayı yutan ya da kaydı sonraya bırakan bir sürümün eşi. Hiçbir şey yazmaz,
    /// izleyiciye de eklemez.</summary>
    private sealed class UnsavedAudit : IAuditService
    {
        public Task LogAsync(
            string eventType, string targetType, string? targetId, object? details = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task LogLoginAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task LogLogoutAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task LogCustomerEventAsync(
            Guid customerId, string customerEmail, string eventType, string targetType, string? targetId, object? details,
            string? ipAddress, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    /// <summary>
    /// Testin kendi işleminde tuttuğu kilit: itişin müşteri kilidi ya da kişi kapsamlı bir komutun kargo kilidi, üretimdeki
    /// yardımcıyla. Çıkış işlemi geri alır, kilit bırakılır.
    /// </summary>
    private sealed class LockHolder : IAsyncDisposable
    {
        private readonly LicenseDbContext _db;
        private readonly IDbContextTransaction _transaction;

        private LockHolder(LicenseDbContext db, IDbContextTransaction transaction)
        {
            _db = db;
            _transaction = transaction;
        }

        public static Task<LockHolder> CustomersAsync(
            string connectionString, Guid licenseId, IReadOnlyCollection<Guid> customers, string mode) =>
            AcquireAsync(connectionString, db => SalesCommandLock.AcquireCustomersAsync(
                db, licenseId, customers, SalesCommandLock.DefaultTimeout, CancellationToken.None, mode));

        public static Task<LockHolder> ShipmentAsync(string connectionString, Guid licenseId, string customerHex) =>
            AcquireAsync(connectionString, db => SalesCommandLock.AcquireAsync(
                db, SalesCommandLock.ShipmentResource(licenseId, customerHex), SalesCommandLock.DefaultTimeout,
                CancellationToken.None));

        /// <summary>Bir yazımın takma ad anahtarı kilidi (form alınışının tuttuğu gibi).</summary>
        public static Task<LockHolder> KeyAsync(
            string connectionString, Guid licenseId, string platform, string identityKey, string mode) =>
            AcquireAsync(connectionString, db => SalesCommandLock.AcquireAsync(
                db, SalesCommandLock.UsernameKeyResource(licenseId, platform, identityKey), SalesCommandLock.DefaultTimeout,
                CancellationToken.None, mode));

        private static async Task<LockHolder> AcquireAsync(string connectionString, Func<LicenseDbContext, Task> acquire)
        {
            var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);
            var holder = new LockHolder(db, await db.Database.BeginTransactionAsync());
            try
            {
                await acquire(db);
                return holder;
            }
            catch
            {
                await holder.DisposeAsync();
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
}
