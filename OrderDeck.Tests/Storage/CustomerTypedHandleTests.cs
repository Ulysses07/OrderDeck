using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Operatörün elle yazdığı tanıtıcının çözümü (<see cref="CustomerRepository.FindByTypedHandle"/>; "Elle gir" ve
/// kara liste "Manuel Ekle"). Operatör ekranda handle'ı görür ve onu yazar; YouTube'un sohbet satırında kimlik
/// kanal kimliğidir. Kimlik araması değişmez: bu yalnız girişin çözümüdür (ortak sözleşme 2026-12-19).
/// </summary>
public sealed class CustomerTypedHandleTests : IDisposable
{
    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _customers;

    public CustomerTypedHandleTests()
    {
        new MigrationRunner(_db).Run();
        _customers = new CustomerRepository(_db);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Kalıba uyan YouTube kanal kimliği: "UC" + 22 karakter (her çağrıda farklı).</summary>
    private static string ChannelId() => "UC" + Guid.NewGuid().ToString("N")[..22];

    private Customer Seed(string platform, string username, string? displayName, long lastSeen = 100)
    {
        var c = new Customer(Guid.NewGuid().ToString("N"), platform, username, displayName, null,
            100, lastSeen, false, null, null, 0, 0m, null, null, null);
        _customers.Insert(c);
        return c;
    }

    [Theory]
    [InlineData("@ornekkanal")]
    [InlineData("ornekkanal")]
    [InlineData("ORNEKKANAL")]
    [InlineData("  @OrnekKanal ")]
    public void YouTube_da_handle_yazilinca_kanal_kimlikli_musteri_bulunur(string typed)
    {
        var chat = Seed("youtube", ChannelId(), "@ornekkanal");
        Seed("youtube", ChannelId(), "@baskakanal");

        var match = _customers.FindByTypedHandle("youtube", typed.Trim());

        match.Ambiguous.Should().BeFalse();
        match.Customer!.Id.Should().Be(chat.Id);
        match.Customer.Username.Should().Be(chat.Username, "kimlik değişmez: bulunan satır kanal kimlikli satırdır");
    }

    [Theory]
    [InlineData("Örnek Kanal", "Örnek Kanal")]      // kanal başlığı, aynı metin yazılmış
    [InlineData("ornekkanal", "ornekkanal")]        // "@"sız görünen ad
    [InlineData("ornekkanal", "@ornekkanal")]
    [InlineData("Örnek Müşteri", "Örnek Müşteri")]  // Ad Soyad
    public void At_isaretsiz_gorunen_ad_handle_degildir_eslesmez(string displayName, string typed)
    {
        // "@"sız görünen ad kanal başlığı ya da Ad Soyad'dır ve tekil değildir: onunla eşleşip yanlış kişinin
        // siparişini ödenmiş saymaktansa eskisi gibi "bulunamadı" denir.
        Seed("youtube", ChannelId(), displayName);

        _customers.FindByTypedHandle("youtube", typed).Should().Be(default(TypedHandleMatch));
    }

    // A'nın görünen adı "ornekkanal" ("@"sız başlık), B'ninki "@ornekkanal" (handle). İkisi de kanal kimlikli.

    [Theory]
    [InlineData("@ornekkanal")]
    [InlineData("@OrnekKanal")]
    public void At_ile_yazilan_ad_handle_i_kasteder_ayni_metinli_baslik_karistirmaz(string typed)
    {
        Seed("youtube", ChannelId(), "ornekkanal");
        var b = Seed("youtube", ChannelId(), " @ornekkanal ");

        var match = _customers.FindByTypedHandle("youtube", typed);

        match.Ambiguous.Should().BeFalse();
        match.Customer!.Id.Should().Be(b.Id);
    }

    [Theory]
    [InlineData("ornekkanal")]
    [InlineData("OrnekKanal")]
    public void At_siz_yazilan_ad_ayni_metinli_baslik_da_varsa_belirsizdir_handle_sessizce_secilmez(string typed)
    {
        // Operatör A'yı ekranda gördüğü gibi ("ornekkanal") yazmış olabilir: B'yi sessizce bulup B'nin
        // siparişlerini bağlamak yerine işlem yapılmaz.
        Seed("youtube", ChannelId(), "ornekkanal");
        Seed("youtube", ChannelId(), "@ornekkanal");

        var match = _customers.FindByTypedHandle("youtube", typed);

        match.Ambiguous.Should().BeTrue();
        match.Customer.Should().BeNull();
    }

    [Fact]
    public void Yalniz_at_siz_baslik_varken_at_siz_yazilan_ad_bulunamaz()
    {
        // "@"sız başlık tek başına aday değildir: belirsizlik değil, eskisi gibi "bulunamadı".
        Seed("youtube", ChannelId(), "ornekkanal");
        Seed("youtube", ChannelId(), "ornekkanal");

        _customers.FindByTypedHandle("youtube", "ornekkanal").Should().Be(default(TypedHandleMatch));
        _customers.FindByTypedHandle("youtube", "@ornekkanal").Should().Be(default(TypedHandleMatch));
    }

    [Fact]
    public void Yalniz_at_li_handle_varken_at_siz_yazilan_ad_da_bulunur()
    {
        var b = Seed("youtube", ChannelId(), "@ornekkanal");
        Seed("youtube", ChannelId(), "@baskakanal");
        Seed("youtube", ChannelId(), "Başka Başlık");

        var match = _customers.FindByTypedHandle("youtube", "ornekkanal");

        match.Ambiguous.Should().BeFalse();
        match.Customer!.Id.Should().Be(b.Id);
    }

    [Fact]
    public void Basliklar_ne_kadar_cok_olursa_olsun_at_li_adaylar_gozden_kacmaz()
    {
        // Sorgunun sınırı "@"lı satırları kesmez: çok sayıda aynı metinli başlık arasında iki handle yine belirsizdir,
        // tek handle "@" ile yazılınca yine bulunur.
        for (var i = 0; i < 20; i++) Seed("youtube", ChannelId(), "ornekkanal", lastSeen: 1000 + i);
        var first = Seed("youtube", ChannelId(), "@ornekkanal", lastSeen: 1);

        _customers.FindByTypedHandle("youtube", "@ornekkanal").Customer!.Id.Should().Be(first.Id);
        _customers.FindByTypedHandle("youtube", "ornekkanal").Ambiguous.Should().BeTrue();

        Seed("youtube", ChannelId(), "@ornekkanal", lastSeen: 2);
        _customers.FindByTypedHandle("youtube", "@ornekkanal").Ambiguous.Should().BeTrue();
    }

    [Fact]
    public void Kanal_kimliginin_kendisi_yazilirsa_birebir_bulunur()
    {
        var chat = Seed("youtube", ChannelId(), "@ornekkanal");

        _customers.FindByTypedHandle("youtube", chat.Username).Customer!.Id.Should().Be(chat.Id);
    }

    [Fact]
    public void Kanal_kimligi_olmayan_youtube_satiri_eskisi_gibi_yalniz_birebir_kullanici_adiyla_bulunur()
    {
        // Formdan açılan satır: kullanıcı adı handle ("@"sız), görünen ad Ad Soyad. Çözüm yalnız kanal kimlikli
        // satırlar içindir: bu satır bu işten önceki gibi görünen adıyla ya da "@"lı yazımla bulunmaz.
        var form = Seed("youtube", "ornekkanal", "Örnek Müşteri");

        _customers.FindByTypedHandle("youtube", "ornekkanal").Customer!.Id.Should().Be(form.Id);
        _customers.FindByTypedHandle("youtube", "@ornekkanal").Customer.Should().BeNull();
        _customers.FindByTypedHandle("youtube", "Örnek Müşteri").Customer.Should().BeNull();
    }

    [Fact]
    public void Gorunen_adi_yazilanla_ayni_olan_kanal_kimliksiz_satir_aday_olmaz()
    {
        // Görünen ad eşleşmesi yalnız kanal kimlikli satırlara bakar: aynı görünen adı taşıyan form satırı
        // ne tek başına bulunur ne de kanal kimlikli satırla belirsizlik yaratır.
        Seed("youtube", "baskakanal", "@ornekkanal");
        _customers.FindByTypedHandle("youtube", "@ornekkanal").Should().Be(default(TypedHandleMatch));

        var chat = Seed("youtube", ChannelId(), "@ornekkanal");
        var match = _customers.FindByTypedHandle("youtube", "@ornekkanal");

        match.Ambiguous.Should().BeFalse();
        match.Customer!.Id.Should().Be(chat.Id);
    }

    [Fact]
    public void Birebir_kullanici_adi_gorunen_ad_eslesmesinden_once_gelir()
    {
        // Aynı kişi: form satırı (kullanıcı adı = handle) ve sohbet satırı (kanal kimliği, görünen ad = @handle).
        var form = Seed("youtube", "ornekkanal", "Örnek Müşteri");
        var chat = Seed("youtube", ChannelId(), "@ornekkanal");

        _customers.FindByTypedHandle("youtube", "ornekkanal").Customer!.Id.Should().Be(form.Id, "birebir kullanıcı adı");
        _customers.FindByTypedHandle("youtube", "@ornekkanal").Customer!.Id.Should().Be(chat.Id, "handle ile kanal kimlikli satır");
    }

    [Fact]
    public void Ayni_gorunen_adli_iki_kanal_varsa_kimse_secilmez()
    {
        Seed("youtube", ChannelId(), "@ornekkanal", lastSeen: 100);
        Seed("youtube", ChannelId(), "@OrnekKanal", lastSeen: 200);

        var match = _customers.FindByTypedHandle("youtube", "@ornekkanal");

        match.Ambiguous.Should().BeTrue();
        match.Customer.Should().BeNull("yanlış kişiye işlem yapmak, işlemi yapmamaktan kötüdür");
    }

    [Fact]
    public void Eslesme_yoksa_bos_doner()
    {
        Seed("youtube", ChannelId(), "@ornekkanal");

        var match = _customers.FindByTypedHandle("youtube", "@bilinmeyen");

        match.Customer.Should().BeNull();
        match.Ambiguous.Should().BeFalse();
        _customers.FindByTypedHandle("youtube", "@").Should().Be(default(TypedHandleMatch));
    }

    [Fact]
    public void Obur_platformlarda_yalniz_kullanici_adi_aranir_gorunen_ad_degil()
    {
        var ig = Seed("instagram", "ornek.hesap", "Örnek Müşteri");

        _customers.FindByTypedHandle("instagram", "ornek.hesap").Customer!.Id.Should().Be(ig.Id);
        _customers.FindByTypedHandle("instagram", "@ornek.hesap").Customer!.Id.Should().Be(ig.Id, "bugünkü \"@\" yazımı kuralı");
        _customers.FindByTypedHandle("instagram", "Örnek Müşteri").Customer.Should().BeNull();
    }

    [Fact]
    public void Silinmis_musteri_gorunen_adla_aday_olmaz()
    {
        var chat = Seed("youtube", ChannelId(), "@ornekkanal");
        _customers.RecordPurge("youtube", chat.Username, purgedAtUnix: 5000);

        _customers.FindByTypedHandle("youtube", "@ornekkanal").Customer.Should().BeNull();
    }

    [Fact]
    public void Kimlik_aramasi_degismez_handle_ile_bulmaz()
    {
        Seed("youtube", ChannelId(), "@ornekkanal");

        // FindByPlatformAndUsername kimlik yoludur (sohbet, senkron): görünen adla eşleşmez.
        _customers.FindByPlatformAndUsername("youtube", "@ornekkanal").Should().BeNull();
        _customers.FindByPlatformAndUsername("youtube", "ornekkanal").Should().BeNull();
    }
}
