using System.Text.Json;
using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// <see cref="ReturnPricing.Calculate"/> girdisi: paketin bir satırı. <paramref name="EligibleAmount"/> siparişin
/// güncel fiyatıdır (iptalli satırda 0 ₺). <paramref name="RefundDamaged"/> yalnız
/// <see cref="ReturnKind.Damaged"/> satırın "Para iade edilsin mi?" yanıtıdır, diğer türlerde boştur.
/// </summary>
public sealed record PricedReturnLine(ReturnKind Kind, bool Cancelled, bool? RefundDamaged, decimal EligibleAmount);

/// <summary>
/// Paketin iade alacağı: <paramref name="Original"/> alacağa katılan satırların toplamı, <paramref name="ReturnFee"/>
/// paket başına bir kez düşülen dönüş kargo ücreti, <paramref name="Credit"/> bakiyeye yazılacak tutar.
/// </summary>
public sealed record ReturnTotals(decimal Original, decimal ReturnFee, decimal Credit);

/// <summary>
/// İade ekranının müşteri araması (<c>POST /api/panel/returns/search</c>). Arama metni gövdede gider, adrese ve
/// günlüğe yazılmaz.
/// </summary>
public sealed record ReturnSearchRequest(string Query);

/// <summary>
/// İade aramasının bir sonucu: çözülmüş lisanstaki kişinin temsil satırının kimliği, gösterilecek adı ve kullanıcı adı
/// (birleşik müşteri spec'i 2026-12-21 §6: kişi başına tek satır). <paramref name="MemberCount"/> kişinin birden çok
/// hesabı varsa hesap sayısı, değilse boş (telde yok). Telefon, ödeme ve bakiye taşımaz.
/// </summary>
public sealed record ReturnCustomerDto(Guid CustomerId, string Name, string? Username,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Handle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Platform = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MemberCount = null);

/// <summary>
/// Değişimde seçilebilecek hedef: aynı lisansta arşivlenmemiş aynı ürünün etkin, siparişinkinden farklı varyantı.
/// Beden ve renk eksen rolünden gelir (izleyici ekseni beden, satıcı ekseni renk).
/// </summary>
public sealed record VariantOptionDto(Guid Id, string? Size, string? Color);

/// <summary>
/// İade edilebilir bir satır (<see cref="ReturnEligibility.Allows"/>). <paramref name="Version"/> siparişin
/// <c>SyncVersion</c>'ıdır, kayıtta aynen geri gönderilir. <paramref name="EligibleAmount"/> güncel sipariş
/// fiyatıdır (iptalli satırda 0 ₺). <paramref name="Cancelled"/> kargodan sonra iptal edilmiş satırdır: teslim
/// alınır, alacak 0 ₺. <paramref name="Variants"/> boşsa yalnız değişim yapılamaz. <paramref name="Handle"/> kişinin
/// birden çok hesabı varsa siparişin sahibi hesabın tanıtıcısı (silinmiş hesapta "(silinmiş hesap)"), değilse boş
/// (telde yok; birleşik müşteri spec'i 2026-12-21 §6). <paramref name="ProductBarcode"/> siparişin ürününün ve
/// varyantının satıcı değerinin canlı hedefinin ürün barkodudur (<c>ProductBarcodeRules.Live</c>):
/// satıcı ekseni yoksa ürünün <c>''</c> hedefi, satıcı eksenli üründe varyant bağı yoksa boş. Numara yoksa ya da
/// <c>ProductBarcodes:Enabled</c> kapalıysa telde yoktur (ürün barkodu tasarımı §5.5–§5.6).
/// </summary>
public sealed record ReturnOrderDto(
    Guid OrderId,
    int Version,
    string? Code,
    decimal Price,
    DateTimeOffset? ShippedAt,
    string? PhotoUrl,
    string? Size,
    string? Color,
    string? Barcode,
    bool Cancelled,
    decimal EligibleAmount,
    VariantOptionDto[] Variants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Handle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProductBarcode = null);

