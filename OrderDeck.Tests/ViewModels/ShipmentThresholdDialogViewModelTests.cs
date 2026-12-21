using System;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Sales;
using OrderDeck.Licensing.Api.Models;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// Eşik çekmecesinin hesap dökümü (spec 2026-12-21 §9.2, plan Görev 14): havuzdaki etiketler birden çok hesaptan
/// geliyorsa "Bekleyen tüm etiketleri tek koliyle kargolansın mı?" satırının altında döküm görünür; etiketi 0 olan hesap
/// yer almaz, silinmiş hesap adsız sayılır, metin noktayla biter.
/// </summary>
public sealed class ShipmentThresholdDialogViewModelTests
{
    private static ShipmentDecisionContext Context(params PoolAccount[] accounts)
        => new ShipmentDecisionContext(
            new Shipment(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), ShipmentStatus.Pending, 100,
                HeldAt: null, ShippedAt: null, CumulativeAmount: 7500m),
            AllLabelsPaid: true, ThresholdReached: true, AmountToThreshold: 0m, ShouldPrompt: true,
            PooledAmount: 7500m) { Accounts = accounts };

    private static PoolAccount Account(string username, int labels, bool purged = false)
        => new(Guid.NewGuid().ToString("N"), "instagram", username, null, null, purged, labels);

    private static ShipmentThresholdDialogViewModel Vm(ShipmentDecisionContext ctx)
        => new(ctx, "instagram/x", 5000m);

    [Fact]
    public void Iki_hesapta_dokum_birebir_metin()
    {
        var vm = Vm(Context(Account("inci_ali_kartal", 72), Account("incialikartal", 3)));

        Assert.Equal("Bu kolide 2 hesabın etiketi var: Instagram @inci_ali_kartal 72 · Instagram @incialikartal 3.",
            vm.AccountBreakdown);
    }

    [Fact]
    public void Tek_hesapta_dokum_yok()
    {
        Assert.Null(Vm(Context(Account("tek_hesap", 5))).AccountBreakdown);
        Assert.Null(Vm(Context()).AccountBreakdown);
    }

    [Fact]
    public void Sifir_etiketli_hesap_dokume_girmez()
    {
        Assert.Equal("Bu kolide 2 hesabın etiketi var: Instagram @x_hesap 5 · Instagram @z_hesap 2.",
            Vm(Context(Account("x_hesap", 5), Account("y_hesap", 0), Account("z_hesap", 2))).AccountBreakdown);
        Assert.Null(Vm(Context(Account("x_hesap", 5), Account("y_hesap", 0))).AccountBreakdown);
    }

    [Fact]
    public void Silinmis_hesap_dokumde_adsiz_sayilir()
    {
        // A3: silinmiş üyenin havuzdaki etiketleri sayılır; adı ve kullanıcı adı yazılmaz (alan dolu gelse bile).
        var vm = Vm(Context(Account("canli_hesap", 3), Account("gizli_ad", 2, purged: true)));

        Assert.Equal("Bu kolide 2 hesabın etiketi var: Instagram @canli_hesap 3 · (silinmiş hesap) 2.",
            vm.AccountBreakdown);
        Assert.DoesNotContain("gizli_ad", vm.AccountBreakdown);
    }

    [Fact]
    public void Banka_karari_kurucusunda_dokum_yok()
    {
        var step = new ShippingStepItemDto(
            Id: Guid.NewGuid(), Version: 1, State: "needsdecision", Reason: "threshold", Decision: null,
            PaymentId: Guid.NewGuid(), Amount: 100m,
            Customer: new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null),
            Shipment: new(Guid.NewGuid(), 1, "pending", 100m), OrderCount: 1, Live: false, Selectable: false,
            AllowedDecisions: ["ship-now", "hold"], Debt: null, Pool: 100m, StateChangedAt: DateTimeOffset.UnixEpoch);

        Assert.Null(new ShipmentThresholdDialogViewModel(step, 500m, 30m).AccountBreakdown);
    }
}
