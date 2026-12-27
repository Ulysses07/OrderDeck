using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Pagination;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary><see cref="ApiFactory"/> + bayat besleme eşiği varsayılandan (120 dakika) farklı: sayaç eşiği ayardan okur, sabit
/// yazmaz (S3a planı Karar 17).</summary>
public class BankTransfersApiFactory : ApiFactory
{
    public const int StaleFeedAfterMinutes = 30;

    protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
    {
        ["OrderDeck:Bank:StaleFeedAfterMinutes"] = StaleFeedAfterMinutes.ToString(CultureInfo.InvariantCulture),
        // Y07: davet açık seçimle kutucukları açar; elemanın panel isteği bu eşiği karşılayan başlığı açıkça taşır.
        [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel,
    };
}

/// <summary>
/// Havale listesi, sayacı, "Başka müşteri" seçicisi, seçilen kişinin istekleri ve karar uçları (decline, dismiss, restore)
/// (<c>/api/panel/bank-transfers</c>; banka havalesi spec'i 2026-10-10 §3, §6, §2.7, §4.4, §12; S3a planı Görev 15-17, Karar 5, 6,
/// 16-19), InMemory. Uçlar stok personeline kapalıdır; soru listeleri yalnız <c>enabled</c>'da dolar, Onaylananlar her hâlde açıktır
/// ama <c>enabled</c> değilken yalnız ödeme alanlarıyla döner; hash, RawJson ve gönderen adı hiç dönmez, açıklama maskelidir.
/// Nedenlerin kodları satırdan, metin değişkenleri ve ilk değerlendirmenin dekontu hareketin son <c>Evaluated</c>/<c>Reevaluated</c>
/// olayındandır. Satır dönen liste <c>ListViewed</c> yazar. Panel lisansı kiracının bağlantılı ya da <c>Since</c>'li lisanslarının en
/// eskisidir. Seçici, <c>requests</c> ve karar uçları yalnız <c>enabled</c>'da 200, öbür hâllerde 409 (karar servisi hâli kendi
/// denemesinde de okur; o kol servis doğrudan çağrılarak sınanır); karar uçlarının 409 ayrımı,
/// aynı <c>requestId</c>'nin ilk yanıtı, gerekçe ve not kuralları ve olayın aktörü burada ("Evet"in, <c>confirm</c>, bu ortak
/// kuralları da; kendi kuralları <see cref="BankConfirmTests"/>'te), eşzamanlılıkları
/// <see cref="PanelBankTransferDecisionConcurrencyTests"/>'te (SQL Server). S3b planı Görev 15'in karar anı (yalnız karar olaylarından,
/// Karar 19), geri açmanın öneriyi boşaltması (Karar 23) ve elle eşlenmiş satırın <c>manualCustomer</c>'ı (Karar 2, 18) burada;
/// Onaylananlar'ın banka ödemeleriyle birleşimi ve panel lisansının banka ödemesi kolu <see cref="PanelBankTransfersApprovedTests"/>'te.
/// Tohumlar üretilir (kimlik, kullanıcı adı, ad, IBAN, özet); "enabled" hâlini sınayan her test önce kapının gerçek hâlini
/// (<see cref="BankQuestionGate.ReadAsync"/>) iddia eder.
/// </summary>
public sealed partial class PanelBankTransfersControllerTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers";
    private const string BankLicenseHeader = "X-OrderDeck-Bank-License";
    private const string WpfUserAgent = "OrderDeck-WPF/0.9.14";
    private const string Platform = "instagram";
    private const string YouTube = "youtube";

    private readonly BankTransfersApiFactory _factory;

    public PanelBankTransfersControllerTests(BankTransfersApiFactory factory) => _factory = factory;

