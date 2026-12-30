using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tools;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Tools;

/// <summary>
/// <c>product-barcode-readiness</c> — ürün barkodu bayrağından önceki salt okunur cihaz sürümü kanıtı (tasarım
/// 2026-12-28 §5.5). Kanıt kuralı <c>enable-order-returns</c>'ünkiyle aynı: son bildirim sürümlüydü
/// (<c>OrderReturnsVersionAt == LastSeenAt</c>) ve sürüm alt sınırda. Sayım lisans başınadır; makine adı ve parmak izi
/// çıktıya girmez.
/// </summary>
public sealed class ProductBarcodeReadinessTests
{
    private static LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static Activation Device(Guid licenseId, string? version, bool proven, bool active = true)
    {
        var seen = DateTimeOffset.UtcNow.AddHours(-1);
        return new Activation { Id = Guid.NewGuid(), LicenseId = licenseId, HardwareFingerprint = $"hw-{Guid.NewGuid():N}", MachineName = $"pc-{Guid.NewGuid():N}",
            ActivatedAt = seen.AddDays(-3), LastSeenAt = seen, AppVersion = version, OrderReturnsVersionAt = proven ? seen : null, DeactivatedAt = active ? null : seen };
    }

    [Fact]
    public async Task Hazir_EtkinCihazlarinHepsiKanitliVeAltSinirda()
    {
        await using var db = NewDb();
        var license = Guid.NewGuid();
        db.Activations.AddRange(Device(license, "0.9.16", proven: true), Device(license, "0.9.15", proven: true, active: false));
        await db.SaveChangesAsync();
        var output = new StringWriter();
        (await ProductBarcodeReadiness.RunAsync(db, "0.9.16", output, default)).Should().Be(0);
        output.ToString().Should().Contain("Sonuç: HAZIR — ProductBarcodes__Enabled=true yapılabilir.").And.NotContain("HAZIR DEĞİL").And.NotContain("pc-").And.NotContain("hw-");
    }

    [Fact]
    public async Task HazirDegil_EskiYaDaKanitsizCihazLisansiylaSayilir()
    {
        await using var db = NewDb();
        var (old, unproven) = (Guid.NewGuid(), Guid.NewGuid());
        db.Activations.AddRange(Device(old, "0.9.15", proven: true), Device(unproven, "0.9.16", proven: false), Device(unproven, null, proven: true));
        await db.SaveChangesAsync();
        var output = new StringWriter();
        (await ProductBarcodeReadiness.RunAsync(db, "0.9.16", output, default)).Should().Be(1);
        output.ToString().Should().Contain($"Lisans {old}: etkin cihaz 1; eski 1; doğrulanamayan 0")
            .And.Contain($"Lisans {unproven}: etkin cihaz 2; eski 0; doğrulanamayan 2").And.Contain("Sonuç: HAZIR DEĞİL").And.NotContain("pc-");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sürüm")]
    public async Task AltSinirTanimsizYaDaBozuk_2(string? min)
    {
        await using var db = NewDb();
        (await ProductBarcodeReadiness.RunAsync(db, min, new StringWriter(), default)).Should().Be(2);
    }
}
