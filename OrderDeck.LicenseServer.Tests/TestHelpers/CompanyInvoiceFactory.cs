using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Şirket adına fatura anahtarı açık <see cref="ApiFactory"/> (spec 2026-12-23 §7: <c>IntakeForm:CompanyInvoiceEnabled</c>,
/// uygulamada varsayılan kapalı); kapalı davranış düz <see cref="ApiFactory"/> ile sınanır. <see cref="LogApiFactory"/>
/// deseninde uygulamanın günlük satırlarını toplar. Alt sınır Debug: fatura bilgisinin günlüğe girmediği iddiası uygulamanın
/// açabileceği her düzeyi kapsamalı. Trace dışarıda: MVC orada eylem bağımsız değişkenlerini yazar, uygulamanın açtığı bir
/// düzey değil.
/// </summary>
public sealed class CompanyInvoiceFactory : ApiFactory
{
    /// <summary>"Fatura türü" bölümünün işaretlemesi (virgülle dört parça; dördüncüsü ilk çizim özniteliklerini taşıyan bölüm
    /// kökü, Görev 12 uçtan uca turu). Bölümün çizilmediğini iddia eden üç test bunu
    /// kullanır: <c>IntakeFormOptionsTests.Okunamayan_deger_kapali_sayilir_form_acilir_acilista_tek_uyari</c> yalnız bu
    /// seçiciyle, <c>IntakeFormCompanyInvoicePageTests.Anahtar_kapaliyken_bolum_cizilmez_TC_alani_bugunku_gibi</c> bu seçici
    /// ve bölümün öbür kaplarıyla,
    /// <c>IntakeFormCompanyInvoicePageTests.Aydinlatma_ve_politika_anahtardan_bagimsiz_bolum_acikken_tek_zorunlu_kutu_KVKK_onayi</c>
    /// iki sayfanın aydınlatma metnini karşılaştırmadan önce (seçicinin sonucu anahtar açık sayfada boş değil, kapalı sayfada
    /// boş). Anahtar açık sayfada her parçanın eşleştiği de aynı sabitle iddia edilir
    /// (<c>IntakeFormCompanyInvoicePageTests.Bolum_birebir_metin_ve_sinirla_cizilir</c>): bir parça bayatlarsa (sınıf,
    /// ad ya da kimlik değişirse) olumsuz iddia sessizce boşta kalmaz, olumlu iddia düşer.</summary>
    public const string SectionSelector = "fieldset.seg, [name='Input.InvoiceKind'], #companyPart, #invoiceSection";

    public LogRecorderProvider Log { get; } = new(LogLevel.Debug);

    protected override IDictionary<string, string?> ExtraConfig =>
        new Dictionary<string, string?> { ["IntakeForm:CompanyInvoiceEnabled"] = "true" };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureLogging(l => l
            .AddProvider(Log)
            .AddFilter<LogRecorderProvider>(null, LogLevel.Debug));
    }
}
