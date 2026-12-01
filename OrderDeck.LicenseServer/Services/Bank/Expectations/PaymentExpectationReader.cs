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
    IReadOnlyList<PickedExpectation> RulePick);

/// <summary>
/// Kişinin istek kayıtlarından beklentiler, kalanlar, "Evet" listesi ve havaleye göre varsayılan seçim (banka havalesi spec'i
/// 2026-10-10 §2.1, §4.2, §5-5; S3a planı Görev 6-7, Karar 7-9). Beklenti ödeme isteği kaydından türetilir, ayrı tablo yoktur;
/// tutarları saf çekirdek hesaplar (<see cref="PaymentExpectationMath"/>), bu sınıf veritabanını okuyup anlık görüntüyü kurar.
/// Salt okunur: izlemesiz okur, yazmaz, kilit almaz; çağıranın bağlamına izlenen satır bırakmaz.
/// <para><b>Tahsisi ilk S3b, adımı S3d yazar.</b> S3a'da prod'da tahsis ve kargo adımı yoktur: kalan etkin tutardır, bağlar
/// "Elle gir"indir; tahsisli ve adımlı kollar testlerde tohumlanır.</para>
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

    /// <summary>
    /// Kişinin beklentileri, havaleye göre tutar kuralı, varsayılan seçim, güncel borç ve <c>OrderSetReliable</c> (sınıf
    /// özeti).
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="canonicalCustomerId">Kişinin bir asıl kaydı (çağıran çözer; kopya değil).</param>
    /// <param name="payment">Havalenin tutarı: tutar kuralı, varsayılan seçim ve <c>OrderSetReliable</c> buna göre.</param>
    /// <param name="now">Okuma anı: etkin hâl, süre ve canlı kira buna göre.</param>
    /// <param name="ct">İptal.</param>
    public async Task<PersonExpectations> ReadAsync(
        Guid licenseId, Guid canonicalCustomerId, decimal payment, DateTimeOffset now, CancellationToken ct)
    {
        var person = await PersonAsync(licenseId, canonicalCustomerId, ct);
        var records = await RecordsOfAsync(licenseId, person, ct);
        var liveLease = records.Any(r => r.State == PaymentRequestState.Sending
                                         && !PaymentRequestRules.IsExpiredLease(r.State, r.LeaseUntil, now));
        var ttlDays = bank.Value.ExpectationTtlDays;

        // Listelenebilir kayıtlar (etkin hâli Delivered ya da Unconfirmed) kapsamlarına göre, istek anı sırasıyla; kapsamlar en
        // yeni isteklerine göre en yeniden eskiye. Liste en yeni MaxScopes kapsamdır (Karar 8j). Kişinin bayrakları bu sınırı
        // tanımaz (sık yayında süre 20'den çok kapsamı kapsar); sınırın dışından yalnız en yeni isteğinin süresi geçmemiş
        // kapsamlar okunur: bayrak yalnız açık ve süresi geçmemiş kayıtta sayılır, en yeni isteği geçmiş kapsamın her kaydı da
        // geçmiştir.
        var scopes = records
            .Select(r => (Record: r, Effective: PaymentRequestRules.EffectiveState(
                r.State, r.LeaseUntil, r.StartedAt, r.FinishedAt, now)))
            .Where(x => x.Effective.State is PaymentRequestState.Delivered or PaymentRequestState.Unconfirmed)
            .GroupBy(x => ScopeOf(x.Record.ScopeKey), StringComparer.Ordinal)
            .Select(g => g.OrderBy(x => x.Record.StartedAt).ThenBy(x => x.Record.Id).ToList())
            .OrderByDescending(g => g[^1].Record.StartedAt)
            .ThenByDescending(g => g[^1].Record.Id)
            .Where((g, i) => i < MaxScopes || !IsExpired(g[^1].Record.StartedAt, now, ttlDays))
            .ToList();
        if (scopes.Count == 0) return NoRequests(person, liveLease);
        var inList = scopes.Take(MaxScopes).SelectMany(s => s.Select(x => x.Record.Id)).ToHashSet();

        // Tahsisli vazgeçilmiş kayıtlar (RecordsOfAsync vazgeçilmişlerden yalnız onları getirir) beklenti değildir, kapsamlara
        // girmez; okunan kapsamlarınkiler siparişleri ve tahsisleriyle okunur, tahsisleri kişi×kapsamın tahsisleridir.
        var abandoned = records
            .Where(r => r.State == PaymentRequestState.Abandoned)
            .ToLookup(r => ScopeOf(r.ScopeKey), StringComparer.Ordinal);
        IEnumerable<PaymentRequestRecord> AbandonedWith(PaymentRequestRecord record) => abandoned[ScopeOf(record.ScopeKey)];

        // Liste kuralını geçen değerlendirmeler, okunan bütün kapsamlardan; satırlar yalnız listedeki kapsamlardan.
        var read = await ReadDetailsAsync(
            licenseId, person,
            scopes.SelectMany(s => s.Select(x => x.Record).Concat(AbandonedWith(s[0].Record))).ToList(), ct);
        var listable = scopes
            .SelectMany(scope => EvaluateScope(
                scope.Select(x => read.Snapshot(x.Record, x.Effective.State, x.Effective.FinishedAt)).ToList(),
                AbandonedWith(scope[0].Record).Select(r => read.Snapshot(r, r.State, r.FinishedAt)).ToList(),
                read, now, ttlDays))
            .Where(e => e.Listed)
            .OrderBy(e => e.Record.StartedAt)
            .ThenBy(e => e.Record.Id)
            .ToList();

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
            rulePick);
    }

    /// <summary>Okunacak kapsamı olmayan kişi: satır, bayrak ve seçim yok; uygun beklenti olmadığı için tutar kuralı
    /// <c>NoExpectation</c>, boş seçimin borcu 0, <c>OrderSetReliable</c> <c>false</c>.</summary>
    private static PersonExpectations NoRequests(PersonRef person, bool liveLease) =>
        new(person, [], liveLease, AnyOpenUnreliable: false, RequestedAgainAfterPayment: false, UnallocatedSinceStream: false,
            AmountRuleOutcome.NoExpectation, SingleRemaining: null, Chosen: [], CurrentDebt: 0m, OrderSetReliable: false,
            RulePick: []);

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

    /// <summary>Kişi: asıl kaydın grubu (silinmişler dahil, kopyalar hariç); grupsuzsa yalnız kayıt.</summary>
    private async Task<PersonRef> PersonAsync(Guid licenseId, Guid canonicalCustomerId, CancellationToken ct)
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
        var lookup = await people.WithCopiesAsync(
            licenseId, person.Members.Select(m => m.ToString("N")).Order(StringComparer.Ordinal).ToList(), ct);
        var lookupSet = lookup.ToHashSet(StringComparer.Ordinal);
        var recordIds = (await db.PaymentRequestMembers.AsNoTracking()
                .Where(m => m.LicenseId == licenseId && lookup.Contains(m.WpfCustomerId))
                .Select(m => new { m.RecordId, m.WpfCustomerId })
                .ToListAsync(ct))
            .Where(m => lookupSet.Contains(m.WpfCustomerId))
            .Select(m => m.RecordId)
            .Distinct()
            .ToList();
        if (recordIds.Count == 0) return [];
        return await db.PaymentRequestRecords.AsNoTracking()
            .Where(r => r.LicenseId == licenseId && recordIds.Contains(r.Id)
                        && (r.State != PaymentRequestState.Abandoned
                            || db.PaymentExpectationAllocations.Any(a => a.LicenseId == licenseId
                                                                         && a.ExpectationId == r.Id
                                                                         && a.ReversedAt == null)))
            .ToListAsync(ct);
    }

    /// <summary>Seçilen kapsamların kayıtlarının (tahsisli vazgeçilmişler dahil) siparişleri, üyeleri, adım siparişleri,
    /// tahsisleri ve yayınları.</summary>
    private async Task<Details> ReadDetailsAsync(
        Guid licenseId, PersonRef person, IReadOnlyList<PaymentRequestRecord> records, CancellationToken ct)
    {
        var recordIds = records.Select(r => r.Id).ToList();
        var lines = await db.PaymentRequestRecordOrders.AsNoTracking()
            .Where(o => recordIds.Contains(o.RecordId))
            .Select(o => new { o.RecordId, o.OrderId, o.PriceAtRequest })
            .ToListAsync(ct);
        var members = await db.PaymentRequestMembers.AsNoTracking()
            .Where(m => recordIds.Contains(m.RecordId))
            .Select(m => new { m.RecordId, m.WpfCustomerId })
            .ToListAsync(ct);
        var orderIds = lines.Select(l => l.OrderId).Distinct().ToList();
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.Id))
            .ToListAsync(ct);
        var steps = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && orderIds.Contains(s.OrderId))
            .Select(s => new { s.OrderId, s.RecordId, s.PriceAtApproval, s.BoundShipmentId, s.BoundSetAt, s.Step.State })
            .ToListAsync(ct);
        var allocations = await db.PaymentExpectationAllocations.AsNoTracking()
            .Where(a => a.LicenseId == licenseId && recordIds.Contains(a.ExpectationId))
            .Select(a => new ExpectationAllocation(a.ExpectationId, a.Kind, a.Amount, a.CreatedAt, a.ReversedAt))
            .ToListAsync(ct);
        var sessions = records.Select(r => PaymentRequestRules.SessionOf(r.ScopeKey)).OfType<Guid>().Distinct().ToList();
        var streams = await db.StreamSessions.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && sessions.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.StartedAt, ct);

        // Siparişin müşterisi ve kaydın üyeleri asıl kayda tek çözümle: kopyanın Id'siyle saklanmış olabilirler.
        var canonical = await ids.CanonicalHexOfAsync(
            licenseId, orders.Select(o => o.CustomerId).Concat(members.Select(m => m.WpfCustomerId)), ct);

        return new Details(
            lines.GroupBy(l => l.RecordId).ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ExpectationRecordOrder>)g
                    .Select(l => new ExpectationRecordOrder(l.OrderId, l.PriceAtRequest))
                    .ToList()),
            members
                .Where(m => !PaymentPersonKey.TryParseGuid(canonical[m.WpfCustomerId], out var id)
                            || !person.Members.Contains(id))
                .Select(m => m.RecordId)
                .ToHashSet(),
            orders.ToDictionary(o => o.Id, o => new ExpectationOrder(
                o.Id,
                o.Price,
                Contributes: PaymentRequestRules.Contributes(o),
                InPerson: PaymentRequestRules.IsMemberCustomer(canonical[o.CustomerId], person.Members, NoRawMembers),
                o.CancelledAt,
                o.CancelSetAt,
                o.ShipmentId,
                o.ShipmentSetAt)),
            steps
                .Select(s => new ExpectationStepOrder(
                    s.OrderId, s.RecordId, s.PriceAtApproval, s.BoundShipmentId, s.BoundSetAt,
                    StepLive: s.State is not (PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed)))
                .ToList(),
            allocations,
            streams);
    }

    /// <summary>
    /// Bir kapsamın değerlendirilen kayıtları (sınıf özeti, "Liste" ve "Güvenilmezlik"); listelenip listelenmeyeceğine
    /// çağıran <see cref="Evaluation.Listed"/> ile bakar.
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
                PaymentRequestRules.SessionOf(record.ScopeKey));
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
    /// tek kapsamdır), öbürleri (<c>cumulative</c>, <c>legacy</c>, <c>legacy:{anahtar}</c>) yazıldığı gibi, ordinal.</summary>
    private static string ScopeOf(string scopeKey) =>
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
        Guid? Session)
    {
        /// <summary>Açık (§2.1): kalanı 0'ın üstünde (ya da bilinmiyor) ve siparişleri bağlı değil; süreden bağımsız.</summary>
        public bool Open => (Remaining is null || Remaining > 0m) && !OrdersBound;

        /// <summary>Liste kuralı (§4.2): kalanı olan ya da süresi geçmemişken bağsız siparişi olan veya kalanı eksi.</summary>
        public bool Listed => Remaining is null || Remaining > 0m || (!Expired && (HasUnboundOrder || Remaining < 0m));

        /// <summary>Uygun beklenti (§4.2): açık, süresi geçmemiş, güvenilir ve <c>session:</c> kapsamlı. Güvenilir kaydın net
        /// tutarı bilinir: kalanı boş değildir.</summary>
        public bool Eligible => Remaining > 0m && !OrdersBound && !Expired && !Unreliable && Session is not null;
    }

    /// <summary>Okumanın anlık görüntüsü: seçilen kapsamların kayıtlarının (tahsisli vazgeçilmişler dahil) siparişleri,
    /// adımları, tahsisleri ve yayınları.</summary>
    private sealed class Details
    {
        private readonly IReadOnlyDictionary<Guid, IReadOnlyList<ExpectationRecordOrder>> _lines;
        private readonly IReadOnlySet<Guid> _membersOutside;
        private readonly IReadOnlyDictionary<Guid, DateTimeOffset> _streams;
        private readonly ILookup<Guid, ExpectationStepOrder> _stepsByOrder;
        private readonly ILookup<Guid, Guid> _recordsByOrder;

        public Details(
            IReadOnlyDictionary<Guid, IReadOnlyList<ExpectationRecordOrder>> lines,
            IReadOnlySet<Guid> membersOutside,
            IReadOnlyDictionary<Guid, ExpectationOrder> orders,
            IReadOnlyList<ExpectationStepOrder> steps,
            IReadOnlyList<ExpectationAllocation> allocations,
            IReadOnlyDictionary<Guid, DateTimeOffset> streams)
        {
            _lines = lines;
            _membersOutside = membersOutside;
            _streams = streams;
            Orders = orders;
            Steps = steps;
            Allocations = allocations.ToLookup(a => a.ExpectationId);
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
