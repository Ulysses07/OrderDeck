using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public partial class PanelWhatsAppConversationsControllerTests
{
    /// <summary>
    /// Y16 "Ödeme yokken dekont sorgusunu atla": ödemeler kapalı elemanın sohbet listesinde dekont tablosuna tek
    /// komut gitmez (sonucu sonradan null'lamak yetmez). Ödeme açılınca aynı sayaç sorguyu görür — sayacın körlüğü
    /// sıfırı kanıt sanmasın. Komutlar ancak gerçek veritabanında sayılabilir: SQL Server.
    /// </summary>
    [Collection(SqlServerCollection.Name)]
    [Trait("Category", "Testcontainers")]
    public sealed class DekontSorgusu(SqlServerContainerFixture sql)
    {
        private const string List = "/api/panel/whatsapp-conversations";

        [Fact]
        public async Task OdemeKapaliyken_DekontTablosunaKomutGitmez()
        {
            await using var factory = new CountingFactory(await sql.CreateDatabaseAsync());
            var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
            var license = await AddWaLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-1));
            var member = await InviteAsync(factory, owner, PanelSection.WhatsApp);
            var seed = await SeedWhatsAppAsync(factory, license);
            using (var scope = factory.Services.CreateScope())
                scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();

            await ExpectDekontAsync(factory, member.Client, preview: false);

            await SetPermissionsAsync(owner, member.Id, PanelSection.WhatsApp, PanelSection.WhatsApp | PanelSection.Payments);
            var shown = await ExpectDekontAsync(factory, member.Client, preview: true);
            shown.GetProperty("payerName").GetString().Should().Be(seed.PayerName);

            await SetPermissionsAsync(owner, member.Id, PanelSection.WhatsApp | PanelSection.Payments, PanelSection.WhatsApp);
            await ExpectDekontAsync(factory, member.Client, preview: false);
        }

        /// <summary>Listeyi okur; dekont önizlemesi ile dekont tablosuna giden komut birlikte var ya da birlikte yok.</summary>
        private static async Task<JsonElement> ExpectDekontAsync(CountingFactory factory, HttpClient client, bool preview)
        {
            factory.Counter.Reset();
            var dekont = (await GetJsonAsync(client, List)).EnumerateArray().Single().GetProperty("latestDekont");
            if (preview)
            {
                dekont.ValueKind.Should().Be(JsonValueKind.Object);
                factory.Counter.Count.Should().BeGreaterThan(0, "ödeme açıkken dekont okunur (sayaç çalışıyor)");
            }
            else
            {
                dekont.ValueKind.Should().Be(JsonValueKind.Null, "ödemeler kapalı");
                factory.Counter.Count.Should().Be(0, "ödemeler kapalıyken dekont sorgusu hiç çalışmaz");
            }
            return dekont;
        }

        private sealed class CountingFactory(string connection) : RelationalApiFactory(connection)
        {
            public DekontCommandCounter Counter { get; } = new();

            protected override IDictionary<string, string?> ExtraConfig =>
                new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };

            protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Counter);
        }

        /// <summary>Dekont tablosuna (<c>WaDekontExtractions</c>) giden okuma komutlarını sayar.</summary>
        private sealed class DekontCommandCounter : DbCommandInterceptor
        {
            private int _count;
            public int Count => Volatile.Read(ref _count);
            public void Reset() => Interlocked.Exchange(ref _count, 0);

            private void Note(DbCommand command)
            {
                if (command.CommandText.Contains("[WaDekontExtractions]", StringComparison.Ordinal))
                    Interlocked.Increment(ref _count);
            }

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                Note(command);
                return ValueTask.FromResult(result);
            }

            public override InterceptionResult<DbDataReader> ReaderExecuting(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
            {
                Note(command);
                return result;
            }
        }
    }
}
