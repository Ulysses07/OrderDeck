using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Auth;

/// <summary>
/// Kutucukları açılmış lisansın elemanından istenen panel alt sürümü — <c>OperatorPanel</c> bölümü. Prod'da
/// compose ortamından gelir (<c>OperatorPanel__MinClientVersion</c>). Değer ilk kutucuklu web ve Android
/// paketinin ortak sürümüdür; masaüstü eşiği veya User-Agent bu kapıya girmez.
/// </summary>
public sealed class OperatorPanelOptions
{
    public const string Section = "OperatorPanel";

    /// <summary>
    /// Boş veya ayrıştırılamayan değer tanımsız sayılır: kutucukları açılmış lisansın her elemanı
    /// <c>panel-update-required</c> alır (kapalı-hata). Açılmamış lisans ve sahip etkilenmez. Eşik yokken yeni
    /// lisans da açılmaz: seçimli davet ve seçim kaydı 503 <c>panel-threshold-missing</c> alır.
    /// </summary>
    public string? MinClientVersion { get; set; }

    /// <summary>Alt sınırın ayrıştırılmış hâli; boş ya da ayrıştırılamıyorsa null.</summary>
    public ClientVersion? ParseMinClientVersion() => ClientVersion.Parse(MinClientVersion);
}

/// <summary>
/// Elemanın panel sürümü başlığını okur ve alt sınırla karşılaştırır. Başlık kimlik veya yetki vermez;
/// yalnız kutucukları açılmış lisansta eski panelin çalışmasını durdurur.
/// </summary>
public sealed class OperatorPanelVersion(IOptions<OperatorPanelOptions> options)
{
    public const string Header = "X-OrderDeck-Panel-Version";
    public const string ProblemTitle = "panel-update-required";
    public const string ProblemDetail = "Paneli güncelleyin";

    /// <summary>
    /// Tek başlık değerini döner. Eksik, boş, birden fazla veya virgülle birleşmiş değer null olur
    /// (eski panel sayılır).
    /// </summary>
    public static string? Read(HttpRequest request)
    {
        var values = request.Headers[Header];
        if (values.Count != 1) return null;
        var value = values[0];
        return string.IsNullOrWhiteSpace(value) || value.Contains(',') ? null : value;
    }

    /// <summary>
    /// Sürüm alt sınırı sayısal olarak karşılıyor mu. Sürüm veya alt sınır eksik ya da bozuksa false.
    /// </summary>
    public bool IsCurrent(string? version) =>
        ClientVersion.IsAtLeast(ClientVersion.Parse(version), options.Value.ParseMinClientVersion());

    /// <summary>Giriş, yenileme ve bölüm filtresinin ortak HTTP 409 yanıtı.</summary>
    public static ObjectResult Problem(HttpContext context)
    {
        var problem = context.RequestServices.GetRequiredService<ProblemDetailsFactory>()
            .CreateProblemDetails(context, StatusCodes.Status409Conflict, ProblemTitle, detail: ProblemDetail);
        return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
    }
}

/// <summary>
/// Yenileme, kutucukları açılmış lisansta eski panelden geldi. Geçersiz oturumdan (401) ayrı tutulur:
/// hiçbir yenileme değeri tüketilmez, yeni değer üretilmez.
/// </summary>
public sealed class PanelUpdateRequiredException()
    : Exception(OperatorPanelVersion.ProblemTitle);
