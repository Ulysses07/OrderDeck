using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using FluentAssertions;
using FluentAssertions.Execution;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Pages;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.App;

/// <summary>
/// Dönem Raporu sayfasının e-Fatura alanları (önek, başlangıç no, mal/hizmet, KDV), tam pencerede ve yarım ekranda.
///
/// Hata (2026-12-24, master): varsayılan ayarlarla MAL/HİZMET kutusu "MUHTELİF TEKSTİL ÜRÜNLERİ"ni kesiyor, KDV
/// kutusu 10'u "1" gösteriyordu; yarım ekranda satır sayfaya sığmadığı için KDV kutusu hiç görünmüyordu. Kutu
/// genişlikleri OD.TextBox'ın gerçek yatay payını görmüyordu (54 DIP; dökümü Metrics.xaml'de e-Fatura
/// genişliklerinin notunda). Böyle bir hata istisna atmaz, yalnız ekranda görünür.
///
/// Sayfa genişliği gerçek kabuktan kurulur (MainShellView): sayfa, sol çubuğun dışındaki içerik sütununu kaplar.
/// </summary>
public class PeriodReportPageLayoutTests
{
    private const double FullHdScreen = 1920;   // büyütülmüş pencerenin istemci alanı: ekranın tamamı
    private const double WindowFrame = 16;      // standart Windows penceresinin yatay çerçeve payı
    private const double PageHeight = 900;      // yatay yerleşimi etkilemez; satırlara yetecek kadar

    /// <summary>e-Fatura alanları: kutunun Text bağının yolu ve yanındaki etiket.</summary>
    private static readonly (string Path, string Label)[] Fields =
    [
        (nameof(PeriodReportViewModel.NumberPrefix),   "FATURA NO ÖNEKİ"),
        (nameof(PeriodReportViewModel.NextNumberText), "BAŞLANGIÇ NO"),
        (nameof(PeriodReportViewModel.ItemName),       "MAL/HİZMET"),
        (nameof(PeriodReportViewModel.VatRate),        "KDV %"),
    ];

    /// <summary>Önek kutusunun sınır değeri. e-Arşiv fatura numarası 3 karakterlik önekle başlar (ipucundaki örnek
    /// "RMK"); kutunun yazı tipinde en geniş büyük harf "W" (ölçüldü; Türkçe büyük harfler ve rakamlar dahil), yani
    /// hangi üç harf seçilirse seçilsin bundan geniş olamaz.</summary>
    private const string WidestPrefix = "WWW";

    /// <summary>Sayaç kutusunun değeri: yıl + 9 hane sıra = 13 hane (ipucundaki örneğin biçimi). Kutu mono yazı
    /// tipinde, her rakam aynı genişlikte; değer üretilir.</summary>
    private static string ThirteenDigitNumber() => $"{DateTime.Today.Year}{Random.Shared.Next(1_000_000_000):D9}";

    private static void OnSta(Action body) => ThemeTestHost.RunOnSta(body).Should().BeNull();

    private static double Metric(string key) => (double)Application.Current.FindResource(key);

    /// <summary>Tam: 1920'lik ekranda büyütülmüş pencere, geniş sol çubuk. Yarım: pencere tabanı (1920'lik ekranın
    /// yarısı) − çerçeve − ikon kipindeki sol çubuk; operatörün olağan çalışma biçimi (bkz. Metrics.xaml,
    /// OD.Layout.AppMinWidth notu), uç durum değil.</summary>
    private static double PageWidth(bool halfScreen) => halfScreen
        ? Metric("OD.Layout.AppMinWidth") - WindowFrame - Metric("OD.Layout.SideWidthMin")
        : FullHdScreen - Metric("OD.Layout.SideWidth");

