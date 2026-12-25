using Microsoft.Extensions.Logging;
using OrderDeck.App.Formatting;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Pages;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Shared.Sales;

namespace OrderDeck.App.ViewModels;

public sealed partial class DekontEkleViewModel
{
    private const string ManualScopeChanged = "Satış senkronu, oturum veya müşteri değişti. Yeniden kaydedip siparişleri seçin.";
    private const string CheckAttachedShipment = "Siparişler bağlandı. Kargo durumunu dosyadan kontrol edin.";
    private int _formRevision;
    private int _inputRevision;
    private int? _completedSaveInputRevision;
    private bool _cancelledBeforeSubmit;
    private (string CustomerId, int InputRevision)? _staleSelection;
    private Drawer? _manualShipmentDrawer;
    private Func<PaymentPerson?>? _selectionPerson;
    private Action<PaymentPerson>? _refreshSelectionShipping;
    private bool _scopeLost;
    private bool _observationStale;
    private TaskCompletionSource? _waitingForObservation;
    private ShipmentDirective? _submittedDirective;
    private bool _manualShipmentResultPending;
    private (bool IsModeOn, long? ModeSeenAt)? _shownManualMode;
    private bool _manualModeChangePending;

    // IsSaving seçiciden önce de açıktır. Beklet ve Alıcı öder için bağlama ile
    // yönerge iki ayrı komuttur. İkinci komutun sonucu alınana kadar form değişemez.
    public bool CanEdit => _submittedDirective is null or ShipmentDirective.Normal;
    internal int FormRevision => Volatile.Read(ref _formRevision);
    internal IPageService? ManualShipmentPages { get; set; }
    internal Drawer? ManualShipmentOwner { get; set; }
    internal Action<bool>? ManualShipmentCompleted { get; set; }

    partial void OnIsSavingChanged(bool value)
    {
        if (value) _cancelledBeforeSubmit = false;
        // Geç yanıt şeride teslim edilse de o anda formda görünen girdiler için sonucu koru.
        var silentCancel = _cancelledBeforeSubmit && !_manualShipmentResultPending
            && ErrorMessage is null && ShipmentWarning is null;
        _completedSaveInputRevision = value || silentCancel ? null : Volatile.Read(ref _inputRevision);
        // Kaydetme sonucu kesinleştikten sonra kilidi kaldır ve bildirimi bir kez teslim et.
        if (value || !_manualShipmentResultPending) return;
        var normalAttached = _submittedDirective == ShipmentDirective.Normal
            && ErrorMessage is null && ShipmentWarning is null;
        _manualShipmentResultPending = false;
        _submittedDirective = null;
        OnPropertyChanged(nameof(CanEdit));
        ManualShipmentCompleted?.Invoke(normalAttached);
    }

    public bool ShowLocalAttachWarning => _shownManualMode?.IsModeOn == false;

    private void ShowManualMode((bool IsModeOn, long? ModeSeenAt) mode)
    {
        if (_shownManualMode == mode) return;
        // Bildirim uyarıyı yeniler. Yeni kipteki ilk Kaydet yine açık onay ister.
        _manualModeChangePending |= _shownManualMode.HasValue;
        _shownManualMode = mode;
        OnPropertyChanged(nameof(ShowLocalAttachWarning));
    }

    private bool RefreshManualMode(bool reportError = true)
    {
        try
        {
            ShowManualMode(_shipmentEditor.GetManualShipmentMode());
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Elle gir satış senkronu kipi okunamadı ({ErrorType})", ex.GetType().Name);
            if (reportError) ErrorMessage = SalesCommandMessages.ManualShipmentModeUnreadable;
            return false;
        }
    }

    private bool CheckManualMode()
    {
        if (!_manualModeChangePending) return true;
        _manualModeChangePending = false;
        ErrorMessage = ShowLocalAttachWarning
            ? "Satış senkronu değişti. Müşterinin bütün ödenmemiş siparişlerini bağlamak için yeniden Kaydet'e basın."
            : "Satış senkronu değişti. Siparişleri seçmek için yeniden Kaydet'e basın.";
        return false;
    }

