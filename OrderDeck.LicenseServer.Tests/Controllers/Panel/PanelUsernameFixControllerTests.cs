using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Yazım düzeltme önizleme ve uygulama uçları (<c>GET api/panel/customers/{wrongId}/username-fix?into={realId}</c>,
/// <c>POST api/panel/customers/{wrongId}/username-fixes</c>; spec 2026-12-22 §6, §16-2, §16-3, §17; plan Görev 4 dilim C,
/// Görev 7 dilim A) ve takma adın Kaldır'ı (<c>DELETE api/panel/customers/{customerId}/username-aliases/{aliasId}</c>; spec §9,
/// §16-4, S4, S5 kural 7; plan Görev 13), InMemory. Uçlar yalnız <c>customers</c> ister; kapatma anahtarı
/// (<c>CustomerUsernameFix:Enabled</c>) kapalıyken önizleme ve uygulama 404'tür, Kaldır anahtardan bağımsızdır. 404 kodsuzdur
/// ve "sunucuda yok" ile "başka kiracının"ı ayırt etmez. Önizleme ile uygulamanın hata sırası aynıdır:
/// anahtar, Id'lerin GUID'liği, (POST'ta gövde ve tekrar), sonra özne okuması (bilinmeyen R 404, farklı lisans 409
/// <c>different-license</c>), ancak ondan sonra kopya T 409 <c>already-merged-elsewhere</c> ve <c>canonicalId</c> uzantısı.
/// Bütün yanıtlar, 404 ve 409 dahil, <c>no-store</c>'dur. Önizleme gövdesinin kuralları <see cref="UsernameFixPreviewTests"/>'te,
/// sorguların SQL çevirisi <see cref="UsernameFixPreviewRelationalTests"/>'te, uygulamanın kuralları
/// <see cref="UsernameFixApplyTests"/>'te; burada uç, yetki, hata eşlemesi ve telin biçimi. Temel çift uygundur: formdan
/// gelen telefonlu T ("ornekhesap…") ve sohbetten gelen telefonsuz R ("ornek_hesap…"). Kişisel veri yoktur: adlar ve metinler
/// kimliklerden üretilir, telefonlar <see cref="TestPhone"/>'dan, TCKN <see cref="TestTckn"/>'den, elemanın giriş sözcüğü
/// her çağrıda üretilir.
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

    /// <summary>Kaldır'ın denetim ayrıntısı (spec §13): yalnız Id; tanıtıcı, anahtar ve telefon yok.</summary>
    private static readonly string[] RemovalDetailFields = ["aliasId", "sourceId", "targetId", "operatorId"];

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
        {
            closed.StatusCode.Should().Be(HttpStatusCode.NotFound, await closed.Content.ReadAsStringAsync());
            NoStore(closed).Should().BeTrue("404 de saklanmaz");
        }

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
            NoStore(resp).Should().BeTrue($"{because}: 404 de saklanmaz");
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
            NoStore(resp).Should().BeTrue("409 de saklanmaz");
            var problem = Parse(raw);
            problem.GetProperty("title").GetString().Should().Be("different-license");
            problem.GetProperty("status").GetInt32().Should().Be(409);
        }
    }

    /// <summary>
    /// T zaten kopyaysa ve R kiracının aynı lisansındaysa önizleme 409 <c>already-merged-elsewhere</c> verir (spec §6, §16):
    /// hedef T'nin asıl kaydıyken de (panel <c>canonicalId</c> seçilen hesapsa "zaten yapılmış" der) başka bir hesapken de.
    /// <c>canonicalId</c> ProblemDetails'in üst düzey uzantısıdır ve T'nin GÜNCEL asıl kaydıdır ("N" hex): asıl kayıt sonradan
    /// başka bir kayda birleşmiş, T'nin yönlendirmesi düzleşmemişse de zincirin sonu. Bilinmeyen ya da başka lisanstaki R
    /// <see cref="Kopya_T_bilinmeyen_R_ye_404_baska_lisanstaki_R_ye_409_different_license"/>'tadır.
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
        await kit.EnableSectionsAsync();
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

    /// <summary>
    /// Hata sırası (spec §6, iki uçta aynı): özne okuması kopya denetiminden önce gelir. Kopya T'nin hedefi bilinmiyorsa 404,
    /// kiracının ikinci lisansındaysa 409 <c>different-license</c>; <c>already-merged-elsewhere</c> değil. İkisi de
    /// <c>no-store</c>; uygulama hiçbir şey yazmaz.
    /// </summary>
    [Fact]
    public async Task Kopya_T_bilinmeyen_R_ye_404_baska_lisanstaki_R_ye_409_different_license()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var canonical = await kit.RowAsync(realName);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = canonical.Id);
        var elsewhere = await (await kit.SecondLicenseAsync()).RowAsync();

        var cases = new (Guid Target, HttpStatusCode Status, string? Title, string Because)[]
        {
            (Guid.NewGuid(), HttpStatusCode.NotFound, null, "R'nin projeksiyonu yok"),
            (elsewhere.Id, HttpStatusCode.Conflict, "different-license", "R kiracının ikinci lisansında"),
        };
        foreach (var (target, status, title, because) in cases)
        {
            using var preview = await kit.Sales.Client.GetAsync(PreviewPath(wrong.Id, target));
            await ExpectProblemAsync(preview, status, title, $"GET, {because}");
            using var apply = await kit.PostFixAsync(wrong.Id, AnyVersions(target));
            await ExpectProblemAsync(apply, status, title, $"POST, {because}");
        }
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(canonical.Id, "hiçbir şey yazılmaz");
        (await kit.ReloadAsync(elsewhere)).MergedIntoId.Should().BeNull();
    }

    /// <summary>
    /// Aynı hesap (spec §6 <c>same-account</c>): önizleme 200, <c>eligible</c> false ve nedeni yalnız <c>same-account</c>;
    /// uygulama önizlemenin sürüm belirteçleriyle 409 <c>not-eligible</c>, <c>reasons</c> yalnız <c>same-account</c>,
    /// <c>no-store</c>; hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task Ayni_hesap_GET_200_eligible_false_POST_409_not_eligible()
    {
        var kit = await CreateAsync(_factory);
        var row = await kit.RowAsync(NewSpellings().Wrong, NewPhone());

        using var preview = await kit.Sales.Client.GetAsync(PreviewPath(row.Id, row.Id));
        var raw = await preview.Content.ReadAsStringAsync();
        preview.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var body = Parse(raw);
        body.GetProperty("eligible").GetBoolean().Should().BeFalse();
        body.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Equal("same-account");

        using var apply = await kit.PostFixAsync(row.Id, new UsernameFixBody(Guid.NewGuid(), Hex(row),
            body.GetProperty("wrongVersion").GetString(), body.GetProperty("realVersion").GetString(), new { }));
        var problem = await ExpectProblemAsync(apply, HttpStatusCode.Conflict, "not-eligible", "aynı hesap");
        problem.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Equal("same-account");
        (await kit.ReloadAsync(row)).MergedIntoId.Should().BeNull();
    }

    /// <summary>
    /// Anahtar varsayılan yapılandırmada kapalıdır (spec §17): uygun bir çiftin uygulaması 404 alır, <c>no-store</c>, hiçbir şey
    /// yazılmaz. Aynı veri, aynı oturum ve aynı gövdeyle anahtar açılınca 200: 404'ün tek nedeni anahtardır.
    /// </summary>
    [Fact]
    public async Task POST_anahtar_kapaliyken_404_ve_hicbir_sey_yazilmaz()
    {
        await using var off = new ApiFactory();
        off.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("ön koşul: varsayılan yapılandırmada anahtar kapalı");
        var kit = await CreateAsync(off);
        var (wrong, real) = await PairAsync(kit);
        var body = await kit.FixBodyAsync(wrong, real);

        using (var closed = await kit.PostFixAsync(wrong.Id, body))
            await ExpectProblemAsync(closed, HttpStatusCode.NotFound, null, "anahtar kapalı");
        var untouched = await kit.ReloadAsync(wrong);
        (untouched.MergedIntoId, untouched.Phone).Should().Be(((Guid?)null, wrong.Phone), "hiçbir şey yazılmaz");

        using var on = off.WithWebHostBuilder(builder => builder.UseSetting(EnabledKey, "true"));
        using var client = on.CreateClient();
        client.DefaultRequestHeaders.Authorization = kit.Sales.Client.DefaultRequestHeaders.Authorization;
        using var opened = await kit.PostFixAsync(wrong.Id, body, client);
        opened.StatusCode.Should().Be(HttpStatusCode.OK, await opened.Content.ReadAsStringAsync());
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id);
    }

    /// <summary>
    /// R'nin Id'si GUID değil ya da verilmemiş, R'nin projeksiyonu yok, T'nin Id'si GUID değil: 404, kodsuz ve
    /// <c>no-store</c> (önizlemeyle aynı, spec §6); hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task POST_into_GUID_degilse_404()
    {
        var kit = await CreateAsync(_factory);
        var (wrong, real) = await PairAsync(kit);
        var body = await kit.FixBodyAsync(wrong, real);

        var cases = new (string Path, UsernameFixBody Body, string Because)[]
        {
            (FixPath(wrong.Id), body with { Into = real.Username }, "R'nin Id'si GUID değil"),
            (FixPath(wrong.Id), body with { Into = null }, "hedef verilmemiş"),
            (FixPath(wrong.Id), body with { Into = Guid.NewGuid().ToString("N") }, "R'nin sunucuda projeksiyonu yok"),
            ($"/api/panel/customers/{wrong.Username}/username-fixes", body, "T'nin Id'si GUID değil"),
        };
        foreach (var (path, request, because) in cases)
        {
            using var resp = await kit.Sales.Client.PostAsJsonAsync(path, request);
            await ExpectProblemAsync(resp, HttpStatusCode.NotFound, null, because);
        }
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull("404 hiçbir şey yazmaz");
    }

    /// <summary>
    /// Gövdenin biçim hataları (bozuk JSON; <c>requestId</c> boş dize ya da GUID olmayan metin) eyleme hiç girmez: çerçevenin
    /// otomatik 400'üdür (<c>[ApiController]</c>, doğrulama ProblemDetails'i: <c>errors</c> alanı, başlık <c>invalid-request</c>
    /// değil) ve kapatma anahtarından önce gelir, anahtar kapalıyken de 400'dür. Sözleşme bilinçlidir: belirtilen hata sırası iyi
    /// biçimli gövdeler içindir, panel bilinmeyen 400'ü genel metne çevirir. Hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task POST_govde_bicim_hatasi_cercevenin_400u_anahtardan_once_gelir()
    {
        await using var off = new ApiFactory();
        off.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("ön koşul: varsayılan yapılandırmada anahtar kapalı");
        var closedKit = await CreateAsync(off);
        var (closedWrong, _) = await PairAsync(closedKit);
        var openKit = await CreateAsync(_factory);
        var (openWrong, _) = await PairAsync(openKit);

        var bodies = new (string Json, string Because)[]
        {
            ("{\"requestId\":", "bozuk JSON"),
            ("{\"requestId\":\"\"}", "requestId boş dize"),
            ("{\"requestId\":\"ornek-istek\"}", "requestId GUID değil"),
        };
        var sides = new[] { (closedKit, closedWrong, "anahtar kapalı"), (openKit, openWrong, "anahtar açık") };
        foreach (var (kit, wrong, keyState) in sides)
        {
            foreach (var (json, because) in bodies)
            {
                using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
                using var resp = await kit.Sales.Client.PostAsync(FixPath(wrong.Id), content);
                var raw = await resp.Content.ReadAsStringAsync();
                resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{keyState}, {because}: {raw}");
                var problem = Parse(raw);
                problem.TryGetProperty("errors", out _).Should().BeTrue($"{keyState}, {because}: çerçevenin doğrulama yanıtı");
                OptionalString(problem, "title").Should().NotBe("invalid-request", $"{keyState}, {because}: servisin kodu değil");
            }
            (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull($"{keyState}: hiçbir şey yazılmaz");
        }
    }

    /// <summary>T ile R kiracının farklı lisanslarındaysa uygulama 409 <c>different-license</c> (spec §6), iki yönde de;
    /// <c>no-store</c>, hiçbir şey yazılmaz.</summary>
    [Fact]
    public async Task POST_farkli_lisansta_409_different_license()
    {
        var kit = await CreateAsync(_factory);
        var second = await kit.SecondLicenseAsync();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await second.RowAsync(realName);

        foreach (var (from, to, because) in new[] { (wrong, real, "T → R"), (real, wrong, "R → T") })
        {
            using var resp = await kit.PostFixAsync(from.Id, AnyVersions(to.Id));
            await ExpectProblemAsync(resp, HttpStatusCode.Conflict, "different-license", because);
        }
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull();
        (await kit.ReloadAsync(real)).MergedIntoId.Should().BeNull();
    }

    /// <summary>
    /// Kopya T'nin uygulaması (spec §6, §10): hedef başka bir hesapsa 409 <c>already-merged-elsewhere</c> ve
    /// <c>canonicalId</c> (T'nin güncel asıl kaydı), <c>no-store</c>; hedef T'nin asıl kaydıysa düzeltme zaten yapılmıştır:
    /// 200, istekteki <c>requestId</c> ve aynı <c>canonicalId</c>.
    /// </summary>
    [Fact]
    public async Task POST_kopya_T_409_already_merged_elsewhere_hedefi_asil_kayitsa_200()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var canonical = await kit.RowAsync(realName);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = canonical.Id);
        var other = await kit.RowAsync();

        using (var elsewhere = await kit.PostFixAsync(wrong.Id, AnyVersions(other.Id)))
        {
            var problem = await ExpectProblemAsync(elsewhere, HttpStatusCode.Conflict, "already-merged-elsewhere", "başka hedef");
            problem.GetProperty("canonicalId").GetString().Should().Be(Hex(canonical), "T'nin güncel asıl kaydı");
        }

        var request = AnyVersions(canonical.Id);
        using var done = await kit.PostFixAsync(wrong.Id, request);
        var raw = await done.Content.ReadAsStringAsync();
        done.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        NoStore(done).Should().BeTrue();
        var result = Parse(raw);
        result.GetProperty("requestId").GetGuid().Should().Be(request.RequestId!.Value);
        result.GetProperty("canonicalId").GetString().Should().Be(Hex(canonical));
        (await kit.ReloadAsync(other)).MergedIntoId.Should().BeNull();
    }

    // ── Kaldır (plan Görev 13; spec §9, §16-4) ────────────────────────────────

    /// <summary>
    /// Kaldır 204 döner, <c>no-store</c>: takma ada an ve kaldıran (sahipte boş) yazılır, denetim satırı aynı kayıtta
    /// (spec §13): hedef kiracı hesabı, ayrıntı yalnız Id (tanıtıcı, anahtar ve telefon yok). Rotadaki hesap kartın herhangi
    /// bir hesabıdır: grup üyesi ve kopya da olur. Zaten kaldırılmış takma ad yine 204 alır; ikinci denetim satırı yazılmaz,
    /// an yeniden yazılmaz. Kart artık o satırı göstermez.
    /// </summary>
    [Fact]
    public async Task Kaldir_204_tekrar_204_tek_denetim_satiri()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName, group: group);
        var member = await kit.RowAsync(group: group, platform: "youtube");
        var aliasId = await FixAsync(kit, wrong, real);

        using (var first = await kit.Sales.Client.DeleteAsync(AliasPath(member.Id, aliasId)))
        {
            first.StatusCode.Should().Be(HttpStatusCode.NoContent, await first.Content.ReadAsStringAsync());
            NoStore(first).Should().BeTrue();
        }
        var removed = await AliasRowAsync(kit, aliasId);
        removed.RemovedAt.Should().NotBeNull("grup üyesinin kartından kaldırılır");
        removed.RemovedByOperatorId.Should().BeNull("sahipte eleman boş");

        using (var again = await kit.Sales.Client.DeleteAsync(AliasPath(wrong.Id, aliasId)))
            again.StatusCode.Should().Be(HttpStatusCode.NoContent,
                "zaten kaldırılmış: yine 204; kopya Id'si de kartın hesabıdır");
        (await AliasRowAsync(kit, aliasId)).RemovedAt.Should().Be(removed.RemovedAt, "tekrar yeniden yazmaz");

        var audit = (await RemovalAuditsAsync(kit)).Should().ContainSingle("tekrar ikinci denetim satırı yazmaz").Subject;
        (audit.TargetType, audit.TargetId).Should().Be((AuditTargets.Customer, kit.TenantId.ToString()),
            "customer hedefi kiracı hesabıdır");
        var ownerEmail = await kit.Sales.ReadDbAsync(db => db.Customers.AsNoTracking()
            .Where(c => c.Id == kit.TenantId).Select(c => c.Email).SingleAsync());
        audit.AdminUsername.Should().Be(ownerEmail, "sahipte denetimin e-postası kiracınınkidir");
        var details = Parse(audit.Details!);
        FieldsOf(details).Should().BeEquivalentTo(RemovalDetailFields, "yalnız Id");
        (details.GetProperty("aliasId").GetGuid(), details.GetProperty("sourceId").GetGuid(),
                details.GetProperty("targetId").GetGuid())
            .Should().Be((aliasId, wrong.Id, real.Id));
        details.GetProperty("operatorId").ValueKind.Should().Be(JsonValueKind.Null, "sahipte eleman boş");
        audit.Details.Should().NotContainAny(new[]
        {
            wrongName, realName, WpfCustomerProjection.IdentityKeyOf(wrongName), phone[^10..],
        }, "denetimde tanıtıcı ve telefon yok");
        (await CardFixAsync(kit, real.Id)).GetProperty("aliases").GetArrayLength()
            .Should().Be(0, "kaldırılan takma ad kartta görünmez");
    }

    /// <summary>
    /// Takma adın güncel hedefi rotadaki kişinin üyesi değilse 404 (spec §16-4): aynı lisansta başka kişi, kiracının başka
    /// lisansı, başka kiracının hesabı, öbür kiracının istemcisi; takma ad yoksa, başka lisanstaysa ya da Id'ler GUID değilse
    /// de. Hepsi aynı kodsuz 404'tür, <c>no-store</c>; hiçbir şey yazılmaz. Kontrol: doğru kişinin kartından 204.
    /// </summary>
    [Fact]
    public async Task Kaldir_baska_kisinin_takma_adinda_404()
    {
        var kit = await CreateAsync(_factory);
        var foreign = await CreateAsync(_factory);
        var second = await kit.SecondLicenseAsync();
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName);
        var alias = await kit.AliasAsync(await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id), real.Id);
        var stranger = await kit.RowAsync();
        var elsewhere = await second.RowAsync();
        var elsewhereAlias = await second.AliasAsync(
            await second.RowAsync(shape: r => r.MergedIntoId = elsewhere.Id), elsewhere.Id);
        var foreignRow = await foreign.RowAsync();
        var owner = kit.Sales.Client;

        var cases = new (HttpClient Client, string Path, string Because)[]
        {
            (owner, AliasPath(stranger.Id, alias.Id), "hedef rotadaki kişinin üyesi değil"),
            (owner, AliasPath(elsewhere.Id, alias.Id), "rotadaki hesap kiracının başka lisansında"),
            (owner, AliasPath(real.Id, elsewhereAlias.Id), "takma ad başka lisansta"),
            (owner, AliasPath(foreignRow.Id, alias.Id), "rotadaki hesap başka kiracının"),
            (foreign.Sales.Client, AliasPath(real.Id, alias.Id), "öbür kiracı bu kiracının takma adını kaldıramaz"),
            (owner, AliasPath(real.Id, Guid.NewGuid()), "takma ad yok"),
            (owner, AliasPath(Guid.NewGuid(), alias.Id), "rotadaki hesabın projeksiyonu yok"),
            (owner, $"/api/panel/customers/{real.Id:N}/username-aliases/{wrongName}", "takma adın Id'si GUID değil"),
            (owner, $"/api/panel/customers/{realName}/username-aliases/{alias.Id}", "hesabın Id'si GUID değil"),
        };
        var problems = new List<(string? Type, string? Title)>();
        foreach (var (client, path, because) in cases)
        {
            using var resp = await client.DeleteAsync(path);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{because}: {raw}");
            NoStore(resp).Should().BeTrue($"{because}: 404 de saklanmaz");
            var problem = Parse(raw);
            FieldsOf(problem).Should().BeSubsetOf(PlainProblemFields, $"{because}: 404 iş kodu ve uzantı taşımaz");
            problems.Add((OptionalString(problem, "type"), OptionalString(problem, "title")));
        }
        problems.Distinct().Should().ContainSingle("bütün 404'ler aynıdır: neden ayırt edilmez");

        (await AliasRowAsync(kit, alias.Id)).RemovedAt.Should().BeNull("404 hiçbir şey yazmaz");
        (await AliasRowAsync(kit, elsewhereAlias.Id)).RemovedAt.Should().BeNull();
        (await RemovalAuditsAsync(kit)).Should().BeEmpty();
        (await RemovalAuditsAsync(foreign)).Should().BeEmpty();

        using var own = await owner.DeleteAsync(AliasPath(real.Id, alias.Id));
        own.StatusCode.Should().Be(HttpStatusCode.NoContent, "kontrol: doğru kişinin kartından kaldırılır");
    }

    /// <summary>
    /// Kaldır kapatma anahtarından bağımsızdır (spec §9, §17: geri dönüşte operatörün tek aracı) ve yalnız <c>customers</c>
    /// ister (S2): kutusu olmayan eleman 403 <c>section-forbidden</c> alır, hiçbir şey yazılmaz; kutulu eleman 204 alır,
    /// kaldıran olarak o eleman yazılır (takma adda ve denetimde). Anahtar kapalı ve etkin takma ad kalmayınca kartın alanı
    /// null olur.
    /// </summary>
    [Fact]
    public async Task Kaldir_anahtar_kapaliyken_calisir_kutusuz_elemana_403()
    {
        await using var off = new OperatorPanelApiFactory();
        off.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("ön koşul: varsayılan yapılandırmada anahtar kapalı");
        var kit = await CreateAsync(off);
        await kit.EnableSectionsAsync();
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName);
        var alias = await kit.AliasAsync(await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id), real.Id);
        var path = AliasPath(real.Id, alias.Id);

        foreach (var sections in new[] { PanelSection.All & ~PanelSection.Customers, PanelSection.None })
        {
            var (denied, _) = await kit.StaffAsync(sections);
            using (denied)
            {
                using var resp = await denied.DeleteAsync(path);
                var raw = await resp.Content.ReadAsStringAsync();
                resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{sections}: {raw}");
                Parse(raw).GetProperty("title").GetString().Should().Be(PanelAccessFilter.SectionForbiddenTitle);
            }
        }
        (await AliasRowAsync(kit, alias.Id)).RemovedAt.Should().BeNull("403 hiçbir şey yazmaz");

        var (member, operatorId) = await kit.StaffAsync(PanelSection.Customers);
        using (member)
        using (var resp = await member.DeleteAsync(path))
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());

        var removed = await AliasRowAsync(kit, alias.Id);
        removed.RemovedAt.Should().NotBeNull("anahtar kapalıyken de kaldırılır");
        removed.RemovedByOperatorId.Should().Be(operatorId, "kaldıran eleman");
        var audit = (await RemovalAuditsAsync(kit)).Should().ContainSingle().Subject;
        Parse(audit.Details!).GetProperty("operatorId").GetGuid().Should().Be(operatorId, "denetimde eleman");
        var staffEmail = await kit.Sales.ReadDbAsync(db => db.OperatorUsers.AsNoTracking()
            .Where(o => o.Id == operatorId).Select(o => o.Email).SingleAsync());
        audit.AdminUsername.Should().Be(staffEmail, "elemanda denetimin e-postası kaldıran elemanınkidir");
        (await CardFixAsync(kit, real.Id)).ValueKind.Should().Be(JsonValueKind.Null,
            "anahtar kapalı ve etkin takma ad kalmadı");
    }

    /// <summary>
    /// Kaldır'ın tek kaydı denetim satırının kaydıdır (<see cref="IAuditService"/>: çağıranın işleminde kaydeder, istisnayı
    /// yutmaz; bütün dal düzeltmesi W7H madde 69). Servis bir gün kaydetmezse (istisnayı yutan "en iyi çaba" sürümü gibi) an ve
    /// kaldıran izleyicide kalır, Kaldır hiçbir şey yazmadan 204 dönerdi. Koruma: denetimden sonra izleyicide değişiklik
    /// kalmışsa istisna; istek 500 (TestServer işlenmemiş istisnayı istemciye fırlatır), takma ad etkin kalır, denetim satırı
    /// yok. Kaydetmeyen denetim, aynı veritabanını kullanan kopya host'a konur.
    /// </summary>
    [Fact]
    public async Task Kaldir_denetim_kaydetmezse_500_takma_ad_etkin_kalir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName);
        var alias = await kit.AliasAsync(await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id), real.Id);

        HttpStatusCode status;
        Exception? root = null;
        await using (var host = _factory.WithWebHostBuilder(b =>
                         b.ConfigureTestServices(s => s.AddScoped<IAuditService, UnsavedAudit>())))
        {
            using var client = host.CreateClient();
            client.DefaultRequestHeaders.Authorization = kit.Sales.Client.DefaultRequestHeaders.Authorization;
            try
            {
                using var resp = await client.DeleteAsync(AliasPath(real.Id, alias.Id));
                status = resp.StatusCode;
            }
            catch (Exception e)
            {
                // TestServer işlenmemiş istisnayı istemciye fırlatır; prod'da 500.
                (status, root) = (HttpStatusCode.InternalServerError, e.GetBaseException());
            }
        }

        status.Should().Be(HttpStatusCode.InternalServerError, "kaydetmeyen denetim Kaldır'ı yazımsız bir 204'e çevirmez");
        root.Should().BeOfType<InvalidOperationException>();
        (await AliasRowAsync(kit, alias.Id)).RemovedAt.Should().BeNull("hiçbir şey yazılmaz: takma ad etkin kalır");
        (await RemovalAuditsAsync(kit)).Should().BeEmpty();
    }

    /// <summary>
    /// Kaldır birleştirmeyi geri almaz ama aynı yazımın yeni bir düzeltmesine yol açar (spec §6 <c>alias-exists</c>, §20):
    /// eski yazımla sonradan açılan yeni bir asıl kayıt (sohbet satırı) etkin takma ad varken uygun değildir; takma ad
    /// R'nin kartından kaldırılınca aynı düzeltme uygun olur ve uygulanır. İlk birleştirme yerinde kalır: T kopya, Shopper
    /// bağı R'de, ilk düzeltme kaydının gönderim listesi T'nin formunu taşır (S4: Kaldır yalnız yeni kaynakların bağlanmasını
    /// durdurur). Eski takma ad kaldırılmış olarak durur, yeni takma ad etkin olur ve kartta yalnız o görünür.
    /// </summary>
    [Fact]
    public async Task Kaldirdan_sonra_birlesme_yerinde_ayni_duzeltme_yeniden_yapilabilir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var form = await kit.FormAsync(phone, s => s.InstagramUsername = wrongName);
        var link = await kit.LinkAsync(await kit.ShopperAsync(phone), wrong.Platform, wrongName, wrong.Id);
        var firstAlias = await FixAsync(kit, wrong, real);
        var reborn = await kit.RowAsync(wrongName);

        var blocked = await kit.PreviewAsync(reborn, real);
        (blocked.Eligible, blocked.AliasOwner?.CustomerId).Should().Be((false, Hex(real)), "ön koşul: takma ad engeller");
        blocked.Reasons.Should().Equal(UsernameFixReasons.AliasExists);

        using (var removed = await kit.Sales.Client.DeleteAsync(AliasPath(real.Id, firstAlias)))
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent, await removed.Content.ReadAsStringAsync());

        (await kit.LinkTargetsAsync(link)).Should().BeEquivalentTo(new Dictionary<Guid, Guid?> { [link] = real.Id },
            "Kaldır geçmiş bağı kesmez");
        var firstListed = await kit.Sales.ReadDbAsync(async db =>
        {
            var record = await db.CustomerUsernameFixRecords.AsNoTracking()
                .SingleAsync(r => r.LicenseId == kit.LicenseId && r.WrongCustomerId == wrong.Id);
            return await db.CustomerUsernameFixSubmissions.AsNoTracking()
                .Where(s => s.FixRecordId == record.Id).Select(s => s.IntakeFormSubmissionId).ToListAsync();
        });
        firstListed.Should().Equal(new[] { form.Id }, "Kaldır düzeltme kaydının gönderim listesine dokunmaz");

        var preview = await kit.PreviewAsync(reborn, real);
        (preview.Eligible, preview.AliasOwner).Should().Be((true, (UsernameFixAccountDto?)null), "alias-exists artık yok");
        preview.Reasons.Should().BeEmpty();
        var secondAlias = await FixAsync(kit, reborn, real);

        secondAlias.Should().NotBe(firstAlias);
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id, "ilk birleştirme yerinde kalır");
        (await kit.ReloadAsync(reborn)).MergedIntoId.Should().Be(real.Id);
        var (first, second) = (await AliasRowAsync(kit, firstAlias), await AliasRowAsync(kit, secondAlias));
        first.RemovedAt.Should().NotBeNull("Kaldır geri alınmaz");
        (second.RemovedAt, second.SourceCustomerId, second.TargetCustomerId, second.IdentityKey).Should().Be(
            ((DateTimeOffset?)null, reborn.Id, real.Id, WpfCustomerProjection.IdentityKeyOf(wrongName)), "yeni takma ad etkin");
        (await CardFixAsync(kit, real.Id)).GetProperty("aliases").EnumerateArray()
            .Select(a => a.GetProperty("aliasId").GetGuid()).Should().Equal(new[] { secondAlias }, "kartta yalnız etkin olan");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string PreviewPath(Guid wrongId, Guid realId) =>
        $"/api/panel/customers/{wrongId:N}/username-fix?into={realId:N}";

    /// <summary>Kaldır'ın yolu: kartın hesabı ("N" hex) ve takma adın Id'si (kart alanındaki biçimiyle).</summary>
    private static string AliasPath(Guid customerId, Guid aliasId) =>
        $"/api/panel/customers/{customerId:N}/username-aliases/{aliasId}";

    /// <summary>T → R düzeltmesi, panelin akışıyla (önizlemenin sürüm belirteçleri, sonra gönderim); yazılan takma adın Id'si.</summary>
    private static async Task<Guid> FixAsync(
        UsernameFixTestKit kit, WpfCustomerProjection wrong, WpfCustomerProjection real)
    {
        using var resp = await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real));
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return Parse(raw).GetProperty("aliasId").GetGuid();
    }

    /// <summary>Takma adın kaydedilmiş hâli, izlenmeden.</summary>
    private static Task<CustomerUsernameAlias> AliasRowAsync(UsernameFixTestKit kit, Guid aliasId) =>
        kit.Sales.ReadDbAsync(db => db.CustomerUsernameAliases.AsNoTracking().SingleAsync(a => a.Id == aliasId));

    /// <summary>Kiracının Kaldır denetim satırları (<c>customer.username-alias-removed</c>).</summary>
    private static Task<List<AuditLogEntry>> RemovalAuditsAsync(UsernameFixTestKit kit) =>
        kit.Sales.ReadDbAsync(db => db.AuditLogs.AsNoTracking()
            .Where(a => a.AdminId == kit.TenantId && a.EventType == AuditEvents.CustomerUsernameAliasRemoved)
            .ToListAsync());

    /// <summary>Kiracının kartındaki <c>usernameFix</c> alanı (null olabilir).</summary>
    private static async Task<JsonElement> CardFixAsync(UsernameFixTestKit kit, Guid customerId)
    {
        using var resp = await kit.Sales.Client.GetAsync($"/api/panel/customers/{customerId:N}");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return Parse(raw).GetProperty("usernameFix");
    }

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
        NoStore(resp).Should().BeTrue("409 de saklanmaz");
        var problem = Parse(raw);
        problem.GetProperty("title").GetString().Should().Be("already-merged-elsewhere");
        problem.GetProperty("status").GetInt32().Should().Be(409);
        problem.GetProperty("canonicalId").GetString().Should().Be(canonicalHex, "T'nin güncel asıl kaydı");
    }

    private static bool NoStore(HttpResponseMessage resp) => resp.Headers.CacheControl?.NoStore ?? false;

    /// <summary>
    /// Önizlemesiz bir uygulama gövdesi: biçimi geçerli, sürüm belirteçleri sıfır. Özne okunamazsa, lisanslar farklıysa ya da T
    /// kopyaysa yanıt sürüm karşılaştırmasından önce verilir; sürümün değeri o yanıtları etkilemez.
    /// </summary>
    private static UsernameFixBody AnyVersions(Guid into)
    {
        var zero = Convert.ToBase64String(new byte[8]);
        return new UsernameFixBody(Guid.NewGuid(), into.ToString("N"), zero, zero, new { });
    }

    /// <summary>
    /// Hata yanıtı: verilen durum, <c>no-store</c>; başlık verilmişse ProblemDetails başlığıdır, verilmemişse yalnız standart
    /// alanlar (kodsuz 404). Gövde döner.
    /// </summary>
    private static async Task<JsonElement> ExpectProblemAsync(
        HttpResponseMessage resp, HttpStatusCode status, string? title, string because)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(status, $"{because}: {raw}");
        NoStore(resp).Should().BeTrue($"{because}: hata yanıtı da saklanmaz");
        var problem = Parse(raw);
        if (title is null)
            FieldsOf(problem).Should().BeSubsetOf(PlainProblemFields, $"{because}: 404 iş kodu ve uzantı taşımaz");
        else
            problem.GetProperty("title").GetString().Should().Be(title, because);
        return problem;
    }

    /// <summary>Kitin lisansına bağlı, verilen kutucuklu bir eleman (<see cref="UsernameFixTestKit.StaffAsync"/>); güncel
    /// panelle giriş yapmış istemcisi.</summary>
    private static async Task<HttpClient> OperatorClientAsync(UsernameFixTestKit kit, PanelSection sections) =>
        (await kit.StaffAsync(sections)).Client;

    private static JsonElement Parse(string raw) => JsonSerializer.Deserialize<JsonElement>(raw, Web);

    /// <summary>Kaydetmeyen denetim servisi: istisnayı yutan ya da kaydı sonraya bırakan bir sürümün eşi. Hiçbir şey yazmaz,
    /// izleyiciye de eklemez.</summary>
    private sealed class UnsavedAudit : IAuditService
    {
        public Task LogAsync(
            string eventType, string targetType, string? targetId, object? details = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task LogLoginAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task LogLogoutAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task LogCustomerEventAsync(
            Guid customerId, string customerEmail, string eventType, string targetType, string? targetId, object? details,
            string? ipAddress, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private static IEnumerable<string> FieldsOf(JsonElement element) => element.EnumerateObject().Select(p => p.Name);

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
