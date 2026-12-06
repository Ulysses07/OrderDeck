using System.Data.Common;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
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
/// Onaylı kimlik değişikliğinin gölge veri silmesi ile gölge eşleştirmenin eşzamanlı yazısı — GERÇEK SQL Server'da.
/// <see cref="PaymentMatch.UpdatedAt"/> eşzamanlılık jetonudur: yüklenen eşleşmenin DELETE'i <c>WHERE UpdatedAt = özgün</c>
/// taşır. Yüklemeden sonra eşleştirici, tarama, bağdaştırma ya da admin satıra yazarsa DELETE 0 satır etkiler ve kimlik
/// yazımıyla birlikte bütün silme geri alınır. Servis eşleşmelerin jetonunu tazeleyip bir kez yeniden siler; ikinci
/// çakışma admin'e gösterilebilir <see cref="ObifinValidationException"/> olur. InMemory'de SaveChanges işlem değildir
/// (çakışmadan önceki silmeler kalır); geri almanın kendisi burada gerçek. Testcontainers kullanır; CI ubuntu işinde koşar.
/// <para>Karar kilidi (S3a planı Görev 13, Karar 2; tasarım §13): kimlik değişimi açık işlemde lisansın banka karar kilidini özel
/// alır, değerlendirme aynı kaynağı paylaşımlı alarak yazar. Uçuştaki değerlendirme ya da "Evet" (S3b planı Görev 17: banka satırı)
/// commit etmeden sıfırlama başlamaz, commit'ten sonra ret denetimi kararı ya da banka satırını görür ve reddeder; sıfırlama kilidi
/// tutarken gelen değerlendirme onun commit'ini bekler ve silinen harekete yazmaz. Prod'da RCSI açık, düz okuma uçuştaki kararı
/// görmez; RCSI kapalı veritabanında okuma satır kilidinde bekler ve ilk test boşuna geçerdi: önkoşul RCSI'ya dayanan üç testin
/// başında sınanır. Kilit süresinde alınamazsa yönetici <see cref="ObifinConnectionService.ConcurrentMatchWriteMessage"/> görür:
/// süre üretim sabitidir (<see cref="ObifinConnectionService.ResetLockTimeout"/>), o test bu kadar sürer ve RCSI'ya dayanmaz.
/// Bekleme <see cref="BlockedRequestProbe"/> ile, uçuştaki "Evet" testinde uygulama kilidine özgü <see cref="AppLockWaiterProbe"/>
/// ile görülür, sabit süre yok; sonuç önce, bekleme en sonda iddia edilir. Jeton testlerinin karşı yazıları kilit almaz (düz EF):
/// özel kilitte beklemezler.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ObifinConnectionServiceConcurrencyTests : IAsyncLifetime
{
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    // Bekleyen isteğin ya da bekletilen kaydın görülmesi için üst sınır: bu sürede ne bekleyen ne biten iş testi düşürür.
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    /// <summary>Değerlendirmenin banka ayarı: geçerli anahtar (32 bayttan uzun, üretilir); yoksa hiçbir lisans <c>enabled</c> olmaz.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    public ObifinConnectionServiceConcurrencyTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewDb(interceptor: null);
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Eşleşme silen ilk <paramref name="times"/> SaveChanges'ten hemen önce öteki bağlamın yazısını koşturur:
    /// servisin yüklediği satır kaydetmeden önce değişmiş olur.</summary>
    private sealed class BeforeMatchDelete(Func<Task> interleave, int times = 1) : SaveChangesInterceptor
    {
        public int Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fired < times && eventData.Context!.ChangeTracker.Entries<PaymentMatch>().Any(e => e.State == EntityState.Deleted))
            {
                Fired++;
                await interleave();
            }
            return result;
        }
    }

    private sealed record Seeded(Guid LicenseId, string UserCode, Guid TransactionId, Guid MatchId);

    [Fact]
    public async Task Eszamanli_eslestirme_yazisiyla_carpisan_onayli_sifirlama_tazeleyip_yine_siler()
    {
        // Admin kimlik değişikliğini onayladı; servis gölge satırları yükledikten sonra eşleştirici bir öneriyi yeniden
        // hesaplar (jeton ilerler). Sıfırlama 500 ile geri alınmaz: jeton tazelenir, satır yine silinir, kimlik yazılır.
        var s = await SeedAsync();
        var recompute = new BeforeMatchDelete(() => RecomputeConcurrentlyAsync(s));
        await using var db = NewDb(recompute);
        var newUserCode = $"api-{Guid.NewGuid():N}@x";

        var result = await Svc(db).UpsertWithResultAsync(s.LicenseId, "", newUserCode, password: null, apiKey: null,
            CancellationToken.None, allowShadowReset: true);

        result.ShadowDataReset.Should().BeTrue();
        recompute.Fired.Should().Be(1, "yeniden deneme eşzamanlı yazıyla bir kez daha karşılaşmadı");
        await using var verify = NewDb(interceptor: null);
        (await verify.PaymentMatches.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0,
            "tazelenen satır da silinir");
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.LicenseId == s.LicenseId)).Should().Be(0);
        (await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId)).UserCode
            .Should().Be(newUserCode);
        // KVKK Ö-13: imha kaydı yeniden denenen kayıtla birlikte yazılır, bir kez.
        (await verify.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == s.LicenseId)
                .Select(r => new { r.Target, r.RowCount, r.Trigger }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new { Target = "PaymentMatches", RowCount = 1, Trigger = DataDestruction.Triggers.CredentialChange },
                new { Target = "BankTransactions", RowCount = 1, Trigger = DataDestruction.Triggers.CredentialChange },
            });
    }

    [Fact]
    public async Task Arada_baskasinin_sildigi_eslesme_imha_kaydinda_sayilmaz()
    {
        // Servis eşleşmeyi yükledikten sonra başka bir yazı (saklama işi, temizlik komutu) onu siler: DELETE 0 satır etkiler,
        // jeton tazelemesi satırı izleyiciden ayırır, sıfırlama yine yazılır. O satırı bu işlem silmedi: kayda girmez.
        var s = await SeedAsync();
        var delete = new BeforeMatchDelete(() => DeleteMatchConcurrentlyAsync(s));
        await using var db = NewDb(delete);

        var result = await Svc(db).UpsertWithResultAsync(s.LicenseId, "", $"api-{Guid.NewGuid():N}@x", password: null,
            apiKey: null, CancellationToken.None, allowShadowReset: true);

        result.ShadowDataReset.Should().BeTrue();
        delete.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.LicenseId == s.LicenseId)).Should().Be(0);
        (await verify.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == s.LicenseId)
                .Select(r => new { r.Target, r.RowCount }).ToListAsync())
            .Should().BeEquivalentTo(new[] { new { Target = "BankTransactions", RowCount = 1 } });
    }

    [Fact]
    public async Task Yeniden_denemede_ikinci_kez_carpisirsa_admin_mesaji_verir_hicbir_sey_yazilmaz()
    {
        var s = await SeedAsync();
        var recompute = new BeforeMatchDelete(() => RecomputeConcurrentlyAsync(s), times: 2);
        await using var db = NewDb(recompute);

        var act = () => Svc(db).UpsertWithResultAsync(s.LicenseId, "", $"api-{Guid.NewGuid():N}@x", password: null,
            apiKey: null, CancellationToken.None, allowShadowReset: true);

        await act.Should().ThrowAsync<ObifinValidationException>()
            .WithMessage(ObifinConnectionService.ConcurrentMatchWriteMessage);
        recompute.Fired.Should().Be(2, "yalnız bir kez yeniden denenir");
        db.ChangeTracker.HasChanges().Should().BeFalse("düşen sıfırlama kapsamın sonraki bir kaydında tamamlanmaz");
        await using var verify = NewDb(interceptor: null);
        (await verify.PaymentMatches.AsNoTracking().CountAsync(m => m.Id == s.MatchId)).Should().Be(1, "silme geri alındı");
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.Id == s.TransactionId)).Should().Be(1);
        (await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId)).UserCode
            .Should().Be(s.UserCode, "kimlik yazımı silmeyle aynı işlemdeydi");
        (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.LicenseId == s.LicenseId))
            .Should().Be(0, "imha kaydı geri alınan silmeyle aynı işlemdeydi");
    }

    // ---- Sıfırlama reddi (S2b; tasarım §13): yeniden deneme banka kararını kayıttan önce bir kez daha sorar ----

    [Fact]
    public async Task Silmeden_once_karar_yazilirsa_sifirlama_reddedilir_hicbir_sey_silinmez()
    {
        // Ret denetimi bir anlık görüntüdür: servis satırları yükledikten sonra satıra karar yazılır (S3a'nın değerlendirmesi, S3b'nin
        // "Evet"i), DELETE jetona takılır. Yeniden deneme kararı yeniden sorar ve reddeder: karar silinmez, kimlik yazılmaz, imha kaydı
        // geri alınır. Sorulmasaydı jeton tazelenir, karar kimlik değişimiyle silinirdi.
        var s = await SeedAsync();
        var decide = new BeforeMatchDelete(() => DecideConcurrentlyAsync(s));
        await using var db = NewDb(decide);

        var act = () => Svc(db).UpsertWithResultAsync(s.LicenseId, "", $"api-{Guid.NewGuid():N}@x", password: null, apiKey: null,
            CancellationToken.None, allowShadowReset: true);

        (await act.Should().ThrowAsync<ShadowResetRefusedException>()).Which.Message
            .Should().Be(ObifinConnectionService.ShadowResetRefusedMessage);
        decide.Fired.Should().Be(1);
        db.ChangeTracker.HasChanges().Should().BeFalse("düşen sıfırlama kapsamın sonraki bir kaydında tamamlanmaz");
        await using var verify = NewDb(interceptor: null);
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId)).Decision
            .Should().Be(PaymentMatchDecision.Approved, "karar silinmedi");
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.Id == s.TransactionId)).Should().Be(1);
        (await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId)).UserCode
            .Should().Be(s.UserCode, "kimlik yazılmadı");
        (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.LicenseId == s.LicenseId)).Should().Be(0);
    }

    [Fact]
    public async Task Silmeden_once_banka_odemesi_ve_karar_yazilirsa_reddedilir()
    {
        // Banka onayı ödemesini yazar ve satıra insan kararını (dekont bağı, müşteri, karar anı) yazar: DELETE jetona takılır, yeniden
        // deneme banka ödemesini görür ve reddeder. Satırın Decision'ı burada None kalır: ret yalnız ödemeden gelir (karar sütununu
        // öbür test sınar).
        var s = await SeedAsync();
        var paymentId = Guid.NewGuid();
        var approve = new BeforeMatchDelete(() => ApproveFromBankConcurrentlyAsync(s, paymentId));
        await using var db = NewDb(approve);

        var act = () => Svc(db).UpsertWithResultAsync(s.LicenseId, "", $"api-{Guid.NewGuid():N}@x", password: null, apiKey: null,
            CancellationToken.None, allowShadowReset: true);

        (await act.Should().ThrowAsync<ShadowResetRefusedException>()).Which.Message
            .Should().Be(ObifinConnectionService.ShadowResetRefusedMessage);
        approve.Fired.Should().Be(1);
        db.ChangeTracker.HasChanges().Should().BeFalse();
        await using var verify = NewDb(interceptor: null);
        var match = await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId);
        (match.PaymentId, match.Decision).Should().Be(((Guid?)paymentId, PaymentMatchDecision.None), "satır silinmedi");
        (await verify.Payments.AsNoTracking().CountAsync(p => p.Id == paymentId && p.Source == PaymentSource.Bank)).Should().Be(1);
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.Id == s.TransactionId)).Should().Be(1);
        (await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId)).UserCode
            .Should().Be(s.UserCode, "kimlik yazılmadı");
        (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.LicenseId == s.LicenseId)).Should().Be(0);
    }

    // ---- Karar kilidi (S3a planı Görev 13, Karar 2; tasarım §13): kimlik değişimi açık işlemde karar kilidini özel alır ----

    [Fact]
    public async Task Ucustaki_degerlendirme_bitmeden_sifirlama_baslamaz_kararla_reddedilir()
    {
        // Değerlendirme (açık işlem, paylaşımlı karar kilidi) yeni satırı ve olayı kaydetti, commit'ten önce bekletiliyor: RCSI'da düz
        // okuma onu görmez. Sıfırlama özel kilitte bekler; commit'ten sonra ret denetimi kararı görür ve reddeder. Kilitsiz sıfırlama
        // kararı görmeden hareketi yükler, silmesinin kaskadı satırın kilidinde bekler ve commit'ten sonra kararı jetonsuz silerdi.
        await RcsiShouldBeOnAsync();
        var s = await SeedQuestionAsync();
        var hold = new HoldBeforeCommit();
        var evaluation = Task.Run(async () =>
        {
            await using var evaluator = NewDb(hold);
            return await BankServiceGraph.Build(evaluator, _bank).Decisions
                .EvaluateAsync(s.Transaction, BankDecisionSurface.Sink, CancellationToken.None);
        });
        await using var resetDb = NewDb(interceptor: null);
        Task<ObifinUpsertResult> reset;
        bool waited;
        try
        {
            // Değerlendirme kaydetti ve commit'ten önce bekliyor; düştüyse istisnası burada görünür.
            if (await Task.WhenAny(hold.Held, evaluation).WaitAsync(WaitLimit) == evaluation) await evaluation;
            var session = await hold.Held.WaitAsync(WaitLimit);
            reset = Task.Run(() => Svc(resetDb).UpsertWithResultAsync(s.LicenseId, "", $"api-{Guid.NewGuid():N}@x",
                password: null, apiKey: null, CancellationToken.None, allowShadowReset: true));
            waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, session, reset, WaitLimit);
        }
        finally
        {
            hold.Release();
        }
        var outcome = await evaluation.WaitAsync(WaitLimit);

        outcome.Should().Be(BankEvaluationOutcome.Unmatched, "değerlendirme kararını commit etti");
        var act = () => reset.WaitAsync(WaitLimit);
        (await act.Should().ThrowAsync<ShadowResetRefusedException>()).Which.Message
            .Should().Be(ObifinConnectionService.ShadowResetRefusedMessage);
        resetDb.ChangeTracker.HasChanges().Should().BeFalse("reddedilen sıfırlama kapsamın sonraki bir kaydında tamamlanmaz");
        await using var verify = NewDb(interceptor: null);
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.Id == s.Transaction.Id)).Should().Be(1, "hareket silinmedi");
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == s.Transaction.Id)).Decision
            .Should().Be(PaymentMatchDecision.Unmatched, "karar silinmedi");
        (await verify.BankDecisionEvents.AsNoTracking().Where(e => e.LicenseId == s.LicenseId).ToListAsync())
            .Should().ContainSingle().Which.Should().BeEquivalentTo(
                new { TxId = (Guid?)s.Transaction.Id, Action = BankDecisionActions.Evaluated }, "olay yerinde");
        (await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId)).UserCode
            .Should().Be(s.UserCode, "kimlik yazılmadı");
        (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.LicenseId == s.LicenseId))
            .Should().Be(0, "imha kaydı yok");
        waited.Should().BeTrue("sıfırlama uçuştaki değerlendirmenin işleminde bekledi");
    }

    [Fact]
    public async Task Golge_sifirlamasi_ucustaki_Evet_bitmeden_baslamaz_reddedilir()
    {
        // S3b planı Görev 17 (tasarım §13, §2.3; S3a Karar 2): "Evet" (açık işlem, paylaşımlı karar kilidi) banka satırını
        // (Source = Bank), kararı ve olayı kaydetti, commit'ten önce bekletiliyor: RCSI'da düz okuma onu görmez. Sıfırlamanın özel kilit
        // isteği uygulama kilidinde bekler (AppLockWaiterProbe): uçuştaki "Evet" bitmeden başlamaz. Commit'ten sonra ret denetimi banka
        // satırını ve kararı görür, reddeder: ödeme, karar ve hareket kalır, kimlik yazılmaz. Ret tek başına banka satırına bağlanamaz:
        // "Evet" karar katmanındaki satıra verilir (None satırda stale), o satır ret denetiminin öbür ölçütüdür ve Evet'ten önce de
        // reddettirir. Testin kilide özgü iddiası beklemedir; kilitsiz sıfırlama beklemeden koşardı (bekleme iddiası düşer).
        await RcsiShouldBeOnAsync();
        var s = await SeedAwaitingAsync();
        var hold = new HoldBeforeCommit();
        var confirm = Task.Run(async () =>
        {
            await using var confirming = NewDb(hold);
            return await BankServiceGraph.Build(confirming, _bank).Decisions.ConfirmAsync(s.LicenseId, s.Transaction.Id,
                new BankConfirmInput(s.Customer, Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: null, ReceiptStatus: null,
                    Requests: []),
                new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), s.OwnerId, DataDestruction.AdminActor,
                CancellationToken.None);
        });
        await using var resetDb = NewDb(interceptor: null);
        Task<ObifinUpsertResult>? reset = null;
        bool waited;
        try
        {
            // "Evet" kaydetti ve commit'ten önce bekliyor; düştüyse istisnası burada görünür.
            if (await Task.WhenAny(hold.Held, confirm).WaitAsync(WaitLimit) == confirm) await confirm;
            await hold.Held.WaitAsync(WaitLimit);
            reset = Task.Run(() => Svc(resetDb).UpsertWithResultAsync(s.LicenseId, "", $"api-{Guid.NewGuid():N}@x",
                password: null, apiKey: null, CancellationToken.None, allowShadowReset: true));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        var reply = await confirm.WaitAsync(WaitLimit);

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "Evet kararını commit etti");
        var act = () => reset!.WaitAsync(WaitLimit);
        (await act.Should().ThrowAsync<ShadowResetRefusedException>()).Which.Message
            .Should().Be(ObifinConnectionService.ShadowResetRefusedMessage);
        resetDb.ChangeTracker.HasChanges().Should().BeFalse("reddedilen sıfırlama kapsamın sonraki bir kaydında tamamlanmaz");
        await using var verify = NewDb(interceptor: null);
        (await verify.Payments.AsNoTracking().SingleAsync(p => p.BankTransactionId == s.Transaction.Id)).Should().BeEquivalentTo(
            new { Source = PaymentSource.Bank, Status = PaymentStatus.Approved }, "banka satırı silinmedi");
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == s.Transaction.Id)).Decision
            .Should().Be(PaymentMatchDecision.Approved, "karar silinmedi");
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.Id == s.Transaction.Id)).Should().Be(1, "hareket silinmedi");
        (await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId)).UserCode
            .Should().Be(s.UserCode, "kimlik yazılmadı");
        (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.LicenseId == s.LicenseId))
            .Should().Be(0, "imha kaydı yok");
        waited.Should().BeTrue("sıfırlamanın özel kilit isteği uçuştaki Evet'in paylaşımlı kilidinde bekledi");
    }

    [Fact]
    public async Task Sifirlama_kilidi_tutarken_gelen_degerlendirme_silinen_harekete_yazmaz()
    {
        // Sıfırlama gölge silmesini kaydetmeden hemen önce değerlendirme başlar: hareketi taze okur (henüz yerinde), karar kilidini
        // paylaşımlı almak ister ve sıfırlamanın özel kilidinde bekler. Sıfırlamanın commit'inden sonra kaydı 547'yle düşer (hareket
        // silindi), yeniden deneme hareketi bulamaz: Missing, satır ve olay yok. Kilitsiz sıfırlamada değerlendirme beklemeden yazar,
        // kaskad yeni satırı jetonsuz siler, olay yetim kalırdı.
        await RcsiShouldBeOnAsync();
        var s = await SeedQuestionAsync();
        Task<BankEvaluationOutcome>? evaluation = null;
        var waited = false;
        var race = new RaceSaveHook();
        race.Once(async saving =>
        {
            saving.ChangeTracker.Entries<BankTransaction>().Should().Contain(
                e => e.State == EntityState.Deleted && e.Entity.Id == s.Transaction.Id,
                "kanca sıfırlamanın gölge silmesini yazan kayıtta tetiklenmeli");
            evaluation = Task.Run(async () =>
            {
                await using var evaluator = NewDb(interceptor: null);
                return await BankServiceGraph.Build(evaluator, _bank).Decisions
                    .EvaluateAsync(s.Transaction, BankDecisionSurface.Sweep, CancellationToken.None);
            });
            // Değerlendirmenin bitmesi beklenmez (kilit sıfırlamada; beklemek kilitlenme olurdu): onun sıfırlamanın oturumunda beklediği
            // ya da bittiği görülür, kanca döner. Açık işlemi olmayan (kilitsiz) sıfırlama hiçbir kilit tutmaz ve oturumu yoktur:
            // değerlendirme onu beklemeden biter, kanca bitmesini bekler.
            if (saving.Database.CurrentTransaction is null)
                await evaluation.WaitAsync(WaitLimit);
            else
                waited = await BlockedRequestProbe.WaitsOnAsync(_connStr,
                    ((SqlConnection)saving.Database.GetDbConnection()).ServerProcessId, evaluation, WaitLimit);
        });
        await using var resetDb = NewDb(race);

        var result = await Svc(resetDb).UpsertWithResultAsync(s.LicenseId, "", $"api-{Guid.NewGuid():N}@x", password: null,
            apiKey: null, CancellationToken.None, allowShadowReset: true);
        evaluation.Should().NotBeNull("kanca tetiklendi");
        var outcome = await evaluation!.WaitAsync(WaitLimit);

        result.ShadowDataReset.Should().BeTrue("sıfırlama yazıldı");
        await using var verify = NewDb(interceptor: null);
        (outcome,
                await verify.PaymentMatches.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId),
                await verify.BankDecisionEvents.AsNoTracking().CountAsync(e => e.LicenseId == s.LicenseId))
            .Should().Be((BankEvaluationOutcome.Missing, 0, 0),
                "değerlendirme silinen harekete yazmadı: satır doğmadı, olay yetim kalmadı");
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.LicenseId == s.LicenseId)).Should().Be(0,
            "sıfırlama hareketi sildi");
        waited.Should().BeTrue("değerlendirme sıfırlamanın özel karar kilidinde bekledi");
    }

    [Fact]
    public async Task Karar_kilidi_suresinde_alinamazsa_admin_mesaji_verir_hicbir_sey_yazilmaz()
    {
        // (koruma) Uçuştaki bir karar yazımının işlemi ResetLockTimeout içinde bitmez (burada test sonuna dek açık): sıfırlama özel
        // kilidi alamaz, yönetici sayfası 500 yerine ConcurrentMatchWriteMessage gösterir (Karar 2). Kilit her değişiklikten önce
        // alınır: hiçbir şey silinmez, kimlik yazılmaz, düşen sıfırlama izleyicide kalmaz. Süre üretim sabitidir, test o kadar
        // sürer; testi kısaltmak için sabit değiştirilmez.
        var s = await SeedAsync();
        await using var decision = NewDb(interceptor: null);
        await using var inFlight = await decision.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireSharedAsync(decision, s.LicenseId, CancellationToken.None);
        await using var resetDb = NewDb(interceptor: null);

        var reset = Task.Run(() => Svc(resetDb).UpsertWithResultAsync(s.LicenseId, "", $"api-{Guid.NewGuid():N}@x",
            password: null, apiKey: null, CancellationToken.None, allowShadowReset: true));
        var waited = await BlockedRequestProbe.WaitsOnAsync(_connStr,
            ((SqlConnection)decision.Database.GetDbConnection()).ServerProcessId, reset, WaitLimit);

        var act = () => reset.WaitAsync(ObifinConnectionService.ResetLockTimeout + WaitLimit);
        await act.Should().ThrowAsync<ObifinValidationException>()
            .WithMessage(ObifinConnectionService.ConcurrentMatchWriteMessage);
        resetDb.ChangeTracker.HasChanges().Should().BeFalse("düşen sıfırlama kapsamın sonraki bir kaydında tamamlanmaz");
        await using var verify = NewDb(interceptor: null);
        (await verify.PaymentMatches.AsNoTracking().CountAsync(m => m.Id == s.MatchId)).Should().Be(1, "hiçbir şey silinmedi");
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.Id == s.TransactionId)).Should().Be(1);
        (await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId)).UserCode
            .Should().Be(s.UserCode, "kimlik yazılmadı");
        (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.LicenseId == s.LicenseId)).Should().Be(0);
        waited.Should().BeTrue("sıfırlama uçuştaki karar yazımının kilidinde bekledi");
    }

    /// <summary>Karar katmanına giriş gibi (S3a'nın değerlendirmesi, S3b'nin "Evet"i): satıra ayrı bir bağlamda karar yazar, jetonu
    /// ilerletir.</summary>
    private async Task DecideConcurrentlyAsync(Seeded s)
    {
        await using var other = NewDb(interceptor: null);
        var m = await other.PaymentMatches.SingleAsync(x => x.Id == s.MatchId);
        m.Decision = PaymentMatchDecision.Approved;
        m.DecisionRevision++;
        m.UpdatedAt = DateTimeOffset.UtcNow;
        await other.SaveChangesAsync();
    }

    /// <summary>Banka onayı gibi (S3b, tasarım §2.3): ayrı bir bağlamda hareketin Source = Bank ödemesini yazar ve satıra insan kararını
    /// (ödeme bağı, müşteri, karar anı) yazar; satırın Decision'ına dokunmaz, jetonu ilerletir.</summary>
    private async Task ApproveFromBankConcurrentlyAsync(Seeded s, Guid paymentId)
    {
        await using var other = NewDb(interceptor: null);
        var tx = await other.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == s.TransactionId);
        var now = DateTimeOffset.UtcNow;
        other.Payments.Add(new Payment
        {
            Id = paymentId, LicenseId = s.LicenseId, Source = PaymentSource.Bank, PayerName = "", Amount = tx.Amount,
            PaidAt = tx.OccurredAt, ReferansNo = $"bank:{tx.Id:N}:1", BankTransactionId = tx.Id, Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.BankHuman, ApprovedAt = now, CreatedAt = now, UpdatedAt = now,
        });
        var m = await other.PaymentMatches.SingleAsync(x => x.Id == s.MatchId);
        m.PaymentId = paymentId;
        m.ActualWpfCustomerId = Guid.NewGuid();
        m.DecidedAt = now;
        m.Status = PaymentMatchStatus.ManualOnly;
        m.UpdatedAt = now;
        await other.SaveChangesAsync();
    }

    /// <summary>Saklama işi ya da temizlik komutu gibi: eşleşme satırını ayrı bir bağlamda siler.</summary>
    private async Task DeleteMatchConcurrentlyAsync(Seeded s)
    {
        await using var other = NewDb(interceptor: null);
        other.PaymentMatches.Remove(await other.PaymentMatches.SingleAsync(x => x.Id == s.MatchId));
        await other.SaveChangesAsync();
    }

    /// <summary>Eşleştiricinin yeniden hesabı gibi: satırın önerisini ayrı bir bağlamda yeniden yazar, jetonu ilerletir.</summary>
    private async Task RecomputeConcurrentlyAsync(Seeded s)
    {
        await using var other = NewDb(interceptor: null);
        var m = await other.PaymentMatches.SingleAsync(x => x.Id == s.MatchId);
        m.Evidence = $"ambiguous-name:{Random.Shared.Next(2, 9)}";
        m.UpdatedAt = DateTimeOffset.UtcNow;
        await other.SaveChangesAsync();
    }

    /// <summary>Müşteri, lisans, doğrulanmamış Obifin bağlantısı, bir gelen hareket ve onun önerisiz eşleşme satırı.
    /// Kimlik alanları üretilir.</summary>
    private async Task<Seeded> SeedAsync()
    {
        await using var db = NewDb(interceptor: null);
        var now = DateTimeOffset.UtcNow;
        var (licenseId, userCode) = await SeedLicenseAsync(db, now, questionsSince: null);
        var tx = Incoming(licenseId, now);
        var match = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Layer = PaymentMatchLayer.None,
            Evidence = "no-signal", Status = PaymentMatchStatus.NoProposal, CreatedAt = now, UpdatedAt = now,
        };
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(match);
        await db.SaveChangesAsync();
        return new Seeded(licenseId, userCode, tx.Id, match.Id);
    }

    private sealed record QuestionSeeded(Guid LicenseId, string UserCode, BankTransaction Transaction);

    /// <summary>Havale soruları açık lisans (bayrak ve <c>Since</c>; bağlantı eşleştirmeye açık, anahtar <see cref="_bank"/>'ta:
    /// değerlendirme karar yolunda yazar) ve eşleşme satırı olmayan gelen bir hareket: değerlendirme satırı yeni doğurur. Açıklamada
    /// sinyal, lisansta müşteri ve dekont yok: karar <c>Unmatched</c>. Kimlik alanları üretilir.</summary>
    private async Task<QuestionSeeded> SeedQuestionAsync()
    {
        await using var db = NewDb(interceptor: null);
        var now = DateTimeOffset.UtcNow;
        var (licenseId, userCode) = await SeedLicenseAsync(db, now, questionsSince: now.AddDays(-3));
        var tx = Incoming(licenseId, now);
        db.BankTransactions.Add(tx);
        await db.SaveChangesAsync();
        return new QuestionSeeded(licenseId, userCode, tx);
    }

    private sealed record AwaitingSeeded(Guid LicenseId, Guid OwnerId, string UserCode, BankTransaction Transaction, Guid Customer);

    /// <summary>Havale soruları açık lisans (<see cref="SeedQuestionAsync"/>'in lisansı), bir müşteri ve ona önerili soru: gelen hareket
    /// (özetsiz) ve satırı karar katmanında (<c>Awaiting</c>, revizyon 1). "Evet" ona banka satırı yazar. Kimlik alanları üretilir.</summary>
    private async Task<AwaitingSeeded> SeedAwaitingAsync()
    {
        await using var db = NewDb(interceptor: null);
        var now = DateTimeOffset.UtcNow;
        var (licenseId, userCode) = await SeedLicenseAsync(db, now, questionsSince: now.AddDays(-3));
        var ownerId = await db.Licenses.AsNoTracking().Where(l => l.Id == licenseId).Select(l => l.CustomerId).SingleAsync();
        var customer = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "youtube", Username = $"u{Guid.NewGuid():N}"[..16],
            UpdatedAt = now,
        };
        var tx = Incoming(licenseId, now);
        db.WpfCustomerProjections.Add(customer);
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = customer.Id, Layer = PaymentMatchLayer.NameAmount, Confidence = PaymentMatcher.NameConfidence,
            Evidence = "name:2", MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return new AwaitingSeeded(licenseId, ownerId, userCode, tx, customer.Id);
    }

    /// <summary>Müşteri, lisans ve doğrulanmamış Obifin bağlantısı (kaydedilir). <paramref name="questionsSince"/> verilirse lisansta
    /// havale soruları açık. Kimlik alanları üretilir.</summary>
    private static async Task<(Guid LicenseId, string UserCode)> SeedLicenseAsync(LicenseDbContext db, DateTimeOffset now,
        DateTimeOffset? questionsSince)
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"o-{Guid.NewGuid():N}@example.com", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, LicenseKey = $"obifin-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
            BankQuestionsEnabled = questionsSince is not null, BankQuestionsSince = questionsSince,
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);
        TestDataController.Add(db, customer.Id);   // KVKK K-3 kapısı: bilgisiz yayıncıda bağlantı kaydedilmez
        await db.SaveChangesAsync();

        var userCode = $"api-{Guid.NewGuid():N}@x";
        await Svc(db).UpsertAsync(license.Id, "", userCode, $"pw-{Guid.NewGuid():N}", $"k-{Guid.NewGuid():N}",
            CancellationToken.None);
        return (license.Id, userCode);
    }

    private static BankTransaction Incoming(Guid licenseId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 120m, Currency = "TL",
        OccurredAt = now.AddHours(-1), Description = "EFT GELEN", TransactionCode = "FT", FetchedAt = now,
    };

    /// <summary>Önkoşul: karar kilidi testleri satır sürümlü okumaya dayanır (prod'da RCSI açık); kapalı veritabanında düz okuma
    /// uçuştaki satırın kilidinde bekler ve ilk test boşuna geçerdi.</summary>
    private async Task RcsiShouldBeOnAsync()
        => (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");

    /// <summary>Değerlendirmenin işlemini commit'ten hemen önce bir kez bekletir: yeni satır ve olay kaydedilmiş, işlem (paylaşımlı karar
    /// kilidi ve satırın kilidi) açık. Bekletilen işlemin oturumu <see cref="Held"/>'dadır; test <see cref="Release"/> diyene dek
    /// commit edilmez.</summary>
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

    private static ObifinConnectionService Svc(LicenseDbContext db)
        => new(db, new NullObifinClient(), Protection,
            new BankHasher(Options.Create(new BankOptions { HashKey = $"k-{Guid.NewGuid():N}{Guid.NewGuid():N}" })),
            Options.Create(new ObifinOptions()), NullLogger<ObifinConnectionService>.Instance);

    private LicenseDbContext NewDb(IInterceptor? interceptor)
    {
        var opt = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptor is not null) opt.AddInterceptors(interceptor);
        return new LicenseDbContext(opt.Options);
    }
}
