using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Licensing;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services;

public class ActivationManagerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public ActivationManagerTests(ApiFactory factory) => _factory = factory;

    private async Task<(Customer customer, License license)> SeedAsync(int slots = 1)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"a-{Guid.NewGuid():N}@example.test",
            Name = "AM", PasswordHash = "x", CreatedAt = DateTimeOffset.UtcNow
        };
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = LicenseIssuer.GenerateKey(),
            CustomerId = customer.Id,
            SkuCode = "STD",
            ActivationSlots = slots,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(365)
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return (customer, license);
    }

    [Theory]
    [InlineData("validate", "heartbeat")]
    [InlineData("heartbeat", "validate")]
    public async Task SatisKuyrugu_YalnizSonBildirimGecerlidir(string report, string legacy)
    {
        var kit = await SalesCommandTestKit.CreateAsync(_factory);
        var licenseKey = await kit.ReadDbAsync(db => db.Licenses.Where(l => l.Id == kit.LicenseId)
            .Select(l => l.LicenseKey).SingleAsync());
        var hardwareFingerprint = Guid.NewGuid().ToString("N");
        var device = new { licenseKey, hardwareFingerprint };
        async Task<Activation> SendAsync(string action, object body)
        {
            using var response = await OrderReturnsClientGateTests.SendAsync(kit.Client,
                $"/api/v1/licenses/{action}", body, "OrderDeck-WPF/0.9.16");
            response.EnsureSuccessStatusCode();
            return await kit.ReadDbAsync(db => db.Activations.AsNoTracking().SingleAsync(a => a.LicenseId == kit.LicenseId));
        }

        var initial = await SendAsync("activate", device);
        initial.SalesSyncQueueEmpty.Should().BeNull();
        foreach (var empty in new[] { false, true })
        {
            var row = await SendAsync(report, new { licenseKey, hardwareFingerprint, salesSyncQueueEmpty = empty });
            row.Id.Should().Be(initial.Id);
            row.OrderReturnsVersionAt.Should().Be(row.LastSeenAt);
            row.AppVersion.Should().Be("0.9.16");
            row.SalesSyncQueueEmpty.Should().Be(empty);
        }
        (await SendAsync(legacy, device)).SalesSyncQueueEmpty.Should().BeNull("eksik alan eski onayı düşürür");
        (await SendAsync(report, new { licenseKey, hardwareFingerprint, salesSyncQueueEmpty = true }))
            .SalesSyncQueueEmpty.Should().BeTrue();
        (await SendAsync("activate", device)).SalesSyncQueueEmpty.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task IlkTemizlemeCakisirsa_BosKuyrukKanitiKalmaz(bool? empty)
    {
        var (customer, license) = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var device = Guid.NewGuid().ToString("N");
        var manager = services.GetRequiredService<ActivationManager>();
        var initial = await manager.ActivateAsync(license.LicenseKey, customer.Id, device, null);
        var hook = new FirstClearConflict(async () =>
        {
            (await manager.HeartbeatAsync(license.LicenseKey, customer.Id, device, null, "0.9.16", true)).Should().BeTrue();
        });
        var options = new DbContextOptionsBuilder<LicenseDbContext>(
            services.GetRequiredService<DbContextOptions<LicenseDbContext>>()).AddInterceptors(hook).Options;
        await using var db = new LicenseDbContext(options);
        (await new ActivationManager(db).HeartbeatAsync(license.LicenseKey, customer.Id, device, null, "0.9.16", empty))
            .Should().BeTrue();
        hook.Fired.Should().BeTrue();
        var row = await db.Activations.AsNoTracking().SingleAsync(a => a.Id == initial.Id);
        row.OrderReturnsVersionAt.Should().BeNull();
        row.SalesSyncQueueEmpty.Should().BeNull();
    }

    // InMemory satır sürümü üretmediğinden araya giren kaydın ardından yalnız ilk yazımda çakışma üret.
    private sealed class FirstClearConflict(Func<Task> write) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fired) return result;
            Fired = true;
            await write();
            throw new DbUpdateConcurrencyException();
        }
    }

    [Fact]
    public async Task Activate_first_device_succeeds()
    {
        var (customer, license) = await SeedAsync(slots: 1);
        using var scope = _factory.Services.CreateScope();
        var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();

        var act = await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-1", "PC-1");
        act.Should().NotBeNull();
        act.HardwareFingerprint.Should().Be("fp-1");
    }

    [Fact]
    public async Task Activate_second_device_when_slots_1_throws_slot_full()
    {
        var (customer, license) = await SeedAsync(slots: 1);
        using var scope = _factory.Services.CreateScope();
        var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();

        await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-1", null);

        var act = async () => await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-2", null);
        var ex = await act.Should().ThrowAsync<ActivationManager.ActivationException>();
        ex.Which.Code.Should().Be("slot-full");
    }

    [Fact]
    public async Task Activate_after_deactivate_succeeds()
    {
        var (customer, license) = await SeedAsync(slots: 1);
        using var scope = _factory.Services.CreateScope();
        var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();

        await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-1", null);
        var ok = await mgr.DeactivateAsync(license.LicenseKey, customer.Id, "fp-1");
        ok.Should().BeTrue();

        var act = await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-2", null);
        act.HardwareFingerprint.Should().Be("fp-2");
    }

    [Fact]
    public async Task Activate_same_device_twice_returns_same_activation_and_updates_LastSeen()
    {
        var (customer, license) = await SeedAsync(slots: 1);
        using var scope = _factory.Services.CreateScope();
        var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();

        var first = await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-1", null);
        await Task.Delay(20);
        var second = await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-1", null);

        second.Id.Should().Be(first.Id);
        second.LastSeenAt.Should().BeAfter(first.ActivatedAt);
    }

    [Fact]
    public async Task Activate_revoked_license_throws()
    {
        var (customer, license) = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();

        var fresh = db.Licenses.Find(license.Id)!;
        fresh.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var act = async () => await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp", null);
        var ex = await act.Should().ThrowAsync<ActivationManager.ActivationException>();
        ex.Which.Code.Should().Be("license-revoked");
    }

    /// <summary>
    /// Two devices race to claim the last slot. With the optimistic-concurrency retry
    /// loop in ActivationManager exactly one must win and exactly one must see
    /// "slot-full". Without retry logic both could succeed and exceed the slot budget.
    /// </summary>
    [Fact]
    public async Task Activate_two_devices_racing_for_last_slot_yields_exactly_one_winner()
    {
        var (customer, license) = await SeedAsync(slots: 1);

        // Each task gets its own DI scope + DbContext so they truly contend at the
        // change tracker level, not within a single shared context.
        async Task<Result> Try(string fp)
        {
            using var scope = _factory.Services.CreateScope();
            var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();
            try
            {
                var act = await mgr.ActivateAsync(license.LicenseKey, customer.Id, fp, null);
                return new Result(true, null, act.Id);
            }
            catch (ActivationManager.ActivationException ex)
            {
                return new Result(false, ex.Code, null);
            }
        }

        // Fire both in parallel.
        var results = await Task.WhenAll(Try("fp-A"), Try("fp-B"));

        var winners = results.Where(r => r.Ok).ToList();
        var losers = results.Where(r => !r.Ok).ToList();

        winners.Should().HaveCount(1, "the single slot must be granted to exactly one device");
        losers.Should().HaveCount(1, "the other device must observe slot-full, not crash");
        losers[0].Code.Should().Be("slot-full");

        // DB should reflect exactly 1 active activation, never 2.
        using var verifyScope = _factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var active = db.Activations.Count(a => a.LicenseId == license.Id && a.DeactivatedAt == null);
        active.Should().Be(1);
    }

    private sealed record Result(bool Ok, string? Code, Guid? ActivationId);

    // ─── Phase 5d: legacy → new fingerprint migration ──────────────────

    [Fact]
    public async Task Activate_with_legacy_hash_migrates_existing_row_in_place()
    {
        var (customer, license) = await SeedAsync(slots: 1);

        // First activation under legacy fingerprint — pretend the customer was
        // activated before the SID migration shipped.
        using (var scope = _factory.Services.CreateScope())
        {
            var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();
            await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-legacy", "PC");
        }

        // Now the client upgrades — sends new fingerprint + the legacy one
        // alongside. Server must migrate the row, NOT consume a second slot.
        Activation result;
        using (var scope = _factory.Services.CreateScope())
        {
            var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();
            result = await mgr.ActivateAsync(
                license.LicenseKey, customer.Id, "fp-new", machineName: "PC",
                legacyFingerprint: "fp-legacy");
        }

        // Slot count still 1 (migrated, not added).
        using var verifyScope = _factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var active = await db.Activations
            .Where(a => a.LicenseId == license.Id && a.DeactivatedAt == null)
            .ToListAsync();
        active.Should().HaveCount(1);
        active[0].HardwareFingerprint.Should().Be("fp-new", "row should be migrated forward");
        active[0].Id.Should().Be(result.Id, "same row, just renamed");
    }

    [Fact]
    public async Task Heartbeat_with_legacy_hash_migrates_row_too()
    {
        var (customer, license) = await SeedAsync(slots: 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();
            await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-legacy", "PC");
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();
            var ok = await mgr.HeartbeatAsync(
                license.LicenseKey, customer.Id, hardwareFingerprint: "fp-new",
                legacyFingerprint: "fp-legacy");
            ok.Should().BeTrue();
        }

        using var verifyScope = _factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var row = await db.Activations.FirstAsync(a => a.LicenseId == license.Id && a.DeactivatedAt == null);
        row.HardwareFingerprint.Should().Be("fp-new");
    }

    [Fact]
    public async Task Heartbeat_stores_app_version_and_keeps_it_when_omitted()
    {
        var (customer, license) = await SeedAsync(slots: 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();
            await mgr.ActivateAsync(license.LicenseKey, customer.Id, "fp-1", "PC");
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();
            var ok = await mgr.HeartbeatAsync(
                license.LicenseKey, customer.Id, "fp-1", legacyFingerprint: null,
                appVersion: "9.9.9");
            ok.Should().BeTrue();
        }

        // Sürümsüz heartbeat (eski istemci / UA'sız istek) bilineni SİLMEMELİ.
        using (var scope = _factory.Services.CreateScope())
        {
            var mgr = scope.ServiceProvider.GetRequiredService<ActivationManager>();
            var ok = await mgr.HeartbeatAsync(license.LicenseKey, customer.Id, "fp-1");
            ok.Should().BeTrue();
        }

        using var verifyScope = _factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var row = await db.Activations.FirstAsync(a => a.LicenseId == license.Id && a.DeactivatedAt == null);
        row.AppVersion.Should().Be("9.9.9");
    }
}
