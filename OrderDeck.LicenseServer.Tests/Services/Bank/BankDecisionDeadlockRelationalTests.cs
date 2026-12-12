using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Hangfire;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Kilitlenme kurbanının (1205) yeniden denenmesi gerçek EF + SQL Server hattında (inceleme bulgusu). Prod'un varsayılan yürütme
/// stratejisi (<c>UseSqlServer</c>, <c>EnableRetryOnFailure</c> yok) 1205'i geçici hata sayıp <see cref="InvalidOperationException"/>'a
/// sarar (biçimler <see cref="BankDecisionRetryableTests"/>'te); kaydın başında <c>SaveChangesInterceptor</c>'dan fırlatılan sahte hata
/// bu hattın dışında kalır, sarılmaz. Burada komut kancası (<see cref="DeadlockInjector"/>) seçilen komutta <c>SqlException(1205)</c>
/// fırlatır, komut sunucuya gitmez; EF onu gerçeğiyle aynı biçimde sarar (emsal <c>PersonBalanceDrawDeadlockTests</c>).
/// <list type="number">
/// <item>Dekont onayı, bayrağı kapalı banka lisansında (prod'daki banka lisansı; adaysız, işlemsiz): onayın kaydı
/// (<c>UPDATE [Payments]</c>) ya da Aynı/Ayrı'nın kilitli araması kurban olur. Bir kez: yeniden denenir, 204, dekont onaylı, commit
/// sonrası iş bir kez zamanlanır. İki kez: 409 <c>stale</c>, hiçbir şey yazılmaz, iş yok. Log tür adını ve SQL 1205'i taşır.</item>
/// <item>İskelet, uyuyan "Evet" (bayrak ve <c>Since</c> tohumlanır): ilk kaydın komutu kurban olur; temiz izleyiciyle yeni işlemde
/// yeniden denenir, tek yazım (banka satırı <c>bank:{hareket}:1</c>, tek <c>Confirmed</c>).</item>
/// <item>Gerçek kilitlenme: tutucu oturum (öncelik HIGH) karar satırının X kilidini tutarken "Evet" kaydında onu bekler, tutucu
/// kararın paylaşımlı uygulama kilidini özel ister; SQL Server "Evet"i kurban seçer ve işlemini (paylaşımlı kilit dahil) geri alır.
/// Sunucunun geri aldığı işlemin atılması istisna fırlatmaz, yeniden deneme yeni işlemde başarır; log gerçek 1205'in sarılı geldiğini
/// gösterir.</item>
/// <item>Test yardımcısı (<see cref="SaveFailureLog"/>): (2)'nin deseninde düşen kaydın numarası sarılı biçimde de 1205.</item>
/// </list>
/// Bekleme <see cref="BlockedRequestProbe"/> ile, sabit süre yok; sonuç önce, bekleme en sonda iddia edilir. Değerler üretilir.
/// Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankDecisionDeadlockRelationalTests : IAsyncLifetime
{
    public const string AtSave = "kayıt";
    public const string AtLockedSearch = "kilitli-arama";

    private const string WrappedDeadlock = "(InvalidOperationException, SQL 1205)";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;
    private DeadlockFactory _factory = null!;

    public BankDecisionDeadlockRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        _factory = new DeadlockFactory(_connStr);
        // Sunucu açılışı göçleri uygular; doğrudan bağlamlar aynı şemayı kullanır.
        _ = _factory.Services;
    }

    public Task DisposeAsync()
    {
        _factory.Deadlock.Disarm();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>(1) Bayrağı kapalı banka lisansında (prod'daki banka lisansı) dekont onayının kaydı ya da kilitli araması kilitlenme
    /// kurbanı olur; 1205 varsayılan stratejinin sardığı biçimde gelir. Bir kez: dekont taze okunur, bir kez daha denenir, 204,
    /// <c>ReceiptHuman</c> ile onaylı; commit sonrası gölge bağdaştırma işi bir kez zamanlanır (yeniden deneme etkileri yinelemez), tek
    /// bilgi satırı. İki kez: 409 <c>stale</c>, dekont aynı, iş yok, bilgi ve uyarı satırı. Satırlar tür adını ve SQL 1205'i taşır.
    /// Süzgeç yalnız sarılmamış biçimlere bakınca istek 500 alıyordu.</summary>
    [Theory]
    [InlineData(AtSave)]
    [InlineData(AtLockedSearch)]
    public async Task Bayragi_kapali_banka_lisansinda_dekont_onayi_kilitlenme_kurbaninda_bir_kez_yeniden_denenir_ikincide_409_stale(
        string at)
    {
        var (_, tenant, jwt) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var s = await SeedAsync(tenant, enabled: false);
        (await GateAsync(s.LicenseId)).Should().Be(BankQuestionState.Off, "ön koşul: bayrağı kapalı");
        (await IsBankLicenseAsync(s.LicenseId)).Should().BeTrue("ön koşul: banka lisansı, Aynı/Ayrı araması koşar");
        Func<string, bool> when = at == AtSave ? DeadlockInjector.IsPaymentUpdate : DeadlockInjector.IsLockedPaymentSearch;
        var client = NewClient(jwt);

        var once = await AddReceiptAsync(s.LicenseId, s.Customer, 450m, DateTimeOffset.UtcNow.AddHours(-2));
        _factory.Deadlock.Arm(when, times: 1);
        var onceResp = await client.PostAsync($"/api/panel/payments/{once.Id}/approve", null);
        _factory.Deadlock.Disarm();

        onceResp.StatusCode.Should().Be(HttpStatusCode.NoContent, await onceResp.Content.ReadAsStringAsync());
        _factory.Deadlock.Injected.Should().Be(1, "kanca seçilen komutta ({0}) bir kez fırlatmalı", at);
        var approved = await PaymentAsync(once.Id);
        (approved.Status, approved.ApprovalSource).Should().Be(
            (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman));
        ReconcileSchedules(once.Id).Should().ContainSingle("commit sonrası iş bir kez: yeniden deneme etkileri yinelemez");
        var retried = ReceiptConflictLines(once.Id).Should().ContainSingle("tek yeniden deneme").Subject;
        retried.Level.Should().Be(LogLevel.Information, "yeniden deneme satırı; 409 uyarısı değil");
        retried.Message.Should().Contain(WrappedDeadlock, "log sarılı biçimin tür adını ve SQL numarasını taşır");

        var twice = await AddReceiptAsync(s.LicenseId, s.Customer, 460m, DateTimeOffset.UtcNow.AddHours(-2));
        var before = await PaymentAsync(twice.Id);
        _factory.Deadlock.Arm(when, times: 2);
        var twiceResp = await client.PostAsync($"/api/panel/payments/{twice.Id}/approve", null);
        _factory.Deadlock.Disarm();

        await ExpectProblemAsync(twiceResp, HttpStatusCode.Conflict, "stale");
        _factory.Deadlock.Injected.Should().Be(2, "iki deneme de kurban oldu");
        (await PaymentAsync(twice.Id)).Should().BeEquivalentTo(before, o => o.Excluding(p => p.License), "hiçbir şey yazılmaz");
        ReconcileSchedules(twice.Id).Should().BeEmpty("409 iş zamanlamaz");
        var lines = ReceiptConflictLines(twice.Id);
        lines.Select(e => e.Level).Should().Equal(LogLevel.Information, LogLevel.Warning);
        lines.Should().OnlyContain(e => e.Message.Contains(WrappedDeadlock, StringComparison.Ordinal));
    }

    /// <summary>(2) İskelet (<c>InDecisionTransactionAsync</c>), uyuyan "Evet" (<c>enabled</c> tohumlanır; prod'da
    /// hiçbir lisansta sorular açık değil): ilk kaydın banka satırı komutu kilitlenme kurbanı olur. İzleyici boşaltılır, işlem atılır,
    /// deneme yeni işlemde baştan kurulur: tek banka satırı (<c>bank:{hareket}:1</c>: ilk denemenin satırı yazılmadı), tek
    /// <c>Confirmed</c> olayı, satır <c>Approved</c> ve revizyon 2. Süzgeç sarılı biçimi tanımayınca "Evet" 500 alıyordu.</summary>
    [Fact]
    public async Task Evet_ilk_kaydinda_kilitlenme_kurbani_yeni_islemde_yeniden_denenir_tek_yazim()
    {
        var (_, tenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var s = await SeedAsync(tenant, enabled: true);
        (await GateAsync(s.LicenseId)).Should().Be(BankQuestionState.Enabled, "ön koşul: bayrak ve Since tohumlandı");
        var tx = await AddAwaitingAsync(s.LicenseId, DateTimeOffset.UtcNow.AddHours(-3), 450m, proposed: s.Customer);

        _factory.Deadlock.Arm(DeadlockInjector.IsBankPaymentInsert, times: 1);
        var reply = await ConfirmAsync(s, tx);
        _factory.Deadlock.Disarm();

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok);
        (reply.Decision, reply.DecisionRevision).Should().Be(((PaymentMatchDecision?)PaymentMatchDecision.Approved, (int?)2));
        _factory.Deadlock.Injected.Should().Be(1, "kanca ilk kaydın banka satırı komutunda bir kez fırlatmalı");
        await ShouldBeConfirmedOnceAsync(tx);
        var retried = TransferConflictLines(tx.Id).Should().ContainSingle("tek yeniden deneme").Subject;
        retried.Level.Should().Be(LogLevel.Information, "yeniden deneme satırı; iki denemede çakışma uyarısı değil");
        retried.Message.Should().Contain(WrappedDeadlock);
    }

    /// <summary>(3) Gerçek kilitlenme, kurbanı sunucu geri alır: tutucu oturum (öncelik HIGH, havuzsuz bağlantı) açık işleminde karar
    /// satırını X kilitler; "Evet" paylaşımlı karar kilidini alıp kaydında o satırı bekler; tutucu aynı karar kilidini özel ister ve
    /// döngü kurulur. SQL Server düşük öncelikli "Evet"i kurban seçer: işlemi, paylaşımlı kilidiyle birlikte, sunucuda geri alınır,
    /// tutucunun isteği bekledikten sonra verilir (1). Tutucu geri alınınca yeniden deneme yeni işlemde başarır: tek banka satırı
    /// (<c>bank:{hareket}:1</c>), tek <c>Confirmed</c>. Sunucunun bitirdiği işlemin atılması istisna fırlatmaz. Log gerçek 1205'in
    /// varsayılan stratejinin sardığı biçimde geldiğini gösterir. Kanca kurulmaz.</summary>
    [Fact]
    public async Task Evet_gercek_kilitlenmenin_kurbani_olunca_sunucu_islemi_geri_alir_yeniden_deneme_yeni_islemde_basarir()
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue(
            "önkoşul: Evet'in düz okumaları tutucunun kilidinde beklemez, ilk bekleme kayıttadır");
        var (_, tenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var s = await SeedAsync(tenant, enabled: true);
        (await GateAsync(s.LicenseId)).Should().Be(BankQuestionState.Enabled, "ön koşul: bayrak ve Since tohumlandı");
        var tx = await AddAwaitingAsync(s.LicenseId, DateTimeOffset.UtcNow.AddHours(-3), 450m, proposed: s.Customer);

        // Havuzsuz: öncelik ayarı oturumundur, havuza dönmemeli.
        await using var holder = new SqlConnection(new SqlConnectionStringBuilder(_connStr) { Pooling = false }.ConnectionString);
        await holder.OpenAsync();
        await ExecAsync(holder, null, "SET DEADLOCK_PRIORITY HIGH");
        await using var held = (SqlTransaction)await holder.BeginTransactionAsync();
        (await ExecAsync(holder, held, "UPDATE [PaymentMatches] SET [UpdatedAt] = [UpdatedAt] WHERE [BankTransactionId] = @id", tx.Id))
            .Should().Be(1, "ön koşul: karar satırı X kilitli");
        Task<BankDecisionReply>? confirm = null;
        bool waited;
        int granted;
        try
        {
            confirm = Task.Run(() => ConfirmAsync(s, tx));
            waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, holder.ServerProcessId, confirm, WaitLimit);
            // Döngüyü kapatır: "Evet" paylaşımlı karar kilidini tutarak satırda bekliyor.
            granted = await TakeExclusiveDecisionLockAsync(holder, held, s.LicenseId);
        }
        finally
        {
            await held.RollbackAsync();
        }
        var reply = await confirm!.WaitAsync(WaitLimit);

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "kurbanın yeniden denemesi yeni işlemde başardı");
        (reply.Decision, reply.DecisionRevision).Should().Be(((PaymentMatchDecision?)PaymentMatchDecision.Approved, (int?)2));
        await ShouldBeConfirmedOnceAsync(tx);
        var retried = TransferConflictLines(tx.Id).Should().ContainSingle("kurban bir kez yeniden denendi").Subject;
        retried.Level.Should().Be(LogLevel.Information, "yeniden deneme satırı; iki denemede çakışma uyarısı değil");
        retried.Message.Should().Contain(WrappedDeadlock, "gerçek kilitlenme varsayılan stratejinin sardığı biçimde gelir");
        _factory.Deadlock.Injected.Should().Be(0, "kanca kurulmadı: 1205 sunucudan geldi");
        granted.Should().Be(1, "tutucu özel kilidi bekledikten sonra aldı: sunucu kurbanın işlemini paylaşımlı kilidiyle geri aldı");
        waited.Should().BeTrue("Evet tutucunun satır kilidinde bekledi");
    }

    /// <summary>(4) Test yardımcısı, son inceleme bulgusu B4: <see cref="SaveFailureLog"/> düşen kaydın SQL numarasını varsayılan yürütme
    /// stratejisinin sardığı biçimde de yazar. (2)'nin deseni: uyuyan "Evet"in ilk kaydının banka satırı komutu kilitlenme kurbanı olur
    /// (komut kancası, sunucuya gitmez); <c>SaveChangesFailed</c>'e gelen istisna <c>IOE → DbUpdateException → SqlException(1205)</c>.
    /// Düşen tek kayıt 1205 taşır. Yardımcı yalnız doğrudan iç istisnaya bakınca numara boş kaydediliyordu (özeti 1205'i kaydettiğini
    /// söylerken); sarılmayan 2601/2627/547'yi zaten yazıyordu (<c>PanelBankTransferConfirmConcurrencyTests</c>).</summary>
    [Fact]
    public async Task SaveFailureLog_yurutme_stratejisinin_sardigi_1205i_numarasiyla_kaydeder()
    {
        var (_, tenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var s = await SeedAsync(tenant, enabled: true);
        (await GateAsync(s.LicenseId)).Should().Be(BankQuestionState.Enabled, "ön koşul: bayrak ve Since tohumlandı");
        var tx = await AddAwaitingAsync(s.LicenseId, DateTimeOffset.UtcNow.AddHours(-3), 450m, proposed: s.Customer);
        var failed = _factory.Failures.Numbers.Count;

        _factory.Deadlock.Arm(DeadlockInjector.IsBankPaymentInsert, times: 1);
        var reply = await ConfirmAsync(s, tx);
        _factory.Deadlock.Disarm();

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: yeniden deneme yeni işlemde başardı");
        _factory.Deadlock.Injected.Should().Be(1, "ön koşul: ilk kaydın banka satırı komutu kurban oldu");
        TransferConflictLines(tx.Id).Should().ContainSingle().Which.Message.Should().Contain(WrappedDeadlock,
            "ön koşul: 1205 varsayılan stratejinin sardığı biçimde geldi");
        _factory.Failures.Numbers.Skip(failed).Should().Equal(new int?[] { 1205 },
            "düşen kayıt, zincirdeki SqlException'ın numarasını taşır");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Seeded(Guid OwnerId, Guid LicenseId, Guid Customer);

    /// <summary>Kiracının lisansı (kaydeder): <c>Since</c> ve eşleştirmeye açık Obifin bağlantısı (banka lisansı); bayrak
    /// <paramref name="enabled"/> (açıkken <c>enabled</c>, kapalıyken prod'daki banka lisansı, <c>off</c>) ve grupsuz bir müşteri.
    /// Kimlik alanları üretilir.</summary>
    private async Task<Seeded> SeedAsync(Guid owner, bool enabled)
    {
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = owner, LicenseKey = $"dl-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = enabled, BankQuestionsSince = now.AddDays(-3),
        };
        var customer = Guid.NewGuid();
        await using var db = NewDb();
        db.Licenses.Add(license);
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BaseUrl = "https://example.invalid",
            UserCode = $"u-{Guid.NewGuid():N}@x", Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
        });
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = customer, LicenseId = license.Id, Platform = "youtube", Username = $"u{Guid.NewGuid():N}"[..16], UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return new Seeded(owner, license.Id, customer);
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

    /// <summary>Karar servisinin "Evet"i uygulamanın kendi kapsamında (kancalı bağlam ve günlük kaydedici; sahip, panel; öneri
    /// kabulü, seçim ve dekont kolu yok).</summary>
    private async Task<BankDecisionReply> ConfirmAsync(Seeded s, BankTransaction tx)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ConfirmAsync(s.LicenseId, tx.Id,
            new BankConfirmInput(s.Customer, Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: null, ReceiptStatus: null,
                Requests: []),
            OwnerAtPanel, s.OwnerId, DataDestruction.AdminActor, CancellationToken.None);
    }

    /// <summary>Tek yazım: hareketin tek banka satırı (n = 1), tek <c>Confirmed</c> olayı, satır <c>Approved</c>, revizyon 2 ve
    /// ödemesi o banka satırı.</summary>
    private async Task ShouldBeConfirmedOnceAsync(BankTransaction tx)
    {
        await using var db = NewDb();
        var bank = (await db.Payments.AsNoTracking()
                .Where(p => p.BankTransactionId == tx.Id && p.Source == PaymentSource.Bank).ToListAsync())
            .Should().ContainSingle("ilk denemenin yazısı kalmadı").Subject;
        (bank.ReferansNo, bank.Status, bank.ApprovalSource).Should().Be(
            ($"bank:{tx.Id:N}:1", PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.BankHuman));
        (await db.BankDecisionEvents.AsNoTracking().Where(e => e.TxId == tx.Id).Select(e => e.Action).ToListAsync())
            .Should().Equal(BankDecisionActions.Confirmed);
        var row = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == tx.Id);
        (row.Decision, row.DecisionRevision, row.PaymentId).Should().Be(
            (PaymentMatchDecision.Approved, 2, (Guid?)bank.Id));
    }

    private async Task<Payment> PaymentAsync(Guid paymentId)
    {
        await using var db = NewDb();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId);
    }

    private async Task<BankQuestionState> GateAsync(Guid licenseId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), licenseId, bank,
            CancellationToken.None)).State;
    }

    private async Task<bool> IsBankLicenseAsync(Guid licenseId)
    {
        await using var db = NewDb();
        return await BankTransferReader.BankLicenses(db).AnyAsync(l => l.Id == licenseId);
    }

    /// <summary>Dekont onayının çakışma satırları (bu ödemenin).</summary>
    private List<(LogLevel Level, string Message)> ReceiptConflictLines(Guid paymentId) =>
        _factory.Log.Entries.Where(e => e.Message.StartsWith("Dekont onayı:", StringComparison.Ordinal)
                                        && e.Message.Contains(paymentId.ToString(), StringComparison.Ordinal)).ToList();

    /// <summary>İnsan kararının çakışma satırları (bu hareketin).</summary>
    private List<(LogLevel Level, string Message)> TransferConflictLines(Guid txId) =>
        _factory.Log.Entries.Where(e => e.Message.StartsWith("Havale kararı", StringComparison.Ordinal)
                                        && e.Message.Contains(txId.ToString(), StringComparison.Ordinal)).ToList();

    /// <summary>Dekontun gecikmeli gölge bağdaştırma işleri (zamanlananlar).</summary>
    private List<DateTime> ReconcileSchedules(Guid paymentId) =>
        _factory.Services.GetRequiredService<JobStorage>().GetMonitoringApi().ScheduledJobs(0, 1000)
            .Where(j => j.Value.Job is { } job && job.Type == typeof(PaymentMatchReconcileJob)
                        && job.Args.Contains((object)paymentId))
            .Select(j => j.Value.EnqueueAt)
            .ToList();

    private LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr).Options);

    private HttpClient NewClient(string jwt)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    private static async Task ExpectProblemAsync(HttpResponseMessage resp, HttpStatusCode status, string title)
    {
        var json = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(status, json);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("title").GetString().Should().Be(title, json);
    }

    private static async Task<int> ExecAsync(SqlConnection conn, SqlTransaction? tx, string sql, Guid? id = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        if (id is { } value) cmd.Parameters.AddWithValue("@id", value);
        return await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Lisansın banka karar kilidini (<see cref="BankDecisionAppLock.Resource"/>) tutucunun işleminde özel ister;
    /// <c>sp_getapplock</c>'un sonucu (0 hemen, 1 bekledikten sonra verildi, -3 kilitlenme kurbanı).</summary>
    private static async Task<int> TakeExclusiveDecisionLockAsync(SqlConnection conn, SqlTransaction tx, Guid licenseId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = (int)(WaitLimit.TotalSeconds * 2);
        cmd.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction',
                @LockTimeout = @timeout;
            SELECT @result;
            """;
        cmd.Parameters.AddWithValue("@resource", BankDecisionAppLock.Resource(licenseId));
        cmd.Parameters.AddWithValue("@timeout", (int)WaitLimit.TotalMilliseconds);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Kurulunca <c>when</c>'i tutan komutlarda en çok <c>times</c> kez SQL Server kilitlenme kurbanı hatası (1205) fırlatır; komut
    /// sunucuya gitmez. Hata EF'in komut hattında doğar: kayıtta <c>DbUpdateException</c>'a, ardından varsayılan yürütme stratejisinin
    /// <see cref="InvalidOperationException"/>'ına sarılır, sorgu komutunda doğrudan stratejininkine (emsal
    /// <c>PersonBalanceDrawDeadlockTests.DeadlockOnce</c>). Kurulmamışken şeffaftır.
    /// </summary>
    private sealed class DeadlockInjector : DbCommandInterceptor
    {
        private Func<string, bool>? _when;
        private int _left;
        private int _injected;

        public int Injected => Volatile.Read(ref _injected);

        /// <summary>Dekont onayının kaydı (onay damgası).</summary>
        public static bool IsPaymentUpdate(string sql) => sql.Contains("UPDATE [Payments]", StringComparison.Ordinal);

        /// <summary>Aynı/Ayrı'nın kilitli araması (<c>BankPaymentTraces.BankApprovedLikeAsync</c>).</summary>
        public static bool IsLockedPaymentSearch(string sql) =>
            sql.Contains("[Payments] WITH (READCOMMITTEDLOCK)", StringComparison.Ordinal);

        /// <summary>"Evet"in kaydında banka satırının eklenmesi.</summary>
        public static bool IsBankPaymentInsert(string sql) =>
            sql.Contains("INSERT INTO [Payments]", StringComparison.Ordinal) || sql.Contains("MERGE [Payments]", StringComparison.Ordinal);

        public void Arm(Func<string, bool> when, int times)
        {
            Volatile.Write(ref _injected, 0);
            Volatile.Write(ref _left, times);
            Volatile.Write(ref _when, when);
        }

        public void Disarm() => Volatile.Write(ref _when, null);

        private void ThrowIfArmed(DbCommand command)
        {
            if (Volatile.Read(ref _when) is not { } when || !when(command.CommandText)) return;
            if (Interlocked.Decrement(ref _left) < 0) return;
            Interlocked.Increment(ref _injected);
            throw SqlExceptionFactory.Create(1205, "Transaction was deadlocked and has been chosen as the deadlock victim.");
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ThrowIfArmed(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ThrowIfArmed(command);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>İlişkisel fabrika + komut kancası (uygulamanın her bağlamında; kurulmamışken şeffaf) + düşen kayıtların SQL
    /// numaraları (<see cref="SaveFailureLog"/>; boşken şeffaf) + karar servisinin günlüğü.</summary>
    private sealed class DeadlockFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public DeadlockInjector Deadlock { get; } = new();

        public SaveFailureLog Failures { get; } = new();

        /// <summary>Çakışma satırları yalnız günlükte: <see cref="BankPaymentDecisionService"/>'in satırları.</summary>
        public LogRecorder<BankPaymentDecisionService> Log { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Deadlock, Failures);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<ILogger<BankPaymentDecisionService>>(Log));
        }
    }
}
