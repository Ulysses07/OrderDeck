using FluentAssertions;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using Xunit;
using static OrderDeck.Tests.Sync.SalesEditTestBed;

namespace OrderDeck.Tests.Sync;

/// <summary>
/// Düzenleme yönlendiricisi (spec 2026-10-13 §5.3, §5.2 devir kapısı, §5.6 yeniden baskı, §5.7, §5.8, §8.4-2; W2-05).
/// Mod Off'ta her kombinasyon bugünkü yerel yol: kapı yok, ağ yok. Mod On'da etiket başına: canlı kendi yayını yerel,
/// ilk yetişmeden önce devri bilinmeyen kendi bitmiş yayını kapalı, sonra kapılı yerel, devredilmiş yayın komut,
/// çevrimdışı ya da uç yoksa kullanılamaz. Karışık seçim bölünür. Sunucu <see cref="FakeSalesServer"/>.
/// </summary>
public sealed class SalesEditRouterTests : IDisposable
{
    private readonly SalesEditTestBed _bed = new();

    public void Dispose() => _bed.Dispose();

    private string Customer() => Guid.NewGuid().ToString("N");

    // ── mod Off: her kombinasyon yerel, kapı ve ağ yok ────────────────────

    public static IEnumerable<object[]> AllCombinations()
    {
        foreach (var authority in new[] { StreamSessionAuthority.Local, StreamSessionAuthority.Server })
        foreach (var ended in new[] { false, true })
        foreach (var released in new[] { false, true })
        foreach (var caughtUp in new[] { false, true })
        foreach (var online in new[] { false, true })
            yield return [authority, ended, released, caughtUp, online];
    }

    [Theory]
    [MemberData(nameof(AllCombinations))]
    public async Task Mod_Offta_her_kombinasyon_yerel_kapiya_ve_aga_dokunmaz(
        string authority, bool ended, bool released, bool caughtUp, bool online)
    {
        _bed.ModeOff(caughtUp);
        _bed.Online = online;
        var session = _bed.LocalSession(ended, released ? 950 : null, authority);
        var label = _bed.LocalLabel(session, Customer());
        using var held = await _bed.Gate.EnterAsync(session);

        var decisions = _bed.Router.Route([label]);

        decisions.Should().ContainSingle().Which.Route.Should().Be(SalesEditRoute.Local);
        _bed.Router.EditBlockedReason([label]).Should().BeNull();
        _bed.Gate.EntryCount.Should().Be(1, "yalnız testin tuttuğu kilit");
        _bed.HttpCount.Should().Be(0);
    }

    [Fact]
    public async Task Mod_Offta_islemler_bugunku_yerel_cagri_kapi_tutulsa_da_yazar_ve_hic_istek_gitmez()
    {
        // En kötü kombinasyon: kendi bitmiş yayını, devri bilinmiyor, ilk yetişme yok, kapı başkasında.
        _bed.ModeOff();
        var session = _bed.LocalSession(ended: true);
        var customer = Customer();
        var label = _bed.LocalLabel(session, customer);
        var backup = _bed.LocalLabel(session, customer, 80m, parentLabelId: label, tentative: true);
        using var held = await _bed.Gate.EnterAsync(session);

        var cancel = await _bed.Router.CancelAsync([label], CancelReasonCodes.Customer);
        cancel.Applied.Should().Equal(label);
        cancel.HasProblems.Should().BeFalse();
        _bed.Local(label).CancelledAt.Should().NotBeNull();
        _bed.Local(label).SyncedAt.Should().BeNull("bugünkü gibi push kuyruğuna girer");

        var uncancel = await _bed.Router.UncancelAsync([label]);
        uncancel.Applied.Should().Equal(label);
        _bed.Local(label).CancelledAt.Should().BeNull();

        var confirm = await _bed.Router.ConfirmBackupAsync(backup, 90m);
        confirm.Applied.Should().Equal(backup);
        _bed.Local(backup).IsTentativeBackup.Should().Be(0);
        _bed.Local(backup).Price.Should().Be(90m);

        var reprint = await _bed.Router.PrepareReprintAsync([label, backup]);
        reprint.Labels.Select(l => l.Id).Should().Equal(label, backup);
        reprint.FromCache.Should().BeFalse();
        reprint.CacheNote.Should().BeNull();

        _bed.HttpCount.Should().Be(0);
        _bed.Gate.EntryCount.Should().Be(1);
    }

