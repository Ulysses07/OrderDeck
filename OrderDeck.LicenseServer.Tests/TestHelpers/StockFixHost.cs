using System.Data.Common;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

// StockFixHosts.proj bu giriş noktasını her sürümün kendi Program ve RelationalApiFactory'si ile derler.
// Teste ait bağlantı yalnız standart girdiden gelir. Girdi kapanınca Kestrel de kapanır.
internal static class StockFixHost
{
    public static async Task RunAsync()
    {
        var channel = Console.Out;
        Console.SetOut(TextWriter.Null);
        var connection = Console.ReadLine() ?? throw new InvalidOperationException();
        var cut = Console.ReadLine() == "cut" ? new CutAfterCommit(channel) : null;
        await using var factory = new HostFactory(connection, cut);
        factory.UseKestrel(0);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        if (!db.Database.IsSqlServer()) throw new InvalidOperationException("SQL Server bekleniyordu.");
        if (cut is not null) cut.Accessor = factory.Services.GetRequiredService<IHttpContextAccessor>();
        var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!;
        channel.WriteLine($"{version.InformationalVersion} {db.Database.GetDbConnection().Database} {client.BaseAddress}");
        Console.ReadLine();
    }

    private sealed class HostFactory(string connection, CutAfterCommit? cut) : RelationalApiFactory(connection)
    {
        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt)
        {
            if (cut is not null) opt.AddInterceptors(cut);
        }

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["Jwt:SecretKey"] = $"{Guid.NewGuid():N}{Guid.NewGuid():N}"
        };
    }

    private sealed class CutAfterCommit(TextWriter channel) : DbTransactionInterceptor
    {
        public IHttpContextAccessor? Accessor { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Accessor?.HttpContext is { } http && http.Request.Path == "/api/panel/stock/entries"
                && eventData.Context!.ChangeTracker.Entries<StockMovement>().SingleOrDefault(e =>
                    e.Entity.Reason == StockMovementReason.Entry && e.Entity.Quantity == 20) is { } entry)
            {
                channel.WriteLine($"COMMIT {entry.Entity.Id}");
                http.Abort();
            }
            return Task.CompletedTask;
        }
    }
}
