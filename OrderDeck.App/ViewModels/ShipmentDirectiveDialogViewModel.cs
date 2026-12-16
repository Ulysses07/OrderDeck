using CommunityToolkit.Mvvm.ComponentModel;
using OrderDeck.Core.Payments;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

/// <summary>
/// Kargo PR D: Matcher ShippingShortage tespit ettiğinde vendor'a sunulan
/// modal'ın ViewModel'ı. UI 2 ana buton gösterir (Beklet / Alıcı Ödemeli)
/// + Vazgeç. ChosenDirective ile sonuç DekontEkleViewModel'a aktarılır.
///
/// Bu VM tamamen read-only sunum + button state — XAML basitliği için ViewModel
/// minimal. Code-behind sadece DialogResult set ediyor (mevcut dialog pattern'i).
/// </summary>
public sealed partial class ShipmentDirectiveDialogViewModel : ObservableObject
{
    public ShipmentDirectiveDialogViewModel(PaymentMatcherService.MatchResult match)
    {
        PayerNamePlaceholder = "(müşteri seçildi)";
        ProductTotalText = $"{match.ProductTotal:0.##} TL";
        ShippingFeeText = match.ShippingFee.HasValue
            ? $"{match.ShippingFee.Value:0.##} TL"
            : "—";
        ExpectedAmountText = $"{match.ExpectedAmount:0.##} TL";
        DekontAmountText = $"{match.DekontAmount:0.##} TL";
        ShortfallText = $"{match.ExpectedAmount - match.DekontAmount:0.##} TL";
    }

    internal ShipmentDirectiveDialogViewModel(ShippingStepItemDto step)
    {
        IsBankDecision = true;
        var row = new BankShippingStepsViewModel.Row(step);
        Heading = row.Reason;
        Description = "Bu havalenin kargo yönergesini seçin.";
        PayerNamePlaceholder = row.CustomerDisplay;
        DekontAmountText = $"{step.Amount:N2} TL";
        ExpectedAmountText = step.Debt is { } debt ? $"{debt:N2} TL" : "—";
        CanHold = step.AllowedDecisions.Contains("hold");
        CanRecipientPays = step.AllowedDecisions.Contains("recipient-pays");
        CanNormal = step.AllowedDecisions.Contains("normal");
    }

    [ObservableProperty] private bool _canDecide = true;
    public bool IsBankDecision { get; }
    public bool IsManualDecision => !IsBankDecision;
    public bool CanHold { get; } = true;
    public bool CanRecipientPays { get; } = true;
    public bool CanNormal { get; }
    public string Heading { get; } = "Müşteri kargo ücretini iletmemiş";
    public string Description { get; } =
        "Gelen tutar sadece ürün toplamı kadar; kargo ücreti dahil değil. Kargo nasıl yönlendirilsin?";
    public string ExpectedLabel => IsBankDecision ? "Kalan borç" : "Beklenen toplam";

    public string PayerNamePlaceholder { get; }
    public string ProductTotalText { get; } = "";
    public string ShippingFeeText { get; } = "";
    public string ExpectedAmountText { get; }
    public string DekontAmountText { get; }
    public string ShortfallText { get; } = "";

    /// <summary>Vendor kararı — dialog code-behind tarafından set edilir.
    /// null kalırsa Vazgeç seçildi.</summary>
    public ShipmentDirective? ChosenDirective { get; set; }
}
