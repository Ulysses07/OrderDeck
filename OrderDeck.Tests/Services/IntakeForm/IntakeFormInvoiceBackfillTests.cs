using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using OrderDeck.App.Services.IntakeForm;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Services.IntakeForm;

/// <summary>
/// Tek seferlik fatura yetişmesi (spec 2026-12-23 §8; plan Görev 9, <see cref="IntakeFormSyncService.BackfillInvoiceBlocksOnceAsync"/>):
/// bu özellikten önceki sürüm Kurumsal formun fatura alanlarını bilmeden uyguladı ve form imlecini formun ötesine taşıdı. Yeni
/// sürüm bütün form kayıtlarını bir kez baştan okur, bloğu formun var olan kimlik satırlarına formun damgasıyla yazar. Düzenek
/// <see cref="IntakeFormSyncServiceTests"/>'inki: sahte API, varsayılan olarak oynatma bitmiş (damgalı kip) ve izleyicisiz (akış
/// beklenmez); U14 bağlantısının testleri izleyiciyi ve oynatmanın durumunu kendisi verir.
/// </summary>
public sealed class IntakeFormInvoiceBackfillTests
{
    /// <summary>İşleme anı formlardan bir gün sonra (yalnız oynatmanın T0'ı ve akış bekleme süresi okur).</summary>
    private sealed class FakeClock : IClock
    {
        public long UnixNow() => At.AddDays(1).ToUnixTimeSeconds();
    }

