using Microsoft.Extensions.Logging;
using OrderDeck.App.Services.Sync;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

internal sealed class BankShippingDecisionFlow(
    Func<bool> isPromptCurrent,
    Func<bool> isInFront,
    Func<bool> isScopeCurrent,
    Func<bool> isUiCurrent,
    Func<bool> isSalesOn,
    Func<bool> isObservationFresh,
    Func<Guid, CancellationToken, Task<BankApiResult<ShippingCandidatesDto>>> getCandidates,
    Func<Guid, ShippingDecideRequest, CancellationToken, Task<BankApiResult<ShippingDecideResultDto>>> decide,
    Func<ShippingStepItemDto, ShippingCandidatesDto?, Task<BankShippingChoice?>> prompt,
    Func<Guid, ShippingDecideResultDto, string?> applyEffects,
    Func<Task> refresh,
    Func<Guid, ShippingStepItemDto?> currentStep,
    Action<string> showNotice,
    Action<string> showShellNotice,
    Action<Guid> selectionIsStale,
    Action<Guid> invalidateUnconfirmedStep,
    ILogger log)
{
    internal const string Stale = "Bilgi değişti, yenilendi";
    private const string ModeOff = "Mod kapalı: 'Elle gir' kullanın";
    private const string NotSent = "Kargo kararı gönderilmedi. Havaleler'de güncel durumu kontrol edin.";
    private const string Unconfirmed = "Kargo işleminin sonucu doğrulanamadı. Güncel durumu kontrol edin.";

    internal async Task RunAsync(ShippingStepItemDto step, bool clearPreMark, CancellationToken uiToken)
    {
        bool IsCurrent() => !uiToken.IsCancellationRequested && isPromptCurrent();
        bool CanPrompt() => IsCurrent() && isInFront();

        // Kart, aday yanıtını veya operatörü beklerken bir kez daha değişebilir.
        ShippingStepItemDto? CurrentStep()
        {
            var current = currentStep(step.Id);
            return current is not null && current.Selectable == step.Selectable
                && current.Customer.Id == step.Customer.Id && current.PaymentId == step.PaymentId
                && (step.Selectable || current.Shipment?.Id == step.Shipment?.Id) ? current : null;
        }

        // Yenilenmiş seçici gerçekten açılana kadar 409 da teslim bekleyen bir sonuçtur.
        // Onay başına bir kez tüketilir. Yeni bir onay kendi sonucunu üretir.
        string? pendingResult = null;
        void DeliverResult(bool shellOnly = false)
        {
            if (pendingResult is not { } message) return;
            pendingResult = null;
            if (!isScopeCurrent()) return;
            if (!shellOnly && isUiCurrent() && isInFront()) showNotice(message);
            else showShellNotice(message);
        }

        bool CheckMode()
        {
            if (isSalesOn()) return true;
            if (pendingResult is not null) pendingResult = $"Kargo kararı uygulanmadı. {ModeOff}";
            else showNotice(ModeOff);
            return false;
        }

        try
        {
            while (CanPrompt())
            {
                if (!CheckMode()) return;

                ShippingCandidatesDto? candidates = null;
                if (step.Selectable)
                {
                    BankApiResult<ShippingCandidatesDto>? response;
                    try { response = await getCandidates(step.Id, uiToken); }
                    catch (OperationCanceledException) when (uiToken.IsCancellationRequested) { response = null; }
                    if (pendingResult is not null && !isScopeCurrent()) return;
                    if (response is null)
                    {
                        DeliverResult();
                        return;
                    }
                    if (!CanPrompt()) return;
                    if (response is not { Status: 200, Value: { } value })
                    {
                        await HandleFailureAsync(response.Status, response.Code, readingCandidates: true);
                        return;
                    }
                    if (!CheckMode()) return;
                    if (CurrentStep() is not { } fresh || value.StepVersion < fresh.Version) return;
                    step = fresh;
                    candidates = clearPreMark ? value with { PreMarked = null } : value;
                    DeliverResult();
                }

                var choice = await prompt(step, candidates);
                if (choice is null || !isScopeCurrent()) return;

                // Üstte başka bir görünüm açılması alınmış onayı geçersiz kılmaz.
                // Kararı yalnız onaylanan kart ve sipariş sürümleriyle gönder.
                if (!IsCurrent() || CurrentStep() is not { } current
                    || !step.AllowedDecisions.Contains(choice.Decision, StringComparer.Ordinal)
                    || !current.AllowedDecisions.Contains(choice.Decision, StringComparer.Ordinal)
                    || (step.Selectable && (choice.Orders is null || (choice.Orders.Count == 0 && choice.Decision != "normal"))))
                {
                    pendingResult = NotSent;
                    return;
                }
                if (!isSalesOn())
                {
                    pendingResult = $"Kargo kararı gönderilmedi. {ModeOff}";
                    return;
                }

                if (!isObservationFresh())
                {
                    pendingResult = $"Kargo kararı gönderilmedi. {SalesCommandMessages.BankConnectionPending}";
                    return;
                }
                var requestId = Guid.NewGuid();
                var request = new ShippingDecideRequest(choice.Decision, candidates?.StepVersion ?? step.Version,
                    step.Selectable ? null : step.Shipment?.Version, requestId, step.Selectable ? choice.Orders : null);
                // Onaylanan POST, çekmece kapansa da sunucuda işlenmiş olabilir.
                pendingResult = Unconfirmed;
                var result = await decide(step.Id, request, CancellationToken.None);
                if (!isScopeCurrent()) return;
                if (result is not { Status: 200, Value: { } valueResult } || !MatchesRequest(request, valueResult))
                {
                    // POST işlenmiş olabilir. Tekrar göndermeden güncel kartı oku.
                    if (result.Status is 408 or >= 500 or (>= 200 and < 300)
                        || result is { Status: 0, Code: "network" or null })
                    {
                        if (isUiCurrent()) invalidateUnconfirmedStep(step.Id);
                        await CompleteAsync(reload: true);
                        return;
                    }
                    if (result is not { Status: 409, Code: "stale" } || !step.Selectable || !CanPrompt() || !isUiCurrent())
                    {
                        await HandleFailureAsync(result.Status, result.Code);
                        return;
                    }

                    pendingResult = Stale;
                    selectionIsStale(step.Id);
                    await refresh();
                    if (!isScopeCurrent() || !CanPrompt() || CurrentStep() is null) return;
                    clearPreMark = true;
                    continue;
                }

                pendingResult = valueResult switch
                {
                    { Shipped: true } => "Dosya zaten kargoya verilmiş.",
                    { Stored: true, Reason: "sessionlive" } => "Karar kaydedildi, yayın devri bekleniyor.",
                    { Stored: true } => "Karar kaydedildi, bağlama bekleniyor.",
                    _ => "Kargo kararı uygulandı."
                };
                if (!valueResult.Shipped && applyEffects(requestId, valueResult) is { } secondary)
                    pendingResult += $" {secondary}";
                await CompleteAsync(reload: true);
                return;
            }
        }
        finally
        {
            // Kart veya seçici artık açılamıyorsa sonucu aynı hesabın şeridine bırak.
            DeliverResult(shellOnly: true);
        }

        async Task CompleteAsync(bool reload)
        {
            if (reload && isScopeCurrent() && isUiCurrent())
            {
                if (!isInFront()) DeliverResult(shellOnly: true);
                await refresh();
            }
            DeliverResult();
        }

        async Task HandleFailureAsync(int status, string? code, bool readingCandidates = false)
        {
            var afterStale = readingCandidates && pendingResult is not null;
            if (code == "stale" && !afterStale) selectionIsStale(step.Id);
            var message = code switch
            {
                "submission-blocked" => $"Kargo kararı gönderilmedi. {SalesCommandMessages.BankConnectionPending}",
                "stale" => Stale,
                "mode-off" => ModeOff,
                "too-many-candidates" => "Sipariş adayı sayısı sınırı aşıldı. Bu kartta seçim açılamıyor.",
                "sibling-pending" => "Bağlı bir kargo adımı bekliyor. Listeyi yenileyip kartı yeniden açın.",
                "orders-not-allowed" => "Karar gönderilemedi",
                "invalid-request" or "invalid-decision" =>
                    "Kargo kararı kabul edilmedi. Güncel kartı açıp yeniden kontrol edin.",
                _ when status == 404 => "Kargo adımı artık listede yok. Liste yenilendi.",
                _ when afterStale => "Siparişler okunamadı. Havaleler'de kargo kartını yeniden açın.",
                _ => Unconfirmed
            };
            if (code is "orders-not-allowed" or "invalid-request" or "invalid-decision")
                log.LogWarning("Banka kargo kararı reddedildi: {Code}, {StepId}", code, step.Id);
            var reload = code is "stale" or "mode-off" or "sibling-pending" || status == 404;
            if (readingCandidates)
            {
                if (afterStale) pendingResult = code == "stale" ? Stale : $"Kargo kararı uygulanmadı. {message}";
                else showNotice(message);
                if (reload && isUiCurrent()) await refresh();
                return;
            }
            pendingResult = message;
            await CompleteAsync(reload);
        }
    }

    private static bool MatchesRequest(ShippingDecideRequest request, ShippingDecideResultDto result)
    {
        if (request.StepVersion is not { } version || result.StepVersion != (long)version + 1
            || string.IsNullOrWhiteSpace(result.CustomerKey)) return false;

        var hasFile = result.ShipmentId is { } id && id != Guid.Empty && result.ShipmentVersion is >= 0;
        var noFile = result.ShipmentId is null && result.ShipmentVersion is null;
        if (result.Shipped)
            return request.OrderIds is null && hasFile
                && request.ShipmentVersion is { } sentVersion && result.ShipmentVersion == sentVersion
                && result is { State: "bound", Reason: null, Stored: false, Decision: null };
        if (result.Decision != request.Decision) return false;

        if (request.OrderIds is { Count: 0 })
            return noFile && result is { State: "bound", Reason: null, Stored: false };
        if (result.Stored)
            return noFile && result is { State: "waiting", Reason: null or "sessionlive" };
        if (result.State == "boundneedsdecision")
            return hasFile && result is { Reason: "threshold", Decision: "normal" };

        // Seçilenlerin tümü kardeş adımlara aitse bu adım dosyasız bağlanabilir.
        return result is { State: "bound", Reason: null } && (hasFile || (request.OrderIds is not null && noFile));
    }
}

internal sealed record BankShippingChoice(string Decision, IReadOnlyList<ShippingOrderTokenDto>? Orders = null);
