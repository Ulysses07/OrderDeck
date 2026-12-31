using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary>
/// Projeksiyona gelen alanların yazılma kuralı. Her birim (bkz.
/// <see cref="CustomerSyncFields"/>) kendi damgasıyla, ötekilerden bağımsız
/// değerlendirilir:
///
/// <para><b>Damgalı gelen birim</b> hedefin damgasından YENİYSE birimi aynen
/// yazar — boş değer bilinçli silmedir — ve damgayı taşır. Eşit ya da eski
/// damga hiçbir şey yapmaz; bir bilgisayarın kendi gönderiminin yankısı
/// böylece yazım üretmez.</para>
///
/// <para><b>Damgasız gelen birim</b> geçmiş veridir (güvenilir zamanı yok):
/// yalnız hedef birim de hiç damgalanmamışsa boşları doldurur. Damgalı hedef
/// bilinçli son karardır, bilinçli silme dahil. Ayrıca veri değişirse damga
/// da değişmeli: damga aynı kalıp veri değişseydi, o damgayı zaten bilen
/// bilgisayarlar farkı hiç almaz ve kalıcı olarak ayrışırdı (2026-10-06 A3
/// kalite incelemesi). Tek istisna, damgasız birimlerin birbirini doldurması
/// — orada karşılaştırılacak damga yok.</para>
///
/// <para>Aynı kural istemci gönderiminde ve kopya → asıl kayıt
/// birleştirmesinde geçerlidir. Sohbetten açılmış, yalnız takma adı olan bir
/// kopya gerçek adı ezemez: boş FullName hiç damgalanmaz (istemci yalnız dolu
/// ya da bilerek değiştirilen alanı damgalar).</para>
///
/// <para>Silinmiş (PurgedAt) hedefe hiçbir kural yazmaz. Metinler kolon
/// sınırına kırpılır — sınırı aşan tek satır partiyi 500'e düşürüp istemcinin
/// kuyruğunu kalıcı kilitlerdi (2026-08-14 olayı) — ve yalnız boşluktan
/// oluşan metin boş sayılır.</para>
///
/// <para><b>Fatura bloğu</b> (şirket adına fatura, spec 2026-12-23 §9) her yolda
/// BÜTÜN yazılır ya da bütün doldurulur, karışık blok yoktur: damgalı ve daha
/// yeni blok sekiz parçasıyla yazılır (vergi nosu boşsa sekizi de boşalır —
/// kaldırma); damgasız blok yalnız damgasız ve vergi nosu boş hedefi bütün
/// doldurur. <see cref="ApplyLegacy"/> bloğu bilmez.</para>
/// </summary>
public static class CustomerFieldMerge
{
    public const int NameMax = 200, GroupIdMax = 64, PhoneMax = 20, AddressMax = 500,
        CityMax = 64, EmailMax = 254, NotesMax = 2000, ReasonMax = 500,
        InvoiceTitleMax = 200, TaxOfficeMax = 100;
    // TCKN ve fatura vergi nosu için sınır YOK: ikisi de şifreli metindir,
    // kırpılırsa bir daha çözülemez. Düz metin sınırı sync ucunda, şifrelemeden önce.