/// <summary>
/// İade ekranının seçenekleri (<c>GET /api/panel/returns/customers/{id}/orders</c>). <paramref name="Fee"/> lisansın
/// düzenlenebilir dönüş ücreti (kargo ayarındaki ücret; ayar yoksa boş), <paramref name="SettingsVersion"/> o ayarın
/// sürümü (satır yoksa 0). <paramref name="CustomerId"/> bu lisanstaki kişinin silinmemiş temsil satırıdır (kişiyi
/// tanıtır; kayıtta paketin çapası da odur, birleşik müşteri spec'i 2026-12-21 §7.3). Sipariş kalmasa da kayıp paket
/// aynı müşteri üzerinden sorgulanabilir.
/// </summary>
public sealed record ReturnOptionsDto(decimal? Fee, int SettingsVersion, ReturnOrderDto[] Orders,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CustomerId = null);

/// <summary>
/// Bekleyen değişim notunu elle kapatma (<c>POST /api/panel/returns/pending-exchanges/{id}/close</c>). Durum telde
/// metindir; yalnız <see cref="PendingExchangeStatus.Dispatched"/> ("Gönderildi") ve
/// <see cref="PendingExchangeStatus.Cancelled"/> ("İptal") kabul edilir.
/// </summary>
public sealed record CloseExchangeRequest(PendingExchangeStatus Status);

/// <summary>
/// Açık bir değişim notu (<c>GET /api/panel/returns/pending-exchanges</c>). <paramref name="CustomerId"/> ve
/// <paramref name="Name"/> asıl müşterinindir; <paramref name="Code"/> dönen satırın kodu (kodsuz satırda boş metin).
/// Hedef varyant, beden ve renk kayıt anındaki değerlerdir; varyant sonradan pasifleşse ya da değişse de aynı kalır.
/// Telefon, tutar ve kaynak satışın kimliği taşınmaz.
/// </summary>
public sealed record PendingExchangeDto(
    Guid Id,
    Guid CustomerId,
    string Name,
    string Code,
    Guid ProductVariantId,
    string? Size,
    string? Color,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Platform = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Handle = null);

/// <summary>
/// Açık notların bir sayfası, <c>(CreatedAt, Id)</c> artan sırada. Devamı varsa <paramref name="NextAt"/> ve
/// <paramref name="NextId"/> son dönen notun iki değeridir ve birlikte dolar; sonraki istekte <c>afterAt</c> ve
/// <c>afterId</c> olarak aynen geri gönderilir. Son sayfada ikisi de boştur.
/// </summary>
public sealed record PendingExchangePage(PendingExchangeDto[] Items, DateTimeOffset? NextAt, Guid? NextId);

/// <summary>
/// İade paketinin bir satırı (<c>POST /api/panel/returns</c>). <paramref name="Version"/> listede okunan
/// <c>SyncVersion</c>'dır. <paramref name="RefundDamaged"/> yalnız <see cref="ReturnKind.Damaged"/>, <paramref name="NewVariantId"/>
/// yalnız <see cref="ReturnKind.Exchange"/> satırında doludur. Fiyat, stok miktarı ve istek kimliği istemciden alınmaz.
/// </summary>
public sealed record ReturnLineRequest(Guid OrderId, int Version, [property: JsonRequired] ReturnKind Kind, bool? RefundDamaged, Guid? NewVariantId);

