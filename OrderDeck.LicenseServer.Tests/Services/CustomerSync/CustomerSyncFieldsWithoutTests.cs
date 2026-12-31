using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Yazım düzeltme (spec 2026-12-22 §7): birleştirme çekirdeği bazı birimleri alan kuralından çıkarır, onları uç
/// kendisi yazar. <see cref="CustomerSyncFields.Without"/> çıkarılan birimin değerini VE damgasını boşaltır; öyle bir
/// birimi <see cref="CustomerFieldMerge.Apply"/> hiç yazmaz (damgasız ve boş birim doldurma kipinde de bir şey yazmaz).
/// Öbür birimler, enumda olmayanlar (izinler, alıcı ödemeli) dahil, olduğu gibi kalır ve yazılır.
/// </summary>
public sealed class CustomerSyncFieldsWithoutTests
{
    /// <summary>Birimin değer ve damga özellikleri. Adlar <see cref="WpfCustomerProjection"/>'dakilerle aynı
    /// (<see cref="CustomerSyncFields.From"/> birebir eşler). Enuma yeni bir değer eklenirse buraya da girmeli: teori
    /// onu da koşar, eşlemesi yoksa düşer.</summary>
    private static readonly IReadOnlyDictionary<CustomerFieldUnits, string[]> Members =
        new Dictionary<CustomerFieldUnits, string[]>
        {
            [CustomerFieldUnits.None] = [],
            [CustomerFieldUnits.DisplayName] =
                [nameof(CustomerSyncFields.DisplayName), nameof(CustomerSyncFields.DisplayNameChangedAt)],
            [CustomerFieldUnits.FullName] =
                [nameof(CustomerSyncFields.FullName), nameof(CustomerSyncFields.FullNameChangedAt)],
            [CustomerFieldUnits.GroupId] =
                [nameof(CustomerSyncFields.GroupId), nameof(CustomerSyncFields.GroupIdChangedAt)],
            [CustomerFieldUnits.Address] =
            [
                nameof(CustomerSyncFields.Address), nameof(CustomerSyncFields.City),
                nameof(CustomerSyncFields.District), nameof(CustomerSyncFields.AddressChangedAt),
            ],
            [CustomerFieldUnits.Phone] = [nameof(CustomerSyncFields.Phone), nameof(CustomerSyncFields.PhoneChangedAt)],
            [CustomerFieldUnits.Email] = [nameof(CustomerSyncFields.Email), nameof(CustomerSyncFields.EmailChangedAt)],
            [CustomerFieldUnits.Tckn] =
                [nameof(CustomerSyncFields.TcknProtected), nameof(CustomerSyncFields.TcknChangedAt)],
            [CustomerFieldUnits.Blacklist] =
            [
                nameof(CustomerSyncFields.IsBlacklisted), nameof(CustomerSyncFields.BlacklistReason),
                nameof(CustomerSyncFields.BlacklistedAt), nameof(CustomerSyncFields.BlacklistChangedAt),
            ],
            [CustomerFieldUnits.Notes] = [nameof(CustomerSyncFields.Notes), nameof(CustomerSyncFields.NotesChangedAt)],
            [CustomerFieldUnits.Invoice] =
            [
                nameof(CustomerSyncFields.InvoiceTitle), nameof(CustomerSyncFields.InvoiceTaxNumberProtected),
                nameof(CustomerSyncFields.InvoiceTaxOffice), nameof(CustomerSyncFields.InvoiceEInvoiceDeclared),
                nameof(CustomerSyncFields.InvoiceAddressSameAsShipping), nameof(CustomerSyncFields.InvoiceCity),
                nameof(CustomerSyncFields.InvoiceDistrict), nameof(CustomerSyncFields.InvoiceAddress),
                nameof(CustomerSyncFields.InvoiceChangedAt),
            ],
        };

    public static TheoryData<CustomerFieldUnits> EveryUnit()
    {
        var data = new TheoryData<CustomerFieldUnits>();
        foreach (var unit in Enum.GetValues<CustomerFieldUnits>()) data.Add(unit);
        return data;
    }

