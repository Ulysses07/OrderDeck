using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.ShopperLinking;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Gap çözümünün seçimi (<see cref="PaymentMatchReconciler.PlanGapAsync"/>; bağdaştırıcının sınıf özeti, "Plan ve bağ"): hareketin
/// çözeceği açık gap ve dekontu.
/// </summary>
/// <param name="GapId">Açık gap.</param>
/// <param name="PaymentId">Gap'in onaylı dekontu.</param>
/// <param name="PayerName">Dekontun gönderen adı (doğrulanmış bağ koşulunun ikinci kolu).</param>
/// <param name="ReceiptCustomerId">Dekontun müşterisi, bağlantıdan kanıt kuralıyla çözülmüş (<see cref="ShopperCustomerResolver"/>).</param>
public sealed record GapPlan(Guid GapId, Guid PaymentId, string PayerName, Guid ReceiptCustomerId);

/// <summary>Onay bağdaştırmasının seçimi (<see cref="PaymentMatchReconciler.PlanApprovalAsync"/>; bağdaştırıcının sınıf özeti, "Plan ve
/// bağ"; S3b planı Görev 11): dekontun müşterisi ve aday hareketleri.</summary>
/// <param name="ReceiptCustomerId">Dekontun müşterisi, bağlantıdan kanıt kuralıyla çözülmüş (<see cref="ShopperCustomerResolver"/>).</param>
/// <param name="Candidates">Dekontun aday hareketleri, onaydaki kuralla (tek aday bağlanır; yoksa ya da birden çoksa gölge yolu gap
/// yazar).</param>
public sealed record ApprovalPlan(Guid ReceiptCustomerId, IReadOnlyList<BankTransaction> Candidates);

/// <summary>"Evet"in IBAN çifti (<see cref="PaymentMatchReconciler.ConfirmIbanAsync"/>; tasarım §2.5, S3b planı Karar 2).</summary>
/// <param name="Taught">Çift eklendi ya da yükseltildi: özet geçerli IBAN'dan, hareket dışlanmamış. Yanlışsa hiçbir şey yazılmadı,
/// karar işaretlenmedi; çağıran <see cref="BankIbanState"/>'e dokunmaz (<c>Disputed</c> yeni bir <c>BankConfirm</c>'e dek kalır).</param>
/// <param name="MemoryId">Eklenen ya da yükseltilen çift (olayın <c>memoryId</c>'si); öğretmediyse null.</param>
/// <param name="PriorSource">Yükseltilen çiftin önceki kaynağı (olayın <c>learnedFrom</c>'u, yalnız denetim izi); yeni çiftte ve
/// öğretmediyse null.</param>
/// <param name="Learned">Yeni çift eklendi; yanlışsa var olan çift yükseltildi (ya da öğretilmedi).</param>
/// <param name="PersonCount">Özetin sayılan bağlarının kişi sayısı (<see cref="IbanBondPersons"/>), kendi kişisi dahil (yeni çift
/// okumada yoktur), kaynağa bakılmadan: iki ya da daha çoksa çağıran <c>Shared</c> yazar. Öğretmediyse 0.</param>
public sealed record IbanConfirmOutcome(bool Taught, Guid? MemoryId, IbanMemorySource? PriorSource, bool Learned, int PersonCount);

