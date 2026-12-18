using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Tek tahsisin geri alınması (<c>POST /api/panel/payment-expectations/allocations/{id}/reverse</c>; banka havalesi spec'i 2026-10-10
/// §6, §4.2, §5.3, §2.7; S3b planı Görev 14, Karar 17) ve <c>requests</c>'in salt okunur tahsis satırları, InMemory: yalnız sahip
/// (personel 403 <c>owner-only</c>, stok personeli 403), üç hâlde açık, kiracının lisansı değilse ve türü <c>Payment</c> değilse 404;
/// bankadan onaylanmış ödemenin (banka satırı, "Evet" dekontu, otomatik onay) tahsisi 409 <c>use-bank-revert</c>; düz dekont onayının
/// tahsisi geri alınır (<c>ReversedAt</c>, kapsam jetonları, <c>AllocationReversed</c> olayı), istek yeniden açılır ama tahsissiz ödeme
/// yüzünden işaretli ve seçilmemiş gelir; aynı <c>requestId</c> ilk yanıtı alır, geri alınmış tahsiste başka <c>requestId</c> 409
/// <c>stale</c>. Tahsisler gerçek uçlardan kurulur (dekont onayı, "Evet"); yalnız S3b'nin yazmadığı alanlar (otomatik onay, ödemesiz
/// tür, S3b öncesi kaynaksız dekont) tohumlanır. Yarışları <see cref="Services.Bank.ReceiptBankInteractionRelationalTests"/> (SQL Server)
/// sınar. Tohumlar üretilir (kimlik, kullanıcı adı); "enabled" hâlini sınayan her test önce kapının gerçek hâlini iddia eder.
/// </summary>
public sealed class PanelPaymentExpectationsControllerTests : IClassFixture<PanelProbeApiFactory>
{
    private const string Route = "/api/panel/payment-expectations";
    private const string BankLicenseHeader = "X-OrderDeck-Bank-License";
    private const string TransfersRoute = "/api/panel/bank-transfers";
    private const string WpfUserAgent = "OrderDeck-WPF/0.9.14";
    private const string Platform = "instagram";
    private const string OwnerOnlyDetail = "Tahsisi yalnız hesap sahibi geri alabilir.";
    private const string UseBankRevertDetail =
        "Bankadan onaylanmış ödemenin tahsisi yalnız havale onayının geri alınmasıyla geri alınır.";

    private readonly PanelProbeApiFactory _factory;

    public PanelPaymentExpectationsControllerTests(PanelProbeApiFactory factory) => _factory = factory;

    /// <summary>Yalnız sahip (tasarım §6; S3b planı Karar 4, 17; Y08): personel ve stok personeli 403 <c>owner-only</c>, yerleşik ret
    /// metniyle. Sahip kuralı gövde bağlamasından önce gelir: <c>requestId</c>'siz ve bağlanamayan (Guid olmayan <c>requestId</c>)
    /// personel isteği de 403 alır. Sahibin <c>requestId</c> hataları 400 <c>invalid-request</c>: <c>requestId</c> yok ya da boş
    /// Guid. Reddedilen istek hiçbir şey yazmaz (tahsis, kayıt jetonu, olay); sahip 200 alır.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tahsis_geri_almasi_yalniz_sahip_personel_403(bool? matchingHeader)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul: dekont tahsisi bayrak açıkken yazılır");
        var customer = await AddCustomerAsync(license);
        var (record, _, allocation) = await ReceiptAllocationAsync(tenant, license, customer, 300m, DateTimeOffset.UtcNow.AddHours(-1));
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var stock = await OperatorClientAsync(tenant.Client, OperatorRoles.Stock);
        if (matchingHeader is bool matches)
        {
            var header = (matches ? license : Guid.NewGuid()).ToString();
            staff.DefaultRequestHeaders.Add(BankLicenseHeader, header);
            stock.DefaultRequestHeaders.Add(BankLicenseHeader, header);
            tenant.Client.DefaultRequestHeaders.Add(BankLicenseHeader, header);
        }

        var denied = await ExpectProblemAsync(await ReverseRawAsync(staff, allocation.Id, ReverseBody()),
            HttpStatusCode.Forbidden, "owner-only", "personel");
        denied.GetProperty("detail").GetString().Should().Be(OwnerOnlyDetail);
        await ExpectProblemAsync(await ReverseRawAsync(staff, allocation.Id, new { }), HttpStatusCode.Forbidden, "owner-only",
            "requestId'siz personel isteği: sahip sınaması requestId sınamasından önce");
        var unbound = await ExpectProblemAsync(await ReverseRawAsync(staff, allocation.Id, new { requestId = "bozuk" }),
            HttpStatusCode.Forbidden, "owner-only", "bağlanamayan gövde: sahip kuralı bağlamadan önce");
        unbound.TryGetProperty("errors", out _).Should().BeFalse("personel bağlama hatası değil sahip reddi alır");
        (await ExpectProblemAsync(await ReverseRawAsync(stock, allocation.Id, ReverseBody()), HttpStatusCode.Forbidden,
            "owner-only", "stok personeli")).GetProperty("detail").GetString().Should().Be(OwnerOnlyDetail);
        if (matchingHeader == false)
        {
            (await ReverseRawAsync(tenant.Client, allocation.Id, ReverseBody())).StatusCode.Should().Be(HttpStatusCode.NotFound);
            tenant.Client.DefaultRequestHeaders.Remove(BankLicenseHeader);
        }
        foreach (var (why, body) in new (string, object)[]
                 {
                     ("requestId yok", new { }),
                     ("boş requestId", new { requestId = Guid.Empty }),
                 })
            await ExpectProblemAsync(await ReverseRawAsync(tenant.Client, allocation.Id, body), HttpStatusCode.BadRequest,
                "invalid-request", why);
        (await AllocationAsync(allocation.Id)).ReversedAt.Should().BeNull("reddedilen istek yazmaz");
        (await VersionAsync(record)).Should().Be(2, "kapsam jetonu artmaz");
        (await ReversalEventsAsync(license)).Should().BeEmpty("olay yok");

        var reversed = await ReverseOkAsync(tenant.Client, allocation.Id, ReverseBody());

        reversed.AllocationId.Should().Be(allocation.Id);
        (await AllocationAsync(allocation.Id)).ReversedAt.Should().Be(reversed.ReversedAt, "sahip geri alır");
    }

    /// <summary>
    /// Y08: yetkisiz personel isteğinde banka başlığı sorgulanmaz. Doğru, yanlış ve eksik başlık; geçerli, bozuk Guid'li, boş,
    /// bozuk JSON ve desteklenmeyen içerikli gövdeyle her istek 403 <c>owner-only</c> alır, banka lisans filtresine ve model
    /// bağlamaya girmez (yetki kapısından sonraki ilk kaynak filtresine ulaşan istek yok), tahsis yazılmaz. Sahipte başlık doğru
    /// ya da eksikken bağlanamayan gövde 400 <c>ValidationProblem</c>, <c>requestId</c>'siz gövde 400 <c>invalid-request</c>,
    /// uygunsuz içerik 415; yanlış başlık bağlamadan önce 404.
    /// </summary>
    [Fact]
    public async Task BankaBasligi_YetkisizkenSorgulanmaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul: dekont tahsisi bayrak açıkken yazılır");
        var customer = await AddCustomerAsync(license);
        var (record, _, allocation) = await ReceiptAllocationAsync(tenant, license, customer, 300m, DateTimeOffset.UtcNow.AddHours(-1));
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var bodies = new (string Name, string Body, string ContentType)[]
        {
            ("geçerli", $"{{\"requestId\":\"{Guid.NewGuid()}\"}}", "application/json"),
            ("bozuk Guid", "{\"requestId\":\"bozuk\"}", "application/json"),
            ("boş", "", "application/json"),
            ("bozuk JSON", "{", "application/json"),
            ("desteklenmeyen içerik", "{}", "text/plain"),
        };
        var headers = new (string Name, Guid? Value)[] { ("doğru", license), ("yanlış", Guid.NewGuid()), ("eksik", null) };

        _factory.Probe.Reset();
        foreach (var (headerName, header) in headers)
        foreach (var (bodyName, body, contentType) in bodies)
        {
            var problem = await ExpectProblemAsync(await SendReverseAsync(staff, allocation.Id, body, contentType, header),
                HttpStatusCode.Forbidden, "owner-only", $"personel · {headerName} başlık · {bodyName}");
            problem.GetProperty("detail").GetString().Should().Be(OwnerOnlyDetail);
        }
        _factory.Probe.Snapshot().Should().BeEmpty("banka okuyucusu ve model bağlama çağrılmaz");
        (await AllocationAsync(allocation.Id)).ReversedAt.Should().BeNull("yazma yok");
        (await VersionAsync(record)).Should().Be(2, "kapsam jetonu artmaz");
        (await ReversalEventsAsync(license)).Should().BeEmpty("olay yok");

        // Sahip: aynı isteklerde mevcut sıra.
        foreach (var (headerName, header) in headers)
        {
            var wrong = headerName == "yanlış";
            foreach (var (bodyName, body, contentType) in bodies.Where(b => b.Name != "geçerli"))
            {
                var resp = await SendReverseAsync(tenant.Client, allocation.Id, body, contentType, header);
                var json = await resp.Content.ReadAsStringAsync();
                var because = $"sahip · {headerName} başlık · {bodyName}: {json}";
                if (wrong) resp.StatusCode.Should().Be(HttpStatusCode.NotFound, because);
                else if (contentType != "application/json")
                    resp.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType, because);
                else
                {
                    resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, because);
                    using var doc = JsonDocument.Parse(json);
                    doc.RootElement.TryGetProperty("errors", out _).Should().BeTrue($"ValidationProblem · {because}");
                }
            }
            var missingId = await SendReverseAsync(tenant.Client, allocation.Id, "{}", "application/json", header);
            if (wrong) missingId.StatusCode.Should().Be(HttpStatusCode.NotFound, "yanlış başlık bağlamadan önce");
            else await ExpectProblemAsync(missingId, HttpStatusCode.BadRequest, "invalid-request", $"sahip · {headerName}");
        }
        (await AllocationAsync(allocation.Id)).ReversedAt.Should().BeNull("sahibin hatalı istekleri de yazmaz");
    }

    private static async Task<HttpResponseMessage> SendReverseAsync(HttpClient client, Guid allocationId, string body,
        string contentType, Guid? bankLicense)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/allocations/{allocationId}/reverse")
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        };
        if (bankLicense is { } id) request.Headers.Add(BankLicenseHeader, id.ToString());
        return await client.SendAsync(request);
    }

    [Theory]
    [InlineData("application/json", HttpStatusCode.BadRequest)]
    [InlineData("text/plain", HttpStatusCode.UnsupportedMediaType)]
    public async Task Tahsis_Wpf_kapsami_model_baglamasindan_once(string contentType, HttpStatusCode bindingStatus)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        var url = $"{Route}/allocations/{Guid.NewGuid()}/reverse";
        foreach (var (header, expected) in new (Guid?, HttpStatusCode)[]
                 { (null, bindingStatus), (license, bindingStatus), (Guid.NewGuid(), HttpStatusCode.NotFound) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent("{", Encoding.UTF8, contentType),
            };
            if (header is { } id) request.Headers.Add(BankLicenseHeader, id.ToString());

            using var response = await tenant.Client.SendAsync(request);
            response.StatusCode.Should().Be(expected);
        }
    }

    [Fact]
    public async Task Tahsisin_lisansi_baslikla_uyusmazsa_yazim_yok()
    {
        var tenant = await TenantAsync();
        var now = DateTimeOffset.UtcNow;
        var panel = await AddLicenseAsync(tenant.CustomerId, issuedAt: now.AddDays(-2));
        var other = await AddLicenseAsync(tenant.CustomerId, issuedAt: now.AddDays(-1));
        var customer = await AddCustomerAsync(other);
        var record = await AddLeaseInNewStreamAsync(other, customer, 300m, now.AddHours(-4));
        var payment = await AddApprovedPaymentAsync(other, customer, 300m, PaymentSource.Receipt, PaymentApprovalSource.ReceiptHuman);
        var allocation = await SeedAllocationAsync(other, payment, record, 300m);
        var version = await VersionAsync(record);
        var request = ReverseBody();
        tenant.Client.DefaultRequestHeaders.Add(BankLicenseHeader, panel.ToString());

        (await ReverseRawAsync(tenant.Client, allocation, request, WpfUserAgent)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await AllocationAsync(allocation)).ReversedAt.Should().BeNull();
        (await VersionAsync(record)).Should().Be(version);
        (await ReversalEventsAsync(other)).Should().BeEmpty();
        (await ReversalEventsAsync(panel)).Should().BeEmpty();

        tenant.Client.DefaultRequestHeaders.Remove(BankLicenseHeader);
        (await ReverseOkAsync(tenant.Client, allocation, request)).AllocationId.Should().Be(allocation);
    }

    /// <summary>Bankadan onaylanmış ödemenin tahsisi 409 <c>use-bank-revert</c> (tasarım §6: "kargo adımı ve fazla ona bağlıdır",
    /// §11.2; S3b planı Karar 11 a, 17): "Evet"in banka satırı, "Bu dekontu onayla" ile onaylanmış dekont ("Evet" dekontu) ve otomatik
    /// onay (<c>BankAuto</c>, S6'da doğar; tohum) onaylı ve banka kaynaklıdır. Hiçbir şey yazılmaz: tahsis geri alınmamış, kapsam
    /// jetonu aynı, olay yok. Kaynağı boş onaylı dekont (S3b öncesi dekont; tohum) banka kaynaklı sayılmaz: tahsisi geri alınır.</summary>
    [Fact]
    public async Task Banka_onayli_odemenin_tahsisi_409_use_bank_revert_Evet_dekontu_dahil()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul: Evet yalnız enabled'da");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);

        var bankRecord = await AddLeaseInNewStreamAsync(license, customer, 150m, now.AddHours(-9));
        var bankTx = await AddTransferAsync(license, now.AddHours(-6), 150m, customer);
        await ConfirmOkAsync(tenant.Client, bankTx.Id, ConfirmBody(customer, [new RecordToken(bankRecord, 1)]));
        var bankRow = await WithDbAsync(db => db.Payments.AsNoTracking()
            .SingleAsync(p => p.BankTransactionId == bankTx.Id && p.Source == PaymentSource.Bank));
        var bankAllocation = (await AllocationsOfAsync(bankRow.Id)).Should().ContainSingle("ön koşul: Evet'in tahsisi").Subject;

        var evetRecord = await AddLeaseInNewStreamAsync(license, customer, 200m, now.AddHours(-8));
        var evetTx = await AddTransferAsync(license, now.AddHours(-5), 200m, customer);
        var evetReceipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-5.5), 200m, customer);
        await ConfirmOkAsync(tenant.Client, evetTx.Id,
            ConfirmBody(customer, [new RecordToken(evetRecord, 1)], receipt: evetReceipt.Id, receiptStatus: "pending"));
        (await PaymentAsync(evetReceipt.Id)).ApprovalSource.Should().Be(PaymentApprovalSource.BankHuman,
            "ön koşul: Bu dekontu onayla");
        var evetAllocation = (await AllocationsOfAsync(evetReceipt.Id)).Should().ContainSingle("ön koşul: Evet dekontunun tahsisi")
            .Subject;

        var auto = await AddApprovedPaymentAsync(license, customer, 90m, PaymentSource.Bank, PaymentApprovalSource.BankAuto);
        var autoAllocation = await SeedAllocationAsync(license, auto, await AddLeaseInNewStreamAsync(license, customer, 90m,
            now.AddHours(-7)), 90m);
        var legacy = await AddApprovedPaymentAsync(license, customer, 60m, PaymentSource.Receipt, approval: null);
        var legacyRecord = await AddLeaseInNewStreamAsync(license, customer, 60m, now.AddHours(-4));
        var legacyAllocation = await SeedAllocationAsync(license, legacy, legacyRecord, 60m);
        var versionsBefore = await VersionsAsync(bankRecord, evetRecord);

        foreach (var (why, allocation) in new[]
                 {
                     ("banka satırı", bankAllocation.Id), ("Evet dekontu", evetAllocation.Id), ("otomatik onay", autoAllocation),
                 })
        {
            var problem = await ExpectProblemAsync(await ReverseRawAsync(tenant.Client, allocation, ReverseBody()),
                HttpStatusCode.Conflict, "use-bank-revert", why);
            problem.GetProperty("detail").GetString().Should().Be(UseBankRevertDetail, why);
            (await AllocationAsync(allocation)).ReversedAt.Should().BeNull($"{why}: hiçbir şey yazılmaz");
        }
        (await VersionsAsync(bankRecord, evetRecord)).Should().Equal(versionsBefore, "kapsam jetonları aynı");
        (await ReversalEventsAsync(license)).Should().BeEmpty("olay yok");

        var reversed = await ReverseOkAsync(tenant.Client, legacyAllocation, ReverseBody());

        reversed.AllocationId.Should().Be(legacyAllocation, "kaynağı boş dekont (S3b öncesi) banka kaynaklı sayılmaz");
        (await ReversalEventsAsync(license)).Should().ContainSingle().Which.PaymentId.Should().Be(legacy);
    }

    /// <summary>Düz dekont onayının tahsisi geri alınır (tasarım §4.2 son paragrafı, §6, §5.3; S3b planı Karar 17): ödeme onaylı kalır,
    /// tahsis <c>ReversedAt</c> alır (yanıtın anı), tahsisin kapsamının vazgeçilmemiş kayıtlarının jetonu artar (kişinin başka
    /// kapsamdaki kaydınınki aynı), olay <c>AllocationReversed</c>: <c>TxId</c> boş (hareketin kararı değil), ödeme, beklenti, aktör
    /// (sahip, WPF yüzeyi), istek kimliği; <c>DetailsJson</c> yalnız <c>{allocationId, amount}</c>, müşteri ve gerekçe yok. İstek
    /// yeniden açılır (kalan 300) ama yayınından bu yana kişiye tahsissiz ödeme onaylandığı için "ödenmiş görünüyor" işaretli ve
    /// seçilmemiş gelir (havale kalana eşit olsa da); geri alınmış tahsis salt okunur satırlardan düşer.</summary>
    [Fact]
    public async Task Dekont_tahsisi_geri_alinir_istek_acilir_isaretli_secilmemis()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var other = await AddLeaseInNewStreamAsync(license, customer, 120m, now.AddHours(-10));
        var (record, receipt, allocation) = await ReceiptAllocationAsync(tenant, license, customer, 300m, now.AddHours(-2));
        var tx = await AddTransferAsync(license, now.AddHours(-1), 300m, customer);
        var before = await RequestsAsync(tenant.Client, tx.Id, customer);
        before.Rows.Should().ContainSingle(r => r.RecordId == record).Which.Should().BeEquivalentTo(
            new { Remaining = 0m, PaidLooking = true, Selected = false }, "ön koşul: dekont kaydı kapattı");
        before.Allocations.Should().Equal(new BankAllocationRowDto(allocation.Id, record, "payment", 300m,
            before.Rows.Single(r => r.RecordId == record).ScopeKey, now.AddHours(-3)));
        var requestId = Guid.NewGuid();

        tenant.Client.DefaultRequestHeaders.Add(BankLicenseHeader, license.ToString());
        var reversed = await ReverseOkAsync(tenant.Client, allocation.Id, ReverseBody(requestId), WpfUserAgent);

        reversed.AllocationId.Should().Be(allocation.Id);
        (await AllocationAsync(allocation.Id)).ReversedAt.Should().Be(reversed.ReversedAt);
        (await VersionsAsync(record, other)).Should().Equal([3, 1], "yalnız tahsisin kapsamının jetonu artar");
        var paid = await PaymentAsync(receipt.Id);
        (paid.Status, paid.ApprovalSource).Should().Be(
            (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman), "ödeme onaylı kalır");
        var e = (await ReversalEventsAsync(license)).Should().ContainSingle().Subject;
        e.Should().BeEquivalentTo(new
        {
            CreatedAt = reversed.ReversedAt,
            TxId = (Guid?)null,
            PaymentId = (Guid?)receipt.Id,
            ExpectationId = (Guid?)record,
            RelatedPaymentId = (Guid?)null,
            StepId = (Guid?)null,
            ActorKind = BankDecisionActorKind.Owner,
            OperatorId = (Guid?)null,
            Surface = BankDecisionSurface.Wpf,
            ReasonCode = (string?)null,
            RequestId = (Guid?)requestId,
            WpfCustomerId = (Guid?)null,
            AskReasons = (string?)null,
            RuleVersion = BankAutoApproveRule.Version,
        });
        using (var details = JsonDocument.Parse(e.DetailsJson!))
        {
            details.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("allocationId", "amount");
            details.RootElement.GetProperty("allocationId").GetGuid().Should().Be(allocation.Id);
            details.RootElement.GetProperty("amount").GetDecimal().Should().Be(300m);
        }

        var after = await RequestsAsync(tenant.Client, tx.Id, customer);
        after.Rows.Should().ContainSingle(r => r.RecordId == record).Which.Should().BeEquivalentTo(
            new { Remaining = 300m, PaidLooking = true, Selected = false },
            "istek açıldı; tahsissiz onaylı ödeme yüzünden işaretli ve seçilmemiş (§4.2, §5-6(c))");
        after.Allocations.Should().BeEmpty("geri alınmış tahsis salt okunur satır değildir");
    }

    /// <summary>Aynı <c>requestId</c> (tasarım §3; S3b planı Karar 17: idempotens <c>(LicenseId, RequestId)</c> + olayın
    /// <c>allocationId</c>'si): yinelenen istek 200 ve ilk yanıtı alır (aynı geri alma anı), ikinci olay ve jeton artışı yok. Geri
    /// alınmış tahsiste başka <c>requestId</c> 409 <c>stale</c>, hiçbir şey yazılmaz. Aynı <c>requestId</c> başka bir tahsiste ilk yanıt
    /// değildir: o tahsis kendi olayıyla geri alınır.</summary>
    [Fact]
    public async Task Ayni_requestId_200_ikinci_olay_yok_baska_requestId_stale()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var (record, receipt, allocation) = await ReceiptAllocationAsync(tenant, license, customer, 300m, now.AddHours(-3));
        var (otherRecord, otherReceipt, otherAllocation) =
            await ReceiptAllocationAsync(tenant, license, customer, 120m, now.AddHours(-2));
        var requestId = Guid.NewGuid();

        var first = await ReverseOkAsync(tenant.Client, allocation.Id, ReverseBody(requestId));
        var replayed = await ReverseOkAsync(tenant.Client, allocation.Id, ReverseBody(requestId));

        replayed.Should().Be(first, "yinelenen istek ilk yanıtı alır");
        (await ReversalEventsAsync(license)).Should().ContainSingle("ikinci olay yok").Which.RequestId.Should().Be(requestId);
        (await VersionAsync(record)).Should().Be(3, "jeton bir kez arttı");

        await ExpectProblemAsync(await ReverseRawAsync(tenant.Client, allocation.Id, ReverseBody()), HttpStatusCode.Conflict,
            "stale", "geri alınmış tahsiste başka requestId");
        (await ReversalEventsAsync(license)).Should().ContainSingle("409 yazmaz");
        (await VersionAsync(record)).Should().Be(3);
        (await AllocationAsync(allocation.Id)).ReversedAt.Should().Be(first.ReversedAt, "anı ezilmez");

        var other = await ReverseOkAsync(tenant.Client, otherAllocation.Id, ReverseBody(requestId));

        other.AllocationId.Should().Be(otherAllocation.Id, "aynı istek kimliği başka tahsiste ilk yanıt değildir");
        (await ReversalEventsAsync(license)).Select(e => (e.PaymentId, e.RequestId)).Should().BeEquivalentTo(new[]
        {
            ((Guid?)receipt.Id, (Guid?)requestId), ((Guid?)otherReceipt.Id, (Guid?)requestId),
        });
        (await VersionAsync(otherRecord)).Should().Be(3);
    }

    /// <summary>Üç hâlde açık (tasarım §2.7: verilmiş kararı düzelten uçlar ve beklenti uçları; §6): tahsis <c>enabled</c>'da yazılır,
    /// sonra lisans <c>stopped</c> (bağlantı durdurulmuş) ya da <c>off</c> (bayrak kapalı) olur; geri alma yine 200. Kiracının lisansı
    /// değilse (başka kiracının tahsisi) ve bilinmeyen tahsiste 404; türü <c>Payment</c> olmayan tahsis (S5'e dek yazılmaz; tohum) 404.
    /// 404 hiçbir şey yazmaz. Prod yolu (<c>off</c>'ta): bayrağı hiç açılmamış banka lisansında (bağlantılı, <c>Since</c>'siz;
    /// hiçbir lisansta sorular açık değil) dekont onayı tahsis yazmaz, uç verisizdir: her çağrı yazımsız 404.</summary>
    [Theory]
    [InlineData("enabled")]
    [InlineData("stopped")]
    [InlineData("off")]
    public async Task Uc_halde_acik_baska_kiracinin_tahsisi_404(string hal)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul: tahsis enabled'da yazılır");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var (record, _, allocation) = await ReceiptAllocationAsync(tenant, license, customer, 300m, now.AddHours(-2));
        var waived = await SeedAllocationAsync(license, paymentId: null, record: Guid.NewGuid(), 50m,
            PaymentAllocationKind.Waived);
        var stranger = await TenantAsync();
        var strangerLicense = await AddLicenseAsync(stranger.CustomerId);
        var strangerCustomer = await AddCustomerAsync(strangerLicense);
        var (strangerRecord, _, strangerAllocation) =
            await ReceiptAllocationAsync(stranger, strangerLicense, strangerCustomer, 300m, now.AddHours(-2));
        var expected = await SetStateAsync(license, hal);
        (await GateAsync(license)).Should().Be(expected, "ön koşul: {0}", hal);

        foreach (var (why, client, id) in new[]
                 {
                     ("başka kiracının tahsisi", tenant.Client, strangerAllocation.Id),
                     ("kiracının tahsisi başka kiracıdan", stranger.Client, allocation.Id),
                     ("bilinmeyen tahsis", tenant.Client, Guid.NewGuid()),
                     ("türü Payment değil", tenant.Client, waived),
                 })
            (await ReverseRawAsync(client, id, ReverseBody())).StatusCode.Should().Be(HttpStatusCode.NotFound, $"{hal}: {why}");
        (await AllocationAsync(strangerAllocation.Id)).ReversedAt.Should().BeNull("404 yazmaz");
        (await AllocationAsync(waived)).ReversedAt.Should().BeNull();
        (await VersionsAsync(record, strangerRecord)).Should().Equal([2, 2], "404 jeton artırmaz");
        (await ReversalEventsAsync(license)).Should().BeEmpty();
        (await ReversalEventsAsync(strangerLicense)).Should().BeEmpty();

        var reversed = await ReverseOkAsync(tenant.Client, allocation.Id, ReverseBody());

        reversed.AllocationId.Should().Be(allocation.Id, hal);
        (await AllocationAsync(allocation.Id)).ReversedAt.Should().Be(reversed.ReversedAt, hal);
        (await VersionAsync(record)).Should().Be(3, hal);

        if (hal != "off") return;
        var prod = await TenantAsync();
        var prodLicense = await AddLicenseAsync(prod.CustomerId, flag: false);
        (await GateAsync(prodLicense)).Should().Be(BankQuestionState.Off, "ön koşul: prod'daki banka lisansı");
        var prodCustomer = await AddCustomerAsync(prodLicense);
        var prodRecord = await AddLeaseInNewStreamAsync(prodLicense, prodCustomer, 300m, now.AddHours(-3));
        var prodReceipt = await AddReceiptAsync(prodLicense, PaymentStatus.Pending, now.AddHours(-1), 300m, prodCustomer);
        (await ApproveReceiptRawAsync(prod.Client, prodReceipt.Id)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AllocationsOfAsync(prodReceipt.Id)).Should().BeEmpty("prod yolunda dekont onayı tahsis yazmaz (bayrak kapalı)");
        (await VersionAsync(prodRecord)).Should().Be(1);
        (await ReverseRawAsync(prod.Client, Guid.NewGuid(), ReverseBody())).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "uç verisiz: her çağrı 404");
        (await WithDbAsync(db => db.BankDecisionEvents.AsNoTracking().CountAsync(x => x.LicenseId == prodLicense)))
            .Should().Be(0, "yazımsız");
    }

    /// <summary><c>requests</c>'in salt okunur tahsis satırları (tasarım §6 <c>requests</c>, §4.2; S3b planı Görev 6'nın
    /// <see cref="PersonExpectations.Closed"/>'ı telde, Karar 17): kapanmış isteklerin geri alınabilir tahsisleri <c>allocations</c>'ta
    /// (tahsis Id'si, kayıt, tür küçük harf, tutar; yazılış sırasıyla) döner: siparişleri bağlı, listelenmeyen kaydınki de, bağsız
    /// siparişiyle "ödenmiş görünüyor" listede kalan kaydınki de; süresi geçmiş kaydınki dönmez. Aynı alan havale listesinin
    /// önerili satırında da (<c>BankTransferItem.Requests</c>) döner. Teldeki adlar sabit.</summary>
    [Fact]
    public async Task Requests_kapanmis_istegin_tahsisini_salt_okunur_doner()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var (bound, _, boundAllocation) = await ReceiptAllocationAsync(tenant, license, customer, 300m, now.AddHours(-4));
        await BindOrdersAsync(bound);
        var (listed, _, listedAllocation) = await ReceiptAllocationAsync(tenant, license, customer, 200m, now.AddHours(-3));
        var (expired, _, _) = await ReceiptAllocationAsync(tenant, license, customer, 150m, now.AddHours(-2));
        await ExpireAsync(expired);
        var tx = await AddTransferAsync(license, now.AddHours(-1), 175m, customer);

        var requests = await RequestsAsync(tenant.Client, tx.Id, customer);

        var scopes = await WithDbAsync(db => db.PaymentRequestRecords.AsNoTracking()
            .Where(r => r.Id == bound || r.Id == listed).ToDictionaryAsync(r => r.Id, r => r.ScopeKey));
        requests.Allocations.Should().Equal(
            new BankAllocationRowDto(boundAllocation.Id, bound, "payment", 300m, scopes[bound], now.AddHours(-5)),
            new BankAllocationRowDto(listedAllocation.Id, listed, "payment", 200m, scopes[listed], now.AddHours(-4)));
        requests.Rows.Should().ContainSingle(r => r.RecordId == listed).Which.Should().BeEquivalentTo(
            new { Remaining = 0m, PaidLooking = true, Selected = false }, "bağsız siparişiyle listede kalır");
        requests.Rows.Should().NotContain(r => r.RecordId == bound, "siparişleri bağlı kapanmış istek listelenmez");
        requests.Rows.Should().NotContain(r => r.RecordId == expired, "süresi geçmiş kapanmış istek listelenmez");
        var raw = await tenant.Client.GetAsync($"{TransfersRoute}/{tx.Id}/requests?wpfCustomerId={customer:N}");
        using (var doc = JsonDocument.Parse(await raw.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("allocations")[0].EnumerateObject().Select(p => p.Name)
                .Should().Equal("id", "recordId", "kind", "amount", "scopeKey", "requestedAt");

        var list = await tenant.Client.GetFromJsonAsync<BankTransferPage>($"{TransfersRoute}?state=awaiting");
        list!.Items.Should().ContainSingle(i => i.Id == tx.Id).Which.Requests!.Allocations.Should().Equal(requests.Allocations,
            "listenin önerili satırı da önerinin kişisinin salt okunur tahsislerini taşır");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Tenant(HttpClient Client, Guid CustomerId);

    private async Task<Tenant> TenantAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        return new Tenant(client, customerId);
    }

    /// <summary>Kiracının verilen roldeki operatörünü açar, jetonunu taşıyan istemciyi döner. Giriş bilgisi üretilir. Eleman
    /// göçteki gibi rolünün eski bölümleriyle açık seçimle davet edilir; istemci güncel paneldir.</summary>
    private async Task<HttpClient> OperatorClientAsync(HttpClient owner, string role)
    {
        var email = $"op-{Guid.NewGuid():N}@example.com";
        var credential = $"pw-{Guid.NewGuid():N}";
        var permissions = OperatorPanelTestKit.MigratedPermissions(role);
        (await owner.PostAsJsonAsync("/api/panel/operators",
                new { email, name = "Operatör", password = credential, role, permissions }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var client = _factory.CreateClient().WithCurrentPanel();
        var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = credential });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", doc.RootElement.GetProperty("token").GetString());
        return client;
    }

    private async Task WithDbAsync(Func<LicenseDbContext, Task> action)
    {
        using var scope = _factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    private async Task<T> WithDbAsync<T>(Func<LicenseDbContext, Task<T>> read)
    {
        using var scope = _factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    /// <summary>Lisansın gerçek soru hâli, fabrikanın banka ayarıyla.</summary>
    private async Task<BankQuestionState> GateAsync(Guid license)
    {
        using var scope = _factory.Services.CreateScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license, bank,
            CancellationToken.None)).State;
    }

    /// <summary>Kiracının banka lisansı (kaydeder): eşleştirmeye açık bağlantı. Bayrak açıksa (varsayılan) <c>enabled</c>'dır (soru
    /// bayrağı, <c>Since</c> üç gün önce); <paramref name="flag"/> yanlışsa bayrağı hiç açılmamış prod lisansı (<c>Since</c>'siz,
    /// <c>off</c>).</summary>
    private async Task<Guid> AddLicenseAsync(Guid customerId, bool flag = true, DateTimeOffset? issuedAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"LDK-TAHSIS-{Guid.NewGuid():N}", SkuCode = "STD",
                ActivationSlots = 1, IssuedAt = issuedAt ?? now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = flag,
                BankQuestionsSince = flag ? now.AddDays(-3) : null,
            });
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = id, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Lisansı verilen hâle getirir (kaydeder): <c>stopped</c> bağlantıyı durdurur, <c>off</c> bayrağı kapatır (<c>Since</c>
    /// ve bağlantı kalır); <c>enabled</c>'da dokunmaz. Beklenen hâli döner.</summary>
    private async Task<BankQuestionState> SetStateAsync(Guid license, string hal)
    {
        await WithDbAsync(async db =>
        {
            if (hal == "stopped")
                (await db.ObifinConnections.SingleAsync(c => c.LicenseId == license)).Status = ObifinConnectionStatus.Disabled;
            else if (hal == "off")
                (await db.Licenses.SingleAsync(l => l.Id == license)).BankQuestionsEnabled = false;
            await db.SaveChangesAsync();
        });
        return hal switch
        {
            "stopped" => BankQuestionState.Stopped,
            "off" => BankQuestionState.Off,
            _ => BankQuestionState.Enabled,
        };
    }

    private static string NewLetters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Grupsuz müşteri kaydı (kaydeder); kullanıcı adı üretilir.</summary>
    private async Task<Guid> AddCustomerAsync(Guid license)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = Platform, Username = $"alici_{NewLetters(10)}",
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Müşterinin yeni yayınında (istekten bir saat önce başlamış) tek siparişli teslim edilmiş kira (kaydeder): istenen
    /// <paramref name="amount"/>, istekteki fiyat siparişin bugünkü fiyatı, sürüm 1. Kaydın Id'si döner.</summary>
    private async Task<Guid> AddLeaseInNewStreamAsync(Guid license, Guid customer, decimal amount, DateTimeOffset at)
    {
        var stream = Guid.NewGuid();
        var order = Guid.NewGuid();
        var id = Guid.NewGuid();
        var hex = customer.ToString("N");
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
        var personKey = PaymentPersonKey.ForCanonical(customer, null);
        await WithDbAsync(async db =>
        {
            db.StreamSessions.Add(new StreamSession
            {
                Id = stream, LicenseId = license, StartedAt = at.AddHours(-1), UpdatedAt = at.AddHours(-1),
            });
            db.Orders.Add(new Order
            {
                Id = order, LicenseId = license, SessionId = stream, CustomerId = hex, Platform = Platform,
                Username = $"u_{order:N}", Price = amount, AddedAt = at.AddMinutes(-30), PrintedAt = at.AddMinutes(-30),
                UpdatedAt = at.AddMinutes(-30),
            });
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at,
                Version = 1, ProductTotal = amount, TotalBeforeBalance = amount, NetAmount = amount, AppliedAmount = 0m,
                FullyFromBalance = false, RecipientPaysAtRequest = false, LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration,
                FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = license, WpfCustomerId = hex, ScopeKey = scope }],
                RecordOrders = [new PaymentRequestRecordOrder { LicenseId = license, OrderId = order, PriceAtRequest = amount }],
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Düz dekont onayının tahsisi, gerçek uçlardan (Karar 9): müşterinin yeni yayınında tek siparişli kira (istek anı
    /// <paramref name="at"/>'ten bir saat önce) ve aynı tutarlı bekleyen dekont; dekont panelden gövdesiz onaylanır (bayrak açık: kalanı
    /// dekonta eşit tek birim), tahsis dekontun Id'siyle kayda yazılır, kaydın jetonu 2 olur. Kişinin başka açık isteğinin kalanı bu
    /// tutara eşit olmamalı ve aynı tutarda açık soru bulunmamalı (soru kapanışı); çağıranlar bunu sırayla sağlar.</summary>
    private async Task<(Guid Record, Payment Receipt, PaymentExpectationAllocation Allocation)> ReceiptAllocationAsync(Tenant tenant,
        Guid license, Guid customer, decimal amount, DateTimeOffset at)
    {
        var record = await AddLeaseInNewStreamAsync(license, customer, amount, at.AddHours(-1));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, at, amount, customer);
        var approved = await ApproveReceiptRawAsync(tenant.Client, receipt.Id);
        approved.StatusCode.Should().Be(HttpStatusCode.NoContent, await approved.Content.ReadAsStringAsync());
        var allocation = (await AllocationsOfAsync(receipt.Id)).Should().ContainSingle("ön koşul: dekont tahsisi").Subject;
        (allocation.ExpectationId, allocation.Kind, allocation.Amount).Should().Be((record, PaymentAllocationKind.Payment, amount));
        (await VersionAsync(record)).Should().Be(2, "ön koşul: tahsis kapsamın jetonunu artırdı");
        return (record, await PaymentAsync(receipt.Id), allocation);
    }

    /// <summary>Dekont (kaydeder): durum, ödeme anı, tutar ve müşteri; shopper'sız.</summary>
    private async Task<Payment> AddReceiptAsync(Guid license, PaymentStatus status, DateTimeOffset paidAt, decimal amount,
        Guid customer)
    {
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
            PayerName = "", Status = status, WpfCustomerId = customer, CreatedAt = paidAt, UpdatedAt = paidAt.AddMinutes(5),
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>Onaylı ödeme (kaydeder; S3b'nin yazmadığı kaynaklar için tohum): banka satırı (<c>BankAuto</c>, S6) ya da kaynağı boş
    /// dekont (S3b öncesi). Id'si döner.</summary>
    private async Task<Guid> AddApprovedPaymentAsync(Guid license, Guid customer, decimal amount, PaymentSource source,
        PaymentApprovalSource? approval)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-4);
        var txId = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = license, Source = source, Status = PaymentStatus.Approved, ApprovalSource = approval,
                Amount = amount, PaidAt = at, PayerName = "", WpfCustomerId = customer, ApprovedAt = at.AddMinutes(10),
                ReferansNo = source == PaymentSource.Bank ? $"bank:{txId:N}:1" : $"r-{Guid.NewGuid():N}",
                BankTransactionId = source == PaymentSource.Bank ? txId : null, CreatedAt = at, UpdatedAt = at,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Tahsis tohumu (kaydeder; S3b'nin yazmadığı kaynaklar ve türler için): geri alınmamış. Id'si döner.</summary>
    private async Task<Guid> SeedAllocationAsync(Guid license, Guid? paymentId, Guid record, decimal amount,
        PaymentAllocationKind kind = PaymentAllocationKind.Payment)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = id, LicenseId = license, PaymentId = paymentId, ExpectationId = record, Kind = kind, Amount = amount,
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-3),
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gelen hareket ve soru satırı (kaydeder): <c>Awaiting</c>, revizyon 1, öneri <paramref name="proposed"/> (kullanıcı
    /// adı katmanı), kişi düzeyi sürüm.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, DateTimeOffset occurredAt, decimal amount, Guid proposed)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = $"EFT {NewLetters(6)}", TransactionCode = "FT", FetchedAt = occurredAt,
        };
        await WithDbAsync(async db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
                ProposedWpfCustomerId = proposed, Layer = PaymentMatchLayer.UsernameInDescription,
                Confidence = PaymentMatcher.UsernameConfidence, Evidence = "username", Decision = PaymentMatchDecision.Awaiting,
                DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink, MatcherVersion = PaymentMatcher.PersonLevelVersion,
                CreatedAt = occurredAt, UpdatedAt = occurredAt,
            });
            await db.SaveChangesAsync();
        });
        return tx;
    }

    /// <summary>Kaydın siparişlerine adımsız kargo bağı ("Elle gir"; kaydeder).</summary>
    private Task BindOrdersAsync(Guid record) =>
        WithDbAsync(async db =>
        {
            var orderIds = await db.PaymentRequestRecordOrders.Where(o => o.RecordId == record).Select(o => o.OrderId)
                .ToListAsync();
            foreach (var order in await db.Orders.Where(o => orderIds.Contains(o.Id)).ToListAsync())
            {
                order.ShipmentId = Guid.NewGuid();
                order.ShipmentSetAt = DateTimeOffset.UtcNow.AddMinutes(-30);
            }
            await db.SaveChangesAsync();
        });

    /// <summary>Kaydın istek anını süre sınırının ötesine çeker (kaydeder): kayıt süresi geçmiş sayılır.</summary>
    private Task ExpireAsync(Guid record) =>
        WithDbAsync(async db =>
        {
            var r = await db.PaymentRequestRecords.SingleAsync(x => x.Id == record);
            var at = DateTimeOffset.UtcNow.AddDays(-20);
            (r.StartedAt, r.FinishedAt, r.LeaseUntil) = (at, at.AddMinutes(1), at + PaymentRequestLeaseService.LeaseDuration);
            await db.SaveChangesAsync();
        });

    private Task<Payment> PaymentAsync(Guid paymentId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId));

    private Task<PaymentExpectationAllocation> AllocationAsync(Guid allocationId) =>
        WithDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking().SingleAsync(a => a.Id == allocationId));

    private Task<List<PaymentExpectationAllocation>> AllocationsOfAsync(Guid paymentId) =>
        WithDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking().Where(a => a.PaymentId == paymentId).ToListAsync());

    private Task<int> VersionAsync(Guid record) =>
        WithDbAsync(db => db.PaymentRequestRecords.AsNoTracking().Where(r => r.Id == record).Select(r => r.Version).SingleAsync());

    /// <summary>Kayıtların jetonları, verilen sırayla.</summary>
    private async Task<List<int>> VersionsAsync(params Guid[] records)
    {
        var versions = await WithDbAsync(db => db.PaymentRequestRecords.AsNoTracking()
            .Where(r => records.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Version));
        return records.Select(id => versions[id]).ToList();
    }

    /// <summary>Lisansın <c>AllocationReversed</c> olayları, an (eşitlikte Id) sırasıyla.</summary>
    private Task<List<BankDecisionEvent>> ReversalEventsAsync(Guid license) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == license && e.Action == BankDecisionActions.AllocationReversed)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync());

    /// <summary>Dekont onayı, panelin bugünkü gövdesiz isteğiyle (<c>POST /api/panel/payments/{id}/approve</c>).</summary>
    private static Task<HttpResponseMessage> ApproveReceiptRawAsync(HttpClient client, Guid receiptId) =>
        client.PostAsync($"/api/panel/payments/{receiptId}/approve", null);

    /// <summary>"Evet"in gövdesi: müşteri seçicinin hex'iyle, revizyon 1, istek kimliği üretilir; <paramref name="receipt"/> dekont
    /// kolu, <paramref name="receiptStatus"/> dekontun ekranda görülen hâli.</summary>
    private static object ConfirmBody(Guid customer, IReadOnlyList<RecordToken> requests, Guid? receipt = null,
        string? receiptStatus = null) =>
        new
        {
            wpfCustomerId = customer.ToString("N"),
            decisionRevision = 1,
            requestId = Guid.NewGuid(),
            receiptPaymentId = receipt,
            receiptStatus,
            paymentRequests = requests.Select(r => new { id = r.Id, version = r.Version }).ToArray(),
        };

    private static async Task ConfirmOkAsync(HttpClient client, Guid txId, object body)
    {
        var resp = await client.PostAsJsonAsync($"{TransfersRoute}/{txId}/confirm", body);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    private static async Task<BankRequestsDto> RequestsAsync(HttpClient client, Guid txId, Guid customer)
    {
        var resp = await client.GetAsync($"{TransfersRoute}/{txId}/requests?wpfCustomerId={customer:N}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankRequestsDto>())!;
    }

    /// <summary>Tahsis geri almasının gövdesi: istek kimliği verilmezse üretilir.</summary>
    private static object ReverseBody(Guid? requestId = null) => new { requestId = requestId ?? Guid.NewGuid() };

    private static async Task<HttpResponseMessage> ReverseRawAsync(HttpClient client, Guid allocationId, object body,
        string? userAgent = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/allocations/{allocationId}/reverse")
        {
            Content = JsonContent.Create(body),
        };
        if (userAgent is not null) request.Headers.UserAgent.ParseAdd(userAgent);
        return await client.SendAsync(request);
    }

    private static async Task<AllocationReverseResultDto> ReverseOkAsync(HttpClient client, Guid allocationId, object body,
        string? userAgent = null)
    {
        var resp = await ReverseRawAsync(client, allocationId, body, userAgent);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<AllocationReverseResultDto>())!;
    }

    /// <summary>Hata yanıtı: durum ve başlık beklenen; gövde döner.</summary>
    private static async Task<JsonElement> ExpectProblemAsync(HttpResponseMessage resp, HttpStatusCode status, string title,
        string because)
    {
        var json = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(status, $"{because}: {json}");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("title").GetString().Should().Be(title, $"{because}: {json}");
        return doc.RootElement.Clone();
    }
}
