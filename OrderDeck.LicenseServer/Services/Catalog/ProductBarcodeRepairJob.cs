using Hangfire;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// <c>product-barcode-repair</c> — ürün barkodu tasarımı §5.7. Eksik canlı hedefleri tamamlar: satırı olmayan
/// <c>''</c> hedefi (satıcı ekseni yok) ve satıcı ekseni varken satırı olmayan satıcı değerleri. Veri taşıyan göç
/// ya da elle koşulan araç yok; eksik hedef yalnız geri alma penceresinde (eski imaj tabloya yazmaz) ya da
/// özellikten önce açılmış kartta doğar. Açılışta bir kez kuyruğa alınır, günde bir koşar
/// (<see cref="Program.ScheduleProductBarcodeJobs"/>).
///
/// <para><b>Ürün başına ayrı işlem.</b> Ürünler kimlik sırasıyla, <see cref="PageSize"/>'lık sayfalarda, varyantları
/// ve satırlarıyla izlemesiz okunur; arşivliler dahil. Eksiği olan her ürün için: işlem açılır, yapı kilidi
/// (<see cref="ProductStructureLock"/>) bekleme olmadan alınır — meşgulse ürün atlanır —, ürün izlemeli yeniden
/// okunur, eksik yeniden hesaplanır, tek ayırma yapılır, kaydedilir. Satır doğarken <c>SellerAxisName</c> ürünün o
/// anki satıcı ekseni adıdır (<see cref="ProductBarcodeRules.NewRow"/>).</para>
///
/// <para><b>Var olan satıra dokunulmaz.</b> Yalnız eksik hedefe satır eklenir; ikinci koşu hiçbir şey yazmaz.</para>
///
/// <para><b>Çakışma.</b> Sayaç (<c>RowVersion</c>, <c>PK_BarcodeCounters</c>), beden barkodu ya da ürün barkodu
/// indeksi eşzamanlı bir yazıcıyla çakışırsa o ürünün işlemi geri alınır ve değişiklik izleyicisi temizlenir: kirli
/// sayaç ya da satır sonraki ürünün kaydına taşınmaz. Ürün sonraki koşuya kalır; koşunun geri kalanı durmaz. Başka
/// hata yukarı çıkar.</para>
///
/// <para><b>Günlük.</b> Tek satır, yalnız sayılar: ürün adı, değer ve numara yazılmaz.</para>
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
[AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class ProductBarcodeRepairJob
{
    /// <summary>Hangfire işinin adı (recurring Id).</summary>
    public const string JobId = "product-barcode-repair";

    /// <summary>05:28 UTC, günde bir: yayın penceresi (TR 20:00–01:00) dışında; günlük işlerin, 5 dakikalık ızgaranın,
    /// kargo tıklarının (<c>1-59/5</c>) ve saatlik :02/:07/:12/:13/:25 işlerinin dakikalarına denk gelmez.</summary>
    public const string Cron = "28 5 * * *";

    private readonly LicenseDbContext _db;
    private readonly BarcodeAllocator _barcodes;
    private readonly ILogger<ProductBarcodeRepairJob> _log;

    public ProductBarcodeRepairJob(LicenseDbContext db, BarcodeAllocator barcodes, ILogger<ProductBarcodeRepairJob> log)
    {
        _db = db;
        _barcodes = barcodes;
        _log = log;
    }

    /// <summary>Bir sayfada okunan ürün sayısı; masaüstü çekme ucunun tavanı (kurucunun kararı).</summary>
    public int PageSize { get; set; } = 500;

    /// <summary>Bir koşunun sayıları.</summary>
    /// <param name="ProductsScanned">Okunan ürün (arşivliler dahil).</param>
    /// <param name="ProductsRepaired">Eksik hedefine numara verilen ürün.</param>
    /// <param name="BarcodesIssued">Verilen numara.</param>
    /// <param name="ProductsBusy">Yapı kilidi başka bir işlemde olduğu için atlanan ürün.</param>
    /// <param name="ProductsConflicted">Sayaç ya da indeks çakışması yüzünden geri alınıp sonraki koşuya kalan ürün.</param>
    public sealed record Report(int ProductsScanned, int ProductsRepaired, int BarcodesIssued, int ProductsBusy, int ProductsConflicted);

    private enum Outcome { Nothing, Repaired, Busy, Conflicted }

    public async Task<Report> RunAsync(CancellationToken ct)
    {
        var pageSize = Math.Max(1, PageSize);
        var (scanned, repaired, issued, busy, conflicted) = (0, 0, 0, 0, 0);
        Guid? after = null;
        while (true)
        {
            var query = _db.Products.AsNoTracking();
            if (after is Guid last) query = query.Where(p => p.Id.CompareTo(last) > 0);
            var page = await query
                .OrderBy(p => p.Id)
                .Take(pageSize)
                .Include(p => p.Variants)
                .Include(p => p.TargetBarcodes)
                .ToListAsync(ct);
            if (page.Count == 0) break;
            scanned += page.Count;
            after = page[^1].Id;

            foreach (var product in page)
            {
                if (Missing(product).Count == 0) continue;
                var (outcome, count) = await RepairAsync(product.LicenseId, product.Id, ct);
                switch (outcome)
                {
                    case Outcome.Repaired: repaired++; issued += count; break;
                    case Outcome.Busy: busy++; break;
                    case Outcome.Conflicted: conflicted++; break;
                }
            }

            if (page.Count < pageSize) break;
        }

        _log.LogInformation(
            "product-barcode-repair: {Scanned} ürün tarandı, {Repaired} ürüne {Issued} numara verildi, {Busy} ürün kilit meşgul, {Conflicted} ürün çakışma yüzünden sonraki koşuya kaldı",
            scanned, repaired, issued, busy, conflicted);
        return new Report(scanned, repaired, issued, busy, conflicted);
    }

    /// <summary>
    /// Tek ürünün onarımı, kendi işleminde. İşlem <c>await using</c> ile kapanır: commit edilmediyse (kilit meşgul,
    /// eksik kalmadı, çakışma) geri alınır.
    /// </summary>
    private async Task<(Outcome Outcome, int Issued)> RepairAsync(Guid licenseId, Guid productId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        await using var tx = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId, productId, ProductLockMode.Exclusive, ct))
            return (Outcome.Busy, 0);

        // Liste okunduktan sonra ürün değişmiş ya da silinmiş olabilir: eksik kilit altında yeniden hesaplanır.
        var product = await _db.Products
            .Include(p => p.Variants)
            .Include(p => p.TargetBarcodes)
            .FirstOrDefaultAsync(p => p.Id == productId && p.LicenseId == licenseId, ct);
        if (product is null) return (Outcome.Nothing, 0);
        var missing = Missing(product);
        if (missing.Count == 0) return (Outcome.Nothing, 0);

        // Ürün başına TEK ayırma (tasarım §5.3).
        var numbers = await _barcodes.AllocateAsync(product.LicenseId, missing.Count, ct);
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < missing.Count; i++)
            _db.ProductTargetBarcodes.Add(ProductBarcodeRules.NewRow(product, missing[i], numbers[i], now));

        try
        {
            await _db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return (Outcome.Repaired, missing.Count);
        }
        catch (DbUpdateException ex) when (
            CatalogWriteConflict.Counter(ex) || CatalogWriteConflict.Barcode(ex) || CatalogWriteConflict.ProductBarcode(ex))
        {
            // Geri alınan sayaç ve satırlar sonraki ürünün kaydına taşınmasın.
            _db.ChangeTracker.Clear();
            return (Outcome.Conflicted, 0);
        }
    }

    /// <summary>Ürünün satırı olmayan hedefleri; satıcı değerleri varyantların <c>CreatedAt</c>, sonra <c>Id</c> sırasıyla
    /// (ilk yazım kazanır). <see cref="Product.Variants"/> ve <see cref="Product.TargetBarcodes"/> yüklü olmalı.</summary>
    private static IReadOnlyList<string?> Missing(Product product) =>
        ProductBarcodeRules.MissingTargets(
            product,
            product.Variants.OrderBy(v => v.CreatedAt).ThenBy(v => v.Id).Select(product.SellerAxisValueOf),
            product.TargetBarcodes);
}
