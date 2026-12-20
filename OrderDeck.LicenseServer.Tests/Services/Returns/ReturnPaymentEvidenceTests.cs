using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.Shared.Sales;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Returns;

/// <summary>
/// G08: iade alacağının matrahı siparişin kanıtlanmış ödemesinden çözülür (iade planı 2026-12-16 G08, "Ödeme kanıtı").
/// Güncel fiyat, <c>PaidPrice</c>, istek, kargo tarihi ya da karttaki serbest tutarlı iade tek başına tahsilat değildir.
/// Kural testi: InMemory yeterli, okuyucu yalnız okur. Kimlik alanları koşumda üretilir, kişisel veri yok.
///
/// <para>Net tutarlar G07'nin hesaplayıcısından (<see cref="ReturnPricing.Calculate"/>) gelir: hata müşterideyse
/// matrahtan tek dönüş ücreti (örnekte 150 ₺) düşer.</para>
/// </summary>
public sealed class ReturnPaymentEvidenceTests
{
    /// <summary>Lisansın düzenlenebilir dönüş ücreti (G07 örneği).</summary>
    private const decimal ReturnFee = 150m;

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Tek sağlam iade satırının alacağı, hata müşteride (G07).</summary>
    private static decimal Net(decimal eligible) =>
        ReturnPricing.Calculate([new PricedReturnLine(ReturnKind.Refund, false, null, eligible)], ourFault: false,
            fee: ReturnFee).Credit;

    [Fact]
    public async Task OdendiBin_DuzeltmeKanitsizArtmaz()
    {
        using var w = new World();
        var file = w.AddShipment();
        var order = w.AddOrder(1000m);
        var payment = w.AddPayment(1000m, T0.AddMinutes(30));
        var request = w.AddRecord([order], T0);
        w.Allocate(request, 1000m, payment);
        w.AddBankStep(order, payment, priceAtApproval: 1000m, file, T0.AddHours(1), request);

        // Ödendikten sonra 1000 → 1200: masaüstü ödendiği fiyatı PaidPrice'a yazar. Fark için yeni istek gider, parası gelmez.
        w.CorrectPrice(order, 1200m);
        order.PaidPrice.Should().Be(1000m);
        var difference = w.AddRecord([order], T0.AddHours(3));

        var unverified = (await w.ReadAsync(order))[order.Id];
        unverified.Should().Be(new ReturnPayment(true, 1000m));
        Net(unverified.EligibleAmount).Should().Be(850m);

        // +200 ayrı bir onaylı havaleyle yalnız bu siparişin fark isteğine tahsis edildi: doğrulandı.
        w.Allocate(difference, 200m, w.AddPayment(200m, T0.AddHours(4)));

        var verified = (await w.ReadAsync(order))[order.Id];
        verified.Should().Be(new ReturnPayment(true, 1200m));
        Net(verified.EligibleAmount).Should().Be(1050m);
    }

