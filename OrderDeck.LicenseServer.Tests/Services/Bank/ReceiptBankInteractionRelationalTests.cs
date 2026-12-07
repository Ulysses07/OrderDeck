using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Dekont onayının banka yan etkileri GERÇEK SQL Server'da, RCSI açık (banka havalesi spec'i 2026-10-10 §4.4, §5.3; S3b planı Görev
/// 10, Karar 11 c-g, Review Focus 2): (1) Aynı/Ayrı araması <c>Payments</c>'ı kilitli okur (<c>READCOMMITTEDLOCK</c>), uçuştaki
/// "Evet"in banka ödemesinde bekler ve commit'ten sonra seçim ister: RCSI'da düz okuma onu görmez, para iki kez onaylanırdı. (2) Soru
/// kapanışı ile "Evet" aynı satırda çarpışır, iki sırada da tek kazanan: dekont önce kapatırsa "Evet" eski revizyonla
/// <c>already-decided</c>; "Evet" önce onaylarsa dekontun yeniden denemesi onun ödemesini aday bulur, seçim ister. (3) İki dekont aynı
/// soruyu kapatamaz: kaybedenin yeniden denemesi soruyu kapalı bulur, düz onaylar. (4) "Tümünü onayla" (panelin eşzamanlı istekleri)
/// seçim isteyeni atlar, öbürleri 204. Plan dışı: (5) "Aynı ödeme" banka ödemesini kilitli (<c>UPDLOCK</c>) okur, taramanın değerine
/// güvenmez: taramadan sonra reddedilen ödemenin commit'ini bekler, 409 <c>stale</c> (Karar 11 d; K-10a); (6) bankasız lisans ve
/// adaysız, bayrağı kapalı banka lisansı işlem açmaz (Karar 11 g), kilitli arama yalnız banka lisansında koşar. Tek tahsisin geri
/// alınması (S3b planı Görev 14, Karar 17): (7) dekont tahsisinin geri alınması ile "Evet" ("Bu dekontu onayla") aynı kişi×kapsamın
/// kayıt jetonunda çarpışır, iki sırada; (8) aynı <c>requestId</c>'li ikinci geri alma ilkinin commit'ini iki okuması arasında
/// görürse 200 ve ilk yanıt, tek olay (Karar 17'nin sırası: önce tahsis satırı, sonra bu isteğin olayı). İnceleme bulgusu: (9) kilitli
/// arama yalnız lisansın harekete bağlı ödemelerini okur, banka dışı onaylı dekontun satır kilidinde beklemez. Son inceleme bulguları:
/// (10) soru kapanışında hareket iki okuma arasında silinirse panelin dekont onayı yeniden denenir, 204; (11) aynı banka ödemesine iki
/// "Aynı ödeme" sıralanır, bekleyenin dekontunun <c>UpdatedAt</c>'i kilit beklemesinden sonra, kayıt anında damgalanır. Yarışlar sıraya
/// dayanır (<see cref="RaceSaveHook"/>, <see cref="ReadQueryHook"/>, işlem kancası), bekleme <see cref="BlockedRequestProbe"/> ile;
/// sabit süre yok, sonuç önce, bekleme en sonda iddia edilir. Değerler üretilir. Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ReceiptBankInteractionRelationalTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>Kalabalık lisans geçmişinin onaylı dekont sayısı (<see cref="AddApprovedHistoryAsync"/>): az satırlı tabloda iyileştirici
    /// süzgece bakmadan kümelenmiş indeksi tarar; bu kadar satırda (500'ü aşar, eski istatistik de tazelenir) aramanın prod'daki planı
    /// seçilir.</summary>
    private const int HistorySize = 600;

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    /// <summary>Uygulamanın her bağlamına bağlı okuma kancası (<see cref="ReadHookRelationalApiFactory.Queries"/>); kurulmamışken
    /// şeffaftır.</summary>
    private ReadHookRelationalApiFactory _factory = null!;

    /// <summary>Geçerli banka anahtarı (32 bayttan uzun), üretilir: bayraklı ve bağlantılı lisans <c>enabled</c> olur.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
    private static readonly BankActor OwnerApproving = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.ReceiptApproval);

    public ReceiptBankInteractionRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        _factory = new ReadHookRelationalApiFactory(_connStr);
        // Sunucu açılışı göçleri uygular; doğrudan bağlamlar aynı şemayı kullanır.
        _ = _factory.Services;
    }

    public Task DisposeAsync()
    {
        _factory.Queries.Disarm();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>(1) Uçuştaki "Evet" (öneri başka kişide, "Başka müşteri" ile dekontun kişisine; banka ödemesini yazdı, commit'i tutuluyor)
    /// varken aynı tutarlı dekont onaylanır: arama <c>Payments</c>'ı kilitli okuduğu için "Evet"in yeni satırında bekler; commit'ten
    /// sonra banka ödemesini görür ve seçim ister, dekont bekler. Soru dekontun kişisine önerili değildir: kapanış denenmez, bekleme ve
    /// sonuç yalnız aramanındır (düz okuma beklemez, ödemeyi görmez, dekontu onaylardı). İki kol: geçmişsiz lisans ve kalabalık
    /// geçmişli lisans (<see cref="HistorySize"/>; aramanın prod'daki planı, (9)'daki gibi filtreli <c>(LicenseId,
    /// BankTransactionId)</c> indeksi): "Evet"in satırı o indekse X kilitli bir anahtar ekler, arama onda da bekler (Karar 11 c).</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(HistorySize)]
    public async Task Dekont_onayi_ucustaki_Evetin_odemesini_bekler_secim_ister(int history)
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        await AddApprovedHistoryAsync(s.LicenseId, history);
        var now = DateTimeOffset.UtcNow;
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-3), 450m, proposed: s.Other);
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-2));
        var pause = new CommitPause();
        await using var confirming = NewDb(pause);
        Task<BankDecisionReply>? evet = null;
        Task<ReceiptApprovalResult>? approve = null;
        bool waited;
        try
        {
            evet = Task.Run(() => ConfirmAsync(confirming, s, tx, s.Customer));
            var session = await pause.Paused.WaitAsync(WaitLimit);
            approve = Task.Run(async () =>
            {
                await using var db = NewDb();
                return await ApproveAsync(db, s, receipt.Id);
            });
            waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, session, approve, WaitLimit);
        }
        finally
        {
            pause.Release();
        }
        var confirmed = await evet!.WaitAsync(WaitLimit);
        var result = await approve!.WaitAsync(WaitLimit);

        confirmed.Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: Evet yazıldı");
        var bank = (await BankPaymentsOfAsync(tx.Id)).Should().ContainSingle().Subject;
        result.Outcome.Should().Be(PaymentDecisionOutcome.BankChoiceRequired,
            "arama uçuştaki Evet'in commit'ini bekledi ve onun banka ödemesini aday buldu");
        result.Candidates.Select(c => c.PaymentId).Should().Equal(bank.Id);
        (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Pending, "seçim istenen dekont bekler");
        waited.Should().BeTrue("aramanın kilitli okuması uçuştaki Evet'in satır kilidinde bekledi");
    }

    /// <summary>(2) Soru kapanışı ile "Evet" aynı satırda (tasarım §5.3: <c>Decision</c> jetonu; S3b planı Karar 11 e, Görev 17'nin sırası),
    /// iki sırada tek kazanan. Dekont önce: kapanış revizyonu artırır, "Evet"in kaydı satırın jetonunda düşer, yeniden denemesi eski
    /// revizyonla <c>already-decided</c> (<c>closedbyreceipt</c>, 2) alır; banka ödemesi yok. "Evet" önce: dekontun kaydı satırın
    /// jetonunda düşer, yeniden denemesi "Evet"in banka ödemesini aday bulur ve seçim ister; dekont bekler, soru "Evet"in.</summary>
    [Theory]
    [InlineData("dekont-once")]
    [InlineData("evet-once")]
    public async Task Soru_kapanisi_ile_Evet_ayni_satirda_tek_kazanan(string sira)
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-3), 450m, proposed: s.Customer);
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-2));
        var hook = new RaceSaveHook();
        BankDecisionReply? confirmed = null;
        ReceiptApprovalResult? approval = null;
        if (sira == "dekont-once")
        {
            hook.Once(async () =>
            {
                await using var db = NewDb();
                approval = await ApproveAsync(db, s, receipt.Id);
            });
            await using var confirming = NewDb(hook);
            confirmed = await ConfirmAsync(confirming, s, tx, s.Customer);
        }
        else
        {
            hook.Once(async () =>
            {
                await using var db = NewDb();
                confirmed = await ConfirmAsync(db, s, tx, s.Customer);
            });
            await using var approving = NewDb(hook);
            approval = await ApproveAsync(approving, s, receipt.Id);
        }

        confirmed.Should().NotBeNull();
        approval.Should().NotBeNull();
        hook.ConcurrencyFailures.Should().Be(1, "kaybedenin kaydı satırın jetonunda düştü");
        var row = await RowAsync(tx.Id);
        var bankPayments = await BankPaymentsOfAsync(tx.Id);
        var actions = (await TransferEventsAsync(tx.Id)).Select(e => e.Action).ToList();
        if (sira == "dekont-once")
        {
            approval!.Outcome.Should().Be(PaymentDecisionOutcome.Decided);
            (confirmed!.Kind, confirmed.Decision, confirmed.DecisionRevision).Should().Be(
                (BankDecisionReplyKind.AlreadyDecided, (PaymentMatchDecision?)PaymentMatchDecision.ClosedByReceipt, (int?)2),
                "Evet eski revizyonla geldi; soru dekontla kapandı");
            (row.Decision, row.PaymentId, row.DecisionRevision).Should().Be(
                (PaymentMatchDecision.ClosedByReceipt, (Guid?)receipt.Id, 2));
            bankPayments.Should().BeEmpty("Evet ödeme yazmadı");
            actions.Should().Equal(BankDecisionActions.ReceiptClosed);
            (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Approved);
        }
        else
        {
            confirmed!.Kind.Should().Be(BankDecisionReplyKind.Ok);
            var bank = bankPayments.Should().ContainSingle("Evet'in banka ödemesi").Subject;
            approval!.Outcome.Should().Be(PaymentDecisionOutcome.BankChoiceRequired,
                "dekontun yeniden denemesi Evet'in ödemesini aday buldu");
            approval.Candidates.Select(c => c.PaymentId).Should().Equal(bank.Id);
            (row.Decision, row.PaymentId).Should().Be((PaymentMatchDecision.Approved, (Guid?)bank.Id), "soru Evet'in");
            actions.Should().Equal(BankDecisionActions.Confirmed);
            (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Pending, "dekont seçim bekler");
        }
    }

    /// <summary>(3) İki dekont aynı soruyu kapatamaz (tasarım §4.4: "tek bir soru"): ikinci dekontun onayı birincinin kaydından önce
    /// soruyu kapatır; birincinin kaydı satırın jetonunda düşer, yeniden denemesi soruyu kapalı bulur ve dekontu düz onaylar. Tek
    /// <c>ReceiptClosed</c> olayı, soru ikinci dekonta bağlı.</summary>
    [Fact]
    public async Task Iki_dekont_ayni_soruyu_kapatamaz()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-3), 450m, proposed: s.Customer);
        var first = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-2));
        var second = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-1));
        var hook = new RaceSaveHook();
        ReceiptApprovalResult? rival = null;
        hook.Once(async () =>
        {
            await using var db = NewDb();
            rival = await ApproveAsync(db, s, second.Id);
        });
        await using var approving = NewDb(hook);

        var result = await ApproveAsync(approving, s, first.Id);

        rival.Should().NotBeNull("kanca birinci dekontun kaydında tetiklenmeli");
        rival!.Outcome.Should().Be(PaymentDecisionOutcome.Decided);
        result.Outcome.Should().Be(PaymentDecisionOutcome.Decided, "kaybeden soruyu kapalı buldu, dekontu düz onayladı");
        hook.ConcurrencyFailures.Should().Be(1, "birincinin kaydı satırın jetonunda düştü");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.PaymentId, row.DecisionRevision).Should().Be(
            (PaymentMatchDecision.ClosedByReceipt, (Guid?)second.Id, 2), "soru ikinci dekontla kapandı");
        (await TransferEventsAsync(tx.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.ReceiptClosed,
            PaymentId = (Guid?)second.Id,
        });
        foreach (var receipt in new[] { first, second })
            (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Approved);
    }

    /// <summary>(4) "Tümünü onayla" (panelin <c>runBatch</c>'i: istekler eşzamanlı, gövdesiz): banka kaynaklı adayı olan dekontlar 409
    /// <c>bank-payment-choice-required</c> alır ve bekler, öbürleri 204 ile onaylanır (<c>ReceiptHuman</c>); 500 yok.</summary>
    [Fact]
    public async Task Tumunu_onayla_secim_isteyeni_atlar_oburleri_204()
    {
        await RcsiShouldBeOnAsync();
        var (_, tenant, jwt) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var s = await SeedAsync(ownerId: tenant);
        var now = DateTimeOffset.UtcNow;
        var asked = new List<Guid>();
        var plain = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            var customer = await AddProjectionAsync(s.LicenseId);
            var receipt = await AddReceiptAsync(s.LicenseId, customer, 450m, now.AddHours(-2));
            if (i % 2 == 0)
            {
                await AddBankPaymentAsync(s.LicenseId, customer, 450m, now.AddHours(-3));
                asked.Add(receipt.Id);
            }
            else
            {
                plain.Add(receipt.Id);
            }
        }
        var receipts = asked.Concat(plain).ToList();
        var clients = receipts.Select(_ => NewClient(jwt)).ToList();

        var responses = await Task.WhenAll(receipts.Select((id, i) =>
            clients[i].PostAsync($"/api/panel/payments/{id}/approve", null)));

        for (var i = 0; i < receipts.Count; i++)
        {
            var body = await responses[i].Content.ReadAsStringAsync();
            if (asked.Contains(receipts[i]))
            {
                responses[i].StatusCode.Should().Be(HttpStatusCode.Conflict, body);
                using var doc = JsonDocument.Parse(body);
                doc.RootElement.GetProperty("title").GetString().Should().Be("bank-payment-choice-required", body);
                (await PaymentAsync(receipts[i])).Status.Should().Be(PaymentStatus.Pending, "seçim isteyen dekont atlanır");
            }
            else
            {
                responses[i].StatusCode.Should().Be(HttpStatusCode.NoContent, body);
                var approved = await PaymentAsync(receipts[i]);
                (approved.Status, approved.ApprovalSource).Should().Be(
                    (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman));
            }
        }
    }

    /// <summary>(5) "Aynı ödeme" banka ödemesini kilitli okur (S3b planı Karar 11 d; kontrolcü kararı K-10a; plan dışı test): aday
    /// taramasından sonra, kilitli okumadan hemen önce rakip (geri almanın yerine) banka ödemesini reddeder; yazımı yapılmış,
    /// commit'i tutuluyor. Okuma <c>UPDLOCK</c>'la rakibin satır kilidinde bekler, commit'ten sonra ödemeyi onaylı görmez: 409
    /// <c>stale</c> (<see cref="PaymentDecisionOutcome.Conflict"/>), dekont bekler, olay yazılmaz. Taramanın değerine güvenseydi ya
    /// da kilitsiz okusaydı (RCSI'da ifadenin başındaki son commit: ödeme onaylı) dekont dayanaksız reddedilirdi.</summary>
    [Fact]
    public async Task Ayni_odeme_kilitli_okumada_banka_odemesi_artik_onayli_degilse_stale()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-2));
        var bank = await AddBankPaymentAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-3));
        var pause = new CommitPause();
        Task? revert = null;
        var hook = new ReadQueryHook();
        hook.Arm(sql => sql.Contains("UPDLOCK", StringComparison.Ordinal), async () =>
        {
            revert = Task.Run(async () =>
            {
                await using var db = NewDb(pause);
                await using var transaction = await db.Database.BeginTransactionAsync();
                var payment = await db.Payments.SingleAsync(p => p.Id == bank.Id);
                payment.Status = PaymentStatus.Rejected;
                payment.RejectedAt = DateTimeOffset.UtcNow;
                payment.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            });
            // Kilitli okuma rakip yazıp commit'te durunca koşar; rakip düşerse hatası onay isteğinden yüzeye çıkar.
            if (await Task.WhenAny(pause.Paused, revert).WaitAsync(WaitLimit) == revert) await revert;
        });
        Task<ReceiptApprovalResult>? approve = null;
        bool waited;
        try
        {
            approve = Task.Run(async () =>
            {
                await using var db = NewDb(hook);
                return await ApproveAsync(db, s, receipt.Id, new ReceiptBankChoice(Same: true, BankPaymentIds: [bank.Id]));
            });
            // Onay rakip commit'te durmadan biterse (kanca tetiklenmedi ya da rakip düştü) hatası burada yüzeye çıkar.
            if (await Task.WhenAny(pause.Paused, approve).WaitAsync(WaitLimit) == approve) await approve;
            pause.Paused.IsCompleted.Should().BeTrue("ön koşul: rakip kilitli okumadan önce yazdı, commit'i tutuluyor");
            waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, await pause.Paused, approve, WaitLimit);
        }
        finally
        {
            pause.Release();
        }
        var result = await approve!.WaitAsync(WaitLimit);
        await revert!.WaitAsync(WaitLimit);

        (await PaymentAsync(bank.Id)).Status.Should().Be(PaymentStatus.Rejected, "ön koşul: rakip banka ödemesini reddetti");
        result.Outcome.Should().Be(PaymentDecisionOutcome.Conflict,
            "kilitli okuma rakibin commit'ini bekledi ve banka ödemesini onaylı görmedi");
        (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Pending, "dekont reddedilmez");
        (await LicenseEventsAsync(s.LicenseId)).Should().BeEmpty("olay yazılmaz");
        waited.Should().BeTrue("kilitli okuma rakibin satır kilidinde bekledi");
    }

    /// <summary>(6) İşlem ve paylaşımlı kilit yalnız bayrak açıkken ya da banka adayı varken (S3b planı Karar 11 g; Review Focus 5;
    /// plan dışı test): bankasız lisansta dekont onayı işlem açmaz, kilitli arama ve havale okuması yapmaz (bugünkü yol); bayrağı
    /// kapalı, adaysız banka lisansında (prod'daki banka lisansı) arama kilitli okumayla koşar ama işlem açılmaz; <c>enabled</c>
    /// lisansta bir işlem açılır (paylaşımlı kilit onun içinde). Üçünde de dekont onaylanır.</summary>
    [Fact]
    public async Task Bankasiz_ve_bayragi_kapali_adaysiz_lisansta_islem_acilmaz_kilitli_arama_yalniz_banka_lisansinda()
    {
        await RcsiShouldBeOnAsync();
        foreach (var (hal, searches, transactions) in new[] { ("bankasiz", false, 0), ("off", true, 0), ("enabled", true, 1) })
        {
            var s = await SeedAsync(hal);
            var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, DateTimeOffset.UtcNow.AddHours(-2));
            var probe = new CommandProbe();
            await using var db = NewDb(probe);

            var result = await ApproveAsync(db, s, receipt.Id);

            result.Outcome.Should().Be(PaymentDecisionOutcome.Decided, hal);
            probe.Transactions.Should().Be(transactions, $"{hal}: işlem sayısı");
            probe.Commands.Any(c => c.Contains("READCOMMITTEDLOCK", StringComparison.Ordinal))
                .Should().Be(searches, $"{hal}: Aynı/Ayrı araması kilitli okumayla");
            if (hal == "bankasiz")
                probe.Commands.Should().NotContain(c => c.Contains("[PaymentMatches]", StringComparison.Ordinal)
                                                        || c.Contains("[BankTransactions]", StringComparison.Ordinal),
                    "bankasız lisansta havale okuması yok");
            (await PaymentAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Approved, hal);
        }
    }

    /// <summary>(7) Tek tahsisin geri alınması ile "Evet" aynı kişi×kapsamda (tasarım §5.3: tahsis yazan ya da geri alan her yol
    /// kişi×kapsamın kayıt jetonunu artırır; S3b planı Görev 14, Karar 17; Review Focus 1), iki sırada. Kişinin 300'lük kaydını panelden
    /// onaylanan 300'lük dekont kapattı (Karar 9'un tahsisi; kaydın jetonu 2, kayıt bağsız siparişiyle "ödenmiş görünüyor" listede).
    /// Yarışan "Evet" kolu "Bu dekontu onayla"dır (Görev 9'un dekont kolu; tahsis ve jeton yazımı düz "Evet"inkiyle aynı satırlar):
    /// aynı kişiye 300'lük havale başka bir bekleyen dekontla onaylanır, kayıt ekranda görülen sürümle (2) seçilir; aynı anda sahip ilk
    /// dekontun tahsisini geri alır. Hakem iki yazımın da dokunduğu kayıt jetonudur (<c>PaymentRequestRecord.Version</c>); ödemenin
    /// <c>ApprovalSource</c>'u canlı tahsiste değişmez (onu yazan her yol bekleyen dekontu onaylar ya da tahsisleri aynı kayıtta geri
    /// alır), düz okuması kararı vermez. <c>geri-alma-once</c>: geri alma "Evet"in kaydından önce commit eder; "Evet"in kaydı kayıt
    /// jetonunda düşer, yeniden denemesi seçilen kaydın sürümünü değişmiş bulur: 409 <c>stale</c>, dekont bekler, karar satırı ve olay
    /// yok; tek kazanan geri alma. <c>evet-once</c>: "Evet" geri almanın kaydından önce commit eder; geri almanın kaydı aynı jetonda
    /// düşer, yeniden denemesi taze sürümle geri alır (girdisi, tahsis ve istek kimliği, "Evet"ten sonra da geçerlidir; Karar 17 kayıt
    /// sürümü taşımaz): jetonun tek kazananı "Evet", kaybeden baştan kurulur (§4.1), güncelleme kaybolmaz (jeton 4). İki sırada da
    /// tek <c>AllocationReversed</c> olayı.</summary>
    [Theory]
    [InlineData("geri-alma-once")]
    [InlineData("evet-once")]
    public async Task Tahsis_geri_almasi_ile_Evet_tek_kazanan(string sira)
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var (record, _, allocation) = await ReceiptAllocationAsync(s, 300m);
        var now = DateTimeOffset.UtcNow;
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-3), 300m, proposed: s.Customer);
        var pending = await AddReceiptAsync(s.LicenseId, s.Customer, 300m, now.AddHours(-2));
        var hook = new RaceSaveHook();
        BankDecisionReply? confirmed = null;
        AllocationReverseReply? reversed = null;
        if (sira == "geri-alma-once")
        {
            hook.Once(async () =>
            {
                await using var db = NewDb();
                reversed = await ReverseAllocationAsync(db, s, allocation.Id, Guid.NewGuid());
            });
            await using var confirming = NewDb(hook);
            confirmed = await ConfirmReceiptAsync(confirming, s, tx, pending.Id, [new RecordToken(record, 2)]);
        }
        else
        {
            hook.Once(async () =>
            {
                await using var db = NewDb();
                confirmed = await ConfirmReceiptAsync(db, s, tx, pending.Id, [new RecordToken(record, 2)]);
            });
            await using var reversing = NewDb(hook);
            reversed = await ReverseAllocationAsync(reversing, s, allocation.Id, Guid.NewGuid());
        }

        confirmed.Should().NotBeNull(sira);
        reversed.Should().NotBeNull(sira);
        reversed!.Kind.Should().Be(AllocationReverseKind.Ok, sira);
        var receipt = await PaymentAsync(pending.Id);
        if (sira == "geri-alma-once")
        {
            confirmed!.Kind.Should().Be(BankDecisionReplyKind.Stale, "Evet'in okuduğu kayıt sürümü değişti: bayat ekran yazmaz");
            (receipt.Status, receipt.ApprovalSource, receipt.BankTransactionId).Should().Be(
                (PaymentStatus.Pending, (PaymentApprovalSource?)null, (Guid?)null), "dekont bekler");
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1, PaymentId = (Guid?)null,
            }, "karar satırı aynı");
            (await TransferEventsAsync(tx.Id)).Should().BeEmpty("kaybeden Evet olay yazmaz");
            (await VersionAsync(record)).Should().Be(3, "jetonu yalnız geri alma artırdı");
        }
        else
        {
            confirmed!.Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: Evet yazıldı");
            (receipt.Status, receipt.ApprovalSource, receipt.BankTransactionId).Should().Be(
                (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.BankHuman, (Guid?)tx.Id));
            (await AllocationsOfPaymentAsync(pending.Id)).Should().BeEmpty(
                "Evet kaydın kalanını tahsisle 0 okudu: küçülmemiş seçim tahsis almaz");
            (await TransferEventsAsync(tx.Id)).Select(e => e.Action).Should().Equal(BankDecisionActions.Confirmed);
            (await VersionAsync(record)).Should().Be(4,
                "geri almanın yeniden denemesi Evet'in yazdığı sürümden artırdı: güncelleme kaybolmadı");
        }
        (await AllocationAsync(allocation.Id)).ReversedAt.Should().Be(reversed.ReversedAt, sira);
        (await LicenseEventsAsync(s.LicenseId)).Where(e => e.Action == BankDecisionActions.AllocationReversed)
            .Should().ContainSingle(sira);
        hook.ConcurrencyFailures.Should().Be(1, $"{sira}: kaybedenin kaydı kayıt jetonunda düştü");
    }

    /// <summary>(8) Karar 17'nin sırası (önce tahsis satırı, sonra bu isteğin <c>AllocationReversed</c> olayı; S3a Karar 6 emsali):
    /// yinelenen istek (WPF'in dayanıklılık katmanı) ilkinin commit'ini iki okuması arasında görür. İlk geri alma kaydının başında
    /// tutulur (tahsisi ve olayı henüz yazılmadı); yineleme işlem içindeki iki okumasından birincisini bitirir, ikincisinin önünde durur
    /// (<see cref="AllocationReplayWindow"/>, okuma sırasına bakmaz); ilk istek yazar ve commit eder, yineleme öbür okumayı ancak ondan
    /// sonra yapar. Tahsis satırı önce okunduğu için yineleme geri alınmamış satırı ve ilkinin olayını görür: 200 ve ilk yanıt (aynı
    /// geri alma anı), hiçbir şey yazmaz, tek olay, jeton bir kez artar. Sıra ters olsaydı olayı göremez, geri alınmış satırı görür ve
    /// kendi isteğine 409 <c>stale</c> alırdı.</summary>
    [Fact]
    public async Task Ayni_requestIdli_ikinci_geri_alma_ilkinin_commitini_iki_okuma_arasinda_gorurse_200_tek_olay()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var (record, _, allocation) = await ReceiptAllocationAsync(s, 300m);
        var requestId = Guid.NewGuid();
        var window = new AllocationReplayWindow();
        var hook = new RaceSaveHook();
        Task<AllocationReverseReply>? second = null;
        var firedOnReversal = false;
        hook.Once(async saving =>
        {
            firedOnReversal = saving.ChangeTracker.Entries<BankDecisionEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.Action == BankDecisionActions.AllocationReversed);
            // Yineleme ilkinin kaydı tutulurken başlar; ilki ancak yineleme iki okumasının arasına varınca yazar (yineleme oraya
            // varmadan biterse de bırakılır; iddialar düşer).
            window.Arm(saving, allocation.Id, requestId);
            second = Task.Run(async () =>
            {
                await using var db = NewDb(window);
                return await ReverseAllocationAsync(db, s, allocation.Id, requestId);
            });
            await Task.WhenAny(window.BetweenReads, second).WaitAsync(WaitLimit);
        });

        AllocationReverseReply first;
        await using (var reversing = NewDb(hook, window))
            first = await ReverseAllocationAsync(reversing, s, allocation.Id, requestId);
        // İlk istek commit etmeden bittiyse yineleme pencerede asılı kalmasın.
        window.Release();
        second.Should().NotBeNull("kanca ilk geri almanın kaydında tetiklenmeli");
        var replayed = await second!.WaitAsync(WaitLimit);
        window.Disarm();

        firedOnReversal.Should().BeTrue("kanca ilk geri almanın kaydında tetiklenmeli");
        window.SecondReadAfterCommit.Should().BeTrue("ilkinin commit'i yinelemenin iki okuması arasına düşmeli");
        first.Kind.Should().Be(AllocationReverseKind.Ok);
        replayed.Should().Be(first,
            "yineleme tahsis satırını commit'ten önce, kendi isteğinin olayını sonra okudu; kendi isteğine 409 almaz, ilk yanıtı alır");
        hook.ConcurrencyFailures.Should().Be(0, "ilkinin kaydı çakışmadı");
        (await LicenseEventsAsync(s.LicenseId)).Where(e => e.Action == BankDecisionActions.AllocationReversed)
            .Should().ContainSingle("yineleme yazmaya girişmedi").Which.RequestId.Should().Be(requestId);
        (await AllocationAsync(allocation.Id)).ReversedAt.Should().Be(first.ReversedAt);
        (await VersionAsync(record)).Should().Be(3, "kapsam jetonu bir kez arttı");
    }

    /// <summary>(9) Plan dışı, inceleme bulgusu: bayrağı kapalı banka lisansında (prod'daki banka lisansı; işlem ve kilit yok, Karar 11
    /// g) Aynı/Ayrı'nın kilitli araması yalnız lisansın harekete bağlı ödemelerini okur (<c>BankTransactionId</c> dolu: filtreli
    /// <c>(LicenseId, BankTransactionId)</c> indeksi). Lisansın kalabalık geçmişindeki banka dışı onaylı dekontlardan biri başka bir
    /// oturumun açık işleminde X kilitli (WPF <c>payments/sync</c>'in <c>UpdatedAt</c> yazımı gibi, commit edilmemiş): dekont onayı o
    /// kilit tutulurken biter, 204, dekont <c>ReceiptHuman</c> ile onaylı. Süzgeçsiz arama lisansın bütün onaylı dekontlarını kilitli
    /// okur, o satırın kilidinde beklerdi (bedeli lisansın geçmişiyle büyür).</summary>
    [Fact]
    public async Task Bayragi_kapali_banka_lisansinda_kilitli_arama_banka_disi_onayli_dekontun_kilidinde_beklemez()
    {
        await RcsiShouldBeOnAsync();
        var (_, tenant, jwt) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var s = await SeedAsync("off", ownerId: tenant);
        var history = await AddApprovedHistoryAsync(s.LicenseId, HistorySize);
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, DateTimeOffset.UtcNow.AddHours(-2));
        await using var holder = new SqlConnection(_connStr);
        await holder.OpenAsync();
        await using var held = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var update = holder.CreateCommand())
        {
            update.Transaction = held;
            update.CommandText = "UPDATE [Payments] SET [UpdatedAt] = SYSDATETIMEOFFSET() WHERE [Id] = @id";
            update.Parameters.AddWithValue("@id", history[history.Count / 2]);
            (await update.ExecuteNonQueryAsync()).Should().Be(1, "ön koşul: banka dışı onaylı dekont X kilitli");
        }
        var client = NewClient(jwt);
        Task<HttpResponseMessage>? approve = null;
        bool waited, finishedWhileHeld;
        try
        {
            approve = client.PostAsync($"/api/panel/payments/{receipt.Id}/approve", null);
            waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, holder.ServerProcessId, approve, WaitLimit);
            finishedWhileHeld = approve.IsCompleted;
        }
        finally
        {
            await held.RollbackAsync();
        }
        var resp = await approve!.WaitAsync(WaitLimit);

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
        var approved = await PaymentAsync(receipt.Id);
        (approved.Status, approved.ApprovalSource).Should().Be(
            (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman));
        finishedWhileHeld.Should().BeTrue("onay, banka dışı dekontun kilidi tutulurken bitti");
        waited.Should().BeFalse("kilitli arama banka dışı onaylı dekontun satır kilidinde beklemedi");
    }

    /// <summary>(10) Son inceleme bulgusu (uyuyan yüzey): soru kapanışı (Karar 11 e) açık soruları bir deyimde, seçilen sorunun
    /// hareketini ayrı deyimde okur. Silme yolları (saklama işi, hesap reddi, "Kaldır ve sil") karar kilidini almaz: hareket ve satırı iki
    /// okuma arasında başka bağlantıda silinip commit edilir, RCSI'da ikinci okuma hareketi bulamaz. Panelin dekont onayı (<c>enabled</c>
    /// banka lisansı, dekontun kişisine önerili tek soru) bunu geri almanın aynı penceresi gibi yeniden denenebilir çakışma sayar
    /// (Karar 11 f): izleyici boşaltılır, dekont taze okunur, ikinci denemede kapanacak soru yoktur (hareketle silindi), dekont düz
    /// onaylanır: 204, <c>ReceiptHuman</c>, olay yok. Hareketin okuması <c>FirstAsync</c>'ken boş sonuç
    /// <see cref="InvalidOperationException"/> atıyordu; <c>IsRetryable</c> onu tanımadığı için istek 500 alıyordu. Sıra
    /// <see cref="ReadQueryHook"/> zinciriyle: silme, açık soruların okumasından sonraki ilk hareket okumasından hemen önce.</summary>
    [Fact]
    public async Task Soru_kapanisinda_hareket_iki_okuma_arasinda_silinirse_dekont_onayi_yeniden_denenir_204()
    {
        await RcsiShouldBeOnAsync();
        var (_, tenant, jwt) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var s = await SeedAsync(ownerId: tenant);
        (await GateAsync(s.LicenseId)).Should().Be(BankQuestionState.Enabled, "ön koşul: bayrak ve Since tohumlandı");
        var now = DateTimeOffset.UtcNow;
        var tx = await AddAwaitingAsync(s.LicenseId, now.AddHours(-3), 450m, proposed: s.Customer);
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-2));
        var questionsRead = false;
        var deleted = false;
        _factory.Queries.Arm(IsOpenQuestionsRead, () =>
        {
            questionsRead = true;
            // Açık sorular bu komutla okunur; sıradaki hareket okumasından hemen önce silme yolu hareketi ve satırını siler.
            _factory.Queries.Arm(sql => sql.Contains("FROM [BankTransactions]", StringComparison.Ordinal), async () =>
            {
                await DeleteTransactionAsync(tx.Id);
                deleted = true;
            });
            return Task.CompletedTask;
        });

        var resp = await NewClient(jwt).PostAsync($"/api/panel/payments/{receipt.Id}/approve", null);
        _factory.Queries.Disarm();

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
        (questionsRead, deleted).Should().Be((true, true),
            "silme açık soruların okumasından sonra, hareketin okumasından önce commit etti");
        var approved = await PaymentAsync(receipt.Id);
        (approved.Status, approved.ApprovalSource).Should().Be(
            (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman), "ikinci deneme düz onayladı");
        (await LicenseEventsAsync(s.LicenseId)).Should().BeEmpty("silinen soru kapanmaz: ReceiptClosed yazılmaz");
        await using var verify = NewDb();
        (await verify.BankTransactions.AsNoTracking().AnyAsync(t => t.Id == tx.Id)).Should().BeFalse("ön koşul: hareket silindi");
    }

    /// <summary>(11) Son inceleme bulgusu B2 (uyuyan yüzey): "Aynı ödeme" anını banka ödemesinin <c>UPDLOCK</c>'lu okumasından önce
    /// alır (Karar 11 d); kilit uzun beklerse commit o andan WPF'in kararlılık ufkundan
    /// (<see cref="OrderDeck.LicenseServer.Services.Sync.ReverseSyncCursor.StabilityHorizon"/>, 5 sn) sonra olabilir. Dekontun
    /// <c>UpdatedAt</c>'i işlemin başındaki an olsaydı satır <c>payments/since</c> imlecinin gerisine düşer, masaüstü reddi hiç görmezdi.
    /// Aynı banka ödemesine başka bir dekontun "Aynı"sı onu kilitli okudu, kaydı tutuluyor (<see cref="RaceSaveHook"/>); bu dekontun
    /// "Aynı"sı aynı satırın kilidinde bekler (<see cref="BlockedRequestProbe"/>). Test bırakma anını (T) kaydedip kancayı bırakır:
    /// kayıttan sonra dekontun <c>UpdatedAt</c>'i T'den önce değildir; ret anı olayın anı kalır (T'den önce; geri alma "Aynı ödeme"
    /// dekontunu onunla bulur, Karar 13).</summary>
    [Fact]
    public async Task Ayni_odeme_dekontun_UpdatedAtini_kilit_beklemesinden_sonra_kayit_aninda_damgalar()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var bank = await AddBankPaymentAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-3));
        var rival = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-2));
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, now.AddHours(-1));
        var choice = new ReceiptBankChoice(Same: true, BankPaymentIds: [bank.Id]);
        var held = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new RaceSaveHook();
        hook.Once(async saving =>
        {
            // Rakip "Aynı" banka ödemesini UPDLOCK'la okudu (kilit commit'e dek tutulur); kaydı burada, yazmadan önce tutulur.
            held.TrySetResult(((SqlConnection)saving.Database.GetDbConnection()).ServerProcessId);
            await release.Task;
        });
        Task<ReceiptApprovalResult>? first = null;
        Task<ReceiptApprovalResult>? second = null;
        DateTimeOffset released;
        bool waited;
        try
        {
            first = Task.Run(async () =>
            {
                await using var db = NewDb(hook);
                return await ApproveAsync(db, s, rival.Id, choice);
            });
            // Rakip kayıtta tutulmadan biterse (kanca tetiklenmedi ya da rakip düştü) hatası burada yüzeye çıkar.
            if (await Task.WhenAny(held.Task, first).WaitAsync(WaitLimit) == first) await first;
            var session = await held.Task;
            second = Task.Run(async () =>
            {
                await using var db = NewDb();
                return await ApproveAsync(db, s, receipt.Id, choice);
            });
            waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, session, second, WaitLimit);
        }
        finally
        {
            released = DateTimeOffset.UtcNow;
            release.TrySetResult();
        }
        var rivalResult = await first!.WaitAsync(WaitLimit);
        var result = await second!.WaitAsync(WaitLimit);

        (rivalResult.Outcome, result.Outcome).Should().Be((PaymentDecisionOutcome.SameAsBank, PaymentDecisionOutcome.SameAsBank),
            "ön koşul: iki dekont da aynı banka ödemesi sayıldı");
        var closure = (await LicenseEventsAsync(s.LicenseId))
            .Single(e => e.Action == BankDecisionActions.SameAsBankPayment && e.PaymentId == receipt.Id);
        closure.CreatedAt.Should().BeBefore(released, "ön koşul: 'Aynı'nın anı kilit beklemesinden önce alındı");
        var rejected = await PaymentAsync(receipt.Id);
        (rejected.Status, rejected.RejectedAt).Should().Be((PaymentStatus.Rejected, (DateTimeOffset?)closure.CreatedAt),
            "ret anı olayın anı kalır");
        rejected.UpdatedAt.Should().BeOnOrAfter(released,
            "dekont kayıt anında damgalanır: commit ufkun ötesinde olsa da satır imlecin gerisine düşmez");
        waited.Should().BeTrue("'Aynı'nın kilitli okuması rakibin UPDLOCK'unda bekledi");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Seeded(Guid OwnerId, Guid LicenseId, Guid Customer, Guid Other);

    private LicenseDbContext NewDb(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptors.Length > 0) options.AddInterceptors(interceptors);
        return new LicenseDbContext(options.Options);
    }

    private HttpClient NewClient(string jwt)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    /// <summary>Önkoşul: aramanın ve kapanışın düz okumaları satır sürümlüdür; RCSI kapalı veritabanında test bir şey kanıtlamaz.</summary>
    private async Task RcsiShouldBeOnAsync() =>
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");

    /// <summary>Lisansın gerçek soru hâli, uygulamanın banka ayarıyla (uç onu okur).</summary>
    private async Task<BankQuestionState> GateAsync(Guid licenseId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), licenseId, bank,
            CancellationToken.None)).State;
    }

    /// <summary>Soru kapanışının açık soru okuması (önerisi olan satırlar, tutar ve pencere hareketlerin alt sorgusundan).</summary>
    private static bool IsOpenQuestionsRead(string sql) =>
        sql.Contains("FROM [PaymentMatches]", StringComparison.Ordinal)
        && sql.Contains("[ProposedWpfCustomerId] IS NOT NULL", StringComparison.Ordinal)
        && sql.Contains("[BankTransactions]", StringComparison.Ordinal);

    /// <summary>Silme yolunun yerine (saklama işi, hesap reddi, "Kaldır ve sil" karar kilidini almaz): hareketi ve karar satırını
    /// başka bağlantıda, tek işlemde siler ve commit eder.</summary>
    private async Task DeleteTransactionAsync(Guid txId)
    {
        await using var db = NewDb();
        await using var transaction = await db.Database.BeginTransactionAsync();
        (await db.PaymentMatches.Where(m => m.BankTransactionId == txId).ExecuteDeleteAsync()).Should().Be(1);
        (await db.BankTransactions.Where(t => t.Id == txId).ExecuteDeleteAsync()).Should().Be(1);
        await transaction.CommitAsync();
    }

    /// <summary>Karar servisinin "Evet"i verilen bağlamda (sahip, panel; seçim yok, dekont kolu yok).</summary>
    private Task<BankDecisionReply> ConfirmAsync(LicenseDbContext db, Seeded s, BankTransaction tx, Guid customer) =>
        BankServiceGraph.Build(db, _bank).Decisions.ConfirmAsync(s.LicenseId, tx.Id,
            new BankConfirmInput(customer, Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: null, ReceiptStatus: null,
                Requests: []),
            OwnerAtPanel, s.OwnerId, DataDestruction.AdminActor, CancellationToken.None);

    /// <summary>Karar servisinin dekont onayı verilen bağlamda (sahip, dekont onayı yüzeyi).</summary>
    private Task<ReceiptApprovalResult> ApproveAsync(LicenseDbContext db, Seeded s, Guid receiptId,
        ReceiptBankChoice? choice = null) =>
        BankServiceGraph.Build(db, _bank).Decisions.ApproveReceiptAsync(receiptId, s.OwnerId, choice, OwnerApproving,
            CancellationToken.None);

    /// <summary>Karar servisinin "Bu dekontu onayla"sı verilen bağlamda (sahip, panel; ilk müşteriye, revizyon 1, dekontun ekranda
    /// görülen hâli <c>pending</c>, seçilen istekler sürümleriyle).</summary>
    private Task<BankDecisionReply> ConfirmReceiptAsync(LicenseDbContext db, Seeded s, BankTransaction tx, Guid receiptId,
        IReadOnlyList<RecordToken> requests) =>
        BankServiceGraph.Build(db, _bank).Decisions.ConfirmAsync(s.LicenseId, tx.Id,
            new BankConfirmInput(s.Customer, Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: receiptId,
                ReceiptStatus: PaymentStatus.Pending, Requests: requests),
            OwnerAtPanel, s.OwnerId, DataDestruction.AdminActor, CancellationToken.None);

    /// <summary>Karar servisinin tek tahsis geri alması verilen bağlamda (kiracı, sahip, panel).</summary>
    private Task<AllocationReverseReply> ReverseAllocationAsync(LicenseDbContext db, Seeded s, Guid allocationId,
        Guid requestId) =>
        BankServiceGraph.Build(db, _bank).Decisions.ReverseAllocationAsync(s.OwnerId, allocationId, requestId, OwnerAtPanel,
            CancellationToken.None);

    /// <summary>Düz dekont onayının tahsisi, gerçek yoldan (Karar 9): ilk müşterinin yeni yayınında tek siparişli teslim edilmiş kira
    /// (tutar <paramref name="amount"/>) ve aynı tutarlı bekleyen dekont; dekont karar servisinden onaylanır (lisans <c>enabled</c>:
    /// kalanı dekonta eşit tek birim), tahsis dekontun Id'siyle kayda yazılır, kaydın jetonu 2 olur. O anda aynı tutarda açık soru
    /// yoktur (soru kapanışı denenmez).</summary>
    private async Task<(Guid Record, Payment Receipt, PaymentExpectationAllocation Allocation)> ReceiptAllocationAsync(Seeded s,
        decimal amount)
    {
        var now = DateTimeOffset.UtcNow;
        var stream = await AddStreamAsync(s.LicenseId, now.AddHours(-8));
        var record = await AddLeaseAsync(s.LicenseId, s.Customer, stream,
            [await AddOrderAsync(s.LicenseId, s.Customer, stream, amount)], now.AddHours(-7));
        var receipt = await AddReceiptAsync(s.LicenseId, s.Customer, amount, now.AddHours(-6));
        await using (var db = NewDb())
            (await ApproveAsync(db, s, receipt.Id)).Outcome.Should().Be(PaymentDecisionOutcome.Decided, "ön koşul: dekont onaylandı");
        var allocation = (await AllocationsOfPaymentAsync(receipt.Id)).Should().ContainSingle("ön koşul: Karar 9'un tahsisi").Subject;
        (allocation.ExpectationId, allocation.Amount).Should().Be((record, amount), "ön koşul");
        (await VersionAsync(record)).Should().Be(2, "ön koşul: tahsis kapsamın jetonunu artırdı");
        return (record, await PaymentAsync(receipt.Id), allocation);
    }

    private async Task<Guid> AddStreamAsync(Guid licenseId, DateTimeOffset startedAt)
    {
        var id = Guid.NewGuid();
        await using var db = NewDb();
        db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = licenseId, StartedAt = startedAt, UpdatedAt = startedAt });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Müşterinin yayındaki basılmış, iptal edilmemiş siparişi (kaydeder).</summary>
    private async Task<Guid> AddOrderAsync(Guid licenseId, Guid customer, Guid stream, decimal price)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-9);
        await using var db = NewDb();
        db.Orders.Add(new Order
        {
            Id = id, LicenseId = licenseId, SessionId = stream, CustomerId = customer.ToString("N"), Platform = "youtube",
            Username = $"u_{id:N}", Price = price, AddedAt = at, PrintedAt = at, UpdatedAt = at,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Teslim edilmiş kira (kaydeder): kişi tek kayıt, istenen Σ fiyat, istekteki fiyatlar siparişlerin bugünkü fiyatı;
    /// sürüm 1.</summary>
    private async Task<Guid> AddLeaseAsync(Guid licenseId, Guid customer, Guid stream, IReadOnlyList<Guid> orders,
        DateTimeOffset at)
    {
        var id = Guid.NewGuid();
        var hex = customer.ToString("N");
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
        var personKey = PaymentPersonKey.ForCanonical(customer, null);
        await using var db = NewDb();
        var prices = await db.Orders.Where(o => orders.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Price);
        var total = prices.Values.Sum();
        db.PaymentRequestRecords.Add(new PaymentRequestRecord
        {
            Id = id, LicenseId = licenseId, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
            ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
            State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
            ProductTotal = total, TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m, FullyFromBalance = false,
            RecipientPaysAtRequest = false, LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration,
            FinishedAt = at.AddMinutes(1),
            Members = [new PaymentRequestMember { LicenseId = licenseId, WpfCustomerId = hex, ScopeKey = scope }],
            RecordOrders = orders
                .Select(o => new PaymentRequestRecordOrder { LicenseId = licenseId, OrderId = o, PriceAtRequest = prices[o] })
                .ToList(),
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<int> VersionAsync(Guid recordId)
    {
        await using var db = NewDb();
        return await db.PaymentRequestRecords.AsNoTracking().Where(r => r.Id == recordId).Select(r => r.Version).SingleAsync();
    }

    private async Task<PaymentExpectationAllocation> AllocationAsync(Guid allocationId)
    {
        await using var db = NewDb();
        return await db.PaymentExpectationAllocations.AsNoTracking().SingleAsync(a => a.Id == allocationId);
    }

    private async Task<List<PaymentExpectationAllocation>> AllocationsOfPaymentAsync(Guid paymentId)
    {
        await using var db = NewDb();
        return await db.PaymentExpectationAllocations.AsNoTracking().Where(a => a.PaymentId == paymentId).ToListAsync();
    }

    /// <summary>Kiracı (verilmezse yazılır), lisansı ve iki ayrı kişi (grupsuz iki müşteri). Lisans <c>enabled</c> (bayrak,
    /// <c>Since</c>, eşleştirmeye açık bağlantı), <c>off</c> (bayrak kapalı, <c>Since</c> ve bağlantı duruyor) ya da <c>bankasiz</c>
    /// (bağlantısız, <c>Since</c>'siz). Kimlik alanları üretilir.</summary>
    private async Task<Seeded> SeedAsync(string hal = "enabled", Guid? ownerId = null)
    {
        var now = DateTimeOffset.UtcNow;
        var owner = ownerId ?? Guid.NewGuid();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = owner, LicenseKey = $"rb-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = hal == "enabled",
            BankQuestionsSince = hal == "bankasiz" ? null : now.AddDays(-3),
        };
        await using (var db = NewDb())
        {
            if (ownerId is null)
                db.Customers.Add(new Customer
                {
                    Id = owner, Email = $"rb-{Guid.NewGuid():N}@example.com", Name = "Yayinci", PasswordHash = $"h-{Guid.NewGuid():N}",
                    CreatedAt = now,
                });
            db.Licenses.Add(license);
            if (hal != "bankasiz")
                db.ObifinConnections.Add(new ObifinConnection
                {
                    Id = Guid.NewGuid(), LicenseId = license.Id, BaseUrl = "https://example.invalid",
                    UserCode = $"u-{Guid.NewGuid():N}@x", Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        }
        return new Seeded(owner, license.Id, await AddProjectionAsync(license.Id), await AddProjectionAsync(license.Id));
    }

    /// <summary>Grupsuz müşteri kaydı (kaydeder); kullanıcı adı üretilir.</summary>
    private async Task<Guid> AddProjectionAsync(Guid licenseId)
    {
        var id = Guid.NewGuid();
        await using var db = NewDb();
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = id, LicenseId = licenseId, Platform = "youtube", Username = $"u{Guid.NewGuid():N}"[..16],
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Soru (kaydeder): gelen havale (özetsiz, dışlanmamış kod, TL) ve satırı, öneri <paramref name="proposed"/>, karar
    /// katmanında (<c>Awaiting</c>, revizyon 1).</summary>
    private async Task<BankTransaction> AddAwaitingAsync(Guid licenseId, DateTimeOffset at, decimal amount, Guid proposed)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
            Description = "EFT GELEN", TransactionCode = "FT", FetchedAt = at,
        };
        await using var db = NewDb();
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = proposed, Layer = PaymentMatchLayer.NameAmount, Confidence = PaymentMatcher.NameConfidence,
            Evidence = "name:2", MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink, CreatedAt = at, UpdatedAt = at,
        });
        await db.SaveChangesAsync();
        return tx;
    }

    /// <summary>Bekleyen dekont (kaydeder), müşterisi <paramref name="customer"/>, shopper'sız.</summary>
    private async Task<Payment> AddReceiptAsync(Guid licenseId, Guid customer, decimal amount, DateTimeOffset paidAt)
    {
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, WpfCustomerId = customer, PayerName = "", Amount = amount, PaidAt = paidAt,
            ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Pending, CreatedAt = paidAt, UpdatedAt = paidAt,
        };
        await using var db = NewDb();
        db.Payments.Add(receipt);
        await db.SaveChangesAsync();
        return receipt;
    }

    /// <summary>Lisansın geçmişi (kaydeder): <paramref name="count"/> banka dışı onaylı dekont (<c>ReceiptHuman</c>, harekete bağlı değil),
    /// müşterisiz, testlerin tutarından ve penceresinden uzak (100, 30 gün önce). Id'ler kayıt sırasıyla.</summary>
    private async Task<List<Guid>> AddApprovedHistoryAsync(Guid licenseId, int count)
    {
        var ids = new List<Guid>(count);
        if (count == 0) return ids;
        var start = DateTimeOffset.UtcNow.AddDays(-30);
        await using var db = NewDb();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            var paidAt = start.AddMinutes(i);
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = licenseId, PayerName = "", Amount = 100m, PaidAt = paidAt, ReferansNo = $"r-{id:N}",
                Status = PaymentStatus.Approved, ApprovalSource = PaymentApprovalSource.ReceiptHuman, ApprovedAt = paidAt.AddHours(1),
                CreatedAt = paidAt, UpdatedAt = paidAt.AddHours(1),
            });
            ids.Add(id);
        }
        await db.SaveChangesAsync();
        return ids;
    }

    /// <summary>Onaylı banka satırı (kaydeder; tasarım §2.3'ün biçimi, <c>BankHuman</c>), müşterisi <paramref name="customer"/>.</summary>
    private async Task<Payment> AddBankPaymentAsync(Guid licenseId, Guid customer, decimal amount, DateTimeOffset paidAt)
    {
        var txId = Guid.NewGuid();
        var at = paidAt.AddMinutes(30);
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.BankHuman, Amount = amount, PaidAt = paidAt, PayerName = "",
            ReferansNo = $"bank:{txId:N}:1", WpfCustomerId = customer, BankTransactionId = txId, ApprovedAt = at, CreatedAt = at,
            UpdatedAt = at,
        };
        await using var db = NewDb();
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return payment;
    }

    private async Task<Payment> PaymentAsync(Guid paymentId)
    {
        await using var db = NewDb();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId);
    }

    private async Task<PaymentMatch> RowAsync(Guid txId)
    {
        await using var db = NewDb();
        return await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId);
    }

    /// <summary>Hareketi onaylatan banka satırları.</summary>
    private async Task<List<Payment>> BankPaymentsOfAsync(Guid txId)
    {
        await using var db = NewDb();
        return await db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == txId && p.Source == PaymentSource.Bank).ToListAsync();
    }

    private async Task<List<BankDecisionEvent>> TransferEventsAsync(Guid txId)
    {
        await using var db = NewDb();
        return await db.BankDecisionEvents.AsNoTracking().Where(e => e.TxId == txId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync();
    }

    private async Task<List<BankDecisionEvent>> LicenseEventsAsync(Guid licenseId)
    {
        await using var db = NewDb();
        return await db.BankDecisionEvents.AsNoTracking().Where(e => e.LicenseId == licenseId).ToListAsync();
    }

    /// <summary>Commit'i tutan işlem kancası: bağlamın ilk commit'i başlarken oturumunu bildirir ve <see cref="Release"/>'e dek
    /// bekler; işlem açık, yazımlarının kilitleri tutulur.</summary>
    private sealed class CommitPause : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource<int> _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Commit'i tutulan oturum (SQL Server oturum Id'si).</summary>
        public Task<int> Paused => _paused.Task;

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            _paused.TrySetResult(((SqlConnection)transaction.Connection!).ServerProcessId);
            await _release.Task;
            return result;
        }
    }

    /// <summary>
    /// Karar 17'nin penceresi (<see cref="Controllers.Panel.PanelBankTransferDecisionConcurrencyTests"/>'in okuma penceresinin tahsis
    /// karşılığı): <see cref="Arm"/>'dan sonra ilk istek DIŞINDAKİ bağlamın, tahsis geri almasının işlem içindeki iki okumasından
    /// (tahsis satırı, tahsis Id'si parametresiyle; bu istek kimliğinin olayı) İKİNCİSİNİ ilk isteğin işlemi commit edene dek bekletir.
    /// Okuma sırasına bakmaz: hangisi önce gelirse commit'ten önce, öbürü commit'ten sonra koşar; sıra ters çevrilse test düşer.
    /// İşlemden önceki izlemesiz okuma (tahsisin lisansı, karar kilidi için) sayılmaz. Commit'i yalnız ilk isteğin bağlamı işaretler.
    /// Kurulmamışken her komutu olduğu gibi geçirir.
    /// </summary>
    private sealed class AllocationReplayWindow : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private readonly TaskCompletionSource _between = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DbContext? _first;
        private Guid _allocationId;
        private Guid _requestId;
        private int _reads;
        private int _committedByFirst;
        private int _secondReadAfterCommit;

        /// <summary>Yineleme birinci okumasını bitirdi, ikincisinin önünde bekliyor.</summary>
        public Task BetweenReads => _between.Task;

        /// <summary>Yinelemenin ikinci okuması ilk isteğin commit'inden sonra koştu (güvenlik bırakmasından sonra değil).</summary>
        public bool SecondReadAfterCommit => Volatile.Read(ref _secondReadAfterCommit) == 1;

        /// <summary>Pencereyi kurar: <paramref name="first"/> kaydı tutulan ilk isteğin bağlamı.</summary>
        public void Arm(DbContext first, Guid allocationId, Guid requestId)
        {
            _allocationId = allocationId;
            _requestId = requestId;
            Volatile.Write(ref _first, first);
        }

        /// <summary>Güvenlik: ilk istek commit etmeden bittiyse bekleyen yinelemeyi bırakır (test asılı kalmaz, iddialar düşer).</summary>
        public void Release() => _committed.TrySetResult();

        public void Disarm() => Volatile.Write(ref _first, null);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _first) is { } first && !ReferenceEquals(eventData.Context, first) && IsDecisionRead(command)
                && Interlocked.Increment(ref _reads) == 2)
            {
                _between.TrySetResult();
                await _committed.Task;
                Volatile.Write(ref _secondReadAfterCommit, Volatile.Read(ref _committedByFirst));
            }
            return result;
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _first) is { } first && ReferenceEquals(eventData.Context, first))
            {
                Volatile.Write(ref _committedByFirst, 1);
                _committed.TrySetResult();
            }
            return Task.CompletedTask;
        }

        /// <summary>Geri almanın işlem içindeki iki okumasından biri: tahsis satırı ya da bu istek kimliğinin olayı.</summary>
        private bool IsDecisionRead(DbCommand command) =>
            command.Transaction is not null
            && ((command.CommandText.Contains("FROM [PaymentExpectationAllocations]", StringComparison.Ordinal)
                 && Carries(command, _allocationId))
                || (command.CommandText.Contains("FROM [BankDecisionEvents]", StringComparison.Ordinal)
                    && Carries(command, _requestId)));

        private static bool Carries(DbCommand command, Guid value) =>
            command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid id && id == value);
    }

    /// <summary>Bağlamın EF komutlarını ve başlattığı işlemleri sayar (ham ADO.NET komutu, ör. uygulama kilidi, görünmez; kilit yalnız
    /// açık işlemde alınır).</summary>
    private sealed class CommandProbe : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();
        private int _transactions;

        public IReadOnlyList<string> Commands => _commands.ToArray();

        public int Transactions => Volatile.Read(ref _transactions);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData,
            DbTransaction result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _transactions);
            return ValueTask.FromResult(result);
        }
    }
}
