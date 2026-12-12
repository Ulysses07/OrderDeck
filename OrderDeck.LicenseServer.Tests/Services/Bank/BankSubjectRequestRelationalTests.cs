using System.Data.Common;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Pages.Admin.BankaVeriTalepleri;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>IBAN ile banka veri talebi gerçek SQL Server'da (göçlerle kurulmuş şema, CHECK kısıtı): özet kısıttan geçer, silmenin
/// sorguları (özetli hareketler, eşleşmeler, kopyalar dahil elle eşleme denetimi) çevrilir, imha kayıtları silmeyle aynı işlemde
/// yazılır. <c>ClosedAt</c> jetonu UPDATE ... WHERE ClosedAt IS NULL'a çevrilir: aynı anda ikinci silme işlemiyle birlikte geri
/// alınır, ikinci bir imha kaydı kümesi kalmaz. Silme lisansın karar kilidini özel alır (S4 planı Görev 9, Karar 2): uçuştaki karar
/// yazımı biter ve silme onun satırını görür, kilit alınamazsa talep açık kalır.</summary>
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
        // Öbür yöneticinin silmesi ilkinin kaydından hemen önce başlar. İlki lisansın karar kilidini özel tutuyor (S4 planı Görev 9):
        // ikincisi kilitte bekler, ilki commit edince talebi kilitten önce okuduğu açık hâliyle kaydeder, ClosedAt jetonunda
        // (UPDATE ... WHERE ClosedAt IS NULL) düşer, işlemi geri alınır; baştan denemede talebi kapalı görür.
        Task? second = null;
        var waited = false;
        _factory.Hook.BeforeSave = async () =>
        {
            _factory.Hook.BeforeSave = null;
            second = Task.Run(async () =>
            {
                using var scope = _factory.Services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>()
                    .EraseAsync(requestId, "yonetici-2", CancellationToken.None);
            });
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        };

        try
        {
            using var scope = _factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>()
                .EraseAsync(requestId, "yonetici-1", CancellationToken.None);
        }
        finally
        {
            _factory.Hook.Reset();
        }
        var secondAct = () => second!.WaitAsync(WaitLimit);
        await secondAct.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.ClosedMessage);

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var closed = await vdb.BankSubjectRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        (closed.ClosedBy, closed.Resolution, closed.IbanHash).Should().Be(("yonetici-1", BankSubjectResolution.Erased, (string?)null));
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
            }.Select(e => new { e.Target, e.Action, e.RowCount, Actor = "yonetici-1", Trigger = DataDestruction.Triggers.SubjectRequest,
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
        waited.Should().BeTrue("ikinci silme ilkinin özel karar kilidinde bekledi");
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

    // ---- Karar kilidi (S4 planı Görev 9, Karar 2): talebin DB evresi açık işlemde, lisansın karar kilidi özel ----

    [Fact]
    public async Task Ucustaki_degerlendirme_bitmeden_IBAN_talebi_baslamaz_soru_onerisiz()
    {
        // Değerlendirme havaleyi bağın kişisine (C) IBAN hafızasıyla önerdi, satırı ve Evaluated olayını kaydetti; commit'ten önce
        // bekletiliyor (paylaşımlı karar kilidi tutuluyor). Talep özel kilitte bekler; değerlendirme commit edince satırı görür: soru
        // kalır, önerisiz sorulur, revizyon bir artar (Karar 6), bağ silinir, olayın kişi alanı boşalır (Karar 7). Kilitsiz talep
        // RCSI'da uçuştaki satırı görmeden biterdi: satır C'yi önerir kalırdı.
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var hash = NewIbanHash();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE", hash);
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(tx);
            db.CustomerIbanMemories.Add(Bond(s.LicenseId, s.CustomerId, hash));
            await db.SaveChangesAsync();
        }
        var requestId = await SeedRequestAsync(s.LicenseId, hash);
        var hold = new HoldBeforeCommit();
        var evaluation = Task.Run(async () =>
        {
            await using var evaluator = NewDb(hold);
            return await BankServiceGraph.Build(evaluator, _bank).Decisions.EvaluateAsync(tx, BankDecisionSurface.Sink,
                CancellationToken.None);
        });
        await using var requestDb = NewDb(interceptor: null);
        Task<BankSubjectRequestService.EraseResult>? erase = null;
        bool waited;
        try
        {
            if (await Task.WhenAny(hold.Held, evaluation).WaitAsync(WaitLimit) == evaluation) await evaluation;
            await hold.Held.WaitAsync(WaitLimit);
            erase = Task.Run(() => new BankSubjectRequestService(requestDb).EraseAsync(requestId, "yonetici-1", CancellationToken.None));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        var outcome = await evaluation.WaitAsync(WaitLimit);
        var result = await erase!.WaitAsync(WaitLimit);

        outcome.Should().Be(BankEvaluationOutcome.Awaiting, "değerlendirme soruyu C'ye önerili yazdı ve commit etti");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.ProposedWpfCustomerId, row.SupportedByIbanMemory, row.DecisionRevision).Should().Be(
            (PaymentMatchDecision.Awaiting, (Guid?)null, false, 2), "talep uçuştaki satırı gördü: soru önerisiz kalır, revizyon bir artar");
        var reasons = BankAskReasons.Parse(row.AskReasons);
        reasons.Should().NotContain(new[]
        {
            BankAskReason.IbanNotConfirmed, BankAskReason.IbanShared, BankAskReason.IbanOtherCustomer, BankAskReason.IbanDisputed,
        }, "IBAN kaynaklı neden kalmaz");
        reasons.Should().BeSubsetOf(new[] { BankAskReason.ReceiptOtherCustomer, BankAskReason.TooOld },
            "nedenler önerisiz alt kümeye iner (Karar 6)");
        result.Matches.Should().Be(1);
        await using (var verify = NewDb(interceptor: null))
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0);
        (await EventsAsync(s.LicenseId)).Should().ContainSingle(e => e.Action == BankDecisionActions.Evaluated)
            .Which.WpfCustomerId.Should().BeNull("olayın kişi alanı boşalır");
        waited.Should().BeTrue("talep uçuştaki değerlendirmenin paylaşımlı kilidinde bekledi");
    }

    [Fact]
    public async Task IBAN_talebi_ucustaki_Evet_bitince_yeni_bagi_ve_IBAN_durumunu_siler()
    {
        // Önerisiz soruya yayıncı "Evet" dedi ve C'yi seçti: banka satırını (Source = Bank), BankConfirm bağını, IBAN durumunu ve
        // Confirmed olayını kaydetti, commit'ten önce bekletiliyor. Talep özel kilitte bekler, "Evet" commit edince onları görür:
        // bağ ve IBAN durumu silinir, satırın kararının müşterisi boşalır, olayın kişi alanı boşalır; banka ödemesi ve müşterisi
        // kalır (Karar 12). Sonuç havale onayını ayrı sayar (Payments.Source sorgusu SQL Server'da). Kilitsiz talep uçuştaki yazımı
        // görmeden biterdi: bağ ve durum kalırdı.
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var hash = NewIbanHash();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE", hash);
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(AwaitingWithoutProposal(s.LicenseId, tx));
            await db.SaveChangesAsync();
        }
        var requestId = await SeedRequestAsync(s.LicenseId, hash);
        var hold = new HoldBeforeCommit();
        var confirm = Task.Run(async () =>
        {
            await using var confirming = NewDb(hold);
            return await ConfirmAsync(confirming, s, tx.Id);
        });
        await using var requestDb = NewDb(interceptor: null);
        Task<BankSubjectRequestService.EraseResult>? erase = null;
        bool waited;
        try
        {
            if (await Task.WhenAny(hold.Held, confirm).WaitAsync(WaitLimit) == confirm) await confirm;
            await hold.Held.WaitAsync(WaitLimit);
            erase = Task.Run(() => new BankSubjectRequestService(requestDb).EraseAsync(requestId, "yonetici-1", CancellationToken.None));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        var reply = await confirm.WaitAsync(WaitLimit);
        var result = await erase!.WaitAsync(WaitLimit);

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "uçuştaki Evet kararını commit etti");
        (result.IbanMemories, result.IbanStates, result.BankApprovals, result.LinkedReceipts).Should().Be((1, 1, 1, 0),
            "talep Evet'in bağını, IBAN durumunu ve banka satırını gördü");
        await using (var verify = NewDb(interceptor: null))
        {
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0, "bağ silinir");
            (await verify.BankIbanStates.AsNoTracking().CountAsync(x => x.LicenseId == s.LicenseId)).Should().Be(0,
                "IBAN durumu silinir");
            (await verify.Payments.AsNoTracking().SingleAsync(p => p.BankTransactionId == tx.Id && p.Source == PaymentSource.Bank))
                .WpfCustomerId.Should().Be(s.CustomerId, "havale onayının banka satırı ve müşterisi kalır (Karar 12)");
        }
        var row = await RowAsync(tx.Id);
        (row.Decision, row.ActualWpfCustomerId).Should().Be((PaymentMatchDecision.Approved, (Guid?)null),
            "karar kalır, kararın müşterisi boşalır");
        var events = await EventsAsync(s.LicenseId);
        events.Should().Contain(e => e.Action == BankDecisionActions.Confirmed);
        events.Should().OnlyContain(e => e.WpfCustomerId == null, "olayların kişi alanı boşalır");
        result.DecisionEvents.Should().Be(events.Count);
        waited.Should().BeTrue("talep uçuştaki Evet'in paylaşımlı kilidinde bekledi");
    }

    [Fact]
    public async Task Ayni_lisansta_iki_ozetin_IBAN_talebi_eszamanli_biter_kisinin_onerisi_kalmaz()
    {
        // (koruma) Aynı kişinin (C) iki IBAN'ı, iki özetin sorusu C'yi IBAN hafızasıyla önerir. İki talep eşzamanlı: ilki commit'ten
        // önce bekletilirken ikincisi başlar. İkisi de biter, kişinin önerisi iki satırda da kalmaz. İki talebin yazdığı satırlar
        // kesişmez (yalnız kendi özetinin hareketleri) ve öneri kuralı kalan bağı okumaz (boş küme): bugünkü kodda da geçer; sıralamayı
        // değil sonucu sabitler.
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var (hash1, hash2) = (NewIbanHash(), NewIbanHash());
        var tx1 = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-2), "EFT GELEN", hash1);
        var tx2 = Incoming(s.LicenseId, 300m, DateTimeOffset.UtcNow.AddHours(-1), "EFT GELEN", hash2);
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.AddRange(tx1, tx2);
            db.CustomerIbanMemories.AddRange(Bond(s.LicenseId, s.CustomerId, hash1), Bond(s.LicenseId, s.CustomerId, hash2));
            db.PaymentMatches.AddRange(ProposedByIban(s.LicenseId, tx1, s.CustomerId), ProposedByIban(s.LicenseId, tx2, s.CustomerId));
            await db.SaveChangesAsync();
        }
        var (request1, request2) = (await SeedRequestAsync(s.LicenseId, hash1), await SeedRequestAsync(s.LicenseId, hash2));
        var hold = new HoldBeforeCommit();
        await using var db1 = NewDb(hold);
        await using var db2 = NewDb(interceptor: null);
        var first = Task.Run(() => new BankSubjectRequestService(db1).EraseAsync(request1, "yonetici-1", CancellationToken.None));
        Task<BankSubjectRequestService.EraseResult>? second = null;
        try
        {
            if (await Task.WhenAny(hold.Held, first).WaitAsync(WaitLimit) == first) await first;
            await hold.Held.WaitAsync(WaitLimit);
            second = Task.Run(() => new BankSubjectRequestService(db2).EraseAsync(request2, "yonetici-2", CancellationToken.None));
            // Kaybeden prob iptal edilir: test sürerken arka planda bağlantı tutup sorgu atmaya devam etmesin.
            using var probe = new CancellationTokenSource();
            await Task.WhenAny(second, AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, probe.Token))
                .WaitAsync(WaitLimit);
            await probe.CancelAsync();
        }
        finally
        {
            hold.Release();
        }
        (await first.WaitAsync(WaitLimit)).Matches.Should().Be(1);
        (await second!.WaitAsync(WaitLimit)).Matches.Should().Be(1);

        foreach (var tx in new[] { tx1, tx2 })
        {
            var row = await RowAsync(tx.Id);
            (row.Decision, row.ProposedWpfCustomerId, row.SupportedByIbanMemory).Should().Be(
                (PaymentMatchDecision.Awaiting, (Guid?)null, false), "kişinin önerisi kalmaz");
        }
        await using var verify = NewDb(interceptor: null);
        (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0);
        (await verify.BankSubjectRequests.AsNoTracking().Where(r => r.Id == request1 || r.Id == request2)
                .Select(r => r.Resolution).ToListAsync())
            .Should().Equal(BankSubjectResolution.Erased, BankSubjectResolution.Erased);
    }

    [Fact]
    public async Task Kilit_alinamazsa_talep_acik_kalir_hicbir_sey_silinmez_ileti_BusyMessage()
    {
        // Başka bir bağlam lisansın karar kilidini paylaşımlı tutuyor; talebin kilit sınırı 1 sn. Silme meşgul iletisiyle düşer
        // (yönetici sayfası ObifinValidationException'ı bildirime çevirir, 500 yok); talep açık, hiçbir şey silinmez, izleyici boş.
        // Kilit bırakılınca yeniden silme tamamlar.
        var s = await SeedDecisionAsync();
        var hash = NewIbanHash();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek", hash);
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(tx);
            db.CustomerIbanMemories.Add(Bond(s.LicenseId, s.CustomerId, hash));
            await db.SaveChangesAsync();
        }
        var requestId = await SeedRequestAsync(s.LicenseId, hash);
        await using (var holder = NewDb(interceptor: null))
        {
            await using var held = await holder.Database.BeginTransactionAsync();
            await BankDecisionAppLock.AcquireSharedAsync(holder, s.LicenseId, CancellationToken.None);
            await using (var db = NewDb(interceptor: null))
            {
                var service = new BankSubjectRequestService(db) { DecisionLockTimeout = TimeSpan.FromSeconds(1) };
                var act = () => service.EraseAsync(requestId, "yonetici-1", CancellationToken.None);
                await act.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankDecisionExclusiveLock.BusyMessage);
                db.ChangeTracker.HasChanges().Should().BeFalse("düşen silme kapsamın sonraki bir kaydında tamamlanmaz");
            }
            await held.RollbackAsync();
        }

        await using (var verify = NewDb(interceptor: null))
        {
            var request = await verify.BankSubjectRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
            (request.ClosedAt, request.IbanHash).Should().Be(((DateTimeOffset?)null, hash), "talep açık kalır");
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(1);
            (await verify.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id)).Description.Should().Be("HAVALE ornek");
            (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.RequestId == requestId)).Should().Be(0);
        }

        await using (var again = NewDb(interceptor: null))
            (await new BankSubjectRequestService(again).EraseAsync(requestId, "yonetici-1", CancellationToken.None))
                .IbanMemories.Should().Be(1, "kilit bırakılınca yeniden silme tamamlar");
    }

    [Fact]
    public async Task Kilitlenme_kurbani_IBAN_talebi_bir_kez_bastan_dener_sayfa_kapatir_ikincide_BusyMessage()
    {
        // Talebin kaydı kilitlenme kurbanı olur (1205, varsayılan yürütme stratejisinin sardığı biçimde; komut kancası
        // UPDATE [BankSubjectRequests]'te fırlatır). Yönetici sayfası silmeyi kendi bağlamıyla çağırır ve ardından denetim satırını
        // yazar (kontrolcü kararı 28'in sayfa düzeyi kalıbı). Bir kez: işlem geri alınır, talep bir kez baştan denenir; sayfa
        // başarıyı bildirir, talep kapanır, imha kayıtları tek küme, denetim satırı yazılır. İki kez: sayfa meşgul iletisini gösterir
        // (500 yok), talep açık, hiçbir şey silinmez, denetim yazılmaz.
        var once = await SeedVictimAsync();
        var deadlockOnce = new RequestUpdateDeadlock(times: 1);
        var audit = new RecordingAudit();
        IndexModel model;
        IActionResult page;
        await using (var db = NewDb(deadlockOnce))
        {
            model = PageOf(db, audit);
            page = await model.OnPostEraseAsync(once.RequestId);
        }

        page.Should().BeOfType<RedirectToPageResult>();
        deadlockOnce.Injected.Should().Be(1, "talebin kaydı bir kez kurban oldu, baştan denendi");
        ((string?)model.TempData["Success"]).Should().StartWith("Silindi: 1 hareketin");
        audit.Events.Should().Equal(AuditEvents.BankSubjectErase);
        await using (var verify = NewDb(interceptor: null))
        {
            var request = await verify.BankSubjectRequests.AsNoTracking().SingleAsync(r => r.Id == once.RequestId);
            (request.Resolution, request.IbanHash).Should().Be((BankSubjectResolution.Erased, (string?)null));
            (await verify.DataDestructionRecords.AsNoTracking().Where(r => r.RequestId == once.RequestId)
                    .ToDictionaryAsync(r => r.Target, r => r.RowCount))
                .Should().BeEquivalentTo(new Dictionary<string, int>
                {
                    [BankSubjectScrub.IbanMemoryTarget] = 1, [BankSubjectScrub.TransactionTextTarget] = 1,
                    [BankSubjectRequestService.IbanHashTarget] = 1,
                }, "tek kayıt kümesi: ilk denemenin kayıtları işlemle geri alındı");
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == once.LicenseId)).Should().Be(0);
        }

        var twice = await SeedVictimAsync();
        var deadlockTwice = new RequestUpdateDeadlock(times: 2);
        var audit2 = new RecordingAudit();
        await using (var db = NewDb(deadlockTwice))
        {
            model = PageOf(db, audit2);
            page = await model.OnPostEraseAsync(twice.RequestId);
            db.ChangeTracker.HasChanges().Should().BeFalse("düşen silme izleyicide iz bırakmaz");
        }

        page.Should().BeOfType<RedirectToPageResult>();
        deadlockTwice.Injected.Should().Be(2, "iki deneme de kurban oldu");
        ((string?)model.TempData["Error"]).Should().Be(BankDecisionExclusiveLock.BusyMessage);
        audit2.Events.Should().BeEmpty();
        await using (var verify = NewDb(interceptor: null))
        {
            var request = await verify.BankSubjectRequests.AsNoTracking().SingleAsync(r => r.Id == twice.RequestId);
            (request.ClosedAt, request.IbanHash).Should().Be(((DateTimeOffset?)null, twice.Hash), "talep açık kalır");
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == twice.LicenseId)).Should().Be(1);
            (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.RequestId == twice.RequestId)).Should().Be(0);
        }
    }

    // ---- Yardımcılar (sınıf başına kopya; ShopperPurgeServiceConcurrencyTests'in kalıbı) ----

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    private sealed record DecisionSeed(Guid LicenseId, Guid OwnerId, Guid CustomerId);

    /// <summary>Önkoşul: kilit testleri satır sürümlü okumaya dayanır (prod'da RCSI açık).</summary>
    private async Task RcsiShouldBeOnAsync()
        => (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");

    /// <summary>Lisans (bayrak açık, <c>Since</c> hareketlerden önce), eşleştirmeye açık Obifin bağlantısı ve müşteri (C). Kimlik
    /// alanları üretilir.</summary>
    private async Task<DecisionSeed> SeedDecisionAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new Customer
        {
            Id = Guid.NewGuid(), Email = $"bs-{Guid.NewGuid():N}@example.test", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = owner.Id, LicenseKey = $"bs-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true,
            BankQuestionsSince = now.AddDays(-3),
        };
        var customer = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "youtube", Username = $"u_{Guid.NewGuid():N}"[..14],
            FullName = "Ornek Musteri", UpdatedAt = now,
        };
        await using var db = NewDb(interceptor: null);
        db.Customers.Add(owner);
        db.Licenses.Add(license);
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BaseUrl = "https://example.invalid", UserCode = $"u-{Guid.NewGuid():N}@x",
            Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
        });
        db.WpfCustomerProjections.Add(customer);
        await db.SaveChangesAsync();
        return new DecisionSeed(license.Id, owner.Id, customer.Id);
    }

    /// <summary>Açık, doğrulaması kayıtlı silme talebi (özet üretilmiş).</summary>
    private async Task<Guid> SeedRequestAsync(Guid licenseId, string hash)
    {
        var now = DateTimeOffset.UtcNow;
        var request = new BankSubjectRequest
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Kind = BankSubjectRequestKind.Erasure, IbanHash = hash, IbanMasked = "TR00…0000",
            Verification = BankSubjectVerification.RegisteredContactAndBankDocument, VerifiedAt = now, VerifiedBy = "yonetici-1",
            ReceivedAt = now.AddDays(-1), DueAt = now.AddDays(29), CreatedAt = now, CreatedBy = "yonetici-1",
        };
        await using var db = NewDb(interceptor: null);
        db.BankSubjectRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    /// <summary>Kurban testinin tohumu: lisans, C, özetli bir hareket, C'nin o özetle bağı ve açık silme talebi.</summary>
    private sealed record VictimSeed(Guid LicenseId, Guid RequestId, string Hash);

    private async Task<VictimSeed> SeedVictimAsync()
    {
        var s = await SeedDecisionAsync();
        var hash = NewIbanHash();
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek", hash));
            db.CustomerIbanMemories.Add(Bond(s.LicenseId, s.CustomerId, hash));
            await db.SaveChangesAsync();
        }
        return new VictimSeed(s.LicenseId, await SeedRequestAsync(s.LicenseId, hash), hash);
    }

    private static string NewIbanHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    private static BankTransaction Incoming(Guid licenseId, decimal amount, DateTimeOffset at, string description, string hash) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
        Description = description, CounterpartyName = "Ad Soyad", TransactionCode = "FT", FetchedAt = at,
        CounterpartyIbanHash = hash, CounterpartyIbanMasked = "TR00…0000", CounterpartyIbanHashValid = true,
    };

    /// <summary>Müşterinin IBAN bağı (insan onayından öğrenilmiş, doğrulanmış).</summary>
    private static CustomerIbanMemory Bond(Guid licenseId, Guid customer, string hash) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR00…0000",
        LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow.AddDays(-10),
        LastConfirmedAt = DateTimeOffset.UtcNow.AddDays(-5),
    };

    /// <summary>Hareketin önerisiz bekleyen sorusu (izi yok), revizyon 1.</summary>
    private static PaymentMatch AwaitingWithoutProposal(Guid licenseId, BankTransaction tx) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
        Layer = PaymentMatchLayer.None, Confidence = 0m, MatcherVersion = PaymentMatcher.PersonLevelVersion,
        Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1, AskReasons = BankAskReasons.Format([BankAskReason.TooOld]),
        DecidedVia = BankDecisionSurface.Sink, CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
    };

    /// <summary>Hareketin bekleyen sorusu: <paramref name="customer"/>'a IBAN hafızasıyla öneri, revizyon 1.</summary>
    private static PaymentMatch ProposedByIban(Guid licenseId, BankTransaction tx, Guid customer) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, ProposedWpfCustomerId = customer,
        Layer = PaymentMatchLayer.IbanMemory, Confidence = PaymentMatcher.IbanConfidence, SupportedByIbanMemory = true,
        Evidence = "iban-memory", Status = PaymentMatchStatus.Proposed, MatcherVersion = PaymentMatcher.PersonLevelVersion,
        Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
        AskReasons = BankAskReasons.Format([BankAskReason.IbanNotConfirmed, BankAskReason.TooOld]),
        DecidedVia = BankDecisionSurface.Sink, CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
    };

    /// <summary>"Evet": C seçilir, revizyon 1.</summary>
    private Task<BankDecisionReply> ConfirmAsync(LicenseDbContext db, DecisionSeed s, Guid transactionId)
        => BankServiceGraph.Build(db, _bank).Decisions.ConfirmAsync(s.LicenseId, transactionId,
            new BankConfirmInput(s.CustomerId, Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: null, ReceiptStatus: null,
                Requests: []),
            new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), s.OwnerId, DataDestruction.AdminActor,
            CancellationToken.None);

    private async Task<PaymentMatch> RowAsync(Guid transactionId)
    {
        await using var db = NewDb(interceptor: null);
        return await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == transactionId);
    }

    private async Task<List<BankDecisionEvent>> EventsAsync(Guid licenseId)
    {
        await using var db = NewDb(interceptor: null);
        return await db.BankDecisionEvents.AsNoTracking().Where(e => e.LicenseId == licenseId).ToListAsync();
    }

    /// <summary>Banka veri talepleri sayfasının modeli, silmeyle aynı bağlamda (sayfanın gerçek kapsamı gibi); yönetici kimliği
    /// üretilir.</summary>
    private IndexModel PageOf(LicenseDbContext db, IAuditService audit)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("username", $"admin-{Guid.NewGuid():N}"), new Claim("sub", Guid.NewGuid().ToString())], "test")),
        };
        return new IndexModel(db, new BankSubjectRequestService(db), _factory.Services, audit, Options.Create(new BankOptions()))
        {
            PageContext = new PageContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempDataProvider()),
        };
    }

    private sealed class NoTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();

        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
        }
    }

    /// <summary>Denetim sahtesi: yalnız olay türlerini kaydeder (sayfanın denetim satırı silmenin kaydından sonra).</summary>
    private sealed class RecordingAudit : IAuditService
    {
        public List<string> Events { get; } = [];

        public Task LogAsync(string eventType, string targetType, string? targetId, object? details = null,
            CancellationToken ct = default)
        {
            Events.Add(eventType);
            return Task.CompletedTask;
        }

        public Task LogLoginAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task LogLogoutAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task LogCustomerEventAsync(Guid customerId, string customerEmail, string eventType, string targetType,
            string? targetId, object? details, string? ipAddress, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>İşlemi commit'ten hemen önce bir kez bekletir (<c>ShopperPurgeServiceConcurrencyTests</c>'ten): kayıt yapılmış,
    /// işlem (karar kilidi ve satır kilitleri) açık. Test <see cref="Release"/> diyene dek commit edilmez.</summary>
    private sealed class HoldBeforeCommit : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource<int> _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Commit'i bekletilen işlemin oturumu (SPID).</summary>
        public Task<int> Held => _held.Task;

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (_held.TrySetResult(((SqlConnection)transaction.Connection!).ServerProcessId)) await _released.Task;
            return result;
        }
    }

    /// <summary>Komut kancası: <c>UPDATE [BankSubjectRequests]</c> taşıyan komutta ilk <paramref name="times"/> kez
    /// <c>SqlException(1205)</c> fırlatır, komut sunucuya gitmez; EF onu gerçeğiyle aynı biçimde sarar
    /// (<c>BankDecisionDeadlockRelationalTests</c>'in kalıbı).</summary>
    private sealed class RequestUpdateDeadlock(int times) : DbCommandInterceptor
    {
        private int _left = times;
        private int _injected;

        public int Injected => Volatile.Read(ref _injected);

        private void ThrowIfDue(DbCommand command)
        {
            if (!command.CommandText.Contains("UPDATE [BankSubjectRequests]", StringComparison.Ordinal)) return;
            if (Interlocked.Decrement(ref _left) < 0) return;
            Interlocked.Increment(ref _injected);
            throw SqlExceptionFactory.Create(1205, "Transaction was deadlocked and has been chosen as the deadlock victim.");
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ThrowIfDue(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ThrowIfDue(command);
            return ValueTask.FromResult(result);
        }
    }

    private LicenseDbContext NewDb(IInterceptor? interceptor)
    {
        var opt = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptor is not null) opt.AddInterceptors(interceptor);
        return new LicenseDbContext(opt.Options);
    }
}