    [Theory]
    [InlineData(280, 2, 100)]
    [InlineData(180, 2, 0)]
    [InlineData(140, 1, 60)]
    public async Task IsteksizKarar_SecilenUrunlerVeKargo(int received, int selected, int expected)
    {
        using var w = new World();
        var payment = w.AddPayment(received, T0);
        var chosen = Enumerable.Range(0, selected).Select(_ => w.AddOrder(100m)).ToArray();
        var step = w.AddCardStep(payment, 80m, chosen);
        var excluded = w.AddOrder(300m);
        step.Orders.Add(new PaymentShipmentStepOrder
        {
            OrderId = excluded.Id, LicenseId = w.LicenseId, PriceAtApproval = excluded.Price, Excluded = true,
        });
        w.Db.SaveChanges();

        foreach (var order in chosen)
            (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(expected);
    }

    [Theory]
    [InlineData(280, 0)]
    [InlineData(360, 100)]
    public async Task IsteksizKarar_AyniOdemeninIkiKartindaHerUcretBirKezDusulur(int received, int expected)
    {
        using var w = new World();
        var payment = w.AddPayment(received, T0);
        var first = w.AddOrder(100m);
        var second = w.AddOrder(100m);
        w.AddCardStep(payment, 80m, first);
        w.AddCardStep(payment, 80m, second);

        (await w.ReadAsync(first))[first.Id].EligibleAmount.Should().Be(expected);
        (await w.ReadAsync(second))[second.Id].EligibleAmount.Should().Be(expected);
    }

    [Fact]
    public async Task KayipKartKarari_BilinmeyenKargoSifirSayilmaz()
    {
        using var w = new World();
        var order = w.AddOrder(100m);
        var step = w.AddCardStep(w.AddPayment(140m, T0), 80m, order);
        w.Db.BankDecisionEvents.RemoveRange(w.Db.BankDecisionEvents.Where(e => e.StepId == step.Id));
        w.Db.SaveChanges();

        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(0m);
    }

    [Fact]
    public async Task IsteksizKarar_BaskaIsteginTahsisatiIkinciKezSayilmaz()
    {
        using var w = new World();
        var payment = w.AddPayment(200m, T0);
        var order = w.AddOrder(100m);
        w.AddCardStep(payment, 80m, order);
        var other = w.AddRecord([w.AddOrder(100m)], T0);
        var allocation = w.Allocate(other, 100m, payment);
        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(20m);
        w.Reverse(allocation, T0.AddDays(1));
        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(100m);
    }

    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, 0)]
    public async Task KuculenKume_YalnizOnaydanOncekiIptalDusulur(bool cancelledBefore, int expected)
    {
        using var w = new World();
        var kept = w.AddOrder(100m);
        var other = w.AddOrder(100m);
        var request = w.AddRecord([kept, other], T0, fee: 80m);
        if (cancelledBefore) w.Cancel(other, T0.AddMinutes(10));
        var payment = w.AddPayment(180m, T0.AddMinutes(30));
        w.Allocate(request, 180m, payment);
        w.AddBankStep(kept, payment, 100m, w.AddShipment(), T0.AddHours(1), request);
        if (!cancelledBefore) w.Cancel(other, T0.AddHours(2));

        (await w.ReadAsync(kept))[kept.Id].EligibleAmount.Should().Be(expected);
    }

    [Fact]
    public async Task KuculenKume_UcretsizKargoEsigiKaybedilinceOnayUcretiDusulur()
    {
        using var w = new World();
        var kept = w.AddOrder(100m);
        var other = w.AddOrder(100m);
        var request = w.AddRecord([kept, other], T0);
        request.ShippingThresholdAtRequest = 150m;
        request.ShippingFeeAtRequest = 80m;
        request.RecipientPaysAtRequest = false;
        w.Cancel(other, T0.AddMinutes(10));
        var payment = w.AddPayment(140m, T0.AddMinutes(30));
        w.Allocate(request, 140m, payment);
        w.AddBankStep(kept, payment, 100m, w.AddShipment(), T0.AddHours(1), request);

        (await w.ReadAsync(kept))[kept.Id].EligibleAmount.Should().Be(60m);
    }

    [Fact]
    public async Task AyniKapsam_KargoVeBakiyeBirKez_DigerKisininTahsilatiHaric()
    {
        using var w = new World();
        var order = w.AddOrder(1000m);
        var other = w.AddRecord([order], T0);
        other.OwnerWpfCustomerId = w.AddCustomer(w.LicenseId).ToString("N");
        w.Allocate(other, 200m, w.AddPayment(200m, T0));
        var original = w.AddRecord([order], T0.AddMinutes(10), fee: 80m, applied: 100m);
        var reminder = w.AddRecord([order], T0.AddMinutes(20), fee: 80m, applied: 100m);
        var payment = w.AddPayment(400m, T0.AddMinutes(30));
        w.Allocate(original, 400m, payment);
        w.Allocate(reminder, 500m, null, PaymentAllocationKind.OffBank);
        w.AddBankStep(order, payment, 1000m, w.AddShipment(), T0.AddHours(1), original);

        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(920m);
    }

    [Fact]
    public async Task AyniKapsam_HatirlatmadakiTahsilatBirKezSayilir()
    {
        using var w = new World();
        var order = w.AddOrder(1000m);
        var session = Guid.NewGuid().ToString("N");
        var original = w.AddRecord([order], T0, scope: PaymentRequestRules.SessionScopePrefix + session);
        var reminder = w.AddRecord([order], T0.AddMinutes(20),
            scope: PaymentRequestRules.SessionScopePrefix + session.ToUpperInvariant());
        var copy = w.AddCustomer(w.LicenseId, mergedInto: w.Customer);
        original.Members.Add(new PaymentRequestMember
        {
            LicenseId = w.LicenseId, WpfCustomerId = copy.ToString("N"), ScopeKey = original.ScopeKey,
        });
        var first = w.AddPayment(400m, T0.AddMinutes(10));
        var last = w.AddPayment(600m, T0.AddMinutes(30));
        var part = w.Allocate(original, 400m, first);
        w.Allocate(reminder, 600m, last);
        w.AddBankStep(order, last, 1000m, w.AddShipment(), T0.AddHours(1), reminder);

        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(1000m);
        w.Reverse(part, T0.AddHours(2));
        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(600m);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task BagdanSonraHatirlatma_KargoBirKezDusulur(int count)
    {
        using var w = new World();
        var scope = PaymentRequestRules.SessionScopePrefix + Guid.NewGuid().ToString("N");
        var orders = Enumerable.Range(0, count).Select(_ => w.AddOrder(1000m / count)).ToArray();
        var original = w.AddRecord(orders, T0, fee: 80m, scope: scope);
        var first = w.AddPayment(480m, T0.AddMinutes(10));
        w.Allocate(original, 480m, first);
        w.AddBoundStep(first, original, orders);
        var reminder = w.AddRecord(orders, T0.AddHours(2), fee: 80m, scope: scope);
        var rest = w.Allocate(reminder, 600m, w.AddPayment(600m, T0.AddHours(3)));

        (await w.ReadAsync(orders)).Values.Should().OnlyContain(p => p.EligibleAmount == 1000m / count);
        w.Reverse(rest, T0.AddHours(4));
        (await w.ReadAsync(orders)).Values.Should().OnlyContain(p => p.EligibleAmount == (count == 1 ? 400m : 0m));

        w.Allocate(reminder, 200m, w.AddPayment(200m, T0.AddHours(5)));
        (await w.ReadAsync(orders)).Values.Should().OnlyContain(p => p.EligibleAmount == (count == 1 ? 600m : 0m));
    }

    [Fact]
    public async Task GenisleyenKapsam_YeniUrunTekBasinaDaEskiTahsisleriGorur()
    {
        using var w = new World();
        var scope = PaymentRequestRules.SessionScopePrefix + Guid.NewGuid().ToString("N");
        var orders = Enumerable.Range(0, 4).Select(_ => w.AddOrder(100m)).ToArray();
        var original = w.AddRecord(orders[..3], T0, fee: 80m, scope: scope);
        w.Allocate(original, 380m, w.AddPayment(380m, T0.AddMinutes(10)));
        var expanded = w.AddRecord(orders, T0.AddMinutes(20), fee: 80m, scope: scope);
        var last = w.AddPayment(100m, T0.AddMinutes(30));
        w.Allocate(expanded, 100m, last);
        w.AddBoundStep(last, expanded, orders);

        (await w.ReadAsync(orders[3]))[orders[3].Id].EligibleAmount.Should().Be(100m);
        (await w.ReadAsync(orders)).Values.Should().OnlyContain(p => p.EligibleAmount == 100m);
    }

    [Fact]
    public async Task EskiKesinIstek_YeniOnayinBelirsizTahsilatiniTekUruneYazmaz()
    {
        using var w = new World();
        var scope = PaymentRequestRules.SessionScopePrefix + Guid.NewGuid().ToString("N");
        var orders = new[] { w.AddOrder(100m), w.AddOrder(100m) };
        w.AddRecord([orders[0]], T0, scope: scope);
        var current = w.AddRecord(orders, T0.AddMinutes(10), PaymentRequestState.Unconfirmed, scope: scope);
        var payment = w.AddPayment(100m, T0.AddMinutes(30));
        w.Allocate(current, 100m, payment);
        w.AddBoundStep(payment, current, orders);
        w.Db.BankDecisionEvents.Add(new BankDecisionEvent
        {
            Id = Guid.NewGuid(), LicenseId = w.LicenseId, PaymentId = payment.Id, CreatedAt = payment.PaidAt,
            Action = BankDecisionActions.Confirmed, OrderSetReliable = true,
        });
        w.Db.SaveChanges();

        (await w.ReadAsync(orders)).Values.Should().OnlyContain(p => p.EligibleAmount == 0m);
        w.Allocate(current, 100m, w.AddPayment(100m, T0.AddHours(2)));
        (await w.ReadAsync(orders)).Values.Should().OnlyContain(p => p.EligibleAmount == 100m);
    }

    [Fact]
    public async Task KumulatifKarar_TahsisYoksaKartTahsilatiGecerlidir()
    {
        using var w = new World();
        var orders = new[] { w.AddOrder(100m), w.AddOrder(100m) };
        var request = w.AddRecord(orders, T0, fee: 80m);
        var step = w.AddCardStep(w.AddPayment(280m, T0.AddMinutes(10)), 80m, orders);
        foreach (var line in step.Orders) line.RecordId = request.Id;
        w.Db.SaveChanges();

        (await w.ReadAsync(orders)).Values.Should().OnlyContain(p => p.EligibleAmount == 100m);
    }

    [Fact]
    public async Task KarttaSayilmayanUrun_KesinBakiyeOdemesiniKorur()
    {
        using var w = new World();
        var paid = w.AddOrder(100m);
        w.AddRecord([paid], T0, applied: 100m);
        var other = w.AddOrder(200m);
        w.AddCardStep(w.AddPayment(280m, T0.AddMinutes(20)), 80m, [paid, other], paid.Id);

        var amounts = await w.ReadAsync(paid, other);
        amounts[paid.Id].EligibleAmount.Should().Be(100m);
        amounts[other.Id].EligibleAmount.Should().Be(200m);
    }

    [Fact]
    public async Task AyrilanKapsam_BaskaUrununTahsilatiEklenmez()
    {
        using var w = new World();
        var order = w.AddOrder(1000m);
        var first = w.AddRecord([order, w.AddOrder(400m)], T0);
        var second = w.AddRecord([order], T0.AddMinutes(30));
        var payment = w.AddPayment(600m, T0.AddHours(1));
        w.Allocate(first, 400m, w.AddPayment(400m, T0));
        w.Allocate(second, 600m, payment);
        w.AddBankStep(order, payment, 1000m, w.AddShipment(), T0.AddHours(1), second);
        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(600m);
    }

    [Fact]
    public async Task EksikTahsilat_YalnizKanitiKadar_TamamlanincaTam()
    {
        using var w = new World();
        var order = w.AddOrder(1000m);
        var file = w.AddShipment();
        var first = w.AddPayment(400m, T0);
        var request = w.AddRecord([order], T0, fee: 150m, applied: 150m);
        w.Allocate(request, 400m, first);
        w.AddBankStep(order, first, 1000m, file, T0.AddHours(1), request);
        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(400m);

        var rest = w.Allocate(request, 600m, w.AddPayment(600m, T0.AddHours(2)));
        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(1000m);
        w.Reverse(rest, T0.AddHours(3));
        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(400m);

        var direct = w.AddOrder(1000m);
        w.AddBankStep(direct, w.AddPayment(400m, T0), 1000m, file, T0.AddHours(1), record: null);
        (await w.ReadAsync(direct))[direct.Id].EligibleAmount.Should().Be(400m);
    }

    [Fact]
    public async Task EksikTahsilat_CokUrun_TamamiKarsilanmadanDagitilmaz()
    {
        using var w = new World();
        var order = w.AddOrder(1000m);
        var other = w.AddOrder(600m);
        var request = w.AddRecord([order, other], T0);
        var first = w.AddPayment(400m, T0);
        w.Allocate(request, 400m, first);
        w.AddBankStep(order, first, 1000m, w.AddShipment(), T0.AddHours(1), request);
        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(0m);
        w.Allocate(request, 1200m, w.AddPayment(1200m, T0.AddHours(2)));
        (await w.ReadAsync(order))[order.Id].EligibleAmount.Should().Be(1000m);
    }

    [Fact]
    public async Task Baglantisiz_IkisiDe200_SiparisTahminEdilmez()
    {
        using var w = new World();
        var file = w.AddShipment();

        // Aynı müşterinin iki ayrı ürünü 1000 ₺'ye ödendi: biri eski dekont akışıyla dosyaya bağlandı, öbürü banka onayıyla.
        var receipt = w.AddOrder(1000m);
        w.Link(receipt, file, T0);
        var bank = w.AddOrder(1000m);
        var payment = w.AddPayment(1000m, T0);
        w.AddBankStep(bank, payment, priceAtApproval: 1000m, file, T0.AddHours(1), record: null);

        // İkisi de 1000 → 800 düzeltildi; sahip kartta iki bağlantısız 200 ₺ iade yazdı. Kart sipariş kimliği tutmaz.
        w.CorrectPrice(receipt, 800m);
        w.CorrectPrice(bank, 800m);
        w.AddCardRefund(200m, T0.AddDays(1));
        w.AddCardRefund(200m, T0.AddDays(1));

        var result = await w.ReadAsync(receipt, bank);

        // Düzeltilmiş fiyat da karttaki iade de farkın geri ödendiğini siparişe bağlamaz: kanıtlanan 1000 ₺ kalır.
        foreach (var order in new[] { receipt, bank })
        {
            result[order.Id].Should().Be(new ReturnPayment(true, 1000m));
            Net(result[order.Id].EligibleAmount).Should().Be(850m);
        }

        w.Db.ChangeTracker.HasChanges().Should().BeFalse("okuyucu yazmaz");
        w.Db.CustomerBalanceTransactions.Count().Should().Be(2);
    }

    [Fact]
    public async Task Iptalli_Odenmemis_OncedenIadeEdilmis()
    {
        using var w = new World();
        var file = w.AddShipment();

        // Ödenmiş, kargolanmış, sonra iptal edilmiş: ödeme geçmişi var ama tutar sıfırlanır.
        var cancelled = w.AddOrder(1000m);
        var paid = w.AddPayment(1000m, T0);
        w.AddBankStep(cancelled, paid, priceAtApproval: 1000m, file, T0.AddHours(1), record: null);
        w.Cancel(cancelled, T0.AddDays(2));

        // Ödenmemiş: istek teslim edildi ama bakiyeden karşılanmadı; PaidPrice tek başına kanıt değil, dosya bağı yok.
        var unpaid = w.AddOrder(1000m, paidPrice: 1000m);
        w.AddRecord([unpaid], T0);

        // Önceden iade edilmiş: onay geri alındı (ödeme reddedildi, tahsis geri alındı, adım kapandı); kargolanmış dosyadaki
        // bağ duruyor. Eski dekont yolu bu bağla ödemeyi canlandırmaz.
        var refunded = w.AddOrder(1000m);
        var refundedPayment = w.AddPayment(1000m, T0);
        var request = w.AddRecord([refunded], T0);
        var allocation = w.Allocate(request, 1000m, refundedPayment);
        var step = w.AddBankStep(refunded, refundedPayment, priceAtApproval: 1000m, file, T0.AddHours(1), request);
        w.RevertApproval(refundedPayment, allocation, step, T0.AddDays(1));

        var result = await w.ReadAsync(cancelled, unpaid, refunded);

        result[cancelled.Id].Should().Be(new ReturnPayment(true, 0m));
        result[unpaid.Id].Should().Be(new ReturnPayment(false, 0m));
        result[refunded.Id].Should().Be(new ReturnPayment(false, 0m));
    }

    /// <summary>Geri alınan tahsis, ikinci talep, yalnız ücret, başka siparişin ödemesi ve kanıtsız PaidPrice ek alacak
    /// yaratmaz (G08 yeşil adımı).</summary>
    [Fact]
    public async Task KanitsizYollar_EkAlacakYaratmaz()
    {
        using var w = new World();
        var file = w.AddShipment();
        var order = w.AddOrder(1000m);
        w.Link(order, file, T0);
        w.CorrectPrice(order, 1200m);
        var other = w.AddOrder(500m);

        // İkinci talep: parası gelmedi.
        var second = w.AddRecord([order], T0.AddHours(1));
        // Geri alınan tahsis, ödemesiz kapanışlar ve reddedilmiş ödemenin tahsisi.
        var reversed = w.Allocate(second, 200m, w.AddPayment(200m, T0.AddHours(2)));
        w.Reverse(reversed, T0.AddHours(3));
        w.Allocate(second, 200m, payment: null, PaymentAllocationKind.Waived);
        w.Allocate(second, 200m, payment: null, PaymentAllocationKind.Cancelled);
        w.Allocate(second, 200m, w.AddPayment(200m, T0.AddHours(2), PaymentStatus.Rejected));
        // Yalnız ücret: 1200 + 50 isteğinde gelen 50 yalnız kargo ücretini karşılar.
        var feeOnly = w.AddRecord([order], T0.AddHours(4), fee: 50m);
        w.Allocate(feeOnly, 50m, w.AddPayment(50m, T0.AddHours(5)));
        // Çok ürünlü istekteki belirsiz fark satırlara dağıtılmaz; başka siparişin ödemesi bu siparişe yazılmaz.
        var both = w.AddRecord([order, other], T0.AddHours(6));
        w.Allocate(both, 200m, w.AddPayment(200m, T0.AddHours(7)));
        var otherOnly = w.AddRecord([other], T0.AddHours(6));
        w.Allocate(otherOnly, 500m, w.AddPayment(500m, T0.AddHours(7)));

        // Kanıtsız PaidPrice, kargo ücreti satırı, başka müşterinin ya da lisansın dosyası, başka lisansın siparişi.
        var unproven = w.AddOrder(1200m, paidPrice: 1200m);
        var fee = w.AddOrder(80m, shippingFee: true);
        w.Link(fee, file, T0);
        var stranger = w.AddCustomer(w.LicenseId);
        var wrongCustomer = w.AddOrder(1000m);
        w.Link(wrongCustomer, w.AddShipment(customer: stranger), T0);
        var otherLicense = w.AddLicense();
        var wrongLicense = w.AddOrder(1000m);
        w.Link(wrongLicense, w.AddShipment(licenseId: otherLicense), T0);
        var foreign = w.AddOrder(1000m, licenseId: otherLicense, customer: w.AddCustomer(otherLicense));
        w.Link(foreign, w.AddShipment(licenseId: otherLicense, customer: Guid.Parse(foreign.CustomerId)), T0);

        var result = await w.ReadAsync(order, other, unproven, fee, wrongCustomer, wrongLicense, foreign);

        result[order.Id].Should().Be(new ReturnPayment(true, 1000m));
        result[other.Id].Should().Be(new ReturnPayment(false, 0m));
        result[unproven.Id].Should().Be(new ReturnPayment(false, 0m));
        result[fee.Id].Should().Be(new ReturnPayment(false, 0m));
        result[wrongCustomer.Id].Should().Be(new ReturnPayment(false, 0m));
        result[wrongLicense.Id].Should().Be(new ReturnPayment(false, 0m));
        result[foreign.Id].Should().Be(new ReturnPayment(false, 0m));

        // Aynı düzenekte banka dışı kapanış (Elden, Papara) farkı doğrular.
        w.Allocate(second, 200m, payment: null, PaymentAllocationKind.OffBank);
        (await w.ReadAsync(order))[order.Id].Should().Be(new ReturnPayment(true, 1200m));
    }

    /// <summary>Masaüstünün ölçütü kapsam başına: bir kapsamda etiketi kapsayan son kesin (<c>Delivered</c>) isteğin tamamı
    /// bakiyeden düşüldüyse ödendi, öbür kapsamın sonraki isteği bunu düşürmez (<c>CorrectedPaymentRequests</c>);
    /// birleşmiş kopyanın siparişi asıl kaydın dosyasıyla geçerli bağdır.</summary>
    [Fact]
    public async Task TamBakiye_SonKesinIstek_VeKopyaMusteri()
    {
        using var w = new World();

        var byBalance = w.AddOrder(1000m);
        w.AddRecord([byBalance], T0, applied: 1000m);

        // Aynı kapsamda sonraki kesin istek kalanı müşteriden istedi: bakiyeyle ödendi sayılmaz.
        var laterAsked = w.AddOrder(1000m);
        w.AddRecord([laterAsked], T0, applied: 1000m);
        w.AddRecord([laterAsked], T0.AddHours(1));

        // Yayın kapsamının son isteği tamamen bakiyeden; sonraki kümülatif istek ödenmiş siparişi de kapsadı. Masaüstü
        // kapsam başına bakar: ödendi.
        var otherScope = w.AddOrder(1000m);
        w.AddRecord([otherScope], T0, applied: 1000m,
            scope: PaymentRequestRules.SessionScopePrefix + Guid.NewGuid().ToString("N"));
        w.AddRecord([otherScope], T0.AddHours(1));

        // Sonucu bilinmeyen istek kesin değil.
        var unconfirmed = w.AddOrder(1000m);
        w.AddRecord([unconfirmed], T0, PaymentRequestState.Unconfirmed, applied: 1000m);

        // Kopyanın Id'siyle kalmış sipariş, asıl kaydın dosyasına bağlı (eski dekont akışı).
        var copy = w.AddCustomer(w.LicenseId, mergedInto: w.Customer);
        var merged = w.AddOrder(1000m, customer: copy);
        w.Link(merged, w.AddShipment(), T0);

        var result = await w.ReadAsync(byBalance, laterAsked, otherScope, unconfirmed, merged);

        result[byBalance.Id].Should().Be(new ReturnPayment(true, 1000m));
        result[laterAsked.Id].Should().Be(new ReturnPayment(false, 0m));
        result[otherScope.Id].Should().Be(new ReturnPayment(true, 1000m));
        result[unconfirmed.Id].Should().Be(new ReturnPayment(false, 0m));
        result[merged.Id].Should().Be(new ReturnPayment(true, 1000m));
    }

    /// <summary>
    /// Tek lisanslı InMemory dünyası: sahibi, müşterisi ve yardımcı yazıcıları. Her yazım hemen kaydedilir.
    /// </summary>
    private sealed class World : IDisposable
    {
        public World()
        {
            LicenseId = AddLicense();
            Customer = AddCustomer(LicenseId);
        }

        public LicenseDbContext Db { get; } = new(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"return-evidence-{Guid.NewGuid():N}").Options);

        public Guid Owner { get; } = Guid.NewGuid();
        public Guid LicenseId { get; }
        public Guid Customer { get; }

        public void Dispose() => Db.Dispose();

        public Task<IReadOnlyDictionary<Guid, ReturnPayment>> ReadAsync(params Order[] orders) =>
            new ReturnPaymentEvidence(Db, new CustomerIdResolver(Db)).ReadAsync(LicenseId, orders, CancellationToken.None);

        public Guid AddLicense()
        {
            var id = Guid.NewGuid();
            Db.Licenses.Add(new License
            {
                Id = id, CustomerId = Owner, LicenseKey = $"LDK-RET-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = T0, ExpiresAt = T0.AddDays(30),
            });
            Db.SaveChanges();
            return id;
        }

        public Guid AddCustomer(Guid licenseId, Guid? mergedInto = null)
        {
            var id = Guid.NewGuid();
            Db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = licenseId, Platform = "instagram", Username = $"u_{id:N}", MergedIntoId = mergedInto,
                UpdatedAt = T0,
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Kargolanmış dosya; müşteri verilmezse dünyanın müşterisi, lisans verilmezse dünyanın lisansı.</summary>
        public Guid AddShipment(Guid? customer = null, Guid? licenseId = null)
        {
            var id = Guid.NewGuid();
            Db.Shipments.Add(new Shipment
            {
                Id = id, LicenseId = licenseId ?? LicenseId, CustomerId = (customer ?? Customer).ToString("N"),
                Status = ShipmentStatus.Shipped, CumulativeAmount = 1000m, CreatedAt = T0, ShippedAt = T0.AddDays(1),
                UpdatedAt = T0.AddDays(1),
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Basılmış, iptal edilmemiş sipariş.</summary>
        public Order AddOrder(
            decimal price, Guid? customer = null, Guid? licenseId = null, decimal? paidPrice = null, bool shippingFee = false)
        {
            var id = Guid.NewGuid();
            var order = new Order
            {
                Id = id, LicenseId = licenseId ?? LicenseId, CustomerId = (customer ?? Customer).ToString("N"),
                Platform = "instagram", Username = $"u_{id:N}", Code = "A1", Price = price, PaidPrice = paidPrice,
                IsShippingFee = shippingFee, AddedAt = T0, PrintedAt = T0, UpdatedAt = T0,
            };
            Db.Orders.Add(order);
            Db.SaveChanges();
            return order;
        }

        /// <summary>Eski dekont akışı ya da "Elle gir": etiket adımsız olarak dosyaya bağlandı.</summary>
        public void Link(Order order, Guid shipment, DateTimeOffset at)
        {
            order.ShipmentId = shipment;
            order.ShipmentSetAt = at;
            Db.SaveChanges();
        }

        /// <summary>Masaüstünün "Fiyatı düzelt"i: ödenmiş etiketin PaidPrice'ı ilk düzeltmede ödendiği fiyat olur.</summary>
        public void CorrectPrice(Order order, decimal price, bool paidFromBalance = false)
        {
            order.PaidPrice = LabelRules.PaidPriceOnCorrection(
                order.PaidPrice, order.Price, linkedToShipment: order.ShipmentId is not null, paidFromBalance);
            order.Price = price;
            order.PriceCorrectedAt = T0.AddHours(2);
            Db.SaveChanges();
        }

        public PaymentShipmentStep AddBoundStep(Payment payment, PaymentRequestRecord? record, Order[] orders)
        {
            var at = T0.AddHours(1);
            var file = AddShipment();
            var step = AddBankStep(orders[0], payment, orders[0].Price, file, at, record);
            foreach (var order in orders.Skip(1))
            {
                step.Orders.Add(new PaymentShipmentStepOrder
                {
                    OrderId = order.Id, LicenseId = LicenseId, PriceAtApproval = order.Price, RecordId = record?.Id,
                    BoundShipmentId = file, BoundSetAt = at,
                });
                order.ShipmentId = file;
                order.ShipmentSetAt = at;
            }
            Db.SaveChanges();
            return step;
        }

        public PaymentShipmentStep AddCardStep(Payment payment, decimal fee, params Order[] orders)
            => AddCardStep(payment, fee, orders, null);

        public PaymentShipmentStep AddCardStep(Payment payment, decimal fee, Order[] orders, Guid? alreadyPaid)
        {
            var step = AddBoundStep(payment, null, orders);
            step.LastRequestId = Guid.NewGuid();
            var debt = orders.Where(o => o.Id != alreadyPaid).Sum(o => o.Price) + fee;
            Db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, PaymentId = payment.Id, StepId = step.Id,
                CreatedAt = step.CreatedAt, Action = BankDecisionActions.ShipmentDecided,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    fee, debt, shownDifference = payment.Amount - debt,
                    orders = orders.Select(o => new { id = o.Id, price = o.Price, counted = o.Id != alreadyPaid }),
                }),
            });
            Db.SaveChanges();
            return step;
        }

        public void Cancel(Order order, DateTimeOffset at)
        {
            order.CancelledAt = at;
            order.CancelReason = "vazgecti";
            Db.SaveChanges();
        }

        public Payment AddPayment(decimal amount, DateTimeOffset at, PaymentStatus status = PaymentStatus.Approved)
        {
            var payment = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = Customer, Amount = amount, PaidAt = at,
                ReferansNo = $"r-{Guid.NewGuid():N}", Status = status, CreatedAt = at, UpdatedAt = at,
                ApprovedAt = status == PaymentStatus.Approved ? at : null,
                ApprovalSource = status == PaymentStatus.Approved ? PaymentApprovalSource.BankHuman : null,
                RejectedAt = status == PaymentStatus.Rejected ? at : null,
            };
            Db.Payments.Add(payment);
            Db.SaveChanges();
            return payment;
        }

        /// <summary>Banka onayının kargo adımı siparişi dosyaya bağladı: satırın bağı ve damgası siparişinkiyle aynı.</summary>
        public PaymentShipmentStep AddBankStep(
            Order order, Payment payment, decimal priceAtApproval, Guid shipment, DateTimeOffset at,
            PaymentRequestRecord? record)
        {
            var step = new PaymentShipmentStep
            {
                Id = Guid.NewGuid(), PaymentId = payment.Id, LicenseId = LicenseId, CustomerKey = order.CustomerId,
                State = PaymentShipmentStepState.Bound, Version = 1, CreatedAt = at, StateChangedAt = at,
            };
            step.Orders.Add(new PaymentShipmentStepOrder
            {
                OrderId = order.Id, LicenseId = LicenseId, RecordId = record?.Id, PriceAtApproval = priceAtApproval,
                BoundShipmentId = shipment, BoundSetAt = at,
            });
            Db.PaymentShipmentSteps.Add(step);
            order.ShipmentId = shipment;
            order.ShipmentSetAt = at;
            Db.SaveChanges();
            return step;
        }

        /// <summary>Onayın geri alınması: banka satırı reddedilir, tahsis geri alınır, adımın geri alması biter. Kargolanmış
        /// dosyadaki bağ çözülmez.</summary>
        public void RevertApproval(
            Payment payment, PaymentExpectationAllocation allocation, PaymentShipmentStep step, DateTimeOffset at)
        {
            payment.Status = PaymentStatus.Rejected;
            payment.RejectedAt = at;
            allocation.ReversedAt = at;
            step.State = PaymentShipmentStepState.Closed;
            step.StateChangedAt = at;
            step.Version++;
            Db.SaveChanges();
        }

        /// <summary>İstek kaydı: istekteki fiyatlar siparişlerin bugünkü fiyatı, PT = Σ fiyat, TBB = PT + ücret, bakiyeden
        /// düşülen <paramref name="applied"/>.</summary>
        public PaymentRequestRecord AddRecord(
            IReadOnlyList<Order> orders, DateTimeOffset at, PaymentRequestState state = PaymentRequestState.Delivered,
            decimal fee = 0m, decimal applied = 0m, string scope = PaymentRequestRules.CumulativeScope)
        {
            var id = Guid.NewGuid();
            var personKey = PaymentPersonKey.ForCanonical(Customer, null);
            var productTotal = orders.Sum(o => o.Price);
            var record = new PaymentRequestRecord
            {
                Id = id, LicenseId = LicenseId, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = Customer.ToString("N"),
                ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease, State = state,
                ProductTotal = productTotal, TotalBeforeBalance = productTotal + fee,
                NetAmount = productTotal + fee - applied, AppliedAmount = applied,
                FullyFromBalance = applied == productTotal + fee,
                RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, FinishedAt = at.AddMinutes(1),
                Version = 1,
                RecordOrders = orders
                    .Select(o => new PaymentRequestRecordOrder { LicenseId = LicenseId, OrderId = o.Id, PriceAtRequest = o.Price })
                    .ToList(),
            };
            Db.PaymentRequestRecords.Add(record);
            Db.SaveChanges();
            return record;
        }

        public PaymentExpectationAllocation Allocate(
            PaymentRequestRecord record, decimal amount, Payment? payment,
            PaymentAllocationKind kind = PaymentAllocationKind.Payment)
        {
            var allocation = new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, PaymentId = payment?.Id, ExpectationId = record.Id, Kind = kind,
                Amount = amount, CreatedAt = payment?.PaidAt ?? record.StartedAt.AddHours(1),
            };
            Db.PaymentExpectationAllocations.Add(allocation);
            Db.SaveChanges();
            return allocation;
        }

        public void Reverse(PaymentExpectationAllocation allocation, DateTimeOffset at)
        {
            allocation.ReversedAt = at;
            Db.SaveChanges();
        }

        /// <summary>Sahibin karttaki serbest tutarlı iadesi: sipariş kimliği ya da satış kapsamı taşımaz.</summary>
        public void AddCardRefund(decimal amount, DateTimeOffset at)
        {
            Db.CustomerBalanceTransactions.Add(new CustomerBalanceTransaction
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = Customer, Amount = amount, Kind = "refund-full",
                OriginalAmount = amount, CreatedByCustomerId = Owner, CreatedAt = at,
            });
            Db.SaveChanges();
        }
    }
}