    [Fact]
    public void Mod_Offta_islemler_eszamanli_tamamlanir()
    {
        // Mod Off'ta yerel yol bugünkü gibi çağıranın iş parçacığında, beklemeden biter (canlı yol ağı beklemez).
        _bed.ModeOff();
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), Customer());

        var task = _bed.Router.CancelAsync([label], CancelReasonCodes.Customer);

        task.IsCompletedSuccessfully.Should().BeTrue();
        _bed.Local(label).CancelledAt.Should().NotBeNull();
    }

    // ── mod On: yayın hâline göre yol ─────────────────────────────────────

    [Fact]
    public async Task Mod_Onda_canli_kendi_yayini_kapisiz_yerel()
    {
        _bed.ModeOn(caughtUp: false);
        var session = _bed.LocalSession(ended: false);
        var label = _bed.LocalLabel(session, Customer());
        using var held = await _bed.Gate.EnterAsync(session);

        _bed.Router.Route([label]).Single().Route.Should().Be(SalesEditRoute.Local);
        var result = await _bed.Router.CancelAsync([label], CancelReasonCodes.Customer);

        result.HasProblems.Should().BeFalse("canlı yayın devir kapısına hiç uğramaz");
        _bed.Local(label).CancelledAt.Should().NotBeNull();
        _bed.HttpCount.Should().Be(0);
    }

    [Fact]
    public async Task Mod_Onda_ilk_yetismeden_once_devri_bilinmeyen_kendi_bitmis_yayini_kapali()
    {
        _bed.ModeOn(caughtUp: false);
        var label = _bed.LocalLabel(_bed.LocalSession(ended: true), Customer());

        var decision = _bed.Router.Route([label]).Single();
        decision.Route.Should().Be(SalesEditRoute.Blocked);
        decision.Reason.Should().Be("Senkron açılıyor; birkaç dakika sonra tekrar dene.");

        var result = await _bed.Router.CancelAsync([label], CancelReasonCodes.Customer);
        result.Applied.Should().BeEmpty();
        result.ProblemText.Should().Be("Senkron açılıyor; birkaç dakika sonra tekrar dene.");
        _bed.Local(label).CancelledAt.Should().BeNull("yerel yazım push'ta K5 ile reddedilip kaybolurdu");
        _bed.HttpCount.Should().Be(0);
    }

    [Fact]
    public async Task Mod_Onda_ilk_yetismeden_sonra_kapanis_gonderimi_kilidi_tutarken_devir_metni_doner()
    {
        _bed.ModeOn();
        var session = _bed.LocalSession(ended: true);
        var label = _bed.LocalLabel(session, Customer());
        _bed.Router.Route([label]).Single().Route.Should().Be(SalesEditRoute.LocalGated);

        var push = await _bed.Gate.EnterAsync(session);   // kapanış gönderimi "boş mu" okumasıyla yanıt arasında
        var refused = await _bed.Router.CancelAsync([label], CancelReasonCodes.Customer);
        push.Dispose();

        refused.ProblemText.Should().Be("Yayın sunucuya devrediliyor; birkaç saniye sonra tekrar dene.");
        refused.Problems.Single().LabelIds.Should().Equal(label);
        _bed.Local(label).CancelledAt.Should().BeNull();

        var accepted = await _bed.Router.CancelAsync([label], CancelReasonCodes.Customer);
        accepted.HasProblems.Should().BeFalse();
        _bed.Local(label).CancelledAt.Should().NotBeNull();
        _bed.Gate.EntryCount.Should().Be(0, "kilit yazımdan sonra bırakılır");
        _bed.HttpCount.Should().Be(0);
    }

    [Fact]
    public void Mod_Onda_force_end_ile_devri_gorulmus_ama_yerelde_yeni_bitmis_yayin_kapili_yerel()
    {
        // §5.4: aktifken force-end gördü (ReleasedAt saklandı, Authority yerel); operatör yayını bitirdi, kapanış
        // gönderimi henüz dönmedi. Sahibin push'u K2 ile yargılanır (K5 istisnası): yerel düzenleme kapıyla.
        _bed.ModeOn(caughtUp: false);
        var label = _bed.LocalLabel(_bed.LocalSession(ended: true, releasedAt: 950), Customer());

        _bed.Router.Route([label]).Single().Route.Should().Be(SalesEditRoute.LocalGated);
    }

    [Fact]
    public async Task Mod_Onda_devredilmis_yayin_tek_iptal_komutu_gonderir_beklenen_surum_sunucunun_ve_yerel_satir_yanittan()
    {
        _bed.ModeOn();
        var (_, _, order) = await _bed.RemoteLabelAsync();
        var before = _bed.Local(order);
        before.ServerVersion.Should().Be(1);

        _bed.Router.Route([N(order)]).Single().Route.Should().Be(SalesEditRoute.Command);
        var result = await _bed.Router.CancelAsync([N(order)], CancelReasonCodes.Customer);

        result.HasProblems.Should().BeFalse();
        result.Applied.Should().Equal(N(order));
        result.ChangedLabelIds.Should().Contain(N(order));
        var call = _bed.Server.CommandCalls.Should().ContainSingle().Subject.Command;
        call.Kind.Should().Be("cancel");
        call.Expected!.Single()!.Version.Should().Be(1, "beklenen sürüm yerel ServerVersion");
        var after = _bed.Local(order);
        after.CancelledAt.Should().NotBeNull("yerel ayna yanıtın satırından");
        after.ServerVersion.Should().Be(2);
        after.SyncedAt.Should().Be(before.SyncedAt, "yanıt gönderim kuyruğuna girmez (DM8)");
        after.Revision.Should().Be(before.Revision);
    }

    [Fact]
    public async Task Mod_Onda_cevrimdisiyken_devredilmis_yayin_kullanilamaz_arac_ipucuyla_ve_istek_gitmez()
    {
        _bed.ModeOn();
        var (_, _, order) = await _bed.RemoteLabelAsync();
        _bed.Online = false;
        var http = _bed.HttpCount;

        var decision = _bed.Router.Route([N(order)]).Single();
        decision.Route.Should().Be(SalesEditRoute.Unavailable);
        decision.Reason.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli");
        _bed.Router.EditBlockedReason([N(order)]).Should().Be("Bu değişiklik için sunucu bağlantısı gerekli");
        _bed.Router.ServerUnavailableReason.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli");

        var result = await _bed.Router.CancelAsync([N(order)], CancelReasonCodes.Customer);

        result.ProblemText.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli.");
        _bed.Local(order).CancelledAt.Should().BeNull();
        _bed.HttpCount.Should().Be(http);
    }

    [Fact]
    public async Task Komutun_ag_hatasi_baglantiyi_cevrimdisi_yapar()
    {
        _bed.ModeOn();
        var (_, _, order) = await _bed.RemoteLabelAsync();
        _bed.Server.Offline = true;

        var result = await _bed.Router.CancelAsync([N(order)], CancelReasonCodes.Customer);

        result.ProblemText.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli.");
        _bed.Router.Route([N(order)]).Single().Route.Should().Be(SalesEditRoute.Unavailable,
            "son state taze olsa da komut ağa takıldı (sonraki başarılı state'e kadar)");
    }

    [Fact]
    public async Task Komut_ucu_yoksa_bir_sure_kullanilamaz_metniyle()
    {
        _bed.ModeOn();
        var (_, _, order) = await _bed.RemoteLabelAsync();
        _bed.Server.EnqueueStatus(FakeSalesServer.Commands, 404);

        var result = await _bed.Router.CancelAsync([N(order)], CancelReasonCodes.Customer);

        result.ProblemText.Should().Be("Sunucu güncelleniyor; biraz sonra tekrar dene.");
        var decision = _bed.Router.Route([N(order)]).Single();
        decision.Route.Should().Be(SalesEditRoute.Unavailable);
        decision.Reason.Should().Be("Sunucu güncelleniyor; biraz sonra tekrar dene.");
    }

    [Fact]
    public async Task Session_live_reddi_satir_ici_metne_doner()
    {
        _bed.ModeOn();
        var (_, _, order) = await _bed.RemoteLabelAsync();
        var lastSeen = DateTimeOffset.UtcNow.AddMinutes(-2);
        _bed.Server.EnqueueProblem(FakeSalesServer.Commands, 409, "session-live",
            new Dictionary<string, object?> { ["machine"] = "PC-A", ["ownerLastSeenAt"] = lastSeen });

        var result = await _bed.Router.CancelAsync([N(order)], CancelReasonCodes.Customer);

        result.ProblemText.Should().Be($"Bu yayın PC-A'da canlı (son sinyal {SalesCommandMessages.Clock(lastSeen)}).");
        _bed.Local(order).CancelledAt.Should().BeNull();
    }

    [Fact]
    public async Task Karisik_secim_bolunur_bir_yerel_yazim_ve_bir_komut()
    {
        _bed.ModeOn();
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var local = _bed.LocalLabel(_bed.LocalSession(ended: true), N(customer));
        var localBefore = _bed.Local(local);

        var result = await _bed.Router.CancelAsync([local, N(order)], CancelReasonCodes.Customer);

        result.HasProblems.Should().BeFalse();
        result.Applied.Should().BeEquivalentTo([local, N(order)]);
        var call = _bed.Server.CommandCalls.Should().ContainSingle().Subject.Command;
        call.Payload!.Value.GetProperty("items").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(order);
        _bed.Local(local).CancelledAt.Should().NotBeNull();
        _bed.Local(local).Revision.Should().Be(localBefore.Revision + 1, "yerel yazım bir kez, push kuyruğuna");
        _bed.Local(N(order)).CancelledAt.Should().NotBeNull();
        _bed.Router.EditBlockedReason([local, N(order)]).Should().BeNull();
    }

    [Fact]
    public async Task Karisik_secimde_cevrimdisi_kisim_sayisiyla_birlesik_metinde()
    {
        _bed.ModeOn();
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var local = _bed.LocalLabel(_bed.LocalSession(ended: false), N(customer));
        _bed.Online = false;

        var result = await _bed.Router.CancelAsync([local, N(order)], CancelReasonCodes.Customer);

        result.Applied.Should().Equal(local);
        result.ProblemText.Should().Be("1 etiket değiştirilemedi: Bu değişiklik için sunucu bağlantısı gerekli.");
        _bed.Router.EditBlockedReason([local, N(order)]).Should().BeNull("karışık seçim etkin kalır, bölünür");
        _bed.Server.CommandCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Sunucunun_tavanini_asan_toplu_secim_parca_parca_komutla_gider()
    {
        _bed.ModeOn();
        var session = _bed.RemoteSession();
        var customer = _bed.RemoteCustomer();
        var ids = Enumerable.Range(0, 501).Select(_ => _bed.RemoteOrder(session, customer).ToString("N")).ToList();
        await _bed.PullAsync();

        var reprint = await _bed.Router.PrepareReprintAsync(ids);
        var cancel = await _bed.Router.CancelAsync(ids, "musteri");

        reprint.Error.Should().BeNull("tek komut 500'ü aşsaydı 400 alırdı");
        reprint.Labels.Should().HaveCount(501);
        cancel.Problems.Should().BeEmpty();
        cancel.Applied.Should().HaveCount(501);
        _bed.Local(ids[^1]).CancelledAt.Should().NotBeNull();
        _bed.Server.CommandCalls.Select(c => (c.Command.Kind, ItemCount(c.Command))).Should().Equal(
            [("reprint", 500), ("reprint", 1), ("cancel", 500), ("cancel", 1)]);
    }

    private static int ItemCount(FakeSalesServer.CommandBody command)
    {
        var payload = command.Payload!.Value;
        return (payload.TryGetProperty("items", out var items) ? items : payload.GetProperty("orderIds")).GetArrayLength();
    }

    [Fact]
    public async Task Tavani_asan_baska_bilgisayarin_kagidi_parca_parca_ayni_basisla_isaretlenir()
    {
        _bed.ModeOn();
        var session = _bed.RemoteSession();
        var customer = _bed.RemoteCustomer();
        var ids = Enumerable.Range(0, 501)
            .Select(_ => _bed.RemoteOrder(session, customer, printed: false).ToString("N")).ToList();
        await _bed.PullAsync();

        var mark = await _bed.Router.MarkPrintedAsync(ids);
        // Y11: başka bilgisayarın satırı da bekleyen komut; anlık gönderim bütçesi (3 sn) yük altında aşılabilir —
        // kalan parçalar kuyrukta, tur götürür.
        await _bed.Sender.FlushAsync(CancellationToken.None);

        mark.Notices.Should().BeEmpty("tek komut 500'ü aşsaydı 400 alırdı");
        mark.Marked.Concat(mark.Pending).Should().BeEquivalentTo(ids, "her satır işaretli ya da örtülü");
        _bed.Pending.List().Should().BeEmpty();
        var calls = _bed.Server.CommandCalls.Select(c => c.Command).ToList();
        calls.Select(c => (c.Kind, ItemCount(c))).Should().Equal([("mark-printed", 500), ("mark-printed", 1)]);
        calls.Select(c => c.Payload!.Value.GetProperty("batchId").GetString()).Distinct().Should().ContainSingle();
        _bed.LabelRepo.GetById(ids[^1])!.PrintedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Tavani_asan_secimde_ilk_parcanin_sonucu_bilinmezse_sonrakiler_gonderilmez_ayni_sebeple_sorun()
    {
        _bed.ModeOn();
        var session = _bed.RemoteSession();
        var customer = _bed.RemoteCustomer();
        var ids = Enumerable.Range(0, 501).Select(_ => _bed.RemoteOrder(session, customer).ToString("N")).ToList();
        await _bed.PullAsync();
        _bed.Server.EnqueueStatus(FakeSalesServer.Commands, 503);

        var cancel = await _bed.Router.CancelAsync(ids, "musteri");

        _bed.Server.CommandCalls.Should().ContainSingle("sonucu bilinmeyen parçadan sonrası gönderilmez");
        cancel.Applied.Should().BeEmpty();
        cancel.Problems.Should().ContainSingle("iki parça aynı sebeple").Which.LabelIds.Should().HaveCount(501);
        _bed.Local(ids[^1]).CancelledAt.Should().BeNull();
    }

    [Fact]
    public async Task Iptali_geri_alma_ve_yedek_onayi_komutla()
    {
        _bed.ModeOn();
        var session = _bed.RemoteSession();
        var customer = _bed.RemoteCustomer();
        var cancelled = _bed.RemoteOrder(session, customer, cancelled: true);
        var backup = _bed.RemoteOrder(session, customer, 120m, tentative: true, parent: cancelled);
        await _bed.PullAsync();

        var uncancel = await _bed.Router.UncancelAsync([N(cancelled)]);
        var confirm = await _bed.Router.ConfirmBackupAsync(N(backup), 110m);

        uncancel.HasProblems.Should().BeFalse();
        confirm.HasProblems.Should().BeFalse();
        _bed.Server.CommandCalls.Select(c => c.Command.Kind).Should().Equal("uncancel", "confirm-backup");
        _bed.Local(cancelled).CancelledAt.Should().BeNull();
        _bed.Local(backup).IsTentativeBackup.Should().Be(0);
        _bed.Local(backup).Price.Should().Be(110m);
    }

    // ── bağlantı ölçüsü ───────────────────────────────────────────────────

    [Fact]
    public void Baglanti_son_state_iki_tur_icinde_ve_bu_lisansinsa_cevrimici()
    {
        var now = DateTimeOffset.UtcNow;
        SalesStateSnapshot? state = new("lisans-a", 1, null, null, [], 15, [], now);
        var key = "lisans-a";
        var connectivity = new SalesConnectivity(() => state, () => key, () => now);

        connectivity.IsOnline.Should().BeTrue();
        connectivity.UnavailableReason.Should().BeNull();

        now += TimeSpan.FromSeconds(76);
        connectivity.IsOnline.Should().BeFalse("iki turdan eski state");
        connectivity.UnavailableReason.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli");

        state = state with { ReceivedAt = now };
        connectivity.IsOnline.Should().BeTrue();
        key = "lisans-b";
        connectivity.IsOnline.Should().BeFalse("başka lisansın state'i sayılmaz");
    }

    [Fact]
    public void Baglanti_komutun_ag_hatasi_yeni_state_ya_da_sunucu_yanitina_kadar_cevrimdisi_404_bir_sure()
    {
        var now = DateTimeOffset.UtcNow;
        SalesStateSnapshot? state = new("lisans-a", 1, null, null, [], 15, [], now);
        var connectivity = new SalesConnectivity(() => state, () => "lisans-a", () => now);

        now += TimeSpan.FromSeconds(5);
        connectivity.Report(SalesCommandStatus.Offline);
        connectivity.IsOnline.Should().BeFalse();
        connectivity.Report(SalesCommandStatus.NotReady);
        connectivity.IsOnline.Should().BeFalse("istek gitmedi: ölçü değişmez");

        now += TimeSpan.FromSeconds(5);
        state = state with { ReceivedAt = now };
        connectivity.IsOnline.Should().BeTrue("hatadan sonra gelen state");

        connectivity.Report(SalesCommandStatus.Offline);
        connectivity.Report(SalesCommandStatus.Stale);
        connectivity.IsOnline.Should().BeTrue("sunucu yanıt verdi");

        connectivity.Report(SalesCommandStatus.EndpointMissing);
        connectivity.UnavailableReason.Should().Be("Sunucu güncelleniyor; biraz sonra tekrar dene.");
        now += TimeSpan.FromSeconds(61);
        state = state with { ReceivedAt = now };
        connectivity.UnavailableReason.Should().BeNull("uç bir süre sonra yeniden denenir");
    }

    // ── yeniden baskı (§5.6) ──────────────────────────────────────────────

    [Fact]
    public async Task Yeniden_baski_cevrimiciyken_sunucunun_guncel_satirlari_basilir()
    {
        _bed.ModeOn();
        var session = _bed.RemoteSession();
        var customer = _bed.RemoteCustomer();
        var kept = _bed.RemoteOrder(session, customer, 150m);
        var dropped = _bed.RemoteOrder(session, customer, 160m);
        await _bed.PullAsync();
        // Başka bilgisayar bu arada iptal etti ve fiyatı değiştirdi; akış henüz inmedi.
        _bed.Server.MutateOrder(dropped, o => o with { CancelledAt = DateTimeOffset.UtcNow, CancelReason = "musteri" });
        _bed.Server.MutateOrder(kept, o => o with { Price = 140m, PriceCorrectedAt = DateTimeOffset.UtcNow });

        var plan = await _bed.Router.PrepareReprintAsync([N(kept), N(dropped)]);

        plan.Error.Should().BeNull();
        plan.FromCache.Should().BeFalse();
        plan.Labels.Select(l => l.Id).Should().Equal(N(kept));
        plan.Labels.Single().Price.Should().Be(140m, "güncel fiyat");
        plan.CorrectionIds.Should().Contain(N(kept));
        _bed.Server.CommandCalls.Single().Command.Kind.Should().Be("reprint");
    }

    [Fact]
    public async Task Yeniden_baski_cevrimdisiyken_onbellekten_ve_son_esitleme_notuyla()
    {
        _bed.ModeOn();
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var local = _bed.LocalLabel(_bed.LocalSession(ended: true), N(customer));
        _bed.Online = false;
        var synced = DateTimeOffset.UtcNow.AddMinutes(-7);
        _bed.LastFeedSyncAt = synced;
        var http = _bed.HttpCount;

        var plan = await _bed.Router.PrepareReprintAsync([N(order), local]);

        plan.Labels.Select(l => l.Id).Should().Equal(N(order), local);
        plan.FromCache.Should().BeTrue();
        plan.CacheNote.Should().Be($"son eşitleme {SalesCommandMessages.Clock(synced)}");
        _bed.HttpCount.Should().Be(http);
    }

    [Fact]
    public async Task Yeniden_baskida_komut_aga_takilirsa_onbellekten_basilir()
    {
        _bed.ModeOn();
        var (_, _, order) = await _bed.RemoteLabelAsync();
        _bed.Server.Offline = true;

        var plan = await _bed.Router.PrepareReprintAsync([N(order)]);

        plan.Labels.Select(l => l.Id).Should().Equal(N(order));
        plan.FromCache.Should().BeTrue();
        plan.CacheNote.Should().Be("son eşitleme bilinmiyor");
    }

    [Fact]
    public async Task Yeniden_baski_yalniz_yerel_satirlarda_komut_gondermez()
    {
        _bed.ModeOn();
        var label = _bed.LocalLabel(_bed.LocalSession(ended: true), Customer());

        var plan = await _bed.Router.PrepareReprintAsync([label]);

        plan.Labels.Select(l => l.Id).Should().Equal(label);
        plan.FromCache.Should().BeFalse();
        _bed.Server.CommandCalls.Should().BeEmpty();
    }

    // ── yayın dışı satış (add-sale; plan 2026-12-18 W05) ──────────────────

    /// <summary>Sunucuda ve yerelde aynı müşteri; eksenli ürün (XL varyantı) ve eksensiz ürün.</summary>
    private (Guid Customer, Guid Shirt, Guid Xl, Guid Mug) SaleCatalog()
    {
        var customer = _bed.SaleCustomer();
        var shirt = Guid.NewGuid();
        var xl = Guid.NewGuid();
        _bed.Server.SeedSaleProduct(shirt, "SK-101", "Gömlek", new Dictionary<Guid, string> { [xl] = "XL" });
        var mug = Guid.NewGuid();
        _bed.Server.SeedSaleProduct(mug, "SK-202", "Kupa");
        return (customer, shirt, xl, mug);
    }

    private static SalesOffBroadcastSaleRequest SaleRequest(Guid customer, Guid shirt, Guid xl, Guid mug) =>
        new(N(customer),
        [
            new SalesOffBroadcastSaleLine(N(shirt), N(xl), 450m, false),
            new SalesOffBroadcastSaleLine(N(mug), null, 0m, true),
        ]);

    private static string IstanbulDay(DateTimeOffset at) =>
        DateOnly.FromDateTime(at.ToOffset(TimeSpan.FromHours(3)).DateTime)
            .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task YayinDisiSatis_KomutlaYazilir_YereleIner()
    {
        _bed.ModeOn();
        _bed.Server.OffBroadcastReady = true;
        var (customer, shirt, xl, mug) = SaleCatalog();
        _bed.Router.OffBroadcastSaleBlockedReason.Should().BeNull();
        var before = DateTimeOffset.UtcNow;

        var result = await _bed.Router.AddOffBroadcastSaleAsync(SaleRequest(customer, shirt, xl, mug));

        result.Error.Should().BeNull();
        result.Resend.Should().BeNull();
        var call = _bed.Server.CommandCalls.Should().ContainSingle().Subject.Command;
        call.Kind.Should().Be("add-sale");
        call.Expected.Should().BeEmpty("yeni satır ekler, var olan satırı yazmaz");
        var payload = call.Payload!.Value;
        payload.GetProperty("customerId").GetString().Should().Be(N(customer));
        var items = payload.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("productId").GetGuid()).Should().Equal(shirt, mug);
        items[0].GetProperty("productVariantId").GetGuid().Should().Be(xl);
        items[1].GetProperty("productVariantId").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        items.Select(i => i.GetProperty("price").GetDecimal()).Should().Equal(450m, 0m);
        items.Select(i => i.GetProperty("zeroPriceConfirmed").GetBoolean()).Should().Equal(false, true);
        var newIds = items.Select(i => i.GetProperty("newOrderId").GetGuid()).ToList();
        newIds.Should().OnlyHaveUniqueItems().And.NotContain(Guid.Empty);

        result.Added.Select(l => l.Id).Should().Equal(newIds.Select(N), "yanıtın satırları yerele indi");
        result.Added.Select(l => l.Price).Should().Equal(450m, 0m);
        result.Added.Select(l => l.Code).Should().Equal("SK-101", "SK-202");
        result.Added.Should().OnlyContain(l => l.CustomerId == N(customer) && l.PrintedAt == null && l.CancelledAt == null);
        var sessionId = result.Added.Select(l => l.SessionId).Distinct().Should().ContainSingle().Subject;
        var session = _bed.Sessions.GetById(sessionId)!;
        session.Origin.Should().Be(StreamSessionOrigin.Remote);
        session.Authority.Should().Be(StreamSessionAuthority.Server);
        session.OffBroadcastDay.Should().BeOneOf(IstanbulDay(before), IstanbulDay(DateTimeOffset.UtcNow));
        _bed.Server.OrdersOfSession(Guid.Parse(sessionId)).Should().HaveCount(2);
        _bed.LabelRepo.GetUnsynced().Should().BeEmpty("yanıt gönderim kuyruğuna girmez (DM8)");
        _bed.Router.Route(result.Added.Select(l => l.Id).ToList()).Should()
            .OnlyContain(d => d.Route == SalesEditRoute.Command, "satırların yazıcısı sunucu");
    }

    [Fact]
    public async Task SonucuBilinmeyen_AyniKimlikleYinelenir()
    {
        _bed.ModeOn();
        _bed.Server.OffBroadcastReady = true;
        var (customer, shirt, xl, mug) = SaleCatalog();
        var request = SaleRequest(customer, shirt, xl, mug);
        var other = new SalesOffBroadcastSaleRequest(N(customer), [new SalesOffBroadcastSaleLine(N(mug), null, 120m, false)]);
        _bed.Server.LoseNextResponse(FakeSalesServer.Commands);

        var lost = await _bed.Router.AddOffBroadcastSaleAsync(request);

        lost.Error.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli");
        lost.Added.Should().BeEmpty();
        lost.Resend.Should().NotBeNull("sonucu bilinmeyen niyet \"Tekrar dene\" için döner");
        var intent = lost.Resend!;
        _bed.Server.CommandLog(intent.CommandId)!.Applications.Should().Be(1, "sunucu satışı yazdı, yanıt kayboldu");

        // Sonuç bilinmeden aynı müşteriye başka satış yeni niyet açmaz: önce bilinmeyen niyet yinelenmeli.
        _bed.StateReceivedAt = DateTimeOffset.UtcNow.AddSeconds(1);   // yeni sales/state: yeniden çevrimiçi
        var refused = await _bed.Router.AddOffBroadcastSaleAsync(other);
        refused.Error.Should().Be("Önceki satışın sonucu bilinmiyor; önce Tekrar dene ile onu gönder.");
        refused.Resend.Should().Be(intent);
        _bed.Server.CommandCalls.Should().HaveCount(1, "yeni niyet gitmedi");

        // Aynı satış yeniden kaydedilir: saklanan niyet aynen gider (yanıtı yine kaybolur).
        _bed.Server.LoseNextResponse(FakeSalesServer.Commands);
        var again = await _bed.Router.AddOffBroadcastSaleAsync(request);
        again.Resend!.CommandId.Should().Be(intent.CommandId);

        // "Tekrar dene".
        var retried = await _bed.Router.AddOffBroadcastSaleAsync(request, again.Resend);

        retried.Error.Should().BeNull();
        retried.Resend.Should().BeNull();
        var calls = _bed.Server.CommandCalls;
        calls.Should().HaveCount(3);
        calls.Select(c => c.Command.CommandId).Distinct().Should().ContainSingle().Which.Should().Be(intent.CommandId);
        calls.Select(c => c.Json.GetProperty("payload").GetRawText()).Distinct().Should()
            .ContainSingle("aynı newOrderId değerleri");
        var newIds = calls[0].Command.Payload!.Value.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("newOrderId").GetGuid()).ToList();
        retried.Added.Select(l => l.Id).Should().Equal(newIds.Select(N));
        var log = _bed.Server.CommandLog(intent.CommandId)!;
        log.Applications.Should().Be(1);
        log.Replays.Should().Be(2);
        _bed.Server.AllOrders().Where(o => o.Row.CustomerId == N(customer)).Should().HaveCount(2, "tek satış");

        // Sonuç bilindi: aynı müşterinin yeni satışı yeni niyetle gider.
        var next = await _bed.Router.AddOffBroadcastSaleAsync(other);
        next.Error.Should().BeNull();
        _bed.Server.CommandCalls[^1].Command.CommandId.Should().NotBe(intent.CommandId);
        _bed.Server.AllOrders().Where(o => o.Row.CustomerId == N(customer)).Should().HaveCount(3);
    }

    [Fact]
    public async Task YayinDisiSatis_ModOffHazirDegilCevrimdisi_IstekGitmez()
    {
        var (customer, shirt, xl, mug) = SaleCatalog();
        var request = SaleRequest(customer, shirt, xl, mug);

        async Task Refused(string reason)
        {
            _bed.Router.OffBroadcastSaleBlockedReason.Should().Be(reason);
            var result = await _bed.Router.AddOffBroadcastSaleAsync(request);
            result.Error.Should().Be(reason);
            result.Added.Should().BeEmpty();
            result.Resend.Should().BeNull("istek gitmedi; yinelenecek niyet yok");
        }

        _bed.ModeOff();
        _bed.Server.OffBroadcastReady = true;
        await Refused("Yayın dışı satış yalnız satış senkronu açıkken eklenir.");

        _bed.ModeOn();
        _bed.Server.OffBroadcastReady = false;
        await Refused("Yayın dışı satış henüz açılmadı; bütün bilgisayarların güncellenmesi bekleniyor.");

        _bed.Server.OffBroadcastReady = true;
        _bed.Online = false;
        await Refused("Bu değişiklik için sunucu bağlantısı gerekli");

        _bed.Server.CommandCalls.Should().BeEmpty();
        _bed.HttpCount.Should().Be(0);
    }

    [Fact]
    public async Task YayinDisiSatis_YerelDuzenleyiciHepHataDoner()
    {
        var editor = new LocalLabelEditor(_bed.Labels);
        var request = new SalesOffBroadcastSaleRequest(Customer(),
            [new SalesOffBroadcastSaleLine(N(Guid.NewGuid()), null, 100m, false)]);

        editor.OffBroadcastSaleBlockedReason.Should().Be("Yayın dışı satış yalnız satış senkronu açıkken eklenir.");
        var result = await editor.AddOffBroadcastSaleAsync(request);

        result.Error.Should().Be("Yayın dışı satış yalnız satış senkronu açıkken eklenir.");
        result.Added.Should().BeEmpty();
        result.Resend.Should().BeNull();
        _bed.HttpCount.Should().Be(0);
    }

    [Theory]
    [InlineData("off-broadcast-not-ready",
        "Yayın dışı satış henüz açılmadı; bütün bilgisayarların güncellenmesi bekleniyor.")]
    [InlineData("product-unavailable",
        "Ürünlerden biri artık satılamıyor (arşivlenmiş ya da bedeni kapalı); ürünü yeniden seç.")]
    [InlineData("customer-unavailable", "Müşteri sunucuda bulunamadı; müşteri eşitlenince yeniden dene.")]
    // D06: ürünün yapı kilidi Exclusive tutulurken sunucu geri alır ve 409 stale döner.
    [InlineData("stale", "Ürün şu an düzenleniyor; biraz sonra yeniden kaydet.")]
    public async Task YayinDisiSatis_SunucuReddi_SatirIciMetin_NiyetBirakilir(string code, string message)
    {
        _bed.ModeOn();
        _bed.Server.OffBroadcastReady = true;
        var (customer, shirt, xl, mug) = SaleCatalog();
        var request = SaleRequest(customer, shirt, xl, mug);
        _bed.Server.EnqueueProblem(FakeSalesServer.Commands, 409, code);

        var result = await _bed.Router.AddOffBroadcastSaleAsync(request);

        result.Error.Should().Be(message);
        result.Resend.Should().BeNull("kesin ret: niyet bırakılır");
        result.Added.Should().BeEmpty();
        var first = _bed.Server.CommandCalls.Single().Command.CommandId;

        var again = await _bed.Router.AddOffBroadcastSaleAsync(request);
        again.Error.Should().BeNull();
        _bed.Server.CommandCalls[^1].Command.CommandId.Should().NotBe(first!.Value, "reddedilen niyet saklanmaz");
    }

    // W05 incelemesi: 404'te (komut ucu yok) satış yazılmadı; sonucu bilinmeyen niyet sayılmaz, aynı müşterinin başka
    // satışını engellemez, "Tekrar dene" yine aynı niyeti gönderebilir. Sonucu gerçekten bilinmeyen niyet (yanıtı
    // kayboldu) ise tekrarı 404 alsa da saklı kalır.
    [Fact]
    public async Task YayinDisiSatis_UygulanmadigiBilinen_SonrakiSatisiEngellemez()
    {
        _bed.ModeOn();
        _bed.Server.OffBroadcastReady = true;
        var (customer, shirt, xl, mug) = SaleCatalog();
        var request = SaleRequest(customer, shirt, xl, mug);
        var other = new SalesOffBroadcastSaleRequest(N(customer), [new SalesOffBroadcastSaleLine(N(mug), null, 120m, false)]);
        _bed.Server.EnqueueStatus(FakeSalesServer.Commands, 404);

        var missing = await _bed.Router.AddOffBroadcastSaleAsync(request);

        missing.Error.Should().Be("Sunucu güncelleniyor; biraz sonra tekrar dene.");
        missing.Resend.Should().NotBeNull("uygulanmayan niyet \"Tekrar dene\" ile aynen gönderilebilir");
        _bed.Server.AllOrders().Where(o => o.Row.CustomerId == N(customer)).Should().BeEmpty();

        _bed.Connectivity.Report(SalesCommandStatus.Applied);   // komut ucu geri geldi
        var next = await _bed.Router.AddOffBroadcastSaleAsync(other);

        next.Error.Should().BeNull("404'lü satış yazılmadı: aynı müşterinin başka satışı beklemez");
        _bed.Server.AllOrders().Where(o => o.Row.CustomerId == N(customer)).Should().ContainSingle();

        _bed.Server.LoseNextResponse(FakeSalesServer.Commands);
        var lost = await _bed.Router.AddOffBroadcastSaleAsync(request);
        lost.Resend.Should().NotBeNull();
        _bed.Server.EnqueueStatus(FakeSalesServer.Commands, 404);
        var replay = await _bed.Router.AddOffBroadcastSaleAsync(request, lost.Resend);
        replay.Resend!.CommandId.Should().Be(lost.Resend!.CommandId);

        _bed.Connectivity.Report(SalesCommandStatus.Applied);
        var refused = await _bed.Router.AddOffBroadcastSaleAsync(
            new SalesOffBroadcastSaleRequest(N(customer), [new SalesOffBroadcastSaleLine(N(mug), null, 99m, false)]));
        refused.Error.Should().Be("Önceki satışın sonucu bilinmiyor; önce Tekrar dene ile onu gönder.",
            "yanıtı kaybolan satış uygulanmış olabilir; 404'lü tekrarı bunu değiştirmez");
        refused.Resend!.CommandId.Should().Be(lost.Resend.CommandId);
    }

    // W05 incelemesi: AppHost'un hazır bilgisi yalnız bu lisansın son sales/state'inden okunur.
    [Fact]
    public void YayinDisiHazir_YalnizBuLisansinSonDurumundan()
    {
        var key = $"lisans-{Guid.NewGuid():N}";
        string? current = key;
        SalesStateSnapshot? state = null;
        var ready = SalesEditRouter.OffBroadcastReadyFrom(() => state, () => current);
        SalesStateSnapshot Snapshot(string licenseKey, bool offBroadcastReady) =>
            new(licenseKey, 1, null, null, [], 15, [], DateTimeOffset.UtcNow, OffBroadcastReady: offBroadcastReady);

        ready().Should().BeFalse("henüz sales/state yok");

        state = Snapshot(key, offBroadcastReady: true);
        ready().Should().BeTrue();

        current = $"lisans-{Guid.NewGuid():N}";
        ready().Should().BeFalse("başka lisansın bayat durumu sayılmaz");

        current = null;
        ready().Should().BeFalse("lisans yok");

        current = key;
        state = Snapshot(key, offBroadcastReady: false);
        ready().Should().BeFalse("sunucu hazır demedi");
    }

    // ── yayın dışı satışta fiyat düzeltme kapalı (plan 2026-12-18 W07) ────

    /// <summary>"Fiyatı düzelt"in onayı, PriceCorrectionViewModel'in kurduğu istekle: seçimin bütün kodları işaretli;
    /// yerel yazım bugünkü <see cref="LabelService.CorrectPrices"/> (her çağrı <paramref name="writes"/>'a sayılır).</summary>
    private Task<SalesCodePriceResult> CorrectCodePricesAsync(
        string sessionId, IReadOnlyCollection<string> selection, decimal newPrice, List<string>? writes = null)
    {
        var plans = _bed.Labels.PlanCodeCorrection(sessionId, selection);
        var ids = plans.SelectMany(p => p.Plan.Correctable.Concat(p.Plan.Shipped).Concat(p.Plan.Elsewhere))
            .Select(l => l.Id).Distinct(StringComparer.Ordinal).ToList();
        return _bed.Router.CorrectCodePricesAsync(
            new SalesCodePriceRequest(sessionId, plans, selection.ToHashSet(StringComparer.Ordinal), ids, newPrice, null),
            local =>
            {
                writes?.AddRange(local);
                return _bed.Labels.CorrectPrices(local, newPrice);
            });
    }

    [Fact]
    public async Task FiyatDuzelt_YayinDisiEtikette_Pasif()
    {
        const string reason = "Yayın dışı satışın fiyatı satır başına. İptal edip yeniden ekleyin.";
        SalesCommandMessages.OffBroadcastPrice.Should().Be(reason);
        _bed.ModeOn();
        _bed.Server.OffBroadcastReady = true;
        var (customer, shirt, xl, mug) = SaleCatalog();
        var sale = await _bed.Router.AddOffBroadcastSaleAsync(SaleRequest(customer, shirt, xl, mug));
        var offBroadcast = sale.Added[0];
        offBroadcast.Price.Should().Be(450m);
        // Kuyrukta canlı yayının etiketiyle birlikte seçildi: kalıntı kuyruk gibi "başka yayından seçilen" olarak plana girer.
        var live = _bed.LocalSession(ended: false);
        var liveLabel = _bed.LocalLabel(live, N(customer), 300m, printed: false);
        var calls = _bed.Server.CommandCalls.Count;
        var writes = new List<string>();

        var mixed = await CorrectCodePricesAsync(live, [liveLabel, offBroadcast.Id], 500m, writes);

        mixed.Problem.Should().Be(reason);
        mixed.Local.Should().BeNull();
        mixed.Commanded.Should().BeFalse();
        mixed.CommandChanged.Should().BeEmpty();
        writes.Should().BeEmpty("plan tek pakettir: canlı yayının etiketi de yazılmaz");
        _bed.Server.CommandCalls.Should().HaveCount(calls, "set-code-price gönderilmez");
        _bed.Local(liveLabel).Price.Should().Be(300m);
        _bed.Local(offBroadcast.Id).Price.Should().Be(450m);
        _bed.Server.Order(Guid.Parse(offBroadcast.Id))!.Row.Price.Should().Be(450m);

        // Yalnız yayın dışı etiket, kendi oturumunda; çevrimdışıyken de sebep aynı (bağlantı gelince de geçmez).
        var alone = await CorrectCodePricesAsync(offBroadcast.SessionId, [offBroadcast.Id], 500m, writes);
        alone.Problem.Should().Be(reason);
        _bed.Online = false;
        var offline = await CorrectCodePricesAsync(offBroadcast.SessionId, [offBroadcast.Id], 500m, writes);
        offline.Problem.Should().Be(reason);
        _bed.Online = true;
        writes.Should().BeEmpty();
        _bed.Server.CommandCalls.Should().HaveCount(calls);
        _bed.Local(offBroadcast.Id).Price.Should().Be(450m);

        // Yerel ayna günü bilmezken sunucunun reddi (409 off-broadcast-price, D09) aynı metinle gösterilir.
        var session = _bed.RemoteSession();
        var order = _bed.RemoteOrder(session, customer);
        await _bed.PullAsync();
        _bed.Server.EnqueueProblem(FakeSalesServer.Commands, 409, "off-broadcast-price",
            new Dictionary<string, object?> { ["orderIds"] = new[] { order } });

        var rejected = await CorrectCodePricesAsync(N(session), [N(order)], 175m);

        _bed.Server.CommandCalls[^1].Command.Kind.Should().Be("set-code-price");
        rejected.Problem.Should().Be(reason);
        rejected.CommandChanged.Should().BeEmpty();
        _bed.Local(order).Price.Should().Be(150m);
        _bed.Server.Order(order)!.Row.Price.Should().Be(150m);
    }
}
