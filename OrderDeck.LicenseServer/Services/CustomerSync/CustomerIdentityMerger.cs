using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary>
/// Kanıtı düşen bağlantının küme boşaltma anahtarı (<see cref="CustomerIdentityMerger.UnbindPaymentsAsync"/> döner,
/// <see cref="CustomerIdentityMerger.ClearUnboundPaymentsAsync"/> kullanır): lisans, shopper ve bağlantının veritabanındaki
/// (kesmeden önceki) müşterisi.
/// </summary>
public sealed record UnboundLink(Guid LicenseId, Guid ShopperId, Guid BoundTo);

/// <summary>
/// Bir müşteri kopyasına (fromId) bağlı her şeyi asıl kayda (toId) taşır.
/// Değişiklikleri yalnız izlemeye ekler; SaveChanges çağırmaz — çağıran kendi
/// işlem sınırında kaydeder (sync ucu aynı istekte, birleştirme işi grup
/// başına işlemde).
///
/// İzlenen güncelleme kullanılıyor, ExecuteUpdate değil: InMemory test
/// sağlayıcısı ExecuteUpdate desteklemiyor ve hacim küçük (kişi başına
/// birkaç düzine satır). Tek istisna <see cref="ClearUnboundPaymentsAsync"/>:
/// izlemeye eklemez, yalnız ilişkisel sağlayıcıda, çağıranın işleminde ve
/// kayıttan sonra küme UPDATE'i (ExecuteUpdate) koşar (banka havalesi S3b
/// planı Karar 22); InMemory'de bir şey yapmaz.
///
/// Bilerek taşınmayan: SmsCampaignRecipient.WpfCustomerId — gönderim anının
/// denetim kaydı; o an hangi kayda gidildiyse o kalır.
///
/// Geçici kopyanın banka izi de taşınmaz (banka havalesi S4 planı Karar 9; S3b Karar 27, S3a Karar 14): kopya shopper'ın
/// açtığı geçici kayıtsa (CreatedByShopper) IBAN bağları ve karar satırlarının (Decision ≠ None) Proposed/Actual'ı kopyada
/// kalır. Kanıtsız kişinin havalesinden öğrenilmiş bağ asıl kayda geçmez; geçici kopyada kaldıkça IbanBondPersons onu
/// saymaz (ViaProvisionalCopy). Kararsız (gölge) satır ve ödemeler bugünkü gibi taşınır; kopyada kalan bağın özetli
/// hareketinin kararsız satırı bağla birlikte kalır (<see cref="MatchesToMove"/>). Kural yalnız burada: devralma
/// (LicensesWpfCustomersSyncController) aynı birleştiriciyi çağırır. Kopyada kalan bağı ve kararı shopper silmesi kopya
/// aramasıyla bulur.
///
/// CustomerBalance de bilerek taşınmaz/silinmez (A4 kalite incelemesi,
/// 2026-10-06): tutar asıl kaydın satırına eklenir (yoksa açılır), kopyanınki
/// 0'lanır ama satır kalır. Sıfır bakiyeli kopya satırı da damgalanır (ortak bakiye M12).
/// Gerekçe RepointReferencesAsync'in bakiye bloğunda.
///
/// IBAN bağı (banka havalesi onayı, spec 2026-10-10 §9): asıl kayıtta aynı özetli bağ varsa ikisi tek satıra iner; ikisi
/// de asıl kayda geçseydi geniş tekil (LicenseId, IbanHash, WpfCustomerId) kaydı 2601'le düşürürdü. Dar tekil
/// (LicenseId, IbanHash) S3b'nin göçüyle (BankSharedIbanS3b) düştü: aynı özet kopyada ve asıl kayıtta birer bağ taşıyabilir,
/// çift doğar ve kural canlıdır. Kural tek kayıttakinin eşidir: orada ikinci öğrenme yeni satır açmaz, ilk
/// öğrenilen satırı tazeler. Kalan satırı <see cref="PreferBond"/> seçer (eski olan); Id'si, CreatedAt'i, öğreten havalesi
/// (SourceBankTransactionId) ve maskesi değişmez. İkisinden biri BankConfirm ise kaynağı BankConfirm olur (tasarım §2.5'in
/// "Evet" upsert'i). Son doğrulaması LearnIbanAsync'teki gibi yalnız ileri gider: düşeninki kalanın başlangıcından
/// (LastConfirmedAt, yoksa CreatedAt) yeniyse alınır (KVKK K-6: süre son doğrulanmış havaleden işler). Düşen satıra imha
/// kaydı YAZILMAZ: bağ kalan satırda yaşar.
/// Eşliğin iki sınırı var. (1) İki satırın bugünkü hâline göredir: satırlardan biri kaldırmayla silinip yeniden öğrenildiyse
/// ayrışma birleşmeden önce, iki kayıtlı dünyada başlamıştır (tek kayıtta o kaldırma tek satırı silerdi); birleşme onu
/// düzeltemez, iki kayıtlı dünyanın fazlasını korur. (2) Son doğrulama iki satırda tek kayıttakiyle aynıdır. Aynı özetli üç ya
/// da daha çok satır tek SaveChanges'te birleşirken (birden çok kopya; birleştirme işi kopyaları bağ yaşına değil UpdatedAt'e
/// göre sıralar) ara adımda kalan satırın son doğrulaması boşsa (P1 öncesi), onun CreatedAt'inden eski diye alınmayan
/// doğrulama, sonraki adımda daha eski bir satır kalınca kaybolmuş olur: sonuç sıraya bağlıdır. Hata yönü yalnız erken
/// silmedir: kalanın son doğrulaması hep gerçek bir doğrulamadır, en yenisini aşmaz.
///
/// Dekontun müşterisi (Payment.WpfCustomerId) çevrilir, başka alanı yazılmaz. Payment.Status eşzamanlılık jetonudur: okuma
/// ile kayıt arasında karara bağlanan dekont DbUpdateConcurrencyException üretir. Onu çağıran ele alır: müşteri senkronu
/// partiyi taze okumayla bir kez yeniden uygular (ikincide 409), birleştirme işi grubu geri alır ve sayar. Banka satırı
/// (Source = Bank) da çevrilir: müşterisi insan kararının asıl kaydıdır, kopyada kalmamalı.
/// </summary>
public sealed class CustomerIdentityMerger
{
    private readonly LicenseDbContext _db;
    public CustomerIdentityMerger(LicenseDbContext db) => _db = db;