    public static bool Apply(WpfCustomerProjection t, CustomerSyncFields f)
    {
        if (t.PurgedAt is not null) return false;

        // Tek `|` BİLEREK: her birim değerlendirilmeli; `||` ilk değişiklikten
        // sonra kısa devre yapıp kalan birimleri atlardı. Takma ad addan önce:
        // ad kuralı (FillFullName) güncel takma adı da kullanır.
        return
            Unit(f.DisplayNameChangedAt, t.DisplayNameChangedAt, at => t.DisplayNameChangedAt = at,
                write: () => t.DisplayName = Norm(f.DisplayName, NameMax),
                fill: () => Fill(t.DisplayName, f.DisplayName, NameMax, v => t.DisplayName = v))
          | Unit(f.FullNameChangedAt, t.FullNameChangedAt, at => t.FullNameChangedAt = at,
                write: () => t.FullName = Norm(f.FullName, NameMax),
                fill: () => FillFullName(t, f))
          | Unit(f.GroupIdChangedAt, t.GroupIdChangedAt, at => t.GroupIdChangedAt = at,
                write: () => t.GroupId = Norm(f.GroupId, GroupIdMax),
                fill: () => Fill(t.GroupId, f.GroupId, GroupIdMax, v => t.GroupId = v))
          | Unit(f.AddressChangedAt, t.AddressChangedAt, at => t.AddressChangedAt = at,
                write: () =>
                {
                    t.Address = Norm(f.Address, AddressMax);
                    t.City = Norm(f.City, CityMax);
                    t.District = Norm(f.District, CityMax);
                },
                fill: () => FillAddressBlock(t, f))
          | Unit(f.RecipientPaysChangedAt, t.RecipientPaysChangedAt, at => t.RecipientPaysChangedAt = at,
                write: () => t.RecipientPaysActive = f.RecipientPaysActive,
                fill: () => FillFlag(t.RecipientPaysActive, f.RecipientPaysActive, () => t.RecipientPaysActive = true))
          | Unit(f.PhoneChangedAt, t.PhoneChangedAt, at => t.PhoneChangedAt = at,
                write: () => t.Phone = Norm(f.Phone, PhoneMax),
                fill: () => Fill(t.Phone, f.Phone, PhoneMax, v => t.Phone = v))
          | Unit(f.EmailChangedAt, t.EmailChangedAt, at => t.EmailChangedAt = at,
                write: () => t.Email = Norm(f.Email, EmailMax),
                fill: () => Fill(t.Email, f.Email, EmailMax, v => t.Email = v))
          | Unit(f.TcknChangedAt, t.TcknChangedAt, at => t.TcknChangedAt = at,
                write: () => t.TcknProtected = Norm(f.TcknProtected),
                fill: () => Fill(t.TcknProtected, f.TcknProtected, int.MaxValue, v => t.TcknProtected = v))
          | Unit(f.WhatsAppConsentChangedAt, t.WhatsAppConsentChangedAt, at => t.WhatsAppConsentChangedAt = at,
                write: () => t.WhatsAppConsent = f.WhatsAppConsent,
                fill: () => FillFlag(t.WhatsAppConsent, f.WhatsAppConsent, () => t.WhatsAppConsent = true))
          | Unit(f.SmsConsentChangedAt, t.SmsConsentChangedAt, at => t.SmsConsentChangedAt = at,
                write: () => t.SmsConsent = f.SmsConsent,
                fill: () => FillFlag(t.SmsConsent, f.SmsConsent, () => t.SmsConsent = true))
          | Unit(f.BlacklistChangedAt, t.BlacklistChangedAt, at => t.BlacklistChangedAt = at,
                write: () =>
                {
                    t.IsBlacklisted = f.IsBlacklisted;
                    t.BlacklistReason = Norm(f.BlacklistReason, ReasonMax);
                    t.BlacklistedAt = f.BlacklistedAt;
                },
                fill: () => FillBlacklist(t, f))
          | Unit(f.NotesChangedAt, t.NotesChangedAt, at => t.NotesChangedAt = at,
                write: () => t.Notes = Norm(f.Notes, NotesMax),
                fill: () => Fill(t.Notes, f.Notes, NotesMax, v => t.Notes = v))
          | Unit(f.InvoiceChangedAt, t.InvoiceChangedAt, at => t.InvoiceChangedAt = at,
                write: () => WriteInvoiceBlock(t, f),
                fill: () => FillInvoiceBlock(t, f));
    }

