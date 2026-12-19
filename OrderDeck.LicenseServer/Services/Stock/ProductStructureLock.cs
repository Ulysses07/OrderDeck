using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Services.Stock;

public enum ProductLockMode { Shared, Exclusive }

/// <summary>
/// Katalog değişirken hedefin doğrulanmasıyla defterin ilk yazımı arasına girilmesini önler.
/// Kilitleri açık SQL işlemi bırakır. Paylaşımlı yazıcılar birbirini beklemez.
/// </summary>
public sealed class ProductStructureLock(LicenseDbContext db)
{
    internal static async Task<IDbContextTransaction?> BeginAsync(LicenseDbContext db, CancellationToken ct)
        => db.Database.IsSqlServer()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            : null;

    public Task<bool> AcquireAsync(Guid licenseId, Guid productId, ProductLockMode mode, CancellationToken ct)
        => AcquireCoreAsync($"orderdeck:product-structure:{licenseId:N}:{productId:N}", mode, ct);

    /// <summary>
    /// Ürünün kargo kararı kilidi (iade planı 2026-12-16 G17), yapı kilidinden ayrı kaynak. Ürün bağı doğrulanmış bir iptal
    /// kargo kararı beklemeye (<see cref="Domain.StockCancellation.AwaitingLink"/>,
    /// <see cref="Domain.StockCancellation.AwaitingShipment"/>) girerken, bu durumlar arasında geçerken ya da beklemeden çıkarken
    /// karar yazıcısı <see cref="ProductLockMode.Exclusive"/>, sayım <see cref="ProductLockMode.Shared"/> alır; ikisi de yapı
    /// kilidinden sonra ve işlem sonuna dek. Bekleme süresi sıfırdır: sayımın kısa okuması ile commit'i arasına bekleme
    /// başlangıcı ya da sonu giremez, giremeyen taraf geri alınır.
    /// </summary>
    public Task<bool> AcquireShipmentDecisionAsync(Guid licenseId, Guid productId, ProductLockMode mode, CancellationToken ct)
        => AcquireCoreAsync($"orderdeck:shipment-decision:{licenseId:N}:{productId:N}", mode, ct);

    private async Task<bool> AcquireCoreAsync(string resource, ProductLockMode mode, CancellationToken ct)
    {
        if (!db.Database.IsSqlServer()) return true;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Ürün kilidi açık işlem gerektirir.");

        var codes = await db.Database.SqlQuery<int>($"""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = {resource}, @LockMode = {mode.ToString()},
                @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @result AS [Value];
            """).ToListAsync(ct);
        var code = codes.Single();
        if (code == -2) ct.ThrowIfCancellationRequested();
        return code switch
        {
            >= 0 => true,
            -1 or -2 or -3 => false,
            _ => throw new InvalidOperationException($"Ürün kilidi alınamadı ({code}).")
        };
    }

    internal async Task AcquireForSalesAsync(Guid licenseId, IEnumerable<Guid> productIds, CancellationToken ct)
    {
        foreach (var id in productIds.Distinct().Order())
            if (!await AcquireAsync(licenseId, id, ProductLockMode.Shared, ct))
                throw SalesCommandRejection.Stale("Ürün bilgileri değişiyor. Güncel satırlarla yeniden deneyin.");
    }
}
