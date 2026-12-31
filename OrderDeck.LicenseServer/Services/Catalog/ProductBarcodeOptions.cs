namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Ürün barkodunun görünürlük bayrağı (tasarım §5.5). Bölüm <c>ProductBarcodes</c>; compose'da ortam değişkeni
/// <c>ProductBarcodes__Enabled</c>, varsayılan kapalı. Kapalıyken numaralar yine verilir, aramalar onları tanır, onarım
/// işi çalışır; yalnız üç alan (panel ürün yanıtı, masaüstü çekmesi, iade satırı) telde yoktur. Açmak sahibin kararıdır:
/// yayın penceresi dışında ve her lisansın etkin cihazları bu işi taşıyan masaüstü sürümündeyken.
/// <para>Bağlama hoşgörülü (kayıt formu anahtarının kalıbı, <c>IntakeFormOptions</c>): değer yalnız <c>bool.TryParse</c>
/// tutarsa kullanılır, okunamayan değer (ör. "evet", "1") kapalı sayılır ve açılışta bir kez uyarılır. Bağlayıcı böyle bir
/// değerde her okumada atar; bayrak her ürün yanıtında okunduğu için katalog bütünüyle 500'e düşerdi. Bölüm bağlayıcıyla
/// bağlanmaz: özellik Program.cs'teki Configure'da elle okunur. Bayrak ortam değişkenidir, <c>IOptions</c> yeter: değişim
/// kapsayıcı yeniden başlatılınca okunur.</para>
/// </summary>
public sealed class ProductBarcodeOptions
{
    public const string Section = "ProductBarcodes";

    /// <summary>Anahtarın yapılandırma yolu (ortamda <c>ProductBarcodes__Enabled</c>).</summary>
    public const string EnabledKey = Section + ":" + nameof(Enabled);

    /// <summary>Açıkken panel ürün yanıtı ve masaüstü çekmesi <c>productBarcodes</c>'u (her zaman dizi, boş olabilir),
    /// iade satırı <c>productBarcode</c>'u taşır. Kapalıyken üç alan telde yoktur.</summary>
    public bool Enabled { get; set; }

    /// <summary>Anahtarın hoşgörülü okunuşu: yalnız <c>bool.TryParse</c>'ın <c>true</c> okuduğu değer (harf duyarsız) açar;
    /// yok, boş ya da okunamayan değer kapalıdır, atmaz.</summary>
    public static bool ReadEnabled(string? raw) => bool.TryParse(raw, out var enabled) && enabled;

    /// <summary>Değer yazılmış ama <c>true</c>/<c>false</c> değil: kapalı sayılır, açılışta uyarılır. Yok ya da boş değer
    /// belgelenmiş varsayılandır (kapalı), uyarı gerektirmez.</summary>
    public static bool IsUnreadable(string? raw) => !string.IsNullOrWhiteSpace(raw) && !bool.TryParse(raw, out _);
}
