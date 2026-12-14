using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.Shared.Sales;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Expectations;

/// <summary>
/// Beklenti okuyucusu (<see cref="PaymentExpectationReader"/>; banka havalesi spec'i 2026-10-10 §2.1, §4.2, §5-5, §5-6(c),
/// §15 "Beklentide ayrıca" ve "Küçülen küme"; S3a planı Görev 6-7, Karar 7-9): kişinin istek kayıtlarından kapsam başına
/// beklenti, kalan, güvenilmezlik kolları, liste kuralı ve işaretler; havaleye göre tutar kuralı, varsayılan seçim, güncel
/// borç ve <c>OrderSetReliable</c> (Görev 7); tutar kuralının ölçüm için ayrıca verilen kendi seçimi (§2.6, §11.4); kargo adımının
/// doğum girdisi olan kayıt olguları (<see cref="PersonExpectations.Facts"/>, S3d planı Görev 2). Kayıt
/// varsayılanı Görev 4'ünki: üç sipariş 100'den ve ücret 80
/// (PT 300, TBB 380, Net 380; istekte eşik 500, ücret 80, alıcı-öder false); yayın s0'da başlar, ilk istek t1 = s0 + 1 sa.
/// Kişi aynı üretilmiş <c>GroupId</c>'deki IG ve TT satırıdır, okuma IG'den yapılır. Tahsisi yazıcı
/// (<see cref="PaymentAllocationWriter"/>, S3b), adımı S3d yazar; burada testler tohumlar. Tahsis görüntüsü (S3b planı Görev 6)
/// burada, birimleri ve yazıcı <see cref="PaymentAllocationWriterTests"/>'te (aynı <see cref="Kit"/>). InMemory; sorguların SQL'e
/// çevrilmesi <see cref="PaymentExpectationReaderRelationalTests"/>'te.
/// </summary>
public sealed class PaymentExpectationReaderTests
{
    /// <summary>Yayının başlangıcı (s0).</summary>
    internal static readonly DateTimeOffset S0 = new(2026, 11, 2, 20, 0, 0, TimeSpan.FromHours(3));

    /// <summary>Okuma anı: bütün isteklerden sonra, hiçbirinin süresi geçmemiş.</summary>
    internal static readonly DateTimeOffset Now = S0.AddDays(1);

    internal static DateTimeOffset T(double hours) => S0.AddHours(hours);

    /// <summary>
    /// "En yeni" istek anına göredir, <c>FinishedAt</c>'e göre değil (§2.1): A t1'de istenip t3'te bitirildi (geç
    /// <c>finish</c>), B (hatırlatma) t2'de istendi. Kapsamın beklentisi B'dir, A listelenmez.
    /// </summary>
    [Fact]
    public async Task Gec_finish_sonraki_istegi_en_yeni_olmaktan_cikarmaz()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        k.AddLease(orders, T(1), finishedAt: T(3));
        var b = k.AddLease(orders, T(2), finishedAt: T(2.1));

        var x = await k.ReadAsync(Now);

