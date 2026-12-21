using System;
using System.Collections.Generic;
using FluentAssertions;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Customers;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// Birleştirme onayı (spec 2026-12-21 §9.1): hesaplar sütun sütun; canlı hesapların dolu telefonları ya da adresleri
/// farklıysa kırmızı uyarı ve varsayılan düğme Vazgeç; silinmiş hesabın alanları gösterilmez.
/// </summary>
public sealed class MergeConfirmViewModelTests
{
    private const string PhoneWarningText = "Dikkat: iki farklı telefon var. Bunlar farklı kişiler olabilir.";
    private const string AddressWarningText = "Dikkat: iki farklı adres var. Kargo yanlış adrese gidebilir.";

    private static Customer Account(
        string? phone = null, string? address = null, string? district = null, string? city = null,
        string? fullName = null, bool blacklisted = false, int orders = 0, string platform = "instagram",
        string? username = null)
        => new(Guid.NewGuid().ToString("N"), platform, username ?? "u" + Guid.NewGuid().ToString("N")[..10], null, null,
            1, 1, blacklisted, null, null, orders, 0m, null, address, phone,
            FullName: fullName, City: city, District: district);

    private static MergeConfirmViewModel Vm(params (Customer, bool)[] accounts)
        => new(new List<(Customer Customer, bool Purged)>(accounts));

    private static string DistinctFrom(string phone)
    {
        string other;
        do other = TestPhone.NewE164(); while (other == phone);
        return other;
    }

    private static string Landline() => "+90212" + TestPhone.Digits(7);

    [Fact]
    public void Iki_farkli_telefonda_kirmizi_uyari_ve_varsayilan_vazgec()
    {
        var first = TestPhone.NewE164();
        var vm = Vm((Account(phone: first), false), (Account(phone: DistinctFrom(first)), false));

        vm.PhoneWarning.Should().Be(PhoneWarningText);
        vm.DefaultIsCancel.Should().BeTrue();
    }

    [Fact]
    public void Ayni_telefonun_farkli_yazimi_uyari_vermez()
    {
        var national = TestPhone.NewNational();
        var spaced = $"+90 {national[..3]} {national[3..6]} {national[6..8]} {national[8..]}";
        var vm = Vm((Account(phone: "0" + national), false), (Account(phone: spaced), false));

        vm.PhoneWarning.Should().BeNull();
        vm.DefaultIsCancel.Should().BeFalse();
    }

    [Fact]
    public void Iki_farkli_sabit_hatta_kirmizi_uyari()
    {
        var first = Landline();
        string second;
        do second = Landline(); while (second == first);

        Vm((Account(phone: first), false), (Account(phone: second), false))
            .PhoneWarning.Should().Be(PhoneWarningText);
    }

    [Fact]
    public void Sabit_hat_ve_cep_farkli_sayilir()
    {
        Vm((Account(phone: Landline()), false), (Account(phone: TestPhone.NewE164()), false))
            .PhoneWarning.Should().Be(PhoneWarningText);
    }

    [Fact]
    public void Ayni_sabit_hattin_farkli_yazimi_uyari_vermez()
    {
        var subscriber = TestPhone.Digits(7);
        Vm((Account(phone: "0212" + subscriber), false), (Account(phone: "+90 212 " + subscriber), false))
            .PhoneWarning.Should().BeNull();
    }

    [Fact]
    public void Tek_tarafta_telefon_varsa_uyari_yok()
    {
        Vm((Account(phone: TestPhone.NewE164()), false), (Account(), false))
            .PhoneWarning.Should().BeNull();
    }

    [Fact]
    public void Iki_farkli_adreste_kirmizi_uyari_ve_varsayilan_vazgec()
    {
        var vm = Vm((Account(address: "Atatürk Cad. No 3", district: "Konak", city: "İzmir"), false),
            (Account(address: "Cumhuriyet Mah. 12. Sok. 4", district: "Bornova", city: "İzmir"), false));

        vm.AddressWarning.Should().Be(AddressWarningText);
        vm.DefaultIsCancel.Should().BeTrue();
    }

    [Fact]
    public void Harf_ve_bosluk_farkli_ayni_adres_uyari_vermez()
    {
        var vm = Vm((Account(address: "Atatürk  Cad. No 3", district: "Konak", city: "İzmir"), false),
            (Account(address: "ATATÜRK CAD. NO 3", district: "KONAK", city: "İZMİR"), false));

        vm.AddressWarning.Should().BeNull();
        vm.DefaultIsCancel.Should().BeFalse();
    }

    [Fact]
    public void Tek_tarafta_adres_varsa_uyari_yok()
    {
        Vm((Account(address: "Atatürk Cad. No 3", city: "İzmir"), false), (Account(), false))
            .AddressWarning.Should().BeNull();
    }

    [Fact]
    public void Silinmis_hesabin_alanlari_gosterilmez()
    {
        var phone = TestPhone.NewE164();
        var purged = Account(phone: DistinctFrom(phone), address: "Gizli Sok. 9", city: "Bursa",
            fullName: "Ayşe Örnek", orders: 4);
        var vm = Vm((Account(phone: phone, address: "Atatürk Cad. No 3", city: "İzmir"), false), (purged, true));

        var column = vm.Columns[1];
        column.Account.Should().Be("(silinmiş hesap)");
        column.FullName.Should().Be("—");
        column.Phone.Should().Be("—");
        column.Address.Should().Be("—");
        column.OrderCount.Should().Be(0, "silinmiş hesabın sipariş sayısı taşınmaz; çekmece IsPurged'da \"—\" yazar");
        column.IsPurged.Should().BeTrue();
        vm.PhoneWarning.Should().BeNull("silinmiş hesabın telefonu karşılaştırmaya girmez");
        vm.AddressWarning.Should().BeNull("silinmiş hesabın adresi karşılaştırmaya girmez");
    }

    [Fact]
    public void Sutunlar_hesap_ad_telefon_adres_ve_siparis_sayisini_gosterir()
    {
        var phone = TestPhone.NewE164();
        var vm = Vm(
            (Account(phone: phone, address: "Atatürk Cad. No 3", district: "Konak", city: "İzmir",
                fullName: "Ali Kartal", orders: 72, username: "inci_ali_kartal"), false),
            (Account(orders: 3, username: "incialikartal"), false));

        vm.Columns.Should().Equal(
            new MergeAccountColumn("Instagram @inci_ali_kartal", "Ali Kartal", phone,
                "Atatürk Cad. No 3, Konak, İzmir", 72, false),
            new MergeAccountColumn("Instagram @incialikartal", "—", "—", "—", 3, false));
    }

    [Fact]
    public void Kara_listedeki_hesap_bilgi_metni_cikarir()
    {
        Vm((Account(blacklisted: true), false), (Account(), false)).BlacklistNotice.Should().Be(
            "Hesaplardan biri kara listede. Birleştirince hepsi kara listeye girer, Ayır bunu geri almaz.");
        Vm((Account(), false), (Account(), false)).BlacklistNotice.Should().BeNull();
    }

    [Fact]
    public void Metin_ve_alt_metin_spec_ile_birebir()
    {
        var vm = Vm((Account(), false), (Account(), false));

        vm.Intro.Should().Be(
            "Bu hesaplar tek kişi sayılacak. Siparişleri, kargoları, iadeleri ve bakiyesi her ekranda birlikte görünecek.");
        vm.Footer.Should().Be("Yanlışsa Müşteriler listesindeki Ayır düğmesiyle geri alabilirsin.");
        MergeConfirmViewModel.Title.Should().Be("Müşterileri birleştir");
    }
}
