using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Yazım düzeltme önizleme ucu (<c>GET api/panel/customers/{wrongId}/username-fix?into={realId}</c>; spec 2026-12-22 §6,
/// §16-2, §17; plan Görev 4 dilim C), InMemory. Uç yalnız <c>customers</c> ister; kapatma anahtarı
/// (<c>CustomerUsernameFix:Enabled</c>) kapalıyken 404'tür. 404 kodsuzdur ve "sunucuda yok" ile "başka kiracının"ı ayırt
/// etmez; farklı lisans 409 <c>different-license</c>, kopya T hedef ne olursa olsun 409 <c>already-merged-elsewhere</c> ve
/// <c>canonicalId</c> uzantısı. Gövdenin kuralları <see cref="UsernameFixPreviewTests"/>'te, sorguların SQL çevirisi
/// <see cref="UsernameFixPreviewRelationalTests"/>'te; burada uç, yetki, hata eşlemesi ve telin biçimi. Temel çift uygundur:
/// formdan gelen telefonlu T ("ornekhesap…") ve sohbetten gelen telefonsuz R ("ornek_hesap…"). Kişisel veri yoktur: adlar ve
/// metinler kimliklerden üretilir, telefonlar <see cref="TestPhone"/>'dan, TCKN <see cref="TestTckn"/>'den, elemanın giriş
/// sözcüğü her çağrıda üretilir.
/// </summary>
public sealed class PanelUsernameFixControllerTests : IClassFixture<PanelUsernameFixControllerTests.EnabledFactory>
{
    /// <summary>Kapatma anahtarının yapılandırma anahtarı (ortamda <c>CustomerUsernameFix__Enabled</c>).</summary>
    private const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Önizlemenin üst düzey alanları: spec §16-2 ve plan Görev 4'ün ekleri (<c>aliasOwner</c>).</summary>
    private static readonly string[] PreviewFields =
    [
        "eligible", "reasons", "wrong", "real", "wrongVersion", "realVersion", "conflicts", "automatic", "moves",
        "directionWarning", "wrongHasChatOrders", "openShipmentFilesAfter", "groupChanges", "representativeAfter",
        "titleChanges", "lostNotes", "otherPhoneForms", "aliasOwner",
    ];

    /// <summary>Sütunun alanları: spec §16-2 <c>Side</c> ve iki ek (<c>returnBatchCount</c>, <c>pendingExchangeCount</c>).</summary>
    private static readonly string[] SideFields =
    [
        "customerId", "platform", "handle", "displayName", "fullName", "phoneMasked", "emailMasked", "tcknMasked", "city",
        "district", "addressLinePresent", "orderCount", "liveOrderCount", "shipmentFileCount", "openShipmentFileCount",
        "openFileLabelCount", "balance", "whatsAppConsent", "smsConsent", "blacklisted", "returnBatchCount",
        "pendingExchangeCount",
    ];

    private static readonly string[] MovesFields =
    [
        "orders", "shipments", "balance", "balanceTransactions", "returnBatches", "pendingExchanges", "shopperLinks",
        "ibanMemories", "payments", "waConversations",
    ];

    /// <summary>Kodsuz 404'ün taşıyabileceği alanlar: ProblemDetails'in standartları; iş kodu ya da uzantı yok.</summary>
    private static readonly string[] PlainProblemFields = ["type", "title", "status", "detail", "instance", "traceId"];

    private readonly EnabledFactory _factory;

    public PanelUsernameFixControllerTests(EnabledFactory factory) => _factory = factory;

    /// <summary>Kapatma anahtarı açık, kutucuklu lisansın panel eşiği bağlı <see cref="ApiFactory"/>.</summary>
    public sealed class EnabledFactory : OperatorPanelApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?>(base.ExtraConfig) { [EnabledKey] = "true" };
    }

    /// <summary>
    /// Anahtar varsayılan yapılandırmada kapalıdır (spec §17) ve önizleme uygun bir çiftte de 404 verir. Aynı veri, aynı
    /// kiracı ve aynı oturumla anahtar açılınca 200 döner: 404'ün tek nedeni anahtardır.
    /// </summary>
    [Fact]
    public async Task Anahtar_kapaliyken_404()
    {
        await using var off = new ApiFactory();
        off.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("ön koşul: varsayılan yapılandırmada anahtar kapalı");
        var kit = await CreateAsync(off);
        var (wrong, real) = await PairAsync(kit);
        var path = PreviewPath(wrong.Id, real.Id);

        using (var closed = await kit.Sales.Client.GetAsync(path))
            closed.StatusCode.Should().Be(HttpStatusCode.NotFound, await closed.Content.ReadAsStringAsync());

        using var on = off.WithWebHostBuilder(builder => builder.UseSetting(EnabledKey, "true"));
        on.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeTrue("ön koşul: aynı uygulama ayar verilince açılır");
        using var client = on.CreateClient();
        client.DefaultRequestHeaders.Authorization = kit.Sales.Client.DefaultRequestHeaders.Authorization;
        using var opened = await client.GetAsync(path);
        opened.StatusCode.Should().Be(HttpStatusCode.OK, await opened.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Başka kiracının satırı (T ya da R), projeksiyonu olmayan GUID, GUID olmayan Id ve verilmemiş hedef 404'tür (spec §6:
    /// <c>PanelOffBroadcastSalesController</c> deseni). Hepsi aynı kodsuz 404'tür: "sunucuda yok" ile "başka kiracının" ayırt
    /// edilmez. Kiracının kendi çifti 200 alır; öbür kiracı aynı çifti göremez.
    /// </summary>
    [Fact]
    public async Task Baska_kiracinin_projeksiyonsuz_ve_GUID_olmayan_Id_404()
    {
        var kit = await CreateAsync(_factory);
        var foreign = await CreateAsync(_factory);
        var (wrong, real) = await PairAsync(kit);
        var (foreignWrong, foreignReal) = await PairAsync(foreign);
        var missing = Guid.NewGuid();
        var owner = kit.Sales.Client;

        using (var own = await owner.GetAsync(PreviewPath(wrong.Id, real.Id)))
            own.StatusCode.Should().Be(HttpStatusCode.OK, await own.Content.ReadAsStringAsync());

        var cases = new (HttpClient Client, string Path, string Because)[]
        {
            (owner, PreviewPath(foreignWrong.Id, real.Id), "T başka kiracının"),
            (owner, PreviewPath(wrong.Id, foreignReal.Id), "R başka kiracının"),
            (owner, PreviewPath(foreignWrong.Id, foreignReal.Id), "iki satır da başka kiracının"),
            (foreign.Sales.Client, PreviewPath(wrong.Id, real.Id), "öbür kiracı bu kiracının çiftini göremez"),
            (owner, PreviewPath(missing, real.Id), "T'nin sunucuda projeksiyonu yok"),
            (owner, PreviewPath(wrong.Id, missing), "R'nin sunucuda projeksiyonu yok"),
            (owner, $"/api/panel/customers/{wrong.Username}/username-fix?into={real.Id:N}", "T'nin Id'si GUID değil"),
            (owner, $"/api/panel/customers/{wrong.Id:N}/username-fix?into={real.Username}", "R'nin Id'si GUID değil"),
            (owner, $"/api/panel/customers/{wrong.Id:N}/username-fix", "hedef verilmemiş"),
        };
        var problems = new List<(string? Type, string? Title)>();
        foreach (var (client, path, because) in cases)
        {
            using var resp = await client.GetAsync(path);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{because}: {raw}");
            var problem = Parse(raw);
            FieldsOf(problem).Should().BeSubsetOf(PlainProblemFields, $"{because}: 404 iş kodu ve uzantı taşımaz");
            problems.Add((OptionalString(problem, "type"), OptionalString(problem, "title")));
        }
        problems.Distinct().Should().ContainSingle("bütün 404'ler aynıdır: neden ayırt edilmez");
    }

    /// <summary>T ile R kiracının farklı lisanslarındaysa 409 <c>different-license</c> (spec §6), iki yönde de; gövde
    /// ProblemDetails'tir, başlık koddur.</summary>
    [Fact]
    public async Task Farkli_lisans_409_different_license()
    {
        var kit = await CreateAsync(_factory);
        var second = await kit.SecondLicenseAsync();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await second.RowAsync(realName);

        foreach (var (from, to) in new[] { (wrong, real), (real, wrong) })
        {
            using var resp = await kit.Sales.Client.GetAsync(PreviewPath(from.Id, to.Id));
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
            var problem = Parse(raw);
            problem.GetProperty("title").GetString().Should().Be("different-license");
            problem.GetProperty("status").GetInt32().Should().Be(409);
        }
    }

    /// <summary>
    /// T zaten kopyaysa önizleme hedef ne olursa olsun 409 <c>already-merged-elsewhere</c> verir (spec §6, §16): hedef T'nin
    /// asıl kaydıyken de (panel <c>canonicalId</c> seçilen hesapsa "zaten yapılmış" der) başka bir hesapken de.
    /// <c>canonicalId</c> ProblemDetails'in üst düzey uzantısıdır ve T'nin GÜNCEL asıl kaydıdır ("N" hex): asıl kayıt sonradan
    /// başka bir kayda birleşmiş, T'nin yönlendirmesi düzleşmemişse de zincirin sonu.
    /// </summary>
    [Fact]
    public async Task Kopya_T_409_already_merged_elsewhere_ve_canonicalId()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var canonical = await kit.RowAsync(realName);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = canonical.Id);
        var other = await kit.RowAsync();

        foreach (var target in new[] { canonical, other })
            await ExpectAlreadyMergedAsync(kit, wrong, target, Hex(canonical));

        var later = await kit.RowAsync();
        await kit.UpdateAsync(canonical, r => r.MergedIntoId = later.Id);

        foreach (var target in new[] { canonical, other })
            await ExpectAlreadyMergedAsync(kit, wrong, target, Hex(later));
    }

    /// <summary>
    /// Uç yalnız <c>customers</c> ister (S2): kutusu olmayan eleman (öbür bütün kutular ya da hiçbiri) 403
    /// <c>section-forbidden</c> alır; kutulu eleman ve sahip 200 ve <c>Cache-Control: no-store</c> alır. Gövde panelin
    /// sözleşmesidir (spec §16-2, plan Görev 4): alanlar camelCase, <c>aliasOwner</c> takma ad yokken de alan olarak null
    /// gelir, <c>moves.balance</c> bakiye satırı sayısıdır (tutar sütunda), sürüm belirteçleri 8 baytlık base64'tür.
    /// </summary>
    [Fact]
    public async Task Kutusuz_eleman_403_kutulu_eleman_200_ve_no_store()
    {
        var kit = await CreateAsync(_factory);
        await EnableSectionsAsync(kit);
        var (wrong, real) = await PairAsync(kit);
        await kit.BalanceAsync(wrong, 120.50m);
        var path = PreviewPath(wrong.Id, real.Id);

        foreach (var sections in new[] { PanelSection.All & ~PanelSection.Customers, PanelSection.None })
        {
            using var denied = await OperatorClientAsync(kit, sections);
            using var resp = await denied.GetAsync(path);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{sections}: {raw}");
            Parse(raw).GetProperty("title").GetString().Should().Be(PanelAccessFilter.SectionForbiddenTitle);
        }

        using var member = await OperatorClientAsync(kit, PanelSection.Customers);
        foreach (var (client, who) in new[] { (member, "kutulu eleman"), (kit.Sales.Client, "sahip") })
        {
            using var resp = await client.GetAsync(path);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{who}: {raw}");
            (resp.Headers.CacheControl?.NoStore ?? false).Should().BeTrue($"{who}: önizleme saklanmaz");

            var body = Parse(raw);
            FieldsOf(body).Should().BeEquivalentTo(PreviewFields);
            FieldsOf(body.GetProperty("wrong")).Should().BeEquivalentTo(SideFields);
            FieldsOf(body.GetProperty("real")).Should().BeEquivalentTo(SideFields);
            FieldsOf(body.GetProperty("moves")).Should().BeEquivalentTo(MovesFields);
            FieldsOf(body.GetProperty("representativeAfter")).Should().BeEquivalentTo("customerId", "handle", "displayName");
            body.GetProperty("aliasOwner").ValueKind.Should().Be(JsonValueKind.Null, "takma ad yokken alan null olarak gelir");
            body.GetProperty("eligible").GetBoolean().Should().BeTrue();
            body.GetProperty("wrong").GetProperty("customerId").GetString().Should().Be(Hex(wrong));
            body.GetProperty("real").GetProperty("customerId").GetString().Should().Be(Hex(real));
            body.GetProperty("moves").GetProperty("balance").GetInt32().Should().Be(1, "bakiye satır sayısıdır");
            body.GetProperty("wrong").GetProperty("balance").GetDecimal().Should().Be(120.50m, "tutar sütundadır");
            foreach (var version in new[] { "wrongVersion", "realVersion" })
                Convert.FromBase64String(body.GetProperty(version).GetString()!).Should().HaveCount(8, version);
        }
    }

    /// <summary>
    /// Panel iletişim verisini yalnız maskeli gösterir (spec §4 ters hedef, §13): ham yanıt metninde iki tarafın tam telefonu
    /// (ulusal 10 hane), e-postası (yerel bölümü), TCKN'si ve adres satırı geçmez; telefon, e-posta ve TCKN son 2 karakterle,
    /// adres il/ilçe ve satırın varlığıyla gelir. Üç birim iki tarafta dolu ve farklıdır: çakışma metinlerinde de tam değer
    /// yoktur. Telefonlar farklı (<c>phones-differ</c>): ret varken gövde yine tamdır.
    /// </summary>
    [Fact]
    public async Task Yanitta_tam_telefon_eposta_TCKN_ve_adres_satiri_gecmez()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrongPhone = NewPhone();
        var wrongTckn = TestTckn.NewValid();
        var realTckn = OtherTckn(wrongTckn);
        var wrong = await kit.RowAsync(wrongName, wrongPhone, shape: r => Contact(r, kit.Protect(wrongTckn)));
        var real = await kit.RowAsync(realName, NewPhone(wrongPhone), shape: r => Contact(r, kit.Protect(realTckn)));

        using var resp = await kit.Sales.Client.GetAsync(PreviewPath(wrong.Id, real.Id));
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);

        var body = Parse(raw);
        body.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Equal("phones-differ");
        body.GetProperty("conflicts").EnumerateArray().Select(c => c.GetProperty("unit").GetString())
            .Should().Equal("address", "email", "tckn");
        foreach (var (row, tckn, side) in new[] { (wrong, wrongTckn, "wrong"), (real, realTckn, "real") })
        {
            var email = row.Email!;
            var local = email[..email.IndexOf('@')];
            raw.Should().NotContain(row.Phone![3..], $"{side}: tam telefon geçmez");
            raw.Should().NotContain(local, $"{side}: e-posta (yerel bölümü) geçmez");
            raw.Should().NotContain(tckn, $"{side}: TCKN geçmez");
            raw.Should().NotContain(row.Address!, $"{side}: adres satırı geçmez");

            var column = body.GetProperty(side);
            column.GetProperty("phoneMasked").GetString().Should().Be("*** ** " + row.Phone[^2..]);
            column.GetProperty("emailMasked").GetString().Should().Be($"***{local[^2..]}@***.com");
            column.GetProperty("tcknMasked").GetString().Should().Be("*** ** " + tckn[^2..]);
            (column.GetProperty("city").GetString(), column.GetProperty("district").GetString())
                .Should().Be((row.City, row.District));
            column.GetProperty("addressLinePresent").GetBoolean().Should().BeTrue();
        }
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string PreviewPath(Guid wrongId, Guid realId) =>
        $"/api/panel/customers/{wrongId:N}/username-fix?into={realId:N}";

    /// <summary>Uygun bir çift: formdan gelen telefonlu T ve sohbetten gelen telefonsuz R, aynı lisansta ve platformda.</summary>
    private static async Task<(WpfCustomerProjection Wrong, WpfCustomerProjection Real)> PairAsync(UsernameFixTestKit kit)
    {
        var (wrongName, realName) = NewSpellings();
        return (await kit.RowAsync(wrongName, NewPhone()), await kit.RowAsync(realName));
    }

    /// <summary>Satırın e-postası, adres bloğu ve şifreli TCKN'si, üretilmiş değerlerle.</summary>
    private static void Contact(WpfCustomerProjection row, string tcknCipher)
    {
        row.Email = $"e{Guid.NewGuid():N}@example.com";
        (row.Address, row.District, row.City) =
            ($"satir-{Guid.NewGuid():N}", $"ilce-{Guid.NewGuid():N}"[..12], $"il-{Guid.NewGuid():N}"[..10]);
        row.TcknProtected = tcknCipher;
    }

    /// <summary>Verilenden farklı geçerli bir TCKN.</summary>
    private static string OtherTckn(string than)
    {
        while (true)
        {
            var tckn = TestTckn.NewValid();
            if (tckn != than) return tckn;
        }
    }

    private static async Task ExpectAlreadyMergedAsync(
        UsernameFixTestKit kit, WpfCustomerProjection wrong, WpfCustomerProjection target, string canonicalHex)
    {
        using var resp = await kit.Sales.Client.GetAsync(PreviewPath(wrong.Id, target.Id));
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
        var problem = Parse(raw);
        problem.GetProperty("title").GetString().Should().Be("already-merged-elsewhere");
        problem.GetProperty("status").GetInt32().Should().Be(409);
        problem.GetProperty("canonicalId").GetString().Should().Be(canonicalHex, "T'nin güncel asıl kaydı");
    }

    /// <summary>Kitin lisansında eleman kutucuklarını açar: kutucuklu lisansın elemanı güncel panelle girer.</summary>
    private static Task EnableSectionsAsync(UsernameFixTestKit kit) =>
        kit.Sales.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).OperatorSectionsEnabledAt = DateTimeOffset.UtcNow);

    /// <summary>Kitin lisansına bağlı, verilen kutucuklu bir eleman; güncel panelle giriş yapmış istemcisi.</summary>
    private async Task<HttpClient> OperatorClientAsync(UsernameFixTestKit kit, PanelSection sections)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var phrase = $"t-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, Email = email, Name = Guid.NewGuid().ToString("N"),
                PasswordHash = hasher.Hash(phrase), Role = OperatorRoles.Staff, SectionMask = (int)sections,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var client = _factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = phrase });
        var raw = await login.Content.ReadAsStringAsync();
        login.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Parse(raw).GetProperty("token").GetString());
        return client;
    }

    private static JsonElement Parse(string raw) => JsonSerializer.Deserialize<JsonElement>(raw, Web);

    private static IEnumerable<string> FieldsOf(JsonElement element) => element.EnumerateObject().Select(p => p.Name);

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
