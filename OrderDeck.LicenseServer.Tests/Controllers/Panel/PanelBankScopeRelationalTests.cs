using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using DomainShopper = OrderDeck.LicenseServer.Domain.Shopper;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Y15: havale ve kargo adımları, elemanın kayıt lisansından bağımsız olarak hesabın mevcut banka kuralıyla seçilen ilk uygun
/// lisansta kalır (<see cref="BankTransferReader.BankLicenseAsync"/>: bağlantılı, <c>Since</c>'li ya da banka ödemeli lisanslardan
/// <c>IssuedAt</c>, ardından Id sırasıyla ilki). <c>X-OrderDeck-Bank-License</c> başlığı yalnız bu seçimi doğrular, lisans seçtirmez:
/// başlıksız ve seçilen lisansın başlığıyla liste, sayaç, müşteri seçici, istekler, kargo listesi, onay, geri alma ve aynı istek
/// kimliğinin tekrarı aynı işi yapar. Diğer lisans, yabancı ya da bilinmeyen başlık 404; diğer lisansın işlemi başlıksız da 404.
/// Aday ve karar elemana kapalıdır (403 <c>owner-only</c>). Sahip <c>payments</c>'ı kapatınca her başlıkta 403.
/// <para>Üç sıra: L1'e bağlı elemanda ilk uygun lisans L2 (L2 sonradan, daha eski <c>IssuedAt</c> ile eklenir), ilk uygun lisans
/// L1'in kendisi (L2 de banka lisansı) ve yalnız L2 uygun (L1 banka lisansı değil).</para>
/// <para>Her adımdan sonra durum bağımsız bir SQL bağlantısından okunur: hareket, karar satırı, ödemeler, banka karar olayları, kargo
/// adımları, kargo dosyaları, tahsisler ve bakiye hareketleri satır satır karşılaştırılır. Fazla ödemeli onay tek ödeme ve tek tahsis
/// yazar (fazlası ödemenin havuzunda kalır, bakiye hareketi yazılmaz); geri alma aynı ödemeyi, tahsisi ve adımı tek kez geri çevirir.
/// Bildirim kayıtçıdan sayılır. Tekrar, yasak istek ve diğer lisans ek etki üretmez; değişenlerin hepsi seçilen banka lisansındadır.
/// Gerçek SQL Server, her sırada ayrı veritabanı.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelBankScopeRelationalTests(SqlServerContainerFixture sql)
{
    private const string Route = "/api/panel/bank-transfers";
    private const string StepsRoute = "/api/panel/bank-transfers/shipping-steps";
    private const string BankLicenseHeader = "X-OrderDeck-Bank-License";
    private const string Platform = "instagram";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Bağımsız bağlantıyla karşılaştırılan tablolar.</summary>
    private static readonly string[] Tables =
    [
        "BankTransactions", "PaymentMatches", "Payments", "BankDecisionEvents", "PaymentShipmentSteps", "Shipments",
        "PaymentExpectationAllocations", "CustomerBalanceTransactions",
    ];

    private enum LicenseOrder
    {
        /// <summary>L1'e bağlı elemanda ilk uygun lisans L2.</summary>
        SecondLicenseFirst,

        /// <summary>İlk uygun lisans elemanın bağlı lisansı L1; L2 de banka lisansı.</summary>
        BoundLicenseFirst,

        /// <summary>Yalnız L2 banka lisansı; L1 değil.</summary>
        SingleBankLicense,
    }

    private sealed record LoginBody(string Token, Guid OperatorId);
    private sealed record Row(string LicenseId, string Text);
    private sealed class Snapshot : Dictionary<string, Dictionary<string, Row>>;
    private sealed record Change(string Table, string Id, string LicenseId);

    [Fact]
    public async Task Banka_BaslikliVeBasliksiz_AyniIsLisansi()
    {
        foreach (var order in Enum.GetValues<LicenseOrder>())
            await RunAsync(order);
    }

    private async Task RunAsync(LicenseOrder order)
    {
        var why = order.ToString();
        var connection = await sql.CreateDatabaseAsync();
        await using var factory = new ScopeFactory(connection);
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();

        var (owner, tenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var now = DateTimeOffset.UtcNow;

        // Lisanslar ve gerçek davet: davet ilk etkin lisansa (L1) bağlar; yalnız ödemeler açık.
        Guid l1, l2;
        HttpClient staff;
        Guid staffId;
        switch (order)
        {
            case LicenseOrder.SecondLicenseFirst:
                l1 = await AddLicenseAsync(factory, tenant, now.AddDays(-2), bank: true);
                (staff, staffId) = await InviteAndLoginAsync(factory, owner, ["payments"]);
                l2 = await AddLicenseAsync(factory, tenant, now.AddDays(-5), bank: true);
                break;
            case LicenseOrder.BoundLicenseFirst:
                l1 = await AddLicenseAsync(factory, tenant, now.AddDays(-2), bank: true);
                l2 = await AddLicenseAsync(factory, tenant, now.AddDays(-1), bank: true);
                (staff, staffId) = await InviteAndLoginAsync(factory, owner, ["payments"]);
                break;
            default:
                l1 = await AddLicenseAsync(factory, tenant, now.AddDays(-2), bank: false);
                l2 = await AddLicenseAsync(factory, tenant, now.AddDays(-1), bank: true);
                (staff, staffId) = await InviteAndLoginAsync(factory, owner, ["payments"]);
                break;
        }
        var (bank, other) = order == LicenseOrder.BoundLicenseFirst ? (l1, l2) : (l2, l1);

        var binding = await WithDbAsync(factory, db => db.OperatorUsers.AsNoTracking().Where(o => o.Id == staffId)
            .Select(o => new { o.LicenseId, o.SectionMask }).SingleAsync());
        (binding.LicenseId, binding.SectionMask).Should().Be((l1, (int)PanelSection.Payments), why);
        (await WithReaderAsync(factory, r => r.BankLicenseAsync(tenant, CancellationToken.None)))
            .Should().Be(bank, $"{why}: hesabın mevcut banka kuralıyla ilk uygun lisans");

        var (_, foreignTenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreign = await AddLicenseAsync(factory, foreignTenant, now.AddDays(-3), bank: true);

        // Seçilen banka lisansı: fazla ödeyen havale (300) ve 200'lük isteği olan, shopper'lı müşteri; ayrı kişide bekleyen adım.
        var customer = await AddCustomerAsync(factory, bank);
        var shopper = await AddShopperLinkAsync(factory, bank, customer);
        var stream = await AddStreamAsync(factory, bank, now.AddHours(-6));
        var lease = await AddLeaseAsync(factory, bank, customer, stream,
            [await AddOrderAsync(factory, bank, customer, stream, 200m)], now.AddHours(-5));
        var tx = await AddTransferAsync(factory, bank, now.AddHours(-1), 300m);
        var step = await AddPendingStepAsync(factory, bank, await AddCustomerAsync(factory, bank), now.AddHours(-2));

        // Diğer lisans ve yabancı hesap: aynı biçimde soru, müşteri ve bekleyen adım.
        var otherCustomer = await AddCustomerAsync(factory, other);
        var otherTx = await AddTransferAsync(factory, other, now.AddHours(-1), 300m);
        var otherStep = await AddPendingStepAsync(factory, other, otherCustomer, now.AddHours(-2));
        var foreignTx = await AddTransferAsync(factory, foreign, now.AddHours(-1), 300m);

        var usernames = await WithDbAsync(factory, db => db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.Id == customer || c.Id == otherCustomer).ToDictionaryAsync(c => c.Id, c => c.Username));
        var none = (string[]?)null;
        var own = new[] { bank.ToString() };
        var wrongHeaders = new (string Name, string[] Values)[]
        {
            ("diğer lisans", [other.ToString()]), ("yabancı", [foreign.ToString()]), ("bilinmeyen", [Guid.NewGuid().ToString()]),
        };

        var initial = await SnapshotAsync(connection);
        var state = initial;

        // 1) Sayaç: iki yolda aynı gövde; yalnız seçilen lisansın sorusu ve adımı sayılır.
        var counts = new List<string>();
        foreach (var header in new[] { none, own })
            counts.Add(await OkAsync(await SendAsync(staff, HttpMethod.Get, $"{Route}/count", header: header), $"{why}: sayaç"));
        counts[1].Should().Be(counts[0], $"{why}: başlıksız ve başlıklı sayaç aynı lisans");
        using (var count = JsonDocument.Parse(counts[0]))
        {
            count.RootElement.GetProperty("awaiting").GetInt32().Should().Be(1, why);
            count.RootElement.GetProperty("shippingPending").GetInt32().Should().Be(1, why);
        }
        state = await ExpectChangesAsync(connection, state, $"{why}: sayaç yazmaz");

        // 2) Liste: yalnız seçilen lisansın sorusu; satır dönen sayfa başına bir okuma denetimi, seçilen lisansta.
        var lists = new List<string>();
        foreach (var header in new[] { none, own })
            lists.Add(await OkAsync(await SendAsync(staff, HttpMethod.Get, $"{Route}?state=awaiting", header: header),
                $"{why}: liste"));
        lists[1].Should().Be(lists[0], $"{why}: başlıksız ve başlıklı liste aynı");
        Ids(lists[0], "items").Should().Equal([tx], why);
        state = await ExpectChangesAsync(connection, state, $"{why}: iki okuma denetimi",
            ("BankDecisionEvents", null, bank), ("BankDecisionEvents", null, bank));

        // 3) Müşteri seçici: seçilen lisansın kaydı bulunur, diğer lisansınki bulunmaz.
        foreach (var header in new[] { none, own })
        {
            var hits = await OkAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/customers",
                new { q = usernames[customer] }, header), $"{why}: seçici");
            JsonSerializer.Deserialize<List<BankCustomerHitDto>>(hits, Web)!.Select(h => h.Id)
                .Should().Equal([customer.ToString("N")], why);
            var otherHits = await OkAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/customers",
                new { q = usernames[otherCustomer] }, header), $"{why}: seçici");
            JsonSerializer.Deserialize<List<BankCustomerHitDto>>(otherHits, Web).Should().BeEmpty(
                $"{why}: diğer lisansın kaydı seçicide yok");
        }

        // 4) İstekler: seçilen lisansın havalesi ve müşterisi iki yolda aynı; diğer lisansın ve yabancının işlemi 404.
        var requests = new List<string>();
        foreach (var header in new[] { none, own })
        {
            requests.Add(await OkAsync(await SendAsync(staff, HttpMethod.Get,
                $"{Route}/{tx}/requests?wpfCustomerId={customer:N}", header: header), $"{why}: istekler"));
            foreach (var (txId, who) in new[] { (otherTx, otherCustomer), (otherTx, customer), (foreignTx, customer), (tx, otherCustomer) })
                await ExpectStatusAsync(await SendAsync(staff, HttpMethod.Get, $"{Route}/{txId}/requests?wpfCustomerId={who:N}",
                    header: header), HttpStatusCode.NotFound, $"{why}: başka lisansın işlemi");
        }
        requests[1].Should().Be(requests[0], $"{why}: başlıksız ve başlıklı istekler aynı");
        JsonSerializer.Deserialize<JsonElement>(requests[0]).GetProperty("rows").EnumerateArray()
            .Select(r => r.GetProperty("recordId").GetGuid()).Should().Equal([lease], why);

        // 5) Kargo listesi: yalnız seçilen lisansın bekleyen adımı; aday ve karar elemana kapalı.
        var stepLists = new List<string>();
        foreach (var header in new[] { none, own })
        {
            stepLists.Add(await OkAsync(await SendAsync(staff, HttpMethod.Get, $"{StepsRoute}?state=pending", header: header),
                $"{why}: kargo listesi"));
            foreach (var id in new[] { step, otherStep })
            {
                await ExpectProblemAsync(await SendAsync(staff, HttpMethod.Get, $"{StepsRoute}/{id}/candidates", header: header),
                    HttpStatusCode.Forbidden, PanelAccessFilter.OwnerOnlyTitle, $"{why}: aday");
                await ExpectProblemAsync(await SendAsync(staff, HttpMethod.Post, $"{StepsRoute}/{id}/decide",
                        new { decision = "hold", stepVersion = 0, requestId = Guid.NewGuid() }, header),
                    HttpStatusCode.Forbidden, PanelAccessFilter.OwnerOnlyTitle, $"{why}: karar");
            }
        }
        stepLists[1].Should().Be(stepLists[0], $"{why}: başlıksız ve başlıklı kargo listesi aynı");
        Ids(stepLists[0], "items").Should().Equal([step], why);
        state = await ExpectChangesAsync(connection, state, $"{why}: seçici, istekler, kargo listesi, aday ve karar yazmaz");

        // 6) Diğer lisans, yabancı ya da bilinmeyen başlık: her uç 404, etkisiz.
        foreach (var (name, values) in wrongHeaders)
            foreach (var (call, send) in Calls(staff, tx, customer, lease, revision: 1, values))
                await ExpectStatusAsync(await send(), HttpStatusCode.NotFound, $"{why}: {name} başlığı, {call}");
        state = await ExpectChangesAsync(connection, state, $"{why}: uyuşmayan başlık hiçbir şey yazmaz");

        // 7) Onay (başlıksız): fazla ödemeli havale tek ödeme, tek tahsis (200; 100 havuzda), tek adım ve tek olay yazar; bakiye
        // hareketi yok; tek bildirim doğru alıcıya. Plandaki "tek hareket" = tek ödeme + tek tahsis; CustomerBalanceTransactions
        // S5'e kadar yazılmaz.
        var confirmId = Guid.NewGuid();
        var confirmBody = ConfirmBody(customer, 1, confirmId, lease);
        var confirmed = await OkAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/{tx}/confirm", confirmBody), $"{why}: onay");
        JsonSerializer.Deserialize<BankDecisionResultDto>(confirmed, Web).Should().Be(new BankDecisionResultDto("approved", 2), why);
        var payment = await WithDbAsync(factory, db => db.Payments.AsNoTracking().SingleAsync(p => p.BankTransactionId == tx));
        state = await ExpectChangesAsync(connection, state, $"{why}: onay",
            ("PaymentMatches", await MatchIdAsync(factory, tx), bank), ("Payments", null, bank), ("BankDecisionEvents", null, bank),
            ("PaymentExpectationAllocations", null, bank), ("PaymentShipmentSteps", null, bank));
        (payment.LicenseId, payment.Amount, payment.Status, payment.ShopperId, payment.WpfCustomerId)
            .Should().Be((bank, 300m, PaymentStatus.Approved, (Guid?)shopper, (Guid?)customer), why);
        var allocation = await WithDbAsync(factory, db => db.PaymentExpectationAllocations.AsNoTracking()
            .SingleAsync(a => a.PaymentId == payment.Id));
        (allocation.ExpectationId, allocation.Amount, allocation.ReversedAt).Should().Be((lease, 200m, (DateTimeOffset?)null),
            $"{why}: fazlası tahsis edilmez");
        var confirmedEvent = await WithDbAsync(factory, db => db.BankDecisionEvents.AsNoTracking()
            .SingleAsync(e => e.TxId == tx && e.Action == BankDecisionActions.Confirmed));
        (confirmedEvent.LicenseId, confirmedEvent.ActorKind, confirmedEvent.OperatorId)
            .Should().Be((bank, BankDecisionActorKind.Staff, (Guid?)staffId), why);
        var push = factory.Push.SentToShoppers.Should().ContainSingle(why).Subject;
        push.ShopperIds.Should().Equal([shopper], why);
        push.Body.Should().Be(PaymentPushTexts.BankPaymentApprovedPushBody, why);

        // Aynı istek kimliği, bu kez başlıkla (yanıtı kaybolmuş istemci): ilk yanıt, ek etki yok.
        (await OkAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/{tx}/confirm", confirmBody, own), $"{why}: tekrar"))
            .Should().Be(confirmed, $"{why}: aynı requestId ilk yanıtı döner");
        // Diğer lisansın ve yabancının havalesi iki yolda 404 (kendi müşterisiyle de, seçilen lisansın müşterisiyle de).
        foreach (var header in new[] { none, own })
        {
            foreach (var (txId, who) in new[] { (otherTx, otherCustomer), (otherTx, customer), (foreignTx, customer) })
                await ExpectStatusAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/{txId}/confirm",
                    ConfirmBody(who, 1, Guid.NewGuid(), null), header), HttpStatusCode.NotFound, $"{why}: başka lisansın onayı");
            // "Hayır" da işlemi lisansla çözer: kimlik tek başına başka lisansın sorusunu kapatamaz.
            foreach (var txId in new[] { otherTx, foreignTx })
                await ExpectStatusAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/{txId}/decline",
                    new { decisionRevision = 1, requestId = Guid.NewGuid() }, header), HttpStatusCode.NotFound,
                    $"{why}: başka lisansın hayır yanıtı");
        }
        state = await ExpectChangesAsync(connection, state, $"{why}: tekrar ve başka lisansın onayı hiçbir şey yazmaz");
        factory.Push.SentToShoppers.Should().HaveCount(1, $"{why}: tekrar bildirim göndermez");

        // Onaydan sonra iki yol yine aynı: kargo listesi ve sayaç.
        var afterSteps = new List<string>();
        foreach (var header in new[] { none, own })
            afterSteps.Add(await OkAsync(await SendAsync(staff, HttpMethod.Get, $"{StepsRoute}?state=pending", header: header),
                $"{why}: kargo listesi"));
        afterSteps[1].Should().Be(afterSteps[0], why);
        var afterCounts = new List<string>();
        foreach (var header in new[] { none, own })
            afterCounts.Add(await OkAsync(await SendAsync(staff, HttpMethod.Get, $"{Route}/count", header: header), why));
        afterCounts[1].Should().Be(afterCounts[0], why);

        // 8) Geri alma (başlıkla; personelin 48 saat penceresinde): ödeme, tahsis, adım ve karar satırı tek kez geri çevrilir.
        var revertId = Guid.NewGuid();
        var revertBody = new { reason = "wrong-customer", decisionRevision = 2, requestId = revertId };
        var reverted = await OkAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/{tx}/revert", revertBody, own),
            $"{why}: geri alma");
        state = await ExpectChangesAsync(connection, state, $"{why}: geri alma",
            ("PaymentMatches", await MatchIdAsync(factory, tx), bank), ("Payments", payment.Id, bank),
            ("BankDecisionEvents", null, bank), ("PaymentExpectationAllocations", allocation.Id, bank),
            ("PaymentShipmentSteps", await WithDbAsync(factory, db => db.PaymentShipmentSteps.AsNoTracking()
                .Where(s => s.PaymentId == payment.Id).Select(s => (Guid?)s.Id).SingleAsync()), bank));
        (await WithDbAsync(factory, db => db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id))).Status
            .Should().Be(PaymentStatus.Rejected, why);
        (await WithDbAsync(factory, db => db.PaymentExpectationAllocations.AsNoTracking().SingleAsync(a => a.Id == allocation.Id)))
            .ReversedAt.Should().NotBeNull($"{why}: tahsis geri alınır");

        // Aynı istek kimliği, bu kez başlıksız: ilk yanıt, ek etki yok; diğer lisansın havalesi 404.
        (await OkAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/{tx}/revert", revertBody), $"{why}: tekrar"))
            .Should().Be(reverted, $"{why}: aynı requestId ilk yanıtı döner");
        foreach (var header in new[] { none, own })
        {
            await ExpectStatusAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/{otherTx}/revert",
                new { reason = "other", decisionRevision = 1, requestId = Guid.NewGuid() }, header), HttpStatusCode.NotFound,
                $"{why}: başka lisansın geri alması");
            foreach (var txId in new[] { otherTx, foreignTx })
                await ExpectStatusAsync(await SendAsync(staff, HttpMethod.Post, $"{Route}/{txId}/decline",
                    new { decisionRevision = 1, requestId = Guid.NewGuid() }, header), HttpStatusCode.NotFound,
                    $"{why}: başka lisansın hayır yanıtı");
        }
        state = await ExpectChangesAsync(connection, state, $"{why}: tekrar ve başka lisansın geri alması hiçbir şey yazmaz");
        factory.Push.SentToShoppers.Should().HaveCount(1, $"{why}: geri alma bildirim göndermez");

        // 9) Sahip seçimi kapatır (gerçek PUT); aynı jetonla her başlıkta her uç 403, etkisiz.
        using (var put = await owner.PutAsJsonAsync($"/api/panel/operators/{staffId}/permissions",
                   new { permissions = Array.Empty<string>(), expectedPermissions = new[] { "payments" } }))
            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        foreach (var (name, values) in wrongHeaders.Prepend(("başlıksız", none!)).Prepend(("seçilen lisans", own)))
        {
            foreach (var (call, send) in Calls(staff, tx, customer, lease, revision: 3, values))
                await ExpectProblemAsync(await send(), HttpStatusCode.Forbidden, PanelAccessFilter.SectionForbiddenTitle,
                    $"{why}: yetkisiz, {name}, {call}");
            await ExpectProblemAsync(await SendAsync(staff, HttpMethod.Get, $"{StepsRoute}/{step}/candidates", header: values),
                HttpStatusCode.Forbidden, PanelAccessFilter.OwnerOnlyTitle, $"{why}: yetkisiz aday, {name}");
            await ExpectProblemAsync(await SendAsync(staff, HttpMethod.Post, $"{StepsRoute}/{step}/decide",
                    new { decision = "hold", stepVersion = 0, requestId = Guid.NewGuid() }, values),
                HttpStatusCode.Forbidden, PanelAccessFilter.OwnerOnlyTitle, $"{why}: yetkisiz karar, {name}");
        }
        state = await ExpectChangesAsync(connection, state, $"{why}: yetkisi kapanmış eleman hiçbir şey yazmaz");
        factory.Push.SentToShoppers.Should().HaveCount(1, why);

        // Baştan sona: değişenlerin hepsi seçilen banka lisansında; diğer lisansta ve yabancı hesapta hiçbir satır değişmedi.
        Changes(initial, state).Should().OnlyContain(c => c.LicenseId == bank.ToString(), $"{why}: yalnız seçilen banka lisansı");
    }

    // ---- HTTP ----

    /// <summary>Yetki ve başlık sınamasında kullanılan çağrılar; yazanlar her seferinde yeni istek kimliğiyle.</summary>
    private static (string Name, Func<Task<HttpResponseMessage>> Send)[] Calls(HttpClient client, Guid tx, Guid customer, Guid lease,
        int revision, string[]? header) =>
    [
        ("sayaç", () => SendAsync(client, HttpMethod.Get, $"{Route}/count", header: header)),
        ("liste", () => SendAsync(client, HttpMethod.Get, $"{Route}?state=awaiting", header: header)),
        ("seçici", () => SendAsync(client, HttpMethod.Post, $"{Route}/customers", new { q = "alici" }, header)),
        ("arama", () => SendAsync(client, HttpMethod.Post, $"{Route}/search", new { q = "alici" }, header)),
        ("istekler", () => SendAsync(client, HttpMethod.Get, $"{Route}/{tx}/requests?wpfCustomerId={customer:N}", header: header)),
        ("kargo listesi", () => SendAsync(client, HttpMethod.Get, $"{StepsRoute}?state=pending", header: header)),
        ("onay", () => SendAsync(client, HttpMethod.Post, $"{Route}/{tx}/confirm",
            ConfirmBody(customer, revision, Guid.NewGuid(), lease), header)),
        ("hayır", () => SendAsync(client, HttpMethod.Post, $"{Route}/{tx}/decline",
            new { decisionRevision = revision, requestId = Guid.NewGuid() }, header)),
        ("geri alma", () => SendAsync(client, HttpMethod.Post, $"{Route}/{tx}/revert",
            new { reason = "other", decisionRevision = revision, requestId = Guid.NewGuid() }, header)),
    ];

    private static object ConfirmBody(Guid customer, int revision, Guid requestId, Guid? record) => new
    {
        wpfCustomerId = customer.ToString("N"),
        decisionRevision = revision,
        requestId,
        paymentRequests = record is { } id ? new object[] { new { id, version = 1 } } : [],
    };

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object? body = null,
        string[]? header = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (header is not null) request.Headers.TryAddWithoutValidation(BankLicenseHeader, header).Should().BeTrue();
        return await client.SendAsync(request);
    }

    private static async Task<string> OkAsync(HttpResponseMessage resp, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{because}: {raw}");
            return raw;
        }
    }

    private static async Task ExpectStatusAsync(HttpResponseMessage resp, HttpStatusCode status, string because)
    {
        using (resp)
            resp.StatusCode.Should().Be(status, $"{because}: {await resp.Content.ReadAsStringAsync()}");
    }

    private static async Task ExpectProblemAsync(HttpResponseMessage resp, HttpStatusCode status, string title, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(status, $"{because}: {raw}");
            using var doc = JsonDocument.Parse(raw);
            doc.RootElement.GetProperty("title").GetString().Should().Be(title, $"{because}: {raw}");
        }
    }

    private static List<Guid> Ids(string raw, string array)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty(array).EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
    }

    /// <summary>Sahip daveti seçimle gönderir; eleman güncel panel başlığıyla giriş yapar. Giriş bilgisi üretilir.</summary>
    private static async Task<(HttpClient Client, Guid OperatorId)> InviteAndLoginAsync(ApiFactory factory, HttpClient owner,
        string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var credential = $"pwd-{Guid.NewGuid():N}";
        using (var invite = await owner.PostAsJsonAsync("/api/panel/operators",
                   new { email, name = "Ekip", password = credential, permissions }))
            invite.StatusCode.Should().Be(HttpStatusCode.Created, await invite.Content.ReadAsStringAsync());
        var client = factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = credential });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var body = (await login.Content.ReadFromJsonAsync<LoginBody>(Web))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.Token);
        return (client, body.OperatorId);
    }

    // ---- bağımsız SQL ----

    /// <summary>Karşılaştırılan tabloların bütün satırları, uygulamanın bağlamından ayrı bir bağlantıyla.</summary>
    private static async Task<Snapshot> SnapshotAsync(string connection)
    {
        var snapshot = new Snapshot();
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        foreach (var table in Tables)
        {
            var rows = new Dictionary<string, Row>();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT * FROM [{table}]";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var columns = Enumerable.Range(0, reader.FieldCount)
                    .Select(i => $"{reader.GetName(i)}={Format(reader.GetValue(i))}");
                rows.Add(Format(reader["Id"]), new Row(Format(reader["LicenseId"]), string.Join(";", columns)));
            }
            snapshot[table] = rows;
        }
        return snapshot;
    }

    private static string Format(object value) => value switch
    {
        DBNull => "∅",
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        byte[] b => Convert.ToHexString(b),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>Eklenen, silinen ya da herhangi bir sütunu değişen satırlar.</summary>
    private static List<Change> Changes(Snapshot before, Snapshot after)
    {
        var changes = new List<Change>();
        foreach (var table in Tables)
        {
            var b = before[table];
            var a = after[table];
            foreach (var id in b.Keys.Union(a.Keys))
            {
                b.TryGetValue(id, out var was);
                a.TryGetValue(id, out var now);
                if (was != now) changes.Add(new Change(table, id, (now ?? was)!.LicenseId));
            }
        }
        return changes;
    }

    /// <summary>Durumu bağımsız bağlantıdan yeniden okur; yalnız beklenen satırlar değişmiş olmalı. Id'si verilen beklenen satır o
    /// satırın değişimidir; Id'siz beklenen satır o tabloya verilen lisansta eklenmiş yeni bir satırdır.</summary>
    private static async Task<Snapshot> ExpectChangesAsync(string connection, Snapshot before, string because,
        params (string Table, Guid? Id, Guid LicenseId)[] expected)
    {
        var after = await SnapshotAsync(connection);
        var changes = Changes(before, after);
        changes.Select(c => (c.Table, c.LicenseId)).Should().BeEquivalentTo(
            expected.Select(e => (e.Table, e.LicenseId.ToString())), because);
        foreach (var e in expected.Where(e => e.Id is not null))
            changes.Should().Contain(c => c.Table == e.Table && c.Id == e.Id!.Value.ToString(), $"{because}: {e.Table}");
        foreach (var table in expected.Where(e => e.Id is null).Select(e => e.Table).Distinct())
            changes.Count(c => c.Table == table && !before[table].ContainsKey(c.Id))
                .Should().Be(expected.Count(e => e.Table == table && e.Id is null), $"{because}: {table} yeni satırlar");
        return after;
    }

    // ---- tohumlar ----

    private static async Task<T> WithDbAsync<T>(ApiFactory factory, Func<LicenseDbContext, Task<T>> read)
    {
        using var scope = factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    private static async Task WithDbAsync(ApiFactory factory, Func<LicenseDbContext, Task> write)
    {
        using var scope = factory.Services.CreateScope();
        await write(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    private static async Task<T> WithReaderAsync<T>(ApiFactory factory, Func<BankTransferReader, Task<T>> read)
    {
        using var scope = factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<BankTransferReader>());
    }

    private static Task<Guid?> MatchIdAsync(ApiFactory factory, Guid tx) =>
        WithDbAsync(factory, db => db.PaymentMatches.AsNoTracking().Where(m => m.BankTransactionId == tx)
            .Select(m => (Guid?)m.Id).SingleAsync());

    /// <summary>Lisans; <paramref name="bank"/> ise sorulara açık banka lisansı (bayrak açık, <c>Since</c>'li, doğrulanmış
    /// bağlantı), değilse bankasız.</summary>
    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId, DateTimeOffset issuedAt, bool bank)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await WithDbAsync(factory, async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = issuedAt, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = bank,
                BankQuestionsSince = bank ? now.AddDays(-3) : null,
            });
            if (bank)
                db.ObifinConnections.Add(new ObifinConnection
                {
                    Id = Guid.NewGuid(), LicenseId = id, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                    Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private static async Task<Guid> AddCustomerAsync(ApiFactory factory, Guid license)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, async db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = Platform, Username = $"alici_{id:N}", UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Müşterinin shopper'ı ve lisanstaki tek bağlantısı; telefon üretilir.</summary>
    private static async Task<Guid> AddShopperLinkAsync(ApiFactory factory, Guid license, Guid customer)
    {
        var now = DateTimeOffset.UtcNow;
        var shopper = new DomainShopper
        {
            Id = Guid.NewGuid(), FullName = "Alici", Phone = TestPhone.NewE164(), Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        await WithDbAsync(factory, async db =>
        {
            db.Shoppers.Add(shopper);
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license, Platform = Platform,
                Username = $"u_{shopper.Id:N}", WpfCustomerId = customer, JoinedAt = now.AddDays(-2),
            });
            await db.SaveChangesAsync();
        });
        return shopper.Id;
    }

    private static async Task<Guid> AddStreamAsync(ApiFactory factory, Guid license, DateTimeOffset startedAt)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, async db =>
        {
            db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = license, StartedAt = startedAt, UpdatedAt = startedAt });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Müşterinin yayındaki basılmış, iptal edilmemiş siparişi.</summary>
    private static async Task<Guid> AddOrderAsync(ApiFactory factory, Guid license, Guid customer, Guid stream, decimal price)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-6);
        await WithDbAsync(factory, async db =>
        {
            db.Orders.Add(new Order
            {
                Id = id, LicenseId = license, SessionId = stream, CustomerId = customer.ToString("N"), Platform = Platform,
                Username = $"u_{id:N}", Price = price, AddedAt = at, PrintedAt = at, UpdatedAt = at,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Teslim edilmiş kira: kişi tek kayıt, istekte kargo kapalı, istenen Σ fiyat; sürüm 1.</summary>
    private static async Task<Guid> AddLeaseAsync(ApiFactory factory, Guid license, Guid owner, Guid stream,
        IReadOnlyList<Guid> orders, DateTimeOffset at)
    {
        var id = Guid.NewGuid();
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
        var hex = owner.ToString("N");
        var personKey = PaymentPersonKey.ForCanonical(owner, null);
        await WithDbAsync(factory, async db =>
        {
            var prices = await db.Orders.Where(o => orders.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Price);
            var total = prices.Values.Sum();
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at,
                Version = 1, ProductTotal = total, TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m,
                FullyFromBalance = false, RecipientPaysAtRequest = false,
                LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration, FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = license, WpfCustomerId = hex, ScopeKey = scope }],
                RecordOrders = orders
                    .Select(o => new PaymentRequestRecordOrder { LicenseId = license, OrderId = o, PriceAtRequest = prices[o] })
                    .ToList(),
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gelen hareket ve bekleyen (<c>Awaiting</c>) soru satırı: revizyon 1, öneri yok.</summary>
    private static async Task<Guid> AddTransferAsync(ApiFactory factory, Guid license, DateTimeOffset occurredAt, decimal amount)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = $"EFT {Guid.NewGuid():N}", TransactionCode = "FT", FetchedAt = occurredAt,
        };
        await WithDbAsync(factory, async db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
                DecidedVia = BankDecisionSurface.Sink, MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = occurredAt,
                UpdatedAt = occurredAt,
            });
            await db.SaveChangesAsync();
        });
        return tx.Id;
    }

    /// <summary>Onaylı ödemenin karar bekleyen kargo adımı (<c>NeedsDecision</c>, <c>OrderSetUnknown</c>): liste ve sayaçta
    /// bekleyen.</summary>
    private static async Task<Guid> AddPendingStepAsync(ApiFactory factory, Guid license, Guid customer, DateTimeOffset at)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, async db =>
        {
            var payment = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = license, Amount = 100m, PaidAt = at, ReferansNo = $"r-{Guid.NewGuid():N}",
                Status = PaymentStatus.Approved, ApprovedAt = at, CreatedAt = at, UpdatedAt = at,
            };
            db.Payments.Add(payment);
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = id, PaymentId = payment.Id, LicenseId = license, CustomerKey = customer.ToString("N"),
                State = PaymentShipmentStepState.NeedsDecision, Reason = PaymentShipmentStepReason.OrderSetUnknown,
                CreatedAt = at, StateChangedAt = at,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gerçek SQL Server; kutucuklu lisansın panel eşiği bağlı, başka varsayılan değişmez.</summary>
    private sealed class ScopeFactory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };
    }
}
