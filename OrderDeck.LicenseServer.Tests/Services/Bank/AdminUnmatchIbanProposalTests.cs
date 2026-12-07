using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Yönetici sayfasında eşlemeyi kaldırma (<see cref="PaymentMatchReconciler.UnmatchAsync"/>) sildiği IBAN bağından türeyen karar
/// katmanı önerilerini aynı kayıtta boşaltır (son inceleme bulgusu C2; kontrolcü kararı: tasarım §3'ün dördüncü istisnasına yönetici
/// kaldırması da girer, yalnız karar katmanı satırları; metni <c>docs(bank)</c> işinde). Bayrak açık lisansta yönetici
/// <c>Since</c>'ten eski, gölgedeki (<c>None</c>) T1'i D'ye elle eşler, elle eşleme D/H çiftini öğretir; sonra değerlendirilen T2
/// D'yi "IBAN hafızası" ile önerir ve soru olur. Kaldırma D/H'yi siler; kaldırmanın kayıttan sonraki yeniden hesabı yalnız kararsız
/// satırlara dokunur, karar katmanındaki T2 kilitlidir: öneri kalsaydı bayat ekrandan verilen "Evet" D'ye yanlış bir banka ödemesi
/// yazardı. KVKK silmesinin kuralı kaldırmanın kaydında yalnız karar katmanı satırlarına uygulanır
/// (<see cref="BankSubjectScrub.RewoundBondProposalsAsync"/>): soruda öneri boşalır, nedenler önerisiz alt kümeye iner, revizyon +1,
/// bayat "Evet" 409 <c>stale</c>; kararlı satırda yalnız öneri, IBAN desteği ve kanıt boşalır, karar kalır. Önerilen kişinin aynı
/// özete başka bir bağı kalıyorsa (olağan kopyadaki bağ) öneri değişmez. Kararsız satır bugünkü yoldadır: kural ona yazmaz, yeniden
/// hesap penceresinin dışındaki satır kaldırmadan önceki gibi kalır (canlı davranış). InMemory, üretimdeki grafikle
/// (<see cref="BankServiceGraph"/>); lisans <c>enabled</c> tohumlanır (bayrak, <c>Since</c> üç gün önce, bağlantı, geçerli üretilmiş
/// banka anahtarı). Kimlikler, özetler ve kullanıcı adları üretilir.
/// </summary>
public sealed class AdminUnmatchIbanProposalTests
{
    /// <summary>Asıl senaryo: kaldırmadan sonra T2'nin önerisi boş, nedenler önerisiz alt kümede, revizyon +1; T2'ye eski revizyonla
    /// "Evet" 409 <c>stale</c>, D'ye banka ödemesi, olay ve çift yazılmaz. Düzeltmeden önce öneri kalıyor, revizyon değişmiyordu.</summary>
    [Fact]
    public async Task Kaldirma_sildigi_ciftten_turemis_soru_onerisini_bosaltir_bayat_Evet_409()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var manual = kit.AddCustomer();
        var hash = NewHash();
        var unmatched = await kit.AddManuallyMatchedShadowTxAsync(now.AddDays(-5), hash, manual);
        (await kit.BondsAsync(hash)).Select(b => (b.WpfCustomerId, b.LearnedFrom, b.SourceBankTransactionId)).Should().Equal(
            new[] { (manual, IbanMemorySource.ManualMatch, (Guid?)unmatched.Id) }, "ön koşul: elle eşleme D/H'yi öğretti");
        var later = kit.AddTx(now.AddMinutes(-30), hash, amount: 250m);
        (await kit.EvaluateAsync(later)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: Since'ten yeni havale soru");
        var before = await kit.RowAsync(later.Id);
        ShouldBeIbanQuestion(before, manual, "ön koşul: yeni havale D'yi elle eşlemenin öğrettiği çiftten önerir");

        (await kit.UnmatchAsync(unmatched.Id)).Should().BeTrue("bağlantı açık: kaldırılan satırın önerisi yeniden hesaplandı");

        (await kit.BondsAsync(hash)).Should().BeEmpty("ön koşul: kaldırma elle eşlemenin öğrettiği D/H'yi sildi");
        (await kit.RowAsync(later.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = before.DecisionRevision + 1,
            Status = PaymentMatchStatus.NoProposal,
            ProposedWpfCustomerId = (Guid?)null,
            Layer = PaymentMatchLayer.None,
            Confidence = 0m,
            SupportedByIbanMemory = false,
            Evidence = (string?)null,
            AskReasons = BankAskReasons.Format(BankAskReasons.Parse(before.AskReasons)
                .Where(r => r is BankAskReason.ReceiptOtherCustomer or BankAskReason.TooOld)),
            DecidedAt = (DateTimeOffset?)null,
            PaymentId = (Guid?)null,
        }, "silinen bağdan türeyen öneri boşalır: soru önerisiz sorulur, bayat ekranın revizyonu tutmaz");

        var events = (await kit.EventsAsync(later.Id)).Count;
        (await kit.ConfirmAsync(later.Id, manual, before.DecisionRevision)).Kind.Should().Be(BankDecisionReplyKind.Stale,
            "bayat ekranın Evet'i silinen bağın kişisine yanlış bir banka ödemesi yazmaz");
        (await kit.BankPaymentsAsync(later.Id)).Should().BeEmpty("banka ödemesi yazılmaz");
        (await kit.EventsAsync(later.Id)).Should().HaveCount(events, "karar olayı yazılmaz");
        (await kit.BondsAsync(hash)).Should().BeEmpty("çift yazılmaz");
    }

