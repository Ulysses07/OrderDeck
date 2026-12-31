using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary>
/// <see cref="CustomerSyncFields"/>'in birimleri; birleştirmede alan kuralından çıkarmak için
/// (<see cref="CustomerSyncFields.Without"/>, yazım düzeltme spec 2026-12-22 §7). İzinler ve alıcı ödemeli burada yok: bu
/// enumla çıkarılamazlar, olağan süzgeçlerden sonra damga kuralıyla birleşirler (silinmiş kopyada
/// <see cref="CustomerSyncFields.WithoutScrubbedUnits"/> izinleri düşürür, Shopper'ın açtığı kopyada
/// <see cref="CustomerSyncFields.StampedOnly"/> yalnız damgalı birimi bırakır).
/// </summary>
[Flags]
public enum CustomerFieldUnits
{
    None = 0,
    DisplayName = 1,
    FullName = 2,
    GroupId = 4,
    /// <summary>Adres bloğu: Address + City + District, tek damga.</summary>
    Address = 8,
    Phone = 16,
    Email = 32,
    Tckn = 64,
    /// <summary>Kara liste bloğu: IsBlacklisted + BlacklistReason + BlacklistedAt, tek damga.</summary>
    Blacklist = 128,
    Notes = 256,
    /// <summary>Fatura bloğu (şirket adına fatura, spec 2026-12-23 §9): sekiz parça, tek damga (InvoiceChangedAt).</summary>
    Invoice = 512,
}

/// <summary>
/// Bir müşterinin senkronlanan alanları ve her BİRİMİN damgası (istemcide
/// düzenleme anı). Birim = tek alan, ya da ayrılırsa anlamsızlaşan blok:
/// adres (Address+City+District, <see cref="AddressChangedAt"/>), kara
/// liste (IsBlacklisted+BlacklistReason+BlacklistedAt,
/// <see cref="BlacklistChangedAt"/>) ve fatura bloğu (sekiz Invoice* parçası,
/// <see cref="InvoiceChangedAt"/>; vergi nosu boş blok boştur, spec 2026-12-23 §9).
///
/// <para>Neden grup değil birim (2026-10-06, A3 kalite incelemesi): grup
/// başına tek damgada, güncel veriyi henüz almamış bir bilgisayardaki TEK
/// alan değişikliği (ör. dekont girilince otomatik "alıcı ödemeli") grubun
/// hiç dokunulmamış alanlarını da "şimdi değişti" diye gönderip başka
/// bilgisayarın girdiği adresi/TCKN'yi boşla siliyordu.</para>
///
/// <para><see cref="TcknProtected"/> ve <see cref="InvoiceTaxNumberProtected"/> HER
/// ZAMAN şifreli metindir (TcknProtector) ve asla kırpılmaz.</para>
/// </summary>
public sealed record CustomerSyncFields
{
    public string? FullName { get; init; }
    public DateTimeOffset? FullNameChangedAt { get; init; }
    public string? DisplayName { get; init; }
    public DateTimeOffset? DisplayNameChangedAt { get; init; }
    public string? GroupId { get; init; }
    public DateTimeOffset? GroupIdChangedAt { get; init; }

    public string? Address { get; init; }
    public string? City { get; init; }
    public string? District { get; init; }
    public DateTimeOffset? AddressChangedAt { get; init; }
    public bool RecipientPaysActive { get; init; }
    public DateTimeOffset? RecipientPaysChangedAt { get; init; }

    public string? Phone { get; init; }
    public DateTimeOffset? PhoneChangedAt { get; init; }
    public string? Email { get; init; }
    public DateTimeOffset? EmailChangedAt { get; init; }
    public string? TcknProtected { get; init; }
    public DateTimeOffset? TcknChangedAt { get; init; }
    public bool WhatsAppConsent { get; init; }
    public DateTimeOffset? WhatsAppConsentChangedAt { get; init; }
    public bool SmsConsent { get; init; }
    public DateTimeOffset? SmsConsentChangedAt { get; init; }

    public bool IsBlacklisted { get; init; }
    public string? BlacklistReason { get; init; }
    public DateTimeOffset? BlacklistedAt { get; init; }
    public DateTimeOffset? BlacklistChangedAt { get; init; }

    public string? Notes { get; init; }
    public DateTimeOffset? NotesChangedAt { get; init; }

