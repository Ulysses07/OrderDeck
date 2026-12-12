namespace OrderDeck.App.Services.Sync;

public interface IBankStateSource
{
    BankStateObservation? CurrentBankState { get; }

    /// <summary>Mevcut satış durumu hizmetiyle bir kez yeni gözlem ister.</summary>
    Task RefreshAsync() => Task.CompletedTask;

    event EventHandler? BankStateChanged;
}

internal sealed class SalesSyncBankStateSource(SalesSyncStateService state) : IBankStateSource
{
    public BankStateObservation? CurrentBankState => state.CurrentBankState;

    public Task RefreshAsync() => Task.Run(() => state.TourOnceAsync(CancellationToken.None));

    public event EventHandler? BankStateChanged
    {
        add => state.BankStateChanged += value;
        remove => state.BankStateChanged -= value;
    }
}
