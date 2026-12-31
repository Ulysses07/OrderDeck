using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>
/// Y08: çalışan uygulamanın bütün panel eylemleri bağımsız tabloyla iki yönlü karşılaştırılır; her eylem tek ve açık
/// bir kurala bağlıdır. Reddedilen istek (bölüm, sahip, sürüm, anonim) yetki kapısında kalır: banka lisans filtresine,
/// model bağlamaya ve eyleme girilmez (<see cref="PanelRouteProbeFilter"/>). İzinli eşleşme gerçek metadata ve gerçek
/// filtreyle, eylem çalıştırılmadan ölçülür. Başarılı iş ve yan etkiler görev testlerindedir (plan Y08 tablosu).
/// </summary>
public sealed class PanelEndpointInventoryTests : IClassFixture<PanelProbeApiFactory>
{
    private const string PanelNamespace = "OrderDeck.LicenseServer.Controllers.Panel";
    private const string OldPanel = "3.3.9";
    private const string Current = OperatorPanelTestKit.MinPanel;

    /// <summary>Beklenen eylem: fiil, rota şablonu, denetleyici.eylem ve tek kural (hedef adı ya da bölüm anahtarları).</summary>
    public sealed record Row(string Verb, string Route, string Action, string Rule);

    /// <summary>
    /// Plan "Uç envanteri" tablosunun bağımsız kopyası; koddan üretilmez. Yeni eylem, kaldırılan eylem veya değişen
    /// kural bu tabloyu da değiştirmeyi gerektirir. Yalnız beş ortak GET birden çok bölüm kabul eder.
    /// </summary>
    public static readonly Row[] Expected =
    [
        new("GET", "api/panel/bank-transfers", "PanelBankTransfersController.List", "payments"),
        new("GET", "api/panel/bank-transfers/count", "PanelBankTransfersController.Count", "payments"),
        new("POST", "api/panel/bank-transfers/customers", "PanelBankTransfersController.Customers", "payments"),
        new("POST", "api/panel/bank-transfers/search", "PanelBankTransfersController.Search", "payments"),
        new("GET", "api/panel/bank-transfers/{id:guid}/requests", "PanelBankTransfersController.Requests", "payments"),
        new("POST", "api/panel/bank-transfers/{id:guid}/decline", "PanelBankTransfersController.Decline", "payments"),
        new("POST", "api/panel/bank-transfers/{id:guid}/dismiss", "PanelBankTransfersController.Dismiss", "payments"),
        new("POST", "api/panel/bank-transfers/{id:guid}/restore", "PanelBankTransfersController.Restore", "payments"),
        new("POST", "api/panel/bank-transfers/{id:guid}/confirm", "PanelBankTransfersController.Confirm", "payments"),
        new("POST", "api/panel/bank-transfers/{id:guid}/revert", "PanelBankTransfersController.Revert", "payments"),

        new("POST", "api/panel/barcodes/next", "PanelBarcodesController.Next", "catalog"),

        new("GET", "api/panel/products/{productId:guid}/broadcast-codes", "PanelBroadcastCodesController.Get", "catalog|stock"),
        new("PUT", "api/panel/products/{productId:guid}/broadcast-codes", "PanelBroadcastCodesController.Put", "stock"),

        new("POST", "api/panel/posts/upload-url", "PanelBroadcastPostsController.CreateUploadUrl", "announcements"),
        new("POST", "api/panel/posts", "PanelBroadcastPostsController.Create", "announcements"),
        new("GET", "api/panel/posts", "PanelBroadcastPostsController.List", "announcements"),
        new("GET", "api/panel/posts/{id:guid}", "PanelBroadcastPostsController.Get", "announcements"),
        new("PUT", "api/panel/posts/{id:guid}", "PanelBroadcastPostsController.Update", "announcements"),
        new("GET", "api/panel/posts/{id:guid}/media-url", "PanelBroadcastPostsController.GetMediaUrl", "announcements"),
        new("POST", "api/panel/posts/{id:guid}/pin", "PanelBroadcastPostsController.Pin", "announcements"),
        new("DELETE", "api/panel/posts/{id:guid}/pin", "PanelBroadcastPostsController.Unpin", "announcements"),
        new("DELETE", "api/panel/posts/{id:guid}", "PanelBroadcastPostsController.Delete", "announcements"),

        new("GET", "api/panel/categories", "PanelCategoriesController.List", "catalog"),
        new("POST", "api/panel/categories", "PanelCategoriesController.Create", "catalog"),
        new("PUT", "api/panel/categories/{id:guid}", "PanelCategoriesController.Update", "catalog"),
        new("PUT", "api/panel/categories/{id:guid}/parent", "PanelCategoriesController.Move", "catalog"),
        new("DELETE", "api/panel/categories/{id:guid}", "PanelCategoriesController.Delete", "catalog"),

        new("GET", "api/panel/customers/{wpfCustomerId:guid}/balance", "PanelCustomerBalanceController.Get", "customers"),
        new("POST", "api/panel/customers/{wpfCustomerId:guid}/balance/refund-full", "PanelCustomerBalanceController.RefundFull", "customers"),
        new("POST", "api/panel/customers/{wpfCustomerId:guid}/balance/refund-net", "PanelCustomerBalanceController.RefundNet", "customers"),
        new("POST", "api/panel/customers/{wpfCustomerId:guid}/balance/manual-adjustment", "PanelCustomerBalanceController.ManualAdjustment", "customers"),
        new("POST", "api/panel/customers/{wpfCustomerId:guid}/balance/transactions/{transactionId:guid}/reverse", "PanelCustomerBalanceController.Reverse", "customers"),

        new("GET", "api/panel/customers", "PanelCustomersController.List", "customers"),
        new("GET", "api/panel/customers/{customerId}", "PanelCustomersController.Get", "customers"),
        new("GET", "api/panel/customers/{wrongId}/username-fix/candidates", "PanelUsernameFixController.Candidates", "customers"),
        new("GET", "api/panel/customers/{wrongId}/username-fix", "PanelUsernameFixController.Preview", "customers"),
        new("POST", "api/panel/customers/{wrongId}/username-fixes", "PanelUsernameFixController.Apply", "customers"),
        new("DELETE", "api/panel/customers/{customerId}/username-aliases/{aliasId}", "PanelUsernameFixController.RemoveAlias", "customers"),

        new("GET", "api/panel/customers/{customerId}/sales-actions", "PanelOffBroadcastSalesController.SalesActions", "orders"),
        new("GET", "api/panel/customers/{customerId}/sale-products", "PanelOffBroadcastSalesController.SaleProducts", "orders"),
        new("POST", "api/panel/customers/{customerId}/off-broadcast-sales", "PanelOffBroadcastSalesController.AddSale", "orders"),
        new("POST", "api/panel/customers/{customerId}/order-cancellations", "PanelOffBroadcastSalesController.CancelOrders", "orders"),

        new("GET", "api/panel/data-controller", "PanelDataControllerController.GetAsync", "OwnerOnly"),
        new("PUT", "api/panel/data-controller", "PanelDataControllerController.PutAsync", "OwnerOnly"),

        new("POST", "api/panel/devices", "PanelDevicesController.Register", "UsableSection"),
        new("DELETE", "api/panel/devices/{token}", "PanelDevicesController.Unregister", "AnyOperator"),
        new("GET", "api/panel/devices", "PanelDevicesController.List", "OwnerOnly"),

        new("GET", "api/panel/netgsm/account", "PanelNetgsmAccountController.GetAsync", "OwnerOnly"),
        new("POST", "api/panel/netgsm/account/iys-mirror", "PanelNetgsmAccountController.StartIysMirrorAsync", "OwnerOnly"),
        new("PUT", "api/panel/netgsm/account", "PanelNetgsmAccountController.SaveAsync", "OwnerOnly"),
        new("GET", "api/panel/netgsm/account/sender-identity", "PanelSmsSenderIdentityController.GetAsync", "OwnerOnly"),
        new("PUT", "api/panel/netgsm/account/sender-identity", "PanelSmsSenderIdentityController.SaveAsync", "OwnerOnly"),

        new("POST", "api/panel/operators", "PanelOperatorsController.Invite", "OwnerOnly"),
        new("GET", "api/panel/operators", "PanelOperatorsController.List", "UsableSection"),
        new("DELETE", "api/panel/operators/{id:guid}", "PanelOperatorsController.Delete", "OwnerOnly"),
        new("PUT", "api/panel/operators/{id:guid}/permissions", "PanelOperatorsController.SetPermissions", "OwnerOnly"),

        new("GET", "api/panel/sessions", "PanelOrdersController.ListSessions", "orders|reports"),
        new("GET", "api/panel/sessions/{sessionId:guid}/orders", "PanelOrdersController.ListOrdersBySession", "orders|reports"),

        new("POST", "api/panel/payment-expectations/allocations/{id:guid}/reverse", "PanelPaymentExpectationsController.ReverseAllocation", "OwnerOnly"),

        new("GET", "api/panel/payments", "PanelPaymentsController.List", "payments"),
        new("POST", "api/panel/payments/{id:guid}/approve", "PanelPaymentsController.Approve", "payments"),
        new("POST", "api/panel/payments/{id:guid}/reject", "PanelPaymentsController.Reject", "payments"),

        new("POST", "api/panel/products/{productId:guid}/photos/upload-url", "PanelProductPhotoController.CreateUploadUrl", "catalog"),
        new("POST", "api/panel/products/{productId:guid}/photos", "PanelProductPhotoController.Attach", "catalog"),
        new("GET", "api/panel/products/{productId:guid}/photos", "PanelProductPhotoController.List", "catalog"),
        new("PUT", "api/panel/products/{productId:guid}/photos/order", "PanelProductPhotoController.Reorder", "catalog"),
        new("DELETE", "api/panel/products/{productId:guid}/photos/{id:guid}", "PanelProductPhotoController.Delete", "catalog"),

        new("POST", "api/panel/products/{productId:guid}/variants", "PanelProductVariantsController.Create", "catalog"),
        new("POST", "api/panel/products/{productId:guid}/variants/bulk", "PanelProductVariantsController.CreateBulk", "catalog"),
        new("PUT", "api/panel/products/{productId:guid}/variants/{id:guid}", "PanelProductVariantsController.Update", "catalog"),
        new("DELETE", "api/panel/products/{productId:guid}/variants/{id:guid}", "PanelProductVariantsController.Delete", "catalog"),

        new("GET", "api/panel/products", "PanelProductsController.List", "catalog|stock"),
        new("GET", "api/panel/products/axis-values", "PanelProductsController.AxisValues", "catalog"),
        new("GET", "api/panel/products/{id:guid}", "PanelProductsController.Get", "catalog|stock"),
        new("POST", "api/panel/products", "PanelProductsController.Create", "catalog"),
        new("PUT", "api/panel/products/{id:guid}", "PanelProductsController.Update", "catalog"),
        new("DELETE", "api/panel/products/{id:guid}", "PanelProductsController.Delete", "catalog"),
        new("POST", "api/panel/products/{id:guid}/archive", "PanelProductsController.Archive", "catalog"),
        new("POST", "api/panel/products/{id:guid}/unarchive", "PanelProductsController.Unarchive", "catalog"),
        new("POST", "api/panel/products/complete", "PanelProductsController.CreateComplete", "catalog"),
        new("POST", "api/panel/products/complete/photo-upload-url", "PanelProductsController.CreateCompletePhotoUploadUrl", "catalog"),

        new("POST", "api/panel/returns/search", "PanelReturnsController.Search", "returns"),
        new("GET", "api/panel/returns/customers/{id:guid}/orders", "PanelReturnsController.Orders", "returns"),
        new("GET", "api/panel/returns/pending-exchanges", "PanelReturnsController.PendingExchanges", "returns"),
        new("POST", "api/panel/returns/pending-exchanges/{id:guid}/close", "PanelReturnsController.CloseExchange", "returns"),
        new("POST", "api/panel/returns", "PanelReturnsController.Save", "returns"),
        new("GET", "api/panel/returns/{batchId:guid}", "PanelReturnsController.Result", "returns"),

        new("GET", "api/panel/search", "PanelSearchController.Search", "customers"),

        new("GET", "api/panel/shipments", "PanelShipmentsController.List", "orders"),

        new("GET", "api/panel/bank-transfers/shipping-steps", "PanelShippingStepsController.List", "payments"),
        new("GET", "api/panel/bank-transfers/shipping-steps/{stepId:guid}/candidates", "PanelShippingStepsController.Candidates", "OwnerOnly"),
        new("POST", "api/panel/bank-transfers/shipping-steps/{stepId:guid}/decide", "PanelShippingStepsController.Decide", "OwnerOnly"),

        new("GET", "api/panel/shopper-code", "PanelShopperCodeController.Get", "OwnerOnly"),
        new("PUT", "api/panel/shopper-code", "PanelShopperCodeController.Set", "OwnerOnly"),

        new("GET", "api/panel/stats", "PanelStatsController.Get", "reports"),

        new("GET", "api/panel/stock/balances", "PanelStockController.Balances", "stock"),
        new("GET", "api/panel/stock/count-context", "PanelStockController.CountContext", "stock"),
        new("GET", "api/panel/stock/movements", "PanelStockController.Movements", "stock"),
        new("POST", "api/panel/stock/entries", "PanelStockController.CreateEntry", "stock"),
        new("POST", "api/panel/stock/counts", "PanelStockController.CreateCount", "stock"),
        new("POST", "api/panel/stock/full-counts", "PanelStockController.CreateFullCount", "stock"),

        new("GET", "api/panel/support-requests", "PanelSupportRequestsController.List", "OwnerOnly"),
        new("POST", "api/panel/support-requests/{id:guid}/issue-temp-password", "PanelSupportRequestsController.IssueTempPassword", "OwnerOnly"),

        new("POST", "api/panel/whatsapp/account/embedded-signup", "PanelWhatsAppAccountController.Complete", "OwnerOnly"),
        new("GET", "api/panel/whatsapp/account", "PanelWhatsAppAccountController.Get", "OwnerOnly"),
        new("DELETE", "api/panel/whatsapp/account", "PanelWhatsAppAccountController.Disconnect", "OwnerOnly"),
        new("GET", "api/panel/whatsapp/account/signup-config", "PanelWhatsAppAccountController.GetSignupConfig", "OwnerOnly"),

        new("GET", "api/panel/whatsapp-approved-templates", "PanelWhatsAppApprovedTemplatesController.List", "whatsapp"),

        new("GET", "api/panel/whatsapp-conversations", "PanelWhatsAppConversationsController.List", "whatsapp"),
        new("GET", "api/panel/whatsapp-conversations/dropped-inbound", "PanelWhatsAppConversationsController.DroppedInbound", "whatsapp"),
        new("GET", "api/panel/whatsapp-conversations/{conversationId:guid}/messages", "PanelWhatsAppConversationsController.Messages", "whatsapp"),
        new("POST", "api/panel/whatsapp-conversations/{conversationId:guid}/send", "PanelWhatsAppConversationsController.Send", "whatsapp"),
        new("POST", "api/panel/whatsapp-conversations/{conversationId:guid}/send-template", "PanelWhatsAppConversationsController.SendTemplate", "whatsapp"),
        new("POST", "api/panel/whatsapp-conversations/{conversationId:guid}/read", "PanelWhatsAppConversationsController.MarkRead", "whatsapp"),
        new("POST", "api/panel/whatsapp-conversations/{conversationId:guid}/labels/{labelId:guid}", "PanelWhatsAppConversationsController.Attach", "whatsapp"),
        new("DELETE", "api/panel/whatsapp-conversations/{conversationId:guid}/labels/{labelId:guid}", "PanelWhatsAppConversationsController.Detach", "whatsapp"),

        new("GET", "api/panel/whatsapp-label-rules", "PanelWhatsAppLabelRulesController.List", "whatsapp"),
        new("PUT", "api/panel/whatsapp-label-rules/{eventKey}", "PanelWhatsAppLabelRulesController.Put", "whatsapp"),

        new("GET", "api/panel/whatsapp-labels", "PanelWhatsAppLabelsController.List", "whatsapp"),
        new("GET", "api/panel/whatsapp-labels/palette", "PanelWhatsAppLabelsController.Palette", "whatsapp"),
        new("POST", "api/panel/whatsapp-labels", "PanelWhatsAppLabelsController.Create", "whatsapp"),
        new("PATCH", "api/panel/whatsapp-labels/{id:guid}", "PanelWhatsAppLabelsController.Update", "whatsapp"),
        new("DELETE", "api/panel/whatsapp-labels/{id:guid}", "PanelWhatsAppLabelsController.Delete", "whatsapp"),

        new("GET", "api/panel/whatsapp-message-templates", "PanelWhatsAppMessageTemplatesController.List", "whatsapp"),
        new("POST", "api/panel/whatsapp-message-templates", "PanelWhatsAppMessageTemplatesController.Create", "whatsapp"),
        new("POST", "api/panel/whatsapp-message-templates/{id}", "PanelWhatsAppMessageTemplatesController.Update", "whatsapp"),
        new("DELETE", "api/panel/whatsapp-message-templates/{id}", "PanelWhatsAppMessageTemplatesController.Delete", "whatsapp"),

        new("GET", "api/panel/whatsapp-templates", "PanelWhatsAppTemplatesController.Get", "whatsapp"),

        new("GET", "api/panel/access", "PanelAccessController.Get", "AnyOperator"),    ];

