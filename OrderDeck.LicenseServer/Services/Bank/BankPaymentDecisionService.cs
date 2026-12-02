using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.ShopperLinking;
using OrderDeck.LicenseServer.Services.Sync;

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
/// Havalenin değerlendirmesi (banka havalesi spec'i 2026-10-10 §3 "İlk değerlendirme" ve "Geçişler"; S3a planı Görev 10-12, Karar
/// 1-5, 15 ve 19): sink (<see cref="MatchingBankTransactionSink"/>) ve telafi taraması (<see cref="BankMatchSweepJob"/>) her gelen
/// hareket için <see cref="EvaluateAsync"/>'i, taramanın 3. aşaması eşleşmeyen havale için <see cref="ReevaluateUnmatchedAsync"/>'i
/// çağırır; <c>Decision</c> yazan tek servistir.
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
/// alır ve uçuştaki değerlendirmeyi bekler. InMemory'de işlem ve kilit yoktur.</para>
/// <para><b>RCSI'da hakem jetondur (tasarım §2.4).</b> Karar katmanı kilidinin açık <c>Decision</c> denetimleri (eşleştiricinin
/// yeniden hesabı, bağdaştırıcının aday seçimi ve bayat seçim denetimi, aynı IBAN'ın yeniden değerlendirmesi, taramanın 2. aşaması)
/// satırı düz okur: prod'da RCSI açık, uçuştaki (commit olmamış) karar yazımını beklemezler ve satırın eski sürümünü görürler. Onu
/// yalnız jeton yakalar: arka plan yazısının UPDATE'i satırın kilidinde bekler, commit'ten sonra WHERE'deki <c>UpdatedAt</c> tutmaz.
/// Bu yüzden <c>Decision</c> yazan her yol satırı izleyerek yazar ve bağlam jetonu ilerletir; küme tabanlı <c>Decision</c> yazımı
/// (<c>ExecuteUpdate</c>, ham <c>UPDATE … SET</c>) yoktur, olsaydı jetonu atlayıp bayat okumayla verilmiş arka plan yazısını
/// kaydettirebilirdi (sözleşme testi <c>DecisionWriteConventionTests</c>, RCSI kanıtı
/// <c>BankDecisionTokenRcsiRelationalTests</c>).</para>
/// <para><b>Bir kez yeniden deneme, temiz izleyiciyle (Karar 3).</b> Tetikler: jeton çakışması, tekil indeks ihlali (2601/2627:
/// hareket başına tek satır, filtreli <c>PaymentId</c>, gap, IBAN durumu, IBAN bağı), 547 (sıfırlama hareketi sildi) ve kilit zaman
/// aşımı (<see cref="BankDecisionBusyException"/>). İzleyici boşaltılır (<c>ChangeTracker.Clear</c>), hareket, hâl ve satır taze
/// okunur, iş baştan kurulur; bağdaştırıcının iz atması olayı ve IBAN durumunu kapsamadığı için kullanılmaz. İkinci başarısızlıkta
/// hiçbir şey yazılmaz, uyarı logu yalnız hareket Id'si ve hata türünü taşır (§12), satır <c>None</c> kalır ve taramanın 1b'si
/// telafi eder (<see cref="BankEvaluationOutcome.GaveUp"/>). Başka her hata izleyici boşaltılıp çağırana çıkar. Çağıranın
/// bağlamında bekleyen değişiklik bulunmaz (sink alt kapsamı, tarama, istek kapsamı).</para>
/// <para><b>Dallar (Karar 4), sırasıyla; ilk tutan karar verir.</b> (1) Satır karar katmanındaysa dokunulmaz (idempotens).
/// (2) Dışlanan hareket (<see cref="PaymentMatcher.IsExcluded"/>: kod, yön, sıfır tutar ya da TL/TRY olmayan para birimi;
/// açıklamadan bağımsız) <c>Excluded</c> olur: kanıt <c>excluded:{neden}</c>, öneri ve aday yok, kural hesaplanmaz. İnsan kararı
/// ya da dekont bağı taşıyan satıra hesap yazılmaz (eşleştiricinin kilidi): kararın alanları kalır.
/// (3) Açıklaması silinmiş hareketin önerisi hesaplanmaz (tasarım §3, §12): dekonta bağlıysa <c>ClosedByReceipt</c>, bağın alanları
/// kalır; değilse <c>Unmatched</c> ve gölgeden kalan öneri boşalır (decline kuralı: öneri, katman, güven, kanıt, IBAN desteği;
/// silinen metnin izi kalmaz). Satırı olmayan hareketin satırı öneri yok olarak doğar.
/// (4) <b>Önceden dekonta bağlanmış <c>None</c> satır</b> (tasarım §3; bağ bayrak kapalıyken ya da sink düşmüşken onay
/// bağdaştırmasıyla kurulmuş) §4.4'ün doğrulama kuralıyla değerlendirilir
/// (<see cref="PaymentMatchReconciler.ExistingLinkVerifiedAsync"/>: durum <c>ConfirmedByHuman</c>, dekontun gönderen adı
/// açıklamada ya da dekont yönetici elle eşlemesine iliştirilmiş, yani hareketin en yeni elle eşleme ya da kaldırma denetimi elle
/// eşleme; bağdaştırıcı kararlı satıra yalnız aynı müşterinin dekontunu iliştirir, Karar 12). Bağ doğrulanmışsa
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
/// <c>DetailsJson</c> <c>{expectations:[{id, version, remaining}],
/// requested, receiptPaymentId, gapId}</c>: <c>requested</c> tek uygun beklentinin havaleye eşit olmayan kalanı
/// (<c>AmountMismatch</c> metninin X'i); <c>receiptPaymentId</c> ve <c>gapId</c> dekont adayı ve onu tutan gap ((4)'te çözülen dekont,
/// (6)'da bağlanmayan planın dekontu: doğrulanmamış ya da yöneticinin bağ kaldırdığı harekette; <c>Unmatched</c> yeniden
/// değerlendirmesinde gap planının dekontu, doğrulanmasına bakılmadan: plan yalnız koşul 8'in girdisidir, bağ kurulmaz; o yolda plan
/// bugün hep boştur, aşağıda), öbür dallarda boş. Olay ve satır ham açıklama, ad ve IBAN taşımaz (§2.6, §12).</para>
/// <para><b><c>Unmatched → Awaiting</c> ayrı yoldan, kilit gevşemez (tasarım §3 "Geçişler"; Karar 15).</b> Karar katmanı kilidi
/// <c>Unmatched</c>'ı da kapsar: eşleştirici, bağdaştırıcı ve taramanın 2. aşaması ona dokunmaz, <c>Decision ≠ None</c> denetimi
/// "None ya da Unmatched" diye gevşetilmez. IBAN hafızası değişince eşleşmeyen havaleyi <see cref="ReevaluateUnmatchedAsync"/>
/// yeniden değerlendirir; tetik taramanın 3. aşaması (<see cref="BankMatchSweepJob"/>, saatlik) ve bağ öğreten "Evet" (S3b).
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
/// </summary>
public sealed class BankPaymentDecisionService(
    LicenseDbContext db,
    PaymentMatchReconciler reconciler,
    PaymentExpectationReader expectations,
    BankPaymentTraces traces,
    IOptions<BankOptions> bank,
    IOptions<SalesSyncOptions> sales,
    ILogger<BankPaymentDecisionService> log)
{
    /// <summary>Eşleştiricinin kullanıcı adsız ortak IBAN kanıtının öneki (<c>iban-memory-shared:{n}</c>).</summary>
    private const string SharedIbanEvidencePrefix = "iban-memory-shared:";

    /// <summary>Eşleştiricinin kullanıcı adı ile IBAN çelişkisi kanıtının öneki (<c>conflict:username=…,iban-memory</c>).</summary>
    private const string ConflictEvidencePrefix = "conflict:";

    /// <summary>Kanıt sütununun uzunluğu; <see cref="PaymentMatcher.Apply"/> da bu sınırda keser.</summary>
    private const int EvidenceMaxLength = 500;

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
                    : await ShadowAsync(fresh, status.State, ct);
            },
            decide: fresh => DecideAsync(fresh, surface, ct),
            gaveUp: BankEvaluationOutcome.GaveUp,
            conflicted: (fresh, ex, final) =>
            {
                // Mesaj DEĞİL yalnız tür adı: istisna iletisi değer taşıyabilir (§12).
                if (final)
                    log.LogWarning("Havale değerlendirmesi: hareket {TransactionId} iki denemede de eşzamanlı bir yazıyla çakıştı "
                        + "({ErrorType}); hiçbir şey yazılmadı, telafi taraması (bank-match-sweep) yeniden dener",
                        fresh.Id, ex.GetType().Name);
                else
                    log.LogInformation("Havale değerlendirmesi: hareket {TransactionId} kaydı eşzamanlı bir yazıyla çakıştı "
                        + "({ErrorType}); taze okumayla bir kez yeniden deneniyor", fresh.Id, ex.GetType().Name);
            },
            ct);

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
                return status.State == BankQuestionState.Enabled ? null : false;
            },
            decide: fresh => ReaskAsync(fresh, surface, ct),
            gaveUp: false,
            conflicted: (fresh, ex, final) =>
            {
                // Karşı yazan bir KVKK silmesiyse silinen müşteri eşleştiricinin önbelleğinde aday kalmasın
                // (PaymentMatchReconciler.ReevaluateUndecidedAsync'in kuralı).
                reconciler.Matcher.ForgetCandidates(fresh.LicenseId);
                // Mesaj DEĞİL yalnız tür adı: istisna iletisi değer taşıyabilir (§12).
                if (final)
                    log.LogWarning("Eşleşmeyen havalenin yeniden değerlendirmesi: hareket {TransactionId} iki denemede de "
                        + "eşzamanlı bir yazıyla çakıştı ({ErrorType}); hiçbir şey yazılmadı, sonraki tarama yeniden dener",
                        fresh.Id, ex.GetType().Name);
                else
                    log.LogInformation("Eşleşmeyen havalenin yeniden değerlendirmesi: hareket {TransactionId} kaydı eşzamanlı "
                        + "bir yazıyla çakıştı ({ErrorType}); taze okumayla bir kez yeniden deneniyor", fresh.Id, ex.GetType().Name);
            },
            ct);

    /// <summary>Karar yazımının ortak iskeleti (sınıf özeti, "Tek kayıt, işlem ve paylaşımlı kilit" ve "Bir kez yeniden deneme, temiz
    /// izleyiciyle"; Karar 2-3): <see cref="EvaluateAsync"/> ve <see cref="ReevaluateUnmatchedAsync"/> bunun üzerinden yazar. Her
    /// denemede hareket taze okunur ve hâl kapısından geçer; ilişkisel sağlayıcıda açık işlemde ve lisansın karar kilidi paylaşımlı
    /// alınarak deneme yalnız izleyiciye yazar, kayıt (tek SaveChanges) ve commit buradadır. Yeniden denenebilir hatada
    /// (<see cref="IsRetryable"/>) izleyici boşaltılır ve bir kez yeniden denenir; ikinci başarısızlıkta hiçbir şey yazılmamıştır.
    /// Başka her hata izleyici boşaltılıp çağırana çıkar.</summary>
    /// <param name="transactionId">Hareket.</param>
    /// <param name="missing">Hareket yoksa (saklama işi ya da gölge sıfırlaması sildi) dönen sonuç.</param>
    /// <param name="gate">Hâl kapısı, taze harekette ve işlemden önce: işlemsiz dönülecek sonuç (gölge yol, <c>enabled</c> olmayan
    /// lisans) ya da karar yoluna girilecekse null.</param>
    /// <param name="decide">Bir deneme: yalnız izleyiciye yazar.</param>
    /// <param name="gaveUp">İki denemede de çakıştıysa dönen sonuç.</param>
    /// <param name="conflicted">Her çakışmada, izleyici boşaltıldıktan sonra (taze hareket, hata, son deneme mi): log ve önbellek.
    /// Log yalnız hareket Id'si ve hata türünü taşır (§12).</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    private async Task<T> InDecisionTransactionAsync<T>(Guid transactionId, T missing, Func<BankTransaction, Task<T?>> gate,
        Func<BankTransaction, Task<T>> decide, T gaveUp, Action<BankTransaction, Exception, bool> conflicted, CancellationToken ct)
        where T : struct
    {
        for (var attempt = 1; ; attempt++)
        {
            var fresh = await db.BankTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == transactionId, ct);
            if (fresh is null) return missing;
            if (await gate(fresh) is { } bypass) return bypass;

            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                if (transaction is not null) await BankDecisionAppLock.AcquireSharedAsync(db, fresh.LicenseId, ct);
                var result = await decide(fresh);
                await db.SaveChangesAsync(ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
                return result;
            }
            catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                conflicted(fresh, ex, attempt == 2);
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

    /// <summary>"Hayır" denmiş ya da onayı geri alınmış hareketlerin olayları (tasarım §3: reddedilen müşteri yeniden sorulmaz; ayrım
    /// olaylardan okunur, ayrı sütun yok). Birleştirilebilir sorgu: <see cref="ReevaluateUnmatchedAsync"/> ve taramanın 3. aşamasının
    /// seçimi aynı kuralla okur ((LicenseId, TxId) indeksli).</summary>
    internal static IQueryable<BankDecisionEvent> RefusalEvents(LicenseDbContext db) =>
        db.BankDecisionEvents.Where(e => e.Action == BankDecisionActions.Declined || e.Action == BankDecisionActions.Reverted);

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
        // None satırı yeniden değerlendirir (kill switch'te sayfadan kaldırılan bağ, ya da sink düşmüşken onay işinin bağladığı satırdan
        // kaldırılan bağ). Bağ kurulmaz, gap açık kalır, IBAN öğretilmez; dekont doğrulanmamış kolla aynı sonuçla sorulur, koşul 8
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
        if (receipt.Status != PaymentStatus.Approved || receipt.BankTransactionId is not null || receipt.Amount != tx.Amount
            || receipt.PaidAt < tx.OccurredAt - PaymentMatchReconciler.CandidateWindow
            || receipt.PaidAt > tx.OccurredAt + PaymentMatchReconciler.CandidateWindow)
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

    /// <summary>Tek kayıtta yeniden denenebilir hata (Karar 3): jeton, tekil indeks, 547 ya da karar kilidi zaman aşımı.</summary>
    private static bool IsRetryable(Exception ex) =>
        ex is DbUpdateConcurrencyException or BankDecisionBusyException
            or DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 or 547 } };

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

    /// <summary><c>Evaluated</c> ve <c>Reevaluated</c> olaylarının <c>DetailsJson</c>'ı: yalnız Id, sürüm ve tutar (§2.6). Adlar küçük
    /// harfle başlar.</summary>
    private sealed record EvaluationDetails(
        IReadOnlyList<EvaluationDetails.Pick> Expectations,
        decimal? Requested,
        Guid? ReceiptPaymentId,
        Guid? GapId)
    {
        public sealed record Pick(Guid Id, int Version, decimal Remaining);
    }
}
