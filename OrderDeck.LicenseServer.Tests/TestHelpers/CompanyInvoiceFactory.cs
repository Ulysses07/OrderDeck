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
