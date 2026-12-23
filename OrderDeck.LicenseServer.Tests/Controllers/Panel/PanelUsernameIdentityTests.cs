using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Kimlik kuralı: taşınan sipariş tanıtıcıyı belirlemez (spec 2026-12-22 §7, §18 "Kimlik kuralı"; plan Görev 14), InMemory.
/// Panel listesi ve kartı tek hesaplı siparişli kişinin, genel arama müşteri isabetinin kimliğini en son güncellenen
/// siparişten okur. Düzeltme T'nin siparişlerini R'ye <c>UpdatedAt = now</c> ile taşır; o siparişin yazımı kişinin asıl
/// kaydına hedeflenen bir takma ada (kaldırılmış olsa da) eşitse kimlik asıl kaydınkidir. Düzeltme tohumdan kurulur (T kopya,
/// takma ad, R'nin anahtarında eski yazımlı en yeni sipariş): uygulama ucu anahtar kapalıyken 404'tür, kural ise anahtardan
/// bağımsızdır (spec §9, §17); testler anahtar kapalıyken koşar. KVKK: takma adın hedefi silinmişse kimlik
/// "(silinmiş hesap)"tır, ne hedefin kullanıcı adı ne eski yazım yanıta geçer. Kuralın SQL çevirisi ve sorgu sayısı
/// <see cref="PanelUsernameIdentityRelationalTests"/>'te. Kişisel veri yoktur: adlar ve metinler kimliklerden üretilir,
/// telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
public sealed class PanelUsernameIdentityTests : IClassFixture<ApiFactory>
{
    private const string List = "liste";
    private const string Card = "kart";
    private const string Search = "arama";

    private static readonly string[] Screens = [List, Card, Search];

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly ApiFactory _factory;

    public PanelUsernameIdentityTests(ApiFactory factory)
    {
        _factory = factory;
        factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("kimlik kuralı kapatma anahtarından bağımsızdır; testler anahtar kapalıyken koşar");
    }

    /// <summary>
    /// T'nin R'ye taşınan siparişi R'nin kendi siparişinden yenidir ve adları R'ninkilerden farklıdır; liste satırı, kart ve
    /// genel aramanın müşteri isabeti yine R'nin kimliğini gösterir: kullanıcı adı ve tanıtıcı R'nin, görünen ad R'nin ad
    /// soyadı (<c>ResolveDisplayName</c>). Arama eski yazımla yapılır: taşınan sipariş R'yi o yazımla bulur (spec §4, yan
    /// etki) ama isabet R'yi gösterir. Liste ve arama yanıtında eski yazım hiç geçmez (kartta "eski yazım" satırı bilerek
    /// onu gösterir, Görev 13); siparişin görünen adı hiçbir ekranda geçmez.
    /// </summary>
    [Theory]
    [InlineData(List)]
    [InlineData(Card)]
    [InlineData(Search)]
    public async Task T_nin_daha_yeni_siparisi_R_nin_kimligini_degistirmez(string screen)
    {
        var kit = await CreateAsync(_factory);
        var pair = await FixedAsync(kit);

        var (raw, shown) = await ShownAsync(kit, screen, pair.Real, pair.Wrong.Username);

        shown.Should().Be(CanonicalOf(pair.Real), "{0}: taşınan siparişin yazımı ve adı kimliği belirlemez", screen);
        raw.Should().NotContain(pair.Moved.DisplayName!, "siparişteki ad gösterilmez");
        if (screen != Card) raw.Should().NotContain(pair.Wrong.Username, "eski yazım yanıta taşınmaz");
    }

