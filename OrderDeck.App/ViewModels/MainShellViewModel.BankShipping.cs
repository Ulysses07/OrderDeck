using System.Windows;
using Microsoft.Extensions.Logging;
using OrderDeck.App.Formatting;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

public sealed partial class MainShellViewModel
{
    private async Task ShowBankShippingDecisionAsync(GelenOdemelerViewModel owner, BankTransfersViewModel transfers,
        BankShippingStepsViewModel shipping, ShippingStepItemDto step, BankStateObservation scope, Func<bool> isPromptCurrent)
    {
        bool OwnsUi() => !_disposed && _openGelenOdemeler == owner;
        if (_drawers is not { } drawers || owner.BankApi is not { } api || !OwnsUi() || !isPromptCurrent())
            return;

        using var uiLifetime = new CancellationTokenSource();
        Drawer? openDrawer = null;
        using var selector = new ShipmentOrderSelectionDrawer.Session(drawers, drawer => openDrawer = drawer);
        bool IsInFront() => _pages?.CurrentKey is null
            && (openDrawer ?? _gelenOdemelerDrawer) is { IsTop: true, Completion.IsCompleted: false };

        bool CanSubmit() => !_disposed && scope.CanSubmitTo(_bankStateSource?.GetBankObservation());

        void Invalidate()
        {
            uiLifetime.Cancel();
            openDrawer?.Finish(false);
        }

        void ShowShellNotice(string notice)
        {
            if (OwnsUi()) shipping.Notice = null;
            if (notice == BankShippingDecisionFlow.Stale)
            {
                openDrawer?.Finish(false);
                // Sayaç gözlemi çekmeceye yansımadan sıfırlanmış olabilir.
                notice += shipping.HasCard && isPromptCurrent()
                    ? ". Kargo kararı uygulanmadı. Havaleler'de kargo kartını yeniden açın."
                    : ". Kargo kararı uygulanmadı. Havaleler'de güncel durumu kontrol edin.";
            }
            ShowBankShippingNotice(scope, notice);
        }

        shipping.DecisionUiInvalidated += Invalidate;
        try
        {
            var flow = new BankShippingDecisionFlow(
                isPromptCurrent: () => OwnsUi() && isPromptCurrent(),
                isInFront: IsInFront,
                isScopeCurrent: () => !_disposed
                    && _bankStateSource?.IsBankPostIdentityCurrent(scope) == true,
                isUiCurrent: () => OwnsUi() && shipping.IsUiCurrent(scope),
                isSalesOn: () => owner.ShippingSettings?.Current().LicenseWide == true,
                isObservationFresh: CanSubmit,
                (id, ct) => api.GetBankShippingCandidatesAsync(scope.LicenseId, id, ct, scope.AuthGeneration),
                (id, request, ct) => api.DecideBankShippingStepAsync(
                    scope.LicenseId, id, request, scope.AuthGeneration, ct, CanSubmit),
                PromptAsync, (requestId, result) => owner.ShippingEffects?.Apply(scope, requestId, result),
                () => Task.WhenAll(shipping.RefreshAsync(),
                    transfers.Lane == BankTransferLane.Approved ? transfers.RefreshAsync() : Task.CompletedTask),
                id => shipping.Rows.FirstOrDefault(row => row.Step.Id == id && row.CanDecide)?.Step,
                notice => shipping.Notice = notice, ShowShellNotice, shipping.MarkSelectionStale,
                shipping.InvalidateUnconfirmedStep, _log);
            await flow.RunAsync(step, shipping.NeedsFreshSelection(step.Id), uiLifetime.Token);
        }
        catch (OperationCanceledException) when (uiLifetime.IsCancellationRequested) { }
        finally
        {
            shipping.DecisionUiInvalidated -= Invalidate;
        }

        async Task ShowAsync(string title, Func<Drawer, FrameworkElement> create)
        {
            try
            {
                await drawers.ShowAsync(title, drawer =>
                {
                    openDrawer = drawer;
                    return create(drawer);
                });
            }
            finally { openDrawer = null; }
        }

        async Task<BankShippingChoice?> PromptAsync(ShippingStepItemDto row, ShippingCandidatesDto? candidates)
        {
            if (candidates is not null)
            {
                var input = new ShipmentSelectionInput(candidates.StepVersion, candidates.Payment,
                    new ShipmentSelectionShipping(candidates.Shipping.Threshold, candidates.Shipping.Fee,
                        candidates.Shipping.RecipientPays),
                    candidates.Streams.Select(s => new ShipmentSelectionStream(s.Id, s.StartedAt, s.Live)).ToArray(),
                    BankSelectionOrders(candidates.Orders, LocalAccountText),
                    candidates.PreMarked is { } pre ? new ShipmentSelectionPreMark(pre.Kind, pre.OrderIds) : null,
                    candidates.ShortBy,
                    candidates.OldestPrefix is { } prefix
                        ? new ShipmentSelectionPrefix(prefix.OrderCount, prefix.ProductTotal, prefix.Fee) : null,
                    candidates.LastStream is { } last
                        ? new ShipmentSelectionLastStream(last.StreamId, last.ProductTotal, last.Fee, last.Difference) : null);
                var choices = new ShipmentSelectionDecision[]
                {
                    new("normal", "Normal"),
                    new("hold", "Kargo beklesin"),
                    new("recipient-pays", "Alıcı ödemeli")
                }.Where(choice => row.AllowedDecisions.Contains(choice.Value)).ToArray();
                var vm = new ShipmentOrderSelectionViewModel(input, choices,
                    row.AllowedDecisions.Contains("normal") ? new("normal", "Normal (bağlamadan kapat)") : null,
                    stale: shipping.NeedsFreshSelection(row.Id), localAddressKey: LocalAddressKey);
                // Zorunlu kapanış onaydan hemen sonra yetişirse alınmış cevabı
                // akışa ilet. Geçersiz kartta gönderim yapılmadığını o bildirir.
                var choice = await selector.ChooseAsync(vm) ?? vm.Result;
                return choice is null ? null : new BankShippingChoice(choice.Decision,
                    choice.Orders.Select(o => new ShippingOrderTokenDto(o.Id, o.Version)).ToArray());
            }

            if (row.Reason == "threshold")
            {
                var snapshot = owner.ShippingSettings?.Current().Settings;
                var vm = new ShipmentThresholdDialogViewModel(row, snapshot?.FreeShippingThreshold, snapshot?.ShippingFee);
                await ShowAsync("Ücretsiz Kargo Hakkı", drawer => new ShipmentThresholdDrawer(drawer, vm));
                return vm.ChosenDecision switch
                {
                    ShipmentDecision.ShipNow => new("ship-now"),
                    ShipmentDecision.Hold => new("hold"),
                    _ => null
                };
            }

            var directive = new ShipmentDirectiveDialogViewModel(row);
            await ShowAsync("Kargo yönergesi", drawer => new ShipmentDirectiveDrawer(drawer, directive));
            return directive.ChosenDirective switch
            {
                ShipmentDirective.Hold => new("hold"),
                ShipmentDirective.RecipientPays => new("recipient-pays"),
                ShipmentDirective.Normal => new("normal"),
                _ => null
            };
        }
    }

