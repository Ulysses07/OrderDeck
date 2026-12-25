using System;
using System.Collections.Generic;
using Dapper;
using FluentAssertions;
using OrderDeck.App.Formatting;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.App;

/// <summary>
/// Kargo ekranlarının kırmızı adres satırı (spec 2026-12-21 §9.2, A5; plan Görev 20): yalnız havuza katkı veren
/// (etiketi &gt; 0) hesapların adresleri §9.1 kuralıyla (<see cref="AddressKey"/>) farklıysa görünür; yazım farkı, tek
/// hesap, tek dolu adres ya da silinmiş üye görünür yapmaz.
/// </summary>
public sealed class AddressWarningTextTests
{
    private const string Expected = "Dikkat: hesapların adresleri farklı. Göndermeden önce adresi kontrol et.";

    private static PoolAccount Account(string? address, string? district = null, string? city = null, int labels = 1,
        bool purged = false)
        => new(Guid.NewGuid().ToString("N"), "instagram", $"u{Guid.NewGuid():N}"[..12], null, null, purged, labels,
            AddressKey: purged ? null : AddressKey.Of(address, district, city));

    [Fact]
    public void Metin_birebir()
    {
        AddressWarningText.Text.Should().Be(Expected);
    }

    [Fact]
    public void Adresleri_farkli_iki_hesapta_kirmizi_satir()
    {
        AddressWarningText.Of([Account("Atatürk Cad.", "Kadıköy", "İstanbul"), Account("İnönü Sok.", "Çankaya", "Ankara")])
            .Should().Be(Expected);
    }

    [Fact]
    public void Ayni_adresin_yazim_farkinda_kirmizi_satir_yok()
    {
        AddressWarningText.Of([Account("ATATÜRK  CAD.", "KADIKÖY", "İSTANBUL"), Account("atatürk cad.", "kadıköy", "istanbul")])
            .Should().BeNull();
    }

    [Fact]
    public void Tek_hesapta_kirmizi_satir_yok()
    {
        AddressWarningText.Of([Account("Atatürk Cad.", "Kadıköy", "İstanbul", labels: 5)]).Should().BeNull();
        AddressWarningText.Of([]).Should().BeNull();
    }

    [Fact]
    public void Adreslerden_yalniz_biri_doluysa_kirmizi_satir_yok()
    {
        AddressWarningText.Of([Account("Atatürk Cad.", "Kadıköy", "İstanbul"), Account(null)]).Should().BeNull();
    }

    [Fact]
    public void Etiketi_sifir_hesabin_adresi_sayilmaz()
    {
        AddressWarningText.Of([Account("Atatürk Cad.", "Kadıköy", "İstanbul", labels: 3),
                Account("İnönü Sok.", "Çankaya", "Ankara", labels: 0)])
            .Should().BeNull();
    }

    [Fact]
    public void Silinmis_uye_karsilastirmaya_girmez()
    {
        // A3: B silinmiş ve etiketli; adresi yok (KVKK temizler). Satır gelse bile anahtarı sayılmaz.
        var purged = Account("İnönü Sok.", "Çankaya", "Ankara", labels: 2, purged: true)
            with { AddressKey = AddressKey.Of("İnönü Sok.", "Çankaya", "Ankara") };

        AddressWarningText.Of([Account("Atatürk Cad.", "Kadıköy", "İstanbul"), purged]).Should().BeNull();
        AddressWarningText.Of([Account("Atatürk Cad.", "Kadıköy", "İstanbul"), Account(null, labels: 2, purged: true)])
            .Should().BeNull();
    }

    // ── Seçim listesi aşırı yüklemesi: (CustomerId, adet) çiftleri, adres yerel müşteriden ──────────────────────────

    [Fact]
    public void Secim_listesi_ciftlerinde_farkli_adreste_kirmizi_satir()
    {
        var keys = new Dictionary<string, string?>
        {
            ["a"] = AddressKey.Of("Atatürk Cad.", "Kadıköy", "İstanbul"),
            ["b"] = AddressKey.Of("İnönü Sok.", "Çankaya", "Ankara"),
        };

        AddressWarningText.Of([("a", 2), ("b", 1)], id => keys.GetValueOrDefault(id)).Should().Be(Expected);
        AddressWarningText.Of([("a", 2), ("b", 0)], id => keys.GetValueOrDefault(id))
            .Should().BeNull("etiketi 0 olan hesap sayılmaz");
        AddressWarningText.Of([("a", 2), (null, 3), ("", 1)], id => id.Length == 0 ? keys["b"] : keys.GetValueOrDefault(id))
            .Should().BeNull("CustomerId'si boş satır karşılaştırmaya girmez");
    }

    [Fact]
    public void LocalAddressKey_yerelde_silinmis_ya_da_olmayan_musteride_null()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var customers = new CustomerRepository(db);
        string Add(string address, string district, string city)
        {
            var id = Guid.NewGuid().ToString("N");
            customers.Insert(new Customer(id, "instagram", $"u{Guid.NewGuid():N}"[..12], null, null, 100, 100,
                false, null, null, 0, 0m, BlacklistedAt: null, Address: address, Phone: null,
                City: city, District: district));
            return id;
        }
        var a = Add("Atatürk  Cad.", "Kadıköy", "İSTANBUL");
        var b = Add("İnönü Sok.", "Çankaya", "Ankara");
        using (var conn = db.Open())
            conn.Execute("UPDATE Customer SET PurgedAt = 1 WHERE Id = @b", new { b });

        AddressWarningText.LocalAddressKey(customers, a).Should().Be(AddressKey.Of("atatürk cad.", "kadıköy", "istanbul"));
        AddressWarningText.LocalAddressKey(customers, b).Should().BeNull("yerelde silinmiş müşteri karşılaştırmaya girmez");
        AddressWarningText.LocalAddressKey(customers, Guid.NewGuid().ToString("N")).Should().BeNull("yerelde yok");
    }
}
