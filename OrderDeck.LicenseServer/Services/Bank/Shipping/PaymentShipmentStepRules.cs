using System.Linq.Expressions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Kargo adımının saf kuralları (banka havalesi spec'i 2026-10-10 §4.6.1-3, §4.6.2, §4.6.3; S3d planı Görev 2, Karar 5, 6, 13,
/// 28): doğum nedeni, alıcı-öder ve eşik soruları, seçimli nedenler ve geçerli kararlar, bekleyen adım, kayıtsız adımın "karar
/// duruyor" yedeği, en acil adım ve kararın teli. Veritabanı ve saat okumaz, yazmaz: girdiyi çağıran okur (okuyucunun kayıt
/// olguları <see cref="PersonExpectations.Facts"/>, lisansın bugünkü kargo ayarı, kişinin alıcı-öder bayrağı, havuz). "Evet"in
/// doğumu, koşucu, <c>Shortage</c>'ın izlenmesi, liste, sayaç ve geri alma yanıtı aynı kuralı buradan okur: ayrı yazılan kural
/// ayrışırdı.
///
/// <para><b>Doğum nedeni (Karar 5; §4.6.1-2/3).</b> Girdi seçilen kayıtların okuyucudaki olgularıdır (çekirdek doğrudan
/// çağrılmaz: "bütün siparişi iptal edilen kayıt kapanır" kuralı okuyucunun tutar hesabındadır) ve seçimin güncel borcu (birimlerin
/// kalanlarıyla: aynı kapsamın <c>Delivered</c> ve ondan yeni <c>Unconfirmed</c> satırı bir kez sayılır). Birden çok neden varsa
/// tek neden yazılır, sıra: (1) seçim boş ya da bir kayıt kira + <c>session:</c> + etkin <c>Delivered</c>/<c>Unconfirmed</c>
/// değil ⇒ <c>OrderSetUnknown</c>; (2) bir kayıtta ne H1 ne H2, ya da H1'siz (kurala uyarak küçülmüş) kayıt varken ödeme borçtan
/// büyük ⇒ <c>OrdersChanged</c> (kendiliğinden bağ iade sinyalini yutardı, §16-4); (3) ödeme borçtan küçük ⇒ <c>Shortage</c> (küme
/// istekten bilinir, hepsi kargoya girer, §16-5); (4) alıcı-öder sorusu ⇒ <c>RecipientPays</c>; (5) neden yok: adım
/// kendiliğinden bağlanır. Kural <see cref="PaymentExpectationMath.OrderSetReliable"/>'ın son satırına bağlanmaz: S3a Karar 9'un
/// cevabı (2, ödeme ≤ borç; §2.6 "eşit" der) yalnız olay değerini değiştirir. Cevap 2'de <c>OrderSetReliable</c> ⇔ neden
/// seçimsiz ya da yok (testle sabit; sahip 1 derse yalnız o test döner). Boş <c>PriceAtRequest</c>'li kayıt H1 de H2 de değildir:
/// <c>OrdersChanged</c>.</para>
///
/// <para><b>Alıcı öder (Karar 6; §4.6.1-3).</b> Kişi bayrağı (kişinin herhangi bir asıl kaydında alıcı ödemeli; satırdan
/// okunsaydı bayrağı IG satırında olan kişinin TT adımı sorulmadan bağlanırdı) ∧ bugünkü çekmecenin koşulu
/// (<c>PaymentMatcherService.Match</c>): lisansın bugünkü kargo ayarı açık, seçimin birimlerinin <c>ProductTotal</c> toplamı eşiğin
/// altında ve aralarında kargo istememiş birim var. Birim Karar 5'inkidir (kapsamın seçilen en yeni kaydı). Kargo istememiş =
/// temsilcinin etkin tutarında ücret yok (<see cref="RecordAmounts.Fee"/> 0: istekte ücret istenmemiş ve küçülmeyle doğmamış).
/// Tasarımdan ayrılır (§4.6.1-3'ün ölçütü yalnız <c>TBB = PT</c>): küçülmeyle doğup ödenen ücret "istenip ödenmiş" sayılır, yoksa
/// "Alıcı öder" ücreti iki kez alırdı (3×400 ücretsiz, bir iptal, 880 ödendi, kişi sonradan alıcı ödemeli ⇒ sorulmaz). Bugünkü
/// ayar okunur, çünkü soru masaüstünün bugünkü sorusudur; etkin tutarın ücreti istekteki ayardan kalır (§4.6.1-2).</para>
///
/// <para><b>Bekleyen adım (§4.6.3).</b> <c>NeedsDecision</c> ya da <c>BoundNeedsDecision</c>; ya da <c>Waiting</c> veya
/// <c>Reverting</c> iken neden <c>ModeOff</c> ya da <c>RetryExhausted</c>. <c>SessionLive</c> bekleyen sayılmaz: devirde
/// kendiliğinden biter, bir günü geçerse yöneticiye yazılır (§14). Kart, menü sayısı, <c>shippingPending</c> ve
/// <c>shipping-steps?state=pending</c> tek ifadeyi (<see cref="Pending"/>) okur; bellekteki sınama (<see cref="IsPending"/>) aynı
/// ifadeden derlenir.</para>
///
/// <para><b>Kayıtsız adımın yedeği (Karar 13).</b> Adımın olaylarının hiçbirinde kargo kararının etkisi kayıtlı değilse (S3b'nin
/// tohumlanmış adımı, saklaması dolmuş olay) geri alma yanıtının "kargo kararı duruyor"u önceki hâlden tahmin edilir:
/// <c>Bound</c> ya da <c>BoundNeedsDecision</c> ∧ karar <c>hold</c>, <c>recipient-pays</c> ya da <c>ship-now</c> ⇒ duruyor
/// (koşucu kayıtsız dosyaya dokunmaz, karar durur; <c>ship-now</c> kayıtlı yolda da <c>Shipped</c> sonucuyla duruyordur). Saklı
/// karar (bağlanmamış adımın kararı) sayılmaz: dosyaya uygulanmadı, geri almada düşer; <c>normal</c> durum değiştirmez.</para>
/// </summary>
public static class PaymentShipmentStepRules
{
    /// <summary>
    /// Bekleyen adımın sorgu ifadesi (§4.6.3; sınıf özeti, "Bekleyen adım"): sayaç ve liste EF sorgusunda bununla süzer.
    /// </summary>
    public static Expression<Func<PaymentShipmentStep, bool>> Pending { get; } = s =>
        s.State == PaymentShipmentStepState.NeedsDecision
        || s.State == PaymentShipmentStepState.BoundNeedsDecision
        || ((s.State == PaymentShipmentStepState.Waiting || s.State == PaymentShipmentStepState.Reverting)
            && (s.Reason == PaymentShipmentStepReason.ModeOff || s.Reason == PaymentShipmentStepReason.RetryExhausted));

    /// <summary><see cref="Pending"/>'in derlenmişi: bellekteki sınama sorgununkiyle aynı ifadedir.</summary>
    private static readonly Func<PaymentShipmentStep, bool> PendingCompiled = Pending.Compile();

    /// <summary><c>Threshold</c>'un kararları: eşik çekmecesinin iki düğmesi (§4.6.2 "Geçerlilik").</summary>
    private static readonly PaymentShipmentStepDecision[] ThresholdDecisions =
        [PaymentShipmentStepDecision.ShipNow, PaymentShipmentStepDecision.Hold];

    /// <summary>Boş seçimin tek kararı: <c>normal</c> adımı <c>Bound</c> yapar (Karar 13; <c>Closed</c> geri almanın sonudur),
    /// bağlanacak bir şey yok.</summary>
    private static readonly PaymentShipmentStepDecision[] EmptySelectionDecisions = [PaymentShipmentStepDecision.Normal];

    /// <summary>Öbür nedenlerin kararları: kargo kartının üç düğmesi.</summary>
    private static readonly PaymentShipmentStepDecision[] CardDecisions =
        [PaymentShipmentStepDecision.Normal, PaymentShipmentStepDecision.Hold, PaymentShipmentStepDecision.RecipientPays];

    /// <summary><c>normal</c> kararının teli; öbür üçü komut hattının <c>shipment-decision</c> teliyle aynıdır
    /// (<see cref="ShipmentDecisionCommandHandler"/>).</summary>
    private const string NormalWire = "normal";

    /// <summary>
    /// Adımın doğum nedeni (Karar 5; sınıf özeti, "Doğum nedeni"): sıra <c>OrderSetUnknown</c>, <c>OrdersChanged</c>,
    /// <c>Shortage</c>, <c>RecipientPays</c>; neden yoksa boş (adım kendiliğinden bağlanır).
    /// </summary>
    /// <param name="selection">Seçilen kayıtların olguları (<see cref="PersonExpectations.Facts"/>); boş: istek seçilmedi.</param>
    /// <param name="payment">Havalenin (ödemenin) tutarı.</param>
    /// <param name="currentDebt">Seçimin güncel borcu (<see cref="PaymentExpectationMath.CurrentDebt"/>, birimlerin kalanlarıyla).</param>
    /// <param name="recipientPaysQuestion">Alıcı-öder sorusu (<see cref="RecipientPaysQuestion"/>).</param>
    public static PaymentShipmentStepReason? BirthReason(
        IReadOnlyList<RecordFacts> selection, decimal payment, decimal currentDebt, bool recipientPaysQuestion)
    {
        if (selection.Count == 0 || selection.Any(f => !KnownSet(f.Record))) return PaymentShipmentStepReason.OrderSetUnknown;
        if (selection.Any(f => f.Amounts is { H1: false, H2: false })
            || (selection.Any(f => !f.Amounts.H1) && payment > currentDebt))
            return PaymentShipmentStepReason.OrdersChanged;
        if (payment < currentDebt) return PaymentShipmentStepReason.Shortage;
        return recipientPaysQuestion ? PaymentShipmentStepReason.RecipientPays : null;
    }

    /// <summary>
    /// Alıcı-öder sorusu (Karar 6; sınıf özeti, "Alıcı öder"): kişi alıcı ödemeli, lisansın bugünkü ayarı açık, birimlerin
    /// <c>ProductTotal</c> toplamı eşiğin altında ve en az bir birimin etkin tutarında ücret yok.
    /// </summary>
    /// <param name="personRecipientPays">Kişinin herhangi bir asıl kaydında alıcı-öder bayrağı açık.</param>
    /// <param name="threshold">Lisansın bugünkü ücretsiz kargo eşiği.</param>
    /// <param name="fee">Lisansın bugünkü kargo ücreti.</param>
    /// <param name="units">Birim başına temsilcinin olgusu (kapsamın seçilen en yeni kaydı).</param>
    public static bool RecipientPaysQuestion(
        bool personRecipientPays, decimal? threshold, decimal? fee, IReadOnlyList<RecordFacts> units) =>
        personRecipientPays
        && ShippingRules.IsEnabled(threshold, fee)
        && !ShippingRules.ReachesThreshold(units.Sum(u => u.Record.ProductTotal ?? 0m), threshold!.Value)
        && units.Any(u => u.Amounts.Fee == 0m);

    /// <summary>
    /// Seçimli neden (§4.6.2 "Sipariş seçimi"): yalnız <c>NeedsDecision</c> adımda <c>OrderSetUnknown</c>, <c>OrdersChanged</c> ya
    /// da <c>NothingToBind</c>; <c>decide</c>'da <c>orderIds</c> zorunludur, operatörün seçtiği küme bağlanır. Onaydan sonraki iptalle
    /// doğan <c>BoundNeedsDecision(OrdersChanged)</c> seçimsizdir: karar yalnız dosyaya uygulanır.
    /// </summary>
    public static bool IsSelective(PaymentShipmentStepState state, PaymentShipmentStepReason? reason) =>
        state == PaymentShipmentStepState.NeedsDecision
        && reason is PaymentShipmentStepReason.OrderSetUnknown
            or PaymentShipmentStepReason.OrdersChanged
            or PaymentShipmentStepReason.NothingToBind;

    /// <summary>
    /// Adımın geçerli kararları (§4.6.2 "Geçerlilik"): <c>Threshold</c>'da yalnız <c>ship-now</c> ve <c>hold</c>, boş seçimde
    /// yalnız <c>normal</c>, öbür nedenlerde <c>normal</c>, <c>hold</c>, <c>recipient-pays</c>; başkası 400 <c>invalid-decision</c>.
    /// </summary>
    /// <param name="reason">Adımın nedeni.</param>
    /// <param name="emptySelection">Seçimli nedende operatörün seçimi boş (<c>orderIds</c> boş liste).</param>
    public static IReadOnlyList<PaymentShipmentStepDecision> AllowedDecisions(
        PaymentShipmentStepReason? reason, bool emptySelection) =>
        reason == PaymentShipmentStepReason.Threshold ? ThresholdDecisions
        : emptySelection ? EmptySelectionDecisions
        : CardDecisions;

    /// <summary>Adım bekleyen mi (§4.6.3; <see cref="Pending"/> ile aynı ifade).</summary>
    public static bool IsPending(PaymentShipmentStep step) => PendingCompiled(step);

    /// <summary>
    /// Kayıtsız adımın "kargo kararı duruyor" yedeği (Karar 13; sınıf özeti, "Kayıtsız adımın yedeği"): önceki hâl <c>Bound</c> ya
    /// da <c>BoundNeedsDecision</c> ve karar <c>hold</c>, <c>recipient-pays</c> ya da <c>ship-now</c>.
    /// </summary>
    /// <param name="prior">Adımın geri almadan önceki hâli.</param>
    /// <param name="decision">Adımın kararı (<see cref="PaymentShipmentStep.Decision"/>).</param>
    public static bool DecisionKept(PaymentShipmentStepState prior, PaymentShipmentStepDecision? decision) =>
        prior is PaymentShipmentStepState.Bound or PaymentShipmentStepState.BoundNeedsDecision
        && decision is PaymentShipmentStepDecision.Hold
            or PaymentShipmentStepDecision.RecipientPays
            or PaymentShipmentStepDecision.ShipNow;

    /// <summary>
    /// Bağlandıktan sonra eşik sorulur mu (§4.6.1-6; koşucunun (d)'si ve <c>Shortage</c>'ın kalkması, Karar 19): karar yok ya da
    /// <c>normal</c>, dosya açık, lisansın bugünkü ayarı açık ve müşteri satırının havuzu eşikte ya da üstünde. Havuz ve ayar kilitsiz
    /// okunur; kural yalnız soru doğurur.
    /// </summary>
    /// <param name="decision">Uygulanan (ya da saklı) karar; yoksa boş.</param>
    /// <param name="shipmentOpen">Adımın bağlı olduğu dosya açık (<c>Pending</c> ya da <c>Held</c>).</param>
    /// <param name="pool">Müşteri satırının havuzu (açık dosyalarının tutarı).</param>
    /// <param name="settings">Lisansın bugünkü kargo ayarı.</param>
    public static bool AsksThreshold(
        PaymentShipmentStepDecision? decision, bool shipmentOpen, decimal pool, LicenseShippingSettingsStore.Snapshot settings) =>
        decision is null or PaymentShipmentStepDecision.Normal
        && shipmentOpen
        && ShippingRules.IsEnabled(settings.FreeShippingThreshold, settings.Fee)
        && ShippingRules.ReachesThreshold(pool, settings.FreeShippingThreshold!.Value);

    /// <summary>
    /// Ödemenin en acil adımı (Karar 28): karar bekleyen &gt; <c>ModeOff</c>/<c>RetryExhausted</c> &gt; <c>SessionLive</c> &gt;
    /// <c>Waiting</c> &gt; <c>Reverting</c> &gt; <c>Bound</c> &gt; <c>Closed</c>. Eşitlikte hâl (karar bekleyen ikisi birlikteyse
    /// <c>NeedsDecision</c>, S3b'nin Onaylananlar sırası), sonra en eski, sonra Id. Adım yoksa boş.
    /// </summary>
    public static PaymentShipmentStep? MostUrgent(IEnumerable<PaymentShipmentStep> steps) =>
        steps.OrderBy(Urgency).ThenBy(s => s.State).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id).FirstOrDefault();

    /// <summary>Kararın teli, kebab (Karar 22; S3a'nın tel kuralı): <c>normal</c>, <c>hold</c>, <c>ship-now</c>,
    /// <c>recipient-pays</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Tanımsız karar değeri.</exception>
    public static string Wire(PaymentShipmentStepDecision d) => d switch
    {
        PaymentShipmentStepDecision.Normal => NormalWire,
        PaymentShipmentStepDecision.Hold => ShipmentDecisionCommandHandler.Hold,
        PaymentShipmentStepDecision.ShipNow => ShipmentDecisionCommandHandler.ShipNow,
        PaymentShipmentStepDecision.RecipientPays => ShipmentDecisionCommandHandler.RecipientPays,
        _ => throw new ArgumentOutOfRangeException(nameof(d), d, "Tanımsız kargo kararı."),
    };

    /// <summary>Kararın telini ayrıştırır (<see cref="Wire"/>'ın tersi): yalnız dört kebab dize, ordinal; enum adı, büyük harf,
    /// sayı ve boşluk kabul edilmez.</summary>
    public static bool TryParseDecision(string? wire, out PaymentShipmentStepDecision d)
    {
        foreach (var candidate in Enum.GetValues<PaymentShipmentStepDecision>())
        {
            if (!string.Equals(Wire(candidate), wire, StringComparison.Ordinal)) continue;
            d = candidate;
            return true;
        }

        d = default;
        return false;
    }

    /// <summary>Kaydın kümesi istekten bilinir (Karar 5'in (1)'i; <see cref="PaymentExpectationMath.OrderSetReliable"/>'ın ilk
    /// koşulu): kira, <c>session:</c> kapsamlı, etkin hâli <c>Delivered</c> ya da <c>Unconfirmed</c>.</summary>
    private static bool KnownSet(ExpectationRecord record) =>
        record.Kind == PaymentRequestKind.Lease
        && record.ScopeKey.StartsWith(PaymentRequestRules.SessionScopePrefix, StringComparison.Ordinal)
        && record.State is PaymentRequestState.Delivered or PaymentRequestState.Unconfirmed;

    /// <summary><see cref="MostUrgent"/>'in sırası: küçük değer daha acil; bilinmeyen hâl en sonda.</summary>
    private static int Urgency(PaymentShipmentStep step) => step.State switch
    {
        PaymentShipmentStepState.NeedsDecision or PaymentShipmentStepState.BoundNeedsDecision => 0,
        PaymentShipmentStepState.Waiting or PaymentShipmentStepState.Reverting
            when step.Reason is PaymentShipmentStepReason.ModeOff or PaymentShipmentStepReason.RetryExhausted => 1,
        PaymentShipmentStepState.Waiting when step.Reason == PaymentShipmentStepReason.SessionLive => 2,
        PaymentShipmentStepState.Waiting => 3,
        PaymentShipmentStepState.Reverting => 4,
        PaymentShipmentStepState.Bound => 5,
        PaymentShipmentStepState.Closed => 6,
        _ => int.MaxValue,
    };
}
