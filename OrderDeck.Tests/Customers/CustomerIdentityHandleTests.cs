using FluentAssertions;
using OrderDeck.Core.Customers;
using Xunit;

namespace OrderDeck.Tests.Customers;

/// <summary>
/// YouTube handle gösterimi — ortak sözleşme 2026-12-19. Kanal kimliği saklanır (kimlik), insana handle
/// gösterilir. Sunucudaki <c>CustomerHandle</c> ile aynı dört basamak; biri değişirse öbürü de değişmeli.
/// </summary>
public sealed class CustomerIdentityHandleTests
{
    /// <summary>Kalıba uyan kanal kimliği: "UC" + 22 karakter; son karakterleri verilebilir.</summary>
    private static string ChannelId(string tail = "a1B2") => "UC" + new string('x', 22 - tail.Length) + tail;

    // ── IsYouTubeChannelId ──────────────────────────────────────────────

    [Theory]
    [InlineData("youtube")]
    [InlineData("YouTube")]
    [InlineData("  YOUTUBE ")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Kaliba_uyan_ad_youtube_ya_da_bilinmeyen_platformda_kanal_kimligidir(string? platform)
        => CustomerIdentity.IsYouTubeChannelId(platform, ChannelId()).Should().BeTrue();

    [Theory]
    [InlineData("instagram")]
    [InlineData("tiktok")]
    [InlineData("facebook")]
    [InlineData("form")]
    public void Baska_platformun_kaliba_uyan_adi_kanal_kimligi_degildir(string platform)
        => CustomerIdentity.IsYouTubeChannelId(platform, ChannelId()).Should().BeFalse();

    [Fact]
    public void Alt_cizgi_ve_tire_kalibin_parcasidir()
        => CustomerIdentity.IsYouTubeChannelId("youtube", ChannelId("_-zZ")).Should().BeTrue();

    public static TheoryData<string?> KalibaUymayanlar()
    {
        var id = ChannelId();
        return new TheoryData<string?>
        {
            null,
            "",
            "   ",
            "UC",
            id[..23],                       // bir karakter eksik
            id + "x",                       // bir karakter fazla
            "uc" + id[2..],                 // önek küçük harf
            "Uc" + id[2..],
            "XC" + id[2..],
            " " + id[..23],                 // 24 karakter ama başında boşluk: kırpılmaz
            id[..23] + " ",
            id[..23] + "!",                 // kalıp dışı karakter
            id[..23] + "ş",                 // ASCII dışı harf
            "@" + id[..23],                 // handle gibi yazılmış
        };
    }

    [Theory]
    [MemberData(nameof(KalibaUymayanlar))]
    public void Kaliba_yakin_ama_uymayan_ad_kanal_kimligi_degildir(string? username)
        => CustomerIdentity.IsYouTubeChannelId("youtube", username).Should().BeFalse();

    // ── HandleOf: dört basamak ──────────────────────────────────────────

    [Theory]
    [InlineData("instagram", "ornek.hesap", "Örnek Müşteri", "ornek.hesap")]
    [InlineData("tiktok", "@eski.yazim", null, "@eski.yazim")]          // "@" korunur, silinmez
    [InlineData("youtube", "ornekkanal", "Örnek Müşteri", "ornekkanal")] // form satırı: kullanıcı adı zaten handle
    [InlineData("youtube", "ornekkanal", null, "ornekkanal")]            // "@" eklenmez
    public void Basamak_1_kanal_kimligi_olmayan_kullanici_adi_aynen_doner(
        string platform, string username, string? displayName, string expected)
        => CustomerIdentity.HandleOf(platform, username, displayName, fullName: "Başka Ad").Should().Be(expected);

    [Fact]
    public void Basamak_1_baska_platformun_kaliba_uyan_adi_aynen_doner()
    {
        var id = ChannelId();
        CustomerIdentity.HandleOf("instagram", id, "Örnek Müşteri").Should().Be(id);
    }

    [Theory]
    [InlineData("@ornekkanal")]
    [InlineData("ornekkanal")]     // "@" eklenmez
    [InlineData(" @bosluklu ")]    // aynen: kırpılmaz
    public void Basamak_2_kanal_kimliginde_gorunen_ad_aynen_doner(string displayName)
        => CustomerIdentity.HandleOf("youtube", ChannelId(), displayName, fullName: "Örnek Müşteri")
            .Should().Be(displayName);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Basamak_3_gorunen_ad_bossa_Ad_Soyad_doner(string? displayName)
        => CustomerIdentity.HandleOf("YouTube", ChannelId(), displayName, fullName: "Örnek Müşteri")
            .Should().Be("Örnek Müşteri");

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("  ", "  ")]
    public void Basamak_4_hicbiri_yoksa_kimligin_son_dort_karakteriyle_yer_tutucu_doner(
        string? displayName, string? fullName)
    {
        var id = ChannelId("Zq_7");

        var handle = CustomerIdentity.HandleOf("youtube", id, displayName, fullName);

        handle.Should().Be("YouTube …Zq_7");
        handle.Should().NotContain(id, "kanal kimliğinin tamamı hiçbir zaman ana metin olmaz");
    }

