using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Services.Bank.Expectations.PaymentExpectationReaderTests.Kit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Expectations;

/// <summary>
/// Tahsis yazıcısı (<see cref="PaymentAllocationWriter"/>; banka havalesi spec'i 2026-10-10 §2.2, §4.2, §5.3; S3b planı Görev 6,
/// Karar 8, 9, 13, 17): okuyucunun tahsis görüntüsünden "Evet"in ve dekont onayının birimleri, tahsis satırları ve kayıt jetonu,
/// geri almanın kapsam jetonu. Dünya okuyucu testlerininkidir (<see cref="Kit"/>: üç sipariş 100'den ve ücret 80; PT 300, TBB
/// 380, Net 380; yayın s0'da, ilk istek t1 = s0 + 1 sa; kişi IG + TT, okuma IG'den). InMemory; jetonun gerçek SQL Server'da
/// çakışması <see cref="PaymentExpectationReaderRelationalTests"/>'te.
/// </summary>
public sealed class PaymentAllocationWriterTests
{
    private static readonly DateTimeOffset S0 = PaymentExpectationReaderTests.S0;
    private static readonly DateTimeOffset Now = PaymentExpectationReaderTests.Now;

    private static DateTimeOffset T(double hours) => PaymentExpectationReaderTests.T(hours);

    /// <summary>
    /// "Evet"in birimi kişi×kapsamdır (S3b planı Karar 8; §4.2, §2.2): aynı kapsamın <c>Delivered</c>'ı D (t1, 380) ve ondan
    /// yeni <c>Unconfirmed</c> U (t2; o4 eklenmiş, 480) birlikte seçilince tek birim olur, temsilci seçilenlerin istek anına göre
    /// en yenisi (müşteriye en son istenen, S3a Karar 8h): U. Birimin kalanı, net tutarı ve parası gelmiş tutarı temsilcinin
    /// satırındandır; D'ye yazılmış 100 kişi×kapsamın tahsisidir, ikisinden de düşer. Yalnız D seçilince temsilci D'dir. Başka
    /// yayının seçilen kaydı ikinci birimdir; birimler istek anı sırasıyla, seçimin sırasından bağımsız.
    /// </summary>
    [Fact]
    public async Task Delivered_ve_Unconfirmed_birlikte_secilince_tek_birim_temsilci_en_yeni()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var d = k.AddLease(orders, T(1));
        k.Allocate(d, 100m, T(1.5));
        var u = k.AddLease([.. orders, k.AddOrder()], T(2), state: PaymentRequestState.Unconfirmed);
        var other = k.AddLeaseInNewStream(T(3));
        var scope = Kit.SessionScope(k.Stream);

        var p = await k.ReadAsync(Now);

