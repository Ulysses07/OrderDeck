using System.Linq;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using OrderDeck.LicenseServer.Services.Auth;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>
/// Göçteki stok elemanının eylemleri (Faz 1a'nın 31 eylemi). Y08 eski stok işaretini ve kapısını kaldırdı: kapsam artık
/// bölüm kurallarıyla verilir, eski liste bu kapsamın değişmediğini sabitler. Bütün panel eylemlerinin envanteri
/// <see cref="PanelEndpointInventoryTests"/>'tedir.
/// </summary>
public class StockStaffEndpointInventoryTests
{
    private const string PanelNamespace = "OrderDeck.LicenseServer.Controllers.Panel";

    /// <summary>
    /// Spec (2026-08-07 stok sistemi): stok elemanı "ürün kartı açar, stok girer,
    /// etiket basar; müşteri, sipariş, ödeme ve ciro bilgilerini göremez".
    /// Özgün kapsam 31 eylemdi: göçteki stok elemanı yalnız <c>catalog</c> + <c>stock</c> ile bunlara giriyordu.
    /// Sonradan <c>catalog</c> kuralıyla eklenen eylemler listeye bilerek girer: tek ekran ürün girişinin kayıt ucu ve
    /// fotoğraf adresi (29.12).
    /// </summary>
    private static readonly string[] ExpectedOpenEndpoints =
    [
        "PanelCategoriesController.List",
        "PanelCategoriesController.Create",
        "PanelCategoriesController.Update",
        "PanelCategoriesController.Move",
        "PanelCategoriesController.Delete",

        "PanelProductsController.List",
        "PanelProductsController.AxisValues",
        "PanelProductsController.Get",
        "PanelProductsController.Create",
        "PanelProductsController.Update",
        "PanelProductsController.Delete",
        // Arşivleme, silmenin yumuşak hâli — silme zaten açıkken kapalı tutmak
        // tutarsız olurdu (stok elemanı ürünü büsbütün silebiliyor ama rafa
        // kaldıramıyor). Uç ürünün yayın kodlarını siliyor, ama kod yazma ucu
        // (PanelBroadcastCodesController.Put) da bu listede: kodu verebilen
        // rolün geri alabilmesi tutarlı. Müşteri/sipariş/ödeme/ciro bilgisi
        // göstermiyor.
        "PanelProductsController.Archive",
        "PanelProductsController.Unarchive",
        // Tek ekran ürün girişi (29.12): yeni kartın kayıt ucu. Kural Katalog; adet ve yayın kodu eylemin içinde Stok,
        // maliyet Raporlar ister (alanın varlığına göre), yani stok elemanı bugün kartı açıp stok girebildiği kadarını
        // tek istekte yapar. Müşteri, sipariş, ödeme ya da ciro bilgisi göstermiyor.
        "PanelProductsController.CreateComplete",
        // Tek ekran ürün girişi (29.12): kart doğmadan fotoğraf yükleme adresi. Ürün sayfasındaki yükleme adresiyle
        // (PanelProductPhotoController.CreateUploadUrl) aynı kural ve aynı kapsam; veritabanına yazmaz.
        "PanelProductsController.CreateCompletePhotoUploadUrl",

        "PanelProductVariantsController.Create",
        "PanelProductVariantsController.CreateBulk",
        "PanelProductVariantsController.Update",
        "PanelProductVariantsController.Delete",

        // Barkod numarası ayırma: stok elemanı varyant açıp etiket bastığına
        // göre numarayı da alabilmeli — varyant yazma yolları (yukarıdaki
        // Create/CreateBulk/Update) zaten boş barkodu ona doldurup veriyor,
        // bu uç yalnız aynı numarayı KAYDETMEDEN ÖNCE gösteriyor. Yanıtta
        // 10 haneli sayıdan başka bir şey yok; müşteri, sipariş, ödeme ya da
        // ciro bilgisi taşımıyor.
        "PanelBarcodesController.Next",

        // Yayın kodu ürün kartının parçası: stok elemanı kartı açıyorsa
        // yayında söylenecek kodu da yazabilmeli. Uç yalnız ürün + satıcı
        // ekseni değeri + kod taşıyor; müşteri, sipariş, ödeme ya da ciro
        // bilgisi göstermiyor — spec'teki kısıtı ihlal etmiyor.
        "PanelBroadcastCodesController.Get",
        "PanelBroadcastCodesController.Put",

        "PanelProductPhotoController.CreateUploadUrl",
        "PanelProductPhotoController.Attach",
        "PanelProductPhotoController.List",
        "PanelProductPhotoController.Reorder",
        "PanelProductPhotoController.Delete",

        "PanelStockController.Balances",
        // Sayımda satışlardan yalnız iki toplu adet görünür.
        "PanelStockController.CountContext",
        "PanelStockController.Movements",
        "PanelStockController.CreateEntry",
        "PanelStockController.CreateCount",
        "PanelStockController.CreateFullCount",
    ];

