using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Expectations;

/// <summary>
/// Tahsis kuralı (banka havalesi spec'i 2026-10-10 §4.2, §4.6.1-2, §18.10, §15 Testler "Küçülen küme"; S3b planı Karar 8-9):
/// havalenin ("Evet", <see cref="PaymentExpectationMath.AllocateConfirm"/>) ve dekont onayının
/// (<see cref="PaymentExpectationMath.AllocateReceipt"/>) hangi birime ne kadar yazacağı. Saf: veritabanı yok, girdi tahsis
/// birimleridir. Birim varsayılanı A: 3×100 + 80, Net 380; bir iptalle etkin 280 ("280/380", küçülmüş). Birimin kalanı
/// çekirdekten hesaplanır (<see cref="PaymentExpectationMath.Remaining"/>): tahsis yazan kod ayrı hesap kurmaz.
/// </summary>
public sealed class PaymentAllocationMathTests
{
    private static readonly DateTimeOffset RequestedAt = new(2026, 11, 2, 20, 0, 0, TimeSpan.FromHours(3));

    // ── "Evet" (Karar 8) ─────────────────────────────────────────────────

    /// <summary>"Evet" en eski birimden başlar, sonuncusu kısmen kapanır (eksik ödeme): A 200 (t1), B 300 (t2); 400 ⇒ A 200,
    /// B 200. Seçilen kalanları aşan kısım, küçülmüş birim yoksa yazılmaz (fazla, S5): 600 ⇒ A 200, B 300, 100 yazılmaz. Sıra
    /// istek anınındır, girdinin sırası değil.</summary>
    [Fact]
    public void Evet_en_eskiden_sonuncusu_kismi_artan_yazilmaz()
    {
        var a = Normal(hour: 1, 200m);
        var b = Normal(hour: 2, 300m);

        PaymentExpectationMath.AllocateConfirm([b.Unit(), a.Unit()], 400m).Should().Equal(a.Line(200m), b.Line(200m));
        PaymentExpectationMath.AllocateConfirm([b.Unit(), a.Unit()], 600m).Should().Equal(a.Line(200m), b.Line(300m));
    }

    /// <summary>
    /// Küçülmüş birim (etkin 280, Net 380) kalanını aşan kısmı, parası gelmiş tahsisleri <c>NetAmount</c>'a varana dek alır;
    /// kalanı eksiye iner (§4.2, §15 "Küçülen küme"): 380 ⇒ A 380, kalan −100; iptal geri alınınca 0. Sonraki 50'lik havalede pay
    /// kalmamıştır (<c>NetAmount</c> − ödenmiş = 0): satır yok, 50 fazladır (S5).
    /// </summary>
    [Fact]
    public void Evet_kuculmus_kayda_NetAmounta_dek_kalan_eksiye_iner()
    {
        var a = Shrunk(hour: 1);

        PaymentExpectationMath.AllocateConfirm([a.Unit()], 380m).Should().Equal(a.Line(380m));
        a.Unit(paid: 380m).Remaining.Should().Be(-100m);
        a.Uncancelled().Unit(paid: 380m).Remaining.Should().Be(0m, "iptal geri alınınca");

        PaymentExpectationMath.AllocateConfirm([a.Unit(paid: 380m)], 50m).Should().BeEmpty();
    }

