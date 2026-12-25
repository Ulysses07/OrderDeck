using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;
using CustomerSyncFields = OrderDeck.LicenseServer.Services.CustomerSync.CustomerSyncFields;
using WpfCustomerProjection = OrderDeck.LicenseServer.Domain.WpfCustomerProjection;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// KVKK silmesi iki tarafta aynı değerleri boşaltır (spec 2026-12-23 §9; plan Görev 8): sunucuda
/// <see cref="WpfCustomerProjection.ScrubPersonal"/>, masaüstünde <see cref="CustomerRepository.ScrubPersonalData"/>
/// (<c>ScrubAssignments</c>). Liste çifti iki ayrı dosyada yaşar; biri değişip öbürü unutulursa silinen kişinin bir değeri
/// bir tarafta kalır ve senkronla geri yayılabilir. Test iki tarafın dolu kaydını gerçek boşaltma yoluyla boşaltır ve boşalan
/// senkron değerlerinin adlarını karşılaştırır: sunucuda <see cref="CustomerSyncFields"/>'in değer alanları (şifreli iki alan
/// masaüstündeki düz adıyla: <c>TcknProtected</c> → <c>Tckn</c>, <c>InvoiceTaxNumberProtected</c> → <c>InvoiceTaxNumber</c>),
/// masaüstünde <see cref="CustomerSyncState"/>'in değer alanlarıyla aynı adlı <c>Customer</c> kolonları. DisplayName
/// masaüstünde "[Silindi]" olur, boşalmış sayılır. AvatarUrl yalnız yereldir (senkron birimi değil), karşılaştırmanın dışında.
/// Damgalar (…ChangedAt) iki tarafta da kalır, karşılaştırılmaz. Masaüstü yarısı göç 056'nın geri dönüş savunması
/// (<c>Customer_purge_invoice_au</c>) düşürülmüş veritabanında koşar: liste tek başına ölçülür, tetikleyicinin telafisi
/// listeden düşen fatura atamasını örtmez (tetikleyicinin kendi sınaması <see cref="CustomerInvoiceBlockMigrationRollbackTests"/>).
/// </summary>
public sealed class KvkkScrubParityTests
{
    private static readonly string[] InvoiceValueNames =
    {
        "InvoiceTitle", "InvoiceTaxNumber", "InvoiceTaxOffice", "InvoiceEInvoiceDeclared",
        "InvoiceAddressSameAsShipping", "InvoiceCity", "InvoiceDistrict", "InvoiceAddress",
    };

    [Fact]
    public void Iki_tarafin_KVKK_bosaltma_listesi_ayni()
    {
        var server = ServerScrubbedNames();
        var desktop = DesktopScrubbedNames();

        desktop.Should().BeEquivalentTo(server, "iki tarafın KVKK boşaltma listesi birlikte güncellenir");
        server.Should().Contain(InvoiceValueNames, "sunucu fatura bloğunun sekiz değerini boşaltır");
        desktop.Should().Contain(InvoiceValueNames, "masaüstü fatura bloğunun sekiz değerini boşaltır");
    }

    /// <summary>Dolu projeksiyon → <see cref="WpfCustomerProjection.ScrubPersonal"/> → boşalan değer adları (masaüstü
    /// adlarıyla).</summary>
    private static List<string> ServerScrubbedNames()
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var p = new WpfCustomerProjection
        {
            Platform = "instagram", Username = "ornek_hesap",
            FullName = "Örnek Müşteri", FullNameChangedAt = at, DisplayName = "ornek_takma", DisplayNameChangedAt = at,
            GroupId = $"g-{Guid.NewGuid():N}", GroupIdChangedAt = at,
            Address = "Örnek Mah. 1", City = "İzmir", District = "Bornova", AddressChangedAt = at,
            RecipientPaysActive = true, RecipientPaysChangedAt = at,
            Phone = TestPhone.NewE164(), PhoneChangedAt = at, Email = "ornek@example.test", EmailChangedAt = at,
            TcknProtected = $"CfDJ8{Guid.NewGuid():N}", TcknChangedAt = at,
            WhatsAppConsent = true, WhatsAppConsentChangedAt = at, SmsConsent = true, SmsConsentChangedAt = at,
            IsBlacklisted = true, BlacklistReason = "sebep", BlacklistedAt = at, BlacklistChangedAt = at,
            Notes = "not", NotesChangedAt = at,
            // İki bayrak da true: false bir bayrağın boşundan ayırt edilemez. Tutarlı blok gerekmez (yalnız boşaltma sınanır).
            InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumberProtected = $"CfDJ8{Guid.NewGuid():N}",
            InvoiceTaxOffice = "Kadıköy", InvoiceEInvoiceDeclared = true, InvoiceAddressSameAsShipping = true,
            InvoiceCity = "Ankara", InvoiceDistrict = "Çankaya", InvoiceAddress = "Fatura Cd. 1", InvoiceChangedAt = at,
        };
        var names = ValueNames(typeof(CustomerSyncFields));
        object? Value(string name) => typeof(WpfCustomerProjection).GetProperty(name)!.GetValue(p);
        // Ön koşul: senkronlanan her değer dolu (yeni alan eklenip burada unutulursa boş küme eşit görünmesin).
        foreach (var name in names) IsEmpty(Value(name)).Should().BeFalse($"ön koşul: projeksiyonda {name} dolu");

