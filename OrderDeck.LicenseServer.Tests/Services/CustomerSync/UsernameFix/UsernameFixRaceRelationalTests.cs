using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixFormsSeed;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin yarışları ve hata eşlemesi gerçek SQL Server'da (spec 2026-12-22 §9, §10, §16, §18; plan Görev 7 dilim
/// D). Rakip istek düzeltmenin bir kaydının hemen önünde başlar (<see cref="RaceSaveHook"/>): <b>K1</b> R'yi yazan ilk
/// kayıttan önce, <b>K2</b> kanca ilk kayıtta kendini yeniden kurar ve T'yi ve izleri yazan ikinci kayıttan önce koşar.
/// "Bekler": kanca rakibi arka planda başlatır ve onu bir uygulama kilidinde görünce döner (<see cref="AppLockWaiterProbe"/>;
/// sabit süre yok). Eş ve rakip düzeltmeler, R'yi ya da kilit kümesindeki bir üyeyi güncelleyen itiş ve kişi kapsamlı
/// komutlar düzeltmenin özel müşteri ve kargo kilitlerinde bekler. Kilit almayan push yollarının (<c>orders/sync</c>,
/// <c>shipments/sync</c>) jeton çakışması, kilitlenme kurbanı ve arada yazılan takma ad 500 değil 409'dur ve hiçbir şey
/// yazılmaz. Kapatma anahtarı açıktır. Bekleyen taraf burada hep beklemeyi bitirip başarmalıdır: düzeltmenin ve ödeme
/// isteğinin kilit bütçesi geniştir (<see cref="UsernameFixTestKit.WideLockTimeout"/>; üretimde 2 sn), yük altında ilk isteğin
/// kalan işi bütçeyi aşıp bekleyene yanlış nedenle <c>busy</c> döndürmesin. Testcontainers kullandığı için canlı yayın
/// sırasında ÇALIŞTIRILMAZ. Kimlikler ve metinler üretilir, telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixRaceRelationalTests : IAsyncLifetime
{
    private const string AttachShipment = "attach-shipment";
    private const string CancelUnshipped = "cancel-unshipped";
    private const string ReturnRecord = "iade-kaydi";

    private const string MovedMember = "tasinan";
    private const string PhoneReadMember = "telefonu-okunan";

    private const string FixFirst = "duzeltme-once";
    private const string IntakeFirst = "alinis-once";
    private const string SameAsReal = "R-nin-telefonu";
    private const string OtherPhone = "farkli-telefon";

    private const string BudgetFix = "duzeltme";
    private const string BudgetFixKey = "duzeltme-anahtar";
    private const string BudgetRemove = "kaldir";
    private const string BudgetBegin = "begin";
    private const string BudgetBackfill = "geri-doldurma";
    private const string BudgetSweep = "supurme";

    private const string PushUnproves = "kanitlamayan-telefon";
    private const string PushProves = "kanitlayan-telefon";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Testin kilidi üretim bütçesinden bu kadar uzun tutması, sunucunun saatiyle: düzeltmenin ve ödeme isteğinin varsayılan
    /// bütçelerinin (<see cref="UsernameFixService.CustomerLockTimeout"/>, <see cref="PaymentRequestRules.CustomerLockTimeout"/>;
    /// bugün 2 sn) büyüğünden 1 sn fazla. Sabitlerden türer: bir varsayılan büyürse süre de büyür, bütçe teorisi "bütçe
    /// seçenekten okunur" iddiasını sessizce yitirmez.
    /// </summary>
    private static readonly TimeSpan HeldBeyondProductionBudget =
        new[] { UsernameFixService.CustomerLockTimeout, PaymentRequestRules.CustomerLockTimeout }.Max() + TimeSpan.FromSeconds(1);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private RaceFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixRaceRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new RaceFactory(_cs);
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Ortak yarış fabrikası (<see cref="UsernameFixRaceFactory"/>: kapatma anahtarı açık, kayıt ve okuma kancası) ve bu sınıfın
    /// üç eki: kilit bütçesi geniştir (<see cref="UsernameFixTestKit.WideLockConfig"/>), satış senkronunun sürüm kapısı kitin
    /// WPF başlığını kabul eder (<c>attach-shipment</c> masaüstü komutudur), kilitlenme enjektörü yalnız kurulunca tetiklenir.
    /// </summary>
    private sealed class RaceFactory(string connectionString) : UsernameFixRaceFactory(connectionString)
    {
        public DeadlockInjector Deadlock { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?>(base.ExtraConfig.Concat(WideLockConfig))
            {
                ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt)
        {
            base.ConfigureDbContextOptions(opt);
            opt.AddInterceptors(Deadlock);
        }
    }

    // ── Eş ve rakip düzeltmeler ───────────────────────────────────────────────

    /// <summary>
    /// Review Focus 4: çift dokunma ya da aynı anda iki eş <c>POST</c> (aynı gövde), kanca K1. İkinci istek T'nin özel müşteri
    /// kilidinde bekler; ilki commit edince kilit altındaki yeniden okumada T'yi R'nin kopyası bulur ve ilk sonucu alır. İki
    /// gövde birebir aynıdır; tek takma ad, tek düzeltme kaydı, tek denetim satırı, bakiye bir kez eklenir.
    /// </summary>
    [Fact]
    public async Task Iki_es_POST_ikisi_de_200_tek_kayit()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await kit.BalanceAsync(wrong, 30m);
        await kit.BalanceAsync(real, 20m);
        var body = await kit.FixBodyAsync(wrong, real);
        var (firstWritesRealOnly, twinWaited) = (false, false);
        Task<HttpResponseMessage>? twin = null;
        _factory.Hook.Once(async first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            twin = Task.Run(() => kit.PostFixAsync(wrong.Id, body));
            twinWaited = await WaitsOnLockAsync(twin);
        });

        var firstBody = await RawOkAsync(await kit.PostFixAsync(wrong.Id, body));

        twin.Should().NotBeNull("kanca eş isteği ilk kayıttan önce başlatmalı");
        var twinBody = await RawOkAsync(await twin!.WaitAsync(WaitLimit));
        (firstWritesRealOnly, twinWaited).Should().Be((true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu; eş istek T'nin müşteri kilidinde bekledi");
        twinBody.Should().Be(firstBody, "eş istek ilk sonucu alır: requestId, canonicalId ve aliasId aynı");
        Parse(firstBody).GetProperty("canonicalId").GetString().Should().Be(Hex(real));
        (await BalancesAsync(wrong, real)).Should().Be((0m, 50m), "bakiye bir kez eklenir");
        var traces = await TracesAsync(wrong);
        traces.Aliases.Should().ContainSingle("tek takma ad").Which.TargetCustomerId.Should().Be(real.Id);
        traces.Records.Should().ContainSingle("tek düzeltme kaydı").Which.RealCustomerId.Should().Be(real.Id);
        traces.Audits.Should().Be(1, "tek denetim satırı");
    }

    /// <summary>
    /// Aynı T için iki farklı hedefe eşzamanlı istek (spec §10 "Takma ad tekilliği", §18), kanca K1: T → R kaydını yazmak
    /// üzereyken T → S başlar ve T'nin özel müşteri kilidinde bekler. İlki kazanır; ikincisi kilit altında T'yi R'nin kopyası
    /// bulur: 409 <c>already-merged-elsewhere</c>, <c>canonicalId</c> R. Takma ad ve düzeltme kaydı tektir, S'ye dokunulmaz.
    /// </summary>
    [Fact]
    public async Task Ayni_T_iki_farkli_hedef_oburu_already_merged_elsewhere()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var elsewhere = await kit.RowAsync();
        var toReal = await kit.FixBodyAsync(wrong, real);
        var toElsewhere = await kit.FixBodyAsync(wrong, elsewhere);
        var elsewhereBefore = await kit.ReloadAsync(elsewhere);
        var (firstWritesRealOnly, rivalWaited) = (false, false);
        Task<HttpResponseMessage>? rival = null;
        _factory.Hook.Once(async first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            rival = Task.Run(() => kit.PostFixAsync(wrong.Id, toElsewhere));
            rivalWaited = await WaitsOnLockAsync(rival);
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, toReal));

        rival.Should().NotBeNull("kanca rakip isteği ilk kayıttan önce başlatmalı");
        var problem = await ExpectConflictAsync(await rival!.WaitAsync(WaitLimit), "already-merged-elsewhere");
        (firstWritesRealOnly, rivalWaited).Should().Be((true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu; rakip istek T'nin müşteri kilidinde bekledi");
        problem.GetProperty("canonicalId").GetString().Should().Be(Hex(real), "T'nin güncel asıl kaydı");
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id);
        var traces = await TracesAsync(wrong);
        traces.Aliases.Should().ContainSingle("takma ad tekil").Which.TargetCustomerId.Should().Be(real.Id);
        traces.Records.Should().ContainSingle().Which.RealCustomerId.Should().Be(real.Id);
        (await kit.ReloadAsync(elsewhere)).Should().BeEquivalentTo(elsewhereBefore, "kaybeden hedefe hiçbir şey yazılmaz");
    }

    /// <summary>
    /// Takma ad indeksi son güvencedir (spec §9, §18), kanca K1: ön koşullar kilit altında geçtikten sonra, R'yi yazan ilk
    /// kayıttan hemen önce ayrı bir bağlam T'nin anahtarına etkin bir takma ad yazar (aynı yazımın, artık başka bir hesabın
    /// kopyası olan eski kaydından o hesaba). Düzeltmenin ikinci kaydı süzgeçli tekil indekse çarpar: 500 değil 409
    /// <c>not-eligible</c>, <c>reasons</c> yalnız <c>alias-exists</c>. İşlem geri alınır: T ve R ilk hâlinde, kalıcı kayıt ve
    /// denetim yok, anahtarda yalnız araya giren takma ad.
    /// </summary>
    [Fact]
    public async Task Arada_yazilan_takma_ad_not_eligible_alias_exists_500_degil()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        var other = await kit.RowAsync();
        var formerSpelling = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = other.Id);
        var body = await kit.FixBodyAsync(wrong, real);
        var (wrongBefore, realBefore) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));
        var firstWritesRealOnly = false;
        CustomerUsernameAlias? arrived = null;
        _factory.Hook.Once(async first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            arrived = await kit.AliasAsync(formerSpelling, other.Id);
        });

        var problem = await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, body), "not-eligible");

        firstWritesRealOnly.Should().BeTrue("kanca R'yi yazan ilk kayıttan önce koştu");
        problem.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Equal("alias-exists");
        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T ilk hâlinde");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R'nin ilk kaydı geri alınır");
        var traces = await TracesAsync(wrong);
        traces.Aliases.Select(a => a.Id).Should().Equal(new[] { arrived!.Id }, "anahtarda yalnız araya giren takma ad");
        (traces.Records.Count, traces.Audits).Should().Be((0, 0), "kalıcı kayıt ve denetim yazılmaz");
    }

    /// <summary>
    /// Bakiye satırı açma yarışı (spec §10, plan Görev 7 adım 7): R'nin bakiye satırı yokken birleştirme T'nin bakiyesi için R'ye
    /// izleyicide yeni satır açar. Kilit almayan bir yazıcı (panelin Bakiye Ekle'si gibi) R'nin ilk satırını aynı anda açar:
    /// eklemesi kanca K1'de, R'yi yazan ilk kayıttan önce ayrı bir bağlamın açık işleminde gider (RCSI'da taşımanın okuması
    /// commit olmamış satırı görmez), commit'i K2'de, ikinci kayıttan hemen önce. İkinci kayıt tekil (LicenseId, WpfCustomerId)
    /// indeksine çarpar: 500 değil 409 <c>stale</c>; işlem geri alınır: R, T ve T'nin bakiyesi ilk hâlinde, arada açılan satır
    /// kalır, iz yok. Yeniden denemek güvenlidir: aynı istek 200 alır, bakiyeler bir kez toplanır.
    /// </summary>
    [Fact]
    public async Task Arada_acilan_bakiye_satiri_stale_ve_yazim_yok()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        await kit.BalanceAsync(wrong, 40m);
        var body = await kit.FixBodyAsync(wrong, real);
        var (wrongBefore, realBefore) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));
        await using var writer = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_cs).Options);
        await using var pending = await writer.Database.BeginTransactionAsync();
        var (firstWritesRealOnly, secondAddsRealBalance) = (false, false);
        _factory.Hook.Once(async first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            writer.CustomerBalances.Add(new CustomerBalance
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, WpfCustomerId = real.Id, Balance = 15m,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await writer.SaveChangesAsync();
            _factory.Hook.Once(async second =>
            {
                secondAddsRealBalance = second.ChangeTracker.Entries<CustomerBalance>()
                    .Any(e => e.State == EntityState.Added && e.Entity.WpfCustomerId == real.Id);
                await pending.CommitAsync();
            });
        });

        await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, body), "stale");

        (firstWritesRealOnly, secondAddsRealBalance).Should().Be((true, true),
            "yazıcının eklemesi R'yi yazan ilk kayıttan önce gitti, commit'i R'ye satır açan ikinci kayıttan hemen önce");
        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T ilk hâlinde");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R'nin ilk kaydı da geri alınır");
        (await BalancesAsync(wrong, real)).Should().Be((40m, 15m), "T'nin bakiyesi taşınmaz; yazıcının satırı kalır");
        await NoTracesAsync(wrong);

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));
        (await BalancesAsync(wrong, real)).Should().Be((0m, 55m), "yeniden denemek güvenlidir: bakiye bir kez toplanır");
    }

    // ── Senkron itişi ─────────────────────────────────────────────────────────

    /// <summary>
    /// R'yi güncelleyen itiş düzeltmeyle yarışır (spec §10 "Senkron itişi", §18), kanca K1: itişin ilk geçişi R'yi kilitsiz,
    /// düzeltmenin yazımından önceki hâliyle okur; eski damgalı adı R'nin damgasından yeni olduğu için yazacaktı. Paylaşımlı
    /// kilidi düzeltmenin özel kilidinde bekler. Düzeltme 200, R'nin adı operatörün seçtiği değer (taze damgalı). Kilit
    /// bırakılınca itiş taze okumayla yeniden uygulanır: adı yazamaz (R'de kayıp güncelleme yok), kendi yeni birimini (not)
    /// yazar, yazımı düzeltmenin commit'inden sonradır.
    /// </summary>
    [Fact]
    public async Task R_yi_onceden_okuyan_itis_secilen_birimi_ezmez()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var now = DateTimeOffset.UtcNow;
        var (wrongFullName, realFullName) = ($"ad-{Guid.NewGuid():N}", $"ad-{Guid.NewGuid():N}");
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r =>
            (r.FullName, r.FullNameChangedAt) = (wrongFullName, now.AddMinutes(-30)));
        var real = await kit.RowAsync(realName, shape: r =>
            (r.FullName, r.FullNameChangedAt) = (realFullName, now.AddHours(-2)));
        var body = await kit.FixBodyAsync(wrong, real, new { fullName = UsernameFixFieldRules.WrongChoice });
        var pushedNotes = $"not-{Guid.NewGuid():N}";
        var item = new
        {
            id = real.Id, platform = real.Platform, username = real.Username,
            fullName = $"itis-{Guid.NewGuid():N}", fullNameChangedAt = now.AddHours(-1),
            notes = pushedNotes, notesChangedAt = DateTimeOffset.UtcNow, updatedAt = DateTimeOffset.UtcNow, format = 2,
        };
        var (firstWritesRealOnly, pushWaited) = (false, false);
        Task<HttpResponseMessage>? push = null;
        _factory.Hook.Once(async first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            push = Task.Run(() => PushCustomerAsync(item));
            pushWaited = await WaitsOnLockAsync(push);
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        push.Should().NotBeNull("kanca itişi ilk kayıttan önce başlatmalı");
        await PushOkAsync(await push!.WaitAsync(WaitLimit));
        (firstWritesRealOnly, pushWaited).Should().Be((true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu; itiş R'nin müşteri kilidinde bekledi");
        var after = await kit.ReloadAsync(real);
        after.FullName.Should().Be(wrongFullName, "operatörün seçtiği ad: itişin eski damgalı adı taze damgayı geçemez");
        after.FullNameChangedAt.Should().BeAfter(item.fullNameChangedAt);
        after.Notes.Should().Be(pushedNotes, "itiş kilit altında taze okudu ve kendi yeni birimini yazdı");
        after.ChangeSeq.Should().BeGreaterThan((await kit.ReloadAsync(wrong)).ChangeSeq,
            "itişin yazımı düzeltmenin commit'inden sonradır");
    }

    /// <summary>
    /// Düzeltmenin kilit kümesindeki bir üyeyi güncelleyen itiş (spec §10 adım 1, §18), kanca K1: itiş üyenin paylaşımlı
    /// kilidini düzeltmenin özel kilidinde bekler ve düzeltmenin commit'inden sonra taze okumayla yazar.
    /// <list type="bullet">
    ///   <item><b>Taşınan üye</b> (T'nin grubunda; R'nin grubuna taşınır): itiş, bilgisayarda düzeltmeden önce yapılmış eski
    ///   damgalı bir grup değişikliğini taşır. Bayat okumayla taşımayı ezerdi (grupta eşzamanlılık belirteci yok); düzeltmenin
    ///   taze damgası kalır.</item>
    ///   <item><b>Yalnız telefonu okunan üye</b> (R'nin grubunda, telefonu T'ninki; S3'ün kişi düzeyi denetimi onu okur): itiş
    ///   telefonunu değiştirir. Telefonu denetimle commit arasında kilitli yeniden okumanın <c>HOLDLOCK</c>'u sabitler (üye
    ///   satırının paylaşımlı kilidi işlem sonuna dek tutulur). Bu kolun kanıtladığı, itişin satır kilidinde değil uygulama
    ///   kilidinde (paylaşımlı kipte, düzeltmenin özel kilidinde) beklemesidir: yoklama yalnız uygulama kilidi beklemesini
    ///   sayar. İtiş düzeltmeden sonra taze okumayla yazar.</item>
    /// </list>
    /// İki durumda da üye R'nin grubunda kalır ve itişin yeni adı yazılır.
    /// </summary>
    [Theory]
    [InlineData(MovedMember)]
    [InlineData(PhoneReadMember)]
    public async Task Uyeyi_guncelleyen_itis_bekler_grubu_ezmez(string member)
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var now = DateTimeOffset.UtcNow;
        var moved = member == MovedMember;
        var phone = NewPhone();
        var realGroup = NewGroup();
        var wrongGroup = moved ? NewGroup() : null;
        var wrong = await kit.RowAsync(wrongName, phone, wrongGroup);
        var real = await kit.RowAsync(realName, group: realGroup);
        var row = await kit.RowAsync(phone: moved ? null : phone, group: moved ? wrongGroup : realGroup,
            platform: "youtube", shape: r => r.GroupIdChangedAt = now.AddHours(-2));
        var preview = await kit.PreviewAsync(wrong, real);
        preview.Eligible.Should().BeTrue("ön koşul: düzeltme uygun");
        string[] movedIds = moved ? [Hex(row)] : [];
        preview.GroupChanges.Select(c => c.CustomerId).Should().Equal(movedIds, "ön koşul: üye yalnız ilk durumda taşınır");
        var body = await kit.FixBodyAsync(wrong, real);
        var (pushedName, pushedPhone, pushedAt) = ($"ad-{Guid.NewGuid():N}", NewPhone(phone), DateTimeOffset.UtcNow);
        object item = moved
            ? new
            {
                id = row.Id, platform = row.Platform, username = row.Username, groupId = NewGroup(),
                groupIdChangedAt = now.AddHours(-1), fullName = pushedName, fullNameChangedAt = pushedAt,
                updatedAt = pushedAt, format = 2,
            }
            : new
            {
                id = row.Id, platform = row.Platform, username = row.Username, phone = pushedPhone,
                phoneChangedAt = pushedAt, fullName = pushedName, fullNameChangedAt = pushedAt, updatedAt = pushedAt,
                format = 2,
            };
        var (firstWritesRealOnly, pushWaited) = (false, false);
        Task<HttpResponseMessage>? push = null;
        _factory.Hook.Once(async first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            push = Task.Run(() => PushCustomerAsync(item));
            pushWaited = await WaitsOnLockAsync(push);
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        push.Should().NotBeNull("kanca itişi ilk kayıttan önce başlatmalı");
        await PushOkAsync(await push!.WaitAsync(WaitLimit));
        (firstWritesRealOnly, pushWaited).Should().Be((true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu (K1); itiş üyenin müşteri kilidinde bekledi");
        var after = await kit.ReloadAsync(row);
        after.GroupId.Should().Be(realGroup, "üye R'nin grubunda kalır");
        after.FullName.Should().Be(pushedName, "itiş kilit altında taze okudu ve kendi yeni birimini yazdı");
        after.ChangeSeq.Should().BeGreaterThan((await kit.ReloadAsync(wrong)).ChangeSeq,
            "itişin yazımı düzeltmenin commit'inden sonradır");
        if (moved)
            after.GroupIdChangedAt.Should().BeAfter(now.AddHours(-1), "taşımanın taze damgası itişin eski damgasını geçer");
        else
            after.Phone.Should().Be(pushedPhone, "telefon düzeltmenin commit'inden sonra yazıldı");
    }

    /// <summary>
    /// Geç yazım süpürmesi R'nin telefonunu değiştiren itişle yarışır (spec §10, §12): kilit almayan bir bağlama yolu T'yi
    /// düzeltmeden önce asıl kayıt diye çözüp bağı T'ye yazmıştı; süpürme onu R'ye taşırken R'nin telefonuna karşı yeniden
    /// kanıtlar. Kanca itişin R'yi yazan kaydının hemen önünde süpürmeyi başlatır: itiş R'nin müşteri kilidini paylaşımlı
    /// tutuyor, süpürme asıl kaydın kilidini okumalarından önce ÖZEL kipte ister ve itişin commit'ini bekler, sonra R'nin
    /// commit edilmiş telefonunu okur. Bağ o telefona göre yerleşir:
    /// <list type="bullet">
    ///   <item><b>Kanıtlamayan</b>: itiş R'nin telefonunu (düzeltmede T'den gelen, bağı kanıtlayan) başka bir numaraya çevirir:
    ///   bağ beklemeye düşer.</item>
    ///   <item><b>Kanıtlayan</b>: R'nin telefonu önce başka bir numaraya çevrilmişti, itiş bağın telefonunu geri yazar: bağ
    ///   R'ye geçer.</item>
    /// </list>
    /// Kilitsiz süpürme itişin commit edilmemiş telefonunu görmez, bayat telefona göre karar verir: kanıtlamayan durumda bağ R'de
    /// kalır; kanıtlayan durumda bağ beklemeye düşer, ama aynı itişin commit'ten sonraki takma ad yedeği onu R'ye bağlar, son yer
    /// değişmez. O satırda kilidi bağın yeri değil, süpürmenin beklemesi (sweepWaited) ve itişin yanıtındaki geriye dönük eşleşme
    /// sayısı (<c>retroactiveMatches</c>) gösterir: kilitliyken itiş bağı bağlanabilir bulmaz (0), kilitsiz kendisi bağlar (1).
    /// İtiş normal satırın bağlarını telefon değişince yeniden kanıtlamaz (yalnız geçici satırınkileri); süpürmenin kararı bu
    /// yüzden R'nin onu yazdığı andaki commit edilmiş telefonuna dayanmalıdır.
    /// </summary>
    [Theory]
    [InlineData(PushUnproves)]
    [InlineData(PushProves)]
    public async Task Supurme_R_nin_telefonunu_degistiren_itisi_bekler_bag_commit_edilen_telefona_gore_yerlesir(string kind)
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var other = NewPhone(phone);
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        var proves = kind == PushProves;
        if (proves)
            await kit.UpdateAsync(real, r => (r.Phone, r.PhoneChangedAt) = (other, DateTimeOffset.UtcNow.AddMinutes(-5)));
        var link = await kit.LinkAsync(await kit.ShopperAsync(phone), wrong.Platform, wrongName, wrong.Id);
        var pushedPhone = proves ? phone : other;
        var item = new
        {
            id = real.Id, platform = real.Platform, username = real.Username, phone = pushedPhone,
            phoneChangedAt = DateTimeOffset.UtcNow, updatedAt = DateTimeOffset.UtcNow, format = 2,
        };
        var sweepWaited = false;
        Task? sweep = null;
        OnSave(saving => Writes(saving, real.Id), async _ =>
        {
            sweep = Task.Run(() => SweepAsync(wrong));
            sweepWaited = await WaitsOnLockAsync(sweep);
        });

        var retroactive = (await OkAsync(await PushCustomerAsync(item))).GetProperty("retroactiveMatches").GetInt32();

        sweep.Should().NotBeNull("kanca süpürmeyi itişin R'yi yazan kaydından önce başlattı");
        await sweep!.WaitAsync(WaitLimit);
        // Dördü tek iddiada: kırmızı koşu süpürmenin beklemesini, commit edilen telefonu, bağın yerini ve itişin geriye dönük
        // eşleşmesini birlikte gösterir.
        var committedPhone = (await kit.ReloadAsync(real)).Phone;
        var placed = (await kit.LinkTargetsAsync(link))[link];
        (sweepWaited, committedPhone, placed, retroactive).Should().Be(
            (true, pushedPhone, proves ? real.Id : (Guid?)null, 0),
            "süpürme asıl kaydın müşteri kilidinde itişin commit'ini bekledi, itişin telefonu commit edildi, bağ R'nin "
            + "commit edilmiş telefonuna göre yerleşti (kanıtlıyorsa R'de, kanıtlamıyorsa beklemede) ve itiş bağı kendisi "
            + "bağlamadı (geriye dönük eşleşme yok)");
    }

    // ── Kilit almayan push yolları ve kişi kapsamlı komutlar (S6) ──────────────

    /// <summary>
    /// T'nin siparişine aynı anda yazan <c>orders/sync</c> (S6, spec §10 adım 6), kanca K2: düzeltme R'yi yazdı, T'nin siparişini
    /// izleyicide R'ye çevirdi; ikinci kaydından hemen önce masaüstü siparişin fiyatını iter (kilit almaz, 200). Siparişin
    /// <c>SyncVersion</c> jetonu ikinci kaydı düşürür: 500 değil 409 <c>stale</c>; işlem geri alınır, yarım yazım yok (R ve T ilk
    /// hâlinde, sipariş T'de ve itişin fiyatıyla, iz yok). Yenilenen önizlemeyle düzeltme 200 alır ve siparişi taşır. Lisans
    /// Mod Off'tadır: masaüstünün push'u sipariş birimlerini yazar.
    /// </summary>
    [Fact]
    public async Task T_nin_siparisine_yazan_orders_sync_ile_stale_yarim_yazim_yok()
    {
        var kit = _kit;
        await ModeOffAsync();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        var order = await kit.OrderAsync(wrong);
        var body = await kit.FixBodyAsync(wrong, real);
        var (wrongBefore, realBefore) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));
        const decimal pushedPrice = 150m;
        var (firstWritesRealOnly, secondMovesOrder) = (false, false);
        HttpStatusCode? pushed = null;
        _factory.Hook.Once(first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            _factory.Hook.Once(async second =>
            {
                secondMovesOrder = Writes(second, wrong.Id) && Moves<Order>(second, order.Id);
                using var resp = await PushOrderAsync(order, pushedPrice);
                pushed = resp.StatusCode;
            });
            return Task.CompletedTask;
        });

        await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, body), "stale");

        (firstWritesRealOnly, secondMovesOrder).Should().Be((true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu, T'yi ve siparişi yazan ikinci kayıttan hemen önce koştu");
        pushed.Should().Be(HttpStatusCode.OK, "orders/sync kilit almaz, araya girer");
        _factory.Hook.ConcurrencyFailures.Should().Be(1, "siparişin SyncVersion jetonu ikinci kaydı düşürdü");
        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T ilk hâlinde");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R'nin ilk kaydı da geri alınır");
        var stored = await kit.Sales.OrderAsync(order.Id);
        (stored.CustomerId, stored.Price, stored.SyncVersion).Should().Be((Hex(wrong), pushedPrice, order.SyncVersion + 1),
            "sipariş T'de; itişin yazımı tam, düzeltmeninki hiç yok");
        await NoTracesAsync(wrong);

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        (await kit.Sales.OrderAsync(order.Id)).CustomerId.Should().Be(Hex(real), "yeniden denemek güvenlidir");
    }

    /// <summary>
    /// T'nin kargo dosyasına aynı anda yazan <c>shipments/sync</c> (S6, spec §10 adım 6), kanca K2: ikinci kayıttan hemen önce
    /// masaüstü dosyanın tutarını iter (Mod Off: dosyanın yazıcısı masaüstüdür; kilit almaz, 200). Dosyanın <c>Version</c>
    /// jetonu ikinci kaydı düşürür: 409 <c>stale</c>; R ve T ilk hâlinde, dosya T'de ve itişin tutarıyla, iz yok. Yenilenen
    /// önizlemeyle düzeltme 200 alır ve dosyayı taşır.
    /// </summary>
    [Fact]
    public async Task T_nin_dosyasina_yazan_shipments_sync_ile_stale()
    {
        var kit = _kit;
        await ModeOffAsync();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        var file = await kit.FileAsync(wrong, ShipmentStatus.Pending);
        var body = await kit.FixBodyAsync(wrong, real);
        var (wrongBefore, realBefore) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));
        const decimal pushedAmount = 250m;
        var (firstWritesRealOnly, secondMovesFile) = (false, false);
        HttpStatusCode? pushed = null;
        _factory.Hook.Once(first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            _factory.Hook.Once(async second =>
            {
                secondMovesFile = Writes(second, wrong.Id) && Moves<Shipment>(second, file.Id);
                using var resp = await PushShipmentAsync(file, pushedAmount);
                pushed = resp.StatusCode;
            });
            return Task.CompletedTask;
        });

        await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, body), "stale");

        (firstWritesRealOnly, secondMovesFile).Should().Be((true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu, T'yi ve dosyayı yazan ikinci kayıttan hemen önce koştu");
        pushed.Should().Be(HttpStatusCode.OK, "shipments/sync kilit almaz, araya girer");
        _factory.Hook.ConcurrencyFailures.Should().Be(1, "dosyanın Version jetonu ikinci kaydı düşürdü");
        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T ilk hâlinde");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R'nin ilk kaydı da geri alınır");
        var stored = await kit.Sales.ShipmentAsync(file.Id);
        (stored.CustomerId, stored.CumulativeAmount, stored.Version).Should().Be((Hex(wrong), pushedAmount, file.Version + 1),
            "dosya T'de; itişin yazımı tam, düzeltmeninki hiç yok");
        await NoTracesAsync(wrong);

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        (await kit.Sales.ShipmentAsync(file.Id)).CustomerId.Should().Be(Hex(real), "yeniden denemek güvenlidir");
    }

    /// <summary>
    /// Kişi kapsamlı komut düzeltmeyle yarışır (spec §10 adım 2, §18), kanca K2: komut T'nin kişisini kilitsiz okur (T henüz
    /// asıl kayıt) ve T'nin kargo kilidinde bekler. Düzeltme 200. Kilit bırakılınca komut kilit altında yeniden okur: T artık
    /// R'nin kopyası, kişinin hesapları değişti; 409 <c>stale</c>, hiçbir şey yazmaz. <c>attach-shipment</c> (masaüstü) ve
    /// <c>cancel-unshipped</c> (panel) kişi kapsamının kilitli okumasında, iade kaydı kargo kilidinin kilit altındaki anahtar
    /// denetiminde reddedilir; kaydı geçen iade için son güvence <c>VerifyAsync</c>'tir. Para ve sipariş kopyada kalmaz:
    /// sipariş R'de, bağsız, iptalsiz ve iadesiz; kargo dosyası, iade paketi ve alacak hareketi yok.
    /// </summary>
    [Theory]
    [InlineData(AttachShipment)]
    [InlineData(CancelUnshipped)]
    [InlineData(ReturnRecord)]
    public async Task Kisi_komutu_yarisinda_para_ve_siparis_kopyada_kalmaz(string command)
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var order = await kit.OrderAsync(wrong);
        if (command == ReturnRecord) await ReturnsOnAsync();
        var body = await kit.FixBodyAsync(wrong, real);
        var (firstWritesRealOnly, secondWritesWrong, commandWaited) = (false, false, false);
        Task<HttpResponseMessage>? competing = null;
        _factory.Hook.Once(first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            _factory.Hook.Once(async second =>
            {
                secondWritesWrong = Writes(second, wrong.Id);
                competing = Task.Run(() => PersonCommandAsync(command, wrong, order));
                commandWaited = await WaitsOnLockAsync(competing);
            });
            return Task.CompletedTask;
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        competing.Should().NotBeNull("kanca komutu ikinci kayıttan önce başlatmalı");
        await ExpectConflictAsync(await competing!.WaitAsync(WaitLimit), "stale");
        (firstWritesRealOnly, secondWritesWrong, commandWaited).Should().Be((true, true, true),
            "kanca ikinci kayıttan hemen önce koştu; komut T'nin kargo kilidinde bekledi");
        var stored = await kit.Sales.OrderAsync(order.Id);
        (stored.CustomerId, stored.ShipmentId, stored.CancelledAt, stored.ReturnBatchId).Should().Be(
            (Hex(real), (Guid?)null, (DateTimeOffset?)null, (Guid?)null),
            "sipariş R'de; komut onu bağlamadı, iptal etmedi, iade almadı");
        var written = await kit.Sales.ReadDbAsync(async db => new
        {
            Files = await db.Shipments.CountAsync(s => s.LicenseId == kit.LicenseId),
            Batches = await db.ReturnBatches.CountAsync(b => b.LicenseId == kit.LicenseId),
            Credits = await db.CustomerBalanceTransactions.CountAsync(t => t.LicenseId == kit.LicenseId),
        });
        written.Should().BeEquivalentTo(new { Files = 0, Batches = 0, Credits = 0 },
            "kopyaya ya da asıl kayda kargo dosyası, iade paketi ve alacak yazılmadı");
    }

    // ── Açık ödeme isteği yarışı (dilim E, madde 1) ───────────────────────────

    /// <summary>
    /// Açık ödeme isteği yarışı, düzeltme önce (spec §6 <c>open-payment-request</c>, §10), kanca K1: düzeltmenin ön koşulları
    /// kilit altında geçti (T'de açık istek yok) ve R'yi yazmak üzere; o an bir bilgisayar T'ye <c>begin</c> ister.
    /// <c>begin</c> T'nin müşteri kilidini paylaşımlı kipte, ödeme isteği kilitlerinden önce ister ve düzeltmenin özel kilidinde
    /// bekler. Düzeltme 200. Kilit bırakılınca <c>begin</c> kişiyi kilit altında yeniden kurar: T artık R'nin kopyası, kira
    /// doğru sahibe, R'ye açılır. Bölünme yok: <c>c:T</c> anahtarlı ya da T'ye sahipli kayıt yazılmaz.
    /// </summary>
    [Fact]
    public async Task Duzeltmenin_kilidinde_bekleyen_begin_kirayi_R_ye_acar_bolunme_yok()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        var recordId = Guid.NewGuid();
        var lease = PaymentRequestTestKit.Body(recordId, Guid.NewGuid(), Hex(wrong), [Hex(wrong)]);
        var (firstWritesRealOnly, beginWaited) = (false, false);
        Task<HttpResponseMessage>? begin = null;
        _factory.Hook.Once(async first =>
        {
            firstWritesRealOnly = Writes(first, real.Id) && !Writes(first, wrong.Id);
            begin = Task.Run(() => kit.Requests.BeginAsync(lease));
            beginWaited = await WaitsOnLockAsync(begin);
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        begin.Should().NotBeNull("kanca begin'i ilk kayıttan önce başlatmalı");
        await RawOkAsync(await begin!.WaitAsync(WaitLimit));
        (firstWritesRealOnly, beginWaited).Should().Be((true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu; begin T'nin müşteri kilidinde bekledi");
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id);
        var record = await kit.Requests.RecordAsync(recordId);
        record.Should().NotBeNull();
        (record!.OwnerWpfCustomerId, record.PersonKey).Should().Be((Hex(real), "c:" + Hex(real)), "kira doğru sahibe açılır");
        record.Members.Select(m => m.WpfCustomerId).Should().Equal(Hex(real));
    }

    /// <summary>
    /// Açık ödeme isteği yarışı, <c>begin</c> önce: kanca <c>begin</c>'in kira kaydının hemen önünde düzeltmeyi başlatır.
    /// <c>begin</c> T'nin müşteri kilidini paylaşımlı kipte tutuyor, düzeltme özel kilidinde bekler. <c>begin</c> commit eder
    /// (200, <c>c:T</c> kirası); düzeltme kilit altında T'nin canlı kirasını görür: 409 <c>not-eligible</c>, <c>reasons</c> yalnız
    /// <c>open-payment-request</c>. Bölünme yok: T asıl kayıt kalır, kira T'nin, düzeltmenin izi yok.
    /// </summary>
    [Fact]
    public async Task Once_commit_eden_begin_duzeltmeyi_open_payment_request_ile_reddettirir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        var recordId = Guid.NewGuid();
        var lease = PaymentRequestTestKit.Body(recordId, Guid.NewGuid(), Hex(wrong), [Hex(wrong)]);
        var fixWaited = false;
        Task<HttpResponseMessage>? fix = null;
        OnRequestRecordSave(async () =>
        {
            fix = Task.Run(() => kit.PostFixAsync(wrong.Id, body));
            fixWaited = await WaitsOnLockAsync(fix);
        });

        await RawOkAsync(await kit.Requests.BeginAsync(lease));

        fix.Should().NotBeNull("kanca düzeltmeyi kira kaydından önce başlatmalı");
        var problem = await ExpectConflictAsync(await fix!.WaitAsync(WaitLimit), "not-eligible");
        fixWaited.Should().BeTrue("düzeltme T'nin müşteri kilidinde bekledi");
        problem.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Equal("open-payment-request");
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull("T asıl kayıt kalır");
        var record = await kit.Requests.RecordAsync(recordId);
        record.Should().NotBeNull();
        (record!.OwnerWpfCustomerId, record.PersonKey).Should().Be((Hex(wrong), "c:" + Hex(wrong)));
        await NoTracesAsync(wrong);
    }

    /// <summary>
    /// Açık ödeme isteği yarışı, kirasız kayıt (<c>payment-requests/backfill</c>), düzeltme önce, kanca K1: düzeltme R'yi yazmak
    /// üzereyken bir bilgisayar T'nin teslim edilmiş isteğini geri doldurur. Geri doldurma T'nin müşteri kilidini paylaşımlı
    /// kipte ister ve düzeltmenin özel kilidinde bekler; kilit bırakılınca kişiyi kilit altında kurar ve kaydı R'ye yazar.
    /// Bölünme yok: kayıt <c>c:R</c>, sahibi ve tek üyesi R.
    /// </summary>
    [Fact]
    public async Task Duzeltmenin_kilidinde_bekleyen_geri_doldurma_kaydi_R_ye_yazar()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var body = await kit.FixBodyAsync(wrong, real);
        var recordId = Guid.NewGuid();
        var backfill = PaymentRequestTestKit.BackfillBody(Guid.NewGuid(), PaymentRequestTestKit.BackfillItem(
            recordId, Hex(wrong), [Hex(wrong)], DateTimeOffset.UtcNow.AddHours(-1), netAmount: 100m));
        var backfillWaited = false;
        Task<HttpResponseMessage>? sent = null;
        _factory.Hook.Once(async _ =>
        {
            sent = Task.Run(() => kit.Requests.BackfillAsync(backfill));
            backfillWaited = await WaitsOnLockAsync(sent);
        });

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        sent.Should().NotBeNull("kanca geri doldurmayı ilk kayıttan önce başlatmalı");
        var reply = await OkAsync(await sent!.WaitAsync(WaitLimit));
        backfillWaited.Should().BeTrue("geri doldurma T'nin müşteri kilidinde bekledi");
        reply.GetProperty("records")[0].GetProperty("status").GetString().Should().Be("applied");
        var record = await kit.Requests.RecordAsync(recordId);
        record.Should().NotBeNull();
        (record!.OwnerWpfCustomerId, record.PersonKey).Should().Be((Hex(real), "c:" + Hex(real)), "kayıt doğru sahibe yazılır");
        record.Members.Select(m => m.WpfCustomerId).Should().Equal(Hex(real));
    }

    /// <summary>
    /// Açık ödeme isteği yarışı, geri doldurma önce: kanca geri doldurmanın kayıt eklemesinin hemen önünde düzeltmeyi başlatır.
    /// Geri doldurma T'nin müşteri kilidini paylaşımlı kipte tutuyor, düzeltme özel kilidinde bekler. Geri doldurma T'nin
    /// teslim edilmiş, ödenmemiş isteğini commit eder (200 <c>applied</c>, <c>c:T</c>); düzeltme kilit altında T'nin açık
    /// isteğini görür: 409 <c>not-eligible</c>, <c>reasons</c> yalnız <c>open-payment-request</c>. Bölünme yok: T asıl kayıt
    /// kalır, kayıt T'nin, düzeltmenin izi yok.
    /// </summary>
    [Fact]
    public async Task Once_commit_eden_geri_doldurma_duzeltmeyi_open_payment_request_ile_reddettirir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var session = await kit.Requests.SeedReleasedSessionAsync();
        var order = await kit.Requests.SeedOrderAsync(Hex(wrong), 100m, session);
        var body = await kit.FixBodyAsync(wrong, real);
        var recordId = Guid.NewGuid();
        var backfill = PaymentRequestTestKit.BackfillBody(Guid.NewGuid(), PaymentRequestTestKit.BackfillItem(
            recordId, Hex(wrong), [Hex(wrong)], DateTimeOffset.UtcNow.AddHours(-2),
            scopeKey: PaymentRequestTestKit.SessionScope(session), orderIds: [order.Id], netAmount: 100m));
        var fixWaited = false;
        Task<HttpResponseMessage>? fix = null;
        OnRequestRecordSave(async () =>
        {
            fix = Task.Run(() => kit.PostFixAsync(wrong.Id, body));
            fixWaited = await WaitsOnLockAsync(fix);
        });

        var reply = await OkAsync(await kit.Requests.BackfillAsync(backfill));

        reply.GetProperty("records")[0].GetProperty("status").GetString().Should().Be("applied");
        fix.Should().NotBeNull("kanca düzeltmeyi geri doldurmanın kayıt eklemesinden önce başlatmalı");
        var problem = await ExpectConflictAsync(await fix!.WaitAsync(WaitLimit), "not-eligible");
        fixWaited.Should().BeTrue("düzeltme T'nin müşteri kilidinde bekledi");
        problem.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Equal("open-payment-request");
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull("T asıl kayıt kalır");
        var record = await kit.Requests.RecordAsync(recordId);
        record.Should().NotBeNull();
        (record!.OwnerWpfCustomerId, record.PersonKey).Should().Be((Hex(wrong), "c:" + Hex(wrong)));
        await NoTracesAsync(wrong);
    }

    // ── Form alınışı ile düzeltme (dilim E, madde 2) ──────────────────────────

    /// <summary>
    /// Form alınışı düzeltmeyle yarışır (spec §9 #7, §13): ikisi T'nin yazımının anahtar kilidinde (<c>username-key</c>)
    /// sıralanır, düzeltme özel, alınış paylaşımlı kipte. İki sırada da sonuç aynıdır: R'nin telefonuyla gelen form düzeltme
    /// kaydının listesine girer, farklı telefonlu form takma adı işaretler.
    /// <list type="bullet">
    ///   <item><b>Düzeltme önce</b>, kanca K2: düzeltme gönderimleri taradı ve takma adı yazmak üzere; form gelir, kilitte bekler
    ///   ve düzeltmenin commit'inden sonra takma adı görür.</item>
    ///   <item><b>Alınış önce</b>: alınış takma adları okudu (yok) ve gönderimi kaydetmek üzere; düzeltme gelir, kilitte bekler ve
    ///   alınışın commit'inden sonra gönderimi tarar.</item>
    /// </list>
    /// Kilit olmasaydı ikisi birbirinin commit edilmemiş yazımını görmez; gönderim ne listeye girer ne işaret bırakırdı.
    /// </summary>
    [Theory]
    [InlineData(FixFirst, SameAsReal)]
    [InlineData(FixFirst, OtherPhone)]
    [InlineData(IntakeFirst, SameAsReal)]
    [InlineData(IntakeFirst, OtherPhone)]
    public async Task Form_alinisi_ve_duzeltme_ayni_anahtarda_siralanir(string order, string phoneKind)
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var realPhone = NewPhone();
        var wrong = await kit.RowAsync(wrongName);
        var real = await kit.RowAsync(realName, realPhone);
        await kit.FormAsync(null, f => f.InstagramUsername = $"ornek_{Guid.NewGuid():N}"); // formun ayarı önceden açılır
        var body = await kit.FixBodyAsync(wrong, real);
        var formPhone = phoneKind == SameAsReal ? realPhone : NewPhone(realPhone);
        var waited = false;
        IntakeFormSubmission submission;

        if (order == FixFirst)
        {
            Task<IntakeFormSubmission>? intake = null;
            _factory.Hook.Once(first =>
            {
                _factory.Hook.Once(async second =>
                {
                    intake = Task.Run(() => SubmitAsync(_factory, kit, formPhone, instagram: wrong.Username));
                    waited = await WaitsOnLockAsync(intake);
                });
                return Task.CompletedTask;
            });
            await OkAsync(await kit.PostFixAsync(wrong.Id, body));
            intake.Should().NotBeNull("kanca formu ikinci kayıttan önce göndermeli");
            submission = await intake!.WaitAsync(WaitLimit);
        }
        else
        {
            Task<HttpResponseMessage>? fix = null;
            _factory.Hook.Once(async _ =>
            {
                fix = Task.Run(() => kit.PostFixAsync(wrong.Id, body));
                waited = await WaitsOnLockAsync(fix);
            });
            submission = await SubmitAsync(_factory, kit, formPhone, instagram: wrong.Username);
            fix.Should().NotBeNull("kanca düzeltmeyi gönderimin kaydından önce başlatmalı");
            await OkAsync(await fix!.WaitAsync(WaitLimit));
        }

        waited.Should().BeTrue("ikinci gelen T'nin yazımının anahtar kilidinde bekledi");
        var traces = await TracesAsync(wrong);
        var record = traces.Records.Should().ContainSingle().Subject;
        var alias = traces.Aliases.Should().ContainSingle().Subject;
        var listed = await ListedAsync(kit, record.Id);
        if (phoneKind == SameAsReal)
        {
            listed.Should().Contain(submission.Id, "R'nin telefonuyla gelen form listeye girer");
            (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(NoMark);
        }
        else
        {
            listed.Should().NotContain(submission.Id, "farklı telefonlu form listeye girmez");
            (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(Mark(submission),
                "farklı telefonlu form takma adı işaretler");
        }
    }

    // ── Kilitlenme kurbanı ────────────────────────────────────────────────────

    /// <summary>
    /// Kilitlenme kurbanı (1205; spec §10, plan Görev 7 adım 7): düzeltmenin ikinci kaydının komutu kurban olur. Komut kancası
    /// <c>SqlException(1205)</c> fırlatır, komut sunucuya gitmez; kayıt hattının içinden fırlatıldığı için varsayılan yürütme
    /// stratejisi onu gerçeğindeki gibi sarar. 500 değil 409 <c>stale</c>; işlem geri alınır: R, T ve T'nin siparişi ilk
    /// hâlinde, iz yok. Yeniden denemek güvenlidir: aynı istek 200 alır.
    /// </summary>
    [Fact]
    public async Task Kilitlenme_kurbani_stale_ve_yazim_yok()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName);
        var order = await kit.OrderAsync(wrong);
        var body = await kit.FixBodyAsync(wrong, real);
        var (wrongBefore, realBefore) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));
        _factory.Deadlock.Once("INSERT INTO [CustomerUsernameAliases]");

        await ExpectConflictAsync(await kit.PostFixAsync(wrong.Id, body), "stale");

        _factory.Deadlock.Injected.Should().Be(1, "ikinci kaydın takma ad eklemesi kurban oldu");
        (await kit.ReloadAsync(wrong)).Should().BeEquivalentTo(wrongBefore, "T ilk hâlinde");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realBefore, "R'nin ilk kaydı da geri alınır");
        (await kit.Sales.OrderAsync(order.Id)).CustomerId.Should().Be(Hex(wrong), "T'nin siparişi taşınmaz");
        await NoTracesAsync(wrong);

        await OkAsync(await kit.PostFixAsync(wrong.Id, body));
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id, "yeniden denemek güvenlidir");
    }

    // ── Kilit bütçesi ─────────────────────────────────────────────────────────

    /// <summary>
    /// Bekleyen yolların kilit bütçesi seçenekten okunur (<see cref="CustomerUsernameFixOptions"/>; üretim varsayılanı 2 sn, bu
    /// sınıfın fabrikası geniş bütçe verir). Test yolun beklediği kilidi kendi işleminde tutar, yolun kilitte beklediğini SQL
    /// Server'dan görür ve kilidi sunucunun saatiyle üretim bütçesinden uzun tutup bırakır: sabit 2 sn'lik bütçe zaman aşımına
    /// düşerdi, geniş bütçeyle yol bekler ve başarır.
    /// <list type="bullet">
    ///   <item><b>Düzeltme</b>, T'nin müşteri kilidinde (bir itiş paylaşımlı tutuyor): 200, T kopya.</item>
    ///   <item><b>Düzeltme</b>, son kilidinde, T'nin yazımının anahtar kilidinde (bir form alınışı paylaşımlı tutuyor; önceki
    ///   kilitleri alınmıştır): 200, T kopya.</item>
    ///   <item><b>Kaldır</b>, takma adın yazımının anahtar kilidinde (bir form alınışı paylaşımlı tutuyor): 204.</item>
    ///   <item><b>begin</b> ve <b>geri doldurma</b>, T'nin müşteri kilidinde (bir düzeltme özel tutuyor): 200, kayıt yazılır.</item>
    ///   <item><b>Süpürme</b>, asıl kaydın müşteri kilidinde (bir itiş paylaşımlı tutuyor): geç siparişi taşır.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData(BudgetFix)]
    [InlineData(BudgetFixKey)]
    [InlineData(BudgetRemove)]
    [InlineData(BudgetBegin)]
    [InlineData(BudgetBackfill)]
    [InlineData(BudgetSweep)]
    public async Task Bekleyen_yol_secenekteki_genis_butceyle_uretim_butcesinden_uzun_bekler_ve_basarir(string path)
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var recordId = Guid.NewGuid();
        string resource;
        string mode;
        Func<Task> operation;
        Func<Task> verify;
        switch (path)
        {
            case BudgetFix:
            {
                var body = await kit.FixBodyAsync(wrong, real);
                (resource, mode) = (SalesCommandLock.CustomerResource(kit.LicenseId, wrong.Id), SalesCommandLock.SharedMode);
                operation = async () => await OkAsync(await kit.PostFixAsync(wrong.Id, body));
                verify = async () => (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id);
                break;
            }
            case BudgetFixKey:
            {
                var body = await kit.FixBodyAsync(wrong, real);
                (resource, mode) = (SalesCommandLock.UsernameKeyResource(
                    kit.LicenseId, wrong.Platform, WpfCustomerProjection.IdentityKeyOf(wrong.Username)), SalesCommandLock.SharedMode);
                operation = async () => await OkAsync(await kit.PostFixAsync(wrong.Id, body));
                verify = async () => (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id);
                break;
            }
            case BudgetRemove:
            {
                var pair = await FixedAsync(kit, NewPhone());
                (resource, mode) = (SalesCommandLock.UsernameKeyResource(
                    kit.LicenseId, pair.Alias.Platform, pair.Alias.IdentityKey), SalesCommandLock.SharedMode);
                operation = async () =>
                {
                    using var resp = await kit.Sales.Client.DeleteAsync(
                        $"/api/panel/customers/{pair.Real.Id:N}/username-aliases/{pair.Alias.Id}");
                    resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
                };
                verify = async () => (await AliasRowAsync(kit, pair.Alias.Id)).RemovedAt.Should().NotBeNull();
                break;
            }
            case BudgetBegin:
            {
                var lease = PaymentRequestTestKit.Body(recordId, Guid.NewGuid(), Hex(wrong), [Hex(wrong)]);
                (resource, mode) = (SalesCommandLock.CustomerResource(kit.LicenseId, wrong.Id), SalesCommandLock.ExclusiveMode);
                operation = async () => await RawOkAsync(await kit.Requests.BeginAsync(lease));
                verify = async () => (await kit.Requests.RecordAsync(recordId)).Should().NotBeNull();
                break;
            }
            case BudgetBackfill:
            {
                var backfill = PaymentRequestTestKit.BackfillBody(Guid.NewGuid(), PaymentRequestTestKit.BackfillItem(
                    recordId, Hex(wrong), [Hex(wrong)], DateTimeOffset.UtcNow.AddHours(-1), netAmount: 100m));
                (resource, mode) = (SalesCommandLock.CustomerResource(kit.LicenseId, wrong.Id), SalesCommandLock.ExclusiveMode);
                operation = async () => (await OkAsync(await kit.Requests.BackfillAsync(backfill)))
                    .GetProperty("records")[0].GetProperty("status").GetString().Should().Be("applied");
                verify = async () => (await kit.Requests.RecordAsync(recordId)).Should().NotBeNull();
                break;
            }
            case BudgetSweep:
            {
                await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
                var late = await kit.OrderAsync(wrong);
                (resource, mode) = (SalesCommandLock.CustomerResource(kit.LicenseId, real.Id), SalesCommandLock.SharedMode);
                operation = () => SweepAsync(wrong);
                verify = async () => (await kit.Sales.OrderAsync(late.Id)).CustomerId.Should().Be(Hex(real));
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(path), path, "Bilinmeyen yol.");
        }

        Task running;
        await using (await LockHolder.HoldAsync(_cs, resource, mode))
        {
            running = Task.Run(operation);
            (await WaitsOnLockAsync(running)).Should().BeTrue("yol testin tuttuğu kilitte bekler");
            await SqlServerClock.WaitUntilElapsedAsync(_cs, await SqlServerClock.NowAsync(_cs), HeldBeyondProductionBudget);
            running.IsCompleted.Should().BeFalse(
                "yol {0} süredir, üretim bütçesinden uzun, bekliyor ve hâlâ kilitte: bütçe seçenekten okunur",
                HeldBeyondProductionBudget);
        }

        await running.WaitAsync(WaitLimit);
        await verify();
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string NewGroup() => $"g-{Guid.NewGuid():N}";

    /// <summary>
    /// Kancayı ödeme isteği kaydı ekleyen ilk kayda kurar (<c>begin</c>'in kira yazımı): araya giren öbür kayıtlar (kopyanın
    /// kalp atışı) kancayı yeniden kurar ve geçer.
    /// </summary>
    private void OnRequestRecordSave(Func<Task> action)
    {
        Func<DbContext, Task>? arm = null;
        arm = async saving =>
        {
            if (!saving.ChangeTracker.Entries<PaymentRequestRecord>().Any(e => e.State == EntityState.Added))
            {
                _factory.Hook.Once(arm!);
                return;
            }
            await action();
        };
        _factory.Hook.Once(arm);
    }

    /// <summary>Kancayı <paramref name="match"/>'i tutan ilk kayda kurar; araya giren öbür kayıtlar kancayı yeniden kurar ve
    /// geçer.</summary>
    private void OnSave(Func<DbContext, bool> match, Func<DbContext, Task> action)
    {
        Func<DbContext, Task>? arm = null;
        arm = saving =>
        {
            if (match(saving)) return action(saving);
            _factory.Hook.Once(arm!);
            return Task.CompletedTask;
        };
        _factory.Hook.Once(arm);
    }

    /// <summary>Geç yazım süpürmesinin koşusu (Hangfire'ın yapacağı gibi kendi DI kapsamında).</summary>
    private async Task SweepAsync(WpfCustomerProjection wrong)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<UsernameFixSweepJob>()
            .RunAsync(_kit.LicenseId, wrong.Id, CancellationToken.None);
    }

    /// <summary>Kaydedilmekte olan bağlam bu satırı yazıyor mu (izlenen değişiklik; <c>Entries</c> değişiklikleri algılar).</summary>
    private static bool Writes(DbContext saving, Guid customerId) =>
        saving.ChangeTracker.Entries<WpfCustomerProjection>()
            .Any(e => e.State == EntityState.Modified && e.Entity.Id == customerId);

    /// <summary>Kaydedilmekte olan bağlam bu siparişi ya da dosyayı yazıyor mu (taşıma: müşterisi değişiyor).</summary>
    private static bool Moves<TEntity>(DbContext saving, Guid id) where TEntity : class =>
        saving.ChangeTracker.Entries<TEntity>()
            .Any(e => e.State == EntityState.Modified && Equals(e.Property("Id").CurrentValue, id)
                      && e.Property("CustomerId").IsModified);

    private static JsonElement Parse(string raw) => JsonSerializer.Deserialize<JsonElement>(raw, Web);

    private static async Task<string> RawOkAsync(HttpResponseMessage resp)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            return raw;
        }
    }

    private static async Task<JsonElement> OkAsync(HttpResponseMessage resp) => Parse(await RawOkAsync(resp));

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
    private Task<bool> WaitsOnLockAsync(Task request) => AppLockWaiterProbe.WaitsWhileRunningAsync(_cs, request, WaitLimit);

    /// <summary>Lisansı Mod Off'a geçirir (yalnız kip alanları): masaüstünün push'u siparişin ve dosyanın birimlerini yazar.</summary>
    private Task ModeOffAsync() =>
        _kit.Sales.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == _kit.LicenseId);
            (license.SalesSyncMode, license.SalesSyncModeChangedAt) = (SalesSyncMode.Off, DateTimeOffset.UtcNow);
        });

    /// <summary>Lisansın iade kuralını açar (<see cref="License.StockCancellationEnabledAt"/>): iade kaydı yalnız açık lisansta
    /// yazılır.</summary>
    private Task ReturnsOnAsync() =>
        _kit.Sales.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == _kit.LicenseId)).StockCancellationEnabledAt =
                DateTimeOffset.UtcNow.AddHours(-1));

    /// <summary>Yayıncı bilgisayarının tek satırlık müşteri itişi (format 2, birim damgalı).</summary>
    private Task<HttpResponseMessage> PushCustomerAsync(object item) =>
        _kit.Sales.Client.PostAsJsonAsync($"/api/v1/licenses/{_kit.LicenseId}/wpf-customers/sync",
            new { customers = new[] { item } });

    private static async Task PushOkAsync(HttpResponseMessage resp)
    {
        using (resp)
            resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Masaüstünün siparişi protokolsüz (v1) itişi, fiyatı <paramref name="price"/>; öbür alanlar sunucudaki gibi.</summary>
    private Task<HttpResponseMessage> PushOrderAsync(Order order, decimal price) =>
        _kit.Sales.Client.PostAsJsonAsync($"/api/v1/licenses/{_kit.LicenseId}/orders/sync", new
        {
            orders = new[]
            {
                new
                {
                    id = order.Id, sessionId = order.SessionId, customerId = order.CustomerId, platform = order.Platform,
                    username = order.Username, displayName = order.DisplayName, messageText = order.MessageText,
                    code = order.Code, price, addedAt = order.AddedAt, printedAt = order.PrintedAt,
                    cancelledAt = (DateTimeOffset?)null, cancelReason = (string?)null, isShippingFee = false,
                    isBackupPromoted = false, isTentativeBackup = false,
                },
            },
        });

    /// <summary>Masaüstünün dosyayı protokolsüz (v1) itişi, tutarı <paramref name="amount"/>; durum ve tarihler aynı.</summary>
    private Task<HttpResponseMessage> PushShipmentAsync(Shipment file, decimal amount) =>
        _kit.Sales.Client.PostAsJsonAsync($"/api/v1/licenses/{_kit.LicenseId}/shipments/sync", new
        {
            shipments = new[]
            {
                new
                {
                    id = file.Id, customerId = file.CustomerId, status = file.Status.ToString(), cumulativeAmount = amount,
                    createdAt = file.CreatedAt, heldAt = file.HeldAt, shippedAt = file.ShippedAt,
                },
            },
        });

    /// <summary>
    /// T'nin siparişi için kişi kapsamlı komut: masaüstünün <c>attach-shipment</c>'ı (aday kümesi o sipariş), panelin toplu
    /// iptali (<c>cancel-unshipped</c>) ya da panelin iade kaydı.
    /// </summary>
    private Task<HttpResponseMessage> PersonCommandAsync(string command, WpfCustomerProjection wrong, Order order) =>
        command switch
        {
            AttachShipment => _kit.Sales.SendAsync(
                _kit.Sales.AttachShipment(Guid.NewGuid(), Hex(wrong), Guid.NewGuid(), [order])),
            CancelUnshipped => _kit.Sales.Client.PostAsJsonAsync($"/api/panel/customers/{wrong.Id:N}/order-cancellations", new
            {
                requestId = Guid.NewGuid(),
                lines = new[] { new { orderId = order.Id, version = order.SyncVersion } },
                reason = "musteri-istegi",
            }),
            ReturnRecord => _kit.Sales.Client.PostAsJsonAsync("/api/panel/returns", new
            {
                batchId = Guid.NewGuid(),
                customerId = wrong.Id,
                lines = new[]
                {
                    new
                    {
                        orderId = order.Id, version = order.SyncVersion, kind = "Refund", refundDamaged = (bool?)null,
                        newVariantId = (Guid?)null,
                    },
                },
                ourFault = false,
                shippingFee = (decimal?)null,
                settingsVersion = 0,
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(command), command, "Bilinmeyen komut."),
        };

    /// <summary>T'nin ve R'nin bakiye tutarları.</summary>
    private Task<(decimal Wrong, decimal Real)> BalancesAsync(WpfCustomerProjection wrong, WpfCustomerProjection real) =>
        _kit.Sales.ReadDbAsync(async db =>
        {
            var balances = await db.CustomerBalances.AsNoTracking()
                .Where(b => b.LicenseId == _kit.LicenseId && (b.WpfCustomerId == wrong.Id || b.WpfCustomerId == real.Id))
                .ToDictionaryAsync(b => b.WpfCustomerId, b => b.Balance);
            return (balances.GetValueOrDefault(wrong.Id), balances.GetValueOrDefault(real.Id));
        });

    /// <summary>T'nin düzeltmesinin kalıcı izleri (<see cref="TracesAsync"/>).</summary>
    private sealed record Traces(
        IReadOnlyList<CustomerUsernameAlias> Aliases, IReadOnlyList<CustomerUsernameFixRecord> Records, int Audits);

    /// <summary>
    /// T'nin yazımının anahtarındaki takma adlar (kaldırılmışlar dahil), T'nin düzeltme kayıtları ve kiracının
    /// <c>customer.username-fix</c> denetim satırı sayısı (her test kendi kiracısını açar).
    /// </summary>
    private Task<Traces> TracesAsync(WpfCustomerProjection wrong) =>
        _kit.Sales.ReadDbAsync(async db =>
        {
            var key = WpfCustomerProjection.IdentityKeyOf(wrong.Username);
            return new Traces(
                await db.CustomerUsernameAliases.AsNoTracking()
                    .Where(a => a.LicenseId == _kit.LicenseId && a.Platform == wrong.Platform && a.IdentityKey == key)
                    .ToListAsync(),
                await db.CustomerUsernameFixRecords.AsNoTracking()
                    .Where(r => r.LicenseId == _kit.LicenseId && r.WrongCustomerId == wrong.Id)
                    .ToListAsync(),
                await db.AuditLogs.CountAsync(a => a.AdminId == _kit.TenantId && a.EventType == AuditEvents.CustomerUsernameFix));
        });

    /// <summary>Düzeltmenin hiçbir izi yok: takma ad, kalıcı kayıt, gönderim listesi ve denetim satırı.</summary>
    private async Task NoTracesAsync(WpfCustomerProjection wrong)
    {
        var traces = await TracesAsync(wrong);
        var listed = await _kit.Sales.ReadDbAsync(db => db.CustomerUsernameFixSubmissions.CountAsync());
        (traces.Aliases.Count, traces.Records.Count, listed, traces.Audits).Should().Be((0, 0, 0, 0),
            "takma ad, kayıt, liste ve denetim yazılmaz");
    }

    /// <summary>
    /// Komut kancası: kurulunca, metni verilen parçayı içeren ilk komutta sunucuya gitmeden <c>SqlException(1205)</c> fırlatır
    /// (kurban seçilmiş gibi) ve kendini kapatır. Kayıt hattının içinden fırlatıldığı için varsayılan yürütme stratejisi onu
    /// gerçeğindeki gibi sarar (emsal <c>BankDecisionDeadlockRelationalTests</c>). Kurulmamışken şeffaf.
    /// </summary>
    private sealed class DeadlockInjector : DbCommandInterceptor
    {
        private string? _fragment;
        private int _injected;

        public int Injected => Volatile.Read(ref _injected);

        public void Once(string fragment) => Volatile.Write(ref _fragment, fragment);

        private void ThrowIfArmed(DbCommand command)
        {
            if (Volatile.Read(ref _fragment) is not { } fragment
                || !command.CommandText.Contains(fragment, StringComparison.Ordinal)
                || !ReferenceEquals(Interlocked.CompareExchange(ref _fragment, null, fragment), fragment))
                return;
            Interlocked.Increment(ref _injected);
            throw SqlExceptionFactory.Create(1205, "Transaction was deadlocked and has been chosen as the deadlock victim.");
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ThrowIfArmed(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ThrowIfArmed(command);
            return ValueTask.FromResult(result);
        }
    }
}