    /// <summary>Taşınan/birleştirilen satır sayıları.</summary>
    /// <param name="IbanMemories">Kopyanın bütün bağları: taşınan da, tekilleşen (kendisi ya da asıl kayıttaki ikizi silinen) de.
    /// Geçici kopyada 0: bağları taşınmaz (S4 planı Karar 9).</param>
    /// <param name="PaymentMatches">Taşınan eşleşme satırları; geçici kopyada yalnız kararsız olanlar, kopyada kalan bağın
    /// özetli hareketininki hariç (<see cref="MatchesToMove"/>).</param>
    /// <param name="Balances">
    /// 1 yalnız kopyanın SIFIR OLMAYAN bir bakiyesi asıl kayda eklendiğinde; kopyanın bakiye satırı zaten 0'sa
    /// sayılmaz — satır yalnız damgalanır (ortak bakiye M12: jetonu ilerler, tutarı değişmez). A7'nin günlüklediği
    /// sayaç budur.
    /// </param>
    public sealed record RepointCounts(
        int Orders, int Shipments, int Links, int BalanceTransactions,
        int Balances, int IbanMemories, int PaymentMatches, int WaConversations, int Payments);

    public async Task<RepointCounts> RepointReferencesAsync(
        Guid licenseId, Guid fromId, Guid toId, CancellationToken ct)
    {
        // Yozlaşmış çağrı: kopya ve asıl aynı kayıtsa taşınacak bir şey yok.
        // Korumasız bırakılsaydı CustomerBalance tarafında fromBal/toBal AYNI
        // satıra düşerdi: "toBal.Balance += fromBal.Balance" kendi üzerine
        // toplar (iki katına çıkar), hemen ardından "fromBal.Balance = 0m"
        // AYNI nesneyi sıfırlar — net sonuç bakiyenin sıfırlanıp kaybolması.
        // Erken çıkış hiçbir satırı okumadan/izlemeden sıfır sayaçla döner.
        if (fromId == toId)
            return new RepointCounts(0, 0, 0, 0, 0, 0, 0, 0, 0);

        var now = DateTimeOffset.UtcNow;
        var fromHex = fromId.ToString("N");
        var toHex = toId.ToString("N");

        var orders = await _db.Orders
            .Where(o => o.LicenseId == licenseId && o.CustomerId == fromHex).ToListAsync(ct);
        foreach (var o in orders)
        {
            o.CustomerId = toHex;
            o.UpdatedAt = now;
            // SyncVersion ARTIRILMAZ: EF jetonu bu UPDATE'in WHERE'ine zaten
            // koyar; orders/sync güncellemede CustomerId yazmaz. Artış
            // yalnız eşzamanlı orders/sync partilerini 409'a çevirirdi (A4
            // kalite incelemesi).
        }

        var shipments = await _db.Shipments
            .Where(s => s.LicenseId == licenseId && s.CustomerId == fromHex).ToListAsync(ct);
        foreach (var s in shipments) { s.CustomerId = toHex; s.UpdatedAt = now; }

        var links = await _db.ShopperBroadcasterLinks
            .Where(l => l.LicenseId == licenseId && l.WpfCustomerId == fromId).ToListAsync(ct);
        foreach (var l in links) l.WpfCustomerId = toId;

        var txs = await _db.CustomerBalanceTransactions
            .Where(t => t.LicenseId == licenseId && t.WpfCustomerId == fromId).ToListAsync(ct);
        foreach (var t in txs) t.WpfCustomerId = toId;

        // Bakiye: kopyanın satırı TAŞINMAZ ve SİLİNMEZ — tutarı asıl kaydın
        // satırına eklenir (yoksa açılır), kopyanınki 0'lanır (A4 kalite
        // incelemesi). (1) Birleştirme işi bir kişinin birden çok kopyasını tek
        // kayıt işleminde taşır: taşıma, ikinci kopyada asıl satırı
        // veritabanında bulamayıp ikinci bir satır açar ve tekil indeksi
        // (LicenseId, WpfCustomerId) patlatırdı — asıl satır önce izlenen
        // (henüz kaydedilmemiş) satırlarda aranır. (2) Kopyanın bakiyesine aynı
        // anda dokunan bir uygulama silinmiş ya da başka kişiye geçmiş satırı
        // yeniden yükleyip defteri bozardı; 0'lanmış satırda mevcut
        // yeniden-yükle mantığı temiz bir "bakiye yok" verir.
        // Kararlaştırıldı (2026-10-05): aynı kişinin kopyalarındaki bakiyeler toplanır.
        // Eksi bakiye oluşabilirse (örn. panelin elle ayarı negatif bırakabilir)
        // toplama aynen işler — karar tutarın işaretine bakmaz.
        var balances = 0;
        var fromBal = await _db.CustomerBalances
            .SingleOrDefaultAsync(b => b.LicenseId == licenseId && b.WpfCustomerId == fromId, ct);
        if (fromBal is not null && fromBal.Balance != 0m)
        {
            // DbSet.Local Deleted durumdakileri içermez.
            var toBal = _db.CustomerBalances.Local
                            .SingleOrDefault(b => b.LicenseId == licenseId && b.WpfCustomerId == toId)
                        ?? await _db.CustomerBalances
                            .SingleOrDefaultAsync(b => b.LicenseId == licenseId && b.WpfCustomerId == toId, ct);
            if (toBal is null)
            {
                toBal = new CustomerBalance
                {
                    Id = Guid.NewGuid(), LicenseId = licenseId, WpfCustomerId = toId,
                    Balance = 0m, UpdatedAt = now,
                };
                _db.CustomerBalances.Add(toBal);
            }
            toBal.Balance += fromBal.Balance;
            toBal.UpdatedAt = now;
            fromBal.Balance = 0m;
            fromBal.UpdatedAt = now;
            balances = 1;
        }
        else if (fromBal is not null)
        {
            // Ortak bakiye M12 (spec 2026-10-11 §4.12): tutarı 0 olsa da kopyanın bakiye satırı damgalanır (jetonu
            // LicenseDbContext.StampVersions ilerletir). Çok bacaklı düşümden sonra bacak satırı tipik olarak 0'da
            // kalır; damgasız, o satırı okuyan eşzamanlı bir grup geri alması çakışmadan commit eder ve parayı kopya
            // satıra yazardı — bütün okumalar asıl kayda çözüldüğü için o para görünmez olurdu. Damgayla geri alma
            // çakışır ve bacağın güncel (asıl) satırıyla yeniden kurulur.
            fromBal.UpdatedAt = now;
            _db.Entry(fromBal).Property(b => b.UpdatedAt).IsModified = true;
        }

        // Geçici kopyanın banka izi (banka havalesi S4 planı Karar 9): kopya shopper'ın açtığı geçici kayıtsa IBAN bağı ve karar
        // satırı taşınmaz. Okuma kopya süzgecini aşar: kopya veritabanında asıl kayda yönlü olabilir (HasQueryFilter onu
        // gizlerdi). Skaler okuma veritabanındaki bayrağı verir. Birleştirme işi ve devralma kopyanın bayrağına dokunmaz (köken);
        // benimseme (LicensesWpfCustomersSyncController.NoteProvisionalWrite) bayrağı asıl kayıtta kaldırabilir ve bayrak
        // eşzamanlılık jetonu değildir. Benimsemeyle yarışta iki sıra da tutarlıdır: IbanBondPersons bayrağı okuma anında okur,
        // kopyada kalan bağ bayrak kalkınca asıl kayda sayılır, taşınmış bağ zaten oradadır.
        var provisional = await _db.WpfCustomerProjections.IgnoreQueryFilters()
            .Where(p => p.LicenseId == licenseId && p.Id == fromId)
            .Select(p => p.CreatedByShopper)
            .FirstOrDefaultAsync(ct);

        var moving = await BondsToMove(_db, licenseId, fromId, provisional).ToListAsync(ct);
        if (moving.Count > 0)
        {
            var hashes = moving.Select(m => m.IbanHash).Distinct().ToList();
            // Karar Local'den: aynı SaveChanges'te önceki kopyadan taşınmış satır veritabanında hâlâ eski kimliktedir. Local,
            // Deleted'ı içermez.
            await _db.CustomerIbanMemories
                .Where(m => m.LicenseId == licenseId && m.WpfCustomerId == toId && hashes.Contains(m.IbanHash))
                .LoadAsync(ct);
            foreach (var m in moving)
            {
                var twin = _db.CustomerIbanMemories.Local.FirstOrDefault(x => x != m
                    && x.LicenseId == licenseId && x.WpfCustomerId == toId && x.IbanHash == m.IbanHash);
                if (twin is null)
                {
                    m.WpfCustomerId = toId;
                    continue;
                }
                var (keep, drop) = PreferBond(m, twin);
                // Tek kayıtta sonradan gelen "Evet" ilk öğrenilen satırın kaynağını yükseltir; ManualMatch ve HumanApproval tazelemesi
                // kaynağı değiştirmez.
                if (drop.LearnedFrom == IbanMemorySource.BankConfirm) keep.LearnedFrom = IbanMemorySource.BankConfirm;
                if (drop.LastConfirmedAt is { } at && (keep.LastConfirmedAt ?? keep.CreatedAt) < at)
                    keep.LastConfirmedAt = at;
                keep.WpfCustomerId = toId;
                _db.CustomerIbanMemories.Remove(drop);
            }
        }

        // Geçici kopyadan yalnız kararsız (gölge) satır taşınır, kopyada kalan bağın özetli hareketininki hariç (kural
        // MatchesToMove'da).
        var matches = await MatchesToMove(_db, licenseId, fromId, provisional).ToListAsync(ct);
        foreach (var m in matches)
        {
            if (m.ProposedWpfCustomerId == fromId) m.ProposedWpfCustomerId = toId;
            if (m.ActualWpfCustomerId == fromId) m.ActualWpfCustomerId = toId;
            m.UpdatedAt = now; // jeton; SaveChanges'teki StampPaymentMatchVersions zaten yeniden damgalar
        }

        // UpdatedAt İLERLETİLMEZ: payments/since imleci odur, ilerlese dekontlar bütün bilgisayarlara yeniden inerdi. Status
        // jetondur, dokunulmaz.
        var payments = await _db.Payments
            .Where(p => p.LicenseId == licenseId && p.WpfCustomerId == fromId).ToListAsync(ct);
        foreach (var p in payments) p.WpfCustomerId = toId;

        var convs = await _db.WaConversations
            .Where(c => c.LicenseId == licenseId && c.WpfCustomerId == fromId).ToListAsync(ct);
        foreach (var c in convs) c.WpfCustomerId = toId;

        return new RepointCounts(orders.Count, shipments.Count, links.Count, txs.Count,
            balances, moving.Count, matches.Count, convs.Count, payments.Count);
    }