    /// <summary>Her birimi dolu ve damgalı alanlar; değerler birbirinden farklı (yanlış birimi boşaltan eşleme
    /// görünsün), kolon sınırlarının içinde (Apply kırpmasın).</summary>
    private static CustomerSyncFields Full(DateTimeOffset at) => new()
    {
        FullName = "form adı soyadı", FullNameChangedAt = at,
        DisplayName = "sohbet takma adı", DisplayNameChangedAt = at,
        GroupId = $"g-{Guid.NewGuid():N}", GroupIdChangedAt = at,
        Address = "örnek mahalle 1", City = "örnek il", District = "örnek ilçe", AddressChangedAt = at,
        RecipientPaysActive = true, RecipientPaysChangedAt = at,
        Phone = TestPhone.NewE164(), PhoneChangedAt = at,
        Email = $"e-{Guid.NewGuid():N}@example.test", EmailChangedAt = at,
        TcknProtected = $"sifreli-{Guid.NewGuid():N}", TcknChangedAt = at,
        WhatsAppConsent = true, WhatsAppConsentChangedAt = at,
        SmsConsent = true, SmsConsentChangedAt = at,
        IsBlacklisted = true, BlacklistReason = "örnek sebep", BlacklistedAt = at.AddMinutes(-5), BlacklistChangedAt = at,
        Notes = "iş notu", NotesChangedAt = at,
        InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumberProtected = $"sifreli-vergi-{Guid.NewGuid():N}",
        InvoiceTaxOffice = "örnek vergi dairesi", InvoiceEInvoiceDeclared = true, InvoiceAddressSameAsShipping = false,
        InvoiceCity = "fatura ili", InvoiceDistrict = "fatura ilçesi", InvoiceAddress = "fatura mahallesi 2",
        InvoiceChangedAt = at,
    };

    [Theory]
    [MemberData(nameof(EveryUnit))]
    public void Without_birimin_degerini_ve_damgasini_bosaltir_otekileri_birakir(CustomerFieldUnits unit)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var full = Full(at);
        var excluded = Members[unit];

        var fields = full.Without(unit);
        // Boş ve damgasız hedef: doldurma kipi, çıkarılan birimde bir şey bulsaydı yazardı.
        var target = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = Guid.NewGuid(), Platform = "instagram", Username = "ornek_hesap",
        };
        CustomerFieldMerge.Apply(target, fields);

        foreach (var property in typeof(CustomerSyncFields).GetProperties())
        {
            var original = property.GetValue(full);
            var onTarget = typeof(WpfCustomerProjection).GetProperty(property.Name)!.GetValue(target);
            if (excluded.Contains(property.Name))
            {
                property.GetValue(fields).Should().Be(Empty(property.PropertyType), $"{property.Name} çıkarılan birimde");
                onTarget.Should().Be(Empty(property.PropertyType), $"Apply çıkarılan birimin {property.Name}'ini yazmaz");
            }
            else
            {
                property.GetValue(fields).Should().Be(original, $"{property.Name} çıkarılmayan birimde aynen kalır");
                onTarget.Should().Be(original, $"Apply çıkarılmayan birimin {property.Name}'ini yazar");
            }
        }
    }

    /// <summary>
    /// Shopper'ın açtığı geçici satırdan yalnız damgalı birim taşınır (<see cref="CustomerSyncFields.StampedOnly"/>): damgasız
    /// fatura bloğunun sekiz değeri boşalır (karışık blok kalmaz), damgalı blok dokuz alanıyla aynen kalır.
    /// </summary>
    [Fact]
    public void StampedOnly_damgasiz_blogu_bosaltir_damgaliyi_tutar()
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var stamped = Full(at);
        var unstamped = Full(at) with { InvoiceChangedAt = null };

        var kept = stamped.StampedOnly();
        var dropped = unstamped.StampedOnly();

        foreach (var name in Members[CustomerFieldUnits.Invoice])
        {
            var property = typeof(CustomerSyncFields).GetProperty(name)!;
            property.GetValue(kept).Should().Be(property.GetValue(stamped), $"damgalı blokta {name} aynen kalır");
            property.GetValue(dropped).Should().BeNull($"damgasız blokta {name} boşalır");
        }
    }

    /// <summary>Boş birimin değeri: bayrakta false, öbürlerinde null.</summary>
    private static object? Empty(Type type) => type == typeof(bool) ? false : null;
}