    /// <summary>
    /// Eski sürüm (format 1) gönderimi: yalnız ad, telefon, adres; damgasız.
    /// O birim yeni sürümce damgalanmışsa hiçbiri yazmaz — eski bir bilgisayar
    /// yeni sürümün girdiğini silemesin.
    ///
    /// <para><b>Ad boşsa doldurulur ya da mevcut ad bir takma adsa
    /// (DisplayName'le ya da kullanıcı adıyla aynı) gelen gerçek adla
    /// değişir:</b> eski sürüm gerçek ad yoksa takma adı gönderir (R3-02,
    /// WpfCustomerProjectionSyncService) ve birleştirmeden sonra asıl kayıt
    /// başka bilgisayarın gerçek adını taşıyabilir; takma ad gerçek adın yerine
    /// geçmez (bkz. FillFullName).</para>
    ///
    /// <para><b>Telefon/adres eskisi gibi son gönderimle güncellenir ama boş
    /// değer silmez:</b> birleştirmeden sonra asıl kayıt birkaç bilgisayarın
    /// verisini taşır; birinin boşu ötekinin değerini silmesin. Adres satırı
    /// il/ilçesi olan bloğa hiç yazılmaz — ne değiştirir ne boşsa doldurur:
    /// eski sürüm il/ilçe bilmiyor, yazsaydı etikete karışık adres basılırdı.</para>
    ///
    /// <para>Bedeli: eski sürümde yapılan ad düzeltmesi (takma addan gerçek
    /// ada geçiş dışında) yeni sürüme geçilene kadar sunucuya yansımaz.</para>
    /// </summary>
    public static bool ApplyLegacy(WpfCustomerProjection t, string? fullName, string? phone, string? address)
    {
        if (t.PurgedAt is not null) return false;
        var changed = false;
        if (t.FullNameChangedAt is null)
            changed |= FillOrUpgradeName(t, fullName, incomingDisplayName: null);
        if (t.PhoneChangedAt is null)
            changed |= Overwrite(t.Phone, phone, PhoneMax, v => t.Phone = v);
        // Adres satırı yalnız il/ilçesi OLMAYAN bloğa yazılır: eski sürüm il/ilçe
        // bilmez; il/ilçesi dolu bloğa satır yazmak (değiştirmek de, boşsa
        // doldurmak da) etikete karışık adres basardı.
        if (t.AddressChangedAt is null && IsBlank(t.City) && IsBlank(t.District))
            changed |= Overwrite(t.Address, address, AddressMax, v => t.Address = v);
        return changed;
    }

    // ── birim kuralı ───────────────────────────────────────────────────

    private static bool Unit(DateTimeOffset? incomingAt, DateTimeOffset? targetAt,
        Action<DateTimeOffset> setStamp, Action write, Func<bool> fill)
    {
        if (incomingAt is { } at)
        {
            if (targetAt is { } current && at <= current) return false;
            write();
            setStamp(at);
            return true;
        }
        return targetAt is null && fill();
    }

    // ── doldurucular (yalnız damgasız hedefte çağrılır) ─────────────────

    /// <summary>Eski sürüm (format 1) gerçek ad yoksa takma adı FullName diye
    /// gönderiyordu (R3-02). Hedefteki damgasız ad bir takma ad İSE — bilinen
    /// bir DisplayName'le YA DA kullanıcı adıyla aynıysa — gelen gerçek ad onun
    /// yerine geçer. Kullanıcı adı sinyali şart: eski sürüm DisplayName'i hiç
    /// göndermediği için birleştirme anında (E2) sunucuda DisplayName yok;
    /// TikTok'ta takma ad yedeği çoğunlukla kullanıcı adının kendisi
    /// (eklenti `displayName ?? username`). YouTube'da kullanıcı adı kanal Id'si
    /// olduğundan orada yalnız DisplayName sinyali çalışır.
    /// Bilinen, zararsız yanlış pozitif: kullanıcı adı olmadan formdan açılan
    /// satırda DisplayName = FullName; o adı başka bir damgasız gerçek ad
    /// değiştirebilir — ikisi de gerçek ad, sonrasında gidip gelme yok.</summary>
    private static bool FillFullName(WpfCustomerProjection t, CustomerSyncFields f)
        => FillOrUpgradeName(t, f.FullName, f.DisplayName);

