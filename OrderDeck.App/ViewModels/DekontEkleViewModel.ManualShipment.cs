using Microsoft.Extensions.Logging;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Pages;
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
    private const string CheckAttachedShipment = "Siparişler bağlandı. Kargo durumunu dosyadan kontrol edin.";
    private const string DecideFromShipment = "Siparişler bağlandı. Ücretsiz kargo kararını kargo dosyasından verin.";
    private int _formRevision;
    private int _inputRevision;
    private (string CustomerId, int InputRevision)? _staleSelection;
    private Drawer? _manualShipmentDrawer;
    private Func<bool>? _selectionIsCurrent;
    private bool _scopeLost;
    private ShipmentDirective? _submittedDirective;
    private bool _manualShipmentResultPending;

    // IsSaving seçiciden önce de açıktır. Beklet ve Alıcı öder için bağlama ile
    // yönerge iki ayrı komuttur. İkinci komutun sonucu alınana kadar form değişemez.
    public bool CanEdit => _submittedDirective is null or ShipmentDirective.Normal;
    internal int FormRevision => Volatile.Read(ref _formRevision);
    internal IPageService? ManualShipmentPages { get; set; }
    internal Drawer? ManualShipmentOwner { get; set; }
    internal Action? ManualShipmentCompleted { get; set; }

    partial void OnIsSavingChanged(bool value)
    {
        // Kaydetme sonucu kesinleştikten sonra kilidi kaldır ve bildirimi bir kez teslim et.
        if (value || !_manualShipmentResultPending) return;
        _manualShipmentResultPending = false;
        _submittedDirective = null;
        OnPropertyChanged(nameof(CanEdit));
        ManualShipmentCompleted?.Invoke();
    }

    public bool ShowLocalAttachWarning => !_shipping.Current().LicenseWide;

    internal void RefreshManualShipmentContext()
    {
        OnPropertyChanged(nameof(ShowLocalAttachWarning));
        // Gönderim sürerken kapsamı komut ve yanıt yolu denetler.
        if (_manualShipmentDrawer is not { CanClose: true, Completion.IsCompleted: false } drawer
            || (_submittedDirective is not null && drawer.Content is ShipmentOrderSelectionDrawer)) return;
        if (_selectionIsCurrent?.Invoke() != false) return;

        _scopeLost = true;
        drawer.Finish(false);
    }

    internal void InvalidateManualShipment()
    {
        Interlocked.Increment(ref _formRevision);
        if (_manualShipmentDrawer is { CanClose: true, Completion.IsCompleted: false } drawer)
            drawer.Finish(false);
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
        var inputRevision = Volatile.Read(ref _inputRevision);
        var directive = ShipmentDirective.Normal;
        _selectionIsCurrent = IsCurrent;
        try
        {
            if (shortage is not null)
            {
                if (!CanPrompt()) return SelectionClosed();
                if (!IsCurrent()) return ChangedScope();
                var shortageVm = new ShipmentDirectiveDialogViewModel(shortage);
                await ShowAsync("Kargo Ücreti Eksik", drawer => new ShipmentDirectiveDrawer(drawer, shortageVm));
                if (!IsCurrent()) return ChangedScope();
                if (shortageVm.ChosenDirective is not { } chosen) return false;
                directive = chosen;
            }

            SalesShipmentStepResult result;
            using (var selector = new ShipmentOrderSelectionDrawer.Session(drawers, drawer => _manualShipmentDrawer = drawer,
                       lockWhileSending: directive != ShipmentDirective.Normal))
            {
                // Yönerge açıkken veya önceki seçim gönderilirken siparişler değişmiş olabilir.
                var reload = shortage is not null;
                while (true)
                {
                    if (selector.IsClosed || !CanPrompt()) return SelectionClosed();
                    if (_manualShipmentResultPending && !IsCurrent()) return ChangedScope();
                    var candidates = reload ? _shipmentEditor.GetManualShipmentCandidates(customer.Id) : selection;
                    if (candidates.Warning is { } unavailable) return SelectionFailed(unavailable);
                    if (!candidates.IsModeOn || candidates.ModeSeenAt != selection.ModeSeenAt
                        || (selection.Scope is { } before && !BankShippingStepsViewModel.IsSameScope(before, candidates.Scope)))
                        return ChangedScope();

                    var verified = await _shipmentEditor.VerifyManualShipmentCandidatesAsync(candidates);
                    if (selector.IsClosed) return SelectionClosed();
                    if (CurrentSelectionPerson() is not { } currentPerson) return ChangedScope();
                    if (verified.Warning is { } verificationWarning) return SelectionFailed(verificationWarning);
                    if (!CanPrompt()) return SelectionClosed();
                    selection = verified;

                    var vm = CreateManualSelection(selection, currentPerson, _shipping.Current().Settings, ParseAmount(AmountText)!.Value);
                    _manualShipmentResultPending = false;
                    var choice = await selector.ChooseAsync(vm);
                    if (!IsCurrent()) return ChangedScope();
                    if (choice is null) return false;
                    if (choice.CloseWithoutAttach)
                    {
                        _log.LogInformation("Gelen ödeme kargo formu bağlamadan kapatıldı.");
                        return true;
                    }

                    var expected = choice.Orders.Select(o => new SalesCommandExpected(o.Id, o.Version)).ToArray();
                    _manualShipmentResultPending = true;
                    _submittedDirective = directive;
                    OnPropertyChanged(nameof(CanEdit));
                    result = await _shipmentEditor.RunSelectedManualShipmentAsync(customer.Id, directive, selection, expected,
                        intentIsCurrent: IsIntentCurrent);
                    if (result.AttachApplied) break;
                    if (result.CommandStatus != SalesCommandStatus.Stale)
                    {
                        var failure = result.Warning ?? "Siparişler bağlanamadı. Güncel durumu kontrol edin.";
                        if (revision == FormRevision) ErrorMessage = failure;
                        else ShipmentWarning = failure;
                        return false;
                    }

                    // Sekme geçişi işlemi geçersizleştirir, ödeme girdilerini değiştirmez.
                    _staleSelection = (person.LeasedId, inputRevision);
                    reload = true;
                    _submittedDirective = null;
                    OnPropertyChanged(nameof(CanEdit));
                }
            }

            if (!IsCurrent())
            {
                ShipmentWarning = directive switch
                {
                    ShipmentDirective.Normal when revision != FormRevision => CheckAttachedShipment,
                    ShipmentDirective.Normal => "Siparişler bağlandı. Satış senkronu, oturum veya müşteri değişti. Kargo durumunu dosyadan kontrol edin.",
                    _ => $"Siparişler bağlandı. {result.Warning ?? ManualScopeChanged}",
                };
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
            if (result.Threshold is { Shipment: not null } context)
            {
                // Yalnız eşik kararı yenilenir. Bağlama tamamlandı, ikinci karar da açık onay ister.
                string? decisionWarning = null;
                for (var shown = 0; shown < 2; shown++)
                {
                    var file = context.Shipment!;
                    try
                    {
                        var shipping = _shipping.Current().Settings;
                        if (!shipping.IsEnabled || shipping.FreeShippingThreshold is not { } limit
                            || !ShippingRules.ReachesThreshold(context.PooledAmount, limit)) break;
                        if (!CanPrompt() || !IsCurrent())
                        {
                            decisionWarning = DecideFromShipment;
                            break;
                        }
                        var threshold = new ShipmentThresholdDialogViewModel(context,
                            $"{CustomerPlatform}/{CustomerUsername}", limit)
                        {
                            Notice = shown == 0 ? null : SalesCommandMessages.Stale,
                        };
                        await ShowAsync("Ücretsiz Kargo Hakkı", drawer => new ShipmentThresholdDrawer(drawer, threshold));
                        if (!IsCurrent())
                        {
                            decisionWarning = DecideFromShipment;
                            break;
                        }
                        if (threshold.ChosenDecision is not { } decision) break;

                        var settled = await _shipmentEditor.DecideSelectedManualShipmentAsync(
                            customer.Id, selection, file, decision, intentIsCurrent: IsIntentCurrent);
                        // Yeni karar kesinleşmeden önceki reddi şeride taşıma.
                        decisionWarning = settled.Problem is { } problem ? $"Siparişler bağlandı. {problem}" : null;
                        if (decisionWarning is not null && shown == 0
                            && settled.Replan is { Shipment: not null, ShouldPrompt: true, ThresholdReached: true } replan)
                        {
                            context = replan;
                            continue;
                        }
                        if (decisionWarning is null && IsCurrent() && decision == ShipmentDecision.ShipNow
                            && _paymentRequest is not null && settled.Shipment is { } shipment)
                            TriggerShippingWonWhatsApp(shipment, settled.PooledAmount);
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning("Kargo eşiği kararı doğrulanamadı: {ShipmentId}, {ErrorType}", file.Id, ex.GetType().Name);
                        decisionWarning = "Siparişler bağlandı. Eşik kararının sonucunu kargo dosyasından kontrol edin.";
                    }
                    break;
                }
                if (decisionWarning is not null) ShipmentWarning = decisionWarning;
            }
            return true;
        }
        finally
        {
            _selectionIsCurrent = null;
            _scopeLost = false;
        }

        bool CanPrompt() => ManualShipmentPages?.CurrentKey is null
            && (_manualShipmentDrawer is { Completion.IsCompleted: false } active ? active : ManualShipmentOwner)
                is null or { IsTop: true, Completion.IsCompleted: false };

        bool IsCurrent() => CurrentSelectionPerson() is not null;

        PaymentPerson? CurrentSelectionPerson() => !_scopeLost && IntentPersonIn(null) is { } currentPerson
            && ResolveCustomer()?.Id == customer.Id
            && _shipmentEditor.IsManualShipmentSelectionCurrent(customer.Id, selection) ? currentPerson : null;

        bool IsIntentCurrent() => IsIntentCurrentIn(null);

        bool IsIntentCurrentIn(DbWrite? write) => IntentPersonIn(write) is not null;

        PaymentPerson? IntentPersonIn(DbWrite? write) => revision == Volatile.Read(ref _formRevision)
            && _customers.GetPaymentPerson(customer.Id, write) is { } currentPerson
            && currentPerson.LeasedId == person.LeasedId && currentPerson.MemberKey == person.MemberKey
            && revision == Volatile.Read(ref _formRevision) ? currentPerson : null;

        bool ChangedScope() => SelectionFailed(ManualScopeChanged);

        bool SelectionFailed(string reason)
        {
            if (_manualShipmentResultPending || !CanPrompt())
                return NotifyUnattached($"Siparişler bağlanmadı. {reason}");
            ErrorMessage = reason;
            return false;
        }

        bool SelectionClosed() => NotifyUnattached(_manualShipmentResultPending
            ? "Siparişler değiştiği için bağlanmadı. Güncel listeyi açıp yeniden seçin."
            : "Siparişler bağlanmadı. Elle gir'de yeniden seçin.");

        bool NotifyUnattached(string warning)
        {
            // Gönderilmeden iptal edilen formun geç yanıtı için sonuç bildirimi yoktur.
            if (!_manualShipmentResultPending && ManualShipmentOwner?.Completion.IsCompleted == true) return false;
            ShipmentWarning = warning;
            _manualShipmentResultPending = true;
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
        var stale = _staleSelection is { } previous && previous.CustomerId == person.LeasedId
            && previous.InputRevision == Volatile.Read(ref _inputRevision);
        var canPreMark = selection.CanSuggestSelection && !stale
            && onlyOneStream && !anotherMemberHasOrders;
        var shortBy = canPreMark && payment < productTotal + fee ? productTotal + fee - payment : (decimal?)null;
        var mark = canPreMark && shortBy is null
            ? new ShipmentSelectionPreMark("single-stream", products.Select(row => row.Id).ToArray()) : null;
        return new ShipmentOrderSelectionViewModel(new ShipmentSelectionInput(null, payment,
                new ShipmentSelectionShipping(shipping.FreeShippingThreshold, shipping.ShippingFee, person.RecipientPaysActive),
                streams, orders, mark, shortBy),
            [new ShipmentSelectionDecision("attach", "Seçilenleri bağla")],
            new ShipmentSelectionDecision("close", "Bağlamadan kapat"), stale: stale);
    }
}
