using System.Net;
using System.Text.Json;
using AngleSharp;
using AngleSharp.Html.Dom;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixFormsSeed;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// T'nin yazımının anahtar kilidi (<see cref="SalesCommandLock.UsernameKeyResource"/>) gerçek SQL Server'da (spec 2026-12-22
/// §9 #7, §16-4, S4, S5 kural 7). Düzeltme ve takma adın Kaldır'ı kaynağı özel, form alınışı paylaşımlı kipte alır.
/// <list type="bullet">
///   <item>Herkese açık form sayfası kilidi süresinde alamazsa girdiyi koruyup iletiyle yeniden çizilir; hiçbir şey
///   yazılmaz (alınışın bağlamı da reddedilen gönderimi izlemez), kilit bırakılınca aynı gönderim kaydedilir.</item>
///   <item>Kaldır serileşir: kilit dolunca 409 <c>busy</c> ve yazım yok; eşzamanlı iki Kaldır tek denetim satırı yazar; form
///   alınışı ile Kaldır birbirini bekler, ikinci gelen birincinin commit'inden sonra okur.</item>
/// </list>
/// Rakip kilit testin kendi işleminde, üretimdeki yardımcıyla tutulur; rakip istek bir kaydın hemen önünde başlar
/// (<see cref="RaceSaveHook"/>) ve kilitte beklediği SQL Server'dan okunur (<see cref="AppLockWaiterProbe"/>; sabit süre yok).
/// Bekleyip başaran yarışlarda Kaldır'ın kilit bütçesi geniştir (<see cref="UsernameFixTestKit.WideLockTimeout"/>); zaman
/// aşımını sınayan test üretim bütçesinde kalır.
/// Form yolu ve Kaldır kapatma anahtarından bağımsızdır: anahtar kapalıdır. Testcontainers kullandığı için canlı yayın
/// sırasında ÇALIŞTIRILMAZ. Kimlikler, adlar ve metinler üretilir, telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixKeyLockRelationalTests : IAsyncLifetime
{
    private const string IntakeFirst = "alinis-once";
    private const string RemoveFirst = "kaldir-once";

    /// <summary>Form sayfasının iletisi: kayıt şu an alınamadı (bağlayıcı metin).</summary>
    private const string BusyMessage = "Kaydınız şu an alınamadı, birkaç saniye sonra tekrar gönderin.";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>Bekleme süresinin alt sınırında sunucu saatinin okuma payı.</summary>
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMilliseconds(100);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private HookedFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixKeyLockRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new HookedFactory(_cs);
        _factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("form yolu ve Kaldır kapatma anahtarından bağımsızdır; testler anahtar kapalıyken koşar");
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary><see cref="RelationalApiFactory"/>; yarış kancası (<see cref="RaceSaveHook"/>) yalnız kurulunca tetiklenir.
    /// Varsayılan olarak kilit bütçesi geniştir (<see cref="UsernameFixTestKit.WideLockConfig"/>): bekleyip başaran yarışlar
    /// yük altında yanlış nedenle <c>busy</c> almasın. Zaman aşımını sınayan test üretim bütçesiyle kendi fabrikasını kurar
    /// (<paramref name="wideLocks"/> false).</summary>
    private sealed class HookedFactory(string connectionString, bool wideLocks = true) : RelationalApiFactory(connectionString)
    {
        public RaceSaveHook Hook { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            wideLocks ? new Dictionary<string, string?>(WideLockConfig) : base.ExtraConfig;

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }

    // ── Form sayfası ──────────────────────────────────────────────────────────

    /// <summary>
    /// Aynı yazımda bir düzeltme sürüyor: test T'nin yazımının anahtar kilidini özel kipte, gönderimin bekleme sınırından
    /// (<see cref="SalesCommandLock.DefaultTimeout"/>) uzun tutar. Herkese açık form sayfası 500 vermez: 200 ile yeniden
    /// çizilir, gönder düğmesinin üstündeki satırda ileti durur, girilen veri (ad, kullanıcı adı, aydınlatma onayı) korunur.
    /// Hiçbir şey yazılmaz: gönderim de İYS onay olayı da. Kilit bırakılınca aynı gönderim kaydedilir (kontrol: İYS olayı da
    /// yazılır).
    /// </summary>
    [Fact]
    public async Task Anahtar_kilidi_dolunca_form_sayfasi_girdiyi_koruyup_iletiyle_doner_hicbir_sey_yazilmaz()
    {
        var kit = _kit;
        var slug = await IntakeConfigAsync(kit);
        var (handle, _) = NewSpellings();
        var national = TestPhone.NewNational();
        var fullName = $"ad {Guid.NewGuid():N}"[..15];
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
        });
        var fields = await FormFieldsAsync(client, slug, handle, national, fullName);

        HttpResponseMessage resp;
        await using (await LockHolder.KeyAsync(
                         _cs, kit.LicenseId, UsernameFixTestKit.Instagram, WpfCustomerProjection.IdentityKeyOf(handle),
                         SalesCommandLock.ExclusiveMode))
        {
            var post = client.PostAsync($"/r/{slug}?handler=Submit", new FormUrlEncodedContent(fields));
            (await WaitsOnLockAsync(post)).Should().BeTrue("alınış yazımın anahtar kilidinde bekler");
            resp = await post.WaitAsync(WaitLimit);
        }

        string raw;
        using (resp)
        {
            raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, "sayfa yeniden çizilir, 500 değil");
        }
        var page = await BrowsingContext.New(Configuration.Default).OpenAsync(r => r.Content(raw));
        page.GetElementById("formErr")!.TextContent.Trim().Should().Be(BusyMessage);
        ((IHtmlInputElement)page.GetElementById("Input_FullName")!).Value.Should().Be(fullName, "girdi korunur");
        ((IHtmlInputElement)page.GetElementById("Input_InstagramUsername")!).Value.Should().Be(handle);
        ((IHtmlInputElement)page.GetElementById("Input_KvkkAcknowledged")!).IsChecked.Should().BeTrue();
        (await SubmissionsAsync(kit)).Should().BeEmpty("gönderim yazılmaz");
        (await IysEventsAsync("+90" + national)).Should().BeFalse("İYS onay olayı da yazılmaz");

        using (var again = await client.PostAsync($"/r/{slug}?handler=Submit", new FormUrlEncodedContent(fields)))
            again.StatusCode.Should().Be(HttpStatusCode.Redirect, "kilit bırakılınca aynı gönderim kaydedilir");
        (await SubmissionsAsync(kit)).Should().ContainSingle().Which.InstagramUsername.Should().Be(handle);
        (await IysEventsAsync("+90" + national)).Should().BeTrue("kontrol: başarılı gönderim İYS olayını yazar");
    }

    /// <summary>
    /// Meşgul yolu istek kapsamındaki bağlamı temiz bırakır (bütün dal düzeltmesi W7H madde 67): alınış yazımın anahtar kilidini
    /// süresinde alamaz, işlemi geri alınır ve <see cref="SalesCommandRejection"/> çağırana çıkar. Bağlam reddedilen gönderimi
    /// ve İYS onayını izlemeye devam etseydi aynı istekte sonradan yapılan bir kayıt onları diske indirirdi. Servis form
    /// sayfasının çağırdığı gibi kendi kapsamında çağrılır (SMS onaylı, doğrulanmış hesaplı lisans: İYS olayı ve onay satırı da
    /// izleyiciye girer); retten sonra bağlamda eklenen, değişen ya da silinen varlık kalmaz ve aynı bağlamla yapılan kayıt
    /// hiçbir satır yazmaz.
    /// </summary>
    [Fact]
    public async Task Anahtar_kilidi_dolunca_alinisin_baglaminda_reddedilen_gonderim_kalmaz()
    {
        var kit = _kit;
        var slug = await IntakeConfigAsync(kit);
        var configId = await kit.Sales.ReadDbAsync(db => db.IntakeFormConfigs.AsNoTracking()
            .Where(c => c.Slug == slug).Select(c => c.Id).SingleAsync());
        var (handle, _) = NewSpellings();
        var phone = TestPhone.NewE164();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var intake = scope.ServiceProvider.GetRequiredService<IntakeFormService>();

        await using (await LockHolder.KeyAsync(
                         _cs, kit.LicenseId, UsernameFixTestKit.Instagram, WpfCustomerProjection.IdentityKeyOf(handle),
                         SalesCommandLock.ExclusiveMode))
        {
            var submit = () => intake.SaveSubmissionAsync(
                configId, youTubeUsername: null, instagramUsername: handle, facebookUsername: null, tikTokUsername: null,
                legacyUsername: handle, fullName: $"ad-{Guid.NewGuid():N}", address: $"adres-{Guid.NewGuid():N}",
                phone: phone, email: $"e{Guid.NewGuid():N}@example.com", tckn: null, whatsAppConsent: false,
                smsConsent: true, ipAddress: null, userAgent: null);
            await submit.Should().ThrowAsync<SalesCommandRejection>("alınış yazımın anahtar kilidini süresinde alamadı");
        }

        db.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(e => e.Metadata.ClrType.Name)
            .Should().BeEmpty("işlem geri alındı: bağlam reddedilen gönderimi ve İYS onayını izlemez");
        (await db.SaveChangesAsync()).Should().Be(0, "aynı bağlamla yapılan kayıt hiçbir satır yazmaz");
        (await SubmissionsAsync(kit)).Should().BeEmpty("gönderim yazılmaz");
        (await IysEventsAsync(phone)).Should().BeFalse("İYS onay olayı da yazılmaz");
    }

    // ── Kaldır ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Kaldır yazımın anahtar kilidini özel kipte alır (spec §16-4'e ek, bağlayıcı karar): sürmekte olan bir form alınışı
    /// kaynağı paylaşımlı tutarken Kaldır bekler, bekleme sınırı dolunca 409 <c>busy</c> alır (<c>no-store</c>) ve hiçbir
    /// şey yazmaz. Kilit bırakılınca aynı istek 204 alır: yeniden denemek güvenlidir. Bütçe üretimdekidir (bu test kendi
    /// fabrikasını kurar) ve SQL Server'ın saatiyle ölçülür: bekleme bütçeyi doldurdu, bekleyen görüldükten sonra yanıt
    /// gönderimin 5 sn'lik varsayılanından önce geldi.
    /// </summary>
    [Fact]
    public async Task Kaldir_anahtar_kilidi_dolunca_409_busy_hicbir_sey_yazilmaz()
    {
        await using var factory = new HookedFactory(_cs, wideLocks: false);
        var kit = await CreateAsync(factory);
        using var client = kit.Sales.Client;
        var pair = await FixedAsync(kit, NewPhone());
        var path = AliasPath(pair.Real.Id, pair.Alias.Id);

        HttpResponseMessage resp;
        DateTime start, seen, end;
        await using (await LockHolder.KeyAsync(
                         _cs, kit.LicenseId, pair.Alias.Platform, pair.Alias.IdentityKey, SalesCommandLock.SharedMode))
        {
            start = await SqlServerClock.NowAsync(_cs);
            var delete = client.DeleteAsync(path);
            (await WaitsOnLockAsync(delete)).Should().BeTrue("Kaldır yazımın anahtar kilidinde bekler");
            seen = await SqlServerClock.NowAsync(_cs);
            resp = await delete.WaitAsync(WaitLimit);
            end = await SqlServerClock.NowAsync(_cs);
        }

        (end - start).Should().BeGreaterThanOrEqualTo(UsernameFixService.CustomerLockTimeout - ClockSlack,
            "Kaldır üretim bütçesi dolana dek bekledi (sunucunun saatiyle)");
        (end - seen).Should().BeLessThan(SalesCommandLock.DefaultTimeout - TimeSpan.FromMilliseconds(500),
            "bütçe kısadır, gönderimin 5 sn'si değil");
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
            Parse(raw).GetProperty("title").GetString().Should().Be(UsernameFixReasons.Busy);
            (resp.Headers.CacheControl?.NoStore ?? false).Should().BeTrue("409 de saklanmaz");
        }
        (await AliasRowAsync(kit, pair.Alias.Id)).RemovedAt.Should().BeNull("busy hiçbir şey yazmaz");
        (await RemovalAuditsAsync(kit)).Should().BeEmpty();

        using (var again = await kit.Sales.Client.DeleteAsync(path))
            again.StatusCode.Should().Be(HttpStatusCode.NoContent, await again.Content.ReadAsStringAsync());
        (await AliasRowAsync(kit, pair.Alias.Id)).RemovedAt.Should().NotBeNull("yeniden denemek güvenlidir");
    }

    /// <summary>
    /// Neredeyse aynı anda iki Kaldır (iki sekme ya da iki eleman): kanca birincinin kaydının hemen önünde ikinciyi başlatır.
    /// İkinci, birincinin özel anahtar kilidinde bekler; birincinin commit'inden sonra takma adı kilit altında taze okur,
    /// kaldırılmış bulur ve yine 204 alır. Tek denetim satırı yazılır, kaldırma anı ezilmez.
    /// </summary>
    [Fact]
    public async Task Es_zamanli_iki_Kaldir_tek_denetim_satiri_yazar()
    {
        var kit = _kit;
        var pair = await FixedAsync(kit, NewPhone());
        Task<HttpResponseMessage>? second = null;
        var waited = false;
        DateTimeOffset? firstRemovedAt = null;
        OnSave(saving => Removes(saving, pair.Alias.Id), async saving =>
        {
            firstRemovedAt = saving.ChangeTracker.Entries<CustomerUsernameAlias>()
                .Single(e => e.Entity.Id == pair.Alias.Id).Entity.RemovedAt;
            second = Task.Run(() => kit.Sales.Client.DeleteAsync(AliasPath(pair.Wrong.Id, pair.Alias.Id)));
            waited = await WaitsOnLockAsync(second);
        });

        using (var first = await kit.Sales.Client.DeleteAsync(AliasPath(pair.Real.Id, pair.Alias.Id)))
            first.StatusCode.Should().Be(HttpStatusCode.NoContent, await first.Content.ReadAsStringAsync());
        second.Should().NotBeNull("kanca ikinci Kaldır'ı birincinin kaydından önce gönderdi");
        using (var resp = await second!.WaitAsync(WaitLimit))
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, "zaten kaldırılmış: yine 204");

        waited.Should().BeTrue("ikinci Kaldır birincinin anahtar kilidinde bekledi");
        (await RemovalAuditsAsync(kit)).Should().ContainSingle("ikinci Kaldır kilit altında taze okur, denetim yazmaz");
        (await AliasRowAsync(kit, pair.Alias.Id)).RemovedAt.Should().Be(firstRemovedAt, "ikinci Kaldır anı ezmez");
    }

    /// <summary>
    /// Form alınışı Kaldır'la yarışır (spec §9 #7: Kaldır'dan sonra alınan gönderim ne listeye eklenir ne işaret alır). İkisi
    /// yazımın anahtar kilidinde sıralanır, ikinci gelen birincinin commit'inden sonra okur. Gönderimin telefonu R'ninkidir.
    /// <list type="bullet">
    ///   <item><b>Alınış önce</b>: alınış takma adı etkin okudu ve gönderimi listeye eklemek üzere; Kaldır gelir, kilitte bekler
    ///   ve alınışın commit'inden sonra kaldırır. Gönderim listededir: Kaldır'dan önce alınmıştır.</item>
    ///   <item><b>Kaldır önce</b>: Kaldır takma adı kaldırmak üzere; form gelir, kilitte bekler ve Kaldır'ın commit'inden sonra
    ///   takma adı kaldırılmış görür. Gönderim listeye girmez, takma ad işaret almaz.</item>
    /// </list>
    /// Kilit olmasaydı Kaldır, takma adı okumuş bir alınışın commit'inden önce commit edebilir; o gönderim Kaldır'dan sonra
    /// alındığı hâlde listeye girerdi.
    /// </summary>
    [Theory]
    [InlineData(IntakeFirst)]
    [InlineData(RemoveFirst)]
    public async Task Form_alinisi_ve_Kaldir_ayni_anahtarda_siralanir(string order)
    {
        var kit = _kit;
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        await kit.FormAsync(null, f => f.InstagramUsername = $"ornek_{Guid.NewGuid():N}"); // formun ayarı önceden açılır
        var path = AliasPath(pair.Real.Id, pair.Alias.Id);
        var waited = false;
        IntakeFormSubmission submission;

        if (order == IntakeFirst)
        {
            Task<HttpResponseMessage>? remove = null;
            OnSave(AddsSubmission, async _ =>
            {
                remove = Task.Run(() => kit.Sales.Client.DeleteAsync(path));
                waited = await WaitsOnLockAsync(remove);
            });
            submission = await SubmitAsync(_factory, kit, realPhone, instagram: pair.Wrong.Username);
            remove.Should().NotBeNull("kanca Kaldır'ı alınışın kaydından önce gönderdi");
            using var resp = await remove!.WaitAsync(WaitLimit);
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
        }
        else
        {
            Task<IntakeFormSubmission>? intake = null;
            OnSave(saving => Removes(saving, pair.Alias.Id), async _ =>
            {
                intake = Task.Run(() => SubmitAsync(_factory, kit, realPhone, instagram: pair.Wrong.Username));
                waited = await WaitsOnLockAsync(intake);
            });
            using (var resp = await kit.Sales.Client.DeleteAsync(path))
                resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
            intake.Should().NotBeNull("kanca formu Kaldır'ın kaydından önce gönderdi");
            submission = await intake!.WaitAsync(WaitLimit);
        }

        waited.Should().BeTrue("ikinci gelen yazımın anahtar kilidinde bekledi");
        var alias = await AliasRowAsync(kit, pair.Alias.Id);
        alias.RemovedAt.Should().NotBeNull();
        var listed = await ListedAsync(kit, pair.RecordId);
        if (order == IntakeFirst)
        {
            listed.Should().Contain(submission.Id, "Kaldır'dan önce alınan, R'nin telefonlu form listeye girer");
        }
        else
        {
            listed.Should().NotContain(submission.Id, "Kaldır'dan sonra alınan form listeye girmez");
            (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(NoMark, "işaret de almaz");
        }
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Kaldır'ın yolu: kartın hesabı ("N" hex) ve takma adın Id'si.</summary>
    private static string AliasPath(Guid customerId, Guid aliasId) =>
        $"/api/panel/customers/{customerId:N}/username-aliases/{aliasId}";

    /// <summary>Kaydedilmekte olan bağlam bu takma adı kaldırıyor mu (Kaldır'ın denetim satırıyla birlikte kaydı).</summary>
    private static bool Removes(DbContext saving, Guid aliasId) =>
        saving.ChangeTracker.Entries<CustomerUsernameAlias>()
            .Any(e => e.State == EntityState.Modified && e.Entity.Id == aliasId && e.Entity.RemovedAt != null);

    /// <summary>Kaydedilmekte olan bağlam bir form gönderimi ekliyor mu (alınışın kaydı).</summary>
    private static bool AddsSubmission(DbContext saving) =>
        saving.ChangeTracker.Entries<IntakeFormSubmission>().Any(e => e.State == EntityState.Added);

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

    /// <summary>Kiracının Kaldır denetim satırları (<c>customer.username-alias-removed</c>).</summary>
    private static Task<List<AuditLogEntry>> RemovalAuditsAsync(UsernameFixTestKit kit) =>
        kit.Sales.ReadDbAsync(db => db.AuditLogs.AsNoTracking()
            .Where(a => a.AdminId == kit.TenantId && a.EventType == AuditEvents.CustomerUsernameAliasRemoved)
            .ToListAsync());

    /// <summary>
    /// Kiracının form ayarı ve lisansının doğrulanmış SMS hesabı (SMS onay kutusu yalnız doğrulanmış kurulumda çizilir ve
    /// onay İYS olayı yazar); ayarın adresi. Kimlikler ve kodlar üretilir.
    /// </summary>
    private static async Task<string> IntakeConfigAsync(UsernameFixTestKit kit)
    {
        var now = DateTimeOffset.UtcNow;
        var slug = $"k-{Guid.NewGuid():N}"[..12];
        await kit.Sales.WithDbAsync(db =>
        {
            db.IntakeFormConfigs.Add(new IntakeFormConfig
            {
                Id = Guid.NewGuid(), CustomerId = kit.TenantId, Slug = slug, WhatsAppPhone = TestPhone.NewE164(),
                IsActive = true, CreatedAt = now, UpdatedAt = now,
            });
            db.NetgsmAccounts.Add(new NetgsmAccount
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId,
                UserCode = Random.Shared.NextInt64(8_500_000_000, 8_599_999_999).ToString(),
                PasswordProtected = $"pw-{Guid.NewGuid():N}", Header = "ORDERDECK",
                BrandCode = Random.Shared.Next(100_000, 999_999).ToString(), Status = NetgsmAccountStatus.Verified,
                CreatedAt = now, UpdatedAt = now,
            });
            return Task.CompletedTask;
        });
        return slug;
    }

    /// <summary>
    /// Formu açar (sahtecilik jetonu ve aydınlatma metninin sürümü sayfadan) ve geçerli bir gönderimin alanlarını kurar:
    /// Instagram kullanıcı adı, ad, telefon (ulusal biçim), SMS ve aydınlatma onayı; adres ve e-posta üretilir.
    /// </summary>
    private static async Task<Dictionary<string, string>> FormFieldsAsync(
        HttpClient client, string slug, string instagram, string national, string fullName)
    {
        using var form = await client.GetAsync($"/r/{slug}");
        var html = await form.Content.ReadAsStringAsync();
        form.StatusCode.Should().Be(HttpStatusCode.OK, "form açılır");
        var kvkk = System.Text.RegularExpressions.Regex.Match(html, "name=\"Input.KvkkTextVersion\" value=\"([^\"]*)\"");
        kvkk.Success.Should().BeTrue("sayfa aydınlatma metninin sürümünü basar");
        return new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AdminLoginHelper.ExtractAntiForgeryToken(html),
            ["Slug"] = slug,
            ["Input.KvkkAcknowledged"] = "true",
            ["Input.KvkkTextVersion"] = kvkk.Groups[1].Value,
            ["Input.InstagramUsername"] = instagram,
            ["Input.FullName"] = fullName,
            ["Input.Email"] = $"m-{Guid.NewGuid():N}@example.com",
            ["Input.Address"] = $"adres {Guid.NewGuid():N}",
            ["Input.City"] = "İstanbul",
            ["Input.District"] = "Kadıköy",
            ["Input.Phone"] = national,
            ["Input.SmsConsent"] = "true",
        };
    }

    /// <summary>Kiracının kaydedilmiş form gönderimleri.</summary>
    private static Task<List<IntakeFormSubmission>> SubmissionsAsync(UsernameFixTestKit kit) =>
        kit.Sales.ReadDbAsync(db => db.IntakeFormSubmissions.AsNoTracking()
            .Where(s => s.Config.CustomerId == kit.TenantId)
            .ToListAsync());

    /// <summary>Numaraya yazılmış bir İYS onay olayı var mı.</summary>
    private Task<bool> IysEventsAsync(string phone) =>
        _kit.Sales.ReadDbAsync(db => db.IysConsentEvents.AsNoTracking().AnyAsync(e => e.Recipient == phone));

    private static JsonElement Parse(string raw) => JsonSerializer.Deserialize<JsonElement>(raw, Web);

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
    /// Testin kendi işleminde tuttuğu yazımın anahtar kilidi (sürmekte olan bir düzeltme ya da form alınışı gibi), üretimdeki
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

        public static async Task<LockHolder> KeyAsync(
            string connectionString, Guid licenseId, string platform, string identityKey, string mode)
        {
            var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);
            var holder = new LockHolder(db, await db.Database.BeginTransactionAsync());
            try
            {
                await SalesCommandLock.AcquireAsync(db, SalesCommandLock.UsernameKeyResource(licenseId, platform, identityKey),
                    SalesCommandLock.DefaultTimeout, CancellationToken.None, mode);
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
