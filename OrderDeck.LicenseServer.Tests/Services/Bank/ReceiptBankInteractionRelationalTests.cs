using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Privacy;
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
/// adaysız, bayrağı kapalı banka lisansı işlem açmaz (Karar 11 g), kilitli arama yalnız banka lisansında koşar. Yarışlar sıraya
/// dayanır (<see cref="RaceSaveHook"/>, <see cref="ReadQueryHook"/>, işlem kancası), bekleme <see cref="BlockedRequestProbe"/> ile;
/// sabit süre yok, sonuç önce, bekleme en sonda iddia edilir. Değerler üretilir. Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ReceiptBankInteractionRelationalTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;
    private RelationalApiFactory _factory = null!;

    /// <summary>Geçerli banka anahtarı (32 bayttan uzun), üretilir: bayraklı ve bağlantılı lisans <c>enabled</c> olur.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
    private static readonly BankActor OwnerApproving = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.ReceiptApproval);

    public ReceiptBankInteractionRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        _factory = new RelationalApiFactory(_connStr);
        // Sunucu açılışı göçleri uygular; doğrudan bağlamlar aynı şemayı kullanır.
        _ = _factory.Services;
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>(1) Uçuştaki "Evet" (öneri başka kişide, "Başka müşteri" ile dekontun kişisine; banka ödemesini yazdı, commit'i tutuluyor)
    /// varken aynı tutarlı dekont onaylanır: arama <c>Payments</c>'ı kilitli okuduğu için "Evet"in yeni satırında bekler; commit'ten
    /// sonra banka ödemesini görür ve seçim ister, dekont bekler. Soru dekontun kişisine önerili değildir: kapanış denenmez, bekleme ve
    /// sonuç yalnız aramanındır (düz okuma beklemez, ödemeyi görmez, dekontu onaylardı).</summary>
    [Fact]
    public async Task Dekont_onayi_ucustaki_Evetin_odemesini_bekler_secim_ister()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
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
