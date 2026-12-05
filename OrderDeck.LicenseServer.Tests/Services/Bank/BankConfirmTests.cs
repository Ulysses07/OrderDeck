using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Hangfire;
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
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// "Evet" ucu (<c>POST /api/panel/bank-transfers/{id}/confirm</c>; banka havalesi spec'i 2026-10-10 §2.3, §3 "Jeton, requestId ve
/// 409", §4.1, §6; S3b planı Görev 7, Karar 4-7), InMemory: gövde (müşteri Id'si dize, hex ya da tireli), banka satırı
/// (<c>Source = Bank</c>) ve karar satırı, satırın durumu, silinmiş müşteri reddi (<c>requests</c> dahil), dekonta bağlı ya da
/// geçişi geçersiz satır, canlı kira ve seçilen kayıtların sürümü, revizyon ve <c>requestId</c> sırası, <c>ShopperId</c>'nin
/// kanıt kuralı. Görev 8: tahsis ve kayıt jetonu (Karar 8), kargo adımı (Karar 25), IBAN çifti ve IBAN durumu (Karar 2), elle
/// eşlenmiş satırda önceki kararın izinin sarılması, olayın türü ve geri kalanı (Karar 26), commit sonrası etiket (§4.1); dekont
/// kolları Görev 9'da. Hâl ve kiracı yalıtımı, stok personeli ve olayın aktörü öbür karar uçlarıyla birlikte
/// <see cref="PanelBankTransfersControllerTests"/>'te; yeniden değerlendirme tetiği (Karar 24) <see cref="UnmatchedReevaluationTests"/>'te.
/// Tohumlar üretilir (kimlik, kullanıcı adı, telefon, özet); "enabled" hâlini sınayan her test önce kapının gerçek hâlini iddia eder.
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
    /// yüzey ve revizyon +1; <c>Confirmed</c> olayı aktör, personel Id'si, yüzey, hareket, ödeme, müşteri ve istek kimliğini taşır,
    /// <c>DetailsJson</c>'ın karar ve revizyonu yeni kararınkidir (öbür anahtarları Görev 8'in testlerinde, Karar 26).</summary>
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

    /// <summary>"Evet"in tahsisi (tasarım §4.2, §2.2, §5.3; S3b planı Karar 8, 26): seçilen kayıtlar istek anı sırasıyla en eskiden
    /// kalanlarına dek, sonuncusu kısmen (A 200 önce, B 300 sonra; 400'lük havale ⇒ A 200, B 200), banka satırının <c>Payment</c>
    /// tahsisi olarak, onayın anında. Kayıt jetonu kişi×kapsam düzeyinde artar: seçilen kapsamların vazgeçilmemiş bütün kayıtları (aynı
    /// kapsamın seçilmeyen eski kaydı dahil) <c>Version + 1</c>; vazgeçilmiş kayıt ve seçilmeyen kapsamın kaydı aynı. Olay seçilen
    /// kayıtları okunan sürüm ve tahsis edilen tutarla (<c>expectations</c>) ve havalenin tutarıyla taşır; <c>ExpectationId</c> yalnız
    /// tek seçimde dolu.</summary>
    [Fact]
    public async Task Evet_secilen_kayitlara_tahsis_yazar_kapsam_jetonlarini_artirir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var firstStream = await AddStreamAsync(license, now.AddHours(-10));
        var firstOrder = await AddOrderAsync(license, customer, firstStream, 200m);
        var earlier = await AddLeaseAsync(license, customer, firstStream, [firstOrder], now.AddHours(-9));
        var abandoned = await AddRecordAsync(license, customer, SessionScope(firstStream), [firstOrder], now.AddHours(-8.5),
            PaymentRequestState.Abandoned);
        var a = await AddLeaseAsync(license, customer, firstStream, [firstOrder], now.AddHours(-8));
        var secondStream = await AddStreamAsync(license, now.AddHours(-7));
        var b = await AddLeaseAsync(license, customer, secondStream, [await AddOrderAsync(license, customer, secondStream, 300m)],
            now.AddHours(-6));
        var thirdStream = await AddStreamAsync(license, now.AddHours(-5));
        var untouched = await AddLeaseAsync(license, customer, thirdStream,
            [await AddOrderAsync(license, customer, thirdStream, 150m)], now.AddHours(-4));
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), 400m);
        (await RequestsAsync(tenant.Client, tx.Id, customer)).Rows.Select(r => (r.RecordId, r.Version))
            .Should().Equal(new[] { (a, 1), (b, 1), (untouched, 1) }, "ön koşul: kapsam başına en yeni Delivered, sürüm 1");

        (await ConfirmOkAsync(tenant.Client, tx.Id,
                ConfirmBody(customer, 1, requests: [new RecordToken(a, 1), new RecordToken(b, 1)])))
            .Should().Be(new BankDecisionResultDto("approved", 2));

        var confirmed = (await EventsAsync(tx.Id)).Should().ContainSingle().Subject;
        var payment = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject;
        (await AllocationsAsync(payment.Id)).Select(x => (x.ExpectationId, x.Kind, x.Amount, x.CreatedAt, x.ReversedAt))
            .Should().BeEquivalentTo(new[]
            {
                (a, PaymentAllocationKind.Payment, 200m, confirmed.CreatedAt, (DateTimeOffset?)null),
                (b, PaymentAllocationKind.Payment, 200m, confirmed.CreatedAt, (DateTimeOffset?)null),
            }, "en eskiden kalanına dek, sonuncusu kısmen");
        (await VersionsAsync(earlier, abandoned, a, b, untouched)).Should().Equal(new[] { 2, 1, 2, 2, 1 },
            "seçilen kapsamların vazgeçilmemiş kayıtları +1; vazgeçilmiş ve seçilmeyen kapsamın kaydı aynı");
        confirmed.ExpectationId.Should().BeNull("iki seçim");
        var details = ConfirmDetailsOf(confirmed);
        details.Expectations.Should().Equal(new[] { (a, 1, 200m), (b, 1, 200m) });
        details.Amount.Should().Be(400m, "havalenin tutarı");

        var single = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddMinutes(-30), 150m);
        await ConfirmOkAsync(tenant.Client, single.Id, ConfirmBody(customer, 1, requests: [new RecordToken(untouched, 1)]));
        var singleEvent = (await EventsAsync(single.Id)).Should().ContainSingle().Subject;
        singleEvent.ExpectationId.Should().Be(untouched, "tek seçimde olayın beklentisi o kayıt");
        ConfirmDetailsOf(singleEvent).Expectations.Should().Equal(new[] { (untouched, 1, 150m) });
        (await VersionsAsync(untouched)).Should().Equal(new[] { 2 });
    }

    /// <summary>Kümesiz onay (tasarım §4.2, §4.6.1-2/3; S3b planı Karar 8, 25): istek seçilmeden ya da yalnız <c>cumulative</c> kayıt
    /// seçilerek verilen "Evet" tahsis yazmaz ve jeton artırmaz (birim yalnız <c>session:</c>); onaylanan müşteriye tek, siparişsiz
    /// <c>Waiting</c> adım yazılır: nedeni ve kararı boş, deneme sayısı 0, sıradaki deneme, doğuş ve hâl anı onayın anı.</summary>
    [Fact]
    public async Task Istek_secilmeden_ve_cumulative_secimde_tahsis_yok_siparissiz_adim()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-6));
        var lease = await AddLeaseAsync(license, customer, stream, [await AddOrderAsync(license, customer, stream, 100m)],
            now.AddHours(-5));
        var cumulative = await AddRecordAsync(license, customer, PaymentRequestRules.CumulativeScope,
            [await AddOrderAsync(license, customer, stream, 100m)], now.AddHours(-4));
        var unselected = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        var cumulativeSelected = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        (await RequestsAsync(tenant.Client, unselected.Id, customer)).Rows.Select(r => r.RecordId)
            .Should().BeEquivalentTo(new[] { lease, cumulative }, "ön koşul: iki kayıt da listede");

        await ConfirmOkAsync(tenant.Client, unselected.Id, ConfirmBody(customer, 1));
        await ConfirmOkAsync(tenant.Client, cumulativeSelected.Id,
            ConfirmBody(customer, 1, requests: [new RecordToken(cumulative, 1)]));

        foreach (var (why, tx, expectations) in new[]
                 {
                     ("istek seçilmedi", unselected, Array.Empty<(Guid, int, decimal)>()),
                     ("cumulative seçildi", cumulativeSelected, new[] { (cumulative, 1, 0m) }),
                 })
        {
            var confirmed = (await EventsAsync(tx.Id)).Should().ContainSingle(why).Subject;
            var payment = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle(why).Subject;
            (await AllocationsAsync(payment.Id)).Should().BeEmpty(why);
            var step = (await StepsAsync(payment.Id)).Should().ContainSingle(why).Subject;
            step.Should().BeEquivalentTo(new
            {
                LicenseId = license,
                CustomerKey = customer.ToString("N"),
                State = PaymentShipmentStepState.Waiting,
                Reason = (PaymentShipmentStepReason?)null,
                Decision = (PaymentShipmentStepDecision?)null,
                ProposedShipmentId = (Guid?)null,
                LastRequestId = (Guid?)null,
                Attempts = 0,
                NextAttemptAt = (DateTimeOffset?)confirmed.CreatedAt,
                CreatedAt = confirmed.CreatedAt,
                StateChangedAt = confirmed.CreatedAt,
            }, why);
            step.Orders.Should().BeEmpty(why);
            ConfirmDetailsOf(confirmed).Expectations.Should().Equal(expectations, why);
        }
        (await VersionsAsync(lease, cumulative)).Should().Equal(new[] { 1, 1 }, "birim yok, jeton artmaz");
    }

    /// <summary>Kargo adımı (tasarım §4.6.1-1/2, §4.6.3; S3b planı Karar 25): ödeme × müşteri satırı başına bir <c>Waiting</c> adım;
    /// aynı kişinin IG ve TT satırının siparişleri iki adım. Donmuş küme seçilen kira kayıtlarının güncel kümesi: kişide kalan, toplama
    /// giren sipariş; iptal edilen ve kişiden çıkan (başka kişinin) sipariş yok. Kopyanın Id'siyle saklanmış sipariş asıl kaydın adımına
    /// girer (ikinci adım doğmaz). Satırın <c>RecordId</c>'si siparişi içeren seçilenlerin en yenisi, <c>PriceAtApproval</c> onay
    /// anındaki (istekten sonra düzeltilmiş) fiyat.</summary>
    [Fact]
    public async Task Kargo_adimi_musteri_satiri_basina_donmus_kume()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var group = $"G-{Guid.NewGuid():N}";
        var ig = await AddCustomerAsync(license, "instagram", c => c.GroupId = group);
        var tt = await AddCustomerAsync(license, "tiktok", c => c.GroupId = group);
        var igCopy = await AddCustomerAsync(license, "instagram", c => c.MergedIntoId = ig);
        var outsider = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-8));
        var igOrder = await AddOrderAsync(license, ig, stream, 100m);
        var ttOrder = await AddOrderAsync(license, tt, stream, 120m);
        var copyOrder = await AddOrderAsync(license, igCopy, stream, 110m);
        var cancelledOrder = await AddOrderAsync(license, ig, stream, 80m);
        var outsiderOrder = await AddOrderAsync(license, outsider, stream, 90m);
        var deliveredOnly = await AddOrderAsync(license, tt, stream, 70m);
        var scope = SessionScope(stream);
        var delivered = await AddRecordAsync(license, ig, scope,
            [igOrder, ttOrder, copyOrder, cancelledOrder, outsiderOrder, deliveredOnly], now.AddHours(-6), members: [ig, tt]);
        var reminder = await AddRecordAsync(license, ig, scope, [igOrder, ttOrder, copyOrder, cancelledOrder, outsiderOrder],
            now.AddHours(-5), PaymentRequestState.Unconfirmed, members: [ig, tt]);
        await ShapeOrderAsync(cancelledOrder, o => o.CancelledAt = now.AddHours(-3));
        await ShapeOrderAsync(igOrder, o => o.Price = 95m);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), 300m);
        (await RequestsAsync(tenant.Client, tx.Id, ig)).Rows.Select(r => (r.RecordId, r.Version))
            .Should().BeEquivalentTo(new[] { (delivered, 1), (reminder, 1) }, "ön koşul: Delivered ve ondan yeni Unconfirmed listede");

        await ConfirmOkAsync(tenant.Client, tx.Id,
            ConfirmBody(ig, 1, requests: [new RecordToken(delivered, 1), new RecordToken(reminder, 1)]));

        var confirmed = (await EventsAsync(tx.Id)).Should().ContainSingle().Subject;
        var payment = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject;
        var steps = await StepsAsync(payment.Id);
        steps.Select(s => s.CustomerKey).Should().BeEquivalentTo(new[] { ig.ToString("N"), tt.ToString("N") },
            "IG ve TT satırı iki adım; kopyanın siparişi ikinci adım doğurmaz");
        foreach (var step in steps)
            (step.State, step.Reason, step.NextAttemptAt, step.LicenseId).Should().Be((PaymentShipmentStepState.Waiting,
                (PaymentShipmentStepReason?)null, (DateTimeOffset?)confirmed.CreatedAt, license), step.CustomerKey);
        steps.Single(s => s.CustomerKey == ig.ToString("N")).Orders
            .Select(o => (o.OrderId, o.RecordId, o.PriceAtApproval, o.LicenseId, o.BoundShipmentId, o.BoundSetAt))
            .Should().BeEquivalentTo(new[]
            {
                (igOrder, (Guid?)reminder, 95m, license, (Guid?)null, (DateTimeOffset?)null),
                (copyOrder, (Guid?)reminder, 110m, license, (Guid?)null, (DateTimeOffset?)null),
            }, "iptal edilen yok; fiyat onay anındaki; satır siparişi içeren seçilenlerin en yenisi");
        steps.Single(s => s.CustomerKey == tt.ToString("N")).Orders
            .Select(o => (o.OrderId, o.RecordId, o.PriceAtApproval))
            .Should().BeEquivalentTo(new[] { (ttOrder, (Guid?)reminder, 120m), (deliveredOnly, (Guid?)delivered, 70m) },
                "kişiden çıkan (başka kişinin) sipariş yok; yalnız eski kayıttaki sipariş o kayıtla");
    }

    /// <summary>"Evet"in IBAN'ı ve IBAN durumu (tasarım §2.5, §4.1; S3b planı Karar 2, 26): geçerli özetli harekette yeni çift
    /// <c>BankConfirm</c> (öğreten havale bu hareket, onayla doğar, süre işlem anı) ve karar işaretlenir; IBAN durumunda
    /// <c>Disputed</c> kalkar, son havale ilerler. Aynı özete başka kişiye "Evet" ikinci çifti yazar ve <c>Shared</c> olur; aynı
    /// kişinin iki satırına iki "Evet" iki çift yazar, <c>Shared</c> yazmaz. Gölgede öğrenilmiş çift <c>BankConfirm</c>'e yükselir
    /// (öğreten havale ve doğuşu aynı, süre ileri). Olay çifti (<c>memoryId</c>) ve önceki kaynağı (<c>learnedFrom</c>; yeni çiftte
    /// boş) taşır.</summary>
    [Fact]
    public async Task Evet_IBAN_ogretir_Disputed_kalkar_ikinci_kiside_Shared_ayni_kisinin_iki_satiri_yazmaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var first = await AddCustomerAsync(license);
        var second = await AddCustomerAsync(license);
        var group = $"G-{Guid.NewGuid():N}";
        var ig = await AddCustomerAsync(license, "instagram", c => c.GroupId = group);
        var tt = await AddCustomerAsync(license, "tiktok", c => c.GroupId = group);
        var shadowLearned = await AddCustomerAsync(license);
        var hash = NewHash();
        var personHash = NewHash();
        var shadowHash = NewHash();
        await AddIbanStateAsync(license, hash, disputed: true, lastTransferAt: now.AddDays(-3));
        var toFirst = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-6), shape: Iban(hash));
        var toSecond = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-5), shape: Iban(hash));
        var toIg = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-4), shape: Iban(personHash));
        var toTt = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), shape: Iban(personHash));
        var shadowSource = Guid.NewGuid();
        var shadowBond = await AddBondAsync(license, shadowLearned, shadowHash, IbanMemorySource.HumanApproval, shadowSource,
            now.AddDays(-20), now.AddDays(-20));
        var toShadow = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), shape: Iban(shadowHash));

        await ConfirmOkAsync(tenant.Client, toFirst.Id, ConfirmBody(first, 1));

        var firstEvent = (await EventsAsync(toFirst.Id)).Should().ContainSingle().Subject;
        var firstBond = (await BondsAsync(license, hash)).Should().ContainSingle().Subject;
        firstBond.Should().BeEquivalentTo(new
        {
            WpfCustomerId = first,
            LearnedFrom = IbanMemorySource.BankConfirm,
            SourceBankTransactionId = (Guid?)toFirst.Id,
            LastConfirmedAt = (DateTimeOffset?)toFirst.OccurredAt,
        });
        firstBond.CreatedAt.Should().BeCloseTo(firstEvent.CreatedAt, TimeSpan.FromSeconds(30), "çift onayla birlikte doğar");
        (await RowAsync(toFirst.Id)).IbanConfirmedAt.Should().Be(toFirst.OccurredAt, "karar işaretlenir");
        (await IbanStateAsync(license, hash)).Should().BeEquivalentTo(
            new { Disputed = false, Shared = false, LastTransferAt = toFirst.OccurredAt }, "Disputed kalkar, son havale ilerler");
        ConfirmDetailsOf(firstEvent).Should().BeEquivalentTo(new { MemoryId = (Guid?)firstBond.Id, LearnedFrom = (string?)null });

        await ConfirmOkAsync(tenant.Client, toSecond.Id, ConfirmBody(second, 1));

        (await BondsAsync(license, hash)).Select(m => (m.WpfCustomerId, m.LearnedFrom))
            .Should().BeEquivalentTo(new[] { (first, IbanMemorySource.BankConfirm), (second, IbanMemorySource.BankConfirm) });
        (await IbanStateAsync(license, hash)).Should().BeEquivalentTo(
            new { Disputed = false, Shared = true, LastTransferAt = toSecond.OccurredAt }, "ikinci kişiye onaylanan IBAN");

        await ConfirmOkAsync(tenant.Client, toIg.Id, ConfirmBody(ig, 1));
        await ConfirmOkAsync(tenant.Client, toTt.Id, ConfirmBody(tt, 1));

        (await BondsAsync(license, personHash)).Select(m => m.WpfCustomerId)
            .Should().BeEquivalentTo(new[] { ig, tt }, "satır başına çift");
        (await IbanStateAsync(license, personHash)).Should().BeEquivalentTo(
            new { Disputed = false, Shared = false, LastTransferAt = toTt.OccurredAt }, "aynı kişinin iki satırı Shared yazmaz");

        await ConfirmOkAsync(tenant.Client, toShadow.Id, ConfirmBody(shadowLearned, 1));

        (await BondsAsync(license, shadowHash)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Id = shadowBond,
            LearnedFrom = IbanMemorySource.BankConfirm,
            SourceBankTransactionId = (Guid?)shadowSource,
            CreatedAt = now.AddDays(-20),
            LastConfirmedAt = (DateTimeOffset?)toShadow.OccurredAt,
        }, "gölge çifti yükselir: öğreten havale ve doğuşu aynı, süre ileri");
        ConfirmDetailsOf((await EventsAsync(toShadow.Id)).Should().ContainSingle().Subject)
            .Should().BeEquivalentTo(new { MemoryId = (Guid?)shadowBond, LearnedFrom = "HumanApproval" });
    }

    /// <summary>Özeti geçerli IBAN'dan üretilmemiş hareket (KVKK Ö-7; tasarım §2.5, S3b planı Karar 2): "Evet" çift öğretmez, kararı
    /// işaretlemez ve IBAN durumuna dokunmaz: önceki <c>Disputed</c>, son havale ve jeton aynı. Olayın <c>memoryId</c>'si ve
    /// <c>learnedFrom</c>'u boş.</summary>
    [Fact]
    public async Task Gecersiz_ozetli_harekette_IBAN_durumuna_dokunulmaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var hash = NewHash();
        await AddIbanStateAsync(license, hash, disputed: true, lastTransferAt: now.AddDays(-3));
        var before = await IbanStateAsync(license, hash);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), shape: Iban(hash, valid: false));

        (await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1)))
            .Should().Be(new BankDecisionResultDto("approved", 2));

        (await BondsAsync(license, hash)).Should().BeEmpty("geçersiz özet öğretmez");
        (await RowAsync(tx.Id)).IbanConfirmedAt.Should().BeNull("öğretmeyen karar işaretlenmez");
        (await IbanStateAsync(license, hash)).Should().BeEquivalentTo(before, o => o.Excluding(s => s!.License),
            "Disputed yeni bir BankConfirm'e dek kalır; satır yazılmaz");
        ConfirmDetailsOf((await EventsAsync(tx.Id)).Should().ContainSingle().Subject)
            .Should().BeEquivalentTo(new { MemoryId = (Guid?)null, LearnedFrom = (string?)null });
    }

    /// <summary>Elle eşlenmiş <c>Unmatched</c> satır (değerlendirmeden önce yönetici kararı, dekontsuz; S3b planı Karar 2): "Evet" (öneri)
    /// ve "Başka müşteri" geçer (200, <c>Approved</c>, gerçek müşteri yeni) ve yöneticinin kararını ezer. Karar başka müşteri satırına
    /// verilirse (başka kişi ya da aynı kişinin öbür satırı: satır düzeyi, Karar 1) elle kararın izi kaldırma kuralıyla önce sarılır:
    /// öğrettiği çift imhasız silinir ve kişi sayımına girmez (başka kişide <c>Shared</c> yazılmaz), tazelediği çiftin süresi kalan
    /// doğrulamaya geri çekilir, kalanı olmayan çift imha kaydıyla silinir (yapanı ucun geçirdiği <c>destructionActor</c>). Aynı müşteri
    /// satırına verilirse ize dokunulmaz: çifti "Evet"in kuralı yükseltir.</summary>
    [Fact]
    public async Task Elle_eslenmis_Unmatched_satirda_Evet_ve_Baska_musteri_elle_karari_ezer_izi_sarilir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;

        // Başka kişi, elle kararın öğrettiği çift; "Evet" öneriyi onaylar.
        var manual = await AddCustomerAsync(license);
        var proposed = await AddCustomerAsync(license);
        var learnedHash = NewHash();
        var learnedAt = now.AddHours(-10);
        var learnedTx = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, learnedAt, shape: Iban(learnedHash),
            row: m => DecideManually(Proposed(m, proposed), manual, learnedAt));
        await AddBondAsync(license, manual, learnedHash, IbanMemorySource.ManualMatch, learnedTx.Id, learnedAt.AddMinutes(30),
            learnedAt);

        // Başka kişi, elle kararın tazelediği çift (öğreten havale daha eski bir karar); "Başka müşteri".
        var refreshedFor = await AddCustomerAsync(license);
        var refreshedProposal = await AddCustomerAsync(license);
        var chosenOther = await AddCustomerAsync(license);
        var refreshedHash = NewHash();
        var teachingAt = now.AddDays(-5);
        var teaching = await AddTransferAsync(license, PaymentMatchDecision.None, teachingAt, shape: Iban(refreshedHash),
            row: m => DecideManually(m, refreshedFor, teachingAt));
        var refreshingAt = now.AddHours(-9);
        var refreshing = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, refreshingAt, shape: Iban(refreshedHash),
            row: m => DecideManually(Proposed(m, refreshedProposal), refreshedFor, refreshingAt));
        var refreshedBond = await AddBondAsync(license, refreshedFor, refreshedHash, IbanMemorySource.ManualMatch, teaching.Id,
            teachingAt.AddMinutes(30), refreshingAt);

        // Aynı kişinin öbür satırı: IG'ye elle karar, TT'ye "Evet".
        var group = $"G-{Guid.NewGuid():N}";
        var ig = await AddCustomerAsync(license, "instagram", c => c.GroupId = group);
        var tt = await AddCustomerAsync(license, "tiktok", c => c.GroupId = group);
        var personHash = NewHash();
        var personAt = now.AddHours(-8);
        var personTx = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, personAt, shape: Iban(personHash),
            row: m => DecideManually(m, ig, personAt));
        await AddBondAsync(license, ig, personHash, IbanMemorySource.ManualMatch, personTx.Id, personAt.AddMinutes(30), personAt);

        // Aynı satır: ize dokunulmaz.
        var same = await AddCustomerAsync(license);
        var sameHash = NewHash();
        var sameAt = now.AddHours(-7);
        var sameTx = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, sameAt, shape: Iban(sameHash),
            row: m => DecideManually(m, same, sameAt));
        var sameBond = await AddBondAsync(license, same, sameHash, IbanMemorySource.ManualMatch, sameTx.Id, sameAt.AddMinutes(30),
            sameAt);

        // Tazelenen çiftin kalan doğrulaması yok: imha kaydıyla silinir.
        var orphanFor = await AddCustomerAsync(license);
        var orphanChosen = await AddCustomerAsync(license);
        var orphanHash = NewHash();
        var orphanAt = now.AddHours(-6);
        var orphanTx = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, orphanAt, shape: Iban(orphanHash),
            row: m => DecideManually(m, orphanFor, orphanAt));
        await AddBondAsync(license, orphanFor, orphanHash, IbanMemorySource.ManualMatch, Guid.NewGuid(), now.AddDays(-30), orphanAt);
        var destructionActor = $"actor-{Guid.NewGuid():N}";

        (await ConfirmOkAsync(tenant.Client, learnedTx.Id, ConfirmBody(proposed, 1)))
            .Should().Be(new BankDecisionResultDto("approved", 2), "Evet elle kararı ezer");
        (await ConfirmOkAsync(tenant.Client, refreshing.Id, ConfirmBody(chosenOther, 1)))
            .Should().Be(new BankDecisionResultDto("approved", 2), "Başka müşteri elle kararı ezer");
        (await ConfirmOkAsync(tenant.Client, personTx.Id, ConfirmBody(tt, 1)))
            .Should().Be(new BankDecisionResultDto("approved", 2), "aynı kişinin öbür satırına");
        (await ConfirmOkAsync(tenant.Client, sameTx.Id, ConfirmBody(same, 1)))
            .Should().Be(new BankDecisionResultDto("approved", 2), "aynı satıra");
        (await ConfirmDirectAsync(license, orphanTx.Id, new BankConfirmInput(orphanChosen, 1, Guid.NewGuid(), null, []),
                tenant.CustomerId, destructionActor))
            .Kind.Should().Be(BankDecisionReplyKind.Ok);

        foreach (var (why, tx, chosen) in new[]
                 {
                     ("öğretilen", learnedTx, proposed), ("tazelenen", refreshing, chosenOther), ("aynı kişi", personTx, tt),
                     ("aynı satır", sameTx, same), ("kalanı olmayan", orphanTx, orphanChosen),
                 })
        {
            var row = await RowAsync(tx.Id);
            (row.Decision, row.ActualWpfCustomerId).Should().Be((PaymentMatchDecision.Approved, (Guid?)chosen), why);
            row.PaymentId.Should().NotBeNull(why);
        }

        (await BondsAsync(license, learnedHash)).Select(m => (m.WpfCustomerId, m.LearnedFrom, m.SourceBankTransactionId))
            .Should().Equal(new[] { (proposed, IbanMemorySource.BankConfirm, (Guid?)learnedTx.Id) },
                "elle kararın öğrettiği çift silinir, onaylanan müşteriye BankConfirm çifti");
        (await IbanStateAsync(license, learnedHash))!.Shared.Should().BeFalse("silinen çift kişi sayımına girmez");

        var refreshedBonds = await BondsAsync(license, refreshedHash);
        refreshedBonds.Single(m => m.Id == refreshedBond).Should().BeEquivalentTo(new
        {
            WpfCustomerId = refreshedFor,
            LearnedFrom = IbanMemorySource.ManualMatch,
            SourceBankTransactionId = (Guid?)teaching.Id,
            LastConfirmedAt = (DateTimeOffset?)teachingAt,
        }, "tazelenen çiftin süresi kalan doğrulamaya geri çekilir");
        refreshedBonds.Where(m => m.Id != refreshedBond).Select(m => (m.WpfCustomerId, m.LearnedFrom))
            .Should().Equal(new[] { (chosenOther, IbanMemorySource.BankConfirm) });

        (await BondsAsync(license, personHash)).Select(m => (m.WpfCustomerId, m.LearnedFrom))
            .Should().Equal(new[] { (tt, IbanMemorySource.BankConfirm) }, "aynı kişinin öbür satırının çifti de sarılır (satır düzeyi)");
        (await IbanStateAsync(license, personHash))!.Shared.Should().BeFalse();

        (await BondsAsync(license, sameHash)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Id = sameBond,
            LearnedFrom = IbanMemorySource.BankConfirm,
            SourceBankTransactionId = (Guid?)sameTx.Id,
            LastConfirmedAt = (DateTimeOffset?)sameAt,
        }, "aynı satırda ize dokunulmaz, çift yükselir");
        ConfirmDetailsOf((await EventsAsync(sameTx.Id)).Should().ContainSingle().Subject)
            .Should().BeEquivalentTo(new { MemoryId = (Guid?)sameBond, LearnedFrom = "ManualMatch" });

        (await BondsAsync(license, orphanHash)).Select(m => m.WpfCustomerId)
            .Should().Equal(new[] { orphanChosen }, "kalan doğrulaması olmayan tazelenmiş çift silinir");
        (await DestructionsAsync(license)).Select(d => (d.Target, d.Action, d.RowCount, d.Trigger, d.Actor))
            .Should().Equal(new[]
            {
                ("CustomerIbanMemories", DataDestruction.Actions.Deleted, 1, DataDestruction.Triggers.Retention, destructionActor),
            }, "yalnız kalan doğrulaması olmayan çiftin silinmesi imha kaydı yazar");
    }

    /// <summary>Olayın türü ve <c>reeval</c>'ı (tasarım §2.6, §11.4; S3b planı Karar 26): öneri onaylanınca <c>proposal</c>, öneri
    /// varken başka müşteri <c>other-customer</c>, önerisiz soruda adaylardan biri <c>candidate</c>, öbürü (eşleşmeyen satırda seçici)
    /// <c>manual</c>; kanıtı <c>;reeval</c> ekli (IBAN hafızası değişince üretilmiş) öneride <c>reeval</c> doğru. Önerisiz satırda kanıt
    /// ekli olsa da (sonuçsuz ya da yalnız aday üreten yeniden değerlendirme) yanlış: §11.4 yalnız sonradan üretilmiş öneriye verilen
    /// kararları ayrı sayar. <c>DetailsJson</c> Karar 26'nın anahtarlarını taşır; ham açıklama, kullanıcı adı, IBAN özeti ve maskeli
    /// IBAN yazılmaz.</summary>
    [Theory]
    [InlineData("proposal")]
    [InlineData("other-customer")]
    [InlineData("candidate")]
    [InlineData("manual")]
    [InlineData("reeval")]
    [InlineData("candidate-reeval")]
    [InlineData("manual-reeval")]
    public async Task Olay_turu_ve_reeval(string kind)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var proposed = await AddCustomerAsync(license);
        var other = await AddCustomerAsync(license);
        var hash = NewHash();
        if (kind is "candidate" or "candidate-reeval")
        {
            await AddBondAsync(license, proposed, hash, IbanMemorySource.ManualMatch, null, now.AddDays(-4), now.AddDays(-4));
            await AddBondAsync(license, other, hash, IbanMemorySource.ManualMatch, null, now.AddDays(-3), now.AddDays(-3));
        }
        const string reeval = PaymentMatcher.ReevaluationEvidenceSuffix;
        (PaymentMatchDecision Decision, Action<PaymentMatch> Row, Guid Chosen, string Kind, bool Reeval) setup = kind switch
        {
            "proposal" => (PaymentMatchDecision.Awaiting, m => Propose(m, proposed), proposed, "proposal", false),
            "reeval" => (PaymentMatchDecision.Awaiting, m =>
            {
                Propose(m, proposed);
                m.Evidence += reeval;
            }, proposed, "proposal", true),
            "other-customer" => (PaymentMatchDecision.Awaiting, m => Propose(m, proposed), other, "other-customer", false),
            "candidate" => (PaymentMatchDecision.Awaiting, m => m.Evidence = "iban-memory-shared:2", other, "candidate", false),
            // Yalnız aday üreten yeniden değerlendirmenin sorusu: öneri yok, kanıt ekli.
            "candidate-reeval" => (PaymentMatchDecision.Awaiting, m => m.Evidence = "iban-memory-shared:2" + reeval, other,
                "candidate", false),
            // Sonuçsuz yeniden değerlendirmenin eşleşmeyen satırı (yalnız kanıt yazılır): öneri yok, kanıt ekli.
            "manual-reeval" => (PaymentMatchDecision.Unmatched, m => m.Evidence = "no-signal" + reeval, other, "manual", false),
            _ => (PaymentMatchDecision.Unmatched, m => m.Evidence = "no-signal", other, "manual", false),
        };
        var (decision, shapeRow, chosen, expectedKind, expectedReeval) = setup;
        var tx = await AddTransferAsync(license, decision, now.AddHours(-1), shape: Iban(hash), row: shapeRow);

        (await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(chosen, 1)))
            .Should().Be(new BankDecisionResultDto("approved", 2), kind);

        var confirmed = (await EventsAsync(tx.Id)).Should().ContainSingle(kind).Subject;
        var details = ConfirmDetailsOf(confirmed);
        (details.Kind, details.Reeval).Should().Be((expectedKind, expectedReeval), kind);
        var username = await WithDbAsync(db => db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.Id == chosen).Select(c => c.Username).SingleAsync());
        foreach (var leaked in new[] { tx.Description!, username, hash, tx.CounterpartyIbanMasked! })
            confirmed.DetailsJson.Should().NotContain(leaked, kind);
    }

    /// <summary>Commit sonrası (tasarım §4.1; S3b planı Görev 8, Karar 5): banka satırının <c>PaymentApproved</c> etiketi shopper'ın
    /// telefonuyla, shopper'sız satırda onaylanan asıl kaydın telefonuyla (<c>TryApplyAndSaveByWpfCustomersAsync</c>, hex). Shopper
    /// push'u (S3c) ve gölge bağdaştırma işi yok. Aynı <c>requestId</c>'nin tekrarı (200, ilk yanıt) commit sonrası etkileri koşmaz:
    /// silinen etiket geri gelmez, aynı özetin sonradan doğan eşleşmeyen satırı soruya dönmez.</summary>
    [Fact]
    public async Task Commit_sonrasi_etiket_telefonla_ya_da_musteri_hexiyle_push_ve_is_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var label = await AddLabelRuleAsync(license, WaLabelEvent.PaymentApproved);
        var withShopper = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, withShopper);
        var shopperPhone = await WithDbAsync(db => db.Shoppers.AsNoTracking()
            .Where(s => s.Id == shopper).Select(s => s.Phone).SingleAsync());
        var shopperConversation = await AddConversationAsync(license, shopperPhone);
        var customerPhone = TestPhone.NewE164();
        var withoutShopper = await AddCustomerAsync(license, shape: c => c.Phone = customerPhone);
        var customerConversation = await AddConversationAsync(license, customerPhone);
        var hash = NewHash();
        var viaShopper = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), shape: Iban(hash));
        var viaCustomer = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        var shopperRequest = Guid.NewGuid();
        var customerRequest = Guid.NewGuid();

        var firstReply = await ConfirmOkAsync(tenant.Client, viaShopper.Id, ConfirmBody(withShopper, 1, shopperRequest));
        var secondReply = await ConfirmOkAsync(tenant.Client, viaCustomer.Id, ConfirmBody(withoutShopper, 1, customerRequest));

        var shopperPayment = (await BankPaymentsAsync(viaShopper.Id)).Should().ContainSingle().Subject;
        var customerPayment = (await BankPaymentsAsync(viaCustomer.Id)).Should().ContainSingle().Subject;
        (shopperPayment.ShopperId, customerPayment.ShopperId).Should().Be(((Guid?)shopper, (Guid?)null), "ön koşul");
        (await LabelsAsync(shopperConversation)).Should().Equal(new[] { label }, "shopper'ın telefonuyla");
        (await LabelsAsync(customerConversation)).Should().Equal(new[] { label }, "shopper'sız: asıl kaydın telefonuyla");
        _factory.Push.SentToShoppers.Should().NotContain(n => n.ShopperIds.Contains(shopper)
            || (n.Data != null && n.Data.Values.Contains(shopperPayment.Id.ToString()))
            || (n.Data != null && n.Data.Values.Contains(customerPayment.Id.ToString())), "banka satırının push'u S3c'de");
        foreach (var payment in new[] { shopperPayment, customerPayment })
            ReconcileJobs(payment.Id).Should().Be(0, "gölge bağdaştırma işi zamanlanmaz (§4.1)");

        await RemoveLabelsAsync(shopperConversation, customerConversation);
        var late = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddMinutes(-30), shape: Iban(hash));
        var lateBefore = await RowAsync(late.Id);

        (await ConfirmOkAsync(tenant.Client, viaShopper.Id, ConfirmBody(withShopper, 1, shopperRequest)))
            .Should().Be(firstReply, "yinelenen istek ilk yanıtı alır");
        (await ConfirmOkAsync(tenant.Client, viaCustomer.Id, ConfirmBody(withoutShopper, 1, customerRequest)))
            .Should().Be(secondReply, "yinelenen istek ilk yanıtı alır");

        (await LabelsAsync(shopperConversation)).Should().BeEmpty("tekrar etiket koşmaz");
        (await LabelsAsync(customerConversation)).Should().BeEmpty("tekrar etiket koşmaz");
        (await RowAsync(late.Id)).Should().BeEquivalentTo(lateBefore, o => o.Excluding(m => m.BankTransaction),
            "tekrar yeniden değerlendirme koşmaz");
        (await EventsAsync(late.Id)).Should().BeEmpty();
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
    /// satırı, <paramref name="shape"/> hareketi (ör. karşı IBAN, <see cref="Iban"/>) biçimler.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, PaymentMatchDecision decision, DateTimeOffset occurredAt,
        decimal amount = 100m, Action<PaymentMatch>? row = null, Action<BankTransaction>? shape = null)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = $"EFT {NewLetters(6)}", TransactionCode = "FT", FetchedAt = occurredAt,
        };
        shape?.Invoke(tx);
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

    /// <summary><see cref="Propose"/>, satırı döner (biçimleyicileri zincirlemek için).</summary>
    private static PaymentMatch Proposed(PaymentMatch m, Guid customer)
    {
        Propose(m, customer);
        return m;
    }

    /// <summary>Değerlendirmeden önce verilmiş yönetici elle kararı (dekontsuz; S3b planı Karar 2): gerçek müşteri, karar anı ve
    /// IBAN doğrulama işareti (havalenin işlem anı); durum öneriye göre (elle eşlemenin kuralı).</summary>
    private static PaymentMatch DecideManually(PaymentMatch m, Guid customer, DateTimeOffset occurredAt)
    {
        m.ActualWpfCustomerId = customer;
        m.DecidedAt = occurredAt.AddMinutes(20);
        m.IbanConfirmedAt = occurredAt;
        m.Status = m.ProposedWpfCustomerId is null ? PaymentMatchStatus.ManualOnly
            : m.ProposedWpfCustomerId == customer ? PaymentMatchStatus.ConfirmedByHuman : PaymentMatchStatus.Contradicted;
        return m;
    }

    /// <summary>Üretilmiş IBAN özeti (64 hex).</summary>
    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Hareketin karşı IBAN'ı: özet ve maskeli biçim (üretilir); <paramref name="valid"/> yanlışsa özet KVKK Ö-7 kesmesinden
    /// önceki biçimdir (öğretmez).</summary>
    private static Action<BankTransaction> Iban(string hash, bool valid = true) => t =>
    {
        t.CounterpartyIbanHash = hash;
        t.CounterpartyIbanHashValid = valid;
        t.CounterpartyIbanMasked = $"TR{Random.Shared.Next(10, 99)} **** **** **** {Random.Shared.Next(1000, 9999)}";
    };

    /// <summary>IBAN bağı (kaydeder); Id'si döner.</summary>
    private async Task<Guid> AddBondAsync(Guid license, Guid customer, string hash, IbanMemorySource source, Guid? sourceTx,
        DateTimeOffset createdAt, DateTimeOffset? lastConfirmedAt)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = id, LicenseId = license, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..", LearnedFrom = source,
                SourceBankTransactionId = sourceTx, CreatedAt = createdAt, LastConfirmedAt = lastConfirmedAt,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>IBAN durumu (kaydeder), jetonu bir gün önce.</summary>
    private Task AddIbanStateAsync(Guid license, string hash, bool disputed, DateTimeOffset lastTransferAt, bool shared = false) =>
        WithDbAsync(async db =>
        {
            db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = license, IbanHash = hash, Disputed = disputed, Shared = shared,
                LastTransferAt = lastTransferAt, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            });
            await db.SaveChangesAsync();
        });

    private Task<BankIbanState?> IbanStateAsync(Guid license, string hash) =>
        WithDbAsync(db => db.BankIbanStates.AsNoTracking().SingleOrDefaultAsync(s => s.LicenseId == license && s.IbanHash == hash));

    private Task<List<CustomerIbanMemory>> BondsAsync(Guid license, string hash) =>
        WithDbAsync(db => db.CustomerIbanMemories.AsNoTracking()
            .Where(m => m.LicenseId == license && m.IbanHash == hash).ToListAsync());

    private Task<List<PaymentExpectationAllocation>> AllocationsAsync(Guid paymentId) =>
        WithDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking().Where(a => a.PaymentId == paymentId).ToListAsync());

    /// <summary>Ödemenin kargo adımları, donmuş siparişleriyle.</summary>
    private Task<List<PaymentShipmentStep>> StepsAsync(Guid paymentId) =>
        WithDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Include(s => s.Orders)
            .Where(s => s.PaymentId == paymentId).ToListAsync());

    /// <summary>Kayıtların jetonları, verilen sırayla.</summary>
    private async Task<List<int>> VersionsAsync(params Guid[] records)
    {
        var versions = await WithDbAsync(db => db.PaymentRequestRecords.AsNoTracking()
            .Where(r => records.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Version));
        return records.Select(id => versions[id]).ToList();
    }

    private Task<List<DataDestructionRecord>> DestructionsAsync(Guid license) =>
        WithDbAsync(db => db.DataDestructionRecords.AsNoTracking().Where(d => d.LicenseId == license).ToListAsync());

    /// <summary>Lisansa bir etiket ve olayın kuralı (kaydeder); etiketin Id'si döner.</summary>
    private async Task<Guid> AddLabelRuleAsync(Guid license, WaLabelEvent eventKey)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await WithDbAsync(async db =>
        {
            db.WaLabels.Add(new WaLabel
            {
                Id = id, LicenseId = license, Name = $"etiket-{NewLetters(6)}", Color = WaLabelColors.Palette[0], CreatedAt = now,
            });
            db.WaLabelRules.Add(new WaLabelRule
            {
                Id = Guid.NewGuid(), LicenseId = license, EventKey = eventKey, WaLabelId = id, CreatedAt = now,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Telefonun WhatsApp sohbeti (kaydeder); Id'si döner.</summary>
    private async Task<Guid> AddConversationAsync(Guid license, string phone)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.WaConversations.Add(new WaConversation
            {
                Id = id, LicenseId = license, CustomerPhone = LabelRuleApplier.ToConversationPhone(phone)!,
                PhoneNumberId = "PNID_1", Status = "open", CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private Task<List<Guid>> LabelsAsync(Guid conversation) =>
        WithDbAsync(db => db.WaConversationLabels.AsNoTracking()
            .Where(x => x.ConversationId == conversation).Select(x => x.WaLabelId).ToListAsync());

    private Task RemoveLabelsAsync(params Guid[] conversations) =>
        WithDbAsync(async db =>
        {
            db.WaConversationLabels.RemoveRange(
                await db.WaConversationLabels.Where(x => conversations.Contains(x.ConversationId)).ToListAsync());
            await db.SaveChangesAsync();
        });

    /// <summary>Ödeme için zamanlanmış ya da kuyruğa atılmış gölge bağdaştırma işi sayısı.</summary>
    private int ReconcileJobs(Guid paymentId)
    {
        var monitoring = _factory.Services.GetRequiredService<JobStorage>().GetMonitoringApi();
        bool ForPayment(Hangfire.Common.Job? job) =>
            job is not null && job.Type == typeof(PaymentMatchReconcileJob) && job.Args.Contains((object)paymentId);
        return monitoring.ScheduledJobs(0, 1000).Count(j => ForPayment(j.Value.Job))
               + monitoring.EnqueuedJobs("default", 0, 1000).Count(j => ForPayment(j.Value.Job));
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

    /// <summary>Siparişi biçimler (kaydeder): istekten sonraki iptal ya da fiyat düzeltmesi.</summary>
    private Task ShapeOrderAsync(Guid order, Action<Order> shape) =>
        WithDbAsync(async db =>
        {
            shape(await db.Orders.SingleAsync(o => o.Id == order));
            await db.SaveChangesAsync();
        });

    /// <summary>Yayının kira kapsamı (<c>session:</c> + "N" hex).</summary>
    private static string SessionScope(Guid stream) => $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";

    /// <summary>Teslim edilmiş kira (kaydeder): kişi tek kayıt, istekte kargo kapalı, istenen Σ fiyat, istekteki fiyatlar
    /// siparişlerin bugünkü fiyatı (değişmemiş küme); sürüm 1.</summary>
    private Task<Guid> AddLeaseAsync(Guid license, Guid customer, Guid stream, IReadOnlyList<Guid> orders, DateTimeOffset at) =>
        AddRecordAsync(license, customer, SessionScope(stream), orders, at);

    /// <summary>Kira kaydı (kaydeder): sahip <paramref name="owner"/>, üyeler verilmezse yalnız sahip; istekte kargo kapalı, istenen
    /// Σ fiyat, istekteki fiyatlar siparişlerin bugünkü fiyatı (değişmemiş küme); sürüm 1, hâl <paramref name="state"/>.</summary>
    private async Task<Guid> AddRecordAsync(Guid license, Guid owner, string scope, IReadOnlyList<Guid> orders, DateTimeOffset at,
        PaymentRequestState state = PaymentRequestState.Delivered, IReadOnlyList<Guid>? members = null)
    {
        var id = Guid.NewGuid();
        var hex = owner.ToString("N");
        var personKey = PaymentPersonKey.ForCanonical(owner, null);
        await WithDbAsync(async db =>
        {
            var prices = await db.Orders.Where(o => orders.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Price);
            var total = prices.Values.Sum();
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = state, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at,
                Version = 1, ProductTotal = total, TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m,
                FullyFromBalance = false, RecipientPaysAtRequest = false,
                LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration, FinishedAt = at.AddMinutes(1),
                Members = (members ?? [owner])
                    .Select(m => new PaymentRequestMember { LicenseId = license, WpfCustomerId = m.ToString("N"), ScopeKey = scope })
                    .ToList(),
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

    /// <summary><c>Confirmed</c> olayının <c>DetailsJson</c>'ından karar ve revizyon (anahtarlar <see cref="ConfirmDetailsOf"/>'ta
    /// sabitlenir).</summary>
    private static (string? Decision, int Revision) DecisionDetails(BankDecisionEvent e)
    {
        var details = ConfirmDetailsOf(e);
        return (details.Decision, details.Revision);
    }

    /// <summary><c>Confirmed</c> olayının <c>DetailsJson</c>'ı (S3b planı Karar 26): anahtarlar telin sırasıyla sabit; karar, revizyon,
    /// tür, <c>reeval</c>, çift ve önceki kaynağı, seçilen kayıtlar (Id, okunan sürüm, tahsis edilen tutar) ve havalenin tutarı.</summary>
    private static ConfirmEventDetails ConfirmDetailsOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal(
            "decision", "decisionRevision", "kind", "reeval", "memoryId", "learnedFrom", "expectations", "amount");
        static Guid? GuidOrNull(JsonElement x) => x.ValueKind == JsonValueKind.Null ? null : x.GetGuid();
        return new ConfirmEventDetails(
            root.GetProperty("decision").GetString(),
            root.GetProperty("decisionRevision").GetInt32(),
            root.GetProperty("kind").GetString(),
            root.GetProperty("reeval").GetBoolean(),
            GuidOrNull(root.GetProperty("memoryId")),
            root.GetProperty("learnedFrom").GetString(),
            root.GetProperty("expectations").EnumerateArray()
                .Select(x => (x.GetProperty("id").GetGuid(), x.GetProperty("version").GetInt32(), x.GetProperty("amount").GetDecimal()))
                .ToList(),
            root.GetProperty("amount").GetDecimal());
    }

    private sealed record ConfirmEventDetails(
        string? Decision,
        int Revision,
        string? Kind,
        bool Reeval,
        Guid? MemoryId,
        string? LearnedFrom,
        IReadOnlyList<(Guid Id, int Version, decimal Amount)> Expectations,
        decimal Amount);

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

    /// <summary>Karar servisinin "Evet"i, uç olmadan, kendi kapsamında (sahip, panel); imha kaydının yapanı verilmezse
    /// <see cref="DataDestruction.AdminActor"/>.</summary>
    private async Task<BankDecisionReply> ConfirmDirectAsync(Guid license, Guid txId, BankConfirmInput input,
        Guid tenantCustomerId, string destructionActor = DataDestruction.AdminActor)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ConfirmAsync(license, txId, input,
            new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), tenantCustomerId,
            destructionActor, CancellationToken.None);
    }
}
