using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

public sealed class BankMatchSweepJobTests
{
    /// <summary>Her SaveChanges'te izlenen satır sayısını kaydeder; istenirse belirli bir hareketin, belirli hareketlerin (ya da
    /// her hareketin) satır kaydını düşürür ve düşürdüğü kaydı sayar, ya da başarılı kayıttan sonra işin token'ını iptal
    /// eder.</summary>
    private sealed class SaveProbe : SaveChangesInterceptor
    {
        public List<int> TrackedPerSave { get; } = new();
        public Guid? FailFor { get; set; }
        public IReadOnlySet<Guid>? FailForAny { get; set; }
        public bool FailAll { get; set; }
        public int Thrown { get; private set; }
        public CancellationTokenSource? CancelAfterSave { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            TrackedPerSave.Add(tracker.Entries().Count());
            if (FailAll || tracker.Entries<PaymentMatch>().Any(e => e.Entity.BankTransactionId == FailFor
                    || FailForAny?.Contains(e.Entity.BankTransactionId) == true))
            {
                Thrown++;
                throw new InvalidOperationException("db gitti");
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            CancelAfterSave?.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Günlük kayıtlarını (düzey + biçimlenmiş metin + istisna) toplar.</summary>
    private sealed class LogRecorder : ILogger<BankMatchSweepJob>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public List<(LogLevel Level, string Message, Exception? Exception)> Errors
            => Entries.Where(e => e.Level >= LogLevel.Error).ToList();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private static LicenseDbContext NewDb(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"sweep-{Guid.NewGuid():N}");
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new LicenseDbContext(options.Options);
    }

    /// <summary>Üretimdeki gibi: iş, karar servisi, bağdaştırıcı, eşleştirici ve bildirici aynı kapsamlı bağlamı paylaşır
    /// (<see cref="BankServiceGraph"/>). Lisans tohumlanmaz: değerlendirme gölge yoldadır, 1b'nin kuyruğu boştur (koruma).
    /// <paramref name="push"/> verilirse bildirimler ona gider.</summary>
    private static BankMatchSweepJob Job(LicenseDbContext db, ILogger<BankMatchSweepJob>? log = null,
        RecordingNotificationSender? push = null)
    {
        var graph = BankServiceGraph.Build(db, push: push);
        return log is null
            ? graph.Sweep
            : new BankMatchSweepJob(db, graph.Reconciler, graph.Decisions, graph.Notifier, Options.Create(new BankOptions()), log);
    }

    /// <summary>Karar yolundaki tarama: geçerli (üretilmiş) banka anahtarıyla iş, karar servisi ve bildirici;
    /// <see cref="EnabledLicense"/> lisansının <c>Since</c>'ten yeni hareketleri karar yolundan değerlendirilir (1. aşama ve 1b).
    /// <paramref name="push"/> verilirse bildirimler ona gider.</summary>
    private static BankMatchSweepJob DecisionJob(LicenseDbContext db, ILogger<BankMatchSweepJob> log,
        RecordingNotificationSender? push = null)
    {
        var bank = new BankOptions { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };
        var graph = BankServiceGraph.Build(db, bank, push: push);
        return new BankMatchSweepJob(db, graph.Reconciler, graph.Decisions, graph.Notifier, Options.Create(bank), log);
    }

    /// <summary>Obifin bağlantısı olan bir lisans (kaydetmez): tarama yalnız bunların hareketlerine bakar. Kimlik alanı
    /// üretilir.</summary>
    private static Guid ConnectedLicense(LicenseDbContext db)
    {
        var lic = Guid.NewGuid();
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = lic, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
            Status = ObifinConnectionStatus.Verified, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        return lic;
    }

    /// <summary>Karar katmanı açık lisans (kaydetmez): bağlantı (<see cref="ConnectedLicense"/>), bayrak ve 60 gün önceki
    /// <c>Since</c>. Kimlik alanları üretilir.</summary>
    private static Guid EnabledLicense(LicenseDbContext db)
    {
        var lic = ConnectedLicense(db);
        var now = DateTimeOffset.UtcNow;
        db.Licenses.Add(new License
        {
            Id = lic, CustomerId = Guid.NewGuid(), LicenseKey = $"sw-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-60),
        });
        return lic;
    }

    /// <param name="fetchedAgo">Çekimden bu yana geçen süre; verilmezse <paramref name="age"/>.</param>
    private static BankTransaction Tx(Guid lic, string description, TimeSpan age,
        BankTransactionDirection direction = BankTransactionDirection.Incoming, decimal amount = 100m, string code = "FT",
        TimeSpan? fetchedAgo = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = lic, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = direction, Amount = amount, Currency = "TL", OccurredAt = DateTimeOffset.UtcNow - age,
        Description = description, TransactionCode = code, FetchedAt = DateTimeOffset.UtcNow - (fetchedAgo ?? age),
    };

    [Fact]
    public async Task Eslesmesi_olmayan_gelen_hareket_eslestirilir_giden_sifir_ve_eski_hareket_atlanir()
    {
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var customer = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = "ornek_musteri34", UpdatedAt = DateTimeOffset.UtcNow };
        var named = Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(2));
        var noSignal = Tx(lic, "HAVALE siparis", TimeSpan.FromDays(29));
        var outgoing = Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(1), BankTransactionDirection.Outgoing);
        var zero = Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(1), amount: 0m);
        var old = Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(BankMatchSweepJob.LookbackDays + 1));
        db.WpfCustomerProjections.Add(customer);
        db.BankTransactions.AddRange(named, noSignal, outgoing, zero, old);
        await db.SaveChangesAsync();

        var swept = await Job(db).RunAsync(CancellationToken.None);

        swept.Should().Be(2);
        var matches = await db.PaymentMatches.AsNoTracking().ToListAsync();
        matches.Select(m => m.BankTransactionId).Should().BeEquivalentTo(new[] { named.Id, noSignal.Id });
        matches.Single(m => m.BankTransactionId == named.Id).ProposedWpfCustomerId.Should().Be(customer.Id);
        matches.Single(m => m.BankTransactionId == noSignal.Id).Status.Should().Be(PaymentMatchStatus.NoProposal);
    }

    [Fact]
    public async Task Eslesmesi_olan_harekete_dokunulmaz()
    {
        using var db = NewDb(); var lic = ConnectedLicense(db);
        db.WpfCustomerProjections.Add(new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = "ornek_musteri34", UpdatedAt = DateTimeOffset.UtcNow });
        var tx = Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(1));
        var stamp = DateTimeOffset.UtcNow.AddDays(-1);
        // Eşleştirici bugün başka bir sonuç üretirdi (kullanıcı adı var): tarama yine de dokunmamalı.
        var existing = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Layer = PaymentMatchLayer.None, Evidence = "no-signal", CreatedAt = stamp, UpdatedAt = stamp,
        };
        db.BankTransactions.Add(tx); db.PaymentMatches.Add(existing);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var swept = await Job(db).RunAsync(CancellationToken.None);

        swept.Should().Be(0);
        var after = await db.PaymentMatches.AsNoTracking().SingleAsync();
        after.Status.Should().Be(PaymentMatchStatus.NoProposal);
        after.Evidence.Should().Be("no-signal");
        after.UpdatedAt.Should().Be(stamp);
    }

    [Fact]
    public async Task Tek_kosu_en_fazla_500_hareket_isler_en_eskiden_baslar_izleyiciyi_50de_bir_bosaltir()
    {
        var probe = new SaveProbe();
        using var db = NewDb(probe); var lic = ConnectedLicense(db);
        var txs = Enumerable.Range(0, BankMatchSweepJob.MaxPerRun + 1)
            .Select(i => Tx(lic, "HAVALE siparis", TimeSpan.FromDays(20) - TimeSpan.FromMinutes(i)))
            .ToList();
        db.BankTransactions.AddRange(txs);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        probe.TrackedPerSave.Clear();

        var first = await Job(db).RunAsync(CancellationToken.None);

        first.Should().Be(BankMatchSweepJob.MaxPerRun);
        var matched = await db.PaymentMatches.AsNoTracking().Select(m => m.BankTransactionId).ToListAsync();
        matched.Should().NotContain(txs[^1].Id, "en yeni hareket sıradaki koşuya kalır");
        probe.TrackedPerSave.Max().Should().BeLessThanOrEqualTo(BankMatchSweepJob.TrackerClearInterval,
            "öneriler koşu boyunca izleyicide birikmez");

        var second = await Job(db).RunAsync(CancellationToken.None);

        second.Should().Be(1);
        (await db.PaymentMatches.CountAsync()).Should().Be(BankMatchSweepJob.MaxPerRun + 1);
    }

    [Fact]
    public async Task Dislanan_hareket_eslesme_alir_sonraki_kosuda_yeniden_taranmaz()
    {
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var pos = Tx(lic, "POS TAHSILAT", TimeSpan.FromDays(3), code: "CCP");
        db.BankTransactions.Add(pos);
        await db.SaveChangesAsync();

        (await Job(db).RunAsync(CancellationToken.None)).Should().Be(1);
        var match = await db.PaymentMatches.AsNoTracking().SingleAsync();
        match.Status.Should().Be(PaymentMatchStatus.NoProposal);
        match.Evidence.Should().Be("excluded:CCP");

        (await Job(db).RunAsync(CancellationToken.None)).Should().Be(0);
        (await db.PaymentMatches.AsNoTracking().SingleAsync()).UpdatedAt.Should().Be(match.UpdatedAt);
    }

    [Fact]
    public async Task Dusen_hareket_digerlerini_bekletmez_kosu_sonda_hata_verir()
    {
        // En eskiden başlanır: kalıcı düşen tek bir hareket her koşunun başında durup arkasındakileri aç bırakmasın.
        var probe = new SaveProbe();
        using var db = NewDb(probe); var lic = ConnectedLicense(db);
        var poisoned = Tx(lic, "HAVALE siparis", TimeSpan.FromDays(10));
        var others = new[] { Tx(lic, "HAVALE siparis", TimeSpan.FromDays(5)), Tx(lic, "HAVALE siparis", TimeSpan.FromDays(4)) };
        db.BankTransactions.Add(poisoned); db.BankTransactions.AddRange(others);
        await db.SaveChangesAsync();
        probe.FailFor = poisoned.Id;
        var log = new LogRecorder();

        var act = () => Job(db, log).RunAsync(CancellationToken.None);

        await act.Should().ThrowAsync<AggregateException>();
        var matched = await db.PaymentMatches.AsNoTracking().Select(m => m.BankTransactionId).ToListAsync();
        matched.Should().BeEquivalentTo(others.Select(t => t.Id), "düşen hareket eşleşmesiz kalır, sonraki koşu yeniden dener");
        var (_, message, exception) = log.Errors.Should().ContainSingle().Subject;
        exception.Should().NotBeNull();
        message.Should().Contain(poisoned.Id.ToString());
        // Kimlik çıkarılınca kalan metinde açıklama da tutar da yok (Guid'in hex'i "100" içerebilir, önce o atılır).
        message.Replace(poisoned.Id.ToString(), "").Should().NotContainAny("HAVALE", "siparis", "100");
    }

    [Fact]
    public async Task Her_hareket_duserse_ilk_hatalar_raporlanir_art_arda_hatada_kosu_kesilir()
    {
        // Eşleştiricideki bir hata ya da DB kesintisi her hareketi düşürür: yüzlerce Error satırı ve yüzlerce iç istisnalı
        // tek bir AggregateException yerine ilk birkaçı raporlanır; art arda hata zehirli satır değil kesintidir.
        var probe = new SaveProbe();
        using var db = NewDb(probe); var lic = ConnectedLicense(db);
        db.BankTransactions.AddRange(Enumerable.Range(0, BankMatchSweepJob.ConsecutiveFailureLimit + 5)
            .Select(i => Tx(lic, "HAVALE siparis", TimeSpan.FromDays(3) - TimeSpan.FromMinutes(i))));
        await db.SaveChangesAsync();
        probe.TrackedPerSave.Clear();
        probe.FailAll = true;
        var log = new LogRecorder();

        var act = () => Job(db, log).RunAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<AggregateException>()).Which;
        thrown.InnerExceptions.Should().HaveCount(BankMatchSweepJob.MaxReportedFailures);
        thrown.Message.Should().Contain($"{BankMatchSweepJob.ConsecutiveFailureLimit} harekette düştü");
        probe.TrackedPerSave.Should().HaveCount(BankMatchSweepJob.ConsecutiveFailureLimit, "kesintide kalan hareketler denenmez");
        log.Errors.Should().HaveCount(BankMatchSweepJob.MaxReportedFailures).And.OnlyContain(e => e.Exception != null);
    }

    [Fact]
    public async Task Isin_kendi_iptali_dongu_ortasinda_hemen_yukari_cikar_hata_sayilmaz()
    {
        var probe = new SaveProbe();
        using var db = NewDb(probe); var lic = ConnectedLicense(db);
        db.BankTransactions.AddRange(Enumerable.Range(0, 3)
            .Select(i => Tx(lic, "HAVALE siparis", TimeSpan.FromDays(3) - TimeSpan.FromMinutes(i))));
        await db.SaveChangesAsync();
        using var cts = new CancellationTokenSource();
        probe.CancelAfterSave = cts;   // ilk hareketin önerisi kaydedilince iş iptal edilir
        var log = new LogRecorder();

        var act = () => Job(db, log).RunAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("iptal toplanmaz, AggregateException'a gömülmez");
        (await db.PaymentMatches.AsNoTracking().CountAsync()).Should().Be(1, "iptalden sonra sıradaki harekete geçilmez");
        log.Errors.Should().BeEmpty("işin kendi iptali hata değildir");
    }

    [Fact]
    public async Task Tarama_eslestirdigi_hareketle_acik_gap_i_cozer()
    {
        // Sink'in kaçırdığı hareketi tarama eşleştirir; o hareketi bekleyen onaylı dekontun gap'i de çözülmeli, yoksa
        // taramanın eşleştirdiği hareket bir daha taranmadığı için gap sonsuza dek açık kalırdı.
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var customer = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = "ornek_musteri34", UpdatedAt = DateTimeOffset.UtcNow };
        var shopperId = Guid.NewGuid();
        var tx = Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(1));
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = lic, ShopperId = shopperId, PayerName = "ORNEK MUSTERI", Amount = tx.Amount,
            PaidAt = tx.OccurredAt.AddHours(-2), ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved,
            ApprovedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.WpfCustomerProjections.Add(customer);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopperId, LicenseId = lic, Platform = "youtube", Username = "ornek_musteri34",
            WpfCustomerId = customer.Id, JoinedAt = DateTimeOffset.UtcNow,
        });
        db.BankTransactions.Add(tx);
        db.Payments.Add(payment);
        db.PaymentMatchGaps.Add(new PaymentMatchGap
        {
            Id = Guid.NewGuid(), LicenseId = lic, PaymentId = payment.Id, Reason = PaymentMatchGapReason.NoCandidate,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await Job(db).RunAsync(CancellationToken.None)).Should().Be(1);

        var match = await db.PaymentMatches.AsNoTracking().SingleAsync();
        match.PaymentId.Should().Be(payment.Id);
        match.Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman);
        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).ResolvedBankTransactionId.Should().Be(tx.Id);
    }

    [Fact]
    public async Task Obifin_baglantisi_olmayan_lisansin_hareketi_taranmaz()
    {
        using var db = NewDb();
        var connected = ConnectedLicense(db);
        var mine = Tx(connected, "HAVALE siparis", TimeSpan.FromDays(2));
        var foreign = Tx(Guid.NewGuid(), "HAVALE siparis", TimeSpan.FromDays(2));
        db.BankTransactions.AddRange(mine, foreign);
        await db.SaveChangesAsync();

        (await Job(db).RunAsync(CancellationToken.None)).Should().Be(1);

        (await db.PaymentMatches.AsNoTracking().SingleAsync()).BankTransactionId.Should().Be(mine.Id);
    }

    [Fact]
    public async Task Yeni_cekilen_hareket_tampon_suresi_dolmadan_taranmaz()
    {
        // Uzun bir çekim sürerken kaydedilmiş, henüz sink'e verilmemiş hareketi tarama kapmasın.
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var fresh = Tx(lic, "HAVALE siparis", TimeSpan.FromDays(1), fetchedAgo: TimeSpan.FromMinutes(1));
        var settled = Tx(lic, "HAVALE siparis", TimeSpan.FromDays(1),
            fetchedAgo: BankMatchSweepJob.FetchGrace + TimeSpan.FromMinutes(1));
        db.BankTransactions.AddRange(fresh, settled);
        await db.SaveChangesAsync();

        (await Job(db).RunAsync(CancellationToken.None)).Should().Be(1);

        (await db.PaymentMatches.AsNoTracking().SingleAsync()).BankTransactionId.Should().Be(settled.Id);
    }

    [Theory]
    [InlineData(ObifinConnectionStatus.Disabled, false)]
    [InlineData(ObifinConnectionStatus.Unverified, true)]
    public async Task Durdurulmus_ya_da_verisi_silinmis_baglantinin_hareketi_taranmaz(ObifinConnectionStatus status, bool purged)
    {
        // KVKK K-6: telafi taraması durdurulmuş bağlantının saklı hareketini eşleştirmez (öneri, gap çözümü). İki koşul ayrı ayrı
        // sınanır (Unverified + işaret: elle düzeltilmiş satır).
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var conn = db.ObifinConnections.Local.Single(c => c.LicenseId == lic);
        conn.Status = status;
        if (purged) conn.BankDataPurgedAt = DateTimeOffset.UtcNow.AddDays(-1);
        db.WpfCustomerProjections.Add(new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube",
            Username = "ornek_musteri34", UpdatedAt = DateTimeOffset.UtcNow });
        db.BankTransactions.Add(Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(2)));
        await db.SaveChangesAsync();

        var swept = await Job(db).RunAsync(CancellationToken.None);

        swept.Should().Be(0);
        (await db.PaymentMatches.CountAsync()).Should().Be(0);
    }

    // ---- 2. aşama: IBAN hafızası değişince hesaplanmış kararsız satırlar (27.10) ----

    /// <summary>IBAN özetli, satırı (<paramref name="match"/>) olan hareket; kaydetmez. Özet <paramref name="hashValid"/> ise KVKK Ö-7
    /// kesmesinden sonra çekilmiş.</summary>
    private static BankTransaction HashedTx(LicenseDbContext db, Guid lic, string hash, TimeSpan age, PaymentMatch match,
        bool hashValid = true, string description = "EFT GELEN")
    {
        var tx = Tx(lic, description, age);
        tx.CounterpartyIbanHash = hash; tx.CounterpartyIbanHashValid = hashValid;
        match.Id = Guid.NewGuid(); match.LicenseId = lic; match.BankTransactionId = tx.Id;
        db.BankTransactions.Add(tx); db.PaymentMatches.Add(match);
        return tx;
    }

    private static PaymentMatch Undecided(DateTimeOffset computedAt, string evidence = "no-signal", Guid? proposed = null) => new()
    {
        Status = proposed is null ? PaymentMatchStatus.NoProposal : PaymentMatchStatus.Proposed, ProposedWpfCustomerId = proposed,
        Layer = proposed is null ? PaymentMatchLayer.None : PaymentMatchLayer.IbanMemory,
        Confidence = proposed is null ? 0m : PaymentMatcher.IbanConfidence, Evidence = evidence, CreatedAt = computedAt, UpdatedAt = computedAt,
    };

    private static PaymentMatch DecidedFor(Guid customer, DateTimeOffset at) => new()
    {
        Status = PaymentMatchStatus.ManualOnly, ActualWpfCustomerId = customer, DecidedAt = at, IbanConfirmedAt = at,
        Evidence = "no-signal", CreatedAt = at, UpdatedAt = at,
    };

    private static WpfCustomerProjection AddCustomer(LicenseDbContext db, Guid lic, string username, bool purged = false)
    {
        var c = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = username,
            UpdatedAt = DateTimeOffset.UtcNow, PurgedAt = purged ? DateTimeOffset.UtcNow : null };
        db.WpfCustomerProjections.Add(c);
        return c;
    }

    private static CustomerIbanMemory Bond(LicenseDbContext db, Guid lic, Guid customer, string hash, DateTimeOffset createdAt, Guid? source)
    {
        var m = new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..",
            LearnedFrom = IbanMemorySource.ManualMatch, SourceBankTransactionId = source, CreatedAt = createdAt, LastConfirmedAt = createdAt };
        db.CustomerIbanMemories.Add(m);
        return m;
    }

    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    [Fact]
    public async Task Bagdan_once_hesaplanmis_kararsiz_satir_taramada_IBAN_hafizasiyla_yeniden_degerlendirilir_ikinci_kosu_dokunmaz()
    {
        // Bugünkü (düzeltmeden önceki) elle eşlemelerin geriye dönük doldurması ve elle eşlemenin anlık yeniden değerlendirmesi
        // düştüğünde telafi: ayrı bir CLI ya da elle adım gerekmez. İdempotent: yeniden hesaplanan satır bağdan yenidir.
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        var source = HashedTx(db, lic, hash, TimeSpan.FromDays(2), DecidedFor(customer.Id, now.AddHours(-3)));
        Bond(db, lic, customer.Id, hash, now.AddHours(-3), source.Id);
        // Kesmeden önce çekilmiş (özeti HashValid=false) eski havale de: geçerli bağın özetine eşitlik aynı tam IBAN.
        var stale = HashedTx(db, lic, hash, TimeSpan.FromDays(8), Undecided(now.AddDays(-8)), hashValid: false);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await Job(db).RunAsync(CancellationToken.None)).Should().Be(0, "1. aşamanın sayısı: satırı olmayan hareket yok");

        var row = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == stale.Id);
        (row.Status, row.Layer, row.ProposedWpfCustomerId, row.Evidence).Should().Be((PaymentMatchStatus.Proposed,
            PaymentMatchLayer.IbanMemory, (Guid?)customer.Id, "iban-memory" + PaymentMatcher.ReevaluationEvidenceSuffix));
        (row.DecidedAt, row.ActualWpfCustomerId).Should().Be(((DateTimeOffset?)null, (Guid?)null));
        var decided = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == source.Id);
        decided.UpdatedAt.Should().Be(now.AddHours(-3), "insan kararına dokunulmaz");

        await Job(db).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == stale.Id)).UpdatedAt
            .Should().Be(row.UpdatedAt, "ikinci koşu aynı satırı yeniden hesaplamaz");
    }

    [Fact]
    public async Task Gecerli_ozette_hic_gorunmeyen_bag_taramada_yayilmaz()
    {
        // Eski maskeli özetten öğrenilmiş olabilecek bağ ("TR12…345"in özeti farklı göndericilerde aynıdır): lisansta özeti geçerli
        // hiçbir harekette görünmüyorsa aynı maskeyi taşıyan başka göndericilere yayılmaz.
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        var source = HashedTx(db, lic, hash, TimeSpan.FromDays(20), DecidedFor(customer.Id, now.AddDays(-15)), hashValid: false);
        Bond(db, lic, customer.Id, hash, now.AddDays(-15), source.Id);
        var stale = HashedTx(db, lic, hash, TimeSpan.FromDays(18), Undecided(now.AddDays(-18)), hashValid: false);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Job(db).RunAsync(CancellationToken.None);

        var row = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == stale.Id);
        (row.Status, row.UpdatedAt).Should().Be((PaymentMatchStatus.NoProposal, now.AddDays(-18)));
    }

    [Fact]
    public async Task Silinmis_bagdan_gelen_oneri_taramada_geri_alinir()
    {
        // Kaldırma bağı sildi ama anlık yeniden değerlendirme koşamadı (durdurulmuş bağlantı, düşen hesap): kanıtında
        // "iban-memory" geçen, bağı artık olmayan satır yeniden hesaplanır.
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var now = DateTimeOffset.UtcNow;
        var orphan = HashedTx(db, lic, NewHash(), TimeSpan.FromDays(4), Undecided(now.AddDays(-1), "iban-memory", customer.Id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Job(db).RunAsync(CancellationToken.None);

        var row = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == orphan.Id);
        (row.Status, row.ProposedWpfCustomerId, row.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, "no-signal" + PaymentMatcher.ReevaluationEvidenceSuffix));
    }

    [Fact]
    public async Task Silinmis_musteriye_taramada_oneri_yapilmaz()
    {
        // Eşleştirici silinmiş (PurgedAt) müşteriyi aday listesinden düşürür; hafızası henüz silinmemiş olsa da öneri olmaz.
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var purged = AddCustomer(db, lic, "silinen_musteri", purged: true);
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        var source = HashedTx(db, lic, hash, TimeSpan.FromDays(2), DecidedFor(purged.Id, now.AddHours(-3)));
        Bond(db, lic, purged.Id, hash, now.AddHours(-3), source.Id);
        var stale = HashedTx(db, lic, hash, TimeSpan.FromDays(6), Undecided(now.AddDays(-6)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Job(db).RunAsync(CancellationToken.None);

        var row = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == stale.Id);
        (row.Status, row.ProposedWpfCustomerId).Should().Be((PaymentMatchStatus.NoProposal, (Guid?)null));
    }

    [Fact]
    public async Task Bagdan_sonra_hesaplanmis_aciklamasi_silinmis_saklama_sinirindaki_ve_durdurulmus_baglantidaki_satira_tarama_dokunmaz()
    {
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        var source = HashedTx(db, lic, hash, TimeSpan.FromDays(10), DecidedFor(customer.Id, now.AddDays(-9)));
        Bond(db, lic, customer.Id, hash, now.AddDays(-9), source.Id);
        // Bağdan sonra hesaplanmış: hafızayı zaten gördü (açıklamadaki kullanıcı adı çatıştı, öneri yok).
        var after = HashedTx(db, lic, hash, TimeSpan.FromDays(8), Undecided(now.AddDays(-8), "conflict:username=baska,iban-memory"));
        // Açıklaması silinmiş (saklama ya da kişi silmesi): kullanıcı adı katmanı kaybolur, öneri bozulurdu.
        var scrubbed = HashedTx(db, lic, hash, TimeSpan.FromDays(12), Undecided(now.AddDays(-12)));
        scrubbed.Description = null; scrubbed.DescriptionPurgedAt = now.AddDays(-1);
        // Bağdan önce hesaplanmış ama eşleşmeyen açıklamanın saklama sınırına bir günden yakın: saklama işi açıklamayı jetonu
        // ilerletmeden siler, yeniden hesap onunla çakışmasız yarışırdı (PaymentMatchReconciler.ReevaluationSince).
        var edge = HashedTx(db, lic, hash, TimeSpan.FromDays(BankMatchSweepJob.LookbackDays - 0.5), Undecided(now.AddDays(-20)));
        // Durdurulmuş bağlantının lisansı (KVKK K-6).
        var stopped = Guid.NewGuid();
        db.ObifinConnections.Add(new ObifinConnection { Id = Guid.NewGuid(), LicenseId = stopped, BaseUrl = "https://obifin.invalid",
            UserCode = $"u-{Guid.NewGuid():N}", Status = ObifinConnectionStatus.Disabled, DisabledAt = now, CreatedAt = now, UpdatedAt = now });
        var stoppedCustomer = AddCustomer(db, stopped, "ornek_musteri34");
        var stoppedSource = HashedTx(db, stopped, hash, TimeSpan.FromDays(3), DecidedFor(stoppedCustomer.Id, now.AddDays(-2)));
        Bond(db, stopped, stoppedCustomer.Id, hash, now.AddDays(-2), stoppedSource.Id);
        var stoppedStale = HashedTx(db, stopped, hash, TimeSpan.FromDays(5), Undecided(now.AddDays(-5)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.BankTransactionId);

        await Job(db).RunAsync(CancellationToken.None);

        foreach (var tx in new[] { after, scrubbed, edge, stoppedStale, source })
            (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == tx.Id))
                .Should().BeEquivalentTo(before[tx.Id], o => o.Excluding(m => m.BankTransaction), tx.Id.ToString());
    }

    [Fact]
    public async Task Hesaplandiktan_sonra_dislanan_kodlu_hareket_taramada_dislama_kanitini_alir_bir_daha_secilmez()
    {
        // Dışlama kodları ayardır: kod listeye satır hesaplandıktan sonra girebilir. Bellekte atlansaydı satır her saat yeniden
        // seçilir, en yeniden sıralı kotada 30 gün yer kaplardı. Eşleştirici ona "excluded:KOD" yazar (önerisi düşer); sonraki
        // koşunun seçimi öneki eler.
        using var db = NewDb(); var lic = ConnectedLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        var source = HashedTx(db, lic, hash, TimeSpan.FromDays(2), DecidedFor(customer.Id, now.AddHours(-3)));
        Bond(db, lic, customer.Id, hash, now.AddHours(-3), source.Id);
        var pos = HashedTx(db, lic, hash, TimeSpan.FromDays(6), Undecided(now.AddDays(-6)));
        pos.TransactionCode = "CCP"; // varsayılan dışlama listesinde (POS tahsilatı)
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Job(db).RunAsync(CancellationToken.None);

        var row = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == pos.Id);
        (row.Status, row.ProposedWpfCustomerId, row.Evidence).Should().Be((PaymentMatchStatus.NoProposal, (Guid?)null, "excluded:CCP"));

        await Job(db).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == pos.Id)).UpdatedAt
            .Should().Be(row.UpdatedAt, "ikinci koşu dışlanan satırı seçmez");
    }

    [Fact]
    public async Task Ikinci_asama_bagi_yalniz_kendi_lisansinda_uygular_ayni_ozetli_iki_etkin_lisans()
    {
        // Aynı gönderici iki yayıncıya da havale gönderebilir; özet lisanslar arasında aynıdır. Bir lisansın bağı öbür lisansın
        // satırına öneri üretmez ((a) aynı lisansın bağı); öbür lisansın bağı silinmişse onun "iban-memory" önerisi, ilk lisansın
        // aynı özetli bağı dursa da geri alınır ((b) aynı lisansta bağ yok).
        using var db = NewDb();
        var lic = ConnectedLicense(db); var otherLic = ConnectedLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var otherCustomer = AddCustomer(db, otherLic, "mehmet_k");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        var source = HashedTx(db, lic, hash, TimeSpan.FromDays(2), DecidedFor(customer.Id, now.AddHours(-3)));
        Bond(db, lic, customer.Id, hash, now.AddHours(-3), source.Id);
        var otherStale = HashedTx(db, otherLic, hash, TimeSpan.FromDays(8), Undecided(now.AddDays(-8)));
        var otherOrphan = HashedTx(db, otherLic, hash, TimeSpan.FromDays(4), Undecided(now.AddDays(-1), "iban-memory", otherCustomer.Id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var staleBefore = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == otherStale.Id);

        await Job(db).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == otherStale.Id))
            .Should().BeEquivalentTo(staleBefore, o => o.Excluding(m => m.BankTransaction), "öbür lisansın bağı yok");
        var orphan = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == otherOrphan.Id);
        (orphan.Status, orphan.ProposedWpfCustomerId, orphan.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, "no-signal" + PaymentMatcher.ReevaluationEvidenceSuffix));
    }

    [Theory]
    [InlineData(PaymentMatchDecision.Awaiting)]
    [InlineData(PaymentMatchDecision.Unmatched)]
    [InlineData(PaymentMatchDecision.Excluded)]
    [InlineData(PaymentMatchDecision.Dismissed)]
    [InlineData(PaymentMatchDecision.ClosedByReceipt)]
    public async Task Tarama_karar_katmanindaki_satiri_ikinci_asamada_secmez(PaymentMatchDecision decision)
    {
        // K5 (tasarım §2.4): karar katmanındaki satır bağdan önce hesaplanmış olsa da 2. aşamada seçilmez. Seçilseydi eşleştirici
        // (K1) ona yine dokunmazdı; ama bağdan eski kalan satır her koşuda yeniden seçilip koşunun kotasında yer kaplardı. Seçim
        // bu yüzden hareketin hiç okunmamasıyla gösterilir. Kilit Unmatched'ı da kapsar: onun yeniden değerlendirmesi 3. aşamadır,
        // yalnız enabled lisansta (bu lisans enabled değil, 3. aşama da seçmez).
        var reads = Reads.Reset();
        using var db = NewDb(reads); var lic = ConnectedLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var other = AddCustomer(db, lic, "mehmet_k");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        var source = HashedTx(db, lic, hash, TimeSpan.FromDays(2), DecidedFor(customer.Id, now.AddHours(-3)));
        Bond(db, lic, customer.Id, hash, now.AddHours(-3), source.Id);
        var locked = HashedTx(db, lic, hash, TimeSpan.FromDays(8), new PaymentMatch
        {
            Decision = decision, Status = PaymentMatchStatus.Proposed, ProposedWpfCustomerId = other.Id,
            Layer = PaymentMatchLayer.NameAmount, Confidence = PaymentMatcher.NameConfidence, Evidence = "name:2",
            MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = now.AddDays(-8), UpdatedAt = now.AddDays(-8),
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == locked.Id);
        reads.Watch = locked.Id;

        await Job(db).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == locked.Id))
            .Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction));
        reads.Count.Should().Be(0, "2. aşamanın seçimi karar katmanındaki hareketi döndürmez");
    }

    // ---- 3. aşama: eşleşmeyen havale IBAN değişince (S3a planı Görev 12, Karar 15) ----

    /// <summary>Değerlendirmede öneri ve aday çıkmamış eşleşmeyen satır (kaydetmez): kişi düzeyi sürüm, revizyon 1, jeton
    /// <paramref name="evaluatedAt"/>.</summary>
    private static PaymentMatch UnmatchedRow(DateTimeOffset evaluatedAt) => new()
    {
        Decision = PaymentMatchDecision.Unmatched, DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink,
        Status = PaymentMatchStatus.NoProposal, Layer = PaymentMatchLayer.None, Evidence = "no-signal",
        MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = evaluatedAt, UpdatedAt = evaluatedAt,
    };

    [Theory]
    [InlineData("CCP", "TL")]
    [InlineData("FT", "USD")]
    public async Task Tarama_dislanan_eslesmeyen_satiri_ucuncu_asamada_secmez(string code, string currency)
    {
        // Karar 15'in seçimi dışlanmamış satırdır (eşleştiricinin kuralı, PaymentMatcher.IsExcluded: kod dışlama listesinde ya da
        // para birimi TL/TRY değil); kod listeye satır değerlendirildikten sonra girebilir. Servis dışlanan satıra dokunmaz (taze
        // satırda yeniden sınar), ama seçim onu elemeseydi satır bağdan eski kaldığı için her saatlik koşuda yeniden seçilir,
        // pencere boyunca koşunun kotasında (MaxReevaluationsPerRun) yer kaplardı. Seçim bu yüzden hareketin hiç okunmamasıyla
        // gösterilir; aynı özetli dışlanmamış komşu seçilir ve soruya döner (seçim çalışıyor).
        var reads = Reads.Reset();
        using var db = NewDb(reads); var lic = EnabledLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        var excluded = HashedTx(db, lic, hash, TimeSpan.FromDays(2), UnmatchedRow(now.AddDays(-2)));
        excluded.TransactionCode = code; excluded.Currency = currency;
        var neighbour = HashedTx(db, lic, hash, TimeSpan.FromDays(3), UnmatchedRow(now.AddDays(-3)));
        Bond(db, lic, customer.Id, hash, now.AddHours(-1), source: null);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == excluded.Id);
        reads.Watch = excluded.Id;

        await DecisionJob(db, new LogRecorder()).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == neighbour.Id)).Decision
            .Should().Be(PaymentMatchDecision.Awaiting, "dışlanmamış komşu seçilir, bağ öneri üretir");
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == excluded.Id))
            .Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), "servis dışlanan satıra dokunmaz");
        reads.Count.Should().Be(0, "3. aşamanın seçimi dışlanan hareketi döndürmez");
    }

    [Theory]
    [InlineData("declined")]
    [InlineData("reverted")]
    [InlineData("purged")]
    [InlineData("outside")]
    [InlineData("decided")]
    public async Task Tarama_reddedilmis_aciklamasi_silinmis_pencere_disi_ya_da_karar_anli_eslesmeyen_satiri_ucuncu_asamada_secmez(
        string hal)
    {
        // Karar 15'in seçiminin öbür süzgeçleri: hareketin olaylarında Declined ya da Reverted yok ("Hayır" denmiş ya da onayı geri
        // alınmış satır, tasarım §3), açıklaması silinmemiş, ReevaluationSince penceresinde, karar anı boş (Karar 4(5): değerlendirmeden
        // önce yönetici kararı, dekontsuz). Servis bu satırları taze satırda yeniden sınar, yazmadan yanlış döner; seçim onları
        // elemeseydi satır bağdan eski kaldığı için her saatlik koşuda yeniden seçilip koşunun kotasında (MaxReevaluationsPerRun)
        // yer kaplardı. Dışlama testinin kalıbı: seçim hareketin hiç okunmamasıyla gösterilir, aynı özetli komşu soruya döner.
        // Geri alınmış satır tohumlanmış olayla değil gerçek geri almayla kurulur (S3b Görev 12): banka satırıyla onaylı satır geri
        // alınır, satır Unmatched olur, olay Reverted; bağ geri almadan (satırın jetonundan) yenidir.
        var reads = Reads.Reset();
        using var db = NewDb(reads); var lic = EnabledLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        // Pencere saklama sınırından bir gün içeride (PaymentMatchReconciler.ReevaluationSince; 2. aşamanın sınır satırı gibi).
        var age = hal == "outside" ? TimeSpan.FromDays(BankMatchSweepJob.LookbackDays - 0.5) : TimeSpan.FromDays(2);
        var row = UnmatchedRow(now - age);
        var skipped = HashedTx(db, lic, hash, age, row);
        switch (hal)
        {
            case "declined":
                db.BankDecisionEvents.Add(new BankDecisionEvent
                {
                    Id = Guid.NewGuid(), LicenseId = lic, CreatedAt = now.AddDays(-1), TxId = skipped.Id,
                    ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel,
                    Action = BankDecisionActions.Declined, RuleVersion = BankAutoApproveRule.Version,
                });
                break;
            case "reverted":
                var bankPayment = new Payment
                {
                    Id = Guid.NewGuid(), LicenseId = lic, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
                    ApprovalSource = PaymentApprovalSource.BankHuman, Amount = skipped.Amount, PaidAt = skipped.OccurredAt,
                    PayerName = "", ReferansNo = $"bank:{skipped.Id:N}:1", WpfCustomerId = customer.Id, BankTransactionId = skipped.Id,
                    ApprovedAt = now - age, CreatedAt = now - age, UpdatedAt = now - age,
                };
                db.Payments.Add(bankPayment);
                row.Decision = PaymentMatchDecision.Approved; row.DecisionRevision = 2; row.Status = PaymentMatchStatus.ManualOnly;
                row.PaymentId = bankPayment.Id; row.ActualWpfCustomerId = customer.Id; row.DecidedAt = now - age;
                break;
            case "purged":
                skipped.Description = null; skipped.DescriptionPurgedAt = now.AddDays(-1);
                break;
            case "decided":
                row.Status = PaymentMatchStatus.ManualOnly; row.ActualWpfCustomerId = customer.Id;
                row.DecidedAt = now.AddDays(-3);
                break;
        }
        var neighbour = HashedTx(db, lic, hash, TimeSpan.FromDays(3), UnmatchedRow(now.AddDays(-3)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var bondAt = now.AddHours(-1);
        if (hal == "reverted")
        {
            var reverted = await BankServiceGraph.Build(db).Decisions.RevertAsync(lic, skipped.Id, BankRevertReason.WrongCustomer,
                2, Guid.NewGuid(), new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel),
                DataDestruction.AdminActor, CancellationToken.None);
            reverted.Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: onay geri alındı");
            db.ChangeTracker.Clear();
            var revertedRow = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == skipped.Id);
            revertedRow.Decision.Should().Be(PaymentMatchDecision.Unmatched, "ön koşul");
            bondAt = revertedRow.UpdatedAt.AddSeconds(1);
        }
        Bond(db, lic, customer.Id, hash, bondAt, source: null);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == skipped.Id);
        reads.Watch = skipped.Id;

        await DecisionJob(db, new LogRecorder()).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == neighbour.Id)).Decision
            .Should().Be(PaymentMatchDecision.Awaiting, "aynı özetli komşu seçilir, bağ öneri üretir");
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == skipped.Id))
            .Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), "servis bu satıra dokunmaz");
        reads.Count.Should().Be(0, "3. aşamanın seçimi bu hareketi döndürmez");
    }

    // ---- 1b: değerlendirilmeyi bekleyenlerde hata sayımı (S3a planı Görev 10) ----

    [Fact]
    public async Task Birinci_asamada_dusen_hareket_ayni_kosuda_1bde_yeniden_denenmez_bir_kez_sayilir()
    {
        // Karar yolunda düşen hareket satırsız kalır ve 1b'nin kuyruğuna da girer. Aynı koşuda yeniden denenseydi hata iki kez
        // loglanır ve sayılırdı: Error kotasında iki yer, "harekette düştü" hareketi değil denemeyi sayardı. Sonraki koşu dener.
        var probe = new SaveProbe();
        using var db = NewDb(probe); var lic = EnabledLicense(db);
        var poisoned = Tx(lic, "HAVALE siparis", TimeSpan.FromDays(5));
        db.BankTransactions.Add(poisoned);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        probe.FailFor = poisoned.Id;
        var log = new LogRecorder();

        var act = () => DecisionJob(db, log).RunAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<AggregateException>()).Which.Message.Should().Contain("taraması 1 harekette düştü");
        probe.Thrown.Should().Be(1, "1b bu koşunun 1. aşamasında düşen hareketi yeniden denemez");
        log.Errors.Should().ContainSingle().Which.Message.Should().Contain(poisoned.Id.ToString());

        probe.FailFor = null;
        (await DecisionJob(db, new LogRecorder()).RunAsync(CancellationToken.None)).Should().Be(1, "sonraki koşu yeniden dener");
        (await db.PaymentMatches.AsNoTracking().SingleAsync()).Decision.Should().Be(PaymentMatchDecision.Unmatched);
    }

    [Fact]
    public async Task Bekleme_kuyrugunun_basindaki_kalici_hatalar_yalniz_1bi_keser_ikinci_ve_ucuncu_asama_kosar()
    {
        // 1b'nin kuyruğu yaşlanmaz (LookbackDays yok): karar yolunda kalıcı düşen hareketler kuyruğun başında birikir. Ardışık
        // sayaç 1. aşamayla ortak olsaydı her koşu kesilir, bir lisansın verisi bütün lisansların 2. aşamasını (IBAN hafızası
        // telafisi) ve 3. aşamasını (eşleşmeyen havalenin soruya dönüşü) durdururdu. 1b yine sınırında kesilir: kesinti de böyle
        // görünür.
        var probe = new SaveProbe();
        using var db = NewDb(probe);
        var enabled = EnabledLicense(db);
        var poisoned = Enumerable.Range(0, BankMatchSweepJob.ConsecutiveFailureLimit + 1)
            .Select(i => Tx(enabled, "HAVALE siparis", TimeSpan.FromDays(40) - TimeSpan.FromMinutes(i)))
            .ToList();
        db.BankTransactions.AddRange(poisoned);
        // Aynı lisansta bağdan eski eşleşmeyen havale: 3. aşama soruya döndürür.
        var enabledCustomer = AddCustomer(db, enabled, "ornek_musteri34");
        var hash = NewHash();
        var unmatched = HashedTx(db, enabled, hash, TimeSpan.FromDays(2), UnmatchedRow(DateTimeOffset.UtcNow.AddDays(-2)));
        Bond(db, enabled, enabledCustomer.Id, hash, DateTimeOffset.UtcNow.AddHours(-1), source: null);
        // Karar katmanı kapalı başka bir lisansta silinmiş bağdan kalmış öneri: 2. aşama geri alır.
        var other = ConnectedLicense(db);
        var customer = AddCustomer(db, other, "ornek_musteri34");
        var orphan = HashedTx(db, other, NewHash(), TimeSpan.FromDays(4),
            Undecided(DateTimeOffset.UtcNow.AddDays(-1), "iban-memory", customer.Id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        probe.FailForAny = poisoned.Select(t => t.Id).ToHashSet();

        var act = () => DecisionJob(db, new LogRecorder()).RunAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<AggregateException>()).Which;
        probe.Thrown.Should().Be(BankMatchSweepJob.ConsecutiveFailureLimit, "1b art arda hatada kesilir");
        var row = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == orphan.Id);
        (row.Status, row.ProposedWpfCustomerId, row.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, "no-signal" + PaymentMatcher.ReevaluationEvidenceSuffix),
            "1b'nin kesilmesi 2. aşamayı durdurmaz");
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == unmatched.Id)).Decision
            .Should().Be(PaymentMatchDecision.Awaiting, "1b'nin kesilmesi 3. aşamayı da durdurmaz");
        thrown.Message.Should().Contain($"taraması {BankMatchSweepJob.ConsecutiveFailureLimit} harekette düştü")
            .And.NotContain("koşu kesildi", "yalnız 1b kesildi");
    }

    [Fact]
    public async Task Ikinci_asama_art_arda_hatada_kesilirse_ucuncu_asama_kosmaz()
    {
        // Ardışık sayaç 1., 2. ve 3. aşamada ortak: 2. aşamadaki art arda hata kesintidir (DB gitti), 3. aşama koşmaz; koşsaydı
        // kesintide bir aşama daha sınırına dek hata üretip loglardı. Kesinti geçince sonraki koşu 3. aşamayı koşar (satır seçilir).
        var probe = new SaveProbe();
        using var db = NewDb(probe);
        var enabled = EnabledLicense(db);
        var customer = AddCustomer(db, enabled, "ornek_musteri34");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        var unmatched = HashedTx(db, enabled, hash, TimeSpan.FromDays(2), UnmatchedRow(now.AddDays(-2)));
        Bond(db, enabled, customer.Id, hash, now.AddHours(-1), source: null);
        // Karar katmanı kapalı başka bir lisansta silinmiş bağlardan kalmış öneriler: 2. aşama hepsini seçer, hepsi düşer.
        var other = ConnectedLicense(db);
        var otherCustomer = AddCustomer(db, other, "mehmet_k");
        var orphans = Enumerable.Range(0, BankMatchSweepJob.ConsecutiveFailureLimit + 1)
            .Select(i => HashedTx(db, other, NewHash(), TimeSpan.FromDays(4) - TimeSpan.FromMinutes(i),
                Undecided(now.AddDays(-1), "iban-memory", otherCustomer.Id)))
            .ToList();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == unmatched.Id);
        probe.FailForAny = orphans.Select(t => t.Id).ToHashSet();

        var act = () => DecisionJob(db, new LogRecorder()).RunAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<AggregateException>()).Which;
        probe.Thrown.Should().Be(BankMatchSweepJob.ConsecutiveFailureLimit, "2. aşama art arda hatada kesilir");
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == unmatched.Id))
            .Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), "2. aşama kesilince 3. aşama koşmaz");
        thrown.Message.Should().Contain("koşu kesildi");

        probe.FailForAny = null;
        await DecisionJob(db, new LogRecorder()).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == unmatched.Id)).Decision
            .Should().Be(PaymentMatchDecision.Awaiting, "kesinti geçince 3. aşama satırı soruya döndürür");
    }

    [Fact]
    public async Task Ucuncu_asamada_dusen_hareket_raporlanir_siradakini_bekletmez()
    {
        // 3. aşamanın hatası öbür aşamalarınki gibi: loglanır (hareket Id'si), sayılır, sıradakine geçilir, sonda tek
        // AggregateException (Hangfire koşuyu Failed gösterir); düşen kayıt hiçbir şey yazmaz, sonraki koşu yeniden dener.
        var probe = new SaveProbe();
        using var db = NewDb(probe); var lic = EnabledLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var hash = NewHash();
        var now = DateTimeOffset.UtcNow;
        // En yeniden başlanır: düşen hareket önce denenir.
        var poisoned = HashedTx(db, lic, hash, TimeSpan.FromDays(2), UnmatchedRow(now.AddDays(-2)));
        var next = HashedTx(db, lic, hash, TimeSpan.FromDays(3), UnmatchedRow(now.AddDays(-3)));
        Bond(db, lic, customer.Id, hash, now.AddHours(-1), source: null);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == poisoned.Id);
        probe.FailFor = poisoned.Id;
        var log = new LogRecorder();

        var act = () => DecisionJob(db, log).RunAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<AggregateException>()).Which.Message.Should().Contain("taraması 1 harekette düştü");
        probe.Thrown.Should().Be(1);
        log.Errors.Should().ContainSingle().Which.Message.Should().Contain(poisoned.Id.ToString());
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == poisoned.Id))
            .Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction), "düşen kayıt hiçbir şey yazmaz");
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == next.Id)).Decision
            .Should().Be(PaymentMatchDecision.Awaiting, "düşen hareket sıradakini bekletmez");

        probe.FailFor = null;
        await DecisionJob(db, new LogRecorder()).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == poisoned.Id)).Decision
            .Should().Be(PaymentMatchDecision.Awaiting, "sonraki koşu yeniden dener");
    }

    // ---- Yayıncıya havale bildirimi (S3c planı Görev 4, Karar 4) ----

    /// <summary>Koşuda yeni doğan <c>Awaiting</c>'ler lisans başına tek bildirimde birleşir (tasarım §6): A'da iki kullanıcı adlı
    /// hareket (soru) ve bir sinyalsiz (<c>Unmatched</c>: sayılmaz), B'de bir kullanıcı adlı. Gövde yalnız sayı, alıcı lisansın
    /// kiracısı. İkinci koşu yeni soru doğurmaz, bildirim de üretmez.</summary>
    [Fact]
    public async Task Karar_yolunda_yeni_Awaitingler_lisans_basina_tek_bildirim_Unmatched_sayilmaz()
    {
        using var db = NewDb();
        var first = EnabledLicense(db);
        var second = EnabledLicense(db);
        AddCustomer(db, first, "ornek_musteri34");
        AddCustomer(db, second, "ornek_musteri34");
        db.BankTransactions.AddRange(
            Tx(first, "HAVALE ornek_musteri34", TimeSpan.FromDays(3)), Tx(first, "HAVALE ornek_musteri34", TimeSpan.FromDays(2)),
            Tx(first, "HAVALE siparis", TimeSpan.FromDays(1)), Tx(second, "HAVALE ornek_musteri34", TimeSpan.FromDays(2)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var push = new RecordingNotificationSender();

        await DecisionJob(db, new LogRecorder(), push).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().Select(m => m.Decision).ToListAsync()).Should().BeEquivalentTo(new[]
        {
            PaymentMatchDecision.Awaiting, PaymentMatchDecision.Awaiting, PaymentMatchDecision.Unmatched,
            PaymentMatchDecision.Awaiting,
        }, "ön koşul: üç soru, bir eşleşmeyen");
        var firstTenant = await TenantOf(db, first);
        var secondTenant = await TenantOf(db, second);
        push.Sent.Select(n => (n.CustomerId, n.Body)).Should().BeEquivalentTo(new[]
        {
            (firstTenant, "2 havale onay bekliyor"),
            (secondTenant, "1 havale onay bekliyor"),
        }, "lisans başına tek bildirim; Unmatched sayılmaz");
        push.Sent.Should().OnlyContain(n => n.Title == "Banka havalesi" && n.Data!["type"] == "bank-transfer");

        await DecisionJob(db, new LogRecorder(), push).RunAsync(CancellationToken.None);

        push.Sent.Should().HaveCount(2, "ikinci koşu yeni soru doğurmaz, bildirim üretmez");
    }

    /// <summary>Karar 4 (ii): 1. aşama, 1b ve 3. aşamanın yeni soruları aynı sayaca girer, lisans başına TEK bildirimde toplanır.
    /// Aynı lisansta satırsız hareket (1. aşama), gölgede yazılmış <see cref="PaymentMatchDecision.None"/> satırlı hareket (yalnız
    /// 1b seçer: satırı olduğu için 1. aşama almaz) ve bağdan eski eşleşmeyen havale (3. aşama); üçü de soruya döner, bildirim bir
    /// tane, sayı üç.</summary>
    [Fact]
    public async Task Birinci_asama_1b_ve_ucuncu_asamanin_sorulari_lisans_basina_tek_bildirimde_toplanir()
    {
        using var db = NewDb(); var lic = EnabledLicense(db);
        var customer = AddCustomer(db, lic, "ornek_musteri34");
        var now = DateTimeOffset.UtcNow;
        var firstStage = Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(3));
        db.BankTransactions.Add(firstStage);
        var queued = HashedTx(db, lic, NewHash(), TimeSpan.FromDays(2), Undecided(now.AddDays(-2)),
            description: "HAVALE ornek_musteri34");
        var hash = NewHash();
        var unmatched = HashedTx(db, lic, hash, TimeSpan.FromDays(4), UnmatchedRow(now.AddDays(-4)));
        Bond(db, lic, customer.Id, hash, now.AddHours(-1), source: null);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == queued.Id)).Decision
            .Should().Be(PaymentMatchDecision.None, "ön koşul: 1b'nin hareketi karar katmanına girmemiş satırlı");
        var push = new RecordingNotificationSender();

        await DecisionJob(db, new LogRecorder(), push).RunAsync(CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking()
                .Where(m => m.BankTransactionId == firstStage.Id || m.BankTransactionId == queued.Id
                    || m.BankTransactionId == unmatched.Id)
                .Select(m => m.Decision).ToListAsync())
            .Should().Equal(Enumerable.Repeat(PaymentMatchDecision.Awaiting, 3), "ön koşul: üç aşamanın her biri bir soru doğurdu");
        var sent = push.Sent.Should().ContainSingle("lisans başına tek bildirim").Subject;
        sent.CustomerId.Should().Be(await TenantOf(db, lic));
        sent.Body.Should().Be(BroadcasterPushTexts.BankTransferBody(3), "1. aşama + 1b + 3. aşama");
    }

    /// <summary>Review Focus 1: koşu bir hareketin hatasıyla düşse de (sonda <see cref="AggregateException"/>) commit edilmiş
    /// sorular bildirilir; bildirim <c>finally</c>'de, istisna işten çıkmadan önce gider. Tarama onları bir daha değerlendirmez
    /// (<c>AlreadyDecided</c>): istisna bildirimi yutsaydı kayıp kalıcı olurdu.</summary>
    [Fact]
    public async Task Kosu_duserken_bile_bildirim_AggregateExceptiondan_once_gider()
    {
        var probe = new SaveProbe();
        using var db = NewDb(probe); var lic = EnabledLicense(db);
        AddCustomer(db, lic, "ornek_musteri34");
        var poisoned = Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(5));
        db.BankTransactions.AddRange(poisoned, Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(4)),
            Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(3)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        probe.FailFor = poisoned.Id;
        var push = new RecordingNotificationSender();

        var act = () => DecisionJob(db, new LogRecorder(), push).RunAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<AggregateException>()).Which.Message.Should().Contain("taraması 1 harekette düştü");
        push.Sent.Should().ContainSingle("koşunun iki sorusu tek bildirimde").Which.Body.Should().Be("2 havale onay bekliyor");
    }

    /// <summary>Review Focus 1: işin kendi iptalinde de commit edilmiş soru bildirilir
    /// (<see cref="Isin_kendi_iptali_dongu_ortasinda_hemen_yukari_cikar_hata_sayilmaz"/> düzeneği, karar yolunda): ilk sorunun
    /// kaydından sonra iş iptal edilir, iş <see cref="OperationCanceledException"/> ile çıkar, bildirim yine gider. <c>finally</c>
    /// iptal edilemez jeton geçirir; işin jetonu geçseydi kapı okuması iptalle düşer, bildirim kalıcı kaybolurdu.</summary>
    [Fact]
    public async Task Is_iptal_edilince_de_commit_edilen_soru_bildirilir()
    {
        var probe = new SaveProbe();
        using var db = NewDb(probe); var lic = EnabledLicense(db);
        AddCustomer(db, lic, "ornek_musteri34");
        db.BankTransactions.AddRange(Enumerable.Range(0, 3)
            .Select(i => Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(3) - TimeSpan.FromMinutes(i))));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        using var cts = new CancellationTokenSource();
        probe.CancelAfterSave = cts;   // ilk sorunun kaydı commit edilince iş iptal edilir
        var push = new RecordingNotificationSender();

        var act = () => DecisionJob(db, new LogRecorder(), push).RunAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await db.PaymentMatches.AsNoTracking().Select(m => m.Decision).ToListAsync())
            .Should().Equal(new[] { PaymentMatchDecision.Awaiting }, "ön koşul: iptalden önce tek soru commit edildi");
        push.Sent.Should().ContainSingle().Which.Body.Should().Be("1 havale onay bekliyor");
    }

    /// <summary>Koruma kolu: gölge yolda (anahtarsız iş, soruları açık olmayan lisans) soru doğmaz, bildirim de yok.</summary>
    [Fact]
    public async Task Golge_yolda_bildirim_yok()
    {
        using var db = NewDb(); var lic = ConnectedLicense(db);
        AddCustomer(db, lic, "ornek_musteri34");
        db.BankTransactions.Add(Tx(lic, "HAVALE ornek_musteri34", TimeSpan.FromDays(2)));
        await db.SaveChangesAsync();
        var push = new RecordingNotificationSender();

        (await Job(db, push: push).RunAsync(CancellationToken.None)).Should().Be(1, "ön koşul: hareket gölgede değerlendirildi");

        push.Sent.Should().BeEmpty();
    }

    /// <summary>Lisansın kiracısı (bildirimin alıcısı).</summary>
    private static Task<Guid> TenantOf(LicenseDbContext db, Guid lic) =>
        db.Licenses.AsNoTracking().Where(l => l.Id == lic).Select(l => l.CustomerId).SingleAsync();

    /// <summary>K5'in okuma sayacı, sınıf boyunca tek örnek. Tekil (singleton) kesmecidir: her yeni örnek EF'e yeni iç servis
    /// sağlayıcı kurdurur (bağlamın <c>OnConfiguring</c>'i yüzünden iki), süreçte 20'yi aşan sağlayıcı
    /// <c>ManyServiceProvidersCreatedWarning</c> ile düşer. Teorinin satırları aynı örneği paylaşır (sınıfın testleri sırayla koşar),
    /// her test başta sıfırlar.</summary>
    private static readonly TransactionReads Reads = new();

    /// <summary>İzlenen hareketin varlık olarak kaç kez okunduğunu sayar (izlenmeden okuma dahil): bir seçim sorgusu onu döndürdüyse
    /// okunmuştur. Kilitli satırı eşleştirici yine dokunmadan döndürdüğü için seçim sonuç durumunda görünmez; sayaç görünür kılar.</summary>
    private sealed class TransactionReads : IMaterializationInterceptor
    {
        public Guid? Watch { get; set; }
        public int Count { get; private set; }

        /// <summary>İzlenen hareketi ve sayacı sıfırlar (paylaşılan örnek, testin başında).</summary>
        public TransactionReads Reset()
        {
            Watch = null;
            Count = 0;
            return this;
        }

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is BankTransaction t && t.Id == Watch) Count++;
            return entity;
        }
    }
}
