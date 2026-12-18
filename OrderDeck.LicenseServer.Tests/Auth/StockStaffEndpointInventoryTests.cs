using System.Linq;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using OrderDeck.LicenseServer.Services.Auth;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>
/// Stok elemanına AÇIK uçların envanteri (Faz 1a).
///
/// Yalnız açık küme sabitleniyor, panelin tamamı değil: işaretlenmeyen bir uç
/// zaten <b>kapalı</b> doğar (<see cref="StockStaffScopeFilter"/> varsayılan-kapalı),
/// yani unutmanın bedeli güvenli tarafta kalır ve alarma gerek yoktur. Tehlike
/// tek yönlü — <b>genişleme</b>. <c>[AllowStockStaff]</c> yazan biri bu testi
/// kırar ve kararını buraya yazarak bilinçli olarak kaydetmek zorunda kalır.
///
/// Sınıf seviyesinde işaretleme yapı gereği imkânsız
/// (<see cref="AllowStockStaffAttribute"/> yalnız <c>AttributeTargets.Method</c>),
/// bu yüzden burada ayrıca aranmıyor — derleyici zaten geçirmiyor.
/// </summary>
public class StockStaffEndpointInventoryTests
{
    private const string PanelNamespace = "OrderDeck.LicenseServer.Controllers.Panel";

    /// <summary>
    /// Spec (2026-08-07 stok sistemi): stok elemanı "ürün kartı açar, stok girer,
    /// etiket basar; müşteri, sipariş, ödeme ve ciro bilgilerini göremez".
    /// Buraya bir satır eklemeden önce ucun bu cümleyi ihlal etmediğini doğrula.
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
    /// Özgün 31 eylemin dışında geçici olarak açılan uçlar. Bölüm yetkisi planı (Y04): oturumun kendi bölüm
    /// listesini okuduğu ortak GET, bölüm filtresi devreye girene (Y08) kadar stok rolüne bu işaretle açılır.
    /// Yanıt yalnız arayanın kendi bağını ve seçimini taşır; müşteri, sipariş, ödeme ya da ciro bilgisi yok.
    /// Y08 bu listeyi kaldırır; buraya stok kapsamını genişleten bir uç ekleme.
    /// </summary>
    private static readonly string[] TemporaryOpenEndpoints =
    [
        "PanelAccessController.Get",
    ];

    private static string[] DiscoverOpenEndpoints() =>
        typeof(Program).Assembly.GetTypes()
            .Where(t =>
                t.IsClass
                && !t.IsAbstract
                && t.Namespace == PanelNamespace
                && typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m =>
                    !m.IsSpecialName
                    && m.GetCustomAttribute<AllowStockStaffAttribute>(inherit: true) is not null)
                .Select(m => $"{t.Name}.{m.Name}"))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

    [Fact]
    public void Stock_staff_reaches_exactly_the_catalog_endpoints()
    {
        var open = DiscoverOpenEndpoints().Except(TemporaryOpenEndpoints, StringComparer.Ordinal).ToArray();

        ExpectedOpenEndpoints.Should().HaveCount(31, "özgün stok kapsamı 31 eylemdir; geçici izinler ayrı sayılır");
        open.Should().BeEquivalentTo(
            ExpectedOpenEndpoints,
            "stok elemanına açık uç kümesi bilerek sabit tutuluyor. Bu test "
          + "kırıldıysa: [AllowStockStaff] eklediysen, ucun spec'teki 'müşteri, "
          + "sipariş, ödeme ve ciro bilgilerini göremez' kuralını ihlal "
          + "etmediğini doğrula ve ExpectedOpenEndpoints listesine ekle; "
          + "kaldırdıysan listeden çıkar");
    }

    [Fact]
    public void Temporary_open_endpoints_are_separate_from_the_original_scope()
    {
        TemporaryOpenEndpoints.Should().NotIntersectWith(ExpectedOpenEndpoints,
            "geçici izin özgün 31 eylemden birini tekrar saymamalı");
        DiscoverOpenEndpoints().Should().Contain(TemporaryOpenEndpoints,
            "geçici izin listede durup uçtan kalktıysa liste bayattır; ikisini birlikte kaldır");
    }
}