    /// <summary>Uçlar <c>payments</c> ister (§6, Y08): <c>payments</c>'ı olmayan stok personeli listede, aramada, sayaçta, seçicide,
    /// <c>requests</c>'te ve "Evet"te (<c>confirm</c>) 403 <c>section-forbidden</c> alır; personel ve sahip 200 (seçici, <c>requests</c> ve
    /// <c>confirm</c> karar ucudur: lisans <c>enabled</c>; <c>confirm</c> her çağrıda yeni bir soruya).
    /// Uyuşmayan başlık yalnız yetkili rollerin yanıtını 404 yapar.</summary>
    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.NotFound)]
    public async Task Stok_personeli_403_personel_ve_sahip_200_veya_kapsam_disinda_404(
        bool? matchingHeader, HttpStatusCode authorizedStatus)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul: seçici ve requests yalnız enabled'da 200");
        var username = NewUsername();
        var customer = await AddCustomerAsync(license, username);
        var tx = await AddTxAsync(license, DateTimeOffset.UtcNow.AddHours(-1));
        var stock = await OperatorClientAsync(tenant.Client, OperatorRoles.Stock);
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);

        await CheckRoleAsync(stock.Client, HttpStatusCode.Forbidden);
        await CheckRoleAsync(staff.Client, authorizedStatus);
        await CheckRoleAsync(tenant.Client, authorizedStatus);

        async Task CheckRoleAsync(HttpClient client, HttpStatusCode expected)
        {
            if (matchingHeader is bool matches)
                client.DefaultRequestHeaders.Add(BankLicenseHeader, (matches ? license : Guid.NewGuid()).ToString());

            var question = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1));
            var calls = new (string Name, Func<Task<HttpResponseMessage>> Send)[]
            {
                ("count", () => client.GetAsync($"{Route}/count")),
                ("awaiting", () => client.GetAsync($"{Route}?state=awaiting")),
                ("approved", () => client.GetAsync($"{Route}?state=approved")),
                ("search", () => TransferSearchRawAsync(client, username)),
                ("customers", () => CustomersRawAsync(client, username)),
                ("requests", () => RequestsRawAsync(client, tx.Id, customer)),
                ("confirm", () => DecisionRawAsync(client, question.Id, "confirm", revision: 1, customer: customer)),
            };
            foreach (var (name, send) in calls)
            {
                using var response = await send();
                response.StatusCode.Should().Be(expected, name);
                if (expected == HttpStatusCode.Forbidden)
                    (await TitleAsync(response)).Should().Be("section-forbidden", name);
            }

            if (expected == HttpStatusCode.OK) return;
            if (expected == HttpStatusCode.Forbidden)
            {
                // Y08: bölüm reddi yetki aşamasındadır, bozuk gövde bağlanmadan 403 alır.
                using var invalid = await client.PostAsync($"{Route}/{tx.Id}/confirm",
                    new StringContent("{", Encoding.UTF8, "application/json"));
                invalid.StatusCode.Should().Be(HttpStatusCode.Forbidden);
                (await TitleAsync(invalid)).Should().Be("section-forbidden");
            }

            var row = await RowAsync(question.Id);
            (row.Decision, row.DecisionRevision).Should().Be((PaymentMatchDecision.Awaiting, 1));
            (await BankPaymentsAsync(question.Id)).Should().BeEmpty();
            (await WithDbAsync(db => db.BankDecisionEvents.AnyAsync(e => e.LicenseId == license))).Should().BeFalse();
            (await WithDbAsync(db => db.PaymentExpectationAllocations.AnyAsync(a => a.LicenseId == license))).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(null, HttpStatusCode.BadRequest)]
    [InlineData("application/json", HttpStatusCode.BadRequest)]
    [InlineData("text/plain", HttpStatusCode.UnsupportedMediaType)]
    public async Task Havale_Wpf_kapsami_model_baglamasindan_once(string? contentType, HttpStatusCode bindingStatus)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        foreach (var (header, expected) in new (Guid?, HttpStatusCode)[]
                 { (null, bindingStatus), (license, bindingStatus), (Guid.NewGuid(), HttpStatusCode.NotFound) })
        {
            using var request = contentType is null
                ? new HttpRequestMessage(HttpMethod.Get, $"{Route}?state=awaiting&take=gecersiz")
                : new HttpRequestMessage(HttpMethod.Post, $"{Route}/{Guid.NewGuid()}/confirm")
                {
                    Content = new StringContent("{", Encoding.UTF8, contentType),
                };
            if (header is { } id) request.Headers.Add(BankLicenseHeader, id.ToString());

            using var response = await tenant.Client.SendAsync(request);
            response.StatusCode.Should().Be(expected);
        }
    }

    [Theory]
    [InlineData("ayni-kiraci")]
    [InlineData("baska-kiraci")]
    [InlineData("bankasiz")]
    [InlineData("bozuk")]
    [InlineData("bos-guid")]
    [InlineData("coklu")]
    public async Task Wpf_basligi_uyusmazsa_liste_ve_mutasyon_404(string header)
    {
        var tenant = await TenantAsync();
        var stranger = await TenantAsync();
        var now = DateTimeOffset.UtcNow;
        var panel = await AddLicenseAsync(tenant.CustomerId, issuedAt: now.AddDays(-2));
        var other = await AddLicenseAsync(tenant.CustomerId, issuedAt: now.AddDays(-1));
        var foreign = await AddLicenseAsync(stranger.CustomerId);
        var bankless = await AddLicenseAsync(tenant.CustomerId, flag: false, withSince: false, connection: null);
        var tx = await AddTransferAsync(panel, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        var username = NewUsername();
        var customer = await AddCustomerAsync(panel, username);
        var headers = header switch
        {
            "ayni-kiraci" => new[] { other.ToString() },
            "baska-kiraci" => [foreign.ToString()],
            "bankasiz" => [bankless.ToString()],
            "bozuk" => ["gecersiz"],
            "bos-guid" => [Guid.Empty.ToString()],
            _ => [panel.ToString(), panel.ToString()],
        };
        tenant.Client.DefaultRequestHeaders.TryAddWithoutValidation(BankLicenseHeader, headers).Should().BeTrue();

        (await tenant.Client.GetAsync($"{Route}?state=awaiting")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await tenant.Client.GetAsync($"{Route}/count")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await TransferSearchRawAsync(tenant.Client, username)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await CustomersRawAsync(tenant.Client, username)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await RequestsRawAsync(tenant.Client, tx.Id, customer)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await DecisionRawAsync(tenant.Client, tx.Id, "confirm", revision: 1, customer: customer, userAgent: WpfUserAgent))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        var row = await RowAsync(tx.Id);
        (row.Decision, row.DecisionRevision).Should().Be((PaymentMatchDecision.Awaiting, 1));
        (await BankPaymentsAsync(tx.Id)).Should().BeEmpty();
        (await WithDbAsync(db => db.BankDecisionEvents.AnyAsync(e => e.LicenseId == panel))).Should().BeFalse();
        (await WithDbAsync(db => db.PaymentExpectationAllocations.AnyAsync(a => a.LicenseId == panel))).Should().BeFalse();
    }

    [Fact]
    public async Task Bos_Wpf_basligi_listeyi_kapatir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        await AddTransferAsync(license, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1));

        // İstemci taşıyıcısı boş başlığı düşürür. Başlığı sunucunun istek bağlamına doğrudan yerleştir.
        var result = await _factory.Server.SendAsync(context =>
        {
            context.Request.Scheme = "https";
            context.Request.Method = HttpMethods.Get;
            context.Request.Path = Route;
            context.Request.QueryString = new QueryString("?state=awaiting");
            context.Request.Headers.Authorization = tenant.Client.DefaultRequestHeaders.Authorization!.ToString();
            context.Request.Headers[BankLicenseHeader] = new StringValues(new[] { string.Empty });
        });

        result.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await WithDbAsync(db => db.BankDecisionEvents.AnyAsync(e => e.LicenseId == license))).Should().BeFalse();
    }

    /// <summary><c>enabled</c> değilken (§2.7): soru listeleri boş sayfa döner (409 yalnız karar uçlarında), Onaylananlar açık ama
    /// yalnız ödeme alanlarıyla (açıklama, maskeli IBAN, öneri, nedenler, adaylar ve istekler yok); sayaçta <c>enabled</c> yanlış,
    /// soru sayıları 0, <c>revertable</c> hâlden bağımsız. Okuma denetimi (Karar 18, §12) hâlden bağımsızdır: satır dönen Onaylananlar
    /// tek <c>ListViewed</c> yazar (müşteri ödemesinin tutarı ve anı gösterildi), boş soru listeleri yazmaz.</summary>
    [Theory]
    [InlineData("off")]
    [InlineData("stopped")]
    public async Task Enabled_degilken_soru_listeleri_bos_approved_yalniz_odeme_alanlariyla(string hal)
    {
        var tenant = await TenantAsync();
        var stopped = hal == "stopped";
        var license = await AddLicenseAsync(tenant.CustomerId, flag: stopped,
            connection: stopped ? ObifinConnectionStatus.Disabled : ObifinConnectionStatus.Verified);
        (await GateAsync(license)).Should().Be(stopped ? BankQuestionState.Stopped : BankQuestionState.Off, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license, NewUsername());
        var iban = BankHasherTests.TestIban();
        await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), row: m =>
        {
            m.ProposedWpfCustomerId = customer;
            m.Layer = PaymentMatchLayer.UsernameInDescription;
            m.AskReasons = nameof(BankAskReason.UsernameOnly);
        });
        await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-2));
        await AddTransferAsync(license, PaymentMatchDecision.Dismissed, now.AddHours(-1),
            row: m => m.DismissReason = BankDismissReason.Refund);
        var decidedAt = now.AddHours(-4);
        var closed = await AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, now.AddHours(-5),
            tx: t =>
            {
                t.Description = $"HAVALE {iban}";
                t.CounterpartyIbanMasked = BankHasher.MaskIban(iban);
            },
            row: m =>
            {
                m.DecidedAt = decidedAt;
                m.Status = PaymentMatchStatus.ConfirmedByHuman;
                m.ProposedWpfCustomerId = customer;
                m.Layer = PaymentMatchLayer.UsernameInDescription;
                m.AskReasons = nameof(BankAskReason.UsernameOnly);
            });

        foreach (var state in new[] { "awaiting", "unmatched", "dismissed" })
        {
            var page = await ListAsync(tenant.Client, state);
            page.Items.Should().BeEmpty(state);
            page.NextCursor.Should().BeNull(state);
        }
        (await ListViewedAsync(license)).Should().BeEmpty("boş soru listeleri okuma denetimi yazmaz");
        var approved = (await ListAsync(tenant.Client, "approved")).Items.Should().ContainSingle().Subject;
        approved.Should().BeEquivalentTo(new BankTransferItem(closed.Id, 1, "closedbyreceipt", closed.Amount, closed.OccurredAt,
            IbanMasked: null, Description: null, DescriptionPurged: false, Proposal: null, ManualCustomer: null, Layer: null,
            Candidates: [], AskReasons: [], Requests: null, DismissReason: null, DecidedAt: decidedAt, ApprovalSource: null,
            ApprovedBy: null, PaymentId: null, Customer: null, TransactionDeleted: false, ShipmentState: null, ShipmentReason: null,
            ShipmentDifference: null));
        var viewed = (await ListViewedAsync(license))
            .Should().ContainSingle("enabled değilken de satır dönen Onaylananlar okuma denetimi yazar (Karar 18)").Subject;
        viewed.Should().BeEquivalentTo(new
        {
            TxId = (Guid?)null,
            ReasonCode = "approved",
            ActorKind = BankDecisionActorKind.Owner,
            OperatorId = (Guid?)null,
            Surface = BankDecisionSurface.Panel,
        });
        TxIdsOf(viewed).Should().Equal(closed.Id);
        (await CountAsync(tenant.Client)).Should().Be(new BankCountDto(Enabled: false, Stopped: stopped, Revertable: true,
            Awaiting: 0, Unmatched: 0, LastBankDataAt: null, StuckCount: 0, ShippingPending: 0, FeedStale: false));
    }

    /// <summary>Soru listeleri (<c>awaiting</c>, <c>unmatched</c>, <c>dismissed</c>) en yeniden (<c>OccurredAt</c> azalan, eşitlikte
    /// hareket Id'si azalan; sahibin kararı 25.12) <c>TickCursor</c> imleciyle sayfalanır: sayfa sınırı eşit anlı iki havalenin
    /// arasına düşer, kayıp ve tekrar yok. Başka hâlin ve başka kiracının satırı, en yenilerin arasına düşse de gelmez. Alanlar §6'nın
    /// listesidir: gönderen adı, IBAN ve vergi özeti ve RawJson yanıtta yoktur (ne alan adı ne değer), açıklama maskeli, IBAN yalnız
    /// maske. Silinmiş müşteriyi gösteren önerinin kullanıcı adı dönmez, Id'si ve platformu döner: silme projeksiyonda kullanıcı adını
    /// korur (tasarım §12; plan dışı kol, koruma). Çözülemeyen imleç (biçimi bozuk ya da anı <c>DateTimeOffset</c> aralığı dışında, ör.
    /// <c>-1|…</c>) baştan başlar, 500 değil. Geçersiz ya da eksik <c>state</c> 400 <c>invalid-state</c>.</summary>
    [Theory]
    [InlineData("awaiting")]
    [InlineData("unmatched")]
    [InlineData("dismissed")]
    public async Task Soru_listeleri_en_yeniden_imlecle_sayfalanir_hash_RawJson_ad_donmez(string state)
    {
        var decision = Enum.Parse<PaymentMatchDecision>(state, ignoreCase: true);
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var iban = BankHasherTests.TestIban();
        var payerName = $"Gonderen {NewLetters(8)}";
        var ibanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var taxIdHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var rawMarker = $"raw-{Guid.NewGuid():N}";
        var description = $"HAVALE {iban} {NewLetters(6)}";
        // Önerinin müşterisi silinmiş: kimlik kuralının ulaşmadığı satır (ör. silme ∥ değerlendirme penceresi, Karar 20).
        var purgedUsername = NewUsername();
        var purged = await AddCustomerAsync(license, purgedUsername);
        await WithDbAsync(async db =>
        {
            var projection = await db.WpfCustomerProjections.SingleAsync(c => c.Id == purged);
            projection.MarkPurged(now);
            await db.SaveChangesAsync();
            (projection.PurgedAt, projection.Username).Should().Be(((DateTimeOffset?)now, purgedUsername),
                "ön koşul: silme kullanıcı adını korur");
        });
        var newest = await AddTransferAsync(license, decision, now.AddHours(-1), tx: t =>
        {
            t.Description = description;
            t.CounterpartyIbanMasked = BankHasher.MaskIban(iban);
            t.CounterpartyIbanHash = ibanHash;
            t.CounterpartyIbanHashValid = true;
            t.CounterpartyName = payerName;
            t.CounterpartyTaxIdHash = taxIdHash;
            t.RawJson = $"{{\"marker\":\"{rawMarker}\"}}";
        }, row: m =>
        {
            m.ProposedWpfCustomerId = purged;
            m.Layer = PaymentMatchLayer.UsernameInDescription;
        });
        var tieAt = now.AddHours(-3);
        var tied = new[]
        {
            await AddTransferAsync(license, decision, tieAt),
            await AddTransferAsync(license, decision, tieAt),
        }.OrderByDescending(t => t.Id).ToList();
        var oldest = await AddTransferAsync(license, decision, now.AddHours(-5));
        // Başka hâlin ve başka kiracının satırları en yenilerin arasında: süzgeç tutmasaydı ilk sayfaya girerlerdi.
        foreach (var other in new[] { PaymentMatchDecision.Awaiting, PaymentMatchDecision.Unmatched, PaymentMatchDecision.Dismissed }
                     .Where(d => d != decision))
            await AddTransferAsync(license, other, now.AddMinutes(-30));
        var stranger = await AddLicenseAsync((await TenantAsync()).CustomerId);
        await AddTransferAsync(stranger, decision, now.AddMinutes(-20));

        var firstResponse = await SendAsync(tenant.Client, $"{Route}?state={state}&take=2");
        var body = await firstResponse.Content.ReadAsStringAsync();
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var first = JsonSerializer.Deserialize<BankTransferPage>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        first.Items.Select(i => i.Id).Should().Equal(newest.Id, tied[0].Id);
        first.NextCursor.Should().Be(TickCursor.Encode(tieAt, tied[0].Id), "imleç sayfanın son satırının anı ve Id'si");
        var second = await ListAsync(tenant.Client, state, cursor: first.NextCursor, take: 2);
        second.Items.Select(i => i.Id).Should().Equal(tied[1].Id, oldest.Id);
        second.NextCursor.Should().BeNull("son sayfa");
        foreach (var unreadable in new[] { $"-1|{Guid.NewGuid():N}", $"{long.MaxValue}|{Guid.NewGuid():N}", "bogus" })
            (await ListAsync(tenant.Client, state, cursor: unreadable, take: 2)).Items.Select(i => i.Id)
                .Should().Equal(new[] { newest.Id, tied[0].Id }, "çözülemeyen imleç ({0}) baştan başlar", unreadable);

        var item = first.Items[0];
        (item.Decision, item.DecisionRevision, item.Amount, item.OccurredAt)
            .Should().Be((state, (int?)1, newest.Amount, newest.OccurredAt));
        item.Description.Should().Be(BankDescriptionMasker.Mask(description)).And.NotContain(iban, "açıklama maskeli döner");
        item.IbanMasked.Should().Be(BankHasher.MaskIban(iban));
        item.DescriptionPurged.Should().BeFalse();
        item.Proposal.Should().Be(new BankCustomerRef(purged.ToString("N"), null, Platform),
            "silinmiş müşterinin kullanıcı adı dönmez; Id ve platform döner");
        foreach (var leaked in new[] { payerName, ibanHash, taxIdHash, rawMarker, iban, purgedUsername })
            body.Should().NotContain(leaked, "gönderen adı, özetler, RawJson, IBAN ve silinmiş müşterinin kullanıcı adı yanıtta yok");
        using (var doc = JsonDocument.Parse(body))
            doc.RootElement.GetProperty("items")[0].EnumerateObject().Select(p => p.Name).Should().Equal(
                "id", "decisionRevision", "decision", "amount", "occurredAt", "ibanMasked", "description", "descriptionPurged",
                "proposal", "manualCustomer", "layer", "candidates", "askReasons", "requests", "dismissReason", "decidedAt",
                "approvalSource", "approvedBy", "paymentId", "customer", "transactionDeleted", "shipmentState", "shipmentReason",
                "shipmentDifference");

        foreach (var url in new[] { Route, $"{Route}?state=", $"{Route}?state=bogus" })
        {
            var invalid = await tenant.Client.GetAsync(url);
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest, url);
            (await TitleAsync(invalid)).Should().Be("invalid-state", url);
        }
    }

    /// <summary>Gerçek değerlendirme (Karar 7, 19): 380'lik istekte 200 tahsis, havale 150. Satır <c>AmountMismatch</c>'le sorulur;
    /// olayın <c>requested</c>'ı kalandır (180), <c>NetAmount</c> değil, metin "İstenen 180,00 ₺, gelen 150,00 ₺". Öneri, katmanı ve
    /// önerinin kişisinin istek satırı döner. Satırın nedenleri olayınkinden farklılaşınca (madde 11, decline) kodlar satırınkidir,
    /// metnin değişkeni yine olaydan.</summary>
    [Fact]
    public async Task Liste_nedenleri_metniyle_ve_onerinin_istekleriyle_doner()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var username = NewUsername();
        var customer = await AddCustomerAsync(license, username);
        var stream = await AddStreamAsync(license, now.AddHours(-3));
        var orders = new[]
        {
            await AddOrderAsync(license, customer, stream, 200m), await AddOrderAsync(license, customer, stream, 180m),
        };
        var record = await AddLeaseAsync(license, customer, stream, orders, now.AddHours(-2));
        await AllocateAsync(license, record, customer, 200m, now.AddMinutes(-90));
        var tx = await AddTxAsync(license, now.AddHours(-1), 150m, $"HAVALE {username}");

        (await EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Awaiting);
        var row = await RowAsync(tx.Id);
        var reasons = BankAskReasons.Parse(row.AskReasons);
        reasons.Should().Contain(BankAskReason.AmountMismatch, "ön koşul");
        var evaluated = await LastEvaluationAsync(tx.Id);
        Details(evaluated).GetProperty("requested").GetDecimal().Should().Be(180m, "ön koşul: kalan (380 − 200), NetAmount değil");

        var item = (await ListAsync(tenant.Client, "awaiting")).Items.Should().ContainSingle().Subject;
        item.AskReasons.Select(r => r.Code).Should().Equal(reasons.Select(r => r.ToString().ToLowerInvariant()));
        item.AskReasons.Single(r => r.Code == "amountmismatch").Text.Should().Be("İstenen 180,00 ₺, gelen 150,00 ₺");
        item.AskReasons.Select(r => r.Text).Should().Equal(reasons.Select(r => BankAskReasonTexts.Text(r, 180m, 150m, null)));
        item.Proposal.Should().Be(new BankCustomerRef(customer.ToString("N"), username, Platform));
        item.Layer.Should().Be("usernameindescription");
        item.Candidates.Should().BeEmpty("öneri var: kişi adayı hesaplanmaz");
        (item.Description, item.DescriptionPurged, item.DismissReason, item.DecidedAt)
            .Should().Be(($"HAVALE {username}", false, (string?)null, (DateTimeOffset?)null));
        item.Requests.Should().NotBeNull();
        item.Requests!.RequestInProgress.Should().BeFalse("canlı kira yok");
        item.Requests.Receipts.Should().BeEmpty("aynı tutarda dekont yok");
        item.Requests.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            RecordId = record,
            Version = 1,
            ScopeKey = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}",
            State = "delivered",
            Requested = (decimal?)380m,
            Effective = (decimal?)380m,
            Remaining = (decimal?)180m,
            Unreliable = false,
            Expired = false,
            PaidLooking = false,
            OverpaidLooking = false,
            Selected = true,
        });

        await WithDbAsync(async db =>
        {
            var tracked = await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == tx.Id);
            tracked.AskReasons = BankAskReasons.Format([BankAskReason.AmountMismatch, BankAskReason.TooOld]);
            await db.SaveChangesAsync();
        });
        evaluated.AskReasons.Should().NotBe("AmountMismatch,TooOld", "ön koşul: satırın nedenleri olayınkinden farklı");

        (await ListAsync(tenant.Client, "awaiting")).Items.Single().AskReasons.Should().Equal(
            new BankAskReasonDto("amountmismatch", "İstenen 180,00 ₺, gelen 150,00 ₺"),
            new BankAskReasonDto("tooold", "Havale 3 günden eski"));
    }

    /// <summary>İlk değerlendirmenin dekontu (olayın <c>receiptPaymentId</c>'si) kişisine bakılmadan adaydır (§4.4, Karar 19):
    /// Karar 4(6)'nın bağlanmayan gap dekontu (başka kişinin, <c>ReceiptOtherCustomer</c>, metinde dekontun müşterisinin kullanıcı
    /// adı) ve Karar 4(4)'ün çözülen dekontu. Önerinin kişisinin bekleyen dekontu izlerden gelir; başka kişinin bekleyen dekontu
    /// aday değildir. Olayın dekontu yalnız hâlâ adayken listelenir (§4.4'ün aday dekontu: bekleyen ya da hiçbir harekete
    /// bağlanmamış onaylı): dekontun kişisinin havalesi onu bağlayınca ilk sorunun adaylarından düşer (plan dışı kol, koruma).</summary>
    [Fact]
    public async Task Ilk_degerlendirmenin_dekontu_kisisine_bakilmadan_listelenir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var namedUsername = NewUsername();
        var named = await AddCustomerAsync(license, namedUsername);
        var otherUsername = NewUsername();
        var other = await AddCustomerAsync(license, otherUsername);

        // Karar 4(6): başka kişinin onaylı dekontu, onay anında aday hareket yoktu (gap açık); havale önerinin kişisinin.
        var othersReceipt = await AddReceiptAsync(license, other, 480m, now.AddHours(-5));
        await ApproveAsync(othersReceipt);
        var planned = await AddTxAsync(license, now.AddHours(-4), 480m, $"HAVALE {namedUsername}");
        (await EvaluateAsync(planned)).Should().Be(BankEvaluationOutcome.Awaiting);
        var namedPending = await AddReceiptAsync(license, named, 480m, now.AddHours(-3.5), PaymentStatus.Pending);
        await AddReceiptAsync(license, other, 480m, now.AddHours(-3.4), PaymentStatus.Pending);

        // Karar 4(4): başka kişinin dekontu gölgede yalnız tutar ve zamanla bağlandı; değerlendirme bağı çözer ve sorar.
        var linked = await AddTxAsync(license, now.AddHours(-2), 470m, $"HAVALE {namedUsername}");
        var unlinkedReceipt = await AddReceiptAsync(license, other, 470m, now.AddHours(-2).AddMinutes(10));
        await ApproveAsync(unlinkedReceipt);
        (await RowAsync(linked.Id)).PaymentId.Should().Be(unlinkedReceipt.Id, "ön koşul: gölgenin tutar ve zaman bağı");
        (await EvaluateAsync(linked)).Should().Be(BankEvaluationOutcome.Awaiting);

        foreach (var (tx, receipt) in new[] { (planned, othersReceipt), (linked, unlinkedReceipt) })
        {
            BankAskReasons.Parse((await RowAsync(tx.Id)).AskReasons)
                .Should().Contain(BankAskReason.ReceiptOtherCustomer, "ön koşul");
            Details(await LastEvaluationAsync(tx.Id)).GetProperty("receiptPaymentId").GetGuid()
                .Should().Be(receipt.Id, "ön koşul: dekont olayda");
        }

        var items = (await ListAsync(tenant.Client, "awaiting")).Items;
        items.Select(i => i.Id).Should().Equal(linked.Id, planned.Id);
        var otherRef = new BankCustomerRef(other.ToString("N"), otherUsername, Platform);
        var namedRef = new BankCustomerRef(named.ToString("N"), namedUsername, Platform);
        items[1].Requests!.Receipts.Should().Equal(
            new BankReceiptDto(othersReceipt.Id, "approved", 480m, othersReceipt.PaidAt, otherRef),
            new BankReceiptDto(namedPending.Id, "pending", 480m, namedPending.PaidAt, namedRef));
        items[1].AskReasons.Should().Contain(
            new BankAskReasonDto("receiptothercustomer", $"{otherUsername} adlı müşterinin dekontuyla aynı tutar"));
        items[0].Requests!.Receipts.Should().Equal(
            new BankReceiptDto(unlinkedReceipt.Id, "approved", 470m, unlinkedReceipt.PaidAt, otherRef));

        // Dekontun kişisinin aynı tutarlı havalesi gelir: gap'in tek adayı o, bağ doğrulanmış (öneri dekontun kişisi), dekont ona
        // bağlanır. İlk sorunun olayı dekontu göstermeyi sürdürür; dekont artık aday değildir, izlerden de gelmez.
        var claimed = await AddTxAsync(license, now.AddHours(-1), 480m, $"HAVALE {otherUsername}");
        (await EvaluateAsync(claimed)).Should().Be(BankEvaluationOutcome.ClosedByReceipt);
        (await RowAsync(claimed.Id)).PaymentId.Should().Be(othersReceipt.Id, "ön koşul: olayın dekontu başka harekete bağlandı");
        Details(await LastEvaluationAsync(planned.Id)).GetProperty("receiptPaymentId").GetGuid()
            .Should().Be(othersReceipt.Id, "ön koşul: ilk sorunun son olayı dekontu hâlâ gösterir");
        var afterClaim = (await ListAsync(tenant.Client, "awaiting")).Items;
        afterClaim.Select(i => i.Id).Should().Equal(linked.Id, planned.Id);
        afterClaim[1].Requests!.Receipts.Should().Equal(
            new BankReceiptDto(namedPending.Id, "pending", 480m, namedPending.PaidAt, namedRef));
    }

    /// <summary>Önerisiz soruda (kullanıcı adı A'yı, IBAN B'yi gösteriyor) kişi adayları döner (önce kullanıcı adının kişisi) ve
    /// istek satırı yoktur; dekont adayı yalnız müşterisi bilinmeyendir. "Hayır" denmiş satırda (<c>unmatched</c>) kişi adayı ve
    /// istek satırı hesaplanmaz (reddedilen müşteri yeniden önerilmez, açıklaması onu gösterse ve isteği olsa da); dekontları
    /// yalnız olayın dekontu ve müşterisi bilinmeyenlerdir (§3 <c>Unmatched → ClosedByReceipt</c>, §4.4).</summary>
    [Fact]
    public async Task Onerisiz_satirda_adaylar_unmatched_te_yalniz_olayin_ve_musterisizin_dekontu()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var usernameA = NewUsername();
        var a = await AddCustomerAsync(license, usernameA);
        var usernameB = NewUsername();
        var b = await AddCustomerAsync(license, usernameB, "tiktok");
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        await AddBondAsync(license, b, hash);

        var conflict = await AddTxAsync(license, now.AddHours(-3), 300m, $"HAVALE {usernameA}", t =>
        {
            t.CounterpartyIbanHash = hash;
            t.CounterpartyIbanHashValid = true;
        });
        (await EvaluateAsync(conflict)).Should().Be(BankEvaluationOutcome.Awaiting);
        (await RowAsync(conflict.Id)).ProposedWpfCustomerId.Should().BeNull("ön koşul: önerisiz soru");
        var unknownPending = await AddReceiptAsync(license, null, 300m, now.AddHours(-2), PaymentStatus.Pending);
        await AddReceiptAsync(license, a, 300m, now.AddHours(-2.5), PaymentStatus.Pending);

        // "Hayır" denmiş satır, Görev 17'nin kuralıyla tohumlanır: Unmatched, öneri boş, Declined olayı. İlk değerlendirmenin
        // dekontu başka kişinin onaylı dekontu; reddedilen müşterinin isteği ve aynı tutarda bekleyen dekontu var.
        var declined = await AddTxAsync(license, now.AddHours(-1), 250m, $"HAVALE {usernameA}");
        var eventReceipt = await AddReceiptAsync(license, b, 250m, now.AddHours(-1.5));
        var declinedUnknown = await AddReceiptAsync(license, null, 250m, now.AddMinutes(-50), PaymentStatus.Pending);
        await AddReceiptAsync(license, a, 250m, now.AddMinutes(-40), PaymentStatus.Pending);
        await AddRowAsync(license, declined, PaymentMatchDecision.Unmatched, m => m.DecisionRevision = 2);
        await AddEventAsync(license, declined.Id, BankDecisionActions.Evaluated, now.AddMinutes(-55), a, eventReceipt.Id);
        await AddEventAsync(license, declined.Id, BankDecisionActions.Declined, now.AddMinutes(-30), a);
        var stream = await AddStreamAsync(license, now.AddHours(-4));
        await AddLeaseAsync(license, a, stream, [await AddOrderAsync(license, a, stream, 250m)], now.AddHours(-3));

        var asked = (await ListAsync(tenant.Client, "awaiting")).Items.Should().ContainSingle().Subject;
        asked.Id.Should().Be(conflict.Id);
        (asked.Proposal, asked.Layer).Should().Be(((BankCustomerRef?)null, (string?)null));
        asked.Candidates.Should().Equal(
            new BankCustomerRef(a.ToString("N"), usernameA, Platform), new BankCustomerRef(b.ToString("N"), usernameB, "tiktok"));
        asked.Requests!.RequestInProgress.Should().BeFalse();
        asked.Requests.Rows.Should().BeEmpty("önerisiz soruda istek satırı yok");
        asked.Requests.Receipts.Should().Equal(new BankReceiptDto(unknownPending.Id, "pending", 300m, unknownPending.PaidAt, null));

        var refused = (await ListAsync(tenant.Client, "unmatched")).Items.Should().ContainSingle().Subject;
        (refused.Id, refused.Decision, refused.DecisionRevision).Should().Be((declined.Id, "unmatched", (int?)2));
        refused.Proposal.Should().BeNull();
        refused.Candidates.Should().BeEmpty("reddedilen müşteri yeniden önerilmez");
        refused.Requests!.RequestInProgress.Should().BeFalse();
        refused.Requests.Rows.Should().BeEmpty("unmatched'te istek satırı hesaplanmaz");
        refused.Requests.Receipts.Should().Equal(
            new BankReceiptDto(eventReceipt.Id, "approved", 250m, eventReceipt.PaidAt,
                new BankCustomerRef(b.ToString("N"), usernameB, "tiktok")),
            new BankReceiptDto(declinedUnknown.Id, "pending", 250m, declinedUnknown.PaidAt, null));
    }

    /// <summary>Okuma denetimi (Karar 18): liste GET'i satır döndürünce sayfa başına tek <c>ListViewed</c> olayı yazar: banka
    /// lisansı, hareket Id'siz, <c>ReasonCode</c> = durum, <c>DetailsJson</c> yalnız listelenen hareket Id'leri; aktör sahipte
    /// Owner (WPF User-Agent'ında yüzey Wpf, yoksa Panel), personelde Staff + OperatorId + Panel. Sayaç ve boş sayfa yazmaz.</summary>
    [Fact]
    public async Task Liste_satir_donunce_ListViewed_yazar_bos_sayfada_ve_sayacta_yazmaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var now = DateTimeOffset.UtcNow;
        var older = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        var newer = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));

        (await CountAsync(tenant.Client)).Awaiting.Should().Be(2);
        (await CountAsync(staff.Client)).Awaiting.Should().Be(2);
        (await ListAsync(tenant.Client, "dismissed")).Items.Should().BeEmpty();
        (await ListViewedAsync(license)).Should().BeEmpty("sayaç ve boş sayfa olay yazmaz");

        await ListAsync(tenant.Client, "awaiting");
        await ListAsync(staff.Client, "awaiting", take: 1);
        await ListAsync(tenant.Client, "awaiting", userAgent: WpfUserAgent);

        var events = await ListViewedAsync(license);
        events.Select(e => (e.ActorKind, e.OperatorId, e.Surface)).Should().Equal(
            (BankDecisionActorKind.Owner, (Guid?)null, BankDecisionSurface.Panel),
            (BankDecisionActorKind.Staff, (Guid?)staff.OperatorId, BankDecisionSurface.Panel),
            (BankDecisionActorKind.Owner, (Guid?)null, BankDecisionSurface.Wpf));
        events.Should().AllSatisfy(e => e.Should().BeEquivalentTo(new
        {
            LicenseId = license,
            TxId = (Guid?)null,
            Action = BankDecisionActions.ListViewed,
            ReasonCode = "awaiting",
            RuleVersion = BankAutoApproveRule.Version,
            RequestId = (Guid?)null,
            WpfCustomerId = (Guid?)null,
            AskReasons = (string?)null,
            WouldAutoApprove = (bool?)null,
            ExpectationId = (Guid?)null,
            PaymentId = (Guid?)null,
        }));
        // Liste en yeniden: personelin tek satırlık sayfası en yeni havaledir.
        TxIdsOf(events[0]).Should().Equal(newer.Id, older.Id);
        TxIdsOf(events[1]).Should().Equal(newer.Id);
        TxIdsOf(events[2]).Should().Equal(newer.Id, older.Id);
    }

    /// <summary>Onaylananlar (S3a'da yalnız <c>ClosedByReceipt</c>, Karar 19): <c>DecidedAt</c> azalan, imleçli; personel son 48 saati,
    /// sahip son 30 günü görür. <c>revertable</c> aynı sorgudur, role göre: yalnız 49 saatlik (ve daha eski) satır kalınca
    /// personelde yanlış, sahipte doğru.</summary>
    [Fact]
    public async Task Approved_personelde_48_saat_sahipte_30_gun_revertable_role_gore()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var now = DateTimeOffset.UtcNow;
        var h47 = await AddClosedAsync(license, now.AddHours(-47));
        var h49 = await AddClosedAsync(license, now.AddHours(-49));
        var d29 = await AddClosedAsync(license, now.AddDays(-29));
        await AddClosedAsync(license, now.AddDays(-31));

        (await ListAsync(staff.Client, "approved")).Items.Select(i => i.Id).Should().Equal(h47.Id);
        (await ListAsync(tenant.Client, "approved")).Items.Select(i => i.Id).Should().Equal(h47.Id, h49.Id, d29.Id);
        var firstPage = await ListAsync(tenant.Client, "approved", take: 2);
        firstPage.Items.Select(i => i.Id).Should().Equal(h47.Id, h49.Id);
        (await ListAsync(tenant.Client, "approved", cursor: firstPage.NextCursor, take: 2)).Items.Select(i => i.Id)
            .Should().Equal(d29.Id);
        (await CountAsync(staff.Client)).Revertable.Should().BeTrue();
        (await CountAsync(tenant.Client)).Revertable.Should().BeTrue();

        await WithDbAsync(async db =>
        {
            db.PaymentMatches.Remove(await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == h47.Id));
            await db.SaveChangesAsync();
        });

        (await CountAsync(staff.Client)).Revertable.Should().BeFalse("personelin 48 saatlik penceresi boş");
        (await ListAsync(staff.Client, "approved")).Items.Should().BeEmpty();
        (await CountAsync(tenant.Client)).Revertable.Should().BeTrue("sahibin 30 günlük penceresi dolu");
    }

    /// <summary>Sayaç (Karar 17): <c>lastBankDataAt</c> bağlantının son çekimi ile etkin hesapların banka senkronunun en eskisi
    /// (etkin olmayan hesap sayılmaz; girdilerden biri boşsa boş); <c>stuckCount</c> değerlendirilmeyi bekleyen hareketler
    /// (<see cref="BankEvaluationQueue"/>: satırsız ya da <c>None</c>, <c>Since</c>'ten yeni, gelen, sıfırdan farklı,
    /// <see cref="BankMatchSweepJob.FetchGrace"/>'ten eski; FetchGrace içindeki sayılmaz); <c>feedStale</c> = enabled ∧ (boş ya da
    /// <c>StaleFeedAfterMinutes</c>'ten eski ∨ takılı var), eşik ayardan (burada 30 dakika: varsayılan 120'de 40 dakika bayat
    /// sayılmazdı); <c>shippingPending</c> §4.6.3'ün bekleyen adımları (<c>SessionLive</c> ve öbür hâller sayılmaz).</summary>
    [Fact]
    public async Task Sayac_lastBankDataAt_stuckCount_feedStale_shippingPending()
    {
        var tenant = await TenantAsync();
        var now = DateTimeOffset.UtcNow;
        var license = await AddLicenseAsync(tenant.CustomerId, lastPolledAt: now.AddMinutes(-10));
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var older = await AddAccountAsync(license, active: true, now.AddMinutes(-20));
        var fresher = await AddAccountAsync(license, active: true, now.AddMinutes(-5));
        await AddAccountAsync(license, active: false, now.AddDays(-5));
        var unrowed = await AddTxAsync(license, now.AddMinutes(-25), shape: t => t.FetchedAt = now.AddMinutes(-20));
        await AddTxAsync(license, now.AddMinutes(-6), shape: t => t.FetchedAt = now.AddMinutes(-5));
        var shadow = await AddTransferAsync(license, PaymentMatchDecision.None, now.AddHours(-2),
            tx: t => t.FetchedAt = now.AddHours(-1));
        await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-2));
        await AddTransferAsync(license, PaymentMatchDecision.Dismissed, now.AddHours(-2));
        await AddTxAsync(license, now.AddDays(-4));
        await AddTxAsync(license, now.AddHours(-2), shape: t => t.Direction = BankTransactionDirection.Outgoing);
        await AddTxAsync(license, now.AddHours(-2), 0m);
        var payment = await AddReceiptAsync(license, null, 100m, now.AddHours(-1));
        await AddStepAsync(license, payment, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged);
        await AddStepAsync(license, payment, PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Shortage);
        await AddStepAsync(license, payment, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.ModeOff);
        await AddStepAsync(license, payment, PaymentShipmentStepState.Reverting, PaymentShipmentStepReason.RetryExhausted);
        await AddStepAsync(license, payment, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive);
        await AddStepAsync(license, payment, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.Shortage);
        await AddStepAsync(license, payment, PaymentShipmentStepState.Bound, null);
        await AddStepAsync(license, payment, PaymentShipmentStepState.Closed, PaymentShipmentStepReason.ModeOff);
        var stranger = await AddLicenseAsync((await TenantAsync()).CustomerId);
        await AddStepAsync(stranger, await AddReceiptAsync(stranger, null, 100m, now.AddHours(-1)),
            PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged);

        (await CountAsync(tenant.Client)).Should().Be(new BankCountDto(Enabled: true, Stopped: false, Revertable: false,
            Awaiting: 1, Unmatched: 1, LastBankDataAt: now.AddMinutes(-20), StuckCount: 2, ShippingPending: 4, FeedStale: true));

        await WithDbAsync(async db =>
        {
            db.BankTransactions.RemoveRange(await db.BankTransactions
                .Where(t => t.Id == unrowed.Id || t.Id == shadow.Id).ToListAsync());
            db.PaymentMatches.RemoveRange(await db.PaymentMatches.Where(m => m.BankTransactionId == shadow.Id).ToListAsync());
            await db.SaveChangesAsync();
        });
        var settled = await CountAsync(tenant.Client);
        (settled.StuckCount, settled.LastBankDataAt, settled.FeedStale)
            .Should().Be((0, (DateTimeOffset?)now.AddMinutes(-20), false), "20 dakikalık veri 30 dakikalık eşiğin içinde");

        await SetAccountSyncAsync(older, now.AddMinutes(-40));
        var stale = await CountAsync(tenant.Client);
        (stale.LastBankDataAt, stale.FeedStale).Should().Be(((DateTimeOffset?)now.AddMinutes(-40), true),
            "eşik ayardan (30 dakika); varsayılan 120 olsaydı bayat sayılmazdı");

        await WithDbAsync(async db =>
        {
            (await db.ObifinConnections.SingleAsync(c => c.LicenseId == license)).LastPolledAt = now.AddMinutes(-50);
            await db.SaveChangesAsync();
        });
        (await CountAsync(tenant.Client)).LastBankDataAt.Should().Be(now.AddMinutes(-50), "son çekim de girdidir");

        await SetAccountSyncAsync(fresher, null);
        var unknown = await CountAsync(tenant.Client);
        (unknown.LastBankDataAt, unknown.FeedStale).Should().Be(((DateTimeOffset?)null, true), "veri yok = bayat");
    }

    /// <summary>Panel lisansı (Karar 16): kiracının bağlantılı ya da <c>Since</c>'li lisanslarından <c>IssuedAt</c> en eskisi; süresi
    /// dolmuş olsa da (Onaylananlar her hâlde açık). Bağlantısı silinmiş, bayrağı açık lisans <c>stopped</c>'tır, Onaylananlar
    /// açıktır. Bağlantılı ama <c>Since</c>'siz lisans (bayrak hiç açılmamış: hiçbir lisansta sorular açık değil, prod'daki tek
    /// hâl) seçime yalnız bağlantı kolundan girer, <c>Since</c>'li daha yeni lisansın önünde: sayaç <c>off</c>, <c>lastBankDataAt</c>
    /// son çekimden, Onaylananlar açık. Böyle lisansı olmayan kiracıda sayaç boş (false, 0, null), listeler boş.</summary>
    [Fact]
    public async Task Panel_lisansi_baglantili_ya_da_Sinceli_en_eskisi_bankasiz_kiracida_sayac_bos()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = await TenantAsync();
        var bankless = await AddLicenseAsync(tenant.CustomerId, flag: false, withSince: false, connection: null,
            issuedAt: now.AddDays(-300));
        var expired = await AddLicenseAsync(tenant.CustomerId, issuedAt: now.AddDays(-200), expiresAt: now.AddDays(-10));
        var newer = await AddLicenseAsync(tenant.CustomerId, issuedAt: now.AddDays(-100));
        (await GateAsync(expired)).Should().Be(BankQuestionState.Enabled, "ön koşul: kapı süreye bakmaz");
        await AddTransferAsync(bankless, PaymentMatchDecision.Awaiting, now.AddHours(-4));
        var chosen = await AddTransferAsync(expired, PaymentMatchDecision.Awaiting, now.AddHours(-3));
        await AddTransferAsync(newer, PaymentMatchDecision.Awaiting, now.AddHours(-2));

        (await ListAsync(tenant.Client, "awaiting")).Items.Select(i => i.Id).Should().Equal(chosen.Id);
        var count = await CountAsync(tenant.Client);
        (count.Enabled, count.Stopped, count.Awaiting).Should().Be((true, false, 1));
        count.WpfScopeVerified.Should().BeFalse();
        tenant.Client.DefaultRequestHeaders.Add(BankLicenseHeader, expired.ToString("N"));
        (await ListAsync(tenant.Client, "awaiting", userAgent: WpfUserAgent)).Items.Select(i => i.Id).Should().Equal(chosen.Id);
        using (var response = await tenant.Client.GetAsync($"{Route}/count"))
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("wpfScopeVerified").GetBoolean().Should().BeFalse();
        }

        var orphaned = await TenantAsync();
        var disconnected = await AddLicenseAsync(orphaned.CustomerId, connection: null);
        (await GateAsync(disconnected)).Should().Be(BankQuestionState.Stopped, "ön koşul: bağlantısız, bayrak açık");
        var closed = await AddClosedAsync(disconnected, now.AddDays(-1));
        await AddTransferAsync(disconnected, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        (await CountAsync(orphaned.Client)).Should().Be(new BankCountDto(Enabled: false, Stopped: true, Revertable: true,
            Awaiting: 0, Unmatched: 0, LastBankDataAt: null, StuckCount: 0, ShippingPending: 0, FeedStale: false));
        (await ListAsync(orphaned.Client, "approved")).Items.Select(i => i.Id).Should().Equal(closed.Id);
        (await ListAsync(orphaned.Client, "awaiting")).Items.Should().BeEmpty();

        var connectedOnly = await TenantAsync();
        var polledAt = now.AddMinutes(-7);
        var connectedLicense = await AddLicenseAsync(connectedOnly.CustomerId, flag: false, withSince: false,
            issuedAt: now.AddDays(-50), lastPolledAt: polledAt);
        var sinceLicense = await AddLicenseAsync(connectedOnly.CustomerId, issuedAt: now.AddDays(-20));
        (await GateAsync(connectedLicense)).Should().Be(BankQuestionState.Off, "ön koşul: bağlantılı, bayrak hiç açılmamış");
        (await GateAsync(sinceLicense)).Should().Be(BankQuestionState.Enabled, "ön koşul: daha yeni, Since'li");
        var connectedClosed = await AddClosedAsync(connectedLicense, now.AddDays(-2));
        await AddClosedAsync(sinceLicense, now.AddDays(-1));
        (await CountAsync(connectedOnly.Client)).Should().Be(new BankCountDto(Enabled: false, Stopped: false, Revertable: true,
            Awaiting: 0, Unmatched: 0, LastBankDataAt: polledAt, StuckCount: 0, ShippingPending: 0, FeedStale: false));
        (await ListAsync(connectedOnly.Client, "approved")).Items.Select(i => i.Id).Should().Equal(connectedClosed.Id);

        var plain = await TenantAsync();
        var plainLicense = await AddLicenseAsync(plain.CustomerId, flag: false, withSince: false, connection: null);
        await AddClosedAsync(plainLicense, now.AddDays(-1));
        await AddTransferAsync(plainLicense, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        (await CountAsync(plain.Client)).Should().Be(new BankCountDto(Enabled: false, Stopped: false, Revertable: false,
            Awaiting: 0, Unmatched: 0, LastBankDataAt: null, StuckCount: 0, ShippingPending: 0, FeedStale: false));
        foreach (var state in new[] { "awaiting", "unmatched", "approved", "dismissed" })
            (await ListAsync(plain.Client, state)).Items.Should().BeEmpty(state);
        plain.Client.DefaultRequestHeaders.Add(BankLicenseHeader, plainLicense.ToString());
        (await plain.Client.GetAsync($"{Route}?state=awaiting")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>"Başka müşteri" seçicisi (§6 <c>POST customers {q}</c>; S3a planı Görev 16): yöneticinin aramasıyla aynı gövde
    /// (<see cref="BankCustomerSearch"/>; sıra ve Türkçe katlama sayfanın arama testlerinde, koruma), panelde en çok 20 sonuç.
    /// Normalleşmiş sorgu 2 karakterden kısaysa boş, 2 karakter yeter. Yalnız banka lisansının asıl, silinmemiş kayıtları:
    /// birleştirilmiş kopya, silinmiş müşteri, kiracının banka lisansı olmayan öbür lisansı ve başka kiracı gelmez. Kullanıcı adı,
    /// ad soyad ve görünen adda arar; ad ad soyaddır, boşsa görünen ad. Id projeksiyon Id'sinin hex'idir (<see cref="BankCustomerRef"/>
    /// ile aynı biçim). Sorgu gövdededir: GET 405 (ad parçası URL'ye girmez). Banka lisansı olmayan kiracıda 200 ve boş (Karar 16);
    /// okuma denetimi yazmaz (Karar 18).</summary>
    [Fact]
    public async Task Secici_POST_en_az_2_en_cok_20_asil_silinmemis_hex_Id()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var prefix = $"sec{NewLetters(8)}";
        var fullNameToken = NewLetters(10);
        var displayNameToken = NewLetters(10);
        var fullName = $"Alici {fullNameToken}";
        var displayName = $"Gorunen {displayNameToken}";
        var fallbackName = $"Gorunen {NewLetters(10)}";
        var expected = new List<BankCustomerHitDto>();
        for (var i = 1; i <= 21; i++)
        {
            var username = $"{prefix}{i:00}";
            var platform = i == 4 ? "tiktok" : Platform;
            Action<WpfCustomerProjection>? shape = i switch
            {
                1 => c => { c.FullName = fullName; c.DisplayName = $"Gorunen {NewLetters(10)}"; },
                2 => c => c.DisplayName = displayName,
                3 => c => { c.FullName = "   "; c.DisplayName = fallbackName; },
                _ => null,
            };
            var id = await AddCustomerAsync(license, username, platform, shape);
            var name = i switch { 1 => fullName, 2 => displayName, 3 => fallbackName, _ => null };
            expected.Add(new BankCustomerHitDto(id.ToString("N"), username, name, platform));
        }
        // Dışarıda kalanlar, sıraya girselerdi ilk sayfada olurlardı: silinmiş müşteri, birleştirilmiş kopya, kiracının banka
        // lisansı olmayan öbür lisansı, başka kiracının banka lisansı.
        await AddCustomerAsync(license, $"{prefix}00", shape: c => c.PurgedAt = DateTimeOffset.UtcNow);
        await AddCustomerAsync(license, $"{prefix}000",
            shape: c => c.MergedIntoId = Guid.ParseExact(expected[0].Id, "N"));
        var otherLicense = await AddLicenseAsync(tenant.CustomerId, flag: false, withSince: false, connection: null);
        await AddCustomerAsync(otherLicense, $"{prefix}001");
        var stranger = await AddLicenseAsync((await TenantAsync()).CustomerId);
        await AddCustomerAsync(stranger, $"{prefix}002");

        (await CustomersAsync(tenant.Client, prefix)).Should().Equal(expected.Take(20),
            "en çok 20; yalnız banka lisansının asıl, silinmemiş kayıtları; kullanıcı adına göre");
        (await CustomersAsync(tenant.Client, prefix.ToUpperInvariant()[..2])).Should().HaveCount(20, "2 karakter yeter");
        (await CustomersAsync(tenant.Client, fullNameToken)).Should().Equal(new[] { expected[0] }, "ad soyadda arar");
        (await CustomersAsync(tenant.Client, displayNameToken.ToUpperInvariant())).Should()
            .Equal(new[] { expected[1] }, "görünen adda arar");
        foreach (var q in new[] { null, "", " ", "s", "@s", "s." })
            (await CustomersAsync(tenant.Client, q)).Should().BeEmpty("'{0}' normalleşince 2 karakterden kısa", q);

        var raw = await CustomersRawAsync(tenant.Client, prefix);
        using (var doc = JsonDocument.Parse(await raw.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetArrayLength().Should().Be(20);
            doc.RootElement[0].EnumerateObject().Select(p => p.Name).Should().Equal("id", "username", "name", "platform");
            doc.RootElement[0].GetProperty("id").GetString().Should().MatchRegex("^[0-9a-f]{32}$", "Id hex (\"N\"), tireli değil");
        }
        (await tenant.Client.GetAsync($"{Route}/customers?q={prefix}")).StatusCode
            .Should().Be(HttpStatusCode.MethodNotAllowed, "sorgu URL'de taşınmaz");
        (await ListViewedAsync(license)).Should().BeEmpty("seçici okuma denetimi yazmaz (Karar 18)");

        var bankless = await TenantAsync();
        var plain = await AddLicenseAsync(bankless.CustomerId, flag: false, withSince: false, connection: null);
        await AddCustomerAsync(plain, $"{prefix}03");
        (await CustomersAsync(bankless.Client, prefix)).Should().BeEmpty("banka lisansı yok: seçici boş (Karar 16)");
    }

    /// <summary><c>requests</c>'in ve "Evet"in (<c>confirm</c>, S3b Görev 7) kiracı yalıtımı ve kopya Id'si (§6, Karar 16):
    /// <c>{id}</c> banka lisansının hareketi, <c>wpfCustomerId</c> kiracının banka lisansındaki kaydı olmalı; başka kiracının,
    /// kiracının banka lisansı olmayan öbür lisansının ya da bilinmeyen hareket ve müşteri 404, banka lisansı olmayan kiracıda da
    /// 404; reddedilen "Evet" ödeme yazmaz. Birleştirilmiş kopyanın Id'si asıl kayda çözülür
    /// (<c>CustomerIdResolver.LocateForTenantAsync</c>): istekler ve dekontlar asıl kaydın kişisinin, dekontun müşterisi asıl
    /// kayıt; "Evet"in gerçek müşterisi ve banka satırının müşterisi asıl kayıt.</summary>
    [Fact]
    public async Task Requests_baska_kiracinin_hareketi_ya_da_musterisi_404_kopya_Id_asil_kayda_cozulur()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId, issuedAt: now.AddDays(-10));
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var username = NewUsername();
        var canonical = await AddCustomerAsync(license, username);
        var copy = await AddCustomerAsync(license, NewUsername(), shape: c => c.MergedIntoId = canonical);
        var stream = await AddStreamAsync(license, now.AddHours(-3));
        var record = await AddLeaseAsync(license, canonical, stream, [await AddOrderAsync(license, canonical, stream, 250m)],
            now.AddHours(-2));
        var receipt = await AddReceiptAsync(license, canonical, 250m, now.AddHours(-1.5), PaymentStatus.Pending);
        var tx = await AddTxAsync(license, now.AddHours(-1), 250m);

        var byCanonical = await RequestsAsync(tenant.Client, tx.Id, canonical);
        byCanonical.Rows.Select(r => r.RecordId).Should().Equal(record);
        byCanonical.Receipts.Should().Equal(new BankReceiptDto(receipt.Id, "pending", 250m, receipt.PaidAt,
            new BankCustomerRef(canonical.ToString("N"), username, Platform)));
        (await RequestsAsync(tenant.Client, tx.Id, copy)).Should().BeEquivalentTo(byCanonical,
            "kopya Id'si asıl kayda çözülür: istekler ve dekontlar asıl kaydın kişisinin");

        var plainLicense = await AddLicenseAsync(tenant.CustomerId, flag: false, withSince: false, connection: null,
            issuedAt: now.AddDays(-20));
        var plainCustomer = await AddCustomerAsync(plainLicense, NewUsername());
        var plainTx = await AddTxAsync(plainLicense, now.AddHours(-1), 250m);
        var stranger = await TenantAsync();
        var strangerLicense = await AddLicenseAsync(stranger.CustomerId);
        var strangerCustomer = await AddCustomerAsync(strangerLicense, NewUsername());
        var strangerTx = await AddTxAsync(strangerLicense, now.AddHours(-1), 250m);
        (await RequestsRawAsync(stranger.Client, strangerTx.Id, strangerCustomer)).StatusCode
            .Should().Be(HttpStatusCode.OK, "ön koşul: başka kiracı kendi hareketini ve müşterisini okur");

        // "Evet" için hareketlerin satırı var (Awaiting): 404 satırdan değil, kiracı ve lisans sınamasından gelir.
        foreach (var t in new[] { tx, plainTx, strangerTx })
            await AddRowAsync(t.LicenseId, t, PaymentMatchDecision.Awaiting);
        foreach (var (why, client, txId, customer) in new[]
                 {
                     ("başka kiracının hareketi", tenant.Client, strangerTx.Id, canonical),
                     ("başka kiracının müşterisi", tenant.Client, tx.Id, strangerCustomer),
                     ("başka kiracıdan bu kiracının hareketi ve müşterisi", stranger.Client, tx.Id, canonical),
                     ("kiracının banka lisansı olmayan lisansındaki müşteri", tenant.Client, tx.Id, plainCustomer),
                     ("kiracının banka lisansı olmayan lisansındaki hareket", tenant.Client, plainTx.Id, canonical),
                     ("bilinmeyen hareket", tenant.Client, Guid.NewGuid(), canonical),
                     ("bilinmeyen müşteri", tenant.Client, tx.Id, Guid.NewGuid()),
                 })
        {
            (await RequestsRawAsync(client, txId, customer)).StatusCode.Should().Be(HttpStatusCode.NotFound, why);
            (await DecisionRawAsync(client, txId, "confirm", revision: 1, customer: customer)).StatusCode
                .Should().Be(HttpStatusCode.NotFound, "confirm: {0}", why);
        }

        var bankless = await TenantAsync();
        var banklessLicense = await AddLicenseAsync(bankless.CustomerId, flag: false, withSince: false, connection: null);
        var banklessCustomer = await AddCustomerAsync(banklessLicense, NewUsername());
        var banklessTx = await AddTxAsync(banklessLicense, now.AddHours(-1), 250m);
        await AddRowAsync(banklessLicense, banklessTx, PaymentMatchDecision.Awaiting);
        (await RequestsRawAsync(bankless.Client, banklessTx.Id, banklessCustomer)).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "banka lisansı yok (Karar 16)");
        (await DecisionRawAsync(bankless.Client, banklessTx.Id, "confirm", revision: 1, customer: banklessCustomer)).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "confirm: banka lisansı yok (Karar 16)");
        foreach (var t in new[] { tx, plainTx, strangerTx, banklessTx })
        {
            (await RowAsync(t.Id)).Should().BeEquivalentTo(new { Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1 },
                "404 hiçbir şey yazmaz");
            (await BankPaymentsAsync(t.Id)).Should().BeEmpty("404 ödeme yazmaz");
        }

        (await DecideOkAsync(tenant.Client, tx.Id, "confirm", revision: 1, customer: copy))
            .Should().Be(new BankDecisionResultDto("approved", 2));
        (await RowAsync(tx.Id)).ActualWpfCustomerId.Should().Be(canonical, "kopya Id'si asıl kayda çözülür");
        (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Which.WpfCustomerId.Should().Be(canonical);
    }

    /// <summary>Seçilen kişinin istekleri (§6 <c>requests</c>, §4.2, §4.4): istek satırları ve bu havaleye göre varsayılan seçim
    /// seçilen kişinindir, önerinin değil. Dekont adayları seçilen kişinin ya da müşterisi bilinmeyenlerdir ∪ ilk değerlendirmenin
    /// dekontu (olayın <c>receiptPaymentId</c>'si, kişisine bakılmadan: Karar 4(6)'nın başka kişiye ait gap dekontu); önerinin
    /// kişisinin ve başka kişinin bekleyen dekontu, ayrıca tutarı farklı dekont aday değildir. Canlı kira
    /// <c>RequestInProgress</c>'tir. Okuma denetimi yazılmaz (Karar 18).</summary>
    [Fact]
    public async Task Requests_secilen_kisinin_dekont_adaylarini_ve_ilk_degerlendirmenin_dekontunu_doner()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var namedUsername = NewUsername();
        var named = await AddCustomerAsync(license, namedUsername);
        var chosenUsername = NewUsername();
        var chosen = await AddCustomerAsync(license, chosenUsername);
        var otherUsername = NewUsername();
        var other = await AddCustomerAsync(license, otherUsername);

        // Karar 4(6): başka kişinin onaylı dekontu (onay anında aday hareket yoktu, gap açık); havale önerinin kişisinin.
        var othersReceipt = await AddReceiptAsync(license, other, 480m, now.AddHours(-5));
        await ApproveAsync(othersReceipt);
        var tx = await AddTxAsync(license, now.AddHours(-4), 480m, $"HAVALE {namedUsername}");
        (await EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Awaiting);
        (await RowAsync(tx.Id)).ProposedWpfCustomerId.Should().Be(named, "ön koşul: öneri açıklamadaki kullanıcı adının kişisi");
        Details(await LastEvaluationAsync(tx.Id)).GetProperty("receiptPaymentId").GetGuid()
            .Should().Be(othersReceipt.Id, "ön koşul: ilk değerlendirmenin dekontu olayda");

        var chosenPending = await AddReceiptAsync(license, chosen, 480m, now.AddHours(-3.5), PaymentStatus.Pending);
        var namedPending = await AddReceiptAsync(license, named, 480m, now.AddHours(-3.4), PaymentStatus.Pending);
        var unknownPending = await AddReceiptAsync(license, null, 480m, now.AddHours(-3.3), PaymentStatus.Pending);
        await AddReceiptAsync(license, other, 480m, now.AddHours(-3.2), PaymentStatus.Pending);
        await AddReceiptAsync(license, chosen, 470m, now.AddHours(-3.1), PaymentStatus.Pending);
        var stream = await AddStreamAsync(license, now.AddHours(-3));
        var record = await AddLeaseAsync(license, chosen, stream, [await AddOrderAsync(license, chosen, stream, 480m)],
            now.AddHours(-2));

        var otherRef = new BankCustomerRef(other.ToString("N"), otherUsername, Platform);
        var forChosen = await RequestsAsync(tenant.Client, tx.Id, chosen);
        forChosen.RequestInProgress.Should().BeFalse("canlı kira yok");
        forChosen.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            RecordId = record,
            Version = 1,
            ScopeKey = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}",
            State = "delivered",
            Requested = (decimal?)480m,
            Effective = (decimal?)480m,
            Remaining = (decimal?)480m,
            Unreliable = false,
            Expired = false,
            PaidLooking = false,
            OverpaidLooking = false,
            Selected = true,
        });
        forChosen.Receipts.Should().Equal(
            new BankReceiptDto(othersReceipt.Id, "approved", 480m, othersReceipt.PaidAt, otherRef),
            new BankReceiptDto(chosenPending.Id, "pending", 480m, chosenPending.PaidAt,
                new BankCustomerRef(chosen.ToString("N"), chosenUsername, Platform)),
            new BankReceiptDto(unknownPending.Id, "pending", 480m, unknownPending.PaidAt, null));

        var forNamed = await RequestsAsync(tenant.Client, tx.Id, named);
        forNamed.Rows.Should().BeEmpty("önerinin kişisinin isteği yok; seçilen kişinin isteği ona geçmez");
        forNamed.Receipts.Should().Equal(
            new BankReceiptDto(othersReceipt.Id, "approved", 480m, othersReceipt.PaidAt, otherRef),
            new BankReceiptDto(namedPending.Id, "pending", 480m, namedPending.PaidAt,
                new BankCustomerRef(named.ToString("N"), namedUsername, Platform)),
            new BankReceiptDto(unknownPending.Id, "pending", 480m, unknownPending.PaidAt, null));

        await AddLiveLeaseAsync(license, chosen, await AddStreamAsync(license, now.AddMinutes(-30)));
        var live = await RequestsAsync(tenant.Client, tx.Id, chosen);
        live.RequestInProgress.Should().BeTrue("seçilen kişiye şu anda istek gönderiliyor (canlı kira)");
        live.Rows.Select(r => r.RecordId).Should().Equal(new[] { record }, "gönderilen kira listelenmez");
        (await ListViewedAsync(license)).Should().BeEmpty("requests okuma denetimi yazmaz (Karar 18)");
    }

    /// <summary>Seçici ve <c>requests</c> karar ucudur (§2.7, Karar 1, 16): <c>stopped</c>'ta (bayrak açık, bağlantı durdurulmuş ya
    /// da silinmiş) 409 <c>matching-stopped</c>, <c>off</c>'ta (bayrak kapalı; bağlantılı ama bayrağı hiç açılmamış lisans da:
    /// hiçbir lisansta sorular açık değil, prod'daki tek hâl) 409 <c>questions-off</c>, ayrıntı Türkçe. Aynı kurulum
    /// <c>enabled</c>'da 200.</summary>
    [Theory]
    [InlineData("customers")]
    [InlineData("requests")]
    public async Task Secici_ve_requests_stopped_409_off_409(string uc)
    {
        var now = DateTimeOffset.UtcNow;
        var cases = new (string Hal, bool Flag, bool WithSince, ObifinConnectionStatus? Connection, BankQuestionState State,
            string? Title, string? Detail)[]
        {
            ("bağlantı durdurulmuş", true, true, ObifinConnectionStatus.Disabled, BankQuestionState.Stopped,
                "matching-stopped", "Banka bağlantısı durduruldu."),
            ("bağlantı silinmiş, bayrak açık", true, true, null, BankQuestionState.Stopped,
                "matching-stopped", "Banka bağlantısı durduruldu."),
            ("bayrak kapalı", false, true, ObifinConnectionStatus.Verified, BankQuestionState.Off,
                "questions-off", "Havale soruları kapalı."),
            ("bağlantılı, bayrak hiç açılmamış", false, false, ObifinConnectionStatus.Verified, BankQuestionState.Off,
                "questions-off", "Havale soruları kapalı."),
            ("enabled", true, true, ObifinConnectionStatus.Verified, BankQuestionState.Enabled, null, null),
        };
        foreach (var c in cases)
        {
            var tenant = await TenantAsync();
            var license = await AddLicenseAsync(tenant.CustomerId, c.Flag, c.WithSince, c.Connection);
            (await GateAsync(license)).Should().Be(c.State, "ön koşul: {0}", c.Hal);
            var username = NewUsername();
            var customer = await AddCustomerAsync(license, username);
            var tx = await AddTxAsync(license, now.AddHours(-1), 100m, $"HAVALE {username}");

            var resp = uc == "customers"
                ? await CustomersRawAsync(tenant.Client, username)
                : await RequestsRawAsync(tenant.Client, tx.Id, customer);
            var body = await resp.Content.ReadAsStringAsync();
            if (c.Title is null)
            {
                resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{c.Hal}: {body}");
                continue;
            }
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{c.Hal}: {body}");
            using var doc = JsonDocument.Parse(body);
            (doc.RootElement.GetProperty("title").GetString(), doc.RootElement.GetProperty("detail").GetString())
                .Should().Be((c.Title, c.Detail), c.Hal);
        }
    }

    // ── Karar uçları: decline, dismiss, restore (Görev 17) ────────────────────

    /// <summary>Karar uçları (decline, dismiss, restore ve "Evet", <c>confirm</c>: S3b Görev 7; §2.7, §6, Karar 16): <c>stopped</c>'ta
    /// (bayrak açık, bağlantı durdurulmuş ya da silinmiş) 409 <c>matching-stopped</c>, <c>off</c>'ta (bayrak kapalı; bağlantılı ama
    /// bayrağı hiç açılmamış lisans da: hiçbir lisansta sorular açık değil, prod'da "Evet"in tek hâli) 409 <c>questions-off</c>,
    /// ayrıntı Türkçe; aynı kurulum <c>enabled</c>'da 200. Banka lisansı olmayan kiracıda, başka kiracının ya da kiracının banka
    /// lisansı olmayan lisansının hareketinde ve bilinmeyen harekette 404 ("Evet"te müşteri kiracının banka lisansında). Reddedilen
    /// istek hiçbir şey yazmaz: satır, olay ve ödeme.</summary>
    [Theory]
    [InlineData("decline")]
    [InlineData("dismiss")]
    [InlineData("restore")]
    [InlineData("confirm")]
    public async Task Karar_uclari_stopped_409_off_409_bankasiz_kiracida_ya_da_baska_lisansin_hareketi_404(string uc)
    {
        var now = DateTimeOffset.UtcNow;
        var from = uc == "restore" ? PaymentMatchDecision.Dismissed : PaymentMatchDecision.Awaiting;
        Task<BankTransaction> AddDecidableAsync(Guid license) => AddTransferAsync(license, from, now.AddHours(-1),
            row: m => m.DismissReason = from == PaymentMatchDecision.Dismissed ? BankDismissReason.Refund : null);

        var cases = new (string Hal, bool Flag, bool WithSince, ObifinConnectionStatus? Connection, BankQuestionState State,
            string? Title, string? Detail)[]
        {
            ("bağlantı durdurulmuş", true, true, ObifinConnectionStatus.Disabled, BankQuestionState.Stopped,
                "matching-stopped", "Banka bağlantısı durduruldu."),
            ("bağlantı silinmiş, bayrak açık", true, true, null, BankQuestionState.Stopped,
                "matching-stopped", "Banka bağlantısı durduruldu."),
            ("bayrak kapalı", false, true, ObifinConnectionStatus.Verified, BankQuestionState.Off,
                "questions-off", "Havale soruları kapalı."),
            ("bağlantılı, bayrak hiç açılmamış", false, false, ObifinConnectionStatus.Verified, BankQuestionState.Off,
                "questions-off", "Havale soruları kapalı."),
            ("enabled", true, true, ObifinConnectionStatus.Verified, BankQuestionState.Enabled, null, null),
        };
        foreach (var c in cases)
        {
            var tenant = await TenantAsync();
            var license = await AddLicenseAsync(tenant.CustomerId, c.Flag, c.WithSince, c.Connection);
            (await GateAsync(license)).Should().Be(c.State, "ön koşul: {0}", c.Hal);
            var customer = await AddCustomerAsync(license, NewUsername());
            var tx = await AddDecidableAsync(license);

            var resp = await DecisionRawAsync(tenant.Client, tx.Id, uc, revision: 1, customer: customer);
            var body = await resp.Content.ReadAsStringAsync();
            if (c.Title is null)
            {
                resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{c.Hal}: {body}");
                continue;
            }
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{c.Hal}: {body}");
            using (var doc = JsonDocument.Parse(body))
                (doc.RootElement.GetProperty("title").GetString(), doc.RootElement.GetProperty("detail").GetString())
                    .Should().Be((c.Title, c.Detail), c.Hal);
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(new { Decision = from, DecisionRevision = 1 }, c.Hal);
            (await DecisionEventsAsync(tx.Id)).Should().BeEmpty(c.Hal);
            (await BankPaymentsAsync(tx.Id)).Should().BeEmpty(c.Hal);
        }

        var owner = await TenantAsync();
        var bankLicense = await AddLicenseAsync(owner.CustomerId, issuedAt: now.AddDays(-10));
        (await GateAsync(bankLicense)).Should().Be(BankQuestionState.Enabled, "ön koşul: kiracının banka lisansı enabled");
        var ownerCustomer = await AddCustomerAsync(bankLicense, NewUsername());
        var plainLicense = await AddLicenseAsync(owner.CustomerId, flag: false, withSince: false, connection: null,
            issuedAt: now.AddDays(-20));
        var plainTx = await AddDecidableAsync(plainLicense);
        var stranger = await TenantAsync();
        var strangerLicense = await AddLicenseAsync(stranger.CustomerId);
        var strangerCustomer = await AddCustomerAsync(strangerLicense, NewUsername());
        var strangerTx = await AddDecidableAsync(strangerLicense);
        var bankless = await TenantAsync();
        var banklessLicense = await AddLicenseAsync(bankless.CustomerId, flag: false, withSince: false, connection: null);
        var banklessCustomer = await AddCustomerAsync(banklessLicense, NewUsername());
        var banklessTx = await AddDecidableAsync(banklessLicense);
        foreach (var (why, client, txId, customer) in new[]
                 {
                     ("başka kiracının hareketi", owner.Client, strangerTx.Id, ownerCustomer),
                     ("kiracının banka lisansı olmayan lisansındaki hareket", owner.Client, plainTx.Id, ownerCustomer),
                     ("bilinmeyen hareket", owner.Client, Guid.NewGuid(), ownerCustomer),
                     ("banka lisansı olmayan kiracı (Karar 16)", bankless.Client, banklessTx.Id, banklessCustomer),
                 })
            (await DecisionRawAsync(client, txId, uc, revision: 1, customer: customer)).StatusCode
                .Should().Be(HttpStatusCode.NotFound, why);
        foreach (var tx in new[] { plainTx, strangerTx, banklessTx })
        {
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(new { Decision = from, DecisionRevision = 1 }, "404 hiçbir şey yazmaz");
            (await DecisionEventsAsync(tx.Id)).Should().BeEmpty();
            (await BankPaymentsAsync(tx.Id)).Should().BeEmpty();
        }
        (await DecisionRawAsync(stranger.Client, strangerTx.Id, uc, revision: 1, customer: strangerCustomer)).StatusCode
            .Should().Be(HttpStatusCode.OK, "ön koşul: başka kiracı kendi hareketine karar verir");
    }

    /// <summary>Servis hâli kendi denemesinde yeniden okur (§2.7, Karar 16; KVKK K-6): uçun kapısıyla karar arasında bağlantı
    /// durdurulur ya da sorular kapanırsa karar yazılmaz. Uç kapısı bu hâllerde önce 409 döndüğü için bu kol yalnız servis doğrudan
    /// çağrılınca görünür: <c>stopped</c>'ta (bayrak açık, bağlantı durdurulmuş ya da silinmiş)
    /// <see cref="BankDecisionReplyKind.MatchingStopped"/>, <c>off</c>'ta <see cref="BankDecisionReplyKind.QuestionsOff"/>; yanıtta
    /// kararın alanları boş, satır (karar, revizyon, jeton dahil) ve olaylar değişmez. Aynı kurulum <c>enabled</c>'da yazar: sonuç
    /// kurulumdan değil hâlden gelir.</summary>
    [Theory]
    [InlineData("decline")]
    [InlineData("dismiss")]
    [InlineData("restore")]
    public async Task Servis_hali_denemesinde_yeniden_okur_stopped_MatchingStopped_off_QuestionsOff_yazmaz(string uc)
    {
        var now = DateTimeOffset.UtcNow;
        var from = uc == "restore" ? PaymentMatchDecision.Dismissed : PaymentMatchDecision.Awaiting;
        var tenant = await TenantAsync();

        async Task<BankDecisionReply> DecideDirectAsync(Guid license, Guid txId)
        {
            using var scope = _factory.Services.CreateScope();
            var decisions = scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>();
            var actor = new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
            var requestId = Guid.NewGuid();
            return uc switch
            {
                "decline" => await decisions.DeclineAsync(license, txId, 1, requestId, actor, CancellationToken.None),
                "dismiss" => await decisions.DismissAsync(license, txId, 1, requestId, BankDismissReason.OwnTransfer, null, actor,
                    CancellationToken.None),
                _ => await decisions.RestoreAsync(license, txId, 1, requestId, actor, CancellationToken.None),
            };
        }

        var cases = new (string Hal, bool Flag, ObifinConnectionStatus? Connection, BankQuestionState State,
            BankDecisionReplyKind Kind)[]
        {
            ("bağlantı durdurulmuş", true, ObifinConnectionStatus.Disabled, BankQuestionState.Stopped,
                BankDecisionReplyKind.MatchingStopped),
            ("bağlantı silinmiş, bayrak açık", true, null, BankQuestionState.Stopped, BankDecisionReplyKind.MatchingStopped),
            ("bayrak kapalı", false, ObifinConnectionStatus.Verified, BankQuestionState.Off, BankDecisionReplyKind.QuestionsOff),
            ("enabled", true, ObifinConnectionStatus.Verified, BankQuestionState.Enabled, BankDecisionReplyKind.Ok),
        };
        foreach (var c in cases)
        {
            var license = await AddLicenseAsync(tenant.CustomerId, c.Flag, connection: c.Connection);
            (await GateAsync(license)).Should().Be(c.State, "ön koşul: {0}", c.Hal);
            var tx = await AddTransferAsync(license, from, now.AddHours(-1),
                row: m => m.DismissReason = from == PaymentMatchDecision.Dismissed ? BankDismissReason.Refund : null);
            var before = await RowAsync(tx.Id);

            var reply = await DecideDirectAsync(license, tx.Id);

            if (c.Kind == BankDecisionReplyKind.Ok)
            {
                reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "kontrol: aynı kurulum enabled'da yazar");
                (await DecisionEventsAsync(tx.Id)).Should().ContainSingle("kontrol");
                continue;
            }
            reply.Should().Be(new BankDecisionReply(c.Kind, null, null, null, null), c.Hal);
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), c.Hal);
            (await DecisionEventsAsync(tx.Id)).Should().BeEmpty(c.Hal);
        }
    }

    /// <summary>"Hayır" (§6 decline, Karar 19): satır <c>Unmatched</c>, revizyon +1, <c>DecidedVia</c> çağıranın yüzeyi; öneri alanları
    /// (öneri, katman, güven, kanıt, IBAN desteği) ve sorma nedenleri boşalır, <c>Status = NoProposal</c> (bugünkü kaldırma kuralı);
    /// karar anı yazılmaz (Karar 5), eşleştirici sürümü kalır. Olay <c>Declined</c>: reddedilen öneri, istek kimliği, sahibin aktörü,
    /// <c>DetailsJson</c> yalnız <c>{decision, decisionRevision}</c>. Öneriyi IBAN hafızası destekliyorsa IBAN durumu <c>Disputed</c>
    /// olur (§2.5): satırı yoksa yazılır (son havale işlem anı), varsa işaretlenir ve son havale ileri gider (ileri tarih şimdiye
    /// kırpılır). Öneri IBAN'sızsa (hareketin özeti olsa da) IBAN durumu yazılmaz.</summary>
    [Fact]
    public async Task Hayir_Unmatched_oneri_ve_nedenler_bosalir_IBAN_destekliyse_Disputed()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license, NewUsername());
        var newHash = NewHash();
        var knownHash = NewHash();
        var plainHash = NewHash();
        var supported = await AddProposedAsync(license, customer, now.AddHours(-3), newHash, supportedByIban: true);
        var future = await AddProposedAsync(license, customer, now.AddHours(2), knownHash, supportedByIban: true);
        await AddIbanStateAsync(license, knownHash, now.AddDays(-5));
        var unsupported = await AddProposedAsync(license, customer, now.AddHours(-2), plainHash, supportedByIban: false);
        var before = await RowAsync(supported.Id);
        before.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting, Status = PaymentMatchStatus.Proposed, ProposedWpfCustomerId = (Guid?)customer,
            SupportedByIbanMemory = true,
        }, "ön koşul: IBAN destekli öneriyle sorulan havale");
        before.AskReasons.Should().NotBeNull("ön koşul");

        var requestId = Guid.NewGuid();
        (await DecideOkAsync(tenant.Client, supported.Id, "decline", revision: 1, requestId))
            .Should().Be(new BankDecisionResultDto("unmatched", 2));

        (await RowAsync(supported.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Unmatched,
            DecisionRevision = 2,
            DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Panel,
            Status = PaymentMatchStatus.NoProposal,
            ProposedWpfCustomerId = (Guid?)null,
            Layer = PaymentMatchLayer.None,
            Confidence = 0m,
            Evidence = (string?)null,
            SupportedByIbanMemory = false,
            AskReasons = (string?)null,
            DecidedAt = (DateTimeOffset?)null,
            PaymentId = (Guid?)null,
            MatcherVersion = before.MatcherVersion,
        });
        var declined = (await DecisionEventsAsync(supported.Id)).Should().ContainSingle().Subject;
        declined.Should().BeEquivalentTo(new
        {
            LicenseId = license,
            TxId = (Guid?)supported.Id,
            Action = BankDecisionActions.Declined,
            RequestId = (Guid?)requestId,
            ActorKind = BankDecisionActorKind.Owner,
            OperatorId = (Guid?)null,
            Surface = BankDecisionSurface.Panel,
            WpfCustomerId = (Guid?)customer,
            ReasonCode = (string?)null,
            AskReasons = (string?)null,
            WouldAutoApprove = (bool?)null,
            OrderSetReliable = (bool?)null,
            ExpectationId = (Guid?)null,
            PaymentId = (Guid?)null,
            RuleVersion = BankAutoApproveRule.Version,
        });
        DecisionDetails(declined).Should().Be(("unmatched", 2));
        var states = await IbanStatesAsync(license);
        states.Select(s => s.IbanHash).Should().BeEquivalentTo(new[] { newHash, knownHash }, "satırı olmayan IBAN'ın durumu yazılır");
        states.Single(s => s.IbanHash == newHash).Should().BeEquivalentTo(
            new { Disputed = true, Shared = false, LastTransferAt = supported.OccurredAt });
        states.Single(s => s.IbanHash == knownHash).Disputed.Should().BeFalse("başka IBAN'ın durumuna dokunulmaz");

        var beforeFuture = DateTimeOffset.UtcNow;
        await DecideOkAsync(tenant.Client, future.Id, "decline", revision: 1);
        var afterFuture = DateTimeOffset.UtcNow;
        var known = (await IbanStatesAsync(license)).Single(s => s.IbanHash == knownHash);
        (known.Disputed, known.Shared).Should().Be((true, false), "var olan IBAN durumu işaretlenir");
        known.LastTransferAt.Should().BeOnOrAfter(beforeFuture).And.BeOnOrBefore(afterFuture,
            "son havale ileri gider; ileri tarihli havale şimdiye kırpılır");

        await DecideOkAsync(tenant.Client, unsupported.Id, "decline", revision: 1);
        (await RowAsync(unsupported.Id)).Decision.Should().Be(PaymentMatchDecision.Unmatched);
        (await IbanStatesAsync(license)).Select(s => s.IbanHash).Should().BeEquivalentTo(new[] { newHash, knownHash },
            "öneri IBAN'sızsa IBAN durumu yazılmaz");
    }

    /// <summary>409 ayrımı (tasarım §3, Karar 6; "Evet" de, S3b Karar 4): gönderilen revizyon güncel değilse taze satır
    /// <c>Awaiting</c> ise <c>stale</c> (revizyonu sistem artırdı: madde 11, yeniden değerlendirme), değilse <c>already-decided</c>;
    /// uzantılar satırın kararı, revizyonu, <c>DecidedVia</c>'sı ve kararın anı (hareketin son olayının anı, Karar 5; değerlendirme
    /// olayı değil). Geçersiz geçiş (decline yalnız <c>Awaiting</c>'den, dismiss ve "Evet" <c>Awaiting</c> ya da <c>Unmatched</c>'ten,
    /// restore <c>Dismissed</c>'tan) ve karar katmanına girmemiş ya da satırsız hareket revizyon tutsa da <c>stale</c>. Hiçbiri
    /// yazmaz: satır, olay ve ödeme.</summary>
    [Fact]
    public async Task Revizyon_tutmazsa_Awaitingde_stale_degilse_already_decided_uzantilariyla_gecersiz_gecis_stale()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license, NewUsername());

        // Başka yerde verilmiş kararlar: sahibin panelden "Hayır"ı ve WPF'ten "Müşteri ödemesi değil"i; ikisinden önce değerlendirme.
        var declined = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-6));
        var dismissed = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-5));
        foreach (var tx in new[] { declined, dismissed })
            await AddEventAsync(license, tx.Id, BankDecisionActions.Evaluated, now.AddHours(-4), null);
        await DecideOkAsync(tenant.Client, declined.Id, "decline", revision: 1);
        await DecideOkAsync(tenant.Client, dismissed.Id, "dismiss", revision: 1, userAgent: WpfUserAgent);
        var declinedAt = (await DecisionEventsAsync(declined.Id)).Single(e => e.Action == BankDecisionActions.Declined).CreatedAt;
        var dismissedAt = (await DecisionEventsAsync(dismissed.Id)).Single(e => e.Action == BankDecisionActions.Dismissed).CreatedAt;

        // Revizyonu sistem artırmış soru (madde 11 ya da yeniden değerlendirme).
        var bumped = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), row: m => m.DecisionRevision = 2);
        var unmatched = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-2));
        var awaiting = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        var closed = await AddClosedAsync(license, now.AddHours(-2));
        var excluded = await AddTransferAsync(license, PaymentMatchDecision.Excluded, now.AddHours(-2));
        var dismissedRow = await AddTransferAsync(license, PaymentMatchDecision.Dismissed, now.AddHours(-2),
            row: m => m.DismissReason = BankDismissReason.Refund);
        var shadow = await AddTransferAsync(license, PaymentMatchDecision.None, now.AddHours(-2));
        var unrowed = await AddTxAsync(license, now.AddHours(-2));
        var rowed = new[] { declined, dismissed, bumped, unmatched, awaiting, closed, excluded, dismissedRow, shadow };
        var rowsBefore = new Dictionary<Guid, PaymentMatch>();
        foreach (var tx in rowed) rowsBefore[tx.Id] = await RowAsync(tx.Id);
        var eventsBefore = await WithDbAsync(db => db.BankDecisionEvents.AsNoTracking().CountAsync(e => e.LicenseId == license));

        foreach (var uc in new[] { "decline", "dismiss", "confirm" })
            foreach (var revision in new[] { 1, 3 })
                await ExpectConflictAsync(tenant.Client, bumped.Id, uc, revision, "stale", customer);

        foreach (var (tx, uc, decision, via, at) in new[]
                 {
                     (declined, "decline", "unmatched", "panel", declinedAt),
                     (declined, "dismiss", "unmatched", "panel", declinedAt),
                     (declined, "confirm", "unmatched", "panel", declinedAt),
                     (dismissed, "dismiss", "dismissed", "wpf", dismissedAt),
                     (dismissed, "restore", "dismissed", "wpf", dismissedAt),
                     (dismissed, "confirm", "dismissed", "wpf", dismissedAt),
                 })
        {
            var problem = await ExpectConflictAsync(tenant.Client, tx.Id, uc, revision: 1, "already-decided", customer);
            problem.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
            problem.GetProperty("decision").GetString().Should().Be(decision, uc);
            problem.GetProperty("decisionRevision").GetInt32().Should().Be(2, uc);
            problem.GetProperty("decidedVia").GetString().Should().Be(via, uc);
            problem.GetProperty("decidedAt").GetDateTimeOffset().Should().Be(at, "{0}: kararın anı hareketin son olayından", uc);
        }

        foreach (var (tx, uc, revision) in new[]
                 {
                     (unmatched, "decline", 1), (dismissedRow, "decline", 1), (closed, "decline", 1),
                     (awaiting, "restore", 1), (unmatched, "restore", 1),
                     (dismissedRow, "dismiss", 1), (closed, "dismiss", 1), (excluded, "dismiss", 1),
                     (dismissedRow, "confirm", 1), (closed, "confirm", 1), (excluded, "confirm", 1),
                     (shadow, "decline", 0), (shadow, "dismiss", 0), (unrowed, "dismiss", 0),
                     (shadow, "confirm", 0), (unrowed, "confirm", 0),
                 })
            await ExpectConflictAsync(tenant.Client, tx.Id, uc, revision, "stale", customer);

        foreach (var tx in rowed)
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(rowsBefore[tx.Id], o => o.Excluding(m => m.BankTransaction),
                "409 hiçbir şey yazmaz");
        (await WithDbAsync(db => db.PaymentMatches.AsNoTracking().AnyAsync(m => m.BankTransactionId == unrowed.Id)))
            .Should().BeFalse("satırsız harekete satır yazılmaz");
        (await WithDbAsync(db => db.BankDecisionEvents.AsNoTracking().CountAsync(e => e.LicenseId == license)))
            .Should().Be(eventsBefore, "409 olay yazmaz");
        (await WithDbAsync(db => db.Payments.AsNoTracking().CountAsync(p => p.LicenseId == license)))
            .Should().Be(0, "409 ödeme yazmaz");
    }

    /// <summary>Aynı <c>requestId</c> (tasarım §3, Karar 6, 19; "Evet" de, S3b Karar 5): yinelenen istek 200 ve ilk yanıtı alır
    /// (olayın <c>{decision, decisionRevision}</c>'ı), hiçbir şey yazılmaz; araya başka karar (geri aç) girse ve istek bayat revizyon
    /// taşısa da. Yinelenen "Evet" ikinci olay ve ikinci banka satırı yazmaz. İstek kimliği hareketin olayında aranır: aynı kimlik
    /// başka harekette yeni karardır.</summary>
    [Fact]
    public async Task Ayni_requestId_200_ilk_yanit_ikinci_olay_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3));

        var dismissId = Guid.NewGuid();
        var first = await DecideOkAsync(tenant.Client, tx.Id, "dismiss", revision: 1, dismissId);
        first.Should().Be(new BankDecisionResultDto("dismissed", 2));
        (await DecideOkAsync(tenant.Client, tx.Id, "dismiss", revision: 1, dismissId))
            .Should().Be(first, "yinelenen istek ilk yanıtı alır");
        (await DecideOkAsync(tenant.Client, tx.Id, "restore", revision: 2)).Should().Be(new BankDecisionResultDto("unmatched", 3));
        (await DecideOkAsync(tenant.Client, tx.Id, "dismiss", revision: 1, dismissId, reason: "refund"))
            .Should().Be(first, "araya geri açma girse de yanıt ilk kararınki");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.DecisionRevision, row.DismissReason)
            .Should().Be((PaymentMatchDecision.Unmatched, 3, (BankDismissReason?)null), "yinelenen istek yazmaz");
        (await DecisionEventsAsync(tx.Id)).Select(e => e.Action)
            .Should().Equal(BankDecisionActions.Dismissed, BankDecisionActions.Restored);

        var declined = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        var declineId = Guid.NewGuid();
        var declinedFirst = await DecideOkAsync(tenant.Client, declined.Id, "decline", revision: 1, declineId);
        declinedFirst.Should().Be(new BankDecisionResultDto("unmatched", 2));
        (await DecideOkAsync(tenant.Client, declined.Id, "decline", revision: 1, declineId)).Should().Be(declinedFirst);
        (await DecisionEventsAsync(declined.Id)).Should().ContainSingle().Which.RequestId.Should().Be(declineId);

        var other = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        (await DecideOkAsync(tenant.Client, other.Id, "dismiss", revision: 1, dismissId))
            .Should().Be(new BankDecisionResultDto("dismissed", 2), "istek kimliği bu hareketin olayında aranır");
        (await DecisionEventsAsync(other.Id)).Should().ContainSingle();

        var customer = await AddCustomerAsync(license, NewUsername());
        var confirmed = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddMinutes(-50));
        var confirmId = Guid.NewGuid();
        var confirmedFirst = await DecideOkAsync(tenant.Client, confirmed.Id, "confirm", revision: 1, confirmId, customer: customer);
        confirmedFirst.Should().Be(new BankDecisionResultDto("approved", 2));
        (await DecideOkAsync(tenant.Client, confirmed.Id, "confirm", revision: 1, confirmId, customer: customer))
            .Should().Be(confirmedFirst, "yinelenen 'Evet' ilk yanıtı alır");
        (await DecisionEventsAsync(confirmed.Id)).Should().ContainSingle().Which.RequestId.Should().Be(confirmId);
        (await BankPaymentsAsync(confirmed.Id)).Should().ContainSingle("yinelenen 'Evet' ikinci banka satırı yazmaz");
        var otherConfirmed = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddMinutes(-40));
        (await DecideOkAsync(tenant.Client, otherConfirmed.Id, "confirm", revision: 1, confirmId, customer: customer))
            .Should().Be(new BankDecisionResultDto("approved", 2), "istek kimliği bu hareketin olayında aranır");
        (await BankPaymentsAsync(otherConfirmed.Id)).Should().ContainSingle();
    }

    /// <summary>"Müşteri ödemesi değil" (§6, §12, Karar 19): gerekçe kapalı küme ve telde kebab (<c>own-transfer</c>,
    /// <c>marketplace-payout</c>, <c>refund</c>, <c>other</c>); bilinmeyen, boş ya da enum adıyla gelen gerekçe 400
    /// <c>invalid-reason</c>, <c>other</c> dışında not 400 <c>note-not-allowed</c>, 300 karakteri aşan not 400 <c>note-too-long</c>;
    /// <c>requestId</c> ya da <c>decisionRevision</c> yoksa 400 <c>invalid-request</c>. Kapatma <c>Awaiting</c>'den ve
    /// <c>Unmatched</c>'ten; gerekçe ve not (yalnız <c>other</c>'da, en çok 300) satıra yazılır, liste aynı kebab'ı döner; olay
    /// gerekçeyi (enum adı) taşır, notu hiçbir alanında taşımaz. Geri açma satırı <c>Unmatched</c> yapar, gerekçeyi ve notu
    /// boşaltır.</summary>
    [Fact]
    public async Task Dismiss_gerekce_kapali_kume_not_yalniz_other_300_restore_gerekceyi_bosaltir_olaya_not_yazilmaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var note = NewLetters(DismissNoteMaxLength);
        var probe = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-6));
        var probeBefore = await RowAsync(probe.Id);

        foreach (var (why, reason, text, title) in new (string, string?, string?, string)[]
                 {
                     ("gerekçe yok", null, null, "invalid-reason"),
                     ("boş gerekçe", "", null, "invalid-reason"),
                     ("bilinmeyen gerekçe", "bogus", null, "invalid-reason"),
                     ("telde kebab: enum adı geçmez", nameof(BankDismissReason.OwnTransfer), null, "invalid-reason"),
                     ("not yalnız other'da", "refund", note, "note-not-allowed"),
                     ("not en çok 300 karakter", "other", note + "x", "note-too-long"),
                 })
        {
            var resp = await PostDecisionAsync(tenant.Client, probe.Id, "dismiss",
                new { reason, note = text, decisionRevision = 1, requestId = Guid.NewGuid() });
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, why);
            (await TitleAsync(resp)).Should().Be(title, why);
        }
        foreach (var (why, uc, body) in new (string, string, object)[]
                 {
                     ("requestId yok", "dismiss", new { reason = "refund", decisionRevision = 1 }),
                     ("boş requestId", "dismiss", new { reason = "refund", decisionRevision = 1, requestId = Guid.Empty }),
                     ("decisionRevision yok", "dismiss", new { reason = "refund", requestId = Guid.NewGuid() }),
                     ("decline'da requestId yok", "decline", new { decisionRevision = 1 }),
                     ("restore'da decisionRevision yok", "restore", new { requestId = Guid.NewGuid() }),
                 })
        {
            var resp = await PostDecisionAsync(tenant.Client, probe.Id, uc, body);
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, why);
            (await TitleAsync(resp)).Should().Be("invalid-request", why);
        }
        (await RowAsync(probe.Id)).Should().BeEquivalentTo(probeBefore, o => o.Excluding(m => m.BankTransaction), "400 yazmaz");
        (await DecisionEventsAsync(probe.Id)).Should().BeEmpty();

        var codes = new (string Code, BankDismissReason Reason, PaymentMatchDecision From)[]
        {
            ("own-transfer", BankDismissReason.OwnTransfer, PaymentMatchDecision.Awaiting),
            ("marketplace-payout", BankDismissReason.MarketplacePayout, PaymentMatchDecision.Unmatched),
            ("refund", BankDismissReason.Refund, PaymentMatchDecision.Awaiting),
            ("other", BankDismissReason.Other, PaymentMatchDecision.Unmatched),
        };
        var dismissed = new List<BankTransaction>();
        foreach (var (code, reason, from) in codes)
        {
            var tx = await AddTransferAsync(license, from, now.AddHours(-5 + dismissed.Count));
            var text = reason == BankDismissReason.Other ? note : null;
            (await DecideOkAsync(tenant.Client, tx.Id, "dismiss", revision: 1, reason: code, note: text))
                .Should().Be(new BankDecisionResultDto("dismissed", 2), code);
            var row = await RowAsync(tx.Id);
            (row.Decision, row.DecisionRevision, row.DismissReason, row.DismissNote)
                .Should().Be((PaymentMatchDecision.Dismissed, 2, (BankDismissReason?)reason, text), code);
            var dismissal = (await DecisionEventsAsync(tx.Id)).Should().ContainSingle(code).Subject;
            (dismissal.Action, dismissal.ReasonCode, dismissal.WpfCustomerId)
                .Should().Be((BankDecisionActions.Dismissed, reason.ToString(), (Guid?)null), code);
            DecisionDetails(dismissal).Should().Be(("dismissed", 2), code);
            dismissed.Add(tx);
        }
        (await ListAsync(tenant.Client, "dismissed")).Items.Select(i => (i.Id, i.DismissReason)).Should().BeEquivalentTo(
            dismissed.Select((tx, i) => (tx.Id, (string?)codes[i].Code)), "liste aynı kebab'ı döner");

        var withNote = dismissed[^1];
        (await DecideOkAsync(tenant.Client, withNote.Id, "restore", revision: 2))
            .Should().Be(new BankDecisionResultDto("unmatched", 3));
        var restored = await RowAsync(withNote.Id);
        (restored.Decision, restored.DecisionRevision, restored.DismissReason, restored.DismissNote, restored.DecidedVia)
            .Should().Be((PaymentMatchDecision.Unmatched, 3, (BankDismissReason?)null, (string?)null,
                (BankDecisionSurface?)BankDecisionSurface.Panel));
        var events = await DecisionEventsAsync(withNote.Id);
        events.Select(e => (e.Action, e.ReasonCode))
            .Should().Equal((BankDecisionActions.Dismissed, nameof(BankDismissReason.Other)), (BankDecisionActions.Restored, null));
        DecisionDetails(events[1]).Should().Be(("unmatched", 3));
        events.Should().AllSatisfy(e => new[] { e.Action, e.ReasonCode, e.AskReasons, e.DetailsJson }
            .Should().NotContain(s => s != null && s.Contains(note), "not olaya yazılmaz (§2.6, §12)"));
    }

    /// <summary>Olayın aktörü (§2.6, §11.1; <see cref="BankActor"/>): personel <c>Staff</c> + <c>OperatorId</c> + <c>Panel</c>, sahip
    /// <c>Owner</c> + <c>Panel</c>, WPF User-Agent'ıyla sahip <c>Owner</c> + <c>Wpf</c>; satırın <c>DecidedVia</c>'sı aynı yüzey. Dört
    /// karar ucu da ("Evet" dahil, S3b Görev 7) aynı kuralla yazar; "Evet"in banka satırında onaylayan personel Id'si yalnız
    /// personelde.</summary>
    [Theory]
    [InlineData("personel")]
    [InlineData("sahip")]
    [InlineData("wpf")]
    public async Task Olay_aktoru_role_ve_yuzeye_gore(string cagiran)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var (client, kind, operatorId, surface, userAgent) = cagiran switch
        {
            "personel" => await StaffCallerAsync(tenant.Client),
            "sahip" => (tenant.Client, BankDecisionActorKind.Owner, (Guid?)null, BankDecisionSurface.Panel, (string?)null),
            _ => (tenant.Client, BankDecisionActorKind.Owner, (Guid?)null, BankDecisionSurface.Wpf, WpfUserAgent),
        };
        if (cagiran == "wpf") client.DefaultRequestHeaders.Add(BankLicenseHeader, license.ToString());
        var customer = await AddCustomerAsync(license, NewUsername());
        var declined = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        var dismissed = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        var confirmed = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddMinutes(-30));

        await DecideOkAsync(client, declined.Id, "decline", revision: 1, userAgent: userAgent);
        await DecideOkAsync(client, dismissed.Id, "dismiss", revision: 1, userAgent: userAgent);
        await DecideOkAsync(client, dismissed.Id, "restore", revision: 2, userAgent: userAgent);
        await DecideOkAsync(client, confirmed.Id, "confirm", revision: 1, userAgent: userAgent, customer: customer);

        var events = (await DecisionEventsAsync(declined.Id)).Concat(await DecisionEventsAsync(dismissed.Id))
            .Concat(await DecisionEventsAsync(confirmed.Id)).ToList();
        events.Select(e => e.Action).Should().Equal(BankDecisionActions.Declined, BankDecisionActions.Dismissed,
            BankDecisionActions.Restored, BankDecisionActions.Confirmed);
        events.Should().AllSatisfy(e => (e.ActorKind, e.OperatorId, e.Surface).Should().Be((kind, operatorId, surface)));
        foreach (var tx in new[] { declined, dismissed, confirmed })
            (await RowAsync(tx.Id)).DecidedVia.Should().Be(surface, "satırın DecidedVia'sı çağıranın yüzeyi");
        (await BankPaymentsAsync(confirmed.Id)).Should().ContainSingle().Which.ApprovedByOperatorId
            .Should().Be(operatorId, "personel onayında onaylayan personel");
    }

    /// <summary>Kararın anı ve Onaylananlar'ın onaylayanı yalnız karar olaylarından (S3b planı Karar 19; S3a devri,
    /// <see cref="BankDecisionActions.DecisionActions"/>): hareketin <c>TxId</c>'sini taşıyan daha yeni karar dışı olay (tohum: başka
    /// aktörün <c>ListViewed</c>'i ya da geri dönülen imajın bilmediği bir ad) <c>already-decided</c>'ın <c>decidedAt</c>'ini ve
    /// onaylayanı değiştirmez. Beş karar ucu aynı yardımcıyı okur: bayat decline "Hayır"ın, bayat dismiss ve restore kapatmanın, bayat
    /// confirm ve geri alma onayın, onayı geri alınmış satırın bayat geri alması geri almanın anını alır; liste onaylayanı "Evet"in
    /// aktöründen (sahip) verir, sonraki personel olayından değil.</summary>
    [Fact]
    public async Task Karar_ani_yalniz_karar_olaylarindan()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license, NewUsername());
        var declined = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-4));
        var dismissed = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3));
        var confirmed = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        var reverted = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        await DecideOkAsync(tenant.Client, declined.Id, "decline", revision: 1);
        await DecideOkAsync(tenant.Client, dismissed.Id, "dismiss", revision: 1);
        await DecideOkAsync(tenant.Client, confirmed.Id, "confirm", revision: 1, customer: customer);
        await DecideOkAsync(tenant.Client, reverted.Id, "confirm", revision: 1, customer: customer);
        (await RevertRawAsync(tenant.Client, reverted.Id, "other", revision: 2)).StatusCode
            .Should().Be(HttpStatusCode.OK, "ön koşul: onay geri alındı");
        var decidedAt = new Dictionary<Guid, DateTimeOffset>();
        foreach (var tx in new[] { declined, dismissed, confirmed, reverted })
            decidedAt[tx.Id] = (await DecisionEventsAsync(tx.Id)).Last().CreatedAt;
        (await DecisionEventsAsync(reverted.Id)).Last().Action.Should().Be(BankDecisionActions.Reverted, "ön koşul");

        // Karar dışı, daha yeni ve başka aktörlü olaylar hareketin TxId'siyle.
        var unknown = $"Gelecek{NewLetters(6)}";
        foreach (var (tx, action) in new[]
                 {
                     (declined, BankDecisionActions.ListViewed), (dismissed, unknown), (confirmed, BankDecisionActions.ListViewed),
                     (reverted, unknown),
                 })
            await AddForeignEventAsync(license, tx.Id, action, now.AddMinutes(5), BankDecisionActorKind.Staff);

        foreach (var (tx, uc, revision) in new[]
                 {
                     (declined, "decline", 1), (dismissed, "dismiss", 1), (dismissed, "restore", 1), (confirmed, "confirm", 1),
                 })
        {
            var problem = await ExpectConflictAsync(tenant.Client, tx.Id, uc, revision, "already-decided", customer);
            problem.GetProperty("decidedAt").GetDateTimeOffset().Should().Be(decidedAt[tx.Id],
                "{0}: kararın anı son karar olayından, sonraki karar dışı olaydan değil", uc);
        }
        foreach (var (tx, revision, why) in new[] { (confirmed, 1, "onaylı satır"), (reverted, 2, "onayı geri alınmış satır") })
        {
            var resp = await RevertRawAsync(tenant.Client, tx.Id, "other", revision);
            var body = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{why}: {body}");
            using var doc = JsonDocument.Parse(body);
            doc.RootElement.GetProperty("title").GetString().Should().Be("already-decided", why);
            doc.RootElement.GetProperty("decidedAt").GetDateTimeOffset().Should().Be(decidedAt[tx.Id],
                $"{why}: geri almanın already-decided'ı da son karar olayından");
        }

        var item = (await ListAsync(tenant.Client, "approved")).Items.Should().ContainSingle().Subject;
        (item.Id, item.ApprovedBy).Should().Be((confirmed.Id, "owner"),
            "onaylayan son karar olayının (Confirmed) aktörü; sonraki personel olayı karar değil");
    }

    /// <summary>Geri açma öneriyi ve nedenleri boşaltır (S3b planı Karar 23; S3a PR kalıntısı (i)): §3'te <c>Unmatched</c> = öneri ve
    /// aday yok; restore decline'ın kuralını uygular (öneri alanları, nedenler; kararsız öneri <c>NoProposal</c>'a iner), gerekçe ve not
    /// boşalır, eşleştirici sürümü kalır. Eşleşmeyenler listesi kalkan önerinin nedenini göstermez. Geri açılan satırda "Hayır" ya da geri
    /// alma olayı yoktur: yeni IBAN bağında yeniden değerlendirme (S3a Karar 15) onu yeni önerisiyle yine sorar.</summary>
    [Fact]
    public async Task Geri_acma_oneriyi_ve_nedenleri_bosaltir_satir_yeni_bagda_sorulabilir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var proposed = await AddCustomerAsync(license, NewUsername());
        var owner = await AddCustomerAsync(license, NewUsername(), "tiktok");
        var hash = NewHash();
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2),
            tx: t =>
            {
                t.CounterpartyIbanHash = hash;
                t.CounterpartyIbanHashValid = true;
            },
            row: m =>
            {
                m.ProposedWpfCustomerId = proposed;
                m.Status = PaymentMatchStatus.Proposed;
                m.Layer = PaymentMatchLayer.UsernameInDescription;
                m.Confidence = 0.8m;
                m.Evidence = "username";
                m.AskReasons = BankAskReasons.Format([BankAskReason.UsernameOnly]);
            });
        await DecideOkAsync(tenant.Client, tx.Id, "dismiss", revision: 1, reason: "refund");
        var dismissedRow = await RowAsync(tx.Id);
        (dismissedRow.ProposedWpfCustomerId, dismissedRow.AskReasons).Should().Be(((Guid?)proposed, "UsernameOnly"),
            "ön koşul: kapatma öneriyi ve nedenleri korur");

        (await DecideOkAsync(tenant.Client, tx.Id, "restore", revision: 2)).Should().Be(new BankDecisionResultDto("unmatched", 3));

        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Unmatched,
            DecisionRevision = 3,
            Status = PaymentMatchStatus.NoProposal,
            ProposedWpfCustomerId = (Guid?)null,
            Layer = PaymentMatchLayer.None,
            Confidence = 0m,
            Evidence = (string?)null,
            SupportedByIbanMemory = false,
            AskReasons = (string?)null,
            DismissReason = (BankDismissReason?)null,
            DismissNote = (string?)null,
            DecidedAt = (DateTimeOffset?)null,
            PaymentId = (Guid?)null,
            MatcherVersion = dismissedRow.MatcherVersion,
        }, "geri açma decline'ın kuralıyla öneriyi ve nedenleri boşaltır");
        var listed = (await ListAsync(tenant.Client, "unmatched")).Items.Should().ContainSingle().Subject;
        (listed.Proposal, listed.Layer, listed.ManualCustomer).Should().Be(((BankCustomerRef?)null, (string?)null,
            (BankCustomerRef?)null));
        listed.AskReasons.Should().BeEmpty("kalkan önerinin nedeni gösterilmez");
        (await DecisionEventsAsync(tx.Id)).Select(e => e.Action)
            .Should().Equal(BankDecisionActions.Dismissed, BankDecisionActions.Restored);

        await AddBondAsync(license, owner, hash, DateTimeOffset.UtcNow);

        (await ReevaluateAsync(tx.Id)).Should().BeTrue("geri açılan satır yeni bağda yeniden sorulur");
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 4,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)owner,
            Layer = PaymentMatchLayer.IbanMemory,
        });
    }

    /// <summary>Elle eşlenmiş <c>Unmatched</c> satır (değerlendirmeden önce yöneticinin dekontsuz elle eşlemesi: karar anı dolu, dekont
    /// yok; S3b planı Karar 2, 18): eşleşmeyenler öğesi yöneticinin seçtiği müşteriyi önerinin yanında taşır
    /// (<see cref="BankTransferItem.ManualCustomer"/> = <c>ActualWpfCustomerId</c>'nin başvurusu), öneri <c>Proposal</c>'da kalır.
    /// Öbür müşteri başvuruları gibi: silinmiş müşterinin kullanıcı adı yok (Id ve platform döner), KVKK'nın boşalttığı
    /// (<c>ActualWpfCustomerId</c> boş) satırda alan boş. Karar anı boş <c>Unmatched</c> satırda alan boştur (gerçek müşteri dolu olsa da),
    /// kapatılan ve onaylanan listelerde de boş.</summary>
    [Fact]
    public async Task Elle_eslenmis_Unmatched_satir_yoneticinin_musterisini_ManualCustomerda_tasir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var proposedUsername = NewUsername();
        var proposed = await AddCustomerAsync(license, proposedUsername);
        var manualUsername = NewUsername();
        var manual = await AddCustomerAsync(license, manualUsername, "tiktok");
        var purgedManual = await AddCustomerAsync(license, NewUsername(), "youtube");
        await WithDbAsync(async db =>
        {
            (await db.WpfCustomerProjections.SingleAsync(c => c.Id == purgedManual)).MarkPurged(now);
            await db.SaveChangesAsync();
        });
        var decidedAt = now.AddMinutes(-30);

        void Manual(PaymentMatch m, Guid? actual, DateTimeOffset? at)
        {
            m.ProposedWpfCustomerId = proposed;
            m.Layer = PaymentMatchLayer.UsernameInDescription;
            m.Status = PaymentMatchStatus.ManualOnly;
            m.ActualWpfCustomerId = actual;
            m.DecidedAt = at;
        }

        var manualRow = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-5),
            row: m => Manual(m, manual, decidedAt));
        var purgedRow = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-4),
            row: m => Manual(m, purgedManual, decidedAt));
        var scrubbedRow = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-3),
            row: m => Manual(m, null, decidedAt));
        var undecidedRow = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-2),
            row: m => Manual(m, manual, null));
        await AddTransferAsync(license, PaymentMatchDecision.Dismissed, now.AddHours(-1), row: m =>
        {
            Manual(m, manual, decidedAt);
            m.DismissReason = BankDismissReason.Other;
        });
        await AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, now.AddHours(-1.5), row: m =>
        {
            Manual(m, manual, decidedAt);
            m.Status = PaymentMatchStatus.ConfirmedByHuman;
        });

        var items = (await ListAsync(tenant.Client, "unmatched")).Items;
        items.Select(i => i.Id).Should().Equal(undecidedRow.Id, scrubbedRow.Id, purgedRow.Id, manualRow.Id);
        var proposalRef = new BankCustomerRef(proposed.ToString("N"), proposedUsername, Platform);
        items.Select(i => (i.Proposal, i.ManualCustomer)).Should().Equal(
            ((BankCustomerRef?)proposalRef, (BankCustomerRef?)null),
            (proposalRef, null),
            (proposalRef, new BankCustomerRef(purgedManual.ToString("N"), null, "youtube")),
            (proposalRef, new BankCustomerRef(manual.ToString("N"), manualUsername, "tiktok")));
        items[0].Layer.Should().Be("usernameindescription", "öneri ve katmanı yerinde kalır");
        (await ListAsync(tenant.Client, "dismissed")).Items.Should().ContainSingle()
            .Which.ManualCustomer.Should().BeNull("kapatılanlarda alan boş");
        (await ListAsync(tenant.Client, "approved")).Items.Should().ContainSingle()
            .Which.ManualCustomer.Should().BeNull("Onaylananlar'da alan boş");
    }

    /// <summary>Müşteri başvurusunun <c>username</c>'i gösterilen tanıtıcıdır (<see cref="CustomerHandle"/>; ortak sözleşme
    /// 2026-12-19): YouTube kanal kimliğiyle kayıtlı müşteride görünen ad (<c>@</c> eklenmez, silinmez), o boşsa ad soyad, o da
    /// yoksa <c>YouTube …XXXX</c>; kanal kimliği yanıtta hiç geçmez. Başka platformun kanal kimliği biçimli kullanıcı adı ve kanal
    /// kimliğiyle kayıtlı olmayan YouTube müşterisi (kullanıcı adı zaten handle, görünen adı ad soyad) aynen döner. Silinmiş
    /// müşteride bugünkü davranış: tanıtıcı boş, Id ve platform döner. Öneri (<c>awaiting</c>) ve elle eşlemenin müşterisi
    /// (<c>unmatched</c>) aynı kuraldan geçer.</summary>
    [Fact]
    public async Task Kanal_kimlikli_musteride_username_handle_tasir_baska_platform_aynen_silinmis_bos()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var handle = $"@{NewLetters(10)}";
        var plainName = $"Gorunen {NewLetters(8)}";
        var fullName = $"Alici {NewLetters(8)}";
        var nameless = NewChannelId();
        var foreignUsername = NewChannelId();
        var handleUsername = $"kanal_{NewLetters(10)}";
        var cases = new (string Username, string Platform, Action<WpfCustomerProjection>? Shape, string Expected)[]
        {
            (NewChannelId(), YouTube, c => { c.DisplayName = handle; c.FullName = fullName; }, handle),
            (NewChannelId(), YouTube, c => c.DisplayName = plainName, plainName),
            (NewChannelId(), YouTube, c => { c.DisplayName = "  "; c.FullName = fullName; }, fullName),
            (nameless, YouTube, null, $"YouTube …{nameless[^4..]}"),
            (foreignUsername, Platform, c => c.DisplayName = handle, foreignUsername),
            (handleUsername, YouTube, c => c.DisplayName = fullName, handleUsername),
        };
        var expected = new List<BankCustomerRef>();
        var transfers = new List<Guid>();
        for (var i = 0; i < cases.Length; i++)
        {
            var (username, platform, shape, shown) = cases[i];
            var customer = await AddCustomerAsync(license, username, platform, shape);
            expected.Add(new BankCustomerRef(customer.ToString("N"), shown, platform));
            transfers.Add((await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-10 + i), row: m =>
            {
                m.ProposedWpfCustomerId = customer;
                m.Layer = PaymentMatchLayer.NameAmount;
            })).Id);
        }
        var purgedChannelId = NewChannelId();
        var purged = await AddCustomerAsync(license, purgedChannelId, YouTube, c => c.DisplayName = handle);
        await WithDbAsync(async db =>
        {
            (await db.WpfCustomerProjections.SingleAsync(c => c.Id == purged)).MarkPurged(now);
            await db.SaveChangesAsync();
        });
        expected.Add(new BankCustomerRef(purged.ToString("N"), null, YouTube));
        transfers.Add((await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), row: m =>
        {
            m.ProposedWpfCustomerId = purged;
            m.Layer = PaymentMatchLayer.NameAmount;
        })).Id);

        var response = await SendAsync(tenant.Client, $"{Route}?state=awaiting");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var items = JsonSerializer.Deserialize<BankTransferPage>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Items;
        // Liste en yeniden: havaleler eklenişlerinin tersi sırada.
        items.Select(i => i.Id).Should().Equal(Enumerable.Reverse(transfers));
        items.Select(i => i.Proposal).Should().Equal(Enumerable.Reverse(expected),
            "kanal kimliğinde görünen ad, boşsa ad soyad, o da yoksa son dört karakterli etiket; öbürleri aynen; silinmişte boş");
        foreach (var channelId in cases.Where(c => c.Platform == YouTube && c.Username != handleUsername).Select(c => c.Username)
                     .Append(purgedChannelId))
            body.Should().NotContain(channelId, "YouTube kanal kimliği tele çıkmaz");

        // Elle eşlemenin müşterisi (unmatched) aynı başvurudan.
        var manual = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-12), row: m =>
        {
            m.Status = PaymentMatchStatus.ManualOnly;
            m.ActualWpfCustomerId = Guid.ParseExact(expected[0].Id, "N");
            m.DecidedAt = now.AddMinutes(-30);
        });
        (await ListAsync(tenant.Client, "unmatched")).Items.Should().ContainSingle(i => i.Id == manual.Id)
            .Which.ManualCustomer.Should().Be(expected[0]);
    }

    /// <summary>Sorma nedeninin metni ve dekontun müşterisi kanal kimliği yerine handle taşır (§5.2 <c>ReceiptOtherCustomer</c>;
    /// metni sunucu üretir, panel ve masaüstü aynen gösterir): dekontun müşterisi YouTube kanal kimliğiyle kayıtlıysa
    /// "{handle} adlı müşterinin dekontuyla aynı tutar". Listenin ve <c>requests</c>'in dekont satırı aynı başvuruyu taşır.</summary>
    [Fact]
    public async Task Sorma_nedeni_metni_ve_dekontun_musterisi_kanal_kimligi_yerine_handle_tasir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var namedUsername = NewUsername();
        var named = await AddCustomerAsync(license, namedUsername);
        var channelId = NewChannelId();
        var handle = $"@{NewLetters(10)}";
        var other = await AddCustomerAsync(license, channelId, YouTube, c => c.DisplayName = handle);

        // Karar 4(6): başka kişinin (kanal kimlikli müşterinin) onaylı dekontu açık gap; havale önerinin kişisinin.
        var othersReceipt = await AddReceiptAsync(license, other, 480m, now.AddHours(-5));
        await ApproveAsync(othersReceipt);
        var planned = await AddTxAsync(license, now.AddHours(-4), 480m, $"HAVALE {namedUsername}");
        (await EvaluateAsync(planned)).Should().Be(BankEvaluationOutcome.Awaiting);
        BankAskReasons.Parse((await RowAsync(planned.Id)).AskReasons)
            .Should().Contain(BankAskReason.ReceiptOtherCustomer, "ön koşul");

        var response = await SendAsync(tenant.Client, $"{Route}?state=awaiting");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var item = JsonSerializer.Deserialize<BankTransferPage>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            .Items.Should().ContainSingle().Subject;
        var otherRef = new BankCustomerRef(other.ToString("N"), handle, YouTube);
        item.AskReasons.Should().Contain(
            new BankAskReasonDto("receiptothercustomer", $"{handle} adlı müşterinin dekontuyla aynı tutar"));
        item.Requests!.Receipts.Should().Equal(
            new BankReceiptDto(othersReceipt.Id, "approved", 480m, othersReceipt.PaidAt, otherRef));
        body.Should().NotContain(channelId, "kanal kimliği ne metne ne başvuruya girer");

        var requestsResponse = await RequestsRawAsync(tenant.Client, planned.Id, named);
        var requestsBody = await requestsResponse.Content.ReadAsStringAsync();
        requestsResponse.StatusCode.Should().Be(HttpStatusCode.OK, requestsBody);
        JsonSerializer.Deserialize<BankRequestsDto>(requestsBody, new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            .Receipts.Should().Contain(new BankReceiptDto(othersReceipt.Id, "approved", 480m, othersReceipt.PaidAt, otherRef));
        requestsBody.Should().NotContain(channelId);
    }

    /// <summary>Seçici kanal kimlikli müşteriyi handle'ıyla bulur, handle'ıyla gösterir ve handle'ına göre sıralar
    /// (<see cref="BankCustomerSearch"/>; ortak sözleşme 2026-12-19). <c>username</c> gösterilen tanıtıcıdır; <c>name</c> ad soyad,
    /// boşsa görünen addır. Kanal kimlikli müşteride ad tanıtıcıyla aynı metni taşıyorsa (baştaki <c>@</c>, harf büyüklüğü ve kenar
    /// boşluğu yok sayılarak) boş döner: kurulu panel ve masaüstü tanıtıcıyla adı yan yana basar, "@handle … @handle" olmasın; ad
    /// soyadı farklıysa aynen kalır. Başka platformda ad kullanıcı adının aynısı olsa da bugünkü gibi dolu döner. Kanal kimliği
    /// eşleşmeye parça olarak girmez ("uc" lisansın bütün YouTube müşterilerini getirmez) ve yanıtta geçmez; yalnız TAMAMI o müşteriyi
    /// bulur. Kanal kimliği olmayan satırlar (başka platform, kullanıcı adı zaten handle olan YouTube müşterisi) aynen. Üretilen adlar
    /// 'u' içermez: "uc" rastlantıyla çarpmasın.</summary>
    [Fact]
    public async Task Secici_kanal_kimlikli_musteriyi_handle_ile_bulur_gosterir_siralar_kanal_kimligi_parcasi_eslesmez()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var prefix = $"sec{NewLettersWithoutU(8)}";
        var fullName = $"Alici {NewLettersWithoutU(10)}";
        var formName = $"Alici {NewLettersWithoutU(10)}";
        var (firstChannel, firstHandle) = (NewChannelId(), $"@{prefix}bbb");
        var (secondChannel, secondHandle) = (NewChannelId(), $"@{prefix}ccc");
        var (lastChannel, lastHandle) = (NewChannelId(), $"{prefix}zzz");
        var first = await AddCustomerAsync(license, firstChannel, YouTube, c => c.DisplayName = firstHandle);
        var second = await AddCustomerAsync(license, secondChannel, YouTube, c =>
        {
            c.DisplayName = secondHandle;
            c.FullName = fullName;
        });
        // Ad soyadı takma adın @'li, büyük harfli ve kenar boşluklu hâli: aynı metin sayılır.
        var last = await AddCustomerAsync(license, lastChannel, YouTube, c =>
        {
            c.DisplayName = lastHandle;
            c.FullName = $" @{lastHandle.ToUpperInvariant()} ";
        });
        var instagramUsername = $"{prefix}aaa";
        var instagram = await AddCustomerAsync(license, instagramUsername);
        var instagramSameUsername = $"{prefix}ddd";
        var instagramSame = await AddCustomerAsync(license, instagramSameUsername, shape: c => c.DisplayName = instagramSameUsername);
        var youTubeHandleUsername = $"{prefix}eee";
        var youTubeHandle = await AddCustomerAsync(license, youTubeHandleUsername, YouTube, c => c.DisplayName = formName);
        // Ordinal ile normalleşmiş sıranın ayrıştığı öbür-platform çifti: '.' (0x2E) '9'dan (0x39) önce gelir; normalleşince
        // ("…b" ile "…9") sıra tersine dönerdi. İşten önceki sıra (ham kullanıcı adı, Ordinal) korunur.
        var (dottedUsername, digitUsername) = ($"{prefix}.b", $"{prefix}9");
        var dotted = await AddCustomerAsync(license, dottedUsername);
        var digit = await AddCustomerAsync(license, digitUsername);

        // Kanal kimlikli, ad soyadsız: ad (görünen ad) tanıtıcının aynısı, yinelenmez.
        var firstHit = new BankCustomerHitDto(first.ToString("N"), firstHandle, null, YouTube);
        // Kanal kimlikli, ad soyadı farklı: aynen.
        var secondHit = new BankCustomerHitDto(second.ToString("N"), secondHandle, fullName, YouTube);
        // Kanal kimlikli, ad soyadı tanıtıcının @'li, büyük harfli, boşluklu hâli: aynı metin, yinelenmez.
        var lastHit = new BankCustomerHitDto(last.ToString("N"), lastHandle, null, YouTube);
        // Sıra Ordinal: öbür platformlar ham kullanıcı adıyla (işten önceki sıra), kanal kimlikli satır @'siz handle'ıyla araya
        // girer (aaa, bbb, ccc, …): @'li handle'lar öbür platformların önüne geçmez.
        var expected = new[]
        {
            new BankCustomerHitDto(dotted.ToString("N"), dottedUsername, null, Platform),
            new BankCustomerHitDto(digit.ToString("N"), digitUsername, null, Platform),
            new BankCustomerHitDto(instagram.ToString("N"), instagramUsername, null, Platform),
            firstHit,
            secondHit,
            // Başka platform: ad kullanıcı adının aynısı olsa da bugünkü gibi dolu.
            new BankCustomerHitDto(instagramSame.ToString("N"), instagramSameUsername, instagramSameUsername, Platform),
            new BankCustomerHitDto(youTubeHandle.ToString("N"), youTubeHandleUsername, formName, YouTube),
            lastHit,
        };
        var raw = await CustomersRawAsync(tenant.Client, prefix);
        var body = await raw.Content.ReadAsStringAsync();
        raw.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonSerializer.Deserialize<List<BankCustomerHitDto>>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Should().Equal(expected, "handle'ı sorguyla başlayanlar; öbür platformlar ham kullanıcı adıyla, kanal kimlikli satır @'siz handle'ıyla");
        foreach (var channelId in new[] { firstChannel, secondChannel, lastChannel })
            body.Should().NotContain(channelId, "kanal kimliği tele çıkmaz");

        (await CustomersAsync(tenant.Client, firstHandle)).Should().Equal(new[] { firstHit }, "@'li sorgu handle'ı bulur");
        (await CustomersAsync(tenant.Client, lastHandle.ToUpperInvariant())).Should().Equal(new[] { lastHit });
        (await CustomersAsync(tenant.Client, fullName)).Should().Equal(new[] { secondHit }, "ad soyadda arar");
        foreach (var q in new[] { "uc", "UC", firstChannel[..8], firstChannel[..^1] })
            (await CustomersAsync(tenant.Client, q)).Should().BeEmpty("kanal kimliğinin parçası ('{0}') eşleşme değildir", q);
        (await CustomersAsync(tenant.Client, firstChannel)).Should().Equal(new[] { firstHit },
            "kanal kimliğinin tamamı o müşteriyi bulur; yanıt yine handle'ı taşır");
    }

    /// <summary>Kimlik biçimindeki ad ve yer tutucu (sözleşmenin eki ve Ek 2): kanal kimlikli satırda görünen ad ya da ad soyad da
    /// kanal kimliği biçimindeyse boş sayılır; ne <c>name</c> olarak tele çıkar ne eşleşir ("uc" boş döner). Hiçbir adı kalmayan
    /// satırın tanıtıcısı yer tutucudur (<c>YouTube …XXXX</c>): yalnız son dört karakteriyle bulunur, "you", "tube" ve "youtube"
    /// onu getirmez. Hiçbir yanıtta kanal kimliği geçmez. Üretilen adlar 'u' içermez.</summary>
    [Fact]
    public async Task Secici_kimlik_bicimli_adi_bos_sayar_yer_tutucu_yalniz_son_dort_karakterle_eslesir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var fullName = $"Alici {NewLettersWithoutU(10)}";
        var handle = $"@kanal{NewLettersWithoutU(10)}";
        // Görünen ad kimliğin kendisi, ad soyad okunabilir: tanıtıcı ad soyad, name yinelenmez.
        var namedChannel = NewChannelId();
        var named = await AddCustomerAsync(license, namedChannel, YouTube, c =>
        {
            c.DisplayName = namedChannel;
            c.FullName = fullName;
        });
        // Görünen ad kimlik biçiminde (kenar boşluklu), ad soyad yok: yer tutucu. Son dört karakter rakam (adlara çarpmasın).
        var bareChannel = NewChannelId()[..20] + "7391";
        var bare = await AddCustomerAsync(license, bareChannel, YouTube, c => c.DisplayName = $" {bareChannel} ");
        // Ad soyad kimlik biçiminde (Ek 2), görünen ad okunabilir: tanıtıcı görünen ad, name yinelenmez.
        var shapedFullNameChannel = NewChannelId();
        var shapedFullName = await AddCustomerAsync(license, shapedFullNameChannel, YouTube, c =>
        {
            c.DisplayName = handle;
            c.FullName = NewChannelId();
        });
        var channelIds = new[] { namedChannel, bareChannel, shapedFullNameChannel };

        async Task<List<BankCustomerHitDto>> SearchAsync(string q)
        {
            var raw = await CustomersRawAsync(tenant.Client, q);
            var body = await raw.Content.ReadAsStringAsync();
            raw.StatusCode.Should().Be(HttpStatusCode.OK, body);
            foreach (var channelId in channelIds)
                body.Should().NotContain(channelId, "kanal kimliği '{0}' sorgusunun yanıtında yok", q);
            return JsonSerializer.Deserialize<List<BankCustomerHitDto>>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }

        (await SearchAsync(fullName)).Should().Equal(new BankCustomerHitDto(named.ToString("N"), fullName, null, YouTube));
        (await SearchAsync(handle)).Should().Equal(new BankCustomerHitDto(shapedFullName.ToString("N"), handle, null, YouTube));
        var placeholder = new BankCustomerHitDto(bare.ToString("N"), $"YouTube …{bareChannel[^4..]}", null, YouTube);
        (await SearchAsync(bareChannel[^4..])).Should().Equal(placeholder);
        foreach (var q in new[] { "uc", "UC", "you", "tube", "youtube", "YouTube …", bareChannel[..8] })
            (await SearchAsync(q)).Should().BeEmpty("'{0}' kimlik parçası ya da yer tutucunun sabit kısmı: eşleşme değildir", q);
        (await SearchAsync(bareChannel)).Should().Equal(new[] { placeholder }, "kanal kimliğinin tamamı yine bulur; yanıtta kimlik yok");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Tenant(HttpClient Client, Guid CustomerId);

    private async Task<Tenant> TenantAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        return new Tenant(client, customerId);
    }

    /// <summary>Kiracının bir operatörünü açar, onun jetonunu taşıyan istemciyi ve operatör Id'sini döner. Giriş bilgisi
    /// üretilir. Eleman göçteki gibi rolünün eski bölümleriyle açık seçimle davet edilir; istemci güncel paneldir.</summary>
    private async Task<(HttpClient Client, Guid OperatorId)> OperatorClientAsync(HttpClient owner, string role)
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
        return (client, doc.RootElement.GetProperty("operatorId").GetGuid());
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string url, string? userAgent = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (userAgent is not null) request.Headers.UserAgent.ParseAdd(userAgent);
        return await client.SendAsync(request);
    }

    private static async Task<BankTransferPage> ListAsync(HttpClient client, string state, string? cursor = null, int? take = null,
        string? userAgent = null)
    {
        var url = $"{Route}?state={state}"
                  + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")
                  + (take is null ? "" : $"&take={take}");
        var resp = await SendAsync(client, url, userAgent);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankTransferPage>())!;
    }

    private static async Task<BankCountDto> CountAsync(HttpClient client)
    {
        var resp = await client.GetAsync($"{Route}/count");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankCountDto>())!;
    }

    /// <summary>Seçici: POST, sorgu gövdede (URL'de değil).</summary>
    private static Task<HttpResponseMessage> CustomersRawAsync(HttpClient client, string? q) =>
        client.PostAsJsonAsync($"{Route}/customers", new { q });

    private static async Task<List<BankCustomerHitDto>> CustomersAsync(HttpClient client, string? q)
    {
        var resp = await CustomersRawAsync(client, q);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<List<BankCustomerHitDto>>())!;
    }

    /// <summary>Seçilen kişinin istekleri; müşteri Id'si seçicinin verdiği gibi hex ("N").</summary>
    private static Task<HttpResponseMessage> RequestsRawAsync(HttpClient client, Guid txId, Guid customer) =>
        client.GetAsync($"{Route}/{txId}/requests?wpfCustomerId={customer:N}");

    private static async Task<BankRequestsDto> RequestsAsync(HttpClient client, Guid txId, Guid customer)
    {
        var resp = await RequestsRawAsync(client, txId, customer);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankRequestsDto>())!;
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        var json = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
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

    /// <summary>Lisansın gerçek soru hâli, fabrikanın banka ayarıyla (Görev 14 dersi: "enabled" ön koşulu iddia edilir).</summary>
    private async Task<BankQuestionState> GateAsync(Guid license)
    {
        using var scope = _factory.Services.CreateScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license, bank,
            CancellationToken.None)).State;
    }

    /// <summary>Kiracının lisansı (kaydeder). Varsayılan: geçerli, soru bayrağı açık, <c>Since</c> üç gün önce, eşleştirmeye açık
    /// bağlantı (<c>enabled</c>). <paramref name="connection"/> null ise bağlantı yok.</summary>
    private async Task<Guid> AddLicenseAsync(Guid customerId, bool flag = true, bool withSince = true,
        ObifinConnectionStatus? connection = ObifinConnectionStatus.Verified, DateTimeOffset? issuedAt = null,
        DateTimeOffset? expiresAt = null, DateTimeOffset? lastPolledAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"LDK-HAVALE-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = issuedAt ?? now, ExpiresAt = expiresAt ?? now.AddDays(30), BankQuestionsEnabled = flag,
                BankQuestionsSince = withSince ? now.AddDays(-3) : null,
            });
            if (connection is { } status)
                db.ObifinConnections.Add(new ObifinConnection
                {
                    Id = Guid.NewGuid(), LicenseId = id, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                    Status = status, LastPolledAt = lastPolledAt, CreatedAt = now, UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private static string NewLetters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Üretilmiş kullanıcı adı: yalnız harf (açıklamada tek parça eşleşir).</summary>
    private static string NewUsername() => $"alici_{NewLetters(10)}";

    /// <summary>'u' içermeyen üretilmiş harfler: "uc" sorgusu üretilen adlara rastlantıyla çarpmaz.</summary>
    private static string NewLettersWithoutU(int length) =>
        new(Enumerable.Range(0, length).Select(_ => "abcdefghijklmnopqrstvwxyz"[Random.Shared.Next(25)]).ToArray());

    /// <summary>Üretilmiş YouTube kanal kimliği: <c>UC</c> + 22 karakter (<see cref="CustomerHandle.IsYouTubeChannelId"/>).</summary>
    private static string NewChannelId() => "UC" + $"{Guid.NewGuid():N}"[..22];

    /// <summary>Müşteri kaydı (kaydeder); <paramref name="shape"/> ad, silinme ya da birleştirme gibi alanları verir.</summary>
    private async Task<Guid> AddCustomerAsync(Guid license, string username, string platform = Platform,
        Action<WpfCustomerProjection>? shape = null)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            var customer = new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = platform, Username = username, UpdatedAt = DateTimeOffset.UtcNow,
            };
            shape?.Invoke(customer);
            db.WpfCustomerProjections.Add(customer);
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gelen hareket (kaydeder); çekim anı işlem anı.</summary>
    private async Task<BankTransaction> AddTxAsync(Guid license, DateTimeOffset occurredAt, decimal amount = 100m,
        string? description = null, Action<BankTransaction>? shape = null)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = description ?? $"EFT {NewLetters(6)}", TransactionCode = "FT",
            FetchedAt = occurredAt,
        };
        shape?.Invoke(tx);
        await WithDbAsync(async db =>
        {
            db.BankTransactions.Add(tx);
            await db.SaveChangesAsync();
        });
        return tx;
    }

    /// <summary>Hareketin eşleşme satırı (kaydeder): karar, revizyon 1 (<c>None</c>'da 0), öneri yok.</summary>
    private async Task AddRowAsync(Guid license, BankTransaction tx, PaymentMatchDecision decision, Action<PaymentMatch>? shape = null)
    {
        var row = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Layer = PaymentMatchLayer.None, Decision = decision, DecisionRevision = decision == PaymentMatchDecision.None ? 0 : 1,
            DecidedVia = decision == PaymentMatchDecision.None ? null : BankDecisionSurface.Sink,
            MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
        };
        shape?.Invoke(row);
        await WithDbAsync(async db =>
        {
            db.PaymentMatches.Add(row);
            await db.SaveChangesAsync();
        });
    }

    private async Task<BankTransaction> AddTransferAsync(Guid license, PaymentMatchDecision decision, DateTimeOffset occurredAt,
        Action<BankTransaction>? tx = null, Action<PaymentMatch>? row = null)
    {
        var transfer = await AddTxAsync(license, occurredAt, shape: tx);
        await AddRowAsync(license, transfer, decision, row);
        return transfer;
    }

    /// <summary>Dekonta bağlı kapanmış havale (<c>ClosedByReceipt</c>, karar anı <paramref name="decidedAt"/>).</summary>
    private Task<BankTransaction> AddClosedAsync(Guid license, DateTimeOffset decidedAt) =>
        AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, decidedAt.AddMinutes(-30), row: m =>
        {
            m.DecidedAt = decidedAt;
            m.Status = PaymentMatchStatus.ConfirmedByHuman;
        });

    /// <summary>Dekont (kaydeder). Müşterisi verilirse shopper'ı ve bağlantısıyla (onay bağdaştırması müşteriyi bağlantıdan
    /// çözer); gönderen adı boş (açıklamada geçmez). Kimlikler ve telefon üretilir.</summary>
    private async Task<Payment> AddReceiptAsync(Guid license, Guid? customer, decimal amount, DateTimeOffset paidAt,
        PaymentStatus status = PaymentStatus.Approved)
    {
        var now = DateTimeOffset.UtcNow;
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, WpfCustomerId = customer, PayerName = "", Amount = amount, PaidAt = paidAt,
            ReferansNo = $"r-{Guid.NewGuid():N}", Status = status,
            ApprovedAt = status == PaymentStatus.Approved ? now : null, CreatedAt = now, UpdatedAt = now,
        };
        await WithDbAsync(async db =>
        {
            if (customer is { } wpfCustomerId)
            {
                var shopper = new OrderDeck.LicenseServer.Domain.Shopper
                {
                    Id = Guid.NewGuid(), FullName = $"Alici {NewLetters(6)}", Phone = TestPhone.NewE164(), Address = "-",
                    CreatedAt = now, UpdatedAt = now,
                };
                db.Shoppers.Add(shopper);
                db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
                {
                    Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license, Platform = Platform,
                    Username = $"u_{shopper.Id:N}", WpfCustomerId = wpfCustomerId, JoinedAt = now,
                });
                receipt.ShopperId = shopper.Id;
            }
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>Dekont onayının bağdaştırma işi, kendi kapsamında.</summary>
    private async Task ApproveAsync(Payment receipt)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentMatchReconciler>()
            .ReconcileApprovalAsync(receipt, CancellationToken.None);
    }

    /// <summary>Havalenin değerlendirmesi, üretimin grafiğiyle kendi kapsamında (sink yüzeyi).</summary>
    private async Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>()
            .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
    }

    /// <summary>Eşleşmeyen havalenin yeniden değerlendirmesi (S3a Karar 15), üretimin grafiğiyle kendi kapsamında (tarama yüzeyi).</summary>
    private async Task<bool> ReevaluateAsync(Guid txId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>()
            .ReevaluateUnmatchedAsync(txId, BankDecisionSurface.Sweep, CancellationToken.None);
    }

    /// <summary>Geri alma (<c>POST {id}/revert</c>): gerekçe telde kebab, istek kimliği üretilir.</summary>
    private static Task<HttpResponseMessage> RevertRawAsync(HttpClient client, Guid txId, string reason, int? revision) =>
        PostDecisionAsync(client, txId, "revert", new { reason, decisionRevision = revision, requestId = Guid.NewGuid() });

    /// <summary>Hareketin <c>TxId</c>'sini taşıyan karar dışı olay (kaydeder): verilen ad, an ve aktör; istek kimliği, müşteri ve
    /// ayrıntı yok.</summary>
    private Task AddForeignEventAsync(Guid license, Guid txId, string action, DateTimeOffset at, BankDecisionActorKind actor) =>
        WithDbAsync(async db =>
        {
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = license, CreatedAt = at, TxId = txId, ActorKind = actor,
                Surface = BankDecisionSurface.Panel, Action = action, RuleVersion = BankAutoApproveRule.Version,
            });
            await db.SaveChangesAsync();
        });

    private Task<PaymentMatch> RowAsync(Guid txId) =>
        WithDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId));

    private Task<BankDecisionEvent> LastEvaluationAsync(Guid txId) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.TxId == txId
                        && (e.Action == BankDecisionActions.Evaluated || e.Action == BankDecisionActions.Reevaluated))
            .OrderByDescending(e => e.CreatedAt)
            .FirstAsync());

    private static JsonElement Details(BankDecisionEvent e) => JsonDocument.Parse(e.DetailsJson!).RootElement;

    private Task<List<BankDecisionEvent>> ListViewedAsync(Guid license) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == license && e.Action == BankDecisionActions.ListViewed)
            .OrderBy(e => e.CreatedAt)
            .ToListAsync());

    /// <summary><c>ListViewed</c> olayının listelediği hareketler; <c>DetailsJson</c>'da başka alan yoktur.</summary>
    private static IReadOnlyList<Guid> TxIdsOf(BankDecisionEvent e)
    {
        var details = Details(e);
        details.EnumerateObject().Select(p => p.Name).Should().Equal("txIds");
        return details.GetProperty("txIds").EnumerateArray().Select(id => id.GetGuid()).ToList();
    }

    /// <summary>Hareketin karar olayı (kaydeder): sistemin değerlendirmesi ya da sahibin kararı; değerlendirme olayının
    /// <c>DetailsJson</c>'ı servisin biçimiyle (boş alanlar açık null).</summary>
    private async Task AddEventAsync(Guid license, Guid txId, string action, DateTimeOffset at, Guid? customer,
        Guid? receiptPaymentId = null)
    {
        var evaluation = action is BankDecisionActions.Evaluated or BankDecisionActions.Reevaluated;
        await WithDbAsync(async db =>
        {
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = license, CreatedAt = at, TxId = txId,
                ActorKind = evaluation ? BankDecisionActorKind.System : BankDecisionActorKind.Owner,
                Surface = evaluation ? BankDecisionSurface.Sink : BankDecisionSurface.Panel, Action = action,
                RuleVersion = BankAutoApproveRule.Version, WpfCustomerId = customer,
                DetailsJson = evaluation
                    ? JsonSerializer.Serialize(
                        new { expectations = Array.Empty<object>(), requested = (decimal?)null, receiptPaymentId, gapId = (Guid?)null },
                        new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    : null,
            });
            await db.SaveChangesAsync();
        });
    }

    /// <summary>IBAN bağı (kaydeder), elle eşlemeden; kurulma ve son doğrulama anı <paramref name="createdAt"/> (verilmezse bir gün
    /// önce).</summary>
    private async Task AddBondAsync(Guid license, Guid customer, string hash, DateTimeOffset? createdAt = null)
    {
        var at = createdAt ?? DateTimeOffset.UtcNow.AddDays(-1);
        await WithDbAsync(async db =>
        {
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = license, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.ManualMatch, CreatedAt = at, LastConfirmedAt = at,
            });
            await db.SaveChangesAsync();
        });
    }

    private async Task<Guid> AddStreamAsync(Guid license, DateTimeOffset startedAt)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = license, StartedAt = startedAt, UpdatedAt = startedAt });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Müşterinin yayındaki basılmış, iptal edilmemiş siparişi (kaydeder).</summary>
    private async Task<Guid> AddOrderAsync(Guid license, Guid customer, Guid stream, decimal price)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        await WithDbAsync(async db =>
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

    /// <summary>Teslim edilmiş kira (kaydeder): kişi tek kayıt, istekte kargo kapalı, istenen Σ fiyat, istekteki fiyatlar
    /// siparişlerin bugünkü fiyatı (değişmemiş küme).</summary>
    private async Task<Guid> AddLeaseAsync(Guid license, Guid customer, Guid stream, IReadOnlyList<Guid> orders,
        DateTimeOffset at)
    {
        var id = Guid.NewGuid();
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
        var hex = customer.ToString("N");
        var personKey = PaymentPersonKey.ForCanonical(customer, null);
        await WithDbAsync(async db =>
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

    /// <summary>Canlı kira (kaydeder): kişiye şu anda istek gönderiliyor (<c>Sending</c>, süresi şimdiden başlar); tutarlar ve
    /// siparişler henüz yazılmamış (§2.1).</summary>
    private async Task AddLiveLeaseAsync(Guid license, Guid customer, Guid stream)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
        var hex = customer.ToString("N");
        var personKey = PaymentPersonKey.ForCanonical(customer, null);
        await WithDbAsync(async db =>
        {
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = PaymentRequestState.Sending, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at,
                Version = 1, LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration,
                Members = [new PaymentRequestMember { LicenseId = license, WpfCustomerId = hex, ScopeKey = scope }],
            });
            await db.SaveChangesAsync();
        });
    }

    /// <summary>Kaydın onaylı ödemeyle geri alınmamış tahsisi (kaydeder): ödeme kişinin, tahsis anı <paramref name="at"/>.</summary>
    private async Task AllocateAsync(Guid license, Guid record, Guid customer, decimal amount, DateTimeOffset at)
    {
        await WithDbAsync(async db =>
        {
            var payment = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = license, WpfCustomerId = customer, Amount = amount, PaidAt = at,
                ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved, ApprovedAt = at, CreatedAt = at,
                UpdatedAt = at,
            };
            db.Payments.Add(payment);
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = license, PaymentId = payment.Id, ExpectationId = record,
                Kind = PaymentAllocationKind.Payment, Amount = amount, CreatedAt = at,
            });
            await db.SaveChangesAsync();
        });
    }

    private async Task<Guid> AddAccountAsync(Guid license, bool active, DateTimeOffset? lastBankSyncAt)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.BankAccounts.Add(new BankAccount
            {
                Id = id, LicenseId = license, ObifinAccountId = Random.Shared.NextInt64(1, 1_000_000_000), BankaKodu = "qnb",
                IbanMasked = "TR..", Active = active, LastBankSyncAt = lastBankSyncAt, RefreshedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private Task SetAccountSyncAsync(Guid account, DateTimeOffset? lastBankSyncAt) =>
        WithDbAsync(async db =>
        {
            (await db.BankAccounts.SingleAsync(a => a.Id == account)).LastBankSyncAt = lastBankSyncAt;
            await db.SaveChangesAsync();
        });

    /// <summary>Ödemenin kargo adımı (kaydeder); müşteri anahtarı her adımda ayrı.</summary>
    private Task AddStepAsync(Guid license, Payment payment, PaymentShipmentStepState state, PaymentShipmentStepReason? reason) =>
        WithDbAsync(async db =>
        {
            var now = DateTimeOffset.UtcNow;
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = Guid.NewGuid(), PaymentId = payment.Id, LicenseId = license, CustomerKey = Guid.NewGuid().ToString("N"),
                State = state, Reason = reason, CreatedAt = now, StateChangedAt = now,
            });
            await db.SaveChangesAsync();
        });

    /// <summary>"Müşteri ödemesi değil" notunun sınırı (§6; sütun da bu kadar).</summary>
    private const int DismissNoteMaxLength = 300;

    /// <summary>Üretilmiş IBAN özeti (64 hex).</summary>
    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Karar ucuna verilen gövdeyle POST; <paramref name="userAgent"/> verilirse WPF gibi çağırır.</summary>
    private static async Task<HttpResponseMessage> PostDecisionAsync(HttpClient client, Guid txId, string uc, object body,
        string? userAgent = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/{txId}/{uc}") { Content = JsonContent.Create(body) };
        if (userAgent is not null) request.Headers.UserAgent.ParseAdd(userAgent);
        return await client.SendAsync(request);
    }

    /// <summary>Karar ucu (<c>decline</c>, <c>dismiss</c>, <c>restore</c>, <c>confirm</c>) geçerli gövdeyle: istek kimliği
    /// verilmezse üretilir, dismiss'in gerekçesi varsayılan <c>own-transfer</c>; "Evet"in müşterisi (<paramref name="customer"/>,
    /// yalnız <c>confirm</c>'de, zorunlu) seçicinin hex'iyle, istek seçimi boş.</summary>
    private static Task<HttpResponseMessage> DecisionRawAsync(HttpClient client, Guid txId, string uc, int revision,
        Guid? requestId = null, string? reason = "own-transfer", string? note = null, string? userAgent = null,
        Guid? customer = null) =>
        PostDecisionAsync(client, txId, uc,
            uc switch
            {
                "dismiss" => new { reason, note, decisionRevision = revision, requestId = requestId ?? Guid.NewGuid() },
                "confirm" => new
                {
                    wpfCustomerId = (customer ?? throw new ArgumentNullException(nameof(customer))).ToString("N"),
                    decisionRevision = revision,
                    requestId = requestId ?? Guid.NewGuid(),
                    paymentRequests = Array.Empty<object>(),
                },
                _ => (object)new { decisionRevision = revision, requestId = requestId ?? Guid.NewGuid() },
            },
            userAgent);

    private static async Task<BankDecisionResultDto> DecideOkAsync(HttpClient client, Guid txId, string uc, int revision,
        Guid? requestId = null, string? reason = "own-transfer", string? note = null, string? userAgent = null,
        Guid? customer = null)
    {
        var resp = await DecisionRawAsync(client, txId, uc, revision, requestId, reason, note, userAgent, customer);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{uc}: {await resp.Content.ReadAsStringAsync()}");
        return (await resp.Content.ReadFromJsonAsync<BankDecisionResultDto>())!;
    }

    /// <summary>Karar ucunun 409'u: başlık beklenen, gövde (uzantılarıyla) döner; <paramref name="customer"/> "Evet"in
    /// müşterisi.</summary>
    private static async Task<JsonElement> ExpectConflictAsync(HttpClient client, Guid txId, string uc, int revision, string title,
        Guid? customer = null)
    {
        var resp = await DecisionRawAsync(client, txId, uc, revision, customer: customer);
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{uc} rev {revision}: {body}");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("title").GetString().Should().Be(title, $"{uc} rev {revision}: {body}");
        return doc.RootElement.Clone();
    }

    /// <summary>Personel istemcisi ve olayda beklenen aktörü.</summary>
    private async Task<(HttpClient, BankDecisionActorKind, Guid?, BankDecisionSurface, string?)> StaffCallerAsync(HttpClient owner)
    {
        var staff = await OperatorClientAsync(owner, OperatorRoles.Staff);
        return (staff.Client, BankDecisionActorKind.Staff, staff.OperatorId, BankDecisionSurface.Panel, null);
    }

    /// <summary>Hareketin olayları, an (eşitlikte Id) sırasıyla.</summary>
    private Task<List<BankDecisionEvent>> DecisionEventsAsync(Guid txId) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.TxId == txId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync());

    /// <summary>Hareketi onaylatan ödemeler (<c>Payment.BankTransactionId</c>): "Evet"in banka satırı.</summary>
    private Task<List<Payment>> BankPaymentsAsync(Guid txId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().Where(p => p.BankTransactionId == txId).ToListAsync());

    /// <summary>İnsan kararı olayının <c>DetailsJson</c>'ı: yalnız <c>decision</c> ve <c>decisionRevision</c> (Karar 19).</summary>
    private static (string? Decision, int Revision) DecisionDetails(BankDecisionEvent e)
    {
        var details = Details(e);
        details.EnumerateObject().Select(p => p.Name).Should().Equal("decision", "decisionRevision");
        return (details.GetProperty("decision").GetString(), details.GetProperty("decisionRevision").GetInt32());
    }

    private Task<List<BankIbanState>> IbanStatesAsync(Guid license) =>
        WithDbAsync(db => db.BankIbanStates.AsNoTracking().Where(s => s.LicenseId == license).ToListAsync());

    /// <summary>IBAN durumu (kaydeder): paylaşılmamış, itirazsız.</summary>
    private Task AddIbanStateAsync(Guid license, string hash, DateTimeOffset lastTransferAt) =>
        WithDbAsync(async db =>
        {
            db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = license, IbanHash = hash, LastTransferAt = lastTransferAt, UpdatedAt = lastTransferAt,
            });
            await db.SaveChangesAsync();
        });

    /// <summary>Öneriyle sorulan havale (kaydeder): geçerli özetli hareket, <c>Awaiting</c> satırı, öneri <paramref name="customer"/>;
    /// IBAN destekliyse katman IBAN hafızası, değilse kullanıcı adı.</summary>
    private Task<BankTransaction> AddProposedAsync(Guid license, Guid customer, DateTimeOffset occurredAt, string hash,
        bool supportedByIban) =>
        AddTransferAsync(license, PaymentMatchDecision.Awaiting, occurredAt,
            tx: t =>
            {
                t.CounterpartyIbanHash = hash;
                t.CounterpartyIbanHashValid = true;
            },
            row: m =>
            {
                m.ProposedWpfCustomerId = customer;
                m.Status = PaymentMatchStatus.Proposed;
                m.Layer = supportedByIban ? PaymentMatchLayer.IbanMemory : PaymentMatchLayer.UsernameInDescription;
                m.Confidence = 0.9m;
                m.Evidence = supportedByIban ? "iban-memory" : "username";
                m.SupportedByIbanMemory = supportedByIban;
                m.AskReasons = BankAskReasons.Format([BankAskReason.IbanNotConfirmed]);
            });
}
