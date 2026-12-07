using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// "Evet"in IBAN durumu GERÇEK SQL Server'da, RCSI açık (tasarım §2.5, §4.1; S3b planı Karar 2, Review Focus 4): <c>Shared</c>'i
/// belirleyen kişi sayımı IBAN durumu satırı (jetonuyla) okunduktan SONRA yapılır. RCSI'da her deyim kendi başındaki commit'leri
/// görür: durum okumasından önce commit eden eşzamanlı "Evet"in çifti sayımda görünür, ikinci kişiye onaylanan IBAN <c>Shared</c>
/// olur. Sayım durumdan önce yapılsaydı rakip iki okuma arasında commit eder, sayım onun çiftini görmez, durum okuması onun yazdığı
/// jetonu özgün değer alır ve kayıt bayat sayımla geçerdi: iki kişiye <c>BankConfirm</c> çifti olan IBAN'da <c>Shared</c> yanlış
/// kalırdı. Durum satırı yokken de aynı: rakibin eklediği satır bulunur, tekil indeks ihlali doğmaz. Rakip, komut kancasıyla
/// (<see cref="ReadQueryHook"/>) "Evet"in IBAN durumu okumasından hemen önce kendi bağlamında baştan sona koşar ve commit eder:
/// sıraya dayanır, sabit süre yok. Öbür sıralar (durum okumasından sonra commit eden rakip: jeton ya da tekil indeks, yeniden deneme)
/// S3b planı Görev 17'nin çapraz yarışlarındadır. Değerler üretilir. Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankConfirmIbanStateRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    /// <summary>Geçerli banka anahtarı (32 bayttan uzun), üretilir: bayraklı ve bağlantılı lisans <c>enabled</c> olur.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    public BankConfirmIbanStateRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>İki kişiye aynı özetten "Evet": rakip (birinci kişi) ikinci "Evet"in IBAN durumu okumasından hemen önce commit eder.
    /// İki karar da yazılır, iki <c>BankConfirm</c> çifti doğar ve durum <c>Shared</c> olur (<c>Disputed</c> kalkar); durum satırı
    /// önceden varken de (jeton) yokken de (rakip ekler).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Durum_okumasindan_once_commit_eden_rakip_Evet_kisi_sayiminda_gorunur_Shared_yazilir(bool durumSatiriVar)
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var rivalTx = Incoming(s.LicenseId, now.AddHours(-3), hash);
        var confirmedTx = Incoming(s.LicenseId, now.AddHours(-2), hash);
        await using (var db = NewDb())
        {
            db.BankTransactions.AddRange(rivalTx, confirmedTx);
            db.PaymentMatches.AddRange(Awaiting(s.LicenseId, rivalTx, s.First), Awaiting(s.LicenseId, confirmedTx, s.Second));
            if (durumSatiriVar)
                db.BankIbanStates.Add(new BankIbanState
                {
                    Id = Guid.NewGuid(), LicenseId = s.LicenseId, IbanHash = hash, Disputed = true, Shared = false,
                    LastTransferAt = now.AddDays(-3), UpdatedAt = now.AddDays(-3),
                });
            await db.SaveChangesAsync();
        }
        var hook = new ReadQueryHook();
        BankDecisionReply? rivalReply = null;
        hook.Arm(sql => sql.Contains("FROM [BankIbanStates]", StringComparison.Ordinal), async () =>
        {
            // Rakip "Evet" (başka kişi, aynı özet) kendi bağlamında baştan sona koşar ve commit eder: paylaşımlı karar kilidi
            // birbirini beklemez, ikinci "Evet" bu ana dek yalnız okudu.
            await using var rival = NewDb();
            rivalReply = await ConfirmAsync(rival, s, rivalTx, s.First);
        });
        await using var confirming = NewDb(hook);

        var reply = await ConfirmAsync(confirming, s, confirmedTx, s.Second);

        rivalReply.Should().NotBeNull("kanca ikinci Evet'in IBAN durumu okumasında tetiklenmeli");
        (rivalReply!.Kind, reply.Kind).Should().Be((BankDecisionReplyKind.Ok, BankDecisionReplyKind.Ok), "iki Evet de yazıldı");
        (await BondsAsync(s.LicenseId, hash)).Select(m => (m.WpfCustomerId, m.LearnedFrom)).Should().BeEquivalentTo(new[]
        {
            (s.First, IbanMemorySource.BankConfirm), (s.Second, IbanMemorySource.BankConfirm),
        }, "iki kişiye BankConfirm çifti");
        (await StateAsync(s.LicenseId, hash)).Should().BeEquivalentTo(new { Disputed = false, Shared = true },
            "ikinci kişiye onaylanan IBAN: durum okumasından önce commit eden rakibin çifti kişi sayımında görünür");
    }

    private sealed record Seeded(Guid LicenseId, Guid OwnerId, Guid First, Guid Second);

    private LicenseDbContext NewDb(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptors.Length > 0) options.AddInterceptors(interceptors);
        return new LicenseDbContext(options.Options);
    }

    /// <summary>Karar servisinin "Evet"i verilen bağlamda (sahip, panel; seçim yok, dekont kolu yok).</summary>
    private Task<BankDecisionReply> ConfirmAsync(LicenseDbContext db, Seeded s, BankTransaction tx, Guid customer) =>
        BankServiceGraph.Build(db, _bank).Decisions.ConfirmAsync(s.LicenseId, tx.Id,
            new BankConfirmInput(customer, Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: null, ReceiptStatus: null,
                Requests: []),
            new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), s.OwnerId, DataDestruction.AdminActor,
            CancellationToken.None);

    /// <summary><c>enabled</c> lisans (bayrak, <c>Since</c>, eşleştirmeye açık Obifin bağlantısı) ve iki ayrı kişi (grupsuz iki
    /// müşteri). Kimlik alanları üretilir.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new Customer
        {
            Id = Guid.NewGuid(), Email = $"ci-{Guid.NewGuid():N}@example.com", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = owner.Id, LicenseKey = $"ci-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true,
            BankQuestionsSince = now.AddDays(-3),
        };
        WpfCustomerProjection NewProjection() => new()
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "youtube", Username = $"u{Guid.NewGuid():N}"[..16],
            UpdatedAt = now,
        };
        var first = NewProjection();
        var second = NewProjection();
        await using var db = NewDb();
        db.Customers.Add(owner);
        db.Licenses.Add(license);
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BaseUrl = "https://example.invalid", UserCode = $"u-{Guid.NewGuid():N}@x",
            Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
        });
        db.WpfCustomerProjections.AddRange(first, second);
        await db.SaveChangesAsync();
        return new Seeded(license.Id, owner.Id, first.Id, second.Id);
    }

    /// <summary>Gelen havale: özet geçerli IBAN'dan, dışlanmamış kod, TL.</summary>
    private static BankTransaction Incoming(Guid licenseId, DateTimeOffset at, string hash) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 450m, Currency = "TL", OccurredAt = at,
        Description = "EFT GELEN", TransactionCode = "FT", FetchedAt = at, CounterpartyIbanHash = hash,
        CounterpartyIbanHashValid = true, CounterpartyIbanMasked = "TR..",
    };

    /// <summary>Soru: öneri <paramref name="proposed"/>, karar katmanında (<c>Awaiting</c>, revizyon 1).</summary>
    private static PaymentMatch Awaiting(Guid licenseId, BankTransaction tx, Guid proposed) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
        ProposedWpfCustomerId = proposed, Layer = PaymentMatchLayer.NameAmount, Confidence = PaymentMatcher.NameConfidence,
        Evidence = "name:2", MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting,
        DecisionRevision = 1, CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
    };

    private async Task<List<CustomerIbanMemory>> BondsAsync(Guid licenseId, string hash)
    {
        await using var db = NewDb();
        return await db.CustomerIbanMemories.AsNoTracking().Where(m => m.LicenseId == licenseId && m.IbanHash == hash).ToListAsync();
    }

    private async Task<BankIbanState> StateAsync(Guid licenseId, string hash)
    {
        await using var db = NewDb();
        return await db.BankIbanStates.AsNoTracking().SingleAsync(x => x.LicenseId == licenseId && x.IbanHash == hash);
    }
}
