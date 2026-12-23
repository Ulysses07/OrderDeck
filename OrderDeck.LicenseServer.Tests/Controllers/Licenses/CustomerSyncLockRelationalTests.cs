using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Senkron itişinin müşteri kilidi (yazım düzeltmesi spec 2026-12-22 §10 "Senkron itişi", plan Görev 5): var olan asıl
/// kayıtları güncelleyen parti, güncellediği satırların kilidini (<see cref="SalesCommandLock.CustomerResource"/>) paylaşımlı
/// kipte, Id sırasıyla ve satırları okumadan önce tutar. İlk geçiş kilitsiz koşar ve kümeyi bulur; kilitler alınır, parti
/// kilit altında taze okumayla yeniden uygulanır. Yalnız ekleyen parti kilit almaz. Düzeltme aynı kaynağı özel kipte alır
/// (Görev 7); burada onun yerini testin kendi işleminde tuttuğu kilit alır. Kopyaya dönen satırın <c>MergedIntoId</c> jetonu
/// da burada: satırı asıl kayıt diye yüklemiş itiş 0 satır günceller, yeniden deneme kopya yoluna girer (§10 adım 4). Kilit
/// beklenirken satır kopyaya dönerse ikinci geçiş kilitli kümede olmayan asıl kayda yazmak ister: küme genişler, ikinci
/// denemede de değişirse 409. Kümenin bekleme süresi tek bütçedir.
///
/// <para>Gerçek SQL Server şart: kilit (<c>sp_getapplock</c>) ve işlem InMemory'de yok. Bekleme sabit süreyle varsayılmaz,
/// SQL Server'dan okunur (<see cref="AppLockWaiterProbe"/>). Rakip yazımlar kancasız ayrı bağlamdan. Testcontainers
/// kullandığı için canlı yayın sırasında ÇALIŞTIRILMAZ.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class CustomerSyncLockRelationalTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private RaceRelationalApiFactory _factory = null!;

    public CustomerSyncLockRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new RaceRelationalApiFactory(_cs);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private sealed record RedirectBody(Guid Id, Guid CanonicalId);
    private sealed record SyncBody(int Synced, int RetroactiveMatches, List<RedirectBody> Redirects);

    private const string Real = "ornek_hesap";
    private const string Wrong = "ornekhesap";

    [Fact]
    public async Task Kaynak_adi_ve_sirasi_sabittir()
    {
        var licenseId = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        SalesCommandLock.CustomerResource(licenseId, a)
            .Should().Be("customer-sync:" + licenseId.ToString("N") + ":" + a.ToString("N"))
            .And.MatchRegex("^customer-sync:[0-9a-f]{32}:[0-9a-f]{32}$", "küçük harf N hex: sp_getapplock adları ikili karşılaştırır");

        // Sıra Id'nin "N" yazımının ordinal sırasıdır; küme ters sırayla verilir. Ayrı bir oturum bir kaynağı HAM adıyla
        // tutar: istekçi onda bekliyorsa ad da birebir aynıdır.
        var (first, second) = string.CompareOrdinal(a.ToString("N"), b.ToString("N")) < 0 ? (a, b) : (b, a);
        (await LocksWhileBlockedAsync(licenseId, held: first, requested: [second, first]))
            .Should().Be((0, 1), "ilk sıradaki tutuluyor: istekçi ondan önce hiçbir kilit almadı, onda bekliyor");
        (await LocksWhileBlockedAsync(licenseId, held: second, requested: [second, first]))
            .Should().Be((1, 1), "ikinci sıradaki tutuluyor: ilki alındı, ikincide bekleniyor");
    }

    [Fact]
    public async Task Guncelleyen_itis_ozel_kilidi_bekler_ekleyen_itis_beklemez()
    {
        var (client, licenseId) = await SetupAsync();
        var real = await SeedCustomerAsync(licenseId, Real);
        var newcomer = Guid.NewGuid();
        Task<HttpResponseMessage> update;
        await using (var fix = await LockHolder.AcquireAsync(_cs, licenseId, [real], SalesCommandLock.ExclusiveMode))
        {
            // R'nin kilidi tutulurken önce yalnız yeni müşteri ekleyen parti: kilit almaz, hemen biter (R'yi isteseydi zaman
            // aşımında 409 dönerdi). Güncelleyen itişten önce gönderilir: onun bekleme süresiyle yarışmaz.
            var inserted = await client.PostAsJsonAsync(SyncUrl(licenseId),
                Batch(NameItem(newcomer, $"u-{Guid.NewGuid():N}", "Yeni Musteri")));
            inserted.StatusCode.Should().Be(HttpStatusCode.OK, await inserted.Content.ReadAsStringAsync());

            update = Task.Run(() => client.PostAsJsonAsync(SyncUrl(licenseId), Batch(NameItem(real, Real, "Yeni Ad"))));
            (await WaitsOnLockAsync(update)).Should().BeTrue("R'yi güncelleyen itiş R'nin müşteri kilidinde bekler");
            update.IsCompleted.Should().BeFalse("güncelleyen itiş kilit bırakılana dek bekler");
        }

        (await OkBodyAsync(await update.WaitAsync(WaitLimit))).Synced.Should().Be(1);
        (await RowAsync(real)).FullName.Should().Be("Yeni Ad", "kilit bırakılınca itiş taze okumayla yazdı");
        (await RowAsync(newcomer)).MergedIntoId.Should().BeNull();
    }

    [Fact]
    public async Task Baska_satiri_guncelleyen_itis_beklemez()
    {
        var (client, licenseId) = await SetupAsync();
        var real = await SeedCustomerAsync(licenseId, Real);
        var otherName = $"u-{Guid.NewGuid():N}";
        var other = await SeedCustomerAsync(licenseId, otherName);
        HttpResponseMessage resp;
        await using (var fix = await LockHolder.AcquireAsync(_cs, licenseId, [real], SalesCommandLock.ExclusiveMode))
        {
            // Beklerse zaman aşımında 409 dönerdi.
            resp = await client.PostAsJsonAsync(SyncUrl(licenseId), Batch(NameItem(other, otherName, "Yeni Ad")));
        }

        (await OkBodyAsync(resp)).Synced.Should().Be(1, "düzeltmenin yazmadığı satırı güncelleyen itiş beklemez");
        (await RowAsync(other)).FullName.Should().Be("Yeni Ad");
    }

    [Fact]
    public async Task Iki_itis_ayni_satirda_birbirini_beklemez()
    {
        var (client, licenseId) = await SetupAsync();
        var real = await SeedCustomerAsync(licenseId, Real);
        HttpResponseMessage resp;
        // Öbür bilgisayarın itişi R'nin kilidini paylaşımlı tutuyor (itişin kendi yardımcısıyla).
        await using (var otherComputer = await LockHolder.AcquireAsync(_cs, licenseId, [real], SalesCommandLock.SharedMode))
        {
            resp = await client.PostAsJsonAsync(SyncUrl(licenseId), Batch(NameItem(real, Real, "Yeni Ad")));
        }

        (await OkBodyAsync(resp)).Synced.Should().Be(1, "paylaşımlı kipler birbirini beklemez");
        (await RowAsync(real)).FullName.Should().Be("Yeni Ad");
    }

    [Fact]
    public async Task Kilit_beklerken_degisen_R_ezilmez()
    {
        var (client, licenseId) = await SetupAsync();
        var now = DateTimeOffset.UtcNow;
        var real = await SeedCustomerAsync(licenseId, Real, fullName: "Eski Ad", fullNameChangedAt: now.AddHours(-2));
        var pushedAt = now.AddHours(-1);
        var fixedAt = now.AddMinutes(-1);
        Task<HttpResponseMessage> push;
        await using (var fix = await LockHolder.AcquireAsync(_cs, licenseId, [real], SalesCommandLock.ExclusiveMode))
        {
            // İtişin ilk geçişi R'yi kilitsiz okudu ("Eski Ad"): onun damgasından yeni adı yazacaktı. Şimdi kilitte bekliyor.
            push = Task.Run(() => client.PostAsJsonAsync(SyncUrl(licenseId),
                Batch(NameItem(real, Real, "Itisin Adi", pushedAt))));
            (await WaitsOnLockAsync(push)).Should().BeTrue("itiş R'yi okuduktan sonra R'nin kilidinde bekler");

            // Düzeltme kilidi tutarken R'yi taze damgayla yazar ve commit eder: kilit bırakılır.
            var row = await fix.Db.WpfCustomerProjections.SingleAsync(p => p.Id == real);
            row.FullName = "Duzeltmenin Adi";
            row.FullNameChangedAt = fixedAt;
            await fix.CommitAsync();
        }

        (await OkBodyAsync(await push.WaitAsync(WaitLimit))).Synced.Should().Be(1);
        var stored = await RowAsync(real);
        stored.FullName.Should().Be("Duzeltmenin Adi",
            "itiş kilit altında taze okudu: eski damgalı adı düzeltmenin taze damgalı adını ezmedi (R'de kayıp güncelleme yok)");
        stored.FullNameChangedAt.Should().Be(fixedAt);
    }

    [Fact]
    public async Task Kilit_zaman_asiminda_bugunku_cakisma_yaniti()
    {
        var (client, licenseId) = await SetupAsync();
        var seededAt = DateTimeOffset.UtcNow.AddHours(-1);
        var real = await SeedCustomerAsync(licenseId, Real, fullName: "Eski Ad", fullNameChangedAt: seededAt);
        HttpResponseMessage resp;
        DateTime start, end;
        await using (var fix = await LockHolder.AcquireAsync(_cs, licenseId, [real], SalesCommandLock.ExclusiveMode))
        {
            // Süre SQL Server'ın saatiyle: kilit süresini konteynerin saati sayar, sınayıcının saati ondan kayabilir.
            start = await SqlServerClock.NowAsync(_cs);
            resp = await client.PostAsJsonAsync(SyncUrl(licenseId), Batch(NameItem(real, Real, "Yeni Ad")));
            end = await SqlServerClock.NowAsync(_cs);
        }

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        var problem = (await resp.Content.ReadFromJsonAsync<ProblemDetails>())!;
        problem.Title.Should().Be("sync-conflict", "bugünkü çakışma yanıtı: istemci partiyi sonraki turda yeniden gönderir");
        problem.Detail.Should().Be("Müşteri verisi eşzamanlı değişti; güncel durumla yeniden deneyin.");
        problem.Status.Should().Be(StatusCodes.Status409Conflict);
        (end - start).Should().BeGreaterThanOrEqualTo(SalesCommandLock.DefaultTimeout - TimeSpan.FromMilliseconds(500),
            "itiş kilidi zaman aşımına dek bekledi (sunucunun saatiyle)");
        var stored = await RowAsync(real);
        stored.FullName.Should().Be("Eski Ad", "satır yazılmadı");
        stored.FullNameChangedAt.Should().Be(seededAt);
    }

    [Fact]
    public async Task T_yi_asil_diye_yuklemis_itis_kopya_yoluna_doner()
    {
        var (client, licenseId) = await SetupAsync();
        var real = await SeedCustomerAsync(licenseId, Real);
        var wrong = await SeedCustomerAsync(licenseId, Wrong);
        var phone = TestPhone.NewE164();
        var hookedOnWrong = false;
        // İtiş T'yi asıl kayıt diye okudu ve telefonu ona yazmak üzere; kaydından hemen önce birleştirme T'yi R'nin kopyası
        // yapar (kilitsiz yazıcı: birleştirme işi). T'nin MergedIntoId jetonu itişin UPDATE'ini 0 satıra düşürür.
        _factory.Hook.Once(async saving =>
        {
            hookedOnWrong = saving.ChangeTracker.Entries<WpfCustomerProjection>()
                .Any(e => e.State == EntityState.Modified && e.Entity.Id == wrong);
            await MergeAsync(wrong, real);
        });

        var body = await OkBodyAsync(await client.PostAsJsonAsync(SyncUrl(licenseId), Batch(PhoneItem(wrong, Wrong, phone))));

        hookedOnWrong.Should().BeTrue("kanca itişin T'yi asıl kayıt diye yazan ilk kaydında tetiklendi");
        _factory.Hook.ConcurrencyFailures.Should().Be(1, "T'nin MergedIntoId jetonu ilk kaydı düşürdü, yeniden deneme indi");
        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(wrong, real),
            "yeniden deneme taze okudu ve kopya yoluna girdi");
        var t = await RowAsync(wrong);
        t.MergedIntoId.Should().Be(real);
        t.Phone.Should().BeNull("kopya satırına kişisel veri yazılmaz");
        (await RowAsync(real)).Phone.Should().Be(phone, "veri asıl kayda indi");
    }

    [Fact]
    public async Task Devralinan_gecici_satir_da_kilitlenir()
    {
        var (client, licenseId) = await SetupAsync();
        var provisional = await SeedCustomerAsync(licenseId, Real, createdByShopper: true);
        var w = Guid.NewGuid();
        Task<HttpResponseMessage> push;
        await using (var fix = await LockHolder.AcquireAsync(_cs, licenseId, [provisional], SalesCommandLock.ExclusiveMode))
        {
            // Yayıncı kişiyi kendi Id'siyle (W) gönderir: devralmada geçici satır aynı geçişte kopyaya döner. Özgün hâli asıl
            // kayıttır, güncellenen kümeye girer.
            push = Task.Run(() => client.PostAsJsonAsync(SyncUrl(licenseId), Batch(NameItem(w, Real, "Yayincinin Kaydi"))));
            (await WaitsOnLockAsync(push)).Should().BeTrue("devralınan geçici satırın kilidi de alınır");
        }

        (await OkBodyAsync(await push.WaitAsync(WaitLimit))).Redirects.Should().BeEmpty("devralmada W asıl kayıt");
        (await RowAsync(provisional)).MergedIntoId.Should().Be(w);
        (await RowAsync(w)).MergedIntoId.Should().BeNull();
    }

    // ── Kümenin genişlemesi (§10 adım 4, plan Görev 5 "İtişin biçimi" 4): Görev 7'nin yarışı. Düzeltme T ile R'yi özel tutar;
    //    T'yi güncelleyen itiş T'nin kilidinde bekler. Düzeltme T'yi R'nin kopyası yapıp commit eder: itişin kilit altındaki
    //    ikinci geçişi veriyi kilitli kümede olmayan R'ye yönlendirir. Deneme geri alınır, küme R'yle genişler, parti yeniden
    //    uygulanır; ikinci denemede de küme değişirse 409. Burada R'yi ayrı bir tutucu özel tutar: genişleme olmasaydı itiş T'nin
    //    kilidini alır almaz R'ye kilitsiz yazıp 200 dönerdi.

    [Fact]
    public async Task Kilit_beklerken_kopyaya_donen_satirin_asil_kaydi_da_kilitlenir()
    {
        var (client, licenseId) = await SetupAsync();
        var real = await SeedCustomerAsync(licenseId, Real);
        var wrong = await SeedCustomerAsync(licenseId, Wrong);
        var phone = TestPhone.NewE164();
        var batch = Batch(PhoneItem(wrong, Wrong, phone));
        HttpResponseMessage blocked;
        await using (var holdsReal = await LockHolder.AcquireAsync(_cs, licenseId, [real], SalesCommandLock.ExclusiveMode))
        {
            Task<HttpResponseMessage> push;
            await using (var fix = await LockHolder.AcquireAsync(_cs, licenseId, [wrong], SalesCommandLock.ExclusiveMode))
            {
                push = Task.Run(() => client.PostAsJsonAsync(SyncUrl(licenseId), batch));
                (await WaitsOnHeldLockAsync(push, fix)).Should().BeTrue("T'yi güncelleyen itiş T'nin kilidinde bekler");
                await MakeCopyAndCommitAsync(fix, wrong, real);
            }

            // R itiş bitene dek tutulur: genişleyen küme R'nin kilidinde zaman aşımına düşer.
            blocked = await push.WaitAsync(WaitLimit);
        }

        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, await blocked.Content.ReadAsStringAsync());
        (await blocked.Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be("sync-conflict");
        (await RowAsync(real)).Phone.Should().BeNull("R'nin kilidi alınamadı: R'ye kilitsiz yazılmadı");
        var t = await RowAsync(wrong);
        t.MergedIntoId.Should().Be(real);
        t.Phone.Should().BeNull();

        // R bırakıldı: aynı parti yeniden itilince R'nin kilidi alınır, veri asıl kayda iner.
        var body = await OkBodyAsync(await client.PostAsJsonAsync(SyncUrl(licenseId), batch));
        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(wrong, real));
        (await RowAsync(real)).Phone.Should().Be(phone);
        (await RowAsync(wrong)).Phone.Should().BeNull("kopya satırına kişisel veri yazılmaz");
    }

    [Fact]
    public async Task Genisleyen_kumenin_kilidi_birakilinca_veri_asil_kayda_iner()
    {
        var (client, licenseId) = await SetupAsync();
        var real = await SeedCustomerAsync(licenseId, Real);
        var wrong = await SeedCustomerAsync(licenseId, Wrong);
        var phone = TestPhone.NewE164();
        Task<HttpResponseMessage> push;
        await using (var holdsReal = await LockHolder.AcquireAsync(_cs, licenseId, [real], SalesCommandLock.ExclusiveMode))
        {
            await using (var fix = await LockHolder.AcquireAsync(_cs, licenseId, [wrong], SalesCommandLock.ExclusiveMode))
            {
                push = Task.Run(() => client.PostAsJsonAsync(SyncUrl(licenseId), Batch(PhoneItem(wrong, Wrong, phone))));
                (await WaitsOnHeldLockAsync(push, fix)).Should().BeTrue("T'yi güncelleyen itiş T'nin kilidinde bekler");
                await MakeCopyAndCommitAsync(fix, wrong, real);
            }

            (await WaitsOnHeldLockAsync(push, holdsReal)).Should().BeTrue(
                "ikinci geçiş veriyi R'ye yönlendirdi: küme R'yle genişledi, itiş R'nin kilidinde bekler");
        }

        var body = await OkBodyAsync(await push.WaitAsync(WaitLimit));
        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(wrong, real),
            "genişleyen kümeyle yeniden deneme kopya yoluna girdi");
        (await RowAsync(real)).Phone.Should().Be(phone, "R'nin kilidi alındıktan sonra veri asıl kayda indi");
        var t = await RowAsync(wrong);
        t.MergedIntoId.Should().Be(real);
        t.Phone.Should().BeNull("kopya satırına kişisel veri yazılmaz");
    }

    [Fact]
    public async Task Genisleyen_kume_ikinci_denemede_de_degisirse_bugunku_cakisma_yaniti()
    {
        // Genişleme bir kez (MaxAttempts): itiş genişleyen kümede R'nin kilidinde beklerken R'nin tutucusu R'yi başka bir asıl
        // kaydın (S) kopyası yapıp commit eder. İkinci denemenin kilit altındaki geçişi veriyi zincirle S'ye yönlendirir; S de
        // kilitli kümede değil, deneme hakkı bitti: 409, hiçbir satır yazılmaz. Kilitlerin hepsi boştur: ret zaman aşımı değildir.
        var (client, licenseId) = await SetupAsync();
        var real = await SeedCustomerAsync(licenseId, Real);
        var wrong = await SeedCustomerAsync(licenseId, Wrong);
        var other = await SeedCustomerAsync(licenseId, $"u-{Guid.NewGuid():N}");
        var phone = TestPhone.NewE164();
        Task<HttpResponseMessage> push;
        await using (var holdsReal = await LockHolder.AcquireAsync(_cs, licenseId, [real], SalesCommandLock.ExclusiveMode))
        {
            await using (var fix = await LockHolder.AcquireAsync(_cs, licenseId, [wrong], SalesCommandLock.ExclusiveMode))
            {
                push = Task.Run(() => client.PostAsJsonAsync(SyncUrl(licenseId), Batch(PhoneItem(wrong, Wrong, phone))));
                (await WaitsOnHeldLockAsync(push, fix)).Should().BeTrue("T'yi güncelleyen itiş T'nin kilidinde bekler");
                await MakeCopyAndCommitAsync(fix, wrong, real);
            }

            (await WaitsOnHeldLockAsync(push, holdsReal)).Should().BeTrue("genişleyen küme R'nin kilidinde bekler");
            await MakeCopyAndCommitAsync(holdsReal, real, other);
        }

        var resp = await push.WaitAsync(WaitLimit);
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        (await resp.Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be("sync-conflict");
        (await RowAsync(other)).Phone.Should().BeNull("S kilitli kümede değildi: S'ye yazılmadı");
        (await RowAsync(real)).MergedIntoId.Should().Be(other);
        var t = await RowAsync(wrong);
        t.MergedIntoId.Should().Be(real);
        t.Phone.Should().BeNull();
    }

    [Fact]
    public async Task Kume_icin_bekleme_suresi_tek_butcedir()
    {
        // Süre bütün küme içindir: her sp_getapplock kalan süreyle bekler, birinci kaynakta geçen süre ikincinin beklemesinden
        // düşer. Bütçe 4 sn; birinci kaynak 3. saniyede bırakılır, ikincisi hiç bırakılmaz. Tek bütçede ret bütçe dolunca (~4 sn)
        // gelir; çağrı başına süre olsaydı ikinci kaynakta bir bütçe daha beklenir, ret en erken 7. saniyede (3 sn + bütçe)
        // gelirdi. Eşik 5,5 sn: iki sonucun ortası, iki yanda da 1,5 sn pay (yüklü koşucuda istemci gecikmesi).
        var licenseId = Guid.NewGuid();
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();
        var (first, second) = string.CompareOrdinal(x.ToString("N"), y.ToString("N")) < 0 ? (x, y) : (y, x);
        var budget = TimeSpan.FromSeconds(4);
        var firstHeld = TimeSpan.FromSeconds(3);
        var threshold = TimeSpan.FromSeconds(5.5);
        await using var holdsSecond = await LockHolder.AcquireAsync(_cs, licenseId, [second], SalesCommandLock.ExclusiveMode);
        await using var holdsFirst = await LockHolder.AcquireAsync(_cs, licenseId, [first], SalesCommandLock.ExclusiveMode);
        await using var requester = NewDb();
        await using var requesting = await requester.Database.BeginTransactionAsync();
        var session = ((SqlConnection)requester.Database.GetDbConnection()).ServerProcessId;

        var clock = Stopwatch.StartNew();
        var acquire = Task.Run(() => SalesCommandLock.AcquireCustomersAsync(
            requester, licenseId, [second, first], budget, CancellationToken.None, SalesCommandLock.SharedMode));
        (await WaitsOnHeldLockAsync(acquire, holdsFirst)).Should().BeTrue("istekçi sıradaki birinci kaynakta bekler");
        var untilRelease = firstHeld - clock.Elapsed;
        if (untilRelease > TimeSpan.Zero) await Task.Delay(untilRelease);
        await holdsFirst.ReleaseAsync();
        (await WaitsOnHeldLockAsync(acquire, holdsSecond)).Should().BeTrue("birinci kaynak alındı, istekçi ikincide bekler");

        var act = () => acquire.WaitAsync(WaitLimit);
        await act.Should().ThrowAsync<SalesCommandRejection>();
        clock.Stop();
        clock.Elapsed.Should().BeLessThan(threshold,
            "ikinci kaynak yalnız kalan süreyle beklendi; çağrı başına süreyle ret en erken 3 sn + bütçe (7 sn) sonra gelirdi");
        (await AppLocksOfAsync(session)).Should().Be((1, 0), "ret o ana dek alınan kilidi işlem bitene dek bırakmaz");
        await requesting.RollbackAsync();
    }

    // ── Yardımcılar ─────────────────────────────────────────────────────────────

    private static string SyncUrl(Guid licenseId) => $"/api/v1/licenses/{licenseId}/wpf-customers/sync";

    private static object Batch(params object[] items) => new { customers = items };

    /// <summary>Yayıncı bilgisayarının format 2 gönderimi: ad damgalı (varsayılan damga şimdi).</summary>
    private static object NameItem(Guid id, string username, string fullName, DateTimeOffset? at = null)
    {
        var t = at ?? DateTimeOffset.UtcNow;
        return new { id, platform = "tiktok", username, fullName, fullNameChangedAt = t, updatedAt = t, format = 2 };
    }

    /// <summary>Yayıncı bilgisayarının format 2 gönderimi: telefon damgalı.</summary>
    private static object PhoneItem(Guid id, string username, string phone)
    {
        var t = DateTimeOffset.UtcNow;
        return new { id, platform = "tiktok", username, phone, phoneChangedAt = t, updatedAt = t, format = 2 };
    }

    private static async Task<SyncBody> OkBodyAsync(HttpResponseMessage resp)
    {
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<SyncBody>())!;
    }

    private LicenseDbContext NewDb() => new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_cs).Options);

    /// <summary>Oturum açmış yayıncı ve lisansı. Fabrikanın ilk isteği veritabanını göçlerle kurar.</summary>
    private async Task<(HttpClient Client, Guid LicenseId)> SetupAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            // LicenseKey HasMaxLength(40) — gerçek SQL'de tam Guid taşar.
            LicenseKey = "sync-lock-" + Guid.NewGuid().ToString("N")[..12],
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = now,
            ExpiresAt = now.AddDays(30),
        };
        await using var db = NewDb();
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return (client, license.Id);
    }

    /// <summary>"Başka bir bilgisayarın" daha önce gönderdiği asıl kayıt — kancasız, ayrı bir bağlamdan.</summary>
    private async Task<Guid> SeedCustomerAsync(
        Guid licenseId, string username, string? fullName = null, DateTimeOffset? fullNameChangedAt = null,
        bool createdByShopper = false)
    {
        var row = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "tiktok", Username = username, FullName = fullName,
            FullNameChangedAt = fullNameChangedAt, CreatedByShopper = createdByShopper,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1),
        };
        await using var db = NewDb();
        db.WpfCustomerProjections.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<WpfCustomerProjection> RowAsync(Guid id)
    {
        await using var db = NewDb();
        // Kopyalar varsayılan sorgulardan gizli (A5b) — burada açıkça istenir.
        return await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == id);
    }

    /// <summary>Yazım düzeltmesi ya da birleştirme işi gibi (<c>CustomerMergeCore</c>'un satıra yazdığı), kilitsiz ayrı bir
    /// bağlamdan: <paramref name="copy"/>'nin kişisel alanları boşalır ve satır <paramref name="into"/>'nun kopyası olur.</summary>
    private async Task MergeAsync(Guid copy, Guid into)
    {
        await using var db = NewDb();
        var row = await db.WpfCustomerProjections.SingleAsync(p => p.Id == copy);
        row.ScrubPersonal();
        row.MergedIntoId = into;
        await db.SaveChangesAsync();
    }

    /// <summary>İtişin bir uygulama kilidinde beklediğini SQL Server'dan okur. İtiş beklemeden biterse (kilit almadı ya da
    /// beklemedi) hemen false; sabit süre varsayılmaz.</summary>
    private Task<bool> WaitsOnLockAsync(Task push) =>
        WaitsWhileRunningAsync(push, ct => AppLockWaiterProbe.WaitForWaiterAsync(_cs, WaitLimit, ct));

    /// <summary><see cref="WaitsOnLockAsync"/> gibi, ama yalnız <paramref name="holder"/>'ın tuttuğu bir kaynaktaki bekleme sayılır:
    /// bekleyen istek tutucunun verilmiş kilidiyle aynı kaynaktadır (<c>sys.dm_tran_locks.resource_description</c>; uygulama
    /// kilidinde adın başı ve tam adın özeti). Başka bir kaynaktaki bekleme sayılmaz.</summary>
    private Task<bool> WaitsOnHeldLockAsync(Task push, LockHolder holder) =>
        WaitsWhileRunningAsync(push, ct => WaitForWaiterOnAsync(holder.Session, ct));

    private static async Task<bool> WaitsWhileRunningAsync(Task push, Func<CancellationToken, Task<bool>> waitForWaiter)
    {
        using var stop = new CancellationTokenSource();
        var probe = waitForWaiter(stop.Token);
        if (await Task.WhenAny(probe, push) == probe) return await probe;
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

    /// <summary>Bu veritabanında, <paramref name="holderSession"/> oturumunun tuttuğu bir uygulama kilidinde bekleyen istek
    /// görülene ya da <see cref="WaitLimit"/> dolana kadar yoklar (<see cref="AppLockWaiterProbe"/> deseni).</summary>
    private async Task<bool> WaitForWaiterOnAsync(int holderSession, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + WaitLimit;
        await using var conn = new SqlConnection(_cs);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM sys.dm_tran_locks AS w
            WHERE w.resource_type = 'APPLICATION' AND w.request_status = 'WAIT' AND w.resource_database_id = DB_ID()
              AND w.resource_description IN (
                  SELECT g.resource_description FROM sys.dm_tran_locks AS g
                  WHERE g.resource_type = 'APPLICATION' AND g.request_status = 'GRANT' AND g.resource_database_id = DB_ID()
                    AND g.request_session_id = @holder)
            """;
        cmd.Parameters.Add(new SqlParameter("@holder", SqlDbType.Int) { Value = holderSession });
        while (true)
        {
            if ((int)(await cmd.ExecuteScalarAsync(ct))! > 0) return true;
            if (DateTimeOffset.UtcNow >= deadline) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
        }
    }

    /// <summary>Düzeltme gibi, tutucunun özel kilidi altında: <paramref name="copy"/>'nin kişisel alanları boşalır ve satır
    /// <paramref name="into"/>'nun kopyası olur (<c>CustomerMergeCore</c>'un satıra yazdığı); tutucu commit eder, kilitlerini
    /// bırakır.</summary>
    private static async Task MakeCopyAndCommitAsync(LockHolder holder, Guid copy, Guid into)
    {
        var row = await holder.Db.WpfCustomerProjections.SingleAsync(p => p.Id == copy);
        row.ScrubPersonal();
        row.MergedIntoId = into;
        await holder.CommitAsync();
    }

    /// <summary>
    /// Ayrı bir oturum <paramref name="held"/>'in kaynağını HAM adıyla (<c>customer-sync:{lisans:N}:{müşteri:N}</c>) özel
    /// tutarken küme <paramref name="requested"/> sırasıyla, paylaşımlı istenir. İstekçi beklerken onun uygulama kilitleri
    /// sayılır (<c>sys.dm_tran_locks</c>: verilen, bekleyen). Sonra tutan bırakır; istekçi kümeyi tümüyle alır ve geri alır.
    /// </summary>
    private async Task<(int Granted, int Waiting)> LocksWhileBlockedAsync(Guid licenseId, Guid held, Guid[] requested)
    {
        await using var blocker = new SqlConnection(_cs);
        await blocker.OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        await using (var hold = blocker.CreateCommand())
        {
            hold.Transaction = blocking;
            hold.CommandText = """
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction',
                    @LockTimeout = 0;
                SELECT @result;
                """;
            hold.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255)
            {
                Value = "customer-sync:" + licenseId.ToString("N") + ":" + held.ToString("N"),
            });
            ((int)(await hold.ExecuteScalarAsync())!).Should().BeGreaterThanOrEqualTo(0, "tutan kaynağı hemen alır");
        }

        await using var requester = NewDb();
        await using var requesting = await requester.Database.BeginTransactionAsync();
        var session = ((SqlConnection)requester.Database.GetDbConnection()).ServerProcessId;
        var acquire = Task.Run(() => SalesCommandLock.AcquireCustomersAsync(
            requester, licenseId, requested, WaitLimit, CancellationToken.None, SalesCommandLock.SharedMode));
        (int Granted, int Waiting) whileBlocked;
        try
        {
            (await AppLockWaiterProbe.WaitForWaiterAsync(_cs, WaitLimit, CancellationToken.None))
                .Should().BeTrue("istekçi tutulan kaynakta bekler: ad birebir aynı");
            whileBlocked = await AppLocksOfAsync(session);
        }
        finally
        {
            await blocking.RollbackAsync();
        }

        await acquire.WaitAsync(WaitLimit);
        (await AppLocksOfAsync(session)).Should().Be((requested.Distinct().Count(), 0), "bırakılınca küme tümüyle alınır");
        await requesting.RollbackAsync();
        return whileBlocked;
    }

    /// <summary>Bir oturumun bu veritabanındaki uygulama kilitleri: verilen ve bekleyen istek sayısı.</summary>
    private async Task<(int Granted, int Waiting)> AppLocksOfAsync(int session)
    {
        await using var conn = new SqlConnection(_cs);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COALESCE(SUM(CASE WHEN request_status = 'GRANT' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN request_status = 'WAIT' THEN 1 ELSE 0 END), 0)
            FROM sys.dm_tran_locks
            WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID() AND request_session_id = @session
            """;
        cmd.Parameters.Add(new SqlParameter("@session", SqlDbType.Int) { Value = session });
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    /// <summary>
    /// Testin kendi işleminde tuttuğu müşteri kilitleri: yazım düzeltmesinin özel kilidi ya da öbür bilgisayarın itişinin
    /// paylaşımlı kilidi, üretimdeki yardımcıyla (<see cref="SalesCommandLock.AcquireCustomersAsync"/>). Bağlam
    /// (<see cref="Db"/>) aynı işlemdedir. <see cref="CommitAsync"/> bağlamın yazımını kaydedip commit eder; <see cref="ReleaseAsync"/>
    /// ve çıkış geri alır. Üçü de kilitleri bırakır.
    /// </summary>
    private sealed class LockHolder : IAsyncDisposable
    {
        private readonly IDbContextTransaction _transaction;
        private bool _finished;

        private LockHolder(LicenseDbContext db, IDbContextTransaction transaction)
        {
            Db = db;
            _transaction = transaction;
        }

        public LicenseDbContext Db { get; }

        /// <summary>Kilitleri tutan SQL Server oturumu.</summary>
        public int Session => ((SqlConnection)Db.Database.GetDbConnection()).ServerProcessId;

        public static async Task<LockHolder> AcquireAsync(
            string connectionString, Guid licenseId, IReadOnlyCollection<Guid> customers, string mode)
        {
            var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);
            var transaction = await db.Database.BeginTransactionAsync();
            var holder = new LockHolder(db, transaction);
            try
            {
                await SalesCommandLock.AcquireCustomersAsync(
                    db, licenseId, customers, TimeSpan.FromSeconds(5), CancellationToken.None, mode);
                return holder;
            }
            catch
            {
                await holder.DisposeAsync();
                throw;
            }
        }

        public async Task CommitAsync()
        {
            await Db.SaveChangesAsync();
            await _transaction.CommitAsync();
            _finished = true;
        }

        /// <summary>Yazmadan bırakır: işlem geri alınır.</summary>
        public async Task ReleaseAsync()
        {
            if (_finished) return;
            _finished = true;
            await _transaction.RollbackAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await ReleaseAsync();
            await _transaction.DisposeAsync();
            await Db.DisposeAsync();
        }
    }
}