    /// <summary>Korunan kol (koruma): D'nin aynı özete başka bir bağı da var (D'nin olağan kopyasında, başka bir havaleden, T0'dan
    /// öğrenilmiş; zincir asıl kayda varır, <see cref="IbanBondPersons"/> onu D'ye sayar). Kaldırma elle eşlemenin öğrettiği D/H'yi
    /// siler, kalan bağ D'yi destekler: T2'nin önerisi, nedenleri ve revizyonu değişmez.</summary>
    [Fact]
    public async Task Kaldirma_kisinin_kalan_bagi_onerisini_destekliyorsa_soru_degismez()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var manual = kit.AddCustomer();
        var copy = kit.AddCustomer(mergedInto: manual);
        var hash = NewHash();
        var teaching = kit.AddTx(now.AddDays(-10), hash);
        kit.AddBond(copy, hash, IbanMemorySource.ManualMatch, now.AddDays(-10), sourceTx: teaching.Id);
        var unmatched = await kit.AddManuallyMatchedShadowTxAsync(now.AddDays(-5), hash, manual);
        var later = kit.AddTx(now.AddMinutes(-30), hash, amount: 250m);
        (await kit.EvaluateAsync(later)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: Since'ten yeni havale soru");
        var before = await kit.RowAsync(later.Id);
        ShouldBeIbanQuestion(before, manual, "ön koşul: yeni havale D'yi IBAN hafızasıyla önerir");

        (await kit.UnmatchAsync(unmatched.Id)).Should().BeTrue();

        (await kit.BondsAsync(hash)).Select(b => (b.WpfCustomerId, b.SourceBankTransactionId)).Should().Equal(
            new[] { (copy, (Guid?)teaching.Id) }, "ön koşul: elle eşlemenin öğrettiği D/H silindi, kopyadaki bağ kalır");
        (await kit.RowAsync(later.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction),
            "kalan bağ D'yi destekliyor: öneri, nedenler ve revizyon değişmez");
    }