    /// <summary>
    /// <paramref name="fromId"/>'den asıl kayda taşınan IBAN bağları (banka havalesi S4 planı Karar 9): geçici
    /// (<paramref name="provisional"/>, CreatedByShopper) kopyanınki taşınmaz. Birleştirici ve birleştirme işinin kuru koşu sayımı
    /// (CustomerIdentityMergeJob) bu yüklemi paylaşır.
    /// </summary>
    public static IQueryable<CustomerIbanMemory> BondsToMove(LicenseDbContext db, Guid licenseId, Guid fromId, bool provisional)
        => db.CustomerIbanMemories.Where(m => m.LicenseId == licenseId && m.WpfCustomerId == fromId && !provisional);

    /// <summary>
    /// <paramref name="fromId"/>'yi öneren ya da ona karar verilmiş, asıl kayda taşınan eşleşme satırları. Geçici kopyada
    /// (<paramref name="provisional"/>, S4 planı Karar 9) karar satırı (Decision ≠ None) taşınmaz; kararsız (gölge) satır taşınır,
    /// çünkü gölge bağdaştırma Actual'ı geçici kopyaya yazar ve taşınmasa yönetici sayfası ve ölçüm süzgeçle gizlenen kopyayı
    /// okuyamazdı. Kararsız satırdan da hareketinin IBAN özeti (BankTransaction.CounterpartyIbanHash) kopyada kalan bir bağın
    /// özetine eşit olanlar bağla birlikte kopyada kalır (kontrolcü kararı 26, KVKK): IBAN talebi satırları bağın ham kişisiyle
    /// (BankSubjectRequestService), K-6 geri sarması bağı satırın Actual'ıyla (PaymentMatchReconciler.RewindIbanConfirmationAsync)
    /// arar; satır taşınsaydı ikisi de bağla satırı birbirine bağlayamazdı. Ölçüt özettir, doğrulama işareti
    /// (IbanConfirmedAt) değil: işaretli de işaretsiz de olsa o özetin satırı kopyanın bağının kişisini gösterir. Birleştirici ve
    /// birleştirme işinin kuru koşu sayımı bu yüklemi paylaşır.
    /// </summary>
    public static IQueryable<PaymentMatch> MatchesToMove(LicenseDbContext db, Guid licenseId, Guid fromId, bool provisional)
    {
        var referencing = db.PaymentMatches.Where(m => m.LicenseId == licenseId
            && (m.ProposedWpfCustomerId == fromId || m.ActualWpfCustomerId == fromId));
        if (!provisional) return referencing;
        var keptBondHashes = db.CustomerIbanMemories
            .Where(b => b.LicenseId == licenseId && b.WpfCustomerId == fromId).Select(b => b.IbanHash);
        return referencing.Where(m => m.Decision == PaymentMatchDecision.None
            && !db.BankTransactions.Any(t => t.Id == m.BankTransactionId && t.CounterpartyIbanHash != null
                && keptBondHashes.Contains(t.CounterpartyIbanHash)));
    }

