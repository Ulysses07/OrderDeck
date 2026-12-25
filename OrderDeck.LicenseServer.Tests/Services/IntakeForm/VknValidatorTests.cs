using System.Text.RegularExpressions;
using FluentAssertions;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.IntakeForm;

/// <summary>
/// Kayıt formunun Kurumsal tarafındaki VKN/TCKN alanı (spec §6): 10 hane şirket (VKN,
/// kontrol hanesi), 11 hane şahıs şirketi (sahibinin TC kimlik nosu,
/// <see cref="TcknValidator"/>). Geçerli numaralar her koşuda üretilir
/// (<see cref="TestVkn"/>, <see cref="TestTckn"/>), geçersizler üretilen bir değerden
/// türetilir: depoya numara şekilli dize girmez.
/// </summary>
public class VknValidatorTests
{
    // TestVkn'in üretimi doğrulayıcıyla tutarlı kalmalı: başka testler (form, senkron,
    // Dönem Raporu) üretilen değerin GEÇERLİ olduğunu varsayıyor. Algoritmanın kendisi
    // depo dışında doğrulandı; iki dalı aşağıda elle hesaplanmış kontrol haneleriyle
    // sınanıyor, ağırlık hatalarının da bir kısmı yakalanıyor.
    [Fact]
    public void Uretilen_gecerli_VKN_kabul_edilir()
    {
        for (var i = 0; i < 200; i++)
            VknValidator.Validate(TestVkn.NewValid()).Should().BeNull();
    }

    // VKN 0 ile başlayabilir (TCKN'nin tersine): baştaki sıfır ne kontrol hanesini ne
    // biçim ölçütünü bozar.
    [Fact]
    public void Sifirla_baslayan_gecerli_VKN_kabul_edilir()
    {
        var vkn = TestVkn.StartingWithZero();

        vkn.Should().StartWith("0").And.HaveLength(10);
        VknValidator.Validate(vkn).Should().BeNull();
        VknValidator.IsWellFormed(vkn).Should().BeTrue();
    }

    [Fact]
    public void Kontrol_hanesi_tutmayan_VKN_reddedilir()
        => VknValidator.Validate(TestVkn.WithWrongCheckDigit()).Should().Be(VknValidator.VknInvalidMessage);

    // Sıra prototipin taxNoError'u: boş → rakam → uzunluk. İç boşluk silinmez, "yalnız
    // rakam" iletisine gider. Rakam dışı karakter uzunluktan önce bakılır: "12a" ne 10 ne
    // 11 karakter, yine de rakam iletisi alır. Tam genişlik rakamlar char.IsDigit'ten
    // geçerdi; ölçüt ASCII rakamdır. Üretilen girdiler satırda etiketle durur (InputOf).
    public static TheoryData<string, string> FormatCases => new()
    {
        { "", VknValidator.RequiredMessage },
        { "   ", VknValidator.RequiredMessage },
        { "12345 6789", VknValidator.DigitsMessage },
        { "12a", VknValidator.DigitsMessage },
        { "tam-genislik", VknValidator.DigitsMessage },
        { "dokuz-hane", VknValidator.LengthMessage },
        { "on-iki-hane", VknValidator.LengthMessage },
    };

    [Theory]
    [MemberData(nameof(FormatCases))]
    public void Bicim_iletileri(string label, string expected)
        => VknValidator.Validate(InputOf(label)).Should().Be(expected);

    // 11 hane şahıs şirketidir: sahibinin TC kimlik nosu bugünkü TcknValidator kuralıyla
    // denetlenir; iletiler Bireysel tarafınkilerle aynı söz ("TC Kimlik No").
    [Fact]
    public void On_bir_hane_TCKN_kuraliyla_denetlenir()
    {
        var tckn = TestTckn.NewValid();

        VknValidator.Validate(tckn).Should().BeNull();
        VknValidator.Validate("0" + TestPhone.Digits(10)).Should().Be(VknValidator.SoleLeadingZeroMessage);
        VknValidator.Validate(WithLastDigitPlusOne(tckn)).Should().Be(VknValidator.SoleInvalidMessage);
    }