    /// <summary>
    /// §15 "Küçülen küme": iptalden sonra 330 + 50'lik iki havale, tahsis 380. İlki kalanı (280) ve küçülme payından 50'yi alır
    /// (tek satır 330, kalan −50); ikincisi payın kalanını (380 − 330) alır, kalan −100. Karşılaştırma (§4.6.1-2): 100 + 180'lik
    /// iki havalede küçülme bir kez düşer; ilki kısmi (kalan 180, 80 değil), ikincisi kalanı kapatır, pay kullanılmaz (kalan 0).
    /// </summary>
    [Fact]
    public void Iki_havale_330_ve_50_toplam_380()
    {
        var a = Shrunk(hour: 1);

        PaymentExpectationMath.AllocateConfirm([a.Unit()], 330m).Should().Equal(a.Line(330m));
        a.Unit(paid: 330m).Remaining.Should().Be(-50m);
        PaymentExpectationMath.AllocateConfirm([a.Unit(paid: 330m)], 50m).Should().Equal(a.Line(50m));
        a.Unit(paid: 380m).Remaining.Should().Be(-100m);

        PaymentExpectationMath.AllocateConfirm([a.Unit()], 100m).Should().Equal(a.Line(100m));
        a.Unit(paid: 100m).Remaining.Should().Be(180m, "ikinci Evet'te güncel borç 180, 80 değil");
        PaymentExpectationMath.AllocateConfirm([a.Unit(paid: 100m)], 180m).Should().Equal(a.Line(180m));
        a.Unit(paid: 280m).Remaining.Should().Be(0m);
    }

    /// <summary>
    /// Karışık seçimde önce bütün kalanlar, sonra aynı sırayla küçülme payı (Karar 8'in iki fazı): A 100 normal (t1) + B 280/380
    /// (t2), 480 ⇒ A 100, B 380. Küçülmüş birim daha eskiyse de payını kalanlardan sonra alır: B 280/380 (t1) + A 100 (t2), 400
    /// ⇒ B 300, A 100 (tek geçişte B 380'e dek alır, A'ya 20 kalırdı).
    /// </summary>
    [Fact]
    public void Evet_karisik_secimde_once_kalanlar_sonra_kuculme_payi()
    {
        var a = Normal(hour: 1, 100m);
        var b = Shrunk(hour: 2);
        PaymentExpectationMath.AllocateConfirm([a.Unit(), b.Unit()], 480m).Should().Equal(a.Line(100m), b.Line(380m));

        var olderShrunk = Shrunk(hour: 1);
        var newer = Normal(hour: 2, 100m);
        PaymentExpectationMath.AllocateConfirm([olderShrunk.Unit(), newer.Unit()], 400m)
            .Should().Equal(olderShrunk.Line(300m), newer.Line(100m));
    }

    /// <summary>
    /// Kalanı 0 ya da altındaki küçülmemiş birim tahsis almaz (seçimi yalnız bağsız siparişlerini kargo adımına verir, Karar 8),
    /// kalanı bilinmeyen birim de almaz. Küçülmemiş birimin <c>NetAmount</c> − ödenmiş farkı küçülme payı değildir: kalanı silinmiş
    /// A (380; 100 ödendi, 280 <c>Waived</c>; kalan 0), fazla ödenmiş B (300; 320 ödendi; kalan −20) ve kalanı bilinmeyen C; 380
    /// ⇒ satır yok. Açık D 300 de seçiliyse ⇒ D 300 (80 yazılmaz). Dekont kuralında da A ve B açık sayılmaz: tek açık D'ye 200
    /// kısmen yazılır, D'siz 100 ⇒ tahsis yok.
    /// </summary>
    [Fact]
    public void Kalani_sifir_alti_kuculmemis_ve_kalani_bilinmeyen_birim_tahsis_almaz()
    {
        var waived = Normal(hour: 1, 380m).Unit(paid: 100m, waived: 280m);
        var overpaid = Normal(hour: 2, 300m).Unit(paid: 320m);
        var unknown = Unknown(hour: 3).Unit();
        var d = Normal(hour: 4, 300m);

        waived.Remaining.Should().Be(0m);
        overpaid.Remaining.Should().Be(-20m);
        unknown.Remaining.Should().BeNull();
        PaymentExpectationMath.AllocateConfirm([waived, overpaid, unknown], 380m).Should().BeEmpty();
        PaymentExpectationMath.AllocateConfirm([waived, overpaid, unknown, d.Unit()], 380m).Should().Equal(d.Line(300m));

        PaymentExpectationMath.AllocateReceipt([waived, overpaid, d.Unit()], 200m).Should().Equal(d.Line(200m));
        PaymentExpectationMath.AllocateReceipt([waived, overpaid], 100m).Should().BeNull();
    }

