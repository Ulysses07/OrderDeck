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
    /// <summary>Paylaşılan okumada eksik, geçersiz veya tekrarlı <c>view</c> parametresinin 400 başlığı.</summary>
    public const string InvalidViewTitle = "invalid-view";

    /// <summary>Doğrulanmış istek verisi; doğrulanmamış veya panel kimliği olmayan istekte null.</summary>
    public static PanelAccess? Current(HttpContext context) => context.Features.Get<PanelAccess>();

    internal static void Set(HttpContext context, PanelAccess access) => context.Features.Set(access);

    /// <summary>Sahip her zaman; eleman verilen bölümlerden en az biri açıksa.</summary>
    public bool Allows(PanelSection anyOf) => IsOwner || (Sections & anyOf & PanelSection.All) != 0;

    /// <summary>
    /// Sunucuda kullanıma açılmış bölümler: dokuzu da. <see cref="PanelSection.Returns"/> iade planı G29'da altı iade
    /// eylemi (arama, seçenekler, not listesi, not kapatma, kayıt ve sonuç) kurulunca katıldı; yalnız iade seçili eleman
    /// da salt okunur Ekip'i ve cihaz kaydını açar. Elemanların kayıtlı seçimleri değişmez.
    /// </summary>
    public const PanelSection UsableSections = PanelSection.All;

    /// <summary>Sahip her zaman; eleman kullanılabilir bölümlerden en az biri açıksa.</summary>
    public bool HasUsableSection() => IsOwner || (Sections & UsableSections) != 0;

    /// <summary>Paylaşılan okumanın görünümünü taşıyan sorgu parametresi.</summary>
    public const string ViewQuery = "view";

    /// <summary>
    /// Paylaşılan okumada (<c>GET /api/panel/products</c>, <c>/{id}</c>, <c>/{id}/broadcast-codes</c>) istenen
    /// görünümü çözer. Eylem kuralı (Y05) bölümlerden en az birini aradı; burada TAM istenen görünümün izni aranır.
    /// <list type="bullet">
    /// <item><c>view</c> yoksa: sahipte ve kutucukları henüz açılmamış lisansın elemanında
    /// <paramref name="view"/> <see cref="PanelSection.None"/> döner, uç mevcut yanıtını sürdürür. Kutucuklar açıksa
    /// elemanda 400; görünüm izin kombinasyonundan tahmin edilmez.</item>
    /// <item>Birden çok <c>view</c>, bilinmeyen anahtar, büyük harf farkı veya bu uçta olmayan görünüm: 400.</item>
    /// <item>Geçerli ama izni kapalı görünüm: 403. Başka görünümün gövdesi 200 ile dönmez.</item>
    /// </list>
    /// Çağıran, bu karar verilmeden lisans çözmez ve sorguya girmez.
    /// </summary>
    /// <param name="allowed">Bu uçta tanımlı görünümler (ör. katalog ve stok).</param>
    /// <param name="errorStatus">Reddedildiyse 400 veya 403; kabulde 0.</param>
    public bool TryResolveView(HttpRequest request, PanelSection allowed, out PanelSection view, out int errorStatus)
    {
        view = PanelSection.None;
        errorStatus = 0;

        var values = request.Query[ViewQuery];
        if (values.Count == 0)
        {
            if (IsOwner || !SectionsEnabled) return true;
            errorStatus = StatusCodes.Status400BadRequest;
            return false;
        }

        // Tek anahtar sözlükten çözülür: virgüllü, boş veya tanımsız değer None ya da birden çok bit üretemez.
        if (values.Count != 1
            || !PanelSections.TryParse([values[0] ?? string.Empty], out var requested)
            || requested == PanelSection.None
            || (requested & allowed & PanelSection.All) != requested)
        {
            errorStatus = StatusCodes.Status400BadRequest;
            return false;
        }

        if (!Allows(requested))
        {
            errorStatus = StatusCodes.Status403Forbidden;
            return false;
        }

        view = requested;
        return true;
    }

    /// <summary>
    /// Veritabanındaki maskeyi bölümlere çevirir. Null ve 0–511 dışı değer hiçbir bölüm açmaz. Ham maske
    /// <see cref="PanelSections.Keys"/>'e ya da <see cref="Allows"/>'a yalnız bu çeviriden geçerek gider
    /// (<c>Keys</c> tanımsız bitleri yok sayar ama negatif sayıyı reddetmez).
    /// </summary>
    public static PanelSection FromMask(int? mask) =>
        mask is int value && value >= 0 && value <= (int)PanelSection.All ? (PanelSection)value : PanelSection.None;
}
