using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin gerçek hesap araması gerçek SQL Server'da (spec 2026-12-22 §15 Adım 1, §16-1, Review Focus 1; plan
/// Görev 15): metin eşleşmesinin harmanı ve joker davranışı, aranabilir karakterlerin harmandaki ağırlığı, sıra, sınır ve
/// sayımın SQL çevirisi (<see cref="UsernameFixCandidateReader.SearchAsync"/> doğrudan). Kapsam ve telefon kuralları
/// InMemory'de (<see cref="UsernameFixCandidateTests"/>). Her test kendi veritabanında: örnek yazımlar sabit, kimlikler
/// üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixCandidateRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private RelationalApiFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixCandidateRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Review Focus 1: aranan metin düz metindir, SQL <c>LIKE</c>'ın jokerleri harf olarak aranır. <c>ornek_h</c> yalnız
    /// <c>ornek_hesap</c>'ı bulur: <c>ornek.hesap2</c>'yi (jokerde <c>_</c> noktaya uyardı) ve <c>ornekhesap2</c>'yi bulmaz;
    /// <c>ornek%</c> hiçbirini bulmaz, <c>[o]rnek_h</c> de (jokerde <c>[o]</c> bir harf sınıfıdır ve <c>ornek_hesap</c>'a
    /// uyardı). Nokta da harftir. Baştaki <c>@</c> önemsizdir; harf büyüklüğü önemsizdir (kullanıcı adının harmanı ve kimlik
    /// anahtarı); Türkçe büyük <c>İ</c> kimlik anahtarında <c>i</c>'dir. En kısa terim iki aranabilir karakterdir (harf, rakam,
    /// <c>_</c>, <c>.</c>): dört adın hepsinde geçen <c>o</c> boş listedir, <c>or</c> dördünü bulur. Emoji, sıfır genişlikli
    /// birleştirici, ek düzlemin süslü yazı harfleri (U+1D4D0 gibi) ve BMP'nin küçük büyük harf süslü yazısı (U+A731, U+1D07,
    /// U+1D20, U+1D05, U+1D00; Phonetic Extensions ve Latin Genişletilmiş-D) sayılmaz: Unicode'da harf sayılsalar da harmanda
    /// ağırlıkları yoktur, yalnız onlardan oluşan terim her satıra, bir harfle birlikte gelen terim o harfi içeren her satıra
    /// uyardı (W7F incelemesi K1). T (<c>ornekhesap</c>) hiçbir zaman dönmez.
    /// </summary>
    [Theory]
    [InlineData("ornek_h", new[] { "ornek_hesap" })]
    [InlineData("ornek.h", new[] { "ornek.hesap2" })]
    [InlineData("%", new string[] { })]
    [InlineData("ornek%", new string[] { })]
    [InlineData("[o]rnek_h", new string[] { })]
    [InlineData("@ornek_h", new[] { "ornek_hesap" })]
    [InlineData("ORNEK_H", new[] { "ornek_hesap" })]
    [InlineData("İlik", new[] { "ilikornek" })]
    [InlineData("o", new string[] { })]
    [InlineData("or", new[] { "ornek_hesap", "ornek.hesap2", "ornekhesap2", "ilikornek" })]
    [InlineData("\U0001F338", new string[] { })]
    [InlineData("\u200D\u200D", new string[] { })]
    [InlineData("\U0001D4D0\U0001D502", new string[] { })]
    [InlineData("a\U0001D4D0", new string[] { })]
    [InlineData("\uA731\u1D07\u1D20\u1D05\u1D00", new string[] { })]
    [InlineData("a\u1D00", new string[] { })]
    public async Task Ozel_karakter_joker_degildir_harf_farki_onemsizdir(string q, string[] expected)
    {
        var wrong = await _kit.RowAsync("ornekhesap", NewPhone());
        foreach (var name in new[] { "ornek_hesap", "ornek.hesap2", "ornekhesap2", "ilikornek" })
            await _kit.RowAsync(name);

        var items = (await _kit.CandidatesAsync(wrong.Id, q))!.Items;

        items.Select(i => i.Handle).Should().BeEquivalentTo(expected, $"q = '{q}'");
    }

    /// <summary>
    /// Aranabilir sayılan her karakter harmanda ağırlık taşır (W7F incelemesi K1): BMP'nin bütün kod noktaları taranır,
    /// <see cref="UsernameFixCandidateReader.IsSearchable"/>'ın saydıkları tek sorguda veritabanının varsayılan harmanıyla (ad
    /// kolonlarınınki) boş metne karşılaştırılır ve hiçbiri ona eşit çıkmaz: sayılan bir karakteri <c>LIKE</c> hiçbir zaman yok
    /// saymaz. Sayım bir izin listesidir; Türkçe harfler sayılır, küçük büyük harf süslü yazısı sayılmaz.
    /// </summary>
    [Fact]
    public async Task Aranabilir_sayilan_her_karakter_harmanda_agirlik_tasir()
    {
        var counted = Enumerable.Range(0, 0x10000)
            .Where(code => !char.IsSurrogate((char)code))
            .Select(code => new Rune(code))
            .Where(UsernameFixCandidateReader.IsSearchable)
            .ToList();
        var text = string.Concat(counted.Select(r => r.ToString()));

        var weightless = await _kit.Sales.ReadDbAsync(db => db.Database.SqlQuery<long>($"""
            SELECT s.value AS [Value]
            FROM GENERATE_SERIES(CAST(1 AS bigint), CAST(LEN({text}) AS bigint)) AS s
            WHERE SUBSTRING({text}, s.value, 1) = N''
            """).ToListAsync());

        counted.Should().HaveCountGreaterThan(500, "ön koşul: tarama Latin, Yunan, Kiril ve Arap harflerini sayar");
        weightless.Select(position => $"U+{counted[(int)position - 1].Value:X4}").Should()
            .BeEmpty("sayılan her karakter harmanda ağırlık taşır, LIKE onu yok saymaz");
        "çğıİöşüÇĞÖŞÜəƏ".EnumerateRunes().Should().OnlyContain(r => UsernameFixCandidateReader.IsSearchable(r),
            "Türkçe ve Azerice harfler sayılır");
        "\uA731\u1D07\u1D20\u1D05\u1D00\u2C65".EnumerateRunes().Should()
            .NotContain(r => UsernameFixCandidateReader.IsSearchable(r), "küçük büyük harf süslü yazısı sayılmaz");
    }

    /// <summary>
    /// Ad soyad ve görünen ad da düz metinle aranır (spec §16-1, Review Focus 1): harf büyüklüğü önemsizdir (kolonun harmanı;
    /// <c>Ö</c> ile <c>ö</c> da), <c>_</c> ve <c>%</c> harftir. Kullanıcı adları hiçbir terime uymaz: eşleşme yalnız ad
    /// kolonlarındandır. Türkçe <c>İ</c>/<c>ı</c> ad kolonlarında katlanmaz (okuyucunun bilinen sınırı).
    /// </summary>
    [Theory]
    [InlineData("ÖRNEK AD", new[] { "hesap1", "hesap2" })]
    [InlineData("ad_soyad", new[] { "hesap1", "hesap4" })]
    [InlineData("k%a", new[] { "hesap3" })]
    public async Task Ad_kolonlarinda_joker_yoktur_harf_farki_onemsizdir(string q, string[] expected)
    {
        var wrong = await _kit.RowAsync("ornekhesap", NewPhone());
        await _kit.RowAsync("hesap1", shape: r => r.FullName = "Örnek Ad_Soyad");
        await _kit.RowAsync("hesap2", shape: r => r.FullName = "Örnek Ad.Soyad");
        await _kit.RowAsync("hesap3", shape: r => r.FullName = "Örnek%Ad");
        await _kit.RowAsync("hesap4", shape: r => r.DisplayName = "Takma Ad_Soyad");

        var items = (await _kit.CandidatesAsync(wrong.Id, q))!.Items;

        items.Select(i => i.Handle).Should().BeEquivalentTo(expected, $"q = '{q}'");
    }

    /// <summary>
    /// Sıra ve sınır (spec §15 Adım 1, §16-1): T'nin grubunun üyeleri önce (eski siparişli ya da siparişsiz olsalar da), sonra
    /// son sipariş yeniden eskiye, aynı anda Id sırası; siparişsizler en sonda; en çok 20 satır. Kopyanın siparişi asıl kayda
    /// sayılır, son siparişi de: sayım ve son sipariş SQL'de çevrilir.
    /// </summary>
    [Fact]
    public async Task Yirmi_sonuc_siniri_ve_sira()
    {
        var kit = _kit;
        var stem = Guid.NewGuid().ToString("N")[..8];
        var group = NewGroup();
        var wrong = await kit.RowAsync($"ornekhesap{stem}", NewPhone(), group);
        var session = await kit.SessionAsync();
        var at = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

        var groupWithOrder = await kit.RowAsync($"ornek_grup1{stem}", group: group);
        await kit.OrderAsync(groupWithOrder, session, o => o.AddedAt = at.AddDays(-30));
        var groupOrderless = await kit.RowAsync($"ornek_grup2{stem}", group: group);

        // Grup dışı 22 aday: ilk 18'i ikişer ikişer aynı anda siparişli (eşitlikte Id sırası), son 4'ü siparişsiz. İlk adayın en
        // yeni siparişi kopyasında: aday öne geçer ve sayısı 2 olur.
        var outside = new List<(WpfCustomerProjection Row, DateTimeOffset? Last)>();
        for (var i = 0; i < 22; i++)
        {
            var row = await kit.RowAsync($"ornek_d{i:D2}{stem}");
            DateTimeOffset? last = i < 18 ? at.AddDays(i / 2) : null;
            if (last is { } added) await kit.OrderAsync(row, session, o => o.AddedAt = added);
            outside.Add((row, last));
        }
        var copy = await kit.RowAsync($"ornek_kopya{stem}", shape: r => r.MergedIntoId = outside[0].Row.Id);
        await kit.OrderAsync(copy, session, o => o.AddedAt = at.AddDays(20));
        outside[0] = (outside[0].Row, at.AddDays(20));

        var items = (await kit.CandidatesAsync(wrong.Id, stem))!.Items;

        var expected = new[] { Hex(groupWithOrder), Hex(groupOrderless) }
            .Concat(outside
                .OrderByDescending(x => x.Last)
                .ThenBy(x => Hex(x.Row), StringComparer.Ordinal)
                .Select(x => Hex(x.Row)))
            .Take(20)
            .ToList();
        items.Should().HaveCount(20, "24 eşleşmeden en çok 20");
        items.Select(i => i.CustomerId).Should().Equal(expected);
        items.Select(i => i.SameGroup).Should().Equal(Enumerable.Repeat(true, 2).Concat(Enumerable.Repeat(false, 18)),
            "grup üyeleri önce");
        items.Select(i => i.CustomerId).Should().NotContain(outside.Where(x => x.Last is null).Select(x => Hex(x.Row)),
            "siparişsiz grup dışı adaylar en sondadır ve sınıra takılır");
        (items[2].CustomerId, items[2].OrderCount, items[2].LastOrderAt)
            .Should().Be((Hex(outside[0].Row), 2, (DateTimeOffset?)at.AddDays(20)), "kopyanın siparişi asıl kayda sayılır");
    }
}
