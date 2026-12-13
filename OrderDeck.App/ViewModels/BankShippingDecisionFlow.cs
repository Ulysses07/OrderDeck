using Microsoft.Extensions.Logging;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

internal sealed class BankShippingDecisionFlow(
    Func<bool> isPromptCurrent,
    Func<bool> isScopeCurrent,
    Func<bool> isUiCurrent,
    Func<bool> isSalesOn,
    Func<Guid, CancellationToken, Task<BankApiResult<ShippingCandidatesDto>>> getCandidates,
    Func<Guid, ShippingDecideRequest, CancellationToken, Task<BankApiResult<ShippingDecideResultDto>>> decide,
    Func<ShippingStepItemDto, ShippingCandidatesDto?, Task<BankShippingChoice?>> prompt,
    Func<Guid, ShippingDecideResultDto, string?> applyEffects,
    Func<Task> refresh,
    Func<Guid, ShippingStepItemDto?> currentStep,
    Action<string> showNotice,
    Action<Guid> selectionIsStale,
    ILogger log)
{
    internal const string Stale = "Bilgi değişti, yenilendi";
    private const string ModeOff = "Mod kapalı. ‘Elle gir’ sekmesini kullanın.";

    internal async Task RunAsync(ShippingStepItemDto step, bool clearPreMark, CancellationToken uiToken)
    {
        bool CanPrompt() => !uiToken.IsCancellationRequested && isPromptCurrent();

        // Kart, aday yanıtını veya operatörü beklerken bir kez daha değişebilir.
        ShippingStepItemDto? CurrentSelectionStep()
        {
            var current = currentStep(step.Id);
            return current is { Selectable: true } && current.Customer.Id == step.Customer.Id
                && current.PaymentId == step.PaymentId ? current : null;
        }

        var reselecting = false;
        while (CanPrompt())
        {
            if (!isSalesOn())
            {
                showNotice(ModeOff);
                return;
            }

            ShippingCandidatesDto? candidates = null;
            if (step.Selectable)
            {
                BankApiResult<ShippingCandidatesDto>? response;
                try { response = await getCandidates(step.Id, uiToken); }
                catch (OperationCanceledException) when (uiToken.IsCancellationRequested) { response = null; }
                if (response is null || !CanPrompt())
                {
                    if (reselecting && isUiCurrent()) showNotice(Stale);
                    return;
                }
                if (response is not { Status: 200, Value: { } value })
                {
                    await HandleFailureAsync(response.Status, response.Code, showInUi: true);
                    return;
                }
                if (!isSalesOn())
                {
                    showNotice(ModeOff);
                    return;
                }
                if (reselecting) showNotice(Stale);
                if (clearPreMark)
                {
                    if (CurrentSelectionStep() is not { } fresh) return;
                    step = fresh;
                }
                candidates = clearPreMark ? value with { PreMarked = null } : value;
            }

            var choice = await prompt(step, candidates);
            if (!CanPrompt() || choice is null) return;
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

            if (!CanPrompt() || (clearPreMark && step.Selectable && CurrentSelectionStep() is null)) return;
            // Onaylanan POST, çekmece kapansa da sunucuda işlenmiş olabilir.
            var result = await decide(step.Id, request, CancellationToken.None);
            if (!isScopeCurrent()) return;
            if (result is not { Status: 200, Value: { } valueResult })
            {
                if (result is not { Status: 409, Code: "stale" } || !step.Selectable || !CanPrompt() || !isUiCurrent())
                {
                    await HandleFailureAsync(result.Status, result.Code, showInUi: isUiCurrent());
                    return;
                }

                // Kart ve adaylar ayrı ayrı okunur. Sonucu, yeni seçimi gerçekten
                // sunabildiğimiz yerde veya devam edemediğimiz anda bir kez bildir.
                selectionIsStale(step.Id);
                await refresh();
                if (!isUiCurrent()) return;
                if (!CanPrompt() || CurrentSelectionStep() is null)
                {
                    showNotice(Stale);
                    return;
                }
                reselecting = true;
                clearPreMark = true;
                continue;
            }

            var secondary = applyEffects(requestId, valueResult);
            if (!isUiCurrent()) return;

            var message = valueResult switch
            {
                { Shipped: true } => "Dosya zaten kargoya verilmiş.",
                { Stored: true, Reason: "sessionlive" } => "Karar kaydedildi, yayın devri bekleniyor.",
                { Stored: true } => "Karar kaydedildi, bağlama bekleniyor.",
                _ => "Kargo kararı uygulandı."
            };
            showNotice(secondary is null ? message : $"{message} {secondary}");
            await refresh();
            return;
        }

        async Task HandleFailureAsync(int status, string? code, bool showInUi)
        {
            if (code == "stale") selectionIsStale(step.Id);
            if (!showInUi) return;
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
                log.LogWarning("Banka kargo kararı reddedildi: {Code}, {StepId}", code, step.Id);
            showNotice(message);
            if (code is "stale" or "mode-off" or "sibling-pending" || status == 404) await refresh();
        }
    }
}

internal sealed record BankShippingChoice(string Decision, IReadOnlyList<ShippingOrderTokenDto>? Orders = null);
