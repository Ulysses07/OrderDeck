using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Expectations;

/// <summary>
/// Beklenti çekirdeği (banka havalesi spec'i 2026-10-10 §2.1, §4.6.1-2, §18.10, §15 "Küçülen küme"; S3a planı Karar 8-9):
/// etkin tutar, ücret, kalan, H1/H2, güncel borç ve <c>OrderSetReliable</c>. Saf: veritabanı yok, girdi okuyucunun anlık
/// görüntüsüdür. Kayıt varsayılanı 3×100 + 80 ücret: PT 300, TBB 380, Net 380, <c>PriceAtRequest</c> 100'ler; istekte eşik
/// 500, ücret 80, alıcı-öder false (<c>begin</c>'in bu istekte yazacağı değerler).
/// </summary>
public sealed class PaymentExpectationMathTests
{
    private static readonly DateTimeOffset RequestedAt = new(2026, 11, 2, 20, 0, 0, TimeSpan.FromHours(3));
    private static readonly DateTimeOffset CancelAt = RequestedAt.AddHours(1);

    /// <summary>Hiçbir şey değişmediyse etkin tutar <c>NetAmount</c>'tur: H1, H2'nin koşulları da tutar, tahsis yokken kalan 380.
    /// Bakiyeden 100 düşülmüş istekte (Net 280) etkin tutar yine <c>NetAmount</c>.</summary>
    [Fact]
    public void Degismemis_kume_H1_etkin_NetAmount()
    {
        var s = Default();

        s.Amounts.Should().Be(new RecordAmounts(Effective: 380m, Fee: 80m, H1: true, H2: true, CurrentNet: 380m));
        s.Remaining().Should().Be(380m);

        s.WithRecord(r => r with { NetAmount = 280m }).Amounts
            .Should().Be(new RecordAmounts(Effective: 280m, Fee: 80m, H1: true, H2: true, CurrentNet: 280m));
    }

    /// <summary>§15 "Küçülen küme": 380'lik istek bir iptalle 280'e iner (H2). 100 ödenince kalan 180, 180 daha ödenince 0 (ikinci
    /// ödemede küçülme bir daha düşmez). Bu durumdan ayrı kollar: (a) ilk ödeme geri alınırsa kalan 100; (b) onun yerine iptal geri
    /// alınırsa küme H1'e döner, etkin 380, kalan 100; (c) ikisi birden ⇒ 200. Aynı iptal iki başka istekte: (d) tamamı bakiyeden
    /// karşılanmış istekte (Net 0, bakiyeden 380) etkin tutar tabanlanmaz: 200 + 80 − 380 = −100, bakiyeden düşülen eksi kalan
    /// olarak görünür (§2.1); (e) <c>finish</c> gelmeden süresi dolmuş kirada (Net boş, <c>Unconfirmed</c>) istenen TBB'dir ve
    /// bakiyeden düşülen 0: etkin 280, güncel net istenen tutarla karşılaştırılır, H2.</summary>
    [Fact]
    public void Iptalle_kuculen_kume_H2_etkin_280_iki_odemeyle_kapanir()
    {
        var shrunk = Default().Cancel(0);
        var first = Paid(shrunk, 100m);
        var second = Paid(shrunk, 180m);

        shrunk.Amounts.Should().Be(new RecordAmounts(Effective: 280m, Fee: 80m, H1: false, H2: true, CurrentNet: 280m));
        shrunk.Remaining(first).Should().Be(180m);
        shrunk.Remaining(first, second).Should().Be(0m);

        shrunk.Remaining(Reversed(first), second).Should().Be(100m, "(a) ilk ödeme geri alındı");

        var restored = shrunk.Uncancel(0);
        restored.Amounts.Should().BeEquivalentTo(new { Effective = 380m, H1 = true });
        restored.Remaining(first, second).Should().Be(100m, "(b) iptal geri alındı");
        restored.Remaining(Reversed(first), second).Should().Be(200m, "(c) ikisi birden");

        var fullyFromBalance = Default().WithRecord(r => r with { NetAmount = 0m }).Cancel(0);
        fullyFromBalance.Amounts.Should().Be(
            new RecordAmounts(Effective: -100m, Fee: 80m, H1: false, H2: true, CurrentNet: -100m),
            "(d) tamamı bakiyeden karşılanmış istekte etkin tutar tabanlanmaz");
        fullyFromBalance.Remaining().Should().Be(-100m, "(d) bakiyeden düşülen eksi kalan olarak görünür");

        var unfinished = Default().WithRecord(r => r with { State = PaymentRequestState.Unconfirmed, NetAmount = null }).Cancel(0);
        unfinished.Amounts.Should().Be(
            new RecordAmounts(Effective: 280m, Fee: 80m, H1: false, H2: true, CurrentNet: 280m),
            "(e) net tutarı boş kirada istenen TBB, bakiyeden düşülen 0");
    }