        PaymentAllocationWriter.ConfirmUnits(p, [d, u]).Should().Equal(
            new AllocationUnit(scope, u, T(2), Remaining: 380m, NetAmount: 480m, Paid: 100m, Shrunk: false));
        PaymentAllocationWriter.ConfirmUnits(p, [d]).Should().Equal(
            new AllocationUnit(scope, d, T(1), Remaining: 280m, NetAmount: 380m, Paid: 100m, Shrunk: false));
        PaymentAllocationWriter.ConfirmUnits(p, [other, u, d]).Select(x => x.Representative).Should().Equal(
            new[] { u, other }, "birimler istek anı sırasıyla");
    }

    /// <summary>
    /// "Evet" seçilen her <c>session:</c> kaydına tahsis yazar (§4.2; S3b planı Karar 8): süresi geçmiş E (yirmi gün önceki
    /// yayın) ve güvenilmez G (kirasız kayıt) seçilince birim alır, uygunluk sorulmaz. <c>cumulative</c> C'nin seçimi birim
    /// üretmez ("<c>cumulative</c> ve <c>legacy</c> seçimi tahsis üretmez").
    /// </summary>
    [Fact]
    public async Task Evet_birimi_secilen_suresi_gecmis_ve_guvenilmez_session_kaydini_alir()
    {
        using var k = new Kit();
        var e = k.AddLeaseInNewStream(S0.AddDays(-20));
        var backfill = k.AddStream(T(1));
        var g = k.AddBackfill([k.AddOrder(stream: backfill)], T(1.5), net: 150m, scope: Kit.SessionScope(backfill));
        var c = k.AddLease(k.AddOrders(), T(2), scope: PaymentRequestRules.CumulativeScope);

        var p = await k.ReadAsync(Now);

        Allocation(p, e).Should().BeEquivalentTo(new { Session = true, Expired = true, Eligible = false });
        Allocation(p, g).Should().BeEquivalentTo(new { Session = true, Eligible = false, OnlySetChanged = false });
        Allocation(p, c).Session.Should().BeFalse();
        PaymentAllocationWriter.ConfirmUnits(p, [e, g, c]).Select(x => (x.Representative, x.Remaining)).Should().Equal(
            new[] { (e, (decimal?)300m), (g, (decimal?)150m) },
            "seçilen süresi geçmiş ve güvenilmez session: kaydı birimdir, cumulative değildir");
    }

    /// <summary>
    /// Dekont onayının aday birimi (S3b planı Karar 9; §4.2 son paragrafı): okunan <c>session:</c>, süresi geçmemiş, uygun ya da
    /// yalnız kümesi değiştiği için güvenilmez kayıt, listede olsun olmasın. A: o1 iptal edildikten sonra 280 ödendi, kalan iki
    /// sipariş tahsisten sonra bağlandı; kalan 0, listelenmez, ama küçülmüştür (etkin 280 &lt; Net 380) ve adaydır, payı
    /// NetAmount − Paid = 100. B (uygun, 300) adaydır. Aday olmayanlar: kümesi değişmiş ama süresi geçmiş E ve kümesi değişmiş
    /// ama başka nedenle de güvenilmez G (üyesi başka kişiye kesişir). Kural
    /// (<see cref="PaymentExpectationMath.AllocateReceipt"/>) 100'lük dekontu A'ya yazar.
    /// </summary>
    [Fact]
    public async Task Dekont_birimi_kalani_sifir_bagli_kuculmus_kaydi_alir_suresi_gecmisi_ve_baska_nedenle_guvenilmezi_almaz()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        k.Cancel(orders[0], T(2));
        k.Allocate(a, 280m, T(3));
        k.Bind(orders[1], T(4));
        k.Bind(orders[2], T(4));
        var bStream = k.AddStream(T(4.5));
        var b = k.AddLease(
            [k.AddOrder(stream: bStream), k.AddOrder(stream: bStream), k.AddOrder(stream: bStream)], T(5),
            scope: Kit.SessionScope(bStream), threshold: null, fee: null);
        var e = k.AddLeaseInNewStream(S0.AddDays(-20));
        k.Cancel(k.OrdersOf(e)[0], S0.AddDays(-19));
        var gStream = k.AddStream(T(6));
        var gOrders = new[] { k.AddOrder(stream: gStream), k.AddOrder(stream: gStream), k.AddOrder(stream: gStream) };
        var g = k.AddLease(gOrders, T(6.5), scope: Kit.SessionScope(gStream), members: [k.Ig, k.Other]);
        k.Cancel(gOrders[0], T(7));

        var p = await k.ReadAsync(Now);

        Allocation(p, a).Should().BeEquivalentTo(new { Remaining = 0m, OnlySetChanged = true, Eligible = false, Listed = false },
            "kalanı 0 ve siparişleri bağlı küçülmüş kayıt listelenmez");
        Allocation(p, e).Should().BeEquivalentTo(new { OnlySetChanged = true, Expired = true });
        Allocation(p, g).Should().BeEquivalentTo(new { OnlySetChanged = false, Eligible = false, Expired = false });
        var units = PaymentAllocationWriter.ReceiptUnits(p);
        units.Should().Equal(
            new AllocationUnit(Kit.SessionScope(k.Stream), a, T(1), Remaining: 0m, NetAmount: 380m, Paid: 280m, Shrunk: true),
            new AllocationUnit(Kit.SessionScope(bStream), b, T(5), Remaining: 300m, NetAmount: 300m, Paid: 0m, Shrunk: false));
        PaymentExpectationMath.AllocateReceipt(units, 100m).Should().Equal(new AllocationLine(a, 100m));
    }

    /// <summary>
    /// Yazıcı (S3b planı Karar 8): kuralın satırlarını <c>Payment</c> tahsisi olarak yazar ve verilen birimlerin kapsamındaki
    /// vazgeçilmemiş bütün kayıtların jetonunu okuyucunun gördüğü sürümden bir artırır; kaydetmez. D (sürüm 2) ve U aynı
    /// kapsamda, yalnız D seçildi: 200'lük havale D'ye yazılır, D 3, U 2 olur; başka yayının W'si değişmez. Okuduktan sonra jeton
    /// artmışsa (aynı jetonlarla ikinci yazım) kayıt çakışır.
    /// </summary>
    [Fact]
    public async Task Yazici_satir_yazar_ve_jetonu_artirir()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var d = k.AddLease(orders, T(1));
        var u = k.AddLease(orders, T(2), state: PaymentRequestState.Unconfirmed);
        var w = k.AddLeaseInNewStream(T(3));
        k.SetVersion(d, 2);
        var payment = k.AddPayment(PaymentApprovalSource.BankHuman, 200m, T(5));
        var p = await k.ReadAsync(Now);
        var units = PaymentAllocationWriter.ConfirmUnits(p, [d]);
        var tokens = units.SelectMany(x => p.Tokens[x.Key]).ToList();
        var writer = new PaymentAllocationWriter(k.Db);

        await writer.WriteAsync(
            k.LicenseId, payment.Id, PaymentExpectationMath.AllocateConfirm(units, 200m), tokens, T(5), CancellationToken.None);

        (await k.Db.PaymentExpectationAllocations.AsNoTracking().CountAsync()).Should().Be(0, "yazıcı kaydetmez");
        Versions(k, d, u, w).Should().Equal(new[] { 2, 1, 1 }, "yazıcı kaydetmez");

        await k.Db.SaveChangesAsync();

        (await k.Db.PaymentExpectationAllocations.AsNoTracking().ToListAsync()).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new
            {
                LicenseId = k.LicenseId, PaymentId = (Guid?)payment.Id, ExpectationId = d,
                Kind = PaymentAllocationKind.Payment, Amount = 200m, CreatedAt = T(5), ReversedAt = (DateTimeOffset?)null,
            });
        Versions(k, d, u, w).Should().Equal(new[] { 3, 2, 1 }, "kapsamın vazgeçilmemiş bütün kayıtları bir artar");

        await writer.WriteAsync(k.LicenseId, payment.Id, [new AllocationLine(d, 10m)], tokens, T(6), CancellationToken.None);
        var stale = () => k.Db.SaveChangesAsync();

        await stale.Should().ThrowAsync<DbUpdateConcurrencyException>("jeton okunduktan sonra arttı");
    }

    /// <summary>
    /// Geri alma (S3b planı Karar 13, 17): tahsis <c>ReversedAt</c> alır; tahsisin kaydının kapsamındaki ve üyeleri kişiyle
    /// kesişen vazgeçilmemiş kayıtların jetonu bir artar (okuyucunun kişi kuralı: üye kesişimi, kopyalar ve grup). Tahsis
    /// vazgeçilmiş X'tedir (üyesi yalnız IG): D (IG + TT) ve U (üyesi yalnız TT, aynı kişinin öbür satırı) artar; okuyucunun
    /// değerlendirmediği ama jetonuna koyduğu D'den eski <c>Unconfirmed</c> V ve geri alma anında canlı kira F de artar
    /// (<c>finish</c> ile geri alma bu jetonlarda çarpışır). X, aynı kapsamdaki başka kişinin O'su ve başka yayının W'si aynı
    /// kalır. Kaydetmez. Geri alınmış tahsis yeniden geri alınmaz.
    /// </summary>
    [Fact]
    public async Task Geri_alma_kapsamin_vazgecilmemis_kayitlarinin_jetonunu_artirir()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var v = k.AddLease(orders, T(0.5), state: PaymentRequestState.Unconfirmed);
        var d = k.AddLease(orders, T(1));
        var x = k.AddLease(orders, T(1.5), state: PaymentRequestState.Sending, leaseUntil: T(1.5).AddMinutes(2),
            members: [k.Ig]);
        var allocation = k.Allocate(x, 100m, T(1.6));
        k.Abandon(x, T(1.7));
        var u = k.AddLease(orders, T(2), state: PaymentRequestState.Unconfirmed, members: [k.Tt]);
        var o = k.AddLease([k.AddOrder(customer: k.Other)], T(2.5), members: [k.Other]);
        var w = k.AddLeaseInNewStream(T(3));
        var f = k.AddLease(orders, T(6).AddMinutes(-1), state: PaymentRequestState.Sending, leaseUntil: T(6).AddMinutes(1));
        var writer = new PaymentAllocationWriter(k.Db);

        await writer.ReverseAsync([allocation], T(6), CancellationToken.None);

        Versions(k, v, d, u, f, x, o, w).Should().Equal(new[] { 1, 1, 1, 1, 1, 1, 1 }, "yazıcı kaydetmez");

        await k.Db.SaveChangesAsync();

        (await k.Db.PaymentExpectationAllocations.AsNoTracking().SingleAsync()).ReversedAt.Should().Be(T(6));
        Versions(k, v, d, u, f, x, o, w).Should().Equal(new[] { 2, 2, 2, 2, 1, 1, 1 },
            "kapsamın kişiyle kesişen vazgeçilmemiş bütün kayıtları (eski Unconfirmed ve canlı kira dahil) artar; vazgeçilmiş, "
            + "başka kişinin ve başka kapsamın kaydı aynı");

        var again = () => writer.ReverseAsync([allocation], T(7), CancellationToken.None);

        await again.Should().ThrowAsync<ArgumentException>("geri alınmış tahsis yeniden geri alınmaz");
    }

    /// <summary>Yazıcı DI kapsamından çözülür (Program.cs'in kaydı).</summary>
    [Fact]
    public void Yazici_DI_kapsamindan_cozulur()
    {
        using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<PaymentAllocationWriter>().Should().NotBeNull();
    }

    private static AllocationRow Allocation(PersonExpectations expectations, Guid record) =>
        PaymentExpectationReaderTests.Allocation(expectations, record);

    /// <summary>Kayıtların kaydedilmiş jetonları (izlemesiz: izleyicideki değişiklik görünmez), verilen sırayla.</summary>
    private static int[] Versions(Kit k, params Guid[] records) =>
        records.Select(id => k.Db.PaymentRequestRecords.AsNoTracking().Single(r => r.Id == id).Version).ToArray();
}
