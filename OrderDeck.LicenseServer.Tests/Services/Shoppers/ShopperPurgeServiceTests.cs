using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Observability;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.ShopperPayments;
using OrderDeck.LicenseServer.Services.Shoppers;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Services.Shoppers;

public sealed class ShopperPurgeServiceTests
{
    private static LicenseDbContext NewDb()
        => new(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"purge-{Guid.NewGuid():N}")
            .Options);

    private static Shopper SeedShopper(LicenseDbContext db, string? phone = null)
    {
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(),
            FullName = "Örnek Müşteri",
            Phone = phone ?? TestPhone.NewE164(),
            PasswordHash = "argon2-hash",
            Address = "Örnek Mah. 1. Sok. No:2 Kadıköy/İstanbul",
            Email = "ayse@example.com",
            TcProtected = TestTckn.NewValid(),
            SmsConsent = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Shoppers.Add(shopper);
        return shopper;
    }

    private static License SeedLicense(LicenseDbContext db)
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"{Guid.NewGuid():N}@example.test",
            Name = "Yayıncı",
            PasswordHash = "x",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Customers.Add(customer);

        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = Guid.NewGuid().ToString("N")[..20].ToUpperInvariant(),
            CustomerId = customer.Id,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddYears(1),
        };
        db.Licenses.Add(license);
        return license;
    }

    /// <param name="scrubOrderText"><c>SalesSync:ScrubOrderTextOnPurge</c>; bu yardımcıda kapalı — sipariş metnini
    /// sınamayan testler o adıma girmesin. Üretim varsayılanı açık (karar 8, <see cref="SalesSyncOptions"/>).</param>
    private static (ShopperPurgeService Service, StubShopperPaymentStorage Storage) Build(
        LicenseDbContext db, bool scrubOrderText = false)
    {
        var storage = new StubShopperPaymentStorage();
        return (Build(db, storage, scrubOrderText), storage);
    }

    private static ShopperPurgeService Build(
        LicenseDbContext db, IShopperPaymentStorage storage, bool scrubOrderText = false)
        => new(db, storage,
            Options.Create(new SalesSyncOptions { ScrubOrderTextOnPurge = scrubOrderText }),
            NullLogger<ShopperPurgeService>.Instance);

    private static Payment SeedPayment(
        LicenseDbContext db, Shopper shopper, License license, string objectKey)
    {
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            ShopperId = shopper.Id,
            PayerName = "Örnek Müşteri",
            ReferansNo = "REF-1",
            MediaObjectKey = objectKey,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Payments.Add(payment);
        return payment;
    }

    /// <summary>
    /// Silme denemesini sayan ve istendiğinde patlayan depo. Gerçek
    /// <see cref="StubShopperPaymentStorage"/> hiç hata vermediği için
    /// "silinemedi" yolunu yalnız bu sarmalayıcı görünür kılıyor.
    /// </summary>
    private sealed class FlakyStorage : IShopperPaymentStorage
    {
        private readonly StubShopperPaymentStorage _inner = new();

        public bool FailDeletes { get; set; }
        public int DeleteAttempts { get; private set; }

        public Task<string> UploadAsync(string objectKey, byte[] bytes, string contentType, CancellationToken ct = default)
            => _inner.UploadAsync(objectKey, bytes, contentType, ct);

        public Task<string> CreateDownloadUrlAsync(string objectKey, TimeSpan? expiry = null, CancellationToken ct = default)
            => _inner.CreateDownloadUrlAsync(objectKey, expiry, ct);

        public Task DeleteAsync(string objectKey, CancellationToken ct = default)
        {
            DeleteAttempts++;
            if (FailDeletes) throw new IOException("depo geçici olarak erişilemez");
            return _inner.DeleteAsync(objectKey, ct);
        }

        public Task<IReadOnlyList<string>> ListLicenseObjectsAsync(Guid licenseId, CancellationToken ct = default)
            => _inner.ListLicenseObjectsAsync(licenseId, ct);

        public Task<IReadOnlyList<OrderDeck.LicenseServer.Services.BroadcastPosts.MediaDeleteFailure>> DeleteObjectsAsync(
            IReadOnlyList<string> keys, CancellationToken ct = default)
            => _inner.DeleteObjectsAsync(keys, ct);

        public bool Contains(string objectKey) => _inner.Contains(objectKey);
    }

    /// <summary>
    /// R4-05: dış silme başarısızken başarı damgası vurulmamalı ve nesneye
    /// giden referans yok edilmemeli. Damga, kovadaki dosya hâlâ dururken
    /// "dekont silindi" diyen kalıcı bir yalan üretiyordu.
    /// </summary>
    [Fact]
    public async Task Depo_silemezse_PdfPurgedAt_damgalanmaz_ve_anahtar_kuyruga_alinir()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);
        const string key = "payments/abc/def.pdf";
        var payment = SeedPayment(db, shopper, license, key);
        await db.SaveChangesAsync();

        var storage = new FlakyStorage { FailDeletes = true };
        await storage.UploadAsync(key, new byte[] { 1, 2, 3 }, "application/pdf");

        var result = await Build(db, storage).PurgeAsync(shopper.Id, default);

        result!.PdfsDeleted.Should().Be(0);
        result.PdfsPending.Should().Be(1);

        var stored = await db.Payments.FirstAsync(p => p.Id == payment.Id);
        stored.PdfPurgedAt.Should().BeNull(
            "dosya kovada duruyorken 'silindi' damgası kalıcı bir yalan olur");
        stored.PayerName.Should().BeEmpty("diğer kişisel alanlar yine de temizlenmeli");

        var queued = await db.OrphanedMediaObjects.SingleAsync();
        queued.ObjectKey.Should().Be(key);
        queued.PaymentId.Should().Be(payment.Id);
        queued.DeletedAt.Should().BeNull();
        queued.AttemptCount.Should().Be(1);
    }

    /// <summary>
    /// Raporun ölçtüğü asıl kusur: depo düzeltildikten sonra purge tekrarlansa
    /// bile silme İKİNCİ kez denenmiyordu (iki purge boyunca toplam deneme 1).
    /// Kuyruk satırı olmadan denenecek bir anahtar kalmıyordu.
    /// </summary>
    [Fact]
    public async Task Depo_duzeldiginde_ikinci_purge_silmeyi_yeniden_dener()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);
        const string key = "payments/abc/def.pdf";
        var payment = SeedPayment(db, shopper, license, key);
        await db.SaveChangesAsync();

        var storage = new FlakyStorage { FailDeletes = true };
        await storage.UploadAsync(key, new byte[] { 1, 2, 3 }, "application/pdf");

        await Build(db, storage).PurgeAsync(shopper.Id, default);
        storage.FailDeletes = false;
        var second = await Build(db, storage).PurgeAsync(shopper.Id, default);

        storage.DeleteAttempts.Should().Be(2, "ilk deneme başarısızdı; niyet kaybolmamalıydı");
        storage.Contains(key).Should().BeFalse();
        second!.PdfsDeleted.Should().Be(1);
        second.PdfsPending.Should().Be(0);

        var queued = await db.OrphanedMediaObjects.SingleAsync();
        queued.DeletedAt.Should().NotBeNull();
        queued.AttemptCount.Should().Be(2);

        // Damga ancak gerçek silme onayından SONRA.
        (await db.Payments.FirstAsync(p => p.Id == payment.Id))
            .PdfPurgedAt.Should().NotBeNull();
    }

    /// <summary>
    /// Yönetim ekranı "tamamen silindi" izlenimi vermemeli; özet metni eksik
    /// işi adıyla söylemeli.
    /// </summary>
    [Fact]
    public async Task Eksik_silme_ozet_metninde_gorunur()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);
        SeedPayment(db, shopper, license, "payments/abc/def.pdf");
        await db.SaveChangesAsync();

        var storage = new FlakyStorage { FailDeletes = true };
        var result = await Build(db, storage).PurgeAsync(shopper.Id, default);

        result!.FullyCompleted.Should().BeFalse();
        result.ToNote().Should().Contain("silinemedi");
    }

    [Fact]
    public async Task Sorunsuz_purge_tamamlandi_isaretlenir()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db);
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        var result = await service.PurgeAsync(shopper.Id, default);

        result!.FullyCompleted.Should().BeTrue();
        result.PdfsPending.Should().Be(0);
        db.OrphanedMediaObjects.Should().BeEmpty();
    }

    [Fact]
    public async Task Kisisel_alanlari_temizler_ve_hesabi_kilitler()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db);
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        var result = await service.PurgeAsync(shopper.Id, default);

        result.Should().NotBeNull();
        var purged = await db.Shoppers.FirstAsync(s => s.Id == shopper.Id);
        purged.FullName.Should().Be("[Silindi]");
        purged.Address.Should().BeEmpty();
        purged.Email.Should().BeNull();
        purged.TcProtected.Should().BeNull();
        purged.SmsConsent.Should().BeFalse();
        purged.DeletedAt.Should().NotBeNull();
        // Hiçbir doğrulamanın eşleyemeyeceği değer: hesaba bir daha girilemez.
        purged.PasswordHash.Should().Be("PURGED");
    }

    /// <summary>
    /// Telefon kimliğin en güçlü tekil alanı; silinmezse kişi hâlâ
    /// tanımlanabilir kalır. Boşalması ayrıca aynı numarayla yeniden kayıt
    /// olmayı mümkün kılıyor (filtreli unique index sayesinde).
    /// </summary>
    [Fact]
    public async Task Telefonu_bosaltir()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db, TestPhone.NewE164());
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        await service.PurgeAsync(shopper.Id, default);

        (await db.Shoppers.FirstAsync(s => s.Id == shopper.Id)).Phone.Should().BeEmpty();
    }

    /// <summary>
    /// Silinenler ile kalanların ayrımı bu testin bütün konusu. Tutar, tarih,
    /// referans no ve hash'ler mali kayıt + sahtekârlık koruması olarak
    /// kalmak zorunda; ad ve IBAN gitmek zorunda.
    /// </summary>
    [Fact]
    public async Task Odemede_PII_gider_mali_alanlar_ve_hashler_kalir()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);
        var paidAt = DateTimeOffset.UtcNow.AddDays(-3);

        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            ShopperId = shopper.Id,
            PayerName = "Örnek Müşteri",
            Amount = 1500m,
            PaidAt = paidAt,
            ReferansNo = "REF-42",
            PdfHash = "sha256-abc",
            MetadataHash = "meta-def",
            RecipientIban = "TR330006100519786457841326",
            RecipientName = "Yayıncı Ltd",
            MediaObjectKey = "payments/x/y.pdf",
            MediaContentType = "application/pdf",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        var result = await service.PurgeAsync(shopper.Id, default);

        var payment = await db.Payments.FirstAsync();
        payment.PayerName.Should().BeEmpty();
        payment.RecipientIban.Should().BeNull();
        payment.RecipientName.Should().BeNull();
        payment.MediaObjectKey.Should().BeNull();
        payment.PdfPurgedAt.Should().NotBeNull();

        payment.Amount.Should().Be(1500m);
        payment.PaidAt.Should().Be(paidAt);
        payment.ReferansNo.Should().Be("REF-42");
        payment.PdfHash.Should().Be("sha256-abc");
        payment.MetadataHash.Should().Be("meta-def");

        result!.PaymentsScrubbed.Should().Be(1);
    }

    [Fact]
    public async Task Dekont_pdfini_depodan_siler()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);
        const string key = "payments/abc/def.pdf";

        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            ShopperId = shopper.Id,
            PayerName = "Örnek Müşteri",
            ReferansNo = "REF-1",
            MediaObjectKey = key,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (service, storage) = Build(db);
        await storage.UploadAsync(key, new byte[] { 1, 2, 3 }, "application/pdf");
        storage.Contains(key).Should().BeTrue();

        var result = await service.PurgeAsync(shopper.Id, default);

        storage.Contains(key).Should().BeFalse();
        result!.PdfsDeleted.Should().Be(1);
    }

    /// <summary>
    /// Silmenin üçüncü katmanı: yayıncının kendi bilgisayarındaki kopya.
    /// Sunucu projeksiyonu temizlenip UpdatedAt ileri alınmazsa WPF senkronu
    /// ("UpdatedAt > since") değişikliği hiç görmez ve adres sahada durmaya
    /// devam eder.
    /// </summary>
    [Fact]
    public async Task Yayinci_kopyasini_temizler_ve_senkron_icin_damgalar()
    {
        using var db = NewDb();
        var telefon = TestPhone.NewE164();
        var shopper = SeedShopper(db, telefon);
        var license = SeedLicense(db);
        var stale = DateTimeOffset.UtcNow.AddDays(-10);
        var projectionId = Guid.NewGuid();

        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            LicenseId = license.Id,
            Platform = "instagram",
            Username = "ornek_m",
            WpfCustomerId = projectionId,
            JoinedAt = DateTimeOffset.UtcNow,
        });
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = projectionId,
            LicenseId = license.Id,
            Platform = "instagram",
            Username = "ornek_m",
            FullName = "Örnek Müşteri",
            Phone = telefon,
            Address = "Örnek Mah.",
            UpdatedAt = stale,
        });
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        var result = await service.PurgeAsync(shopper.Id, default);

        var projection = await db.WpfCustomerProjections.FirstAsync();
        projection.FullName.Should().BeNull();
        projection.Phone.Should().BeNull();
        projection.Address.Should().BeNull();
        projection.UpdatedAt.Should().BeAfter(stale);
        // Damga olmadan temizlik kalıcı değil: yayıncının bilgisayarındaki
        // kopya silinmediği için bir sonraki WPF push'u bu satıra kişisel
        // veriyi geri yazardı.
        projection.PurgedAt.Should().NotBeNull();
        result!.ProjectionsScrubbed.Should().Be(1);
    }

    /// <summary>
    /// Spec 2026-10-13 §9, ayar KAPALI (varsayılan, bugünkü politika): silme sipariş satırlarının metnine dokunmaz.
    /// Akış metni okuma anında maskeler; kalıcı boşaltma sahip kararıdır (§11).
    /// </summary>
    [Fact]
    public async Task Ayar_kapaliyken_siparis_metni_kalir()
    {
        using var db = NewDb();
        var seed = SeedPurgeTarget(db);
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        await service.PurgeAsync(seed.ShopperId, default);

        var orders = await db.Orders.AsNoTracking().ToListAsync();
        orders.Should().OnlyContain(o => o.DisplayName == "Takma ad" && o.MessageText == "A1 alırım"
            && o.TextScrubbedAt == null);
        (await db.DataDestructionRecords.AsNoTracking().ToListAsync())
            .Should().NotContain(r => r.Target.StartsWith("Orders"), "boşaltılmayan sipariş imha kaydına girmez");
    }

    /// <summary>
    /// Spec 2026-10-13 §9, ayar AÇIK: silinen asıl kayda ve kopyalarına (eski Id'yle kalmış geç sipariş) bağlı
    /// sipariş satırlarında takma ad ve yorum aynı kayıtta boşaltılır, <c>TextScrubbedAt</c> basılır. Kullanıcı adı,
    /// kod ve fiyat mali kayıt olarak kalır; sürüm (komutların beklenen sürümü) ilerlemez. Başka müşterinin ve başka
    /// lisansın satırı etkilenmez. Tekrarlanan silme ilk boşaltma anını korur.
    /// </summary>
    [Fact]
    public async Task Ayar_acikken_asil_kayit_ve_kopyalarinin_siparis_metni_bosaltilir()
    {
        using var db = NewDb();
        var seed = SeedPurgeTarget(db);
        await db.SaveChangesAsync();

        var (service, _) = Build(db, scrubOrderText: true);
        await service.PurgeAsync(seed.ShopperId, default);

        var orders = await db.Orders.AsNoTracking().ToDictionaryAsync(o => o.Id);
        foreach (var id in new[] { seed.OnCanonical, seed.OnCopy, seed.OnCopyOfCopy })
        {
            var o = orders[id];
            o.DisplayName.Should().BeNull();
            o.MessageText.Should().BeEmpty();
            o.TextScrubbedAt.Should().NotBeNull();
            o.Username.Should().Be("ornek_m");
            o.Code.Should().Be("A1");
            o.Price.Should().Be(150m);
            o.SyncVersion.Should().Be(7, "metin birim değil; komutların beklenen sürümü ilerlemez");
        }
        foreach (var id in new[] { seed.OtherCustomer, seed.OtherLicense })
        {
            orders[id].DisplayName.Should().Be("Takma ad");
            orders[id].MessageText.Should().Be("A1 alırım");
            orders[id].TextScrubbedAt.Should().BeNull();
        }
        // KVKK Ö-13: boşaltma silmenin imha kaydına lisansıyla ve sayısıyla girer (asıl kayıt + iki kopya).
        var record = (await db.DataDestructionRecords.AsNoTracking().ToListAsync()).Should()
            .ContainSingle(r => r.Target == "Orders.DisplayName+MessageText").Subject;
        (record.LicenseId, record.RowCount, record.Action, record.SubjectId).Should().Be(
            ((Guid?)orders[seed.OnCanonical].LicenseId, 3, DataDestruction.Actions.Nulled, (Guid?)seed.ShopperId));

        var firstScrub = orders[seed.OnCanonical].TextScrubbedAt;
        await service.PurgeAsync(seed.ShopperId, default);
        (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == seed.OnCanonical))
            .TextScrubbedAt.Should().Be(firstScrub, "tekrarlanan silme ilk boşaltma anını korur");
    }

    private sealed record PurgeTarget(
        Guid ShopperId, Guid OnCanonical, Guid OnCopy, Guid OnCopyOfCopy, Guid OtherCustomer, Guid OtherLicense);

    /// <summary>Bağlı asıl kayıt, iki halkalı kopya zinciri ve her birinde bir sipariş; ayrıca başka müşterinin ve
    /// başka lisansın (aynı hex'le) siparişi.</summary>
    private static PurgeTarget SeedPurgeTarget(LicenseDbContext db)
    {
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);
        var otherLicense = SeedLicense(db);
        var canonicalId = Guid.NewGuid();
        var copyId = Guid.NewGuid();
        var copyOfCopyId = Guid.NewGuid();
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id,
            Platform = "instagram", Username = "ornek_m", WpfCustomerId = canonicalId, JoinedAt = DateTimeOffset.UtcNow,
        });
        db.WpfCustomerProjections.AddRange(
            new WpfCustomerProjection
            {
                Id = canonicalId, LicenseId = license.Id, Platform = "instagram", Username = "ornek_m",
                DisplayName = "Takma ad", UpdatedAt = DateTimeOffset.UtcNow,
            },
            new WpfCustomerProjection
            {
                Id = copyId, LicenseId = license.Id, Platform = "instagram", Username = "ornek_eski",
                MergedIntoId = canonicalId, UpdatedAt = DateTimeOffset.UtcNow,
            },
            new WpfCustomerProjection
            {
                Id = copyOfCopyId, LicenseId = license.Id, Platform = "instagram", Username = "ornek_daha_eski",
                MergedIntoId = copyId, UpdatedAt = DateTimeOffset.UtcNow,
            });

        Order OrderOf(License l, string customerHex)
        {
            var order = new Order
            {
                Id = Guid.NewGuid(), LicenseId = l.Id, CustomerId = customerHex, Platform = "instagram",
                Username = "ornek_m", DisplayName = "Takma ad", MessageText = "A1 alırım", Code = "A1",
                Price = 150m, AddedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, SyncVersion = 7,
            };
            db.Orders.Add(order);
            return order;
        }

        return new PurgeTarget(
            shopper.Id,
            OrderOf(license, canonicalId.ToString("N")).Id,
            OrderOf(license, copyId.ToString("N")).Id,
            OrderOf(license, copyOfCopyId.ToString("N")).Id,
            OrderOf(license, Guid.NewGuid().ToString("N")).Id,
            OrderOf(otherLicense, canonicalId.ToString("N")).Id);
    }

    /// <summary>
    /// A2: A1'de WpfCustomerProjection'a eklenen yeni kişisel alanlar (City,
    /// District, Email, DisplayName, TcknProtected, consent'ler) de KVKK
    /// silmesinde boşalmalı — eski kod yalnız FullName/Phone/Address'i elle
    /// temizliyordu. Notes ve kara liste alanları politika gereği (bkz.
    /// <see cref="WpfCustomerProjection.ScrubPersonal"/>) KALMALI.
    /// </summary>
    [Fact]
    public async Task Yayinci_kopyasinin_yeni_kisisel_alanlarini_da_temizler_notu_ve_kara_listeyi_korur()
    {
        using var db = NewDb();
        var shopper = SeedShopper(
            db, "+9055" + Random.Shared.Next(10_000_000, 99_999_999));
        var license = SeedLicense(db);
        var projectionId = Guid.NewGuid();
        var blacklistedAt = DateTimeOffset.UtcNow.AddDays(-20);

        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            LicenseId = license.Id,
            Platform = "youtube",
            Username = "ornek_m2",
            WpfCustomerId = projectionId,
            JoinedAt = DateTimeOffset.UtcNow,
        });
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = projectionId,
            LicenseId = license.Id,
            Platform = "youtube",
            Username = "ornek_m2",
            FullName = "Örnek Müşteri",
            DisplayName = "ornek.m",
            Phone = "+9055" + Random.Shared.Next(10_000_000, 99_999_999),
            Email = "ayse2@example.com",
            TcknProtected = "sifreli-x",
            Address = "Örnek Mah.",
            City = "İstanbul",
            District = "Kadıköy",
            SmsConsent = true,
            WhatsAppConsent = true,
            Notes = "VIP müşteri, kargo notu: kapıcıya bırak",
            IsBlacklisted = true,
            BlacklistReason = "Sahte dekont denemesi",
            BlacklistedAt = blacklistedAt,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-20),
        });
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        var result = await service.PurgeAsync(shopper.Id, default);

        var projection = await db.WpfCustomerProjections.FirstAsync(c => c.Id == projectionId);
        projection.FullName.Should().BeNull();
        projection.DisplayName.Should().BeNull();
        projection.Phone.Should().BeNull();
        projection.Email.Should().BeNull();
        projection.TcknProtected.Should().BeNull();
        projection.Address.Should().BeNull();
        projection.City.Should().BeNull();
        projection.District.Should().BeNull();
        projection.SmsConsent.Should().BeFalse();
        projection.WhatsAppConsent.Should().BeFalse();

        // Politika gereği kalanlar: işletme notu + kara liste (sahtekârlık
        // koruması — silme talebi kara listeden çıkmanın yolu olmamalı).
        projection.Notes.Should().Be("VIP müşteri, kargo notu: kapıcıya bırak");
        projection.IsBlacklisted.Should().BeTrue();
        projection.BlacklistReason.Should().Be("Sahte dekont denemesi");
        projection.BlacklistedAt.Should().Be(blacklistedAt);

        projection.PurgedAt.Should().NotBeNull();
        result!.ProjectionsScrubbed.Should().Be(1);
    }

    /// <summary>
    /// MarkPurged <c>PurgedAt ??= now</c> kullanır: tarih adli kayıt, İLK
    /// silme tarihini korumalı. ShopperPurgeService'in projeksiyon sorgusu
    /// (3. adım) PurgedAt'a göre FİLTRELEMİYOR — bağlı link hâlâ duruyorsa
    /// zaten-purge'lenmiş bir satır da yeniden işleme girer.
    ///
    /// <para><b>Not:</b> AYNI shopper için <c>PurgeAsync</c>'i art arda iki kez
    /// çağırmak bu senaryoyu SINAMAZ — 4. adım o shopper'ın
    /// <see cref="ShopperBroadcasterLink"/> satırını siliyor, dolayısıyla
    /// ikinci çağrıda link kalmadığı için projeksiyon kapsama hiç girmiyor
    /// (doğrulandı: bu test önce iki art arda çağrıyla yazılmıştı ve ESKİ —
    /// hatalı — kodla da yanlışlıkla geçiyordu). Bunun yerine satır burada
    /// DAHA ÖNCEDEN purge'lenmiş olarak seed ediliyor; gerçek sistemde bunun
    /// kaynağı örn. aynı projeksiyona bağlı BAŞKA bir shopper'ın daha önceki
    /// purge'u olabilir.</para>
    /// </summary>
    [Fact]
    public async Task Daha_once_purge_edilmis_projeksiyonun_PurgedAt_tarihi_degismez()
    {
        using var db = NewDb();
        var shopper = SeedShopper(
            db, "+9055" + Random.Shared.Next(10_000_000, 99_999_999));
        var license = SeedLicense(db);
        var projectionId = Guid.NewGuid();
        var firstPurge = DateTimeOffset.UtcNow.AddDays(-30);

        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            LicenseId = license.Id,
            Platform = "youtube",
            Username = "ornek_m3",
            WpfCustomerId = projectionId,
            JoinedAt = DateTimeOffset.UtcNow,
        });
        // Zaten temizlenmiş durumda seed ediliyor: kişisel alanlar boş,
        // PurgedAt 30 gün önceye damgalı.
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = projectionId,
            LicenseId = license.Id,
            Platform = "youtube",
            Username = "ornek_m3",
            FullName = null,
            Phone = null,
            Address = null,
            PurgedAt = firstPurge,
            UpdatedAt = firstPurge,
        });
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        await service.PurgeAsync(shopper.Id, default);

        var projection = await db.WpfCustomerProjections.FirstAsync(c => c.Id == projectionId);
        projection.PurgedAt.Should().Be(firstPurge,
            "tarih adli kayıt; servis MarkPurged üzerinden çağırdığı için İLK silme tarihini korumalı — üzerine yazmamalı");
        projection.UpdatedAt.Should().BeAfter(firstPurge,
            "senkron imleci (UpdatedAt) yine de ilerlemeli");
    }

    /// <summary>
    /// Gölge banka eşleştirmesinin izi: "bu IBAN bu kişinin" hafıza satırı silinir; müşteriyi öneren, ona bağlanan ya da
    /// kullanıcı adı anahtarını çelişki kanıtında taşıyan eşleşmelerin kanıt metni boşaltılır. Eşleşme satırı ölçüm
    /// kaydıdır, kalır. Başka müşterinin hafızası ve kanıtı dokunulmaz kalır.
    /// </summary>
    [Fact]
    public async Task Golge_eslestirmede_iban_hafizasini_siler_ve_kaniti_bosaltir()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db, $"+9055{Random.Shared.Next(10000000, 99999999)}");
        var license = SeedLicense(db);
        var purgedId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var stale = DateTimeOffset.UtcNow.AddDays(-3);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "instagram", Username = "ornek_m",
            WpfCustomerId = purgedId, JoinedAt = DateTimeOffset.UtcNow,
        });
        db.WpfCustomerProjections.AddRange(
            new WpfCustomerProjection { Id = purgedId, LicenseId = license.Id, Platform = "instagram", Username = "ornek_m", UpdatedAt = stale },
            new WpfCustomerProjection { Id = otherId, LicenseId = license.Id, Platform = "instagram", Username = "mehmet_k", UpdatedAt = stale });
        CustomerIbanMemory Memory(Guid customer) => new()
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = customer, IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
            IbanMasked = "TR..", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = stale,
        };
        PaymentMatch Match(string evidence, Guid? proposed = null, Guid? actual = null) => new()
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BankTransactionId = Guid.NewGuid(), ProposedWpfCustomerId = proposed,
            ActualWpfCustomerId = actual, Evidence = evidence, Status = PaymentMatchStatus.Proposed, CreatedAt = stale, UpdatedAt = stale,
        };
        var purgedKey = BankTextNormalizer.UsernameKey("ornek_m");
        var proposedToPurged = Match($"username={purgedKey}", proposed: purgedId);
        var linkedToPurged = Match("no-signal", actual: purgedId);
        var conflictNamingPurged = Match($"conflict:username={purgedKey},iban-memory");
        var otherCustomers = Match($"username={BankTextNormalizer.UsernameKey("mehmet_k")}", proposed: otherId);
        var otherMemory = Memory(otherId);
        db.CustomerIbanMemories.AddRange(Memory(purgedId), otherMemory);
        db.PaymentMatches.AddRange(proposedToPurged, linkedToPurged, conflictNamingPurged, otherCustomers);
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        var result = await service.PurgeAsync(shopper.Id, default);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).Id.Should().Be(otherMemory.Id);
        var matches = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        matches.Should().HaveCount(4, "eşleşme satırları ölçüm kaydıdır, silinmez");
        foreach (var scrubbed in new[] { proposedToPurged, linkedToPurged, conflictNamingPurged })
        {
            matches[scrubbed.Id].Evidence.Should().BeNull();
            matches[scrubbed.Id].UpdatedAt.Should().BeAfter(stale, "her yazan eşzamanlılık jetonunu ilerletir");
        }
        matches[otherCustomers.Id].Evidence.Should().Be(otherCustomers.Evidence);
        matches[otherCustomers.Id].UpdatedAt.Should().Be(stale);
        result!.DependentRowsDeleted.Should().Be(2, "shopper bağı + IBAN hafızası");
    }

    [Fact]
    public async Task Bagli_satirlari_siler()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);

        db.ShopperPushDevices.Add(new ShopperPushDevice
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            DeviceId = "device-1",
            Platform = "android",
            PushToken = "token-1",
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        db.ShopperRefreshTokens.Add(new ShopperRefreshToken
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            TokenHash = "hash-1",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(90),
        });
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            LicenseId = license.Id,
            Platform = "instagram",
            Username = "ornek_m",
            JoinedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        var result = await service.PurgeAsync(shopper.Id, default);

        db.ShopperPushDevices.Should().BeEmpty();
        db.ShopperRefreshTokens.Should().BeEmpty();
        db.ShopperBroadcasterLinks.Should().BeEmpty();
        result!.DependentRowsDeleted.Should().Be(3);
    }

    /// <summary>
    /// Denetim satırı mali izin parçası olduğu için silinmiyor; istemci parmak
    /// izi ve dekontun okunan tam metni (<c>ParserRawText</c>: gönderen adı,
    /// IBAN'ların açık hâli, referans, varsa TCKN) gidiyor. Metin kalsaydı
    /// ödemedeki ad ve IBAN silinip kaynakları süresiz dururdu (KVKK K22).
    /// </summary>
    [Fact]
    public async Task Odeme_denetiminde_parmak_izini_ve_dekont_tam_metnini_siler_satiri_birakir()
    {
        using var db = NewDb();
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);
        var paymentId = Guid.NewGuid();

        db.PaymentSubmissionAudits.Add(new PaymentSubmissionAudit
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            PaymentId = paymentId,
            LicenseId = license.Id,
            IpAddress = "203.0.113.7",
            UserAgent = "OrderDeck/1.0 Android",
            FraudFlags = "",
            ParserConfidence = "High",
            ParserRawText = $"dekont-metni-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        // 90 günlük işin (SecurityDataRetentionJob) parmak izini çoktan boşalttığı satır: o imha kaydı yapılmamış işi saymaz.
        // Metni hâlâ dolu (metnin süresi ayrı): metin kaydında sayılır.
        db.PaymentSubmissionAudits.Add(new PaymentSubmissionAudit
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            PaymentId = Guid.NewGuid(),
            LicenseId = license.Id,
            IpAddress = "",
            UserAgent = "",
            FraudFlags = "",
            ParserConfidence = "High",
            ParserRawText = $"dekont-metni-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-120),
        });
        // Reddedilen deneme: metin hiç yazılmadı (ShopperPaymentSubmissionService yalnız başarıda yazar). Metin kaydı saymaz.
        db.PaymentSubmissionAudits.Add(new PaymentSubmissionAudit
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            PaymentId = null,
            LicenseId = license.Id,
            Outcome = "invalid-pdf",
            IpAddress = "203.0.113.8",
            UserAgent = "OrderDeck/1.0 Android",
            FraudFlags = "",
            ParserConfidence = "",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        await service.PurgeAsync(shopper.Id, default);

        var audits = await db.PaymentSubmissionAudits.AsNoTracking().Where(a => a.ShopperId == shopper.Id).ToListAsync();
        audits.Should().HaveCount(3, "satırlar mali iz olarak kalır");
        audits.Should().OnlyContain(a => a.IpAddress == "" && a.UserAgent == "" && a.ParserRawText == null);
        audits.Should().ContainSingle(a => a.PaymentId == paymentId);
        var records = await db.DataDestructionRecords.AsNoTracking().ToListAsync();
        var fingerprint = records.Should().ContainSingle(r => r.Target == "PaymentSubmissionAudits.IpAddress+UserAgent").Subject;
        (fingerprint.LicenseId, fingerprint.RowCount, fingerprint.Action).Should().Be(
            ((Guid?)license.Id, 2, DataDestruction.Actions.Nulled), "yalnız parmak izi dolu satır sayılır");
        var rawText = records.Should().ContainSingle(r => r.Target == "PaymentSubmissionAudits.ParserRawText").Subject;
        (rawText.LicenseId, rawText.RowCount, rawText.Action, rawText.Trigger).Should().Be(
            ((Guid?)license.Id, 2, DataDestruction.Actions.Nulled, DataDestruction.Triggers.ShopperPurge),
            "yalnız metni dolu satır sayılır");
        rawText.SubjectId.Should().Be(shopper.Id);
    }

    [Fact]
    public async Task Tekrar_purge_yalniz_stabil_link_kapsamini_temizler()
    {
        using var db = NewDb();
        var shopper = SeedShopper(
            db, "+9055" + Random.Shared.Next(10_000_000, 99_999_999));
        var linkedLicense = SeedLicense(db);
        var unrelatedLicense = SeedLicense(db);
        var linkedProjection = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(),
            LicenseId = linkedLicense.Id,
            Platform = "youtube",
            Username = "linked-shopper",
            FullName = "Silinecek kişi",
            Phone = shopper.Phone,
            Address = "Silinecek adres",
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.WpfCustomerProjections.Add(linkedProjection);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            LicenseId = linkedLicense.Id,
            Platform = linkedProjection.Platform,
            Username = linkedProjection.Username,
            WpfCustomerId = linkedProjection.Id,
            JoinedAt = DateTimeOffset.UtcNow,
        });

        var unrelated = new[]
        {
            new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = unrelatedLicense.Id,
                Platform = "youtube", Username = "same-phone",
                FullName = "Aynı telefonlu ilgisiz kişi", Phone = shopper.Phone,
                Address = "İlgisiz adres", UpdatedAt = DateTimeOffset.UtcNow,
            },
            new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = unrelatedLicense.Id,
                Platform = "youtube", Username = "empty-phone",
                FullName = "Boş telefonlu ilgisiz kişi", Phone = "",
                Address = "İlgisiz adres", UpdatedAt = DateTimeOffset.UtcNow,
            },
            new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = unrelatedLicense.Id,
                Platform = "youtube", Username = "null-phone",
                FullName = "Null telefonlu ilgisiz kişi", Phone = null,
                Address = "İlgisiz adres", UpdatedAt = DateTimeOffset.UtcNow,
            },
        };
        var expectedUnrelated = unrelated.ToDictionary(
            row => row.Id, row => (row.FullName, row.Address));
        db.WpfCustomerProjections.AddRange(unrelated);
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        await service.PurgeAsync(shopper.Id, default);
        await service.PurgeAsync(shopper.Id, default);

        (await db.WpfCustomerProjections.FindAsync(linkedProjection.Id))!
            .PurgedAt.Should().NotBeNull();
        foreach (var row in unrelated)
        {
            var stored = await db.WpfCustomerProjections.FindAsync(row.Id);
            stored!.FullName.Should().Be(expectedUnrelated[row.Id].FullName);
            stored.Address.Should().Be(expectedUnrelated[row.Id].Address);
            stored.PurgedAt.Should().BeNull();
        }
    }

    [Fact]
    public async Task Kanitsiz_pending_link_projeksiyonu_purge_kapsamina_almaz()
    {
        using var db = NewDb();
        var shopper = SeedShopper(
            db, "+9055" + Random.Shared.Next(10_000_000, 99_999_999));
        var license = SeedLicense(db);
        var projectionPhone =
            "+9054" + Random.Shared.Next(10_000_000, 99_999_999);
        var projection = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            Platform = "youtube",
            Username = "public-username",
            FullName = "Başka kişi",
            Phone = projectionPhone,
            Address = "Başka kişinin adresi",
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.WpfCustomerProjections.Add(projection);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            LicenseId = license.Id,
            Platform = projection.Platform,
            Username = projection.Username,
            WpfCustomerId = null,
            JoinedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (service, _) = Build(db);
        await service.PurgeAsync(shopper.Id, default);

        var stored = await db.WpfCustomerProjections.FindAsync(projection.Id);
        stored!.FullName.Should().Be("Başka kişi");
        stored.Phone.Should().Be(projectionPhone);
        stored.Address.Should().Be("Başka kişinin adresi");
        stored.PurgedAt.Should().BeNull();
    }

    [Fact]
    public async Task Bilinmeyen_shopper_icin_null_doner()
    {
        using var db = NewDb();
        var (service, _) = Build(db);

        (await service.PurgeAsync(Guid.NewGuid(), default)).Should().BeNull();
    }

    /// <summary>Silinen kişiye bağlı shopper bağı + projeksiyon; banka satırları için yardımcı.</summary>
    private static (Shopper Shopper, License License, Guid PurgedId) SeedLinkedShopper(LicenseDbContext db,
        string username = "ornek_m")
    {
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);
        var purgedId = Guid.NewGuid();
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "instagram", Username = username,
            WpfCustomerId = purgedId, JoinedAt = DateTimeOffset.UtcNow,
        });
        db.WpfCustomerProjections.Add(new WpfCustomerProjection { Id = purgedId, LicenseId = license.Id, Platform = "instagram",
            Username = username, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-3) });
        return (shopper, license, purgedId);
    }

    private static BankTransaction BankTx(License license, string? ibanHash = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = license.Id, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 6,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 250m, Currency = "TL",
        OccurredAt = DateTimeOffset.UtcNow.AddDays(-2), FetchedAt = DateTimeOffset.UtcNow.AddDays(-2),
        Description = "HAVALE ornek_m", CounterpartyName = "Ad Soyad", RawJson = """{"Aciklama":"HAVALE ornek_m"}""",
        CounterpartyIbanHash = ibanHash, CounterpartyIbanMasked = ibanHash is null ? null : "TR12…345",
    };

    /// <summary>Kanıt BİLEREK kullanıcı adı anahtarı taşımaz: "username=…" işaretiyle eşleşen satır kimlikten bağımsız
    /// boşaltılırdı ve başka müşterinin satırına dokunulmadığı sınanamazdı.</summary>
    private static PaymentMatch BankMatch(BankTransaction tx, PaymentMatchStatus status, Guid? proposed, Guid? actual) => new()
    {
        Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, ProposedWpfCustomerId = proposed,
        ActualWpfCustomerId = actual, Status = status, Layer = PaymentMatchLayer.IbanMemory, Confidence = 0.9m,
        Evidence = "iban-memory", DecidedAt = actual is null ? null : DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow.AddDays(-2), UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2),
    };

    [Fact]
    public async Task Kisiye_bagli_hareketlerin_metni_silinir_eslesme_kimlikleri_bosaltilir_olcum_sonucu_kalir()
    {
        // KVKK K-7: silme talebi banka verisinde de uygulanır; satırlar ölçüm kaydı olarak kalır.
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        var otherId = Guid.NewGuid();
        var confirmedTx = BankTx(license); var proposedTx = BankTx(license); var manualTx = BankTx(license); var otherTx = BankTx(license);
        var confirmed = BankMatch(confirmedTx, PaymentMatchStatus.ConfirmedByHuman, purgedId, purgedId);
        confirmed.IbanConfirmedAt = confirmedTx.OccurredAt;
        var proposed = BankMatch(proposedTx, PaymentMatchStatus.Proposed, purgedId, null);
        var manualOther = BankMatch(manualTx, PaymentMatchStatus.ManualOnly, purgedId, otherId);
        var other = BankMatch(otherTx, PaymentMatchStatus.ConfirmedByHuman, otherId, otherId);
        db.BankTransactions.AddRange(confirmedTx, proposedTx, manualTx, otherTx);
        db.PaymentMatches.AddRange(confirmed, proposed, manualOther, other);
        await db.SaveChangesAsync();

        var result = await Build(db).Service.PurgeAsync(shopper.Id, default);

        result!.BankTransactionsScrubbed.Should().Be(3);
        foreach (var id in new[] { confirmedTx.Id, proposedTx.Id, manualTx.Id })
        {
            var t = await db.BankTransactions.AsNoTracking().SingleAsync(x => x.Id == id);
            t.Description.Should().BeNull(); t.CounterpartyName.Should().BeNull(); t.RawJson.Should().BeNull();
            t.DescriptionPurgedAt.Should().NotBeNull();
            t.Amount.Should().Be(250m, "tutar ve tarih kalır");
        }
        var matches = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        matches[confirmed.Id].ProposedWpfCustomerId.Should().BeNull();
        matches[confirmed.Id].ActualWpfCustomerId.Should().BeNull();
        matches[confirmed.Id].Evidence.Should().BeNull();
        matches[confirmed.Id].IbanConfirmedAt.Should().BeNull("doğruladığı IBAN bağı da kişiyle birlikte silindi");
        matches[confirmed.Id].Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman, "ölçüm sonucu durumdan okunur");
        matches[confirmed.Id].Layer.Should().Be(PaymentMatchLayer.IbanMemory, "katman isabeti ölçümde kalır");
        matches[proposed.Id].Status.Should().Be(PaymentMatchStatus.NoProposal);
        matches[proposed.Id].ProposedWpfCustomerId.Should().BeNull();
        matches[proposed.Id].Layer.Should().Be(PaymentMatchLayer.None);
        matches[manualOther.Id].Status.Should().Be(PaymentMatchStatus.Contradicted, "öneri silinse de çelişki sayılmaya devam eder");
        matches[manualOther.Id].ProposedWpfCustomerId.Should().BeNull();
        matches[manualOther.Id].ActualWpfCustomerId.Should().Be(otherId, "başka müşterinin kararı kalır");
        matches[other.Id].Evidence.Should().Be("iban-memory");
        matches[other.Id].UpdatedAt.Should().Be(other.UpdatedAt, "başka müşterinin satırına yazılmaz");
        (await db.BankTransactions.AsNoTracking().SingleAsync(x => x.Id == otherTx.Id)).Description.Should().Be("HAVALE ornek_m");
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == license.Id).ToListAsync();
        records.Should().Contain(r => r.Target == "BankTransactions.Description+CounterpartyName+RawJson" && r.RowCount == 3
            && r.Trigger == DataDestruction.Triggers.ShopperPurge && r.SubjectId == shopper.Id);
        records.Should().Contain(r => r.Target == "PaymentMatches.WpfCustomerId+Evidence" && r.RowCount == 3
            && r.Action == DataDestruction.Actions.Nulled);
    }

    [Fact]
    public async Task Kanitinda_kullanici_adi_gecen_baska_musterinin_hareketinin_metni_de_silinir()
    {
        // KVKK K-7: kanıtın kaynağı hareketin açıklamasıdır ve silinen kişinin kullanıcı adını taşır. Yalnız kanıt boşaltılsaydı
        // açıklama, satır başka müşteriye bağlı olduğu için 180 güne kadar kalırdı.
        using var db = NewDb();
        var (shopper, license, _) = SeedLinkedShopper(db);
        var otherId = Guid.NewGuid();
        var namedTx = BankTx(license);
        var named = BankMatch(namedTx, PaymentMatchStatus.ManualOnly, null, otherId);
        named.Evidence = $"conflict:username={BankTextNormalizer.UsernameKey("ornek_m")},iban-memory";
        db.BankTransactions.Add(namedTx);
        db.PaymentMatches.Add(named);
        await db.SaveChangesAsync();

        var result = await Build(db).Service.PurgeAsync(shopper.Id, default);

        result!.BankTransactionsScrubbed.Should().Be(1);
        var t = await db.BankTransactions.AsNoTracking().SingleAsync(x => x.Id == namedTx.Id);
        (t.Description, t.CounterpartyName, t.RawJson).Should().Be(((string?)null, (string?)null, (string?)null));
        t.Amount.Should().Be(250m, "tutar ve tarih kalır");
        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == named.Id);
        m.Evidence.Should().BeNull();
        m.ActualWpfCustomerId.Should().Be(otherId, "başka müşterinin kararı kalır");
        m.Status.Should().Be(PaymentMatchStatus.ManualOnly);
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == license.Id).ToListAsync();
        records.Should().Contain(r => r.Target == "PaymentMatches.Evidence" && r.RowCount == 1,
            "kimliği silinmeyen satırda yalnız kanıt boşaldı; kayıt fazlasını söylemez");
        records.Should().NotContain(r => r.Target == "PaymentMatches.WpfCustomerId+Evidence");
    }

    [Fact]
    public async Task Kanitta_kullanici_adi_anahtari_tam_aranir_onu_onek_olarak_tasiyan_baska_anahtara_dokunulmaz()
    {
        // Silinen kişinin anahtarı "ornek", başka müşterininki "ornekm": "username=ornek" işareti "username=ornekm"in önekidir.
        // Alt dize araması o müşterinin satırlarını named sayar; hareketlerinin açıklaması, gönderen adı ve ham kaydı geri
        // dönüşsüz silinir, imha kaydında da silinen kişiye yazılırdı. Kanıt biçimleri (PaymentMatcher) anahtarı tam taşır:
        // ardından son, ';' ya da ',' gelir. Üç biçimin üçü de tam anahtarla yine bulunur.
        using var db = NewDb();
        var (shopper, license, _) = SeedLinkedShopper(db, username: "ornek");
        var otherId = Guid.NewGuid();
        var purgedKey = BankTextNormalizer.UsernameKey("ornek");
        var otherKey = BankTextNormalizer.UsernameKey("ornek_m");
        otherKey.Should().StartWith(purgedKey, "sınanan durum: silinen anahtar başkasınınkinin öneki");
        // İzlenen varlıkları silme değiştirir: beklenen değerler kayıttan önce kopyalanır.
        var rows = new List<(Guid TxId, Guid MatchId, string Evidence, Guid? Proposed, DateTimeOffset UpdatedAt, bool NamesPurged)>();
        foreach (var key in new[] { otherKey, purgedKey })
        {
            foreach (var evidence in new[] { $"username={key}", $"username={key};iban-memory", $"conflict:username={key},iban-memory" })
            {
                var tx = BankTx(license);
                var conflict = evidence.StartsWith("conflict:", StringComparison.Ordinal);
                var match = BankMatch(tx, conflict ? PaymentMatchStatus.NoProposal : PaymentMatchStatus.Proposed,
                    conflict ? null : otherId, null);
                match.Evidence = evidence;
                db.BankTransactions.Add(tx);
                db.PaymentMatches.Add(match);
                rows.Add((tx.Id, match.Id, evidence, match.ProposedWpfCustomerId, match.UpdatedAt, key == purgedKey));
            }
        }
        await db.SaveChangesAsync();

        var result = await Build(db).Service.PurgeAsync(shopper.Id, default);

        foreach (var row in rows)
        {
            var storedTx = await db.BankTransactions.AsNoTracking().SingleAsync(x => x.Id == row.TxId);
            var storedMatch = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.MatchId);
            storedMatch.ProposedWpfCustomerId.Should().Be(row.Proposed, "başka müşterinin kimliği kalır ({0})", row.Evidence);
            if (row.NamesPurged)
            {
                storedTx.Description.Should().BeNull(row.Evidence);
                storedMatch.Evidence.Should().BeNull(row.Evidence);
            }
            else
            {
                (storedTx.Description, storedTx.CounterpartyName, storedTx.RawJson).Should()
                    .Be(("HAVALE ornek_m", "Ad Soyad", """{"Aciklama":"HAVALE ornek_m"}"""), row.Evidence);
                storedMatch.Evidence.Should().Be(row.Evidence);
                storedMatch.UpdatedAt.Should().Be(row.UpdatedAt, "başka müşterinin satırına yazılmaz ({0})", row.Evidence);
            }
        }
        result!.BankTransactionsScrubbed.Should().Be(3);
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == license.Id).ToListAsync();
        records.Should().ContainSingle(r => r.Target == "PaymentMatches.Evidence").Which.RowCount
            .Should().Be(3, "başka müşterinin satırı silinen kişinin kaydına sayılmaz");
        records.Should().ContainSingle(r => r.Target == "BankTransactions.Description+CounterpartyName+RawJson").Which.RowCount
            .Should().Be(3);
    }

    [Fact]
    public async Task Banka_verisi_olmayan_silme_de_ShopperId_ile_imha_kaydi_yazar()
    {
        // KVKK Ö-12/Ö-13: veritabanı dışındaki saatlik özet yalnız imha kaydından beslenir; banka verisi olmayan kişinin silmesi
        // de geri yüklemeden sonra yeniden uygulanabilmeli.
        using var db = NewDb();
        var shopper = SeedShopper(db);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(shopper.Id, default);

        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.SubjectId == shopper.Id).ToListAsync())
            .Should().Contain(r => r.Target == "Shoppers.FullName+Phone+Address+Email+TcProtected" && r.RowCount == 1
                && r.Trigger == DataDestruction.Triggers.ShopperPurge);
    }

    [Fact]
    public async Task Silinen_iban_hafizasinin_ozetinden_gelen_diger_hareketler_de_temizlenir()
    {
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = purgedId,
            IbanHash = hash, IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow });
        var fromIban = BankTx(license, hash);
        var unrelated = BankTx(license, $"{Guid.NewGuid():N}{Guid.NewGuid():N}");
        db.BankTransactions.AddRange(fromIban, unrelated);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(shopper.Id, default);

        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == fromIban.Id)).Description.Should().BeNull();
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == fromIban.Id)).CounterpartyIbanHash
            .Should().Be(hash, "tanıma kodu kalır — avukat kararı (plan karar 6)");
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == unrelated.Id)).Description.Should().Be("HAVALE ornek_m");
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Ayni_lisanstaki_iki_bagin_kimlikleri_ayni_satirdan_birlikte_silinir()
    {
        // Kişinin aynı lisansta iki bağı olabilir (Instagram ve TikTok hesabı). Öneri birine, elle karar öbürüne verilmişse satır
        // iki kimliği de taşır: ikisi de silinir, sonuç (öneriden farklı müşteriye elle karar = çelişki) kalır. Satır imha
        // kaydında bir kez sayılır.
        using var db = NewDb();
        var (shopper, license, instagramId) = SeedLinkedShopper(db);
        var tiktokId = Guid.NewGuid();
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "tiktok", Username = "ornek_t",
            WpfCustomerId = tiktokId, JoinedAt = DateTimeOffset.UtcNow,
        });
        db.WpfCustomerProjections.Add(new WpfCustomerProjection { Id = tiktokId, LicenseId = license.Id, Platform = "tiktok",
            Username = "ornek_t", UpdatedAt = DateTimeOffset.UtcNow.AddDays(-3) });
        var tx = BankTx(license);
        var both = BankMatch(tx, PaymentMatchStatus.ManualOnly, instagramId, tiktokId);
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(both);
        await db.SaveChangesAsync();

        var result = await Build(db).Service.PurgeAsync(shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == both.Id);
        (m.ProposedWpfCustomerId, m.ActualWpfCustomerId).Should().Be(((Guid?)null, (Guid?)null));
        m.Status.Should().Be(PaymentMatchStatus.Contradicted);
        result!.BankTransactionsScrubbed.Should().Be(1);
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == "PaymentMatches.WpfCustomerId+Evidence").ToListAsync())
            .Should().ContainSingle().Which.RowCount.Should().Be(1);
    }

    [Fact]
    public async Task Metni_zaten_silinmis_hareket_sayilmaz_eslesmenin_kimligi_yine_silinir()
    {
        // 30 günlük saklama kuralı açıklamayı, adı ve ham kaydı çoktan silmiş olabilir: o hareket "silindi" diye sayılmaz,
        // imha kaydı yapılmamış işi söylemez. Eşleşme satırındaki kimlik ise yine silinir.
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        var tx = BankTx(license);
        tx.Description = null; tx.CounterpartyName = null; tx.RawJson = null;
        tx.DescriptionPurgedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var match = BankMatch(tx, PaymentMatchStatus.ConfirmedByHuman, purgedId, purgedId);
        match.Evidence = null;
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(match);
        await db.SaveChangesAsync();

        var result = await Build(db).Service.PurgeAsync(shopper.Id, default);

        result!.BankTransactionsScrubbed.Should().Be(0);
        (await db.BankTransactions.AsNoTracking().SingleAsync(x => x.Id == tx.Id)).DescriptionPurgedAt
            .Should().Be(tx.DescriptionPurgedAt, "ilk silmenin anı kalır");
        var stored = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == match.Id);
        (stored.ProposedWpfCustomerId, stored.ActualWpfCustomerId).Should().Be(((Guid?)null, (Guid?)null));
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == license.Id).ToListAsync();
        records.Should().NotContain(r => r.Target.StartsWith("BankTransactions"));
        records.Should().Contain(r => r.Target == "PaymentMatches.WpfCustomerId+Evidence" && r.RowCount == 1);
    }

    [Fact]
    public async Task Imha_kayitlari_lisans_basina_yazilir_yapan_silmeyi_isleyen_yoneticidir()
    {
        // KVKK Ö-13 (Görev 9 kuralı): birden çok lisansa dokunan silmenin kaydı satırın lisansı başına yazılır; yönetici eyleminin
        // yapanı yöneticinin takma kimliğidir. IBAN hafızası bağlı satırlarla birlikte iki kez sayılmaz.
        using var db = NewDb();
        var (shopper, first, purgedId) = SeedLinkedShopper(db);
        var second = SeedLicense(db);
        SeedPayment(db, shopper, first, $"payments/{Guid.NewGuid():N}.pdf");
        SeedPayment(db, shopper, first, $"payments/{Guid.NewGuid():N}.pdf");
        SeedPayment(db, shopper, second, $"payments/{Guid.NewGuid():N}.pdf");
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = first.Id, WpfCustomerId = purgedId,
            IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval,
            CreatedAt = DateTimeOffset.UtcNow });
        db.ShopperRefreshTokens.Add(new ShopperRefreshToken { Id = Guid.NewGuid(), ShopperId = shopper.Id,
            TokenHash = $"h-{Guid.NewGuid():N}", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(90) });
        // S4 planı Karar 7 ve 8: yalnız müşteri kaydıyla bulunan banka ödemesi ve karar olayı da lisans başına kaydedilir.
        db.Payments.Add(BankPaymentOf(first.Id, purgedId));
        db.BankDecisionEvents.Add(EventOf(first.Id, BankDecisionActions.Evaluated, purgedId));
        await db.SaveChangesAsync();
        var actor = $"yonetici-{Guid.NewGuid():N}";
        var requestId = Guid.NewGuid();

        await Build(db).Service.PurgeAsync(shopper.Id, actor, requestId, default);

        var records = await db.DataDestructionRecords.AsNoTracking().ToListAsync();
        records.Should().OnlyContain(r => r.SubjectId == shopper.Id && r.Trigger == DataDestruction.Triggers.ShopperPurge
            && r.Actor == actor && r.Criterion == "silme talebi" && r.RequestId == requestId);
        int Count(string target, Guid? license) => records.Should()
            .ContainSingle(r => r.Target == target && r.LicenseId == license, $"{target} / {license}").Which.RowCount;
        Count("Payments.PersonalFields", first.Id).Should().Be(2);
        Count("Payments.PersonalFields", second.Id).Should().Be(1);
        Count("ShopperPaymentMedia", first.Id).Should().Be(2);
        Count("ShopperPaymentMedia", second.Id).Should().Be(1);
        Count("WpfCustomerProjections.PersonalFields", first.Id).Should().Be(1);
        Count("ShopperBroadcasterLinks", first.Id).Should().Be(1);
        Count("CustomerIbanMemories", first.Id).Should().Be(1);
        Count("ShopperRefreshTokens", null).Should().Be(1);
        Count("Shoppers.FullName+Phone+Address+Email+TcProtected", null).Should().Be(1);
        Count(ShopperPurgeService.PaymentCustomerTarget, first.Id).Should().Be(1);
        Count(BankSubjectScrub.DecisionEventCustomerTarget, first.Id).Should().Be(1);
        records.Should().HaveCount(11, "IBAN hafızası bağlı satırlarda ikinci kez sayılmaz, boş adım kayıt yazmaz");
    }

    /// <summary>"Evet"in yazdığı banka satırı (<c>Source = Bank</c>), <c>ShopperId</c>'si boş: yalnız müşteri kaydıyla
    /// (<c>WpfCustomerId</c>) bulunur. Ad alanı BİLEREK dolu: silme ona dokunmamalı (S4 planı Karar 8 (i)).</summary>
    private static Payment BankPaymentOf(Guid licenseId, Guid? wpfCustomerId)
    {
        var approvedAt = DateTimeOffset.UtcNow.AddDays(-1);
        return new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ShopperId = null, WpfCustomerId = wpfCustomerId, Amount = 250m,
            PayerName = $"ad-{Guid.NewGuid():N}", PaidAt = approvedAt.AddHours(-1), ReferansNo = $"bank:{Guid.NewGuid():N}:1",
            Status = PaymentStatus.Approved, ApprovedAt = approvedAt, Source = PaymentSource.Bank,
            ApprovalSource = PaymentApprovalSource.BankHuman, BankTransactionId = Guid.NewGuid(), CreatedAt = approvedAt,
            UpdatedAt = approvedAt,
        };
    }

    /// <summary>Karar olayı (yalnız eklenir); ayrıntı Id ve sürüm taşır, kişi alanı <paramref name="wpfCustomerId"/>.</summary>
    private static BankDecisionEvent EventOf(Guid licenseId, string action, Guid? wpfCustomerId) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1), TxId = Guid.NewGuid(),
        PaymentId = Guid.NewGuid(), ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel,
        Action = action, RuleVersion = 1, WpfCustomerId = wpfCustomerId,
        DetailsJson = action == BankDecisionActions.Evaluated ? """{"decision":"awaiting","proposed":true}""" : null,
    };

    [Fact]
    public async Task Tekrarlanan_silme_yapilmamis_isi_imha_kaydina_yazmaz()
    {
        // Aynı kişi ikinci kez silinirse (çift çağrı; sayfada iki POST'un ikisinin de talebi işlenmemiş okuması) Shopper satırı
        // ve ödemeleri yeniden bulunur (Payment.ShopperId bağı kalır). Kişisel alanı zaten boş satır sayılmaz: kalıcı kayıt
        // silmeyi iki kez yapılmış göstermesin (hareketlerin ve ödeme denetimlerinin kuralı). Hesabını uygulamadan silen kişinin
        // DeletedAt'i talep anında dolar (ShopperMeController.DeleteMe): ölçüt o değil, ilk silme yine kaydedilir.
        using var db = NewDb();
        var shopper = SeedShopper(db);
        shopper.DeletedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var license = SeedLicense(db);
        SeedPayment(db, shopper, license, $"payments/{Guid.NewGuid():N}.pdf");
        SeedPayment(db, shopper, license, $"payments/{Guid.NewGuid():N}.pdf");
        await db.SaveChangesAsync();
        var service = Build(db).Service;

        await service.PurgeAsync(shopper.Id, default);
        await service.PurgeAsync(shopper.Id, default);

        var records = await db.DataDestructionRecords.AsNoTracking().ToListAsync();
        records.Should().ContainSingle(r => r.Target == "Shoppers.FullName+Phone+Address+Email+TcProtected")
            .Which.RowCount.Should().Be(1);
        records.Should().ContainSingle(r => r.Target == "Payments.PersonalFields").Which.RowCount.Should().Be(2);
        records.Should().ContainSingle(r => r.Target == ShopperPurgeService.MediaTarget).Which.RowCount.Should().Be(2);
    }

    [Fact]
    public async Task Odemenin_musteri_bagi_silmede_bosalir_tekrar_silme_saymaz()
    {
        // Banka havalesi onayı S2a (spec 2026-10-10 §12): dekontun müşterisini (Payment.WpfCustomerId) göç bağdan yazar;
        // projeksiyon kullanıcı adını koruduğu için kalsaydı bağ kişiye çözülürdü. Silme onu adım 2'de boşaltır ve kişisel
        // alan sayar: başka kişisel alanı kalmamış dekont da (önceki silmenin boşalttığı, bağı göçün yazdığı) kaydedilir. Her
        // lisans kendi satırında; tekrarlanan silme yapılmamış işi saymaz.
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        var second = SeedLicense(db);
        var bondOnly = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, ShopperId = shopper.Id, WpfCustomerId = purgedId,
            ReferansNo = $"r-{Guid.NewGuid():N}", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Payments.Add(bondOnly);
        var receipt = SeedPayment(db, shopper, second, $"payments/{Guid.NewGuid():N}.pdf");
        receipt.WpfCustomerId = Guid.NewGuid();
        await db.SaveChangesAsync();
        var service = Build(db).Service;

        await service.PurgeAsync(shopper.Id, default);

        (await db.Payments.AsNoTracking().Where(p => p.ShopperId == shopper.Id).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(p => p.WpfCustomerId == null);
        List<DataDestructionRecord> PaymentRecords() => db.DataDestructionRecords.AsNoTracking()
            .Where(r => r.Target == "Payments.PersonalFields").ToList();
        var first = PaymentRecords();
        first.Should().ContainSingle(r => r.LicenseId == license.Id).Which.RowCount.Should().Be(1, "yalnız müşteri bağı dolu");
        first.Should().ContainSingle(r => r.LicenseId == second.Id).Which.RowCount.Should().Be(1);

        await service.PurgeAsync(shopper.Id, default);

        PaymentRecords().Should().HaveCount(2, "tekrarlanan silmede boşaltılacak alan kalmadı");
    }

    [Fact]
    public async Task Silme_banka_satirinin_musterisini_bosaltir_ShopperId_kalir()
    {
        // (koruma) Banka havalesi onayı S3b planı Karar 22: silmenin 2. adımı banka satırında da (Source = Bank; havaleye verilen
        // "Evet"in yazdığı ödeme, Karar 7) müşteriyi boşaltır, dekontla aynı kural: silinen müşterinin ödemesi müşteri kaydına bağlı
        // kalmaz. ShopperId kalır (mali kayıt kişiye bağlı kalır; sınıf özeti), onay, tutar ve hareket bağı da. Kod değişmedi: adım 2
        // Source süzmez. ShopperId'si boş banka satırını WpfCustomerId ile bulmak S4'te
        // (ShopperIdsiz_banka_satiri_WpfCustomerId_ile_bulunur_yalniz_musteri_bagi_bosalir).
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        var approvedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var bank = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, ShopperId = shopper.Id, WpfCustomerId = purgedId, Amount = 250m,
            PaidAt = approvedAt.AddHours(-1), ReferansNo = $"bank:{Guid.NewGuid():N}:1", Status = PaymentStatus.Approved,
            ApprovedAt = approvedAt, Source = PaymentSource.Bank, ApprovalSource = PaymentApprovalSource.BankHuman,
            BankTransactionId = Guid.NewGuid(), CreatedAt = approvedAt, UpdatedAt = approvedAt,
        };
        var receipt = SeedPayment(db, shopper, license, $"payments/{Guid.NewGuid():N}.pdf");
        receipt.WpfCustomerId = purgedId;
        db.Payments.Add(bank);
        await db.SaveChangesAsync();

        var result = await Build(db).Service.PurgeAsync(shopper.Id, default);

        var rows = await db.Payments.AsNoTracking().Where(p => p.ShopperId == shopper.Id).ToDictionaryAsync(p => p.Id);
        rows.Should().HaveCount(2, "ShopperId bağı kalır: ödemeler shopper'la bulunur");
        rows[bank.Id].WpfCustomerId.Should().BeNull("silinen müşterinin banka ödemesi de müşteri kaydına bağlı kalmaz");
        (rows[bank.Id].Status, rows[bank.Id].Source, rows[bank.Id].ApprovalSource, rows[bank.Id].BankTransactionId,
                rows[bank.Id].Amount)
            .Should().Be((PaymentStatus.Approved, PaymentSource.Bank, (PaymentApprovalSource?)PaymentApprovalSource.BankHuman,
                bank.BankTransactionId, 250m), "onay, tutar ve hareket bağı mali kayıt olarak kalır");
        rows[receipt.Id].WpfCustomerId.Should().BeNull("dekontla aynı kural");
        // Shopper'ın kendi müşterili ödemeleri 2. adımın kuralıyla sayılır; yalnız müşteri bağı boşaltılan sınıflara ((i), (ii);
        // S4 planı Karar 8) ikinci kez girmez.
        result!.PaymentCustomersCleared.Should().Be(0, "kendi ödemeleri yalnız müşteri kaydıyla bulunanlardan değil");
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == ShopperPurgeService.PaymentCustomerTarget))
            .Should().BeFalse();
    }

    /// <summary>Görev 16'dan sonraki elle eşleme denetim satırı; ayrıntı sayfanın AuditService'le yazdığı metin
    /// (<c>AdminBankaEslestirmePageTests</c> aynı metni sabitler).</summary>
    private static AuditLogEntry ManualMatchAudit(Guid txId, Guid wpfCustomerId) => new()
    {
        Id = Guid.NewGuid(), EventType = AuditEvents.BankMatchManual, TargetType = AuditTargets.BankTransaction,
        TargetId = txId.ToString(), Details = $"{{\"wpfCustomerId\":\"{wpfCustomerId}\"}}", OccurredAt = DateTimeOffset.UtcNow,
        AdminId = Guid.NewGuid(), AdminUsername = "admin",
    };

    [Fact]
    public async Task Elle_eslemenin_denetim_satirinda_silinen_kisinin_ve_kopyasinin_kimligi_bosaltilir()
    {
        // KVKK Ö-14, K-7: elle eşleme denetimi müşterinin kayıt numarasını taşır ve 24 ay durur. 3b eşleşme satırında kimliği
        // boşaltarak "bu kişi bu havaleyi ödedi" bağını koparır; denetim satırı onu taşımaya devam etmemeli (hareketin tutarı,
        // tarihi ve maskeli IBAN'ı kalır, projeksiyon kullanıcı adını korur: kimlik kişiye çözülürdü). Ayrıntı boşalır, satır
        // (hangi yöneticinin hangi havaleyi elle eşlediği) kalır. Elle eşleme o günkü asıl kaydı yazar: kayıt sonradan başka bir
        // kayda birleştirildiyse eski kimlik (kopya) de kişinindir. Başka müşterinin satırına dokunulmaz.
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        var copyId = Guid.NewGuid();
        db.WpfCustomerProjections.Add(new WpfCustomerProjection { Id = copyId, LicenseId = license.Id, Platform = "instagram",
            Username = "ornek_m", MergedIntoId = purgedId, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-5) });
        var tx = BankTx(license);
        db.BankTransactions.Add(tx);
        var ofPurged = ManualMatchAudit(tx.Id, purgedId);
        var ofCopy = ManualMatchAudit(Guid.NewGuid(), copyId);   // hareketi 180 günde silinmiş: satır 24 ay durur
        var ofOther = ManualMatchAudit(tx.Id, Guid.NewGuid());
        db.AuditLogs.AddRange(ofPurged, ofCopy, ofOther);
        await db.SaveChangesAsync();
        var actor = $"yonetici-{Guid.NewGuid():N}";
        var requestId = Guid.NewGuid();

        await Build(db).Service.PurgeAsync(shopper.Id, actor, requestId, default);

        var audits = await db.AuditLogs.AsNoTracking().ToDictionaryAsync(a => a.Id);
        audits[ofPurged.Id].Details.Should().BeNull();
        audits[ofPurged.Id].TargetId.Should().Be(tx.Id.ToString(), "hangi havalenin elle eşlendiği kalır");
        audits[ofCopy.Id].Details.Should().BeNull("birleştirilmiş kopyanın kimliği de kişinindir");
        audits[ofOther.Id].Details.Should().Be(ofOther.Details, "başka müşterinin satırı kalır");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == "AuditLogs.Details").ToListAsync())
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                LicenseId = (Guid?)license.Id, Action = DataDestruction.Actions.Nulled, RowCount = 2,
                Trigger = DataDestruction.Triggers.ShopperPurge, Criterion = ShopperPurgeService.PurgeCriterion,
                SubjectId = (Guid?)shopper.Id, RequestId = (Guid?)requestId, Actor = actor,
            });
    }

    [Fact]
    public async Task Baska_shopperin_gecici_kopyasinin_elle_esleme_denetimi_silmede_kalir()
    {
        // Kontrolcü kararı 27 (S4 planı Karar 8'in geçici kopya sınırı 3c'de de): elle eşleme denetimi 3b ve 3d ile aynı arama
        // kümesiyle aranır. Kanıtsız devralmanın sonucu (Karar 8 Kol 1): S2 (TT, x) ile kaydolup K2'yi açtı, yayıncının W (TT, x)
        // yazımı K2'yi devraldı, kanıt tutmadı, S2'nin bağlantısı boşaldı; S1 sonra (TT, x) ile W'ye kanıtlandı. K2'yi gösteren
        // elle eşleme denetimi S2'nin verisidir: S1 silinince ayrıntısı kalır. S1'in asıl kaydının (W) denetimi boşalır.
        using var db = NewDb();
        var stale = DateTimeOffset.UtcNow.AddDays(-5);
        var license = SeedLicense(db);
        var (s1, s2) = (SeedShopper(db), SeedShopper(db));
        var x = $"u_{Guid.NewGuid():N}";
        var w = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok", Username = x,
            UpdatedAt = stale };
        var k2 = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok", Username = x,
            MergedIntoId = w.Id, CreatedByShopper = true, UpdatedAt = stale };
        db.WpfCustomerProjections.AddRange(w, k2);
        db.ShopperBroadcasterLinks.AddRange(
            new ShopperBroadcasterLink { Id = Guid.NewGuid(), ShopperId = s2.Id, LicenseId = license.Id, Platform = "tiktok",
                Username = x, WpfCustomerId = null, JoinedAt = stale },
            new ShopperBroadcasterLink { Id = Guid.NewGuid(), ShopperId = s1.Id, LicenseId = license.Id, Platform = "tiktok",
                Username = x, WpfCustomerId = w.Id, JoinedAt = stale });
        var ofK2 = ManualMatchAudit(Guid.NewGuid(), k2.Id);
        var ofW = ManualMatchAudit(Guid.NewGuid(), w.Id);
        db.AuditLogs.AddRange(ofK2, ofW);
        await db.SaveChangesAsync();
        var k2Details = ofK2.Details;   // izlenen örnek silmede değişir: beklenen değer önceden alınır

        await Build(db).Service.PurgeAsync(s1.Id, default);

        var audits = await db.AuditLogs.AsNoTracking().ToDictionaryAsync(a => a.Id);
        audits[ofK2.Id].Details.Should().NotBeNull().And.Be(k2Details, "başka shopper'ın geçici kopyasının elle eşleme denetimi");
        audits[ofW.Id].Details.Should().BeNull("silinen shopper'ın asıl kaydının denetimi");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.ManualMatchAuditTarget)
                .ToListAsync())
            .Should().ContainSingle().Which.RowCount.Should().Be(1);
    }

    /// <summary>Bağlantısı birleştirilmiş kopyada kalmış kişi (tasarım §2.5): C asıl kayıt, K ona birleştirilmiş kopya,
    /// shopper'ın bağlantısı K'da. İkisinde de IBAN bağı ve onu gösteren eşleşme satırları var. K2 C'ye birleştirilmiş ikinci,
    /// olağan (geçici olmayan) kopya: hiçbir bağlantı onu göstermez, bağı ve onu gösteren kararı yalnız kopya aramasıyla
    /// (S4 planı Karar 8) bulunur.</summary>
    private sealed record CopyLink(
        Shopper Shopper, Guid LicenseId, Guid C, Guid K, Guid MemoryOfC, Guid MemoryOfK, Guid ProposedToC, Guid DecidedForC,
        Guid ProposedToK, Guid K2, Guid MemoryOfK2, Guid DecidedForK2);

    /// <param name="provisionalCopy">K shopper'ın açtığı geçici satır mı (<c>CreatedByShopper</c>).</param>
    /// <param name="phoneProves">C'nin telefonu shopper'ın doğrulanmış telefonu mu; değilse başka bir numara.</param>
    private static CopyLink SeedCopyLink(LicenseDbContext db, bool provisionalCopy, bool phoneProves)
    {
        var shopper = SeedShopper(db);
        shopper.PhoneVerifiedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var license = SeedLicense(db);
        var stale = DateTimeOffset.UtcNow.AddDays(-3);
        var c = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok", Username = "ornek_c", FullName = "Örnek Müşteri",
            Phone = phoneProves ? shopper.Phone : TestPhone.NewE164(), UpdatedAt = stale,
        };
        var k = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok", Username = "ornek_k", Phone = shopper.Phone,
            MergedIntoId = c.Id, CreatedByShopper = provisionalCopy, UpdatedAt = stale,
        };
        var k2 = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok", Username = "ornek_k2", MergedIntoId = c.Id,
            UpdatedAt = stale,
        };
        db.WpfCustomerProjections.AddRange(c, k, k2);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "tiktok", Username = k.Username,
            WpfCustomerId = k.Id, JoinedAt = DateTimeOffset.UtcNow,
        });
        CustomerIbanMemory Memory(Guid customer)
        {
            var memory = new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = customer,
                IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", IbanMasked = "TR12…345",
                LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = stale,
            };
            db.CustomerIbanMemories.Add(memory);
            return memory;
        }
        PaymentMatch Match(PaymentMatchStatus status, Guid? proposed, Guid? actual)
        {
            var tx = BankTx(license);
            var match = BankMatch(tx, status, proposed, actual);
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(match);
            return match;
        }
        return new CopyLink(shopper, license.Id, c.Id, k.Id, Memory(c.Id).Id, Memory(k.Id).Id,
            Match(PaymentMatchStatus.Proposed, c.Id, null).Id, Match(PaymentMatchStatus.ConfirmedByHuman, c.Id, c.Id).Id,
            Match(PaymentMatchStatus.Proposed, k.Id, null).Id, k2.Id, Memory(k2.Id).Id,
            Match(PaymentMatchStatus.ManualOnly, null, k2.Id).Id);
    }

    /// <summary>Silme bağlantıyı asıl kayda çözdü: C silinir, C'nin ve K'nın bağı gider, ikisini gösteren satırlar boşalır.</summary>
    private static async Task AssertCanonicalPurgedAsync(LicenseDbContext db, CopyLink s, ShopperPurgeResult? result)
    {
        var c = await db.WpfCustomerProjections.AsNoTracking().SingleAsync(p => p.Id == s.C);
        c.PurgedAt.Should().NotBeNull("bağlantının vardığı asıl kayıt kişinindir");
        c.FullName.Should().BeNull();
        result!.ProjectionsScrubbed.Should().Be(1, "kopya varsayılan süzgeçte; silinen asıl kayıt");
        (await db.CustomerIbanMemories.AsNoTracking().Select(m => m.Id).ToListAsync())
            .Should().NotContain(new[] { s.MemoryOfC, s.MemoryOfK }, "asıl kayıttaki ve kopyadaki bağ kişinindir");
        var matches = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        (matches[s.ProposedToC].ProposedWpfCustomerId, matches[s.ProposedToC].Status)
            .Should().Be(((Guid?)null, PaymentMatchStatus.NoProposal));
        (matches[s.DecidedForC].ProposedWpfCustomerId, matches[s.DecidedForC].ActualWpfCustomerId)
            .Should().Be(((Guid?)null, (Guid?)null), "kararın müşterisi de kişinin asıl kaydı");
        matches[s.DecidedForC].Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman, "ölçüm sonucu durumdan okunur");
        matches[s.ProposedToK].ProposedWpfCustomerId.Should().BeNull("kopyayı gösteren satır bugünkü gibi bulunur");
    }

    [Fact]
    public async Task Kopyada_kalmis_baglantinin_asil_kaydi_silinir_bagi_ve_karari_bulunur()
    {
        // S2b, tasarım §2.5/§12: bağlantı birleştirmeden sonra kopyada (K → C) kalabilir; S2b göçü bağı ve kararı asıl kayda
        // taşır. Silme yalnız bağlantının Id'siyle arasaydı kişinin asıl kaydını silmez, taşınan bağı ve kararı bulmazdı.
        // Kopyanın kendi satırları (taşınmamış bağ, kopyayı gösteren öneri) da bulunur.
        using var db = NewDb();
        var s = SeedCopyLink(db, provisionalCopy: false, phoneProves: false);
        await db.SaveChangesAsync();

        var result = await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        await AssertCanonicalPurgedAsync(db, s, result);
    }

    [Fact]
    public async Task Kanitli_gecici_kopyadaki_baglanti_asil_kayda_cozulur()
    {
        // Geçici (CreatedByShopper) kopyadan geçen bağlantı asıl kayda yalnız telefon kanıtıyla çözülür
        // (ShopperCustomerResolver, CustomerIdentityMergeJob'un kanıtı): asıl kaydın telefonu shopper'ın doğrulanmış telefonu.
        using var db = NewDb();
        var s = SeedCopyLink(db, provisionalCopy: true, phoneProves: true);
        await db.SaveChangesAsync();

        var result = await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        await AssertCanonicalPurgedAsync(db, s, result);
    }

    [Fact]
    public async Task Kanitsiz_gecici_kopyadaki_baglanti_gercek_musteriye_dokunmaz()
    {
        // (koruma) Kanıtsız geçici kopyanın bağlantısı başkasının (sahte hesap) olabilir: asıl kayda çözülseydi bu silme gerçek
        // müşterinin projeksiyonunu, bağını ve kararını silerdi. Kopyanın kendi satırları gider.
        using var db = NewDb();
        var s = SeedCopyLink(db, provisionalCopy: true, phoneProves: false);
        await db.SaveChangesAsync();
        var matchesBefore = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);

        var result = await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var c = await db.WpfCustomerProjections.AsNoTracking().SingleAsync(p => p.Id == s.C);
        (c.PurgedAt, c.FullName).Should().Be(((DateTimeOffset?)null, "Örnek Müşteri"));
        result!.ProjectionsScrubbed.Should().Be(0);
        var memories = await db.CustomerIbanMemories.AsNoTracking().Select(m => m.Id).ToListAsync();
        memories.Should().Contain(s.MemoryOfC, "gerçek müşterinin bağı kalır");
        memories.Should().Contain(s.MemoryOfK2, "gerçek müşterinin öbür kopyası aranmaz: asıl kayda çözülmeyen bağlantı oraya ulaşmaz");
        memories.Should().NotContain(s.MemoryOfK, "kopyanın bağı silinen kişinindir");
        var matches = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        foreach (var id in new[] { s.ProposedToC, s.DecidedForC, s.DecidedForK2 })
        {
            matches[id].Should().BeEquivalentTo(matchesBefore[id], "gerçek müşterinin önerisi ve kararı yerinde");
        }
        matches[s.ProposedToK].ProposedWpfCustomerId.Should().BeNull();
    }

    // ── S2b planı Karar 7 (sahip kararı 27.11.2026): silinen bağların özetinden gelen havalelerin IBAN'dan türeyen v2 önerisi de
    //    boşalır (kararsız ve kararlı satırda; karar katmanındaki satırda da, madde 11: soru kalır, önerisiz sorulur); özetin kalan
    //    bağının müşterisine giden öneri ve IBAN izi olmayan öneri kalır.

    /// <summary>Görev 10 sondasının (i) durumu: kişinin IG ve TT satırı aynı grupta, bağ TT'de (özet <c>Hash</c>), shopper'ın
    /// bağlantısı TT'de. Özetten gelen havalenin açıklamasında IG'nin kullanıcı adı var.</summary>
    private sealed record SiblingBond(Shopper Shopper, License License, Guid Ig, Guid Tt, string Hash, BankTransaction Tx);

    private static SiblingBond SeedSiblingBond(LicenseDbContext db)
    {
        var shopper = SeedShopper(db);
        var license = SeedLicense(db);
        var group = $"G-{Guid.NewGuid():N}";
        var stale = DateTimeOffset.UtcNow.AddDays(-5);
        var ig = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "instagram",
            Username = "ornek_musteri34", GroupId = group, UpdatedAt = stale };
        var tt = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok",
            Username = "baska_hesap77", GroupId = group, UpdatedAt = stale };
        db.WpfCustomerProjections.AddRange(ig, tt);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "tiktok", Username = tt.Username,
            WpfCustomerId = tt.Id, JoinedAt = DateTimeOffset.UtcNow,
        });
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = tt.Id,
            IbanHash = hash, IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = stale });
        var tx = BankTx(license, hash);
        tx.Description = "HAVALE ornek_musteri34";
        db.BankTransactions.Add(tx);
        return new SiblingBond(shopper, license, ig.Id, tt.Id, hash, tx);
    }

    /// <summary>Özetten gelen yeni bir havale ve satırı (satır düzeyi alanlar çağıranda).</summary>
    private static PaymentMatch SeedRowFromHash(LicenseDbContext db, SiblingBond s, Guid proposed, string evidence)
    {
        var tx = BankTx(s.License, s.Hash);
        var row = BankMatch(tx, PaymentMatchStatus.Proposed, proposed, null);
        row.Evidence = evidence;
        row.MatcherVersion = PaymentMatcher.PersonLevelVersion;
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(row);
        return row;
    }

    /// <summary>Ölçümün iki kutusu (güncel kişi düzeyi ve satır düzeyi eski): kararlı satırın önerisini boşaltan silme ikisini de
    /// değiştirmemeli.</summary>
    private static async Task<(PaymentMatchSummary Current, PaymentMatchSummary Legacy)> MetricsAsync(LicenseDbContext db,
        Guid licenseId)
    {
        var metrics = new PaymentMatchMetrics(db,
            new PaymentMatcher(db, Options.Create(new BankOptions()), NullLogger<PaymentMatcher>.Instance));
        return (await metrics.ComputeAsync(licenseId, 30, PaymentMatcher.PersonLevelVersion, CancellationToken.None),
            await metrics.ComputeAsync(licenseId, 30, null, CancellationToken.None));
    }

    /// <summary>Banka verisi saklama işi, varsayılan sürelerle: 4. adımı açıklaması silinmiş hareketin kanıtını boşaltır.</summary>
    private static BankDataRetentionJob RetentionJob(LicenseDbContext db)
        => new(db, Options.Create(new BankOptions()),
            new AdminJobAlerts(new TestEmailSender(), new ConfigurationBuilder().Build(), NullLogger<AdminJobAlerts>.Instance),
            NullLogger<BankDataRetentionJob>.Instance);

    [Fact]
    public async Task Silinen_bagin_ozetinden_kisinin_obur_satirina_dogan_IBAN_destekli_oneri_de_bosalir()
    {
        // Görev 10 sondasının (i) durumu: v2 önerisi IG, IBAN destekli. Silme kimlikleri bağlantıdan (TT) ve kullanıcı adı
        // anahtarından aradığı için satıra hiç dokunmaz, hareketin metni silindiğinden tarama da yeniden hesaplamazdı: öneri
        // "IBAN destekli" kalırdı. Açıklama silindiği için yeniden hesap yok, satır öneri yok kalır.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        await db.SaveChangesAsync();
        var matcher = new PaymentMatcher(db, Options.Create(new BankOptions()), NullLogger<PaymentMatcher>.Instance);
        var before = await matcher.MatchAsync(s.Tx, default);
        (before.ProposedWpfCustomerId, before.Layer, before.SupportedByIbanMemory, before.Evidence).Should().Be(((Guid?)s.Ig,
            PaymentMatchLayer.UsernameInDescription, true, "username=ornekmusteri34;iban-memory"), "ön koşul");
        db.ChangeTracker.Clear();

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.Status, m.ProposedWpfCustomerId, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false, (string?)null));
        m.MatcherVersion.Should().Be(PaymentMatcher.PersonLevelVersion, "silme yeniden hesap değildir, sürüm kalır");
        (await db.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == s.Ig)).PurgedAt.Should().BeNull(
            "bağlantı TT'de: IG'nin projeksiyonu silinmez, yalnız bağdan türeyen öneri gider");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.LinkedMatchTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1], "önerisi boşalan satır kimlik ve kanıt kaydında");
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == BankSubjectScrub.MatchEvidenceTarget))
            .Should().BeFalse();
    }

    [Fact]
    public async Task Silinen_bagin_ozetinden_dogan_IBAN_onerisi_kararin_musterisi_bosalan_satirda_da_bosalir()
    {
        // (i) durumunda kişinin dekontu havaleyi TT satırına bağlamış (dekont bağdaştırması kişi düzeyinde öneriyi doğrular). Kimlik
        // kuralı kararın müşterisini (TT) boşaltır; durum, katman, güven, karar anı ve dekont bağı ölçüm için kalır. IG'ye giden
        // IBAN destekli öneri kalsaydı havaleyi kişiye bağlayan tek iz o olurdu (IG'nin projeksiyonu silinmez): o da boşalır. S2b'den
        // önce bu satır satır düzeyinde "çelişki, öneri yok" olurdu.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        await db.SaveChangesAsync();
        var matcher = new PaymentMatcher(db, Options.Create(new BankOptions()), NullLogger<PaymentMatcher>.Instance);
        var row = await matcher.MatchAsync(s.Tx, default);
        (row.ProposedWpfCustomerId, row.SupportedByIbanMemory).Should().Be(((Guid?)s.Ig, true), "ön koşul");
        var paymentId = Guid.NewGuid();
        var decidedAt = DateTimeOffset.UtcNow.AddHours(-1);
        (row.PaymentId, row.ActualWpfCustomerId, row.DecidedAt, row.IbanConfirmedAt, row.Status) =
            (paymentId, s.Tt, decidedAt, s.Tx.OccurredAt, PaymentMatchStatus.ConfirmedByHuman);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.ActualWpfCustomerId, m.IbanConfirmedAt, m.ProposedWpfCustomerId, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            ((Guid?)null, (DateTimeOffset?)null, (Guid?)null, false, (string?)null),
            "kararın müşterisi de silinen bağdan türeyen öneri de gider");
        (m.Status, m.Layer, m.Confidence, m.DecidedAt, m.PaymentId, m.MatcherVersion).Should().Be(
            (PaymentMatchStatus.ConfirmedByHuman, PaymentMatchLayer.UsernameInDescription, PaymentMatcher.BothConfidence,
                (DateTimeOffset?)decidedAt, (Guid?)paymentId, (int?)PaymentMatcher.PersonLevelVersion),
            "ölçüm durumdan ve katmandan okunur");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.LinkedMatchTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1], "satır bir kez sayılır");
    }

    [Fact]
    public async Task Silinen_bagin_ozetinden_dogan_IBAN_onerisi_kisinin_obur_satirina_kararli_satirda_da_bosalir_olcum_kalir()
    {
        // (i) durumunda kişinin dekontu havaleyi IG satırına bağlamış (öneriyi doğrulayan karar). Kararın müşterisi silinmez, silme
        // satırı kimlik kuralıyla bulmaz: IG'ye giden IBAN destekli öneri silinen bağın izi olarak kalır, kanıtı saklamanın sonraki
        // koşusunu beklerdi. Sahip kararı (27.11.2026) bunu da kapsar: öneri, IBAN desteği ve kanıt gider; gerçek müşteri, durum,
        // katman, güven, karar anı, dekont bağı ve IBAN doğrulama işareti kalır, ölçümün iki kutusu silmeden önceki gibidir. İşaret
        // dolu tohumlanır: boş olsaydı onu boşaltan bir kural da aynı satırı bırakırdı.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        await db.SaveChangesAsync();
        var matcher = new PaymentMatcher(db, Options.Create(new BankOptions()), NullLogger<PaymentMatcher>.Instance);
        var row = await matcher.MatchAsync(s.Tx, default);
        (row.ProposedWpfCustomerId, row.SupportedByIbanMemory, row.Evidence).Should().Be(
            ((Guid?)s.Ig, true, "username=ornekmusteri34;iban-memory"), "ön koşul");
        (row.PaymentId, row.ActualWpfCustomerId, row.DecidedAt, row.IbanConfirmedAt, row.Status) =
            (Guid.NewGuid(), s.Ig, DateTimeOffset.UtcNow.AddHours(-1), s.Tx.OccurredAt, PaymentMatchStatus.ConfirmedByHuman);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync();
        var metricsBefore = await MetricsAsync(db, s.License.Id);

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.ProposedWpfCustomerId, m.SupportedByIbanMemory, m.Evidence).Should().Be(((Guid?)null, false, (string?)null),
            "silinen bağdan türeyen öneri yaşayan kararda da gider");
        (m.ActualWpfCustomerId, m.IbanConfirmedAt).Should().Be(((Guid?)s.Ig, (DateTimeOffset?)s.Tx.OccurredAt),
            "kararı boşaltmayan yol IBAN doğrulama işaretini de bırakır");
        m.Should().BeEquivalentTo(before, o => o.Excluding(x => x.ProposedWpfCustomerId).Excluding(x => x.SupportedByIbanMemory)
            .Excluding(x => x.Evidence).Excluding(x => x.UpdatedAt),
            "gerçek müşteri, durum, karar anı, dekont bağı ve IBAN doğrulama işareti kalır");
        var metricsAfter = await MetricsAsync(db, s.License.Id);
        metricsAfter.Current.Should().BeEquivalentTo(metricsBefore.Current, "ölçüm durumdan, katmandan ve gerçek müşteriden okunur");
        metricsAfter.Legacy.Should().BeEquivalentTo(metricsBefore.Legacy);
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.LinkedMatchTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1], "önerisi boşalan satır kimlik ve kanıt kaydında");
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == BankSubjectScrub.MatchEvidenceTarget))
            .Should().BeFalse();
    }

    [Fact]
    public async Task Kararli_satirin_kanitiyla_reeval_eki_de_gider_dekont_karari_Faz2_orneklemine_saklamadaki_gibi_gecer()
    {
        // Ölçüm eşliğinin tek istisnası (S2b planı Karar 7). Kanıtın ";reeval" eki sonradan üretilmiş önerinin dekont kararını Faz 2
        // örnekleminden ayırır (PaymentMatchMetrics); kararlı kol kanıtı boşaltınca ek de gider, karar örneklemine geçer. Genel
        // sayımlar, katman, platform ve eski kutu değişmez. Yeni bir bozulma değildir, zamanı öne çeker: kural bu satıra uzanmadan
        // önce silme ona dokunmazdı, ama saklamanın 4. adımı açıklaması silinmiş hareketin kanıtını bir sonraki koşuda boşaltıp
        // aynı hâle getirirdi. Silmeden sonraki hâl saklamanın koşusundan sonra da aynıdır.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        await db.SaveChangesAsync();
        var matcher = new PaymentMatcher(db, Options.Create(new BankOptions()), NullLogger<PaymentMatcher>.Instance);
        var row = await matcher.ReevaluateAsync(s.Tx, default);
        (row.ProposedWpfCustomerId, row.SupportedByIbanMemory, row.Evidence).Should().Be(((Guid?)s.Ig, true,
            "username=ornekmusteri34;iban-memory" + PaymentMatcher.ReevaluationEvidenceSuffix), "ön koşul");
        (row.PaymentId, row.ActualWpfCustomerId, row.DecidedAt, row.Status) =
            (Guid.NewGuid(), s.Ig, DateTimeOffset.UtcNow.AddHours(-1), PaymentMatchStatus.ConfirmedByHuman);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await MetricsAsync(db, s.License.Id);
        (before.Current.Confirmed, before.Current.ReceiptConfirmed, before.Current.ReevaluatedReceiptConfirmed).Should().Be(
            (1, 0, 1), "ön koşul: sonradan üretilmiş önerinin dekont kararı örneklemde değil");

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);
        var afterPurge = await MetricsAsync(db, s.License.Id);
        await RetentionJob(db).RunAsync();
        var afterRetention = await MetricsAsync(db, s.License.Id);

        (afterRetention.Current.Confirmed, afterRetention.Current.ReceiptConfirmed,
                afterRetention.Current.ReevaluatedReceiptConfirmed).Should().Be((1, 1, 0),
            "saklama açıklaması silinmiş hareketin kanıtını boşaltır: ek gider, karar örneklemine geçer");
        afterPurge.Current.Should().BeEquivalentTo(afterRetention.Current, "silme saklamanın varacağı hâle hemen varır");
        afterPurge.Current.Should().BeEquivalentTo(before.Current, o => o.Excluding(x => x.ReceiptConfirmed)
            .Excluding(x => x.ReevaluatedReceiptConfirmed).Excluding(x => x.ReceiptDecisions)
            .Excluding(x => x.ReevaluatedReceiptDecisions).Excluding(x => x.ReceiptContradictionRate),
            "genel sayımlar, katman ve platform isabeti değişmez");
        afterPurge.Legacy.Should().BeEquivalentTo(before.Legacy);
    }

    // ── Madde 11 (sahip kararı 30.11.2026; S3a planı Karar 11): kural yayıncının önündeki soruda da uygulanır. Soru kalır, önerisiz
    //    sorulur; kural yazınca soruda nedenler §5.1'in önerisiz alt kümesine iner (yalnız ReceiptOtherCustomer ve TooOld kalır) ve
    //    revizyon bir artar. Karar kalır, olay yazılmaz. Kimlik kuralı da (önerisi silinen kişi olan soru) ve önerisiz sorunun
    //    okunan IBAN izi de aynı kuralla (S4 planı Karar 6); iki kural aynı satıra dokunsa da revizyon kayıtta bir kez artar.

    /// <summary>Özetten gelen satırın IG'ye IBAN destekli v2 önerisi (<see cref="SeedRowFromHash"/>; kullanıcı adı ve IBAN aynı
    /// kişide, katman kullanıcı adı).</summary>
    private static PaymentMatch SeedIbanSupportedRowFromHash(LicenseDbContext db, SiblingBond s)
    {
        var row = SeedRowFromHash(db, s, s.Ig, $"username={BankTextNormalizer.UsernameKey("ornek_musteri34")};iban-memory");
        row.Layer = PaymentMatchLayer.UsernameInDescription;
        row.Confidence = PaymentMatcher.BothConfidence;
        row.SupportedByIbanMemory = true;
        return row;
    }

    /// <summary>Satırı değerlendirmenin yazdığı alanlarla karar katmanına alır: karar, ilk revizyon, nedenler, yüzey. Karar anını
    /// değerlendirme yazmaz (S3a planı Karar 5); dekont bağı ve karar anı çağıranda.</summary>
    private static void Decide(PaymentMatch row, PaymentMatchDecision decision, params BankAskReason[] reasons)
    {
        row.Decision = decision;
        row.DecisionRevision = 1;
        row.AskReasons = BankAskReasons.Format(reasons);
        row.DecidedVia = BankDecisionSurface.Sink;
    }

    [Fact]
    public async Task Silinen_bagin_ozetinden_dogan_IBAN_onerisi_karar_katmanindaki_satirda_bosalir_soru_kalir()
    {
        // Satır silmenin öbür kurallarına takılmaz (ne bağlantının kimliğini ne TT'nin kullanıcı adını taşır); yalnız IBAN'dan türeyen
        // öneri kuralı yazar. S3a'nın sorusunda karar anı boş: kararsız kol (öneri, katman, güven, IBAN desteği ve kanıt gider). Soru
        // kalır, önerisiz sorulur; öneriden doğan neden öneriyle gider, revizyon bir artar (bayat ekrandan bu öneriye verilecek
        // "Evet" 409 alır). Karar kalır, olay yazılmaz, sürüm kalır; satır imha kaydında bir kez.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var row = SeedIbanSupportedRowFromHash(db, s);
        Decide(row, PaymentMatchDecision.Awaiting, BankAskReason.IbanNotConfirmed);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.Id);
        (m.Decision, m.Status, m.ProposedWpfCustomerId, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            (PaymentMatchDecision.Awaiting, PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false,
                (string?)null), "soru kalır, silinen bağdan türeyen öneri gider");
        (m.AskReasons, m.DecisionRevision, m.MatcherVersion).Should().Be(
            ((string?)null, 2, (int?)PaymentMatcher.PersonLevelVersion), "öneriden doğan neden gider, revizyon bir artar");
        (await db.BankDecisionEvents.AsNoTracking().AnyAsync()).Should().BeFalse("karar değişmedi: olay yazılmaz");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.LinkedMatchTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1], "önerisi boşalan satır kimlik ve kanıt kaydında, bir kez");
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == BankSubjectScrub.MatchEvidenceTarget))
            .Should().BeFalse();
    }

    [Fact]
    public async Task Silinen_bagin_ozetinden_dogan_IBAN_onerisini_tasiyan_karar_olaylarinin_kisi_alani_da_bosalir()
    {
        // Kontrolcü kararı 31: kişinin IG kaydı silinen shopper'a bağlı değil (bağlantı TT'de), IBAN bağı TT'de. Bağın özetinden gelen
        // havalenin sorusu IG'yi önerir; öneri kuralı onu satırda boşaltır. Soruyu doğuran Evaluated ve öneriyi reddeden Declined
        // olayı o anki öneriyi (IG) kişi alanında taşır: IG silinen kayıtlardan biri olmadığı için kimlik kuralı (adım 3d) onları
        // bulmazdı, silinen bağın izi olayda kalırdı. Okunan öneriye eşit kişi alanı boşalır. Confirmed (kararın müşterisi), başka
        // kişiyi taşıyan olay ve başka bir hareketin IG'li olayı kalır.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var row = SeedIbanSupportedRowFromHash(db, s);
        Decide(row, PaymentMatchDecision.Awaiting, BankAskReason.IbanNotConfirmed);
        BankDecisionEvent On(Guid? txId, string action, Guid customer)
        {
            var e = EventOf(s.License.Id, action, customer);
            e.TxId = txId;
            db.BankDecisionEvents.Add(e);
            return e;
        }
        var cleared = new[]
        {
            On(row.BankTransactionId, BankDecisionActions.Evaluated, s.Ig),
            On(row.BankTransactionId, BankDecisionActions.Declined, s.Ig),
        };
        var kept = new[]
        {
            On(row.BankTransactionId, BankDecisionActions.Confirmed, s.Ig),
            On(row.BankTransactionId, BankDecisionActions.Reevaluated, Guid.NewGuid()),
            On(Guid.NewGuid(), BankDecisionActions.Evaluated, s.Ig),
        };
        await db.SaveChangesAsync();
        var keptBefore = kept.ToDictionary(e => e.Id, e => e.WpfCustomerId);

        var result = await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.Id)).ProposedWpfCustomerId.Should().BeNull(
            "ön koşul: öneri kuralı satırın önerisini boşalttı");
        var stored = await db.BankDecisionEvents.AsNoTracking().ToDictionaryAsync(e => e.Id);
        foreach (var e in cleared)
            stored[e.Id].WpfCustomerId.Should().BeNull("silinen bağdan türeyen öneriyi taşıyan olay ({0})", e.Action);
        foreach (var e in kept)
            stored[e.Id].WpfCustomerId.Should().Be(keptBefore[e.Id], "kararın müşterisi, başka kişi ya da başka hareket ({0})",
                e.Action);
        result!.DecisionEventsCleared.Should().Be(2);
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.DecisionEventCustomerTarget)
                .ToListAsync())
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                LicenseId = (Guid?)s.License.Id, Action = DataDestruction.Actions.Nulled, RowCount = 2,
                Trigger = DataDestruction.Triggers.ShopperPurge, SubjectId = (Guid?)s.Shopper.Id,
            });
    }

    [Fact]
    public async Task Yalniz_adayli_soruda_kanit_bosalir_revizyon_artar()
    {
        // Ortak IBAN'da eşleştirici öneri yerine aday üretir (kanıt "iban-memory-shared:{n}", kişi sayısı); öneri yokken neden
        // kanıttan doğar (IbanShared). Dar tekil (LicenseId, IbanHash) S3b'nin göçüyle düştü; öbür kişinin bağı aynı
        // özete tohumlanır. Silinen bağın izi yalnız kanıttadır: kanıt gider (satır yalnız kanıt kaydında), soru kalır, kanıttan
        // doğan neden kanıtla gider, revizyon bir artar. Öbür kişinin bağı kalır.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var other = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = s.License.Id, Platform = "instagram",
            Username = "mehmet_k", UpdatedAt = DateTimeOffset.UtcNow.AddDays(-5) };
        db.WpfCustomerProjections.Add(other);
        var otherBond = new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.License.Id, WpfCustomerId = other.Id,
            IbanHash = s.Hash, IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow };
        db.CustomerIbanMemories.Add(otherBond);
        var tx = BankTx(s.License, s.Hash);
        var row = BankMatch(tx, PaymentMatchStatus.NoProposal, proposed: null, actual: null);
        (row.Layer, row.Confidence, row.Evidence, row.MatcherVersion) =
            (PaymentMatchLayer.None, 0m, "iban-memory-shared:2", PaymentMatcher.PersonLevelVersion);
        Decide(row, PaymentMatchDecision.Awaiting, BankAskReason.IbanShared);
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.Id);
        (m.Decision, m.Status, m.ProposedWpfCustomerId, m.Evidence).Should().Be(
            (PaymentMatchDecision.Awaiting, PaymentMatchStatus.NoProposal, (Guid?)null, (string?)null), "soru kalır, kanıt gider");
        (m.AskReasons, m.DecisionRevision).Should().Be(((string?)null, 2), "kanıttan doğan neden kanıtla gider, revizyon bir artar");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.MatchEvidenceTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1]);
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == BankSubjectScrub.LinkedMatchTarget))
            .Should().BeFalse("kimliği boşalan satır yok");
        (await db.CustomerIbanMemories.AsNoTracking().Select(b => b.Id).ToListAsync()).Should().Equal([otherBond.Id]);
    }

    [Fact]
    public async Task Silmede_dekont_ve_yas_nedenleri_kalir()
    {
        // §5.1'in önerisiz nedenleri: öneri yokken soru yalnız dekonttan (başka kişinin doğrulanmamış dekontuyla aynı tutar) ve
        // yaştan (3 günden eski) sorulur; ikisi IBAN'dan doğmaz. Havale 4 günlük, başka kişinin onaylı dekontu aynı tutarla gap'te.
        // Kural soruyu önerisiz bırakınca öneriden doğan neden öneriyle gider, dekont ve yaş kalır; revizyon bir artar. Dekont
        // adayı yerinde kalır: kalan neden hâlâ doğrudur.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var row = SeedIbanSupportedRowFromHash(db, s);
        Decide(row, PaymentMatchDecision.Awaiting,
            BankAskReason.IbanNotConfirmed, BankAskReason.ReceiptOtherCustomer, BankAskReason.TooOld);
        var tx = db.BankTransactions.Local.Single(t => t.Id == row.BankTransactionId);
        tx.OccurredAt = DateTimeOffset.UtcNow.AddDays(-4);
        var receipt = SeedPayment(db, SeedShopper(db), s.License, $"receipts/{Guid.NewGuid():N}.pdf");
        (receipt.Amount, receipt.PaidAt, receipt.Status, receipt.ApprovedAt) =
            (tx.Amount, tx.OccurredAt, PaymentStatus.Approved, tx.OccurredAt.AddHours(1));
        db.PaymentMatchGaps.Add(new PaymentMatchGap { Id = Guid.NewGuid(), LicenseId = s.License.Id, PaymentId = receipt.Id,
            Reason = PaymentMatchGapReason.NoCandidate, CreatedAt = tx.OccurredAt.AddHours(1) });
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.Id);
        (m.Decision, m.ProposedWpfCustomerId, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            (PaymentMatchDecision.Awaiting, (Guid?)null, false, (string?)null), "soru kalır, silinen bağdan türeyen öneri gider");
        m.AskReasons.Should().Be(BankAskReasons.Format([BankAskReason.ReceiptOtherCustomer, BankAskReason.TooOld]),
            "dekont ve yaş IBAN'dan doğmaz, kalır");
        m.DecisionRevision.Should().Be(2);
        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull("dekont adayı gap'te kalır");
    }

    [Fact]
    public async Task ClosedByReceipt_satirda_kararli_kol_revizyon_degismez()
    {
        // Dekontla kapanan satır karar katmanındadır, karar anı doludur: kararlı kol. Öneri, IBAN desteği ve kanıt gider; gerçek
        // müşteri, dekont bağı, durum, katman, güven, karar anı, IBAN doğrulama işareti, nedenler ve revizyon kalır (soru değil:
        // nedenler inmez, revizyon artmaz). Dekontla kapanan satır ölçümde sayılır: iki kutu silmeden önceki gibidir. İşaret dolu
        // tohumlanır: boş olsaydı onu boşaltan bir kural da aynı satırı bırakırdı.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var row = SeedIbanSupportedRowFromHash(db, s);
        var tx = db.BankTransactions.Local.Single(t => t.Id == row.BankTransactionId);
        (row.PaymentId, row.ActualWpfCustomerId, row.DecidedAt, row.IbanConfirmedAt, row.Status) =
            (Guid.NewGuid(), s.Ig, DateTimeOffset.UtcNow.AddHours(-1), tx.OccurredAt, PaymentMatchStatus.ConfirmedByHuman);
        Decide(row, PaymentMatchDecision.ClosedByReceipt);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id);
        var metricsBefore = await MetricsAsync(db, s.License.Id);

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.Id);
        (m.ProposedWpfCustomerId, m.SupportedByIbanMemory, m.Evidence).Should().Be(((Guid?)null, false, (string?)null),
            "silinen bağdan türeyen öneri dekontla kapanan satırda da gider");
        m.Should().BeEquivalentTo(before, o => o.Excluding(x => x.ProposedWpfCustomerId).Excluding(x => x.SupportedByIbanMemory)
            .Excluding(x => x.Evidence).Excluding(x => x.UpdatedAt),
            "gerçek müşteri, dekont bağı, durum, karar anı, nedenler ve revizyon kalır");
        var metricsAfter = await MetricsAsync(db, s.License.Id);
        metricsAfter.Current.Should().BeEquivalentTo(metricsBefore.Current, "ölçüm durumdan, katmandan ve gerçek müşteriden okunur");
        metricsAfter.Legacy.Should().BeEquivalentTo(metricsBefore.Legacy);
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.LinkedMatchTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1]);
    }

    [Fact]
    public async Task Kural_ikinci_kez_uygulaninca_revizyon_bir_kez_artar()
    {
        // Revizyon yalnız kural yazınca artar. Özeti iki kişi paylaşıyor (dar tekil S3b'nin göçüyle düştü; çift bağ tohumlanır):
        // A'nın silmesi soruyu önerisiz bırakır (öneri A'nın IG'sine, kalan bağ başka kişinin, B'nin), revizyon bir artar. B'nin silmesi
        // aynı özetin satırına kuralı ikinci kez uygular: ilk uygulama IBAN izini de götürdü (katman yok, IBAN desteği yok, kanıt
        // boş), kural satıra girmez; revizyon yeniden artmaz, jeton ilerlemez, satır olduğu gibi kalır. Kanıtını kimlik kuralı önce
        // boşaltmış önerisiz soru: Shopper_silmesinde_kullanici_adi_anahtari_kanitta_gecen_onerisiz_soruda_ayni_kural.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var b = SeedShopper(db);
        var bCustomer = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = s.License.Id, Platform = "instagram",
            Username = "mehmet_k", UpdatedAt = DateTimeOffset.UtcNow.AddDays(-5) };
        db.WpfCustomerProjections.Add(bCustomer);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = b.Id, LicenseId = s.License.Id, Platform = "instagram", Username = bCustomer.Username,
            WpfCustomerId = bCustomer.Id, JoinedAt = DateTimeOffset.UtcNow,
        });
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.License.Id,
            WpfCustomerId = bCustomer.Id, IbanHash = s.Hash, IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval,
            CreatedAt = DateTimeOffset.UtcNow });
        var row = SeedIbanSupportedRowFromHash(db, s);
        Decide(row, PaymentMatchDecision.Awaiting, BankAskReason.IbanNotConfirmed);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);
        db.ChangeTracker.Clear();
        var afterFirst = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id);
        (afterFirst.ProposedWpfCustomerId, afterFirst.Evidence, afterFirst.DecisionRevision).Should().Be(
            ((Guid?)null, (string?)null, 2), "ilk silme kuralı uygular");

        await Build(db).Service.PurgeAsync(b.Id, default);

        (await db.CustomerIbanMemories.AsNoTracking().AnyAsync()).Should().BeFalse("ikinci silme B'nin bağını da sildi");
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id)).Should().BeEquivalentTo(afterFirst,
            "kural ikinci kez yazmaz: revizyon bir kez artar");
    }

    [Fact]
    public async Task Shopper_silmesinde_Awaiting_satira_ayni_kural()
    {
        // Kimlik kuralının karar satırı (S4 planı Karar 6): soru silinen kişiyi IBAN hafızasıyla öneriyor. Kimlik kuralı öneriyi
        // boşaltınca soru kalır, önerisiz sorulur: IBAN'dan doğan neden öneriyle gider, dekont ve yaş kalır, revizyon bir artar.
        // Kişinin bağı aynı özette: öneri kuralı da satıra dokunur, revizyon yine bir kez. Karar kalır, olay yazılmaz; satır kimlik
        // kaydında bir kez.
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = purgedId,
            IbanHash = hash, IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-5) });
        var tx = BankTx(license, hash);
        var row = BankMatch(tx, PaymentMatchStatus.Proposed, purgedId, null);
        (row.SupportedByIbanMemory, row.MatcherVersion) = (true, PaymentMatcher.PersonLevelVersion);
        Decide(row, PaymentMatchDecision.Awaiting,
            BankAskReason.IbanNotConfirmed, BankAskReason.ReceiptOtherCustomer, BankAskReason.TooOld);
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.Id);
        (m.Decision, m.Status, m.ProposedWpfCustomerId, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            (PaymentMatchDecision.Awaiting, PaymentMatchStatus.NoProposal, (Guid?)null, false, (string?)null),
            "soru kalır, önerisiz sorulur");
        (m.AskReasons, m.DecisionRevision).Should().Be(
            (BankAskReasons.Format([BankAskReason.ReceiptOtherCustomer, BankAskReason.TooOld]), 2),
            "IBAN'dan doğan neden gider, dekont ve yaş kalır; revizyon bir kez artar");
        (await db.BankDecisionEvents.AsNoTracking().AnyAsync()).Should().BeFalse("karar değişmedi: olay yazılmaz");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.LinkedMatchTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1], "satır kimlik ve kanıt kaydında, bir kez");
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == BankSubjectScrub.MatchEvidenceTarget))
            .Should().BeFalse();
    }

    [Fact]
    public async Task Shopper_silmesinde_IBAN_izsiz_kullanici_adi_sorusu_kimlik_kuraliyla_onerisiz_kalir_revizyon_bir_kez_artar()
    {
        // KVKK silmesinin asıl hâli: soru silinen kişiyi yalnız açıklamadaki kullanıcı adıyla öneriyor; satırın IBAN izi yok
        // (kullanıcı adı katmanı, IBAN desteği yok, kanıtta "iban-memory" yok) ve kişinin aynı özette bağı yok: öneri kuralı satıra
        // girmez, soruyu yalnız kimlik kuralının kolu (S4 planı Karar 6) önerisiz bırakır. Öneriden doğan neden gider, dekont ve yaş
        // kalır, revizyon bir artar. Karar kalır, olay yazılmaz; satır kimlik kaydında bir kez.
        using var db = NewDb();
        var username = $"m{Guid.NewGuid():N}";
        var (shopper, license, purgedId) = SeedLinkedShopper(db, username);
        var tx = BankTx(license);
        var row = BankMatch(tx, PaymentMatchStatus.Proposed, purgedId, null);
        (row.Layer, row.Confidence, row.Evidence, row.SupportedByIbanMemory, row.MatcherVersion) =
            (PaymentMatchLayer.UsernameInDescription, PaymentMatcher.UsernameConfidence,
                $"username={BankTextNormalizer.UsernameKey(username)}", false, PaymentMatcher.PersonLevelVersion);
        Decide(row, PaymentMatchDecision.Awaiting,
            BankAskReason.UsernameOnly, BankAskReason.ReceiptOtherCustomer, BankAskReason.TooOld);
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.Id);
        (m.Decision, m.Status, m.ProposedWpfCustomerId, m.Evidence).Should().Be(
            (PaymentMatchDecision.Awaiting, PaymentMatchStatus.NoProposal, (Guid?)null, (string?)null),
            "soru kalır, önerisiz sorulur");
        (m.AskReasons, m.DecisionRevision).Should().Be(
            (BankAskReasons.Format([BankAskReason.ReceiptOtherCustomer, BankAskReason.TooOld]), 2),
            "öneriden doğan neden gider, dekont ve yaş kalır; revizyon bir kez artar");
        (await db.BankDecisionEvents.AsNoTracking().AnyAsync()).Should().BeFalse("karar değişmedi: olay yazılmaz");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.LinkedMatchTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1], "satır kimlik ve kanıt kaydında, bir kez");
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == BankSubjectScrub.MatchEvidenceTarget))
            .Should().BeFalse();
    }

    [Fact]
    public async Task Shopper_silmesinde_kullanici_adi_anahtari_kanitta_gecen_onerisiz_soruda_ayni_kural()
    {
        // Madde 11'in istisnası (PR #577 "Devredilenler"): önerisiz sorunun IBAN izi yalnız kanıttadır ve kanıt silinen kişinin
        // kullanıcı adı anahtarını taşır: kimlik kuralı (ScrubMatch) kanıtı öneri kuralından önce boşaltır. Öneri kuralının tetiği
        // okunan izdir: soru yine önerisiz alt kümeye iner (kanıttan doğan IbanOtherCustomer gider, dekont kalır), revizyon bir kez
        // artar. Satır yalnız kanıt kaydında, bir kez.
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = purgedId,
            IbanHash = hash, IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-5) });
        var tx = BankTx(license, hash);
        var row = BankMatch(tx, PaymentMatchStatus.NoProposal, proposed: null, actual: null);
        (row.Layer, row.Confidence, row.Evidence, row.MatcherVersion) = (PaymentMatchLayer.None, 0m,
            $"conflict:username={BankTextNormalizer.UsernameKey("ornek_m")},iban-memory", PaymentMatcher.PersonLevelVersion);
        Decide(row, PaymentMatchDecision.Awaiting, BankAskReason.IbanOtherCustomer, BankAskReason.ReceiptOtherCustomer);
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.Id);
        (m.Decision, m.ProposedWpfCustomerId, m.Evidence).Should().Be(
            (PaymentMatchDecision.Awaiting, (Guid?)null, (string?)null), "soru kalır, kanıt gider");
        (m.AskReasons, m.DecisionRevision).Should().Be((BankAskReasons.Format([BankAskReason.ReceiptOtherCustomer]), 2),
            "kanıttan doğan IBAN nedeni gider, dekont kalır; revizyon bir kez artar");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.MatchEvidenceTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1], "satır yalnız kanıt kaydında, bir kez");
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == BankSubjectScrub.LinkedMatchTarget))
            .Should().BeFalse("kimliği boşalan satır yok");
    }

    [Fact]
    public async Task Silinen_bagin_ozetinden_gelen_onerisiz_satirin_IBAN_kaniti_de_bosalir()
    {
        // Satır düzeyi eşleştiricinin (S2b öncesi, sürüm boş) aynı durumda yazdığı satır: kullanıcı adı IG'yi, bağ TT'yi gösterdiği
        // için öneri yok, kanıt "conflict:username=…,iban-memory". IBAN izi yalnız kanıttadır ve kanıt IG'nin anahtarını taşıdığı
        // için kullanıcı adı aramasına takılmaz. Kanıt boşalır; satır yalnız kanıt kaydında sayılır.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var row = BankMatch(s.Tx, PaymentMatchStatus.NoProposal, null, null);
        row.Layer = PaymentMatchLayer.None;
        row.Confidence = 0m;
        row.Evidence = $"conflict:username={BankTextNormalizer.UsernameKey("ornek_musteri34")},iban-memory";
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.Status, m.ProposedWpfCustomerId, m.Evidence, m.MatcherVersion).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, (string?)null, (int?)null), "sürüm kalır");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.MatchEvidenceTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([1]);
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == BankSubjectScrub.LinkedMatchTarget))
            .Should().BeFalse("kimliği boşalan satır yok");
    }

    [Fact]
    public async Task Silinen_bagin_ozetinden_gelen_baska_kisinin_IBAN_izi_olmayan_onerisine_dokunulmaz()
    {
        // (koruma) Kural yalnız IBAN'dan türeyen öneriye: özetten gelen havalede başka bir kişiye kullanıcı adıyla verilmiş, IBAN
        // izi olmayan öneri (bağdan önce hesaplanmış) kalır, satıra yazılmaz. Hareketin metni özetten geldiği için gider.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var row = SeedRowFromHash(db, s, Guid.NewGuid(), $"username={BankTextNormalizer.UsernameKey("mehmet_k")}");
        row.Layer = PaymentMatchLayer.UsernameInDescription;
        row.Confidence = PaymentMatcher.UsernameConfidence;
        await db.SaveChangesAsync();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id);

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id)).Should().BeEquivalentTo(before);
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == row.BankTransactionId)).Description.Should().BeNull();
    }

    [Fact]
    public async Task Ozetin_kalan_baginin_musterisine_giden_IBAN_onerisi_kalir()
    {
        // (koruma) Özetin silinmeyen bağı varsa (dar tekil (LicenseId, IbanHash) S3b'nin göçüyle düştü; çift bağ tohumlanır) o
        // bağın müşterisine giden öneri bağdan türemiş olsa da kalır: bağ yerinde. Karşılaştırma kişi düzeyindedir (S3b planı
        // Karar 22): bağın kendi satırı kişinin üyesidir; kişinin öbür satırı ve kopyaları
        // Kalan_bag_kisinin_obur_satirindaysa_oneri_kalir_baska_kisideyse_bosalir'de. Kararsız satırda da, o müşteriye verilmiş
        // kararda da.
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var keeper = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = s.License.Id, Platform = "instagram",
            Username = "mehmet_k", UpdatedAt = DateTimeOffset.UtcNow.AddDays(-5) };
        db.WpfCustomerProjections.Add(keeper);
        var keeperBond = new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.License.Id, WpfCustomerId = keeper.Id,
            IbanHash = s.Hash, IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow };
        db.CustomerIbanMemories.Add(keeperBond);
        var row = SeedRowFromHash(db, s, keeper.Id, $"username={BankTextNormalizer.UsernameKey("mehmet_k")};iban-memory");
        var decided = SeedRowFromHash(db, s, keeper.Id, $"username={BankTextNormalizer.UsernameKey(keeper.Username)};iban-memory");
        (decided.ActualWpfCustomerId, decided.Status, decided.DecidedAt, decided.PaymentId) =
            (keeper.Id, PaymentMatchStatus.ConfirmedByHuman, DateTimeOffset.UtcNow.AddHours(-1), Guid.NewGuid());
        foreach (var seeded in new[] { row, decided })
        {
            seeded.Layer = PaymentMatchLayer.UsernameInDescription;
            seeded.Confidence = PaymentMatcher.BothConfidence;
            seeded.SupportedByIbanMemory = true;
        }
        await db.SaveChangesAsync();
        var before = await db.PaymentMatches.AsNoTracking().Where(m => m.Id == row.Id || m.Id == decided.Id)
            .ToDictionaryAsync(m => m.Id);

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        (await db.PaymentMatches.AsNoTracking().Where(m => m.Id == row.Id || m.Id == decided.Id).ToDictionaryAsync(m => m.Id))
            .Should().BeEquivalentTo(before);
        (await db.CustomerIbanMemories.AsNoTracking().Select(b => b.Id).ToListAsync()).Should().Equal([keeperBond.Id],
            "silinen kişinin bağı gider, öbür kişinin bağı kalır");
    }

    [Theory]
    [InlineData("kisinin-obur-satiri", true)]
    [InlineData("kisinin-olagan-kopyasi", true)]
    [InlineData("kisinin-gecici-kopyasi", false)]
    [InlineData("kisinin-silinmis-kopyasi", false)]
    [InlineData("baska-kisi", false)]
    public async Task Kalan_bag_kisinin_obur_satirindaysa_oneri_kalir_baska_kisideyse_bosalir(string holderKind, bool kept)
    {
        // Banka havalesi onayı S3b planı Karar 22 (tasarım §12: "dar indeks düşünce kişi düzeyine alınması S3b'de"): özetin
        // silinmeden kalan bağı kişi düzeyinde karşılaştırılır, eşleştiricinin sayım kuralıyla (IbanBondPersons). Silinen bağ
        // TT'de, öneri kişinin IG satırına (IBAN destekli v2). Kalan bağ kişinin öbür satırındaysa (aynı grup) ya da IG'nin
        // olağan kopyasındaysa (zincir asıl kayda varır) öneri kalır: eşleştirici aynı bağla aynı öneriyi yeniden üretirdi. Geçici
        // ya da silinmiş kopyadaki bağ sayılmaz, başka kişinin bağı IG'yi desteklemez: öneri boşalır. Satır düzeyinde (S3b öncesi)
        // ilk iki durumda da boşalırdı (temkinli yön, fazla boşaltma).
        using var db = NewDb();
        var s = SeedSiblingBond(db);
        var group = db.WpfCustomerProjections.Local.Single(c => c.Id == s.Ig).GroupId;
        var holder = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = s.License.Id, Platform = "youtube",
            Username = $"u_{Guid.NewGuid():N}", UpdatedAt = DateTimeOffset.UtcNow.AddDays(-5) };
        switch (holderKind)
        {
            case "kisinin-obur-satiri":
                holder.GroupId = group;
                break;
            case "kisinin-olagan-kopyasi":
                holder.MergedIntoId = s.Ig;
                break;
            case "kisinin-gecici-kopyasi":
                (holder.MergedIntoId, holder.CreatedByShopper) = (s.Ig, true);
                break;
            case "kisinin-silinmis-kopyasi":
                (holder.MergedIntoId, holder.PurgedAt) = (s.Ig, DateTimeOffset.UtcNow.AddDays(-1));
                break;
        }
        db.WpfCustomerProjections.Add(holder);
        var remaining = new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.License.Id, WpfCustomerId = holder.Id,
            IbanHash = s.Hash, IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow };
        db.CustomerIbanMemories.Add(remaining);
        var row = SeedIbanSupportedRowFromHash(db, s);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id);

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == row.Id);
        if (kept)
            m.Should().BeEquivalentTo(before, "kalan bağ önerinin kişisinde: satıra yazılmaz");
        else
            (m.Status, m.ProposedWpfCustomerId, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.Evidence).Should().Be(
                (PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false, (string?)null),
                "kalan bağ önerinin kişisini desteklemiyor: silinen bağdan türeyen öneri gider");
        (await db.CustomerIbanMemories.AsNoTracking().Select(b => b.Id).ToListAsync()).Should().Equal([remaining.Id],
            "silinen kişinin bağı gider, kalan bağ yerinde");
    }

    // ── S4 planı Karar 7, 8 ve 19: silme ödemeyi müşteri kaydıyla da bulur; IBAN bağını, eşleşmeleri ve olayları kişinin
    //    kayıtlarına birleştirilmiş kopyalarla arar (geçici kopya sınırıyla); olayın kişi alanı boşalır.

    [Fact]
    public async Task Kopyadaki_IBAN_bagi_ve_kopyayi_gosteren_karar_silmede_bulunur()
    {
        // Birleştirme bağı ve kararı asıl kayda taşır, ama taşımadan önce yazılmış (ya da S4'ten beri taşınmayan) satır eski
        // Id'de kalır. Hiçbir bağlantının göstermediği olağan kopya K2 kişinin asıl kaydına (C) birleştirilmiş: bağı ve onu
        // gösteren karar kişinindir. Bağ silinir, kararın müşterisi boşalır, ikisi de imha kaydında.
        using var db = NewDb();
        var s = SeedCopyLink(db, provisionalCopy: false, phoneProves: false);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        (await db.CustomerIbanMemories.AsNoTracking().Select(m => m.Id).ToListAsync())
            .Should().NotContain(s.MemoryOfK2, "asıl kayda birleştirilmiş kopyanın bağı kişinindir");
        var row = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.DecidedForK2);
        (row.ActualWpfCustomerId, row.Status).Should().Be(((Guid?)null, PaymentMatchStatus.ManualOnly),
            "kararın müşterisi boşalır, ölçüm sonucu durumdan okunur");
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == s.LicenseId).ToListAsync();
        records.Should().ContainSingle(r => r.Target == BankSubjectScrub.IbanMemoryTarget).Which.RowCount
            .Should().Be(3, "C'nin, K'nın ve K2'nin bağı");
        records.Should().ContainSingle(r => r.Target == BankSubjectScrub.LinkedMatchTarget).Which.RowCount
            .Should().Be(4, "C'ye ve K'ya giden üç satır ve K2'nin kararı");
    }

    [Fact]
    public async Task ShopperIdsiz_banka_satiri_WpfCustomerId_ile_bulunur_yalniz_musteri_bagi_bosalir()
    {
        // Tasarım §12 ve §2 madde 3: "Evet"in yazdığı banka satırının shopper'ı olmayabilir (müşteri kaydı bağlantısız). Satır
        // kişinin kopyasını gösterir: müşteri bağı boşalır, banka satırında zaten ad yok; tutar, tarih, referans ve onay kalır.
        using var db = NewDb();
        var s = SeedCopyLink(db, provisionalCopy: false, phoneProves: false);
        var bank = BankPaymentOf(s.LicenseId, s.K2);
        db.Payments.Add(bank);
        await db.SaveChangesAsync();
        var before = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == bank.Id);

        var result = await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var stored = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == bank.Id);
        stored.WpfCustomerId.Should().BeNull("silinen kişinin kopyasını gösteren banka ödemesi müşteri kaydına bağlı kalmaz");
        stored.Should().BeEquivalentTo(before, o => o.Excluding(p => p.WpfCustomerId).Excluding(p => p.UpdatedAt),
            "ad, referans, tutar, shopper ve onay alanlarına dokunulmaz");
        result!.PaymentsScrubbed.Should().Be(0, "kişisel alan kuralı uygulanmadı");
        result.PaymentCustomersCleared.Should().Be(1);
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == s.LicenseId).ToListAsync();
        records.Should().ContainSingle(r => r.Target == ShopperPurgeService.PaymentCustomerTarget).Which
            .Should().BeEquivalentTo(new { Action = DataDestruction.Actions.Nulled, RowCount = 1 });
        records.Should().NotContain(r => r.Target == "Payments.PersonalFields");
    }

    [Fact]
    public async Task Baska_shopperin_dekontunda_yalniz_musteri_bagi_bosalir_ad_ve_dosya_kalir()
    {
        // S4 planı Karar 8 (ii): bağlantı tablosunda (LicenseId, WpfCustomerId) tekili yok; başka bir shopper'ın dekontu silinen
        // müşteriyi gösterebilir. Dekont onun verisidir: adı, alıcı alanları, dosyası ve shopper bağı kalır, yalnız silinmiş
        // müşteri kaydını gösteren bağ boşalır.
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        var other = SeedShopper(db);
        var key = $"payments/{Guid.NewGuid():N}.pdf";
        var receipt = SeedPayment(db, other, license, key);
        (receipt.WpfCustomerId, receipt.RecipientIban, receipt.RecipientName, receipt.MediaContentType) =
            (purgedId, $"iban-{Guid.NewGuid():N}", "Alıcı Adı", "application/pdf");
        await db.SaveChangesAsync();
        var before = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id);
        var (service, storage) = Build(db);
        await storage.UploadAsync(key, [1, 2, 3], "application/pdf");

        var result = await service.PurgeAsync(shopper.Id, default);

        storage.Contains(key).Should().BeTrue("başka shopper'ın dekont dosyası silinmez");
        var stored = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id);
        stored.WpfCustomerId.Should().BeNull();
        stored.Should().BeEquivalentTo(before, o => o.Excluding(p => p.WpfCustomerId).Excluding(p => p.UpdatedAt),
            "ad, alıcı alanları, dosya, shopper bağı ve PdfPurgedAt aynen");
        (result!.PaymentsScrubbed, result.PdfsDeleted, result.PaymentCustomersCleared).Should().Be((0, 0, 1));
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == license.Id).ToListAsync();
        records.Should().ContainSingle(r => r.Target == ShopperPurgeService.PaymentCustomerTarget).Which.RowCount.Should().Be(1);
        records.Should().NotContain(r => r.Target == "Payments.PersonalFields" || r.Target == ShopperPurgeService.MediaTarget);
    }

    [Fact]
    public async Task ShopperIdsiz_dekont_WpfCustomerId_ile_bulunur_ad_medya_ve_R2_silinir()
    {
        // S4 planı Karar 8 (iii): eski WhatsApp akışının dekontunda shopper yok (ShopperId boş); müşterisi silinen kişinin kopyası.
        // Satırın tek kişisi silinen müşteridir: 2. adımın bütün kuralı uygulanır (ad, alıcı ve medya alanları, müşteri bağı,
        // depodaki dosya). Sayım 2. adımın hedefleriyle; ayrı müşteri bağı kaydı yok.
        using var db = NewDb();
        var s = SeedCopyLink(db, provisionalCopy: false, phoneProves: false);
        var key = $"payments/{Guid.NewGuid():N}.pdf";
        var legacy = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ShopperId = null, Source = PaymentSource.Receipt, WpfCustomerId = s.K2,
            PayerName = "Örnek Müşteri", ReferansNo = "REF-9", Amount = 100m, RecipientIban = $"iban-{Guid.NewGuid():N}",
            RecipientName = "Alıcı Adı", MediaObjectKey = key, MediaContentType = "application/pdf",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-40), UpdatedAt = DateTimeOffset.UtcNow.AddDays(-40),
        };
        db.Payments.Add(legacy);
        await db.SaveChangesAsync();
        var (service, storage) = Build(db);
        await storage.UploadAsync(key, [1, 2, 3], "application/pdf");

        var result = await service.PurgeAsync(s.Shopper.Id, default);

        storage.Contains(key).Should().BeFalse("silinen kişinin dekont dosyası depodan silinir");
        var stored = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == legacy.Id);
        (stored.PayerName, stored.RecipientIban, stored.RecipientName, stored.MediaObjectKey, stored.MediaContentType,
                stored.WpfCustomerId)
            .Should().Be(("", (string?)null, (string?)null, (string?)null, (string?)null, (Guid?)null));
        stored.PdfPurgedAt.Should().NotBeNull("dosya silindi");
        (stored.ShopperId, stored.ReferansNo, stored.Amount).Should().Be(((Guid?)null, "REF-9", 100m), "mali alanlar kalır");
        (result!.PaymentsScrubbed, result.PdfsDeleted, result.PaymentCustomersCleared).Should().Be((1, 1, 0));
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == s.LicenseId).ToListAsync();
        records.Should().ContainSingle(r => r.Target == "Payments.PersonalFields").Which.RowCount.Should().Be(1);
        records.Should().ContainSingle(r => r.Target == ShopperPurgeService.MediaTarget).Which.RowCount.Should().Be(1);
        records.Should().NotContain(r => r.Target == ShopperPurgeService.PaymentCustomerTarget);
    }

    [Fact]
    public async Task Olaylarin_musterisi_kopyalarla_bosalir_baska_musterinin_olayi_kalir()
    {
        // S4 planı Karar 7 (S3a satır 623, S3b satır 503): karar olayı müşteriyi taşır; silme olayı silmez (ölçüm ve geri almanın
        // kaybeden ayrımı), kişi alanını boşaltır. Kişinin asıl kaydı, bağlantının kopyası ve asıl kayda birleştirilmiş kopya
        // aranır; altı tür de. Başka müşterinin, başka lisansın olayı ve müşteri taşımayan kargo olayı kalır.
        using var db = NewDb();
        var s = SeedCopyLink(db, provisionalCopy: false, phoneProves: false);
        var otherLicense = SeedLicense(db);
        var purged = new[]
        {
            EventOf(s.LicenseId, BankDecisionActions.Evaluated, s.K2),
            EventOf(s.LicenseId, BankDecisionActions.Reevaluated, s.K),
            EventOf(s.LicenseId, BankDecisionActions.Confirmed, s.C),
            EventOf(s.LicenseId, BankDecisionActions.Declined, s.K2),
            EventOf(s.LicenseId, BankDecisionActions.Reverted, s.C),
            EventOf(s.LicenseId, BankDecisionActions.ReceiptClosed, s.K2),
        };
        var keptIds = new[]
        {
            EventOf(s.LicenseId, BankDecisionActions.Confirmed, Guid.NewGuid()),
            EventOf(otherLicense.Id, BankDecisionActions.Confirmed, s.C),
            EventOf(s.LicenseId, BankDecisionActions.ShipmentBound, null),
        }.Select(e => { db.BankDecisionEvents.Add(e); return e.Id; }).ToList();
        db.BankDecisionEvents.AddRange(purged);
        await db.SaveChangesAsync();
        var kept = await db.BankDecisionEvents.AsNoTracking().Where(e => keptIds.Contains(e.Id)).ToListAsync();
        var purgedIds = purged.Select(p => p.Id).ToList();
        var purgedBefore = await db.BankDecisionEvents.AsNoTracking().Where(e => purgedIds.Contains(e.Id)).ToListAsync();

        var result = await Build(db).Service.PurgeAsync(s.Shopper.Id, default);

        var stored = await db.BankDecisionEvents.AsNoTracking().ToDictionaryAsync(e => e.Id);
        foreach (var e in purgedBefore)
        {
            stored[e.Id].WpfCustomerId.Should().BeNull(e.Action);
            stored[e.Id].Should().BeEquivalentTo(e, o => o.Excluding(x => x.WpfCustomerId),
                "olay kalır: eylem, an, hareket, ödeme ve ayrıntı aynen ({0})", e.Action);
        }
        foreach (var e in kept)
            stored[e.Id].Should().BeEquivalentTo(e, "başka müşterinin, başka lisansın ve kargonun olayı ({0})", e.Action);
        result!.DecisionEventsCleared.Should().Be(6);
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.Target == BankSubjectScrub.DecisionEventCustomerTarget)
                .ToListAsync())
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                LicenseId = (Guid?)s.LicenseId, Action = DataDestruction.Actions.Nulled, RowCount = 6,
                Trigger = DataDestruction.Triggers.ShopperPurge, SubjectId = (Guid?)s.Shopper.Id,
            });
    }

    [Fact]
    public async Task Tekrar_silme_bos_alanlari_saymaz()
    {
        // Tekrarlanan silme boşalmış müşteri bağını ve olay kişi alanını yeniden saymaz (adım 2'nin kuralı): kalıcı kayıt silmeyi
        // iki kez yapılmış göstermesin. İlk silme bağlantıyı siler; ikinci silme aynı kimlik kümesine ulaşsın diye bağlantı
        // yeniden eklenir (yoksa hiçbir şey aranmaz, test boşuna geçerdi).
        using var db = NewDb();
        var s = SeedCopyLink(db, provisionalCopy: false, phoneProves: false);
        db.Payments.Add(BankPaymentOf(s.LicenseId, s.C));
        db.BankDecisionEvents.Add(EventOf(s.LicenseId, BankDecisionActions.Confirmed, s.K2));
        await db.SaveChangesAsync();
        var service = Build(db).Service;
        List<DataDestructionRecord> Records() => db.DataDestructionRecords.AsNoTracking()
            .Where(r => r.Target == ShopperPurgeService.PaymentCustomerTarget
                || r.Target == BankSubjectScrub.DecisionEventCustomerTarget)
            .ToList();

        await service.PurgeAsync(s.Shopper.Id, default);
        var first = Records();
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = s.Shopper.Id, LicenseId = s.LicenseId, Platform = "tiktok", Username = "ornek_k",
            WpfCustomerId = s.K, JoinedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        await service.PurgeAsync(s.Shopper.Id, default);

        Records().Should().BeEquivalentTo(first, "tekrarlanan silmede boşaltılacak müşteri bağı ve olay kişi alanı kalmadı");
    }

    [Fact]
    public async Task TL_disi_havale_kullanici_adi_aramasina_girmez()
    {
        // (koruma; S4 planı Karar 8 sonucu: sorgu 5 yalnız TL gösterdi, arama genişlemez) Eşleştirici TL/TRY dışı havaleye öneri
        // ve kullanıcı adı kanıtı yazmaz ("excluded:currency"): açıklaması silinen kişinin kullanıcı adını taşısa da silmenin
        // kullanıcı adı aramasına girmez. Açıklaması eşleşmeyen açıklamanın saklamasıyla gider.
        using var db = NewDb();
        var (shopper, license, _) = SeedLinkedShopper(db);
        var tx = BankTx(license);
        tx.Currency = "USD";
        var row = BankMatch(tx, PaymentMatchStatus.NoProposal, null, null);
        (row.Layer, row.Confidence, row.Evidence) = (PaymentMatchLayer.None, 0m, $"excluded:{PaymentMatcher.CurrencyExclusion}");
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id);

        await Build(db).Service.PurgeAsync(shopper.Id, default);

        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id)).Description.Should().Be("HAVALE ornek_m");
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id)).Should().BeEquivalentTo(before);
        (await db.DataDestructionRecords.AsNoTracking().AnyAsync(r => r.Target == BankSubjectScrub.TransactionTextTarget))
            .Should().BeFalse();
    }

    [Fact]
    public async Task Ikinci_asama_b_silinen_bagin_hareketlerini_secmez_aciklama_bos()
    {
        // (koruma; S4 planı Karar 19, S3b satır 503) Kısmi silmede (özetin bağlarından yalnız silinen kişininki gider) taramanın
        // 2. aşamasının (b) kolu tetiklenmez: silme bağın özetli hareketlerinin açıklamasını boşaltır, 2. aşama açıklaması
        // silinmiş hareketi seçmez. Satır yeniden hesaplanmaz, silmenin bıraktığı hâlde kalır. Lisansın eşleştirmeye açık Obifin
        // bağlantısı var: tarama lisansa bakar.
        using var db = NewDb();
        var (shopper, license, purgedId) = SeedLinkedShopper(db);
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
            Status = ObifinConnectionStatus.Verified, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = purgedId,
            IbanHash = hash, IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-10) });
        var otherId = Guid.NewGuid();
        db.WpfCustomerProjections.Add(new WpfCustomerProjection { Id = otherId, LicenseId = license.Id, Platform = "youtube",
            Username = "baska_kisi55", UpdatedAt = DateTimeOffset.UtcNow.AddDays(-10) });
        var tx = BankTx(license, hash);
        var row = BankMatch(tx, PaymentMatchStatus.Proposed, otherId, null);
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();

        await Build(db).Service.PurgeAsync(shopper.Id, default);
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id)).DescriptionPurgedAt
            .Should().NotBeNull("silinen bağın özetli hareketinin açıklaması silmede boşalır");
        var afterPurge = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id);

        await BankServiceGraph.Build(db).Sweep.RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id))
            .Should().BeEquivalentTo(afterPurge, "2. aşama açıklaması silinmiş hareketi seçmez: satır yeniden hesaplanmaz");
    }

    [Fact]
    public async Task Baska_shopperin_gecici_kopyasi_asil_kayda_birlesmis_olsa_da_bagi_karari_olayi_ve_dekont_bagi_kalir()
    {
        // (koruma; S4 planı Karar 8'in geçici kopya sınırı) Kopya araması geçici (CreatedByShopper) kopyayı yalnız silinen
        // shopper'ın açtığı kopyaysa alır: kopyanın (Platform, IdentityKey)'i silinen shopper'ın o lisanstaki müşterili bir
        // bağlantısınınki ve lisansta başka bir shopper'ın aynı anahtarlı bağlantısı yok. Kollar ayrı lisanslarda.
        using var db = NewDb();
        var (service, storage) = Build(db);
        var stale = DateTimeOffset.UtcNow.AddDays(-5);
        WpfCustomerProjection Projection(License license, string platform, string username, Guid? mergedInto = null)
        {
            var p = new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, Platform = platform, Username = username, MergedIntoId = mergedInto,
                CreatedByShopper = mergedInto is not null, UpdatedAt = stale,
            };
            db.WpfCustomerProjections.Add(p);
            return p;
        }
        void Link(Shopper shopper, License license, string platform, string username, Guid? customer, bool left = false)
            => db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = platform, Username = username,
                WpfCustomerId = customer, JoinedAt = stale, LeftAt = left ? stale.AddDays(1) : null,
            });
        Guid Bond(License license, Guid customer)
        {
            var bond = new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = customer,
                IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", IbanMasked = "TR12…345",
                LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = stale,
            };
            db.CustomerIbanMemories.Add(bond);
            return bond.Id;
        }

        // Kol 1 (aynı anahtar, kanıtsız devralmanın sonucu): S2 (TT, x) ile kaydolup K2'yi açtı; yayıncının W (TT, x) yazımı K2'yi
        // devraldı, kanıt tutmadı, S2'nin bağlantısı boşaldı. S1 sonra (TT, x) ile W'ye kanıtlandı. K2'deki bağ, karar, olay ve
        // dekont bağı S2'nindir. K1 (TT, x) de W'ye birleşmiş geçici kayıt (at-twins ya da A5c öncesi yol): o da kalır (bedel).
        var l1 = SeedLicense(db);
        var (s1, s2) = (SeedShopper(db), SeedShopper(db));
        var x = $"u_{Guid.NewGuid():N}";
        var w = Projection(l1, "tiktok", x);
        var k2 = Projection(l1, "tiktok", x, w.Id);
        var k1 = Projection(l1, "tiktok", x, w.Id);
        Link(s2, l1, "tiktok", x, null);
        Link(s1, l1, "tiktok", x, w.Id);
        var (bondK2, bondK1) = (Bond(l1, k2.Id), Bond(l1, k1.Id));
        var decisionTx = BankTx(l1);
        var decision = BankMatch(decisionTx, PaymentMatchStatus.ManualOnly, null, k2.Id);
        decision.Decision = PaymentMatchDecision.Approved;
        db.BankTransactions.Add(decisionTx);
        db.PaymentMatches.Add(decision);
        var k2Event = EventOf(l1.Id, BankDecisionActions.Confirmed, k2.Id);
        db.BankDecisionEvents.Add(k2Event);
        var key = $"payments/{Guid.NewGuid():N}.pdf";
        var s2Receipt = SeedPayment(db, s2, l1, key);
        s2Receipt.WpfCustomerId = k2.Id;
        await storage.UploadAsync(key, [1, 2, 3], "application/pdf");

        // Kol 2 (anahtarın iki boyutu): S3'ün (TT, ad) bağlantısı C'yi gösterir. K1b (TT, ad), K3 (TT, "@ad"; at-twins'in
        // ulaştırdığı durum) ve K4 (IG, ad) C'ye birleşmiş geçici kayıtlar; K3'ün ve K4'ün anahtarını hiçbir bağlantı taşımaz.
        var l2 = SeedLicense(db);
        var s3 = SeedShopper(db);
        var ad = $"s_{Guid.NewGuid():N}";
        var c = Projection(l2, "tiktok", ad);
        Link(s3, l2, "tiktok", ad, c.Id);
        var bondK1b = Bond(l2, Projection(l2, "tiktok", ad, c.Id).Id);
        var bondK3 = Bond(l2, Projection(l2, "tiktok", "@" + ad, c.Id).Id);
        var bondK4 = Bond(l2, Projection(l2, "instagram", ad, c.Id).Id);

        // Kol 3 (sahte hesap kenarı): K5 (TT, ad5) C2'ye birleşmiş geçici kayıt, açanın bağlantısı yok (hesabı silinmiş). S4'ün
        // beklemedeki (müşterisiz) (TT, ad5) bağlantısı ve ayrılmış müşterili (TT, ad4) bağlantısı; ikincisi C2'yi gösterir.
        var l3 = SeedLicense(db);
        var s4 = SeedShopper(db);
        var (ad4, ad5) = ($"a_{Guid.NewGuid():N}", $"b_{Guid.NewGuid():N}");
        var c2 = Projection(l3, "tiktok", ad4);
        var bondK5 = Bond(l3, Projection(l3, "tiktok", ad5, c2.Id).Id);
        Link(s4, l3, "tiktok", ad5, null);
        Link(s4, l3, "tiktok", ad4, c2.Id, left: true);

        // Kol 4 ve 5 (Kol 1'in düzeni, öbür shopper'ın bağlantısının iki biçimi): başka shopper'ın aynı anahtarlı bağlantısı
        // durumu ne olursa olsun sayılır. Kol 4: S6'nın (TT, y) bağlantısı ayrılmış (LeftAt dolu). Kol 5: S8'in bağlantısı harf
        // farklı (büyük İ; A5c öncesi "İrem"/"irem" kalıbı), anahtarı IdentityKeyOf ile aynı. İkisinde de K'nin bağı kalır.
        // Ayrılmış bağlantıyı süzen uygulamada Kol 4, ham kullanıcı adını karşılaştıranda Kol 5 kırmızı.
        var l4 = SeedLicense(db);
        var (s5, s6) = (SeedShopper(db), SeedShopper(db));
        var y = $"v_{Guid.NewGuid():N}";
        var w4 = Projection(l4, "tiktok", y);
        var bondLeft = Bond(l4, Projection(l4, "tiktok", y, w4.Id).Id);
        Link(s6, l4, "tiktok", y, null, left: true);
        Link(s5, l4, "tiktok", y, w4.Id);
        var l5 = SeedLicense(db);
        var (s7, s8) = (SeedShopper(db), SeedShopper(db));
        var rest = $"{Guid.NewGuid():N}";
        var w5 = Projection(l5, "tiktok", "i" + rest);
        var bondCase = Bond(l5, Projection(l5, "tiktok", "i" + rest, w5.Id).Id);
        Link(s8, l5, "tiktok", "İ" + rest, null);
        Link(s7, l5, "tiktok", "i" + rest, w5.Id);
        await db.SaveChangesAsync();
        var receiptBefore = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == s2Receipt.Id);

        await service.PurgeAsync(s1.Id, default);
        await service.PurgeAsync(s3.Id, default);
        await service.PurgeAsync(s4.Id, default);
        await service.PurgeAsync(s5.Id, default);
        await service.PurgeAsync(s7.Id, default);

        var bonds = await db.CustomerIbanMemories.AsNoTracking().Select(b => b.Id).ToListAsync();
        bonds.Should().Contain(bondK2, "kol 1: başka shopper'ın geçici kopyasının bağı");
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == decision.Id)).ActualWpfCustomerId
            .Should().Be(k2.Id, "kol 1: başka shopper'ın kararı");
        (await db.BankDecisionEvents.AsNoTracking().SingleAsync(e => e.Id == k2Event.Id)).WpfCustomerId
            .Should().Be(k2.Id, "kol 1: başka shopper'ın olayı");
        (await db.Payments.AsNoTracking().SingleAsync(p => p.Id == s2Receipt.Id))
            .Should().BeEquivalentTo(receiptBefore, "kol 1: başka shopper'ın dekontu ve müşteri bağı");
        storage.Contains(key).Should().BeTrue("kol 1: başka shopper'ın dekont dosyası");
        bonds.Should().Contain(bondK1, "kol 1: aynı anahtarı başka shopper da beyan etti, kendi geçici kopyası da girmez (bedel)");
        bonds.Should().NotContain(bondK1b, "kol 2: silinen shopper'ın açtığı geçici kopya (anahtarı bağlantısınınki)");
        bonds.Should().Contain(bondK3, "kol 2: anahtarı farklı (kullanıcı adı)");
        bonds.Should().Contain(bondK4, "kol 2: anahtarı farklı (platform)");
        bonds.Should().Contain(bondK5, "kol 3: beklemedeki bağlantının anahtarı ölçüte girmez");
        bonds.Should().Contain(bondLeft, "kol 4: başka shopper'ın ayrılmış bağlantısı da aynı anahtarı taşır");
        bonds.Should().Contain(bondCase, "kol 5: başka shopper'ın harf farklı bağlantısı da aynı anahtarı taşır");
    }
}
