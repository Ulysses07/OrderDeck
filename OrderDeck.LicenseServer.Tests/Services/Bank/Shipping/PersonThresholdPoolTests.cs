using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Gösterilen havuzun kapsamı (<see cref="OrderDeck.LicenseServer.Services.Bank.Shipping.PersonThresholdPool.ShowsPerson"/>): yalnız
/// ayardan ve istemcinin <c>User-Agent</c>'ından çıkar, müşteriye bağlı değildir. Bu yüzden veritabanına hiç dokunmaz: satır kapsamının
/// yolu (panel, 0.9.15, sürümsüz istemci) master'daki gibi kişi okuması yapmaz.
/// </summary>
public sealed class PersonThresholdPoolTests
{
    /// <summary>Kapsam: anahtar açık ve masaüstü 0.9.16+ ise kişi; değilse satır.</summary>
    [Theory]
    [InlineData(true, "OrderDeck-WPF/0.9.16", true)]
    [InlineData(true, "OrderDeck-WPF/0.9.17", true)]
    [InlineData(true, "OrderDeck-WPF/0.9.15", false)]
    [InlineData(true, null, false)]
    [InlineData(true, "", false)]
    [InlineData(true, "Mozilla/5.0", false)]
    [InlineData(false, "OrderDeck-WPF/0.9.16", false)]
    public void Kapsam_yalniz_ayardan_ve_istemciden(bool enabled, string? userAgent, bool expected)
    {
        using var db = DisposedDb();
        var pool = BankServiceGraph.ThresholdPool(db, new CustomerIdResolver(db), new CustomerPersonScopeOptions { Enabled = enabled });

        pool.ShowsPerson(userAgent).Should().Be(expected);
    }

    /// <summary>Atılmış bağlam: kapsam hesabı bir sorgu çalıştırsaydı <see cref="ObjectDisposedException"/> fırlardı.</summary>
    private static LicenseDbContext DisposedDb()
    {
        var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"threshold-pool-{Guid.NewGuid():N}").Options);
        db.Dispose();
        return db;
    }
}