    public string? InvoiceTitle { get; init; }
    public string? InvoiceTaxNumberProtected { get; init; }
    public string? InvoiceTaxOffice { get; init; }
    public bool? InvoiceEInvoiceDeclared { get; init; }
    public bool? InvoiceAddressSameAsShipping { get; init; }
    public string? InvoiceCity { get; init; }
    public string? InvoiceDistrict { get; init; }
    public string? InvoiceAddress { get; init; }
    public DateTimeOffset? InvoiceChangedAt { get; init; }

    public static CustomerSyncFields From(WpfCustomerProjection p) => new()
    {
        FullName = p.FullName, FullNameChangedAt = p.FullNameChangedAt,
        DisplayName = p.DisplayName, DisplayNameChangedAt = p.DisplayNameChangedAt,
        GroupId = p.GroupId, GroupIdChangedAt = p.GroupIdChangedAt,
        Address = p.Address, City = p.City, District = p.District, AddressChangedAt = p.AddressChangedAt,
        RecipientPaysActive = p.RecipientPaysActive, RecipientPaysChangedAt = p.RecipientPaysChangedAt,
        Phone = p.Phone, PhoneChangedAt = p.PhoneChangedAt,
        Email = p.Email, EmailChangedAt = p.EmailChangedAt,
        TcknProtected = p.TcknProtected, TcknChangedAt = p.TcknChangedAt,
        WhatsAppConsent = p.WhatsAppConsent, WhatsAppConsentChangedAt = p.WhatsAppConsentChangedAt,
        SmsConsent = p.SmsConsent, SmsConsentChangedAt = p.SmsConsentChangedAt,
        IsBlacklisted = p.IsBlacklisted, BlacklistReason = p.BlacklistReason,
        BlacklistedAt = p.BlacklistedAt, BlacklistChangedAt = p.BlacklistChangedAt,
        Notes = p.Notes, NotesChangedAt = p.NotesChangedAt,
        InvoiceTitle = p.InvoiceTitle, InvoiceTaxNumberProtected = p.InvoiceTaxNumberProtected,
        InvoiceTaxOffice = p.InvoiceTaxOffice, InvoiceEInvoiceDeclared = p.InvoiceEInvoiceDeclared,
        InvoiceAddressSameAsShipping = p.InvoiceAddressSameAsShipping,
        InvoiceCity = p.InvoiceCity, InvoiceDistrict = p.InvoiceDistrict, InvoiceAddress = p.InvoiceAddress,
        InvoiceChangedAt = p.InvoiceChangedAt,
    };

    /// <summary>Yalnız DAMGALI birimler (yayıncının kararı); damgasız birim —
    /// Shopper'ın açtığı kayıtta kişinin kendi beyanı — boş/false ve damgasız olur.
    /// Shopper akışları hiç damga yazmaz; damga yalnız yayıncı gönderiminden gelir.
    /// Boş/false ve damgasız birimi <see cref="CustomerFieldMerge.Apply"/> hiçbir
    /// hedefe yazmaz (doldurma kipi boş değerle doldurmaz). Damgasız fatura bloğu
    /// bütün boşalır: sekiz parça birlikte.</summary>
    public CustomerSyncFields StampedOnly() => this with
    {
        FullName = FullNameChangedAt is null ? null : FullName,
        DisplayName = DisplayNameChangedAt is null ? null : DisplayName,
        GroupId = GroupIdChangedAt is null ? null : GroupId,
        Address = AddressChangedAt is null ? null : Address,
        City = AddressChangedAt is null ? null : City,
        District = AddressChangedAt is null ? null : District,
        RecipientPaysActive = RecipientPaysChangedAt is not null && RecipientPaysActive,
        Phone = PhoneChangedAt is null ? null : Phone,
        Email = EmailChangedAt is null ? null : Email,
        TcknProtected = TcknChangedAt is null ? null : TcknProtected,
        WhatsAppConsent = WhatsAppConsentChangedAt is not null && WhatsAppConsent,
        SmsConsent = SmsConsentChangedAt is not null && SmsConsent,
        IsBlacklisted = BlacklistChangedAt is not null && IsBlacklisted,
        BlacklistReason = BlacklistChangedAt is null ? null : BlacklistReason,
        BlacklistedAt = BlacklistChangedAt is null ? null : BlacklistedAt,
        Notes = NotesChangedAt is null ? null : Notes,
        InvoiceTitle = InvoiceChangedAt is null ? null : InvoiceTitle,
        InvoiceTaxNumberProtected = InvoiceChangedAt is null ? null : InvoiceTaxNumberProtected,
        InvoiceTaxOffice = InvoiceChangedAt is null ? null : InvoiceTaxOffice,
        InvoiceEInvoiceDeclared = InvoiceChangedAt is null ? null : InvoiceEInvoiceDeclared,
        InvoiceAddressSameAsShipping = InvoiceChangedAt is null ? null : InvoiceAddressSameAsShipping,
        InvoiceCity = InvoiceChangedAt is null ? null : InvoiceCity,
        InvoiceDistrict = InvoiceChangedAt is null ? null : InvoiceDistrict,
        InvoiceAddress = InvoiceChangedAt is null ? null : InvoiceAddress,
    };

