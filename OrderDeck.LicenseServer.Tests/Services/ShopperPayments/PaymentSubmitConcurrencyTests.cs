using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Services.ShopperLinking;
using OrderDeck.LicenseServer.Services.ShopperPayments;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.PdfParsing;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.ShopperPayments;

/// <summary>
/// Aynı dekontun eşzamanlı iki kez gönderilmesi. Gerçekçi senaryo: mobil
/// uygulama isteği timeout sanıp yeniden deniyor, ilk istek hâlâ sunucuda.
///
/// Neden gerçek SQL Server: mükerrer kontrolü (adım 5) ile insert arasındaki
/// pencerede hakem yalnızca <c>(PdfHash)</c> unique index'i olabilir. InMemory
/// sağlayıcısında unique index yok, iki satır da sessizce yazılır — yani
/// buradaki hata InMemory'de hiç görünmez.
///
/// Neden önemli: PdfHash mükerrer dekont dedektörünün tek dayanağı ve
/// yarışın iki ayrı bedeli vardı. (a) Kullanıcı "bu dekont zaten yüklü"
/// yerine 500 görüyordu — anlaşılır bir hata değil, uygulama tekrar deniyor.
/// (b) PDF R2'ye kaydedilmiş oluyor ama ona işaret eden satır yazılamıyor;
/// nesne YETİM kalıyor ve KVKK silmesinden de kaçıyor, çünkü
/// <c>ShopperPurgeService</c> dekontları <c>Payment.MediaObjectKey</c>
/// üzerinden buluyor — kimsenin bilmediği bir nesneyi kimse silemez.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class PaymentSubmitConcurrencyTests : IAsyncLifetime
{
    private static readonly byte[] ValidPdf = { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34 };

    private readonly SqlServerContainerFixture _sql;
    // Kanca boşken RelationalApiFactory'nin aynısı; yalnız bağ kesme yarışı kurar.
    private RaceRelationalApiFactory _factory = null!;
    private readonly StubShopperPaymentStorage _storage = new();

    public PaymentSubmitConcurrencyTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
        => _factory = new RaceRelationalApiFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Ayni_dekont_esazamanli_yollanirsa_ikincisi_duplicate_hatasi_alir()
    {
        var (shopperId, licenseId) = await SeedAsync();

        var results = await Task.WhenAll(
            SubmitInOwnScopeAsync(shopperId, licenseId, pdfHash: "yaris-hash", referansNo: "REF-YARIS"),
            SubmitInOwnScopeAsync(shopperId, licenseId, pdfHash: "yaris-hash", referansNo: "REF-YARIS"));

        results.Count(r => r.Error is null).Should().Be(1,
            "aynı dekonttan yalnız bir ödeme satırı doğmalı");
        results.Should().ContainSingle(r => r.Error == "duplicate-dekont",
            "kaybeden istek anlaşılır bir 409 almalı; ham DbUpdateException 500'e " +
            "dönüşüyor ve istemci onu geçici hata sanıp yeniden deniyor");
    }

    /// <summary>
    /// Kaybeden isteğin R2'ye çoktan yüklediği PDF geri alınmalı. Yetim nesne
    /// hem kovada yer tutar hem de KVKK silmesinin göremeyeceği bir kişisel
    /// veri kopyası bırakır.
    /// </summary>
    [Fact]
    public async Task Kaybeden_istek_yukledigi_pdfi_geri_alir()
    {
        var (shopperId, licenseId) = await SeedAsync();

        await Task.WhenAll(
            SubmitInOwnScopeAsync(shopperId, licenseId, pdfHash: "yetim-hash", referansNo: "REF-YETIM"),
            SubmitInOwnScopeAsync(shopperId, licenseId, pdfHash: "yetim-hash", referansNo: "REF-YETIM"));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var keys = await db.Payments.AsNoTracking()
            .Select(p => p.MediaObjectKey!).ToListAsync();

        keys.Should().ContainSingle("tek ödeme satırı yazılmalıydı");
        _storage.Contains(keys[0]).Should().BeTrue("kazanan isteğin nesnesi durmalı");
        _storage.Count.Should().Be(1,
            "kaybeden isteğin nesnesi silinmeliydi; kalırsa hiçbir satırın " +
            "işaret etmediği bir dekont kovada süresiz durur");
    }

    /// <summary>
    /// Referans no'nun mükerrerliği kodda hiç kontrol edilmiyor — tek koruma
    /// <c>(LicenseId, ReferansNo)</c> unique index'i. Aynı referans farklı
    /// PDF'lerle geldiğinde de kullanıcı 500 değil anlaşılır hata görmeli.
    /// </summary>
    [Fact]
    public async Task Ayni_referans_farkli_pdf_ile_gelirse_duplicate_referans_doner()
    {
        var (shopperId, licenseId) = await SeedAsync();

        var first = await SubmitInOwnScopeAsync(
            shopperId, licenseId, pdfHash: "ref-hash-1", referansNo: "REF-AYNI");
        first.Error.Should().BeNull("ilk gönderim ön koşul");

        var second = await SubmitInOwnScopeAsync(
            shopperId, licenseId, pdfHash: "ref-hash-2", referansNo: "REF-AYNI");

        second.Error.Should().Be("duplicate-referans");
        _storage.Count.Should().Be(1, "reddedilen gönderimin PDF'i geri alınmalı");
    }

    /// <summary>
    /// Gönderim dekontun müşterisini kayıttan hemen önce çözer (banka havalesi onayı S2b, S2b planı Karar 11). Çözümden sonra
    /// kayıttan önce bağı kesen bir yol commit olursa (burada <c>ReproveLinksAsync</c>'in etkisi: bağlantı boşalır) dekont
    /// kesilen bağın müşterisinde kalmaz: kayıttan sonra aynı koşul sınanır, tutmuyorsa müşteri boşalır. Bağı kesen yollar
    /// <c>Status</c>'a dokunmaz; okuyucu geride kalan asıl kaydı ayırt edemezdi. Bağlantısı değişmeyen gönderim asıl kayda
    /// yazılır.
    /// </summary>
    [Fact]
    public async Task Gonderim_cozdukten_sonra_bag_kesilirse_dekont_musterisiz_kalir()
    {
        var raced = await SeedAsync();
        var steady = await SeedAsync();
        var racedLink = await SeedLinkAsync(raced.ShopperId, raced.LicenseId);
        var steadyLink = await SeedLinkAsync(steady.ShopperId, steady.LicenseId);
        var cut = false;
        _factory.Hook.Once(async saving =>
        {
            saving.ChangeTracker.Entries<Payment>().Should().Contain(e => e.State == EntityState.Added,
                "kanca gönderimin kaydında tetiklenmeli");
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.ShopperBroadcasterLinks.Where(l => l.Id == racedLink.LinkId)
                .ExecuteUpdateAsync(u => u.SetProperty(l => l.WpfCustomerId, (Guid?)null))).Should().Be(1);
            cut = true;
        });

        (await SubmitInOwnScopeAsync(raced.ShopperId, raced.LicenseId, NewPdfHash(), NewReferansNo()))
            .Error.Should().BeNull();
        (await SubmitInOwnScopeAsync(steady.ShopperId, steady.LicenseId, NewPdfHash(), NewReferansNo()))
            .Error.Should().BeNull();

        cut.Should().BeTrue();
        (await PaymentCustomerAsync(raced.ShopperId)).Should().BeNull(
            "bağ çözümden sonra kesildi; dekont kesilen bağın müşterisinde kalmaz");
        (await PaymentCustomerAsync(steady.ShopperId)).Should().Be(steadyLink.CustomerId);
    }

    /// <summary>
    /// Çözümden sonra kayıttan önce hesap silme talebi commit olursa (<c>DeleteMe</c>: shopper'a <c>DeletedAt</c>, bağlantıya
    /// <c>LeftAt</c> yazar, bağlantının müşterisine dokunmaz) dekont müşterisiz kalır. Bağlantı koşulu tutar, yalnız shopper
    /// koşulu tutmaz (S2b planı Karar 11); koşul olmasa P silinmiş hesabın dekontunda purge'e kadar kalırdı.
    /// </summary>
    [Fact]
    public async Task Gonderim_cozdukten_sonra_hesap_silinirse_dekont_musterisiz_kalir()
    {
        var seed = await SeedAsync();
        var link = await SeedLinkAsync(seed.ShopperId, seed.LicenseId);
        var deleted = false;
        _factory.Hook.Once(async saving =>
        {
            saving.ChangeTracker.Entries<Payment>().Should().Contain(
                e => e.State == EntityState.Added && e.Entity.WpfCustomerId == link.CustomerId,
                "kanca gönderimin kaydında, müşteri çözüldükten sonra tetiklenmeli");
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            (await db.Shoppers.Where(s => s.Id == seed.ShopperId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAt, now))).Should().Be(1);
            (await db.ShopperBroadcasterLinks.Where(l => l.Id == link.LinkId)
                .ExecuteUpdateAsync(u => u.SetProperty(l => l.LeftAt, now))).Should().Be(1);
            deleted = true;
        });

        (await SubmitInOwnScopeAsync(seed.ShopperId, seed.LicenseId, NewPdfHash(), NewReferansNo()))
            .Error.Should().BeNull();

        deleted.Should().BeTrue();
        (await PaymentCustomerAsync(seed.ShopperId)).Should().BeNull(
            "hesap çözümden sonra silindi; dekont silinmiş hesabın bağının müşterisinde kalmaz");
        using var verify = _factory.Services.CreateScope();
        (await verify.ServiceProvider.GetRequiredService<LicenseDbContext>().ShopperBroadcasterLinks.AsNoTracking()
                .SingleAsync(l => l.Id == link.LinkId)).WpfCustomerId
            .Should().Be(link.CustomerId, "bağ yerinde: yalnız shopper koşulu tutmadı");
    }

    /// <summary>
    /// (koruma) Bağlantıyı başka kayda TAŞIYAN birleştirme ya da devralma da (<c>CustomerIdentityMerger.RepointReferencesAsync</c>:
    /// okunan müşteri asıl kaydın kopyası olur, bağlantı asıl kayda gider) çözüm ile kayıt arasında commit olursa koşulu bozar:
    /// bağlantı artık okunan müşteride değil, kayıttan sonraki denetim dekontun müşterisini boşaltır. Denetim taşımayı kesmeden
    /// ayırmaz; okuyucunun zinciri izleyeceği kopya Id'si dekontta kalmaz. Bağlantı bağlı kaldığı için hiçbir yol dekontu sonradan
    /// yeniden türetmez. Yön temkinlidir (S3a'da müşterisi bilinmeyen dekont, fazladan soru), pencere milisaniyelerdir; taşımayı
    /// kabul etmek S3a'nındır (S2b planı Karar 11).
    /// </summary>
    [Fact]
    public async Task Gonderim_cozdukten_sonra_bag_baska_kayda_tasinirsa_dekont_musterisiz_kalir()
    {
        var seed = await SeedAsync();
        var link = await SeedLinkAsync(seed.ShopperId, seed.LicenseId);
        var successor = Guid.NewGuid();
        var moved = false;
        _factory.Hook.Once(async saving =>
        {
            saving.ChangeTracker.Entries<Payment>().Should().Contain(
                e => e.State == EntityState.Added && e.Entity.WpfCustomerId == link.CustomerId,
                "kanca gönderimin kaydında, müşteri çözüldükten sonra tetiklenmeli");
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            // Birleştirmenin etkisi: okunan müşteri aynı kimliğin yeni asıl kaydına yönlenir, bağlantı onunla gider.
            var username = await db.WpfCustomerProjections.Where(c => c.Id == link.CustomerId).Select(c => c.Username).SingleAsync();
            (await db.WpfCustomerProjections.Where(c => c.Id == link.CustomerId)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.MergedIntoId, (Guid?)successor))).Should().Be(1);
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = successor, LicenseId = seed.LicenseId, Platform = "tiktok", Username = username, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            (await db.ShopperBroadcasterLinks.Where(l => l.Id == link.LinkId)
                .ExecuteUpdateAsync(u => u.SetProperty(l => l.WpfCustomerId, (Guid?)successor))).Should().Be(1);
            moved = true;
        });

        (await SubmitInOwnScopeAsync(seed.ShopperId, seed.LicenseId, NewPdfHash(), NewReferansNo()))
            .Error.Should().BeNull();

        moved.Should().BeTrue();
        (await PaymentCustomerAsync(seed.ShopperId)).Should().BeNull(
            "bağlantı çözümden sonra başka kayda taşındı; denetim taşımayı kesmeden ayırmaz, dekont temkinli olarak müşterisiz");
        using var verify = _factory.Services.CreateScope();
        (await ShopperCustomerResolver.PaymentCustomerAsync(verify.ServiceProvider.GetRequiredService<LicenseDbContext>(),
                seed.LicenseId, seed.ShopperId, default))
            .Should().Be(successor, "türetme kuralı bugün yeni asıl kaydı verir; dekont onu sonradan almaz");
    }

    /// <summary>
    /// Banka havalesi onayı S3b planı Karar 22 (S3a planı Karar 13-i'nin penceresi): kanıt kaybının kesmesi shopper'ın dekontlarını
    /// okur, sonra kaydeder; gönderim müşteriyi kesilen bağdan çözer. Kesen yol müşteri senkronu (geçici satıra kendi Id'siyle başka
    /// telefon) ya da birleştirme işidir ("@" ikizi grubu: geçici "@ad" kopyaya döner, bağlantısı asıl kaydın telefonunu
    /// kanıtlayamaz). İki sıra <see cref="RaceSaveHook"/> ile sabitlenir:
    /// <list type="bullet">
    /// <item>kesmeden-sonra: gönderim kesme commit olduktan sonra kaydeder; gönderimin kendi denetimi (12b,
    /// <c>ShopperCustomerResolver.ClearIfLinkChangedAsync</c>) bağın değiştiğini görür, boşaltır (S2b).</item>
    /// <item>okuma-ile-kayit-arasinda: gönderim kesmenin okumasından sonra, kaydından önce commit eder; denetimi bağı hâlâ yerinde
    /// görür, kesmenin izlenen boşaltması dekontu hiç okumadı. Kesmenin işleminde kayıttan sonra koşan küme UPDATE'i
    /// (<c>CustomerIdentityMerger.ClearUnboundPaymentsAsync</c>) yakalar; o olmasa dekont kesilen bağın müşterisinde kalırdı.</item>
    /// </list>
    /// Geç satırın Status'u (jeton) ve UpdatedAt'i (payments/since imleci) değişmez.
    /// </summary>
    [Theory]
    [InlineData("senkron", "kesmeden-sonra")]
    [InlineData("senkron", "okuma-ile-kayit-arasinda")]
    [InlineData("birlestirme", "kesmeden-sonra")]
    [InlineData("birlestirme", "okuma-ile-kayit-arasinda")]
    public async Task Kesmenin_okumasindan_sonra_commit_olan_gonderim_musterisiz_kalir(string cutter, string order)
    {
        var s = await SeedCutAsync(cutter);
        var fired = false;
        Guid? lateCustomer = null;
        if (order == "kesmeden-sonra")
        {
            _factory.Hook.Once(async saving =>
            {
                saving.ChangeTracker.Entries<Payment>().Should().Contain(e => e.State == EntityState.Added,
                    "kanca gönderimin kaydında tetiklenmeli");
                await s.Cut();
                fired = true;
            });
            (await SubmitInOwnScopeAsync(s.ShopperId, s.LicenseId, NewPdfHash(), NewReferansNo())).Error.Should().BeNull();
        }
        else
        {
            _factory.Hook.Once(async saving =>
            {
                saving.ChangeTracker.Entries<ShopperBroadcasterLink>().Should().Contain(
                    e => e.State == EntityState.Modified && e.Entity.Id == s.LinkId && e.Entity.WpfCustomerId == null,
                    "kanca kesmenin kaydında, bağlantı boşaltıldıktan sonra tetiklenmeli");
                (await SubmitInOwnScopeAsync(s.ShopperId, s.LicenseId, NewPdfHash(), NewReferansNo())).Error.Should().BeNull();
                lateCustomer = await PaymentCustomerAsync(s.ShopperId);
                fired = true;
            });
            await s.Cut();
            lateCustomer.Should().Be(s.CutCustomerId,
                "gönderim kesilen bağın müşterisini yazdı; denetimi bağı henüz yerinde gördü");
        }

        fired.Should().BeTrue();
        using var verify = _factory.Services.CreateScope();
        var payment = await verify.ServiceProvider.GetRequiredService<LicenseDbContext>().Payments.AsNoTracking()
            .SingleAsync(p => p.ShopperId == s.ShopperId);
        payment.WpfCustomerId.Should().BeNull("dekont kesilen bağın müşterisinde kalmaz");
        payment.Status.Should().Be(PaymentStatus.Pending, "Status jetondur, dokunulmaz");
        payment.UpdatedAt.Should().Be(payment.CreatedAt, "payments/since imleci UpdatedAt'tir: ilerlemez");
        (await LinkTargetAsync(s.LinkId)).Should().BeNull("bağlantı kesildi");
    }

    /// <param name="CutCustomerId">Kesilen bağın müşterisi (bağlantının kesmeden önceki değeri).</param>
    /// <param name="Cut">Kesmeyi koşar ve sonucunu sınar.</param>
    private sealed record CutScenario(Guid LicenseId, Guid ShopperId, Guid LinkId, Guid CutCustomerId, Func<Task> Cut);

    /// <summary>
    /// Kanıt kaybının iki keseni için tohum: telefonu doğrulanmış shopper, bağlantısı geçici bir satırda. "senkron": geçici satır
    /// (S) asıl kayıt; kesme senkronun S'ye kendi Id'siyle, başka telefonla yazımı (lisans, istemcinin müşterisinin). "birlestirme":
    /// yayıncının satırı (W, başka telefon) ve geçici "@" ikizi (Sp; B1 tekil indeksi farklı anahtarı kabul eder); kesme birleştirme
    /// işinin "@" ikizi kipi. Kimlik alanları ve telefonlar üretilir.
    /// </summary>
    private async Task<CutScenario> SeedCutAsync(string cutter)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var shopperPhone = TestPhone.NewE164();
        var username = $"u{Guid.NewGuid():N}";
        var license = new License
        {
            Id = Guid.NewGuid(), LicenseKey = "key-" + Guid.NewGuid().ToString("N"), CustomerId = customerId, SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddYears(1),
        };
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), Phone = shopperPhone, PhoneVerifiedAt = now, PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = now, UpdatedAt = now,
        };
        var provisional = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok",
            Username = cutter == "senkron" ? username : "@" + username, Phone = shopperPhone, CreatedByShopper = true,
            UpdatedAt = now,
        };
        var link = new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "tiktok",
            Username = provisional.Username, WpfCustomerId = provisional.Id, JoinedAt = now,
        };
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.AddRange(license, shopper, provisional, link);
            if (cutter == "birlestirme")
                db.WpfCustomerProjections.Add(new WpfCustomerProjection
                {
                    Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok", Username = username,
                    Phone = TestPhone.NewE164(), UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        }

        Func<Task> cut = cutter == "senkron"
            ? async () =>
            {
                var t = DateTimeOffset.UtcNow;
                var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{license.Id}/wpf-customers/sync", new
                {
                    customers = new[]
                    {
                        new
                        {
                            id = provisional.Id, platform = "tiktok", username, phone = TestPhone.NewE164(), updatedAt = t,
                            format = 2, phoneChangedAt = t,
                        },
                    },
                });
                resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
            }
            : async () =>
            {
                using var scope = _factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
                var report = await new CustomerIdentityMergeJob(db, new CustomerIdentityMerger(db))
                    .RunAsync(license.Id, apply: true, default, atTwins: true);
                (report.Groups, report.FailedGroups, report.LinksUnbound).Should().Be((1, 0, 1),
                    "\"@\" ikizi grubu birleşir, geçici kopyanın bağlantısı asıl kaydın telefonunu kanıtlayamaz");
            };
        return new CutScenario(license.Id, shopper.Id, link.Id, provisional.Id, cut);
    }

    private async Task<Guid?> LinkTargetAsync(Guid linkId)
    {
        using var scope = _factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().ShopperBroadcasterLinks.AsNoTracking()
            .SingleAsync(l => l.Id == linkId)).WpfCustomerId;
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string NewPdfHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    private static string NewReferansNo() => $"r-{Guid.NewGuid():N}";

    /// <summary>Asıl kayıt P ve shopper'ın P'ye bağlı bağlantısı.</summary>
    private async Task<(Guid LinkId, Guid CustomerId)> SeedLinkAsync(Guid shopperId, Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var p = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "tiktok", Username = $"u-{Guid.NewGuid():N}",
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var link = new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopperId, LicenseId = licenseId, Platform = "tiktok", Username = p.Username,
            WpfCustomerId = p.Id, JoinedAt = DateTimeOffset.UtcNow,
        };
        db.AddRange(p, link);
        await db.SaveChangesAsync();
        return (link.Id, p.Id);
    }

    private async Task<Guid?> PaymentCustomerAsync(Guid shopperId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.Payments.AsNoTracking().Where(p => p.ShopperId == shopperId)
            .Select(p => p.WpfCustomerId).SingleAsync();
    }

    private sealed record SubmitOutcome(string? Error);

    /// <summary>
    /// Servisi KENDİ DbContext'iyle kurar — gerçek istekte de her istek kendi
    /// scope'unu alır. Depo bilerek paylaşılıyor: yetim nesne iddiası ancak
    /// tek bir kova üzerinden ölçülebilir.
    /// </summary>
    private async Task<SubmitOutcome> SubmitInOwnScopeAsync(
        Guid shopperId, Guid licenseId, string pdfHash, string referansNo)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var svc = new ShopperPaymentSubmissionService(
            db,
            new ShopperPaymentRateLimiter(db),
            _storage,
            new StaticParser(pdfHash, referansNo),
            new NoopNotificationSender(),
            NullLogger<ShopperPaymentSubmissionService>.Instance);

        var input = new SubmitInput(
            ShopperId: shopperId,
            LicenseId: licenseId,
            PdfBytes: ValidPdf,
            OverrideAmount: null,
            OverridePayerName: null,
            OverridePaidAt: null,
            OverrideReferansNo: null,
            IpAddress: "1.2.3.4",
            UserAgent: "Test/1.0");

        try
        {
            await svc.SubmitAsync(input, default);
            return new SubmitOutcome(null);
        }
        catch (SubmitFailureException ex)
        {
            return new SubmitOutcome(ex.ErrorCode);
        }
    }

    private sealed class StaticParser : IPdfDekontParser
    {
        private readonly string _hash;
        private readonly string _ref;
        public StaticParser(string hash, string referansNo) { _hash = hash; _ref = referansNo; }

        public PdfDekontParser.ParseResult Parse(byte[] pdfBytes) => new(
            PayerName: "ÖRNEK MÜŞTERİ",
            Amount: 500m,
            PaidAt: new DateTime(2026, 8, 1, 12, 0, 0),
            ReferansNo: _ref,
            PdfHash: _hash,
            RawText: "ÖRNEK MÜŞTERİ 500,00 TL",
            RecipientIban: "TR330006100519786457841326",
            RecipientName: "TEST ALICI");
    }

    private sealed class NoopNotificationSender : INotificationSender
    {
        public Task SendToCustomerAsync(Guid customerId, string title, string body,
            IReadOnlyDictionary<string, string>? data = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SendToShoppersAsync(IReadOnlyCollection<Guid> shopperIds, string title, string body,
            IReadOnlyDictionary<string, string>? data = null, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private async Task<(Guid ShopperId, Guid LicenseId)> SeedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"pay-{Guid.NewGuid():N}@x",
            Name = "Yayıncı",
            PasswordHash = "hash",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Customers.Add(customer);

        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = "key-" + Guid.NewGuid().ToString("N"),
            CustomerId = customer.Id,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddYears(1),
            PaymentIban = "TR330006100519786457841326",
        };
        db.Licenses.Add(license);

        var shopper = new Shopper
        {
            Id = Guid.NewGuid(),
            FullName = "Örnek Müşteri",
            Phone = "+90500" + Random.Shared.Next(1_000_000, 9_999_999),
            PasswordHash = "hash",
            Address = "Ankara",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Shoppers.Add(shopper);

        await db.SaveChangesAsync();
        return (shopper.Id, license.Id);
    }
}
