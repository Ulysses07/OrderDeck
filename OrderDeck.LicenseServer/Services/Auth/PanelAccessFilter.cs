using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace OrderDeck.LicenseServer.Services.Auth;

/// <summary>Bölüm dışı panel kuralları.</summary>
public enum PanelAudience
{
    /// <summary>Yalnız lisans sahibi; hiçbir eleman, dokuz bölümü açık olsa da.</summary>
    OwnerOnly = 1,

    /// <summary>Her geçerli eleman, hiç bölümü olmasa da: oturum, erişim bilgisi, kendi cihazını kaldırma.</summary>
    AnyOperator = 2,

    /// <summary>Sunucuda kullanıma açılmış bölümlerden en az biri açık eleman (<see cref="PanelAccess.UsableSections"/>).</summary>
    UsableSection = 3,
}

/// <summary>
/// Eylemin tek erişim kuralı: bir <see cref="PanelAudience"/> ya da bölümler (en az biri açık olmalı). Kuralsız
/// eylem elemana kapalıdır (<see cref="PanelAccessFilter"/>).
///
/// YALNIZ metoda, tekil ve kalıtımsız konur. Sınıfa yazılan bir kural o denetleyiciye yarın eklenen eylemi de
/// kimse fark etmeden açardı; ezilen metot da temel sınıfın iznini devralmaz.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class PanelAccessAttribute : Attribute
{
    public PanelAccessAttribute(PanelAudience audience) => Audience = audience;

    public PanelAccessAttribute(PanelSection anyOf) => AnyOf = anyOf;

    /// <summary>Bölüm dışı kural; bölüm kuralında null.</summary>
    public PanelAudience? Audience { get; }

    /// <summary>Bölüm kuralında gereken bölümler (biri yeter); hedef kuralında <see cref="PanelSection.None"/>.</summary>
    public PanelSection AnyOf { get; }

    /// <summary>
    /// Retteki Türkçe açıklama; boşsa kuralın genel metni. Yalnız mevcut uçların yerleşik ret metnini korumak için.
    /// Başlık (<c>owner-only</c>, <c>section-forbidden</c>) kuraldan gelir, bu metinden seçilmez.
    /// </summary>
    public string? Detail { get; set; }

    /// <summary>Tanımlı tek hedef ya da boş olmayan, yalnız tanımlı bitlerden oluşan bölüm kümesi.</summary>
    internal bool IsValid => Audience is { } audience
        ? Enum.IsDefined(audience) && AnyOf == PanelSection.None
        : AnyOf != PanelSection.None && (AnyOf & ~PanelSection.All) == 0;
}

/// <summary>
/// Varsayılan-kapalı panel kapısı. Model bağlamadan ve kaynak filtrelerinden (ör. banka lisans filtresi) önce çalışır.
/// Kimliği doğrulanmış operatörde sırası:
/// <list type="number">
/// <item>Doğrulamanın bu istekte yazdığı <see cref="PanelAccess"/> yoksa veya sahip görünüyorsa 403.</item>
/// <item><c>/api/panel</c> altında bağlı lisansın kutucukları açıksa ve panel sürümü eskiyse 409
/// <c>panel-update-required</c>. Güncel sürüm tek başına hiçbir ucu açmaz.</item>
/// <item>Eylemin tek ve geçerli <see cref="PanelAccessAttribute"/> kuralı; yoksa, birden fazlaysa veya bozuksa 403.</item>
/// </list>
/// Sahip ve operatör olmayan kimlikler bu kapıdan etkilenmez; sahip bölüm maskesinden bağımsızdır.
/// Genel MVC filtresi olarak kayıtlıdır (<c>Program.cs</c>): panelin içi ya da dışı, kuralsız her eylem operatöre
/// kapalı doğar. Yeni eylem tek kuralını yazmadan elemana açılmaz (<c>PanelEndpointInventoryTests</c>).
/// </summary>
public sealed class PanelAccessFilter : IAsyncAuthorizationFilter
{
    public const string OwnerOnlyTitle = "owner-only";
    public const string SectionForbiddenTitle = "section-forbidden";

    private enum Decision
    {
        Allow,
        UpdateRequired,
        OwnerOnly,
        SectionForbidden,
    }

    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var (decision, rule) = Decide(context);
        context.Result = decision switch
        {
            Decision.Allow => null,
            Decision.UpdateRequired => OperatorPanelVersion.Problem(context.HttpContext),
            Decision.OwnerOnly => Forbidden(context.HttpContext, OwnerOnlyTitle,
                rule?.Detail ?? "Bu işlem yalnız lisans sahibine açık."),
            _ => Forbidden(context.HttpContext, SectionForbiddenTitle, rule?.Detail ?? "Bu bölüme erişim yetkin yok."),
        };
        return Task.CompletedTask;
    }

    /// <summary>Filtrenin bu istek ve eylem için vereceği karar; sürüm, istek verisi ve kural dahil.</summary>
    public static bool IsAllowed(FilterContext context) => Decide(context).Decision == Decision.Allow;

    private static (Decision Decision, PanelAccessAttribute? Rule) Decide(FilterContext context)
    {
        var http = context.HttpContext;
        if (!ClaimsOperator(http.User)) return (Decision.Allow, null);

        // Eksik veya tutarsız istek verisinden ne sahip ne de boş eleman üretilir.
        var access = PanelAccess.Current(http);
        if (access is null || access.IsOwner || access.OperatorId is null) return (Decision.SectionForbidden, null);

        if (access.SectionsEnabled
            && http.Request.Path.StartsWithSegments("/api/panel")
            && !http.RequestServices.GetRequiredService<OperatorPanelVersion>()
                .IsCurrent(OperatorPanelVersion.Read(http.Request)))
            return (Decision.UpdateRequired, null);

        var rules = context.ActionDescriptor.EndpointMetadata?.OfType<PanelAccessAttribute>().ToList() ?? [];
        if (rules.Count != 1 || !rules[0].IsValid) return (Decision.SectionForbidden, null);

        var rule = rules[0];
        var decision = rule.Audience switch
        {
            PanelAudience.OwnerOnly => Decision.OwnerOnly,
            PanelAudience.AnyOperator => Decision.Allow,
            PanelAudience.UsableSection => access.HasUsableSection() ? Decision.Allow : Decision.SectionForbidden,
            _ => access.Allows(rule.AnyOf) ? Decision.Allow : Decision.SectionForbidden,
        };
        return (decision, rule);
    }

    /// <summary>
    /// Operatör iddiası taşıyan her kimlik operatör sayılır: türü, kimliği veya rolü olan jeton sahip yoluna düşmez.
    /// </summary>
    private static bool ClaimsOperator(ClaimsPrincipal user) =>
        user.IsOperator()
        || user.FindFirst(TenantClaims.OperatorId) is not null
        || user.FindFirst(TenantClaims.OperatorRole) is not null;

    private static ObjectResult Forbidden(HttpContext context, string title, string detail)
    {
        var problem = context.RequestServices.GetRequiredService<ProblemDetailsFactory>()
            .CreateProblemDetails(context, StatusCodes.Status403Forbidden, title, detail: detail);
        return new ObjectResult(problem) { StatusCode = StatusCodes.Status403Forbidden };
    }
}
