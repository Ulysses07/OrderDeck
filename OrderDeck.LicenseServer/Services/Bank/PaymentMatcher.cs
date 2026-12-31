using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Eşleştiricinin bir hareket için hesabı (<see cref="PaymentMatcher.ComputeAsync"/>; sınıf özeti, "Hesap ve kayıt"). Öneri, katman,
/// güven, kanıt, durum ve IBAN desteği satıra yazılır (<see cref="PaymentMatcher.Apply"/>); kişi, dışlama nedeni, IBAN kümesi ve adaylar
/// karar katmanının girdisidir, satıra yazılmaz.
/// </summary>
/// <param name="ProposedWpfCustomerId">Önerilen asıl kayıt; öneri yoksa null.</param>
/// <param name="ProposedPersonKey">Önerinin kişisi (<see cref="PaymentPersonKey.ForCanonical"/>; sınıf özeti, "Kişi"); öneri yoksa
/// null.</param>
/// <param name="Evidence">Kanıt; yeniden değerlendirme eki dahil, kesilmemiş (<see cref="PaymentMatcher.Apply"/> keser).</param>
/// <param name="Exclusion">Dışlama nedeni (kanıttaki <c>excluded:{neden}</c>); dışlanmamış harekette null.</param>
/// <param name="IbanPersonCount">IBAN kümesinin kişi sayısı: özetin sayılan bağlarının toplandığı kişiler (sınıf özeti, "IBAN kümesi";
/// tasarım §5.1 koşul 3). Dışlanan harekette 0.</param>
/// <param name="ProposedPersonHasBankConfirm">Önerinin kişisinin bu IBAN'daki sayılan bağlarından en az birinin kaynağı
/// <see cref="IbanMemorySource.BankConfirm"/> (koşul 3); öneri yoksa yanlış.</param>
/// <param name="Candidates">Aday kişiler, her biri bir asıl kaydıyla (<see cref="PaymentMatcher.CandidatePersonsAsync"/>'in listesi,
/// aynı geçişten).</param>
public sealed record MatchComputation(Guid? ProposedWpfCustomerId, string? ProposedPersonKey, PaymentMatchLayer Layer, decimal Confidence,
    string Evidence, PaymentMatchStatus Status, bool SupportedByIbanMemory, string? Exclusion, int IbanPersonCount,
    bool ProposedPersonHasBankConfirm, IReadOnlyList<Guid> Candidates);