/// <summary>
/// İnsan kararını gölge önerisine bağlar (spec §6). Aday = aynı lisans, gelen, tutar eşit,
/// ±2 gün, henüz bir dekonta bağlanmamış, başka bir kişiye karar verilmemiş ve eşleştiricinin dışlamadığı
/// (<see cref="PaymentMatcher.IsExcluded"/>: POS tahsilatı vb. müşteri havalesi değildir). Tek aday → bağla; çoklu → gönderen
/// adının tüm tokenları açıklamada geçen TEK aday; hâlâ çoklu/yok → PaymentMatchGap. Ret hiçbir şey yapmaz. Elle eşleme
/// dışlanan kodlu hareketi de kabul eder: admin'in açık kararıdır. Onun karşı IBAN'ını ise öğretmez: POS mutabakatının
/// karşı IBAN'ı (varsa) genellikle üye iş yeri havuz hesabıdır, müşterinin değil.
/// <para><b>Onay IBAN'ı yalnız doğrulanmış bağdan öğretir</b>: öneri dekontun müşterisini (kişi düzeyi satırda kişisini; aşağıda
/// "Kişi düzeyi karşılaştırma") gösteriyorsa ya da gönderen
/// adının (≥3 harfli) tüm token'ları hareketin açıklamasında geçiyorsa. Tek aday bağı yalnız tutar ve zamana dayanabilir;
/// sabit fiyatlı satışta aynı tutarlı başka bir müşterinin havalesi tek aday kalabilir (dekontun kendi havalesi henüz
/// çekilmemiş, ya da gap'e ilk gelen aynı tutarlı havale). O bağdan öğrenilen IBAN iki müşterinin hafızasını takas eder
/// ve admin kaldırana dek sonraki havalelere yanlış öneri üretirdi. Doğrulanmamış bağ yine kurulur ve karşılaştırılır
/// (ölçüm), yalnız öğretmez; günlüğe yalnız kimlikler yazılır. Onay işinin gecikmesi
/// (<see cref="PaymentMatchReconcileJob.ApprovalDelay"/>) bu tek adayların çoğunu baştan önler.</para>
/// <para><b>Bir insan kararı ötekini ezmez.</b> Başka kişiye elle verilmiş hareket onayda aday değildir; aynı kişiye (dekontun
/// satırı ya da kişinin öbür satırı; aşağıda "Kişi düzeyi karşılaştırma") verilmişse dekont satıra yalnız iliştirilir, kararın
/// durumu, müşterisi ve anı korunur. Kararın kilidi <see cref="PaymentMatch.DecidedAt"/>'tir,
/// müşteri değil: KVKK silmesi kararın müşterisini boşaltır, anını ve sonucunu ölçüm için bırakır
/// (<see cref="BankSubjectScrub.MatchForCustomer"/>); o satır da başka bir kişinin kararıdır, kimsenin dekontuna aday olmaz
/// (yoksa silinen kişinin havalesi başka müşterinin ödemesi sayılırdı). Elle eşleme yalnız karara bağlanmamış
/// (<see cref="PaymentMatch.DecidedAt"/> ve <see cref="PaymentMatch.PaymentId"/> boş) harekete verilir; yeniden karar önce
/// kaldırmadan geçer. Kaldırma, hareketin öğrettiği hafıza satırını SİLER; başka havalenin öğrettiği bağı tazelemişse bağın
/// süresini kalan doğrulamalara geri çeker, kalan yoksa bağı imha kaydıyla siler (<see cref="RewindIbanConfirmationAsync"/>);
/// öneriyi yeniden hesaplar. Kimlikler admin formundan gelir: bu kural serviste uygulanır.</para>
/// <para><b>Kaldırma dekontu ölçümden düşürmez.</b> Dekonta bağlı satırın kaldırılmasında dekont açık gap'e döner, aynı
/// SaveChanges'te: gap'i varsa (gap çözümüyle bağlanmışsa) yeniden açılır, yoksa (onayda bağlanmışsa)
/// <see cref="PaymentMatchGapReason.UnlinkedByAdmin"/> gap'i yazılır (<see cref="ReturnPaymentsToGapsAsync"/>; hesap reddi de
/// bunu kullanır). Bu kural olmasaydı dekont ne bağlı ne gap kümesinde kalırdı, çözülmüş gap de bağı kalkmış hareketi gösterirdi. Kaldırılan hareketle gap çözümü koşulmaz (yalnız eşleştirici yeniden
/// hesaplar): admin'in kaldırdığı bağ kendiliğinden geri gelmez.</para>
/// <para>Sonradan gelen hareket açık gap'i ancak dekontun aday seçimi yeniden koşulduğunda TEK aday kendisiyse çözer
/// (spec §3 ResolvedBankTransactionId). Onaydaki belirsizlik sürüyorsa (iki aday hâlâ bağsız) ya da aynı tutarlı birden
/// çok hareket geldiyse gap açık kalır: belirsizlik tahminle çözülmez.</para>
/// <para><b>Durdurulmuş bağlantı (KVKK K-6).</b> Lisansın bağlantısı eşleştirmeye kapalıysa
/// (<see cref="ObifinConnectionService.MatchingActive"/> yanlış: Disabled ya da yerel verisi silinmiş) onay bağdaştırması ve gap
/// çözümü hiçbir şey yazmaz, elle eşleme <see cref="MatchingStoppedMessage"/> fırlatır: saklı hareket işlenmez, IBAN öğrenilmez,
/// LastConfirmedAt tazelenmez, verisi silinmiş bağlantıda gap birikmez. Bağlantısı hiç olmayan lisans bugünkü gibi. Kaldırma
/// açık kalır (bağ siler), ama ardından yeniden hesap koşmaz: saklı hareketin açıklamasından ve IBAN hafızasından yeni öneri
/// yazmak durdurulmuş bağlantının verisini işlemek olurdu. Satır öneri yok kalır, <see cref="UnmatchAsync"/> false döner. Silinen
/// bağdan türeyen karar katmanı önerilerinin boşalması (aşağıda, "Karar katmanı kilidi") durdurulmuş bağlantıda da koşar: yalnız
/// türemiş veriyi boşaltır, hiçbir şey öğretmez ve saklı veriden öneri yazmaz (K-6'nın yasakladığı öğrenmedir).</para>
/// <para><see cref="BankHasher"/> istemez: yalnız harekette ve hafızada saklı hash'leri karşılaştırır.</para>
/// <para><b>Eşzamanlılık.</b> <see cref="PaymentMatch.UpdatedAt"/> eşzamanlılık jetonudur; her kayıtta DbContext ilerletir. Bir
/// işlem okuduğu satır kaydetmeden önce değiştiyse (DbUpdateConcurrencyException: eşleştiricinin yeniden hesabı, başka bir
/// insan kararı), seçtiği aday seçimle satırın izlenerek okunması arasında dekonta ya da başka kişinin kararına bağlandıysa
/// (bayat seçim; jeton bu pencereyi görmez) ya da tekil bir indekse takıldıysa (DbUpdateException: aynı dekont iki harekete —
/// filtreli PaymentId indeksi —, aynı dekonta ikinci gap, aynı satıra aynı IBAN'ın ikinci çifti — geniş tekil
/// <c>(LicenseId, IbanHash, WpfCustomerId)</c>) denemenin izi atılır ve işlem BİR kez baştan koşar:
/// başındaki "zaten bağlı / gap var / hafıza var" denetimleri eşzamanlı yazanın sonucunu görür, yani indeks ihlali "zaten
/// bağlı" olarak sessizce sonuçlanır. İkinci çakışmada vazgeçilir: iş yolları (<see cref="ReconcileApprovalAsync"/>,
/// <see cref="TryResolveGapAsync"/>) uyarı loglar, admin yolları (<see cref="ManualMatchAsync"/>,
/// <see cref="UnmatchAsync"/>) admin'e gösterilebilir <see cref="ObifinValidationException"/> fırlatır. Kaldırma yeniden
/// denemede kendini ancak taze satırdaki insan kararı (dekont bağı, müşteri, karar anı) ilk denemenin gördüğüyle aynıysa
/// yeniden uygular; değiştiyse (ör. arada dekont onayı satıra dekontu ekledi) <see cref="ConflictMessage"/> fırlatır:
/// admin'in görmediği bir bağı ya da kararı kaldırmaz.</para>
/// <para><b>Kaldırmanın ardından yeniden hesap denemenin parçası değildir.</b> Kaldırma kaydedildikten SONRA, yeniden denenen
/// denemenin dışında koşar. Düşerse (iptal, eşleştiricinin iki çakışması, DB hatası) kaldırma geri alınmaz ve başarılıdır:
/// günlüğe hareket kimliği, istisna türü ve yığın izi yazılır, <see cref="UnmatchAsync"/> false döner. Satır insan kararsız,
/// öneri yok durumunda kalır; öneri alanlarını kaldırma durumla birlikte boşaltmıştır (eşleştiricinin hiç yazmadığı "öneri yok
/// + eski öneri" karışımı sonraki dekont bağını ya da elle eşlemeyi bayat öneriye göre sınıflandırırdı). IBAN desteği
/// (<see cref="PaymentMatch.SupportedByIbanMemory"/>) de öneri alanıdır, boşalır. Sürüm (<see cref="PaymentMatch.MatcherVersion"/>)
/// kalır: satırın son hesabının üreticisidir, kaldırma yeniden hesap değildir; boşaltılsaydı yeniden hesabı koşmayan satır (bu yol
/// ya da durdurulmuş bağlantı) ölçümde kişi düzeyi bloktan eski bloğa "öneri yok" olarak geçerdi (S2b planı Karar 2). Telafi taraması
/// satırı olan hareketi yalnız IBAN hafızası değiştiyse yeniden hesapladığı için öneri çoğunlukla kendiliğinden yeniden
/// üretilmez, admin satırı yine elle eşleyebilir.
/// Yeniden hesap denemenin içinde olsaydı kaydedilmiş kaldırma yeniden denenip "çakışma" diye raporlanır, iptal de sayfanın
/// audit'ini düşürürdü.</para>
/// <para>Düşen deneme izleyicide iz bırakmaz (bu üç tablonun izlenen satırları ve denemenin eklediği imha kaydı ayrılır):
/// kapsamın sonraki SaveChanges'i onu yeniden denemez. Hareketler izlenmeden okunur.</para>
/// <para><b>IBAN hafızası eski havalelere de uygulanır.</b> Eşleştirici hafızayı yalnız hesap anında okur. Elle eşleme YENİ bir
/// bağ yazınca ya da kaldırma bir bağı silince (öğretilmiş satır ya da süre geri çekmesinin silmesi), aynı lisans ve IBAN
/// özetinin kararsız satırları hafızanın güncel haliyle yeniden hesaplanır (<see cref="ReevaluateUndecidedAsync"/>; karar
/// katmanındaki satırlar yeniden hesaplanmaz, kaldırmanın sildiği bağdan türeyen önerileri kaldırmanın kaydında boşalır: aşağıda,
/// "Karar katmanı kilidi"). Elle eşleme
/// var olan bağı TAZELEYİNCE yalnız bağdan önce hesaplanmış kararsız satırlar (satırın jetonu bağın oluşturulmasından eski):
/// bağ değişmez, ondan sonra hesaplananlar onu zaten gördü; bağ dekont onayıyla öğrenildiyse ya da bu kuraldan önce kurulduysa
/// öncekiler taramayı beklemesin. Kararsız: öneri ya da öneri yok, karar anı ve dekont boş, karar katmanında değil (aşağıda);
/// açıklaması silinmemiş, dışlanmamış;
/// pencere <see cref="ReevaluationSince"/> (taramanınkinden ve eşleşmeyen açıklamanın saklama süresinden bir gün içeride: saklama
/// işi açıklamayı jetonu ilerletmeden siler, sınırdaki satırın yeniden hesabı onunla çakışmasız yarışırdı). Özeti KVKK Ö-7
/// kesmesinden önce çekilmiş satır (HashValid=false) da hedeftir: geçerli bir bağın özetine eşitlik aynı tam IBAN demektir; öneri
/// alır, öğretmez. Sonuç yalnız öneridir: karar, dekont ya da yeni bağ yazılmaz (zincirleme öğrenme yok, öğrenme yalnız insan
/// kararından; Faz 1 gölge mod). Açıklamadaki kullanıcı adı başka müşteriyi gösteriyorsa eşleştiricinin kuralı geçerlidir: öneri
/// yok. Kanıt <see cref="PaymentMatcher.ReevaluationEvidenceSuffix"/> ekini taşır (Faz 2 ölçümü bu satırların dekont kararlarını
/// eşikten ayırır, <see cref="PaymentMatchMetrics"/>). Kararın kaydından SONRA, denemenin dışında koşar (kaldırmanın yeniden
/// hesabıyla aynı kalıp); düşerse karar geri alınmaz (<see cref="ManualMatchResult.ReevaluationFailed"/>). Tetik başına en çok
/// <see cref="MaxReevaluationsPerTrigger"/> satır. Telafisi, dekont onayı yollarının bağları ve düzeltmeden önceki kararların
/// geriye dönük doldurması <see cref="BankMatchSweepJob"/>'ın 2. aşamasıdır. KVKK K-6: durdurulmuş bağlantıda koşmaz.</para>
/// <para><b>Karar katmanı kilidi (tasarım §2.4).</b> <see cref="PaymentMatch.Decision"/> ≠ None satırın önerisi yayıncının önündeki
/// sorudur; hiçbir arka plan yolu ona dokunmaz. Kilit beş yerdedir, üçü bağdaştırıcıda: dekont adaylarının <c>taken</c> kümesi (onay
/// bağdaştırması ve gap çözümü ona bağ kurmaz, dekont gap'e düşer), bağlamanın bayat seçim denetimi (seçimden sonra karar katmanına
/// giren aday: yeniden deneme onu <c>taken</c> ile eler) ve aynı IBAN'ın yeniden değerlendirmesi: seçimi onu almaz,
/// <see cref="ReevaluateUndecidedAsync"/> da onu yeniden değerlendirilmiş saymaz (eşleştirici kilitli satırı dokunmadan döndürür,
/// durumu kararsız kalır). Öbür ikisi eşleştiricinin yeniden hesabı (<see cref="PaymentMatcher"/>) ve telafi taramasının 2. aşamasıdır
/// (<see cref="BankMatchSweepJob"/>). Seçimler kilitli satırı baştan eler: eşleştirici ona yine dokunmazdı, ama seçilen satır tetiğin
/// ve koşunun kotasında yer kaplardı. S2b'de prod'da böyle satır yoktur (okuyucu önce: satırı S3a yazar); tasarım §3'ün
/// <c>Unmatched → Awaiting</c> yeniden değerlendirmesi S3a'da ayrı yoldan gelir. Elle eşleme ve kaldırma admin eylemidir, arka plan
/// kilidinin dışındadır; karar katmanındaki satırı ise hiçbir şey yazmadan <see cref="DecisionLayerMessage"/> ile reddeder (tasarım
/// §4.4, S3a planı Karar 12). Red karar anından ve dekont bağından bağımsızdır: karar anı boş soru elle eşlenseydi karar katmanının
/// dışından karara bağlanır, kaldırılsaydı öneri boşalır, soru önerisiz kalırdı. Değerlendirilmemiş (None) satır bayraktan ve
/// pencereden bağımsız bugünkü gibi elle eşlenir ve kaldırılır (bayrak kapalıyken o havaleler yalnız buradan yönetilir); pencerede
/// elle eşleneni değerlendirme kendi dalıyla karar katmanına alır, karar ve öğrettiği bağ kalır
/// (<see cref="BankPaymentDecisionService"/>). Kaldırmadan sonraki yeniden hesap eşleştiricinin kilidine tabidir: kaldırmanın
/// kaydından sonra satırı değerlendirme karar katmanına alırsa eşleştirici ona dokunmaz (değerlendirmenin hesabı kalır),
/// <see cref="UnmatchAsync"/> yine true döner. Kaldırma bir IBAN bağını sildiyse (öğretilmiş satır ya da süre geri çekmesinin silmesi)
/// o bağdan türeyen karar katmanı önerileri ise kaldırmanın kaydında, aynı SaveChanges'te boşalır (son inceleme bulgusu C2; kontrolcü
/// kararı: tasarım §3'ün dördüncü istisnasına yönetici kaldırması da girer, yalnız karar katmanı satırları; metni <c>docs(bank)</c>
/// işinde): kayıttan sonraki yeniden hesap kilitli satıra dokunmaz, öneri kalsaydı bayat ekranın "Evet"i silinen bağın kişisine yanlış
/// bir banka ödemesi yazardı. Kural karar servisinin geri almasınınkidir (<see cref="BankSubjectScrub.RewoundBondProposalsAsync"/>,
/// KVKK silmesinin öneri kuralı, yalnız önerili satırlar): özetin kaldırılan hareket dışındaki karar katmanı satırlarında önerilen
/// kişinin kalan bağı yoksa soruda öneri boşalır, nedenler önerisiz alt kümeye iner, revizyon +1 (bayat "Evet" 409 <c>stale</c>);
/// kararlı satırda yalnız öneri, IBAN desteği ve kanıt boşalır; kişi başka bir bağla destekleniyorsa öneri kalır. Süzgeç sorgudadır:
/// kararsız satır bugünkü yolda kalır (kayıttan sonraki yeniden hesap yalnız penceresindekini alır; yukarıda, "IBAN hafızası eski
/// havalelere de uygulanır"), kural ona yazmaz; prod'da karar katmanı satırı yok, canlı veri değişmez: bağ silen kaldırmaya özet
/// başına yalnız süzgeçli satır okuması eklenir (<c>(LicenseId, Decision)</c> indeksinde aranabilir; önerili satır yoksa kalan bağlar
/// okunmaz). Durdurulmuş bağlantıda da koşar (yukarıda, "Durdurulmuş bağlantı"). Eşzamanlı değerlendirmeye karşı kalan pencere
/// <see cref="BankSubjectScrub.RewoundBondProposalsAsync"/>'te belgeli (kaldırma karar kilidini almaz).</para>
/// <para><b>Kişi düzeyi karşılaştırma (tasarım §2.4; S2b).</b> Önerinin dekontun ya da elle eşlemenin müşterisini gösterip
/// göstermediği satırın sürümüne bağlıdır (<see cref="PaymentMatch.MatcherVersion"/>, <see cref="SameProposalPersonAsync"/>): kişi
/// düzeyi eşleştiricinin satırında (<see cref="PaymentMatcher.PersonLevelVersion"/>) aynı kişi yeter
/// (<see cref="PaymentMatcher.SamePersonAsync"/>), boş sürümlü satırda aynı satır gerekir. Kişi düzeyi öneri satır düzeyinde
/// karşılaştırılsaydı IG satırına önerilen havalenin TT satırından gelen dekontu Contradicted sayılır, v2'nin çelişkisi sahte şişer,
/// IBAN da öğrenilmezdi; kural eski satıra uygulansaydı eski ölçüm bloğu deploy anında anlam değiştirirdi. Karşılaştırmayı onay
/// bağdaştırmasının durumu ve doğrulanmış bağ koşulu, elle eşlemenin durumu ve aynı IBAN'ın yeniden değerlendirme sayacı kullanır.
/// Kişi <c>GroupId</c>'dir; WPF onu doğrulanmamış kayıt formu telefonuyla da birleştirir. Yanlış grupta yalnız tutar ve zamana
/// dayanan tek aday bağı da doğrulanmış sayılır, havalenin IBAN'ı dekontun satırına (başka bir insanın) öğrenilir; bağ satıra
/// yazıldığı için Ayır onu geri almaz, kaldırma siler (S2b planı Karar 4; sahip kararı, PR gövdesi).
/// <see cref="LearnIbanAsync"/>'in çelişkisi kişi düzeyindedir (aşağıda, "IBAN çifti satır başınadır"). Dekont adaylarının
/// <c>taken</c> kümesi, bayat seçim denetimi ve iliştirme de kişi düzeyindedir (S3b planı Görev 4;
/// <see cref="DecidedForOtherPersonAsync"/>): karşılaştırılan öneri değil elle kararın müşterisidir, satırın sürümüne bakılmaz.
/// Aynı kişinin öbür satırına elle verilmiş havale dekontun adayıdır (satır düzeyinde başkasının kararı sayılır, aday olmazdı):
/// tek aday kalır ya da ad daraltması onu seçerse dekont ona yalnız iliştirilir, gap açılmaz. Bedeli: pencerede aynı tutarlı bağsız
/// ikinci bir havale varsa ve ad daraltması ikisini ayıramıyorsa dekont <see cref="PaymentMatchGapReason.AmbiguousCandidates"/>
/// gap'ine düşer, gap çözümü de bu belirsizlikte bağ kurmaz; satır düzeyinde o havale tek aday kalır, dekont ona bağlanırdı
/// (havale başka bir müşterinin olabilir: temkinli yön, açık gap sayısı bu durumda artar).</para>
/// <para><b>IBAN çifti satır başınadır, çelişki kişi düzeyindedir (tasarım §2.4, §2.5; S3b planı Karar 1-3).</b> Dar tekil
/// <c>(LicenseId, IbanHash)</c> S3b göçüyle düştü; tekil olan geniş indekstir, çift (özet, satır)'dır. Gölge öğrenme
/// (<see cref="LearnIbanAsync"/>: dekont bağdaştırması, gap çözümü, elle eşleme) bu satırın çiftini tazeler; çifti yoksa özetin sayılan
/// bağları (<see cref="IbanBondPersons"/>, eşleştiricinin IBAN kümesinin kuralı) yalnız bu kişideyse ya da hiç yoksa bu satıra çift
/// yazar: aynı kişinin öbür satırının çifti çelişki değildir, yanına bu satırınki doğar (kişinin aynı özette birden çok çifti olur;
/// öneri satırı <see cref="PaymentMatcher"/>'da). Sayılmayan bağ (geçici ya da silinmiş kopyada, silinmiş asıl kayıtta) da engel
/// değildir. Başka kişinin sayılan bağı <see cref="ManualMatchIbanOutcome.ConflictOtherCustomer"/>'dır: gölge ikinci kişiye bağ
/// öğretmez (tasarım §2.5'in <c>Shared</c>'i IBAN "iki farklı kişi için onaylanınca" yazılır; gölge bağı ilk onay sayılmaz, §16-3).
/// "Evet" (<see cref="ConfirmIbanAsync"/>) başka kişinin çiftine bakmadan öğretir; kişi sayımı aynı kuraldır. K-6
/// (<see cref="RewindIbanConfirmationAsync"/>'in araması, <see cref="RemainingConfirmationsAsync"/>) satır düzeyinde kalır: çifti o
/// satıra verilmiş kararlar doğrular; kişi düzeyi sayım öbür satırın kararlarıyla çifti yaşatırdı (geç silme). Eşzamanlı iki gölge
/// öğrenme iki kişiye çift yazabilir (oku-sonra-ekle; RCSI'da kilitsiz okuma öbürünü görmez): bilinen kalıntı, sonucu fazladan soru.
/// Aynı satıra eşzamanlı iki öğrenme ise geniş tekilde çarpışır; yeniden deneme çifti bulup tazeler.</para>
/// <para><b>Dekontun müşterisi bağlantıdan kanıt kuralıyla çözülür</b> (tasarım §2.5; <see cref="ShopperCustomerResolver"/>): kopyada
/// kalmış bağlantı asıl kayda, birleştirilmiş geçici kopyadaki bağlantı yalnız shopper'ın telefonu asıl kaydı kanıtlıyorsa; kanıtsızsa
/// müşteri bilinmez. Onay bağdaştırması ve gap çözümü o zaman "bağ yok" yolundadır: gap yazılmaz, o shopper'ın açık gap'i bu yoldan
/// çözülmez (S2b planı Karar 9). Kopya Id'siyle karşılaştırılsaydı doğru öneri Contradicted sayılır, karar ve bağ kopyaya
/// yazılırdı.</para>
/// <para><b>Plan ve bağ (S3a).</b> Gap çözümü "planla" ve "bağla" diye ayrılır. <see cref="PlanGapAsync"/> seçimi yazmadan verir
/// (<see cref="GapPlan"/>); <see cref="ConfirmsAsync"/> kurulacak bağın doğrulanmış olup olmadığını öğretme kuralıyla söyler,
/// <see cref="ExistingLinkVerifiedAsync"/> önceden kurulmuş bağınkini (durum, dekontun gönderen adı ya da hareketin son elle eşleme
/// denetimi; tasarım §3, §4.4); <see cref="LinkVerifiedAsync"/> doğrulanmış bağı verilen izlenen satıra yazar, kaydetmez. Plan/bağ
/// ayrımı karar katmanı içindir (S3a planı Görev 10-11): değerlendirme bağı kararla aynı SaveChanges'te kurar. Değerlendirmenin gap
/// planı dalı (S3a planı Karar 4(6)) yöneticinin bağ kaldırdığı harekete doğrulanmış bağ kurmaz (<see cref="AdminUnlinkedAsync"/>):
/// admin'in kaldırdığı bağ karar katmanında da kendiliğinden geri gelmez ("Kaldırma dekontu ölçümden düşürmez"). Gölge yolu aynı kalır:
/// <see cref="TryResolveGapAsync"/> plan, bağ (<see cref="LinkAsync"/>), gap kapanışı ve kayıttır. Onay bağdaştırması da aynı ayrımla
/// (tasarım §4.4; S3b planı Görev 11, Karar 12): <see cref="PlanApprovalAsync"/> seçimi yazmadan verir (<see cref="ApprovalPlan"/>),
/// <see cref="AttachVerifiedAsync"/> doğrulanmış bağı verilen izlenen satıra yazar (<see cref="LinkAsync"/>'in yazımı, gap'siz), kaydetmez.
/// <c>enabled</c> lisansta <c>Since</c>'ten yeni tek adayı karar servisi (<see cref="BankPaymentDecisionService.ReconcileReceiptAsync"/>)
/// kararla aynı kayıtta kapatır: doğrulanmış bağda (ya da aynı kişiye elle karar verilmiş <c>None</c> satırda) bağ ve
/// <c>ClosedByReceipt</c>, doğrulanmamış ya da yöneticinin kaldırdığı adayda bağ yok, dekont gap'e düşer. Öbür hâllerde gölge yolu
/// (<see cref="ReconcileApprovalAsync"/>: plan, bağ ya da gap, kayıt) bugünkü gibidir; taramanın 1b'sinin "önceden dekonta bağlanmış
/// <c>None</c> satır" dalı bayrak kapalıyken kurulmuş bağlar ve onay işinin iki plan okuması arasındaki yarışının kalıntısı (karar
/// servisinin sınıf özeti, "Bilinen kalıntı") için yedek kalır.</para>
/// <para>Günlüğe açıklama, ad ya da IBAN yazılmaz; yalnız kimlikler.</para>
/// </summary>
public sealed class PaymentMatchReconciler
{
    public static readonly TimeSpan CandidateWindow = TimeSpan.FromDays(2);

