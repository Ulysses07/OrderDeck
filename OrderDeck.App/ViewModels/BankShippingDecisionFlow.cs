using Microsoft.Extensions.Logging;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

internal sealed class BankShippingDecisionFlow(
    Func<bool> isCurrent,
    Func<bool> isSalesOn,
    Func<Guid, CancellationToken, Task<BankApiResult<ShippingCandidatesDto>>> getCandidates,
    Func<Guid, ShippingDecideRequest, CancellationToken, Task<BankApiResult<ShippingDecideResultDto>>> decide,
    Func<ShippingStepItemDto, ShippingCandidatesDto?, Task<BankShippingChoice?>> prompt,
    Func<Guid, ShippingDecideResultDto, string?> applyEffects,
    Func<Task> refresh,
    Action<string> showNotice,
    Action<Guid> selectionIsStale,
    ILogger log)
{
    internal const string Stale = "Bilgi değişti, yenilendi. Siparişleri yeniden seçin.";
    private const string ModeOff = "Mod kapalı. ‘Elle gir’ sekmesini kullanın.";

    internal async Task RunAsync(ShippingStepItemDto step, bool clearPreMark, CancellationToken ct)
    {
        bool Current() => !ct.IsCancellationRequested && isCurrent();
        if (!Current()) return;
        if (!isSalesOn())
        {
            showNotice(ModeOff);
            return;
        }

        ShippingCandidatesDto? candidates = null;
        if (step.Selectable)
        {
            var response = await getCandidates(step.Id, ct);
            if (!Current()) return;
            if (response is not { Status: 200, Value: { } value })
            {
                await HandleFailureAsync(step.Id, response.Status, response.Code);
                return;
            }
            candidates = clearPreMark ? value with { PreMarked = null } : value;
        }

        var choice = await prompt(step, candidates);
        if (!Current() || choice is null) return;
        if (!isSalesOn())
        {
            showNotice(ModeOff);
            return;
        }

        if (!step.AllowedDecisions.Contains(choice.Decision, StringComparer.Ordinal)) return;
        var requestId = Guid.NewGuid();
        var request = new ShippingDecideRequest(choice.Decision, candidates?.StepVersion ?? step.Version,
            step.Selectable ? null : step.Shipment?.Version, requestId, step.Selectable ? choice.Orders : null);
        if (step.Selectable && (request.OrderIds is null || (request.OrderIds.Count == 0 && choice.Decision != "normal")))
            return;

        var result = await decide(step.Id, request, ct);
        if (!Current()) return;
        if (result is not { Status: 200, Value: { } valueResult })
        {
            await HandleFailureAsync(step.Id, result.Status, result.Code);
            return;
        }

        var message = valueResult switch
        {
            { Shipped: true } => "Dosya zaten kargoya verilmiş.",
            { Stored: true, Reason: "sessionlive" } => "Karar kaydedildi, yayın devri bekleniyor.",
            { Stored: true } => "Karar kaydedildi, bağlama bekleniyor.",
            _ => "Kargo kararı uygulandı."
        };
        var secondary = applyEffects(requestId, valueResult);
        showNotice(secondary is null ? message : $"{message} {secondary}");
        await refresh();

        async Task HandleFailureAsync(Guid id, int status, string? code)
        {
            if (!Current()) return;
            var message = code switch
            {
                "stale" => Stale,
                "mode-off" => ModeOff,
                "too-many-candidates" => "Sipariş adayı sayısı sınırı aşıldı. Bu kartta seçim açılamıyor.",
                "sibling-pending" => "Bağlı bir kargo adımı bekliyor. Listeyi yenileyip kartı yeniden açın.",
                "orders-not-allowed" or "invalid-request" or "invalid-decision" =>
                    "Kargo kararı kabul edilmedi. Güncel kartı açıp yeniden kontrol edin.",
                _ when status == 404 => "Kargo adımı artık listede yok. Liste yenilendi.",
                _ => "Kargo işleminin sonucu doğrulanamadı. Güncel durumu kontrol edin."
            };
            if (code is "orders-not-allowed" or "invalid-request" or "invalid-decision")
                log.LogWarning("Banka kargo kararı reddedildi: {Code}, {StepId}", code, id);
            if (code == "stale") selectionIsStale(id);
            showNotice(message);
            if (code is "stale" or "mode-off" or "sibling-pending" || status == 404) await refresh();
        }
    }
}

internal sealed record BankShippingChoice(string Decision, IReadOnlyList<ShippingOrderTokenDto>? Orders = null);
