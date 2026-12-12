using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// İlgili kişinin silme talebinde banka verisinin ortak kuralları (KVKK K-7). KVKK silmesi (ShopperPurgeService) ve IBAN ile
/// banka veri talebi aracı (BankSubjectRequestService) aynı kuralları kullanır. Yeniden uygulanabilir (idempotent); kaydetmez.
/// <para>Hareket: açıklama, gönderen adı ve ham kayıt silinir; tutar, tarih, kısaltılmış IBAN ve tanıma kodu kalır (özetin
/// silinmesi avukat kararı). Eşleşme: kişinin müşteri kimliği ve gerekçe metni silinir; satır ölçüm kaydı olarak kalır, ölçüm
/// sonucu durumdan okunur (<see cref="PaymentMatchMetrics"/>). Silinen bağın özetinden gelen hareketin satırında (kararsız ya da
/// kararlı) IBAN'dan türeyen öneri de gider (<see cref="IbanDerivedProposal"/>): kişi düzeyi eşleştirici bağı kişinin öbür satırına ve
/// kopyadaki bağı asıl kayda sayar, kimlik kuralı o öneriyi bulmaz. Karar katmanındaki satırda da (madde 11, S3a): soru kalır,
/// önerisiz sorulur (<see cref="AskWithoutProposal"/>); kimlik kuralının karar satırında ve izi yalnız kanıtta olan önerisiz soruda da
/// (S4 planı Karar 6). Elle eşleme denetimi: satır kalır, müşteriyi gösteren ayrıntı silinir
/// (<see cref="ManualMatchAudits"/>).</para>
/// <para>IBAN'dan türeyen öneri kuralını bir kararın IBAN izini saran yollar da kullanır (<see cref="RewoundBondProposalsAsync"/>; son
/// inceleme bulguları B3, C1 ve C2): havale kararının geri alınması, dekont bağının kaldırılması, "Evet"in ya da "Bu dekontun
/// havalesi"nin elle kararı ezmesi ve yönetici sayfasında eşlemeyi kaldırma. Kararla silinen bağın özetinden gelen öbür satırların
/// önerisi aynı kuralla boşalır; çağrı karar servisinde izi saran ilkelin içindedir, yol onu atlayamaz. Yönetici kaldırması kuralı
/// yalnız karar katmanındaki satırlara uygular; kararsız (<c>None</c>) satır bugünkü yolda kalır (kayıttan sonraki yeniden hesap
/// yalnız penceresindekini alır, pencere dışındakine ne o ne bu kural dokunur). Yalnız önerili satırlara uygulanır: önerisiz satırın
/// IBAN'dan türeyen kanıtı ve soruda ondan doğan neden kalır.</para>
/// </summary>
public static class BankSubjectScrub
{
    // İmha kaydı hedefleri (KVKK Ö-13): aynı sütunun imhası her silme yolunda tek hedef adıyla yazılır — dış özet, geri yükleme
    // prosedürü ve avukat paketi hedefe göre gruplar. KVKK silmesi ve banka veri talebi aracı bunları ortak kullanır.
    /// <summary>Silinen IBAN bağı (satır).</summary>
    public const string IbanMemoryTarget = "CustomerIbanMemories";
    /// <summary>Boşaltılan hareket metni (<see cref="Transaction"/>).</summary>
    public const string TransactionTextTarget = "BankTransactions.Description+CounterpartyName+RawJson";
    /// <summary>Kişiye bağlı eşleşme satırında müşteri kimliği ve kanıt (<see cref="MatchForCustomer"/>); IBAN'dan türeyen önerisi
    /// boşalan satır da (<see cref="IbanDerivedProposal"/>).</summary>
    public const string LinkedMatchTarget = "PaymentMatches.WpfCustomerId+Evidence";
    /// <summary>Kişiye bağlı olmayan eşleşme satırında yalnız kanıt (<see cref="MatchEvidence"/>; önerisiz satırın IBAN'dan
    /// türeyen kanıtı da, <see cref="IbanDerivedProposal"/>).</summary>
    public const string MatchEvidenceTarget = "PaymentMatches.Evidence";
    /// <summary>Karar olayının kişi alanı (<see cref="DecisionEvent"/>; eylem <c>Nulled</c>, olay kalır; S4 planı Karar 7).</summary>
    public const string DecisionEventCustomerTarget = "BankDecisionEvents.WpfCustomerId";
    /// <summary>Silinen IBAN durumu satırı (<see cref="BankIbanState"/>; eylem <c>Deleted</c>; S4 planı Karar 1 b).</summary>
    public const string IbanStateTarget = "BankIbanStates";

    /// <summary>Eşleştiricinin IBAN hafızasından gelen kanıt biçimlerinin ortak alt dizesi (<c>iban-memory</c>,
    /// <c>username={anahtar};iban-memory</c>, <c>conflict:username={anahtar},iban-memory</c>, <c>iban-memory-shared:{n}</c>):
    /// telafi taramasının 2. aşamasıyla aynı sözleşme. Biçim değişirse burası da değişir.</summary>
    private const string IbanMemoryEvidence = "iban-memory";

    /// <summary>Kaydedildiğinde bir şey silecek mi: açıklama, gönderen adı ya da ham kayıt hâlâ dolu. Saklama kuralının çoktan
    /// boşalttığı hareket "silindi" diye sayılmaz.</summary>
    public static bool HasText(BankTransaction tx) => tx.Description is not null || tx.CounterpartyName is not null || tx.RawJson is not null;

    public static void Transaction(BankTransaction tx, DateTimeOffset now)
    {
        tx.Description = null;
        tx.CounterpartyName = null;
        tx.RawJson = null;
        tx.DescriptionPurgedAt ??= now;
    }

    /// <summary>Satır <paramref name="wpfCustomerId"/>'ye bağlı mı (öneri ya da gerçek müşteri).</summary>
    public static bool References(PaymentMatch match, Guid wpfCustomerId)
        => match.ProposedWpfCustomerId == wpfCustomerId || match.ActualWpfCustomerId == wpfCustomerId;