    /// <summary>Kaldır yalnız yeni kaynakların bağlanmasını durdurur (S4); kimlik kuralı kaldırılmış takma adı da sayar (spec §9
    /// "Bakan yerler", §18): üç ekran R'yi gösterir. Anahtar kapalı ve etkin takma ad yok: kartta "eski yazım" satırı da
    /// olmadığı için eski yazım hiçbir yanıtta geçmez.</summary>
    [Fact]
    public async Task Kaldirilmis_takma_adda_da_kural_surer()
    {
        var kit = await CreateAsync(_factory);
        var pair = await FixedAsync(kit, removedAt: DateTimeOffset.UtcNow.AddHours(-1));

        foreach (var screen in Screens)
        {
            var (raw, shown) = await ShownAsync(kit, screen, pair.Real, pair.Wrong.Username);
            shown.Should().Be(CanonicalOf(pair.Real), "{0}: kaldırılmış takma ad da kuralı tetikler", screen);
            raw.Should().NotContain(pair.Wrong.Username, "{0}: eski yazım yanıta taşınmaz", screen);
        }
    }

    /// <summary>
    /// Takma ad yoksa (düzeltme yapılmadı; satırlar masaüstünde Seçilenleri Birleştir gibi takma adsız birleşti) kural devreye
    /// girmez: üç ekran bugünkü gibi en yeni siparişin kimliğini gösterir, o sipariş kopyanın yazımını taşısa da. Aynı kiracıda
    /// takma adlı başka bir düzeltme vardır: sayfanın takma ad okuması boş değildir, kural kişiye göre uygulanır.
    /// </summary>
    [Fact]
    public async Task Takma_adi_olmayan_kiside_en_yeni_siparisin_adi_gorunur()
    {
        var kit = await CreateAsync(_factory);
        var elsewhere = await FixedAsync(kit);
        var (copyName, ownName) = NewSpellings();
        var now = DateTimeOffset.UtcNow;
        var person = await kit.RowAsync(ownName, shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var copy = await kit.RowAsync(copyName, shape: r => r.MergedIntoId = person.Id);
        await kit.OrderAsync(person, shape: o => o.UpdatedAt = now.AddDays(-2));
        var newest = await kit.OrderAsync(copy, shape: o => (o.CustomerId, o.UpdatedAt) = (Hex(person), now));
        (await LatestOrderUsernameAsync(kit, person)).Should().Be(copyName, "ön koşul: en yeni sipariş kopyanın yazımında");

        foreach (var screen in Screens)
            (await ShownAsync(kit, screen, person, copyName)).Shown.Should().Be(OrderIdentityOf(newest),
                "{0}: takma adsız kişide kimlik bugünkü gibi en yeni siparişten", screen);
        (await ShownAsync(kit, List, elsewhere.Real, elsewhere.Wrong.Username)).Shown.Username
            .Should().Be(elsewhere.Real.Username, "kontrol: aynı sayfadaki takma adlı kişide kural uygulanır");
    }

    /// <summary>
    /// Eski yazımı taşıyan başka bir asıl kayıt (düzeltmeden sonra sohbetten açılmış gerçek @eski-yazım hesabı, S5 kural 1)
    /// kendi adıyla görünür: takma ad ona değil R'ye hedeflenmiştir. Liste satırı ve kartı kendi siparişinin kimliğini taşır;
    /// eski yazımla arama iki isabet döner: R'ninki R'nin kimliğiyle, öbürününki kendi adıyla.
    /// </summary>
    [Fact]
    public async Task Eski_yazimli_baska_musteri_kendi_adiyla_gorunur()
    {
        var kit = await CreateAsync(_factory);
        var pair = await FixedAsync(kit);
        var other = await kit.RowAsync(pair.Wrong.Username);
        var otherOrder = await kit.OrderAsync(other, shape: o => o.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(1));
        var own = OrderIdentityOf(otherOrder);
        own.Username.Should().Be(pair.Wrong.Username, "ön koşul: öbür hesabın siparişi eski yazımı taşır");

        (await ShownAsync(kit, List, other, pair.Wrong.Username)).Shown.Should().Be(own, "liste: kendi siparişinin kimliği");
        (await ShownAsync(kit, Card, other, pair.Wrong.Username)).Shown.Should().Be(own, "kart: kendi siparişinin kimliği");
        (await ShownAsync(kit, Search, other, pair.Wrong.Username)).Shown.Should().Be(own, "arama: kendi isabeti kendi adıyla");
        (await ShownAsync(kit, Search, pair.Real, pair.Wrong.Username)).Shown.Should().Be(CanonicalOf(pair.Real),
            "aynı aramada R'nin isabeti R'nin kimliğiyle");
    }

    /// <summary>
    /// KVKK: kural silinmiş kişinin adını geri getirmez. Takma adın güncel hedefi (R) silinmiş, siparişleri boşaltılmış
    /// (kullanıcı adı mali kayıt olarak kalır): taşınan siparişin eski yazımı da R'nin saklı kullanıcı adı da yanıta geçmez;
    /// liste, kart ve arama kişi satırlarının kuralıyla "(silinmiş hesap)" gösterir, görünen ad boş
    /// (<see cref="CustomerIdentity.HandleOrPurged"/>; kartın "eski yazım" satırı da öyle, Görev 13).
    /// </summary>
    [Fact]
    public async Task Silinmis_hedefli_takma_adda_ne_silinmis_kisinin_adi_ne_eski_yazim_gorunur()
    {
        var kit = await CreateAsync(_factory);
        var pair = await FixedAsync(kit, purged: true);
        (await kit.ReloadAsync(pair.Real)).PurgedAt.Should().NotBeNull("ön koşul: takma adın hedefi silinmiş");

        foreach (var screen in Screens)
        {
            var (raw, shown) = await ShownAsync(kit, screen, pair.Real, pair.Wrong.Username);
            shown.Should().Be(PurgedIdentity, "{0}: silinmiş hedefin kimliği taşınmaz", screen);
            raw.Should().NotContain(pair.Real.Username, "{0}: silinmiş kişinin kullanıcı adı geçmez", screen)
                .And.NotContain(pair.Wrong.Username, "{0}: eski yazım da geçmez", screen);
        }
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Bir ekranın gösterdiği kimlik.</summary>
    private sealed record Shown(string? Username, string? Handle, string? DisplayName, string? Platform);

    /// <summary>Silinmiş hesabın kimliği: tanıtıcı yer tutucu, kullanıcı adı ve ad taşınmaz.</summary>
    private static readonly Shown PurgedIdentity =
        new(CustomerIdentity.PurgedText, CustomerIdentity.PurgedText, null, UsernameFixTestKit.Instagram);

    /// <summary>Asıl kaydın kimliği: kullanıcı adı, tanıtıcı (kanal kimliği olmayan kullanıcı adı aynen) ve görünen ad olarak
    /// ad soyad (<c>ResolveDisplayName</c>; tohumda dolu).</summary>
    private static Shown CanonicalOf(WpfCustomerProjection row) =>
        new(row.Username, row.Username, row.FullName, row.Platform);

    /// <summary>Siparişin kimliği: kullanıcı adı, tanıtıcı (kanal kimliği olmayan kullanıcı adı aynen), görünen adı ve
    /// platformu.</summary>
    private static Shown OrderIdentityOf(Order order) =>
        new(order.Username, order.Username, order.DisplayName, order.Platform);

    /// <summary>Düzeltilmiş çift: R, kopyası T, T'nin yazımının R'ye takma adı ve T'nin R'ye taşınmış en yeni siparişi.</summary>
    private sealed record Fixed(WpfCustomerProjection Real, WpfCustomerProjection Wrong, Order Moved);

    /// <summary>
    /// Bir düzeltmenin sonucu, tohumdan: R'nin ad soyadı ve görünen adı üretilir; T R'nin kopyasıdır; takma ad T'nin yazımını
    /// R'ye bağlar (<paramref name="removedAt"/> doluysa Kaldır'lanmış). R'nin kendi siparişi eskidir; T'nin siparişi R'nin
    /// anahtarına taşınmış, eski yazımlı ve en yenidir (taşıma <c>UpdatedAt = now</c> yazar); siparişlerin görünen adı
    /// üretilir, R'ninkilerden farklıdır. <paramref name="purged"/>: R ve T KVKK ile silinmiş, siparişlerin metni boşaltılmış
    /// (kullanıcı adı kalır).
    /// </summary>
    private static async Task<Fixed> FixedAsync(
        UsernameFixTestKit kit, DateTimeOffset? removedAt = null, bool purged = false)
    {
        var (wrongName, realName) = NewSpellings();
        var now = DateTimeOffset.UtcNow;
        var real = await kit.RowAsync(realName, shape: r =>
        {
            (r.FullName, r.DisplayName) = ($"ad-{Guid.NewGuid():N}", $"takma-{Guid.NewGuid():N}");
            if (purged) r.MarkPurged(now.AddHours(-1));
        });
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r =>
        {
            r.MergedIntoId = real.Id;
            if (purged) r.MarkPurged(now.AddHours(-1));
        });
        await kit.AliasAsync(wrong, real.Id, removedAt);
        await kit.OrderAsync(real, shape: o =>
        {
            o.UpdatedAt = now.AddDays(-2);
            if (purged) OrderTextScrub.Apply(o, now.AddHours(-1));
        });
        var moved = await kit.OrderAsync(wrong, shape: o =>
        {
            (o.CustomerId, o.UpdatedAt) = (Hex(real), now);
            if (purged) OrderTextScrub.Apply(o, now.AddHours(-1));
        });
        (await LatestOrderUsernameAsync(kit, real)).Should().Be(wrongName, "ön koşul: R'nin en yeni siparişi eski yazımlı");
        return new Fixed(real, wrong, moved);
    }

    /// <summary>Satırın anahtarındaki en son güncellenen siparişin kullanıcı adı.</summary>
    private static Task<string> LatestOrderUsernameAsync(UsernameFixTestKit kit, WpfCustomerProjection row)
    {
        var key = Hex(row);
        return kit.Sales.ReadDbAsync(db => db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == kit.LicenseId && o.CustomerId == key)
            .OrderByDescending(o => o.UpdatedAt)
            .Select(o => o.Username)
            .FirstAsync());
    }

