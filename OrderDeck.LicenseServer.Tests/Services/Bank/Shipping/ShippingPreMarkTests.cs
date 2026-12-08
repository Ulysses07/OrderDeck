using FluentAssertions;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Sipariş seçme kartının ön işareti, yeterliliği ve işaretsiz bilgisi (banka havalesi spec'i 2026-10-10 §4.6.2 "Ön işaret
/// yalnız kimliği bilinen adaya konur", "Tutar yalnız yeterliliği gösterir", "İşaretsiz bilgi", "Önek sırası"; §15 Testler "Ön
/// işaret"; S3d planı Görev 10), saf: <see cref="ShippingPreMark.Compute"/> veritabanı okumaz. Kargo ayarı eşik 500, ücret 80,
/// alıcı-öder kapalı: işaretlenecek kümenin borcu ürün toplamı + <c>ShippingRules.FeeToRequest</c> (toplam eşiğin altındaysa 80).
/// Siparişler varsayılan 100'lük; yayınlar ve anlar sabit, Id'ler üretilir.
/// </summary>
public sealed class ShippingPreMarkTests
{
    private static readonly ShippingRulesDto Rules = new(Threshold: 500m, Fee: 80m, RecipientPays: false);

    private static readonly DateTimeOffset Morning = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlySet<Guid> NoRequest = new HashSet<Guid>();

    /// <summary>(a) <c>session:</c> kapsamlı kaydın kümesi (§16-5): onayda seçilen kayıtların siparişlerinin güncel aday kümesiyle
    /// kesişimi koşulsuz işaretlenir, ödeme borcundan çok küçük olsa da (<c>shortBy</c> yok); artık aday olmayan (başka dosyaya
    /// bağlanmış) sipariş kesişimde yoktur, istekteki <c>blocked</c> sipariş (başka satırın açık adımı) işaret almaz, istek dışı
    /// aday da almaz. Tür <c>request</c>, Id'ler önek sırasıyla.</summary>
    [Fact]
    public void Session_kaydin_bagsiz_kumesi_isaretli_odeme_kucuk_olsa_da()
    {
        var stream = Stream(Morning);
        var a = Order(stream, 1);
        var b = Order(stream, 2);
        var blocked = Order(stream, 3, blocked: true);
        var outside = Order(Stream(Morning.AddDays(1)), 1);
        var requested = new HashSet<Guid> { b.Id, a.Id, blocked.Id, Guid.NewGuid() };

        var result = ShippingPreMark.Compute([outside, b, blocked, a], requested, requestAllSession: true, payment: 50m, Rules);

        result.PreMarked.Should().BeEquivalentTo(new ShippingPreMarkDto(ShippingPreMark.RequestKind, [a.Id, b.Id]),
            o => o.WithStrictOrdering(), "kimlik istekten: kesişim, blocked hariç");
        result.ShortBy.Should().BeNull("session: kümesi koşulsuz işaretlenir, yeterlilik sınanmaz");
        ShippingPreMark.RequestKind.Should().Be("request");
    }

    /// <summary>Tutar yalnız geri çeker (§4.6.2 "Tutar yalnız yeterliliği gösterir"): <c>cumulative</c> (ya da <c>legacy</c>)
    /// kaydın (a) kümesi ve (b)'nin tek yayını, ödeme işaretlenecek kümenin borcundan küçükse işaretlenmez, <c>shortBy</c> farktır.
    /// 5×100 tek yayın, eşik 500 (ücret doğmaz), 280 ⇒ işaretsiz, <c>shortBy</c> 220 ("ikisini ödüyorum" diyen müşterinin üç
    /// ödenmemiş ürünü tek tıkla kargoya girmesin). Ödeme borca yetince işaret konur. Borcun ücreti istenecek ücrettir: iki
    /// sipariş 200 + 80; 279 ⇒ 1 az.</summary>
    [Fact]
    public void Cumulative_kumesi_ve_tek_yayinin_hepsi_odeme_borctan_kucukse_isaretsiz_shortBy()
    {
        var stream = Stream(Morning);
        var five = Enumerable.Range(1, 5).Select(i => Order(stream, i)).ToList();
        var requested = five.Select(o => o.Id).ToHashSet();
        var ids = five.Select(o => o.Id).ToList();

        var cumulative = ShippingPreMark.Compute(five, requested, requestAllSession: false, 280m, Rules);
        (cumulative.PreMarked, cumulative.ShortBy).Should().Be(((ShippingPreMarkDto?)null, (decimal?)220m),
            "500 eşikte: ücret yok, borç 500; 280 ondan 220 az");

        var single = ShippingPreMark.Compute(five, NoRequest, requestAllSession: false, 280m, Rules);
        (single.PreMarked, single.ShortBy).Should().Be(((ShippingPreMarkDto?)null, (decimal?)220m), "(b) da yeterlilikten geçer");

        ShippingPreMark.Compute(five, requested, false, 500m, Rules).PreMarked.Should().BeEquivalentTo(
            new ShippingPreMarkDto(ShippingPreMark.RequestKind, ids), o => o.WithStrictOrdering());
        var enough = ShippingPreMark.Compute(five, NoRequest, false, 500m, Rules);
        enough.PreMarked.Should().BeEquivalentTo(new ShippingPreMarkDto(ShippingPreMark.SingleStreamKind, ids),
            o => o.WithStrictOrdering());
        enough.ShortBy.Should().BeNull();

        var two = five.Take(2).ToList();
        var twoIds = two.Select(o => o.Id).ToHashSet();
        ShippingPreMark.Compute(two, twoIds, false, 280m, Rules).PreMarked.Should().NotBeNull("200 + 80 = 280");
        var shortByOne = ShippingPreMark.Compute(two, twoIds, false, 279m, Rules);
        (shortByOne.PreMarked, shortByOne.ShortBy).Should().Be(((ShippingPreMarkDto?)null, (decimal?)1m));
    }

    /// <summary>(b) İstek yoksa (ya da seçilen isteğin bağsız kısmı adaylarda yoksa: (a) boş) kişinin bütün bağsız siparişleri tek
    /// bir yayındaysa hepsi işaretlenir: aynı yayının kargo ücreti satırı da (ön işaret kuralı ona da uygulanır), <c>blocked</c>
    /// satır hariç; borç işaretlenecek kümeninkidir (200 + 80). Tür <c>single-stream</c> (tasarımın <c>singleStream</c>'i, S3a'nın
    /// kebab tel kuralı). Bağsızlar iki yayındaysa hiçbiri işaretli gelmez, <c>shortBy</c> da yok.</summary>
    [Fact]
    public void Istek_yoksa_ve_bagsizlar_tek_yayindaysa_hepsi_isaretli_cok_yayinda_hicbiri()
    {
        var stream = Stream(Morning);
        var x = Order(stream, 1);
        var y = Order(stream, 2);
        var fee = Order(stream, 3, price: 80m, shippingFee: true);
        var blocked = Order(stream, 4, blocked: true);
        var orders = new List<PreMarkOrder> { blocked, fee, y, x };

        var result = ShippingPreMark.Compute(orders, NoRequest, requestAllSession: false, 280m, Rules);
        result.PreMarked.Should().BeEquivalentTo(new ShippingPreMarkDto(ShippingPreMark.SingleStreamKind, [x.Id, y.Id, fee.Id]),
            o => o.WithStrictOrdering(), "tek yayının bağsızları, ücret satırı dahil, blocked hariç");
        result.ShortBy.Should().BeNull();
        ShippingPreMark.SingleStreamKind.Should().Be("single-stream");

        ShippingPreMark.Compute(orders, new HashSet<Guid> { Guid.NewGuid() }, requestAllSession: true, 280m, Rules).PreMarked
            .Should().BeEquivalentTo(result.PreMarked, "seçilen isteğin bağsız kısmı adaylarda yoksa (a) boştur, (b) bakılır");

        var other = Order(Stream(Morning.AddDays(1)), 1);
        var many = ShippingPreMark.Compute([x, y, other], NoRequest, requestAllSession: false, 1000m, Rules);
        (many.PreMarked, many.ShortBy).Should().Be(((ShippingPreMarkDto?)null, (decimal?)null), "çok yayında hiçbiri");
    }

    /// <summary>İşaretsiz bilgi (§4.6.2): en eskiden önek (tutarı ücretle tam karşılayan ilk önek) ve son yayın (en yeni yayının
    /// bağsızları: ürün toplamı, ücret, fark = ödeme − borç); ikisi de satır işaretlemez. Eski 2×100 + yeni 3×100, 280 ⇒ önek
    /// {2, 200, 80}, son yayın {300, 80, −100}, işaret yok (iki yayın, tutar tam tutsa da). 290 ⇒ tam karşılayan önek yok (180, 280,
    /// 380, 480, 500), önek dönmez; son yayın {300, 80, −90}.</summary>
    [Fact]
    public void Onek_ve_son_yayin_yalniz_bilgi_tam_karsilayan_onek_yoksa_donmez()
    {
        var old = Stream(Morning);
        var latest = Stream(Morning.AddDays(1));
        var orders = new List<PreMarkOrder>
        {
            Order(latest, 1), Order(old, 1), Order(latest, 2), Order(old, 2), Order(latest, 3),
        };

        var exact = ShippingPreMark.Compute(orders, NoRequest, requestAllSession: false, 280m, Rules);
        exact.PreMarked.Should().BeNull("önek ve son yayın yalnız bilgidir: iki yayında işaret yok");
        exact.ShortBy.Should().BeNull();
        exact.OldestPrefix.Should().Be(new ShippingPrefixDto(OrderCount: 2, ProductTotal: 200m, Fee: 80m));
        exact.LastStream.Should().Be(new ShippingLastStreamDto(latest.Id, ProductTotal: 300m, Fee: 80m, Difference: -100m));

        var none = ShippingPreMark.Compute(orders, NoRequest, requestAllSession: false, 290m, Rules);
        none.OldestPrefix.Should().BeNull("tam karşılayan önek yok");
        none.LastStream.Should().Be(new ShippingLastStreamDto(latest.Id, 300m, 80m, -90m));
    }

    /// <summary>Önek sırası açık zaman sütunlarıyla (§4.6.2 "Önek sırası"): yayının başlangıcı, yayın içinde <c>AddedAt</c>,
    /// eşitlikte Id. Erken başlayan yayının geç eklenmiş 150'liği geç başlayan yayının erken eklenmiş 100'lüğünden önce gelir (230
    /// ⇒ {1, 150, 80}; yalnız <c>AddedAt</c>'e bakılsaydı önek olmazdı); yayın içinde erken eklenen önce (180 ⇒ {1, 100, 80});
    /// <c>AddedAt</c> eşitse küçük Id önce.</summary>
    [Fact]
    public void Onek_sirasi_StartedAt_sonra_AddedAt_sonra_Id()
    {
        var early = Stream(Morning);
        var late = Stream(Morning.AddHours(2));
        var lateAdded = Order(early, minute: 300, price: 150m);
        var earlyAdded = Order(late, minute: 10, price: 100m);
        ShippingPreMark.Compute([earlyAdded, lateAdded], NoRequest, false, 230m, Rules).OldestPrefix
            .Should().Be(new ShippingPrefixDto(1, 150m, 80m), "önce yayının başlangıcı");

        var stream = Stream(Morning);
        var second = Order(stream, minute: 20, price: 120m);
        var first = Order(stream, minute: 10, price: 100m);
        ShippingPreMark.Compute([second, first], NoRequest, false, 180m, Rules).OldestPrefix
            .Should().Be(new ShippingPrefixDto(1, 100m, 80m), "yayın içinde AddedAt");

        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() }.Order().ToList();
        var tie = Stream(Morning);
        var small = Order(tie, minute: 10, price: 100m, id: ids[0]);
        var big = Order(tie, minute: 10, price: 130m, id: ids[1]);
        ShippingPreMark.Compute([big, small], NoRequest, false, 180m, Rules).OldestPrefix
            .Should().Be(new ShippingPrefixDto(1, 100m, 80m), "eşit AddedAt'te Id");
        ShippingPreMark.Compute([big, small], NoRequest, false, 210m, Rules).OldestPrefix
            .Should().BeNull("130'luk önce gelseydi 210 tam karşılardı");
    }

    /// <summary>Kargo ücreti satırı (§4.6.2 "Kargo ücreti satırı"): listelenir ve seçilebilir, ön işaret kuralı ona da uygulanır
    /// (seçilen isteğin kümesindeyse işaretlenir); toplamlara ve farka girmez: yeterliliğin borcu ürünler + istenecek ücrettir (200 +
    /// 80; satırın 80'i ikinci kez sayılsaydı 360 olurdu), önek ve son yayın onu saymaz, toplama girenler
    /// (<see cref="ShippingPreMark.Counted"/>) onsuzdur. (b)'nin tek yayın hesabına da girmez: başka yayındaki ücret satırı tek
    /// yayını bozmaz, o yayının dışında olduğu için işaret almaz.</summary>
    [Fact]
    public void Ucret_satiri_listelenir_secilebilir_toplama_girmez()
    {
        var stream = Stream(Morning);
        var a = Order(stream, 1);
        var b = Order(stream, 2);
        var fee = Order(stream, 3, price: 80m, shippingFee: true);
        var all = new List<PreMarkOrder> { a, b, fee };
        var requested = all.Select(o => o.Id).ToHashSet();

        ShippingPreMark.Compute(all, requested, requestAllSession: true, 10m, Rules).PreMarked.Should().BeEquivalentTo(
            new ShippingPreMarkDto(ShippingPreMark.RequestKind, [a.Id, b.Id, fee.Id]), o => o.WithStrictOrdering(),
            "ücret satırı da işaretlenir");
        ShippingPreMark.Compute(all, requested, requestAllSession: false, 280m, Rules).PreMarked
            .Should().NotBeNull("borç 200 + 80: ücret satırı borca girmez");
        ShippingPreMark.Compute(all, requested, requestAllSession: false, 279m, Rules).ShortBy.Should().Be(1m);

        ShippingPreMark.Counted(all).Should().Equal(a, b);
        var info = ShippingPreMark.Compute(all, NoRequest, requestAllSession: false, 280m, Rules);
        info.OldestPrefix.Should().Be(new ShippingPrefixDto(2, 200m, 80m));
        info.LastStream.Should().Be(new ShippingLastStreamDto(stream.Id, 200m, 80m, 0m));

        var lone = Order(Stream(Morning.AddDays(1)), 1, price: 80m, shippingFee: true);
        ShippingPreMark.Compute([a, b, lone], NoRequest, requestAllSession: false, 280m, Rules).PreMarked.Should().BeEquivalentTo(
            new ShippingPreMarkDto(ShippingPreMark.SingleStreamKind, [a.Id, b.Id]), o => o.WithStrictOrdering(),
            "başka yayındaki ücret satırı tek yayını bozmaz, işaret de almaz");
    }

    /// <summary>Ödenmiş istekteki sipariş (<c>paidRequest</c>, §4.6.2): ayrı grupta, işaretsiz ve toplamsız gelir; (b)'yi bozmaz.
    /// Başka yayındaki <c>paidRequest</c> tek yayını bozmaz ve son yayın sayılmaz (en yeni yayın toplama giren siparişlerin
    /// yayını), aynı yayındaki işaret almaz; önek ve toplama girenler onu saymaz.</summary>
    [Fact]
    public void Odenmis_istekteki_siparis_ayri_isaretsiz_toplamsiz_b_yi_bozmaz()
    {
        var stream = Stream(Morning);
        var newer = Stream(Morning.AddDays(1));
        var a = Order(stream, 1);
        var b = Order(stream, 2);
        var paid = Order(newer, 1, paidRequest: true);

        var result = ShippingPreMark.Compute([paid, a, b], NoRequest, requestAllSession: false, 280m, Rules);
        result.PreMarked.Should().BeEquivalentTo(new ShippingPreMarkDto(ShippingPreMark.SingleStreamKind, [a.Id, b.Id]),
            o => o.WithStrictOrdering(), "paidRequest (b)'nin tek yayın hesabına girmez, işaret almaz");
        result.OldestPrefix.Should().Be(new ShippingPrefixDto(2, 200m, 80m));
        result.LastStream.Should().Be(new ShippingLastStreamDto(stream.Id, 200m, 80m, 0m),
            "yalnız paidRequest'i olan yayın son yayın sayılmaz");
        ShippingPreMark.Counted([paid, a, b]).Should().Equal(a, b);

        var paidSame = Order(stream, 3, paidRequest: true);
        ShippingPreMark.Compute([a, b, paidSame], NoRequest, requestAllSession: false, 280m, Rules).PreMarked
            .Should().BeEquivalentTo(new ShippingPreMarkDto(ShippingPreMark.SingleStreamKind, [a.Id, b.Id]),
                o => o.WithStrictOrdering(), "aynı yayındaki paidRequest de işaretsiz, borca girmez");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Bir yayın: Id'si ve başlangıcı.</summary>
    private sealed record StreamRef(Guid Id, DateTimeOffset StartedAt);

    private static StreamRef Stream(DateTimeOffset startedAt) => new(Guid.NewGuid(), startedAt);

    /// <summary>Aday sipariş: yayının başlangıcından <paramref name="minute"/> dakika sonra eklenmiş, verilen fiyat ve işaretlerle.</summary>
    private static PreMarkOrder Order(StreamRef stream, int minute, decimal price = 100m, bool shippingFee = false,
        bool paidRequest = false, bool blocked = false, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), stream.Id, stream.StartedAt, stream.StartedAt.AddMinutes(minute), price, shippingFee, paidRequest,
            blocked);
}
