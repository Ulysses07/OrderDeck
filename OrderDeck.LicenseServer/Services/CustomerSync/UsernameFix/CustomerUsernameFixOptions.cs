namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin kapatma anahtarı (spec 2026-12-22 §17). Bölüm <c>CustomerUsernameFix</c>, compose'da ortam
/// değişkeni <c>CustomerUsernameFix__Enabled</c>; okuyanlar <c>IOptionsMonitor</c> ile her istekte okur.
/// </summary>
public sealed class CustomerUsernameFixOptions
{
    public const string Section = "CustomerUsernameFix";

    /// <summary>Varsayılan kapalı. Yalnız panelin aday arama, önizleme ve uygulama uçlarını açar; kapalıyken onlar 404
    /// döner ve kartta düzeltme girişi çıkmaz. Takma ad bakışı (form, senkron itişi, Shopper), kartın "eski yazım"
    /// satırı ve çakışma uyarısı, Kaldır ve kimlik kuralı anahtardan bağımsızdır (§9): kapatmak yapılmış düzeltmeleri
    /// ve var olan takma adları durdurmaz.</summary>
    public bool Enabled { get; set; }
}
