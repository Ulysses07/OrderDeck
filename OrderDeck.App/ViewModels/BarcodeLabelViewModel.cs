using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using OrderDeck.Core.Catalog;
using OrderDeck.Labeling;

namespace OrderDeck.App.ViewModels;

/// <summary>
/// "Etiket bas" çekmecesi. Kartta AÇIK olan ürünün etiket satırlarını
/// listeler, operatör hangilerini kaç kez basacağını seçer.
///
/// <para><b>Ürün etiketi önde:</b> çözümde
/// <see cref="BroadcastCodeResolution.ProductBarcode"/> varsa ilk satır ürün
/// etiketidir ve SEÇİLİ gelir; ardından beden satırları seçilmemiş gelir.
/// Eksensiz üründe otomatik varyant satırı o zaman hiç gösterilmez: aynı
/// ürünün adsız ikinci etiketi olurdu. Numara yoksa (bayrak kapalı, eski
/// sunucu, numara henüz yok) bugünkü davranış: bütün beden satırları seçili.
/// Çekmece depoya gitmez, numarayı ve kodu çözümden okur.</para>
///
/// <para><b>Yazıcıya dokunmuyor:</b> yalnız <see cref="BuildLabels"/> ile
/// yükü hazırlıyor. Basma, çekmecenin arkasındaki kod-behind'de
/// <c>BarcodeLabelPrinter</c> ile yapılıyor — böylece bu sınıf
/// <c>System.Drawing.Printing</c>'e ve Windows'a bağlanmadan test edilebiliyor.</para>
/// </summary>
public sealed partial class BarcodeLabelViewModel : ObservableObject
{
    /// <summary>
    /// Yayın kodunu büyütmek için: Türkçe kural harfi korur ("iğne" →
    /// "İĞNE", "Ateş" → "ATEŞ"); <c>CodeNormalized</c> gibi katlamaz.
    /// </summary>
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public ObservableCollection<BarcodeLabelRow> Rows { get; } = new();

    [ObservableProperty]
    private string _productName = string.Empty;

    /// <summary>Etiket başına kopya. 1: operatör çoğunlukla tek parça etiketliyor.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPrint))]
    private int _copies = 1;

    /// <summary>
    /// <c>Copies > 0</c> da şart: kutu serbest metin ve operatör "0" yazabiliyor.
    /// Yazdırmayı orada engellemezsek iş <c>BarcodeLabelDocument.Build</c>'a
    /// gider, oradan gelen <see cref="System.ArgumentOutOfRangeException"/>
    /// mesajı .NET'in İNGİLİZCE metnidir ve Türkçe arayüzde operatöre hiçbir
    /// şey anlatmaz. Düğmeyi kapatmak hatayı hiç doğurmuyor.
    /// </summary>
    public bool CanPrint => Copies > 0 && Rows.Any(r => r.IsSelected);

    public void Load(BroadcastCodeResolution? resolution)
    {
        // Temizlik şart: aynı görünüm modeli ikinci bir ürünle yüklenirse
        // önceki ürünün satırları kalır ve operatör YANLIŞ ürüne etiket basar
        // — çıktı gözle kusursuz göründüğü için hata rafta anlaşılır.
        Rows.Clear();
        ProductName = resolution?.Product.Name ?? string.Empty;
        if (resolution is null) return;

        var hasProductRow = !string.IsNullOrWhiteSpace(resolution.ProductBarcode);
        if (hasProductRow)
        {
            // Değer çözümün satıcı değeri: kartın " · Kırmızı" ekiyle aynı
            // kaynak. Kod çözümün kartı açtığı kod, panelde yazıldığı gibi,
            // yalnız büyük harfle. Okutmada bu hedefin güncel kodudur; kutuya
            // emekli bir kod elle yazıldıysa o koddur (rezerve kalır, aynı
            // ürünü açar).
            var display = string.IsNullOrWhiteSpace(resolution.SellerAxisValue)
                ? "Ürün etiketi"
                : $"Ürün etiketi · {resolution.SellerAxisValue.Trim()}";
            AddRow(new BarcodeLabelRow(resolution.ProductBarcode!, display, isSelected: true,
                broadcastCode: resolution.Code.Trim().ToUpper(Tr)));
        }

        // Ürün satırı varken eksensiz üründe otomatik varyant satırı yok:
        // aynı ürünün adsız ikinci etiketi olurdu. Eski otomatik numara
        // okutulunca yine çalışır; yalnız çekmece onu listelemez.
        if (!hasProductRow || resolution.HasAnyAxis)
        {
            foreach (var v in resolution.Variants)
            {
                // Barkodsuz varyant sunucuda var olamaz; yine de replikada bayat
                // bir satır olabilir (senkron turu gelmemiş). Basılamayanı
                // listeye almıyoruz — boş barkodla etiket basmak okunamayan
                // bir çıktı üretirdi.
                if (string.IsNullOrWhiteSpace(v.Barcode)) continue;
                AddRow(new BarcodeLabelRow(v.Barcode!, Describe(v), isSelected: !hasProductRow));
            }
        }

        OnPropertyChanged(nameof(CanPrint));
    }

    /// <summary>
    /// Ürün etiketinde basılacak ikinci satır yayın kodudur; görünen yazı
    /// ("Ürün etiketi · Kırmızı") basılmaz. Beden etiketi bugünkü gibi.
    /// </summary>
    public IReadOnlyList<BarcodeLabelDocument.Label> BuildLabels() =>
        Rows.Where(r => r.IsSelected)
            .Select(r => new BarcodeLabelDocument.Label(
                r.Barcode, ProductName, r.BroadcastCode is null ? r.Display : string.Empty, r.BroadcastCode))
            .ToList();

    private void AddRow(BarcodeLabelRow row)
    {
        row.PropertyChanged += (_, _) => OnPropertyChanged(nameof(CanPrint));
        Rows.Add(row);
    }

    private static string Describe(CatalogVariant v)
    {
        var parts = new[] { v.Axis1Value, v.Axis2Value }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!.Trim());
        return string.Join(" · ", parts);
    }
}

public sealed partial class BarcodeLabelRow : ObservableObject
{
    public BarcodeLabelRow(string barcode, string display, bool isSelected = true, string? broadcastCode = null)
    {
        Barcode = barcode;
        Display = display;
        _isSelected = isSelected;
        BroadcastCode = broadcastCode;
    }

    public string Barcode { get; }
    public string Display { get; }

    /// <summary>
    /// Doluysa satır ürün etiketidir: basılacak ikinci satır bu kod,
    /// <see cref="Display"/> basılmaz.
    /// </summary>
    public string? BroadcastCode { get; }

    /// <summary>
    /// Başlangıcı yapıcıdan. Ürün etiketi yoksa bütün satırlar seçili
    /// (operatör çoğunlukla hepsini basıyor); ürün etiketi varsa yalnız o
    /// seçili, beden satırları seçilmemiş gelir.
    /// </summary>
    [ObservableProperty]
    private bool _isSelected;
}