    private static readonly string[] SharedReads =
    [
        "PanelProductsController.List",
        "PanelProductsController.Get",
        "PanelBroadcastCodesController.Get",
        "PanelOrdersController.ListSessions",
        "PanelOrdersController.ListOrdersBySession",
    ];

    private readonly PanelProbeApiFactory _factory;

    public PanelEndpointInventoryTests(PanelProbeApiFactory factory) => _factory = factory;

    [Fact]
    public void HerPanelEylemiTekKuralli()
    {
        var failures = new List<string>();
        var actual = new List<Row>();
        var outside = new List<string>();
        foreach (var (endpoint, action) in ControllerEndpoints())
        {
            var route = endpoint.RoutePattern.RawText!.Trim('/');
            var name = $"{action.ControllerTypeInfo.Name}.{action.MethodInfo.Name}";
            var rules = endpoint.Metadata.OfType<PanelAccessAttribute>().ToList();
            var inPanelNamespace = action.ControllerTypeInfo.Namespace == PanelNamespace;
            var panelRoute = IsPanelRoute(route);
            if (!panelRoute && !inPanelNamespace)
            {
                if (rules.Count > 0) outside.Add($"{name}:{Describe(rules)}");
                continue;
            }

            if (!inPanelNamespace) failures.Add($"{name}: panel rotası {route} başka ad alanında");
            if (!panelRoute) failures.Add($"{name}: panel denetleyicisinin rotası {route} panel dışında");
            var verbs = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
            if (verbs.Count != 1) failures.Add($"{name}: fiil [{string.Join(",", verbs)}]");
            if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null) failures.Add($"{name}: anonim erişim");
            if (!endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()
                    .Any(a => a.AuthenticationSchemes == "Bearer-Customer"))
                failures.Add($"{name}: Bearer-Customer kimliği istenmiyor");
            if (action.MethodInfo.DeclaringType != action.ControllerTypeInfo.AsType())
                failures.Add($"{name}: eylem {action.MethodInfo.DeclaringType?.Name} sınıfından miras");
            var declared = action.MethodInfo.GetCustomAttributes<PanelAccessAttribute>(inherit: false).Count();
            if (rules.Count != 1 || declared != 1)
                failures.Add($"{name}: metadata'da {rules.Count}, metotta {declared} kural");
            actual.Add(new Row(verbs.Count == 1 ? verbs[0] : string.Join(",", verbs), route, name, Describe(rules)));
        }

