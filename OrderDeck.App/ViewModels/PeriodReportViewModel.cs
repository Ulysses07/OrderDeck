using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using ClosedXML.Excel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OrderDeck.Core;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage.Repositories;
using Microsoft.Win32;

namespace OrderDeck.App.ViewModels;

/// <summary>
/// Dönem raporu: seçilen tarih aralığında alışveriş yapan kişilerin listesi ve
/// muhasebenin entegratöre yükleyeceği e-Arşiv toplu fatura dosyası.
/// Yayın raporundan farkı, tek yayına değil takvim aralığına bakması.
/// </summary>
public sealed partial class PeriodReportViewModel : ViewModelBase
{
    private readonly LabelRepository _labels;
    private readonly AppSettings _settings;
    private readonly SettingsStore _settingsStore;

    [ObservableProperty] private DateTime _fromDate = FirstDayOfCurrentMonth();
    [ObservableProperty] private DateTime _toDate = FirstDayOfCurrentMonth().AddMonths(1).AddDays(-1);
    [ObservableProperty] private int _personCount;
    [ObservableProperty] private int _completeCount;
    [ObservableProperty] private int _orderCount;
    [ObservableProperty] private decimal _totalAmount;
    [ObservableProperty] private int _invoiceCount;
    [ObservableProperty] private bool _onlyInvoiceReady;

    // e-Fatura şablon alanları — ayarlardan yüklenir, dışa aktarımda geri yazılır.
    [ObservableProperty] private string _numberPrefix = "";
    [ObservableProperty] private string _nextNumberText = "";
    [ObservableProperty] private string _itemName = "";
    [ObservableProperty] private decimal _vatRate;

    /// <summary>Ekranda gösterilen kişi listesi — <see cref="OnlyInvoiceReady"/>
    /// filtresi uygulanmış hâli.</summary>
    public ObservableCollection<PeriodCustomerRow> People { get; } = new();

    private IReadOnlyList<PeriodAccountRow> _rawRows = Array.Empty<PeriodAccountRow>();
    private IReadOnlyList<PeriodCustomerRow> _allPeople = Array.Empty<PeriodCustomerRow>();
    private IReadOnlyList<PeriodInvoiceRow> _invoices = Array.Empty<PeriodInvoiceRow>();

    public int MissingCount => PersonCount - CompleteCount;

    public PeriodReportViewModel(LabelRepository labels, AppSettings settings, SettingsStore settingsStore)
    {
        _labels = labels;
        _settings = settings;
        _settingsStore = settingsStore;

        NumberPrefix = settings.EInvoice.NumberPrefix;
        NextNumberText = settings.EInvoice.NextNumber > 0
            ? settings.EInvoice.NextNumber.ToString()
            : "";
        ItemName = settings.EInvoice.ItemName;
        VatRate = settings.EInvoice.VatRate;
    }

    private static DateTime FirstDayOfCurrentMonth()
    {
        var now = DateTime.Today;
        return new DateTime(now.Year, now.Month, 1);
    }

    /// <summary>Yerel gün başlangıcını unix saniyeye çevirir. Etiket zaman
    /// damgaları UTC saniye; operatör ise takvim günü seçiyor.</summary>
    private static long ToUnix(DateTime localDay) =>
        new DateTimeOffset(DateTime.SpecifyKind(localDay, DateTimeKind.Local)).ToUnixTimeSeconds();

    [RelayCommand]
    private void Load()
    {
        // Aralık kullanıcıya gün bazında sorulur; sorgu [from, to) çalışır,
        // o yüzden bitiş gününün SONU = ertesi günün başlangıcı.
        // Şirket adına fatura (spec 2026-12-23 §8): blok kişi düzeyinde, kişinin dönemde etiketi olmayan satırlarından da.
        // Satırlar ve adaylar aynı görüntüden: arada senkronla değişen grup kişiyi bloksuz bırakmasın.
        var (rows, candidates) = _labels.GetPeriodReportSource(ToUnix(FromDate.Date), ToUnix(ToDate.Date.AddDays(1)));
        _rawRows = rows;
        var invoiceBlocks = PeriodReportBuilder.InvoicesByPerson(candidates);

        _allPeople = PeriodReportBuilder.Build(_rawRows, invoiceBlocks);
        _invoices = PeriodReportBuilder.BuildInvoices(_rawRows, invoiceBlocks);

        PersonCount = _allPeople.Count;
        CompleteCount = _allPeople.Count(p => p.HasInvoiceInfo);
        OrderCount = _allPeople.Sum(p => p.OrderCount);
        TotalAmount = _allPeople.Sum(p => p.TotalAmount);
        InvoiceCount = _invoices.Count;
        OnPropertyChanged(nameof(MissingCount));

        ApplyFilter();
    }

