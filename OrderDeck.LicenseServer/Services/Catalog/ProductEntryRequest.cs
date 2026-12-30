using System.Text.Json.Serialization;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// <c>POST /api/panel/products/complete</c> gövdesi: yeni kartın tamamı tek istekte (tasarım §6.1.2).
///
/// <para>Kayıt tipinde <c>MaxLength</c>/<c>Range</c> özniteliği bilerek yok: öznitelik reddi <c>detail</c>'siz 400
/// döner ve panelde genel metne düşer. Bütün sınırlar <see cref="ProductEntryRules.Validate"/>'te, Türkçe
/// <c>detail</c> ve <c>field</c> ile.</para>
///
/// <para><see cref="Cost"/>, <see cref="Quantity"/> ve <see cref="BroadcastCode"/> kurucu parametresi değil,
/// bilerek: kurucuda eksik alan ile açık <c>null</c> aynı değere düşer. JSON çözücü bu özellikleri yalnız alan
/// gövdede varsa atar; <c>…Specified</c> bayrağı o anda dolar. Yetki alanın varlığına bakar (null dahil, §6.1.3),
/// değerine değil.</para>
/// </summary>
public sealed record CompleteProductRequest
{
    private readonly decimal? _cost;
    private readonly int? _quantity;
    private readonly string? _code;

    /// <summary>Yeni kartın kimliği; aynı zamanda istek kimliği ve fotoğraf öneki (§6.1.5, §6.1.10).</summary>
    public Guid? ProductId { get; init; }

    public string? Name { get; init; }

    public decimal? DefaultPrice { get; init; }

    /// <summary>Alış maliyeti. Alan varsa (null dahil) Raporlar ister.</summary>
    public decimal? Cost
    {
        get => _cost;
        init
        {
            _cost = value;
            CostSpecified = true;
        }
    }

    /// <summary>Gövdede <c>cost</c> alanı vardı (değer <c>null</c> olsa bile). JSON'dan okunmaz, dışarıdan atanamaz.</summary>
    [JsonIgnore]
    public bool CostSpecified { get; private init; }

    public Guid? CategoryId { get; init; }

    public string? ShelfLocation { get; init; }

    /// <summary>Zorunlu: bedenli mi bedensiz mi, açıkça.</summary>
    public bool? HasSizes { get; init; }

    /// <summary>Yalnız <see cref="HasSizes"/> = <c>true</c> iken; form sırasıyla.</summary>
    public List<CompleteProductSize?>? Sizes { get; init; }

    /// <summary>Yalnız bedensiz kartın tek adedi. Alan varsa (null dahil) Stok ister.</summary>
    public int? Quantity
    {
        get => _quantity;
        init
        {
            _quantity = value;
            QuantitySpecified = true;
        }
    }

    /// <summary>Gövdede <c>quantity</c> alanı vardı (değer <c>null</c> olsa bile).</summary>
    [JsonIgnore]
    public bool QuantitySpecified { get; private init; }

    /// <summary>Yayın kodu; yok ya da null: kodsuz kart. Alan varsa (null dahil) Stok ister.</summary>
    public string? BroadcastCode
    {
        get => _code;
        init
        {
            _code = value;
            BroadcastCodeSpecified = true;
        }
    }

    /// <summary>Gövdede <c>broadcastCode</c> alanı vardı (değer <c>null</c> olsa bile).</summary>
    [JsonIgnore]
    public bool BroadcastCodeSpecified { get; private init; }

    /// <summary>En çok 4 öğe; sıra ekrandaki sıra, ilk öğe kapak.</summary>
    public List<CompleteProductPhoto?>? Photos { get; init; }
}

/// <summary>Bir beden satırı: değer ve isteğe bağlı ilk adet.</summary>
public sealed record CompleteProductSize
{
    private readonly int? _quantity;

    public string? Value { get; init; }

    /// <summary>Bu bedenin ilk adedi. Alan varsa (null dahil) Stok ister.</summary>
    public int? Quantity
    {
        get => _quantity;
        init
        {
            _quantity = value;
            QuantitySpecified = true;
        }
    }

    /// <summary>Gövdede bu satırın <c>quantity</c> alanı vardı (değer <c>null</c> olsa bile).</summary>
    [JsonIgnore]
    public bool QuantitySpecified { get; private init; }
}

/// <summary>Kayıttan önce yüklenmiş bir fotoğraf: sunucunun verdiği anahtar (birebir) ve isteğe bağlı ölçüler.</summary>
public sealed record CompleteProductPhoto(string? ObjectKey, int? Width, int? Height);

/// <summary><c>POST /api/panel/products/complete/photo-upload-url</c> gövdesi (§6.1.2, §6.1.10).</summary>
public sealed record CompletePhotoUploadRequest(Guid? ProductId, string? ContentType, long? SizeBytes);

/// <summary>
/// Yeni uçların ret kaydı: ProblemDetails'in <c>status</c>, <c>title</c> (kod), <c>detail</c> (sahibin dilinde
/// Türkçe cümle) ve uzantı <c>field</c> (alan yolu, ör. <c>sizes[2].quantity</c>) değerleri (§6.1.11).
/// </summary>
public sealed record ProductEntryRejection(int Status, string Title, string Detail, string? Field = null);
