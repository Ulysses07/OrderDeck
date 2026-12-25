using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Testin kendi işleminde, üretimdeki yardımcıyla (<see cref="SalesCommandLock"/>) tuttuğu uygulama kilidi (gerçek SQL Server
/// testleri): bir itişin, form alınışının, kişi kapsamlı bir komutun ya da yazım düzeltmesinin tuttuğu gibi. Kaynak ve kip
/// verilir (<see cref="HoldAsync"/>) ya da müşteri satırlarının senkron kilitleri istenir (<see cref="CustomersAsync"/>); kilit
/// <see cref="SalesCommandLock.DefaultTimeout"/> içinde alınamazsa <see cref="SalesCommandRejection"/> çıkar. Bağlam
/// (<see cref="Db"/>) aynı işlemdedir: <see cref="CommitAsync"/> bağlamın yazımını kaydedip commit eder, <see cref="ReleaseAsync"/>
/// ve çıkış geri alır; üçü de kilidi bırakır.
/// </summary>
public sealed class LockHolder : IAsyncDisposable
{
    private readonly IDbContextTransaction _transaction;
    private bool _finished;

    private LockHolder(LicenseDbContext db, IDbContextTransaction transaction)
    {
        Db = db;
        _transaction = transaction;
    }

    /// <summary>Kilidi tutan işlemin bağlamı.</summary>
    public LicenseDbContext Db { get; }

    /// <summary>Kilidi tutan SQL Server oturumu.</summary>
    public int Session => ((SqlConnection)Db.Database.GetDbConnection()).ServerProcessId;

    /// <summary>
    /// Bir kaynak, verilen kipte (<see cref="SalesCommandLock.AcquireAsync"/>): müşteri satırı
    /// (<see cref="SalesCommandLock.CustomerResource"/>), kargo (<see cref="SalesCommandLock.ShipmentResource"/>) ya da bir
    /// yazımın takma ad anahtarı (<see cref="SalesCommandLock.UsernameKeyResource"/>) gibi.
    /// </summary>
    public static Task<LockHolder> HoldAsync(string connectionString, string resource, string mode) =>
        AcquireAsync(connectionString, db => SalesCommandLock.AcquireAsync(
            db, resource, SalesCommandLock.DefaultTimeout, CancellationToken.None, mode));

    /// <summary>Müşteri satırlarının senkron kilitleri, itişin ve düzeltmenin yardımcısıyla
    /// (<see cref="SalesCommandLock.AcquireCustomersAsync"/>: tekil, Id sırasıyla, tek bütçe).</summary>
    public static Task<LockHolder> CustomersAsync(
        string connectionString, Guid licenseId, IReadOnlyCollection<Guid> customers, string mode) =>
        AcquireAsync(connectionString, db => SalesCommandLock.AcquireCustomersAsync(
            db, licenseId, customers, SalesCommandLock.DefaultTimeout, CancellationToken.None, mode));

    /// <summary>Bağlamın yazımını kaydeder ve commit eder: kilit bırakılır.</summary>
    public async Task CommitAsync()
    {
        await Db.SaveChangesAsync();
        await _transaction.CommitAsync();
        _finished = true;
    }

    /// <summary>Yazmadan bırakır: işlem geri alınır. İşlem bitmişse bir şey yapmaz.</summary>
    public async Task ReleaseAsync()
    {
        if (_finished) return;
        _finished = true;
        await _transaction.RollbackAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseAsync();
        await _transaction.DisposeAsync();
        await Db.DisposeAsync();
    }

    private static async Task<LockHolder> AcquireAsync(string connectionString, Func<LicenseDbContext, Task> acquire)
    {
        var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);
        var holder = new LockHolder(db, await db.Database.BeginTransactionAsync());
        try
        {
            await acquire(db);
            return holder;
        }
        catch
        {
            await holder.DisposeAsync();
            throw;
        }
    }
}