    /// <summary>Ücret istemiş istekte küçülen kümenin ücreti istekteki ücrettir (TBB − PT): 2×100 + 80, bir iptal ⇒ 180. İstekteki
    /// kargo sütunları boş olsa da aynı: ücret istemiş istekte ücret ayardan yeniden hesaplanmaz.</summary>
    [Fact]
    public void Ucret_istemis_istekte_kuculen_kumenin_ucreti_istekteki_ucrettir()
    {
        var s = Lease([100m, 100m], beforeBalance: 280m, net: 280m, threshold: 500m, fee: 80m, recipientPays: false).Cancel(0);

        s.Amounts.Should().BeEquivalentTo(new { Effective = 180m, Fee = 80m, H2 = true });
        s.WithRecord(r => r with { ShippingThresholdAtRequest = null, ShippingFeeAtRequest = null, RecipientPaysAtRequest = null })
            .Amounts.Should().BeEquivalentTo(new { Effective = 180m, Fee = 80m });
    }

    /// <summary>Ücretsiz istekte iptal sayılan toplamı istekteki eşiğin altına indirince ücret istekteki eşik, ücret ve alıcı-öder
    /// değeriyle doğar: 3×400, eşik 1000, ücret 80; bir iptal ⇒ 800 + 80 = 880, H2. 1200 ödenmişse kalan −320.</summary>
    [Fact]
    public void Ucretsiz_istekte_iptal_esigin_altina_inince_ucret_dogar()
    {
        var shrunk = Lease([400m, 400m, 400m], beforeBalance: 1200m, net: 1200m, threshold: 1000m, fee: 80m, recipientPays: false)
            .Cancel(0);

        shrunk.Amounts.Should().Be(new RecordAmounts(Effective: 880m, Fee: 80m, H1: false, H2: true, CurrentNet: 880m));
        shrunk.Remaining(Paid(shrunk, 1200m)).Should().Be(-320m);
    }

    /// <summary>H2'nin son koşulu (§4.6.1-2): 950 + 60 ücretsizken (eşik 1000) 60 iptal edilince 950 + 80; güncel net tutar 1030
    /// <c>NetAmount</c>'u (1010) aşar, H2 değil. Etkin tutar en çok istenen tutardır: 1010.</summary>
    [Fact]
    public void Esik_altina_inip_ucret_dogan_kume_NetAmountu_asar_H2_degil()
    {
        var s = Lease([950m, 60m], beforeBalance: 1010m, net: 1010m, threshold: 1000m, fee: 80m, recipientPays: false).Cancel(1);

        s.Amounts.Should().Be(new RecordAmounts(Effective: 1010m, Fee: 80m, H1: false, H2: false, CurrentNet: 1030m));
    }

    /// <summary>Ücretin kümesi etkin tutarınkidir (§4.6.1-2): iptal edilmeden kişiden çıkan sipariş sayılan toplamda kalır, ücret
    /// doğurmaz (etkin 1200; H2 değil: düşen sipariş iptal edilmedi). Kişide kalan bir siparişin fiyatı 400'den 300'e inince etkin
    /// 1100; ücret kişideki kümeden (300 + 400) hesaplansaydı eşiğin altında kalır, 1180 olurdu.</summary>
    [Fact]
    public void Ucretin_kumesi_etkin_tutarinki_kisiden_cikis_ucret_dogurmaz()
    {
        var left = Lease([400m, 400m, 400m], beforeBalance: 1200m, net: 1200m, threshold: 1000m, fee: 80m, recipientPays: false)
            .LeavePerson(0);

        left.Amounts.Should().BeEquivalentTo(new { Fee = 0m, Effective = 1200m, H1 = false, H2 = false });
        left.Reprice(1, 300m).Amounts.Should().BeEquivalentTo(new { Fee = 0m, Effective = 1100m });
    }

