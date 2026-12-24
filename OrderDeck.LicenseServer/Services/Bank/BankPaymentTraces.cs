using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.ShopperLinking;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Bir kişi (spec 2026-10-10 §2 "Kişi"): kişi anahtarı (<c>PaymentPersonKey.ForCanonical</c>) ve asıl kayıtları (grupsuzsa
/// tek kayıt). Dekontun çözülen müşterisi <see cref="Members"/>'dan biriyse dekont kişinindir; karşılaştırma kişi
/// düzeyindedir (§4.4), satır düzeyinde değil.
/// </summary>
public sealed record PersonRef(string PersonKey, IReadOnlySet<Guid> Members);

/// <summary>
/// Havalenin aday dekontu (§4.4 "Evet" sayfası; §5-6 (a), (b)): bekleyen ya da hiçbir harekete bağlanmamış onaylı ödeme.
/// <see cref="CustomerId"/> okuyucunun çözdüğü asıl kayıttır (<see cref="BankPaymentTraces.CustomersOfAsync"/>); null =
/// bilinmeyen.
/// </summary>
public sealed record ReceiptCandidate(
    Guid PaymentId, PaymentStatus Status, decimal Amount, DateTimeOffset PaidAt, Guid? CustomerId);

/// <summary>
/// Havaleye bağlı iki çift ödeme izi (§5-6 (a) <see cref="PendingReceipt"/>, (b) <see cref="UnlinkedApprovedPayment"/>) ve
/// onları doğuran adaylar, ödeme anı (eşitlikte Id) sırasıyla.
/// </summary>
public sealed record TransferTraces(
    bool PendingReceipt, bool UnlinkedApprovedPayment, IReadOnlyList<ReceiptCandidate> Receipts);

/// <summary>
/// Dekont onayında Aynı/Ayrı ödeme sorusunun adayı (§4.4; S3b planı Karar 11 a): banka kaynaklı onaylı ödeme (banka satırı ya da
/// "Evet"le onaylanmış dekont). Yalnız Id, tutar, ödeme anı ve onay kaynağı: ad ve IBAN taşımaz.
/// </summary>
public sealed record BankApprovedCandidate(Guid PaymentId, decimal Amount, DateTimeOffset PaidAt, PaymentApprovalSource Source);

/// <summary>
/// Dekontun müşterisi ve çift ödeme izleri (spec 2026-10-10 §5.1 koşul 6, §4.4; S3a planı Görev 5, Karar 13). İzler kişinin
/// <b>bütün</b> asıl kayıtlarında aranır: dekont ya da ödeme kişinin başka bir satırına yazılmış olabilir.
/// <list type="bullet">
///   <item>(a) Bekleyen dekont (<see cref="TransferTraces.PendingReceipt"/>): aynı tutarda, ödeme anı havalenin ±2 günü
///   içinde (<see cref="PaymentMatchReconciler.CandidateWindow"/>, dekont bağdaştırmasının penceresi; sınır dahil), müşterisi
///   kişinin bir kaydı <b>ya da bilinmeyen</b>.</item>
///   <item>(b) Bağsız onaylı ödeme (<see cref="TransferTraces.UnlinkedApprovedPayment"/>): aynı tutar ve pencere, müşterisi
///   kişinin bir kaydı ya da bilinmeyen, hiçbir harekete bağlanmamış (<see cref="Payment.BankTransactionId"/> boş ve hiçbir
///   eşleşme satırı onu taşımıyor). Kanıtı düşen bağın ve silinen shopper'ın onaylı dekontu müşterisizdir (§2.3, §12);
///   sayılmasaydı aynı havale ikinci kez otomatik onaylanabilirdi. Silinen müşterinin banka satırı da müşterisizdir (S3b planı
///   Karar 22) ama hareketini taşır: iz değildir, hareketi silindikten sonra da (alan FK'sız kalır); süzgeç gerekmez.</item>
///   <item>(c) Tahsissiz onaylı ödeme (<see cref="UnallocatedApprovedAsync"/>): verilen başlangıçtan (kişinin açık
///   beklentilerinden birinin yayın başlangıcı; çağıran verir, §4.2) bu yana kişinin bir kaydına onaylanmış, hâlâ onaylı (geri
///   alma ödemeyi <c>Approved</c>'dan çıkarır, §11.2) ve geri alınmamış tahsisi olmayan ödeme. Müşterisi bilinmeyen sayılmaz:
///   §5-6 ödemenin kişinin bir kaydına onaylanmış olmasını ister.</item>
/// </list>
/// (a) ve (b) <see cref="ForTransferAsync"/>'tadır; adayları da döndürür, "Evet" sayfası onları gösterir (§4.4). Öneri yoksa
/// kişi de yoktur: yalnız müşterisi bilinmeyen dekont izdir. İzler yalnız otomatik onayı durdurur (havale sorulur), insan
/// "Evet"ini engellemez. Salt okunur: izlemesiz okur, yazmaz, kilit almaz; çağıranın bağlamına izlenen satır bırakmaz
/// (değerlendirmenin kaydında yalnız kendi değişiklikleri bekler, Karar 3). Tek istisna dekont onayının Aynı/Ayrı aramasıdır
/// (<see cref="BankApprovedLikeAsync"/>): <c>Payments</c>'ı kilitli okur, uçuştaki yazımı bekler, okumadan sonra kilit
/// tutmaz.
///
/// <para><b>Dekontun müşterisi (Karar 13; §2.3).</b> <see cref="Payment.WpfCustomerId"/> saklı Id'dir.
/// <see cref="CustomersOfAsync"/> onu <see cref="ShopperCustomerResolver.ResolveLinkAsync"/>'in kanıt kuralıyla çözer,
/// <see cref="CustomerIdResolver"/> ile değil: kopyadan geçen zincir asıl kayda varır; birleştirilmiş geçici kopyadan geçen
/// zincir yalnız dekontun shopper'ının doğrulanmış telefonu varılan kaydı kanıtlıyorsa müşteridir, değilse müşteri bilinmez
/// (null). Telefon yalnız zinciri geçici kopyadan geçen dekontun shopper'ından okunur
/// (<see cref="ShopperCustomerResolver.DeriveAsync"/>'in kuralı); shopper'sız dekontta kanıt yoktur.
/// <see cref="CustomerIdResolver"/> ile çözülseydi kanıtsız kişinin dekontu asıl kaydın sayılırdı: başka kişinin havalesinde
/// iz olmaz, asıl kaydın havalesine sahte iz düşerdi.</para>
///
/// <para><b>İki pencerenin kararı (Karar 13).</b> (ii) Gönderimin çözümü ile kaydı arasında bağlantıyı başka kayda taşıyan
/// birleştirme ya da devralma dekontu müşterisiz bırakır (S2b planı Karar 11'in temkinli yönü). Okuyucu taşımayı kabul
/// etmez: dekont bilinmeyen kalır, (a) ve (b)'de herkese izdir, bedeli fazladan sorudur
/// (<c>PaymentSubmitConcurrencyTests.Gonderim_cozdukten_sonra_bag_baska_kayda_tasinirsa_dekont_musterisiz_kalir</c> sabitler).
/// (i) Kanıtı düşen bağın dekontlarını boşaltan <c>CustomerIdentityMerger.UnbindPaymentsAsync</c>'in okuma→kayıt penceresi
/// (o aralıkta commit olan gönderim kesilen bağın müşterisinde kalırdı) S3b'de kapandı (S3b planı Karar 22): izlenen boşaltma
/// yalnız dekonta iner, kesmenin işleminde kayıttan sonra küme tabanlı UPDATE
/// (<c>CustomerIdentityMerger.ClearUnboundPaymentsAsync</c>; koşul yalnız Payments'ta: lisans, shopper, bağlantının
/// veritabanındaki müşterisi, Source = Receipt) okumadan sonra commit olan gönderimi yakalar; kesmeden sonra commit edeni
/// gönderimin kendi denetimi (<see cref="ShopperCustomerResolver.ClearIfLinkChangedAsync"/>) temizler. Müşteri senkronu
/// kesme olan partide işlem açar, birleştirme işi grubun işleminde koşar
/// (<c>PaymentSubmitConcurrencyTests.Kesmenin_okumasindan_sonra_commit_olan_gonderim_musterisiz_kalir</c> iki sırayı
/// sabitler). Yazım düzeltmesi aynı küme UPDATE'ini düzeltmenin işleminde, ikinci kaydından sonra koşar (geç yazım
/// süpürmesi de kendi işleminde); kesme kilitlenme kurbanı olursa düzeltme işlemini geri alıp 409 <c>stale</c> döner, hiçbir
/// şey yazılmaz.</para>
/// </summary>
public sealed class BankPaymentTraces(LicenseDbContext db)
{
    /// <summary>
    /// Ödemelerin müşterisi (sınıf özeti, "Dekontun müşterisi"): ödeme Id'si → çözülen asıl kayıt; saklı Id boşsa ya da zincir
    /// geçici kopyadan kanıtsız geçiyorsa null (bilinmeyen). Ödemeler <paramref name="licenseId"/>'nin olmalıdır. Zincirler tek
    /// toplu okumayla izlenir; geçici kopyadan geçmeyen zincirin müşterisi kuralda zincirin varışıdır, ek sorgu atılmaz.
    /// Geçici kopyadan geçen zincir <see cref="ShopperCustomerResolver.ResolveLinkAsync"/>'e gider, aynı saklı Id ve shopper
    /// için bir kez.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, Guid?>> CustomersOfAsync(
        Guid licenseId, IReadOnlyCollection<Payment> payments, CancellationToken ct)
    {
        var stored = payments.Where(p => p.WpfCustomerId is not null).Select(p => p.WpfCustomerId!.Value).Distinct().ToList();
        var chains = await new CustomerIdResolver(db).ChainOfAsync(licenseId, stored, ct);

        // Telefon yalnız zinciri geçici kopyadan geçen dekontun shopper'ından okunur; öbür zincirde kural onu kullanmaz.
        var proving = payments
            .Where(p => p.WpfCustomerId is { } id && chains[id].ViaProvisionalCopy && p.ShopperId is not null)
            .Select(p => p.ShopperId!.Value)
            .Distinct()
            .ToList();
        var phones = new Dictionary<Guid, (string? Phone, DateTimeOffset? VerifiedAt)>();
        if (proving.Count > 0)
            foreach (var shopper in await db.Shoppers
                         .Where(s => proving.Contains(s.Id))
                         .Select(s => new { s.Id, s.Phone, s.PhoneVerifiedAt })
                         .ToListAsync(ct))
                phones[shopper.Id] = (shopper.Phone, shopper.PhoneVerifiedAt);

        var resolved = new Dictionary<(Guid Stored, Guid? Shopper), Guid?>();
        var customers = new Dictionary<Guid, Guid?>(payments.Count);
        foreach (var payment in payments)
        {
            if (payment.WpfCustomerId is not { } storedId)
            {
                customers[payment.Id] = null;
                continue;
            }
            // Geçici kopyadan geçmeyen zincirde kuralın sonucu zincirin varışıdır (ShopperCustomerResolver özeti;
            // ShopperCustomerResolverTests.Gecici_olmayan_kopya_asil_kayda_cozulur_gecici_asil_kayit_kendisidir sabitler).
            // ResolveLinkAsync aynı zinciri saklı Id başına yeniden okurdu.
            if (!chains[storedId].ViaProvisionalCopy)
            {
                customers[payment.Id] = chains[storedId].Canonical;
                continue;
            }
            if (!resolved.TryGetValue((storedId, payment.ShopperId), out var customer))
            {
                var (phone, verifiedAt) = payment.ShopperId is { } shopperId && phones.TryGetValue(shopperId, out var proof)
                    ? proof
                    : default;
                customer = await ShopperCustomerResolver.ResolveLinkAsync(db, licenseId, storedId, phone, verifiedAt, ct);
                resolved[(storedId, payment.ShopperId)] = customer;
            }
            customers[payment.Id] = customer;
        }
        return customers;
    }

    /// <summary>
    /// Havalenin (a) ve (b) izleri ve adayları (sınıf özeti): aynı tutar, ödeme anı <paramref name="occurredAt"/> ±2 gün
    /// (sınır dahil), müşterisi <paramref name="person"/>'ın bir kaydı ya da bilinmeyen; <paramref name="person"/> null ise
    /// (öneri yok) yalnız bilinmeyen.
    /// </summary>
    public async Task<TransferTraces> ForTransferAsync(
        Guid licenseId, PersonRef? person, decimal amount, DateTimeOffset occurredAt, CancellationToken ct)
    {
        var (windowStart, windowEnd) = PaymentMatchReconciler.CandidateWindowBounds(occurredAt);
        var payments = await db.Payments.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.Amount == amount && p.PaidAt >= windowStart && p.PaidAt <= windowEnd
                        && (p.Status == PaymentStatus.Pending
                            || (p.Status == PaymentStatus.Approved && p.BankTransactionId == null
                                && !db.PaymentMatches.Any(m => m.PaymentId == p.Id))))
            .ToListAsync(ct);
        var customers = await CustomersOfAsync(licenseId, payments, ct);
        var receipts = payments
            .Where(p => customers[p.Id] is not { } customer || (person is not null && person.Members.Contains(customer)))
            .OrderBy(p => p.PaidAt).ThenBy(p => p.Id)
            .Select(p => new ReceiptCandidate(p.Id, p.Status, p.Amount, p.PaidAt, customers[p.Id]))
            .ToList();
        return new TransferTraces(
            receipts.Any(r => r.Status == PaymentStatus.Pending),
            receipts.Any(r => r.Status == PaymentStatus.Approved),
            receipts);
    }

    /// <summary>
    /// Dekont onayının Aynı/Ayrı ödeme adayları (tasarım §4.4, §2.7: üç hâlde de; S3b planı Görev 10, Karar 11 a-c): aynı tutar,
    /// ödeme anı <paramref name="paidAt"/> ±2 gün (sınır dahil; <see cref="PaymentMatchReconciler.CandidateWindow"/>), banka
    /// kaynaklı onaylı ödeme (<c>Approved</c> ∧ <see cref="Payment.ApprovalSource"/> <see cref="PaymentApprovalSource.BankHuman"/> ya
    /// da <see cref="PaymentApprovalSource.BankAuto"/>: banka satırı ve "Evet" dekontu; <c>ClosedByReceipt</c> dekontu ve düz dekont
    /// onayı değil), <paramref name="excludePaymentId"/> hariç. Arama §4.4'ün lafzıyla: <paramref name="person"/> doluysa (dekontun
    /// kişisi çözüldü) yalnız müşterisi (<see cref="CustomersOfAsync"/>) o kişinin bir kaydı olan ödeme, müşterisi bilinmeyen değil
    /// (sabit fiyatlı satışta aynı tutarda çok dekont olur: müşterisiz tek onay her dekonta seçim sordururdu); boşsa lisansın bütün
    /// banka kaynaklı ödemeleri, müşterisizler dahil. Ödeme anı (eşitlikte Id) sırasıyla.
    /// <para><b>Kilitli okuma (Karar 11 c).</b> <c>Payments</c> <c>READCOMMITTEDLOCK</c> ile okunur
    /// (<see cref="ReadCommittedLock.WithReadCommittedLock{T}"/>): RCSI'da düz okuma uçuştaki (commit olmamış) "Evet"in banka
    /// satırını görmez, dekont aynı parayı ikinci kez onaylardı; kilitli okuma onun satır kilidinde bekler ve commit'ten sonra
    /// görür. Okuma bittikten sonra kilit tutulmaz; çağıran onu kendi yazımlarından önce yapar (sonrasında kilitlenmeye açılırdı).
    /// InMemory'de kilit yoktur. İzlemez, yazmaz.</para>
    /// <para><b>Yalnız harekete bağlı ödeme (inceleme bulgusu).</b> Banka kaynaklı onaylı ödemenin
    /// <see cref="Payment.BankTransactionId"/>'si hep doludur: <see cref="PaymentApprovalSource.BankHuman"/> yazan iki yol (banka
    /// satırı ve "Bu dekontu onayla") onu aynı anda yazar; onu boşaltan tek yol geri almadır, o da ödemeyi <c>Pending</c> yapıp
    /// kaynağı boşaltır; alanın FK'sı yok, hareket silinince değer kalır. <see cref="PaymentApprovalSource.BankAuto"/>'yu bugün hiçbir
    /// yol yazmaz: yazacak yol (S6) aynı değişmezi korumalı, yoksa onun ödemesi aday olmaz. Süzgeç sonucu değiştirmez, kilitli okumayı
    /// daraltır: sorgu filtreli <c>(LicenseId, BankTransactionId)</c> indeksini kullanır, lisansın yalnız harekete bağlı ödemelerini
    /// okur. Süzgeçsiz okuma lisansın bütün onaylı dekontlarını kilitli okur, bayrak kapalıyken de her dekont onayında WPF
    /// <c>payments/sync</c>'in (onaylı dekontlara 200 satıra dek tek işlemde yazar) kilitlerinde beklerdi; bedeli lisansın geçmişiyle
    /// büyürdü. Uçuştaki "Evet"in INSERT'i ve "Bu dekontu onayla"nın UPDATE'i filtreli indekse X kilitli anahtar ekler: kilitli okuma
    /// onu yine bekler (Karar 11 c).</para>
    /// </summary>
    public async Task<IReadOnlyList<BankApprovedCandidate>> BankApprovedLikeAsync(Guid licenseId, PersonRef? person,
        decimal amount, DateTimeOffset paidAt, Guid excludePaymentId, CancellationToken ct)
    {
        var (windowStart, windowEnd) = PaymentMatchReconciler.CandidateWindowBounds(paidAt);
        var payments = await db.Payments.WithReadCommittedLock().AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.BankTransactionId != null && p.Id != excludePaymentId
                        && p.Status == PaymentStatus.Approved
                        && (p.ApprovalSource == PaymentApprovalSource.BankHuman || p.ApprovalSource == PaymentApprovalSource.BankAuto)
                        && p.Amount == amount && p.PaidAt >= windowStart && p.PaidAt <= windowEnd)
            .ToListAsync(ct);
        if (payments.Count == 0) return [];
        var customers = person is null ? null : await CustomersOfAsync(licenseId, payments, ct);
        return payments
            .Where(p => customers is null || (customers[p.Id] is { } customer && person!.Members.Contains(customer)))
            .OrderBy(p => p.PaidAt).ThenBy(p => p.Id)
            .Select(p => new BankApprovedCandidate(p.Id, p.Amount, p.PaidAt, p.ApprovalSource!.Value))
            .ToList();
    }

    /// <summary>
    /// (c) (sınıf özeti): <paramref name="since"/>'ten (dahil) bu yana onaylanmış, hâlâ onaylı, müşterisi
    /// <paramref name="person"/>'ın bir kaydı (bilinmeyen sayılmaz) ve geri alınmamış tahsisi olmayan ödemelerin Id'leri, onay
    /// anı (eşitlikte Id) sırasıyla. Alt sınırsız okuma <see cref="DateTimeOffset.MinValue"/> ile.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> UnallocatedApprovedAsync(
        Guid licenseId, PersonRef person, DateTimeOffset since, CancellationToken ct)
    {
        // Kişiye zincirle varabilen saklı Id'ler: kayıtları ve onlara yönlenen kopyalar (CustomerIdResolver.CopiesOfAsync,
        // ChainOfAsync'in tersi). Süzgeç sonucu değiştirmez, yalnız daraltır: başka saklı Id kişinin bir kaydına çözülemez;
        // alt sınırsız okumada lisansın bütün onaylı ödemeleri tek tek çözülmez.
        var reachable = person.Members
            .Concat(await new CustomerIdResolver(db).CopiesOfAsync(licenseId, person.Members, ct))
            .Select(id => (Guid?)id)
            .ToList();
        var payments = await db.Payments.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.Status == PaymentStatus.Approved && p.ApprovedAt >= since
                        && reachable.Contains(p.WpfCustomerId)
                        && !db.PaymentExpectationAllocations.Any(a => a.PaymentId == p.Id && a.ReversedAt == null))
            .ToListAsync(ct);
        var customers = await CustomersOfAsync(licenseId, payments, ct);
        return payments
            .Where(p => customers[p.Id] is { } customer && person.Members.Contains(customer))
            .OrderBy(p => p.ApprovedAt).ThenBy(p => p.Id)
            .Select(p => p.Id)
            .ToList();
    }
}
