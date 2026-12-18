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
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Geri alma ve bağ kaldırma, hareket duruyorken (<c>POST /api/panel/bank-transfers/{id}/revert</c>; banka havalesi spec'i
/// 2026-10-10 §2.7, §6, §10, §11.2, §11.3; S3b planı Görev 12, Karar 13, 14, 16), InMemory: uç üç hâlde de açık, gerekçe kebab,
/// gövde ve stok personeli; banka satırı <c>Rejected</c> (tek sabit metin, <c>WrongCustomer</c>'da <c>ShopperId</c> boşalır), "Evet"
/// dekontu <c>Pending</c> (hareketten ayrılır, onay alanları boşalır), "Aynı ödeme" dekontu <c>Pending</c>; karar satırı decline
/// kuralıyla <c>Unmatched</c>; IBAN (öğretilen silinir, tazelenen geri çekilir, <c>Disputed</c>, <c>Shared</c> ve
/// <c>LearnedFrom</c> kalır); tahsisler <c>ReversedAt</c> ve kapsam jetonları; kargo adımları <c>Reverting</c> ve yanıtın kargo
/// alanları; bağ kaldırma (dekont gap'e, onayı kalır, <c>Disputed</c> yok; üç <c>ClosedByReceipt</c> yolunda); commit sonrası
/// <c>PaymentRejected</c> etiketi ve <c>Reverting</c> adımların koşucu tetiği (S3d planı Görev 8, Karar 7); personelin 48 saat
/// penceresi; aynı <c>requestId</c>; geri almadan sonra başka müşteriye n+1;
/// silinmiş müşterinin banka onayı. Hareketi silinmiş onay (S3b planı Görev 13, Karar 15; tasarım §11.2, §13): hareketi üretimin
/// silme yolları (saklama işi, hesap reddi, "Kaldır ve sil"; işlerin kodu değişmez, test yalnız senaryoyu kurar) siler, geri alma
/// ödeme yolundan; öğretilen ve olayın <c>memoryId</c>'sindeki çift, kaybeden ve aynı <c>requestId</c>, <c>ClosedByReceipt</c> 404.
/// Onaylar gerçek uçlardan ("Evet", dekont onayı, onay işi) kurulur, yalnız S3b'nin yazmadığı
/// alanlar (otomatik onay, verilmiş kargo kararı, KVKK silmesinin izi) tohumlanır. Yarışları
/// <see cref="PanelBankTransferRevertConcurrencyTests"/> (SQL Server) sınar. Tohumlar üretilir (kimlik, kullanıcı adı, telefon, özet);
/// "enabled" hâlini sınayan her test önce kapının gerçek hâlini iddia eder.
/// </summary>
public sealed class BankRevertTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers";
    private const string WpfUserAgent = "OrderDeck-WPF/0.9.14";
    private const string Platform = "instagram";

    private readonly BankTransfersApiFactory _factory;

    public BankRevertTests(BankTransfersApiFactory factory) => _factory = factory;

    /// <summary>Uç üç hâlde de açık (tasarım §2.7: verilmiş kararı düzelten uçlar; Karar 13): onaylar <c>enabled</c>'da verilir, sonra
    /// lisans <c>stopped</c> (bağlantı durdurulmuş) ya da <c>off</c> (bayrak kapalı) olur; geri alma yine 200. Gerekçe telde kebab
    /// (büyük-küçük harf ve kenar boşluğu önemsenmez), olayın <c>ReasonCode</c>'u enum adı. Gövde hataları 400: gerekçe yok, boş ya da
    /// kümede değil (enum adı, alt çizgi, dismiss gerekçesi) <c>invalid-reason</c>; <c>requestId</c> yok ya da boş, hareket varken
    /// <c>decisionRevision</c> yok <c>invalid-request</c>. Stok personeli 403. Karar katmanına girmemiş (<c>None</c>), soru
    /// (<c>Awaiting</c>) ve eşleşmeyen satır revizyon tutsa da 409 <c>stale</c> (prod'daki bütün satırlar <c>None</c>: uç verisiz).
    /// Başka kiracının hareketi, bilinmeyen hareket ve banka lisansı olmayan kiracı 404. Reddedilen istek hiçbir şey yazmaz.</summary>
    [Theory]
    [InlineData("enabled")]
    [InlineData("stopped")]
    [InlineData("off")]
    public async Task Geri_alma_uc_halde_acik_gerekce_kebab_stok_personeli_403(string hal)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul: onaylar enabled'da verilir");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var reasons = new (string Wire, BankRevertReason Code)[]
        {
            ("wrong-customer", BankRevertReason.WrongCustomer),
            (" Not-Customer-Payment ", BankRevertReason.NotCustomerPayment),
            ("bank-returned", BankRevertReason.BankReturned),
            ("data-subject-objection", BankRevertReason.DataSubjectObjection),
            ("OTHER", BankRevertReason.Other),
        };
        var approved = new List<BankTransaction>();
        for (var i = 0; i <= reasons.Length; i++)
        {
            var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-10 + i),
                row: m => Propose(m, customer));
            await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));
            approved.Add(tx);
        }
        var shadow = await AddTransferAsync(license, PaymentMatchDecision.None, now.AddHours(-3));
        var question = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        var unmatched = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-1));
        var expected = await SetStateAsync(license, hal);
        (await GateAsync(license)).Should().Be(expected, "ön koşul: {0}", hal);

        var probe = approved[^1];
        var probeBefore = await RowAsync(probe.Id);
        foreach (var (why, body, title) in new (string, object, string)[]
                 {
                     ("gerekçe yok", new { decisionRevision = 2, requestId = Guid.NewGuid() }, "invalid-reason"),
                     ("boş gerekçe", new { reason = "", decisionRevision = 2, requestId = Guid.NewGuid() }, "invalid-reason"),
                     ("enum adı", new { reason = "WrongCustomer", decisionRevision = 2, requestId = Guid.NewGuid() },
                         "invalid-reason"),
                     ("alt çizgi", new { reason = "wrong_customer", decisionRevision = 2, requestId = Guid.NewGuid() },
                         "invalid-reason"),
                     ("dismiss gerekçesi", new { reason = "own-transfer", decisionRevision = 2, requestId = Guid.NewGuid() },
                         "invalid-reason"),
                     ("requestId yok", new { reason = "other", decisionRevision = 2 }, "invalid-request"),
                     ("boş requestId", new { reason = "other", decisionRevision = 2, requestId = Guid.Empty }, "invalid-request"),
                     ("hareket varken decisionRevision yok", new { reason = "other", requestId = Guid.NewGuid() },
                         "invalid-request"),
                 })
        {
            var resp = await RevertRawAsync(tenant.Client, probe.Id, body);
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{hal}: {why}");
            (await TitleAsync(resp)).Should().Be(title, $"{hal}: {why}");
        }
        var stock = await OperatorClientAsync(tenant.Client, OperatorRoles.Stock);
        var denied = await RevertRawAsync(stock.Client, probe.Id, RevertBody("other", 2));
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden, hal);
        (await TitleAsync(denied)).Should().Be("stock-staff-forbidden", hal);
        (await RowAsync(probe.Id)).Should().BeEquivalentTo(probeBefore, o => o.Excluding(m => m.BankTransaction),
            "reddedilen istek yazmaz");
        (await EventsAsync(probe.Id)).Select(e => e.Action).Should().Equal(BankDecisionActions.Confirmed);
        (await BankPaymentsAsync(probe.Id)).Should().ContainSingle().Which.Status.Should().Be(PaymentStatus.Approved);

        foreach (var (tx, revision, why) in new[] { (shadow, 1, "None"), (question, 1, "Awaiting"), (unmatched, 1, "Unmatched") })
        {
            var before = await RowAsync(tx.Id);
            await ExpectRevertProblemAsync(tenant.Client, tx.Id, RevertBody("other", revision), HttpStatusCode.Conflict, "stale",
                $"{hal}: {why}");
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), why);
            (await EventsAsync(tx.Id)).Should().BeEmpty(why);
        }

        for (var i = 0; i < reasons.Length; i++)
        {
            var tx = approved[i];
            (await RevertOkAsync(tenant.Client, tx.Id, RevertBody(reasons[i].Wire, 2)))
                .Should().Be(new BankRevertResultDto("unmatched", 3, "rejected", false, false, false), $"{hal}: {reasons[i].Wire}");
            (await RowAsync(tx.Id)).Decision.Should().Be(PaymentMatchDecision.Unmatched);
            var reverted = (await EventsAsync(tx.Id)).Last();
            (reverted.Action, reverted.ReasonCode).Should().Be((BankDecisionActions.Reverted, reasons[i].Code.ToString()),
                "olayın gerekçesi enum adı");
        }

        var stranger = await TenantAsync();
        var strangerLicense = await AddLicenseAsync(stranger.CustomerId);
        var strangerCustomer = await AddCustomerAsync(strangerLicense);
        var strangerTx = await AddTransferAsync(strangerLicense, PaymentMatchDecision.Awaiting, now.AddHours(-1),
            row: m => Propose(m, strangerCustomer));
        await ConfirmOkAsync(stranger.Client, strangerTx.Id, ConfirmBody(strangerCustomer, 1));
        var bankless = await TenantAsync();
        await AddLicenseAsync(bankless.CustomerId, bank: false);
        foreach (var (why, client, txId) in new[]
                 {
                     ("başka kiracının hareketi", tenant.Client, strangerTx.Id),
                     ("bilinmeyen hareket", tenant.Client, Guid.NewGuid()),
                     ("banka lisansı olmayan kiracı", bankless.Client, strangerTx.Id),
                 })
            (await RevertRawAsync(client, txId, RevertBody("other", 2))).StatusCode.Should().Be(HttpStatusCode.NotFound, why);
        (await RowAsync(strangerTx.Id)).Decision.Should().Be(PaymentMatchDecision.Approved, "404 yazmaz");
    }

    /// <summary>Banka satırı (tasarım §11.2, §10; Karar 13): <c>Rejected</c>, ret anı geri almanın anı, ret eden kiracı, tek sabit metin
    /// ("Ödeme doğrulanamadı"; gerekçe olayda). <c>WrongCustomer</c>'da <c>ShopperId</c> boşalır (satır o shopper'ın uygulamasından
    /// kaybolur), <c>WpfCustomerId</c> kalır; öbür gerekçelerde <c>ShopperId</c> de kalır. Onayın alanları, hareket bağı ve
    /// <c>ReferansNo</c> değişmez (n sayımı ve Onaylananlar'dan düşme onlardan). Olay <c>Reverted</c>: aktör, yüzey, hareket, ödeme,
    /// ödemenin müşterisi, istek kimliği ve gerekçe; <c>DetailsJson</c> anahtarları planın sırasıyla. Yanıt 200
    /// <c>{decision, decisionRevision, paymentStatus, shipmentDecisionKept, shipped}</c>.</summary>
    [Fact]
    public async Task Banka_satiri_Rejected_sabit_metin_WrongCustomerda_ShopperId_bosalir_WpfCustomerId_kalir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var wrong = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), 480m,
            row: m => Propose(m, customer));
        var returned = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), 250m,
            row: m => Propose(m, customer));
        await ConfirmOkAsync(tenant.Client, wrong.Id, ConfirmBody(customer, 1));
        await ConfirmOkAsync(tenant.Client, returned.Id, ConfirmBody(customer, 1));
        var wrongBefore = (await BankPaymentsAsync(wrong.Id)).Should().ContainSingle().Subject;
        var returnedBefore = (await BankPaymentsAsync(returned.Id)).Should().ContainSingle().Subject;
        (wrongBefore.ShopperId, returnedBefore.ShopperId).Should().Be(((Guid?)shopper, (Guid?)shopper), "ön koşul");
        var stepId = (await StepsAsync(wrongBefore.Id)).Should().ContainSingle().Subject.Id;
        var requestId = Guid.NewGuid();

        (await RevertOkAsync(tenant.Client, wrong.Id, RevertBody("wrong-customer", 2, requestId), WpfUserAgent))
            .Should().Be(new BankRevertResultDto("unmatched", 3, "rejected", false, false, false));
        (await RevertOkAsync(tenant.Client, returned.Id, RevertBody("bank-returned", 2)))
            .Should().Be(new BankRevertResultDto("unmatched", 3, "rejected", false, false, false));

        var reverted = (await EventsAsync(wrong.Id)).Should().HaveCount(2).And.Subject.Last();
        var wrongAfter = await PaymentAsync(wrongBefore.Id);
        wrongAfter.Should().BeEquivalentTo(wrongBefore, o => o
            .Excluding(p => p.Status).Excluding(p => p.RejectedAt).Excluding(p => p.RejectedByCustomerId)
            .Excluding(p => p.RejectReason).Excluding(p => p.ShopperId).Excluding(p => p.UpdatedAt).Excluding(p => p.License),
            "onayın alanları, hareket bağı, ReferansNo ve müşteri kalır");
        wrongAfter.Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Rejected,
            RejectedAt = (DateTimeOffset?)reverted.CreatedAt,
            RejectedByCustomerId = (Guid?)tenant.CustomerId,
            RejectReason = BankPaymentTexts.RevertRejectReason,
            ShopperId = (Guid?)null,
            WpfCustomerId = (Guid?)customer,
        }, "WrongCustomer: satır shopper'dan kaybolur, müşterisi kalır");
        wrongAfter.UpdatedAt.Should().BeOnOrAfter(reverted.CreatedAt,
            "güncelleme anı kayıt anında damgalanır (WPF'in ters senkron imleci; B2), ret anı kararın anı");
        var returnedAfter = await PaymentAsync(returnedBefore.Id);
        (returnedAfter.Status, returnedAfter.RejectReason, returnedAfter.ShopperId, returnedAfter.WpfCustomerId).Should().Be(
            (PaymentStatus.Rejected, BankPaymentTexts.RevertRejectReason, (Guid?)shopper, (Guid?)customer),
            "öbür gerekçelerde shopper satırı tek sabit metinle reddedilmiş görür");

        reverted.Should().BeEquivalentTo(new
        {
            LicenseId = license,
            TxId = (Guid?)wrong.Id,
            Action = BankDecisionActions.Reverted,
            ActorKind = BankDecisionActorKind.Owner,
            OperatorId = (Guid?)null,
            Surface = BankDecisionSurface.Wpf,
            PaymentId = (Guid?)wrongBefore.Id,
            RelatedPaymentId = (Guid?)null,
            WpfCustomerId = (Guid?)customer,
            RequestId = (Guid?)requestId,
            ReasonCode = nameof(BankRevertReason.WrongCustomer),
            WouldAutoApprove = (bool?)null,
            ExpectationId = (Guid?)null,
        });
        RevertDetailsOf(reverted).Should().BeEquivalentTo(new RevertEventDetails("unmatched", 3, "rejected", "revert", [],
            [stepId], [], false, false, false));
        foreach (var leaked in new[] { wrong.Description!, BankPaymentTexts.RevertRejectReason })
            reverted.DetailsJson.Should().NotContain(leaked, "olay ham açıklama ve ret metni taşımaz");
    }

    /// <summary>"Evet"le onaylanmış dekont (tasarım §11.2, Karar 13; Görev 9'un "Bu dekontu onayla"sı): <c>Rejected</c> olmaz,
    /// <c>Pending</c>'e döner; hareketten ayrılır (<c>BankTransactionId</c> boş) ve onay alanları boşalır (<c>ApprovedAt</c>,
    /// onaylayan kiracı ve personel, <c>ApprovalSource</c>); ret alanları boş kalır; müşterisi ve shopper'ı (dekontu yükleyen)
    /// değişmez. Bekleyen dekont gap'e girmez. Yanıtın ve olayın ödeme hâli <c>pending</c>.</summary>
    [Fact]
    public async Task Evetle_onaylanan_dekont_Pending_harekete_baglanmaz_onay_alanlari_bosalir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), row: m => Propose(m, customer));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-3), customer: customer, shopper: shopper);
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        await ConfirmOkAsync(staff.Client, tx.Id, ConfirmBody(customer, 1, receipt: receipt.Id, receiptStatus: "pending"));
        var approved = await PaymentAsync(receipt.Id);
        (approved.Status, approved.ApprovalSource, approved.BankTransactionId, approved.ApprovedByOperatorId).Should().Be(
            (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.BankHuman, (Guid?)tx.Id,
                (Guid?)staff.OperatorId), "ön koşul: dekont Evet'le onaylı");

        (await RevertOkAsync(tenant.Client, tx.Id, RevertBody("other", 2)))
            .Should().Be(new BankRevertResultDto("unmatched", 3, "pending", false, false, false));

        var reverted = (await EventsAsync(tx.Id)).Last();
        var receiptAfter = await PaymentAsync(receipt.Id);
        receiptAfter.Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Pending,
            BankTransactionId = (Guid?)null,
            ApprovedAt = (DateTimeOffset?)null,
            ApprovedByCustomerId = (Guid?)null,
            ApprovedByOperatorId = (Guid?)null,
            ApprovalSource = (PaymentApprovalSource?)null,
            RejectedAt = (DateTimeOffset?)null,
            RejectedByCustomerId = (Guid?)null,
            RejectReason = (string?)null,
            WpfCustomerId = (Guid?)customer,
            ShopperId = (Guid?)shopper,
            Source = PaymentSource.Receipt,
        }, "dekont incelemeye döner: hiç bakılmamış dekont reddedilmiş görünmez");
        receiptAfter.UpdatedAt.Should().BeOnOrAfter(reverted.CreatedAt, "güncelleme anı kayıt anında damgalanır (B2)");
        (await RowAsync(tx.Id)).PaymentId.Should().BeNull();
        (await WithDbAsync(db => db.PaymentMatchGaps.AsNoTracking().AnyAsync(g => g.PaymentId == receipt.Id)))
            .Should().BeFalse("bekleyen dekont gap'e girmez");
        (reverted.PaymentId, RevertDetailsOf(reverted).PaymentStatus).Should().Be(((Guid?)receipt.Id, "pending"));
    }

    /// <summary>"Aynı ödeme" dekontu (tasarım §11.2, §4.4; Karar 13): bu banka ödemesine "Aynı ödeme" ile kapatılmış dekont hâlâ o
    /// kapanışla reddedilmişse (sabit gerekçe, ret anı olayın anı) <c>Pending</c>'e döner, ret alanları boşalır, push gitmez. Olayı
    /// olmayan dekont (insanın reddettiği, metni aynı olsa da) ve başka banka ödemesine "Aynı ödeme" denmiş dekont kalır. Olay açılan
    /// dekontları taşır (<c>reopenedReceipts</c>).</summary>
    [Fact]
    public async Task Ayni_odeme_dekontu_Pending_insanin_reddettigi_kalir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-6), 450m, row: m => Propose(m, customer));
        var other = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-5), 450m,
            row: m => Propose(m, customer));
        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));
        await ConfirmOkAsync(tenant.Client, other.Id, ConfirmBody(customer, 1));
        var bank = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject;
        var otherBank = (await BankPaymentsAsync(other.Id)).Should().ContainSingle().Subject;
        var same = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-4), 450m, customer, shopper);
        var sameOther = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-4), 450m, customer, shopper);
        (await ApproveReceiptRawAsync(tenant.Client, same.Id, "same", bank.Id)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ApproveReceiptRawAsync(tenant.Client, sameOther.Id, "same", otherBank.Id)).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        var human = await AddReceiptAsync(license, PaymentStatus.Rejected, now.AddHours(-4), 450m, customer, shopper,
            rejectReason: BankPaymentTexts.SameAsBankRejectReason);
        var humanBefore = await PaymentAsync(human.Id);
        var sameOtherBefore = await PaymentAsync(sameOther.Id);
        (await PaymentAsync(same.Id)).Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Rejected, RejectReason = BankPaymentTexts.SameAsBankRejectReason,
        }, "ön koşul: Aynı ödeme ile kapandı");
        var pushes = _factory.Push.SentToShoppers.Count;

        (await RevertOkAsync(tenant.Client, tx.Id, RevertBody("not-customer-payment", 2)))
            .Should().Be(new BankRevertResultDto("unmatched", 3, "rejected", false, false, false));

        var reverted = (await EventsAsync(tx.Id)).Last();
        var sameAfter = await PaymentAsync(same.Id);
        sameAfter.Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Pending,
            RejectedAt = (DateTimeOffset?)null,
            RejectedByCustomerId = (Guid?)null,
            RejectReason = (string?)null,
            ApprovedAt = (DateTimeOffset?)null,
            ApprovalSource = (PaymentApprovalSource?)null,
        }, "reddin dayanağı kalktı: dekont yeniden incelemeye döner");
        sameAfter.UpdatedAt.Should().BeOnOrAfter(reverted.CreatedAt, "güncelleme anı kayıt anında damgalanır (B2)");
        (await PaymentAsync(human.Id)).Should().BeEquivalentTo(humanBefore, o => o.Excluding(p => p.License),
            "olayı olmayan ret insanındır, dokunulmaz");
        (await PaymentAsync(sameOther.Id)).Should().BeEquivalentTo(sameOtherBefore, o => o.Excluding(p => p.License),
            "başka banka ödemesine Aynı denmiş dekont kalır");
        _factory.Push.SentToShoppers.Should().HaveCount(pushes, "açılan dekont için push gitmez");
        RevertDetailsOf(reverted).ReopenedReceipts.Should().Equal(same.Id);
    }

    /// <summary>Karar satırı decline kuralıyla (tasarım §11.2, Karar 13): öneri alanları (müşteri, katman, güven, kanıt, IBAN desteği)
    /// ve sorma nedenleri boşalır, <c>NoProposal</c>; ödeme, gerçek müşteri, karar anı ve IBAN işareti boşalır; <c>Unmatched</c>,
    /// revizyon +1, <c>DecidedVia</c> geri alanın yüzeyi; eşleştiricinin sürümü kalır. <c>AutoApproved</c> satırda da (otomatik onay
    /// S6'da yazılır, burada tohumlanır; ödemesi <c>BankAuto</c>).</summary>
    [Fact]
    public async Task Karar_satiri_decline_kuraliyla_bosalir_Unmatched_AutoApproved_da()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var hash = NewHash();
        var human = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), row: m =>
        {
            Propose(m, customer);
            m.SupportedByIbanMemory = true;
            m.AskReasons = BankAskReasons.Format([BankAskReason.IbanNotConfirmed]);
        }, shape: Iban(hash));
        await ConfirmOkAsync(tenant.Client, human.Id, ConfirmBody(customer, 1));
        (await RowAsync(human.Id)).IbanConfirmedAt.Should().NotBeNull("ön koşul: Evet IBAN'ı işaretledi");
        var auto = await AddTransferAsync(license, PaymentMatchDecision.AutoApproved, now.AddHours(-2), row: m =>
        {
            Propose(m, customer);
            m.Status = PaymentMatchStatus.ConfirmedByHuman;
            m.ActualWpfCustomerId = customer;
            m.DecidedAt = now.AddHours(-1);
        });
        var autoPayment = await AddBankPaymentAsync(license, auto, customer, PaymentApprovalSource.BankAuto, now.AddHours(-1));

        (await RevertOkAsync(tenant.Client, human.Id, RevertBody("wrong-customer", 2), WpfUserAgent))
            .Should().Be(new BankRevertResultDto("unmatched", 3, "rejected", false, false, false));
        (await RevertOkAsync(tenant.Client, auto.Id, RevertBody("bank-returned", 1)))
            .Should().Be(new BankRevertResultDto("unmatched", 2, "rejected", false, false, false), "AutoApproved satırda da");

        foreach (var (tx, revision, surface) in new[]
                 {
                     (human, 3, BankDecisionSurface.Wpf), (auto, 2, BankDecisionSurface.Panel),
                 })
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.Unmatched,
                DecisionRevision = revision,
                DecidedVia = (BankDecisionSurface?)surface,
                Status = PaymentMatchStatus.NoProposal,
                ProposedWpfCustomerId = (Guid?)null,
                Layer = PaymentMatchLayer.None,
                Confidence = 0m,
                Evidence = (string?)null,
                SupportedByIbanMemory = false,
                AskReasons = (string?)null,
                PaymentId = (Guid?)null,
                ActualWpfCustomerId = (Guid?)null,
                DecidedAt = (DateTimeOffset?)null,
                IbanConfirmedAt = (DateTimeOffset?)null,
                MatcherVersion = (int?)PaymentMatcher.PersonLevelVersion,
            }, tx == human ? "Approved" : "AutoApproved");
        (await PaymentAsync(autoPayment.Id)).Status.Should().Be(PaymentStatus.Rejected);
    }

    /// <summary>IBAN (tasarım §11.2, §2.5; Karar 13): bu havalenin öğrettiği çift imhasız silinir; "Evet"in tazelediği (başka
    /// havalenin öğrettiği) çiftin süresi kalan doğrulamaya geri çekilir, <c>LearnedFrom</c> indirilmez (<c>BankConfirm</c> kalır);
    /// başka kişinin çifti kalır. Özetli her geri almada <c>Disputed</c> yazılır, <c>Shared</c> kalır (kalkmaz). İmha kaydı yok (süre
    /// geri çekildi, çift silinmedi; öğretilen çift kararla birlikte gider).</summary>
    [Fact]
    public async Task IBAN_ogretilen_silinir_tazelenen_geri_cekilir_baskasininki_kalir_Disputed_LearnedFrom_inmez()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var taughtCustomer = await AddCustomerAsync(license);
        var refreshedCustomer = await AddCustomerAsync(license);
        var otherPerson = await AddCustomerAsync(license);
        var taughtHash = NewHash();
        var refreshedHash = NewHash();
        var taught = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-5),
            row: m => Propose(m, taughtCustomer), shape: Iban(taughtHash));
        var older = await AddTransferAsync(license, PaymentMatchDecision.None, now.AddDays(-20),
            row: m => DecideManually(m, refreshedCustomer, now.AddDays(-20)), shape: Iban(refreshedHash));
        await AddBondAsync(license, refreshedCustomer, refreshedHash, IbanMemorySource.HumanApproval, older.Id, older.OccurredAt,
            older.OccurredAt);
        var othersBond = await AddBondAsync(license, otherPerson, refreshedHash, IbanMemorySource.ManualMatch, null,
            now.AddDays(-30), now.AddDays(-30));
        var refreshing = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-4),
            row: m => Propose(m, refreshedCustomer), shape: Iban(refreshedHash));
        await ConfirmOkAsync(tenant.Client, taught.Id, ConfirmBody(taughtCustomer, 1));
        await ConfirmOkAsync(tenant.Client, refreshing.Id, ConfirmBody(refreshedCustomer, 1));
        (await BondsAsync(license, taughtHash)).Should().ContainSingle().Which.LearnedFrom.Should().Be(IbanMemorySource.BankConfirm,
            "ön koşul: Evet çift öğretti");
        var refreshedBond = (await BondsAsync(license, refreshedHash)).Single(b => b.WpfCustomerId == refreshedCustomer);
        (refreshedBond.LearnedFrom, refreshedBond.LastConfirmedAt).Should().Be(
            (IbanMemorySource.BankConfirm, (DateTimeOffset?)refreshing.OccurredAt), "ön koşul: Evet çifti yükseltti ve tazeledi");
        (await IbanStateAsync(license, refreshedHash))!.Shared.Should().BeTrue("ön koşul: iki kişi");
        var othersBefore = (await BondsAsync(license, refreshedHash)).Single(b => b.Id == othersBond);

        await RevertOkAsync(tenant.Client, taught.Id, RevertBody("wrong-customer", 2));
        await RevertOkAsync(tenant.Client, refreshing.Id, RevertBody("wrong-customer", 2));

        (await BondsAsync(license, taughtHash)).Should().BeEmpty("öğretilen çift silinir");
        var bonds = await BondsAsync(license, refreshedHash);
        bonds.Should().HaveCount(2, "tazelenen çift ve başka kişininki kalır");
        bonds.Single(b => b.WpfCustomerId == refreshedCustomer).Should().BeEquivalentTo(new
        {
            LearnedFrom = IbanMemorySource.BankConfirm,
            SourceBankTransactionId = (Guid?)older.Id,
            CreatedAt = older.OccurredAt,
            LastConfirmedAt = (DateTimeOffset?)older.OccurredAt,
        }, "süre kalan doğrulamaya geri çekilir, LearnedFrom inmez");
        bonds.Single(b => b.Id == othersBond).Should().BeEquivalentTo(othersBefore, "başka kişinin çifti kalır");
        (await IbanStateAsync(license, taughtHash))!.Disputed.Should().BeTrue("geri alma IBAN'ı itirazlı yapar");
        var refreshedState = await IbanStateAsync(license, refreshedHash);
        (refreshedState!.Disputed, refreshedState.Shared).Should().Be((true, true), "Disputed yazılır, Shared kalır");
        (await DestructionsAsync(license)).Should().BeEmpty("öğretilen çift kararla gider, tazelenen geri çekildi");
    }

    /// <summary>Tahsisler (tasarım §11.2, §5.3; Karar 13; Görev 6'nın <c>ReverseAsync</c>'i): bu ödemenin geri alınmamış tahsisleri
    /// <c>ReversedAt</c> = geri almanın anı alır, tutarları kalır; seçilen kapsamların vazgeçilmemiş bütün kayıtlarının jetonu +1
    /// (vazgeçilmiş ve dokunulmamış kapsamın kaydı aynı). Aynı kapsamı kapatan öbür ödemenin tahsisi geri alınmaz ve artanı
    /// kendiliğinden dağılmaz (kalan, öbür ödemenin tahsisiyle). Olay geri alınan tahsisleri taşır.</summary>
    [Fact]
    public async Task Tahsisler_ReversedAt_kapsam_jetonlari_artar_obur_odemenin_artani_dagilmaz()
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
        await ConfirmOkAsync(tenant.Client, tx.Id,
            ConfirmBody(customer, 1, requests: [new RecordToken(a, 1), new RecordToken(b, 1)]));
        var payment = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject;
        var written = await AllocationsAsync(payment.Id);
        written.Select(x => (x.ExpectationId, x.Amount)).Should().BeEquivalentTo(new[] { (a, 200m), (b, 200m) }, "ön koşul");
        (await VersionsAsync(earlier, abandoned, a, b, untouched)).Should().Equal(new[] { 2, 1, 2, 2, 1 }, "ön koşul");
        // Öbür ödeme (düz dekont onayı) B'nin kalanını kapattı: 300'lük dekontun 100'ü tahsis edildi, artanı yazılmadı.
        var otherPayment = await AllocateReceiptAsync(license, b, customer, paymentAmount: 300m, allocated: 100m, now.AddMinutes(-30));
        var otherBefore = await AllocationsAsync(otherPayment);

        await RevertOkAsync(tenant.Client, tx.Id, RevertBody("other", 2));

        var reverted = (await EventsAsync(tx.Id)).Last();
        (await AllocationsAsync(payment.Id)).Select(x => (x.Id, x.ExpectationId, x.Amount, x.ReversedAt)).Should().BeEquivalentTo(
            written.Select(x => (x.Id, x.ExpectationId, x.Amount, (DateTimeOffset?)reverted.CreatedAt)),
            "ödemenin tahsisleri geri alınır, tutarlar kalır");
        (await VersionsAsync(earlier, abandoned, a, b, untouched)).Should().Equal(new[] { 3, 1, 3, 3, 1 },
            "kapsamların vazgeçilmemiş kayıtları +1; vazgeçilmiş ve dokunulmamış kapsamın kaydı aynı");
        (await AllocationsAsync(otherPayment)).Should().BeEquivalentTo(otherBefore, "öbür ödemenin tahsisi ve artanı aynı");
        (await RequestsAsync(tenant.Client, tx.Id, customer)).Rows.Single(r => r.RecordId == b).Remaining
            .Should().Be(200m, "B'nin kalanı öbür ödemenin 100'üyle: artan kendiliğinden dağılmaz");
        RevertDetailsOf(reverted).Allocations.Should().BeEquivalentTo(
            written.Select(x => new RevertEventAllocation(x.Id, x.ExpectationId, x.Amount)));
    }

    /// <summary>Kargo adımları ve geri alma yanıtının kargo alanları (tasarım §4.6.5, §11.2; S3b Karar 13; S3d planı Görev 8, Karar 13,
    /// 17; soru 8 = 2): bu ödemenin açık adımları <c>Reverting</c>, jeton +1, hâl anı ve sıradaki deneme geri almanın anı, deneme
    /// sayısı 0, neden boşalır (eski <c>SessionLive</c>/<c>ModeOff</c> kalsa bekleyen sayılırdı); verilmiş karar ve donmuş siparişler
    /// (bağ alanları dahil) yerinde: çözme, devir ve kararın geri çevrilmesi koşucuda
    /// (<see cref="Shipping.PaymentShipmentStepRevertTests"/>).
    /// Önceki döngünün kapanmış adımına dokunulmaz. Yanıtın üç alanı geri alma anındaki tahmindir
    /// (<see cref="PaymentShipmentSteps.RevertEffectsAsync"/>): <c>shipmentDecisionKept</c> kayıtlı adımda Karar 17'nin planı bir
    /// dosyayı döndürmeyecekse (<c>Kept</c> ya da <c>Shipped</c>), kayıtsız adımda (S3b'nin tohumu) önceki hâl <c>Bound</c> ∧
    /// <c>hold</c>/<c>recipient-pays</c>/<c>ship-now</c> ise doğru; <c>shipped</c> adımın kurduğu bağın dosyası kargolanmışsa;
    /// <c>recipientPaysFlagSet</c> decide'ın <c>recipient-pays</c>'i (uygulanmış ya da saklı) bayrak kapalıyken verildiyse. Vakalar:
    /// etkisi kayıtlı <c>Bound</c> + <c>hold</c>, dosya dokunulmamış ⇒ kept yanlış; dosyaya sonradan <c>shipment-decision</c> ya da
    /// bağ (komut damgası) ⇒ doğru; kayıtsız <c>Bound</c> + <c>hold</c> ⇒ doğru; <c>Waiting(SessionLive)</c> + saklı <c>hold</c> ⇒
    /// yanlış; <c>ship-now</c>'la kargolanmış ⇒ kept ve shipped doğru; <c>recipient-pays</c> (uygulanmış ya da saklı) + önceki bayrak
    /// kapalı ⇒ <c>recipientPaysFlagSet</c> doğru, açık ⇒ yanlış. <c>Reverted</c> olayı üç değeri yazar; aynı <c>requestId</c> aynı
    /// yanıtı döner (olaydan, ikinci olay yok). Uçtan (HTTP): 200 gövdesinin tel adı <c>recipientPaysFlagSet</c> ve oynatmada aynı
    /// değer (servis yanıtı denetleyicinin eşlemesini sınamaz). Bağ, dosyanın hâli, adımın hâli ve kararın kaydı (decide'ın
    /// <c>ShipmentDecided</c>'ı ya da koşucunun <c>ShipmentDecisionApplied</c>'ı, Karar 17 a) tohumlanır: decide Görev 11'de.</summary>
    [Theory]
    [InlineData("kayitli-dokunulmamis")]
    [InlineData("sonradan-karar")]
    [InlineData("sonradan-bag")]
    [InlineData("kayitsiz")]
    [InlineData("sakli")]
    [InlineData("ship-now")]
    [InlineData("recipient-pays-uygulanmis")]
    [InlineData("recipient-pays-sakli")]
    [InlineData("recipient-pays-bayrak-acikti")]
    public async Task Kargo_adimlari_Reverting_yanit_kargo_alanlari(string vaka)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-6));
        var lease = await AddLeaseAsync(license, customer, stream,
            [await AddOrderAsync(license, customer, stream, 100m), await AddOrderAsync(license, customer, stream, 200m)],
            now.AddHours(-5));
        var decided = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), 300m);
        var plain = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        await ConfirmOkAsync(tenant.Client, decided.Id, ConfirmBody(customer, 1, requests: [new RecordToken(lease, 1)]));
        await ConfirmOkAsync(tenant.Client, plain.Id, ConfirmBody(customer, 1));
        var decidedPayment = (await BankPaymentsAsync(decided.Id)).Single();
        var step = (await StepsAsync(decidedPayment.Id)).Should().ContainSingle().Subject;
        step.Orders.Should().HaveCount(2, "ön koşul: donmuş küme");
        var expected = await SeedShippingDecisionAsync(license, customer, step, vaka, now);
        await WithDbAsync(async db =>
        {
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = Guid.NewGuid(), PaymentId = decidedPayment.Id, LicenseId = license, CustomerKey = $"eski-{Guid.NewGuid():N}",
                State = PaymentShipmentStepState.Closed, Version = 7, Attempts = 1, CreatedAt = now.AddDays(-1),
                StateChangedAt = now.AddDays(-1), NextAttemptAt = null,
            });
            await db.SaveChangesAsync();
        });
        var before = await StepsAsync(decidedPayment.Id);
        var stepBefore = before.Single(s => s.Id == step.Id);
        var closedBefore = before.Single(s => s.State == PaymentShipmentStepState.Closed);
        var plainPayment = (await BankPaymentsAsync(plain.Id)).Single();
        var plainStep = (await StepsAsync(plainPayment.Id)).Should().ContainSingle().Subject;
        var requestId = Guid.NewGuid();
        var reply = new BankRevertResultDto("unmatched", 3, "rejected", expected.Kept, expected.Shipped, expected.FlagSet);

        var resp = await RevertRawAsync(tenant.Client, decided.Id, RevertBody("wrong-customer", 2, requestId));
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonSerializer.Deserialize<BankRevertResultDto>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Should().Be(reply, vaka);
        using (var document = JsonDocument.Parse(body))
            document.RootElement.GetProperty("recipientPaysFlagSet").GetBoolean().Should().Be(expected.FlagSet,
                $"{vaka}: telde recipientPaysFlagSet (denetleyicinin eşlemesi)");
        (await RevertOkAsync(tenant.Client, decided.Id, RevertBody("wrong-customer", 2, requestId)))
            .Should().Be(reply, $"{vaka}: aynı requestId ilk yanıtı döner (olaydan)");
        (await RevertOkAsync(tenant.Client, plain.Id, RevertBody("wrong-customer", 2)))
            .Should().Be(new BankRevertResultDto("unmatched", 3, "rejected", false, false, false), "kararsız siparişsiz adım");

        var events = await EventsAsync(decided.Id);
        events.Count(e => e.Action == BankDecisionActions.Reverted).Should().Be(1, "oynatma ikinci olay yazmaz");
        var reverted = events.Last();
        var after = await StepsAsync(decidedPayment.Id);
        after.Single(s => s.Id == step.Id).Should().BeEquivalentTo(new
        {
            State = PaymentShipmentStepState.Reverting,
            Reason = (PaymentShipmentStepReason?)null,
            Version = stepBefore.Version + 1,
            StateChangedAt = reverted.CreatedAt,
            NextAttemptAt = (DateTimeOffset?)reverted.CreatedAt,
            Attempts = 0,
            stepBefore.Decision,
            CustomerKey = step.CustomerKey,
            CreatedAt = step.CreatedAt,
        }, $"{vaka}: adım Reverting, neden boş; karar ve doğuş yerinde");
        after.Single(s => s.Id == step.Id).Orders.Should().BeEquivalentTo(stepBefore.Orders, o => o.Excluding(x => x.Step),
            "donmuş siparişler ve bağları yerinde (çözme koşucuda)");
        after.Single(s => s.Id == closedBefore.Id).Should().BeEquivalentTo(closedBefore, o => o.Excluding(s => s.Payment),
            "önceki döngünün kapanmış adımına dokunulmaz");
        var plainAfter = (await StepsAsync(plainPayment.Id)).Single();
        (plainAfter.State, plainAfter.Reason, plainAfter.Version, plainAfter.Decision).Should().Be(
            (PaymentShipmentStepState.Reverting, (PaymentShipmentStepReason?)null, plainStep.Version + 1,
                (PaymentShipmentStepDecision?)null), "OrderSetUnknown sorusu da boşalır");
        var details = RevertDetailsOf(reverted);
        details.Steps.Should().Equal(new[] { step.Id }, "olay geri alınan açık adımları taşır");
        (details.ShipmentDecisionKept, details.Shipped, details.RecipientPaysFlagSet).Should().Be(
            (expected.Kept, expected.Shipped, expected.FlagSet), $"{vaka}: olay yanıtın değerlerini taşır");
    }

    /// <summary>Kargo koşucusunun commit sonrası tetiği, geri almada (tasarım §4.6.1-4, §4.6.5; S3d planı Görev 8, Karar 7): onayın
    /// geri alınması <c>Reverting</c> yaptığı adımları commit'ten sonra tek Hangfire işine (<c>PaymentShipmentStepJob.RunStepsAsync</c>,
    /// adım Id'leriyle) kuyruklar: kişinin IG ve TT satırının iki adımı tek, yeni işte ("Evet"in tetiğinin işinin yanında); "Evet"te
    /// kuyruğa girmeyen karar bekleyen adım (<c>NeedsDecision</c>: istek seçilmedi) da geri almada koşucuya gider. Yinelenen istek
    /// (aynı <c>requestId</c>, ilk yanıt) yeniden kuyruğa almaz; bağ kaldırma (<c>ClosedByReceipt</c>: adıma dokunmaz, S3b Karar 14)
    /// iş kuyruklamaz, boş iş de. "Evet"teki ikizi
    /// <see cref="BankConfirmTests.Evet_commit_sonrasi_nedensiz_adimlari_kuyruga_alir_yinelenen_istekte_ve_NeedsDecisionda_almaz"/>.</summary>
    [Fact]
    public async Task Geri_alma_commit_sonrasi_Reverting_adimlari_kuyruga_alir_yinelenen_istekte_ve_bag_kaldirmada_almaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var group = $"G-{Guid.NewGuid():N}";
        var ig = await AddCustomerAsync(license, "instagram", c => c.GroupId = group);
        var tt = await AddCustomerAsync(license, "tiktok", c => c.GroupId = group);
        var stream = await AddStreamAsync(license, now.AddHours(-6));
        var igOrder = await AddOrderAsync(license, ig, stream, 100m);
        var ttOrder = await AddOrderAsync(license, tt, stream, 150m);
        var lease = await AddRecordAsync(license, ig, SessionScope(stream), [igOrder, ttOrder], now.AddHours(-5), members: [ig, tt]);
        var selected = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), 250m);
        var unselected = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        await ConfirmOkAsync(tenant.Client, selected.Id, ConfirmBody(ig, 1, requests: [new RecordToken(lease, 1)]));
        await ConfirmOkAsync(tenant.Client, unselected.Id, ConfirmBody(ig, 1));
        var selectedPayment = (await BankPaymentsAsync(selected.Id)).Single();
        var unselectedPayment = (await BankPaymentsAsync(unselected.Id)).Single();
        var steps = await StepsAsync(selectedPayment.Id);
        steps.Select(s => (s.State, s.Reason)).Should().Equal(
            new[] { (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null),
                (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null) },
            "ön koşul: IG ve TT satırının iki nedensiz adımı");
        var ids = steps.Select(s => s.Id).ToList();
        var asking = (await StepsAsync(unselectedPayment.Id)).Should().ContainSingle().Subject;
        (asking.State, asking.Reason).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrderSetUnknown), "ön koşul");
        StepRuns(ids).Should().ContainSingle("ön koşul: Evet'in tetiği nedensiz adımları bir kez kuyruğa aldı");
        StepRuns([asking.Id]).Should().BeEmpty("ön koşul: karar bekleyen adım Evet'te kuyruğa girmez");
        var requestId = Guid.NewGuid();

        var first = await RevertOkAsync(tenant.Client, selected.Id, RevertBody("wrong-customer", 2, requestId));
        await RevertOkAsync(tenant.Client, unselected.Id, RevertBody("other", 2));

        (await StepsAsync(selectedPayment.Id)).Concat(await StepsAsync(unselectedPayment.Id)).Select(s => s.State)
            .Should().OnlyContain(s => s == PaymentShipmentStepState.Reverting, "ön koşul: geri alma adımları Reverting yaptı");
        var runs = StepRuns(ids);
        runs.Should().HaveCount(2, "geri alma Evet'in işinin yanına tek iş ekler");
        runs.Should().AllSatisfy(r => r.Should().BeEquivalentTo(ids, "Reverting adımların ikisi de aynı işte"));
        StepRuns([asking.Id]).Should().ContainSingle("karar bekleyen adım da Reverting olur ve koşucuya gider")
            .Which.Should().Equal(asking.Id);

        (await RevertOkAsync(tenant.Client, selected.Id, RevertBody("wrong-customer", 2, requestId)))
            .Should().Be(first, "yinelenen istek ilk yanıtı alır");
        StepRuns(ids).Should().HaveCount(2, "yinelenen istek yeniden kuyruğa almaz");

        var linkedCustomer = await AddCustomerAsync(license);
        var linked = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1),
            row: m => Propose(m, linkedCustomer));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Approved, now.AddHours(-2), customer: linkedCustomer);
        await ConfirmOkAsync(tenant.Client, linked.Id,
            ConfirmBody(linkedCustomer, 1, receipt: receipt.Id, receiptStatus: "approved"));
        (await RowAsync(linked.Id)).Decision.Should().Be(PaymentMatchDecision.ClosedByReceipt, "ön koşul: Bu dekontun havalesi");
        var licenseSteps = await WithDbAsync(db => db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.LicenseId == license).Select(s => s.Id).ToListAsync());
        var runsBefore = StepRuns(licenseSteps).Count;

        (await RevertOkAsync(tenant.Client, linked.Id, RevertBody("other", 2)))
            .Should().Be(new BankRevertResultDto("unmatched", 3, "approved", false, false, false), "ön koşul: bağ kaldırma");

        StepRuns(licenseSteps).Should().HaveCount(runsBefore, "bağ kaldırma adıma dokunmaz, iş kuyruklamaz");
    }

    /// <summary>Bağ kaldırma (tasarım §11.3; Karar 14), "Bu dekontun havalesi" ile kapanmış satırda: havale <c>Unmatched</c> (decline
    /// kuralıyla), dekont açık gap'e döner (gap'i yeniden açılır), onayına ve tahsisine dokunulmaz. IBAN kaldırmanın kuralıyla: "Bu
    /// dekontun havalesi"nin tazelediği çiftin süresi kalan doğrulamaya geri çekilir, <c>LearnedFrom</c> aynı; IBAN durumu yazılmaz
    /// (<c>Disputed</c> yok: dekont bağının kaldırılması bir kişi önerisinin reddi değil; Karar 10). Olay <c>Reverted</c>, tür
    /// <c>unlink</c>, ödeme dekont; tahsis, adım ve açılan dekont yok. Etiket ve push yok.</summary>
    [Fact]
    public async Task Bag_kaldirma_dekont_gape_doner_onayi_kalir_Disputed_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var label = await AddLabelRuleAsync(license, WaLabelEvent.PaymentRejected);
        var customer = await AddCustomerAsync(license);
        var hash = NewHash();
        var older = await AddTransferAsync(license, PaymentMatchDecision.None, now.AddDays(-20),
            row: m => DecideManually(m, customer, now.AddDays(-20)), shape: Iban(hash));
        await AddBondAsync(license, customer, hash, IbanMemorySource.BankConfirm, older.Id, older.OccurredAt, older.OccurredAt);
        await AddIbanStateAsync(license, hash, disputed: false, lastTransferAt: now.AddDays(-20));
        var stateBefore = await IbanStateAsync(license, hash);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), row: m => Propose(m, customer),
            shape: Iban(hash));
        var shopper = await AddShopperLinkAsync(license, customer);
        var conversation = await AddConversationAsync(license, await ShopperPhoneAsync(shopper));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Approved, now.AddHours(-3), customer: customer, shopper: shopper);
        var gap = await AddGapAsync(license, receipt.Id);
        var record = await AddRecordAsync(license, customer, SessionScope(await AddStreamAsync(license, now.AddHours(-6))), [],
            now.AddHours(-5));
        var receiptAllocation = await AllocateExistingReceiptAsync(license, receipt.Id, record, 100m, now.AddHours(-3));
        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, receipt: receipt.Id, receiptStatus: "approved"));
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.ClosedByReceipt, PaymentId = (Guid?)receipt.Id,
        }, "ön koşul: Bu dekontun havalesi");
        (await GapAsync(gap)).ResolvedBankTransactionId.Should().Be(tx.Id, "ön koşul: gap çözüldü");
        var bond = (await BondsAsync(license, hash)).Should().ContainSingle().Subject;
        (bond.LearnedFrom, bond.LastConfirmedAt).Should().Be(
            (IbanMemorySource.BankConfirm, (DateTimeOffset?)tx.OccurredAt), "ön koşul: gölge öğrenme tazeledi, kaynak aynı");
        var receiptBefore = await PaymentAsync(receipt.Id);
        var pushes = _factory.Push.SentToShoppers.Count;

        (await RevertOkAsync(tenant.Client, tx.Id, RevertBody("other", 2)))
            .Should().Be(new BankRevertResultDto("unmatched", 3, "approved", false, false, false));

        var reverted = (await EventsAsync(tx.Id)).Last();
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Unmatched,
            DecisionRevision = 3,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
            IbanConfirmedAt = (DateTimeOffset?)null,
            ProposedWpfCustomerId = (Guid?)null,
            Status = PaymentMatchStatus.NoProposal,
            AskReasons = (string?)null,
        });
        (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(receiptBefore, o => o.Excluding(p => p.License),
            "dekontun onayına dokunulmaz");
        (await AllocationsAsync(receipt.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Id = receiptAllocation, ReversedAt = (DateTimeOffset?)null,
        }, "dekontun tahsisi onayınındır, kalır");
        (await GapAsync(gap)).Should().BeEquivalentTo(new
        {
            ResolvedAt = (DateTimeOffset?)null, ResolvedBankTransactionId = (Guid?)null, Reason = PaymentMatchGapReason.NoCandidate,
        }, "dekont açık gap'e döner");
        var bondAfter = (await BondsAsync(license, hash)).Should().ContainSingle().Subject;
        (bondAfter.LearnedFrom, bondAfter.LastConfirmedAt).Should().Be(
            (IbanMemorySource.BankConfirm, (DateTimeOffset?)older.OccurredAt), "tazelenen geri çekilir, kaynak aynı");
        (await IbanStateAsync(license, hash)).Should().BeEquivalentTo(stateBefore!, o => o.Excluding(s => s.License),
            "IBAN durumu yazılmaz: Disputed yok");
        reverted.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.Reverted,
            ReasonCode = nameof(BankRevertReason.Other),
            PaymentId = (Guid?)receipt.Id,
            WpfCustomerId = (Guid?)customer,
        });
        RevertDetailsOf(reverted).Should().BeEquivalentTo(new RevertEventDetails("unmatched", 3, "approved", "unlink", [], [], [],
            false, false, false));
        (await LabelsAsync(conversation)).Should().NotContain(label, "bağ kaldırma etiket yazmaz");
        _factory.Push.SentToShoppers.Should().HaveCount(pushes, "push yok");
    }

    /// <summary>Plan dışı (kontrolcü notu 4): bağ kaldırma <c>ClosedByReceipt</c>'in öbür iki yolunda da aynı kural — dekont onayının
    /// soru kapanışı (Görev 10, olay <c>ReceiptClosed</c>) ve dekont onayının gecikmeli bağdaştırma işi (Görev 11, <c>enabled</c>
    /// dalı, revizyon 1). Satır <c>Unmatched</c>; bu havalenin öğrettiği çift imhasız silinir; dekont onaylı kalır, gap'i yoktu:
    /// <c>UnlinkedByAdmin</c> gap'i yazılır; IBAN durumu doğmaz (<c>Disputed</c> yok); olay türü <c>unlink</c>.</summary>
    [Theory]
    [InlineData("soru-kapanisi")]
    [InlineData("onay-isi")]
    public async Task Bag_kaldirma_soru_kapanisi_ve_onay_isiyle_kapanmis_satirda_ayni_kural(string yol)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var hash = NewHash();
        // Onay işi satırın hesabını yeniden yazar (değerlendirmenin (6)'sı): bağı gönderen adı doğrular (açıklamada geçer).
        var payer = $"Alici {NewLetters(8)}";
        var tx = await AddTransferAsync(license, yol == "soru-kapanisi" ? PaymentMatchDecision.Awaiting : PaymentMatchDecision.None,
            now.AddHours(-2), row: m => Propose(m, customer), shape: t =>
            {
                Iban(hash)(t);
                t.Description = $"EFT GELEN {payer}";
            });
        Payment receipt;
        if (yol == "soru-kapanisi")
        {
            receipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-3), customer: customer, shopper: shopper);
            (await ApproveReceiptRawAsync(tenant.Client, receipt.Id, null, null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        else
        {
            receipt = await AddReceiptAsync(license, PaymentStatus.Approved, now.AddHours(-3), customer: customer, shopper: shopper,
                payerName: payer);
            using var scope = _factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<PaymentMatchReconcileJob>().RunAsync(receipt.Id, CancellationToken.None);
        }
        var closed = await RowAsync(tx.Id);
        (closed.Decision, closed.PaymentId).Should().Be((PaymentMatchDecision.ClosedByReceipt, (Guid?)receipt.Id), $"ön koşul: {yol}");
        (await EventsAsync(tx.Id)).Last().Action.Should().Be(yol == "soru-kapanisi"
            ? BankDecisionActions.ReceiptClosed : BankDecisionActions.Evaluated, "ön koşul: kapanışın olayı");
        (await BondsAsync(license, hash)).Should().ContainSingle().Which.SourceBankTransactionId.Should().Be(tx.Id,
            "ön koşul: kapanış çifti öğretti");
        (await IbanStateAsync(license, hash)).Should().BeNull("ön koşul: IBAN durumu yok");
        var receiptBefore = await PaymentAsync(receipt.Id);

        (await RevertOkAsync(tenant.Client, tx.Id, RevertBody("other", closed.DecisionRevision)))
            .Should().Be(new BankRevertResultDto("unmatched", closed.DecisionRevision + 1, "approved", false, false, false), yol);

        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Unmatched, PaymentId = (Guid?)null, ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null, IbanConfirmedAt = (DateTimeOffset?)null, Status = PaymentMatchStatus.NoProposal,
        }, yol);
        (await BondsAsync(license, hash)).Should().BeEmpty($"{yol}: öğretilen çift silinir");
        (await DestructionsAsync(license)).Should().BeEmpty($"{yol}: öğretilen çift kararla gider");
        (await IbanStateAsync(license, hash)).Should().BeNull($"{yol}: Disputed yazılmaz");
        (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(receiptBefore, o => o.Excluding(p => p.License), yol);
        (await WithDbAsync(db => db.PaymentMatchGaps.AsNoTracking().SingleAsync(g => g.PaymentId == receipt.Id)))
            .Should().BeEquivalentTo(new { Reason = PaymentMatchGapReason.UnlinkedByAdmin, ResolvedAt = (DateTimeOffset?)null },
                $"{yol}: gap'i olmayan dekonta kaldırma gap'i");
        RevertDetailsOf((await EventsAsync(tx.Id)).Last()).Kind.Should().Be("unlink", yol);
    }

    /// <summary>Commit sonrası (tasarım §11.2, Karar 13): banka satırının geri almasında <c>PaymentRejected</c> etiketi onaylanan
    /// müşteriye, <c>WrongCustomer</c>'da <c>ShopperId</c> boşaltılmadan önceki shopper telefonuyla; shopper'sız satırda asıl kaydın
    /// telefonuyla (müşteri hex'i). Push yok. "Evet" dekontunun geri almasında etiket yok (dekont reddedilmez, incelemeye döner).</summary>
    [Fact]
    public async Task Geri_almada_PaymentRejected_etiketi_eski_telefonla_push_yok_Evet_dekontunda_etiket_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var label = await AddLabelRuleAsync(license, WaLabelEvent.PaymentRejected);
        var withShopper = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, withShopper);
        var shopperConversation = await AddConversationAsync(license, await ShopperPhoneAsync(shopper));
        var customerPhone = TestPhone.NewE164();
        var withoutShopper = await AddCustomerAsync(license, shape: c => c.Phone = customerPhone);
        var customerConversation = await AddConversationAsync(license, customerPhone);
        var receiptOwner = await AddCustomerAsync(license);
        var receiptShopper = await AddShopperLinkAsync(license, receiptOwner);
        var receiptConversation = await AddConversationAsync(license, await ShopperPhoneAsync(receiptShopper));
        var viaShopper = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3));
        var viaCustomer = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2));
        var viaReceipt = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-2), customer: receiptOwner,
            shopper: receiptShopper);
        await ConfirmOkAsync(tenant.Client, viaShopper.Id, ConfirmBody(withShopper, 1));
        await ConfirmOkAsync(tenant.Client, viaCustomer.Id, ConfirmBody(withoutShopper, 1));
        await ConfirmOkAsync(tenant.Client, viaReceipt.Id,
            ConfirmBody(receiptOwner, 1, receipt: receipt.Id, receiptStatus: "pending"));
        var shopperPayment = (await BankPaymentsAsync(viaShopper.Id)).Single();
        var customerPayment = (await BankPaymentsAsync(viaCustomer.Id)).Single();
        (shopperPayment.ShopperId, customerPayment.ShopperId).Should().Be(((Guid?)shopper, (Guid?)null), "ön koşul");
        var bankPushes = PushesFor(shopperPayment.Id).Count;
        bankPushes.Should().Be(1, "ön koşul: Evet'in push'u");
        var receiptPushes = PushesFor(receipt.Id).Count;

        await RevertOkAsync(tenant.Client, viaShopper.Id, RevertBody("wrong-customer", 2));
        await RevertOkAsync(tenant.Client, viaCustomer.Id, RevertBody("other", 2));
        await RevertOkAsync(tenant.Client, viaReceipt.Id, RevertBody("wrong-customer", 2));

        (await PaymentAsync(shopperPayment.Id)).ShopperId.Should().BeNull("ön koşul: WrongCustomer shopper'ı boşalttı");
        (await LabelsAsync(shopperConversation)).Should().Equal(new[] { label }, "boşaltılmadan önceki shopper telefonuyla");
        (await LabelsAsync(customerConversation)).Should().Equal(new[] { label }, "shopper'sız: asıl kaydın telefonuyla");
        (await LabelsAsync(receiptConversation)).Should().BeEmpty("Evet dekontu reddedilmez: etiket yok");
        PushesFor(shopperPayment.Id).Should().HaveCount(bankPushes, "banka satırının geri almasında push yok");
        PushesFor(customerPayment.Id).Should().BeEmpty();
        PushesFor(receipt.Id).Should().HaveCount(receiptPushes, "Evet dekontunun geri almasında push yok");
        _factory.Push.SentToShoppers
            .Where(n => n.Data is { } data && data.TryGetValue("type", out var type) && type == "payment-rejected"
                        && (n.ShopperIds.Contains(shopper) || n.ShopperIds.Contains(receiptShopper)))
            .Should().BeEmpty("ret push'u gitmez");
    }

    /// <summary>Personel penceresi sunucuda (Karar 16; tasarım §7, §16-1): personel 48 saatten eski onayı geri alamaz, 403
    /// <c>revert-window</c>, hiçbir şey yazılmaz; sahip geri alır. Onay anı banka ödemesinde <c>ApprovedAt</c> (karar satırının
    /// <c>DecidedAt</c>'i değil), <c>ClosedByReceipt</c>'te <c>DecidedAt</c>. 48 saatten yeni onayı personel geri alır (olayın aktörü
    /// personel).</summary>
    [Fact]
    public async Task Personel_48_saatten_eski_onayi_geri_alamaz_403()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var old = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), row: m => Propose(m, customer));
        var recent = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), row: m => Propose(m, customer));
        var linked = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), row: m => Propose(m, customer));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Approved, now.AddHours(-2), customer: customer);
        await ConfirmOkAsync(tenant.Client, old.Id, ConfirmBody(customer, 1));
        await ConfirmOkAsync(tenant.Client, recent.Id, ConfirmBody(customer, 1));
        await ConfirmOkAsync(tenant.Client, linked.Id, ConfirmBody(customer, 1, receipt: receipt.Id, receiptStatus: "approved"));
        // Onay anları: eski onayın banka ödemesi 49, yeninin 47 saat önce; karar satırlarının anı tersine (pencere ödemeden okunur).
        await ShiftApprovalAsync(old.Id, approvedAt: now.AddHours(-49), decidedAt: now.AddHours(-1));
        await ShiftApprovalAsync(recent.Id, approvedAt: now.AddHours(-47), decidedAt: now.AddHours(-50));
        await ShiftApprovalAsync(linked.Id, approvedAt: null, decidedAt: now.AddHours(-49));
        var oldBefore = await RowAsync(old.Id);
        var linkedBefore = await RowAsync(linked.Id);

        foreach (var (why, tx, before) in new[] { ("banka ödemesi", old, oldBefore), ("ClosedByReceipt", linked, linkedBefore) })
        {
            var problem = await ExpectRevertProblemAsync(staff.Client, tx.Id, RevertBody("other", 2), HttpStatusCode.Forbidden,
                "revert-window", why);
            problem.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace(why);
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), $"{why}: yazmaz");
            (await EventsAsync(tx.Id)).Select(e => e.Action).Should().NotContain(BankDecisionActions.Reverted, why);
        }
        (await BankPaymentsAsync(old.Id)).Single().Status.Should().Be(PaymentStatus.Approved, "403 ödemeye dokunmaz");

        (await RevertOkAsync(staff.Client, recent.Id, RevertBody("other", 2))).Decision.Should().Be("unmatched",
            "47 saatlik onayı personel geri alır");
        (await EventsAsync(recent.Id)).Last().Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.Reverted, ActorKind = BankDecisionActorKind.Staff, OperatorId = (Guid?)staff.OperatorId,
        });
        foreach (var tx in new[] { old, linked })
            (await RevertOkAsync(tenant.Client, tx.Id, RevertBody("other", 2))).Decision.Should().Be("unmatched",
                "sahibin sunucu penceresi yok");
    }

    /// <summary>Aynı <c>requestId</c> (tasarım §3; Karar 4, 5; S3a Karar 6'nın sırası): yinelenen geri alma 200 ve ilk yanıtı alır
    /// (olaydan: karar, revizyon, ödeme hâli, kargo alanları), gönderdiği revizyon artık tutmasa da; ikinci olay, etiket ve yazım yok.
    /// Başka <c>requestId</c>'li bayat geri alma 409 <c>already-decided</c> (uzantıları satırın kararı, revizyonu, yüzeyi ve
    /// anı).</summary>
    [Fact]
    public async Task Ayni_requestIdli_geri_alma_200_ilk_yanit_ikinci_olay_ve_etiket_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var label = await AddLabelRuleAsync(license, WaLabelEvent.PaymentRejected);
        var customerPhone = TestPhone.NewE164();
        var customer = await AddCustomerAsync(license, shape: c => c.Phone = customerPhone);
        var conversation = await AddConversationAsync(license, customerPhone);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), row: m => Propose(m, customer));
        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));
        var requestId = Guid.NewGuid();

        var first = await RevertOkAsync(tenant.Client, tx.Id, RevertBody("wrong-customer", 2, requestId));
        (await LabelsAsync(conversation)).Should().Equal(new[] { label }, "ön koşul: ilk geri alma etiketledi");
        await RemoveLabelsAsync(conversation);
        var row = await RowAsync(tx.Id);
        var payment = (await BankPaymentsAsync(tx.Id)).Single();

        (await RevertOkAsync(tenant.Client, tx.Id, RevertBody("wrong-customer", 2, requestId)))
            .Should().Be(first, "yinelenen istek ilk yanıtı alır");
        (await RevertOkAsync(tenant.Client, tx.Id, RevertBody("other", 2, requestId), WpfUserAgent))
            .Should().Be(first, "olay revizyondan önce okunur (S3a Karar 6): gövde farklı olsa da ilk yanıt");

        (await EventsAsync(tx.Id)).Count(e => e.Action == BankDecisionActions.Reverted).Should().Be(1, "ikinci olay yok");
        (await LabelsAsync(conversation)).Should().BeEmpty("yinelenen istek etiket koşmaz");
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(row, o => o.Excluding(m => m.BankTransaction), "yazım yok");
        (await PaymentAsync(payment.Id)).Should().BeEquivalentTo(payment, o => o.Excluding(p => p.License));

        var reverted = (await EventsAsync(tx.Id)).Single(e => e.Action == BankDecisionActions.Reverted);
        var conflict = await ExpectRevertProblemAsync(tenant.Client, tx.Id, RevertBody("other", 2), HttpStatusCode.Conflict,
            "already-decided", "başka requestId, bayat revizyon");
        (conflict.GetProperty("decision").GetString(), conflict.GetProperty("decisionRevision").GetInt32(),
                conflict.GetProperty("decidedVia").GetString(), conflict.GetProperty("decidedAt").GetDateTimeOffset())
            .Should().Be(("unmatched", 3, "panel", reverted.CreatedAt));
    }

    /// <summary>Geri almadan sonra başka müşteriye onay (tasarım §11.2, §2.3, §4.6.3): satır <c>Unmatched</c>, yeni revizyonla "Evet"
    /// geçer; yeni banka satırı <c>bank:{tx:N}:2</c> (geri alınmış satır n'e sayılır), yeni adım yeni ödemeyle (istek seçilmedi:
    /// <c>NeedsDecision(OrderSetUnknown)</c>, S3d planı Görev 5; S3b'de <c>Waiting</c>); eski satır <c>Rejected</c>, eski adım
    /// <c>Reverting</c> kalır.</summary>
    [Fact]
    public async Task Geri_al_sonra_baska_musteriye_onay_n_arti_bir_yeni_adim()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var wrongCustomer = await AddCustomerAsync(license);
        var rightCustomer = await AddCustomerAsync(license);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), row: m => Propose(m, wrongCustomer));
        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(wrongCustomer, 1));
        var first = (await BankPaymentsAsync(tx.Id)).Single();
        var firstStep = (await StepsAsync(first.Id)).Single();

        await RevertOkAsync(tenant.Client, tx.Id, RevertBody("wrong-customer", 2));
        (await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(rightCustomer, 3)))
            .Should().Be(new BankDecisionResultDto("approved", 4));

        var payments = await BankPaymentsAsync(tx.Id);
        payments.Should().HaveCount(2);
        payments.Single(p => p.Id == first.Id).Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Rejected, ReferansNo = $"bank:{tx.Id:N}:1", WpfCustomerId = (Guid?)wrongCustomer,
        }, "geri alınmış satır kalır");
        var second = payments.Single(p => p.Id != first.Id);
        second.Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Approved, ReferansNo = $"bank:{tx.Id:N}:2", WpfCustomerId = (Guid?)rightCustomer,
        }, "n = 1 + o harekete yazılmış banka satırı, Rejected dahil");
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Approved, PaymentId = (Guid?)second.Id, ActualWpfCustomerId = (Guid?)rightCustomer,
        });
        (await StepsAsync(first.Id)).Single().Should().BeEquivalentTo(new
        {
            Id = firstStep.Id, State = PaymentShipmentStepState.Reverting,
        }, "eski adım Reverting kalır");
        (await StepsAsync(second.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            State = PaymentShipmentStepState.NeedsDecision,
            Reason = (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrderSetUnknown,
            CustomerKey = rightCustomer.ToString("N"),
        }, "yeni adım yeni ödemeyle");
    }

    /// <summary>Silinmiş müşterinin banka onayı (Karar 22): shopper silmesinin 2. adımı banka satırının <c>WpfCustomerId</c>'sini, KVKK
    /// silmesi karar satırının müşterisini ve IBAN işaretini boşaltmış, çifti silmiş. Geri alma düşmeden geçer: ödeme <c>Rejected</c>,
    /// tahsis <c>ReversedAt</c>, bağ yoksa geri sarılacak bir şey yok, özet olduğu için <c>Disputed</c>; olayın müşterisi boş. Listesi
    /// Görev 15'te.</summary>
    [Fact]
    public async Task Silinmis_musterinin_banka_onayi_geri_alinir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var hash = NewHash();
        var stream = await AddStreamAsync(license, now.AddHours(-6));
        var lease = await AddLeaseAsync(license, customer, stream, [await AddOrderAsync(license, customer, stream, 100m)],
            now.AddHours(-5));
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), row: m => Propose(m, customer),
            shape: Iban(hash));
        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, requests: [new RecordToken(lease, 1)]));
        var payment = (await BankPaymentsAsync(tx.Id)).Single();
        await WithDbAsync(async db =>
        {
            (await db.Payments.SingleAsync(p => p.Id == payment.Id)).WpfCustomerId = null;
            var row = await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == tx.Id);
            BankSubjectScrub.MatchForCustomer(db, row, customer, now);
            db.CustomerIbanMemories.RemoveRange(await db.CustomerIbanMemories.Where(m => m.WpfCustomerId == customer).ToListAsync());
            (await db.WpfCustomerProjections.SingleAsync(c => c.Id == customer)).MarkPurged(now);
            await db.SaveChangesAsync();
        });
        var revision = (await RowAsync(tx.Id)).DecisionRevision;

        (await RevertOkAsync(tenant.Client, tx.Id, RevertBody("data-subject-objection", revision)))
            .Should().Be(new BankRevertResultDto("unmatched", revision + 1, "rejected", false, false, false));

        var reverted = (await EventsAsync(tx.Id)).Last();
        (await PaymentAsync(payment.Id)).Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Rejected, WpfCustomerId = (Guid?)null,
        });
        (await AllocationsAsync(payment.Id)).Should().ContainSingle().Which.ReversedAt.Should().Be(reverted.CreatedAt);
        (await BondsAsync(license, hash)).Should().BeEmpty();
        (await IbanStateAsync(license, hash))!.Disputed.Should().BeTrue("özet var: geri alma IBAN'ı itirazlı yapar");
        (reverted.WpfCustomerId, reverted.ReasonCode).Should().Be(((Guid?)null, nameof(BankRevertReason.DataSubjectObjection)),
            "ödemenin müşterisi boş");
    }

    // ── Hareketi silinmiş onay (S3b planı Görev 13, Karar 15) ─────────────────

    /// <summary>Hareketi silinmiş onay ödeme yoluyla geri alınır (tasarım §11.2, §12, §13; Karar 15): banka satırı ("Evet") ve "Evet"
    /// dekontu ("Bu dekontu onayla") seçilen kiralarıyla (tahsis, kargo adımı) onaylanır, banka satırına bir dekont "Aynı ödeme" ile
    /// kapatılır; hareketleri üretimin silme yollarından biri siler (180. gün saklama işi, hesabın reddi, "Kaldır ve sil"): hareketler
    /// ve karar satırları gider, ödemeler, tahsisler, adımlar ve olaylar kalır (FK'sız, §13). Revizyonsuz geri alma 200 döner, karar ve
    /// revizyon boş (satır yok): banka satırı <c>Rejected</c> (tek sabit metin, <c>WrongCustomer</c>'da <c>ShopperId</c> boşalır,
    /// hareket bağı kalır), "Evet" dekontu <c>Pending</c> (hareketten ayrılır, onay alanları boşalır); tahsisler <c>ReversedAt</c>,
    /// kapsam jetonları +1; adımlar <c>Reverting</c>; "Aynı ödeme" dekontu <c>Pending</c>. Olay <c>Reverted</c>: <c>TxId</c> rota
    /// Id'si (hareket silinse de dolu), ödeme, ödemenin müşterisi, gerekçe, istek kimliği; <c>DetailsJson</c>'da karar ve revizyon boş.
    /// Karar satırı yazılmaz. Liste iddiaları Görev 15'te.</summary>
    [Theory]
    [InlineData("180-gun")]
    [InlineData("hesap-reddi")]
    [InlineData("kaldir-ve-sil")]
    public async Task Hareketi_silinmis_onay_odeme_yoluyla_geri_alinir(string yol)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul: onaylar enabled'da verilir");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var bankStream = await AddStreamAsync(license, now.AddHours(-10));
        var bankLease = await AddLeaseAsync(license, customer, bankStream,
            [await AddOrderAsync(license, customer, bankStream, 300m)], now.AddHours(-9));
        var receiptStream = await AddStreamAsync(license, now.AddHours(-8));
        var receiptLease = await AddLeaseAsync(license, customer, receiptStream,
            [await AddOrderAsync(license, customer, receiptStream, 200m)], now.AddHours(-7));
        var bankTx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-4), 300m,
            row: m => Propose(m, customer));
        var receiptTx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), 200m,
            row: m => Propose(m, customer));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-3.5), 200m, customer, shopper);
        await ConfirmOkAsync(tenant.Client, bankTx.Id, ConfirmBody(customer, 1, requests: [new RecordToken(bankLease, 1)]));
        await ConfirmOkAsync(tenant.Client, receiptTx.Id, ConfirmBody(customer, 1, requests: [new RecordToken(receiptLease, 1)],
            receipt: receipt.Id, receiptStatus: "pending"));
        var bank = (await BankPaymentsAsync(bankTx.Id)).Should().ContainSingle().Subject;
        var same = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-2), 300m, customer, shopper);
        (await ApproveReceiptRawAsync(tenant.Client, same.Id, "same", bank.Id)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var bankAllocation = (await AllocationsAsync(bank.Id)).Should().ContainSingle("ön koşul: Evet tahsis yazdı").Subject;
        var receiptAllocation = (await AllocationsAsync(receipt.Id)).Should().ContainSingle("ön koşul").Subject;
        var bankStep = (await StepsAsync(bank.Id)).Should().ContainSingle("ön koşul: Evet adım yazdı").Subject;
        var receiptStep = (await StepsAsync(receipt.Id)).Should().ContainSingle("ön koşul").Subject;
        (await PaymentAsync(same.Id)).Status.Should().Be(PaymentStatus.Rejected, "ön koşul: Aynı ödeme ile kapandı");

        await DeleteTransactionsAsync(yol, license, bankTx, receiptTx);

        (await PaymentAsync(bank.Id)).Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Approved, BankTransactionId = (Guid?)bankTx.Id, ShopperId = (Guid?)shopper,
        }, $"ön koşul ({yol}): ödeme hareketsiz yaşar, shopper'ı dolu (WrongCustomer onu boşaltır)");
        (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Approved, BankTransactionId = (Guid?)receiptTx.Id,
        }, $"ön koşul ({yol}): Evet dekontu hareketsiz yaşar");
        var bankRequest = Guid.NewGuid();
        (await RevertOkAsync(tenant.Client, bankTx.Id, MissingRevertBody("wrong-customer", bankRequest)))
            .Should().Be(new BankRevertResultDto(null, null, "rejected", false, false, false), $"{yol}: banka satırı");
        (await RevertOkAsync(tenant.Client, receiptTx.Id, MissingRevertBody("other")))
            .Should().Be(new BankRevertResultDto(null, null, "pending", false, false, false), $"{yol}: Evet dekontu");

        var bankReverted = (await EventsAsync(bankTx.Id)).Should().HaveCount(2).And.Subject.Last();
        var receiptReverted = (await EventsAsync(receiptTx.Id)).Should().HaveCount(2).And.Subject.Last();
        var bankAfter = await PaymentAsync(bank.Id);
        bankAfter.Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Rejected,
            RejectedAt = (DateTimeOffset?)bankReverted.CreatedAt,
            RejectedByCustomerId = (Guid?)tenant.CustomerId,
            RejectReason = BankPaymentTexts.RevertRejectReason,
            ShopperId = (Guid?)null,
            WpfCustomerId = (Guid?)customer,
            BankTransactionId = (Guid?)bankTx.Id,
            ApprovalSource = (PaymentApprovalSource?)PaymentApprovalSource.BankHuman,
        }, $"{yol}: banka satırı tek sabit metinle reddedilir, hareket bağı ve onayın alanları kalır");
        bankAfter.UpdatedAt.Should().BeOnOrAfter(bankReverted.CreatedAt, $"{yol}: güncelleme anı kayıt anında damgalanır (B2)");
        var receiptAfter = await PaymentAsync(receipt.Id);
        receiptAfter.Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Pending,
            BankTransactionId = (Guid?)null,
            ApprovedAt = (DateTimeOffset?)null,
            ApprovedByCustomerId = (Guid?)null,
            ApprovedByOperatorId = (Guid?)null,
            ApprovalSource = (PaymentApprovalSource?)null,
            RejectReason = (string?)null,
            WpfCustomerId = (Guid?)customer,
            ShopperId = (Guid?)shopper,
        }, $"{yol}: Evet dekontu incelemeye döner");
        receiptAfter.UpdatedAt.Should().BeOnOrAfter(receiptReverted.CreatedAt,
            $"{yol}: güncelleme anı kayıt anında damgalanır (B2)");
        (await PaymentAsync(same.Id)).Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Pending, RejectedAt = (DateTimeOffset?)null, RejectReason = (string?)null,
        }, $"{yol}: Aynı ödeme dekontu incelemeye döner");
        (await AllocationsAsync(bank.Id)).Should().ContainSingle().Which.ReversedAt.Should().Be(bankReverted.CreatedAt, yol);
        (await AllocationsAsync(receipt.Id)).Should().ContainSingle().Which.ReversedAt.Should().Be(receiptReverted.CreatedAt, yol);
        (await VersionsAsync(bankLease, receiptLease)).Should().Equal(new[] { 3, 3 },
            $"{yol}: kapsam jetonları onayda ve geri almada birer arttı");
        foreach (var (step, paymentId, reverted) in new[]
                 {
                     (bankStep, bank.Id, bankReverted), (receiptStep, receipt.Id, receiptReverted),
                 })
            (await StepsAsync(paymentId)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                step.Id, State = PaymentShipmentStepState.Reverting, Version = step.Version + 1, StateChangedAt = reverted.CreatedAt,
            }, $"{yol}: adım Reverting");
        bankReverted.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.Reverted,
            TxId = (Guid?)bankTx.Id,
            PaymentId = (Guid?)bank.Id,
            WpfCustomerId = (Guid?)customer,
            RequestId = (Guid?)bankRequest,
            ReasonCode = nameof(BankRevertReason.WrongCustomer),
            ActorKind = BankDecisionActorKind.Owner,
            Surface = BankDecisionSurface.Panel,
        }, $"{yol}: olayın TxId'si hareket silinse de dolu");
        RevertDetailsOf(bankReverted).Should().BeEquivalentTo(new RevertEventDetails(null, null, "rejected", "revert",
            [new RevertEventAllocation(bankAllocation.Id, bankAllocation.ExpectationId, bankAllocation.Amount)], [bankStep.Id],
            [same.Id], false, false, false), $"{yol}: karar ve revizyon boş (karar satırı yok)");
        receiptReverted.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.Reverted,
            TxId = (Guid?)receiptTx.Id,
            PaymentId = (Guid?)receipt.Id,
            WpfCustomerId = (Guid?)customer,
            ReasonCode = nameof(BankRevertReason.Other),
        }, yol);
        RevertDetailsOf(receiptReverted).Should().BeEquivalentTo(new RevertEventDetails(null, null, "pending", "revert",
            [new RevertEventAllocation(receiptAllocation.Id, receiptAllocation.ExpectationId, receiptAllocation.Amount)],
            [receiptStep.Id], [], false, false, false), yol);
        (await WithDbAsync(db => db.PaymentMatches.AsNoTracking()
                .AnyAsync(m => m.BankTransactionId == bankTx.Id || m.BankTransactionId == receiptTx.Id)))
            .Should().BeFalse($"{yol}: karar satırı yazılmaz");
    }

    /// <summary>Öğretilen çift (tasarım §11.2, §2.5, §2.6; Karar 15): "Evet"in öğrettiği <c>BankConfirm</c> çifti
    /// (<c>SourceBankTransactionId</c> bu hareket) 180. günde hareketle silinmez (FK yok, süresi 12 ay). Hareketi silinmiş onayın geri
    /// alması onu imha kaydıyla siler (hedef <c>CustomerIbanMemories</c>, tetik <c>retention</c>, ölçüt "geri alma, öğreten havale
    /// silinmiş", yapan geri almanın imha yapanı), özeti <c>Disputed</c> olur (<c>Shared</c> ve son havale aynı). Olay özet taşımaz.</summary>
    [Fact]
    public async Task Ogretilen_cift_imha_kaydiyla_silinir_Disputed()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var hash = NewHash();
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), row: m => Propose(m, customer),
            shape: Iban(hash));
        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));
        (await BondsAsync(license, hash)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            WpfCustomerId = customer, LearnedFrom = IbanMemorySource.BankConfirm, SourceBankTransactionId = (Guid?)tx.Id,
        }, "ön koşul: Evet çifti öğretti");
        var stateBefore = (await IbanStateAsync(license, hash))!;
        stateBefore.Disputed.Should().BeFalse("ön koşul");
        await DeleteTransactionsAsync("180-gun", license, tx);
        (await BondsAsync(license, hash)).Should().ContainSingle("ön koşul: öğretilen çift hareketle silinmez (FK yok)");
        var destructionActor = $"actor-{Guid.NewGuid():N}";

        var reply = await RevertDirectAsync(license, tx.Id, BankRevertReason.WrongCustomer, Guid.NewGuid(), destructionActor);

        reply.Should().BeEquivalentTo(new
        {
            Kind = BankDecisionReplyKind.Ok, Decision = (PaymentMatchDecision?)null, DecisionRevision = (int?)null,
            PaymentStatus = (PaymentStatus?)PaymentStatus.Rejected, DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Panel,
            Replayed = false,
        }, "karar satırı yok: karar ve revizyon boş, yüzey geri alanınki");
        (await BondsAsync(license, hash)).Should().BeEmpty("öğretilen çift imha kaydıyla silinir");
        (await DestructionsAsync(license)).Where(d => d.Target == "CustomerIbanMemories")
            .Select(d => (d.Action, d.RowCount, d.Criterion, d.Trigger, d.Actor))
            .Should().Equal(new[]
            {
                (DataDestruction.Actions.Deleted, 1, "geri alma, öğreten havale silinmiş", DataDestruction.Triggers.Retention,
                    destructionActor),
            }, "öğreten havale silinmiş: silme saklama gerekçeli imhadır");
        (await IbanStateAsync(license, hash)).Should().BeEquivalentTo(new
        {
            Disputed = true, stateBefore.Shared, stateBefore.LastTransferAt,
        }, "özeti Disputed olur; Shared ve son havale aynı");
        var reverted = (await EventsAsync(tx.Id)).Last();
        reverted.Action.Should().Be(BankDecisionActions.Reverted);
        reverted.DetailsJson.Should().NotContain(hash, "olaya özet yazılmaz (§2.6)");
    }

    /// <summary>Tazelenen çift (tasarım §11.2, §2.5; Karar 15): gölgede öğrenilmiş çift (<c>HumanApproval</c>, öğreten başka havale)
    /// "Evet"le <c>BankConfirm</c>'e yükselir ve tazelenir; olayın <c>memoryId</c>'si o çifttir. 180. gün "Evet"in hareketini siler, bu
    /// hareketin öğrettiği çift yoktur. Geri alma: <c>memoryId</c>'deki çift duruyorsa yalnız özeti <c>Disputed</c> olur, çift geri
    /// sarılmaz ve silinmez (<c>LearnedFrom</c>, süre, öğreten havale aynı), imha kaydı yok. <c>memoryId</c> kalıcı işaretçi değildir: çift
    /// silinmişse (KVKK) ya da birleştirmenin tekilleştirmesiyle Id'si değişmişse (kopyanın çifti düşer, asıl kayıttaki başka çift
    /// kalır) özet bilinmez, geri alma düşmeden geçer, <c>Disputed</c> yazılmaz, kalan çifte dokunulmaz.</summary>
    [Fact]
    public async Task Tazelenen_cift_olayin_memoryIdsinden_Disputed_geri_sarilmaz_ikisi_de_yoksa_gecer()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;

        async Task<(BankTransaction Tx, string Hash, Guid Bond, Guid Older)> RefreshedAsync(int hoursAgo)
        {
            var customer = await AddCustomerAsync(license);
            var hash = NewHash();
            var older = await AddTransferAsync(license, PaymentMatchDecision.None, now.AddDays(-20),
                row: m => DecideManually(m, customer, now.AddDays(-20)), shape: Iban(hash));
            var bond = await AddBondAsync(license, customer, hash, IbanMemorySource.HumanApproval, older.Id, older.OccurredAt,
                older.OccurredAt);
            var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-hoursAgo),
                row: m => Propose(m, customer), shape: Iban(hash));
            await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));
            (await BondsAsync(license, hash)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                Id = bond, LearnedFrom = IbanMemorySource.BankConfirm, SourceBankTransactionId = (Guid?)older.Id,
                LastConfirmedAt = (DateTimeOffset?)tx.OccurredAt,
            }, "ön koşul: Evet gölgedeki çifti yükseltti ve tazeledi");
            MemoryIdOf((await EventsAsync(tx.Id)).Single()).Should().Be(bond, "ön koşul: olayın memoryId'si tazelenen çift");
            (await IbanStateAsync(license, hash))!.Disputed.Should().BeFalse("ön koşul");
            return (tx, hash, bond, older.Id);
        }

        var kept = await RefreshedAsync(4);
        var purged = await RefreshedAsync(3);
        var merged = await RefreshedAsync(2);
        await DeleteTransactionsAsync("180-gun", license, kept.Tx, purged.Tx, merged.Tx);
        // KVKK silmesi bir çifti siler; birleştirmenin tekilleştirmesi kopyanın çiftini düşürür, asıl kayıttaki eski çift kalır.
        await WithDbAsync(async db =>
        {
            db.CustomerIbanMemories.RemoveRange(await db.CustomerIbanMemories
                .Where(m => m.Id == purged.Bond || m.Id == merged.Bond).ToListAsync());
            await db.SaveChangesAsync();
        });
        var canonical = await AddCustomerAsync(license);
        var survivor = await AddBondAsync(license, canonical, merged.Hash, IbanMemorySource.ManualMatch, null, now.AddDays(-40),
            now.AddDays(-40));
        var keptBefore = (await BondsAsync(license, kept.Hash)).Single();
        var survivorBefore = (await BondsAsync(license, merged.Hash)).Single();
        var purgedStateBefore = (await IbanStateAsync(license, purged.Hash))!;
        var mergedStateBefore = (await IbanStateAsync(license, merged.Hash))!;

        foreach (var (why, tx) in new[] { ("duran çift", kept.Tx), ("silinmiş çift", purged.Tx), ("Id'si değişen çift", merged.Tx) })
            (await RevertOkAsync(tenant.Client, tx.Id, MissingRevertBody("wrong-customer")))
                .Should().Be(new BankRevertResultDto(null, null, "rejected", false, false, false), why);

        (await BondsAsync(license, kept.Hash)).Should().ContainSingle().Which.Should().BeEquivalentTo(keptBefore,
            "çift geri sarılmaz ve silinmez: LearnedFrom, süre ve öğreten havale aynı");
        keptBefore.SourceBankTransactionId.Should().Be(kept.Older);
        (await IbanStateAsync(license, kept.Hash))!.Disputed.Should().BeTrue("memoryId'deki çiftin özeti Disputed");
        (await IbanStateAsync(license, purged.Hash)).Should().BeEquivalentTo(purgedStateBefore, o => o.Excluding(s => s.License),
            "çift yok: özet bilinmez, Disputed yazılmaz");
        (await IbanStateAsync(license, merged.Hash)).Should().BeEquivalentTo(mergedStateBefore, o => o.Excluding(s => s.License),
            "memoryId kalıcı işaretçi değil: Id'si değişen çift bulunmaz, Disputed yazılmaz");
        (await BondsAsync(license, merged.Hash)).Should().ContainSingle().Which.Should().BeEquivalentTo(survivorBefore,
            "asıl kayıttaki çifte dokunulmaz");
        survivorBefore.Id.Should().Be(survivor);
        (await DestructionsAsync(license)).Where(d => d.Target == "CustomerIbanMemories")
            .Should().BeEmpty("bu hareketlerin öğrettiği çift yok: imha kaydı yok");
    }

    /// <summary>Hareketsiz yolda kaybeden ve aynı <c>requestId</c> (tasarım §6, §11.2; Karar 15, S3a Karar 6'nın sırası): banka satırı
    /// ve "Evet" dekontu, hareketleri silinmiş. İlk geri alma 200 (karar ve revizyon boş; banka satırında <c>PaymentRejected</c>
    /// etiketi, "Evet" dekontunda yok). Aynı <c>requestId</c> yinelenince ilk yanıt (olaydan), gövde farklı olsa da; ikinci olay, etiket
    /// ve yazım yok. Başka <c>requestId</c> kaybedendir: ödeme artık onaylı değil ("Evet" dekontu hareket bağını da kaybetti), hareketin
    /// son <c>Reverted</c> olayı bulunur: 409 <c>already-decided</c> (karar ve revizyon boş, yüzey ve an olaydan). Onayı ve
    /// <c>Reverted</c> olayı olmayan silinmiş hareket de, bilinmeyen hareket de 404, yazımsız (prod'un bugünkü hâli: banka kaynaklı ödeme
    /// ve <c>Reverted</c> olayı yok).</summary>
    [Fact]
    public async Task Hareketsiz_yolda_kaybeden_already_decided_ayni_requestId_ilk_yanit()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var label = await AddLabelRuleAsync(license, WaLabelEvent.PaymentRejected);
        var customerPhone = TestPhone.NewE164();
        var customer = await AddCustomerAsync(license, shape: c => c.Phone = customerPhone);
        var conversation = await AddConversationAsync(license, customerPhone);
        var bankTx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), row: m => Propose(m, customer));
        var receiptTx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2),
            row: m => Propose(m, customer));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-2.5), customer: customer);
        var unapproved = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1),
            row: m => Propose(m, customer));
        await ConfirmOkAsync(tenant.Client, bankTx.Id, ConfirmBody(customer, 1));
        await ConfirmOkAsync(tenant.Client, receiptTx.Id, ConfirmBody(customer, 1, receipt: receipt.Id, receiptStatus: "pending"));
        var bank = (await BankPaymentsAsync(bankTx.Id)).Should().ContainSingle().Subject;
        await DeleteTransactionsAsync("180-gun", license, bankTx, receiptTx, unapproved);

        foreach (var (why, tx, paymentId, status, labelled) in new[]
                 {
                     ("banka satırı", bankTx, bank.Id, "rejected", true), ("Evet dekontu", receiptTx, receipt.Id, "pending", false),
                 })
        {
            var requestId = Guid.NewGuid();
            var first = await RevertOkAsync(tenant.Client, tx.Id, MissingRevertBody("wrong-customer", requestId));
            first.Should().Be(new BankRevertResultDto(null, null, status, false, false, false), why);
            (await LabelsAsync(conversation)).Should().Equal(labelled ? new[] { label } : Array.Empty<Guid>(),
                $"{why}: etiket yalnız banka satırında");
            await RemoveLabelsAsync(conversation);
            var payment = await PaymentAsync(paymentId);

            (await RevertOkAsync(tenant.Client, tx.Id, MissingRevertBody("wrong-customer", requestId)))
                .Should().Be(first, $"{why}: yinelenen istek ilk yanıtı alır");
            (await RevertOkAsync(tenant.Client, tx.Id, MissingRevertBody("other", requestId), WpfUserAgent))
                .Should().Be(first, $"{why}: olay ödemeden sonra okunur, gövde farklı olsa da ilk yanıt");

            var reverted = (await EventsAsync(tx.Id)).Where(e => e.Action == BankDecisionActions.Reverted)
                .Should().ContainSingle($"{why}: ikinci olay yok").Subject;
            (await LabelsAsync(conversation)).Should().BeEmpty($"{why}: yinelenen istek etiket koşmaz");
            (await PaymentAsync(paymentId)).Should().BeEquivalentTo(payment, o => o.Excluding(p => p.License), $"{why}: yazım yok");

            var conflict = await ExpectRevertProblemAsync(tenant.Client, tx.Id, MissingRevertBody("other"), HttpStatusCode.Conflict,
                "already-decided", $"{why}: başka requestId kaybedendir");
            conflict.GetProperty("decision").ValueKind.Should().Be(JsonValueKind.Null, $"{why}: karar satırı yok");
            conflict.GetProperty("decisionRevision").ValueKind.Should().Be(JsonValueKind.Null, why);
            (conflict.GetProperty("decidedVia").GetString(), conflict.GetProperty("decidedAt").GetDateTimeOffset())
                .Should().Be(("panel", reverted.CreatedAt), $"{why}: yüzey ve an son Reverted olayından");
        }

        foreach (var (why, txId) in new[] { ("onayı olmayan silinmiş hareket", unapproved.Id), ("bilinmeyen hareket", Guid.NewGuid()) })
        {
            (await RevertRawAsync(tenant.Client, txId, MissingRevertBody("other"))).StatusCode
                .Should().Be(HttpStatusCode.NotFound, why);
            (await EventsAsync(txId)).Should().BeEmpty($"{why}: yazım yok");
        }
    }

    /// <summary>Hareketi silinmiş <c>ClosedByReceipt</c> (tasarım §11.2: "bağının kaldırılacak bir şeyi kalmaz"): "Bu dekontun havalesi"
    /// ile kapanmış havalenin hareketi silinince karar satırıyla bağ da gider; dekont banka kaynaklı değildir (onayı
    /// <c>ReceiptHuman</c>, harekete bağlanmaz) ve <c>Reverted</c> olayı yoktur: geri alma 404, revizyonlu istekte de. Dekonta ve olaylara
    /// dokunulmaz.</summary>
    [Fact]
    public async Task Hareketi_silinmis_ClosedByReceipt_404()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), row: m => Propose(m, customer));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Approved, now.AddHours(-3), customer: customer);
        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, receipt: receipt.Id, receiptStatus: "approved"));
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.ClosedByReceipt, PaymentId = (Guid?)receipt.Id,
        }, "ön koşul: Bu dekontun havalesi");
        var receiptBefore = await PaymentAsync(receipt.Id);
        var eventsBefore = await EventsAsync(tx.Id);
        await DeleteTransactionsAsync("180-gun", license, tx);

        (await RevertRawAsync(tenant.Client, tx.Id, MissingRevertBody("other"))).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "kaldırılacak bağ kalmadı");
        (await RevertRawAsync(tenant.Client, tx.Id, RevertBody("other", 2))).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "revizyonlu istekte de");

        (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(receiptBefore, o => o.Excluding(p => p.License),
            "dekontun onayına dokunulmaz");
        (await EventsAsync(tx.Id)).Should().BeEquivalentTo(eventsBefore, "Reverted olayı yazılmaz");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Tenant(HttpClient Client, Guid CustomerId);

    private async Task<Tenant> TenantAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        return new Tenant(client, customerId);
    }

    /// <summary>Kiracının verilen roldeki operatörünü açar; jetonunu taşıyan istemciyi ve operatör Id'sini döner. Giriş bilgisi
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

    /// <summary>Kiracının lisansı (kaydeder). Banka lisansı (varsayılan) <c>enabled</c>'dır: geçerli, soru bayrağı açık, <c>Since</c>
    /// üç gün önce, eşleştirmeye açık bağlantı. <paramref name="bank"/> yanlışsa bağlantısız ve <c>Since</c>'siz (banka lisansı
    /// değil).</summary>
    private async Task<Guid> AddLicenseAsync(Guid customerId, bool bank = true)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"LDK-GERI-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = bank,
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

    /// <summary>Lisansı verilen hâle getirir (kaydeder): <c>stopped</c> bağlantıyı durdurur, <c>off</c> bayrağı kapatır
    /// (<c>Since</c> ve bağlantı kalır); <c>enabled</c>'da dokunmaz. Beklenen hâli döner.</summary>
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

    /// <summary>Müşteri kaydı (kaydeder): üretilmiş kullanıcı adı; <paramref name="shape"/> telefon gibi alanları verir.</summary>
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
            Layer = PaymentMatchLayer.None, Decision = decision, DecisionRevision = decision == PaymentMatchDecision.None ? 0 : 1,
            DecidedVia = decision == PaymentMatchDecision.None ? null : BankDecisionSurface.Sink,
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

    /// <summary>Yönetici elle kararı (dekontsuz): gerçek müşteri, karar anı ve IBAN doğrulama işareti (havalenin işlem anı).</summary>
    private static void DecideManually(PaymentMatch m, Guid customer, DateTimeOffset occurredAt)
    {
        m.ActualWpfCustomerId = customer;
        m.DecidedAt = occurredAt.AddMinutes(20);
        m.IbanConfirmedAt = occurredAt;
        m.Status = PaymentMatchStatus.ManualOnly;
    }

    /// <summary>Üretilmiş IBAN özeti (64 hex).</summary>
    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Hareketin karşı IBAN'ı: özet ve maskeli biçim (üretilir), özet geçerli IBAN'dan.</summary>
    private static Action<BankTransaction> Iban(string hash) => t =>
    {
        t.CounterpartyIbanHash = hash;
        t.CounterpartyIbanHashValid = true;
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

    /// <summary>Yayının kira kapsamı (<c>session:</c> + "N" hex).</summary>
    private static string SessionScope(Guid stream) => $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";

    /// <summary>Teslim edilmiş kira (kaydeder): kişi tek kayıt, istenen Σ fiyat, sürüm 1.</summary>
    private Task<Guid> AddLeaseAsync(Guid license, Guid customer, Guid stream, IReadOnlyList<Guid> orders, DateTimeOffset at) =>
        AddRecordAsync(license, customer, SessionScope(stream), orders, at);

    /// <summary>Kira kaydı (kaydeder): sahip <paramref name="owner"/>, üyeler verilmezse yalnız sahip; istekte kargo kapalı, istenen
    /// Σ fiyat (sipariş yoksa 100), istekteki fiyatlar siparişlerin bugünkü fiyatı; sürüm 1, hâl <paramref name="state"/>.</summary>
    private async Task<Guid> AddRecordAsync(Guid license, Guid owner, string scope, IReadOnlyList<Guid> orders, DateTimeOffset at,
        PaymentRequestState state = PaymentRequestState.Delivered, IReadOnlyList<Guid>? members = null)
    {
        var id = Guid.NewGuid();
        var hex = owner.ToString("N");
        var personKey = PaymentPersonKey.ForCanonical(owner, null);
        await WithDbAsync(async db =>
        {
            var prices = await db.Orders.Where(o => orders.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Price);
            var total = prices.Count == 0 ? 100m : prices.Values.Sum();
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

    /// <summary>Kaydın düz dekont onayıyla (<c>ReceiptHuman</c>) yazılmış, geri alınmamış tahsisi ve ödemesi (kaydeder): dekontun
    /// tutarı <paramref name="paymentAmount"/>, tahsisi <paramref name="allocated"/> (artan yazılmaz). Ödemenin Id'si döner.</summary>
    private async Task<Guid> AllocateReceiptAsync(Guid license, Guid record, Guid customer, decimal paymentAmount, decimal allocated,
        DateTimeOffset at)
    {
        var paymentId = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Payments.Add(new Payment
            {
                Id = paymentId, LicenseId = license, WpfCustomerId = customer, Amount = paymentAmount, PaidAt = at,
                ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved,
                ApprovalSource = PaymentApprovalSource.ReceiptHuman, ApprovedAt = at, CreatedAt = at, UpdatedAt = at,
            });
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = license, PaymentId = paymentId, ExpectationId = record,
                Kind = PaymentAllocationKind.Payment, Amount = allocated, CreatedAt = at,
            });
            await db.SaveChangesAsync();
        });
        return paymentId;
    }

    /// <summary>Var olan dekontun geri alınmamış tahsisi (kaydeder; dekont onayının tahsisi gibi); tahsisin Id'si döner.</summary>
    private async Task<Guid> AllocateExistingReceiptAsync(Guid license, Guid receipt, Guid record, decimal amount,
        DateTimeOffset at)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = id, LicenseId = license, PaymentId = receipt, ExpectationId = record, Kind = PaymentAllocationKind.Payment,
                Amount = amount, CreatedAt = at,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Dekont (kaydeder): durum, ödeme anı ve tutar; müşteri ve shopper verilmezse bilinmeyen. Onaylı dekont bugünkü düz
    /// onayın damgasıyla (kaynak <c>ReceiptHuman</c>), reddedilmiş dekont ret anı ve verilen gerekçeyle (insanın reddi).</summary>
    private async Task<Payment> AddReceiptAsync(Guid license, PaymentStatus status, DateTimeOffset paidAt, decimal amount = 100m,
        Guid? customer = null, Guid? shopper = null, string? rejectReason = null, string payerName = "")
    {
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
            Status = status, WpfCustomerId = customer, ShopperId = shopper, PayerName = payerName,
            ApprovalSource = status == PaymentStatus.Approved ? PaymentApprovalSource.ReceiptHuman : null,
            ApprovedAt = status == PaymentStatus.Approved ? paidAt.AddMinutes(30) : null,
            RejectedAt = status == PaymentStatus.Rejected ? paidAt.AddMinutes(30) : null,
            RejectReason = status == PaymentStatus.Rejected ? rejectReason : null,
            CreatedAt = paidAt, UpdatedAt = paidAt.AddMinutes(30),
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>Otomatik onayın banka satırı (kaydeder; S6'nın yazımı burada tohumlanır) ve satırın ödeme bağı.</summary>
    private async Task<Payment> AddBankPaymentAsync(Guid license, BankTransaction tx, Guid customer, PaymentApprovalSource source,
        DateTimeOffset approvedAt)
    {
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
            ApprovalSource = source, Amount = tx.Amount, PaidAt = tx.OccurredAt, PayerName = "", ReferansNo = $"bank:{tx.Id:N}:1",
            WpfCustomerId = customer, BankTransactionId = tx.Id, ApprovedAt = approvedAt, CreatedAt = approvedAt,
            UpdatedAt = approvedAt,
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(payment);
            (await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == tx.Id)).PaymentId = payment.Id;
            await db.SaveChangesAsync();
        });
        return payment;
    }

    /// <summary>Onayın anlarını geriye çeker (kaydeder): banka ödemesinin <c>ApprovedAt</c>'i (verilmişse) ve karar satırının
    /// <c>DecidedAt</c>'i.</summary>
    private Task ShiftApprovalAsync(Guid txId, DateTimeOffset? approvedAt, DateTimeOffset decidedAt) =>
        WithDbAsync(async db =>
        {
            var row = await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == txId);
            row.DecidedAt = decidedAt;
            if (approvedAt is { } at)
                (await db.Payments.SingleAsync(p => p.Id == row.PaymentId)).ApprovedAt = at;
            await db.SaveChangesAsync();
        });

    /// <summary>Hareketleri üretimin silme yollarıyla siler (S3b planı Görev 13; tasarım §11.2, §12), işler üretimin DI'ından ve
    /// kodları değişmeden: <c>180-gun</c> saklama işi (hareketlerin işlem ve çekim anı 181 gün geriye çekilir; iş bütün lisanslarda
    /// koşar, bu sınıfın öbür hareketleri 180 günden yenidir), <c>hesap-reddi</c> hareketlerin hesabının (Obifin hesabı 1, tohumların
    /// hesabı) reddi, <c>kaldir-ve-sil</c> yöneticinin "Kaldır ve sil"i (Testing'de Obifin'e ulaşılamaz, yerel silme yine yapılır). Sonra
    /// hareketler ve karar satırları yoktur (ön koşul iddia edilir).</summary>
    private async Task DeleteTransactionsAsync(string yol, Guid license, params BankTransaction[] transactions)
    {
        var ids = transactions.Select(t => t.Id).ToList();
        var admin = $"yonetici-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var services = scope.ServiceProvider;
            switch (yol)
            {
                case "180-gun":
                    var expired = DateTimeOffset.UtcNow.AddDays(-181);
                    await WithDbAsync(async db =>
                    {
                        foreach (var tx in await db.BankTransactions.Where(t => ids.Contains(t.Id)).ToListAsync())
                            (tx.OccurredAt, tx.FetchedAt) = (expired, expired);
                        await db.SaveChangesAsync();
                    });
                    await services.GetRequiredService<BankDataRetentionJob>().RunAsync(CancellationToken.None);
                    break;
                case "hesap-reddi":
                    var account = Guid.NewGuid();
                    await WithDbAsync(async db =>
                    {
                        db.BankAccounts.Add(new BankAccount
                        {
                            Id = account, LicenseId = license, ObifinAccountId = 1, BankaKodu = "qnb", IbanMasked = "?",
                            Currency = "TL", RefreshedAt = DateTimeOffset.UtcNow,
                        });
                        await db.SaveChangesAsync();
                    });
                    await services.GetRequiredService<BankConnectionTerminator>().RejectAccountAsync(account, admin,
                        CancellationToken.None);
                    break;
                case "kaldir-ve-sil":
                    await services.GetRequiredService<BankConnectionTerminator>().RemoveAndDeleteAsync(license,
                        DataDestruction.Triggers.AdminRemove, admin, CancellationToken.None);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(yol), yol, "Bilinmeyen silme yolu.");
            }
        }
        (await WithDbAsync(db => db.BankTransactions.AsNoTracking().CountAsync(t => ids.Contains(t.Id))))
            .Should().Be(0, $"ön koşul: {yol} hareketleri sildi");
        (await WithDbAsync(db => db.PaymentMatches.AsNoTracking().CountAsync(m => ids.Contains(m.BankTransactionId))))
            .Should().Be(0, $"ön koşul: {yol} karar satırlarını sildi");
    }

    /// <summary>Karar servisinin geri alması, uç olmadan, kendi kapsamında (sahip, panel), revizyonsuz; imha kaydının yapanı
    /// verilir.</summary>
    private async Task<BankRevertReply> RevertDirectAsync(Guid license, Guid txId, BankRevertReason reason, Guid requestId,
        string destructionActor)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().RevertAsync(license, txId, reason,
            revision: null, requestId, new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), destructionActor,
            CancellationToken.None);
    }

    /// <summary>Karar olayının <c>DetailsJson</c>'ındaki <c>memoryId</c> ("Evet"in <c>Confirmed</c>'ı, Karar 26).</summary>
    private static Guid? MemoryIdOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var memoryId = document.RootElement.GetProperty("memoryId");
        return memoryId.ValueKind == JsonValueKind.Null ? null : memoryId.GetGuid();
    }

    private Task<Payment> PaymentAsync(Guid paymentId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId));

    /// <summary>Dekontun açık gap'i (kaydeder); Id'si döner.</summary>
    private async Task<Guid> AddGapAsync(Guid license, Guid paymentId)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.PaymentMatchGaps.Add(new PaymentMatchGap
            {
                Id = id, LicenseId = license, PaymentId = paymentId, Reason = PaymentMatchGapReason.NoCandidate,
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private Task<PaymentMatchGap> GapAsync(Guid gapId) =>
        WithDbAsync(db => db.PaymentMatchGaps.AsNoTracking().SingleAsync(g => g.Id == gapId));

    /// <summary>Müşterinin shopper'ı ve lisanstaki bağlantısı (kaydeder). Telefon üretilir, doğrulanmamış. Shopper'ın Id'si döner.</summary>
    private async Task<Guid> AddShopperLinkAsync(Guid license, Guid customer)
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
                Username = $"u_{shopper.Id:N}", WpfCustomerId = customer, JoinedAt = now.AddDays(-2),
            });
            await db.SaveChangesAsync();
        });
        return shopper.Id;
    }

    private Task<string> ShopperPhoneAsync(Guid shopper) =>
        WithDbAsync(db => db.Shoppers.AsNoTracking().Where(s => s.Id == shopper).Select(s => s.Phone).SingleAsync());

    private Task<PaymentMatch> RowAsync(Guid txId) =>
        WithDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId));

    /// <summary>Hareketin olayları, an (eşitlikte Id) sırasıyla.</summary>
    private Task<List<BankDecisionEvent>> EventsAsync(Guid txId) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.TxId == txId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync());

    /// <summary>Hareketi onaylatan banka satırları (<c>Source = Bank</c>).</summary>
    private Task<List<Payment>> BankPaymentsAsync(Guid txId) =>
        WithDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == txId && p.Source == PaymentSource.Bank).ToListAsync());

    /// <summary>Ödemenin shopper push'ları (<c>data.paymentId</c>).</summary>
    private List<RecordingNotificationSender.ShopperNotification> PushesFor(Guid paymentId) =>
        _factory.Push.SentToShoppers
            .Where(n => n.Data is { } data && data.TryGetValue("paymentId", out var id) && id == paymentId.ToString())
            .ToList();

    /// <summary>Kuyruktaki kargo koşucusu işlerinin (<c>PaymentShipmentStepJob.RunStepsAsync</c>) adım Id'leri, iş başına bir dizi:
    /// verilen adımlardan birini taşıyanlar ve boş diziler (tetik boş listeyi kuyruklamaz; boş iş adımsız geri almanın ya da bağ
    /// kaldırmanın sızıntısı olurdu). Sınıfın öbür testlerinin işleri aynı depodadır (Hangfire sunucusu yok, iş koşmaz): adım
    /// Id'leriyle ayrılır.</summary>
    private List<Guid[]> StepRuns(IReadOnlyCollection<Guid> stepIds)
    {
        var monitoring = _factory.Services.GetRequiredService<JobStorage>().GetMonitoringApi();
        return monitoring.EnqueuedJobs("default", 0, 1000)
            .Select(j => j.Value.Job)
            .Where(job => job is not null && job.Type == typeof(PaymentShipmentStepJob)
                          && job.Method.Name == nameof(PaymentShipmentStepJob.RunStepsAsync))
            .Select(job => (Guid[])job.Args[0])
            .Where(ids => ids.Length == 0 || ids.Any(stepIds.Contains))
            .ToList();
    }

    /// <summary><c>Reverted</c> olayının <c>DetailsJson</c>'ı (S3b planı Görev 12; S3d planı Görev 8 <c>recipientPaysFlagSet</c>'i
    /// ekler): anahtarlar planın sırasıyla sabit.</summary>
    private static RevertEventDetails RevertDetailsOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("decision", "decisionRevision", "paymentStatus", "kind",
            "allocations", "steps", "reopenedReceipts", "shipmentDecisionKept", "shipped", "recipientPaysFlagSet");
        root.GetProperty("allocations").EnumerateArray()
            .All(a => a.EnumerateObject().Select(p => p.Name).SequenceEqual(new[] { "id", "expectationId", "amount" }))
            .Should().BeTrue("tahsis öğesi {id, expectationId, amount}");
        return new RevertEventDetails(
            root.GetProperty("decision").GetString(),
            root.GetProperty("decisionRevision").ValueKind == JsonValueKind.Null
                ? null : root.GetProperty("decisionRevision").GetInt32(),
            root.GetProperty("paymentStatus").GetString(),
            root.GetProperty("kind").GetString(),
            root.GetProperty("allocations").EnumerateArray()
                .Select(a => new RevertEventAllocation(a.GetProperty("id").GetGuid(), a.GetProperty("expectationId").GetGuid(),
                    a.GetProperty("amount").GetDecimal()))
                .ToList(),
            root.GetProperty("steps").EnumerateArray().Select(s => s.GetGuid()).ToList(),
            root.GetProperty("reopenedReceipts").EnumerateArray().Select(s => s.GetGuid()).ToList(),
            root.GetProperty("shipmentDecisionKept").GetBoolean(),
            root.GetProperty("shipped").GetBoolean(),
            root.GetProperty("recipientPaysFlagSet").GetBoolean());
    }

    private sealed record RevertEventAllocation(Guid Id, Guid ExpectationId, decimal Amount);

    private sealed record RevertEventDetails(
        string? Decision,
        int? DecisionRevision,
        string? PaymentStatus,
        string? Kind,
        IReadOnlyList<RevertEventAllocation> Allocations,
        IReadOnlyList<Guid> Steps,
        IReadOnlyList<Guid> ReopenedReceipts,
        bool ShipmentDecisionKept,
        bool Shipped,
        bool RecipientPaysFlagSet);

    /// <summary>Geri alma yanıtının beklenen kargo alanları (<see cref="SeedShippingDecisionAsync"/>).</summary>
    private sealed record ExpectedShipping(bool Kept, bool Shipped, bool FlagSet);

    /// <summary>
    /// <see cref="Kargo_adimlari_Reverting_yanit_kargo_alanlari"/>'nın tohumu (kaydeder): adımın hâli ve kararı (deneme 2, sıradaki
    /// deneme üç saat sonra, jeton 4); saklı kararsız vakalarda müşterinin dosyası, siparişlerin ve satırların bağı (komut damgası bağ
    /// anı) ve kararın bıraktığı dosya hâli; kararın kaydı decide'ın <c>ShipmentDecided</c>'ı ya da koşucunun
    /// <c>ShipmentDecisionApplied</c>'ı (<c>{decision, effects}</c>, <c>recipient-pays</c>'te <c>recipientPaysFlagBefore</c>;
    /// Karar 17 a, d), sonra masaüstünün dokunuşu. Yanıtın beklenen üç alanını döner.
    /// </summary>
    private async Task<ExpectedShipping> SeedShippingDecisionAsync(Guid license, Guid customer, PaymentShipmentStep step,
        string vaka, DateTimeOffset now)
    {
        var boundAt = now.AddMinutes(-50);
        var decidedAt = now.AddMinutes(-40);
        var touchedAt = now.AddMinutes(-30);
        var file = Guid.NewGuid();
        var stored = vaka is "sakli" or "recipient-pays-sakli";
        var decision = vaka switch
        {
            "ship-now" => PaymentShipmentStepDecision.ShipNow,
            "recipient-pays-uygulanmis" or "recipient-pays-sakli" or "recipient-pays-bayrak-acikti" =>
                PaymentShipmentStepDecision.RecipientPays,
            _ => PaymentShipmentStepDecision.Hold,
        };
        var bound = new ShipmentFileState(ShipmentStatus.Pending, null, boundAt);
        var decidedState = decision switch
        {
            PaymentShipmentStepDecision.ShipNow => new ShipmentFileState(ShipmentStatus.Shipped, null, decidedAt),
            PaymentShipmentStepDecision.RecipientPays => new ShipmentFileState(ShipmentStatus.RecipientPays, null, decidedAt),
            _ => new ShipmentFileState(ShipmentStatus.Held, decidedAt, decidedAt),
        };
        var applied = new ShipmentEffect(file, bound, decidedState);
        await WithDbAsync(async db =>
        {
            var tracked = await db.PaymentShipmentSteps.Include(s => s.Orders).SingleAsync(s => s.Id == step.Id);
            tracked.Decision = decision;
            tracked.Attempts = 2;
            tracked.NextAttemptAt = now.AddHours(3);
            tracked.Version = 4;
            tracked.State = stored ? PaymentShipmentStepState.Waiting : PaymentShipmentStepState.Bound;
            tracked.Reason = vaka switch
            {
                "sakli" => PaymentShipmentStepReason.SessionLive,
                "recipient-pays-sakli" => PaymentShipmentStepReason.ModeOff,
                _ => null,
            };
            if (!stored)
            {
                var final = vaka switch
                {
                    "sonradan-karar" => decidedState with { Status = ShipmentStatus.RecipientPays, CommandedAt = touchedAt },
                    "sonradan-bag" => decidedState with { CommandedAt = touchedAt },
                    _ => decidedState,
                };
                db.Shipments.Add(new Shipment
                {
                    Id = file, LicenseId = license, CustomerId = customer.ToString("N"), Status = final.Status,
                    CumulativeAmount = 300m, CreatedAt = boundAt, UpdatedAt = touchedAt, HeldAt = final.HeldAt,
                    ShippedAt = final.Status == ShipmentStatus.Shipped ? decidedAt : null, AmountDerivedAt = boundAt,
                    CommandedAt = final.CommandedAt, Version = 3,
                });
                var orderIds = tracked.Orders.Select(o => o.OrderId).ToList();
                foreach (var order in await db.Orders.Where(o => orderIds.Contains(o.Id)).ToListAsync())
                {
                    order.ShipmentId = file;
                    order.ShipmentSetAt = boundAt;
                }
                foreach (var row in tracked.Orders)
                {
                    row.BoundShipmentId = file;
                    row.BoundSetAt = boundAt;
                }
            }

            var wire = PaymentShipmentStepRules.Wire(decision);
            switch (vaka)
            {
                case "kayitli-dokunulmamis" or "sonradan-bag" or "ship-now":
                    db.BankDecisionEvents.Add(ShippingEvent(license, step, BankDecisionActions.ShipmentDecided, decidedAt,
                        new { decision = wire, effects = ShipmentDecisionEffects.ToDetails([applied]) }));
                    break;
                case "sonradan-karar":
                    db.BankDecisionEvents.Add(ShippingEvent(license, step, BankDecisionActions.ShipmentDecisionApplied, decidedAt,
                        new { decision = wire, effects = ShipmentDecisionEffects.ToDetails([applied]) }));
                    break;
                case "sakli":
                    db.BankDecisionEvents.Add(ShippingEvent(license, step, BankDecisionActions.ShipmentDecided, decidedAt,
                        new { decision = wire, effects = Array.Empty<object>() }));
                    break;
                case "recipient-pays-sakli":
                    db.BankDecisionEvents.Add(ShippingEvent(license, step, BankDecisionActions.ShipmentDecided, decidedAt,
                        new { decision = wire, effects = Array.Empty<object>(), recipientPaysFlagBefore = false }));
                    break;
                case "recipient-pays-uygulanmis":
                    // Canlı yayında saklanan karar (decide, bayrak kapalıyken), devirde koşucu uyguladı (Karar 17 a).
                    db.BankDecisionEvents.Add(ShippingEvent(license, step, BankDecisionActions.ShipmentDecided, boundAt.AddMinutes(-5),
                        new { decision = wire, effects = Array.Empty<object>(), recipientPaysFlagBefore = false }));
                    db.BankDecisionEvents.Add(ShippingEvent(license, step, BankDecisionActions.ShipmentDecisionApplied, decidedAt,
                        new { decision = wire, effects = ShipmentDecisionEffects.ToDetails([applied]) }));
                    break;
                case "recipient-pays-bayrak-acikti":
                    db.BankDecisionEvents.Add(ShippingEvent(license, step, BankDecisionActions.ShipmentDecided, decidedAt,
                        new { decision = wire, effects = ShipmentDecisionEffects.ToDetails([applied]), recipientPaysFlagBefore = true }));
                    break;
            }
            await db.SaveChangesAsync();
        });
        return vaka switch
        {
            "sonradan-karar" or "sonradan-bag" or "kayitsiz" => new ExpectedShipping(true, false, false),
            "ship-now" => new ExpectedShipping(true, true, false),
            "recipient-pays-uygulanmis" or "recipient-pays-sakli" => new ExpectedShipping(false, false, true),
            _ => new ExpectedShipping(false, false, false),
        };
    }

    /// <summary>Kargo adımının olayı (Karar 27): adım ve ödeme dolu, hareket ve müşteri boş; decide'ınki masaüstünden (sahip, istek
    /// kimliği üretilir), koşucununki <c>System</c>/<c>Runner</c>; ayrıntı Web biçiminde.</summary>
    private static BankDecisionEvent ShippingEvent(Guid license, PaymentShipmentStep step, string action, DateTimeOffset at,
        object details)
    {
        var decided = action == BankDecisionActions.ShipmentDecided;
        return new BankDecisionEvent
        {
            Id = Guid.NewGuid(), LicenseId = license, CreatedAt = at, PaymentId = step.PaymentId, StepId = step.Id,
            ActorKind = decided ? BankDecisionActorKind.Owner : BankDecisionActorKind.System,
            Surface = decided ? BankDecisionSurface.Wpf : BankDecisionSurface.Runner, Action = action,
            RequestId = decided ? Guid.NewGuid() : null, RuleVersion = BankAutoApproveRule.Version,
            DetailsJson = JsonSerializer.Serialize(details, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        };
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        var json = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }

    /// <summary>"Evet"in gövdesi: müşteri seçicinin hex'iyle, istek kimliği üretilir; <paramref name="receipt"/> dekont kolu,
    /// <paramref name="receiptStatus"/> dekontun ekranda görülen hâli.</summary>
    private static object ConfirmBody(Guid customer, int revision, IReadOnlyList<RecordToken>? requests = null,
        Guid? receipt = null, string? receiptStatus = null) =>
        new
        {
            wpfCustomerId = customer.ToString("N"),
            decisionRevision = revision,
            requestId = Guid.NewGuid(),
            receiptPaymentId = receipt,
            receiptStatus,
            paymentRequests = (requests ?? []).Select(r => new { id = r.Id, version = r.Version }).ToArray(),
        };

    private static async Task<BankDecisionResultDto> ConfirmOkAsync(HttpClient client, Guid txId, object body)
    {
        var resp = await client.PostAsJsonAsync($"{Route}/{txId}/confirm", body);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankDecisionResultDto>())!;
    }

    private static async Task<BankRequestsDto> RequestsAsync(HttpClient client, Guid txId, Guid customer)
    {
        var resp = await client.GetAsync($"{Route}/{txId}/requests?wpfCustomerId={customer:N}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankRequestsDto>())!;
    }

    /// <summary>Dekont onayı (<c>POST /api/panel/payments/{id}/approve</c>): seçim verilmezse gövdesiz; "Aynı/Ayrı ödeme" seçimi
    /// telde <c>same</c> | <c>separate</c>.</summary>
    private static Task<HttpResponseMessage> ApproveReceiptRawAsync(HttpClient client, Guid receiptId, string? choice,
        Guid? bankPaymentId) =>
        choice is null
            ? client.PostAsync($"/api/panel/payments/{receiptId}/approve", null)
            : client.PostAsJsonAsync($"/api/panel/payments/{receiptId}/approve",
                new { bankChoice = choice, bankPaymentIds = new[] { bankPaymentId!.Value } });

    /// <summary>Geri almanın gövdesi: gerekçe telde kebab, istek kimliği verilmezse üretilir.</summary>
    private static object RevertBody(string reason, int revision, Guid? requestId = null) =>
        new { reason, decisionRevision = revision, requestId = requestId ?? Guid.NewGuid() };

    /// <summary>Hareketi silinmiş onayın geri almasının gövdesi (§6: <c>decisionRevision</c> yok, jeton <c>Payment.Status</c>): gerekçe
    /// telde kebab, istek kimliği verilmezse üretilir.</summary>
    private static object MissingRevertBody(string reason, Guid? requestId = null) =>
        new { reason, requestId = requestId ?? Guid.NewGuid() };

    private static async Task<HttpResponseMessage> RevertRawAsync(HttpClient client, Guid txId, object body,
        string? userAgent = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/{txId}/revert")
        {
            Content = JsonContent.Create(body),
        };
        if (userAgent is not null) request.Headers.UserAgent.ParseAdd(userAgent);
        return await client.SendAsync(request);
    }

    private static async Task<BankRevertResultDto> RevertOkAsync(HttpClient client, Guid txId, object body,
        string? userAgent = null)
    {
        var resp = await RevertRawAsync(client, txId, body, userAgent);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankRevertResultDto>())!;
    }

    /// <summary>Geri almanın problem yanıtı: durum ve başlık beklenen, gövde (uzantılarıyla) döner.</summary>
    private static async Task<JsonElement> ExpectRevertProblemAsync(HttpClient client, Guid txId, object body,
        HttpStatusCode status, string title, string because)
    {
        var resp = await RevertRawAsync(client, txId, body);
        var json = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(status, $"{because}: {json}");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("title").GetString().Should().Be(title, $"{because}: {json}");
        return doc.RootElement.Clone();
    }
}
