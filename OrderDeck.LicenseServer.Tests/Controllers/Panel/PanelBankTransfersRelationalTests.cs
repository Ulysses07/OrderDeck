using System.Data.SqlTypes;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Pagination;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// <see cref="BankTransferReader"/>'ın liste ve sayaç sorguları GERÇEK SQL Server'da (S3a planı Görev 15): InMemory sorguyu C#'ta
/// koşar; birleşim, imleç karşılaştırması (<c>Guid.CompareTo</c>), boş değerli tarih penceresi, alt sorgu ve listede arama SQL'e
/// çevrilemezse ancak burada düşer. Aynı senaryo (Id'ler ve anlar bir kez üretilir) iki sağlayıcıya yazılır; SQL'in sonucu
/// beklenene, InMemory'ninki SQL'inkine eşit. Eşit anlı iki satırın Id'leri iki sağlayıcının sırasında da aynı sırada üretilir
/// (SQL Server <c>uniqueidentifier</c>'ı .NET'ten farklı sıralar). Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelBankTransfersRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    public PanelBankTransfersRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewSqlDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Liste_ve_sayac_sorgulari_SQLe_cevrilir()
    {
        var s = new Scenario();
        await using (var seed = NewSqlDb()) await s.SeedAsync(seed);
        await using var memory = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"bank-transfers-sql-{Guid.NewGuid():N}").Options);
        await s.SeedAsync(memory);

        await using var sql = NewSqlDb();
        var fromSql = await s.RunAsync(sql);
        var fromMemory = await s.RunAsync(memory);

        s.AssertExpected(fromSql);
        fromMemory.Should().BeEquivalentTo(fromSql, o => o.WithStrictOrdering());
    }

    private LicenseDbContext NewSqlDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr).Options);

    /// <summary>Okumaların sonucu: panel lisansı, iki rolün sayacı, iki lisansın <c>sales/state</c> sayacı, sayfalar ve yazılan
    /// okuma denetimleri (durum, aktör, listelenen Id'ler; an hariç).</summary>
    private sealed record Results(
        Guid? BankLicense,
        BankCountDto OwnerCount,
        BankCountDto StaffCount,
        BankCountDto? BanklessLicenseCount,
        BankCountDto? OwnLicenseCount,
        IReadOnlyList<BankTransferPage> Awaiting,
        BankTransferPage Unmatched,
        IReadOnlyList<BankTransferPage> Dismissed,
        IReadOnlyList<BankTransferPage> OwnerApproved,
        BankTransferPage StaffApproved,
        IReadOnlyList<ViewedEvent> Viewed);

    private sealed record ViewedEvent(string? ReasonCode, BankDecisionActorKind Actor, Guid? OperatorId, BankDecisionSurface Surface,
        IReadOnlyList<Guid> TxIds);

    /// <summary>
    /// Kiracının üç lisansı: bankasız en eski, banka lisansı (enabled; panel lisansı), daha yeni <c>Since</c>'li. Banka lisansında
    /// A (kullanıcı adı, istek kaydı) ve B (IBAN bağı); üç soru (öneri A'lı, önerisiz çelişki, açıklaması silinmiş; ikisi eşit
    /// anlı), "Hayır" denmiş bir eşleşmeyen, iki kapatılan, dört dekonta bağlı kapanmış (−47 sa, −49 sa, −29 gün, −31 gün), iki
    /// takılı hareket (satırsız ve <c>None</c>), dekontlar ve iki bekleyen kargo adımı. <see cref="SeedAsync"/> her çağrıda yeni
    /// varlıklar kurar.
    /// </summary>
    private sealed class Scenario
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _bankless = Guid.NewGuid();
        private readonly Guid _license = Guid.NewGuid();
        private readonly Guid _newer = Guid.NewGuid();
        private readonly Guid _operator = Guid.NewGuid();
        private readonly Guid _a = Guid.NewGuid();
        private readonly Guid _b = Guid.NewGuid();
        private readonly string _usernameA = $"alici_{Letters(10)}";
        private readonly string _usernameB = $"alici_{Letters(10)}";
        private readonly string _hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        private readonly Guid _stream = Guid.NewGuid();
        private readonly Guid _order = Guid.NewGuid();
        private readonly Guid _record = Guid.NewGuid();
        private readonly Guid _proposed = Guid.NewGuid();
        private readonly Guid _conflict;
        private readonly Guid _purged;
        private readonly Guid _declined = Guid.NewGuid();
        private readonly Guid _ownTransfer = Guid.NewGuid();
        private readonly Guid _otherDismissal = Guid.NewGuid();
        private readonly Guid _h47 = Guid.NewGuid();
        private readonly Guid _h49 = Guid.NewGuid();
        private readonly Guid _d29 = Guid.NewGuid();
        private readonly Guid _d31 = Guid.NewGuid();
        private readonly Guid _unrowed = Guid.NewGuid();
        private readonly Guid _shadow = Guid.NewGuid();
        private readonly Guid _othersApproved = Guid.NewGuid();
        private readonly Guid _aPending = Guid.NewGuid();
        private readonly Guid _bPending = Guid.NewGuid();
        private readonly Guid _unknownForConflict = Guid.NewGuid();
        private readonly Guid _bForDeclined = Guid.NewGuid();
        private readonly Guid _unknownForDeclined = Guid.NewGuid();
        private readonly Guid _stepPayment = Guid.NewGuid();
        private readonly string _iban = BankHasherTests.TestIban();

        public Scenario()
        {
            // Eşit anlı iki sorunun Id'leri iki sağlayıcının sırasında da aynı sırada.
            Guid first, second;
            do
            {
                first = Guid.NewGuid();
                second = Guid.NewGuid();
            } while (first.CompareTo(second) >= 0 || new SqlGuid(first).CompareTo(new SqlGuid(second)) >= 0);
            (_conflict, _purged) = (first, second);
        }

        private DateTimeOffset ProposedAt => _now.AddHours(-5);
        private DateTimeOffset TieAt => _now.AddHours(-3);
        private DateTimeOffset DeclinedAt => _now.AddHours(-2);
        private DateTimeOffset LastSync => _now.AddMinutes(-20);

        private static string Letters(int length) =>
            new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

        public async Task SeedAsync(LicenseDbContext db)
        {
            db.Customers.Add(new Customer { Id = _tenant, Email = $"t-{_tenant:N}@example.invalid", CreatedAt = _now });
            AddLicense(db, _bankless, _now.AddDays(-300), flag: false, since: null);
            AddLicense(db, _license, _now.AddDays(-200), flag: true, since: _now.AddDays(-3));
            AddLicense(db, _newer, _now.AddDays(-100), flag: true, since: _now.AddDays(-3));
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = _license, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, LastPolledAt = _now.AddMinutes(-10), CreatedAt = _now, UpdatedAt = _now,
            });
            AddAccount(db, 1, active: true, LastSync);
            AddAccount(db, 2, active: true, _now.AddMinutes(-5));
            AddAccount(db, 3, active: false, _now.AddDays(-5));
            AddCustomer(db, _a, _usernameA, "instagram");
            AddCustomer(db, _b, _usernameB, "tiktok");
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = _license, WpfCustomerId = _b, IbanHash = _hash, IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.ManualMatch, CreatedAt = _now.AddDays(-1), LastConfirmedAt = _now.AddDays(-1),
            });
            AddLease(db);

            // Sorular: öneri A'lı (açıklamada IBAN, maskeli döner), önerisiz çelişki ve açıklaması silinmiş (eşit anlı).
            AddTransfer(db, _proposed, ProposedAt, 150m, PaymentMatchDecision.Awaiting, $"HAVALE {_usernameA} {_iban}",
                m =>
                {
                    m.ProposedWpfCustomerId = _a;
                    m.Status = PaymentMatchStatus.Proposed;
                    m.Layer = PaymentMatchLayer.UsernameInDescription;
                    m.AskReasons = "UsernameOnly,AmountMismatch,ReceiptOtherCustomer";
                },
                t => t.CounterpartyIbanMasked = BankHasher.MaskIban(_iban));
            AddEvaluation(db, _proposed, BankDecisionActions.Evaluated, _now.AddHours(-4.9), _a, requested: 250m, receipt: null);
            AddEvaluation(db, _proposed, BankDecisionActions.Reevaluated, _now.AddHours(-4.8), _a, requested: 300m,
                receipt: _othersApproved);
            AddTransfer(db, _conflict, TieAt, 300m, PaymentMatchDecision.Awaiting, $"HAVALE {_usernameA}",
                m => m.AskReasons = nameof(BankAskReason.IbanOtherCustomer),
                t =>
                {
                    t.CounterpartyIbanHash = _hash;
                    t.CounterpartyIbanHashValid = true;
                });
            AddTransfer(db, _purged, TieAt, 320m, PaymentMatchDecision.Awaiting, null, null,
                t => t.DescriptionPurgedAt = _now.AddHours(-1));

            // "Hayır" denmiş eşleşmeyen: olayın dekontu B'nin bekleyen dekontu.
            AddTransfer(db, _declined, DeclinedAt, 250m, PaymentMatchDecision.Unmatched, $"HAVALE {_usernameA}",
                m => m.DecisionRevision = 2);
            AddEvaluation(db, _declined, BankDecisionActions.Evaluated, _now.AddHours(-1.9), _a, requested: null,
                receipt: _bForDeclined);
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = _license, CreatedAt = _now.AddHours(-1.5), TxId = _declined,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel, Action = BankDecisionActions.Declined,
                RuleVersion = BankAutoApproveRule.Version, WpfCustomerId = _a,
            });

            AddTransfer(db, _ownTransfer, _now.AddHours(-1), 90m, PaymentMatchDecision.Dismissed, "KENDI HESABIM",
                m => m.DismissReason = BankDismissReason.OwnTransfer);
            AddTransfer(db, _otherDismissal, _now.AddHours(-6), 80m, PaymentMatchDecision.Dismissed, "PAZARYERI",
                m =>
                {
                    m.DismissReason = BankDismissReason.Other;
                    m.DismissNote = $"not {Letters(5)}";
                });
            foreach (var (id, hours) in new[] { (_h47, 47d), (_h49, 49d), (_d29, 29d * 24), (_d31, 31d * 24) })
                AddTransfer(db, id, _now.AddHours(-hours - 1), 110m, PaymentMatchDecision.ClosedByReceipt, "DEKONTLU",
                    m =>
                    {
                        m.DecidedAt = _now.AddHours(-hours);
                        m.Status = PaymentMatchStatus.ConfirmedByHuman;
                    });

            // Takılı iki hareket: satırsız ve None satırlı (FetchGrace'ten eski).
            AddTx(db, _unrowed, _now.AddMinutes(-40), 70m, "EFT", fetchedAt: _now.AddMinutes(-30));
            AddTransfer(db, _shadow, _now.AddHours(-1), 60m, PaymentMatchDecision.None, "EFT", null,
                t => t.FetchedAt = _now.AddMinutes(-50));

            // Dekontlar: öneri sorusunun tutarında B'nin onaylı (olayın), A'nın ve B'nin bekleyen dekontu; çelişkinin tutarında
            // müşterisi bilinmeyen; "Hayır"ın tutarında B'nin bekleyen (olayın) ve müşterisi bilinmeyen.
            AddPayment(db, _othersApproved, _b, 150m, ProposedAt.AddMinutes(-30), PaymentStatus.Approved);
            AddPayment(db, _aPending, _a, 150m, ProposedAt.AddMinutes(30), PaymentStatus.Pending);
            AddPayment(db, _bPending, _b, 150m, ProposedAt.AddMinutes(40), PaymentStatus.Pending);
            AddPayment(db, _unknownForConflict, null, 300m, TieAt.AddMinutes(10), PaymentStatus.Pending);
            AddPayment(db, _bForDeclined, _b, 250m, DeclinedAt.AddMinutes(-20), PaymentStatus.Pending);
            AddPayment(db, _unknownForDeclined, null, 250m, DeclinedAt.AddMinutes(20), PaymentStatus.Pending);

            AddPayment(db, _stepPayment, null, 500m, _now.AddDays(-10), PaymentStatus.Approved);
            AddStep(db, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged);
            AddStep(db, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.RetryExhausted);
            AddStep(db, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive);
            AddStep(db, PaymentShipmentStepState.Closed, PaymentShipmentStepReason.ModeOff);
            await db.SaveChangesAsync();
        }

        public async Task<Results> RunAsync(LicenseDbContext db)
        {
            var bank = Options.Create(new BankOptions { HashKey = $"k-{Guid.NewGuid():N}{Guid.NewGuid():N}" });
            var ids = new CustomerIdResolver(db);
            var traces = new BankPaymentTraces(db);
            var reader = new BankTransferReader(db, new PaymentMatcher(db, bank, NullLogger<PaymentMatcher>.Instance), traces,
                new PaymentExpectationReader(db, new PaymentPersonResolver(db, ids), ids, traces, bank), bank);
            var ct = CancellationToken.None;
            (await BankQuestionGate.ReadAsync(db, _license, bank.Value, ct)).State
                .Should().Be(BankQuestionState.Enabled, "ön koşul");
            var owner = new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
            var staff = new BankActor(BankDecisionActorKind.Staff, _operator, BankDecisionSurface.Panel);

            async Task<IReadOnlyList<BankTransferPage>> PagesAsync(string state, int take, BankActor actor)
            {
                var pages = new List<BankTransferPage> { await reader.ListAsync(_license, state, null, take, actor, ct) };
                while (pages[^1].NextCursor is { } cursor)
                    pages.Add(await reader.ListAsync(_license, state, cursor, take, actor, ct));
                return pages;
            }

            var results = new Results(
                await reader.BankLicenseAsync(_tenant, ct),
                await reader.CountAsync(_license, staff: false, _now, ct),
                await reader.CountAsync(_license, staff: true, _now, ct),
                await reader.LicenseCountAsync(_bankless, _now, ct),
                await reader.LicenseCountAsync(_license, _now, ct),
                await PagesAsync("awaiting", 2, owner),
                await reader.ListAsync(_license, "unmatched", null, 50, owner, ct),
                await PagesAsync("dismissed", 1, owner),
                await PagesAsync("approved", 2, owner),
                await reader.ListAsync(_license, "approved", null, 50, staff, ct),
                []);
            var viewed = (await db.BankDecisionEvents.AsNoTracking()
                    .Where(e => e.LicenseId == _license && e.Action == BankDecisionActions.ListViewed)
                    .ToListAsync())
                .OrderBy(e => e.CreatedAt)
                .Select(e => new ViewedEvent(e.ReasonCode, e.ActorKind, e.OperatorId, e.Surface,
                    JsonDocument.Parse(e.DetailsJson!).RootElement.GetProperty("txIds").EnumerateArray()
                        .Select(x => x.GetGuid()).ToList()))
                .ToList();
            return results with { Viewed = viewed };
        }

        public void AssertExpected(Results r)
        {
            var expectedCount = new BankCountDto(Enabled: true, Stopped: false, Revertable: true, Awaiting: 3, Unmatched: 1,
                LastBankDataAt: LastSync, StuckCount: 2, ShippingPending: 2, FeedStale: true);
            r.BankLicense.Should().Be(_license, "kiracının bağlantılı ya da Since'li en eski lisansı");
            r.OwnerCount.Should().Be(expectedCount);
            r.StaffCount.Should().Be(expectedCount, "−47 saatlik kapanış personelin penceresinde");
            r.BanklessLicenseCount.Should().BeNull("bağlantısız ve Since'siz lisans");
            r.OwnLicenseCount.Should().Be(expectedCount);

            r.Awaiting.Select(p => p.Items.Select(i => i.Id)).Should().BeEquivalentTo(
                new[] { new[] { _proposed, _conflict }, new[] { _purged } }, o => o.WithStrictOrdering());
            r.Awaiting[0].NextCursor.Should().Be(TickCursor.Encode(TieAt, _conflict));
            r.Awaiting[1].NextCursor.Should().BeNull();
            var refA = new BankCustomerRef(_a.ToString("N"), _usernameA, "instagram");
            var refB = new BankCustomerRef(_b.ToString("N"), _usernameB, "tiktok");

            var proposed = r.Awaiting[0].Items[0];
            proposed.Description.Should().Be(BankDescriptionMasker.Mask($"HAVALE {_usernameA} {_iban}")).And.NotContain(_iban);
            proposed.IbanMasked.Should().Be(BankHasher.MaskIban(_iban));
            proposed.Proposal.Should().Be(refA);
            proposed.Layer.Should().Be("usernameindescription");
            proposed.Candidates.Should().BeEmpty();
            proposed.AskReasons.Should().Equal(
                new BankAskReasonDto("usernameonly", BankAskReasonTexts.Text(BankAskReason.UsernameOnly, null, 0m, null)),
                new BankAskReasonDto("amountmismatch", "İstenen 300,00 ₺, gelen 150,00 ₺"),
                new BankAskReasonDto("receiptothercustomer", $"{_usernameB} adlı müşterinin dekontuyla aynı tutar"));
            proposed.Requests!.Rows.Select(x => (x.RecordId, x.Remaining)).Should().Equal((_record, (decimal?)300m));
            proposed.Requests.Receipts.Select(x => (x.PaymentId, x.Status, x.Customer)).Should().Equal(
                (_othersApproved, "approved", refB), (_aPending, "pending", refA));

            var conflict = r.Awaiting[0].Items[1];
            conflict.Proposal.Should().BeNull();
            conflict.Candidates.Should().Equal(refA, refB);
            conflict.Requests!.Rows.Should().BeEmpty();
            conflict.Requests.Receipts.Select(x => (x.PaymentId, x.Customer))
                .Should().Equal((_unknownForConflict, (BankCustomerRef?)null));

            var purged = r.Awaiting[1].Items[0];
            (purged.Description, purged.DescriptionPurged).Should().Be(((string?)null, true));

            var declined = r.Unmatched.Items.Should().ContainSingle().Subject;
            (declined.Id, declined.DecisionRevision).Should().Be((_declined, 2));
            declined.Candidates.Should().BeEmpty();
            declined.Requests!.Rows.Should().BeEmpty();
            declined.Requests.Receipts.Select(x => (x.PaymentId, x.Customer)).Should().Equal(
                (_bForDeclined, (BankCustomerRef?)refB), (_unknownForDeclined, null));

            r.Dismissed.Select(p => p.Items.Select(i => (i.Id, i.DismissReason))).Should().BeEquivalentTo(
                new[] { new[] { (_ownTransfer, (string?)"own-transfer") }, new[] { (_otherDismissal, (string?)"other") } },
                o => o.WithStrictOrdering());
            r.OwnerApproved.Select(p => p.Items.Select(i => i.Id)).Should().BeEquivalentTo(
                new[] { new[] { _h47, _h49 }, new[] { _d29 } }, o => o.WithStrictOrdering());
            r.StaffApproved.Items.Select(i => i.Id).Should().Equal(_h47);

            r.Viewed.Select(e => (e.ReasonCode, e.Actor, e.OperatorId)).Should().Equal(
                ("awaiting", BankDecisionActorKind.Owner, (Guid?)null), ("awaiting", BankDecisionActorKind.Owner, null),
                ("unmatched", BankDecisionActorKind.Owner, null), ("dismissed", BankDecisionActorKind.Owner, null),
                ("dismissed", BankDecisionActorKind.Owner, null), ("approved", BankDecisionActorKind.Owner, null),
                ("approved", BankDecisionActorKind.Owner, null), ("approved", BankDecisionActorKind.Staff, _operator));
            r.Viewed[0].TxIds.Should().Equal(_proposed, _conflict);
            r.Viewed[7].TxIds.Should().Equal(_h47);
        }

        private void AddLicense(LicenseDbContext db, Guid id, DateTimeOffset issuedAt, bool flag, DateTimeOffset? since) =>
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = _tenant, LicenseKey = $"bt-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = issuedAt, ExpiresAt = _now.AddDays(30), BankQuestionsEnabled = flag, BankQuestionsSince = since,
            });

        private void AddAccount(LicenseDbContext db, long obifinAccountId, bool active, DateTimeOffset? lastBankSyncAt) =>
            db.BankAccounts.Add(new BankAccount
            {
                Id = Guid.NewGuid(), LicenseId = _license, ObifinAccountId = obifinAccountId, BankaKodu = "qnb", IbanMasked = "TR..",
                Active = active, LastBankSyncAt = lastBankSyncAt, RefreshedAt = _now,
            });

        private void AddCustomer(LicenseDbContext db, Guid id, string username, string platform) =>
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = _license, Platform = platform, Username = username, UpdatedAt = _now,
            });

        /// <summary>A'nın teslim edilmiş kirası: tek sipariş 300, değişmemiş küme.</summary>
        private void AddLease(LicenseDbContext db)
        {
            var at = _now.AddHours(-8);
            var scope = $"{PaymentRequestRules.SessionScopePrefix}{_stream:N}";
            var hex = _a.ToString("N");
            var personKey = PaymentPersonKey.ForCanonical(_a, null);
            db.StreamSessions.Add(new StreamSession { Id = _stream, LicenseId = _license, StartedAt = at.AddHours(-1), UpdatedAt = at });
            db.Orders.Add(new Order
            {
                Id = _order, LicenseId = _license, SessionId = _stream, CustomerId = hex, Platform = "instagram",
                Username = $"u_{_order:N}", Price = 300m, AddedAt = at.AddMinutes(-30), PrintedAt = at.AddMinutes(-30),
                UpdatedAt = at.AddMinutes(-30),
            });
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = _record, LicenseId = _license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(_record.ToByteArray()), StartedAt = at,
                Version = 1, ProductTotal = 300m, TotalBeforeBalance = 300m, NetAmount = 300m, AppliedAmount = 0m,
                FullyFromBalance = false, RecipientPaysAtRequest = false,
                LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration, FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = _license, WpfCustomerId = hex, ScopeKey = scope }],
                RecordOrders = [new PaymentRequestRecordOrder { LicenseId = _license, OrderId = _order, PriceAtRequest = 300m }],
            });
        }

        private void AddTx(LicenseDbContext db, Guid id, DateTimeOffset occurredAt, decimal amount, string? description,
            DateTimeOffset? fetchedAt = null, Action<BankTransaction>? shape = null)
        {
            var tx = new BankTransaction
            {
                Id = id, LicenseId = _license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
                OccurredAt = occurredAt, Description = description, TransactionCode = "FT", FetchedAt = fetchedAt ?? occurredAt,
                CounterpartyName = $"Gonderen {Letters(6)}", RawJson = $"{{\"r\":\"{Letters(8)}\"}}",
            };
            shape?.Invoke(tx);
            db.BankTransactions.Add(tx);
        }

        private void AddTransfer(LicenseDbContext db, Guid id, DateTimeOffset occurredAt, decimal amount,
            PaymentMatchDecision decision, string? description, Action<PaymentMatch>? row = null,
            Action<BankTransaction>? tx = null)
        {
            AddTx(db, id, occurredAt, amount, description, shape: tx);
            var match = new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = _license, BankTransactionId = id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Decision = decision, DecisionRevision = decision == PaymentMatchDecision.None ? 0 : 1,
                MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = occurredAt, UpdatedAt = occurredAt,
            };
            row?.Invoke(match);
            db.PaymentMatches.Add(match);
        }

        /// <summary>Değerlendirme olayı, servisin <c>DetailsJson</c> biçimiyle (boş alanlar açık null).</summary>
        private void AddEvaluation(LicenseDbContext db, Guid txId, string action, DateTimeOffset at, Guid proposal,
            decimal? requested, Guid? receipt) =>
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = _license, CreatedAt = at, TxId = txId, ActorKind = BankDecisionActorKind.System,
                Surface = BankDecisionSurface.Sink, Action = action, RuleVersion = BankAutoApproveRule.Version,
                WpfCustomerId = proposal,
                DetailsJson = JsonSerializer.Serialize(
                    new { expectations = Array.Empty<object>(), requested, receiptPaymentId = receipt, gapId = (Guid?)null },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            });

        private void AddPayment(LicenseDbContext db, Guid id, Guid? customer, decimal amount, DateTimeOffset paidAt,
            PaymentStatus status) =>
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = _license, WpfCustomerId = customer, PayerName = "", Amount = amount, PaidAt = paidAt,
                ReferansNo = $"r-{id:N}", Status = status, ApprovedAt = status == PaymentStatus.Approved ? paidAt : null,
                CreatedAt = paidAt, UpdatedAt = paidAt,
            });

        private void AddStep(LicenseDbContext db, PaymentShipmentStepState state, PaymentShipmentStepReason reason) =>
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = Guid.NewGuid(), PaymentId = _stepPayment, LicenseId = _license, CustomerKey = Guid.NewGuid().ToString("N"),
                State = state, Reason = reason, CreatedAt = _now, StateChangedAt = _now,
            });
    }
}
