using System.Reflection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OrderDeck.LicenseServer.Data;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

// Y32 · OperatorAccessHosts.proj bu giriş noktasını X ve A sürümlerinin kendi Program'ı ve RelationalApiFactory'si ile
// derler; güncel ağaç (B) aynı fabrikayı süreç içinde kullanır. Bu dosya üç sürümde de derlenir: yalnız üçünde de bulunan
// API'lere dayanır. Standart girdi: bağlantı, JWT anahtarı, "ready" ya da "ready-fail". Girdi kapanınca Kestrel kapanır.
internal static class OperatorAccessHost
{
    public static async Task RunAsync()
    {
        var channel = Console.Out;
        Console.SetOut(TextWriter.Null);
        var connection = Console.ReadLine() ?? throw new InvalidOperationException("Bağlantı bekleniyordu.");
        var signingKey = Console.ReadLine() ?? throw new InvalidOperationException("JWT anahtarı bekleniyordu.");
        var failReady = Console.ReadLine() == OperatorAccessHostFactory.FailReadyMode;
        await using var factory = new OperatorAccessHostFactory(connection, signingKey, failReady);
        factory.UseKestrel(0);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        if (!db.Database.IsSqlServer()) throw new InvalidOperationException("SQL Server bekleniyordu.");
        var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!;
        channel.WriteLine($"{version.InformationalVersion} {db.Database.GetDbConnection().Database} {client.BaseAddress}");
        Console.ReadLine();
    }
}

/// <summary>
/// Prodda olduğu gibi aynı JWT anahtarıyla açılan sunucu: bir sürümün verdiği oturum sonrakinde de geçerlidir. Panel eşiği
/// <see cref="MinPanel"/>; X bu ayarı tanımaz. <c>failReady</c> açıkken uygulama istek kabul eder ama <c>/ready</c>
/// "ready" etiketli ek bir kontrolle 503 döner (dağıtımın sağlık kontrolünü kontrollü biçimde düşürür).
/// </summary>
public sealed class OperatorAccessHostFactory(string connection, string signingKey, bool failReady)
    : RelationalApiFactory(connection)
{
    public const string FailReadyMode = "ready-fail";
    public const string ReadyMode = "ready";
    public const string MinPanel = "3.4.0";
    public const string FailedCheck = "y32-hazirlik";

    protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
    {
        ["Jwt:SecretKey"] = signingKey,
        ["OperatorPanel:MinClientVersion"] = MinPanel,
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        if (failReady)
            builder.ConfigureServices(services => services.AddHealthChecks().AddCheck(
                FailedCheck, () => HealthCheckResult.Unhealthy("Y32 provası: hazırlık kontrolü bilerek düşürüldü."),
                tags: new[] { "ready" }));
    }
}