    /// <summary>Kanıt her durumda silinir; kimlikler yalnız <paramref name="wpfCustomerId"/>'ye eşitse. Satır o müşteriye bağlı
    /// değilse <see cref="MatchEvidence"/> ile aynıdır: kişinin birden çok müşteri kimliği için sırayla çağrılabilir.
    /// <para>Kimlik kuralının karar satırı (S4 planı Karar 6; madde 11'in eşi, S3a planı Karar 11): öneri boşalan satır soruysa
    /// (<see cref="PaymentMatchDecision.Awaiting"/>) soru kalır, önerisiz sorulur (<see cref="AskWithoutProposal"/>: nedenler önerisiz
    /// alt kümeye iner, revizyon kayıtta bir kez artar, karar kalır). Öbür kollar (kararsız öneri, kararlı satır, elle eşleme +
    /// öneri, gerçek müşteri) değişmez.</para></summary>
    /// <param name="db">Satırı izleyen bağlam: revizyonun özgün değeri oradan (<see cref="AskWithoutProposal"/>).</param>
    public static void MatchForCustomer(LicenseDbContext db, PaymentMatch match, Guid wpfCustomerId, DateTimeOffset now)
    {
        match.Evidence = null;
        if (match.ProposedWpfCustomerId == wpfCustomerId)
        {
            match.ProposedWpfCustomerId = null;
            if (match.Status == PaymentMatchStatus.Proposed)
            {
                // Kararsız öneri kişiyle birlikte gider: satır tutarlı "öneri yok" durumuna iner. IBAN desteği de öneri alanıdır
                // (eşleştirici öneri yokken hep false yazar); eşleştiricinin sürümü kalır, silme yeniden hesap değildir.
                match.Status = PaymentMatchStatus.NoProposal;
                match.Layer = PaymentMatchLayer.None;
                match.Confidence = 0m;
                match.SupportedByIbanMemory = false;
            }
            else if (match.Status == PaymentMatchStatus.ManualOnly)
            {
                // Öneriden farklı müşteriye elle verilmiş karar ölçümde çelişki sayılıyordu (ManualOnly + öneri). Öneri silinince
                // sonuç kaybolmasın: Classify ikisini aynı sayar.
                match.Status = PaymentMatchStatus.Contradicted;
            }
            // Karar 6: soru önerisi silinen kişiyle gider, soru kalır (madde 11'in eşi). IBAN talebi müşteriyi silmez: bayat ekrandan
            // bu öneriye verilecek "Evet"in tek sınaması revizyondur.
            AskWithoutProposal(db, match);
        }
        if (match.ActualWpfCustomerId == wpfCustomerId)
        {
            match.ActualWpfCustomerId = null;
            // Kararın doğruladığı IBAN bağı kişinin IBAN hafızasıyla birlikte silinir; işaret artık hiçbir bağa ait değildir
            // (kararı boşaltan yol işareti de boşaltır, Görev 10 kuralı). Durum, dekont bağı ve karar anı ölçüm için kalır.
            // Karar anı bağdaştırıcının karar kilididir (PaymentMatchReconciler): müşterisi boşalan karar başka bir kişinin
            // dekontuna aday olmaz, elle eşleme de önce kaldırma ister.
            match.IbanConfirmedAt = null;
        }
        match.UpdatedAt = now;
    }

    public static void MatchEvidence(PaymentMatch match, DateTimeOffset now)
    {
        match.Evidence = null;
        match.UpdatedAt = now;
    }

    /// <summary>
    /// Madde 11 (sahip kararı 30.11.2026, tasarım §16-11; S3a planı Karar 11; S4 planı Karar 6): önerisi ya da IBAN izi silinen soru
    /// kalır, önerisiz sorulur. Yalnız soruda (<see cref="PaymentMatchDecision.Awaiting"/>): sorma nedenleri tasarım §5.1'in önerisiz
    /// alt kümesine iner (eski nedenlerden yalnız <see cref="BankAskReason.ReceiptOtherCustomer"/> ve
    /// <see cref="BankAskReason.TooOld"/> kalır: öneriden ve kanıttan doğanlar onlarla gider, dekont ve yaş IBAN'dan doğmaz; boş küme
    /// null), <see cref="PaymentMatch.DecisionRevision"/> bir artar: bayat ekrandan silinen öneriye verilecek "Evet" 409 alır
    /// (tasarım §3). Karar kalır, olay yazılmaz; revizyon izlenen satırda yazılır, jeton kayıtta ilerler.
    /// <para><b>Kayıtta bir kez.</b> Revizyon izlenen satırın özgün değerinden (okunduğu hâl) zaten büyükse dokunmaz: kimlik kuralı
    /// (<see cref="MatchForCustomer"/>) ve öneri kuralı (<see cref="IbanDerivedProposal"/>) aynı satıra ikisi de dokunsa nedenler bir
    /// kez iner, revizyon bir kez artar. Yeniden deneme satırı tazeleyince özgün değer de tazelenir, kural ilk koşuyla aynı sonucu
    /// verir. Kaydetmez.</para>
    /// </summary>
    /// <param name="db">Satırı izleyen bağlam: revizyonun özgün değeri oradan.</param>
    public static void AskWithoutProposal(LicenseDbContext db, PaymentMatch match)
    {
        if (match.Decision != PaymentMatchDecision.Awaiting) return;
        if (match.DecisionRevision != db.Entry(match).Property(m => m.DecisionRevision).OriginalValue) return;
        match.AskReasons = BankAskReasons.Format(BankAskReasons.Parse(match.AskReasons)
            .Where(r => r is BankAskReason.ReceiptOtherCustomer or BankAskReason.TooOld));
        match.DecisionRevision++;
    }