    [Fact]
    public void Platform_bilinmiyorken_de_kaliba_uyan_ad_kanal_kimligi_sayilir()
        => CustomerIdentity.HandleOf(null, ChannelId("k9Lm"), displayName: null).Should().Be("YouTube …k9Lm");

    [Fact]
    public void Kullanici_adi_yoksa_bos_metin_doner_kural_cagrilmaz()
        => CustomerIdentity.HandleOf("youtube", null, "@ornekkanal", "Örnek Müşteri").Should().BeEmpty();

    // ── NameOf: liste/başlık adı ────────────────────────────────────────

    [Theory]
    [InlineData("instagram", "ornek.hesap", "Örnek Müşteri", "Örnek Müşteri")]
    [InlineData("instagram", "ornek.hesap", null, "ornek.hesap")]
    [InlineData("instagram", "ornek.hesap", "", "ornek.hesap")]      // boş dize de boştur ("??" bunu kaçırırdı)
    [InlineData("instagram", "ornek.hesap", "   ", "ornek.hesap")]
    [InlineData("youtube", "ornekkanal", "Örnek Müşteri", "Örnek Müşteri")]
    public void NameOf_gorunen_ad_bos_degilse_onu_yoksa_kullanici_adini_verir(
        string platform, string username, string? displayName, string expected)
        => CustomerIdentity.NameOf(platform, username, displayName).Should().Be(expected);

    [Fact]
    public void NameOf_kanal_kimliginde_handle_gorunur_kimlik_gorunmez()
    {
        var id = ChannelId();

        CustomerIdentity.NameOf("youtube", id, "@ornekkanal").Should().Be("@ornekkanal");
        CustomerIdentity.NameOf("youtube", id, "", "Örnek Müşteri").Should().Be("Örnek Müşteri");
        CustomerIdentity.NameOf("youtube", id, null).Should().Be("YouTube …a1B2");
        CustomerIdentity.NameOf("youtube", id, "  ", "  ").Should().NotContain(id);
    }

    // ── Ek: kanal kimliği biçimindeki görünen ad boş sayılır ────────────

    [Fact]
    public void Kanal_kimligi_bicimindeki_gorunen_ad_bos_sayilir_sonraki_basamaga_dusulur()
    {
        var id = ChannelId("Zq_7");
        var other = ChannelId("k9Lm");

        // Görünen ad kimliğin kendisi, başka bir kanal kimliği ya da kenarında boşluk olan bir kimlik: hiçbiri basılmaz.
        foreach (var shown in new[] { id, other, " " + id + " " })
        {
            CustomerIdentity.HandleOf("youtube", id, shown, "Örnek Müşteri").Should().Be("Örnek Müşteri");
            CustomerIdentity.HandleOf("youtube", id, shown).Should().Be("YouTube …Zq_7");
            CustomerIdentity.NameOf("youtube", id, shown, "Örnek Müşteri").Should().Be("Örnek Müşteri");
            CustomerIdentity.NameOf(null, id, shown).Should().Be("YouTube …Zq_7");
        }
    }

