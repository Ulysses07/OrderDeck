using CommunityToolkit.Mvvm.ComponentModel;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.Services.Sales;
using OrderDeck.Core.Settings;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

public sealed class GelenOdemelerViewModel(DekontEkleViewModel manualEntry) : ObservableObject
{
    private const int HavalelerTab = 0;
    private const int ElleGirTab = 1;

    private BankStateObservation? _scope;
    private bool _scopeChanged;
    private bool _drawerShown;
    private bool _finishingBankRevert;
    private readonly LicenseApiClient? _bankApi;
    private readonly Func<BankStateObservation?>? _getCurrentObservation;
    private int _selectedTabIndex = ElleGirTab;

    public DekontEkleViewModel ManualEntry { get; } = manualEntry;
    public BankTransfersViewModel? BankTransfers { get; }

    internal GelenOdemelerViewModel(DekontEkleViewModel manualEntry, Func<BankStateObservation?> getCurrentObservation,
        Func<BankStateObservation, string, string?, CancellationToken, Task<BankApiResult<BankTransferPage>>> getPage)
        : this(manualEntry)
    {
        _getCurrentObservation = getCurrentObservation;
        BankTransfers = new BankTransfersViewModel(GetScopedObservation, getPage);
    }

    internal GelenOdemelerViewModel(DekontEkleViewModel manualEntry, Func<BankStateObservation?> getCurrentObservation,
        LicenseApiClient bankApi, IShippingSettingsProvider? shipping = null, BankShippingDecisionEffects? effects = null)
        : this(manualEntry, getCurrentObservation, (scope, state, cursor, ct) =>
            bankApi.GetBankTransfersAsync(scope.LicenseId, state, cursor, ct, scope.AuthGeneration))
    {
        _bankApi = bankApi;
        ShippingSettings = shipping;
        ShippingEffects = effects;
        BankTransfers!.ShippingSteps = new BankShippingStepsViewModel(GetScopedObservation, (scope, ct) =>
            bankApi.GetBankShippingStepsAsync(scope.LicenseId, ct, scope.AuthGeneration));
    }

    internal LicenseApiClient? BankApi => _bankApi;
    internal IShippingSettingsProvider? ShippingSettings { get; }
    internal BankShippingDecisionEffects? ShippingEffects { get; }

    internal BankTransferDecisionViewModel? CreateDecision(BankTransferItem row, BankStateObservation scope,
        Func<bool> isSelectionCurrent, Action<Guid> openCustomer)
    {
        if (_bankApi is not { } api || _getCurrentObservation is not { } getCurrent) return null;
        return new BankTransferDecisionViewModel(row, scope, getCurrent, isSelectionCurrent,
            (current, id, customer, ct) => api.GetBankRequestsAsync(
                current.LicenseId, id, customer, ct, current.AuthGeneration),
            (current, query, ct) => api.SearchBankCustomersAsync(current.LicenseId, query, ct, current.AuthGeneration),
            openCustomer);
    }

    internal BankTransferDecisionActions? CreateDecisionActions(BankTransferDecisionViewModel detail,
        BankStateObservation scope, Func<Guid?, string, Task> complete)
    {
        if (_bankApi is not { } api || _getCurrentObservation is not { } getCurrent) return null;
        return new BankTransferDecisionActions(api, scope, detail,
            () => getCurrent() is { IsStale: false, Bank: { WpfScopeVerified: true, Enabled: true, Stopped: false } }, complete);
    }

    internal BankTransferRevertViewModel? CreateRevertActions(BankTransferDecisionViewModel detail,
        BankStateObservation scope, Func<Guid?, string, Task> complete) =>
        _bankApi is { } api ? new BankTransferRevertViewModel(api, scope, detail, complete) : null;

    public BankStateObservation? BankState { get; private set; }

    public bool HasBankTransfers => BankState?.Bank is { } bank
        && (bank.Enabled || bank.Stopped || bank.Revertable || bank.ShippingPending > 0 || _finishingBankRevert
            || BankTransfers?.ShippingSteps is { IsDecisionActive: true }
            || BankTransfers?.ShippingSteps?.Notice is not null);

    public bool IsHavalelerActive => HasBankTransfers && SelectedTabIndex == HavalelerTab;

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (value is not (HavalelerTab or ElleGirTab) || (value == HavalelerTab && !HasBankTransfers)) return;
            if (value == HavalelerTab && !ManualEntry.CanEdit)
            {
                OnPropertyChanged(nameof(SelectedTabIndex));
                return;
            }
            if (!SetProperty(ref _selectedTabIndex, value)) return;
            if (value == HavalelerTab) ManualEntry.InvalidateManualShipment();
            OnPropertyChanged(nameof(IsHavalelerActive));
            UpdateBankTransfersActivity();
        }
    }

    internal void Open(BankStateObservation? observation) => UpdateBankState(observation, opening: true);

    internal void UpdateBankState(BankStateObservation? observation, bool finishingBankRevert = false)
    {
        UpdateBankState(observation, opening: false, finishingBankRevert: finishingBankRevert);
        ManualEntry.RefreshManualShipmentContext(observation?.IsStale == true);
    }

    internal void MarkShown()
    {
        _drawerShown = true;
        UpdateBankTransfersActivity();
    }

    internal void Close()
    {
        _drawerShown = false;
        PublishBankState(null, opening: false);
    }

    private void UpdateBankState(BankStateObservation? observation, bool opening, bool finishingBankRevert = false)
    {
        // Açılış boyunca tek kapsam: geçici bağlantı kaybı bu kapsamı sıfırlamaz.
        if (observation is not null)
        {
            _scope ??= observation;
            _scopeChanged |= !_scope.HasSameScope(observation);
        }

        var verified = !_scopeChanged && observation?.Bank is { WpfScopeVerified: true };
        PublishBankState(verified ? observation : null, opening, finishingBankRevert);
    }

    private void PublishBankState(BankStateObservation? observation, bool opening, bool finishingBankRevert = false)
    {
        var previousAvailability = HasBankTransfers;
        var previousActivity = IsHavalelerActive;
        var previousSelection = _selectedTabIndex;
        var previousBankState = BankState;
        BankState = observation;
        _finishingBankRevert = finishingBankRevert;

        if (opening && HasBankTransfers)
            _selectedTabIndex = HavalelerTab;
        else if (!HasBankTransfers)
            _selectedTabIndex = ElleGirTab;

        if (previousSelection != _selectedTabIndex) OnPropertyChanged(nameof(SelectedTabIndex));
        if (previousAvailability != HasBankTransfers) OnPropertyChanged(nameof(HasBankTransfers));
        if (previousActivity != IsHavalelerActive) OnPropertyChanged(nameof(IsHavalelerActive));
        if (previousBankState != BankState) OnPropertyChanged(nameof(BankState));
        UpdateBankTransfersActivity();
    }

    private void UpdateBankTransfersActivity()
    {
        if (BankTransfers is not { } transfers) return;
        if (_drawerShown && IsHavalelerActive)
        {
            _ = transfers.ActivateAsync();
            if (transfers.ShippingSteps is { } shipping) _ = shipping.ActivateAsync();
        }
        else
        {
            transfers.Deactivate();
            transfers.ShippingSteps?.Deactivate();
        }
    }

    private BankStateObservation? GetScopedObservation()
    {
        var current = _getCurrentObservation?.Invoke();
        return BankState is not null && !_scopeChanged && _scope?.HasSameScope(current) == true
            ? current : null;
    }
}
