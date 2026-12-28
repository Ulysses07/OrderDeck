using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Instrumentation.AspNetCore;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// Ret bağlantısının kodu URL'de bir sır (spec 2026-12-25 §6.5). İz aktarımı
/// (<c>OTEL_EXPORTER_OTLP_ENDPOINT</c>) açılırsa ASP.NET Core izleri istek
/// yolunu taşır; <c>/ret/</c> istekleri hiç izlenmez.
/// </summary>
public sealed class SmsOptOutTracingTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public SmsOptOutTracingTests(ApiFactory factory) => _factory = factory;

    private static HttpContext Ctx(string path)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        return ctx;
    }

    [Fact]
    public void Ret_yolu_izlemeye_girmez()
    {
        var filter = _factory.Services
            .GetRequiredService<IOptionsMonitor<AspNetCoreTraceInstrumentationOptions>>()
            .Get(Options.DefaultName).Filter;

        filter.Should().NotBeNull();
        filter!(Ctx("/ret/Ab3dE9xK")).Should().BeFalse("iz deposu kodu görmemeli");
        filter(Ctx("/api/v1/licenses")).Should().BeTrue("filtre yalnız ret yolunu dışarıda bırakmalı");
    }
}
