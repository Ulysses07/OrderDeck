using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// <see cref="ShortageTrackerTests"/>'in birleşik müşteri kısmı (spec 2026-12-21 §7.1; plan Görev 3), InMemory; tohum ve okuma
/// yardımcıları ana dosyada. <c>Shortage</c> kalkınca bağlı adımın eşik sorusu kişi havuzundan okunur
/// (<see cref="OrderDeck.LicenseServer.Services.Bank.Shipping.PersonThresholdPool"/>); anahtar kapalıyken bugünkü satır havuzu.
/// Yazım düzeltmenin birleştirmesinden sonra geri almanın yeniden sorması da burada (spec 2026-12-22 §6).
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

    /// <summary>
    /// Yazım düzeltmeden sonra geri alma (yazım hatası düzeltme spec'i 2026-12-22 §6 okuyucu listesi; plan Görev 3): 500 + 80 T'ye
    /// istendi, iki ödemeyle kapandı. T R'ye birleşir (referanslar taşınır, T kopya olur); istek kaydı ve adımın müşteri anahtarı T'nin
    /// Id'siyle kalır. İkinci onayın geri alınması kalanı 80'e büyütür ve ilk adım <c>BoundNeedsDecision(Shortage)</c> ile yeniden
    /// sorulur, jeton + 1. Bu veride R'nin kendi kaydı yoktur ve etkin tutar kişiden bağımsızdır (Karar 8d): izleyici kaydın üyesini
    /// (T) R'ye çözmeseydi de (T'den okuma yalnız T'nin kaydını bulur) aynı sonuç çıkardı. Çözümü ayırt eden kardeşi
    /// <see cref="Birlesmis_T_nin_istegi_geri_almada_R_nin_ayni_kapsamdaki_odemesi_sayilir_sorulmaz"/>.
    /// </summary>
    [Fact]
    public async Task Birlesmis_T_nin_istegi_geri_almada_R_nin_kisisinden_yeniden_sorulur()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var paid = await PaidInTwoAsync(_factory, kit, session);
        var real = await CustomerAsync(kit);
        await MergeIntoAsync(kit, paid.Customer, real);
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(real), paid.Record)).Should().Be(0m,
            "ön koşul: R'nin okuması T'nin kaydını bulur");
        var bound = await RunnerSeed.LoadStepAsync(kit, paid.FirstStep);
        bound.State.Should().Be(PaymentShipmentStepState.Bound, "ön koşul");

        await RevertAsync(_factory, kit, paid.Second.TxId);

        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(real), paid.Record)).Should().Be(80m);
        var reopened = await RunnerSeed.LoadStepAsync(kit, paid.FirstStep);
        (reopened.State, reopened.Reason, reopened.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                bound.Version + 1),
            "birleşmeden sonra da geri alma T'nin ilk adımını Shortage ile yeniden sorar");
    }

    /// <summary>
    /// Geri almanın kalanı R'nin kişisinden okunur (yazım hatası düzeltme spec'i 2026-12-22 §6 okuyucu listesi; plan Görev 3): izleyici
    /// geri alınan tahsislerin kayıtlarının üyesini (T) asıl kayda (R) çözer, kişiyi ondan okur. Kardeşinin verisi; ek olarak
    /// birleşmeden sonra R'ye aynı yayında daha yeni bir istek (aynı beş sipariş + 80, üyesi R) yazılmış, ona banka kaynaklı olmayan
    /// ayrı bir 80 tahsis edilmiştir. İkinci onayın geri alınmasından sonra R'nin kişi×kapsamı 500 + 80 ile ödenmiş kalır: kalan 0,
    /// ilk adım <c>Bound</c>, jeton değişmez. Kişi T'den okunsaydı (kopya: yalnız T'nin kaydı, R'nin ödemesi görünmez) kalan 80 olur,
    /// adım yanlışlıkla yeniden sorulurdu.
    /// </summary>
    [Fact]
    public async Task Birlesmis_T_nin_istegi_geri_almada_R_nin_ayni_kapsamdaki_odemesi_sayilir_sorulmaz()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var paid = await PaidInTwoAsync(_factory, kit, session);
        var real = await CustomerAsync(kit);
        await MergeIntoAsync(kit, paid.Customer, real);
        var again = await RunnerSeed.RequestAsync(kit, Hex(real), session, paid.Orders, 80m, DateTimeOffset.UtcNow.AddHours(-1));
        await RunnerSeed.AllocateAsync(kit, await RunnerSeed.PaymentAsync(kit, 80m), again, 80m,
            DateTimeOffset.UtcNow.AddMinutes(-30));
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(real), again)).Should().Be(-80m,
            "ön koşul: R'nin kişi×kapsamı T'nin kaydının iki ödemesini ve R'nin ödemesini sayar (580 − 660)");
        var bound = await RunnerSeed.LoadStepAsync(kit, paid.FirstStep);
        bound.State.Should().Be(PaymentShipmentStepState.Bound, "ön koşul");

        await RevertAsync(_factory, kit, paid.Second.TxId);

        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(real), again)).Should().Be(0m, "580 − (500 + 80)");
        var kept = await RunnerSeed.LoadStepAsync(kit, paid.FirstStep);
        (kept.State, kept.Reason, kept.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, bound.Version),
            "kalan R'nin kişisinden okunur: kapsam R'nin ödemesiyle kapalı, adım sorulmaz");
        (await ChangesAsync(kit, paid.FirstStep)).Should().NotContain(c => c.Cause == Reopened);
    }

    /// <summary>Yazım düzeltmenin birleştirmesi gibi: <paramref name="wrong"/>'un referansları <paramref name="real"/>'a taşınır
    /// (<see cref="CustomerIdentityMerger.RepointReferencesAsync"/>) ve satır onun kopyası olur, tek kayıtta. Ödeme isteği kayıtları ve
    /// kargo adımları yeniden yazılmaz.</summary>
    private static Task MergeIntoAsync(Kit kit, Guid wrong, Guid real) =>
        kit.WithDbAsync(async db =>
        {
            await new CustomerIdentityMerger(db).RepointReferencesAsync(kit.LicenseId, wrong, real, CancellationToken.None);
            (await db.WpfCustomerProjections.SingleAsync(p => p.LicenseId == kit.LicenseId && p.Id == wrong)).MergedIntoId = real;
        });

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