    private sealed class StubLicenseProvider(string key) : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey => key;
    }

    private const string MarkerName = "intake-invoice-backfill";
    private const string FormCursorName = "intake-form-in";
    private const string ReplayMarkerName = "intake-form-replay";

    private const string Title = "Örnek Tekstil Ltd. Şti.";
    private const string TaxOffice = "Kadıköy";
    private const string FullName = "Örnek Müşteri";
    private const string IgHandle = "ornek_hesap";
    private const string TtHandle = "ornekhesap";

    private static readonly string Lisans = $"lisans-{Guid.NewGuid():N}";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset At = new(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);

    private sealed record Fx(
        IntakeFormSyncService Svc, CustomerRepository Repo, SyncCursorRepository Cursors, FakeHttpMessageHandler Http,
        CapturingLogger<IntakeFormSyncService> Log, InMemorySqlite Db) : IDisposable
    {
        public void Dispose() => Db.Dispose();
    }

    /// <param name="tracker">Müşteri akışının durum izleyicisi; boşsa akış beklenmez.</param>
    /// <param name="replayDone">Oynatma bitti (damgalı kip); değilse oynatma işareti ve form imleci yok: taze bilgisayarın ilk
    /// oynatması.</param>
    private static Fx Build(Func<HttpRequestMessage, HttpResponseMessage> responder, SyncStatusTracker? tracker = null,
        bool replayDone = true)
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CustomerRepository(db);
        var cursors = new SyncCursorRepository(db);
        // Oynatma bitti: formlar damgalı kipte (taze bilgisayarın doldurma kipi depo testlerinde).
        if (replayDone) cursors.Upsert(ReplayMarkerName, Lisans, seq: 2);
        var http = new FakeHttpMessageHandler(responder);
        var api = new LicenseApiClient(new HttpClient(http) { BaseAddress = new Uri("https://test.local") }, new LicenseTokenStore());
        var log = new CapturingLogger<IntakeFormSyncService>();
        var svc = new IntakeFormSyncService(api, repo, cursors, new StubLicenseProvider(Lisans), new FakeClock(), log, tracker);
        return new Fx(svc, repo, cursors, http, log, db);
    }

    /// <summary>Kurumsal form: ayrı fatura adresi, e-fatura beyanlı. Vergi no yoksa (Bireysel) fatura alanları boş.</summary>
    private static IntakeFormSubmissionDto Form(DateTimeOffset at, string? vkn, string instagram, string? tiktok = null) => new(
        Guid.NewGuid(), instagram, FullName, "Kargo Sk. 3", null, at,
        InstagramUsername: instagram, TikTokUsername: tiktok,
        InvoiceTitle: vkn is null ? null : Title, InvoiceTaxNumber: vkn, InvoiceTaxOffice: vkn is null ? null : TaxOffice,
        InvoiceEInvoiceDeclared: vkn is null ? null : true, InvoiceAddressSameAsShipping: vkn is null ? null : false,
        InvoiceCity: vkn is null ? null : "İzmir", InvoiceDistrict: vkn is null ? null : "Konak",
        InvoiceAddress: vkn is null ? null : "Atatürk Cd. 1");

    private static InvoiceBlock BlockOf(string vkn) => new(
        Title, vkn, TaxOffice, EInvoiceDeclared: true, AddressSameAsShipping: false,
        City: "İzmir", District: "Konak", Address: "Atatürk Cd. 1");

    private static HttpResponseMessage Page(params IntakeFormSubmissionDto[] forms)
        => FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(forms, Web));

    /// <summary>Formu bloğu bilmeden uygulamış önceki sürüm: kimlik satırları açılır ve gruplanır, blok yazılmaz.</summary>
    private static void AppliedByPreviousVersion(Fx fx, IntakeFormSubmissionDto form)
    {
        var identities = new List<(string Platform, string Username, string? PreferredDisplayName)>
            { ("instagram", form.InstagramUsername!, null) };
        if (form.TikTokUsername is { } tiktok) identities.Add(("tiktok", tiktok, null));
        fx.Repo.UpsertPersonFromIntake(identities, form.FullName, form.Address, form.Phone, form.Email, form.Tckn,
            form.WhatsAppConsent, form.SmsConsent, nowUnix: 1000, formId: form.Id,
            submittedAtMs: form.SubmittedAt.ToUnixTimeMilliseconds(), invoice: null);
    }

    /// <summary>Sohbetten açılmış, bloksuz satır.</summary>
    private static string Chat(Fx fx, string platform, string username)
    {
        var id = Guid.NewGuid().ToString("N");
        fx.Repo.Insert(new Customer(id, platform, username, DisplayName: username, AvatarUrl: null,
            FirstSeenAt: 1, LastSeenAt: 1, IsBlacklisted: false, BlacklistReason: null, Notes: null,
            TotalLabelsPrinted: 0, TotalAmount: 0m, BlacklistedAt: null, Address: null, Phone: null));
        return id;
    }

    private static string IdOf(Fx fx, string platform, string username) => fx.Repo.FindByPlatformAndUsername(platform, username)!.Id;

    private static int CustomerRows(Fx fx)
    {
        using var c = fx.Db.Open();
        return c.ExecuteScalar<int>("SELECT COUNT(*) FROM Customer");
    }

    private static long? Seq(Fx fx) => fx.Cursors.Get(MarkerName, Lisans)?.Seq;

    /// <summary>Tam sayfa (100 form, sayfa boyu): yetişme bir sonraki sayfayı ister.</summary>
    private static IntakeFormSubmissionDto[] FullPage(string? vkn)
        => Enumerable.Range(0, 100).Select(i => Form(At.AddSeconds(i), vkn, $"ornek_{i}")).ToArray();

    [Fact]
    public async Task Eski_surumun_gectigi_formun_blogu_kimlik_satirlarina_yazilir_form_imleci_degismez()
    {
        var vkn = TestVkn.NewValid();
        var form = Form(At, vkn, IgHandle, TtHandle);
        using var fx = Build(_ => Page(form));
        AppliedByPreviousVersion(fx, form);
        var formCursor = (UpdatedAt: At.AddHours(1), LastId: Guid.NewGuid());          // form senkronu formun ötesinde
        fx.Cursors.Upsert(FormCursorName, Lisans, updatedAt: formCursor.UpdatedAt, lastId: formCursor.LastId);
        foreach (var (platform, handle) in new[] { ("instagram", IgHandle), ("tiktok", TtHandle) })
            fx.Repo.FindByPlatformAndUsername(platform, handle)!.Invoice.Should().BeNull("ön koşul: önceki sürüm bloğu yazmadı");

        (await fx.Svc.BackfillInvoiceBlocksOnceAsync()).Should().Be(2);

        foreach (var (platform, handle) in new[] { ("instagram", IgHandle), ("tiktok", TtHandle) })
        {
            var c = fx.Repo.FindByPlatformAndUsername(platform, handle)!;
            c.Invoice.Should().Be(BlockOf(vkn), $"{platform}: bloğu formun kimlik satırlarına bütün yazılır");
            c.InvoiceChangedAt.Should().Be(At.ToUnixTimeMilliseconds(), "damga formun gönderim anı");
        }
        fx.Http.Requests[0].RequestUri!.Query.Should().NotContain("since=", "form imlecinden bağımsız, baştan okunur");
        var cursor = fx.Cursors.Get(FormCursorName, Lisans)!;
        cursor.UpdatedAt.Should().Be(formCursor.UpdatedAt, "form imleci değişmez");
        cursor.LastId.Should().Be(formCursor.LastId, "form imleci değişmez");
        fx.Cursors.Get(ReplayMarkerName, Lisans)!.Seq.Should().Be(2, "oynatma işareti değişmez");
        Seq(fx).Should().Be(1, "kısa sayfa: yetişme bitti");
    }

    [Fact]
    public async Task Bittikten_sonra_bir_daha_istek_atmaz()
    {
        using var fx = Build(_ => Page(Form(At, TestVkn.NewValid(), IgHandle)));     // kısa sayfa: ilk turda biter

        await fx.Svc.BackfillInvoiceBlocksOnceAsync();
        fx.Http.Requests.Should().HaveCount(1);
        Seq(fx).Should().Be(1);

        (await fx.Svc.BackfillInvoiceBlocksOnceAsync()).Should().Be(0);

        fx.Http.Requests.Should().HaveCount(1, "işaret yazıldı: her turda çağrılan yetişme sunucuya bir daha gitmez");
    }

    [Fact]
    public async Task Hiz_sinirinda_kaldigi_yerden_surer_isaret_yazilmaz()
    {
        var first = FullPage(TestVkn.NewValid());
        var calls = 0;
        using var fx = Build(_ => ++calls switch
        {
            1 => Page(first),
            2 => FakeHttpMessageHandler.Empty(429),
            _ => Page(),
        });

        await fx.Svc.BackfillInvoiceBlocksOnceAsync();

        fx.Http.Requests.Should().HaveCount(2, "429 turu durdurur, kalan sayfalar denenmez");
        var marker = fx.Cursors.Get(MarkerName, Lisans)!;
        (marker.Seq ?? 0).Should().BeLessThan(1, "iş yarım: 'bitti' yazılmaz");
        marker.UpdatedAt.Should().Be(first[^1].SubmittedAt, "429'dan önceki sayfanın konumu işaret satırında");
        marker.LastId.Should().Be(first[^1].Id);

        await fx.Svc.BackfillInvoiceBlocksOnceAsync();

        fx.Http.Requests[2].RequestUri!.Query.Should().Contain($"sinceId={first[^1].Id}", "sonraki tur kaldığı yerden sürer");
        Seq(fx).Should().Be(1);
    }

    [Fact]
    public async Task Kaldirilmis_blogu_eski_formla_geri_getirmez()
    {
        // Review Focus 4. Kişinin bloğu formdan SONRA kaldırıldı ("Şirket faturasını kaldır": damgalı boş, damga formdan yeni);
        // yetişme eski formu yeniden okur ama bloğu geri getirmez. Aynı sayfadaki öbür kişinin bloksuz satırı yazılır: yetişme
        // formları gerçekten uyguladı.
        var removedVkn = TestVkn.NewValid();
        var otherVkn = TestVkn.NewValid();
        var removedForm = Form(At, removedVkn, IgHandle, TtHandle);
        var otherForm = Form(At.AddMinutes(1), otherVkn, "baska_hesap");
        using var fx = Build(_ => Page(removedForm, otherForm));
        AppliedByPreviousVersion(fx, removedForm);
        var rows = new[] { IdOf(fx, "instagram", IgHandle), IdOf(fx, "tiktok", TtHandle) };
        var removedAt = At.AddHours(1).ToUnixTimeMilliseconds();
        fx.Repo.TryClearInvoiceForPerson(rows[0], rows.Select(id => (id, (long?)null)).ToList(), removedAt)
            .Should().BeTrue("ön koşul: kişinin bloğu kaldırıldı");
        var other = Chat(fx, "instagram", "baska_hesap");

        (await fx.Svc.BackfillInvoiceBlocksOnceAsync()).Should().Be(1);

        foreach (var id in rows)
        {
            var c = fx.Repo.GetById(id)!;
            c.Invoice.Should().BeNull("kaldırma formdan yeni: eski form bloğu geri getirmez");
            c.InvoiceChangedAt.Should().Be(removedAt);
        }
        fx.Repo.GetById(other)!.Invoice.Should().Be(BlockOf(otherVkn));
    }

    [Fact]
    public async Task Yerelde_olmayan_kimlik_icin_satir_acmaz()
    {
        // Yetişme yalnız var olan satıra yazar. Satır açmak, gruplamak ve kara liste yaymak form senkronunun işi; formun öbür
        // birimleri burada yok.
        var vkn = TestVkn.NewValid();
        using var fx = Build(_ => Page(Form(At, vkn, IgHandle, TtHandle)));
        var ig = Chat(fx, "instagram", IgHandle);
        var rowsBefore = CustomerRows(fx);

        (await fx.Svc.BackfillInvoiceBlocksOnceAsync()).Should().Be(1);

        fx.Repo.GetById(ig)!.Invoice.Should().Be(BlockOf(vkn));
        fx.Repo.GetById(ig)!.GroupId.Should().BeNull("yetişme gruplamaz");
        fx.Repo.FindByPlatformAndUsername("tiktok", TtHandle).Should().BeNull("yerelde olmayan kimlik için satır açılmaz");
        CustomerRows(fx).Should().Be(rowsBefore);
    }

    [Fact]
    public async Task Yetisme_gunluge_fatura_bilgisi_yazmaz()
    {
        // Vergi no kişisel veri gibi işlenir (spec §6, §10): günlükte yalnız sayılar. Tam sayfa uygulanır (bir satıra blok
        // yazılır), sonraki istek 429; ikinci tur boş sayfayla biter.
        var vkn = TestVkn.NewValid();
        var first = FullPage(vkn);
        var calls = 0;
        using var fx = Build(_ => ++calls switch
        {
            1 => Page(first),
            2 => FakeHttpMessageHandler.Empty(429),
            _ => Page(),
        });
        var row = Chat(fx, "instagram", first[0].InstagramUsername!);

        await fx.Svc.BackfillInvoiceBlocksOnceAsync();
        await fx.Svc.BackfillInvoiceBlocksOnceAsync();

        fx.Repo.GetById(row)!.Invoice.Should().Be(BlockOf(vkn), "ön koşul: sayfa uygulandı");
        fx.Log.Entries.Should().Contain(e => e.Level == LogLevel.Information && e.Message.Contains("429"),
            "ön koşul: hız sınırı satırı yazıldı");
        fx.Log.Entries.Should().Contain(e => e.Level == LogLevel.Information && e.Message.Contains("tamamlandı"),
            "ön koşul: tamamlanma satırı yazıldı");
        foreach (var entry in fx.Log.Entries)
            entry.Full.Should().NotContain(Title).And.NotContain(vkn).And.NotContain(TaxOffice);
    }

    // ── U14 bağlantısı (F3 incelemesi T9 K3; ad backfill'inin karşılığı IntakeFormReplayTests'te) ──

    [Fact]
    public async Task Ilk_tam_musteri_akisindan_once_istek_atmaz_isaret_yazmaz_yetisince_kosar()
    {
        // Yetişme de bu süreçteki ilk tam müşteri akışını bekler: önce sunucu gerçeği iner (başka bilgisayarın, bu bilgisayar
        // eski sürümdeyken yaptığı kaldırma dahil; Review Focus 4). Beklerken hiçbir şey uygulanmaz, "bitti" yazılmaz: arka
        // plan işi sonraki turda yeniden dener.
        var vkn = TestVkn.NewValid();
        var tracker = new SyncStatusTracker();
        using var fx = Build(_ => Page(Form(At, vkn, IgHandle)), tracker);
        var row = Chat(fx, "instagram", IgHandle);

        (await fx.Svc.BackfillInvoiceBlocksOnceAsync()).Should().Be(0);

        fx.Http.Requests.Should().BeEmpty("önce sunucu gerçeği iner");
        fx.Cursors.Get(MarkerName, Lisans).Should().BeNull("beklerken işaret yazılmaz");
        fx.Repo.GetById(row)!.Invoice.Should().BeNull();

        tracker.MarkPullSucceeded(DateTimeOffset.UtcNow, Lisans);
        (await fx.Svc.BackfillInvoiceBlocksOnceAsync()).Should().Be(1);

        fx.Repo.GetById(row)!.Invoice.Should().Be(BlockOf(vkn));
        Seq(fx).Should().Be(1);
    }

    [Fact]
    public async Task Oynatma_surerken_eski_formun_blogu_doldurma_kipinde_yazilir_damga_yazilmaz()
    {
        // Taze bilgisayarın ilk tam oynatması sürerken (oynatma işareti ve form imleci yok) oynatmanın başlangıcından önce
        // gönderilmiş formun bloğu doldurma kipinde: yalnız boş ve damgasız bloğa, damga yazılmaz (U14). Kip sabit değil,
        // oynatmanın durumundan: oynatma bittiyse damgalı (Eski_surumun_gectigi_formun_blogu_kimlik_satirlarina_yazilir_...).
        var vkn = TestVkn.NewValid();
        var tracker = new SyncStatusTracker();
        tracker.MarkPullSucceeded(DateTimeOffset.UtcNow, Lisans);
        using var fx = Build(_ => Page(Form(At, vkn, IgHandle)), tracker, replayDone: false);
        var row = Chat(fx, "instagram", IgHandle);

        (await fx.Svc.BackfillInvoiceBlocksOnceAsync()).Should().Be(1);

        fx.Cursors.Get(ReplayMarkerName, Lisans)!.Seq.Should().Be(1, "ön koşul: oynatma sürüyor, form oynatmanın başlangıcından önce");
        var c = fx.Repo.GetById(row)!;
        c.Invoice.Should().Be(BlockOf(vkn), "boş ve damgasız blok doldurulur");
        c.InvoiceChangedAt.Should().BeNull("doldurma kipi damga yazmaz");
        Seq(fx).Should().Be(1);
    }
}
