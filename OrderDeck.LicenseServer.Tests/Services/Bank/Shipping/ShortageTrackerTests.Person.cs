using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// <see cref="ShortageTrackerTests"/>'in birleşik müşteri kısmı (spec 2026-12-21 §7.1; plan Görev 3), InMemory; tohum ve okuma
/// yardımcıları ana dosyada. <c>Shortage</c> kalkınca bağlı adımın eşik sorusu kişi havuzundan okunur
/// (<see cref="OrderDeck.LicenseServer.Services.Bank.Shipping.PersonThresholdPool"/>); anahtar kapalıyken bugünkü satır havuzu.
/// </summary>
public sealed partial class ShortageTrackerTests
{
    /// <summary>
    /// Bağlı adımın <c>Shortage</c> sorusu kalanı kapanınca kalkar ve eşik kişi havuzundan yeniden sorulur: A'nın satırının dosyası
    /// eşiğin (1000) altında, aynı kişinin B üyesinin açık dosyasıyla (600) üstünde ⇒ <c>BoundNeedsDecision(Threshold)</c>. B'nin
    /// dosyası salt okunur, dokunulmaz.
    /// </summary>
    [Fact]
    public async Task Shortage_kalkinca_esik_kisi_havuzundan_sorulur()
    {
        var (kit, stepId, fileB) = await PersonShortageLiftAsync(_factory);

        var settled = await RunnerSeed.LoadStepAsync(kit, stepId);
        (settled.State, settled.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold),
            "A'nın satırı eşiğin altında, kişi havuzu B'nin 600'üyle eşikte: eşik kişinindir");
        (await kit.ShipmentAsync(fileB)).Status.Should().Be(ShipmentStatus.Pending, "eşik sorusu salt okumadır");
    }

    /// <summary>Kişi kapsamı kapalıyken (<c>CustomerPersonScope:Enabled=false</c>) kalkmanın eşik sorusu bugünkü gibi satır havuzundan:
    /// A'nın satırı eşiğin altında ⇒ <c>Bound</c>.</summary>
    [Fact]
    public async Task Anahtar_kapaliyken_Shortage_kalkinca_esik_satir_havuzundan()
    {
        using var off = new ScopeOffShippingJobApiFactory();
        var (kit, stepId, _) = await PersonShortageLiftAsync(off);

        var settled = await RunnerSeed.LoadStepAsync(kit, stepId);
        (settled.State, settled.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null));
    }

    /// <summary>Vaka: eşik 1000; A ve B aynı grupta; B'nin açık dosyası 600. A'nın 5×100 + 80 isteğine 500 ⇒ <c>Shortage</c>, adım
    /// bağlıyken sorulmuş biçime getirilir; 80 kalanı kapatır, soru kalkar. Kit, adım ve B'nin dosyası.</summary>
    private static async Task<(Kit Kit, Guid StepId, Guid FileB)> PersonShortageLiftAsync(ApiFactory factory)
    {
        var kit = await BankKitAsync(factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var group = $"g-{Guid.NewGuid():N}";
        var a = await CustomerAsync(kit);
        await kit.WithDbAsync(async db =>
            (await db.WpfCustomerProjections.SingleAsync(p => p.LicenseId == kit.LicenseId && p.Id == a)).GroupId = group);
        var b = await RunnerSeed.MemberAsync(kit, group);
        var fileB = await RunnerSeed.FileWithOrdersAsync(kit, session, b, 600m);
        var (_, record) = await SeedRequestAsync(kit, session, a);
        var asked = (await ConfirmAsync(factory, kit, a, 500m, record)).Steps.Should().ContainSingle().Subject;
        asked.Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul: 500 < 580");
        await BindWhileAskingAsync(kit, asked.Id);

        await ConfirmAsync(factory, kit, a, 80m, record);

        return (kit, asked.Id, fileB);
    }

    /// <summary>Kişi kapsamı kapalı (<c>CustomerPersonScope:Enabled=false</c>) kargo işi fabrikası.</summary>
    private sealed class ScopeOffShippingJobApiFactory : ShippingJobApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?>(base.ExtraConfig) { ["CustomerPersonScope:Enabled"] = "false" };
    }
}