    /// <summary>Ücretsiz istekte (3×400, Net 1200) iptalden sonra ücretin doğmadığı istek değerleri: alıcı ödemeli; alıcı-öder boş
    /// (boş değer ücret doğurmaz); eşik ya da ücret boş (yarım ayar kapalıdır, <c>begin</c>'in kuralı).</summary>
    public static TheoryData<bool?, decimal?, decimal?> NoFeeCases => new()
    {
        { true, 1000m, 80m },
        { null, 1000m, 80m },
        { false, null, 80m },
        { false, 1000m, null },
    };

    /// <summary>Bir iptalle sayılan toplam 800'e iner, ücret doğmaz: etkin 800.</summary>
    [Theory]
    [MemberData(nameof(NoFeeCases))]
    public void Ucret_dogmaz(bool? recipientPays, decimal? esik, decimal? ucret)
    {
        var s = Lease([400m, 400m, 400m], beforeBalance: 1200m, net: 1200m, threshold: esik, fee: ucret,
            recipientPays: recipientPays).Cancel(0);

        s.Amounts.Should().BeEquivalentTo(new { Fee = 0m, Effective = 800m });
    }

    /// <summary>Bütün siparişleri iptal edilen kümede ücret yoktur: etkin 0. 380 ödenmişse kalan −380.</summary>
    [Fact]
    public void Butun_siparisler_iptal_ucret_yok()
    {
        var none = Default().Cancel(0).Cancel(1).Cancel(2);

        none.Amounts.Should().BeEquivalentTo(new { Effective = 0m, Fee = 0m });
        none.Remaining(Paid(none, 380m)).Should().Be(-380m);
    }

    /// <summary>Ödemesiz kapanış (<c>Waived</c>, <c>Cancelled</c>) kalanı en çok 0'a indirir; eksiyi yalnız parası gelmiş tahsis
    /// (<c>Payment</c>, <c>OffBank</c>) doğurur (§2.1). "Kalanı sil" 380 ⇒ 0; sonra bir iptal ⇒ 0 (−100 değil); geri alınmış
    /// kapanış sayılmaz. İptalden sonra 380 ödenmişse −100, iptal geri alınınca 0. Karışık: bir iptalle 280, 100 ödendi, kalan 180
    /// silindi ⇒ 0; bir iptal daha (etkin 180) ⇒ 0, −100 değil.</summary>
    [Fact]
    public void Odemesiz_kapanis_kalani_en_cok_sifira_indirir()
    {
        var s = Default();
        var shrunk = s.Cancel(0);
        foreach (var kind in new[] { PaymentAllocationKind.Waived, PaymentAllocationKind.Cancelled })
        {
            var closed = Paid(s, 380m, kind);
            s.Remaining(closed).Should().Be(0m, kind.ToString());
            shrunk.Remaining(closed).Should().Be(0m, kind.ToString());
            shrunk.Remaining(Reversed(closed)).Should().Be(280m, kind.ToString());
        }

        foreach (var kind in new[] { PaymentAllocationKind.Payment, PaymentAllocationKind.OffBank })
        {
            var paid = Paid(s, 380m, kind);
            shrunk.Remaining(paid).Should().Be(-100m, kind.ToString());
            shrunk.Uncancel(0).Remaining(paid).Should().Be(0m, kind.ToString());
        }

        var partly = Paid(s, 100m);
        var waived = Paid(s, 180m, PaymentAllocationKind.Waived);
        shrunk.Remaining(partly, waived).Should().Be(0m);
        shrunk.Cancel(1).Remaining(partly, waived).Should().Be(0m);
    }