    /// <summary>
    /// <paramref name="at"/>'in ±<see cref="CandidateWindow"/> aday penceresinin sınırları (dahil), UTC'de
    /// <see cref="DateTimeOffset.MinValue"/> ve <see cref="DateTimeOffset.MaxValue"/>'ya kırpılmış. Dekontun ödeme anı takvimin ucunda
    /// olabilir (shopper ucu geçmiş tarihi reddetmez, WPF senkronu anı olduğu gibi yazar): <c>an ± pencere</c> taşınca
    /// <see cref="ArgumentOutOfRangeException"/> atar, dekont onayı 500 dönerdi (inceleme bulgusu). Normal anda sınırlar aynı anlardır,
    /// yalnız ofsetleri UTC'dir (sorgular anı karşılaştırır). <see cref="CandidateWindow"/> ile tarih aritmetiği yapan her yer bunu
    /// kullanır.
    /// </summary>
    public static (DateTimeOffset Start, DateTimeOffset End) CandidateWindowBounds(DateTimeOffset at)
    {
        var ticks = at.UtcTicks;
        var window = CandidateWindow.Ticks;
        var start = ticks - DateTimeOffset.MinValue.UtcTicks < window
            ? DateTimeOffset.MinValue
            : new DateTimeOffset(ticks - window, TimeSpan.Zero);
        var end = DateTimeOffset.MaxValue.UtcTicks - ticks < window
            ? DateTimeOffset.MaxValue
            : new DateTimeOffset(ticks + window, TimeSpan.Zero);
        return (start, end);
    }

    /// <summary>Bir elle eşlemenin ya da kaldırmanın yeniden değerlendirdiği en çok satır; kalanını telafi taraması yapar.</summary>
    public const int MaxReevaluationsPerTrigger = 100;

    /// <summary>Yeniden değerlendirme penceresinin eşleşmeyen açıklamanın saklama sınırına bıraktığı pay (gün;
    /// <see cref="ReevaluationSince"/>).</summary>
    public const int ReevaluationRetentionMarginDays = 1;

    /// <summary>Admin yolunda ikinci çakışmanın mesajı.</summary>
    public const string ConflictMessage = "Eşleşme bu sırada başka bir işlemle değişti; sayfayı yenileyip yeniden deneyin.";

    /// <summary>Karara bağlanmış harekete elle eşleme denendi: yeniden karar önce kaldırmadan geçer.</summary>
    public const string AlreadyDecidedMessage = "Bu hareket zaten bir karara bağlı; önce kaldırın.";

    /// <summary>Karar katmanındaki satıra (<see cref="PaymentMatch.Decision"/> ≠ None) elle eşleme ya da kaldırma denendi (sınıf
    /// özeti, "Karar katmanı kilidi"; tasarım §4.4, S3a planı Karar 12): satır panelden ve WPF'ten yönetilir. Karar anından ve dekont
    /// bağından bağımsızdır, <see cref="AlreadyDecidedMessage"/>'tan önce sınanır; yeniden denemede arada karar katmanına giren satır da
    /// <see cref="ConflictMessage"/> değil bununla reddedilir.</summary>
    public const string DecisionLayerMessage = "Bu hareket karar katmanında; panelden yönetin.";

    /// <summary>Durdurulmuş ya da yerel verisi silinmiş bağlantıda elle eşleme (KVKK K-6).</summary>
    public const string MatchingStoppedMessage =
        "Bu lisansın banka bağlantısı durdurulmuş; durdurulmuş bağlantının verisi eşleştirilmez (KVKK). Önce Etkinleştir.";

    private readonly LicenseDbContext _db;
    private readonly BankOptions _bank;
    private readonly ILogger<PaymentMatchReconciler> _log;
    public PaymentMatcher Matcher { get; }

    public PaymentMatchReconciler(LicenseDbContext db, PaymentMatcher matcher, IOptions<BankOptions> bank,
        ILogger<PaymentMatchReconciler> log)
    { _db = db; Matcher = matcher; _bank = bank.Value; _log = log; }

    /// <summary>Sink ve telafi taramasının ortak yolu: öneriyi yazar, sonra hareketle açık gap'i çözmeyi dener. İki yol da
    /// bunu çağırmalı; yoksa taramanın eşleştirdiği hareket bekleyen gap'i hiç çözmez.</summary>
    public async Task MatchAndResolveGapAsync(BankTransaction tx, CancellationToken ct)
    {
        await Matcher.MatchAsync(tx, ct);
        await TryResolveGapAsync(tx, ct);
    }

    /// <summary>Onay bağdaştırmasının gölge yolu (sınıf özeti, "Plan ve bağ"): plan (<see cref="PlanApprovalAsync"/>), tek adayda bağ
    /// (<see cref="LinkAsync"/>), aday yoksa ya da birden çoksa gap; kayıt. Dekont onayının işi, hâl karar servisinin <c>enabled</c>
    /// dalının değilse koşar (<see cref="PaymentMatchReconcileJob"/>; dal yazamazsa bu yol koşmaz, iş yeniden denenir).</summary>
    public async Task ReconcileApprovalAsync(Payment payment, CancellationToken ct)
    {
        if (!await RetryOnceAsync(() => ReconcileApprovalOnceAsync(payment, ct), ct))
            _log.LogWarning("Gölge bağdaştırma: ödeme {PaymentId} iki denemede de eşzamanlı bir yazıyla çakıştı; vazgeçildi",
                payment.Id);
    }

    /// <summary>Onay bağdaştırmasının seçimi, yazmadan (sınıf özeti, "Plan ve bağ"; S3b planı Görev 11): bağlantı eşleştirmeye kapalı
    /// değil, dekontun müşterisi çözülüyor, dekont zaten bağlı değil ve gap'i yok; değilse null. Bağlı: bir harekete bağlanmış
    /// (<see cref="Payment.BankTransactionId"/> dolu: "Evet"le onaylanmış dekont, banka satırı) ya da bir eşleşme satırı onu taşıyor
    /// (gölge bağ, dekont onayının kapattığı soru, "Bu dekontun havalesi"). Adaylar onaydaki kuralla (<see cref="CandidatesAsync"/>),
    /// sayısına bakılmadan döner. Okumalar izlenmez ve veritabanınındır. Gölge yolu (<see cref="ReconcileApprovalAsync"/>) ve karar
    /// servisinin <c>enabled</c> dalı (<see cref="BankPaymentDecisionService.ReconcileReceiptAsync"/>) aynı seçimi kullanır: ikisi
    /// ayrışamaz.</summary>
    public async Task<ApprovalPlan?> PlanApprovalAsync(Payment payment, CancellationToken ct)
    {
        // KVKK K-6: durdurulmuş ya da yerel verisi silinmiş bağlantıda saklı hareket işlenmez; verisi silinmiş bağlantıda her onay
        // yeni bir gap yazardı (sınıf özeti). Bağlantısız lisans (null) bugünkü gibi.
        if (await ObifinConnectionService.MatchingStateAsync(_db, payment.LicenseId, ct) == false) return null;
        var wpfCustomerId = await ResolveWpfCustomerAsync(payment.ShopperId, payment.LicenseId, ct);
        if (wpfCustomerId is null)
        {
            _log.LogInformation("Reconcile: shopper→WPF müşteri bağı yok (ödeme {PaymentId})", payment.Id);
            return null;
        }
        // İdempotent: iş yeniden koşsa da, eşzamanlı bir koşu (ya da gap çözümü) kazanmış olsa da ikinci satır yazılmaz.
        if (payment.BankTransactionId is not null
            || await _db.PaymentMatchGaps.AnyAsync(g => g.PaymentId == payment.Id, ct)
            || await _db.PaymentMatches.AnyAsync(m => m.PaymentId == payment.Id, ct))
        {
            _log.LogDebug("Reconcile: ödeme {PaymentId} zaten bağlı ya da gap'i var", payment.Id);
            return null;
        }
        return new ApprovalPlan(wpfCustomerId.Value, await CandidatesAsync(payment.LicenseId, payment.Amount, payment.PaidAt,
            payment.PayerName, wpfCustomerId.Value, ct));
    }

    /// <summary>Gap çözümünün seçimi, yazmadan (sınıf özeti, "Plan ve bağ"; <see cref="TryResolveGapAsync"/>'in seçimi): hareket
    /// dışlanmamış, bağlantı eşleştirmeye kapalı değil, hareket bir dekonta bağlanmamış, pencerede TEK açık gap var, dekontun müşterisi
    /// çözülüyor ve dekontun aday seçimi onaydaki kuralla yeniden koşunca TEK aday bu hareket; değilse null. Okumalar izlenmez ve
    /// veritabanınındır: çağıranın izleyicide bekleyen (kaydedilmemiş) yazısı görünmez, ör. aynı kayıtta gap'e döndürülen dekont.
    /// Doğrulanmış bağ koşulu (<see cref="ConfirmsAsync"/>) seçimin parçası değildir: gölge yolu doğrulanmamış bağı da kurar (yalnız
    /// öğretmez).</summary>
    public async Task<GapPlan?> PlanGapAsync(BankTransaction tx, CancellationToken ct)
    {
        // Giden, sıfır tutarlı ya da dışlanan kodlu (POS tahsilatı vb.) hareket hiçbir dekontun adayı değildir.
        if (Matcher.IsExcluded(tx)) return null;
        // KVKK K-6: durdurulmuş ya da yerel verisi silinmiş bağlantının hareketi gap çözmez (sınıf özeti).
        if (await ObifinConnectionService.MatchingStateAsync(_db, tx.LicenseId, ct) == false) return null;
        if (await _db.PaymentMatches.AnyAsync(m => m.BankTransactionId == tx.Id && m.PaymentId != null, ct)) return null;
        var (windowStart, windowEnd) = CandidateWindowBounds(tx.OccurredAt);
        // Bağlı ödemenin açık gap'i (iki eşzamanlı bağdaştırmanın biri gap, biri bağ yazdıysa) aday değildir: onu ikinci bir
        // harekete bağlamak filtreli PaymentId indeksine takılırdı.
        var open = await (from g in _db.PaymentMatchGaps
                          join p in _db.Payments on g.PaymentId equals p.Id
                          where g.LicenseId == tx.LicenseId && g.ResolvedAt == null && p.Status == PaymentStatus.Approved
                                && p.Amount == tx.Amount && p.PaidAt >= windowStart && p.PaidAt <= windowEnd
                                && !_db.PaymentMatches.Any(m => m.PaymentId == p.Id)
                          select new { GapId = g.Id, PaymentId = p.Id, p.ShopperId, p.LicenseId, p.Amount, p.PaidAt, p.PayerName })
            .ToListAsync(ct);
        // Pencerede birden çok açık gap: hareketin hangi dekonta ait olduğu tahmin edilmez.
        if (open.Count != 1) return null;
        var pending = open[0];
        var wpfCustomerId = await ResolveWpfCustomerAsync(pending.ShopperId, pending.LicenseId, ct);
        if (wpfCustomerId is null) return null;
        // Dekontun aday seçimi onaydaki kuralla yeniden koşar; hareket TEK aday değilse gap açık kalır. AmbiguousCandidates'in
        // adayları hâlâ bağsızsa gerçek hareket büyük olasılıkla onlardan biridir; aynı tutarlı iki geç hareketten ilk
        // işleneni seçmek de tahmin olurdu.
        var candidates = await CandidatesAsync(pending.LicenseId, pending.Amount, pending.PaidAt, pending.PayerName,
            wpfCustomerId.Value, ct);
        if (candidates.Count != 1 || candidates[0].Id != tx.Id) return null;
        return new GapPlan(pending.GapId, pending.PaymentId, pending.PayerName, wpfCustomerId.Value);
    }

    /// <summary>Dekontla kurulacak bağ doğrulanmış mı (sınıf özeti, "Onay IBAN'ı yalnız doğrulanmış bağdan öğretir"; tasarım §4.4):
    /// satırın önerisi dekontun müşterisini gösteriyor (sürümüne göre aynı kişi ya da aynı satır, <see cref="SameProposalPersonAsync"/>)
    /// ya da gönderen adının (≥3 harfli) bütün token'ları hareketin açıklamasında geçiyor. Satır kaydedilmemiş olabilir (değerlendirmenin
    /// hesabı, <see cref="PaymentMatcher.Apply"/>); yazmaz.</summary>
    public async Task<bool> ConfirmsAsync(PaymentMatch row, BankTransaction tx, Guid receiptCustomer, string? payerName, CancellationToken ct)
        => VerifiedLink(await SameProposalPersonAsync(row, receiptCustomer, ct), payerName, tx);

    /// <summary>Satırın var olan dekont bağı doğrulanmış mı (tasarım §3 "önceden dekonta bağlanmış None satır", §4.4; S3a planı Karar
    /// 4(4)): satır <see cref="PaymentMatchStatus.ConfirmedByHuman"/>, dekontun gönderen adı açıklamada geçiyor ya da dekont yönetici
    /// elle eşlemesine iliştirilmiş: hareketin en yeni elle eşleme ya da kaldırma denetimi (<see cref="AuditEvents.BankMatchManual"/>,
    /// <see cref="AuditEvents.BankMatchUnmatch"/>; hedefi hareket) elle eşleme. <see cref="LinkAsync"/> kararlı satıra yalnız aynı
    /// kişinin (satırın ya da kişinin öbür satırının) dekontunu iliştirir (Karar 12; S3b planı Görev 4). Aynı anlı iki denetimde
    /// kaldırma önde sayılır: belirsizlik doğrulama değildir.
    /// Dekontu olmayan satırda yanlış. Yazmaz.</summary>
    public async Task<bool> ExistingLinkVerifiedAsync(PaymentMatch row, BankTransaction tx, CancellationToken ct)
    {
        if (row.PaymentId is not { } paymentId) return false;
        if (row.Status == PaymentMatchStatus.ConfirmedByHuman) return true;
        var payerName = await _db.Payments.AsNoTracking()
            .Where(p => p.Id == paymentId && p.LicenseId == row.LicenseId)
            .Select(p => p.PayerName).FirstOrDefaultAsync(ct);
        if (NamesPayer(PayerTokens(payerName), tx.Description)) return true;
        return await LatestLinkAuditAsync(tx.Id, ct) == AuditEvents.BankMatchManual;
    }

