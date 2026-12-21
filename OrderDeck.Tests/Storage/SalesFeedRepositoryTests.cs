using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Moq;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using Xunit;
using WireSession = OrderDeck.Licensing.Api.Models.SalesSessionItem;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// <see cref="SalesFeedRepository.ApplyItem"/> (spec 2026-10-13 §5.4, §3.2, §4.4, §6.1, §9; DM4, DM8, U5, U17; W2-01):
/// uzak oturum <c>remote/server</c> olarak iner ve açık kalmaz; kendi oturumu devri kipe göre alır, aktif kendi yayını
/// force-end'de yerel kalır; eksik müşteri taslaktan açılır ya da kimlik başka Id'deyse beklenir; gönderilmemiş yerel
/// satır durur; var olan satıra yalnız birimler ve sürüm yazılır; yeni satır onaylı ve stokta sayılmış doğar; ilk
/// yetişmede kendi satırının üzerine yazım izlenir; KVKK okuma maskesi; dosya aynası yalnız istendiğinde.
/// Gerçek kurguda (dosya, WAL, havuz), 049'a kadar göç edilmiş veritabanında.
/// </summary>
public sealed class SalesFeedRepositoryTests : IDisposable
{
    private const long Now = 1_791_000_000L;
    private const long ReleasedAt = 1_790_990_000L;
    private const long StartedAt = 1_790_980_000L;
    private const long LocalEndedAt = 1_790_985_000L;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"od-salesfeed-{Guid.NewGuid():N}.db");
    private readonly SqliteConnectionFactory _db;
    private readonly Guid _licenseId = Guid.NewGuid();
    private readonly SalesFeedRepository _feed;
    private readonly SessionRepository _sessions;
    private readonly LabelRepository _labels;
    private readonly CustomerRepository _customers;

    public SalesFeedRepositoryTests()
    {
        _db = new SqliteConnectionFactory(_path);
        new MigrationRunner(_db).Run();
        _feed = new SalesFeedRepository(_db);
        _sessions = new SessionRepository(_db);
        _labels = new LabelRepository(_db);
        _customers = new CustomerRepository(_db);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(f)) File.Delete(f);
    }

    // ── kurulum ───────────────────────────────────────────────────────────

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static readonly SalesFeedApplyOptions Plain = new(ApplyShipments: false, CountCatchUpOverwrite: false);
    private static readonly SalesFeedApplyOptions CatchUp = new(ApplyShipments: false, CountCatchUpOverwrite: true);
    private static readonly SalesFeedApplyOptions WithShipments = new(ApplyShipments: true, CountCatchUpOverwrite: false);

    private SalesFeedApplyResult Apply(
        SalesFeedItem item,
        IEnumerable<SalesFeedSession>? sessions = null,
        IEnumerable<SalesFeedCustomerDraft>? drafts = null,
        SalesFeedApplyOptions? options = null,
        SalesFeedRepository? feed = null, long now = Now)
        => (feed ?? _feed).ApplyItem(item, (sessions ?? []).ToList(), (drafts ?? []).ToList(), options ?? Plain, now, _licenseId);

    private static SalesFeedItem SessionItem(SalesFeedSession s) => new(SalesFeedItemKind.Session, 101, s, null, null);
    private static SalesFeedItem OrderItem(SalesFeedOrder o) => new(SalesFeedItemKind.Order, 102, null, o, null);
    private static SalesFeedItem ShipmentItem(SalesFeedShipment s) => new(SalesFeedItemKind.Shipment, 103, null, null, s);

    /// <summary>Başka bilgisayarın devredilmiş yayını, sunucunun gördüğü hâliyle.</summary>
    private static SalesFeedSession ServerSession(string? id = null, long? endedAt = LocalEndedAt,
        long? releasedAt = ReleasedAt, string? machine = "PC-B")
        => new(id ?? NewId(), "Akşam yayını", StartedAt, endedAt, ["tiktok", "instagram"], null, machine, releasedAt);

    private static SalesFeedOrder Order(string sessionId, string customerId, string? id = null,
        string username = "alici_ornek", decimal price = 150m, int version = 3, string? productId = null)
        => new(
            Id: id ?? NewId(), SessionId: sessionId, CustomerId: customerId, Platform: "tiktok", Username: username,
            DisplayName: "Takma Ad", MessageText: "MAVI XL aldım", Code: "A1", Price: price,
            AddedAt: StartedAt + 60, PrintedAt: StartedAt + 120, CancelledAt: null, CancelReason: null,
            IsShippingFee: false, IsBackupPromoted: false, IsTentativeBackup: false,
            ProductId: productId, ProductVariantId: null, Version: version, ParentLabelId: null, ShipmentId: null,
            PrintBatchId: null, PrintSeq: null, PriceCorrectedAt: null, PaidPrice: null);

    private static SalesFeedCustomerDraft Draft(string id, string username = "alici_ornek",
        string? displayName = "Takma Ad", long? purgedAt = null)
        => new(id, "tiktok", username, displayName, purgedAt);

    private string LocalSession(long? endedAt, bool synced = false)
    {
        var id = NewId();
        _sessions.Insert(new StreamSession(id, "Kendi yayını", StartedAt, endedAt, ["tiktok"], null,
            SyncedAt: synced ? StartedAt + 10 : null));
        return id;
    }

    private string InsertCustomer(string username, int labels = 0, decimal amount = 0m, string? id = null)
    {
        id ??= NewId();
        _customers.Insert(new Customer(id, "tiktok", username, "Takma Ad", null, FirstSeenAt: 100, LastSeenAt: 200,
            IsBlacklisted: false, BlacklistReason: null, Notes: null, TotalLabelsPrinted: labels, TotalAmount: amount,
            BlacklistedAt: null, Address: null, Phone: null));
        return id;
    }

    /// <summary>Bu bilgisayarın etiketi; <paramref name="synced"/> ise sunucuya gitmiş (SyncedAt = StockSyncedAt).</summary>
    private string InsertLocalLabel(string sessionId, string customerId, bool synced, decimal price = 150m,
        string? productId = null)
    {
        var id = NewId();
        _labels.Insert(new Label(id, sessionId, customerId, "tiktok", "alici_yerel", "MAVI XL aldım", "A1", price,
            AddedAt: StartedAt + 60, PrintedAt: StartedAt + 120, DisplayName: "Takma Ad",
            SyncedAt: synced ? StartedAt + 200 : null, ProductId: productId));
        return id;
    }

    private void SetMode(int mode) => Exec("UPDATE SalesSyncState SET Mode = @mode WHERE Id = 1", new { mode });

    private void SetFirstCatchUp(long? at) => Exec("UPDATE SalesSyncState SET FirstCatchUpAt = @at WHERE Id = 1", new { at });

    private void Exec(string sql, object? param = null)
    {
        using var c = _db.Open();
        c.Execute(sql, param);
    }

    private T Scalar<T>(string sql, object? param = null)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<T>(sql, param)!;
    }

    private IDictionary<string, object?> LabelRow(string id)
    {
        using var c = _db.Open();
        var row = (IDictionary<string, object?>)c.QuerySingle("SELECT * FROM Label WHERE Id = @id", new { id });
        return new Dictionary<string, object?>(row);
    }

    private int ConflictRows(string kind) =>
        Scalar<int>("SELECT COUNT(*) FROM SalesConflictLog WHERE Kind = @kind", new { kind });

    private static LabelService LabelServiceFor(IDbConnectionFactory db)
    {
        var clock = Mock.Of<IClock>(c => c.UnixNow() == Now);
        var labels = new LabelRepository(db);
        var customers = new CustomerService(new CustomerRepository(db), new SessionRepository(db), labels, clock);
        return new LabelService(labels, customers, db, clock);
    }

    private static ChatMessage Msg(string username) =>
        new(NewId(), "tiktok", null, username, "Örnek Müşteri", null, "MAVI XL aldım", Now, Array.Empty<string>());

    // ── (a) uzak oturum ───────────────────────────────────────────────────

    [Fact]
    public void Uzak_oturum_remote_ve_server_olarak_iner_acik_kalmaz_GetActive_etkilenmez_canli_basligi_silinir()
    {
        var own = LocalSession(endedAt: null);                                   // bu bilgisayarın canlı yayını
        var remote = ServerSession(endedAt: null);                               // onarım öncesi boş EndedAt
        Exec(@"INSERT INTO RemoteLiveSession (Id, Title, StartedAt, OwnerMachineName, State)
               VALUES (@id, 'Akşam yayını', @at, 'PC-B', 'handing-over')", new { id = remote.Id, at = StartedAt });

        var result = Apply(SessionItem(remote));

        result.Status.Should().Be(SalesFeedApplyStatus.Applied);
        result.SessionIds.Should().Equal(remote.Id);
        var row = _sessions.GetById(remote.Id)!;
        row.Origin.Should().Be(StreamSessionOrigin.Remote);
        row.Authority.Should().Be(StreamSessionAuthority.Server);
        row.OwnerMachineName.Should().Be("PC-B");
        row.ReleasedAt.Should().Be(ReleasedAt);
        row.EndedAt.Should().Be(ReleasedAt, "uzak oturum yerelde hiçbir zaman açık inmez (§3.2)");
        row.Platforms.Should().Equal("tiktok", "instagram");
        row.SyncedAt.Should().Be(Now, "onaylı doğar: gönderim kuyruğuna girmez");
        _sessions.GetUnsynced().Select(s => s.Id).Should().NotContain(remote.Id);
        _sessions.GetActive()!.Id.Should().Be(own, "başka bilgisayarın yayını GetActive'i yanıltmaz (§5.9)");
        Scalar<int>("SELECT COUNT(*) FROM RemoteLiveSession WHERE Id = @id", new { id = remote.Id }).Should().Be(0);
    }

    [Fact]
    public void Uzak_oturumun_guncel_hali_yeniden_inince_yazilir_ikinci_kez_degisiklik_yok()
    {
        var remote = ServerSession();
        Apply(SessionItem(remote));

        Apply(SessionItem(remote with { Title = "Yeni başlık" })).Status.Should().Be(SalesFeedApplyStatus.Applied);
        _sessions.GetById(remote.Id)!.Title.Should().Be("Yeni başlık");

        var again = Apply(SessionItem(remote with { Title = "Yeni başlık" }));
        again.Status.Should().Be(SalesFeedApplyStatus.Unchanged);
        again.SessionIds.Should().BeEmpty();
    }

    // ── (a2) yayın dışı günü (plan 2026-12-18 W01) ────────────────────────

    /// <summary>İstanbul'un 18.12 günü: [17.12 21:00Z, 18.12 21:00Z).</summary>
    private static readonly long OffDayStart = new DateTimeOffset(2026, 12, 17, 21, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    private static readonly long OffDayEnd = new DateTimeOffset(2026, 12, 18, 21, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    private static readonly long OffDayOpenedAt = new DateTimeOffset(2026, 12, 18, 9, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    /// <summary>Sunucunun günlük yayın dışı oturumu: sahipsiz, platformsuz, açıldığı anda devredilmiş.</summary>
    private static SalesFeedSession OffBroadcastSession(string? id = null, string? day = "2026-12-18") => new(
        id ?? NewId(), "Yayın dışı satışlar — 18.12", OffDayStart, OffDayEnd, [], null, OwnerMachineName: null,
        ReleasedAt: OffDayOpenedAt, OffBroadcastDay: day);

    /// <summary>Oturum öğesini <c>LicenseApiClient</c>'ın kendi tel ayarlarıyla çözer: öğe tek öğelik bir
    /// <c>sales/changes</c> sayfasında gelir (ayarların kopyası değil, istemcinin çözümü sınanır).</summary>
    private static async Task<WireSession> ThroughClientAsync(string sessionJson)
    {
        var page = $$"""{"items":[{"kind":"session","changeSeq":12,"session":{{sessionJson}}}],"nextAfterSeq":12}""";
        var http = new System.Net.Http.HttpClient(
            new TestHelpers.FakeHttpMessageHandler(_ => TestHelpers.FakeHttpMessageHandler.Json(200, page)))
        {
            BaseAddress = new Uri("https://test.local"),
        };
        var client = new OrderDeck.Licensing.Api.LicenseApiClient(http, new OrderDeck.Licensing.Api.LicenseTokenStore());
        var changes = await client.GetSalesChangesAsync(Guid.NewGuid(), afterSeq: 0, take: 500, Guid.NewGuid(), seenMode: 1);
        return changes.Items.Should().ContainSingle().Subject.Session!;
    }

    [Fact]
    public void AkisOturumu_GunuSaklar_GetActiveGormez()
    {
        var off = OffBroadcastSession();

        Apply(SessionItem(off)).Status.Should().Be(SalesFeedApplyStatus.Applied);

        var row = _sessions.GetById(off.Id)!;
        row.Origin.Should().Be(StreamSessionOrigin.Remote);
        row.Authority.Should().Be(StreamSessionAuthority.Server);
        row.OffBroadcastDay.Should().Be("2026-12-18");
        (row.StartedAt, row.EndedAt, row.ReleasedAt).Should().Be((OffDayStart, (long?)OffDayEnd, (long?)OffDayOpenedAt));
        row.OwnerMachineName.Should().BeNull();
        Scalar<string>("SELECT OffBroadcastDay FROM StreamSession WHERE Id = @id", new { id = off.Id })
            .Should().Be("2026-12-18", "gün yyyy-MM-dd metni olarak saklanır");
        _sessions.GetActive().Should().BeNull("yayın dışı gün bu bilgisayarın canlı yayını değildir");

        // Güncelleme: sunucunun yeni hâli yazılır, gün korunur.
        Apply(SessionItem(off with { Title = "Yayın dışı satışlar — 18.12 (yeni)" }))
            .Status.Should().Be(SalesFeedApplyStatus.Applied);
        var refreshed = _sessions.GetById(off.Id)!;
        refreshed.Title.Should().Be("Yayın dışı satışlar — 18.12 (yeni)");
        refreshed.OffBroadcastDay.Should().Be("2026-12-18");

        // Alanı taşımayan güncelleme (geri dönen eski sunucu) günü silmez ve değişiklik sayılmaz.
        var withoutField = Apply(SessionItem(off with { Title = "Yayın dışı satışlar — 18.12 (yeni)", OffBroadcastDay = null }));
        withoutField.Status.Should().Be(SalesFeedApplyStatus.Unchanged);
        _sessions.GetById(off.Id)!.OffBroadcastDay.Should().Be("2026-12-18", "sunucuda gün bir kez yazılır, hiç boşalmaz");

        // Yerel oturuma dokunulmaz: aynı Id'li öğe gün taşısa bile kendi oturumunun günü boş kalır.
        var own = LocalSession(endedAt: LocalEndedAt, synced: true);
        Apply(SessionItem(OffBroadcastSession(own)));
        _sessions.GetById(own)!.OffBroadcastDay.Should().BeNull("yerel oturuma sunucunun günü yazılmaz");

        var live = LocalSession(endedAt: null);
        _sessions.GetActive()!.Id.Should().Be(live, "yayın dışı gün canlı yayının seçimini değiştirmez");
    }

    [Fact]
    public async Task EskiSunucuYaniti_AlanYok_Null()
    {
        var id = Guid.NewGuid();
        // Alanı tanımayan sunucunun oturum öğesi: offBroadcastDay yok.
        var json = $$"""
            {"id":"{{id}}","title":"Akşam yayını","startedAt":"2026-12-18T17:00:00+00:00",
             "endedAt":"2026-12-18T19:00:00+00:00","platforms":"tiktok","notes":null,
             "updatedAt":"2026-12-18T19:05:00+00:00","ownerReplicaId":"{{Guid.NewGuid()}}","ownerMachineName":"PC-B",
             "forceEndedBy":null,"releasedAt":"2026-12-18T19:05:00+00:00","unsentLabelCount":null,"changeSeq":12}
            """;

        var wire = await ThroughClientAsync(json);
        wire.OffBroadcastDay.Should().BeNull();
        var session = OrderDeck.App.Services.Sync.SalesFeedMapper.ToCore(wire);
        session.OffBroadcastDay.Should().BeNull();

        Apply(SessionItem(session)).Status.Should().Be(SalesFeedApplyStatus.Applied);
        _sessions.GetById(session.Id)!.OffBroadcastDay.Should().BeNull();
        Scalar<long>("SELECT COUNT(*) FROM StreamSession WHERE Id = @id AND OffBroadcastDay IS NULL", new { id = session.Id })
            .Should().Be(1);

        // Alanı taşıyan sunucu: gün yyyy-MM-dd olarak geçer.
        var withDay = await ThroughClientAsync(
            json.Replace("\"changeSeq\":12", "\"changeSeq\":12,\"offBroadcastDay\":\"2026-12-18\"", StringComparison.Ordinal));
        withDay.OffBroadcastDay.Should().Be(new DateOnly(2026, 12, 18));
        OrderDeck.App.Services.Sync.SalesFeedMapper.ToCore(withDay).OffBroadcastDay.Should().Be("2026-12-18");
    }

    // ── (b) kendi bitmiş oturumu ──────────────────────────────────────────

    [Theory]
    [InlineData(0, StreamSessionAuthority.Local)]
    [InlineData(1, StreamSessionAuthority.Server)]
    public void Kendi_bitmis_oturumu_devir_anini_alir_Authority_yalniz_mod_Onda_server(int mode, string authority)
    {
        var id = LocalSession(endedAt: LocalEndedAt, synced: true);
        SetMode(mode);
        var before = _sessions.GetById(id)!;

        var result = Apply(SessionItem(ServerSession(id, endedAt: LocalEndedAt + 5) with { Title = "Sunucudaki başlık" }));

        result.Status.Should().Be(SalesFeedApplyStatus.Applied);
        result.SessionEndedRemotely.Should().BeFalse();
        var after = _sessions.GetById(id)!;
        after.ReleasedAt.Should().Be(ReleasedAt);
        after.Authority.Should().Be(authority);
        after.Origin.Should().Be(StreamSessionOrigin.Local);
        after.EndedAt.Should().Be(LocalEndedAt, "kendi oturumunun kapanışı yereldir");
        after.Title.Should().Be(before.Title, "kendi oturumuna sunucunun başlığı yazılmaz");
        after.SyncedAt.Should().Be(before.SyncedAt);
        after.Revision.Should().Be(before.Revision, "akış uygulaması kuyruğa almaz (DM8)");
    }

    // ── (c) force-end: aktif kendi yayını yerel kalır ─────────────────────

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Force_end_aktif_kendi_yayinini_kesmez_yalniz_devir_ani_saklanir_ve_satis_surer(int mode)
    {
        var id = LocalSession(endedAt: null);
        SetMode(mode);

        var result = Apply(SessionItem(ServerSession(id, endedAt: ReleasedAt)));

        result.SessionEndedRemotely.Should().BeTrue("MainShell bandı açılır (§5.7)");
        var row = _sessions.GetById(id)!;
        row.EndedAt.Should().BeNull("force-end aktif yayını kesmez (M18)");
        row.Authority.Should().Be(StreamSessionAuthority.Local);
        row.ReleasedAt.Should().Be(ReleasedAt);
        _sessions.GetActive()!.Id.Should().Be(id);

        var label = LabelServiceFor(_db).Add(id, Msg("alici_canli"), 80m, "A2");   // ABORT yok
        _labels.GetById(label.Id)!.SessionId.Should().Be(id);
    }

    [Fact]
    public void Yan_listedeki_oturum_aktif_kendi_yayininsa_siparis_de_bandi_acar_ve_etiket_o_yayina_iner()
    {
        var id = LocalSession(endedAt: null);
        SetMode(1);
        var customerId = NewId();
        var order = Order(id, customerId, username: "alici_yedek");

        var result = Apply(OrderItem(order), [ServerSession(id, endedAt: ReleasedAt)], [Draft(customerId, "alici_yedek")]);

        result.Status.Should().Be(SalesFeedApplyStatus.Applied);
        result.SessionEndedRemotely.Should().BeTrue();
        _labels.GetById(order.Id)!.SessionId.Should().Be(id);
        _sessions.GetById(id)!.EndedAt.Should().BeNull();
    }

    // ── (d) müşteri taslağı ───────────────────────────────────────────────

    [Fact]
    public void Eksik_musteri_taslaktan_acilir_ve_toplamlari_etiketlerden_turetilir()
    {
        var session = ServerSession();
        var customerId = NewId();
        var order = Order(session.Id, customerId, username: "alici_taslak", price: 150m);

        var result = Apply(OrderItem(order), [session], [Draft(customerId, "alici_taslak", "Takma Ad")]);

        result.Status.Should().Be(SalesFeedApplyStatus.Applied);
        result.LabelIds.Should().Equal(order.Id);
        var customer = _customers.GetById(customerId)!;
        customer.Username.Should().Be("alici_taslak");
        customer.DisplayName.Should().Be("Takma Ad");
        customer.TotalLabelsPrinted.Should().Be(1, "taslak 0/0 açılır, toplam aynı işlemde etiketten türetilir");
        customer.TotalAmount.Should().Be(150m);
        result.Aggregates.ChangedRows.Should().Be(1);
        _labels.GetById(order.Id)!.CustomerId.Should().Be(customerId);
    }

    [Fact]
    public void GUID_olmayan_ham_Id_ile_taslak_acilir()
    {
        var session = ServerSession();
        var rawId = $"yerel-{Guid.NewGuid():N}";

        Apply(OrderItem(Order(session.Id, rawId, username: "alici_ham")), [session], [Draft(rawId, "alici_ham")])
            .Status.Should().Be(SalesFeedApplyStatus.Applied);

        _customers.GetById(rawId)!.Username.Should().Be("alici_ham");
    }

    [Fact]
    public void Mezar_tasi_olan_kimlik_bosaltilmis_taslakla_acilir_dirilmez_ve_etiket_metni_inmez()
    {
        _customers.RecordPurge("tiktok", "alici_silinmis", Now - 100);
        var session = ServerSession();
        var customerId = NewId();
        var order = Order(session.Id, customerId, username: "alici_silinmis");

        Apply(OrderItem(order), [session], [Draft(customerId, "alici_silinmis", "Takma Ad")])
            .Status.Should().Be(SalesFeedApplyStatus.Applied);

        Scalar<long?>("SELECT PurgedAt FROM Customer WHERE Id = @customerId", new { customerId })
            .Should().Be(Now - 100, "etiket inişi silinmiş kimliği diriltmez");
        _customers.GetById(customerId)!.DisplayName.Should().Be("[Silindi]");
        var label = _labels.GetById(order.Id)!;
        label.DisplayName.Should().BeNull();
        label.MessageText.Should().BeEmpty();
    }

    [Fact]
    public void Sunucuda_silinmis_diyen_taslak_bosaltilmis_acilir_etiket_metni_inmez()
    {
        var session = ServerSession();
        var customerId = NewId();
        var order = Order(session.Id, customerId, username: "alici_sunucuda_silinmis");

        Apply(OrderItem(order), [session], [Draft(customerId, "alici_sunucuda_silinmis", null, purgedAt: Now - 50)]);

        Scalar<long?>("SELECT PurgedAt FROM Customer WHERE Id = @customerId", new { customerId }).Should().Be(Now - 50);
        var label = _labels.GetById(order.Id)!;
        label.DisplayName.Should().BeNull();
        label.MessageText.Should().BeEmpty();
    }

    [Theory]
    [InlineData("alici_kopya")]
    [InlineData("ALICI_KOPYA")]
    public void Ayni_kimlik_baska_Idde_ise_musteri_beklenir_hicbir_sey_yazilmaz_deneme_sayilmaz(string serverSpelling)
    {
        InsertCustomer("alici_kopya");
        var session = ServerSession();
        var canonical = NewId();
        var order = Order(session.Id, canonical, username: serverSpelling);

        var result = Apply(OrderItem(order), [session], [Draft(canonical, serverSpelling)]);

        result.Status.Should().Be(SalesFeedApplyStatus.PendingCustomer);
        _customers.GetById(canonical).Should().BeNull();
        _labels.GetById(order.Id).Should().BeNull();
        _sessions.GetById(session.Id).Should().BeNull("öğenin hiçbir yazımı kalmaz (oturum dahil)");
        Scalar<int>("SELECT COUNT(*) FROM SalesFeedFailure").Should().Be(0);
    }

    // ── (e) U5 ────────────────────────────────────────────────────────────

    [Fact]
    public void Gonderilmemis_yerel_satirda_uygulama_durur_satir_ve_oturum_birebir_kalir()
    {
        var sessionId = LocalSession(endedAt: LocalEndedAt, synced: true);
        var customerId = InsertCustomer("alici_yerel");
        var labelId = InsertLocalLabel(sessionId, customerId, synced: false);
        var before = LabelRow(labelId);
        var server = Order(sessionId, customerId, id: labelId, price: 999m, version: 5)
            with { CancelledAt = Now - 10, CancelReason = "customer" };

        var result = Apply(OrderItem(server), [ServerSession(sessionId)], options: CatchUp);

        result.Status.Should().Be(SalesFeedApplyStatus.Stalled);
        LabelRow(labelId).Should().BeEquivalentTo(before);
        _sessions.GetById(sessionId)!.ReleasedAt.Should().BeNull("hiçbir şey yazılmaz");
        ConflictRows(SalesConflictLog.CatchUpOverwrite).Should().Be(0);
    }

    // ── (f) var olan onaylı satır ─────────────────────────────────────────

    [Fact]
    public void Sunucu_otoritesindeki_onayli_satira_birimler_bag_ve_surum_yazilir_olusum_ve_kuyruk_degismez()
    {
        SetMode(1);
        var sessionId = LocalSession(endedAt: LocalEndedAt, synced: true);
        var customerId = InsertCustomer("alici_yerel", labels: 1, amount: 150m);
        var labelId = InsertLocalLabel(sessionId, customerId, synced: true, productId: NewId());
        Exec("UPDATE StreamSession SET Authority = 'server', ReleasedAt = @r WHERE Id = @sessionId",
            new { sessionId, r = ReleasedAt });                                  // devir görüldü (mod On)
        var before = LabelRow(labelId);
        var shipmentId = NewId();
        var server = Order(sessionId, customerId: NewId(), id: labelId, price: 175m, version: 9) with
        {
            // oluşum alanları sunucuda farklı görünse de yerelde değişmez (DM4)
            Username = "baska_ad", DisplayName = "Başka", MessageText = "başka metin", Code = "B9", AddedAt = 1,
            PriceCorrectedAt = Now - 30, PaidPrice = 150m,
            CancelledAt = Now - 20, CancelReason = "customer",
            ShipmentId = shipmentId,
            PrintedAt = StartedAt + 120, PrintBatchId = "b-0002", PrintSeq = 2,
        };

        var result = Apply(OrderItem(server), [ServerSession(sessionId)]);

        result.Status.Should().Be(SalesFeedApplyStatus.Applied);
        result.LabelIds.Should().Equal(labelId);
        var after = LabelRow(labelId);
        Convert.ToDecimal(after["Price"]).Should().Be(175m);
        after["PriceCorrectedAt"].Should().Be(Now - 30);
        Convert.ToDecimal(after["PaidPrice"]).Should().Be(150m);
        after["CancelledAt"].Should().Be(Now - 20);
        after["CancelReason"].Should().Be("customer");
        after["ShipmentId"].Should().Be(shipmentId);
        after["PrintBatchId"].Should().Be("b-0002");
        after["PrintSeq"].Should().Be(2L);
        after["ServerVersion"].Should().Be(9L);
        after["StockSyncedAt"].Should().Be(Now, "iptal stok birimini değiştirdi");
        after["StockWaitLicenseId"].Should().Be(_licenseId.ToString("N"));
        foreach (var unchanged in new[]
                 {
                     "SyncedAt", "Revision", "CustomerId", "SessionId", "Platform", "Username",
                     "DisplayName", "MessageText", "Code", "AddedAt", "IsShippingFee", "IsBackupPromoted", "ProductId",
                     "ProductVariantId", "ParentLabelId",
                 })
            after[unchanged].Should().Be(before[unchanged], $"{unchanged} akış uygulamasında yazılmaz");
        _labels.HasUnsynced().Should().BeFalse("hiçbir şey yeniden kuyruğa alınmaz");
        var customer = _customers.GetById(customerId)!;
        (customer.TotalLabelsPrinted, customer.TotalAmount).Should().Be((0, 0m), "iptal edilen etiket toplamdan düşer");
    }

    // ── (g) yeni satır ────────────────────────────────────────────────────

    [Fact]
    public void VarOlanEtiketinStokDegisikligi_YanitAniniAlir_TekrarVeFiyatUzatmaz()
    {
        var sessionId = LocalSession(endedAt: LocalEndedAt, synced: true);
        var customerId = InsertCustomer($"izleyici-{Guid.NewGuid():N}");
        var pid = NewId();
        var id = InsertLocalLabel(sessionId, customerId, synced: true, productId: pid);
        var order = Order(sessionId, customerId, id, productId: pid) with { CancelledAt = Now - 5 };
        Apply(OrderItem(order));
        // Yerleşmiş satışın düşümü replikada: sunucu iptali ikinci kez düşmez.
        _labels.GetPendingStockDeltas(pid).Should().BeEmpty();
        var row = LabelRow(id);
        row["StockSyncedAt"].Should().Be(Now);
        row["StockWaitLicenseId"].Should().Be(_licenseId.ToString("N"));
        Apply(OrderItem(order), now: Now + 20).Status.Should().Be(SalesFeedApplyStatus.Unchanged);
        var priced = order with { Price = 90, Version = order.Version + 1 };
        Apply(OrderItem(priced), now: Now + 40);
        LabelRow(id)["StockSyncedAt"].Should().Be(Now);
        Apply(OrderItem(order with { CancelledAt = null })).Status.Should().Be(SalesFeedApplyStatus.Unchanged);
        LabelRow(id)["CancelledAt"].Should().Be(order.CancelledAt);

        // Sunucu iptali geri aldı: tek düşüm.
        Apply(OrderItem(priced with { CancelledAt = null, CancelReason = null, Version = priced.Version + 1 }),
            now: Now + 60);
        _labels.GetPendingStockDeltas(pid).Should().Equal(new PendingStockDelta(pid, null, 1));
        LabelRow(id)["StockSyncedAt"].Should().Be(Now + 60);
    }

    /// <summary>Sürüm öncesi yedek: ürün bağı hiç yazılmamış, ana satışı iptal edilmiş ve yerleşmiş
    /// (iptalin +1'i replikada). Kart 20 ile açılır.</summary>
    private (string SessionId, string CustomerId, string ParentId, string BackupId, string ProductId,
        StockBalanceProvider Stock, SalesFeedRepository Feed) PreUpgradeBackup(bool confirmedHere)
    {
        var sessionId = LocalSession(endedAt: LocalEndedAt, synced: true);
        var customerId = InsertCustomer($"izleyici-{Guid.NewGuid():N}");
        var pid = NewId();
        var parentId = InsertLocalLabel(sessionId, customerId, synced: true, productId: pid);
        Exec("UPDATE Label SET CancelledAt = @at, CancelReason = 'customer', StockSyncedAt = @at, ServerVersion = 4, "
           + "Revision = Revision + 1 WHERE Id = @parentId", new { parentId, at = StartedAt + 300 });
        var backupId = InsertLocalLabel(sessionId, customerId, synced: true);
        Exec("UPDATE Label SET ParentLabelId = @parentId, IsBackupPromoted = 1, IsTentativeBackup = @tentative, "
           + "StockSyncedAt = SyncedAt, ServerVersion = 5, Revision = Revision + 1 WHERE Id = @backupId",
            new { parentId, backupId, tentative = confirmedHere ? 0 : 1 });
        new StockBalanceRepository(_db).ApplyPage([new CatalogStockBalance(pid, null, 20)],
            new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()));
        var stock = new StockBalanceProvider(new StockBalanceRepository(_db), _labels);
        stock.ForProduct(pid).Total.Should().Be(20);
        return (sessionId, customerId, parentId, backupId, pid, stock, new SalesFeedRepository(_db, stock: stock));
    }

    private static SalesFeedOrder ConfirmedBackupOnServer(
        string sessionId, string customerId, string parentId, string backupId, string? productId, int version) =>
        Order(sessionId, customerId, id: backupId, version: version, productId: productId) with
        {
            Username = "alici_yerel", IsBackupPromoted = true, IsTentativeBackup = false, ParentLabelId = parentId,
        };

    [Theory]
    [InlineData(false)]   // başka bilgisayar onayladı: akış onayı ve bağı birlikte getirir
    [InlineData(true)]    // bu bilgisayar onayladı, gönderim yanıtı sürümü zaten yazdı: akış yalnız bağı getirir
    public void EskiYedekOnayi_AkistakiUrunBagiYerelEtiketeGecer_KartBirFazlaGostermez(bool confirmedHere)
    {
        var (sessionId, customerId, parentId, backupId, pid, stock, feed) = PreUpgradeBackup(confirmedHere);
        var notified = new List<int>();
        stock.BalancesChanged += (_, _) => notified.Add(stock.ForProduct(pid).Total);
        var order = ConfirmedBackupOnServer(sessionId, customerId, parentId, backupId, pid,
            version: confirmedHere ? 5 : 6);

        var result = Apply(OrderItem(order), feed: feed);

        result.Status.Should().Be(SalesFeedApplyStatus.Applied);
        result.LabelIds.Should().Equal(backupId);
        var row = LabelRow(backupId);
        row["ProductId"].Should().Be(pid, "sunucu bağı asıl satıştan doldurdu ve yedeğin düşümünü yazdı");
        row["ProductVariantId"].Should().BeNull();
        row["StockSyncedAt"].Should().Be(Now);
        row["StockWaitLicenseId"].Should().Be(_licenseId.ToString("N"));
        row["StockInReplica"].Should().Be(0L, "bağsız satırın düşümü replikaya hiç girmedi");
        stock.ForProduct(pid).Total.Should().Be(19, "kart gerçekten bir fazla göstermez");
        notified.Should().Equal(19);
        _labels.HasUnsynced().Should().BeFalse("bağ inişi kuyruğa alınmaz");

        // Aynı öğe tekrar: süre uzamaz, ikinci bildirim yok.
        Apply(OrderItem(order), feed: feed, now: Now + 30);
        LabelRow(backupId)["StockSyncedAt"].Should().Be(Now);
        notified.Should().Equal(19);

        // Uygun tur: replika yedeğin −1'ini taşıyor, bekleme kapanır, ikinci düşüm yok.
        new StockBalanceRepository(_db).ApplyPage([new CatalogStockBalance(pid, null, 19)],
            new StockCursor(DateTimeOffset.UnixEpoch.AddSeconds(1), Guid.NewGuid()), expectedOwner: null,
            isCurrent: null, completeWaits: new StockWaitCompletion(_licenseId, Now + 121))   // 120 sn eşiği geçti
            .Should().Be(1);
        stock.ForProduct(pid).Total.Should().Be(19);
        _labels.GetPendingStockDeltas(pid).Should().BeEmpty();
    }

    [Fact]
    public void EskiYedek_GeciciykenBagGelirse_BaglanirKartDegismez_SonrakiOnayBirKezDuser()
    {
        var (sessionId, customerId, parentId, backupId, pid, stock, feed) = PreUpgradeBackup(confirmedHere: false);
        var notified = new List<int>();
        stock.BalancesChanged += (_, _) => notified.Add(stock.ForProduct(pid).Total);
        var order = ConfirmedBackupOnServer(sessionId, customerId, parentId, backupId, pid, version: 6)
            with { IsTentativeBackup = true };

        Apply(OrderItem(order), feed: feed).Status.Should().Be(SalesFeedApplyStatus.Applied);

        var row = LabelRow(backupId);
        row["ProductId"].Should().Be(pid);
        row["StockWaitLicenseId"].Should().BeNull("geçici yedek sunucuda düşüm üretmez");
        stock.ForProduct(pid).Total.Should().Be(20);
        notified.Should().BeEmpty();

        _labels.ConfirmTentativeBackups([backupId]);
        stock.ForProduct(pid).Total.Should().Be(19, "bağlı yedeğin yerel onayı bir kez düşer");
    }

    [Fact]
    public void MevcutYerelBag_AkisFarkliBagGetirse_Ezilmez()
    {
        var (sessionId, customerId, parentId, backupId, pid, stock, feed) = PreUpgradeBackup(confirmedHere: true);
        var localVariant = NewId();
        Exec("UPDATE Label SET ProductId = @pid, ProductVariantId = @localVariant WHERE Id = @backupId",
            new { pid, localVariant, backupId });
        var other = NewId();
        var order = ConfirmedBackupOnServer(sessionId, customerId, parentId, backupId, other, version: 6)
            with { ProductVariantId = NewId() };

        Apply(OrderItem(order), feed: feed);

        var row = LabelRow(backupId);
        row["ProductId"].Should().Be(pid, "ürün bağı oluşum alanıdır; dolu yerel bağ hiçbir zaman değişmez");
        row["ProductVariantId"].Should().Be(localVariant);
        row["ServerVersion"].Should().Be(6L);
        _labels.GetPendingStockDeltas(other).Should().BeEmpty("düşüm başka ürüne taşınmaz");
    }

    [Fact]
    public void Yeni_satir_onayli_ve_stokta_sayilmis_dogar()
    {
        var session = ServerSession();
        var customerId = NewId();
        var productId = NewId();
        var order = Order(session.Id, customerId, productId: productId, version: 4);

        Apply(OrderItem(order), [session], [Draft(customerId)]);

        var row = LabelRow(order.Id);
        row["SyncedAt"].Should().Be(Now);
        row["StockSyncedAt"].Should().Be(Now, "boş kalsaydı aynı etiket stoktan ikinci kez düşerdi");
        row["Revision"].Should().Be(0L);
        row["ServerVersion"].Should().Be(4L);
        row["ProductId"].Should().Be(productId);
        _labels.GetPendingStockDeltas(productId).Should().BeEmpty();
        _labels.HasUnsynced().Should().BeFalse();
    }

    // ── (h) idempotent ────────────────────────────────────────────────────

    [Fact]
    public void Ayni_oge_iki_kez_uygulaninca_toplam_farki_sifir_stok_bir_kez()
    {
        var session = ServerSession();
        var customerId = NewId();
        var productId = NewId();
        var order = Order(session.Id, customerId, productId: productId, price: 120m);
        var first = Apply(OrderItem(order), [session], [Draft(customerId)]);

        var second = Apply(OrderItem(order), [session], [Draft(customerId)]);

        first.Aggregates.ChangedRows.Should().Be(1);
        second.Status.Should().Be(SalesFeedApplyStatus.Unchanged);
        second.Aggregates.Should().Be(AggregateRecomputeResult.None);
        second.LabelIds.Should().BeEmpty();
        Scalar<int>("SELECT COUNT(*) FROM Label").Should().Be(1);
        _labels.GetPendingStockDeltas(productId).Should().BeEmpty();
        var customer = _customers.GetById(customerId)!;
        (customer.TotalLabelsPrinted, customer.TotalAmount).Should().Be((1, 120m));
    }

    [Fact]
    public void Yereldeki_surumden_eski_oge_yazilmaz()
    {
        var session = ServerSession();
        var customerId = NewId();
        var order = Order(session.Id, customerId, version: 9);
        Apply(OrderItem(order), [session], [Draft(customerId)]);

        var stale = Apply(OrderItem(order with { Version = 8, Price = 1m }), [session], [Draft(customerId)]);

        stale.Status.Should().Be(SalesFeedApplyStatus.Unchanged);
        _labels.GetById(order.Id)!.Price.Should().Be(150m);
        Scalar<long>("SELECT ServerVersion FROM Label WHERE Id = @id", new { id = order.Id }).Should().Be(9);
    }

    // ── (i) ilk yetişme ───────────────────────────────────────────────────

    private (string SessionId, string CustomerId, string LabelId) OwnSyncedLabel()
    {
        var sessionId = LocalSession(endedAt: LocalEndedAt, synced: true);
        var customerId = InsertCustomer($"alici_{NewId()[..8]}");
        return (sessionId, customerId, InsertLocalLabel(sessionId, customerId, synced: true));
    }

    private static SalesFeedOrder CancelledOnServer(string sessionId, string customerId, string labelId) =>
        Order(sessionId, customerId, id: labelId, version: 6) with
        {
            Username = "alici_yerel", CancelledAt = Now - 20, CancelReason = "customer",
        };

    [Fact]
    public void Ilk_yetismede_kendi_satirinda_farkli_birim_yazilmadan_once_izlenir_metin_tasimaz()
    {
        var (sessionId, customerId, labelId) = OwnSyncedLabel();

        var result = Apply(OrderItem(CancelledOnServer(sessionId, customerId, labelId)), [ServerSession(sessionId)],
            options: CatchUp);

        result.CatchUpOverwrites.Should().Be(1);
        using var c = _db.Open();
        var log = c.QuerySingle<(string? LabelId, string Kind, string? Reason)>(
            "SELECT LabelId, Kind, Reason FROM SalesConflictLog");
        log.Should().Be((labelId, SalesConflictLog.CatchUpOverwrite, "units=cancel"));
        log.Reason.Should().NotContainAny("alici", "Takma", "MAVI");
        _labels.GetById(labelId)!.CancelledAt.Should().Be(Now - 20, "sunucunun değeri yine yazılır");
    }

    [Fact]
    public void Ilk_yetisme_bittiyse_iz_dusmez()
    {
        var (sessionId, customerId, labelId) = OwnSyncedLabel();
        SetFirstCatchUp(Now - 1000);

        Apply(OrderItem(CancelledOnServer(sessionId, customerId, labelId)), [ServerSession(sessionId)], options: CatchUp)
            .CatchUpOverwrites.Should().Be(0);

        ConflictRows(SalesConflictLog.CatchUpOverwrite).Should().Be(0);
        _labels.GetById(labelId)!.CancelledAt.Should().Be(Now - 20);
    }

    [Fact]
    public void Bayrak_yoksa_ya_da_yalniz_surum_farkliysa_iz_dusmez()
    {
        var (sessionId, customerId, labelId) = OwnSyncedLabel();

        Apply(OrderItem(CancelledOnServer(sessionId, customerId, labelId)), [ServerSession(sessionId)], options: Plain)
            .CatchUpOverwrites.Should().Be(0);
        var (sessionId2, customerId2, labelId2) = OwnSyncedLabel();
        var sameUnits = Order(sessionId2, customerId2, id: labelId2, version: 7);   // birimler yereldekiyle aynı
        Apply(OrderItem(sameUnits), [ServerSession(sessionId2)], options: CatchUp).CatchUpOverwrites.Should().Be(0);

        ConflictRows(SalesConflictLog.CatchUpOverwrite).Should().Be(0);
        Scalar<long>("SELECT ServerVersion FROM Label WHERE Id = @labelId2", new { labelId2 }).Should().Be(7);
    }

    [Fact]
    public void Uzak_yayinin_satirinda_iz_dusmez()
    {
        var session = ServerSession();
        var customerId = NewId();
        var order = Order(session.Id, customerId);
        Apply(OrderItem(order), [session], [Draft(customerId)], CatchUp);

        Apply(OrderItem(order with { Version = 4, CancelledAt = Now - 5, CancelReason = "customer" }), [session],
            [Draft(customerId)], CatchUp).CatchUpOverwrites.Should().Be(0);

        ConflictRows(SalesConflictLog.CatchUpOverwrite).Should().Be(0);
    }

    // ── (j) KVKK ──────────────────────────────────────────────────────────

    [Fact]
    public void Yerel_musteri_silinmisse_inen_satirin_takma_adi_bos_mesaji_bostur()
    {
        var customerId = InsertCustomer("alici_kvkk");
        _customers.ScrubPersonalData(customerId);
        var session = ServerSession();
        var order = Order(session.Id, customerId, username: "alici_kvkk");

        Apply(OrderItem(order), [session]).Status.Should().Be(SalesFeedApplyStatus.Applied);

        var label = _labels.GetById(order.Id)!;
        label.DisplayName.Should().BeNull();
        label.MessageText.Should().Be("");
        label.Code.Should().Be("A1", "kod ve fiyat mali kayıt olarak kalır");
    }

    // ── (k) dosya aynası ──────────────────────────────────────────────────

    private static SalesFeedShipment Shipment(string customerId, string? id = null, int version = 4) => new(
        Id: id ?? NewId(), CustomerId: customerId, Status: ShipmentStatus.Held, CumulativeAmount: 550m,
        CreatedAt: StartedAt, HeldAt: StartedAt + 300, ShippedAt: null, Version: version, OriginReplicaId: NewId());

    [Fact]
    public void Dosya_ogesi_bayrak_yoksa_yok_sayilir()
    {
        var shipment = Shipment(InsertCustomer("alici_kargo"));

        Apply(ShipmentItem(shipment)).Status.Should().Be(SalesFeedApplyStatus.Ignored);

        Scalar<int>("SELECT COUNT(*) FROM Shipment").Should().Be(0);
    }

    [Fact]
    public void Dosya_ogesi_bayrakla_aynaya_yazilir_mod_1de_ABORT_yok_eski_surum_yazilmaz()
    {
        SetMode(1);
        var customerId = InsertCustomer("alici_kargo");
        var shipment = Shipment(customerId);

        var inserted = Apply(ShipmentItem(shipment), options: WithShipments);

        inserted.Status.Should().Be(SalesFeedApplyStatus.Applied);
        inserted.ShipmentIds.Should().Equal(shipment.Id);
        using (var c = _db.Open())
        {
            var row = c.QuerySingle<(string CustomerId, string Status, double CumulativeAmount, long? HeldAt,
                string? OriginReplicaId, long ServerVersion, long SyncedAt, long Revision)>(
                @"SELECT CustomerId, Status, CumulativeAmount, HeldAt, OriginReplicaId, ServerVersion, SyncedAt, Revision
                  FROM Shipment WHERE Id = @id", new { id = shipment.Id });
            row.CustomerId.Should().Be(customerId);
            row.Status.Should().Be("Held");
            row.CumulativeAmount.Should().Be(550d);
            row.HeldAt.Should().Be(StartedAt + 300);
            row.OriginReplicaId.Should().Be(shipment.OriginReplicaId);
            row.ServerVersion.Should().Be(4);
            row.SyncedAt.Should().Be(Now, "ayna onaylı: gönderilmez");
            row.Revision.Should().Be(0, "akış uygulaması kuyruğa almaz (DM8)");
        }

        var shipped = shipment with { Status = ShipmentStatus.Shipped, ShippedAt = Now - 60, Version = 5 };
        Apply(ShipmentItem(shipped), options: WithShipments).Status.Should().Be(SalesFeedApplyStatus.Applied);
        Apply(ShipmentItem(shipment with { Version = 3 }), options: WithShipments).Status
            .Should().Be(SalesFeedApplyStatus.Unchanged, "eski sürüm aynayı geri sarmaz");

        using var check = _db.Open();
        var final = check.QuerySingle<(string Status, long? ShippedAt, long ServerVersion, long Revision)>(
            "SELECT Status, ShippedAt, ServerVersion, Revision FROM Shipment WHERE Id = @id", new { id = shipment.Id });
        final.Status.Should().Be("Shipped");
        final.ShippedAt.Should().Be(Now - 60);
        final.ServerVersion.Should().Be(5);
        final.Revision.Should().Be(0);
    }

    /// <summary>
    /// Banka havalesinin geri alınan onayı (sunucu S3d planı Görev 8, Karar 17 f; soru 8 = 2): sunucu kararın değiştirdiği dosyayı
    /// önceki durumuna döndürür, ayna onu akıştan yalnız sürüme bakarak uygular (geçiş kuralı yok, <c>SalesSync:MinClientVersion</c>
    /// artmaz). Kip 1: <c>Held</c> v3 → <c>Pending</c> + <c>HeldAt</c> boş v4 ve <c>RecipientPays</c> v5 → <c>Pending</c> v6
    /// uygulanır; açık dosya sorgusu (<see cref="ShipmentRepository.GetOpenByCustomerForRow"/>,
    /// <see cref="ShipmentRepository.GetAllOpenByPerson"/>) dönen dosyayı yeniden açık sayar, kapalı (alıcı ödemeli) hâlde saymaz.
    /// Eski sürüm (geri dönüşten önceki karar hâli) <c>Unchanged</c>: aynayı geri sarmaz. Koruma testi: bugünkü kodda geçer.
    /// </summary>
    [Fact]
    public void Sunucu_dosyayi_onceki_durumuna_dondurunce_ayna_uygular_HeldAt_bosalir()
    {
        SetMode(1);
        var customerId = InsertCustomer("alici_kargo");
        var repository = new ShipmentRepository(_db);
        var held = Shipment(customerId, version: 3);

        Apply(ShipmentItem(held), options: WithShipments).Status.Should().Be(SalesFeedApplyStatus.Applied, "ön koşul: Held v3");
        repository.GetOpenByCustomerForRow(customerId)!.Status.Should().Be(ShipmentStatus.Held, "ön koşul");

        var restored = held with { Status = ShipmentStatus.Pending, HeldAt = null, Version = 4 };
        Apply(ShipmentItem(restored), options: WithShipments).Status.Should().Be(SalesFeedApplyStatus.Applied);
        var reopened = repository.GetOpenByCustomerForRow(customerId);
        reopened.Should().NotBeNull("dönen dosya açıktır");
        (reopened!.Id, reopened.Status, reopened.HeldAt).Should().Be((held.Id, ShipmentStatus.Pending, (long?)null),
            "Held → Pending: HeldAt boşalır");
        Apply(ShipmentItem(held), options: WithShipments).Status
            .Should().Be(SalesFeedApplyStatus.Unchanged, "eski sürüm (kararın hâli) aynayı geri sarmaz");

        var recipientPays = restored with { Status = ShipmentStatus.RecipientPays, Version = 5 };
        Apply(ShipmentItem(recipientPays), options: WithShipments).Status.Should().Be(SalesFeedApplyStatus.Applied);
        repository.GetOpenByCustomerForRow(customerId).Should().BeNull("alıcı ödemeli dosya kapalı sayılır");
        repository.GetAllOpenByPerson(new CustomerRepository(_db).GetPerson(customerId)).Should().BeEmpty();

        Apply(ShipmentItem(recipientPays with { Status = ShipmentStatus.Pending, Version = 6 }), options: WithShipments).Status
            .Should().Be(SalesFeedApplyStatus.Applied);
        repository.GetAllOpenByPerson(new CustomerRepository(_db).GetPerson(customerId)).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { held.Id, Status = ShipmentStatus.Pending, HeldAt = (long?)null },
                "RecipientPays → Pending: dosya yeniden açık, havuza girer");
        Apply(ShipmentItem(recipientPays), options: WithShipments).Status
            .Should().Be(SalesFeedApplyStatus.Unchanged, "eski sürüm (alıcı ödemeli hâl) aynayı geri sarmaz");

        using var check = _db.Open();
        var final = check.QuerySingle<(string Status, long? HeldAt, long ServerVersion, long Revision)>(
            "SELECT Status, HeldAt, ServerVersion, Revision FROM Shipment WHERE Id = @id", new { id = held.Id });
        final.Should().Be(("Pending", (long?)null, 6L, 0L), "ayna onaylı, akış uygulaması kuyruğa almaz (DM8)");
    }

    // ── kilit sırası ve sözleşme ──────────────────────────────────────────

    [Fact]
    public async Task Musterisi_odeme_akisinda_olan_oge_Busy_doner_hicbir_sey_yazmaz()
    {
        var busy = new CustomerBusySet();
        var feed = new SalesFeedRepository(_db, busy);
        var (sessionId, customerId, labelId) = OwnSyncedLabel();
        var before = LabelRow(labelId);
        using var lease = await busy.EnterAsync(customerId);

        Apply(OrderItem(CancelledOnServer(sessionId, customerId, labelId)), [ServerSession(sessionId)], feed: feed)
            .Status.Should().Be(SalesFeedApplyStatus.Busy);

        LabelRow(labelId).Should().BeEquivalentTo(before);
        _sessions.GetById(sessionId)!.ReleasedAt.Should().BeNull();
    }

    [Fact]
    public void Sozlesmeye_uymayan_oge_ogeye_ozgu_hata_atar_hicbir_sey_yazmaz()
    {
        var session = ServerSession();
        var customerId = NewId();
        var order = Order(session.Id, customerId);

        FluentActions.Invoking(() => Apply(OrderItem(order with { SessionId = null }), [session], [Draft(customerId)]))
            .Should().Throw<SalesFeedContractException>();
        FluentActions.Invoking(() => Apply(OrderItem(order), [], [Draft(customerId)]))
            .Should().Throw<SalesFeedContractException>("oturum ne yan listede ne yerelde");
        FluentActions.Invoking(() => Apply(OrderItem(order), [session], []))
            .Should().Throw<SalesFeedContractException>("müşteri ne yerelde ne taslakta");
        FluentActions.Invoking(() => Apply(SessionItem(session with { ReleasedAt = null })))
            .Should().Throw<SalesFeedContractException>("devredilmemiş uzak oturum StreamSession'a girmez");

        Scalar<int>("SELECT COUNT(*) FROM Label").Should().Be(0);
        Scalar<int>("SELECT COUNT(*) FROM StreamSession").Should().Be(0);
        Scalar<int>("SELECT COUNT(*) FROM Customer").Should().Be(0);
    }

    // ── uzak satırların temizliği (W2-03, §5.4 lisans değişimi) ───────────

    [Fact]
    public void Uzak_satir_temizligi_uzak_oturum_etiket_ve_canli_basliklari_siler_yerel_satirlara_dokunmaz_toplamlari_turetir()
    {
        var customerId = InsertCustomer("alici_ornek");
        var own = LocalSession(endedAt: LocalEndedAt, synced: true);
        var ownLabel = InsertLocalLabel(own, customerId, synced: true, price: 40m);
        var remote = ServerSession();
        Apply(OrderItem(Order(remote.Id, customerId, price: 150m)), [remote]).Status.Should().Be(SalesFeedApplyStatus.Applied);
        Exec(@"INSERT INTO RemoteLiveSession (Id, Title, StartedAt, OwnerMachineName, State)
               VALUES (@id, 'Canlı', @at, 'PC-B', 'live')", new { id = NewId(), at = StartedAt });
        _customers.GetById(customerId)!.TotalAmount.Should().Be(190m, "ön koşul: uzak etiket toplamda");

        var result = _feed.PurgeRemoteRows();

        result.Should().BeEquivalentTo(new { Busy = false, Sessions = 1, Labels = 1, LiveSessions = 1 });
        result.Aggregates.ChangedRows.Should().Be(1);
        Scalar<int>("SELECT COUNT(*) FROM StreamSession WHERE Origin = 'remote'").Should().Be(0);
        Scalar<int>("SELECT COUNT(*) FROM RemoteLiveSession").Should().Be(0);
        _sessions.GetById(own).Should().NotBeNull("kendi oturumu kalır");
        _labels.GetById(ownLabel).Should().NotBeNull("kendi etiketi kalır");
        var customer = _customers.GetById(customerId)!;
        customer.TotalAmount.Should().Be(40m, "toplam kalan etiketlerden türetildi");
        customer.TotalLabelsPrinted.Should().Be(1);

        _feed.PurgeRemoteRows().Should().BeEquivalentTo(
            new { Busy = false, Sessions = 0, Labels = 0, LiveSessions = 0 }, "idempotent");
    }

    [Fact]
    public async Task Uzak_satir_temizligi_odeme_akisindaki_musteride_hicbir_sey_silmez()
    {
        var busy = new CustomerBusySet();
        var feed = new SalesFeedRepository(_db, busy);
        var customerId = InsertCustomer("alici_ornek");
        var remote = ServerSession();
        Apply(OrderItem(Order(remote.Id, customerId)), [remote], feed: feed);
        using var lease = await busy.EnterAsync(customerId);

        feed.PurgeRemoteRows().Busy.Should().BeTrue();

        Scalar<int>("SELECT COUNT(*) FROM Label").Should().Be(1, "U13: ödeme isteği o kişinin toplamını okurken etiket çekilmez");
        Scalar<int>("SELECT COUNT(*) FROM StreamSession WHERE Origin = 'remote'").Should().Be(1);
        lease.Dispose();
        feed.PurgeRemoteRows().Labels.Should().Be(1);
    }

    // ── uzak canlı yayın aynası (W2-03, §3.2, M5) ─────────────────────────

    private static RemoteLiveSessionRow Live(string id, string state = RemoteLiveSessionState.Live, long? seen = 1_790_999_000L)
        => new(id, "Canlı yayın", StartedAt, state == RemoteLiveSessionState.Live ? null : LocalEndedAt, "PC-B", seen,
            state, state == RemoteLiveSessionState.HandingOver ? 4 : null);

    [Fact]
    public void Canli_yayin_aynasi_ekler_gunceller_kaybolani_siler_StreamSession_kimligini_almaz()
    {
        var repo = new RemoteLiveSessionRepository(_db);
        var own = LocalSession(endedAt: null);
        string a = NewId(), b = NewId(), gone = NewId();
        repo.Mirror([Live(gone)]).Should().Be(1);

        repo.Mirror([Live(a), Live(b, RemoteLiveSessionState.HandingOver), Live(own), Live(NewId(), "bilinmeyen")])
            .Should().Be(3, "a ve b eklendi, kaybolan silindi; kendi oturumu ve bilinmeyen hâl alınmaz");
        repo.GetAll().Select(r => r.Id).Should().BeEquivalentTo(a, b);
        repo.GetAll().Single(r => r.Id == b).Should().Be(Live(b, RemoteLiveSessionState.HandingOver));

        repo.Mirror([Live(a), Live(b, RemoteLiveSessionState.HandingOver)]).Should().Be(0, "aynı değer yeniden yazılmaz");
        repo.Mirror([Live(a, seen: 1_790_999_030L)]).Should().Be(2, "a'nın son sinyali güncellendi, b silindi");
        repo.GetAll().Should().ContainSingle().Which.OwnerLastSeenAt.Should().Be(1_790_999_030L);

        Scalar<int>("SELECT COUNT(*) FROM StreamSession").Should().Be(1, "ayna StreamSession'a hiç yazmaz");
        _sessions.GetActive()!.Id.Should().Be(own);
        repo.Mirror([]).Should().Be(1);
        repo.GetAll().Should().BeEmpty();
    }

    [Fact]
    public void Baska_lisansin_imleci_taninir_ve_silinir_gecerli_lisansinki_kalir()
    {
        var cursors = new SyncCursorRepository(_db);
        cursors.Upsert("sales-changes-in", "lisans-a", seq: 40);
        cursors.Upsert("customer-changes-in", "lisans-a", seq: 9);

        cursors.ExistsForOtherLicense("sales-changes-in", "lisans-a").Should().BeFalse();
        cursors.ExistsForOtherLicense("sales-changes-in", "lisans-b").Should().BeTrue();

        cursors.DeleteForOtherLicenses("sales-changes-in", "lisans-b").Should().Be(1);
        cursors.Get("sales-changes-in", "lisans-a").Should().BeNull();
        cursors.Get("customer-changes-in", "lisans-a")!.Seq.Should().Be(9, "başka aileye dokunulmaz");
    }
}