    private static bool FillOrUpgradeName(WpfCustomerProjection t, string? incomingName, string? incomingDisplayName)
    {
        if (Fill(t.FullName, incomingName, NameMax, v => t.FullName = v)) return true;
        var incoming = Norm(incomingName, NameMax);
        if (incoming is null || SameText(incoming, t.FullName)) return false;
        bool IsNickname(string? s) =>
            SameText(s, t.DisplayName) || SameText(s, incomingDisplayName) || SameText(s, t.Username);
        if (!IsNickname(t.FullName) || IsNickname(incoming)) return false;
        t.FullName = incoming;
        return true;
    }

    /// <summary>Adres bloğu bütün olarak doldurulur: hedef boşsa gelen blok
    /// tamamen alınır; değilse eksik parçalar yalnız iki tarafta da dolu olan
    /// parçalar AYNIYSA ve en az bir ortak dolu parça (iki tarafta da dolu ve
    /// aynı) varsa tamamlanır — hedefte yalnız satır, gelende yalnız il/ilçe
    /// varsa aynı adres olduğu bilinemez. Başka bir adresin il/ilçesiyle
    /// tamamlanan blok etikete karışık adres basar; emin olunamayınca
    /// doldurmamak karıştırmaktan iyidir.</summary>
    private static bool FillAddressBlock(WpfCustomerProjection t, CustomerSyncFields f)
    {
        var address = Norm(f.Address, AddressMax);
        var city = Norm(f.City, CityMax);
        var district = Norm(f.District, CityMax);
        var targetEmpty = IsBlank(t.Address) && IsBlank(t.City) && IsBlank(t.District);
        if (!targetEmpty)
        {
            if (!Compatible(t.Address, address) || !Compatible(t.City, city) || !Compatible(t.District, district))
                return false;
            // En az bir parça İKİ tarafta da dolu ve aynı olmalı: ortak parça
            // yoksa (hedefte yalnız satır, gelende yalnız il/ilçe) aynı adres
            // olduğu bilinemez.
            if (!SameText(t.Address, address) && !SameText(t.City, city) && !SameText(t.District, district))
                return false;
        }
        return Fill(t.Address, address, AddressMax, v => t.Address = v)
             | Fill(t.City, city, CityMax, v => t.City = v)
             | Fill(t.District, district, CityMax, v => t.District = v);
    }

    /// <summary>Fatura bloğunu BÜTÜN yazar: vergi nosu boşsa sekiz parçanın hepsi
    /// boşalır (vergi nosuz blok boştur; yanında gelen parçalar yazılmaz),
    /// değilse parçalar kolon sınırına kırpılır, şifreli vergi no kırpılmaz.
    /// "Kargo adresiyle aynı" bloğun fatura il/ilçe/adresini burada boşaltmaz:
    /// blok projeksiyona yalnız itiş ucundan girer ve orada normalleştirilir
    /// (<c>LicensesWpfCustomersSyncController.FieldsOf</c>); bu kural onu
    /// satırlar arasında olduğu gibi taşır.</summary>
    private static void WriteInvoiceBlock(WpfCustomerProjection t, CustomerSyncFields f)
    {
        var taxNumber = Norm(f.InvoiceTaxNumberProtected);
        var present = taxNumber is not null;
        t.InvoiceTaxNumberProtected = taxNumber;
        t.InvoiceTitle = present ? Norm(f.InvoiceTitle, InvoiceTitleMax) : null;
        t.InvoiceTaxOffice = present ? Norm(f.InvoiceTaxOffice, TaxOfficeMax) : null;
        t.InvoiceEInvoiceDeclared = present ? f.InvoiceEInvoiceDeclared : null;
        t.InvoiceAddressSameAsShipping = present ? f.InvoiceAddressSameAsShipping : null;
        t.InvoiceCity = present ? Norm(f.InvoiceCity, CityMax) : null;
        t.InvoiceDistrict = present ? Norm(f.InvoiceDistrict, CityMax) : null;
        t.InvoiceAddress = present ? Norm(f.InvoiceAddress, AddressMax) : null;
    }

