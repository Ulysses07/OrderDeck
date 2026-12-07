using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// "Evet"in (<c>POST /api/panel/bank-transfers/{id}/confirm</c>) çapraz yarışları GERÇEK SQL Server'da, RCSI açık (banka havalesi
/// spec'i 2026-10-10 §2.3, §2.5, §3 "Jeton, requestId ve 409", §4.1, §4.2, §4.4, §5.3, §9; S3b planı Görev 17, Karar 2, 4, 8, 9, 11,
/// 24; Review Focus 1, 2, 4): InMemory işlem, uygulama kilidi, satır sürümlü okuma ve tekil indeks uygulamaz. Hakemler satır jetonları
/// (<see cref="PaymentMatch.UpdatedAt"/>, <see cref="Payment.Status"/>, <see cref="PaymentRequestRecord.Version"/>,
/// <see cref="BankIbanState.UpdatedAt"/>) ve tekil indekslerdir (hareket başına tek satır, filtreli <c>PaymentId</c>,
/// <c>(LicenseId, ReferansNo)</c>, <c>(LicenseId, IbanHash)</c>); kaybeden iskeletin temiz izleyiciyle tek yeniden denemesinde taze
/// okumayla karar verir. (1) Aynı borca iki "Evet": aynı kayıtta ya da aynı kapsamın iki kaydında, kapsamın kayıt jetonu tek tahsis
/// bırakır. (2) Aynı havaleye iki bilgisayardan aynı anda "Evet": tek banka satırı, kaybeden 409 <c>already-decided</c>. (3) Aynı
/// <c>requestId</c>'li iki "Evet": ikisi de 200 ve aynı yanıt, tek ödeme. (4) "Evet" ile "Hayır" aynı IBAN durumunda: ikisi de kalır,
/// <c>Disputed</c>'ı son yazan belirler, <c>Shared</c> kaybolmaz. (5) İki kişiye eşzamanlı "Evet": rakip, durum satırı okunduktan sonra
/// commit eder; satır yokken tekil indeks (2601), varken jeton düşürür, yeniden deneme taze kişi sayımıyla <c>Shared</c> yazar; "Evet"in
/// yeniden değerlendirme tetiği (Karar 24) aynı özetin eşleşmeyen satırını soruya döndürür. (6) <c>finish</c> ile "Evet" kayıt jetonunda,
/// iki sırada. (7) Dekont tahsisi ile "Evet" aynı istekte, iki sırada. (8) Bekleyen dekontta "Bu dekontu onayla" ile panelin dekont
/// onayı <c>Payment.Status</c> jetonunda ve <c>PaymentId</c> tekilinde. (9) Eşleşmeyen satırın yeniden değerlendirmesi ile "Evet", iki
/// sırada. Gölge sıfırlamasının uçuştaki "Evet"i beklemesi <see cref="Services.Bank.ObifinConnectionServiceConcurrencyTests"/>'te;
/// geri almanın "Aynı ödeme" ile sırası (<c>Geri_alma_ile_Ayni_odeme_sirali</c>) ve tahsis geri almasının "Evet"le yarışı
/// (<c>Tahsis_geri_almasi_ile_Evet_tek_kazanan</c>) <see cref="PanelBankTransferRevertConcurrencyTests"/> ve
/// <see cref="Services.Bank.ReceiptBankInteractionRelationalTests"/>'te; rakibi IBAN durumu okunmadan önce commit eden sıra
/// <see cref="Services.Bank.BankConfirmIbanStateRelationalTests"/>'te.
/// <para>Fabrika <see cref="DecisionApiFactory"/>: <see cref="RelationalApiFactory"/> + ortak yarış kancaları
/// (<see cref="RaceSaveHook"/>, <see cref="ReadQueryHook"/>) ve düşen kayıtların numaraları (<see cref="SaveFailureLog"/>); uygulamanın
/// her bağlamına bağlanır, kurulmamışken şeffaftır. Yarışlar sıraya dayanır: rakip istek, kaybedenin kaydından ya da komutundan hemen
/// önce baştan sona koşup commit eder (paylaşımlı karar kilitleri birbirini beklemez); sabit süre yok. Gerçekten eşzamanlı tek test
/// (2) ısınma turuyla başlar (<see cref="PanelBankTransferDecisionConcurrencyTests"/> deseni). Kimlik, kullanıcı adı, özet ve istek
/// kimlikleri üretilir. Testcontainers kullanır; CI ubuntu işinde koşar.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelBankTransferConfirmConcurrencyTests : IAsyncLifetime
{
    private const int Pcs = 2;
    private const string Route = "/api/panel/bank-transfers";
    private const string WpfUserAgent = "OrderDeck-WPF/0.9.14";

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;
    private DecisionApiFactory _factory = null!;

    public PanelBankTransferConfirmConcurrencyTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        _factory = new DecisionApiFactory(_connStr);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>(1) Review Focus 1 (aynı borca çift tahsis yok; tasarım §5.3, §4.2; Karar 8): kişinin 300'lük borcuna iki havale aynı
    /// anda "Evet"le onaylanır. <c>tek-istek</c>: iki "Evet" aynı kaydı seçer. <c>iki-kayit</c>: biri kapsamın teslim kaydını, öbürü aynı
    /// kapsamın daha yeni hatırlatmasını (<c>Unconfirmed</c>; ayrı liste satırı, Karar 8h) seçer. İkinci "Evet" birincinin kaydından
    /// hemen önce baştan sona koşup commit eder ve kapsamın vazgeçilmemiş bütün kayıtlarının jetonunu artırır. Birincinin kaydı kayıt
    /// jetonunda düşer, yeniden denemesi seçtiği kaydın sürümünü değişmiş bulur: 409 <c>stale</c>; banka satırı, tahsis ve olay yok.
    /// Tahsis toplamı kalanı (300) aşmaz. Yalnız seçilen kaydın jetonu artsaydı <c>iki-kayit</c>'ta iki "Evet" de 300 yazardı; jeton hiç
    /// artmasaydı <c>tek-istek</c>'te de.</summary>
    [Theory]
    [InlineData("tek-istek")]
    [InlineData("iki-kayit")]
    public async Task Iki_Evet_tek_istekte_ve_ayni_kapsamin_iki_kaydinda_tek_tahsis(string durum)
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var stream = await AddStreamAsync(s.License, now.AddHours(-9));
        var order = await AddOrderAsync(s.License, s.Customer, stream, 300m);
        var delivered = await AddRecordAsync(s.License, s.Customer, stream, [order], now.AddHours(-8));
        Guid? reminder = durum == "iki-kayit"
            ? await AddRecordAsync(s.License, s.Customer, stream, [order], now.AddHours(-7), PaymentRequestState.Unconfirmed)
            : null;
        var scope = reminder is { } r ? new[] { delivered, r } : new[] { delivered };
        var (firstPick, secondPick) = (delivered, reminder ?? delivered);
        var first = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-3), 300m, proposed: s.Customer);
        var second = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-2), 300m, proposed: s.Customer);
        (await RequestsAsync(s.Client, first.Id, s.Customer)).Rows.Where(x => scope.Contains(x.RecordId))
            .Select(x => (x.RecordId, x.Version, x.Remaining))
            .Should().BeEquivalentTo(scope.Select(id => (id, 1, (decimal?)300m)), "ön koşul: seçilecek kayıtlar listede, sürüm 1, kalan 300");
        HttpResponseMessage? rivalResponse = null;
        var fired = false;
        _factory.Hook.Once(async saving =>
        {
            fired = Adds(saving, BankDecisionActions.Confirmed);
            rivalResponse = await ConfirmAsync(NewClient(s.Jwt), second.Id,
                ConfirmBody(s.Customer, 1, requests: [new RecordToken(secondPick, 1)]));
        });

        var response = await ConfirmAsync(s.Client, first.Id, ConfirmBody(s.Customer, 1, requests: [new RecordToken(firstPick, 1)]));

        fired.Should().BeTrue("kanca birinci Evet'in kaydında tetiklenmeli");
        rivalResponse.Should().NotBeNull();
        rivalResponse!.StatusCode.Should().Be(HttpStatusCode.OK, await rivalResponse.Content.ReadAsStringAsync());
        await ShouldBeConflictAsync(response, "stale", "birincinin okuduğu kayıt sürümü değişti: bayat ekran tahsis yazmaz");
        _factory.Hook.ConcurrencyFailures.Should().Be(1, "birincinin kaydı kayıt jetonunda düştü");
        (await BankPaymentsOfAsync(first.Id)).Should().BeEmpty("kaybeden Evet ödeme yazmaz");
        (await EventsAsync(first.Id)).Should().BeEmpty("kaybeden Evet olay yazmaz");
        (await RowAsync(first.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1, PaymentId = (Guid?)null,
        });
        var winner = (await BankPaymentsOfAsync(second.Id)).Should().ContainSingle("kazananın banka satırı").Subject;
        var allocations = (await AllocationsOfRecordsAsync(scope)).Where(a => a.ReversedAt is null).ToList();
        allocations.Sum(a => a.Amount).Should().BeLessThanOrEqualTo(300m, "tahsis toplamı kalanı aşmaz");
        allocations.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            ExpectationId = secondPick, PaymentId = winner.Id, Amount = 300m,
        }, "tek tahsis kazananın");
        (await VersionsAsync(scope)).Should().OnlyContain(v => v == 2, "kapsamın jetonunu yalnız kazanan artırdı");
    }

    /// <summary>(2) Aynı havaleye iki bilgisayardan aynı anda "Evet" (tasarım §9: aynı anda iki basışta ikincisi 409 alır; §2.3:
    /// ReferansNo çift onaya karşı koruma değildir, koruma <c>Decision</c> jetonu ve hareket başına tek satırdır): iki istek gerçekten
    /// eşzamanlı, ayrı istek kimlikleriyle, aynı revizyonla. Biri yazar (200); öbürü satırın jetonunda, aynı <c>bank:{tx:N}:1</c>'in
    /// tekilinde ya da kilitlenmede düşer ve yeniden denemede satırı kararlı bulur: 409 <c>already-decided</c> (<c>approved</c>, 2). Tek
    /// banka satırı, tek <c>Confirmed</c> olayı, tek kargo adımı. İstekler ayrılsa da (ikincisi birincinin commit'inden sonra okusa da)
    /// sonuç aynıdır; ısınma turu (revizyonu tutmayan iki "Evet": 409 <c>stale</c>, yazmaz) yönlendirmeyi, model bağlamayı, işlemi,
    /// kilidi ve karar okumalarını JIT eder, ilk isteğin gecikmesi gerçek turu ayırmasın.</summary>
    [Fact]
    public async Task Iki_PCden_ayni_anda_Evet_tek_odeme()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var warmup = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-3), 450m, proposed: s.Customer);
        var target = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-2), 470m, proposed: s.Customer);
        // İstemciler önceden kurulur: CreateClient gecikmesi istekleri ayırıp yarış penceresini daraltırdı.
        var clients = Enumerable.Range(0, Pcs).Select(_ => NewClient(s.Jwt)).ToArray();

        var warm = await Task.WhenAll(clients.Select(c => ConfirmAsync(c, warmup.Id, ConfirmBody(s.Customer, revision: 99))));
        foreach (var w in warm) await ShouldBeConflictAsync(w, "stale", "ısınma turu: Awaiting'de eski revizyon");
        (await BankPaymentsOfAsync(warmup.Id)).Should().BeEmpty("ısınma turu yazmaz");

        var responses = await Task.WhenAll(clients.Select(c => ConfirmAsync(c, target.Id, ConfirmBody(s.Customer, revision: 1))));

        responses.Count(x => x.StatusCode == HttpStatusCode.OK).Should().Be(1, "aynı revizyonla tek kazanan");
        var problem = await ShouldBeConflictAsync(responses.Single(x => x.StatusCode != HttpStatusCode.OK), "already-decided",
            "kaybeden satırı kararlı buldu: başka yerde yanıtlandı");
        (problem.GetProperty("decision").GetString(), problem.GetProperty("decisionRevision").GetInt32())
            .Should().Be(("approved", 2));
        var bank = (await BankPaymentsOfAsync(target.Id)).Should().ContainSingle("tek banka satırı").Subject;
        bank.ReferansNo.Should().Be($"bank:{target.Id:N}:1");
        (await RowAsync(target.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Approved, DecisionRevision = 2, PaymentId = (Guid?)bank.Id,
        });
        (await EventsAsync(target.Id)).Should().ContainSingle().Which.Action.Should().Be(BankDecisionActions.Confirmed);
        (await StepsAsync(bank.Id)).Should().ContainSingle("tek kargo adımı");
    }

    /// <summary>(3) Aynı <c>requestId</c>'li iki "Evet" (WPF'in dayanıklılık katmanı aynı POST'u yineler; tasarım §3, S3a Karar 6, S3b
    /// Karar 5): yineleme ilkinin kaydından önce baştan sona koşup commit eder. İlkinin kaydı satırın jetonunda düşer, yeniden denemesi
    /// önce satırı sonra kendi isteğinin olayını okur, olayı bulur: 200 ve ilk yanıt (<c>approved</c>, 2), hiçbir şey yazmaz. Tek banka
    /// satırı, tek <c>Confirmed</c> olayı (istek kimliğiyle).</summary>
    [Fact]
    public async Task Ayni_requestIdli_iki_eszamanli_Evet_ikisi_de_200_tek_odeme()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var tx = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1), 450m,
            proposed: s.Customer);
        var requestId = Guid.NewGuid();
        HttpResponseMessage? second = null;
        var fired = false;
        _factory.Hook.Once(async saving =>
        {
            fired = Adds(saving, BankDecisionActions.Confirmed);
            second = await ConfirmAsync(NewClient(s.Jwt), tx.Id, ConfirmBody(s.Customer, 1, requestId));
        });

        var first = await ConfirmAsync(s.Client, tx.Id, ConfirmBody(s.Customer, 1, requestId));

        fired.Should().BeTrue("kanca ilk Evet'in kaydında tetiklenmeli");
        second.Should().NotBeNull();
        second!.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        first.StatusCode.Should().Be(HttpStatusCode.OK,
            "ilk istek jetonda düştü, yeniden denemede kendi isteğinin olayını buldu: " + await first.Content.ReadAsStringAsync());
        _factory.Hook.ConcurrencyFailures.Should().Be(1, "ilkinin kaydı satırın jetonunda düştü");
        var expected = new BankDecisionResultDto("approved", 2);
        (await first.Content.ReadFromJsonAsync<BankDecisionResultDto>()).Should().Be(expected);
        (await second.Content.ReadFromJsonAsync<BankDecisionResultDto>()).Should().Be(expected, "ikisi de ilk yanıtı alır");
        var bank = (await BankPaymentsOfAsync(tx.Id)).Should().ContainSingle("tek ödeme").Subject;
        (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Approved, DecisionRevision = 2, PaymentId = (Guid?)bank.Id,
        });
        (await EventsAsync(tx.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.Confirmed, RequestId = (Guid?)requestId, PaymentId = (Guid?)bank.Id,
        });
    }

    /// <summary>(4) "Evet" ile "Hayır" aynı IBAN durumunda (tasarım §2.5; Karar 2): özet iki kişiye <c>BankConfirm</c>'le bağlı
    /// (<c>Shared</c>), itirazsız. "Evet" birinci kişinin çiftini tazeler (öğretir: durumu yazar, <c>UpdatedAt</c> zorunlu), "Hayır" IBAN
    /// destekli öneriyi reddeder (<c>Disputed</c>). İki sırada da ikisi kalır, durumun jetonu kaybedeni yeniden kurar: <c>hayir-once</c>'de
    /// "Evet" son yazar, <c>Disputed</c> kalkar; <c>evet-once</c>'de "Hayır" son yazar, <c>Disputed</c> kalır. <c>Shared</c> ikisinde de
    /// kalır. "Evet" durum satırını değeri değişmese de yazmasaydı <c>hayir-once</c>'de kaydı jetona hiç uğramaz, son yazan olduğu hâlde
    /// itiraz kalırdı.</summary>
    [Fact]
    public async Task Evet_ile_Hayir_ayni_IBANda_ikisi_de_kalir_son_yazan_belirler()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        foreach (var sira in new[] { "hayir-once", "evet-once" })
        {
            var now = DateTimeOffset.UtcNow;
            var hash = NewHash();
            await AddBondAsync(s.License, s.Customer, hash, IbanMemorySource.BankConfirm, now.AddDays(-5));
            await AddBondAsync(s.License, s.Other, hash, IbanMemorySource.BankConfirm, now.AddDays(-4));
            await AddIbanStateAsync(s.License, hash, disputed: false, shared: true, lastTransferAt: now);
            var confirmed = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-3), 450m,
                proposed: s.Customer, hash: hash);
            var declined = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-2), 470m,
                proposed: s.Other, hash: hash, supportedByIban: true);
            var failures = _factory.Hook.ConcurrencyFailures;
            HttpResponseMessage? rival = null;
            HttpResponseMessage response;
            var fired = false;
            if (sira == "hayir-once")
            {
                _factory.Hook.Once(async saving =>
                {
                    fired = Adds(saving, BankDecisionActions.Confirmed);
                    rival = await DeclineAsync(NewClient(s.Jwt), declined.Id, revision: 1);
                });
                response = await ConfirmAsync(s.Client, confirmed.Id, ConfirmBody(s.Customer, 1));
            }
            else
            {
                _factory.Hook.Once(async saving =>
                {
                    fired = Adds(saving, BankDecisionActions.Declined);
                    rival = await ConfirmAsync(NewClient(s.Jwt), confirmed.Id, ConfirmBody(s.Customer, 1));
                });
                response = await DeclineAsync(s.Client, declined.Id, revision: 1);
            }

            fired.Should().BeTrue($"{sira}: kanca kaybedenin kaydında tetiklenmeli");
            rival.Should().NotBeNull(sira);
            rival!.StatusCode.Should().Be(HttpStatusCode.OK, $"{sira}: {await rival.Content.ReadAsStringAsync()}");
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"{sira}: {await response.Content.ReadAsStringAsync()}");
            _factory.Hook.ConcurrencyFailures.Should().Be(failures + 1, $"{sira}: kaybedenin kaydı IBAN durumunun jetonunda düştü");
            (await RowAsync(confirmed.Id)).Decision.Should().Be(PaymentMatchDecision.Approved, $"{sira}: Evet kalır");
            (await RowAsync(declined.Id)).Decision.Should().Be(PaymentMatchDecision.Unmatched, $"{sira}: Hayır kalır");
            (await IbanStateAsync(s.License, hash)).Should().BeEquivalentTo(
                new { Disputed = sira == "evet-once", Shared = true }, $"{sira}: Disputed'ı son yazan belirler, Shared kaybolmaz");
        }
    }

    /// <summary>(5) Review Focus 4 (tasarım §2.5: <c>Shared</c> iki farklı kişi için onaylanınca; Karar 2): aynı özetten iki havale iki
    /// ayrı kişiye aynı anda "Evet"le onaylanır. Rakip (birinci kişi), ikinci "Evet" IBAN durumu satırını ve kişi sayımını okuduktan
    /// SONRA, kaydından hemen önce baştan sona koşup commit eder: kendi sayımında yalnız kendisi vardır, <c>Shared</c> yazmaz. İkincinin
    /// sayımı da rakibin çiftini görmedi; kaydı durum satırı yokken tekil indekste (2601), varken satırın jetonunda düşer (durum her
    /// öğretimde yazılır), yeniden deneme taze sayımla iki kişi görür: <c>Shared</c>, <c>Disputed</c> yok, iki <c>BankConfirm</c> çifti.
    /// Rakibin öbür sırası (durum okumasından önce commit) <see cref="Services.Bank.BankConfirmIbanStateRelationalTests"/>'te. Karar 24'ün
    /// etkisi veritabanından okunur: aynı özetin eşleşmeyen satırı rakibin commit sonrası tetiğiyle soruya döner (<c>Reevaluated</c>,
    /// rakibin yüzeyi). Tetik hatayı uyarı loguna yutar; seçim sorgusu SQL'e çevrilemeseydi sessiz kalırdı.</summary>
    [Fact]
    public async Task Iki_kisiye_eszamanli_Evet_Shared_yazar()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        foreach (var durumSatiriVar in new[] { false, true })
        {
            var arm = durumSatiriVar ? "durum satırı var" : "durum satırı yok";
            var now = DateTimeOffset.UtcNow;
            var hash = NewHash();
            var amount = durumSatiriVar ? 500m : 400m;
            var confirmed = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-3), amount,
                proposed: s.Other, hash: hash);
            var rivalTx = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-2), amount + 10m,
                proposed: s.Customer, hash: hash);
            var unmatched = await AddTransferAsync(s.License, PaymentMatchDecision.Unmatched, now.AddHours(-1), amount + 20m,
                hash: hash);
            if (durumSatiriVar) await AddIbanStateAsync(s.License, hash, disputed: false, shared: false, lastTransferAt: now);
            var concurrency = _factory.Hook.ConcurrencyFailures;
            var failed = _factory.Failures.Numbers.Count;
            HttpResponseMessage? rival = null;
            var fired = false;
            _factory.Hook.Once(async saving =>
            {
                fired = saving.ChangeTracker.Entries<BankIbanState>()
                    .Any(e => e.State == (durumSatiriVar ? EntityState.Modified : EntityState.Added));
                rival = await ConfirmAsync(NewClient(s.Jwt), rivalTx.Id, ConfirmBody(s.Customer, 1));
            });

            var response = await ConfirmAsync(s.Client, confirmed.Id, ConfirmBody(s.Other, 1));

            fired.Should().BeTrue($"{arm}: kanca ikinci Evet'in IBAN durumunu yazan kaydında tetiklenmeli");
            rival.Should().NotBeNull(arm);
            rival!.StatusCode.Should().Be(HttpStatusCode.OK, $"{arm}: {await rival.Content.ReadAsStringAsync()}");
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"{arm}: {await response.Content.ReadAsStringAsync()}");
            if (durumSatiriVar)
                _factory.Hook.ConcurrencyFailures.Should().Be(concurrency + 1, $"{arm}: ikincinin kaydı durumun jetonunda düştü");
            else
                _factory.Failures.Numbers.Skip(failed).Should().Equal(new int?[] { 2601 },
                    $"{arm}: ikincinin durum eklemesi (LicenseId, IbanHash) tekilinde düştü");
            (await BondsAsync(s.License, hash)).Select(m => (m.WpfCustomerId, m.LearnedFrom)).Should().BeEquivalentTo(new[]
            {
                (s.Customer, IbanMemorySource.BankConfirm), (s.Other, IbanMemorySource.BankConfirm),
            }, $"{arm}: iki kişiye BankConfirm çifti");
            (await IbanStateAsync(s.License, hash)).Should().BeEquivalentTo(new { Disputed = false, Shared = true },
                $"{arm}: yeniden deneme taze sayımla iki kişi gördü");
            (await RowAsync(unmatched.Id)).Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 2, ProposedWpfCustomerId = (Guid?)s.Customer,
            }, $"{arm}: Karar 24: rakibin öğrettiği çift aynı özetin eşleşmeyen satırını soruya döndürdü");
            (await EventsAsync(unmatched.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                Action = BankDecisionActions.Reevaluated, Surface = BankDecisionSurface.Panel,
            }, $"{arm}: tetiğin olayı, Evet'in yüzeyiyle");
        }
    }

    /// <summary>(6) Review Focus 1 (tasarım §5.3: kayıt jetonu okuyucunun gördüğü sürümle artar; <c>finish</c> de <c>Version</c>'ı
    /// artırır): kişinin süresi dolmuş, sonucu bilinmeyen kirası (<c>Unconfirmed</c>, sürüm 1) "Evet"le seçilirken WPF onu
    /// <c>delivered</c> bitirir. <c>finish-once</c>: <c>finish</c> "Evet"in kaydından önce commit eder; "Evet"in kaydı kayıt jetonunda
    /// düşer, yeniden denemesi kaydın sürümünü değişmiş bulur: 409 <c>stale</c>, tahsis ve ödeme yok. <c>evet-once</c>: "Evet",
    /// <c>finish</c> kaydı okuduktan sonra, UPDATE'inden hemen önce (<see cref="ReadQueryHook"/>) commit eder; <c>finish</c>'in UPDATE'i
    /// jetonda düşer, kendi yeniden denemesi taze kaydı bitirir (200): ikisi de kalır, jeton iki kez artar.</summary>
    [Theory]
    [InlineData("finish-once")]
    [InlineData("evet-once")]
    public async Task Finish_ile_Evet_jetonda_carpisir_iki_sira(string sira)
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var stream = await AddStreamAsync(s.License, now.AddHours(-9));
        var order = await AddOrderAsync(s.License, s.Customer, stream, 300m);
        var replica = Guid.NewGuid();
        var record = await AddRecordAsync(s.License, s.Customer, stream, [order], now.AddHours(-8), PaymentRequestState.Unconfirmed,
            replica);
        var tx = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-2), 300m, proposed: s.Customer);
        (await RequestsAsync(s.Client, tx.Id, s.Customer)).Rows.Should().ContainSingle(x => x.RecordId == record)
            .Which.Should().BeEquivalentTo(new { Version = 1, Remaining = (decimal?)300m, State = "unconfirmed" },
                "ön koşul: kira listede, sürüm 1");
        var body = ConfirmBody(s.Customer, 1, requests: [new RecordToken(record, 1)]);

        if (sira == "finish-once")
        {
            HttpResponseMessage? finished = null;
            var fired = false;
            _factory.Hook.Once(async saving =>
            {
                fired = Adds(saving, BankDecisionActions.Confirmed);
                finished = await FinishAsync(NewClient(s.Jwt), s.License, record, replica, 300m);
            });

            var confirmed = await ConfirmAsync(s.Client, tx.Id, body);

            fired.Should().BeTrue("kanca Evet'in kaydında tetiklenmeli");
            finished.Should().NotBeNull();
            finished!.StatusCode.Should().Be(HttpStatusCode.OK, await finished.Content.ReadAsStringAsync());
            await ShouldBeConflictAsync(confirmed, "stale", "Evet'in okuduğu kayıt sürümü finish'le değişti");
            (await BankPaymentsOfAsync(tx.Id)).Should().BeEmpty("kaybeden Evet ödeme yazmaz");
            (await AllocationsOfRecordsAsync([record])).Should().BeEmpty("tahsis yok");
            (await RecordAsync(record)).Should().BeEquivalentTo(
                new { State = PaymentRequestState.Delivered, Version = 2 }, "jetonu yalnız finish artırdı");
        }
        else
        {
            HttpResponseMessage? confirmed = null;
            _factory.Queries.Arm(sql => sql.Contains("UPDATE [PaymentRequestRecords]", StringComparison.Ordinal),
                async () => confirmed = await ConfirmAsync(NewClient(s.Jwt), tx.Id, body));

            var finished = await FinishAsync(s.Client, s.License, record, replica, 300m);

            confirmed.Should().NotBeNull("kanca finish'in UPDATE'inde tetiklenmeli");
            confirmed!.StatusCode.Should().Be(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync());
            finished.StatusCode.Should().Be(HttpStatusCode.OK,
                "finish'in yeniden denemesi taze kaydı bitirdi: " + await finished.Content.ReadAsStringAsync());
            var bank = (await BankPaymentsOfAsync(tx.Id)).Should().ContainSingle().Subject;
            (await AllocationsOfRecordsAsync([record])).Should().ContainSingle().Which.Should().BeEquivalentTo(
                new { PaymentId = bank.Id, Amount = 300m }, "Evet'in tahsisi kalır");
            (await RecordAsync(record)).Should().BeEquivalentTo(
                new { State = PaymentRequestState.Delivered, Version = 3 }, "ikisi de jetonu bir kez artırdı");
        }
        _factory.Hook.ConcurrencyFailures.Should().Be(1, $"{sira}: kaybedenin kaydı kayıt jetonunda düştü");
    }

    /// <summary>(7) Review Focus 1 (tasarım §5.3: dekont onayında bu çakışma <c>not-pending</c> sayılmaz, baştan kurulur; Karar 9, 11 f):
    /// kişinin 500'lük kaydı; 300'lük havale "Evet"le kaydı seçer, 400'lük bekleyen dekont panelden onaylanır (bayrak açık: tahsis, tek
    /// açık birimden küçük, kısmi). <c>dekont-once</c>: dekontun onayı "Evet"in kaydından önce commit eder (400 tahsis); "Evet"in kaydı
    /// kayıt jetonunda düşer, yeniden denemesi 409 <c>stale</c>. <c>evet-once</c>: "Evet" dekont onayının kaydından önce commit eder
    /// (300 tahsis); dekontun kaydı aynı jetonda düşer, yeniden denemesi dekontu beklemede bulur ve taze kalanla (200) yeniden kurar:
    /// 400 o birime sığmaz, tahsis yok, dekont onaylanır (204). İkisinde de tahsis toplamı 500'ü aşmaz; bayat kalanla 300 + 400
    /// yazılırdı. İki sıra ayrı kişilerde (dekontun tahsis adayları kişinin bütün kayıtlarıdır).</summary>
    [Fact]
    public async Task Dekont_tahsisi_ile_Evet_ayni_istekte_tek_kazanan()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        foreach (var sira in new[] { "dekont-once", "evet-once" })
        {
            var customer = sira == "dekont-once" ? s.Customer : s.Other;
            var now = DateTimeOffset.UtcNow;
            var stream = await AddStreamAsync(s.License, now.AddHours(-9));
            var order = await AddOrderAsync(s.License, customer, stream, 500m);
            var record = await AddRecordAsync(s.License, customer, stream, [order], now.AddHours(-8));
            var tx = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-3), 300m, proposed: customer);
            var receipt = await AddReceiptAsync(s.License, customer, 400m, now.AddHours(-2));
            var body = ConfirmBody(customer, 1, requests: [new RecordToken(record, 1)]);
            var failures = _factory.Hook.ConcurrencyFailures;
            var fired = false;
            if (sira == "dekont-once")
            {
                HttpResponseMessage? approved = null;
                _factory.Hook.Once(async saving =>
                {
                    fired = Adds(saving, BankDecisionActions.Confirmed);
                    approved = await ApproveAsync(NewClient(s.Jwt), receipt.Id);
                });

                var confirmed = await ConfirmAsync(s.Client, tx.Id, body);

                approved.Should().NotBeNull(sira);
                approved!.StatusCode.Should().Be(HttpStatusCode.NoContent, await approved.Content.ReadAsStringAsync());
                await ShouldBeConflictAsync(confirmed, "stale", "dekont tahsisi kaydın sürümünü değiştirdi");
                (await BankPaymentsOfAsync(tx.Id)).Should().BeEmpty("kaybeden Evet ödeme yazmaz");
                (await AllocationsOfRecordsAsync([record])).Should().ContainSingle().Which.Should().BeEquivalentTo(
                    new { PaymentId = receipt.Id, Amount = 400m }, "tek tahsis dekontun");
            }
            else
            {
                HttpResponseMessage? confirmed = null;
                _factory.Hook.Once(async saving =>
                {
                    fired = saving.ChangeTracker.Entries<Payment>()
                        .Any(e => e.State == EntityState.Modified && e.Entity.Id == receipt.Id);
                    confirmed = await ConfirmAsync(NewClient(s.Jwt), tx.Id, body);
                });

                var approved = await ApproveAsync(s.Client, receipt.Id);

                confirmed.Should().NotBeNull(sira);
                confirmed!.StatusCode.Should().Be(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync());
                approved.StatusCode.Should().Be(HttpStatusCode.NoContent,
                    "dekontun yeniden denemesi onu beklemede buldu, not-pending sayılmadı: " + await approved.Content.ReadAsStringAsync());
                var bank = (await BankPaymentsOfAsync(tx.Id)).Should().ContainSingle().Subject;
                (await AllocationsOfRecordsAsync([record])).Should().ContainSingle().Which.Should().BeEquivalentTo(
                    new { PaymentId = bank.Id, Amount = 300m }, "taze kalan 200: 400'lük dekont tahsis üretmez");
                (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(new
                {
                    Status = PaymentStatus.Approved, ApprovalSource = (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman,
                }, "dekont onaylandı");
            }

            fired.Should().BeTrue($"{sira}: kanca kaybedenin kaydında tetiklenmeli");
            _factory.Hook.ConcurrencyFailures.Should().Be(failures + 1, $"{sira}: kaybedenin kaydı kayıt jetonunda düştü");
            (await AllocationsOfRecordsAsync([record])).Where(a => a.ReversedAt is null).Sum(a => a.Amount)
                .Should().BeLessThanOrEqualTo(500m, $"{sira}: tahsis toplamı kalanı aşmaz");
            (await VersionsAsync([record])).Should().Equal([2], $"{sira}: jetonu yalnız kazanan artırdı");
        }
    }

    /// <summary>(8) Review Focus 2 (tasarım §4.4, §5.3; Karar 10, 11 e-f; Görev 9 eki K-9a): bekleyen dekont aynı anda "Bu dekontu
    /// onayla" (dekontun jetonu <c>pending</c>) ve panelden onaylanır; hakem <c>Payment.Status</c> jetonu ve filtreli <c>PaymentId</c>
    /// tekili, para bir kez onaylanır, 500 yok. Panel önce commit ederse "Evet"in kaydı düşer, yeniden denemesi sırayla: satır (revizyon),
    /// sonra dekontun okunan hâli. (a) <c>kapanis-bu-soru</c>: panelin onayı bu soruyu kapatır (önerisi dekontun kişisi): revizyon
    /// tutmaz, 409 <c>already-decided</c> (<c>closedbyreceipt</c>, 2). (b) <c>kapanissiz</c>: soru başka kişiye önerili, panel soru
    /// kapatmadan onaylar: dekontun jetonunda düşer, okunan hâl ekranınkinden farklı, 409 <c>stale</c>. (b) <c>baska-soru-kapanisi</c>:
    /// panel dekontun kişisinin başka sorusunu kapatır: "Evet"in kaydı <c>PaymentId</c> tekilinde (2601) düşer, yeniden denenir, 409
    /// <c>stale</c>. (c) <c>panel-kaybeder</c>: "Evet" önce commit eder; panelin soru kapanışı <c>PaymentId</c> tekilinde (2601) düşer,
    /// yeniden deneme dekontu onaylı bulur: 409 <c>not-pending</c>, kapanış yok. Kollar ayrı tutarlarda (soru kapanışı ve dekont adayı
    /// tutarla eşleşir).</summary>
    [Fact]
    public async Task Bekleyen_dekontu_onayla_ile_panel_onayi_tek_kazanan()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        foreach (var (kol, amount) in new[]
                 {
                     ("kapanis-bu-soru", 411m), ("kapanissiz", 412m), ("baska-soru-kapanisi", 413m), ("panel-kaybeder", 414m),
                 })
        {
            var now = DateTimeOffset.UtcNow;
            var receipt = await AddReceiptAsync(s.License, s.Customer, amount, now.AddHours(-2));
            var question = await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-3), amount,
                proposed: kol == "kapanis-bu-soru" ? s.Customer : s.Other);
            var otherQuestion = kol is "baska-soru-kapanisi" or "panel-kaybeder"
                ? await AddTransferAsync(s.License, PaymentMatchDecision.Awaiting, now.AddHours(-4), amount, proposed: s.Customer)
                : null;
            (await RequestsAsync(s.Client, question.Id, s.Customer)).Receipts.Should().ContainSingle(r => r.PaymentId == receipt.Id)
                .Which.Status.Should().Be("pending", $"{kol}: ön koşul: dekont havalenin adayı, ekranda bekliyor");
            var body = ConfirmBody(s.Customer, 1, receipt: receipt.Id, receiptStatus: "pending");
            var concurrency = _factory.Hook.ConcurrencyFailures;
            var failed = _factory.Failures.Numbers.Count;
            var fired = false;

            if (kol == "panel-kaybeder")
            {
                HttpResponseMessage? confirmed = null;
                _factory.Hook.Once(async saving =>
                {
                    fired = saving.ChangeTracker.Entries<Payment>()
                        .Any(e => e.State == EntityState.Modified && e.Entity.Id == receipt.Id);
                    confirmed = await ConfirmAsync(NewClient(s.Jwt), question.Id, body);
                });

                var approved = await ApproveAsync(s.Client, receipt.Id);

                confirmed.Should().NotBeNull(kol);
                confirmed!.StatusCode.Should().Be(HttpStatusCode.OK, $"{kol}: {await confirmed.Content.ReadAsStringAsync()}");
                await ShouldBeConflictAsync(approved, "not-pending", $"{kol}: panelin yeniden denemesi dekontu onaylı buldu");
                _factory.Failures.Numbers.Skip(failed).Should().Equal(new int?[] { 2601 },
                    $"{kol}: panelin soru kapanışı PaymentId tekilinde düştü, yeniden denendi; 500 yok");
                (await RowAsync(question.Id)).Should().BeEquivalentTo(new
                {
                    Decision = PaymentMatchDecision.Approved, PaymentId = (Guid?)receipt.Id,
                }, $"{kol}: Evet kazandı");
                (await RowAsync(otherQuestion!.Id)).Should().BeEquivalentTo(new
                {
                    Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1, PaymentId = (Guid?)null,
                }, $"{kol}: kapanış yazılmadı");
                (await EventsAsync(otherQuestion.Id)).Should().BeEmpty(kol);
                (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(new
                {
                    Status = PaymentStatus.Approved, ApprovalSource = (PaymentApprovalSource?)PaymentApprovalSource.BankHuman,
                    BankTransactionId = (Guid?)question.Id,
                }, $"{kol}: dekont Evet'le onaylı");
            }
            else
            {
                HttpResponseMessage? approved = null;
                _factory.Hook.Once(async saving =>
                {
                    fired = Adds(saving, BankDecisionActions.Confirmed);
                    approved = await ApproveAsync(NewClient(s.Jwt), receipt.Id);
                });

                var confirmed = await ConfirmAsync(s.Client, question.Id, body);

                approved.Should().NotBeNull(kol);
                approved!.StatusCode.Should().Be(HttpStatusCode.NoContent, $"{kol}: {await approved.Content.ReadAsStringAsync()}");
                (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(new
                {
                    Status = PaymentStatus.Approved, ApprovalSource = (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman,
                    BankTransactionId = (Guid?)null,
                }, $"{kol}: dekont panelden onaylı, para bir kez");
                (await BankPaymentsOfAsync(question.Id)).Should().BeEmpty($"{kol}: Evet ödeme yazmadı");
                if (kol == "kapanis-bu-soru")
                {
                    var problem = await ShouldBeConflictAsync(confirmed, "already-decided",
                        $"{kol}: panel bu soruyu kapattı, revizyon sınaması dekonttan önce");
                    (problem.GetProperty("decision").GetString(), problem.GetProperty("decisionRevision").GetInt32())
                        .Should().Be(("closedbyreceipt", 2), kol);
                    _factory.Hook.ConcurrencyFailures.Should().Be(concurrency + 1, $"{kol}: Evet'in kaydı satırın jetonunda düştü");
                    (await RowAsync(question.Id)).Should().BeEquivalentTo(new
                    {
                        Decision = PaymentMatchDecision.ClosedByReceipt, DecisionRevision = 2, PaymentId = (Guid?)receipt.Id,
                    }, kol);
                    (await EventsAsync(question.Id)).Select(e => e.Action).Should().Equal([BankDecisionActions.ReceiptClosed], kol);
                }
                else
                {
                    await ShouldBeConflictAsync(confirmed, "stale", $"{kol}: dekontun okunan hâli ekranda görülenden farklı");
                    (await RowAsync(question.Id)).Should().BeEquivalentTo(new
                    {
                        Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1, PaymentId = (Guid?)null,
                    }, $"{kol}: soru açık kaldı");
                    (await EventsAsync(question.Id)).Should().BeEmpty(kol);
                    if (kol == "baska-soru-kapanisi")
                    {
                        _factory.Failures.Numbers.Skip(failed).Should().Equal(new int?[] { 2601 },
                            $"{kol}: Evet'in kaydı PaymentId tekilinde düştü, yeniden denendi; 500 yok");
                        (await RowAsync(otherQuestion!.Id)).Should().BeEquivalentTo(new
                        {
                            Decision = PaymentMatchDecision.ClosedByReceipt, PaymentId = (Guid?)receipt.Id,
                        }, $"{kol}: panel dekontun kişisinin öbür sorusunu kapattı");
                    }
                    else
                    {
                        _factory.Hook.ConcurrencyFailures.Should().Be(concurrency + 1,
                            $"{kol}: Evet'in kaydı dekontun Status jetonunda düştü");
                    }
                }
            }
            fired.Should().BeTrue($"{kol}: kanca kaybedenin kaydında tetiklenmeli");
        }
    }

    /// <summary>(9) Eşleşmeyen satırın yeniden değerlendirmesi ile "Evet" (tasarım §3 "Geçişler": <c>Unmatched → Awaiting</c>; S3a Karar
    /// 15; Karar 4): özetin bağdan önce hesaplanmış eşleşmeyen satırına yeni bir IBAN bağı öneri doğurur, aynı anda yayıncı satıra "Evet"
    /// der. <c>yeniden-degerlendirme-once</c>: satır soruya döner (revizyonu sistem artırdı); "Evet"in kaydı satırın jetonunda düşer,
    /// yeniden denemesi satırı <c>Awaiting</c>'de eski revizyonla bulur: 409 <c>stale</c> ("başka yerde yanıtlandı" değil). <c>evet-once</c>:
    /// "Evet" onaylar; yeniden değerlendirmenin kaydı düşer, yeniden denemesi satırı <c>Unmatched</c> bulmaz ve dokunmaz.</summary>
    [Fact]
    public async Task Yeniden_degerlendirme_ile_Evet_Unmatched_satirda()
    {
        await RcsiShouldBeOnAsync();
        var s = await SeedAsync();
        foreach (var sira in new[] { "yeniden-degerlendirme-once", "evet-once" })
        {
            var now = DateTimeOffset.UtcNow;
            var hash = NewHash();
            var tx = await AddTransferAsync(s.License, PaymentMatchDecision.Unmatched, now.AddHours(-3),
                sira == "evet-once" ? 460m : 450m, hash: hash);
            // Bağ satırdan yeni: yeniden değerlendirme özetin tek kişisini önerir.
            await AddBondAsync(s.License, s.Customer, hash, IbanMemorySource.ManualMatch, now.AddHours(-1));
            var failures = _factory.Hook.ConcurrencyFailures;
            var fired = false;
            if (sira == "yeniden-degerlendirme-once")
            {
                bool? reasked = null;
                _factory.Hook.Once(async saving =>
                {
                    fired = Adds(saving, BankDecisionActions.Confirmed);
                    reasked = await ReevaluateAsync(tx.Id);
                });

                var confirmed = await ConfirmAsync(s.Client, tx.Id, ConfirmBody(s.Customer, 1));

                reasked.Should().BeTrue("ön koşul: satır soruya döndü");
                await ShouldBeConflictAsync(confirmed, "stale", "satır Awaiting'e döndü: revizyonu sistem artırdı");
                (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
                {
                    Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 2, ProposedWpfCustomerId = (Guid?)s.Customer,
                    PaymentId = (Guid?)null,
                }, sira);
                (await BankPaymentsOfAsync(tx.Id)).Should().BeEmpty(sira);
                (await EventsAsync(tx.Id)).Select(e => e.Action).Should().Equal([BankDecisionActions.Reevaluated], sira);
            }
            else
            {
                HttpResponseMessage? confirmed = null;
                _factory.Hook.Once(async saving =>
                {
                    fired = Adds(saving, BankDecisionActions.Reevaluated);
                    confirmed = await ConfirmAsync(NewClient(s.Jwt), tx.Id, ConfirmBody(s.Customer, 1));
                });

                var reasked = await ReevaluateAsync(tx.Id);

                confirmed.Should().NotBeNull(sira);
                confirmed!.StatusCode.Should().Be(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync());
                reasked.Should().BeFalse("yeniden deneme satırı Unmatched bulmadı, dokunmadı");
                var bank = (await BankPaymentsOfAsync(tx.Id)).Should().ContainSingle(sira).Subject;
                (await RowAsync(tx.Id)).Should().BeEquivalentTo(new
                {
                    Decision = PaymentMatchDecision.Approved, DecisionRevision = 2, PaymentId = (Guid?)bank.Id,
                }, sira);
                (await EventsAsync(tx.Id)).Select(e => e.Action).Should().Equal([BankDecisionActions.Confirmed], sira);
            }
            fired.Should().BeTrue($"{sira}: kanca kaybedenin kaydında tetiklenmeli");
            _factory.Hook.ConcurrencyFailures.Should().Be(failures + 1, $"{sira}: kaybedenin kaydı satırın jetonunda düştü");
        }
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Seeded(HttpClient Client, string Jwt, Guid Tenant, Guid License, Guid Customer, Guid Other);

    /// <summary>Önkoşul: karar okumaları satır sürümlüdür (prod'da RCSI açık); kapalı veritabanında yarışlar bir şey kanıtlamaz.</summary>
    private async Task RcsiShouldBeOnAsync() =>
        (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");

    /// <summary>Kiracı (oturumu açık istemci), <c>enabled</c> banka lisansı (bayrak, <c>Since</c> üç gün önce, eşleştirmeye açık
    /// bağlantı) ve iki ayrı kişi (grupsuz iki müşteri); kapının gerçek hâli ön koşul olarak iddia edilir. Kimlik alanları üretilir.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var (client, tenant, jwt) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var license = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = license, CustomerId = tenant, LicenseKey = $"cf-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-3),
            });
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = license, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        });
        using (var scope = _factory.Services.CreateScope())
            (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license,
                    scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value, CancellationToken.None)).State
                .Should().Be(BankQuestionState.Enabled, "ön koşul: Evet yalnız enabled'da yazar");
        return new Seeded(client, jwt, tenant, license, await AddCustomerAsync(license), await AddCustomerAsync(license));
    }

    private HttpClient NewClient(string jwt)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    private static string Letters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Üretilmiş IBAN özeti (64 hex).</summary>
    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Kaydedilmekte olan bağlamda verilen adlı olay ekleniyor mu: kancanın hangi kayıtta tetiklendiğini kanıtlar.</summary>
    private static bool Adds(Microsoft.EntityFrameworkCore.DbContext saving, string action) =>
        saving.ChangeTracker.Entries<BankDecisionEvent>().Any(e => e.State == EntityState.Added && e.Entity.Action == action);

    /// <summary>Grupsuz müşteri kaydı (kaydeder); kullanıcı adı üretilir.</summary>
    private async Task<Guid> AddCustomerAsync(Guid license)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = "youtube", Username = $"u{Guid.NewGuid():N}"[..16],
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gelen hareket ve karar katmanındaki satırı (kaydeder): revizyon 1, kişi düzeyi sürüm. Öneri verilirse ad katmanından
    /// (IBAN destekli öneride IBAN katmanından); <paramref name="hash"/> verilirse karşı IBAN'ın özeti geçerli IBAN'dan. Açıklama
    /// üretilir.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, PaymentMatchDecision decision, DateTimeOffset at, decimal amount,
        Guid? proposed = null, string? hash = null, bool supportedByIban = false)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
            Description = $"EFT GELEN {Letters(6)}", TransactionCode = "FT", FetchedAt = at, CounterpartyIbanHash = hash,
            CounterpartyIbanHashValid = hash is not null, CounterpartyIbanMasked = hash is null ? null : "TR..",
        };
        var row = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
            Decision = decision, DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink, CreatedAt = at, UpdatedAt = at,
        };
        if (proposed is { } customer)
        {
            row.ProposedWpfCustomerId = customer;
            row.Status = PaymentMatchStatus.Proposed;
            row.Layer = supportedByIban ? PaymentMatchLayer.IbanMemory : PaymentMatchLayer.NameAmount;
            row.Confidence = supportedByIban ? 0.9m : PaymentMatcher.NameConfidence;
            row.Evidence = supportedByIban ? "iban-memory" : "name:2";
            row.SupportedByIbanMemory = supportedByIban;
        }
        await WithDbAsync(async db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(row);
            await db.SaveChangesAsync();
        });
        return tx;
    }

    /// <summary>IBAN bağı (kaydeder).</summary>
    private Task AddBondAsync(Guid license, Guid customer, string hash, IbanMemorySource source, DateTimeOffset at) =>
        WithDbAsync(async db =>
        {
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = license, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..",
                LearnedFrom = source, CreatedAt = at, LastConfirmedAt = at,
            });
            await db.SaveChangesAsync();
        });

    /// <summary>IBAN durumu (kaydeder), jetonu bir gün önce.</summary>
    private Task AddIbanStateAsync(Guid license, string hash, bool disputed, bool shared, DateTimeOffset lastTransferAt) =>
        WithDbAsync(async db =>
        {
            db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = license, IbanHash = hash, Disputed = disputed, Shared = shared,
                LastTransferAt = lastTransferAt, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            });
            await db.SaveChangesAsync();
        });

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
                Id = id, LicenseId = license, SessionId = stream, CustomerId = customer.ToString("N"), Platform = "youtube",
                Username = $"u_{id:N}", Price = price, AddedAt = at, PrintedAt = at, UpdatedAt = at,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Kira kaydı (kaydeder): kişi tek kayıt, istenen Σ fiyat, istekteki fiyatlar siparişlerin bugünkü fiyatı (değişmemiş
    /// küme), sürüm 1. <c>Unconfirmed</c> hâli süresi dolmuş kiranın <c>finish unconfirmed</c>'ıdır (tutarlar yazılmış).
    /// <paramref name="replica"/> kirayı açan kopya (<c>finish</c>'in sahiplik sınaması).</summary>
    private async Task<Guid> AddRecordAsync(Guid license, Guid customer, Guid stream, IReadOnlyList<Guid> orders, DateTimeOffset at,
        PaymentRequestState state = PaymentRequestState.Delivered, Guid? replica = null)
    {
        var id = Guid.NewGuid();
        var hex = customer.ToString("N");
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
        var personKey = PaymentPersonKey.ForCanonical(customer, null);
        await WithDbAsync(async db =>
        {
            var prices = await db.Orders.Where(o => orders.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Price);
            var total = prices.Values.Sum();
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = replica ?? Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = state, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
                ProductTotal = total, TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m, FullyFromBalance = false,
                RecipientPaysAtRequest = false, LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration,
                FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = license, WpfCustomerId = hex, ScopeKey = scope }],
                RecordOrders = orders
                    .Select(o => new PaymentRequestRecordOrder { LicenseId = license, OrderId = o, PriceAtRequest = prices[o] })
                    .ToList(),
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Bekleyen dekont (kaydeder), müşterisi <paramref name="customer"/>, shopper'sız.</summary>
    private async Task<Payment> AddReceiptAsync(Guid license, Guid customer, decimal amount, DateTimeOffset paidAt)
    {
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, WpfCustomerId = customer, PayerName = "", Amount = amount, PaidAt = paidAt,
            ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Pending, CreatedAt = paidAt, UpdatedAt = paidAt,
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>"Evet"in gövdesi: müşteri seçicinin hex'iyle, istek kimliği verilmezse üretilir; dekont kolunda dekont ve ekranda
    /// görülen hâli (<c>pending</c>, <c>approved</c>).</summary>
    private static object ConfirmBody(Guid customer, int revision, Guid? requestId = null, IReadOnlyList<RecordToken>? requests = null,
        Guid? receipt = null, string? receiptStatus = null) =>
        new
        {
            wpfCustomerId = customer.ToString("N"),
            decisionRevision = revision,
            requestId = requestId ?? Guid.NewGuid(),
            receiptPaymentId = receipt,
            receiptStatus,
            paymentRequests = (requests ?? []).Select(x => new { id = x.Id, version = x.Version }).ToArray(),
        };

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, Guid txId, object body) =>
        client.PostAsJsonAsync($"{Route}/{txId}/confirm", body);

    private static Task<HttpResponseMessage> DeclineAsync(HttpClient client, Guid txId, int revision) =>
        client.PostAsJsonAsync<object>($"{Route}/{txId}/decline", new { decisionRevision = revision, requestId = Guid.NewGuid() });

    /// <summary>Panelin dekont onayı, bugünkü gibi gövdesiz.</summary>
    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, Guid receiptId) =>
        client.PostAsync($"/api/panel/payments/{receiptId}/approve", null);

    /// <summary>WPF'in <c>finish delivered</c>'ı (v2, kirayı açan kopyadan; tutarlar kaydınkiyle aynı, bakiyesiz).</summary>
    private static async Task<HttpResponseMessage> FinishAsync(HttpClient client, Guid license, Guid recordId, Guid replica,
        decimal netAmount)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/licenses/{license}/payment-requests/{recordId}/finish")
        {
            Content = JsonContent.Create(new
            {
                replicaId = replica, protocol = 2, seenMode = 1, outcome = "delivered", netAmount, appliedAmount = 0m,
                fullyFromBalance = false,
            }),
        };
        request.Headers.UserAgent.ParseAdd(WpfUserAgent);
        return await client.SendAsync(request);
    }

    /// <summary>Seçilen kişinin istekleri ve havalenin dekont adayları (<c>requests</c>; müşteri seçicinin hex'iyle).</summary>
    private static async Task<BankRequestsDto> RequestsAsync(HttpClient client, Guid txId, Guid customer)
    {
        var response = await client.GetAsync($"{Route}/{txId}/requests?wpfCustomerId={customer:N}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<BankRequestsDto>())!;
    }

    /// <summary>409 ve beklenen başlık; gövde (uzantılarıyla) döner.</summary>
    private static async Task<JsonElement> ShouldBeConflictAsync(HttpResponseMessage response, string title, string because)
    {
        var json = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{because}: {json}");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("title").GetString().Should().Be(title, $"{because}: {json}");
        return doc.RootElement.Clone();
    }

    /// <summary>Eşleşmeyen satırın yeniden değerlendirmesi, kendi kapsamında, üretimin DI'ından (taramanın 3. aşamasının yüzeyiyle).</summary>
    private async Task<bool> ReevaluateAsync(Guid txId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>()
            .ReevaluateUnmatchedAsync(txId, BankDecisionSurface.Sweep, CancellationToken.None);
    }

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

    /// <summary>Hareketin olayları, an (eşitlikte Id) sırasıyla.</summary>
    private Task<List<BankDecisionEvent>> EventsAsync(Guid txId) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking().Where(e => e.TxId == txId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync());

    /// <summary>Hareketi onaylatan banka satırları.</summary>
    private Task<List<Payment>> BankPaymentsOfAsync(Guid txId) =>
        WithDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == txId && p.Source == PaymentSource.Bank).ToListAsync());

    private Task<Payment> PaymentAsync(Guid paymentId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId));

    private Task<List<PaymentShipmentStep>> StepsAsync(Guid paymentId) =>
        WithDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Where(x => x.PaymentId == paymentId).ToListAsync());

    private Task<List<PaymentExpectationAllocation>> AllocationsOfRecordsAsync(IReadOnlyCollection<Guid> records) =>
        WithDbAsync(db => db.PaymentExpectationAllocations.AsNoTracking().Where(a => records.Contains(a.ExpectationId)).ToListAsync());

    private Task<PaymentRequestRecord> RecordAsync(Guid recordId) =>
        WithDbAsync(db => db.PaymentRequestRecords.AsNoTracking().SingleAsync(r => r.Id == recordId));

    /// <summary>Kayıtların jetonları, verilen sırayla.</summary>
    private async Task<List<int>> VersionsAsync(IReadOnlyList<Guid> records)
    {
        var versions = await WithDbAsync(db => db.PaymentRequestRecords.AsNoTracking()
            .Where(r => records.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Version));
        return records.Select(id => versions[id]).ToList();
    }

    private Task<BankIbanState> IbanStateAsync(Guid license, string hash) =>
        WithDbAsync(db => db.BankIbanStates.AsNoTracking().SingleAsync(x => x.LicenseId == license && x.IbanHash == hash));

    private Task<List<CustomerIbanMemory>> BondsAsync(Guid license, string hash) =>
        WithDbAsync(db => db.CustomerIbanMemories.AsNoTracking()
            .Where(m => m.LicenseId == license && m.IbanHash == hash).ToListAsync());

    /// <summary><see cref="RelationalApiFactory"/> + ortak yarış kancaları: kayıttan hemen önce rakip (<see cref="RaceSaveHook"/>),
    /// verilen komuttan hemen önce rakip (<see cref="ReadQueryHook"/>) ve düşen kayıtların SQL Server hata numaraları
    /// (<see cref="SaveFailureLog"/>). Uygulamanın her bağlamına bağlanır; kurulmamışken şeffaftır. S3d'nin yarış testlerinin
    /// emsali: yeni bir yarış kendi kancasını sınıfa gömmez, ortak yardımcıyı kullanır.</summary>
    private sealed class DecisionApiFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public RaceSaveHook Hook { get; } = new();

        public ReadQueryHook Queries { get; } = new();

        public SaveFailureLog Failures { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) =>
            opt.AddInterceptors(Hook, Queries, Failures);
    }
}