    // Aynı numara iki tarafta aynı sözle reddedilir (Görev 12 uçtan uca turu): şahıs şirketinin
    // iki TCKN iletisi, Bireysel tarafın TC Kimlik No alanının bugünkü iletileriyle (TcknValidator)
    // harfi harfine aynı, büyük/küçük harf dahil. Bireysel iletisi değişirse bu test ikisini
    // birlikte değiştirtir.
    [Fact]
    public void Sahis_sirketi_TCKN_iletileri_Bireysel_tarafin_iletileriyle_ayni()
    {
        var leadingZero = "0" + TestPhone.Digits(10);
        var badCheckDigit = WithLastDigitPlusOne(TestTckn.NewValid());

        TcknValidator.Validate(leadingZero).Should().NotBeNull("Bireysel taraf da 0 ile başlayan numarayı reddeder");
        VknValidator.SoleLeadingZeroMessage.Should().Be(TcknValidator.Validate(leadingZero));
        TcknValidator.Validate(badCheckDigit).Should().NotBeNull("Bireysel taraf da kontrol hanesi tutmayanı reddeder");
        VknValidator.SoleInvalidMessage.Should().Be(TcknValidator.Validate(badCheckDigit));
    }

    // Numarayı anan her ileti, uzunluk iletisi dahil, alanın etiketindeki ve Bireysel tarafın iletilerindeki yazımı
    // kullanır: "TC Kimlik No" (Görev 12 uçtan uca turu; uzunluk iletisinde önce "TC kimlik no"). Büyük/küçük harf
    // duyarsız arama farklı yazılmış her geçişi yakalar.
    [Fact]
    public void TC_Kimlik_No_her_iletide_ayni_yazimla_gecer()
    {
        var messages = new[]
        {
            VknValidator.RequiredMessage, VknValidator.DigitsMessage, VknValidator.LengthMessage,
            VknValidator.VknInvalidMessage, VknValidator.SoleLeadingZeroMessage, VknValidator.SoleInvalidMessage,
        };
        var mentions = messages
            .SelectMany(m => Regex.Matches(m, "\\btc kimlik no\\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .Select(m => m.Value)
            .ToList();

        mentions.Should().HaveCount(3, "uzunluk iletisi ve şahıs şirketinin iki TCKN iletisi numarayı anar");
        mentions.Should().OnlyContain(v => v == "TC Kimlik No", "hepsi alanın etiketindeki yazımla");
        VknValidator.LengthMessage.Should().Contain("11 haneli TC Kimlik No", "uzunluk iletisi 11 haneyi böyle anar");
    }

    // i. hane = i: her konumda t = 9 ve t·2^(9−i) 9'a bölünür, "x = 9" dalı çalışır
    // (toplam 81, kontrol hanesi 9). i. hane = i + 1: her konumda t = 0, x 0 kalır
    // (toplam 0, kontrol hanesi 0). Kontrol haneleri elle hesaplandı. İki desen kaymayı
    // (t'deki "+ 9 − i") ve modülü bağlar: TestVkn ile doğrulayıcının ortak bir hatası
    // (ör. "t ≠ 0" koşulunun düşmesi) iki deseni birlikte tutturamaz. Ağırlığa bakmazlar
    // (x her ağırlıkta 9 ya da 0). Ağırlık hatalarının yalnız bir kısmını aşağıdaki iki
    // vektör yakalar; hangilerini yakaladıkları ve neyi göremedikleri orada.
    [Fact]
    public void Kontrol_hanesinin_t_sifir_ve_dokuz_dallari()
    {
        var nineBranch = TestVkn.FromFirstNine(Enumerable.Range(0, 9).ToArray());
        var zeroBranch = TestVkn.FromFirstNine(Enumerable.Range(1, 9).ToArray());

        nineBranch.Should().EndWith("9");
        zeroBranch.Should().EndWith("0");
        VknValidator.Validate(nineBranch).Should().BeNull();
        VknValidator.Validate(zeroBranch).Should().BeNull();
        VknValidator.Validate(WithLastDigitPlusOne(nineBranch)).Should().Be(VknValidator.VknInvalidMessage);
        VknValidator.Validate(WithLastDigitPlusOne(zeroBranch)).Should().Be(VknValidator.VknInvalidMessage);
    }

    // İlk dokuz hane sıfır: t = 9, 8, …, 1; x = t·2^(9−i) mod 9 = 9, 5, 5, 6, 7, 1, 6, 8, 2
    // (ilki "x = 9" dalı); toplam 49, kontrol hanesi (10 − 9) mod 10 = 1, elle hesaplandı.
    // 2^(8−i) ve 2^(i+1) gibi küresel ağırlık hatalarını yakalar: TestVkn ile doğrulayıcıya
    // birlikte konan 2^(8−i) toplamı 47'ye (hane 3), 2^(i+1) 55'e (hane 5) kaydırır;
    // yukarıdaki iki desen bunları göremez. Ağırlıkların her yeniden sıralamasını yakalamaz
    // (aşağıdaki örnek). 0. konumu göremez: orada t = 9 ve 9·w her ağırlıkta 9'a bölünür, x
    // hep 9 ("x = 9" dalı); o konumdaki tek başına bir ağırlık hatasını aşağıdaki t = 1
    // vektörü yakalar.
    [Fact]
    public void Kontrol_hanesinin_agirliklari_sifir_vektoruyle_bagli()
    {
        var allZero = TestVkn.FromFirstNine(new int[9]);

        allZero.Should().EndWith("1", "kontrol hanesi elle hesaplandı");
        VknValidator.Validate(allZero).Should().BeNull();
        VknValidator.Validate(WithLastDigitPlusOne(allZero)).Should().Be(VknValidator.VknInvalidMessage);
    }

    // İlk dokuz hane 2, 3, 4, 5, 6, 7, 8, 9, 0 (i. hane (i + 2) mod 10): her konumda t = 1,
    // x yalnız ağırlıktır: x = 2^(9−i) mod 9 = 8, 4, 2, 1, 5, 7, 8, 4, 2; toplam 41, kontrol
    // hanesi (10 − 1) mod 10 = 9, elle hesaplandı. Tek bir konumdaki ağırlık hatasını (mod 9)
    // yakalar, 0. konum dahil: o konumun ağırlığı mod 9 kayarsa x orada 1–9 arasında başka bir
    // değer alır, toplam en çok 8 kayar, son hanesi ve kontrol hanesi de değişir. Sırayı
    // göremez (toplam ağırlıkların sırasından bağımsız: 2^(i+1) aynı 41'i verir). Ağırlıkların
    // keyfi bir yeniden sıralamasını iki vektör birlikte de bağlamaz: ör. 5–8. konumlarda
    // 16, 8, 4, 2 yerine 4, 2, 8, 16 sıfır vektörünün toplamını 49'dan 59'a çıkarır, kontrol
    // hanesi yine 1; buradaki toplam sıradan bağımsız, yine 41.
    [Fact]
    public void Kontrol_hanesinin_her_konumdaki_agirligi_t_bir_vektoruyle_bagli()
    {
        var tOne = TestVkn.FromFirstNine(Enumerable.Range(2, 9).Select(d => d % 10).ToArray());

        tOne.Should().EndWith("9", "kontrol hanesi elle hesaplandı");
        VknValidator.Validate(tOne).Should().BeNull();
        VknValidator.Validate(WithLastDigitPlusOne(tOne)).Should().Be(VknValidator.VknInvalidMessage);
    }

    [Fact]
    public void Normalize_dis_boslugu_kirpar_bosu_null_yapar()
    {
        var vkn = TestVkn.NewValid();
        var innerSpace = vkn[..5] + " " + vkn[5..];

        VknValidator.Normalize($"  {vkn} ").Should().Be(vkn);
        VknValidator.Normalize($"\t{innerSpace} ").Should().Be(innerSpace);
        VknValidator.Normalize("   ").Should().BeNull();
        VknValidator.Normalize("").Should().BeNull();
        VknValidator.Normalize(null).Should().BeNull();
    }

    // Senkron ucunun bozukluk ölçütü (Görev 4): yalnız biçim; kontrol hanesine bakmaz
    // (kontrol hanesi tutmayan VKN de TCKN de iyi biçimli), rakam ölçütü Validate'inkiyle
    // aynı (ASCII).
    public static TheoryData<string?, bool> WellFormedCases => new()
    {
        { null, true },
        { "", true },
        { "vkn", true },
        { "tckn", true },
        { "vkn-kontrol-hanesi-bozuk", true },
        { "tckn-kontrol-hanesi-bozuk", true },
        { "dokuz-hane", false },
        { "on-iki-hane", false },
        { "12a4567890", false },
        { "tam-genislik", false },
    };

    [Theory]
    [MemberData(nameof(WellFormedCases))]
    public void IsWellFormed(string? label, bool expected)
        => VknValidator.IsWellFormed(InputOf(label)).Should().Be(expected);

    // İstemci aynası (Görev 3) aynı metinleri taşır; sabitler değişirse ikisi birlikte değişir.
    [Fact]
    public void Iletiler_birebir()
    {
        VknValidator.RequiredMessage.Should().Be("VKN/TCKN gerekli.");
        VknValidator.DigitsMessage.Should().Be("VKN/TCKN yalnız rakam olmalı.");
        VknValidator.LengthMessage.Should().Be(
            "VKN/TCKN şirkette 10 hane, şahıs şirketinde 11 haneli TC Kimlik No olmalı.");
        VknValidator.VknInvalidMessage.Should().Be(
            "Vergi numarası geçersiz görünüyor. Vergi levhanızdaki numarayı kontrol edin.");
        VknValidator.SoleLeadingZeroMessage.Should().Be("TC Kimlik No 0 ile başlayamaz.");
        VknValidator.SoleInvalidMessage.Should().Be("TC Kimlik No geçersiz. Kimliğindeki numarayı kontrol et.");
    }

    /// <summary>
    /// Teori satırının girdisi. Satırlar üretilen numarayı değil etiketini taşır: xUnit
    /// satırın değerini testin görünen adına koyar, CI bu adları her koşuda herkese açık
    /// günlüğe basardı (her seferinde kontrol haneli yeni bir numara) ve ad keşiften keşfe
    /// değişirdi. Değer burada, gövdede üretilir. Sabit satırlar olduğu gibi geçer;
    /// bilinmeyen etiket atar (yazım hatası sessizce sabit girdi sayılmasın).
    /// </summary>
    private static string? InputOf(string? label) => label switch
    {
        "vkn" => TestVkn.NewValid(),
        "vkn-kontrol-hanesi-bozuk" => TestVkn.WithWrongCheckDigit(),
        "tckn" => TestTckn.NewValid(),
        "tckn-kontrol-hanesi-bozuk" => WithLastDigitPlusOne(TestTckn.NewValid()),
        "tam-genislik" => FullWidth(TestVkn.NewValid()),
        "dokuz-hane" => TestPhone.Digits(9),
        "on-iki-hane" => TestPhone.Digits(12),
        null or "" or "   " or "12345 6789" or "12a" or "12a4567890" => label,
        _ => throw new ArgumentOutOfRangeException(nameof(label), label, "bilinmeyen satır etiketi"),
    };

    /// <summary>Son hanesi bir artırılmış (mod 10) kopya: kontrol hanesi artık tutmaz,
    /// öteki haneler aynı kalır.</summary>
    private static string WithLastDigitPlusOne(string number)
        => number[..^1] + (char)('0' + (number[^1] - '0' + 1) % 10);

    /// <summary>ASCII rakamları tam genişlik karşılıklarına (U+FF10–U+FF19) çevirir.</summary>
    private static string FullWidth(string digits)
        => string.Concat(digits.Select(c => (char)('\uFF10' + (c - '0'))));
}
