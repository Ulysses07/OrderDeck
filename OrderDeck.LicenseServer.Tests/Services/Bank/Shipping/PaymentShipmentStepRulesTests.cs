using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Kargo adımının saf kuralları (<see cref="PaymentShipmentStepRules"/>; banka havalesi spec'i 2026-10-10 §4.6.1-3, §4.6.2, §4.6.3;
/// S3d planı Görev 2, Karar 5, 6, 13, 27, 28): doğum nedeni, alıcı-öder ve eşik soruları, geçerli kararlar ve seçimli nedenler,
/// bekleyen adım, kayıtsız adımın "karar duruyor" yedeği, en acil adım, kararın kebab teli ve kargo olaylarının adları. Saf:
/// veritabanı yok (olay adının sütun sınırı yalnız modelden okunur); tutarlar çekirdekten
/// (<see cref="PaymentExpectationMath.Evaluate"/>), olgu okuyucunun biçimiyle (<see cref="RecordFacts"/>). Kayıt varsayılanı 3×100 +
/// 80 ücret: PT 300, TBB 380, Net 380, istekteki fiyatlar 100; istekte eşik 500, ücret 80, alıcı-öder false.
/// </summary>
public sealed class PaymentShipmentStepRulesTests
{
    private static readonly DateTimeOffset RequestedAt = new(2026, 11, 2, 20, 0, 0, TimeSpan.FromHours(3));
    private static readonly DateTimeOffset CancelAt = RequestedAt.AddHours(1);

    // ── Doğum nedeni (Karar 5) ───────────────────────────────────────────

    /// <summary>
    /// <see cref="Dogum_nedeni_tablosu"/>'nun satırları (tutarlar <see cref="Birth"/>'te). Bir iptal (etkin 280, H2): 280 ⇒ yok,
    /// 200 ⇒ <c>Shortage</c>, 380 ve 300 ⇒ <c>OrdersChanged</c>. Kurala uyarak küçülüp kuruşu kuruşuna ödenen küme: 3×400 ücretsiz
    /// (eşik 1000), bir iptal ⇒ 880 (ücret istekteki eşikten doğar); 2×100 + 80, bir iptal ⇒ 180; fiyat 100→50 ⇒ 330. 950 + 60
    /// ücretsizken 60 iptal: güncel net 1030 > 1010, H2 değil ⇒ her tutarda <c>OrdersChanged</c>. Kuralın tutmadığı değişimler:
    /// iptalsiz kişiden çıkış, fiyat artışı (damgasız push dahil: çekirdek damgaya bakmaz), boş <c>PriceAtRequest</c>, toplamı
    /// aynı takas. İstekten sonra eklenen sipariş neden değildir. Kümesi bilinen kayıt kira + <c>session:</c> + etkin
    /// <c>Delivered</c> ya da <c>Unconfirmed</c>'dır: değişmemiş, tam ödenmiş <c>Unconfirmed</c> kira kendiliğinden bağlanır. Boş
    /// seçim, <c>cumulative</c>, <c>legacy</c>, kirasız ve etkin hâli <c>Sending</c> olan kayıt ⇒ <c>OrderSetUnknown</c>. Sıra:
    /// kirasız kayıt fazla ödemeli H2'nin <c>OrdersChanged</c>'ından, kümesi bilinmeyen kayıt eksik ödemenin <c>Shortage</c>'ından
    /// önce gelir (<c>Shortage</c> yalnız seçimi baştan sona kira + <c>session:</c> olan onayda doğar, Karar 1); eksik ödeme
    /// alıcı-öder sorusundan önce gelir; tam ödemede alıcı-öder koşulu <c>RecipientPays</c>'tir.
    /// </summary>
    private static readonly string[] BirthCaseNames =
    [
        "bir iptal, 280",
        "bir iptal, 200",
        "bir iptal, 380",
        "bir iptal, 300",
        "3×400 ücretsiz, bir iptal, 880",
        "2×100 + 80, bir iptal, 180",
        "fiyat 100→50, 330",
        "950 + 60, 60 iptal, 1010",
        "950 + 60, 60 iptal, 950",
        "950 + 60, 60 iptal, 1030",
        "iptalsiz kişiden çıkan",
        "fiyat artışı (damgasız push dahil)",
        "boş PriceAtRequest",
        "takas 100→120 + 100→80",
        "istekten sonra eklenen sipariş",
        "Unconfirmed kira, H1, tam ödeme",
        "boş seçim",
        "cumulative",
        "legacy",
        "kirasız",
        "etkin Sending",
        "sıra: kirasız + fazla ödemeli H2",
        "sıra: cumulative (H1) + eksik ödeme",
        "sıra: H1, eksik ödeme ve alıcı-öder koşulu",
        "H1, tam ödeme ve alıcı-öder koşulu",
    ];

    /// <summary><see cref="BirthCaseNames"/>, teorinin verisi olarak.</summary>
    public static TheoryData<string> BirthCases
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var name in BirthCaseNames) data.Add(name);
            return data;
        }
    }

    /// <summary>Doğum nedeni tek saf fonksiyondan (Karar 5; §4.6.1-2/3): sıra <c>OrderSetUnknown</c>, <c>OrdersChanged</c>,
    /// <c>Shortage</c>, <c>RecipientPays</c>, neden yok. Satırlar <see cref="BirthCaseNames"/>'te.</summary>
    [Theory]
    [MemberData(nameof(BirthCases))]
    public void Dogum_nedeni_tablosu(string vaka)
    {
        var c = Birth(vaka);

        PaymentShipmentStepRules.BirthReason(c.Selection, c.Payment, c.Debt, c.RecipientPaysQuestion)
            .Should().Be(c.Expected, vaka);
    }

    /// <summary>
    /// S3a Karar 9'un cevabı 2 (<c>&lt;=</c>) ile <c>Confirmed</c> olayının <c>OrderSetReliable</c>'ı doğum nedeniyle aynı şeyi söyler:
    /// <see cref="Dogum_nedeni_tablosu"/>'nun her satırında <c>OrderSetReliable</c> ⇔ neden seçimsiz ya da yok (∉ {
    /// <c>OrderSetUnknown</c>, <c>OrdersChanged</c> }). Doğum kuralı <c>OrderSetReliable</c>'ın son satırına bağlanmaz; sahip cevabı 1
    /// derse ("eşit") yalnız bu test döner.
    /// </summary>
    [Fact]
    public void Cevap_2_ile_OrderSetReliable_secimsiz_nedenle_ayni()
    {
        foreach (var vaka in BirthCaseNames)
        {
            var c = Birth(vaka);
            var reason = PaymentShipmentStepRules.BirthReason(c.Selection, c.Payment, c.Debt, c.RecipientPaysQuestion);

            PaymentExpectationMath.OrderSetReliable(c.Selection.Select(f => (f.Record, f.Amounts)).ToList(), c.Payment, c.Debt)
                .Should().Be(reason is not (PaymentShipmentStepReason.OrderSetUnknown or PaymentShipmentStepReason.OrdersChanged),
                    vaka);
        }
    }

    // ── Eşik ve alıcı-öder soruları (§4.6.1-6, Karar 6) ─────────────────

    /// <summary>
    /// Eşik bağlamadan sonra sorulur (§4.6.1-6; koşucunun (d)'si ve Karar 19'un kaldırması): karar yok ya da <c>normal</c>, dosya
    /// açık, lisansın bugünkü ayarı açık ve havuz eşikte ya da üstünde ⇒ sorulur. <c>hold</c>, <c>ship-now</c>,
    /// <c>recipient-pays</c>, kapalı dosya, yarım ya da hiç olmayan ayar ve eşiğin altındaki havuz ⇒ sorulmaz.
    /// </summary>
    [Theory]
    [InlineData("karar yok")]
    [InlineData("normal")]
    [InlineData("havuz eşiğin üstünde")]
    [InlineData("hold")]
    [InlineData("ship-now")]
    [InlineData("recipient-pays")]
    [InlineData("dosya kapalı")]
    [InlineData("ayar yarım")]
    [InlineData("ayar yok")]
    [InlineData("havuz eşiğin altında")]
    public void Esik_sorusu(string vaka)
    {
        var on = Settings(500m, 80m);
        (PaymentShipmentStepDecision? Decision, bool Open, decimal Pool, LicenseShippingSettingsStore.Snapshot Settings,
            bool Expected) c = vaka switch
        {
            "karar yok" => (null, true, 500m, on, true),
            "normal" => (PaymentShipmentStepDecision.Normal, true, 500m, on, true),
            "havuz eşiğin üstünde" => (null, true, 750m, on, true),
            "hold" => (PaymentShipmentStepDecision.Hold, true, 500m, on, false),
            "ship-now" => (PaymentShipmentStepDecision.ShipNow, true, 500m, on, false),
            "recipient-pays" => (PaymentShipmentStepDecision.RecipientPays, true, 500m, on, false),
            "dosya kapalı" => (null, false, 500m, on, false),
            "ayar yarım" => (null, true, 500m, Settings(500m, null), false),
            "ayar yok" => (null, true, 500m, LicenseShippingSettingsStore.Missing, false),
            "havuz eşiğin altında" => (null, true, 499.99m, on, false),
            _ => throw new ArgumentOutOfRangeException(nameof(vaka), vaka, null),
        };

        PaymentShipmentStepRules.AsksThreshold(c.Decision, c.Open, c.Pool, c.Settings).Should().Be(c.Expected, vaka);
    }

    /// <summary>
    /// <c>RecipientPays</c> = kişi bayrağı ∧ bugünkü çekmecenin koşulu (Karar 6): lisansın bugünkü ayarı açık, birimlerin
    /// <c>ProductTotal</c> toplamı eşiğin altında ve aralarında kargo istememiş (etkin tutarında ücret olmayan) birim var. Kargosu
    /// istenmiş istek sorulmaz; ücretsiz istek iptalle eşiğin altına inip ücret doğurduysa da sorulmaz (3×400, eşik 1000, bir
    /// iptal; bugün 2000/150: doğmuş ücret "istenmiş" sayılır, yoksa "Alıcı öder" kargoyu iki kez alırdı). Aynı istek
    /// değişmemişken bugünkü eşik PT'nin üstündeyse sorulur (soru masaüstünün bugünkü sorusudur). Toplam birimler üzerindendir:
    /// iki birimden biri ücretsizse sorulur, iki ücretsiz birimin toplamı eşikteyse sorulmaz. Bayrak yokken, ayar kapalı ya da
    /// yarımken ve PT eşikteyken sorulmaz.
    /// </summary>
    [Theory]
    [InlineData("bayrak, ayar açık, PT eşiğin altında, ücretsiz birim")]
    [InlineData("kargosu istenmiş (TBB > PT)")]
    [InlineData("ücretsiz istek küçülmeyle ücret doğurmuş")]
    [InlineData("aynı istek değişmemiş, bugünkü eşik PT'nin üstünde")]
    [InlineData("iki birim, biri ücretsiz")]
    [InlineData("iki ücretsiz birimin PT toplamı eşikte")]
    [InlineData("bayrak yok")]
    [InlineData("ayar kapalı")]
    [InlineData("ayar yarım: ücret yok")]
    [InlineData("ayar yarım: eşik yok")]
    [InlineData("PT eşikte")]
    public void RecipientPays_kisi_bayragi_ve_cekmece_kosulu(string vaka)
    {
        var free = Lease([100m, 100m, 100m], beforeBalance: 300m, threshold: null, fee: null);
        var free400 = Lease([400m, 400m, 400m], beforeBalance: 1200m, threshold: 1000m, fee: 80m);
        (bool Flag, decimal? Threshold, decimal? Fee, Req[] Units, bool Expected) c = vaka switch
        {
            "bayrak, ayar açık, PT eşiğin altında, ücretsiz birim" => (true, 500m, 80m, new[] { free }, true),
            "kargosu istenmiş (TBB > PT)" => (true, 500m, 80m, new[] { Default() }, false),
            "ücretsiz istek küçülmeyle ücret doğurmuş" => (true, 2000m, 150m, new[] { free400.Cancel(0) }, false),
            "aynı istek değişmemiş, bugünkü eşik PT'nin üstünde" => (true, 2000m, 150m, new[] { free400 }, true),
            "iki birim, biri ücretsiz" => (true, 1000m, 80m, new[] { Default(), free }, true),
            "iki ücretsiz birimin PT toplamı eşikte" =>
                (true, 600m, 80m, new[] { free, Lease([100m, 100m, 100m], beforeBalance: 300m, threshold: null, fee: null) }, false),
            "bayrak yok" => (false, 500m, 80m, new[] { free }, false),
            "ayar kapalı" => (true, null, null, new[] { free }, false),
            "ayar yarım: ücret yok" => (true, 500m, null, new[] { free }, false),
            "ayar yarım: eşik yok" => (true, null, 80m, new[] { free }, false),
            "PT eşikte" => (true, 300m, 80m, new[] { free }, false),
            _ => throw new ArgumentOutOfRangeException(nameof(vaka), vaka, null),
        };

        PaymentShipmentStepRules.RecipientPaysQuestion(c.Flag, c.Threshold, c.Fee, c.Units.Select(u => u.Facts).ToList())
            .Should().Be(c.Expected, vaka);
    }

    // ── Karar (§4.6.2) ───────────────────────────────────────────────────

    /// <summary>
    /// Geçerli kararlar (§4.6.2 "Geçerlilik"): <c>Threshold</c>'da yalnız <c>ship-now</c> ve <c>hold</c> (eşik çekmecesinin iki
    /// düğmesi), boş seçimde yalnız <c>normal</c>, öbür nedenlerde <c>normal</c>, <c>hold</c>, <c>recipient-pays</c>. Seçimli
    /// nedenler (<c>orderIds</c> zorunlu): <c>OrderSetUnknown</c>, <c>OrdersChanged</c>, <c>NothingToBind</c>, yalnız
    /// <c>NeedsDecision</c> adımda; onaydan sonraki iptalle doğan <c>BoundNeedsDecision(OrdersChanged)</c> seçimsizdir.
    /// </summary>
    [Theory]
    [InlineData("Threshold")]
    [InlineData("boş seçim")]
    [InlineData("Shortage")]
    [InlineData("RecipientPays")]
    [InlineData("OrderSetUnknown")]
    [InlineData("OrdersChanged")]
    [InlineData("NothingToBind")]
    public void Gecerli_kararlar_ve_secimli_nedenler(string neden)
    {
        PaymentShipmentStepDecision[] all =
            [PaymentShipmentStepDecision.Normal, PaymentShipmentStepDecision.Hold, PaymentShipmentStepDecision.RecipientPays];
        (PaymentShipmentStepReason Reason, bool EmptySelection, PaymentShipmentStepDecision[] Allowed, bool Selective) c = neden switch
        {
            "Threshold" => (PaymentShipmentStepReason.Threshold, false,
                new[] { PaymentShipmentStepDecision.ShipNow, PaymentShipmentStepDecision.Hold }, false),
            "boş seçim" => (PaymentShipmentStepReason.OrderSetUnknown, true, new[] { PaymentShipmentStepDecision.Normal }, true),
            "Shortage" => (PaymentShipmentStepReason.Shortage, false, all, false),
            "RecipientPays" => (PaymentShipmentStepReason.RecipientPays, false, all, false),
            "OrderSetUnknown" => (PaymentShipmentStepReason.OrderSetUnknown, false, all, true),
            "OrdersChanged" => (PaymentShipmentStepReason.OrdersChanged, false, all, true),
            "NothingToBind" => (PaymentShipmentStepReason.NothingToBind, false, all, true),
            _ => throw new ArgumentOutOfRangeException(nameof(neden), neden, null),
        };

        PaymentShipmentStepRules.AllowedDecisions(c.Reason, c.EmptySelection).Should().Equal(c.Allowed);
        PaymentShipmentStepRules.IsSelective(PaymentShipmentStepState.NeedsDecision, c.Reason).Should().Be(c.Selective);
        PaymentShipmentStepRules.IsSelective(PaymentShipmentStepState.BoundNeedsDecision, c.Reason)
            .Should().BeFalse("bağlı adımın sorusu seçimsizdir: karar yalnız dosyaya uygulanır");
        PaymentShipmentStepRules.IsSelective(PaymentShipmentStepState.Waiting, c.Reason).Should().BeFalse();
    }

    // ── Bekleyen adım (§4.6.3) ve kayıtsız adımın yedeği (Karar 13) ──────

    /// <summary>
    /// Bekleyen adım (§4.6.3): <c>NeedsDecision</c>, <c>BoundNeedsDecision</c>; ya da <c>Waiting</c> veya <c>Reverting</c> iken
    /// neden <c>ModeOff</c> ya da <c>RetryExhausted</c>. <c>SessionLive</c> (devirde kendiliğinden biter), nedensiz
    /// <c>Waiting</c>/<c>Reverting</c>, <c>Bound</c> ve <c>Closed</c> bekleyen değildir. Tek tanım: bellekteki sınama ve sorgunun
    /// ifadesi (<see cref="PaymentShipmentStepRules.Pending"/>, sayaç ve liste) aynı sonucu verir.
    /// </summary>
    [Theory]
    [InlineData("NeedsDecision")]
    [InlineData("BoundNeedsDecision")]
    [InlineData("Waiting + ModeOff")]
    [InlineData("Waiting + RetryExhausted")]
    [InlineData("Reverting + ModeOff")]
    [InlineData("Reverting + RetryExhausted")]
    [InlineData("Waiting + SessionLive")]
    [InlineData("nedensiz Waiting")]
    [InlineData("nedensiz Reverting")]
    [InlineData("Bound")]
    [InlineData("Closed")]
    public void Bekleyen_adim_tanimi(string hal)
    {
        (PaymentShipmentStepState State, PaymentShipmentStepReason? Reason, bool Expected) c = hal switch
        {
            "NeedsDecision" => (PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.Shortage, true),
            "BoundNeedsDecision" => (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold, true),
            "Waiting + ModeOff" => (PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.ModeOff, true),
            "Waiting + RetryExhausted" => (PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.RetryExhausted, true),
            "Reverting + ModeOff" => (PaymentShipmentStepState.Reverting, PaymentShipmentStepReason.ModeOff, true),
            "Reverting + RetryExhausted" => (PaymentShipmentStepState.Reverting, PaymentShipmentStepReason.RetryExhausted, true),
            "Waiting + SessionLive" => (PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive, false),
            "nedensiz Waiting" => (PaymentShipmentStepState.Waiting, null, false),
            "nedensiz Reverting" => (PaymentShipmentStepState.Reverting, null, false),
            "Bound" => (PaymentShipmentStepState.Bound, null, false),
            "Closed" => (PaymentShipmentStepState.Closed, null, false),
            _ => throw new ArgumentOutOfRangeException(nameof(hal), hal, null),
        };
        var step = Step(c.State, c.Reason);

        PaymentShipmentStepRules.IsPending(step).Should().Be(c.Expected, hal);
        new[] { step }.AsQueryable().Any(PaymentShipmentStepRules.Pending)
            .Should().Be(c.Expected, "sorgunun ifadesi bellekteki sınamayla aynı");
    }

    /// <summary>
    /// Kayıtsız adımın "kargo kararı duruyor" yedeği (Karar 13): önceki hâl <c>Bound</c> ya da <c>BoundNeedsDecision</c> ∧ karar
    /// <c>hold</c>, <c>recipient-pays</c> ya da <c>ship-now</c> ⇒ duruyor (koşucu kayıtsız dosyaya dokunmaz). Saklı karar
    /// (<c>Waiting</c>(<c>SessionLive</c>) adımın kararı: dosyaya uygulanmadı), <c>normal</c> (durum değiştirmez) ve kararsız adım ⇒
    /// duruyor değil.
    /// </summary>
    [Theory]
    [InlineData("Bound + Hold")]
    [InlineData("BoundNeedsDecision + RecipientPays")]
    [InlineData("Bound + ShipNow")]
    [InlineData("Waiting(SessionLive) + Hold")]
    [InlineData("Bound + Normal")]
    [InlineData("kararsız Bound")]
    public void Karar_duruyor_mu(string vaka)
    {
        (PaymentShipmentStepState Prior, PaymentShipmentStepDecision? Decision, bool Expected) c = vaka switch
        {
            "Bound + Hold" => (PaymentShipmentStepState.Bound, PaymentShipmentStepDecision.Hold, true),
            "BoundNeedsDecision + RecipientPays" =>
                (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepDecision.RecipientPays, true),
            "Bound + ShipNow" => (PaymentShipmentStepState.Bound, PaymentShipmentStepDecision.ShipNow, true),
            "Waiting(SessionLive) + Hold" => (PaymentShipmentStepState.Waiting, PaymentShipmentStepDecision.Hold, false),
            "Bound + Normal" => (PaymentShipmentStepState.Bound, PaymentShipmentStepDecision.Normal, false),
            "kararsız Bound" => (PaymentShipmentStepState.Bound, null, false),
            _ => throw new ArgumentOutOfRangeException(nameof(vaka), vaka, null),
        };

        PaymentShipmentStepRules.DecisionKept(c.Prior, c.Decision).Should().Be(c.Expected, vaka);
    }

    // ── En acil adım (Karar 28) ve tel (Karar 22) ────────────────────────

    /// <summary>
    /// En acil adım (Karar 28): karar bekleyen &gt; <c>ModeOff</c>/<c>RetryExhausted</c> &gt; <c>SessionLive</c> &gt; <c>Waiting</c>
    /// &gt; <c>Reverting</c> &gt; <c>Bound</c> &gt; <c>Closed</c>; karar bekleyen ikisi birlikteyse <c>NeedsDecision</c> (S3b'nin
    /// Onaylananlar sırası); adım yoksa boş. Karar telde kebab (<c>normal</c>, <c>hold</c>, <c>ship-now</c>,
    /// <c>recipient-pays</c>); ayrıştırma yalnız bu dört dizeyi kabul eder (enum adı, büyük harf, sayı ve boşluk yok).
    /// </summary>
    [Fact]
    public void En_acil_adim_sirasi_ve_kebab_tel()
    {
        PaymentShipmentStep[] urgentFirst =
        [
            Step(PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrderSetUnknown),
            Step(PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold),
            Step(PaymentShipmentStepState.Reverting, PaymentShipmentStepReason.ModeOff),
            Step(PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive),
            Step(PaymentShipmentStepState.Waiting, null),
            Step(PaymentShipmentStepState.Reverting, null),
            Step(PaymentShipmentStepState.Bound, null),
            Step(PaymentShipmentStepState.Closed, null),
        ];
        var left = Enumerable.Reverse(urgentFirst).ToList();
        foreach (var expected in urgentFirst)
        {
            PaymentShipmentStepRules.MostUrgent(left).Should().BeSameAs(expected, $"{expected.State}/{expected.Reason}");
            left.Remove(expected);
        }

        PaymentShipmentStepRules.MostUrgent([]).Should().BeNull();
        PaymentShipmentStepRules.MostUrgent(
                [Step(PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive),
                    Step(PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.RetryExhausted)])!
            .Reason.Should().Be(PaymentShipmentStepReason.RetryExhausted, "tükenen deneme bekleyendir, canlı yayın değil");

        Enum.GetValues<PaymentShipmentStepDecision>().Select(PaymentShipmentStepRules.Wire)
            .Should().Equal("normal", "hold", "ship-now", "recipient-pays");
        foreach (var decision in Enum.GetValues<PaymentShipmentStepDecision>())
        {
            PaymentShipmentStepRules.TryParseDecision(PaymentShipmentStepRules.Wire(decision), out var parsed).Should().BeTrue();
            parsed.Should().Be(decision);
        }
        foreach (var wire in new[] { null, "", "ShipNow", "Ship-Now", "ship_now", "2", " hold", "NORMAL" })
            PaymentShipmentStepRules.TryParseDecision(wire, out _).Should().BeFalse(wire ?? "null");
    }

    // ── Olay adları (Karar 27) ───────────────────────────────────────────

    /// <summary>
    /// Kargo olaylarının sekiz adı (Karar 27; ad = değer, yazılmış ad değişmez) hareketin karar olaylarına girmez: karar anı ve
    /// Onaylananlar'ın onaylayanı bozulmaz (S3b Karar 19); karar olaylarının kümesi aynı kalır. En uzun ad (24) olayın
    /// <c>Action</c> sütununa sığar.
    /// </summary>
    [Fact]
    public void Kargo_olaylari_karar_anina_girmez()
    {
        string[] shipping =
        [
            BankDecisionActions.ShipmentBound, BankDecisionActions.ShipmentUnbound, BankDecisionActions.ShipmentBondMoved,
            BankDecisionActions.ShipmentKeptShipped, BankDecisionActions.ShipmentDecided, BankDecisionActions.ShipmentStepChanged,
            BankDecisionActions.ShipmentDecisionApplied, BankDecisionActions.ShipmentDecisionReverted,
        ];

        shipping.Should().Equal("ShipmentBound", "ShipmentUnbound", "ShipmentBondMoved", "ShipmentKeptShipped", "ShipmentDecided",
            "ShipmentStepChanged", "ShipmentDecisionApplied", "ShipmentDecisionReverted");
        BankDecisionActions.DecisionActions.Should().NotIntersectWith(shipping);
        BankDecisionActions.DecisionActions.Should().BeEquivalentTo(
            new[]
            {
                BankDecisionActions.Evaluated, BankDecisionActions.Reevaluated, BankDecisionActions.Declined,
                BankDecisionActions.Dismissed, BankDecisionActions.Restored, BankDecisionActions.Confirmed,
                BankDecisionActions.ReceiptClosed, BankDecisionActions.Reverted,
            },
            "kargo olayları karar olaylarının kümesini değiştirmez");

        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"shipping-actions-{Guid.NewGuid():N}").Options);
        var max = db.Model.FindEntityType(typeof(BankDecisionEvent))!.FindProperty(nameof(BankDecisionEvent.Action))!.GetMaxLength();
        shipping.Max(name => name.Length).Should().BeLessThanOrEqualTo(max!.Value);
    }

    // ── Kurulum ──────────────────────────────────────────────────────────

    /// <summary><see cref="Dogum_nedeni_tablosu"/>'nun bir satırı: seçimin olguları, havale, seçimin güncel borcu (tahsis yok:
    /// kalanlar etkin tutarlardır), alıcı-öder sorusu ve beklenen neden.</summary>
    private sealed record BirthCase(
        IReadOnlyList<RecordFacts> Selection,
        decimal Payment,
        decimal Debt,
        bool RecipientPaysQuestion,
        PaymentShipmentStepReason? Expected);

    private static BirthCase Birth(string vaka)
    {
        var unchanged = Default();
        var oneCancelled = Default().Cancel(0);
        var nearThreshold = Lease([950m, 60m], beforeBalance: 1010m, threshold: 1000m, fee: 80m).Cancel(1);
        return vaka switch
        {
            "bir iptal, 280" => Case([oneCancelled], 280m, null),
            "bir iptal, 200" => Case([oneCancelled], 200m, PaymentShipmentStepReason.Shortage),
            "bir iptal, 380" => Case([oneCancelled], 380m, PaymentShipmentStepReason.OrdersChanged),
            "bir iptal, 300" => Case([oneCancelled], 300m, PaymentShipmentStepReason.OrdersChanged),
            "3×400 ücretsiz, bir iptal, 880" =>
                Case([Lease([400m, 400m, 400m], beforeBalance: 1200m, threshold: 1000m, fee: 80m).Cancel(0)], 880m, null),
            "2×100 + 80, bir iptal, 180" =>
                Case([Lease([100m, 100m], beforeBalance: 280m, threshold: 500m, fee: 80m).Cancel(0)], 180m, null),
            "fiyat 100→50, 330" => Case([unchanged.Reprice(0, 50m)], 330m, null),
            "950 + 60, 60 iptal, 1010" => Case([nearThreshold], 1010m, PaymentShipmentStepReason.OrdersChanged),
            "950 + 60, 60 iptal, 950" => Case([nearThreshold], 950m, PaymentShipmentStepReason.OrdersChanged),
            "950 + 60, 60 iptal, 1030" => Case([nearThreshold], 1030m, PaymentShipmentStepReason.OrdersChanged),
            "iptalsiz kişiden çıkan" => Case([unchanged.LeavePerson(0)], 380m, PaymentShipmentStepReason.OrdersChanged),
            "fiyat artışı (damgasız push dahil)" =>
                Case([unchanged.Reprice(0, 120m)], 380m, PaymentShipmentStepReason.OrdersChanged),
            "boş PriceAtRequest" => Case([unchanged.WithoutPricesAtRequest()], 380m, PaymentShipmentStepReason.OrdersChanged),
            "takas 100→120 + 100→80" =>
                Case([unchanged.Reprice(0, 120m).Reprice(1, 80m)], 360m, PaymentShipmentStepReason.OrdersChanged),
            "istekten sonra eklenen sipariş" => Case([unchanged.WithNewOrder(250m)], 380m, null),
            "Unconfirmed kira, H1, tam ödeme" =>
                Case([unchanged.WithRecord(r => r with { State = PaymentRequestState.Unconfirmed })], 380m, null),
            "boş seçim" => Case([], 380m, PaymentShipmentStepReason.OrderSetUnknown),
            "cumulative" => Case([unchanged.WithRecord(r => r with { ScopeKey = PaymentRequestRules.CumulativeScope })], 380m,
                PaymentShipmentStepReason.OrderSetUnknown),
            "legacy" => Case([unchanged.WithRecord(r => r with { ScopeKey = PaymentRequestRules.LegacyScope })], 380m,
                PaymentShipmentStepReason.OrderSetUnknown),
            "kirasız" => Case([Backfill(380m)], 380m, PaymentShipmentStepReason.OrderSetUnknown),
            "etkin Sending" => Case([unchanged.WithRecord(r => r with { State = PaymentRequestState.Sending })], 380m,
                PaymentShipmentStepReason.OrderSetUnknown),
            "sıra: kirasız + fazla ödemeli H2" =>
                Case([Backfill(380m), oneCancelled], 700m, PaymentShipmentStepReason.OrderSetUnknown),
            "sıra: cumulative (H1) + eksik ödeme" =>
                Case([unchanged.WithRecord(r => r with { ScopeKey = PaymentRequestRules.CumulativeScope })], 300m,
                    PaymentShipmentStepReason.OrderSetUnknown),
            "sıra: H1, eksik ödeme ve alıcı-öder koşulu" =>
                Case([unchanged], 300m, PaymentShipmentStepReason.Shortage, recipientPaysQuestion: true),
            "H1, tam ödeme ve alıcı-öder koşulu" =>
                Case([unchanged], 380m, PaymentShipmentStepReason.RecipientPays, recipientPaysQuestion: true),
            _ => throw new ArgumentOutOfRangeException(nameof(vaka), vaka, null),
        };
    }

    private static BirthCase Case(
        Req[] selection, decimal payment, PaymentShipmentStepReason? expected, bool recipientPaysQuestion = false)
    {
        var facts = selection.Select(r => r.Facts).ToList();
        var debt = PaymentExpectationMath.CurrentDebt(facts.Select(f => PaymentExpectationMath.Remaining(f.Amounts.Effective, [])));
        return new BirthCase(facts, payment, debt, recipientPaysQuestion, expected);
    }

    /// <summary>Kayıt varsayılanı: 3×100 + 80 ücret; PT 300, TBB 380, Net 380; istekte eşik 500, ücret 80, alıcı-öder false.</summary>
    private static Req Default() => Lease([100m, 100m, 100m], beforeBalance: 380m, threshold: 500m, fee: 80m);

    /// <summary>Teslim edilmiş kira: <c>session:</c> kapsamı, siparişler kişide ve toplama giriyor, istekteki fiyat güncel fiyat;
    /// PT siparişlerin toplamı, Net TBB (bakiyeden düşülen yok), istekte alıcı-öder false.</summary>
    private static Req Lease(decimal[] prices, decimal beforeBalance, decimal? threshold, decimal? fee)
    {
        var orders = prices.Select(NewOrder).ToList();
        var record = new ExpectationRecord(
            Id: Guid.NewGuid(), Version: 2, Kind: PaymentRequestKind.Lease, State: PaymentRequestState.Delivered,
            ScopeKey: $"{PaymentRequestRules.SessionScopePrefix}{Guid.NewGuid():N}",
            StartedAt: RequestedAt, FinishedAt: RequestedAt.AddMinutes(1), LeaseUntil: RequestedAt.AddMinutes(5),
            ProductTotal: prices.Sum(), TotalBeforeBalance: beforeBalance, NetAmount: beforeBalance,
            ShippingThresholdAtRequest: threshold, ShippingFeeAtRequest: fee, RecipientPaysAtRequest: false,
            Orders: orders.Select(o => new ExpectationRecordOrder(o.Id, PriceAtRequest: o.Price)).ToList(),
            MembersOutsidePerson: false);
        return new Req(record, orders.ToDictionary(o => o.Id));
    }

    /// <summary>Kirasız kayıt (geri doldurma): üç sipariş, PT, TBB, istekteki fiyatlar ve kargo değerleri boş; etkin tutarı
    /// istenen tutardır.</summary>
    private static Req Backfill(decimal net)
    {
        var orders = new[] { NewOrder(100m), NewOrder(100m), NewOrder(100m) };
        var record = new ExpectationRecord(
            Id: Guid.NewGuid(), Version: 1, Kind: PaymentRequestKind.Record, State: PaymentRequestState.Delivered,
            ScopeKey: $"{PaymentRequestRules.SessionScopePrefix}{Guid.NewGuid():N}",
            StartedAt: RequestedAt, FinishedAt: RequestedAt, LeaseUntil: null, ProductTotal: null, TotalBeforeBalance: null,
            NetAmount: net, ShippingThresholdAtRequest: null, ShippingFeeAtRequest: null, RecipientPaysAtRequest: null,
            Orders: orders.Select(o => new ExpectationRecordOrder(o.Id, PriceAtRequest: null)).ToList(),
            MembersOutsidePerson: false);
        return new Req(record, orders.ToDictionary(o => o.Id));
    }

    private static ExpectationOrder NewOrder(decimal price) =>
        new(Guid.NewGuid(), price, Contributes: true, InPerson: true, CancelledAt: null, CancelSetAt: null, ShipmentId: null,
            ShipmentSetAt: null);

    private static LicenseShippingSettingsStore.Snapshot Settings(decimal? threshold, decimal? fee) =>
        new(Version: 1, FreeShippingThreshold: threshold, Fee: fee, UpdatedAt: RequestedAt, UpdatedBy: LicenseShippingSettings.UpdatedByCli);

    private static PaymentShipmentStep Step(PaymentShipmentStepState state, PaymentShipmentStepReason? reason) => new()
    {
        Id = Guid.NewGuid(), PaymentId = Guid.NewGuid(), LicenseId = Guid.NewGuid(), CustomerKey = Guid.NewGuid().ToString("N"),
        State = state, Reason = reason, CreatedAt = RequestedAt, StateChangedAt = RequestedAt,
    };

    /// <summary>Bir kaydın anlık görüntüsü ve okuyucunun biçimindeki olgusu (<see cref="RecordFacts"/>: tutarlar çekirdekten,
    /// düşen = istekteki siparişlerden iptal edilmiş ya da kişiden çıkmış olanlar); değişiklikler yeni görüntü döner.</summary>
    private sealed record Req(ExpectationRecord Record, IReadOnlyDictionary<Guid, ExpectationOrder> Orders)
    {
        public RecordFacts Facts => new(
            Record,
            PaymentExpectationMath.Evaluate(Record, Orders, []),
            Record.Orders.Count(l => Orders.TryGetValue(l.OrderId, out var o) && (o.CancelledAt is not null || !o.InPerson)));

        /// <summary>İptal: damgalı, toplamaya girmez (<c>LabelRules.Contribution</c>).</summary>
        public Req Cancel(int i) =>
            Change(i, o => o with { CancelledAt = CancelAt, CancelSetAt = CancelAt, Contributes = false });

        public Req Reprice(int i, decimal price) => Change(i, o => o with { Price = price });

        /// <summary>İptal edilmeden kişiden çıkar (Ayır, birleştirme).</summary>
        public Req LeavePerson(int i) => Change(i, o => o with { InPerson = false });

        public Req WithRecord(Func<ExpectationRecord, ExpectationRecord> change) => this with { Record = change(Record) };

        /// <summary>S3a öncesi kira: istekteki fiyatlar boş.</summary>
        public Req WithoutPricesAtRequest() =>
            WithRecord(r => r with { Orders = r.Orders.Select(o => o with { PriceAtRequest = null }).ToList() });

        /// <summary>Kişinin istekten sonraki siparişi: istekte değil.</summary>
        public Req WithNewOrder(decimal price)
        {
            var order = NewOrder(price);
            return this with { Orders = new Dictionary<Guid, ExpectationOrder>(Orders) { [order.Id] = order } };
        }

        private Req Change(int i, Func<ExpectationOrder, ExpectationOrder> change)
        {
            var id = Record.Orders[i].OrderId;
            var orders = new Dictionary<Guid, ExpectationOrder>(Orders) { [id] = change(Orders[id]) };
            return this with { Orders = orders };
        }
    }
}