    /// <summary>Damgasız fatura bloğu yalnız vergi nosu boş (bloğu boş) hedefi,
    /// yalnız kendi vergi nosu doluysa ve BÜTÜN doldurur: dolu bloğun eksik
    /// parçası başka bir bloktan tamamlanmaz (başka şirketin dairesi karışırdı).</summary>
    private static bool FillInvoiceBlock(WpfCustomerProjection t, CustomerSyncFields f)
    {
        if (!IsBlank(t.InvoiceTaxNumberProtected) || IsBlank(f.InvoiceTaxNumberProtected)) return false;
        WriteInvoiceBlock(t, f);
        return true;
    }

    /// <summary>Kara liste güvenlik bilgisidir: damgasız iki kayıt birleşirken
    /// kaybolmaz; hedefteki sebep ve tarih korunur.</summary>
    private static bool FillBlacklist(WpfCustomerProjection t, CustomerSyncFields f)
    {
        if (!f.IsBlacklisted || t.IsBlacklisted) return false;
        t.IsBlacklisted = true;
        if (IsBlank(t.BlacklistReason)) t.BlacklistReason = Norm(f.BlacklistReason, ReasonMax);
        t.BlacklistedAt ??= f.BlacklistedAt;
        return true;
    }

    /// <summary>Damgasız bayrak "evet"i taşır, "hayır"ı taşımaz: geçmiş veride
    /// false çoğunlukla "hiç ayarlanmadı" demektir.</summary>
    private static bool FillFlag(bool current, bool incoming, Action setTrue)
    {
        if (current || !incoming) return false;
        setTrue();
        return true;
    }

    private static bool Fill(string? current, string? incoming, int max, Action<string?> set)
    {
        if (!IsBlank(current)) return false;
        var value = Norm(incoming, max);
        if (value is null) return false;
        set(value);
        return true;
    }

    private static bool Overwrite(string? current, string? incoming, int max, Action<string?> set)
    {
        var value = Norm(incoming, max);
        if (value is null || value == current) return false;
        set(value);
        return true;
    }

    // ── metin yardımcıları ─────────────────────────────────────────────

    private static bool IsBlank(string? s) => string.IsNullOrWhiteSpace(s);

    private static bool Compatible(string? current, string? incoming)
        => IsBlank(current) || incoming is null || SameText(current, incoming);

    /// <summary>Kırpılmış, küçük harf karşılaştırma; Türkçe I/İ/ı/i ve
    /// büyük/küçük harf farkı yok sayılır ("İZMİR" = "izmir"). Aksan yok
    /// sayılmaz ("Karşıyaka" ≠ "Karsiyaka"): emin olunamayan durum "farklı"
    /// sayılır.</summary>
    internal static bool SameText(string? a, string? b)
        => !IsBlank(a) && !IsBlank(b) && Key(a!) == Key(b!);

    private static string Key(string s)
        => s.Trim().ToLowerInvariant().Replace('İ', 'i').Replace('ı', 'i');

    /// <summary>Boş ya da yalnız boşluktan oluşan metin null; değilse kolon
    /// sınırına kırpılır.</summary>
    internal static string? Norm(string? s, int max = int.MaxValue)
        => IsBlank(s) ? null : Clip(s, max);

    internal static string? Clip(string? s, int max)
    {
        if (s is null || s.Length <= max) return s;
        // Vekil (surrogate) çiftinin ortasından KESME: kesim noktasındaki son
        // karakter yüksek vekilse eşleniği sınırın dışında kalır ve sonuç tek
        // başına geçersiz bir vekille biter. TikTok/Instagram takma adlarında ve
        // notlarda emoji yaygın; bir karakter geriden keserek çifti bütün bırak.
        var cut = char.IsHighSurrogate(s[max - 1]) ? max - 1 : max;
        return s[..cut];
    }
}
