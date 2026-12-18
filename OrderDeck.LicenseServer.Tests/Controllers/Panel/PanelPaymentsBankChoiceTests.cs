using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using DomainShopper = OrderDeck.LicenseServer.Domain.Shopper;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Dekont onayının Aynı/Ayrı ödeme sorusu (<c>POST /api/panel/payments/{id}/approve</c>; banka havalesi spec'i 2026-10-10 §4.4, §2.7;
/// S3b planı Görev 10, Karar 11 a-d, f-g; kontrolcü kararı K-10a), InMemory. Aynı tutarda, ±2 gün içinde, dekontun kişisinde banka
/// kaynaklı onaylı ödeme (<c>Approved</c> ∧ <c>BankHuman</c>/<c>BankAuto</c>: banka satırı ya da "Evet" dekontu) varken seçimsiz onay
/// 409 <c>bank-payment-choice-required</c> alır (aday listesiyle, ad ve IBAN'sız) ve hiçbir şey yazmaz; üç hâlde de. "Ayrı" ekranda
/// gösterilen Id'leri taşır, arada yeni aday doğduysa yine 409; "Aynı" güncel adaylardan birini taşır, dekontu sabit gerekçeyle
/// kapatır (push, etiket ve iş yok, olay iki ödemeyi bağlar). Kişi düzeyi (IG dekontu, TT havalesi) ve müşterisi bilinmeyen banka
/// ödemesinin yalnız kişisi bilinmeyen dekontta aday oluşu; gövdenin geçersiz birleşimleri (K-10a); bankasız lisansın bugünkü yolu
/// (koruma) ve yeniden denenebilir hatanın <c>not-pending</c> sayılmaması (bir kez daha, ikincide 409 <c>stale</c>); takvimin ucundaki
/// ödeme anının aday penceresini taşırmaması (inceleme bulgusu). Soru kapanışı ve dekont tahsisi
/// <see cref="Services.Payments.PaymentApprovalServiceTests"/>'te, gerçek SQL Server yarışları
/// <see cref="Services.Bank.ReceiptBankInteractionRelationalTests"/>'te. Tohumlar üretilir (kimlik, kullanıcı adı, telefon). Aday
/// sorusunu, "Ayrı"yı, "Aynı"yı ve kişi düzeyini sınayan testler önce kapının gerçek hâlini iddia eder. Yeniden deneme
/// (<c>Jeton_cakismasi_...</c>), gövde (<c>Gecersiz_secim_govdesi_...</c>) ve bayat seçim (<c>Ayri_secim_aday_kalmadiysa_...</c>)
/// testleri <c>enabled</c> lisans kursa da kapıyı iddia etmez: iddiaları hâle bağlı değildir (Aynı/Ayrı araması üç hâlde de koşar,
/// §2.7; yeniden deneme bayrağı kapalı banka lisansında da aynıdır).
/// </summary>
public sealed class PanelPaymentsBankChoiceTests : IClassFixture<PanelPaymentsBankChoiceTests.ChoiceApiFactory>
{
    private const string Route = "/api/panel/payments";
    private const string TransfersRoute = "/api/panel/bank-transfers";
    private const string Platform = "instagram";
    private const string ChoiceDetail =
        "Bu tutarda havaleyle onaylanmış ödeme var; web panelinden ya da güncel uygulamadan Aynı ödeme / Ayrı ödeme seçin.";
    private const string SameReason = "Bu ödeme banka havalesiyle zaten onaylandı";

    /// <summary>Lisansın banka hâlleri: <c>enabled</c> (bayrak, <c>Since</c>, eşleştirmeye açık bağlantı), <c>stopped</c> (bayrak açık,
    /// bağlantı durdurulmuş), <c>off</c> (bayrak kapatılmış, <c>Since</c> ve bağlantı duruyor: prod'daki banka lisansı), bankasız
    /// (bağlantısız, <c>Since</c>'siz).</summary>
    private const string Enabled = "enabled";
    private const string Stopped = "stopped";
    private const string Off = "off";
    private const string Bankless = "bankasiz";

    private readonly ChoiceApiFactory _factory;

    public PanelPaymentsBankChoiceTests(ChoiceApiFactory factory)
    {
        _factory = factory;
        _factory.Fault.Disarm();
    }

    /// <summary><see cref="ApiFactory"/> + dekont onayının kaydında hata benzetimi (<see cref="SaveFault"/>).</summary>
    public sealed class ChoiceApiFactory : OperatorPanelApiFactory
    {
        public SaveFault Fault { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Fault);
    }

    /// <summary>Bankasız lisans (bağlantısız, <c>Since</c>'siz; S3b planı Karar 11 g, Review Focus 5) bugünkü yolu koşar: gövdesiz onay
    /// 204, gölge bağdaştırma işi gecikmeli bir kez, etiket (shopper'ın telefonuyla) ve dekont push'u bugünkü gibi; olay ve tahsis
    /// yazılmaz (kişinin kalanı dekonta eşit kaydı açık kalır). Koruma: bugünkü kodda da geçer. İşlemin ve banka okumasının yokluğunu
    /// SQL Server komut ve işlem sayımıyla <see cref="Services.Bank.ReceiptBankInteractionRelationalTests"/> sabitler.</summary>
    [Fact]
    public async Task Bankasiz_lisansta_banka_okumasi_ve_islem_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId, Bankless);
        var now = DateTimeOffset.UtcNow;
        var label = await AddLabelRuleAsync(license, WaLabelEvent.PaymentApproved);
        var customer = await AddCustomerAsync(license);
        var (shopper, phone) = await AddShopperLinkAsync(license, customer);
        var conversation = await AddConversationAsync(license, phone);
        var stream = await AddStreamAsync(license, now.AddHours(-6));
        var record = await AddLeaseAsync(license, customer, stream, [await AddOrderAsync(license, customer, stream, 250m)],
            now.AddHours(-5));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-1), 250m, customer, shopper);
        var before = DateTime.UtcNow;

        var resp = await ApproveAsync(tenant.Client, receipt.Id);

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
        (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Approved);
        var scheduled = ReconcileSchedules(receipt.Id);
        scheduled.Should().ContainSingle("gölge bağdaştırma işi bugünkü gibi bir kez");
        scheduled[0].Should().BeOnOrAfter(before + PaymentMatchReconcileJob.ApprovalDelay, "iş gecikmeli zamanlanır");
        (await LabelsAsync(conversation)).Should().Equal(new[] { label }, "etiket shopper'ın telefonuyla");
        PushesFor(receipt.Id).Should().ContainSingle("dekont onayının push'u").Which.Body
            .Should().Be(PaymentPushTexts.PaymentApprovedPushBody);
        (await LicenseEventsAsync(license)).Should().BeEmpty("bankasız lisansta olay yok");
        (await AllocationsAsync(receipt.Id)).Should().BeEmpty("bankasız lisansta tahsis yok");
        (await VersionAsync(record)).Should().Be(1, "kaydın jetonu artmaz");
    }

    /// <summary>Seçimsiz onay ve banka kaynaklı aday (tasarım §4.4: "üç hâlde de"; S3b planı Karar 11 a, b, d): dekontun kişisinin aynı
    /// tutarda, ±2 gün içinde (sınır dahil) onaylı banka satırı (<c>BankHuman</c>), "Evet" dekontu (<c>BankHuman</c>) ve otomatik onayı
    /// (<c>BankAuto</c>) adaydır; düz dekont onayı (<c>ReceiptHuman</c>), kaynaksız onaylı dekont (S3b öncesi ya da <c>ClosedByReceipt</c>
    /// dekontu), geri alınmış banka satırı, başka tutar, 2 gün 1 dakika uzaklık ve başka kişinin banka ödemesi aday değildir. Gövdesiz
    /// istek 409 <c>bank-payment-choice-required</c>, sabit detay ve <c>candidates[{paymentId, amount, paidAt, approvalSource}]</c>
    /// (ödeme anı, eşitlikte Id sırasıyla; ad ve IBAN yok). Hiçbir şey yazılmaz: dekont aynı, soru kapanmaz, tahsis ve kayıt jetonu
    /// yok, olay, iş ve push yok.</summary>
    [Theory]
    [InlineData(Enabled)]
    [InlineData(Stopped)]
    [InlineData(Off)]
    public async Task Ayni_tutarda_banka_odemesi_varken_secimsiz_409_aday_listesiyle_hicbir_sey_yazilmaz(string hal)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId, hal);
        (await GateAsync(license)).Should().Be(hal switch
        {
            Enabled => BankQuestionState.Enabled,
            Stopped => BankQuestionState.Stopped,
            _ => BankQuestionState.Off,
        }, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var other = await AddCustomerAsync(license);
        var paidAt = now.AddHours(-3);
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 250m, customer);
        var bankRow = await AddBankPaymentAsync(license, 250m, paidAt.AddHours(-2), customer);
        var evetReceipt = await AddBankPaymentAsync(license, 250m, paidAt - PaymentMatchReconciler.CandidateWindow, customer,
            source: PaymentSource.Receipt);
        var auto = await AddBankPaymentAsync(license, 250m, paidAt.AddHours(1), customer, approval: PaymentApprovalSource.BankAuto);
        await AddApprovedReceiptAsync(license, 250m, paidAt, customer, PaymentApprovalSource.ReceiptHuman);
        await AddApprovedReceiptAsync(license, 250m, paidAt, customer, approval: null);
        await AddBankPaymentAsync(license, 250m, paidAt, customer, status: PaymentStatus.Rejected);
        await AddBankPaymentAsync(license, 251m, paidAt, customer);
        await AddBankPaymentAsync(license, 250m, paidAt + PaymentMatchReconciler.CandidateWindow + TimeSpan.FromMinutes(1), customer);
        await AddBankPaymentAsync(license, 250m, paidAt, other);
        // Bayrak açıkken soru kapanışı ve tahsis yazılabilirdi: 409'da ikisi de yok.
        var question = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, paidAt, 250m, row: m => Propose(m, customer));
        var stream = await AddStreamAsync(license, now.AddHours(-8));
        var record = await AddLeaseAsync(license, customer, stream, [await AddOrderAsync(license, customer, stream, 250m)],
            now.AddHours(-7));
        var receiptBefore = await PaymentAsync(receipt.Id);
        var rowBefore = await RowAsync(question.Id);

        var resp = await ApproveAsync(tenant.Client, receipt.Id);

        var problem = await ExpectProblemAsync(resp, HttpStatusCode.Conflict, "bank-payment-choice-required");
        problem.GetProperty("detail").GetString().Should().Be(ChoiceDetail);
        var candidates = problem.GetProperty("candidates").EnumerateArray().ToList();
        candidates.Should().OnlyContain(c => c.EnumerateObject().Select(p => p.Name)
                .SequenceEqual(new[] { "paymentId", "amount", "paidAt", "approvalSource" }),
            "aday yalnız ödeme Id'si, tutar, ödeme anı ve onay kaynağı taşır: ad ve IBAN yok");
        candidates.Select(c => (c.GetProperty("paymentId").GetGuid(), c.GetProperty("amount").GetDecimal(),
                c.GetProperty("paidAt").GetDateTimeOffset(), c.GetProperty("approvalSource").GetString()))
            .Should().Equal(new[]
            {
                (evetReceipt.Id, 250m, evetReceipt.PaidAt, (string?)"bankhuman"),
                (bankRow.Id, 250m, bankRow.PaidAt, "bankhuman"),
                (auto.Id, 250m, auto.PaidAt, "bankauto"),
            }, "ödeme anı sırasıyla, pencerenin sınırı dahil");

        (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(receiptBefore, o => o.Excluding(p => p.License),
            "409 dekonta dokunmaz");
        (await RowAsync(question.Id)).Should().BeEquivalentTo(rowBefore, o => o.Excluding(m => m.BankTransaction),
            "409 soruyu kapatmaz");
        (await AllocationsAsync(receipt.Id)).Should().BeEmpty("409 tahsis yazmaz");
        (await VersionAsync(record)).Should().Be(1, "409 kayıt jetonunu artırmaz");
        (await LicenseEventsAsync(license)).Should().BeEmpty("409 olay yazmaz");
        ReconcileSchedules(receipt.Id).Should().BeEmpty("409 iş zamanlamaz");
        PushesFor(receipt.Id).Should().BeEmpty("409 push göndermez");
    }

    /// <summary>"Ayrı ödeme" (tasarım §4.4; S3b planı Karar 11 d): gövde ekranda gösterilen adayların Id'lerini taşır. Arada yeni aday
    /// doğduysa (ör. eşzamanlı "Evet") güncel adaylar gösterilenlerin alt kümesi değildir: yine 409
    /// <c>bank-payment-choice-required</c>, güncel listeyle, hiçbir şey yazılmaz. Güncel listeyi taşıyan "Ayrı" dekontu normal onaylar
    /// (<c>ReceiptHuman</c>, onaylayan kiracı), banka ödemeleri aynı kalır; gölge bağdaştırma işi, etiket ve push bugünkü gibi.</summary>
    [Fact]
    public async Task Ayri_odeme_normal_onay_arada_yeni_aday_dogduysa_yine_409()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId, Enabled);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var label = await AddLabelRuleAsync(license, WaLabelEvent.PaymentApproved);
        var customer = await AddCustomerAsync(license);
        var (shopper, phone) = await AddShopperLinkAsync(license, customer);
        var conversation = await AddConversationAsync(license, phone);
        var paidAt = now.AddHours(-2);
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 300m, customer, shopper);
        var shown = await AddBankPaymentAsync(license, 300m, paidAt.AddHours(-3), customer);
        var appeared = await AddBankPaymentAsync(license, 300m, paidAt.AddHours(-1), customer);
        var receiptBefore = await PaymentAsync(receipt.Id);

        var stale = await ApproveAsync(tenant.Client, receipt.Id, Choice("separate", shown.Id));

        var problem = await ExpectProblemAsync(stale, HttpStatusCode.Conflict, "bank-payment-choice-required");
        problem.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("paymentId").GetGuid())
            .Should().Equal(new[] { shown.Id, appeared.Id }, "güncel liste döner");
        (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(receiptBefore, o => o.Excluding(p => p.License),
            "409 dekonta dokunmaz");

        var resp = await ApproveAsync(tenant.Client, receipt.Id, Choice("separate", shown.Id, appeared.Id));

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
        var approved = await PaymentAsync(receipt.Id);
        (approved.Status, approved.ApprovalSource, approved.ApprovedByCustomerId, approved.RejectReason)
            .Should().Be((PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman,
                (Guid?)tenant.CustomerId, (string?)null), "normal dekont onayı");
        foreach (var bank in new[] { shown, appeared })
            (await PaymentAsync(bank.Id)).Status.Should().Be(PaymentStatus.Approved, "banka ödemeleri aynı kalır");
        ReconcileSchedules(receipt.Id).Should().ContainSingle("normal onayda gölge bağdaştırma işi bugünkü gibi");
        (await LabelsAsync(conversation)).Should().Equal(new[] { label });
        PushesFor(receipt.Id).Should().ContainSingle().Which.Body.Should().Be(PaymentPushTexts.PaymentApprovedPushBody);
    }

    /// <summary>"Aynı ödeme" (tasarım §4.4, §11.2; S3b planı Karar 11 d): gövde güncel adaylardan birini taşır; dekont sabit gerekçeyle
    /// ("Bu ödeme banka havalesiyle zaten onaylandı") <c>Rejected</c> olur, ret anı olayın anıdır (geri alma "Aynı ödeme" dekontunu
    /// bununla bulur, Karar 13), onaylayan kiracı reddeden olarak yazılır, onay alanları boş kalır. Ret push'u, etiket ve gölge
    /// bağdaştırma işi yok. Olay <c>SameAsBankPayment</c>: hareket yok (karar anını bozmaz), ödeme dekont, ilgili ödeme banka ödemesi,
    /// aktör ve yüzey <c>ReceiptApproval</c>; müşteri ve istek kimliği yok. Banka ödemesi aynı kalır. Üç hâlde de (tasarım §2.7; her
    /// hâlde önce kapının gerçek hâli iddia edilir): sahipte <c>enabled</c> ve <c>stopped</c>, personelde <c>off</c> lisans (olayda
    /// personelin Id'si).</summary>
    [Fact]
    public async Task Ayni_odeme_dekontu_sabit_gerekceyle_kapatir_push_etiket_is_yok_olay_iki_odemeyi_baglar()
    {
        var tenant = await TenantAsync();
        var enabledLicense = await AddLicenseAsync(tenant.CustomerId, Enabled);
        var stoppedLicense = await AddLicenseAsync(tenant.CustomerId, Stopped);
        var offLicense = await AddLicenseAsync(tenant.CustomerId, Off);
        // Operatör kiracının lisansında açılır; onay ucu kiracı kuralıyla okur, kiracının her lisansının dekontuna yetkilidir.
        var staff = await StaffClientAsync(tenant.Client);
        // Davet ilk etkin lisansa bağlar: personelin kaydı (ve kutucukları açılan lisans) birinci lisanstır, olumlu kararı ise
        // üçüncü lisansın dekontundadır. Tek kayıt hesabın diğer lisanslarındaki işi daraltmaz.
        var staffBinding = await WithDbAsync(db => db.OperatorUsers.AsNoTracking().Where(o => o.Id == staff.OperatorId)
            .Select(o => new { o.LicenseId, o.License.OperatorSectionsEnabledAt }).SingleAsync());
        staffBinding.LicenseId.Should().Be(enabledLicense).And.NotBe(offLicense);
        staffBinding.OperatorSectionsEnabledAt.Should().NotBeNull("açık seçimli davet bağlı lisansı açar");
        (await WithDbAsync(db => db.Licenses.Where(l => l.Id == offLicense).Select(l => l.OperatorSectionsEnabledAt).SingleAsync()))
            .Should().BeNull("üçüncü lisans açılmadı");
        foreach (var (hal, license, state, client, operatorId) in new[]
                 {
                     (Enabled, enabledLicense, BankQuestionState.Enabled, tenant.Client, (Guid?)null),
                     (Stopped, stoppedLicense, BankQuestionState.Stopped, tenant.Client, (Guid?)null),
                     (Off, offLicense, BankQuestionState.Off, staff.Client, (Guid?)staff.OperatorId),
                 })
        {
            (await GateAsync(license)).Should().Be(state, $"{hal}: ön koşul");
            var now = DateTimeOffset.UtcNow;
            var approvedLabel = await AddLabelRuleAsync(license, WaLabelEvent.PaymentApproved);
            var rejectedLabel = await AddLabelRuleAsync(license, WaLabelEvent.PaymentRejected);
            var customer = await AddCustomerAsync(license);
            var (shopper, phone) = await AddShopperLinkAsync(license, customer);
            var conversation = await AddConversationAsync(license, phone);
            var paidAt = now.AddHours(-2);
            var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 450m, customer, shopper);
            var bank = await AddBankPaymentAsync(license, 450m, paidAt.AddHours(-1), customer);
            var bankBefore = await PaymentAsync(bank.Id);
            var receiptBefore = await PaymentAsync(receipt.Id);

            var resp = await ApproveAsync(client, receipt.Id, Choice("same", bank.Id));

            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, $"{hal}: {await resp.Content.ReadAsStringAsync()}");
            var linked = (await LicenseEventsAsync(license)).Should().ContainSingle($"{hal}: tek olay").Subject;
            linked.Should().BeEquivalentTo(new
            {
                Action = BankDecisionActions.SameAsBankPayment,
                TxId = (Guid?)null,
                PaymentId = (Guid?)receipt.Id,
                RelatedPaymentId = (Guid?)bank.Id,
                ActorKind = operatorId is null ? BankDecisionActorKind.Owner : BankDecisionActorKind.Staff,
                OperatorId = operatorId,
                Surface = BankDecisionSurface.ReceiptApproval,
                WpfCustomerId = (Guid?)null,
                RequestId = (Guid?)null,
            }, $"{hal}: olay iki ödemeyi bağlar");
            var closed = await PaymentAsync(receipt.Id);
            receiptBefore.Status = PaymentStatus.Rejected;
            receiptBefore.RejectedAt = linked.CreatedAt;
            receiptBefore.RejectedByCustomerId = tenant.CustomerId;
            receiptBefore.RejectReason = SameReason;
            closed.Should().BeEquivalentTo(receiptBefore, o => o.Excluding(p => p.License).Excluding(p => p.UpdatedAt),
                $"{hal}: dekont sabit gerekçeyle kapanır, onay alanları boş");
            closed.UpdatedAt.Should().BeOnOrAfter(linked.CreatedAt,
                $"{hal}: güncelleme anı kayıt anında damgalanır (B2), ret anı olayın anı");
            (await PaymentAsync(bank.Id)).Should().BeEquivalentTo(bankBefore, o => o.Excluding(p => p.License),
                $"{hal}: banka ödemesi aynı");
            PushesFor(receipt.Id).Should().BeEmpty($"{hal}: ret push'u yok");
            (await LabelsAsync(conversation)).Should().NotContain(new[] { approvedLabel, rejectedLabel }, $"{hal}: etiket yok");
            ReconcileSchedules(receipt.Id).Should().BeEmpty($"{hal}: gölge bağdaştırma işi yok");
            (await AllocationsAsync(receipt.Id)).Should().BeEmpty($"{hal}: tahsis yok");
        }
    }

    /// <summary>Kişi düzeyi (tasarım §4.4: "bu bölümdeki müşteri karşılaştırmaları kişi düzeyindedir"; Review Focus 2): kişinin TT
    /// satırına gelen havale "Evet"le onaylandı (banka satırı TT'nin). Aynı kişinin IG satırındaki aynı tutarlı dekont seçim ister,
    /// adaylar yalnız o kişinin banka ödemesidir (başka kişinin aynı tutarlı banka ödemesi listede yok); başka kişinin dekontu TT'nin
    /// banka ödemesini görmez, 204 ile onaylanır.</summary>
    [Fact]
    public async Task IG_dekontu_TT_havalesinin_Evetinden_sonra_kisi_duzeyinde_secim_ister_baska_kisininki_istemez()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId, Enabled);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var group = $"G-{Guid.NewGuid():N}";
        var ig = await AddCustomerAsync(license, "instagram", c => c.GroupId = group);
        var tt = await AddCustomerAsync(license, "tiktok", c => c.GroupId = group);
        var stranger = await AddCustomerAsync(license);
        var paidAt = now.AddHours(-2);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, paidAt.AddHours(-1), 300m, row: m => Propose(m, tt));
        var strangerBank = await AddBankPaymentAsync(license, 300m, paidAt.AddMinutes(-10), stranger);

        var confirm = await tenant.Client.PostAsJsonAsync($"{TransfersRoute}/{tx.Id}/confirm", new
        {
            wpfCustomerId = tt.ToString("N"), decisionRevision = 1, requestId = Guid.NewGuid(),
            paymentRequests = Array.Empty<object>(),
        });
        confirm.StatusCode.Should().Be(HttpStatusCode.OK, "ön koşul: TT havalesi Evet'le onaylandı: "
            + await confirm.Content.ReadAsStringAsync());
        var ttBank = await WithDbAsync(db => db.Payments.AsNoTracking()
            .SingleAsync(p => p.BankTransactionId == tx.Id && p.Source == PaymentSource.Bank));
        ttBank.WpfCustomerId.Should().Be(tt, "ön koşul: banka satırı TT'nin");

        var igReceipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 300m, ig);
        var igResp = await ApproveAsync(tenant.Client, igReceipt.Id);

        var problem = await ExpectProblemAsync(igResp, HttpStatusCode.Conflict, "bank-payment-choice-required");
        problem.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("paymentId").GetGuid())
            .Should().Equal(new[] { ttBank.Id }, "aynı kişinin TT banka ödemesi aday, başka kişininki değil");
        (await PaymentAsync(igReceipt.Id)).Status.Should().Be(PaymentStatus.Pending);

        var strangerReceipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 300m, await AddCustomerAsync(license));
        var strangerResp = await ApproveAsync(tenant.Client, strangerReceipt.Id);

        strangerResp.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "başka kişinin dekontu TT'nin banka ödemesini görmez: " + await strangerResp.Content.ReadAsStringAsync());
        (await PaymentAsync(strangerReceipt.Id)).Status.Should().Be(PaymentStatus.Approved);
        (await PaymentAsync(strangerBank.Id)).Status.Should().Be(PaymentStatus.Approved);
    }

    /// <summary>Müşterisi bilinmeyen banka ödemesi (S3b planı Karar 11 b; Karar 10'un müşterisi çözülemeyen dekontunun "Bu dekontu
    /// onayla"sı ve Karar 22'nin silinmiş müşterisinin banka satırı): kişisi bilinmeyen dekontta lisansın bütün banka kaynaklı
    /// ödemeleri adaydır (müşterisizler dahil, 409); kişisi çözülen dekont onları görmez (204), kendi kişisinin banka ödemesinde
    /// 409 (yalnız o).</summary>
    [Fact]
    public async Task Musterisiz_banka_odemesi_yalniz_kisisi_bilinmeyen_dekontta_secim_ister()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId, Enabled);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var paidAt = now.AddHours(-3);
        var anonymousEvet = await AddBankPaymentAsync(license, 400m, paidAt.AddHours(-2), customer: null,
            source: PaymentSource.Receipt);
        var purgedBank = await AddBankPaymentAsync(license, 400m, paidAt.AddHours(-1), customer: null);
        var known = await AddCustomerAsync(license);
        var owner = await AddCustomerAsync(license);
        var ownBank = await AddBankPaymentAsync(license, 400m, paidAt.AddHours(1), owner);

        var unknownReceipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 400m);
        var unknownResp = await ApproveAsync(tenant.Client, unknownReceipt.Id);
        (await ExpectProblemAsync(unknownResp, HttpStatusCode.Conflict, "bank-payment-choice-required"))
            .GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("paymentId").GetGuid())
            .Should().Equal(new[] { anonymousEvet.Id, purgedBank.Id, ownBank.Id },
                "kişisi bilinmeyen dekontta lisansın bütün banka kaynaklı ödemeleri, müşterisizler dahil");

        var knownReceipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 400m, known);
        var knownResp = await ApproveAsync(tenant.Client, knownReceipt.Id);
        knownResp.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "kişisi çözülen dekont müşterisiz banka ödemelerini görmez: " + await knownResp.Content.ReadAsStringAsync());

        var ownerReceipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 400m, owner);
        var ownerResp = await ApproveAsync(tenant.Client, ownerReceipt.Id);
        (await ExpectProblemAsync(ownerResp, HttpStatusCode.Conflict, "bank-payment-choice-required"))
            .GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("paymentId").GetGuid())
            .Should().Equal(new[] { ownBank.Id }, "kendi kişisinin banka ödemesi, yalnız o");
    }

    /// <summary>Yeniden denenebilir hata <c>not-pending</c> sayılmaz (tasarım §5.3; S3b planı Karar 11 f): banka lisansında (bayrak
    /// kapalıyken, prod'daki gibi, ve <c>enabled</c>) dekont onayının kaydı jeton çakışması, 2601 ya da 1205 ile düşerse izleyici
    /// temizlenir ve dekont taze okunur. Dekont hâlâ bekliyorsa bir kez daha denenir: bir düşüşte 204 (<c>ReceiptHuman</c>), iki
    /// düşüşte 409 <c>stale</c>, hiçbir şey yazılmaz; dekont arada başka kararla kapandıysa 409 <c>not-pending</c>. 500 yok. 1205 iki
    /// biçimde: sarmalamayan stratejinin <c>DbUpdateException</c>'ı ve prod'un varsayılan yürütme stratejisinin onu sardığı
    /// <c>InvalidOperationException</c> (<c>1205-sarili</c>; inceleme bulgusu: süzgeç bu biçimi tanımıyordu, istek 500 alıyordu).
    /// InMemory'de strateji sarmaz, sarılı biçim kancadan hazır gelir; gerçek strateji hattı
    /// <see cref="Services.Bank.BankDecisionDeadlockRelationalTests"/>'te.</summary>
    [Theory]
    [InlineData("jeton")]
    [InlineData("2601")]
    [InlineData("1205")]
    [InlineData("1205-sarili")]
    public async Task Jeton_cakismasi_not_pending_sayilmaz_dekont_beklemedeyse_bir_kez_daha_ikincide_409_stale(string hata)
    {
        Func<Exception> deadlock = () =>
            new DbUpdateException("test: kilitlenme kurbanı", SqlExceptionFactory.Create(1205, "test: kilitlenme"));
        Func<Exception> error = hata switch
        {
            "jeton" => () => new DbUpdateConcurrencyException("test: jeton çakışması"),
            "2601" => () => new DbUpdateException("test: tekil indeks", SqlExceptionFactory.Create(2601, "test: tekil indeks")),
            "1205" => deadlock,
            _ => () => new InvalidOperationException("test: geçici hata", deadlock()),
        };
        var tenant = await TenantAsync();
        foreach (var hal in new[] { Off, Enabled })
        {
            var license = await AddLicenseAsync(tenant.CustomerId, hal);
            var customer = await AddCustomerAsync(license);
            var paidAt = DateTimeOffset.UtcNow.AddHours(-1);

            var once = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 120m, customer);
            _factory.Fault.Arm(once.Id, error, times: 1);
            var onceResp = await ApproveAsync(tenant.Client, once.Id);
            _factory.Fault.Disarm();
            onceResp.StatusCode.Should().Be(HttpStatusCode.NoContent,
                $"{hal}: dekont beklemede, bir kez daha denendi: {await onceResp.Content.ReadAsStringAsync()}");
            _factory.Fault.Fired.Should().Be(1, $"{hal}: ilk kayıt düştü, ikinci geçti");
            var approved = await PaymentAsync(once.Id);
            (approved.Status, approved.ApprovalSource).Should().Be(
                (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman), hal);

            var twice = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 130m, customer);
            var twiceBefore = await PaymentAsync(twice.Id);
            _factory.Fault.Arm(twice.Id, error, times: int.MaxValue);
            var twiceResp = await ApproveAsync(tenant.Client, twice.Id);
            _factory.Fault.Disarm();
            await ExpectProblemAsync(twiceResp, HttpStatusCode.Conflict, "stale");
            _factory.Fault.Fired.Should().Be(2, $"{hal}: iki deneme de düştü");
            (await PaymentAsync(twice.Id)).Should().BeEquivalentTo(twiceBefore, o => o.Excluding(p => p.License),
                $"{hal}: hiçbir şey yazılmaz");

            var raced = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 140m, customer);
            _factory.Fault.Arm(raced.Id, error, times: 1, rival: () => WithDbAsync(async db =>
            {
                var r = await db.Payments.SingleAsync(p => p.Id == raced.Id);
                r.Status = PaymentStatus.Rejected;
                r.RejectedAt = DateTimeOffset.UtcNow;
                r.RejectedByCustomerId = tenant.CustomerId;
                r.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }));
            var racedResp = await ApproveAsync(tenant.Client, raced.Id);
            _factory.Fault.Disarm();
            var racedProblem = await ExpectProblemAsync(racedResp, HttpStatusCode.Conflict, "not-pending");
            racedProblem.GetProperty("detail").GetString().Should().Be("Bu ödeme zaten karara bağlanmış.");
            (await PaymentAsync(raced.Id)).Status.Should().Be(PaymentStatus.Rejected, $"{hal}: yalnız rakibin kararı");
            (await LicenseEventsAsync(license)).Should().BeEmpty($"{hal}: olay yok");
        }
    }

    /// <summary>Gövdenin geçersiz birleşimleri (kontrolcü kararı K-10a; S3b planı Karar 11 d; plan dışı test): <c>bankChoice</c>
    /// ordinal küçük harf <c>same</c> ya da <c>separate</c>; bilinmeyen değer (büyük harf ve boş dize dahil), <c>same</c> ile Id sayısının
    /// 1 olmaması ve <c>bankChoice</c>'suz dolu <c>bankPaymentIds</c> 400 <c>invalid-request</c>, hiçbir şey yazılmaz. Boş nesne ve
    /// seçimsiz boş liste gövdesiz istek gibidir (aday varken 409 <c>bank-payment-choice-required</c>).</summary>
    [Fact]
    public async Task Gecersiz_secim_govdesi_400_hicbir_sey_yazilmaz_bos_govde_secimsiz_sayilir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId, Enabled);
        var customer = await AddCustomerAsync(license);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-2);
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 220m, customer);
        var bank = await AddBankPaymentAsync(license, 220m, paidAt.AddHours(-1), customer);
        var second = await AddBankPaymentAsync(license, 220m, paidAt.AddHours(1), customer);
        var before = await PaymentAsync(receipt.Id);

        foreach (var (why, body) in new (string, object)[]
                 {
                     ("bilinmeyen değer", Choice("ayni", bank.Id)),
                     ("büyük harf", Choice("Same", bank.Id)),
                     ("boş dize", Choice("", bank.Id)),
                     ("same, Id yok", Choice("same")),
                     ("same, Id listesi yok", new { bankChoice = "same" }),
                     ("same, iki Id", Choice("same", bank.Id, second.Id)),
                     ("seçimsiz dolu liste", new { bankPaymentIds = new[] { bank.Id } }),
                 })
        {
            var resp = await ApproveAsync(tenant.Client, receipt.Id, body);
            await ExpectProblemAsync(resp, HttpStatusCode.BadRequest, "invalid-request", why);
        }
        (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(before, o => o.Excluding(p => p.License), "400 yazmaz");
        (await LicenseEventsAsync(license)).Should().BeEmpty("400 olay yazmaz");

        foreach (var (why, body) in new (string, object)[]
                 {
                     ("boş nesne", new { }),
                     ("seçimsiz boş liste", new { bankChoice = (string?)null, bankPaymentIds = Array.Empty<Guid>() }),
                 })
        {
            var resp = await ApproveAsync(tenant.Client, receipt.Id, body);
            await ExpectProblemAsync(resp, HttpStatusCode.Conflict, "bank-payment-choice-required", why);
        }
        (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Pending);
    }

    /// <summary>Bayat seçimle para işlemi yapılmaz (kontrolcü kararı K-10a; S3b planı Karar 11 d; plan dışı test): aday kalmadıysa "Ayrı"
    /// düz onaydır (204, <c>ReceiptHuman</c>); "Aynı" yalnız güncel adaylardan birini taşıyabilir: aday kalmadıysa, taşıdığı Id aday
    /// değilse ya da başka kişinin banka ödemesiyse 409 <c>stale</c>, hiçbir şey yazılmaz (dekont bekler, olay yok). Bankasız lisansta
    /// aday olamaz: "Aynı" 409 <c>stale</c>, "Ayrı" düz onay.</summary>
    [Fact]
    public async Task Ayri_secim_aday_kalmadiysa_duz_onay_Ayni_secim_aday_degilse_stale()
    {
        var tenant = await TenantAsync();
        var bankless = await AddLicenseAsync(tenant.CustomerId, Bankless);
        var banklessCustomer = await AddCustomerAsync(bankless);
        var banklessSame = await AddReceiptAsync(bankless, PaymentStatus.Pending, DateTimeOffset.UtcNow.AddHours(-1), 200m,
            banklessCustomer);
        var banklessBefore = await PaymentAsync(banklessSame.Id);
        await ExpectProblemAsync(await ApproveAsync(tenant.Client, banklessSame.Id, Choice("same", Guid.NewGuid())),
            HttpStatusCode.Conflict, "stale", "bankasız lisansta Aynı");
        (await PaymentAsync(banklessSame.Id)).Should().BeEquivalentTo(banklessBefore, o => o.Excluding(p => p.License));
        var banklessSeparate = await AddReceiptAsync(bankless, PaymentStatus.Pending, DateTimeOffset.UtcNow.AddHours(-1), 200m,
            banklessCustomer);
        (await ApproveAsync(tenant.Client, banklessSeparate.Id, Choice("separate"))).StatusCode
            .Should().Be(HttpStatusCode.NoContent, "bankasız lisansta Ayrı düz onaydır");

        var license = await AddLicenseAsync(tenant.CustomerId, Enabled);
        var customer = await AddCustomerAsync(license);
        var other = await AddCustomerAsync(license);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-2);

        var separate = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 210m, customer);
        var separateResp = await ApproveAsync(tenant.Client, separate.Id, Choice("separate", Guid.NewGuid()));
        separateResp.StatusCode.Should().Be(HttpStatusCode.NoContent, await separateResp.Content.ReadAsStringAsync());
        var approved = await PaymentAsync(separate.Id);
        (approved.Status, approved.ApprovalSource).Should().Be(
            (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman), "aday yok: düz onay");

        var noCandidate = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 230m, customer);
        var candidateBank = await AddBankPaymentAsync(license, 240m, paidAt.AddHours(-1), customer);
        var withCandidate = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 240m, customer);
        var othersBank = await AddBankPaymentAsync(license, 240m, paidAt.AddHours(1), other);
        foreach (var (why, receiptId, chosen) in new[]
                 {
                     ("aday kalmadı", noCandidate.Id, candidateBank.Id),
                     ("aday olmayan Id", withCandidate.Id, Guid.NewGuid()),
                     ("başka kişinin banka ödemesi", withCandidate.Id, othersBank.Id),
                 })
        {
            var before = await PaymentAsync(receiptId);
            var resp = await ApproveAsync(tenant.Client, receiptId, Choice("same", chosen));
            await ExpectProblemAsync(resp, HttpStatusCode.Conflict, "stale", why);
            (await PaymentAsync(receiptId)).Should().BeEquivalentTo(before, o => o.Excluding(p => p.License), why);
        }
        (await LicenseEventsAsync(license)).Should().BeEmpty("bayat seçim olay yazmaz");
        (await PaymentAsync(candidateBank.Id)).Status.Should().Be(PaymentStatus.Approved);
    }

    /// <summary>Takvimin ucundaki ödeme anı (inceleme bulgusu; plan dışı test): shopper ucu geçmiş tarihi reddetmez, WPF senkronu ödeme
    /// anını olduğu gibi yazar. ±2 günlük aday penceresi tarihi taşırmaz (<see cref="PaymentMatchReconciler.CandidateWindowBounds"/>):
    /// banka lisansında (bayrağı kapalı, prod'daki gibi, ve <c>enabled</c>: soru kapanışının penceresi de) ödeme anı 0001-01-01 ya da
    /// 9999-12-31 olan bekleyen dekontun gövdesiz onayı 204, dekont <c>ReceiptHuman</c> ile onaylı; ardından gecikmeli bağdaştırma işi
    /// (dekontun aday hareketleri, S3b öncesi pencere) aynı dekontta düşmez. Taşan pencere <c>ArgumentOutOfRangeException</c> atardı:
    /// onay 500, dekont hiç onaylanamazdı.</summary>
    [Theory]
    [InlineData(Off, "takvimin-basi")]
    [InlineData(Off, "takvimin-sonu")]
    [InlineData(Enabled, "takvimin-basi")]
    [InlineData(Enabled, "takvimin-sonu")]
    public async Task Odeme_ani_takvimin_ucundaki_dekont_banka_lisansinda_onaylanir_gecikmeli_is_dusmez(string hal, string uc)
    {
        var paidAt = uc == "takvimin-basi" ? DateTimeOffset.MinValue : new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId, hal);
        (await GateAsync(license)).Should().Be(hal == Enabled ? BankQuestionState.Enabled : BankQuestionState.Off, "ön koşul");
        var customer = await AddCustomerAsync(license);
        var (shopper, _) = await AddShopperLinkAsync(license, customer);
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, paidAt, 250m, customer, shopper);

        var resp = await ApproveAsync(tenant.Client, receipt.Id);

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
        var approved = await PaymentAsync(receipt.Id);
        (approved.Status, approved.ApprovalSource).Should().Be(
            (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman));
        using var scope = _factory.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<PaymentMatchReconcileJob>();
        var run = () => job.RunAsync(receipt.Id, CancellationToken.None);
        await run.Should().NotThrowAsync("gecikmeli işin aday penceresi de taşmaz");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Tenant(HttpClient Client, Guid CustomerId);

    private async Task<Tenant> TenantAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        return new Tenant(client, customerId);
    }

    /// <summary>Kiracının personel operatörünü açar; jetonunu taşıyan istemciyi ve operatör Id'sini döner. Giriş bilgisi
    /// üretilir. Eleman göçteki eski staff gibi dokuz bölümü açık seçimle davet edilir; istemci güncel paneldir.</summary>
    private async Task<(HttpClient Client, Guid OperatorId)> StaffClientAsync(HttpClient owner)
    {
        var email = $"op-{Guid.NewGuid():N}@example.com";
        var credential = $"pw-{Guid.NewGuid():N}";
        var permissions = OperatorPanelTestKit.MigratedPermissions(OperatorRoles.Staff);
        (await owner.PostAsJsonAsync("/api/panel/operators",
                new { email, name = "Operatör", password = credential, role = OperatorRoles.Staff, permissions }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var client = _factory.CreateClient().WithCurrentPanel();
        var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = credential });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", doc.RootElement.GetProperty("token").GetString());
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

    /// <summary>Kiracının lisansı (kaydeder), <paramref name="hal"/>'e göre (sınıf sabitleri): bayrak, <c>Since</c> ve Obifin
    /// bağlantısı.</summary>
    private async Task<Guid> AddLicenseAsync(Guid customerId, string hal)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"LDK-SEC-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = hal is Enabled or Stopped,
                BankQuestionsSince = hal == Bankless ? null : now.AddDays(-3),
            });
            if (hal != Bankless)
                db.ObifinConnections.Add(new ObifinConnection
                {
                    Id = Guid.NewGuid(), LicenseId = id, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                    Status = hal == Stopped ? ObifinConnectionStatus.Disabled : ObifinConnectionStatus.Verified,
                    CreatedAt = now, UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private static string NewLetters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Müşteri kaydı (kaydeder): üretilmiş kullanıcı adı; <paramref name="shape"/> grup gibi alanları verir.</summary>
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

    /// <summary>Müşterinin shopper'ı ve lisanstaki bağlantısı (kaydeder); telefon üretilir, doğrulanmamış. Shopper'ın Id'si ve
    /// telefonu döner.</summary>
    private async Task<(Guid Shopper, string Phone)> AddShopperLinkAsync(Guid license, Guid customer)
    {
        var now = DateTimeOffset.UtcNow;
        var shopper = new DomainShopper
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
        return (shopper.Id, shopper.Phone);
    }

    /// <summary>Dekont (kaydeder): durum, ödeme anı ve tutar; müşteri (<c>WpfCustomerId</c>) ve shopper verilmezse bilinmeyen.</summary>
    private async Task<Payment> AddReceiptAsync(Guid license, PaymentStatus status, DateTimeOffset paidAt, decimal amount,
        Guid? customer = null, Guid? shopper = null)
    {
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
            PayerName = "", Status = status, WpfCustomerId = customer, ShopperId = shopper, CreatedAt = paidAt,
            UpdatedAt = paidAt.AddMinutes(5),
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>Düz onaylı dekont (kaydeder): kaynağı <paramref name="approval"/> (boş: S3b öncesi ya da <c>ClosedByReceipt</c>
    /// dekontu), harekete bağlı değil.</summary>
    private async Task<Payment> AddApprovedReceiptAsync(Guid license, decimal amount, DateTimeOffset paidAt, Guid customer,
        PaymentApprovalSource? approval)
    {
        var receipt = await AddReceiptAsync(license, PaymentStatus.Approved, paidAt, amount, customer);
        await WithDbAsync(async db =>
        {
            var r = await db.Payments.SingleAsync(p => p.Id == receipt.Id);
            r.ApprovalSource = approval;
            r.ApprovedAt = paidAt.AddMinutes(10);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>Banka kaynaklı ödeme (kaydeder): banka satırı (<c>Source = Bank</c>, tasarım §2.3'ün biçimi) ya da "Evet"le
    /// onaylanmış dekont (<c>Source = Receipt</c>), kaynağı <paramref name="approval"/>, bir harekete bağlı. Müşteri boşsa bilinmeyen;
    /// <paramref name="status"/> <c>Rejected</c> ise geri alınmış.</summary>
    private async Task<Payment> AddBankPaymentAsync(Guid license, decimal amount, DateTimeOffset paidAt, Guid? customer,
        PaymentSource source = PaymentSource.Bank, PaymentApprovalSource approval = PaymentApprovalSource.BankHuman,
        PaymentStatus status = PaymentStatus.Approved)
    {
        var txId = Guid.NewGuid();
        var at = paidAt.AddMinutes(30);
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Source = source, Status = status, ApprovalSource = approval, Amount = amount,
            PaidAt = paidAt, PayerName = "",
            ReferansNo = source == PaymentSource.Bank ? $"bank:{txId:N}:1" : $"r-{Guid.NewGuid():N}",
            WpfCustomerId = customer, BankTransactionId = txId, ApprovedAt = at,
            RejectedAt = status == PaymentStatus.Rejected ? at.AddMinutes(5) : null, CreatedAt = at, UpdatedAt = at,
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
        });
        return payment;
    }

    /// <summary>Gelen hareket ve eşleşme satırı (kaydeder): karar, revizyon 1, öneri yok, kişi düzeyi sürüm; <paramref name="row"/>
    /// satırı biçimler.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, PaymentMatchDecision decision, DateTimeOffset occurredAt,
        decimal amount, Action<PaymentMatch>? row = null)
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
        var at = DateTimeOffset.UtcNow.AddHours(-9);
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
    /// siparişlerin bugünkü fiyatı; sürüm 1.</summary>
    private async Task<Guid> AddLeaseAsync(Guid license, Guid customer, Guid stream, IReadOnlyList<Guid> orders, DateTimeOffset at)
    {
        var id = Guid.NewGuid();
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
        var personKey = PaymentPersonKey.ForCanonical(customer, null);
        await WithDbAsync(async db =>
        {
            var prices = await db.Orders.Where(o => orders.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Price);
            var total = prices.Values.Sum();
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = customer.ToString("N"), ReplicaId = Guid.NewGuid(),
                Kind = PaymentRequestKind.Lease, State = PaymentRequestState.Delivered,
                RequestHash = System.Security.Cryptography.SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
                ProductTotal = total, TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m, FullyFromBalance = false,
                RecipientPaysAtRequest = false, LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration, FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = license, WpfCustomerId = customer.ToString("N"), ScopeKey = scope }],
                RecordOrders = orders
                    .Select(o => new PaymentRequestRecordOrder { LicenseId = license, OrderId = o, PriceAtRequest = prices[o] })
                    .ToList(),
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private Task<int> VersionAsync(Guid record) =>
        WithDbAsync(db => db.PaymentRequestRecords.AsNoTracking().Where(r => r.Id == record).Select(r => r.Version).SingleAsync());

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

    /// <summary>Ödeme için zamanlanmış gölge bağdaştırma işlerinin kuyruğa giriş anları.</summary>
    private List<DateTime> ReconcileSchedules(Guid paymentId) =>
        _factory.Services.GetRequiredService<JobStorage>().GetMonitoringApi().ScheduledJobs(0, 1000)
            .Where(j => j.Value.Job is { } job && job.Type == typeof(PaymentMatchReconcileJob)
                        && job.Args.Contains((object)paymentId))
            .Select(j => j.Value.EnqueueAt)
            .ToList();

    /// <summary>Ödemenin shopper push'ları (<c>data.paymentId</c>).</summary>
    private List<RecordingNotificationSender.ShopperNotification> PushesFor(Guid paymentId) =>
        _factory.Push.SentToShoppers
            .Where(n => n.Data is { } data && data.TryGetValue("paymentId", out var id) && id == paymentId.ToString())
            .ToList();

    private Task<Payment> PaymentAsync(Guid paymentId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId));

    private Task<PaymentMatch> RowAsync(Guid txId) =>
        WithDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId));

    private Task<List<PaymentExpectationAllocation>> AllocationsAsync(Guid paymentId) =>
        WithDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking().Where(a => a.PaymentId == paymentId).ToListAsync());

    /// <summary>Lisansın karar olayları, an (eşitlikte Id) sırasıyla.</summary>
    private Task<List<BankDecisionEvent>> LicenseEventsAsync(Guid license) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == license)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync());

    /// <summary>Dekont onayı: gövdesizse panelin bugünkü isteği (veri yok, Content-Type yok), değilse JSON gövde.</summary>
    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, Guid paymentId, object? body = null) =>
        body is null
            ? client.PostAsync($"{Route}/{paymentId}/approve", null)
            : client.PostAsJsonAsync($"{Route}/{paymentId}/approve", body);

    /// <summary>Aynı/Ayrı seçiminin gövdesi.</summary>
    private static object Choice(string? choice, params Guid[] ids) => new { bankChoice = choice, bankPaymentIds = ids };

    /// <summary>Hata yanıtı: durum ve başlık beklenen; gövde döner.</summary>
    private static async Task<JsonElement> ExpectProblemAsync(HttpResponseMessage resp, HttpStatusCode status, string title,
        string? because = null)
    {
        var json = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(status, $"{because}: {json}");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("title").GetString().Should().Be(title, $"{because}: {json}");
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Dekont onayının kaydında yeniden denenebilir hata benzetimi (S3b planı Karar 11 f): kurulunca, verilen ödemeyi onaylayan kayıt
    /// (izleyicide değişmiş ve <c>Approved</c>) yazmadan önce, varsa rakip yazıyı kendi bağlamında koşturup verilen istisnayı
    /// fırlatır; en çok <c>times</c> kez. Rakibin kendi kaydı kancayı tetiklemez. Fırlattığı istisnaları sayar.
    /// </summary>
    public sealed class SaveFault : SaveChangesInterceptor
    {
        private Guid _paymentId;
        private Func<Exception>? _error;
        private Func<Task>? _rival;
        private int _left;
        private int _fired;
        private int _running;

        public int Fired => Volatile.Read(ref _fired);

        public void Arm(Guid paymentId, Func<Exception> error, int times, Func<Task>? rival = null)
        {
            _paymentId = paymentId;
            _error = error;
            _rival = rival;
            Volatile.Write(ref _fired, 0);
            Volatile.Write(ref _left, times);
        }

        public void Disarm() => Volatile.Write(ref _left, 0);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _left) <= 0 || Interlocked.CompareExchange(ref _running, 1, 0) != 0) return result;
            try
            {
                var approving = eventData.Context!.ChangeTracker.Entries<Payment>().Any(e =>
                    e.Entity.Id == _paymentId && e.State == EntityState.Modified && e.Entity.Status == PaymentStatus.Approved);
                if (!approving || Interlocked.Decrement(ref _left) < 0) return result;
                Interlocked.Increment(ref _fired);
                if (_rival is { } rival) await rival();
                throw _error!();
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        }
    }
}
