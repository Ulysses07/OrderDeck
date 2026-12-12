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
/// Karar iskeletinin kilit altı kapısı, InMemory (S4 planı Görev 1, Karar 3): kilitten sonra hareket yeniden okunur ve kapı
/// yeniden koşar. Kapı lisansın hâline "açıkça onayı kaldırılmış hesap"ı ekler (K-6): hareketin lisansında ve
/// <c>ObifinAccountId</c>'sinde <see cref="BankAccount"/> satırı var ve <c>ApprovedAt</c> boşsa insan kararı 409
/// <c>matching-stopped</c>, değerlendirme <see cref="BankEvaluationOutcome.GaveUp"/>, eşleşmeyenin yeniden sorulması yanlış,
/// gecikmeli bağdaştırma yazmaz. Yüklem lisansla süzülür: aynı Obifin hesabı başka lisansta onaysız olsa da bu lisansın kararı
/// durmaz. Hesap satırı yoksa bugünkü gibi karar verilir. Geri alma ve bağ kaldırma üç hâlde açıktır, kilit altı kapı almaz.
/// InMemory'de işlem ve kilit yoktur; kapı ve yeniden okuma yine koşar. Kilitte bekleyen yarışlar
/// <see cref="BankDecisionSkeletonRelationalTests"/>'te (SQL Server).
/// </summary>
public sealed class BankDecisionSkeletonTests
{
    [Fact]
    public async Task Onayi_kaldirilmis_hesabin_hareketine_insan_karari_matching_stopped()
    {
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34", hash: NewHash());
        kit.AddAwaiting(tx, customer);
        // "Geri aç"ın satırı: aynı hesabın gözardı edilmiş hareketi.
        var dismissed = kit.AddTx("EFT GELEN", amount: 120m);
        kit.AddDismissed(dismissed, revision: 2);
        kit.AddAccount(kit.LicenseId, tx.ObifinAccountId, approved: false);
        (await kit.GateAsync()).Should().Be(BankQuestionState.Enabled, "ön koşul: hâl açık, yalnız hesabın onayı kaldırılmış");
        var before = await kit.RowAsync(tx.Id);
        var dismissedBefore = await kit.RowAsync(dismissed.Id);

        var confirm = await kit.ConfirmAsync(tx.Id, customer, revision: 1);
        var decline = await kit.DecideAsync(d => d.DeclineAsync(kit.LicenseId, tx.Id, 1, Guid.NewGuid(), Owner,
            CancellationToken.None));
        var dismiss = await kit.DecideAsync(d => d.DismissAsync(kit.LicenseId, tx.Id, 1, Guid.NewGuid(),
            BankDismissReason.OwnTransfer, note: null, Owner, CancellationToken.None));
        var restore = await kit.DecideAsync(d => d.RestoreAsync(kit.LicenseId, dismissed.Id, 2, Guid.NewGuid(), Owner,
            CancellationToken.None));

        new[] { confirm.Kind, decline.Kind, dismiss.Kind, restore.Kind }.Should().AllBeEquivalentTo(
            BankDecisionReplyKind.MatchingStopped, "onayı kaldırılmış hesabın verisi işlenmez (K-6)");
        (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction),
            "satır ve revizyon değişmez");
        (await kit.RowAsync(dismissed.Id)).Should().BeEquivalentTo(dismissedBefore, o => o.Excluding(m => m.BankTransaction),
            "gözardı edilmiş satır geri açılmaz");
        (await kit.EventsAsync()).Should().BeEmpty("olay yazılmaz");
        (await kit.Db.Payments.AsNoTracking().CountAsync(p => p.LicenseId == kit.LicenseId)).Should().Be(0, "ödeme yazılmaz");
        (await kit.Db.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == kit.LicenseId)).Should().Be(0);
    }

    [Fact]
    public async Task Onayi_kaldirilmis_hesabin_hareketi_degerlendirilmez_GaveUp()
    {
        using var kit = new Kit();
        kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34", hash: NewHash());
        kit.AddAccount(kit.LicenseId, tx.ObifinAccountId, approved: false);

        (await kit.EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.GaveUp, "kilit altı kapı onayı kaldırılmış hesabı görür");

        (await kit.Db.PaymentMatches.AsNoTracking().CountAsync(m => m.BankTransactionId == tx.Id)).Should().Be(0, "satır yazılmaz");
        (await kit.EventsAsync()).Should().BeEmpty("Evaluated yazılmaz");
    }

    /// <summary><c>Unmatched → Awaiting</c>'in kilit altı kapısı (Karar 3): açıklamadaki kullanıcı adı öneri üretse de onayı
    /// kaldırılmış hesabın eşleşmeyen satırı soruya dönmez. Sonuç yanlış, satır ve revizyon değişmez, <c>Reevaluated</c> yok.</summary>
    [Fact]
    public async Task Onayi_kaldirilmis_hesabin_eslesmeyen_satiri_yeniden_sorulmaz()
    {
        using var kit = new Kit();
        kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34", hash: NewHash());
        kit.AddUnmatched(tx, revision: 1);
        kit.AddAccount(kit.LicenseId, tx.ObifinAccountId, approved: false);
        var before = await kit.RowAsync(tx.Id);

        (await kit.ReevaluateAsync(tx.Id)).Should().BeFalse("kilit altı kapı onayı kaldırılmış hesabı görür");

        (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction),
            "satır ve revizyon değişmez");
        (await kit.EventsAsync()).Should().BeEmpty("Reevaluated yazılmaz");
    }

    [Fact]
    public async Task Onayi_kaldirilmis_hesabin_hareketine_bagdastirma_yazmaz()
    {
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34", occurredAt: DateTimeOffset.UtcNow.AddHours(-2), amount: 450m,
            hash: NewHash());
        // Önerinin müşterisinin onaylı dekontu: tek tutar ve zaman adayı bu hareket, bağ doğrulanmış (Karar 12'nin dalı).
        var receipt = kit.AddApprovedReceipt(customer, 450m, tx.OccurredAt.AddMinutes(10));
        kit.AddAccount(kit.LicenseId, tx.ObifinAccountId, approved: false);

        bool written;
        await using (var db = kit.NewDb())
            written = await BankServiceGraph.Build(db, kit.Bank).Decisions.ReconcileReceiptAsync(receipt.Id, CancellationToken.None);

        written.Should().BeFalse("onayı kaldırılmış hesabın hareketi aday değil (S4 kontrolcü kararı 24; kilit altı kapı da görür): "
            + "dal yazmaz, iş gölge yolunu koşar");
        (await kit.Db.PaymentMatches.AsNoTracking().CountAsync(m => m.BankTransactionId == tx.Id)).Should().Be(0, "satır yazılmaz");
        (await kit.Db.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == kit.LicenseId)).Should().Be(0,
            "bağ öğretilmez");
        (await kit.EventsAsync()).Should().BeEmpty("Evaluated yazılmaz");
    }

    /// <summary>(koruma) Hesap satırı yoksa görüş yok (Karar 3): çekim yalnız onaylı hesabın hareketini yazar, var olan testler hesap
    /// satırı tohumlamaz. "Evet" bugünkü gibi yazar.</summary>
    [Fact]
    public async Task Hesap_satiri_olmayan_harekette_karar_bugunku_gibi()
    {
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34", hash: NewHash());
        kit.AddAwaiting(tx, customer);

        var reply = await kit.ConfirmAsync(tx.Id, customer, revision: 1);

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok);
        (await kit.RowAsync(tx.Id)).Decision.Should().Be(PaymentMatchDecision.Approved);
    }

    [Fact]
    public async Task Baska_lisansta_ayni_ObifinAccountIdli_onaysiz_hesap_karari_durdurmaz()
    {
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34", hash: NewHash());
        kit.AddAwaiting(tx, customer);
        // Aynı Obifin kullanıcısı başka lisansta da kayıtlı; orada hesap reddedilmiş. Bu lisansta hesap onaylı.
        var otherLicense = kit.AddLicense();
        kit.AddAccount(otherLicense, tx.ObifinAccountId, approved: false);
        kit.AddAccount(kit.LicenseId, tx.ObifinAccountId, approved: true);

        var reply = await kit.ConfirmAsync(tx.Id, customer, revision: 1);

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "başka lisansın reddi bu lisansın kararını durdurmaz");
        (await kit.RowAsync(tx.Id)).Decision.Should().Be(PaymentMatchDecision.Approved);
    }

    /// <summary>(koruma) Üç hâlde açık uçlar (tasarım §2.7: geri alma, bağ kaldırma) kilit altı kapı almaz (Karar 3 "Kapsam dışı"):
    /// onay ve dekont bağı <c>enabled</c>'da kurulur, sonra bağlantı durdurulur; geri alma da bağ kaldırma da 200.</summary>
    [Fact]
    public async Task Durdurulmus_baglantida_geri_alma_ve_bag_kaldirma_acik()
    {
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var approved = kit.AddTx("HAVALE ornek_musteri34", occurredAt: DateTimeOffset.UtcNow.AddHours(-3), hash: NewHash());
        kit.AddAwaiting(approved, customer);
        (await kit.ConfirmAsync(approved.Id, customer, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul");
        var linked = kit.AddTx("EFT GELEN", occurredAt: DateTimeOffset.UtcNow.AddHours(-5), amount: 230m);
        var receipt = kit.AddApprovedReceipt(customer, 230m, linked.OccurredAt.AddMinutes(10));
        kit.AddClosedByReceipt(linked, customer, receipt.Id);
        kit.StopConnection();
        (await kit.GateAsync()).Should().Be(BankQuestionState.Stopped, "ön koşul: bağlantı durduruldu");

        var revert = await kit.RevertAsync(approved.Id, revision: 2);
        var unlink = await kit.RevertAsync(linked.Id, revision: 1);

        (revert.Kind, revert.Decision).Should().Be((BankDecisionReplyKind.Ok, (PaymentMatchDecision?)PaymentMatchDecision.Unmatched),
            "geri alma üç hâlde de açık");
        (unlink.Kind, unlink.Decision).Should().Be((BankDecisionReplyKind.Ok, (PaymentMatchDecision?)PaymentMatchDecision.Unmatched),
            "bağ kaldırma üç hâlde de açık");
    }

    private static readonly BankActor Owner = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Lisans (bayrak açık, <c>Since</c> hareketlerden önce), eşleştirmeye açık bağlantı ve geçerli banka anahtarı: hâl
    /// <c>enabled</c>. Kimlikler, anahtar ve telefonlar üretilir.</summary>
    private sealed class Kit : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"bank-skeleton-{Guid.NewGuid():N}";

        public Kit()
        {
            Db = NewDb();
            OwnerId = Guid.NewGuid();
            LicenseId = AddLicense(OwnerId);
            var now = DateTimeOffset.UtcNow;
            Db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            Db.SaveChanges();
        }

        public Guid LicenseId { get; }

        public Guid OwnerId { get; }

        /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
        public BankOptions Bank { get; } = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

        public LicenseDbContext Db { get; }

        public void Dispose() => Db.Dispose();

        public LicenseDbContext NewDb() =>
            new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(_name, _root).Options);

        public Guid AddLicense(Guid? owner = null)
        {
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            Db.Licenses.Add(new License
            {
                Id = id, CustomerId = owner ?? Guid.NewGuid(), LicenseKey = $"bs-{Guid.NewGuid():N}", SkuCode = "STD",
                ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true,
                BankQuestionsSince = now.AddDays(-3),
            });
            Db.SaveChanges();
            return id;
        }

        public Guid AddCustomer(string username)
        {
            var id = Guid.NewGuid();
            Db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = LicenseId, Platform = "youtube", Username = username, UpdatedAt = DateTimeOffset.UtcNow,
            });
            Db.SaveChanges();
            return id;
        }

        public BankTransaction AddTx(string description, DateTimeOffset? occurredAt = null, decimal amount = 100m,
            string? hash = null)
        {
            var at = occurredAt ?? DateTimeOffset.UtcNow.AddHours(-1);
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
                ObifinAccountId = 7, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount,
                Currency = "TL", OccurredAt = at, Description = description, TransactionCode = "FT", FetchedAt = at,
                CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
            };
            Db.BankTransactions.Add(tx);
            Db.SaveChanges();
            return tx;
        }

        /// <summary>Hareketin bekleyen sorusu: öneri verilen müşteri (kullanıcı adı katmanı), revizyon 1.</summary>
        public void AddAwaiting(BankTransaction tx, Guid customer)
        {
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
                ProposedWpfCustomerId = customer, Layer = PaymentMatchLayer.UsernameInDescription,
                Confidence = PaymentMatcher.UsernameConfidence, Evidence = "username=ornekmusteri34",
                MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
                AskReasons = "UsernameOnly", DecidedVia = BankDecisionSurface.Sink, CreatedAt = tx.FetchedAt,
                UpdatedAt = tx.FetchedAt,
            });
            Db.SaveChanges();
        }

        /// <summary>Hareketin dekonta bağlı kapanmış satırı (<c>ClosedByReceipt</c>, revizyon 1).</summary>
        public void AddClosedByReceipt(BankTransaction tx, Guid customer, Guid receiptId)
        {
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.ConfirmedByHuman,
                ProposedWpfCustomerId = customer, PaymentId = receiptId, ActualWpfCustomerId = customer,
                DecidedAt = tx.OccurredAt.AddMinutes(20), Layer = PaymentMatchLayer.NameAmount,
                Confidence = PaymentMatcher.NameConfidence, Evidence = "name:2", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                Decision = PaymentMatchDecision.ClosedByReceipt, DecisionRevision = 1, DecidedVia = BankDecisionSurface.ReceiptApproval,
                CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
            });
            Db.SaveChanges();
        }

        /// <summary>Karar katmanındaki eşleşmeyen satır: öneri yok, kişi düzeyi sürüm, verilen revizyon, jeton çekim anı.</summary>
        public void AddUnmatched(BankTransaction tx, int revision)
        {
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                Decision = PaymentMatchDecision.Unmatched, DecisionRevision = revision, DecidedVia = BankDecisionSurface.Panel,
                CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
            });
            Db.SaveChanges();
        }

        /// <summary>Gözardı edilmiş satır (kendi havalesi): öneri yok, verilen revizyon.</summary>
        public void AddDismissed(BankTransaction tx, int revision)
        {
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                Decision = PaymentMatchDecision.Dismissed, DismissReason = BankDismissReason.OwnTransfer, DecisionRevision = revision,
                DecidedVia = BankDecisionSurface.Panel, CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
            });
            Db.SaveChanges();
        }

        /// <summary>Lisansın Obifin hesabı; <paramref name="approved"/> yanlışsa onayı kaldırılmış (yönetici reddi, KVKK Ö-10).</summary>
        public void AddAccount(Guid licenseId, long obifinAccountId, bool approved)
        {
            var now = DateTimeOffset.UtcNow;
            Db.BankAccounts.Add(new BankAccount
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, ObifinAccountId = obifinAccountId, BankaKodu = "qnb",
                IbanMasked = "TR..", Active = true, RefreshedAt = now, ApprovedAt = approved ? now.AddDays(-10) : null,
            });
            Db.SaveChanges();
        }

        /// <summary>Müşterinin shopper'ı (bağlantısıyla) ve onaylı dekontu. Kimlikler ve telefon üretilir.</summary>
        public Payment AddApprovedReceipt(Guid customer, decimal amount, DateTimeOffset paidAt)
        {
            var now = DateTimeOffset.UtcNow;
            var shopper = new Shopper
            {
                Id = Guid.NewGuid(), FullName = "Deneme Alici", Phone = TestPhone.NewE164(), Address = "-", CreatedAt = now,
                UpdatedAt = now,
            };
            Db.Shoppers.Add(shopper);
            Db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = LicenseId, Platform = "youtube",
                Username = $"u_{shopper.Id:N}", WpfCustomerId = customer, JoinedAt = now,
            });
            var receipt = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, ShopperId = shopper.Id, WpfCustomerId = customer,
                PayerName = "DEKONT GONDEREN", Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
                Status = PaymentStatus.Approved, ApprovedAt = now, CreatedAt = now, UpdatedAt = now,
            };
            Db.Payments.Add(receipt);
            Db.SaveChanges();
            return receipt;
        }

        public void StopConnection()
        {
            Db.ObifinConnections.Single(c => c.LicenseId == LicenseId).Status = ObifinConnectionStatus.Disabled;
            Db.SaveChanges();
        }

        public async Task<BankQuestionState> GateAsync()
        {
            await using var db = NewDb();
            return (await BankQuestionGate.ReadAsync(db, LicenseId, Bank, CancellationToken.None)).State;
        }

        public async Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.EvaluateAsync(tx, BankDecisionSurface.Sink,
                CancellationToken.None);
        }

        public async Task<bool> ReevaluateAsync(Guid txId)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.ReevaluateUnmatchedAsync(txId, BankDecisionSurface.Sweep,
                CancellationToken.None);
        }

        public Task<BankDecisionReply> ConfirmAsync(Guid txId, Guid customer, int revision) =>
            DecideAsync(d => d.ConfirmAsync(LicenseId, txId, new BankConfirmInput(customer, revision, Guid.NewGuid(), null, null, []),
                Owner, OwnerId, DataDestruction.AdminActor, CancellationToken.None));

        public async Task<BankDecisionReply> DecideAsync(Func<BankPaymentDecisionService, Task<BankDecisionReply>> decide)
        {
            await using var db = NewDb();
            return await decide(BankServiceGraph.Build(db, Bank).Decisions);
        }

        public async Task<BankRevertReply> RevertAsync(Guid txId, int revision)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.RevertAsync(LicenseId, txId, BankRevertReason.WrongCustomer,
                revision, Guid.NewGuid(), Owner, DataDestruction.AdminActor, CancellationToken.None);
        }

        public Task<PaymentMatch> RowAsync(Guid txId) =>
            Db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId);

        public Task<List<BankDecisionEvent>> EventsAsync() =>
            Db.BankDecisionEvents.AsNoTracking().Where(e => e.LicenseId == LicenseId).ToListAsync();
    }
}
