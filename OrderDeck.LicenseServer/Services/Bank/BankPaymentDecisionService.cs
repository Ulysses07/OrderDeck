using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.ShopperLinking;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.WhatsApp;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Bir değerlendirmenin sonucu (<see cref="BankPaymentDecisionService.EvaluateAsync"/>).</summary>
public enum BankEvaluationOutcome
{
    /// <summary>Gölge yol (S3a planı Karar 1): lisans <c>enabled</c> değil ya da hareket <c>BankQuestionsSince</c>'ten eski;
    /// bugünkü eşleştirme ve gap çözümü koştu, karar ve olay yazılmadı.</summary>
    Shadow,

    /// <summary>Satır zaten karar katmanında (<see cref="PaymentMatch.Decision"/> ≠ None): dokunulmadı.</summary>
    AlreadyDecided,

    /// <summary>Dışlanan kod ya da TL/TRY olmayan hareket.</summary>
    Excluded,

    /// <summary>Öneri, aday ya da dekont adayı var ((4)'te çözülen ya da (6)'da bağlanmayan dekont): insana sorulur.</summary>
    Awaiting,

    /// <summary>Sorulacak bir şey yok: (8) öneri, aday ve dekont adayı yok; (3) açıklaması silinmiş bağsız hareket; (5) yönetici
    /// kararı taşıyan dekontsuz satır (önerisi kalır).</summary>
    Unmatched,

    /// <summary>Dekonta bağlı kapandı: (6) doğrulanmış bağı kurdu ya da (3)/(4) önceden kurulmuş bağı kapattı; soru ve ödeme yok.</summary>
    ClosedByReceipt,

    /// <summary>Hareket artık yok (saklama işi ya da gölge sıfırlaması sildi): hiçbir şey yazılmadı.</summary>
    Missing,

    /// <summary>İki denemede de eşzamanlı bir yazıyla çakıştı ya da karar kilidi alınamadı: hiçbir şey yazılmadı, satır
    /// <c>None</c> kaldı, telafi taraması yeniden dener.</summary>
    GaveUp,
}

