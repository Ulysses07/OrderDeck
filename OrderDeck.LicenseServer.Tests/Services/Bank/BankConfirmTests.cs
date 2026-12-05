using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// "Evet" ucu (<c>POST /api/panel/bank-transfers/{id}/confirm</c>; banka havalesi spec'i 2026-10-10 §2.3, §3 "Jeton, requestId ve
/// 409", §4.1, §6; S3b planı Görev 7, Karar 4-7), InMemory: gövde (müşteri Id'si dize, hex ya da tireli), banka satırı
/// (<c>Source = Bank</c>) ve karar satırı, satırın durumu, silinmiş müşteri reddi (<c>requests</c> dahil), dekonta bağlı ya da
/// geçişi geçersiz satır, canlı kira ve seçilen kayıtların sürümü, revizyon ve <c>requestId</c> sırası, <c>ShopperId</c>'nin
/// kanıt kuralı. Tahsis, kargo adımı, IBAN ve olayın geri kalanı Görev 8'de, dekont kolları Görev 9'da. Hâl ve kiracı yalıtımı,
/// stok personeli ve olayın aktörü öbür karar uçlarıyla birlikte <see cref="PanelBankTransfersControllerTests"/>'te. Tohumlar
/// üretilir (kimlik, kullanıcı adı, telefon); "enabled" hâlini sınayan her test önce kapının gerçek hâlini iddia eder.
/// </summary>
public sealed class BankConfirmTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers";
    private const string WpfUserAgent = "OrderDeck-WPF/0.9.14";
    private const string Platform = "instagram";

    private readonly BankTransfersApiFactory _factory;

    public BankConfirmTests(BankTransfersApiFactory factory) => _factory = factory;

    /// <summary>Gövde (Karar 4, 5; sınıf özeti "Karar uçları"): <c>wpfCustomerId</c> dizedir, <c>Guid.TryParse</c> ile okunur
    /// (seçicinin hex'i "N" ya da tireli). Yoksa, boşsa ya da Guid değilse, revizyon ya da <c>requestId</c> yoksa (boş Guid de),
    /// istek satırında Id ya da sürüm yoksa ve Id yinelenirse 400 <c>invalid-request</c>; hiçbir şey yazılmaz. Hex ve tireli Id
    /// aynı müşteriye onaylar.</summary>
    [Fact]
    public async Task Confirm_hex_ve_tireli_musteri_Idsini_kabul_eder_bozuk_govde_400()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var hex = customer.ToString("N");
        var probe = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3));
        var probeBefore = await RowAsync(probe.Id);
        var record = Guid.NewGuid();

        foreach (var (why, body) in new (string, object)[]
                 {
                     ("wpfCustomerId yok", new { decisionRevision = 1, requestId = Guid.NewGuid() }),
                     ("boş wpfCustomerId", new { wpfCustomerId = "", decisionRevision = 1, requestId = Guid.NewGuid() }),
                     ("Guid olmayan wpfCustomerId",
                         new { wpfCustomerId = NewLetters(12), decisionRevision = 1, requestId = Guid.NewGuid() }),
                     ("decisionRevision yok", new { wpfCustomerId = hex, requestId = Guid.NewGuid() }),
                     ("requestId yok", new { wpfCustomerId = hex, decisionRevision = 1 }),
                     ("boş requestId", new { wpfCustomerId = hex, decisionRevision = 1, requestId = Guid.Empty }),
                     ("istek satırında Id yok", new
                     {
                         wpfCustomerId = hex, decisionRevision = 1, requestId = Guid.NewGuid(),
                         paymentRequests = new object[] { new { version = 1 } },
                     }),
                     ("istek satırında sürüm yok", new
                     {
                         wpfCustomerId = hex, decisionRevision = 1, requestId = Guid.NewGuid(),
                         paymentRequests = new object[] { new { id = record } },
                     }),
                     ("yinelenen istek Id'si", new
                     {
                         wpfCustomerId = hex, decisionRevision = 1, requestId = Guid.NewGuid(),
                         paymentRequests = new object[] { new { id = record, version = 1 }, new { id = record, version = 1 } },
                     }),
                 })
        {
            var resp = await ConfirmRawAsync(tenant.Client, probe.Id, body);
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, why);
            (await TitleAsync(resp)).Should().Be("invalid-request", why);
        }
        (await RowAsync(probe.Id)).Should().BeEquivalentTo(probeBefore, o => o.Excluding(m => m.BankTransaction), "400 yazmaz");
        (await EventsAsync(probe.Id)).Should().BeEmpty();
        (await PaymentsAsync(license)).Should().BeEmpty("400 ödeme yazmaz");

        var byHex = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        var byDashes = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        (await ConfirmOkAsync(tenant.Client, byHex.Id, ConfirmBody(hex, 1)))
            .Should().Be(new BankDecisionResultDto("approved", 2), "seçicinin hex'i");
        (await ConfirmOkAsync(tenant.Client, byDashes.Id, ConfirmBody(customer.ToString("D"), 1)))
            .Should().Be(new BankDecisionResultDto("approved", 2), "tireli Id");
        foreach (var tx in new[] { byHex, byDashes })
        {
            (await RowAsync(tx.Id)).ActualWpfCustomerId.Should().Be(customer);
            (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Which.WpfCustomerId.Should().Be(customer);
        }
    }

    /// <summary>Banka satırı (tasarım §2.3, Karar 7): <c>Source = Bank</c>, <c>Approved</c>, <c>BankHuman</c>, tutar ve ödeme anı
    /// hareketin, <c>PdfHash</c> boş, gönderen adı boş, <c>ReferansNo = bank:{tx:N}:{n}</c> (n = 1 + o harekete yazılmış banka
    /// satırı, geri alınmış <c>Rejected</c> dahil), onaylayan kiracı ve personelde personel Id'si, müşteri asıl kayıt, hareket
    /// bağı; kargo yönergesi yazılmaz (varsayılan). Karar satırı <c>Approved</c>, ödeme, gerçek müşteri, karar anı (onayın anı),
    /// yüzey ve revizyon +1; en küçük <c>Confirmed</c> olayı aktör, personel Id'si, yüzey, hareket, ödeme, müşteri ve istek kimliğini
    /// taşır, <c>DetailsJson</c> yalnız <c>{decision, decisionRevision}</c>.</summary>
    [Fact]
    public async Task Evet_banka_satirini_tasarimin_alanlariyla_yazar()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), 480m,
            row: m => Propose(m, customer));
        var requestId = Guid.NewGuid();

        (await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, requestId)))
            .Should().Be(new BankDecisionResultDto("approved", 2));

        var confirmed = (await EventsAsync(tx.Id)).Should().ContainSingle().Subject;
        var payment = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject;
        payment.Should().BeEquivalentTo(new
        {
            LicenseId = license,
            Source = PaymentSource.Bank,
            Status = PaymentStatus.Approved,
            ApprovalSource = (PaymentApprovalSource?)PaymentApprovalSource.BankHuman,
            Amount = 480m,
            PaidAt = tx.OccurredAt,
            PdfHash = (string?)null,
            PayerName = "",
            ReferansNo = $"bank:{tx.Id:N}:1",
            ApprovedAt = (DateTimeOffset?)confirmed.CreatedAt,
            ApprovedByCustomerId = (Guid?)tenant.CustomerId,
            ApprovedByOperatorId = (Guid?)null,
            WpfCustomerId = (Guid?)customer,
            BankTransactionId = (Guid?)tx.Id,
            ShopperId = (Guid?)null,
            ShipmentDirective = ShipmentDirective.Normal,
            CreatedAt = confirmed.CreatedAt,
            UpdatedAt = confirmed.CreatedAt,
            RejectedAt = (DateTimeOffset?)null,
            RejectedByCustomerId = (Guid?)null,
            RejectReason = (string?)null,
        });
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Approved,
            DecisionRevision = 2,
            Status = PaymentMatchStatus.ConfirmedByHuman,
            PaymentId = (Guid?)payment.Id,
            ActualWpfCustomerId = (Guid?)customer,
            DecidedAt = (DateTimeOffset?)confirmed.CreatedAt,
            DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Panel,
            ProposedWpfCustomerId = (Guid?)customer,
        });
        confirmed.Should().BeEquivalentTo(new
        {
            LicenseId = license,
            TxId = (Guid?)tx.Id,
            Action = BankDecisionActions.Confirmed,
            ActorKind = BankDecisionActorKind.Owner,
            OperatorId = (Guid?)null,
            Surface = BankDecisionSurface.Panel,
            PaymentId = (Guid?)payment.Id,
            RelatedPaymentId = (Guid?)null,
            WpfCustomerId = (Guid?)customer,
            RequestId = (Guid?)requestId,
            ReasonCode = (string?)null,
            WouldAutoApprove = (bool?)null,
            OrderSetReliable = (bool?)null,
        });
        DecisionDetails(confirmed).Should().Be(("approved", 2));

        // Personel: onaylayan personel; ApprovedByCustomerId yine kiracı.
        var staff = await StaffClientAsync(tenant.Client);
        var byStaff = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        await ConfirmOkAsync(staff.Client, byStaff.Id, ConfirmBody(customer, 1));
        var staffPayment = (await BankPaymentsAsync(byStaff.Id)).Should().ContainSingle().Subject;
        (staffPayment.ApprovedByCustomerId, staffPayment.ApprovedByOperatorId)
            .Should().Be(((Guid?)tenant.CustomerId, (Guid?)staff.OperatorId), "personelde personel Id'si");
        var staffEvent = (await EventsAsync(byStaff.Id)).Should().ContainSingle().Subject;
        (staffEvent.ActorKind, staffEvent.OperatorId).Should().Be((BankDecisionActorKind.Staff, (Guid?)staff.OperatorId));

        // Geri alınmış onaydan sonra satır Unmatched, banka satırı Rejected kalır: yeni onay bir sonraki n ile yazılır.
        var reverted = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-1),
            row: m => m.DecisionRevision = 3);
        await AddRejectedBankPaymentAsync(license, reverted, customer, n: 1);
        (await ConfirmOkAsync(tenant.Client, reverted.Id, ConfirmBody(customer, 3)))
            .Should().Be(new BankDecisionResultDto("approved", 4));
        (await BankPaymentsAsync(reverted.Id)).Where(p => p.Status == PaymentStatus.Approved).Should().ContainSingle()
            .Which.ReferansNo.Should().Be($"bank:{reverted.Id:N}:2", "n = 1 + o harekete yazılmış banka satırı, Rejected dahil");
    }

    /// <summary>Satırın durumu bugünkü kuralla (tasarım §3 <c>Approved</c>; <c>PaymentMatchReconciler.HumanStatusAsync</c>, dekont
    /// bağının kuralı): öneri seçilen müşteriyse ya da kişi düzeyi (v2) satırda seçilen önerinin kişisinin öbür satırıysa
    /// <c>ConfirmedByHuman</c>, başka kişi <c>Contradicted</c>, önerisiz satırda <c>ManualOnly</c>; boş sürümlü satır satır düzeyinde
    /// karşılaştırılır (aynı kişinin öbür satırı <c>Contradicted</c>). Öneri satırda kalır, gerçek müşteri seçilen.</summary>
    [Theory]
    [InlineData("oneri")]
    [InlineData("onerinin-kisisi")]
    [InlineData("baska-kisi")]
    [InlineData("onerisiz")]
    [InlineData("bos-surum")]
    public async Task Satirin_durumu_oneriye_gore(string durum)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var group = $"G-{Guid.NewGuid():N}";
        var ig = await AddCustomerAsync(license, "instagram", c => c.GroupId = group);
        var tt = await AddCustomerAsync(license, "tiktok", c => c.GroupId = group);
        var other = await AddCustomerAsync(license);
        (Guid? Proposal, int? Version, Guid Chosen, PaymentMatchStatus Expected) setup = durum switch
        {
            "oneri" => (ig, PaymentMatcher.PersonLevelVersion, ig, PaymentMatchStatus.ConfirmedByHuman),
            "onerinin-kisisi" => (ig, PaymentMatcher.PersonLevelVersion, tt, PaymentMatchStatus.ConfirmedByHuman),
            "baska-kisi" => (ig, PaymentMatcher.PersonLevelVersion, other, PaymentMatchStatus.Contradicted),
            "onerisiz" => (null, PaymentMatcher.PersonLevelVersion, tt, PaymentMatchStatus.ManualOnly),
            _ => (ig, null, tt, PaymentMatchStatus.Contradicted),
        };
        var (proposal, version, chosen, expected) = setup;
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), row: m =>
        {
            if (proposal is { } p) Propose(m, p);
            m.MatcherVersion = version;
        });

        (await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(chosen, 1)))
            .Should().Be(new BankDecisionResultDto("approved", 2), durum);

        var row = await RowAsync(tx.Id);
        (row.Decision, row.Status, row.ActualWpfCustomerId, row.ProposedWpfCustomerId)
            .Should().Be((PaymentMatchDecision.Approved, expected, (Guid?)chosen, proposal), durum);
    }

    /// <summary>Silinmiş müşteri (S3a Karar 11, S3b Karar 4, 6): <c>PurgedAt</c>'i dolu asıl kayda "Evet" 409
    /// <c>wpf-customer-purged</c> ("Müşteri silinmiş; başka müşteri seçin."), <c>requests</c> da; kopya Id'si asıl kayda çözülür.
    /// Servis müşteriyi deneme içinde asıl kayda çözer (birleştirme yarışı): uç çözmeden doğrudan kopya Id'siyle çağrılsa da
    /// reddeder. Hiçbir şey yazılmaz: satır, olay ve ödeme.</summary>
    [Fact]
    public async Task Silinmis_musteriye_Evet_ve_requests_409_wpf_customer_purged_hicbir_sey_yazilmaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var canonical = await AddCustomerAsync(license);
        var copy = await AddCustomerAsync(license, shape: c => c.MergedIntoId = canonical);
        await WithDbAsync(async db =>
        {
            (await db.WpfCustomerProjections.SingleAsync(c => c.Id == canonical)).MarkPurged(now);
            await db.SaveChangesAsync();
        });
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), row: m => Propose(m, canonical));
        var before = await RowAsync(tx.Id);

        foreach (var (why, customer) in new[] { ("asıl kayıt", canonical), ("kopya Id'si asıl kayda çözülür", copy) })
        {
            var problem = await ExpectConfirmConflictAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1), "wpf-customer-purged", why);
            problem.GetProperty("detail").GetString().Should().Be("Müşteri silinmiş; başka müşteri seçin.", why);
            var requests = await RequestsRawAsync(tenant.Client, tx.Id, customer);
            requests.StatusCode.Should().Be(HttpStatusCode.Conflict, why);
            (await TitleAsync(requests)).Should().Be("wpf-customer-purged", why);
        }

        (await ConfirmDirectAsync(license, tx.Id, new BankConfirmInput(copy, 1, Guid.NewGuid(), null, []), tenant.CustomerId))
            .Should().Be(new BankDecisionReply(BankDecisionReplyKind.CustomerPurged, null, null, null, null),
                "servis kopya Id'sini deneme içinde asıl kayda çözer");

        (await RowAsync(tx.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), "409 yazmaz");
        (await EventsAsync(tx.Id)).Should().BeEmpty();
        (await PaymentsAsync(license)).Should().BeEmpty("silinmiş müşteriye ödeme yazılmaz");
    }

    /// <summary>Dekonta bağlı (<c>PaymentId</c> dolu) satır ve geçersiz geçiş (tasarım §3, Karar 4): "Evet" yalnız
    /// <c>Awaiting</c> ya da <c>Unmatched</c>'ten, dekontsuz satırda; revizyon tutsa da dekonta bağlı <c>Awaiting</c> ve
    /// <c>Unmatched</c>, <c>Dismissed</c> ve <c>ClosedByReceipt</c> 409 <c>stale</c>. "Evet" ikinci bir ödeme yazıp bağı ezmez:
    /// satır, olay ve ödemeler aynı kalır.</summary>
    [Fact]
    public async Task Dekonta_bagli_ya_da_gecisi_gecersiz_satir_stale_ikinci_odeme_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var receipts = new[] { await AddReceiptAsync(license), await AddReceiptAsync(license), await AddReceiptAsync(license) };
        var linkedAwaiting = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-5),
            row: m => m.PaymentId = receipts[0].Id);
        var linkedUnmatched = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-4), row: m =>
        {
            m.PaymentId = receipts[1].Id;
            m.ActualWpfCustomerId = customer;
            m.DecidedAt = now.AddHours(-3.5);
        });
        var dismissed = await AddTransferAsync(license, PaymentMatchDecision.Dismissed, now.AddHours(-3),
            row: m => m.DismissReason = BankDismissReason.Refund);
        var closed = await AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, now.AddHours(-2), row: m =>
        {
            m.PaymentId = receipts[2].Id;
            m.ActualWpfCustomerId = customer;
            m.DecidedAt = now.AddHours(-1.5);
            m.Status = PaymentMatchStatus.ConfirmedByHuman;
        });
        var paymentsBefore = await PaymentsAsync(license);
        paymentsBefore.Should().HaveCount(3, "ön koşul: üç dekont");

        foreach (var (why, tx) in new[]
                 {
                     ("dekonta bağlı Awaiting", linkedAwaiting), ("dekonta bağlı Unmatched", linkedUnmatched),
                     ("Dismissed", dismissed), ("ClosedByReceipt", closed),
                 })
        {
            var before = await RowAsync(tx.Id);
            await ExpectConfirmConflictAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1), "stale", why);
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), why);
            (await EventsAsync(tx.Id)).Should().BeEmpty(why);
        }
        (await PaymentsAsync(license)).Select(p => p.Id).Should().BeEquivalentTo(paymentsBefore.Select(p => p.Id),
            "ikinci ödeme yazılmaz");
    }

    /// <summary>Canlı kira ve seçilen kayıtlar (tasarım §2.1, §4.2; Karar 5): seçilen her kayıt seçilen kişinin listesinde ve sürümü
    /// eşit olmalı. Listede olmayan kayıt (bilinmeyen Id ya da yalnız salt okunur tahsis satırıyla görünen kapanmış istek) ya da
    /// sürümü değişmiş kayıt 409 <c>stale</c>; aynı seçim güncel sürümle geçer. Kişide canlı kira (<c>requestInProgress</c>) varken
    /// seçim boş olsa da <c>stale</c>. Reddedilen istek hiçbir şey yazmaz.</summary>
    [Fact]
    public async Task Canli_kira_listede_olmayan_ya_da_surumu_degismis_kayit_stale()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-5));
        var record = await AddLeaseAsync(license, customer, stream, [await AddOrderAsync(license, customer, stream, 250m)],
            now.AddHours(-4));
        // Kapanmış istek: dekont tahsisiyle kalanı 0, siparişi sonradan bağlandı; listede yok, yalnız salt okunur tahsis satırıyla
        // görünür (§6 requests).
        var closedStream = await AddStreamAsync(license, now.AddHours(-5));
        var closedOrder = await AddOrderAsync(license, customer, closedStream, 300m);
        var closedRecord = await AddLeaseAsync(license, customer, closedStream, [closedOrder], now.AddHours(-4.5));
        await AllocateReceiptAsync(license, closedRecord, customer, 300m, now.AddHours(-4.4));
        await BindAsync(closedOrder, now.AddHours(-4.3));
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), 250m);
        var before = await RowAsync(tx.Id);

        var listed = await RequestsAsync(tenant.Client, tx.Id, customer);
        listed.RequestInProgress.Should().BeFalse("ön koşul: canlı kira yok");
        listed.Rows.Select(r => (r.RecordId, r.Version)).Should().Equal(new[] { (record, 1) },
            "ön koşul: kapanmış istek listede değil");

        foreach (var (why, requests) in new (string, RecordToken[])[]
                 {
                     ("listede olmayan kayıt", [new RecordToken(Guid.NewGuid(), 1)]),
                     ("yalnız salt okunur tahsis satırıyla görünen kapanmış istek", [new RecordToken(closedRecord, 1)]),
                     ("sürümü değişmiş kayıt", [new RecordToken(record, 2)]),
                     ("biri listede, biri değil", [new RecordToken(record, 1), new RecordToken(closedRecord, 1)]),
                 })
            await ExpectConfirmConflictAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, requests: requests), "stale", why);

        var control = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-0.9), 250m);
        (await ConfirmOkAsync(tenant.Client, control.Id, ConfirmBody(customer, 1, requests: [new RecordToken(record, 1)])))
            .Should().Be(new BankDecisionResultDto("approved", 2), "kontrol: listedeki kayıt güncel sürümüyle seçilir");

        await AddLiveLeaseAsync(license, customer, await AddStreamAsync(license, now.AddMinutes(-30)));
        (await RequestsAsync(tenant.Client, tx.Id, customer)).RequestInProgress
            .Should().BeTrue("ön koşul: kişiye şu anda istek gönderiliyor");
        await ExpectConfirmConflictAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1), "stale",
            "canlı kira kişi genelinde: seçim boş olsa da");

        (await RowAsync(tx.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), "409 yazmaz");
        (await EventsAsync(tx.Id)).Should().BeEmpty();
        (await BankPaymentsAsync(tx.Id)).Should().BeEmpty();
    }

    /// <summary>Revizyon ve <c>requestId</c> S3a Karar 6'nın sırasıyla (S3b Karar 4, 5): revizyonu sistem artırmış
    /// <c>Awaiting</c>'de eski ya da ileri revizyon 409 <c>stale</c>; onaydan sonra eski revizyon 409 <c>already-decided</c>
    /// (<c>decision</c> <c>approved</c>, revizyon, onayın yüzeyi, anı onay olayınınki), güncel revizyon geçersiz geçiştir
    /// (<c>Approved</c>'dan "Evet" yok: <c>stale</c>). Aynı <c>requestId</c> bayat revizyonla da 200 ve ilk yanıtı alır; ikinci
    /// olay ve ikinci ödeme yazılmaz.</summary>
    [Fact]
    public async Task Revizyon_ve_requestId_S3a_kuraliyla()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2),
            row: m => m.DecisionRevision = 2);

        foreach (var revision in new[] { 1, 3 })
            await ExpectConfirmConflictAsync(tenant.Client, tx.Id, ConfirmBody(customer, revision), "stale",
                $"revizyonu sistem artırmış soru, revizyon {revision}");
        (await EventsAsync(tx.Id)).Should().BeEmpty("ön koşul: 409 olay yazmaz");

        var requestId = Guid.NewGuid();
        var first = await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 2, requestId), WpfUserAgent);
        first.Should().Be(new BankDecisionResultDto("approved", 3));
        var confirmedAt = (await EventsAsync(tx.Id)).Should().ContainSingle().Subject.CreatedAt;

        var problem = await ExpectConfirmConflictAsync(tenant.Client, tx.Id, ConfirmBody(customer, 2), "already-decided",
            "onaydan sonra eski revizyon");
        problem.GetProperty("decision").GetString().Should().Be("approved");
        problem.GetProperty("decisionRevision").GetInt32().Should().Be(3);
        problem.GetProperty("decidedVia").GetString().Should().Be("wpf");
        problem.GetProperty("decidedAt").GetDateTimeOffset().Should().Be(confirmedAt, "kararın anı onay olayından");
        await ExpectConfirmConflictAsync(tenant.Client, tx.Id, ConfirmBody(customer, 3), "stale",
            "güncel revizyon, geçersiz geçiş (Approved)");

        (await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 2, requestId)))
            .Should().Be(first, "yinelenen istek bayat revizyonla da ilk yanıtı alır");
        (await EventsAsync(tx.Id)).Should().ContainSingle("yinelenen istek olay yazmaz").Which.RequestId.Should().Be(requestId);
        (await BankPaymentsAsync(tx.Id)).Should().ContainSingle("yinelenen istek ikinci ödeme yazmaz");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.DecisionRevision).Should().Be((PaymentMatchDecision.Approved, 3));
    }

    /// <summary><c>ShopperId</c> (tasarım §2.3, Karar 7): lisansta ayrılmamış (<c>LeftAt</c> boş), müşterisi seçilen kayıt ya da
    /// kopyası olan ve kanıt kuralıyla (<c>ShopperCustomerResolver.ResolveLinkAsync</c>) seçilen kayda çözülen bağlantılardan tek
    /// shopper. Ayrılmış bağlantı ve telefon kanıtı olmayan geçici kopyanın bağlantısı sayılmaz; (geçici olmayan) kopyadaki bağlantı
    /// asıl kayda çözülür. İki shopper çıkarsa ya da hiç yoksa boş (temkinli: ödeme yanlış kişiye görünmez).</summary>
    [Fact]
    public async Task ShopperId_kanitla_cozulen_tek_baglantidan_iki_shopperda_bos()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;

        var single = await AddCustomerAsync(license);
        var singleShopper = await AddShopperLinkAsync(license, single);
        await AddShopperLinkAsync(license, single, leftAt: now.AddDays(-1));
        var provisional = await AddCustomerAsync(license, shape: c =>
        {
            c.MergedIntoId = single;
            c.CreatedByShopper = true;
        });
        await AddShopperLinkAsync(license, provisional);

        var viaCopy = await AddCustomerAsync(license);
        var copy = await AddCustomerAsync(license, shape: c => c.MergedIntoId = viaCopy);
        var copyShopper = await AddShopperLinkAsync(license, copy);

        var twoShoppers = await AddCustomerAsync(license);
        await AddShopperLinkAsync(license, twoShoppers);
        var twoCopy = await AddCustomerAsync(license, shape: c => c.MergedIntoId = twoShoppers);
        await AddShopperLinkAsync(license, twoCopy);

        var linkless = await AddCustomerAsync(license);

        foreach (var (why, customer, expected) in new (string, Guid, Guid?)[]
                 {
                     ("tek bağlantı; ayrılmış ve kanıtsız geçici kopyanınki sayılmaz", single, singleShopper),
                     ("kopyadaki tek bağlantı asıl kayda çözülür", viaCopy, copyShopper),
                     ("iki shopper", twoShoppers, null),
                     ("bağlantı yok", linkless, null),
                 })
        {
            var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
            await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));
            (await BankPaymentsAsync(tx.Id)).Should().ContainSingle(why).Which.ShopperId.Should().Be(expected, why);
        }
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Tenant(HttpClient Client, Guid CustomerId);

    private async Task<Tenant> TenantAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        return new Tenant(client, customerId);
    }

    /// <summary>Kiracının personel operatörünü açar; jetonunu taşıyan istemciyi ve operatör Id'sini döner. Giriş bilgisi
    /// üretilir.</summary>
    private async Task<(HttpClient Client, Guid OperatorId)> StaffClientAsync(HttpClient owner)
    {
        var email = $"op-{Guid.NewGuid():N}@example.com";
        var credential = $"pw-{Guid.NewGuid():N}";
        (await owner.PostAsJsonAsync("/api/panel/operators",
                new { email, name = "Operatör", password = credential, role = OperatorRoles.Staff }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var client = _factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = credential });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", doc.RootElement.GetProperty("token").GetString());
        return (client, doc.RootElement.GetProperty("operatorId").GetGuid());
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

    /// <summary>Kiracının <c>enabled</c> lisansı (kaydeder): geçerli, soru bayrağı açık, <c>Since</c> üç gün önce, eşleştirmeye açık
    /// bağlantı.</summary>
    private async Task<Guid> AddLicenseAsync(Guid customerId)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"LDK-EVET-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-3),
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

    private static string NewLetters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Müşteri kaydı (kaydeder): üretilmiş kullanıcı adı; <paramref name="shape"/> grup, silinme ya da birleştirme gibi
    /// alanları verir.</summary>
    private async Task<Guid> AddCustomerAsync(Guid license, string platform = Platform,
        Action<WpfCustomerProjection>? shape = null)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            var customer = new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = platform, Username = $"alici_{NewLetters(10)}",
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            shape?.Invoke(customer);
            db.WpfCustomerProjections.Add(customer);
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gelen hareket ve eşleşme satırı (kaydeder): karar, revizyon 1, öneri yok, kişi düzeyi sürüm; <paramref name="row"/>
    /// satırı biçimler.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, PaymentMatchDecision decision, DateTimeOffset occurredAt,
        decimal amount = 100m, Action<PaymentMatch>? row = null)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = $"EFT {NewLetters(6)}", TransactionCode = "FT", FetchedAt = occurredAt,
        };
        var match = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Layer = PaymentMatchLayer.None, Decision = decision, DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink,
            MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = occurredAt, UpdatedAt = occurredAt,
        };
        row?.Invoke(match);
        await WithDbAsync(async db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(match);
            await db.SaveChangesAsync();
        });
        return tx;
    }

    /// <summary>Satırın kullanıcı adı önerisi (eşleştiricinin yazdığı biçimde).</summary>
    private static void Propose(PaymentMatch m, Guid customer)
    {
        m.ProposedWpfCustomerId = customer;
        m.Status = PaymentMatchStatus.Proposed;
        m.Layer = PaymentMatchLayer.UsernameInDescription;
        m.Confidence = PaymentMatcher.UsernameConfidence;
        m.Evidence = "username";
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
        var at = DateTimeOffset.UtcNow.AddHours(-6);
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
    /// siparişlerin bugünkü fiyatı (değişmemiş küme); sürüm 1.</summary>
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

    /// <summary>Canlı kira (kaydeder): kişiye şu anda istek gönderiliyor (<c>Sending</c>, süresi şimdiden başlar).</summary>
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

    /// <summary>Kaydın düz dekont onayıyla (<c>ReceiptHuman</c>) yazılmış, geri alınmamış tahsisi (kaydeder).</summary>
    private Task AllocateReceiptAsync(Guid license, Guid record, Guid customer, decimal amount, DateTimeOffset at) =>
        WithDbAsync(async db =>
        {
            var payment = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = license, WpfCustomerId = customer, Amount = amount, PaidAt = at,
                ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved,
                ApprovalSource = PaymentApprovalSource.ReceiptHuman, ApprovedAt = at, CreatedAt = at, UpdatedAt = at,
            };
            db.Payments.Add(payment);
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = license, PaymentId = payment.Id, ExpectationId = record,
                Kind = PaymentAllocationKind.Payment, Amount = amount, CreatedAt = at,
            });
            await db.SaveChangesAsync();
        });

    /// <summary>Siparişin adımsız kargo bağı ("Elle gir"; kaydeder).</summary>
    private Task BindAsync(Guid order, DateTimeOffset at) =>
        WithDbAsync(async db =>
        {
            var o = await db.Orders.SingleAsync(x => x.Id == order);
            o.ShipmentId = Guid.NewGuid();
            o.ShipmentSetAt = at;
            await db.SaveChangesAsync();
        });

    /// <summary>Müşterisiz, shopper'sız onaylı dekont (kaydeder): bağ hedefi.</summary>
    private async Task<Payment> AddReceiptAsync(Guid license)
    {
        var now = DateTimeOffset.UtcNow;
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Amount = 100m, PaidAt = now.AddHours(-6),
            ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved, ApprovedAt = now, CreatedAt = now, UpdatedAt = now,
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>Geri alınmış "Evet"in banka satırı (kaydeder): <c>Rejected</c>, n'inci banka satırı.</summary>
    private Task AddRejectedBankPaymentAsync(Guid license, BankTransaction tx, Guid customer, int n) =>
        WithDbAsync(async db =>
        {
            var at = DateTimeOffset.UtcNow.AddMinutes(-30);
            db.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(), LicenseId = license, Source = PaymentSource.Bank, Status = PaymentStatus.Rejected,
                ApprovalSource = PaymentApprovalSource.BankHuman, Amount = tx.Amount, PaidAt = tx.OccurredAt, PayerName = "",
                ReferansNo = $"bank:{tx.Id:N}:{n}", WpfCustomerId = customer, BankTransactionId = tx.Id,
                ApprovedAt = at.AddMinutes(-10), RejectedAt = at, CreatedAt = at.AddMinutes(-10), UpdatedAt = at,
            });
            await db.SaveChangesAsync();
        });

    /// <summary>Müşterinin shopper'ı ve lisanstaki bağlantısı (kaydeder); <paramref name="leftAt"/> doluysa ayrılmış. Telefon
    /// üretilir, doğrulanmamış. Shopper'ın Id'si döner.</summary>
    private async Task<Guid> AddShopperLinkAsync(Guid license, Guid customer, DateTimeOffset? leftAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = $"Alici {NewLetters(6)}", Phone = TestPhone.NewE164(), Address = "-",
            CreatedAt = now, UpdatedAt = now,
        };
        await WithDbAsync(async db =>
        {
            db.Shoppers.Add(shopper);
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license, Platform = Platform,
                Username = $"u_{shopper.Id:N}", WpfCustomerId = customer, JoinedAt = now.AddDays(-2), LeftAt = leftAt,
            });
            await db.SaveChangesAsync();
        });
        return shopper.Id;
    }

    private Task<PaymentMatch> RowAsync(Guid txId) =>
        WithDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId));

    /// <summary>Hareketin olayları, an (eşitlikte Id) sırasıyla.</summary>
    private Task<List<BankDecisionEvent>> EventsAsync(Guid txId) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.TxId == txId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync());

    /// <summary>Hareketi onaylatan ödemeler (<c>BankTransactionId</c>).</summary>
    private Task<List<Payment>> BankPaymentsAsync(Guid txId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().Where(p => p.BankTransactionId == txId).ToListAsync());

    private Task<List<Payment>> PaymentsAsync(Guid license) =>
        WithDbAsync(db => db.Payments.AsNoTracking().Where(p => p.LicenseId == license).ToListAsync());

    /// <summary>İnsan kararı olayının <c>DetailsJson</c>'ı: yalnız <c>decision</c> ve <c>decisionRevision</c>.</summary>
    private static (string? Decision, int Revision) DecisionDetails(BankDecisionEvent e)
    {
        var details = JsonDocument.Parse(e.DetailsJson!).RootElement;
        details.EnumerateObject().Select(p => p.Name).Should().Equal("decision", "decisionRevision");
        return (details.GetProperty("decision").GetString(), details.GetProperty("decisionRevision").GetInt32());
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        var json = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }

    /// <summary>"Evet"in gövdesi: müşteri seçicinin hex'iyle, istek kimliği verilmezse üretilir.</summary>
    private static object ConfirmBody(Guid customer, int revision, Guid? requestId = null,
        IReadOnlyList<RecordToken>? requests = null) =>
        ConfirmBody(customer.ToString("N"), revision, requestId, requests);

    private static object ConfirmBody(string customer, int revision, Guid? requestId = null,
        IReadOnlyList<RecordToken>? requests = null) =>
        new
        {
            wpfCustomerId = customer,
            decisionRevision = revision,
            requestId = requestId ?? Guid.NewGuid(),
            paymentRequests = (requests ?? []).Select(r => new { id = r.Id, version = r.Version }).ToArray(),
        };

    private static async Task<HttpResponseMessage> ConfirmRawAsync(HttpClient client, Guid txId, object body,
        string? userAgent = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/{txId}/confirm")
        {
            Content = JsonContent.Create(body),
        };
        if (userAgent is not null) request.Headers.UserAgent.ParseAdd(userAgent);
        return await client.SendAsync(request);
    }

    private static async Task<BankDecisionResultDto> ConfirmOkAsync(HttpClient client, Guid txId, object body,
        string? userAgent = null)
    {
        var resp = await ConfirmRawAsync(client, txId, body, userAgent);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankDecisionResultDto>())!;
    }

    /// <summary>"Evet"in 409'u: başlık beklenen, gövde (uzantılarıyla) döner.</summary>
    private static async Task<JsonElement> ExpectConfirmConflictAsync(HttpClient client, Guid txId, object body, string title,
        string because)
    {
        var resp = await ConfirmRawAsync(client, txId, body);
        var json = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{because}: {json}");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("title").GetString().Should().Be(title, $"{because}: {json}");
        return doc.RootElement.Clone();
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

    /// <summary>Karar servisinin "Evet"i, uç olmadan, kendi kapsamında (sahip, panel).</summary>
    private async Task<BankDecisionReply> ConfirmDirectAsync(Guid license, Guid txId, BankConfirmInput input,
        Guid tenantCustomerId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ConfirmAsync(license, txId, input,
            new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), tenantCustomerId,
            DataDestruction.AdminActor, CancellationToken.None);
    }
}