    /// <summary>Yöneticinin bu hareketteki son eylemi kaldırma mı (elle karar ya da dekont bağı; sınıf özeti, "Kaldırma dekontu
    /// ölçümden düşürmez": admin'in kaldırdığı bağ kendiliğinden geri gelmez): hareketin en yeni elle eşleme ya da kaldırma denetimi
    /// (<see cref="AuditEvents.BankMatchManual"/>, <see cref="AuditEvents.BankMatchUnmatch"/>; hedefi hareket) kaldırma. Denetim yoksa
    /// ya da en yenisi elle eşlemeyse yanlış; aynı anlı iki denetimde kaldırma önde (<see cref="ExistingLinkVerifiedAsync"/>'in kuralı).
    /// Banka Eşleştirme sayfası kaldırma denetimini her kaldırmada yazar; denetim kaldırılanın dekont bağı mı dekontsuz elle karar mı
    /// olduğunu taşımaz, ikisinde de doğru. Karar katmanının gap planı dalı (<see cref="BankPaymentDecisionService"/>; S3a planı Karar
    /// 4(6)) bununla yöneticinin bağ kaldırdığı harekete doğrulanmış bağ kurmaz. Gölge yolda kaldırılan hareketle gap çözümü normalde
    /// bir daha koşmaz (sink hareketi bir kez alır, taramanın 1. aşaması satırı olan hareketi seçmez); karar katmanında ise taramanın
    /// 1b'si hareketin <c>None</c> satırını yeniden değerlendirir. Bilinen kalıntılar: sayfa denetimi kaldırmadan SONRA ayrı kayıtla
    /// yazar, kaldırmanın commit'i ile denetim arasındaki pencerede ve denetimi yazılamamış kaldırmada yanlış döner; 1b hareketi
    /// seçtikten sonra bayrak kapanırsa hareket gölge yola düşer, oradaki gap çözümü bu denetime bakmaz ve bağı geri kurabilir. Yazmaz,
    /// izlemez.</summary>
    public async Task<bool> AdminUnlinkedAsync(BankTransaction tx, CancellationToken ct)
        => await LatestLinkAuditAsync(tx.Id, ct) == AuditEvents.BankMatchUnmatch;

