using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Lisans başına karar kilidi (<see cref="BankDecisionAppLock"/>; S3a planı Karar 2) GERÇEK SQL Server'da: InMemory'de işlem
/// ve uygulama kilidi yoktur, yardımcı hiçbir şey yapmaz. Karar yazarları kaynağı paylaşımlı alır ve birbirini beklemez; gölge
/// sıfırlaması aynı kaynağı özel alır ve paylaşımlı kilitleri tutan işlemlerin bitmesini bekler. Kilit süresi bağlantının komut
/// süresinden uzun olsa da zaman aşımı <see cref="BankDecisionBusyException"/>'dır, <see cref="SqlException"/> değil. Bekleme
/// <see cref="AppLockWaiterProbe"/> ile görülür, sabit süre yok; önce sonuç, en sonda bekleme iddia edilir. Testcontainers
/// kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankDecisionAppLockRelationalTests : IAsyncLifetime
{
    /// <summary>Özel kilidin bekleme sınırı ve probun üst sınırı: tam paketin yükü altında da rakibin kilitte görülmesine
    /// yeter. Bekleme süresi iddia edilmez.</summary>
    private static readonly TimeSpan ExclusiveWait = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    public BankDecisionAppLockRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    /// <summary>Şema gerekmez: uygulama kilidi tablo okumaz.</summary>
    public async Task InitializeAsync() => _connStr = await _sql.CreateDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// İki işlem aynı lisansın kilidini paylaşımlı alır: ikincisi ilkinin işlemi sürerken hemen alır (bekleseydi ilk işlem hiç
    /// bitmediği için zaman aşımında <see cref="BankDecisionBusyException"/> alırdı). Özel kilit ikisini de bekler; iki işlem
    /// commit olunca alınır.
    /// </summary>
    [Fact]
    public async Task Paylasimli_kilitler_birbirini_beklemez_ozel_kilit_paylasimliyi_bekler()
    {
        var licenseId = Guid.NewGuid();
        await using var first = NewDb(_connStr);
        await using var firstTrx = await first.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireSharedAsync(first, licenseId, CancellationToken.None);
        await using var second = NewDb(_connStr);
        await using var secondTrx = await second.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireSharedAsync(second, licenseId, CancellationToken.None);

        await using var reset = NewDb(_connStr);
        await using var resetTrx = await reset.Database.BeginTransactionAsync();
        var exclusive = BankDecisionAppLock.AcquireExclusiveAsync(reset, licenseId, ExclusiveWait, CancellationToken.None);
        var waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, ExclusiveWait, CancellationToken.None);
        var grantedWhileShared = exclusive.IsCompleted;
        await firstTrx.CommitAsync();
        await secondTrx.CommitAsync();

        await exclusive;
        grantedWhileShared.Should().BeFalse("özel kilit paylaşımlı kilitler tutulurken verilmez");
        waited.Should().BeTrue("özel kilit paylaşımlı kilitleri tutan işlemleri bekler");
    }

    /// <summary>
    /// Bağlantı dizesinin komut süresi 1 sn, özel kilidin bekleme sınırı 2 sn; paylaşımlı kilit başka işlemde tutulurken zaman
    /// aşımı <see cref="BankDecisionBusyException"/> verir (içinde <see cref="SalesCommandRejection"/>). Kilit komutunun süresi
    /// kilit süresine göre uzatılmasaydı ADO.NET beklemeyi 1. saniyede <see cref="SqlException"/>'la keserdi; çağıranın
    /// yeniden deneme ve 409 yolu onu tanımazdı.
    /// </summary>
    [Fact]
    public async Task Kilit_suresi_komut_suresinden_uzunken_de_BankDecisionBusyException()
    {
        var licenseId = Guid.NewGuid();
        await using var holder = NewDb(_connStr);
        await using var held = await holder.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireSharedAsync(holder, licenseId, CancellationToken.None);
        var shortCommands = new SqlConnectionStringBuilder(_connStr) { CommandTimeout = 1 }.ConnectionString;
        await using var reset = NewDb(shortCommands);
        await using var resetTrx = await reset.Database.BeginTransactionAsync();

        var acquire = () =>
            BankDecisionAppLock.AcquireExclusiveAsync(reset, licenseId, TimeSpan.FromSeconds(2), CancellationToken.None);

        (await acquire.Should().ThrowAsync<BankDecisionBusyException>())
            .Which.InnerException.Should().BeOfType<SalesCommandRejection>();
        await held.RollbackAsync();
    }

    private static LicenseDbContext NewDb(string connectionString) =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);
}
