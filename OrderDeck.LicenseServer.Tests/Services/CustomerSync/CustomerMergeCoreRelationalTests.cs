using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Birleştirme çekirdeği <see cref="CustomerMergeCore.ApplyMergeAsync"/> (yazım düzeltme spec 2026-12-22 §7, §10):
/// asıl kayıt parametredir, birimler alan kuralından çıkarılabilir, asıl kayıt istenirse kopyadan önce ayrı bir
/// kayıtla yazılır. Gerçek SQL Server şart: ChangeSeq rowversion'dır (InMemory'de hep 0) ve siparişin SyncVersion
/// jetonu UPDATE'in WHERE'inde durur. Şema bugünkü (B1 tekil indeksi dahil): T ve R'nin anahtarları farklıdır.
/// Çekirdek DI'dan alınır ve çağıranın işleminde koşar; son kaydı çağıran yapar (uç ve iş gibi).
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class CustomerMergeCoreRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private RelationalApiFactory _factory = null!;

    public CustomerMergeCoreRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync() => _factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Lisans tohumu (CustomerIdentityMergeJobTests deseni); değerler üretilmiş.</summary>
    private static async Task<Guid> NewLicenseAsync(LicenseDbContext db)
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"musteri-{Guid.NewGuid():N}@example.test",
            Name = "Birleştirme Çekirdeği Testi",
            PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var license = new License
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            LicenseKey = "cmc-" + Guid.NewGuid().ToString("N")[..12],
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddYears(1),
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    private static WpfCustomerProjection Row(Guid licenseId, string username, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(), LicenseId = licenseId, Platform = "instagram", Username = username,
        UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1),
    };

    private static Order OrderOf(WpfCustomerProjection customer, int syncVersion) => new()
    {
        Id = Guid.NewGuid(), LicenseId = customer.LicenseId, CustomerId = customer.Id.ToString("N"),
        Platform = customer.Platform, Username = customer.Username, MessageText = "A1", Price = 10m,
        AddedAt = DateTimeOffset.UtcNow.AddDays(-2), UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2),
        SyncVersion = syncVersion,
    };

    /// <summary>Tohum: lisans ve verilen satırlar (satırlar lisans Id'sini kurucudan alır).</summary>
    private async Task<Guid> SeedAsync(Func<Guid, IEnumerable<object>> rows)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var licenseId = await NewLicenseAsync(db);
        db.AddRange(rows(licenseId));
        await db.SaveChangesAsync();
        return licenseId;
    }

    /// <summary>Asıl kayıt ve kopyalar izlenen örnekler olarak okunur; çekirdek çağıranın açık işleminde koşar,
    /// son kaydı ve commit'i çağıran yapar.</summary>
    private async Task<CustomerIdentityMerger.RepointCounts> MergeAsync(
        Guid licenseId, Guid canonicalId, IReadOnlyList<Guid> copyIds, CustomerMergeOptions options)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var core = scope.ServiceProvider.GetRequiredService<CustomerMergeCore>();
        var canonical = await db.WpfCustomerProjections.IgnoreQueryFilters().SingleAsync(p => p.Id == canonicalId);
        var copies = new List<WpfCustomerProjection>();
        foreach (var id in copyIds)
            copies.Add(await db.WpfCustomerProjections.IgnoreQueryFilters().SingleAsync(p => p.Id == id));

        await using var tx = await db.Database.BeginTransactionAsync();
        var counts = await core.ApplyMergeAsync(licenseId, canonical, copies, options, default);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return counts;
    }

    private async Task<WpfCustomerProjection> ReadAsync(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == id);
    }

    [Fact]
    public async Task Cikarilan_birim_daha_yeni_damgayla_da_asil_kayda_yazilmaz()
    {
        var t0 = DateTimeOffset.UtcNow.AddDays(-10);
        WpfCustomerProjection real = null!, wrong = null!;
        var licenseId = await SeedAsync(lic =>
        {
            real = Row(lic, "ornek_hesap");
            (real.DisplayName, real.DisplayNameChangedAt) = ("sohbet takma adı", t0);
            (real.WhatsAppConsent, real.WhatsAppConsentChangedAt) = (false, t0);
            wrong = Row(lic, "ornekhesap");
            // İki birimde de T'nin damgası daha yeni: damga kuralı ikisini de R'ye yazardı.
            (wrong.DisplayName, wrong.DisplayNameChangedAt) = ("form takma adı", t0.AddDays(1));
            (wrong.WhatsAppConsent, wrong.WhatsAppConsentChangedAt) = (true, t0.AddDays(1));
            return [real, wrong];
        });

        await MergeAsync(licenseId, real.Id, [wrong.Id], new CustomerMergeOptions(Exclude: CustomerFieldUnits.DisplayName));

        var r = await ReadAsync(real.Id);
        r.DisplayName.Should().Be("sohbet takma adı", "çıkarılan birim daha yeni damgayla da yazılmaz");
        r.DisplayNameChangedAt.Should().Be(t0);
        r.WhatsAppConsent.Should().BeTrue("çıkarılmayan birim damga kuralıyla T'den gelir");
        r.WhatsAppConsentChangedAt.Should().Be(t0.AddDays(1));
        var t = await ReadAsync(wrong.Id);
        t.MergedIntoId.Should().Be(real.Id);
        t.DisplayName.Should().BeNull("kopyanın kişisel alanları boşaltılır");
    }

    [Fact]
    public async Task Kopyanin_eski_kopyalari_asil_kayda_duzlesir()
    {
        WpfCustomerProjection real = null!, wrong = null!, olderCopy = null!;
        var licenseId = await SeedAsync(lic =>
        {
            real = Row(lic, "ornek_hesap");
            wrong = Row(lic, "ornekhesap");
            // T'nin eski kopyası (harf farkı; kopya B1 indeksinin dışında).
            olderCopy = Row(lic, "Ornekhesap");
            olderCopy.MergedIntoId = wrong.Id;
            return [real, wrong, olderCopy];
        });

        await MergeAsync(licenseId, real.Id, [wrong.Id], new CustomerMergeOptions());

        (await ReadAsync(wrong.Id)).MergedIntoId.Should().Be(real.Id);
        (await ReadAsync(olderCopy.Id)).MergedIntoId.Should().Be(real.Id, "zincir kalmaz: eski kopya doğrudan R'yi gösterir");
    }

    [Theory]
    [InlineData("T-kucuk")]
    [InlineData("R-kucuk")]
    public async Task SaveCanonicalFirst_ile_kopyanin_ChangeSeqi_asildan_buyuktur(string smallerKey)
    {
        // Tek SaveChanges'te EF'in aynı tablodaki UPDATE sırası (bugün anahtar sırası) bir EF ayrıntısıdır, bu ağaçta sabit
        // değildir: test iki Id sırasında da koşar. Seçenek olmasa sıralardan birinde R, T'den sonra yazılır ve ChangeSeq'i
        // büyük olurdu (bugün T'nin anahtarı küçükken). Seçenekle R her sırada ayrı kayıtta önce yazılır; her bilgisayar R'yi
        // T'nin yönlendirmesinden önce alır (spec §10 adım 5).
        var (smaller, larger) = OrderedIds();
        var (wrongId, realId) = smallerKey == "T-kucuk" ? (smaller, larger) : (larger, smaller);
        var phone = TestPhone.NewE164();
        WpfCustomerProjection real = null!, wrong = null!;
        var licenseId = await SeedAsync(lic =>
        {
            real = Row(lic, "ornek_hesap", realId);
            wrong = Row(lic, "ornekhesap", wrongId);
            // T'nin damgalı telefonu R'nin boş telefonuna yazılır: R bu birleştirmede gerçekten yazılır.
            (wrong.Phone, wrong.PhoneChangedAt) = (phone, DateTimeOffset.UtcNow.AddHours(-1));
            return [real, wrong];
        });
        var realSeqBefore = (await ReadAsync(realId)).ChangeSeq;

        await MergeAsync(licenseId, realId, [wrongId], new CustomerMergeOptions(SaveCanonicalFirst: true));

        var r = await ReadAsync(realId);
        var t = await ReadAsync(wrongId);
        r.Phone.Should().Be(phone);
        r.ChangeSeq.Should().BeGreaterThan(realSeqBefore, "R bu birleştirmede yazıldı");
        t.MergedIntoId.Should().Be(realId);
        t.ChangeSeq.Should().BeGreaterThan(r.ChangeSeq, "R, T'nin yönlendirmesinden önce yazılır");
    }

    [Fact]
    public async Task Siparis_ve_dosyalar_tasinir_SyncVersion_degismez()
    {
        // İki kopya: dönen sayı kopyaların toplamıdır.
        WpfCustomerProjection real = null!, wrong = null!, otherWrong = null!;
        Order first = null!, second = null!;
        Shipment shipment = null!;
        var licenseId = await SeedAsync(lic =>
        {
            real = Row(lic, "ornek_hesap");
            wrong = Row(lic, "ornekhesap");
            otherWrong = Row(lic, "ornek.hesap");
            first = OrderOf(wrong, syncVersion: 3);
            second = OrderOf(otherWrong, syncVersion: 3);
            shipment = new Shipment
            {
                Id = Guid.NewGuid(), LicenseId = lic, CustomerId = wrong.Id.ToString("N"),
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2), UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            };
            return [real, wrong, otherWrong, first, second, shipment];
        });

        var counts = await MergeAsync(licenseId, real.Id, [wrong.Id, otherWrong.Id], new CustomerMergeOptions());

        counts.Orders.Should().Be(2);
        counts.Shipments.Should().Be(1);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var orders = await db.Orders.AsNoTracking().Where(o => o.LicenseId == licenseId).ToListAsync();
        orders.Should().HaveCount(2);
        orders.Should().OnlyContain(o => o.CustomerId == real.Id.ToString("N"));
        orders.Should().OnlyContain(o => o.SyncVersion == 3, "SyncVersion artırılmaz");
        orders.Single(o => o.Id == first.Id).Username.Should().Be("ornekhesap", "siparişin adı tarihî kayıttır");
        (await db.Shipments.AsNoTracking().SingleAsync(s => s.Id == shipment.Id)).CustomerId
            .Should().Be(real.Id.ToString("N"));
    }

    /// <summary>İki Id, EF'in anahtar karşılaştırmasına (<see cref="Guid.CompareTo(Guid)"/>) göre küçükten büyüğe.</summary>
    private static (Guid Smaller, Guid Larger) OrderedIds()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        return a.CompareTo(b) < 0 ? (a, b) : (b, a);
    }
}
