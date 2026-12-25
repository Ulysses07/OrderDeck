using System.Globalization;
using OrderDeck.App.Formatting;
using OrderDeck.Core.Sales;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

/// <summary>
/// PR-C/2: Kümülatif kargo eşik aşıldığında vendor'a sunulan modal'ın
/// view model'i. Read-only display — vendor tek karar verir:
/// "Evet, kargolansın" → ShipNow, "Beklemeye devam" → Hold (yeni HeldAt
/// set edilmez, mevcut state korunur).
/// </summary>
public sealed class ShipmentThresholdDialogViewModel
{
    public ShipmentThresholdDialogViewModel(
        ShipmentDecisionContext context,
        string customerDisplay,
        decimal freeShippingThreshold)
    {
        Context = context;
        CustomerDisplay = customerDisplay;
        FreeShippingThreshold = freeShippingThreshold;
        CumulativeAmountText = FormatAmount(context.PooledAmount);
        ThresholdText = FormatAmount(freeShippingThreshold);
        AccountBreakdown = AccountBreakdownText.Of(context.Accounts);
        AddressWarning = AccountBreakdown is null ? null : AddressWarningText.Of(context.Accounts);
    }

    internal ShipmentThresholdDialogViewModel(ShippingStepItemDto step, decimal? threshold, decimal? fee)
    {
        IsBankDecision = true;
        CustomerDisplay = new BankShippingStepsViewModel.Row(step).CustomerDisplay;
        CumulativeAmountText = FormatAmount(step.Pool);
        ThresholdText = FormatAmount(threshold);
        FeeText = FormatAmount(fee);
        ShipmentText = step.Shipment is { } shipment
            ? FormatAmount(shipment.Amount) : "—";
        CanShipNow = step.AllowedDecisions.Contains("ship-now");
        CanHold = step.AllowedDecisions.Contains("hold");
    }

    public ShipmentDecisionContext? Context { get; }
    public string CustomerDisplay { get; }
    public decimal FreeShippingThreshold { get; }
    public bool IsBankDecision { get; }
    public bool CanShipNow { get; } = true;
    public bool CanHold { get; } = true;
    public string FeeText { get; } = "";
    public string ShipmentText { get; } = "";
    public string Description => IsBankDecision
        ? " için bekleyen kargo dosyasının kararını seçin."
        : " toplam alımı ile ücretsiz kargo eşiğini aştı. Bekleyen tüm etiketleri tek koliyle kargolansın mı?";

    /// <summary>Havuzun hesap dökümü (spec 2026-12-21 §9.2): "Bu kolide {n} hesabın etiketi var: …" — açıklama
    /// satırının altında. Havuzdaki etiketler tek hesaptan geliyorsa ve banka kararı kurucusunda null.</summary>
    public string? AccountBreakdown { get; }

    /// <summary>Kırmızı adres satırı (spec 2026-12-21 §9.2, A5; <see cref="AddressWarningText"/>): dökümün hemen altında,
    /// yalnız döküm görünürken ve havuza katkı veren hesapların adresleri farklıyken; banka kararı kurucusunda null.</summary>
    public string? AddressWarning { get; }

    /// <summary>Plan yeniden gösteriliyorsa (spec 2026-10-13 §5.3: önceki karar <c>stale</c> aldı, dosya başka
    /// bilgisayarda değişti) çekmecenin başındaki satır içi not; ilk gösterimde null.</summary>
    public string? Notice { get; init; }

    /// <summary>Eşiğin hesaplandığı tutar: kişinin bütün açık dosyalarının toplamı (U12 —
    /// yerel taşımadan kalan fazla dosya dahil; tek dosyada dosyanın kendi tutarı).</summary>
    public decimal CumulativeAmount => Context?.PooledAmount ?? 0m;

    public string CumulativeAmountText { get; }

    public string ThresholdText { get; }

    private static string FormatAmount(decimal? amount) => amount is { } value
        ? value.ToString("N2", CultureInfo.GetCultureInfo("tr-TR")) + " TL" : "—";

    /// <summary>Vendor kararı — çekmece code-behind'ı set eder. Faz 2b'de
    /// pencerenin code-behind'ından buraya taşındı: zinciri süren
    /// <see cref="DekontEkleViewModel"/> view örneğini görmüyor, kararı
    /// ViewModel üzerinden okuyor. null = karar verilmeden kapandı (ESC).</summary>
    public ShipmentDecision? ChosenDecision { get; set; }
}