    /// <summary>
    /// Kanıtı düşen Shopper bağlantısının eşi (spec 2026-10-10 §2.3, §12; banka havalesi S3b planı Karar 22): müşterisini o
    /// bağlantıdan almış dekontlarda Payment.WpfCustomerId boşalır. Onlar shopper'ın, bağlantının veritabanındaki (bu kayıttan
    /// önceki) müşterisine bağlı dekontlarıdır: birleştirici bağlantıyla birlikte onları da <paramref name="customerId"/>'ye
    /// çevirdi (yerinde kanıt isteyen bağlantıda ikisi aynı kayıt). Kalsaydı kanıtsız kişinin dekontu birleştirmeyle gerçek
    /// müşteriye geçerdi. Yalnız dekont (Source = Receipt): banka satırının müşterisi bağdan türemez, insanın "Evet"inin
    /// seçtiği kayıttır; kanıt kaybı onu düşürmez (birleştirici onu da asıl kayda çevirir). Shopper'ın o kayda zaten bağlı
    /// dekontu kalır: müşterisi başka bir bağlantısından geldi, o bağa bu işlem dokunmadı (türetme kuralı,
    /// ResolveWpfCustomerAsync: en yeni müşterili bağ). Süzgeç veritabanındaki değere bakar (taşınan bağlantı da
    /// dekont da orada hâlâ eski kimliktedir), karar izlenen değere. SaveChanges çağırmaz; UpdatedAt ilerlemez (payments/since
    /// imleci), Status jetonuna dokunulmaz.
    /// <para>İzlenen boşaltma yalnız okumanın gördüğü dekontlara uygulanır. Okumadan sonra, kesmenin kaydından önce commit olan
    /// gönderim (müşterisini kesilen bağdan almış dekont) izleyicide yoktur: dönen anahtarla <see cref="ClearUnboundPaymentsAsync"/>
    /// onu kayıttan sonra, kesmenin işleminde yakalar (S3a planı Karar 13-i'nin penceresi).</para>
    /// </summary>
    /// <param name="link">Kanıtı düşen bağlantı; WpfCustomerId'si boşaltılmış olabilir, veritabanındaki değeri okunur.</param>
    /// <param name="customerId">Bağlantının boşaltılmadan önceki (izlenen) müşterisi.</param>
    /// <returns>Küme boşaltmanın anahtarı (bağlantının veritabanındaki müşterisiyle); bağlantı veritabanında zaten müşterisizse
    /// null: ondan müşteri türeyen dekont yoktur.</returns>
    public async Task<UnboundLink?> UnbindPaymentsAsync(ShopperBroadcasterLink link, Guid customerId, CancellationToken ct)
    {
        // Skaler okuma kimlik çözümüne girmez: izlenen örneğin değerini değil, veritabanındakini verir.
        var boundTo = await _db.ShopperBroadcasterLinks
            .Where(l => l.Id == link.Id).Select(l => l.WpfCustomerId).SingleOrDefaultAsync(ct);
        if (boundTo is not { } bound) return null;
        var payments = await _db.Payments
            .Where(p => p.LicenseId == link.LicenseId && p.ShopperId == link.ShopperId && p.WpfCustomerId == bound
                        && p.Source == PaymentSource.Receipt)
            .ToListAsync(ct);
        foreach (var p in payments.Where(p => p.WpfCustomerId == customerId))
            p.WpfCustomerId = null;
        return new UnboundLink(link.LicenseId, link.ShopperId, bound);
    }

