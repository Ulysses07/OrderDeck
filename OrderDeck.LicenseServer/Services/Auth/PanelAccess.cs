using Microsoft.AspNetCore.Http;

namespace OrderDeck.LicenseServer.Services.Auth;

/// <summary>
/// Bu istekte <c>Bearer-Customer</c> doğrulamasının veritabanından okuduğu panel erişimi. Yalnız doğrulama
/// başarıyla bittiğinde istek özelliğine yazılır; JWT'den, başlıktan veya istemci iddiasından üretilmez.
/// Sahipte <see cref="OperatorId"/> ve <see cref="LicenseId"/> null, bölümler tamdır.
/// </summary>
/// <param name="SectionsEnabled">Elemanın bağlı lisansında kutucuklar açıldı mı
/// (<c>License.OperatorSectionsEnabledAt</c> dolu). Sürüm kararı yalnız bu lisanstan verilir.</param>
public sealed record PanelAccess(
    bool IsOwner,
    Guid CustomerId,
    Guid? OperatorId,
    Guid? LicenseId,
    PanelSection Sections,
    bool SectionsEnabled)
{
    /// <summary>Doğrulanmış istek verisi; doğrulanmamış veya panel kimliği olmayan istekte null.</summary>
    public static PanelAccess? Current(HttpContext context) => context.Features.Get<PanelAccess>();

    internal static void Set(HttpContext context, PanelAccess access) => context.Features.Set(access);

    /// <summary>Sahip her zaman; eleman verilen bölümlerden en az biri açıksa.</summary>
    public bool Allows(PanelSection anyOf) => IsOwner || (Sections & anyOf & PanelSection.All) != 0;

    /// <summary>
    /// Sunucuda kullanıma açılmış bölümler. <see cref="PanelSection.Returns"/> saklanır ama iade ekranı ve uçları
    /// kurulana kadar tek başına hiçbir işlem açmaz.
    /// </summary>
    public const PanelSection UsableSections = PanelSection.All & ~PanelSection.Returns;

    /// <summary>Sahip her zaman; eleman kullanılabilir bölümlerden en az biri açıksa.</summary>
    public bool HasUsableSection() => IsOwner || (Sections & UsableSections) != 0;

    /// <summary>Veritabanındaki maskeyi bölümlere çevirir. Null ve 0–511 dışı değer hiçbir bölüm açmaz.</summary>
    internal static PanelSection FromMask(int? mask) =>
        mask is int value && value >= 0 && value <= (int)PanelSection.All ? (PanelSection)value : PanelSection.None;
}
