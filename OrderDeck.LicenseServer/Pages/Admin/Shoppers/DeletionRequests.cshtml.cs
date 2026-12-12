using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Shoppers;

namespace OrderDeck.LicenseServer.Pages.Admin.Shoppers;

/// <summary>
/// Shopper KVKK silme taleplerinin elle işlendiği sayfa. Silme hiçbir zaman
/// otomatik koşmuyor; her satır bir insanın "Sil" demesini bekliyor. Her
/// talebin son tarihi (talep + <see cref="ResponseDays"/> gün, KVKK m. 13/2)
/// gösterilir, bekleyen talep geçmişse işaretlenir.
/// </summary>
public class DeletionRequestsModel : PageModel
{
    private const int PageSize = 25;
    /// <summary>KVKK m. 13/2: talep en geç 30 gün içinde sonuçlandırılır.</summary>
    public const int ResponseDays = 30;

    private readonly LicenseDbContext _db;
    private readonly ShopperPurgeService _purge;
    private readonly IAuditService _audit;

    public DeletionRequestsModel(
        LicenseDbContext db, ShopperPurgeService purge, IAuditService audit)
    {
        _db = db;
        _purge = purge;
        _audit = audit;
    }

    public sealed record Row(
        Guid Id,
        Guid ShopperId,
        string PhoneAtRequest,
        DateTimeOffset RequestedAt,
        DateTimeOffset DueAt,
        DateTimeOffset? HandledAt,
        string? HandledBy,
        string? Notes,
        int PaymentCount);

    public List<Row> Items { get; private set; } = new();
    public bool ShowHandled { get; private set; }
    public int PendingCount { get; private set; }
    public int CurrentPage { get; private set; }
    public int TotalPages { get; private set; }
    public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;

    // Sayfa numarası "pageNumber": "page" Razor Pages'in ayrılmış rota değeridir (sayfanın adı). asp-route-page ve
    // RedirectToPage(new { page }) sayfa adını sayıyla ezer, URL üretilemez: satırın "Sil" formu action="" ile çıkıyor ve
    // silme işleyiciye hiç ulaşmıyordu, yönlendirme de istisna atıyordu.
    public async Task OnGetAsync(bool handled, int pageNumber, CancellationToken ct)
    {
        await LoadAsync(handled, pageNumber, ct);
    }

    public async Task<IActionResult> OnPostPurgeAsync(
        Guid id, bool handled, int pageNumber, CancellationToken ct)
    {
        var request = await _db.ShopperDeletionRequests
            .FirstOrDefaultAsync(r => r.Id == id, ct);
        if (request is null) return NotFound();

        // İkinci kez basılırsa veriyi tekrar silmeye çalışmıyoruz; ilk silme
        // zaten geri alınamaz ve notu ezmek kanıtı bozardı.
        if (request.HandledAt is not null)
        {
            TempData["Success"] = "Bu talep zaten işlenmiş.";
            return RedirectToPage(new { handled, pageNumber });
        }

        // İmha kaydının yapanı yöneticinin takma kimliği, kullanıcı adı değil (KVKK Ö-14; adı HandledBy'da ve denetim satırında);
        // kayıt talebin kimliğini de taşır (Ö-13).
        ShopperPurgeResult? result;
        try
        {
            result = await _purge.PurgeAsync(request.ShopperId, DataDestruction.ActorOf(User), request.Id, ct);
        }
        catch (BankDecisionExclusiveBusyException busy)
        {
            // Lisansın karar kilidi alınamadı (S4 planı Karar 2), silme iki denemede de kilitlenme kurbanı oldu ya da kaydı yeniden
            // denemede de jetonda düştü (kontrolcü kararı 33): hiçbir satır yazılmadı, talep işlenmemiş kalır, yeniden basılabilir.
            TempData["Error"] = busy.Message;
            return RedirectToPage(new { handled, pageNumber });
        }
        if (result is null)
        {
            TempData["Success"] = "Shopper kaydı bulunamadı; talep kapatıldı.";
        }

        request.HandledAt = DateTimeOffset.UtcNow;
        // AdminCookie kimliği "username" claim'inde; Identity.Name boş geliyor.
        request.HandledBy = User.FindFirst("username")?.Value
            ?? User.Identity?.Name ?? "admin";
        request.Notes = result?.ToNote() ?? "Shopper kaydı bulunamadı.";
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(AuditEvents.ShopperPurged, AuditTargets.Shopper,
            request.ShopperId.ToString(),
            details: new
            {
                requestId = request.Id,
                paymentsScrubbed = result?.PaymentsScrubbed ?? 0,
                pdfsDeleted = result?.PdfsDeleted ?? 0,
                projectionsScrubbed = result?.ProjectionsScrubbed ?? 0,
                dependentRowsDeleted = result?.DependentRowsDeleted ?? 0,
                pdfsPending = result?.PdfsPending ?? 0,
                bankTransactionsScrubbed = result?.BankTransactionsScrubbed ?? 0,
            }, ct: ct);

        // R4-05: dekontların bir kısmı depodan silinemediyse bu "silindi"
        // değil, "kısmen tamamlandı". Yeşil bir onay kutusu göstermek,
        // kovada duran kişisel veriyi yöneticiden gizlerdi.
        if (result is { FullyCompleted: false })
            TempData["Error"] = $"Silme kısmen tamamlandı. {request.Notes}";
        else
            TempData["Success"] ??= $"Silindi. {request.Notes}";
        return RedirectToPage(new { handled, pageNumber });
    }

    private async Task LoadAsync(bool handled, int page, CancellationToken ct)
    {
        ShowHandled = handled;
        CurrentPage = page < 1 ? 1 : page;

        PendingCount = await _db.ShopperDeletionRequests
            .CountAsync(r => r.HandledAt == null, ct);

        var query = _db.ShopperDeletionRequests.AsNoTracking()
            .Where(r => handled ? r.HandledAt != null : r.HandledAt == null);

        var total = await query.CountAsync(ct);
        TotalPages = (int)Math.Ceiling(total / (double)PageSize);

        var rows = await query
            .OrderByDescending(r => r.RequestedAt)
            .Skip((CurrentPage - 1) * PageSize)
            .Take(PageSize)
            .ToListAsync(ct);

        // Ödeme sayısı bilerek gösteriliyor: silme geri alınamaz, admin
        // butona basmadan önce kaç mali kaydın etkileneceğini görmeli.
        var shopperIds = rows.Select(r => r.ShopperId).ToList();
        var paymentCounts = await _db.Payments
            .Where(p => p.ShopperId != null && shopperIds.Contains(p.ShopperId.Value))
            .GroupBy(p => p.ShopperId!.Value)
            .Select(g => new { ShopperId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ShopperId, x => x.Count, ct);

        Items = rows
            .Select(r => new Row(
                r.Id, r.ShopperId, r.PhoneAtRequest, r.RequestedAt, r.RequestedAt.AddDays(ResponseDays),
                r.HandledAt, r.HandledBy, r.Notes,
                paymentCounts.GetValueOrDefault(r.ShopperId)))
            .ToList();
    }
}
