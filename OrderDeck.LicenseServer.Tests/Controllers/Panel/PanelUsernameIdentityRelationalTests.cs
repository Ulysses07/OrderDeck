using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Kimlik kuralının sorguları gerçek SQL Server'da (spec 2026-12-22 §7, §20 "kimlik kuralının takma ad okuması"; plan Görev
/// 14): liste sayfası takma adı kiracının bütün lisansları için tek sorguda okur (satır ya da lisans başına sorgu yok);
/// hedeflerin projeksiyonu yalnız takma ad çıkınca okunur. Siparişli tek hesaplı kart da takma adı tek sorguda okur: kart
/// alanı ve kural aynı okumayı paylaşır. Okumalar <see cref="ReadQueryHook"/>'la sayılır: kancanın koşulu
/// her okuma komutunda sorulur, metni kaydeder ve hiç tutmaz, yani gövde hiç koşmaz. Davranışın ayrıntısı
/// <see cref="PanelUsernameIdentityTests"/>'te. Testler kapatma anahtarı kapalıyken koşar; kimlikler ve adlar üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelUsernameIdentityRelationalTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sql;
    private ReadHookRelationalApiFactory _factory = null!;

    public PanelUsernameIdentityRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new ReadHookRelationalApiFactory(await _sql.CreateDatabaseAsync());
        _factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("kimlik kuralı kapatma anahtarından bağımsızdır; testler anahtar kapalıyken koşar");
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Kiracının iki lisansında birer düzeltilmiş çift (R'nin en yeni siparişi T'den taşınmış, eski yazımlı). Liste önce takma
    /// adsız okunur (kural devrede değil, en yeni siparişin yazımı), sonra iki lisansa takma ad yazılıp yeniden: iki okumada da
    /// takma ad tablosuna tek sorgu gider, takma adlı okumada yalnız hedeflerin projeksiyonu eklenir ve iki satır da R'nin
    /// kimliğini gösterir. İlk istek ısınmadır: bir kerelik okumalar ölçüme girmez.
    /// </summary>
    [Fact]
    public async Task Iki_lisansli_kiracida_liste_sayfasi_takma_adi_tek_sorguda_okur()
    {
        var first = await CreateAsync(_factory);
        var pairs = new[] { await MovedPairAsync(first), await MovedPairAsync(await first.SecondLicenseAsync()) };
        pairs.Select(p => p.Real.LicenseId).Distinct().Should().HaveCount(2, "ön koşul: çiftler iki ayrı lisansta");
        await CountedListAsync(first);

        var before = await CountedListAsync(first);
        foreach (var pair in pairs) await pair.Kit.AliasAsync(pair.Wrong, pair.Real.Id);
        var after = await CountedListAsync(first);

        before.AliasReads.Should().Be(1, "takma adsız sayfada da takma ad tek sorguda sorulur");
        after.AliasReads.Should().Be(1, "iki lisansın takma adları tek sorguda: kiracının bütün lisansları birlikte");
        after.AllReads.Should().Be(before.AllReads + 1,
            "takma ad çıkınca hedeflerin projeksiyonu tek sorguda okunur; takma adsız sayfada hiç okunmaz");
        foreach (var pair in pairs)
        {
            before.Rows[Hex(pair.Real)].Username.Should().Be(pair.Wrong.Username,
                "takma ad yokken kural devrede değil: en yeni siparişin yazımı");
            after.Rows[Hex(pair.Real)].Should().Be((pair.Real.Username, pair.Real.FullName),
                "kural iki lisansta da uygulanır: R'nin kullanıcı adı ve ad soyadı");
        }
    }

    /// <summary>
    /// Siparişli tek hesaplı kart (bütün dal düzeltmesi madde 40): takma ad tablosuna tek sorgu gider. Kartın
    /// <c>usernameFix</c> alanı ve kimlik kuralı aynı okumayı paylaşır (kaldırılmışlar dahil okunur, alan yalnız etkinleri
    /// gösterir). Kart R'nin kimliğini gösterir.
    /// </summary>
    [Fact]
    public async Task Siparisli_tek_hesapli_kart_takma_adi_tek_sorguda_okur()
    {
        var kit = await CreateAsync(_factory);
        var pair = await MovedPairAsync(kit);
        await kit.AliasAsync(pair.Wrong, pair.Real.Id);

        var (raw, reads) = await CountedAsync(kit, $"/api/panel/customers/{Hex(pair.Real)}");

        reads.Count(IsAliasRead).Should().Be(1, "kart alanı ve kimlik kuralı takma adları tek okumada paylaşır");
        var card = JsonSerializer.Deserialize<JsonElement>(raw, Web);
        (card.GetProperty("username").GetString(), card.GetProperty("displayName").GetString())
            .Should().Be((pair.Real.Username, pair.Real.FullName), "kural kartta uygulanır");
        card.GetProperty("usernameFix").GetProperty("aliases").GetArrayLength().Should().Be(1, "etkin takma ad kartta");
    }

    /// <summary>
    /// Kartın okuma sırası (W7F incelemesi K2): kart takma adı en yeni siparişten sonra okur, liste ve arama gibi. RCSI'da her
    /// komut kendi anlık görüntüsünü görür; düzeltme takma adı ve T'nin siparişinin taşınmasını birlikte commit eder. Kanca
    /// düzeltmeyi kartın ilk sipariş okumasının hemen önünde yazar: kart taşınan siparişi de takma adı da görür, R'nin
    /// kimliğini ve "eski yazım" satırını gösterir. Takma ad siparişlerden önce okunsaydı kart taşınan siparişi takma adsız
    /// görür ve eski yazımı kimlik olarak gösterirdi.
    /// </summary>
    [Fact]
    public async Task Kart_takma_adi_en_yeni_siparisten_sonra_okur()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var now = DateTimeOffset.UtcNow;
        var real = await kit.RowAsync(realName, shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        await kit.OrderAsync(real, shape: o => o.UpdatedAt = now.AddDays(-2));
        var moved = await kit.OrderAsync(wrong, shape: o => o.UpdatedAt = now.AddDays(-3));

        _factory.Queries.Arm(
            when: text => text.Contains("[Orders]", StringComparison.Ordinal),
            before: async () =>
            {
                // Düzeltmenin yazdıkları: T kopya olur, siparişi R'ye UpdatedAt = now ile taşınır, takma ad R'ye bağlanır.
                await kit.UpdateAsync(wrong, r => r.MergedIntoId = real.Id);
                await kit.Sales.WithDbAsync(async db =>
                {
                    var order = await db.Orders.SingleAsync(o => o.Id == moved.Id);
                    (order.CustomerId, order.UpdatedAt) = (Hex(real), DateTimeOffset.UtcNow);
                });
                await kit.AliasAsync(wrong, real.Id);
            });
        string raw;
        try
        {
            using var resp = await kit.Sales.Client.GetAsync($"/api/panel/customers/{Hex(real)}");
            raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        }
        finally
        {
            _factory.Queries.Disarm();
        }

        var card = JsonSerializer.Deserialize<JsonElement>(raw, Web);
        (card.GetProperty("username").GetString(), card.GetProperty("displayName").GetString())
            .Should().Be((real.Username, real.FullName), "kart taşınan siparişi gördüyse takma adı da görür");
        card.GetProperty("usernameFix").GetProperty("aliases").GetArrayLength()
            .Should().Be(1, "aynı okumada eski yazım satırı da gelir");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Pair(UsernameFixTestKit Kit, WpfCustomerProjection Real, WpfCustomerProjection Wrong);

    private sealed record Counted(
        IReadOnlyDictionary<string, (string? Username, string? DisplayName)> Rows, int AliasReads, int AllReads);

    /// <summary>
    /// Lisansta düzeltilmiş bir çift, takma adı henüz yazılmamış: R (ad soyadı üretilir), kopyası T, R'nin eski siparişi ve
    /// T'nin R'nin anahtarına taşınmış, eski yazımlı en yeni siparişi.
    /// </summary>
    private static async Task<Pair> MovedPairAsync(UsernameFixTestKit kit)
    {
        var (wrongName, realName) = NewSpellings();
        var now = DateTimeOffset.UtcNow;
        var real = await kit.RowAsync(realName, shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.MergedIntoId = real.Id);
        await kit.OrderAsync(real, shape: o => o.UpdatedAt = now.AddDays(-2));
        await kit.OrderAsync(wrong, shape: o => (o.CustomerId, o.UpdatedAt) = (Hex(real), now));
        return new Pair(kit, real, wrong);
    }

    /// <summary>Kiracının müşteri listesi (ilk sayfa): satırların kimliği, takma ad tablosuna giden ve bütün okuma
    /// komutlarının sayısı.</summary>
    private async Task<Counted> CountedListAsync(UsernameFixTestKit kit)
    {
        var (raw, texts) = await CountedAsync(kit, "/api/panel/customers");
        var rows = JsonSerializer.Deserialize<JsonElement>(raw, Web).GetProperty("customers").EnumerateArray()
            .ToDictionary(
                c => c.GetProperty("id").GetString()!,
                c => (c.GetProperty("username").GetString(), c.GetProperty("displayName").GetString()));
        return new Counted(rows, texts.Count(IsAliasRead), texts.Count);
    }

    /// <summary>Bir panel isteğinin ham gövdesi (200 olmalı) ve isteğin bütün okuma komutlarının metni.</summary>
    private async Task<(string Raw, IReadOnlyList<string> Reads)> CountedAsync(UsernameFixTestKit kit, string path)
    {
        var reads = new ConcurrentQueue<string>();
        _factory.Queries.Arm(
            when: text =>
            {
                reads.Enqueue(text);
                return false;
            },
            before: () => Task.CompletedTask);
        string raw;
        try
        {
            using var resp = await kit.Sales.Client.GetAsync(path);
            raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        }
        finally
        {
            _factory.Queries.Disarm();
        }
        return (raw, reads.ToList());
    }

    /// <summary>Okuma komutu takma ad tablosuna mı gidiyor.</summary>
    private static bool IsAliasRead(string text) => text.Contains("[CustomerUsernameAliases]", StringComparison.Ordinal);
}
