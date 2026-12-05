using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Payments;

/// <summary>Karar çekirdeğinin HTTP'siz sözleşmesi: DI'dan çözülür, istek bağlamı istemez, sonucu
/// <see cref="PaymentDecisionOutcome"/> ile bildirir. Yan etkilerin sırası, jeton ve arıza yalıtımı uçtan sınanır
/// (<c>PanelPaymentDecisionSideEffectTests</c>), Aynı/Ayrı ödeme sorusu uçta (<c>PanelPaymentsBankChoiceTests</c>). Dekont onayının
/// bayrağa bağlı banka yan etkileri burada (banka havalesi spec'i 2026-10-10 §4.4, §4.2, §2.7; S3b planı Görev 10, Karar 9, 11 e):
/// açık sorunun dekontla kapanması (yalnız <c>enabled</c>'da, tek ve önerisi dekontun kişisi olan soru) ve dekont tahsisi (bayrak
/// açıkken, <c>enabled</c> ve <c>stopped</c>; §15 "Küçülen küme" örnekleri). Tohumlar üretilir (kimlik, kullanıcı adı, özet).</summary>
public sealed class PaymentApprovalServiceTests : IClassFixture<ApiFactory>
{
    private const string Enabled = "enabled";
    private const string Stopped = "stopped";
    private const string Off = "off";
    private const string Platform = "instagram";

    private readonly ApiFactory _factory;
    public PaymentApprovalServiceTests(ApiFactory factory) => _factory = factory;

