using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>IBAN ile banka veri talebi gerçek SQL Server'da (göçlerle kurulmuş şema, CHECK kısıtı): özet kısıttan geçer, silmenin
/// sorguları (özetli hareketler, eşleşmeler, kopyalar dahil elle eşleme denetimi) çevrilir, imha kayıtları silmeyle aynı işlemde
/// yazılır. <c>ClosedAt</c> jetonu UPDATE ... WHERE ClosedAt IS NULL'a çevrilir: aynı anda ikinci silme işlemiyle birlikte geri
/// alınır, ikinci bir imha kaydı kümesi kalmaz.</summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankSubjectRequestRelationalTests : IAsyncLifetime
{
    private sealed class HookedFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public SaveHookInterceptor Hook { get; } = new();
        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }

    private readonly SqlServerContainerFixture _sql;
    private HookedFactory _factory = null!;
    private string _connStr = null!;
    public BankSubjectRequestRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        _factory = new HookedFactory(_connStr);
        _ = _factory.Services; // göçleri şimdi kur
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static AuditLogEntry ManualMatchAudit(Guid txId, Guid wpfCustomerId) => new()
    {
        Id = Guid.NewGuid(), EventType = AuditEvents.BankMatchManual, TargetType = AuditTargets.BankTransaction,
        TargetId = txId.ToString(), Details = BankSubjectScrub.ManualMatchAuditDetails(wpfCustomerId), OccurredAt = DateTimeOffset.UtcNow,
        AdminId = Guid.NewGuid(), AdminUsername = "admin",
    };

    [Fact]
    public async Task Silme_gercek_SQL_Serverda_cevrilir_ayni_anda_ikinci_silme_geri_alinir_tek_kayit_kumesi_kalir()
    {
        var iban = BankHasherTests.TestIban();
        var subject = Guid.NewGuid(); var copy = Guid.NewGuid(); var other = Guid.NewGuid();
        Guid lic, decidedTx, evidenceTx, otherTx;
        AuditLogEntry ofSubject, ofCopy, ofOther;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<BankHasher>();
            var now = DateTimeOffset.UtcNow;
            var customer = new Customer { Id = Guid.NewGuid(), Email = $"bs-{Guid.NewGuid():N}@example.test", Name = "Bs",
                PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now };
            lic = Guid.NewGuid();
            db.Customers.Add(customer);
            db.Licenses.Add(new License { Id = lic, CustomerId = customer.Id, LicenseKey = "bs-" + Guid.NewGuid().ToString("N")[..12],
                SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddYears(1) });
            db.WpfCustomerProjections.Add(new WpfCustomerProjection { Id = copy, LicenseId = lic, Platform = "instagram",
                Username = "ornek_m", MergedIntoId = subject, UpdatedAt = now.AddDays(-5) });
            BankTransaction Tx(int obifinId, string ibanOf) => new()
            {
                Id = Guid.NewGuid(), LicenseId = lic, ObifinId = obifinId, ObifinAccountId = 6, BankaKodu = "qnb",
                Direction = BankTransactionDirection.Incoming, Amount = 125.5m, Currency = "TL", OccurredAt = now.AddDays(-3),
                FetchedAt = now.AddDays(-3), Description = "HAVALE ornek", CounterpartyName = "Ad Soyad", RawJson = "{}",
                CounterpartyIbanHash = hasher.HashIban(ibanOf), CounterpartyIbanMasked = BankHasher.MaskIban(ibanOf),
                CounterpartyIbanHashValid = true,
            };
            var decided = Tx(1, iban); var evidence = Tx(2, iban); var unrelated = Tx(3, BankHasherTests.TestIban());
            (decidedTx, evidenceTx, otherTx) = (decided.Id, evidence.Id, unrelated.Id);
            db.BankTransactions.AddRange(decided, evidence, unrelated);
            db.PaymentMatches.AddRange(
                new PaymentMatch { Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = decided.Id, ActualWpfCustomerId = subject,
                    Status = PaymentMatchStatus.ManualOnly, DecidedAt = now.AddDays(-2), IbanConfirmedAt = decided.OccurredAt,
                    Evidence = "iban-memory", CreatedAt = now, UpdatedAt = now },
                new PaymentMatch { Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = evidence.Id, ActualWpfCustomerId = other,
                    Status = PaymentMatchStatus.ManualOnly, DecidedAt = now.AddDays(-2), Evidence = "name-amount", CreatedAt = now,
                    UpdatedAt = now });
            db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = subject,
                IbanHash = hasher.HashIban(iban)!, IbanMasked = BankHasher.MaskIban(iban), LearnedFrom = IbanMemorySource.ManualMatch,
                SourceBankTransactionId = decided.Id, CreatedAt = now, LastConfirmedAt = decided.OccurredAt });
            ofSubject = ManualMatchAudit(decided.Id, subject);
            ofCopy = ManualMatchAudit(decided.Id, copy);
            ofOther = ManualMatchAudit(evidence.Id, other);
            db.AuditLogs.AddRange(ofSubject, ofCopy, ofOther);
            await db.SaveChangesAsync();
        }
        Guid requestId;
        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>();
            // Özet DB'nin CHECK kısıtından (64 küçük harf hex) geçer; IBAN boşluklu yazılabilir.
            var spaced = string.Join(" ", Enumerable.Range(0, (iban.Length + 3) / 4).Select(i => iban.Substring(i * 4, Math.Min(4, iban.Length - i * 4))));
            var request = await service.CreateAsync(scope.ServiceProvider.GetRequiredService<BankHasher>(), lic, spaced,
                BankSubjectRequestKind.Erasure, new DateOnly(2026, 10, 19), "yonetici-1", CancellationToken.None);
            await service.VerifyAsync(request.Id, BankSubjectVerification.RegisteredContactAndBankDocument, "yonetici-1",
                CancellationToken.None);
            requestId = request.Id;
        }
        _factory.Hook.BeforeSave = async () =>
        {
            _factory.Hook.BeforeSave = null;   // öbür yöneticinin silmesi önce iner
            using var scope = _factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>()
                .EraseAsync(requestId, "yonetici-2", CancellationToken.None);
        };

        try
        {
            using var scope = _factory.Services.CreateScope();
            var act = () => scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>()
                .EraseAsync(requestId, "yonetici-1", CancellationToken.None);
            await act.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.ClosedMessage);
        }
        finally
        {
            _factory.Hook.Reset();
        }

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var closed = await vdb.BankSubjectRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        (closed.ClosedBy, closed.Resolution, closed.IbanHash).Should().Be(("yonetici-2", BankSubjectResolution.Erased, (string?)null));
        (await vdb.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == requestId)
                .Select(x => new { x.Target, x.Action, x.RowCount, x.Actor, x.Trigger, x.LicenseId }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new { Target = BankSubjectScrub.IbanMemoryTarget, Action = DataDestruction.Actions.Deleted, RowCount = 1 },
                new { Target = BankSubjectScrub.TransactionTextTarget, Action = DataDestruction.Actions.Nulled, RowCount = 2 },
                new { Target = BankSubjectScrub.LinkedMatchTarget, Action = DataDestruction.Actions.Nulled, RowCount = 1 },
                new { Target = BankSubjectScrub.MatchEvidenceTarget, Action = DataDestruction.Actions.Nulled, RowCount = 1 },
                new { Target = BankSubjectScrub.ManualMatchAuditTarget, Action = DataDestruction.Actions.Nulled, RowCount = 2 },
                new { Target = BankSubjectRequestService.IbanHashTarget, Action = DataDestruction.Actions.Nulled, RowCount = 1 },
            }.Select(e => new { e.Target, e.Action, e.RowCount, Actor = "yonetici-2", Trigger = DataDestruction.Triggers.SubjectRequest,
                LicenseId = (Guid?)lic }), "ikinci silmenin kayıtları işlemle birlikte geri alındı");
        var matches = await vdb.PaymentMatches.AsNoTracking().Where(m => m.LicenseId == lic).ToDictionaryAsync(m => m.BankTransactionId);
        matches[decidedTx].Should().Match<PaymentMatch>(m => m.ActualWpfCustomerId == null && m.IbanConfirmedAt == null
            && m.Evidence == null && m.DecidedAt != null);
        matches[evidenceTx].Should().Match<PaymentMatch>(m => m.ActualWpfCustomerId == other && m.Evidence == null);
        (await vdb.CustomerIbanMemories.CountAsync(m => m.LicenseId == lic)).Should().Be(0);
        var texts = await vdb.BankTransactions.AsNoTracking().Where(t => t.LicenseId == lic)
            .ToDictionaryAsync(t => t.Id, t => t.Description);
        (texts[decidedTx], texts[evidenceTx], texts[otherTx]).Should().Be(((string?)null, (string?)null, "HAVALE ornek"));
        var audits = await vdb.AuditLogs.AsNoTracking()
            .Where(a => a.Id == ofSubject.Id || a.Id == ofCopy.Id || a.Id == ofOther.Id).ToDictionaryAsync(a => a.Id, a => a.Details);
        (audits[ofSubject.Id], audits[ofCopy.Id], audits[ofOther.Id]).Should().Be(((string?)null, (string?)null, ofOther.Details));
    }

    [Fact]
    public async Task IBAN_talebi_karar_katmanindaki_soruyu_birakir_oneriyi_bosaltir()
    {
        // Madde 11 gerçek SQL Server'da (göçlerle kurulmuş şema; karar ve nedenler metin sütunu): talebin silmesi yayıncının önündeki
        // sorudaki IBAN'dan türeyen öneriyi boşaltır, soru kalır. Öneri bağın kişisinin öbür satırına (aynı grup), IBAN destekli;
        // havale 4 günlük. Nedenler önerisiz alt kümeye iner (yaş kalır), revizyon bir artar, olay yazılmaz; satır imha kaydında bir
        // kez.
        var iban = BankHasherTests.TestIban();
        Guid lic, rowId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<BankHasher>();
            var now = DateTimeOffset.UtcNow;
            var customer = new Customer { Id = Guid.NewGuid(), Email = $"bs-{Guid.NewGuid():N}@example.test", Name = "Bs",
                PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now };
            lic = Guid.NewGuid();
            db.Customers.Add(customer);
            db.Licenses.Add(new License { Id = lic, CustomerId = customer.Id, LicenseKey = "bs-" + Guid.NewGuid().ToString("N")[..12],
                SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddYears(1) });
            var group = $"G-{Guid.NewGuid():N}";
            var ig = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "instagram",
                Username = "ornek_musteri34", GroupId = group, UpdatedAt = now.AddDays(-5) };
            var tt = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "tiktok",
                Username = "baska_hesap77", GroupId = group, UpdatedAt = now.AddDays(-5) };
            db.WpfCustomerProjections.AddRange(ig, tt);
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = lic, ObifinId = 1, ObifinAccountId = 6, BankaKodu = "qnb",
                Direction = BankTransactionDirection.Incoming, Amount = 125.5m, Currency = "TL", OccurredAt = now.AddDays(-4),
                FetchedAt = now.AddDays(-4), Description = "HAVALE ornek_musteri34", CounterpartyName = "Ad Soyad", RawJson = "{}",
                CounterpartyIbanHash = hasher.HashIban(iban), CounterpartyIbanMasked = BankHasher.MaskIban(iban),
                CounterpartyIbanHashValid = true,
            };
            db.BankTransactions.Add(tx);
            db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = tt.Id,
                IbanHash = hasher.HashIban(iban)!, IbanMasked = BankHasher.MaskIban(iban), LearnedFrom = IbanMemorySource.HumanApproval,
                CreatedAt = now.AddDays(-10) });
            var row = new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = tx.Id, ProposedWpfCustomerId = ig.Id,
                Layer = PaymentMatchLayer.UsernameInDescription, Confidence = PaymentMatcher.BothConfidence, SupportedByIbanMemory = true,
                Evidence = $"username={BankTextNormalizer.UsernameKey(ig.Username)};iban-memory", Status = PaymentMatchStatus.Proposed,
                MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
                AskReasons = BankAskReasons.Format([BankAskReason.IbanNotConfirmed, BankAskReason.TooOld]),
                DecidedVia = BankDecisionSurface.Sink, CreatedAt = now.AddDays(-4), UpdatedAt = now.AddDays(-4),
            };
            rowId = row.Id;
            db.PaymentMatches.Add(row);
            await db.SaveChangesAsync();
        }
        Guid requestId;
        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>();
            var request = await service.CreateAsync(scope.ServiceProvider.GetRequiredService<BankHasher>(), lic, iban,
                BankSubjectRequestKind.Erasure, new DateOnly(2026, 10, 19), "yonetici-1", CancellationToken.None);
            await service.VerifyAsync(request.Id, BankSubjectVerification.RegisteredContactAndBankDocument, "yonetici-1",
                CancellationToken.None);
            requestId = request.Id;
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>()
                .EraseAsync(requestId, "yonetici-1", CancellationToken.None);
            result.Matches.Should().Be(1);
        }

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var m = await vdb.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == rowId);
        (m.Decision, m.Status, m.ProposedWpfCustomerId, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            (PaymentMatchDecision.Awaiting, PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false,
                (string?)null), "soru kalır, silinen bağdan türeyen öneri gider");
        (m.AskReasons, m.DecisionRevision, m.MatcherVersion).Should().Be(
            (BankAskReasons.Format([BankAskReason.TooOld]), 2, (int?)PaymentMatcher.PersonLevelVersion),
            "öneriden doğan neden gider, yaş kalır; revizyon bir artar, sürüm kalır");
        (await vdb.BankDecisionEvents.AsNoTracking().AnyAsync(e => e.LicenseId == lic)).Should().BeFalse("olay yazılmaz");
        (await vdb.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == requestId)
                .ToDictionaryAsync(x => x.Target, x => x.RowCount))
            .Should().BeEquivalentTo(new Dictionary<string, int>
            {
                [BankSubjectScrub.IbanMemoryTarget] = 1, [BankSubjectScrub.TransactionTextTarget] = 1,
                [BankSubjectScrub.LinkedMatchTarget] = 1, [BankSubjectRequestService.IbanHashTarget] = 1,
            }, "önerisi boşalan satır kimlik ve kanıt kaydında, bir kez sayılır");
    }

    [Fact]
    public async Task Onerisiz_soru_kurali_SQL_Serverda_ve_yeniden_denemede_ayni()
    {
        // S4 planı Karar 6, gerçek SQL Server'da (RCSI açık), iki kol. (a) Önerisiz soru (PR #577 "Devredilenler"): izi yalnız
        // kanıtta ("iban-memory-shared:2" → IbanShared); kanıt kuralı kanıtı önce boşaltır, öneri kuralının tetiği okunan izdir.
        // (b) Önerisi bağın müşterisi olan soru: kimlik kuralı ve öneri kuralı aynı satıra dokunur. İlk kayıt eşzamanlı bir yazıyla
        // (eşleşme jetonu) düşer, talep bir kez baştan yeniden denenir: satırlar taze okunur, revizyonun özgün değeri tazelenir. Sonuç
        // ilk koşununkiyle aynıdır: nedenler bir kez iner (kanıttan ve öneriden doğan gider, yaş kalır), revizyon bir kez +1, öneri ve
        // kanıt boş; imha kayıtları bir küme.
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");
        var iban = BankHasherTests.TestIban();
        Guid lic, sharedId, proposedId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<BankHasher>();
            var now = DateTimeOffset.UtcNow;
            var customer = new Customer { Id = Guid.NewGuid(), Email = $"bs-{Guid.NewGuid():N}@example.test", Name = "Bs",
                PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now };
            lic = Guid.NewGuid();
            db.Customers.Add(customer);
            db.Licenses.Add(new License { Id = lic, CustomerId = customer.Id, LicenseKey = "bs-" + Guid.NewGuid().ToString("N")[..12],
                SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddYears(1) });
            var bonded = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "tiktok",
                Username = $"u_{Guid.NewGuid():N}", UpdatedAt = now.AddDays(-5) };
            db.WpfCustomerProjections.Add(bonded);
            BankTransaction Tx(int obifinId) => new()
            {
                Id = Guid.NewGuid(), LicenseId = lic, ObifinId = obifinId, ObifinAccountId = 6, BankaKodu = "qnb",
                Direction = BankTransactionDirection.Incoming, Amount = 125.5m, Currency = "TL", OccurredAt = now.AddDays(-4),
                FetchedAt = now.AddDays(-4), Description = "EFT GELEN", CounterpartyName = "Ad Soyad", RawJson = "{}",
                CounterpartyIbanHash = hasher.HashIban(iban), CounterpartyIbanMasked = BankHasher.MaskIban(iban),
                CounterpartyIbanHashValid = true,
            };
            var sharedTx = Tx(1); var proposedTx = Tx(2);
            db.BankTransactions.AddRange(sharedTx, proposedTx);
            db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = bonded.Id,
                IbanHash = hasher.HashIban(iban)!, IbanMasked = BankHasher.MaskIban(iban), LearnedFrom = IbanMemorySource.HumanApproval,
                CreatedAt = now.AddDays(-10) });
            var shared = new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = sharedTx.Id, Layer = PaymentMatchLayer.None, Confidence = 0m,
                Evidence = "iban-memory-shared:2", Status = PaymentMatchStatus.NoProposal, MatcherVersion = PaymentMatcher.PersonLevelVersion,
                Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
                AskReasons = BankAskReasons.Format([BankAskReason.IbanShared, BankAskReason.TooOld]),
                DecidedVia = BankDecisionSurface.Sink, CreatedAt = now.AddDays(-4), UpdatedAt = now.AddDays(-4),
            };
            var proposed = new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = proposedTx.Id, ProposedWpfCustomerId = bonded.Id,
                Layer = PaymentMatchLayer.IbanMemory, Confidence = PaymentMatcher.IbanConfidence, SupportedByIbanMemory = true,
                Evidence = "iban-memory", Status = PaymentMatchStatus.Proposed, MatcherVersion = PaymentMatcher.PersonLevelVersion,
                Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
                AskReasons = BankAskReasons.Format([BankAskReason.IbanNotConfirmed, BankAskReason.TooOld]),
                DecidedVia = BankDecisionSurface.Sink, CreatedAt = now.AddDays(-4), UpdatedAt = now.AddDays(-4),
            };
            (sharedId, proposedId) = (shared.Id, proposed.Id);
            db.PaymentMatches.AddRange(shared, proposed);
            await db.SaveChangesAsync();
        }
        Guid requestId;
        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>();
            var request = await service.CreateAsync(scope.ServiceProvider.GetRequiredService<BankHasher>(), lic, iban,
                BankSubjectRequestKind.Erasure, new DateOnly(2026, 10, 19), "yonetici-1", CancellationToken.None);
            await service.VerifyAsync(request.Id, BankSubjectVerification.RegisteredContactAndBankDocument, "yonetici-1",
                CancellationToken.None);
            requestId = request.Id;
        }
        // Talebin her kaydından önce: ilkinde eşzamanlı bir yazı (eşleşmenin jetonunu ilerletir), kayıt düşer; ikincisi yeniden
        // denemenin kaydıdır. Kancanın kendi kaydı sayılmaz (iç içe koşmaz).
        var saves = 0;
        _factory.Hook.BeforeSave = async () =>
        {
            if (++saves > 1) return;
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var row = await db.PaymentMatches.SingleAsync(x => x.Id == sharedId);
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        };

        try
        {
            using var scope = _factory.Services.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>()
                .EraseAsync(requestId, "yonetici-1", CancellationToken.None);
            result.Matches.Should().Be(2);
        }
        finally
        {
            _factory.Hook.Reset();
        }

        saves.Should().Be(2, "ön koşul: ilk kayıt jeton çakışmasıyla düştü, talep bir kez yeniden denendi");
        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var rows = await vdb.PaymentMatches.AsNoTracking().Where(x => x.LicenseId == lic).ToDictionaryAsync(x => x.Id);
        foreach (var id in new[] { sharedId, proposedId })
        {
            (rows[id].Decision, rows[id].ProposedWpfCustomerId, rows[id].SupportedByIbanMemory, rows[id].Evidence).Should().Be(
                (PaymentMatchDecision.Awaiting, (Guid?)null, false, (string?)null), "soru kalır, öneri ve kanıt gider");
            (rows[id].AskReasons, rows[id].DecisionRevision).Should().Be((BankAskReasons.Format([BankAskReason.TooOld]), 2),
                "nedenler bir kez iner (yaş kalır), revizyon bir kez artar: yeniden deneme ilk koşuyla aynı");
        }
        (await vdb.BankDecisionEvents.AsNoTracking().AnyAsync(e => e.LicenseId == lic)).Should().BeFalse("olay yazılmaz");
        (await vdb.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == requestId)
                .ToDictionaryAsync(x => x.Target, x => x.RowCount))
            .Should().BeEquivalentTo(new Dictionary<string, int>
            {
                [BankSubjectScrub.IbanMemoryTarget] = 1, [BankSubjectScrub.TransactionTextTarget] = 2,
                [BankSubjectScrub.LinkedMatchTarget] = 1, [BankSubjectScrub.MatchEvidenceTarget] = 1,
                [BankSubjectRequestService.IbanHashTarget] = 1,
            }, "tek kayıt kümesi; her satır bir kez sayılır");
    }
}