    /// <summary>ScrubPersonal'ın boşalttığı birimler (ad, takma ad, adres bloğu,
    /// telefon, e-posta, TCKN, izinler, fatura bloğu) çıkarılır: silinmiş
    /// kaynaktaki "damgalı boş" bunlarda bilinçli silme değildir, hedefin
    /// verisini silmemeli. Kalan: GroupId, alıcı ödemeli, kara liste bloğu,
    /// notlar (bkz. <see cref="WpfCustomerProjection.ScrubPersonal"/> — aynı liste).</summary>
    public CustomerSyncFields WithoutScrubbedUnits() => this with
    {
        FullName = null, FullNameChangedAt = null,
        DisplayName = null, DisplayNameChangedAt = null,
        Address = null, City = null, District = null, AddressChangedAt = null,
        Phone = null, PhoneChangedAt = null,
        Email = null, EmailChangedAt = null,
        TcknProtected = null, TcknChangedAt = null,
        WhatsAppConsent = false, WhatsAppConsentChangedAt = null,
        SmsConsent = false, SmsConsentChangedAt = null,
        InvoiceTitle = null, InvoiceTaxNumberProtected = null, InvoiceTaxOffice = null,
        InvoiceEInvoiceDeclared = null, InvoiceAddressSameAsShipping = null,
        InvoiceCity = null, InvoiceDistrict = null, InvoiceAddress = null, InvoiceChangedAt = null,
    };

    /// <summary>Seçilen birimlerin değeri VE damgası boşalır (yazım düzeltme spec 2026-12-22 §7). Boş ve damgasız
    /// birimi <see cref="CustomerFieldMerge.Apply"/> hiçbir hedefe yazmaz: damga kuralı damga ister, doldurma kipi boş
    /// değerle doldurmaz. Böylece çıkarılan birim, kaynağın damgası daha yeni olsa da hedefe geçmez; onu çağıran
    /// kendisi yazar. Kara listede bayrak da false olur (doldurma kipi yalnız "listede"yi taşır).
    /// <see cref="CustomerFieldUnits.DisplayName"/>'i <see cref="CustomerFieldUnits.FullName"/> olmadan çıkarmak, FullName
    /// doldurma kipinin takma ad tanımasını da kapatır (gelen görünen ad takma ad sinyali olarak okunmaz).</summary>
    public CustomerSyncFields Without(CustomerFieldUnits units)
    {
        var f = this;
        if (units.HasFlag(CustomerFieldUnits.DisplayName)) f = f with { DisplayName = null, DisplayNameChangedAt = null };
        if (units.HasFlag(CustomerFieldUnits.FullName)) f = f with { FullName = null, FullNameChangedAt = null };
        if (units.HasFlag(CustomerFieldUnits.GroupId)) f = f with { GroupId = null, GroupIdChangedAt = null };
        if (units.HasFlag(CustomerFieldUnits.Address))
            f = f with { Address = null, City = null, District = null, AddressChangedAt = null };
        if (units.HasFlag(CustomerFieldUnits.Phone)) f = f with { Phone = null, PhoneChangedAt = null };
        if (units.HasFlag(CustomerFieldUnits.Email)) f = f with { Email = null, EmailChangedAt = null };
        if (units.HasFlag(CustomerFieldUnits.Tckn)) f = f with { TcknProtected = null, TcknChangedAt = null };
        if (units.HasFlag(CustomerFieldUnits.Blacklist))
            f = f with { IsBlacklisted = false, BlacklistReason = null, BlacklistedAt = null, BlacklistChangedAt = null };
        if (units.HasFlag(CustomerFieldUnits.Notes)) f = f with { Notes = null, NotesChangedAt = null };
        if (units.HasFlag(CustomerFieldUnits.Invoice))
            f = f with
            {
                InvoiceTitle = null, InvoiceTaxNumberProtected = null, InvoiceTaxOffice = null,
                InvoiceEInvoiceDeclared = null, InvoiceAddressSameAsShipping = null,
                InvoiceCity = null, InvoiceDistrict = null, InvoiceAddress = null, InvoiceChangedAt = null,
            };
        return f;
    }
}
