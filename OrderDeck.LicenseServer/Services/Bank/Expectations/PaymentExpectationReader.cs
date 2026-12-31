using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank.Expectations;

/// <summary>
/// Kişinin bir isteği: "Evet" alt sayfasının satırı (banka havalesi spec'i 2026-10-10 §4.2).
/// </summary>
/// <param name="RecordId">İstek kaydı; tahsislerin <c>ExpectationId</c>'si.</param>
/// <param name="Version">Kaydın jetonu: "Evet" seçilen kayıtları sürümüyle taşır, değiştiyse 409 <c>stale</c> (§4.2).</param>
/// <param name="ScopeKey">Kaydın kapsamı, yazıldığı gibi.</param>
/// <param name="State">Etkin hâl (<see cref="PaymentRequestRules.EffectiveState"/>): <c>Delivered</c> ya da
/// <c>Unconfirmed</c>.</param>
/// <param name="Requested">"Son istenen" (§4.2): <c>NetAmount ?? TotalBeforeBalance</c>.</param>
/// <param name="Effective">Etkin tutar, ekranın güncel toplamı (§2.1, §4.6.1-2; <see cref="PaymentExpectationMath.Evaluate"/>).</param>
/// <param name="Remaining">Kalan (§2.1): etkin tutar eksi kişi×kapsamın (vazgeçilmiş kayıtlarınkiler dahil; Birleştir/Ayır
/// kapsamında yalnız kaydın) geri alınmamış tahsisleri; ödemesiz kapanış en çok 0'a indirir.</param>
/// <param name="RequestedAt">İstek anı (<c>StartedAt</c>): "en yeni", "en eski" ve süre buna göredir.</param>
/// <param name="FinishedAt">Etkin kapanış anı: süresi dolmuş kirada kiranın dolduğu an.</param>
/// <param name="Unreliable">Güvenilmez (§2.1'in kolları): otomatik onay, fazla hesabı ve "Eksik" dışı, soru sorulur.</param>
/// <param name="Expired">Süresi geçti: şimdi ≥ istek anı + <c>Bank:ExpectationTtlDays</c> (Karar 8a).</param>
/// <param name="PaidLooking">"Ödenmiş görünüyor": tahsissiz ve siparişleri bağlı istek; kalanı 0 ya da altında ama bağsız
/// siparişi olan istek; ya da yayınının başlangıcından bu yana kişiye tahsissiz bir ödeme onaylanmış istek (§5-6(c)).</param>
/// <param name="OverpaidLooking">"X ₺ fazla ödenmiş görünüyor": kalan 0'ın altında.</param>
/// <param name="Selected">Varsayılan seçimde (§4.2): kayıt <see cref="PersonExpectations.Chosen"/>'da.</param>
public sealed record ExpectationRow(
    Guid RecordId,
    int Version,
    string ScopeKey,
    PaymentRequestState State,
    decimal? Requested,
    decimal? Effective,
    decimal? Remaining,
    DateTimeOffset RequestedAt,
    DateTimeOffset? FinishedAt,
    bool Unreliable,
    bool Expired,
    bool PaidLooking,
    bool OverpaidLooking,
    bool Selected);

/// <summary>§5-5'in tutar kuralının sonucu, uygun beklentilerin kalanları üzerinden (S3a planı Karar 7, Görev 7).</summary>
public enum AmountRuleOutcome
{
    /// <summary>Uygun beklenti yok ya da istenen bilinmiyor.</summary>
    NoExpectation,

    /// <summary>Havaleye eşit tam olarak bir uygun beklenti.</summary>
    SingleEqual,

    /// <summary>Tek eşit yok, bütün uygun beklentilerin toplamı havaleye eşit.</summary>
    AllSumEqual,

    /// <summary>Tek uygun beklenti var, havaleye eşit değil.</summary>
    Mismatch,

    /// <summary>İki ya da daha çok uygun beklenti; ne tek eşit ne toplam eşit.</summary>
    Ambiguous,
}

/// <summary>
/// Tutar kuralının seçtiği bir beklenti (§5-5; <see cref="PersonExpectations.RulePick"/>): ilk değerlendirme olayı kuralın
/// seçeceği beklentileri kaydeder (§2.6, §11.4).
/// </summary>
/// <param name="RecordId">İstek kaydı; tahsislerin <c>ExpectationId</c>'si.</param>
/// <param name="Version">Kaydın jetonu (<see cref="PaymentRequestRecord.Version"/>).</param>
/// <param name="Remaining">Kuralın kullandığı kalan: uygun beklentinin kalanı her zaman dolu ve 0'dan büyüktür.</param>
public sealed record PickedExpectation(Guid RecordId, int Version, decimal Remaining);

/// <summary>
/// Kaydın okunduğu andaki jetonu (<see cref="PaymentRequestRecord.Version"/>; <see cref="PersonExpectations.Tokens"/>): tahsis
/// yazımı jetonu bu sürümden artırır, okumadan sonra yazılmış kayıt kaydı düşürür (S3b planı Karar 8; spec §5.3).
/// </summary>
/// <param name="Id">Kayıt.</param>
/// <param name="Version">Okunan sürüm.</param>
public sealed record RecordToken(Guid Id, int Version);

/// <summary>
/// Okunan bir kaydın tahsis görüntüsü (<see cref="PersonExpectations.Allocation"/>; S3b planı Karar 8-9): "Evet"in ve dekont
/// onayının tahsis birimi (<see cref="AllocationUnit"/>) bu satırlardan kurulur, ayrı hesap kurulmaz.
/// </summary>
/// <param name="RecordId">Kayıt; birimin temsilcisi olursa tahsisin <c>ExpectationId</c>'si.</param>
/// <param name="UnitKey">Birim: kişi×kapsamda yayının Guid'iyle normalleştirilmiş kapsam (en yeni <c>Delivered</c> ile ondan yeni
/// <c>Unconfirmed</c> aynı birimdedir), Birleştir/Ayır kapsamında (§2.1) kayda özgü anahtar. Jetonlar
/// (<see cref="PersonExpectations.Tokens"/>) bununla eşlenir.</param>
/// <param name="RequestedAt">İstek anı.</param>
/// <param name="Session">Kapsam <c>session:</c>: yalnız o tahsis alır (§4.2 "<c>cumulative</c> ve <c>legacy</c> seçimi tahsis
/// üretmez").</param>
/// <param name="Effective">Etkin tutar (<see cref="ExpectationRow.Effective"/>).</param>
/// <param name="NetAmount">İstenen net tutar: küçülme payının tavanı.</param>
/// <param name="Paid">Birimin geri alınmamış, parası gelmiş tahsisleri (<c>Payment</c> + <c>OffBank</c>): kişi×kapsamda kapsamın
/// (vazgeçilmiş kayıtlarınkiler dahil), Birleştir/Ayır kapsamında kaydın.</param>
/// <param name="Remaining">Birimin kalanı (<see cref="ExpectationRow.Remaining"/>); etkin tutar bilinmiyorsa boş.</param>
/// <param name="Eligible">Uygun beklenti (§4.2): açık, süresi geçmemiş, güvenilir ve <c>session:</c> kapsamlı.</param>
/// <param name="OnlySetChanged">Yalnız kümesi değiştiği için güvenilmez (sınıf özeti, "Güvenilmezlik", 7. kol).</param>
/// <param name="Expired">Süresi geçti.</param>
/// <param name="Listed">"Evet" listesinde (<see cref="PersonExpectations.Rows"/>): liste kuralını geçer ve listenin sınırı
/// içindedir. "Evet" yalnız listedeki kaydı seçer; dekont onayının adayı listeye bakmaz (Karar 9).</param>
public sealed record AllocationRow(
    Guid RecordId,
    string UnitKey,
    DateTimeOffset RequestedAt,
    bool Session,
    decimal? Effective,
    decimal? NetAmount,
    decimal Paid,
    decimal? Remaining,
    bool Eligible,
    bool OnlySetChanged,
    bool Expired,
    bool Listed);

/// <summary>
/// Kapanmış isteğin geri alınabilir tahsisi, salt okunur (<see cref="PersonExpectations.Closed"/>; spec §4.2, §6 <c>requests</c>
/// ve <c>allocations/{id}/reverse</c>; S3b planı Karar 17).
/// </summary>
/// <param name="AllocationId">Tahsis; tek tahsisin geri alınması bununla çağrılır.</param>
/// <param name="RecordId">Tahsisin yazıldığı kayıt (<c>ExpectationId</c>): kapanmış kaydın biriminde, kapsamın vazgeçilmiş ya da
/// listelenmeyen bir kaydı olabilir.</param>
/// <param name="Kind">Tür: S3b'de <c>Payment</c>; ödemesiz türler S5'te.</param>
/// <param name="Amount">Tutar.</param>
/// <param name="ScopeKey">Tahsisin yazıldığı isteğin kendi kapsamı.</param>
/// <param name="RequestedAt">Aynı isteğin başlangıç anı.</param>
public sealed record ReversibleAllocation(Guid AllocationId, Guid RecordId, PaymentAllocationKind Kind, decimal Amount,
    string ScopeKey, DateTimeOffset RequestedAt);

/// <summary>
/// Okunan bir kaydın olgusu (<see cref="PersonExpectations.Facts"/>; S3d planı Görev 2, Karar 5-6): kargo adımının doğum nedeni
/// (<c>PaymentShipmentStepRules.BirthReason</c>, alıcı-öder sorusu) ve "Evet"in küçülme izi bundan kurulur. Tutarlar okuyucunundur,
/// çekirdek doğrudan çağrılmaz: "bütün siparişi iptal edilen kayıt kapanır" kuralı okuyucunun tutar hesabındadır (sınıf özeti,
/// "Liste").
/// </summary>
/// <param name="Record">Kaydın değerlendirmedeki anlık görüntüsü, etkin hâliyle.</param>
/// <param name="Amounts">Kaydın tutarları: etkin tutar, ücret, H1/H2 ve güncel net (satırın <see cref="ExpectationRow.Effective"/>'i
/// buradandır).</param>
/// <param name="DroppedOrders">İstekteki siparişlerden (<c>RecordOrders</c>) iptal edilmiş ya da kişiden çıkmış olanların sayısı;
/// sunucuda bulunmayan sipariş sayılmaz.</param>
public sealed record RecordFacts(ExpectationRecord Record, RecordAmounts Amounts, int DroppedOrders);

