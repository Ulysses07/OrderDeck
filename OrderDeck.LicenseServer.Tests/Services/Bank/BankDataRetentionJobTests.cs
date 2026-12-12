using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Observability;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>Banka verisi saklama tablosu (KVKK K-6, Ö-14, karar 5): süreler işlem tarihinden, çekimden en az 7 gün; her imha
/// kalıcı kayıt yazar; iş düşerse e-posta. Gerçek SQL Server'daki çevirisi <see cref="BankDataRetentionRelationalTests"/>.</summary>
public sealed class BankDataRetentionJobTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    /// <summary>Her SaveChanges'te kaç satırın güncellendiğini kaydeder: parti sınırı kanıtı.</summary>
    private sealed class ModifiedCountInterceptor : SaveChangesInterceptor
    {
        public List<int> ModifiedPerSave { get; } = new();

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ModifiedPerSave.Add(eventData.Context!.ChangeTracker.Entries().Count(e => e.State == EntityState.Modified));
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Kurulan her kaydı düşürür (yalnız <see cref="Armed"/> iken): DB kesintisi benzetimi.</summary>
    private sealed class FailingSaveInterceptor : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => Armed ? throw new DbUpdateException("DB kesintisi benzetimi") : ValueTask.FromResult(result);
    }

    private static LicenseDbContext NewDb(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"bank-ret-{Guid.NewGuid():N}");
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new LicenseDbContext(options.Options);
    }

    private static AdminJobAlerts Alerts(TestEmailSender email)
        => new(email, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [AdminJobAlerts.AlertEmailKey] = $"ops-{Guid.NewGuid():N}@example.test",
        }).Build(), NullLogger<AdminJobAlerts>.Instance);

    private static BankDataRetentionJob Job(LicenseDbContext db, TestEmailSender? email = null)
        => new(db, Options.Create(new BankOptions { HashKey = new string('k', 32) }), Alerts(email ?? new TestEmailSender()),
            NullLogger<BankDataRetentionJob>.Instance);

    /// <summary>İşlem tarihi <paramref name="age"/> önce; çekim aynı an ya da <paramref name="fetchedAge"/> önce.</summary>
    private static BankTransaction Row(TimeSpan age, TimeSpan? fetchedAge = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = Guid.NewGuid(), ObifinId = Random.Shared.NextInt64(1, 1_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 10m, Currency = "TL",
        OccurredAt = DateTimeOffset.UtcNow - age, FetchedAt = DateTimeOffset.UtcNow - (fetchedAge ?? age),
        Description = "aciklama", CounterpartyName = "ad", RawJson = "{}",
    };

    private static BankTransaction Row(int ageDays) => Row(TimeSpan.FromDays(ageDays));

    /// <summary><paramref name="linked"/>: insan kararıyla bir müşteriye bağlı (gerçek müşteri dolu).</summary>
    private static PaymentMatch MatchFor(BankTransaction tx, bool linked, string? evidence = "kanıt metni") => new()
    {
        Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, Evidence = evidence,
        ActualWpfCustomerId = linked ? Guid.NewGuid() : null, DecidedAt = linked ? DateTimeOffset.UtcNow : null,
        Layer = PaymentMatchLayer.NameAmount, Status = linked ? PaymentMatchStatus.ManualOnly : PaymentMatchStatus.Proposed,
        CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
    };

    private static CustomerIbanMemory Memory(DateTimeOffset createdAt, DateTimeOffset? lastConfirmedAt) => new()
    {
        Id = Guid.NewGuid(), LicenseId = Guid.NewGuid(), WpfCustomerId = Guid.NewGuid(), IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
        IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = createdAt, LastConfirmedAt = lastConfirmedAt,
    };

    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Lisans × özet başına IBAN durumu; son havale <paramref name="lastTransferAt"/>.</summary>
    private static BankIbanState IbanState(Guid licenseId, DateTimeOffset lastTransferAt, string? hash = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, IbanHash = hash ?? NewHash(), LastTransferAt = lastTransferAt,
        UpdatedAt = lastTransferAt,
    };

    [Fact]
    public async Task Ham_kayit_islem_tarihinden_30_gun_sonra_bosaltilir()
    {
        using var db = NewDb();
        var inside = Row(TimeSpan.FromDays(30) - Minute); var outside = Row(TimeSpan.FromDays(30) + Minute);
        db.BankTransactions.AddRange(inside, outside);
        db.PaymentMatches.AddRange(MatchFor(inside, linked: true), MatchFor(outside, linked: true));
        await db.SaveChangesAsync();

        await Job(db).RunAsync(CancellationToken.None);

        (await db.BankTransactions.FindAsync(inside.Id))!.RawJson.Should().NotBeNull("30 günün bir dakika içinde");
        var o = (await db.BankTransactions.FindAsync(outside.Id))!;
        o.RawJson.Should().BeNull("30 günü bir dakika geçti");
        o.Description.Should().Be("aciklama", "eşleşen havalenin açıklaması 180 güne kadar kalır");
    }

    [Fact]
    public async Task Eslesmeyen_havalenin_aciklamasi_ve_adi_30_gunde_eslesenin_kalir()
    {
        // KVKK K-4 öneri 2: müşteri olmayan gönderenin (pazaryeri, iade, yakın) açıklaması kısa sürede silinir.
        using var db = NewDb();
        var unmatched = Row(TimeSpan.FromDays(30) + Minute);
        var proposedOnly = Row(TimeSpan.FromDays(30) + Minute);
        var linked = Row(TimeSpan.FromDays(30) + Minute);
        var young = Row(TimeSpan.FromDays(30) - Minute);
        db.BankTransactions.AddRange(unmatched, proposedOnly, linked, young);
        db.PaymentMatches.AddRange(MatchFor(proposedOnly, linked: false), MatchFor(linked, linked: true));
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        r.UnmatchedDescriptionsPurged.Should().Be(2, "öneri eşleşme değildir");
        foreach (var id in new[] { unmatched.Id, proposedOnly.Id })
        {
            var t = (await db.BankTransactions.FindAsync(id))!;
            t.Description.Should().BeNull(); t.CounterpartyName.Should().BeNull(); t.DescriptionPurgedAt.Should().NotBeNull();
            t.Amount.Should().Be(10m, "tutar ve tarih 180 güne kadar kalır");
        }
        (await db.BankTransactions.FindAsync(linked.Id))!.Description.Should().Be("aciklama");
        (await db.BankTransactions.FindAsync(young.Id))!.Description.Should().Be("aciklama");
    }

    [Fact]
    public async Task Ham_kayit_ve_eslesmeyen_aciklama_cekim_anindan_degil_islem_tarihinden_sayilir()
    {
        // KVKK Ö-14'ün ana bulgusu: süreler çekim anından işliyordu, ilk çekimdeki eski havale ~270 gün kalıyordu. İşlem tarihi 40
        // gün, çekim 10 gün önce: çekimden sonraki 7 günlük alt sınır geçti, çekimden 30 gün dolmadı. Ham kayıt ve eşleşmeyenin
        // açıklaması gitmeli; 2. ya da 3. adımın koşulu çekim anına dönerse bu test düşer (öbür testlerde iki an ya eşit ya da
        // satır 1. adımda siliniyor).
        using var db = NewDb();
        var unmatched = Row(TimeSpan.FromDays(40), fetchedAge: TimeSpan.FromDays(10));
        var linked = Row(TimeSpan.FromDays(40), fetchedAge: TimeSpan.FromDays(10));
        var unmatchedMatch = MatchFor(unmatched, linked: false); var linkedMatch = MatchFor(linked, linked: true);
        db.BankTransactions.AddRange(unmatched, linked);
        db.PaymentMatches.AddRange(unmatchedMatch, linkedMatch);
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        (r.RawPurged, r.UnmatchedDescriptionsPurged, r.EvidencePurged).Should().Be((2, 1, 1));
        var u = (await db.BankTransactions.FindAsync(unmatched.Id))!;
        (u.RawJson, u.Description, u.CounterpartyName).Should().Be(((string?)null, (string?)null, (string?)null));
        u.DescriptionPurgedAt.Should().NotBeNull();
        (await db.PaymentMatches.FindAsync(unmatchedMatch.Id))!.Evidence.Should().BeNull("gerekçe metni açıklamayla gider");
        var l = (await db.BankTransactions.FindAsync(linked.Id))!;
        l.RawJson.Should().BeNull("ham kayıt eşleşende de işlem tarihinden 30 günde gider");
        (l.Description, l.CounterpartyName, l.DescriptionPurgedAt).Should().Be(("aciklama", "ad", (DateTimeOffset?)null));
        (await db.PaymentMatches.FindAsync(linkedMatch.Id))!.Evidence.Should().Be("kanıt metni");
    }

    [Fact]
    public async Task Gerekce_metni_hareketin_aciklamasiyla_birlikte_gider_satirin_olusturulma_anina_bakilmaz()
    {
        // KVKK Ö-14: gerekçe metni bağlı hareketin tarihine bağlanır. Tarama ya da elle eşleme satırı geç oluşturduysa metin
        // daha geç silinmez; eski bir satırın genç hareketteki gerekçesi de satırın yaşı yüzünden erken gitmez.
        using var db = NewDb();
        var old = Row(TimeSpan.FromDays(30) + Minute); var young = Row(TimeSpan.FromDays(10));
        var oldMatch = MatchFor(old, linked: false); var youngMatch = MatchFor(young, linked: false);
        oldMatch.CreatedAt = DateTimeOffset.UtcNow;
        youngMatch.CreatedAt = DateTimeOffset.UtcNow.AddDays(-200);
        db.BankTransactions.AddRange(old, young);
        db.PaymentMatches.AddRange(oldMatch, youngMatch);
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        r.EvidencePurged.Should().Be(1);
        var o = (await db.PaymentMatches.FindAsync(oldMatch.Id))!;
        o.Evidence.Should().BeNull("hareketin açıklaması 30 günde gitti, satır dün oluşturulmuş olsa da");
        o.Status.Should().Be(PaymentMatchStatus.Proposed, "yalnız gerekçe metni boşaltılır, satır kalır");
        o.UpdatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), "her yazan eşzamanlılık jetonunu ilerletir");
        (await db.PaymentMatches.FindAsync(youngMatch.Id))!.Evidence.Should().Be("kanıt metni", "hareketin açıklaması duruyor");
    }

    [Fact]
    public async Task Yalniz_dekont_bagi_olan_hareket_eslesen_sayilir_aciklamasi_ve_gerekcesi_kalir()
    {
        // "Eşleşen" = gerçek müşteri YA DA dekont bağı (PaymentId). Gap çözümüyle dekonta bağlanmış ama gerçek müşterisi boş satır
        // 30 günde açıklamasını kaybetmemeli; "eşleşmeyen" sorgusunun ikinci koşulu başka hiçbir testte sınanmıyor.
        using var db = NewDb();
        var tx = Row(TimeSpan.FromDays(30) + Minute);
        var match = MatchFor(tx, linked: false);
        match.PaymentId = Guid.NewGuid();
        match.Status = PaymentMatchStatus.ConfirmedByHuman;
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(match);
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        r.UnmatchedDescriptionsPurged.Should().Be(0);
        var t = (await db.BankTransactions.FindAsync(tx.Id))!;
        (t.Description, t.CounterpartyName, t.DescriptionPurgedAt).Should().Be(("aciklama", "ad", (DateTimeOffset?)null));
        (await db.PaymentMatches.FindAsync(match.Id))!.Evidence.Should().Be("kanıt metni");
    }

    [Fact]
    public async Task Hareket_eslesme_ve_gap_180_gunde_silinir()
    {
        using var db = NewDb();
        var old = Row(TimeSpan.FromDays(180) + Minute); var young = Row(TimeSpan.FromDays(180) - Minute);
        db.BankTransactions.AddRange(old, young);
        db.PaymentMatches.AddRange(MatchFor(old, linked: true), MatchFor(young, linked: true));
        var oldGap = new PaymentMatchGap { Id = Guid.NewGuid(), LicenseId = Guid.NewGuid(), PaymentId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-181) };
        var youngGap = new PaymentMatchGap { Id = Guid.NewGuid(), LicenseId = Guid.NewGuid(), PaymentId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-179) };
        db.PaymentMatchGaps.AddRange(oldGap, youngGap);
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        (r.TransactionsDeleted, r.MatchesDeleted, r.GapsDeleted).Should().Be((1, 1, 1));
        (await db.BankTransactions.Select(t => t.Id).ToListAsync()).Should().BeEquivalentTo(new[] { young.Id });
        (await db.PaymentMatches.Select(m => m.BankTransactionId).ToListAsync()).Should().BeEquivalentTo(new[] { young.Id });
        (await db.PaymentMatchGaps.Select(g => g.Id).ToListAsync()).Should().BeEquivalentTo(new[] { youngGap.Id });
    }

    [Fact]
    public async Task Gec_cekilen_eski_hareket_cekimden_7_gun_gecmeden_dokunulmaz()
    {
        // Banka geç muhasebeleştirdi: işlem tarihi 200 gün önce, çekim dün. Eşleştirme ve dekont bağdaştırması yetişsin.
        using var db = NewDb();
        var late = Row(TimeSpan.FromDays(200), fetchedAge: TimeSpan.FromDays(1));
        var lateDue = Row(TimeSpan.FromDays(200), fetchedAge: TimeSpan.FromDays(7) + Minute);
        db.BankTransactions.AddRange(late, lateDue);
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        var t = (await db.BankTransactions.FindAsync(late.Id))!;
        t.RawJson.Should().NotBeNull(); t.Description.Should().Be("aciklama");
        r.TransactionsDeleted.Should().Be(1, "alt sınır yalnız çekimden sonraki 7 gündür: max(işlem tarihi + 180, çekim + 7)");
        (await db.BankTransactions.AnyAsync(x => x.Id == lateDue.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Iban_bagi_son_dogrulamadan_12_ay_sonra_silinir()
    {
        using var db = NewDb();
        var now = DateTimeOffset.UtcNow;
        var staleConfirmed = Memory(now.AddMonths(-20), now.AddMonths(-12).AddDays(-1));
        var recentlyConfirmed = Memory(now.AddMonths(-20), now.AddMonths(-1));
        var staleNeverConfirmed = Memory(now.AddMonths(-12).AddDays(-1), null);
        var youngNeverConfirmed = Memory(now.AddMonths(-1), null);
        db.CustomerIbanMemories.AddRange(staleConfirmed, recentlyConfirmed, staleNeverConfirmed, youngNeverConfirmed);
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        r.IbanMemoriesDeleted.Should().Be(2);
        (await db.CustomerIbanMemories.Select(m => m.Id).ToListAsync())
            .Should().BeEquivalentTo(new[] { recentlyConfirmed.Id, youngNeverConfirmed.Id });
    }

    [Fact]
    public async Task IBAN_durumu_son_havaleden_12_ay_sonra_silinir_siniri_kalir()
    {
        // Spec §2.5: IBAN özeti kişisel veri sayılır; durum satırı son havaleden (LastTransferAt) 12 ay sonra silinir. Bu
        // özetlerin bağı yok (Karar 13'ün bağ koşulu ayrı testte). İmha kaydı satırın lisansı başına.
        using var db = NewDb();
        var now = DateTimeOffset.UtcNow;
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var expiredA = IbanState(a, now.AddMonths(-12).AddDays(-1));
        var olderA = IbanState(a, now.AddMonths(-30));
        var expiredB = IbanState(b, now.AddMonths(-12).AddDays(-1));
        var inside = IbanState(a, now.AddMonths(-12).AddDays(1));
        db.BankIbanStates.AddRange(expiredA, olderA, expiredB, inside);
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        r.IbanStates.Should().Be(3);
        (await db.BankIbanStates.Select(s => s.Id).ToListAsync()).Should().BeEquivalentTo(new[] { inside.Id },
            "12 ayın bir gün içindeki satır kalır");
        var records = await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == "BankIbanStates").ToListAsync();
        records.Select(x => (x.LicenseId, x.RowCount)).Should().BeEquivalentTo(new[] { ((Guid?)a, 2), ((Guid?)b, 1) });
        records.Should().OnlyContain(x => x.Action == DataDestruction.Actions.Deleted
            && x.Criterion == "LastTransferAt+12ay, bağ yok" && x.Trigger == DataDestruction.Triggers.Retention
            && x.Actor == DataDestruction.SystemActor);
    }

    [Fact]
    public async Task IBAN_durumu_silmesi_cekim_tabanina_bakmaz()
    {
        // Durum satırı harekete bağlı değil (Karar 13): çekim tabanı (FetchedAt+7g) uygulanmaz. Aynı özetin geç çekilmiş eski
        // hareketi (işlem 400 gün önce, çekim dün) hareketin kendisini tutar, durum satırını tutmaz.
        using var db = NewDb();
        var now = DateTimeOffset.UtcNow;
        var lic = Guid.NewGuid(); var hash = NewHash();
        var late = Row(TimeSpan.FromDays(400), fetchedAge: TimeSpan.FromDays(1));
        late.LicenseId = lic; late.CounterpartyIbanHash = hash;
        var state = IbanState(lic, late.OccurredAt, hash);
        db.BankTransactions.Add(late);
        db.BankIbanStates.Add(state);
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        r.IbanStates.Should().Be(1);
        (await db.BankIbanStates.AnyAsync(s => s.Id == state.Id)).Should().BeFalse();
        (await db.BankTransactions.AnyAsync(t => t.Id == late.Id)).Should().BeTrue("hareket çekimden 7 gün geçmeden dokunulmaz");
        (await db.DataDestructionRecords.AsNoTracking().SingleAsync(x => x.Target == "BankIbanStates")).Criterion
            .Should().NotContain("FetchedAt");
    }

    [Fact]
    public async Task Bagi_yasayan_ozetin_IBAN_durumu_LastTransferAt_eski_olsa_da_kalir()
    {
        // Karar 13'ün bağ koşulu: LastTransferAt'i yalnız karar katmanı ilerletir, bağın LastConfirmedAt'ini gölge öğrenme ve
        // elle eşleme bayrak kapalıyken de tazeler. Bağ yaşarken durum düşseydi Disputed ve Shared (otomatik onayın freni)
        // kaybolurdu. Bağın süresi dolarsa aynı koşuda önce bağ (5. adım), sonra durum (6. adım) gider. Lisans × özet: başka
        // lisanstaki aynı özetin bağı durumu tutmaz.
        using var db = NewDb();
        var now = DateTimeOffset.UtcNow;
        var lic = Guid.NewGuid(); var other = Guid.NewGuid();
        var heldHash = NewHash(); var staleBondHash = NewHash(); var otherLicenseHash = NewHash();
        var held = IbanState(lic, now.AddMonths(-13), heldHash);
        held.Disputed = true; held.Shared = true;
        var heldMemory = Memory(now.AddMonths(-20), now.AddMonths(-2));
        heldMemory.LicenseId = lic; heldMemory.IbanHash = heldHash;
        var staleBond = IbanState(lic, now.AddMonths(-13), staleBondHash);
        var staleMemory = Memory(now.AddMonths(-20), now.AddMonths(-12).AddDays(-1));
        staleMemory.LicenseId = lic; staleMemory.IbanHash = staleBondHash;
        var otherLicenseBond = IbanState(lic, now.AddMonths(-13), otherLicenseHash);
        var otherMemory = Memory(now.AddMonths(-20), now.AddMonths(-1));
        otherMemory.LicenseId = other; otherMemory.IbanHash = otherLicenseHash;
        db.BankIbanStates.AddRange(held, staleBond, otherLicenseBond);
        db.CustomerIbanMemories.AddRange(heldMemory, staleMemory, otherMemory);
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        (r.IbanMemoriesDeleted, r.IbanStates).Should().Be((1, 2));
        var kept = await db.BankIbanStates.AsNoTracking().SingleAsync();
        kept.Id.Should().Be(held.Id, "bağı yaşayan özetin durumu kalır");
        (kept.Disputed, kept.Shared).Should().Be((true, true));
        kept.LastTransferAt.Should().Be(held.LastTransferAt);
        (await db.CustomerIbanMemories.Select(m => m.Id).ToListAsync())
            .Should().BeEquivalentTo(new[] { heldMemory.Id, otherMemory.Id });
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == "BankIbanStates")
                .Select(x => new { x.LicenseId, x.RowCount }).ToListAsync())
            .Should().BeEquivalentTo(new[] { new { LicenseId = (Guid?)lic, RowCount = 2 } },
                "yalnız silinen iki satır sayılır; bağı yaşayanın imha kaydı yok");
    }

    [Fact]
    public async Task Hareket_180_gunde_silinince_banka_odemesi_tahsis_bakiye_olay_ve_kargo_adimi_kalir_soru_duser()
    {
        // (koruma; spec §12 "180. gün ... silmeleri reddedilmez", §15 S4 test listesi) Payment, tahsis, bakiye satırı, olay ve
        // kargo adımı hareketsiz yaşar; bekleyen soru (eşleşme satırı) hareketle gider. Gerçek FK'larla eşi
        // BankDataRetentionRelationalTests'te.
        using var db = NewDb();
        var tx = Row(181);
        var customer = Guid.NewGuid();
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = tx.LicenseId, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.BankHuman, Amount = tx.Amount, PaidAt = tx.OccurredAt, PayerName = "",
            ReferansNo = $"bank:{tx.Id:N}:1", ApprovedAt = tx.FetchedAt, BankTransactionId = tx.Id, WpfCustomerId = customer,
            CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
        };
        var allocation = new PaymentExpectationAllocation
        {
            Id = Guid.NewGuid(), LicenseId = tx.LicenseId, PaymentId = payment.Id, ExpectationId = Guid.NewGuid(),
            Kind = PaymentAllocationKind.Payment, Amount = tx.Amount, CreatedAt = tx.FetchedAt,
        };
        var balance = new CustomerBalanceTransaction
        {
            Id = Guid.NewGuid(), LicenseId = tx.LicenseId, WpfCustomerId = customer, Amount = 5m, Kind = "manual-adjustment",
            CreatedByCustomerId = Guid.NewGuid(), CreatedAt = tx.FetchedAt,
        };
        var evt = new BankDecisionEvent
        {
            Id = Guid.NewGuid(), LicenseId = tx.LicenseId, CreatedAt = tx.FetchedAt, TxId = tx.Id, PaymentId = payment.Id,
            ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel, Action = BankDecisionActions.Confirmed,
            RuleVersion = 1, WpfCustomerId = customer,
        };
        var step = new PaymentShipmentStep
        {
            Id = Guid.NewGuid(), PaymentId = payment.Id, LicenseId = tx.LicenseId, CustomerKey = $"{Guid.NewGuid():N}",
            State = PaymentShipmentStepState.Waiting, CreatedAt = tx.FetchedAt, StateChangedAt = tx.FetchedAt,
        };
        var question = MatchFor(tx, linked: false);
        question.Decision = PaymentMatchDecision.Awaiting;
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(question);
        db.Payments.Add(payment);
        db.PaymentExpectationAllocations.Add(allocation);
        db.CustomerBalanceTransactions.Add(balance);
        db.BankDecisionEvents.Add(evt);
        db.PaymentShipmentSteps.Add(step);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var r = await Job(db).RunAsync(CancellationToken.None);

        (r.TransactionsDeleted, r.MatchesDeleted).Should().Be((1, 1));
        (await db.BankTransactions.AnyAsync(t => t.Id == tx.Id)).Should().BeFalse();
        (await db.PaymentMatches.AnyAsync(m => m.Id == question.Id)).Should().BeFalse("bekleyen soru hareketle düşer");
        var p = await db.Payments.AsNoTracking().SingleAsync(x => x.Id == payment.Id);
        (p.Status, p.BankTransactionId, p.WpfCustomerId, p.Amount).Should().Be((PaymentStatus.Approved, (Guid?)tx.Id,
            (Guid?)customer, tx.Amount));
        (await db.PaymentExpectationAllocations.AsNoTracking().SingleAsync(x => x.Id == allocation.Id)).PaymentId
            .Should().Be(payment.Id);
        (await db.CustomerBalanceTransactions.AsNoTracking().SingleAsync(x => x.Id == balance.Id)).Amount.Should().Be(5m);
        var e = await db.BankDecisionEvents.AsNoTracking().SingleAsync(x => x.Id == evt.Id);
        (e.TxId, e.PaymentId, e.WpfCustomerId).Should().Be(((Guid?)tx.Id, (Guid?)payment.Id, (Guid?)customer));
        (await db.PaymentShipmentSteps.AsNoTracking().SingleAsync(x => x.Id == step.Id)).State
            .Should().Be(PaymentShipmentStepState.Waiting);
    }

    [Fact]
    public async Task Karari_onayli_satirin_aciklamasi_PaymentId_bos_olsa_da_kalir()
    {
        // Spec §12 493 (Karar 15): Approved, AutoApproved ve ClosedByReceipt "eşleşen" sayılır. Bugün onaylı her satırda
        // PaymentId dolu; ileride ödeme bağını boşaltıp kararı tutan bir yol (KVKK) açıklamayı 30. günde düşürmesin.
        // Öbür kararların (soru, kapatılmış, eşleşmemiş, dışlanmış) açıklaması eşleşmeyen saklamasıyla gider.
        using var db = NewDb();
        var kept = new[] { PaymentMatchDecision.Approved, PaymentMatchDecision.AutoApproved, PaymentMatchDecision.ClosedByReceipt };
        var purged = new[]
        {
            PaymentMatchDecision.Awaiting, PaymentMatchDecision.Dismissed, PaymentMatchDecision.Unmatched,
            PaymentMatchDecision.Excluded,
        };
        var rows = kept.Concat(purged).Select(d =>
        {
            var tx = Row(TimeSpan.FromDays(30) + Minute);
            var m = MatchFor(tx, linked: false);
            m.Decision = d;
            return (Decision: d, Tx: tx, Match: m);
        }).ToList();
        db.BankTransactions.AddRange(rows.Select(x => x.Tx));
        db.PaymentMatches.AddRange(rows.Select(x => x.Match));
        await db.SaveChangesAsync();

        var r = await Job(db).RunAsync(CancellationToken.None);

        r.UnmatchedDescriptionsPurged.Should().Be(purged.Length);
        foreach (var (decision, tx, match) in rows)
        {
            var t = await db.BankTransactions.AsNoTracking().SingleAsync(x => x.Id == tx.Id);
            if (kept.Contains(decision))
            {
                (t.Description, t.CounterpartyName, t.DescriptionPurgedAt).Should().Be(("aciklama", "ad", (DateTimeOffset?)null),
                    $"{decision} eşleşen sayılır");
                (await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.Id == match.Id)).Evidence.Should().Be("kanıt metni");
            }
            else
            {
                (t.Description, t.CounterpartyName).Should().Be(((string?)null, (string?)null), $"{decision} eşleşen değildir");
            }
        }
    }

    [Fact]
    public async Task Kosu_kaydi_olcutu_sutun_sinirina_sigar()
    {
        // Karar 13: eski biçim iki yeni süreyle ≈ 112 karakter olurdu, sütun 100 (SQL Server her gün düşerdi, InMemory
        // yakalamaz). Ölçüt imha özetinin CSV'sine olduğu gibi girer: + ile başlayan hücreyi tablolama programı formül sayar.
        using var db = NewDb();

        await Job(db).RunAsync(CancellationToken.None);

        var criterion = (await db.DataDestructionRecords.AsNoTracking()
            .SingleAsync(x => x.Action == DataDestruction.Actions.RunCompleted)).Criterion;
        var max = db.Model.FindEntityType(typeof(OrderDeck.LicenseServer.Domain.DataDestructionRecord))!
            .FindProperty("Criterion")!.GetMaxLength();
        max.Should().NotBeNull();
        criterion.Length.Should().BeLessThanOrEqualTo(max!.Value);
        criterion.Should().Be("işl.+180g / ham 30g / eşl.dışı 30g / bağ 12ay / IBAN durumu 12ay / olay 24ay / çekim+7g");
        "=+-@".Should().NotContain(criterion[..1], "CSV formül kuralı: ölçüt harfle başlar");
        char.IsLetter(criterion[0]).Should().BeTrue();
    }

    [Fact]
    public async Task Her_imha_partisi_kisisel_veri_icermeyen_kalici_kaydi_lisans_basina_yazar()
    {
        // Görev 9 incelemesi: yayıncı kendi verisinin imha kanıtını isteyebilir — lisansları karıştıran parti satırın lisansı
        // başına ayrı kayıt yazar, LicenseId null kalmaz.
        using var db = NewDb();
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        BankTransaction For(Guid lic, int ageDays) { var t = Row(ageDays); t.LicenseId = lic; return t; }
        var old = For(a, 200);
        var unmatchedB = For(b, 100);
        db.BankTransactions.AddRange(old, For(a, 100), For(a, 100), unmatchedB);
        db.PaymentMatches.AddRange(MatchFor(old, linked: true), MatchFor(unmatchedB, linked: false));
        var gap = new PaymentMatchGap { Id = Guid.NewGuid(), LicenseId = b, PaymentId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-181) };
        db.PaymentMatchGaps.Add(gap);
        var memory = Memory(DateTimeOffset.UtcNow.AddMonths(-13), null); memory.LicenseId = a;
        db.CustomerIbanMemories.Add(memory);
        await db.SaveChangesAsync();

        await Job(db).RunAsync(CancellationToken.None);

        var records = await db.DataDestructionRecords.AsNoTracking()
            .Where(r => r.Action != DataDestruction.Actions.RunCompleted).ToListAsync();
        records.Should().OnlyContain(r => r.Trigger == DataDestruction.Triggers.Retention && r.Actor == DataDestruction.SystemActor
            && r.LicenseId != null);
        records.Where(r => r.Action == DataDestruction.Actions.Deleted).Select(r => (r.Target, r.LicenseId, r.RowCount))
            .Should().BeEquivalentTo(new[]
            {
                ("BankTransactions", (Guid?)a, 1), ("PaymentMatches", (Guid?)a, 1), ("PaymentMatchGaps", (Guid?)b, 1),
                ("CustomerIbanMemories", (Guid?)a, 1),
            });
        records.Where(r => r.Target == "BankTransactions.RawJson").Select(r => (r.LicenseId, r.RowCount, r.Action))
            .Should().BeEquivalentTo(new[]
            {
                ((Guid?)a, 2, DataDestruction.Actions.Nulled), ((Guid?)b, 1, DataDestruction.Actions.Nulled),
            });
        records.Where(r => r.Target == "BankTransactions.Description+CounterpartyName").Select(r => (r.LicenseId, r.RowCount))
            .Should().BeEquivalentTo(new[] { ((Guid?)a, 2), ((Guid?)b, 1) });
        records.Where(r => r.Target == "PaymentMatches.Evidence").Select(r => (r.LicenseId, r.RowCount))
            .Should().BeEquivalentTo(new[] { ((Guid?)b, 1) });
    }

    [Fact]
    public async Task Silinecek_satir_olmayan_kosu_da_kosu_kaydi_birakir()
    {
        // İç imha prosedürü §4.2-3: her çalışma kayıt bırakır, "son başarılı çalışma" tablodan (ve dış kopyadan) okunur.
        using var db = NewDb();
        db.BankTransactions.Add(Row(1));
        await db.SaveChangesAsync();

        await Job(db).RunAsync(CancellationToken.None);

        (await db.DataDestructionRecords.AsNoTracking().ToListAsync()).Should().ContainSingle()
            .Which.Should().Match<OrderDeck.LicenseServer.Domain.DataDestructionRecord>(r =>
                r.Action == DataDestruction.Actions.RunCompleted && r.Target == BankDataRetentionJob.JobId && r.RowCount == 0
                && r.Trigger == DataDestruction.Triggers.Retention && r.Actor == DataDestruction.SystemActor && r.LicenseId == null
                && !r.Criterion.Contains(';'));
    }

    [Fact]
    public async Task Parti_boyutunu_asan_satirlar_parti_parti_bosaltilir_izleyici_birikmez()
    {
        // İlk koşu (ya da uzun kesintiden sonraki) on binlerce satırı tek listede belleğe almasın: her SaveChanges en
        // fazla BatchSize satır yazar, partiler arasında izleyici boşaltılır.
        var counter = new ModifiedCountInterceptor();
        using var db = NewDb(counter);
        var total = BankDataRetentionJob.BatchSize * 2 + 1;
        db.BankTransactions.AddRange(Enumerable.Range(0, total).Select(_ => Row(100)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        counter.ModifiedPerSave.Clear();

        var r = await Job(db).RunAsync(CancellationToken.None);

        r.RawPurged.Should().Be(total); r.UnmatchedDescriptionsPurged.Should().Be(total);
        counter.ModifiedPerSave.Should().HaveCountGreaterThan(1);
        counter.ModifiedPerSave.SkipLast(1).Should().OnlyContain(n => n > 0 && n <= BankDataRetentionJob.BatchSize);
        counter.ModifiedPerSave[^1].Should().Be(0, "son kayıt yalnız koşu kaydını ekler");
        db.ChangeTracker.Entries().Should().BeEmpty("partiler arasında ve sonda izleyici boşaltılır");
        (await db.BankTransactions.CountAsync(t => t.RawJson != null || t.Description != null || t.CounterpartyName != null))
            .Should().Be(0);
    }

    /// <summary>Karar olayı (kaydedilmez); an <paramref name="createdAt"/>, müşteri üretilir.</summary>
    private static BankDecisionEvent DecisionEvent(Guid licenseId, string action, DateTimeOffset createdAt, Guid? paymentId = null,
        Guid? relatedPaymentId = null, Guid? txId = null, Guid? stepId = null, bool customer = true) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, CreatedAt = createdAt, TxId = txId, PaymentId = paymentId,
        RelatedPaymentId = relatedPaymentId, StepId = stepId, ActorKind = BankDecisionActorKind.Owner,
        Surface = BankDecisionSurface.Panel, Action = action, RuleVersion = 1, WpfCustomerId = customer ? Guid.NewGuid() : null,
    };

    /// <summary>Ödeme (kaydedilmez): kaynak, hâl ve onay kaynağı verilen.</summary>
    private static Payment PaymentOf(Guid licenseId, PaymentSource source, PaymentStatus status,
        PaymentApprovalSource? approvalSource)
    {
        var at = DateTimeOffset.UtcNow.AddMonths(-26);
        return new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Source = source, Status = status, ApprovalSource = approvalSource,
            Amount = 10m, PaidAt = at, PayerName = "", ReferansNo = $"r-{Guid.NewGuid():N}",
            ApprovedAt = status == PaymentStatus.Approved ? at : null, CreatedAt = at, UpdatedAt = at,
        };
    }

    [Fact]
    public async Task Olay_24_aydan_sonra_silinir_siniri_kalir_imha_kaydi()
    {
        // Spec §2.6, §12 494 (Karar 14): karar olayı yazılışından 24 ay sonra silinir; imha kaydı lisans başına.
        using var db = NewDb();
        var now = DateTimeOffset.UtcNow;
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var expiredA = DecisionEvent(a, BankDecisionActions.Evaluated, now.AddMonths(-24).AddDays(-1), txId: Guid.NewGuid());
        var expiredA2 = DecisionEvent(a, BankDecisionActions.Declined, now.AddMonths(-24).AddDays(-1), txId: Guid.NewGuid());
        var expiredB = DecisionEvent(b, BankDecisionActions.ListViewed, now.AddMonths(-24).AddDays(-1), customer: false);
        var inside = DecisionEvent(a, BankDecisionActions.Evaluated, now.AddMonths(-24).AddDays(1), txId: Guid.NewGuid());
        db.BankDecisionEvents.AddRange(expiredA, expiredA2, expiredB, inside);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var r = await Job(db).RunAsync(CancellationToken.None);

        (r.DecisionEvents, r.DecisionEventCustomers).Should().Be((3, 0));
        (await db.BankDecisionEvents.AsNoTracking().Select(e => e.Id).ToListAsync())
            .Should().BeEquivalentTo(new[] { inside.Id }, "24 ayın bir gün içindeki olay kalır");
        (await db.BankDecisionEvents.AsNoTracking().SingleAsync()).WpfCustomerId.Should().Be(inside.WpfCustomerId);
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == "BankDecisionEvents")
                .Select(x => new { x.LicenseId, x.RowCount, x.Action, x.Criterion, x.Trigger, x.Actor }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new
                {
                    LicenseId = (Guid?)a, RowCount = 2, Action = DataDestruction.Actions.Deleted, Criterion = "CreatedAt+24ay",
                    Trigger = DataDestruction.Triggers.Retention, Actor = DataDestruction.SystemActor,
                },
                new
                {
                    LicenseId = (Guid?)b, RowCount = 1, Action = DataDestruction.Actions.Deleted, Criterion = "CreatedAt+24ay",
                    Trigger = DataDestruction.Triggers.Retention, Actor = DataDestruction.SystemActor,
                },
            });
    }

    [Fact]
    public async Task Canli_banka_odemesinin_SameAsBankPayment_ve_Confirmed_olaylari_kalir_musterisi_bosalir()
    {
        // Karar 14: bankadan onaylanmış ödemenin (Status Approved ∧ ApprovalSource BankHuman/BankAuto, Source süzülmez: "Evet"
        // dekontu da) durumunu taşıyan iki tür kalır, kişi alanı boşalır: SameAsBankPayment (RelatedPaymentId o ödeme) ve Confirmed
        // (PaymentId o ödeme). Öbürleri 24 ayda gider: başka tür, başka lisansın ödemesi, dekont onayıyla onaylı, reddedilmiş.
        using var db = NewDb();
        var now = DateTimeOffset.UtcNow;
        var old = now.AddMonths(-25);
        var lic = Guid.NewGuid(); var other = Guid.NewGuid();
        var bank = PaymentOf(lic, PaymentSource.Bank, PaymentStatus.Approved, PaymentApprovalSource.BankHuman);
        var auto = PaymentOf(lic, PaymentSource.Bank, PaymentStatus.Approved, PaymentApprovalSource.BankAuto);
        var yes = PaymentOf(lic, PaymentSource.Receipt, PaymentStatus.Approved, PaymentApprovalSource.BankHuman);
        var plain = PaymentOf(lic, PaymentSource.Receipt, PaymentStatus.Approved, PaymentApprovalSource.ReceiptHuman);
        var rejected = PaymentOf(lic, PaymentSource.Bank, PaymentStatus.Rejected, PaymentApprovalSource.BankHuman);
        db.Payments.AddRange(bank, auto, yes, plain, rejected);
        var held = new[]
        {
            DecisionEvent(lic, BankDecisionActions.Confirmed, old, paymentId: bank.Id, txId: Guid.NewGuid()),
            DecisionEvent(lic, BankDecisionActions.Confirmed, old, paymentId: yes.Id, txId: Guid.NewGuid()),
            DecisionEvent(lic, BankDecisionActions.Confirmed, old, paymentId: auto.Id, txId: Guid.NewGuid()),
            DecisionEvent(lic, BankDecisionActions.SameAsBankPayment, old, paymentId: Guid.NewGuid(), relatedPaymentId: bank.Id),
            DecisionEvent(lic, BankDecisionActions.SameAsBankPayment, old, paymentId: Guid.NewGuid(), relatedPaymentId: yes.Id),
        };
        // Dekont onayının yazdığı biçim: SameAsBankPayment'ın müşterisi zaten boş; kalır, sayılmaz.
        var heldEmpty = DecisionEvent(lic, BankDecisionActions.SameAsBankPayment, old, paymentId: Guid.NewGuid(),
            relatedPaymentId: auto.Id, customer: false);
        var gone = new[]
        {
            DecisionEvent(lic, BankDecisionActions.Evaluated, old, paymentId: bank.Id, txId: Guid.NewGuid()),
            DecisionEvent(lic, BankDecisionActions.ReceiptClosed, old, paymentId: yes.Id, txId: Guid.NewGuid()),
            DecisionEvent(lic, BankDecisionActions.Reverted, old, paymentId: bank.Id, txId: Guid.NewGuid()),
            DecisionEvent(lic, BankDecisionActions.Confirmed, old, paymentId: plain.Id, txId: Guid.NewGuid()),
            DecisionEvent(lic, BankDecisionActions.Confirmed, old, paymentId: rejected.Id, txId: Guid.NewGuid()),
            DecisionEvent(lic, BankDecisionActions.SameAsBankPayment, old, paymentId: bank.Id, relatedPaymentId: plain.Id),
            DecisionEvent(lic, BankDecisionActions.Confirmed, old, relatedPaymentId: bank.Id, txId: Guid.NewGuid()),
            DecisionEvent(other, BankDecisionActions.Confirmed, old, paymentId: bank.Id, txId: Guid.NewGuid()),
            DecisionEvent(other, BankDecisionActions.SameAsBankPayment, old, paymentId: Guid.NewGuid(), relatedPaymentId: bank.Id),
        };
        var young = DecisionEvent(lic, BankDecisionActions.Confirmed, now.AddMonths(-23), paymentId: bank.Id, txId: Guid.NewGuid());
        db.BankDecisionEvents.AddRange(held.Append(heldEmpty).Concat(gone).Append(young));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var r = await Job(db).RunAsync(CancellationToken.None);

        (r.DecisionEvents, r.DecisionEventCustomers).Should().Be((gone.Length, held.Length));
        var left = await db.BankDecisionEvents.AsNoTracking().ToListAsync();
        left.Select(e => e.Id).Should().BeEquivalentTo(held.Append(heldEmpty).Append(young).Select(e => e.Id));
        left.Where(e => e.Id != young.Id).Should().OnlyContain(e => e.WpfCustomerId == null, "istisnadaki olay kimlik taşımaz");
        left.Single(e => e.Id == young.Id).WpfCustomerId.Should().Be(young.WpfCustomerId, "24 aydan genç olaya dokunulmaz");
        foreach (var e in held)
        {
            var kept = left.Single(x => x.Id == e.Id);
            (kept.Action, kept.PaymentId, kept.RelatedPaymentId, kept.TxId, kept.CreatedAt)
                .Should().Be((e.Action, e.PaymentId, e.RelatedPaymentId, e.TxId, e.CreatedAt), "yalnız kişi alanı boşalır");
        }
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == BankSubjectScrub.DecisionEventCustomerTarget)
                .Select(x => new { x.LicenseId, x.RowCount, x.Action, x.Criterion, x.Trigger }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new
                {
                    LicenseId = (Guid?)lic, RowCount = held.Length, Action = DataDestruction.Actions.Nulled,
                    Criterion = "olay +24ay, canlı banka ödemesi", Trigger = DataDestruction.Triggers.Retention,
                },
            });
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == "BankDecisionEvents")
                .Select(x => new { x.LicenseId, x.RowCount }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new { LicenseId = (Guid?)lic, RowCount = gone.Length - 2 }, new { LicenseId = (Guid?)other, RowCount = 2 },
            });

        // İkinci koşu: boşaltılan olaylar seçilmez (alan süzgeçte), o hedef için imha kaydı yazılmaz.
        var second = await Job(db).RunAsync(CancellationToken.None);

        (second.DecisionEvents, second.DecisionEventCustomers).Should().Be((0, 0));
        (await db.DataDestructionRecords.AsNoTracking().CountAsync(x => x.Target == BankSubjectScrub.DecisionEventCustomerTarget))
            .Should().Be(1);
        (await db.BankDecisionEvents.AsNoTracking().CountAsync()).Should().Be(held.Length + 2);
    }

    [Fact]
    public async Task Geri_alinan_banka_odemesinin_eski_olaylari_sonraki_kosuda_gider()
    {
        // Karar 14: istisna ödeme onaylı kaldıkça sürer. Geri alınan banka satırı Rejected, "Evet" dekontu Pending olur; sonraki koşu
        // onların eski olaylarını siler.
        using var db = NewDb();
        var old = DateTimeOffset.UtcNow.AddMonths(-25);
        var lic = Guid.NewGuid();
        var bank = PaymentOf(lic, PaymentSource.Bank, PaymentStatus.Approved, PaymentApprovalSource.BankHuman);
        var yes = PaymentOf(lic, PaymentSource.Receipt, PaymentStatus.Approved, PaymentApprovalSource.BankHuman);
        db.Payments.AddRange(bank, yes);
        var events = new[]
        {
            DecisionEvent(lic, BankDecisionActions.Confirmed, old, paymentId: bank.Id, txId: Guid.NewGuid()),
            DecisionEvent(lic, BankDecisionActions.SameAsBankPayment, old, paymentId: Guid.NewGuid(), relatedPaymentId: bank.Id),
            DecisionEvent(lic, BankDecisionActions.Confirmed, old, paymentId: yes.Id, txId: Guid.NewGuid()),
        };
        db.BankDecisionEvents.AddRange(events);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var first = await Job(db).RunAsync(CancellationToken.None);
        (first.DecisionEvents, first.DecisionEventCustomers).Should().Be((0, 3), "ön koşul: ödemeler onaylı, olaylar kalır");

        var b = await db.Payments.SingleAsync(p => p.Id == bank.Id);
        b.Status = PaymentStatus.Rejected;
        var y = await db.Payments.SingleAsync(p => p.Id == yes.Id);
        (y.Status, y.ApprovalSource, y.ApprovedAt) = (PaymentStatus.Pending, null, null);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var r = await Job(db).RunAsync(CancellationToken.None);

        (r.DecisionEvents, r.DecisionEventCustomers).Should().Be((3, 0));
        (await db.BankDecisionEvents.AsNoTracking().AnyAsync()).Should().BeFalse("ödeme geri alındı: istisna kalktı");
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == "BankDecisionEvents")
                .Select(x => new { x.LicenseId, x.RowCount, x.Criterion }).ToListAsync())
            .Should().BeEquivalentTo(new[] { new { LicenseId = (Guid?)lic, RowCount = 3, Criterion = "CreatedAt+24ay" } });
    }

    [Fact]
    public async Task Kargo_olaylari_24_ayda_gider_istisnaya_girmez()
    {
        // Karar 14, S3d satır 651: kargo adımının olayları (TxId ve WpfCustomerId boş, StepId ve PaymentId dolu) canlı banka
        // ödemesinin olsa da 24 ayda gider.
        using var db = NewDb();
        var old = DateTimeOffset.UtcNow.AddMonths(-25);
        var lic = Guid.NewGuid();
        var bank = PaymentOf(lic, PaymentSource.Bank, PaymentStatus.Approved, PaymentApprovalSource.BankHuman);
        db.Payments.Add(bank);
        var shipping = new[]
            {
                BankDecisionActions.ShipmentBound, BankDecisionActions.ShipmentUnbound, BankDecisionActions.ShipmentBondMoved,
                BankDecisionActions.ShipmentKeptShipped, BankDecisionActions.ShipmentDecided,
                BankDecisionActions.ShipmentStepChanged, BankDecisionActions.ShipmentDecisionApplied,
                BankDecisionActions.ShipmentDecisionReverted,
            }
            .Select(a => DecisionEvent(lic, a, old, paymentId: bank.Id, relatedPaymentId: bank.Id, stepId: Guid.NewGuid(),
                customer: false))
            .ToList();
        db.BankDecisionEvents.AddRange(shipping);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var r = await Job(db).RunAsync(CancellationToken.None);

        (r.DecisionEvents, r.DecisionEventCustomers).Should().Be((shipping.Count, 0));
        (await db.BankDecisionEvents.AsNoTracking().AnyAsync()).Should().BeFalse("kargo olayları istisnaya girmez");
    }

    [Fact]
    public async Task Is_duserse_yoneticiye_e_posta_gider_ve_hata_yukari_cikar()
    {
        // KVKK Ö-13: iş sessizce düşerse saklama süreleri fark edilmeden aşılır.
        var failing = new FailingSaveInterceptor();
        var email = new TestEmailSender();
        using var db = NewDb(failing);
        db.BankTransactions.Add(Row(100));
        await db.SaveChangesAsync();
        failing.Armed = true;

        var act = () => Job(db, email).RunAsync(CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateException>();
        var sent = email.Sent.Should().ContainSingle().Subject;
        sent.Subject.Should().Be(BankDataRetentionJob.FailureSubject);
        sent.PlainBody.Should().Contain(nameof(DbUpdateException));
        failing.Armed = false;
        (await db.DataDestructionRecords.AsNoTracking().CountAsync(r => r.Action == DataDestruction.Actions.RunCompleted))
            .Should().Be(0, "düşen koşu başarılı koşu kaydı bırakmaz");
    }
}