    /// <summary>
    /// Kanıt kaybının okuma→kayıt penceresini kapatır (S3a planı Karar 13-i; banka havalesi S3b planı Karar 22): kesmenin
    /// kaydından SONRA, aynı işlemde, her anahtar için
    /// <c>UPDATE Payments SET WpfCustomerId = NULL WHERE LicenseId = @l AND ShopperId = @s AND WpfCustomerId = @b AND
    /// Source = N'Receipt'</c>. <see cref="UnbindPaymentsAsync"/>'in okumasından sonra commit olan gönderim izleyicide yoktur;
    /// müşterisini veritabanındaki bağdan (@b) almıştır, bu UPDATE onu yakalar. Kesmeden SONRA commit eden gönderimi gönderimin
    /// kendi denetimi temizler (ShopperCustomerResolver.ClearIfLinkChangedAsync, bağlantıyı kilitli okur). Koşul yalnız
    /// Payments'tadır, bağlantı tablosuna birleşim yok; izlenen boşaltmanın yazdığı tek sütunu yazar: UpdatedAt (payments/since
    /// imleci) ilerlemez, Status jetonuna dokunulmaz, damga yok. ExecuteUpdate: Source'un metin dönüşümünü EF yapar.
    /// <para>Çağıran kesmenin işleminde, kayıttan sonra ve commit'ten önce çağırır: müşteri senkronu kesme olan partide işlem
    /// açar, birleştirme işi grubun işleminde, yazım düzeltmesi (<c>UsernameFixService</c>) düzeltmenin işleminde, ikinci
    /// kaydından sonra; düzeltmenin geç yazım süpürmesi (<c>UsernameFixSweepJob</c>) de kendi işleminde, kaydından sonra. İşlem
    /// düşerse UPDATE de geri alınır.</para>
    /// <para><b>Kilit sırası.</b> UPDATE bağlantının X kilidi tutulurken shopper'ın dekontlarında U kilidi ister (RCSI'da da:
    /// güncellemenin satır seçimi kilitli tarar). Gönderimin denetimi önce dekontu U kilidiyle okuyup bağlantıyı sonra kilitli
    /// okursa (plan) iki işlem birbirini bekler, SQL Server birini kilitlenme kurbanı seçer (1205). Kurban çoğunlukla günlüğe hiç
    /// yazmamış denetimdir (gönderimin 12b adımı yakalar); dekont bu UPDATE'le boşalır. Kesme kurban olursa müşteri senkronu
    /// partiyi bir kez yeniden dener, birleştirme işi grubu geri alır ve sayar; yazım düzeltmesinin işlemi geri alınır ve 409
    /// <c>stale</c> döner, hiçbir şey yazılmaz (yeniden denemek güvenlidir); süpürme atar, hemen koşusunu düzeltme günlüğe
    /// yazar, zamanlanmış işi Hangfire yeniden dener. İkinci eş aynı shopper'ın KVKK silmesidir
    /// (ShopperPurgeService): tek SaveChanges'i EF'in tablo adı sırasıyla önce shopper'ın bütün dekontlarını (adım 2), sonra
    /// bağlantılarını yazar, yani bu işlemin tersine kilitler. Bu UPDATE yokken (S3b'den önce) silme de kesme de Payments'ı
    /// bağlantıdan önce yazıyordu, bu çiftte döngü yoktu. SQL Server geri alması en ucuz olanı (günlüğe en az yazmışı) seçer:
    /// silme çok tabloya yazdığı için kurban çoğunlukla kesmedir (yukarıdaki yollar), kesmenin işlemi daha çok yazdıysa (büyük
    /// senkron partisi) silme de olabilir. Silme 1205'i yakalamaz (SaveAsync yalnız DbUpdateConcurrencyException'ı yeniden
    /// dener): silmenin kaydı geri alınır, hata yönetici sayfasına çıkar, talep işlenmemiş kalır ve yönetici yeniden basar
    /// (bilinen kalıntı).</para>
    /// InMemory'de iş yok: ExecuteUpdate yok, eşzamanlı yazım da yok.
    /// </summary>
    public async Task ClearUnboundPaymentsAsync(IReadOnlyCollection<UnboundLink> links, CancellationToken ct)
    {
        if (!_db.Database.IsRelational()) return;
        foreach (var link in links.Distinct())
            await _db.Payments
                .Where(p => p.LicenseId == link.LicenseId && p.ShopperId == link.ShopperId && p.WpfCustomerId == link.BoundTo
                            && p.Source == PaymentSource.Receipt)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.WpfCustomerId, (Guid?)null), ct);
    }

    /// <summary>
    /// Aynı özetli iki bağdan kalan ve düşen: eski CreatedAt, eşitse küçük Id ("N" ordinal); kaynağa bakılmaz. Tek kayıttaki
    /// tazelemenin eşi: orada kalan satır ilk öğrenilendir, sonraki öğrenme onu tazeler (PaymentMatchReconciler.LearnIbanAsync:
    /// kaynağa ve öğreten havaleye dokunmaz, LastConfirmedAt yalnız ileri gider). Tasarım §2.5'in "Evet" upsert'i de var olan
    /// satırın kaynağını BankConfirm'e yükseltip süresini tazeler; öğreten havale (SourceBankTransactionId) ve CreatedAt
    /// değişmez. Yükseltmeyi çağıran yapar. "BankConfirm önce" seçimi kopyanın daha yeni onayını tutardı: kalan satırın öğreten
    /// havalesi ve CreatedAt'i, eşleme kaldırmanın ve yeni onayın sonucu tek kayıttakinden ayrışırdı (S2a incelemesinin
    /// SharedConfirm ölçümü). Eşlik iki satırın bugünkü hâline göredir (sınırları sınıf özetinde). Dar tekil düştüğü için (S3b)
    /// çift doğabilir: kural canlıdır.
    /// </summary>
    private static (CustomerIbanMemory Keep, CustomerIbanMemory Drop) PreferBond(CustomerIbanMemory a, CustomerIbanMemory b)
    {
        var keepA = a.CreatedAt != b.CreatedAt ? a.CreatedAt < b.CreatedAt
            : string.CompareOrdinal(a.Id.ToString("N"), b.Id.ToString("N")) < 0;
        return keepA ? (a, b) : (b, a);
    }
}
