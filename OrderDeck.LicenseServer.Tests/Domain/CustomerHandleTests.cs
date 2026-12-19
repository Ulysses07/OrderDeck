using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Domain;

/// <summary>
/// Müşterinin gösterilen tanıtıcısı (<see cref="CustomerHandle"/>; ortak sözleşme 2026-12-19): YouTube kanal kimliği saklanır,
/// insana handle gösterilir. Kuralın dört basamağı, kanal kimliği kalıbı (<c>^UC[A-Za-z0-9_-]{22}$</c> + platform) ve <c>@</c>
/// davranışı. Kanal kimlikleri ve adlar üretilir.
/// </summary>
public sealed class CustomerHandleTests
{
    private const string YouTube = "youtube";

    private static string Letters(int length) =>
        string.Concat(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))));

    /// <summary><c>UC</c> + 22 karakter; kalıbın bütün sınıflarından (büyük, küçük, rakam, <c>_</c>, <c>-</c>).</summary>
    private static string NewChannelId() => "UC" + $"{Guid.NewGuid():N}"[..18] + "Zq_-";

    [Fact]
    public void Uretilen_kanal_kimligi_kaliba_uyar()
    {
        var channelId = NewChannelId();

        channelId.Should().HaveLength(CustomerHandle.ChannelIdLength).And.MatchRegex("^UC[A-Za-z0-9_-]{22}$");
        CustomerHandle.IsYouTubeChannelId(YouTube, channelId).Should().BeTrue();
    }

    /// <summary>Platform kırpılır ve harf duyarsızdır; bilinmeyen platformda (null, boş, yalnız boşluk) kalıp yeter.</summary>
    [Theory]
    [InlineData("youtube")]
    [InlineData("YouTube")]
    [InlineData("YOUTUBE")]
    [InlineData("  youtube ")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Kanal_kimligi_platform_youtube_ya_da_bilinmiyorken_taninir(string? platform)
    {
        var channelId = NewChannelId();
        var displayName = $"@{Letters(10)}";

        CustomerHandle.IsYouTubeChannelId(platform, channelId).Should().BeTrue();
        CustomerHandle.For(platform, channelId, displayName).Should().Be(displayName);
    }

    /// <summary>Başka platformun <c>UC…</c> biçimli kullanıcı adı kanal kimliği değildir: kullanıcı adı aynen döner.</summary>
    [Theory]
    [InlineData("instagram")]
    [InlineData("tiktok")]
    [InlineData("facebook")]
    [InlineData("youtubee")]
    public void Baska_platformda_kaliba_uyan_kullanici_adi_aynen_doner(string platform)
    {
        var username = NewChannelId();

        CustomerHandle.IsYouTubeChannelId(platform, username).Should().BeFalse();
        CustomerHandle.For(platform, username, $"@{Letters(10)}", $"Alici {Letters(8)}").Should().Be(username);
    }

    /// <summary>Basamak 1: kanal kimliği olmayan kullanıcı adı aynen. Öbür platformlar ve kanal kimliğiyle kayıtlı olmayan YouTube
    /// satırı (kullanıcı adı zaten handle, görünen ad Ad Soyad olabilir): görünen ad ve Ad Soyad dolu olsa da okunmaz.</summary>
    [Theory]
    [InlineData("instagram")]
    [InlineData("youtube")]
    [InlineData(null)]
    public void Kanal_kimligi_olmayan_kullanici_adi_aynen_doner(string? platform)
    {
        foreach (var username in new[] { $"alici_{Letters(10)}", $"@{Letters(12)}", $"{Letters(6)}.{Letters(4)}" })
            CustomerHandle.For(platform, username, $"Gorunen {Letters(8)}", $"Alici {Letters(8)}").Should().Be(username);
    }

    /// <summary>Kalıba yakın ama uymayan değerler kanal kimliği değildir: 23 ve 25 karakter, küçük harf <c>uc</c>, kalıp dışı
    /// karakter, kenar boşluğu ve satır sonu (kullanıcı adı kırpılmaz).</summary>
    [Fact]
    public void Kaliba_yakin_ama_uymayan_kullanici_adi_kanal_kimligi_degildir()
    {
        var channelId = NewChannelId();
        var nearMisses = new[]
        {
            channelId[..^1],
            channelId + "a",
            "uc" + channelId[2..],
            "Uc" + channelId[2..],
            "uC" + channelId[2..],
            "XC" + channelId[2..],
            channelId[..^1] + ".",
            channelId[..^1] + " ",
            channelId[..^1] + "ş",
            channelId[..10] + "@" + channelId[11..],
            " " + channelId,
            channelId + " ",
            channelId + "\n",
            "@" + channelId,
            "",
        };

        foreach (var username in nearMisses)
        {
            CustomerHandle.IsYouTubeChannelId(YouTube, username).Should().BeFalse("'{0}' kalıba uymaz", username);
            CustomerHandle.For(YouTube, username, $"@{Letters(10)}").Should().Be(username, "kanal kimliği olmayan ad aynen döner");
        }
        CustomerHandle.IsYouTubeChannelId(YouTube, null).Should().BeFalse("kullanıcı adı yok");
    }

    /// <summary>Basamak 2: kanal kimliğinde görünen ad aynen. Başındaki <c>@</c> korunur, yoksa eklenmez; Ad Soyad dolu olsa da
    /// görünen ad kazanır.</summary>
    [Fact]
    public void Kanal_kimliginde_gorunen_ad_aynen_doner_at_isareti_eklenmez_silinmez()
    {
        var channelId = NewChannelId();
        var withAt = $"@{Letters(10)}";
        var withoutAt = $"Gorunen {Letters(8)}";
        var fullName = $"Alici {Letters(8)}";

        CustomerHandle.For(YouTube, channelId, withAt, fullName).Should().Be(withAt, "@ korunur");
        CustomerHandle.For(YouTube, channelId, withoutAt, fullName).Should().Be(withoutAt, "@ eklenmez");
        CustomerHandle.For(YouTube, channelId, withAt).Should().Be(withAt, "Ad Soyad verilmese de");
    }

    /// <summary>Basamak 3: görünen ad boşsa (null, boş, yalnız boşluk) ve Ad Soyad biliniyorsa Ad Soyad.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void Kanal_kimliginde_gorunen_ad_bossa_ad_soyad_doner(string? displayName)
    {
        var channelId = NewChannelId();
        var fullName = $"Alici {Letters(8)}";

        CustomerHandle.For(YouTube, channelId, displayName, fullName).Should().Be(fullName);
    }

    /// <summary>Basamak 4: görünen ad da Ad Soyad da yoksa <c>YouTube …XXXX</c> (kimliğin son dört karakteri); kanal kimliğinin
    /// tamamı hiçbir zaman basılmaz.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("  ", " ")]
    public void Kanal_kimliginde_hicbir_ad_yoksa_son_dort_karakterli_etiket_doner(string? displayName, string? fullName)
    {
        var channelId = NewChannelId();

        var handle = CustomerHandle.For(YouTube, channelId, displayName, fullName);

        handle.Should().Be($"YouTube …{channelId[^4..]}");
        handle.Should().NotContain(channelId, "kanal kimliğinin tamamı ana metin olarak basılmaz");
        CustomerHandle.For(YouTube, channelId, displayName).Should().Be(handle, "Ad Soyad verilmeyince de aynı etiket");
    }

    /// <summary>Sözleşmenin eki: görünen adın kendisi kanal kimliği kalıbındaysa BOŞ sayılır ve sonraki basamağa düşülür (Ad
    /// Soyad, o da yoksa <c>YouTube …XXXX</c>); kimlik bu yoldan da basılmaz. Görünen ad kullanıcı adının aynısı da olabilir,
    /// başka bir kanal kimliği de; kenar boşluğu fark etmez. Kalıba uymayan (ör. küçük harfle başlayan) görünen ad aynen döner.</summary>
    [Fact]
    public void Kanal_kimliginde_gorunen_ad_da_kimlik_bicimindeyse_bos_sayilir_sonraki_basamaga_dusulur()
    {
        var channelId = NewChannelId();
        var fullName = $"Alici {Letters(8)}";

        foreach (var displayName in new[] { channelId, NewChannelId(), $" {channelId} " })
        {
            CustomerHandle.For(YouTube, channelId, displayName, fullName).Should().Be(fullName, "Ad Soyad varsa o");
            var placeholder = CustomerHandle.For(YouTube, channelId, displayName);
            placeholder.Should().Be($"YouTube …{channelId[^4..]}", "Ad Soyad yoksa yer tutucu");
            placeholder.Should().NotContain(displayName.Trim(), "kimlik görünen ad yolundan da basılmaz");
        }

        var nearMiss = "uc" + channelId[2..];
        CustomerHandle.For(YouTube, channelId, nearMiss, fullName).Should().Be(nearMiss, "kalıba uymayan görünen ad aynen");
    }

    /// <summary>Ek 2: Ad Soyad da kanal kimliği biçimindeyse (kırpılmış hâliyle) boş sayılır ve yer tutucuya düşülür; görünen ad
    /// okunabiliyorsa o kazanır. Kalıba uymayan Ad Soyad aynen döner.</summary>
    [Fact]
    public void Kanal_kimliginde_ad_soyad_da_kimlik_bicimindeyse_bos_sayilir_yer_tutucuya_dusulur()
    {
        var channelId = NewChannelId();
        var handle = $"@{Letters(10)}";
        var placeholder = $"YouTube …{channelId[^4..]}";

        foreach (var fullName in new[] { channelId, NewChannelId(), $" {channelId} ", $"\t{NewChannelId()}  " })
        {
            CustomerHandle.For(YouTube, channelId, null, fullName).Should().Be(placeholder, "görünen ad yok, Ad Soyad kimlik biçiminde");
            CustomerHandle.For(YouTube, channelId, channelId, fullName).Should().Be(placeholder, "ikisi de kimlik biçiminde");
            CustomerHandle.For(YouTube, channelId, handle, fullName).Should().Be(handle, "okunabilen görünen ad kazanır");
        }

        var nearMiss = channelId[..^1];
        CustomerHandle.For(YouTube, channelId, null, nearMiss).Should().Be(nearMiss, "kalıba uymayan Ad Soyad aynen");
    }

    /// <summary>Adın kalıp denetimi tek yerdedir: kırpılmış değere bakar, platforma bakmaz; <see cref="CustomerHandle.ReadableName"/>
    /// boş ve kimlik biçimindeki adı eler, öbürünü aynen verir.</summary>
    [Fact]
    public void Adin_kimlik_bicimi_kirpilmis_degere_bakar_okunabilir_ad_bos_ve_kimlik_bicimini_eler()
    {
        var channelId = NewChannelId();
        var name = $"Gorunen {Letters(8)}";

        foreach (var shaped in new[] { channelId, $" {channelId}", $"{channelId}\t", $"  {channelId}  " })
        {
            CustomerHandle.IsChannelIdShaped(shaped).Should().BeTrue("'{0}' kırpılınca kalıba uyar", shaped);
            CustomerHandle.ReadableName(shaped).Should().BeNull();
        }
        foreach (var plain in new[] { name, $"@{Letters(10)}", channelId[..^1], channelId + "a", "uc" + channelId[2..] })
        {
            CustomerHandle.IsChannelIdShaped(plain).Should().BeFalse("'{0}' kalıba uymaz", plain);
            CustomerHandle.ReadableName(plain).Should().Be(plain);
        }
        foreach (var blank in new[] { null, "", "   " })
        {
            CustomerHandle.IsChannelIdShaped(blank).Should().BeFalse();
            CustomerHandle.ReadableName(blank).Should().BeNull();
        }
    }

    /// <summary>Öbür platformda <c>UC…</c> biçimli görünen ad hiçbir şeyi değiştirmez: kural zaten kullanıcı adını aynen döndürür.</summary>
    [Theory]
    [InlineData("instagram")]
    [InlineData("tiktok")]
    public void Baska_platformda_kimlik_bicimli_gorunen_ad_kullanici_adini_degistirmez(string platform)
    {
        var username = $"alici_{Letters(10)}";

        CustomerHandle.For(platform, username, NewChannelId(), $"Alici {Letters(8)}").Should().Be(username);
    }

    [Fact]
    public void Kullanici_adi_null_ise_kural_cagrilmaz()
    {
        var act = () => CustomerHandle.For(YouTube, null!, $"@{Letters(10)}");

        act.Should().Throw<ArgumentNullException>("silinmiş müşteride kuralı çağıran çağırmaz; bugünkü davranışı o korur");
    }
}
