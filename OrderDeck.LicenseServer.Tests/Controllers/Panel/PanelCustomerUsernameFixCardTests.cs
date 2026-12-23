using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Müşteri kartının yazım düzeltme alanı (<c>GET api/panel/customers/{customerId}</c> → <c>usernameFix</c>; spec 2026-12-22
/// §9 #9, §15 "Giriş" ve "eski yazım" satırı, §17; plan Görev 13), InMemory. Alan kapatma anahtarından
/// (<c>CustomerUsernameFix:Enabled</c>) bağımsız döner: anahtar açıkken düzeltme girişi (<c>fixEnabled</c>; aday kişinin
/// canlı, asıl, uygulamadan açılmamış üyeleri) ve etkin takma adlar; kapalıyken aday yok ama takma adlar gelir; alan yalnız
/// anahtar kapalı ve etkin takma ad yokken null. Takma ad satırı güncel hedefini (hesap ve tanıtıcı) taşır: gruplu kartın
/// başlığı temsil satırınındır, R sonradan S'ye birleşirse satır S'nin kartında durur ve Kaldır oradan çalışır; KVKK ile
/// silinmiş hedefin satırı "(silinmiş hesap)" olarak gelir. Kaldır'ın kendi kuralları <see cref="PanelUsernameFixControllerTests"/>'te,
/// kartın SQL çevirisi <see cref="PanelCustomerAccessTests"/>'te. Kişisel veri yoktur: adlar kimliklerden üretilir, telefonlar
/// <see cref="TestPhone"/>'dan.
/// </summary>
public sealed class PanelCustomerUsernameFixCardTests :
    IClassFixture<PanelCustomerUsernameFixCardTests.EnabledFactory>,
    IClassFixture<PanelCustomerUsernameFixCardTests.DisabledFactory>
{
    /// <summary>Kapatma anahtarının yapılandırma anahtarı (ortamda <c>CustomerUsernameFix__Enabled</c>).</summary>
    private const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary><c>usernameFix</c>'in alanları (spec §15).</summary>
    private static readonly string[] FixFields = ["fixEnabled", "wrongCandidateIds", "aliases"];

    /// <summary>"Eski yazım" satırının alanları: spec §15 ve plan Görev 13'ün eki (güncel hedefin hesabı ve tanıtıcısı).</summary>
    private static readonly string[] AliasFields =
        ["aliasId", "platform", "handle", "createdAt", "conflictSeenAt", "targetCustomerId", "targetHandle"];

    private readonly EnabledFactory _on;
    private readonly DisabledFactory _off;

    public PanelCustomerUsernameFixCardTests(EnabledFactory on, DisabledFactory off)
    {
        _on = on;
        _off = off;
    }

    /// <summary>Kapatma anahtarı açık <see cref="ApiFactory"/>.</summary>
    public sealed class EnabledFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [EnabledKey] = "true" };
    }

    /// <summary>Varsayılan yapılandırma: kapatma anahtarı kapalı (spec §17).</summary>
    public sealed class DisabledFactory : ApiFactory
    {
    }

    /// <summary>
    /// Anahtar açık, gruplu kişi (spec §15): <c>fixEnabled</c> true; adaylar kişinin canlı, asıl, uygulamadan açılmamış
    /// üyeleridir, KVKK ile silinmiş ve <c>CreatedByShopper</c> üye aday değildir. Takma ad satırı kartın sözleşmesidir:
    /// Id, platform, eski yazım, an, çakışma anı ve güncel hedefin hesabı ile tanıtıcısı. Kaldırılmış takma ad gelmez.
    /// </summary>
    [Fact]
    public async Task Anahtar_acik_kartta_adaylar_ve_takma_ad_doner()
    {
        var kit = await CreateAsync(_on);
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var real = await kit.RowAsync(realName, group: group);
        var other = await kit.RowAsync(phone: NewPhone(), group: group, platform: "youtube");
        await kit.RowAsync(group: group, shape: r => r.PurgedAt = DateTimeOffset.UtcNow.AddHours(-1));
        await kit.RowAsync(group: group, shape: r => r.CreatedByShopper = true);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id);
        var alias = await kit.AliasAsync(wrong, real.Id);
        var seenAt = DateTimeOffset.UtcNow.AddHours(-2);
        await SetConflictAsync(kit, alias, seenAt);
        var removedSource = await kit.RowAsync(NewSpellings().Wrong, shape: r => r.MergedIntoId = real.Id);
        await kit.AliasAsync(removedSource, real.Id, removedAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        await kit.OrderAsync(real);

        var card = await CardAsync(kit, real.Id);

        card.GetProperty("orderCount").GetInt32().Should().Be(1, "ön koşul: kartın siparişli dalı");
        var fix = card.GetProperty("usernameFix");
        FieldsOf(fix).Should().BeEquivalentTo(FixFields);
        fix.GetProperty("fixEnabled").GetBoolean().Should().BeTrue();
        Strings(fix.GetProperty("wrongCandidateIds")).Should().BeEquivalentTo(new[] { Hex(real), Hex(other) },
            "silinmiş ve uygulamadan açılmış üye aday değildir");
        var row = fix.GetProperty("aliases").EnumerateArray().Should().ContainSingle("kaldırılmış takma ad gelmez").Subject;
        FieldsOf(row).Should().BeEquivalentTo(AliasFields);
        row.GetProperty("aliasId").GetGuid().Should().Be(alias.Id);
        row.GetProperty("platform").GetString().Should().Be(UsernameFixTestKit.Instagram);
        row.GetProperty("handle").GetString().Should().Be(wrongName, "eski yazım");
        row.GetProperty("createdAt").GetDateTimeOffset().Should().Be(alias.CreatedAt);
        row.GetProperty("conflictSeenAt").GetDateTimeOffset().Should().Be(seenAt);
        row.GetProperty("targetCustomerId").GetString().Should().Be(Hex(real));
        row.GetProperty("targetHandle").GetString().Should().Be(realName);
    }

    /// <summary>
    /// Anahtar kapalı (spec §9, §17): düzeltme girişi yoktur (<c>fixEnabled</c> false, aday boş) ama var olan takma ad
    /// kartta çakışma uyarısının anıyla birlikte görünür; operatör onu Kaldır ile durdurabilir.
    /// </summary>
    [Fact]
    public async Task Anahtar_kapali_takma_ad_varken_fixEnabled_false_adaylar_bos_aliases_dolu()
    {
        ExpectDisabled();
        var kit = await CreateAsync(_off);
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id);
        var alias = await kit.AliasAsync(wrong, real.Id);
        var seenAt = DateTimeOffset.UtcNow.AddHours(-3);
        await SetConflictAsync(kit, alias, seenAt);
        await kit.OrderAsync(real);

        var fix = (await CardAsync(kit, real.Id)).GetProperty("usernameFix");

        FieldsOf(fix).Should().BeEquivalentTo(FixFields);
        fix.GetProperty("fixEnabled").GetBoolean().Should().BeFalse();
        fix.GetProperty("wrongCandidateIds").GetArrayLength().Should().Be(0, "anahtar kapalıyken aday yok");
        var row = fix.GetProperty("aliases").EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("aliasId").GetGuid().Should().Be(alias.Id);
        row.GetProperty("handle").GetString().Should().Be(wrongName);
        row.GetProperty("conflictSeenAt").GetDateTimeOffset().Should().Be(seenAt, "çakışma uyarısı da gelir");
        row.GetProperty("targetCustomerId").GetString().Should().Be(Hex(real));
    }

    /// <summary>
    /// Anahtar kapalı ve kişinin etkin takma adı yok: alan yazılır ama değeri null (eski panel için de aynı şekil).
    /// Kaldırılmış takma ad ve aynı lisanstaki başka kişinin takma adı sayılmaz; o kişinin kartında alan doludur.
    /// </summary>
    [Fact]
    public async Task Anahtar_kapali_ve_takma_ad_yokken_alan_null()
    {
        ExpectDisabled();
        var kit = await CreateAsync(_off);
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id);
        await kit.AliasAsync(wrong, real.Id, removedAt: DateTimeOffset.UtcNow.AddHours(-1));
        await kit.OrderAsync(real);
        var (otherWrongName, otherRealName) = NewSpellings();
        var other = await kit.RowAsync(otherRealName);
        var otherAlias = await kit.AliasAsync(
            await kit.RowAsync(otherWrongName, shape: r => r.MergedIntoId = other.Id), other.Id);

        var card = await CardAsync(kit, real.Id);

        card.TryGetProperty("usernameFix", out var fix).Should().BeTrue("alan yazılır");
        fix.ValueKind.Should().Be(JsonValueKind.Null, "anahtar kapalı ve etkin takma ad yok");
        (await CardAsync(kit, other.Id)).GetProperty("usernameFix").GetProperty("aliases").EnumerateArray()
            .Select(a => a.GetProperty("aliasId").GetGuid()).Should().Equal(new[] { otherAlias.Id },
                "kontrol: takma adı olan kişinin kartında alan dolu");
    }

    /// <summary>Siparişsiz kart (kartın sıfır siparişli dalı, kayıtlı ama satış yapmamış müşteri) da alanı taşır.</summary>
    [Fact]
    public async Task Siparissiz_kartta_da_alan_gelir()
    {
        var kit = await CreateAsync(_on);
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id);
        var alias = await kit.AliasAsync(wrong, real.Id);

        var card = await CardAsync(kit, real.Id);

        card.GetProperty("orderCount").GetInt32().Should().Be(0, "ön koşul: kartın siparişsiz dalı");
        var fix = card.GetProperty("usernameFix");
        FieldsOf(fix).Should().BeEquivalentTo(FixFields);
        fix.GetProperty("fixEnabled").GetBoolean().Should().BeTrue();
        Strings(fix.GetProperty("wrongCandidateIds")).Should().Equal(Hex(real));
        var row = fix.GetProperty("aliases").EnumerateArray().Should().ContainSingle().Subject;
        FieldsOf(row).Should().BeEquivalentTo(AliasFields);
        row.GetProperty("aliasId").GetGuid().Should().Be(alias.Id);
        row.GetProperty("targetCustomerId").GetString().Should().Be(Hex(real));
    }

    /// <summary>
    /// Gruplu kartta temsil satırı başka bir üye (X, telefonlu) olunca kartın başlığı X'indir, takma ad satırı ise bağlı
    /// olduğu hesabı (R) gösterir: Kaldır onayı doğru hesabı söyler (plan Görev 13, spec §15'e ek). Kart hangi üyeden
    /// açılırsa açılsın aynıdır.
    /// </summary>
    [Fact]
    public async Task Gruplu_kartta_temsil_baska_uyeyken_takma_ad_R_yi_gosterir()
    {
        var kit = await CreateAsync(_on);
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var representative = await kit.RowAsync(phone: NewPhone(), group: group,
            shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var real = await kit.RowAsync(realName, group: group);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id);
        var alias = await kit.AliasAsync(wrong, real.Id);
        await kit.OrderAsync(real);

        foreach (var opened in new[] { real, representative })
        {
            var card = await CardAsync(kit, opened.Id);
            card.GetProperty("customerId").GetString().Should().Be(Hex(representative), "ön koşul: temsil satırı X");
            (card.GetProperty("handle").GetString(), card.GetProperty("displayName").GetString())
                .Should().Be((representative.Username, representative.FullName), "kartın başlığı X'in");
            var row = card.GetProperty("usernameFix").GetProperty("aliases").EnumerateArray().Should().ContainSingle().Subject;
            row.GetProperty("aliasId").GetGuid().Should().Be(alias.Id);
            row.GetProperty("handle").GetString().Should().Be(wrongName);
            (row.GetProperty("targetCustomerId").GetString(), row.GetProperty("targetHandle").GetString())
                .Should().Be((Hex(real), realName), "takma ad R'ye bağlıdır, temsil satırına değil");
        }
    }

    /// <summary>
    /// Review Focus 5: T → R düzeltmesinden sonra R de S'ye düzeltilir (aynı uç, gerçek birleştirme). T'nin zinciri tek adımdır
    /// (birleştirme kopyaları düzleştirir); T'nin takma adı S'nin kartında, hedefi S olarak durur, kart R'nin eski Id'siyle
    /// açılsa da. Kaldır S'nin kartından çalışır; R'nin yazımının takma adı yerinde kalır.
    /// </summary>
    [Fact]
    public async Task R_S_ye_birlesince_takma_ad_S_nin_kartinda_ve_Kaldir_calisir()
    {
        var kit = await CreateAsync(_on);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var survivor = await kit.RowAsync();
        var aliasId = await FixAsync(kit, wrong, real);
        var realAliasId = await FixAsync(kit, real, survivor);

        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(survivor.Id, "ön koşul: T'nin zinciri tek adım");
        foreach (var opened in new[] { survivor, real })
        {
            var card = await CardAsync(kit, opened.Id);
            card.GetProperty("customerId").GetString().Should().Be(Hex(survivor));
            var rows = card.GetProperty("usernameFix").GetProperty("aliases").EnumerateArray()
                .ToDictionary(a => a.GetProperty("aliasId").GetGuid());
            rows.Keys.Should().BeEquivalentTo(new[] { aliasId, realAliasId });
            (rows[aliasId].GetProperty("targetCustomerId").GetString(), rows[aliasId].GetProperty("targetHandle").GetString())
                .Should().Be((Hex(survivor), survivor.Username), "T'nin takma adı güncel asıl kaydı (S) izler");
            rows[aliasId].GetProperty("handle").GetString().Should().Be(wrongName);
        }

        using (var removed = await kit.Sales.Client.DeleteAsync(AliasPath(survivor.Id, aliasId)))
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent, await removed.Content.ReadAsStringAsync());

        var stored = await kit.Sales.ReadDbAsync(db => db.CustomerUsernameAliases.AsNoTracking()
            .Where(a => a.Id == aliasId || a.Id == realAliasId).ToDictionaryAsync(a => a.Id, a => a.RemovedAt));
        stored[aliasId].Should().NotBeNull("Kaldır S'nin kartından çalışır");
        stored[realAliasId].Should().BeNull("öbür takma ad yerinde kalır");
        (await CardAsync(kit, survivor.Id)).GetProperty("usernameFix").GetProperty("aliases").EnumerateArray()
            .Select(a => a.GetProperty("aliasId").GetGuid()).Should().Equal(new[] { realAliasId },
                "kaldırılan takma ad kartta görünmez");
    }

    /// <summary>
    /// KVKK ile silinmiş üyeye hedeflenen takma ad kartta "(silinmiş hesap)" olarak gelir, hem hedefin hem eski yazımın
    /// yerinde: silinmiş üyenin hesabı karta taşınmaz (kart <c>identities</c> kuralı). Kişinin öbür takma adları olduğu gibi
    /// gelir; silinmiş üye aday değildir. Operatör silinmiş hedefin takma adını da Kaldır'abilir (yalnız kimliği gerekir).
    /// </summary>
    [Fact]
    public async Task Silinmis_hedefli_takma_ad_silinmis_hesap_olarak_gelir_obur_takma_adlar_da_gelir()
    {
        var kit = await CreateAsync(_on);
        var group = NewGroup();
        var live = await kit.RowAsync(phone: NewPhone(), group: group);
        var (purgedWrongName, purgedRealName) = NewSpellings();
        var purgedAt = DateTimeOffset.UtcNow.AddHours(-1);
        var purgedReal = await kit.RowAsync(purgedRealName, group: group, shape: r => r.PurgedAt = purgedAt);
        var purgedWrong = await kit.RowAsync(purgedWrongName, shape: r => (r.MergedIntoId, r.PurgedAt) = (purgedReal.Id, purgedAt));
        var purgedAlias = await kit.AliasAsync(purgedWrong, purgedReal.Id);
        var liveWrongName = NewSpellings().Wrong;
        var liveAlias = await kit.AliasAsync(
            await kit.RowAsync(liveWrongName, shape: r => r.MergedIntoId = live.Id), live.Id);

        var (raw, card) = await CardRawAsync(kit, live.Id);

        var fix = card.GetProperty("usernameFix");
        var rows = fix.GetProperty("aliases").EnumerateArray().ToDictionary(a => a.GetProperty("aliasId").GetGuid());
        rows.Keys.Should().BeEquivalentTo(new[] { purgedAlias.Id, liveAlias.Id }, "silinmiş hedefli takma ad da öbürü de gelir");
        var gone = rows[purgedAlias.Id];
        gone.GetProperty("targetCustomerId").GetString().Should().Be(Hex(purgedReal));
        gone.GetProperty("targetHandle").GetString().Should().Be(CustomerIdentity.PurgedText);
        gone.GetProperty("handle").GetString().Should().Be(CustomerIdentity.PurgedText, "silinmiş kişinin eski yazımı da gösterilmez");
        (rows[liveAlias.Id].GetProperty("handle").GetString(), rows[liveAlias.Id].GetProperty("targetHandle").GetString())
            .Should().Be((liveWrongName, live.Username));
        raw.Should().NotContain(purgedRealName, "silinmiş üyenin kullanıcı adı karta taşınmaz")
            .And.NotContain(purgedWrongName, "silinmiş kişinin eski yazımı karta taşınmaz");
        Strings(fix.GetProperty("wrongCandidateIds")).Should().Equal(new[] { Hex(live) }, "silinmiş üye aday değildir");

        using (var removed = await kit.Sales.Client.DeleteAsync(AliasPath(live.Id, purgedAlias.Id)))
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent, await removed.Content.ReadAsStringAsync());
        (await kit.Sales.ReadDbAsync(db => db.CustomerUsernameAliases.AsNoTracking()
                .SingleAsync(a => a.Id == purgedAlias.Id)))
            .RemovedAt.Should().NotBeNull("silinmiş hedefin takma adı da Kaldır'ılır: hedef kişinin (silinmiş) üyesidir");
        (await CardAsync(kit, live.Id)).GetProperty("usernameFix").GetProperty("aliases").EnumerateArray()
            .Select(a => a.GetProperty("aliasId").GetGuid()).Should().Equal(new[] { liveAlias.Id },
                "kaldırılan takma ad kartta görünmez, öbürü kalır");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string AliasPath(Guid customerId, Guid aliasId) =>
        $"/api/panel/customers/{customerId:N}/username-aliases/{aliasId}";

    /// <summary>Ön koşul: kapalı fabrikada anahtar gerçekten kapalı (varsayılan yapılandırma).</summary>
    private void ExpectDisabled() =>
        _off.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("ön koşul: varsayılan yapılandırmada anahtar kapalı");

    /// <summary>Takma adın çakışma işareti, form alınışının yazdığı gibi: an ve üretilmiş bir gönderim Id'si.</summary>
    private static Task SetConflictAsync(UsernameFixTestKit kit, CustomerUsernameAlias alias, DateTimeOffset seenAt) =>
        kit.Sales.WithDbAsync(async db =>
        {
            var row = await db.CustomerUsernameAliases.SingleAsync(a => a.Id == alias.Id);
            (row.ConflictSeenAt, row.ConflictSubmissionId) = (seenAt, Guid.NewGuid());
        });

    /// <summary>T → R düzeltmesi, panelin akışıyla (önizlemenin sürüm belirteçleri, sonra gönderim); yazılan takma adın Id'si.</summary>
    private static async Task<Guid> FixAsync(
        UsernameFixTestKit kit, WpfCustomerProjection wrong, WpfCustomerProjection real)
    {
        using var resp = await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real));
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return Parse(raw).GetProperty("aliasId").GetGuid();
    }

    private static async Task<JsonElement> CardAsync(UsernameFixTestKit kit, Guid customerId) =>
        (await CardRawAsync(kit, customerId)).Card;

    /// <summary>Kiracının kartı: ham gövde ve ayrıştırılmış hâli.</summary>
    private static async Task<(string Raw, JsonElement Card)> CardRawAsync(UsernameFixTestKit kit, Guid customerId)
    {
        using var resp = await kit.Sales.Client.GetAsync($"/api/panel/customers/{customerId:N}");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return (raw, Parse(raw));
    }

    private static JsonElement Parse(string raw) => JsonSerializer.Deserialize<JsonElement>(raw, Web);

    private static IEnumerable<string> FieldsOf(JsonElement element) => element.EnumerateObject().Select(p => p.Name);

    private static IEnumerable<string?> Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString());
}
