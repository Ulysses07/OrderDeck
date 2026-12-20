using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

// G38 · ReturnRollbackHosts.proj bu giriş noktasını X sürümünün (iade kuralını tanımayan, yetkileri uygulayan geri dönüş
// hedefi) kendi Program'ı ve RelationalApiFactory'si ile derler; güncel ağaç (A) aynı fabrikayı süreç içinde kullanır.
// Bu dosya iki sürümde de derlenir: yalnız ikisinde de bulunan API'lere dayanır. Standart girdi: bağlantı ve JWT anahtarı.
// Girdi kapanınca Kestrel kapanır.
internal static class ReturnRollbackHost
{
    public static async Task RunAsync()
    {
        var channel = Console.Out;
        Console.SetOut(TextWriter.Null);
        var connection = Console.ReadLine() ?? throw new InvalidOperationException("Bağlantı bekleniyordu.");
        var signingKey = Console.ReadLine() ?? throw new InvalidOperationException("JWT anahtarı bekleniyordu.");
        await using var factory = new ReturnRollbackHostFactory(connection, signingKey);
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
/// G38 provasının sunucusu: prodda olduğu gibi sürümler aynı JWT anahtarını paylaşır (bir sürümün verdiği oturum
/// sonrakinde geçerlidir). Satış senkronu, iade kuralı ve panel alt sınırları sabittir; X iade ayarını tanımaz.
/// </summary>
public sealed class ReturnRollbackHostFactory(string connection, string signingKey) : RelationalApiFactory(connection)
{
    public const string SalesMin = "0.9.11";
    public const string ReturnsMin = "0.9.16";
    public const string PanelMin = "3.4.0";

    protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
    {
        ["Jwt:SecretKey"] = signingKey,
        ["SalesSync:MinClientVersion"] = SalesMin,
        ["OrderReturns:MinClientVersion"] = ReturnsMin,
        ["OperatorPanel:MinClientVersion"] = PanelMin,
    };
}
