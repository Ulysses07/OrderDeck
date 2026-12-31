using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Sms;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Services.Sms;

/// <summary>Kart kapalıyken de kuyruk boşalır: çevrimdışı girilen ret, bağlantı gelince arka planda gider.</summary>
public sealed class SmsRevocationPushHostedServiceTests : IDisposable
{
    private sealed class FakeLicense : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey { get; set; }
    }

    private sealed class FixedClock : IClock
    {
        public long UnixNow() => 1_800_000_000;
    }

    private readonly InMemorySqlite _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Bekleyen_reddi_karttan_bagimsiz_gonderir()
    {
        new MigrationRunner(_db).Run();
        var server = new FakeSmsRevocationServer();
        var queue = new SmsRevocationQueueRepository(_db);
        var service = new SmsRevocationService(server.Client(), queue,
            new FakeLicense { CurrentLicenseKey = server.LicenseKey }, new FixedClock(),
            NullLogger<SmsRevocationService>.Instance);
        var item = service.Enqueue(TestPhone.NewE164())!;
        var hosted = new SmsRevocationPushHostedService(service,
            NullLogger<SmsRevocationPushHostedService>.Instance, TimeSpan.FromMilliseconds(20));

        await hosted.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TestPatience.Upper;
            while (queue.FindByPhone(server.LicenseKey, item.Phone) is not null && DateTime.UtcNow < deadline)
                await Task.Delay(20);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }

        server.Recorded.Should().ContainKey(item.RequestId);
        queue.FindByPhone(server.LicenseKey, item.Phone).Should().BeNull();
    }
}