/// <summary>
/// Gölge eşleştirme (spec §6). Yalnız <see cref="PaymentMatch"/> yazar; Payment'a dokunmaz.
/// Katmanlar: (1) açıklamada kullanıcı adı — tek kişi 0.90; (2) IBAN hafızası 0.85; ikisi aynı kişiyi
/// gösterirse 0.98; çelişirse öneri yok; (3) ad benzerliği yalnız 0.50 (17.09 kararı: tutar ayırt edici değil).
/// Belirsizlik (birden çok kişi) her zaman "öneri yok" — gölge modda yanlış öneri ucuz ama ölçümü kirletir.
/// <para>Aday yalnız aynı lisansın silinmemiş (<c>PurgedAt == null</c>) müşterisidir; IBAN hafızası da ancak böyle
/// bir müşteriyi gösteriyorsa sayılır. Aday listesi (anahtar + token'lar + kişi) örnek başına lisans başına BİR kez okunup
/// hesaplanır — eşleştirici scoped'dur (sink'in bir çekim koşusu boyunca açık alt kapsamı, bir tarama koşusu ya da bir
/// istek), partideki her hareket için müşteri tablosu yeniden okunmaz.</para>
/// <para><b>Kişi (tasarım §2 "Kişi", §2.4; S2b).</b> Katmanlar satır değil kişi sayar. Kişi, aynı <c>GroupId</c>'yi paylaşan
/// asıl kayıtlardır: ham değer ordinal karşılaştırılır (kırpma ve harf katlaması yok), boş ya da yalnız boşluk gruplanmamıştır
/// (<see cref="PersonMembership.IsGrouped"/>); anahtar <see cref="PaymentPersonKey.ForCanonical"/>, aday sorgusunun okuduğu
/// <c>GroupId</c>'den. Aynı kişinin IG ve TT satırı belirsizlik, kullanıcı adının bir satırı ile IBAN'ın öbür satırı çelişki
/// üretmez. Kanıttaki sayılar (<c>ambiguous:{n}</c>, <c>ambiguous-name:{n}</c>) kişi sayısıdır. Kişi bir asıl kaydıyla önerilir:
/// kullanıcı adında vuran satır, kişinin birden çok satırı vurduysa vurulanlardan bu IBAN'daki bağı en yeni olan (kişinin aynı özette
/// birden çok çifti olabilir; S3b planı Karar 3), hiçbiri bağlı değilse en küçük Id; yalnız IBAN'da kişinin son doğrulaması en yeni
/// bağının asıl kaydı (eşitlikte küçük Id); ad katmanında en küçük Id. "En küçük"
/// Id'nin "N" biçiminin ordinal karşılaştırmasıdır ve bellekte yapılır, SQL'de sıralanmaz (uniqueidentifier sırası
/// <see cref="Guid.CompareTo(Guid)"/>'nunkinden farklıdır); kanıttaki
/// kullanıcı adı anahtarı önerilen satırınkidir. Her yazım satıra <see cref="PersonLevelVersion"/> yazar
/// (<see cref="PaymentMatch.MatcherVersion"/>): dışlama, belirsizlik ve yeniden değerlendirme dahil; sürüm satırın son hesabının
/// üreticisidir, boş sürüm satır düzeyi eşleştiricinin (S2b öncesi) satırıdır. <see cref="PaymentMatch.SupportedByIbanMemory"/>'yi
/// de eşleştirici yazar: öneri kişisi IBAN hafızasında (0.98 ve 0.85). İki müşteri Id'sinin aynı kişi olduğunu
/// <see cref="SamePersonAsync"/> aynı aday kuralıyla söyler (önbellek boşsa yalnız iki satırı okur).</para>
/// <para><b>IBAN kümesi (tasarım §2.4, §2.5; S2b).</b> IBAN katmanı tek bağ değil kişi kümesi okur: <c>(LicenseId, IbanHash)</c>'in
/// bütün bağları (sırasız tek satır okuması yok). Her bağ <see cref="CustomerIdResolver.ChainOfAsync"/> ile asıl kayda çözülür; zinciri
/// geçici ya da silinmiş kopyadan geçen ya da aday olmayan bir kayda (silinmiş, başka lisansın, adım sınırında kalan) varan bağ
/// sayılmaz (silinmiş kopya tasarım §2.5'tir; geçici kopya S2b planı Karar 7'dir: göç telefon kanıtını sınayamaz, bağ kanıtsız
/// kişinin havalesinden öğrenilmiş olabilir). Sayım kuralı tek yerdedir (<see cref="IbanBondPersons"/>; S3b planı Karar 3): gölge
/// öğrenmenin çelişkisi ve "Evet"in kişi sayımı da onu kullanır; varışın kişisi bu geçişin aday listesinden okunur. Kişi başına son
/// doğrulaması (<c>LastConfirmedAt ?? CreatedAt</c>) en yeni bağın asıl kaydı alınır, kişiler de buna göre
/// sıralanır (en yeni önde, eşitlikte "N" ordinal artan; bellekte). Kullanıcı adının kişisi kümedeyse öneri odur (0.98; küme birden çok
/// kişi olsa da, küme büyüklüğü kanıta girmez), değilse çelişki; kullanıcı adı yokken tek kişilik küme 0.85, birden çok kişilik küme
/// öneri üretmez (<c>iban-memory-shared:{n}</c>, kişi sayısı). Hangi kişi olduğu tahmin edilmez: adaylar
/// <see cref="CandidatePersonsAsync"/>'tedir. Dar tekil indeks <c>(LicenseId, IbanHash)</c> S3b göçüyle (<c>BankSharedIbanS3b</c>)
/// düştü: bir özete birden çok satırın ve kişinin çifti yazılır (gölge öğrenme aynı kişinin öbür satırına, "Evet" başka kişiye de;
/// <see cref="PaymentMatchReconciler"/>).</para>
/// <para><b>Para birimi (tasarım §3).</b> Para birimi TL/TRY olmayan hareket müşteri havalesi sayılmaz: yön, sıfır tutar ve
/// dışlanan koddan sonra dışlanır, kanıtı <c>excluded:currency</c> (<see cref="CurrencyExclusion"/>). Değer
/// (<see cref="BankTransaction.Currency"/>) <see cref="ObifinClient"/>'tan kırpılmış ama harfi normalleştirilmemiş gelir, boşu
/// "TL" yapılır; çekim işi sütun sınırına (3 karakter) keser. Kural bu yüzden kırpar ve harfe bakmaz (<see cref="IsTryCurrency"/>);
/// boş değer (başka bir yoldan) dışlanır. Prod'daki dağılım merge'den önce ölçülür (S2b Görev 14, sorgu (1)): TL/TRY dışında bir
/// yazım çıkarsa kural tahminle değil ona göre genişletilir. <see cref="IsExcluded"/>'ın K-6 tüketicileri de (kaldırmada geri
/// sarma, hesap reddi, <c>PaymentMatchReconciler.RemainingConfirmationsAsync</c>) TL dışı hareketi doğrulama saymaz: S2b'den önce
/// böyle bir harekette işaretlenmiş doğrulama artık kalan sayılmaz, kaldırılırsa da bağın süresi geri sarılmaz. Payı merge öncesi
/// sorgu (1)'dedir; 0'dan büyükse sahip karar verir.</para>
/// <para><see cref="BankHasher"/> istemez: hash'ler harekette ve hafızada hazır saklı. Hasher anahtar yokken kurulamaz;
/// eşleştirici dekont onay yolundan da çözülecek ve orayı hiçbir koşulda düşürmemeli.</para>
/// <para>Kanıt (<see cref="PaymentMatch.Evidence"/>; hareketin açıklamasıyla birlikte silinir, bkz.
/// <see cref="BankDataRetentionJob"/>) yalnız katman adı ve kullanıcı adı anahtarı
/// taşır; ham açıklama, IBAN, VKN, hash ya da müşterinin adı yazılmaz. Ad kişisel veridir ve kanıta hiç girmez; ad
/// katmanı yalnız eşleşen token sayısını yazar ("name:2"), ad gerekirse önerilen müşteriden okunur — silinmişse orada
/// da yoktur. Kullanıcı adı anahtarı taşıyan kanıtı KVKK silmesi (ShopperPurgeService) boşaltır. Çekimden sonra IBAN hafızası
/// değişince yeniden hesaplanan satırın kanıtı <see cref="ReevaluationEvidenceSuffix"/> eki taşır (<see cref="ReevaluateAsync"/>).</para>
/// <para>Kapsamının scoped DbContext'inde koşar: sink'in kendi alt kapsamı (çekim işinin bağlamı DEĞİL), tarama işinin
/// kapsamı, dekont onayı sonrası bağdaştırma işi (<see cref="PaymentMatchReconcileJob"/>) ya da admin isteği. Kapsamı
/// başkasıyla paylaşabileceği için kaydedemediği öneriyi izlemede bırakmaz, yoksa kapsamın sonraki her SaveChanges'i onu
/// yeniden dener (bkz. <see cref="SaveAsync"/>).</para>
/// <para><b>Hesap ve kayıt (S3a).</b> Hesap (<see cref="ComputeAsync"/>) kayıttan ayrıdır: satırı okumaz, izleyiciye dokunmaz,
/// kaydetmez, insan kararı ve karar katmanı kilidine bakmaz. Sonucu (<see cref="MatchComputation"/>) satıra yazılanların yanında karar
/// katmanının girdilerini de taşır: önerinin kişisi, dışlama nedeni, IBAN kümesinin kişi sayısı, önerinin kişisinin
/// <see cref="IbanMemorySource.BankConfirm"/> bağı (tasarım §5.1 koşul 3) ve adaylar (<see cref="CandidatePersonsAsync"/> aynı geçişin
/// adaylarıdır). <see cref="Apply"/> hesabı satıra yazar. Gölge yolu (<see cref="MatchAsync"/>, <see cref="ReevaluateAsync"/>) satır,
/// kilit, hesap, yazım ve kayıttır; davranışı aynıdır. Hesap/kayıt ayrımı karar katmanı içindir (S3a planı Görev 10-11): değerlendirme
/// hesabı, gap planını ve kararı tek SaveChanges'te yazar; gölge yolu aynı kalır.</para>
/// <para><b>Karar katmanı kilidi (tasarım §2.4).</b> <see cref="PaymentMatch.Decision"/> ≠ None satır insan kararı gibi yeniden
/// hesaplanmaz (sink, tarama, yeniden değerlendirme): önerisi yayıncının önündeki sorudur. Kilidin öbür yerleri
/// <see cref="PaymentMatchReconciler"/> (sınıf özeti, "Karar katmanı kilidi") ve <see cref="BankMatchSweepJob"/>'tadır. S2b'de prod'da
/// böyle satır yoktur (okuyucu önce); tasarım §3'ün <c>Unmatched → Awaiting</c> yeniden değerlendirmesi S3a'da ayrı yoldan gelir.</para>
/// <para><b>Eşzamanlılık.</b> <see cref="PaymentMatch.UpdatedAt"/> jetondur. Satır okunduktan sonra değiştiyse (arada
/// verilen insan kararı, karar katmanına giriş ya da eşzamanlı bir yeniden hesap) kayıt reddedilir; satır taze okunur ve hesap BİR
/// kez yeniden yapılır: taze satır insan kararıysa ya da karar katmanındaysa dokunulmadan döner. İkinci çakışma çağırana çıkar.
/// Yeniden değerlendirme (<see cref="ReevaluateAsync"/>) ilk çakışmayı çağırana bırakır: çağıran hareketi taze okuyup kendisi yeniden
/// dener.</para>
/// </summary>
public sealed class PaymentMatcher
{
    public const decimal UsernameConfidence = 0.90m;
    public const decimal IbanConfidence = 0.85m;
    public const decimal BothConfidence = 0.98m;
    public const decimal NameConfidence = 0.50m;