/// <summary>
/// Havalenin değerlendirmesi ve insan kararları (banka havalesi spec'i 2026-10-10 §3 "İlk değerlendirme", "Geçişler" ve "Jeton,
/// requestId ve 409", §6; S3a planı Görev 10-12 ve 17, Karar 1-6, 15 ve 19): sink (<see cref="MatchingBankTransactionSink"/>) ve
/// telafi taraması (<see cref="BankMatchSweepJob"/>) her gelen hareket için <see cref="EvaluateAsync"/>'i, taramanın 3. aşaması
/// eşleşmeyen havale için <see cref="ReevaluateUnmatchedAsync"/>'i, panelin ve WPF'in karar uçları
/// (<c>PanelBankTransfersController</c>) <see cref="DeclineAsync"/>, <see cref="DismissAsync"/>, <see cref="RestoreAsync"/>'u,
/// "Evet"i (<see cref="ConfirmAsync"/>, S3b) ve geri almayı (<see cref="RevertAsync"/>, S3b), beklenti ucu
/// (<c>PanelPaymentExpectationsController</c>) tek tahsisin geri alınmasını (<see cref="ReverseAllocationAsync"/>, S3b), panelin dekont
/// onayı (<see cref="PaymentApprovalService"/>) dekont onayının yazımını ve
/// banka yan etkilerini (<see cref="ApproveReceiptAsync"/>, S3b: Aynı/Ayrı ödeme, soru kapanışı, tahsis), dekont onayının gecikmeli
/// bağdaştırma işi (<see cref="PaymentMatchReconcileJob"/>) <c>enabled</c> dalını (<see cref="ReconcileReceiptAsync"/>, S3b) çağırır;
/// <c>Decision</c> yazan tek servistir.
/// <para><b>Hâl tek yerde, gölge yol birebir (Karar 1).</b> Önce lisansın hâli okunur (<see cref="BankQuestionGate.ReadAsync"/>;
/// düz okuma, kill switch'in kilitli okuması S6'da). Lisans <c>enabled</c> değilse ya da hareket <c>BankQuestionsSince</c>'ten
/// eskiyse (ya da <c>Since</c> boşsa) bugünkü <see cref="PaymentMatchReconciler.MatchAndResolveGapAsync"/> değiştirilmeden koşar;
/// karar ve olay yazılmaz. <see cref="BankIbanState.LastTransferAt"/> her değerlendirmede ilerler (§2.5): karar yolunda kaydın
/// içinde, gölge yolda ayrı kayıtla ve jeton çakışmasında bir kez yeniden; durdurulmuş bağlantıda (<c>stopped</c>) ilerlemez
/// (KVKK K-6). Yalnız satır varsa ilerler, satır yaratılmaz; değer <c>max(eski, min(OccurredAt, şimdi))</c>, özet geçersiz olsa
/// da. Yalnız karar yolunda ilerleseydi uzun kapalı bayrakta <c>Disputed</c>/<c>Shared</c> satırı bayat değerle silinirdi.</para>
/// <para><b>Tek kayıt, işlem ve paylaşımlı kilit (Karar 2).</b> Karar yolu satırı izleyerek yazar (jeton
/// <see cref="PaymentMatch.UpdatedAt"/>, bağlam damgalar); satır, karar, IBAN durumu ve <c>Evaluated</c> olayı tek SaveChanges'te.
/// İlişkisel sağlayıcıda açık işlemde ve lisansın karar kilidi paylaşımlı alınarak
/// (<see cref="BankDecisionAppLock.AcquireSharedAsync"/>): karar yazarları birbirini beklemez, gölge sıfırlaması aynı kaynağı özel
/// alır ve uçuştaki değerlendirmeyi bekler. InMemory'de işlem ve kilit yoktur. <b>Kilitten sonra yeniden (S4 planı Karar 2 "Koşul",
/// Karar 3).</b> Yazar kişiye, hâle ve harekete ait okumalarını kilitten SONRA yapar: iskelet hareketi kilitten sonra izlemesiz
/// yeniden okur ve deneme onunla koşar (hareket artık yoksa hareketsiz yol ya da <c>missing</c>), ardından kilit altı kapı yeniden
/// koşar. İnsan kararlarında (<see cref="DeclineAsync"/>, <see cref="DismissAsync"/>, <see cref="RestoreAsync"/>,
/// <see cref="ConfirmAsync"/>) hâl kapısı ve açıkça onayı kaldırılmış hesap (hareketin lisansında ve <c>ObifinAccountId</c>'sinde
/// <see cref="BankAccount"/> satırı var, <c>ApprovedAt</c> boş: 409 <c>matching-stopped</c>, K-6); değerlendirmede, <c>Unmatched →
/// Awaiting</c>'de ve gecikmeli bağdaştırmada (orada <c>Since</c> sınaması da) aynı hâl ve hesap okuması, tutmazsa yazımsız sonuç
/// (<see cref="BankEvaluationOutcome.GaveUp"/>, false, gölge yol). Silme, durdurma ya da hesap reddi kilidi özel alırsa uçuştaki
/// yazım biter, sonraki yazar onun commit'ini görür: silinmiş açıklamadan kanıt, durdurulmuş bağlantıda karar yazılmaz. Kapsam
/// dışı: üç hâlde açık uçlar (geri alma, bağ kaldırma; §2.7) kilit altı kapı almaz, yalnız yeniden okur. Dekont onayı kilitten sonra
/// dekontu izlemesiz ayrı örnekle, hâli ve dekontun kişisini yeniden okur (<see cref="ApproveBankReceiptOnceAsync"/>).</para>
/// <para><b>RCSI'da hakem jetondur (tasarım §2.4).</b> Karar katmanı kilidinin açık <c>Decision</c> denetimleri (eşleştiricinin
/// yeniden hesabı, bağdaştırıcının aday seçimi ve bayat seçim denetimi, aynı IBAN'ın yeniden değerlendirmesi, taramanın 2. aşaması)
/// satırı düz okur: prod'da RCSI açık, uçuştaki (commit olmamış) karar yazımını beklemezler ve satırın eski sürümünü görürler. Onu
/// yalnız jeton yakalar: arka plan yazısının UPDATE'i satırın kilidinde bekler, commit'ten sonra WHERE'deki <c>UpdatedAt</c> tutmaz.
/// Bu yüzden <c>Decision</c> yazan her yol satırı izleyerek yazar ve bağlam jetonu ilerletir; küme tabanlı <c>Decision</c> yazımı
/// (<c>ExecuteUpdate</c>, ham <c>UPDATE … SET</c>) yoktur, olsaydı jetonu atlayıp bayat okumayla verilmiş arka plan yazısını
/// kaydettirebilirdi (sözleşme testi <c>DecisionWriteConventionTests</c>, RCSI kanıtı
/// <c>BankDecisionTokenRcsiRelationalTests</c>).</para>
/// <para><b>Bir kez yeniden deneme, temiz izleyiciyle (Karar 3).</b> Tetikler: jeton çakışması, tekil indeks ihlali (2601/2627:
/// hareket başına tek satır, filtreli <c>PaymentId</c>, gap, IBAN durumu, IBAN bağı, "Evet"in <c>ReferansNo</c>'su), 547 (sıfırlama
/// hareketi sildi), kilit zaman aşımı (<see cref="BankDecisionBusyException"/>) ve kilitlenme kurbanı (1205; S3b planı Karar 4: "Evet"
/// çok tablolu yazar; kayıttaki ya da kilitli okumadaki, varsayılan yürütme stratejisinin sardığı biçimde de: <see cref="IsRetryable"/>).
/// İzleyici boşaltılır (<c>ChangeTracker.Clear</c>), hareket, hâl ve satır taze okunur, iş baştan kurulur; bağdaştırıcının iz atması
/// olayı ve IBAN durumunu kapsamadığı için kullanılmaz. İkinci başarısızlıkta hiçbir şey yazılmaz, uyarı logu yalnız hareket Id'sini,
/// hata türünü ve SQL numarasını taşır (§12; S3b planı Karar 4: numara kilitlenme kurbanını tekil indeks ihlalinden ayırır; tür adı
/// varsayılan stratejide <see cref="InvalidOperationException"/>, sarmalamayan stratejide ikisinde de <see cref="DbUpdateException"/>),
/// satır <c>None</c> kalır ve taramanın 1b'si telafi eder (<see cref="BankEvaluationOutcome.GaveUp"/>). Başka her hata izleyici
/// boşaltılıp çağırana çıkar. Çağıranın bağlamında bekleyen değişiklik bulunmaz (sink alt kapsamı, tarama, istek kapsamı).</para>
/// <para><b>Dallar (Karar 4), sırasıyla; ilk tutan karar verir.</b> (1) Satır karar katmanındaysa dokunulmaz (idempotens).
/// (2) Dışlanan hareket (<see cref="PaymentMatcher.IsExcluded"/>: kod, yön, sıfır tutar ya da TL/TRY olmayan para birimi;
/// açıklamadan bağımsız) <c>Excluded</c> olur: kanıt <c>excluded:{neden}</c>, öneri ve aday yok, kural hesaplanmaz. İnsan kararı
/// ya da dekont bağı taşıyan satıra hesap yazılmaz (eşleştiricinin kilidi): kararın alanları kalır.
/// (3) Açıklaması silinmiş hareketin önerisi hesaplanmaz (tasarım §3, §12): dekonta bağlıysa <c>ClosedByReceipt</c>, bağın alanları
/// kalır; değilse <c>Unmatched</c> ve gölgeden kalan öneri boşalır (decline kuralı: öneri, katman, güven, kanıt, IBAN desteği;
/// silinen metnin izi kalmaz). Satırı olmayan hareketin satırı öneri yok olarak doğar.
/// (4) <b>Önceden dekonta bağlanmış <c>None</c> satır</b> (tasarım §3; bağ bayrak kapalıyken onay bağdaştırmasıyla kurulmuş: S3b'den
/// beri <c>enabled</c> lisansta <c>Since</c>'ten yeni tek adayı, sink düşmüş olsa da, onay işi kararla aynı kayıtta kapatır,
/// <see cref="ReconcileReceiptAsync"/>; bu dal bayrak kapalıyken kurulmuş bağlar ve onay işinin bilinen kalıntısı için yedek kalır,
/// aşağıda "Gecikmeli bağdaştırmanın <c>enabled</c> dalı") §4.4'ün doğrulama kuralıyla değerlendirilir
/// (<see cref="PaymentMatchReconciler.ExistingLinkVerifiedAsync"/>: durum <c>ConfirmedByHuman</c>, dekontun gönderen adı
/// açıklamada ya da dekont yönetici elle eşlemesine iliştirilmiş, yani hareketin en yeni elle eşleme ya da kaldırma denetimi elle
/// eşleme; bağdaştırıcı kararlı satıra yalnız aynı kişinin dekontunu iliştirir, Karar 12). Bağ doğrulanmışsa
/// <c>ClosedByReceipt</c>: soru ve ödeme yok, alanlar kalır. Değilse bağ aynı kayıtta çözülür: dekont gap'e döner
/// (<see cref="PaymentMatchReconciler.ReturnPaymentsToGapsAsync"/>; gap'i varsa yeniden açılır, yoksa <c>UnlinkedByAdmin</c> gap'i
/// yazılır, Karar 19), karar alanları (dekont, gerçek müşteri, karar anı, IBAN doğrulama işareti) boşalır, hesap yazılır, satır
/// <c>Awaiting</c> olur. Çözülen dekont adaydır ve koşul 8'in girdisidir: kişisi önerinin kişisi değilse, bilinmiyorsa ya da öneri
/// yoksa <c>ReceiptOtherCustomer</c>. Girdi gap planından gelmez: aynı kayıtta açılan gap planda görünmez, plan da kaydedilmiş
/// dekont bağını görüp vazgeçer. Öneri varken çözülen dekont koşul 6(b)'nin de girdisidir: commit'ten sonra bağsız onaylı ödemedir,
/// ama izler kaydedilmiş hâli okuyup onu bu satıra bağlı görür; izin kuralı ona ayrıca uygulanır. <c>PaymentId</c>'si dolu satır
/// hiçbir yolda <c>Awaiting</c> olmaz.
/// (5) Karar anı dolu, dekontu yok (pencerede, değerlendirmeden önce yönetici elle eşlemesi, Karar 12): <c>Unmatched</c>, alanlar
/// kalır, uyarı logu (yalnız hareket Id'si).
/// (6) Eşleştiricinin hesabı (<see cref="PaymentMatcher.ComputeAsync"/>; izleyiciye dokunmaz) satıra yazılır
/// (<see cref="PaymentMatcher.Apply"/>) ve gap planı okunur (<see cref="PaymentMatchReconciler.PlanGapAsync"/>, yazmaz): açık bir
/// dekont gap'i bu havaleyi tek aday buluyorsa ve bağ doğrulanmışsa (<see cref="PaymentMatchReconciler.ConfirmsAsync"/>: öneri
/// dekontun kişisi ya da gönderen adı açıklamada) bağ, gap kapanışı ve IBAN (<c>HumanApproval</c>;
/// <see cref="PaymentMatchReconciler.LinkVerifiedAsync"/>) kararla aynı kayıtta yazılır, sonuç <c>ClosedByReceipt</c>. Doğrulanmamışsa
/// bağ kurulmaz, gap açık kalır, dekont adaydır ve koşul 8 tutmaz. Hareketin son elle eşleme/kaldırma denetimi kaldırmaysa
/// (kaldırılan dekont bağı ya da dekontsuz elle karar; <see cref="PaymentMatchReconciler.AdminUnlinkedAsync"/>) bağ doğrulanmış
/// olsa da kurulmaz: yöneticinin kaldırdığı bağ kendiliğinden geri gelmez; dekont doğrulanmamış gibi sorulur.
/// (7) Öneri, aday ya da bağlanmayan dekont adayı varsa <c>Awaiting</c>, (8) yoksa <c>Unmatched</c>.</para>
/// <para><b>Kural (soran dallar: (4)'ün çözülen kolu, (7), (8)).</b> <see cref="BankAutoApproveRule.Evaluate"/>'in girdisi: öneri
/// kişisinde beklenti (<see cref="PaymentExpectationReader"/>, havalenin tutarıyla), çift ödeme izleri
/// (<see cref="BankPaymentTraces.ForTransferAsync"/>; (4)'ün aynı kayıtta çözdüğü dekont dahil), asıl kayıt, satış senkronu hazırlığı
/// (<see cref="SalesModeGate.AutoApproveReadyAsync"/>), IBAN durumu ve dekont adayı (koşul 8); önerisizde adayın nedenleri kanıttan
/// (<c>iban-memory-shared:</c> → <c>IbanShared</c>, <c>conflict:</c> → <c>IbanOtherCustomer</c>). <c>BankAutoApproveEnabled</c>
/// açık ve kural tutsa da S3a onaylamaz (S6): kuralın sonucu yalnız olayın ölçüm değeridir (<c>WouldAutoApprove</c>). Öbür dallarda
/// kural hesaplanmaz.</para>
/// <para><b>Yazım.</b> Satıra dalın alanları (hesap, bağ ya da bağın çözülmesi), karar, <c>DecisionRevision = 1</c>, sorma
/// nedenleri ve <c>DecidedVia</c>. <c>DecidedAt</c>'i yalnız (6)'nın doğrulanmış dekont bağı yazar, bağın anı olarak (Karar 5:
/// yalnız dekont ya da elle bağın anıdır). Olay <c>Evaluated</c> (sistem, yüzey, hareket): satırın önerisi (<c>WpfCustomerId</c>),
/// nedenler, <c>WouldAutoApprove</c> (Karar 19: <c>Awaiting</c>'de kuralın sonucu, <c>Unmatched</c> ve <c>ClosedByReceipt</c>'te
/// yanlış, <c>Excluded</c>'da boş), <c>RuleVersion</c>; kuralı hesaplayan dallarda tutar kuralının kendi seçimi
/// (<see cref="PersonExpectations.RulePick"/>; tek seçimde <c>ExpectationId</c>) ve <c>OrderSetReliable</c> (varsayılan seçimin
/// kümesi, Karar 9; öneri yoksa boş), öbürlerinde bunlar boş, satırın önerisi dolu olsa da: Karar 9'un "öneri varken dolu" kuralı
/// yalnız kuralı hesaplayan dallarda geçerlidir (<c>ClosedByReceipt</c>, (5)'in <c>Unmatched</c>'i ve <c>Excluded</c> soru değildir,
/// "Evet" ve kart yoktur). Olayı okuyan ölçüm <c>WpfCustomerId</c> doluysa <c>OrderSetReliable</c>'ın da dolu olduğunu varsaymaz.
/// <c>DetailsJson</c> <c>{decision, proposed, expectations:[{id, version, remaining}], requested, receiptPaymentId, gapId}</c>:
/// <c>decision</c> satırın vardığı karar, küçük harf (S3c planı Karar 9 c; ölçümün soru nüfusu; <c>Reevaluated</c>'da hep
/// <c>awaiting</c>); <c>proposed</c> satırın önerisi yazıldı mı (olayın <c>WpfCustomerId</c>'siyle aynı kaynak; KVKK silmesi o alanı
/// boşaltır, ölçüm önerili soruyu buradan okur, S4 planı Karar 7); <c>requested</c> tek uygun beklentinin havaleye eşit olmayan
/// kalanı (<c>AmountMismatch</c> metninin X'i); <c>receiptPaymentId</c> ve <c>gapId</c> dekont adayı ve onu tutan gap ((4)'te
/// çözülen dekont, (6)'da bağlanmayan planın dekontu: doğrulanmamış ya da yöneticinin bağ kaldırdığı harekette; <c>Unmatched</c>
/// yeniden değerlendirmesinde gap planının dekontu, doğrulanmasına bakılmadan: plan yalnız koşul 8'in girdisidir, bağ kurulmaz; o
/// yolda plan bugün hep boştur, aşağıda), öbür dallarda boş. Olay ve satır ham açıklama, ad ve IBAN taşımaz (§2.6, §12).</para>
/// <para><b><c>Unmatched → Awaiting</c> ayrı yoldan, kilit gevşemez (tasarım §3 "Geçişler"; Karar 15).</b> Karar katmanı kilidi
/// <c>Unmatched</c>'ı da kapsar: eşleştirici, bağdaştırıcı ve taramanın 2. aşaması ona dokunmaz, <c>Decision ≠ None</c> denetimi
/// "None ya da Unmatched" diye gevşetilmez. IBAN hafızası değişince eşleşmeyen havaleyi <see cref="ReevaluateUnmatchedAsync"/>
/// yeniden değerlendirir; tetik taramanın 3. aşaması (<see cref="BankMatchSweepJob"/>, saatlik) ve bağ öğreten ya da tazeleyen "Evet"
/// (commit'ten sonra; S3b planı Karar 24).
/// Bağdaştırıcıya bağımlılık eklenmez: yönetici yolu yalnız <c>None</c> satırın bağını değiştirir (Karar 12), tarama telafi eder.
/// Seçim, taze satırda yeniden sınanır: <c>enabled</c> lisans, <c>Decision = Unmatched</c>, dekont ve karar anı boş, açıklaması
/// silinmemiş, dışlanmamış, <see cref="PaymentMatchReconciler.ReevaluationSince"/> penceresinde ve hareketin olaylarında
/// <c>Declined</c> ya da <c>Reverted</c> yok ("Hayır" denmiş ya da onayı geri alınmış satıra dokunulmaz, reddedilen müşteri yeniden
/// sorulmaz). "Özetin aynı lisansta satırdan yeni bağı var" ölçütü tetiğindir (taramanın seçimi; "Evet"in öğrettiği bağ). Hesap
/// eşleştiricinin <see cref="PaymentMatcher.ComputeAsync"/>'i, kanıt <see cref="PaymentMatcher.ReevaluationEvidenceSuffix"/> ekiyle;
/// gap planı yalnız koşul 8'in girdisidir, bağ kurulmaz. Plan bu yolda bugün hep boş döner: satır karar katmanında olduğu için
/// dekontun aday seçimi hareketi alınmış sayar (<c>taken</c>, bağdaştırıcıdaki kilit),
/// <see cref="PaymentMatchReconciler.PlanGapAsync"/> onu tek aday bulamaz. Bu yüzden yeniden değerlendirmede koşul 8 tutmaz,
/// <c>Reevaluated</c> olayının <c>receiptPaymentId</c>'si ve <c>gapId</c>'si boş kalır, soruya dönüş fiilen öneri ya da adayladır
/// (tasarım §3'ün ölçütü); satırın dekont adayları listeye yalnız izlerden gelir (<see cref="BankPaymentTraces.ForTransferAsync"/>;
/// S3a planı Görev 15). Öneri, aday ya da dekont adayı (gap planı) çıkarsa satır <c>Awaiting</c> olur ((7) ile aynı ölçüt): hesap
/// yazılır, revizyon bir artar, nedenler kuraldan yeniden, <c>DecidedVia</c> tetiğin yüzeyi, karar anı boş kalır (Karar 5); olay
/// <c>Reevaluated</c>, <c>Evaluated</c>'ın alanları ve <c>DetailsJson</c> biçimiyle (kural hesaplandığı için beklenti ve
/// <c>OrderSetReliable</c> önerinin kişisinden). Yeniden değerlendirme hiç otomatik onay üretmez:
/// <c>WouldAutoApprove</c> açıkça yanlıştır, kuralın sonucu değil (§3 "bir kez sorulmuş havale bir daha otomatik onaylanmaz").
/// Hiçbiri çıkmazsa yalnız kanıt (ve jeton) yazılır: satır bağdan yeni olur, taramanın seçiminden düşer; revizyon ve olay yok.
/// İşlem, paylaşımlı karar kilidi ve bir kez yeniden deneme <see cref="EvaluateAsync"/>'inkiyle aynıdır: araya giren karar (ör.
/// yayıncının kapatması) commit ederse jeton kaydı reddeder, yeniden deneme satırı <c>Unmatched</c> bulmaz ve dokunmaz.</para>
/// <para><b>İnsan kararları: "Hayır", "Müşteri ödemesi değil", "Geri aç" (tasarım §3 "Jeton, requestId ve 409", §6; Karar 2, 3, 5,
/// 6, 19).</b> Uç banka lisansını ve hâli sınar; servis aynı iskeletle yazar (<see cref="InDecisionTransactionAsync{T}"/>: işlem,
/// paylaşımlı karar kilidi, tek SaveChanges, bir kez yeniden deneme). Her denemede hareket taze okunur: yoksa ya da banka lisansında
/// değilse bulunamadı (404); hâl yeniden okunur (uçla karar arasındaki <c>disable</c> ya da durdurma: <c>stopped</c> 409
/// <c>matching-stopped</c>, <c>off</c> 409 <c>questions-off</c>). Sonra sıra şarttır (Karar 6): önce satır, sonra bu hareketin bu
/// istek kimliğiyle yazılmış olayı; varsa ilk yanıt döner (200, Karar 19: olayın <c>DetailsJson</c>'ındaki
/// <c>{decision, decisionRevision}</c>, araya başka karar girse de) ve hiçbir şey yazılmaz. RCSI'da yinelenen istek (WPF'in
/// dayanıklılık katmanı) ilkinin commit'ini iki okuma arasında ya da jeton çakışmasından sonraki denemede görür, kendi yanıtına 409
/// almaz. Gönderilen revizyon güncel değilse taze satır <c>Awaiting</c> ise 409 <c>stale</c> (insan yanıtı satırı
/// <c>Awaiting</c>'den çıkarır, hiçbir insan eylemi oraya getirmez: revizyonu sistem artırmıştır, "başka yerde yanıtlandı" yanlış
/// olurdu; tasarımdan ayrılır), değilse 409 <c>already-decided</c>: satırın kararı, revizyonu, <c>DecidedVia</c>'sı ve kararın anı
/// (hareketin son karar olayının anı, Karar 5; S3b planı Karar 19: <see cref="BankDecisionActions.DecisionActions"/>, <c>TxId</c>
/// taşıyan karar dışı olay sayılmaz; <see cref="LastDecisionAtAsync"/>). Geçersiz geçiş (decline yalnız
/// <c>Awaiting</c>'den, dismiss <c>Awaiting</c> ya da <c>Unmatched</c>'ten, restore <c>Dismissed</c>'tan) revizyon tutsa da 409
/// <c>stale</c>; satırı olmayan ya da karar katmanına girmemiş (<c>None</c>) hareket de: kimse karar vermedi, "başka yerde
/// yanıtlandı" yanlış olurdu. Revizyon aynı, jeton değişmişse (saklama işinin kanıt boşaltması, KVKK silmesi, birleştirme) kayıt
/// düşer, bir kez taze satırla yeniden denenir; yine çakışırsa 409 <c>stale</c> ve hiçbir şey yazılmaz (Karar 3).
/// Karar satırı izleyerek, olayla tek SaveChanges'te yazılır: revizyon +1, <c>DecidedVia</c> çağıranın yüzeyi; karar anı yazılmaz
/// (Karar 5). Olay aktörü, personel Id'sini, yüzeyi (<see cref="BankActor"/>) ve istek kimliğini taşır; <c>DetailsJson</c> yalnız
/// <c>{decision, decisionRevision}</c>, ham açıklama, ad, IBAN ve not yazılmaz (§2.6, §12). "Hayır" satırı <c>Unmatched</c> yapar,
/// öneri alanları ve sorma nedenleri boşalır, <c>Status = NoProposal</c> (bugünkü kaldırma kuralı); olayın müşterisi reddedilen
/// öneridir ve <see cref="RefusalEvents"/> o havaleyi bir daha sordurmaz. Öneriyi IBAN hafızası destekliyor ve hareketin özeti varsa
/// IBAN durumu <c>Disputed</c> olur (§2.5): satır yoksa yazılır, varsa işaretlenir; son havale
/// <c>max(eski, min(OccurredAt, şimdi))</c>. Eşzamanlı ilk ekleme tekil indekste düşer, yeniden deneme var olan satırı işaretler.
/// "Müşteri ödemesi değil" gerekçeyi ve yalnız <c>Other</c>'da en çok <see cref="DismissNoteMaxLength"/> karakterlik notu satıra
/// yazar, olay gerekçenin adını (<c>ReasonCode</c>) taşır, notu taşımaz. "Geri aç" satırı <c>Unmatched</c> yapar, gerekçe ve not
/// boşalır (veri küçültme); öneri alanları ve sorma nedenleri decline'ın kuralıyla boşalır (S3b planı Karar 23: §3'te
/// <c>Unmatched</c> = öneri ve aday yok; geri açılan satır yeni bağda yeniden sorulabilir). Öneri alanlarına "Hayır" ve "Geri aç"
/// dokunur. Çakışma logu eylemi, hareket Id'sini, hata türünü ve SQL numarasını taşır (S3b planı Karar 4).</para>
/// <para><b>"Evet" (tasarım §3, §4.1, §6 <c>confirm</c>; S3b planı Görev 7, Karar 4-7).</b> İnsan kararlarının iskeleti ve sırası
/// (<see cref="ConfirmAsync"/>): hâl kapısı, satır, aynı isteğin ilk yanıtı (<see cref="BankDecisionReply.Replayed"/>: commit sonrası
/// etkiler yalnız yeni yazımda koşar, Karar 5), satırsız ya da <c>None</c>'da <c>stale</c>, revizyon (<c>Awaiting</c>'de
/// <c>stale</c>, değilse <c>already-decided</c>), geçiş yalnız <c>Awaiting</c> ya da <c>Unmatched</c>'ten. Dekonta bağlı satır
/// (<c>PaymentId</c> dolu) revizyon tutsa da <c>stale</c>: "Evet" ikinci bir ödeme yazıp bağı ezerdi. Müşteri deneme içinde asıl
/// kayda çözülür (birleştirme yarışı); asıl kayıt silinmişse (<c>PurgedAt</c>) <see cref="BankDecisionReplyKind.CustomerPurged"/>,
/// hiçbir şey yazılmaz (Karar 6; IBAN talebi müşteriyi silmez ama kararın müşterisini boşaltır, onun bayat "Evet"ini revizyon
/// durdurur: S4 planı Görev 3, 8). Kişinin beklentileri havalenin tutarıyla okunur
/// (<see cref="PaymentExpectationReader.ReadAsync"/>): kişide canlı kira varsa ya da seçilen bir kayıt listede değilse veya
/// sürümü değiştiyse <c>stale</c> (Karar 5). Bütün sınamalar yazımdan öncedir; yazım tek SaveChanges'tedir (§4.1'in sırası, S3b
/// planı Görev 8): (1) elle eşlenmiş <c>Unmatched</c> satırda (karar anı dolu, dekontsuz) önceki karar başka müşteri satırındaysa izi
/// kaldırma kuralıyla sarılır (Karar 2; satır düzeyi, aynı kişinin öbür satırı da; öğretilen çift imhasız silinir, tazelenen geri
/// çekilir, kalanı yoksa imha kaydıyla silinir; silinen bağdan türeyen öbür öneriler boşalır: "Geri alma ve bağ kaldırma"daki
/// "Silinen bağdan türeyen öneriler"), aynı satırda ize dokunulmaz; (2) banka satırı (<c>Source = Bank</c>,
/// <c>Approved</c>, <c>BankHuman</c>, tutar ve ödeme anı hareketin, gönderen adı ve <c>PdfHash</c> boş,
/// <c>ReferansNo = bank:{tx:N}:{n}</c>, n = 1 + o harekete yazılmış banka satırı, <c>Rejected</c> dahil; onaylayan kiracı, personelde
/// personel; müşteri asıl kayıt; <c>ShopperId</c> kanıtla seçilen kayda çözülen ayrılmamış bağlantıların tek shopper'ı, yoksa ya da
/// birden çoksa boş; Karar 7); (3) karar satırı (<c>Approved</c>, durum <see cref="PaymentMatchReconciler.HumanStatusAsync"/>'in
/// kuralıyla, ödeme, gerçek müşteri, karar anı = onayın anı, yüzey, revizyon +1); (4) IBAN çifti
/// (<see cref="PaymentMatchReconciler.ConfirmIbanAsync"/>: geçerli özet ve dışlanmamış harekette <c>BankConfirm</c>, kararın işareti)
/// ve öğretince IBAN durumu (<c>Disputed</c> kalkar, son havale ilerler, iki ya da daha çok kişide <c>Shared</c>; satır kişi
/// sayımından önce okunur ve her öğretimde yazılır: eşzamanlı iki "Evet" bu satırda sıralanır, kaybeden taze sayımla yazar; Karar 2),
/// öğretmeyen "Evet" IBAN durumuna dokunmaz; (5) tahsis ve kayıt
/// jetonları (Karar 8: <see cref="PaymentAllocationWriter.ConfirmUnits"/>, <see cref="PaymentExpectationMath.AllocateConfirm"/>,
/// seçilen birimlerin kapsamlarının vazgeçilmemiş bütün kayıtları okunan sürümden +1; <c>cumulative</c> ve <c>legacy</c> seçimi tahsis
/// üretmez); tahsis kalanı kapattığı birimi seçmiş başka ödemenin bekleyen <c>Shortage</c> sorusunu aynı kayıtta kaldırır
/// (<see cref="ShortageTracker.LiftOnAllocationAsync"/>, S3d planı Görev 9, Karar 19: bağsız adım <c>Waiting</c>, bağlı adım
/// <c>Bound</c> ya da eşikte <c>Threshold</c>); (6) kargo adımları: doğum nedeni tahsisten önce, ödeme öncesi okumadan (S3d planı
/// Görev 5, Karar 5-6, <see cref="PaymentShipmentSteps.BirthAsync"/>: sıra <c>OrderSetUnknown</c>, <c>OrdersChanged</c>, <c>Shortage</c>,
/// <c>RecipientPays</c>; seçimin güncel borcu birimlerin kalanlarından; alıcı-öder sorusu kişinin bayrağı ve lisansın bugünkü kargo
/// ayarıyla), adımlar <see cref="PaymentShipmentSteps.AddAsync"/> ile (Karar 25): ödeme × müşteri satırı başına, hepsi aynı nedenle;
/// neden yoksa <c>Waiting</c> (koşucu kendiliğinden bağlar), varsa <c>NeedsDecision</c>; donmuş küme seçilen kira kayıtlarından;
/// kümesiz onayda siparişsiz adım; (7) <c>Confirmed</c> olayı (aktör, personel, yüzey, hareket, ödeme, tek seçimde beklenti, müşteri,
/// istek kimliği; <c>OrderSetReliable</c> insanın seçtiği kümenin değeri, S3d Karar 5; <c>DetailsJson</c> Karar 26, S3d Karar 27 ve
/// S3c Karar 9 c: <c>{decision, decisionRevision, kind, reeval, confirmsProposal, memoryId, learnedFrom, expectations[{id, version,
/// amount}], amount, shippingReason, shrunk[{id, amount, dropped}], difference}</c>: <c>confirmsProposal</c> seçilen kişi kişi
/// düzeyinde önerinin kişisi mi (önerisiz satırda yanlış), doğum nedeni küçük harf, kendiliğinden bağlanan küçülmüş kayıtlar, fazla ödemeli
/// <c>OrdersChanged</c>'ın farkı, boşlar da yazılır; tür öneri onayı <c>proposal</c>, öneri varken başka müşteri
/// <c>other-customer</c>, önerisiz soruda adaylardan <c>candidate</c>, öbürü <c>manual</c>). Jeton çakışmasında iskelet izleyiciyi
/// boşaltıp baştan kurar (§4.1: "yeniden yükle, deltayı ekle" yok). Commit'ten
/// sonra, yalnız yeni yazımda (<see cref="BankDecisionReply.Replayed"/> yanlış): <c>PaymentApproved</c> etiketi (shopper'ın telefonu,
/// shopper'sız satırda asıl kaydın; <see cref="PaymentDecisionEffects.LabelAsync"/>), banka satırının shopper'ına onay push'u
/// ("Ödemen alındı.", data <c>{type=payment-approved, source=bank, paymentId, licenseId}</c>; tasarım §10, S3c planı Karar 3:
/// <see cref="PaymentDecisionEffects.NotifyShopperAsync"/>, metin ödemenin kaynağından), "Evet" çift öğrettiyse ya da tazelediyse
/// aynı özetin eşleşmeyen satırlarının yeniden değerlendirmesi (Karar 24) ve nedensiz (<c>Waiting</c>) kargo adımlarının (tahsisin
/// kaldırdığı <c>Shortage</c> sorusundan <c>Waiting</c>'e dönenler dahil) koşucuya kuyruklanması (<see cref="ShippingStepTrigger"/>;
/// S3d planı Görev 7, Karar 7: kuyruğa alınamazsa log, karar kalır, 5 dakikalık iş telafi eder); <c>PaymentMatchReconcileJob</c>
/// yok.
/// <c>payments/since</c> banka satırını süzmez (§8).</para>
/// <para><b>"Evet"in dekont kolları (tasarım §4.4 "Evet" sayfası; S3b planı Görev 9, Karar 10 ve Görev 9 eki K-9a).</b> İstek dekont
/// taşıyorsa (<c>receiptPaymentId</c>) dekontun ekranda görülen hâlini de taşır (<c>receiptStatus</c>: <c>requests</c>'in gösterdiği
/// <c>pending</c> ya da <c>approved</c>; uç ikisini birlikte doğrular); sıra müşterinin ve seçilen isteklerin sınamalarından sonra
/// sürer. Telde dekontun ekranda görülen hâli dekontun jetonudur (karar satırının <c>decisionRevision</c>'ı, kayıtların sürümü gibi).
/// Dekont izlenerek okunur (<c>Status</c> jetonu okunduğu andaki değeriyle: eşzamanlı dekont kararı kayıtta düşer, iskelet yeniden
/// dener); okunan hâl ekranınkinden farklıysa ya da dekont havalenin aday dekontu değilse
/// (<see cref="BankTransferReader.ReceiptCandidatesAsync"/>, listenin ve <c>requests</c>'in kuralı: aynı tutar, ±2 gün, seçilen kişinin
/// ya da müşterisi bilinmeyen, bekleyen ya da hiçbir harekete bağlanmamış onaylı; ilk değerlendirmenin dekontu kişisine bakılmadan)
/// <c>stale</c>, hiçbir şey yazılmaz. Karşılaştırma her denemededir: dekont kararı (ör. panel onayı) isteğin ilk okumasından önce de
/// commit etse, jetonda kaybedilen kaydın yeniden denemesinden önce de aynı 409 döner; kol sessizce değişmez ("Bu dekontu onayla"yı
/// gösteren ekran "Bu dekontun havalesi" olmaz, tersi de). Bayat ekran böylece hep 409 alır (panelin onayı bu soruyu kapattıysa
/// revizyon sınaması önce gelir); para bir kez onaylanır. Kol okunan, ekranınkine eşit hâlden çıkar.
/// <b>Bekleyen dekontta "Bu dekontu onayla":</b> yeni satır yazılmaz; dekont <c>BankHuman</c> damgasıyla onaylanır
/// (<see cref="PaymentApprovalService.StampApproval"/>: onayın anı, onaylayan kiracı, personelde personel) ve harekete bağlanır
/// (<c>BankTransactionId</c>); müşterisine (türetme kuralının alanı) dokunulmaz. Kararın müşterisi seçilen asıl kayıttır; karar
/// <c>Approved</c>, ödemesi dekont; IBAN (Karar 2), tahsis, kargo adımı ve olay düz "Evet"in kuralıyla, dekontun Id'siyle (tür
/// <c>receipt-approve</c>); Aynı/Ayrı ve soru kapanışı koşmaz. Commit'ten sonra etiket düz "Evet"in kuralıyla (tasarım §4.1:
/// shopper'ın telefonu, shopper'sız dekontta onaylanan asıl kaydınki) ve dekont onayının bugünkü push'u ("Dekontun onaylandı.":
/// dekontu yükleyen müşteriye doğru metin); Karar 24'ün tetiği ve kargo koşucusunun tetiği (S3d Karar 7) düz "Evet"teki gibi, gölge
/// bağdaştırma işi yok.
/// <b>Onaylı dekontta "Bu dekontun havalesi":</b> seçilen istek varsa <see cref="BankDecisionReplyKind.InvalidRequest"/> (400:
/// ödeme, tahsis ve adım yoktur; <c>confirm</c>'de servisin tek 400'ü, Karar 4; jetondan sonra sınanır, bayat ekran buraya varmadan
/// <c>stale</c> alır: yalnız gerçek istemci hatası); satır <c>ClosedByReceipt</c>, ödemesi dekont, dekontun açık
/// gap'i çözülür; dekonta dokunulmaz (<c>BankTransactionId</c> yazılmaz, S3a'nın <c>ClosedByReceipt</c>'i gibi). Kararın müşterisi
/// (gerçek müşteri, durum, IBAN hedefi, olayın müşterisi) dekontun çözülen müşterisidir (<see cref="BankPaymentTraces.CustomersOfAsync"/>;
/// bağdaştırmanın bağı gibi, ilk değerlendirmenin başka kişideki dekontunda da), bilinmiyorsa isteğin asıl kaydı; deneme içinde asıl
/// kayda çözülür, silinmişse <see cref="BankDecisionReplyKind.CustomerPurged"/> (Karar 6'nın reddi kararın müşterisine de). IBAN öbür
/// <c>ClosedByReceipt</c> yolları gibi gölge öğrenmeyle (<see cref="PaymentMatchReconciler.LearnIbanAsync"/>, <c>HumanApproval</c>;
/// dışlanan harekette öğretilmez), IBAN durumuna dokunulmaz: <c>BankConfirm</c> öğretseydi bağ kaldırmadan sonra yükseltme ve kalkan
/// <c>Disputed</c> geri alınmış karardan kalırdı. Olayın türü <c>receipt-link</c>, seçilen istek yok (adım doğmaz: kargo alanları ve
/// <c>OrderSetReliable</c> boş); commit sonrası etki yok (dekontun
/// onayı ve etkileri zaten oldu; yeni bağı taramanın 3. aşaması görür). İki kol da elle eşlenmiş satırda kararın müşterisi önceki
/// kararınkinden farklıysa önceki kararın izini önce sarar (Karar 2) ve silinen bağdan türeyen öbür önerileri boşaltır ("Geri alma ve
/// bağ kaldırma"daki "Silinen bağdan türeyen öneriler").</para>
/// <para><b>Dekont onayı (tasarım §4.4, §2.7, §5.3; S3b planı Görev 10, Karar 9, 11; kontrolcü kararı K-10a).</b> Panelin dekont
/// onayının yazımı (<see cref="ApproveReceiptAsync"/>; commit sonrası iş, etiket ve push'u <see cref="PaymentApprovalService"/> koşar,
/// yalnız onayda). Düz dekont onayı <see cref="PaymentApprovalSource.ReceiptHuman"/> damgası yazar
/// (<see cref="PaymentApprovalService.StampApproval"/>: onaylayan kiracı, personelde personel; Karar 11 h). <b>Bankasız lisans</b>
/// (bağlantısız, <c>Since</c>'siz ve banka ödemesiz: tanım panelin lisansıyla tek, <see cref="BankTransferReader.BankLicenses"/>;
/// kontrolcü kararı K-15a, S3b Görev 15) bugünkü yolu koşar: banka okuması, işlem ve kilit yok, jeton çakışması <c>not-pending</c>
/// (Karar 11 g); orada aday olamadığı için "Aynı" bayat seçimdir (409 <c>stale</c>), "Ayrı" düz onaydır. <b>Banka lisansında</b> Aynı/Ayrı
/// araması üç hâlde de koşar (<see cref="BankPaymentTraces.BankApprovedLikeAsync"/>: aynı tutar, ±2 gün, dekontun kişisinin banka
/// kaynaklı onaylı ödemesi, kişisi bilinmeyen dekontta lisansın hepsi; Karar 11 a-b): <c>Payments</c> kilitli okunur, uçuştaki
/// "Evet"in ödemesini bekler (Karar 11 c). İşlem ve paylaşımlı karar kilidi yalnız bayrak açıkken (<c>enabled</c>, <c>stopped</c>) ya
/// da aday varken açılır; bayrak kapalı ve adaysız istek işlemsiz düz onaydır, adaylı istekte arama işlemin içinde yinelenir ve seçim
/// güncel adaylarla sınanır. Aday varken seçimsiz istek <see cref="PaymentDecisionOutcome.BankChoiceRequired"/> (güncel adaylarla),
/// hiçbir şey yazılmaz. "Ayrı" ekranda gösterilen Id'leri taşır: güncel adaylar onların alt kümesi değilse yine seçim istenir, aday
/// kalmadıysa düz onaydır. "Aynı" tek Id taşır: güncel aday değilse (aday kalmadıysa da) ya da banka ödemesinin satırı <c>UPDLOCK</c>'la
/// okunduğunda artık onaylı ve banka kaynaklı değilse <see cref="PaymentDecisionOutcome.Conflict"/> (409 <c>stale</c>: bayat seçimle
/// para işlemi yapılmaz; taramanın değerine güvenilmez, geri alma aynı satırı aynı kilitle okur, iki yol sıralanır). Değilse dekont
/// sabit gerekçeyle (<see cref="BankPaymentTexts.SameAsBankRejectReason"/>) reddedilir, ret anı olayın anıdır, olay
/// <see cref="BankDecisionActions.SameAsBankPayment"/> (hareketsiz: karar anını bozmaz; ödeme dekont, ilgili ödeme banka ödemesi); iş,
/// etiket ve push yok. Onayda dekontun kişisi biliniyorsa: yalnız <c>enabled</c>'da aynı tutar, ±2 gün ve önerisinin kişisi dekontun
/// kişisi olan TEK açık soru kapanır, yönetici o hareketin bağını kaldırmamışsa (tasarımdan ayrılır, S3a Görev 11b'nin uzantısı):
/// satır <c>ClosedByReceipt</c> ("Bu dekontun havalesi"nin yazımı), IBAN <c>HumanApproval</c>, olay
/// <see cref="BankDecisionActions.ReceiptClosed"/>; revizyon arttığı için uçuştaki "Evet" eski revizyonla <c>already-decided</c> alır.
/// Başka kişiye önerili, önerisiz ya da birden çok soruda hiçbir soru değişmez (Karar 11 e). Bayrak açıkken (<c>enabled</c>,
/// <c>stopped</c>) dekontun kişisine tahsis (Karar 9), tahsis alan birimlerin kapsam jetonları okunan sürümden +1 (§5.3); tahsis kalanı
/// kapattığı birimi seçmiş bekleyen <c>Shortage</c> sorusunu kaldırır (S3d Karar 19), <c>Waiting</c>'e dönen adımlar commit'ten sonra
/// koşucuya kuyruklanır (bayrak kapalıyken tahsis yok: düz dekont onayı değişmez). Hepsi tek kayıtta. Yeniden denenebilir hata
/// (<see cref="IsRetryable"/>) <c>not-pending</c> sayılmaz (§5.3, Karar 11 f): izleyici boşaltılır,
/// dekont taze okunur, beklemede değilse <c>not-pending</c>, değilse bir kez daha; ikinci düşüş
/// <see cref="PaymentDecisionOutcome.Conflict"/> (409 <c>stale</c>, 500 değil). Soru kapanışının seçtiği sorunun hareketi, sorular
/// okunduktan sonra silinmişse (silme yolları karar kilidini almaz; geri almanın aynı penceresi gibi) deneme
/// <see cref="DbUpdateConcurrencyException"/> ile yeniden denenebilir çıkar: ikinci denemede soru hareketle silinmiştir, onay sürer.
/// Döngü dekont üzerinden kurulur (iskeletin hareket okuması yok); kayıt, işlem ve yeniden deneme kuralı iskeletinkidir.</para>
/// <para><b>Geri alma ve bağ kaldırma (tasarım §11.2, §11.3, §6 <c>revert</c>, §2.7; S3b planı Görev 12, Karar 13, 14, 16).</b>
/// <see cref="RevertAsync"/> verilmiş kararı düzelten uçtur: üç hâlde de açık, kapısı yalnız banka lisansı (hâl okunmaz; prod'da
/// karar katmanında satır yoktur, her çağrı yazımsız <c>stale</c> ya da 404 döner). İnsan kararlarının iskeleti ve sırası (işlem,
/// paylaşımlı karar kilidi, tek SaveChanges, bir kez yeniden deneme; satır, aynı isteğin <c>Reverted</c> olayı, <c>stale</c>,
/// revizyon); hareket duruyorsa revizyon zorunlu (yoksa 400). <c>Approved</c>/<c>AutoApproved</c> satırda onay geri alınır: banka
/// kaynaklı ödeme (banka satırı ya da "Evet" dekontu) "Aynı ödeme" olaylarından ÖNCE <c>UPDLOCK</c>'la okunur (dekont onayının
/// "Aynı"sı aynı satırı aynı kilitle okur: iki yol sıralanır, dekont dayanaksız <c>Rejected</c> kalmaz); kilitli okuma ödemeyi artık
/// onaylı bulmazsa satır eşzamanlı geri almadan önce okunmuştur, deneme temiz izleyiciyle yeniden kurulur (taze satır
/// <c>already-decided</c> alır). Banka satırı <c>Rejected</c>, tek sabit metin (<see cref="BankPaymentTexts.RevertRejectReason"/>;
/// gerekçe olayda), ret eden kiracı; <c>WrongCustomer</c>'da shopper'ı boşalır (§10), müşterisi kalır. "Evet" dekontu reddedilmez,
/// <c>Pending</c>'e döner: hareketten ayrılır, onay alanları boşalır. Bu ödemeye "Aynı ödeme" ile kapatılmış ve hâlâ o kapanışla
/// reddedilmiş dekont <c>Pending</c>'e döner, push gitmez. Satır decline kuralıyla boşalır, <c>Unmatched</c> olur; IBAN: bu havalenin
/// öğrettiği çift silinir, tazelenen kalan doğrulamaya geri çekilir (kalan yoksa imha kaydıyla silinir), <c>LearnedFrom</c> inmez,
/// özet varsa <c>Disputed</c>, <c>Shared</c> kalır. Ödemenin tahsisleri <c>ReversedAt</c> alır, kapsamların kayıt jetonları artar
/// (<see cref="PaymentAllocationWriter.ReverseAsync"/>); aynı kapsamı kapatan öbür ödemenin artanı dağılmaz; kalanı 0'ın üstüne büyüyen
/// birimi seçmiş başka ödemenin canlı adımı <c>Shortage</c> ile yeniden sorulur (<see cref="ShortageTracker.ReaskOnReversalAsync"/>; S3d
/// Karar 19). Ödemenin açık kargo adımları yeniden sormadan önce okunur ve izleyiciye geri alınacak adımlar olarak verilir: bağları
/// devir bekler (kontrolcü kararı 11). Açık kargo adımları
/// <c>Reverting</c> olur, nedenleri boşalır (<see cref="PaymentShipmentSteps.Revert"/>); adımın kurduğu bağın çözülmesi ya da kapsayan
/// adıma devri ve adımın uyguladığı kargo kararının kargolanmamış, sonradan dokunulmamış dosyada geri çevrilmesi commit'ten sonra
/// koşucudadır (S3d planı Görev 8, Karar 14-17; soru 8 = 2). Yanıtın kargo alanları (<c>shipmentDecisionKept</c>, <c>shipped</c>,
/// <c>recipientPaysFlagSet</c>) geri alma anındaki tahmindir, adımlar <c>Reverting</c> olmadan önce okunur
/// (<see cref="PaymentShipmentSteps.RevertEffectsAsync"/>; Karar 13, 17). Personel 48 saatten eski onayı geri alamaz (403; onayın anı
/// ödemenin <c>ApprovedAt</c>'i). Olay <see cref="BankDecisionActions.Reverted"/>: gerekçenin adı, müşterisi ödemenin müşterisi,
/// <c>DetailsJson</c> <c>{decision, decisionRevision, paymentStatus, kind, allocations, steps, reopenedReceipts,
/// shipmentDecisionKept, shipped, recipientPaysFlagSet}</c>; aynı isteğin yanıtı buradan. Commit'ten sonra, yalnız yeni yazımda, banka
/// satırının <c>PaymentRejected</c> etiketi onaylanan müşteriye (shopper boşaltılmadan önceki telefonla; "Evet" dekontunda etiket
/// yok), push yok; ardından <c>Reverting</c> adımlar koşucuya kuyruklanır (<see cref="ShippingStepTrigger.Enqueue"/>; kuyruğa
/// alınamazsa log, 5 dakikalık iş telafi eder). <c>ClosedByReceipt</c> satırda dekont bağı kaldırılır (§11.3): kaldırmanın kuralı (öğretilen sil, tazelenen geri
/// sar, dekont açık gap'e), dekontun onayına ve tahsisine dokunulmaz, <c>Disputed</c> yazılmaz; satır <c>Unmatched</c>, olay türü
/// <c>unlink</c>; personel penceresi satırın <c>DecidedAt</c>'inden. İki yolda da geri alınan satır <see cref="RefusalEvents"/>
/// yüzünden kendiliğinden yeniden sorulmaz; yeniden onay "Evet"le, yeni revizyonla verilir (banka satırı <c>n+1</c>).
/// <b>Silinen bağdan türeyen öneriler (son inceleme bulguları B3 ve C1; kontrolcü kararı: tasarım §3'e dördüncü istisna, ezme
/// kollarını da kapsar; metni <c>docs(bank)</c> işinde).</b> Bir kararın IBAN izini saran iki ilkel bir IBAN bağını sildiyse, o bağdan
/// türeyen öbür öneriler aynı kayıtta KVKK silmesinin kuralıyla boşalır: soru önerisiz kalır, revizyon artar, bayat ekranın "Evet"i
/// 409 <c>stale</c> alır, silinen bağın kişisine yanlış bir banka ödemesi yazılmaz; kişinin başka bağı öneriyi destekliyorsa kalır.
/// Boşaltma ilkellerin içinde, sonlarındadır (<see cref="ClearRewoundIbanProposalsAsync"/>): <see cref="RewindDecisionIbanAsync"/>'i
/// dört yol çağırır ("Evet"in ve "Bu dekontun havalesi"nin elle kararı başka müşteriye çevirerek ezmesi, hareketi duran onayın geri
/// alınması, bağ kaldırma), <see cref="DisputeMissingTransactionIbanAsync"/>'i hareketi silinmiş onayın geri alınması. IBAN izini saran
/// hiçbir yol kuralı atlayamaz ya da iki kez koşturamaz. Ezme kollarında boşaltma yeni çift öğretilmeden önce koşar. Kalan bağ kümesi
/// sarmadan sonra veritabanında kalan bağlardır: veritabanından okunur, kaydedilmemiş yeni çifti saymaz. Bu yüzden yeni müşteriyi o
/// anda var olmayan bir bağdan öneren satır da boşalır (önerisi silinmiş bir bağdan gelir, bayattır); sıra bunu belirlemez, çift önce
/// öğretilseydi de okumada olmazdı. Aynı müşteriye verilen "Evet" izi sarmaz, kural koşmaz. Önerisiz soruya dokunulmaz:
/// IBAN'dan türeyen kanıtı ve ondan doğan uyarı kalır. Eşzamanlı değerlendirmeye karşı kalan pencere belgeli
/// (<see cref="ClearRewoundIbanProposalsAsync"/>).</para>
/// <para><b>Hareketi silinmiş onay (tasarım §11.2, §12, §13, §6 <c>revert</c>; S3b planı Görev 13, Karar 15).</b> Saklama işi (180.
/// gün), hesap reddi, "Kaldır ve sil" ve hizmet sonu hareketi karar satırıyla birlikte siler, reddedilmez (§12). Ödemenin
/// <c>BankTransactionId</c>'si ve olayın <c>TxId</c>'si FK'sız Guid'dir (§13): ödeme, tahsis, kargo adımı ve olay hareketsiz yaşar,
/// geri alma aynı uçtan ödeme yoluyla koşar, yalnız karar satırı maddesi atlanır ve havale yeniden onaylanamaz. İskelet hareketi
/// bulamayınca bu yolu aynı denemede, aynı işlem, rota lisansının paylaşımlı karar kilidi, tek SaveChanges ve bir kez yeniden deneme
/// kuralıyla koşar (<see cref="InDecisionTransactionAsync{T}"/>): silme hareket yolundaki ilk denemenin kaydından önce commit ederse
/// kayıt satırın jetonunda düşer (satırın okumasından da önceyse deneme satırı bulamaz, hareketi işlem içinde yeniden okur ve yeniden
/// denenebilir hatayla çıkar), ikinci deneme ödeme yolundadır; silme geri almadan sonra gelirse satırın jetonunda düşer, saklama
/// işi sonraki koşuda siler. Jeton <c>Payment.Status</c>'tur, revizyon okunmaz (satır yok; revizyonsuz istek geçerlidir). Sıra: (1)
/// ödeme (lisans, <c>BankTransactionId</c> = rota Id'si, banka kaynaklı, <c>Approved</c>; en çok bir) <c>UPDLOCK</c>'la ve izlenerek;
/// (2) bu isteğin <c>Reverted</c> olayı varsa ilk yanıt; (3) ödeme yoksa hareketin son <c>Reverted</c> olayı varsa
/// <c>already-decided</c> (yüzeyi ve anı olaydan, karar ve revizyon boş; "Evet" dekontunun hareket bağı geri almada boşaldığı için
/// kaybeden ödeme aramasıyla bulunmaz); (4) yoksa bulunamadı (prod'da banka kaynaklı ödeme ve <c>Reverted</c> olayı yok: her çağrı
/// yazımsız 404). <c>ClosedByReceipt</c> onayının hareketi silinmişse kaldırılacak bağ kalmaz ve dekont banka kaynaklı olmadığı için
/// (1)'de bulunmaz: hareketin <c>Reverted</c> olayı yoksa 404; önceki bir geri almanın ya da bağ kaldırmanın olayı varsa (3)'ten
/// <c>already-decided</c>, yüzeyi ve anı o eski olaydan (ör. "Evet", geri alma, "Bu dekontun havalesi", silme).
/// Yazım onayın geri alınmasının ortak gövdesidir ("Aynı ödeme" dekontları, ödeme, tahsisler, kargo adımları, olay, banka satırında
/// commit sonrası etiket; <see cref="RevertPaymentAsync"/>): olayın <c>TxId</c>'si rota Id'si, müşterisi ödemenin müşterisi, karar ve
/// revizyonu boş; yanıtın kararı ve revizyonu boş, <c>DecidedVia</c> geri alanın yüzeyi. IBAN geri sarılamaz (kararın işareti satırla
/// gitti): bu havalenin öğrettiği çift duruyorsa imha kaydıyla silinir (tetik <c>retention</c>, ölçüt "geri alma, öğreten havale
/// silinmiş") ve özeti <c>Disputed</c> olur; yoksa hareketin son <c>Confirmed</c> olayının <c>memoryId</c>'sindeki çift duruyorsa yalnız
/// özeti <c>Disputed</c> olur, çift geri sarılmaz ve silinmez; <c>memoryId</c> kalıcı işaretçi değildir, ikisi de yoksa özet bilinmez,
/// <c>Disputed</c> yazılmaz. Özet olaya yazılmaz (§2.6).</para>
/// <para><b>Tek tahsisin geri alınması (tasarım §6 <c>allocations/{id}/reverse</c>, §5.3, §4.2, §2.7; S3b planı Görev 14, Karar 17,
/// 20).</b> <see cref="ReverseAllocationAsync"/> yanlış onaylanan dekontun tahsisini tek başına geri alır: ödeme onaylı kalır, istek
/// yeniden açılır (tahsissiz ödeme yüzünden işaretli ve seçilmemiş gelir, §4.2). Yalnız sahip (uç sınar); üç hâlde açık (hâl okunmaz;
/// prod'da tahsis yoktur: dekont tahsisi bayrak açıkken, "Evet" yalnız <c>enabled</c>'da yazar, hiçbir lisansta sorular açık
/// değil; her çağrı yazımsız bulunamadı döner). Hareket yoktur; iskeletin kuralları tahsis üzerinden kurulur: tahsisin lisansı kiracının
/// lisanslarında izlemesiz bulunur (yoksa bulunamadı, işlem ve kilit yok), işlem ve o lisansın paylaşımlı karar kilidi, tek
/// SaveChanges, <see cref="IsRetryable"/>'da temiz izleyiciyle bir kez yeniden deneme, ikinci düşüşte <c>stale</c> (iptal yeniden
/// denenmez). Sıra (Karar 17; S3a Karar 6), ilk denemede de yeniden denemede de: tahsis satırı (izlenen; <c>ReversedAt</c> jetonu),
/// bu isteğin <see cref="BankDecisionActions.AllocationReversed"/> olayı (idempotens <c>(LicenseId, RequestId)</c> + olayın
/// <c>allocationId</c>'si; varsa ilk yanıt, hiçbir şey yazılmaz), tür <c>Payment</c> değilse bulunamadı (ödemesiz türler S5'e dek
/// yazılmaz), geri alınmışsa <c>stale</c>, ödemesi bankadan onaylanmışsa <c>use-bank-revert</c> (Karar 11 a: onaylı ∧
/// <c>BankHuman</c>/<c>BankAuto</c>, "Evet" dekontu dahil; kaynağı boş S3b öncesi dekont ve <c>ClosedByReceipt</c> dekontu değil:
/// tahsisi yalnız havale onayının geri alınmasıyla, §6). Ters sırada RCSI'da yinelenen istek ilkinin commit'ini iki okuma arasında
/// görüp kendi geri almasına <c>stale</c> alırdı. Yazım: <c>ReversedAt</c> ve tahsisin kapsamının vazgeçilmemiş kayıtlarının jetonu
/// okunan sürümden +1 (<see cref="PaymentAllocationWriter.ReverseAsync"/>: aynı kapsamı yazan "Evet" ya da dekont onayı kayıt jetonunda
/// çarpışır, kaybeden baştan kurulur; "Evet" bayat ekranla <c>stale</c> alır, geri almanın girdisi kayıt sürümü taşımaz), kalanı 0'ın
/// üstüne büyüyen birimi seçmiş adımın <c>Shortage</c> ile yeniden sorulması (<see cref="ShortageTracker.ReaskOnReversalAsync"/>; S3d
/// Karar 19), olay
/// <see cref="BankDecisionActions.AllocationReversed"/> (<c>TxId</c> boş: hareketin kararı değil, karar anı bozulmaz; ödeme, beklenti,
/// aktör, yüzey, istek kimliği; <c>DetailsJson</c> <c>{allocationId, amount}</c>; ad, telefon, IBAN ve müşteri yok). Ödemenin
/// <c>ApprovalSource</c>'u düz okunur: onu yazan her yol bekleyen dekontu onaylar ya da ödemenin tahsislerini aynı kayıtta geri alır,
/// canlı tahsisin ödemesinde değişmez; eşzamanlı havale geri almasını tahsisin <c>ReversedAt</c> jetonu düşürür. Commit sonrası etki
/// yok.</para>
/// <para><b>Gecikmeli bağdaştırmanın <c>enabled</c> dalı (tasarım §4.4; S3b planı Görev 11, Karar 12; S3a'dan devir).</b> Dekont
/// onayının işi (<see cref="PaymentMatchReconcileJob"/>) önce <see cref="ReconcileReceiptAsync"/>'e sorar. Önce kapı okunur: lisans
/// <c>enabled</c> değilse plan okunmaz, işlem ve kilit açılmaz, hiçbir şey yazılmaz. Dekont onaylı, lisans <c>enabled</c> ve onay
/// bağdaştırmasının planındaki (<see cref="PaymentMatchReconciler.PlanApprovalAsync"/>, gölge yolunun seçimi) tek aday <c>Since</c>'ten
/// yeniyse yazım adayın hareketinde iskeletle yapılır (<see cref="InDecisionTransactionAsync{T}"/>: işlem, paylaşımlı karar kilidi, tek
/// SaveChanges, bir kez yeniden deneme; kilitsiz yazılan satırı eşzamanlı gölge sıfırlaması kaskadla jetonsuz silerdi, S3a Karar 2).
/// Kapı ve plan her denemede yeniden okunur; satır plandan önce izlenerek okunur (aradaki karar planda adayı eler, sonrakini jeton ya da
/// hareket başına tek satır indeksi düşürür). Tek aday artık bu hareket değilse (ya da hareket silindiyse) hiçbir şey yazılmaz; kapı ve
/// plan yeni turda baştan okunur, Karar 12 yeni adayda uygulanır (en çok iki tur). Satırı olmayan aday (sink düştü)
/// kararla doğar: ara <c>None</c> satırı yok. Satıra değerlendirmenin (6)'sı gibi hesap yazılır (insan kararı taşıyan satıra ve
/// açıklaması silinmiş harekete yazılmaz). Bağ doğrulanmışsa (<see cref="PaymentMatchReconciler.ConfirmsAsync"/>: öneri dekontun kişisi
/// ya da gönderen adı açıklamada; yöneticinin bu hareketteki son eylemi kaldırma değil, <see cref="PaymentMatchReconciler.AdminUnlinkedAsync"/>)
/// ya da satırda aynı kişiye elle verilmiş karar varsa (başka kişininkini plan eler) bağ
/// (<see cref="PaymentMatchReconciler.AttachVerifiedAsync"/>: elle kararda yalnız iliştirme, değilse gerçek müşteri dekontunki ve IBAN
/// <c>HumanApproval</c>), <c>ClosedByReceipt</c>, revizyon 1, <c>DecidedVia = ReceiptApproval</c>, IBAN durumunun son havalesi ve
/// <c>Evaluated</c> olayı (System, <c>ReceiptApproval</c>; (6)'nın <c>ClosedByReceipt</c> alanlarıyla) tek kayıtta. Doğrulanmamış ya da
/// yöneticinin kaldırdığı adayda bağ kurulmaz (ikincisi tasarımdan ayrılır, §4.4; S3a Görev 11b'nin uzantısı): satıra dokunulmaz
/// (hesabını değerlendirme yazar, dekont onun gap planında adaydır), dekontun gap'i <see cref="PaymentMatchGapReason.AmbiguousCandidates"/>
/// (yeni enum değeri geri dönülen imajı okumada düşürürdü). Öbür hâller (lisans <c>enabled</c> değil, plan yok, aday yok ya da birden
/// çok, aday <c>Since</c>'ten eski) bugünkü gölge yoludur: servis false döner, iş
/// <see cref="PaymentMatchReconciler.ReconcileApprovalAsync"/>'i koşar. Dalın hâli yazılamazsa (iki denemede de çakıştı ya da plan son
/// turda da değişti) gölge yola düşülmez: o yol kilitsizdir (S3a Karar 2) ve doğrulanmamış bağı da kurar (tasarım §4.4). Hiçbir şey
/// yazılmaz, servis <see cref="ReceiptReconcileConflictException"/> fırlatır, Hangfire işi yeniden dener.
/// <b>Bilinen kalıntı: iki plan okuması arasındaki pencere.</b> <c>enabled</c> lisansta servis dalın hâlini görmeyip false dönünce
/// (planda tek aday yok ya da aday <c>Since</c>'ten eski; işlem içindeki plan da tek adaysız dönebilir) iş gölge yolunu kilitsiz koşar
/// ve gölge yolu planı yeniden okur. Arada bir değerlendirme adaylardan birini karar katmanına alırsa ya da sink'i henüz koşmamış yeni bir havale gelirse
/// gölge planda <c>Since</c>'ten yeni tek aday kalabilir: gölge bağ ona doğrulanmamış bağı da kurar, karar katmanının dışında dekonta
/// bağlı <c>None</c> satır doğar. Telafisi taramanın 1b'sinin (4) dalıdır: bağ doğrulanmışsa <c>ClosedByReceipt</c>; değilse bağ
/// çözülür ve dekontun gap'i yoksa nedeni <see cref="PaymentMatchGapReason.UnlinkedByAdmin"/> olur, yönetici bağı kaldırmamış olsa da
/// (yeni neden geri dönülen imajı okumada düşürürdü, S3a planı Karar 19). Pencereyi kapatmak (ör. <c>enabled</c> lisansta
/// <c>Since</c>'ten yeni adaylı her hâli dalda, kilit altında gap'le bitirmek) Karar 12'nin "öbür hâller bugünkü gölge yolu" kuralını
/// değiştirir; plan sahibinin kararıdır.</para>
/// </summary>
public sealed class BankPaymentDecisionService(
    LicenseDbContext db,
    PaymentMatchReconciler reconciler,
    PaymentExpectationReader expectations,
    BankPaymentTraces traces,
    PaymentAllocationWriter allocations,
    PaymentDecisionEffects effects,
    BankTransferReader reader,
    ShippingStepTrigger shippingSteps,
    ShortageTracker shortages,
    IOptions<BankOptions> bank,
    IOptions<SalesSyncOptions> sales,
    ILogger<BankPaymentDecisionService> log)
{
    /// <summary>"Evet" önceki elle kararın tazelediği çifti silerse imha kaydının ölçütündeki gerekçe (S3b planı Karar 2;
    /// <see cref="PaymentMatchReconciler.RewindIbanConfirmationsAsync"/>).</summary>
    private const string ManualDecisionOverriddenReason = "elle karar Evet ile ezildi";

    /// <summary>Geri alma tazelenen çiftin kalan doğrulaması yoksa onu silerken imha kaydının ölçütündeki gerekçe (S3b planı Karar
    /// 13; <see cref="PaymentMatchReconciler.RewindIbanConfirmationsAsync"/>).</summary>
    private const string RevertDestructionReason = "geri alma";

    /// <summary>Dekont bağının kaldırılması tazelenen çiftin kalan doğrulaması yoksa onu silerken imha kaydının ölçütündeki gerekçe
    /// (S3b planı Karar 14; kaldırmanın kuralı).</summary>
    private const string UnlinkDestructionReason = "bağ kaldırma";

    /// <summary>Hareketi silinmiş onayın geri alması bu havalenin öğrettiği çifti silerken imha kaydının ölçütü (S3b planı Karar 15;
    /// <see cref="DisputeMissingTransactionIbanAsync"/>): öğreten havale saklama süresiyle silindi, çift kararla birlikte gider.</summary>
    private const string MissingTransactionRevertReason = "geri alma, öğreten havale silinmiş";

    /// <summary>Eşleştiricinin kullanıcı adsız ortak IBAN kanıtının öneki (<c>iban-memory-shared:{n}</c>).</summary>
    private const string SharedIbanEvidencePrefix = "iban-memory-shared:";

    /// <summary>Eşleştiricinin kullanıcı adı ile IBAN çelişkisi kanıtının öneki (<c>conflict:username=…,iban-memory</c>).</summary>
    private const string ConflictEvidencePrefix = "conflict:";

    /// <summary>Kanıt sütununun uzunluğu; <see cref="PaymentMatcher.Apply"/> da bu sınırda keser.</summary>
    private const int EvidenceMaxLength = 500;

    /// <summary>"Müşteri ödemesi değil" notunun en çok uzunluğu (tasarım §6; <c>PaymentMatch.DismissNote</c> sütunu da bu kadar).</summary>
    public const int DismissNoteMaxLength = 300;

    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Hareketi değerlendirir (sınıf özeti). Hareket her denemede taze okunur; yalnız Id'si kullanılır.</summary>
    /// <param name="tx">Gelen hareket.</param>
    /// <param name="surface">Çağıran (<see cref="BankDecisionSurface.Sink"/>, <see cref="BankDecisionSurface.Sweep"/>).</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    public Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx, BankDecisionSurface surface, CancellationToken ct) =>
        InDecisionTransactionAsync(tx.Id,
            missing: BankEvaluationOutcome.Missing,
            gate: async fresh =>
            {
                var status = await BankQuestionGate.ReadAsync(db, fresh.LicenseId, bank.Value, ct);
                return status.State == BankQuestionState.Enabled && status.Since is { } since && fresh.OccurredAt >= since
                    ? null
                    : new Bypass<BankEvaluationOutcome>(await ShadowAsync(fresh, status.State, ct));
            },
            decide: fresh => DecideAsync(fresh, surface, ct),
            gaveUp: BankEvaluationOutcome.GaveUp,
            conflicted: (id, _, ex, final) =>
            {
                // Mesaj DEĞİL yalnız tür adı ve SQL numarası (S3b planı Karar 4: 1205'i tekil indeks ihlalinden ayırır): istisna
                // iletisi değer taşıyabilir (§12).
                if (final)
                    log.LogWarning("Havale değerlendirmesi: hareket {TransactionId} iki denemede de eşzamanlı bir yazıyla çakıştı "
                        + "({ErrorType}, SQL {SqlNumber}); hiçbir şey yazılmadı, telafi taraması (bank-match-sweep) yeniden dener",
                        id, ex.GetType().Name, SqlNumberOf(ex));
                else
                    log.LogInformation("Havale değerlendirmesi: hareket {TransactionId} kaydı eşzamanlı bir yazıyla çakıştı "
                        + "({ErrorType}, SQL {SqlNumber}); taze okumayla bir kez yeniden deneniyor", id, ex.GetType().Name,
                        SqlNumberOf(ex));
            },
            ct,
            // Kilit altı kapı (S4 planı Karar 3): satır yazılmaz, telafi taraması (1b) ve gölge yolu sonra telafi eder.
            lockedGate: async fresh => await LockedEvaluationGateAsync(fresh, sinceBound: false, ct) is { } reason
                ? new Bypass<BankEvaluationOutcome>(BankEvaluationOutcome.GaveUp, reason)
                : null);

    /// <summary><c>Unmatched → Awaiting</c> (sınıf özeti, "<c>Unmatched → Awaiting</c> ayrı yoldan"; Karar 15): IBAN hafızası değişince
    /// eşleşmeyen havaleyi yeniden değerlendirir, öneri, aday ya da dekont adayı çıkarsa soruya döndürür (dekont adayı, yani gap planı,
    /// bu yolda bugün hep boştur: sınıf özeti). Hareket, hâl ve satır her denemede taze okunur; işlem, paylaşımlı karar kilidi ve bir
    /// kez yeniden deneme <see cref="EvaluateAsync"/>'inkiyle aynıdır, ortak iskeletten (<see cref="InDecisionTransactionAsync{T}"/>;
    /// Karar 2-3). Çağıranın bağlamında bekleyen değişiklik bulunmaz.</summary>
    /// <param name="transactionId">Hareket.</param>
    /// <param name="surface">Tetiğin yüzeyi (taramanın 3. aşaması <see cref="BankDecisionSurface.Sweep"/>); olayın yüzeyi ve satırın
    /// <c>DecidedVia</c>'sı olur.</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    /// <returns>true: satır soruya döndü (<c>Awaiting</c>, revizyon +1, <c>Reevaluated</c> olayı). false: hareket yok, lisans
    /// <c>enabled</c> değil, satır seçimin dışında, iki denemede de çakıştı (hiçbir şey yazılmadı) ya da öneri ve aday çıkmadı (yalnız
    /// kanıt yazıldı).</returns>
    public Task<bool> ReevaluateUnmatchedAsync(Guid transactionId, BankDecisionSurface surface, CancellationToken ct) =>
        InDecisionTransactionAsync(transactionId,
            missing: false,
            gate: async fresh =>
            {
                var status = await BankQuestionGate.ReadAsync(db, fresh.LicenseId, bank.Value, ct);
                return status.State == BankQuestionState.Enabled ? null : new Bypass<bool>(false);
            },
            decide: fresh => ReaskAsync(fresh, surface, ct),
            gaveUp: false,
            conflicted: (id, license, ex, final) =>
            {
                // Karşı yazan bir KVKK silmesiyse silinen müşteri eşleştiricinin önbelleğinde aday kalmasın
                // (PaymentMatchReconciler.ReevaluateUndecidedAsync'in kuralı).
                reconciler.Matcher.ForgetCandidates(license);
                // Mesaj DEĞİL yalnız tür adı ve SQL numarası (S3b planı Karar 4): istisna iletisi değer taşıyabilir (§12).
                if (final)
                    log.LogWarning("Eşleşmeyen havalenin yeniden değerlendirmesi: hareket {TransactionId} iki denemede de "
                        + "eşzamanlı bir yazıyla çakıştı ({ErrorType}, SQL {SqlNumber}); hiçbir şey yazılmadı, sonraki tarama "
                        + "yeniden dener", id, ex.GetType().Name, SqlNumberOf(ex));
                else
                    log.LogInformation("Eşleşmeyen havalenin yeniden değerlendirmesi: hareket {TransactionId} kaydı eşzamanlı "
                        + "bir yazıyla çakıştı ({ErrorType}, SQL {SqlNumber}); taze okumayla bir kez yeniden deneniyor", id,
                        ex.GetType().Name, SqlNumberOf(ex));
            },
            ct,
            lockedGate: async fresh => await LockedEvaluationGateAsync(fresh, sinceBound: false, ct) is { } reason
                ? new Bypass<bool>(false, reason)
                : null);

    /// <summary>"Hayır" (sınıf özeti, "İnsan kararları"; tasarım §6 decline): yalnız <c>Awaiting</c>'den; satır <c>Unmatched</c>,
    /// öneri alanları ve sorma nedenleri boşalır (<c>Status = NoProposal</c>), olay <see cref="BankDecisionActions.Declined"/>
    /// (müşterisi reddedilen öneri). Öneriyi IBAN hafızası destekliyor ve hareketin özeti varsa IBAN durumu <c>Disputed</c> olur.</summary>
    /// <param name="licenseId">Banka lisansı; hareket onda olmalı.</param>
    /// <param name="txId">Banka hareketi.</param>
    /// <param name="revision">Ekranda görülen karar jetonu.</param>
    /// <param name="requestId">İstemcinin ürettiği istek kimliği; yinelenen istek ilk yanıtı alır.</param>
    /// <param name="actor">Çağıran: olayın aktörü, satırın <c>DecidedVia</c>'sı.</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    public Task<BankDecisionReply> DeclineAsync(Guid licenseId, Guid txId, int revision, Guid requestId, BankActor actor,
        CancellationToken ct) =>
        HumanDecisionAsync(licenseId, txId, revision, requestId, actor, BankDecisionActions.Declined,
            from: decision => decision == PaymentMatchDecision.Awaiting,
            apply: async (tx, row, now) =>
            {
                // Reddedilen öneri, boşaltmadan önce: olayın müşterisi (reddedilen müşteri yeniden sorulmaz).
                var rejected = row.ProposedWpfCustomerId;
                if (row.SupportedByIbanMemory && tx.CounterpartyIbanHash is { } hash) await DisputeIbanAsync(tx, hash, now, ct);
                ClearProposal(row);
                row.Status = PaymentMatchStatus.NoProposal;
                row.AskReasons = null;
                row.Decision = PaymentMatchDecision.Unmatched;
                return new HumanChange(rejected, ReasonCode: null);
            },
            ct);

    /// <summary>"Müşteri ödemesi değil" (sınıf özeti, "İnsan kararları"; tasarım §6 dismiss): <c>Awaiting</c> ya da
    /// <c>Unmatched</c>'ten; satır <c>Dismissed</c>, gerekçe ve not yazılır, olay <see cref="BankDecisionActions.Dismissed"/>
    /// (<c>ReasonCode</c> gerekçenin adı; not olaya yazılmaz). Öbür parametreler <see cref="DeclineAsync"/>'inkilerdir.</summary>
    /// <param name="reason">Gerekçe (kapalı küme).</param>
    /// <param name="note">Serbest not: yalnız <see cref="BankDismissReason.Other"/>'da, en çok <see cref="DismissNoteMaxLength"/>
    /// karakter (uç doğrular; burada çiğnenirse <see cref="ArgumentException"/>).</param>
    public Task<BankDecisionReply> DismissAsync(Guid licenseId, Guid txId, int revision, Guid requestId, BankDismissReason reason,
        string? note, BankActor actor, CancellationToken ct)
    {
        if (note is not null && reason != BankDismissReason.Other)
            throw new ArgumentException("Not yalnız Other gerekçesinde yazılır.", nameof(note));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(note?.Length ?? 0, DismissNoteMaxLength, nameof(note));
        return HumanDecisionAsync(licenseId, txId, revision, requestId, actor, BankDecisionActions.Dismissed,
            from: decision => decision is PaymentMatchDecision.Awaiting or PaymentMatchDecision.Unmatched,
            apply: (_, row, _) =>
            {
                row.Decision = PaymentMatchDecision.Dismissed;
                row.DismissReason = reason;
                row.DismissNote = note;
                return Task.FromResult(new HumanChange(Customer: null, ReasonCode: reason.ToString()));
            },
            ct);
    }

    /// <summary>"Geri aç" (sınıf özeti, "İnsan kararları"; tasarım §3 <c>Dismissed → Unmatched</c>; S3b planı Karar 23): yalnız
    /// <c>Dismissed</c>'tan; satır <c>Unmatched</c>, gerekçe ve not boşalır, öneri alanları ve sorma nedenleri decline'ın kuralıyla
    /// boşalır (§3: <c>Unmatched</c> = öneri ve aday yok; eşleşmeyenler listesi nedenleri satırdan okur, kalkan önerinin nedenini
    /// gösterirdi), olay <see cref="BankDecisionActions.Restored"/>. Geri açılan satırda "Hayır" ya da geri alma olayı yoktur: yeni bağda
    /// yeniden değerlendirme onu yine sorabilir (S3a Karar 15). Parametreler <see cref="DeclineAsync"/>'inkilerdir.</summary>
    public Task<BankDecisionReply> RestoreAsync(Guid licenseId, Guid txId, int revision, Guid requestId, BankActor actor,
        CancellationToken ct) =>
        HumanDecisionAsync(licenseId, txId, revision, requestId, actor, BankDecisionActions.Restored,
            from: decision => decision == PaymentMatchDecision.Dismissed,
            apply: (_, row, _) =>
            {
                row.Decision = PaymentMatchDecision.Unmatched;
                row.DismissReason = null;
                row.DismissNote = null;
                ClearProposal(row);
                row.AskReasons = null;
                return Task.FromResult(new HumanChange(Customer: null, ReasonCode: null));
            },
            ct);

    /// <summary>"Evet" (sınıf özeti, "Evet" ve "Evet"in dekont kolları; tasarım §3, §4.1, §4.4, §6 <c>confirm</c>; S3b planı Görev 7-9,
    /// Karar 2, 4-8, 10, 24-26): seçilen müşteriye banka satırı (ya da "Bu dekontu onayla"da bekleyen dekontun onayı), karar satırı
    /// (<c>Approved</c>), IBAN çifti ve IBAN durumu, tahsis ve kayıt jetonları, kargo adımları ve <c>Confirmed</c> olayı tek
    /// SaveChanges'te; "Bu dekontun havalesi"nde <c>ClosedByReceipt</c>, gap kapanışı, gölge IBAN ve olay. Yalnız <c>Awaiting</c> ya da
    /// <c>Unmatched</c>'ten, dekontsuz satırda. Commit'ten sonra (yalnız yeni yazımda, <see cref="BankDecisionReply.Replayed"/>
    /// yanlışken) etiket, onaylanan ödemenin shopper push'u (metin kaynağından: banka satırında "Ödemen alındı.", dekont onayında
    /// dekontunki; S3c Karar 3), aynı özetin eşleşmeyen satırlarının yeniden değerlendirmesi ve nedensiz kargo adımlarının koşucu
    /// tetiği (S3d Karar 7); gölge bağdaştırma işi yok.</summary>
    /// <param name="licenseId">Banka lisansı; hareket onda olmalı.</param>
    /// <param name="txId">Banka hareketi.</param>
    /// <param name="input">Seçilen müşteri, karar jetonu, istek kimliği, dekont kolu ve jetonu (dekontun ekranda görülen hâli),
    /// seçilen istekler.</param>
    /// <param name="actor">Çağıran: olayın aktörü ve satırın <c>DecidedVia</c>'sı; personelde banka satırının
    /// <c>ApprovedByOperatorId</c>'si; commit sonrası yeniden değerlendirmenin yüzeyi.</param>
    /// <param name="tenantCustomerId">Kiracı: banka satırının <c>ApprovedByCustomerId</c>'si.</param>
    /// <param name="destructionActor">Önceki elle kararın izi sarılırken bir IBAN bağı silinirse imha kaydının yapanı (uç
    /// <c>DataDestruction.ActorOf(User)</c> geçirir; S3b planı Karar 2, Görev 8).</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    public async Task<BankDecisionReply> ConfirmAsync(Guid licenseId, Guid txId, BankConfirmInput input, BankActor actor,
        Guid tenantCustomerId, string destructionActor, CancellationToken ct)
    {
        var attempt = new ConfirmAttempt();
        var reply = await InDecisionTransactionAsync(txId,
            missing: Bare(BankDecisionReplyKind.NotFound),
            gate: fresh => HumanGateAsync(licenseId, fresh, ct),
            decide: fresh => ConfirmOnceAsync(fresh, input, actor, tenantCustomerId, destructionActor, attempt, ct),
            gaveUp: Bare(BankDecisionReplyKind.Stale),
            conflicted: (id, _, ex, final) => LogHumanConflict(BankDecisionActions.Confirmed, id, ex, final),
            ct,
            lockedGate: fresh => LockedHumanGateAsync(licenseId, fresh, ct));
        // Commit sonrası etkiler yalnız yeni yazımda (Karar 5; tasarım §3: yinelenen istek hiçbir şey yazmaz). Denemenin izi yalnız
        // kaydı commit edilen denemenindir: düşen deneme Ok dönmez, yeniden deneme izi baştan kurar.
        if (reply is { Kind: BankDecisionReplyKind.Ok, Replayed: false } && attempt.FollowUp is { } followUp)
            await AfterConfirmAsync(followUp, actor.Surface, ct);
        return reply;
    }

    /// <summary>Geri alma ve bağ kaldırma (sınıf özeti, "Geri alma ve bağ kaldırma" ve "Hareketi silinmiş onay"; tasarım §6
    /// <c>revert</c>, §11.2, §11.3, §13; S3b planı Görev 12-13, Karar 13-16). Hareket duruyorken <c>Approved</c>/<c>AutoApproved</c>
    /// satırda onayı geri alır (banka satırı <c>Rejected</c> ya da "Evet" dekontu <c>Pending</c>, "Aynı ödeme" dekontları
    /// <c>Pending</c>, satır <c>Unmatched</c>, IBAN izi ve <c>Disputed</c>, tahsisler ve kayıt jetonları, kargo adımları
    /// <c>Reverting</c>, <c>Reverted</c> olayı), <c>ClosedByReceipt</c> satırda dekont bağını kaldırır (satır <c>Unmatched</c>, dekont
    /// gap'e, IBAN kaldırmanın kuralıyla, olay <c>Reverted</c> türü <c>unlink</c>). Hareket silinmişse banka kaynaklı onayı ödeme
    /// yoluyla geri alır (Karar 15: ödeme <c>BankTransactionId</c>'siyle bulunur; satır maddesi atlanır, IBAN özeti çiftten
    /// <c>Disputed</c>), bulamazsa kaybedeni (hareketin <c>Reverted</c> olayı) <c>already-decided</c> ile ayırır, ikisi de yoksa
    /// bulunamadı. Hepsi tek SaveChanges'te. Üç hâlde de açıktır (§2.7: hâl okunmaz). Commit'ten sonra, yalnız yeni yazımda
    /// (<see cref="BankRevertReply.Replayed"/> yanlış), banka satırının <c>PaymentRejected</c> etiketi, push yok; ardından
    /// <c>Reverting</c> yapılan adımlar koşucuya kuyruklanır (<see cref="ShippingStepTrigger.Enqueue"/>; S3d planı Görev 8, Karar 7: bağ
    /// ve kararın geri çevrilmesi koşucuda, istek içinde koşmaz).</summary>
    /// <param name="licenseId">Banka lisansı (uç kiracının banka lisansını verir; rota lisansı): hareket onda olmalı, değilse
    /// bulunamadı; hareket silinmişse ödeme bu lisansta aranır ve karar kilidi bu lisansınkidir.</param>
    /// <param name="txId">Banka hareketi (rota Id'si; silinmiş olabilir).</param>
    /// <param name="reason">Gerekçe (kapalı küme): olayın <c>ReasonCode</c>'u adıdır; banka satırının ret metni tek ve sabittir,
    /// <see cref="BankRevertReason.WrongCustomer"/>'da banka satırının shopper'ı boşalır.</param>
    /// <param name="revision">Ekranda görülen karar jetonu; hareket duruyorsa zorunlu (yoksa
    /// <see cref="BankDecisionReplyKind.InvalidRequest"/>, hiçbir şey okunmaz ve yazılmaz). Hareketi silinmiş onayda karar satırı
    /// yoktur, okunmaz (jeton <c>Payment.Status</c>, §6).</param>
    /// <param name="requestId">İstemcinin ürettiği istek kimliği; yinelenen istek ilk yanıtı alır (<c>Reverted</c> olayından).</param>
    /// <param name="actor">Çağıran: olayın aktörü ve satırın <c>DecidedVia</c>'sı; personelde 48 saat penceresi (Karar 16).</param>
    /// <param name="destructionActor">Bir IBAN çifti imha kaydıyla silinirse (tazelenen çiftin kalan doğrulaması yok; hareketi silinmiş
    /// onayda öğretilen çift) imha kaydının yapanı (uç <c>DataDestruction.ActorOf(User)</c> geçirir).</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    public async Task<BankRevertReply> RevertAsync(Guid licenseId, Guid txId, BankRevertReason reason, int? revision, Guid requestId,
        BankActor actor, string destructionActor, CancellationToken ct)
    {
        var attempt = new RevertAttempt();
        var reply = await InDecisionTransactionAsync(txId,
            // Hareketsiz yol verildiği için kullanılmaz (iskelet onu yalnız yol verilmemişse döner).
            missing: RevertBare(BankDecisionReplyKind.NotFound),
            gate: fresh => Task.FromResult(RevertGate(licenseId, fresh, revision)),
            decide: fresh => RevertOnceAsync(fresh, reason, revision!.Value, requestId, actor, destructionActor, attempt, ct),
            gaveUp: RevertBare(BankDecisionReplyKind.Stale),
            conflicted: (id, _, ex, final) => LogHumanConflict(BankDecisionActions.Reverted, id, ex, final),
            ct,
            routeLicenseId: licenseId,
            missingDecide: () => RevertMissingOnceAsync(licenseId, txId, reason, requestId, actor, destructionActor, attempt, ct));
        // Commit sonrası etkiler yalnız yeni yazımda (Karar 5; tasarım §3: yinelenen istek hiçbir şey yazmaz). İz yalnız kaydı commit
        // edilen denemenindir: düşen deneme Ok dönmez, yeniden deneme izi baştan kurar.
        if (reply is { Kind: BankDecisionReplyKind.Ok, Replayed: false })
        {
            if (attempt.FollowUp is { } followUp) await AfterRevertAsync(followUp, ct);
            // Koşucunun tetiği (S3d Görev 8, Karar 7): Reverting adımlar commit edildi, koşucu Hangfire'ın kapsamında çözer, devreder
            // ve kararı geri çevirir. Kuyruk hatası yutulur (log), geri alma kalır; 5 dakikalık iş vadesi gelen adımı alır.
            shippingSteps.Enqueue(attempt.RevertingSteps);
        }
        return reply;
    }

    /// <summary>Tek tahsisin geri alınması (sınıf özeti, "Tek tahsisin geri alınması"; tasarım §6 <c>allocations/{id}/reverse</c>,
    /// §5.3; S3b planı Görev 14, Karar 17, 20): kiracının lisansındaki <c>Payment</c> türlü, geri alınmamış ve ödemesi bankadan
    /// onaylanmamış tahsis <c>ReversedAt</c> alır, kapsamının vazgeçilmemiş kayıtlarının jetonu artar
    /// (<see cref="PaymentAllocationWriter.ReverseAsync"/>), <see cref="BankDecisionActions.AllocationReversed"/> olayı yazılır; tek
    /// SaveChanges, işlemde ve tahsisin lisansının paylaşımlı karar kilidiyle; jeton çakışmasında temiz izleyiciyle bir kez yeniden,
    /// ikinci düşüşte <see cref="AllocationReverseKind.Stale"/>. Üç hâlde de açıktır (§2.7: hâl okunmaz). Commit sonrası etki
    /// yok.</summary>
    /// <param name="tenant">Kiracı (lisans sahibi; uç yalnız sahibi geçirir): tahsis onun bir lisansında olmalı, değilse
    /// bulunamadı.</param>
    /// <param name="allocationId">Tahsis (<c>requests</c>'in salt okunur tahsis satırının Id'si).</param>
    /// <param name="requestId">İstemcinin ürettiği istek kimliği; yinelenen istek ilk yanıtı alır (<c>AllocationReversed</c>
    /// olayından), hiçbir şey yazmaz.</param>
    /// <param name="actor">Çağıran: olayın aktörü, personel Id'si ve yüzeyi.</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    /// <param name="expectedLicenseId">WPF isteği için sunucunun doğruladığı panel lisansı.</param>
    public async Task<AllocationReverseReply> ReverseAllocationAsync(Guid tenant, Guid allocationId, Guid requestId, BankActor actor,
        CancellationToken ct, Guid? expectedLicenseId = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            // Tahsisin lisansı, kiracının lisanslarında, izlemesiz ve işlemden önce (iskeletin taze hareket okuması gibi): karar kilidi
            // onun lisansınındır. WPF kapsamı verilmişse tahsis aynı zamanda doğrulanmış panel lisansında olmalı.
            var located = await db.PaymentExpectationAllocations.AsNoTracking()
                .Where(a => a.Id == allocationId
                    && (expectedLicenseId == null || a.LicenseId == expectedLicenseId)
                    && db.Licenses.Any(l => l.Id == a.LicenseId && l.CustomerId == tenant))
                .Select(a => (Guid?)a.LicenseId)
                .FirstOrDefaultAsync(ct);
            if (located is not { } licenseId) return AllocationReverseBare(AllocationReverseKind.NotFound);

            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                // Karar katmanına yazar (olay, kapsam jetonları): dekont onayının kolu gibi lisansın paylaşımlı karar kilidi (S3a Karar
                // 2); gölge sıfırlamasının özel kilidi uçuştaki geri almayı bekler.
                if (transaction is not null) await BankDecisionAppLock.AcquireSharedAsync(db, licenseId, ct);
                // Sıra şart (Karar 17; S3a Karar 6): önce tahsis satırı (izlenen; ReversedAt jetonu okunduğu andaki değeriyle), sonra
                // bu isteğin olayı, ilk denemede de jeton çakışmasından sonraki denemede de. Ters sırada RCSI'da yinelenen istek ilkinin
                // commit'ini iki okuma arasında görür (olay henüz yok, satır geri alınmış) ve kendi geri almasına stale alırdı.
                var allocation = await db.PaymentExpectationAllocations
                    .FirstOrDefaultAsync(a => a.Id == allocationId && a.LicenseId == licenseId, ct);
                // Okumalar arasında silindi (ödemenin kaskadı, lisans silmesi): bulunamadı.
                if (allocation is null) return AllocationReverseBare(AllocationReverseKind.NotFound);
                if (await FirstAllocationReplyAsync(licenseId, allocationId, requestId, ct) is { } first) return first;
                // Ödemesiz türler ("Kalanı sil", "İptal", banka dışı kapanış) S5'e dek yazılmaz; geri almaları S5'te.
                if (allocation.Kind != PaymentAllocationKind.Payment) return AllocationReverseBare(AllocationReverseKind.NotFound);
                // Geri alınmış tahsiste başka istek kimliği: ekran bayat, anı ezilmez.
                if (allocation.ReversedAt is not null) return AllocationReverseBare(AllocationReverseKind.Stale);
                // Bankadan onaylanmış ödemenin tahsisi yalnız havale onayının geri alınmasıyla (§6: kargo adımı ve fazla ona bağlı).
                // Düz okuma yeter: ApprovalSource'u yazan her yol bekleyen dekontu onaylar ya da ödemenin tahsislerini aynı kayıtta
                // geri alır, canlı tahsisin ödemesinde değişmez; okumadan sonra commit eden havale geri almasını ReversedAt jetonu
                // düşürür.
                if (await BankSourcedAsync(licenseId, allocation.PaymentId, ct))
                    return AllocationReverseBare(AllocationReverseKind.UseBankRevert);

                var now = DateTimeOffset.UtcNow;
                IReadOnlyList<PaymentExpectationAllocation> reversed = [allocation];
                // ReversedAt = şimdi; tahsisin kapsamının vazgeçilmemiş kayıtları taze okunur, jetonları okunan sürümden +1 (Karar 17;
                // jeton artışının tek yeri yazıcıdır). Aynı kapsamı yazan eşzamanlı "Evet" ya da dekont onayı bu jetonda çarpışır.
                await allocations.ReverseAsync(reversed, now, ct);
                // Shortage kalanı izler (S3d Karar 19): tahsis izlendi, kaydedilmedi (okuyucu "önce"yi görür); kalanı 0'ın üstüne büyüyen
                // birimi seçmiş adım Shortage ile yeniden sorulur. Tür Payment: ödemesi dolu. Yeniden denemede izleyiciyle birlikte
                // silinir, baştan yazılır.
                await shortages.ReaskOnReversalAsync(licenseId, reversed, allocation.PaymentId!.Value, [], now, ct);
                db.BankDecisionEvents.Add(new BankDecisionEvent
                {
                    Id = Guid.NewGuid(),
                    LicenseId = licenseId,
                    CreatedAt = now,
                    // Hareketin kararı değildir: karar anı ve Onaylananlar'ın onaylayanı bozulmaz (DecisionActions'ta yok).
                    TxId = null,
                    PaymentId = allocation.PaymentId,
                    ExpectationId = allocation.ExpectationId,
                    ActorKind = actor.Kind,
                    OperatorId = actor.OperatorId,
                    Surface = actor.Surface,
                    Action = BankDecisionActions.AllocationReversed,
                    RequestId = requestId,
                    RuleVersion = BankAutoApproveRule.Version,
                    // Yalnız Id ve tutar (§2.6): ad, telefon, IBAN ve müşteri yazılmaz.
                    DetailsJson = JsonSerializer.Serialize(new AllocationReversedDetails(allocation.Id, allocation.Amount),
                        DetailsJsonOptions),
                });
                await db.SaveChangesAsync(ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
                return new AllocationReverseReply(AllocationReverseKind.Ok, allocation.Id, now);
            }
            catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                // Temiz izleyiciyle baştan kurulur (§4.1: "yeniden yükle, deltayı ekle" yok); ikinci düşüş 409 stale.
                db.ChangeTracker.Clear();
                LogAllocationConflict(allocationId, ex, final: attempt == 2);
                if (attempt == 2) return AllocationReverseBare(AllocationReverseKind.Stale);
            }
            catch
            {
                // Düşen deneme izleyicide iz bırakmaz: kapsamın sonraki kaydı onu yeniden denemesin.
                db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    /// <summary>Gecikmeli bağdaştırmanın <c>enabled</c> dalı (sınıf özeti, "Gecikmeli bağdaştırmanın <c>enabled</c> dalı"; tasarım
    /// §4.4; S3b planı Görev 11, Karar 12): dekont onayının işi (<see cref="PaymentMatchReconcileJob"/>) önce buna sorar. Dekont onaylı,
    /// lisans <c>enabled</c> ve onay bağdaştırmasının planındaki (<see cref="PaymentMatchReconciler.PlanApprovalAsync"/>) tek aday
    /// <c>Since</c>'ten yeniyse yazım adayın hareketinde iskeletle yapılır (<see cref="InDecisionTransactionAsync{T}"/>; kapı ve plan her
    /// denemede yeniden okunur): doğrulanmış bağda ya da aynı kişiye elle karar verilmiş <c>None</c> satırda bağ, <c>ClosedByReceipt</c> ve
    /// <c>Evaluated</c>; doğrulanmamış ya da yöneticinin kaldırdığı adayda yalnız dekontun gap'i. Denemenin planındaki tek aday başka bir
    /// hareketse (ya da aday silindiyse) kapı ve plan yeni turda baştan okunur, Karar 12 yeni adayda uygulanır (en çok
    /// <see cref="ReceiptReconcileRounds"/> tur).</summary>
    /// <param name="paymentId">Dekont.</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    /// <returns>true: dal yazdı (bağ ve karar ya da gap). false: hiçbir şey yazılmadı, iş bugünkü gölge yolunu
    /// (<see cref="PaymentMatchReconciler.ReconcileApprovalAsync"/>) koşar — dekont onaylı değil, lisans <c>enabled</c> değil (kapı
    /// okumasının ötesinde sorgu, işlem ve kilit yok), plan yok, tek aday yok ya da <c>Since</c>'ten eski.</returns>
    /// <exception cref="ReceiptReconcileConflictException">Dalın hâli ama yazılamadı: iki denemede de çakıştı ya da planın tek adayı son
    /// turda da değişti. Hiçbir şey yazılmadı; kilitsiz gölge yola düşülmez (tasarım §4.4: <c>enabled</c> iken doğrulanmamış bağ
    /// kurulmaz; S3a Karar 2), Hangfire işi yeniden dener.</exception>
    public async Task<bool> ReconcileReceiptAsync(Guid paymentId, CancellationToken ct)
    {
        for (var round = 1; ; round++)
        {
            var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paymentId, ct);
            if (payment is not { Status: PaymentStatus.Approved }) return false;
            // Kapı önce (Karar 12): enabled olmayan lisansta bugünkü yol aynen koşar; plan, işlem ve kilit yok.
            var status = await BankQuestionGate.ReadAsync(db, payment.LicenseId, bank.Value, ct);
            if (status is not { State: BankQuestionState.Enabled, Since: { } since }) return false;
            if (await reconciler.PlanApprovalAsync(payment, ct) is not { Candidates: [var candidate] } || candidate.OccurredAt < since)
                return false;
            var step = await InDecisionTransactionAsync(candidate.Id,
                // Aday plandan sonra silindi (saklama işi ya da gölge sıfırlaması): plan yeni turda baştan okunur.
                missing: ReceiptReconcileStep.Replan,
                gate: async fresh =>
                {
                    var current = await BankQuestionGate.ReadAsync(db, fresh.LicenseId, bank.Value, ct);
                    return current.State == BankQuestionState.Enabled && current.Since is { } freshSince
                        && fresh.OccurredAt >= freshSince
                        ? null
                        : new Bypass<ReceiptReconcileStep>(ReceiptReconcileStep.Shadow);
                },
                decide: fresh => ReconcileReceiptOnceAsync(paymentId, fresh, ct),
                gaveUp: ReceiptReconcileStep.GaveUp,
                conflicted: (id, license, ex, final) =>
                {
                    // Karşı yazan bir KVKK silmesiyse silinen müşteri eşleştiricinin önbelleğinde aday kalmasın
                    // (PaymentMatchReconciler.ReevaluateUndecidedAsync'in kuralı; yeniden deneme hesabı baştan kurar).
                    reconciler.Matcher.ForgetCandidates(license);
                    // Mesaj DEĞİL yalnız tür adı ve SQL numarası (S3b planı Karar 4): istisna iletisi değer taşıyabilir (§12).
                    if (final)
                        log.LogWarning("Onay bağdaştırması: ödeme {PaymentId}, hareket {TransactionId} iki denemede de eşzamanlı bir "
                            + "yazıyla çakıştı ({ErrorType}, SQL {SqlNumber}); karar yazılmadı, gölge yola düşülmüyor, iş yeniden "
                            + "denenecek", paymentId, id, ex.GetType().Name, SqlNumberOf(ex));
                    else
                        log.LogInformation("Onay bağdaştırması: ödeme {PaymentId}, hareket {TransactionId} kaydı eşzamanlı bir "
                            + "yazıyla çakıştı ({ErrorType}, SQL {SqlNumber}); taze okumayla bir kez yeniden deneniyor", paymentId,
                            id, ex.GetType().Name, SqlNumberOf(ex));
                },
                ct,
                // Kilit altı kapı (S4 planı Karar 3): kapının Since sınaması da kilit altında; durdurma ya da hesap reddi commit
                // ettikten sonra bekleyen bağdaştırma ClosedByReceipt, bağ, IBAN durumu ve olay yazmaz, Shadow döner (K-6). Ardından
                // işin koştuğu gölge yolu da bağ ve IBAN yazmaz: hesap reddinde aday seçimi onayı kaldırılmış hesabın hareketini eler
                // (BankAccountApproval; S4 kontrolcü kararı 24), bağlantı durdurulduysa plan hiç kurulmaz.
                lockedGate: async fresh => await LockedEvaluationGateAsync(fresh, sinceBound: true, ct) is { } reason
                    ? new Bypass<ReceiptReconcileStep>(ReceiptReconcileStep.Shadow, reason)
                    : null);
            if (step == ReceiptReconcileStep.Written) return true;
            // Dal yazmadı: denemenin izlediği (bayat olabilecek) satır sonraki tura ya da iş aynı bağlamda gölge yolunu koşarsa ona
            // taşınmasın.
            db.ChangeTracker.Clear();
            if (step == ReceiptReconcileStep.Shadow) return false;
            if (step == ReceiptReconcileStep.Replan && round < ReceiptReconcileRounds)
            {
                log.LogInformation("Onay bağdaştırması: ödeme {PaymentId}, hareket {TransactionId} artık planın tek adayı değil; "
                    + "kapı ve plan yeniden okunuyor", paymentId, candidate.Id);
                continue;
            }
            if (step == ReceiptReconcileStep.Replan)
                log.LogWarning("Onay bağdaştırması: ödeme {PaymentId}, planın tek adayı {Rounds} turda da değişti (son tur hareket "
                    + "{TransactionId}); karar yazılmadı, gölge yola düşülmüyor, iş yeniden denenecek", paymentId,
                    ReceiptReconcileRounds, candidate.Id);
            // Karar 12'nin hâli yazılamadı: kilitsiz gölge yolu burada koşmaz (doğrulanmamış bağı da kurar, tasarım §4.4; satırını
            // eşzamanlı sıfırlama kaskadla jetonsuz silerdi, S3a Karar 2). Hangfire işi yeniden dener; yeniden koşu kapıyı ve planı
            // baştan okur.
            throw new ReceiptReconcileConflictException(paymentId, candidate.Id);
        }
    }

    /// <summary><see cref="ReconcileReceiptAsync"/>'in kapıyı ve planı en çok kaç turda okuduğu (ilk tur dahil): denemenin planındaki
    /// tek aday turun hareketi değilse yeni turda yeni aday işlenir; son turda da değişirse iş yeniden denenir.</summary>
    private const int ReceiptReconcileRounds = 2;

    /// <summary><see cref="ReconcileReceiptAsync"/>'in bir turunun sonucu (iskeletin değeri).</summary>
    private enum ReceiptReconcileStep
    {
        /// <summary>Dal yazdı (bağ ve karar ya da gap).</summary>
        Written,

        /// <summary>Dalın hâli değil (dekont onaylı değil, lisans <c>enabled</c> değil, plan yok, aday yok ya da birden çok, aday
        /// <c>Since</c>'ten eski): hiçbir şey yazılmadı, iş bugünkü gölge yolunu koşar.</summary>
        Shadow,

        /// <summary>Denemenin planındaki tek aday turun hareketi değil ya da hareket silindi: hiçbir şey yazılmadı, kapı ve plan yeni
        /// turda baştan okunur.</summary>
        Replan,

        /// <summary>İki denemede de çakıştı: hiçbir şey yazılmadı.</summary>
        GaveUp,
    }

    /// <summary><see cref="ReconcileReceiptAsync"/>'in bir denemesi (sınıf özeti, "Gecikmeli bağdaştırmanın <c>enabled</c> dalı"): yalnız
    /// izleyiciye yazar, kaydı iskelet yapar. Dekont onaylı değilse ya da planda tek aday yoksa <see cref="ReceiptReconcileStep.Shadow"/>,
    /// planın tek adayı başka bir hareketse <see cref="ReceiptReconcileStep.Replan"/>; ikisinde de hiçbir şey yazılmaz.</summary>
    private async Task<ReceiptReconcileStep> ReconcileReceiptOnceAsync(Guid paymentId, BankTransaction tx, CancellationToken ct)
    {
        // Satır plandan ÖNCE izlenerek okunur (jetonu okunduğu andaki değeriyle): RCSI'da her deyim kendi başındaki commit'leri görür.
        // Bu okumadan önce commit eden karar (değerlendirme, insan kararı, başka dekontun bağı) planın aday seçiminde hareketi eler;
        // sonra commit edeni jeton (satır yokken hareket başına tek satır indeksi) düşürür. Sıra ters olsaydı iki okuma arasında commit
        // eden değerlendirmenin sorusu planda aday kalır, izlenen okuma onun jetonunu özgün değer alır ve kayıt soruyu ezerdi.
        var row = await db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == tx.Id, ct);
        var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        if (payment is not { Status: PaymentStatus.Approved }
            || await reconciler.PlanApprovalAsync(payment, ct) is not { Candidates: [var candidate] } plan)
            return ReceiptReconcileStep.Shadow;
        // Arada bu hareket alındı (ya da ad daraltması değişti), tek aday başka bir hareket: Karar 12 o adayda uygulanır, kapı ve Since
        // sınaması onun hareketinde, yeni turda (gölge yolu bu adaya doğrulanmamış bağı da kurardı, tasarım §4.4).
        if (candidate.Id != tx.Id) return ReceiptReconcileStep.Replan;

        var now = DateTimeOffset.UtcNow;
        // Satırı yoksa (sink düştü) kararla doğar: ara None satırı yok.
        var created = row is null;
        row ??= new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            CreatedAt = now, UpdatedAt = now,
        };
        // Aynı kişiye elle verilmiş karar (karar anı dolu; başka kişinin kararını plan eler): bağ doğrulanmış sayılır.
        var manual = row.DecidedAt is not null;
        // Değerlendirmenin (6)'sı gibi hesap satıra yazılır; insan kararı taşıyan satıra yazılmaz (eşleştiricinin kilidi), açıklaması
        // silinmiş hareketin önerisi hesaplanmaz (§3, §12).
        if (!HoldsHumanDecision(row) && tx.DescriptionPurgedAt is null)
            PaymentMatcher.Apply(row, await reconciler.Matcher.ComputeAsync(tx, evidenceSuffix: null, ct));
        var verified = manual
            || (await reconciler.ConfirmsAsync(row, tx, plan.ReceiptCustomerId, payment.PayerName, ct)
                && !await reconciler.AdminUnlinkedAsync(tx, ct));
        if (!verified)
        {
            // Bağ kurulmaz (§4.4: "doğrulanmamışsa bağ kurmaz, gap bırakır"; yöneticinin kaldırdığı bağ kendiliğinden geri gelmez):
            // satıra dokunulmaz, hesabını değerlendirme yazar ve dekont onun gap planında aday olur.
            if (!created) db.Entry(row).State = EntityState.Detached;
            db.PaymentMatchGaps.Add(new PaymentMatchGap
            {
                Id = Guid.NewGuid(), LicenseId = payment.LicenseId, PaymentId = payment.Id,
                Reason = PaymentMatchGapReason.AmbiguousCandidates, CreatedAt = now,
            });
            log.LogInformation("Onay bağdaştırması: ödeme {PaymentId} tek adayı hareket {TransactionId}; bağ doğrulanmadı ya da "
                + "yönetici kaldırmıştı, bağ kurulmadı, gap yazıldı", payment.Id, tx.Id);
            return ReceiptReconcileStep.Written;
        }

        if (created) db.PaymentMatches.Add(row);
        await reconciler.AttachVerifiedAsync(row, tx, payment.Id, plan.ReceiptCustomerId, ct);
        row.Decision = PaymentMatchDecision.ClosedByReceipt;
        row.DecisionRevision = 1;
        row.AskReasons = null;
        row.DecidedVia = BankDecisionSurface.ReceiptApproval;
        // IBAN durumunun son havalesi her değerlendirmede, kaydın içinde ilerler (§2.5; satır yoksa yaratılmaz): tarama bu satırı bir
        // daha değerlendirmez.
        if (tx.CounterpartyIbanHash is { } hash
            && await db.BankIbanStates.FirstOrDefaultAsync(s => s.LicenseId == tx.LicenseId && s.IbanHash == hash, ct) is { } ibanState)
            Advance(ibanState, tx, now);
        db.BankDecisionEvents.Add(DecisionEvent(BankDecisionActions.Evaluated, tx, BankDecisionSurface.ReceiptApproval, now, row,
            Verdict.ClosedByReceipt));
        return ReceiptReconcileStep.Written;
    }

    /// <summary>Dekont onayı (sınıf özeti, "Dekont onayı"; tasarım §4.4, §2.7, §5.3; S3b planı Görev 10, Karar 9, 11; kontrolcü kararı
    /// K-10a): bankasız lisansta bugünkü yol; banka lisansında Aynı/Ayrı ödeme araması, "Aynı"da dekontun sabit gerekçeyle reddi,
    /// onayda bayrak açıkken soru kapanışı (yalnız <c>enabled</c>) ve tahsis, tek kayıtta. Commit sonrası etkileri (iş, etiket, push)
    /// çağıran koşar (<see cref="PaymentApprovalService.ApproveAsync"/>), yalnız onayda.</summary>
    /// <param name="paymentId">Dekont.</param>
    /// <param name="tenantCustomerId">Kiracı (lisans sahibi; personel oturumunda da): dekont onun lisansında olmalı; onayın ve "Aynı
    /// ödeme" reddinin kiracısı.</param>
    /// <param name="choice">Aynı/Ayrı ödeme seçimi; gövdesiz istekte boş. "Aynı" tek Id taşır (uç doğrular; burada çiğnenirse
    /// <see cref="ArgumentException"/>).</param>
    /// <param name="actor">Çağıran: personelde onayın <c>ApprovedByOperatorId</c>'si, olayların aktörü ve yüzeyi
    /// (<see cref="BankDecisionSurface.ReceiptApproval"/>); soru kapanışında satırın <c>DecidedVia</c>'sı.</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    public async Task<ReceiptApprovalResult> ApproveReceiptAsync(Guid paymentId, Guid tenantCustomerId, ReceiptBankChoice? choice,
        BankActor actor, CancellationToken ct)
    {
        if (choice is { Same: true, BankPaymentIds.Count: not 1 })
            throw new ArgumentException("Aynı ödeme tek banka ödemesi taşır.", nameof(choice));
        for (var attempt = 1; ; attempt++)
        {
            // Dekont izlenerek (Status jetonu okunduğu andaki değeriyle) ve lisansın banka lisansı olup olmadığı tek sorguda: bankasız
            // lisansın yolu bugünkü tek okumayı yapar. Banka lisansı panelin tanımıyla, tek yerden (BankTransferReader.BankLicenses;
            // kontrolcü kararı K-15a): bağlantılı, Since'li ya da banka ödemesi olan. Ayrı tanımda banka ödemesi olan ama Since'i ve
            // bağlantısı olmayan lisansta Aynı/Ayrı araması atlanır, para iki kez onaylanabilirdi (Review Focus 2). Tanım izleme işleci
            // taşımaz: alt sorgu dekontun izlenmesini bozmaz.
            var bankLicenses = BankTransferReader.BankLicenses(db);
            var read = await db.Payments
                .Where(p => p.Id == paymentId && p.License.CustomerId == tenantCustomerId)
                .Select(p => new { Receipt = p, BankLicense = bankLicenses.Any(l => l.Id == p.LicenseId) })
                .FirstOrDefaultAsync(ct);
            if (read is null) return ReceiptReply(PaymentDecisionOutcome.NotFound);
            if (read.Receipt.Status != PaymentStatus.Pending) return ReceiptReply(PaymentDecisionOutcome.NotPending);
            // Bankasız lisansta banka kaynaklı aday olamaz: "Aynı" bayat seçimdir (K-10a), okumadan reddedilir.
            if (!read.BankLicense)
                return choice is { Same: true }
                    ? ReceiptReply(PaymentDecisionOutcome.Conflict)
                    : await ApproveWithoutBankAsync(read.Receipt, tenantCustomerId, actor, ct);

            try
            {
                return await ApproveBankReceiptOnceAsync(read.Receipt, tenantCustomerId, choice, actor, ct);
            }
            catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                // not-pending sayılmaz (Karar 11 f; tasarım §5.3): taze okuma dekont artık beklemede değilse not-pending döner, değilse
                // bir kez daha; ikinci düşüş 409 stale. Mesaj DEĞİL yalnız tür adı ve SQL numarası (§12; Karar 4).
                db.ChangeTracker.Clear();
                if (attempt == 2)
                {
                    log.LogWarning("Dekont onayı: ödeme {PaymentId} iki denemede de eşzamanlı bir yazıyla çakıştı ({ErrorType}, SQL "
                        + "{SqlNumber}); hiçbir şey yazılmadı, 409 stale", paymentId, ex.GetType().Name, SqlNumberOf(ex));
                    return ReceiptReply(PaymentDecisionOutcome.Conflict);
                }
                log.LogInformation("Dekont onayı: ödeme {PaymentId} kaydı eşzamanlı bir yazıyla çakıştı ({ErrorType}, SQL "
                    + "{SqlNumber}); taze okumayla bir kez yeniden deneniyor", paymentId, ex.GetType().Name, SqlNumberOf(ex));
            }
            catch
            {
                // Düşen deneme izleyicide iz bırakmaz: kapsamın sonraki kaydı onu yeniden denemesin.
                db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    /// <summary>Bankasız lisansın dekont onayı (sınıf özeti, "Dekont onayı"; Karar 11 g): bugünkü yol, yalnız damga
    /// <see cref="PaymentApprovalSource.ReceiptHuman"/> ve personelde personel (Karar 11 h). Banka okuması, işlem ve kilit yok; jeton
    /// çakışması bugünkü gibi <see cref="PaymentDecisionOutcome.NotPending"/> (ödeme bağlamda değişmiş kalır, yeniden kaydedilmez).</summary>
    private async Task<ReceiptApprovalResult> ApproveWithoutBankAsync(Payment receipt, Guid tenant, BankActor actor,
        CancellationToken ct)
    {
        PaymentApprovalService.StampApproval(receipt, tenant, actor.OperatorId, PaymentApprovalSource.ReceiptHuman,
            DateTimeOffset.UtcNow);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Status jetonu: okuduktan sonra yarışan başka bir karar kazandı. Etiket ve push yalnız kazanandan gider.
            return ReceiptReply(PaymentDecisionOutcome.NotPending);
        }
        return ReceiptReply(PaymentDecisionOutcome.Decided);
    }

    /// <summary>Banka lisansında dekont onayının bir denemesi (sınıf özeti, "Dekont onayı"): hâl, dekontun kişisi, Aynı/Ayrı araması
    /// ve seçim; bayrak açıkken ya da aday varken işlem ve paylaşımlı karar kilidi içinde yazım ve kayıt. Kilitten önceki hâl ve kişi
    /// okuması yalnız işlem ve kilit açılıp açılmayacağını seçer (Karar 11 g); kilitten sonra dekont izlemesiz ayrı örnekle yeniden
    /// okunur (beklemede değilse <see cref="PaymentDecisionOutcome.NotPending"/>, hiçbir şey yazılmaz), hâl, dekontun müşterisi ve
    /// kişisi bu değerlerle yeniden çözülür; arama, soru kapanışı, tahsis ve IBAN yalnız kilit altındaki değerlerle yazılır (S4 planı
    /// Karar 2 "Koşul", Karar 3 Step 0). Yeniden denenebilir hatayı çağırana bırakır (izleyici orada boşaltılır).</summary>
    private async Task<ReceiptApprovalResult> ApproveBankReceiptOnceAsync(Payment receipt, Guid tenant, ReceiptBankChoice? choice,
        BankActor actor, CancellationToken ct)
    {
        var state = (await BankQuestionGate.ReadAsync(db, receipt.LicenseId, bank.Value, ct)).State;
        var flagOn = state != BankQuestionState.Off;
        // Dekontun kişisi izlerin kuralıyla (Karar 11 b): bilinmiyorsa arama lisansın bütün banka kaynaklı ödemelerinde, soru kapanışı
        // ve tahsis yok.
        var customer = (await traces.CustomersOfAsync(receipt.LicenseId, [receipt], ct))[receipt.Id];
        var person = customer is { } known ? await expectations.PersonOfAsync(receipt.LicenseId, known, ct) : null;

        // Bayrak kapalı ve aday yok: işlem ve kilit açılmaz (Karar 11 g); "Aynı" bayat seçimdir (taşıdığı Id güncel aday değil).
        if (!flagOn && (await traces.BankApprovedLikeAsync(receipt.LicenseId, person, receipt.Amount, receipt.PaidAt, receipt.Id,
                ct)).Count == 0)
        {
            if (choice is { Same: true }) return ReceiptReply(PaymentDecisionOutcome.Conflict);
            PaymentApprovalService.StampApproval(receipt, tenant, actor.OperatorId, PaymentApprovalSource.ReceiptHuman,
                DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(ct);
            return ReceiptReply(PaymentDecisionOutcome.Decided);
        }

        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (transaction is not null) await BankDecisionAppLock.AcquireSharedAsync(db, receipt.LicenseId, ct);
        // Kilitten sonra yeniden (S4 planı Karar 2 "Koşul", Karar 3 Step 0): özel kilidi tutan silme dekontun müşterisini boşaltıp
        // commit etmiş, kilitsiz bir karar (ret, düz onay) dekontu karara bağlamış ya da hâl değişmiş olabilir; kilitten önceki okumalar
        // RCSI'da onların öncesini gördü. Dekont AYRI, izlemesiz örnekle okunur: izlenen sorgu kimlik çözümlemesiyle aynı bayat örneği
        // döndürür (müşteri çözümü bellekteki WpfCustomerId'yi okur), ReloadAsync ise Status jetonunun özgün değerini tazeler ve kilit
        // beklenirken commit olmuş kilitsiz reddi onay kaydına çakışmasız ezdirirdi. İzlenen örneğin jetonu kilitten önceki değerinde
        // kalır: araya giren karar kayıtta yine çakışır.
        var current = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == receipt.Id, ct);
        if (current is null) return ReceiptReply(PaymentDecisionOutcome.NotFound);
        if (current.Status != PaymentStatus.Pending) return ReceiptReply(PaymentDecisionOutcome.NotPending);
        state = (await BankQuestionGate.ReadAsync(db, receipt.LicenseId, bank.Value, ct)).State;
        flagOn = state != BankQuestionState.Off;
        customer = (await traces.CustomersOfAsync(receipt.LicenseId, [current], ct))[current.Id];
        person = customer is { } lockedKnown ? await expectations.PersonOfAsync(receipt.LicenseId, lockedKnown, ct) : null;
        // Arama işlemin içinde, yazımlardan önce (kilitli okuma; Karar 11 c): seçim güncel adaylarla sınanır.
        var candidates = await traces.BankApprovedLikeAsync(receipt.LicenseId, person, receipt.Amount, receipt.PaidAt, receipt.Id,
            ct);
        if (candidates.Count > 0 && choice is null)
            return new ReceiptApprovalResult(PaymentDecisionOutcome.BankChoiceRequired, candidates);
        var now = DateTimeOffset.UtcNow;
        if (choice is { Same: true })
        {
            if (!await SameAsBankAsync(receipt, tenant, choice.BankPaymentIds[0], candidates, actor, now, ct))
                return ReceiptReply(PaymentDecisionOutcome.Conflict);
            // Dekontun güncelleme anı kayıt anında: an kilitli okumadan önce alındı (B2).
            StampPaymentsAtSave();
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return ReceiptReply(PaymentDecisionOutcome.SameAsBank);
        }
        // "Ayrı": arada yeni aday doğduysa ekran bayattır, güncel listeyle yine sorulur.
        if (choice is not null && !candidates.All(c => choice.BankPaymentIds.Contains(c.PaymentId)))
            return new ReceiptApprovalResult(PaymentDecisionOutcome.BankChoiceRequired, candidates);

        PaymentApprovalService.StampApproval(receipt, tenant, actor.OperatorId, PaymentApprovalSource.ReceiptHuman, now);
        IReadOnlyList<Guid> lifted = [];
        if (customer is { } receiptCustomer)
        {
            // Soru kapanışı yalnız enabled'da (K-6), tahsis bayrak açıkken (enabled, stopped; §2.7).
            if (state == BankQuestionState.Enabled) await CloseQuestionAsync(receipt, receiptCustomer, actor, now, ct);
            if (flagOn) lifted = await AllocateReceiptAsync(receipt, receiptCustomer, now, ct);
        }
        // Onayın anı (ApprovedAt) kalır; güncelleme anı kayıt anında (B2): arada soru kapanışı ve tahsisin okumaları var.
        StampPaymentsAtSave();
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        // Tahsisin kaldırdığı Shortage sorusunun Waiting'e dönen adımları (S3d Karar 19): commit'ten sonra koşucuya (Karar 7; kuyruk
        // hatası yutulur, 5 dakikalık iş telafi eder).
        shippingSteps.Enqueue(lifted);
        return ReceiptReply(PaymentDecisionOutcome.Decided);
    }

    /// <summary>"Aynı ödeme" (sınıf özeti, "Dekont onayı"; tasarım §4.4, Karar 11 d): seçilen Id güncel aday değilse ya da banka
    /// ödemesinin satırı kilitli okunduğunda (<see cref="LockedBankPaymentAsync"/>) artık onaylı ve banka kaynaklı değilse false
    /// (çağıran 409 <c>stale</c> döner, hiçbir şey yazılmaz). Değilse dekont sabit gerekçeyle reddedilir (ret anı olayın anı: geri alma
    /// "Aynı ödeme" dekontunu bununla bulur, Karar 13), olay iki ödemeyi bağlar; onay alanları boş kalır, banka ödemesine dokunulmaz.
    /// İzleyiciye yazar.</summary>
    private async Task<bool> SameAsBankAsync(Payment receipt, Guid tenant, Guid bankPaymentId,
        IReadOnlyList<BankApprovedCandidate> candidates, BankActor actor, DateTimeOffset now, CancellationToken ct)
    {
        if (candidates.All(c => c.PaymentId != bankPaymentId)) return false;
        // Taramanın değerine güvenilmez: satır kilitli okunur, kilit commit'e dek tutulur; geri alma aynı satırı aynı kilitle okur.
        if (await LockedBankPaymentAsync(receipt.LicenseId, bankPaymentId, track: false, ct) is not
            {
                Status: PaymentStatus.Approved,
                ApprovalSource: PaymentApprovalSource.BankHuman or PaymentApprovalSource.BankAuto,
            })
            return false;
        receipt.Status = PaymentStatus.Rejected;
        receipt.RejectedAt = now;
        receipt.RejectedByCustomerId = tenant;
        receipt.RejectReason = BankPaymentTexts.SameAsBankRejectReason;
        receipt.UpdatedAt = now;
        db.BankDecisionEvents.Add(new BankDecisionEvent
        {
            Id = Guid.NewGuid(),
            LicenseId = receipt.LicenseId,
            CreatedAt = now,
            // Hareketin kararı değildir: karar anı (hareketin son karar olayı) bozulmaz.
            TxId = null,
            PaymentId = receipt.Id,
            RelatedPaymentId = bankPaymentId,
            ActorKind = actor.Kind,
            OperatorId = actor.OperatorId,
            Surface = actor.Surface,
            Action = BankDecisionActions.SameAsBankPayment,
            RuleVersion = BankAutoApproveRule.Version,
        });
        return true;
    }

    /// <summary>Banka kaynaklı ödemenin satırı, <c>UPDLOCK</c> ile (S3b planı Karar 11 d, 13): RCSI'da da son commit'i okur, uçuştaki
    /// yazımı bekler ve güncelleme kilidini işlemin sonuna dek tutar; "Aynı ödeme" ile geri alma aynı satırda sıralanır. Açık işlemde
    /// çağrılır. InMemory'de düz okuma (kilit yok). Lisansta yoksa null.</summary>
    /// <param name="track">Geri alma ödemeyi yazar: izlenir, <c>Status</c> jetonunun özgün değeri kilitli okumanınki. "Aynı ödeme"
    /// yalnız okur: izlenmez.</param>
    private Task<Payment?> LockedBankPaymentAsync(Guid licenseId, Guid paymentId, bool track, CancellationToken ct)
    {
        var source = db.Database.IsRelational()
            ? db.Payments.FromSqlInterpolated($"SELECT * FROM [Payments] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {paymentId}")
            : db.Payments;
        return (track ? source : source.AsNoTracking())
            .FirstOrDefaultAsync(p => p.Id == paymentId && p.LicenseId == licenseId, ct);
    }

    /// <summary>Açık sorunun dekontla kapanması (sınıf özeti, "Dekont onayı"; tasarım §4.4, Karar 11 e; yalnız <c>enabled</c>'da
    /// çağrılır): aynı tutar ve ±2 gün içindeki açık sorulardan (<c>Awaiting</c>, dekontsuz, karar anı boş) önerisinin kişisi dekontun
    /// kişisi olanlar (<see cref="PaymentMatchReconciler.HumanStatusAsync"/>'in kuralı: aynı Id ya da kişi düzeyi satırda aynı kişi)
    /// TEK ise ve yönetici o hareketin bağını kaldırmamışsa (<see cref="PaymentMatchReconciler.AdminUnlinkedAsync"/>) kapanır.
    /// Başka kişiye önerili ve önerisiz soru sayılmaz, değişmez; onayı açıkça kaldırılmış hesabın hareketinin sorusu da
    /// (<see cref="BankAccountApproval.RevokedAccountIds"/>, K-6; kontrolcü kararı 32). Yazım "Bu dekontun havalesi"ninkidir: <c>ClosedByReceipt</c>,
    /// ödeme dekont, gerçek müşteri dekontun kişisinin asıl kaydı, karar anı, durum, revizyon +1, yüzey; IBAN gölge öğrenmeyle
    /// (<see cref="LearnReceiptIbanAsync"/>: <c>HumanApproval</c>, dışlanan harekette yok; IBAN durumuna dokunulmaz); olay
    /// <see cref="BankDecisionActions.ReceiptClosed"/>. Satır izlenerek yazılır (jeton): uçuştaki "Evet" ya da başka dekont kaydı
    /// düşürür. Önceki elle karar sarılmaz: açık sorunun karar anı hep boştur (S3a Karar 5), seçim onu da süzer. Sorunun hareketi
    /// ayrı deyimde okunur: silme yolları (saklama işi, hesap reddi, "Kaldır ve sil") karar kilidini almaz, hareketi ve satırı arada
    /// silip commit edebilir; RCSI'da hareket bulunamazsa <see cref="DbUpdateConcurrencyException"/> (geri almanın aynı penceresi gibi
    /// yeniden denenebilir): çağıranın taze denemesinde soru hareketle silinmiştir. İzleyiciye yazar.</summary>
    /// <param name="customer">Dekontun kişisinin asıl kaydı (izlerin kuralıyla çözülmüş).</param>
    private async Task CloseQuestionAsync(Payment receipt, Guid customer, BankActor actor, DateTimeOffset now, CancellationToken ct)
    {
        var (windowStart, windowEnd) = PaymentMatchReconciler.CandidateWindowBounds(receipt.PaidAt);
        // Onayı açıkça kaldırılmış hesabın hareketinin sorusu dekontla kapanmaz (K-6; kontrolcü kararı 32): ClosedByReceipt,
        // HumanApproval IBAN bağı ve olay yazılmaz. Kural tek yerde (BankAccountApproval; kilit altı kapı ve onay bağdaştırmasının aday
        // seçimiyle aynı, S4 kontrolcü kararı 24). Hesap reddinin silme partileri kilitsizdir: soru onay kaldırıldıktan sonra da durur.
        var revoked = db.BankAccounts.RevokedAccountIds(receipt.LicenseId);
        var transfers = db.BankTransactions
            .Where(t => t.LicenseId == receipt.LicenseId && t.Amount == receipt.Amount && t.OccurredAt >= windowStart
                        && t.OccurredAt <= windowEnd && !revoked.Contains(t.ObifinAccountId))
            .Select(t => t.Id);
        var open = await db.PaymentMatches
            .Where(m => m.LicenseId == receipt.LicenseId && m.Decision == PaymentMatchDecision.Awaiting && m.PaymentId == null
                        && m.DecidedAt == null && m.ProposedWpfCustomerId != null && transfers.Contains(m.BankTransactionId))
            .ToListAsync(ct);
        var mine = new List<(PaymentMatch Row, PaymentMatchStatus Status)>();
        foreach (var row in open)
            if (await reconciler.HumanStatusAsync(row, customer, ct) is { ConfirmsProposal: true } human)
                mine.Add((row, human.Status));
        if (mine is not [var (question, status)]) return;
        var tx = await db.BankTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == question.BankTransactionId, ct)
            ?? throw new DbUpdateConcurrencyException(
                "Sorunun hareketi sorular okunduktan sonra silindi; dekont onayı taze okumayla yeniden kurulur.");
        if (await reconciler.AdminUnlinkedAsync(tx, ct)) return;

        question.Status = status;
        question.Decision = PaymentMatchDecision.ClosedByReceipt;
        question.PaymentId = receipt.Id;
        question.ActualWpfCustomerId = customer;
        question.DecidedAt = now;
        question.DecisionRevision++;
        question.DecidedVia = actor.Surface;
        var (memoryId, priorSource) = await LearnReceiptIbanAsync(tx, question, customer, ct);
        db.BankDecisionEvents.Add(HumanEvent(BankDecisionActions.ReceiptClosed, tx, actor, requestId: null, now, question,
            new HumanChange(customer, ReasonCode: null, PaymentId: receipt.Id,
                Details: new ReceiptClosedDetails(question.Decision.ToString().ToLowerInvariant(), question.DecisionRevision,
                    memoryId, priorSource))));
    }

    /// <summary>Dekont tahsisi (sınıf özeti, "Dekont onayı"; tasarım §4.2 son paragrafı, Karar 9; bayrak açıkken çağrılır): dekontun
    /// kişisinin okunan kayıtlarından aday birimler (<see cref="PaymentAllocationWriter.ReceiptUnits"/>), satırlar kuraldan
    /// (<see cref="PaymentExpectationMath.AllocateReceipt"/>; üretemezse tahsis yok, ödeme tahsissiz sayılır, §5-6), dekontun Id'siyle
    /// <c>Payment</c> tahsisi; tahsis alan birimlerin kapsamlarının vazgeçilmemiş bütün kayıtlarının jetonu okunan sürümden +1
    /// (§5.3). Tahsis kalanı kapatırsa o birimi seçmiş bekleyen <c>Shortage</c> sorusu aynı kayıtta kalkar
    /// (<see cref="ShortageTracker.LiftOnAllocationAsync"/>; S3d Karar 19). İzleyiciye yazar; <c>Waiting</c>'e dönen adımları döner
    /// (çağıran commit'ten sonra kuyruklar).</summary>
    private async Task<IReadOnlyList<Guid>> AllocateReceiptAsync(Payment receipt, Guid customer, DateTimeOffset now,
        CancellationToken ct)
    {
        var person = await expectations.ReadAsync(receipt.LicenseId, customer, receipt.Amount, now, ct);
        var units = PaymentAllocationWriter.ReceiptUnits(person);
        if (PaymentExpectationMath.AllocateReceipt(units, receipt.Amount) is not { } lines) return [];
        var allocated = lines.Select(l => l.RecordId).ToHashSet();
        await allocations.WriteAsync(receipt.LicenseId, receipt.Id, lines,
            units.Where(u => allocated.Contains(u.Representative)).SelectMany(u => person.Tokens[u.Key]), now, ct);
        return await shortages.LiftOnAllocationAsync(receipt.LicenseId, person, lines, receipt.Id, now, ct);
    }

    /// <summary>Yalnız türüyle dekont onayı sonucu (aday listesi boş).</summary>
    private static ReceiptApprovalResult ReceiptReply(PaymentDecisionOutcome outcome) => new(outcome, []);

    /// <summary>"Evet"in commit sonrası etkileri (tasarım §4.1, §10; S3b planı Görev 8-9, Karar 10, 24; S3c planı Karar 3), sırasıyla:
    /// onaylanan ödemenin <c>PaymentApproved</c> etiketi (banka satırında da "Bu dekontu onayla"nın dekontunda da shopper'ın telefonu,
    /// shopper'sız ödemede onaylanan asıl kaydın telefonu; <see cref="PaymentDecisionEffects.LabelAsync"/>), onaylanan ödemenin shopper
    /// push'u (<see cref="PaymentDecisionEffects.NotifyShopperAsync"/>; metin ödemenin kaynağından: banka satırında "Ödemen alındı.",
    /// "Bu dekontu onayla"nın dekontunda dekont onayının bugünkü "Dekontun onaylandı."'sı), ardından "Evet" çift öğrettiyse ya da
    /// tazelediyse aynı özetin eşleşmeyen satırlarının yeniden değerlendirmesi (<see cref="ReevaluateSameIbanUnmatchedAsync"/>; önce
    /// izleyici boşaltılır, etiketin düşen kaydı onun işlemine taşınmaz), en sonda nedensiz (<c>Waiting</c>) kargo adımlarının
    /// koşucuya kuyruklanması (<see cref="ShippingStepTrigger.Enqueue"/>; tasarım §4.6.1-4, S3d planı Görev 7, Karar 7: koşucu istek
    /// içinde koşmaz, kuyruğa alınamazsa log ve 5 dakikalık iş telafi eder). Gölge bağdaştırma işi yok (§4.1:
    /// <c>PaymentMatchReconcileJob</c> zamanlanmaz). Karar commit edilmiştir; bunlar onu geri almaz (push'un arızası uyarıdır).</summary>
    private async Task AfterConfirmAsync(ConfirmFollowUp followUp, BankDecisionSurface surface, CancellationToken ct)
    {
        // Etiket §4.1'in "Evet" kuralıyla, "Bu dekontu onayla"da da ("Evet" bekleyen dekontu onaylar): shopper'sız ödemede onaylanan
        // asıl kayıt. Yedeksiz etiket panelden dekont onayının (PaymentApprovalService) bugünkü davranışıdır, bu kolun değil.
        await effects.LabelAsync(followUp.Payment, followUp.Customer, WaLabelEvent.PaymentApproved, ct);
        // Her yeni "Evet"in ödemesine push, dekont onayındaki gibi etiketten sonra (S3c Karar 3): metin ödemenin kaynağından (banka
        // satırı "Ödemen alındı.", "Bu dekontu onayla"nın dekontu dekont onayının bugünkü push'u, Karar 10). Yalnız commit'ten sonra,
        // karar işleminin dışında; hata yalıtımı effects'tedir.
        await effects.NotifyShopperAsync(followUp.Payment, approved: true, ct);
        if (followUp.ReevaluateHash is { } hash)
        {
            // Etiket kaydı düşerse uygulayıcı hatayı yutar ama eklediği satırı izleyicide bırakır; ReevaluateUnmatchedAsync
            // çağıranın bağlamında bekleyen değişiklik istemez (ilk hedefin kaydı satırı alakasız bir karar işleminde yeniden
            // denerdi: tekil indekste 2601, yanıltıcı çakışma logu ve boşa bir deneme). Karar commit edildi; buradan sonra
            // yalnız izin alanları okunur.
            db.ChangeTracker.Clear();
            await ReevaluateSameIbanUnmatchedAsync(followUp.Payment.LicenseId, followUp.TransactionId, hash, surface, ct);
        }

        // Kargo koşucusunun tetiği (S3d Karar 7): adımlar commit edildi, koşucu Hangfire'ın kapsamında bağlar. Kuyruk hatası yutulur.
        shippingSteps.Enqueue(followUp.WaitingSteps);
    }

    /// <summary>
    /// "Evet"in yeniden değerlendirme tetiği (S3b planı Karar 24; S3a Karar 15; sınıf özeti, "<c>Unmatched → Awaiting</c> ayrı
    /// yoldan"): commit'ten sonra aynı lisans ve özetin eşleşmeyen satırları en yeniden başlayarak, en çok
    /// <see cref="PaymentMatchReconciler.MaxReevaluationsPerTrigger"/> satır, <see cref="ReevaluateUnmatchedAsync"/> ile (kendi
    /// işlemi, kilidi ve yeniden denemesiyle). Seçim Karar 15'inkidir, taramanın 3. aşamasıyla aynı sorgudan
    /// (<see cref="UnmatchedReevaluationRows"/>: dışlanmamış, açıklaması silinmemiş, karar anı ve dekont boş, pencere
    /// <see cref="PaymentMatchReconciler.ReevaluationSince"/>, "Hayır" denmiş ya da geri alınmış satır yok); "özetin satırdan yeni bağı"
    /// ölçütünün yerini "Evet"in öğrettiği ya da tazelediği bağ alır (aynı lisans ve özet, tetikleyen hareket hariç). Servis her
    /// satırı taze okuyup yeniden sınar (dışlama ve <c>enabled</c> dahil). Gölgedeki <c>None</c> satırlar tetiklenmez: onları taramanın
    /// 2. aşaması yakalar. Düşerse kararı geri almaz: uyarı logu yalnız hareket Id'sini ve hata türünü taşır (§12), sonraki tarama
    /// telafi eder.
    /// </summary>
    private async Task ReevaluateSameIbanUnmatchedAsync(Guid licenseId, Guid triggerTransactionId, string ibanHash,
        BankDecisionSurface surface, CancellationToken ct)
    {
        try
        {
            var since = reconciler.ReevaluationSince(DateTimeOffset.UtcNow);
            var targets = await UnmatchedReevaluationRows(db, bank.Value, since)
                .Where(r => r.Transaction.LicenseId == licenseId && r.Transaction.CounterpartyIbanHash == ibanHash
                            && r.Transaction.Id != triggerTransactionId)
                .OrderByDescending(r => r.Transaction.OccurredAt).ThenBy(r => r.Transaction.Id)
                .Select(r => r.Transaction.Id)
                .Take(PaymentMatchReconciler.MaxReevaluationsPerTrigger)
                .ToListAsync(ct);
            foreach (var target in targets)
                await ReevaluateUnmatchedAsync(target, surface, ct);
        }
        catch (Exception ex)
        {
            // Kapsamın sonraki kaydına iz taşınmasın (iskelet düşen denemenin izini zaten atar).
            db.ChangeTracker.Clear();
            // Mesaj DEĞİL yalnız tür adı: istisna iletisi değer taşıyabilir (§12).
            log.LogWarning("\"Evet\": hareket {TransactionId} çift öğretti ama aynı özetin eşleşmeyen satırları yeniden "
                + "değerlendirilemedi ({ErrorType}); karar kalıcı, telafi taraması (bank-match-sweep) tamamlar",
                triggerTransactionId, ex.GetType().Name);
        }
    }

    /// <summary><see cref="ConfirmAsync"/>'in bir denemesi (sınıf özeti, "Evet" ve "Evet"in dekont kolları): yalnız izleyiciye yazar,
    /// kaydı iskelet yapar. Reddedilen deneme izleyiciye hiçbir şey yazmaz: bütün sınamalar yazımdan öncedir. Yazan deneme commit
    /// sonrası etkilerin girdisini <paramref name="attempt"/>'e bırakır (her deneme önce boşaltır).</summary>
    private async Task<BankDecisionReply> ConfirmOnceAsync(BankTransaction tx, BankConfirmInput input, BankActor actor,
        Guid tenantCustomerId, string destructionActor, ConfirmAttempt attempt, CancellationToken ct)
    {
        attempt.FollowUp = null;
        var (row, rejected) = await HumanRowAsync(tx, input.Revision, input.RequestId,
            decision => decision is PaymentMatchDecision.Awaiting or PaymentMatchDecision.Unmatched, ct);
        if (row is null) return rejected!;
        // Dekonta bağlı satır onaylanmaz: "Evet" ikinci bir ödeme yazıp bağı ezerdi (tasarım §3).
        if (row.PaymentId is not null) return Bare(BankDecisionReplyKind.Stale);

        // Müşteri deneme içinde asıl kayda çözülür: uçla deneme arasındaki birleştirme kopyayı yönlendirmiş olabilir (Karar 6).
        var (customer, refused) = await LiveCanonicalAsync(tx.LicenseId, input.CustomerId, ct);
        if (refused is not null) return refused;

        var now = DateTimeOffset.UtcNow;
        var person = await expectations.ReadAsync(tx.LicenseId, customer, tx.Amount, now, ct);
        // Canlı kira kişi genelinde: begin net tutarı yazmadı, sunucudaki tutar önceki kaydınki (tasarım §2.1). Seçilen her kayıt
        // kişinin listesinde ve sürümü eşit olmalı: listede olmayan (yalnız salt okunur tahsis satırıyla görünen kapanmış kayıt
        // dahil) ya da sürümü değişmiş kayıt bayat ekrandır (§4.2, Karar 5).
        if (person.LiveLease
            || !input.Requests.All(r => person.Rows.Any(listed => listed.RecordId == r.Id && listed.Version == r.Version)))
            return Bare(BankDecisionReplyKind.Stale);

        // Dekont kolları (Karar 10 ve Görev 9 eki K-9a; sınıf özeti, "Evet"in dekont kolları): dekontun okunan hâli ekranınkine
        // (telin jetonu) eşit olmalı, kol o hâlden çıkar. Onaylı dekont "Bu dekontun havalesi"dir (ayrı yazım); bekleyen dekont "Bu
        // dekontu onayla"dır: düz "Evet"in yazımı, banka satırı yerine dekontla.
        Payment? receipt = null;
        if (input.ReceiptPaymentId is { } receiptId)
        {
            if (await CandidateReceiptAsync(tx, receiptId, input.ReceiptStatus, person.Person, ct) is not { } candidate)
                return Bare(BankDecisionReplyKind.Stale);
            if (candidate.Receipt.Status == PaymentStatus.Approved)
                return await LinkReceiptAsync(tx, row, candidate, customer, input, actor, destructionActor, now, ct);
            receipt = candidate.Receipt;
        }

        // Olayın türü, reeval'ı (Karar 26) ve confirmsProposal'ı (S3c planı Karar 9 c) insanın gördüğü öneriden ve kanıttan:
        // yazımdan önce okunur.
        var (status, confirmsProposal) = await reconciler.HumanStatusAsync(row, customer, ct);
        var kind = receipt is not null ? ConfirmKinds.ReceiptApprove
            : row.ProposedWpfCustomerId is not null
                ? confirmsProposal ? ConfirmKinds.Proposal : ConfirmKinds.OtherCustomer
                : await ChosenFromCandidatesAsync(tx, row, customer, ct) ? ConfirmKinds.Candidate : ConfirmKinds.Manual;
        var reeval = ReevaluatedProposal(row);

        // Elle eşlenmiş Unmatched satırın (karar anı dolu, dekontsuz) kararı başka müşteri satırındaysa izi önce kaldırma
        // kuralıyla sarılır (Karar 2; satır düzeyi, Karar 1: aynı kişinin öbür satırı da): başka kişide kalsaydı yeni kişinin çifti
        // Shared yazardı. İlkel sildiği bağdan türeyen öbür önerileri de boşaltır, yeni çift öğretilmeden önce (B3, C1): bayat
        // ekranın "Evet"i silinen bağın kişisine yanlış bir banka ödemesi yazmasın. Aynı satırda ize dokunulmaz (boşaltma da yok):
        // çifti aşağıda "Evet"in kuralı yükseltir ya da tazeler.
        if (row.DecidedAt is not null && row.ActualWpfCustomerId != customer)
            await RewindDecisionIbanAsync(tx, row, ManualDecisionOverriddenReason, destructionActor, now, ct);

        Payment payment;
        if (receipt is null)
        {
            payment = await BankPaymentAsync(tx, customer, actor, tenantCustomerId, now, ct);
            db.Payments.Add(payment);
        }
        else
        {
            // "Bu dekontu onayla" (Karar 10): yeni satır yok. Dekont banka onayıyla damgalanır ve harekete bağlanır; müşterisi
            // (WpfCustomerId) türetme kuralının alanıdır, dokunulmaz. Kayıt dekontun Status jetonuyla: arada verilen dekont kararı düşer.
            PaymentApprovalService.StampApproval(receipt, tenantCustomerId, actor.OperatorId, PaymentApprovalSource.BankHuman, now);
            receipt.BankTransactionId = tx.Id;
            payment = receipt;
        }
        row.Status = status;
        row.Decision = PaymentMatchDecision.Approved;
        row.PaymentId = payment.Id;
        row.ActualWpfCustomerId = customer;
        row.DecidedAt = now;
        row.DecisionRevision++;
        row.DecidedVia = actor.Surface;

        // IBAN (Karar 2): çift ve kararın işareti; öğretince IBAN durumu. Öğretmeyen "Evet" IBAN durumuna dokunmaz. Durum satırı
        // (izlenen, jetonuyla) Shared'i belirleyen kişi sayımından ÖNCE okunur: RCSI'da her deyim kendi başındaki commit'leri görür;
        // sayımdan sonra okunsaydı iki okuma arasında commit eden eşzamanlı "Evet"in çifti sayımda görünmez, durum okuması onun
        // yazdığı jetonu özgün değer alır ve kayıt bayat sayımla geçerdi. Bu sırayla durum okumasından önceki commit sayımda görünür,
        // sonrakini jeton (satır yokken tekil indeks) düşürür, yeniden deneme taze sayımla yazar.
        var ibanState = await TrackedIbanStateAsync(tx, ct);
        var iban = await reconciler.ConfirmIbanAsync(row, tx, customer, ct);
        if (iban.Taught) ConfirmIbanState(tx, ibanState, iban, now);

        // Kargo adımının doğumu (S3d planı Görev 5, Karar 5-6): neden, seçilen kümenin OrderSetReliable'ı, küçülme izi ve fark,
        // tahsisten önce: person ödeme öncesi okumadır, güncel borç bu ödemeden önceki borçtur. Lisansın bugünkü kargo ayarı ve
        // kişinin alıcı-öder bayrağı orada okunur.
        var selected = input.Requests.Select(r => r.Id).ToList();
        var birth = await PaymentShipmentSteps.BirthAsync(db, tx.LicenseId, person, selected, tx.Amount, ct);

        // Tahsis ve kayıt jetonu (Karar 8): birimler yalnız seçilen session: kayıtlardan, satırlar kuraldan; jeton seçilen birimlerin
        // kapsamlarının vazgeçilmemiş bütün kayıtlarında, okuyucunun gördüğü sürümden.
        var units = PaymentAllocationWriter.ConfirmUnits(person, selected);
        var lines = PaymentExpectationMath.AllocateConfirm(units, tx.Amount);
        await allocations.WriteAsync(tx.LicenseId, payment.Id, lines, units.SelectMany(u => person.Tokens[u.Key]), now, ct);
        // Shortage kalanı izler (S3d Karar 19): bu tahsisle kalanı kapanan birimi seçmiş başka ödemenin bekleyen Shortage sorusu aynı
        // kayıtta kalkar; Waiting'e dönen adımları commit'ten sonra tetik koşucuya verir.
        var lifted = await shortages.LiftOnAllocationAsync(tx.LicenseId, person, lines, payment.Id, now, ct);

        // Kargo adımı (Karar 25; S3d Karar 5): ödeme × müşteri satırı başına, hepsi doğumun nedeniyle (yoksa Waiting, varsa
        // NeedsDecision); donmuş küme seçilen kira kayıtlarından. Nedensiz adımları commit'ten sonra tetik koşucuya verir (S3d Karar 7).
        var steps = await PaymentShipmentSteps.AddAsync(db, tx.LicenseId, payment.Id, selected, customer, birth.Reason, now, ct);

        var allocated = lines.ToDictionary(l => l.RecordId, l => l.Amount);
        var details = new ConfirmDetails(row.Decision.ToString().ToLowerInvariant(), row.DecisionRevision, kind, reeval,
            confirmsProposal, iban.MemoryId, iban.PriorSource?.ToString(),
            input.Requests.Select(r => new ConfirmDetails.Pick(r.Id, r.Version, allocated.GetValueOrDefault(r.Id))).ToList(),
            tx.Amount, birth.Reason?.ToString().ToLowerInvariant(), birth.Shrunk, birth.Difference);
        db.BankDecisionEvents.Add(HumanEvent(BankDecisionActions.Confirmed, tx, actor, input.RequestId, now, row,
            new HumanChange(customer, ReasonCode: null, PaymentId: payment.Id,
                ExpectationId: input.Requests.Count == 1 ? input.Requests[0].Id : null, Details: details,
                OrderSetReliable: birth.OrderSetReliable)));
        attempt.FollowUp = new ConfirmFollowUp(tx.Id, payment, customer, iban.Taught ? tx.CounterpartyIbanHash : null,
            WaitingSteps: steps.Where(s => s.State == PaymentShipmentStepState.Waiting).Select(s => s.Id).Concat(lifted).ToList());
        return new BankDecisionReply(BankDecisionReplyKind.Ok, row.Decision, row.DecisionRevision, row.DecidedVia, now);
    }

    /// <summary>Müşterinin asıl kaydı, deneme içinde (Karar 6): kopya asıl kayda çözülür (uçla deneme arasındaki birleştirme); kayıt
    /// lisansta yoksa <see cref="BankDecisionReplyKind.NotFound"/>, silinmişse (<c>PurgedAt</c>)
    /// <see cref="BankDecisionReplyKind.CustomerPurged"/>: hiçbir şey yazılmaz. İsteğin müşterisine ve "Bu dekontun havalesi"nde
    /// kararın müşterisine (dekontunki, Karar 10) uygulanır. Okur, yazmaz.</summary>
    private async Task<(Guid Customer, BankDecisionReply? Refused)> LiveCanonicalAsync(Guid licenseId, Guid id, CancellationToken ct)
    {
        var customer = await new CustomerIdResolver(db).CanonicalOfAsync(licenseId, id, ct);
        var projection = await db.WpfCustomerProjections.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.Id == customer)
            .Select(p => new { p.PurgedAt })
            .FirstOrDefaultAsync(ct);
        return projection is null ? (customer, Bare(BankDecisionReplyKind.NotFound))
            : projection.PurgedAt is not null ? (customer, Bare(BankDecisionReplyKind.CustomerPurged))
            : (customer, null);
    }

    /// <summary>Dekont kolunun dekontu (sınıf özeti, "Evet"in dekont kolları; Karar 10 ve Görev 9 eki K-9a), izlenerek: <c>Status</c>
    /// jetonu okunduğu andaki değerindedir, kayıtta arada verilen dekont kararı düşer. Okunan hâl ekranda görülenden
    /// (<paramref name="shown"/>: telin <c>receiptStatus</c>'u, dekontun jetonu) farklıysa null: ekran bayattır, kol sessizce değişmez
    /// ("Bu dekontu onayla" "Bu dekontun havalesi"ne dönmez, tersi de). Karşılaştırma her denemededir: dekont kararı isteğin ilk
    /// okumasından önce commit etse de, istek jetonda kaybedip yeniden denense de yanıt aynıdır. Jetonsuz istek (uç onu 400'le
    /// reddeder) hiçbir hâlle eşleşmez. Havalenin aday dekontu değilse (<see cref="BankTransferReader.ReceiptCandidatesAsync"/>;
    /// bulunamayan ya da başka lisansın dekontu da) ya da izlenen okuma ile aday okuması arasında hâli değiştiyse (ayrı deyimler) de
    /// null. Çağıran null'da <c>stale</c> döner, hiçbir şey yazılmaz. Dekontun aday kuralıyla çözülen müşterisi de döner (bilinmiyorsa
    /// boş). Yazmaz.</summary>
    private async Task<ConfirmReceipt?> CandidateReceiptAsync(BankTransaction tx, Guid receiptId, PaymentStatus? shown,
        PersonRef person, CancellationToken ct)
    {
        var receipt = await db.Payments.FirstOrDefaultAsync(p => p.Id == receiptId && p.LicenseId == tx.LicenseId, ct);
        if (receipt is null || receipt.Status != shown) return null;
        var candidate = (await reader.ReceiptCandidatesAsync(tx.LicenseId, person, tx.Amount, tx.OccurredAt, tx.Id, ct))
            .FirstOrDefault(c => c.PaymentId == receipt.Id);
        return candidate is not null && candidate.Status == receipt.Status ? new ConfirmReceipt(receipt, candidate.CustomerId) : null;
    }

    /// <summary>"Bu dekontun havalesi" (sınıf özeti, "Evet"in dekont kolları; tasarım §4.4, S3b planı Karar 10, 2, 4): onaylı ve hiçbir
    /// harekete bağlanmamış aday dekont havalenin kendisidir. Seçilen istek varsa <see cref="BankDecisionReplyKind.InvalidRequest"/>
    /// (ödeme, tahsis ve adım yok; jeton tuttuktan sonra: yalnız gerçek istemci hatası). Kararın müşterisi dekontun çözülen müşterisi
    /// (bilinmiyorsa isteğin asıl kaydı), asıl kayda çözülür, silinmişse reddedilir. Satır <c>ClosedByReceipt</c> (dekont, gerçek
    /// müşteri, karar anı, durum, revizyon +1, yüzey), IBAN gölge öğrenmeyle, dekontun açık gap'i çözülür, <c>Confirmed</c> olayı (tür
    /// <c>receipt-link</c>); dekonta dokunulmaz. Önceki elle kararın izi kararın müşterisi başkaysa önce sarılır (Karar 2), silinen
    /// bağdan türeyen öbür öneriler aynı ilkelde boşalır (<see cref="RewindDecisionIbanAsync"/>; B3, C1). Yalnız izleyiciye yazar;
    /// commit sonrası etki yok.</summary>
    private async Task<BankDecisionReply> LinkReceiptAsync(BankTransaction tx, PaymentMatch row, ConfirmReceipt link,
        Guid requestCustomer, BankConfirmInput input, BankActor actor, string destructionActor, DateTimeOffset now,
        CancellationToken ct)
    {
        // Ödeme, tahsis ve adım yok: seçilen istek bu kolda geçersizdir (Karar 4, 10). Jeton (ekranın onaylı gördüğü dekont) tuttu,
        // dekont onaylı ve bağsız okundu: bayat ekran buraya varmadan stale aldı, bu 400 yalnız gerçek istemci hatasıdır.
        if (input.Requests.Count > 0) return Bare(BankDecisionReplyKind.InvalidRequest);
        // Kararın müşterisi dekontunki (bağdaştırmanın bağı gibi; §11.4'ün uyumu da onunla ölçülür), bilinmiyorsa isteğinki.
        var customer = requestCustomer;
        if (link.Customer is { } receiptCustomer)
        {
            (customer, var refused) = await LiveCanonicalAsync(tx.LicenseId, receiptCustomer, ct);
            if (refused is not null) return refused;
        }
        var reeval = ReevaluatedProposal(row);

        // Elle eşlenmiş Unmatched satır: önceki kararın izi kaldırma kuralıyla önce sarılır (Karar 2); silinen çift aşağıdaki gölge
        // öğrenmenin kişi sayımına girmez, başka kişide kalsaydı dekontun müşterisinin çifti çelişkiye düşerdi. İlkel sildiği bağdan
        // türeyen öbür önerileri de boşaltır, gölge öğrenmeden önce (B3, C1). Aynı müşteride sarma ve boşaltma yok.
        if (row.DecidedAt is not null && row.ActualWpfCustomerId != customer)
            await RewindDecisionIbanAsync(tx, row, ManualDecisionOverriddenReason, destructionActor, now, ct);

        // Kişi düzeyinde önerinin kişisi mi (olayın confirmsProposal'ı, S3c planı Karar 9 c): uyum dekontla kapanan kişiyle ölçülür.
        (row.Status, var confirmsProposal) = await reconciler.HumanStatusAsync(row, customer, ct);
        row.Decision = PaymentMatchDecision.ClosedByReceipt;
        row.PaymentId = link.Receipt.Id;
        row.ActualWpfCustomerId = customer;
        row.DecidedAt = now;
        row.DecisionRevision++;
        row.DecidedVia = actor.Surface;
        var (memoryId, priorSource) = await LearnReceiptIbanAsync(tx, row, customer, ct);
        // Dekontun açık gap'i bu hareketle çözülür (öbür ClosedByReceipt yollarının kuralı); gap'i yoksa (onay işi koşmadı ya da
        // müşterisi bilinmiyordu) yazılacak bir şey yok.
        var gap = await db.PaymentMatchGaps.FirstOrDefaultAsync(
            g => g.LicenseId == tx.LicenseId && g.PaymentId == link.Receipt.Id && g.ResolvedAt == null, ct);
        if (gap is not null)
        {
            gap.ResolvedBankTransactionId = tx.Id;
            gap.ResolvedAt = now;
        }

        // Adım doğmaz: kargo alanları boş yazılır (S3d Karar 27), olayın OrderSetReliable'ı boş kalır.
        var details = new ConfirmDetails(row.Decision.ToString().ToLowerInvariant(), row.DecisionRevision, ConfirmKinds.ReceiptLink,
            reeval, confirmsProposal, memoryId, priorSource, [], tx.Amount, ShippingReason: null, Shrunk: null, Difference: null);
        db.BankDecisionEvents.Add(HumanEvent(BankDecisionActions.Confirmed, tx, actor, input.RequestId, now, row,
            new HumanChange(customer, ReasonCode: null, PaymentId: link.Receipt.Id, Details: details)));
        return new BankDecisionReply(BankDecisionReplyKind.Ok, row.Decision, row.DecisionRevision, row.DecidedVia, now);
    }

    /// <summary>"Bu dekontun havalesi"nin IBAN'ı (sınıf özeti, "Evet"in dekont kolları; Karar 10): öbür <c>ClosedByReceipt</c> yolları
    /// gibi gölge öğrenme (<see cref="PaymentMatchReconciler.LearnIbanAsync"/>, <see cref="IbanMemorySource.HumanApproval"/>): satırın
    /// çifti varsa tazelenir, yoksa özetin sayılan bağları yalnız bu kişideyse çift yazılır, başka kişininki çelişkidir; öğretince ya da
    /// tazeleyince kararın işareti yazılır. Dışlanan harekette öğretilmez (§2.5; elle eşlemenin kuralı). IBAN durumuna dokunmaz. Olayın
    /// çifti (<c>memoryId</c>: yazılan ya da tazelenen) ve önceki kaynağı (<c>learnedFrom</c>: tazelenen çiftinki, gölge öğrenme onu
    /// değiştirmez; yeni çiftte boş) döner, öğretmediyse ikisi de boş. İzleyiciye yazar.</summary>
    private async Task<(Guid? MemoryId, string? PriorSource)> LearnReceiptIbanAsync(BankTransaction tx, PaymentMatch row,
        Guid customer, CancellationToken ct)
    {
        if (reconciler.Matcher.IsExcluded(tx)) return (null, null);
        var outcome = await reconciler.LearnIbanAsync(row, tx, customer, IbanMemorySource.HumanApproval, ct);
        if (outcome is not (ManualMatchIbanOutcome.Learned or ManualMatchIbanOutcome.Refreshed)) return (null, null);
        // Yazılan çift izleyiciye eklenmiş, tazelenen izlenerek okunmuştur; silinmek üzere işaretli (sarılan önceki kararın) çift değil.
        var pair = db.ChangeTracker.Entries<CustomerIbanMemory>()
            .Where(e => e.State != EntityState.Deleted && e.Entity.LicenseId == tx.LicenseId
                        && e.Entity.IbanHash == tx.CounterpartyIbanHash && e.Entity.WpfCustomerId == customer)
            .Select(e => e.Entity)
            .FirstOrDefault();
        return (pair?.Id, outcome == ManualMatchIbanOutcome.Refreshed ? pair?.LearnedFrom.ToString() : null);
    }

    /// <summary>Olayın <c>reeval</c>'ı (Karar 26): öneri var ve kanıtı <see cref="PaymentMatcher.ReevaluationEvidenceSuffix"/> ekli. §11.4
    /// sonradan (IBAN hafızası değişince) üretilmiş ÖNERİYE verilen kararları ayrı sayar; sonuçsuz ya da yalnız aday üreten yeniden
    /// değerlendirme de kanıta eki yazar, önerisiz satırdaki seçim (aday, seçici ya da dekont) o sayaca girmez. İnsanın gördüğü satırdan,
    /// yazımdan önce okunur.</summary>
    private static bool ReevaluatedProposal(PaymentMatch row) =>
        row.ProposedWpfCustomerId is not null
        && row.Evidence?.EndsWith(PaymentMatcher.ReevaluationEvidenceSuffix, StringComparison.Ordinal) == true;

    /// <summary>Önerisiz sorudaki seçim adaylardan mı (olayın <c>candidate</c> türü, Karar 26): yalnız <c>Awaiting</c> satırda (liste
    /// adayları yalnız orada gösterir), seçilen müşteri eşleştiricinin aday kişilerinden birinin kişisiyse
    /// (<see cref="PaymentMatcher.CandidatePersonsAsync"/>, <see cref="PaymentMatcher.SamePersonAsync"/>). Okur, yazmaz.</summary>
    private async Task<bool> ChosenFromCandidatesAsync(BankTransaction tx, PaymentMatch row, Guid customer, CancellationToken ct)
    {
        if (row.Decision != PaymentMatchDecision.Awaiting) return false;
        var matcher = reconciler.Matcher;
        foreach (var candidate in await matcher.CandidatePersonsAsync(tx, ct))
            if (await matcher.SamePersonAsync(tx.LicenseId, candidate, customer, ct)) return true;
        return false;
    }

    /// <summary>Hareketin özetinin IBAN durumu satırı, izlenerek (jetonu okunduğu andaki değeriyle); özet ya da satır yoksa null.
    /// "Evet" onu kişi sayımından önce okur (<see cref="ConfirmIbanState"/>).</summary>
    private async Task<BankIbanState?> TrackedIbanStateAsync(BankTransaction tx, CancellationToken ct) =>
        tx.CounterpartyIbanHash is { } hash
            ? await db.BankIbanStates.FirstOrDefaultAsync(s => s.LicenseId == tx.LicenseId && s.IbanHash == hash, ct)
            : null;

    /// <summary>"Evet"in IBAN durumu (tasarım §2.5; S3b planı Karar 2), yalnız çift öğretildiyse ya da yükseltildiyse: satır yoksa
    /// yazılır, varsa <c>Disputed</c> kalkar; son havale <c>max(eski, min(OccurredAt, şimdi))</c>; <c>Shared</c> özetin sayılan bağları
    /// (kendi çifti dahil, kaynağa bakılmadan; temkinli yön) iki ya da daha çok kişiye düşüyorsa yazılır, kalkmaz.
    /// <paramref name="state"/> kişi sayımından (<see cref="IbanConfirmOutcome.PersonCount"/>) ÖNCE izlenerek okunmuş satırdır
    /// (<see cref="TrackedIbanStateAsync"/>; yoksa null). Satır her öğretimde yazılır (<c>UpdatedAt</c> değişmiş işaretlenir, bağlam
    /// damgalar): eşzamanlı iki "Evet" özet başına bu satırda sıralanır. Rakip durum okumasından önce commit ettiyse çifti sayımda
    /// görünür (RCSI'da sayım daha sonraki bir deyimdir); sonra commit ederse kayıt jetonda (ya da ilk eklemede tekil indekste) düşer ve
    /// yeniden deneme taze sayımla yazar. Sıra ters olsaydı iki okuma arasında commit eden rakibin çifti sayımda görünmez, jetonu özgün
    /// değer olur, kayıt bayat sayımla geçerdi. İzleyiciye yazar.</summary>
    private void ConfirmIbanState(BankTransaction tx, BankIbanState? state, IbanConfirmOutcome iban, DateTimeOffset now)
    {
        var shared = iban.PersonCount >= 2;
        if (state is null)
        {
            db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, IbanHash = tx.CounterpartyIbanHash!, Disputed = false, Shared = shared,
                LastTransferAt = tx.OccurredAt < now ? tx.OccurredAt : now, UpdatedAt = now,
            });
            return;
        }
        state.Disputed = false;
        if (shared) state.Shared = true;
        Advance(state, tx, now);
        db.Entry(state).Property(s => s.UpdatedAt).IsModified = true;
    }

    /// <summary>Geri almanın hâl kapısı (sınıf özeti, "Geri alma ve bağ kaldırma"), taze harekette ve işlemden önce: yalnız banka
    /// lisansı (üç hâl açık, §2.7: hâl okunmaz; banka lisansını uç seçer, Karar 16). Başka lisansın hareketi bulunamadı (404); hareket
    /// duruyorken revizyonsuz istek <see cref="BankDecisionReplyKind.InvalidRequest"/> (400; Karar 4: hareketin varlığı ancak serviste
    /// belli). Değilse null (karar yoluna girilir).</summary>
    private static Bypass<BankRevertReply>? RevertGate(Guid licenseId, BankTransaction fresh, int? revision) =>
        fresh.LicenseId != licenseId ? new Bypass<BankRevertReply>(RevertBare(BankDecisionReplyKind.NotFound))
        : revision is null ? new Bypass<BankRevertReply>(RevertBare(BankDecisionReplyKind.InvalidRequest))
        : null;

    /// <summary><see cref="RevertAsync"/>'in bir denemesi (sınıf özeti, "Geri alma ve bağ kaldırma"): yalnız izleyiciye yazar, kaydı
    /// iskelet yapar. Sıra S3a Karar 6'nınkidir (S3b Karar 4): satır (izlenen), bu isteğin <c>Reverted</c> olayı (ilk yanıt), satırsız
    /// denemede hareket işlem içinde yeniden okunur (yoksa iskeletin okumasından sonra silindi: yeniden denenebilir hata, ikinci deneme
    /// hareketsiz yolda, Karar 15), satırsız ya da <c>None</c> satırda <c>stale</c>, revizyon (<c>Awaiting</c>'de <c>stale</c>, değilse
    /// <c>already-decided</c>), geçiş: <c>Approved</c>/<c>AutoApproved</c> geri alınır, <c>ClosedByReceipt</c>'in bağı kaldırılır,
    /// öbürleri <c>stale</c>. Reddedilen deneme izleyiciye hiçbir şey yazmaz: bütün sınamalar yazımdan öncedir. Yazan deneme commit
    /// sonrası etiketin girdisini <paramref name="attempt"/>'e bırakır (her deneme önce boşaltır).</summary>
    private async Task<BankRevertReply> RevertOnceAsync(BankTransaction tx, BankRevertReason reason, int revision, Guid requestId,
        BankActor actor, string destructionActor, RevertAttempt attempt, CancellationToken ct)
    {
        attempt.FollowUp = null;
        attempt.RevertingSteps = [];
        // Sıra şart: önce satır, sonra bu isteğin olayı. Ters sırada RCSI'da yinelenen istek ilkinin commit'ini iki okuma arasında
        // görüp kendi yanıtına already-decided alırdı.
        var row = await db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == tx.Id, ct);
        if (await FirstRevertReplyAsync(tx.LicenseId, tx.Id, requestId, ct) is { } first) return first;
        // Satırsız deneme: silme yolları (saklama işi, hesap reddi, "Kaldır ve sil") karar kilidini almaz, satırı hareketle aynı kayıtta
        // siler. Hareket iskeletin okumasından sonra silindiyse işlem içinde de yoktur: deneme yeniden denenebilir hatayla çıkar,
        // iskeletin ikinci denemesi hareketsiz yoldadır (Karar 15). Hareket duruyorsa satırsız harekette karar yok: stale.
        if (row is null && !await db.BankTransactions.AnyAsync(t => t.Id == tx.Id, ct))
            throw new DbUpdateConcurrencyException(
                "Hareket iskeletin okumasından sonra silindi; geri alma hareketsiz yolda yeniden kurulur.");
        // Karar katmanına girmemiş satır (hiçbir lisansta sorular açık değil: prod'daki bütün satırlar): kimse onaylamadı, geri
        // alınacak yok.
        if (row is null || row.Decision == PaymentMatchDecision.None) return RevertBare(BankDecisionReplyKind.Stale);
        if (row.DecisionRevision != revision)
            return row.Decision == PaymentMatchDecision.Awaiting
                ? RevertBare(BankDecisionReplyKind.Stale)
                : new BankRevertReply(BankDecisionReplyKind.AlreadyDecided, row.Decision, row.DecisionRevision, PaymentStatus: null,
                    ShipmentDecisionKept: false, Shipped: false, row.DecidedVia, await LastDecisionAtAsync(tx, ct), Replayed: false);
        var now = DateTimeOffset.UtcNow;
        return row.Decision switch
        {
            PaymentMatchDecision.Approved or PaymentMatchDecision.AutoApproved =>
                await RevertApprovalAsync(tx, row, reason, requestId, actor, destructionActor, attempt, now, ct),
            PaymentMatchDecision.ClosedByReceipt =>
                await UnlinkReceiptAsync(tx, row, reason, requestId, actor, destructionActor, now, ct),
            _ => RevertBare(BankDecisionReplyKind.Stale),
        };
    }

    /// <summary>Onayın geri alınması (sınıf özeti, "Geri alma ve bağ kaldırma"; tasarım §11.2, Karar 13): banka kaynaklı ödeme satır,
    /// istek kimliği ve revizyon sınamalarından sonra, "Aynı ödeme" olaylarından önce <c>UPDLOCK</c>'la (izlenerek) okunur. Artık onaylı
    /// ve banka kaynaklı değilse satır bayat okunmuştur (eşzamanlı geri alma; RCSI'da satırın eski sürümü): iskelet temiz izleyiciyle
    /// yeniden dener. Personel penceresi ödemenin <c>ApprovedAt</c>'inden (Karar 16). Sonra yazımlar, izleyiciye: IBAN izi ve
    /// <c>Disputed</c>, satır, ardından onayın geri alınmasının ortak gövdesi (<see cref="RevertPaymentAsync"/>: "Aynı ödeme"
    /// dekontları, ödeme, tahsisler, kargo adımları, olay; banka satırında commit sonrası etiketin girdisi).</summary>
    private async Task<BankRevertReply> RevertApprovalAsync(BankTransaction tx, PaymentMatch row, BankRevertReason reason,
        Guid requestId, BankActor actor, string destructionActor, RevertAttempt attempt, DateTimeOffset now, CancellationToken ct)
    {
        // Onaylı satır hep bir ödemeye bağlıdır; bağsızsa (bozuk veri) dokunulmaz.
        if (row.PaymentId is not { } paymentId) return RevertBare(BankDecisionReplyKind.Stale);
        // Kilitli okuma uçuştaki "Aynı ödeme"nin (aynı satırı aynı kilitle okur, Karar 11 d) commit'ini bekler; sonraki olay okuması
        // (ayrı deyim) onun olayını görür. Kilitsiz okusaydı RCSI'da uçuştaki "Aynı"nın olayını görmez, dekont dayanaksız Rejected
        // kalırdı. Kilit commit'e dek tutulur: sonra gelen "Aynı" bunu bekler, ödemeyi onaylı görmez.
        var payment = await LockedBankPaymentAsync(tx.LicenseId, paymentId, track: true, ct);
        if (payment is not
            {
                Status: PaymentStatus.Approved,
                ApprovalSource: PaymentApprovalSource.BankHuman or PaymentApprovalSource.BankAuto,
            })
            throw new DbUpdateConcurrencyException(
                "Banka kaynaklı ödeme satır okunduktan sonra değişti; geri alma taze satırla yeniden kurulur.");
        if (StaffWindowClosed(actor, payment.ApprovedAt, now)) return RevertBare(BankDecisionReplyKind.RevertWindow);

        // IBAN (§11.2, Karar 13): öğretilen çift silinir, tazelenen geri çekilir (satırın müşterisi ve işareti boşalmadan önce),
        // silinen bağdan türeyen öbür öneriler ilkelin içinde boşalır (B3, C1); özet varsa koşulsuz Disputed, Shared kalır.
        await RewindDecisionIbanAsync(tx, row, RevertDestructionReason, destructionActor, now, ct);
        if (tx.CounterpartyIbanHash is { } hash) await DisputeIbanAsync(tx, hash, now, ct);
        ClearDecision(row, actor.Surface);
        return await RevertPaymentAsync(tx.LicenseId, tx.Id, payment, row, reason, requestId, actor, attempt, now, ct);
    }

    /// <summary>Hareketi silinmiş onayın geri alınmasının bir denemesi (sınıf özeti, "Hareketi silinmiş onay"; tasarım §11.2, §6
    /// <c>revert</c>, §13; S3b planı Görev 13, Karar 15): iskelet hareketi bulamayınca aynı işlem, rota lisansının paylaşımlı kilidi ve
    /// yeniden deneme kuralıyla koşar; yalnız izleyiciye yazar. Sıra: (1) banka kaynaklı onaylı ödeme <c>UPDLOCK</c>'la, izlenerek
    /// (<see cref="LockedApprovedBankPaymentAsync"/>; jeton <c>Payment.Status</c>); (2) bu isteğin <c>Reverted</c> olayı varsa ilk
    /// yanıt (S3a Karar 6'nın sırası: önce ödeme, sonra olay; RCSI'da yinelenen istek ilkinin commit'ini kilitte bekleyip görür);
    /// (3) ödeme yoksa hareketin son <c>Reverted</c> olayı varsa <c>already-decided</c> (yüzeyi ve anı olaydan; karar satırı yok,
    /// karar ve revizyon boş); (4) yoksa bulunamadı. Prod'da banka kaynaklı ödeme ve <c>Reverted</c> olayı yoktur: her çağrı (4)'te
    /// yazımsız döner. Sonra personel penceresi (ödemenin <c>ApprovedAt</c>'i, Karar 16), IBAN
    /// (<see cref="DisputeMissingTransactionIbanAsync"/>) ve onayın geri alınmasının ortak gövdesi (<see cref="RevertPaymentAsync"/>;
    /// karar satırı ve revizyon yok). Revizyon okunmaz: silinen satırla gitti.</summary>
    private async Task<BankRevertReply> RevertMissingOnceAsync(Guid licenseId, Guid txId, BankRevertReason reason, Guid requestId,
        BankActor actor, string destructionActor, RevertAttempt attempt, CancellationToken ct)
    {
        attempt.FollowUp = null;
        attempt.RevertingSteps = [];
        var payment = await LockedApprovedBankPaymentAsync(licenseId, txId, ct);
        if (await FirstRevertReplyAsync(licenseId, txId, requestId, ct) is { } first) return first;
        if (payment is null)
        {
            // Kaybeden: eşzamanlı ya da önceki geri alma commit etti. "Evet" dekontunun hareket bağı geri almada boşaldığı için ödeme
            // aramasıyla bulunmaz; ayrım hareketin olayından.
            var last = await db.BankDecisionEvents.AsNoTracking()
                .Where(e => e.LicenseId == licenseId && e.TxId == txId && e.Action == BankDecisionActions.Reverted)
                .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                .Select(e => new { e.Surface, e.CreatedAt })
                .FirstOrDefaultAsync(ct);
            return last is null
                ? RevertBare(BankDecisionReplyKind.NotFound)
                : new BankRevertReply(BankDecisionReplyKind.AlreadyDecided, Decision: null, DecisionRevision: null,
                    PaymentStatus: null, ShipmentDecisionKept: false, Shipped: false, last.Surface, last.CreatedAt, Replayed: false);
        }
        var now = DateTimeOffset.UtcNow;
        if (StaffWindowClosed(actor, payment.ApprovedAt, now)) return RevertBare(BankDecisionReplyKind.RevertWindow);
        await DisputeMissingTransactionIbanAsync(licenseId, txId, destructionActor, now, ct);
        return await RevertPaymentAsync(licenseId, txId, payment, row: null, reason, requestId, actor, attempt, now, ct);
    }

    /// <summary>Hareketi silinmiş onayın ödemesi (Karar 15, (1)): lisansta <c>BankTransactionId</c>'si rota Id'si olan banka kaynaklı
    /// (<c>BankHuman</c>, <c>BankAuto</c>) onaylı ödeme; en çok bir (yeniden onay ancak geri almadan sonra). Aday Id'si
    /// <c>(LicenseId, BankTransactionId)</c> indeksinden düz okumayla bulunur, satır birincil anahtarla <c>UPDLOCK</c>'la ve izlenerek
    /// okunur (<see cref="LockedBankPaymentAsync"/>, Görev 12'nin yardımcısı; kilit indeks taramasına yayılmaz) ve koşullar kilitli
    /// okumada yeniden sınanır: uçuştaki geri alma ya da "Aynı ödeme" commit edene dek beklenir, artık onaylı değilse yoktur (sonraki
    /// olay okumaları onun commit'ini görür). Silinen hareketin yeni onayı doğamaz (onay hareketi okur). Açık işlemde çağrılır. Yoksa
    /// null.</summary>
    private async Task<Payment?> LockedApprovedBankPaymentAsync(Guid licenseId, Guid txId, CancellationToken ct)
    {
        var candidate = await db.Payments.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.BankTransactionId == txId && p.Status == PaymentStatus.Approved
                        && (p.ApprovalSource == PaymentApprovalSource.BankHuman
                            || p.ApprovalSource == PaymentApprovalSource.BankAuto))
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync(ct);
        if (candidate is not { } paymentId) return null;
        return await LockedBankPaymentAsync(licenseId, paymentId, track: true, ct) is
            {
                Status: PaymentStatus.Approved,
                ApprovalSource: PaymentApprovalSource.BankHuman or PaymentApprovalSource.BankAuto,
            } payment
            && payment.BankTransactionId == txId
            ? payment
            : null;
    }

    /// <summary>Hareketi silinmiş onayın IBAN izi (Karar 15; tasarım §11.2, §2.5, §2.6). Kararın satırı ve işareti hareketle silindi:
    /// iz geri sarılamaz. Bu havalenin öğrettiği çift (<c>SourceBankTransactionId</c> rota Id'si) duruyorsa imha kaydıyla silinir
    /// (hedef <c>CustomerIbanMemories</c>, tetik <c>retention</c>, ölçüt <see cref="MissingTransactionRevertReason"/>, yapan
    /// <paramref name="destructionActor"/>: öğreten havale saklama süresiyle silindi) ve özeti <c>Disputed</c> olur. Yoksa hareketin son
    /// <c>Confirmed</c> olayının <c>memoryId</c>'sindeki çift duruyorsa yalnız onun özeti <c>Disputed</c> olur; çift geri sarılmaz ve
    /// silinmez ("Evet"in tazeleyip <c>BankConfirm</c>'e yükselttiği çift 180. günde silinmez, <c>Disputed</c>'sız kalsaydı aynı
    /// müşteriye otomatik onay doğabilirdi; §11.2 her geri almada <c>Disputed</c> ister). <c>memoryId</c> kalıcı işaretçi değildir
    /// (birleştirmenin tekilleştirmesi satırı silebilir): ikisi de yoksa özet bilinmez, <c>Disputed</c> yazılmaz. Özet olaya yazılmaz.
    /// IBAN durumunun son havalesi çiftin son doğrulamasından (o özetten gelmiş bir havalenin işlem anı) ve yalnız ileri. Sonunda,
    /// her yolda, silinen çiftten türeyen öbür öneriler aynı kayıtta boşalır (<see cref="ClearRewoundIbanProposalsAsync"/>; son inceleme
    /// bulguları B3 ve C1: kural IBAN izini saran ilkelin içinde, çağıran atlayamaz; hareketin satırı silinmiştir). Çift silinmediyse
    /// (yalnız <c>memoryId</c>'nin özeti <c>Disputed</c> olduysa ya da özet bilinmiyorsa) silinen bağ yoktur, kural koşmaz. İzleyiciye
    /// yazar.</summary>
    private async Task DisputeMissingTransactionIbanAsync(Guid licenseId, Guid txId, string destructionActor, DateTimeOffset now,
        CancellationToken ct)
    {
        var taught = await db.CustomerIbanMemories
            .Where(m => m.LicenseId == licenseId && m.SourceBankTransactionId == txId)
            .ToListAsync(ct);
        if (taught.Count > 0)
        {
            db.CustomerIbanMemories.RemoveRange(taught);
            DataDestruction.Record(db, licenseId, "CustomerIbanMemories", DataDestruction.Actions.Deleted, taught.Count,
                MissingTransactionRevertReason, DataDestruction.Triggers.Retention, destructionActor);
            foreach (var pair in taught.DistinctBy(m => m.IbanHash, StringComparer.Ordinal))
                await DisputeIbanAsync(licenseId, pair.IbanHash, pair.LastConfirmedAt ?? pair.CreatedAt, now, ct);
        }
        else
        {
            var details = await db.BankDecisionEvents.AsNoTracking()
                .Where(e => e.LicenseId == licenseId && e.TxId == txId && e.Action == BankDecisionActions.Confirmed)
                .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                .Select(e => e.DetailsJson)
                .FirstOrDefaultAsync(ct);
            if (details is not null
                && JsonSerializer.Deserialize<ConfirmedMemory>(details, DetailsJsonOptions)?.MemoryId is { } memoryId)
            {
                var marked = await db.CustomerIbanMemories.AsNoTracking()
                    .Where(m => m.LicenseId == licenseId && m.Id == memoryId)
                    .Select(m => new { m.IbanHash, ConfirmedAt = m.LastConfirmedAt ?? m.CreatedAt })
                    .FirstOrDefaultAsync(ct);
                if (marked is not null) await DisputeIbanAsync(licenseId, marked.IbanHash, marked.ConfirmedAt, now, ct);
            }
        }
        // Silinen çiftten türeyen öbür öneriler aynı kayıtta boşalır (B3, C1): kural ilkelin içinde, hiçbir çağıran onu atlayamaz.
        await ClearRewoundIbanProposalsAsync(licenseId, txId, now, ct);
    }

    /// <summary>Onayın geri alınmasının iki yolda ortak gövdesi (sınıf özeti, "Geri alma ve bağ kaldırma" ve "Hareketi silinmiş onay";
    /// Karar 13, 15): banka kaynaklı ödeme kilitli ve izlenerek okunmuş, IBAN izi ve (hareket duruyorsa) karar satırı yazılmış olarak
    /// gelir. IBAN izinin sildiği bağdan türeyen öbür öneriler de boşalmış gelir: boşaltma izi saran ilkelin içindedir
    /// (<see cref="RewindDecisionIbanAsync"/> ya da <see cref="DisputeMissingTransactionIbanAsync"/>, ikisinin sonunda
    /// <see cref="ClearRewoundIbanProposalsAsync"/>; son inceleme bulguları B3 ve C1), burada yinelenmez. "Aynı ödeme" dekontları açılır
    /// (<see cref="ReopenSameAsBankReceiptsAsync"/>; ödemenin kilitli okumasından SONRA); banka
    /// satırı <c>Rejected</c> (tek sabit metin, ret eden kiracı, <c>WrongCustomer</c>'da shopper boşalır; onayın alanları, hareket bağı
    /// ve <c>ReferansNo</c> kalır), "Evet" dekontu <c>Pending</c> (hareketten ayrılır, onay alanları boşalır); açık kargo adımları
    /// izlenerek okunur; geri alınmamış tahsisler <c>ReversedAt</c> ve kapsam jetonları (<see cref="PaymentAllocationWriter.ReverseAsync"/>),
    /// <c>Shortage</c> yeniden sorması (<see cref="ShortageTracker.ReaskOnReversalAsync"/>; açık adımlar geri alınacak adımlar olarak
    /// verilir: bağları devir bekler, S3d kontrolcü kararı 11); yanıtın kargo alanları açık kargo
    /// adımlarının önceki hâlinden (<see cref="PaymentShipmentSteps.RevertEffectsAsync"/>, S3d planı Karar 13, 17), sonra adımlar
    /// <c>Reverting</c> (<see cref="PaymentShipmentSteps.Revert"/>; bağın çözülmesi ya da devri ve kararın geri çevrilmesi koşucuda);
    /// olay <see cref="BankDecisionActions.Reverted"/> (<c>TxId</c> rota Id'si: hareket silinse de dolu, FK yok; müşterisi ödemenin
    /// müşterisi; <c>DetailsJson</c>'da karar ve revizyon satırınki, satır yoksa boş; kargo alanları yanıtınki); banka satırında commit
    /// sonrası etiketin ve her yolda koşucu tetiğinin girdisi (<c>Reverting</c> yapılan adımlar). İki yolun tek gövdesidir. Yalnız
    /// izleyiciye yazar.</summary>
    /// <param name="row">Hareket duruyorsa geri alınmış karar satırı (<c>Unmatched</c>, yeni revizyon, <c>DecidedVia</c> geri alanın
    /// yüzeyi); hareket silinmişse boş: yanıtın kararı ve revizyonu boş, <c>DecidedVia</c> geri alanın yüzeyi.</param>
    private async Task<BankRevertReply> RevertPaymentAsync(Guid licenseId, Guid txId, Payment payment, PaymentMatch? row,
        BankRevertReason reason, Guid requestId, BankActor actor, RevertAttempt attempt, DateTimeOffset now, CancellationToken ct)
    {
        // IBAN izi ve onun sildiği bağdan türeyen öbür önerilerin boşalması iki yolda da ilkelin içinde yapıldı
        // (RewindDecisionIbanAsync ya da DisputeMissingTransactionIbanAsync; B3, C1): burada yinelenmez.
        var reopened = await ReopenSameAsBankReceiptsAsync(licenseId, payment.Id, now, ct);
        var shopperBefore = payment.ShopperId;
        var bankRow = payment.Source == PaymentSource.Bank;
        if (bankRow)
        {
            // Banka satırı reddedilir, tek sabit metinle (gerekçe olayda); onayın alanları, hareket bağı ve ReferansNo kalır (n sayımı).
            // Yanlış müşteride satır shopper'dan kaybolur (§10), müşteri bağı kalır.
            payment.Status = PaymentStatus.Rejected;
            payment.RejectedAt = now;
            payment.RejectedByCustomerId = await db.Licenses.AsNoTracking()
                .Where(l => l.Id == licenseId).Select(l => (Guid?)l.CustomerId).FirstOrDefaultAsync(ct);
            payment.RejectReason = BankPaymentTexts.RevertRejectReason;
            if (reason == BankRevertReason.WrongCustomer) payment.ShopperId = null;
        }
        else
        {
            // "Evet" dekontu reddedilmez, incelemeye döner: hareketten ayrılır, onay alanları boşalır; müşterisi ve shopper'ı kalır.
            payment.Status = PaymentStatus.Pending;
            payment.BankTransactionId = null;
            payment.ApprovedAt = null;
            payment.ApprovedByCustomerId = null;
            payment.ApprovedByOperatorId = null;
            payment.ApprovalSource = null;
        }
        payment.UpdatedAt = now;

        var reversed = await db.PaymentExpectationAllocations
            .Where(a => a.LicenseId == licenseId && a.PaymentId == payment.Id && a.ReversedAt == null)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .ToListAsync(ct);
        // Ödemenin açık adımları yeniden sormadan ÖNCE okunur (S3d kontrolcü kararı 11): bu kayıtta Reverting olacaklar, izleyici
        // onların bağını devir bekleyen bağ sayar (yeniden sormanın B okuması: satırları canlı değil). Yalnız okuma öne alındı:
        // yanıtın kargo alanları (RevertEffectsAsync) ve Revert'in sırası aynı, ikisi de yeniden sormadan sonra.
        var steps = await db.PaymentShipmentSteps
            .Where(s => s.LicenseId == licenseId && s.PaymentId == payment.Id
                        && s.State != PaymentShipmentStepState.Reverting && s.State != PaymentShipmentStepState.Closed)
            .OrderBy(s => s.CustomerKey)
            .ToListAsync(ct);
        if (reversed.Count > 0)
        {
            await allocations.ReverseAsync(reversed, now, ct);
            // Shortage kalanı izler (S3d Karar 19): kalanı 0'ın üstüne büyüyen birimi seçmiş başka ödemenin canlı adımı Shortage ile
            // yeniden sorulur; geri alınan tahsisler kaydedilmedi, okuyucu "önce"yi görür. Bu ödemenin adımları aşağıda Reverting olur;
            // izleyici onları bugünden geri alınmış sayar (kontrolcü kararı 11).
            await shortages.ReaskOnReversalAsync(licenseId, reversed, payment.Id, steps.Select(s => s.Id).ToList(), now, ct);
        }
        // Yanıtın kargo alanları Revert'ten ÖNCE (adımların önceki hâli), ship kilidi alınmadan, izlemesiz okumayla: geri alma
        // anındaki tahmin (S3d Karar 13, 17). Bağın çözülmesi ya da devri ve kararın geri çevrilmesi commit'ten sonra koşucuda.
        var shipping = await PaymentShipmentSteps.RevertEffectsAsync(db, steps, log, ct);
        PaymentShipmentSteps.Revert(steps, now);

        var details = new RevertDetails(row?.Decision.ToString().ToLowerInvariant(), row?.DecisionRevision,
            StatusName(payment.Status), RevertKinds.Revert,
            reversed.Select(a => new RevertDetails.Allocation(a.Id, a.ExpectationId, a.Amount)).ToList(),
            steps.Select(s => s.Id).ToList(), reopened, shipping.ShipmentDecisionKept, shipping.Shipped,
            shipping.RecipientPaysFlagSet);
        db.BankDecisionEvents.Add(HumanEvent(BankDecisionActions.Reverted, licenseId, txId, actor, requestId, now, details,
            new HumanChange(payment.WpfCustomerId, ReasonCode: reason.ToString(), PaymentId: payment.Id)));
        attempt.FollowUp = bankRow ? new RevertFollowUp(payment.LicenseId, payment.Id, shopperBefore, payment.WpfCustomerId) : null;
        attempt.RevertingSteps = steps.Select(s => s.Id).ToList();
        return new BankRevertReply(BankDecisionReplyKind.Ok, row?.Decision, row?.DecisionRevision, payment.Status,
            shipping.ShipmentDecisionKept, shipping.Shipped, row?.DecidedVia ?? actor.Surface, now, Replayed: false,
            shipping.RecipientPaysFlagSet);
    }

    /// <summary>Dekont bağının kaldırılması (sınıf özeti, "Geri alma ve bağ kaldırma"; tasarım §11.3, Karar 14): personel penceresi
    /// satırın <c>DecidedAt</c>'inden (Karar 16). Kaldırmanın kuralı (<c>PaymentMatchReconciler.UnmatchOnceAsync</c>): bu havalenin
    /// öğrettiği çift silinir, tazelenen geri çekilir; dekont açık gap'e döner
    /// (<see cref="PaymentMatchReconciler.ReturnPaymentsToGapsAsync"/>), onayına ve tahsisine dokunulmaz. IBAN durumu yazılmaz
    /// (<c>Disputed</c> yok: dekont bağının kaldırılması bir kişi önerisinin reddi değil; <c>ClosedByReceipt</c> yazan hiçbir yol ona
    /// dokunmaz, Karar 10). Satır <c>Unmatched</c>, olay <c>Reverted</c> türü <c>unlink</c> (<see cref="RefusalEvents"/> onu tanır:
    /// satır kendiliğinden yeniden sorulmaz). Silinen bağdan türeyen öbür öneriler aynı kayıtta, izi saran ilkelin içinde boşalır
    /// (<see cref="RewindDecisionIbanAsync"/>, sonunda <see cref="ClearRewoundIbanProposalsAsync"/>; son inceleme bulguları B3 ve C1).
    /// Commit sonrası etki yok. Yalnız izleyiciye yazar.</summary>
    private async Task<BankRevertReply> UnlinkReceiptAsync(BankTransaction tx, PaymentMatch row, BankRevertReason reason,
        Guid requestId, BankActor actor, string destructionActor, DateTimeOffset now, CancellationToken ct)
    {
        if (StaffWindowClosed(actor, row.DecidedAt, now)) return RevertBare(BankDecisionReplyKind.RevertWindow);
        var receiptId = row.PaymentId;
        var receipt = receiptId is { } id
            ? await db.Payments.AsNoTracking()
                .Where(p => p.Id == id && p.LicenseId == tx.LicenseId)
                .Select(p => new { p.Status, p.WpfCustomerId })
                .FirstOrDefaultAsync(ct)
            : null;
        // Kaldırmanın kuralı; silinen bağdan türeyen öbür öneriler ilkelin içinde boşalır (B3, C1).
        await RewindDecisionIbanAsync(tx, row, UnlinkDestructionReason, destructionActor, now, ct);
        if (receiptId is { } linked) await reconciler.ReturnPaymentsToGapsAsync(tx.LicenseId, [linked], ct);
        ClearDecision(row, actor.Surface);

        // Dekontun hâli değişmez (onaylıdır; bağın dekontu bulunamazsa da onaylı sayılır: bağ yalnız onaylı dekonta kurulur).
        var status = receipt?.Status ?? PaymentStatus.Approved;
        var details = new RevertDetails(row.Decision.ToString().ToLowerInvariant(), row.DecisionRevision, StatusName(status),
            RevertKinds.Unlink, [], [], [], ShipmentDecisionKept: false, Shipped: false, RecipientPaysFlagSet: false);
        db.BankDecisionEvents.Add(HumanEvent(BankDecisionActions.Reverted, tx, actor, requestId, now, row,
            new HumanChange(receipt?.WpfCustomerId, ReasonCode: reason.ToString(), PaymentId: receiptId, Details: details)));
        return new BankRevertReply(BankDecisionReplyKind.Ok, row.Decision, row.DecisionRevision, status, ShipmentDecisionKept: false,
            Shipped: false, row.DecidedVia, now, Replayed: false);
    }

    /// <summary>"Aynı ödeme" dekontlarının açılması (tasarım §11.2, §4.4; Karar 13): <c>RelatedPaymentId</c>'si bu banka ödemesi olan
    /// <see cref="BankDecisionActions.SameAsBankPayment"/> olaylarının dekontları, hâlâ o kapanışla reddedilmişse (<c>Rejected</c>, sabit
    /// gerekçe, ret anı olayın anı) <c>Pending</c>'e döner, ret alanları boşalır; push gitmez. Olayı olmayan ret (insanınki, metni aynı
    /// olsa da) ve başka kapanışla reddedilmiş dekont kalır. Banka ödemesinin kilitli okumasından SONRA çağrılır (sınıf özeti). Dekontlar
    /// izlenerek okunur (<c>Status</c> jetonu); açılanların Id'leri döner. İzleyiciye yazar.</summary>
    private async Task<IReadOnlyList<Guid>> ReopenSameAsBankReceiptsAsync(Guid licenseId, Guid bankPaymentId, DateTimeOffset now,
        CancellationToken ct)
    {
        var closures = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.Action == BankDecisionActions.SameAsBankPayment
                        && e.RelatedPaymentId == bankPaymentId && e.PaymentId != null)
            .Select(e => new { Receipt = e.PaymentId!.Value, e.CreatedAt })
            .ToListAsync(ct);
        if (closures.Count == 0) return [];
        var ids = closures.Select(c => c.Receipt).Distinct().ToList();
        var receipts = await db.Payments.Where(p => p.LicenseId == licenseId && ids.Contains(p.Id)).ToListAsync(ct);
        var reopened = new List<Guid>();
        foreach (var receipt in receipts.OrderBy(r => r.Id))
        {
            if (receipt is not
                {
                    Status: PaymentStatus.Rejected,
                    RejectReason: BankPaymentTexts.SameAsBankRejectReason,
                    RejectedAt: { } rejectedAt,
                }
                || !closures.Any(c => c.Receipt == receipt.Id && c.CreatedAt == rejectedAt))
                continue;
            receipt.Status = PaymentStatus.Pending;
            receipt.RejectedAt = null;
            receipt.RejectedByCustomerId = null;
            receipt.RejectReason = null;
            receipt.UpdatedAt = now;
            reopened.Add(receipt.Id);
        }
        return reopened;
    }

    /// <summary>Geri alınan kararın satırı (Karar 13, 14; decline kuralı ve kaldırmanın kuralı): öneri alanları ve sorma nedenleri
    /// boşalır, <c>NoProposal</c>; ödeme, gerçek müşteri, karar anı ve IBAN işareti boşalır (<c>PaymentId</c> boşalmasaydı filtreli
    /// tekil yeniden onayı engellerdi); <c>Unmatched</c>, revizyon +1, <c>DecidedVia</c> geri alanın yüzeyi. Eşleştiricinin sürümü
    /// kalır. IBAN izi bundan ÖNCE sarılır (<see cref="RewindDecisionIbanAsync"/> satırın müşterisini ve işaretini okur).</summary>
    private static void ClearDecision(PaymentMatch row, BankDecisionSurface surface)
    {
        ClearProposal(row);
        row.Status = PaymentMatchStatus.NoProposal;
        row.AskReasons = null;
        row.PaymentId = null;
        row.ActualWpfCustomerId = null;
        row.DecidedAt = null;
        row.IbanConfirmedAt = null;
        row.Decision = PaymentMatchDecision.Unmatched;
        row.DecisionRevision++;
        row.DecidedVia = surface;
    }

    /// <summary>Personel penceresi (Karar 16; tasarım §7): personel onayın anından <see cref="BankTransferReader.StaffApprovedWindow"/>
    /// (48 saat) eskiyse geri alamaz; anı bilinmeyen onayı da (temkinli). Sahip ve öbür aktörlerin sunucu penceresi yok. Kural
    /// Onaylananlar'ın personel penceresiyle tektir (<see cref="BankTransferReader.InApprovedWindow"/>; S3b Görev 15): listede ve
    /// sayacın <c>revertable</c>'ında görünen onayı personel geri alabilir, görünmeyeni alamaz.</summary>
    private static bool StaffWindowClosed(BankActor actor, DateTimeOffset? approvedAt, DateTimeOffset now) =>
        actor.Kind == BankDecisionActorKind.Staff && !BankTransferReader.InApprovedWindow(approvedAt, staff: true, now);

    /// <summary>Aynı isteğin geri almasının ilk yanıtı (S3a Karar 6, 19; S3b Görev 12-13): bu hareketin (silinmiş olabilir: olayın
    /// <c>TxId</c>'si FK'sız) bu istek kimliğiyle yazılmış ilk <c>Reverted</c> olayının <c>DetailsJson</c>'ından karar, revizyon
    /// (hareketi silinmiş onayda boş), ödeme hâli ve kargo alanları, yüzeyi ve anı olayın (<see cref="BankRevertReply.Replayed"/>);
    /// yoksa null.</summary>
    private async Task<BankRevertReply?> FirstRevertReplyAsync(Guid licenseId, Guid txId, Guid requestId, CancellationToken ct)
    {
        var events = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.RequestId == requestId && e.TxId == txId
                        && e.Action == BankDecisionActions.Reverted)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .Select(e => new { e.DetailsJson, e.Surface, e.CreatedAt })
            .ToListAsync(ct);
        foreach (var e in events)
        {
            var details = e.DetailsJson is null ? null : JsonSerializer.Deserialize<RevertDetails>(e.DetailsJson, DetailsJsonOptions);
            if (details is null || !Enum.TryParse<PaymentStatus>(details.PaymentStatus, ignoreCase: true, out var status)) continue;
            PaymentMatchDecision? decision = details.Decision is { } name
                                            && Enum.TryParse<PaymentMatchDecision>(name, ignoreCase: true, out var parsed)
                ? parsed
                : null;
            return new BankRevertReply(BankDecisionReplyKind.Ok, decision, details.DecisionRevision, status,
                details.ShipmentDecisionKept, details.Shipped, e.Surface, e.CreatedAt, Replayed: true, details.RecipientPaysFlagSet);
        }
        return null;
    }

    /// <summary>Geri almanın commit sonrası etkisi (tasarım §11.2, Karar 13): banka satırında <c>PaymentRejected</c> etiketi onaylanan
    /// müşteriye, shopper'ın geri almadan ÖNCEKİ telefonuyla (<c>WrongCustomer</c> <c>ShopperId</c>'yi boşalttı; etiket yine de
    /// onaylanan kişiye gider), shopper'sız satırda ödemenin müşterisinin telefonuyla
    /// (<see cref="PaymentDecisionEffects.LabelAsync"/>). Push yok ("Reddedildi" push'u yanlış kişiye gidebilirdi; §10). Karar commit
    /// edilmiştir; etiket onu geri almaz.</summary>
    private Task AfterRevertAsync(RevertFollowUp followUp, CancellationToken ct) =>
        // Etiket yalnız ödemenin lisansını ve shopper'ını okur: geri almadan önceki shopper'la ayrık bir örnek verilir (izlenen
        // ödemenin shopper'ı WrongCustomer'da boşaldı).
        effects.LabelAsync(new Payment { Id = followUp.PaymentId, LicenseId = followUp.LicenseId, ShopperId = followUp.ShopperBefore },
            followUp.Customer, WaLabelEvent.PaymentRejected, ct);

    /// <summary>Ödeme hâlinin teldeki ve olaydaki adı (küçük harf).</summary>
    private static string StatusName(PaymentStatus status) => status.ToString().ToLowerInvariant();

    /// <summary>Yalnız türüyle geri alma yanıtı (kararın ve ödemenin alanları boş).</summary>
    private static BankRevertReply RevertBare(BankDecisionReplyKind kind) =>
        new(kind, null, null, null, ShipmentDecisionKept: false, Shipped: false, null, null, Replayed: false);

    /// <summary>Yalnız türüyle tahsis geri alması yanıtı (tahsis ve an boş).</summary>
    private static AllocationReverseReply AllocationReverseBare(AllocationReverseKind kind) => new(kind, null, null);

    /// <summary>Aynı isteğin tahsis geri almasının ilk yanıtı (sınıf özeti, "Tek tahsisin geri alınması"; Karar 17: idempotens
    /// <c>(LicenseId, RequestId)</c> + olayın <c>allocationId</c>'si): bu lisansta bu istek kimliğiyle yazılmış, <c>DetailsJson</c>'ı bu
    /// tahsisi taşıyan ilk <see cref="BankDecisionActions.AllocationReversed"/> olayının anı (geri almanın anı); yoksa null. Aynı istek
    /// kimliği başka bir tahsiste ilk yanıt değildir.</summary>
    private async Task<AllocationReverseReply?> FirstAllocationReplyAsync(Guid licenseId, Guid allocationId, Guid requestId,
        CancellationToken ct)
    {
        var events = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.RequestId == requestId && e.Action == BankDecisionActions.AllocationReversed)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .Select(e => new { e.DetailsJson, e.CreatedAt })
            .ToListAsync(ct);
        foreach (var e in events)
            if (e.DetailsJson is not null
                && JsonSerializer.Deserialize<AllocationReversedDetails>(e.DetailsJson, DetailsJsonOptions)?.AllocationId
                == allocationId)
                return new AllocationReverseReply(AllocationReverseKind.Ok, allocationId, e.CreatedAt);
        return null;
    }

    /// <summary>Ödeme bankadan onaylanmış mı (S3b planı Karar 11 a: onaylı ∧ <c>BankHuman</c>/<c>BankAuto</c>; "Evet" dekontu dahil,
    /// <c>ClosedByReceipt</c> dekontu ve kaynağı boş S3b öncesi dekont değil): okuyucunun salt okunur tahsis satırının kuralı
    /// (<see cref="PersonExpectations.Closed"/>). Ödemesiz tahsiste (S5 türleri) yanlış. Düz okuma, yazmaz.</summary>
    private async Task<bool> BankSourcedAsync(Guid licenseId, Guid? paymentId, CancellationToken ct) =>
        paymentId is { } id
        && await db.Payments.AsNoTracking().AnyAsync(p => p.Id == id && p.LicenseId == licenseId
                                                          && p.Status == PaymentStatus.Approved
                                                          && (p.ApprovalSource == PaymentApprovalSource.BankHuman
                                                              || p.ApprovalSource == PaymentApprovalSource.BankAuto), ct);

    /// <summary>Tahsis geri almasının çakışma logu (sınıf özeti, "Tek tahsisin geri alınması"): yalnız tahsis Id'si, hata türü ve SQL
    /// numarası (S3b planı Karar 4). Mesaj DEĞİL: istisna iletisi değer taşıyabilir (§12).</summary>
    private void LogAllocationConflict(Guid allocationId, Exception ex, bool final)
    {
        if (final)
            log.LogWarning("Tahsis geri alması: tahsis {AllocationId} iki denemede de eşzamanlı bir yazıyla çakıştı ({ErrorType}, SQL "
                + "{SqlNumber}); hiçbir şey yazılmadı, 409 stale", allocationId, ex.GetType().Name, SqlNumberOf(ex));
        else
            log.LogInformation("Tahsis geri alması: tahsis {AllocationId} kaydı eşzamanlı bir yazıyla çakıştı ({ErrorType}, SQL "
                + "{SqlNumber}); taze okumayla bir kez yeniden deneniyor", allocationId, ex.GetType().Name, SqlNumberOf(ex));
    }

    /// <summary>Bir kararın IBAN izini kaldırma kuralıyla sarar (<c>PaymentMatchReconciler</c>'ın kaldırma kuralı; S3b planı Karar 2,
    /// 13 ve 14). Dört yol kullanır: "Evet"in ve "Bu dekontun havalesi"nin elle kararı ezmesi (<see cref="ConfirmAsync"/>), hareketi duran
    /// onayın geri alınması ve dekont bağının kaldırılması (<see cref="RevertAsync"/>). Bu havalenin öğrettiği çift
    /// (<c>SourceBankTransactionId</c>) imhasız silinir (tasarım §3: iptal bayrağı değil, silme); kararın işaretinin tazelediği, başka
    /// havalenin öğrettiği çiftin süresi kalan doğrulamalara geri çekilir, kalan yoksa imha kaydıyla silinir
    /// (<see cref="PaymentMatchReconciler.RewindIbanConfirmationsAsync"/>; tetik <c>retention</c>, yapan <paramref name="destructionActor"/>);
    /// kararın işareti (<c>IbanConfirmedAt</c>) boşalır. K-6 satır düzeyindedir (Karar 1): çift, kararın satırının
    /// (<c>ActualWpfCustomerId</c>) çiftidir. Sarma bir bağı sildiyse o bağdan türeyen öbür öneriler burada, aynı kayıtta boşalır
    /// (<see cref="ClearRewoundIbanProposalsAsync"/>; son inceleme bulguları B3 ve C1; hareketin satırı seçilmez): kural IBAN izini saran
    /// ilkelin içindedir, onu çağıran hiçbir yol atlayamaz. Ezme kollarında boşaltma yeni çift öğretilmeden önce koşar ("Evet"te
    /// <see cref="PaymentMatchReconciler.ConfirmIbanAsync"/>, "Bu dekontun havalesi"nde <see cref="LearnReceiptIbanAsync"/>); sıra
    /// kalan bağ kümesini değiştirmez: küme veritabanından okunur, kaydedilmemiş yeni çifti saymaz. Satırın
    /// müşterisi ve işareti değiştirilmeden önce çağrılır. <c>Disputed</c> yazmaz (çağıranın kararı). Silinen çift izleyicide
    /// <c>Deleted</c>'dır: aynı denemenin kişi sayımı onu saymaz (<see cref="IbanBondPersons"/>). İzleyiciye yazar, kaydetmez.</summary>
    /// <param name="reason">İmha kaydının ölçütündeki gerekçe.</param>
    /// <param name="now">Kararın anı: boşalan önerilerin güncelleme anı.</param>
    private async Task RewindDecisionIbanAsync(BankTransaction tx, PaymentMatch row, string reason, string destructionActor,
        DateTimeOffset now, CancellationToken ct)
    {
        var learned = await db.CustomerIbanMemories
            .Where(m => m.LicenseId == tx.LicenseId && m.SourceBankTransactionId == tx.Id)
            .ToListAsync(ct);
        db.CustomerIbanMemories.RemoveRange(learned);
        var removedId = tx.Id;
        await reconciler.RewindIbanConfirmationsAsync([(row, tx)], t => t.Id == removedId, reason,
            DataDestruction.Triggers.Retention, destructionActor, ct);
        row.IbanConfirmedAt = null;
        // Silinen bağdan türeyen öbür öneriler aynı kayıtta boşalır (B3, C1): kural ilkelin içinde, hiçbir çağıran onu atlayamaz.
        await ClearRewoundIbanProposalsAsync(tx.LicenseId, tx.Id, now, ct);
    }

    /// <summary>IBAN izini saran ilkelin sildiği bağdan türeyen öbür önerilerin boşalması (son inceleme bulguları B3 ve C1; kontrolcü
    /// kararı: tasarım §3'ün "<c>Awaiting</c> satırın önerisini değiştirmez" kuralına dördüncü istisna: geri alma, bağ kaldırma ve
    /// "Evet"in ya da "Bu dekontun havalesi"nin elle kararı ezmesi; metni <c>docs(bank)</c> işinde). Yalnız iki ilkel, sonlarında çağırır:
    /// <see cref="RewindDecisionIbanAsync"/> (ezme kolları, hareketi duran onayın geri alınması, bağ kaldırma) ve hareketi silinmiş
    /// onayda <see cref="DisputeMissingTransactionIbanAsync"/>. Kural böylece IBAN izini saran her yolda koşar; çağıran onu ne atlayabilir
    /// ne iki kez çağırır. İlkel bir bağı sildiyse (izleyicide silinmek üzere işaretli; sarılan kararın bağı hareketin özetindedir), o
    /// özetin öbür önerili satırlarına KVKK silmesinin öneri kuralı aynı kayıtta uygulanır
    /// (<see cref="BankSubjectScrub.RewoundBondProposalsAsync"/>, satır hâlleri KVKK'nınki): önerilen kişinin kalan bağı yoksa öneri
    /// boşalır, soruda nedenler önerisiz alt kümeye iner ve revizyon +1 (bayat ekranın "Evet"i 409 <c>stale</c>, kişiye yanlış bir banka
    /// ödemesi yazılmaz); kişi başka bir bağla destekleniyorsa öneri kalır. Kalan bağ kümesi sarmadan sonra veritabanında kalan bağlardır:
    /// <see cref="IbanBondPersons"/> veritabanından okur, izleyicide bekleyen eklenmiş çifti görmez. Bu yüzden ezme kollarında yeni
    /// müşteriyi o anda var olmayan bir bağdan öneren satır da boşalır. Kural ezme kollarında yeni çift öğretilmeden önce koşar, ama bu
    /// sonucu sıra belirlemez: çift önce öğretilseydi de kaydedilmemiş olduğu için sayılmazdı. Bu bilerek böyledir: böyle bir satırın
    /// önerisi zaten silinmiş bir bağdan gelir, bayattır (yeni çiftten öneriyi ancak yeni bir değerlendirme doğurur). Önerisiz satır
    /// seçilmez: IBAN'dan türeyen kanıtı ve soruda ondan doğan uyarı kalır (KVKK'nın önerisiz
    /// kolu burada koşmaz). Eşzamanlı değerlendirmeye karşı bir pencere kalır: kararın commit'inden önce silinen bağı okuyup satırını
    /// kararın okumasından sonra commit eden değerlendirme o kişiyi önerir (gerekçeler ve kalan pencere
    /// <see cref="BankSubjectScrub.RewoundBondProposalsAsync"/>'te). Bağ silinmediyse (tazelenen yalnız geri çekildi; aynı müşteriye
    /// "Evet" izi hiç sarmaz) kural koşmaz: bağ yaşıyor, öneri bayat değil (KVKK silmesi de kuralı yalnız silinen bağın özetine uygular).
    /// Sarılan hareketin satırı (<paramref name="revertedTxId"/>) seçilmez: onu kararın kendi yazımı belirler. Olay yazılmaz. İzleyiciye
    /// yazar.</summary>
    private async Task ClearRewoundIbanProposalsAsync(Guid licenseId, Guid revertedTxId, DateTimeOffset now, CancellationToken ct)
    {
        var hashes = db.ChangeTracker.Entries<CustomerIbanMemory>()
            .Where(e => e.State == EntityState.Deleted && e.Entity.LicenseId == licenseId)
            .Select(e => e.Entity.IbanHash)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var hash in hashes)
            await BankSubjectScrub.RewoundBondProposalsAsync(db, licenseId, hash, revertedTxId, now, decisionLayerOnly: false, ct);
    }

    /// <summary>"Evet"in banka satırı (sınıf özeti, "Evet"; tasarım §2.3, Karar 7), izleyiciye eklenmemiş. <c>ShipmentDirective</c>
    /// varsayılan kalır, kargo izi adımdadır (§4.6).</summary>
    private async Task<Payment> BankPaymentAsync(BankTransaction tx, Guid customer, BankActor actor, Guid tenantCustomerId,
        DateTimeOffset now, CancellationToken ct)
    {
        // n = 1 + o harekete yazılmış banka satırı, geri alınmış (Rejected) dahil: tekil (LicenseId, ReferansNo) filtresizdir, geri
        // alınan satır kalır. ReferansNo çift onaya karşı koruma değildir (§2.3): eşzamanlı ikinci onayı satırın jetonu eler, aynı
        // n'e çarpan kayıt (2601) iskeletin yeniden denemesine düşer.
        var n = 1 + await db.Payments.CountAsync(
            p => p.LicenseId == tx.LicenseId && p.Source == PaymentSource.Bank && p.BankTransactionId == tx.Id, ct);
        return new Payment
        {
            Id = Guid.NewGuid(),
            LicenseId = tx.LicenseId,
            Source = PaymentSource.Bank,
            Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.BankHuman,
            Amount = tx.Amount,
            PaidAt = tx.OccurredAt,
            PdfHash = null,
            // Gönderen adı hiç yazılmaz (KVKK veri küçültme, §2.3).
            PayerName = "",
            ReferansNo = $"bank:{tx.Id:N}:{n.ToString(CultureInfo.InvariantCulture)}",
            ApprovedAt = now,
            ApprovedByCustomerId = tenantCustomerId,
            ApprovedByOperatorId = actor.OperatorId,
            WpfCustomerId = customer,
            BankTransactionId = tx.Id,
            ShopperId = await BankShopperAsync(tx.LicenseId, customer, ct),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>Banka satırının shopper'ı (tasarım §2.3, Karar 7): lisansta ayrılmamış (<c>LeftAt</c> boş), müşterisi seçilen kayıt ya
    /// da kopyası olan ve kanıt kuralıyla (<see cref="ShopperCustomerResolver.ResolveLinkAsync"/>) seçilen kayda çözülen
    /// bağlantılardan tek shopper. Hiç yoksa ya da birden çok shopper çıkarsa null: temkinli, ödeme yanlış kişiye görünmez.</summary>
    private async Task<Guid?> BankShopperAsync(Guid licenseId, Guid customer, CancellationToken ct)
    {
        var ids = (await new CustomerIdResolver(db).CopiesOfAsync(licenseId, [customer], ct)).Append(customer).ToList();
        var links = await db.ShopperBroadcasterLinks.AsNoTracking()
            .Where(l => l.LicenseId == licenseId && l.LeftAt == null && l.WpfCustomerId != null
                        && ids.Contains(l.WpfCustomerId.Value))
            .Select(l => new { l.ShopperId, CustomerId = l.WpfCustomerId!.Value, l.Shopper.Phone, l.Shopper.PhoneVerifiedAt })
            .ToListAsync(ct);
        var shoppers = new HashSet<Guid>();
        foreach (var link in links)
            if (await ShopperCustomerResolver.ResolveLinkAsync(db, licenseId, link.CustomerId, link.Phone, link.PhoneVerifiedAt,
                    ct) == customer)
                shoppers.Add(link.ShopperId);
        return shoppers.Count == 1 ? shoppers.Single() : null;
    }

    /// <summary>İnsan kararlarının ortak yolu (sınıf özeti, "İnsan kararları"; Karar 6): iskeletin kapısı (hareket banka lisansında mı,
    /// hâl) ve denemesi (satır, aynı isteğin ilk yanıtı, revizyon, geçiş, yazım).</summary>
    /// <param name="action">Olayın adı.</param>
    /// <param name="from">Geçişin izinli olduğu kararlar.</param>
    /// <param name="apply">Kararı izlenen satıra yazar (revizyon, <c>DecidedVia</c> ve olay buradadır); olayın müşterisini ve gerekçe
    /// kodunu döner.</param>
    private Task<BankDecisionReply> HumanDecisionAsync(Guid licenseId, Guid txId, int revision, Guid requestId, BankActor actor,
        string action, Func<PaymentMatchDecision, bool> from,
        Func<BankTransaction, PaymentMatch, DateTimeOffset, Task<HumanChange>> apply, CancellationToken ct) =>
        InDecisionTransactionAsync(txId,
            missing: Bare(BankDecisionReplyKind.NotFound),
            gate: fresh => HumanGateAsync(licenseId, fresh, ct),
            decide: async fresh =>
            {
                var (row, rejected) = await HumanRowAsync(fresh, revision, requestId, from, ct);
                if (row is null) return rejected!;

                var now = DateTimeOffset.UtcNow;
                var change = await apply(fresh, row, now);
                row.DecisionRevision++;
                row.DecidedVia = actor.Surface;
                db.BankDecisionEvents.Add(HumanEvent(action, fresh, actor, requestId, now, row, change));
                return new BankDecisionReply(BankDecisionReplyKind.Ok, row.Decision, row.DecisionRevision, row.DecidedVia, now);
            },
            gaveUp: Bare(BankDecisionReplyKind.Stale),
            conflicted: (id, _, ex, final) => LogHumanConflict(action, id, ex, final),
            ct,
            lockedGate: fresh => LockedHumanGateAsync(licenseId, fresh, ct));

    /// <summary>İnsan kararlarının hâl kapısı (sınıf özeti, "İnsan kararları"), taze harekette ve işlemden önce: hareket banka
    /// lisansında değilse bulunamadı (404), <c>stopped</c>'ta 409 <c>matching-stopped</c>, <c>off</c>'ta 409 <c>questions-off</c>;
    /// <c>enabled</c>'da null (karar yoluna girilir).</summary>
    private async Task<Bypass<BankDecisionReply>?> HumanGateAsync(Guid licenseId, BankTransaction fresh, CancellationToken ct)
    {
        if (fresh.LicenseId != licenseId) return new Bypass<BankDecisionReply>(Bare(BankDecisionReplyKind.NotFound), "not-found");
        return (await BankQuestionGate.ReadAsync(db, licenseId, bank.Value, ct)).State switch
        {
            BankQuestionState.Enabled => null,
            BankQuestionState.Stopped => new Bypass<BankDecisionReply>(Bare(BankDecisionReplyKind.MatchingStopped), "matching-stopped"),
            _ => new Bypass<BankDecisionReply>(Bare(BankDecisionReplyKind.QuestionsOff), "questions-off"),
        };
    }

    /// <summary>İnsan kararlarının kilit altı kapısı (S4 planı Karar 3; <see cref="InDecisionTransactionAsync{T}"/>'in
    /// <c>lockedGate</c>'i): kilitten sonra yeniden okunan harekette <see cref="HumanGateAsync"/> (yan etkisiz) ve açıkça onayı
    /// kaldırılmış hesap (<see cref="RevokedAccountAsync"/>: 409 <c>matching-stopped</c>, K-6). Kilitten önceki kapıyı geçmiş karar,
    /// kilidi durdurmanın ya da hesap reddinin commit'inden sonra alırsa burada durur.</summary>
    private async Task<Bypass<BankDecisionReply>?> LockedHumanGateAsync(Guid licenseId, BankTransaction fresh, CancellationToken ct)
    {
        if (await HumanGateAsync(licenseId, fresh, ct) is { } bypass) return bypass;
        return await RevokedAccountAsync(fresh, ct)
            ? new Bypass<BankDecisionReply>(Bare(BankDecisionReplyKind.MatchingStopped), "account-revoked")
            : null;
    }

    /// <summary>Değerlendirmenin, <c>Unmatched → Awaiting</c>'in ve gecikmeli bağdaştırmanın kilit altı kapısı (S4 planı Karar 3),
    /// yan etkisiz hâl okuması: lisans <c>enabled</c> değilse, <paramref name="sinceBound"/> ise hareket <c>Since</c>'ten eskiyse (ya
    /// da <c>Since</c> boşsa) ya da hareketin hesabının onayı açıkça kaldırılmışsa (<see cref="RevokedAccountAsync"/>) sabit neden,
    /// değilse null (yazılır). Çağıran nedeni kendi yazımsız sonucuna sarar; gölge yolu ve taramanın 1b'si sonra telafi eder.</summary>
    private async Task<string?> LockedEvaluationGateAsync(BankTransaction tx, bool sinceBound, CancellationToken ct)
    {
        var status = await BankQuestionGate.ReadAsync(db, tx.LicenseId, bank.Value, ct);
        if (status.State != BankQuestionState.Enabled)
            return status.State == BankQuestionState.Stopped ? "matching-stopped" : "questions-off";
        if (sinceBound && (status.Since is not { } since || tx.OccurredAt < since)) return "before-since";
        return await RevokedAccountAsync(tx, ct) ? "account-revoked" : null;
    }

    /// <summary>Hareketin hesabının onayı açıkça kaldırılmış mı (S4 planı Karar 3, K-6): hareketin lisansında ve
    /// <c>ObifinAccountId</c>'sinde <see cref="BankAccount"/> satırı var ve <c>ApprovedAt</c> boş. Kural tek yerde
    /// (<see cref="BankAccountApproval.RevokedAccountIds"/>, lisans süzgeçli; satır yoksa görüş yok): onay bağdaştırmasının aday seçimi
    /// aynı hareketi eler (S4 kontrolcü kararı 24). Değerler okunan hareketten: hareket satırı arada silinse de (hesap reddinin
    /// kilitsiz silme partisi) kural hesaptan okunur. Okur, yazmaz.</summary>
    private Task<bool> RevokedAccountAsync(BankTransaction tx, CancellationToken ct) =>
        db.BankAccounts.AsNoTracking().RevokedAccountIds(tx.LicenseId).ContainsAsync(tx.ObifinAccountId, ct);

    /// <summary>İnsan kararlarının ortak sırası (sınıf özeti, "İnsan kararları"; Karar 6; "Evet" de, S3b planı Karar 4): satır
    /// (izlenen), bu isteğin ilk yanıtı, satırsız ya da <c>None</c> satırda <c>stale</c>, revizyon (<c>Awaiting</c>'de <c>stale</c>,
    /// değilse <c>already-decided</c>), geçiş. İkisinden tam biri dolu döner: geçen denemede izlenen satır, reddedilende yanıt
    /// (hiçbir şey yazılmadı).</summary>
    private async Task<(PaymentMatch? Row, BankDecisionReply? Rejected)> HumanRowAsync(BankTransaction fresh, int revision,
        Guid requestId, Func<PaymentMatchDecision, bool> from, CancellationToken ct)
    {
        // Sıra şart (Karar 6): önce satır, sonra bu isteğin olayı. Ters sırada RCSI'da yinelenen istek ilkinin commit'ini iki okuma
        // arasında görüp kendi yanıtına already-decided alırdı.
        var row = await db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == fresh.Id, ct);
        if (await FirstReplyAsync(fresh, requestId, ct) is { } first) return (null, first);
        if (row is null || row.Decision == PaymentMatchDecision.None) return (null, Bare(BankDecisionReplyKind.Stale));
        if (row.DecisionRevision != revision)
            return (null, row.Decision == PaymentMatchDecision.Awaiting
                ? Bare(BankDecisionReplyKind.Stale)
                : new BankDecisionReply(BankDecisionReplyKind.AlreadyDecided, row.Decision, row.DecisionRevision,
                    row.DecidedVia, await LastDecisionAtAsync(fresh, ct)));
        return from(row.Decision) ? (row, null) : (null, Bare(BankDecisionReplyKind.Stale));
    }

    /// <summary>İnsan kararının çakışma logu (sınıf özeti, "İnsan kararları"): yalnız eylem, hareket Id'si (hareketi silinmiş onayın
    /// geri almasında rota Id'si), hata türü ve SQL numarası (S3b planı Karar 4: kilitlenme kurbanı 1205'i tekil indeks ihlalinden
    /// ayırır). Mesaj DEĞİL: istisna iletisi değer taşıyabilir (§12).</summary>
    private void LogHumanConflict(string action, Guid transactionId, Exception ex, bool final)
    {
        if (final)
            log.LogWarning("Havale kararı ({Action}): hareket {TransactionId} iki denemede de eşzamanlı bir yazıyla çakıştı "
                + "({ErrorType}, SQL {SqlNumber}); hiçbir şey yazılmadı, 409 stale", action, transactionId, ex.GetType().Name,
                SqlNumberOf(ex));
        else
            log.LogInformation("Havale kararı ({Action}): hareket {TransactionId} kaydı eşzamanlı bir yazıyla çakıştı "
                + "({ErrorType}, SQL {SqlNumber}); taze okumayla bir kez yeniden deneniyor", action, transactionId, ex.GetType().Name,
                SqlNumberOf(ex));
    }

    /// <summary>Aynı isteğin ilk yanıtı (Karar 6, 19): bu hareketin bu istek kimliğiyle yazılmış ilk karar olayının
    /// <c>{decision, decisionRevision}</c>'ı (<see cref="BankDecisionReply.Replayed"/>); yoksa null.</summary>
    private async Task<BankDecisionReply?> FirstReplyAsync(BankTransaction tx, Guid requestId, CancellationToken ct)
    {
        var events = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == tx.LicenseId && e.RequestId == requestId && e.TxId == tx.Id)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .Select(e => new { e.DetailsJson, e.Surface, e.CreatedAt })
            .ToListAsync(ct);
        foreach (var e in events)
        {
            var details = e.DetailsJson is null
                ? null
                : JsonSerializer.Deserialize<HumanDecisionDetails>(e.DetailsJson, DetailsJsonOptions);
            if (details is { Decision: { } name, DecisionRevision: { } decisionRevision }
                && Enum.TryParse<PaymentMatchDecision>(name, ignoreCase: true, out var decision))
                return new BankDecisionReply(BankDecisionReplyKind.Ok, decision, decisionRevision, e.Surface, e.CreatedAt,
                    Replayed: true);
        }
        return null;
    }

    /// <summary>Kararın anı (Karar 5; S3b planı Karar 19): hareketin son karar olayının anı (<see cref="BankDecisionActions.DecisionActions"/>
    /// beyaz listesi); <c>TxId</c> taşıyan karar dışı olay (ileride eklenen ya da geri dönülen imajın bilmediği ad) sayılmaz. Karar
    /// olayı yoksa null. <c>already-decided</c>'ın <c>decidedAt</c>'i için bütün karar uçları (decline, dismiss, restore, confirm:
    /// <see cref="HumanRowAsync"/>; geri alma: <see cref="RevertOnceAsync"/>) bunu okur; Onaylananlar'ın onaylayanı aynı listeyle
    /// (<see cref="BankTransferReader"/>).</summary>
    private Task<DateTimeOffset?> LastDecisionAtAsync(BankTransaction tx, CancellationToken ct)
    {
        var actions = BankDecisionActions.DecisionActions.ToArray();
        return db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == tx.LicenseId && e.TxId == tx.Id && actions.Contains(e.Action))
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            .Select(e => (DateTimeOffset?)e.CreatedAt)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>"Hayır"ın ve geri almanın IBAN durumu (§2.5): satır yoksa <c>Disputed</c> yazılır, varsa işaretlenir; son havale
    /// <c>max(eski, min(OccurredAt, şimdi))</c>. İzleyiciye yazar; eşzamanlı ilk ekleme kayıtta tekil indekse çarpar (2601) ve
    /// iskelet bir kez yeniden dener, ikinci deneme var olan satırı işaretler.</summary>
    private Task DisputeIbanAsync(BankTransaction tx, string hash, DateTimeOffset now, CancellationToken ct) =>
        DisputeIbanAsync(tx.LicenseId, hash, tx.OccurredAt, now, ct);

    /// <summary><see cref="DisputeIbanAsync(BankTransaction, string, DateTimeOffset, CancellationToken)"/>'un hareketsiz biçimi
    /// (hareketi silinmiş onayın geri alması, Karar 15): son havale <c>max(eski, min(<paramref name="transferAt"/>, şimdi))</c>,
    /// <paramref name="transferAt"/> o özetten gelmiş bir havalenin işlem anı.</summary>
    private async Task DisputeIbanAsync(Guid licenseId, string hash, DateTimeOffset transferAt, DateTimeOffset now,
        CancellationToken ct)
    {
        var at = transferAt < now ? transferAt : now;
        var state = await db.BankIbanStates.FirstOrDefaultAsync(s => s.LicenseId == licenseId && s.IbanHash == hash, ct);
        if (state is null)
        {
            db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, IbanHash = hash, Disputed = true, LastTransferAt = at, UpdatedAt = now,
            });
            return;
        }
        state.Disputed = true;
        if (at > state.LastTransferAt) state.LastTransferAt = at;
    }

    /// <summary>Karar yazımının ortak iskeleti (sınıf özeti, "Tek kayıt, işlem ve paylaşımlı kilit" ve "Bir kez yeniden deneme, temiz
    /// izleyiciyle"; Karar 2-3): <see cref="EvaluateAsync"/>, <see cref="ReevaluateUnmatchedAsync"/>, insan kararları
    /// (<see cref="DeclineAsync"/>, <see cref="DismissAsync"/>, <see cref="RestoreAsync"/>, <see cref="ConfirmAsync"/>,
    /// <see cref="RevertAsync"/>) ve gecikmeli
    /// bağdaştırmanın <c>enabled</c> dalı (<see cref="ReconcileReceiptAsync"/>) bunun üzerinden yazar. Her denemede hareket taze okunur
    /// ve hâl kapısından geçer; ilişkisel sağlayıcıda açık işlemde ve lisansın karar kilidi paylaşımlı alınarak deneme yalnız
    /// izleyiciye yazar, kayıt (tek SaveChanges) ve commit buradadır. Kilitten sonra hareket izlemesiz yeniden okunur ve deneme onunla
    /// koşar; yoksa hareketsiz yola ya da <paramref name="missing"/>'e düşülür; ardından kilit altı kapı
    /// (<paramref name="lockedGate"/>) yeniden koşar (S4 planı Karar 3): özel kilidi tutan silme, durdurma ya da hesap reddi commit
    /// ettikten sonra deneme onun sonucunu görür, bayat okumayla yazmaz. Yeniden denenebilir hatada
    /// (<see cref="IsRetryable"/>) izleyici boşaltılır ve bir kez yeniden denenir; ikinci başarısızlıkta hiçbir şey yazılmamıştır.
    /// Başka her hata izleyici boşaltılıp çağırana çıkar. Hareket yoksa ve çağıran hareketsiz yolu verdiyse
    /// (<paramref name="missingDecide"/>; yalnız geri alma, S3b planı Görev 13, Karar 15) yol aynı denemede, aynı işlem, rota lisansının
    /// paylaşımlı kilidi, kayıt ve yeniden deneme kuralıyla <paramref name="decide"/>'ın yerinde koşar (kapı yok: sınayacağı hareket yok):
    /// hareketi silme ilk denemenin kaydından önce commit ederse kayıt jetonda düşer (satır okumasından da önceyse geri almanın denemesi
    /// hareketi yeniden okuyup yeniden denenebilir hatayla çıkar), ikinci deneme hareketsiz yoldadır. Yol verilmemişse
    /// hareketsiz istek bugünkü gibi işlemsiz, kilitsiz ve kayıtsız <paramref name="missing"/> döner.</summary>
    /// <param name="transactionId">Hareket.</param>
    /// <param name="missing">Hareket yoksa (saklama işi, hesap reddi, "Kaldır ve sil", hizmet sonu ya da gölge sıfırlaması sildi) ve
    /// hareketsiz yol verilmemişse dönen sonuç.</param>
    /// <param name="gate">Hâl kapısı, taze harekette ve işlemden önce: işlemsiz dönülecek sonuç (<see cref="Bypass{T}"/>: gölge yol,
    /// <c>enabled</c> olmayan lisans, başka lisansın hareketi) ya da karar yoluna girilecekse null.</param>
    /// <param name="decide">Bir deneme: yalnız izleyiciye yazar.</param>
    /// <param name="gaveUp">İki denemede de çakıştıysa dönen sonuç.</param>
    /// <param name="conflicted">Her çakışmada, izleyici boşaltıldıktan sonra (hareketin Id'si, lisansı — hareketsiz yolda rota
    /// lisansı —, hata, son deneme mi): log ve önbellek. Log yalnız hareket Id'sini, hata türünü ve SQL numarasını (insan kararlarında
    /// eylemi de) taşır (§12; S3b planı Karar 4).</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    /// <param name="routeLicenseId">Rota lisansı (uçun banka lisansı): hareketsiz yolun karar kilidi. <paramref name="missingDecide"/>
    /// ile birlikte verilir.</param>
    /// <param name="missingDecide">Hareketsiz yolun bir denemesi: yalnız izleyiciye yazar. Verilmezse hareketsiz istek
    /// <paramref name="missing"/> döner.</param>
    /// <param name="lockedGate">Kilit altı kapı (S4 planı Karar 3): kilitten sonra yeniden okunan harekette, <paramref name="decide"/>'dan
    /// önce koşar, yan etkisizdir. <see cref="Bypass{T}"/> dönerse hiçbir şey yazılmadan çıkılır (işlem geri alınır) ve Information
    /// logu yalnız lisansı, hareketi ve sabit nedeni taşır. Kilitten önceki <paramref name="gate"/>'i geçmiş karar, kilidi bir
    /// durdurmanın, hesap reddinin ya da kill switch'in commit'inden sonra alırsa onu burada görür. Verilmezse (üç hâlde açık geri
    /// alma) yalnız yeniden okuma yapılır.</param>
    private async Task<T> InDecisionTransactionAsync<T>(Guid transactionId, T missing, Func<BankTransaction, Task<Bypass<T>?>> gate,
        Func<BankTransaction, Task<T>> decide, T gaveUp, Action<Guid, Guid, Exception, bool> conflicted, CancellationToken ct,
        Guid? routeLicenseId = null, Func<Task<T>>? missingDecide = null, Func<BankTransaction, Task<Bypass<T>?>>? lockedGate = null)
    {
        if (missingDecide is not null && routeLicenseId is null)
            throw new ArgumentException("Hareketsiz yol rota lisansıyla verilir.", nameof(routeLicenseId));
        for (var attempt = 1; ; attempt++)
        {
            var fresh = await db.BankTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == transactionId, ct);
            if (fresh is null && missingDecide is null) return missing;
            if (fresh is not null && await gate(fresh) is { } bypass) return bypass.Result;
            var licenseId = fresh?.LicenseId ?? routeLicenseId!.Value;

            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                if (transaction is not null) await BankDecisionAppLock.AcquireSharedAsync(db, licenseId, ct);
                if (fresh is not null)
                {
                    // Kilitten sonra yeniden (S4 planı Karar 3): özel kilidi tutan silme commit etmiş olabilir; kilitten önceki okuma
                    // RCSI'da onun öncesini gördü (bayat açıklama, silinmemiş hareket). Kilitten sonraki deyim commit'i görür. InMemory'de
                    // de yapılır.
                    fresh = await db.BankTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == transactionId, ct);
                    if (fresh is null && missingDecide is null) return missing;
                    if (fresh is not null && lockedGate is not null && await lockedGate(fresh) is { } refused)
                    {
                        log.LogInformation("Bank decision refused under lock (license={LicenseId}, tx={TransactionId}, reason={Reason})",
                            licenseId, transactionId, refused.Reason ?? "gate");
                        return refused.Result;
                    }
                }
                var result = fresh is not null ? await decide(fresh) : await missingDecide!();
                StampPaymentsAtSave();
                await db.SaveChangesAsync(ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
                return result;
            }
            catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                conflicted(transactionId, licenseId, ex, attempt == 2);
                if (attempt == 2) return gaveUp;
            }
            catch
            {
                // Düşen deneme izleyicide iz bırakmaz: kapsamın sonraki kaydı onu yeniden denemesin.
                db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    /// <summary>Ödemelerin güncelleme anı kayıt anında (son inceleme bulgusu B2; <see cref="ReverseSyncCursor"/>). Karar işlemleri
    /// anı (<c>now</c>) paylaşımlı karar kilidini aldıktan sonra alır; ardından okumalar ve çok tablolu kayıt gelir. Andan sonraki
    /// okumalardan biri kilitlidir: banka ödemesinin <c>UPDLOCK</c>'lu okuması (hareketi duran onayın geri alınması, "Aynı ödeme")
    /// uçuştaki rakibin commit'ini bekler. Ödemenin <c>UpdatedAt</c>'i kararın anı olsaydı commit o andan kararlılık ufkundan (5 sn)
    /// sonra olduğunda satır WPF'in <c>payments/since</c> imlecinin gerisine düşer, masaüstü değişikliği hiç görmezdi (karara bağlanmış
    /// dekonta bir daha dokunulmaz, kendiliğinden onarılmaz). Kayıttan hemen önce izlenen her eklenmiş ya da değişmiş ödemenin
    /// <c>UpdatedAt</c>'i tek anla şimdi olur; onayın ve reddin anı (<c>ApprovedAt</c>, <c>RejectedAt</c>), olayların anı ve öbür alanlar
    /// kararın anında kalır. Karar iskeleti
    /// (<see cref="InDecisionTransactionAsync{T}"/>) ve banka lisansında dekont onayının işlemli kaydı
    /// (<see cref="ApproveBankReceiptOnceAsync"/>) çağırır. Canlı iki yol (bankasız lisansın ve bayrağı kapalı, adaysız banka lisansının
    /// dekont onayı) anı zaten kayıttan hemen önce alır, ona dokunulmaz.</summary>
    private void StampPaymentsAtSave()
    {
        var at = DateTimeOffset.UtcNow;
        foreach (var entry in db.ChangeTracker.Entries<Payment>())
            if (entry.State is EntityState.Added or EntityState.Modified)
                entry.Entity.UpdatedAt = at;
    }

    /// <summary>"Hayır" denmiş ya da onayı geri alınmış hareketlerin olayları (tasarım §3: reddedilen müşteri yeniden sorulmaz; ayrım
    /// olaylardan okunur, ayrı sütun yok). Birleştirilebilir sorgu: <see cref="ReevaluateUnmatchedAsync"/> ve yeniden değerlendirme
    /// seçimi (<see cref="UnmatchedReevaluationRows"/>) aynı kuralla okur ((LicenseId, TxId) indeksli).</summary>
    internal static IQueryable<BankDecisionEvent> RefusalEvents(LicenseDbContext db) =>
        db.BankDecisionEvents.Where(e => e.Action == BankDecisionActions.Declined || e.Action == BankDecisionActions.Reverted);

    /// <summary>
    /// IBAN hafızası değişince yeniden değerlendirilecek eşleşmeyen havaleler (tasarım §3 "Geçişler"; S3a planı Karar 15, S3b planı
    /// Karar 24), birleştirilebilir sorgu olarak: taramanın 3. aşaması (<see cref="BankMatchSweepJob"/>) ve "Evet"in tetiği
    /// (<see cref="ReevaluateSameIbanUnmatchedAsync"/>) seçimi buradan okur; çağıranda yalnız lisans kümesi ve bağ ölçütü kalır
    /// (taramada özetin satırdan yeni bağı, tetikte "Evet"in öğrettiği ya da tazelediği özet). Kural: gelen, tutarı sıfır olmayan,
    /// kodu dışlama listesinde olmayan, para birimi TL/TRY hareket (dışlanmamış: <see cref="PaymentMatcher.IsExcluded"/>'in sorgu
    /// biçimi; liste parametre olarak geçer, eşleştiricinin kümesi gibi boş değerler atılır, kırpılır ve harf duyarsız karşılaştırılır,
    /// iki yan büyük harfe çevrilir; para birimi <see cref="PaymentMatcher.IsTryCurrency"/>'nin kuralıyla, kırpılmış değer TL ya da
    /// TRY), <paramref name="since"/>'ten yeni (<see cref="PaymentMatchReconciler.ReevaluationSince"/>), açıklaması silinmemiş; satırı
    /// <c>Unmatched</c>, karar anı ve dekont boş; hareketin olaylarında <c>Declined</c> ya da <c>Reverted</c> yok
    /// (<see cref="RefusalEvents"/>). Dışlama sorgudadır: servis dışlanan satıra yazmaz (<see cref="ReaskAsync"/> taze satırda kuralı
    /// bellekte yeniden sınar); seçim onu elemeseydi dışlama listesine değerlendirmeden sonra giren kodlu hareketin satırı sınırda yer
    /// kaplar, arkasındaki dışlanmamış satır beklerdi. Kural tek yerdedir: iki seçim ayrışsaydı biri öbürünün soruya döndürmeyeceği
    /// satırı döndürürdü. İzlemez; sıra ve sınır çağıranındır.
    /// </summary>
    internal static IQueryable<UnmatchedReevaluationRow> UnmatchedReevaluationRows(LicenseDbContext db, BankOptions bank,
        DateTimeOffset since)
    {
        var refusals = RefusalEvents(db);
        var excludedCodes = bank.ExcludedTransactionCodes
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim().ToUpperInvariant()).Distinct().ToList();
        return from t in db.BankTransactions.AsNoTracking()
               join m in db.PaymentMatches.AsNoTracking() on t.Id equals m.BankTransactionId
               where t.Direction == BankTransactionDirection.Incoming && t.Amount != 0 && t.OccurredAt >= since
                     && !excludedCodes.Contains((t.TransactionCode ?? "").Trim().ToUpper())
                     && (t.Currency.Trim().ToUpper() == "TL" || t.Currency.Trim().ToUpper() == "TRY")
                     && t.DescriptionPurgedAt == null
                     && m.Decision == PaymentMatchDecision.Unmatched && m.DecidedAt == null && m.PaymentId == null
                     && !refusals.Any(e => e.LicenseId == t.LicenseId && e.TxId == t.Id)
               select new UnmatchedReevaluationRow { Transaction = t, Match = m };
    }

    /// <summary><see cref="ReevaluateUnmatchedAsync"/>'in bir denemesi (sınıf özeti, "<c>Unmatched → Awaiting</c> ayrı yoldan"): yalnız
    /// izleyiciye yazar, kaydı çağıran yapar. Satır soruya döndüyse true.</summary>
    private async Task<bool> ReaskAsync(BankTransaction tx, BankDecisionSurface surface, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var matcher = reconciler.Matcher;
        var row = await db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == tx.Id, ct);
        // Seçim taze satırda (seçimden sonra karar, dekont, silme ya da "Hayır" gelmiş olabilir). Kilit gevşemez: yalnız Unmatched;
        // dekontu ya da karar anı olan satır insan kararının izidir.
        if (row is not { Decision: PaymentMatchDecision.Unmatched, PaymentId: null, DecidedAt: null }
            || tx.DescriptionPurgedAt is not null || matcher.IsExcluded(tx) || tx.OccurredAt < reconciler.ReevaluationSince(now)
            || await RefusalEvents(db).AnyAsync(e => e.LicenseId == tx.LicenseId && e.TxId == tx.Id, ct))
            return false;

        var computation = await matcher.ComputeAsync(tx, PaymentMatcher.ReevaluationEvidenceSuffix, ct);
        // Gap planı yalnız koşul 8'in girdisidir: bağ kurulmaz, doğrulanmasına bakılmaz. Plan okumaları veritabanınındır: karar
        // katmanındaki hareket dekontun aday seçiminde alınmış sayılır (taken), plan bugün bu yolda hep boş döner (sınıf özeti).
        var plan = await reconciler.PlanGapAsync(tx, ct);
        if (computation.ProposedWpfCustomerId is null && computation.Candidates.Count == 0 && plan is null)
        {
            // Yalnız kanıt ve jeton: satır bağdan yeni olur, taramanın seçiminden düşer; revizyon ve olay yok. Kanıt aynı kalsa da
            // jeton ilerler.
            row.Evidence = computation.Evidence.Length > EvidenceMaxLength
                ? computation.Evidence[..EvidenceMaxLength] : computation.Evidence;
            row.UpdatedAt = now;
            return false;
        }

        PaymentMatcher.Apply(row, computation);
        var ibanState = tx.CounterpartyIbanHash is { } hash
            ? await db.BankIbanStates.AsNoTracking().FirstOrDefaultAsync(s => s.LicenseId == tx.LicenseId && s.IbanHash == hash, ct)
            : null;
        var (rule, person) = await EvaluateRuleAsync(tx, computation, ibanState, unverifiedGapReceipt: plan is not null,
            releasedReceipt: null, now, ct);
        row.Decision = PaymentMatchDecision.Awaiting;
        row.DecisionRevision++;
        row.AskReasons = BankAskReasons.Format(rule.Reasons);
        row.DecidedVia = surface;
        // Yeniden değerlendirme hiç otomatik onay üretmez (tasarım §3): ölçüm değeri açıkça yanlış, kuralın sonucu değil.
        var verdict = new Verdict(PaymentMatchDecision.Awaiting, rule.Reasons, WouldAutoApprove: false, person, plan?.PaymentId,
            plan?.GapId);
        db.BankDecisionEvents.Add(DecisionEvent(BankDecisionActions.Reevaluated, tx, surface, now, row, verdict));
        return true;
    }

    /// <summary>Gölge yol (Karar 1): bugünkü eşleştirme ve gap çözümü, ardından var olan IBAN durumunda son havale.</summary>
    private async Task<BankEvaluationOutcome> ShadowAsync(BankTransaction tx, BankQuestionState state, CancellationToken ct)
    {
        await reconciler.MatchAndResolveGapAsync(tx, ct);
        // Durdurulmuş bağlantının verisi işlenmez (KVKK K-6).
        if (state != BankQuestionState.Stopped) await AdvanceLastTransferAsync(tx, ct);
        return BankEvaluationOutcome.Shadow;
    }

    /// <summary>Gölge yolda var olan IBAN durumunun son havalesini ayrı kayıtla ilerletir; jeton çakışmasında taze satırla bir kez
    /// yeniden dener, ikinci çakışmada bırakır (gölgenin kaydı yapıldı; sonraki değerlendirme ilerletir).</summary>
    private async Task AdvanceLastTransferAsync(BankTransaction tx, CancellationToken ct)
    {
        if (tx.CounterpartyIbanHash is not { } hash) return;
        for (var attempt = 1; ; attempt++)
        {
            var state = await db.BankIbanStates.FirstOrDefaultAsync(s => s.LicenseId == tx.LicenseId && s.IbanHash == hash, ct);
            if (state is null || !Advance(state, tx, DateTimeOffset.UtcNow)) return;
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (!ct.IsCancellationRequested)
            {
                db.Entry(state).State = EntityState.Detached;
                if (attempt == 1) continue;
                log.LogWarning("Havale değerlendirmesi: hareket {TransactionId} için IBAN durumunun son havalesi iki denemede de "
                    + "eşzamanlı bir yazıyla çakıştı; ilerletilmedi", tx.Id);
                return;
            }
            catch
            {
                db.Entry(state).State = EntityState.Detached;
                throw;
            }
        }
    }

    /// <summary>Son havaleyi ilerletir: <c>max(eski, min(OccurredAt, şimdi))</c> (§2.5). İlerlediyse doğru.</summary>
    private static bool Advance(BankIbanState state, BankTransaction tx, DateTimeOffset now)
    {
        var at = tx.OccurredAt < now ? tx.OccurredAt : now;
        if (at <= state.LastTransferAt) return false;
        state.LastTransferAt = at;
        return true;
    }

    /// <summary>Karar yolu (sınıf özeti, "Dallar"): yalnız izleyiciye yazar, kaydı çağıran yapar.</summary>
    private async Task<BankEvaluationOutcome> DecideAsync(BankTransaction tx, BankDecisionSurface surface, CancellationToken ct)
    {
        var row = await db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == tx.Id, ct);
        // (1) İdempotens: karar katmanındaki satıra dokunulmaz.
        if (row is not null && row.Decision != PaymentMatchDecision.None) return BankEvaluationOutcome.AlreadyDecided;

        var now = DateTimeOffset.UtcNow;
        var ibanState = tx.CounterpartyIbanHash is { } hash
            ? await db.BankIbanStates.FirstOrDefaultAsync(s => s.LicenseId == tx.LicenseId && s.IbanHash == hash, ct)
            : null;
        if (row is null)
        {
            // Öneri yok olarak doğar: hesabı yazan dallar üzerine yazar, açıklaması silinmiş hareketin dalı yazmaz.
            row = new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                CreatedAt = now, UpdatedAt = now,
            };
            db.PaymentMatches.Add(row);
        }
        var verdict = await BranchAsync(tx, row, ibanState, now, ct);

        row.Decision = verdict.Decision;
        row.DecisionRevision = 1;
        row.AskReasons = BankAskReasons.Format(verdict.Reasons);
        row.DecidedVia = surface;
        if (ibanState is not null) Advance(ibanState, tx, now);
        db.BankDecisionEvents.Add(DecisionEvent(BankDecisionActions.Evaluated, tx, surface, now, row, verdict));
        return verdict.Decision switch
        {
            PaymentMatchDecision.Excluded => BankEvaluationOutcome.Excluded,
            PaymentMatchDecision.ClosedByReceipt => BankEvaluationOutcome.ClosedByReceipt,
            PaymentMatchDecision.Awaiting => BankEvaluationOutcome.Awaiting,
            _ => BankEvaluationOutcome.Unmatched,
        };
    }

    /// <summary>Karar 4'ün (2)-(8) dalları, sırasıyla (sınıf özeti, "Dallar"). Satıra yalnız dalın alanlarını yazar (hesap, bağ ya
    /// da bağın çözülmesi); kararı, nedenleri ve olayı çağıran yazar.</summary>
    private async Task<Verdict> BranchAsync(BankTransaction tx, PaymentMatch row, BankIbanState? ibanState, DateTimeOffset now,
        CancellationToken ct)
    {
        var matcher = reconciler.Matcher;
        // (2) Dışlanan: öneri ve aday yok, kural hesaplanmaz. İnsan kararı taşıyan satıra hesap yazılmaz (eşleştiricinin kilidi).
        if (matcher.IsExcluded(tx))
        {
            if (!HoldsHumanDecision(row)) PaymentMatcher.Apply(row, await matcher.ComputeAsync(tx, evidenceSuffix: null, ct));
            return Verdict.Excluded;
        }

        // (3) Açıklaması silinmiş: öneri hesaplanmaz. Dekonta bağlıysa bağın alanları kalır, değilse gölgenin önerisi boşalır.
        if (tx.DescriptionPurgedAt is not null)
        {
            if (row.PaymentId is not null) return Verdict.ClosedByReceipt;
            ClearProposal(row);
            return Verdict.Unmatched;
        }

        // (4) Önceden dekonta bağlı: doğrulanmışsa kapanır, değilse aynı kayıtta çözülür ve sorulur.
        if (row.PaymentId is { } linkedPayment)
            return await reconciler.ExistingLinkVerifiedAsync(row, tx, ct)
                ? Verdict.ClosedByReceipt
                : await UnlinkAndAskAsync(tx, row, linkedPayment, ibanState, now, ct);

        // (5) Değerlendirmeden önce yönetici kararı, dekontsuz.
        if (row.DecidedAt is not null)
        {
            log.LogWarning("Havale değerlendirmesi: hareket {TransactionId} değerlendirilmeden önce yönetici kararına bağlanmış, "
                + "dekontu yok; eşleşmeyen yazıldı, kararın alanları kaldı", tx.Id);
            return Verdict.Unmatched;
        }

        // (6) Hesap ve gap planı. Plan veritabanını okur; satırın bekleyen yazısını görmez, görmesi de gerekmez (bağ yok).
        var computation = await matcher.ComputeAsync(tx, evidenceSuffix: null, ct);
        PaymentMatcher.Apply(row, computation);
        var plan = await reconciler.PlanGapAsync(tx, ct);
        // Yöneticinin bağ kaldırdığı harekete doğrulanmış bağ kurulmaz (bağdaştırıcının sınıf özeti, "Kaldırma dekontu ölçümden
        // düşürmez": admin'in kaldırdığı bağ kendiliğinden geri gelmez; tasarım §3, §4.4). Normal gölge yolunda kaldırılan hareketle gap
        // çözümü bir daha koşmaz (sink hareketi bir kez alır, taramanın 1. aşaması satırı olan hareketi seçmez); burada taramanın 1b'si
        // None satırı yeniden değerlendirir (kill switch'te sayfadan kaldırılan bağ, ya da bayrak kapalıyken onay işinin bağladığı
        // satırdan kaldırılan bağ). Bağ kurulmaz, gap açık kalır, IBAN öğretilmez; dekont doğrulanmamış kolla aynı sonuçla sorulur, koşul 8
        // (ReceiptOtherCustomer) dahil: yöneticinin kaldırdığı dekont çözülmeden kural hiçbir zaman "otomatik onaylanır" dememeli (S6'da
        // gerçek onay çift sayım olurdu; 6(b) dekont bir isteğe bağlıysa tutmayabilir), metin ("… adlı müşterinin dekontuyla aynı
        // tutar") aynı kişide de doğrudur. Kaldırma denetimi kaldırılanın dekont bağı mı dekontsuz elle karar mı olduğunu taşımaz:
        // dekontsuz elle kararı kaldırılmış harekete de bağ kurulmaz; bilinçli ve tutucudur, bedeli fazladan bir sorudur. Denetim yalnız
        // plan ve doğrulama tuttuysa okunur.
        if (plan is not null && await reconciler.ConfirmsAsync(row, tx, plan.ReceiptCustomerId, plan.PayerName, ct)
            && !await reconciler.AdminUnlinkedAsync(tx, ct))
        {
            await reconciler.LinkVerifiedAsync(row, tx, plan, ct);
            return Verdict.ClosedByReceipt;
        }

        // (7) Öneri, aday ya da bağlanmayan dekont adayı: sorulur (koşul 8 tutmaz); (8) yoksa eşleşmeyen.
        var (rule, person) = await EvaluateRuleAsync(tx, computation, ibanState, unverifiedGapReceipt: plan is not null,
            releasedReceipt: null, now, ct);
        var asked = computation.ProposedWpfCustomerId is not null || computation.Candidates.Count > 0 || plan is not null;
        return new Verdict(asked ? PaymentMatchDecision.Awaiting : PaymentMatchDecision.Unmatched, rule.Reasons,
            rule.WouldAutoApprove, person, plan?.PaymentId, plan?.GapId);
    }

    /// <summary>Karar 4(4)'ün doğrulanmamış kolu (sınıf özeti, "Dallar"; tasarım §3, §4.4): dekont gap'e döner, karar alanları boşalır,
    /// hesap yazılır, satır sorulur. Çözülen dekont adaydır (olayın <c>receiptPaymentId</c>'si, onu tutan gap <c>gapId</c>) ve koşul
    /// 8'in girdisidir: dekontun kişisi önerinin kişisi değilse, bilinmiyorsa ya da öneri yoksa tutmaz. Dekontun müşterisi bağlantıdan
    /// kanıt kuralıyla çözülür (<see cref="ShopperCustomerResolver.PaymentCustomerAsync"/>; gap planının ve bağdaştırmanın kuralı),
    /// karşılaştırma kişi düzeyindedir (<see cref="PaymentMatchReconciler.ConfirmsAsync"/>). Gönderen adı burada açıklamada geçmez
    /// (geçseydi bağ doğrulanmış sayılırdı): sınama kişiye iner. Öneri varken çözülen dekont koşul 6(b)'nin de girdisidir
    /// (<see cref="ReleasedReceiptIsTraceAsync"/>).</summary>
    private async Task<Verdict> UnlinkAndAskAsync(BankTransaction tx, PaymentMatch row, Guid paymentId, BankIbanState? ibanState,
        DateTimeOffset now, CancellationToken ct)
    {
        var receipt = await db.Payments.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == paymentId && p.LicenseId == tx.LicenseId, ct);
        await reconciler.ReturnPaymentsToGapsAsync(tx.LicenseId, [paymentId], ct);
        // Yazılan ya da yeniden açılan gap izleyicide (banka onaylı ödeme gap'e dönmez: o zaman boş).
        var gapId = db.PaymentMatchGaps.Local.FirstOrDefault(g => g.PaymentId == paymentId)?.Id;
        row.PaymentId = null;
        row.ActualWpfCustomerId = null;
        row.DecidedAt = null;
        row.IbanConfirmedAt = null;
        var computation = await reconciler.Matcher.ComputeAsync(tx, evidenceSuffix: null, ct);
        PaymentMatcher.Apply(row, computation);
        var otherCustomer = true;
        if (receipt is not null
            && await ShopperCustomerResolver.PaymentCustomerAsync(db, tx.LicenseId, receipt.ShopperId, ct) is { } receiptCustomer)
            otherCustomer = !await reconciler.ConfirmsAsync(row, tx, receiptCustomer, receipt.PayerName, ct);
        var (rule, person) = await EvaluateRuleAsync(tx, computation, ibanState, otherCustomer, receipt, now, ct);
        return new Verdict(PaymentMatchDecision.Awaiting, rule.Reasons, rule.WouldAutoApprove, person, paymentId, gapId);
    }

    /// <summary>Satırda insan kararı ya da dekont bağı var: eşleştiricinin kilidi (durum) ya da kararın izi (karar anı, dekont).
    /// Hesap böyle satıra yazılmaz (<see cref="PaymentMatcher"/> sınıf özeti, "Hesap ve kayıt").</summary>
    private static bool HoldsHumanDecision(PaymentMatch row) =>
        row.Status is PaymentMatchStatus.ConfirmedByHuman or PaymentMatchStatus.Contradicted or PaymentMatchStatus.ManualOnly
        || row.DecidedAt is not null || row.PaymentId is not null;

    /// <summary>Gölgeden kalan öneriyi boşaltır (Karar 4(3), decline kuralı): öneri, katman, güven, kanıt ve IBAN desteği; kararsız
    /// öneri "öneri yok" durumuna iner, insan kararının durumu kalır. Sürüm kalır: boşaltma yeniden hesap değildir.</summary>
    private static void ClearProposal(PaymentMatch row)
    {
        row.ProposedWpfCustomerId = null;
        row.Layer = PaymentMatchLayer.None;
        row.Confidence = 0m;
        row.Evidence = null;
        row.SupportedByIbanMemory = false;
        if (row.Status == PaymentMatchStatus.Proposed) row.Status = PaymentMatchStatus.NoProposal;
    }

    /// <summary>Kuralın girdisini kurar ve değerlendirir (sınıf özeti, "Kural"). Kişiye bağlı girdiler (2-6) yalnız öneri varken
    /// okunur; önerinin kişisinin beklentileri de döner (olayın ölçüm değerleri). Koşul 8'in girdisi
    /// (<paramref name="unverifiedGapReceipt"/>) dekont adayından: (4)'te çözülen dekont başka kişinin ya da öneri yok, (6)'da
    /// bağlanmayan gap planı (doğrulanmamış ya da yöneticinin bağ kaldırdığı harekette), <c>Unmatched</c> yeniden değerlendirmesinin
    /// gap planı (doğrulanmasına bakılmadan; bağ kurulmaz; o yolda plan bugün hep boştur, girdi yanlış kalır: sınıf özeti).
    /// <paramref name="releasedReceipt"/> (4)'ün aynı kayıtta çözdüğü dekonttur:
    /// §5-6(b)'nin izlerine ayrıca katılır (<see cref="ReleasedReceiptIsTraceAsync"/>).</summary>
    private async Task<(BankRuleResult Rule, PersonExpectations? Person)> EvaluateRuleAsync(BankTransaction tx,
        MatchComputation computation, BankIbanState? ibanState, bool unverifiedGapReceipt, Payment? releasedReceipt,
        DateTimeOffset now, CancellationToken ct)
    {
        PersonExpectations? person = null;
        TransferTraces? transfer = null;
        bool canonical = false, salesSyncReady = false, releasedTrace = false;
        if (computation.ProposedWpfCustomerId is { } proposed)
        {
            person = await expectations.ReadAsync(tx.LicenseId, proposed, tx.Amount, now, ct);
            transfer = await traces.ForTransferAsync(tx.LicenseId, person.Person, tx.Amount, tx.OccurredAt, ct);
            releasedTrace = releasedReceipt is not null && await ReleasedReceiptIsTraceAsync(tx, person.Person, releasedReceipt, ct);
            // Asıl kayıt: birleştirilmemiş (varsayılan süzgeç) ve silinmemiş (koşul 4).
            canonical = await db.WpfCustomerProjections.AsNoTracking()
                .AnyAsync(p => p.Id == proposed && p.LicenseId == tx.LicenseId && p.PurgedAt == null, ct);
            salesSyncReady = await SalesModeGate.AutoApproveReadyAsync(db, tx.LicenseId, sales.Value, now, ct);
        }
        var input = new BankRuleInput(
            HasProposal: person is not null,
            Layer: computation.Layer,
            SupportedByIban: computation.SupportedByIbanMemory,
            TxHashPresent: tx.CounterpartyIbanHash is not null,
            TxHashValid: tx.CounterpartyIbanHashValid,
            IbanPersonCount: computation.IbanPersonCount,
            ProposalHasBankConfirm: computation.ProposedPersonHasBankConfirm,
            IbanShared: ibanState?.Shared == true,
            IbanDisputed: ibanState?.Disputed == true,
            CustomerCanonical: canonical,
            Amount: person?.Amount ?? AmountRuleOutcome.NoExpectation,
            AnyOpenUnreliable: person?.AnyOpenUnreliable == true,
            RequestedAgainAfterPayment: person?.RequestedAgainAfterPayment == true,
            LiveLease: person?.LiveLease == true,
            SalesSyncReady: salesSyncReady,
            PendingReceipt: transfer?.PendingReceipt == true,
            UnlinkedApprovedPayment: transfer?.UnlinkedApprovedPayment == true || releasedTrace,
            UnallocatedSinceStream: person?.UnallocatedSinceStream == true,
            Age: now - tx.OccurredAt,
            UnverifiedGapReceipt: unverifiedGapReceipt,
            CandidateReasons: person is null ? CandidateReasons(computation.Evidence) : []);
        return (BankAutoApproveRule.Evaluate(input), person);
    }

    /// <summary>§5-6(b), (4)'ün aynı kayıtta çözdüğü dekont için (sınıf özeti, "Dallar"): dekont commit'ten sonra hiçbir harekete
    /// bağlı olmaz, ama <see cref="BankPaymentTraces.ForTransferAsync"/> kaydedilmiş hâli okur, onu bu satıra bağlı görüp izlere
    /// almaz. İzin kuralı aynen uygulanır: aynı tutar, ödeme anı havalenin ±2 günü (sınır dahil), onaylı, banka hareketine
    /// bağlanmamış, müşterisi (<see cref="BankPaymentTraces.CustomersOfAsync"/>, izlerin kuralı) kişinin bir kaydı ya da bilinmeyen.
    /// Bekleyen dekont (a) bağa bakılmadan izdir, ayrıca sınanmaz.</summary>
    private async Task<bool> ReleasedReceiptIsTraceAsync(BankTransaction tx, PersonRef person, Payment receipt, CancellationToken ct)
    {
        var (windowStart, windowEnd) = PaymentMatchReconciler.CandidateWindowBounds(tx.OccurredAt);
        if (receipt.Status != PaymentStatus.Approved || receipt.BankTransactionId is not null || receipt.Amount != tx.Amount
            || receipt.PaidAt < windowStart || receipt.PaidAt > windowEnd)
            return false;
        var customer = (await traces.CustomersOfAsync(tx.LicenseId, [receipt], ct))[receipt.Id];
        return customer is not { } known || person.Members.Contains(known);
    }

    /// <summary>Önerisiz satırın aday nedenleri, eşleştiricinin kanıtından (sınıf özeti, "Dallar").</summary>
    private static IReadOnlyList<BankAskReason> CandidateReasons(string evidence) =>
        evidence.StartsWith(SharedIbanEvidencePrefix, StringComparison.Ordinal) ? [BankAskReason.IbanShared]
        : evidence.StartsWith(ConflictEvidencePrefix, StringComparison.Ordinal) ? [BankAskReason.IbanOtherCustomer]
        : [];

    /// <summary>Değerlendirme olayı (sınıf özeti, "Yazım"): ilk değerlendirmede <see cref="BankDecisionActions.Evaluated"/>,
    /// <c>Unmatched → Awaiting</c>'de <see cref="BankDecisionActions.Reevaluated"/> (aynı alanlar ve <c>DetailsJson</c> biçimi): satırın
    /// dal sonrası önerisi ve nedenleri, dalın ölçüm değeri, kuralın kişisi ve dekont adayı.</summary>
    private static BankDecisionEvent DecisionEvent(string action, BankTransaction tx, BankDecisionSurface surface, DateTimeOffset now,
        PaymentMatch row, Verdict verdict)
    {
        var person = verdict.Person;
        IReadOnlyList<PickedExpectation> picked = person is null ? [] : person.RulePick;
        var details = new EvaluationDetails(
            verdict.Decision.ToString().ToLowerInvariant(),
            row.ProposedWpfCustomerId is not null,
            picked.Select(p => new EvaluationDetails.Pick(p.RecordId, p.Version, p.Remaining)).ToList(),
            person?.SingleRemaining, verdict.ReceiptPaymentId, verdict.GapId);
        return new BankDecisionEvent
        {
            Id = Guid.NewGuid(),
            LicenseId = tx.LicenseId,
            CreatedAt = now,
            TxId = tx.Id,
            ExpectationId = picked.Count == 1 ? picked[0].RecordId : null,
            ActorKind = BankDecisionActorKind.System,
            Surface = surface,
            Action = action,
            RuleVersion = BankAutoApproveRule.Version,
            WouldAutoApprove = verdict.WouldAutoApprove,
            OrderSetReliable = person?.OrderSetReliable,
            WpfCustomerId = row.ProposedWpfCustomerId,
            AskReasons = row.AskReasons,
            DetailsJson = JsonSerializer.Serialize(details, DetailsJsonOptions),
        };
    }

    /// <summary>İnsan kararının olayı (sınıf özeti, "İnsan kararları"): aktör, personel Id'si, yüzey ve istek kimliği (dekont onayının
    /// soru kapanışında yok); müşteri ("Hayır"da reddedilen öneri, "Evet"te ve soru kapanışında kararın asıl kaydı), ödeme ("Evet"in
    /// banka satırı ya da dekont), beklenti ("Evet"te tek seçimde) ve gerekçe kodu kararın. <c>DetailsJson</c> yeni karar ve revizyonu
    /// taşır (Karar 19: aynı isteğin yanıtı buradan kurulur); "Evet"te Karar 26'nın öbür anahtarları da (<see cref="ConfirmDetails"/>),
    /// soru kapanışında IBAN çifti (<see cref="ReceiptClosedDetails"/>). Kuralın ölçüm alanları boştur; yalnız adım doğuran "Evet"te
    /// <c>OrderSetReliable</c> insanın seçtiği kümenin değeridir (S3d planı Karar 5). Ham açıklama, ad, IBAN ve not yazılmaz.</summary>
    private static BankDecisionEvent HumanEvent(string action, BankTransaction tx, BankActor actor, Guid? requestId,
        DateTimeOffset now, PaymentMatch row, HumanChange change) =>
        HumanEvent(action, tx.LicenseId, tx.Id, actor, requestId, now,
            change.Details ?? new HumanDecisionDetails(row.Decision.ToString().ToLowerInvariant(), row.DecisionRevision), change);

    /// <summary>İnsan kararının olayı, hareket ve satır olmadan (yukarıdakinin gövdesi; hareketi silinmiş onayın geri alması da yazar,
    /// S3b planı Görev 13: <c>TxId</c> rota Id'si, FK'sız): <paramref name="details"/> <c>DetailsJson</c>'a kendi türüyle yazılır,
    /// <paramref name="change"/>'in öbür alanları olaya.</summary>
    private static BankDecisionEvent HumanEvent(string action, Guid licenseId, Guid txId, BankActor actor, Guid? requestId,
        DateTimeOffset now, object details, HumanChange change) => new()
    {
        Id = Guid.NewGuid(),
        LicenseId = licenseId,
        CreatedAt = now,
        TxId = txId,
        PaymentId = change.PaymentId,
        ExpectationId = change.ExpectationId,
        ActorKind = actor.Kind,
        OperatorId = actor.OperatorId,
        Surface = actor.Surface,
        Action = action,
        ReasonCode = change.ReasonCode,
        RequestId = requestId,
        RuleVersion = BankAutoApproveRule.Version,
        OrderSetReliable = change.OrderSetReliable,
        WpfCustomerId = change.Customer,
        DetailsJson = JsonSerializer.Serialize(details, details.GetType(), DetailsJsonOptions),
    };

    /// <summary>Yanıtı yalnız türüyle taşıyan sonuç (kararın alanları boş).</summary>
    private static BankDecisionReply Bare(BankDecisionReplyKind kind) => new(kind, null, null, null, null);

    /// <summary>Tek kayıtta yeniden denenebilir hata (Karar 3; S3b planı Karar 4): jeton, tekil indeks, 547, karar kilidi zaman aşımı
    /// ya da kilitlenme kurbanı (1205; "Evet" çok tablolu yazar, kilitli okuma da kurban olabilir). 1205'in biçimleri tek kuraldan,
    /// <see cref="PersonBalance.IsDeadlock"/>'tan: varsayılan yürütme stratejisi (<c>UseSqlServer</c>, <c>EnableRetryOnFailure</c> yok)
    /// 1205'i geçici hata sayıp <see cref="InvalidOperationException"/>'a sarar, kayıtta <c>IOE → DbUpdateException → SqlException</c>,
    /// sorgu komutunda <c>IOE → SqlException</c>; satırlar okunurken (stratejinin dışı) çıplak <see cref="SqlException"/>, sarmalamayan
    /// stratejide çıplak <see cref="DbUpdateException"/>. Yalnız sarılmamış biçimlere bakan süzgeç gerçek kilitlenmeyi yeniden denemez,
    /// istek 500 alırdı (inceleme bulgusu). Öbür numaralar geçici sayılmaz, strateji onları sarmaz. Sunucu kurbanın işlemini geri
    /// almıştır: çağıranların işlemi atması istisna fırlatmaz, yeniden deneme yeni işlem açar.
    /// <para><b>Neden <c>public</c>:</b> sarılı biçim yalnız gerçek SQL Server hattında doğar; sınıflama saf fonksiyon olarak da
    /// sınanır. Sunucu projesinde <c>InternalsVisibleTo</c> yok (kalıp <c>PanelNetgsmAccountController</c>'daki gibi).</para></summary>
    public static bool IsRetryable(Exception ex) =>
        ex is DbUpdateConcurrencyException or BankDecisionBusyException
            or DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 or 547 } }
        || PersonBalance.IsDeadlock(ex);

    /// <summary>Hatanın SQL Server numarası (çıplak, kaydın iç istisnası ya da yürütme stratejisinin sardığı biçimde; bkz.
    /// <see cref="IsRetryable"/>), yoksa null: yalnız çakışma logu için. Sarılı 1205 logda 1205 yazar, tür adı sarandır
    /// (<see cref="InvalidOperationException"/>). <c>public</c>: <see cref="IsRetryable"/>'daki neden.</summary>
    public static int? SqlNumberOf(Exception ex) => ex switch
    {
        SqlException sql => sql.Number,
        DbUpdateException { InnerException: SqlException inner } => inner.Number,
        InvalidOperationException { InnerException: { } wrapped } => SqlNumberOf(wrapped),
        _ => null,
    };

    /// <summary>Hâl kapısının işlemsiz sonucu (<see cref="InDecisionTransactionAsync{T}"/>): kapı onu dönerse karar yoluna girilmez,
    /// null dönerse girilir. Sarmalayıcı, sonuç değer tipi de (değerlendirme) başvuru tipi de (insan kararının yanıtı) olabilsin
    /// diye. <paramref name="Reason"/> kilit altı kapının reddinde logun nedenidir (sabit kısa ad, değer taşımaz; S4 planı Karar 3);
    /// kilitten önceki kapı onu kullanmaz.</summary>
    private readonly record struct Bypass<T>(T Result, string? Reason = null);

    /// <summary>İnsan kararının olaya giden alanları: müşteri ("Hayır"da reddedilen öneri, "Evet"te ve soru kapanışında kararın asıl
    /// kaydı), gerekçe kodu, ödeme ("Evet"in banka satırı ya da dekont), beklenti ("Evet"te tek seçimde), <c>DetailsJson</c>'ın kaydı
    /// ("Evet"te <see cref="ConfirmDetails"/>, soru kapanışında <see cref="ReceiptClosedDetails"/>; öbür kararlarda boş: yalnız karar ve
    /// revizyon yazılır) ve <c>OrderSetReliable</c> (yalnız adım doğuran "Evet"te: seçilen kümenin değeri,
    /// <see cref="ShippingBirth.OrderSetReliable"/>; öbürlerinde boş).</summary>
    private sealed record HumanChange(Guid? Customer, string? ReasonCode, Guid? PaymentId = null, Guid? ExpectationId = null,
        object? Details = null, bool? OrderSetReliable = null);

    /// <summary>İnsan kararı olayının <c>DetailsJson</c>'ı (Karar 19): yeni karar (küçük harf) ve revizyon; aynı isteğin yanıtı buradan
    /// kurulur. Adlar küçük harfle başlar.</summary>
    private sealed record HumanDecisionDetails(string? Decision, int? DecisionRevision);

    /// <summary>Soru kapanışının <c>ReceiptClosed</c> olayının <c>DetailsJson</c>'ı (tasarım §2.6: karar olayları <c>memoryId</c> ve
    /// <c>LearnedFrom</c> taşır; S3b planı Karar 11 e, 26): yeni karar (küçük harf) ve revizyon, gölge öğrenmenin yazdığı ya da
    /// tazelediği çift (öğretmediyse boş; kalıcı işaretçi değildir, §11.2) ve tazelenen çiftin önceki kaynağı (yeni çiftte boş). Yalnız
    /// Id ve kod; ad ve IBAN yazılmaz. Adlar küçük harfle başlar.</summary>
    private sealed record ReceiptClosedDetails(string Decision, int DecisionRevision, Guid? MemoryId, string? LearnedFrom);

    /// <summary>"Evet"in <c>Confirmed</c> olayının <c>DetailsJson</c>'ı (tasarım §2.6, §11.4; S3b planı Karar 26): yeni karar (küçük
    /// harf) ve revizyon (aynı isteğin yanıtı, <see cref="HumanDecisionDetails"/> bunları okur), tür (<see cref="ConfirmKinds"/>),
    /// <c>reeval</c> (öneri var ve kanıtı <see cref="PaymentMatcher.ReevaluationEvidenceSuffix"/> ekli: IBAN hafızası değişince
    /// üretilmiş, §11.4 ayrı sayar; önerisiz satırda kanıt ekli olsa da yanlış), <c>confirmsProposal</c> (karar anında kişi düzeyinde
    /// seçilen kişi önerinin kişisi mi, <see cref="PaymentMatchReconciler.HumanStatusAsync"/>'in ikinci değeri, yazımdan önce okunur;
    /// bütün türlerde, "Bu dekontun havalesi"nde dekontun kişisiyle; önerisiz satırda yanlış; ölçümün uyumu, S3c planı Karar 9 c, e;
    /// S3c'den önceki olayda yok, okumada "bilinmiyor"), IBAN çifti (<c>memoryId</c>; öğretilmediyse boş,
    /// kalıcı işaretçi değildir, §11.2) ve önceki kaynağı (<c>learnedFrom</c>, yalnız denetim izi; yeni çiftte boş), seçilen kayıtlar (Id, okunan sürüm, bu ödemeden tahsis edilen tutar;
    /// tahsis almayan seçim 0; kargo adımının seçimi buradan okunur, <see cref="PaymentShipmentSteps.SelectionOfAsync"/>), havalenin
    /// tutarı ve kargo alanları (S3d planı Görev 5, Karar 27; <see cref="ShippingBirth"/>): adımların doğum nedeni (<c>shippingReason</c>,
    /// küçük harf; boş: kendiliğinden bağlanır), kendiliğinden bağlanan küçülmüş kayıtlar (<c>shrunk[{id, amount, dropped}]</c>) ve fazla
    /// ödemeli <c>OrdersChanged</c>'ın farkı (<c>difference</c>); "Bu dekontun havalesi"nde üçü de boş. Boşlar da yazılır. Yalnız Id,
    /// sürüm, tutar, sayı ve kod (§2.6); ad, açıklama ve IBAN yazılmaz. Adlar küçük harfle başlar.</summary>
    private sealed record ConfirmDetails(
        string Decision,
        int DecisionRevision,
        string Kind,
        bool Reeval,
        bool ConfirmsProposal,
        Guid? MemoryId,
        string? LearnedFrom,
        IReadOnlyList<ConfirmDetails.Pick> Expectations,
        decimal Amount,
        string? ShippingReason,
        IReadOnlyList<ShrinkTrace>? Shrunk,
        decimal? Difference)
    {
        public sealed record Pick(Guid Id, int Version, decimal Amount);
    }

    /// <summary>"Evet"in türleri (Karar 26; olayın <c>kind</c>'ı, telde kebab): öneri onaylandı (aynı kişi; satırın durumunun kuralı,
    /// <see cref="PaymentMatchReconciler.HumanStatusAsync"/>), öneri varken başka müşteri, önerisiz soruda adaylardan biri, öbürü
    /// (seçiciyle elle) ve dekont kolları: "Bu dekontu onayla" (<c>receipt-approve</c>), "Bu dekontun havalesi" (<c>receipt-link</c>;
    /// S3b planı Görev 9, Karar 10).</summary>
    private static class ConfirmKinds
    {
        public const string Proposal = "proposal";
        public const string OtherCustomer = "other-customer";
        public const string Candidate = "candidate";
        public const string Manual = "manual";
        public const string ReceiptApprove = "receipt-approve";
        public const string ReceiptLink = "receipt-link";
    }

    /// <summary>Geri almanın <c>Reverted</c> olayının <c>DetailsJson</c>'ı (tasarım §2.6; S3b planı Görev 12, Karar 13, 14, 26; S3d planı
    /// Görev 8, Karar 13, 17): satırın yeni kararı (küçük harf) ve revizyonu (aynı isteğin yanıtı buradan; hareketi silinmiş onayda boş,
    /// Görev 13), ödemenin yeni hâli (küçük harf), tür (<see cref="RevertKinds"/>), geri alınan tahsisler (Id, kayıt, tutar),
    /// <c>Reverting</c> yapılan adımlar, açılan "Aynı ödeme" dekontları ve yanıtın üç kargo alanı (<c>shipmentDecisionKept</c>,
    /// <c>shipped</c>, <c>recipientPaysFlagSet</c>; S3d'den önceki olayda sonuncusu yok, okumada yanlış). Yalnız Id, tutar ve kod
    /// (§2.6); ad, açıklama, IBAN ve ret metni yazılmaz. Adlar küçük harfle başlar.</summary>
    private sealed record RevertDetails(
        string? Decision,
        int? DecisionRevision,
        string PaymentStatus,
        string Kind,
        IReadOnlyList<RevertDetails.Allocation> Allocations,
        IReadOnlyList<Guid> Steps,
        IReadOnlyList<Guid> ReopenedReceipts,
        bool ShipmentDecisionKept,
        bool Shipped,
        bool RecipientPaysFlagSet)
    {
        public sealed record Allocation(Guid Id, Guid ExpectationId, decimal Amount);
    }

    /// <summary>"Evet"in <c>Confirmed</c> olayının <c>DetailsJson</c>'ından yalnız IBAN çifti (<see cref="ConfirmDetails"/>'in
    /// <c>memoryId</c>'si): hareketi silinmiş onayın geri alması özeti onun çiftinden bulur (Karar 15; kalıcı işaretçi değildir, §11.2).
    /// Öbür anahtarlar okunmaz.</summary>
    private sealed record ConfirmedMemory(Guid? MemoryId);

    /// <summary>Tek tahsisin geri alınmasının <see cref="BankDecisionActions.AllocationReversed"/> olayının <c>DetailsJson</c>'ı (tasarım
    /// §2.6; S3b planı Karar 17): geri alınan tahsis (aynı isteğin ilk yanıtı onunla eşlenir) ve tutarı. Yalnız Id ve tutar; ad, telefon
    /// ve IBAN yazılmaz. Adlar küçük harfle başlar.</summary>
    private sealed record AllocationReversedDetails(Guid AllocationId, decimal Amount);

    /// <summary>Geri almanın türleri (olayın <c>kind</c>'ı): onayın geri alınması (<c>revert</c>, Karar 13) ve dekont bağının
    /// kaldırılması (<c>unlink</c>, Karar 14).</summary>
    private static class RevertKinds
    {
        public const string Revert = "revert";
        public const string Unlink = "unlink";
    }

    /// <summary>Geri almanın denemeleri arasında taşınan iz: kaydı commit edilecek denemenin commit sonrası etkilerinin girdisi (her
    /// deneme başta boşaltır): etiket (yalnız banka satırını geri alan deneme doldurur) ve <c>Reverting</c> yapılan adımlar (koşucunun
    /// tetiği, S3d planı Görev 8; onayı geri alan deneme doldurur, bağ kaldırma adıma dokunmaz).</summary>
    private sealed class RevertAttempt
    {
        public RevertFollowUp? FollowUp { get; set; }

        public IReadOnlyList<Guid> RevertingSteps { get; set; } = [];
    }

    /// <summary>Geri almanın commit sonrası etiketinin girdisi (<see cref="AfterRevertAsync"/>): lisans, banka satırı, geri almadan
    /// önceki shopper'ı (etiketin telefonu) ve ödemenin müşterisi (shopper'sız satırda etiketin müşterisi).</summary>
    private sealed record RevertFollowUp(Guid LicenseId, Guid PaymentId, Guid? ShopperBefore, Guid? Customer);

    /// <summary>"Evet"in denemeleri arasında taşınan iz: kaydı commit edilecek denemenin commit sonrası etkilerinin girdisi (her deneme
    /// başta boşaltır, yalnız yazan deneme doldurur). Dekontun hâli burada taşınmaz: her deneme onu telin jetonuyla karşılaştırır
    /// (<see cref="CandidateReceiptAsync"/>).</summary>
    private sealed class ConfirmAttempt
    {
        public ConfirmFollowUp? FollowUp { get; set; }
    }

    /// <summary>Dekont kolunun dekontu (<see cref="CandidateReceiptAsync"/>): izlenen dekont ve aday kuralıyla çözülen müşterisi
    /// (bilinmiyorsa boş).</summary>
    private sealed record ConfirmReceipt(Payment Receipt, Guid? Customer);

    /// <summary>"Evet"in commit sonrası etkilerinin girdisi (<see cref="AfterConfirmAsync"/>): hareket, onaylanan ödeme (banka satırı ya
    /// da "Bu dekontu onayla"nın dekontu; etiketin telefonu, push'un ödemesi ve kaynağıyla metni, S3c Karar 3), onaylanan asıl kayıt
    /// (shopper'sız ödemede etiketin müşterisi), "Evet" çift öğrettiyse ya da tazelediyse özet (yeniden değerlendirmenin tetiği; değilse
    /// boş) ve nedensiz (<c>Waiting</c>) doğan kargo adımları (koşucunun tetiği, S3d Karar 7; karar bekleyen adım koşucuya gitmez,
    /// liste boş olabilir).</summary>
    private sealed record ConfirmFollowUp(Guid TransactionId, Payment Payment, Guid Customer, string? ReevaluateHash,
        IReadOnlyList<Guid> WaitingSteps);

    /// <summary>Bir dalın sonucu (sınıf özeti, "Dallar"; <c>Unmatched → Awaiting</c>'de yeniden değerlendirmenin): karar, sorma
    /// nedenleri, ölçüm değeri (Karar 19; yeniden değerlendirmede açıkça yanlış), kuralın okuduğu kişinin beklentileri (yalnız kuralı
    /// hesaplayan dallarda; olayın beklenti alanları) ve dekont adayı (olayın <c>receiptPaymentId</c>'si, onu tutan gap
    /// <c>gapId</c>).</summary>
    private sealed record Verdict(PaymentMatchDecision Decision, IReadOnlyList<BankAskReason> Reasons, bool? WouldAutoApprove,
        PersonExpectations? Person = null, Guid? ReceiptPaymentId = null, Guid? GapId = null)
    {
        /// <summary>(2): kural hesaplanmaz, ölçüm değeri boş.</summary>
        public static readonly Verdict Excluded = new(PaymentMatchDecision.Excluded, [], WouldAutoApprove: null);

        /// <summary>(3), (4), (6): bağ karar verir, soru yok; kural tutamaz.</summary>
        public static readonly Verdict ClosedByReceipt = new(PaymentMatchDecision.ClosedByReceipt, [], WouldAutoApprove: false);

        /// <summary>(3), (5): hesap yok, soru yok; kural tutamaz.</summary>
        public static readonly Verdict Unmatched = new(PaymentMatchDecision.Unmatched, [], WouldAutoApprove: false);
    }

    /// <summary><c>Evaluated</c> ve <c>Reevaluated</c> olaylarının <c>DetailsJson</c>'ı: satırın vardığı karar (<c>decision</c>, küçük
    /// harf: <c>awaiting</c>, <c>unmatched</c>, <c>closedbyreceipt</c>, <c>excluded</c>; <c>Reevaluated</c>'da hep <c>awaiting</c>; ilk
    /// anahtar; ölçümün soru nüfusu, S3c planı Karar 9 c; S3c'den önceki olayda yok, okumada "bilinmiyor"), satırın önerisi yazıldı mı
    /// (<c>proposed</c>, ikinci anahtar; olayın <c>WpfCustomerId</c>'siyle aynı kaynak: KVKK silmesi o alanı boşaltır, ölçüm önerili
    /// soruyu buradan okur, S4 planı Karar 7; S4'ten önceki olayda yok, okumada <c>WpfCustomerId</c> kuralı), sonra yalnız Id, sürüm ve
    /// tutar (§2.6). Adlar küçük harfle başlar.</summary>
    private sealed record EvaluationDetails(
        string Decision,
        bool Proposed,
        IReadOnlyList<EvaluationDetails.Pick> Expectations,
        decimal? Requested,
        Guid? ReceiptPaymentId,
        Guid? GapId)
    {
        public sealed record Pick(Guid Id, int Version, decimal Remaining);
    }

    /// <summary><see cref="UnmatchedReevaluationRows"/>'un satırı, sorgu içi izdüşüm: hareket ve eşleşme satırı (taramanın bağ ölçütü
    /// satırın jetonunu okur). Nesne başlatıcısıyla kurulur: sağlayıcı sonraki süzgeç ve sıralamayı alanlarından çevirir.</summary>
    internal sealed class UnmatchedReevaluationRow
    {
        public BankTransaction Transaction { get; set; } = null!;
        public PaymentMatch Match { get; set; } = null!;
    }
}

/// <summary>Gecikmeli bağdaştırmanın <c>enabled</c> dalı yazamadı (<see cref="BankPaymentDecisionService.ReconcileReceiptAsync"/>;
/// S3b planı Karar 12): iki denemede de eşzamanlı bir yazıyla çakıştı ya da planın tek adayı yeniden okumadan sonra da değişti.
/// Hiçbir şey yazılmamıştır. Kilitsiz gölge yola düşülmez (tasarım §4.4: <c>enabled</c> iken doğrulanmamış bağ kurulmaz; S3a Karar 2):
/// iş (<see cref="PaymentMatchReconcileJob"/>) başarısız olur, Hangfire yeniden dener (<c>[AutomaticRetry]</c>; iş idempotent). İleti
/// yalnız kimlikleri taşır (§12); iç istisna eklenmez, onun iletisi değer taşıyabilir.</summary>
public sealed class ReceiptReconcileConflictException(Guid paymentId, Guid transactionId)
    : Exception($"Onay bağdaştırması yazılamadı: ödeme {paymentId}, hareket {transactionId}; eşzamanlı yazı sürüyor, hiçbir şey "
        + "yazılmadı, iş yeniden denenecek.");
