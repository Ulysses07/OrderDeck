using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Domain;

public class WpfCustomerProjectionTests
{
    private static LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"wpfproj-{Guid.NewGuid():N}")
            .Options);

    [Fact]
    public async Task Roundtrip_with_nullable_identity_fields()
    {
        await using var db = NewDb();
        var id = Guid.NewGuid();
        var licenseId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = id,
            LicenseId = licenseId,
            Platform = "tiktok",
            Username = "@tt_user",
            FullName = null,
            Phone = null,
            Address = null,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();

        var loaded = await db.WpfCustomerProjections.SingleAsync(c => c.Id == id);
        loaded.Platform.Should().Be("tiktok");
        loaded.FullName.Should().BeNull();
    }

    [Fact]
    public void LicenseId_Platform_Username_combo_indexed_for_match()
    {
        using var db = NewDb();
        var entityType = db.Model.FindEntityType(typeof(WpfCustomerProjection))!;
        entityType.GetIndexes().Should().Contain(i =>
            i.Properties.Count == 3
            && i.Properties.Any(p => p.Name == nameof(WpfCustomerProjection.LicenseId))
            && i.Properties.Any(p => p.Name == nameof(WpfCustomerProjection.Platform))
            && i.Properties.Any(p => p.Name == nameof(WpfCustomerProjection.Username)),
            "sipariş eşleşmesi için (LicenseId, Platform, Username) sorgulanacak");
    }

    [Fact]
    public void IdentityKey_Username_setter_ile_otomatik_turetilir()
    {
        var p = new WpfCustomerProjection { Username = "  Ornek.Musteri " };
        p.IdentityKey.Should().Be("ornek.musteri");
    }

    [Theory]
    // Kırpma + küçük harf (temel durum).
    [InlineData("  Ornek.Musteri ", "ornek.musteri")]
    // Türkçe büyük 'İ' (U+0130): .NET ToLowerInvariant bunu DEĞİŞTİRMEZ,
    // Replace('İ','i') ile SQL LOWER'ın verdiği sonuca (her collation'da 'i')
    // eşitleniyor — asıl prod bulgusu bu.
    [InlineData("MELİKE", "melike")]
    // ASCII 'I' invariant kültürde düz 'i'ye döner (tr-TR'nin 'ı'sına DEĞİL) —
    // bu metot bilerek invariant, kültüre bağlı belirsizlik istemiyor.
    [InlineData("ISIK", "isik")]
    // Zaten küçük harf noktasız 'ı' (U+0131) DEĞİŞMEDEN kalır — yalnız İ
    // düzeltiliyor, dotless ı'ya dokunulmuyor.
    [InlineData("ışık", "ışık")]
    // 'Ş' invariant altında da doğru küçülüyor, özel işlem gerekmiyor.
    [InlineData("ŞULE", "şule")]
    public void IdentityKeyOf_kirpar_kucultur_ve_Turkce_I_noktasini_esitler(string input, string expected)
        => WpfCustomerProjection.IdentityKeyOf(input).Should().Be(expected);

    [Fact]
    public void ScrubPersonal_kisisel_alanlari_bosaltir_is_notunu_ve_kara_listeyi_birakir()
    {
        var phone = "+9055" + Random.Shared.Next(10_000_000, 99_999_999);
        var blacklistedAt = DateTimeOffset.UtcNow.AddDays(-3);
        var p = new WpfCustomerProjection
        {
            Platform = "tiktok", Username = "ayse",
            FullName = "Ayşe", DisplayName = "ayşe🌸", Phone = phone,
            Address = "Adres", City = "İzmir", District = "Bornova",
            Email = "a@example.test", TcknProtected = "x", Notes = "not",
            WhatsAppConsent = true, SmsConsent = true,
            IsBlacklisted = true, BlacklistReason = "sebep", BlacklistedAt = blacklistedAt,
        };

        p.ScrubPersonal();

        p.FullName.Should().BeNull(); p.DisplayName.Should().BeNull();
        p.Phone.Should().BeNull(); p.Address.Should().BeNull();
        p.City.Should().BeNull(); p.District.Should().BeNull();
        p.Email.Should().BeNull(); p.TcknProtected.Should().BeNull();
        p.WhatsAppConsent.Should().BeFalse(); p.SmsConsent.Should().BeFalse();

        // KVKK politikası (CustomerRepository.ScrubAssignments'in belgelediği
        // aynı karar): işletme notu ve sahtekârlık koruması BİLEREK kalır,
        // tombstone ScrubPersonal'ın işi değil (bkz. MarkPurged).
        p.Notes.Should().Be("not");
        p.IsBlacklisted.Should().BeTrue();
        p.BlacklistReason.Should().Be("sebep");
        p.BlacklistedAt.Should().Be(blacklistedAt);
        p.PurgedAt.Should().BeNull();
        p.Username.Should().Be("ayse");
    }

    /// <summary>
    /// KVKK silmesi fatura bloğunun sekiz değerini boşaltır (şahıs şirketinin vergi nosu TC kimlik nosudur, bölüm kişisel
    /// veri gibi işlenir; spec 2026-12-23 §9-§10). Damgaya dokunmaz: öbür birimlerdeki bugünkü desen.
    /// </summary>
    [Fact]
    public void ScrubPersonal_fatura_blogunu_bosaltir_damgayi_birakir()
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var p = new WpfCustomerProjection
        {
            Platform = "instagram", Username = "ornek_hesap",
            InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumberProtected = $"CfDJ8{Guid.NewGuid():N}",
            InvoiceTaxOffice = "Kadıköy", InvoiceEInvoiceDeclared = true, InvoiceAddressSameAsShipping = false,
            InvoiceCity = "İzmir", InvoiceDistrict = "Bornova", InvoiceAddress = "Fatura Cd. 1", InvoiceChangedAt = at,
        };

        p.ScrubPersonal();

        p.InvoiceTitle.Should().BeNull();
        p.InvoiceTaxNumberProtected.Should().BeNull();
        p.InvoiceTaxOffice.Should().BeNull();
        p.InvoiceEInvoiceDeclared.Should().BeNull();
        p.InvoiceAddressSameAsShipping.Should().BeNull();
        p.InvoiceCity.Should().BeNull();
        p.InvoiceDistrict.Should().BeNull();
        p.InvoiceAddress.Should().BeNull();
        p.InvoiceChangedAt.Should().Be(at, "ScrubPersonal damgaya dokunmaz");
    }

    /// <summary>
    /// KVKK silmesinin liste çifti (spec 2026-12-23 §9): <see cref="WpfCustomerProjection.ScrubPersonal"/>'ın boşalttığı
    /// değerler ile <see cref="CustomerSyncFields.WithoutScrubbedUnits"/>'in boşalttıkları aynı küme. Biri güncellenip öbürü
    /// unutulursa silinmiş kaynaktaki "damgalı boş" o birimde bilinçli silme sayılır ve hedefin verisini siler (ya da
    /// silinmesi gereken değer taşınır). Damgalar karşılaştırılmaz: ScrubPersonal onlara dokunmaz, WithoutScrubbedUnits
    /// değerle birlikte boşaltır.
    /// </summary>
    [Fact]
    public void ScrubPersonal_ve_WithoutScrubbedUnits_ayni_degerleri_bosaltir()
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var phone = TestPhone.NewE164();
        var groupId = $"g-{Guid.NewGuid():N}";
        var tckn = $"CfDJ8{Guid.NewGuid():N}";
        var taxNumber = $"CfDJ8{Guid.NewGuid():N}";
        WpfCustomerProjection Full() => new()
        {
            Platform = "instagram", Username = "ornek_hesap",
            FullName = "Örnek Müşteri", FullNameChangedAt = at, DisplayName = "ornek_takma", DisplayNameChangedAt = at,
            GroupId = groupId, GroupIdChangedAt = at,
            Address = "Örnek Mah. 1", City = "İzmir", District = "Bornova", AddressChangedAt = at,
            RecipientPaysActive = true, RecipientPaysChangedAt = at,
            Phone = phone, PhoneChangedAt = at, Email = "ornek@example.test", EmailChangedAt = at,
            TcknProtected = tckn, TcknChangedAt = at,
            WhatsAppConsent = true, WhatsAppConsentChangedAt = at, SmsConsent = true, SmsConsentChangedAt = at,
            IsBlacklisted = true, BlacklistReason = "sebep", BlacklistedAt = at, BlacklistChangedAt = at,
            Notes = "not", NotesChangedAt = at,
            InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumberProtected = taxNumber, InvoiceTaxOffice = "Kadıköy",
            InvoiceEInvoiceDeclared = true, InvoiceAddressSameAsShipping = true,
            InvoiceCity = "Ankara", InvoiceDistrict = "Çankaya", InvoiceAddress = "Fatura Cd. 1", InvoiceChangedAt = at,
        };
        var synced = typeof(CustomerSyncFields).GetProperties().Select(p => p.Name).ToList();
        var values = synced.Where(n => !n.EndsWith("ChangedAt", StringComparison.Ordinal)).ToList();
        // Ön koşul: senkronlanan her alan dolu (yeni alan eklenip burada unutulursa test düşer, boş küme eşit görünmesin).
        foreach (var name in synced)
            IsEmpty(ProjectionValue(Full(), name)).Should().BeFalse($"ön koşul: {name} dolu");

        var scrubbed = Full();
        scrubbed.ScrubPersonal();
        var byScrub = values.Where(n => IsEmpty(ProjectionValue(scrubbed, n))).ToList();
        var without = CustomerSyncFields.From(Full()).WithoutScrubbedUnits();
        var byWithout = values.Where(n => IsEmpty(typeof(CustomerSyncFields).GetProperty(n)!.GetValue(without))).ToList();

        byScrub.Should().BeEquivalentTo(byWithout, "iki liste birlikte güncellenir");
        byScrub.Should().Contain(new[]
        {
            nameof(WpfCustomerProjection.InvoiceTitle), nameof(WpfCustomerProjection.InvoiceTaxNumberProtected),
            nameof(WpfCustomerProjection.InvoiceTaxOffice), nameof(WpfCustomerProjection.InvoiceEInvoiceDeclared),
            nameof(WpfCustomerProjection.InvoiceAddressSameAsShipping), nameof(WpfCustomerProjection.InvoiceCity),
            nameof(WpfCustomerProjection.InvoiceDistrict), nameof(WpfCustomerProjection.InvoiceAddress),
        });
    }

    private static object? ProjectionValue(WpfCustomerProjection p, string name)
        => typeof(WpfCustomerProjection).GetProperty(name)!.GetValue(p);

    /// <summary>Boş değer: null ya da false (bayrağın boşu).</summary>
    private static bool IsEmpty(object? value) => value is null or false;

    [Fact]
    public void MarkPurged_damgayi_vurur_ikinci_cagri_ilk_PurgedAt_tarihini_korur()
    {
        var first = DateTimeOffset.UtcNow;
        var p = new WpfCustomerProjection
        {
            Platform = "tiktok", Username = "ayse", FullName = "Ayşe",
        };

        p.MarkPurged(first);
        p.PurgedAt.Should().Be(first);
        p.UpdatedAt.Should().Be(first);
        p.FullName.Should().BeNull("MarkPurged ScrubPersonal'ı da çağırır");

        var second = first.AddMinutes(5);
        p.MarkPurged(second);
        p.PurgedAt.Should().Be(first, "tarih adli kayıt — tekrarlanan silme talebi İLK tarihi korur");
        p.UpdatedAt.Should().Be(second, "UpdatedAt PurgedAt'tan farklı olarak her çağrıda ilerler");
    }
}