    /// <summary>Etkin tutar bağlı adımın <c>PriceAtApproval</c>'ını da görür (Karar 8e): fiyat 100'den 50'ye iner, 330 ödenir ve
    /// adım siparişi 50'yle bağlanır ⇒ kalan 0; fiyat 100'e dönünce de 0 (ödendiği fiyattan sonraki artış borcu açmaz). Adım canlı
    /// değilse (onay geri alındı) ya da adım siparişi bağlanmamışsa (donmuş satır; <c>BoundShipmentId</c> ya da <c>BoundSetAt</c>
    /// boş) kalan 50. Eşleme <c>OrderId</c> iledir: adım siparişinin <c>RecordId</c>'si boş olsa da sayılır; birden çok bağlı adımda
    /// en küçüğü, adımların sırasından bağımsız.</summary>
    [Fact]
    public void Bagli_adimin_PriceAtApprovali_fiyat_donusunu_borca_yazmaz()
    {
        var cheap = Default().Reprice(0, 50m);
        var paid = Paid(cheap, 330m);
        var bound = new ExpectationStepOrder(cheap.O(0), RecordId: cheap.Record.Id, PriceAtApproval: 50m,
            BoundShipmentId: Guid.NewGuid(), BoundSetAt: RequestedAt.AddHours(2), StepLive: true);

        cheap.WithStep(bound).Remaining(paid).Should().Be(0m);

        var back = cheap.Reprice(0, 100m);
        back.WithStep(bound).Remaining(paid).Should().Be(0m);
        back.WithStep(bound with { StepLive = false }).Remaining(paid).Should().Be(50m);
        back.WithStep(bound with { BoundShipmentId = null, BoundSetAt = null }).Remaining(paid).Should().Be(50m);
        back.WithStep(bound with { BoundShipmentId = null }).Remaining(paid).Should().Be(50m);
        back.WithStep(bound with { BoundSetAt = null }).Remaining(paid).Should().Be(50m);
        back.WithStep(bound with { RecordId = null }).Remaining(paid).Should().Be(0m);
        back.WithStep(bound with { PriceAtApproval = 80m }).WithStep(bound).Remaining(paid).Should().Be(0m);
        back.WithStep(bound).WithStep(bound with { PriceAtApproval = 80m }).Remaining(paid).Should().Be(0m);
    }

    /// <summary>Küçülüp ödenmiş istekte (bir iptal, 280 ödendi, kalan 0) sonraki fiyat artışı (100→120) ya da iptal edilmeden kişiden
    /// çıkış (Ayır) kalanı açmaz; Ayır H2 değildir (düşen sipariş iptal edilmedi).</summary>
    [Fact]
    public void Kuculup_odenmis_istekte_fiyat_artisi_ve_Ayir_kalani_acmaz()
    {
        var shrunk = Default().Cancel(0);
        var paid = Paid(shrunk, 280m);
        shrunk.Remaining(paid).Should().Be(0m);

        shrunk.Reprice(1, 120m).Remaining(paid).Should().Be(0m);

        var split = shrunk.LeavePerson(1);
        split.Remaining(paid).Should().Be(0m);
        split.Amounts.H2.Should().BeFalse();
    }

    /// <summary>Fiyat takası (100→120 ve 100→80, toplam aynı) H1 değildir (fiyat <c>PriceAtRequest</c>'ten farklı) ve H2 değildir
    /// (bir fiyat arttı); etkin tutar artışı saymaz: 100 + 80 + 100 + 80 = 360.</summary>
    [Fact]
    public void Fiyat_takasi_H1_ve_H2_degil()
    {
        var s = Default().Reprice(0, 120m).Reprice(1, 80m);

        s.Amounts.Should().BeEquivalentTo(new { Effective = 360m, H1 = false, H2 = false });
    }

