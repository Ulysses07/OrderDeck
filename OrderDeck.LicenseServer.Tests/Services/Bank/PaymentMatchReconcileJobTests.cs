using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>Dekont onayından sonra kuyruktan koşan bağdaştırma işi. Üretim DI'ından çözülür (kayıt da sınanır). Gölge yolu (lisans
/// <c>enabled</c> değil ya da aday <c>Since</c>'ten eski) ve <c>enabled</c> dalı (tasarım §4.4; S3b planı Görev 11, Karar 12: iş karar
/// servisine sorar, doğrulanmış tek adayı kararla aynı kayıtta kapatır, doğrulanmamış ya da yöneticinin kaldırdığı adaya bağ kurmaz).
/// Tohumlar üretilir (kimlik, özet, açıklama).</summary>
public sealed class PaymentMatchReconcileJobTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public PaymentMatchReconcileJobTests(ApiFactory factory) => _factory = factory;

    private sealed record Seeded(Guid LicenseId, Guid TenantId, Guid WpfCustomerId, BankTransaction Tx, Guid PaymentId);

    /// <summary>Lisans (istenirse Obifin bağlantılı; bağlantının durumu ve yerel silme işareti verilebilir), müşteri + shopper bağı,
    /// açıklamasında kullanıcı adı geçen ve geçerli IBAN özeti taşıyan gelen hareket ve onun önerisi, aynı tutarlı ödeme (müşterisi
    /// türetilmiş). Kimlik alanları üretilir. Özet sahte 64 hex: onay bağdaştırması IBAN da öğretebilir (öğrenme iddiası boş
    /// geçmesin).</summary>
    /// <param name="questions">Verilirse lisans satırı da yazılır: soru bayrağı ve <c>Since</c> (bağlantı eşleştirmeye açıksa bayrakla
    /// <c>enabled</c>); verilmezse lisans satırı yok (soru hâli <c>off</c>).</param>
    /// <param name="shadowRow">Hareketin gölge satırı (eşleştiricinin önerisi) yazılsın mı; yanlışsa satırı yok (sink düştü).</param>
    /// <param name="description">Hareketin açıklaması; verilmezse müşterinin kullanıcı adını taşır (öneri, doğrulanmış bağ).</param>
    /// <param name="group">Verilirse müşterinin kişi grubu (<c>GroupId</c>).</param>
    private async Task<Seeded> SeedAsync(PaymentStatus status, bool connected = true,
        ObifinConnectionStatus connectionStatus = ObifinConnectionStatus.Verified, DateTimeOffset? bankDataPurgedAt = null,
        (bool Enabled, DateTimeOffset Since)? questions = null, bool shadowRow = true, string? description = null,
        string? group = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var lic = Guid.NewGuid(); var shopperId = Guid.NewGuid(); var tenant = Guid.NewGuid();
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        if (questions is { } q)
            db.Licenses.Add(new License
            {
                Id = lic, CustomerId = tenant, LicenseKey = $"rj-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30), BankQuestionsEnabled = q.Enabled,
                BankQuestionsSince = q.Since,
            });
        if (connected)
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = lic, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = connectionStatus, BankDataPurgedAt = bankDataPurgedAt,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
        var wpf = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = "ornek_musteri34", GroupId = group,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = lic, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1, BankaKodu = "qnb",
            Direction = BankTransactionDirection.Incoming, Amount = 275m, Currency = "TL", OccurredAt = when,
            Description = description ?? "HAVALE ornek_musteri34",
            FetchedAt = when, CounterpartyIbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", CounterpartyIbanHashValid = true,
        };
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = lic, ShopperId = shopperId, WpfCustomerId = wpf.Id, PayerName = "ORNEK MUSTERI",
            Amount = 275m, PaidAt = when, ReferansNo = $"r-{Guid.NewGuid():N}", Status = status, CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow, ApprovedAt = status == PaymentStatus.Approved ? DateTimeOffset.UtcNow : null,
        };
        db.WpfCustomerProjections.Add(wpf);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopperId, LicenseId = lic, Platform = "youtube", Username = "ornek_musteri34",
            WpfCustomerId = wpf.Id, JoinedAt = DateTimeOffset.UtcNow,
        });
        db.BankTransactions.Add(tx);
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        if (shadowRow) await scope.ServiceProvider.GetRequiredService<PaymentMatcher>().MatchAsync(tx, CancellationToken.None);
        return new Seeded(lic, tenant, wpf.Id, tx, payment.Id);
    }

    private async Task RunAsync(Guid paymentId)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentMatchReconcileJob>().RunAsync(paymentId, CancellationToken.None);
    }

    private async Task<(PaymentMatch Match, int Gaps)> StateAsync(Seeded s)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == s.Tx.Id),
            await db.PaymentMatchGaps.CountAsync(g => g.PaymentId == s.PaymentId));
    }

    [Fact]
    public async Task Is_onayli_odemeyi_golge_oneriyle_bagdastirir_yeniden_kosu_bir_sey_yazmaz()
    {
        var s = await SeedAsync(PaymentStatus.Approved);

        await RunAsync(s.PaymentId);
        await RunAsync(s.PaymentId); // Hangfire yeniden denemesi / çift teslim

        var (match, gaps) = await StateAsync(s);
        match.PaymentId.Should().Be(s.PaymentId);
        match.ActualWpfCustomerId.Should().Be(s.WpfCustomerId);
        match.Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman);
        gaps.Should().Be(0);
    }

    [Theory]
    [InlineData(PaymentStatus.Pending)]
    [InlineData(PaymentStatus.Rejected)]
    public async Task Is_onayli_olmayan_odemeyi_atlar(PaymentStatus status)
    {
        var s = await SeedAsync(status);

        await RunAsync(s.PaymentId);

        var (match, gaps) = await StateAsync(s);
        match.PaymentId.Should().BeNull("ret öğretmez ve bağlanmaz");
        match.Status.Should().Be(PaymentMatchStatus.Proposed);
        gaps.Should().Be(0);
    }

    [Fact]
    public async Task Is_Obifin_baglantisi_olmayan_lisansta_gap_yazmaz()
    {
        // Bağlantısız lisansta banka hareketi yoktur: her onay anlamsız bir NoCandidate gap'i yazıp ölçümü kirletirdi.
        var s = await SeedAsync(PaymentStatus.Approved, connected: false);

        await RunAsync(s.PaymentId);

        var (match, gaps) = await StateAsync(s);
        match.PaymentId.Should().BeNull();
        gaps.Should().Be(0);
    }

    [Fact]
    public async Task Is_bilinmeyen_odemede_sessizce_biter()
    {
        var act = () => RunAsync(Guid.NewGuid());

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Is_onayli_odemeden_IBAN_bagi_ogrenir()
    {
        // Aşağıdaki "yazmaz" iddiasının karşı örneği: aynı tohumla eşleştirmeye açık bağlantıda bağ öğrenilir.
        var s = await SeedAsync(PaymentStatus.Approved);

        await RunAsync(s.PaymentId);

        using var scope = _factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().CustomerIbanMemories
            .CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(1);
    }

    [Theory]
    [InlineData(ObifinConnectionStatus.Disabled, false)]
    [InlineData(ObifinConnectionStatus.Unverified, true)]
    public async Task Durdurulmus_ya_da_verisi_silinmis_baglantida_dekont_onayi_eslesme_gap_ve_IBAN_bagi_yazmaz(
        ObifinConnectionStatus status, bool purged)
    {
        // KVKK K-6: durdurma ve lisans bitişi yalnız çekimi değil işlemeyi de durdurur. 30 günlük beklemede saklı hareket
        // bağdaştırılmaz, IBAN öğrenilmez; yerel silmeden sonra her onay yeni bir gap yazmaz. İki koşul ayrı ayrı sınanır
        // (Unverified + işaret: elle düzeltilmiş satır).
        var s = await SeedAsync(PaymentStatus.Approved, connectionStatus: status,
            bankDataPurgedAt: purged ? DateTimeOffset.UtcNow.AddDays(-1) : null);
        if (purged)
        {
            // Yerel silme hareketleri ve eşleşmeleri götürdü; bağlantı satırı duruyor.
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.PaymentMatches.RemoveRange(db.PaymentMatches.Where(m => m.LicenseId == s.LicenseId));
            db.BankTransactions.RemoveRange(db.BankTransactions.Where(t => t.LicenseId == s.LicenseId));
            await db.SaveChangesAsync();
        }

        await RunAsync(s.PaymentId);

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await vdb.PaymentMatchGaps.CountAsync(g => g.PaymentId == s.PaymentId)).Should().Be(0);
        (await vdb.PaymentMatches.AnyAsync(m => m.PaymentId == s.PaymentId)).Should().BeFalse();
        (await vdb.CustomerIbanMemories.CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0);
    }

    /// <summary>Gecikmeli bağdaştırmanın <c>enabled</c> dalı (tasarım §4.4: "<c>enabled</c> iken … doğrulanmış bağda
    /// <c>Decision = ClosedByReceipt</c>'i aynı SaveChanges'te yazar"; S3b planı Görev 11, Karar 12): sink düşmüş (hareketin satırı yok),
    /// tek aday <c>Since</c>'ten yeni, bağ doğrulanmış (öneri dekontun müşterisi). İş karar servisine sorar: satır, bağ, IBAN
    /// (<c>HumanApproval</c>), <c>ClosedByReceipt</c>, revizyon 1, <c>DecidedVia = ReceiptApproval</c> ve <c>Evaluated</c> (System)
    /// tek kayıtta; ara <c>None</c> satırı yok (satır olayla aynı kayıtta doğar, taramayı beklemez). Özetin IBAN durumunun son havalesi
    /// aynı kayıtta ilerler (§2.5: satır kapandıktan sonra sink ve tarama <c>AlreadyDecided</c> döner, bu havale onu bir daha
    /// ilerletmez), itirazı kalkmaz (<c>ClosedByReceipt</c> yazan yol IBAN durumunun kararına dokunmaz, Karar 10 ve 14; plan dışı,
    /// Görev 11 incelemesi). Yeniden koşu bir şey yazmaz.</summary>
    [Fact]
    public async Task Enabled_lisansta_dogrulanmis_tek_aday_tek_kayitta_ClosedByReceipt()
    {
        var s = await SeedAsync(PaymentStatus.Approved, questions: (true, DateTimeOffset.UtcNow.AddDays(-3)), shadowRow: false);
        (await GateAsync(s.LicenseId)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        // Özetin IBAN durumu: son havalesi bu havaleden eski, itirazlı.
        var hash = s.Tx.CounterpartyIbanHash!;
        await AddIbanStateAsync(s.LicenseId, hash, s.Tx.OccurredAt.AddDays(-10), disputed: true);

        await RunAsync(s.PaymentId);

        var row = await RowAsync(s.Tx.Id);
        row.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.ClosedByReceipt,
            DecisionRevision = 1,
            DecidedVia = (BankDecisionSurface?)BankDecisionSurface.ReceiptApproval,
            AskReasons = (string?)null,
            PaymentId = (Guid?)s.PaymentId,
            ActualWpfCustomerId = (Guid?)s.WpfCustomerId,
            ProposedWpfCustomerId = (Guid?)s.WpfCustomerId,
            Status = PaymentMatchStatus.ConfirmedByHuman,
            IbanConfirmedAt = (DateTimeOffset?)s.Tx.OccurredAt,
        }, "doğrulanmış bağ kararla aynı kayıtta kapandı");
        var evaluated = (await EventsAsync(s.LicenseId)).Should().ContainSingle().Subject;
        evaluated.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.Evaluated,
            ActorKind = BankDecisionActorKind.System,
            Surface = BankDecisionSurface.ReceiptApproval,
            TxId = (Guid?)s.Tx.Id,
            WouldAutoApprove = (bool?)false,
            AskReasons = (string?)null,
            WpfCustomerId = (Guid?)s.WpfCustomerId,
        });
        row.CreatedAt.Should().Be(evaluated.CreatedAt, "ara None satırı yok: satır olayla aynı kayıtta doğdu");
        (await BondsAsync(s.LicenseId)).Select(b => (b.WpfCustomerId, b.LearnedFrom, b.SourceBankTransactionId))
            .Should().Equal(new[] { (s.WpfCustomerId, IbanMemorySource.HumanApproval, (Guid?)s.Tx.Id) }, "doğrulanmış bağ öğretir");
        (await GapsAsync(s.PaymentId)).Should().BeEmpty();
        (await IbanStateAsync(s.LicenseId, hash)).Should().BeEquivalentTo(
            new { LastTransferAt = s.Tx.OccurredAt, Disputed = true, Shared = false },
            "son havale kararla aynı kayıtta ilerler (sonra sink ve tarama AlreadyDecided döner); itiraz kalkmaz (Karar 10, 14)");

        await RunAsync(s.PaymentId); // Hangfire yeniden denemesi / çift teslim

        (await RowAsync(s.Tx.Id)).Should().BeEquivalentTo(row, o => o.Excluding(m => m.BankTransaction), "yeniden koşu bir şey yazmaz");
        (await EventsAsync(s.LicenseId)).Should().ContainSingle();
        (await BondsAsync(s.LicenseId)).Should().ContainSingle();
    }

    /// <summary>Karar 12'nin bağ kurmayan kolları (tasarım §4.4: "doğrulanmamışsa bağ kurmaz, gap bırakır"; yöneticinin kaldırdığı bağ
    /// S3a Görev 11b'nin uzantısı, tasarımdan ayrılır): tek aday <c>Since</c>'ten yeni ama (a) bağ doğrulanmamış (açıklamada kullanıcı
    /// adı ve gönderen adı yok; sink düşmüş, satırı yok) ya da (b) yöneticinin bu hareketteki son eylemi kaldırma (açıklama kullanıcı
    /// adını taşır, bağ doğrulanmış olurdu; gölge satırı duruyor). Bağ kurulmaz, dekont <c>AmbiguousCandidates</c> gap'ine düşer;
    /// satır yazılmaz ya da dokunulmaz, olay ve IBAN bağı yok. İş değerlendirme yazmadığı için özetin IBAN durumunun son havalesi de
    /// ilerlemez: onu satırı yazan değerlendirme ilerletir (plan dışı, Görev 11 incelemesi).</summary>
    [Fact]
    public async Task Dogrulanmamis_ya_da_yoneticinin_kaldirdigi_tek_aday_baglanmaz_gap_AmbiguousCandidates()
    {
        var since = DateTimeOffset.UtcNow.AddDays(-3);
        var unverified = await SeedAsync(PaymentStatus.Approved, questions: (true, since), shadowRow: false,
            description: $"EFT GELEN {Letters(8)}");
        var unlinked = await SeedAsync(PaymentStatus.Approved, questions: (true, since));
        await AddAuditAsync(unlinked.Tx.Id, AuditEvents.BankMatchUnmatch, DateTimeOffset.UtcNow.AddMinutes(-30));
        var unlinkedBefore = await RowAsync(unlinked.Tx.Id);
        // Özetlerin IBAN durumu: son havalesi bu havalelerden eski.
        foreach (var seeded in new[] { unverified, unlinked })
            await AddIbanStateAsync(seeded.LicenseId, seeded.Tx.CounterpartyIbanHash!, seeded.Tx.OccurredAt.AddDays(-10));

        await RunAsync(unverified.PaymentId);
        await RunAsync(unlinked.PaymentId);

        (await RowsAsync(unverified.Tx.Id)).Should().BeEmpty("doğrulanmamış adaya bağ kurulmaz; satırı değerlendirme yazar");
        (await RowAsync(unlinked.Tx.Id)).Should().BeEquivalentTo(unlinkedBefore, o => o.Excluding(m => m.BankTransaction),
            "yöneticinin kaldırdığı bağ kendiliğinden geri gelmez; satıra dokunulmaz");
        foreach (var (why, s) in new[] { ("doğrulanmamış", unverified), ("yöneticinin kaldırdığı", unlinked) })
        {
            var gap = (await GapsAsync(s.PaymentId)).Should().ContainSingle(why).Subject;
            (gap.Reason, gap.ResolvedAt, gap.ResolvedBankTransactionId).Should().Be(
                (PaymentMatchGapReason.AmbiguousCandidates, (DateTimeOffset?)null, (Guid?)null), why);
            (await EventsAsync(s.LicenseId)).Should().BeEmpty(why);
            (await BondsAsync(s.LicenseId)).Should().BeEmpty($"{why}: bağ yok, IBAN öğrenilmez");
            (await IbanStateAsync(s.LicenseId, s.Tx.CounterpartyIbanHash!)).LastTransferAt.Should().Be(
                s.Tx.OccurredAt.AddDays(-10), $"{why}: iş değerlendirme yazmaz, son havaleyi satırı yazan değerlendirme ilerletir");
        }
    }

    /// <summary>Karar 12'nin elle karar kolu (tasarım §4.4; bağdaştırıcının sınıf özeti, "Bir insan kararı ötekini ezmez"): yönetici
    /// hareketi dekontun kişisinin öbür satırına elle eşlemiş (<c>None</c> satır, karar anı dolu). Tek aday <c>Since</c>'ten yeni: iş
    /// dekontu satıra iliştirir ve kararla aynı kayıtta <c>ClosedByReceipt</c> yazar (revizyon 1, <c>ReceiptApproval</c>,
    /// <c>Evaluated</c>); kararın durumu, müşterisi, anı ve IBAN işareti yöneticininki kalır, ikinci IBAN bağı öğretilmez.</summary>
    [Fact]
    public async Task Ayni_kisiye_elle_karar_verilmis_None_satira_ilistirir_kapatir()
    {
        var group = $"G-{Guid.NewGuid():N}";
        var s = await SeedAsync(PaymentStatus.Approved, questions: (true, DateTimeOffset.UtcNow.AddDays(-3)), group: group);
        var sibling = await AddCustomerAsync(s.LicenseId, group);
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<PaymentMatchReconciler>()
                .ManualMatchAsync(s.LicenseId, s.Tx.Id, sibling, CancellationToken.None);
        var manual = await RowAsync(s.Tx.Id);
        (manual.Decision, manual.ActualWpfCustomerId, manual.PaymentId).Should().Be(
            (PaymentMatchDecision.None, (Guid?)sibling, (Guid?)null),
            "ön koşul: kişinin öbür satırına elle karar, karar katmanının dışında");
        var bondsBefore = await BondsAsync(s.LicenseId);

        await RunAsync(s.PaymentId);

        var row = await RowAsync(s.Tx.Id);
        row.Should().BeEquivalentTo(manual, o => o.Excluding(m => m.BankTransaction).Excluding(m => m.PaymentId)
            .Excluding(m => m.Decision).Excluding(m => m.DecisionRevision).Excluding(m => m.DecidedVia).Excluding(m => m.UpdatedAt),
            "kararın durumu, müşterisi, anı ve IBAN işareti yöneticininki kalır");
        (row.PaymentId, row.Decision, row.DecisionRevision, row.DecidedVia).Should().Be(((Guid?)s.PaymentId,
            PaymentMatchDecision.ClosedByReceipt, 1, (BankDecisionSurface?)BankDecisionSurface.ReceiptApproval));
        (await EventsAsync(s.LicenseId)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Action = BankDecisionActions.Evaluated,
            ActorKind = BankDecisionActorKind.System,
            Surface = BankDecisionSurface.ReceiptApproval,
            TxId = (Guid?)s.Tx.Id,
        });
        (await BondsAsync(s.LicenseId)).Select(Bond).Should().Equal(bondsBefore.Select(Bond), "ikinci IBAN bağı öğretilmez");
        (await GapsAsync(s.PaymentId)).Should().BeEmpty();
    }

    /// <summary>(koruma) Karar 12: "Öbür hâller bugünkü gölge yolu" — tek aday lisansın <c>Since</c>'inden eski ya da lisans
    /// <c>enabled</c> değil (bayrak kapatılmış; <c>Since</c> ve bağlantı duruyor): iş bugünkü bağdaştırmayı koşar, satır karar
    /// katmanının dışında (<c>None</c>, revizyon 0) dekonta bağlanır, IBAN öğrenilir; olay ve gap yok. Karar servisi bu lisanslarda
    /// işlem ve kilit açmaz, hiçbir şey yazmaz.</summary>
    [Fact]
    public async Task Since_oncesi_aday_ve_enabled_olmayan_lisans_golge_yolu()
    {
        var beforeSince = await SeedAsync(PaymentStatus.Approved, questions: (true, DateTimeOffset.UtcNow.AddMinutes(-30)));
        var off = await SeedAsync(PaymentStatus.Approved, questions: (false, DateTimeOffset.UtcNow.AddDays(-3)));
        (await GateAsync(beforeSince.LicenseId)).Should().Be(BankQuestionState.Enabled, "ön koşul: aday Since'ten eski");
        (await GateAsync(off.LicenseId)).Should().Be(BankQuestionState.Off, "ön koşul");

        foreach (var (why, s) in new[] { ("Since öncesi aday", beforeSince), ("enabled olmayan lisans", off) })
        {
            await RunAsync(s.PaymentId);

            var row = await RowAsync(s.Tx.Id);
            (row.PaymentId, row.ActualWpfCustomerId, row.Status, row.Decision, row.DecisionRevision, row.DecidedVia).Should().Be(
                ((Guid?)s.PaymentId, (Guid?)s.WpfCustomerId, PaymentMatchStatus.ConfirmedByHuman, PaymentMatchDecision.None, 0,
                    (BankDecisionSurface?)null), $"{why}: gölge yolu, bağ karar katmanının dışında");
            (await EventsAsync(s.LicenseId)).Should().BeEmpty(why);
            (await GapsAsync(s.PaymentId)).Should().BeEmpty(why);
            (await BondsAsync(s.LicenseId)).Should().ContainSingle(why).Which.LearnedFrom.Should().Be(IbanMemorySource.HumanApproval);
        }
    }

    /// <summary>Plan dışı (kontrolcü notu; Görev 10'un sırası, S3b planı Karar 11 e ve 12): <c>enabled</c> lisansta dekont onayı,
    /// önerisi dekontun kişisi olan tek <c>Awaiting</c> soruyu aynı işlemde kapatır (<c>ClosedByReceipt</c>, IBAN <c>HumanApproval</c>,
    /// <c>ReceiptClosed</c>). Onayın zamanladığı iş bundan sonra koşunca dekontu bağlı sayar (plan yok: "zaten bağlı"): satır, IBAN
    /// bağı ve olaylar aynı kalır; ikinci bağ, ikinci IBAN öğretimi ve gap yok.</summary>
    [Fact]
    public async Task Soru_kapanisindan_sonra_is_dekontu_bagli_sayar_ikinci_bag_ve_IBAN_ogretimi_yok()
    {
        var s = await SeedAsync(PaymentStatus.Pending, questions: (true, DateTimeOffset.UtcNow.AddDays(-3)), shadowRow: false);
        using (var scope = _factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>()
                    .EvaluateAsync(s.Tx, BankDecisionSurface.Sink, CancellationToken.None))
                .Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: soru, öneri dekontun müşterisi");
        using (var scope = _factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<PaymentApprovalService>()
                    .ApproveAsync(s.PaymentId, s.TenantId, operatorId: null, choice: null, CancellationToken.None))
                .Outcome.Should().Be(PaymentDecisionOutcome.Decided);
        var closed = await RowAsync(s.Tx.Id);
        (closed.Decision, closed.PaymentId).Should().Be(
            (PaymentMatchDecision.ClosedByReceipt, (Guid?)s.PaymentId), "ön koşul: soru dekontla kapandı");
        var bonds = await BondsAsync(s.LicenseId);
        bonds.Should().ContainSingle("ön koşul: soru kapanışı IBAN öğretti").Which.LearnedFrom.Should().Be(IbanMemorySource.HumanApproval);
        var actions = (await EventsAsync(s.LicenseId)).Select(e => e.Action).ToList();

        await RunAsync(s.PaymentId);

        (await RowAsync(s.Tx.Id)).Should().BeEquivalentTo(closed, o => o.Excluding(m => m.BankTransaction), "ikinci bağ yok");
        (await BondsAsync(s.LicenseId)).Select(Bond).Should().Equal(bonds.Select(Bond), "ikinci IBAN öğretimi yok");
        (await EventsAsync(s.LicenseId)).Select(e => e.Action).Should().Equal(actions, "iş olay yazmaz");
        (await GapsAsync(s.PaymentId)).Should().BeEmpty("bağlı dekont gap'e düşmez");
    }

    /// <summary>KVKK K-6 (S4 kontrolcü kararı 24): onayı açıkça kaldırılmış hesabın (hareketin lisansında ve
    /// <c>ObifinAccountId</c>'sinde <see cref="BankAccount"/> satırı, <c>ApprovedAt</c> boş) hareketi onay bağdaştırmasının adayı
    /// değildir. <c>enabled</c> lisansta dal yazmaz ve iş gölge yolunu koşar; gölge yolu da (<c>enabled</c> olmayan lisansta doğrudan)
    /// adayı eler: bağ, karar, IBAN bağı ve olay yok. Tek adayı elenen dekont <c>NoCandidate</c> gap'ine düşer. Seçim adayı elemeseydi
    /// gölge yolu onayı kaldırılmış hesabın hareketine bağ ve <c>HumanApproval</c> IBAN bağı yazardı (hesap reddinin silme partileriyle
    /// yarışta).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Onayi_kaldirilmis_hesabin_hareketi_onay_bagdastirmasinda_baglanmaz(bool enabled)
    {
        var s = await SeedAsync(PaymentStatus.Approved, questions: (enabled, DateTimeOffset.UtcNow.AddDays(-3)), shadowRow: !enabled);
        await AddAccountAsync(s.LicenseId, s.Tx.ObifinAccountId, approved: false);
        (await GateAsync(s.LicenseId)).Should().Be(enabled ? BankQuestionState.Enabled : BankQuestionState.Off,
            "ön koşul: hâl lisansın bayrağından, hesabın onayı kaldırılmış");

        await RunAsync(s.PaymentId);

        var rows = await RowsAsync(s.Tx.Id);
        rows.Should().NotContain(m => m.PaymentId != null || m.ActualWpfCustomerId != null || m.DecidedAt != null
            || m.Decision != PaymentMatchDecision.None, "bağ ve karar yazılmaz");
        if (enabled) rows.Should().BeEmpty("karar satırı yazılmaz");
        else rows.Should().ContainSingle("gölge satırı yerinde kalır");
        (await WithDbAsync(db => db.PaymentMatches.AnyAsync(m => m.PaymentId == s.PaymentId))).Should().BeFalse("dekont bağlanmaz");
        (await BondsAsync(s.LicenseId)).Should().BeEmpty("IBAN bağı öğretilmez");
        (await EventsAsync(s.LicenseId)).Should().BeEmpty("olay yazılmaz");
        (await GapsAsync(s.PaymentId)).Select(g => g.Reason).Should().Equal(new[] { PaymentMatchGapReason.NoCandidate },
            "tek aday elendi");
    }

    /// <summary>(koruma, S4 kontrolcü kararı 24) Eleme yalnız bu lisansta onayı açıkça kaldırılmış hesabındır: hesap satırı yoksa
    /// (görüş yok), hesap onaylıysa ya da aynı <c>ObifinAccountId</c>'li onaysız satır başka lisanstaysa hareket bugünkü gibi bağlanır;
    /// <c>enabled</c>'da kararla aynı kayıtta (<c>ClosedByReceipt</c>), değilse gölge bağla.</summary>
    [Theory]
    [InlineData(true, "yok")]
    [InlineData(false, "yok")]
    [InlineData(true, "onayli")]
    [InlineData(false, "onayli")]
    [InlineData(true, "baska-lisansta-onaysiz")]
    [InlineData(false, "baska-lisansta-onaysiz")]
    public async Task Hesap_satiri_yok_onayli_ya_da_baska_lisansta_onaysiz_hareket_bugunku_gibi_baglanir(bool enabled, string account)
    {
        var s = await SeedAsync(PaymentStatus.Approved, questions: (enabled, DateTimeOffset.UtcNow.AddDays(-3)), shadowRow: !enabled);
        if (account == "onayli") await AddAccountAsync(s.LicenseId, s.Tx.ObifinAccountId, approved: true);
        if (account == "baska-lisansta-onaysiz")
            await AddAccountAsync(await AddLicenseAsync(), s.Tx.ObifinAccountId, approved: false);

        await RunAsync(s.PaymentId);

        var row = await RowAsync(s.Tx.Id);
        (row.PaymentId, row.ActualWpfCustomerId, row.Decision).Should().Be(((Guid?)s.PaymentId, (Guid?)s.WpfCustomerId,
            enabled ? PaymentMatchDecision.ClosedByReceipt : PaymentMatchDecision.None), $"{account}: bugünkü gibi bağlanır");
        (await BondsAsync(s.LicenseId)).Should().ContainSingle(account).Which.LearnedFrom.Should().Be(IbanMemorySource.HumanApproval);
        (await GapsAsync(s.PaymentId)).Should().BeEmpty(account);
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Lisansın Obifin hesabı (kaydeder); <paramref name="approved"/> yanlışsa onayı kaldırılmış (yönetici reddi).</summary>
    private Task AddAccountAsync(Guid license, long obifinAccountId, bool approved) =>
        WithDbAsync(async db =>
        {
            var now = DateTimeOffset.UtcNow;
            db.BankAccounts.Add(new BankAccount
            {
                Id = Guid.NewGuid(), LicenseId = license, ObifinAccountId = obifinAccountId, BankaKodu = "qnb", IbanMasked = "TR..",
                Active = true, RefreshedAt = now, ApprovedAt = approved ? now.AddDays(-10) : null,
            });
            return await db.SaveChangesAsync();
        });

    /// <summary>Başka bir lisans (kaydeder): bayrak kapalı, kimlik alanları üretilir.</summary>
    private async Task<Guid> AddLicenseAsync()
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = Guid.NewGuid(), LicenseKey = $"rj-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            });
            return await db.SaveChangesAsync();
        });
        return id;
    }

    private static string Letters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>IBAN bağının karşılaştırılan alanları.</summary>
    private static (Guid Id, Guid WpfCustomerId, IbanMemorySource LearnedFrom, Guid? Source, DateTimeOffset CreatedAt,
        DateTimeOffset? LastConfirmedAt) Bond(CustomerIbanMemory b) =>
        (b.Id, b.WpfCustomerId, b.LearnedFrom, b.SourceBankTransactionId, b.CreatedAt, b.LastConfirmedAt);

    private async Task<T> WithDbAsync<T>(Func<LicenseDbContext, Task<T>> read)
    {
        using var scope = _factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    /// <summary>Lisansın gerçek soru hâli, fabrikanın banka ayarıyla.</summary>
    private async Task<BankQuestionState> GateAsync(Guid license)
    {
        using var scope = _factory.Services.CreateScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license, bank,
            CancellationToken.None)).State;
    }

    /// <summary>Kişinin öbür satırı (kaydeder): aynı grup, başka platform, üretilmiş kullanıcı adı.</summary>
    private async Task<Guid> AddCustomerAsync(Guid license, string group)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = "tiktok", Username = $"tt_{Letters(10)}", GroupId = group,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            return await db.SaveChangesAsync();
        });
        return id;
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
            return await db.SaveChangesAsync();
        });

    private Task<PaymentMatch> RowAsync(Guid txId) =>
        WithDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId));

    private Task<List<PaymentMatch>> RowsAsync(Guid txId) =>
        WithDbAsync(db => db.PaymentMatches.AsNoTracking().Where(m => m.BankTransactionId == txId).ToListAsync());

    private Task<List<BankDecisionEvent>> EventsAsync(Guid license) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking().Where(e => e.LicenseId == license)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync());

    private Task<List<PaymentMatchGap>> GapsAsync(Guid paymentId) =>
        WithDbAsync(db => db.PaymentMatchGaps.AsNoTracking().Where(g => g.PaymentId == paymentId).ToListAsync());

    private Task<List<CustomerIbanMemory>> BondsAsync(Guid license) =>
        WithDbAsync(db => db.CustomerIbanMemories.AsNoTracking().Where(m => m.LicenseId == license)
            .OrderBy(m => m.CreatedAt).ToListAsync());

    /// <summary>Özetin IBAN durumu (kaydeder): paylaşılmamış; verilirse itirazlı.</summary>
    private Task AddIbanStateAsync(Guid license, string hash, DateTimeOffset lastTransferAt, bool disputed = false) =>
        WithDbAsync(async db =>
        {
            db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = license, IbanHash = hash, Disputed = disputed, LastTransferAt = lastTransferAt,
                UpdatedAt = lastTransferAt,
            });
            return await db.SaveChangesAsync();
        });

    private Task<BankIbanState> IbanStateAsync(Guid license, string hash) =>
        WithDbAsync(db => db.BankIbanStates.AsNoTracking().SingleAsync(x => x.LicenseId == license && x.IbanHash == hash));
}
