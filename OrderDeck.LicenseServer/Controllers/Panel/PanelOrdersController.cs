using System.Security.Claims;
using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Mobile Panel "Siparişler" ekranı için read-only endpoint'ler.
///
/// <list type="bullet">
///   <item>GET /api/panel/sessions — yayıncının yayın oturumlarının listesi
///         (en yeni önce + her birinin aggregate'i: sipariş sayısı + toplam)</item>
///   <item>GET /api/panel/sessions/{id}/orders — belirli bir yayının
///         sipariş listesi</item>
/// </list>
///
/// Cancelled + tentative backup'lar UI'a default'ta gelir; client filtre yapar.
/// Pattern: <see cref="PanelPaymentsController"/>.
///
/// <para><b>Görünüm (Y12):</b> iki okuma siparişler ve raporlar ekranlarınca paylaşılır. <c>view=orders</c> sipariş
/// kartının, <c>view=reports</c> yayın raporunun ve CSV'nin alanlarını alır; sunucu tam istenen görünümün iznini arar
/// (<see cref="PanelViewScope"/>). Görünümsüz istek (sahip, kutucukları açılmamış lisansın elemanı) mevcut tam
/// yanıtı alır. Kapsam görünümden bağımsızdır: hesabın bütün lisansları, sipariş yayının kendi lisansında.</para>
///
/// <para><b>Tanıtıcı (<c>handle</c>; ortak sözleşme 2026-12-19).</b> Üç sipariş satırı da <c>username</c>'in yanında gösterilecek
/// tanıtıcıyı verir (<see cref="CustomerHandle.For"/>, sipariş satırının kendi platformu, kullanıcı adı ve takma adıyla): kullanıcı
/// adı, YouTube kanal kimliğiyle (<c>UC…</c>) kayıtlı müşteride ise takma ad (<c>@handle</c>; başına <c>@</c> eklenmez), o da boşsa
/// (KVKK ile metni boşaltılmış sipariş) <c>YouTube …XXXX</c>. Sipariş görünümünde platform alanı yoktur, panel kuralı kendisi
/// uygulayamaz. <c>username</c> ve <c>displayName</c> aynen kalır. Kural satırlar okunduktan sonra bellekte uygulanır.</para>
/// </summary>
[ApiController]
[Route("api/panel")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelOrdersController : ControllerBase
{
    private readonly LicenseDbContext _db;

    public PanelOrdersController(LicenseDbContext db)
    {
        _db = db;
    }

    /// <summary>Bilinmeyen, boş veya tekrarlı <c>kind</c> parametresinin 400 başlığı.</summary>
    public const string InvalidKindTitle = "invalid-kind";

    /// <param name="OffBroadcastDay">Doluysa satır lisansın o İstanbul günündeki yayın dışı satış oturumudur (telde
    /// <c>yyyy-MM-dd</c>); yayında null. Yalnız <c>kind=all</c> okumasında dolu gelir. Bu oturumun <c>EndedAt</c>'i gün
    /// sonudur, gün bitene kadar gelecektedir.</param>
    public sealed record SessionSummaryDto(
        Guid Id,
        string? Title,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        string Platforms,
        int OrderCount,
        decimal TotalAmount,
        DateOnly? OffBroadcastDay);

    /// <summary>Rapor görünümünün yayın satırı (<c>view=reports</c>): yayın seçimi için; platform yok.</summary>
    public sealed record ReportSessionDto(
        Guid Id,
        string? Title,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        int OrderCount,
        decimal TotalAmount);

    /// <summary>
    /// Yayın listesi. <c>view=orders</c> ve görünümsüz istek <see cref="SessionSummaryDto"/> (platform metni
    /// dahil), <c>view=reports</c> <see cref="ReportSessionDto"/> alır. Toplamlar ve sıralama görünümden bağımsız.
    ///
    /// <para><b>Tür (D14):</b> <c>kind=broadcast</c> (varsayılan; eski panel <c>kind</c> göndermez) yalnız yayınları,
    /// <c>kind=all</c> yayın dışı günleri de döner. Süzgeç sıralı pencereden (<c>Take</c>) önce uygulanır, günlük
    /// oturumlar yayın penceresini doldurmaz. Rapor görünümü <c>kind</c> ne olursa olsun yalnız yayındır. Bilinmeyen,
    /// boş veya tekrarlı <c>kind</c> 400 <c>invalid-kind</c>.</para>
    /// </summary>
    [HttpGet("sessions")]
    [PanelAccess(PanelSection.Orders | PanelSection.Reports)]
    public async Task<IActionResult> ListSessions(
        [FromQuery] int take = 30,
        [FromQuery] string? kind = null,
        CancellationToken ct = default)
    {
        var rejected = PanelViewScope.Resolve(this, PanelSection.Orders | PanelSection.Reports, out var view);
        if (rejected is not null) return rejected;

        // Parametre verildiyse tam bir kez ve bilinen değerle; "?kind=" bağlamada null olur, sayıdan yakalanır.
        if (Request.Query["kind"].Count > 1
            || (Request.Query.ContainsKey("kind") && kind is not ("broadcast" or "all")))
            return Problem(title: InvalidKindTitle,
                detail: "Tür (kind) yalnız 'broadcast' veya 'all' olabilir ve bir kez verilir.", statusCode: 400);

        var customerId = User.GetTenantCustomerId();
        take = Math.Clamp(take, 1, 100);

        var sessions = _db.StreamSessions.Where(s => s.License.CustomerId == customerId);
        if (kind != "all" || view == PanelSection.Reports)
            sessions = sessions.Where(s => s.OffBroadcastDay == null);

        // Her yayın için sipariş sayısı + toplam — server-side aggregate
        // (mobile başına ~30 satır geliyor, network maliyeti minimum).
        var rows = await sessions
            .OrderByDescending(s => s.StartedAt)
            .Take(take)
            .Select(s => new SessionSummaryDto(
                s.Id, s.Title, s.StartedAt, s.EndedAt, s.Platforms,
                _db.Orders.Count(o => o.LicenseId == s.LicenseId
                    && o.SessionId == s.Id
                    && o.CancelledAt == null
                    && !o.IsTentativeBackup
                    && !o.IsShippingFee),
                _db.Orders
                    .Where(o => o.LicenseId == s.LicenseId
                        && o.SessionId == s.Id
                        && o.CancelledAt == null
                        && !o.IsTentativeBackup
                        && !o.IsShippingFee)
                    .Sum(o => (decimal?)o.Price) ?? 0m,
                s.OffBroadcastDay))
            .ToListAsync(ct);

        if (view == PanelSection.Reports)
            return Ok(rows.Select(r => new ReportSessionDto(
                r.Id, r.Title, r.StartedAt, r.EndedAt, r.OrderCount, r.TotalAmount)).ToList());

        return Ok(rows);
    }

    public sealed record OrderDto(
        Guid Id,
        Guid? SessionId,
        string CustomerId,
        string Platform,
        string Username,
        string? DisplayName,
        string MessageText,
        string? Code,
        decimal Price,
        DateTimeOffset AddedAt,
        DateTimeOffset? PrintedAt,
        DateTimeOffset? CancelledAt,
        string? CancelReason,
        bool IsShippingFee,
        bool IsBackupPromoted,
        bool IsTentativeBackup,
        // Gösterilecek tanıtıcı (sınıf özeti, "Tanıtıcı"). Sona eklendi: eski panel görmezden gelir.
        string? Handle);

    /// <summary>
    /// Sipariş görünümünün satırı (<c>view=orders</c>): sipariş kartının alanları. Platform ve oturum kimliği yok.
    /// Müşteri kimliği müşteri detayına giden bağdır; yalnız <c>customers</c> da açıkken dolar, değilse JSON'a
    /// hiç yazılmaz. Tanıtıcı (<c>handle</c>) sondadır, her durumda yazılır.
    /// </summary>
    public sealed record SessionOrderDto(
        Guid Id,
        string Username,
        string? DisplayName,
        string MessageText,
        string? Code,
        decimal Price,
        DateTimeOffset AddedAt,
        DateTimeOffset? PrintedAt,
        DateTimeOffset? CancelledAt,
        string? CancelReason,
        bool IsShippingFee,
        bool IsBackupPromoted,
        bool IsTentativeBackup,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CustomerId,
        string? Handle);

    /// <summary>
    /// Rapor görünümünün satırı (<c>view=reports</c>): yayın raporu ve CSV için. Sipariş, oturum ve müşteri kimliği,
    /// iptal gerekçesi ve yedek terfisi yok — alan eklemek bu tipi değiştirmeyi gerektirir. Tanıtıcı (<c>handle</c>)
    /// sondadır: rapor ve CSV kanal kimliği yerine onu basar.
    /// </summary>
    public sealed record ReportOrderDto(
        string Platform,
        string Username,
        string? DisplayName,
        string MessageText,
        string? Code,
        decimal Price,
        DateTimeOffset AddedAt,
        DateTimeOffset? PrintedAt,
        DateTimeOffset? CancelledAt,
        bool IsShippingFee,
        bool IsTentativeBackup,
        string? Handle);

    /// <summary>
    /// Bir yayının siparişleri. <c>view=orders</c> <see cref="SessionOrderDto"/>, <c>view=reports</c>
    /// <see cref="ReportOrderDto"/>, görünümsüz istek <see cref="OrderDto"/> alır. Yayın çağıranın hesabında
    /// değilse görünümden bağımsız 404.
    /// </summary>
    [HttpGet("sessions/{sessionId:guid}/orders")]
    [PanelAccess(PanelSection.Orders | PanelSection.Reports)]
    public async Task<IActionResult> ListOrdersBySession(
        Guid sessionId,
        [FromQuery] int take = 500,
        CancellationToken ct = default)
    {
        var rejected = PanelViewScope.Resolve(this, PanelSection.Orders | PanelSection.Reports, out var view);
        if (rejected is not null) return rejected;

        var customerId = User.GetTenantCustomerId();
        take = Math.Clamp(take, 1, 2000);

        // Session caller'a ait mi kontrol; lisans id'sini de al ki sipariş
        // sorgusu LicenseId ile daralsın — SessionId tek başına tenant
        // sınırı değil (bkz. 2026-09-09 denetimi F01).
        var session = await _db.StreamSessions
            .Where(s => s.Id == sessionId && s.License.CustomerId == customerId)
            .Select(s => new { s.LicenseId })
            .FirstOrDefaultAsync(ct);
        if (session is null) return NotFound();

        var orders = _db.Orders
            .Where(o => o.LicenseId == session.LicenseId && o.SessionId == sessionId)
            .OrderBy(o => o.AddedAt)
            .Take(take);

        // Tanıtıcı (sınıf özeti) sorguda hesaplanmaz: satırlar okunur, kural bellekte uygulanır.
        if (view == PanelSection.Reports)
            return Ok((await orders
                    .Select(o => new ReportOrderDto(
                        o.Platform, o.Username, o.DisplayName,
                        o.MessageText, o.Code, o.Price,
                        o.AddedAt, o.PrintedAt, o.CancelledAt,
                        o.IsShippingFee, o.IsTentativeBackup,
                        null))
                    .ToListAsync(ct))
                .Select(r => r with { Handle = CustomerHandle.For(r.Platform, r.Username, r.DisplayName) })
                .ToList());

        if (view == PanelSection.Orders)
        {
            // Müşteri bağı bu istekte veritabanından okunan erişimden; okunamadıysa gizli.
            var withCustomer = PanelAccess.Current(HttpContext)?.Allows(PanelSection.Customers) == true;
            // Sipariş görünümünün satırı platform taşımaz: kural için yanında okunur, tele yazılmaz.
            return Ok((await orders
                    .Select(o => new
                    {
                        Row = new SessionOrderDto(
                            o.Id, o.Username, o.DisplayName,
                            o.MessageText, o.Code, o.Price,
                            o.AddedAt, o.PrintedAt, o.CancelledAt, o.CancelReason,
                            o.IsShippingFee, o.IsBackupPromoted, o.IsTentativeBackup,
                            withCustomer ? o.CustomerId : null,
                            null),
                        o.Platform,
                    })
                    .ToListAsync(ct))
                .Select(r => r.Row with { Handle = CustomerHandle.For(r.Platform, r.Row.Username, r.Row.DisplayName) })
                .ToList());
        }

        var rows = (await orders
                .Select(o => new OrderDto(
                    o.Id, o.SessionId, o.CustomerId,
                    o.Platform, o.Username, o.DisplayName,
                    o.MessageText, o.Code, o.Price,
                    o.AddedAt, o.PrintedAt, o.CancelledAt, o.CancelReason,
                    o.IsShippingFee, o.IsBackupPromoted, o.IsTentativeBackup,
                    null))
                .ToListAsync(ct))
            .Select(r => r with { Handle = CustomerHandle.For(r.Platform, r.Username, r.DisplayName) })
            .ToList();

        return Ok(rows);
    }

}
