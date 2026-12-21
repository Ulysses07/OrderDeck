using System.Globalization;
using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// <see cref="ShippingStepDecideTests"/>'in birleşik müşteri kısmı (spec 2026-12-21 §7.1; plan Görev 3), InMemory; tohum ve okuma
/// yardımcıları ana dosyada. <c>normal</c> kararın eşik sorusu kişi havuzundan okunur
/// (<see cref="OrderDeck.LicenseServer.Services.Bank.Shipping.PersonThresholdPool"/>); anahtar kapalıyken bugünkü satır havuzu.
/// </summary>
public sealed partial class ShippingStepDecideTests
{
    /// <summary>
    /// Açık dosyada <c>normal</c> kararın eşik sorusu kişi havuzundan: A'nın satırının dosyası 200, eşiğin (1000) altında; aynı kişinin
    /// B üyesinin açık dosyasıyla (900) üstünde ⇒ <c>BoundNeedsDecision(Threshold)</c>. B'nin dosyası salt okunur, dokunulmaz.
    /// </summary>
    [Fact]
    public async Task Normal_kararinda_esik_kisi_havuzundan_sorulur()
    {
        var (kit, stepId, fileB) = await PersonThresholdDecideAsync(_factory);

        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold),
            "A'nın satırı 200, kişi havuzu 1100: eşik kişinindir");
        (await kit.ShipmentAsync(fileB)).Status.Should().Be(ShipmentStatus.Pending, "eşik sorusu salt okumadır");
    }

    /// <summary>Kişi kapsamı kapalıyken (<c>CustomerPersonScope:Enabled=false</c>) <c>normal</c> kararın eşiği bugünkü gibi satır
    /// havuzundan: 200 &lt; 1000 ⇒ <c>Bound</c>.</summary>
    [Fact]
    public async Task Anahtar_kapaliyken_normal_kararinda_esik_satir_havuzundan()
    {
        using var off = new ScopeOffBankTransfersApiFactory();
        var (kit, stepId, _) = await PersonThresholdDecideAsync(off);

        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null));
    }

    /// <summary>Vaka: eşik 1000; A ve B aynı grupta; B'nin açık dosyası 900; A'nın 200'lük siparişi seçimsiz
    /// <c>BoundNeedsDecision(OrdersChanged)</c> adımın kendi bağıyla açık dosyada. Uçtan <c>normal</c> karar (200). Kit, adım ve B'nin
    /// dosyası.</summary>
    private static async Task<(Kit Kit, Guid StepId, Guid FileB)> PersonThresholdDecideAsync(ApiFactory factory)
    {
        var kit = await BankKitAsync(factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var group = $"g-{Guid.NewGuid():N}";
        var a = await CustomerAsync(kit, group: group);
        var b = await CustomerAsync(kit, group: group);
        var fileB = await RunnerSeed.FileWithOrdersAsync(kit, session, b, 900m);
        var (stepId, file, _) = await BoundAskingAsync(kit, a, PaymentShipmentStepReason.OrdersChanged, price: 200m, session: session);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var shipment = await kit.ShipmentAsync(file);

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("normal", step.Version, shipmentVersion: shipment.Version)));
        result.Decision.Should().Be("normal");

        return (kit, stepId, fileB);
    }

    /// <summary>Kişi kapsamı kapalı (<c>CustomerPersonScope:Enabled=false</c>) <see cref="BankTransfersApiFactory"/> eşi.</summary>
    private sealed class ScopeOffBankTransfersApiFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["OrderDeck:Bank:StaleFeedAfterMinutes"] =
                BankTransfersApiFactory.StaleFeedAfterMinutes.ToString(CultureInfo.InvariantCulture),
            [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel,
            ["CustomerPersonScope:Enabled"] = "false",
        };
    }
}
