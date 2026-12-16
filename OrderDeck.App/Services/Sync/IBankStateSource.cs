using OrderDeck.Core.Storage;

namespace OrderDeck.App.Services.Sync;

public interface IBankStateSource
{
    /// <summary>Yalnız son tur başarılıysa yazım için geçerli gözlem.</summary>
    BankStateObservation? CurrentBankState { get; }

    /// <summary>Ekran ve tamamlanan işlemler için aynı kapsamdaki son gözlem. Bayat olabilir.</summary>
    BankStateObservation? GetBankObservation(DbWrite? write = null) =>
        write is null ? CurrentBankState : GetCurrentBankState(write);

    /// <summary>Mevcut satış durumu hizmetiyle bir kez yeni gözlem ister.</summary>
    Task RefreshAsync() => Task.CompletedTask;

    /// <summary>Yazma sırasında doğrulanan kapsam. Yerel okumalar verilen işlemden yapılır.</summary>
    BankStateObservation? GetCurrentBankState(DbWrite write) => null;

    /// <summary>Gönderilmiş banka kararının kimliğini güncel hesap, lisans ve kopyayla karşılaştırır.</summary>
    bool IsBankPostIdentityCurrent(BankStateObservation scope, DbWrite? write = null) => false;

    event EventHandler? BankStateChanged;
}

internal sealed class SalesSyncBankStateSource(SalesSyncStateService state) : IBankStateSource
{
    public BankStateObservation? CurrentBankState => state.CurrentBankState;

    public BankStateObservation? GetBankObservation(DbWrite? write = null) => state.GetBankObservation(write);

    public Task RefreshAsync() => Task.Run(() => state.TourOnceAsync(CancellationToken.None));

    public BankStateObservation? GetCurrentBankState(DbWrite write) => state.GetCurrentBankState(write);

    public bool IsBankPostIdentityCurrent(BankStateObservation scope, DbWrite? write = null) =>
        state.IsBankPostIdentityCurrent(scope, write);

    public event EventHandler? BankStateChanged
    {
        add => state.BankStateChanged += value;
        remove => state.BankStateChanged -= value;
    }
}