    /// <summary>Bundan kısa kullanıcı adı anahtarı aday sayılmaz. Boş anahtar (yalnız emoji, Latin dışı yazı ya da
    /// noktalama) her açıklamanın "içinde" bulunurdu; NFKD sembolleri kısa ASCII'ye iner ("№"→"no", "™"→"tm",
    /// "①"→"1") ve açıklamadaki genel token'lara çarpar.</summary>
    private const int MinKeyLength = 3;

    /// <summary>Bu uzunluktan itibaren anahtar bitişik/ayrık yazım farkıyla da bulunur ("burakyildiz" ↔
    /// "BURAK YILDIZ"), ama yalnız açıklama token sınırında: bkz. <see cref="ContainsJoinedTokens"/>.</summary>
    private const int SubstringMinLength = 6;
    private const int ExactOnlyMaxLength = 3;

    /// <summary>Banka açıklamalarında hemen her harekette geçen kalıp kelimeler (normalize biçimde). Kullanıcı adı
    /// yalnız bunlardan (ve rakamdan) oluşuyorsa katman 1'e girmez: bkz. <see cref="Candidate.UsernameUsable"/>.
    /// Gerçek açıklamalar görüldükçe genişletilir.</summary>
    private static readonly HashSet<string> BoilerplateTokens = new(StringComparer.Ordinal)
    {
        "havale", "eft", "fast", "gelen", "giden", "gonderen", "gonderilen", "odeme", "aciklama",
        "ref", "sorgu", "iban", "tl", "try", "banka", "bankasi", "sube", "subesi", "merkez",
    };

    private readonly LicenseDbContext _db;
    private readonly HashSet<string> _excludedCodes;
    private readonly ILogger<PaymentMatcher> _log;
    private readonly Dictionary<Guid, IReadOnlyList<Candidate>> _candidates = [];

