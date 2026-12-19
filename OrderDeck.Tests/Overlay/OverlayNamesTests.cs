using System.Text.Json;
using FluentAssertions;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Sales;
using OrderDeck.Overlay;
using Xunit;

namespace OrderDeck.Tests.Overlay;

/// <summary>
/// Yayın overlay'ine giden adlar (ortak sözleşme 2026-12-19): overlay'in JavaScript'i <c>displayName || username</c>
/// yazar, yani görünen ad boş giderse YouTube'da kanal kimliği YAYINDA görünür. Ad çözülmüş gider; handle
/// bilinmiyorsa yer tutucu. Kişinin Ad Soyad'ı izleyiciye gösterilmez.
/// </summary>
public sealed class OverlayNamesTests
{
    private static string ChannelId(string tail = "Zq_7") => "UC" + new string('x', 22 - tail.Length) + tail;

    private static ChatMessage Chat(string platform, string username, string? displayName) =>
        new(Guid.NewGuid().ToString("N"), platform, null, username, displayName, null, "A12", 1000, Array.Empty<string>());

    [Fact]
    public void Sohbet_mesaji_handle_ile_gider_kimlik_alani_degismez()
    {
        var id = ChannelId();

        var evt = OverlayNames.ForViewers(Chat("youtube", id, "@ornekkanal"));

        evt.DisplayName.Should().Be("@ornekkanal");
        evt.Username.Should().Be(id, "animasyonlar ve eşleştirme kimliği kullanır; ekrana basılmaz");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]      // YouTube adı gelmeyen mesajda boş dize verir; JS bunu kullanıcı adına düşürürdü
    [InlineData("  ")]
    public void Adi_gelmeyen_youtube_mesaji_yer_tutucuyla_gider_kanal_kimligiyle_degil(string? displayName)
    {
        var id = ChannelId();

        var evt = OverlayNames.ForViewers(Chat("youtube", id, displayName));

        evt.DisplayName.Should().Be("YouTube …Zq_7");
        JsonSerializer.Serialize(evt, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Should().Contain("\"displayName\":\"YouTube");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Adi_gelmeyen_obur_platform_mesaji_kullanici_adiyla_gider(string? displayName)
        => OverlayNames.ForViewers(Chat("tiktok", "ornek.hesap", displayName)).DisplayName.Should().Be("ornek.hesap");

    [Fact]
    public void Cekilis_katilimcisi_ve_kazananlari_cozulmus_adla_gider()
    {
        var known = ChannelId("k9Lm");
        var bare = ChannelId("Zq_7");
        var winners = new[]
        {
            new GiveawayWinnerDto(known, "@ornekkanal", null, "youtube"),
            new GiveawayWinnerDto(bare, null, null, "youtube"),
            new GiveawayWinnerDto("ornek.hesap", null, null, "instagram"),
        };

        var participant = OverlayNames.ForViewers(new GiveawayParticipantEvent("g1", bare, "", null, "youtube", 3));
        var drawn = OverlayNames.ForViewers(new GiveawayWinnersDrawnEvent("g1", winners, winners, 3));

        participant.DisplayName.Should().Be("YouTube …Zq_7");
        participant.Username.Should().Be(bare);
        drawn.Winners.Select(w => w.DisplayName).Should().Equal("@ornekkanal", "YouTube …Zq_7", "ornek.hesap");
        drawn.AnimationPool.Select(w => w.DisplayName).Should().Equal("@ornekkanal", "YouTube …Zq_7", "ornek.hesap");
        drawn.Winners.Select(w => w.Username).Should().Equal(known, bare, "ornek.hesap");
        drawn.ParticipantCount.Should().Be(3);
    }

    [Fact]
    public void Yalniz_sayi_tasiyan_katilimci_olayi_degismez()
    {
        // Geç bağlanan istemciye giden sayaç olayı: kullanıcı adı boş, ad yok.
        var count = new GiveawayParticipantEvent("g1", "", null, null, "", 7);

        OverlayNames.ForViewers(count).Should().Be(count);
    }
}
