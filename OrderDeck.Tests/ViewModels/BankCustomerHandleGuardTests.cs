using System.Globalization;
using FluentAssertions;
using OrderDeck.App.Converters;
using OrderDeck.App.Formatting;
using OrderDeck.App.ViewModels;
using OrderDeck.Licensing.Api.Models;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// Banka ekranlarının savunması (ortak sözleşme 2026-12-19): sunucu <c>BankCustomerRef.username</c> alanına handle'ı
/// yazar. Eski sunucu ham kullanıcı adını yollar; YouTube'da bu kanal kimliğidir ve masaüstü onu basmaz, yer
/// tutucuyu basar. Kanal kimliği olmayan her değer aynen geçer.
/// </summary>
public sealed class BankCustomerHandleGuardTests
{
    private static string ChannelId(string tail = "Zq_7") => "UC" + new string('x', 22 - tail.Length) + tail;

    private static ShippingStepItemDto Step(BankCustomerRef customer) => new(
        Id: Guid.NewGuid(), Version: 1, State: "needsdecision", Reason: "shortage", Decision: null,
        PaymentId: Guid.NewGuid(), Amount: 100m, Customer: customer,
        Shipment: null, OrderCount: 1, Live: false, Selectable: false, AllowedDecisions: ["normal"],
        Debt: 40m, Pool: null, StateChangedAt: DateTimeOffset.UnixEpoch);

    private static BankTransferItem Transfer(BankCustomerRef proposal) => new(
        Guid.NewGuid(), 1, "awaiting", 60m, DateTimeOffset.UnixEpoch, null, null, false, proposal, null, null,
        [], [], null, null, null, null, null, null, null, false, null, null, null);

    // ── ServerHandle ────────────────────────────────────────────────────

    [Theory]
    [InlineData("youtube")]
    [InlineData("YouTube")]
    [InlineData(null)]       // platform gelmemiş: kalıba uyan değer yine kanal kimliğidir
    public void Sunucudan_kanal_kimligi_gelirse_yer_tutucu_basilir(string? platform)
    {
        var id = ChannelId();

        CustomerIdentityText.ServerHandle(platform, id).Should().Be("YouTube …Zq_7");
    }

    [Theory]
    [InlineData("youtube", "@ornekkanal")]     // yeni sunucu: alan zaten handle
    [InlineData("instagram", "ornek.hesap")]
    [InlineData("youtube", "")]
    public void Kanal_kimligi_olmayan_deger_aynen_gecer(string platform, string username)
        => CustomerIdentityText.ServerHandle(platform, username).Should().Be(username);

    [Fact]
    public void Baska_platformun_kaliba_uyan_adi_aynen_gecer()
    {
        var id = ChannelId();
        CustomerIdentityText.ServerHandle("tiktok", id).Should().Be(id);
    }

    [Fact]
    public void Silinmis_musteride_null_null_kalir()
        => CustomerIdentityText.ServerHandle("youtube", null).Should().BeNull();

    // ── Ekranlar ────────────────────────────────────────────────────────

    [Fact]
    public void Havale_karari_musterisi_kanal_kimligini_basmaz()
    {
        var id = ChannelId();

        new BankTransferDecisionViewModel.Customer(Guid.NewGuid(), id, null, "youtube").Display
            .Should().Be("YouTube …Zq_7 · youtube");
        new BankTransferDecisionViewModel.Customer(Guid.NewGuid(), id, "Örnek Aday", "youtube").Display
            .Should().Be("YouTube …Zq_7 · Örnek Aday · youtube");
        new BankTransferDecisionViewModel.Customer(Guid.NewGuid(), "@ornekkanal", null, "youtube").Display
            .Should().Be("@ornekkanal · youtube");
    }

    [Fact]
    public void Kargo_karari_bekleyenler_satiri_kanal_kimligini_basmaz()
    {
        var id = ChannelId();
        var customerId = Guid.NewGuid().ToString("N");

        new BankShippingStepsViewModel.Row(Step(new BankCustomerRef(customerId, id, "youtube"))).CustomerDisplay
            .Should().Be("YouTube …Zq_7 · youtube");
        new BankShippingStepsViewModel.Row(Step(new BankCustomerRef(customerId, "@ornekkanal", "youtube"))).CustomerDisplay
            .Should().Be("@ornekkanal · youtube");
        new BankShippingStepsViewModel.Row(Step(new BankCustomerRef(customerId, null, null))).CustomerDisplay
            .Should().Be("Müşteri adı yok");
    }

    [Fact]
    public void Aday_dekont_satiri_kanal_kimligini_basmaz()
    {
        var id = ChannelId();
        var converter = new BankCustomerHandleConverter();
        object? Convert(BankCustomerRef? customer) =>
            converter.Convert(customer, typeof(string), null, CultureInfo.InvariantCulture);

        Convert(new BankCustomerRef("c1", id, "youtube")).Should().Be("YouTube …Zq_7");
        Convert(new BankCustomerRef("c1", "@ornekkanal", "youtube")).Should().Be("@ornekkanal");
        Convert(new BankCustomerRef("c1", null, null)).Should().BeNull("silinmiş müşteride satır gizlenir");
        Convert(null).Should().BeNull();
    }

    [Fact]
    public void Havale_satirinin_erisilebilirlik_adi_kanal_kimligini_okumaz()
    {
        var id = ChannelId();
        var converter = new BankTransferShipmentStatusConverter();

        var name = (string)converter.Convert(
            [Transfer(new BankCustomerRef("c1", id, "youtube")), BankTransferLane.Awaiting],
            typeof(string), "Name", CultureInfo.GetCultureInfo("tr-TR"));

        name.Should().EndWith(" · Önerilen müşteri · YouTube …Zq_7 · youtube");
        name.Should().NotContain(id);
    }
}