    public PaymentMatcher(LicenseDbContext db, IOptions<BankOptions> opt, ILogger<PaymentMatcher> log)
    {
        _db = db; _log = log;
        // Binder varsayılan ["CCP"]'nin sonuna ekler, liste tekrar taşıyabilir: küme olarak tutulur.
        _excludedCodes = opt.Value.ExcludedTransactionCodes
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Yeniden değerlendirmenin (<see cref="ReevaluateAsync"/>) kanıta eklediği ek: öneri çekim anında değil, sonradan
    /// (IBAN hafızası değişince) üretildi. Faz 2 ölçümü (<see cref="PaymentMatchMetrics"/>) bu ekli satırların dekont kararlarını
    /// eşiğin örnekleminden ayırır. ';' ile başlar: KVKK silmesinin kullanıcı adı araması (anahtardan sonra son, ';' ya da ',')
    /// bozulmaz.</summary>
    public const string ReevaluationEvidenceSuffix = ";reeval";

    /// <summary>Para birimi TL/TRY olmayan hareketin dışlama nedeni (kanıt <c>excluded:currency</c>; sınıf özeti, "Para birimi").</summary>
    public const string CurrencyExclusion = "currency";

    /// <summary>Kişi düzeyi eşleştiricinin sürümü (<see cref="PaymentMatch.MatcherVersion"/>; sınıf özeti, "Kişi"). Boş sürüm satır
    /// düzeyi eşleştiricinin (S2b öncesi) satırıdır.</summary>
    public const int PersonLevelVersion = 2;

    /// <summary>Bir havalenin en çok aday kişisi (tasarım §2.4; <see cref="CandidatePersonsAsync"/>).</summary>
    public const int MaxCandidatePersons = 5;

    public async Task<PaymentMatch> MatchAsync(BankTransaction tx, CancellationToken ct)
    {
        try
        {
            return await MatchOnceAsync(tx, null, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // SaveAsync satırı DB'deki haliyle tazeledi; insan kararıysa MatchOnceAsync onu dokunmadan döner.
            _log.LogInformation("Gölge eşleştirme: hareket={BankTransactionId} önerisi okunduktan sonra değişti; taze satırla "
                + "yeniden hesaplanıyor", tx.Id);
            return await MatchOnceAsync(tx, null, ct);
        }
    }

    /// <summary><see cref="MatchAsync"/>'in aynısı (aynı katmanlar, aynı insan kararı ve karar katmanı kilidi, aynı jeton), yalnız kanıta
    /// <see cref="ReevaluationEvidenceSuffix"/> eklenir ve çakışma (DbUpdateConcurrencyException) yeniden denenmeden çağırana
    /// çıkar: satır SaveAsync'te DB'deki haliyle tazelenmiş olur. Çekimden sonra IBAN hafızası değişince var olan kararsız satırı
    /// yeniden hesaplamak için (<c>PaymentMatchReconciler.ReevaluateUndecidedAsync</c>). Çağıran hareketi yeniden denemeden önce
    /// taze okur: karşı yazan bir KVKK silmesiyse açıklama gitmiştir, bayat hareketle yeniden hesap silinmiş metinden türeyen kanıtı
    /// geri yazardı. Dışlama kararı hafızadan bağımsızdır, eki almaz.</summary>
    public Task<PaymentMatch> ReevaluateAsync(BankTransaction tx, CancellationToken ct) => MatchOnceAsync(tx, ReevaluationEvidenceSuffix, ct);

    /// <summary>Lisansın önbellekteki aday listesini atar (sınıf özeti): sonraki hesap müşterileri DB'den yeniden okur. Yeniden
    /// değerlendirme çakışmadan sonra çağırır; karşı yazan bir KVKK silmesiyse silinen müşteri önbellekte aday kalmasın.</summary>
    public void ForgetCandidates(Guid licenseId) => _candidates.Remove(licenseId);

    /// <summary>Hareketin hesabı (sınıf özeti, "Hesap ve kayıt"): <see cref="MatchAsync"/>'in katmanları, aynı kanıt biçimleri,
    /// adaylar, IBAN kümesinin kişi sayısı ve önerinin kişisinin <c>BankConfirm</c> bağı. Satırı okumaz, izleyiciye dokunmaz, kaydetmez;
    /// insan kararı ve karar katmanı kilidine bakmaz, onlar çağıranındır. <paramref name="evidenceSuffix"/> dışlanmamış hareketin kanıtının
    /// sonuna eklenir (<see cref="ReevaluationEvidenceSuffix"/>); dışlama kararı hafızadan bağımsızdır, eki almaz.</summary>
    public async Task<MatchComputation> ComputeAsync(BankTransaction tx, string? evidenceSuffix, CancellationToken ct)
    {
        // Çekim işi giden ve sıfır tutarlı hareketi buraya vermez; yine de gelirse öneri üretilmez. Dışlanan harekette aday da yok.
        var exclusion = ExclusionReason(tx);
        if (exclusion is not null)
            return new MatchComputation(null, null, PaymentMatchLayer.None, 0m, $"excluded:{exclusion}", PaymentMatchStatus.NoProposal,
                SupportedByIbanMemory: false, Exclusion: exclusion, IbanPersonCount: 0, ProposedPersonHasBankConfirm: false, Candidates: []);
        // Buradan sonraki her sonuç IBAN hafızasının o anki haline bağlı olabilir: yeniden değerlendirmede ek alır.
        var suffix = evidenceSuffix ?? "";

        var candidates = await CandidatesAsync(tx.LicenseId, ct);
        var text = BankTextNormalizer.Tokenize(tx.Description);

        // Katman 1 — kullanıcı adı.
        var byUsername = UsernameHits(candidates, text.Tokens);

        // Katman 2 — IBAN hafızası: özetin bütün bağlarının kişi kümesi (sınıf özeti, "IBAN kümesi").
        var ibanPersons = await IbanPersonsAsync(tx, candidates, ct);

        // Katmanlar satır değil kişi sayar (sınıf özeti, "Kişi"); kanıttaki sayı kişi sayısıdır. Adaylar aynı geçişten: kullanıcı adı
        // birden çok kişiye düşünce yok (CandidatePersonsAsync).
        var usernamePersons = PersonCount(byUsername);
        IReadOnlyList<Guid> people = usernamePersons > 1 ? [] : CandidateRows(byUsername, ibanPersons);
        MatchComputation WithoutProposal(string evidence) => new(null, null, PaymentMatchLayer.None, 0m, evidence + suffix,
            PaymentMatchStatus.NoProposal, SupportedByIbanMemory: false, Exclusion: null, ibanPersons.Count,
            ProposedPersonHasBankConfirm: false, people);
        MatchComputation WithProposal(Guid rowId, string personKey, PaymentMatchLayer layer, decimal confidence, string evidence,
            bool supportedByIban) => new(rowId, personKey, layer, confidence, evidence + suffix, PaymentMatchStatus.Proposed,
            supportedByIban, Exclusion: null, ibanPersons.Count,
            ibanPersons.Any(p => p.PersonKey == personKey && p.HasBankConfirm), people);

        if (usernamePersons > 1) return WithoutProposal($"ambiguous:{usernamePersons}");
        if (usernamePersons == 1)
        {
            var ibanInPerson = ibanPersons.Any(p => p.PersonKey == byUsername[0].PersonKey);
            var row = UsernameRow(byUsername, ibanPersons);
            var key = row.Key;
            // Kanıttaki kullanıcı adı biçimleri KVKK silmesinde tam anahtarla aranır (ShopperPurgeService.EvidenceNamesKey, 3b'nin
            // iki araması): anahtardan sonra son, ';' ya da ','. Biçim değişirse orası da değişir. Yeniden değerlendirme eki ';' ile
            // başlar. Önerili biçimin anahtarı önerilen satırınkidir: 3b'nin yazım düzeltmesi işareti kişiye bağlı satıra bakmaz.
            if (ibanPersons.Count > 0 && !ibanInPerson) return WithoutProposal($"conflict:username={key},iban-memory");
            // Küme birden çok kişi olsa da kullanıcı adının kişisi içindeyse öneri odur; küme büyüklüğü kanıta girmez.
            return WithProposal(row.Id, row.PersonKey, PaymentMatchLayer.UsernameInDescription,
                ibanInPerson ? BothConfidence : UsernameConfidence, ibanInPerson ? $"username={key};iban-memory" : $"username={key}",
                supportedByIban: ibanInPerson);
        }
        if (ibanPersons.Count == 1)
            return WithProposal(ibanPersons[0].RowId, ibanPersons[0].PersonKey, PaymentMatchLayer.IbanMemory, IbanConfidence, "iban-memory",
                supportedByIban: true);
        // Hangi kişi olduğu tahmin edilmez (tasarım §2.4): adaylar CandidatePersonsAsync'te. Kanıt "iban-memory" alt dizesini taşır:
        // tarama (2. aşama) bağ silinince satırı yeniden yakalar.
        if (ibanPersons.Count > 1) return WithoutProposal($"iban-memory-shared:{ibanPersons.Count}");

        // Katman 3 — ad benzerliği (yalnız öneri).
        var nameHits = candidates
            .Where(c => c.NameTokens.Count >= 2 && ContainsSequence(text.Tokens, c.NameTokens))
            .ToList();
        var namePersons = PersonCount(nameHits);
        if (namePersons == 1)
        {
            // Ad kanıta yazılmaz (kişisel veri, silme yolunun dışında kalırdı): yalnız eşleşen token sayısı.
            var row = SmallestId(nameHits);
            return WithProposal(row.Id, row.PersonKey, PaymentMatchLayer.NameAmount, NameConfidence, $"name:{row.NameTokens.Count}",
                supportedByIban: false);
        }
        return WithoutProposal(namePersons > 1 ? $"ambiguous-name:{namePersons}" : "no-signal");
    }

    /// <summary>İki müşteri Id'si aynı kişi mi (sınıf özeti, "Kişi"): aynı Id, ya da ikisi de lisansın adayı ve kişi anahtarları
    /// ordinal eşit. Aday olmayan Id'de (silinmiş, kopya, başka lisansın ya da bilinmeyen Id) kişi okunmaz, karşılaştırma satır
    /// düzeyidir. Kişi düzeyi (<see cref="PersonLevelVersion"/>) önerinin dekontun müşterisiyle karşılaştırılması içindir
    /// (bağdaştırıcı, S2b Görev 7). Önbellek doluysa eşleştirmenin gördüğü aday listesi kullanılır; boşsa yalnız iki satır, aday
    /// sorgusunun süzgeciyle okunur ve önbellek doldurulmaz. Onay bağdaştırma işi ve elle eşleme her ödemede yeni kapsamda koşar ve
    /// eşleşme satırı varsa eşleştiriciyi çağırmaz: iki Id için lisansın bütün müşterilerini okuyup belirteçlemezler.</summary>
    public async Task<bool> SamePersonAsync(Guid licenseId, Guid a, Guid b, CancellationToken ct)
    {
        if (a == b) return true;
        var persons = _candidates.TryGetValue(licenseId, out var cached)
            ? cached.Where(c => c.Id == a || c.Id == b).ToDictionary(c => c.Id, c => c.PersonKey)
            : (await _db.WpfCustomerProjections.AsNoTracking()
                    .Where(c => c.LicenseId == licenseId && c.PurgedAt == null && (c.Id == a || c.Id == b))
                    .Select(c => new { c.Id, c.GroupId }).ToListAsync(ct))
                .ToDictionary(c => c.Id, c => PaymentPersonKey.ForCanonical(c.Id, c.GroupId));
        return persons.TryGetValue(a, out var personA) && persons.TryGetValue(b, out var personB)
            && string.Equals(personA, personB, StringComparison.Ordinal);
    }

    /// <summary>Havalenin aday kişileri, her biri bir asıl kaydıyla (tasarım §2.4; sınıf özeti, "IBAN kümesi"): önce kullanıcı adının
    /// kişisinin satırı (öneri satırıyla aynı kural), sonra IBAN kümesindeki öbür kişiler kümenin sırasıyla; en çok
    /// <see cref="MaxCandidatePersons"/>. Dışlanan harekette ve kullanıcı adı birden çok kişiye düşünce boş (§3 <c>Unmatched</c>).
    /// Saklanmaz, okunurken hesaplanır: <see cref="ComputeAsync"/>'in adaylarıdır (aynı geçiş, sınıf özeti "Hesap ve kayıt").</summary>
    public async Task<IReadOnlyList<Guid>> CandidatePersonsAsync(BankTransaction tx, CancellationToken ct)
        => (await ComputeAsync(tx, null, ct)).Candidates;

    /// <summary>Hareket müşteri havalesi sayılmaz mı: giden, sıfır tutarlı, işlem kodu
    /// <see cref="BankOptions.ExcludedTransactionCodes"/>'ta (POS tahsilatı vb.) ya da para birimi TL/TRY değil (sınıf özeti,
    /// "Para birimi"). Eşleştirici ona öneri üretmez; bağdaştırıcı da onu dekontun adayı saymaz. Karar hareketin kendi
    /// alanlarından verilir, kanıttan değil (kanıt saklama süresinde boşaltılır).</summary>
    public bool IsExcluded(BankTransaction tx) => ExclusionReason(tx) is not null;

    /// <summary>Dışlama nedeni (kanıta yazılır) ya da null. Yön, sıfır tutar ve kod para biriminden önce sınanır.</summary>
    private string? ExclusionReason(BankTransaction tx)
    {
        var code = (tx.TransactionCode ?? "").Trim();
        return tx.Direction != BankTransactionDirection.Incoming ? "direction"
            : tx.Amount == 0 ? "zero"
            : _excludedCodes.Contains(code) ? code
            : !IsTryCurrency(tx.Currency) ? CurrencyExclusion
            : null;
    }

    /// <summary>Para birimi TL/TRY mi: kırpılmış değer "TL" ya da "TRY", harf duyarsız (sınıf özeti, "Para birimi").</summary>
    internal static bool IsTryCurrency(string? currency)
    {
        var value = (currency ?? "").Trim();
        return string.Equals(value, "TL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "TRY", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Gölge yolunun tek hesabı (sınıf özeti, "Hesap ve kayıt"): satır, kilit, hesap, yazım, kayıt.</summary>
    private async Task<PaymentMatch> MatchOnceAsync(BankTransaction tx, string? evidenceSuffix, CancellationToken ct)
    {
        var match = await _db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == tx.Id, ct)
            ?? new PaymentMatch { Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, CreatedAt = DateTimeOffset.UtcNow };
        // İnsan kararı bağlanmış satır yeniden hesaplanmaz; karar katmanındaki satır da (sınıf özeti, "Karar katmanı kilidi").
        if (match.Status is PaymentMatchStatus.ConfirmedByHuman or PaymentMatchStatus.Contradicted or PaymentMatchStatus.ManualOnly
            || match.Decision != PaymentMatchDecision.None)
            return match;
        Apply(match, await ComputeAsync(tx, evidenceSuffix, ct));
        return await SaveAsync(match, ct);
    }

    /// <summary>Satırların düştüğü kişi sayısı (<see cref="Candidate.PersonKey"/>, ordinal).</summary>
    private static int PersonCount(IEnumerable<Candidate> rows) => rows.Select(c => c.PersonKey).Distinct(StringComparer.Ordinal).Count();

    /// <summary>Id'si "N" biçiminde ordinal en küçük satır (sınıf özeti, "Kişi"). Bellekte sıralanır: SQL Server'ın
    /// uniqueidentifier sırası <see cref="Guid.CompareTo(Guid)"/>'nunkinden farklıdır.</summary>
    private static Candidate SmallestId(IEnumerable<Candidate> rows) => rows.MinBy(c => c.Id.ToString("N"), StringComparer.Ordinal)!;

    /// <summary>Katman 1: açıklamada kullanıcı adı geçen aday satırlar (kişi sayımı çağıranda).</summary>
    private static List<Candidate> UsernameHits(IReadOnlyList<Candidate> candidates, IReadOnlyList<string> tokens)
    {
        var pieces = Pieces(tokens);
        var hits = new List<Candidate>();
        foreach (var c in candidates)
        {
            if (!c.UsernameUsable) continue;
            var exactToken = tokens.Contains(c.Key);
            var hit = c.Key.Length <= ExactOnlyMaxLength
                ? exactToken
                : exactToken || ContainsAlignedSequence(pieces, c.KeyTokens)
                    || (c.Key.Length >= SubstringMinLength && ContainsJoinedTokens(tokens, c.Key));
            if (hit) hits.Add(c);
        }
        return hits;
    }

    /// <summary>Kullanıcı adının (tek) kişisinin öneri satırı (sınıf özeti, "Kişi"; S3b planı Karar 3): vurulan satırlardan kişinin
    /// bu IBAN'daki bağı en yeni olan (<see cref="IbanPerson.BondedRows"/>'un sırası), hiçbiri bağlı değilse en küçük Id. Yalnız kişinin
    /// en yeni bağının satırına bakılsaydı, o satır vurulmadığında bağlı bir vurulan satır varken en küçük Id önerilirdi.</summary>
    private static Candidate UsernameRow(List<Candidate> byUsername, IReadOnlyList<IbanPerson> ibanPersons)
    {
        var person = ibanPersons.FirstOrDefault(p => p.PersonKey == byUsername[0].PersonKey);
        var bonded = person?.BondedRows.Select(id => byUsername.FirstOrDefault(c => c.Id == id)).FirstOrDefault(c => c is not null);
        return bonded ?? SmallestId(byUsername);
    }

    /// <summary>Aday kişilerin satırları (<see cref="CandidatePersonsAsync"/>): kullanıcı adının (tek) kişisinin öneri satırı, sonra
    /// IBAN kümesinin öbür kişileri kümenin sırasıyla; en çok <see cref="MaxCandidatePersons"/>. Kullanıcı adı birden çok kişiye düşünce
    /// çağıran boş verir.</summary>
    private static List<Guid> CandidateRows(List<Candidate> byUsername, IReadOnlyList<IbanPerson> ibanPersons)
    {
        var result = new List<Guid>();
        string? usernamePerson = null;
        if (byUsername.Count > 0)
        {
            usernamePerson = byUsername[0].PersonKey;
            result.Add(UsernameRow(byUsername, ibanPersons).Id);
        }
        result.AddRange(ibanPersons.Where(p => p.PersonKey != usernamePerson).Select(p => p.RowId));
        return result.Take(MaxCandidatePersons).ToList();
    }

    /// <summary>IBAN kümesinin bir kişisi: kişi anahtarı, son doğrulaması en yeni bağının asıl kaydı ve o an, sayılan bağlarından en az
    /// birinin kaynağı <see cref="IbanMemorySource.BankConfirm"/> mı (tasarım §5.1 koşul 3) ve bu IBAN'a bağlı asıl kayıtları (bağı en
    /// yeni önde, eşitlikte "N" ordinal artan; kullanıcı adının öneri satırı, <see cref="UsernameRow"/>).</summary>
    private sealed record IbanPerson(string PersonKey, Guid RowId, DateTimeOffset LastConfirmed, bool HasBankConfirm,
        IReadOnlyList<Guid> BondedRows);

    /// <summary>Katman 2, IBAN kümesi (sınıf özeti, "IBAN kümesi"): sayılan bağlar <see cref="IbanBondPersons"/>'ın kuralıyla (geçici ya
    /// da silinmiş kopyadan geçen ve aday olmayan kayda varan bağ sayılmaz), varışın kişisi bu geçişin aday listesinden. Kişi başına son
    /// doğrulaması en yeni bağın asıl kaydı; kişiler son doğrulaması en yeni önde, eşitlikte asıl kaydın "N"i ordinal artan. Sıralama
    /// bellekte; sorguda ORDER BY yok. Bağın kaynağı (<see cref="CustomerIbanMemory.LearnedFrom"/>) da okunur: kişinin sayılan
    /// bağlarından biri <c>BankConfirm</c> mı (sayılmayan bağın kaynağı sayılmaz).</summary>
    private async Task<IReadOnlyList<IbanPerson>> IbanPersonsAsync(BankTransaction tx, IReadOnlyList<Candidate> candidates,
        CancellationToken ct)
    {
        if (tx.CounterpartyIbanHash is null) return [];
        var bonds = await IbanBondPersons.ReadAsync(_db, tx.LicenseId, tx.CounterpartyIbanHash,
            id => candidates.FirstOrDefault(c => c.Id == id)?.PersonKey, ct);
        return bonds.GroupBy(b => b.PersonKey, StringComparer.Ordinal)
            .Select(person =>
            {
                var newestFirst = person.OrderByDescending(b => b.Confirmed).ThenBy(b => b.Canonical.ToString("N"), StringComparer.Ordinal)
                    .ToList();
                return new IbanPerson(person.Key, newestFirst[0].Canonical, newestFirst[0].Confirmed,
                    person.Any(b => b.LearnedFrom == IbanMemorySource.BankConfirm), newestFirst.Select(b => b.Canonical).Distinct().ToList());
            })
            .OrderByDescending(p => p.LastConfirmed).ThenBy(p => p.RowId.ToString("N"), StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Müşterinin eşleştirme biçimi: bitişik anahtar ("aysegul34"), harf/rakam sınırında bölünmüş parçaları
    /// ("ayse","gul","34"), ad token'ları ve kişisi (<see cref="PaymentPersonKey.ForCanonical"/>; sınıf özeti, "Kişi").</summary>
    private sealed record Candidate(Guid Id, string Key, IReadOnlyList<string> KeyTokens, IReadOnlyList<string> NameTokens,
        string PersonKey)
    {
        /// <summary>Katman 1'e girer mi: anahtar en az <see cref="MinKeyLength"/> uzun VE en az bir parçası banka
        /// kalıbı olmayan harf dizisi. Harfsiz anahtar açıklamadaki tutar/tarih/referansa taşar: Tokenize noktalamada
        /// böler ("1.234,56" → 1,234,56; "12.03.2026" → 12,03,2026), bitişik token kuralı parçaları yeniden birleştirir
        /// ("123456", "12032026"), kısa olanı tam token olarak bulunur ("2026", "1000"). Yalnız kalıp kelimeli anahtar
        /// ("havale", "gelen_havale", "fast1000") lisansın hemen her hareketine çarpar. Tek böyle müşteri ilgili her
        /// hareketi yanlış öneriye, gerçek müşteri de eşleşince belirsizliğe (öneri yok) çevirirdi. Müşteri aday
        /// listesinde kalır: IBAN hafızası onu yine gösterir.</summary>
        public bool UsernameUsable { get; } = Key.Length >= MinKeyLength
            && KeyTokens.Any(t => t.Any(char.IsAsciiLetter) && !BoilerplateTokens.Contains(t));
    }

    private async Task<IReadOnlyList<Candidate>> CandidatesAsync(Guid licenseId, CancellationToken ct)
    {
        if (_candidates.TryGetValue(licenseId, out var cached)) return cached;
        var rows = await _db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.LicenseId == licenseId && c.PurgedAt == null)
            .Select(c => new { c.Id, c.Username, c.FullName, c.DisplayName, c.GroupId }).ToListAsync(ct);
        // Gerçek ad yoksa (form adı girilmemiş müşteri — masaüstünün R3-02 yedeği
        // kalkınca FullName boş kalır) ad katmanı takma adla (DisplayName) dener.
        var list = rows.Select(r => new Candidate(r.Id, BankTextNormalizer.UsernameKey(r.Username),
            BankTextNormalizer.UsernameTokens(r.Username),
            BankTextNormalizer.Tokenize(string.IsNullOrWhiteSpace(r.FullName) ? r.DisplayName : r.FullName).Tokens,
            PaymentPersonKey.ForCanonical(r.Id, r.GroupId))).ToList();
        _candidates[licenseId] = list;
        return list;
    }

    /// <summary>Açıklama parçası: token harf/rakam sınırında bölünür; asıl token'ın başı/sonu olup olmadığı tutulur.</summary>
    private readonly record struct Piece(string Text, bool StartsToken, bool EndsToken);

    /// <summary>Açıklama token'larını kullanıcı adıyla AYNI kuralla böler (<see cref="BankTextNormalizer.UsernameTokens"/>):
    /// Tokenize "1a"yı bölmez, kullanıcı adı parçaları ise "1","a" olur — iki taraf aynı biçimde karşılaştırılmalı.</summary>
    private static List<Piece> Pieces(IReadOnlyList<string> tokens)
    {
        var pieces = new List<Piece>(tokens.Count);
        foreach (var token in tokens)
        {
            var parts = BankTextNormalizer.UsernameTokens(token);
            for (var i = 0; i < parts.Count; i++) pieces.Add(new Piece(parts[i], i == 0, i == parts.Count - 1));
        }
        return pieces;
    }

    /// <summary>Parça dizisi eşleşmesi yalnız asıl token sınırında başlar ve biter: "ali34x" içinde "ali","34"
    /// bulunmaz — "ali34x" başka bir kullanıcı adıdır.</summary>
    private static bool ContainsAlignedSequence(List<Piece> haystack, IReadOnlyList<string> needle)
    {
        if (needle.Count == 0 || haystack.Count < needle.Count) return false;
        for (var i = 0; i + needle.Count <= haystack.Count; i++)
        {
            if (!haystack[i].StartsToken || !haystack[i + needle.Count - 1].EndsToken) continue;
            var ok = true;
            for (var j = 0; j < needle.Count; j++) if (haystack[i + j].Text != needle[j]) { ok = false; break; }
            if (ok) return true;
        }
        return false;
    }

    /// <summary>Bitişik/ayrık yazım: anahtar, açıklamadaki ardışık TAM token'ların birleşimi olmalı — eşleşme bir
    /// token'ın başında başlar, bir token'ın sonunda biter. "burak yildiz" de "burakyildiz" de "burakyildiz"i bulur;
    /// sınırsız alt dize ise iki komşu kelimeye yayılır ya da rakama taşardı: "aygul senol" içinde "gulsen",
    /// "ali canpolat" içinde "alican", "kaya 1234" içinde "kaya12", "99123456" içinde "123456".</summary>
    private static bool ContainsJoinedTokens(IReadOnlyList<string> tokens, string key)
    {
        for (var start = 0; start < tokens.Count; start++)
        {
            var length = 0;
            for (var end = start; end < tokens.Count; end++)
            {
                var token = tokens[end];
                if (length + token.Length > key.Length
                    || string.CompareOrdinal(key, length, token, 0, token.Length) != 0)
                    break;
                length += token.Length;
                if (length == key.Length) return true;
            }
        }
        return false;
    }

    private static bool ContainsSequence(IReadOnlyList<string> haystack, IReadOnlyList<string> needle)
    {
        if (needle.Count == 0 || haystack.Count < needle.Count) return false;
        for (var i = 0; i + needle.Count <= haystack.Count; i++)
        {
            var ok = true;
            for (var j = 0; j < needle.Count; j++) if (haystack[i + j] != needle[j]) { ok = false; break; }
            if (ok) return true;
        }
        return false;
    }

    /// <summary>Hesabı (<see cref="ComputeAsync"/>) satıra yazar: öneri, katman, güven, kanıt (500 karaktere kesilir), durum, IBAN
    /// desteği (<see cref="PaymentMatch.SupportedByIbanMemory"/>: öneri kişisi IBAN hafızasında) ve jetonun anı; her yazım sürümü de
    /// yazar (sınıf özeti, "Kişi"). Karar alanlarına, dekonta ve insan kararına dokunmaz, kaydetmez (sınıf özeti, "Hesap ve
    /// kayıt").</summary>
    public static void Apply(PaymentMatch m, MatchComputation c)
    {
        m.ProposedWpfCustomerId = c.ProposedWpfCustomerId; m.Layer = c.Layer; m.Confidence = c.Confidence;
        m.Evidence = c.Evidence.Length > 500 ? c.Evidence[..500] : c.Evidence; m.Status = c.Status;
        m.SupportedByIbanMemory = c.SupportedByIbanMemory; m.MatcherVersion = PersonLevelVersion; m.UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Kaydeder; başarısız kayıt izlemede iz bırakmaz. Eşleştiricinin kapsamı paylaşılabilir: öneri
    /// Added/Modified kalsaydı kapsamın sonraki her SaveChanges'i (partinin kalan hareketleri, bağdaştırıcının kendi
    /// yazısı) onu yeniden dener ve düşerdi. Yeni satır, hareket başına tek öneri indeksinde eşzamanlı bir çağrıya
    /// yenildiyse kazananın satırı döner: iki çağıran tek satırda buluşur. Var olan satır okunduktan sonra değiştiyse
    /// (jeton) satır DB'deki haliyle tazelenir ve çakışma <see cref="MatchAsync"/>'e (yeniden değerlendirmede çağırana) çıkar.</summary>
    private async Task<PaymentMatch> SaveAsync(PaymentMatch m, CancellationToken ct)
    {
        var added = _db.Entry(m).State == EntityState.Detached;
        if (added) _db.PaymentMatches.Add(m);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (added)
        {
            _db.Entry(m).State = EntityState.Detached;
            var winner = await _db.PaymentMatches.FirstOrDefaultAsync(x => x.BankTransactionId == m.BankTransactionId, ct);
            if (winner is null) throw;
            _log.LogInformation("Gölge eşleştirme: hareket={BankTransactionId} önerisini eşzamanlı başka bir çağrı yazdı; o satır geçerli",
                m.BankTransactionId);
            return winner;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Tazelenen satır izleyicide DB'deki gibi Unchanged kalır (satır silindiyse ayrılır): bekleyen yazı yok.
            // Tazeleme de düşerse okunduğu hale döner.
            var entry = _db.Entry(m);
            try
            {
                await entry.ReloadAsync(ct);
            }
            catch
            {
                Revert(entry);
                throw;
            }
            throw;
        }
        catch
        {
            var entry = _db.Entry(m);
            if (added) entry.State = EntityState.Detached;
            else Revert(entry);
            throw;
        }
        _log.LogDebug("Gölge eşleştirme: hareket={BankTransactionId} durum={Status} katman={Layer} güven={Confidence}",
            m.BankTransactionId, m.Status, m.Layer, m.Confidence);
        return m;
    }

    /// <summary>Okunduğu hale döner: izlenen nesne DB'deki satırla aynı kalır, sonraki SaveChanges bir şey yazmaz.</summary>
    private static void Revert(EntityEntry entry)
    {
        entry.CurrentValues.SetValues(entry.OriginalValues);
        entry.State = EntityState.Unchanged;
    }
}