        p.ScrubPersonal();

        return names.Where(n => IsEmpty(Value(n)))
            .Select(n => n switch
            {
                nameof(CustomerSyncFields.TcknProtected) => nameof(CustomerSyncState.Tckn),
                nameof(CustomerSyncFields.InvoiceTaxNumberProtected) => nameof(CustomerSyncState.InvoiceTaxNumber),
                _ => n,
            })
            .ToList();
    }

    /// <summary>Dolu <c>Customer</c> satırı → <see cref="CustomerRepository.ScrubPersonalData"/> → boşalan senkron
    /// kolonları.</summary>
    private static List<string> DesktopScrubbedNames()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var customers = new CustomerRepository(db);
        var id = Guid.NewGuid().ToString("N");
        customers.Insert(new Customer(id, "instagram", "ornek_hesap", "ornek_takma",
            AvatarUrl: "https://cdn.example.test/a.jpg", FirstSeenAt: 100, LastSeenAt: 200,
            IsBlacklisted: true, BlacklistReason: "sebep", Notes: "not", TotalLabelsPrinted: 1, TotalAmount: 10m,
            BlacklistedAt: DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds(), Address: "Örnek Mah. 1", Phone: TestPhone.NewE164(),
            RecipientPaysActive: true, GroupId: $"g-{Guid.NewGuid():N}", Email: "ornek@example.test",
            Tckn: TestTckn.NewValid(), WhatsAppConsent: true, SmsConsent: true, FullName: "Örnek Müşteri",
            City: "İzmir", District: "Bornova"));
        // Insert bloğu yazmaz: sekiz parça ham yazılır, HEPSİ dolu (iki bayrak 1: 0 bir bayrağın boşundan ayırt edilemez).
        // Tutarlı blok gerekmez (yalnız boşaltma sınanır); yazar sözleşmesi (ColumnsOf) "aynı adres"te il/ilçe/adresi boşaltırdı.
        using (var c = db.Open())
            c.Execute(@"UPDATE Customer SET InvoiceTitle = 'Örnek Tekstil Ltd. Şti.', InvoiceTaxNumber = @vkn,
                            InvoiceTaxOffice = 'Kadıköy', InvoiceEInvoiceDeclared = 1, InvoiceAddressSameAsShipping = 1,
                            InvoiceCity = 'Ankara', InvoiceDistrict = 'Çankaya', InvoiceAddress = 'Fatura Cd. 1'
                        WHERE Id = @id", new { id, vkn = TestVkn.NewValid() });

        var names = ValueNames(typeof(CustomerSyncState))
            .Where(n => n is not (nameof(CustomerSyncState.Username) or nameof(CustomerSyncState.PurgedAt)))
            .ToList();
        var before = Row(db, id);
        foreach (var name in names) IsEmpty(before[name]).Should().BeFalse($"ön koşul: Customer satırında {name} dolu");

        // Masaüstü listesi tek başına ölçülür: göç 056'nın geri dönüş savunması (Customer_purge_invoice_au) PurgedAt
        // yazılınca bloğu kendisi boşaltır, listeden düşen bir fatura atamasını örterdi.
        using (var c = db.Open())
            c.Execute("DROP TRIGGER Customer_purge_invoice_au");

        customers.ScrubPersonalData(id).Should().Be(1);

        var after = Row(db, id);
        return names.Where(n => IsEmpty(after[n])).ToList();
    }

    /// <summary>Tipin değer alanları: damgalar (…ChangedAt) hariç.</summary>
    private static List<string> ValueNames(Type type)
        => type.GetProperties()
            .Select(p => p.Name)
            .Where(n => !n.EndsWith("ChangedAt", StringComparison.Ordinal))
            .ToList();

    private static IDictionary<string, object?> Row(InMemorySqlite db, string id)
    {
        using var c = db.Open();
        return (IDictionary<string, object?>)c.QuerySingle("SELECT * FROM Customer WHERE Id = @id", new { id });
    }

    /// <summary>Boş değer: null, bayrağın boşu (sunucuda <c>false</c>, SQLite'ta 0), boş metin ya da masaüstünün KVKK yer
    /// tutucusu "[Silindi]" (DisplayName).</summary>
    private static bool IsEmpty(object? value)
        => value is null or DBNull or false or 0L or "" or "[Silindi]";
}