    /// <summary>
    /// KVKK silmesinde bağı silinen IBAN özetinden gelen hareketin eşleşme satırı (S2b planı Karar 7; sahip kararı 27.11.2026).
    /// Kişi düzeyi eşleştirici bağı kişinin öbür satırına (aynı <c>GroupId</c>) ve kopyadaki bağı asıl kayda sayar: öneri bağın
    /// müşterisini değil kişinin başka bir kaydını gösterebilir, kimlik kuralı (<see cref="MatchForCustomer"/>) onu bulmaz, öneri
    /// "IBAN destekli" kalırdı. Kimlik kuralından SONRA çağrılır.
    /// <para>Karar katmanındaki satırda da (madde 11, S3a; sahip kararı 30.11.2026, tasarım §16-11; S3a planı Karar 11): soru kalır,
    /// önerisiz sorulur, yayıncı müşteriyi kendisi seçer (kimlik kuralının karar satırı da, <see cref="MatchForCustomer"/>; S4 planı
    /// Karar 6). Kol yine karar anından seçilir, karar katmanı onu yazmaz (S3a planı Karar 5): S3a'nın sorusunda boştur (kararsız
    /// kol), dekontla kapanan satırda doludur (kararlı kol).</para>
    /// <para><b>Tetik okunan hâldir</b> (S4 planı Karar 6, madde 11'in istisnası; PR #577 "Devredilenler"): satırın okunduğu hâlinde
    /// (izlenen satırın özgün değerleri) IBAN'dan türeyen iz (katman IBAN hafızası, IBAN desteği ya da kanıtta <c>iban-memory</c>)
    /// VE öneri ya da kanıt var. Kimlik kuralı (<see cref="MatchForCustomer"/>) ya da kanıt kuralı (<see cref="MatchEvidence"/>)
    /// alanları önce boşaltmış olabilir (IBAN talebinde kanıtlı her satırda; KVKK silmesinde silinen kişinin kullanıcı adı anahtarı
    /// kanıtta geçen satırda): kural yine uygulanır. Boşalmış hâlinden okunsaydı izi yalnız kanıtta olan önerisiz soru kurala girmez,
    /// kanıttan doğan neden ve revizyon kalırdı. İzleyicide sonradan dolmuş alan da sayılır. Dönen imha hedefi de okunan hâlden.
    /// Önerilen müşteri özetin silinmeden kalan bir bağının müşterisi değilse:</para>
    /// <list type="bullet">
    /// <item>Kararsız satırda (karar anı boş) öneri boşalır: <see cref="MatchForCustomer"/>'ın kararsız öneri kolunun eşi (öneri
    /// yok, katman yok, güven 0, IBAN desteği yok), kanıt da.</item>
    /// <item>Kararlı satırda (karar anı dolu) yalnız öneri, IBAN desteği ve kanıt boşalır; gerçek müşteri, durum, katman, güven,
    /// karar anı, dekont bağı ve IBAN doğrulama işareti kalır. Kararın müşterisi bu ya da önceki bir KVKK silmesiyle boşalmış
    /// olabilir (karar kalmayınca bu öneri havaleyi kişiye bağlayan tek iz olurdu) ya da silinmeyen bir müşteri olabilir (kişinin
    /// öbür satırı ya da başka bir kişi: öneri yine silinen bağın izidir). Ölçüm silmeden önceki gibidir: durumdan, katmandan ve
    /// gerçek müşteriden okunur (<see cref="PaymentMatchMetrics"/>); öneriden farklı müşteriye elle verilmiş karar (elle eşleme +
    /// öneri) çelişkiye çevrilir, ölçüm ikisini aynı sayar. Tek istisna kanıtın
    /// <see cref="PaymentMatcher.ReevaluationEvidenceSuffix"/> ekidir: kanıtla gider, sonradan üretilmiş önerinin dekont kararı
    /// Faz 2 örneklemine geçer. Saklamanın 4. adımı (<see cref="BankDataRetentionJob"/>) açıklaması silinmiş hareketin kanıtını
    /// bir sonraki koşuda boşaltıp aynı hâle getirirdi (IBAN talebinde kimlik kuralı kanıtı zaten boşaltır): kural en çok zamanı
    /// öne çeker, son hâl aynıdır. <see cref="MatchForCustomer"/>'ın kararlı kolunun eşi.</item>
    /// </list>
    /// <para>Kural uygulandıysa ve satır soruysa (<see cref="PaymentMatchDecision.Awaiting"/>) soru önerisiz sorulur
    /// (<see cref="AskWithoutProposal"/>): nedenler tasarım §5.1'in önerisiz alt kümesine iner (kanıttan doğan
    /// <see cref="BankAskReason.IbanShared"/> ve <see cref="BankAskReason.IbanOtherCustomer"/> da gider), revizyon bir artar: bayat
    /// ekrandan silinen bağın türettiği öneriye verilecek "Evet" 409 alır (tasarım §3). Kimlik kuralı aynı satıra önce yazmış olsa da
    /// kayıtta bir kez (revizyonun özgün değeri); yeniden deneme satırı tazeleyince ilk koşuyla aynı. Commit'ten sonraki yeniden
    /// uygulama tetiklemez (okunan hâlde öneri ve kanıt boş). Karar kalır, olay yazılmaz. Öbür kararlarda (eşleşmeyen, kapatılmış,
    /// dekontla kapanan) nedenler, revizyon ve gerekçe kalır.</para>
    /// Sürüm kalır: silme yeniden hesap değildir. Okunan hâlde öneri ve kanıtı boş satıra yazılmaz. Kalan bağ kişi düzeyinde
    /// karşılaştırılır (S3b planı Karar 22; dar tekil <c>(LicenseId, IbanHash)</c> S3b'nin göçüyle düştü, özetin silinmeden kalan
    /// bağı olabilir): çağıran kalan bağların kişilerinin üye kümesini verir (<see cref="IbanDerivedProposalsAsync"/>), öneri o
    /// kişilerden birinin kaydına (kişinin öbür satırı, olağan kopyadaki bağın asıl kaydı) gidiyorsa kalır: eşleştirici aynı bağla
    /// aynı öneriyi yeniden üretirdi. Gerçek müşterisi dolu satırda karar anı da doludur: kararsız kol yalnız karar anı boş satıra
    /// uygulanır. Yeniden uygulanabilir.
    /// </summary>
    /// <param name="db">Satırı izleyen bağlam: satırın okunduğu hâli (özgün değerler) oradan.</param>
    /// <param name="remainingBondCustomers">Satırın hareketinin özetinin silinmeden kalan bağlarının kişilerinin üyeleri; boş:
    /// kalan bağ yok (IBAN talebi özetin bütün bağlarını siler).</param>
    /// <returns>Satıra yazdıysa imha kaydının hedefi: öneri boşaldıysa <see cref="LinkedMatchTarget"/>, yalnız kanıt boşaldıysa
    /// <see cref="MatchEvidenceTarget"/>; dokunmadıysa null.</returns>
    public static string? IbanDerivedProposal(LicenseDbContext db, PaymentMatch match,
        IReadOnlyCollection<Guid> remainingBondCustomers, DateTimeOffset now)
    {
        // Okunan hâl: izlenen satırın özgün değerleri (kimlik ya da kanıt kuralı alanları önce boşaltmış olabilir). İzleyicide
        // sonradan dolmuş alan da sayılır: bugünkü yol (öneri ya da kanıt şu an dolu) daralmaz.
        var entry = db.Entry(match);
        var evidenceAsRead = entry.Property(m => m.Evidence).OriginalValue ?? match.Evidence;
        var proposedAsRead = entry.Property(m => m.ProposedWpfCustomerId).OriginalValue ?? match.ProposedWpfCustomerId;
        var ibanTrace = entry.Property(m => m.Layer).OriginalValue == PaymentMatchLayer.IbanMemory
            || match.Layer == PaymentMatchLayer.IbanMemory
            || entry.Property(m => m.SupportedByIbanMemory).OriginalValue || match.SupportedByIbanMemory
            || evidenceAsRead?.Contains(IbanMemoryEvidence, StringComparison.Ordinal) == true;
        if (!ibanTrace) return null;
        if (match.ProposedWpfCustomerId is { } proposed && remainingBondCustomers.Contains(proposed)) return null;
        // Hedef okunan hâlden: öneri okunduysa kimlik ve kanıt kaydı, yalnız kanıt okunduysa kanıt kaydı. Satır kimlik kuralının
        // sayımında da varsa çağıran onu bir kez sayar.
        var target = proposedAsRead is not null ? LinkedMatchTarget
            : evidenceAsRead is not null ? MatchEvidenceTarget
            : null;
        if (target is null) return null;
        if (match.DecidedAt is null)
        {
            if (match.Status == PaymentMatchStatus.Proposed) match.Status = PaymentMatchStatus.NoProposal;
            match.Layer = PaymentMatchLayer.None;
            match.Confidence = 0m;
        }
        else if (match.ProposedWpfCustomerId is not null && match.Status == PaymentMatchStatus.ManualOnly)
        {
            // Classify elle eşleme + öneriyi çelişki sayar: öneri silinince sonuç kaybolmasın (MatchForCustomer'daki gibi).
            match.Status = PaymentMatchStatus.Contradicted;
        }
        match.ProposedWpfCustomerId = null;
        match.SupportedByIbanMemory = false;
        match.Evidence = null;
        // Madde 11: soru önerisiz kalır (nedenler iner, revizyon artar), kimlik kuralı önce yazmış olsa da kayıtta bir kez.
        // Commit'ten sonraki yeniden uygulama buraya gelmez: okunan hâlde öneri ve kanıt boş (yukarıda döndü).
        AskWithoutProposal(db, match);
        match.UpdatedAt = now;
        return target;
    }