    private async Task<(Guid CustomerId, Guid PaymentId)> SeedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"pay-{Guid.NewGuid():N}@example.test", Name = "Yayıncı",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now, EmailConfirmedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), LicenseKey = "LDK-PAS-" + Guid.NewGuid().ToString("N"), CustomerId = customer.Id, SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, PayerName = "Test Payer", Amount = 250.50m, PaidAt = now.AddHours(-1),
            ReferansNo = Guid.NewGuid().ToString("N"), Status = PaymentStatus.Pending, CreatedAt = now, UpdatedAt = now,
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return (customer.Id, payment.Id);
    }

    /// <summary>Her karar kendi kapsamında: istek başına bir bağlam.</summary>
    private async Task<T> DecideAsync<T>(Func<PaymentApprovalService, Task<T>> decide)
    {
        using var scope = _factory.Services.CreateScope();
        return await decide(scope.ServiceProvider.GetRequiredService<PaymentApprovalService>());
    }

    /// <summary>Sahibin gövdesiz onayı (seçim yok).</summary>
    private async Task<PaymentDecisionOutcome> ApproveAsync(Guid paymentId, Guid customerId) =>
        (await DecideAsync(s => s.ApproveAsync(paymentId, customerId, operatorId: null, choice: null, CancellationToken.None)))
        .Outcome;

    private Task<PaymentDecisionOutcome> RejectAsync(Guid paymentId, Guid customerId, string? reason) =>
        DecideAsync(s => s.RejectAsync(paymentId, customerId, reason, CancellationToken.None));

    private async Task<Payment> ReadAsync(Guid paymentId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Payments.AsNoTracking()
            .SingleAsync(p => p.Id == paymentId);
    }

    [Fact]
    public async Task Onay_karari_yazar_sonraki_kararlar_NotPending_alir()
    {
        var (customerId, paymentId) = await SeedAsync();

        (await ApproveAsync(paymentId, customerId)).Should().Be(PaymentDecisionOutcome.Decided);
        (await ApproveAsync(paymentId, customerId)).Should().Be(PaymentDecisionOutcome.NotPending);
        (await RejectAsync(paymentId, customerId, "geç kaldı")).Should().Be(PaymentDecisionOutcome.NotPending);

        var payment = await ReadAsync(paymentId);
        payment.Status.Should().Be(PaymentStatus.Approved);
        payment.ApprovedByCustomerId.Should().Be(customerId);
        payment.RejectReason.Should().BeNull();
    }

    [Fact]
    public async Task Ret_karari_gerekcesiyle_yazar_sonraki_kararlar_NotPending_alir()
    {
        var (customerId, paymentId) = await SeedAsync();

        (await RejectAsync(paymentId, customerId, " okunmuyor ")).Should().Be(PaymentDecisionOutcome.Decided);
        (await RejectAsync(paymentId, customerId, "başka gerekçe")).Should().Be(PaymentDecisionOutcome.NotPending);
        (await ApproveAsync(paymentId, customerId)).Should().Be(PaymentDecisionOutcome.NotPending);

        var payment = await ReadAsync(paymentId);
        payment.Status.Should().Be(PaymentStatus.Rejected);
        payment.RejectedByCustomerId.Should().Be(customerId);
        payment.RejectReason.Should().Be("okunmuyor");
        payment.ApprovedAt.Should().BeNull();
    }

    [Fact]
    public async Task Bilinmeyen_ve_baska_yayincinin_odemesi_NotFound_alir_satira_dokunulmaz()
    {
        var (customerId, paymentId) = await SeedAsync();
        var (strangerId, _) = await SeedAsync();

        (await ApproveAsync(Guid.NewGuid(), customerId)).Should().Be(PaymentDecisionOutcome.NotFound);
        (await RejectAsync(Guid.NewGuid(), customerId, null)).Should().Be(PaymentDecisionOutcome.NotFound);
        (await ApproveAsync(paymentId, strangerId)).Should().Be(PaymentDecisionOutcome.NotFound);
        (await RejectAsync(paymentId, strangerId, null)).Should().Be(PaymentDecisionOutcome.NotFound);

        (await ReadAsync(paymentId)).Status.Should().Be(PaymentStatus.Pending);
    }

    /// <summary>Açık sorunun dekontla kapanması (tasarım §4.4: "yalnız <c>enabled</c>'da"; S3b planı Karar 11 e, Review Focus 2): aynı
    /// tutar, ±2 gün ve önerisinin kişisi dekontun kişisi olan TEK <c>Awaiting</c> soru kapanır. Kapanmayanlar: dekontun kişisinin
    /// iki sorusu, başka kişiye önerili soru, önerisiz soru, <c>Unmatched</c> satır, yöneticinin bağını kaldırdığı tek soru,
    /// <c>stopped</c> ve <c>off</c> lisanstaki soru; dekont yine onaylanır, satır ve olaylar aynı kalır. Dekontun kişisinin (TT dekontu,
    /// IG'ye önerili soru: kişi düzeyi) ve başka kişinin birer sorusu varken ilki kapanır, öbürü aynı kalır. Kapanışta satır
    /// <c>ClosedByReceipt</c>: ödemesi dekont, gerçek müşteri dekontun kişisinin asıl kaydı, karar anı olayın anı, durum
    /// <c>ConfirmedByHuman</c>, revizyon +1, yüzey <c>ReceiptApproval</c>; IBAN <c>HumanApproval</c> (kararın işaretiyle); olay
    /// <c>ReceiptClosed</c> (hareket, dekont, müşteri, aktör; istek kimliği yok).</summary>
    [Fact]
    public async Task Soru_kapanisi_yalniz_enabled_tek_ve_onerisi_dekontun_kisisi()
    {
        var tenant = await AddTenantAsync();
        var license = await AddLicenseAsync(tenant, Enabled);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        var customer = await AddCustomerAsync(license);
        var other = await AddCustomerAsync(license);

        // Kapanmayan hâller, her biri kendi tutarıyla (aramalar birbirine karışmaz).
        var twoA = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, at, 101m, row: m => Propose(m, customer));
        var twoB = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, at.AddHours(1), 101m,
            row: m => Propose(m, customer));
        var othersQuestion = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, at, 102m, row: m => Propose(m, other));
        var bare = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, at, 103m);
        var unmatched = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, at, 104m, row: m => Propose(m, customer));
        var unlinked = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, at, 105m, row: m => Propose(m, customer));
        await AddAuditAsync(unlinked.Id, AuditEvents.BankMatchUnmatch, at.AddMinutes(30));
        foreach (var (why, amount, questions) in new (string, decimal, BankTransaction[])[]
                 {
                     ("dekontun kişisinin iki sorusu", 101m, new[] { twoA, twoB }),
                     ("başka kişiye önerili soru", 102m, new[] { othersQuestion }),
                     ("önerisiz soru", 103m, new[] { bare }),
                     ("Unmatched satır", 104m, new[] { unmatched }),
                     ("yöneticinin bağını kaldırdığı soru", 105m, new[] { unlinked }),
                 })
        {
            var before = new List<PaymentMatch>();
            foreach (var q in questions) before.Add(await RowAsync(q.Id));
            var receipt = await AddReceiptAsync(license, at.AddMinutes(10), amount, customer);

            (await ApproveAsync(receipt.Id, tenant)).Should().Be(PaymentDecisionOutcome.Decided, why);

            (await ReadAsync(receipt.Id)).Status.Should().Be(PaymentStatus.Approved, why);
            for (var i = 0; i < questions.Length; i++)
                (await RowAsync(questions[i].Id)).Should().BeEquivalentTo(before[i], o => o.Excluding(m => m.BankTransaction),
                    $"{why}: soru değişmez");
        }
        (await LicenseEventsAsync(license)).Should().BeEmpty("kapanmayan hâller olay yazmaz");

        foreach (var hal in new[] { Stopped, Off })
        {
            var closedLicense = await AddLicenseAsync(tenant, hal);
            var c = await AddCustomerAsync(closedLicense);
            var question = await AddTransferAsync(closedLicense, PaymentMatchDecision.Awaiting, at, 106m, row: m => Propose(m, c));
            var before = await RowAsync(question.Id);
            var receipt = await AddReceiptAsync(closedLicense, at.AddMinutes(10), 106m, c);

            (await ApproveAsync(receipt.Id, tenant)).Should().Be(PaymentDecisionOutcome.Decided, hal);

            (await RowAsync(question.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction),
                $"{hal}: soru kapanışı yalnız enabled'da");
            (await LicenseEventsAsync(closedLicense)).Should().BeEmpty(hal);
        }

        var group = $"G-{Guid.NewGuid():N}";
        var ig = await AddCustomerAsync(license, "instagram", c => c.GroupId = group);
        var tt = await AddCustomerAsync(license, "tiktok", c => c.GroupId = group);
        var hash = NewHash();
        var closing = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, at, 107m, row: m => Propose(m, ig),
            hash: hash);
        var stays = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, at.AddHours(1), 107m,
            row: m => Propose(m, other));
        var staysBefore = await RowAsync(stays.Id);
        var receiptOfTt = await AddReceiptAsync(license, at.AddMinutes(10), 107m, tt);

        (await ApproveAsync(receiptOfTt.Id, tenant)).Should().Be(PaymentDecisionOutcome.Decided);

        var closed = (await TransferEventsAsync(closing.Id)).Should().ContainSingle().Subject;
        closed.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.ReceiptClosed,
            TxId = (Guid?)closing.Id,
            PaymentId = (Guid?)receiptOfTt.Id,
            WpfCustomerId = (Guid?)tt,
            ActorKind = BankDecisionActorKind.Owner,
            OperatorId = (Guid?)null,
            Surface = BankDecisionSurface.ReceiptApproval,
            RequestId = (Guid?)null,
        }, "olay ReceiptClosed");
        (await RowAsync(closing.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.ClosedByReceipt,
            DecisionRevision = 2,
            Status = PaymentMatchStatus.ConfirmedByHuman,
            PaymentId = (Guid?)receiptOfTt.Id,
            ActualWpfCustomerId = (Guid?)tt,
            DecidedAt = (DateTimeOffset?)closed.CreatedAt,
            DecidedVia = (BankDecisionSurface?)BankDecisionSurface.ReceiptApproval,
            IbanConfirmedAt = (DateTimeOffset?)closing.OccurredAt,
        }, "soru dekontla kapandı");
        (await BondsAsync(license, hash)).Select(m => (m.WpfCustomerId, m.LearnedFrom, m.SourceBankTransactionId))
            .Should().Equal(new[] { (tt, IbanMemorySource.HumanApproval, (Guid?)closing.Id) }, "doğrulanmış bağ öğretir");
        (await RowAsync(stays.Id)).Should().BeEquivalentTo(staysBefore, o => o.Excluding(m => m.BankTransaction),
            "başka kişinin sorusu değişmez");
        (await TransferEventsAsync(stays.Id)).Should().BeEmpty();
        var approved = await ReadAsync(receiptOfTt.Id);
        (approved.Status, approved.ApprovalSource).Should().Be(
            (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman), "dekont onaylandı");
    }

    /// <summary>Dekont tahsisi (tasarım §4.2 son paragrafı, §2.7: "bayrak açıkken (<c>enabled</c>, <c>stopped</c>) yazılır; <c>off</c>'ta
    /// yazılmaz"; S3b planı Karar 9): kalanı dekonta eşit tek kayıt dekontun Id'siyle <c>Payment</c> tahsisi alır, kapsamın jetonu
    /// artar, kalan 0'a iner; <c>off</c> lisansta tahsis ve jeton artışı yok. Kişisi bilinmeyen dekontta tahsis yok.</summary>
    [Fact]
    public async Task Dekont_tahsisi_bayrak_acikken_offta_yok()
    {
        var tenant = await AddTenantAsync();
        foreach (var (hal, gate, allocates) in new[]
                 {
                     (Enabled, BankQuestionState.Enabled, true), (Stopped, BankQuestionState.Stopped, true),
                     (Off, BankQuestionState.Off, false),
                 })
        {
            var license = await AddLicenseAsync(tenant, hal);
            (await GateAsync(license)).Should().Be(gate, $"ön koşul: {hal}");
            var now = DateTimeOffset.UtcNow;
            var customer = await AddCustomerAsync(license);
            var stream = await AddStreamAsync(license, now.AddHours(-8));
            var record = await AddLeaseAsync(license, customer, stream, [await AddOrderAsync(license, customer, stream, 250m)],
                now.AddHours(-7));
            var receipt = await AddReceiptAsync(license, now.AddHours(-1), 250m, customer);

            (await ApproveAsync(receipt.Id, tenant)).Should().Be(PaymentDecisionOutcome.Decided, hal);

            var allocations = await AllocationsAsync(receipt.Id);
            if (allocates)
            {
                allocations.Select(a => (a.ExpectationId, a.Kind, a.Amount, a.ReversedAt)).Should().Equal(
                    new[] { (record, PaymentAllocationKind.Payment, 250m, (DateTimeOffset?)null) }, $"{hal}: Karar 9 tahsisi");
                (await VersionAsync(record)).Should().Be(2, $"{hal}: kapsamın jetonu artar");
                (await RemainingAsync(license, customer, record)).Should().Be(0m, $"{hal}: kalan kapanır");
            }
            else
            {
                allocations.Should().BeEmpty($"{hal}: bayrak kapalı, ödeme tahsissiz sayılır");
                (await VersionAsync(record)).Should().Be(1, $"{hal}: jeton artmaz");
            }
        }

        var unknownLicense = await AddLicenseAsync(tenant, Enabled);
        var owner = await AddCustomerAsync(unknownLicense);
        var at = DateTimeOffset.UtcNow;
        var unknownStream = await AddStreamAsync(unknownLicense, at.AddHours(-8));
        var unknownRecord = await AddLeaseAsync(unknownLicense, owner, unknownStream,
            [await AddOrderAsync(unknownLicense, owner, unknownStream, 250m)], at.AddHours(-7));
        var anonymous = await AddReceiptAsync(unknownLicense, at.AddHours(-1), 250m, customer: null);

        (await ApproveAsync(anonymous.Id, tenant)).Should().Be(PaymentDecisionOutcome.Decided);

        (await AllocationsAsync(anonymous.Id)).Should().BeEmpty("kişisi bilinmeyen dekontta tahsis yok");
        (await VersionAsync(unknownRecord)).Should().Be(1);
    }

    /// <summary>§15 Testler "Küçülen küme": 380'lik istek (3×100 + 80) bir 100'ün iptaliyle 280'e küçülür, 100 ve 180 ödenir (kalan 0);
    /// iptal geri alınınca kalan 100'e döner (etkin tutar her okumada hesaplanır). 100'lük dekontun onayı bu kalanla tahsis eder
    /// (Karar 9'un tam eşit tek birimi), kalan 0.</summary>
    [Fact]
    public async Task Iptal_geri_alininca_kalan_100_dekont_onayi_bu_kalanla_tahsis_eder()
    {
        var tenant = await AddTenantAsync();
        var license = await AddLicenseAsync(tenant, Enabled);
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-9));
        var cancelled = await AddOrderAsync(license, customer, stream, 100m);
        List<Guid> orders =
        [
            cancelled, await AddOrderAsync(license, customer, stream, 100m), await AddOrderAsync(license, customer, stream, 100m),
            await AddOrderAsync(license, customer, stream, 80m),
        ];
        var record = await AddLeaseAsync(license, customer, stream, orders, now.AddHours(-8));
        await ShapeOrderAsync(cancelled, o => o.CancelledAt = now.AddHours(-7));
        await AllocatePriorAsync(license, record, customer, 100m, now.AddHours(-6));
        await AllocatePriorAsync(license, record, customer, 180m, now.AddHours(-5));
        (await RemainingAsync(license, customer, record)).Should().Be(0m, "ön koşul: küçülen küme (280) ödendi");
        await ShapeOrderAsync(cancelled, o => o.CancelledAt = null);
        (await RemainingAsync(license, customer, record)).Should().Be(100m, "ön koşul: iptal geri alındı, kalan 100");
        var receipt = await AddReceiptAsync(license, now.AddHours(-1), 100m, customer);

        (await ApproveAsync(receipt.Id, tenant)).Should().Be(PaymentDecisionOutcome.Decided);

        (await AllocationsAsync(receipt.Id)).Select(a => (a.ExpectationId, a.Amount))
            .Should().Equal(new[] { (record, 100m) }, "kalan 100 ile tahsis");
        (await RemainingAsync(license, customer, record)).Should().Be(0m);
    }

    /// <summary>§15 Testler "Küçülen küme": 380'lik istek bir 100'ün iptaliyle 280'e küçüldükten sonra gelen 380'lik dekont küçülmüş
    /// kaydın [kalan, <c>NetAmount</c> − ödenmiş] aralığındadır (Karar 9'un 2. kuralı): hepsi ona, kalan −100 ("fazla ödenmiş
    /// görünüyor"); iptal geri alınınca kalan 0.</summary>
    [Fact]
    public async Task Iptalden_sonra_380lik_dekont_380_kalan_eksi_100_iptal_geri_alininca_0()
    {
        var tenant = await AddTenantAsync();
        var license = await AddLicenseAsync(tenant, Enabled);
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-9));
        var cancelled = await AddOrderAsync(license, customer, stream, 100m);
        List<Guid> orders =
        [
            cancelled, await AddOrderAsync(license, customer, stream, 100m), await AddOrderAsync(license, customer, stream, 100m),
            await AddOrderAsync(license, customer, stream, 80m),
        ];
        var record = await AddLeaseAsync(license, customer, stream, orders, now.AddHours(-8));
        await ShapeOrderAsync(cancelled, o => o.CancelledAt = now.AddHours(-7));
        (await RemainingAsync(license, customer, record)).Should().Be(280m, "ön koşul: küçülen küme");
        var receipt = await AddReceiptAsync(license, now.AddHours(-1), 380m, customer);

        (await ApproveAsync(receipt.Id, tenant)).Should().Be(PaymentDecisionOutcome.Decided);

        (await AllocationsAsync(receipt.Id)).Select(a => (a.ExpectationId, a.Amount))
            .Should().Equal(new[] { (record, 380m) }, "küçülmüş kaydın aralığında: hepsi ona");
        (await RemainingAsync(license, customer, record)).Should().Be(-100m, "fazla ödenmiş görünüyor");
        await ShapeOrderAsync(cancelled, o => o.CancelledAt = null);
        (await RemainingAsync(license, customer, record)).Should().Be(0m, "iptal geri alınınca kalan 0");
    }

    // ── Yardımcılar (banka yan etkileri) ─────────────────────────────────────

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

    /// <summary>Kiracı (kaydeder); Id'si döner. Kimlik alanları üretilir.</summary>
    private async Task<Guid> AddTenantAsync()
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await WithDbAsync(async db =>
        {
            db.Customers.Add(new Customer
            {
                Id = id, Email = $"pay-{Guid.NewGuid():N}@example.test", Name = "Yayıncı", PasswordHash = $"h-{Guid.NewGuid():N}",
                CreatedAt = now, EmailConfirmedAt = now,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Kiracının banka lisansı (kaydeder): <c>enabled</c> (bayrak, <c>Since</c>, eşleştirmeye açık bağlantı), <c>stopped</c>
    /// (bayrak açık, bağlantı durdurulmuş) ya da <c>off</c> (bayrak kapatılmış, <c>Since</c> ve bağlantı duruyor).</summary>
    private async Task<Guid> AddLicenseAsync(Guid tenant, string hal)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = tenant, LicenseKey = $"LDK-PAS-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = hal is Enabled or Stopped,
                BankQuestionsSince = now.AddDays(-3),
            });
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

    /// <summary>Lisansın gerçek soru hâli, fabrikanın banka ayarıyla.</summary>
    private async Task<BankQuestionState> GateAsync(Guid license)
    {
        using var scope = _factory.Services.CreateScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license, bank,
            CancellationToken.None)).State;
    }

    private static string NewLetters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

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

    /// <summary>Gelen hareket ve eşleşme satırı (kaydeder): karar, revizyon 1, öneri yok, kişi düzeyi sürüm; <paramref name="hash"/>
    /// verilirse karşı IBAN özeti geçerli IBAN'dan.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, PaymentMatchDecision decision, DateTimeOffset occurredAt,
        decimal amount, Action<PaymentMatch>? row = null, string? hash = null)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = $"EFT {NewLetters(6)}", TransactionCode = "FT", FetchedAt = occurredAt,
            CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
            CounterpartyIbanMasked = hash is null ? null : "TR.. **** 1234",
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

    /// <summary>Banka Eşleştirme sayfasının hareket denetimi (kaydeder): elle eşleme ya da kaldırma.</summary>
    private Task AddAuditAsync(Guid transactionId, string eventType, DateTimeOffset at) =>
        WithDbAsync(async db =>
        {
            db.AuditLogs.Add(new AuditLogEntry
            {
                Id = Guid.NewGuid(), EventType = eventType, TargetType = AuditTargets.BankTransaction,
                TargetId = transactionId.ToString(), OccurredAt = at, AdminId = Guid.NewGuid(), AdminUsername = "admin",
            });
            await db.SaveChangesAsync();
        });

    /// <summary>Bekleyen dekont (kaydeder): ödeme anı ve tutar; müşteri verilmezse bilinmeyen (shopper'sız).</summary>
    private async Task<Payment> AddReceiptAsync(Guid license, DateTimeOffset paidAt, decimal amount, Guid? customer)
    {
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
            PayerName = "", Status = PaymentStatus.Pending, WpfCustomerId = customer, CreatedAt = paidAt,
            UpdatedAt = paidAt.AddMinutes(5),
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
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
        var at = DateTimeOffset.UtcNow.AddHours(-10);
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

    /// <summary>Siparişi biçimler (kaydeder): istekten sonraki iptal ya da iptalin geri alınması.</summary>
    private Task ShapeOrderAsync(Guid order, Action<Order> shape) =>
        WithDbAsync(async db =>
        {
            shape(await db.Orders.SingleAsync(o => o.Id == order));
            await db.SaveChangesAsync();
        });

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
                RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1, ProductTotal = total,
                TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m, FullyFromBalance = false,
                RecipientPaysAtRequest = false, LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration,
                FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = license, WpfCustomerId = customer.ToString("N"), ScopeKey = scope }],
                RecordOrders = orders
                    .Select(o => new PaymentRequestRecordOrder { LicenseId = license, OrderId = o, PriceAtRequest = prices[o] })
                    .ToList(),
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Kaydın önceki düz dekont onayıyla (<c>ReceiptHuman</c>) yazılmış, geri alınmamış tahsisi (kaydeder).</summary>
    private Task AllocatePriorAsync(Guid license, Guid record, Guid customer, decimal amount, DateTimeOffset at) =>
        WithDbAsync(async db =>
        {
            var payment = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = license, WpfCustomerId = customer, Amount = amount, PaidAt = at, PayerName = "",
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

    /// <summary>Kaydın kalanı, okuyucunun tahsis görüntüsünden (<see cref="PersonExpectations.Allocation"/>).</summary>
    private async Task<decimal?> RemainingAsync(Guid license, Guid customer, Guid record)
    {
        using var scope = _factory.Services.CreateScope();
        var person = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>()
            .ReadAsync(license, customer, 0m, DateTimeOffset.UtcNow, CancellationToken.None);
        return person.Allocation.Single(r => r.RecordId == record).Remaining;
    }

    private Task<int> VersionAsync(Guid record) =>
        WithDbAsync(db => db.PaymentRequestRecords.AsNoTracking().Where(r => r.Id == record).Select(r => r.Version).SingleAsync());

    private Task<PaymentMatch> RowAsync(Guid txId) =>
        WithDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId));

    private Task<List<BankDecisionEvent>> TransferEventsAsync(Guid txId) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking().Where(e => e.TxId == txId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync());

    private Task<List<BankDecisionEvent>> LicenseEventsAsync(Guid license) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking().Where(e => e.LicenseId == license).ToListAsync());

    private Task<List<CustomerIbanMemory>> BondsAsync(Guid license, string hash) =>
        WithDbAsync(db => db.CustomerIbanMemories.AsNoTracking()
            .Where(m => m.LicenseId == license && m.IbanHash == hash).ToListAsync());

    private Task<List<PaymentExpectationAllocation>> AllocationsAsync(Guid paymentId) =>
        WithDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking().Where(a => a.PaymentId == paymentId).ToListAsync());
}
