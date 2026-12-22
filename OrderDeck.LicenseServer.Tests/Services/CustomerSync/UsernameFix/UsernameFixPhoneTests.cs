using FluentAssertions;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin telefon eşitliği (spec 2026-12-22 §6): anahtar <c>PhoneNormalizer.NormalizeTr</c>; o null ise
/// yalnız rakamlar, baştaki "90" ya da "0" atılarak. Boş ya da rakamsız telefon hiçbir telefona eşit değildir. Saf,
/// fikstürsüz; numaralar her koşuda üretilir.
/// </summary>
public sealed class UsernameFixPhoneTests
{
    [Fact]
    public void Ayni_cebin_farkli_yazimlari_esittir()
    {
        var e164 = TestPhone.NewE164();
        var national = e164[3..];
        string[] writings =
        [
            e164,
            "0" + national,
            $"90 {national[..3]} {national[3..6]} {national[6..8]} {national[8..]}",
        ];

        foreach (var a in writings)
            foreach (var b in writings)
                UsernameFixPhone.Same(a, b).Should().BeTrue("{0} ile {1} aynı cep numarası", a, b);
        writings.Select(UsernameFixPhone.KeyOf).Should().OnlyContain(key => key == e164);
        UsernameFixPhone.Same(e164, Different(e164, TestPhone.NewE164)).Should().BeFalse();
    }

    [Fact]
    public void Sabit_hat_rakamlariyla_karsilastirilir()
    {
        // Baştaki rakam 0 ya da 9 değil: yerel numaranın kendisi "0" ya da "90" ile başlamasın.
        var seven = "4" + TestPhone.Digits(6);
        var other = Different(seven, () => "4" + TestPhone.Digits(6));

        UsernameFixPhone.Same("0212" + seven, "+90 212" + seven).Should().BeTrue();
        UsernameFixPhone.Same("0212" + seven, "+90 212" + other).Should().BeFalse();

        // Alan kodsuz yazılmış hat NormalizeTr'den geçmez: yalnız rakamları, baştaki "0" atılarak karşılaştırılır.
        var local = $"{seven[..3]} {seven[3..5]} {seven[5..]}";
        UsernameFixPhone.KeyOf(local).Should().Be(seven);
        UsernameFixPhone.Same(local, "0" + seven).Should().BeTrue();
        UsernameFixPhone.Same(local, other).Should().BeFalse();
    }

    [Fact]
    public void Formun_sakladigi_bicim_ham_yazimla_esittir()
    {
        // Kayıt formu telefonu sunucunun normalleştiricisiyle saklar; anahtar aynı normalleştiriciyle başladığı için
        // saklanan biçim ham yazıma her zaman eşittir. Başında 0 olan 10 haneli bozuk cep de (masaüstündeki eşi onu cep
        // saymaz) saklandığı biçime eşit kalır.
        var national = TestPhone.NewNational();
        var landline = "2124" + TestPhone.Digits(6);
        string[] raws = [national, "0" + national, "90" + national, landline, "0" + landline, "05" + TestPhone.Digits(8)];

        foreach (var raw in raws)
        {
            var stored = PhoneNormalizer.NormalizeTr(raw);
            stored.Should().NotBeNull("{0} formdan geçer", raw);
            UsernameFixPhone.Same(stored, raw).Should().BeTrue("{0} formda {1} olarak saklanır", raw, stored);
        }
    }

    [Fact]
    public void Bos_telefon_hicbir_seye_esit_degildir()
    {
        var phone = TestPhone.NewE164();

        UsernameFixPhone.Same(null, null).Should().BeFalse();
        UsernameFixPhone.Same("", "").Should().BeFalse();
        UsernameFixPhone.Same("", phone).Should().BeFalse();
        UsernameFixPhone.Same(phone, null).Should().BeFalse();
        UsernameFixPhone.Same("  ", "  ").Should().BeFalse();
        UsernameFixPhone.Same("yok", "yok").Should().BeFalse("rakamı olmayan değer telefon değildir");
        UsernameFixPhone.Same("0", "0").Should().BeFalse("öneki atılınca rakam kalmıyor");
        UsernameFixPhone.KeyOf(null).Should().BeNull();
        UsernameFixPhone.KeyOf("yok").Should().BeNull();
        UsernameFixPhone.KeyOf("0").Should().BeNull();
    }

    [Fact]
    public void Dolu_telefon_anahtari_olan_telefondur()
    {
        UsernameFixPhone.IsFilled(TestPhone.NewE164()).Should().BeTrue();
        UsernameFixPhone.IsFilled("0212" + "4" + TestPhone.Digits(6)).Should().BeTrue("sabit hat da telefondur");
        UsernameFixPhone.IsFilled(null).Should().BeFalse();
        UsernameFixPhone.IsFilled("  ").Should().BeFalse();
        UsernameFixPhone.IsFilled("-").Should().BeFalse("rakamı olmayan değer telefon değildir");
        UsernameFixPhone.IsFilled("yok").Should().BeFalse();
        UsernameFixPhone.IsFilled("0").Should().BeFalse("öneki atılınca rakam kalmıyor");
    }

    private static string Different(string value, Func<string> next)
    {
        var other = next();
        while (other == value) other = next();
        return other;
    }
}