    /// <summary>
    /// <see cref="IbanDerivedProposal"/>'ı silinen bağların (<paramref name="deletedBonds"/>: silinmek üzere işaretli ya da arada
    /// silinmiş olabilir, yalnız lisansı, özeti ve kimliği okunur) özetlerinden gelen hareketlerin eşleşme satırlarına uygular.
    /// Satırlar izlenerek okunur; izlenen satır izleyicideki değeriyle döner (kimlik çözümlemesi), kural onu çağıranın öbür
    /// kurallarından SONRAki haliyle, tetiğini (iz, öneri, kanıt) okunduğu hâliyle görür. Bekleyen yazısı olmayan izlenen satır da DB'den tazelenmez:
    /// yeniden deneyen çağıran onu önce ayırır. Kaydetmez. Yazılan satırları ve imha kaydı hedeflerini döner. KVKK silmesi
    /// (ShopperPurgeService) kullanır.
    /// <para><b>Kalan bağ kişi düzeyinde (S3b planı Karar 22).</b> Özetin silinmeden kalan bağları eşleştiricinin sayım kuralıyla
    /// kişiye çözülür (<see cref="IbanBondPersons"/>: izlemez; silinmek üzere işaretli bağ sayılmaz, silinenler ayrıca kimlikle
    /// dışlanır): zinciri geçici ya da silinmiş kopyadan geçen ya da silinmemiş asıl kayda varmayan bağ sayılmaz. Kurala kalan
    /// kişilerin üye kümesi verilir: bağın vardığı asıl kayıt ve gruptaysa grubunun silinmemiş asıl kayıtları
    /// (<see cref="PersonMembership"/>; kişi anahtarının sınıflaması). Satır düzeyinde kalan bağ kişinin öbür satırındayken ya da
    /// olağan kopyadayken öneri fazla boşalırdı. KVKK silmesi kişinin kayıtlarına birleştirilmiş kopyalardaki bağı da arar ve
    /// siler (S4 planı Karar 8): o bağ <paramref name="deletedBonds"/>'dadır, kalan sayılmaz. Geçici kopya sınırının dışında kalan
    /// bağ (başka bir shopper'ın da aynı anahtarla beyan ettiği, silinen shopper'ın açtığı geçici kopya) silinmez; zinciri geçici
    /// kopyadan geçtiği için sayılmaz da.</para>
    /// </summary>
    public static async Task<List<(PaymentMatch Match, string Target)>> IbanDerivedProposalsAsync(LicenseDbContext db,
        IEnumerable<CustomerIbanMemory> deletedBonds, DateTimeOffset now, CancellationToken ct)
    {
        var written = new List<(PaymentMatch Match, string Target)>();
        foreach (var license in deletedBonds.GroupBy(b => b.LicenseId))
        {
            var licenseId = license.Key;
            var deletedIds = license.Select(b => b.Id).ToHashSet();
            var hashes = license.Select(b => b.IbanHash).Distinct(StringComparer.Ordinal).ToList();
            var remaining = new Dictionary<string, IReadOnlyCollection<Guid>>(StringComparer.Ordinal);
            foreach (var hash in hashes)
                remaining[hash] = await RemainingBondMembersAsync(db, licenseId, hash, deletedIds, ct);
            var rows = await (from m in db.PaymentMatches
                              join t in db.BankTransactions on m.BankTransactionId equals t.Id
                              where t.LicenseId == licenseId && t.CounterpartyIbanHash != null
                                    && hashes.Contains(t.CounterpartyIbanHash)
                              select new { Match = m, Hash = t.CounterpartyIbanHash })
                .ToListAsync(ct);
            foreach (var row in rows)
                if (IbanDerivedProposal(db, row.Match, remaining[row.Hash!], now) is { } target)
                    written.Add((row.Match, target));
        }
        return written;
    }

