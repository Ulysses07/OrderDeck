using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin grup kuralı (spec 2026-12-22 §8; plan Görev 6), <see cref="UsernameFixGroupRule.WriteAsync"/> doğrudan:
/// özne uygulama ucundaki gibi kilitli okumanın biçiminde (<c>hold: true</c>, izlenerek) okunur, kural yazar, test kaydeder ve
/// satırları yeniden okur. Kuralın anı testin verdiği sabittir: taze damga bu andır, saati ileri bir bilgisayarın damgası onu
/// geçmişse onun 1 ms sonrası. T yalnız kurala girer, kopyaya dönüşü uygulama ucunundur (Görev 7). Masaüstünün yönlendirmede
/// yerel T'yi R'ye birim kuralıyla katması (<c>RekeyCore</c>) sunucunun aynı kuralıyla (<see cref="CustomerFieldMerge.Apply"/>)
/// taklit edilir. InMemory.
/// </summary>
public sealed class UsernameFixGroupRuleTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public UsernameFixGroupRuleTests(ApiFactory factory) => _factory = factory;

    /// <summary>
    /// 1. durum, Review Focus 2: R'nin kendi grubu var, T'nin numarası formun yedek değeri (<c>formId</c>) ya da sonradan yapılmış
    /// "Ayır"ın damgalı boşu. R'nin numarası kalır ama damgası her durumda T'ninkinden yeni olur, saati ileri bilgisayarınkinden
    /// de: bilgisayar yönlendirmede yerel T'yi R'ye katınca T'nin numarası R'yi grubundan çıkarmaz.
    /// </summary>
    [Theory]
    [InlineData("eski", "formId")]
    [InlineData("eski", "null")]
    [InlineData("yeni", "formId")]
    [InlineData("yeni", "null")]
    [InlineData("gelecek", "formId")]
    [InlineData("gelecek", "null")]
    public async Task Durum1_R_nin_grubu_kalir_damgasi_T_ninkinden_yeni_olur(string stamp, string group)
    {
        var kit = await CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var wrongStamp = stamp switch
        {
            "eski" => now.AddDays(-2),
            "yeni" => now.AddHours(-1),
            "gelecek" => now.AddDays(2),
            _ => throw new ArgumentOutOfRangeException(nameof(stamp), stamp, "bilinmeyen damga"),
        };
        var (wrongName, realName) = NewSpellings();
        var realGroup = NewGroup();
        var real = await kit.RowAsync(realName, group: realGroup, shape: r => r.GroupIdChangedAt = now.AddDays(-1));
        var wrong = await kit.RowAsync(wrongName, NewPhone(), group == "formId" ? NewGroup() : null,
            shape: r => r.GroupIdChangedAt = wrongStamp);

        await ApplyGroupRuleAsync(kit, wrong, real, now);

        var after = await ReloadAsync(kit, real);
        after.GroupId.Should().Be(realGroup);
        after.GroupIdChangedAt.Should().Be(stamp == "gelecek" ? wrongStamp.AddMilliseconds(1) : now)
            .And.BeAfter(wrongStamp);
        CustomerFieldMerge.Apply(after, CustomerSyncFields.From(await ReloadAsync(kit, wrong)));
        after.GroupId.Should().Be(realGroup, "yönlendirmede T'nin numarası R'yi grubundan çıkarmaz");
    }

    /// <summary>1. durum: T'nin grubu hedef değilse T'nin grubundaki öbür canlı üyeler hedefe taşınır, damgasıyla; T'nin
    /// numarasına kural dokunmaz (T kopya olur).</summary>
    [Fact]
    public async Task Durum1_de_T_nin_oteki_uyeleri_hedefe_tasinir()
    {
        var kit = await CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var older = now.AddDays(-2);
        var (wrongName, realName) = NewSpellings();
        var (realGroup, wrongGroup) = (NewGroup(), NewGroup());
        var real = await kit.RowAsync(realName, group: realGroup, shape: r => r.GroupIdChangedAt = older);
        var wrong = await kit.RowAsync(wrongName, NewPhone(), wrongGroup, shape: r => r.GroupIdChangedAt = older);
        var other = await kit.RowAsync(group: wrongGroup, platform: "youtube", shape: r => r.GroupIdChangedAt = older);

        await ApplyGroupRuleAsync(kit, wrong, real, now);

        var moved = await ReloadAsync(kit, other);
        moved.GroupId.Should().Be(realGroup);
        moved.GroupIdChangedAt.Should().Be(now);
        var after = await ReloadAsync(kit, real);
        after.GroupId.Should().Be(realGroup);
        after.GroupIdChangedAt.Should().Be(now);
        (await ReloadAsync(kit, wrong)).GroupId.Should().Be(wrongGroup);
    }

    /// <summary>Tek istisna: R ile T zaten aynı grupta. T'nin numarası R'ninkiyle aynıdır, yönlendirme R'yi gruptan çıkaramaz:
    /// R'nin numarası ve damgası değişmez, grubun öbür üyesine de dokunulmaz.</summary>
    [Fact]
    public async Task R_ve_T_ayni_gruptaysa_R_nin_grubu_ve_damgasi_degismez()
    {
        var kit = await CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var (older, newer) = (now.AddDays(-2), now.AddHours(-1));
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var real = await kit.RowAsync(realName, group: group, shape: r => r.GroupIdChangedAt = older);
        var wrong = await kit.RowAsync(wrongName, NewPhone(), group, shape: r => r.GroupIdChangedAt = newer);
        var other = await kit.RowAsync(group: group, platform: "youtube", shape: r => r.GroupIdChangedAt = older);

        await ApplyGroupRuleAsync(kit, wrong, real, now);

        var after = await ReloadAsync(kit, real);
        after.GroupId.Should().Be(group);
        after.GroupIdChangedAt.Should().Be(older);
        var member = await ReloadAsync(kit, other);
        member.GroupId.Should().Be(group);
        member.GroupIdChangedAt.Should().Be(older);
    }

    /// <summary>2. durum: R grupsuz (damgalı boşu "Ayır"dan), T'nin grubunda T dışında canlı bir üye var: R T'nin grubuna girer,
    /// damgası iki damgadan yenidir. Grubun öbür üyesi yerinde kalır.</summary>
    [Fact]
    public async Task Durum2_R_T_nin_grubuna_girer()
    {
        var kit = await CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var (older, newer) = (now.AddDays(-2), now.AddHours(-1));
        var (wrongName, realName) = NewSpellings();
        var wrongGroup = NewGroup();
        var real = await kit.RowAsync(realName, shape: r => r.GroupIdChangedAt = older);
        var wrong = await kit.RowAsync(wrongName, NewPhone(), wrongGroup, shape: r => r.GroupIdChangedAt = newer);
        var other = await kit.RowAsync(group: wrongGroup, platform: "youtube", shape: r => r.GroupIdChangedAt = older);

        await ApplyGroupRuleAsync(kit, wrong, real, now);

        var after = await ReloadAsync(kit, real);
        after.GroupId.Should().Be(wrongGroup);
        after.GroupIdChangedAt.Should().Be(now);
        var member = await ReloadAsync(kit, other);
        member.GroupId.Should().Be(wrongGroup);
        member.GroupIdChangedAt.Should().Be(older);
    }

    /// <summary>3. durum: T'nin numarası formun yedek değeri, grupta tek üye. Hedef yok, R grupsuz kalır; ama damgası tazelenir
    /// (değer null): yoksa T'nin damgalı numarası yönlendirmede R'yi T'nin grubuna geri gönderirdi.</summary>
    [Fact]
    public async Task Durum3_grup_yok_ama_damga_taze()
    {
        var kit = await CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName);
        var wrong = await kit.RowAsync(wrongName, NewPhone(), NewGroup(), shape: r => r.GroupIdChangedAt = now.AddHours(-1));

        await ApplyGroupRuleAsync(kit, wrong, real, now);

        var after = await ReloadAsync(kit, real);
        after.GroupId.Should().BeNull();
        after.GroupIdChangedAt.Should().Be(now).And.BeAfter(wrong.GroupIdChangedAt!.Value);
        CustomerFieldMerge.Apply(after, CustomerSyncFields.From(await ReloadAsync(kit, wrong)));
        after.GroupId.Should().BeNull("yönlendirmede T'nin numarası R'yi T'nin grubuna geri göndermez");
    }

    /// <summary>
    /// Silinmiş üye ve kopya hedef doğurmaz ve taşınmaz (spec §8 "canlı asıl üye"): T'nin grubunda yalnız onlar varsa hedef yoktur,
    /// R grupsuz kalır; 1. durumda T'nin grubundaki canlı üye taşınır, silinmiş üye numarasında kalır.
    /// </summary>
    [Fact]
    public async Task Silinmis_uye_hedef_olusturmaz_ve_tasinmaz()
    {
        var kit = await CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var older = now.AddDays(-2);
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var real = await kit.RowAsync(realName);
        var wrong = await kit.RowAsync(wrongName, NewPhone(), group);
        var purged = await kit.RowAsync(group: group, platform: "tiktok", shape: r =>
        {
            r.MarkPurged(older);
            r.GroupIdChangedAt = older;
        });
        var current = await kit.RowAsync(platform: "youtube");
        var copy = await kit.RowAsync(group: group, platform: "youtube", shape: r =>
        {
            r.MergedIntoId = current.Id;
            r.GroupIdChangedAt = older;
        });

        await ApplyGroupRuleAsync(kit, wrong, real, now);

        (await ReloadAsync(kit, real)).GroupId.Should().BeNull("silinmiş üye ve kopya hedef doğurmaz");
        foreach (var untouched in new[] { purged, copy })
        {
            var row = await ReloadAsync(kit, untouched);
            row.GroupId.Should().Be(group);
            row.GroupIdChangedAt.Should().Be(older);
        }

        var (otherWrongName, otherRealName) = NewSpellings();
        var (realGroup, wrongGroup) = (NewGroup(), NewGroup());
        var otherReal = await kit.RowAsync(otherRealName, group: realGroup);
        var otherWrong = await kit.RowAsync(otherWrongName, NewPhone(), wrongGroup);
        var live = await kit.RowAsync(group: wrongGroup, platform: "youtube");
        var purgedMember = await kit.RowAsync(group: wrongGroup, platform: "tiktok", shape: r =>
        {
            r.MarkPurged(older);
            r.GroupIdChangedAt = older;
        });

        await ApplyGroupRuleAsync(kit, otherWrong, otherReal, now);

        (await ReloadAsync(kit, live)).GroupId.Should().Be(realGroup);
        var stayed = await ReloadAsync(kit, purgedMember);
        stayed.GroupId.Should().Be(wrongGroup, "silinmiş üye taşınmaz");
        stayed.GroupIdChangedAt.Should().Be(older);
    }

    /// <summary>
    /// Kara liste hedefin son üyelerinde yayılır (spec §8): 1. durumda T'nin grubundan taşınan listedeki üyenin sebebi ve tarihi
    /// R'ye ve R'nin grubundaki öbür üyeye geçer, damgasıyla. T yayılımın dışındadır (kopya olur): 2. durumda T hedef grupta
    /// olsa da listeye girmez.
    /// </summary>
    [Fact]
    public async Task Kara_liste_yeni_grup_boyunca_yayilir()
    {
        var kit = await CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var older = now.AddDays(-2);
        void Listed(WpfCustomerProjection r) =>
            (r.IsBlacklisted, r.BlacklistReason, r.BlacklistedAt, r.BlacklistChangedAt) =
            (true, $"sebep-{Guid.NewGuid():N}", older, older);

        var (wrongName, realName) = NewSpellings();
        var (realGroup, wrongGroup) = (NewGroup(), NewGroup());
        var real = await kit.RowAsync(realName, group: realGroup);
        var member = await kit.RowAsync(group: realGroup, platform: "youtube");
        var wrong = await kit.RowAsync(wrongName, NewPhone(), wrongGroup);
        var listed = await kit.RowAsync(group: wrongGroup, platform: "tiktok", shape: Listed);

        await ApplyGroupRuleAsync(kit, wrong, real, now);

        foreach (var spread in new[] { real, member })
        {
            var row = await ReloadAsync(kit, spread);
            (row.IsBlacklisted, row.BlacklistReason, row.BlacklistedAt)
                .Should().Be((true, listed.BlacklistReason, listed.BlacklistedAt));
            row.BlacklistChangedAt.Should().Be(now);
        }

        var (joinWrongName, joinRealName) = NewSpellings();
        var group = NewGroup();
        var joining = await kit.RowAsync(joinRealName);
        var joinWrong = await kit.RowAsync(joinWrongName, NewPhone(), group);
        var source = await kit.RowAsync(group: group, platform: "youtube", shape: Listed);

        await ApplyGroupRuleAsync(kit, joinWrong, joining, now);

        var joined = await ReloadAsync(kit, joining);
        (joined.GroupId, joined.IsBlacklisted, joined.BlacklistReason).Should().Be((group, true, source.BlacklistReason));
        (await ReloadAsync(kit, joinWrong)).IsBlacklisted.Should().BeFalse("T yayılımın dışındadır");
    }

    /// <summary>
    /// R kopyaysa (<c>real-not-canonical</c>) numarası bayattır ve kuralda sayılmaz: kopyanın numarası okumalarda etkisizdir.
    /// Sayılsaydı bayat numara hedef olur, T'nin grubundaki X "taşınır" ve X'in açık isteği sahte
    /// <c>person-key-change-open-request</c> doğururdu. Ret kodlarının "aynı grup" istisnası da aynı kuralı kullanır: R'nin bayat
    /// numarası T'ninkiyle aynı olsa da T'nin kendi açık isteği <c>open-payment-request</c> verir.
    /// </summary>
    [Fact]
    public async Task R_kopyaysa_bayat_grubu_yok_sayilir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var current = await kit.RowAsync();
        var staleGroup = NewGroup();
        var real = await kit.RowAsync(realName, group: staleGroup, shape: r => r.MergedIntoId = current.Id);
        var wrongGroup = NewGroup();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), wrongGroup);
        var other = await kit.RowAsync(group: wrongGroup, platform: "youtube");
        await kit.OpenRequestAsync(other);

        var subject = (await kit.ReadAsync(wrong.Id, real.Id)).Should().BeOfType<UsernameFixSubjectResult.Found>()
            .Which.Subject;
        var (target, moving) = UsernameFixGroupRule.TargetOf(subject);
        target.Should().NotBe(staleGroup, "kopyanın numarası hedef olmaz");
        moving.Select(m => m.Id).Should().NotContain(other.Id, "X'in grubu değişmez");
        (await kit.ReasonsAsync(wrong, real)).Should().Equal(new[] { "real-not-canonical" },
            "sahte person-key-change-open-request yok");

        var (sameWrongName, sameRealName) = NewSpellings();
        var group = NewGroup();
        var sameWrong = await kit.RowAsync(sameWrongName, NewPhone(), group);
        var sameReal = await kit.RowAsync(sameRealName, group: group, shape: r => r.MergedIntoId = current.Id);
        await kit.OpenRequestAsync(sameWrong);

        (await kit.ReasonsAsync(sameWrong, sameReal)).Should().Equal(
            new[] { "real-not-canonical", "open-payment-request" }, "kopyanın numarası aynı grup sayılmaz");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string NewGroup() => $"g-{Guid.NewGuid():N}";

    /// <summary>Grup kuralı uygulama ucunun biçiminde: özne kilitli okumanın biçiminde (izlenerek) okunur, kural yazar, kayıt.</summary>
    private async Task ApplyGroupRuleAsync(
        UsernameFixTestKit kit, WpfCustomerProjection wrong, WpfCustomerProjection real, DateTimeOffset now)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var read = await scope.ServiceProvider.GetRequiredService<UsernameFixSubjectReader>()
            .ReadAsync(kit.TenantId, wrong.Id, real.Id, hold: true, CancellationToken.None);
        var subject = read.Should().BeOfType<UsernameFixSubjectResult.Found>().Which.Subject;
        await UsernameFixGroupRule.WriteAsync(db, subject, now, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    /// <summary>Satırın kaydedilmiş hâli, izlenmeden (kopyalar dahil).</summary>
    private static Task<WpfCustomerProjection> ReloadAsync(UsernameFixTestKit kit, WpfCustomerProjection row) =>
        kit.Sales.ReadDbAsync(db =>
            db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == row.Id));
}