    // ── Dekont onayı (Karar 9) ───────────────────────────────────────────

    /// <summary>Kalanı tutara eşit tek birime aralıktan önce bakılır (§4.2): A 280/380 + B 300, 300 ⇒ B 300. Aynı adımda bakılsaydı
    /// 300 A'nın [280, 380] aralığında da olduğu için iki eşleşme bulunur, hiç tahsis edilmezdi. Eşit birim tek olmalıdır: 300'lük
    /// iki açık birimde 300 ⇒ tahsis yok (iki eşleşme belirsizliktir, sıradaki kurala geçilmez). İlk eşleşme alınsaydı
    /// dekont tahmin edilen isteğe yazılırdı.</summary>
    [Fact]
    public void Dekont_tam_esit_tek_birim_araliktan_once()
    {
        var a = Shrunk(hour: 1);
        var b = Normal(hour: 2, 300m);

        PaymentExpectationMath.AllocateReceipt([a.Unit(), b.Unit()], 300m).Should().Equal(b.Line(300m));

        var first = Normal(hour: 1, 300m);
        var second = Normal(hour: 2, 300m);
        PaymentExpectationMath.AllocateReceipt([first.Unit(), second.Unit()], 300m).Should().BeNull();
    }

    /// <summary>Tutar tek küçülmüş birimin [kalan, <c>NetAmount</c> − ödenmiş] aralığındaysa hepsi ona yazılır, kalanı eksiye iner:
    /// A 280/380, 380 ⇒ A 380 (aralığın üst ucu); 280 ⇒ A 280 (kalana eşit). Başka açık birim varken de: A 280/380 + B 300, 350 ⇒
    /// A 350 (açıkların toplamı 580'in altında, açık birim iki: aralık kuralı olmasa tahsis yok). Aralığında olan küçülmüş birim
    /// tek olmalıdır: A 280/380 + C 280/380, 380 ⇒ tahsis yok (iki eşleşme belirsizliktir, sıradaki kurala geçilmez).</summary>
    [Fact]
    public void Dekont_tek_kuculmus_birimin_araliginda_hepsi_ona()
    {
        var a = Shrunk(hour: 1);

        PaymentExpectationMath.AllocateReceipt([a.Unit()], 380m).Should().Equal(a.Line(380m));
        PaymentExpectationMath.AllocateReceipt([a.Unit()], 280m).Should().Equal(a.Line(280m));

        var b = Normal(hour: 2, 300m);
        PaymentExpectationMath.AllocateReceipt([a.Unit(), b.Unit()], 350m).Should().Equal(a.Line(350m));

        var c = Shrunk(hour: 3);
        PaymentExpectationMath.AllocateReceipt([a.Unit(), c.Unit()], 380m).Should().BeNull();
    }

    /// <summary>Kalanı 0 ya da altında olan küçülmüş birim de adaydır (§4.2): A 280/380, 280 ödenmiş (kalan 0; aralık [0, 100]),
    /// 100 ⇒ A 100; 330 ödenmiş (kalan −50; aralık [−50, 50]), 50 ⇒ A 50.</summary>
    [Fact]
    public void Dekont_kalani_sifir_ya_da_eksi_kuculmus_birime()
    {
        var a = Shrunk(hour: 1);

        PaymentExpectationMath.AllocateReceipt([a.Unit(paid: 280m)], 100m).Should().Equal(a.Line(100m));
        PaymentExpectationMath.AllocateReceipt([a.Unit(paid: 330m)], 50m).Should().Equal(a.Line(50m));
    }