    /// <summary>
    /// <see cref="IbanDerivedProposal"/>'ın, bir kararın IBAN izini saran yollardaki eşi (son inceleme bulguları B3, C1 ve C2; kontrolcü
    /// kararı: tasarım §3'ün "<c>Awaiting</c> satırın önerisini değiştirmez" kuralına dördüncü istisna, ezme kollarını ve yönetici
    /// kaldırmasını da kapsar; metni <c>docs(bank)</c> işinde). Havale onayının geri alınması, dekont bağının kaldırılması, hareketi
    /// silinmiş onayın geri alınması, "Evet"in ya da "Bu dekontun havalesi"nin elle kararı başka müşteriye çevirerek ezmesi ve yönetici
    /// sayfasında eşlemeyi kaldırma kararın IBAN bağını silebilir; aynı özetten gelen öbür hareketlerin satırları önerilerini o bağdan
    /// almış olabilir ("Evet"in tetiğiyle yeniden ya da sonradan ilk kez değerlendirilen havale kişiyi "IBAN hafızası" ile, uyarısız
    /// önerir; bayat ekrandan verilecek "Evet" o kişiye yanlış bir banka ödemesi yazardı). Karar servisi bunu izi saran iki ilkelin
    /// sonunda çağırır (<c>BankPaymentDecisionService.RewindDecisionIbanAsync</c>, <c>DisputeMissingTransactionIbanAsync</c>): yol kuralı
    /// atlayamaz. Ezme kollarında çağrı yeni çift öğretilmeden önce gelir. Kalan bağ kümesi sarmadan sonra veritabanında kalan
    /// bağlardır: okuma veritabanınındır, kaydedilmemiş yeni çifti saymaz (sıra bunu belirlemez). Bu yüzden yeni müşteriyi o anda var
    /// olmayan bir bağdan öneren satırın önerisi silinmiş bir bağdan gelir ve boşalır. Yönetici kaldırması
    /// (<c>PaymentMatchReconciler.UnmatchAsync</c>) kuralı kaldırmanın kaydında, yalnız karar katmanındaki satırlara uygular
    /// (<paramref name="decisionLayerOnly"/>); kararsız (<c>None</c>) satır bugünkü yolda kalır, kural ona yazmaz (canlı veri
    /// değişmez; prod'da karar katmanı satırı yok). Bugünkü yol her kararsız satırı düzeltmez: kayıttan sonraki yeniden hesap ve
    /// telafi taramasının 2. aşaması yalnız yeniden hesap penceresindeki satırları alır
    /// (<c>PaymentMatchReconciler.ReevaluationSince</c>, kotalarıyla), pencere dışındaki kararsız satırın silinen bağdan türeyen
    /// önerisi kalır. Özetin önerili satırlarına KVKK silmesinin kuralı satır hâlleriyle uygulanır (kararsız ve kararlı kollar, soruda
    /// nedenler ve revizyon; <see cref="IbanDerivedProposalsAsync"/>'inkiler): önerilen kişi özetin silinmeden kalan bağlarının
    /// kişileri (<see cref="RemainingBondMembersAsync"/>) arasında değilse öneri boşalır, kişi hâlâ başka bir bağla destekleniyorsa
    /// kalır. Silinen bağ çağıranın izleyicisinde silinmek üzere işaretlidir: <see cref="IbanBondPersons"/> onu saymaz.
    /// Sarılan hareketin satırı (<paramref name="exceptTransactionId"/>) seçilmez: onu kararın kendi yazımı belirler. Satırlar izlenerek
    /// okunur; olay yazılmaz. Önce satırlar okunur, kalan bağlar yalnız önerili satır varsa: önerili satırı olmayan özet (karar
    /// katmanı satırı olmayan lisansta yönetici kaldırmasının her özeti) yalnız satır okumasına mal olur. Satırın lisansı da süzülür:
    /// satırı yazan her yol hareketin lisansını yazar, anlam değişmez; ama yönetici kaldırmasının okuması ancak bu koşulla
    /// <c>(LicenseId, Decision)</c> indeksinde aranabilir, karar katmanı satırı olmayan lisansta hemen boş döner. Koşul olmasaydı lisans
    /// yalnız hareket tarafında kalır (<c>CounterpartyIbanHash</c> indeksi yok), okuma lisansın bütün hareketlerini ya da bütün
    /// lisansların o indeksini tarardı. Kaydetmez: çağıranın tek SaveChanges'i kararla birlikte yazar. Yazılan satırları döner.
    /// <para><b>Önerisiz satır seçilmez.</b> KVKK'nın önerisiz kolu (önerisiz satırın IBAN'dan türeyen kanıtının boşalması) silinen
    /// kişinin izini temizler; geri almada silinecek kişi verisi yoktur, önerisiz soruda yanlış banka ödemesi tehlikesi de (yayıncı kişiyi
    /// kendisi seçer). Kol koşsaydı kalan bağların yine doğurduğu kanıtı (<c>iban-memory-shared:{n}</c>,
    /// <c>conflict:username=…,iban-memory</c>) ve ondan doğan uyarıyı (<see cref="BankAskReason.IbanShared"/>,
    /// <see cref="BankAskReason.IbanOtherCustomer"/>) da silerdi: paylaşımlı IBAN'da yanlış kişiye verilmiş "Evet"in geri alınmasında,
    /// uyarının en gerekli olduğu yerde. Satırın nedenleri özet durumuyla da çelişirdi (geri alma <c>Shared</c>'i indirmez), revizyon
    /// artışı açık ekranları boşuna 409'a düşürürdü. Bedeli: kanıtı silinen bağa dayanan önerisiz sorunun uyarısı fazla kalır (ör.
    /// <c>iban-memory-shared:{n}</c> silinen kişiyi de sayar); temkinli yön, soru yeniden değerlendirilmez (tasarım §3).</para>
    /// <para><b>Kalan pencere.</b> Satırlar RCSI'da kilitsiz okunur; kuralın yazmadığı satıra UPDATE gitmez, jetonu sınanmaz. Aynı
    /// özete eşzamanlı öneri yazan değerlendirme (yeni havalenin ilk değerlendirmesi, taramanın 3. aşaması ya da başka bir "Evet"in
    /// tetiği; geri alma gibi yalnız paylaşımlı karar kilidini alır) silinmekte olan bağı geri almanın commit'inden önce okur, satırını
    /// geri almanın okumasından sonra commit ederse geri alma o satırı izsiz (ya da hiç) görmüş olur: satır silinmiş bağın kişisini
    /// "IBAN hafızası" ile önerir. Bu satırda bayat ekran güvencesi (409 <c>stale</c>) işlemez, ekran taze ama öneri bayattır; IBAN
    /// durumunu da geri almanın commit'inden önce okuduysa <c>Disputed</c> nedeni çıkmaz (bağ kaldırma durumu hiç yazmaz). Ezme
    /// kollarında da aynı pencere var (onlar da yalnız paylaşımlı karar kilidini alır). Yönetici kaldırmasında da (karar kilidini hiç
    /// almaz) aynı pencere var; yönetici elle eşlemesi ve gölge yolu da kilitsizdir. Shopper silmesinde (KVKK) kapalıdır: silme
    /// lisansların karar kilidini özel alır ve satırları kilitten sonra okur (S4 planı Karar 2), paylaşımlı kilitle yazan değerlendirme
    /// ya önce commit eder ve silme satırını görür, ya silmenin commit'inden sonra okur. Pencere dar. Kapatmak özet başına sıralama
    /// ister (ör. geri alma ve bağ kaldırma özetin IBAN durumu satırını her zaman değişmiş işaretler, <c>ConfirmIbanState</c>'in deseni;
    /// IBAN hafızasından öneri yazan değerlendirme aynı satırı izleyip işaretler).</para>
    /// </summary>
    /// <param name="decisionLayerOnly">Yalnız karar katmanındaki satırlar (<see cref="PaymentMatch.Decision"/> ≠ <c>None</c>; süzgeç
    /// sorguda, kararsız satır okunmaz): yönetici kaldırması verir (<c>PaymentMatchReconciler.UnmatchAsync</c>), onun kararsız
    /// satırları bugünkü yolda kalır (yukarıda: yeniden hesap yalnız penceresindekini alır). Karar servisinin ilkelleri yanlış verir
    /// (kararsız satır da seçilir).</param>
    public static async Task<List<PaymentMatch>> RewoundBondProposalsAsync(LicenseDbContext db, Guid licenseId, string hash,
        Guid exceptTransactionId, DateTimeOffset now, bool decisionLayerOnly, CancellationToken ct)
    {
        // Satırın lisansı da süzülür (özet): hareketinkiyle aynıdır, ama karar katmanı süzgeci ancak bu koşulla
        // (LicenseId, Decision) indeksinde aranabilir. Gereksiz görünse de kaldırılmasın.
        var query = from m in db.PaymentMatches
                    join t in db.BankTransactions on m.BankTransactionId equals t.Id
                    where m.LicenseId == licenseId && t.LicenseId == licenseId && t.CounterpartyIbanHash == hash
                          && t.Id != exceptTransactionId
                    select m;
        // Yönetici kaldırması yalnız karar katmanına yazar (özet): süzgeç sorguda.
        if (decisionLayerOnly) query = query.Where(m => m.Decision != PaymentMatchDecision.None);
        // Önerisiz satır seçilmez (özet): KVKK'nın önerisiz kolu burada koşmaz. Öneri izlenen satırın değerinden okunur.
        var proposed = (await query.ToListAsync(ct)).Where(m => m.ProposedWpfCustomerId is not null).ToList();
        var written = new List<PaymentMatch>();
        // Kalan bağlar yalnız önerili satır varsa okunur (özet).
        if (proposed.Count == 0) return written;
        var remaining = await RemainingBondMembersAsync(db, licenseId, hash, new HashSet<Guid>(), ct);
        foreach (var row in proposed)
            if (IbanDerivedProposal(db, row, remaining, now) is not null)
                written.Add(row);
        return written;
    }