    /// <summary>Hesaplanamayan kayıtta etkin tutar istenen tutardır, H1/H2 yok, güncel net boş (Karar 8b): boş
    /// <c>PriceAtRequest</c> (S3a öncesi kira; bir iptal olsa da) ve sunucuda bulunmayan sipariş ⇒ <c>NetAmount</c> 380; net tutarı
    /// boş <c>Unconfirmed</c> kira ⇒ TBB 380; siparişsiz kirasız kayıt (PT ve TBB boş), Net 200 ⇒ 200 ("hepsi iptal" kolu boş
    /// kümede tutmaz).</summary>
    [Fact]
    public void Siparissiz_bos_PriceAtRequest_ya_da_bulunmayan_siparis_etkin_istenen()
    {
        var noPrices = Default().WithoutPricesAtRequest();
        noPrices.Amounts.Should().BeEquivalentTo(new { Effective = 380m, H1 = false, H2 = false, CurrentNet = (decimal?)null });
        noPrices.Cancel(0).Amounts.Effective.Should().Be(380m);

        Default().WithoutOrder(0).Amounts
            .Should().BeEquivalentTo(new { Effective = 380m, H1 = false, H2 = false, CurrentNet = (decimal?)null });

        var unconfirmed = noPrices.WithRecord(r => r with { State = PaymentRequestState.Unconfirmed, NetAmount = null });
        PaymentExpectationMath.Requested(unconfirmed.Record).Should().Be(380m);
        unconfirmed.Amounts.Effective.Should().Be(380m);

        var orderless = new Scenario(
            new ExpectationRecord(Guid.NewGuid(), Version: 1, PaymentRequestKind.Record, PaymentRequestState.Delivered,
                PaymentRequestRules.LegacyScope, StartedAt: RequestedAt, FinishedAt: RequestedAt, LeaseUntil: null,
                ProductTotal: null, TotalBeforeBalance: null, NetAmount: 200m, ShippingThresholdAtRequest: null,
                ShippingFeeAtRequest: null, RecipientPaysAtRequest: null, Orders: [], MembersOutsidePerson: false),
            new Dictionary<Guid, ExpectationOrder>(), []);
        orderless.Amounts.Should().BeEquivalentTo(new { Effective = 200m, H1 = false, H2 = false, CurrentNet = (decimal?)null });
    }

    /// <summary>İstekten sonra eklenen sipariş kümeyi değiştirmez (§4.6.1-2 "Güncel küme"): kişinin yeni siparişi ⇒ H1, etkin
    /// 380.</summary>
    [Fact]
    public void Istekten_sonra_eklenen_siparis_kumeyi_degistirmez()
    {
        var s = Default().WithNewOrder(250m);

        s.Amounts.Should().Be(new RecordAmounts(Effective: 380m, Fee: 80m, H1: true, H2: true, CurrentNet: 380m));
    }

    /// <summary>Güncel borç (§4.6.1-2): kalanı 0 ya da altında olan ve boş kalan 0 sayılır: 180, −100, 0, boş ⇒ 180.</summary>
    [Fact]
    public void Guncel_borc_sifir_ve_alti_kalani_sifir_sayar()
    {
        PaymentExpectationMath.CurrentDebt([180m, -100m, 0m, null]).Should().Be(180m);
        PaymentExpectationMath.CurrentDebt([]).Should().Be(0m);
    }