    [Fact]
    public void Ek_2_kimlik_bicimindeki_Ad_Soyad_da_bos_sayilir_yer_tutucuya_dusulur()
    {
        var id = ChannelId("Zq_7");
        var other = ChannelId("k9Lm");

        // Ad Soyad alanına kimliğin kendisi, başka bir kimlik ya da kenarı boşluklu bir kimlik yazılmış.
        foreach (var fullName in new[] { id, other, "  " + other + " " })
        {
            CustomerIdentity.HandleOf("youtube", id, displayName: null, fullName).Should().Be("YouTube …Zq_7");
            CustomerIdentity.NameOf("youtube", id, displayName: "  ", fullName).Should().Be("YouTube …Zq_7");
            // Görünen ad da Ad Soyad da kimlik biçiminde: ikisi de basılmaz.
            CustomerIdentity.NameOf(null, id, displayName: id, fullName).Should().Be("YouTube …Zq_7");
        }

        // Olağan Ad Soyad eskisi gibi üçüncü basamaktır.
        CustomerIdentity.HandleOf("youtube", id, displayName: null, "Örnek Müşteri").Should().Be("Örnek Müşteri");
    }

    [Fact]
    public void Kanal_kimligi_olmayan_youtube_satirinda_da_kimlik_bicimindeki_gorunen_ad_basilmaz()
    {
        // Formdan açılan satır: kullanıcı adı handle; görünen ad bir kanal kimliğiyse düşüş kullanıcı adıdır.
        var shown = ChannelId();

        CustomerIdentity.NameOf("youtube", "ornekkanal", shown).Should().Be("ornekkanal");
        CustomerIdentity.HasShownName("youtube", shown).Should().BeFalse();
    }

    [Fact]
    public void Baska_platformun_kimlik_bicimli_gorunen_adi_eskisi_gibi_basilir()
    {
        // Kural yalnız YouTube'un kanal kimliğini gizler: başka platformda "UC…" bir takma ad olabilir.
        var shown = ChannelId();

        CustomerIdentity.NameOf("instagram", "ornek.hesap", shown).Should().Be(shown);
        CustomerIdentity.HasShownName("instagram", shown).Should().BeTrue();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("@ornekkanal", true)]
    [InlineData("Örnek Müşteri", true)]
    public void HasShownName_bos_olmayan_olagan_adi_kabul_eder(string? displayName, bool expected)
        => CustomerIdentity.HasShownName("youtube", displayName).Should().Be(expected);

    // ── Öbür platformlar değişmez ───────────────────────────────────────

    [Theory]
    [InlineData("instagram", "ornek.hesap", "Görünen Ad", "Başka Ad")]
    [InlineData("tiktok", "@eski.yazim", null, "Başka Ad")]
    [InlineData("facebook", " bosluklu ", "", null)]
    [InlineData("youtube", "ornekkanal", "Örnek Müşteri", "Başka Ad")]   // kanal kimliğiyle kayıtlı olmayan YouTube
    public void Kanal_kimligi_olmayan_satirda_HandleOf_kullanici_adini_NameOf_eski_sirayi_aynen_verir(
        string platform, string username, string? displayName, string? fullName)
    {
        // Bu işten önceki iki kalıp: "ham kullanıcı adı" ve "görünen ad boşsa kullanıcı adı".
        var oldName = string.IsNullOrWhiteSpace(displayName) ? username : displayName;

        CustomerIdentity.HandleOf(platform, username, displayName, fullName).Should().Be(username);
        CustomerIdentity.NameOf(platform, username, displayName, fullName).Should().Be(oldName);
    }
}
