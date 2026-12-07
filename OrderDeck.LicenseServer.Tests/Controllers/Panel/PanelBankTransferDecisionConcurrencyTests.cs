using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Karar uçlarının (decline, dismiss, restore) yarışları GERÇEK SQL Server'da, RCSI açık (S3a planı Görev 17, Karar 2, 3, 6; tasarım
/// §3 "Jeton, requestId ve 409", §2.5): InMemory işlem, uygulama kilidi, satır kilidi ve tekil indeks uygulamaz. (1) Aynı revizyonla
/// sekiz eşzamanlı "Hayır"dan biri kazanır; öbürleri jetonda düşer ya da satırı kararlı okur, yeniden denemede 409
/// <c>already-decided</c> alır; tek olay. (2) Revizyon aynı, jeton değişmişse (saklama işinin kanıt boşaltması) kayıt bir kez taze
/// satırla yeniden denenir; ikinci çakışmada 409 <c>stale</c>, hiçbir şey yazılmaz. (3) Aynı <c>requestId</c>'li iki istek: ikincisi
/// ilkinin kaydından önce biter, ilki jetonda düşer ve yeniden denemede kendi isteğinin olayını bulur; ikisi de 200 ve aynı yanıt,
/// tek olay. İlkinin commit'i ikincinin iki okuması (satır, olay) arasına düşerse ikinci eski satırı ve ilkinin olayını görür, yine
/// 200 ve ilk yanıt: Karar 6'nın sırasını bu sabitler (ters sırada 409 <c>already-decided</c> alırdı; <see cref="ReplayReadWindow"/>).
/// (4) Aynı IBAN'a iki "Hayır": IBAN durumunun ilk eklemesi tekil indekste (2601) düşer, yeniden deneme var olan satırı
/// işaretler. (5) "Hayır" ile değerlendirmenin son havale yazımı aynı IBAN durumunda çarpışır; iki yönde de ikisi kalır. (6) "Hayır"
/// denmiş havale dekont onayıyla kapanmaz (bağdaştırıcı karar katmanındaki hareketi aday saymaz). Yarışlar sıraya dayanır
/// (<see cref="RaceSaveHook"/>; paylaşımlı karar kilitleri birbirini beklemez); sekiz istek gerçekten eşzamanlıdır, ısınma turu ilk
/// isteğin gecikmesini yarışa sokmaz (<see cref="PanelPaymentDecisionConcurrencyTests"/> deseni). Kimlik, kullanıcı adı, telefon,
/// özet ve istek kimlikleri üretilir. Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelBankTransferDecisionConcurrencyTests : IAsyncLifetime
{
    private const int ParallelAttempts = 8;
    private const string Route = "/api/panel/bank-transfers";
    private const string Platform = "instagram";

    private readonly SqlServerContainerFixture _sql;
    private DecisionApiFactory _factory = null!;

    public PanelBankTransferDecisionConcurrencyTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync() => _factory = new DecisionApiFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Ayni_revizyonla_sekiz_eszamanli_Hayirdan_biri_kazanir()
    {
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var warmup = await AddProposedAsync(s, now.AddHours(-3));
        var target = await AddProposedAsync(s, now.AddHours(-2));
        // İstemciler döngüden önce kurulur: CreateClient gecikmesi istekleri ayırıp yarış penceresini daraltırdı.
        var clients = Enumerable.Range(0, ParallelAttempts).Select(_ => NewClient(s.Jwt)).ToArray();

        // Isınma turu: revizyonu tutmayan "Hayır" (409 stale, yazmaz) yönlendirmeyi, model bağlamayı, işlemi, kilidi ve karar
        // okumalarını JIT eder; ilk isteğin gecikmesi gerçek turu ayırmasın.
        var warm = await Task.WhenAll(clients.Select(c => DeclineAsync(c, warmup.Id, revision: 99)));
        warm.Select(r => r.StatusCode).Should().OnlyContain(code => code == HttpStatusCode.Conflict);

        var responses = await Task.WhenAll(clients.Select(c => DeclineAsync(c, target.Id, revision: 1)));

        responses.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1,
            "aynı revizyonla tek kazanan olmalı; birden çok 200 iki kararın birbirini ezdiği anlamına gelir");
        var losers = responses.Where(r => r.StatusCode != HttpStatusCode.OK).ToList();
        losers.Should().HaveCount(ParallelAttempts - 1);
        foreach (var loser in losers)
        {
            loser.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var problem = await ProblemAsync(loser);
            problem.GetProperty("title").GetString().Should().Be("already-decided",
                "kaybeden yeniden denemede satırı kararlı bulur; Awaiting değil, başka yerde yanıtlandı");
            (problem.GetProperty("decision").GetString(), problem.GetProperty("decisionRevision").GetInt32())
                .Should().Be(("unmatched", 2));
        }
        var row = await RowAsync(target.Id);
        (row.Decision, row.DecisionRevision).Should().Be((PaymentMatchDecision.Unmatched, 2));
        (await EventsAsync(target.Id)).Should().ContainSingle().Which.Action.Should().Be(BankDecisionActions.Declined);
        (await EventsAsync(warmup.Id)).Should().BeEmpty("ısınma turu yazmaz");
        (await RowAsync(warmup.Id)).DecisionRevision.Should().Be(1);
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("dismiss")]
    [InlineData("restore")]
    public async Task Ayni_revizyonda_UpdatedAt_degisirse_bir_kez_yeniden_dener_ikinci_carpismada_stale(string uc)
    {
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var (from, to, action) = uc switch
        {
            "decline" => (PaymentMatchDecision.Awaiting, PaymentMatchDecision.Unmatched, BankDecisionActions.Declined),
            "dismiss" => (PaymentMatchDecision.Awaiting, PaymentMatchDecision.Dismissed, BankDecisionActions.Dismissed),
            _ => (PaymentMatchDecision.Dismissed, PaymentMatchDecision.Unmatched, BankDecisionActions.Restored),
        };
        var retried = await AddDecidableAsync(s, from, now.AddHours(-2));
        var exhausted = await AddDecidableAsync(s, from, now.AddHours(-1));
        var hook = _factory.Hook;

        // Saklama işinin kanıt boşaltması kararın kaydından önce commit eder: revizyon aynı, jeton ilerler.
        hook.Once(() => ClearEvidenceAsync(retried.Id));
        var once = await DecideAsync(s.Client, retried.Id, uc, revision: 1);

        once.StatusCode.Should().Be(HttpStatusCode.OK, await once.Content.ReadAsStringAsync());
        hook.ConcurrencyFailures.Should().Be(1, "ilk kayıt jetonda düştü, yeniden deneme taze satırda kaydetti");
        var row = await RowAsync(retried.Id);
        (row.Decision, row.DecisionRevision, row.Evidence).Should().Be((to, 2, (string?)null),
            "karar yazıldı; kanıt boşaltması da kaldı");
        (await EventsAsync(retried.Id)).Should().ContainSingle().Which.Action.Should().Be(action);

        var before = await RowAsync(exhausted.Id);
        hook.Always(() => ClearEvidenceAsync(exhausted.Id));
        HttpResponseMessage twice;
        try
        {
            twice = await DecideAsync(s.Client, exhausted.Id, uc, revision: 1);
        }
        finally
        {
            hook.Disarm();
        }

        twice.StatusCode.Should().Be(HttpStatusCode.Conflict, await twice.Content.ReadAsStringAsync());
        (await ProblemAsync(twice)).GetProperty("title").GetString().Should().Be("stale", "iki denemede de jeton çakıştı");
        hook.ConcurrencyFailures.Should().Be(3, "ikinci havalede iki deneme de jetonda düştü");
        (await EventsAsync(exhausted.Id)).Should().BeEmpty("hiçbir şey yazılmaz");
        (await RowAsync(exhausted.Id)).Should().BeEquivalentTo(before,
            o => o.Excluding(m => m.Evidence).Excluding(m => m.UpdatedAt).Excluding(m => m.BankTransaction),
            "satır aynı: yalnız kanıt boşaltması yazıldı");
    }

    [Fact]
    public async Task Ayni_requestIdli_iki_eszamanli_Hayir_ikisi_de_200_tek_Declined()
    {
        var s = await SeedAsync();
        var tx = await AddProposedAsync(s, DateTimeOffset.UtcNow.AddHours(-1));
        var requestId = Guid.NewGuid();
        var replay = NewClient(s.Jwt);
        HttpResponseMessage? second = null;
        var firedOnDecline = false;
        _factory.Hook.Once(async saving =>
        {
            firedOnDecline = saving.ChangeTracker.Entries<BankDecisionEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.Action == BankDecisionActions.Declined);
            // WPF'in dayanıklılık katmanı aynı POST'u yineler; yineleme ilkinin kaydından önce biter.
            second = await DeclineAsync(replay, tx.Id, revision: 1, requestId);
        });

        var first = await DeclineAsync(s.Client, tx.Id, revision: 1, requestId);

        firedOnDecline.Should().BeTrue("kanca ilk isteğin karar kaydında tetiklenmeli");
        second.Should().NotBeNull();
        second!.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        first.StatusCode.Should().Be(HttpStatusCode.OK,
            "ilk istek jetonda düştü, yeniden denemede kendi isteğinin olayını buldu: " + await first.Content.ReadAsStringAsync());
        _factory.Hook.ConcurrencyFailures.Should().Be(1, "ilkinin kaydı satırın jetonunda düştü");
        var expected = new BankDecisionResultDto("unmatched", 2);
        (await first.Content.ReadFromJsonAsync<BankDecisionResultDto>()).Should().Be(expected);
        (await second.Content.ReadFromJsonAsync<BankDecisionResultDto>()).Should().Be(expected, "ikisi de ilk yanıtı alır");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.DecisionRevision).Should().Be((PaymentMatchDecision.Unmatched, 2));
        (await EventsAsync(tx.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.Declined,
            RequestId = (Guid?)requestId,
        });
    }

    /// <summary>Karar 6'nın sırası (önce satır, sonra bu isteğin olayı): yinelenen istek ilkinin commit'ini iki okuması arasında
    /// görür. İlk istek kaydının başında tutulur (satırı ve olayı henüz yazılmadı); yineleme kararın iki okumasından birincisini
    /// bitirir, ikincisinin önünde durur (<see cref="ReplayReadWindow"/>, okuma sırasına bakmaz); ilk istek yazar ve commit eder,
    /// yineleme öbür okumayı ancak ondan sonra yapar. Satır önce okunduğu için yineleme eski satırı ve ilkinin olayını görür: 200 ve
    /// ilk yanıt, hiçbir şey yazmaz. Sıra ters olsaydı olayı göremez, kararlı satırı görür ve kendi yanıtına 409
    /// <c>already-decided</c> alırdı.</summary>
    [Fact]
    public async Task Ayni_requestIdli_ikinci_Hayir_ilkinin_commitini_iki_okuma_arasinda_gorurse_200_ilk_yanit_tek_Declined()
    {
        var s = await SeedAsync();
        var tx = await AddProposedAsync(s, DateTimeOffset.UtcNow.AddHours(-1));
        var requestId = Guid.NewGuid();
        var replay = NewClient(s.Jwt);
        var window = _factory.Window;
        Task<HttpResponseMessage>? second = null;
        var firedOnDecline = false;
        _factory.Hook.Once(async saving =>
        {
            firedOnDecline = saving.ChangeTracker.Entries<BankDecisionEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.Action == BankDecisionActions.Declined);
            // WPF'in dayanıklılık katmanı aynı POST'u yineler. İlki ancak yineleme iki okumasının arasına varınca yazar (yineleme
            // oraya varmadan biterse de bırakılır; iddialar düşer).
            window.Arm(saving, tx.Id, requestId);
            second = DeclineAsync(replay, tx.Id, revision: 1, requestId);
            await Task.WhenAny(window.BetweenReads, second);
        });

        var first = await DeclineAsync(s.Client, tx.Id, revision: 1, requestId);
        // İlk istek commit etmeden bittiyse yineleme pencerede asılı kalmasın.
        window.Release();
        second.Should().NotBeNull("kanca ilk isteğin kaydında tetiklenmeli");
        var replayed = await second!;
        window.Disarm();

        firedOnDecline.Should().BeTrue("kanca ilk isteğin karar kaydında tetiklenmeli");
        window.SecondReadAfterCommit.Should().BeTrue("ilkinin commit'i yinelemenin iki okuması arasına düşmeli");
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        replayed.StatusCode.Should().Be(HttpStatusCode.OK,
            "yineleme satırı commit'ten önce, kendi isteğinin olayını sonra okudu; kendi yanıtına 409 almaz: "
            + await replayed.Content.ReadAsStringAsync());
        var expected = new BankDecisionResultDto("unmatched", 2);
        (await first.Content.ReadFromJsonAsync<BankDecisionResultDto>()).Should().Be(expected);
        (await replayed.Content.ReadFromJsonAsync<BankDecisionResultDto>()).Should().Be(expected, "ikisi de ilk yanıtı alır");
        _factory.Hook.ConcurrencyFailures.Should().Be(0, "ilkinin kaydı çakışmadı; yineleme yazmaya hiç girişmedi");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.DecisionRevision).Should().Be((PaymentMatchDecision.Unmatched, 2));
        (await EventsAsync(tx.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.Declined,
            RequestId = (Guid?)requestId,
        });
    }

    [Fact]
    public async Task Ayni_IBANa_eszamanli_iki_Hayir_tek_BankIbanState_yazar()
    {
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var hash = NewHash();
        var older = await AddProposedAsync(s, now.AddHours(-3), hash, supportedByIban: true);
        var newer = await AddProposedAsync(s, now.AddHours(-1), hash, supportedByIban: true);
        var rival = NewClient(s.Jwt);
        HttpResponseMessage? rivalResponse = null;
        var firedOnInsert = false;
        _factory.Hook.Once(async saving =>
        {
            firedOnInsert = saving.ChangeTracker.Entries<BankIbanState>().Any(e => e.State == EntityState.Added);
            rivalResponse = await DeclineAsync(rival, older.Id, revision: 1);
        });

        var response = await DeclineAsync(s.Client, newer.Id, revision: 1);

        firedOnInsert.Should().BeTrue("kanca IBAN durumunu ekleyen kayıtta tetiklenmeli");
        rivalResponse.Should().NotBeNull();
        rivalResponse!.StatusCode.Should().Be(HttpStatusCode.OK, await rivalResponse.Content.ReadAsStringAsync());
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _factory.Failures.Numbers.Should().Equal(new int?[] { 2601 }, "IBAN durumunun tekil indeksi ilk eklemeyi reddetti");
        (await IbanStatesAsync(s.License)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            IbanHash = hash,
            Disputed = true,
            Shared = false,
            LastTransferAt = newer.OccurredAt,
        }, "tek satır; yeniden deneme var olan satırı işaretledi, son havale büyüğü");
        foreach (var tx in new[] { older, newer })
        {
            (await RowAsync(tx.Id)).Decision.Should().Be(PaymentMatchDecision.Unmatched);
            (await EventsAsync(tx.Id)).Should().ContainSingle().Which.Action.Should().Be(BankDecisionActions.Declined);
        }
    }

    [Fact]
    public async Task Hayir_ile_degerlendirmenin_LastTransferAt_yazimi_ayni_satirda_carpisir_ikisi_de_kalir()
    {
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var hook = _factory.Hook;

        // (a) Gelen havalenin değerlendirmesi "Hayır"ın kaydından önce commit eder: "Hayır" IBAN durumunun jetonunda düşer, yeniden
        // deneme taze satırı işaretler; değerlendirmenin son havalesi kalır.
        var hashA = NewHash();
        await AddIbanStateAsync(s.License, hashA, now.AddDays(-10));
        var declinedA = await AddProposedAsync(s, now.AddHours(-3), hashA, supportedByIban: true);
        var incomingA = await AddIncomingAsync(s.License, now.AddHours(-1), hashA);
        BankEvaluationOutcome? evaluatedA = null;
        var firedOnDecline = false;
        hook.Once(async saving =>
        {
            firedOnDecline = saving.ChangeTracker.Entries<BankDecisionEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.Action == BankDecisionActions.Declined);
            evaluatedA = await EvaluateAsync(incomingA);
        });

        var declineA = await DeclineAsync(s.Client, declinedA.Id, revision: 1);

        firedOnDecline.Should().BeTrue("kanca 'Hayır'ın kaydında tetiklenmeli");
        declineA.StatusCode.Should().Be(HttpStatusCode.OK, await declineA.Content.ReadAsStringAsync());
        evaluatedA.Should().Be(BankEvaluationOutcome.Unmatched, "değerlendirme karar yolunda koştu ve kaydetti");
        hook.ConcurrencyFailures.Should().Be(1, "'Hayır'ın kaydı IBAN durumunun jetonunda düştü");
        (await IbanStatesAsync(s.License)).Single(x => x.IbanHash == hashA).Should().BeEquivalentTo(
            new { Disputed = true, LastTransferAt = incomingA.OccurredAt },
            "ikisi de kalır: değerlendirmenin son havalesi ve 'Hayır'ın itirazı");

        // (b) "Hayır" değerlendirmenin kaydından önce commit eder: değerlendirme jetonda düşer, yeniden deneme itirazı korur ve son
        // havaleyi ilerletir.
        var hashB = NewHash();
        await AddIbanStateAsync(s.License, hashB, now.AddDays(-10));
        var declinedB = await AddProposedAsync(s, now.AddHours(-3), hashB, supportedByIban: true);
        var incomingB = await AddIncomingAsync(s.License, now.AddHours(-1), hashB);
        var rival = NewClient(s.Jwt);
        HttpResponseMessage? declineB = null;
        var firedOnEvaluation = false;
        hook.Once(async saving =>
        {
            firedOnEvaluation = saving.ChangeTracker.Entries<BankDecisionEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.Action == BankDecisionActions.Evaluated);
            declineB = await DeclineAsync(rival, declinedB.Id, revision: 1);
        });

        var evaluatedB = await EvaluateAsync(incomingB);

        firedOnEvaluation.Should().BeTrue("kanca değerlendirmenin kaydında tetiklenmeli");
        declineB.Should().NotBeNull();
        declineB!.StatusCode.Should().Be(HttpStatusCode.OK, await declineB.Content.ReadAsStringAsync());
        evaluatedB.Should().Be(BankEvaluationOutcome.Unmatched, "değerlendirmenin yeniden denemesi kaydetti");
        hook.ConcurrencyFailures.Should().Be(2, "değerlendirmenin kaydı IBAN durumunun jetonunda düştü");
        (await IbanStatesAsync(s.License)).Single(x => x.IbanHash == hashB).Should().BeEquivalentTo(
            new { Disputed = true, LastTransferAt = incomingB.OccurredAt },
            "ikisi de kalır: 'Hayır'ın itirazı ve değerlendirmenin son havalesi");
    }

    [Fact]
    public async Task Hayir_denmis_havale_dekont_onayiyla_kapanmaz()
    {
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var tx = await AddProposedAsync(s, now.AddHours(-2), amount: 450m);
        var declined = await DeclineAsync(s.Client, tx.Id, revision: 1);
        declined.StatusCode.Should().Be(HttpStatusCode.OK, await declined.Content.ReadAsStringAsync());
        var receipt = await AddReceiptAsync(s, 450m, tx.OccurredAt.AddMinutes(10));
        // Kontrol: karar katmanına girmemiş aynı biçimli havaleye dekont bağlanır (kurulum bağlanabilir bir dekont kurar). Onay işi
        // enabled lisansta Since'ten yeni adaya yalnız doğrulanmış bağı kurar (S3b planı Karar 12): kontrolün dekontunun gönderen adı
        // havalenin açıklamasında geçer.
        var payer = $"Alici {Letters(8)}";
        var control = await AddIncomingAsync(s.License, now.AddHours(-1), hash: null, amount: 470m, description: $"EFT GELEN {payer}");
        var controlReceipt = await AddReceiptAsync(s, 470m, control.OccurredAt.AddMinutes(10), payer);

        await ApproveAsync(receipt);
        await ApproveAsync(controlReceipt);

        (await RowAsync(control.Id)).PaymentId.Should().Be(controlReceipt.Id,
            "ön koşul: karar katmanına girmemiş, doğrulanmış tek adaya dekont bağlanır (iş kararla kapatır)");
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Unmatched,
            DecisionRevision = 2,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
        }, "'Hayır' denmiş havale dekont onayıyla kapanmaz: bağdaştırıcı karar katmanındaki hareketi aday saymaz");
        var gap = await WithDbAsync(db => db.PaymentMatchGaps.AsNoTracking().SingleAsync(g => g.PaymentId == receipt.Id));
        (gap.Reason, gap.ResolvedAt, gap.ResolvedBankTransactionId).Should().Be(
            (PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null, (Guid?)null), "dekont gap'e düşer");
        (await EventsAsync(tx.Id)).Select(e => e.Action).Should().Equal(BankDecisionActions.Declined);
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Seeded(HttpClient Client, string Jwt, Guid License, Guid Customer, Guid Shopper);

    /// <summary>Kiracı (oturumu açık istemci), <c>enabled</c> banka lisansı (bayrak açık, <c>Since</c> üç gün önce, eşleştirmeye açık
    /// bağlantı), bir müşteri ve onun shopper bağlantısı; kapının gerçek hâli ön koşul olarak iddia edilir.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var (client, tenant, jwt) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var license = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var shopper = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = license, CustomerId = tenant, LicenseKey = $"bd-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-3),
            });
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = license, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = customer, LicenseId = license, Platform = Platform, Username = $"alici_{Letters(10)}", UpdatedAt = now,
            });
            db.Shoppers.Add(new OrderDeck.LicenseServer.Domain.Shopper
            {
                Id = shopper, FullName = $"Alici {Letters(6)}", Phone = TestPhone.NewE164(), Address = "-", CreatedAt = now,
                UpdatedAt = now,
            });
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper, LicenseId = license, Platform = Platform, Username = $"u_{shopper:N}",
                WpfCustomerId = customer, JoinedAt = now,
            });
            await db.SaveChangesAsync();
        });
        using (var scope = _factory.Services.CreateScope())
            (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license,
                    scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value, CancellationToken.None)).State
                .Should().Be(BankQuestionState.Enabled, "ön koşul: karar uçları yalnız enabled'da yazar");
        return new Seeded(client, jwt, license, customer, shopper);
    }

    private static string Letters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Üretilmiş IBAN özeti (64 hex).</summary>
    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    private HttpClient NewClient(string jwt)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    /// <summary>Karar ucu geçerli gövdeyle: istek kimliği verilmezse üretilir, dismiss'in gerekçesi <c>own-transfer</c>.</summary>
    private static Task<HttpResponseMessage> DecideAsync(HttpClient client, Guid txId, string uc, int revision,
        Guid? requestId = null) =>
        client.PostAsJsonAsync<object>($"{Route}/{txId}/{uc}", uc == "dismiss"
            ? new { reason = "own-transfer", decisionRevision = revision, requestId = requestId ?? Guid.NewGuid() }
            : new { decisionRevision = revision, requestId = requestId ?? Guid.NewGuid() });

    private static Task<HttpResponseMessage> DeclineAsync(HttpClient client, Guid txId, int revision, Guid? requestId = null) =>
        DecideAsync(client, txId, "decline", revision, requestId);

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage resp)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    /// <summary>Gelen hareket (kaydeder), satırsız; özet verilirse geçerli IBAN'dan. Açıklama verilmezse üretilir.</summary>
    private async Task<BankTransaction> AddIncomingAsync(Guid license, DateTimeOffset occurredAt, string? hash,
        decimal amount = 300m, string? description = null)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = description ?? $"EFT GELEN {Letters(6)}", TransactionCode = "FT",
            FetchedAt = occurredAt,
            CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
        };
        await WithDbAsync(async db =>
        {
            db.BankTransactions.Add(tx);
            await db.SaveChangesAsync();
        });
        return tx;
    }

    /// <summary>Karar katmanındaki havale (kaydeder): müşteriye öneriyle, revizyon 1, kanıtı dolu; IBAN destekliyse katman IBAN
    /// hafızası. Kapatılmış satır <c>refund</c> gerekçelidir.</summary>
    private async Task<BankTransaction> AddDecidableAsync(Seeded s, PaymentMatchDecision decision, DateTimeOffset occurredAt,
        string? hash = null, bool supportedByIban = false, decimal amount = 450m)
    {
        var tx = await AddIncomingAsync(s.License, occurredAt, hash, amount);
        await WithDbAsync(async db =>
        {
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = s.License, BankTransactionId = tx.Id, ProposedWpfCustomerId = s.Customer,
                Status = PaymentMatchStatus.Proposed,
                Layer = supportedByIban ? PaymentMatchLayer.IbanMemory : PaymentMatchLayer.UsernameInDescription,
                Confidence = 0.9m, Evidence = supportedByIban ? "iban-memory" : "username", SupportedByIbanMemory = supportedByIban,
                Decision = decision, DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink,
                AskReasons = BankAskReasons.Format([BankAskReason.IbanNotConfirmed]),
                DismissReason = decision == PaymentMatchDecision.Dismissed ? BankDismissReason.Refund : null,
                MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
            });
            await db.SaveChangesAsync();
        });
        return tx;
    }

    private Task<BankTransaction> AddProposedAsync(Seeded s, DateTimeOffset occurredAt, string? hash = null,
        bool supportedByIban = false, decimal amount = 450m) =>
        AddDecidableAsync(s, PaymentMatchDecision.Awaiting, occurredAt, hash, supportedByIban, amount);

    /// <summary>IBAN durumu (kaydeder): paylaşılmamış, itirazsız.</summary>
    private Task AddIbanStateAsync(Guid license, string hash, DateTimeOffset lastTransferAt) =>
        WithDbAsync(async db =>
        {
            db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = license, IbanHash = hash, LastTransferAt = lastTransferAt, UpdatedAt = lastTransferAt,
            });
            await db.SaveChangesAsync();
        });

    /// <summary>Müşterinin shopper'ından onaylı dekont (kaydeder); gönderen adı verilmezse boş.</summary>
    private async Task<Payment> AddReceiptAsync(Seeded s, decimal amount, DateTimeOffset paidAt, string payerName = "")
    {
        var now = DateTimeOffset.UtcNow;
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = s.License, ShopperId = s.Shopper, WpfCustomerId = s.Customer, PayerName = payerName,
            Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved,
            ApprovedAt = now, CreatedAt = now, UpdatedAt = now,
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>Dekont onayının bağdaştırma işi, kendi kapsamında, üretimin DI'ından (<see cref="PaymentMatchReconcileJob"/>, S3b planı
    /// Görev 11: <c>enabled</c> lisansta <c>Since</c>'ten yeni tek adayda karar servisi, öbür hâllerde gölge yolu).</summary>
    private async Task ApproveAsync(Payment receipt)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentMatchReconcileJob>()
            .RunAsync(receipt.Id, CancellationToken.None);
    }

    /// <summary>Havalenin değerlendirmesi, üretimin grafiğiyle kendi kapsamında (sink yüzeyi).</summary>
    private async Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>()
            .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
    }

    /// <summary>Saklama işinin kanıt boşaltması (<c>BankDataRetentionJob</c> 4. adımı): kanıt boşalır, jeton ilerler, revizyon
    /// aynı kalır. Kendi bağlamında, hemen commit eder.</summary>
    private Task ClearEvidenceAsync(Guid txId) =>
        WithDbAsync(async db =>
        {
            var row = await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == txId);
            row.Evidence = null;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });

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

    private Task<PaymentMatch> RowAsync(Guid txId) =>
        WithDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId));

    private Task<List<BankDecisionEvent>> EventsAsync(Guid txId) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking().Where(e => e.TxId == txId).OrderBy(e => e.CreatedAt).ToListAsync());

    private Task<List<BankIbanState>> IbanStatesAsync(Guid license) =>
        WithDbAsync(db => db.BankIbanStates.AsNoTracking().Where(x => x.LicenseId == license).ToListAsync());

    /// <summary><see cref="RelationalApiFactory"/> + paylaşılan yarış kancası, düşen kayıtların SQL Server hata numaraları ve
    /// yinelenen isteğin okuma penceresi.</summary>
    private sealed class DecisionApiFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public RaceSaveHook Hook { get; } = new();

        public FailedSaves Failures { get; } = new();

        public ReplayReadWindow Window { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) =>
            opt.AddInterceptors(Hook, Failures, Window);
    }

    /// <summary>
    /// Karar 6'nın penceresi: <see cref="Arm"/>'dan sonra ilk istek DIŞINDAKİ bağlamın, kararın iki okumasından (hareketin satırı,
    /// bu istek kimliğinin olayı) İKİNCİSİNİ ilk isteğin işlemi commit edene dek bekletir. Okuma sırasına bakmaz: hangisi önce gelirse
    /// commit'ten önce, öbürü commit'ten sonra koşar; sıra ters çevrilse test düşer. Commit'i yalnız ilk isteğin bağlamı işaretler.
    /// Kurulmamışken her komutu olduğu gibi geçirir.
    /// </summary>
    private sealed class ReplayReadWindow : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private readonly TaskCompletionSource _between = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DbContext? _first;
        private Guid _txId;
        private Guid _requestId;
        private int _reads;
        private int _committedByFirst;
        private int _secondReadAfterCommit;

        /// <summary>Yineleme birinci okumasını bitirdi, ikincisinin önünde bekliyor.</summary>
        public Task BetweenReads => _between.Task;

        /// <summary>Yinelemenin ikinci okuması ilk isteğin commit'inden sonra koştu (güvenlik bırakmasından sonra değil).</summary>
        public bool SecondReadAfterCommit => Volatile.Read(ref _secondReadAfterCommit) == 1;

        /// <summary>Pencereyi kurar: <paramref name="first"/> kaydı tutulan ilk isteğin bağlamı.</summary>
        public void Arm(DbContext first, Guid txId, Guid requestId)
        {
            _txId = txId;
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

        /// <summary>Kararın iki okumasından biri: hareketin satırı (hareket Id'si parametresiyle) ya da bu istek kimliğinin olayı.</summary>
        private bool IsDecisionRead(DbCommand command) =>
            (command.CommandText.Contains("FROM [PaymentMatches]", StringComparison.Ordinal) && Carries(command, _txId))
            || (command.CommandText.Contains("FROM [BankDecisionEvents]", StringComparison.Ordinal) && Carries(command, _requestId));

        private static bool Carries(DbCommand command, Guid value) =>
            command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid id && id == value);
    }

    /// <summary>Düşen kayıtların SQL Server hata numaraları, eşzamanlı isteklerden (jeton çakışması bu olaya uğramaz).</summary>
    private sealed class FailedSaves : SaveChangesInterceptor
    {
        private readonly ConcurrentQueue<int?> _numbers = new();

        public IReadOnlyList<int?> Numbers => _numbers.ToArray();

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            _numbers.Enqueue((eventData.Exception.InnerException as SqlException)?.Number);
            return Task.CompletedTask;
        }
    }
}