    /// <summary>
    /// <paramref name="customer"/>'ın <paramref name="screen"/>'deki kimliği ve yanıtın ham gövdesi: liste satırı, kart ya da
    /// genel aramanın müşteri isabeti (arama <paramref name="term"/> ile). Ekranda kişinin tek satırı olmalı.
    /// </summary>
    private static async Task<(string Raw, Shown Shown)> ShownAsync(
        UsernameFixTestKit kit, string screen, WpfCustomerProjection customer, string term)
    {
        var (path, rows, idField) = screen switch
        {
            List => ("/api/panel/customers", "customers", "id"),
            Card => ($"/api/panel/customers/{Hex(customer)}", null, "customerId"),
            Search => ($"/api/panel/search?q={Uri.EscapeDataString(term)}", "customers", "customerId"),
            _ => throw new ArgumentOutOfRangeException(nameof(screen), screen, "bilinmeyen ekran"),
        };
        using var resp = await kit.Sales.Client.GetAsync(path);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var root = JsonSerializer.Deserialize<JsonElement>(raw, Web);
        var key = Hex(customer);
        var item = rows is null
            ? root
            : root.GetProperty(rows).EnumerateArray()
                .Should().ContainSingle(e => e.GetProperty(idField).GetString() == key, "{0}: kişinin tek satırı", screen)
                .Subject;
        item.GetProperty(idField).GetString().Should().Be(key, "{0}: ekran bu kişinin", screen);
        return (raw, new Shown(Text(item, "username"), Text(item, "handle"), Text(item, "displayName"), Text(item, "platform")));
    }

    private static string? Text(JsonElement item, string name) => item.GetProperty(name).GetString();
}
