namespace OrderDeck.App.Services.Sync;

public interface IBankStateSource
{
    BankStateObservation? CurrentBankState { get; }
    event EventHandler? BankStateChanged;
}

internal sealed class SalesSyncBankStateSource(SalesSyncStateService state) : IBankStateSource
{
    public BankStateObservation? CurrentBankState => state.CurrentBankState;

    public event EventHandler? BankStateChanged
    {
        add => state.BankStateChanged += value;
        remove => state.BankStateChanged -= value;
    }
}
