using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>
/// Y20: <c>returns</c> anahtarı tek başına yalnız iade uçlarını açar (iade planı G22–G29, <see cref="ReturnsActions"/>);
/// mevcut hiçbir panel işini açmaz, eski <c>staff</c> rolü de 256 maskesinde genel iş erişimi geri getirmez. Seçim
/// gerçek sahip PUT isteğiyle kaydedilir ve gerçek SQL Server üzerinde tam döngüde okunur. Her iade eylemi gerçek HTTP
/// ile aynı seçim matrisinde sınanır (<see cref="IadeUclari_YalnizIadeVeSahipGecer"/>).
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ReturnsAccessTests(SqlServerContainerFixture sql)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record OperatorDto(Guid Id, Guid LicenseId, string Email, string Role, string[] Permissions);
    private sealed record AccessDto(bool IsOwner, Guid CustomerId, Guid? OperatorId, Guid? LicenseId, string[] Permissions);
    private sealed record Member(Guid Id, string Email, string Password);
    private sealed record LoginBody(string Token, string? RefreshToken);

    /// <summary>İade bölümüyle işaretli panel eylemleri; her görev kendi eylemini ve aşağıdaki örneğini ekler.</summary>
    private static readonly string[] ReturnsActions =
    [
        "PanelReturnsController.Search",
        "PanelReturnsController.Orders",
        "PanelReturnsController.PendingExchanges",
        "PanelReturnsController.CloseExchange",
        "PanelReturnsController.Save",
        "PanelReturnsController.Result",
    ];

    /// <summary>İade uçlarını açmayan seçimler: yalnız stok (8), katalog+stok (12), iade dışındaki sekiz izin (255), boş (0).</summary>
    private static readonly int[] DeniedReturnsMasks =
    [
        (int)PanelSection.Stock,
        (int)(PanelSection.Catalog | PanelSection.Stock),
        (int)(PanelSection.All & ~PanelSection.Returns),
        (int)PanelSection.None,
    ];

    /// <summary>
    /// 256 seçimi saklanır ve altı iade eylemi kurulduğu için (G29) kullanılabilir bölümdür: yalnız iade uçlarını,
    /// her elemana açık oturum uçlarını ve kullanılabilir bölüm isteyen salt okunur Ekip ile cihaz kaydını açar. Stok,
    /// genel müşteri, sipariş ve diğer bütün iş uçları yetki kapısında kalır.
    /// </summary>
    [Fact]
    public async Task IadeAnahtari_Saklanir_YalnizIadeVeEkipAcar()
    {
        await using var factory = new ReturnsFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, customerId);

        // Göçteki eski 'staff': rol staff, dokuz bölüm açık. Aynı oturum değişiklikten önce Ekip'i açar.
        var member = await SeedOperatorAsync(factory, license, (int)PanelSection.All);
        using var client = await LoginAsync(factory, member);
        (await client.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK, "değişiklikten önce");

        // Sahip yalnız iadeyi bırakır; tekrar okumada maske 256, rol ve lisans aynı.
        var saved = await PutOkAsync(owner, member.Id, ["returns"], PanelSections.Keys(PanelSection.All));
        saved.Permissions.Should().Equal("returns");
        saved.Role.Should().Be(OperatorRoles.Staff);
        saved.LicenseId.Should().Be(license);
        (await MaskAsync(factory, member.Id)).Should().Be((int)PanelSection.Returns);
        (await ListAsync(owner)).Single(r => r.Id == member.Id).Permissions.Should().Equal("returns");

        // Elemanın kendi erişiminde yalnız bu anahtar.
        var access = await AccessAsync(client);
        access.IsOwner.Should().BeFalse();
        access.OperatorId.Should().Be(member.Id);
        access.LicenseId.Should().Be(license);
        access.Permissions.Should().Equal("returns");

        // Ekip salt okunur açık; stok, genel arama, genel müşteri ve sipariş aynı jetonla bir sonraki istekte 403.
        (await client.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK, "yalnız iade Ekip'i okur");
        foreach (var path in new[]
                 {
                     "/api/panel/stock/balances",
                     "/api/panel/search?q=ab",
                     "/api/panel/customers",
                     "/api/panel/sessions?view=orders",
                 })
        {
            await ExpectProblemAsync(await client.GetAsync(path), HttpStatusCode.Forbidden,
                PanelAccessFilter.SectionForbiddenTitle, path);
        }

        // İade bölümüyle işaretli eylemler yalnız iade uçları; her biri yalnız iadeyi ister.
        var endpoints = PanelEndpoints(factory);
        endpoints.Should().NotBeEmpty();
        var returnsEndpoints = endpoints.Where(e => (e.Rule.AnyOf & PanelSection.Returns) != 0).ToList();
        returnsEndpoints.Select(e => e.Name)
            .Should().BeEquivalentTo(ReturnsActions, "iade uçları iade planıyla, kendi envanter satırıyla gelir");
        returnsEndpoints.Should().OnlyContain(e => e.Rule.AnyOf == PanelSection.Returns);
        (PanelAccess.UsableSections & PanelSection.Returns).Should().Be(PanelSection.Returns, "altı iade eylemi kuruldu");

        // Mevcut hiçbir iş ucuna yalnız iadeyle erişilmez: her eylem yetki kapısında kalır, lisans filtresine,
        // bağlamaya ve eyleme girmez. Yalnız her elemana açık oturum uçları (erişim okuması, kendi cihazını kaldırma),
        // kullanılabilir bölüm isteyen Ekip okuması ile cihaz kaydı ve iade uçları kapıdan geçer; istek orada durdurulur.
        factory.Probe.Reset();
        var failures = new List<string>();
        var sessionOnly = new List<string>();
        var usable = new List<string>();
        foreach (var e in endpoints)
        {
            if (e.Rule.Audience == PanelAudience.AnyOperator)
            {
                sessionOnly.Add(e.Name);
                continue;
            }
            if (e.Rule.Audience == PanelAudience.UsableSection)
            {
                usable.Add(e.Name);
                continue;
            }
            if (e.Rule.AnyOf == PanelSection.Returns) continue;
            var title = e.Rule.Audience == PanelAudience.OwnerOnly
                ? PanelAccessFilter.OwnerOnlyTitle
                : PanelAccessFilter.SectionForbiddenTitle;
            await CollectAsync(failures, await SendAsync(client, e), HttpStatusCode.Forbidden, title, e.Name);
        }
        failures.Should().BeEmpty();
        factory.Probe.Snapshot().Should().BeEmpty("reddedilen istek yetki kapısından sonrasına ulaşmaz");
        sessionOnly.Should().BeEquivalentTo("PanelAccessController.Get", "PanelDevicesController.Unregister");
        usable.Should().BeEquivalentTo("PanelOperatorsController.List", "PanelDevicesController.Register");
        foreach (var e in endpoints.Where(e => e.Rule.Audience is PanelAudience.AnyOperator or PanelAudience.UsableSection)
                     .Concat(returnsEndpoints))
            await CollectAsync(failures, await SendAsync(client, e), (HttpStatusCode)PanelRouteProbeFilter.ReachedStatus,
                null, e.Name);
        failures.Should().BeEmpty();

        // Sahibin iade seçimi lisans sahibini etkilemez.
        (await owner.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// Her iade eylemi gerçek HTTP ile aynı seçimlerde: sahip ve yalnız iade (256) geçerli veride başarılı; yalnız stok,
    /// katalog+stok, iade dışındaki sekiz izin ve boş seçim 403 <c>section-forbidden</c>, anonim 401. Ret yetki kapısında
    /// kalır: kaynak filtresine, bağlamaya, iş sorgusuna ulaşmaz ve hiçbir satır yazmaz.
    /// </summary>
    [Fact]
    public async Task IadeUclari_YalnizIadeVeSahipGecer()
    {
        await using var factory = new ReturnsFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, customerId);
        await OpenSectionsAsync(factory, license);
        var data = await SeedReturnsDataAsync(factory, license);

        var cases = ReturnsCases(data);
        cases.Select(c => c.Action).Should().BeEquivalentTo(ReturnsActions, "her iade eyleminin kendi örneği olmalı");
        cases.Select(c => c.Action).Should().BeEquivalentTo(
            PanelEndpoints(factory).Where(e => (e.Rule.AnyOf & PanelSection.Returns) != 0).Select(e => e.Name));

        using var member = await LoginAsync(factory, await SeedOperatorAsync(factory, license, (int)PanelSection.Returns));
        var denied = new List<(int Mask, HttpClient Client)>();
        foreach (var mask in DeniedReturnsMasks)
            denied.Add((mask, await LoginAsync(factory, await SeedOperatorAsync(factory, license, mask))));
        using var anonymous = factory.CreateClient().WithCurrentPanel();

        var before = await WritesAsync(factory);
        factory.Probe.Reset();
        foreach (var c in cases)
        {
            foreach (var (mask, client) in denied)
                await ExpectProblemAsync(await c.Send(client), HttpStatusCode.Forbidden,
                    PanelAccessFilter.SectionForbiddenTitle, $"{c.Action} · maske {mask}");
            using var anonymousResp = await c.Send(anonymous);
            anonymousResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{c.Action} · anonim");
        }
        factory.Probe.Snapshot().Should().BeEmpty("reddedilen istek yetki kapısından sonrasına ve iş sorgusuna ulaşmaz");
        (await WritesAsync(factory)).Should().Be(before, "ret hiçbir satır yazmaz");

        foreach (var c in cases)
        {
            await c.ExpectOk(await c.Send(owner), $"{c.Action} · sahip");
            await c.ExpectOk(await c.Send(member), $"{c.Action} · yalnız iade");
        }
        foreach (var (_, client) in denied) client.Dispose();
    }

    /// <summary>
    /// G29: altı iade eylemi aynı oturumda güncel seçime göre karar verir. İki lisanslı sahibin B lisansındaki yalnız
    /// iade açık eleman altı eylemi B'de yapar; kaydettiği paketin sonucunu okur, diğer elemanın ve A lisansının paketini
    /// okuyamaz (404). Sahip PUT'uyla son izin (iade) kaldırılınca aynı jetonla sonuç okuma dahil altısı ve Ekip 403;
    /// reddedilen kayıt hiçbir satır yazmaz. İade geri verilince yalnız kendi paketi yeniden okunur; jeton yenilendikten
    /// sonra da eleman yalnız B'de işlem yapar. Katalog+stok (12) seçimi Ekip'i okur, iade eylemlerini açmaz.
    /// </summary>
    [Fact]
    public async Task AltiIadeEylemi_AyniOturumdaYetkiDegisir()
    {
        await using var factory = new ReturnsFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseA = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-2));
        var licenseB = await AddLicenseAsync(factory, customerId);
        await OpenSectionsAsync(factory, licenseA);
        await OpenSectionsAsync(factory, licenseB);
        var dataA = await SeedReturnsDataAsync(factory, licenseA, saveOrders: 1);
        var dataB = await SeedReturnsDataAsync(factory, licenseB, saveOrders: 4);

        var first = await SeedOperatorAsync(factory, licenseB, (int)PanelSection.Returns);
        var (member, refresh) = await LoginWithRefreshAsync(factory, first);
        using var other = await LoginAsync(factory, await SeedOperatorAsync(factory, licenseB, (int)PanelSection.Returns));

        // Altı eylem B'de; kayıt ve sonuç aynı yetkili aktörle.
        foreach (var c in ReturnsCases(dataB))
            await c.ExpectOk(await c.Send(member), $"{c.Action} · eleman B");
        var memberBatch = dataB.LastBatch;
        await ExpectResultAsync(await member.GetAsync($"/api/panel/returns/{memberBatch}"), memberBatch, "kendi paketi");

        await ExpectResultAsync(await SaveNextAsync(other, dataB), dataB.LastBatch, "diğer eleman kaydeder");
        var otherBatch = dataB.LastBatch;
        await ExpectResultAsync(await other.GetAsync($"/api/panel/returns/{otherBatch}"), otherBatch, "diğer elemanın paketi");
        await ExpectResultAsync(await SaveNextAsync(owner, dataA), dataA.LastBatch, "sahip A'da kaydeder");
        var ownerBatch = dataA.LastBatch;
        await ExpectResultAsync(await owner.GetAsync($"/api/panel/returns/{ownerBatch}"), ownerBatch, "sahip kendi lisansında");

        foreach (var (client, batch, because) in new[]
                 {
                     (member, otherBatch, "diğer elemanın paketi"),
                     (other, memberBatch, "başka elemanın paketi"),
                     (member, ownerBatch, "A lisansının paketi"),
                     (owner, memberBatch, "sahibin kapsamı ilk lisans (A)"),
                 })
            await ExpectProblemAsync(await client.GetAsync($"/api/panel/returns/{batch}"), HttpStatusCode.NotFound,
                "return-not-found", because);
        // A'nın satırı B'de bulunmaz.
        using (var foreign = await member.PostAsJsonAsync("/api/panel/returns",
                   SaveBody(Guid.NewGuid(), dataA.SaveCustomerId, Guid.NewGuid())))
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound, await foreign.Content.ReadAsStringAsync());

        // Yalnız iade Ekip'i salt okunur açar, stok ve genel arama kapalı.
        (await member.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK);
        await ExpectProblemAsync(await member.GetAsync("/api/panel/stock/balances"), HttpStatusCode.Forbidden,
            PanelAccessFilter.SectionForbiddenTitle, "stok");
        await ExpectProblemAsync(await member.GetAsync("/api/panel/search?q=ab"), HttpStatusCode.Forbidden,
            PanelAccessFilter.SectionForbiddenTitle, "genel arama");

        // Son izin kaldırılır: aynı jetonla altısı (sonuç okuma dahil) ve Ekip 403; ret hiçbir şey yazmaz.
        await PutOkAsync(owner, first.Id, [], ["returns"]);
        var before = await WritesAsync(factory);
        factory.Probe.Reset();
        foreach (var c in ReturnsCases(dataB))
            await ExpectProblemAsync(await c.Send(member), HttpStatusCode.Forbidden,
                PanelAccessFilter.SectionForbiddenTitle, $"{c.Action} · izin kaldırıldı");
        await ExpectProblemAsync(await member.GetAsync($"/api/panel/returns/{memberBatch}"), HttpStatusCode.Forbidden,
            PanelAccessFilter.SectionForbiddenTitle, "kendi paketinin sonucu da");
        await ExpectProblemAsync(await member.GetAsync("/api/panel/operators"), HttpStatusCode.Forbidden,
            PanelAccessFilter.SectionForbiddenTitle, "Ekip");
        factory.Probe.Snapshot().Should().BeEmpty("ret yetki kapısında kalır");
        (await WritesAsync(factory)).Should().Be(before, "reddedilen kayıt alacak, not, hareket ya da paket yazmaz");

        // İade geri verilir: kendi paketi okunur, diğer elemanınki yine kapalı.
        await PutOkAsync(owner, first.Id, ["returns"], []);
        await ExpectResultAsync(await member.GetAsync($"/api/panel/returns/{memberBatch}"), memberBatch, "izin geri geldi");
        await ExpectProblemAsync(await member.GetAsync($"/api/panel/returns/{otherBatch}"), HttpStatusCode.NotFound,
            "return-not-found", "diğer elemanın paketi yine kapalı");

        // Jeton yenilenir: eleman yalnız B'de kaydeder ve okur.
        using var renewed = await RefreshAsync(factory, refresh);
        await ExpectResultAsync(await SaveNextAsync(renewed, dataB), dataB.LastBatch, "yenilemeden sonra B");
        await ExpectResultAsync(await renewed.GetAsync($"/api/panel/returns/{dataB.LastBatch}"), dataB.LastBatch,
            "yenilemeden sonra sonuç");
        await ExpectProblemAsync(await renewed.GetAsync($"/api/panel/returns/{ownerBatch}"), HttpStatusCode.NotFound,
            "return-not-found", "yenilemeden sonra A kapalı");

        // Katalog+stok (12) aynı kalır: Ekip açık, iade eylemleri kapalı.
        using var catalogStock = await LoginAsync(factory,
            await SeedOperatorAsync(factory, licenseB, (int)(PanelSection.Catalog | PanelSection.Stock)));
        (await catalogStock.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK);
        await ExpectProblemAsync(await catalogStock.GetAsync($"/api/panel/returns/{memberBatch}"),
            HttpStatusCode.Forbidden, PanelAccessFilter.SectionForbiddenTitle, "12 iade sonucunu okumaz");
        member.Dispose();
    }

    /// <summary>
    /// G26: bakiye ucunun tek kuralı <c>stock</c> kalır. Açık değişim notu sayısı (<c>reservedCount</c>) ve yalnız nottan
    /// gelen 0 miktarlı satır ancak <c>stock</c> ve <c>returns</c> birlikte açıkken gelir (sahip ikisine de erişir).
    /// Yalnız stok, katalog+stok ve iade dışındaki sekiz izin aynı miktarları alır, ham yanıtta alan yoktur; yalnız iade
    /// 403 alır. İzin aynı oturumda değişince (Y09) sonraki GET yeni seçime göre cevaplanır; gerçek bakiyesi sıfır olan
    /// olağan satır her durumda kalır. Gerçek SQL Server: sayım sorgusu ve izin okuması gerçek veritabanında.
    /// </summary>
    [Fact]
    public async Task Bakiye_NotIcinIkiIzin()
    {
        await using var factory = new ReturnsFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, customerId);
        await OpenSectionsAsync(factory, license);
        var stock = await SeedStockNotesAsync(factory, license);
        var url = $"/api/panel/stock/balances?productId={stock.ProductId}";

        BalanceRow[] ledgerOnly =
        [
            new(stock.ProductId, stock.Stocked, 5, null),
            new(stock.ProductId, stock.Zero, 0, null),
        ];
        BalanceRow[] withNotes =
        [
            new(stock.ProductId, stock.Stocked, 5, 2),
            new(stock.ProductId, stock.Zero, 0, 0),
            new(stock.ProductId, stock.NoteOnly, 0, 1),
        ];

        foreach (var mask in new[]
                 {
                     (int)PanelSection.Stock,
                     (int)(PanelSection.Catalog | PanelSection.Stock),
                     (int)(PanelSection.All & ~PanelSection.Returns),
                 })
        {
            using var client = await LoginAsync(factory, await SeedOperatorAsync(factory, license, mask));
            await ExpectBalancesAsync(client, url, ledgerOnly, $"maske {mask}");
        }

        using (var onlyReturns = await LoginAsync(factory, await SeedOperatorAsync(factory, license, (int)PanelSection.Returns)))
            await ExpectProblemAsync(await onlyReturns.GetAsync(url), HttpStatusCode.Forbidden,
                PanelAccessFilter.SectionForbiddenTitle, "yalnız iade");

        await ExpectBalancesAsync(owner, url, withNotes, "sahip");

        const PanelSection both = PanelSection.Stock | PanelSection.Returns;
        var member = await SeedOperatorAsync(factory, license, (int)both);
        using var staff = await LoginAsync(factory, member);
        await ExpectBalancesAsync(staff, url, withNotes, "stok+iade");

        // Sahip iadeyi kapatır: aynı oturumun sonraki GET'inde sayı ve yalnız nottan gelen satır yok.
        await PutOkAsync(owner, member.Id, PanelSections.Keys(PanelSection.Stock), PanelSections.Keys(both));
        await ExpectBalancesAsync(staff, url, ledgerOnly, "iade kapatıldı");

        // İade geri açılır; sonra iki izinden yalnız stok kaldırılır: 403.
        await PutOkAsync(owner, member.Id, PanelSections.Keys(both), PanelSections.Keys(PanelSection.Stock));
        await ExpectBalancesAsync(staff, url, withNotes, "iade yeniden açıldı");
        await PutOkAsync(owner, member.Id, PanelSections.Keys(PanelSection.Returns), PanelSections.Keys(both));
        await ExpectProblemAsync(await staff.GetAsync(url), HttpStatusCode.Forbidden,
            PanelAccessFilter.SectionForbiddenTitle, "stok kaldırıldı");
    }

    // ---- iade örnekleri ----

    /// <summary>Bir iade eylemini geçerli veriyle çağıran istek ve başarılı yanıtın denetimi.</summary>
    private sealed record ReturnsCase(
        string Action, Func<HttpClient, Task<HttpResponseMessage>> Send, Func<HttpResponseMessage, string, Task> ExpectOk);

    /// <summary>Lisansta koşumda üretilen asıl müşteri, onun Shipped dosyasına bağlı bir siparişi ve başka bir
    /// siparişinden açılmış bekleyen değişim notu. Kayıt örneği için ayrı müşterinin Shipped dosyasındaki satırlar
    /// (<see cref="SaveOrders"/>; yalnız başarılı kayıt birini tüketir) ve son başarılı paketin kimliği
    /// (<see cref="LastBatch"/>; başta notun paketi).</summary>
    private sealed class ReturnsData(Guid customerId, string name, Guid orderId, Guid noteId, Guid batchId,
        Guid saveCustomerId, IEnumerable<Guid> saveOrders)
    {
        public Guid CustomerId { get; } = customerId;
        public string Name { get; } = name;
        public Guid OrderId { get; } = orderId;
        public Guid NoteId { get; } = noteId;
        public Guid SaveCustomerId { get; } = saveCustomerId;
        public Queue<Guid> SaveOrders { get; } = new(saveOrders);
        public Guid LastBatch { get; set; } = batchId;
    }

    private sealed record ReturnCustomer(Guid CustomerId, string Name, string? Username);

    /// <summary>Tek satırlı normal iade paketi; sürüm tohumdaki ilk sürüm (1).</summary>
    private static object SaveBody(Guid batchId, Guid customerId, Guid orderId) => new
    {
        batchId,
        customerId,
        lines = new[] { new { orderId, version = 1, kind = "Refund", refundDamaged = (bool?)null, newVariantId = (Guid?)null } },
        ourFault = true,
        shippingFee = (decimal?)null,
        settingsVersion = 0,
    };

    /// <summary>Kaydı gönderir; başarılıysa satırı tüketir ve paketi son paket yapar.</summary>
    private static async Task<HttpResponseMessage> SaveNextAsync(HttpClient client, ReturnsData data)
    {
        var batchId = Guid.NewGuid();
        var resp = await client.PostAsJsonAsync("/api/panel/returns",
            SaveBody(batchId, data.SaveCustomerId, data.SaveOrders.Peek()));
        if (resp.IsSuccessStatusCode)
        {
            data.SaveOrders.Dequeue();
            data.LastBatch = batchId;
        }
        return resp;
    }

    /// <summary>200 ve beklenen paketin sonucu: tutarlar, stok özeti ve not kimlikleri dizisi dolu döner.</summary>
    private static async Task ExpectResultAsync(HttpResponseMessage resp, Guid batchId, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{because}: {raw}");
            using var json = JsonDocument.Parse(raw);
            json.RootElement.GetProperty("batchId").GetGuid().Should().Be(batchId, because);
            json.RootElement.GetProperty("totals").ValueKind.Should().Be(JsonValueKind.Object, because);
            json.RootElement.GetProperty("stockSummary").ValueKind.Should().Be(JsonValueKind.Object, because);
            json.RootElement.GetProperty("exchangeNoteIds").ValueKind.Should().Be(JsonValueKind.Array, because);
        }
    }

    private static List<ReturnsCase> ReturnsCases(ReturnsData data) =>
    [
        new("PanelReturnsController.Search",
            client => client.PostAsJsonAsync("/api/panel/returns/search", new { query = data.Name }),
            async (resp, because) =>
            {
                using (resp)
                {
                    var raw = await resp.Content.ReadAsStringAsync();
                    resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{because}: {raw}");
                    JsonSerializer.Deserialize<List<ReturnCustomer>>(raw, Web)!
                        .Should().ContainSingle(because).Which.CustomerId.Should().Be(data.CustomerId, because);
                }
            }),
        new("PanelReturnsController.Orders",
            client => client.GetAsync($"/api/panel/returns/customers/{data.CustomerId}/orders"),
            async (resp, because) =>
            {
                using (resp)
                {
                    var raw = await resp.Content.ReadAsStringAsync();
                    resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{because}: {raw}");
                    using var json = JsonDocument.Parse(raw);
                    json.RootElement.GetProperty("orders").EnumerateArray()
                        .Select(o => o.GetProperty("orderId").GetGuid())
                        .Should().Equal([data.OrderId], because);
                }
            }),
        new("PanelReturnsController.PendingExchanges",
            client => client.GetAsync($"/api/panel/returns/pending-exchanges?customerId={data.CustomerId}"),
            async (resp, because) =>
            {
                using (resp)
                {
                    var raw = await resp.Content.ReadAsStringAsync();
                    resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{because}: {raw}");
                    using var json = JsonDocument.Parse(raw);
                    json.RootElement.GetProperty("items").EnumerateArray()
                        .Select(o => o.GetProperty("id").GetGuid())
                        .Should().Equal([data.NoteId], because);
                }
            }),
        // Sahip ve eleman aynı kararı verir: ilki kapatır, tekrar etkisizdir; ikisi de 204.
        new("PanelReturnsController.CloseExchange",
            client => client.PostAsJsonAsync($"/api/panel/returns/pending-exchanges/{data.NoteId}/close",
                new { status = "Dispatched" }),
            async (resp, because) =>
            {
                using (resp)
                    resp.StatusCode.Should().Be(HttpStatusCode.NoContent, $"{because}: {await resp.Content.ReadAsStringAsync()}");
            }),
        // Sahip ve eleman ayrı satırları birer pakette kaydeder.
        new("PanelReturnsController.Save",
            client => SaveNextAsync(client, data),
            (resp, because) => ExpectResultAsync(resp, data.LastBatch, because)),
        // Sahip lisansın her paketini, eleman yalnız kendi kaydettiğini okur: ikisi de son (elemanın) paketi.
        new("PanelReturnsController.Result",
            client => client.GetAsync($"/api/panel/returns/{data.LastBatch}"),
            (resp, because) => ExpectResultAsync(resp, data.LastBatch, because)),
    ];

    private static async Task<ReturnsData> SeedReturnsDataAsync(ApiFactory factory, Guid licenseId, int saveOrders = 2)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTimeOffset.UtcNow;
        var customer = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "instagram", Username = $"u{tag}",
            FullName = $"Ad {tag}", Phone = TestPhone.NewE164(), UpdatedAt = now,
        };
        var shipment = new Shipment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customer.Id.ToString("N"),
            Status = ShipmentStatus.Shipped, CreatedAt = now.AddDays(-3), ShippedAt = now.AddDays(-2),
            UpdatedAt = now.AddDays(-2),
        };
        var order = new Order
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customer.Id.ToString("N"), Platform = customer.Platform,
            Username = customer.Username, MessageText = "kazak", Code = $"K-{tag}", Price = 100m,
            ShipmentId = shipment.Id, ShipmentSetAt = now.AddDays(-3),
            AddedAt = now.AddDays(-3), UpdatedAt = now.AddDays(-3),
        };
        // Değişim olarak işlenmiş ayrı satır ve açık notu (G28'in yazacağı biçim); liste ve kapatma örneği için.
        var batch = new ReturnBatch { LicenseId = licenseId, Id = Guid.NewGuid(), WpfCustomerId = customer.Id, CreatedAt = now };
        var exchanged = new Order
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customer.Id.ToString("N"), Platform = customer.Platform,
            Username = customer.Username, MessageText = "kazak", Code = $"D-{tag}", Price = 100m,
            ShipmentId = shipment.Id, ShipmentSetAt = now.AddDays(-3), ReturnBatchId = batch.Id,
            ReturnedAs = ReturnKind.Exchange, AddedAt = now.AddDays(-3), UpdatedAt = now,
        };
        var note = new PendingExchange
        {
            LicenseId = licenseId, Id = Guid.NewGuid(), BatchId = batch.Id, SourceOrderId = exchanged.Id,
            WpfCustomerId = customer.Id, ProductId = Guid.NewGuid(), ProductVariantId = Guid.NewGuid(), Size = "L",
            CreatedAt = now, Status = PendingExchangeStatus.Open,
        };
        // Kayıt örneği: ayrı müşterinin Shipped dosyasındaki ürünsüz satırlar (ilk sürüm 1); lisansın iade kuralı açık.
        var saver = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "instagram", Username = $"s{tag}",
            FullName = $"Kayit {tag}", Phone = TestPhone.NewE164(), UpdatedAt = now,
        };
        var saverShipment = new Shipment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = saver.Id.ToString("N"),
            Status = ShipmentStatus.Shipped, CreatedAt = now.AddDays(-3), ShippedAt = now.AddDays(-2),
            UpdatedAt = now.AddDays(-2),
        };
        var toSave = Enumerable.Range(0, saveOrders).Select(i => new Order
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = saver.Id.ToString("N"), Platform = saver.Platform,
            Username = saver.Username, MessageText = "kazak", Code = $"S-{tag}-{i}", Price = 100m,
            ShipmentId = saverShipment.Id, ShipmentSetAt = now.AddDays(-3), SyncVersion = 1,
            AddedAt = now.AddDays(-3), UpdatedAt = now.AddDays(-3),
        }).ToList();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.WpfCustomerProjections.AddRange(customer, saver);
        db.Shipments.AddRange(shipment, saverShipment);
        db.Orders.AddRange(order, exchanged);
        db.Orders.AddRange(toSave);
        db.ReturnBatches.Add(batch);
        db.PendingExchanges.Add(note);
        (await db.Licenses.SingleAsync(l => l.Id == licenseId)).StockCancellationEnabledAt = now.AddHours(-1);
        await db.SaveChangesAsync();
        return new ReturnsData(customer.Id, customer.FullName!, order.Id, note.Id, batch.Id, saver.Id,
            toSave.Select(o => o.Id));
    }

    /// <summary>Eksenli ürünün üç varyantı: 5 adetli (iki açık, bir kapanmış not), defteri olmayan (bir açık not) ve
    /// girişi sayımla sıfırlanmış, notsuz (gerçek bakiye 0).</summary>
    private sealed record StockNotes(Guid ProductId, Guid Stocked, Guid NoteOnly, Guid Zero);

    /// <summary>Panelin bakiye satırı; <c>reservedCount</c> yanıtta yoksa null.</summary>
    private sealed record BalanceRow(Guid ProductId, Guid? ProductVariantId, int Quantity, int? ReservedCount);

    private static async Task<StockNotes> SeedStockNotesAsync(ApiFactory factory, Guid licenseId)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTimeOffset.UtcNow;
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = $"R{tag}", Name = "Kazak", DefaultPrice = 100m,
            Axis1Name = "Beden", Axis1Role = AxisRole.Viewer, CreatedAt = now, UpdatedAt = now,
        };
        ProductVariant Variant(string size) => new()
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = product.Id, Axis1Value = size,
            Barcode = Guid.NewGuid().ToString("N"), CreatedAt = now, UpdatedAt = now,
        };
        var (stocked, noteOnly, zero) = (Variant("M"), Variant("L"), Variant("S"));
        StockMovement Move(Guid variantId, int quantity, StockMovementReason reason) => new()
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = product.Id, ProductVariantId = variantId,
            Quantity = quantity, Reason = reason, OccurredAt = now, CreatedAt = now,
        };

        // Notların kaynakları ayrı siparişler (sipariş başına tek not), paketleri ortak.
        var customer = Guid.NewGuid();
        var batch = new ReturnBatch { LicenseId = licenseId, Id = Guid.NewGuid(), WpfCustomerId = customer, CreatedAt = now };
        var orders = new List<Order>();
        PendingExchange Note(Guid variantId, PendingExchangeStatus status)
        {
            var source = new Order
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customer.ToString("N"), Platform = "instagram",
                Username = $"u{tag}", MessageText = "kazak", Code = $"D-{tag}-{orders.Count}", Price = 100m,
                ReturnBatchId = batch.Id, ReturnedAs = ReturnKind.Exchange, AddedAt = now, UpdatedAt = now,
            };
            orders.Add(source);
            return new PendingExchange
            {
                LicenseId = licenseId, Id = Guid.NewGuid(), BatchId = batch.Id, SourceOrderId = source.Id,
                WpfCustomerId = customer, ProductId = product.Id, ProductVariantId = variantId, CreatedAt = now,
                Status = status, ClosedAt = status == PendingExchangeStatus.Open ? null : now,
            };
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Products.Add(product);
        db.ProductVariants.AddRange(stocked, noteOnly, zero);
        db.StockMovements.AddRange(
            Move(stocked.Id, 5, StockMovementReason.Entry),
            Move(zero.Id, 2, StockMovementReason.Entry),
            Move(zero.Id, -2, StockMovementReason.CountAdjustment));
        db.ReturnBatches.Add(batch);
        db.PendingExchanges.AddRange(
            Note(stocked.Id, PendingExchangeStatus.Open),
            Note(stocked.Id, PendingExchangeStatus.Open),
            Note(stocked.Id, PendingExchangeStatus.Dispatched),
            Note(noteOnly.Id, PendingExchangeStatus.Open));
        db.Orders.AddRange(orders);
        await db.SaveChangesAsync();
        return new StockNotes(product.Id, stocked.Id, noteOnly.Id, zero.Id);
    }

    private sealed record Writes(int Batches, int Exchanges, int ClosedExchanges, int Orders, int Movements, int BalanceRows,
        int Customers);

    /// <summary>İade işinin yazabileceği tabloların satır sayıları.</summary>
    private static async Task<Writes> WritesAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return new Writes(
            await db.ReturnBatches.CountAsync(),
            await db.PendingExchanges.CountAsync(),
            await db.PendingExchanges.CountAsync(p => p.ClosedAt != null),
            await db.Orders.CountAsync(),
            await db.StockMovements.CountAsync(),
            await db.CustomerBalanceTransactions.CountAsync(),
            await db.WpfCustomerProjections.IgnoreQueryFilters().CountAsync());
    }

    // ---- uçlar ----

    private sealed record Endpoint(string Name, string Verb, string Route, PanelAccessAttribute Rule);

    private static List<Endpoint> PanelEndpoints(ApiFactory factory) =>
        factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => (Endpoint: e, Action: e.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>()))
            .Where(x => x.Action is not null)
            .Select(x => (x.Endpoint, Action: x.Action!, Route: x.Endpoint.RoutePattern.RawText!.Trim('/')))
            .Where(x => x.Route == "api/panel" || x.Route.StartsWith("api/panel/", StringComparison.Ordinal))
            .Select(x => new Endpoint(
                $"{x.Action.ControllerTypeInfo.Name}.{x.Action.MethodInfo.Name}",
                x.Endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single(),
                x.Route,
                x.Endpoint.Metadata.OfType<PanelAccessAttribute>().Single()))
            .ToList();

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Endpoint e)
    {
        var path = "/" + Regex.Replace(e.Route, @"\{(\w+)(:[^}]*)?\}",
            m => m.Groups[2].Value == ":guid" ? Guid.NewGuid().ToString() : $"p{Guid.NewGuid():N}");
        using var request = new HttpRequestMessage(new HttpMethod(e.Verb), path);
        if (e.Verb is "POST" or "PUT" or "PATCH")
            request.Content = new StringContent("{", Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation(PanelRouteProbeFilter.StopHeader, "1");
        request.Headers.TryAddWithoutValidation("X-OrderDeck-Bank-License", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static async Task CollectAsync(
        List<string> failures, HttpResponseMessage resp, HttpStatusCode status, string? title, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            if (resp.StatusCode != status)
            {
                failures.Add($"{because}: {(int)resp.StatusCode} (beklenen {(int)status}) {raw}");
                return;
            }
            if (title is not null && JsonSerializer.Deserialize<ProblemDetails>(raw, Web)?.Title != title)
                failures.Add($"{because}: başlık beklenen {title} değil: {raw}");
        }
    }

    // ---- HTTP ----

    private static async Task<OperatorDto> PutOkAsync(HttpClient owner, Guid id, string[] permissions, string[] expected)
    {
        using var resp = await owner.PutAsJsonAsync($"/api/panel/operators/{id}/permissions",
            new { permissions, expectedPermissions = expected });
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var dto = JsonSerializer.Deserialize<OperatorDto>(raw, Web)!;
        dto.Id.Should().Be(id);
        return dto;
    }

    private static async Task<List<OperatorDto>> ListAsync(HttpClient owner)
    {
        using var resp = await owner.GetAsync("/api/panel/operators");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<List<OperatorDto>>(raw, Web)!;
    }

    private static async Task<AccessDto> AccessAsync(HttpClient client)
    {
        using var resp = await client.GetAsync("/api/panel/access");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<AccessDto>(raw, Web)!;
    }

    /// <summary>200 ve beklenen satırlar. Not sayısı beklenmiyorsa ham yanıtta <c>reservedCount</c> anahtarı da yoktur.</summary>
    private static async Task ExpectBalancesAsync(HttpClient client, string url, BalanceRow[] expected, string because)
    {
        using var resp = await client.GetAsync(url);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{because}: {raw}");
        JsonSerializer.Deserialize<BalanceRow[]>(raw, Web).Should().BeEquivalentTo(expected, because);
        if (expected.All(r => r.ReservedCount is null))
            raw.Should().NotContain("reservedCount", because);
    }

    private static async Task ExpectProblemAsync(HttpResponseMessage resp, HttpStatusCode status, string title, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(status, $"{because}: {raw}");
            JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be(title, because);
        }
    }

    /// <summary>Elemanla güncel panel başlığıyla giriş yapar; başlık istemcinin bütün isteklerine eklenir.</summary>
    private static async Task<HttpClient> LoginAsync(ApiFactory factory, Member who) =>
        (await LoginWithRefreshAsync(factory, who)).Client;

    /// <summary><see cref="LoginAsync"/> ve oturumun yenileme değeri.</summary>
    private static async Task<(HttpClient Client, string Refresh)> LoginWithRefreshAsync(ApiFactory factory, Member who)
    {
        var client = factory.CreateClient().WithCurrentPanel();
        var resp = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email = who.Email, password = who.Password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var body = (await resp.Content.ReadFromJsonAsync<LoginBody>(Web))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.Token);
        return (client, body.RefreshToken!);
    }

    /// <summary>Oturumu yeniler; yeni erişim jetonuyla güncel panel başlıklı istemci.</summary>
    private static async Task<HttpClient> RefreshAsync(ApiFactory factory, string refresh)
    {
        var client = factory.CreateClient().WithCurrentPanel();
        var resp = await client.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { refreshToken = refresh });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var body = (await resp.Content.ReadFromJsonAsync<LoginBody>(Web))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.Token);
        return client;
    }

    // ---- veritabanı ----

    private static void AssertSqlServer(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    /// <summary>Kutucukları henüz açılmamış etkin lisans; ilk sahip seçimi açar.</summary>
    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId, DateTimeOffset? issuedAt = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = issuedAt ?? now.AddDays(-1), ExpiresAt = now.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>Lisansın kutucuklarını açar: eleman istekleri güncel panel sürümü ister.</summary>
    private static async Task OpenSectionsAsync(ApiFactory factory, Guid licenseId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.Licenses.Where(l => l.Id == licenseId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.OperatorSectionsEnabledAt, DateTimeOffset.UtcNow)))
            .Should().Be(1);
    }

    private static async Task<Member> SeedOperatorAsync(ApiFactory factory, Guid licenseId, int mask)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        var op = new OperatorUser
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Email = email, Name = "Ekip",
            PasswordHash = hasher.Hash(password), Role = OperatorRoles.Staff, SectionMask = mask,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.OperatorUsers.Add(op);
        await db.SaveChangesAsync();
        return new Member(op.Id, email, password);
    }

    private static async Task<int?> MaskAsync(ApiFactory factory, Guid operatorId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorUsers.AsNoTracking().Where(o => o.Id == operatorId).Select(o => o.SectionMask).SingleAsync();
    }

    /// <summary>Gerçek SQL Server; panel eşiği bağlı ve yetki kapısını geçen istek eylemden önce durdurulabilir.</summary>
    private sealed class ReturnsFactory(string connection) : RelationalApiFactory(connection)
    {
        public PanelRouteProbeLog Probe { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(Probe);
                services.AddSingleton<PanelRouteProbeFilter>();
                services.Configure<MvcOptions>(options => options.Filters.AddService<PanelRouteProbeFilter>(int.MinValue));
            });
        }
    }
}