    /// <summary>Tutar açıkların toplamına eşit ya da bu toplamla küçülmüş birimlerin küçülmeden önceki kalanlarıyla kurulan toplam
    /// arasındaysa hepsi; artan aynı sırayla küçülmüşlere yazılır (§4.2): A 280/380 + B 300, 580 ⇒ A 280, B 300; 680 ⇒ A 380,
    /// B 300. 700 aralığın dışında ve açık birim iki ⇒ tahsis yok.</summary>
    [Fact]
    public void Dekont_toplama_ya_da_genis_araliga_esit_hepsi()
    {
        var a = Shrunk(hour: 1);
        var b = Normal(hour: 2, 300m);

        PaymentExpectationMath.AllocateReceipt([a.Unit(), b.Unit()], 580m).Should().Equal(a.Line(280m), b.Line(300m));
        PaymentExpectationMath.AllocateReceipt([a.Unit(), b.Unit()], 680m).Should().Equal(a.Line(380m), b.Line(300m));
        PaymentExpectationMath.AllocateReceipt([a.Unit(), b.Unit()], 700m).Should().BeNull();
    }

    /// <summary>Tek açık birimden küçük tutar kısmen ona yazılır: B 300, 200 ⇒ B 200. İki açık birimde (A 300 + B 200) hiçbir
    /// kurala uymayan 100 ⇒ tahsis yok, beklenti açık kalır.</summary>
    [Fact]
    public void Dekont_tek_acik_birimden_kucukse_kismi_ikide_yok()
    {
        var b = Normal(hour: 1, 300m);
        PaymentExpectationMath.AllocateReceipt([b.Unit()], 200m).Should().Equal(b.Line(200m));

        var first = Normal(hour: 1, 300m);
        var second = Normal(hour: 2, 200m);
        PaymentExpectationMath.AllocateReceipt([first.Unit(), second.Unit()], 100m).Should().BeNull();
    }

    /// <summary>
    /// Bir adımda birden çok eşleşme belirsizliktir, sonraki adıma geçilmez: tahsis yok (sahip kararı §16-9'un ilkesi: sunucu
    /// hangi siparişin ödendiğini bilemiyorsa kendisi bağlamaz). A 300 + B 300 (ikisi açık) + C 280/380, 300 ⇒ tahsis yok:
    /// eşitlik adımı iki eşleşme bulur; aralık adımına geçilseydi 300 C'ye yazılırdı. Kalanı 0 iki küçülmüş birim (280/380, 280
    /// ödenmiş; aralık [0, 100]), 80 ⇒ tahsis yok: aralık adımı iki eşleşme bulur; toplam adımına geçilseydi 80 en eskiye
    /// yazılırdı. 160'tan 80'e küçülmüş iki açık birim, 160 ⇒ tahsis yok, tutar açıkların toplamına tam eşit olsa da: 160 ikisinin
    /// güncel kalanı da, birinin küçülmeden önceki tutarı da olabilir; toplam adımına geçilseydi ikisi de ödenmiş görünürdü.
    /// </summary>
    [Fact]
    public void Dekont_bir_adimda_birden_cok_eslesme_varsa_sonraki_adima_gecilmez_tahsis_yok()
    {
        var a = Normal(hour: 1, 300m);
        var b = Normal(hour: 2, 300m);
        var c = Shrunk(hour: 3);
        PaymentExpectationMath.AllocateReceipt([a.Unit(), b.Unit(), c.Unit()], 300m).Should().BeNull();

        var older = Shrunk(hour: 1);
        var newer = Shrunk(hour: 2);
        PaymentExpectationMath.AllocateReceipt([older.Unit(paid: 280m), newer.Unit(paid: 280m)], 80m).Should().BeNull();

        var first = Shrunk(hour: 1, effective: 80m, net: 160m);
        var second = Shrunk(hour: 2, effective: 80m, net: 160m);
        PaymentExpectationMath.AllocateReceipt([first.Unit(), second.Unit()], 160m).Should().BeNull();
    }

