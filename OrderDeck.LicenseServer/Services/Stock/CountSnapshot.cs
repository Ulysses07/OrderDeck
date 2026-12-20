using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Stock;

/// <summary>
/// Sayım ekranı, sürüm ve fark aynı görüntüden üretilir. POST sırasında ürün yapısı kilitlidir.
///
/// <para><b>Kargo kararı bekleyen iptal</b> (iade planı 2026-12-16 G17). Ürün bağı doğrulanmış, kargo kararı bekleyen
/// (<see cref="StockCancellation.AwaitingLink"/>, <see cref="StockCancellation.AwaitingShipment"/>) iptaller aynı kısa
/// okumada, kargo adetlerinden sonra ve hareketlerden önce tek sorguyla okunur. Varsa sıralı (sipariş, karar) çiftleri
/// sürüme girer ve <see cref="Image.AwaitsShipmentDecision"/> doğrudur: sayım kesinleşmez. Kimlikler dışarı verilmez; kargo
/// adetleri değişmez. Küme boşsa sürüm eski özetin aynısıdır.</para>
/// </summary>
public sealed class CountSnapshot(LicenseDbContext db)
{
    public readonly record struct SalesCounts(int UnshippedCount, int UnknownShipmentCount);
    public sealed record Variant(
        Guid Id, string? Axis1Value, string? Axis2Value, bool IsActive, int Quantity, SalesCounts Sales);

    /// <param name="AwaitsShipmentDecision">Ürünün kargo kararı bekleyen iptali var (G17); sunucu içinde kalır, sayım yanıtına
    /// girmez.</param>
    public sealed record Image(
        Guid ProductId, string? Axis1Name, AxisRole? Axis1Role, string? Axis2Name, AxisRole? Axis2Role,
        int General, SalesCounts GeneralSales, IReadOnlyDictionary<Guid, Variant> Variants, string Version,
        bool AwaitsShipmentDecision = false)
    {
        public bool Axisless => Axis1Name is null && Axis2Name is null;
        public int Quantity(Guid? id) => id is { } key ? Variants[key].Quantity : General;
    }

    public async Task<Image?> ReadAsync(Guid licenseId, Guid productId, CancellationToken ct)
    {
        await using var read = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct)
            : null;
        var product = await db.Products.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.Id == productId)
            .Select(p => new
            {
                p.Name, p.IsArchived, p.Axis1Name, p.Axis1Role, p.Axis2Name, p.Axis2Role,
                Variants = p.Variants.Where(v => v.LicenseId == licenseId)
                    .Select(v => new { v.Id, v.Axis1Value, v.Axis2Value, v.IsActive }).ToList()
            }).SingleOrDefaultAsync(ct);
        if (product is null) return null;

        // Satış aynı işlemde önce siparişi, sonra hareketi yazar. Serializable okuma
        // siparişi beklerken hareket aralığını kilitlemiş olmamalı.
        var sales = await new UnshippedSalesQuery(db).GetAsync(licenseId, productId, ct);

        // Kargo kararı bekleyen iptaller (G17): hareketlerden önce, aynı kısa işlemde. Kargo adetleri değişmez.
        var awaiting = await db.Orders
            .Where(o => o.LicenseId == licenseId && o.ProductId == productId
                && o.CancelledAt != null && !o.IsShippingFee && !o.IsTentativeBackup
                && (o.StockCancellation == StockCancellation.AwaitingLink
                    || o.StockCancellation == StockCancellation.AwaitingShipment))
            .Select(o => new { o.Id, o.StockCancellation })
            .ToListAsync(ct);

        // Tek toplama sorgusu. Araya giren iki ters hareket bakiyeyi geri getirse de sürüm değişir.
        var groups = await db.StockMovements
            .Where(m => m.LicenseId == licenseId && m.ProductId == productId)
            .GroupBy(m => m.ProductVariantId)
            .Select(g => new { Id = g.Key, Quantity = g.Sum(m => m.Quantity), Count = g.LongCount() })
            .ToListAsync(ct);
        if (read is not null) await read.CommitAsync(ct);

        var axisless = product.Axis1Name is null && product.Axis2Name is null;
        var policy = new StockKeyPolicy(productId, axisless);
        var quantities = groups.GroupBy(g => policy.KeyFor(g.Id))
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

        // Siparişte varyant FK'si yok. Defter yazıcısı gibi yalnız bu ürünün varyantlarını kabul et.
        var validIds = product.Variants.Select(v => v.Id).ToHashSet();
        var counts = sales.GroupBy(s => policy.KeyFor(
                s.ProductVariantId is { } id && validIds.Contains(id) ? id : null))
            .ToDictionary(g => g.Key, g => new SalesCounts(
                g.Sum(x => x.UnshippedCount), g.Sum(x => x.UnknownShipmentCount)));
        var general = quantities.GetValueOrDefault(new StockKey(productId, null));
        var generalSales = counts.GetValueOrDefault(new StockKey(productId, null));
        var variants = product.Variants.OrderBy(v => v.Id)
            .Select(v => new Variant(v.Id, v.Axis1Value, v.Axis2Value, v.IsActive,
                quantities.GetValueOrDefault(new StockKey(productId, v.Id)),
                counts.GetValueOrDefault(new StockKey(productId, v.Id))))
            .ToArray();

        var movementCount = groups.Sum(g => g.Count);
        // Bekleyen iptal yoksa S11'in özet girdisi aynen kalır.
        var bytes = awaiting.Count == 0
            ? JsonSerializer.SerializeToUtf8Bytes(new
            {
                licenseId, productId, product.Name, product.IsArchived,
                product.Axis1Name, product.Axis1Role, product.Axis2Name, product.Axis2Role,
                general, generalSales, variants, movementCount
            })
            : JsonSerializer.SerializeToUtf8Bytes(new
            {
                licenseId, productId, product.Name, product.IsArchived,
                product.Axis1Name, product.Axis1Role, product.Axis2Name, product.Axis2Role,
                general, generalSales, variants, movementCount,
                awaiting = awaiting.OrderBy(a => a.Id).Select(a => new { a.Id, a.StockCancellation }).ToArray()
            });
        return new Image(productId, product.Axis1Name, product.Axis1Role, product.Axis2Name, product.Axis2Role,
            general, generalSales, variants.ToDictionary(v => v.Id), Convert.ToHexString(SHA256.HashData(bytes)),
            AwaitsShipmentDecision: awaiting.Count > 0);
    }
}
