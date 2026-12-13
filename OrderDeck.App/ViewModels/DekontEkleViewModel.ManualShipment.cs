using Microsoft.Extensions.Logging;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Shared.Sales;

namespace OrderDeck.App.ViewModels;

public sealed partial class DekontEkleViewModel
{
    private const string ManualScopeChanged = "Satış senkronu, oturum veya müşteri değişti. Yeniden kaydedip siparişleri seçin.";
    private int _formRevision;
    private bool _selectionWasStale;
    private Drawer? _manualShipmentDrawer;
    private Func<bool>? _selectionIsCurrent;
    private ShipmentDirective? _submittedDirective;

    // IsSaving seçiciden önce de açıktır. Beklet ve Alıcı öder için bağlama ile
    // yönerge iki ayrı komuttur. İkinci komutun sonucu alınana kadar form değişemez.
    public bool CanEdit => _submittedDirective is null or ShipmentDirective.Normal;
    internal Action? ManualShipmentCompleted { get; set; }

    partial void OnIsSavingChanged(bool value)
    {
        // SaveAsync hata metnini de belirledikten sonra kilidi kaldır ve sonucu kabuğa ver.
        if (value || _submittedDirective is null) return;
        _submittedDirective = null;
        OnPropertyChanged(nameof(CanEdit));
        ManualShipmentCompleted?.Invoke();
    }

    public bool ShowLocalAttachWarning => !_shipping.Current().LicenseWide;

    internal void RefreshManualShipmentContext()
    {
        OnPropertyChanged(nameof(ShowLocalAttachWarning));
        if (_selectionIsCurrent?.Invoke() == false && _manualShipmentDrawer is { } drawer)
        {
            ErrorMessage = ManualScopeChanged;
            drawer.Close(false);
        }
    }

    internal void InvalidateManualShipment()
    {
        Interlocked.Increment(ref _formRevision);
        _manualShipmentDrawer?.Close(false);
    }

