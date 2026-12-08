using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
using OrderDeck.LicenseServer.Services.Pagination;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Onaylananlar banka ödemeleriyle (<c>GET /api/panel/bank-transfers?state=approved</c>, <c>count</c>; banka havalesi spec'i
/// 2026-10-10 §6, §7, §2.7, §11.2, §12; S3b planı Görev 15, Karar 16, 18, 19, 22; S3a Karar 16, 19'un genişlemesi), InMemory. İki kaynak
/// tek imleçle: bankadan onaylanan ödemeler (<c>Payment</c>: <c>Approved</c> ∧ <c>BankHuman</c>/<c>BankAuto</c>; onay anı
/// <c>ApprovedAt</c>; hareketi silinmiş olan da, yalnız ödeme alanlarıyla) ve <c>ClosedByReceipt</c> satırları (<c>DecidedAt</c>). Öğenin
/// Onaylananlar alanları (kaynak, onaylayan, ödeme, müşteri, hareketin silindiği, kargo adımı) ödeme alanıdır: <c>enabled</c> değilken
/// de döner. Panel lisansına banka ödemesi olan lisans da girer; dekont onayının banka lisansı aynı tanımı okur (kontrolcü kararı
/// K-15a). Personel penceresi liste, sayaç ve geri alma ucunda tek kuraldır. Onaylar gerçek uçlardan ("Evet", "Bu dekontun havalesi",
/// değerlendirme) kurulur; yalnız S3b'nin bu senaryoda yazmadığı alanlar (onay anının kaydırılması, otomatik onay, KVKK silmesinin izi)
/// tohumlanır. SQL Server çevirisi ve iki kaynağın sağlayıcı sırasıyla birleşimi <see cref="PanelBankTransfersRelationalTests"/>'te.
/// Tohumlar üretilir (kimlik, kullanıcı adı, telefon, IBAN); "enabled" hâlini sınayan her test önce kapının gerçek hâlini iddia eder.
/// </summary>
public sealed class PanelBankTransfersApprovedTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers";
    private const string WpfUserAgent = "OrderDeck-WPF/0.9.14";
    private const string Platform = "instagram";

    private readonly BankTransfersApiFactory _factory;

    public PanelBankTransfersApprovedTests(BankTransfersApiFactory factory) => _factory = factory;

    /// <summary>Onaylananlar iki kaynaklı, tek imleçli (tasarım §6, §7; S3b planı Karar 18; S3a planının
    /// <c>Approved_personelde_48_saat_sahipte_30_gun_revertable_role_gore</c>'sinin genişlemesi): "Evet"in banka satırları (onay anı
    /// <c>ApprovedAt</c>) ve dekonta bağlı kapanışlar (<c>DecidedAt</c>) onay anı azalan, eşitlikte hareket Id'si azalan sırada. Tek
    /// kaynakta eşit anlı iki banka ödemesi hareket Id'siyle sıralanır ve 2'lik sayfada sınıra düşer: 1'lik ve 2'lik sayfalarda kayıp ve
    /// tekrar yok. İmleç S3a'nın biçimidir (<see cref="TickCursor"/>: onay anı, hareket Id'si): S3a'nın kapanış için ürettiği imleç
    /// aynı sırayı sürdürür. Sahip son 30 günü, personel son 48 saati görür; 31 günlük banka ödemesi ve geri alınmış (<c>Rejected</c>)
    /// banka satırı listede yok. <c>revertable</c> aynı sorgudur, role göre: yalnız 49 saatlik banka ödemesi olan lisansta personelde
    /// yanlış (boş liste okuma denetimi yazmaz), sahipte doğru. Satır dönen her sayfa tek <c>ListViewed</c> yazar (yalnız o sayfanın
    /// Id'leri). Banka ödemesinin öğesi: revizyon, karar, öneri ve katman satırdan; tutar, an ve maskeli açıklama hareketten; onay anı
    /// <c>ApprovedAt</c>, kaynak <c>bankhuman</c>, onaylayan <c>owner</c>, ödeme, müşteri, hareket duruyor, kargo adımı
    /// <c>needsdecision</c> (kümesiz onayın siparişsiz adımı <c>OrderSetUnknown</c> ile doğar, S3d planı Görev 5; S3b'de
    /// <c>waiting</c>). Ödemesiz kapanışın Onaylananlar alanları boş.</summary>
    [Fact]
    public async Task Approved_banka_odemeleri_ve_ClosedByReceipt_tek_imlecle()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var now = DateTimeOffset.UtcNow;
        var username = NewUsername();
        var customer = await AddCustomerAsync(license, username);

        async Task<BankTransaction> ApprovedAsync(DateTimeOffset approvedAt)
        {
            var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, approvedAt.AddMinutes(-30),
                row: m => Propose(m, customer));
            await ConfirmOkAsync(tenant.Client, tx.Id, customer, revision: 1);
            await ShiftBankApprovalAsync(tx.Id, approvedAt);
            return tx;
        }

        var c1At = now.AddHours(-1);
        var c1 = await AddClosedAsync(license, c1At);
        var tieAt = now.AddHours(-2);
        var tied = new[] { await ApprovedAsync(tieAt), await ApprovedAsync(tieAt) }.OrderByDescending(t => t.Id).ToList();
        var c47 = await AddClosedAsync(license, now.AddHours(-47));
        var b49 = await ApprovedAsync(now.AddHours(-49));
        var d29 = await AddClosedAsync(license, now.AddDays(-29));
        await ApprovedAsync(now.AddDays(-31));
        var reverted = await ApprovedAsync(now.AddHours(-3));
        (await RevertRawAsync(tenant.Client, reverted.Id, RevertBody("other", 2))).StatusCode
            .Should().Be(HttpStatusCode.OK, "ön koşul: geri alınan banka satırı Rejected");

        var expected = new[] { c1.Id, tied[0].Id, tied[1].Id, c47.Id, b49.Id, d29.Id };
        foreach (var take in new[] { 1, 2 })
        {
            var viewedBefore = (await ListViewedAsync(license)).Count;
            var pages = await PagesAsync(tenant.Client, take);
            pages.SelectMany(p => p.Items.Select(i => i.Id)).Should().Equal(expected,
                "{0}'lik sayfalarda kayıp ve tekrar yok", take);
            foreach (var page in pages.SkipLast(1))
            {
                page.Items.Should().HaveCount(take, "son sayfadan önceki sayfalar dolu");
                page.NextCursor.Should().Be(TickCursor.Encode(page.Items[^1].DecidedAt!.Value, page.Items[^1].Id),
                    "imleç S3a'nın biçimi: (onay anı, hareket Id'si)");
            }
            pages[^1].NextCursor.Should().BeNull();
            var viewed = (await ListViewedAsync(license)).Skip(viewedBefore).ToList();
            viewed.Select(TxIdsOf).Should().BeEquivalentTo(pages.Select(p => p.Items.Select(i => i.Id).ToList()),
                o => o.WithStrictOrdering(), "satır dönen her sayfa tek ListViewed yazar, yalnız o sayfanın Id'leriyle");
            if (take == 2)
                pages[0].Items.Select(i => i.Id).Should().Equal(new[] { c1.Id, tied[0].Id },
                    "eşit anlı iki banka ödemesi sayfa sınırına düşer");
        }
        (await ListAsync(tenant.Client, "approved", cursor: TickCursor.Encode(c1At, c1.Id), take: 2)).Items.Select(i => i.Id)
            .Should().Equal(new[] { tied[0].Id, tied[1].Id }, "S3a'nın kapanış için ürettiği imleç aynı sırayı sürdürür");

        var staffItems = (await ListAsync(staff.Client, "approved")).Items;
        staffItems.Select(i => i.Id).Should().Equal(c1.Id, tied[0].Id, tied[1].Id, c47.Id);
        (await CountAsync(staff.Client)).Revertable.Should().BeTrue();
        (await CountAsync(tenant.Client)).Revertable.Should().BeTrue();

        var bankPayment = (await BankPaymentsAsync(tied[0].Id)).Single();
        var customerRef = new BankCustomerRef(customer.ToString("N"), username, Platform);
        staffItems[1].Should().BeEquivalentTo(new BankTransferItem(tied[0].Id, 2, "approved", tied[0].Amount, tied[0].OccurredAt,
            IbanMasked: null, Description: BankDescriptionMasker.Mask(tied[0].Description), DescriptionPurged: false,
            Proposal: customerRef, ManualCustomer: null, Layer: "usernameindescription", Candidates: [], AskReasons: [],
            Requests: null, DismissReason: null, DecidedAt: tieAt, ApprovalSource: "bankhuman", ApprovedBy: "owner",
            PaymentId: bankPayment.Id, Customer: customerRef, TransactionDeleted: false, ShipmentState: "needsdecision"));
        staffItems[0].Should().BeEquivalentTo(new
        {
            Id = c1.Id, DecisionRevision = (int?)1, Decision = "closedbyreceipt", DecidedAt = (DateTimeOffset?)c1At,
            ApprovalSource = (string?)null, ApprovedBy = (string?)null, PaymentId = (Guid?)null, Customer = (BankCustomerRef?)null,
            TransactionDeleted = false, ShipmentState = (string?)null,
        }, "ödemesiz ve olaysız kapanışın Onaylananlar alanları boş");

        var other = await TenantAsync();
        var otherLicense = await AddLicenseAsync(other.CustomerId);
        var otherStaff = await OperatorClientAsync(other.Client, OperatorRoles.Staff);
        var otherCustomer = await AddCustomerAsync(otherLicense, NewUsername());
        var old = await AddTransferAsync(otherLicense, PaymentMatchDecision.Awaiting, now.AddHours(-50),
            row: m => Propose(m, otherCustomer));
        await ConfirmOkAsync(other.Client, old.Id, otherCustomer, revision: 1);
        await ShiftBankApprovalAsync(old.Id, now.AddHours(-49));

        (await CountAsync(otherStaff.Client)).Revertable.Should().BeFalse("personelin 48 saatlik penceresi boş");
        (await ListAsync(otherStaff.Client, "approved")).Items.Should().BeEmpty();
        (await ListViewedAsync(otherLicense)).Should().BeEmpty("boş sayfa okuma denetimi yazmaz");
        (await CountAsync(other.Client)).Revertable.Should().BeTrue("sahibin 30 günlük penceresi dolu");
        (await ListAsync(other.Client, "approved")).Items.Select(i => i.Id).Should().Equal(old.Id);
    }

    /// <summary>Hareketi silinmiş onay (tasarım §6, §11.2, §12, §13; S3b planı Karar 15, 18; Görev 13'ün liste iddiaları): "Evet"in
    /// banka satırı ve "Evet"le onaylanan dekont ("Bu dekontu onayla"), hareketleri üretimin silme yollarından biriyle silinmiş (180.
    /// gün saklama işi, hesabın reddi, "Kaldır ve sil"; sonuncusunda lisans <c>stopped</c> olur, liste yine açık). Geri almadan önce
    /// ikisi de Onaylananlar'dadır, yalnız ödeme alanlarıyla ve "banka hareketi silindi" notuyla (<c>transactionDeleted</c>): Id hareketin
    /// Id'si, revizyon boş (karar satırı hareketle gitti), karar ödemenin kaynağından (<c>approved</c>), tutar ve an ödemeden, açıklama,
    /// maske, öneri ve nedenler yok; kaynak, onaylayan (hareketin <c>Confirmed</c> olayı FK'sızdır, kalır), ödeme, müşteri ve kargo adımı
    /// döner. <c>revertable</c> doğru. Revizyonsuz geri almadan sonra ikisi de listede yok, <c>revertable</c> yanlış. Okuma denetimi
    /// yalnız Id'leri yazar.</summary>
    [Theory]
    [InlineData("180-gun")]
    [InlineData("hesap-reddi")]
    [InlineData("kaldir-ve-sil")]
    public async Task Hareketi_silinmis_onay_yalniz_odeme_alanlariyla_not_ile(string yol)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul: onaylar enabled'da verilir");
        var now = DateTimeOffset.UtcNow;
        var username = NewUsername();
        var customer = await AddCustomerAsync(license, username);
        var bankTx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-4), 300m,
            row: m => Propose(m, customer));
        var receiptTx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), 200m,
            row: m => Propose(m, customer));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-3.5), 200m, customer);
        await ConfirmOkAsync(tenant.Client, bankTx.Id, customer, revision: 1);
        await ConfirmOkAsync(tenant.Client, receiptTx.Id, customer, revision: 1, receipt: receipt.Id, receiptStatus: "pending");
        var bank = (await BankPaymentsAsync(bankTx.Id)).Should().ContainSingle().Subject;
        var approvedReceipt = await PaymentAsync(receipt.Id);
        approvedReceipt.ApprovalSource.Should().Be(PaymentApprovalSource.BankHuman, "ön koşul: Evet dekontu");

        await DeleteTransactionsAsync(yol, license, bankTx, receiptTx);

        var customerRef = new BankCustomerRef(customer.ToString("N"), username, Platform);
        var items = (await ListAsync(tenant.Client, "approved")).Items;
        items.Should().BeEquivalentTo(new[]
        {
            new BankTransferItem(receiptTx.Id, null, "approved", approvedReceipt.Amount, approvedReceipt.PaidAt, IbanMasked: null,
                Description: null, DescriptionPurged: false, Proposal: null, ManualCustomer: null, Layer: null, Candidates: [],
                AskReasons: [], Requests: null, DismissReason: null, DecidedAt: approvedReceipt.ApprovedAt,
                ApprovalSource: "bankhuman", ApprovedBy: "owner", PaymentId: receipt.Id, Customer: customerRef,
                TransactionDeleted: true, ShipmentState: "needsdecision"),
            new BankTransferItem(bankTx.Id, null, "approved", bank.Amount, bank.PaidAt, IbanMasked: null, Description: null,
                DescriptionPurged: false, Proposal: null, ManualCustomer: null, Layer: null, Candidates: [], AskReasons: [],
                Requests: null, DismissReason: null, DecidedAt: bank.ApprovedAt, ApprovalSource: "bankhuman", ApprovedBy: "owner",
                PaymentId: bank.Id, Customer: customerRef, TransactionDeleted: true, ShipmentState: "needsdecision"),
        }, o => o.WithStrictOrdering(), $"{yol}: hareketi silinmiş onay yalnız ödeme alanlarıyla, onay anı azalan");
        TxIdsOf((await ListViewedAsync(license)).Last()).Should().Equal(receiptTx.Id, bankTx.Id);
        (await CountAsync(tenant.Client)).Revertable.Should().BeTrue(yol);

        foreach (var tx in new[] { bankTx, receiptTx })
            (await RevertRawAsync(tenant.Client, tx.Id, MissingRevertBody("other"))).StatusCode
                .Should().Be(HttpStatusCode.OK, $"{yol}: hareketsiz geri alma");

        (await ListAsync(tenant.Client, "approved")).Items.Should().BeEmpty($"{yol}: geri alınan onay listeden kalkar");
        (await CountAsync(tenant.Client)).Revertable.Should().BeFalse(yol);
    }

    /// <summary>Silinmiş müşterinin banka onayı (S3b planı Karar 22; Görev 12'nin servis testinin listesi): shopper silmesinin 2. adımı
    /// banka satırının <c>WpfCustomerId</c>'sini boşaltmış (dekontla aynı kural), KVKK silmesi karar satırının önerisini ve gerçek
    /// müşterisini boşaltmış, müşteri silinmiş. Satır Onaylananlar'da müşterisiz (<c>customer</c> boş; öneri de boş) ve geri alınabilir
    /// (<c>revertable</c> doğru, geri alma 200); geri almadan sonra listede yok.</summary>
    [Fact]
    public async Task Silinmis_musterinin_banka_onayi_listede_musterisiz_geri_alinabilir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var username = NewUsername();
        var customer = await AddCustomerAsync(license, username);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), row: m => Propose(m, customer));
        await ConfirmOkAsync(tenant.Client, tx.Id, customer, revision: 1);
        var payment = (await BankPaymentsAsync(tx.Id)).Single();
        await WithDbAsync(async db =>
        {
            (await db.Payments.SingleAsync(p => p.Id == payment.Id)).WpfCustomerId = null;
            BankSubjectScrub.MatchForCustomer(await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == tx.Id), customer, now);
            (await db.WpfCustomerProjections.SingleAsync(c => c.Id == customer)).MarkPurged(now);
            await db.SaveChangesAsync();
        });

        var resp = await SendAsync(tenant.Client, $"{Route}?state=approved");
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var item = JsonSerializer.Deserialize<BankTransferPage>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            .Items.Should().ContainSingle().Subject;
        (item.Id, item.PaymentId, item.ApprovalSource, item.TransactionDeleted).Should().Be((tx.Id, (Guid?)payment.Id,
            "bankhuman", false));
        (item.Customer, item.Proposal).Should().Be(((BankCustomerRef?)null, (BankCustomerRef?)null),
            "ödemenin müşteri bağı ve satırın önerisi silmeyle boşaldı");
        body.Should().NotContain(username, "silinmiş müşterinin kullanıcı adı yanıtta yok");
        (await CountAsync(tenant.Client)).Revertable.Should().BeTrue("müşterisiz onay da geri alınabilir");

        var revision = (await RowAsync(tx.Id)).DecisionRevision;
        (await RevertRawAsync(tenant.Client, tx.Id, RevertBody("data-subject-objection", revision))).StatusCode
            .Should().Be(HttpStatusCode.OK);
        (await ListAsync(tenant.Client, "approved")).Items.Should().BeEmpty();
    }

    /// <summary>Onaylayan ve kaynak (tasarım §6 "onaylayan (Owner / Staff / System)", §7; S3b planı Karar 18, 19): onaylayan hareketin son
    /// karar olayının aktörüdür, kaynak ödemenin <c>ApprovalSource</c>'u. Personelin "Evet"i <c>staff</c>, sahibin WPF'ten "Evet"i
    /// <c>owner</c> (ikisinde de <c>bankhuman</c>); değerlendirmenin doğrulanmış dekont bağıyla kapattığı havale <c>system</c>, kaynağı
    /// dekontunki (<c>receipthuman</c>), ödemesi dekont. Silinmiş müşterinin başvurusunda kullanıcı adı yok (Id ve platform döner; öneri
    /// de böyle), yanıtta hiç geçmez.</summary>
    [Fact]
    public async Task Onaylayan_ve_kaynak_olaydan_silinmis_musterinin_kullanici_adi_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var now = DateTimeOffset.UtcNow;
        var purgedUsername = NewUsername();
        var purged = await AddCustomerAsync(license, purgedUsername);
        var otherUsername = NewUsername();
        var other = await AddCustomerAsync(license, otherUsername, "tiktok");
        var byStaff = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-4), row: m => Propose(m, purged));
        var byWpf = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), row: m => Propose(m, other));
        await ConfirmOkAsync(staff.Client, byStaff.Id, purged, revision: 1);
        await ConfirmOkAsync(tenant.Client, byWpf.Id, other, revision: 1, userAgent: WpfUserAgent);
        // Değerlendirmenin kapattığı havale: onaylı dekont gap'te bekler, havale gelir, bağ doğrulanmış (öneri dekontun kişisi).
        var receipt = await AddReceiptAsync(license, PaymentStatus.Approved, now.AddHours(-2.5), 480m, other, withShopper: true);
        await ReconcileApprovalAsync(receipt);
        var closed = await AddTxAsync(license, now.AddHours(-2), 480m, $"HAVALE {otherUsername}");
        (await EvaluateAsync(closed)).Should().Be(BankEvaluationOutcome.ClosedByReceipt, "ön koşul: sistem kapattı");
        await WithDbAsync(async db =>
        {
            (await db.WpfCustomerProjections.SingleAsync(c => c.Id == purged)).MarkPurged(now);
            await db.SaveChangesAsync();
        });

        var resp = await SendAsync(tenant.Client, $"{Route}?state=approved");
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var items = JsonSerializer.Deserialize<BankTransferPage>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Items;
        items.Select(i => i.Id).Should().Equal(closed.Id, byWpf.Id, byStaff.Id);
        var purgedRef = new BankCustomerRef(purged.ToString("N"), null, Platform);
        var otherRef = new BankCustomerRef(other.ToString("N"), otherUsername, "tiktok");
        items.Select(i => (i.ApprovedBy, i.ApprovalSource, i.Customer, i.PaymentId)).Should().Equal(
            ((string?)"system", (string?)"receipthuman", (BankCustomerRef?)otherRef, (Guid?)receipt.Id),
            ("owner", "bankhuman", otherRef, (await BankPaymentsAsync(byWpf.Id)).Single().Id),
            ("staff", "bankhuman", purgedRef, (await BankPaymentsAsync(byStaff.Id)).Single().Id));
        items[2].Proposal.Should().Be(purgedRef, "silinmiş müşterinin önerisi de kullanıcı adsız");
        items[0].Decision.Should().Be("closedbyreceipt");
        body.Should().NotContain(purgedUsername, "silinmiş müşterinin kullanıcı adı yanıtta yok");
    }

    /// <summary><c>enabled</c> değilken Onaylananlar yalnız ödeme alanlarıyla (tasarım §2.7, §6; S3b planı Karar 18; S3a planının
    /// <c>Enabled_degilken_soru_listeleri_bos_approved_yalniz_odeme_alanlariyla</c>'sının genişlemesi): onaylar <c>enabled</c>'da verilir
    /// ("Evet"in banka satırı, "Bu dekontun havalesi"), sonra lisans <c>off</c> ya da <c>stopped</c> olur. Öğelerde müşteri, kaynak,
    /// onaylayan, ödeme, karar, revizyon, tutar, an, onay anı ve kargo adımı döner; hareket metni, maskeli IBAN, öneri, katman, nedenler,
    /// adaylar ve istekler dönmez (IBAN'ın maskesi de düz hâli de yanıtta yok). Satır dönen sayfa <c>ListViewed</c> yazar; sayaçta
    /// <c>revertable</c> doğru.</summary>
    [Theory]
    [InlineData("off")]
    [InlineData("stopped")]
    public async Task Enabled_degilken_approved_yalniz_odeme_alanlariyla(string hal)
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul: onaylar enabled'da verilir");
        var now = DateTimeOffset.UtcNow;
        var username = NewUsername();
        var customer = await AddCustomerAsync(license, username);
        var iban = BankHasherTests.TestIban();
        void Iban(BankTransaction t)
        {
            t.Description = $"HAVALE {iban}";
            t.CounterpartyIbanMasked = BankHasher.MaskIban(iban);
        }

        var bankTx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), 150m,
            row: m => Propose(m, customer), shape: Iban);
        await ConfirmOkAsync(tenant.Client, bankTx.Id, customer, revision: 1);
        var linkedTx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), 120m,
            row: m => Propose(m, customer), shape: Iban);
        var receipt = await AddReceiptAsync(license, PaymentStatus.Approved, now.AddHours(-2.5), 120m, customer);
        await ConfirmOkAsync(tenant.Client, linkedTx.Id, customer, revision: 1, receipt: receipt.Id, receiptStatus: "approved");
        var bank = (await BankPaymentsAsync(bankTx.Id)).Single();
        var linkedRow = await RowAsync(linkedTx.Id);
        linkedRow.Decision.Should().Be(PaymentMatchDecision.ClosedByReceipt, "ön koşul: Bu dekontun havalesi");
        (await SetStateAsync(license, hal)).Should().Be(await GateAsync(license), "ön koşul: lisans enabled değil");
        (await GateAsync(license)).Should().NotBe(BankQuestionState.Enabled);

        var resp = await SendAsync(tenant.Client, $"{Route}?state=approved");
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var items = JsonSerializer.Deserialize<BankTransferPage>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Items;
        var customerRef = new BankCustomerRef(customer.ToString("N"), username, Platform);
        items.Should().BeEquivalentTo(new[]
        {
            new BankTransferItem(linkedTx.Id, 2, "closedbyreceipt", 120m, linkedTx.OccurredAt, IbanMasked: null, Description: null,
                DescriptionPurged: false, Proposal: null, ManualCustomer: null, Layer: null, Candidates: [], AskReasons: [],
                Requests: null, DismissReason: null, DecidedAt: linkedRow.DecidedAt, ApprovalSource: "receipthuman",
                ApprovedBy: "owner", PaymentId: receipt.Id, Customer: customerRef, TransactionDeleted: false, ShipmentState: null),
            new BankTransferItem(bankTx.Id, 2, "approved", 150m, bankTx.OccurredAt, IbanMasked: null, Description: null,
                DescriptionPurged: false, Proposal: null, ManualCustomer: null, Layer: null, Candidates: [], AskReasons: [],
                Requests: null, DismissReason: null, DecidedAt: bank.ApprovedAt, ApprovalSource: "bankhuman", ApprovedBy: "owner",
                PaymentId: bank.Id, Customer: customerRef, TransactionDeleted: false, ShipmentState: "needsdecision"),
        }, o => o.WithStrictOrdering(), $"{hal}: müşteri ve kaynak döner, açıklama ve maske yok");
        foreach (var leaked in new[] { iban, BankHasher.MaskIban(iban) })
            body.Should().NotContain(leaked, $"{hal}: hareket metni ve maskeli IBAN dönmez");
        TxIdsOf((await ListViewedAsync(license)).Should().ContainSingle().Subject).Should().Equal(linkedTx.Id, bankTx.Id);
        var count = await CountAsync(tenant.Client);
        (count.Enabled, count.Revertable).Should().Be((false, true), hal);
    }

    /// <summary>Panel lisansına banka ödemesi olan lisans da girer (S3b planı Karar 18; S3a Karar 16'nın genişlemesi, S3a planının
    /// <c>Panel_lisansi_baglantili_ya_da_Sinceli_en_eskisi_bankasiz_kiracida_sayac_bos</c>'unun genişlemesi): bağlantısız, <c>Since</c>'siz
    /// ama banka ödemesi (<c>BankTransactionId</c> dolu) olan lisans, kiracının <c>Since</c>'li daha yeni lisansının önünde seçilir: sayacı
    /// <c>off</c>, <c>revertable</c> doğru, Onaylananlar ödemeyi (hareketi yok) gösterir; <c>sales/state</c>'in kendi lisans sayacı da dolu,
    /// bankasız lisansınki boş. Kontrolcü kararı K-15a (banka lisansı tek tanım): dekont onayı aynı tanımı okur; bu lisans onda da banka
    /// lisansıdır, kilitli Aynı/Ayrı araması koşar ve banka ödemesini aday bulur (409 <c>bank-payment-choice-required</c>), dekont
    /// beklemede kalır.</summary>
    [Fact]
    public async Task Panel_lisansina_banka_odemeli_lisans_girer()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = await TenantAsync();
        var bankless = await AddLicenseAsync(tenant.CustomerId, flag: false, withSince: false, connection: null,
            issuedAt: now.AddDays(-300));
        var paid = await AddLicenseAsync(tenant.CustomerId, flag: false, withSince: false, connection: null,
            issuedAt: now.AddDays(-200));
        var newer = await AddLicenseAsync(tenant.CustomerId, issuedAt: now.AddDays(-100));
        (await GateAsync(paid)).Should().Be(BankQuestionState.Off, "ön koşul: bağlantısız, Since'siz");
        (await GateAsync(newer)).Should().Be(BankQuestionState.Enabled, "ön koşul: daha yeni, Since'li");
        await AddClosedAsync(newer, now.AddDays(-1));
        var username = NewUsername();
        var customer = await AddCustomerAsync(paid, username);
        var paidAt = now.AddHours(-6);
        var bankPayment = await AddBankPaymentAsync(paid, 250m, paidAt, customer, approvedAt: now.AddHours(-5));

        var item = (await ListAsync(tenant.Client, "approved")).Items.Should().ContainSingle().Subject;
        (item.Id, item.PaymentId, item.TransactionDeleted, item.Customer).Should().Be((bankPayment.BankTransactionId!.Value,
            (Guid?)bankPayment.Id, true, (BankCustomerRef?)new BankCustomerRef(customer.ToString("N"), username, Platform)));
        (await CountAsync(tenant.Client)).Should().Be(new BankCountDto(Enabled: false, Stopped: false, Revertable: true,
            Awaiting: 0, Unmatched: 0, LastBankDataAt: null, StuckCount: 0, ShippingPending: 0, FeedStale: false));
        using (var scope = _factory.Services.CreateScope())
        {
            var reader = scope.ServiceProvider.GetRequiredService<BankTransferReader>();
            (await reader.LicenseCountAsync(paid, now, CancellationToken.None)).Should().NotBeNull("sales/state'in sayacı dolu");
            (await reader.LicenseCountAsync(bankless, now, CancellationToken.None)).Should().BeNull("bankasız lisansta boş");
        }

        var receipt = await AddReceiptAsync(paid, PaymentStatus.Pending, paidAt.AddHours(1), 250m, customer);
        var resp = await tenant.Client.PostAsync($"/api/panel/payments/{receipt.Id}/approve", null);
        var json = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, json);
        using (var doc = JsonDocument.Parse(json))
        {
            doc.RootElement.GetProperty("title").GetString().Should().Be("bank-payment-choice-required",
                "dekont onayında da banka lisansı: Aynı/Ayrı araması koşar");
            doc.RootElement.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("paymentId").GetGuid())
                .Should().Equal(bankPayment.Id);
        }
        (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Pending, "409 yazmaz");
    }

    /// <summary>Plan dışı (kontrolcü notu 3; S3b planı Karar 16, 18): Onaylananlar'ın personel penceresi, sayacın <c>revertable</c>'ı
    /// ve geri alma ucunun 403 <c>revert-window</c>'u tek kuraldır (<see cref="BankTransferReader.InApprovedWindow"/>; onay anı banka
    /// ödemesinde <c>ApprovedAt</c>, <c>ClosedByReceipt</c>'te <c>DecidedAt</c>). 48 saat sınırının iki yanında (47 ve 49 saat; banka
    /// ödemesi ve "Bu dekontun havalesi") liste, sayaç ve uç uyuşur: listedekiler personelce geri alınır (200), listede olmayanlar 403
    /// alır; listedekiler geri alınınca personelin listesi boş, sayacı yanlış, kalanlar yine 403. Onay anı bilinmeyen banka ödemesi
    /// listede yok, personel onu geri alamaz (Görev 12'nin temkinli kuralı). Sahibin sunucu penceresi yok: hepsini geri alır.</summary>
    [Fact]
    public async Task Personel_penceresi_liste_sayac_ve_geri_alma_ucunda_ayni()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license, NewUsername());

        async Task<BankTransaction> BankAsync(DateTimeOffset? approvedAt, int hoursAgo)
        {
            var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-hoursAgo),
                row: m => Propose(m, customer));
            await ConfirmOkAsync(tenant.Client, tx.Id, customer, revision: 1);
            await ShiftBankApprovalAsync(tx.Id, approvedAt);
            return tx;
        }

        async Task<BankTransaction> LinkedAsync(DateTimeOffset decidedAt, decimal amount)
        {
            var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), amount,
                row: m => Propose(m, customer));
            var receipt = await AddReceiptAsync(license, PaymentStatus.Approved, now.AddHours(-1.5), amount, customer);
            await ConfirmOkAsync(tenant.Client, tx.Id, customer, revision: 1, receipt: receipt.Id, receiptStatus: "approved");
            await ShiftClosureAsync(tx.Id, decidedAt);
            return tx;
        }

        var b47 = await BankAsync(now.AddHours(-47), 50);
        var b49 = await BankAsync(now.AddHours(-49), 51);
        var unknown = await BankAsync(null, 52);
        var c46 = await LinkedAsync(now.AddHours(-46), 310m);
        var c49 = await LinkedAsync(now.AddHours(-49), 320m);

        (await ListAsync(staff.Client, "approved")).Items.Select(i => i.Id).Should().Equal(new[] { c46.Id, b47.Id },
            "personel penceresi: 48 saatten yeni onaylar");
        (await CountAsync(staff.Client)).Revertable.Should().BeTrue();
        foreach (var (why, tx) in new[] { ("49 saatlik banka ödemesi", b49), ("49 saatlik kapanış", c49), ("anı bilinmeyen onay", unknown) })
            await ExpectRevertWindowAsync(staff.Client, tx.Id, why);
        foreach (var tx in new[] { b47, c46 })
            (await RevertRawAsync(staff.Client, tx.Id, RevertBody("other", 2))).StatusCode
                .Should().Be(HttpStatusCode.OK, "listedeki onayı personel geri alır");

        (await ListAsync(staff.Client, "approved")).Items.Should().BeEmpty();
        (await CountAsync(staff.Client)).Revertable.Should().BeFalse("personelin penceresi boş: düğme yok");
        foreach (var (why, tx) in new[] { ("49 saatlik banka ödemesi", b49), ("49 saatlik kapanış", c49), ("anı bilinmeyen onay", unknown) })
            await ExpectRevertWindowAsync(staff.Client, tx.Id, $"{why}: liste göstermez, uç da reddeder");
        foreach (var tx in new[] { b49, c49, unknown })
            (await RevertRawAsync(tenant.Client, tx.Id, RevertBody("other", 2))).StatusCode
                .Should().Be(HttpStatusCode.OK, "sahibin sunucu penceresi yok");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Tenant(HttpClient Client, Guid CustomerId);

    private async Task<Tenant> TenantAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        return new Tenant(client, customerId);
    }

    /// <summary>Kiracının verilen roldeki operatörünü açar; jetonunu taşıyan istemciyi ve operatör Id'sini döner. Giriş bilgisi
    /// üretilir.</summary>
    private async Task<(HttpClient Client, Guid OperatorId)> OperatorClientAsync(HttpClient owner, string role)
    {
        var email = $"op-{Guid.NewGuid():N}@example.com";
        var credential = $"pw-{Guid.NewGuid():N}";
        (await owner.PostAsJsonAsync("/api/panel/operators", new { email, name = "Operatör", password = credential, role }))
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

    /// <summary>Kiracının lisansı (kaydeder). Varsayılan: geçerli, soru bayrağı açık, <c>Since</c> üç gün önce, eşleştirmeye açık
    /// bağlantı (<c>enabled</c>). <paramref name="connection"/> null ise bağlantı yok.</summary>
    private async Task<Guid> AddLicenseAsync(Guid customerId, bool flag = true, bool withSince = true,
        ObifinConnectionStatus? connection = ObifinConnectionStatus.Verified, DateTimeOffset? issuedAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"LDK-ONAY-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = issuedAt ?? now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = flag,
                BankQuestionsSince = withSince ? now.AddDays(-3) : null,
            });
            if (connection is { } status)
                db.ObifinConnections.Add(new ObifinConnection
                {
                    Id = Guid.NewGuid(), LicenseId = id, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                    Status = status, CreatedAt = now, UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Lisansı verilen hâle getirir (kaydeder): <c>stopped</c> bağlantıyı durdurur, <c>off</c> bayrağı kapatır
    /// (<c>Since</c> ve bağlantı kalır). Beklenen hâli döner.</summary>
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
        return hal == "stopped" ? BankQuestionState.Stopped : BankQuestionState.Off;
    }

    private static string NewLetters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Üretilmiş kullanıcı adı: yalnız harf (açıklamada tek parça eşleşir).</summary>
    private static string NewUsername() => $"alici_{NewLetters(10)}";

    /// <summary>Müşteri kaydı (kaydeder).</summary>
    private async Task<Guid> AddCustomerAsync(Guid license, string username, string platform = Platform)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = platform, Username = username, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gelen hareket (kaydeder): çekim anı işlem anı, Obifin hesabı 1 (hesap reddinin hesabı).</summary>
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

    /// <summary>Gelen hareket ve eşleşme satırı (kaydeder): karar, revizyon 1 (<c>None</c>'da 0), kişi düzeyi sürüm.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, PaymentMatchDecision decision, DateTimeOffset occurredAt,
        decimal amount = 100m, Action<PaymentMatch>? row = null, Action<BankTransaction>? shape = null)
    {
        var tx = await AddTxAsync(license, occurredAt, amount, shape: shape);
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

    /// <summary>Dekonta bağlı kapanmış havale (kaydeder; <c>ClosedByReceipt</c>, karar anı <paramref name="decidedAt"/>, ödemesiz ve
    /// olaysız).</summary>
    private Task<BankTransaction> AddClosedAsync(Guid license, DateTimeOffset decidedAt) =>
        AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, decidedAt.AddMinutes(-30), row: m =>
        {
            m.DecidedAt = decidedAt;
            m.Status = PaymentMatchStatus.ConfirmedByHuman;
        });

    /// <summary>Dekont (kaydeder): durum, ödeme anı, tutar ve müşteri. Onaylı dekont düz onayın damgasıyla (kaynak
    /// <c>ReceiptHuman</c>). <paramref name="withShopper"/> ise müşterinin shopper'ı ve lisanstaki bağlantısıyla (onay bağdaştırması
    /// müşteriyi bağlantıdan çözer). Kimlikler ve telefon üretilir.</summary>
    private async Task<Payment> AddReceiptAsync(Guid license, PaymentStatus status, DateTimeOffset paidAt, decimal amount,
        Guid? customer, bool withShopper = false)
    {
        var now = DateTimeOffset.UtcNow;
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, WpfCustomerId = customer, PayerName = "", Amount = amount, PaidAt = paidAt,
            ReferansNo = $"r-{Guid.NewGuid():N}", Status = status,
            ApprovalSource = status == PaymentStatus.Approved ? PaymentApprovalSource.ReceiptHuman : null,
            ApprovedAt = status == PaymentStatus.Approved ? paidAt.AddMinutes(30) : null, CreatedAt = paidAt, UpdatedAt = now,
        };
        await WithDbAsync(async db =>
        {
            if (withShopper && customer is { } wpfCustomerId)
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

    /// <summary>Banka satırı (kaydeder; S3b'nin "Evet"inin biçimi, hareketsiz): onaylı, <c>BankHuman</c>, hareket Id'si üretilir (hareket
    /// yok: silinmiş sayılır), tutar ve ödeme anı verilen.</summary>
    private async Task<Payment> AddBankPaymentAsync(Guid license, decimal amount, DateTimeOffset paidAt, Guid customer,
        DateTimeOffset approvedAt)
    {
        var txId = Guid.NewGuid();
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.BankHuman, Amount = amount, PaidAt = paidAt, PayerName = "",
            ReferansNo = $"bank:{txId:N}:1", WpfCustomerId = customer, BankTransactionId = txId, ApprovedAt = approvedAt,
            CreatedAt = approvedAt, UpdatedAt = approvedAt,
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
        });
        return payment;
    }

    /// <summary>Banka onayının anını kaydırır (kaydeder): banka ödemesinin <c>ApprovedAt</c>'i (boş da olabilir: anı bilinmeyen onay)
    /// ve verilmişse karar satırının <c>DecidedAt</c>'i.</summary>
    private Task ShiftBankApprovalAsync(Guid txId, DateTimeOffset? approvedAt) =>
        WithDbAsync(async db =>
        {
            var row = await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == txId);
            (await db.Payments.SingleAsync(p => p.Id == row.PaymentId)).ApprovedAt = approvedAt;
            if (approvedAt is { } at) row.DecidedAt = at;
            await db.SaveChangesAsync();
        });

    /// <summary>Dekonta bağlı kapanışın karar anını kaydırır (kaydeder).</summary>
    private Task ShiftClosureAsync(Guid txId, DateTimeOffset decidedAt) =>
        WithDbAsync(async db =>
        {
            (await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == txId)).DecidedAt = decidedAt;
            await db.SaveChangesAsync();
        });

    /// <summary>Dekont onayının bağdaştırma işi, kendi kapsamında.</summary>
    private async Task ReconcileApprovalAsync(Payment receipt)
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

    /// <summary>Hareketleri üretimin silme yollarıyla siler (S3b planı Görev 13'ün deseni; tasarım §11.2, §12), işler üretimin
    /// DI'ından: <c>180-gun</c> saklama işi (hareketlerin işlem ve çekim anı 181 gün geriye çekilir; iş bütün lisanslarda koşar, bu
    /// sınıfın öbür hareketleri 180 günden yenidir), <c>hesap-reddi</c> hareketlerin hesabının (Obifin hesabı 1) reddi,
    /// <c>kaldir-ve-sil</c> yöneticinin "Kaldır ve sil"i. Sonra hareketler ve karar satırları yoktur (ön koşul iddia edilir).</summary>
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

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string url, string? userAgent = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (userAgent is not null) request.Headers.UserAgent.ParseAdd(userAgent);
        return await client.SendAsync(request);
    }

    private static async Task<BankTransferPage> ListAsync(HttpClient client, string state, string? cursor = null, int? take = null)
    {
        var url = $"{Route}?state={state}"
                  + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")
                  + (take is null ? "" : $"&take={take}");
        var resp = await SendAsync(client, url);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankTransferPage>())!;
    }

    /// <summary>Onaylananlar'ın bütün sayfaları, imleci izleyerek.</summary>
    private static async Task<List<BankTransferPage>> PagesAsync(HttpClient client, int take)
    {
        var pages = new List<BankTransferPage> { await ListAsync(client, "approved", take: take) };
        while (pages[^1].NextCursor is { } cursor && pages.Count < 20)
            pages.Add(await ListAsync(client, "approved", cursor, take));
        return pages;
    }

    private static async Task<BankCountDto> CountAsync(HttpClient client)
    {
        var resp = await client.GetAsync($"{Route}/count");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankCountDto>())!;
    }

    /// <summary>"Evet" (<c>POST {id}/confirm</c>): müşteri seçicinin hex'iyle, istek kimliği üretilir, istek seçimi boş;
    /// <paramref name="receipt"/> dekont kolu, <paramref name="receiptStatus"/> dekontun ekranda görülen hâli.</summary>
    private static async Task ConfirmOkAsync(HttpClient client, Guid txId, Guid customer, int revision, Guid? receipt = null,
        string? receiptStatus = null, string? userAgent = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/{txId}/confirm")
        {
            Content = JsonContent.Create(new
            {
                wpfCustomerId = customer.ToString("N"),
                decisionRevision = revision,
                requestId = Guid.NewGuid(),
                receiptPaymentId = receipt,
                receiptStatus,
                paymentRequests = Array.Empty<object>(),
            }),
        };
        if (userAgent is not null) request.Headers.UserAgent.ParseAdd(userAgent);
        var resp = await client.SendAsync(request);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Geri almanın gövdesi: gerekçe telde kebab, istek kimliği üretilir.</summary>
    private static object RevertBody(string reason, int revision) =>
        new { reason, decisionRevision = revision, requestId = Guid.NewGuid() };

    /// <summary>Hareketi silinmiş onayın geri almasının gövdesi (§6: <c>decisionRevision</c> yok).</summary>
    private static object MissingRevertBody(string reason) => new { reason, requestId = Guid.NewGuid() };

    private static Task<HttpResponseMessage> RevertRawAsync(HttpClient client, Guid txId, object body) =>
        client.PostAsJsonAsync($"{Route}/{txId}/revert", body);

    /// <summary>Personelin geri alması 403 <c>revert-window</c> alır (revizyon 2: "Evet"in ya da "Bu dekontun havalesi"nin yazdığı).</summary>
    private static async Task ExpectRevertWindowAsync(HttpClient client, Guid txId, string because)
    {
        var resp = await RevertRawAsync(client, txId, RevertBody("other", 2));
        var json = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{because}: {json}");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("title").GetString().Should().Be("revert-window", because);
    }

    private Task<List<BankDecisionEvent>> ListViewedAsync(Guid license) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == license && e.Action == BankDecisionActions.ListViewed)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync());

    /// <summary><c>ListViewed</c> olayının listelediği hareketler; <c>DetailsJson</c>'da başka alan yoktur (yalnız Id'ler).</summary>
    private static IReadOnlyList<Guid> TxIdsOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var details = document.RootElement;
        details.EnumerateObject().Select(p => p.Name).Should().Equal("txIds");
        return details.GetProperty("txIds").EnumerateArray().Select(id => id.GetGuid()).ToList();
    }

    private Task<PaymentMatch> RowAsync(Guid txId) =>
        WithDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId));

    private Task<Payment> PaymentAsync(Guid paymentId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId));

    /// <summary>Hareketi onaylatan banka satırları (<c>Source = Bank</c>).</summary>
    private Task<List<Payment>> BankPaymentsAsync(Guid txId) =>
        WithDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == txId && p.Source == PaymentSource.Bank).ToListAsync());
}
