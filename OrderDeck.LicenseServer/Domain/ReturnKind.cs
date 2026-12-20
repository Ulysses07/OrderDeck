using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Services.Returns;

namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// İade paketindeki bir satırın türü (iade ve değişim tasarımı 2026-12-16 §3.2, 16.12 akşam revizyonu). Telde yalnız
/// <c>Refund</c>, <c>Exchange</c> ve <c>Damaged</c> metinlerinden biri olarak geçer; sayı ya da başka yazım reddedilir.
/// Kolon <c>tinyint</c>; değerler kalıcıdır, değişmez.
/// </summary>
[JsonConverter(typeof(ReturnEnumJsonConverter<ReturnKind>))]
public enum ReturnKind : byte
{
    /// <summary>Ürün sağlam döndü; stok +1, ödenmiş tutar alacak olur.</summary>
    Refund = 0,

    /// <summary>Değişim v1 = iade + not: dönen ürün iade gibi işlenir, istenen varyant yalnız bekleyen not olur.
    /// Alacağı aynı iadeninkidir.</summary>
    Exchange = 1,

    /// <summary>Ürün hasarlı döndü; stok artmaz, fire yazılır. Alacak yalnız "Para iade edilsin mi?" yanıtı
    /// Evet ise doğar.</summary>
    Damaged = 2,
}
