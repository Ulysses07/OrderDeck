using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Claims;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Pages.Admin.Shoppers;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.ShopperPayments;
using OrderDeck.LicenseServer.Services.Shoppers;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Shoppers;

/// <summary>
/// KVKK silmesinin eşleşme kanıtı boşaltması ile gölge eşleştirmenin eşzamanlı yazısı — GERÇEK SQL Server'da.
/// <see cref="PaymentMatch.UpdatedAt"/> eşzamanlılık jetonudur: silme satırı okuduktan sonra gölge eşleştirme (çekimin
/// eşleştiricisi, telafi taraması, dekont bağdaştırması, admin kararı) ona yazarsa boşaltmanın UPDATE'i 0 satır etkiler ve
/// bütün silme geri alınır. Silme eşleşmeleri tazeleyip boşaltmayı bir kez yeniden uygular. InMemory'de SaveChanges işlem
/// değildir (çakışmadan önceki yazılar kalır, yeniden deneme onlara takılır); geri almanın kendisi burada gerçek.
/// Aynısı, <c>SalesSync:ScrubOrderTextOnPurge</c> açıkken sipariş metninin boşaltması için: <see cref="Order.SyncVersion"/>
/// jetonu eşzamanlı bir <c>orders/sync</c> güncellemesiyle çakışır (spec 2026-10-13 §9).
/// <para>Karar kilidi (S4 planı Görev 7, Karar 2): silme DB evresini açık işlemde, lisansların karar kilidini Id sırasıyla özel alarak
/// koşar. Uçuştaki karar yazımı (değerlendirme, "Evet", dekont onayı) biter ve silme onun satırını görür; silme tutarken başlayan
/// yazım silmenin commit'ini görür. Kilit beklenirken doğan dekontun dosyası kuyruğa girer (anahtar başına tek satır); ödeme ve olay
/// çakışması sınıfına göre bir kez yeniden denenir; kilitlenme kurbanı bir kez baştan denenir, ikincide ve kilit alınamazsa meşgul
/// iletisi. RCSI açık (prod gibi): önce sonuç, en sonda bekleme iddia edilir.</para>
/// Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ShopperPurgeServiceConcurrencyTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    public ShopperPurgeServiceConcurrencyTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewDb(interceptor: null);
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Eşleşme satırını değiştiren ilk <paramref name="times"/> SaveChanges'ten hemen önce öteki bağlamın yazısını
    /// koşturur: silmenin okuduğu satır kaydetmeden önce değişmiş olur.</summary>
    private sealed class BeforeMatchUpdate(Func<Task> interleave, int times = 1) : SaveChangesInterceptor
    {
        public int Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fired < times && eventData.Context!.ChangeTracker.Entries<PaymentMatch>().Any(e => e.State == EntityState.Modified))
            {
                Fired++;
                await interleave();
            }
            return result;
        }
    }

    private sealed record Seeded(Guid ShopperId, Guid LicenseId, Guid WpfCustomerId, Guid MatchId, string Marker);

    [Fact]
    public async Task Eszamanli_eslestirme_yazisiyla_carpisan_silme_tazeleyip_kaniti_yine_bosaltir()
    {
        // Silme satırı okuduktan sonra dekont onayı aynı satırı müşteriye bağlar (jeton ilerler). Silme 500 ile geri
        // alınmaz: satır tazelenir, bağdaştırmanın yazdığı karar korunur, kanıt yine boşaltılır, kişisel veri silinir.
        var s = await SeedAsync();
        var paymentId = Guid.NewGuid();
        var link = new BeforeMatchUpdate(() => LinkConcurrentlyAsync(s, paymentId));
        await using var db = NewDb(link);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        link.Fired.Should().Be(1, "yeniden deneme eşzamanlı yazıyla bir kez daha karşılaşmadı");
        await using var verify = NewDb(interceptor: null);
        var row = await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId);
        row.Evidence.Should().BeNull("tazelenen satırın kanıtı yine boşaltılır");
        row.PaymentId.Should().Be(paymentId, "eşzamanlı yazanın kararı ezilmez");
        row.Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman);
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("[Silindi]");
        (await verify.ShopperBroadcasterLinks.AsNoTracking().CountAsync(l => l.ShopperId == s.ShopperId)).Should().Be(0);
        (await verify.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == s.WpfCustomerId)).PurgedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Yeniden_denemede_ikinci_kez_carpisirsa_BusyMessage_hicbir_sey_yazilmaz()
    {
        // Kontrolcü kararı 33: yeniden denenen kaydın ikinci jeton çakışması ham DbUpdateConcurrencyException olarak çıkıyordu
        // (silme talepleri sayfası yalnız meşgul iletisini yakalar: 500). Artık meşgul iletisi; izleyici boş, hiçbir şey yazılmadı.
        var s = await SeedAsync();
        var link = new BeforeMatchUpdate(() => LinkConcurrentlyAsync(s, Guid.NewGuid()), times: 2);
        await using var db = NewDb(link);

        var act = () => Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        await act.Should().ThrowAsync<BankDecisionExclusiveBusyException>().WithMessage(BankDecisionExclusiveLock.BusyMessage);
        link.Fired.Should().Be(2, "yalnız bir kez yeniden denenir");
        db.ChangeTracker.Entries().Should().BeEmpty("düşen silme izleyicide iz bırakmaz");
        await using var verify = NewDb(interceptor: null);
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().NotBe("[Silindi]",
            "silme tek işlemdir, geri alındı");
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId)).Evidence.Should().Be(s.Marker);
        (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.SubjectId == s.ShopperId)).Should().Be(0);
    }

    [Fact]
    public async Task Ikinci_jeton_cakismasinda_sayfa_BusyMessage_gosterir_talep_acik_kalir()
    {
        // Kontrolcü kararı 33, sayfa düzeyinde: silme talepleri sayfası talebi silmeyle aynı bağlamda izler, silme iki kez jetonda
        // düşer. Sayfa 500 vermez: meşgul iletisini bildirir, talep işlenmemiş kalır, denetim satırı yazılmaz, shopper silinmez.
        var s = await SeedAsync();
        var request = new ShopperDeletionRequest
        {
            Id = Guid.NewGuid(), ShopperId = s.ShopperId, PhoneAtRequest = TestPhone.NewE164(),
            RequestedAt = DateTimeOffset.UtcNow.AddDays(-1),
        };
        await using (var seed = NewDb(interceptor: null))
        {
            seed.ShopperDeletionRequests.Add(request);
            await seed.SaveChangesAsync();
        }
        var link = new BeforeMatchUpdate(() => LinkConcurrentlyAsync(s, Guid.NewGuid()), times: 2);
        var audit = new RecordingAudit();
        DeletionRequestsModel model;
        IActionResult page;
        await using (var db = NewDb(link))
        {
            model = PageOf(db, Service(db), audit, $"admin-{Guid.NewGuid():N}");
            page = await model.OnPostPurgeAsync(request.Id, handled: false, pageNumber: 1, CancellationToken.None);
        }

        page.Should().BeOfType<RedirectToPageResult>();
        link.Fired.Should().Be(2);
        model.TempData["Error"].Should().Be(BankDecisionExclusiveLock.BusyMessage);
        audit.Events.Should().BeEmpty("silme olmadı");
        await using var verify = NewDb(interceptor: null);
        var stored = await verify.ShopperDeletionRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id);
        (stored.HandledAt, stored.HandledBy).Should().Be(((DateTimeOffset?)null, (string?)null), "talep açık kalır");
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("Ornek Musteri");
    }

    [Fact]
    public async Task Eszamanli_silinen_hareketle_carpisan_silme_tazeleyip_kisisel_veriyi_yine_siler()
    {
        // KVKK silmesi kişiye bağlı hareketin metnini de boşaltır (K-7), yani hareket satırı da kaydedilir. Silme hareketi
        // okuduktan sonra hareket başka bir yoldan silinirse (saklama işi, hesap reddi, Kaldır ve sil; eşleşme FK kaskadıyla
        // gider) eşleşmenin ve hareketin UPDATE'i 0 satır etkiler. Silme 500 ile geri alınmaz: tazelenen satırlar ayrılır,
        // kişisel verinin geri kalanı yazılır.
        var s = await SeedAsync();
        var remove = new BeforeMatchUpdate(async () =>
        {
            await using var other = NewDb(interceptor: null);
            await other.BankTransactions.Where(t => t.LicenseId == s.LicenseId).ExecuteDeleteAsync();
        });
        await using var db = NewDb(remove);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        remove.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("[Silindi]");
        (await verify.PaymentMatches.AsNoTracking().AnyAsync(m => m.Id == s.MatchId)).Should().BeFalse();
        (await verify.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == s.WpfCustomerId)).PurgedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Eszamanli_silinen_iban_hafizasiyla_carpisan_silme_tazeleyip_tamamlanir()
    {
        // Hareketi silen yollar (saklama işi, hesap reddi, Kaldır ve sil) kişinin IBAN hafızasını da siler. Silme hafızayı
        // okuduktan sonra o satır başka yoldan silinirse DELETE 0 satır etkiler. Silme 500 ile geri alınmaz: tazelenen hafıza
        // ayrılır, kişisel verinin geri kalanı yazılır.
        var s = await SeedAsync();
        await SeedIbanMemoryAsync(s, NewIbanHash());
        var remove = new BeforeMatchUpdate(async () =>
        {
            await using var other = NewDb(interceptor: null);
            await other.CustomerIbanMemories.Where(m => m.LicenseId == s.LicenseId).ExecuteDeleteAsync();
        });
        await using var db = NewDb(remove);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        remove.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("[Silindi]");
        (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0);
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId)).Evidence.Should().BeNull();
    }

    [Fact]
    public async Task Eszamanli_baglama_silinen_kisiye_iban_ogretirse_o_bag_ve_ozetinden_gelen_hareketin_metni_de_silinir()
    {
        // Silme satırı okuduktan sonra dekont onayı (ya da elle eşleme) satırı silinen kişiye bağlar ve havalenin IBAN'ını öğretir
        // (LearnIbanAsync). Yeniden deneme tazelenen satırın kimliğini boşaltır; öğrenilen bağ da silinmeli, yoksa IBAN ile kişi
        // arasındaki bağ KVKK silmesinden sonra kalırdı. Bağın özetinden gelen öteki hareketin metni de silinir (3b kuralı) ve
        // ikisi de imha kaydına girer.
        var s = await SeedAsync();
        var hash = NewIbanHash();
        var sameIbanTxId = await SeedIncomingAsync(s, hash);
        var paymentId = Guid.NewGuid();
        var link = new BeforeMatchUpdate(async () =>
        {
            await LinkConcurrentlyAsync(s, paymentId);
            await SeedIbanMemoryAsync(s, hash);
        });
        await using var db = NewDb(link);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        link.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.WpfCustomerId == s.WpfCustomerId)).Should().Be(0,
            "eşzamanlı yazanın öğrettiği bağ da silinen kişinindir");
        var row = await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId);
        row.ActualWpfCustomerId.Should().BeNull("tazelenen satırda silinen kişinin kimliği boşaltılır");
        row.PaymentId.Should().Be(paymentId, "eşzamanlı yazanın dekont bağı ezilmez");
        var sameIbanTx = await verify.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == sameIbanTxId);
        (sameIbanTx.Description, sameIbanTx.CounterpartyName).Should().Be(((string?)null, (string?)null));
        sameIbanTx.CounterpartyIbanHash.Should().Be(hash, "tanıma kodu kalır (plan karar 6)");
        var records = await verify.DataDestructionRecords.AsNoTracking().Where(r => r.SubjectId == s.ShopperId).ToListAsync();
        records.Where(r => r.Target == "CustomerIbanMemories").Sum(r => r.RowCount).Should().Be(1);
        records.Where(r => r.Target == "BankTransactions.Description+CounterpartyName+RawJson").Sum(r => r.RowCount)
            .Should().Be(2, "eşleşmenin hareketi ve aynı IBAN'dan gelen öteki hareket");
        result!.BankTransactionsScrubbed.Should().Be(2);
    }

    [Fact]
    public async Task Eszamanli_ogretilen_bagin_ozetinden_turetilen_IBAN_onerisi_de_bosalir()
    {
        // Geç bağ yolunun eşi (S2b planı Karar 7; sahip kararı 27.11.2026): silme satırı okuduktan sonra dekont onayı satırı
        // silinen kişiye bağlar, havalenin IBAN'ını öğretir; aynı özetten gelen öteki havalenin yeniden değerlendirmesi o bağla
        // kişinin öbür satırına IBAN destekli öneri yazar. Yeniden deneme geç bağı siler; ondan türeyen öneri de boşalır, imha
        // kaydı ilk okumanınkinden ayrı satırdır.
        var s = await SeedAsync();
        var hash = NewIbanHash();
        var sameIbanTxId = await SeedIncomingAsync(s, hash);
        var siblingRowId = Guid.NewGuid();
        var link = new BeforeMatchUpdate(async () =>
        {
            await LinkConcurrentlyAsync(s, Guid.NewGuid());
            await SeedIbanMemoryAsync(s, hash);
            await using var other = NewDb(interceptor: null);
            var at = DateTimeOffset.UtcNow;
            other.PaymentMatches.Add(new PaymentMatch
            {
                Id = siblingRowId, LicenseId = s.LicenseId, BankTransactionId = sameIbanTxId, ProposedWpfCustomerId = Guid.NewGuid(),
                Layer = PaymentMatchLayer.UsernameInDescription, Confidence = PaymentMatcher.BothConfidence, SupportedByIbanMemory = true,
                Evidence = $"username={BankTextNormalizer.UsernameKey("baska_hesap77")};iban-memory{PaymentMatcher.ReevaluationEvidenceSuffix}",
                Status = PaymentMatchStatus.Proposed, MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = at, UpdatedAt = at,
            });
            await other.SaveChangesAsync();
        });
        await using var db = NewDb(link);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        link.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        var row = await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == siblingRowId);
        (row.Status, row.ProposedWpfCustomerId, row.Layer, row.Confidence, row.SupportedByIbanMemory, row.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false, (string?)null),
            "geç bağdan türeyen öneri de silinen kişinin bağıyla gider");
        row.MatcherVersion.Should().Be(PaymentMatcher.PersonLevelVersion);
        (await verify.DataDestructionRecords.AsNoTracking()
                .Where(r => r.SubjectId == s.ShopperId && r.Target == "PaymentMatches.WpfCustomerId+Evidence").Select(r => r.RowCount)
                .ToListAsync())
            .Should().BeEquivalentTo(new[] { 1, 1 }, "ilk okumanın satırı ve yeniden denemenin bulduğu ayrı satırlarda");
    }

    [Fact]
    public async Task Yalniz_IBAN_turevli_satirla_carpisan_silme_tazeleyip_tamamlanir()
    {
        // (i) durumunda kimlik kuralının satırı yok: çakışan tek eşleşme IBAN'dan türeyen öneri kuralının yazdığı satır. Silme satırı
        // okuduktan sonra yeniden değerlendirme aynı öneriyi yeniden yazar (jeton ilerler). Yeniden deneme o satırı da kapsar:
        // tazelenir, kural yeniden uygulanır, silme tamamlanır; imha kaydı ilk okumanınkidir.
        var s = await SeedSiblingBondAsync();
        var reeval = new BeforeMatchUpdate(async () =>
        {
            await using var other = NewDb(interceptor: null);
            var m = await other.PaymentMatches.SingleAsync(x => x.Id == s.RowId);
            m.Evidence += PaymentMatcher.ReevaluationEvidenceSuffix;
            m.UpdatedAt = DateTimeOffset.UtcNow;
            await other.SaveChangesAsync();
        });
        await using var db = NewDb(reeval);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        reeval.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        var row = await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.RowId);
        (row.Status, row.ProposedWpfCustomerId, row.Layer, row.Confidence, row.SupportedByIbanMemory, row.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false, (string?)null));
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("[Silindi]");
        (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0);
        (await verify.DataDestructionRecords.AsNoTracking()
                .Where(r => r.SubjectId == s.ShopperId && r.Target == BankSubjectScrub.LinkedMatchTarget).Select(r => r.RowCount)
                .ToListAsync())
            .Should().Equal([1]);
    }

    [Fact]
    public async Task Karar_katmanindaki_IBAN_turevli_satirla_carpisan_silme_oneriyi_bosaltir_revizyonu_bir_kez_artirir()
    {
        // Madde 11'in yeniden denemesi (S3a planı Karar 11): satır yayıncının önündeki soru (karar anı boş), önerisi silinen bağdan
        // türemiş. İlk deneme kuralı uygular (revizyon izleyicide artar); kaydından hemen önce ayrı bir bağlam satıra yazar (nedenler
        // değişir, jeton ilerler). Kayıt düşer, işlemle birlikte geri alınır. Yeniden deneme satırı tazeler, kuralı taze satıra
        // uygular: öneri gider, nedenler eşzamanlı yazanınkinden önerisiz alt kümeye iner, revizyon taze satırınkinden bir artar
        // (ilk denemenin artışı geri alındı, iki kez sayılmaz). Karar kalır, olay yazılmaz; imha kaydı ilk okumanınkidir.
        var s = await SeedSiblingBondAsync();
        await using (var seed = NewDb(interceptor: null))
        {
            var m = await seed.PaymentMatches.SingleAsync(x => x.Id == s.RowId);
            (m.Decision, m.DecisionRevision, m.AskReasons, m.DecidedVia) = (PaymentMatchDecision.Awaiting, 1,
                BankAskReasons.Format([BankAskReason.IbanNotConfirmed]), BankDecisionSurface.Sink);
            await seed.SaveChangesAsync();
        }
        var write = new BeforeMatchUpdate(async () =>
        {
            await using var other = NewDb(interceptor: null);
            var m = await other.PaymentMatches.SingleAsync(x => x.Id == s.RowId);
            m.AskReasons = BankAskReasons.Format([BankAskReason.IbanNotConfirmed, BankAskReason.TooOld]);
            m.UpdatedAt = DateTimeOffset.UtcNow;
            await other.SaveChangesAsync();
        });
        await using var db = NewDb(write);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        write.Fired.Should().Be(1, "yeniden deneme eşzamanlı yazıyla bir kez daha karşılaşmadı");
        await using var verify = NewDb(interceptor: null);
        var row = await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.RowId);
        (row.Decision, row.Status, row.ProposedWpfCustomerId, row.Layer, row.Confidence, row.SupportedByIbanMemory, row.Evidence)
            .Should().Be((PaymentMatchDecision.Awaiting, PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m,
                false, (string?)null), "soru kalır, silinen bağdan türeyen öneri gider");
        (row.AskReasons, row.DecisionRevision).Should().Be((BankAskReasons.Format([BankAskReason.TooOld]), 2),
            "kural taze satıra uygulandı: nedenler eşzamanlı yazanınkinden, revizyon bir kez arttı");
        (await verify.BankDecisionEvents.AsNoTracking().AnyAsync(e => e.LicenseId == s.LicenseId)).Should().BeFalse(
            "karar değişmedi: olay yazılmaz");
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("[Silindi]");
        (await verify.DataDestructionRecords.AsNoTracking()
                .Where(r => r.SubjectId == s.ShopperId && r.Target == BankSubjectScrub.LinkedMatchTarget).Select(r => r.RowCount)
                .ToListAsync())
            .Should().Equal([1]);
    }

    [Fact]
    public async Task Eszamanli_bag_IBAN_onerili_satiri_silinen_kisiye_baglarsa_yeniden_deneme_karari_ve_oneriyi_bosaltir()
    {
        // (i) durumunda silme satırları okuduktan sonra dekont bağdaştırması IBAN önerili satırı (T0) silinen kişinin TT satırına
        // bağlar; aynı anda telafi taraması aynı özetten gelen öteki havalenin bağdan önce hesaplanmış satırını (T1) IBAN destekli
        // öneriyle yeniden yazar. Yeniden deneme T0'a kimlik kuralını da uygular (kararın müşterisi gider; durum, karar anı ve
        // dekont bağı ölçüm için kalır; silinen bağdan türeyen öneri boşalır) ve ilk denemenin okuyup yazmadığı T1'i taze okur:
        // izleyicideki hâliyle okunsaydı IBAN izi görünmez, öneri kalırdı. T1'in kaydı yeniden denemenin ayrı satırıdır.
        var s = await SeedSiblingBondAsync();
        var t1 = await SeedUsernameRowFromHashAsync(s);
        var paymentId = Guid.NewGuid();
        var race = new BeforeMatchUpdate(async () =>
        {
            await using var other = NewDb(interceptor: null);
            var now = DateTimeOffset.UtcNow;
            var t0 = await other.PaymentMatches.SingleAsync(x => x.Id == s.RowId);
            (t0.PaymentId, t0.ActualWpfCustomerId, t0.DecidedAt, t0.IbanConfirmedAt, t0.Status, t0.UpdatedAt) =
                (paymentId, s.Tt, now, now, PaymentMatchStatus.ConfirmedByHuman, now);
            var row1 = await other.PaymentMatches.SingleAsync(x => x.Id == t1);
            (row1.SupportedByIbanMemory, row1.Confidence, row1.Evidence, row1.UpdatedAt) = (true, PaymentMatcher.BothConfidence,
                $"{row1.Evidence};iban-memory{PaymentMatcher.ReevaluationEvidenceSuffix}", now);
            await other.SaveChangesAsync();
        });
        await using var db = NewDb(race);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        race.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        var rows = await verify.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        var decided = rows[s.RowId];
        (decided.ActualWpfCustomerId, decided.IbanConfirmedAt, decided.ProposedWpfCustomerId, decided.SupportedByIbanMemory,
                decided.Evidence)
            .Should().Be(((Guid?)null, (DateTimeOffset?)null, (Guid?)null, false, (string?)null),
                "eşzamanlı kararın silinen müşterisi de silinen bağdan türeyen öneri de gider");
        (decided.Status, decided.Layer, decided.PaymentId).Should().Be(
            (PaymentMatchStatus.ConfirmedByHuman, PaymentMatchLayer.UsernameInDescription, (Guid?)paymentId),
            "eşzamanlı yazanın dekont bağı ve ölçüm sonucu kalır");
        decided.DecidedAt.Should().NotBeNull();
        (rows[t1].Status, rows[t1].ProposedWpfCustomerId, rows[t1].Layer, rows[t1].SupportedByIbanMemory, rows[t1].Evidence)
            .Should().Be((PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, false, (string?)null),
                "yeniden deneme eşzamanlı yazılmış IBAN önerisini taze okur");
        (await verify.DataDestructionRecords.AsNoTracking()
                .Where(r => r.SubjectId == s.ShopperId && r.Target == BankSubjectScrub.LinkedMatchTarget).Select(r => r.RowCount)
                .ToListAsync())
            .Should().BeEquivalentTo(new[] { 1, 1 }, "ilk okumanın satırı ve yeniden denemenin bulduğu ayrı satırlarda");
    }

    /// <summary>S2b planı Karar 7'nin (i) durumu: kişinin IG ve TT satırı aynı grupta, bağ TT'de, shopper'ın bağlantısı TT'de;
    /// özetten gelen havalenin satırı (<c>RowId</c>) IG'ye IBAN destekli v2 önerisi. Silmenin kimlik kuralı satırı bulmaz (ne
    /// bağlantının kimliğini ne TT'nin kullanıcı adını taşır), yalnız IBAN'dan türeyen öneri kuralı yazar.</summary>
    private sealed record SiblingBond(Guid ShopperId, Guid LicenseId, Guid Ig, Guid Tt, string Hash, Guid RowId);

    private const string SiblingUsername = "ornek_musteri34";

    private async Task<SiblingBond> SeedSiblingBondAsync()
    {
        await using var db = NewDb(interceptor: null);
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"p-{Guid.NewGuid():N}@example.com", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, LicenseKey = $"purge-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = "Ornek Musteri", Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        var group = $"G-{Guid.NewGuid():N}";
        var ig = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "instagram", Username = SiblingUsername, GroupId = group,
            UpdatedAt = now,
        };
        var tt = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok", Username = "baska_hesap77", GroupId = group,
            UpdatedAt = now,
        };
        var hash = NewIbanHash();
        var txId = Guid.NewGuid();
        var row = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BankTransactionId = txId, ProposedWpfCustomerId = ig.Id,
            Layer = PaymentMatchLayer.UsernameInDescription, Confidence = PaymentMatcher.BothConfidence, SupportedByIbanMemory = true,
            Evidence = $"username={BankTextNormalizer.UsernameKey(SiblingUsername)};iban-memory", Status = PaymentMatchStatus.Proposed,
            MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = now, UpdatedAt = now,
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);
        db.Shoppers.Add(shopper);
        db.WpfCustomerProjections.AddRange(ig, tt);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "tiktok", Username = tt.Username,
            WpfCustomerId = tt.Id, JoinedAt = now,
        });
        db.CustomerIbanMemories.Add(new CustomerIbanMemory
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = tt.Id, IbanHash = hash, IbanMasked = "TR12…345",
            LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = now.AddDays(-1),
        });
        db.BankTransactions.Add(IncomingFrom(license.Id, txId, hash));
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();
        return new SiblingBond(shopper.Id, license.Id, ig.Id, tt.Id, hash, row.Id);
    }

    /// <summary>Aynı özetten gelen öteki havale ve bağdan önce hesaplanmış satırı: IG'ye yalnız kullanıcı adıyla öneri, IBAN izi
    /// yok (silmenin IBAN kuralı ona yazmaz).</summary>
    private async Task<Guid> SeedUsernameRowFromHashAsync(SiblingBond s)
    {
        await using var db = NewDb(interceptor: null);
        var at = DateTimeOffset.UtcNow.AddDays(-2);
        var txId = Guid.NewGuid();
        var row = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = txId, ProposedWpfCustomerId = s.Ig,
            Layer = PaymentMatchLayer.UsernameInDescription, Confidence = PaymentMatcher.UsernameConfidence,
            Evidence = $"username={BankTextNormalizer.UsernameKey(SiblingUsername)}", Status = PaymentMatchStatus.Proposed,
            MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = at, UpdatedAt = at,
        };
        db.BankTransactions.Add(IncomingFrom(s.LicenseId, txId, s.Hash));
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static BankTransaction IncomingFrom(Guid licenseId, Guid txId, string hash) => new()
    {
        Id = txId, LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 120m, Currency = "TL",
        OccurredAt = DateTimeOffset.UtcNow.AddDays(-3), Description = $"HAVALE {SiblingUsername}", CounterpartyName = "Ad Soyad",
        CounterpartyIbanHash = hash, CounterpartyIbanMasked = "TR12…345", TransactionCode = "FT", FetchedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task Eszamanli_budanan_denetim_satiriyla_carpisan_silme_tazeleyip_tamamlanir()
    {
        // KVKK silmesi elle eşleme denetiminde kişinin kimliğini de boşaltır (Ö-14), yani denetim satırı da kaydedilir. Silme
        // satırı okuduktan sonra 24 aylık denetim budaması (audit-retention) onu silerse UPDATE 0 satır etkiler. Silme 500 ile
        // geri alınmaz: tazelenen satır ayrılır, kişisel verinin geri kalanı yazılır.
        var s = await SeedAsync();
        var auditId = await SeedManualMatchAuditAsync(s);
        var prune = new BeforeMatchUpdate(async () =>
        {
            await using var other = NewDb(interceptor: null);
            await other.AuditLogs.Where(a => a.Id == auditId).ExecuteDeleteAsync();
        });
        await using var db = NewDb(prune);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        prune.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("[Silindi]");
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId)).Evidence.Should().BeNull();
        (await verify.AuditLogs.AsNoTracking().AnyAsync(a => a.Id == auditId)).Should().BeFalse();
    }

    [Fact]
    public async Task Eszamanli_elle_esleme_silinen_kisiye_denetim_yazarsa_yeniden_deneme_onu_da_bosaltir()
    {
        // Silme satırı okuduktan sonra elle eşleme satırı silinen kişiye bağlar, sayfa da kararın ardından denetim satırını yazar.
        // Yeniden deneme tazelenen satırın kimliğini boşaltır; arada yazılmış denetim satırı da kişinin kimliğini taşımamalı.
        // İlk okumanın satırı ve sonradan bulunan satır ayrı kayıt satırlarıyla imha kaydına girer.
        var s = await SeedAsync();
        var earlyId = await SeedManualMatchAuditAsync(s);
        var lateId = Guid.Empty;
        var manual = new BeforeMatchUpdate(async () => lateId = await ManualMatchConcurrentlyAsync(s));
        await using var db = NewDb(manual);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        manual.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId)).ActualWpfCustomerId
            .Should().BeNull("tazelenen satırda silinen kişinin kimliği boşaltılır");
        var audits = await verify.AuditLogs.AsNoTracking().Where(a => a.Id == earlyId || a.Id == lateId)
            .ToDictionaryAsync(a => a.Id, a => a.Details);
        audits.Should().HaveCount(2);
        audits[earlyId].Should().BeNull();
        audits[lateId].Should().BeNull("eşzamanlı elle eşlemenin denetim satırı da silinen kişinindir");
        (await verify.DataDestructionRecords.AsNoTracking()
                .Where(r => r.SubjectId == s.ShopperId && r.Target == "AuditLogs.Details").Select(r => r.RowCount).ToListAsync())
            .Should().BeEquivalentTo(new[] { 1, 1 }, "ilk okuma ve yeniden denemenin bulduğu ayrı satırlarda");
    }

    /// <summary>Elle eşleme denetim satırı (Görev 16'dan sonraki biçim: sayfanın yazdığı ayrıntı) eşleşmenin hareketine; ayrı
    /// bağlamda yazılır.</summary>
    private async Task<Guid> SeedManualMatchAuditAsync(Seeded s)
    {
        await using var db = NewDb(interceptor: null);
        var txId = await db.PaymentMatches.Where(m => m.Id == s.MatchId).Select(m => m.BankTransactionId).SingleAsync();
        var row = new AuditLogEntry
        {
            Id = Guid.NewGuid(), EventType = AuditEvents.BankMatchManual, TargetType = AuditTargets.BankTransaction,
            TargetId = txId.ToString(), Details = $"{{\"wpfCustomerId\":\"{s.WpfCustomerId}\"}}", OccurredAt = DateTimeOffset.UtcNow,
            AdminId = Guid.NewGuid(), AdminUsername = "admin",
        };
        db.AuditLogs.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    /// <summary>Elle eşleme gibi: satırı ayrı bir bağlamda silinen kişiye bağlar (jeton ilerler), ardından sayfanın denetim
    /// satırını yazar.</summary>
    private async Task<Guid> ManualMatchConcurrentlyAsync(Seeded s)
    {
        await using (var other = NewDb(interceptor: null))
        {
            var m = await other.PaymentMatches.SingleAsync(x => x.Id == s.MatchId);
            m.ActualWpfCustomerId = s.WpfCustomerId;
            m.DecidedAt = DateTimeOffset.UtcNow;
            m.Status = PaymentMatchStatus.ConfirmedByHuman;
            m.UpdatedAt = DateTimeOffset.UtcNow;
            await other.SaveChangesAsync();
        }
        return await SeedManualMatchAuditAsync(s);
    }

    private static string NewIbanHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Silinen kişinin bu lisanstaki IBAN hafızası (öğrenilmiş bağ); ayrı bağlamda yazılır.</summary>
    private async Task SeedIbanMemoryAsync(Seeded s, string hash)
    {
        await using var db = NewDb(interceptor: null);
        db.CustomerIbanMemories.Add(new CustomerIbanMemory
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.WpfCustomerId, IbanHash = hash, IbanMasked = "TR12…345",
            LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Eşleşmesi olmayan, verilen IBAN özetinden gelen bir havale.</summary>
    private async Task<Guid> SeedIncomingAsync(Seeded s, string hash)
    {
        await using var db = NewDb(interceptor: null);
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 120m, Currency = "TL",
            OccurredAt = DateTimeOffset.UtcNow.AddDays(-3), Description = "HAVALE", CounterpartyName = "Ad Soyad",
            CounterpartyIbanHash = hash, CounterpartyIbanMasked = "TR12…345", TransactionCode = "FT", FetchedAt = DateTimeOffset.UtcNow,
        };
        db.BankTransactions.Add(tx);
        await db.SaveChangesAsync();
        return tx.Id;
    }

    /// <summary>Sipariş satırını değiştiren ilk SaveChanges'ten hemen önce öteki bağlamın yazısını koşturur.</summary>
    private sealed class BeforeOrderUpdate(Func<Task> interleave) : SaveChangesInterceptor
    {
        public int Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fired == 0 && eventData.Context!.ChangeTracker.Entries<Order>().Any(e => e.State == EntityState.Modified))
            {
                Fired++;
                await interleave();
            }
            return result;
        }
    }

    /// <summary>
    /// Ayar açıkken silme, okuduğu siparişe eşzamanlı bir <c>orders/sync</c> güncellemesi (birim + jeton) yazıldıktan
    /// sonra kaydederse jeton çakışır. Silme 500 ile geri alınmaz: satır tazelenir, eşzamanlı yazanın birimi korunur,
    /// metin yine boşaltılır ve silmenin geri kalanı yazılır.
    /// </summary>
    [Fact]
    public async Task Eszamanli_siparis_gonderimiyle_carpisan_metin_bosaltmasi_tazeleyip_yine_bosaltir()
    {
        var s = await SeedAsync();
        var orderId = Guid.NewGuid();
        await using (var seed = NewDb(interceptor: null))
        {
            seed.Orders.Add(new Order
            {
                Id = orderId, LicenseId = s.LicenseId, CustomerId = s.WpfCustomerId.ToString("N"),
                Platform = "instagram", Username = "ornek_m", DisplayName = "Takma ad", MessageText = "A1 alırım",
                Code = "A1", Price = 150m, AddedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await seed.SaveChangesAsync();
        }
        var cancelledAt = DateTimeOffset.UtcNow;
        var push = new BeforeOrderUpdate(async () =>
        {
            await using var other = NewDb(interceptor: null);
            var o = await other.Orders.SingleAsync(x => x.Id == orderId);
            o.CancelledAt = cancelledAt;
            o.SyncVersion++;
            await other.SaveChangesAsync();
        });
        await using var db = NewDb(push);

        var result = await Service(db, scrubOrderText: true).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        push.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        var row = await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
        row.DisplayName.Should().BeNull();
        row.MessageText.Should().BeEmpty();
        row.TextScrubbedAt.Should().NotBeNull();
        row.CancelledAt.Should().Be(cancelledAt, "eşzamanlı yazanın birimi ezilmez");
        row.SyncVersion.Should().Be(1);
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("[Silindi]");
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId)).Evidence.Should().BeNull();
    }

    /// <summary>
    /// Silme dekontun müşterisini (<see cref="Payment.WpfCustomerId"/>) boş okuduktan sonra bir yeniden yazım (geriye dönük
    /// eşleştirme ya da telefon doğrulaması, <c>ShopperCustomerResolver.RederivePaymentsAsync</c>) onu P'ye yazıp commit olursa
    /// silmenin kaydı onu yine boşaltır (S2b planı Karar 11). EF değişmeyen boş değeri UPDATE'e koymaz: okunan değer zaten boştu,
    /// P kalırdı. Rakip yazım silmenin kaydından hemen önce ayrı bağlamda koşar (<see cref="RaceSaveHook"/>).
    /// </summary>
    [Fact]
    public async Task Silmenin_okumasindan_sonra_yazilan_dekont_musterisi_de_bosalir()
    {
        var s = await SeedAsync();
        var paymentId = Guid.NewGuid();
        await using (var seed = NewDb(interceptor: null))
        {
            var at = DateTimeOffset.UtcNow.AddDays(-1);
            seed.Payments.Add(new Payment
            {
                Id = paymentId, LicenseId = s.LicenseId, ShopperId = s.ShopperId, PayerName = "Ornek Musteri",
                ReferansNo = $"r-{Guid.NewGuid():N}", Amount = 300m, PaidAt = at, CreatedAt = at, UpdatedAt = at,
            });
            await seed.SaveChangesAsync();
        }
        var hook = new RaceSaveHook();
        var written = false;
        hook.Once(async () =>
        {
            await using var other = NewDb(interceptor: null);
            (await other.Payments.Where(p => p.Id == paymentId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.WpfCustomerId, (Guid?)s.WpfCustomerId))).Should().Be(1);
            written = true;
        });
        await using var db = NewDb(hook);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        written.Should().BeTrue("kanca yazımı silmenin kaydından önce commit ettirmeli");
        await using var verify = NewDb(interceptor: null);
        (await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId)).WpfCustomerId
            .Should().BeNull("silme dekontun müşterisini her zaman yazar; okumasından sonra yazılan da boşalır");
    }

    /// <summary>
    /// Silme projeksiyonun kişisel alanlarını boş okuduktan sonra bir yazım (senkron itişi; yazım düzeltmesinin alan yazımı
    /// gibi) onları doldurup commit olursa silmenin kaydı onları yine boşaltır (bütün dal düzeltmesi W8A madde 1 a, w8
    /// incelemesi R2-1). EF değişmeyen boş değeri UPDATE'e koymaz: okunan değer zaten boştu, yazılan kalır ve "silindi"
    /// damgalı satırda kişisel veri dururdu. Boşaltılan sütunlar <see cref="WpfCustomerProjection.ScrubPersonal"/>'dan yansımayla
    /// bulunur (<see cref="ScrubbedColumns"/>): listeye eklenen alan bu testi de kapsar. Rakip yazım silmenin kaydından hemen
    /// önce ayrı bağlamda koşar (<see cref="RaceSaveHook"/>).
    /// </summary>
    [Fact]
    public async Task Silmenin_okumasindan_sonra_projeksiyona_yazilan_kisisel_alanlar_da_bosalir()
    {
        var s = await SeedAsync();
        var columns = ScrubbedColumns();
        columns.Keys.Should().Contain(nameof(WpfCustomerProjection.Phone), "ön koşul: telefon boşaltılan alanlardandır");
        await using (var before = NewDb(interceptor: null))
        {
            var seeded = await before.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == s.WpfCustomerId);
            columns.Keys.ToDictionary(c => c, c => typeof(WpfCustomerProjection).GetProperty(c)!.GetValue(seeded))
                .Should().BeEquivalentTo(columns, "okunan değer boş olmalı, yoksa test zorunlu yazımı sınamaz");
        }
        var hook = new RaceSaveHook();
        var written = false;
        hook.Once(async () =>
        {
            await using var other = NewDb(interceptor: null);
            var row = await other.WpfCustomerProjections.SingleAsync(c => c.Id == s.WpfCustomerId);
            foreach (var column in columns.Keys)
                typeof(WpfCustomerProjection).GetProperty(column)!.SetValue(row, FilledValue(column));
            await other.SaveChangesAsync();
            written = true;
        });
        ShopperPurgeResult? result;
        await using (var db = NewDb(hook))
            result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        written.Should().BeTrue("kanca yazımı silmenin kaydından önce commit ettirmeli");
        await using var verify = NewDb(interceptor: null);
        var stored = await verify.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == s.WpfCustomerId);
        stored.PurgedAt.Should().NotBeNull();
        columns.Keys.ToDictionary(c => c, c => typeof(WpfCustomerProjection).GetProperty(c)!.GetValue(stored))
            .Should().BeEquivalentTo(columns, "silme projeksiyonun kişisel alanlarını her zaman yazar; okumasından sonra yazılanlar da boşalır");
    }

    /// <summary>
    /// <see cref="WpfCustomerProjection.ScrubPersonal"/>'ın boşalttığı sütunlar ve boşaltılmış değerleri: herkese açık yazılabilir
    /// her metin, bool ve bool? alanı (fatura bloğunun iki bayrağı nullable) dolu bir örnekte ScrubPersonal'dan sonra değişenler.
    /// </summary>
    private static Dictionary<string, object?> ScrubbedColumns()
    {
        var candidates = typeof(WpfCustomerProjection).GetProperties()
            .Where(p => p.SetMethod is { IsPublic: true } && (p.PropertyType == typeof(string) || IsFlag(p.PropertyType)))
            .ToList();
        var probe = new WpfCustomerProjection();
        foreach (var p in candidates) p.SetValue(probe, FilledValue(p.Name));
        probe.ScrubPersonal();
        return candidates
            .Where(p => !Equals(p.GetValue(probe), FilledValue(p.Name)))
            .ToDictionary(p => p.Name, p => p.GetValue(probe));
    }

    /// <summary>Alanın dolu değeri: bool ve bool? alanda true, metin alanda alanın adından üretilen kısa değer (en kısa sütun
    /// sınırı, telefonun 20 karakteri, içinde kalır).</summary>
    private static object FilledValue(string column) =>
        IsFlag(typeof(WpfCustomerProjection).GetProperty(column)!.PropertyType) ? true : $"v-{column}";

    private static bool IsFlag(Type type) => type == typeof(bool) || type == typeof(bool?);

    /// <summary>Dekont onayının bağdaştırması gibi: satırı ayrı bir bağlamda müşteriye bağlar, jetonu ilerletir.</summary>
    private async Task LinkConcurrentlyAsync(Seeded s, Guid paymentId)
    {
        await using var other = NewDb(interceptor: null);
        var m = await other.PaymentMatches.SingleAsync(x => x.Id == s.MatchId);
        m.PaymentId = paymentId;
        m.ActualWpfCustomerId = s.WpfCustomerId;
        m.DecidedAt = DateTimeOffset.UtcNow;
        m.Status = PaymentMatchStatus.ConfirmedByHuman;
        m.UpdatedAt = DateTimeOffset.UtcNow;
        await other.SaveChangesAsync();
    }

    /// <summary>Shopper, lisans, sahipliği kanıtlanmış WPF müşterisi ve ona kullanıcı adı katmanıyla önerilmiş bir hareket.
    /// Kimlik alanları üretilir.</summary>
    private async Task<Seeded> SeedAsync()
    {
        await using var db = NewDb(interceptor: null);
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"p-{Guid.NewGuid():N}@example.com", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, LicenseKey = $"purge-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = "Ornek Musteri", Phone = $"+9055{Random.Shared.Next(10000000, 99999999)}",
            PasswordHash = $"h-{Guid.NewGuid():N}", Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        var wpf = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "instagram", Username = "ornek_m", UpdatedAt = now,
        };
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 300m, Currency = "TL",
            OccurredAt = now.AddHours(-1), Description = "HAVALE ornek_m", TransactionCode = "FT", FetchedAt = now,
        };
        var marker = "username=" + BankTextNormalizer.UsernameKey("ornek_m");
        var match = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BankTransactionId = tx.Id, ProposedWpfCustomerId = wpf.Id,
            Layer = PaymentMatchLayer.UsernameInDescription, Confidence = PaymentMatcher.UsernameConfidence, Evidence = marker,
            Status = PaymentMatchStatus.Proposed, CreatedAt = now, UpdatedAt = now,
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);
        db.Shoppers.Add(shopper);
        db.WpfCustomerProjections.Add(wpf);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "instagram", Username = "ornek_m",
            WpfCustomerId = wpf.Id, JoinedAt = now,
        });
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(match);
        await db.SaveChangesAsync();
        return new Seeded(shopper.Id, license.Id, wpf.Id, match.Id, marker);
    }

    // ---- Karar kilidi (S4 planı Görev 7, Karar 2): DB evresi açık işlemde, lisansların karar kilidi sırayla özel ----

    [Fact]
    public async Task Ucustaki_degerlendirme_bitmeden_silme_baslamaz_soru_onerisiz_revizyon_artar()
    {
        // Değerlendirme havaleyi silinecek müşteriye (C) IBAN hafızasıyla önerdi, satırı ve olayı kaydetti; commit'ten önce
        // bekletiliyor (paylaşımlı karar kilidi tutuluyor). Silme özel kilitte bekler; değerlendirme commit edince silme satırı görür:
        // soru kalır, önerisiz sorulur, revizyon bir artar (madde 11), bağ silinir, olayın kişi alanı boşalır. Kilitsiz silme RCSI'da
        // uçuştaki satırı görmeden biterdi: satır C'yi önerir kalırdı.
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
        var hold = new HoldBeforeCommit();
        var evaluation = Task.Run(async () =>
        {
            await using var evaluator = NewDb(hold);
            return await BankServiceGraph.Build(evaluator, _bank).Decisions.EvaluateAsync(tx, BankDecisionSurface.Sink,
                CancellationToken.None);
        });
        await using var purgeDb = NewDb(interceptor: null);
        Task<ShopperPurgeResult?>? purge = null;
        bool waited;
        try
        {
            if (await Task.WhenAny(hold.Held, evaluation).WaitAsync(WaitLimit) == evaluation) await evaluation;
            await hold.Held.WaitAsync(WaitLimit);
            purge = Task.Run(() => Service(purgeDb).PurgeAsync(s.ShopperId, CancellationToken.None));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        var outcome = await evaluation.WaitAsync(WaitLimit);
        (await purge!.WaitAsync(WaitLimit)).Should().NotBeNull();

        outcome.Should().Be(BankEvaluationOutcome.Awaiting, "değerlendirme soruyu C'ye önerili yazdı ve commit etti");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.ProposedWpfCustomerId, row.SupportedByIbanMemory, row.DecisionRevision).Should().Be(
            (PaymentMatchDecision.Awaiting, (Guid?)null, false, 2), "silme uçuştaki satırı gördü: soru önerisiz kalır, revizyon bir artar");
        await using (var verify = NewDb(interceptor: null))
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.WpfCustomerId == s.CustomerId)).Should().Be(0);
        (await EventsAsync(s.LicenseId)).Should().ContainSingle(e => e.Action == BankDecisionActions.Evaluated)
            .Which.WpfCustomerId.Should().BeNull("olayın kişi alanı boşalır");
        waited.Should().BeTrue("silme uçuştaki değerlendirmenin paylaşımlı kilidinde bekledi");
    }

    [Fact]
    public async Task Silme_kilidi_tutarken_baslayan_degerlendirme_silinmis_aciklamayi_gorur()
    {
        // Silme özel kilidi tutuyor, DB evresini kaydetti ve commit'ten önce bekletiliyor: bağın özetinden gelen havalenin açıklaması
        // silindi. Değerlendirme o sırada başlar (RCSI'da açıklamayı eski hâliyle okur) ve paylaşımlı kilitte bekler; silme commit
        // edince hareketi kilitten sonra yeniden okur (Görev 1) ve silinmiş görür: kanıt ve öneri yazılmaz (Karar 4(3)).
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var hash = NewIbanHash();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), $"HAVALE {DecisionUsername}", hash);
        tx.CounterpartyName = "ORNEK MUSTERI";
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(tx);
            db.CustomerIbanMemories.Add(Bond(s.LicenseId, s.CustomerId, hash));
            await db.SaveChangesAsync();
        }
        var hold = new HoldBeforeCommit();
        await using var purgeDb = NewDb(hold);
        var purge = Task.Run(() => Service(purgeDb).PurgeAsync(s.ShopperId, CancellationToken.None));
        Task<BankEvaluationOutcome>? evaluation = null;
        bool waited;
        try
        {
            if (await Task.WhenAny(hold.Held, purge).WaitAsync(WaitLimit) == purge) await purge;
            await hold.Held.WaitAsync(WaitLimit);
            evaluation = Task.Run(async () =>
            {
                await using var evaluator = NewDb(interceptor: null);
                return await BankServiceGraph.Build(evaluator, _bank).Decisions.EvaluateAsync(tx, BankDecisionSurface.Sink,
                    CancellationToken.None);
            });
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        (await purge.WaitAsync(WaitLimit)).Should().NotBeNull();
        var outcome = await evaluation!.WaitAsync(WaitLimit);

        outcome.Should().Be(BankEvaluationOutcome.Unmatched, "kilitten sonra okunan hareketin açıklaması silinmiş: Karar 4(3)");
        var row = await RowAsync(tx.Id);
        (row.Decision, row.Evidence, row.ProposedWpfCustomerId).Should().Be((PaymentMatchDecision.Unmatched, (string?)null,
            (Guid?)null), "silinmiş açıklamanın metninden kanıt ve öneri yazılmaz");
        waited.Should().BeTrue("değerlendirme silmenin özel kilidinde bekledi");
    }

    [Fact]
    public async Task Evet_once_commit_ederse_silme_banka_odemesini_bagi_ve_olayi_bosaltir()
    {
        // Yayıncı soruya "Evet" dedi ve silinecek müşteriyi (C) seçti (öneri başka bir kişide). "Evet" banka satırını, BankConfirm
        // bağını ve Confirmed olayını kaydetti, commit'ten önce bekletiliyor. Silme özel kilitte bekler, "Evet" commit edince onları
        // görür: shopper'sız banka satırının müşteri bağı boşalır (Karar 8 (i)), bağ silinir, olayın kişi alanı boşalır. Kilitsiz silme
        // uçuştaki yazımı görmeden biterdi.
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var otherId = await SeedOtherCustomerAsync(s.LicenseId);
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), $"HAVALE {OtherUsername}", NewIbanHash());
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(Awaiting(s.LicenseId, tx, otherId, OtherUsername));
            await db.SaveChangesAsync();
        }
        var hold = new HoldBeforeCommit();
        var confirm = Task.Run(async () =>
        {
            await using var confirming = NewDb(hold);
            return await ConfirmAsync(confirming, s, tx.Id);
        });
        await using var purgeDb = NewDb(interceptor: null);
        Task<ShopperPurgeResult?>? purge = null;
        bool waited;
        try
        {
            if (await Task.WhenAny(hold.Held, confirm).WaitAsync(WaitLimit) == confirm) await confirm;
            await hold.Held.WaitAsync(WaitLimit);
            purge = Task.Run(() => Service(purgeDb).PurgeAsync(s.ShopperId, CancellationToken.None));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        var reply = await confirm.WaitAsync(WaitLimit);
        (await purge!.WaitAsync(WaitLimit)).Should().NotBeNull();

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "uçuştaki Evet kararını commit etti");
        await using (var verify = NewDb(interceptor: null))
        {
            var bankPayment = await verify.Payments.AsNoTracking()
                .SingleAsync(p => p.BankTransactionId == tx.Id && p.Source == PaymentSource.Bank);
            bankPayment.WpfCustomerId.Should().BeNull("silme banka satırını gördü: müşteri bağı boşalır");
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.WpfCustomerId == s.CustomerId)).Should().Be(0,
                "Evet'in öğrettiği bağ silinir");
        }
        (await EventsAsync(s.LicenseId)).Should().ContainSingle(e => e.Action == BankDecisionActions.Confirmed)
            .Which.WpfCustomerId.Should().BeNull("olayın kişi alanı boşalır");
        waited.Should().BeTrue("silme uçuştaki Evet'in paylaşımlı kilidinde bekledi");
    }

    [Fact]
    public async Task Silme_once_commit_ederse_Evet_CustomerPurged_odeme_ve_bag_yok()
    {
        // Silme DB evresini kaydetti, commit'ten önce bekletiliyor. "Evet" (silinen müşteriyi seçer, öneri başka kişide) o sırada
        // başlar ve silmenin işleminde bekler; silme commit edince "Evet" silinmiş müşteriyi görür (LiveCanonicalAsync): 409
        // customer-purged, banka satırı ve bağ yok.
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var otherId = await SeedOtherCustomerAsync(s.LicenseId);
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), $"HAVALE {OtherUsername}", NewIbanHash());
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(Awaiting(s.LicenseId, tx, otherId, OtherUsername));
            await db.SaveChangesAsync();
        }
        var hold = new HoldBeforeCommit();
        await using var purgeDb = NewDb(hold);
        var purge = Task.Run(() => Service(purgeDb).PurgeAsync(s.ShopperId, CancellationToken.None));
        Task<BankDecisionReply>? confirm = null;
        bool waited;
        try
        {
            if (await Task.WhenAny(hold.Held, purge).WaitAsync(WaitLimit) == purge) await purge;
            var holder = await hold.Held.WaitAsync(WaitLimit);
            confirm = Task.Run(async () =>
            {
                await using var confirming = NewDb(interceptor: null);
                return await ConfirmAsync(confirming, s, tx.Id);
            });
            waited = await BlockedRequestProbe.WaitsOnAsync(_connStr, holder, confirm, WaitLimit);
        }
        finally
        {
            hold.Release();
        }
        (await purge.WaitAsync(WaitLimit)).Should().NotBeNull();
        var reply = await confirm!.WaitAsync(WaitLimit);

        reply.Kind.Should().Be(BankDecisionReplyKind.CustomerPurged, "Evet silmenin commit'inden sonra silinmiş müşteriyi görür");
        await using (var verify = NewDb(interceptor: null))
        {
            (await verify.Payments.AsNoTracking().CountAsync(p => p.BankTransactionId == tx.Id)).Should().Be(0, "banka satırı yok");
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0, "bağ yok");
        }
        waited.Should().BeTrue("Evet silmenin işleminde bekledi");
    }

    [Fact]
    public async Task Olay_okunduktan_sonra_saklama_silerse_silme_yeniden_dener_biter()
    {
        // Silme olayları okudu; kaydından hemen önce saklama işi (izlenen silme, Karar 5: kilitsiz) olaylardan birini siler. Olayın
        // UPDATE'i 0 satır etkiler. Silme bir kez yeniden dener: arada silinen olay ayrılır, kalanın kişi alanı boşalır. İmha kaydının
        // sayısı ilk okumadandır (SaveAsync sözleşmesi): silinen olay dahil, tek satır.
        var s = await SeedAsync();
        var gone = EventOf(s.LicenseId, BankDecisionActions.Evaluated, s.WpfCustomerId);
        var kept = EventOf(s.LicenseId, BankDecisionActions.Confirmed, s.WpfCustomerId);
        await using (var seed = NewDb(interceptor: null))
        {
            seed.BankDecisionEvents.AddRange(gone, kept);
            await seed.SaveChangesAsync();
        }
        var retention = new BeforeEntityUpdate<BankDecisionEvent>(async () =>
        {
            await using var other = NewDb(interceptor: null);
            (await other.BankDecisionEvents.Where(e => e.Id == gone.Id).ExecuteDeleteAsync()).Should().Be(1);
        });
        await using var db = NewDb(retention);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        retention.Fired.Should().Be(1, "yeniden deneme eşzamanlı silmeyle bir kez daha karşılaşmadı");
        result!.DecisionEventsCleared.Should().Be(2, "sayım ilk okumadandır");
        await using var verify = NewDb(interceptor: null);
        (await verify.BankDecisionEvents.AsNoTracking().AnyAsync(e => e.Id == gone.Id)).Should().BeFalse();
        (await verify.BankDecisionEvents.AsNoTracking().SingleAsync(e => e.Id == kept.Id)).WpfCustomerId.Should().BeNull();
        (await verify.DataDestructionRecords.AsNoTracking()
                .Where(r => r.SubjectId == s.ShopperId && r.Target == BankSubjectScrub.DecisionEventCustomerTarget)
                .Select(r => r.RowCount).ToListAsync())
            .Should().Equal([2], "tek kayıt, ilk okumanın sayısı");
    }

    [Fact]
    public async Task Iki_lisansli_iki_silme_kilitlenmeden_biter()
    {
        // İki shopper iki lisansta da bağlı; bağlantılarının sırası terstir. Silmeler eşzamanlı. Her silme ilk lisans kilidini aldıktan
        // sonra (AfterFirstLockForTest) ötekinin de ilk kilidini almasını ya da kendi tuttuğu kilitte beklemesini bekler (en çok 10 sn),
        // sonra devam eder. Kilitler lisans Id sırasıyla alındığı için ikinci silme ilk kilitte bekler, buluşma bekleyenin görülmesiyle
        // çözülür; ikisi de biter, meşgul iletisi ve kilitlenme kurbanı (sp_getapplock -3) yok. Sırasız alımda iki silme iki lisansı
        // çapraz tutar: biri kilitlenme kurbanı olur.
        var s = await SeedTwoLicensesAsync();
        var firstLocks = 0;
        var bothHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Rendezvous(Guid licenseId, CancellationToken ct)
        {
            if (Interlocked.Increment(ref firstLocks) >= 2) bothHold.TrySetResult();
            // Kaybeden prob iptal edilir: silme sürerken arka planda bağlantı tutup sorgu atmaya devam etmesin.
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(bothHold.Task, AppLockWaiterProbe.WaitForWaiterAsync(_connStr, TimeSpan.FromSeconds(10), probe.Token));
            await probe.CancelAsync();
        }
        await using var dbA = NewDb(interceptor: null);
        await using var dbB = NewDb(interceptor: null);
        var serviceA = Service(dbA);
        serviceA.AfterFirstLockForTest = Rendezvous;
        var serviceB = Service(dbB);
        serviceB.AfterFirstLockForTest = Rendezvous;

        var purgeA = Task.Run(() => serviceA.PurgeAsync(s.ShopperA, CancellationToken.None));
        var purgeB = Task.Run(() => serviceB.PurgeAsync(s.ShopperB, CancellationToken.None));
        var both = async () => await Task.WhenAll(purgeA, purgeB).WaitAsync(TimeSpan.FromSeconds(90));

        await both.Should().NotThrowAsync("ne meşgul iletisi ne kilitlenme kurbanı");
        (await purgeA).Should().NotBeNull();
        (await purgeB).Should().NotBeNull();
        await using var verify = NewDb(interceptor: null);
        (await verify.Shoppers.AsNoTracking().Where(x => x.Id == s.ShopperA || x.Id == s.ShopperB).Select(x => x.FullName)
            .ToListAsync()).Should().Equal("[Silindi]", "[Silindi]");
        (await verify.ShopperBroadcasterLinks.AsNoTracking()
            .CountAsync(l => l.ShopperId == s.ShopperA || l.ShopperId == s.ShopperB)).Should().Be(0);
    }

    [Fact]
    public async Task Kilit_beklerken_dogan_dekontun_dosyasi_kuyruga_girer_PdfPurgedAt_bos()
    {
        // Silme depodaki dekontları sildi (R2 adımı) ve ilk kilitte bekliyor (başka bir bağlam paylaşımlı kilidi tutuyor). Bu arada
        // shopper'a dosyalı yeni bir dekont commit edilir. Kilitten sonraki okuma onu bulur; dosyası bu koşunun R2 hedeflerinde değil:
        // anahtar temizlik kuyruğuna girer (yeni anahtar kuralı), ödemede boşalır, PdfPurgedAt basılmaz (dosya henüz kovada).
        var s = await SeedAsync();
        var firstKey = NewMediaKey(s.LicenseId);
        var lateKey = NewMediaKey(s.LicenseId);
        var first = Receipt(s.LicenseId, s.ShopperId, s.WpfCustomerId, firstKey);
        await using (var seed = NewDb(interceptor: null))
        {
            seed.Payments.Add(first);
            await seed.SaveChangesAsync();
        }
        var late = Receipt(s.LicenseId, s.ShopperId, s.WpfCustomerId, lateKey, paidAt: DateTimeOffset.UtcNow);
        var storage = new RecordingStorage();
        await using var holder = NewDb(interceptor: null);
        await using var held = await holder.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireSharedAsync(holder, s.LicenseId, CancellationToken.None);
        await using var purgeDb = NewDb(interceptor: null);
        var purge = Task.Run(() => Service(purgeDb, storage: storage).PurgeAsync(s.ShopperId, CancellationToken.None));
        bool waited;
        try
        {
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
            await using var writer = NewDb(interceptor: null);
            writer.Payments.Add(late);
            await writer.SaveChangesAsync();
        }
        finally
        {
            await held.RollbackAsync();
        }
        var result = await purge.WaitAsync(WaitLimit);

        result.Should().NotBeNull();
        result!.PdfsPending.Should().Be(1, "yeni dekontun dosyası kuyrukta");
        await using var verify = NewDb(interceptor: null);
        var lateRow = await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == late.Id);
        (lateRow.MediaObjectKey, lateRow.PdfPurgedAt, lateRow.PayerName).Should().Be(((string?)null, (DateTimeOffset?)null, ""),
            "kilitten sonra bulunan dekont silinir; dosyası kovada, damga basılmaz");
        var queued = await verify.OrphanedMediaObjects.AsNoTracking().SingleAsync(o => o.ObjectKey == lateKey);
        (queued.DeletedAt, queued.PaymentId, queued.ShopperId).Should().Be(((DateTimeOffset?)null, (Guid?)late.Id, (Guid?)s.ShopperId));
        storage.Deleted.Should().Contain(firstKey).And.NotContain(lateKey);
        (await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == first.Id)).PdfPurgedAt.Should().NotBeNull(
            "ilk okumanın dosyası R2'de silindi");
        waited.Should().BeTrue("silme ilk kilitte bekledi");
    }

    [Fact]
    public async Task Baska_shopperin_dekontu_eszamanli_guncellenince_yeniden_deneme_yalniz_musteri_bagini_bosaltir()
    {
        // Başka bir shopper'ın dekontu silinen müşteriyi (C) gösteriyor (Karar 8 (ii)). Silme okuduktan sonra kaydından hemen önce o
        // dekont kilitsiz yoldan reddedilir (Status jetonu ilerler). Silme bir kez yeniden dener: tazelenen satıra YALNIZ müşteri bağının
        // boşaltması uygulanır; ad, dosya, shopper bağı ve PdfPurgedAt dokunulmaz, R2 nesneyi görmez.
        var s = await SeedAsync();
        var otherShopper = await SeedShopperAsync();
        var key = NewMediaKey(s.LicenseId);
        var receipt = Receipt(s.LicenseId, otherShopper, s.WpfCustomerId, key);
        await using (var seed = NewDb(interceptor: null))
        {
            seed.Payments.Add(receipt);
            await seed.SaveChangesAsync();
        }
        var storage = new RecordingStorage();
        var reject = new BeforeEntityUpdate<Payment>(async () => await RejectAsync(receipt.Id));
        await using var db = NewDb(reject);

        var result = await Service(db, storage: storage).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        reject.Fired.Should().Be(1, "yeniden deneme eşzamanlı yazıyla bir kez daha karşılaşmadı");
        result!.PaymentCustomersCleared.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        var stored = await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id);
        (stored.PayerName, stored.MediaObjectKey, stored.ShopperId, stored.PdfPurgedAt, stored.Status, stored.WpfCustomerId)
            .Should().Be((receipt.PayerName, (string?)key, (Guid?)otherShopper, (DateTimeOffset?)null, PaymentStatus.Rejected,
                (Guid?)null), "başka shopper'ın dekontunda yalnız müşteri bağı boşalır; eşzamanlı ret kalır");
        storage.Deleted.Should().NotContain(key, "başka shopper'ın dosyası silinmez");
    }

    [Fact]
    public async Task Baska_shopperin_dekontunu_eszamanli_yazar_baska_musteriye_baglarsa_yeniden_deneme_bagi_koparmaz()
    {
        // Kontrolcü kararı 29: başka bir shopper'ın dekontu silinen müşteriyi (C) gösteriyor (Karar 8 (ii)). Silme okuduktan sonra
        // kaydından hemen önce eşzamanlı yazar o dekontu reddeder VE müşterisini başka bir müşteriye (C2) çevirir. Yeniden deneme
        // tazelenen satırda C2'yi görür: C2 silinen küme dışında, bağ başka kişinin geçerli bağıdır, koparılmaz. Eski kodda yeniden
        // deneme müşteri bağını koşulsuz boşaltıyordu (kırmızı).
        var s = await SeedAsync();
        var otherShopper = await SeedShopperAsync();
        var c2 = await SeedOtherCustomerAsync(s.LicenseId);
        var key = NewMediaKey(s.LicenseId);
        var receipt = Receipt(s.LicenseId, otherShopper, s.WpfCustomerId, key);
        await using (var seed = NewDb(interceptor: null))
        {
            seed.Payments.Add(receipt);
            await seed.SaveChangesAsync();
        }
        var storage = new RecordingStorage();
        var rebind = new BeforeEntityUpdate<Payment>(async () => await RejectAsync(receipt.Id, rebindTo: c2));
        await using var db = NewDb(rebind);

        var result = await Service(db, storage: storage).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull();
        rebind.Fired.Should().Be(1, "yeniden deneme eşzamanlı yazıyla bir kez daha karşılaşmadı");
        await using var verify = NewDb(interceptor: null);
        var stored = await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id);
        (stored.WpfCustomerId, stored.Status, stored.PayerName, stored.MediaObjectKey, stored.ShopperId, stored.PdfPurgedAt)
            .Should().Be(((Guid?)c2, PaymentStatus.Rejected, receipt.PayerName, (string?)key, (Guid?)otherShopper,
                (DateTimeOffset?)null), "başka kişinin geçerli bağı kalır; eşzamanlı yazı kalır");
        storage.Deleted.Should().NotContain(key, "başka shopper'ın dosyası silinmez");
    }

    [Fact]
    public async Task Kilit_alinamazsa_silme_hicbir_satir_yazmaz_ileti_BusyMessage()
    {
        // Başka bir bağlam lisansın karar kilidini paylaşımlı tutuyor; silmenin kilit sınırı 1 sn. Silme meşgul iletisiyle düşer,
        // hiçbir satır yazılmaz (R2 silmesi kilitten önce yapılmıştır). Kilit bırakılınca yeniden silme tamamlar.
        var s = await SeedAsync();
        var key = NewMediaKey(s.LicenseId);
        var receipt = Receipt(s.LicenseId, s.ShopperId, s.WpfCustomerId, key);
        await using (var seed = NewDb(interceptor: null))
        {
            seed.Payments.Add(receipt);
            await seed.SaveChangesAsync();
        }
        var storage = new RecordingStorage();
        await using (var holder = NewDb(interceptor: null))
        {
            await using var held = await holder.Database.BeginTransactionAsync();
            await BankDecisionAppLock.AcquireSharedAsync(holder, s.LicenseId, CancellationToken.None);
            await using (var db = NewDb(interceptor: null))
            {
                var service = Service(db, storage: storage);
                service.DecisionLockTimeout = TimeSpan.FromSeconds(1);
                var act = () => service.PurgeAsync(s.ShopperId, CancellationToken.None);
                await act.Should().ThrowAsync<BankDecisionExclusiveBusyException>().WithMessage(BankDecisionExclusiveLock.BusyMessage);
                db.ChangeTracker.HasChanges().Should().BeFalse("düşen silme kapsamın sonraki bir kaydında tamamlanmaz");
            }
            await held.RollbackAsync();
        }

        await using (var verify = NewDb(interceptor: null))
        {
            (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("Ornek Musteri");
            var stored = await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id);
            (stored.PayerName, stored.MediaObjectKey, stored.WpfCustomerId).Should().Be((receipt.PayerName, (string?)key,
                (Guid?)s.WpfCustomerId), "hiçbir satır yazılmadı");
            (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId)).Evidence.Should().Be(s.Marker);
            (await verify.ShopperBroadcasterLinks.AsNoTracking().CountAsync(l => l.ShopperId == s.ShopperId)).Should().Be(1);
            (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.SubjectId == s.ShopperId)).Should().Be(0);
        }
        storage.Deleted.Should().Contain(key, "R2 silmesi kilitten önce yapıldı");

        await using (var again = NewDb(interceptor: null))
            (await Service(again, storage: storage).PurgeAsync(s.ShopperId, CancellationToken.None)).Should().NotBeNull();
        await using (var verify = NewDb(interceptor: null))
        {
            (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("[Silindi]");
            var stored = await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id);
            (stored.MediaObjectKey, stored.PdfPurgedAt.HasValue).Should().Be(((string?)null, true), "yeniden silme tamamlar");
        }
    }

    [Fact]
    public async Task Silme_ile_dekont_karari_ayni_odemede_yeniden_dener_500_yok()
    {
        // Silme shopper'ın dekontunu okuduktan sonra kaydından hemen önce dekont kilitsiz yoldan reddedilir (Status jetonu ilerler,
        // UpdatedAt kararın damgası). Silme bir kez yeniden dener ve biter. Ödemenin UpdatedAt'i kararın damgasından geri gitmez:
        // payments/since imleci (ReverseSyncCursor) değişikliği kaçırmasın.
        var s = await SeedAsync();
        var receipt = Receipt(s.LicenseId, s.ShopperId, s.WpfCustomerId, key: null);
        await using (var seed = NewDb(interceptor: null))
        {
            seed.Payments.Add(receipt);
            await seed.SaveChangesAsync();
        }
        var decidedAt = DateTimeOffset.MinValue;
        var reject = new BeforeEntityUpdate<Payment>(async () => decidedAt = await RejectAsync(receipt.Id));
        await using var db = NewDb(reject);

        var result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull("jeton çakışması yeniden denenir, 500 yok");
        reject.Fired.Should().Be(1);
        await using var verify = NewDb(interceptor: null);
        var stored = await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id);
        (stored.Status, stored.PayerName, stored.WpfCustomerId).Should().Be((PaymentStatus.Rejected, "", (Guid?)null));
        stored.UpdatedAt.Should().BeOnOrAfter(decidedAt, "silmenin damgası dekont kararınınkinden geri gitmez");
    }

    [Fact]
    public async Task Dekont_onayi_kilit_beklerken_silme_commit_ederse_silinen_musteriye_bag_ve_karar_yazmaz()
    {
        // Banka lisansında (bayrak açık) dekont onayı kilitten önceki okumaları yapar (RCSI'da dekontun müşterisi C), paylaşımlı kilitte
        // bekler; silme özel kilidi tutup commit eder. Onay kilitten sonra dekontu izlemesiz yeniden okur (Görev 1 Step 0): müşteri
        // boşalmış. Açık soru kişinin öbür satırına (C2, aynı grup; silme ona dokunmaz) önerili, C'nin teslim edilmiş kirası
        // dekontun tutarında (silme onlara dokunmaz). Bayat müşteriyle (C) onay kiraya tahsis yazar, soruyu kapatabilir, C'yi gerçek
        // müşteri, IBAN bağı ve ReceiptClosed olayının müşterisi diye yazardı. Silinen müşteriye bağ, karar satırının gerçek müşterisi,
        // ReceiptClosed olayı ve tahsis yazılmaz.
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var (sibling, group) = await SeedSiblingAsync(s);
        var now = DateTimeOffset.UtcNow;
        var stream = await AddStreamAsync(s.LicenseId, now.AddHours(-8));
        await AddLeaseAsync(s.LicenseId, s.CustomerId, group, stream,
            [await AddOrderAsync(s.LicenseId, s.CustomerId, stream, 450m)], now.AddHours(-7));
        var hash = NewIbanHash();
        var question = Incoming(s.LicenseId, 450m, now.AddHours(-2), "EFT GELEN", hash);
        var receipt = Receipt(s.LicenseId, s.ShopperId, s.CustomerId, key: null, amount: 450m, paidAt: now.AddHours(-1));
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(question);
            db.PaymentMatches.Add(Awaiting(s.LicenseId, question, sibling, SiblingOfDecisionUsername));
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        var hold = new HoldBeforeCommit();
        await using var purgeDb = NewDb(hold);
        var purge = Task.Run(() => Service(purgeDb).PurgeAsync(s.ShopperId, CancellationToken.None));
        Task<ReceiptApprovalResult>? approval = null;
        bool waited;
        try
        {
            if (await Task.WhenAny(hold.Held, purge).WaitAsync(WaitLimit) == purge) await purge;
            await hold.Held.WaitAsync(WaitLimit);
            approval = Task.Run(async () =>
            {
                await using var approver = NewDb(interceptor: null);
                return await BankServiceGraph.Build(approver, _bank).Decisions.ApproveReceiptAsync(receipt.Id, s.OwnerId,
                    choice: null, new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.ReceiptApproval),
                    CancellationToken.None);
            });
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        (await purge.WaitAsync(WaitLimit)).Should().NotBeNull();
        await approval!.WaitAsync(WaitLimit);

        await using (var verify = NewDb(interceptor: null))
        {
            (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.WpfCustomerId == s.CustomerId)).Should().Be(0,
                "silinen müşteriye bağ öğretilmez");
            (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == question.Id)).ActualWpfCustomerId
                .Should().NotBe(s.CustomerId, "kararın gerçek müşterisi silinen müşteri değil");
            (await verify.PaymentExpectationAllocations.AsNoTracking().CountAsync(a => a.PaymentId == receipt.Id)).Should().Be(0,
                "tahsis yok");
        }
        (await EventsAsync(s.LicenseId)).Where(e => e.Action == BankDecisionActions.ReceiptClosed)
            .Should().NotContain(e => e.WpfCustomerId == s.CustomerId, "ReceiptClosed olayı silinen müşteriyi taşımaz");
        waited.Should().BeTrue("dekont onayı silmenin özel kilidinde bekledi");
    }

    [Fact]
    public async Task R2_hatasi_ve_kilit_beklerken_dogan_dekontta_anahtar_basina_tek_kuyruk_satiri()
    {
        // Depo ilk okumanın bir dekontunu silemez (kuyruğa girer); kilit beklenirken shopper'a dosyalı yeni dekont commit edilir.
        // Silme tamamlanır (500 yok, tekil anahtar ihlali 2601 yok): her anahtar için tek kuyruk satırı, iki ödemede de anahtar boş,
        // PdfPurgedAt boş. İkinci kol: aynı kurulum + başka shopper'ın dekontuna eşzamanlı ret (jeton çakışması) → ödemelerin yeniden
        // denemesi; yine anahtar başına tek satır.
        await LateReceiptWithFailedR2Async(concurrentReject: false);
        await LateReceiptWithFailedR2Async(concurrentReject: true);
    }

    private async Task LateReceiptWithFailedR2Async(bool concurrentReject)
    {
        var s = await SeedAsync();
        var failedKey = NewMediaKey(s.LicenseId);
        var lateKey = NewMediaKey(s.LicenseId);
        var failed = Receipt(s.LicenseId, s.ShopperId, s.WpfCustomerId, failedKey);
        var others = concurrentReject
            ? Receipt(s.LicenseId, await SeedShopperAsync(), s.WpfCustomerId, NewMediaKey(s.LicenseId))
            : null;
        await using (var seed = NewDb(interceptor: null))
        {
            seed.Payments.Add(failed);
            if (others is not null) seed.Payments.Add(others);
            await seed.SaveChangesAsync();
        }
        var late = Receipt(s.LicenseId, s.ShopperId, s.WpfCustomerId, lateKey, paidAt: DateTimeOffset.UtcNow);
        var storage = new RecordingStorage(failedKey);
        var reject = new BeforeEntityUpdate<Payment>(() => others is null ? Task.CompletedTask : RejectAsync(others.Id),
            times: concurrentReject ? 1 : 0);
        await using var holder = NewDb(interceptor: null);
        await using var held = await holder.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireSharedAsync(holder, s.LicenseId, CancellationToken.None);
        await using var purgeDb = NewDb(reject);
        var purge = Task.Run(() => Service(purgeDb, storage: storage).PurgeAsync(s.ShopperId, CancellationToken.None));
        bool waited;
        try
        {
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
            await using var writer = NewDb(interceptor: null);
            writer.Payments.Add(late);
            await writer.SaveChangesAsync();
        }
        finally
        {
            await held.RollbackAsync();
        }
        var result = await purge.WaitAsync(WaitLimit);

        result.Should().NotBeNull("silme tamamlanır: 500 yok, 2601 yok (kol: eşzamanlı ret {0})", concurrentReject);
        reject.Fired.Should().Be(concurrentReject ? 1 : 0);
        await using var verify = NewDb(interceptor: null);
        (await verify.OrphanedMediaObjects.AsNoTracking().Where(o => o.ShopperId == s.ShopperId).Select(o => o.ObjectKey)
            .ToListAsync()).Should().BeEquivalentTo(new[] { failedKey, lateKey }, "anahtar başına tek kuyruk satırı");
        (await verify.Payments.AsNoTracking().Where(p => p.Id == failed.Id || p.Id == late.Id)
                .Select(p => new { p.MediaObjectKey, p.PdfPurgedAt }).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(p => p.MediaObjectKey == null && p.PdfPurgedAt == null,
                "dosyalar kovada: anahtar boşalır, damga basılmaz");
        if (others is not null)
            (await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == others.Id)).Status.Should().Be(PaymentStatus.Rejected);
        waited.Should().BeTrue("silme ilk kilitte bekledi");
    }

    [Fact]
    public async Task Kilitlenme_kurbani_silme_bir_kez_bastan_dener_ikincide_BusyMessage()
    {
        // Silmenin kaydı kilitlenme kurbanı olur (1205, varsayılan yürütme stratejisinin sardığı biçimde; komut kancası UPDATE
        // [Shoppers]'ta fırlatır). Bir kez: işlem geri alınır, izleyici R2 adımının girdileri dışında ayrılır, kilit ve okumalar
        // yeniden yapılır; silme biter. İmha kayıtları tek denemeli aynı tohumun koşusununkiyle aynıdır (ikilenmez, yanlış hedefe
        // düşmez), R2'si düşen anahtarın kuyruk satırı tek. İki kez: meşgul iletisi, satırlar aynen.
        var control = await SeedVictimAsync();
        await using (var db = NewDb(interceptor: null))
            (await Service(db, storage: new RecordingStorage(control.FailedKey)).PurgeAsync(control.Seed.ShopperId,
                CancellationToken.None)).Should().NotBeNull();
        var expected = await RecordShapesAsync(control.Seed);
        expected.Should().NotBeEmpty();

        var once = await SeedVictimAsync();
        var deadlockOnce = new ShopperUpdateDeadlock(times: 1);
        ShopperPurgeResult? result;
        await using (var db = NewDb(deadlockOnce))
            result = await Service(db, storage: new RecordingStorage(once.FailedKey)).PurgeAsync(once.Seed.ShopperId,
                CancellationToken.None);

        result.Should().NotBeNull("kurban olan silme bir kez baştan denenir");
        deadlockOnce.Injected.Should().Be(1);
        (await RecordShapesAsync(once.Seed)).Should().BeEquivalentTo(expected, "imha kayıtları ikilenmez, yanlış hedefe düşmez");
        await using (var verify = NewDb(interceptor: null))
        {
            (await verify.OrphanedMediaObjects.AsNoTracking().CountAsync(o => o.ObjectKey == once.FailedKey)).Should().Be(1,
                "R2'si düşen anahtarın kuyruk satırı tek");
            (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == once.Seed.ShopperId)).FullName.Should().Be("[Silindi]");
        }

        var twice = await SeedVictimAsync();
        var deadlockTwice = new ShopperUpdateDeadlock(times: 2);
        await using (var db = NewDb(deadlockTwice))
        {
            var act = () => Service(db, storage: new RecordingStorage(twice.FailedKey)).PurgeAsync(twice.Seed.ShopperId,
                CancellationToken.None);
            await act.Should().ThrowAsync<BankDecisionExclusiveBusyException>().WithMessage(BankDecisionExclusiveLock.BusyMessage);
        }
        deadlockTwice.Injected.Should().Be(2, "iki deneme de kurban oldu");
        await using (var verify = NewDb(interceptor: null))
        {
            (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == twice.Seed.ShopperId)).FullName.Should().Be("Ornek Musteri");
            (await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == twice.ReceiptId)).MediaObjectKey.Should().Be(
                twice.FailedKey, "satırlar aynen");
            (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == twice.Seed.MatchId)).Evidence
                .Should().Be(twice.Seed.Marker);
            (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.SubjectId == twice.Seed.ShopperId)).Should().Be(0);
            (await verify.OrphanedMediaObjects.AsNoTracking().CountAsync(o => o.ObjectKey == twice.FailedKey)).Should().Be(0);
        }
    }

    [Fact]
    public async Task Kurban_silmenin_bastan_denemesinden_sonra_sayfa_talebi_isler_notu_yazar()
    {
        // Kontrolcü kararı 28: silme talepleri sayfası talebi silmeyle aynı bağlamda izleyerek okur, sonra silmeyi çağırır ve
        // ardından talebe HandledAt, HandledBy ve Notes yazıp kaydeder. Silmenin kaydı bir kez kilitlenme kurbanı olur (1205) ve
        // silme baştan dener: çağıranın girdisi (silmenin dokunmadığı türde) korunur, sayfanın yazımı kaydedilir. Eski kodda
        // baştan deneme talebin girdisini de ayırıyordu: sayfanın kaydı hiçbir şey yazmaz, talep bekleyende kalır, KVKK kanıtı
        // olan not kaybolurdu (kırmızı).
        var v = await SeedVictimAsync();
        var request = new ShopperDeletionRequest
        {
            Id = Guid.NewGuid(), ShopperId = v.Seed.ShopperId, PhoneAtRequest = TestPhone.NewE164(),
            RequestedAt = DateTimeOffset.UtcNow.AddDays(-1),
        };
        await using (var seed = NewDb(interceptor: null))
        {
            seed.ShopperDeletionRequests.Add(request);
            await seed.SaveChangesAsync();
        }
        var adminName = $"admin-{Guid.NewGuid():N}";
        var deadlock = new ShopperUpdateDeadlock(times: 1);
        var audit = new RecordingAudit();
        IActionResult page;
        await using (var db = NewDb(deadlock))
        {
            var model = PageOf(db, Service(db, storage: new RecordingStorage(v.FailedKey)), audit, adminName);
            page = await model.OnPostPurgeAsync(request.Id, handled: false, pageNumber: 1, CancellationToken.None);
        }

        page.Should().BeOfType<RedirectToPageResult>();
        deadlock.Injected.Should().Be(1, "silmenin kaydı bir kez kurban oldu, baştan denendi");
        await using var verify = NewDb(interceptor: null);
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == v.Seed.ShopperId)).FullName.Should().Be("[Silindi]");
        var stored = await verify.ShopperDeletionRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id);
        stored.HandledAt.Should().NotBeNull("talep işlenmiş olarak kaydedilir");
        stored.HandledBy.Should().Be(adminName);
        stored.Notes.Should().StartWith("1 ödeme temizlendi").And.Contain("1 dekont depodan silinemedi",
            "not silmenin sayılarını taşır");
        audit.Events.Should().Equal(AuditEvents.ShopperPurged);
    }

    [Fact]
    public async Task Cagiranin_izledigi_shopper_bastan_denemede_korunmaz_imha_kayitlari_tek_denemeninki()
    {
        // Kontrolcü kararı 28'in sınırı: çağıranın girdisi yalnız silmenin dokunmadığı türdeyse korunur. Çağıran shopper'ı aynı
        // bağlamda izlemişse ilk deneme o örneği boşaltır; baştan denemede korunsaydı taze okuma kimlik çözümlemesiyle boşaltılmış
        // örneği döndürür, shopper'ın imha kaydı "kişisel alan kalmadı" diye yazılmazdı. Shopper silmenin türüdür, ayrılır: imha
        // kayıtları tek denemeli koşununkiyle aynı (kural koruması).
        var control = await SeedVictimAsync();
        await using (var db = NewDb(interceptor: null))
            (await Service(db, storage: new RecordingStorage(control.FailedKey)).PurgeAsync(control.Seed.ShopperId,
                CancellationToken.None)).Should().NotBeNull();
        var expected = await RecordShapesAsync(control.Seed);

        var v = await SeedVictimAsync();
        var deadlock = new ShopperUpdateDeadlock(times: 1);
        await using (var db = NewDb(deadlock))
        {
            (await db.Shoppers.SingleAsync(x => x.Id == v.Seed.ShopperId)).FullName.Should().Be("Ornek Musteri", "çağıran izler");
            (await Service(db, storage: new RecordingStorage(v.FailedKey)).PurgeAsync(v.Seed.ShopperId, CancellationToken.None))
                .Should().NotBeNull();
        }

        deadlock.Injected.Should().Be(1);
        (await RecordShapesAsync(v.Seed)).Should().BeEquivalentTo(expected, "çağıranın bayat shopper örneği baştan denemeye girmez");
    }

    /// <summary>
    /// Yazım düzeltmesi (spec 2026-12-22 §10 adım 4): <see cref="WpfCustomerProjection.MergedIntoId"/> eşzamanlılık jetonudur.
    /// Silme bağlantının kaydını (T) asıl kayıt diye okuduktan sonra ve kaydetmeden önce T kopyaya döner (birleştirme işi ya da
    /// itişin devralması T'yi başka kayda katar; yazım düzeltmesi silmenin karar kilidinde bekler, bu pencereye düşmez:
    /// <c>UsernameFixPurgeRaceRelationalTests</c>): silmenin UPDATE'i 0 satır etkiler. Çakışma kaydın yeniden denemesinin süzgecine uymaz,
    /// eskiden ham çıkardı (silme talepleri sayfası 500, talebin izleyicisi kirli). Artık işlem geri alınır, izleyici ayrılır ve
    /// silme bir kez baştan dener: taze okuma bağlantının kaydını kopya zinciriyle asıl kayda (R) çözer, silme biter. Rakip
    /// yazım silmenin kaydından hemen önce ayrı bağlamda koşar (<see cref="RaceSaveHook"/>).
    /// </summary>
    [Fact]
    public async Task Projeksiyon_okunduktan_sonra_kopyaya_donerse_silme_bir_kez_bastan_dener_tamamlanir()
    {
        var s = await SeedAsync();
        var realId = await SeedCanonicalAsync(s.LicenseId, "ornek_hesap");
        var hook = new RaceSaveHook();
        var merged = false;
        hook.Once(async () =>
        {
            await MergeConcurrentlyAsync(s.WpfCustomerId, realId);
            merged = true;
        });
        ShopperPurgeResult? result;
        await using (var db = NewDb(hook))
            result = await Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);

        result.Should().NotBeNull("ikinci deneme taze okur ve biter");
        merged.Should().BeTrue("rakip yazım silmenin ilk kaydından önce commit etti");
        hook.ConcurrencyFailures.Should().Be(1, "ilk deneme projeksiyonun jetonunda düştü");
        await using var verify = NewDb(interceptor: null);
        var wrong = await verify.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(c => c.Id == s.WpfCustomerId);
        wrong.MergedIntoId.Should().Be(realId, "rakip yazım ezilmez");
        (await verify.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == realId)).PurgedAt
            .Should().NotBeNull("bağlantının kaydı kopya zinciriyle asıl kayda çözülür; silme onu siler");
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("[Silindi]");
        (await verify.ShopperBroadcasterLinks.AsNoTracking().CountAsync(l => l.ShopperId == s.ShopperId)).Should().Be(0);
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId)).Evidence
            .Should().BeNull("kopyaya bağlı eşleşme arama kümesinde");
        var records = await verify.DataDestructionRecords.AsNoTracking().Where(r => r.SubjectId == s.ShopperId).ToListAsync();
        records.Should().ContainSingle(r => r.Target == "WpfCustomerProjections.PersonalFields").Which.RowCount
            .Should().Be(1, "geri alınan denemenin kaydı ikilenmez");
        records.Should().ContainSingle(r => r.Target == "Shoppers.FullName+Phone+Address+Email+TcProtected");
    }

    /// <summary>
    /// <see cref="Projeksiyon_okunduktan_sonra_kopyaya_donerse_silme_bir_kez_bastan_dener_tamamlanir"/>'in iki kez çakışan eşi:
    /// baştan denemede de okunan asıl kayıt (R) kaydetmeden önce kopyaya döner (R → S). Bugünkü kural: meşgul iletisi
    /// (<see cref="BankDecisionExclusiveBusyException"/>), hiçbir satır yazılmaz, izleyici boş; talep açık kalır, rakip yazımlar
    /// durur.
    /// </summary>
    [Fact]
    public async Task Projeksiyon_iki_denemede_de_kopyaya_donerse_BusyMessage_hicbir_sey_yazilmaz()
    {
        var s = await SeedAsync();
        var realId = await SeedCanonicalAsync(s.LicenseId, "ornek_hesap");
        var nextId = await SeedCanonicalAsync(s.LicenseId, "ornek_hesap2");
        var hook = new RaceSaveHook();
        var merges = new Queue<(Guid Copy, Guid Into)>([(s.WpfCustomerId, realId), (realId, nextId)]);
        hook.Always(async () =>
        {
            if (merges.TryDequeue(out var merge)) await MergeConcurrentlyAsync(merge.Copy, merge.Into);
        });
        await using (var db = NewDb(hook))
        {
            var act = () => Service(db).PurgeAsync(s.ShopperId, CancellationToken.None);
            await act.Should().ThrowAsync<BankDecisionExclusiveBusyException>().WithMessage(BankDecisionExclusiveLock.BusyMessage);
            db.ChangeTracker.Entries().Should().BeEmpty("düşen silme izleyicide iz bırakmaz");
        }

        merges.Should().BeEmpty("iki deneme de kaydetmeye ulaştı");
        hook.ConcurrencyFailures.Should().Be(2, "yalnız bir kez baştan denenir");
        await using var verify = NewDb(interceptor: null);
        (await verify.Shoppers.AsNoTracking().SingleAsync(x => x.Id == s.ShopperId)).FullName.Should().Be("Ornek Musteri",
            "silme tek işlemdir, geri alındı");
        (await verify.ShopperBroadcasterLinks.AsNoTracking().CountAsync(l => l.ShopperId == s.ShopperId)).Should().Be(1);
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == s.MatchId)).Evidence.Should().Be(s.Marker);
        (await verify.DataDestructionRecords.AsNoTracking().CountAsync(r => r.SubjectId == s.ShopperId)).Should().Be(0);
        var rows = await verify.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.LicenseId == s.LicenseId).ToDictionaryAsync(c => c.Id);
        rows[s.WpfCustomerId].MergedIntoId.Should().Be(realId, "rakip yazımlar durur");
        rows[realId].MergedIntoId.Should().Be(nextId);
        rows.Values.Should().OnlyContain(c => c.PurgedAt == null, "hiçbir kayıt silinmedi");
    }

    // ---- Yazım düzeltmesi işareti (spec 2026-12-22 §9 #8, §13; S5 kural 6): ek işaretin sorguları gerçek SQL Server'da ----
    // Kurallar ShopperPurgeUsernameAliasTests'te (InMemory); burada düzeltme kaydı okuması, T'nin süzgeçsiz adı, lisansın sahip
    // taraması, an ve bağlılık süzgeçleri ve tam işaret araması SQL'e çevrilip koşar.

    /// <summary>
    /// Lisansta T'nin kullanıcı adı anahtarını silme kümesi dışında taşıyan kayıt yok: an sınırı yoktur (bütün dal düzeltmesi
    /// W8A madde 4). Düzeltmeden önce ve sonra yazılmış önerisiz satırların ikisi de boşalır, hareketlerinin metni silinir:
    /// işaretin sahibi yalnız silinen kişi olabilir.
    /// </summary>
    [Fact]
    public async Task Yazim_duzeltmesi_isareti_SQLde_baska_sahip_yokken_duzeltmeden_once_ve_sonraki_satiri_bosaltir()
    {
        var fixAt = DateTimeOffset.UtcNow.AddDays(-5);
        var f = await SeedUsernameFixAsync(fixAt);
        var marker = $"conflict:username={f.WrongKey},iban-memory";
        var before = await SeedUsernameMatchAsync(f, marker, fixAt.AddDays(-3), fixAt.AddDays(-3));
        var after = await SeedUsernameMatchAsync(f, marker, fixAt.AddDays(1), fixAt.AddDays(1));

        await using (var db = NewDb(interceptor: null))
            (await Service(db).PurgeAsync(f.ShopperId, CancellationToken.None)).Should().NotBeNull();

        await using var verify = NewDb(interceptor: null);
        (await verify.PaymentMatches.AsNoTracking().Where(m => m.Id == before.MatchId || m.Id == after.MatchId)
                .Select(m => m.Evidence).ToListAsync())
            .Should().Equal([null, null], "anahtarı yalnız silinen kişinin kayıtları taşıyor: iki işaret de onundur");
        (await verify.BankTransactions.AsNoTracking().Where(t => t.Id == before.TxId || t.Id == after.TxId)
                .Select(t => t.Description).ToListAsync())
            .Should().Equal([null, null], "kanıtın kaynağı açıklamadır ve eski yazımı taşır");
        (await verify.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == f.RealId)).PurgedAt.Should().NotBeNull();
        var records = await verify.DataDestructionRecords.AsNoTracking().Where(r => r.SubjectId == f.ShopperId).ToListAsync();
        records.Should().ContainSingle(r => r.Target == BankSubjectScrub.MatchEvidenceTarget).Which.RowCount.Should().Be(2);
        records.Should().ContainSingle(r => r.Target == BankSubjectScrub.TransactionTextTarget).Which.RowCount.Should().Be(2);
    }

    /// <summary>
    /// Lisansta T'nin anahtarını silme kümesi dışında başka bir kayıt taşıyor (T2: düzeltmeden sonra eski yazımla açılan asıl
    /// kayıt): an ve UpdatedAt kolları SQL'de koşar. Düzeltmeden önce yazılıp düzeltmeden sonra yeniden değerlendirilen (T2'nin
    /// işaretini alan) satır ve düzeltmeden sonra yazılan satır kalır; düzeltmeden önce yazılıp o günden beri değişmeyen satır
    /// T'nindir, boşalır.
    /// </summary>
    [Fact]
    public async Task Yazim_duzeltmesi_isareti_SQLde_baska_sahip_varken_yeniden_hesaplanan_ve_sonraki_satiri_tutar()
    {
        var fixAt = DateTimeOffset.UtcNow.AddDays(-5);
        var f = await SeedUsernameFixAsync(fixAt);
        var t2 = await SeedCanonicalAsync(f.LicenseId, UsernameFixWrongName);
        var marker = $"conflict:username={f.WrongKey},iban-memory";
        var untouched = await SeedUsernameMatchAsync(f, marker, fixAt.AddDays(-3), fixAt.AddDays(-3));
        var recomputed = await SeedUsernameMatchAsync(f, marker + PaymentMatcher.ReevaluationEvidenceSuffix, fixAt.AddDays(-3),
            fixAt.AddDays(1));
        var after = await SeedUsernameMatchAsync(f, marker, fixAt.AddDays(1), fixAt.AddDays(1));

        await using (var db = NewDb(interceptor: null))
            (await Service(db).PurgeAsync(f.ShopperId, CancellationToken.None)).Should().NotBeNull();

        await using var verify = NewDb(interceptor: null);
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == untouched.MatchId)).Evidence
            .Should().BeNull("düzeltmeden beri değişmeyen satır T'nindir");
        (await verify.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == untouched.TxId)).Description.Should().BeNull();
        var kept = await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == recomputed.MatchId);
        kept.Evidence.Should().Be(marker + PaymentMatcher.ReevaluationEvidenceSuffix, "T2'nin kanıtıdır");
        (await verify.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == recomputed.TxId)).Description
            .Should().Be(UsernameFixTxDescription);
        (await verify.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == after.MatchId)).Evidence
            .Should().Be(marker, "düzeltmeden sonra yazılan işaret, anahtar başkasında da varken, ondan gelmiş olabilir");
        (await verify.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == after.TxId)).Description
            .Should().Be(UsernameFixTxDescription);
        (await verify.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == t2)).PurgedAt.Should().BeNull();
    }

    /// <summary>T'nin (yanlış) yazımı; R'ninkiyle kullanıcı adı anahtarı BİLEREK farklı (ShopperPurgeUsernameAliasTests).</summary>
    private const string UsernameFixWrongName = "ornekhesap";

    private const string UsernameFixTxDescription = "HAVALE " + UsernameFixWrongName;

    private sealed record UsernameFixSeed(Guid ShopperId, Guid LicenseId, Guid RealId, Guid WrongId, string WrongKey);

    private sealed record UsernameFixMatch(Guid TxId, Guid MatchId);

    /// <summary>
    /// <paramref name="fixAt"/> anında yapılmış bir yazım düzeltmesi (<c>ShopperPurgeUsernameAliasTests.SeedFix</c>'in eşi): R asıl
    /// kayıt ve silinecek shopper'ın bağı R'de (R'nin adıyla); T R'nin kopyası; düzeltme kaydı. Kimlik alanları üretilir.
    /// </summary>
    private async Task<UsernameFixSeed> SeedUsernameFixAsync(DateTimeOffset fixAt)
    {
        await using var db = NewDb(interceptor: null);
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"p-{Guid.NewGuid():N}@example.com", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = fixAt.AddDays(-60),
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, LicenseKey = $"purge-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = fixAt.AddDays(-60), ExpiresAt = fixAt.AddYears(1),
        };
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = "Ornek Musteri", Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "-", CreatedAt = fixAt.AddDays(-30), UpdatedAt = fixAt.AddDays(-30),
        };
        var real = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "instagram", Username = UsernameFixWrongName + "1",
            Phone = shopper.Phone, UpdatedAt = fixAt.AddDays(-30),
        };
        var wrong = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "instagram", Username = UsernameFixWrongName,
            MergedIntoId = real.Id, UpdatedAt = fixAt,
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);
        db.Shoppers.Add(shopper);
        db.WpfCustomerProjections.AddRange(real, wrong);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "instagram", Username = real.Username,
            WpfCustomerId = real.Id, JoinedAt = fixAt.AddDays(-30),
        });
        db.CustomerUsernameFixRecords.Add(new CustomerUsernameFixRecord
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, WrongCustomerId = wrong.Id, RealCustomerId = real.Id,
            ActorCustomerId = customer.Id, At = fixAt,
        });
        await db.SaveChangesAsync();
        var wrongKey = BankTextNormalizer.UsernameKey(UsernameFixWrongName);
        wrongKey.Should().NotBe(BankTextNormalizer.UsernameKey(real.Username), "sınanan durum: T ile R'nin anahtarı farklı");
        return new UsernameFixSeed(shopper.Id, license.Id, real.Id, wrong.Id, wrongKey);
    }

    /// <summary>Önerisiz eşleşme satırı ve havalesi; açıklama T'nin eski yazımını taşır (kanıtın kaynağı).</summary>
    private async Task<UsernameFixMatch> SeedUsernameMatchAsync(UsernameFixSeed f, string evidence, DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        await using var db = NewDb(interceptor: null);
        var tx = Incoming(f.LicenseId, 250m, createdAt, UsernameFixTxDescription, hash: null);
        var match = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = f.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Layer = PaymentMatchLayer.None, Evidence = evidence, CreatedAt = createdAt, UpdatedAt = updatedAt,
        };
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(match);
        await db.SaveChangesAsync();
        return new UsernameFixMatch(tx.Id, match.Id);
    }

    /// <summary>Lisansta silinen shopper'a bağlı olmayan bir asıl kayıt (birleştirmenin hedefi).</summary>
    private async Task<Guid> SeedCanonicalAsync(Guid licenseId, string username)
    {
        await using var db = NewDb(interceptor: null);
        var row = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "instagram", Username = username, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.WpfCustomerProjections.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    /// <summary>Birleştirmenin kopyaya yazdığı gibi (yazım düzeltmesi, <c>CustomerMergeCore</c>): kişisel alanlar boşalır,
    /// <see cref="WpfCustomerProjection.MergedIntoId"/> hedefi gösterir. Ayrı bağlamda kaydedilir.</summary>
    private async Task MergeConcurrentlyAsync(Guid copyId, Guid intoId)
    {
        await using var other = NewDb(interceptor: null);
        var copy = await other.WpfCustomerProjections.SingleAsync(c => c.Id == copyId);
        copy.ScrubPersonal();
        copy.MergedIntoId = intoId;
        await other.SaveChangesAsync();
    }

    /// <summary>Silme talepleri sayfasının modeli, silmeyle aynı bağlamda (sayfanın gerçek kapsamı gibi); yönetici kimliği üretilir.</summary>
    private static DeletionRequestsModel PageOf(LicenseDbContext db, ShopperPurgeService purge, IAuditService audit, string adminName)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("username", adminName), new Claim("sub", Guid.NewGuid().ToString())], "test")),
        };
        return new DeletionRequestsModel(db, purge, audit)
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

    /// <summary>Kurban testinin tohumu: <see cref="SeedAsync"/> + shopper'ın dosyası depoda silinemeyen dekontu ve kişinin IBAN bağı
    /// (imha kaydı birden çok hedefe yazılsın).</summary>
    private sealed record VictimSeed(Seeded Seed, Guid ReceiptId, string FailedKey);

    private async Task<VictimSeed> SeedVictimAsync()
    {
        var s = await SeedAsync();
        var key = NewMediaKey(s.LicenseId);
        var receipt = Receipt(s.LicenseId, s.ShopperId, s.WpfCustomerId, key);
        await using (var db = NewDb(interceptor: null))
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        await SeedIbanMemoryAsync(s, NewIbanHash());
        return new VictimSeed(s, receipt.Id, key);
    }

    /// <summary>İmha kaydının biçimi (hedef, eylem, lisans, sayı); lisans tohumun lisansıysa sabit adla (iki tohum karşılaştırılır).</summary>
    private sealed record RecordShape(string Target, string Action, string? License, int RowCount);

    private async Task<List<RecordShape>> RecordShapesAsync(Seeded s)
    {
        await using var db = NewDb(interceptor: null);
        return (await db.DataDestructionRecords.AsNoTracking().Where(r => r.SubjectId == s.ShopperId).ToListAsync())
            .Select(r => new RecordShape(r.Target, r.Action, r.LicenseId is null ? null : r.LicenseId == s.LicenseId ? "lisans" : "başka",
                r.RowCount))
            .ToList();
    }

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    private const string DecisionUsername = "ornek_musteri34";
    private const string OtherUsername = "baska_musteri56";

    private sealed record DecisionSeed(Guid LicenseId, Guid OwnerId, Guid CustomerId, Guid ShopperId);

    /// <summary>Önkoşul: kilit testleri satır sürümlü okumaya dayanır (prod'da RCSI açık).</summary>
    private async Task RcsiShouldBeOnAsync()
        => (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");

    /// <summary>Lisans (bayrak açık, <c>Since</c> hareketlerden önce), eşleştirmeye açık Obifin bağlantısı, müşteri ve onun shopper
    /// bağı (<c>BankConnectionTerminatorRelationalTests</c>'in tohumundan). Kimlik alanları ve telefon üretilir.</summary>
    private async Task<DecisionSeed> SeedDecisionAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new Customer
        {
            Id = Guid.NewGuid(), Email = $"pk-{Guid.NewGuid():N}@example.test", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = owner.Id, LicenseKey = $"pk-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true,
            BankQuestionsSince = now.AddDays(-3),
        };
        var customer = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "youtube", Username = DecisionUsername,
            FullName = "Ornek Musteri", UpdatedAt = now,
        };
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = "Ornek Musteri", Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "-", CreatedAt = now, UpdatedAt = now,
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
        db.Shoppers.Add(shopper);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "youtube",
            Username = DecisionUsername, WpfCustomerId = customer.Id, JoinedAt = now,
        });
        await db.SaveChangesAsync();
        return new DecisionSeed(license.Id, owner.Id, customer.Id, shopper.Id);
    }

    /// <summary>Lisansta silinen shopper'a bağlı olmayan başka bir müşteri (önerinin kişisi).</summary>
    private async Task<Guid> SeedOtherCustomerAsync(Guid licenseId)
    {
        await using var db = NewDb(interceptor: null);
        var other = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "youtube", Username = OtherUsername, FullName = "Baska Musteri",
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.WpfCustomerProjections.Add(other);
        await db.SaveChangesAsync();
        return other.Id;
    }

    private const string SiblingOfDecisionUsername = "ornek_ikinci78";

    /// <summary>Kişinin öbür satırı: silinecek müşteriyle (C) aynı grupta, shopper bağlantısı yok (silme ona dokunmaz).</summary>
    private async Task<(Guid Sibling, string Group)> SeedSiblingAsync(DecisionSeed s)
    {
        var group = $"G-{Guid.NewGuid():N}";
        await using var db = NewDb(interceptor: null);
        await db.WpfCustomerProjections.Where(p => p.Id == s.CustomerId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.GroupId, group));
        var sibling = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, Platform = "instagram", Username = SiblingOfDecisionUsername,
            GroupId = group, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.WpfCustomerProjections.Add(sibling);
        await db.SaveChangesAsync();
        return (sibling.Id, group);
    }

    private async Task<Guid> AddStreamAsync(Guid licenseId, DateTimeOffset startedAt)
    {
        var id = Guid.NewGuid();
        await using var db = NewDb(interceptor: null);
        db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = licenseId, StartedAt = startedAt, UpdatedAt = startedAt });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Müşterinin yayındaki basılmış, iptal edilmemiş siparişi (<c>ReceiptBankInteractionRelationalTests</c>'ten).</summary>
    private async Task<Guid> AddOrderAsync(Guid licenseId, Guid customer, Guid stream, decimal price)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-9);
        await using var db = NewDb(interceptor: null);
        db.Orders.Add(new Order
        {
            Id = id, LicenseId = licenseId, SessionId = stream, CustomerId = customer.ToString("N"), Platform = "youtube",
            Username = $"u_{id:N}", Price = price, AddedAt = at, PrintedAt = at, UpdatedAt = at,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Teslim edilmiş kira (<c>ReceiptBankInteractionRelationalTests</c>'ten): kişi grubun anahtarıyla, istenen Σ fiyat;
    /// sürüm 1.</summary>
    private async Task<Guid> AddLeaseAsync(Guid licenseId, Guid customer, string group, Guid stream, IReadOnlyList<Guid> orders,
        DateTimeOffset at)
    {
        var id = Guid.NewGuid();
        var hex = customer.ToString("N");
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
        var personKey = PaymentPersonKey.ForCanonical(customer, group);
        await using var db = NewDb(interceptor: null);
        var prices = await db.Orders.Where(o => orders.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Price);
        var total = prices.Values.Sum();
        db.PaymentRequestRecords.Add(new PaymentRequestRecord
        {
            Id = id, LicenseId = licenseId, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
            ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
            State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
            ProductTotal = total, TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m, FullyFromBalance = false,
            RecipientPaysAtRequest = false, LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration,
            FinishedAt = at.AddMinutes(1),
            Members = [new PaymentRequestMember { LicenseId = licenseId, WpfCustomerId = hex, ScopeKey = scope }],
            RecordOrders = orders
                .Select(o => new PaymentRequestRecordOrder { LicenseId = licenseId, OrderId = o, PriceAtRequest = prices[o] })
                .ToList(),
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Bağlantısı olmayan başka bir shopper.</summary>
    private async Task<Guid> SeedShopperAsync()
    {
        await using var db = NewDb(interceptor: null);
        var now = DateTimeOffset.UtcNow;
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = "Baska Shopper", Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        db.Shoppers.Add(shopper);
        await db.SaveChangesAsync();
        return shopper.Id;
    }

    private sealed record TwoLicenses(Guid ShopperA, Guid ShopperB);

    /// <summary>İki lisans, iki shopper; ikisi de iki lisansta müşterili bağlantılı. A'nın bağlantı sırası L1, L2; B'ninki L2, L1.</summary>
    private async Task<TwoLicenses> SeedTwoLicensesAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new Customer
        {
            Id = Guid.NewGuid(), Email = $"pk-{Guid.NewGuid():N}@example.test", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        License NewLicense() => new()
        {
            Id = Guid.NewGuid(), CustomerId = owner.Id, LicenseKey = $"pk-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        Shopper NewShopper() => new()
        {
            Id = Guid.NewGuid(), FullName = "Ornek Musteri", Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        var (l1, l2) = (NewLicense(), NewLicense());
        var (a, b) = (NewShopper(), NewShopper());
        await using var db = NewDb(interceptor: null);
        db.Customers.Add(owner);
        db.Licenses.AddRange(l1, l2);
        db.Shoppers.AddRange(a, b);
        void Link(Shopper shopper, License license, DateTimeOffset joinedAt)
        {
            var username = $"m{Guid.NewGuid():N}"[..12];
            var projection = new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "instagram", Username = username, UpdatedAt = now,
            };
            db.WpfCustomerProjections.Add(projection);
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "instagram", Username = username,
                WpfCustomerId = projection.Id, JoinedAt = joinedAt,
            });
        }
        Link(a, l1, now.AddDays(-2));
        Link(a, l2, now.AddDays(-1));
        Link(b, l2, now.AddDays(-2));
        Link(b, l1, now.AddDays(-1));
        await db.SaveChangesAsync();
        return new TwoLicenses(a.Id, b.Id);
    }

    private static BankTransaction Incoming(Guid licenseId, decimal amount, DateTimeOffset at, string description, string? hash) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
        Description = description, TransactionCode = "FT", FetchedAt = at,
        // KVKK Ö-7 kesmesinden sonraki çekim: özet geçerli IBAN'dan.
        CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
    };

    /// <summary>Hareketin bekleyen sorusu: <paramref name="customer"/>'a kullanıcı adı katmanıyla öneri, revizyon 1.</summary>
    private static PaymentMatch Awaiting(Guid licenseId, BankTransaction tx, Guid customer, string username) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
        ProposedWpfCustomerId = customer, Layer = PaymentMatchLayer.UsernameInDescription,
        Confidence = PaymentMatcher.UsernameConfidence, Evidence = "username=" + BankTextNormalizer.UsernameKey(username),
        MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
        AskReasons = "UsernameOnly", DecidedVia = BankDecisionSurface.Sink, CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
    };

    /// <summary>Müşterinin IBAN bağı (insan onayından öğrenilmiş, doğrulanmış).</summary>
    private static CustomerIbanMemory Bond(Guid licenseId, Guid customer, string hash) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR12…345",
        LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow.AddDays(-10),
        LastConfirmedAt = DateTimeOffset.UtcNow.AddDays(-5),
    };

    /// <summary>"Evet": silinecek müşteri (C) seçilir, revizyon 1.</summary>
    private Task<BankDecisionReply> ConfirmAsync(LicenseDbContext db, DecisionSeed s, Guid transactionId)
        => BankServiceGraph.Build(db, _bank).Decisions.ConfirmAsync(s.LicenseId, transactionId,
            new BankConfirmInput(s.CustomerId, Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: null, ReceiptStatus: null,
                Requests: []),
            new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), s.OwnerId, DataDestruction.AdminActor,
            CancellationToken.None);

    private static BankDecisionEvent EventOf(Guid licenseId, string action, Guid? wpfCustomerId) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1), TxId = Guid.NewGuid(),
        PaymentId = Guid.NewGuid(), ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel,
        Action = action, RuleVersion = 1, WpfCustomerId = wpfCustomerId,
    };

    /// <summary>Dekont (bekliyor). Kimlik alanları üretilir.</summary>
    private static Payment Receipt(Guid licenseId, Guid? shopperId, Guid? customer, string? key, decimal amount = 300m,
        DateTimeOffset? paidAt = null)
    {
        var at = paidAt ?? DateTimeOffset.UtcNow.AddDays(-1);
        return new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ShopperId = shopperId, WpfCustomerId = customer, PayerName = "Dekont Gonderen",
            ReferansNo = $"r-{Guid.NewGuid():N}", Amount = amount, PaidAt = at, MediaObjectKey = key,
            MediaContentType = key is null ? null : "application/pdf", Status = PaymentStatus.Pending, CreatedAt = at,
            UpdatedAt = at,
        };
    }

    private static string NewMediaKey(Guid licenseId) => $"{ShopperPaymentKeys.LicensePrefix(licenseId)}{Guid.NewGuid():N}.pdf";

    /// <summary>Kilitsiz dekont reddi gibi: ayrı bağlamda <c>Status</c> jetonunu ilerletir; kararın damgasını döner.
    /// <paramref name="rebindTo"/> verilirse aynı yazı dekontun müşterisini de ona çevirir.</summary>
    private async Task<DateTimeOffset> RejectAsync(Guid paymentId, Guid? rebindTo = null)
    {
        await using var other = NewDb(interceptor: null);
        var p = await other.Payments.SingleAsync(x => x.Id == paymentId);
        var at = DateTimeOffset.UtcNow;
        (p.Status, p.RejectedAt, p.RejectReason, p.UpdatedAt) = (PaymentStatus.Rejected, at, "Dekont okunamadi", at);
        if (rebindTo is { } customer) p.WpfCustomerId = customer;
        await other.SaveChangesAsync();
        return at;
    }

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

    /// <summary>Verilen türün değişmiş bir girdisini taşıyan ilk <paramref name="times"/> SaveChanges'ten hemen önce öteki bağlamın
    /// yazısını koşturur.</summary>
    private sealed class BeforeEntityUpdate<T>(Func<Task> interleave, int times = 1) : SaveChangesInterceptor where T : class
    {
        public int Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fired < times && eventData.Context!.ChangeTracker.Entries<T>().Any(e => e.State == EntityState.Modified))
            {
                Fired++;
                await interleave();
            }
            return result;
        }
    }

    /// <summary>İşlemi commit'ten hemen önce bir kez bekletir (<c>BankConnectionTerminatorRelationalTests</c>'ten): kayıt yapılmış,
    /// işlem (karar kilidi ve satır kilitleri) açık. Bekletilen işlemin oturumu <see cref="Held"/>'dadır; test <see cref="Release"/>
    /// diyene dek commit edilmez.</summary>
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

    /// <summary>Depo sahtesi: silinen anahtarları kaydeder, verilen anahtarlarda hata verir.</summary>
    private sealed class RecordingStorage(params string[] failing) : IShopperPaymentStorage
    {
        private readonly HashSet<string> _failing = new(failing, StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _deleted = new();

        public IReadOnlyCollection<string> Deleted => _deleted.ToArray();

        public Task<string> UploadAsync(string objectKey, byte[] bytes, string contentType, CancellationToken ct = default)
            => Task.FromResult(objectKey);

        public Task<string> CreateDownloadUrlAsync(string objectKey, TimeSpan? expiry = null, CancellationToken ct = default)
            => Task.FromResult($"stub://payments/{objectKey}");

        public Task DeleteAsync(string objectKey, CancellationToken ct = default)
        {
            if (_failing.Contains(objectKey)) throw new IOException("depo erişilemedi");
            _deleted.Enqueue(objectKey);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListLicenseObjectsAsync(Guid licenseId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<MediaDeleteFailure>> DeleteObjectsAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<MediaDeleteFailure>>([]);
    }

    /// <summary>Komut kancası: <c>UPDATE [Shoppers]</c> taşıyan komutta ilk <paramref name="times"/> kez <c>SqlException(1205)</c>
    /// fırlatır, komut sunucuya gitmez; EF onu gerçeğiyle aynı biçimde sarar (<c>BankDecisionDeadlockRelationalTests</c>'in kalıbı).</summary>
    private sealed class ShopperUpdateDeadlock(int times) : DbCommandInterceptor
    {
        private int _left = times;
        private int _injected;

        public int Injected => Volatile.Read(ref _injected);

        private void ThrowIfDue(DbCommand command)
        {
            if (!command.CommandText.Contains("UPDATE [Shoppers]", StringComparison.Ordinal)) return;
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

    private static ShopperPurgeService Service(LicenseDbContext db, bool scrubOrderText = false,
        IShopperPaymentStorage? storage = null)
        => new(db, storage ?? new StubShopperPaymentStorage(),
            Options.Create(new SalesSyncOptions { ScrubOrderTextOnPurge = scrubOrderText }),
            NullLogger<ShopperPurgeService>.Instance);

    private LicenseDbContext NewDb(IInterceptor? interceptor)
    {
        var opt = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptor is not null) opt.AddInterceptors(interceptor);
        return new LicenseDbContext(opt.Options);
    }
}
