using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Stock;

/// <summary>Sayımın sürümü ve farkı aynı bakiyelerden üretilir. POST sırasında ürün yapısı kilitlidir.</summary>
public sealed class CountSnapshot(LicenseDbContext db)
{
    public sealed record Variant(Guid Id, string? Axis1Value, string? Axis2Value, bool IsActive, int Quantity);

    public sealed record Image(
        Guid ProductId, string? Axis1Name, AxisRole? Axis1Role, string? Axis2Name, AxisRole? Axis2Role,
        int General, IReadOnlyDictionary<Guid, Variant> Variants, string Version)
    {
        public bool Axisless => Axis1Name is null && Axis2Name is null;
        public int Quantity(Guid? id) => id is { } key ? Variants[key].Quantity : General;
    }

    public async Task<Image?> ReadAsync(Guid licenseId, Guid productId, CancellationToken ct)
    {
        var product = await db.Products.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.Id == productId)
            .Select(p => new
            {
                p.Name, p.IsArchived, p.Axis1Name, p.Axis1Role, p.Axis2Name, p.Axis2Role,
                Variants = p.Variants.Where(v => v.LicenseId == licenseId)
                    .Select(v => new { v.Id, v.Axis1Value, v.Axis2Value, v.IsActive }).ToList()
            }).SingleOrDefaultAsync(ct);
        if (product is null) return null;

        // Tek toplama sorgusu. Araya giren iki ters hareket bakiyeyi geri getirse de sürüm değişir.
        var groups = await db.StockMovements
            .Where(m => m.LicenseId == licenseId && m.ProductId == productId)
            .GroupBy(m => m.ProductVariantId)
            .Select(g => new { Id = g.Key, Quantity = g.Sum(m => m.Quantity), Count = g.LongCount() })
            .ToListAsync(ct);
        var axisless = product.Axis1Name is null && product.Axis2Name is null;
        var balances = groups.Select(g => new StockBalance(productId, g.Id, g.Quantity)).ToList();
        var rows = axisless ? StockKeyPolicy.Fold(balances, new HashSet<Guid> { productId }) : balances;
        var general = rows.FirstOrDefault(r => r.ProductVariantId is null)?.Quantity ?? 0;
        var quantities = rows.Where(r => r.ProductVariantId.HasValue)
            .ToDictionary(r => r.ProductVariantId!.Value, r => r.Quantity);
        var variants = product.Variants.OrderBy(v => v.Id)
            .Select(v => new Variant(v.Id, v.Axis1Value, v.Axis2Value, v.IsActive, quantities.GetValueOrDefault(v.Id)))
            .ToArray();

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            licenseId, productId, product.Name, product.IsArchived,
            product.Axis1Name, product.Axis1Role, product.Axis2Name, product.Axis2Role,
            general, variants, movementCount = groups.Sum(g => g.Count)
        });
        return new Image(productId, product.Axis1Name, product.Axis1Role, product.Axis2Name, product.Axis2Role,
            general, variants.ToDictionary(v => v.Id), Convert.ToHexString(SHA256.HashData(bytes)));
    }
}
