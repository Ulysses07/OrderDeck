using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Bir tablonun <c>HOLDLOCK</c>'lu ilk okuması (<c>ReadCommittedLock.WithHoldLock</c>) çalışmadan hemen önce bir kez eylem.
/// Kişi kapsamının kilit altındaki yeniden okuması (<c>PersonScopeReader.ReadAsync(hold: true)</c>) projeksiyonları böyle
/// okur: kanca, kilitler alındıktan sonra ama kilitli okumadan önceki pencereyi açar (birleşik müşteri spec'i 2026-12-21
/// §7.1). Eylem başka bağlantıda yazabilir; okuyan işlem o ana dek yalnız uygulama kilitlerini tutar. Eylem komutu görür
/// (bağlantısının oturum kimliği için).
/// </summary>
public sealed class HoldLockReadHook(string table = "WpfCustomerProjections") : DbCommandInterceptor
{
    private readonly string _marker = $"[{table}] WITH (HOLDLOCK)";
    private Func<DbCommand, Task>? _action;
    private int _fired;

    /// <summary>Kanca son kurulumundan sonra tetiklendi mi.</summary>
    public bool Fired => Volatile.Read(ref _fired) == 1;

    public void Once(Func<DbCommand, Task> action)
    {
        Volatile.Write(ref _fired, 0);
        Volatile.Write(ref _action, action);
    }

    public void Disarm() => Volatile.Write(ref _action, null);

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains(_marker, StringComparison.Ordinal)
            && Interlocked.Exchange(ref _action, null) is { } action)
        {
            Volatile.Write(ref _fired, 1);
            await action(command);
        }
        return result;
    }
}
