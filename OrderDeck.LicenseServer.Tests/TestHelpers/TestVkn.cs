namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Testler için rastgele ama kontrol haneli (geçerli) VKN üretir. Depo herkese açık:
/// numara şekilli sabit dize test koduna yazılmaz, VKN her çağrıda üretilir
/// (<see cref="TestTckn"/> ile aynı gerekçe).
///
/// Kontrol hanesi <see cref="OrderDeck.LicenseServer.Services.IntakeForm.VknValidator"/>'ınkiyle
/// aynı algoritmayla hesaplanır (VknValidatorTests ikisinin tutarlılığını sınar).
/// </summary>
public static class TestVkn
{
    /// <summary>10 haneli, kontrol hanesi tutan rastgele VKN. İlk hane 0–9 arası
    /// (VKN, TCKN'nin tersine, 0 ile başlayabilir).</summary>
    public static string NewValid()
    {
        var firstNine = new int[9];
        for (var i = 0; i < 9; i++) firstNine[i] = Random.Shared.Next(10);
        return FromFirstNine(firstNine);
    }

    /// <summary>İlk hanesi 0 olan geçerli VKN: baştaki sıfırın korunduğunu sınayan
    /// testler için.</summary>
    public static string StartingWithZero()
    {
        var firstNine = new int[9];
        for (var i = 1; i < 9; i++) firstNine[i] = Random.Shared.Next(10);
        return FromFirstNine(firstNine);
    }

    /// <summary>Geçerli bir VKN'nin kontrol hanesi bir artırılmış (mod 10) hâli: biçimi
    /// doğru, kontrol hanesi tutmaz (her ilk dokuz hanenin tek bir geçerli kontrol hanesi var).</summary>
    public static string WithWrongCheckDigit()
    {
        var valid = NewValid();
        return valid[..9] + (char)('0' + (valid[9] - '0' + 1) % 10);
    }

    /// <summary>Verilen ilk dokuz haneden kontrol hanesini hesaplayıp 10 haneli VKN döner.
    /// Belirli bir hane desenini ZORLAMAK isteyen testler için (ör. kontrol hanesi
    /// algoritmasının bir dalını kasıtlı tetikleyen desen).</summary>
    public static string FromFirstNine(int[] firstNine)
    {
        if (firstNine.Length != 9)
            throw new ArgumentException("İlk 9 hane tam olarak 9 eleman olmalı.", nameof(firstNine));
        if (firstNine.Any(d => d is < 0 or > 9))
            throw new ArgumentException("Her hane 0-9 arası olmalı.", nameof(firstNine));

        var sum = 0;
        for (var i = 0; i < 9; i++)
        {
            var t = (firstNine[i] + 9 - i) % 10;
            var x = t * (1 << (9 - i)) % 9;
            if (t != 0 && x == 0) x = 9;
            sum += x;
        }

        return string.Concat(firstNine) + (10 - sum % 10) % 10;
    }
}