    private async Task<bool> SaveSelectedShipmentAsync(Customer customer, PaymentMatcherService.MatchResult? shortage,
        int revision, ManualShipmentSelection selection)
    {
        if (selection.Warning is { } warning)
        {
            ErrorMessage = warning;
            return false;
        }
        if (_drawers is not { } drawers) return false;

        var person = _customers.GetPaymentPerson(customer.Id);
        var directive = ShipmentDirective.Normal;
        _selectionIsCurrent = IsCurrent;
        try
        {
            if (shortage is not null)
            {
                var shortageVm = new ShipmentDirectiveDialogViewModel(shortage);
                await ShowAsync("Kargo Ücreti Eksik", drawer => new ShipmentDirectiveDrawer(drawer, shortageVm));
                if (!IsCurrent()) return ChangedScope();
                if (shortageVm.ChosenDirective is not { } chosen) return false;
                directive = chosen;
                // Yönerge açıkken gelen satış değişiklikleri seçicide güncel sürümüyle görünür.
                var fresh = _shipmentEditor.GetManualShipmentCandidates(customer.Id);
                if (!fresh.IsModeOn || (selection.Scope is { } before
                    && !BankShippingStepsViewModel.IsSameScope(before, fresh.Scope))) return ChangedScope();
                if (fresh.Warning is { } unavailable)
                {
                    ErrorMessage = unavailable;
                    return false;
                }
                selection = fresh;
            }

            var verified = await _shipmentEditor.VerifyManualShipmentCandidatesAsync(selection);
            if (!IsCurrent()) return ChangedScope();
            if (verified.Warning is { } verificationWarning)
            {
                ErrorMessage = verificationWarning;
                return false;
            }
            selection = verified;

            var snapshot = _shipping.Current().Settings;
            var vm = CreateManualSelection(selection, person, snapshot, ParseAmount(AmountText)!.Value);
            await ShowAsync("Ödenen siparişleri seç", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            if (!IsCurrent()) return ChangedScope();
            if (vm.Result is not { } choice) return false;
            if (choice.CloseWithoutAttach)
            {
                _log.LogInformation("Gelen ödeme kargo formu bağlamadan kapatıldı: {CustomerId}", customer.Id);
                return true;
            }

            var expected = choice.Orders.Select(o => new SalesCommandExpected(o.Id, o.Version)).ToArray();
            _submittedDirective = directive;
            OnPropertyChanged(nameof(CanEdit));
            var result = await _shipmentEditor.RunSelectedManualShipmentAsync(customer.Id, directive, selection, expected,
                intentIsCurrent: IsIntentCurrent);
            if (!result.AttachApplied)
            {
                var isStale = result.CommandStatus == SalesCommandStatus.Stale;
                _selectionWasStale |= isStale;
                ErrorMessage = isStale
                    ? "Siparişler değişti. Kaydet ile güncel listeyi açıp siparişleri yeniden seçin."
                    : result.Warning ?? "Siparişler bağlanamadı. Güncel durumu kontrol edin.";
                return false;
            }

            if (!IsCurrent())
            {
                ShipmentWarning = $"Siparişler bağlandı. {result.Warning ?? ManualScopeChanged}";
                return true;
            }

            if (directive == ShipmentDirective.RecipientPays && result.DirectiveApplied)
            {
                const string flagWarning =
                    "Siparişler bağlandı ve kargo kararı uygulandı. Alıcı ödemeli müşteri işareti kurulamadı.";
                try
                {
                    if (!_customers.TrySetRecipientPaysActiveIfPresent(customer.Id, person.LeasedId, true,
                            write => IsIntentCurrentIn(write)
                                && _shipmentEditor.IsManualShipmentSelectionCurrent(customer.Id, selection, write)))
                        ShipmentWarning = flagWarning;
                }
                catch (Exception ex)
                {
                    _log.LogWarning("Alıcı ödemeli işareti yazılamadı: {CustomerId}, {ErrorType}",
                        person.LeasedId, ex.GetType().Name);
                    ShipmentWarning = flagWarning;
                }
            }
            if (result.Warning is { } partial) ShipmentWarning = $"Siparişler bağlandı. {partial}";
            if (result.Threshold is { Shipment: { } file } context)
            {
                var threshold = new ShipmentThresholdDialogViewModel(context,
                    $"{CustomerPlatform}/{CustomerUsername}", snapshot.FreeShippingThreshold ?? 0m);
                await ShowAsync("Ücretsiz Kargo Hakkı", drawer => new ShipmentThresholdDrawer(drawer, threshold));
                if (!IsCurrent())
                {
                    ShipmentWarning = "Siparişler bağlandı. Oturum değiştiği için eşik kararı gönderilemedi.";
                    return true;
                }
                if (threshold.ChosenDecision is { } decision)
                {
                    try
                    {
                        var settled = await _shipmentEditor.DecideSelectedManualShipmentAsync(
                            customer.Id, selection, file, decision, intentIsCurrent: IsIntentCurrent);
                        if (settled.Problem is { } problem) ShipmentWarning = $"Siparişler bağlandı. {problem}";
                        else if (IsCurrent() && decision == ShipmentDecision.ShipNow && _paymentRequest is not null
                            && settled.Shipment is { } shipment) TriggerShippingWonWhatsApp(shipment, settled.PooledAmount);
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning("Kargo eşiği kararı doğrulanamadı: {ShipmentId}, {ErrorType}", file.Id, ex.GetType().Name);
                        ShipmentWarning = "Siparişler bağlandı. Eşik kararının sonucunu kargo dosyasından kontrol edin.";
                    }
                }
            }
            return true;
        }
        finally
        {
            _selectionIsCurrent = null;
        }

        bool IsCurrent() => IsIntentCurrent() && ResolveCustomer()?.Id == customer.Id
            && _shipmentEditor.IsManualShipmentSelectionCurrent(customer.Id, selection);

        bool IsIntentCurrent() => IsIntentCurrentIn(null);

        bool IsIntentCurrentIn(DbWrite? write) => revision == Volatile.Read(ref _formRevision)
            && _customers.GetPaymentPerson(customer.Id, write) is { } currentPerson
            && currentPerson.LeasedId == person.LeasedId && currentPerson.MemberKey == person.MemberKey
            && revision == Volatile.Read(ref _formRevision);

        bool ChangedScope()
        {
            ErrorMessage = ManualScopeChanged;
            return false;
        }

        async Task ShowAsync(string title, Func<Drawer, object> create)
        {
            try
            {
                await drawers.ShowAsync(title, drawer =>
                {
                    _manualShipmentDrawer = drawer;
                    return create(drawer);
                });
            }
            finally { _manualShipmentDrawer = null; }
        }
    }

    private ShipmentOrderSelectionViewModel CreateManualSelection(ManualShipmentSelection selection, PaymentPerson person,
        ShippingSettings shipping, decimal payment)
    {
        var streams = new List<ShipmentSelectionStream>();
        var orders = new List<ShipmentSelectionOrder>();
        foreach (var group in selection.Candidates.GroupBy(c => c.Label.SessionId))
        {
            Guid.TryParse(group.Key, out var streamId);
            var session = _sessions.GetById(group.Key);
            var live = session is { EndedAt: null, ReleasedAt: null };
            if (session is not null)
                streams.Add(new ShipmentSelectionStream(streamId, DateTimeOffset.FromUnixTimeSeconds(session.StartedAt), live));

            var badges = _paymentBadges?.Badges(group.Key, group.Select(c => c.Label).ToArray());
            foreach (var candidate in group)
            {
                var label = candidate.Label;
                var orderId = Guid.TryParse(label.Id, out var parsed) ? parsed : Guid.NewGuid();
                orders.Add(new ShipmentSelectionOrder(orderId, candidate.Expected?.Version ?? -1,
                    streamId, label.Platform, label.Code, label.Price, label.IsShippingFee,
                    InRequest: badges?.RequestedLabels.Contains(label.Id) == true,
                    PaidRequest: candidate.PaidRequest ?? (badges?.BalancePaidLabels.Contains(label.Id) == true),
                    Blocked: candidate.Expected is null, Live: live, WaitsForRelease: false,
                    BlockedReason: candidate.IneligibleReason));
            }
        }

        var unpaid = orders.Where(row => !row.PaidRequest).ToArray();
        var products = unpaid.Where(row => !row.IsShippingFee).ToArray();
        var productTotal = products.Sum(row => row.Price);
        var fee = ShippingRules.FeeToRequest(shipping.FreeShippingThreshold, shipping.ShippingFee,
            productTotal, person.RecipientPaysActive);
        var onlyOneStream = products.Length > 0 && unpaid.Select(row => row.StreamId).Distinct().Count() == 1
            && unpaid.All(row => row.StreamId != Guid.Empty && !row.Blocked
                && streams.Any(stream => stream.Id == row.StreamId));
        var anotherMemberHasOrders = person.MemberIds.Where(id => id != person.LeasedId)
            .Any(id => _labelRepository?.GetUnattachedByCustomer(id).Count != 0);
        var canPreMark = selection.CanSuggestSelection && !_selectionWasStale
            && onlyOneStream && !anotherMemberHasOrders;
        var shortBy = canPreMark && payment < productTotal + fee ? productTotal + fee - payment : (decimal?)null;
        var mark = canPreMark && shortBy is null
            ? new ShipmentSelectionPreMark("single-stream", products.Select(row => row.Id).ToArray()) : null;
        return new ShipmentOrderSelectionViewModel(new ShipmentSelectionInput(null, payment,
                new ShipmentSelectionShipping(shipping.FreeShippingThreshold, shipping.ShippingFee, person.RecipientPaysActive),
                streams, orders, mark, shortBy),
            [new ShipmentSelectionDecision("attach", "Seçilenleri bağla")],
            new ShipmentSelectionDecision("close", "Bağlamadan kapat"), stale: _selectionWasStale);
    }
}
