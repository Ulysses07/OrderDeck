using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Privacy;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin alan kuralları (spec 2026-12-22 §7). Çakışmanın TEK kuralı <see cref="ConflictsOf"/>'tur: önizleme,
/// eksik seçim denetimi ve yazım aynı kümeyi kullanır. Seçim birimleri ad soyad, adres (adres + ilçe + il, tek birim),
/// e-posta ve TCKN'dir; telefon hiçbir zaman seçim birimi değildir (iki dolu ve farklı telefon S3 satır kuralıyla
/// reddedilir). Birleştirme çekirdeğinin damga kuralından çıkarılan birimlerin de tek tanımı buradadır
/// (<see cref="ExcludedUnits"/>).
/// </summary>
public static class UsernameFixFieldRules
{
    /// <summary>
    /// Düzeltmenin birleştirme çekirdeğinin alan kuralından (<see cref="CustomerFieldMerge.Apply"/>) çıkardığı birimler
    /// (spec §7): <see cref="CustomerFieldUnits"/>'in dokuz biriminin hepsi. Damga kuralına yalnız WhatsApp ve SMS izni ile
    /// alıcı öder kalır; çıkarılanları düzeltme kendisi yazar. Önizlemenin otomatik sonuçları da bu kümeyle hesaplanır: iki
    /// yerde ayrı tanım olsaydı önizleme ile uygulamanın sonucu ayrışabilirdi.
    /// </summary>
    public const CustomerFieldUnits ExcludedUnits =
        CustomerFieldUnits.DisplayName | CustomerFieldUnits.FullName | CustomerFieldUnits.GroupId | CustomerFieldUnits.Address
        | CustomerFieldUnits.Phone | CustomerFieldUnits.Email | CustomerFieldUnits.Tckn | CustomerFieldUnits.Blacklist
        | CustomerFieldUnits.Notes;

    /// <summary>Seçim birimi: ad soyad.</summary>
    public const string FullName = "fullName";

    /// <summary>Seçim birimi: adres bloğu (adres satırı, ilçe, il).</summary>
    public const string Address = "address";

    /// <summary>Seçim birimi: e-posta.</summary>
    public const string Email = "email";

    /// <summary>Seçim birimi: TCKN (çözülmüş değeriyle karşılaştırılır).</summary>
    public const string Tckn = "tckn";

    /// <summary>Seçim değeri: T'nin (yanlış yazımın, çoğunlukla formun) değeri.</summary>
    public const string WrongChoice = "wrong";

    /// <summary>Seçim değeri: R'nin (gerçek hesabın) değeri.</summary>
    public const string RealChoice = "real";

    /// <summary>
    /// İki tarafı dolu ve farklı birimler, <see cref="FullName"/>, <see cref="Address"/>, <see cref="Email"/>,
    /// <see cref="Tckn"/> sırasıyla. Ad soyad ve e-posta birleştirme işinin kuralıdır
    /// (<see cref="CustomerIdentityMergeJob.Conflicting"/>: iki dolu, kırpılmış ve harf farkı yok sayılmış metinler farklı),
    /// adres <see cref="CustomerIdentityMergeJob.AddressConflicting"/>. TCKN iki şifreli değer de dolu ve çözülmüş değerleri
    /// ordinal farklıysa çakışır: aynı değerin iki şifresi farklıdır, şifre karşılaştırılmaz.
    /// </summary>
    public static IReadOnlyList<string> ConflictsOf(WpfCustomerProjection wrong, WpfCustomerProjection real, TcknProtector tckn)
    {
        var units = new List<string>();
        if (CustomerIdentityMergeJob.Conflicting(real.FullName, wrong.FullName)) units.Add(FullName);
        if (CustomerIdentityMergeJob.AddressConflicting(real, wrong)) units.Add(Address);
        if (CustomerIdentityMergeJob.Conflicting(real.Email, wrong.Email)) units.Add(Email);
        if (!string.IsNullOrWhiteSpace(wrong.TcknProtected) && !string.IsNullOrWhiteSpace(real.TcknProtected)
            && !string.Equals(tckn.Unprotect(wrong.TcknProtected)?.Trim(), tckn.Unprotect(real.TcknProtected)?.Trim(),
                StringComparison.Ordinal))
            units.Add(Tckn);
        return units;
    }
}