    /// <summary>Özetin silinmeden kalan bağlarının kişilerinin üyeleri (<see cref="IbanDerivedProposalsAsync"/>'in kuralı): sayılan
    /// her bağın vardığı asıl kayıt ve asıl kaydın grubunun silinmemiş asıl kayıtları. İzlemez.</summary>
    private static async Task<IReadOnlyCollection<Guid>> RemainingBondMembersAsync(LicenseDbContext db, Guid licenseId,
        string hash, IReadOnlySet<Guid> deletedIds, CancellationToken ct)
    {
        var canonicals = (await IbanBondPersons.ReadAsync(db, licenseId, hash, ct))
            .Where(b => !deletedIds.Contains(b.MemoryId))
            .Select(b => b.Canonical)
            .ToHashSet();
        if (canonicals.Count == 0) return canonicals;
        var ids = canonicals.ToList();
        var groups = await db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.LicenseId == licenseId && ids.Contains(c.Id))
            .Select(c => c.GroupId)
            .ToListAsync(ct);
        foreach (var group in groups.Where(PersonMembership.IsGrouped).Distinct(StringComparer.Ordinal))
            foreach (var member in await PersonMembership.GroupMembersAsync(db, licenseId, group!, ct))
                if (!member.Purged) canonicals.Add(member.Id);
        return canonicals;
    }

    /// <summary>Elle eşleme denetim satırının ayrıntısının imha kaydı hedefi. bank-data-cleanup'ın eski satır çevirmesi de bunu
    /// yazar: aynı sütunun imhası tek hedef adıyla gruplanır.</summary>
    public const string ManualMatchAuditTarget = "AuditLogs.Details";

    /// <summary>Elle eşleme denetim satırının (<see cref="AuditEvents.BankMatchManual"/>) müşteriyi gösteren ayrıntısı:
    /// <c>{"wpfCustomerId":"…"}</c>. Banka Eşleştirme sayfası aynı metni AuditService'le yazar (camelCase); iki taraf da testte
    /// metin olarak sabit (<c>AdminBankaEslestirmePageTests</c>, <c>ShopperPurgeServiceTests</c>).</summary>
    public static string ManualMatchAuditDetails(Guid wpfCustomerId) => JsonSerializer.Serialize(new { wpfCustomerId });

    /// <summary>Bu müşterilerden birini gösteren elle eşleme denetim satırları (KVKK Ö-14). Satır 24 ay durur ve hareketi
    /// (tutar, tarih, maskeli IBAN) hedefler: eşleşme satırında müşteriyi boşaltan silme bunların ayrıntısını da boşaltır
    /// (<see cref="ManualMatchAudit"/>), yoksa "bu kişi bu havaleyi ödedi" bağı denetimde yaşardı. Hedef hareket (TargetId)
    /// süzülmez: hareket 180 günde silinir, denetim satırı kalır. AuditLogs'ta ayrıntı indeksi yok, sorgu tabloyu tarar (seyrek,
    /// elle tetiklenen silme).</summary>
    public static IQueryable<AuditLogEntry> ManualMatchAudits(IQueryable<AuditLogEntry> audits, IEnumerable<Guid> wpfCustomerIds)
    {
        var details = wpfCustomerIds.Select(ManualMatchAuditDetails).Distinct().ToList();
        return audits.Where(a => a.EventType == AuditEvents.BankMatchManual && a.Details != null && details.Contains(a.Details));
    }

    /// <summary>Denetim satırında müşterinin kimliği gider; satır (hangi yöneticinin hangi havaleyi ne zaman elle eşlediği)
    /// hesap verebilirlik için kalır.</summary>
    public static void ManualMatchAudit(AuditLogEntry audit) => audit.Details = null;

    /// <summary>Lisansın, müşterisi bu kayıtlardan biri olan karar olayları (S4 planı Karar 7). Olay silinmez: silmek ölçümü ve geri
    /// almanın kaybeden ayrımını bozar; yalnız kişi alanı boşalır (<see cref="DecisionEvent"/>). Ölçüm önerili soruyu olayın
    /// <c>proposed</c> anahtarından okur (<see cref="BankDecisionMetrics"/>), kişi alanı boşalınca kaymaz. Kargo olayları müşteri
    /// taşımaz, bu süzgece girmez.</summary>
    public static IQueryable<BankDecisionEvent> DecisionEventsOf(IQueryable<BankDecisionEvent> events, Guid licenseId,
        IReadOnlyCollection<Guid> customers) =>
        events.Where(e => e.LicenseId == licenseId && e.WpfCustomerId != null && customers.Contains(e.WpfCustomerId.Value));

    /// <summary>Olayın kişi alanı gider (<see cref="DecisionEventCustomerTarget"/>); eylem, an, hareket, ödeme ve ölçüm alanları
    /// kalır.</summary>
    public static void DecisionEvent(BankDecisionEvent e) => e.WpfCustomerId = null;

    /// <summary>
    /// IBAN talebinin kişi kümesi (S4 planı Karar 10; tasarım §12 503, S2b planı satır 71): silinen bağların kişileri, kararları
    /// bağın kişisiyle aramak için. Satırlar yine talebin özetinin hareketleriyle sınırlıdır (çağıranın işi).
    /// <list type="bullet">
    /// <item><c>Matches</c> (eşleşme satırlarının kimlik kuralı): bağın ham Id'si ∪ zincirin vardığı asıl kayıt ∪ asıl kaydın
    /// grubunun silinmemiş asıl kayıtları (<see cref="PersonMembership.GroupMembersAsync"/>). Zincir eşleştiricinin sayım kuralıyla
    /// kurulur (<see cref="IbanBondPersons"/>, <see cref="CustomerIdResolver.ChainOfAsync"/>): zinciri geçici ya da silinmiş kopyadan
    /// geçen ya da lisansın silinmemiş asıl kaydına varmayan bağın asıl kaydı ve grubu kümeye girmez, yalnız ham Id'si girer. Geniş
    /// silme yanlış kurulmuş bir zincirle başka bir insanın kararını boşaltırdı; geçici kopyada kalan bağın satırları kopyada
    /// kalır (S4 planı Karar 9), ham Id onları bulur.</item>
    /// <item><c>EventsAndAudits</c> (karar olayları ve elle eşleme denetimi): <c>Matches</c> ∪ ona birleştirilmiş kopyalar
    /// (<see cref="WithMergedCopiesAsync(LicenseDbContext, Guid, IEnumerable{Guid}, CancellationToken)"/>): birleştirici olayları ve
    /// denetim satırlarını taşımaz, birleşmeden önce yazılmış olan kopyanın kimliğini taşır.</item>
    /// </list>
    /// İzlemez, kaydetmez. Bağlar izleyicide silinmek üzere işaretli olabilir: bağ satırı okunmaz, yalnız verilen kimlikler.
    /// </summary>
    /// <param name="bondCustomers">Silinen bağların kayıtlı olduğu kayıtlar (<see cref="CustomerIbanMemory.WpfCustomerId"/>;
    /// birleştirilmiş kopya olabilir).</param>
    public static async Task<(IReadOnlySet<Guid> Matches, IReadOnlySet<Guid> EventsAndAudits)> BondPersonsAsync(LicenseDbContext db,
        Guid licenseId, IReadOnlyCollection<Guid> bondCustomers, CancellationToken ct)
    {
        var matches = bondCustomers.ToHashSet();
        if (matches.Count > 0)
        {
            // Zincir kuralı tek yerde (CustomerIdResolver), sayım kuralı IbanBondPersons'unki: geçici ya da silinmiş kopyadan geçen
            // zincirin asıl kaydı sayılmaz; varış lisansın silinmemiş asıl kaydı olmalı (varsayılan süzgeç kopyayı dışlar).
            var chains = await new CustomerIdResolver(db).ChainOfAsync(licenseId, matches, ct);
            var canonicals = chains.Values.Where(c => c is { ViaProvisionalCopy: false, ViaPurgedCopy: false })
                .Select(c => c.Canonical).Distinct().ToList();
            var live = await db.WpfCustomerProjections.AsNoTracking()
                .Where(c => c.LicenseId == licenseId && c.PurgedAt == null && canonicals.Contains(c.Id))
                .Select(c => new { c.Id, c.GroupId })
                .ToListAsync(ct);
            foreach (var canonical in live) matches.Add(canonical.Id);
            foreach (var group in live.Select(c => c.GroupId).Where(PersonMembership.IsGrouped).Distinct(StringComparer.Ordinal))
                foreach (var member in await PersonMembership.GroupMembersAsync(db, licenseId, group!, ct))
                    if (!member.Purged) matches.Add(member.Id);
        }
        var eventsAndAudits = await WithMergedCopiesAsync(db, licenseId, matches, ct);
        return (matches, eventsAndAudits);
    }

    /// <summary>
    /// Verilen asıl kayıtlar ve onlara birleştirilmiş kopyaları (eski Id'ler; asıl kayıtlar dahil). Kopyalar varsayılan
    /// sorgulardan gizli; burada açıkça istenir ve zincir <see cref="SalesCustomerDirectory.MaxHops"/> adım geriye izlenir
    /// (CustomerIdResolver'ın ileri yönde izlediği kadar). Birleştirme eşleşmeyi ve IBAN bağını asıl kayda taşır, eski Id'yle
    /// yazılmış satırları taşımaz: geç sipariş ve birleştirmeden önce yazılmış elle eşleme denetimi (<see cref="ManualMatchAudits"/>;
    /// elle eşleme o günkü asıl kaydı yazar). Geçici (<c>CreatedByShopper</c>) kopyanın IBAN bağını ve karar satırını da taşımaz
    /// (S4 planı Karar 9). KVKK silmesi ve banka veri talebinin silmesi kullanır. Kopyaları süzmez: KVKK silmesinin bağ, eşleşme,
    /// elle eşleme denetimi, olay ve ödeme araması geçici kopya sınırlı eşini kullanır.
    /// </summary>
    public static Task<HashSet<Guid>> WithMergedCopiesAsync(LicenseDbContext db, Guid licenseId, IEnumerable<Guid> canonical,
        CancellationToken ct)
        => WithMergedCopiesAsync(db, licenseId, canonical, allowedProvisional: null, ct);

    /// <summary>Geçici kopya süzgeci: aramanın sınırına gelen geçici kopyaların (<c>Platform</c>, <c>IdentityKey</c>)'lerinden
    /// kümeye girebilenleri döndürür. Yalnız sınıra yeni bir geçici kopya geldiğinde çağrılır; çağıran okumasını tembel yapabilir.
    /// </summary>
    public delegate Task<IReadOnlySet<(string Platform, string IdentityKey)>> ProvisionalCopyFilter(
        IReadOnlyCollection<(string Platform, string IdentityKey)> reached, CancellationToken ct);

    /// <summary>
    /// <see cref="WithMergedCopiesAsync(LicenseDbContext, Guid, IEnumerable{Guid}, CancellationToken)"/>, geçici kopya sınırıyla
    /// (S4 planı Karar 8): geçici (<c>CreatedByShopper</c>) kopya kümeye yalnız (<c>Platform</c>, <c>IdentityKey</c>)'i
    /// <paramref name="allowedProvisional"/>'ın döndürdüğü kümedeyse girer; girmeyen kopyanın ötesine atlanmaz (ona
    /// birleştirilmiş kopyalar da girmez). Olağan kopya bugünkü gibi girer. Neden: birleştirme kopyayı açanı tutmaz (projeksiyonda
    /// yalnız bool var) ve başka bir shopper'ın kanıtsız devralmayla asıl kayda birleşmiş geçici kopyası onun bağını, kararını ve
    /// dekont bağını taşır; izinli anahtarları çağıran verir (silinen shopper'ın müşterili bağlantılarının anahtarları, lisansta
    /// başka shopper'ın aynı anahtarlı bağlantısı olanlar hariç). Süzgeç yalnız sınıra kümede olmayan bir geçici kopya geldiğinde
    /// çağrılır. <paramref name="allowedProvisional"/> null: süzgeç yok (bugünkü kural).
    /// </summary>
    public static async Task<HashSet<Guid>> WithMergedCopiesAsync(LicenseDbContext db, Guid licenseId, IEnumerable<Guid> canonical,
        ProvisionalCopyFilter? allowedProvisional, CancellationToken ct)
    {
        var ids = canonical.ToHashSet();
        var frontier = ids.ToList();
        for (var hop = 0; hop < SalesCustomerDirectory.MaxHops && frontier.Count > 0; hop++)
        {
            var targets = frontier;
            var copies = await db.WpfCustomerProjections
                .IgnoreQueryFilters()
                .Where(p => p.LicenseId == licenseId
                    && p.MergedIntoId != null
                    && targets.Contains(p.MergedIntoId.Value))
                .Select(p => new { p.Id, p.CreatedByShopper, p.Platform, p.IdentityKey })
                .ToListAsync(ct);
            var reached = copies
                .Where(c => c.CreatedByShopper && !ids.Contains(c.Id))
                .Select(c => (c.Platform, c.IdentityKey))
                .Distinct()
                .ToList();
            var allowed = allowedProvisional is null || reached.Count == 0
                ? null
                : await allowedProvisional(reached, ct);
            frontier = copies
                .Where(c => allowedProvisional is null || !c.CreatedByShopper
                    || (allowed is not null && allowed.Contains((c.Platform, c.IdentityKey))))
                .Select(c => c.Id)
                .Where(ids.Add)
                .ToList();
        }
        return ids;
    }
}
