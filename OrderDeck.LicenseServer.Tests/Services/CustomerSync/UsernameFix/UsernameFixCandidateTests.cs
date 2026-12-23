using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmede gerçek hesabın araması (<c>GET api/panel/customers/{wrongId}/username-fix/candidates?q=</c>; spec
/// 2026-12-22 §3 S1, §15 Adım 1, §16-1, §17; plan Görev 15), InMemory. Okuyucu doğrudan
/// (<see cref="UsernameFixCandidateReader.SearchAsync"/>), uç yalnız yetki, anahtar ve telin biçimi için. Kapsam aynı lisans
/// ve platform, asıl, silinmemiş, uygulamadan açılmamış ve T olmayan satırlardır; boş terim T'nin aynı platformdaki grup
/// üyelerini verir. Sayılar adayın asıl kaydı ve kopyaları üzerindendir. Özel karakterlerin joker sayılmaması, harf farkı ve
/// yirmi sonuç sınırı gerçek SQL'de (<see cref="UsernameFixCandidateRelationalTests"/>). Kişisel veri yoktur: adlar
/// kimliklerden üretilir, telefonlar <see cref="TestPhone"/>'dan, elemanın giriş sözcüğü her çağrıda üretilir.
/// </summary>
public sealed class UsernameFixCandidateTests : IClassFixture<UsernameFixCandidateTests.EnabledFactory>
{
    /// <summary>Kapatma anahtarının yapılandırma anahtarı (ortamda <c>CustomerUsernameFix__Enabled</c>).</summary>
    private const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

    /// <summary>Aday satırının alanları (spec §16-1); panel (<c>pickCandidate</c>) bu adları okur.</summary>
    private static readonly string[] CandidateFields =
        ["customerId", "platform", "handle", "displayName", "orderCount", "lastOrderAt", "phoneMasked", "sameGroup"];

    private readonly EnabledFactory _factory;

    public UsernameFixCandidateTests(EnabledFactory factory) => _factory = factory;

    /// <summary>Kapatma anahtarı açık, kutucuklu lisansın panel eşiği bağlı <see cref="ApiFactory"/>.</summary>
    public sealed class EnabledFactory : OperatorPanelApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?>(base.ExtraConfig) { [EnabledKey] = "true" };
    }

    /// <summary>
    /// Kapsam dışı satır hiçbir aramada dönmez (spec S1): kiracının başka lisansındaki, başka platformdaki, kopya, KVKK ile
    /// silinmiş, uygulamadan açılmış satır ve T'nin kendisi. Her durumda dışarıdaki satır T'nin grubundadır (başka lisansta aynı
    /// numarayla) ve adı terime uyar: ne terimle ne boş terimle (grup üyeleri) gelir. Aynı gruptaki, adı terime uyan kapsam içi
    /// aday iki aramada da tek satırdır.
    /// </summary>
    [Theory]
    [InlineData("baska-lisans")]
    [InlineData("baska-platform")]
    [InlineData("kopya")]
    [InlineData("silinmis")]
    [InlineData("uygulamadan-acilmis")]
    [InlineData("T")]
    public async Task Kapsam_disi_satir_donmez(string kind)
    {
        var kit = await CreateAsync(_factory);
        var stem = NewStem();
        var group = NewGroup();
        var wrong = await kit.RowAsync($"ornekhesap{stem}", NewPhone(), group);
        var real = await kit.RowAsync($"ornek_hesap{stem}", group: group);
        var outsiderName = $"ornek.hesap{stem}";
        WpfCustomerProjection? outsider = kind switch
        {
            "baska-lisans" => await (await kit.SecondLicenseAsync()).RowAsync(outsiderName, group: group),
            "baska-platform" => await kit.RowAsync(outsiderName, group: group, platform: "youtube"),
            "kopya" => await kit.RowAsync(outsiderName, group: group, shape: r => r.MergedIntoId = real.Id),
            "silinmis" => await kit.RowAsync(outsiderName, group: group,
                shape: r => r.PurgedAt = DateTimeOffset.UtcNow.AddHours(-1)),
            "uygulamadan-acilmis" => await kit.RowAsync(outsiderName, group: group, shape: r => r.CreatedByShopper = true),
            "T" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

        foreach (var q in new[] { stem, "" })
        {
            var ids = (await kit.CandidatesAsync(wrong.Id, q))!.Items.Select(i => i.CustomerId).ToList();
            ids.Should().Equal(new[] { Hex(real) }, $"{kind}, q = '{q}': yalnız kapsam içi aday");
            ids.Should().NotContain(Hex(wrong), "T hiçbir zaman aday değildir");
            if (outsider is not null) ids.Should().NotContain(Hex(outsider), $"{kind} aday değildir");
        }
    }

    /// <summary>
    /// Boş terim (yok, boş, yalnız boşluk ya da yalnız <c>@</c>) T'nin aynı platformdaki grup üyelerini verir (spec §16-1:
    /// "Bu kişinin öbür hesapları"); hepsi <c>sameGroup</c>'tur, siparişli olan önce. Grubun başka platformdaki üyesi ve gruba
    /// girmeyen aday gelmez. Kullanıcı adı boş üyenin tanıtıcısı null'dır. T grupsuzsa liste boştur.
    /// </summary>
    [Fact]
    public async Task Bos_arama_yalniz_grup_uyelerini_doner()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), group);
        var real = await kit.RowAsync(realName, group: group);
        var nameless = await kit.RowAsync("", group: group);
        var otherPlatform = await kit.RowAsync(group: group, platform: "youtube");
        var outsider = await kit.RowAsync(NewSpellings().Real);
        await kit.OrderAsync(real);
        await kit.OrderAsync(outsider);

        foreach (var q in new string?[] { null, "", "   ", "@" })
        {
            var items = (await kit.CandidatesAsync(wrong.Id, q))!.Items;
            items.Select(i => (i.CustomerId, i.SameGroup)).Should().Equal(
                new[] { (Hex(real), true), (Hex(nameless), true) }, $"q = '{q}': grup üyeleri, siparişli olan önce");
            items.Select(i => i.CustomerId).Should().NotContain(new[] { Hex(otherPlatform), Hex(outsider) },
                "başka platformdaki üye ve grup dışı aday boş aramada gelmez");
            items[0].Handle.Should().Be(realName);
            items[1].Handle.Should().BeNull("kullanıcı adı boş hesabın tanıtıcısı yoktur");
        }

        var lone = await kit.RowAsync(NewSpellings().Wrong, NewPhone());
        (await kit.CandidatesAsync(lone.Id, ""))!.Items.Should().BeEmpty("grupsuz T'nin grup üyesi yok");
    }

    /// <summary>
    /// Telefon tam eşleşir (spec §16-1, <c>ReturnQueries</c> deseni): terim <see cref="PhoneNormalizer.TryNormalize"/> ile
    /// normalize edilip projeksiyondaki telefona eşitlenir; numaranın her yazılışı aynı adayı bulur, parçası bulmaz. Yanıtta
    /// telefon yalnız son 2 haneyle görünür; telefonsuz adayda null.
    /// </summary>
    [Fact]
    public async Task Telefon_her_yazimda_tam_eslesir_ve_son_iki_hane_gorunur()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var phone = NewPhone(wrong.Phone);
        var real = await kit.RowAsync(realName, phone);
        var phoneless = await kit.RowAsync(realName + "2");
        var national = phone[3..];

        var spellings = new[]
        {
            phone, national, "0" + national, "90" + national,
            $"0{national[..3]} {national[3..6]} {national[6..8]} {national[8..]}",
            $"+90 ({national[..3]}) {national[3..6]}-{national[6..]}",
        };
        foreach (var q in spellings)
        {
            var item = (await kit.CandidatesAsync(wrong.Id, q))!.Items.Should().ContainSingle(q).Subject;
            item.CustomerId.Should().Be(Hex(real), q);
            item.PhoneMasked.Should().Be("*** ** " + phone[^2..], "yalnız son iki hane");
        }

        foreach (var part in new[] { national[..7], national[3..] })
            (await kit.CandidatesAsync(wrong.Id, part))!.Items.Should().BeEmpty($"'{part}': telefon parçası eşleşmez");

        var byName = (await kit.CandidatesAsync(wrong.Id, realName))!.Items.ToDictionary(i => i.CustomerId);
        byName.Keys.Should().BeEquivalentTo(new[] { Hex(real), Hex(phoneless) }, "ön koşul: ikisi de adıyla bulunur");
        byName[Hex(real)].PhoneMasked.Should().Be("*** ** " + phone[^2..]);
        byName[Hex(phoneless)].PhoneMasked.Should().BeNull("telefonsuz adayda maskeli telefon yok");
    }

    /// <summary>
    /// Ad soyad ve görünen ad da aranır (spec §16-1): kullanıcı adı terime uymayan iki aday bulunur, biri ad soyadıyla, öbürü
    /// yalnız görünen adıyla; adı terime uymayan aday gelmez. Yanıttaki <c>displayName</c> kartın kuralıdır
    /// (<c>PanelCustomersController.ResolveDisplayName</c>, sonra <see cref="CustomerHandle.ReadableName"/>): ad soyad
    /// doluyken ad soyad, boşsa (yalnız boşluk da boştur) görünen ad; kanal kimliği biçimindeki ad gösterilmez (null). Adlar
    /// kimliklerden üretilir.
    /// </summary>
    [Fact]
    public async Task Ad_soyad_ve_gorunen_ad_eslesir_gorunen_ad_kartin_kuralidir()
    {
        var kit = await CreateAsync(_factory);
        var stem = NewStem();
        var wrong = await kit.RowAsync(NewSpellings().Wrong, NewPhone());
        var byFullName = await kit.RowAsync(
            shape: r => (r.FullName, r.DisplayName) = ($"ad {stem} soyad", $"takma-{NewStem()}"));
        var byDisplayName = await kit.RowAsync(shape: r => (r.FullName, r.DisplayName) = ("  ", $"takma-{stem}"));
        var channelShaped = await kit.RowAsync($"ornek_{stem}", shape: r => r.DisplayName = $"UC{Guid.NewGuid():N}"[..24]);
        await kit.RowAsync(shape: r => (r.FullName, r.DisplayName) = ($"ad {NewStem()}", $"takma-{NewStem()}"));

        var items = (await kit.CandidatesAsync(wrong.Id, stem))!.Items;

        items.ToDictionary(i => i.CustomerId, i => i.DisplayName).Should().BeEquivalentTo(
            new Dictionary<string, string?>
            {
                [Hex(byFullName)] = byFullName.FullName,
                [Hex(byDisplayName)] = byDisplayName.DisplayName,
                [Hex(channelShaped)] = null,
            },
            "ad soyadla, görünen adla ve kullanıcı adıyla bulunanlar; görünen ad kartın kuralıyla");
    }

    /// <summary>
    /// Sipariş sayısı ve son sipariş adayın asıl kaydı ve kopyaları üzerindendir (spec §16-1): kopyanın ve kopyanın kopyasının
    /// siparişleri asıl kaydın satırına girer, en son siparişin anı kopyadan gelse de. İkisi de kartın satış tanımıyla sayılır
    /// (spec §16-1; bütün dal düzeltmesi madde 43): basılmamış, iptal edilmiş, kargo ücreti ve onaysız yedek satırları ne
    /// sayıya ne son siparişe girer, daha yeni olsalar da; tek hesaplı aday kartta aynı sayıyla görünür (gruplu kişinin kartı
    /// bütün üyeleri sayar). Kopyalar ayrı satır olmaz; siparişsiz adayda ve yalnız satış dışı satırları olan adayda sayı 0, son
    /// sipariş null: ikisi de satışı olmayanlar olarak en sonda, Id sırasıyla.
    /// </summary>
    [Fact]
    public async Task Siparis_sayisi_kopyalarin_siparislerini_icerir()
    {
        var kit = await CreateAsync(_factory);
        var stem = NewStem();
        var wrong = await kit.RowAsync($"ornekhesap{stem}", NewPhone());
        var real = await kit.RowAsync($"ornek_hesap{stem}");
        var copy = await kit.RowAsync($"ornek_eski{stem}", shape: r => r.MergedIntoId = real.Id);
        var older = await kit.RowAsync($"ornek_daha_eski{stem}", shape: r => r.MergedIntoId = copy.Id);
        var orderless = await kit.RowAsync($"ornek.hesap{stem}");
        var unsold = await kit.RowAsync($"ornek.satissiz{stem}");
        var session = await kit.SessionAsync();
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        await kit.OrderAsync(real, session, o => o.AddedAt = at);
        await kit.OrderAsync(older, session, o => o.AddedAt = at.AddDays(2));
        await kit.OrderAsync(copy, session, o => o.AddedAt = at.AddDays(3));
        // Kartın satış sayısına girmeyen satırlar, hepsi daha yeni: asıl kayıtta, kopyada ve yalnız bunları taşıyan adayda.
        Action<Order>[] notSales =
        [
            o => o.CancelledAt = at.AddDays(9),
            o => o.IsShippingFee = true,
            o => o.IsTentativeBackup = true,
            o => o.PrintedAt = null,
        ];
        foreach (var (notSale, addedAt) in notSales.Select((shape, i) => (shape, at.AddDays(4 + i))))
            foreach (var row in new[] { real, copy, unsold })
                await kit.OrderAsync(row, session, o =>
                {
                    o.AddedAt = addedAt;
                    notSale(o);
                });

        var items = (await kit.CandidatesAsync(wrong.Id, stem))!.Items;

        var orderlessOnes = new[] { orderless, unsold }
            .OrderBy(r => Hex(r), StringComparer.Ordinal)
            .Select(r => (Hex(r), 0, (DateTimeOffset?)null));
        items.Select(i => (i.CustomerId, i.OrderCount, i.LastOrderAt)).Should().Equal(
            new[] { (Hex(real), 3, (DateTimeOffset?)at.AddDays(3)) }.Concat(orderlessOnes),
            "kopyaların satışları asıl kayda sayılır, satış dışı satırlar sayılmaz; kopyalar ayrı satır değildir");
        using var card = await kit.Sales.Client.GetAsync($"/api/panel/customers/{Hex(real)}");
        var raw = await card.Content.ReadAsStringAsync();
        card.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        Json(raw).GetProperty("orderCount").GetInt32().Should().Be(3, "tek hesaplı aday kartta aynı sayıyla görünür");
    }

    /// <summary>
    /// Uç (spec §16-1, §17): kapatma anahtarı varsayılan yapılandırmada kapalıdır ve uç 404 verir, <c>no-store</c>; aynı veri
    /// ve oturumla anahtar açılınca 200. Anahtar açıkken yalnız <c>customers</c> ister (S2): kutusu olmayan eleman 403
    /// <c>section-forbidden</c>, kutulu eleman ve sahip 200 ve <c>Cache-Control: no-store</c>. Gövde panelin sözleşmesidir
    /// (<c>{ items: [...] }</c>, alanlar camelCase, boş değerler null olarak yazılır); <c>customerId</c> önizlemenin
    /// <c>into</c>'suna aynen verilir ve sütunun <c>customerId</c>'sidir; tam telefon geçmez. Bilinmeyen, başka kiracının ya da
    /// GUID olmayan T 404'tür; kopya ya da silinmiş T 404 değil, boş listedir.
    /// </summary>
    [Fact]
    public async Task Anahtar_kapaliyken_404_kutusuz_elemana_403_kutuluya_200_ve_no_store()
    {
        await using (var off = new ApiFactory())
        {
            off.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
                .Should().BeFalse("ön koşul: varsayılan yapılandırmada anahtar kapalı");
            var offKit = await CreateAsync(off);
            var (offWrongName, offRealName) = NewSpellings();
            var offWrong = await offKit.RowAsync(offWrongName, NewPhone());
            await offKit.RowAsync(offRealName);
            var offPath = CandidatesPath(offWrong.Id, offRealName);

            using (var closed = await offKit.Sales.Client.GetAsync(offPath))
            {
                closed.StatusCode.Should().Be(HttpStatusCode.NotFound, await closed.Content.ReadAsStringAsync());
                NoStore(closed).Should().BeTrue("404 de saklanmaz");
            }

            using var on = off.WithWebHostBuilder(builder => builder.UseSetting(EnabledKey, "true"));
            using var client = on.CreateClient();
            client.DefaultRequestHeaders.Authorization = offKit.Sales.Client.DefaultRequestHeaders.Authorization;
            using var opened = await client.GetAsync(offPath);
            opened.StatusCode.Should().Be(HttpStatusCode.OK, "aynı veriyle anahtar açılınca: 404'ün tek nedeni anahtardır");
        }

        var kit = await CreateAsync(_factory);
        await kit.EnableSectionsAsync();
        var (wrongName, realName) = NewSpellings();
        var wrongPhone = NewPhone();
        var realPhone = NewPhone(wrongPhone);
        var wrong = await kit.RowAsync(wrongName, wrongPhone);
        var real = await kit.RowAsync(realName, realPhone);
        var path = CandidatesPath(wrong.Id, realName);

        foreach (var sections in new[] { PanelSection.All & ~PanelSection.Customers, PanelSection.None })
        {
            var (denied, _) = await kit.StaffAsync(sections);
            using (denied)
            using (var resp = await denied.GetAsync(path))
            {
                var raw = await resp.Content.ReadAsStringAsync();
                resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{sections}: {raw}");
                Json(raw).GetProperty("title").GetString().Should().Be(PanelAccessFilter.SectionForbiddenTitle);
            }
        }

        var (member, _) = await kit.StaffAsync(PanelSection.Customers);
        using (member)
            foreach (var (client, who) in new[] { (member, "kutulu eleman"), (kit.Sales.Client, "sahip") })
            {
                using var resp = await client.GetAsync(path);
                var raw = await resp.Content.ReadAsStringAsync();
                resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{who}: {raw}");
                NoStore(resp).Should().BeTrue($"{who}: aday listesi saklanmaz");
                raw.Should().NotContain(realPhone[3..], $"{who}: tam telefon geçmez");

                var body = Json(raw);
                body.EnumerateObject().Select(p => p.Name).Should().Equal("items");
                var item = body.GetProperty("items").EnumerateArray().Should().ContainSingle(who).Subject;
                item.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(CandidateFields, "boş değerler de yazılır");
                item.GetProperty("customerId").GetString().Should().Be(Hex(real));
                item.GetProperty("platform").GetString().Should().Be(UsernameFixTestKit.Instagram);
                item.GetProperty("handle").GetString().Should().Be(realName);
                item.GetProperty("displayName").ValueKind.Should().Be(JsonValueKind.Null);
                item.GetProperty("orderCount").GetInt32().Should().Be(0);
                item.GetProperty("lastOrderAt").ValueKind.Should().Be(JsonValueKind.Null, "siparişsiz hesap");
                item.GetProperty("phoneMasked").GetString().Should().Be("*** ** " + realPhone[^2..]);
                item.GetProperty("sameGroup").GetBoolean().Should().BeFalse();
            }

        using (var preview = await kit.Sales.Client.GetAsync(
                   $"/api/panel/customers/{wrong.Id:N}/username-fix?into={Hex(real)}"))
        {
            var raw = await preview.Content.ReadAsStringAsync();
            preview.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            Json(raw).GetProperty("real").GetProperty("customerId").GetString()
                .Should().Be(Hex(real), "adayın customerId'si önizlemenin into'su ve sütunun customerId'sidir");
        }

        var foreign = await CreateAsync(_factory);
        var foreignWrong = await foreign.RowAsync(NewSpellings().Wrong, NewPhone());
        var notFound = new (string Path, string Because)[]
        {
            (CandidatesPath(Guid.NewGuid(), realName), "T'nin sunucuda projeksiyonu yok"),
            (CandidatesPath(foreignWrong.Id, realName), "T başka kiracının"),
            ($"/api/panel/customers/{wrongName}/username-fix/candidates?q={realName}", "T'nin Id'si GUID değil"),
        };
        foreach (var (missingPath, because) in notFound)
        {
            using var resp = await kit.Sales.Client.GetAsync(missingPath);
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{because}: {await resp.Content.ReadAsStringAsync()}");
            NoStore(resp).Should().BeTrue($"{because}: 404 de saklanmaz");
        }

        var copyWrong = await kit.RowAsync(NewSpellings().Wrong, shape: r => r.MergedIntoId = real.Id);
        var purgedWrong = await kit.RowAsync(NewSpellings().Wrong, shape: r => r.PurgedAt = DateTimeOffset.UtcNow.AddHours(-1));
        foreach (var (row, because) in new[] { (copyWrong, "kopya T"), (purgedWrong, "silinmiş T") })
        {
            using var resp = await kit.Sales.Client.GetAsync(CandidatesPath(row.Id, realName));
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{because}: 404 değil, {raw}");
            NoStore(resp).Should().BeTrue(because);
            Json(raw).GetProperty("items").GetArrayLength().Should().Be(0, $"{because}: boş liste");
        }
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Aday aramanın yolu, terim kaçışlı.</summary>
    private static string CandidatesPath(Guid wrongId, string q) =>
        $"/api/panel/customers/{wrongId:N}/username-fix/candidates?q={Uri.EscapeDataString(q)}";

    /// <summary>Bir testin adlarına eklenen üretilmiş ortak parça; aramanın terimi olarak da kullanılır.</summary>
    private static string NewStem() => Guid.NewGuid().ToString("N")[..10];

    private static bool NoStore(HttpResponseMessage resp) => resp.Headers.CacheControl?.NoStore ?? false;

    private static JsonElement Json(string raw) => JsonSerializer.Deserialize<JsonElement>(raw);
}
