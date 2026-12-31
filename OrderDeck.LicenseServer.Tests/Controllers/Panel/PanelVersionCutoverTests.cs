using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.Data;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Y31 · Yayından önce yalıtılmış prova: geçiş X (rol tabanlı) → A (göç uygulanmış, bölüm tabanlı) elemanların işlerini
/// ve lisanslarını değiştirmez; kutucuklar bir lisansta açılınca o lisansın eski panelle açılmış oturumu sürmez.
/// <para><see cref="GocOncesiVeSonrasi_AyniLisansIsleri"/>: Y00'ın çok lisanslı verisi ve her lisansta bir iz kaydı aynı
/// kimliklerle iki (yan etkili yollar için daha fazla) bağımsız veritabanına yazılır. X kopyası göç öncesi şemada kalır ve X'in
/// kümesini ön kontrol betiği (<see cref="OperatorScopePreflight"/>) verir. A kopyasında gerçek göç uygulanır ve her eski
/// eleman güncel panelle gerçek HTTP üzerinden çalıştırılır: hangi lisansın iz kaydını gördüğü ya da yazdığı (eleman, işlem,
/// iş lisansı) üçlüsüne çevrilir. İki küme arasındaki fark iki yönde de sıfırdır, yabancı hesap kaydına hiçbir istek ulaşmaz,
/// etkin olmayan bağlar oturum açamaz.</para>
/// <para><see cref="LisansAcilinca_EskiOturumDevamEtmez"/>: L1 ve L2'de göçten gelen elemanların oturumları açılıştan önce
/// kurulur. Yalnız L1, ayrı koşumlarda davetle (Y07) ya da sahibin seçimiyle (Y09) açılır. Başlıksız, bozuk başlıklı ve eşik
/// altı panelde L1 elemanının girişi, yenilemesi, aynı erişimle erişim bilgisi, okuma, yazma ve cihaz kaydı 409
/// <c>panel-update-required</c> alır; bağımsız SQL bağlantısıyla okunan oturum, yenileme, ödeme, cihaz ve lisans satırları
/// değişmez. Çıkış, başlıksız sahip, açılmamış L2 ve eşik ya da üstündeki sürüm olağan kurallarla geçer.</para>
/// Gerçek SQL Server; her senaryo ve her yan etkili yol ayrı veritabanında.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelVersionCutoverTests(SqlServerContainerFixture sql, ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Android = "android";

    // ================================================================================================================
    // GocOncesiVeSonrasi_AyniLisansIsleri
    // ================================================================================================================

    [Fact]
    public async Task GocOncesiVeSonrasi_AyniLisansIsleri()
    {
        var replay = new Replay();
        var at = DateTimeOffset.UtcNow;
        var credential = $"pwd-{Guid.NewGuid():N}";
        var hash = new PasswordHasher().Hash(credential);

        // X: göç öncesi şema, aynı veri. X'in kümesi ön kontrolün rol kapısıdır.
        var xConnection = await sql.CreateDatabaseAsync();
        var xData = await SeedAsync(xConnection, replay.Start(), at, hash);
        PreflightRun x;
        await using (var conn = new SqlConnection(xConnection))
        {
            await conn.OpenAsync();
            x = await OperatorScopePreflight.RunAsync(conn);
        }
        x.Metrics["a-kaynagi"].Should().Be(0, "X kopyası göç öncesi şemada kalır");
        x.Metrics["durdur"].Should().Be(0);
        x.Reference.Should().BeEquivalentTo(xData.Scope.ExpectedReference);
        var xRows = await DataRowsAsync(xConnection);

        // A: aynı veri, gerçek göç.
        await using var a = await CopyAsync(replay, at, hash, before: xRows);
        var aData = a.Data;
        aData.Operators.Should().BeEquivalentTo(xData.Operators, "iki kopya aynı kimliklerle yazıldı");

        // Göçün doldurması X'in kümesini bozmaz (Y00 ön kontrolü, kayıtlı maskeyle).
        await using (var conn = new SqlConnection(a.Connection))
        {
            await conn.OpenAsync();
            var stored = await OperatorScopePreflight.RunAsync(conn);
            stored.Metrics["a-kaynagi"].Should().Be(1);
            stored.Metrics["durdur"].Should().Be(0);
            stored.Candidate.Should().BeEquivalentTo(x.Reference);
        }
        (await LicensesOpenedAsync(a.Connection)).Should().Be(0, "göç hiçbir lisansın kutucuklarını açmaz");

        // Etkin olmayan bağlar (iptal, süresi bitmiş lisans, tarihsel owner, birebir olmayan roller) oturum açamaz.
        var inactive = aData.Operators.Where(o => aData.Scope.InactiveOperators.Contains(o.Id)).ToList();
        inactive.Should().HaveCount(5);
        foreach (var op in inactive)
        {
            using var client = a.Factory.CreateClient().WithCurrentPanel();
            using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login",
                new { email = op.Email, password = credential });
            login.StatusCode.Should().NotBe(HttpStatusCode.OK, $"etkin olmayan bağ ({op.Role}) oturum açmamalı");
        }

        // Okumalar: her geçerli eski eleman güncel panelle bütün iz kayıtlarını dener.
        var valid = aData.Operators.Where(o => !aData.Scope.InactiveOperators.Contains(o.Id)).ToList();
        valid.Select(o => o.Id).Should().BeEquivalentTo(xData.Scope.ExpectedReference.Select(k => k.OperatorId).Distinct());
        var actual = new HashSet<ScopeKey>();
        foreach (var op in valid)
        {
            using var client = await LoginAsync(a.Factory, op.Email, credential);
            actual.UnionWith(await ProbeReadsAsync(client, op.Id, aData));
        }

        // Yan etkili yollar: her biri ayrı ve aynı kopyada.
        actual.UnionWith(await NewAnnouncementAsync(replay, at, hash, credential, xRows));
        // Katalog yazımı ayrı işlemle ölçülür ve okuma kümesine katılmaz: okuma anahtarı yazımın 403'ünü örtmesin.
        // Her geçerli eleman X'te katalog işi yaptığı lisanslara, yalnız onlara yazmalı.
        var catalogWrites = await CatalogWriteAsync(replay, at, hash, credential, xRows);
        catalogWrites.Should().BeEquivalentTo(
            x.Reference.Where(k => k.Operation == "catalog").Select(k => k with { Operation = "catalog.write" }),
            "katalog yazımı her elemanda X'in katalog lisanslarıyla aynı olmalı");
        await ReceiptDecisionAsync(replay, at, hash, credential, xRows, x.Reference);
        await BankMatchingAsync(replay, at, hash, credential, xRows, x.Reference);

        var missing = x.Reference.Except(actual).ToList();
        var extra = actual.Except(x.Reference).ToList();
        var foreign = actual.Count(k =>
            aData.AccountOf[k.LicenseId] != aData.AccountOf[aData.Operators.Single(o => o.Id == k.OperatorId).LicenseId]);
        output.WriteLine($"x={x.Reference.Count} a={actual.Count} eksilen={missing.Count} eklenen={extra.Count} yabanci={foreign}");
        missing.Should().BeEmpty("X'te yapılabilen her iş A'da aynı lisansta yapılabilmeli");
        extra.Should().BeEmpty("A, X'te olmayan bir lisansta iş açmamalı");
        foreign.Should().Be(0);

        // Karşı örnek: işleri elemanın bağlı lisansına indiren A, ölçümde iş kaybı olarak görünür (bu kanıt kırmızıya
        // dönebilmeli; yalnız satır ya da rol saymak bunu göstermez).
        var narrowed = actual.Where(k =>
            k.LicenseId == aData.Operators.Single(o => o.Id == k.OperatorId).LicenseId).ToHashSet();
        x.Reference.Except(narrowed).Should().NotBeEmpty();
        narrowed.Except(x.Reference).Should().BeEmpty();
    }

    /// <summary>
    /// Okumalarla (eleman, işlem, iş lisansı). İz kaydı lisansına çevrilir; bölüm kapalıysa (403) iş yoktur. Beklenmeyen
    /// durum kodu testi düşürür: hata sessizce "iş yok" sayılmaz.
    /// </summary>
    private static async Task<HashSet<ScopeKey>> ProbeReadsAsync(HttpClient client, Guid op, CutoverData data)
    {
        var keys = new HashSet<ScopeKey>();
        void Add(string operation, Guid marker)
        {
            data.MarkerLicense.Should().ContainKey(marker, $"{operation}: yanıt yalnız iz kayıtlarını içermeli");
            keys.Add(new ScopeKey(op, operation, data.MarkerLicense[marker]));
        }

        // Dekontlar: hesap geneli.
        if (await ReadAsync(client, "/api/panel/payments?take=200") is { } payments)
            foreach (var row in payments.EnumerateArray())
                Add("payments.receipts", row.GetProperty("id").GetGuid());

        // Havaleler: banka kuralının seçtiği lisans. Başlık yalnız seçilen lisansı doğrular; her lisans denenir.
        foreach (var license in data.AccountOf.Keys)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/panel/bank-transfers/count");
            request.Headers.TryAddWithoutValidation("X-OrderDeck-Bank-License", license.ToString());
            using var resp = await client.SendAsync(request);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.Forbidden], raw);
            if (resp.StatusCode == HttpStatusCode.OK)
                keys.Add(new ScopeKey(op, "payments.bank", license));
        }

        // Siparişler: yayın listesi ve her yayının siparişleri (yabancı yayın dahil, doğrudan).
        var listedSessions = (await ReadAsync(client, "/api/panel/sessions?view=orders&take=100") is { } sessions
            ? sessions.EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ToHashSet()
            : []);
        var openedSessions = new HashSet<Guid>();
        foreach (var (license, markers) in data.Markers)
        {
            using var resp = await client.GetAsync($"/api/panel/sessions/{markers.Session}/orders?view=orders");
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.Forbidden], raw);
            if (resp.StatusCode != HttpStatusCode.OK) continue;
            using var doc = JsonDocument.Parse(raw);
            doc.RootElement.EnumerateArray().Select(o => o.GetProperty("id").GetGuid()).Should().Equal(markers.Order);
            openedSessions.Add(markers.Session);
            Add("orders", markers.Session);
        }
        openedSessions.Should().BeEquivalentTo(listedSessions, "listede görünen yayın açılabilmeli, görünmeyen açılamamalı");

        // Raporlar: yayın raporu görünümü.
        if (await ReadAsync(client, "/api/panel/sessions?view=reports&take=100") is { } reports)
            foreach (var row in reports.EnumerateArray())
                Add("reports", row.GetProperty("id").GetGuid());

        // Katalog ve stok: bağlı lisans; aynı okumanın iki görünümü ayrı bölümdür.
        if (await ReadAsync(client, "/api/panel/products?view=catalog&pageSize=100") is { } catalog)
            foreach (var row in catalog.GetProperty("items").EnumerateArray())
                Add("catalog", row.GetProperty("id").GetGuid());
        if (await ReadAsync(client, "/api/panel/products?view=stock&pageSize=100") is { } stock)
            foreach (var row in stock.GetProperty("items").EnumerateArray())
                Add("stock", row.GetProperty("id").GetGuid());

        // Müşteriler: hesap geneli.
        if (await ReadAsync(client, "/api/panel/customers?limit=100") is { } customers)
            foreach (var row in customers.GetProperty("customers").EnumerateArray())
                Add("customers", Guid.ParseExact(row.GetProperty("id").GetString()!, "N"));

        // WhatsApp: ilk etkin lisans.
        if (await ReadAsync(client, "/api/panel/whatsapp-conversations?limit=200") is { } conversations)
            foreach (var row in conversations.EnumerateArray())
                Add("whatsapp", row.GetProperty("id").GetGuid());

        // Mevcut duyurular: liste hesap geneli, tekil okuma duyurunun kendi lisansında (yabancı dahil, doğrudan).
        var listedPosts = (await ReadAsync(client, "/api/panel/posts?limit=100") is { } posts
            ? posts.GetProperty("posts").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).ToHashSet()
            : []);
        var openedPosts = new HashSet<Guid>();
        foreach (var (_, markers) in data.Markers)
        {
            using var resp = await client.GetAsync($"/api/panel/posts/{markers.Post}");
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.Forbidden], raw);
            if (resp.StatusCode != HttpStatusCode.OK) continue;
            openedPosts.Add(markers.Post);
            Add("announcements.existing", markers.Post);
        }
        openedPosts.Should().BeEquivalentTo(listedPosts);

        return keys;
    }

    /// <summary>200 gövdesi ya da bölüm kapalıysa (403 <c>section-forbidden</c>) null; başka her durum testi düşürür.</summary>
    private static async Task<JsonElement?> ReadAsync(HttpClient client, string path)
    {
        using var resp = await client.GetAsync(path);
        var raw = await resp.Content.ReadAsStringAsync();
        if (resp.StatusCode == HttpStatusCode.Forbidden)
        {
            Title(raw).Should().Be(PanelAccessFilter.SectionForbiddenTitle, path);
            return null;
        }
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{path}: {raw}");
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    /// <summary>Yeni duyuru (ayrı kopya): her geçerli eleman bir duyuru yayımlar, yazıldığı lisans ölçülür.</summary>
    private async Task<HashSet<ScopeKey>> NewAnnouncementAsync(
        Replay replay, DateTimeOffset at, string hash, string credential, Dictionary<string, List<string>> xRows)
    {
        await using var copy = await CopyAsync(replay, at, hash, xRows);
        var keys = new HashSet<ScopeKey>();
        foreach (var op in copy.Valid)
        {
            using var client = await LoginAsync(copy.Factory, op.Email, credential);
            using var resp = await client.PostAsJsonAsync("/api/panel/posts", new { type = "text", textBody = "duyuru" });
            var raw = await resp.Content.ReadAsStringAsync();
            if (resp.StatusCode == HttpStatusCode.Forbidden)
            {
                Title(raw).Should().Be(PanelAccessFilter.SectionForbiddenTitle);
                continue;
            }
            resp.StatusCode.Should().Be(HttpStatusCode.Created, raw);
            var id = JsonDocument.Parse(raw).RootElement.GetProperty("id").GetGuid();
            keys.Add(new ScopeKey(op.Id, "announcements.new", await LicenseOfAsync(copy.Connection, "BroadcastPosts", id)));
        }
        output.WriteLine($"yeni duyuru: {keys.Count}");
        return keys;
    }

    /// <summary>
    /// Katalog yazımı (ayrı kopya): her geçerli eleman bir kategori açar, yazıldığı lisans <c>catalog.write</c> olarak
    /// ölçülür. 403 alan elemanın anahtarı yoktur; çağıran bunu X'in katalog kümesiyle eleman başına karşılaştırır.
    /// </summary>
    private async Task<HashSet<ScopeKey>> CatalogWriteAsync(
        Replay replay, DateTimeOffset at, string hash, string credential, Dictionary<string, List<string>> xRows)
    {
        await using var copy = await CopyAsync(replay, at, hash, xRows);
        var keys = new HashSet<ScopeKey>();
        foreach (var op in copy.Valid)
        {
            using var client = await LoginAsync(copy.Factory, op.Email, credential);
            using var resp = await client.PostAsJsonAsync("/api/panel/categories",
                new { name = $"kategori-{Guid.NewGuid():N}", parentCategoryId = (Guid?)null, sortOrder = 0 });
            var raw = await resp.Content.ReadAsStringAsync();
            if (resp.StatusCode == HttpStatusCode.Forbidden)
            {
                Title(raw).Should().Be(PanelAccessFilter.SectionForbiddenTitle);
                continue;
            }
            resp.StatusCode.Should().Be(HttpStatusCode.Created, raw);
            var id = JsonDocument.Parse(raw).RootElement.GetProperty("id").GetGuid();
            keys.Add(new ScopeKey(op.Id, "catalog.write", await LicenseOfAsync(copy.Connection, "Categories", id)));
        }
        keys.Should().NotBeEmpty();
        return keys;
    }

    /// <summary>
    /// Dekont kararı (ayrı kopya): L1'e bağlı personel L2 dekontunu onaylar; karar L2'de ve tek satırdır. Stok elemanı 403,
    /// yabancı hesabın personeli 404 alır; personel yabancı dekontu da onaylayamaz. Başka hiçbir ödeme satırı değişmez.
    /// </summary>
    private async Task ReceiptDecisionAsync(Replay replay, DateTimeOffset at, string hash, string credential,
        Dictionary<string, List<string>> xRows, IReadOnlySet<ScopeKey> reference)
    {
        await using var copy = await CopyAsync(replay, at, hash, xRows);
        var scope = copy.Data.Scope;
        var target = copy.Data.Markers[scope.L2].Receipt;
        var foreignReceipt = copy.Data.Markers[scope.ForeignLicense].Receipt;
        reference.Should().Contain(new ScopeKey(scope.StaffOnL1, "payments.receipts", scope.L2));
        reference.Should().NotContain(k => k.OperatorId == scope.StockOnL2 && k.Operation.StartsWith("payments"));
        var before = await TableRowsAsync(copy.Connection, "Payments");

        using (var stock = await LoginAsync(copy.Factory, Email(copy, scope.StockOnL2), credential))
        using (var resp = await stock.PostAsync($"/api/panel/payments/{target}/approve", null))
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, "X'te stok elemanı dekont kararı veremez");
        var foreignStaff = copy.Valid.Single(o => copy.Data.AccountOf[o.LicenseId] == copy.Data.AccountOf[scope.ForeignLicense]);
        using (var stranger = await LoginAsync(copy.Factory, foreignStaff.Email, credential))
        using (var resp = await stranger.PostAsync($"/api/panel/payments/{target}/approve", null))
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound, "yabancı hesabın dekontu bulunmaz");
        (await TableRowsAsync(copy.Connection, "Payments")).Should().Equal(before, "reddedilen kararlar hiçbir şey yazmaz");

        using var staff = await LoginAsync(copy.Factory, Email(copy, scope.StaffOnL1), credential);
        using (var resp = await staff.PostAsync($"/api/panel/payments/{foreignReceipt}/approve", null))
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using (var resp = await staff.PostAsync($"/api/panel/payments/{target}/approve", null))
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());

        var after = await TableRowsAsync(copy.Connection, "Payments");
        after.Except(before).Should().ContainSingle().Which.Should().Contain($"Id={target}")
            .And.Contain($"LicenseId={scope.L2}").And.Contain($"ApprovedByOperatorId={scope.StaffOnL1}");
        before.Except(after).Should().ContainSingle().Which.Should().Contain($"Id={target}");
    }

    /// <summary>
    /// Banka eşleştirmesi (ayrı kopya): L1'e bağlı personel L3 dekontunu onaylarken adaylar yalnız L3'ün banka ödemesidir;
    /// "Aynı ödeme" seçimi olayı L3'e yazar.
    /// </summary>
    private async Task BankMatchingAsync(Replay replay, DateTimeOffset at, string hash, string credential,
        Dictionary<string, List<string>> xRows, IReadOnlySet<ScopeKey> reference)
    {
        await using var copy = await CopyAsync(replay, at, hash, xRows);
        var scope = copy.Data.Scope;
        reference.Should().Contain(new ScopeKey(scope.StaffOnL1, "payments.receipts", scope.L3));
        reference.Should().Contain(new ScopeKey(scope.StaffOnL1, "payments.bank", scope.L3));
        using var staff = await LoginAsync(copy.Factory, Email(copy, scope.StaffOnL1), credential);

        using (var resp = await staff.PostAsync($"/api/panel/payments/{copy.Data.ChoiceReceipt}/approve", null))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
            using var doc = JsonDocument.Parse(raw);
            doc.RootElement.GetProperty("title").GetString().Should().Be("bank-payment-choice-required");
            doc.RootElement.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("paymentId").GetGuid())
                .Should().Equal(copy.Data.BankPayment);
        }
        (await TableRowsAsync(copy.Connection, "BankDecisionEvents")).Should().BeEmpty();

        using (var resp = await staff.PostAsJsonAsync($"/api/panel/payments/{copy.Data.ChoiceReceipt}/approve",
                   new { bankChoice = "same", bankPaymentIds = new[] { copy.Data.BankPayment } }))
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
        (await TableRowsAsync(copy.Connection, "BankDecisionEvents")).Should().ContainSingle().Which
            .Should().Contain($"LicenseId={scope.L3}").And.Contain($"PaymentId={copy.Data.ChoiceReceipt}")
            .And.Contain($"RelatedPaymentId={copy.Data.BankPayment}").And.Contain($"OperatorId={scope.StaffOnL1}");
    }

    private static string Email(Copy copy, Guid operatorId) => copy.Data.Operators.Single(o => o.Id == operatorId).Email;

    // ================================================================================================================
    // LisansAcilinca_EskiOturumDevamEtmez
    // ================================================================================================================

    public enum Opening
    {
        /// <summary>Y07: seçim dizili davet bağlı lisansı açar.</summary>
        Davet,

        /// <summary>Y09: sahibin ilk seçim kaydı (mevcut seçimi onaylama) bağlı lisansı açar.</summary>
        Secim,
    }

    /// <summary>Eski panel sayılan başlıklar: yok, bozuk, eşik altı.</summary>
    private static readonly (string Kind, string? Value)[] Stale = [("yok", null), ("bozuk", "panel"), ("esikAlti", "3.3.9")];

    private static readonly string[] SessionTables =
        ["OperatorUsers", "OperatorRefreshSessions", "OperatorRefreshTokens", "Payments", "PushDevices", "Licenses"];

    [Theory]
    [InlineData(Opening.Davet)]
    [InlineData(Opening.Secim)]
    public async Task LisansAcilinca_EskiOturumDevamEtmez(Opening opening)
    {
        var connection = await sql.CreateDatabaseAsync();
        var seed = await SeedOpeningAsync(connection);
        await using var factory = new CutoverFactory(connection);
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
        using var http = factory.CreateClient();
        (await MasksAsync(connection, seed.OnL1, seed.OnL2)).Should().Equal((int)PanelSection.All, (int)PanelSection.All);

        // Açılış öncesi: L1 ve L2 elemanları eski (başlıksız) panelle oturum açar ve çalışır.
        var e1 = await ReadLoginAsync(await SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-login", null, null,
            new { email = seed.OnL1Email, password = seed.Credential }));
        var e2 = await ReadLoginAsync(await SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-login", null, null,
            new { email = seed.OnL2Email, password = seed.Credential }));
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Get, "/api/panel/payments", e1.Token, null), HttpStatusCode.OK,
            "açılıştan önce eski panel çalışır");
        var owner = await ReadLoginAsync(await SendAsync(http, HttpMethod.Post, "/api/v1/auth/login", null, null,
            new { email = seed.OwnerEmail, password = seed.Credential }));

        // Yalnız L1 açılır.
        string[] all = PanelSections.Keys(PanelSection.All);
        (string Email, string Password)? invited = null;
        if (opening == Opening.Davet)
        {
            var email = $"{Guid.NewGuid():N}@example.test";
            var password = $"pwd-{Guid.NewGuid():N}";
            await ExpectStatusAsync(SendAsync(http, HttpMethod.Post, "/api/panel/operators", owner.Token, null,
                new { email, name = "Ekip", password, permissions = new[] { "orders" } }), HttpStatusCode.Created, "davet");
            invited = (email, password);
        }
        else
        {
            await ExpectStatusAsync(SendAsync(http, HttpMethod.Put, $"/api/panel/operators/{seed.OnL1}/permissions",
                owner.Token, null, new { permissions = all, expectedPermissions = all }), HttpStatusCode.OK, "ilk seçim");
        }
        var openedAt = await OpenedAtAsync(connection, seed.L1);
        openedAt.Should().NotBeNull("L1 açıldı");
        (await OpenedAtAsync(connection, seed.L2)).Should().BeNull("yalnız L1 açılır");

        // Eski panel: hiçbir istek geçmez, hiçbir satır değişmez.
        var before = await SnapshotAsync(connection, SessionTables);
        foreach (var (kind, version) in Stale)
        {
            await ExpectUpdateRequiredAsync(SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-login", null, version,
                new { email = seed.OnL1Email, password = seed.Credential }), $"giriş · {kind}");
            if (invited is { } who)
                await ExpectUpdateRequiredAsync(SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-login", null, version,
                    new { email = who.Email, password = who.Password }), $"davetli giriş · {kind}");
            await ExpectUpdateRequiredAsync(SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-refresh", null, version,
                new { refreshToken = e1.RefreshToken }), $"yenileme · {kind}");
            await ExpectUpdateRequiredAsync(SendAsync(http, HttpMethod.Get, "/api/panel/access", e1.Token, version),
                $"erişim · {kind}");
            await ExpectUpdateRequiredAsync(SendAsync(http, HttpMethod.Get, "/api/panel/payments", e1.Token, version),
                $"okuma · {kind}");
            await ExpectUpdateRequiredAsync(SendAsync(http, HttpMethod.Post, $"/api/panel/payments/{seed.Receipt}/reject",
                e1.Token, version, new { reason = "okunmuyor" }), $"yazma · {kind}");
            await ExpectUpdateRequiredAsync(SendAsync(http, HttpMethod.Post, "/api/panel/devices", e1.Token, version,
                new { deviceId = $"dev-{Guid.NewGuid():N}", platform = Android, pushToken = $"fcm-{Guid.NewGuid():N}" }),
                $"cihaz kaydı · {kind}");
        }
        (await SnapshotAsync(connection, SessionTables)).Should().BeEquivalentTo(before,
            "sürüm reddi oturum, yenileme, son giriş, ödeme, cihaz ve lisans satırına dokunmaz");

        // Olağan kurallar: başlıksız sahip, açılmamış L2'nin elemanı.
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Get, "/api/panel/payments", owner.Token, null), HttpStatusCode.OK,
            "başlıksız sahip");
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Get, "/api/panel/access", e2.Token, null), HttpStatusCode.OK,
            "açılmamış L2 erişim");
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Get, "/api/panel/payments", e2.Token, null), HttpStatusCode.OK,
            "açılmamış L2 okuma");
        await ReadLoginAsync(await SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-refresh", null, null,
            new { refreshToken = e2.RefreshToken }));
        // Sürüm kapısı hesaba değil elemanın bağlı lisansına bakar: aynı hesabın L1'i açık olsa da L2 elemanı eski
        // panelle yeniden giriş yapabilir.
        await ReadLoginAsync(await SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-login", null, null,
            new { email = seed.OnL2Email, password = seed.Credential }));
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Post, "/api/panel/devices", e2.Token, null,
            new { deviceId = $"dev-{Guid.NewGuid():N}", platform = Android, pushToken = $"fcm-{Guid.NewGuid():N}" }),
            HttpStatusCode.NoContent, "açılmamış L2 cihaz kaydı");
        (await OpenedAtAsync(connection, seed.L2)).Should().BeNull("L2'nin elemanının istekleri L2'yi açmaz");

        // Eşikteki panel: aynı yenileme değeri bir kez çalışır, aynı erişim jetonu geçer.
        var min = OperatorPanelTestKit.MinPanel;
        var renewed = await ReadLoginAsync(await SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-refresh", null, min,
            new { refreshToken = e1.RefreshToken }));
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-refresh", null, min,
            new { refreshToken = e1.RefreshToken }), HttpStatusCode.Unauthorized, "tüketilmiş değer");
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Get, "/api/panel/access", e1.Token, min), HttpStatusCode.OK,
            "aynı erişim, eşik");
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Get, "/api/panel/payments", renewed.Token, min), HttpStatusCode.OK,
            "okuma, eşik");
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Post, "/api/panel/devices", renewed.Token, min,
            new
            {
                deviceId = $"dev-{Guid.NewGuid():N}", platform = Android, pushToken = $"fcm-{Guid.NewGuid():N}",
                bindingId = Guid.NewGuid(),
            }), HttpStatusCode.NoContent, "cihaz kaydı, eşik");
        await ReadLoginAsync(await SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-login", null, "3.10.0",
            new { email = seed.OnL1Email, password = seed.Credential }));
        if (invited is { } current)
            await ReadLoginAsync(await SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-login", null, min,
                new { email = current.Email, password = current.Password }));

        // Güncel panelde yalnız customers kapalı: sipariş ayrıntısı önbelleksiz gelir, müşteri bağı yok.
        string[] noCustomers = PanelSections.Keys(PanelSection.All & ~PanelSection.Customers);
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Put, $"/api/panel/operators/{seed.OnL1}/permissions",
            owner.Token, null, new { permissions = noCustomers, expectedPermissions = all }), HttpStatusCode.OK, "customers kapalı");
        using (var resp = await SendAsync(http, HttpMethod.Get, $"/api/panel/sessions/{seed.Session}/orders?view=orders",
                   renewed.Token, min))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            resp.Headers.CacheControl?.NoStore.Should().BeTrue("CSV ve ekran yanıtı önbelleğe alınmaz");
            var row = JsonDocument.Parse(raw).RootElement.EnumerateArray().Should().ContainSingle().Subject;
            row.GetProperty("id").GetGuid().Should().Be(seed.Order);
            (!row.TryGetProperty("customerId", out var customerId) || customerId.ValueKind == JsonValueKind.Null)
                .Should().BeTrue("müşteri bölümü kapalıyken müşteri bağı dönmez");
        }
        // CSV'nin kaynağı rapor görünümü: aynı yayının satırı önbelleksiz gelir, sipariş ve müşteri kimliği taşımaz.
        using (var resp = await SendAsync(http, HttpMethod.Get, $"/api/panel/sessions/{seed.Session}/orders?view=reports",
                   renewed.Token, min))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            resp.Headers.CacheControl?.NoStore.Should().BeTrue("CSV yanıtı önbelleğe alınmaz");
            var row = JsonDocument.Parse(raw).RootElement.EnumerateArray().Should().ContainSingle().Subject;
            foreach (var field in new[] { "id", "customerId" })
                row.TryGetProperty(field, out _).Should().BeFalse($"rapor satırında {field} yok");
        }

        // Yalnız catalog kapalı: stok listesi ve ürün ayrıntısı çalışır, katalog alanları dönmez, katalog görünümü 403.
        string[] noCatalog = PanelSections.Keys(PanelSection.All & ~PanelSection.Catalog);
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Put, $"/api/panel/operators/{seed.OnL1}/permissions",
            owner.Token, null, new { permissions = noCatalog, expectedPermissions = noCustomers }), HttpStatusCode.OK,
            "catalog kapalı");
        using (var resp = await SendAsync(http, HttpMethod.Get, "/api/panel/products?view=stock", renewed.Token, min))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            var items = JsonDocument.Parse(raw).RootElement.GetProperty("items").EnumerateArray().ToList();
            items.Select(p => p.GetProperty("id").GetGuid()).Should().Equal(seed.Product);
            foreach (var field in new[] { "defaultPrice", "shelfLocation", "categoryId", "isArchived" })
                items[0].TryGetProperty(field, out _).Should().BeFalse($"stok listesi satırında {field} yok");
        }
        using (var resp = await SendAsync(http, HttpMethod.Get, $"/api/panel/products/{seed.Product}?view=stock",
                   renewed.Token, min))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            var product = JsonDocument.Parse(raw).RootElement;
            product.GetProperty("id").GetGuid().Should().Be(seed.Product);
            foreach (var field in new[] { "defaultPrice", "cost", "shelfLocation", "categoryId", "photos" })
                product.TryGetProperty(field, out _).Should().BeFalse($"stok kartında {field} yok");
        }
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Get, "/api/panel/products?view=catalog", renewed.Token, min),
            HttpStatusCode.Forbidden, "katalog görünümü kapalı");

        // Çıkış eski panelde de çalışır; çıkılan oturum yenilenemez.
        var logout = await ReadLoginAsync(await SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-login", null, min,
            new { email = seed.OnL1Email, password = seed.Credential }));
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-logout", logout.Token, null,
            new { refreshToken = logout.RefreshToken }), HttpStatusCode.NoContent, "başlıksız çıkış");
        await ExpectStatusAsync(SendAsync(http, HttpMethod.Post, "/api/v1/auth/operator-refresh", null, min,
            new { refreshToken = logout.RefreshToken }), HttpStatusCode.Unauthorized, "çıkılan oturum");

        (await OpenedAtAsync(connection, seed.L1)).Should().Be(openedAt, "sonraki seçimler açılış zamanını değiştirmez");
        (await OpenedAtAsync(connection, seed.L2)).Should().BeNull();
    }

    private sealed record OpeningSeed(
        Guid Owner, string OwnerEmail, Guid L1, Guid L2, Guid OnL1, string OnL1Email, Guid OnL2, string OnL2Email,
        string Credential, Guid Receipt, Guid Session, Guid Order, Guid Product);

    /// <summary>
    /// Sahip, iki lisans ve iki personel göç öncesi şemaya eski sütunlarla yazılır, sonra gerçek göç uygulanır (masklar
    /// doldurmadan, lisanslar kapalı). L1'e bekleyen dekont, yayın ve sipariş, ürün eklenir. Giriş bilgisi üretilir.
    /// </summary>
    private static async Task<OpeningSeed> SeedOpeningAsync(string connection)
    {
        var now = DateTimeOffset.UtcNow;
        await using (var db = Context(connection))
        {
            db.Database.IsSqlServer().Should().BeTrue();
            await db.GetService<IMigrator>().MigrateAsync(OperatorSectionsUpgrade.Migrations(db).Previous);
        }

        var credential = $"pwd-{Guid.NewGuid():N}";
        Guid owner, l1, l2, onL1, onL2;
        await using (var conn = new SqlConnection(connection))
        {
            await conn.OpenAsync();
            owner = await OperatorScopeSeed.CustomerAsync(conn, now);
            l1 = await OperatorScopeSeed.LicenseAsync(conn, owner, now.AddDays(-2), now.AddYears(1), bank: false);
            l2 = await OperatorScopeSeed.LicenseAsync(conn, owner, now.AddDays(-1), now.AddYears(1), bank: false);
            onL1 = await OperatorScopeSeed.OperatorAsync(conn, l1, OperatorRoles.Staff, now, revoked: false);
            onL2 = await OperatorScopeSeed.OperatorAsync(conn, l2, OperatorRoles.Staff, now, revoked: false);
            var hash = new PasswordHasher().Hash(credential);
            await ExecAsync(conn, "UPDATE dbo.OperatorUsers SET PasswordHash = @hash", ("@hash", hash));
            await ExecAsync(conn, "UPDATE dbo.Customers SET PasswordHash = @hash, EmailConfirmedAt = @now",
                ("@hash", hash), ("@now", now));
        }

        await using var context = Context(connection);
        await context.Database.MigrateAsync();
        var emails = await context.OperatorUsers.AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.Email);
        var ownerEmail = await context.Customers.AsNoTracking().Where(c => c.Id == owner).Select(c => c.Email).SingleAsync();

        var receipt = Guid.NewGuid();
        var session = Guid.NewGuid();
        var order = Guid.NewGuid();
        var product = Guid.NewGuid();
        context.Payments.Add(NewReceipt(receipt, l1, 120m, now.AddHours(-2), customer: null));
        context.StreamSessions.Add(NewSession(session, l1, now.AddHours(-3)));
        context.Orders.Add(NewOrder(order, l1, session, $"c-{Guid.NewGuid():N}", now.AddHours(-3)));
        context.Products.Add(NewProduct(product, l1, now));
        await context.SaveChangesAsync();

        return new OpeningSeed(owner, ownerEmail, l1, l2, onL1, emails[onL1], onL2, emails[onL2], credential,
            receipt, session, order, product);
    }

    private sealed record LoginBody(string Token, string RefreshToken);

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string? token, string? version, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (version is not null) request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, version);
        return await client.SendAsync(request);
    }

    private static async Task<LoginBody> ReadLoginAsync(HttpResponseMessage resp)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            return JsonSerializer.Deserialize<LoginBody>(raw, Web)!;
        }
    }

    private static async Task ExpectStatusAsync(Task<HttpResponseMessage> send, HttpStatusCode status, string because)
    {
        using var resp = await send;
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(status, $"{because} (başlık: {Title(raw)})");
    }

    private static async Task ExpectUpdateRequiredAsync(Task<HttpResponseMessage> send, string because)
    {
        using var resp = await send;
        var raw = await resp.Content.ReadAsStringAsync();
        // Hata iletisine gövde yazılmaz: yanlışlıkla 200 dönen giriş belirteç taşır.
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{because} (başlık: {Title(raw)})");
        using var doc = JsonDocument.Parse(raw);
        doc.RootElement.GetProperty("title").GetString().Should().Be(OperatorPanelVersion.ProblemTitle, because);
        doc.RootElement.GetProperty("detail").GetString().Should().Be("Paneli güncelleyin", because);
    }

    /// <summary>Problem gövdesinin başlığı; gövde problem değilse null (belirteç ya da kimlik metne çıkmaz).</summary>
    private static string? Title(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.TrimStart()[0] != '{') return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }

    private static async Task<int?[]> MasksAsync(string connection, params Guid[] operators)
    {
        await using var context = Context(connection);
        var masks = await context.OperatorUsers.AsNoTracking().Where(o => operators.Contains(o.Id))
            .ToDictionaryAsync(o => o.Id, o => o.SectionMask);
        return operators.Select(o => masks[o]).ToArray();
    }

    private static async Task<DateTimeOffset?> OpenedAtAsync(string connection, Guid license)
    {
        await using var context = Context(connection);
        return await context.Licenses.AsNoTracking().Where(l => l.Id == license)
            .Select(l => l.OperatorSectionsEnabledAt).SingleAsync();
    }

    // ================================================================================================================
    // Kopyalar ve tohum
    // ================================================================================================================

    /// <summary>Lisansın iz kayıtları: her işin bu lisansta bir kaydı.</summary>
    private sealed record LicenseMarkers(
        Guid Receipt, Guid Session, Guid Order, Guid Product, Guid Customer, Guid Conversation, Guid Post);

    private sealed record Operator(Guid Id, Guid LicenseId, string Email, string Role);

    private sealed record CutoverData(
        OperatorScopeSeed Scope,
        IReadOnlyDictionary<Guid, Guid> AccountOf,
        IReadOnlyDictionary<Guid, LicenseMarkers> Markers,
        IReadOnlyDictionary<Guid, Guid> MarkerLicense,
        IReadOnlyList<Operator> Operators,
        Guid ChoiceReceipt,
        Guid BankPayment);

    /// <summary>Göç uygulanmış A kopyası ve onun gerçek SQL Server fabrikası.</summary>
    private sealed class Copy(string connection, CutoverData data, CutoverFactory factory) : IAsyncDisposable
    {
        public string Connection { get; } = connection;
        public CutoverData Data { get; } = data;
        public CutoverFactory Factory { get; } = factory;

        public IReadOnlyList<Operator> Valid =>
            Data.Operators.Where(o => !Data.Scope.InactiveOperators.Contains(o.Id)).ToList();

        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }

    /// <summary>
    /// Yeni veritabanı: aynı kimliklerle X verisi, X ile satır satır aynı olduğu doğrulanır, sonra gerçek göç uygulanır.
    /// </summary>
    private async Task<Copy> CopyAsync(
        Replay replay, DateTimeOffset at, string hash, Dictionary<string, List<string>> before)
    {
        var connection = await sql.CreateDatabaseAsync();
        var data = await SeedAsync(connection, replay.Start(), at, hash);
        (await DataRowsAsync(connection)).Should().BeEquivalentTo(before, "kopyalar aynı başlangıç verisini taşır");
        await using (var db = Context(connection))
            await db.Database.MigrateAsync();
        var factory = new CutoverFactory(connection);
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
        return new Copy(connection, data, factory);
    }

    /// <summary>
    /// Göç öncesi şema, Y00 verisi (eski sütunlarla), tek giriş özeti ve her lisansta iz kayıtları. L3'e (ilk banka
    /// lisansı) banka seçimi isteyen dekont ve onun banka ödemesi eklenir; L3 zaten banka lisansı olduğu için seçim değişmez.
    /// </summary>
    private static async Task<CutoverData> SeedAsync(string connection, Replay.Cursor ids, DateTimeOffset at, string hash)
    {
        await using (var db = Context(connection))
        {
            db.Database.IsSqlServer().Should().BeTrue();
            await db.GetService<IMigrator>().MigrateAsync(OperatorSectionsUpgrade.Migrations(db).Previous);
        }

        OperatorScopeSeed scope;
        var accountOf = new Dictionary<Guid, Guid>();
        var operators = new List<Operator>();
        await using (var conn = new SqlConnection(connection))
        {
            await conn.OpenAsync();
            scope = await OperatorScopeSeed.InsertAsync(conn, ids.NewId, at);
            await ExecAsync(conn, "UPDATE dbo.OperatorUsers SET PasswordHash = @hash", ("@hash", hash));
            await using (var cmd = new SqlCommand("SELECT Id, CustomerId FROM dbo.Licenses", conn))
            await using (var reader = await cmd.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                    accountOf.Add(reader.GetGuid(0), reader.GetGuid(1));
            await using (var cmd = new SqlCommand("SELECT Id, LicenseId, Email, Role FROM dbo.OperatorUsers", conn))
            await using (var reader = await cmd.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                    operators.Add(new Operator(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3)));
        }

        // İz kayıtları göç öncesi şemaya yazılır; bu tabloları göç değiştirmez.
        var markers = new Dictionary<Guid, LicenseMarkers>();
        var markerLicense = new Dictionary<Guid, Guid>();
        await using var context = Context(connection);
        var n = 0;
        foreach (var license in accountOf.Keys.OrderBy(l => l))
        {
            n++;
            var m = new LicenseMarkers(ids.NewId(), ids.NewId(), ids.NewId(), ids.NewId(), ids.NewId(), ids.NewId(),
                ids.NewId());
            markers.Add(license, m);
            foreach (var id in new[] { m.Receipt, m.Session, m.Product, m.Customer, m.Conversation, m.Post })
                markerLicense.Add(id, license);
            var t = at.AddHours(-n);
            // Müşteri yalnız eski sütunlarla: güncel model fatura bloğu göçünün (CustomerInvoiceBlock) sütunlarını yazardı.
            await PreInvoiceBlockRows.InsertProjectionAsync(context, new WpfCustomerProjection
            {
                Id = m.Customer, LicenseId = license, Platform = "instagram", Username = $"alici_{m.Customer:N}",
                UpdatedAt = t,
            });
            context.Payments.Add(NewReceipt(m.Receipt, license, 100m + n, t, customer: null));
            // Yayın yalnız eski sütunlarla: güncel model sonraki bir göçün sütununu (D02 OffBroadcastDay) da yazardı.
            await InsertLegacySessionAsync(context, NewSession(m.Session, license, t));
            // Sipariş de öyle: güncel model iade göçünün (G10) sütunlarını yazardı.
            await PreOrderReturnsRows.InsertOrderAsync(context,
                NewOrder(m.Order, license, m.Session, m.Customer.ToString("N"), t));
            context.Products.Add(NewProduct(m.Product, license, t));
            context.WaConversations.Add(new WaConversation
            {
                Id = m.Conversation, LicenseId = license,
                CustomerPhone = LabelRuleApplier.ToConversationPhone(ids.Next(TestPhone.NewE164))!,
                PhoneNumberId = "PNID_1", Status = "open", CreatedAt = t,
            });
            context.BroadcastPosts.Add(new BroadcastPost
            {
                Id = m.Post, LicenseId = license, Type = BroadcastPostType.Text, TextBody = "iz",
                CreatedAt = t, ExpiresAt = at.AddDays(30), IsPinned = false,
            });
        }

        // L3: banka seçimi isteyen dekont ve aynı müşterinin onaylı banka ödemesi.
        var l3 = scope.L3;
        var choice = ids.NewId();
        var bank = ids.NewId();
        var transaction = ids.NewId();
        var paidAt = at.AddMinutes(-90);
        context.Payments.Add(NewReceipt(choice, l3, 450m, paidAt, customer: markers[l3].Customer));
        context.Payments.Add(new Payment
        {
            Id = bank, LicenseId = l3, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.BankHuman, Amount = 450m, PaidAt = paidAt.AddHours(-1), PayerName = "",
            ReferansNo = $"bank:{transaction:N}:1", WpfCustomerId = markers[l3].Customer, BankTransactionId = transaction,
            ApprovedAt = paidAt.AddMinutes(-30), CreatedAt = paidAt.AddMinutes(-30), UpdatedAt = paidAt.AddMinutes(-30),
        });
        markerLicense.Add(choice, l3);
        await context.SaveChangesAsync();

        return new CutoverData(scope, accountOf, markers, markerLicense, operators, choice, bank);
    }

    private static Payment NewReceipt(Guid id, Guid license, decimal amount, DateTimeOffset paidAt, Guid? customer) => new()
    {
        Id = id, LicenseId = license, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{id:N}", PayerName = "Alici",
        Status = PaymentStatus.Pending, WpfCustomerId = customer, CreatedAt = paidAt, UpdatedAt = paidAt,
    };

    private static StreamSession NewSession(Guid id, Guid license, DateTimeOffset at) => new()
    {
        Id = id, LicenseId = license, Title = "Yayın", StartedAt = at, EndedAt = at.AddMinutes(30), Platforms = "instagram",
        UpdatedAt = at,
    };

    private static Task<int> InsertLegacySessionAsync(LicenseDbContext db, StreamSession s) => db.Database.ExecuteSqlAsync($"""
        INSERT INTO [StreamSessions] ([Id], [LicenseId], [Title], [StartedAt], [EndedAt], [Platforms], [UpdatedAt])
        VALUES ({s.Id}, {s.LicenseId}, {s.Title}, {s.StartedAt}, {s.EndedAt}, {s.Platforms}, {s.UpdatedAt})
        """);

    private static Order NewOrder(Guid id, Guid license, Guid session, string customerId, DateTimeOffset at) => new()
    {
        Id = id, LicenseId = license, SessionId = session, CustomerId = customerId, Platform = "instagram",
        Username = "@izleyici", DisplayName = "İzleyici", MessageText = "x", Code = "K1", Price = 100m, AddedAt = at,
        PrintedAt = at, UpdatedAt = at,
    };

    private static Product NewProduct(Guid id, Guid license, DateTimeOffset at) => new()
    {
        Id = id, LicenseId = license, Code = "A1", Name = "Tişört", DefaultPrice = 100m, Cost = 40m, CreatedAt = at,
        UpdatedAt = at,
    };

    // ================================================================================================================
    // Bağımsız SQL
    // ================================================================================================================

    /// <summary>Kopyaların aynı başlangıç verisini taşıdığını gösteren tablolar.</summary>
    private static readonly string[] DataTables =
    [
        "Customers", "Licenses", "OperatorUsers", "Payments", "StreamSessions", "Orders", "Products",
        "WpfCustomerProjections", "WaConversations", "BroadcastPosts",
    ];

    private static Task<Dictionary<string, List<string>>> DataRowsAsync(string connection) =>
        SnapshotAsync(connection, DataTables);

    /// <summary>Tabloların bütün satırları (satır sürümü sütunları hariç), sıralı metin olarak.</summary>
    private static async Task<Dictionary<string, List<string>>> SnapshotAsync(string connection, string[] tables)
    {
        var snapshot = new Dictionary<string, List<string>>();
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        foreach (var table in tables)
            snapshot[table] = await RowsAsync(conn, table);
        return snapshot;
    }

    private static async Task<List<string>> TableRowsAsync(string connection, string table)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        return await RowsAsync(conn, table);
    }

    private static async Task<List<string>> RowsAsync(SqlConnection conn, string table)
    {
        var rows = new List<string>();
        await using var cmd = new SqlCommand($"SELECT * FROM [{table}]", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(string.Join(";", Enumerable.Range(0, reader.FieldCount)
                .Where(i => reader.GetDataTypeName(i) is not ("timestamp" or "rowversion"))
                .Select(i => $"{reader.GetName(i)}={Format(reader.GetValue(i))}")));
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static string Format(object value) => value switch
    {
        DBNull => "∅",
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        byte[] b => Convert.ToHexString(b),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private static async Task<Guid> LicenseOfAsync(string connection, string table, Guid id)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand($"SELECT LicenseId FROM [{table}] WHERE Id = @id", conn);
        cmd.Parameters.AddWithValue("@id", id);
        return (Guid)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<int> LicensesOpenedAsync(string connection)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT COUNT(*) FROM dbo.Licenses WHERE OperatorSectionsEnabledAt IS NOT NULL", conn);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecAsync(SqlConnection conn, string text, params (string Name, object Value)[] args)
    {
        await using var cmd = new SqlCommand(text, conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static LicenseDbContext Context(string connection) =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connection).Options);

    private static async Task<HttpClient> LoginAsync(ApiFactory factory, string email, string password)
    {
        var client = factory.CreateClient().WithCurrentPanel();
        using var resp = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", JsonSerializer.Deserialize<LoginBody>(raw, Web)!.Token);
        return client;
    }

    /// <summary>
    /// Aynı değer dizisini her kopyaya yeniden veren kaynak: ilk imleç değerleri üretir, sonrakiler aynı sırayla tekrarlar.
    /// </summary>
    private sealed class Replay
    {
        private readonly List<object> _values = [];

        public Cursor Start() => new(this);

        public sealed class Cursor(Replay owner)
        {
            private int _next;

            public Guid NewId() => Next(Guid.NewGuid);

            public T Next<T>(Func<T> make) where T : notnull
            {
                if (_next == owner._values.Count) owner._values.Add(make());
                return (T)owner._values[_next++];
            }
        }
    }

    /// <summary>Gerçek SQL Server; kutucuklu lisansın panel eşiği bağlı, başka varsayılan değişmez.</summary>
    private sealed class CutoverFactory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };
    }
}