/// <summary>
/// Okumanın bindirmesi (<see cref="PaymentExpectationReader.ReadAsync"/>; S3d kontrolcü kararı 4 ve 6, Karar 19'a ek): bir ya da
/// birkaç adımın satırları. Okuma bu adımların veritabanındaki satırları yerine bunları kullanır, aynı süzgeçle (okunan siparişler);
/// öbür adımların satırları veritabanındandır. Kaydedilmemiş değişiklik yoksa tek adımlı bindirmenin sonucu bindirmesiz okumayla
/// aynıdır. Koşucunun saklı karar uygulaması kalanı denemenin ilk kaydından önce okutur (Karar 17 a); bindirmesiz okuma o denemenin
/// bellekte kurduğu bağları ve onay fiyatlarını görmez, etkin tutarı kaydın yazacağından farklı (çoğunlukla yüksek) okurdu (Karar 8e).
/// Öngörülü okuma (kontrolcü kararı 6; <c>ShortageTracker</c>, "Kardeş adımlar") aynı ödemenin bekleyen bağı olan kardeş adımlarını
/// da bindirir: bekleyen satır yer tutucu bağla bağlı ve canlı verilir, onay fiyatı etkin tutara girer. Yeniden sormanın B okuması
/// (kontrolcü kararı 11; <c>ShortageTracker</c>, "Yeniden sorma") başka bir ödemenin, bu kayıtta geri alınacak adımlarını bindirir:
/// satırları bugünkü değerleriyle, canlı değil (<see cref="ExpectationStepOrder.StepLive"/> yanlış); ücret tavanının sayılan_min okuması
/// devir bekleyen siparişe adımsız, yer tutucu bağlı ve canlı bir satır ekler (Karar 14 adayının en küçük onay fiyatıyla).
/// </summary>
/// <param name="StepIds">Bindirilen adımlar: veritabanındaki satırları okumaya girmez (tek <c>Contains</c> süzgeci, SQL'de).</param>
/// <param name="Rows">Bu adımların bütün satırları (ve varsa ücret tavanının adımsız yer tutucu satırları);
/// <see cref="ExpectationStepOrder.StepLive"/> adımın bugünkü hâlinden, B okumasında geri alınacak adımda yanlış. Adımlar okunan lisansın
/// olmalı (çağıran sağlar).</param>
public sealed record ExpectationStepOverlay(IReadOnlyCollection<Guid> StepIds, IReadOnlyList<ExpectationStepOrder> Rows)
{
    /// <summary>Tek adımın bindirmesi (kontrolcü kararı 4): adımın bellekteki bütün satırları, bugünkü hâlleriyle.</summary>
    /// <param name="stepId">Adım.</param>
    /// <param name="rows">Adımın bütün satırları.</param>
    public ExpectationStepOverlay(Guid stepId, IReadOnlyList<ExpectationStepOrder> rows) : this([stepId], rows)
    {
    }
}

/// <summary>
/// Bir kişinin beklentileri (<see cref="PaymentExpectationReader.ReadAsync"/>).
/// </summary>
/// <param name="Person">Kişi: kişi anahtarı ve asıl kayıtları.</param>
/// <param name="Rows">"Evet" listesinin satırları (en çok <see cref="PaymentExpectationReader.MaxScopes"/> kapsam), istek anı
/// (eşitlikte kayıt Id'si) sırasıyla. Kişinin bayrakları listede olmayan, süresi geçmemiş kapsamları da sayar.</param>
/// <param name="LiveLease">Kişide canlı kira var (<c>Sending</c>, <c>LeaseUntil</c> ileride): <c>begin</c> net tutarı
/// yazmadı, sunucudaki tutar önceki kaydınkidir (§2.1).</param>
/// <param name="AnyOpenUnreliable">Kişide açık ve süresi geçmemiş güvenilmez kayıt var (§5-5).</param>
/// <param name="RequestedAgainAfterPayment">Ödemeden sonra daha büyük tutarla yinelenmiş açık istek var (§5-5, Karar
/// 8i).</param>
/// <param name="UnallocatedSinceStream">Kişinin açık ve süresi geçmemiş beklentilerinden birinin yayınının başlangıcından bu
/// yana kişiye tahsissiz bir ödeme onaylanmış (§5-6(c)).</param>
/// <param name="Amount">§5-5'in tutar kuralı, uygun beklentilerin (listenin sınırı dışındakiler dahil) kalanları üzerinden
/// (<see cref="PaymentExpectationReader"/> sınıf özeti, "Tutar kuralı ve varsayılan seçim").</param>
/// <param name="SingleRemaining">Tek uygun beklentinin kalanı, havaleye eşit değilse
/// (<see cref="AmountRuleOutcome.Mismatch"/>; <c>AmountMismatch</c> metninin X'i); öbür sonuçlarda boş.</param>
/// <param name="Chosen">Varsayılan seçimin kayıtları (§4.2), istek anı (eşitlikte Id) sırasıyla: <c>Selected</c> satırlar.
/// Yalnız listenin satırlarıdır; tutar kuralının seçtiği kayıt listede değilse ya da işaretliyse burada yoktur. Kuralın kendi
/// seçimi <see cref="PersonExpectations.RulePick"/>'tedir.</param>
/// <param name="CurrentDebt">Seçimin güncel borcu (<see cref="PaymentExpectationMath.CurrentDebt"/>); boş seçimde 0.</param>
/// <param name="OrderSetReliable">Seçimin sipariş kümesi kargoya kart açılmadan, kendiliğinden bağlanabilir mi
/// (<see cref="PaymentExpectationMath.OrderSetReliable"/>; boş seçimde <c>false</c>, Karar 9).</param>
/// <param name="RulePick">§5-5'in tutar kuralının kendi seçimi, ölçüm için (§2.6, §11.4: ilk değerlendirme olayı kuralın
/// seçeceği beklentileri kaydeder): <see cref="AmountRuleOutcome.SingleEqual"/>'da havaleye eşit tek uygun beklenti,
/// <see cref="AmountRuleOutcome.AllSumEqual"/>'da bütün uygun beklentiler (listenin sınırı dışındakiler dahil); öbür
/// sonuçlarda ve okunacak kapsam yokken boş. İstek anı (eşitlikte kayıt Id'si) sırasıyla, <c>Chosen</c> ile aynı kural.
/// Listenin sınırı ve işaret süzmez: <c>Chosen</c>'dan farkı budur.</param>
/// <param name="Allocation">Tahsis görüntüsü (sınıf özeti, "Tahsis görüntüsü"): okunan her kayıt, listede olmayanlar dahil, istek
/// anı (eşitlikte kayıt Id'si) sırasıyla. "Evet"in ve dekont onayının birimleri buradan kurulur
/// (<see cref="PaymentAllocationWriter.ConfirmUnits"/>, <see cref="PaymentAllocationWriter.ReceiptUnits"/>).</param>
/// <param name="Tokens">Birim (<see cref="AllocationRow.UnitKey"/>) → kapsamın vazgeçilmemiş bütün kayıtları, okunan sürümle,
/// istek anı sırasıyla: yazıcının kayıt jetonu (<see cref="PaymentAllocationWriter.WriteAsync"/>; §5.3).</param>
/// <param name="Closed">Kapanmış isteklerin geri alınabilir tahsisleri (§6 <c>requests</c>'in salt okunur satırı), yazılış anı
/// (eşitlikte tahsis Id'si) sırasıyla.</param>
/// <param name="Facts">Kayıt → olgusu (<see cref="RecordFacts"/>): okunan her kayıt, listede olmayanlar dahil
/// (<see cref="Allocation"/>'ın kayıtları), okuyucunun tutarları ve istekten düşen sipariş sayısıyla. Kargo adımının doğum
/// nedeninin girdisidir (S3d planı Karar 5-6).</param>
public sealed record PersonExpectations(
    PersonRef Person,
    IReadOnlyList<ExpectationRow> Rows,
    bool LiveLease,
    bool AnyOpenUnreliable,
    bool RequestedAgainAfterPayment,
    bool UnallocatedSinceStream,
    AmountRuleOutcome Amount,
    decimal? SingleRemaining,
    IReadOnlyList<Guid> Chosen,
    decimal CurrentDebt,
    bool OrderSetReliable,
    IReadOnlyList<PickedExpectation> RulePick,
    IReadOnlyList<AllocationRow> Allocation,
    IReadOnlyDictionary<string, IReadOnlyList<RecordToken>> Tokens,
    IReadOnlyList<ReversibleAllocation> Closed,
    IReadOnlyDictionary<Guid, RecordFacts> Facts)
{
    /// <summary>
    /// Kişinin açık isteklerinin kayıtları (yazım hatası düzeltme spec'i 2026-12-22 §6, §8; açık istek tanımı budur): okumanın açık
    /// ve süresi geçmemiş değerlendirmeleri (<see cref="AnyOpenUnreliable"/>'ın kümesi: kalanı 0'ın üstünde ya da bilinmiyor,
    /// siparişleri kargoya bağlanmamış), istek anı (eşitlikte kayıt Id'si) sırasıyla, ardından canlı kiraların kayıtları
    /// (<see cref="LiveLease"/>). Canlı kira değerlendirilmez (etkin hâli <c>Sending</c>), iki küme ayrıktır. Okunacak kapsamı
    /// olmayan kişide yalnız canlı kiralar.
    /// </summary>
    public IReadOnlyList<Guid> OpenRecordIds { get; init; } = [];
}