    /// <summary>Hareketin en yeni elle eşleme ya da kaldırma denetiminin türü (<see cref="AuditEvents.BankMatchManual"/> ya da
    /// <see cref="AuditEvents.BankMatchUnmatch"/>), yoksa null; <see cref="ExistingLinkVerifiedAsync"/> ve <see cref="AdminUnlinkedAsync"/>
    /// aynı kuralla okur. Hedef Banka Eşleştirme sayfasının yazdığı biçimde (Guid'in varsayılan biçimi); (TargetType, TargetId) indeksli.
    /// Eşit anda <see cref="AuditEvents.BankMatchUnmatch"/> azalan sırada önde gelir. İzlemez.</summary>
    private async Task<string?> LatestLinkAuditAsync(Guid transactionId, CancellationToken ct)
    {
        var target = transactionId.ToString();
        return await _db.AuditLogs.AsNoTracking()
            .Where(a => a.TargetType == AuditTargets.BankTransaction && a.TargetId == target
                        && (a.EventType == AuditEvents.BankMatchManual || a.EventType == AuditEvents.BankMatchUnmatch))
            .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.EventType)
            .Select(a => a.EventType).FirstOrDefaultAsync(ct);
    }

    /// <summary>Doğrulanmış tek aday bağını verilen izlenen satıra kurar (sınıf özeti, "Plan ve bağ"; S3a planı Karar 4(6)): dekont,
    /// gerçek müşteri (dekontunki), karar anı ve öneriyle karşılaştırmanın durumu (<see cref="LinkAsync"/>'in kuralı); IBAN
    /// <see cref="LearnIbanAsync"/>'in kuralıyla öğretilir ya da bağ tazelenir (<see cref="IbanMemorySource.HumanApproval"/>; özetsiz,
    /// geçersiz özetli hareket ve başka kişinin sayılan bağı öğretmez); gap çözülür. Kaydetmez: çağıranın tek SaveChanges'i satırı,
    /// gap'i ve bağı kararla birlikte yazar. Bağın doğrulanmışlığını (<see cref="ConfirmsAsync"/>) çağıran sınar; satırın karar katmanı
    /// alanlarına dokunmaz.</summary>
    public async Task LinkVerifiedAsync(PaymentMatch row, BankTransaction tx, GapPlan plan, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        row.PaymentId = plan.PaymentId; row.UpdatedAt = now;
        row.ActualWpfCustomerId = plan.ReceiptCustomerId; row.DecidedAt = now;
        (row.Status, _) = await HumanStatusAsync(row, plan.ReceiptCustomerId, ct);
        await LearnIbanAsync(row, tx, plan.ReceiptCustomerId, IbanMemorySource.HumanApproval, ct);
        var gap = await _db.PaymentMatchGaps.FirstAsync(g => g.Id == plan.GapId, ct);
        gap.ResolvedBankTransactionId = tx.Id; gap.ResolvedAt = now;
    }

    /// <summary>Onay bağdaştırmasının doğrulanmış bağını verilen izlenen satıra yazar (sınıf özeti, "Plan ve bağ"; S3b planı Görev 11,
    /// Karar 12): <see cref="LinkAsync"/>'in yazımı, gap'siz (onay bağdaştırmasının dekontunun gap'i yoktur, <see cref="PlanApprovalAsync"/>).
    /// Dekont bağlanır. Satırda aynı kişiye elle verilmiş karar varsa (gerçek müşteri dolu) dekont yalnız iliştirilir: kararın durumu,
    /// müşterisi, anı ve IBAN işareti admin'inki kalır, IBAN'ı elle eşleme kararın satırına zaten öğretti. Yoksa gerçek müşteri dekontunki,
    /// karar anı, öneriyle karşılaştırmanın durumu (<see cref="HumanStatusAsync"/>) ve IBAN <see cref="LearnIbanAsync"/>'in kuralıyla
    /// (<see cref="IbanMemorySource.HumanApproval"/>; özetsiz, geçersiz özetli hareket ve başka kişinin sayılan bağı öğretmez). Bağın
    /// doğrulanmışlığını ve adayın hâlâ seçilebilir olduğunu çağıran sınar; satırın karar katmanı alanlarına dokunmaz, kaydetmez.</summary>
    public async Task AttachVerifiedAsync(PaymentMatch row, BankTransaction tx, Guid paymentId, Guid receiptCustomer,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        row.PaymentId = paymentId; row.UpdatedAt = now;
        if (row.ActualWpfCustomerId is not null) return;
        row.ActualWpfCustomerId = receiptCustomer; row.DecidedAt = now;
        (row.Status, _) = await HumanStatusAsync(row, receiptCustomer, ct);
        await LearnIbanAsync(row, tx, receiptCustomer, IbanMemorySource.HumanApproval, ct);
    }

    /// <summary>Yeni gelen hareket: aynı tutar ±2 gün, tek AÇIK gap → bağla ve gap'i çöz. Çoklu → bekle.</summary>
    public async Task TryResolveGapAsync(BankTransaction tx, CancellationToken ct)
    {
        if (!await RetryOnceAsync(() => TryResolveGapOnceAsync(tx, ct), ct))
            _log.LogWarning("Gölge bağdaştırma: hareket {TransactionId} ile gap çözümü iki denemede de eşzamanlı bir yazıyla "
                + "çakıştı; vazgeçildi", tx.Id);
    }

    /// <returns>Hareketin IBAN'ının öğrenilip öğrenilmediği; öğrenildiyse aynı IBAN'ın yeniden değerlendirilen kararsız
    /// satırları (sınıf özeti, "IBAN hafızası eski havalelere de uygulanır").</returns>
    /// <exception cref="ObifinValidationException">Hareket ya da müşteri bu lisansta yok; satır karar katmanında
    /// (<see cref="DecisionLayerMessage"/>); ya da iki denemede de çakışma. Yeniden değerlendirme düşerse fırlatılmaz: karar
    /// kaydedildi.</exception>
    public async Task<ManualMatchResult> ManualMatchAsync(Guid licenseId, Guid transactionId, Guid wpfCustomerId, CancellationToken ct)
    {
        var attempt = new ManualMatchAttempt();
        if (!await RetryOnceAsync(() => ManualMatchOnceAsync(licenseId, transactionId, wpfCustomerId, attempt, ct), ct))
            throw new ObifinValidationException(ConflictMessage);
        // Atanmamış sonuç sessizce "öğrenildi" sayılıp yeniden değerlendirme tetiklemesin.
        var outcome = attempt.Outcome
            ?? throw new InvalidOperationException("Elle eşleme kaydedildi ama IBAN sonucu atanmadı.");
        // Karar kaydedildi. Yeni bağ ve tazelenen bağ tetikler; tazelemede yalnız bağdan önce hesaplanmışlar (sınıf özeti).
        if (outcome is not (ManualMatchIbanOutcome.Learned or ManualMatchIbanOutcome.Refreshed) || attempt.IbanHash is not { } hash)
            return new ManualMatchResult(outcome);
        var r = await TryReevaluateSameIbanAsync(licenseId, hash, transactionId, wpfCustomerId,
            onlyComputedBeforeBond: outcome == ManualMatchIbanOutcome.Refreshed, ct);
        return r is null
            ? new ManualMatchResult(outcome, ReevaluationFailed: true)
            : new ManualMatchResult(outcome, r.Reevaluated, r.ProposedToCustomer, r.More);
    }

    /// <param name="actor">Kaldırma IBAN bağını silerse (<see cref="RewindIbanConfirmationAsync"/>) imha kaydının yapanı: yönetici
    /// sayfası <c>DataDestruction.ActorOf(User)</c> geçirir (KVKK Ö-14; kim yaptığı 24 ayda budanan denetim satırına kalmasın).
    /// Boşsa <see cref="DataDestruction.AdminActor"/>.</param>
    /// <returns>true: öneri yeniden hesaplandı (ya da hareketin satırı yoktu; kaldırmanın kaydından sonra karar katmanına giren
    /// satırda eşleştirici satıra dokunmadan döner, yine true: sınıf özeti, "Karar katmanı kilidi"); false: kaldırma kaydedildi,
    /// öneri yeniden hesaplanmadı — hesap düştü ya da bağlantı eşleştirmeye kapalı (sınıf özeti). Kaldırma bir IBAN bağını sildiyse o
    /// bağdan türeyen karar katmanı önerileri kaldırmanın kaydında boşalır (sınıf özeti, "Karar katmanı kilidi"). Aynı özetin kararsız
    /// satırlarından yalnız yeniden hesap penceresindekiler (<see cref="ReevaluationSince"/>) tetiğin kotasıyla
    /// (<see cref="MaxReevaluationsPerTrigger"/>) kayıttan sonra yeniden hesaplanır; pencere dışındakinin silinen bağdan türeyen önerisi
    /// kalır (sınıf özeti, "IBAN hafızası eski havalelere de uygulanır"). Bu yeniden hesabın düşmesi dönüşü değiştirmez: telafi
    /// taramasının 2. aşaması tamamlar, o da aynı pencereyle sınırlıdır.</returns>
    /// <exception cref="ObifinValidationException">Hareket bu lisansta yok; satır karar katmanında (<see cref="DecisionLayerMessage"/>,
    /// yeniden denemede de); iki denemede de çakışma; ya da yeniden denemede satırın insan kararı ilk denemenin gördüğünden farklı.
    /// Kaldırma kaydedildiyse fırlatılmaz.</exception>
    public async Task<bool> UnmatchAsync(Guid licenseId, Guid transactionId, CancellationToken ct, string? actor = null)
    {
        var attempts = new UnmatchAttempts();
        var by = string.IsNullOrWhiteSpace(actor) ? DataDestruction.AdminActor : actor;
        if (!await RetryOnceAsync(() => UnmatchOnceAsync(licenseId, transactionId, by, attempts, ct), ct))
            throw new ObifinValidationException(ConflictMessage);
        var recomputed = attempts.Recompute is not { } tx || await RecomputeAfterUnmatchAsync(licenseId, tx, ct);
        // Kaldırma bir bağı sildiyse aynı özetin kararsız satırlarından yalnız yeniden hesap penceresindekiler (ReevaluationSince),
        // tetiğin kotasıyla yeniden hesaplanır (sınıf özeti; karar katmanındakiler kaldırmanın kaydında boşaldı); pencere dışındakinin
        // silinen bağdan türeyen önerisi kalır. Durdurulmuş bağlantıda koşmaz; düşerse telafi taramasının 2. aşaması ("iban-memory"
        // kanıtlı, bağı olmayan satır) tamamlar, o da aynı pencereyle sınırlı.
        foreach (var hash in attempts.DeletedBonds)
            await TryReevaluateSameIbanAsync(licenseId, hash, transactionId, null, onlyComputedBeforeBond: false, ct);
        return recomputed;
    }

    /// <summary>Kaldırılan hareketin önerisini yeniden hesaplar (sınıf özeti, "Kaldırmanın ardından yeniden hesap denemenin
    /// parçası değildir").</summary>
    private async Task<bool> RecomputeAfterUnmatchAsync(Guid licenseId, BankTransaction tx, CancellationToken ct)
    {
        // Kaldırma kaydedildi. Yalnız eşleştirici: gap çözümü bu hareketle koşsaydı az önce kaldırılan bağı hemen geri kurardı.
        try
        {
            // KVKK K-6: durdurulmuş ya da yerel verisi silinmiş bağlantıda yeniden hesap koşmaz (sınıf özeti). Denetim de
            // denemenin içinde: düşerse kaldırma yine başarılıdır.
            if (await ObifinConnectionService.MatchingStateAsync(_db, licenseId, ct) == false)
            {
                _log.LogInformation("Gölge bağdaştırma: hareket {TransactionId} eşlemesi kaldırıldı; bağlantı eşleştirmeye kapalı, "
                    + "öneri yeniden hesaplanmadı", tx.Id);
                return false;
            }
            await Matcher.MatchAsync(tx, ct);
            return true;
        }
        catch (Exception ex)
        {
            // Eşleştirici kaydedemediğini izlemede bırakmaz; yine de kapsamın sonraki kaydına (audit) iz taşınmasın.
            Discard();
            // Mesaj DEĞİL tür adı ve yığın izi: istisna mesajı SQL parametresi taşıyabilir, yığın izi yalnız çağrı yerlerini;
            // programlama hatası da iz bırakır.
            _log.LogWarning("Gölge bağdaştırma: hareket {TransactionId} eşlemesi kaldırıldı ama öneri yeniden hesaplanamadı "
                + "({ErrorType}); satır öneri yok durumunda kaldı. Yığın: {StackTrace}", tx.Id, ex.GetType().Name, ex.StackTrace);
            return false;
        }
    }

    /// <summary>Gölge yolunun onay bağdaştırması (sınıf özeti, "Plan ve bağ"): plan, tek adayda bağ (<see cref="LinkAsync"/>), değilse
    /// gap; kayıt.</summary>
    private async Task ReconcileApprovalOnceAsync(Payment payment, CancellationToken ct)
    {
        if (await PlanApprovalAsync(payment, ct) is not { } plan) return;
        var candidates = plan.Candidates;
        if (candidates.Count != 1)
        {
            _db.PaymentMatchGaps.Add(new PaymentMatchGap { Id = Guid.NewGuid(), LicenseId = payment.LicenseId, PaymentId = payment.Id,
                Reason = candidates.Count == 0 ? PaymentMatchGapReason.NoCandidate : PaymentMatchGapReason.AmbiguousCandidates, CreatedAt = DateTimeOffset.UtcNow });
            await _db.SaveChangesAsync(ct);
            return;
        }

        await LinkAsync(candidates[0], payment.Id, payment.PayerName, plan.ReceiptCustomerId, ct);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Gölge yolunun gap çözümü (sınıf özeti, "Plan ve bağ"): plan, bağ (<see cref="LinkAsync"/>), gap kapanışı, kayıt.</summary>
    private async Task TryResolveGapOnceAsync(BankTransaction tx, CancellationToken ct)
    {
        if (await PlanGapAsync(tx, ct) is not { } plan) return;
        var gap = await _db.PaymentMatchGaps.FirstAsync(g => g.Id == plan.GapId, ct);
        await LinkAsync(tx, plan.PaymentId, plan.PayerName, plan.ReceiptCustomerId, ct);
        gap.ResolvedBankTransactionId = tx.Id; gap.ResolvedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ManualMatchOnceAsync(Guid licenseId, Guid transactionId, Guid wpfCustomerId, ManualMatchAttempt attempt,
        CancellationToken ct)
    {
        // Düşen önceki denemenin sonucu bu denemeye taşınmasın.
        attempt.Outcome = null; attempt.IbanHash = null;
        // KVKK K-6: elle eşleme de IBAN öğretir ve LastConfirmedAt'i tazeler; durdurulmuş bağlantıda kural delinmesin (sınıf
        // özeti). RetryOnceAsync bu istisnayı yeniden denemeden yukarı verir.
        if (await ObifinConnectionService.MatchingStateAsync(_db, licenseId, ct) == false)
            throw new ObifinValidationException(MatchingStoppedMessage);
        // Giden hareketin karşı tarafı müşteri değildir: onun IBAN'ı bir müşteriye öğretilmez.
        var tx = await _db.BankTransactions.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == transactionId && t.LicenseId == licenseId && t.Direction == BankTransactionDirection.Incoming, ct)
            ?? throw new ObifinValidationException("Hareket bulunamadı.");
        if (!await _db.WpfCustomerProjections.AnyAsync(c => c.Id == wpfCustomerId && c.LicenseId == licenseId && c.PurgedAt == null, ct))
            throw new ObifinValidationException("Müşteri bulunamadı.");
        var match = await _db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == tx.Id, ct) ?? await Matcher.MatchAsync(tx, ct);
        // Karar katmanındaki satır buradan yönetilmez (sınıf özeti, "Karar katmanı kilidi"; tasarım §4.4). Karar anından ve dekont
        // bağından önce sınanır: dekonta bağlı karar katmanı satırı da "önce kaldırın" değil bunu görür, kaldırma da reddedilir.
        if (match is { Decision: not PaymentMatchDecision.None })
            throw new ObifinValidationException(DecisionLayerMessage);
        // Karara bağlanmış satırın üstüne yazılmaz: onayla dekonta bağlı satır "Y'nin ödemesi X'in" derdi, elle verilmiş
        // karar da sessizce silinirdi. Yeniden karar önce kaldırmadan (UnmatchAsync) geçer.
        if (match.DecidedAt is not null || match.PaymentId is not null)
            throw new ObifinValidationException(AlreadyDecidedMessage);
        var now = DateTimeOffset.UtcNow;
        match.ActualWpfCustomerId = wpfCustomerId; match.DecidedAt = now; match.UpdatedAt = now;
        // Öneri bu müşteriyi gösteriyor mu: satırın sürümüne göre aynı kişi ya da aynı satır (sınıf özeti, "Kişi düzeyi karşılaştırma").
        match.Status = await SameProposalPersonAsync(match, wpfCustomerId, ct)
            ? PaymentMatchStatus.ConfirmedByHuman : PaymentMatchStatus.ManualOnly;
        // Dışlanan hareketin (POS tahsilatı vb.) karşı IBAN'ı müşterinin değildir (sınıf özeti): karar yazılır, öğretilmez.
        // Yeniden denemede sonuç bu denemeninkiyle değişir (ör. eşzamanlı bir karar aynı bağı öğrettiyse tazeleme olur).
        attempt.Outcome = Matcher.IsExcluded(tx)
            ? ManualMatchIbanOutcome.Excluded
            : await LearnIbanAsync(match, tx, wpfCustomerId, IbanMemorySource.ManualMatch, ct);
        attempt.IbanHash = tx.CounterpartyIbanHash;
        await _db.SaveChangesAsync(ct);
    }

    private async Task UnmatchOnceAsync(Guid licenseId, Guid transactionId, string actor, UnmatchAttempts attempts,
        CancellationToken ct)
    {
        var tx = await _db.BankTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == transactionId && t.LicenseId == licenseId, ct)
            ?? throw new ObifinValidationException("Hareket bulunamadı.");
        var match = await _db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == tx.Id, ct);
        // Karar katmanındaki satır kaldırılmaz (sınıf özeti, "Karar katmanı kilidi"; tasarım §4.4): kaldırma öneriyi boşaltır, soru
        // önerisiz kalırdı. İnsan kararının karşılaştırmasından önce: yeniden denemede arada karar katmanına giren satır da çakışma
        // değil bununla reddedilir.
        if (match is { Decision: not PaymentMatchDecision.None })
            throw new ObifinValidationException(DecisionLayerMessage);
        // Kaldırma admin'in gördüğü karara yöneliktir. Yeniden denemede karar değiştiyse (arada dekont bağlandı, karar
        // verildi ya da kaldırıldı) yeniden uygulanmaz: admin'in görmediği bir bağı kaldırıp dekontu yetim bırakırdı.
        var decision = new HumanDecision(match?.PaymentId, match?.ActualWpfCustomerId, match?.DecidedAt);
        if (attempts.Seen is null) attempts.Seen = decision;
        else if (attempts.Seen != decision) throw new ObifinValidationException(ConflictMessage);

        // Bu denemenin sildiği bağlar (öğretilmiş satır ya da süre geri çekmesinin silmesi). İki okuyanı var: deneme kayıttan önce
        // karar katmanı kuralı için (aşağıda, aynı SaveChanges), kaydedilirse UnmatchAsync kararsız satırların yeniden hesabı için
        // (yalnız yeniden hesap penceresindekiler, tetiğin kotasıyla). Yeniden deneme baştan sayar.
        attempts.DeletedBonds.Clear();
        var learned = await _db.CustomerIbanMemories.Where(m => m.LicenseId == licenseId && m.SourceBankTransactionId == tx.Id).ToListAsync(ct);
        _db.CustomerIbanMemories.RemoveRange(learned); // spec §3: iptal bayrağı değil, silme
        attempts.DeletedBonds.UnionWith(learned.Select(m => m.IbanHash));
        // KVKK K-6: kaldırılan karar başka bir havalenin öğrettiği bağı tazelemiş olabilir; süresi artık doğrulanmış sayılmayan
        // havalede kalmasın. Bağı doğrulamamış karar (işaretsiz: doğrulanmamış dekont bağı, dışlanan hareket, çatışma) süreyi
        // taşımadı, kaldırılması da değiştirmez.
        if (match is { ActualWpfCustomerId: { } decidedFor, IbanConfirmedAt: { } confirmed } && !Matcher.IsExcluded(tx)
            && tx.CounterpartyIbanHash is { } hash)
        {
            var removedId = tx.Id;
            if (await RewindIbanConfirmationAsync(tx, decidedFor, confirmed, t => t.Id == removedId, "kaldırma",
                    DataDestruction.Triggers.Retention, actor, ct))
                attempts.DeletedBonds.Add(hash);
        }
        var now = DateTimeOffset.UtcNow;
        if (match is not null)
        {
            // Dekont ölçümde kalır (sınıf özeti; kural ReturnPaymentsToGapsAsync'te, hesap reddiyle ortak).
            if (match.PaymentId is { } paymentId) await ReturnPaymentsToGapsAsync(licenseId, [paymentId], ct);
            match.PaymentId = null; match.ActualWpfCustomerId = null; match.DecidedAt = null; match.IbanConfirmedAt = null;
            match.Status = PaymentMatchStatus.NoProposal; // insan-kararı kilidi kalkar, UnmatchAsync yeniden hesaplatır
            // Öneri durumla birlikte boşaltılır: yeniden hesap düşerse satır tutarlı "öneri yok" kalır (sınıf özeti). IBAN desteği
            // de öneri alanıdır; sürüm kalır (satırın son hesabının üreticisi, S2b planı Karar 2). Başarılı yeniden hesap bunların
            // üstüne yazar.
            match.ProposedWpfCustomerId = null; match.Layer = PaymentMatchLayer.None; match.Confidence = 0m; match.Evidence = null;
            match.SupportedByIbanMemory = false;
            match.UpdatedAt = now;
        }
        // Silinen bağdan türeyen karar katmanı önerileri bu kayıtta boşalır (son inceleme bulgusu C2; sınıf özeti, "Karar katmanı
        // kilidi"): kayıttan sonraki yeniden hesap kilitli satıra dokunmaz, bayat ekranın "Evet"i silinen bağın kişisine yanlış bir
        // banka ödemesi yazardı. Yalnız karar katmanı satırları (süzgeç sorguda): kararsız satır bugünkü yolda kalır (yeniden hesap
        // yalnız penceresindekini alır, pencere dışındakine ne o ne bu kural dokunur). Önerili satır yoksa kalan bağlar okunmaz: karar
        // katmanı satırı olmayan lisansta kaldırmaya yalnız süzgeçli okuma eklenir ((LicenseId, Decision) indeksinde aranabilir, boş).
        // Kaldırılan hareketin satırı seçilmez. Durdurulmuş bağlantıda da koşar: yalnız türemiş veriyi boşaltır, öğretmez (K-6).
        // Yeniden denemede Discard bu satırları da ayırır (bütün PaymentMatch girdileri), deneme onları taze okur.
        foreach (var deletedHash in attempts.DeletedBonds)
            await BankSubjectScrub.RewoundBondProposalsAsync(_db, licenseId, deletedHash, tx.Id, now, decisionLayerOnly: true, ct);
        await _db.SaveChangesAsync(ct);
        // Kaydedildi: yeniden hesap bu denemenin dışında, UnmatchAsync'te koşar (sınıf özeti).
        attempts.Recompute = match is not null ? tx : null;
    }

    /// <summary>Kaldırma kuralı (sınıf özeti, "Kaldırma dekontu ölçümden düşürmez"): dekont bağı kaldırılan ödemeler açık gap'e
    /// döner. Gap'i varsa (gap çözümüyle bağlanmışsa) yeniden açılır, yoksa (onayda bağlanmışsa)
    /// <see cref="PaymentMatchGapReason.UnlinkedByAdmin"/> gap'i yazılır; ödeme başına tek gap (tekil indeks). Kuralın TEK yeri:
    /// kaldırma (<see cref="UnmatchAsync"/>) ve hesap reddi (<c>BankConnectionTerminator.RejectAccountAsync</c>) kullanır, biri
    /// değişirse öbürü ayrışmasın. Değişen ve eklenen satır izlenir, kaydetmez: çağıranın SaveChanges'i bağın kaldırılmasıyla
    /// birlikte yazar. Açılan ya da yazılan gap sayısını döner.
    /// <para><b>Gap yalnız düz dekont içindir</b> (tasarım §4.4; S2b, S3b planı Görev 4): banka onaylı ödeme gap'e dönmez,
    /// sayılmaz: banka satırı (<see cref="Payment.Source"/> ≠ <see cref="PaymentSource.Receipt"/>) ve "Evet"le onaylanmış dekont
    /// (<see cref="Payment.ApprovalSource"/> <see cref="PaymentApprovalSource.BankHuman"/> ya da
    /// <see cref="PaymentApprovalSource.BankAuto"/>). "Evet" dekontu bir harekete bağlıdır (<see cref="Payment.BankTransactionId"/>):
    /// gap'e dönseydi gap çözümü onu başka harekete bağlar, <c>BankTransactionId</c> eskisini gösterirdi. Satırı bulunamayan Id
    /// bugünkü gibi dekont sayılır (bağ FK'sız; S2b planı Karar 12). Banka satırlarını ve "Evet" dekontunu karar katmanının onay
    /// yazımı yazar; karar katmanı açılana dek prod'da ikisi de yoktur.</para></summary>
    public async Task<int> ReturnPaymentsToGapsAsync(Guid licenseId, IReadOnlyCollection<Guid> paymentIds, CancellationToken ct)
    {
        var ids = paymentIds.Distinct().ToList();
        if (ids.Count == 0) return 0;
        // Banka onaylı olduğu bilinen ödeme ("Evet" dekontu dahil) çıkar, bulunamayan kalır (özet).
        var bankApproved = await _db.Payments
            .Where(p => ids.Contains(p.Id) && p.LicenseId == licenseId
                        && (p.Source != PaymentSource.Receipt || p.ApprovalSource == PaymentApprovalSource.BankHuman
                            || p.ApprovalSource == PaymentApprovalSource.BankAuto))
            .Select(p => p.Id).ToListAsync(ct);
        ids = ids.Except(bankApproved).ToList();
        if (ids.Count == 0) return 0;
        var existing = await _db.PaymentMatchGaps.Where(g => ids.Contains(g.PaymentId)).ToListAsync(ct);
        foreach (var gap in existing) { gap.ResolvedAt = null; gap.ResolvedBankTransactionId = null; }
        var now = DateTimeOffset.UtcNow;
        foreach (var paymentId in ids.Except(existing.Select(g => g.PaymentId)))
            _db.PaymentMatchGaps.Add(new PaymentMatchGap { Id = Guid.NewGuid(), LicenseId = licenseId, PaymentId = paymentId,
                Reason = PaymentMatchGapReason.UnlinkedByAdmin, CreatedAt = now });
        return ids.Count;
    }

    /// <summary>Dekontun müşterisi: shopper'ın bu lisanstaki en yeni müşterili bağlantısından kanıt kuralıyla (sınıf özeti, "Dekontun
    /// müşterisi bağlantıdan kanıt kuralıyla çözülür"; <see cref="ShopperCustomerResolver.PaymentCustomerAsync"/>). Bilinmiyorsa null:
    /// çağıran "bağ yok" yoluna gider.</summary>
    private Task<Guid?> ResolveWpfCustomerAsync(Guid? shopperId, Guid licenseId, CancellationToken ct)
        => ShopperCustomerResolver.PaymentCustomerAsync(_db, licenseId, shopperId, ct);

    /// <summary>Dekontun aday hareketleri (sınıf özeti): aynı lisans, gelen, tutar eşit, ödeme anının ±2 günü; bir dekonta
    /// bağlanmış, karar katmanındaki (sınıf özeti, "Karar katmanı kilidi"), başka kişiye karar verilmiş (karar anı dolu, müşterisi
    /// dekontun kişisinin üyesi değil — KVKK silmesiyle boşalmış müşteri dahil; <see cref="DecidedForOtherPersonAsync"/>) ya da
    /// eşleştiricinin dışladığı (<see cref="PaymentMatcher.IsExcluded"/>) hareket aday değildir; onayı açıkça kaldırılmış hesabın
    /// hareketi de (<see cref="BankAccountApproval.RevokedAccountIds"/>, KVKK K-6; S4 kontrolcü kararı 24: karar servisinin kilit altı
    /// kapısıyla aynı kural, hesap satırı olmayan hareket adaydır). Aynı kişiye (dekontun satırı ya da
    /// kişinin öbür satırı) karar verilmiş hareket adaydır, bağ ona dekontu yalnız iliştirir (<see cref="LinkAsync"/>). Birden çok
    /// aday kalırsa gönderen adının tüm token'larını açıklamasında taşıyan TEK aday seçilir; seçilemezse liste olduğu gibi döner.
    /// Onay da gap çözümü de bunu kullanır: ikisi aynı kuralla karar verir.</summary>
    private async Task<List<BankTransaction>> CandidatesAsync(Guid licenseId, decimal amount, DateTimeOffset paidAt,
        string payerName, Guid wpfCustomerId, CancellationToken ct)
    {
        var (windowStart, windowEnd) = CandidateWindowBounds(paidAt);
        // Dekonta bağlanmış ve karar katmanındaki havale alınmıştır (tasarım §2.4, §4.4): öneri dekontun müşterisi olsa da bağ
        // kurulmaz. Kararın kişiye bağlı kısmı (karar anı dolu satır) satır okunduktan sonra sınanır: kişi kuralı GroupId'nin
        // ordinal eşitliğidir, SQL'de değil bellekte (PaymentMatcher.SamePersonAsync).
        var taken = _db.PaymentMatches
            .Where(m => m.LicenseId == licenseId && (m.PaymentId != null || m.Decision != PaymentMatchDecision.None))
            .Select(m => m.BankTransactionId);
        // Onayı açıkça kaldırılmış hesabın hareketi işlenmez (K-6): bağ, karar ve HumanApproval IBAN bağı yazılmaz. Hesap reddinin
        // silme partileri kilitsizdir; bağ partinin listesinde olmayabilirdi. Hareketler bu lisansın: kuralın lisans süzgeci tutar.
        var revoked = _db.BankAccounts.RevokedAccountIds(licenseId);
        // Satırın insan kararı (karar anı, gerçek müşteri) aynı sorguda, satıra sol birleşimle (hareket başına tek satır:
        // BankTransactionId tekil); satırı olmayan harekette boş. İlişkili FirstOrDefault alt sorgusu SQL Server'da lisans süzgeçsiz
        // bütün PaymentMatches üzerinde ROW_NUMBER'lı türetilmiş tabloya çevrilirdi.
        var rows = await (from t in _db.BankTransactions.AsNoTracking()
                          where t.LicenseId == licenseId && t.Direction == BankTransactionDirection.Incoming
                                && t.Amount == amount && t.OccurredAt >= windowStart && t.OccurredAt <= windowEnd
                                && !taken.Contains(t.Id) && !revoked.Contains(t.ObifinAccountId)
                          join m in _db.PaymentMatches on t.Id equals m.BankTransactionId into matches
                          from m in matches.DefaultIfEmpty()
                          select new
                          {
                              Tx = t,
                              DecidedAt = m == null ? null : m.DecidedAt,
                              ActualWpfCustomerId = m == null ? null : m.ActualWpfCustomerId,
                          })
            .ToListAsync(ct);
        var candidates = new List<BankTransaction>(rows.Count);
        foreach (var row in rows)
        {
            // Eşleştiricinin dışladığı hareket (POS tahsilatı vb.) müşteri havalesi değildir. Ad daraltmasından ÖNCE atılır:
            // aynı tutarlı bir POS tahsilatı havaleyi belirsizliğe düşürmesin, tek başına da dekonta bağlanmasın.
            if (Matcher.IsExcluded(row.Tx)) continue;
            // Başka kişinin kararı alınmıştır (bayat seçim denetimiyle aynı kural); satırsız ya da kararsız harekette yanlış.
            if (await DecidedForOtherPersonAsync(licenseId, row.DecidedAt, row.ActualWpfCustomerId, wpfCustomerId, ct)) continue;
            candidates.Add(row.Tx);
        }

        if (candidates.Count > 1)
        {
            var payer = PayerTokens(payerName);
            var narrowed = candidates.Where(t => NamesPayer(payer, t.Description)).ToList();
            if (narrowed.Count == 1) candidates = narrowed;
        }
        return candidates;
    }

    /// <summary>Gönderen adının ≥3 harfli token'ları; kısa token (baş harf, "A.") ayırt etmez.</summary>
    private static List<string> PayerTokens(string? payerName)
        => BankTextNormalizer.Tokenize(payerName).Tokens.Where(t => t.Length >= 3).ToList();

    /// <summary>Açıklama gönderen adının tüm token'larını taşıyor mu. Token'ı olmayan ad (boş, KVKK'yla silinmiş, yalnız
    /// kısa token) hiçbir açıklamayı doğrulamaz.</summary>
    private static bool NamesPayer(List<string> payerTokens, string? description)
    {
        if (payerTokens.Count == 0) return false;
        var d = BankTextNormalizer.Tokenize(description).Tokens;
        return payerTokens.All(p => d.Contains(p));
    }

    private async Task LinkAsync(BankTransaction tx, Guid paymentId, string? payerName, Guid wpfCustomerId, CancellationToken ct)
    {
        var match = await _db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == tx.Id, ct) ?? await Matcher.MatchAsync(tx, ct);
        // Aday seçimi satırı izlemeden okudu; arada dekonta ya da başka kişinin kararına bağlandıysa ya da karar katmanına girdiyse
        // seçim bayattır, yeniden deneme taze seçer. Buradan kayda kadarki pencereyi jeton korur. Ölçüt aday seçimininkiyle aynı:
        // karar katmanı (sınıf özeti) ve kişi düzeyinde karar kilidi (DecidedForOtherPersonAsync; KVKK silmesinin müşterisini
        // boşalttığı karar da başkasınındır).
        if (match.PaymentId is not null || match.Decision != PaymentMatchDecision.None
            || await DecidedForOtherPersonAsync(match.LicenseId, match.DecidedAt, match.ActualWpfCustomerId, wpfCustomerId, ct))
            throw new StaleCandidateException();
        var now = DateTimeOffset.UtcNow;
        match.PaymentId = paymentId; match.UpdatedAt = now;
        // Aynı kişiye (dekontun satırı ya da kişinin öbür satırı) elle verilmiş karar: dekont yalnız iliştirilir. Kararın durumu,
        // müşterisi ve anı admin'inki kalır; IBAN'ı elle eşleme kararın satırına zaten öğretti.
        if (match.ActualWpfCustomerId is not null) return;
        match.ActualWpfCustomerId = wpfCustomerId; match.DecidedAt = now;
        // Öneri dekontun müşterisini gösteriyor mu: satırın sürümüne göre aynı kişi ya da aynı satır (sınıf özeti, "Kişi düzeyi
        // karşılaştırma"). Durum da doğrulanmış bağ koşulu da bunu kullanır.
        (match.Status, var confirmsProposal) = await HumanStatusAsync(match, wpfCustomerId, ct);
        // Yalnız doğrulanmış bağ öğretir (sınıf özeti): tutar ve zamandan ibaret bağ başka müşterinin havalesi olabilir.
        if (VerifiedLink(confirmsProposal, payerName, tx))
            await LearnIbanAsync(match, tx, wpfCustomerId, IbanMemorySource.HumanApproval, ct);
        else if (tx.CounterpartyIbanHash is not null)
            _log.LogInformation("Gölge bağdaştırma: hareket {TransactionId} ödeme {PaymentId}'e yalnız tutar ve zamanla bağlandı; "
                + "IBAN öğrenilmedi", tx.Id, paymentId);
    }

    /// <summary>Satırın kararı dekontun kişisi dışında birinin mi (sınıf özeti, "Bir insan kararı ötekini ezmez"; tasarım §4.4, S3b
    /// planı Görev 4): karar anı dolu ve müşterisi boş (KVKK silmesinin boşalttığı karar başkasınındır) ya da dekontun müşterisiyle
    /// aynı kişi değil (<see cref="PaymentMatcher.SamePersonAsync"/>: aynı Id ya da aynı kişi anahtarı). Kararsız satırda yanlış.
    /// Aday seçimi (<see cref="CandidatesAsync"/>) ve bayat seçim denetimi (<see cref="LinkAsync"/>) aynı kuralla eler.</summary>
    private async Task<bool> DecidedForOtherPersonAsync(Guid licenseId, DateTimeOffset? decidedAt, Guid? decidedFor,
        Guid receiptCustomer, CancellationToken ct)
        => decidedAt is not null
           && (decidedFor is not { } customer || !await Matcher.SamePersonAsync(licenseId, customer, receiptCustomer, ct));

    /// <summary>İnsan kararının (dekont bağı ya da "Evet") satıra yazılan durumu (sınıf özeti, "Kişi düzeyi karşılaştırma"; tasarım
    /// §3 <c>Approved</c>): öneri yoksa <see cref="PaymentMatchStatus.ManualOnly"/>, öneri <paramref name="customer"/>'ı
    /// gösteriyorsa <see cref="PaymentMatchStatus.ConfirmedByHuman"/>, değilse <see cref="PaymentMatchStatus.Contradicted"/>;
    /// önerinin müşteriyi gösterip göstermediği de döner (doğrulanmış bağ koşulu). <see cref="LinkAsync"/>,
    /// <see cref="LinkVerifiedAsync"/> ve karar servisinin "Evet"i (<see cref="BankPaymentDecisionService.ConfirmAsync"/>, S3b
    /// planı Görev 7) aynı kuralla yazar. Yazmaz.</summary>
    public async Task<(PaymentMatchStatus Status, bool ConfirmsProposal)> HumanStatusAsync(PaymentMatch match, Guid customer,
        CancellationToken ct)
    {
        var confirmsProposal = await SameProposalPersonAsync(match, customer, ct);
        return (match.ProposedWpfCustomerId is null ? PaymentMatchStatus.ManualOnly
            : confirmsProposal ? PaymentMatchStatus.ConfirmedByHuman : PaymentMatchStatus.Contradicted, confirmsProposal);
    }

    /// <summary>Doğrulanmış bağ koşulu (sınıf özeti, "Onay IBAN'ı yalnız doğrulanmış bağdan öğretir"): öneri dekontun müşterisini
    /// gösteriyor ya da gönderen adının bütün token'ları açıklamada geçiyor. Kuralın tek yeri: öğretme (<see cref="LinkAsync"/>) ve
    /// değerlendirmenin doğrulaması (<see cref="ConfirmsAsync"/>) kullanır.</summary>
    private static bool VerifiedLink(bool confirmsProposal, string? payerName, BankTransaction tx)
        => confirmsProposal || NamesPayer(PayerTokens(payerName), tx.Description);

    /// <summary>Öneri <paramref name="customer"/>'ı gösteriyor mu (sınıf özeti, "Kişi düzeyi karşılaştırma"; S2b planı Karar 4):
    /// öneri yoksa hayır, aynı Id ise evet; değilse yalnız kişi düzeyi eşleştiricinin satırında
    /// (<see cref="PaymentMatcher.PersonLevelVersion"/>) aynı kişiyse (<see cref="PaymentMatcher.SamePersonAsync"/>). Boş sürümlü
    /// satır satır düzeyinde karşılaştırılır.</summary>
    private async Task<bool> SameProposalPersonAsync(PaymentMatch match, Guid customer, CancellationToken ct)
    {
        if (match.ProposedWpfCustomerId is not { } proposed) return false;
        if (proposed == customer) return true;
        return match.MatcherVersion == PaymentMatcher.PersonLevelVersion
            && await Matcher.SamePersonAsync(match.LicenseId, proposed, customer, ct);
    }

    /// <summary>Gölge öğrenme (sınıf özeti, "IBAN çifti satır başınadır"; S3b planı Karar 1): doğrulanmış bağdan ya da elle
    /// eşlemeden IBAN'ı <paramref name="wpfCustomerId"/>'nin satırına öğretir. Bu satırın çifti varsa tazelenir (KVKK K-6: bağ son
    /// doğrulanmış havaleden 12 ay yaşar, <see cref="CustomerIbanMemory.LastConfirmedAt"/>); kaynağı ve öğreten havalesi değişmez.
    /// Yoksa özetin sayılan bağları (<see cref="IbanBondPersons"/>) yalnız bu kişideyse ya da hiç yoksa bu satıra çift yazılır: aynı
    /// kişinin öbür satırının çifti çelişki değildir. Başka kişinin sayılan bağı varsa
    /// <see cref="ManualMatchIbanOutcome.ConflictOtherCustomer"/>: gölge ikinci kişiye bağ öğretmez. Süre havalenin işlem tarihinden
    /// işler, doğrulama anından değil: politikadaki bütün banka süreleri gibi. Bağı doğrulayan karar (<paramref name="match"/>)
    /// işaretlenir (<see cref="PaymentMatch.IbanConfirmedAt"/>): kaldırmada bağın süresi yalnız işaretli kararlardan geri hesaplanır.
    /// IBAN'sız hareket ve çelişki doğrulama değildir, işaretlenmez. Özeti geçerli IBAN'dan üretilmemiş hareket
    /// (<see cref="BankTransaction.CounterpartyIbanHashValid"/> false: KVKK Ö-7 kesme anından önce çekilmiş) ne öğretir ne tazeler.
    /// Dışlanan hareketi sınamaz (çağıranın işi). Karar servisinin "Bu dekontun havalesi" kolu da bununla öğretir
    /// (<see cref="IbanMemorySource.HumanApproval"/>; S3b planı Karar 10): öbür <c>ClosedByReceipt</c> yolları gibi, kaydetmez. Sonucu
    /// döner (elle eşlemenin bildirimi ve "Bu dekontun havalesi" olayının çifti; dekont onayı yolu kullanmaz).</summary>
    internal async Task<ManualMatchIbanOutcome> LearnIbanAsync(PaymentMatch match, BankTransaction tx, Guid wpfCustomerId,
        IbanMemorySource source, CancellationToken ct)
    {
        // Banka karşı IBAN'ı boş ya da maskeli gönderdi: özet yok (ObifinPollJob, BankHasher.NormalizeIban).
        if (tx.CounterpartyIbanHash is not { } hash) return ManualMatchIbanOutcome.NoValidIban;
        // KVKK Ö-7: yalnız geçerli IBAN'dan üretilmiş özet öğretir. Kesme anından (Görev 11) önce çekilen hareketin özeti maskeli
        // IBAN'dan olabilir; --reset-iban-memory hafızayı silse de o özet buradan geri gelirdi.
        if (!tx.CounterpartyIbanHashValid) return ManualMatchIbanOutcome.LegacyHash;
        var now = DateTimeOffset.UtcNow;
        var confirmedAt = ConfirmedAt(tx, now);
        if (await PairAsync(tx.LicenseId, hash, wpfCustomerId, ct) is { } existing)
        {
            // Bu satıra her doğrulama süreyi tazeler. Saklamanın başlangıcı (LastConfirmedAt, yoksa CreatedAt; saklama işiyle aynı
            // ifade) yalnız ileri gider: daha eski bir havalenin geç doğrulanması onu geri çekmez. Karar yine de işaretlenir: daha
            // yeni doğrulama kaldırılırsa bu havale kalan doğrulamadır.
            if ((existing.LastConfirmedAt ?? existing.CreatedAt) < confirmedAt) existing.LastConfirmedAt = confirmedAt;
            match.IbanConfirmedAt = confirmedAt;
            return ManualMatchIbanOutcome.Refreshed;
        }
        // Çelişki kişi düzeyindedir (Karar 1): aynı kişinin öbür satırının ve sayılmayan (geçici ya da silinmiş kopyadaki, silinmiş
        // asıl kayıttaki) bağ engel değildir. Oku-sonra-ekle: eşzamanlı iki öğretim iki kişiye çift yazabilir (sınıf özeti).
        var person = await IbanBondPersons.PersonOfAsync(_db, tx.LicenseId, wpfCustomerId, ct);
        if ((await IbanBondPersons.ReadAsync(_db, tx.LicenseId, hash, ct)).Any(b => !string.Equals(b.PersonKey, person, StringComparison.Ordinal)))
        {
            _log.LogWarning("IBAN hafızası çelişkisi: hareket {TransactionId} başka kişiye kayıtlı IBAN'dan geldi", tx.Id);
            return ManualMatchIbanOutcome.ConflictOtherCustomer;
        }
        _db.CustomerIbanMemories.Add(new CustomerIbanMemory
        {
            Id = Guid.NewGuid(), LicenseId = tx.LicenseId, WpfCustomerId = wpfCustomerId, IbanHash = hash,
            IbanMasked = tx.CounterpartyIbanMasked ?? "?", LearnedFrom = source, SourceBankTransactionId = tx.Id, CreatedAt = now,
            LastConfirmedAt = confirmedAt,
        });
        match.IbanConfirmedAt = confirmedAt;
        return ManualMatchIbanOutcome.Learned;
    }

    /// <summary>"Evet"in IBAN çifti (tasarım §2.5; S3b planı Karar 2). Yalnız özeti geçerli IBAN'dan üretilmiş
    /// (<see cref="BankTransaction.CounterpartyIbanHashValid"/>) ve dışlanmamış (<see cref="PaymentMatcher.IsExcluded"/>) harekette
    /// öğretir. <paramref name="customer"/>'ın satırının çifti varsa kaynağı <see cref="IbanMemorySource.BankConfirm"/>'e yükselir,
    /// süresi <see cref="LearnIbanAsync"/>'in kuralıyla yalnız ileri gider, öğreten havale ve <c>CreatedAt</c> değişmez; yoksa
    /// <c>BankConfirm</c> çift eklenir (öğreten havale bu hareket). Başka kişinin çifti engel değildir: iki kişiye onaylanan IBAN'a
    /// <c>Shared</c>'i çağıran yazar (<see cref="IbanConfirmOutcome.PersonCount"/>; sayım <see cref="IbanBondPersons"/>'ın kuralı,
    /// kaynağa bakılmaz). Karar işaretlenir (<see cref="PaymentMatch.IbanConfirmedAt"/>), süre ilerlemese de: daha yeni doğrulama geri
    /// alınırsa bu havale kalan doğrulamadır. Öğretmeyen "Evet" hiçbir şey yazmaz, işaretlemez.
    /// <para><see cref="BankIbanState"/>'i servis yazar; bu yöntem kaydetmez, çifti izleyiciye ekler ya da değiştirir. Çiftte jeton
    /// yoktur: eşzamanlı iki tazelemede süre yalnız geri gidebilir (erken silme, güvenli yön). Aynı satıra eşzamanlı ikinci ekleme
    /// geniş tekilde (LicenseId, IbanHash, WpfCustomerId) 2601 alır; çağıranın yeniden denemesi çifti bulur ve yükseltir.</para></summary>
    /// <param name="row">"Evet"in verildiği eşleşme satırı (izlenen); yalnız <see cref="PaymentMatch.IbanConfirmedAt"/> yazılır.</param>
    /// <param name="customer">Onaylanan asıl kayıt.</param>
    public async Task<IbanConfirmOutcome> ConfirmIbanAsync(PaymentMatch row, BankTransaction tx, Guid customer, CancellationToken ct)
    {
        if (tx.CounterpartyIbanHash is not { } hash || !tx.CounterpartyIbanHashValid || Matcher.IsExcluded(tx))
            return new IbanConfirmOutcome(Taught: false, MemoryId: null, PriorSource: null, Learned: false, PersonCount: 0);
        var now = DateTimeOffset.UtcNow;
        var confirmedAt = ConfirmedAt(tx, now);
        // Kendi kişisi de sayılır: yeni çift okumada yoktur, var olan çift sayılmayan bir kayıtta olabilir.
        var persons = (await IbanBondPersons.ReadAsync(_db, tx.LicenseId, hash, ct)).Select(b => b.PersonKey)
            .Append(await IbanBondPersons.PersonOfAsync(_db, tx.LicenseId, customer, ct))
            .Distinct(StringComparer.Ordinal).Count();
        row.IbanConfirmedAt = confirmedAt;
        if (await PairAsync(tx.LicenseId, hash, customer, ct) is { } pair)
        {
            var prior = pair.LearnedFrom;
            pair.LearnedFrom = IbanMemorySource.BankConfirm;
            if ((pair.LastConfirmedAt ?? pair.CreatedAt) < confirmedAt) pair.LastConfirmedAt = confirmedAt;
            return new IbanConfirmOutcome(Taught: true, pair.Id, prior, Learned: false, persons);
        }
        var created = new CustomerIbanMemory
        {
            Id = Guid.NewGuid(), LicenseId = tx.LicenseId, WpfCustomerId = customer, IbanHash = hash,
            IbanMasked = tx.CounterpartyIbanMasked ?? "?", LearnedFrom = IbanMemorySource.BankConfirm, SourceBankTransactionId = tx.Id,
            CreatedAt = now, LastConfirmedAt = confirmedAt,
        };
        _db.CustomerIbanMemories.Add(created);
        return new IbanConfirmOutcome(Taught: true, created.Id, PriorSource: null, Learned: true, persons);
    }

    /// <summary>Satırın çifti: (lisans, özet, müşteri), izlenerek. İzleyicide silinmek üzere işaretli (Deleted) çift yok sayılır
    /// (<see cref="IbanBondPersons"/>'ın kuralı): kayıttan sonra yoktur.</summary>
    private async Task<CustomerIbanMemory?> PairAsync(Guid licenseId, string hash, Guid customer, CancellationToken ct)
    {
        var pair = await _db.CustomerIbanMemories.FirstOrDefaultAsync(m => m.LicenseId == licenseId && m.IbanHash == hash
            && m.WpfCustomerId == customer, ct);
        return pair is not null && _db.Entry(pair).State != EntityState.Deleted ? pair : null;
    }

    /// <summary>Yeniden değerlendirme penceresinin başı (sınıf özeti): <see cref="BankMatchSweepJob.LookbackDays"/> ile eşleşmeyen
    /// açıklamanın saklama süresinin (<see cref="BankOptions.UnmatchedDescriptionRetentionDays"/>) kısası, eksi
    /// <see cref="ReevaluationRetentionMarginDays"/>. Saklama işinin 3. adımı eşleşmeyen açıklamayı satırın jetonunu ilerletmeden
    /// siler: sınırdaki satırın yeniden hesabı onunla çakışmasız yarışıp silinmiş metinden türeyen kanıtı yazabilirdi. Elle eşlemenin
    /// tetiği ve telafi taramasının 2. aşaması aynı pencereyi kullanır.</summary>
    public DateTimeOffset ReevaluationSince(DateTimeOffset now)
        => now.AddDays(-Math.Max(0, Math.Min(BankMatchSweepJob.LookbackDays, _bank.UnmatchedDescriptionRetentionDays)
            - ReevaluationRetentionMarginDays));

    /// <summary>Kararsız satırı IBAN hafızasının güncel haliyle yeniden hesaplar (sınıf özeti): yalnız eşleştirici
    /// (<see cref="PaymentMatcher.ReevaluateAsync"/>). Gap çözümü koşmaz: tutar/zaman kuralı hafızadan bağımsızdır, kaldırılan bağı
    /// da geri kurmasın. Sonuç yalnız öneri ya da öneri yok olur; insan kararına, dekonta ve hafızaya dokunmaz. Eşleştirici satırı
    /// izlenerek taze okur, insan kararı kilidini yeniden denetler ve jetonla yazar.
    /// <para>Hareket her denemeden önce taze okunur: seçimden sonra ya da çakışan yazıyla açıklaması silindiyse (saklama, KVKK
    /// silmesi, veri talebi) ya da hareket silindiyse dokunulmaz — bayat açıklamayla hesaplanan öneri silinmiş metnin izini
    /// (kullanıcı adı anahtarı) kanıta geri taşırdı. Çakışmada (jeton) bu yüzden eşleştiricinin kendi yeniden denemesi değil bu
    /// döngü koşar: hareket yeniden okunur, eşleştiricinin aday önbelleği atılır (karşı yazan KVKK silmesiyse silinen müşteri aday
    /// kalmasın), bir kez yeniden hesaplanır; araya insan kararı girdiyse eşleştirici dokunmaz. İkinci çakışmada satır atlanır:
    /// karşı yazan, bağ kaydedildikten sonra okuduğu için doğru hesapladı. Telafi taraması (<see cref="BankMatchSweepJob"/>) da
    /// bunu kullanır.</para></summary>
    /// <returns>Yeniden hesaplanan kararsız satır; null: atlandı (iki çakışma, açıklaması silinmiş ya da silinmiş hareket, araya
    /// insan kararı girmiş ya da karar katmanındaki satır — sayaçlar onu yeniden değerlendirilmiş saymaz).</returns>
    public async Task<PaymentMatch?> ReevaluateUndecidedAsync(BankTransaction tx, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var fresh = await _db.BankTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tx.Id, ct);
            if (fresh is null || fresh.DescriptionPurgedAt is not null) return null;
            // Satır bu bağlamda okunmuş haliyle izleniyorsa izleyen sorgu onu DB'den tazelemez (kimlik çözümlemesi): ayrılır,
            // eşleştirici taze okur. Yalnız bekleyen yazısı olmayan girdi.
            foreach (var entry in _db.ChangeTracker.Entries<PaymentMatch>()
                         .Where(e => e.Entity.BankTransactionId == fresh.Id && e.State == EntityState.Unchanged).ToList())
                entry.State = EntityState.Detached;
            PaymentMatch row;
            try
            {
                row = await Matcher.ReevaluateAsync(fresh, ct);
            }
            catch (DbUpdateConcurrencyException) when (attempt == 1)
            {
                Matcher.ForgetCandidates(fresh.LicenseId);
                _log.LogInformation("Gölge bağdaştırma: hareket {TransactionId} yeniden değerlendirmesi eşzamanlı bir yazıyla çakıştı; "
                    + "hareket taze okunup bir kez yeniden deneniyor", tx.Id);
                continue;
            }
            catch (DbUpdateConcurrencyException)
            {
                _log.LogInformation("Gölge bağdaştırma: hareket {TransactionId} yeniden değerlendirmesi iki denemede de eşzamanlı bir "
                    + "yazıyla çakıştı; atlandı", tx.Id);
                return null;
            }
            // Araya insan kararı girdiyse eşleştirici satıra dokunmadan döndü: yeniden değerlendirilmiş sayılmaz. Karar katmanındaki
            // satırı da dokunmadan döndürür, durumu kararsız kalır (sınıf özeti, "Karar katmanı kilidi").
            return (row.Status is PaymentMatchStatus.Proposed or PaymentMatchStatus.NoProposal)
                && row.Decision == PaymentMatchDecision.None ? row : null;
        }
    }

    /// <summary>Aynı lisans ve IBAN özetinin kararsız satırlarını yeniden değerlendirir (sınıf özeti): <see cref="ReevaluationSince"/>
    /// penceresinde, gelen, açıklaması silinmemiş, dışlanmamış; tetikleyen hareket (<paramref name="triggerTransactionId"/>) hariç;
    /// <paramref name="onlyComputedBeforeBond"/> ise (tazeleme) yalnız <paramref name="customer"/>'ın bu özetteki bağından önce
    /// hesaplanmışlar (bağ arada silindiyse hiçbiri); en yeniden başlayarak en çok <see cref="MaxReevaluationsPerTrigger"/> satır.
    /// Seçim izlenmeden. KVKK K-6: bağlantı eşleştirmeye kapalıysa koşmaz. <paramref name="customer"/> verilirse ona ya da (kişi
    /// düzeyi satırda) kişisine öneri alan satırlar sayılır (<see cref="SameProposalPersonAsync"/>).</summary>
    private async Task<IbanReevaluation> ReevaluateSameIbanAsync(Guid licenseId, string ibanHash, Guid triggerTransactionId,
        Guid? customer, bool onlyComputedBeforeBond, CancellationToken ct)
    {
        var none = new IbanReevaluation(0, 0, false);
        if (await ObifinConnectionService.MatchingStateAsync(_db, licenseId, ct) == false) return none;
        DateTimeOffset? bondCreatedAt = null;
        if (onlyComputedBeforeBond)
        {
            bondCreatedAt = await _db.CustomerIbanMemories.AsNoTracking()
                .Where(b => b.LicenseId == licenseId && b.IbanHash == ibanHash && b.WpfCustomerId == customer)
                .Select(b => (DateTimeOffset?)b.CreatedAt).FirstOrDefaultAsync(ct);
            if (bondCreatedAt is null) return none;
        }
        var since = ReevaluationSince(DateTimeOffset.UtcNow);
        var query = from t in _db.BankTransactions.AsNoTracking()
                    join m in _db.PaymentMatches.AsNoTracking() on t.Id equals m.BankTransactionId
                    where t.LicenseId == licenseId && t.CounterpartyIbanHash == ibanHash && t.Id != triggerTransactionId
                          && t.Direction == BankTransactionDirection.Incoming && t.Amount != 0 && t.OccurredAt >= since
                          && t.DescriptionPurgedAt == null
                          && (m.Status == PaymentMatchStatus.Proposed || m.Status == PaymentMatchStatus.NoProposal)
                          && m.DecidedAt == null && m.PaymentId == null
                          // Karar katmanındaki satır seçilmez (sınıf özeti, "Karar katmanı kilidi").
                          && m.Decision == PaymentMatchDecision.None
                    select new { t, m.UpdatedAt };
        if (bondCreatedAt is { } bondAt) query = query.Where(x => x.UpdatedAt < bondAt);
        var targets = await query.OrderByDescending(x => x.t.OccurredAt).ThenBy(x => x.t.Id).Select(x => x.t)
            .Take(MaxReevaluationsPerTrigger + 1)
            .ToListAsync(ct);
        int reevaluated = 0, proposed = 0;
        foreach (var tx in targets.Take(MaxReevaluationsPerTrigger))
        {
            // Dışlanan hareket yeniden değerlendirilmiş sayılmaz: bildirim onu "kullanıcı adı başka müşteriyi gösterdi" diye sayardı.
            if (Matcher.IsExcluded(tx)) continue;
            if (await ReevaluateUndecidedAsync(tx, ct) is not { } row) continue;
            reevaluated++;
            // Öneri müşteriyi ya da (kişi düzeyi satırda) kişisini gösteriyorsa sayılır (sınıf özeti, "Kişi düzeyi karşılaştırma").
            if (customer is { } target && row.Status == PaymentMatchStatus.Proposed && await SameProposalPersonAsync(row, target, ct))
                proposed++;
        }
        return new IbanReevaluation(reevaluated, proposed, targets.Count > MaxReevaluationsPerTrigger);
    }

    /// <summary><see cref="ReevaluateSameIbanAsync"/>; düşerse (iptal, DB hatası, programlama hatası) kararı ya da kaldırmayı geri
    /// almaz: izi atar, günlüğe tetikleyen hareketin kimliği, istisna türü ve yığın izi yazılır (mesaj değil: SQL parametresi
    /// taşıyabilir), null döner. Telafi taraması tamamlar.</summary>
    private async Task<IbanReevaluation?> TryReevaluateSameIbanAsync(Guid licenseId, string ibanHash, Guid triggerTransactionId,
        Guid? customer, bool onlyComputedBeforeBond, CancellationToken ct)
    {
        try
        {
            return await ReevaluateSameIbanAsync(licenseId, ibanHash, triggerTransactionId, customer, onlyComputedBeforeBond, ct);
        }
        catch (Exception ex)
        {
            // Eşleştirici kaydedemediğini izlemede bırakmaz; yine de kapsamın sonraki kaydına (audit) iz taşınmasın.
            Discard();
            _log.LogWarning("Gölge bağdaştırma: hareket {TransactionId} eşlemesi değişti ama aynı IBAN'ın kararsız satırları yeniden "
                + "değerlendirilemedi ({ErrorType}); telafi taraması tamamlar. Yığın: {StackTrace}", triggerTransactionId,
                ex.GetType().Name, ex.StackTrace);
            return null;
        }
    }

    /// <summary>Doğrulamanın saklama başlangıcı: havalenin işlem tarihi, ileri tarihliyse (valör) şimdiye kırpılır.</summary>
    private static DateTimeOffset ConfirmedAt(BankTransaction tx, DateTimeOffset now) => tx.OccurredAt < now ? tx.OccurredAt : now;

    /// <summary>
    /// KVKK K-6 (Görev 10'un sonraki görev kuralı): kararıyla birlikte silinecek havalelerin (<paramref name="removed"/>) tazelediği,
    /// başka havalenin öğrettiği IBAN bağlarının başlangıcını kalan doğrulamalara geri çeker; kalan yoksa bağı siler ve imha
    /// kaydını yazar (ölçütte <paramref name="reason"/>, tetikleyici <paramref name="trigger"/>, yapan <paramref name="actor"/>).
    /// Kural kaldırmanınkiyle aynı (<see cref="RewindIbanConfirmationAsync"/>): yalnız işaretli kararlar
    /// (<see cref="PaymentMatch.IbanConfirmedAt"/>) süreyi taşır, dışlanan hareket doğrulama değildir, silinen kümedeki bir
    /// havalenin öğrettiği bağa dokunulmaz (o bağ öğreten havaleyle birlikte silinir). <paramref name="removedSet"/> silinen
    /// kümenin TAMAMI (ör. reddedilen hesabın bütün hareketleri, partilerle silinse de): kalan doğrulamalar onun dışından sayılır,
    /// sonraki partide silinecek havale kalan sayılmaz. Hesap reddi (<c>BankConnectionTerminator.RejectAccountAsync</c>) kullanır.
    /// Değişen ve silinen satır izlenir, kaydetmez: çağıranın SaveChanges'i silmeyle birlikte yazar. Silinen bağ sayısını döner.
    /// </summary>
    public async Task<int> RewindIbanConfirmationsAsync(IReadOnlyCollection<(PaymentMatch Match, BankTransaction Tx)> removed,
        Expression<Func<BankTransaction, bool>> removedSet, string reason, string trigger, string actor, CancellationToken ct)
    {
        var deleted = 0;
        // Aynı bağı tazelemiş birden çok karar: bağ başına en yeni işaret karar verir (kalanlar kümeden bağımsız sayılır).
        var latestPerBond = removed
            .Where(r => r.Match is { ActualWpfCustomerId: not null, IbanConfirmedAt: not null }
                && r.Tx.CounterpartyIbanHash is not null && !Matcher.IsExcluded(r.Tx))
            .GroupBy(r => (Hash: r.Tx.CounterpartyIbanHash!, Customer: r.Match.ActualWpfCustomerId!.Value))
            .Select(g => g.MaxBy(r => r.Match.IbanConfirmedAt!.Value));
        foreach (var r in latestPerBond)
            if (await RewindIbanConfirmationAsync(r.Tx, r.Match.ActualWpfCustomerId!.Value, r.Match.IbanConfirmedAt!.Value,
                    removedSet, reason, trigger, actor, ct))
                deleted++;
        return deleted;
    }

    /// <summary>
    /// <paramref name="customer"/>'a verilmiş ve aynı IBAN'ın bu müşteriye kayıtlı bağını doğrulamış (<paramref name="confirmed"/>
    /// = kararın <see cref="PaymentMatch.IbanConfirmedAt"/> işareti) kararı kaldırılan ya da silinen <paramref name="removed"/>,
    /// bağın son doğrulamasıysa (işaret bağın <see cref="CustomerIbanMemory.LastConfirmedAt"/>'inden eski değil) bağın başlangıcı
    /// kalan doğrulamaların en yenisine geri çekilir; hiç ileri gitmez (KVKK K-6: "son doğrulanmış ödemeden 12 ay"). Kalan
    /// doğrulama (<see cref="RemainingConfirmationsAsync"/>; <paramref name="removedSet"/> dışından) yalnız işaretli kararlar ve
    /// öğreten havaledir: insan kararı tek başına doğrulama sayılmaz. Yalnız tutar ve zamanla kurulmuş dekont bağı kalan sayılsaydı
    /// bağ son gerçek doğrulamadan uzun yaşardı.
    /// Kalan yoksa bağ silinir: öğreten havale 180 günlük kuralla silinmiş, tarihi bilinmiyor. Öğrenme anı ya da tahmini bir
    /// tarih süreyi politikanın ötesine taşıyabilirdi (öğrenme havaleden aylar sonra olabilir). Bu silme bir düzeltme değil,
    /// saklama gerekçeli imhadır (başlangıç artık belirlenemiyor): kalıcı imha kaydı aynı SaveChanges'te yazılır (Silme
    /// Yönetmeliği md. 7/3; ölçütte <paramref name="reason"/>, tetikleyici <paramref name="trigger"/> — kaldırmada
    /// <c>retention</c>, hesap reddinde <c>account-rejected</c> —, yapan <paramref name="actor"/>). Silinen kümedeki bir havalenin
    /// öğrettiği bağ zaten o havaleyle siliniyor, dokunulmaz; P1 öncesi, hiç tazelenmemiş bağın (<c>LastConfirmedAt</c> boş) süresi
    /// öğrenme anından işler, kaldırma onu değiştirmez. P1 öncesi kararlar işaretsizdir: hata yönü erken silmedir. Değişen satır
    /// izlenir; çağıranın SaveChanges'i yazar. Bağ silindiyse true.
    /// </summary>
    private async Task<bool> RewindIbanConfirmationAsync(BankTransaction removed, Guid customer, DateTimeOffset confirmed,
        Expression<Func<BankTransaction, bool>> removedSet, string reason, string trigger, string actor, CancellationToken ct)
    {
        if (removed.CounterpartyIbanHash is not { } hash) return false;
        var memory = await _db.CustomerIbanMemories.FirstOrDefaultAsync(m => m.LicenseId == removed.LicenseId && m.IbanHash == hash
            && m.WpfCustomerId == customer, ct);
        if (memory is null || _db.Entry(memory).State == EntityState.Deleted || memory.SourceBankTransactionId == removed.Id
            || memory.LastConfirmedAt is not { } anchor) return false;
        if (confirmed < anchor) return false; // son doğrulama değildi
        // Bağı silinen kümedeki başka bir havale öğrettiyse bağ o havaleyle birlikte siliniyor (hesap reddinin sonraki partisi).
        if (memory.SourceBankTransactionId is { } source
            && await _db.BankTransactions.AsNoTracking().Where(t => t.Id == source).AnyAsync(removedSet, ct)) return false;
        var remaining = await RemainingConfirmationsAsync(memory, removedSet, ct);
        if (remaining.Count == 0)
        {
            _db.CustomerIbanMemories.Remove(memory);
            DataDestruction.Record(_db, memory.LicenseId, "CustomerIbanMemories", DataDestruction.Actions.Deleted, 1,
                $"LastConfirmedAt+{_bank.IbanMemoryRetentionMonths}ay, {reason}, kalan doğrulama yok", trigger, actor);
            return true;
        }
        var latest = remaining.Max();
        if (latest < anchor) memory.LastConfirmedAt = latest;
        return false;
    }

    /// <summary>Bağın <paramref name="removedSet"/> (silinen ya da kararı kaldırılan küme) dışındaki doğrulamalarının saklama
    /// başlangıçları: aynı lisans ve IBAN, bağın müşterisine verilmiş, dışlanmamış hareketlerden (a) kararı işaretli olanlar
    /// (işaretin değeri) ve (b) öğreten havale (<see cref="CustomerIbanMemory.SourceBankTransactionId"/>; tanımı gereği
    /// doğrulamadır, P1 öncesi öğrenilmişse işaretsizdir; değeri işlem tarihi, öğrenme anına kırpılmış — öğrenmenin yazdığı değerin
    /// aynısı). Öğreten havale 180 günlük kuralla silindiyse yoktur.</summary>
    private async Task<List<DateTimeOffset>> RemainingConfirmationsAsync(CustomerIbanMemory memory,
        Expression<Func<BankTransaction, bool>> removedSet, CancellationToken ct)
    {
        var sourceId = memory.SourceBankTransactionId ?? Guid.Empty;
        var kept = Expression.Lambda<Func<BankTransaction, bool>>(Expression.Not(removedSet.Body), removedSet.Parameters);
        var candidates = _db.BankTransactions.AsNoTracking()
            .Where(t => t.LicenseId == memory.LicenseId && t.CounterpartyIbanHash == memory.IbanHash)
            .Where(kept);
        var rows = await (from m in _db.PaymentMatches.AsNoTracking()
                          join t in candidates on m.BankTransactionId equals t.Id
                          where m.LicenseId == memory.LicenseId && m.ActualWpfCustomerId == memory.WpfCustomerId
                                && (m.IbanConfirmedAt != null || t.Id == sourceId)
                          select new { Tx = t, m.IbanConfirmedAt })
            .ToListAsync(ct);
        return rows.Where(r => !Matcher.IsExcluded(r.Tx))
            .Select(r => r.IbanConfirmedAt ?? ConfirmedAt(r.Tx, memory.CreatedAt)).ToList();
    }

    /// <summary>Bir denemeyi koşar; çakışma, bayat seçim ya da tekil indeks ihlalinde (bkz. sınıf özeti) izini atıp BİR kez
    /// yeniden dener. false: iki denemede de satır okunduktan (ya da seçildikten) sonra değişti. Başka her hata (ikinci
    /// indeks ihlali dahil) izi atılıp fırlatılır. IBAN çiftinde ihlal yalnız aynı satıra eşzamanlı ikinci öğretimdir (geniş tekil
    /// <c>(LicenseId, IbanHash, WpfCustomerId)</c>): yeniden deneme satırın çiftini bulur ve tazeler. İki kişiye eşzamanlı öğretim
    /// indekse takılmaz (sınıf özeti, "IBAN çifti satır başınadır").</summary>
    private async Task<bool> RetryOnceAsync(Func<Task> attempt, CancellationToken ct)
    {
        for (var i = 1; ; i++)
        {
            try
            {
                await attempt();
                return true;
            }
            catch (Exception ex) when ((ex is DbUpdateException or StaleCandidateException) && !ct.IsCancellationRequested)
            {
                Discard();
                if (i == 1)
                {
                    // Mesaj DEĞİL yalnız tür adı: istisna mesajı SQL parametresi taşıyabilir.
                    _log.LogInformation("Gölge bağdaştırma: kayıt eşzamanlı bir yazıyla çakıştı ({ErrorType}); taze satırlarla "
                        + "bir kez yeniden deneniyor", ex.GetType().Name);
                    continue;
                }
                if (ex is DbUpdateConcurrencyException or StaleCandidateException) return false;
                throw;
            }
            catch
            {
                Discard();
                throw;
            }
        }
    }

    /// <summary>Düşen denemenin izini atar: bağdaştırıcının yazdığı tabloların izlenen satırları (Added/Modified/Deleted ve
    /// okunmuş Unchanged) ve denemenin eklediği imha kaydı (<see cref="RewindIbanConfirmationAsync"/>; yalnız Added, kaydedilmiş
    /// kayda dokunulmaz) ayrılır. Yeniden deneme onları DB'den taze okur ya da yeniden ekler; kapsamın sonraki SaveChanges'i
    /// düşen yazıyı tekrar denemez, imha kaydı iki kez yazılmaz.</summary>
    private void Discard()
    {
        foreach (var entry in _db.ChangeTracker.Entries()
                     .Where(e => e.Entity is PaymentMatch or PaymentMatchGap or CustomerIbanMemory
                         || (e.Entity is DataDestructionRecord && e.State == EntityState.Added)).ToList())
            entry.State = EntityState.Detached;
    }

    /// <summary>Satırın insan kararı: dekont bağı, gerçek müşteri, karar anı. Satır yoksa üçü de boş.</summary>
    private readonly record struct HumanDecision(Guid? PaymentId, Guid? ActualWpfCustomerId, DateTimeOffset? DecidedAt);

    /// <summary>Kaldırmanın denemeleri arasında taşınan durum: ilk denemenin gördüğü insan kararı, kaydedilen denemenin
    /// yeniden hesaplatacağı hareket (satırı yoksa null) ve sildiği IBAN bağlarının özetleri (denemenin içinde karar katmanı önerilerinin
    /// boşalması, kayıttan sonra kararsız satırların yeniden hesabı onları okur).</summary>
    private sealed class UnmatchAttempts
    {
        public HumanDecision? Seen { get; set; }
        public BankTransaction? Recompute { get; set; }
        public HashSet<string> DeletedBonds { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Elle eşlemenin kaydedilen denemesinin IBAN sonucu ve hareketin özeti (yeniden deneme üzerine yazar). Sonuç
    /// atanmadıysa null: enum'un varsayılanı (<see cref="ManualMatchIbanOutcome.Learned"/>) sessizce yeniden değerlendirme
    /// tetiklerdi.</summary>
    private sealed class ManualMatchAttempt
    {
        public ManualMatchIbanOutcome? Outcome { get; set; }
        public string? IbanHash { get; set; }
    }

    /// <summary>Bir tetiğin yeniden değerlendirmesi: yeniden hesaplanan kararsız satır, bunlardan müşteriye ya da (kişi düzeyi
    /// satırda) kişisine öneri alan ve sınıra takılıp takılmadığı.</summary>
    private sealed record IbanReevaluation(int Reevaluated, int ProposedToCustomer, bool More);

    /// <summary>Seçilen aday, seçim sorgusuyla satırın izlenerek okunması arasında başka bir karara bağlandı. Jetonun
    /// yakaladığı çakışma gibi işlenir: iz atılır, seçim taze satırlarla bir kez yeniden yapılır.</summary>
    private sealed class StaleCandidateException() : Exception("Aday hareket seçildikten sonra başka bir karara bağlandı.");
}