    /// <summary>
    /// Y08: stok kapısı ve işareti kalktı, o günün 31 eylemi bölüm kurallarına taşındı (21 <c>catalog</c>, 7
    /// <c>stock</c>, 3 ortak okuma). Göçteki stok elemanı (<c>catalog</c> + <c>stock</c>) bölüm kurallı eylemlerden
    /// listedekilere girer, fazlasına girmez; karar gerçek metadata ve gerçek filtreyle verilir. Ortak oturum kuralları (erişim, ekip, cihaz) bölüm kuralı değildir.
    /// Sonradan eklenen <c>catalog</c> eylemleri listeye ve sayılara bilerek girer; test adı bu yüzden sayı taşımaz.
    /// </summary>
    [Fact]
    public void StokGecisi_EylemlerinTamami()
    {
        typeof(Program).Assembly.GetType("OrderDeck.LicenseServer.Services.Auth.AllowStockStaffAttribute")
            .Should().BeNull("eski stok işareti kaldırıldı; tek kural kaynağı PanelAccess");
        typeof(Program).Assembly.GetType("OrderDeck.LicenseServer.Services.Auth.StockStaffScopeFilter")
            .Should().BeNull("eski stok kapısı kaldırıldı; genel kapı PanelAccessFilter");

        var actions = PanelActions().Where(a => a.Rule.Audience is null).ToList();
        string[] Reached(PanelSection mask) => actions
            .Where(a => IsAllowed(a.Rule, mask))
            .Select(a => a.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        ExpectedOpenEndpoints.Should().HaveCount(33,
            "özgün stok kapsamı 31 eylem ve tek ekran ürün girişinin kayıt ucu ve fotoğraf adresi (29.12)");
        Reached(PanelSection.Catalog | PanelSection.Stock).Should().BeEquivalentTo(ExpectedOpenEndpoints,
            "göçteki stok elemanı listedeki eylemlere girer, fazlasına girmez");
        actions.Where(a => a.Rule.AnyOf == PanelSection.Catalog).Should().HaveCount(23);
        actions.Where(a => a.Rule.AnyOf == PanelSection.Stock).Should().HaveCount(7);
        actions.Where(a => a.Rule.AnyOf == (PanelSection.Catalog | PanelSection.Stock)).Select(a => a.Name)
            .Should().BeEquivalentTo(
            [
                "PanelProductsController.List", "PanelProductsController.Get", "PanelBroadcastCodesController.Get",
            ]);
        Reached(PanelSection.Catalog).Should().HaveCount(26, "23 katalog ve 3 ortak okuma");
        Reached(PanelSection.Stock).Should().HaveCount(10, "7 stok ve 3 ortak okuma");
        Reached(PanelSection.All & ~(PanelSection.Catalog | PanelSection.Stock))
            .Should().NotIntersectWith(ExpectedOpenEndpoints, "katalog ve stok kapalıyken listedekilerin hiçbiri açılmaz");
    }

    private static List<(string Name, PanelAccessAttribute Rule)> PanelActions() =>
        typeof(Program).Assembly.GetTypes()
            .Where(t =>
                t.IsClass
                && !t.IsAbstract
                && t.Namespace == PanelNamespace
                && typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && m.GetCustomAttribute<PanelAccessAttribute>(inherit: false) is not null)
                .Select(m => ($"{t.Name}.{m.Name}", m.GetCustomAttribute<PanelAccessAttribute>(inherit: false)!)))
            .ToList();

    /// <summary>Gerçek filtrenin kararı; kutucuksuz lisanstaki eleman (sürüm şartı yok).</summary>
    private static bool IsAllowed(PanelAccessAttribute rule, PanelSection mask)
    {
        var access = new PanelAccess(false, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), mask, SectionsEnabled: false);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(TenantClaims.PrincipalType, "operator"),
                new Claim(TenantClaims.Sub, access.OperatorId.ToString()!),
                new Claim(TenantClaims.OperatorId, access.OperatorId.ToString()!),
                new Claim(TenantClaims.TenantCustomerId, access.CustomerId.ToString()),
            ], "test")),
        };
        http.Request.Path = "/api/panel/probe";
        http.Features.Set(access);
        var descriptor = new ActionDescriptor { EndpointMetadata = [rule] };
        return PanelAccessFilter.IsAllowed(
            new AuthorizationFilterContext(new ActionContext(http, new RouteData(), descriptor), []));
    }
}