        x.Rows.Select(r => r.RecordId).Should().Equal(new[] { b }, "beklenti istek anına göre en yeni Delivered'dır");
    }

    /// <summary>
    /// Süresi dolmuş <c>Sending</c> kira satırı yazılmadan <c>Unconfirmed</c>'dır (etkin hâl); net tutarı boş, istenen
    /// TBB'dir. Delivered'dan yeni <c>Unconfirmed</c> ve o Delivered ayrı listelenir, ikisi de güvenilmez (Karar 8h). B'de bir
    /// iptal etkin tutarı 280'e indirir; kalan da 280'dir: küçülme bir kez düşer.
    /// </summary>
    [Fact]
    public async Task Suresi_dolmus_Sending_eski_Deliveredi_guvenilmez_yapar_kuculme_bir_kez()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        var b = k.AddLease(orders, T(2), state: PaymentRequestState.Sending, leaseUntil: T(2).AddMinutes(2));

        var x = await k.ReadAsync(Now);

        x.Rows.Select(r => r.RecordId).Should().Equal(new[] { a, b });
        Row(x, a).Unreliable.Should().BeTrue("Delivered'dan yeni Unconfirmed varken o Delivered güvenilmez");
        Row(x, b).Should().BeEquivalentTo(new
        {
            State = PaymentRequestState.Unconfirmed,
            Requested = 380m,
            Effective = 380m,
            Remaining = 380m,
            FinishedAt = (DateTimeOffset?)T(2).AddMinutes(2),
            Unreliable = true,
        }, "süresi dolmuş kira Unconfirmed'dır, kapanış anı kiranın dolduğu an; net tutarı boş, istenen TBB");

        k.Cancel(orders[0], T(3));
        x = await k.ReadAsync(Now);

        Row(x, b).Should().BeEquivalentTo(new { Requested = 380m, Effective = 280m, Remaining = 280m },
            "küçülme bir kez düşer: kalan 180 değil");
        Row(x, a).Remaining.Should().Be(280m);
    }

    /// <summary>
    /// Kirasız kaydın istek anı istemci saatidir: t1'de istenmiş görünen ama kiradan (A, t2) sonra, t3'te alınmış kirasız kayıt
    /// kiranın önüne geçmez, kapsamın beklentisini (A) güvenilmez yapar (Karar 8c). Kiradan önce alınmış olsaydı bozmazdı.
    /// </summary>
    [Fact]
    public async Task Geri_doldurulan_eski_istek_kiranin_onune_gecmez_kapsami_guvenilmez_yapar()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(2));
        var r = k.AddBackfill(orders, T(1), net: 380m, receivedAt: T(3));

        (await k.ReadAsync(Now)).Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { RecordId = a, Unreliable = true }, "kiradan sonra alınmış kirasız kayıt beklentiyi güvenilmez yapar");

        k.SetReceivedAt(r, T(1.5));

        (await k.ReadAsync(Now)).Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { RecordId = a, Unreliable = false }, "kiradan önce alınmış kirasız kayıt beklentiyi bozmaz");
    }

    /// <summary>
    /// Açık <c>cumulative</c> istek güvenilmezdir ve kişide sayılır (§5-5); güvenilmezlik yalnız süresi geçmemiş kayıtta
    /// sayılır: 15 gün sonra aynı istek otomatik onayı engellemez (§2.1).
    /// </summary>
    [Fact]
    public async Task Acik_cumulative_AnyOpenUnreliable_suresi_gecmisi_engellemez()
    {
        using var k = new Kit();
        var c = k.AddLease(k.AddOrders(), T(1), scope: PaymentRequestRules.CumulativeScope);

        var open = await k.ReadAsync(Now);

        open.AnyOpenUnreliable.Should().BeTrue("cumulative kapsam güvenilmezdir");
        Row(open, c).Unreliable.Should().BeTrue();

        var later = await k.ReadAsync(T(1).AddDays(15));

        later.AnyOpenUnreliable.Should().BeFalse("güvenilmezlik yalnız süresi geçmemiş kayıtta sayılır");
        Row(later, c).Should().BeEquivalentTo(new { Expired = true, Unreliable = true });
    }

    /// <summary>
    /// Birleştir: aynı kapsamda ayrı satırlara gönderilmiş iki istek (A {o1, o2} 200, B {o3} 100; ücretsiz). Daha eski A'nın
    /// B'nin kümesinde olmayan ve hâlâ toplama giren siparişi var: kapsamın bütün kayıtları ayrı satır ve güvenilmez, kalan
    /// kayıt düzeyindedir. A'ya 200 tahsis edilince A 0 (bağsız siparişli kapanmış istek, işaretli), B 100 kalır; A'da o1
    /// iptal edilince A −100 olur, küçülme bir kez. Ayır: iki kişiye kesişen kayıt güvenilmezdir.
    /// </summary>
    [Fact]
    public async Task Birlestirde_iki_istek_kayit_duzeyinde_Ayirda_ortak_istek_guvenilmez()
    {
        using var k = new Kit();
        var (o1, o2, o3) = (k.AddOrder(), k.AddOrder(), k.AddOrder());
        var a = k.AddLease([o1, o2], T(1), threshold: null, fee: null);
        var b = k.AddLease([o3], T(2), threshold: null, fee: null);

        var x = await k.ReadAsync(Now);

        x.Rows.Select(r => (r.RecordId, r.Remaining, r.Unreliable)).Should().Equal(
            new[] { (a, (decimal?)200m, true), (b, (decimal?)100m, true) },
            "Birleştir kapsamında iki istek ayrı satır, ikisi güvenilmez");

        k.Allocate(a, 200m, T(3));
        x = await k.ReadAsync(Now);

        Row(x, a).Should().BeEquivalentTo(new { Remaining = 0m, PaidLooking = true },
            "kalan kayıt düzeyinde; bağsız siparişi olan kapanmış istek işaretli listelenir");
        Row(x, b).Remaining.Should().Be(100m, "biri ödenince öbürü kapanmaz");

        k.Cancel(o1, T(4));
        x = await k.ReadAsync(Now);

        Row(x, a).Should().BeEquivalentTo(new { Effective = 100m, Remaining = -100m, OverpaidLooking = true });
        Row(x, b).Remaining.Should().Be(100m, "küçülme yalnız kendi kaydında, bir kez");

        var shared = k.AddStream(T(5));
        var c = k.AddLease([k.AddOrder(stream: shared)], T(5), scope: Kit.SessionScope(shared), members: [k.Ig, k.Other]);
        var single = k.AddStream(T(5));
        var d = k.AddLease([k.AddOrder(stream: single)], T(5), scope: Kit.SessionScope(single));
        x = await k.ReadAsync(Now);

        Row(x, c).Unreliable.Should().BeTrue("Ayır'dan önceki ortak istek iki kişiye kesişir");
        Row(x, d).Unreliable.Should().BeFalse();
    }

    /// <summary>
    /// Tahsissiz bağlı sipariş (§2.1): A'ya 200 tahsis edildikten sonra o1'i bir kargo adımı bağladı. Adım satırının
    /// <c>RecordId</c>'si boşsa (kart seçimi) ya da başka kayıtsa bağ tahsisten sonra kurulmuş olsa da A güvenilmezdir; A'yı
    /// seçmiş adımın bağı gerçek "Eksik"tir: A güvenilir, kalan 180.
    /// </summary>
    [Fact]
    public async Task Tahsissiz_bagli_siparis_RecordId_bos_ya_da_baska_kayit_guvenilmez()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        k.Allocate(a, 200m, T(3));
        var step = k.AddStep([orders[0]], record: null, T(4));

        Row(await k.ReadAsync(Now), a).Unreliable.Should().BeTrue("kart seçiminin bağı tahsisten sonra kurulsa da sayılır");

        k.SetStepRecord(step, Guid.NewGuid());

        Row(await k.ReadAsync(Now), a).Unreliable.Should().BeTrue("bağı başka kaydı seçmiş adım kurdu");

        k.SetStepRecord(step, a);

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(new { Unreliable = false, Remaining = 180m });
    }

    /// <summary>
    /// "Elle gir"in (adımsız) bağı: tahsisten sonra kurulduysa gerçek "Eksik" korunur (güvenilir, kalan 180); damgasız bağın
    /// sırası bilinmez, tahsisten önce kurulan bağ gibi tahsissiz sayılır (§2.1).
    /// </summary>
    [Fact]
    public async Task Elle_gir_tahsisten_sonra_Eksigi_silmez_damgasiz_bag_tahsissiz()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        k.Allocate(a, 200m, T(3));
        k.Bind(orders[0], T(4));

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(new { Unreliable = false, Remaining = 180m },
            "tahsisten sonra Elle gir'in kurduğu bağ Eksik'i silmez");

        k.Bind(orders[0], null);

        Row(await k.ReadAsync(Now), a).Unreliable.Should().BeTrue("damgasız bağ tahsissiz sayılır");

        k.Bind(orders[0], T(2));

        Row(await k.ReadAsync(Now), a).Unreliable.Should().BeTrue("tahsisten önce kurulan bağ tahsissizdir");
    }

    /// <summary>
    /// Kümesi değişmiş kayıt güvenilmezdir (§2.1): istekten sonra iptal (etkin 280) ya da toplamı aynı kalan fiyat takası
    /// (100→120, 100→80; etkin 120 ve 80'in her biri istekteki fiyatla sınırlanır: 360). Değişmemiş küme güvenilirdir.
    /// </summary>
    [Fact]
    public async Task Kumesi_degismis_iptal_ve_fiyat_takasi_guvenilmez()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(new { Unreliable = false, Effective = 380m });

        k.Cancel(orders[0], T(2));

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(new { Unreliable = true, Effective = 280m });

        k.Uncancel(orders[0]);
        k.SetPrice(orders[0], 120m);
        k.SetPrice(orders[1], 80m);

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(new { Unreliable = true, Effective = 360m },
            "toplamı aynı kalan fiyat takası H1 değildir");
    }

    /// <summary>
    /// Ödemeden sonra değişmiş kapsam (§2.1): A'ya 380 tahsis edildikten sonra (t3) o1 iptal edildi (t4); B (t5) A'nın kalan
    /// iki siparişi ve yeni o4 ile, bakiyeden 100 düşülerek istendi (Net 280). Aynı para hem tahsiste hem düşümde sayılabilir:
    /// B güvenilmez, kalanı −100. Damgasız iptal tahsisten sonra sayılır (Karar 8f); tahsisten önceki iptal (t2) kapsamı
    /// bozmaz.
    /// </summary>
    [Fact]
    public async Task Odemeden_sonra_iptal_kapsami_guvenilmez_damgasiz_iptal_sonra()
    {
        using var k = new Kit();
        var (o1, o2, o3) = (k.AddOrder(), k.AddOrder(), k.AddOrder());
        var a = k.AddLease([o1, o2, o3], T(1));
        k.Allocate(a, 380m, T(3));
        k.Cancel(o1, T(4));
        var b = k.AddLease([o2, o3, k.AddOrder()], T(5), fromBalance: 100m);

        (await k.ReadAsync(Now)).Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { RecordId = b, Requested = 280m, Remaining = -100m, Unreliable = true });

        k.Cancel(o1, T(4), stamped: false);

        Row(await k.ReadAsync(Now), b).Should().BeEquivalentTo(new { Remaining = -100m, Unreliable = true },
            "damgasız iptal tahsisten sonra sayılır");

        k.Cancel(o1, T(2));

        Row(await k.ReadAsync(Now), b).Should().BeEquivalentTo(new { Remaining = -100m, Unreliable = false },
            "ödemeden önceki iptal kapsamı bozmaz");
    }

    /// <summary>
    /// Ödenmiş yayında yeni istek (§2.1, Karar 8i): A'ya 380 tahsis edildikten sonra A'nın üç siparişi ve o4 ile istenen B (480)
    /// yalnız kalanla (100) açıktır ve "ödemeden sonra daha büyük tutarla yinelenmiş istek"tir. Onun yerine o1 ödemeden sonra
    /// iptal edilip B {o2, o3} 280 istenseydi kalan −100 olurdu (−200 değil: küçülme bir kez), bayrak yok.
    /// </summary>
    [Fact]
    public async Task Odenmis_yayinda_yeni_istek_kalanla_acik_kuculme_bir_kez()
    {
        using (var k = new Kit())
        {
            var orders = k.AddOrders();
            var a = k.AddLease(orders, T(1));
            k.Allocate(a, 380m, T(2));
            var b = k.AddLease([.. orders, k.AddOrder()], T(3));

            var x = await k.ReadAsync(Now);

            x.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(
                new { RecordId = b, Requested = 480m, Remaining = 100m });
            x.RequestedAgainAfterPayment.Should().BeTrue("ödemeden sonra daha büyük tutarla yinelenmiş istek");
        }

        using (var k = new Kit())
        {
            var orders = k.AddOrders();
            var a = k.AddLease(orders, T(1));
            k.Allocate(a, 380m, T(2));
            k.Cancel(orders[0], T(2.5));
            var b = k.AddLease([orders[1], orders[2]], T(3));

            var x = await k.ReadAsync(Now);

            x.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(
                new { RecordId = b, Requested = 280m, Remaining = -100m }, "küçülme bir kez düşer: −200 değil");
            x.RequestedAgainAfterPayment.Should().BeFalse("kalan 0'ın altında");
        }
    }

    /// <summary>
    /// Vazgeçilmiş kaydın tahsisi kişi×kapsamın toplamında kalır (§2.1 kalan; §2.2 toplam kayıt başına değil kişi×kapsam
    /// düzeyinde): A t1'de istendi (380); hatırlatma U t2'de istendi, kirası <c>finish</c> gelmeden doldu (<c>Unconfirmed</c>).
    /// "Evet" U'yu seçti, U'ya 380 tahsis yazıldı (t3; S3b), WPF U'yu sonra <c>abandoned</c> bitirdi
    /// (<see cref="PaymentRequestRecordService"/> son hâl olarak yalnız <c>Delivered</c> ve <c>Abandoned</c>'ı reddeder). U
    /// listelenmez; tahsisi A'nın ödenmiş borcunu yeniden açmaz: A'nın kalanı 0 (bağsız siparişli, işaretli), <c>Unconfirmed</c>
    /// kalmadığı için güvenilir. Tahsisten sonra "Elle gir"in kurduğu bağ tahsissiz değildir: tahsis siparişi içeren kayda,
    /// vazgeçilmiş olsa da, bağdan önce yazılmıştır. Tahsisten sonra o1 iptal edilip B (t5) {o2, o3} 280 istenince kalan −100
    /// ve kapsam güvenilmezdir (ödemeden sonra değişmiş: tahsisli kayıt vazgeçilmiş olsa da).
    /// </summary>
    [Fact]
    public async Task Vazgecilen_kaydin_tahsisi_kapsamda_kalir_odenmis_borcu_yeniden_acmaz()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        var u = k.AddLease(orders, T(2), state: PaymentRequestState.Sending, leaseUntil: T(2).AddMinutes(2));
        k.Allocate(u, 380m, T(3));
        k.Abandon(u, T(3.5));

        (await k.ReadAsync(Now)).Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { RecordId = a, Remaining = 0m, Unreliable = false, PaidLooking = true },
            "vazgeçilen hatırlatmanın tahsisi kapsamın toplamındadır, ödenmiş borç yeniden açılmaz");

        k.Bind(orders[0], T(4));

        Row(await k.ReadAsync(Now), a).Unreliable.Should().BeFalse(
            "tahsisten sonra Elle gir'in bağı tahsissiz değildir, tahsis vazgeçilmiş kayıtta olsa da");

        k.Unbind(orders[0]);
        k.Cancel(orders[0], T(4));
        var b = k.AddLease([orders[1], orders[2]], T(5));

        (await k.ReadAsync(Now)).Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { RecordId = b, Requested = 280m, Remaining = -100m, Unreliable = true, OverpaidLooking = true },
            "ödemeden sonra iptal: tahsisli kayıt vazgeçilmiş olsa da kapsam güvenilmez");
    }

    /// <summary>
    /// Siparişsiz kayıt bağla kapanmaz (Karar 8b): "hepsi bağlı" boş kümede doğru çıkardı. <c>legacy</c> siparişsiz Net 200
    /// listelenir, güvenilmez, kalanı 200. Bütün siparişleri iptal edilen istek (en az bir sipariş varken) kapanır: etkin
    /// tutar 0, listelenmez; ödenmişse kalan −380 ile işaretli listelenir (ücret de yoktur).
    /// </summary>
    [Fact]
    public async Task Siparissiz_kayit_bagla_kapanmaz_butun_siparisi_iptal_kayit_kapanir()
    {
        using var k = new Kit();
        var legacy = k.AddBackfill([], T(1), net: 200m, scope: PaymentRequestRules.LegacyScope);
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(2));
        foreach (var order in orders) k.Cancel(order, T(3));

        (await k.ReadAsync(Now)).Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { RecordId = legacy, Effective = 200m, Remaining = 200m, Unreliable = true, PaidLooking = false },
            "siparişsiz kayıt açıktır; bütün siparişi iptal edilen istek kapanmıştır");

        k.Allocate(a, 380m, T(2.5));

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(
            new { Effective = 0m, Remaining = -380m, OverpaidLooking = true }, "bütün siparişleri iptal edilen kümede ücret yoktur");
    }

    /// <summary>
    /// Bütün siparişleri iptal edilen kayıt, tutarı hesaplanamasa da kapanır (Karar 8b; §2.1 "iptalle hiç kalmamış istek açık
    /// sayılmaz"): siparişli kirasız kayıt (PT, TBB ve istekteki fiyatlar boş) ve S3a öncesi kira (istekteki fiyatlar ve kargo
    /// değerleri boş). Çekirdek ikisini hesaplanamayan sayar, etkin tutarları istenen tutardır; iptallerden önce açık ve
    /// güvenilmezdirler (kirada tek kol "kümesi değişmiş"). Üç sipariş de iptal edilince etkin tutar 0'dır: kayıt listelenmez,
    /// kişide açık güvenilmez kayıt kalmaz (kalsaydı kira, kümesi değiştiği için güvenilmez tek açık istek olarak "Evet"te seçili
    /// gelirdi). Ödenmişse kalan eksidir, "fazla ödenmiş görünüyor" işaretli listelenir. Bir siparişi sunucuda bulunmayan kayıt
    /// iptallerle kapanmaz: o siparişin iptal edildiği bilinmez.
    /// </summary>
    [Fact]
    public async Task Tutari_hesaplanamayan_kayit_da_butun_siparisi_iptalle_kapanir()
    {
        using (var k = new Kit())
        {
            var orders = k.AddOrders();
            var r = k.AddBackfill(orders, T(1), net: 380m);

            (await k.ReadAsync(Now)).AnyOpenUnreliable.Should().BeTrue("siparişli kirasız kayıt açık ve güvenilmez");

            foreach (var order in orders) k.Cancel(order, T(2));
            var x = await k.ReadAsync(Now);

            x.Rows.Should().BeEmpty("bütün siparişleri iptal edilen kirasız kayıt kapanır");
            x.AnyOpenUnreliable.Should().BeFalse("kapanmış kayıt kişide sayılmaz");

            k.Allocate(r, 380m, T(1.5));

            Row(await k.ReadAsync(Now), r).Should().BeEquivalentTo(
                new { Requested = 380m, Effective = 0m, Remaining = -380m, OverpaidLooking = true },
                "ödenmiş ve bütün siparişleri iptal edilmiş istek fazla ödenmiş görünür");
        }

        using (var k = new Kit())
        {
            var orders = k.AddOrders();
            var a = k.AddLease(orders, T(1));
            k.ClearRequestValues(a);

            var before = await k.ReadAsync(Now);

            Row(before, a).Should().BeEquivalentTo(new { Effective = 380m, Remaining = 380m, Unreliable = true },
                "S3a öncesi kirada etkin tutar istenen tutardır, küme bilinmez");
            before.AnyOpenUnreliable.Should().BeTrue();

            foreach (var order in orders) k.Cancel(order, T(2));
            var x = await k.ReadAsync(Now);

            x.Rows.Should().BeEmpty("bütün siparişleri iptal edilen S3a öncesi kira kapanır");
            x.AnyOpenUnreliable.Should().BeFalse("kapanmış kayıt kişide sayılmaz");
        }

        using (var k = new Kit())
        {
            var orders = k.AddOrders(count: 2);
            var r = k.AddBackfill([.. orders, Guid.NewGuid()], T(1), net: 380m);
            foreach (var order in orders) k.Cancel(order, T(2));

            Row(await k.ReadAsync(Now), r).Should().BeEquivalentTo(
                new { Effective = 380m, Remaining = 380m, Unreliable = true },
                "siparişi sunucuda bulunmayan kayıt iptallerle kapanmaz");
        }
    }

    /// <summary>
    /// Tahsisi olan istekte bağa bakılmaz, kalan belirler (§16-5): 200 ödenmiş istekte A'yı seçmiş adım üç siparişi bağladı,
    /// kalan 180, işaretsiz. Onay geri alınınca (tahsis <c>ReversedAt</c>, adım <c>Closed</c>) kargoya verilmiş dosyadaki bağ
    /// durur ama bağlı sayılmaz: istek açık, kalan 380, işaretsiz.
    /// </summary>
    [Fact]
    public async Task Eksik_odenip_baglanmis_istek_acik_geri_alinan_adimin_bagi_bagli_sayilmaz()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        var allocation = k.Allocate(a, 200m, T(3));
        var step = k.AddStep(orders, a, T(4));

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(Unmarked(180m), "eksik ödenip bağlanmış istek açık kalır");

        k.Reverse(allocation, T(5));
        k.CloseStep(step);

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(Unmarked(380m),
            "geri alınmış onayın adımının kurduğu bağ bağlı sayılmaz, yoksa ödenmemiş borç kaybolurdu");
    }

    /// <summary>
    /// Kartta aday olup seçilmeyen donmuş satır (<c>Excluded</c>, §4.6.2; S3d) etkin tutarın <c>PriceAtApproval</c> kuralına
    /// girmez (Karar 8e): koşucu ve bağ devri onu bağlamaz, okuyucu yalnız bağlı ve canlı adımın satırını sayar. 3×100 + 80'lik
    /// istekte o1'in <c>Excluded</c> ve bağsız satırının <c>PriceAtApproval</c>'ı 50 ⇒ etkin 380. Koruma kolu: aynı satır bağlı
    /// olsaydı 50 sayılırdı (330). Satırı ayıran bağdır, okuyucu <c>Excluded</c>'a bakmaz: S3d geri alınınca sütunu bilmeyen
    /// önceki imaj da aynı tutarı bulur.
    /// </summary>
    [Fact]
    public async Task Excluded_satir_PriceAtApprovala_girmez()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        var step = k.AddStep([orders[0]], a, T(3), excluded: true, priceAtApproval: 50m);

        Row(await k.ReadAsync(Now), a).Effective.Should().Be(380m, "Excluded satır bağsızdır, onay fiyatı borca girmez");

        k.BindStep(step, T(4));

        Row(await k.ReadAsync(Now), a).Effective.Should().Be(330m, "aynı satır bağlı olsaydı onay fiyatı sayılırdı");
    }

    /// <summary>
    /// Bindirme (<see cref="ExpectationStepOverlay"/>; S3d kontrolcü kararı 4): okuma bir adımın veritabanındaki satırları yerine
    /// çağıranın bellekteki satırlarını kullanır (koşucunun denemesinin kaydedilmemiş bağı). 3×100 + 80'lik istekte 300 ödendi; o1
    /// koşucunun henüz bağlamadığı bir adımın satırında (onay fiyatı 60), o2'yi başka bir canlı adım 70'le bağladı: etkin 350, kalan
    /// 50. Bindirme boşsa ya da adımın satırlarını veritabanındaki gibi taşıyorsa sonuç aynı. Bindirme o1'in satırını bağlı verince
    /// (onay fiyatı güncel fiyattan ve istekteki fiyattan düşük) onay fiyatı sayılır (Karar 8e): etkin 310, kaydın ve birimin kalanı 10;
    /// öbür adımın satırı veritabanından kalır. Bindirme adımın satırlarının yerine geçer: o2'nin adımı için satırı bağsız veren
    /// bindirmede onay fiyatı sayılmaz (380, kalan 80).
    /// </summary>
    [Fact]
    public async Task Bindirme_adimin_veritabani_satirlari_yerine_bellektekileri_okutur()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        k.Allocate(a, 300m, T(2));
        var waiting = k.AddStep([orders[0]], a, T(3), priceAtApproval: 60m, bound: false);
        var other = k.AddStep([orders[1]], a, T(3), priceAtApproval: 70m);
        var stored = new { Effective = 350m, Remaining = 50m };

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(stored, "o1'in satırı bağsız: onay fiyatı sayılmaz; o2'ninki sayılır");
        Row(await k.ReadAsync(Now, overlay: Kit.OverlayOf(waiting)), a).Should().BeEquivalentTo(stored,
            "kaydedilmemiş değişiklik yoksa bindirmeli okuma veritabanınınkiyle aynı");

        var bound = await k.ReadAsync(Now, overlay: new ExpectationStepOverlay(waiting.Id,
            [new ExpectationStepOrder(orders[0], a, 60m, Guid.NewGuid(), T(4), StepLive: true)]));

        Row(bound, a).Should().BeEquivalentTo(new { Effective = 310m, Remaining = 10m },
            "bellekte bağlanan satırın onay fiyatı sayılır: 60 + 70 + 100 + 80");
        Allocation(bound, a).Remaining.Should().Be(10m, "birimin kalanı da");
        bound.Facts[a].Amounts.Effective.Should().Be(310m, "kayıt olgusu da aynı değerlendirmeden");

        Row(await k.ReadAsync(Now, overlay: new ExpectationStepOverlay(other.Id,
                [new ExpectationStepOrder(orders[1], a, 70m, BoundShipmentId: null, BoundSetAt: null, StepLive: true)])), a)
            .Should().BeEquivalentTo(new { Effective = 380m, Remaining = 80m },
                "bindirme adımın veritabanındaki satırlarının yerine geçer: o2'nin bağlı satırı okunmaz");
    }

    /// <summary>
    /// Liste kuralı (§4.2): 380 ödenmiş ve üç siparişi bağlı istek kapanmıştır, listelenmez. Bir siparişi bağsızsa kalan 0 ile
    /// "ödenmiş görünüyor" işaretli listelenir; ödemeden sonra o sipariş iptal edilince kalan −100 ile "fazla ödenmiş
    /// görünüyor" işaretli. Süresi geçmiş kapanmış istek listelenmez.
    /// </summary>
    [Fact]
    public async Task Kapanmis_istek_listelenmez_bagsiz_siparisli_ve_eksi_kalanli_isaretli()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        k.Allocate(a, 380m, T(3));
        foreach (var order in orders) k.Bind(order, T(4));

        (await k.ReadAsync(Now)).Rows.Should().BeEmpty("kalanı 0 ve bağsız siparişi olmayan istek listelenmez");

        k.Unbind(orders[2]);

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(
            new { Remaining = 0m, PaidLooking = true, OverpaidLooking = false });

        k.Cancel(orders[2], T(5));

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(
            new { Remaining = -100m, PaidLooking = false, OverpaidLooking = true });
        (await k.ReadAsync(T(1).AddDays(15))).Rows.Should().BeEmpty("süresi geçmiş kapanmış istek listelenmez");
    }

    /// <summary>
    /// Tahsissiz ve siparişleri bağlı istek açık sayılmaz, "ödenmiş görünüyor" işaretli gelir (§2.1). §5-6(c): yayının
    /// başlangıcından (s0) sonra (s0 + 1 sa) kişinin TT satırına onaylanmış tahsissiz ödeme, istekten (s0 + 2 sa) ve hatırlatmadan
    /// (s0 + 3 sa) önce de gelmiş olsa izdir; kapsamın tek satırı (hatırlatma) işaretlidir. Yayından önceki ödeme iz değildir;
    /// yayın satırı yoksa alt sınır yoktur (bir ay önceki ödeme de iz); açık beklenti yoksa iz yoktur.
    /// </summary>
    [Fact]
    public async Task Siparisleri_bagli_ve_yayindan_beri_tahsissiz_odemeli_istek_PaidLooking()
    {
        using (var k = new Kit())
        {
            var orders = k.AddOrders();
            var a = k.AddLease(orders, T(1));
            foreach (var order in orders) k.Bind(order, T(2));

            Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(new { PaidLooking = true, Remaining = 380m },
                "tahsissiz, siparişleri bağlı istek");
        }

        using (var k = new Kit())
        {
            var payment = k.AddApprovedPayment(k.Tt, T(1));
            var orders = k.AddOrders();
            k.AddLease(orders, T(2));
            var reminder = k.AddLease(orders, T(3));

            var x = await k.ReadAsync(Now);

            x.UnallocatedSinceStream.Should().BeTrue("ödeme istekten önce ama yayından sonra onaylandı");
            x.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new { RecordId = reminder, PaidLooking = true },
                "hatırlatma istek anını yeniler, iz yayından alınır");

            k.SetApprovedAt(payment, T(-1));
            x = await k.ReadAsync(Now);

            x.UnallocatedSinceStream.Should().BeFalse("ödeme yayından önce onaylandı");
            Row(x, reminder).PaidLooking.Should().BeFalse();

            k.RemoveStream(k.Stream);
            k.SetApprovedAt(payment, S0.AddDays(-30));
            x = await k.ReadAsync(Now);

            x.UnallocatedSinceStream.Should().BeTrue("yayın satırı yoksa alt sınır yok");
            Row(x, reminder).PaidLooking.Should().BeTrue();

            k.Allocate(reminder, 380m, T(4), PaymentAllocationKind.OffBank);

            (await k.ReadAsync(Now)).UnallocatedSinceStream.Should().BeFalse("açık beklenti yok");
        }
    }

    /// <summary>
    /// Doğmuş ücret kayıttaki değerlerdendir (§4.6.1-2): ücretsiz istenen 3×400 (istekte eşik 1000, ücret 80, alıcı-öder
    /// false; Net 1200) ödendi, bir iptal toplamı eşiğin altına indirdi: etkin 880, kalan −320. Sonra lisansın kargo ayarı
    /// 2000/150 olur ve kişi alıcı ödemeli işaretlenir: okuyucu kaydın sütunlarını geçer, sonuç aynı.
    /// </summary>
    [Fact]
    public async Task Dogmus_ucret_kayittaki_degerlerden_ayar_ve_alici_oder_sonradan_degisse_de()
    {
        using var k = new Kit();
        var orders = k.AddOrders(price: 400m);
        var a = k.AddLease(orders, T(1), threshold: 1000m, fee: 80m, recipientPays: false);
        k.Allocate(a, 1200m, T(2));
        k.Cancel(orders[0], T(3));
        var expected = new { Requested = 1200m, Effective = 880m, Remaining = -320m };

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(expected, "ücret istekteki eşik ve ücretten doğdu");

        k.ChangeShippingSettings(threshold: 2000m, fee: 150m);
        k.SetRecipientPays(true);

        Row(await k.ReadAsync(Now), a).Should().BeEquivalentTo(expected,
            "bugünkü kargo ayarı ve alıcı-öder bayrağı okunmaz");
    }

    /// <summary>En çok 20 kapsam (Karar 8j): kapsamın en yeni isteğinin anına göre en yeni 20'si; 21 kapsamda en eskisi
    /// düşer.</summary>
    [Fact]
    public async Task En_cok_20_kapsam_en_yenileri()
    {
        using var k = new Kit();
        var records = new List<Guid>();
        for (var i = 0; i <= PaymentExpectationReader.MaxScopes; i++)
        {
            var stream = k.AddStream(T(i));
            records.Add(k.AddLease([k.AddOrder(stream: stream)], T(i + 0.5), scope: Kit.SessionScope(stream)));
        }

        var x = await k.ReadAsync(Now);

        x.Rows.Select(r => r.RecordId).Should().Equal(records.Skip(1), "en eski kapsam düşer");
    }

    /// <summary>
    /// 20 kapsam sınırı yalnız listenindir (Karar 8j); kişinin bayrakları (§5-5, §5-6(c)) süresi geçmemiş her kapsamdan sayılır:
    /// sık yayında süre 20'den çok kapsamı kapsar. En eski kapsamda (varsayılan yayın) A'ya 380 tahsis edildikten sonra B (A'nın
    /// üçü + o4, 480) istendi, sonra o4'ün fiyatı 90'a indi: B açık (kalan 90), kümesi değiştiği için güvenilmez, ödemeden sonra
    /// yinelenmiş; kişinin TT satırına yayından sonra tahsissiz bir ödeme onaylandı. 20 yeni kapsam onu listeden çıkarır,
    /// bayraklardan çıkarmaz. B'nin süresi geçince üç bayrak da düşer; sınırın bir tik öncesinde durur.
    /// </summary>
    [Fact]
    public async Task Yirmi_kapsam_siniri_yalniz_listenin_suresi_gecmemis_eski_kapsam_bayraga_girer()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        k.Allocate(a, 380m, T(1.5));
        var added = k.AddOrder();
        k.AddLease([.. orders, added], T(2));
        k.SetPrice(added, 90m);
        k.AddApprovedPayment(k.Tt, T(0.5));
        var newer = new List<Guid>();
        for (var i = 0; i < PaymentExpectationReader.MaxScopes; i++)
        {
            var stream = k.AddStream(T(3 + i));
            newer.Add(k.AddLease([k.AddOrder(stream: stream)], T(3.5 + i), scope: Kit.SessionScope(stream)));
        }

        var x = await k.ReadAsync(Now);

        x.Rows.Select(r => r.RecordId).Should().Equal(newer, "liste en yeni 20 kapsamdır");
        (x.AnyOpenUnreliable, x.RequestedAgainAfterPayment, x.UnallocatedSinceStream).Should().Be((true, true, true),
            "listeden düşen ama süresi geçmemiş kapsam kişinin bayraklarında sayılır");

        var expiresAt = T(2).AddDays(14);
        var justBefore = await k.ReadAsync(expiresAt.AddTicks(-1));

        (justBefore.AnyOpenUnreliable, justBefore.RequestedAgainAfterPayment, justBefore.UnallocatedSinceStream)
            .Should().Be((true, true, true), "B'nin süresi henüz geçmedi");

        var expired = await k.ReadAsync(expiresAt);

        expired.Rows.Select(r => r.RecordId).Should().Equal(newer);
        (expired.AnyOpenUnreliable, expired.RequestedAgainAfterPayment, expired.UnallocatedSinceStream)
            .Should().Be((false, false, false), "süresi geçmiş kapsam bayrağa girmez");
    }

    /// <summary>
    /// Süre (Karar 8a): <c>now ≥ istek anı + ExpectationTtlDays</c> geçmiştir, sınır dahil; TTL 0'da her beklentinin süresi
    /// geçmiştir. Canlı kira (<c>Sending</c>, <c>LeaseUntil</c> ileride) kişide işaretlenir; dolunca canlı değildir.
    /// </summary>
    [Fact]
    public async Task Sure_sinir_dahil_TTL_sifir_hepsi_gecmis_canli_kira_LiveLease()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));

        Row(await k.ReadAsync(T(1).AddDays(14).AddTicks(-1)), a).Expired.Should().BeFalse();
        Row(await k.ReadAsync(T(1).AddDays(14)), a).Expired.Should().BeTrue("sınır dahil");
        Row(await k.ReadAsync(Now, ttlDays: 0), a).Expired.Should().BeTrue("TTL 0: hepsi geçmiş");

        k.AddLease(orders, T(5), state: PaymentRequestState.Sending, leaseUntil: T(5).AddMinutes(2));

        (await k.ReadAsync(T(5).AddMinutes(1))).LiveLease.Should().BeTrue();
        (await k.ReadAsync(T(5).AddMinutes(2))).LiveLease.Should().BeFalse("LeaseUntil ≤ şimdi: kira dolmuştur");
    }

    /// <summary>
    /// Varsayılan seçim (§4.2) önce §5-5'in tutar kuralıdır: uygun A (t1, kalan 200) ve B (t2, 300) ayrı yayınlarda, istekte
    /// kargo kapalı. Havaleye eşit tek beklenti öne geçer (300 ⇒ B; en eskiden seçilseydi A da seçilirdi); tek eşit yoksa ve
    /// bütün uygunların toplamı eşitse hepsi (500); kural seçmiyorsa uygunlar en eskiden başlayarak havale bitene dek (400 ⇒ A
    /// ve B: A'dan sonra 200 kalır). Yalnız A uygunken 150 eşit değildir: <c>Mismatch</c>, kalanı metnin X'i, A seçili (eksik
    /// ödeme). Uygun küme listenin sınırının dışındaki okunan kapsamları da kapsar (§4.2 "kişideki bütün asıl kayıtların",
    /// §5-5 "bütün uygun beklentilerin toplamı"): 21. kapsamdaki uygun beklenti havaleye tek eşitse kural onu seçer, seçim boş
    /// kalır (seçilen kayıt listede olmalıdır; en eskiye düşülmez); toplam onu da sayar, seçim listedeki payıdır. Kural, seçim
    /// ve güncel borç etkin tutarı değil kalanı görür (§4.6.1-2): 100 tahsisli 380'lik A'nın kalanı 280'dir; 280 ona tek
    /// eşittir (borç 280), 200'de <c>Mismatch</c>'in X'i 280'dir; B (300) eklenince toplam 580'dir, 290'da A'dan sonra
    /// havaleden 10 kalır ve B de seçilir.
    /// </summary>
    [Fact]
    public async Task Varsayilan_secim_tam_esit_one_gecer_toplam_esitse_hepsi_degilse_en_eskiden()
    {
        using (var k = new Kit())
        {
            var a = k.AddLeaseInNewStream(T(1), count: 2);
            var b = k.AddLeaseInNewStream(T(2), count: 3);

            var x = await k.ReadAsync(Now, payment: 300m);

            (x.Amount, x.SingleRemaining).Should().Be((AmountRuleOutcome.SingleEqual, (decimal?)null));
            ShouldChoose(x, b);

            x = await k.ReadAsync(Now, payment: 500m);

            x.Amount.Should().Be(AmountRuleOutcome.AllSumEqual);
            ShouldChoose(x, a, b);

            x = await k.ReadAsync(Now, payment: 400m);

            x.Amount.Should().Be(AmountRuleOutcome.Ambiguous);
            ShouldChoose(x, a, b);
        }

        using (var k = new Kit())
        {
            var a = k.AddLeaseInNewStream(T(1), count: 2);

            var x = await k.ReadAsync(Now, payment: 150m);

            (x.Amount, x.SingleRemaining).Should().Be((AmountRuleOutcome.Mismatch, (decimal?)200m));
            ShouldChoose(x, a);
        }

        using (var k = new Kit())
        {
            k.AddLeaseInNewStream(T(1), count: 2); // A (200): 21. kapsam, listenin dışında, süresi geçmemiş
            for (var i = 0; i < PaymentExpectationReader.MaxScopes - 1; i++)
            {
                var closed = k.AddLeaseInNewStream(T(2 + i * 0.5), count: 1);
                foreach (var order in k.OrdersOf(closed)) k.Cancel(order, T(2.25 + i * 0.5));
            }
            var b = k.AddLeaseInNewStream(T(12), count: 3);

            var x = await k.ReadAsync(Now, payment: 200m);

            x.Rows.Select(r => r.RecordId).Should().Equal(new[] { b },
                "bütün siparişi iptal edilmiş 19 istek listelenmez ama kapsamları listede yer tutar; A 21. kapsamdır");
            x.Amount.Should().Be(AmountRuleOutcome.SingleEqual, "listenin dışındaki uygun beklenti de tutar kuralına girer");
            ShouldChoose(x);

            x = await k.ReadAsync(Now, payment: 500m);

            x.Amount.Should().Be(AmountRuleOutcome.AllSumEqual, "toplam listenin dışındaki uygun beklentiyi de sayar");
            ShouldChoose(x, b);
        }

        using (var k = new Kit())
        {
            var a = k.AddLease(k.AddOrders(), T(1));
            k.Allocate(a, 100m, T(2));

            var x = await k.ReadAsync(Now, payment: 280m);

            x.Amount.Should().Be(AmountRuleOutcome.SingleEqual, "kural kalanla karşılaştırır: 380 − 100");
            ShouldChoose(x, a);
            x.CurrentDebt.Should().Be(280m, "güncel borç seçimin kalanıdır");

            x = await k.ReadAsync(Now, payment: 200m);

            (x.Amount, x.SingleRemaining).Should().Be((AmountRuleOutcome.Mismatch, (decimal?)280m), "metnin X'i kalandır");
            ShouldChoose(x, a);

            var b = k.AddLeaseInNewStream(T(3), count: 3);
            x = await k.ReadAsync(Now, payment: 580m);

            x.Amount.Should().Be(AmountRuleOutcome.AllSumEqual, "toplam kalanlarındır: 280 + 300");
            ShouldChoose(x, a, b);

            x = await k.ReadAsync(Now, payment: 290m);

            x.Amount.Should().Be(AmountRuleOutcome.Ambiguous);
            ShouldChoose(x, a, b);
        }
    }

    /// <summary>
    /// İşaretli satırlar seçilmez (§4.2, §15 "varsayılan seçim"): süresi geçmiş, <c>cumulative</c>, siparişleri bağlı, ödenmiş
    /// (kalan 0, bağsız siparişli) ve fazla ödenmiş görünen satır havaleye eşit olsa da seçilmez; uygun beklenti yoksa
    /// <c>NoExpectation</c>. Yayınının başlangıcından bu yana kişiye tahsissiz ödeme onaylanmış istek uygundur (işaret açıklığı,
    /// süreyi ve güvenilirliği değiştirmez; o ödemeyi §5-6 ayrıca sorar), kural onu seçer ama satır işaretli ve seçilmemiş gelir.
    /// Tek istisna: yalnız kümesi değiştiği için güvenilmez olan istek (bir iptal) kişinin tek açık isteğiyse işaretli ama seçili
    /// gelir; ikinci açık istek varken, süresi geçmiş olsa da, seçilmez.
    /// </summary>
    [Fact]
    public async Task Isaretli_istekler_secilmez_yalniz_kumesi_degismis_tek_acik_secili()
    {
        using (var k = new Kit())
        {
            var expired = k.AddLeaseInNewStream(S0.AddDays(-20));
            var cumulative = k.AddLease(k.AddOrders(), T(1), scope: PaymentRequestRules.CumulativeScope, threshold: null,
                fee: null);
            var bound = k.AddLeaseInNewStream(T(2));
            foreach (var order in k.OrdersOf(bound)) k.Bind(order, T(2.5));
            var paid = k.AddLeaseInNewStream(T(3));
            k.Allocate(paid, 300m, T(3.5));
            var overpaid = k.AddLeaseInNewStream(T(4));
            k.Allocate(overpaid, 400m, T(4.5));

            var x = await k.ReadAsync(Now, payment: 300m);

            x.Rows.Select(r => r.RecordId).Should().Equal(expired, cumulative, bound, paid, overpaid);
            Row(x, expired).Expired.Should().BeTrue();
            Row(x, cumulative).Unreliable.Should().BeTrue();
            Row(x, bound).PaidLooking.Should().BeTrue();
            Row(x, paid).Should().BeEquivalentTo(new { Remaining = 0m, PaidLooking = true });
            Row(x, overpaid).Should().BeEquivalentTo(new { Remaining = -100m, OverpaidLooking = true });
            x.Rows.Should().OnlyContain(r => !r.Selected, "işaretli satırlar seçilmez");
            (x.Amount, x.Chosen.Count, x.CurrentDebt, x.OrderSetReliable)
                .Should().Be((AmountRuleOutcome.NoExpectation, 0, 0m, false), "uygun beklenti yok");
        }

        using (var k = new Kit())
        {
            var a = k.AddLease(k.AddOrders(), T(1));
            k.AddApprovedPayment(k.Tt, T(0.5));

            var x = await k.ReadAsync(Now, payment: 380m);

            Row(x, a).Should().BeEquivalentTo(new { Unreliable = false, Expired = false, PaidLooking = true, Selected = false },
                "yayınından bu yana kişiye tahsissiz ödeme onaylanmış istek işaretli ve seçilmemiş gelir");
            x.Amount.Should().Be(AmountRuleOutcome.SingleEqual, "işaret uygunluğu değiştirmez");
            ShouldChoose(x);
        }

        using (var k = new Kit())
        {
            var orders = k.AddOrders();
            var a = k.AddLease(orders, T(1));
            k.Cancel(orders[0], T(2));

            var x = await k.ReadAsync(Now, payment: 280m);

            Row(x, a).Should().BeEquivalentTo(new { Effective = 280m, Unreliable = true, Selected = true },
                "yalnız kümesi değiştiği için güvenilmez tek açık istek işaretli ama seçili gelir");
            ShouldChoose(x, a);
            x.Amount.Should().Be(AmountRuleOutcome.NoExpectation, "güvenilmez istek uygun değildir");

            var b = k.AddLeaseInNewStream(T(3), count: 2);
            x = await k.ReadAsync(Now, payment: 280m);

            Row(x, a).Selected.Should().BeFalse("ikinci açık istek varken seçilmez");
            ShouldChoose(x, b);
        }

        using (var k = new Kit())
        {
            var old = k.AddLeaseInNewStream(S0.AddDays(-20));
            var orders = k.AddOrders();
            var a = k.AddLease(orders, T(1));
            k.Cancel(orders[0], T(2));

            var x = await k.ReadAsync(Now, payment: 280m);

            Row(x, old).Should().BeEquivalentTo(new { Expired = true, Remaining = 300m });
            Row(x, a).Selected.Should().BeFalse("süresi geçmiş açık istek de açıktır: A kişinin tek açık isteği değil");
            (x.Amount, x.Chosen.Count).Should().Be((AmountRuleOutcome.NoExpectation, 0), "uygun beklenti yok");
        }
    }

    /// <summary>
    /// Güncel borç ve <c>OrderSetReliable</c> varsayılan seçimden (§2.6, §4.6.1-2; Karar 9): istek yokken seçim boş, borç 0,
    /// <c>false</c>. Değişmemiş kümeli tek istek (H1, 380) tam eşit havaleyle seçilir: borç 380, <c>true</c>; eksik ödemede
    /// (200) de seçilir ve <c>true</c>'dur (küme istekten bilinir, adım <c>Shortage</c>'la sorulur). Bir iptal kümeyi kurala
    /// uyarak küçültür (H2, etkin 280): istek yalnız kümesi değiştiği için güvenilmez tek açık istektir, her tutarda seçili
    /// gelir; ödeme güncel borçtan büyük değilse <c>true</c> (280 eşit; 200 eksik: H1'deki gibi küme istekten bilinir, adım
    /// <c>Shortage</c>'la sorulur; Karar 9'un cevabı 2, §2.6'nın "eşit" lafzından ayrılır), büyükse (300) <c>false</c> (neden
    /// <c>OrdersChanged</c>, kart açılır). Tasarımın örneği (§4.6.1-2): iptalden sonra 100 ödenince kalan 180'dir; ikinci
    /// havalede güncel borç 180'dir (etkin tutar 280 değil), 180'lik ödeme ona eşittir: <c>true</c>. Tahsis iptalden sonra
    /// olduğu için kapsam ödemeden sonra değişmiş sayılmaz, istisna sürer.
    /// </summary>
    [Fact]
    public async Task Guncel_borc_ve_OrderSetReliable_varsayilan_secimden()
    {
        using var k = new Kit();

        var none = await k.ReadAsync(Now);

        (none.Chosen.Count, none.CurrentDebt, none.OrderSetReliable).Should().Be((0, 0m, false), "istek yok");

        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));

        var x = await k.ReadAsync(Now, payment: 380m);

        ShouldChoose(x, a);
        (x.CurrentDebt, x.OrderSetReliable).Should().Be((380m, true), "değişmemiş küme (H1)");

        x = await k.ReadAsync(Now, payment: 200m);

        ShouldChoose(x, a);
        (x.CurrentDebt, x.OrderSetReliable).Should().Be((380m, true), "H1'de eksik ödemede de küme istekten bilinir");

        k.Cancel(orders[0], T(2));
        x = await k.ReadAsync(Now, payment: 280m);

        ShouldChoose(x, a);
        (x.CurrentDebt, x.OrderSetReliable).Should().Be((280m, true), "H2 ve ödeme güncel borca eşit");

        x = await k.ReadAsync(Now, payment: 300m);

        ShouldChoose(x, a);
        (x.CurrentDebt, x.OrderSetReliable).Should().Be((280m, false), "H2'de fazla ödeme: OrdersChanged, kart açılır");

        x = await k.ReadAsync(Now, payment: 200m);

        ShouldChoose(x, a);
        (x.CurrentDebt, x.OrderSetReliable).Should().Be((280m, true), "H2'de eksik ödemede de küme istekten bilinir (Karar 9)");

        k.Allocate(a, 100m, T(3));
        x = await k.ReadAsync(Now, payment: 180m);

        ShouldChoose(x, a);
        (x.CurrentDebt, x.OrderSetReliable).Should().Be((180m, true),
            "güncel borç kalandır (280 − 100; tahsis iptalden sonra, 8. kol tutmaz), ödeme ona eşit");
    }

    /// <summary>
    /// Kayıt olguları (<see cref="PersonExpectations.Facts"/>; S3d planı Görev 2, Karar 5): kargo adımının doğum nedeninin girdisi,
    /// okunan her kayıt için (listede olmayan dahil) okuyucunun tutarları ve istekten düşen sipariş sayısı; istek yokken boş. A (t1,
    /// {o1, o2, o3}): o1 iptal edildi, o2'nin müşterisi kişinin dışına çıktı (iptalsiz) ⇒ etkin 280 (kişiden çıkan sayılır), ücret
    /// 80, güncel net 180, H1 ve H2 yok, düşen 2. Kirasız K (yeni yayında {o4, o5}, Net 200) bütün siparişleri iptal edilince
    /// kapanır: listelenmez ama olgusu vardır; tutarı okuyucunun kuralıyla etkin 0 ve ücretsizdir (çekirdek tek başına istenen
    /// 200'ü verirdi), düşen 2. Olgunun kaydı değerlendirmenin anlık görüntüsüdür; tutarı satırınkiyle aynıdır.
    /// </summary>
    [Fact]
    public async Task Okuyucu_kayit_tutarlarini_ve_dusen_siparis_sayisini_verir()
    {
        using var k = new Kit();

        (await k.ReadAsync(Now)).Facts.Should().BeEmpty("okunacak kapsam yok");

        var orders = k.AddOrders();
        var a = k.AddLease(orders, T(1));
        k.Cancel(orders[0], T(2));
        k.SetCustomer(orders[1], k.Other);
        var stream = k.AddStream(T(3));
        var cancelled = new[] { k.AddOrder(stream: stream), k.AddOrder(stream: stream) };
        var r = k.AddBackfill(cancelled, T(4), net: 200m, scope: Kit.SessionScope(stream));
        foreach (var order in cancelled) k.Cancel(order, T(5));

        var x = await k.ReadAsync(Now);

        x.Rows.Should().ContainSingle().Which.RecordId.Should().Be(a, "bütün siparişi iptal edilen kayıt kapanır, listelenmez");
        x.Facts.Keys.Should().BeEquivalentTo(new[] { a, r }, "okunan her kayıt, listede olmayan dahil");
        x.Facts[a].Should().BeEquivalentTo(new
        {
            Record = new { Id = a, Kind = PaymentRequestKind.Lease, State = PaymentRequestState.Delivered },
            Amounts = new RecordAmounts(Effective: 280m, Fee: 80m, H1: false, H2: false, CurrentNet: 180m),
            DroppedOrders = 2,
        });
        x.Facts[a].Amounts.Effective.Should().Be(Row(x, a).Effective, "olgu satırla aynı değerlendirmeden");
        x.Facts[r].Should().BeEquivalentTo(new
        {
            Record = new { Id = r, Kind = PaymentRequestKind.Record, State = PaymentRequestState.Delivered },
            Amounts = new RecordAmounts(Effective: 0m, Fee: 0m, H1: false, H2: false, CurrentNet: null),
            DroppedOrders = 2,
        }, "bütün siparişi iptal edilen kayıt okuyucunun kuralıyla etkin 0 ve ücretsiz");
    }

    /// <summary>
    /// Tutar kuralının kendi seçimi (<see cref="PersonExpectations.RulePick"/>) ölçüm içindir, varsayılan seçimden ayrıdır
    /// (§2.6, §11.4: ilk değerlendirme olayı kuralın seçeceği beklentileri kaydeder; varsayılan seçim ekranındır, §4.2). Kural
    /// seçtiğinde ikisi aynıdır: uygun A (t1, 200) ve B (t2, 300) ile 300 ⇒ B, 500 ⇒ A ve B (istek anı sırasıyla). Üç durumda
    /// ayrılır: (i) kural seçmez (400 ⇒ <c>Ambiguous</c>; yalnız A ile 150 ⇒ <c>Mismatch</c>), varsayılan seçim en eskiden dolar,
    /// kuralınki boştur; (ii) kuralın seçtiği beklenti listenin sınırı dışındadır (21. kapsam): tek eşitse (200) varsayılan seçim
    /// boş, <c>OrderSetReliable</c> <c>false</c>; toplam eşitse (500) kuralın seçimi onu da kapsar, varsayılan seçim listedeki
    /// payıdır; (iii) kuralın seçtiği satır §5-6(c) ile "ödenmiş görünüyor" işaretlidir: satır seçilmemiş gelir. Öğe kaydın
    /// jetonunu ve kuralın kullandığı kalanı taşır: havaleyi değil (toplamda A 200, B 300), etkin tutarı değil (80 tahsisli
    /// 380'lik istek, 300'lük havale: kalan 300); istek yokken kuralın seçimi boştur.
    /// </summary>
    [Fact]
    public async Task Kuralin_kendi_secimi_olcum_icin_varsayilan_secimden_ayri()
    {
        using (var k = new Kit())
        {
            var a = k.AddLeaseInNewStream(T(1), count: 2);
            var b = k.AddLeaseInNewStream(T(2), count: 3);

            var x = await k.ReadAsync(Now, payment: 300m);

            x.Amount.Should().Be(AmountRuleOutcome.SingleEqual);
            ShouldPick(x, b);
            ShouldChoose(x, b);

            x = await k.ReadAsync(Now, payment: 500m);

            x.Amount.Should().Be(AmountRuleOutcome.AllSumEqual);
            ShouldPick(x, a, b);
            ShouldChoose(x, a, b);

            x = await k.ReadAsync(Now, payment: 400m);

            x.Amount.Should().Be(AmountRuleOutcome.Ambiguous);
            ShouldPick(x);
            ShouldChoose(x, a, b);
        }

        using (var k = new Kit())
        {
            var a = k.AddLeaseInNewStream(T(1), count: 2);

            var x = await k.ReadAsync(Now, payment: 150m);

            x.Amount.Should().Be(AmountRuleOutcome.Mismatch);
            ShouldPick(x);
            ShouldChoose(x, a);
        }

        using (var k = new Kit())
        {
            var a = k.AddLeaseInNewStream(T(1), count: 2); // 21. kapsam, listenin dışında, süresi geçmemiş
            for (var i = 0; i < PaymentExpectationReader.MaxScopes - 1; i++)
            {
                var closed = k.AddLeaseInNewStream(T(2 + i * 0.5), count: 1);
                foreach (var order in k.OrdersOf(closed)) k.Cancel(order, T(2.25 + i * 0.5));
            }
            var b = k.AddLeaseInNewStream(T(12), count: 3);

            var x = await k.ReadAsync(Now, payment: 200m);

            x.Rows.Select(r => r.RecordId).Should().Equal(new[] { b }, "A 21. kapsamdır, listede değil");
            x.Amount.Should().Be(AmountRuleOutcome.SingleEqual);
            ShouldPick(x, a);
            ShouldChoose(x);
            x.OrderSetReliable.Should().BeFalse("varsayılan seçim boş (Karar 9)");

            x = await k.ReadAsync(Now, payment: 500m);

            x.Amount.Should().Be(AmountRuleOutcome.AllSumEqual);
            x.RulePick.Should().Equal(
                [
                    new PickedExpectation(a, Version: 1, Remaining: 200m),
                    new PickedExpectation(b, Version: 1, Remaining: 300m),
                ],
                "toplam listenin dışındaki A'yı da seçer; her öğe havaleyi (500) değil kendi kalanını taşır");
            ShouldChoose(x, b);
        }

        using (var k = new Kit())
        {
            var a = k.AddLease(k.AddOrders(), T(1));
            k.AddApprovedPayment(k.Tt, T(0.5));

            var x = await k.ReadAsync(Now, payment: 380m);

            x.Amount.Should().Be(AmountRuleOutcome.SingleEqual);
            x.UnallocatedSinceStream.Should().BeTrue("yayından sonra kişiye tahsissiz ödeme onaylandı");
            Row(x, a).Should().BeEquivalentTo(new { PaidLooking = true, Selected = false });
            ShouldPick(x, a);
            ShouldChoose(x);
        }

        using (var k = new Kit())
        {
            var a = k.AddLease(k.AddOrders(), T(1));
            k.Allocate(a, 80m, T(2));
            k.SetVersion(a, 3);

            var x = await k.ReadAsync(Now, payment: 300m);

            x.Amount.Should().Be(AmountRuleOutcome.SingleEqual);
            x.RulePick.Should().Equal(new PickedExpectation(a, Version: 3, Remaining: 300m));
            Row(x, a).Should().BeEquivalentTo(new { Version = 3, Effective = 380m, Remaining = 300m },
                "öğe kaydın jetonunu ve kalanını taşır, etkin tutarı değil");
        }

        using (var k = new Kit())
        {
            (await k.ReadAsync(Now)).RulePick.Should().BeEmpty("istek yok");
        }
    }

    /// <summary>
    /// Tahsis görüntüsü (S3b planı Görev 6, Karar 8, 17): okunan her kayıt bir tahsis satırıdır, birimi kişi×kapsamdır (yayının
    /// Guid'iyle normalleştirilmiş kapsam). D (t1) ve ondan yeni U (t2, <c>Unconfirmed</c>) aynı birimdedir. Kapsamın vazgeçilmiş
    /// X'i (t1,5) geri alınmamış tahsisi (100) yüzünden okunur; tahsisi birimin parası gelmiş tutarındadır, kendisi satır değildir
    /// ve jetonlara girmez. Jetonlar okunan sürümledir (D 3, U 1). Birleştir/Ayır kapsamında (A {o1, o2}, B {o3}; §2.1) birim
    /// kayıttır: iki ayrı birim, ikisinin de jetonları kapsamın iki kaydı. Jetonlar değerlendirilen satırlarla sınırlı değildir
    /// (§5.3 "vazgeçilmemiş bütün kayıtlar"): üçüncü yayında en yeni <c>Delivered</c> E'den (t6) eski <c>Unconfirmed</c> V (t5,5,
    /// sürüm 2) ve canlı kira F tahsis satırı değildir ama jetondadır. <c>finish</c> ikisini de yazabilir (jetonu artırır,
    /// kapsamın görüntüsünü değiştirebilir); "Evet" ile <c>finish</c> ancak bu jetonlarla çarpışır.
    /// </summary>
    [Fact]
    public async Task Tahsis_goruntusu_birimleri_ve_kapsamin_vazgecilmemis_kayitlari()
    {
        using var k = new Kit();
        var orders = k.AddOrders();
        var d = k.AddLease(orders, T(1));
        var x = k.AddLease(orders, T(1.5), state: PaymentRequestState.Sending, leaseUntil: T(1.5).AddMinutes(2));
        k.Allocate(x, 100m, T(1.6));
        k.Abandon(x, T(1.7));
        var u = k.AddLease(orders, T(2), state: PaymentRequestState.Unconfirmed);
        k.SetVersion(d, 3);
        var scope = Kit.SessionScope(k.Stream);

        var p = await k.ReadAsync(Now);

        p.Allocation.Select(r => (r.RecordId, r.UnitKey)).Should().Equal(new[] { (d, scope), (u, scope) },
            "okunan her kayıt bir satırdır, D ile U aynı kişi×kapsam birimi; vazgeçilmiş X satır değildir");
        Allocation(p, d).Should().BeEquivalentTo(new
        {
            RequestedAt = T(1), Session = true, Effective = 380m, NetAmount = 380m, Paid = 100m, Remaining = 280m,
            Eligible = false, OnlySetChanged = false, Expired = false, Listed = true,
        }, "vazgeçilmiş kaydın tahsisi kişi×kapsamındır; kendisinden yeni Unconfirmed varken D güvenilmez");
        Allocation(p, u).Should().BeEquivalentTo(new { RequestedAt = T(2), Paid = 100m, Remaining = 280m, Listed = true });
        p.Tokens.Keys.Should().BeEquivalentTo(new[] { scope });
        p.Tokens[scope].Should().Equal(new[] { new RecordToken(d, 3), new RecordToken(u, 1) },
            "jetonlar kapsamın vazgeçilmemiş kayıtlarıdır, okunan sürümle");

        var stream = k.AddStream(T(3));
        var (o1, o2, o3) = (k.AddOrder(stream: stream), k.AddOrder(stream: stream), k.AddOrder(stream: stream));
        var a = k.AddLease([o1, o2], T(3.5), scope: Kit.SessionScope(stream), threshold: null, fee: null);
        var b = k.AddLease([o3], T(4), scope: Kit.SessionScope(stream), threshold: null, fee: null);

        p = await k.ReadAsync(Now);

        var (unitA, unitB) = (Allocation(p, a).UnitKey, Allocation(p, b).UnitKey);
        unitA.Should().NotBe(unitB, "Birleştir/Ayır kapsamında birim kayıttır");
        new[] { unitA, unitB }.Should().NotContain(Kit.SessionScope(stream));
        (Allocation(p, a).Remaining, Allocation(p, b).Remaining).Should().Be(((decimal?)200m, (decimal?)100m),
            "kalan kayıt düzeyindedir");
        p.Tokens[unitA].Should().Equal(new[] { new RecordToken(a, 1), new RecordToken(b, 1) },
            "kayıt biriminin jetonları da kapsamın vazgeçilmemiş bütün kayıtlarıdır");
        p.Tokens[unitB].Should().Equal(p.Tokens[unitA]);
        p.Tokens[scope].Should().Equal(new RecordToken(d, 3), new RecordToken(u, 1));

        var late = k.AddStream(T(5));
        var lateScope = Kit.SessionScope(late);
        var lateOrders = new[] { k.AddOrder(stream: late), k.AddOrder(stream: late), k.AddOrder(stream: late) };
        var v = k.AddLease(lateOrders, T(5.5), scope: lateScope, state: PaymentRequestState.Unconfirmed);
        var e = k.AddLease(lateOrders, T(6), scope: lateScope);
        var f = k.AddLease(lateOrders, Now.AddMinutes(-1), scope: lateScope, state: PaymentRequestState.Sending,
            leaseUntil: Now.AddMinutes(1));
        k.SetVersion(v, 2);

        p = await k.ReadAsync(Now);

        p.LiveLease.Should().BeTrue("F canlı kiradır");
        p.Allocation.Where(r => r.UnitKey == lateScope).Select(r => r.RecordId).Should().Equal(new[] { e },
            "en yeni Delivered'dan eski Unconfirmed ve canlı kira değerlendirilmez, tahsis satırı değildir");
        p.Tokens[lateScope].Should().Equal(new[] { new RecordToken(v, 2), new RecordToken(e, 1), new RecordToken(f, 1) },
            "jetonlar kapsamın vazgeçilmemiş bütün kayıtlarıdır: değerlendirilmeyen eski kayıt ve canlı kira dahil");
    }

    /// <summary>
    /// Kapanmış isteğin geri alınabilir tahsisi salt okunur gelir (tasarım §4.2, §6 <c>requests</c>; S3b planı Görev 6, Karar
    /// 17): okunan kapsamlarda kalanı 0 ya da altında ve süresi geçmemiş kayıtların birimindeki geri alınmamış, ödemesi banka
    /// kaynaklı olmayan <c>Payment</c> tahsisleri, listede olsun olmasın. Dönenler: R1 (kalan 0, bağsız siparişli, listede
    /// "ödenmiş görünüyor"), R2 (bir iptalden sonra 380 ödenmiş küçülmüş kayıt, kalan −100; tahsisin ödemesi S3b öncesi dekont,
    /// onay kaynağı boş) ve R3 (kalan 0, siparişleri tahsisten sonra bağlandı: listede değil). Dönmeyenler: R1'in geri alınmış
    /// tahsisi, süresi geçmiş R4'ünki, "Evet"le onaylanmış ödemenin (banka kaynaklı) kapattığı R5'inki ve kalanı açık R6'nın
    /// kısmi tahsisi.
    /// </summary>
    [Fact]
    public async Task Kapanmis_istegin_dekont_tahsisi_salt_okunur_banka_tahsisi_degil()
    {
        using var k = new Kit();
        var r1 = k.AddLeaseInNewStream(T(1));
        var reversed = k.Allocate(r1, 50m, T(1.2), payment: k.AddPayment(PaymentApprovalSource.ReceiptHuman, 50m, T(1.2)));
        k.Reverse(reversed, T(1.3));
        var closedR1 = k.Allocate(r1, 300m, T(1.5), payment: k.AddPayment(PaymentApprovalSource.ReceiptHuman, 300m, T(1.5)));

        var shrunk = k.AddStream(T(2));
        var shrunkOrders = new[] { k.AddOrder(stream: shrunk), k.AddOrder(stream: shrunk), k.AddOrder(stream: shrunk) };
        var r2 = k.AddLease(shrunkOrders, T(2.5), scope: Kit.SessionScope(shrunk));
        k.Cancel(shrunkOrders[0], T(2.6));
        var closedR2 = k.Allocate(r2, 380m, T(2.7), payment: k.AddPayment(source: null, 380m, T(2.7)));

        var r3 = k.AddLeaseInNewStream(T(3));
        var closedR3 = k.Allocate(r3, 300m, T(3.5), payment: k.AddPayment(PaymentApprovalSource.ReceiptHuman, 300m, T(3.5)));
        foreach (var order in k.OrdersOf(r3)) k.Bind(order, T(3.6));

        var r4 = k.AddLeaseInNewStream(S0.AddDays(-20));
        k.Allocate(r4, 300m, S0.AddDays(-19),
            payment: k.AddPayment(PaymentApprovalSource.ReceiptHuman, 300m, S0.AddDays(-19)));

        var r5 = k.AddLeaseInNewStream(T(4));
        k.Allocate(r5, 300m, T(4.5), payment: k.AddPayment(PaymentApprovalSource.BankHuman, 300m, T(4.5)));

        var r6 = k.AddLeaseInNewStream(T(5));
        k.Allocate(r6, 100m, T(5.5), payment: k.AddPayment(PaymentApprovalSource.ReceiptHuman, 100m, T(5.5)));

        var p = await k.ReadAsync(Now);

        var scopes = k.Db.PaymentRequestRecords.ToDictionary(r => r.Id, r => r.ScopeKey);
        p.Closed.Should().Equal(
            new ReversibleAllocation(closedR1.Id, r1, PaymentAllocationKind.Payment, 300m, scopes[r1], T(1)),
            new ReversibleAllocation(closedR2.Id, r2, PaymentAllocationKind.Payment, 380m, scopes[r2], T(2.5)),
            new ReversibleAllocation(closedR3.Id, r3, PaymentAllocationKind.Payment, 300m, scopes[r3], T(3)));
        Row(p, r1).Should().BeEquivalentTo(new { Remaining = 0m, PaidLooking = true }, "kapattığı istek listede kalır");
        Row(p, r2).Should().BeEquivalentTo(new { Effective = 280m, Remaining = -100m, OverpaidLooking = true });
        p.Rows.Should().NotContain(r => r.RecordId == r3, "siparişleri bağlı kapanmış istek listelenmez");
        Allocation(p, r3).Should().BeEquivalentTo(new { Remaining = 0m, Listed = false });
        Allocation(p, r4).Should().BeEquivalentTo(new { Remaining = 0m, Expired = true }, "süresi geçmiş kaydınki dönmez");
        Allocation(p, r5).Remaining.Should().Be(0m, "banka kaynaklı ödemenin tahsisi yalnız havalenin geri alınmasıyla");
        Allocation(p, r6).Remaining.Should().Be(200m, "kalanı açık istek kapanmamıştır");
    }

    /// <summary>Okuyucu DI kapsamından çözülür (kapsamlı bağımlılıkları ve <c>IOptions&lt;BankOptions&gt;</c>).</summary>
    [Fact]
    public void Okuyucu_DI_kapsamindan_cozulur()
    {
        using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().Should().NotBeNull();
    }

    private static ExpectationRow Row(PersonExpectations expectations, Guid record) =>
        expectations.Rows.Should().ContainSingle(r => r.RecordId == record).Which;

    /// <summary>Kaydın tahsis görüntüsündeki satırı (<see cref="PersonExpectations.Allocation"/>).</summary>
    internal static AllocationRow Allocation(PersonExpectations expectations, Guid record) =>
        expectations.Allocation.Should().ContainSingle(r => r.RecordId == record).Which;

    /// <summary>Varsayılan seçim verilen kayıtlardır, istek anı sırasıyla: <see cref="PersonExpectations.Chosen"/> ve
    /// <c>Selected</c> satırlar aynı kayıtlar (kayıt verilmezse ikisi de boş).</summary>
    private static void ShouldChoose(PersonExpectations expectations, params Guid[] records)
    {
        expectations.Chosen.Should().Equal(records);
        expectations.Rows.Where(r => r.Selected).Select(r => r.RecordId).Should().Equal(records,
            "satırların Selected'ı varsayılan seçimin kendisidir");
    }

    /// <summary>Tutar kuralının kendi seçimi (<see cref="PersonExpectations.RulePick"/>) verilen kayıtlardır, istek anı
    /// sırasıyla (kayıt verilmezse boş).</summary>
    private static void ShouldPick(PersonExpectations expectations, params Guid[] records) =>
        expectations.RulePick.Select(p => p.RecordId).Should().Equal(records);

    /// <summary>Hiçbir işareti olmayan satır, verilen kalanla.</summary>
    private static object Unmarked(decimal remaining) => new
    {
        Remaining = remaining, Unreliable = false, Expired = false, PaidLooking = false, OverpaidLooking = false,
    };

    /// <summary>
    /// Tek lisanslı InMemory dünyası: kişi (IG ve TT aynı üretilmiş <c>GroupId</c>'de), başka bir kişinin satırı ve s0'da
    /// başlayan yayın. Kimlik alanları üretilir, kişisel veri yok. Her yazım hemen kaydedilir; okuyucu izlemesiz okur. Yazıcı
    /// testleri (<see cref="PaymentAllocationWriterTests"/>) aynı dünyayı ve bağlamı (<see cref="Db"/>) kullanır.
    /// </summary>
    internal sealed class Kit : IDisposable
    {
        /// <summary>Okumanın varsayılan havale tutarı: tutar kuralı ve seçim buna göredir (Görev 7); Görev 6'nın testleri
        /// onları okumaz.</summary>
        private const decimal Payment = 380m;

        private readonly LicenseDbContext _db = new(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"expectation-reader-{Guid.NewGuid():N}").Options);

        public Kit()
        {
            var group = $"G-{Guid.NewGuid():N}";
            Ig = AddCustomer("instagram", group);
            Tt = AddCustomer("tiktok", group);
            Other = AddCustomer("instagram", group: null);
            Stream = AddStream(S0);
        }

        public Guid LicenseId { get; } = Guid.NewGuid();

        /// <summary>Okumanın yapıldığı asıl kayıt.</summary>
        public Guid Ig { get; }

        /// <summary>Kişinin öbür satırı.</summary>
        public Guid Tt { get; }

        /// <summary>Başka bir kişi.</summary>
        public Guid Other { get; }

        /// <summary>Varsayılan yayın (s0).</summary>
        public Guid Stream { get; }

        /// <summary>Dünyanın bağlamı: yazıcı tahsisi ve jetonu bunun izleyicisine yazar, test kaydeder.</summary>
        public LicenseDbContext Db => _db;

        public static string SessionScope(Guid stream) => $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";

        public void Dispose() => _db.Dispose();

        public Task<PersonExpectations> ReadAsync(
            DateTimeOffset now, int ttlDays = 14, decimal payment = Payment, ExpectationStepOverlay? overlay = null) =>
            new PaymentExpectationReader(
                    _db,
                    new PaymentPersonResolver(_db, new CustomerIdResolver(_db)),
                    new CustomerIdResolver(_db),
                    new BankPaymentTraces(_db),
                    Options.Create(new BankOptions { ExpectationTtlDays = ttlDays }))
                .ReadAsync(LicenseId, Ig, payment, now, CancellationToken.None, overlay);

        public Guid AddStream(DateTimeOffset startedAt)
        {
            var id = Guid.NewGuid();
            _db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = LicenseId, StartedAt = startedAt, UpdatedAt = startedAt });
            _db.SaveChanges();
            return id;
        }

        public void RemoveStream(Guid id)
        {
            _db.StreamSessions.Remove(_db.StreamSessions.Single(s => s.Id == id));
            _db.SaveChanges();
        }

        /// <summary>Basılmış, iptal edilmemiş sipariş; müşteri verilmezse IG, yayın verilmezse varsayılan yayın.</summary>
        public Guid AddOrder(decimal price = 100m, Guid? customer = null, Guid? stream = null)
        {
            var id = Guid.NewGuid();
            _db.Orders.Add(new Order
            {
                Id = id, LicenseId = LicenseId, SessionId = stream ?? Stream, CustomerId = (customer ?? Ig).ToString("N"),
                Platform = "instagram", Username = $"u_{id:N}", Price = price, AddedAt = S0, PrintedAt = S0, UpdatedAt = S0,
            });
            _db.SaveChanges();
            return id;
        }

        public Guid[] AddOrders(int count = 3, decimal price = 100m) =>
            Enumerable.Range(0, count).Select(_ => AddOrder(price)).ToArray();

        /// <summary>
        /// Kira (kaydeder). İstekteki fiyatlar siparişlerin bugünkü fiyatıdır; PT = Σ fiyat, TBB = PT + istekteki ayarla ücret
        /// (<see cref="ShippingRules.FeeToRequest"/>), Net = TBB − bakiyeden düşülen. <c>Sending</c> kirada Net ve kapanış anı
        /// boştur (<c>finish</c> gelmedi). Kapsam verilmezse varsayılan yayın, üyeler verilmezse kişinin iki satırı.
        /// </summary>
        public Guid AddLease(
            IReadOnlyList<Guid> orders,
            DateTimeOffset at,
            string? scope = null,
            PaymentRequestState state = PaymentRequestState.Delivered,
            decimal fromBalance = 0m,
            decimal? threshold = 500m,
            decimal? fee = 80m,
            bool recipientPays = false,
            DateTimeOffset? finishedAt = null,
            DateTimeOffset? leaseUntil = null,
            IReadOnlyList<Guid>? members = null)
        {
            var prices = orders.Select(o => _db.Orders.Single(x => x.Id == o).Price).ToList();
            var productTotal = prices.Sum();
            var beforeBalance = productTotal + ShippingRules.FeeToRequest(threshold, fee, productTotal, recipientPays);
            var sending = state == PaymentRequestState.Sending;
            var record = NewRecord(scope ?? SessionScope(Stream), PaymentRequestKind.Lease, state, at, members);
            record.ProductTotal = productTotal;
            record.TotalBeforeBalance = beforeBalance;
            record.NetAmount = sending ? null : beforeBalance - fromBalance;
            record.AppliedAmount = sending ? null : fromBalance;
            record.FullyFromBalance = sending ? null : beforeBalance == fromBalance;
            record.ShippingThresholdAtRequest = threshold;
            record.ShippingFeeAtRequest = fee;
            record.RecipientPaysAtRequest = recipientPays;
            record.LeaseUntil = leaseUntil ?? at + PaymentRequestLeaseService.LeaseDuration;
            record.FinishedAt = sending ? null : finishedAt ?? at.AddMinutes(1);
            record.RecordOrders = orders
                .Select((o, i) => new PaymentRequestRecordOrder { LicenseId = LicenseId, OrderId = o, PriceAtRequest = prices[i] })
                .ToList();
            _db.PaymentRequestRecords.Add(record);
            _db.SaveChanges();
            return record.Id;
        }

        /// <summary>Yeni yayında (istekten yarım saat önce başlar) o yayının <paramref name="count"/> siparişiyle (100'den) kira
        /// (kaydeder); istekte kargo kapalı: tutar Σ fiyat. Kayıt Id'si; siparişleri <see cref="OrdersOf"/>.</summary>
        public Guid AddLeaseInNewStream(DateTimeOffset at, int count = 3)
        {
            var stream = AddStream(at.AddMinutes(-30));
            var orders = Enumerable.Range(0, count).Select(_ => AddOrder(stream: stream)).ToArray();
            return AddLease(orders, at, scope: SessionScope(stream), threshold: null, fee: null);
        }

        /// <summary>Kaydın istekteki siparişleri.</summary>
        public Guid[] OrdersOf(Guid record) =>
            _db.PaymentRequestRecordOrders.Where(o => o.RecordId == record).Select(o => o.OrderId).ToArray();

        /// <summary>Kirasız kayıt (geri doldurma; kaydeder): istek anı istemcinin, kapanış anı sunucunun alış anı
        /// (verilmezse istek anı); PT, TBB, istekteki fiyat ve kargo değerleri boş.</summary>
        public Guid AddBackfill(
            IReadOnlyList<Guid> orders, DateTimeOffset at, decimal net, string? scope = null, DateTimeOffset? receivedAt = null)
        {
            var record = NewRecord(scope ?? SessionScope(Stream), PaymentRequestKind.Record, PaymentRequestState.Delivered, at,
                members: null);
            record.NetAmount = net;
            record.AppliedAmount = 0m;
            record.FullyFromBalance = false;
            record.FinishedAt = receivedAt ?? at;
            record.RecordOrders = orders
                .Select(o => new PaymentRequestRecordOrder { LicenseId = LicenseId, OrderId = o })
                .ToList();
            _db.PaymentRequestRecords.Add(record);
            _db.SaveChanges();
            return record.Id;
        }

        public void SetReceivedAt(Guid record, DateTimeOffset at)
        {
            _db.PaymentRequestRecords.Single(r => r.Id == record).FinishedAt = at;
            _db.SaveChanges();
        }

        /// <summary>Kaydın jetonu (kaydeder): her yazım bir artırır, burada doğrudan verilir.</summary>
        public void SetVersion(Guid record, int version)
        {
            _db.PaymentRequestRecords.Single(r => r.Id == record).Version = version;
            _db.SaveChanges();
        }

        /// <summary>Geç <c>finish abandoned</c>: süresi dolmuş kira ve <c>Unconfirmed</c> her sonucu alır, tahsisine bakılmaz
        /// (<see cref="PaymentRequestRecordService"/>).</summary>
        public void Abandon(Guid record, DateTimeOffset at)
        {
            var r = _db.PaymentRequestRecords.Single(x => x.Id == record);
            r.State = PaymentRequestState.Abandoned;
            r.FinishedAt = at;
            _db.SaveChanges();
        }

        /// <summary>S3a öncesi kira (ya da geri alma penceresinde açılan): <c>begin</c> istekteki fiyatları ve kargo
        /// değerlerini yazmadı.</summary>
        public void ClearRequestValues(Guid record)
        {
            var r = _db.PaymentRequestRecords.Include(x => x.RecordOrders).Single(x => x.Id == record);
            r.ShippingThresholdAtRequest = null;
            r.ShippingFeeAtRequest = null;
            r.RecipientPaysAtRequest = null;
            foreach (var line in r.RecordOrders) line.PriceAtRequest = null;
            _db.SaveChanges();
        }

        public void Cancel(Guid order, DateTimeOffset at, bool stamped = true) => UpdateOrder(order, o =>
        {
            o.CancelledAt = at;
            o.CancelSetAt = stamped ? at : null;
        });

        public void Uncancel(Guid order) => UpdateOrder(order, o =>
        {
            o.CancelledAt = null;
            o.CancelSetAt = null;
        });

        public void SetPrice(Guid order, decimal price) => UpdateOrder(order, o => o.Price = price);

        /// <summary>Siparişin müşterisi değişir (birleştirme, Ayır): başka kişiye geçen sipariş iptal edilmeden kişiden
        /// çıkar.</summary>
        public void SetCustomer(Guid order, Guid customer) => UpdateOrder(order, o => o.CustomerId = customer.ToString("N"));

        /// <summary>Adımsız kargo bağı ("Elle gir" ya da başka bilgisayar); damga verilmezse damgasız (mod Off).</summary>
        public void Bind(Guid order, DateTimeOffset? setAt) => UpdateOrder(order, o =>
        {
            o.ShipmentId ??= Guid.NewGuid();
            o.ShipmentSetAt = setAt;
        });

        public void Unbind(Guid order) => UpdateOrder(order, o =>
        {
            o.ShipmentId = null;
            o.ShipmentSetAt = null;
        });

        /// <summary>Tahsis (kaydeder; izlenen satırı döner). Ödeme verilmezse tohumlanmaz: okuyucu tahsisin ödemesine yalnız
        /// salt okunur tahsis satırı için bakar (banka kaynaklı mı), ödemesiz tahsis banka kaynaklı sayılmaz. §5-6(c)'nin onaylı
        /// ödemesi <see cref="AddApprovedPayment"/> ile ayrıca eklenir.</summary>
        public PaymentExpectationAllocation Allocate(
            Guid record, decimal amount, DateTimeOffset at, PaymentAllocationKind kind = PaymentAllocationKind.Payment,
            Payment? payment = null)
        {
            var allocation = new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId,
                PaymentId = kind == PaymentAllocationKind.Payment ? payment?.Id ?? Guid.NewGuid() : null,
                ExpectationId = record, Kind = kind, Amount = amount, CreatedAt = at,
            };
            _db.PaymentExpectationAllocations.Add(allocation);
            _db.SaveChanges();
            return allocation;
        }

        public void Reverse(PaymentExpectationAllocation allocation, DateTimeOffset at)
        {
            allocation.ReversedAt = at;
            _db.SaveChanges();
        }

        /// <summary>Siparişleri bağlamış canlı kargo adımı (kaydeder): adım satırları siparişin bağıyla aynı dosya ve damgayı
        /// taşır, <c>PriceAtApproval</c> verilmezse siparişin bugünkü fiyatıdır. <paramref name="excluded"/> satırlar kartta aday
        /// olup seçilmeyen donmuş satırdır (§4.6.2): koşucu ve devir onları bağlamaz, satır da sipariş de bağsız kalır.
        /// <paramref name="bound"/> false ise adım koşucunun henüz bağlamadığı <c>Waiting</c> adımdır: satırlar ve siparişler
        /// bağsız kalır.</summary>
        public PaymentShipmentStep AddStep(
            IReadOnlyList<Guid> orders, Guid? record, DateTimeOffset boundAt, bool excluded = false,
            decimal? priceAtApproval = null, bool bound = true)
        {
            var step = new PaymentShipmentStep
            {
                Id = Guid.NewGuid(), PaymentId = Guid.NewGuid(), LicenseId = LicenseId, CustomerKey = Ig.ToString("N"),
                State = bound ? PaymentShipmentStepState.Bound : PaymentShipmentStepState.Waiting, CreatedAt = boundAt,
                StateChangedAt = boundAt,
            };
            foreach (var id in orders)
                step.Orders.Add(new PaymentShipmentStepOrder
                {
                    OrderId = id, LicenseId = LicenseId, RecordId = record,
                    PriceAtApproval = priceAtApproval ?? _db.Orders.Single(o => o.Id == id).Price, Excluded = excluded,
                });
            _db.PaymentShipmentSteps.Add(step);
            if (excluded || !bound) _db.SaveChanges();
            else BindStep(step, boundAt);
            return step;
        }

        /// <summary>Adımın bindirmesi, satırların ve adımın bugünkü hâliyle (izlenen varlık; kaydedilmemiş değişiklik yoksa
        /// veritabanıyla aynı).</summary>
        public static ExpectationStepOverlay OverlayOf(PaymentShipmentStep step) =>
            new(step.Id, step.Orders
                .Select(o => new ExpectationStepOrder(o.OrderId, o.RecordId, o.PriceAtApproval, o.BoundShipmentId, o.BoundSetAt,
                    StepLive: step.State is not (PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed)))
                .ToList());

        /// <summary>Adımın bütün satırlarını ve siparişlerini yeni bir dosyaya bağlar (kaydeder): satır siparişin bağıyla aynı
        /// dosya ve damgayı taşır. <c>Excluded</c> işaretine dokunmaz.</summary>
        public void BindStep(PaymentShipmentStep step, DateTimeOffset boundAt)
        {
            var shipment = Guid.NewGuid();
            foreach (var row in step.Orders)
            {
                var order = _db.Orders.Single(o => o.Id == row.OrderId);
                order.ShipmentId = shipment;
                order.ShipmentSetAt = boundAt;
                row.BoundShipmentId = shipment;
                row.BoundSetAt = boundAt;
            }
            _db.SaveChanges();
        }

        public void SetStepRecord(PaymentShipmentStep step, Guid? record)
        {
            foreach (var order in step.Orders) order.RecordId = record;
            _db.SaveChanges();
        }

        /// <summary>Onay geri alındı, adımın geri alması bitti; kargoya verilmiş dosyadaki bağ durur.</summary>
        public void CloseStep(PaymentShipmentStep step)
        {
            step.State = PaymentShipmentStepState.Closed;
            _db.SaveChanges();
        }

        /// <summary>Kişinin bir satırına onaylanmış, tahsissiz ödeme (kaydeder).</summary>
        public Payment AddApprovedPayment(Guid customer, DateTimeOffset approvedAt)
        {
            var payment = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = customer, Amount = 500m, PaidAt = approvedAt,
                ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved, ApprovedAt = approvedAt,
                CreatedAt = approvedAt, UpdatedAt = approvedAt,
            };
            _db.Payments.Add(payment);
            _db.SaveChanges();
            return payment;
        }

        public void SetApprovedAt(Payment payment, DateTimeOffset at)
        {
            payment.ApprovedAt = at;
            _db.SaveChanges();
        }

        /// <summary>Onaylı, müşterisiz ödeme (kaydeder), verilen onay kaynağıyla: tahsisin ödemesi olarak (<see cref="Allocate"/>);
        /// müşterisiz olduğu için §5-6(c)'nin izine girmez.</summary>
        public Payment AddPayment(PaymentApprovalSource? source, decimal amount, DateTimeOffset approvedAt)
        {
            var payment = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, Amount = amount, PaidAt = approvedAt,
                ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved, ApprovalSource = source,
                ApprovedAt = approvedAt, CreatedAt = approvedAt, UpdatedAt = approvedAt,
            };
            _db.Payments.Add(payment);
            _db.SaveChanges();
            return payment;
        }

        public void ChangeShippingSettings(decimal threshold, decimal fee)
        {
            _db.LicenseShippingSettings.Add(new LicenseShippingSettings
            {
                LicenseId = LicenseId, FreeShippingThreshold = threshold, ShippingFee = fee, Version = 2, UpdatedAt = Now,
                UpdatedBy = LicenseShippingSettings.UpdatedByCli,
            });
            _db.SaveChanges();
        }

        /// <summary>Kişinin iki satırı da alıcı ödemeli.</summary>
        public void SetRecipientPays(bool active)
        {
            foreach (var customer in _db.WpfCustomerProjections.Where(p => p.Id == Ig || p.Id == Tt))
                customer.RecipientPaysActive = active;
            _db.SaveChanges();
        }

        private Guid AddCustomer(string platform, string? group)
        {
            var id = Guid.NewGuid();
            _db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = LicenseId, Platform = platform, Username = $"u_{id:N}", GroupId = group, UpdatedAt = S0,
            });
            _db.SaveChanges();
            return id;
        }

        private PaymentRequestRecord NewRecord(
            string scope, PaymentRequestKind kind, PaymentRequestState state, DateTimeOffset at, IReadOnlyList<Guid>? members)
        {
            var id = Guid.NewGuid();
            var hexes = (members ?? [Ig, Tt]).Select(m => m.ToString("N")).ToList();
            var personKey = PaymentPersonKey.ForCanonical(Ig, null);
            return new PaymentRequestRecord
            {
                Id = id, LicenseId = LicenseId, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hexes[0], ReplicaId = Guid.NewGuid(), Kind = kind, State = state,
                RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
                Members = hexes
                    .Select(h => new PaymentRequestMember { LicenseId = LicenseId, WpfCustomerId = h, ScopeKey = scope })
                    .ToList(),
            };
        }

        private void UpdateOrder(Guid id, Action<Order> change)
        {
            change(_db.Orders.Single(o => o.Id == id));
            _db.SaveChanges();
        }
    }
}
