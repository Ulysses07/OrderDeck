using System.Text.Json;
using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// <see cref="ReturnPricing.Calculate"/> girdisi: paketin bir satırı. <paramref name="EligibleAmount"/> siparişin
/// kanıtlanmış ödemesinden gelen hak edilen tutardır (ödenmemiş satırda 0). <paramref name="RefundDamaged"/> yalnız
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
/// İade aramasının bir sonucu: çözülmüş lisanstaki asıl müşteri kaydının kimliği, gösterilecek adı ve kullanıcı adı.
/// Telefon, ödeme ve bakiye taşımaz.
/// </summary>
public sealed record ReturnCustomerDto(Guid CustomerId, string Name, string? Username);

/// <summary>
/// Değişimde seçilebilecek hedef: aynı lisansta arşivlenmemiş aynı ürünün etkin, siparişinkinden farklı varyantı.
/// Beden ve renk eksen rolünden gelir (izleyici ekseni beden, satıcı ekseni renk).
/// </summary>
public sealed record VariantOptionDto(Guid Id, string? Size, string? Color);

/// <summary>
/// İade edilebilir bir satır (<see cref="ReturnEligibility.Allows"/>). <paramref name="Version"/> siparişin
/// <c>SyncVersion</c>'ıdır, kayıtta aynen geri gönderilir. <paramref name="EligibleAmount"/> G08 matrahıdır (kanıtlanmış
/// ödeme; iptalli ve kanıtsız satırda 0). <paramref name="Cancelled"/> kargodan sonra iptal edilmiş satırdır: teslim
/// alınır, alacak 0 ₺. <paramref name="Variants"/> boşsa yalnız değişim yapılamaz.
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
    VariantOptionDto[] Variants);

/// <summary>
/// İade ekranının seçenekleri (<c>GET /api/panel/returns/customers/{id}/orders</c>). <paramref name="Fee"/> lisansın
/// düzenlenebilir dönüş ücreti (kargo ayarındaki ücret; ayar yoksa boş), <paramref name="SettingsVersion"/> o ayarın
/// sürümü (satır yoksa 0); ikisi kayıtta geri gönderilir.
/// </summary>
public sealed record ReturnOptionsDto(decimal? Fee, int SettingsVersion, ReturnOrderDto[] Orders);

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
    DateTimeOffset CreatedAt);

/// <summary>
/// Açık notların bir sayfası, <c>(CreatedAt, Id)</c> artan sırada. Devamı varsa <paramref name="NextAt"/> ve
/// <paramref name="NextId"/> son dönen notun iki değeridir ve birlikte dolar; sonraki istekte <c>afterAt</c> ve
/// <c>afterId</c> olarak aynen geri gönderilir. Son sayfada ikisi de boştur.
/// </summary>
public sealed record PendingExchangePage(PendingExchangeDto[] Items, DateTimeOffset? NextAt, Guid? NextId);

/// <summary>
/// İade isteği biçim ya da tutar kuralına uymuyor (uçta 400). <see cref="Code"/> telde problem başlığıdır.
/// </summary>
public sealed class InvalidReturnException(string code) : Exception(code)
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