    /// <summary>
    /// <c>OrderSetReliable</c> (§2.6, Karar 9): seçim boş değil; her kayıt kira, <c>session:</c> kapsamlı, <c>Delivered</c> ya da
    /// <c>Unconfirmed</c>; her kayıtta H1 ya da H2; H1'siz (yalnız kurala uyarak küçülmüş) kayıt varsa ödeme seçimin güncel
    /// borcundan büyük değil (Karar 9'un cevabı 2; §2.6'nın "eşit" lafzından ayrılır, Görev 7'de de): eksik ödemede küme istekten
    /// bilinir, adım <c>Shortage</c>'la sorulur; fazla ödemede neden <c>OrdersChanged</c>'dır, kart açılır (§4.6.1-2). Karışık
    /// seçimde de aynı: iki borcun toplamından eksik ödeme <c>true</c>, fazlası <c>false</c>. Değişmemiş kümede eksik ödeme de
    /// <c>true</c>. Kira, kapsam ve hâl kolları H1'li kayıtla sınanır: <c>false</c>'u yalnız o koşul verir.
    /// </summary>
    [Theory]
    [InlineData("H1", true)]
    [InlineData("H1, eksik ödeme", true)]
    [InlineData("H1, Unconfirmed", true)]
    [InlineData("H2, ödeme = borç", true)]
    [InlineData("H2, ödeme < borç", true)]
    [InlineData("H2, ödeme > borç", false)]
    [InlineData("H1 ve H2, ödeme = iki borcun toplamı", true)]
    [InlineData("H1 ve H2, eksik ödeme (yalnız H1'in borcu)", true)]
    [InlineData("H1 ve H2, ödeme > iki borcun toplamı", false)]
    [InlineData("Record", false)]
    [InlineData("cumulative", false)]
    [InlineData("legacy", false)]
    [InlineData("legacy:anahtar", false)]
    [InlineData("Sending", false)]
    [InlineData("Abandoned", false)]
    [InlineData("boş seçim", false)]
    [InlineData("boş PriceAtRequest", false)]
    public void OrderSetReliable(string durum, bool beklenen)
    {
        var unchanged = Default();
        var shrunk = Default().Cancel(0);
        var (selection, payment) = durum switch
        {
            "H1" => (Selection(unchanged), 380m),
            "H1, eksik ödeme" => (Selection(unchanged), 200m),
            "H1, Unconfirmed" => (Selection(unchanged.WithRecord(r => r with { State = PaymentRequestState.Unconfirmed })), 380m),
            "H2, ödeme = borç" => (Selection(shrunk), 280m),
            "H2, ödeme < borç" => (Selection(shrunk), 200m),
            "H2, ödeme > borç" => (Selection(shrunk), 380m),
            "H1 ve H2, ödeme = iki borcun toplamı" => (Selection(unchanged, shrunk), 660m),
            "H1 ve H2, eksik ödeme (yalnız H1'in borcu)" => (Selection(unchanged, shrunk), 380m),
            "H1 ve H2, ödeme > iki borcun toplamı" => (Selection(unchanged, shrunk), 700m),
            "Record" => (Selection(unchanged.WithRecord(r => r with { Kind = PaymentRequestKind.Record })), 380m),
            "cumulative" => (Selection(unchanged.WithRecord(r => r with { ScopeKey = PaymentRequestRules.CumulativeScope })), 380m),
            "legacy" => (Selection(unchanged.WithRecord(r => r with { ScopeKey = PaymentRequestRules.LegacyScope })), 380m),
            "legacy:anahtar" => (Selection(unchanged.WithRecord(
                r => r with { ScopeKey = $"{PaymentRequestRules.LegacyScopePrefix}{Guid.NewGuid():N}" })), 380m),
            "Sending" => (Selection(unchanged.WithRecord(r => r with { State = PaymentRequestState.Sending })), 380m),
            "Abandoned" => (Selection(unchanged.WithRecord(r => r with { State = PaymentRequestState.Abandoned })), 380m),
            "boş seçim" => (Selection(), 380m),
            "boş PriceAtRequest" => (Selection(unchanged.WithoutPricesAtRequest()), 380m),
            _ => throw new ArgumentOutOfRangeException(nameof(durum), durum, null),
        };
        var debt = PaymentExpectationMath.CurrentDebt(
            selection.Select(s => PaymentExpectationMath.Remaining(s.Amounts.Effective, [])));

        PaymentExpectationMath.OrderSetReliable(selection, payment, debt).Should().Be(beklenen);
    }

    // ── Kurulum ──────────────────────────────────────────────────────────

    /// <summary>Kayıt varsayılanı: 3×100 + 80 ücret; PT 300, TBB 380, Net 380; istekte eşik 500, ücret 80, alıcı-öder false.</summary>
    private static Scenario Default() =>
        Lease([100m, 100m, 100m], beforeBalance: 380m, net: 380m, threshold: 500m, fee: 80m, recipientPays: false);

    /// <summary>Teslim edilmiş kira: <c>session:</c> kapsamı, siparişler kişide ve toplama giriyor, istekteki fiyat güncel fiyat;
    /// PT siparişlerin toplamı.</summary>
    private static Scenario Lease(
        decimal[] prices, decimal beforeBalance, decimal? net, decimal? threshold, decimal? fee, bool? recipientPays)
    {
        var orders = prices.Select(NewOrder).ToList();
        var record = new ExpectationRecord(
            Id: Guid.NewGuid(), Version: 2, Kind: PaymentRequestKind.Lease, State: PaymentRequestState.Delivered,
            ScopeKey: $"{PaymentRequestRules.SessionScopePrefix}{Guid.NewGuid():N}",
            StartedAt: RequestedAt, FinishedAt: RequestedAt.AddMinutes(1), LeaseUntil: RequestedAt.AddMinutes(5),
            ProductTotal: prices.Sum(), TotalBeforeBalance: beforeBalance, NetAmount: net,
            ShippingThresholdAtRequest: threshold, ShippingFeeAtRequest: fee, RecipientPaysAtRequest: recipientPays,
            Orders: orders.Select(o => new ExpectationRecordOrder(o.Id, PriceAtRequest: o.Price)).ToList(),
            MembersOutsidePerson: false);
        return new Scenario(record, orders.ToDictionary(o => o.Id), []);
    }