    /// <summary>Canlı davranış koruması (koruma): kural kararsız (<c>None</c>) satıra yazmaz. Aynı özette yeniden hesap penceresinin
    /// (<see cref="PaymentMatchReconciler.ReevaluationSince"/>) dışında kalan, gölgede D'yi "IBAN hafızası" ile öneren satır kaldırmadan
    /// sonra da aynen kalır: kaldırmanın kayıttan sonraki yeniden hesabı onu seçmez (bugünkü yol), yeni kural da ona dokunmaz.</summary>
    [Fact]
    public async Task Kaldirma_pencere_disindaki_kararsiz_satira_dokunmaz()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var manual = kit.AddCustomer();
        var hash = NewHash();
        var unmatched = await kit.AddManuallyMatchedShadowTxAsync(now.AddDays(-5), hash, manual);
        var old = kit.AddTx(now.AddDays(-35), hash, amount: 300m);
        (await kit.EvaluateAsync(old)).Should().Be(BankEvaluationOutcome.Shadow, "ön koşul: Since'ten eski havale gölgede");
        var before = await kit.RowAsync(old.Id);
        before.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.None,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)manual,
            Layer = PaymentMatchLayer.IbanMemory,
            DecidedAt = (DateTimeOffset?)null,
        }, "ön koşul: pencere dışındaki kararsız satır D'yi IBAN hafızasıyla önerir");
        old.OccurredAt.Should().BeBefore(kit.ReevaluationSince(now), "ön koşul: satır yeniden hesap penceresinin dışında");

        (await kit.UnmatchAsync(unmatched.Id)).Should().BeTrue();

        (await kit.BondsAsync(hash)).Should().BeEmpty("ön koşul: kaldırma D/H'yi sildi");
        (await kit.RowAsync(old.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction),
            "kural kararsız satıra yazmaz; pencere dışındaki satırı bugünkü yol da yeniden hesaplamaz");
    }

    /// <summary>Karar katmanında kararlı satır: T4 D'yi "IBAN hafızası" ile önerdi, yayıncı "Evet" dedi (<c>Approved</c>, D; "Evet"
    /// elle eşlemenin çiftini yükseltir, öğreten havale T1 kalır). Kaldırma T1'in öğrettiği çifti siler; T4'e KVKK'nın kararlı kolu
    /// uygulanır: yalnız öneri, IBAN desteği ve kanıt boşalır; karar, gerçek müşteri, durum, katman, güven, karar anı, ödeme, IBAN
    /// işareti ve revizyon kalır, banka ödemesi onaylı kalır. Düzeltmeden önce öneri kalıyordu.</summary>
    [Fact]
    public async Task Kaldirma_kararli_satirda_yalniz_oneri_alanlarini_bosaltir_karar_kalir()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var manual = kit.AddCustomer();
        var hash = NewHash();
        var unmatched = await kit.AddManuallyMatchedShadowTxAsync(now.AddDays(-5), hash, manual);
        var approved = kit.AddTx(now.AddHours(-2), hash, amount: 250m);
        (await kit.EvaluateAsync(approved)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: Since'ten yeni havale soru");
        ShouldBeIbanQuestion(await kit.RowAsync(approved.Id), manual, "ön koşul: havale D'yi IBAN hafızasıyla önerir");
        (await kit.ConfirmAsync(approved.Id, manual, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: Evet");
        var before = await kit.RowAsync(approved.Id);
        before.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Approved,
            ActualWpfCustomerId = (Guid?)manual,
            ProposedWpfCustomerId = (Guid?)manual,
            SupportedByIbanMemory = true,
        }, "ön koşul: önerili soru D için onaylandı");
        (await kit.BondsAsync(hash)).Select(b => (b.WpfCustomerId, b.LearnedFrom, b.SourceBankTransactionId)).Should().Equal(
            new[] { (manual, IbanMemorySource.BankConfirm, (Guid?)unmatched.Id) },
            "ön koşul: Evet elle eşlemenin çiftini yükseltti, öğreten havale T1 kaldı");

        (await kit.UnmatchAsync(unmatched.Id)).Should().BeTrue();

        (await kit.BondsAsync(hash)).Should().BeEmpty("ön koşul: kaldırma T1'in öğrettiği çifti sildi");
        var after = await kit.RowAsync(approved.Id);
        (after.ProposedWpfCustomerId, after.SupportedByIbanMemory, after.Evidence).Should().Be(
            ((Guid?)null, false, (string?)null), "kararlı kol: yalnız öneri, IBAN desteği ve kanıt boşalır");
        after.Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction).Excluding(m => m.ProposedWpfCustomerId)
                .Excluding(m => m.SupportedByIbanMemory).Excluding(m => m.Evidence).Excluding(m => m.UpdatedAt),
            "karar, gerçek müşteri, durum, katman, güven, karar anı, ödeme, IBAN işareti ve revizyon kalır");
        (await kit.BankPaymentsAsync(approved.Id)).Should().ContainSingle()
            .Which.Status.Should().Be(PaymentStatus.Approved, "banka ödemesi onaylı kalır");
    }

    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Satır D'yi "IBAN hafızası" ile öneren sorudur (karar anı ve dekont boş).</summary>
    private static void ShouldBeIbanQuestion(PaymentMatch row, Guid customer, string because) =>
        row.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)customer,
            Layer = PaymentMatchLayer.IbanMemory,
            SupportedByIbanMemory = true,
            DecidedAt = (DateTimeOffset?)null,
            PaymentId = (Guid?)null,
        }, because);

    /// <summary>
    /// <c>enabled</c> lisans (bayrak, <c>Since</c> üç gün önce, <c>Verified</c> bağlantı, geçerli üretilmiş banka anahtarı; otomatik
    /// onay kapalı) ve tek InMemory deposu. <see cref="Db"/> tohum ve izlemesiz doğrulama içindir; her karar ve yönetici eylemi kendi
    /// bağlamında, üretimdeki grafikle koşar (<see cref="BankServiceGraph"/>).
    /// </summary>
    private sealed class Kit : IDisposable
    {
        private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"admin-unmatch-proposal-{Guid.NewGuid():N}";

        public Kit()
        {
            Db = NewDb();
            var now = DateTimeOffset.UtcNow;
            Db.Licenses.Add(new License
            {
                Id = LicenseId, CustomerId = OwnerId, LicenseKey = $"aup-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-3),
            });
            Db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            Db.SaveChanges();
        }

        public Guid LicenseId { get; } = Guid.NewGuid();

        /// <summary>Kiracı (lisans sahibi).</summary>
        public Guid OwnerId { get; } = Guid.NewGuid();

        /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
        public BankOptions Bank { get; } = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

        public LicenseDbContext Db { get; }

        public void Dispose() => Db.Dispose();

        private LicenseDbContext NewDb() =>
            new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(_name, _root).Options);

        /// <summary>Bağdaştırıcının yeniden hesap penceresinin başı, bu kit'in banka ayarıyla.</summary>
        public DateTimeOffset ReevaluationSince(DateTimeOffset now)
        {
            using var db = NewDb();
            return BankServiceGraph.Build(db, Bank).Reconciler.ReevaluationSince(now);
        }

        /// <summary>Sink değerlendirmesi kendi bağlamında.</summary>
        public async Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
        }

        /// <summary>"Evet" kendi bağlamında (sahip, panel; istek seçimi boş, istek kimliği üretilir).</summary>
        public async Task<BankDecisionReply> ConfirmAsync(Guid txId, Guid customer, int revision)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.ConfirmAsync(LicenseId, txId,
                new BankConfirmInput(customer, revision, Guid.NewGuid(), null, null, []), OwnerAtPanel, OwnerId,
                DataDestruction.AdminActor, CancellationToken.None);
        }

        /// <summary>Banka Eşleştirme sayfasının elle eşlemesi, kendi bağlamında.</summary>
        public async Task ManualMatchAsync(Guid txId, Guid customer)
        {
            await using var db = NewDb();
            await BankServiceGraph.Build(db, Bank).Reconciler.ManualMatchAsync(LicenseId, txId, customer, CancellationToken.None);
        }

        /// <summary>Banka Eşleştirme sayfasının kaldırması, kendi bağlamında; kaldırılan satırın önerisi yeniden hesaplandıysa true.</summary>
        public async Task<bool> UnmatchAsync(Guid txId)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Reconciler.UnmatchAsync(LicenseId, txId, CancellationToken.None);
        }

        /// <summary><c>Since</c>'ten eski havale (kaydeder): değerlendirme gölgede yazar (<c>None</c>), yönetici onu
        /// <paramref name="customer"/>'a elle eşler; elle eşleme çifti öğretir.</summary>
        public async Task<BankTransaction> AddManuallyMatchedShadowTxAsync(DateTimeOffset occurredAt, string hash, Guid customer)
        {
            var tx = AddTx(occurredAt, hash);
            (await EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Shadow, "ön koşul: Since'ten eski havale gölgede yazılır");
            await ManualMatchAsync(tx.Id, customer);
            (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.None,
                ActualWpfCustomerId = (Guid?)customer,
            }, "ön koşul: yönetici kararı karar katmanının dışında");
            return tx;
        }

        public Task<PaymentMatch> RowAsync(Guid txId) =>
            Db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId);

        public Task<List<CustomerIbanMemory>> BondsAsync(string hash) =>
            Db.CustomerIbanMemories.AsNoTracking().Where(m => m.LicenseId == LicenseId && m.IbanHash == hash).ToListAsync();

        /// <summary>Hareketi onaylatan banka satırları.</summary>
        public Task<List<Payment>> BankPaymentsAsync(Guid txId) =>
            Db.Payments.AsNoTracking().Where(p => p.BankTransactionId == txId && p.Source == PaymentSource.Bank).ToListAsync();

        public Task<List<BankDecisionEvent>> EventsAsync(Guid txId) =>
            Db.BankDecisionEvents.AsNoTracking().Where(e => e.TxId == txId).ToListAsync();

        /// <summary>Müşteri kaydı (kaydeder); <paramref name="mergedInto"/> verilirse onun olağan kopyası. Kullanıcı adı üretilir.</summary>
        public Guid AddCustomer(Guid? mergedInto = null)
        {
            var id = Guid.NewGuid();
            Db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = LicenseId, Platform = "youtube", Username = $"u_{Guid.NewGuid():N}", MergedIntoId = mergedInto,
                UpdatedAt = DateTimeOffset.UtcNow.AddDays(-40),
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Gelen havale (kaydeder): çekim anı işlem anı, özet geçerli IBAN'dan, dışlanmamış kod, TL.</summary>
        public BankTransaction AddTx(DateTimeOffset occurredAt, string hash, decimal amount = 100m)
        {
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
                OccurredAt = occurredAt, Description = "EFT GELEN", TransactionCode = "FT", FetchedAt = occurredAt,
                CounterpartyIbanHash = hash, CounterpartyIbanHashValid = true, CounterpartyIbanMasked = "TR.. **** 1234",
            };
            Db.BankTransactions.Add(tx);
            Db.SaveChanges();
            return tx;
        }

        /// <summary>IBAN bağı (kaydeder), kurulma ve son doğrulama anı <paramref name="at"/>; öğreten havale
        /// <paramref name="sourceTx"/>.</summary>
        public void AddBond(Guid customer, string hash, IbanMemorySource source, DateTimeOffset at, Guid sourceTx)
        {
            Db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..",
                LearnedFrom = source, SourceBankTransactionId = sourceTx, CreatedAt = at, LastConfirmedAt = at,
            });
            Db.SaveChanges();
        }
    }
}