    /// <summary>Tutarı 0 olan dekont (gönderimde tutarı okunamayan dekont 0 yazılır) tahsis üretmez: kalanı 0 küçülmüş birimin
    /// aralığına ([0, 100]) ya da tek açık birimin kısmi kuralına düşüp 0'lık satır yazmaz, null döner. "Evet"te 0 tutar satır
    /// üretmez.</summary>
    [Fact]
    public void Dekont_tutari_sifirsa_tahsis_yok()
    {
        var a = Shrunk(hour: 1);
        var b = Normal(hour: 2, 300m);

        PaymentExpectationMath.AllocateReceipt([a.Unit(paid: 280m)], 0m).Should().BeNull();
        PaymentExpectationMath.AllocateReceipt([b.Unit()], 0m).Should().BeNull();
        PaymentExpectationMath.AllocateConfirm([a.Unit(), b.Unit()], 0m).Should().BeEmpty();
    }

    // ── Kurulum ──────────────────────────────────────────────────────────

    /// <summary>Küçülmemiş birim: etkin tutar = <c>NetAmount</c> = <paramref name="amount"/>.</summary>
    private static Debt Normal(int hour, decimal amount) => NewDebt(hour, amount, amount);

    /// <summary>Küçülmüş birim; varsayılan A: 3×100 + 80, Net 380, bir iptalle etkin 280.</summary>
    private static Debt Shrunk(int hour, decimal effective = 280m, decimal net = 380m) => NewDebt(hour, effective, net);

    /// <summary>Kalanı bilinmeyen birim: istenen tutar (<c>NetAmount</c>, TBB) bilinmiyor, etkin tutar boş.</summary>
    private static Debt Unknown(int hour) => NewDebt(hour, effective: null, net: null);

    private static Debt NewDebt(int hour, decimal? effective, decimal? net) =>
        new($"{PaymentRequestRules.SessionScopePrefix}{Guid.NewGuid():N}", Guid.NewGuid(), RequestedAt.AddHours(hour),
            effective, net);

    /// <summary>Bir birimin borcu: anahtarı, temsilcisi, istek anı, etkin tutarı ve <c>NetAmount</c>'u sabit; tahsislerini
    /// <see cref="Unit"/> alır.</summary>
    private sealed record Debt(string Key, Guid Id, DateTimeOffset RequestedAt, decimal? Effective, decimal? Net)
    {
        /// <summary>Okunan birim: kalan çekirdekten (geri alınmamış <c>Payment</c> <paramref name="paid"/> ve <c>Waived</c>
        /// <paramref name="waived"/>), ödenmiş yalnız <c>Payment</c>, küçülmüş = etkin &lt; <c>NetAmount</c>.</summary>
        public AllocationUnit Unit(decimal paid = 0m, decimal waived = 0m) => new(
            Key, Id, RequestedAt,
            Remaining: PaymentExpectationMath.Remaining(Effective, Allocations(paid, waived)),
            NetAmount: Net,
            Paid: paid,
            Shrunk: Effective < Net);

        /// <summary>İptal geri alındı: küme H1'e döner, etkin tutar <c>NetAmount</c>.</summary>
        public Debt Uncancelled() => this with { Effective = Net };

        public AllocationLine Line(decimal amount) => new(Id, amount);

        private IEnumerable<ExpectationAllocation> Allocations(decimal paid, decimal waived)
        {
            if (paid != 0m)
                yield return new ExpectationAllocation(
                    Id, PaymentAllocationKind.Payment, paid, CreatedAt: RequestedAt.AddHours(1), ReversedAt: null);
            if (waived != 0m)
                yield return new ExpectationAllocation(
                    Id, PaymentAllocationKind.Waived, waived, CreatedAt: RequestedAt.AddHours(1), ReversedAt: null);
        }
    }
}