    private static ExpectationOrder NewOrder(decimal price) =>
        new(Guid.NewGuid(), price, Contributes: true, InPerson: true, CancelledAt: null, CancelSetAt: null, ShipmentId: null,
            ShipmentSetAt: null);

    private static ExpectationAllocation Paid(
        Scenario s, decimal amount, PaymentAllocationKind kind = PaymentAllocationKind.Payment) =>
        new(s.Record.Id, kind, amount, CreatedAt: RequestedAt.AddHours(2), ReversedAt: null);

    private static ExpectationAllocation Reversed(ExpectationAllocation a) => a with { ReversedAt = RequestedAt.AddHours(3) };

    private static IReadOnlyList<(ExpectationRecord Record, RecordAmounts Amounts)> Selection(params Scenario[] scenarios) =>
        scenarios.Select(s => (s.Record, s.Amounts)).ToList();

    /// <summary>Bir kaydın anlık görüntüsü; değişiklikler yeni görüntü döner.</summary>
    private sealed record Scenario(
        ExpectationRecord Record,
        IReadOnlyDictionary<Guid, ExpectationOrder> Orders,
        IReadOnlyList<ExpectationStepOrder> Steps)
    {
        public RecordAmounts Amounts => PaymentExpectationMath.Evaluate(Record, Orders, Steps);

        public decimal? Remaining(params ExpectationAllocation[] allocations) =>
            PaymentExpectationMath.Remaining(Amounts.Effective, allocations);

        /// <summary>İstekteki <paramref name="i"/>. siparişin Id'si.</summary>
        public Guid O(int i) => Record.Orders[i].OrderId;

        /// <summary>İptal: damgalı, toplamaya girmez (<c>LabelRules.Contribution</c>).</summary>
        public Scenario Cancel(int i) =>
            Change(i, o => o with { CancelledAt = CancelAt, CancelSetAt = CancelAt, Contributes = false });

        public Scenario Uncancel(int i) => Change(i, o => o with { CancelledAt = null, CancelSetAt = null, Contributes = true });

        public Scenario Reprice(int i, decimal price) => Change(i, o => o with { Price = price });

        /// <summary>İptal edilmeden kişiden çıkar (Ayır, birleştirme).</summary>
        public Scenario LeavePerson(int i) => Change(i, o => o with { InPerson = false });

        public Scenario WithStep(ExpectationStepOrder step) => this with { Steps = [.. Steps, step] };

        public Scenario WithRecord(Func<ExpectationRecord, ExpectationRecord> change) => this with { Record = change(Record) };

        /// <summary>S3a öncesi kira: istekteki fiyatlar boş.</summary>
        public Scenario WithoutPricesAtRequest() =>
            WithRecord(r => r with { Orders = r.Orders.Select(o => o with { PriceAtRequest = null }).ToList() });

        /// <summary>İstekteki sipariş sunucuda yok.</summary>
        public Scenario WithoutOrder(int i)
        {
            var orders = new Dictionary<Guid, ExpectationOrder>(Orders);
            orders.Remove(O(i));
            return this with { Orders = orders };
        }

        /// <summary>Kişinin istekten sonraki siparişi: istekte değil.</summary>
        public Scenario WithNewOrder(decimal price)
        {
            var order = NewOrder(price);
            return this with { Orders = new Dictionary<Guid, ExpectationOrder>(Orders) { [order.Id] = order } };
        }

        private Scenario Change(int i, Func<ExpectationOrder, ExpectationOrder> change)
        {
            var orders = new Dictionary<Guid, ExpectationOrder>(Orders);
            orders[O(i)] = change(orders[O(i)]);
            return this with { Orders = orders };
        }
    }
}