    internal void RefreshManualShipmentContext(bool? observationStale = null)
    {
        if (observationStale.HasValue) _observationStale = observationStale.Value;
        // Kipi daima yenile. Arka plan hatası kayıt sonucunu ezmesin veya şeritteki uyarıyı
        // formda tekrarlamasın. Kip okunamasa bile açık sorunun kapsamını ayrıca denetle.
        RefreshManualMode(reportError: !IsSaving && _completedSaveInputRevision != Volatile.Read(ref _inputRevision));
        // Gönderim sürerken kapsamı komut ve yanıt yolu denetler.
        if (_manualShipmentDrawer is not { CanClose: true, Completion.IsCompleted: false } drawer
            || (_submittedDirective is not null && drawer.Content is ShipmentOrderSelectionDrawer)) return;
        if (_selectionPerson is null) return;
        try
        {
            if (_selectionPerson() is { } current)
            {
                if (_waitingForObservation is { } waiting)
                {
                    if (!_observationStale) waiting.TrySetResult();
                    return;
                }
                _refreshSelectionShipping?.Invoke(current);
                switch (drawer.Content)
                {
                    case ShipmentOrderSelectionDrawer { DataContext: ShipmentOrderSelectionViewModel orders }:
                        orders.ObservationStale = _observationStale;
                        break;
                    case ShipmentDirectiveDrawer { DataContext: ShipmentDirectiveDialogViewModel directive }:
                        directive.CanDecide = !_observationStale;
                        break;
                    case ShipmentThresholdDrawer threshold:
                        threshold.IsEnabled = !_observationStale;
                        break;
                }
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Elle gir seçimi yenilenemedi ({ErrorType})", ex.GetType().Name);
        }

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
        var initialShipping = SelectionShipping(person);
        var inputRevision = Volatile.Read(ref _inputRevision);
        var directive = ShipmentDirective.Normal;
        SalesShipmentStepResult? result = null;
        _selectionPerson = CurrentSelectionPerson;
        try
        {
            if (shortage is not null)
            {
                if (!CanPrompt()) return SelectionClosed();
                if (!IsCurrent()) return ChangedScope();
                var shortageVm = new ShipmentDirectiveDialogViewModel(shortage) { CanDecide = !_observationStale };
                await ShowAsync("Kargo Ücreti Eksik", drawer => new ShipmentDirectiveDrawer(drawer, shortageVm));
                if (!IsCurrent()) return ChangedScope();
                if (shortageVm.ChosenDirective is not { } chosen)
                {
                    _cancelledBeforeSubmit = true;
                    return false;
                }
                directive = chosen;
            }

            using (var selector = new ShipmentOrderSelectionDrawer.Session(drawers, drawer => _manualShipmentDrawer = drawer))
            {
                // Yönerge açıkken veya önceki seçim gönderilirken siparişler değişmiş olabilir.
                var reload = shortage is not null;
                SalesCommandExpected[]? retained = null;
                var submittedShipping = initialShipping;
                while (true)
                {
                    if (selector.IsClosed || !CanPrompt()) return SelectionClosed();
                    if (_manualShipmentResultPending && !IsCurrent()) return ChangedScope();
                    var candidates = reload ? _shipmentEditor.GetManualShipmentCandidates(customer.Id) : selection;
                    if (retained is not null && candidates.Warning == SalesCommandMessages.BankConnectionPending)
                    {
                        _waitingForObservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        try
                        {
                            if (!await selector.WaitForObservationAsync(_waitingForObservation.Task))
                            {
                                if (_scopeLost) return ChangedScope();
                                _cancelledBeforeSubmit = true;
                                return false;
                            }
                        }
                        finally { _waitingForObservation = null; }
                        continue;
                    }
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

                    var shipping = SelectionShipping(currentPerson);
                    if (shipping != initialShipping) _staleSelection = (person.LeasedId, inputRevision);
                    var payment = ParseAmount(AmountText)!.Value;
                    _manualShipmentResultPending = false;
                    ShipmentSelectionResult? choice;
                    while (true)
                    {
                        // Ücret değişikliği siparişlerin doğrulanmış sürümlerini değiştirmez.
                        // Açık listeyi bildirimde, bildirim gecikirse seçim anında yenile.
                        if (retained is not null)
                        {
                            var eligible = selection.Candidates.Select(c => c.Expected).ToHashSet();
                            if (submittedShipping != shipping || !retained.All(eligible.Contains))
                            {
                                retained = null;
                                _staleSelection = (person.LeasedId, inputRevision);
                            }
                        }
                        var vm = CreateManualSelection(selection, currentPerson, shipping, payment, retained);
                        retained = null;
                        _refreshSelectionShipping = current =>
                        {
                            var refreshed = SelectionShipping(current);
                            if (refreshed == shipping) return;
                            // Örtülü olsa da eldeki listeyi güncelle. Yeni çekmece açılmaz.
                            _staleSelection = (person.LeasedId, inputRevision);
                            if (selector.Refresh(CreateManualSelection(selection, current, refreshed, payment)))
                                shipping = refreshed;
                        };
                        choice = await selector.ChooseAsync(vm);
                        _refreshSelectionShipping = null;
                        if (CurrentSelectionPerson() is not { } latest) return ChangedScope();
                        if (choice is null)
                        {
                            // Bayat komuttan sonra yeniden açılan seçicide ilk gönderim zaten yapıldı.
                            _cancelledBeforeSubmit = result is null;
                            return false;
                        }
                        if (choice.CloseWithoutAttach)
                        {
                            _log.LogInformation("Gelen ödeme kargo formu bağlamadan kapatıldı.");
                            return true;
                        }

                        var updated = SelectionShipping(latest);
                        if (updated == shipping) break;
                        if (!CanPrompt()) return SelectionClosed();
                        _staleSelection = (person.LeasedId, inputRevision);
                        currentPerson = latest;
                        shipping = updated;
                    }

                    var expected = choice.Orders.Select(o => new SalesCommandExpected(o.Id, o.Version)).ToArray();
                    _manualShipmentResultPending = true;
                    _submittedDirective = directive;
                    OnPropertyChanged(nameof(CanEdit));
                    result = await _shipmentEditor.RunSelectedManualShipmentAsync(customer.Id, directive, selection, expected,
                        intentIsCurrent: IsIntentCurrent,
                        attachmentIsCurrent: () => IntentPersonIn(null) is { } current
                            && SelectionShipping(current) == shipping && revision == FormRevision);
                    if (result.AttachApplied) break;
                    if (result.ObservationPending)
                    {
                        // Tek kullanımlık seçimi tüketilmiş bırak. Güncel adayları ve varsa
                        // sunucu kanıtını okuyup aynı sürümlerle yeniden açık onay iste.
                        retained = expected;
                        submittedShipping = shipping;
                        _manualShipmentResultPending = false;
                        _submittedDirective = null;
                        OnPropertyChanged(nameof(CanEdit));
                        reload = true;
                        continue;
                    }
                    if (result.CommandStatus != SalesCommandStatus.Stale)
                    {
                        RefreshManualMode(reportError: false);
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
                    ShipmentDirective.RecipientPays when result.DirectiveApplied =>
                        $"Siparişler bağlandı. {SalesCommandMessages.AttachedScopeChanged} {SalesCommandMessages.RecipientPaysFlagMissing}",
                    ShipmentDirective.Normal when revision != FormRevision => CheckAttachedShipment,
                    ShipmentDirective.Normal => $"Siparişler bağlandı. {SalesCommandMessages.AttachedScopeChanged}",
                    _ => $"Siparişler bağlandı. {result.Warning ?? SalesCommandMessages.AttachedScopeChanged}",
                };
                return true;
            }

            if (directive == ShipmentDirective.RecipientPays && result.DirectiveApplied)
            {
                const string flagWarning =
                    "Siparişler bağlandı ve kargo kararı uygulandı. " + SalesCommandMessages.RecipientPaysFlagMissing;
                try
                {
                    if (!_customers.TrySetRecipientPaysActiveIfPresent(customer.Id, person.LeasedId, true,
                            write => IsIntentCurrentIn(write)
                                && _shipmentEditor.IsManualShipmentSelectionCurrent(customer.Id, selection, write)))
                        ShipmentWarning = flagWarning;
                }
                catch (Exception ex)
                {
                    _log.LogWarning("Alıcı ödemeli işareti yazılamadı ({ErrorType})", ex.GetType().Name);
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
                            decisionWarning = SalesCommandMessages.DecideFromShipment;
                            break;
                        }
                        var threshold = new ShipmentThresholdDialogViewModel(context,
                            $"{CustomerPlatform}/{CustomerUsername}", limit)
                        {
                            Notice = shown == 0 ? null : SalesCommandMessages.Stale,
                        };
                        await ShowAsync("Ücretsiz Kargo Hakkı", drawer =>
                            new ShipmentThresholdDrawer(drawer, threshold) { IsEnabled = !_observationStale });
                        if (!IsCurrent())
                        {
                            decisionWarning = SalesCommandMessages.DecideFromShipment;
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
        catch (Exception ex) when (result is { AttachApplied: true })
        {
            // Örneğin kişi tekrar okunamazsa sunucunun onayladığı bağlama geçerlidir.
            _log.LogWarning("Bağlama sonrası kargo durumu doğrulanamadı ({ErrorType})", ex.GetType().Name);
            ShipmentWarning = directive == ShipmentDirective.RecipientPays && result.DirectiveApplied
                ? $"{CheckAttachedShipment} {SalesCommandMessages.RecipientPaysFlagMissing}" : CheckAttachedShipment;
            return true;
        }
        finally
        {
            _selectionPerson = null;
            _refreshSelectionShipping = null;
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

        bool ChangedScope()
        {
            if (!RefreshManualMode(reportError: false)) return SelectionFailed(SalesCommandMessages.ManualShipmentModeUnreadable);
            if (!_manualShipmentResultPending && CanPrompt() && !CheckManualMode()) return false;
            return SelectionFailed(ManualScopeChanged);
        }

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

    private ShipmentSelectionShipping SelectionShipping(PaymentPerson person)
    {
        var settings = _shipping.Current().Settings;
        return new ShipmentSelectionShipping(settings.FreeShippingThreshold, settings.ShippingFee, person.RecipientPaysActive);
    }

    private ShipmentOrderSelectionViewModel CreateManualSelection(ManualShipmentSelection selection, PaymentPerson person,
        ShipmentSelectionShipping shipping, decimal payment, SalesCommandExpected[]? retained = null)
    {
        var streams = new List<ShipmentSelectionStream>();
        var orders = new List<ShipmentSelectionOrder>();
        // Adaylar kişinin bütün gönderilebilir hesaplarından gelir (spec 2026-12-21 §6): her satır hesabını taşır (§9.2).
        var accounts = selection.Candidates.Select(c => c.Label.CustomerId).Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => CustomerIdentityText.AccountText(_customers, id), StringComparer.Ordinal);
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
                    BlockedReason: candidate.IneligibleReason,
                    Account: accounts[label.CustomerId], CustomerId: label.CustomerId));
            }
        }

        // Öbür üyelerin siparişleri artık adaylarda (kişi kapsamı); ön işaret yalnız sunucunun kanıtına bağlıdır.
        var stale = _staleSelection is { } previous && previous.CustomerId == person.LeasedId
            && previous.InputRevision == Volatile.Read(ref _inputRevision);
        var streamIds = streams.Select(stream => stream.Id).ToHashSet();
        var canPreMark = selection.CanSuggestSelection
            && orders.All(row => row.PaidRequest || (row.StreamId != Guid.Empty && !row.Blocked
                && streamIds.Contains(row.StreamId)));
        var (ids, shortBy) = canPreMark
            ? ShippingRules.SingleStreamPreMark(orders, payment, shipping.Threshold, shipping.Fee, shipping.RecipientPays)
            : default;
        var mark = retained is not null
            ? new ShipmentSelectionPreMark("manual", retained.Select(o => o.OrderId).ToArray())
            : !stale && ids is not null ? new ShipmentSelectionPreMark("single-stream", ids) : null;
        return new ShipmentOrderSelectionViewModel(new ShipmentSelectionInput(null, payment, shipping, streams, orders, mark, shortBy),
            [new ShipmentSelectionDecision("attach", "Seçilenleri bağla")],
            new ShipmentSelectionDecision("close", "Bağlamadan kapat"), stale: retained is null && stale,
            localAddressKey: id => AddressWarningText.LocalAddressKey(_customers, id)) { ObservationStale = _observationStale };
    }
}