    /// <summary>
    /// Sayfayı gerçek görünüm modeliyle kurup ölçer ve sayfanın kök ızgarasını (kenar boşluğunun içi) doğrulamaya
    /// verir. Ayarlar varsayılan (bildirilen hatanın koşulu); önek ve sayaç varsayılanda boş olduğu için o iki kutuya
    /// sınır değerleri yazılır. Ölçüm, bekleyen bağlar, yeniden ölçüm: <see cref="ChatPanelLayoutTests"/> ile aynı kalıp.
    /// </summary>
    private static void OnPage(bool halfScreen, Action<Grid> assert) => OnSta(() =>
    {
        using var db = new InMemorySqlite();     // rapor yüklenmiyor, sorgu yok; görünüm modeli yalnız depoyu istiyor
        var settingsPath = Path.Combine(Path.GetTempPath(), $"orderdeck-period-layout-{Guid.NewGuid():N}.json");
        var vm = new PeriodReportViewModel(new LabelRepository(db), new AppSettings(), new SettingsStore(settingsPath))
        {
            NumberPrefix = WidestPrefix,
            NextNumberText = ThirteenDigitNumber(),
        };

        var size = new Size(PageWidth(halfScreen), PageHeight);
        var page = PeriodReportPage.Create(vm);
        page.Measure(size);
        page.Arrange(new Rect(size));
        ThemeTestHost.Pump();                    // bağlar etkinleşir
        page.UpdateLayout();
        page.Measure(size);
        page.Arrange(new Rect(size));
        page.UpdateLayout();

        assert((Grid)page.Content);
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)    // görsel ağaç
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var deep in Descendants(child)) yield return deep;
        }
    }

    /// <summary>Mantıksal ağaç: sayfanın XAML'ında yazılı öğeler (şablonların ürettiği iç parçalar değil).</summary>
    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var deep in LogicalDescendants(child)) yield return deep;
        }
    }

    private static TextBox Box(Visual root, string path) => Descendants(root).OfType<TextBox>()
        .Single(t => BindingOperations.GetBinding(t, TextBox.TextProperty)?.Path.Path == path);

    private static TextBlock Label(Visual root, string text) =>
        Descendants(root).OfType<TextBlock>().Single(t => t.Text == text);

    private static Point Origin(FrameworkElement element, Visual root) =>
        element.TransformToAncestor(root).Transform(new Point(0, 0));

    private static double Left(FrameworkElement e, Visual root) => Origin(e, root).X;
    private static double Right(FrameworkElement e, Visual root) => Origin(e, root).X + e.ActualWidth;
    private static double Top(FrameworkElement e, Visual root) => Origin(e, root).Y;
    private static double Bottom(FrameworkElement e, Visual root) => Origin(e, root).Y + e.ActualHeight;
    private static double CenterY(FrameworkElement e, Visual root) => Origin(e, root).Y + e.ActualHeight / 2;

    private static string Describe(Control control) => control is TextBox box
        ? $"{BindingOperations.GetBinding(box, TextBox.TextProperty)?.Path.Path} kutusu"
        : $"{control.GetType().Name} {(control as ContentControl)?.Content}".TrimEnd();

    /// <summary>
    /// Bildirilen hatanın kendisi: kutudaki değerin bir kısmı kaydırma payında kalıyorsa (ScrollableWidth &gt; 0)
    /// kutu değeri kesik gösterir. MAL/HİZMET ve KDV varsayılan değerleriyle, önek ve sayaç sınır değerleriyle.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Varsayilan_ve_sinir_degerler_kutularina_tam_sigar(bool halfScreen) => OnPage(halfScreen, root =>
    {
        using var all = new AssertionScope();    // kesik kutuların hepsi tek raporda
        foreach (var (path, label) in Fields)
        {
            var box = Box(root, path);
            box.Text.Should().NotBeEmpty($"ön koşul: {label} kutusu dolu");
            var host = (ScrollViewer)box.Template.FindName("PART_ContentHost", box);
            host.ScrollableWidth.Should().Be(0, $"{label} kutusundaki \"{box.Text}\" kaydırılmadan, tamamı görünmeli");
        }
    });

    /// <summary>
    /// Yarım ekranda satır sayfaya sığmadığında kutu sağ kenarın dışına itilir ve kırpılır, istisna yok. Bütün
    /// denetimler (tarih süzgeci satırı dahil) sayfanın içinde kalmalı.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sayfadaki_hicbir_denetim_sag_kenardan_tasmaz(bool halfScreen) => OnPage(halfScreen, root =>
    {
        var controls = LogicalDescendants(root).OfType<Control>().Where(c => c.IsDescendantOf(root)).ToList();
        controls.Should().HaveCountGreaterThan(Fields.Length, "ön koşul: sayfanın denetimleri bulundu");

        using var all = new AssertionScope();    // taşan denetimlerin hepsi tek raporda
        foreach (var control in controls)
        {
            Left(control, root).Should().BeGreaterThanOrEqualTo(-0.5, $"{Describe(control)} sol kenardan taşmamalı");
            Right(control, root).Should().BeLessThanOrEqualTo(root.ActualWidth + 0.5,
                $"{Describe(control)} sayfanın sağ kenarından taşmamalı");
        }
    });

    /// <summary>Geniş ekranda alanlar bugünkü gibi tek sırada: genişleyen kutular satırı alta kaydırmamalı.</summary>
    [Fact]
    public void Tam_ekranda_e_fatura_alanlari_tek_sirada_kalir() => OnPage(halfScreen: false, root =>
    {
        var firstTop = Top(Box(root, Fields[0].Path), root);
        foreach (var (path, label) in Fields)
            Top(Box(root, path), root).Should().BeApproximately(firstTop, 0.5, $"{label} kutusu ilk kutuyla aynı sırada");
    });

    /// <summary>Alanlar alta inerken etiket kutusundan ayrılmaz: etiket kutusuyla aynı sırada, hemen solunda.</summary>
    [Fact]
    public void Yarim_ekranda_etiketler_kutularindan_ayrilmaz() => OnPage(halfScreen: true, root =>
    {
        foreach (var (path, text) in Fields)
        {
            var (label, box) = (Label(root, text), Box(root, path));
            CenterY(label, root).Should().BeInRange(Top(box, root), Bottom(box, root), $"{text} etiketi kutusuyla aynı sırada");
            Right(label, root).Should().BeLessThanOrEqualTo(Left(box, root), $"{text} etiketi kutusunun solunda");
        }
    });

    /// <summary>Alta inen sıra ilk sırayla aynı sol kenardan başlar; alanlar arası boşluk grubun solunda olsaydı
    /// içeriden başlardı.</summary>
    [Fact]
    public void Yarim_ekranda_her_sira_ayni_sol_kenardan_baslar() => OnPage(halfScreen: true, root =>
    {
        var labels = Fields.Select(f => Label(root, f.Label)).ToList();
        var edge = Left(labels[0], root);
        foreach (var row in labels.GroupBy(l => Math.Round(Top(l, root))))
            row.Min(l => Left(l, root)).Should().BeApproximately(edge, 0.5, "her sıra aynı sol kenardan başlar");
    });
}