    /// <summary>
    /// Banka kargo adımının seçim satırları (spec 2026-12-21 §9.2): her satır hesabını taşır. Sunucunun tanıtıcısı
    /// (<see cref="ShippingCandidateDto.Handle"/>) varsa o, yoksa (eski sunucu ya da tek satırlı kişi) satırın müşterisinin
    /// yerel kaydından (<paramref name="localAccount"/>, müşteri başına bir kez okunur).
    /// </summary>
    internal static ShipmentSelectionOrder[] BankSelectionOrders(
        IReadOnlyList<ShippingCandidateDto> orders, Func<string, string?> localAccount)
    {
        var local = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Account(ShippingCandidateDto o)
        {
            if (o.Handle is { } handle) return CustomerIdentityText.ServerAccountText(o.Platform, handle);
            if (!local.TryGetValue(o.CustomerId, out var text)) local[o.CustomerId] = text = localAccount(o.CustomerId);
            return text;
        }

        return orders.Select(o => new ShipmentSelectionOrder(o.Id, o.Version, o.StreamId,
            o.Platform, o.Code, o.Price, o.IsShippingFee, o.InRequest, o.UnallocatedRequest,
            o.PaidRequest, o.Blocked, o.Live, Account: Account(o), CustomerId: o.CustomerId)).ToArray();
    }

    /// <summary>Yerel müşteriden hesap metni; okunamazsa satır hesapsız gösterilir (seçim akışı durmaz).</summary>
    private string? LocalAccountText(string customerId)
    {
        try { return CustomerIdentityText.AccountText(_customerRepo, customerId); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Banka seçim listesi: satırın hesabı yerelden okunamadı ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Kırmızı adres satırı için satırın yerel adres anahtarı (spec 2026-12-21 §9.2, A5); okunamazsa satır
    /// karşılaştırmaya girmez.</summary>
    private string? LocalAddressKey(string customerId)
    {
        try { return AddressWarningText.LocalAddressKey(_customerRepo, customerId); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Banka seçim listesi: satırın adresi yerelden okunamadı ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }
}
