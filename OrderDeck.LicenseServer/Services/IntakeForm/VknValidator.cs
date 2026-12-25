namespace OrderDeck.LicenseServer.Services.IntakeForm;

/// <summary>
/// Kayıt formunun "Fatura türü: Kurumsal" tarafındaki VKN/TCKN alanının doğrulaması
/// (spec §6). İşletme türü ayrıca sorulmaz, numaranın uzunluğundan anlaşılır:
/// 10 hane şirket (VKN, kontrol hanesi denetlenir), 11 hane şahıs şirketi (sahibinin
/// TC kimlik nosu, <see cref="TcknValidator"/>). İletiler istemci aynasındakilerle birebir.
///
/// KONTROL HANESİ: GİB'in yayımladığı bir belgede bulunamadı; yaygın kullanılan
/// algoritma uygulanır (birden çok bağımsız kaynakla ve herkese açık örneklerle depo
/// dışında doğrulandı, spec §14). Kontrolün tutması numaranın gerçek olduğunu göstermez.
///   soldan i = 0..8: t = (d_i + 9 − i) mod 10; x = t · 2^(9−i) mod 9; t ≠ 0 ve x = 0 ise x = 9
///   d_9 = (10 − (Σx mod 10)) mod 10
/// </summary>
public static class VknValidator
{
    public const string RequiredMessage = "VKN/TCKN gerekli.";

    public const string DigitsMessage = "VKN/TCKN yalnız rakam olmalı.";

    // Numarayı anan iletiler (bu ve aşağıdaki iki TCKN iletisi) alanın etiketindeki yazımı kullanır: "TC Kimlik No"
    // (Görev 12 uçtan uca turu).
    public const string LengthMessage =
        "VKN/TCKN şirkette 10 hane, şahıs şirketinde 11 haneli TC Kimlik No olmalı.";

    public const string VknInvalidMessage =
        "Vergi numarası geçersiz görünüyor. Vergi levhanızdaki numarayı kontrol edin.";

    // Şahıs şirketinin iki TCKN iletisi Bireysel tarafın TcknValidator iletileriyle harfi harfine aynı ("TC Kimlik No",
    // alanın etiketindeki yazım): aynı numara iki tarafta aynı sözle reddedilir (Görev 12 uçtan uca turu).
    public const string SoleLeadingZeroMessage = "TC Kimlik No 0 ile başlayamaz.";

    public const string SoleInvalidMessage = "TC Kimlik No geçersiz. Kimliğindeki numarayı kontrol et.";

    /// <summary>Dış boşlukları temizler, boş girdiyi <c>null</c>'a çevirir. İç boşluk
    /// silinmez: <see cref="Validate"/>'te "yalnız rakam" iletisine gider.</summary>
    public static string? Normalize(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    /// <summary>
    /// Geçerliyse <c>null</c>, değilse Türkçe ileti döner. Girdi <see cref="Normalize"/>
    /// çıktısıdır. Kurumsal tarafta alan zorunludur: boş girdi <see cref="RequiredMessage"/>.
    /// Sıra istemci aynasıyla aynı: boş → rakam dışı karakter → uzunluğa göre kural.
    /// </summary>
    public static string? Validate(string? taxNumber)
    {
        if (string.IsNullOrWhiteSpace(taxNumber)) return RequiredMessage;

        if (!taxNumber.All(char.IsAsciiDigit)) return DigitsMessage;

        return taxNumber.Length switch
        {
            10 => HasValidCheckDigit(taxNumber) ? null : VknInvalidMessage,
            11 when taxNumber[0] == '0' => SoleLeadingZeroMessage,
            11 => TcknValidator.Validate(taxNumber) is null ? null : SoleInvalidMessage,
            _ => LengthMessage,
        };
    }

    /// <summary>
    /// Boş ya da yalnız ASCII rakamdan oluşan 10 veya 11 haneli değer. Kontrol hanesine
    /// bakmaz: senkron ucunun bozukluk ölçütüdür (bozuk değer damgasıyla birlikte düşer).
    /// Girdi <see cref="Normalize"/> çıktısıdır.
    /// </summary>
    public static bool IsWellFormed(string? taxNumber)
        => string.IsNullOrWhiteSpace(taxNumber)
           || (taxNumber.Length is 10 or 11 && taxNumber.All(char.IsAsciiDigit));

    /// <summary>10 ASCII rakamlı <paramref name="vkn"/>'nin son hanesi ilk dokuzundan
    /// hesaplanan kontrol hanesine eşit mi.</summary>
    private static bool HasValidCheckDigit(string vkn)
    {
        var sum = 0;
        for (var i = 0; i < 9; i++)
        {
            var t = (vkn[i] - '0' + 9 - i) % 10;
            var x = t * (1 << (9 - i)) % 9;
            if (t != 0 && x == 0) x = 9;
            sum += x;
        }

        return (10 - sum % 10) % 10 == vkn[9] - '0';
    }
}
