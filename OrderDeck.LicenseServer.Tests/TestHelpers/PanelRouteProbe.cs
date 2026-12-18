using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Yetkilendirme filtrelerinden sonra ilk çalışan kaynak filtresine hangi isteklerin ulaştığı. Bu filtreye ulaşmayan
/// istek kaynak filtrelerine (banka lisans filtresi), model bağlamaya ve eyleme de girmemiştir.
/// </summary>
public sealed class PanelRouteProbeLog
{
    private readonly ConcurrentQueue<string> _hits = new();

    public void Hit(string request) => _hits.Enqueue(request);

    public IReadOnlyList<string> Snapshot() => _hits.ToArray();

    public void Reset() => _hits.Clear();
}

/// <summary>
/// En önde çalışan genel kaynak filtresi: gelen isteği kaydeder. <see cref="StopHeader"/> taşıyan isteği
/// <see cref="ReachedStatus"/> ile orada keser; böylece yetki kapısını geçen istek eylemi çalıştırmadan ölçülür.
/// </summary>
public sealed class PanelRouteProbeFilter(PanelRouteProbeLog log) : IAsyncResourceFilter, IOrderedFilter
{
    public const string StopHeader = "X-Test-Probe-Stop";
    public const int ReachedStatus = 299;

    public int Order => int.MinValue;

    public Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        log.Hit($"{request.Method} {request.Path}");
        if (request.Headers.ContainsKey(StopHeader))
        {
            context.Result = new StatusCodeResult(ReachedStatus);
            return Task.CompletedTask;
        }
        return next();
    }
}

/// <summary>
/// <see cref="OperatorPanelApiFactory"/> ile aynı; yalnız <see cref="PanelRouteProbeFilter"/> genel filtre olarak eklenir.
/// Durdurma başlığı olmayan istek filtreden olduğu gibi geçer.
/// </summary>
public class PanelProbeApiFactory : OperatorPanelApiFactory
{
    public PanelRouteProbeLog Probe { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton(Probe);
            services.AddSingleton<PanelRouteProbeFilter>();
            services.Configure<MvcOptions>(options => options.Filters.AddService<PanelRouteProbeFilter>(int.MinValue));
        });
    }
}
