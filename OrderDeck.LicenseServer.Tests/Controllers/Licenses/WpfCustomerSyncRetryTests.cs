using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Sync ucu eşzamanlılık çakışmasında partiyi 409'la reddetmez, BİR KEZ taze
/// okumayla baştan uygular (A5 — A4 kalite incelemesi: çakışmanın tipik
/// kaynağı birleştiricinin dokunduğu bir sipariş satırı). IBAN tekiline
/// çarpan kayıt da öyle (banka havalesi S3b planı Karar 21, tasarım §9):
/// yeni kopya yolunda (yapay yetim bağla) sınanır; S4 planı Karar 9'dan beri
/// devralma geçici satırın bağını taşımaz, orada çarpmadığı ayrıca sınanır.
/// Kanıt kaybı olan partinin işlemi ve kayıttan sonraki küme UPDATE'i
/// (S3b planı Karar 22), güncelleyen partinin müşteri kilidi işlemi (yazım
/// düzeltmesi spec 2026-12-22 §10) ve yalnız ekleyen partinin bugünkü yolu da
/// burada.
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
    private readonly SyncProbe _probe = new();
    private readonly ReferencePhaseProjectionWrite _referenceWrite = new();
    private string _cs = null!;
    private RetryRelationalFactory _factory = null!;

    public WpfCustomerSyncRetryTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        var cs = await _sql.CreateDatabaseAsync();
        _cs = cs;
        _rival.ConnectionString = cs;
        _ibanRival.ConnectionString = cs;
        _factory = new RetryRelationalFactory(cs, _rival, _ibanRival, _probe, _referenceWrite);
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
    /// Karar 21 (tasarım §9), yeni kopya yolu: bilinmeyen Id (X) var olan asıl kaydın (C) anahtarıyla gelir, X kopya olarak
    /// kaydedilir ve birleştirici X'in IBAN bağını C'ye taşır. Senkron okuduktan SONRA, kaydetmeden ÖNCE başka bir yazım C'ye
    /// aynı özetli bağ öğretir: ilk kayıt geniş IBAN tekiline (<see cref="CustomerIbanIndex"/>) 2601'le çarpar, işlem geri
    /// alınır. Parti taze okumayla bir kez daha uygulanır; birleştirici bu kez ikizi görür ve tek bağa indirir (eski bağ kalır,
    /// CustomerIdentityMerger.PreferBond). Yakalanmasa 500 dönerdi, istemci aynı partiyi sonsuza dek yeniden gönderirdi.
    /// Yapay: projeksiyonu olmayan X'e yazılmış bağ (yetim) tohumda kurulur, bugünkü akışlarda yeni Id'nin bağı olmaz ve bu
    /// hataya yalnız birleştirme işi çarpar; senkron için savunmadır. Devralma yolu S4 planı Karar 9'dan beri geçici satırın
    /// bağını taşımaz (aşağıdaki test).
    /// </summary>
    [Fact]
    public async Task Iban_tekiline_eszamanli_ogretilen_cift_yeniden_denemede_tekillesir_200()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedLicenseAsync(customerId);
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var username = $"u-{Guid.NewGuid():N}";
        var c = Guid.NewGuid();
        var x = Guid.NewGuid();
        var bondId = Guid.NewGuid();
        var learnedAt = DateTimeOffset.UtcNow.AddDays(-10);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            // Yayıncının (geçici olmayan) asıl kaydı ve projeksiyonu olmayan X'e yazılmış eski bağ (yapay yetim bağ).
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = c, LicenseId = licenseId, Platform = "tiktok", Username = username, UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = bondId, LicenseId = licenseId, WpfCustomerId = x, IbanHash = hash, IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = learnedAt, LastConfirmedAt = learnedAt,
            });
            await db.SaveChangesAsync();
        }
        _ibanRival.Arm(licenseId, c, hash);

        // Harf farkı bilerek: kopya kimlik anahtarıyla eşleşir (IdentityKeyOf küçük harfe indirir).
        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { Item(x, username.ToUpperInvariant()) } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        _ibanRival.Fired.Should().BeTrue("rakip yazım gerçekten araya girdi");
        _ibanRival.Violations.Should().Be(1, "ilk kayıt IBAN tekiline çarptı, yeniden deneme indi");
        (await resp.Content.ReadFromJsonAsync<SyncBody>())!.Redirects.Should().ContainSingle()
            .Which.Should().Be(new RedirectBody(x, c), "X, C'nin kopyası");

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var bond = (await vdb.CustomerIbanMemories.AsNoTracking()
                .Where(m => m.LicenseId == licenseId && m.IbanHash == hash).ToListAsync())
            .Should().ContainSingle("yeniden deneme ikizi tekilleştirdi").Subject;
        bond.WpfCustomerId.Should().Be(c);
        bond.Id.Should().Be(bondId, "eski bağ kalır: Id'si ve öğreten havalesi değişmez");
    }

    /// <summary>
    /// Banka havalesi S4 planı Karar 9'un kanıtı (S3b Karar 21'in devralma kolunu kapatır): devralmada geçici satırın (S) IBAN
    /// bağı yayıncının yeni satırına (W) artık taşınmaz, S'de kalır. Kesmeci W'ye bağ taşıyan bir kayıtta W'ye aynı özetli bağ
    /// yazardı (S3b'nin 2601 senaryosu): hiç tetiklenmez, kayıt IBAN tekiline çarpmaz. Senkronun IBAN tekili yeniden denemesi
    /// savunma olarak kalır (yeni kopya yolunda yapay yetim bağla yukarıda; InMemory'de yapay çarpmayla:
    /// LicensesWpfCustomersSyncControllerTests).
    /// </summary>
    [Fact]
    public async Task Devralmada_gecici_satirin_bagi_tasinmaz_IBAN_tekiline_carpmaz_200()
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
        _ibanRival.Fired.Should().BeFalse("hiçbir kayıt W'ye bağ taşımadı");
        _ibanRival.Violations.Should().Be(0);
        (await resp.Content.ReadFromJsonAsync<SyncBody>())!.Redirects.Should().BeEmpty("devralmada W asıl kayıt");

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var bond = (await vdb.CustomerIbanMemories.AsNoTracking()
                .Where(m => m.LicenseId == licenseId && m.IbanHash == hash).ToListAsync())
            .Should().ContainSingle().Subject;
        bond.WpfCustomerId.Should().Be(provisionalId, "kanıtsız kişinin havalesinden öğrenilmiş bağ geçici satırda kalır");
        bond.Id.Should().Be(bondId);
        (await vdb.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == provisionalId))
            .MergedIntoId.Should().Be(w, "geçici satır yayıncının satırına devredildi");
    }

    // ── S3b Görev 16 (banka havalesi S3b planı Karar 22; S3a planı Karar 13-i): kanıt kaybı yalnız dekontu ve kayıt anında
    //    boşaltır. Kesme olan partide işlem kaydı, kayıttan sonraki küme UPDATE'ini (CustomerIdentityMerger.ClearUnboundPaymentsAsync)
    //    ve commit'i kapsar. Kesme olmayan parti kesme için işlem açmaz; var olan asıl kaydı güncelliyorsa müşteri kilidi için
    //    tek işlem açar (yazım düzeltmesi spec 2026-12-22 §10), yalnız ekliyorsa bugünkü gibidir (canlı yüzey). Yarış:
    //    PaymentSubmitConcurrencyTests; müşteri kilidi: CustomerSyncLockRelationalTests.

    /// <summary>Kanıt kaybı olmayan ama var olan asıl kaydı güncelleyen parti (yazım düzeltmesi spec 2026-12-22 §10, plan Görev 5;
    /// S3b Görev 16'nın "işlem açmaz" sözleşmesinin yerine): güncellenen satırın müşteri kilidi için TEK işlem açılır, kayıt onun
    /// içindedir ve commit edilir. Kesme olmadığı için küme UPDATE'i koşmaz, Payments'a hiç sorgu gitmez. Geçici satıra kendi
    /// Id'siyle, shopper'ın telefonuyla yazım: bağlantı yeniden kanıt ister ve verir (okunur, kesilmez).</summary>
    [Fact]
    public async Task Kesmesiz_guncelleyen_parti_tek_islem_acar_Payments_e_dokunmaz()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedLicenseAsync(customerId);
        var s = await SeedProvisionalAsync(licenseId);
        var receipt = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, PaymentSource.Receipt);

        _probe.Reset();
        var resp = await client.PostAsJsonAsync(Url(licenseId),
            new { customers = new[] { PhoneWrite(s.ProjectionId, s.Username, s.ShopperPhone) } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var events = _probe.Events.ToList();
        var trace = string.Join("\n---\n", events);
        events.Should().Contain(e => e.Contains("FROM [ShopperBroadcasterLinks]"), "bağlantı yeniden kanıt istedi");
        events.Count(e => e == SyncProbe.Started).Should().Be(1, "güncelleyen parti müşteri kilidi için tek işlem açar:\n" + trace);
        events.Count(e => e == SyncProbe.Committed).Should().Be(1, trace);
        var save = events.FindIndex(e => e.Contains("UPDATE [WpfCustomerProjections]"));
        save.Should().BeGreaterThan(events.IndexOf(SyncProbe.Started), "parti işlemin içinde kaydedildi:\n" + trace);
        save.Should().BeLessThan(events.IndexOf(SyncProbe.Committed), trace);
        events.Should().NotContain(e => e.Contains("[Payments]"), "kesme yok: dekont okuması ve küme UPDATE'i yok");
        (await LinkTargetAsync(s.LinkId)).Should().Be(s.ProjectionId, "bağlantı kanıtı verdi");
        (await PaymentAsync(receipt)).WpfCustomerId.Should().Be(s.ProjectionId);
    }

    /// <summary>Yalnız yeni müşteri ekleyen parti (yazım düzeltmesi spec 2026-12-22 §10, plan Görev 5) bugünkü gibidir: güncellenen
    /// asıl kayıt yok, müşteri kilidi ve işlem yok. Kayıt tek deyimdir (satırın INSERT'ü): EF kendi işlemini de açmaz.</summary>
    [Fact]
    public async Task Yalniz_ekleyen_parti_islem_acmaz()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedLicenseAsync(customerId);

        _probe.Reset();
        var resp = await client.PostAsJsonAsync(Url(licenseId),
            new { customers = new[] { Item(Guid.NewGuid(), $"u-{Guid.NewGuid():N}") } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var events = _probe.Events;
        events.Should().Contain(e => e.Contains("INSERT INTO [WpfCustomerProjections]"), "parti kaydedildi");
        events.Should().NotContain(e => e.Contains("UPDATE [WpfCustomerProjections]"), "güncellenen asıl kayıt yok");
        events.Should().NotContain(SyncProbe.Started, "yalnız ekleyen parti kilit almaz: işlem açılmaz");
    }

    /// <summary>Plan dışı (S3b Görev 16, kontrolcü notu) ve Karar 22'nin küme UPDATE'i gerçek SQL Server'da. Kesme olan partide tek
    /// işlem kaydı, küme UPDATE'ini ve commit'i kapsar: UPDATE bağlantının kaydından sonra, commit'ten önce koşar; koşulu yalnız
    /// Payments'tadır, Source'u EF metne çevirir. Geçici satıra kendi Id'siyle başka telefonla yazımda birleştirici yoktur: banka
    /// satırı kesilen bağın müşterisinde (S) durur; izlenen boşaltma da küme UPDATE'i de yalnız dekontu boşaltır, banka satırının
    /// müşterisi kalır. UpdatedAt (payments/since imleci) ve Status değişmez.</summary>
    [Fact]
    public async Task Kesmeli_parti_kaydi_ve_kume_UPDATEini_tek_islemde_kosar_banka_satiri_kalir()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedLicenseAsync(customerId);
        var s = await SeedProvisionalAsync(licenseId);
        var receipt = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, PaymentSource.Receipt);
        var bank = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, PaymentSource.Bank);
        var before = await PaymentAsync(receipt);

        _probe.Reset();
        var resp = await client.PostAsJsonAsync(Url(licenseId),
            new { customers = new[] { PhoneWrite(s.ProjectionId, s.Username, TestPhone.NewE164()) } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await LinkTargetAsync(s.LinkId)).Should().BeNull("bağlantı yeni telefonu kanıtlamıyor");
        var cut = await PaymentAsync(receipt);
        cut.WpfCustomerId.Should().BeNull("dekontun müşterisi kanıtı düşen bağdan geldi");
        (cut.Status, cut.UpdatedAt).Should().Be((before.Status, before.UpdatedAt), "Status jetondur, UpdatedAt imleçtir");
        var kept = await PaymentAsync(bank);
        kept.WpfCustomerId.Should().Be(s.ProjectionId,
            "banka satırının müşterisi insan kararınındır: izlenen boşaltma da küme UPDATE'i de ona dokunmaz");
        kept.Status.Should().Be(PaymentStatus.Approved);

        var events = _probe.Events.ToList();
        var trace = string.Join("\n---\n", events);
        events.Count(e => e == SyncProbe.Started).Should().Be(1, trace);
        events.Count(e => e == SyncProbe.Committed).Should().Be(1, trace);
        var start = events.IndexOf(SyncProbe.Started);
        var save = events.FindIndex(e => e.Contains("UPDATE [ShopperBroadcasterLinks]"));
        var clear = events.FindIndex(SyncProbe.IsUnboundClear);
        var commit = events.IndexOf(SyncProbe.Committed);
        (start < save && save < clear && clear < commit).Should().BeTrue(
            "işlem kaydı, kayıttan sonraki küme UPDATE'ini ve commit'i kapsar:\n" + trace);
        events[clear].Should().Contain("N'Receipt'", "koşul yalnız Payments'ta, Source metin olarak");
        events[clear].Should().NotContain("JOIN", "bağlantı tablosuna birleşim yok");
    }

    /// <summary>Plan dışı (S3b Görev 16, kontrolcü notu). Kesme olan partinin kaydı jetonda çakışırsa (eşzamanlı orders/sync)
    /// denemenin işlemi geri alınır (await using), izleyici temizlenir; yeniden deneme taze okumayla YENİ işlem açar ve küme
    /// UPDATE'ini yalnız kendi kesmeleriyle, bir kez koşar. Devralma: geçici satırın siparişi, dekontu ve bağlantısı yayıncının
    /// satırına (W) taşınır, bağlantı W'nin telefonunu kanıtlayamaz.</summary>
    [Fact]
    public async Task Kesmeli_parti_cakisirsa_yeniden_deneme_yeni_islemde_kume_UPDATEini_bir_kez_kosar()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedLicenseAsync(customerId);
        var s = await SeedProvisionalAsync(licenseId);
        var receipt = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, PaymentSource.Receipt);
        var orderId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(new Order
            {
                Id = orderId, LicenseId = licenseId, CustomerId = s.ProjectionId.ToString("N"), Platform = "tiktok",
                Username = s.Username, MessageText = "A1", Price = 10m, AddedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var w = Guid.NewGuid();
        _rival.Arm(orderId, rivalPrice: 25m);

        _probe.Reset();
        var resp = await client.PostAsJsonAsync(Url(licenseId),
            new { customers = new[] { PhoneWrite(w, s.Username, TestPhone.NewE164()) } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        _rival.Fired.Should().BeTrue("rakip yazım gerçekten araya girdi");
        _rival.SavesWithMovedOrder.Should().Be(2, "ilk kayıt çakıştı, yeniden deneme indi");
        var events = _probe.Events.ToList();
        var trace = string.Join("\n---\n", events);
        events.Count(e => e == SyncProbe.Started).Should().Be(2, "her deneme kendi işlemini açar:\n" + trace);
        events.Count(e => e == SyncProbe.Committed).Should().Be(1, "yalnız yeniden deneme commit eder:\n" + trace);
        events.Count(SyncProbe.IsUnboundClear).Should().Be(1, "küme UPDATE'i yalnız inen denemede koşar:\n" + trace);
        events.FindIndex(SyncProbe.IsUnboundClear).Should().BeGreaterThan(events.LastIndexOf(SyncProbe.Started),
            "yeniden denemenin işleminde:\n" + trace);

        (await LinkTargetAsync(s.LinkId)).Should().BeNull();
        (await PaymentAsync(receipt)).WpfCustomerId.Should().BeNull("yeniden deneme kesmeyi taze okumayla uyguladı");
        using var verify = _factory.Services.CreateScope();
        var order = await verify.ServiceProvider.GetRequiredService<LicenseDbContext>().Orders.AsNoTracking()
            .SingleAsync(o => o.Id == orderId);
        (order.CustomerId, order.Price).Should().Be((w.ToString("N"), 25m), "taşıma taze satıra uygulandı");
    }

    // ── Kilitsiz yolun dayanağı ve takma ad okumasının bekçisi (yazım düzeltmesi spec 2026-12-22 §9 #2, §10) ─────────────

    /// <summary>
    /// Kilitsiz yol yalnız "referans evresi projeksiyona yazmaz" kuralına dayanır; kural koda bağlıdır. Bugün o evre (taşıma,
    /// yeniden kanıt) projeksiyon satırına dokunmaz; kanca, ona eklenecek bir yazımın yerine, referans evresinin her sipariş
    /// okumasında izlenen asıl kaydın (A) adını değiştirir. Parti yalnız yeni bir kopya (B → A) ekler: projeksiyon evresinden
    /// sonra güncellenen asıl kayıt yoktur. Küme referans evresinden sonra yeniden hesaplanır, A'yı bulur ve parti kilitsiz
    /// kaydedilmez: kilitli yola geçer, A'nın müşteri kilidinde bekler (test onu özel tutar), kilit bırakılınca taze okumayla
    /// bütünüyle yeniden uygulanır ve yazım kilit altında iner.
    /// </summary>
    [Fact]
    public async Task Referans_evresinde_degisen_asil_kayit_kilitsiz_yazilmaz()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedLicenseAsync(customerId);
        var a = Guid.NewGuid();
        (await client.PostAsJsonAsync(Url(licenseId), new { customers = new[] { Item(a, "mehmet") } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var b = Guid.NewGuid();
        var marker = $"ad-{Guid.NewGuid():N}";
        _referenceWrite.Arm(a, marker);

        Task<HttpResponseMessage> push;
        bool waited;
        int writesBeforeLock;
        await using (var holder = new LicenseDbContext(
                         new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_cs).Options))
        {
            await using var held = await holder.Database.BeginTransactionAsync();
            await SalesCommandLock.AcquireCustomersAsync(
                holder, licenseId, [a], TimeSpan.FromSeconds(5), CancellationToken.None, SalesCommandLock.ExclusiveMode);
            push = Task.Run(() => client.PostAsJsonAsync(Url(licenseId), new { customers = new[] { Item(b, "Mehmet") } }));
            waited = await WaitsOnLockAsync(push);
            // Sayaç bekleme görüldüğü an örneklenir: kilit bırakılmadan önceki yazımlar yalnız kilitsiz referans evresinindir.
            writesBeforeLock = _referenceWrite.Writes;
            await held.RollbackAsync();
        }
        var resp = await push.WaitAsync(TimeSpan.FromSeconds(30));
        _referenceWrite.Disarm();

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        waited.Should().BeTrue("referans evresinde değişen asıl kayıt kümeye girer: parti A'nın müşteri kilidini bekler");
        writesBeforeLock.Should().BeGreaterThanOrEqualTo(1, "kilitsiz referans evresinin yazımı partiyi kilide gönderdi");
        _referenceWrite.Writes.Should().BeGreaterThan(writesBeforeLock, "kilit altındaki taze geçiş yeniden uyguladı");
        (await resp.Content.ReadFromJsonAsync<SyncBody>())!.Redirects.Should().ContainSingle()
            .Which.Should().Be(new RedirectBody(b, a));
        using var verify = _factory.Services.CreateScope();
        var row = await verify.ServiceProvider.GetRequiredService<LicenseDbContext>().WpfCustomerProjections.AsNoTracking()
            .SingleAsync(p => p.Id == a);
        row.FullName.Should().Be(marker, "yazım kilit alındıktan sonra, taze okumayla indi");
    }

    /// <summary>
    /// Geriye dönük bağ eşleştirmesinin takma ad yedeği (§9 #2): eşleşmeyen bekleyen bağ varken takma ad okumasından
    /// (<c>OfTargetsAsync</c>: partinin aday asıl kayıtları kadar parametre, en çok ~1000) önce lisansta etkin takma ad var mı diye
    /// tek parametreli EXISTS sorulur. Takma adsız lisansta okuma koşmaz; etkin takma ad varken koşar (karşılaştırma kolu: aranan
    /// sorgu metni gerçekten o okumadır, iddia boşuna geçmez).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Takma_adsiz_lisansta_bekleyen_bag_icin_takma_ad_hedefleri_okunmaz(bool withAlias)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedLicenseAsync(customerId);
        await SeedPendingLinkAsync(licenseId, $"u-{Guid.NewGuid():N}");
        if (withAlias) await SeedAliasAsync(licenseId, customerId);

        _probe.Reset();
        var resp = await client.PostAsJsonAsync(Url(licenseId),
            new { customers = new[] { Item(Guid.NewGuid(), $"u-{Guid.NewGuid():N}") } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await resp.Content.ReadFromJsonAsync<SyncBody>())!.RetroactiveMatches.Should().Be(0);
        _probe.Events.Count(IsAliasTargetsRead).Should().Be(withAlias ? 1 : 0,
            withAlias ? "etkin takma ad var: hedefleri okunur" : "lisansta etkin takma ad yok: hedef okuması koşmaz");
    }

    /// <summary><c>UsernameAliasReader.OfTargetsAsync</c>'in sorgusu: takma ad tablosu projeksiyonla birleşir (EXISTS bekçisi
    /// ve <c>FindActiveAsync</c> birleşmez).</summary>
    private static bool IsAliasTargetsRead(string commandText) =>
        commandText.Contains("FROM [CustomerUsernameAliases]", StringComparison.Ordinal)
        && commandText.Contains("JOIN [WpfCustomerProjections]", StringComparison.Ordinal);

    /// <summary>İtişin bir uygulama kilidinde beklediğini SQL Server'dan okur; itiş beklemeden biterse hemen false.</summary>
    private async Task<bool> WaitsOnLockAsync(Task push)
    {
        using var stop = new CancellationTokenSource();
        var probe = AppLockWaiterProbe.WaitForWaiterAsync(_cs, TimeSpan.FromSeconds(30), stop.Token);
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

    /// <summary>Lisansta bekleyen (WpfCustomerId boş), ayrılmamış bir Shopper bağı; Shopper'ın telefonu üretilir.</summary>
    private async Task SeedPendingLinkAsync(Guid licenseId, string username)
    {
        var now = DateTimeOffset.UtcNow;
        var shopper = new OrderDeck.LicenseServer.Domain.Shopper
        {
            Id = Guid.NewGuid(), Phone = TestPhone.NewE164(), PhoneVerifiedAt = now, PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = now, UpdatedAt = now,
        };
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Shoppers.Add(shopper);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = licenseId, Platform = "tiktok", Username = username,
            JoinedAt = now,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Lisansta etkin bir kullanıcı adı takma adı (kaynak ve hedef üretilmiş Id'ler).</summary>
    private async Task SeedAliasAsync(Guid licenseId, Guid tenantId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.CustomerUsernameAliases.Add(new CustomerUsernameAlias
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "tiktok", Username = $"ornek{Guid.NewGuid():N}",
            SourceCustomerId = Guid.NewGuid(), TargetCustomerId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow,
            CreatedByCustomerId = tenantId,
        });
        await db.SaveChangesAsync();
    }

    private static string Url(Guid licenseId) => $"/api/v1/licenses/{licenseId}/wpf-customers/sync";

    /// <summary>Yayıncının damgalı telefonla gönderimi (format 2).</summary>
    private static object PhoneWrite(Guid id, string username, string phone)
    {
        var t = DateTimeOffset.UtcNow;
        return new { id, platform = "tiktok", username, phone, updatedAt = t, format = 2, phoneChangedAt = t };
    }

    private sealed record ProvisionalSeed(Guid ProjectionId, Guid LinkId, Guid ShopperId, string ShopperPhone, string Username);

    /// <summary>Shopper kaydının açtığı geçici satır (S): telefonu doğrulanmış shopper'ın beyanı, bağlantı S'ye kanıtsız bağlı.
    /// Kimlik alanları ve telefon üretilir.</summary>
    private async Task<ProvisionalSeed> SeedProvisionalAsync(Guid licenseId)
    {
        var phone = TestPhone.NewE164();
        var username = $"u-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var shopper = new OrderDeck.LicenseServer.Domain.Shopper
        {
            Id = Guid.NewGuid(), Phone = phone, PhoneVerifiedAt = now, PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = now, UpdatedAt = now,
        };
        var projectionId = Guid.NewGuid();
        var linkId = Guid.NewGuid();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Shoppers.Add(shopper);
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = projectionId, LicenseId = licenseId, Platform = "tiktok", Username = username, Phone = phone,
            CreatedByShopper = true, UpdatedAt = now,
        });
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = linkId, ShopperId = shopper.Id, LicenseId = licenseId, Platform = "tiktok", Username = username,
            WpfCustomerId = projectionId, JoinedAt = now,
        });
        await db.SaveChangesAsync();
        return new ProvisionalSeed(projectionId, linkId, shopper.Id, phone, username);
    }

    /// <summary>Shopper'ın bekleyen dekontu ya da "Evet"le onaylanmış banka satırı (Source = Bank, BankHuman, hareketi taşır);
    /// zaman damgaları geçmişte, ReferansNo üretilmiş.</summary>
    private async Task<Guid> SeedPaymentAsync(Guid licenseId, Guid shopperId, Guid customerId, PaymentSource source)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-2);
        var bank = source == PaymentSource.Bank;
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ShopperId = shopperId, WpfCustomerId = customerId, Amount = 10m,
            PaidAt = at, ReferansNo = bank ? $"bank:{Guid.NewGuid():N}:1" : $"r-{Guid.NewGuid():N}",
            Status = bank ? PaymentStatus.Approved : PaymentStatus.Pending, ApprovedAt = bank ? at : null, Source = source,
            ApprovalSource = bank ? PaymentApprovalSource.BankHuman : null, BankTransactionId = bank ? Guid.NewGuid() : null,
            CreatedAt = at, UpdatedAt = at,
        };
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return payment.Id;
    }

    private async Task<Payment> PaymentAsync(Guid paymentId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Payments.AsNoTracking()
            .SingleAsync(p => p.Id == paymentId);
    }

    private async Task<Guid?> LinkTargetAsync(Guid linkId)
    {
        using var scope = _factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().ShopperBroadcasterLinks.AsNoTracking()
            .SingleAsync(l => l.Id == linkId)).WpfCustomerId;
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

    /// <summary>
    /// Fabrikanın bağlamlarının EF komutlarını (okuma, yazma, skaler) ve işlem olaylarını (başlama, commit) geliş sırasıyla kaydeder;
    /// EF'in kaydın kendi açtığı işlemi de görür. Ham ADO.NET komutu görünmez. Rakip yazımların kendi bağlamı bu kesmeciyi
    /// taşımaz. İstekten hemen önce <see cref="Reset"/>: tohumun ve kimlik doğrulamanın komutları sayılmaz.
    /// </summary>
    private sealed class SyncProbe : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public const string Started = "işlem:başladı";
        public const string Committed = "işlem:commit";

        private readonly ConcurrentQueue<string> _events = new();

        public IReadOnlyList<string> Events => _events.ToArray();

        public void Reset() => _events.Clear();

        /// <summary>Kanıt kaybının kayıttan sonraki küme UPDATE'i (CustomerIdentityMerger.ClearUnboundPaymentsAsync): EF'in
        /// ExecuteUpdate biçimi, takma adlı Payments.</summary>
        public static bool IsUnboundClear(string commandText) =>
            commandText.Contains("UPDATE [p]", StringComparison.Ordinal)
            && commandText.Contains("FROM [Payments] AS [p]", StringComparison.Ordinal);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _events.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _events.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            _events.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData,
            DbTransaction result, CancellationToken cancellationToken = default)
        {
            _events.Enqueue(Started);
            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            _events.Enqueue(Committed);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Referans evresine eklenecek bir projeksiyon yazımının yerine (bugün o evre projeksiyona yazmaz): kurulduysa, partinin her
    /// sipariş okumasından (<c>CustomerIdentityMerger.RepointReferencesAsync</c>'in ilk sorgusu) hemen önce partinin kendi
    /// izleyicisindeki asıl kaydın adını değiştirir. Yalnız izlenen satıra yazar, veritabanına değil; kurulmadıkça etkisiz.
    /// </summary>
    private sealed class ReferencePhaseProjectionWrite : DbCommandInterceptor
    {
        private sealed record Target(Guid CanonicalId, string FullName);

        private Target? _target;
        private int _writes;

        /// <summary>Kancanın izleyicideki asıl kayda yazdığı sayı.</summary>
        public int Writes => Volatile.Read(ref _writes);

        public void Arm(Guid canonicalId, string fullName) => Volatile.Write(ref _target, new Target(canonicalId, fullName));

        public void Disarm() => Volatile.Write(ref _target, null);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _target) is { } target
                && command.CommandText.Contains("FROM [Orders]", StringComparison.Ordinal)
                && eventData.Context?.ChangeTracker.Entries<WpfCustomerProjection>()
                    .FirstOrDefault(e => e.Entity.Id == target.CanonicalId) is { } entry)
            {
                entry.Entity.FullName = target.FullName;
                Interlocked.Increment(ref _writes);
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class RetryRelationalFactory(string connectionString, params IInterceptor[] interceptors)
        : RelationalApiFactory(connectionString)
    {
        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt)
            => opt.AddInterceptors(interceptors);
    }
}