    partial void OnOnlyInvoiceReadyChanged(bool value) => ApplyFilter();

    private void ApplyFilter()
    {
        People.Clear();
        foreach (var p in OnlyInvoiceReady ? _allPeople.Where(p => p.HasInvoiceInfo) : _allPeople)
            People.Add(p);
    }

    [RelayCommand]
    private void ExportToExcel()
    {
        if (_allPeople.Count == 0)
        {
            MessageBox.Show("Aktarılacak kayıt yok. Önce raporu oluşturun.",
                "Dönem Raporu", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        long? startNumber = null;
        if (!string.IsNullOrWhiteSpace(NextNumberText))
        {
            if (!long.TryParse(NextNumberText.Trim(), out var parsed) || parsed < 0)
            {
                MessageBox.Show("Fatura başlangıç numarası sayı olmalı.",
                    "Geçersiz numara", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            startNumber = parsed;
        }

        var dlg = new SaveFileDialog
        {
            Filter = "Excel Workbook|*.xlsx",
            FileName = $"orderdeck-donem-{FromDate:yyyy-MM-dd}_{ToDate:yyyy-MM-dd}.xlsx",
            InitialDirectory = AppPaths.ReportsFolder
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            using var wb = new XLWorkbook();
            PeriodReportSheets.WriteInvoices(wb.Worksheets.Add("e-Fatura"), _invoices, new EInvoiceSheetOptions(
                NumberPrefix: NumberPrefix.Trim(),
                StartNumber: startNumber,
                NumberDigits: _settings.EInvoice.NumberDigits,
                DefaultTckn: _settings.EInvoice.DefaultTckn?.Trim() ?? "",
                ItemName: ItemName,
                VatRate: VatRate));
            PeriodReportSheets.WriteDetail(wb.Worksheets.Add("Detay"), _allPeople, _invoices.Count, FromDate, ToDate);
            wb.SaveAs(dlg.FileName);

            PersistEInvoiceSettings(startNumber);

            MessageBox.Show(
                $"Rapor kaydedildi:\n{dlg.FileName}\n\n" +
                $"e-Fatura satırı: {_invoices.Count}\n" +
                $"Bilgisi eksik olduğu için faturaya girmeyen kişi: {MissingCount}",
                "Başarılı", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Excel'e aktarma başarısız: {ex.Message}",
                "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Bir sonraki raporda kaldığı yerden devam edebilmek için önek,
    /// sayaç ve şablon sabitlerini kaydeder. Sayaç yalnızca gerçekten numara
    /// üretildiyse ilerletilir.</summary>
    private void PersistEInvoiceSettings(long? startNumber)
    {
        var prefix = NumberPrefix.Trim();

        // N04: canlı örnek anında etki için, disk Update ile — bütün-nesne
        // Save başka bileşenin bu arada yazdığı alanı (sync imleçleri) ezerdi.
        void Apply(AppSettings s)
        {
            s.EInvoice.NumberPrefix = prefix;
            s.EInvoice.ItemName = ItemName;
            s.EInvoice.VatRate = VatRate;
            if (prefix.Length > 0 && startNumber is long n && _invoices.Count > 0)
                s.EInvoice.NextNumber = n + _invoices.Count;
        }

        Apply(_settings);
        _settingsStore.Update(Apply);

        if (prefix.Length > 0 && startNumber is not null && _invoices.Count > 0)
            NextNumberText = _settings.EInvoice.NextNumber.ToString();
    }
}

/// <summary>
/// e-Arşiv toplu yükleme şablonunun sütun düzeni. Başlık metinleri ve sıra
/// muhasebenin gönderdiği örnek dosyadan birebir alındı — entegratör dosyayı
/// bu şekle göre okuyor, değiştirilmemeli.
/// </summary>
internal static class EInvoiceTemplate
{
    public const int Id = 1;
    public const int InvoiceNumber = 2;
    public const int InvoiceDate = 4;
    public const int InvoiceTime = 5;
    public const int InvoiceType = 6;
    public const int InvoiceProfile = 7;
    public const int CurrencyCode = 13;
    public const int BuyerTckn = 24;
    public const int BuyerFirstName = 25;
    public const int BuyerLastName = 26;
    public const int BuyerCountry = 27;
    public const int BuyerCity = 28;
    public const int BuyerDistrict = 29;
    /// <summary>"Alıcı Sokak" — adresin il/ilçe dışında kalan tüm kısmı
    /// (mahalle/cadde/no). Şablonda ayrıca Bina/Kapı No sütunları var ama
    /// kayıt formu bunları ayrı sormuyor, hepsi bu sütuna yazılıyor.</summary>
    public const int BuyerStreet = 30;
    public const int BuyerEmail = 33;
    /// <summary>"Alıcı Vergi Dairesi" — şirket adına fatura bloğunun vergi dairesi (spec 2026-12-23 §8); bloğu
    /// olmayan kişide boş.</summary>
    public const int BuyerTaxOffice = 35;
    public const int DeliveryType = 45;
    public const int ItemName = 53;
    public const int Quantity = 54;
    public const int UnitCode = 55;
    public const int VatRate = 57;
    public const int TotalWithTax = 58;

    public static readonly string[] Headers =
    {
        "Id",
        "Fatura Numarası",
        "ETTN",
        "Fatura Tarihi",
        "Fatura Saati",
        "Fatura Tipi",
        "Fatura Profili",
        "e-Arşiv İhracat Mı?",
        "Not1",
        "Not2",
        "Not3",
        "Not4",
        "Döviz Kodu",
        "Döviz Kuru",
        "İade Tarihi",
        "İade Fatura Numarası",
        "Sipariş Tarihi",
        "Yatırım Teşvik Belge Numarası",
        "Yatırım Teşvik Belge Tarihi",
        "Sevkiyat Numarası",
        "Sipariş Numarası",
        "İrsaliye Numarası",
        "İrsaliye Tarihi",
        "Alıcı VKN/TCKN",
        "Alıcı Ünvan/Adı | Yabancı Alıcı Ünvan/Adı | Turist Adı",
        "Alıcı Soyadı | Yabancı Alıcı Soyadı | Turist Soyadı ",
        "Alıcı Ülke | Yabancı Ülke | Turist Ülke",
        "Alıcı Şehir | Yabancı Şehir | Turist Şehir",
        "Alıcı İlçe | Yabancı İlçe | Turist İlçe",
        "Alıcı Sokak | Yabancı Sokak | Turist Sokak",
        "Alıcı Bina No | Yabancı Bina No | Turist Bina No",
        "Alıcı Kapı No | Yabancı Kapı No | Turist Kapı No",
        "Alıcı Eposta | Yabancı Eposta | Turist Eposta",
        "Alıcı Telefon | Yabancı Telefon | Turist Telefon",
        "Alıcı Vergi Dairesi",
        "Alıcı Posta Kutusu",
        "Yabancı Alıcı Ülkesindeki VKN",
        "Yabancı Alıcı Resmi Ünvan",
        "Turist Ülke Kodu",
        "Turist Pasaport No",
        "Pasaport Veriliş Tarihi",
        "Aracı Kurum Posta Kutusu",
        "Aracı Kurum VKN",
        "Aracı Kurum Adı",
        "Gönderim Türü",
        "Satışın Yapıldığı Web Sitesi",
        "Ödeme Tarihi",
        "Ödeme Türü",
        "Ödeyen Adı",
        "Taşıyıcı Ünvanı",
        "Taşıyıcı Tckn/Vkn",
        "Gönderim Tarihi",
        "Mal/Hizmet Adı",
        "Miktar",
        "Birim Kodu",
        "Birim Fiyat",
        "KDV Oranı",
        "Vergiler Dahil Tutar",
        "Vazgeçilen KDV Oranı",
        "KDV Muafiyet Kodu",
        "KDV Muafiyet Nedeni",
        "İskonto Oranı",
        "İskonto Açıklaması",
        "İskonto Oranı 2",
        "İskonto Açıklaması 2",
        "Harcama Tipi",
        "Makine Adı",
        "Makine ID",
        "Makine Teçhizat Sıra No",
        "Satıcı Kodu (SellersItemIdentification)",
        "Alıcı Kodu (BuyersItemIdentification)",
        "Üretici Kodu (ManufacturersItemIdentification)",
        "Marka (BrandName)",
        "Model (ModelName)",
        "Menşei Kodu",
        "Mal/Hizmet İrsaliye Numarası",
        "Mal/Hizmet İrsaliye Tarihi",
        "Mal/Hizmet Sipariş Numarası ",
        "Mal/Hizmet Sipariş Tarihi ",
        "Açıklama (Description)",
        "Not (Note)",
        "Etiket No",
        "Artırım Oranı",
        "Artırım Tutarı",
        "ÖTV Kodu",
        "ÖTV Oranı",
        "ÖTV Tutarı",
        "Tevkifat Kodu",
        "Tevkifat Oranı",
        "BSMV Oranı",
        "Enerji Fonu Vergi Oranı",
        "TRT Payı Vergi Oranı",
        "Elektrik ve Havagazı Tüketim Vergisi Oranı",
        "Konaklama Vergisi Oranı",
        "GTip No",
        "Teslim Şartı",
        "Gönderilme Şekli",
        "Gümrük Takip No",
        "Bulunduğu Kabın Markası",
        "Bulunduğu Kabın Cinsi",
        "Bulunduğu Kabın Numarası",
        "Bulunduğu Kabın Adedi",
        "İhracat Teslim ve Ödeme Yeri/Ülke",
        "İhracat Teslim ve Ödeme Yeri/Şehir",
        "İhracat Teslim ve Ödeme Yeri/Mahalle/İlçe",
        "Künye No",
        "Mal Sahibi Ad/Soyad/Ünvan",
        "Mal Sahibi Vkn/Tckn",
        "Mal Kalemi Brüt Kilogram",
        "Mal Kalemi Net Kilogram",
        "Fatura Teslim ve Ödeme Yeri/Ülke",
        "Fatura Teslim ve Ödeme Yeri/Şehir",
        "Fatura Teslim ve Ödeme Yeri/Mahalle/İlçe",
        "Fatura Teslim ve Ödeme Yeri/Kasaba/Köy",
        "Fatura Teslim ve Ödeme Yeri/Cadde/Sokak",
        "Fatura Teslim ve Ödeme Yeri/Posta Kodu",
        "Fatura Teslim ve Ödeme Yeri/Bina Adı",
        "Fatura Teslim ve Ödeme Yeri/Bina No",
        "Fatura Teslim ve Ödeme Yeri/Kapı No",
        "Fatura Teslim ve Ödeme Yeri/Teslim Şartı",
        "Fatura Teslim ve Ödeme Yeri/Gönderilme Şekli",
        "Toplam Kap Adedi",
        "Toplam Brüt Kilogram",
        "Toplam Net Kilogram",
        "İlaç / Tıbbi Cihaz / Diğer Ürün-Hizmet ",
        "GTIN No",
        "Parti Numarası",
        "Sıra Numarası",
        "Son Kullanma Tarihi",
        "UNO (Ürün Numarası)",
        "LNO (Lot/Batch Numarası)",
        "SNO (Seri/Sıra Numarası)",
        "URT (Üretim Tarihi)",
        "Teknolojik Cihaz Desteği",
        "IMEI1",
        "IMEI2",
        "IMEI3",
        "IMEI4"
    };
}
