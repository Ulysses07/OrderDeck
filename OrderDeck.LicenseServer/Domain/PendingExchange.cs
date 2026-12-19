using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Services.Returns;

namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Bekleyen değişim notu (iade planı 2026-12-16 G10; değişim v1 = iade + not). Dönen ürün iade gibi işlenir; istenen
/// varyant yalnız bu nottur: stok hareketi, satış engeli ya da sayım girdisi üretmez, panelde "ayrılmış: N" olarak
/// sayılır. Sahip yeni bedeni olağan satış olarak yazar ve notu elle kapatır; satış notu aramaz, not satış aramaz.
/// Anahtar <c>(LicenseId, Id)</c>; kaynak sipariş başına tek not. Hedef kimliği, beden ve renk kayıt anındaki
/// değerleriyle saklanır; katalog bağı (yabancı anahtar) yoktur, ürün silme ve pasifleştirme davranışı değişmez.
/// </summary>
public sealed class PendingExchange
{
    public Guid LicenseId { get; set; }
    public Guid Id { get; set; }

    /// <summary>Notu açan paket (aynı lisans).</summary>
    public Guid BatchId { get; set; }

    /// <summary>Dönen sipariş (aynı lisans); sipariş başına tek not.</summary>
    public Guid SourceOrderId { get; set; }

    /// <summary>Asıl müşteri.</summary>
    public Guid WpfCustomerId { get; set; }

    /// <summary>İstenen ürün; kayıt anındaki değer.</summary>
    public Guid ProductId { get; set; }

    /// <summary>İstenen varyant; kayıt anındaki değer.</summary>
    public Guid ProductVariantId { get; set; }

    /// <summary>İstenen bedenin kayıt anındaki metni.</summary>
    public string? Size { get; set; }

    /// <summary>İstenen rengin kayıt anındaki metni.</summary>
    public string? Color { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Başlangıçta <see cref="PendingExchangeStatus.Open"/>; iki son karardan biriyle bir kez kapanır.
    /// Eşzamanlılık jetonudur: aynı notu iki karar yazamaz.</summary>
    public PendingExchangeStatus Status { get; set; }

    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>Notu kapatan eleman; sahip kapattıysa boş.</summary>
    public Guid? ClosedByOperatorId { get; set; }
}

/// <summary>
/// Bekleyen değişim notunun durumu. Telde yalnız tanımlı adlarıyla metin olarak geçer. Kolon <c>tinyint</c>; değerler
/// kalıcıdır, değişmez.
/// </summary>
[JsonConverter(typeof(ReturnEnumJsonConverter<PendingExchangeStatus>))]
public enum PendingExchangeStatus : byte
{
    /// <summary>Bekliyor; panelde "ayrılmış" sayısına girer.</summary>
    Open = 0,

    /// <summary>"Gönderildi": yeni beden müşteriye çıktı.</summary>
    Dispatched = 1,

    /// <summary>"İptal": değişim yapılmayacak.</summary>
    Cancelled = 2,
}