        failures.Should().BeEmpty();
        var found = actual.Select(Format).ToList();
        var expected = Expected.Select(Format).ToList();
        found.Should().OnlyHaveUniqueItems();
        expected.Should().OnlyHaveUniqueItems();
        found.Except(expected).Should().BeEmpty("tabloda olmayan eylem, fiil, rota veya genişlemiş kural");
        expected.Except(found).Should().BeEmpty("tablodaki eylem uygulamada yok ya da kuralı değişmiş");
        actual.Should().HaveCount(129,
            "108 mevcut eylem, Y04 erişim okuması, Y09 seçim kaydı, D10 satış işlemleri okuması, D12 satış araması, "
            + "D13 satış ekleme ile toplu iptal, G22 iade müşteri araması, G23 iade seçenekleri, G27 bekleyen not "
            + "listesi ile kapatma, G29 iade kaydı ile sonuç okuması, havale araması (25.12), yazım düzeltmenin gerçek "
            + "hesap araması, önizlemesi, uygulaması ve takma adın Kaldır'ı, gönderici kimliği okuması ile kaydı ve "
            + "tek ekran ürün girişinin kayıt ucu ve fotoğraf adresi (29.12)");
        actual.Where(r => r.Rule.Contains('|')).Select(r => (r.Verb, r.Action))
            .Should().BeEquivalentTo(SharedReads.Select(a => ("GET", a)), "yalnız beş ortak GET birden çok bölüm kabul eder");

