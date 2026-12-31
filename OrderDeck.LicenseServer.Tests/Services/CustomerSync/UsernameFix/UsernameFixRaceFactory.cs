using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin gerçek SQL Server yarış testlerinin ortak fabrikası: kapatma anahtarı açık
/// (<see cref="UsernameFixTestKit.EnabledKey"/>) <see cref="RelationalApiFactory"/>, paylaşılan kayıt kancası
/// (<see cref="Hook"/>, <see cref="RaceSaveHook"/>) ve okuma kancası (<see cref="Queries"/>, <see cref="ReadQueryHook"/>); ikisi
/// de yalnız kurulunca tetiklenir. <see cref="RaceRelationalApiFactory"/> mühürlüdür ve anahtarı açamaz (anahtar kapalıyken
/// uygulama ucu 404 döner); sınıflar fabrikayı kopyalamasın diye kancalı ve anahtarı açık fabrikanın tek tanımı budur. Sınıfa
/// özel yapılandırma ya da komut kancası türeyen sınıfta, bunlara eklenerek verilir (<see cref="ExtraConfig"/>'in ve
/// <see cref="ConfigureDbContextOptions"/>'ın temeli çağrılır).
/// </summary>
public class UsernameFixRaceFactory(string connectionString) : RelationalApiFactory(connectionString)
{
    /// <summary>Kayıt kancası: düzeltmenin (ya da rakibin) bir <c>SaveChanges</c>'inin hemen önünde koşar.</summary>
    public RaceSaveHook Hook { get; } = new();

    /// <summary>Okuma kancası: <c>when</c>'i tutan ilk okuma komutunun hemen önünde koşar.</summary>
    public ReadQueryHook Queries { get; } = new();

    protected override IDictionary<string, string?> ExtraConfig =>
        new Dictionary<string, string?> { [UsernameFixTestKit.EnabledKey] = "true" };

    protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook, Queries);
}