/// <summary>
/// Kişinin istek kayıtlarından beklentiler, kalanlar, "Evet" listesi ve havaleye göre varsayılan seçim (banka havalesi spec'i
/// 2026-10-10 §2.1, §4.2, §5-5; S3a planı Görev 6-7, Karar 7-9). Beklenti ödeme isteği kaydından türetilir, ayrı tablo yoktur;
/// tutarları saf çekirdek hesaplar (<see cref="PaymentExpectationMath"/>), bu sınıf veritabanını okuyup anlık görüntüyü kurar.
/// Salt okunur: izlemesiz okur, yazmaz, kilit almaz; çağıranın bağlamına izlenen satır bırakmaz.
/// <para><b>Tahsisi <see cref="PaymentAllocationWriter"/>, kargo adımını <c>PaymentShipmentSteps</c> yazar; adımın doğum nedeninin
/// girdisi bu okumanın kayıt olgularıdır (<see cref="PersonExpectations.Facts"/>, S3d planı Karar 5).</b> Olgu satırla aynı
/// değerlendirmedendir: tutarlar bu sınıfın tutar hesabından (çekirdek ve "bütün siparişi iptal edilen kayıt kapanır" kuralı), ayrı
/// hesap kurulmaz. Tahsis yazan yollar sorular açık lisansta yazar; hiçbir lisansta sorular açık değil, prod'da uyurlar: tahsis ve
/// kargo adımı yoktur, kalan etkin tutardır, bağlar "Elle gir"indir; tahsisli ve adımlı kollar testlerde tohumlanır.</para>
///
/// <para><b>Okuma (§2.1).</b> Kişi = asıl kaydın grubu (<see cref="PersonMembership.GroupMembersAsync"/>; grupsuzsa kayıt).
/// Kayıtlar <c>PersonKey</c> ile değil üye kesişimiyle bulunur: üyelerin "N" hex'i kopyalarıyla
/// (<see cref="PaymentPersonResolver.WithCopiesAsync"/>; birleştirme kayıtları yeniden anahtarlamaz), kapsam süzgeçsiz; SQL
/// harf duyarsız getirir, eşitlik bellekte ordinal. Vazgeçilmiş (<c>Abandoned</c>) kayıt beklenti değildir: listelenmez,
/// "en yeni"ye ve kolların kayıt sınamalarına girmez. Geri alınmamış tahsisi varsa yine okunur, tahsisi kişi×kapsamın
/// tahsisidir (§2.2): <c>finish</c> süresi dolmuş kirayı ve <c>Unconfirmed</c>'ı tahsisine bakmadan <c>abandoned</c> yazar,
/// "Evet"in seçtiği hatırlatmanın tahsisi düşseydi ödenmiş borç yeniden açılırdı. Hâl etkin hâldir: süresi dolmuş
/// <c>Sending</c> <c>Unconfirmed</c>'dır, canlı kira listelenmez (<see cref="PersonExpectations.LiveLease"/>).
/// Kapsamlar <c>session:</c> kapsamında yayının Guid'iyle gruplanır (aynı yayının harfle ayrılan iki yazımı tek kapsamdır),
/// öbürleri yazıldığı gibi; "en yeni" istek anına, eşitlikte Id'ye göredir (<c>FinishedAt</c>'e göre değil: geç
/// <c>finish</c> dünkü isteği bugünkünün önüne geçirirdi). Siparişte üyelik <c>begin</c>'in kuralıdır
/// (<see cref="PaymentRequestRules.IsMemberCustomer"/>; müşteri <see cref="CustomerIdResolver.CanonicalHexOfAsync"/> ile asıl
/// kayda çözülür), katkı kişiden bağımsızdır (<see cref="PaymentRequestRules.Contributes"/>, Karar 8d). Kargo ücreti kaydın
/// istekteki sütunlarındandır; lisansın bugünkü kargo ayarı ve kişinin alıcı-öder bayrağı okunmaz.</para>
///
/// <para><b>Liste (§4.2).</b> Kapsam başına en yeni <c>Delivered</c> (beklenti) ve ondan yeni (yoksa en yeni)
/// <c>Unconfirmed</c>; ikisi ayrı satırdır, ikisi de güvenilmezdir (Karar 8h). Birleştir/Ayır kapsamında (en yeni
/// <c>Delivered</c>'ın kümesinde olmayan ve hâlâ toplama giren siparişi bulunan daha eski <c>Delivered</c> kayıt) bütün kayıtlar
/// ayrı satırdır, kalan kayıt düzeyindedir; yoksa kalan kişi×kapsamın bütün tahsislerinden (vazgeçilmiş kayıtlarınkiler
/// dahil) düşülür (hatırlatma ödenmiş borcu yeniden açmaz, vazgeçilse de). Kalanı 0 ya da altında olan kayıt listelenmez;
/// süresi geçmemişse bağsız siparişi varsa "ödenmiş görünüyor", kalanı eksiyse "fazla ödenmiş görünüyor" işaretiyle
/// listelenir. Geri alınmamış tahsisi olmayan ve toplama giren siparişlerinin hepsi bağlı istek açık sayılmaz, "ödenmiş
/// görünüyor" işaretlidir; siparişi olmayan ya da sunucuda bulunmayan kayıt bağla kapanmaz (Karar 8b: "hepsi bağlı" boş
/// kümede doğru çıkardı). Bütün siparişleri iptal edilen kayıt (en az bir sipariş varken ve hepsi sunucuda bulunurken)
/// kapanır: siparişleri ve ücreti 0 sayılır, tutarı hesaplanamayan kayıtta da (boş <c>PriceAtRequest</c>, siparişli kirasız
/// kayıt; etkin tutar 0); ödenmişse kalanı eksidir. Geri alınmış onayın adımının kurduğu ve hâlâ duran bağ bağlı sayılmaz,
/// "Elle gir"in sonradan kurduğu bağ sayılır. En çok <see cref="MaxScopes"/> kapsam listelenir: en yeni isteğinin anına göre
/// (Karar 8j). Sınır yalnız listenindir: kişinin bayrakları (§5-5, §5-6(c)) süresi geçmemiş her kapsamdan sayılır, sık
/// yayında süre 20'den çok kapsamı kapsar.</para>
///
/// <para><b>Güvenilmezlik (§2.1, Karar 8).</b> Kolların hepsi her satırda hesaplanır; kişide yalnız açık ve süresi geçmemiş
/// kayıtta sayılır (<see cref="PersonExpectations.AnyOpenUnreliable"/>): (1) kapsam <c>cumulative</c> ya da <c>legacy</c>;
/// (2) kirasız kayıt, ya da beklenti kiradan sonra alınmış kirasız kayıtlı kapsamda (Karar 8c); (3) boş <c>NetAmount</c>,
/// siparişsiz ya da siparişi bulunmayan kayıt; (4) beklentiden yeni <c>Unconfirmed</c> ve o beklenti; (5) Birleştir/Ayır
/// kapsamı ya da iki kişiye kesişen kayıt (bir üyesi bugün kişinin dışında: başka kişide, sunucuda bilinmeyen ya da GUID'siz);
/// (6) tahsissiz bağlı sipariş: bağı bu kaydı seçmiş canlı bir adımın kurmadığı (adım satırının <c>RecordId</c>'si boş ya da
/// başka kayıt; kart seçimi tahsisten sonra da) ya da adımsız bağ damgasız veya bağlandığı anda onu içeren bir kayda
/// (vazgeçilmiş olsa da) yazılmış geri alınmamış tahsisi yok; (7) kümesi değişmiş: <c>ProductTotal</c> dolu ve H1 tutmuyor
/// (iptal, fiyat düzeltmesi ya da takası, kişiden çıkış; <c>PriceAtRequest</c>'i boş kayıtta takas görülemez, temkinli yönde
/// değişmiş sayılır); (8) ödemeden sonra değişmiş: kapsamın tahsisli bir kaydının (vazgeçilmiş olsa da) siparişi tahsisten
/// sonra iptal edilmiş (damgasız iptal sonra sayılır, Karar 8f). Süre istek anından türer, sınır dahil; 0 ya da eksi TTL'de
/// hepsi geçmiştir (Karar 8a).</para>
///
/// <para><b>§5-6(c) penceresi.</b> Kişiye onaylanmış tahsissiz ödeme (<see cref="BankPaymentTraces.UnallocatedApprovedAsync"/>)
/// satırın işareti için o isteğin yayınının başlangıcından, kişinin izi için açık ve süresi geçmemiş beklentilerin yayın
/// başlangıçlarının en küçüğünden sayılır (<c>StreamSession.StartedAt</c>; yayın satırı yoksa alt sınır yok, açık beklenti
/// yoksa iz yok). Başlangıç istekten değil yayından alınır: ödeme istekten önce gelebilir, hatırlatma istek anını yeniler.
/// Yayını olmayan kapsam (<c>cumulative</c>, <c>legacy</c>) pencereye girmez; o kayıtlar zaten güvenilmezdir.</para>
///
/// <para><b>Tutar kuralı ve varsayılan seçim (§4.2, §5-5; Karar 7, 9).</b> Uygun beklenti açık, süresi geçmemiş, güvenilir ve
/// <c>session:</c> kapsamlı satırdır; listenin sınırı dışındaki okunan kapsamlardan da gelir (§4.2 "kişideki bütün asıl
/// kayıtların", §5-5 "bütün uygun beklentilerin toplamı"; bayraklar gibi): sınırda kalsaydı aynı tutarda ikinci bir beklenti
/// görülmez, bir alt kümenin toplamı "hepsi" sayılırdı, ikisinde de sorulması gereken havale sorulmazdı. Tutar kuralı
/// kalanlar üzerinden, kuruşu kuruşuna: havaleye eşit tam olarak bir uygun beklenti, yoksa bütün uygunların toplamı; aksi
/// hâlde tek uygun beklentide <c>Mismatch</c> (kalanı <c>AmountMismatch</c> metninin X'i), birden çokta <c>Ambiguous</c>,
/// uygun yoksa <c>NoExpectation</c>; alt küme toplamı aranmaz. Varsayılan seçim önce kuralın seçtiğidir, kural seçmiyorsa
/// uygunlar en eskiden başlayarak havale bitene dek. Yalnız listenin satırları seçilir ("Evet" listedeki kayıtları taşır,
/// listede olmayan kayıt 409 <c>stale</c>'dir) ve işaretli satır seçilmez: süresi geçmiş, güvenilmez ve fazla ödenmiş görünen
/// satır zaten uygun değildir; uygun satırı işaretleyen tek işaret §5-6(c)'nin "ödenmiş görünüyor"udur (uygunluğu
/// değiştirmez, o ödemeyi §5-6 ayrıca sorar). Kural seçtiyse ama seçtiği satır listede değilse ya da işaretliyse en eskiye
/// düşülmez: tam eşit istek varken eski istek seçilseydi sahte <c>Shortage</c> doğardı. Tek istisna: yalnız kümesi değiştiği
/// için (7. kol) güvenilmez olan istek kişinin tek açık isteğiyse işaretli ama seçili gelir; seçilmeseydi kargo kümesi
/// <c>OrderSetUnknown</c>'a düşerdi. Süresi geçmiş açık istek de açıktır (tasarım ikisini birlikte isterken "açık ve süresi
/// geçmemiş" der): hangi isteğin ödendiği belirsizken seçili gelmez. Açık istekler okunan kapsamlarda sayılır: listenin
/// sınırı dışında kalıp en yeni isteğinin süresi geçmiş kapsamlar okunmaz (Karar 8j), oradaki açık istek istisnayı
/// engellemez. Kuralın kendi seçimi (<see cref="PersonExpectations.RulePick"/>) ölçüm içindir (§2.6, §11.4: ilk
/// değerlendirme olayı kuralın seçeceği beklentileri kaydeder), listenin sınırı ve işaret onu süzmez; varsayılan seçim
/// ekranındır, güncel borç ve <c>OrderSetReliable</c> ondan hesaplanır (§2.6 "varsayılan seçimin sipariş kümesi"). Güncel
/// borç seçimin kalanlarından (<see cref="PaymentExpectationMath.CurrentDebt"/>), <c>OrderSetReliable</c> seçimden ve
/// havaleden hesaplanır (<see cref="PaymentExpectationMath.OrderSetReliable"/>; boş seçim <c>false</c>).</para>
///
/// <para><b>Tahsis görüntüsü (§4.2, §5.3, §6 <c>requests</c>; S3b planı Karar 8, 9, 17).</b> Tahsis yazıcısının girdisi aynı
/// okumadandır, ayrı hesap kurulmaz. <see cref="PersonExpectations.Allocation"/> okunan kapsamlarda değerlendirilen her kayıttır,
/// listede olmayanlar dahil (kalanı 0, siparişleri bağlı küçülmüş kayıt listelenmez ama dekontun adayıdır): birimi kişi×kapsamdır
/// (yayının Guid'iyle normalleştirilmiş kapsam), Birleştir/Ayır kapsamında kayıttır; kalanı ve parası gelmiş tutarı birimin
/// tahsislerinden. <see cref="PersonExpectations.Tokens"/> birim başına kapsamın vazgeçilmemiş bütün kayıtlarıdır (canlı kira
/// dahil), okunan sürümle: yazıcı jetonu bu sürümden artırır, okumadan sonra yazılmış kayıt (eşzamanlı tahsis, <c>finish</c>)
/// kaydı düşürür; toplam kişi×kapsam düzeyinde olduğu için yalnız seçilen kaydın jetonu aynı kapsamın öbür kaydını seçen
/// eşzamanlı onayı görmezdi (§5.3). <see cref="PersonExpectations.Closed"/> kalanı 0 ya da altında ve süresi geçmemiş kayıtların
/// (listede olsun olmasın) birimindeki geri alınmamış, ödemesi banka kaynaklı olmayan <c>Payment</c> tahsisleridir: "Tahsisi geri
/// al"ın salt okunur satırı (§6). Düz dekont onayı siparişi bağlamadığı için kapattığı kayıt çoğu zaman bağsız siparişle listede
/// kalır, tahsisi yine döner; hatırlatmadan sonra tahsis kapsamın eski kaydında olabilir, birimin tahsisi olarak döner. Banka
/// kaynaklı ödemenin (onaylı, <c>BankHuman</c> ya da <c>BankAuto</c>; S3b planı Karar 11 a) tahsisi yalnız havalenin geri
/// alınmasıyla geri alınır (§2.2).</para>
///
/// <para><b>Bindirme (S3d kontrolcü kararı 4 ve 6).</b> Çağıran bir ya da birkaç adımın satırlarını verebilir
/// (<see cref="ExpectationStepOverlay"/>): okuma bu adımların veritabanındaki satırlarını okumaz (tek <c>Contains</c> süzgeciyle,
/// SQL'de), yerine bunları aynı süzgeçle (okunan siparişler) kullanır; öbür adımlar, siparişler ve tahsisler veritabanındandır.
/// Koşucunun saklı karar uygulaması kalanı denemenin ilk kaydından önce okutur; adımın satırlarını o deneme bellekte bağlamıştır, etkin
/// tutarın onay fiyatı kuralı (Karar 8e) onları ancak böyle görür. <c>Shortage</c> izleyicisinin öngörülü okuması (kontrolcü kararı 6)
/// aynı ödemenin kardeş adımlarını da bindirir: bekleyen satırı yer tutucu bağla bağlı verir, onay fiyatı etkin tutara girer; yer
/// tutucu yalnız "bağlı" sınamasını geçer, <c>SetBy</c> eşitliği siparişin veritabanındaki bağına baktığı için bayrakları değiştirmez.
/// Başka bir ödemenin adımları da bindirilebilir: yeniden sormanın B okuması (kontrolcü kararı 11) bu kayıtta geri alınacak adımların
/// satırlarını canlı değil (<c>StepLive</c> yanlış) verir, ücret tavanının sayılan_min okuması devir bekleyen siparişe adımsız, yer tutucu
/// bağlı bir satır ekler. Bindirme yoksa süzgeç eklenmez. Okuma yine izlemesizdir, bindirme yalnız değerdir.</para>
/// </summary>
public sealed class PaymentExpectationReader(
    LicenseDbContext db,
    PaymentPersonResolver people,
    CustomerIdResolver ids,
    BankPaymentTraces traces,
    IOptions<BankOptions> bank)
{
    /// <summary>"Evet" listesinin en çok kapsam sayısı (§4.2, Karar 8j); kişinin bayraklarını sınırlamaz.</summary>
    public const int MaxScopes = 20;

    /// <summary>Okuyucunun kişisi yalnız asıl kayıtlardan (GUID) oluşur: GUID'siz sipariş müşterisi kişide sayılmaz.</summary>
    private static readonly IReadOnlySet<string> NoRawMembers = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Okunacak kapsamı olmayan kişinin jetonları (salt okunur, paylaşılır).</summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<RecordToken>> NoTokens =
        new Dictionary<string, IReadOnlyList<RecordToken>>(StringComparer.Ordinal);

    /// <summary>Okunacak kapsamı olmayan kişinin kayıt olguları (salt okunur, paylaşılır).</summary>
    private static readonly IReadOnlyDictionary<Guid, RecordFacts> NoFacts = new Dictionary<Guid, RecordFacts>();

    /// <summary>Birleştir/Ayır kapsamında kayıt biriminin anahtarının öneki: geçerli bir kapsam anahtarı (<c>session:</c>,
    /// <c>cumulative</c>, <c>legacy</c>, <c>legacy:</c>) bununla başlamaz, kapsam birimiyle çakışmaz.</summary>
    private const string RecordUnitPrefix = "record:";

    /// <summary>
    /// Kişinin beklentileri, havaleye göre tutar kuralı, varsayılan seçim, güncel borç, <c>OrderSetReliable</c> ve kayıt olguları
    /// (sınıf özeti).
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="canonicalCustomerId">Kişinin bir asıl kaydı (çağıran çözer; kopya değil).</param>
    /// <param name="payment">Havalenin tutarı: tutar kuralı, varsayılan seçim ve <c>OrderSetReliable</c> buna göre.</param>
    /// <param name="now">Okuma anı: etkin hâl, süre ve canlı kira buna göre.</param>
    /// <param name="ct">İptal.</param>
    /// <param name="overlay">Bir ya da birkaç adımın satırları (sınıf özeti, "Bindirme"); boşsa adım satırlarının hepsi
    /// veritabanından.</param>
    public async Task<PersonExpectations> ReadAsync(
        Guid licenseId, Guid canonicalCustomerId, decimal payment, DateTimeOffset now, CancellationToken ct,
        ExpectationStepOverlay? overlay = null)
    {
        var person = await PersonOfAsync(licenseId, canonicalCustomerId, ct);
        var records = await RecordsOfAsync(licenseId, person, ct);
        var liveLeases = records
            .Where(r => r.State == PaymentRequestState.Sending
                        && !PaymentRequestRules.IsExpiredLease(r.State, r.LeaseUntil, now))
            .Select(r => r.Id)
            .ToList();
        var liveLease = liveLeases.Count > 0;
        var ttlDays = bank.Value.ExpectationTtlDays;

        // Liste en yeni MaxScopes kapsamdır (Karar 8j). Kişinin bayrakları için bunların dışındaki
        // en yeni isteğinin süresi geçmemiş kapsamlar da okunur.
        var scopes = EffectiveScopes(records, now)
            .Where((g, i) => i < MaxScopes || !IsExpired(g[^1].Record.StartedAt, now, ttlDays))
            .ToList();
        if (scopes.Count == 0) return NoRequests(person, liveLeases);
        var inList = scopes.Take(MaxScopes).SelectMany(s => s.Select(x => x.Record.Id)).ToHashSet();

        // Okunan bütün kapsamların değerlendirmeleri (tahsis görüntüsü hepsidir); liste kuralını geçenler de okunan bütün
        // kapsamlardan, satırlar yalnız listedeki kapsamlardan.
        var (read, evaluations) = await EvaluateAsync(licenseId, person.Members, records, scopes, now, ttlDays, overlay, false, ct);
        var listable = evaluations.Where(e => e.Listed).ToList();

        var approvals = await UnallocatedApprovalsAsync(licenseId, person, listable, read, ct);
        bool PaidSinceStream(Evaluation e) =>
            e.Session is { } session && approvals.Any(approvedAt => approvedAt >= read.StreamStart(session));
        bool LooksPaid(Evaluation e) => e.OrdersBound || (e.Remaining <= 0m && e.HasUnboundOrder) || PaidSinceStream(e);

        // Tutar kuralının uygunları okunan bütün kapsamlardandır; kuralın kendi seçimi (ölçüm) süzülmeden verilir, varsayılan
        // seçim yalnız listenin işaretsiz satırlarındandır (sınıf özeti, "Tutar kuralı ve varsayılan seçim"). Uygunun kalanı
        // doludur (Evaluation.Eligible).
        var eligible = listable.Where(e => e.Eligible).ToList();
        var (amount, singleRemaining, picked) = AmountRule(eligible, payment);
        var rulePick = picked
            .Select(e => new PickedExpectation(e.Record.Id, e.Record.Version, e.Remaining.GetValueOrDefault()))
            .ToList();
        var selection = DefaultSelection(
            listable, eligible, picked, payment, e => inList.Contains(e.Record.Id) && !LooksPaid(e));
        var chosen = selection.Select(e => e.Record.Id).ToList();
        var currentDebt = PaymentExpectationMath.CurrentDebt(selection.Select(e => e.Remaining));

        var rows = listable
            .Where(e => inList.Contains(e.Record.Id))
            .Select(e => new ExpectationRow(
                e.Record.Id,
                e.Record.Version,
                e.Record.ScopeKey,
                e.Record.State,
                PaymentExpectationMath.Requested(e.Record),
                e.Amounts.Effective,
                e.Remaining,
                e.Record.StartedAt,
                e.Record.FinishedAt,
                e.Unreliable,
                e.Expired,
                PaidLooking: LooksPaid(e),
                OverpaidLooking: e.Remaining < 0m,
                Selected: chosen.Contains(e.Record.Id)))
            .ToList();
        var open = listable.Where(e => e.Open && !e.Expired).ToList();
        var (allocation, tokens, closed) = AllocationView(evaluations, records, inList, read);

        // Kayıt olguları (S3d planı Karar 5): okunan her değerlendirme, satırla aynı tutarlarla; her kayıt tek kapsamda ve tek kez
        // değerlendirilir.
        var facts = evaluations.ToDictionary(
            e => e.Record.Id, e => new RecordFacts(e.Record, e.Amounts, DroppedOrders(e.Record, read)));
        return new PersonExpectations(
            person, rows, liveLease,
            AnyOpenUnreliable: open.Any(e => e.Unreliable),
            RequestedAgainAfterPayment: open.Any(e => e.RequestedAgain),
            UnallocatedSinceStream: open.Any(PaidSinceStream),
            amount,
            singleRemaining,
            chosen,
            currentDebt,
            PaymentExpectationMath.OrderSetReliable(
                selection.Select(e => (e.Record, e.Amounts)).ToList(), payment, currentDebt),
            rulePick,
            allocation,
            tokens,
            closed,
            facts)
        {
            OpenRecordIds = [.. open.Select(e => e.Record.Id), .. liveLeases],
        };
    }

    private sealed record EffectiveRequest(PaymentRequestRecord Record,
        (PaymentRequestState State, DateTimeOffset? FinishedAt) Effective);

    private static IEnumerable<List<EffectiveRequest>> EffectiveScopes(IEnumerable<PaymentRequestRecord> records, DateTimeOffset now) =>
        records.Select(r => new EffectiveRequest(r, PaymentRequestRules.EffectiveState(
                r.State, r.LeaseUntil, r.StartedAt, r.FinishedAt, now)))
            .Where(x => x.Effective.State is PaymentRequestState.Delivered or PaymentRequestState.Unconfirmed)
            .GroupBy(x => ScopeOf(x.Record.ScopeKey), StringComparer.Ordinal)
            .Select(g => g.OrderBy(x => x.Record.StartedAt).ThenBy(x => x.Record.Id).ToList())
            .OrderByDescending(g => g[^1].Record.StartedAt)
            .ThenByDescending(g => g[^1].Record.Id);

    /// <summary>Elle gir için yalnız adayları içeren kişi×kapsamların kalanları. Kapsamın öbür kayıtları
    /// hatırlatma, Birleştir/Ayır ve tahsis hesabına girer. Değerlendirilemeyen siparişe kanıt üretilmez.</summary>
    internal async Task<IReadOnlyDictionary<Guid, bool?>> ReadOrderProofAsync(
        Guid licenseId, IReadOnlyList<string> lookup, IReadOnlySet<Guid> orderIds,
        DateTimeOffset now, CancellationToken ct)
    {
        // MemberRecordIdsAsync ile aynı kesişim. Üyeler ve kopyaları küçük harfli N biçiminde.
        // Üye geçmişini belleğe taşımadan ordinal eşitliği SQL'de doğrula.
        var members = db.PaymentRequestMembers.Where(m => m.LicenseId == licenseId && lookup.Contains(m.WpfCustomerId));
        if (db.Database.IsSqlServer())
            members = members.Where(m => EF.Functions.DataLength(m.WpfCustomerId) == 64
                && lookup.Contains(EF.Functions.Collate(m.WpfCustomerId, "Latin1_General_100_BIN2")));
        var history = db.PaymentRequestRecords.AsNoTracking()
            .Where(r => r.LicenseId == licenseId && members.Any(m => m.RecordId == r.Id)
                && (r.State != PaymentRequestState.Sending || r.LeaseUntil == null || r.LeaseUntil <= now));
        var requests = history.Where(r => r.State != PaymentRequestState.Abandoned);
        var scoped = ProofScopes(history);

        // Adayın kapsamını ve o kapsamdaki kayıtları aynı sorguda oku. Son istekten vazgeçilirse
        // eski bir kaydı onun zamanıyla değerlendirmemek için süreyi okunan kayıtlardan hesapla.
        var records = new List<PaymentRequestRecord>();
        var scopeKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var batch in orderIds.Chunk(1000))
        {
            var related = ProofScopes(requests
                .Where(r => r.RecordOrders.Any(o => o.LicenseId == licenseId && batch.Contains(o.OrderId))))
                .Select(x => x.Key);
            var rows = await scoped.Where(x => related.Contains(x.Key))
                .Where(x => x.Record.State != PaymentRequestState.Abandoned
                    || db.PaymentExpectationAllocations.Any(a => a.LicenseId == licenseId
                        && a.ExpectationId == x.Record.Id && a.ReversedAt == null))
                .ToListAsync(ct);

            // Aynı kapsam birden çok partide çıkabilir. İlk okumanın kayıtlarını ve sorgu anahtarını birlikte tut.
            foreach (var group in rows.GroupBy(x => ScopeOf(x.Record.ScopeKey), StringComparer.Ordinal))
                if (scopeKeys.TryAdd(group.Key, group.First().Key))
                    records.AddRange(group.Select(x => x.Record));
        }

        var paid = new Dictionary<Guid, bool?>();
        var scopes = EffectiveScopes(records, now).ToList();
        if (scopes.Count == 0) return paid;
        var ttlDays = bank.Value.ExpectationTtlDays;
        var oldest = scopes[^1][^1].Record.StartedAt;
        if (IsExpired(oldest, now, ttlDays))
        {
            var latest = await LatestScopesAsync(ProofScopes(requests), oldest, ct);
            scopes.RemoveAll(g => IsExpired(g[^1].Record.StartedAt, now, ttlDays)
                && !latest.Contains(scopeKeys[ScopeOf(g[^1].Record.ScopeKey)]));
            if (scopes.Count == 0) return paid;
        }

        var withCopies = lookup.Select(id => Guid.ParseExact(id, "N")).ToHashSet();
        var (_, evaluations) = await EvaluateAsync(licenseId, withCopies, records, scopes, now, ttlDays, null, true, ct);
        // RequestRows ile aynı sıra: siparişi içeren en yeni değerlendirme, kalanı boş olsa da kazanır.
        foreach (var evaluation in evaluations)
            foreach (var line in evaluation.Record.Orders)
                if (orderIds.Contains(line.OrderId))
                    paid[line.OrderId] = evaluation.Remaining is { } remaining ? remaining <= 0m : null;
        return paid;
    }

    private sealed class ScopedRequest
    {
        public required PaymentRequestRecord Record { get; init; }
        public required string Key { get; init; }
    }

    /// <summary>Aday, kapsam sınırı ve tam kayıt sorguları için ScopeOf ile aynı gruplama.</summary>
    private IQueryable<ScopedRequest> ProofScopes(IQueryable<PaymentRequestRecord> history)
    {
        if (!db.Database.IsSqlServer())
            return history.Select(r => new ScopedRequest { Record = r, Key = ScopeOf(r.ScopeKey) });

        // SessionOf'un kabul ettiği GUID, çevresindeki boşluklardan bağımsız 32 onaltılık karakterdir.
        // SQL TRIM sekme gibi boşlukları atmaz. Önekten sonraki ilk basamaktan 32 karakter al.
        // BIN2 ve son ek, legacy anahtarlarında harf ve sondaki boşluk farkını korur.
        const string prefix = PaymentRequestRules.SessionScopePrefix;
        const string ordinal = "Latin1_General_100_BIN2";
        return history.Select(r => new ScopedRequest
        {
            Record = r,
            Key = EF.Functions.Collate((r.ScopeKey.StartsWith(prefix)
                ? prefix + r.ScopeKey.Substring(prefix.Length - 1 + (int)EF.Functions.PatIndex(
                    "%[0-9A-Fa-f]%", EF.Functions.Collate(r.ScopeKey.Substring(prefix.Length), ordinal)), 32).ToLower()
                : r.ScopeKey) + "/", ordinal),
        });
    }

    /// <summary>Yalnız süresi geçmiş adayda kişinin liste sınırı gerekir. Öbür kapsamların kayıtları
    /// yerine en yeni istek anlarını al. Yirminci sırada eşitlik varsa Guid sırasını bellekte çöz.</summary>
    private static async Task<HashSet<string>> LatestScopesAsync(
        IQueryable<ScopedRequest> effective, DateTimeOffset oldest, CancellationToken ct)
    {
        var heads = await effective.Where(x => x.Record.StartedAt >= oldest)
            .GroupBy(x => x.Key)
            .Select(g => new { g.Key, Last = g.Max(x => x.Record.StartedAt) })
            .OrderByDescending(g => g.Last).Take(MaxScopes + 1).ToListAsync(ct);
        if (heads.Count <= MaxScopes || heads[MaxScopes].Last != heads[MaxScopes - 1].Last)
            return heads.Take(MaxScopes).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

        var boundary = heads[MaxScopes].Last;
        var latest = heads.Where(g => g.Last > boundary).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var tied = await effective.Where(x => x.Record.StartedAt == boundary)
            .Select(x => new { x.Record.Id, x.Key }).ToListAsync(ct);
        foreach (var record in tied.OrderByDescending(r => r.Id))
        {
            latest.Add(record.Key);
            if (latest.Count == MaxScopes) break;
        }
        return latest;
    }

    private async Task<(Details Read, List<Evaluation> Evaluations)> EvaluateAsync(
        Guid licenseId, IReadOnlySet<Guid> customerIds, List<PaymentRequestRecord> records, List<List<EffectiveRequest>> scopes,
        DateTimeOffset now, int ttlDays, ExpectationStepOverlay? overlay, bool proofOnly, CancellationToken ct)
    {
        // Tahsisli vazgeçilmiş kayıtlar beklenti değildir, tahsisleri kişi×kapsamın tahsisleridir.
        var abandoned = records.Where(r => r.State == PaymentRequestState.Abandoned)
            .ToLookup(r => ScopeOf(r.ScopeKey), StringComparer.Ordinal);
        IEnumerable<PaymentRequestRecord> AbandonedWith(PaymentRequestRecord record) => abandoned[ScopeOf(record.ScopeKey)];
        var read = await ReadDetailsAsync(licenseId, customerIds,
            scopes.SelectMany(s => s.Select(x => x.Record).Concat(AbandonedWith(s[0].Record))).ToList(), overlay, proofOnly, ct);
        var evaluations = scopes
            .SelectMany(scope => EvaluateScope(
                scope.Select(x => read.Snapshot(x.Record, x.Effective.State, x.Effective.FinishedAt)).ToList(),
                AbandonedWith(scope[0].Record).Select(r => read.Snapshot(r, r.State, r.FinishedAt)).ToList(),
                read, now, ttlDays))
            .OrderBy(e => e.Record.StartedAt)
            .ThenBy(e => e.Record.Id)
            .ToList();
        return (read, evaluations);
    }

    /// <summary>Okunacak kapsamı olmayan kişi: satır, bayrak ve seçim yok; uygun beklenti olmadığı için tutar kuralı
    /// <c>NoExpectation</c>, boş seçimin borcu 0, <c>OrderSetReliable</c> <c>false</c>; tahsis görüntüsü ve kayıt olguları
    /// boş. Açık istekler yalnız canlı kiralardır.</summary>
    /// <param name="person">Kişi.</param>
    /// <param name="liveLeases">Kişinin canlı kiralarının kayıtları.</param>
    private static PersonExpectations NoRequests(PersonRef person, IReadOnlyList<Guid> liveLeases) =>
        new(person, [], LiveLease: liveLeases.Count > 0, AnyOpenUnreliable: false, RequestedAgainAfterPayment: false,
            UnallocatedSinceStream: false, AmountRuleOutcome.NoExpectation, SingleRemaining: null, Chosen: [], CurrentDebt: 0m,
            OrderSetReliable: false, RulePick: [], Allocation: [], Tokens: NoTokens, Closed: [], Facts: NoFacts)
        {
            OpenRecordIds = liveLeases,
        };

    /// <summary>
    /// Tahsis görüntüsü (sınıf özeti, "Tahsis görüntüsü"): okunan her kaydın satırı; birim başına kapsamın vazgeçilmemiş bütün
    /// kayıtlarının okunan jetonu; kalanı 0 ya da altında ve süresi geçmemiş kayıtların birimindeki geri alınmamış, ödemesi banka
    /// kaynaklı olmayan <c>Payment</c> tahsisleri.
    /// </summary>
    /// <param name="evaluations">Okunan bütün kapsamların değerlendirmeleri, istek anı (eşitlikte Id) sırasıyla.</param>
    /// <param name="records">Kişinin okunan kayıtları (<see cref="RecordsOfAsync"/>): jetonlar bunların okunan sürümüdür.</param>
    /// <param name="inList">Listenin sınırındaki kapsamların kayıtları.</param>
    /// <param name="read">Okumanın anlık görüntüsü (tahsislerin Id'si ve ödemesinin banka kaynaklı olup olmadığı).</param>
    private static (List<AllocationRow> Allocation, Dictionary<string, IReadOnlyList<RecordToken>> Tokens,
        List<ReversibleAllocation> Closed) AllocationView(
            IReadOnlyList<Evaluation> evaluations, IReadOnlyList<PaymentRequestRecord> records, IReadOnlySet<Guid> inList,
            Details read)
    {
        var allocation = evaluations
            .Select(e => new AllocationRow(
                e.Record.Id, e.UnitKey, e.Record.StartedAt, e.Session is not null, e.Amounts.Effective, e.Record.NetAmount,
                e.Paid, e.Remaining, e.Eligible, e.OnlySetChanged, e.Expired,
                Listed: e.Listed && inList.Contains(e.Record.Id)))
            .ToList();

        // Kapsamın vazgeçilmemiş bütün kayıtları (canlı kira dahil), okunan sürümle; birimler kapsamlarının listesini paylaşır.
        var scopeTokens = records
            .Where(r => r.State != PaymentRequestState.Abandoned)
            .GroupBy(r => ScopeOf(r.ScopeKey), StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<RecordToken>)g
                    .OrderBy(r => r.StartedAt).ThenBy(r => r.Id)
                    .Select(r => new RecordToken(r.Id, r.Version))
                    .ToList(),
                StringComparer.Ordinal);
        var tokens = evaluations
            .GroupBy(e => e.UnitKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => scopeTokens[ScopeOf(g.First().Record.ScopeKey)], StringComparer.Ordinal);

        // Birimin tahsisleri kalanı belirleyenlerdir: kişi×kapsamda kapsamın kayıtlarınınki (vazgeçilmişler dahil), Birleştir/Ayır
        // kapsamında kaydınki. Her tahsis tek kayıttadır; kayıtlar tekilleşince tahsisler de tekildir.
        var closed = evaluations
            .Where(e => e.Remaining <= 0m && !e.Expired)
            .SelectMany(e => e.UnitRecords)
            .Distinct()
            .SelectMany(read.StoredAllocationsOf)
            .Where(a => a.ReversedAt is null && a.Kind == PaymentAllocationKind.Payment && !a.BankSourced)
            .OrderBy(a => a.CreatedAt)
            .ThenBy(a => a.Id)
            // Tahsis listelenmeyen, hatta aynı kapsamdaki vazgeçilmiş bir isteğe yazılmış olabilir.
            .Join(records, a => a.ExpectationId, r => r.Id,
                (a, r) => new ReversibleAllocation(a.Id, r.Id, a.Kind, a.Amount, r.ScopeKey, r.StartedAt))
            .ToList();
        return (allocation, tokens, closed);
    }

    /// <summary>
    /// §5-5'in tutar kuralı (Karar 7), uygun beklentilerin kalanları üzerinden, kuruşu kuruşuna: havaleye eşit tam olarak bir
    /// uygun beklenti varsa kural onu seçer; yoksa bütün uygunların toplamı eşitse hepsini. Aksi hâlde seçmez: tek uygun beklenti
    /// eşit değilse <see cref="AmountRuleOutcome.Mismatch"/> (kalanıyla), birden çoksa <see cref="AmountRuleOutcome.Ambiguous"/>,
    /// uygun yoksa <see cref="AmountRuleOutcome.NoExpectation"/>. Alt küme toplamı aranmaz: üç sonuç da "sor"dur.
    /// </summary>
    /// <param name="eligible">Uygun beklentiler, istek anı sırasıyla; kalanları dolu ve 0'ın üstünde.</param>
    /// <param name="payment">Havalenin tutarı.</param>
    private static (AmountRuleOutcome Outcome, decimal? SingleRemaining, IReadOnlyList<Evaluation> Picked) AmountRule(
        IReadOnlyList<Evaluation> eligible, decimal payment)
    {
        var equal = eligible.Where(e => e.Remaining == payment).ToList();
        if (equal.Count == 1) return (AmountRuleOutcome.SingleEqual, null, equal);
        if (eligible.Count > 1 && eligible.Sum(e => e.Remaining) == payment)
            return (AmountRuleOutcome.AllSumEqual, null, eligible);
        return eligible.Count switch
        {
            0 => (AmountRuleOutcome.NoExpectation, null, []),
            1 => (AmountRuleOutcome.Mismatch, eligible[0].Remaining, []),
            _ => (AmountRuleOutcome.Ambiguous, null, []),
        };
    }

    /// <summary>
    /// Varsayılan seçim (§4.2; sınıf özeti, "Tutar kuralı ve varsayılan seçim"), istek anı (eşitlikte Id) sırasıyla.
    /// </summary>
    /// <param name="listable">Liste kuralını geçen bütün değerlendirmeler (okunan bütün kapsamlardan): istisnanın saydığı açık
    /// istekler bunlardır. Listenin sınırı dışında kalıp en yeni isteğinin süresi geçmiş kapsamlar okunmaz (Karar 8j).</param>
    /// <param name="eligible">Uygun beklentiler, istek anı sırasıyla.</param>
    /// <param name="picked">Tutar kuralının seçtikleri; kural seçmediyse boş.</param>
    /// <param name="payment">Havalenin tutarı.</param>
    /// <param name="selectable">Satır seçilebilir mi: listede ve "ödenmiş görünüyor" değil. Süresi geçmiş, güvenilmez ve fazla
    /// ödenmiş görünen satır uygun değildir; istisnanın satırı yalnız 7. kolla güvenilmez ve süresi geçmemiştir.</param>
    private static List<Evaluation> DefaultSelection(
        IReadOnlyList<Evaluation> listable, IReadOnlyList<Evaluation> eligible, IReadOnlyList<Evaluation> picked,
        decimal payment, Func<Evaluation, bool> selectable)
    {
        // Yalnız kümesi değiştiği için güvenilmez istek kişinin tek açık isteğiyse (okunan kapsamlarda; süresi geçmiş açık
        // istek de sayılır) işaretli ama seçili gelir. O zaman uygun beklenti yoktur: kişinin tek açık isteği güvenilmezdir.
        if (listable.Where(e => e.Open).ToList() is [{ OnlySetChanged: true, Expired: false } only] && selectable(only))
            return [only];

        // Kural seçtiyse onun seçtiklerinden seçilebilir olanlar; seçtiği satır listede değilse ya da işaretliyse en eskiye
        // düşülmez (tam eşit istek varken eski istek seçilseydi sahte Shortage doğardı).
        if (picked.Count > 0) return picked.Where(selectable).ToList();

        var selection = new List<Evaluation>();
        var left = payment;
        foreach (var e in eligible.Where(selectable))
        {
            if (left <= 0m) break;
            selection.Add(e);
            left -= e.Remaining.GetValueOrDefault();
        }

        return selection;
    }

    /// <summary>Kişi: asıl kaydın grubu (silinmişler dahil, kopyalar hariç); grupsuzsa yalnız kayıt (sınıf özeti, "Okuma").</summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="canonicalCustomerId">Kişinin bir asıl kaydı (çağıran çözer; kopya değil).</param>
    /// <param name="ct">İptal.</param>
    public Task<PersonRef> PersonOfAsync(Guid licenseId, Guid canonicalCustomerId, CancellationToken ct) =>
        ReadPersonAsync(db, licenseId, canonicalCustomerId, ct);

    /// <summary><see cref="PersonOfAsync"/>'in kuralı, bağlamla: tahsis yazıcısının kapsam kümesi
    /// (<see cref="PaymentAllocationWriter.ScopeRecordsAsync"/>) kaydın kişisini aynı kuralla kurar.</summary>
    internal static async Task<PersonRef> ReadPersonAsync(
        LicenseDbContext db, Guid licenseId, Guid canonicalCustomerId, CancellationToken ct)
    {
        var groupId = await db.WpfCustomerProjections.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.Id == canonicalCustomerId)
            .Select(p => p.GroupId)
            .FirstOrDefaultAsync(ct);
        var members = new HashSet<Guid> { canonicalCustomerId };
        if (PersonMembership.IsGrouped(groupId))
            foreach (var member in await PersonMembership.GroupMembersAsync(db, licenseId, groupId!, ct))
                members.Add(member.Id);
        return new PersonRef(PaymentPersonKey.ForCanonical(canonicalCustomerId, groupId), members);
    }

    /// <summary>Kişinin kayıtları: üye kesişimiyle, kapsam süzgeçsiz (sınıf özeti, "Okuma"). Vazgeçilmiş kayıt yalnız geri
    /// alınmamış tahsisi varsa gelir: beklenti değildir, tahsisi kişi×kapsamın tahsisidir.</summary>
    private async Task<List<PaymentRequestRecord>> RecordsOfAsync(Guid licenseId, PersonRef person, CancellationToken ct)
    {
        var recordIds = await MemberRecordIdsAsync(db, people, licenseId, person.Members, ct);
        if (recordIds.Count == 0) return [];
        return await db.PaymentRequestRecords.AsNoTracking()
            .Where(r => r.LicenseId == licenseId && recordIds.Contains(r.Id)
                        && (r.State != PaymentRequestState.Abandoned
                            || db.PaymentExpectationAllocations.Any(a => a.LicenseId == licenseId
                                                                         && a.ExpectationId == r.Id
                                                                         && a.ReversedAt == null)))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Üyeleri kişinin asıl kayıtlarıyla kesişen kayıtların Id'leri (sınıf özeti, "Okuma"): üyelerin "N" hex'i kopyalarıyla
    /// (<see cref="PaymentPersonResolver.WithCopiesAsync"/>; birleştirme kayıtları yeniden anahtarlamaz), SQL harf duyarsız
    /// getirir, eşitlik bellekte ordinal. Tahsis yazıcısının kapsam kümesi aynı kuralla arar.
    /// </summary>
    internal static async Task<List<Guid>> MemberRecordIdsAsync(
        LicenseDbContext db, PaymentPersonResolver people, Guid licenseId, IEnumerable<Guid> members, CancellationToken ct)
    {
        var lookup = await people.WithCopiesAsync(
            licenseId, members.Select(m => m.ToString("N")).Distinct().Order(StringComparer.Ordinal).ToList(), ct);
        var lookupSet = lookup.ToHashSet(StringComparer.Ordinal);
        return (await db.PaymentRequestMembers.AsNoTracking()
                .Where(m => m.LicenseId == licenseId && lookup.Contains(m.WpfCustomerId))
                .Select(m => new { m.RecordId, m.WpfCustomerId })
                .ToListAsync(ct))
            .Where(m => lookupSet.Contains(m.WpfCustomerId))
            .Select(m => m.RecordId)
            .Distinct()
            .ToList();
    }

    /// <summary>Seçilen kapsamların kayıtlarının (tahsisli vazgeçilmişler dahil) siparişleri, üyeleri, adım siparişleri (bindirilen
    /// adımlarınkiler bindirmeden; sınıf özeti, "Bindirme"), tahsisleri ve yayınları.</summary>
    private async Task<Details> ReadDetailsAsync(
        Guid licenseId, IReadOnlySet<Guid> customerIds, IReadOnlyList<PaymentRequestRecord> records, ExpectationStepOverlay? overlay,
        bool proofOnly, CancellationToken ct)
    {
        var recordIds = records.Select(r => r.Id).ToList();
        var lines = await db.PaymentRequestRecordOrders.AsNoTracking()
            .Where(o => recordIds.Contains(o.RecordId))
            .Select(o => new { o.RecordId, o.OrderId, o.PriceAtRequest })
            .ToListAsync(ct);
        // Kayıttaki diğer üyeler yalnız güvenilirlik bayrağı için gerekir. Kalanı değiştirmezler.
        var members = proofOnly ? [] : await db.PaymentRequestMembers.AsNoTracking()
            .Where(m => recordIds.Contains(m.RecordId))
            .Select(m => new { m.RecordId, m.WpfCustomerId })
            .ToListAsync(ct);
        var orderIds = lines.Select(l => l.OrderId).Distinct().ToList();
        var orderQuery = db.Orders.AsNoTracking().Where(o => o.LicenseId == licenseId && orderIds.Contains(o.Id));
        if (proofOnly)
        {
            // ToLabelFacts ve tutar hesabının alanları. Siparişin mesajı ve kullanıcı adı gerekmez.
            orderQuery = orderQuery.Select(o => new Order
            {
                Id = o.Id, CustomerId = o.CustomerId, Price = o.Price, Code = o.Code, PrintedAt = o.PrintedAt,
                CancelledAt = o.CancelledAt, CancelSetAt = o.CancelSetAt, IsTentativeBackup = o.IsTentativeBackup,
                IsShippingFee = o.IsShippingFee, ShipmentId = o.ShipmentId, ShipmentSetAt = o.ShipmentSetAt,
            });
        }
        var orders = await orderQuery.ToListAsync(ct);
        // Adım siparişleri; bindirilen adımlarınkiler veritabanından değil bindirmeden, aynı süzgeçle (okunan siparişler). Bindirilen
        // adımların veritabanındaki satırları tek Contains süzgeciyle SQL'de dışarıda kalır; bindirme yoksa süzgeç eklenmez.
        var stepRows = db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && orderIds.Contains(s.OrderId));
        if (proofOnly)
            stepRows = stepRows.Where(s => s.BoundShipmentId != null && s.BoundSetAt != null
                && s.Step.State != PaymentShipmentStepState.Reverting && s.Step.State != PaymentShipmentStepState.Closed);
        if (overlay is not null)
        {
            var overlaid = overlay.StepIds.Distinct().ToList();
            stepRows = stepRows.Where(s => !overlaid.Contains(s.StepId));
        }

        var steps = (await stepRows
                .Select(s => new { s.OrderId, s.RecordId, s.PriceAtApproval, s.BoundShipmentId, s.BoundSetAt, s.Step.State })
                .ToListAsync(ct))
            .Select(s => new ExpectationStepOrder(
                s.OrderId, s.RecordId, s.PriceAtApproval, s.BoundShipmentId, s.BoundSetAt,
                StepLive: s.State is not (PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed)))
            .Concat(overlay?.Rows.Where(r => orderIds.Contains(r.OrderId)) ?? [])
            .ToList();
        // Tahsisin ödemesi banka kaynaklı mı (onaylı ve BankHuman ya da BankAuto; S3b planı Karar 11 a): salt okunur tahsis
        // satırı onu saymaz (Karar 17). Ödemesiz tahsis (S5 türleri) banka kaynaklı değildir.
        var allocationQuery = db.PaymentExpectationAllocations.AsNoTracking()
            .Where(a => a.LicenseId == licenseId && recordIds.Contains(a.ExpectationId));
        // Kalan için tahsisin kaynağı ve tahsissiz onayların yayın penceresi gerekmez.
        var allocations = proofOnly
            ? await allocationQuery.Where(a => a.ReversedAt == null).Select(a => new StoredAllocation(
                a.Id, a.ExpectationId, a.Kind, a.Amount, a.CreatedAt, a.ReversedAt, false)).ToListAsync(ct)
            : await allocationQuery.Select(a => new StoredAllocation(
                a.Id, a.ExpectationId, a.Kind, a.Amount, a.CreatedAt, a.ReversedAt,
                db.Payments.Any(p => p.Id == a.PaymentId && p.Status == PaymentStatus.Approved
                    && (p.ApprovalSource == PaymentApprovalSource.BankHuman || p.ApprovalSource == PaymentApprovalSource.BankAuto))))
                .ToListAsync(ct);
        var streams = new Dictionary<Guid, DateTimeOffset>();
        if (!proofOnly)
        {
            var sessions = records.Select(r => PaymentRequestRules.SessionOf(r.ScopeKey)).OfType<Guid>().Distinct().ToList();
            streams = await db.StreamSessions.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && sessions.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.StartedAt, ct);
        }

        // Kanıt okumasında customerIds zaten kopyaları da içerir. Diğer okumalarda siparişin
        // müşterisi ve kaydın üyeleri asıl kayda birlikte çözülür.
        var canonical = proofOnly ? null : await ids.CanonicalHexOfAsync(
            licenseId, orders.Select(o => o.CustomerId).Concat(members.Select(m => m.WpfCustomerId)), ct);
        string CustomerOf(string id) => canonical is null ? id : canonical[id];

        return new Details(
            lines.GroupBy(l => l.RecordId).ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ExpectationRecordOrder>)g
                    .Select(l => new ExpectationRecordOrder(l.OrderId, l.PriceAtRequest))
                    .ToList()),
            members
                .Where(m => !PaymentPersonKey.TryParseGuid(CustomerOf(m.WpfCustomerId), out var id)
                            || !customerIds.Contains(id))
                .Select(m => m.RecordId)
                .ToHashSet(),
            orders.ToDictionary(o => o.Id, o => new ExpectationOrder(
                o.Id,
                o.Price,
                Contributes: PaymentRequestRules.Contributes(o),
                InPerson: PaymentRequestRules.IsMemberCustomer(CustomerOf(o.CustomerId), customerIds, NoRawMembers),
                o.CancelledAt,
                o.CancelSetAt,
                o.ShipmentId,
                o.ShipmentSetAt)),
            steps,
            allocations,
            streams);
    }

    /// <summary>
    /// Bir kapsamın değerlendirilen kayıtları (sınıf özeti, "Liste" ve "Güvenilmezlik"); listelenip listelenmeyeceğine
    /// çağıran <see cref="Evaluation.Listed"/> ile bakar. Her değerlendirme tahsis birimini de taşır (sınıf özeti, "Tahsis
    /// görüntüsü"): kişi×kapsamda kapsam, Birleştir/Ayır kapsamında kayıt; birimin parası gelmiş tutarı ve kalanı belirleyen
    /// tahsislerin kayıtları.
    /// </summary>
    /// <param name="records">Kapsamın listelenebilir kayıtları, istek anı (eşitlikte Id) sırasıyla.</param>
    /// <param name="abandoned">Kapsamın geri alınmamış tahsisi olan vazgeçilmiş kayıtları: listelenmez, "en yeni"ye ve
    /// kolların kayıt sınamalarına girmez; tahsisleri kapsamın kalanından düşülür ve 8. kolda sayılır (6. kol onları siparişi
    /// içeren kayıt olarak <see cref="Details.RecordsContaining"/>'ten görür).</param>
    private static IEnumerable<Evaluation> EvaluateScope(
        List<ExpectationRecord> records, List<ExpectationRecord> abandoned, Details read, DateTimeOffset now, int ttlDays)
    {
        var deliveredAt = records.FindLastIndex(r => r.State == PaymentRequestState.Delivered);
        var unconfirmedAt = records.FindLastIndex(r => r.State == PaymentRequestState.Unconfirmed);
        var delivered = deliveredAt >= 0 ? records[deliveredAt] : null;
        var unconfirmed = unconfirmedAt > deliveredAt ? records[unconfirmedAt] : null;

        var mergedOrSplit = delivered is not null && records.Take(deliveredAt).Any(r =>
            r.State == PaymentRequestState.Delivered && HasContributingOrderOutside(r, delivered, read));
        var lateBackfill = delivered is { Kind: PaymentRequestKind.Lease }
                           && records.Any(r => r.Kind == PaymentRequestKind.Record && r.FinishedAt > delivered.StartedAt);
        // Kişi×kapsamın tahsisli kayıtları vazgeçilmişleri de kapsar (§2.2: toplam kayıt başına değil kişi×kapsam düzeyinde):
        // "Evet"in Unconfirmed iken seçtiği hatırlatma sonra abandoned bitince tahsisi düşseydi ödenmiş borç yeniden açılırdı.
        var allocatedRecords = records.Concat(abandoned).ToList();
        var changedAfterPayment = allocatedRecords.Any(r => CancelledAfterAllocation(r, read));
        var scopeAllocations = allocatedRecords.SelectMany(r => read.Allocations[r.Id]).ToList();
        var newest = records[^1].StartedAt;
        var scopeUnit = ScopeOf(records[0].ScopeKey);
        var scopeRecords = allocatedRecords.Select(r => r.Id).ToList();

        IEnumerable<ExpectationRecord> candidates = mergedOrSplit
            ? records
            : new[] { delivered, unconfirmed }.OfType<ExpectationRecord>();
        foreach (var record in candidates)
        {
            var allocations = mergedOrSplit ? read.Allocations[record.Id].ToList() : scopeAllocations;
            var amounts = AmountsOf(record, read);
            var remaining = PaymentExpectationMath.Remaining(amounts.Effective, allocations);
            var expired = IsExpired(record.StartedAt, now, ttlDays);
            var found = record.Orders.Count > 0 && record.Orders.All(l => read.Orders.ContainsKey(l.OrderId));
            var contributing = record.Orders
                .Select(l => read.Orders.GetValueOrDefault(l.OrderId))
                .OfType<ExpectationOrder>()
                .Where(o => o.Contributes)
                .ToList();
            var hasUnbound = contributing.Any(o => !read.CountsAsBound(o));
            var ordersBound = found && contributing.Count > 0 && !hasUnbound && !allocations.Any(a => a.ReversedAt is null);

            // 7. kol (kümesi değişmiş) ayrı tutulur: yalnız onunla güvenilmez olan tek açık istek varsayılan seçimde seçili
            // gelir (§4.2).
            var setChanged = record.ProductTotal is not null && !amounts.H1;
            var unreliableOtherwise =
                PaymentRequestRules.SessionOf(record.ScopeKey) is null
                || record.Kind == PaymentRequestKind.Record
                || (record.Id == delivered?.Id && lateBackfill)
                || record.NetAmount is null
                || !found
                || (unconfirmed is not null && (record.Id == unconfirmed.Id || record.Id == delivered?.Id))
                || mergedOrSplit
                || record.MembersOutsidePerson
                || HasUnallocatedBinding(record, read)
                || changedAfterPayment;
            var requestedAgain = remaining > 0m && !ordersBound && !expired
                                 && allocations.Any(a => a.ReversedAt is null
                                                         && (a.Kind is PaymentAllocationKind.Payment
                                                             or PaymentAllocationKind.OffBank)
                                                         && a.CreatedAt < newest);

            yield return new Evaluation(
                record, amounts, remaining, expired,
                Unreliable: setChanged || unreliableOtherwise,
                OnlySetChanged: setChanged && !unreliableOtherwise,
                ordersBound, hasUnbound, requestedAgain,
                PaymentRequestRules.SessionOf(record.ScopeKey),
                UnitKey: mergedOrSplit ? RecordUnitPrefix + record.Id.ToString("N") : scopeUnit,
                Paid: allocations
                    .Where(a => a.ReversedAt is null
                                && a.Kind is PaymentAllocationKind.Payment or PaymentAllocationKind.OffBank)
                    .Sum(a => a.Amount),
                UnitRecords: mergedOrSplit ? [record.Id] : scopeRecords);
        }
    }

    /// <summary>
    /// Kaydın tutarları (<see cref="PaymentExpectationMath.Evaluate"/>). Bütün siparişleri iptal edilen kayıt, tutarı
    /// hesaplanamasa da kapanır (Karar 8b; §2.1 "iptalle hiç kalmamış istek açık sayılmaz"): çekirdek boş
    /// <c>PriceAtRequest</c>'li kaydı (S3a öncesi kira, geri alma penceresi) ve siparişli kirasız kaydı hesaplanamayan sayar
    /// (güncel net boş), etkin tutarı istenen tutardır; o tutarla kayıt açık kalır, kira kümesi değiştiği için güvenilmez tek
    /// açık istek olarak "Evet"te seçili gelirdi. İptal edilen sipariş 0 sayılır ve ücret yoktur, yani etkin tutar istekteki
    /// fiyatlardan bağımsız olarak 0'dır; ödenmişse kalan eksidir. Hesaplanan kayıttan farkı: istekte bakiyeden düşülen eksi
    /// kalana yansımaz. Yalnız en az bir sipariş varken ve hepsi sunucuda bulunurken: siparişsiz ya da siparişi bulunmayan kayıt
    /// hesaplanamayan kalır (o siparişin iptal edildiği bilinmez).
    /// </summary>
    private static RecordAmounts AmountsOf(ExpectationRecord record, Details read)
    {
        var amounts = PaymentExpectationMath.Evaluate(record, read.Orders, read.Steps);
        var allCancelled = record.Orders.Count > 0
                           && record.Orders.All(l => read.Orders.TryGetValue(l.OrderId, out var order)
                                                     && order.CancelledAt is not null);
        return amounts.CurrentNet is null && allCancelled ? amounts with { Effective = 0m, Fee = 0m } : amounts;
    }

    /// <summary>İstekten düşen sipariş sayısı (<see cref="RecordFacts.DroppedOrders"/>): kaydın siparişlerinden iptal edilmiş ya da
    /// müşterisi bugün kişinin dışında olanlar. Sunucuda bulunmayan sipariş sayılmaz: iptal edildiği ya da kişiden çıktığı
    /// bilinmez.</summary>
    private static int DroppedOrders(ExpectationRecord record, Details read) =>
        record.Orders.Count(l => read.Orders.TryGetValue(l.OrderId, out var order)
                                 && (order.CancelledAt is not null || !order.InPerson));

    /// <summary>Süresi geçti (Karar 8a): şimdi ≥ istek anı + <paramref name="ttlDays"/> gün; sınır dahil, 0 ya da eksi TTL'de
    /// hepsi geçmiştir.</summary>
    private static bool IsExpired(DateTimeOffset requestedAt, DateTimeOffset now, int ttlDays) =>
        now >= requestedAt.AddDays(ttlDays);

    /// <summary>Birleştir/Ayır: daha eski <paramref name="older"/>'ın en yeni <c>Delivered</c>'ın kümesinde olmayan ve hâlâ
    /// toplama giren (kişiden bağımsız, Karar 8d) siparişi var.</summary>
    private static bool HasContributingOrderOutside(ExpectationRecord older, ExpectationRecord newest, Details read)
    {
        var newestOrders = newest.Orders.Select(l => l.OrderId).ToHashSet();
        return older.Orders.Any(l => !newestOrders.Contains(l.OrderId)
                                     && read.Orders.TryGetValue(l.OrderId, out var order) && order.Contributes);
    }

    /// <summary>Ödemeden sonra değişmiş (§2.1): kaydın geri alınmamış bir tahsisinden sonra (ya da damgasız) siparişi iptal
    /// edilmiş.</summary>
    private static bool CancelledAfterAllocation(ExpectationRecord record, Details read) =>
        read.Allocations[record.Id]
            .Where(a => a.ReversedAt is null)
            .Any(a => record.Orders.Any(l => read.Orders.TryGetValue(l.OrderId, out var order)
                                             && order.CancelledAt is not null
                                             && (order.CancelSetAt is not { } cancelSetAt || cancelSetAt >= a.CreatedAt)));

    /// <summary>
    /// Tahsissiz bağlı sipariş (§2.1): kümesinde, bağı bu kaydı seçmiş canlı bir adımın kurmadığı bağlı sipariş. Adımın kurduğu
    /// bağda adım satırının <c>RecordId</c>'si belirler (boş: kart seçimi, tahsisten sonra kurulsa da sayılır); geri alınmış
    /// onayın adımının kurduğu bağ bağlı sayılmaz. Adımsız bağ damgasızsa ya da bağlandığı anda onu içeren bir kayda (vazgeçilmiş
    /// olsa da) yazılmış geri alınmamış tahsis yoksa tahsissizdir; tahsisten sonra "Elle gir"in kurduğu bağ gerçek "Eksik"tir.
    /// </summary>
    private static bool HasUnallocatedBinding(ExpectationRecord record, Details read)
    {
        foreach (var line in record.Orders)
        {
            if (!read.Orders.TryGetValue(line.OrderId, out var order) || order.ShipmentId is null) continue;
            var setBy = read.SetBy(order);
            if (setBy.Count > 0)
            {
                var live = setBy.Where(s => s.StepLive).ToList();
                if (live.Count > 0 && !live.Any(s => s.RecordId == record.Id)) return true;
                continue;
            }

            if (order.ShipmentSetAt is not { } boundAt) return true;
            var allocatedBefore = read.RecordsContaining(order.Id)
                .Any(r => read.Allocations[r].Any(a => a.ReversedAt is null && a.CreatedAt <= boundAt));
            if (!allocatedBefore) return true;
        }
        return false;
    }

    /// <summary>
    /// §5-6(c)'nin onay anları: liste kuralını geçen <c>session:</c> satırlarının (listenin sınırı dışındaki kapsamlar dahil)
    /// en eski yayın başlangıcından (yayın satırı yoksa alt sınırsız) bu yana kişiye onaylanmış, tahsissiz ödemeler. Her satır
    /// ve kişinin izi kendi başlangıcıyla süzer; tek okuma yeter, çünkü daha geç başlangıcın ödemeleri daha erkeninkinin alt
    /// kümesidir.
    /// </summary>
    private async Task<IReadOnlyList<DateTimeOffset>> UnallocatedApprovalsAsync(
        Guid licenseId, PersonRef person, IReadOnlyList<Evaluation> listable, Details read, CancellationToken ct)
    {
        var starts = listable
            .Select(e => e.Session)
            .OfType<Guid>()
            .Select(read.StreamStart)
            .ToList();
        if (starts.Count == 0) return [];
        var paymentIds = await traces.UnallocatedApprovedAsync(licenseId, person, starts.Min(), ct);
        if (paymentIds.Count == 0) return [];
        return (await db.Payments.AsNoTracking()
                .Where(p => p.LicenseId == licenseId && paymentIds.Contains(p.Id))
                .Select(p => p.ApprovedAt)
                .ToListAsync(ct))
            .OfType<DateTimeOffset>()
            .ToList();
    }

    /// <summary>Kapsamın gruplama anahtarı: <c>session:</c> kapsamı yayının Guid'iyle (aynı yayının harfle ayrılan iki yazımı
    /// tek kapsamdır), öbürleri (<c>cumulative</c>, <c>legacy</c>, <c>legacy:{anahtar}</c>) yazıldığı gibi, ordinal. Kişi×kapsam
    /// biriminin anahtarıdır; tahsis yazıcısının kapsam kümesi de kapsamları bununla karşılaştırır.</summary>
    internal static string ScopeOf(string scopeKey) =>
        PaymentRequestRules.SessionOf(scopeKey) is { } session
            ? PaymentRequestRules.SessionScopePrefix + session.ToString("N")
            : scopeKey;

    /// <summary>Bir kaydın okumadaki değerlendirmesi.</summary>
    /// <param name="Remaining">Kalan; etkin tutar bilinmiyorsa boş.</param>
    /// <param name="Unreliable">Güvenilmezlik kollarından biri tutuyor (sınıf özeti, "Güvenilmezlik").</param>
    /// <param name="OnlySetChanged">Yalnız 7. kolla (kümesi değişmiş) güvenilmez: öbür kolların hiçbiri tutmuyor.</param>
    /// <param name="OrdersBound">Geri alınmamış tahsisi yok ve toplama giren siparişlerinin hepsi bağlı (en az biri varken).</param>
    /// <param name="HasUnboundOrder">Toplama giren bağsız siparişi var.</param>
    /// <param name="RequestedAgain">Açık, süresi geçmemiş, kalanı 0'ın üstünde ve tahsislerinden parası gelmiş biri kapsamın en
    /// yeni isteğinden eski (Karar 8i).</param>
    /// <param name="Session">Kapsamın yayını; <c>session:</c> değilse boş.</param>
    /// <param name="UnitKey">Tahsis birimi (<see cref="AllocationRow.UnitKey"/>): kişi×kapsamda normalleştirilmiş kapsam,
    /// Birleştir/Ayır kapsamında kayda özgü anahtar.</param>
    /// <param name="Paid">Birimin geri alınmamış, parası gelmiş tahsisleri (<c>Payment</c> + <c>OffBank</c>).</param>
    /// <param name="UnitRecords">Kalanı belirleyen tahsislerin kayıtları: kişi×kapsamda kapsamın kayıtları (tahsisli
    /// vazgeçilmişler dahil), Birleştir/Ayır kapsamında kayıt.</param>
    private sealed record Evaluation(
        ExpectationRecord Record,
        RecordAmounts Amounts,
        decimal? Remaining,
        bool Expired,
        bool Unreliable,
        bool OnlySetChanged,
        bool OrdersBound,
        bool HasUnboundOrder,
        bool RequestedAgain,
        Guid? Session,
        string UnitKey,
        decimal Paid,
        IReadOnlyList<Guid> UnitRecords)
    {
        /// <summary>Açık (§2.1): kalanı 0'ın üstünde (ya da bilinmiyor) ve siparişleri bağlı değil; süreden bağımsız.</summary>
        public bool Open => (Remaining is null || Remaining > 0m) && !OrdersBound;

        /// <summary>Liste kuralı (§4.2): kalanı olan ya da süresi geçmemişken bağsız siparişi olan veya kalanı eksi.</summary>
        public bool Listed => Remaining is null || Remaining > 0m || (!Expired && (HasUnboundOrder || Remaining < 0m));

        /// <summary>Uygun beklenti (§4.2): açık, süresi geçmemiş, güvenilir ve <c>session:</c> kapsamlı. Güvenilir kaydın net
        /// tutarı bilinir: kalanı boş değildir.</summary>
        public bool Eligible => Remaining > 0m && !OrdersBound && !Expired && !Unreliable && Session is not null;
    }

    /// <summary>Okunan bir tahsis, salt okunur tahsis satırının alanlarıyla: Id ve ödemesinin banka kaynaklı olup olmadığı
    /// (çekirdeğin girdisi <see cref="ExpectationAllocation"/> onları taşımaz).</summary>
    /// <param name="BankSourced">Ödemesi onaylı ve <c>BankHuman</c> ya da <c>BankAuto</c> (S3b planı Karar 11 a).</param>
    private sealed record StoredAllocation(
        Guid Id,
        Guid ExpectationId,
        PaymentAllocationKind Kind,
        decimal Amount,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ReversedAt,
        bool BankSourced);

    /// <summary>Okumanın anlık görüntüsü: seçilen kapsamların kayıtlarının (tahsisli vazgeçilmişler dahil) siparişleri,
    /// adımları, tahsisleri ve yayınları.</summary>
    private sealed class Details
    {
        private readonly IReadOnlyDictionary<Guid, IReadOnlyList<ExpectationRecordOrder>> _lines;
        private readonly IReadOnlySet<Guid> _membersOutside;
        private readonly IReadOnlyDictionary<Guid, DateTimeOffset> _streams;
        private readonly ILookup<Guid, ExpectationStepOrder> _stepsByOrder;
        private readonly ILookup<Guid, Guid> _recordsByOrder;
        private readonly ILookup<Guid, StoredAllocation> _stored;

        public Details(
            IReadOnlyDictionary<Guid, IReadOnlyList<ExpectationRecordOrder>> lines,
            IReadOnlySet<Guid> membersOutside,
            IReadOnlyDictionary<Guid, ExpectationOrder> orders,
            IReadOnlyList<ExpectationStepOrder> steps,
            IReadOnlyList<StoredAllocation> allocations,
            IReadOnlyDictionary<Guid, DateTimeOffset> streams)
        {
            _lines = lines;
            _membersOutside = membersOutside;
            _streams = streams;
            Orders = orders;
            Steps = steps;
            Allocations = allocations
                .Select(a => new ExpectationAllocation(a.ExpectationId, a.Kind, a.Amount, a.CreatedAt, a.ReversedAt))
                .ToLookup(a => a.ExpectationId);
            _stored = allocations.ToLookup(a => a.ExpectationId);
            _stepsByOrder = steps.ToLookup(s => s.OrderId);
            _recordsByOrder = lines
                .SelectMany(kv => kv.Value.Select(l => (l.OrderId, Record: kv.Key)))
                .ToLookup(x => x.OrderId, x => x.Record);
        }

        /// <summary>Siparişlerin bugünkü hâli; kayıttaki siparişlerden eksik olan sunucuda bulunmayandır.</summary>
        public IReadOnlyDictionary<Guid, ExpectationOrder> Orders { get; }

        /// <summary>Siparişlerin adım satırları (canlı ya da geri alınmış).</summary>
        public IReadOnlyList<ExpectationStepOrder> Steps { get; }

        /// <summary>Kayıt başına tahsisler (geri alınmışlar dahil).</summary>
        public ILookup<Guid, ExpectationAllocation> Allocations { get; }

        /// <summary>Kaydın tahsisleri (geri alınmışlar dahil), Id'leri ve ödemelerinin kaynağıyla.</summary>
        public IEnumerable<StoredAllocation> StoredAllocationsOf(Guid record) => _stored[record];

        public ExpectationRecord Snapshot(PaymentRequestRecord r, PaymentRequestState state, DateTimeOffset? finishedAt) => new(
            r.Id, r.Version, r.Kind, state, r.ScopeKey, r.StartedAt, finishedAt, r.LeaseUntil, r.ProductTotal,
            r.TotalBeforeBalance, r.NetAmount, r.ShippingThresholdAtRequest, r.ShippingFeeAtRequest, r.RecipientPaysAtRequest,
            _lines.GetValueOrDefault(r.Id, []), _membersOutside.Contains(r.Id));

        /// <summary>Yayının başlangıcı; yayın satırı yoksa alt sınır yok.</summary>
        public DateTimeOffset StreamStart(Guid session) =>
            _streams.TryGetValue(session, out var startedAt) ? startedAt : DateTimeOffset.MinValue;

        /// <summary>Siparişi içeren kayıtlar (okunan kapsamlarda, tahsisli vazgeçilmişler dahil).</summary>
        public IEnumerable<Guid> RecordsContaining(Guid orderId) => _recordsByOrder[orderId];

        /// <summary>Siparişin bugünkü bağını kuran adım satırları: adımın bağı siparişinkiyle aynı dosya ve damga (§4.6.5'in
        /// eşitliği).</summary>
        public List<ExpectationStepOrder> SetBy(ExpectationOrder order) =>
            _stepsByOrder[order.Id]
                .Where(s => s.BoundShipmentId == order.ShipmentId
                            && s.BoundSetAt is not null
                            && s.BoundSetAt == order.ShipmentSetAt)
                .ToList();

        /// <summary>Siparişin kargo bağı sayılır mı (§2.1 "Siparişleri bağlı istek"): bağı yoksa hayır; bağını yalnız geri
        /// alınmış onayın adımı kurduysa (kargoya verilmiş dosya, mod Off) hayır, yoksa ödenmemiş borç kaybolurdu; canlı adımın
        /// ya da adımsız ("Elle gir", başka bilgisayar) bağ evet.</summary>
        public bool CountsAsBound(ExpectationOrder order)
        {
            if (order.ShipmentId is null) return false;
            var setBy = SetBy(order);
            return setBy.Count == 0 || setBy.Any(s => s.StepLive);
        }
    }
}
