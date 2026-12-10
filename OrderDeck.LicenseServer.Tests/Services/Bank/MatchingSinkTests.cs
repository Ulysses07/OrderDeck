using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

public sealed class MatchingSinkTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public MatchingSinkTests(ApiFactory factory) => _factory = factory;

    /// <summary>Kaydı istenirse düşürür: eşleştiricinin yazısı patlasın (DB kesintisi, zaman aşımı).</summary>
    private sealed class FailingSaveInterceptor : SaveChangesInterceptor
    {
        public Func<Exception>? Fail { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fail is { } fail) throw fail();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Hata günlüklerini (biçimlenmiş metin + istisna) toplar.</summary>
    private sealed class ErrorRecorder : ILogger<MatchingBankTransactionSink>
    {
        public List<(string Message, Exception? Exception)> Errors { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Errors.Add((formatter(state, exception), exception));
        }
    }

    /// <summary>Açılan ve kapanan kapsamları sayar; sink'in alt kapsamına (ve bağlamına) testten erişim verir.</summary>
    private sealed class CountingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public int Created { get; private set; }
        public int Disposed { get; private set; }
        public IServiceScope? Last { get; private set; }

        public IServiceScope CreateScope()
        {
            Created++;
            var scope = new Scope(this, inner.CreateScope());
            Last = scope;
            return scope;
        }

        private sealed class Scope(CountingScopeFactory owner, IServiceScope scope) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider => scope.ServiceProvider;
            public void Dispose() { owner.Disposed++; scope.Dispose(); }
            public ValueTask DisposeAsync() { owner.Disposed++; return ((IAsyncDisposable)scope).DisposeAsync(); }
        }
    }

    /// <summary>Üretimin değerlendirme kayıtları (<see cref="BankServiceGraph.AddTo"/>); her çağrı kendi InMemory veritabanı. Lisans
    /// tohumlanmaz: değerlendirme gölge yoldadır, bugünkü davranış birebir (koruma). <paramref name="keyed"/>: üretilmiş geçerli
    /// banka anahtarı (<see cref="EnabledLicenseAsync"/> lisansı karar yolundan değerlendirilir); anahtarsızda hiçbir lisans
    /// <c>enabled</c> olmaz. <paramref name="withNotifier"/> yanlışsa <see cref="BankTransferNotifier"/> kaydı çıkarılır (çözüm
    /// hatası). Push kaydedicisi <see cref="Push"/> ile alınır.</summary>
    private static ServiceProvider Provider(IInterceptor? interceptor = null, bool keyed = false, bool withNotifier = true)
    {
        var name = $"sink-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<LicenseDbContext>(o =>
        {
            o.UseInMemoryDatabase(name);
            if (interceptor is not null) o.AddInterceptors(interceptor);
        });
        BankServiceGraph.AddTo(services);
        if (keyed)
        {
            var key = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
            services.Configure<BankOptions>(o => o.HashKey = key);
        }
        if (!withNotifier) services.RemoveAll<BankTransferNotifier>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Sağlayıcının push kaydedicisi (<see cref="BankServiceGraph.AddTo"/> ekler).</summary>
    private static RecordingNotificationSender Push(IServiceProvider sp)
        => (RecordingNotificationSender)sp.GetRequiredService<INotificationSender>();

    /// <summary>Karar katmanı açık lisans: bayrak, dünkü <c>Since</c>, Verified bağlantı ve açıklamada adı geçecek müşteri. Kimlik
    /// alanları üretilir. Anahtarlı sağlayıcıda <c>enabled</c>.</summary>
    private static async Task<(Guid LicenseId, Guid TenantId)> EnabledLicenseAsync(IServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var lic = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.Licenses.Add(new License
        {
            Id = lic, CustomerId = tenant, LicenseKey = $"snk-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-1),
        });
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = lic, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
            Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
        });
        db.WpfCustomerProjections.Add(Customer(lic, "ornek_musteri34"));
        await db.SaveChangesAsync();
        return (lic, tenant);
    }

    /// <summary>Lisansa gelen hareketleri yazar (açıklamalar sırayla).</summary>
    private static async Task<List<BankTransaction>> AddIncomingAsync(IServiceProvider sp, Guid lic, params string[] descriptions)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var txs = descriptions.Select(d => Incoming(lic, d)).ToList();
        db.BankTransactions.AddRange(txs);
        await db.SaveChangesAsync();
        return txs;
    }

    private static async Task<List<PaymentMatchDecision>> DecisionsAsync(IServiceProvider sp, Guid lic)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().PaymentMatches.AsNoTracking()
            .Where(m => m.LicenseId == lic).Select(m => m.Decision).ToListAsync();
    }

    private static BankTransaction Incoming(Guid lic, string description) => new()
    {
        Id = Guid.NewGuid(), LicenseId = lic, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 100m, Currency = "TL",
        OccurredAt = DateTimeOffset.UtcNow, Description = description, FetchedAt = DateTimeOffset.UtcNow,
    };

    private static WpfCustomerProjection Customer(Guid lic, string username) => new()
    {
        Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = username, UpdatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Lisansa bir müşteri ve açıklamasında onun kullanıcı adı geçen gelen hareketler yazar.</summary>
    private static async Task<(Guid CustomerId, List<BankTransaction> Txs)> SeedAsync(IServiceProvider sp, int count = 1)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var lic = Guid.NewGuid();
        var customer = Customer(lic, "ornek_musteri34");
        db.WpfCustomerProjections.Add(customer);
        var txs = Enumerable.Range(0, count).Select(_ => Incoming(lic, "HAVALE ornek_musteri34")).ToList();
        db.BankTransactions.AddRange(txs);
        await db.SaveChangesAsync();
        return (customer.Id, txs);
    }

    private static async Task<List<PaymentMatch>> MatchesAsync(IServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().PaymentMatches.AsNoTracking().ToListAsync();
    }

    [Fact]
    public void DI_de_sink_eslestirici_olani()
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IBankTransactionSink>().Should().BeOfType<MatchingBankTransactionSink>();
    }

    [Fact]
    public async Task Sink_gelen_hareket_icin_PaymentMatch_yazar()
    {
        await using var sp = Provider();
        var (customerId, txs) = await SeedAsync(sp);
        using var sink = new MatchingBankTransactionSink(sp.GetRequiredService<IServiceScopeFactory>(), new ErrorRecorder());

        await sink.OnNewIncomingAsync(txs[0], CancellationToken.None);

        var match = (await MatchesAsync(sp)).Should().ContainSingle().Subject;
        match.Status.Should().Be(PaymentMatchStatus.Proposed);
        match.ProposedWpfCustomerId.Should().Be(customerId);
    }

    [Fact]
    public async Task Sink_gecikmeli_gelen_hareketle_acik_gap_i_cozer()
    {
        // Dekont hareketten önce onaylandı (gap NoCandidate); hareket çekimle gelince sink öneriyi yazar ve gap'i çözer.
        await using var sp = Provider();
        var (customerId, txs) = await SeedAsync(sp);
        var tx = txs[0];
        Guid paymentId;
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var shopperId = Guid.NewGuid();
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopperId, LicenseId = tx.LicenseId, Platform = "youtube", Username = "ornek_musteri34",
                WpfCustomerId = customerId, JoinedAt = DateTimeOffset.UtcNow,
            });
            var payment = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, ShopperId = shopperId, PayerName = "ORNEK MUSTERI", Amount = tx.Amount,
                PaidAt = tx.OccurredAt.AddHours(-1), ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved,
                ApprovedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            };
            db.Payments.Add(payment);
            db.PaymentMatchGaps.Add(new PaymentMatchGap
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, PaymentId = payment.Id, Reason = PaymentMatchGapReason.NoCandidate,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            paymentId = payment.Id;
        }
        var scopes = new CountingScopeFactory(sp.GetRequiredService<IServiceScopeFactory>());
        using var sink = new MatchingBankTransactionSink(scopes, new ErrorRecorder());

        await sink.OnNewIncomingAsync(tx, CancellationToken.None);

        var match = (await MatchesAsync(sp)).Should().ContainSingle().Subject;
        match.PaymentId.Should().Be(paymentId);
        match.Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman);
        await using var verify = sp.CreateAsyncScope();
        (await verify.ServiceProvider.GetRequiredService<LicenseDbContext>().PaymentMatchGaps.AsNoTracking().SingleAsync())
            .ResolvedBankTransactionId.Should().Be(tx.Id);
        scopes.Last!.ServiceProvider.GetRequiredService<LicenseDbContext>().ChangeTracker.Entries()
            .Should().BeEmpty("gap çözümü de alt bağlamın boşaltılan izleyicisinde koşar");
    }

    [Fact]
    public async Task Sink_cekim_isinin_kaydedilmemis_degisikligini_yazmaz()
    {
        // Üretimdeki gibi: sink çekim işinin kapsamından çözülür, işin bağlamında izlenen bağlantının kaydedilmemiş bir
        // değişikliği var. Eşleştirici o bağlamda koşsaydı kendi SaveChanges'i bunu işin kimlik denetimini atlayarak yazardı.
        var lic = Guid.NewGuid();
        using var jobScope = _factory.Services.CreateScope();
        var jobDb = jobScope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var conn = new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = lic, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
            Status = ObifinConnectionStatus.Verified, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        };
        var customer = Customer(lic, "ornek_musteri34");
        var tx = Incoming(lic, "HAVALE ornek_musteri34");
        jobDb.AddRange(conn, customer, tx);
        await jobDb.SaveChangesAsync();
        conn.LastError = "kaydedilmemiş iş değişikliği";
        var sink = jobScope.ServiceProvider.GetRequiredService<IBankTransactionSink>();

        await sink.OnNewIncomingAsync(tx, CancellationToken.None);

        using var fresh = _factory.Services.CreateScope();
        var freshDb = fresh.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await freshDb.ObifinConnections.AsNoTracking().SingleAsync(c => c.Id == conn.Id)).LastError
            .Should().BeNull("işin bekleyen değişikliği yalnız işin kendi kaydıyla yazılır");
        (await freshDb.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == tx.Id)).ProposedWpfCustomerId
            .Should().Be(customer.Id);
        jobDb.Entry(conn).State.Should().Be(EntityState.Modified, "değişiklik işin izleyicisinde, işe ait kalır");
        jobDb.ChangeTracker.Entries<PaymentMatch>().Should().BeEmpty("öneri satırları işin izleyicisinde birikmez");
        jobDb.Entry(tx).State.Should().Be(EntityState.Unchanged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sink_eslestirme_hatasini_yutar_hareket_kimligiyle_loglar_aciklamayi_yazmaz(bool foreignCancellation)
    {
        // Hareket zaten kaydedildi; eşleştirme hatası çekimi düşürmemeli. İşin kendi token'ı dışındaki iptal (ör. komut
        // zaman aşımı) da bir hatadır, yutulur.
        var interceptor = new FailingSaveInterceptor();
        await using var sp = Provider(interceptor);
        var (_, txs) = await SeedAsync(sp, count: 2);
        var log = new ErrorRecorder();
        using var sink = new MatchingBankTransactionSink(sp.GetRequiredService<IServiceScopeFactory>(), log);
        interceptor.Fail = () => foreignCancellation ? new TaskCanceledException() : new InvalidOperationException("db gitti");

        var act = () => sink.OnNewIncomingAsync(txs[0], CancellationToken.None);

        await act.Should().NotThrowAsync();
        var (message, exception) = log.Errors.Should().ContainSingle().Subject;
        exception.Should().NotBeNull();
        message.Should().Contain(txs[0].Id.ToString());
        // Kimlik çıkarılınca kalan metinde açıklama da tutar da yok (Guid'in hex'i "100" içerebilir, önce o atılır).
        message.Replace(txs[0].Id.ToString(), "").Should().NotContainAny("HAVALE", "ornek", "100");
        (await MatchesAsync(sp)).Should().BeEmpty();

        // Düşen çağrı alt bağlamda iz bırakmaz: aynı koşunun sonraki hareketi normal eşleşir.
        interceptor.Fail = null;
        await sink.OnNewIncomingAsync(txs[1], CancellationToken.None);
        (await MatchesAsync(sp)).Should().ContainSingle().Which.BankTransactionId.Should().Be(txs[1].Id);
    }

    [Fact]
    public async Task Sink_isin_kendi_iptalini_yukari_tasir()
    {
        await using var sp = Provider();
        var (_, txs) = await SeedAsync(sp);
        var log = new ErrorRecorder();
        using var sink = new MatchingBankTransactionSink(sp.GetRequiredService<IServiceScopeFactory>(), log);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => sink.OnNewIncomingAsync(txs[0], cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        log.Errors.Should().BeEmpty("işin kendi iptali hata değildir");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sink_kosu_boyunca_tek_alt_kapsam_acar_izleyiciyi_bosaltir_dispose_ile_kapatir(bool async)
    {
        await using var sp = Provider();
        var (_, txs) = await SeedAsync(sp, count: 3);
        var scopes = new CountingScopeFactory(sp.GetRequiredService<IServiceScopeFactory>());
        var sink = new MatchingBankTransactionSink(scopes, new ErrorRecorder());

        foreach (var tx in txs)
        {
            await sink.OnNewIncomingAsync(tx, CancellationToken.None);
            scopes.Last!.ServiceProvider.GetRequiredService<LicenseDbContext>().ChangeTracker.Entries()
                .Should().BeEmpty("öneri satırları koşu boyunca alt bağlamda da birikmez");
        }

        scopes.Created.Should().Be(1, "bir koşu (sink örneği) tek alt kapsam kullanır");
        (await MatchesAsync(sp)).Should().HaveCount(3);
        if (async) { await sink.DisposeAsync(); await sink.DisposeAsync(); }
        else { sink.Dispose(); sink.Dispose(); }
        scopes.Disposed.Should().Be(1, "alt kapsam sink ile birlikte bir kez kapanır");
    }

    /// <summary>S3c planı Karar 4: sink yeni <c>Awaiting</c>'leri bağlantı boyunca biriktirir, bildirimi yalnız
    /// <see cref="IBankTransactionSink.FlushAsync"/> gönderir (lisans başına tek, yalnız sayı); <c>Unmatched</c> sayılmaz, ikinci
    /// flush aynı soruları yeniden bildirmez.</summary>
    [Fact]
    public async Task Sink_yeni_Awaitingleri_biriktirir_FlushAsync_tek_bildirim_gonderir_ikinci_flush_bos()
    {
        await using var sp = Provider(keyed: true);
        var (lic, tenant) = await EnabledLicenseAsync(sp);
        var txs = await AddIncomingAsync(sp, lic, "HAVALE ornek_musteri34", "HAVALE ornek_musteri34", "HAVALE siparis");
        var push = Push(sp);
        using var sink = new MatchingBankTransactionSink(sp.GetRequiredService<IServiceScopeFactory>(), new ErrorRecorder());

        foreach (var tx in txs) await sink.OnNewIncomingAsync(tx, CancellationToken.None);

        (await DecisionsAsync(sp, lic)).Should().BeEquivalentTo(new[]
        {
            PaymentMatchDecision.Awaiting, PaymentMatchDecision.Awaiting, PaymentMatchDecision.Unmatched,
        }, "ön koşul: iki soru, bir eşleşmeyen");
        push.Sent.Should().BeEmpty("değerlendirme bildirim göndermez, sink biriktirir");

        await sink.FlushAsync(CancellationToken.None);

        var sent = push.Sent.Should().ContainSingle().Subject;
        sent.CustomerId.Should().Be(tenant);
        sent.Title.Should().Be("Banka havalesi");
        sent.Body.Should().Be("2 havale onay bekliyor");
        sent.Data!["type"].Should().Be("bank-transfer");

        await sink.FlushAsync(CancellationToken.None);

        push.Sent.Should().ContainSingle("ikinci flush'ın sayımı boş");
    }

    /// <summary>Gölge yolda (anahtarsız) soru doğmaz, flush bildirim üretmez; hiç değerlendirme yoksa da (boş sayım) yok.</summary>
    [Fact]
    public async Task Sink_golge_yolda_ve_bos_sayimda_bildirim_yok()
    {
        await using var sp = Provider();
        var (lic, _) = await EnabledLicenseAsync(sp);
        var txs = await AddIncomingAsync(sp, lic, "HAVALE ornek_musteri34");
        var push = Push(sp);
        using (var empty = new MatchingBankTransactionSink(sp.GetRequiredService<IServiceScopeFactory>(), new ErrorRecorder()))
            await empty.FlushAsync(CancellationToken.None);
        using var sink = new MatchingBankTransactionSink(sp.GetRequiredService<IServiceScopeFactory>(), new ErrorRecorder());

        await sink.OnNewIncomingAsync(txs[0], CancellationToken.None);
        await sink.FlushAsync(CancellationToken.None);

        (await DecisionsAsync(sp, lic)).Should().ContainSingle().Which.Should().Be(PaymentMatchDecision.None, "gölge yol: soru yok");
        push.Sent.Should().BeEmpty();
    }

    /// <summary>Review Focus 4: bildirici gönderimden hemen önce hâli yeniden okur; soru doğduktan sonra lisans kapatıldıysa
    /// flush göndermez.</summary>
    [Fact]
    public async Task Sink_flush_aninda_lisans_kapatildiysa_gondermez()
    {
        await using var sp = Provider(keyed: true);
        var (lic, _) = await EnabledLicenseAsync(sp);
        var txs = await AddIncomingAsync(sp, lic, "HAVALE ornek_musteri34");
        var push = Push(sp);
        using var sink = new MatchingBankTransactionSink(sp.GetRequiredService<IServiceScopeFactory>(), new ErrorRecorder());
        await sink.OnNewIncomingAsync(txs[0], CancellationToken.None);
        (await DecisionsAsync(sp, lic)).Should().Equal(PaymentMatchDecision.Awaiting);
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.Licenses.SingleAsync(l => l.Id == lic)).BankQuestionsEnabled = false;
            await db.SaveChangesAsync();
        }

        await sink.FlushAsync(CancellationToken.None);

        push.Sent.Should().BeEmpty();
    }

    /// <summary>Review Focus 1: flush çekim işinin <c>finally</c>'sinden çağrılır, fırlatsaydı asıl istisnanın yerine geçerdi.
    /// Bildirici çözülemezse yöntem tamamlanır, tek Error lisansı ve sayıyı taşır (istisna nesnesi geçirilmez), sayım düşer.</summary>
    [Fact]
    public async Task FlushAsync_bildirici_cozulemezse_firlatmaz_Error_lisans_ve_sayi()
    {
        await using var sp = Provider(keyed: true, withNotifier: false);
        var (lic, _) = await EnabledLicenseAsync(sp);
        var txs = await AddIncomingAsync(sp, lic, "HAVALE ornek_musteri34", "HAVALE ornek_musteri34");
        var push = Push(sp);
        // ErrorRecorder: TestHelpers.LogRecorder istisnayı saklamaz, "istisna nesnesi geçirilmez" iddiası onunla kırmızı veremez.
        var log = new ErrorRecorder();
        using var sink = new MatchingBankTransactionSink(sp.GetRequiredService<IServiceScopeFactory>(), log);
        foreach (var tx in txs) await sink.OnNewIncomingAsync(tx, CancellationToken.None);
        (await DecisionsAsync(sp, lic)).Should().Equal(PaymentMatchDecision.Awaiting, PaymentMatchDecision.Awaiting);

        var act = () => sink.FlushAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
        var error = log.Errors.Should().ContainSingle().Subject;
        error.Message.Should().Contain("Bank transfer push failed: notifier not resolved").And.Contain($"{lic}:2");
        error.Exception.Should().BeNull("yalnız tür adı yazılır, istisna nesnesi geçirilmez");
        push.Sent.Should().BeEmpty();

        await sink.FlushAsync(CancellationToken.None);

        log.Errors.Should().ContainSingle("sayım düştü, ikinci flush sessiz");
    }
}