/// <summary>
/// İade paketini kaydetme isteği (iade planı G28). <paramref name="BatchId"/> istemcinin ürettiği paket kimliğidir; yanıt
/// kaybında aynı kimlikle sonuç okunur, ikinci kayıt reddedilir. <paramref name="CustomerId"/> asıl müşteri ya da birleşmiş
/// kopyası olabilir. <paramref name="OurFault"/> ("Hata bizden mi?") zorunludur. <paramref name="ShippingFee"/> lisans
/// ayarından gelen düzenlenebilir dönüş ücretidir; <paramref name="SettingsVersion"/> o ayarın listede okunan sürümüdür.
/// Boş ücret "ücret yok" demek değildir: hata müşterideyken sunucunun kilit altında yeniden hesapladığı matrah 0'dan
/// büyükse paket 400 <see cref="ReturnPricing.CodeInvalidFee"/> ile reddedilir (form korunur), sessizce ücretsiz
/// kaydedilmez. Panel boş ücreti yalnız kendi tahmini matrahı 0 iken gönderir.
/// </summary>
public sealed record SaveReturnRequest(
    Guid BatchId,
    Guid CustomerId,
    ReturnLineRequest[] Lines,
    bool? OurFault,
    decimal? ShippingFee,
    int SettingsVersion);

/// <summary>
/// Paketin kayıt anındaki stok özeti: bu paketin kaynak satırları için aynı yazımda eklenen hareketlerin net adet farkı
/// (<paramref name="StockDelta"/>), miktarı 0 olan (<paramref name="WasteZeroCount"/>) ve −1 olan
/// (<paramref name="WasteMinusOneCount"/>) <c>Waste</c> hareketlerinin sayısı. Önceki telafi, başka siparişlerin farkları
/// ve notlar girmez.
/// </summary>
public sealed record ReturnStockSummary(int StockDelta, int WasteZeroCount, int WasteMinusOneCount);

/// <summary>
/// Kaydedilmiş paketin sonucu: kayıt anındaki tutarlar, stok özeti, oluşturulan not kimlikleri (boş olabilir, null
/// olmaz), sabit mesaj metni ve gönderim durumu (<see cref="ReturnMessageStatus"/> adı; mesajsız pakette ikisi de boş).
/// </summary>
public sealed record ReturnResultDto(
    Guid BatchId,
    ReturnTotals Totals,
    ReturnStockSummary StockSummary,
    Guid[] ExchangeNoteIds,
    string? Message,
    string? MessageStatus);

/// <summary>
/// İade isteği biçim ya da tutar kuralına uymuyor (uçta 400). <see cref="Code"/> telde problem başlığıdır.
/// </summary>
public sealed class InvalidReturnException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>
/// İade paketi güncel durumla çatışıyor (uçta 409): satır zaten işlenmiş, sürüm ya da ayar bayat, satır artık uygun
/// değil, kesin yedeğin ürün bağı doğrulanamadı, değişim hedefi uygun değil, paket zaten kayıtlı, iade kuralı kapalı ya
/// da ürün yapısı meşgul. Hiçbir şey yazılmamıştır; çoğu durumda istemci listeyi yenileyip yeniden dener.
/// <see cref="Code"/> telde problem başlığıdır.
/// </summary>
public sealed class ReturnConflictException(string code, string? message = null) : Exception(message ?? code)
{
    public string Code { get; } = code;
}

/// <summary>
/// İade türlerini telde yalnız tanımlı adlarıyla (büyük-küçük harf birebir) yazar ve okur. Sayı, farklı yazım ya da
/// tanımsız değer <see cref="JsonException"/> verir. Sunucuda genel enum dönüştürücüsü olmadığı için türün üzerine
/// öznitelikle bağlanır.
/// </summary>
public sealed class ReturnEnumJsonConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String
            && reader.GetString() is { } text
            && Enum.GetNames<TEnum>().Contains(text, StringComparer.Ordinal))
        {
            return Enum.Parse<TEnum>(text);
        }

        throw new JsonException($"{typeof(TEnum).Name} yalnız tanımlı adlarından biri olabilir.");
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        if (!Enum.IsDefined(value))
            throw new JsonException($"{typeof(TEnum).Name} için tanımsız değer yazılamaz.");

        writer.WriteStringValue(value.ToString());
    }
}