        // Panel dışında kural yalnız operatör oturumunun yenileme ve çıkışında; geri kalan her eylem operatöre kapalı.
        outside.Should().BeEquivalentTo(
        [
            "AuthController.OperatorRefresh:AnyOperator",
            "AuthController.OperatorLogout:AnyOperator",
        ]);
    }

    [Fact]
    public async Task RotaRetleri_IsMantiginaGirmez()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await AddLicenseAsync(customerId, enabled: true);
        var operators = new Dictionary<int, HttpClient>();
        foreach (var mask in Expected.SelectMany(r => DeniedMasks(r).Select(d => d.Mask).Concat(AllowedMasks(r))).Distinct())
            operators[mask] = await OperatorClientAsync(licenseId, mask);
        using var anonymous = _factory.CreateClient();

        _factory.Probe.Reset();
        var failures = new List<string>();
        foreach (var row in Expected)
        {
            foreach (var (mask, title) in DeniedMasks(row))
                await ExpectAsync(failures, await SendAsync(operators[mask], row, Current),
                    HttpStatusCode.Forbidden, title, $"{row.Action} · maske {mask}");
            await ExpectAsync(failures, await SendAsync(anonymous, row, Current), HttpStatusCode.Unauthorized, null,
                $"{row.Action} · anonim");
        }
        // Panel dışındaki işaretsiz eylemler 511'li elemana da kapalı.
        foreach (var path in new[] { "/api/v1/me", "/api/v1/me/intake-form" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            await ExpectAsync(failures, await operators[(int)PanelSection.All].SendAsync(request), HttpStatusCode.Forbidden,
                PanelAccessFilter.SectionForbiddenTitle, path);
        }
        failures.Should().BeEmpty();
        _factory.Probe.Snapshot().Should().BeEmpty("reddedilen istek banka filtresine, model bağlamaya ve eyleme girmez");

        // İzinli eşleşme: gerçek kural ve gerçek filtre, eylem çalıştırılmadan.
        var reached = 0;
        foreach (var row in Expected)
        {
            foreach (var mask in AllowedMasks(row))
            {
                await ExpectAsync(failures, await SendAsync(operators[mask], row, Current, stop: true),
                    (HttpStatusCode)PanelRouteProbeFilter.ReachedStatus, null, $"{row.Action} · izinli maske {mask}");
                reached++;
            }
            await ExpectAsync(failures, await SendAsync(owner, row, version: null, stop: true),
                (HttpStatusCode)PanelRouteProbeFilter.ReachedStatus, null, $"{row.Action} · sahip");
            reached++;
        }
        failures.Should().BeEmpty();
        _factory.Probe.Snapshot().Should().HaveCount(reached);
    }

    [Fact]
    public async Task EtkinLisans_GuncellemeReddiOnceGelir()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await AddLicenseAsync(customerId, enabled: true);
        var none = await OperatorClientAsync(licenseId, 0);
        var full = await OperatorClientAsync(licenseId, (int)PanelSection.All);

        _factory.Probe.Reset();
        var failures = new List<string>();
        foreach (var row in Expected)
        foreach (var (who, client) in new[] { ("0", none), ("511", full) })
        foreach (var version in new[] { null, OldPanel })
        {
            // Yetki reddi, banka başlığı ve bozuk gövde sürüm yanıtını değiştirmez.
            var resp = await SendAsync(client, row, version, bankLicense: Guid.NewGuid());
            await ExpectAsync(failures, resp, HttpStatusCode.Conflict, OperatorPanelVersion.ProblemTitle,
                $"{row.Action} · maske {who} · '{version}'");
        }
        failures.Should().BeEmpty();
        _factory.Probe.Snapshot().Should().BeEmpty("sürüm reddi bölüm kararından, banka filtresinden ve bağlamadan önce");

        // Güncel sürümde yetki kararı görünür: bölümsüz elemana yalnız ortak oturum kuralı açık.
        foreach (var row in Expected)
        {
            if (row.Rule == nameof(PanelAudience.AnyOperator))
                await ExpectAsync(failures, await SendAsync(none, row, Current, stop: true),
                    (HttpStatusCode)PanelRouteProbeFilter.ReachedStatus, null, $"{row.Action} · güncel");
            else
                await ExpectAsync(failures, await SendAsync(none, row, Current), HttpStatusCode.Forbidden,
                    row.Rule == nameof(PanelAudience.OwnerOnly)
                        ? PanelAccessFilter.OwnerOnlyTitle
                        : PanelAccessFilter.SectionForbiddenTitle,
                    $"{row.Action} · güncel");
            // Sahip başlıksız, sürüm şartı olmadan kapıdan geçer.
            await ExpectAsync(failures, await SendAsync(owner, row, version: null, stop: true),
                (HttpStatusCode)PanelRouteProbeFilter.ReachedStatus, null, $"{row.Action} · sahip");
        }
        failures.Should().BeEmpty();
        (await owner.GetAsync("/api/panel/access")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await owner.GetAsync("/api/panel/categories")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- tablo ----

    private static string Format(Row r) => $"{r.Verb} {r.Route} → {r.Action} : {r.Rule}";

    private static bool IsPanelRoute(string route) =>
        route == "api/panel" || route.StartsWith("api/panel/", StringComparison.Ordinal);

    private static string Describe(IReadOnlyList<PanelAccessAttribute> rules)
    {
        if (rules.Count != 1) return $"kural×{rules.Count}";
        var rule = rules[0];
        if (rule.Audience is { } audience)
            return Enum.IsDefined(audience) && rule.AnyOf == PanelSection.None ? audience.ToString() : "geçersiz";
        if (rule.AnyOf == PanelSection.None || (rule.AnyOf & ~PanelSection.All) != 0) return "geçersiz";
        return string.Join("|", PanelSections.Keys(rule.AnyOf));
    }

    private static PanelSection Sections(Row row)
    {
        PanelSections.TryParse(row.Rule.Split('|'), out var sections).Should().BeTrue(row.Rule);
        return sections;
    }

    /// <summary>Kuralın reddettiği elemanlar ve başlık: bölümde gerekli bitlerin hepsi eksik, sahipte 511, kullanılabilir
    /// bölümde 0. Altı iade eylemi kurulduğu için (G29) yalnız iade artık kullanılabilir bölümdür. Her elemana açık
    /// kuralda ret örneği yoktur.</summary>
    private static IEnumerable<(int Mask, string Title)> DeniedMasks(Row row) => row.Rule switch
    {
        nameof(PanelAudience.OwnerOnly) => [((int)PanelSection.All, PanelAccessFilter.OwnerOnlyTitle)],
        nameof(PanelAudience.UsableSection) => [(0, PanelAccessFilter.SectionForbiddenTitle)],
        nameof(PanelAudience.AnyOperator) => [],
        _ => [((int)(PanelSection.All & ~Sections(row)), PanelAccessFilter.SectionForbiddenTitle)],
    };

    /// <summary>Kuralı geçen elemanlar: ortak kuralda her bölüm tek başına yeter.</summary>
    private static IEnumerable<int> AllowedMasks(Row row) => row.Rule switch
    {
        nameof(PanelAudience.OwnerOnly) => [],
        nameof(PanelAudience.UsableSection) =>
            [(int)PanelSection.Payments, (int)(PanelSection.Reports | PanelSection.Returns), (int)PanelSection.Returns],
        nameof(PanelAudience.AnyOperator) => [0],
        _ => Enum.GetValues<PanelSection>()
            .Where(s => s is not PanelSection.None and not PanelSection.All && (Sections(row) & s) == s)
            .Select(s => (int)s),
    };

    private IEnumerable<(RouteEndpoint Endpoint, ControllerActionDescriptor Action)> ControllerEndpoints() =>
        _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => (Endpoint: e, Action: e.Metadata.GetMetadata<ControllerActionDescriptor>()))
            .Where(x => x.Action is not null)
            .Select(x => (x.Endpoint, x.Action!));

    // ---- HTTP ----

    private static string PathOf(Row row) =>
        "/" + Regex.Replace(row.Route, @"\{(\w+)(:[^}]*)?\}",
            m => m.Groups[2].Value == ":guid" ? Guid.NewGuid().ToString() : $"p{Guid.NewGuid():N}");

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, Row row, string? version, bool stop = false, Guid? bankLicense = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(row.Verb), PathOf(row));
        if (row.Verb is "POST" or "PUT" or "PATCH")
            request.Content = new StringContent("{", Encoding.UTF8, "application/json");
        if (version is not null) request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, version);
        if (stop) request.Headers.TryAddWithoutValidation(PanelRouteProbeFilter.StopHeader, "1");
        if (bankLicense is { } bank) request.Headers.TryAddWithoutValidation("X-OrderDeck-Bank-License", bank.ToString());
        return await client.SendAsync(request);
    }

    private static async Task ExpectAsync(
        List<string> failures, HttpResponseMessage resp, HttpStatusCode status, string? title, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            if (resp.StatusCode != status)
            {
                failures.Add($"{because}: {(int)resp.StatusCode} (beklenen {(int)status}) {raw}");
                return;
            }
            if (title is null) return;
            var problem = System.Text.Json.JsonSerializer.Deserialize<ProblemDetails>(raw,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            if (problem?.Title != title) failures.Add($"{because}: başlık '{problem?.Title}' (beklenen {title})");
        }
    }

    private async Task<Guid> AddLicenseAsync(Guid customerId, bool enabled)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
            OperatorSectionsEnabledAt = enabled ? now : null,
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>Verilen maskeyle eleman açar ve güncel panelle giriş yapar; istemci varsayılan sürüm başlığı taşımaz.</summary>
    private async Task<HttpClient> OperatorClientAsync(Guid licenseId, int mask)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var secret = $"pw-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, Email = email, Name = Guid.NewGuid().ToString("N"),
                PasswordHash = hasher.Hash(secret), Role = OperatorRoles.Staff, SectionMask = mask,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        using var login = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/operator-login")
        {
            Content = JsonContent.Create(new { email, password = secret }),
        };
        login.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, Current);
        var client = _factory.CreateClient();
        var resp = await client.SendAsync(login);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var token = (await resp.Content.ReadFromJsonAsync<LoginBody>())!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private sealed record LoginBody(string Token);
}
