using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank.Expectations;

/// <summary>
/// Tahsisin tek yazıcısı (banka havalesi spec'i 2026-10-10 §2.2, §4.2, §5.3; S3b planı Görev 6, Karar 8, 9, 13, 17): "Evet"in
/// ve dekont onayının tahsis birimlerini okuyucunun tahsis görüntüsünden kurar (<see cref="PersonExpectations.Allocation"/>),
/// kuralın satırlarını <c>Payment</c> tahsisi olarak yazar, tahsisi geri alır ve kayıt jetonlarını artırır. Tutarı kendisi
/// hesaplamaz: birimin kalanı, net tutarı ve parası gelmiş tutarı okuyucunun satırındandır, satırları kural verir
/// (<see cref="PaymentExpectationMath.AllocateConfirm"/>, <see cref="PaymentExpectationMath.AllocateReceipt"/>). Kaydetmez:
/// izleyiciye yazar, çağıranın tek SaveChanges'i (karar servisinin iskeleti: işlem, paylaşımlı karar kilidi) kaydeder; jeton
/// çakışması o kayıtta <see cref="DbUpdateConcurrencyException"/>'dır ve çağıran baştan kurar (§4.1: "yeniden yükle, deltayı
/// ekle" yok).
///
/// <para><b>Birim (§4.2, §2.2; Karar 8, 9).</b> Kişi×kapsam (yayının Guid'iyle normalleştirilmiş kapsam), Birleştir/Ayır
/// kapsamında kayıt (<see cref="AllocationRow.UnitKey"/>); tahsis birimin temsilcisine yazılır. Aynı birimin birden çok satırı
/// (en yeni <c>Delivered</c> ve ondan yeni <c>Unconfirmed</c>) aday olunca temsilci istek anına göre en yenisidir (müşteriye en son
/// istenen; S3a Karar 8h), birimin kalanı, net tutarı ve parası gelmiş tutarı onun satırındandır. Yalnız <c>session:</c> kapsamı
/// birimdir: <c>cumulative</c> ve <c>legacy</c> seçimi tahsis üretmez.</para>
///
/// <para><b>Kayıt jetonu (§5.3; Karar 8, 13, 17).</b> Tahsis yazan ya da geri alan her yol kişi×kapsamın vazgeçilmemiş bütün
/// kayıtlarının <see cref="PaymentRequestRecord.Version"/>'ını bir artırır; jeton artışının tek yeri burasıdır, karar servisinin
/// yolları yalnız çağırır. Toplam kişi×kapsam düzeyindedir: yalnız seçilen kaydın jetonu aynı kapsamın öbür kaydını seçen
/// eşzamanlı onayı görmezdi. Yazımda kayıtlar izlenerek yüklenir ve jetonun özgün değeri okuyucunun gördüğü sürüme çekilir:
/// izlenen yeniden okumanın sürümüyle artsaydı RCSI'da okumadan sonra commit olan tahsisi ya da <c>finish</c>'i görmeden geçerdi.
/// Okunan bir kayıt yazımdan önce silinmişse (lisans silmesi) jeton tutmaz, aynı istisna atılır. Geri almada kapsam kümesi taze
/// okunur (<see cref="ScopeRecordsAsync"/>); tahsisin kendisi <see cref="PaymentExpectationAllocation.ReversedAt"/> jetonuyla
/// korunur (Karar 20): aynı tahsisi geri alan iki yoldan kaybedenin kaydı düşer.</para>
/// </summary>
public sealed class PaymentAllocationWriter(LicenseDbContext db)
{
    /// <summary>
    /// "Evet"in birimleri (Karar 8): seçilen kayıtların <c>session:</c> kapsamlı olanları, süresi geçmiş ya da güvenilmez olsa da
    /// (§4.2: yayıncı işaretli satırı seçebilir); birim başına temsilci seçilenlerin istek anına göre en yenisi. Okunmayan Id
    /// birim üretmez (seçimin listede olduğunu çağıran sınar, Karar 5).
    /// </summary>
    /// <param name="p">Seçilen müşterinin kişisinin okuması.</param>
    /// <param name="selected">Seçilen kayıtlar (<c>paymentRequests</c>).</param>
    /// <returns>Birimler, istek anı (eşitlikte temsilcinin Id'si) sırasıyla.</returns>
    public static IReadOnlyList<AllocationUnit> ConfirmUnits(PersonExpectations p, IReadOnlyCollection<Guid> selected)
    {
        var chosen = selected.ToHashSet();
        return UnitsOf(p.Allocation.Where(r => r.Session && chosen.Contains(r.RecordId)));
    }

    /// <summary>
    /// Dekont onayının aday birimleri (Karar 9): okunan <c>session:</c>, süresi geçmemiş, uygun ya da yalnız kümesi değiştiği için
    /// güvenilmez kayıtlar, listede olsun olmasın (<see cref="AllocationRow.Listed"/>'e bakılmaz: kalanı 0, siparişleri bağlı
    /// küçülmüş kayıt listelenmez ama adaydır, §4.2). Kişi dekontun kişisidir; bilinmiyorsa çağıran tahsis yazmaz.
    /// </summary>
    /// <param name="p">Dekontun kişisinin okuması.</param>
    /// <returns>Birimler, istek anı (eşitlikte temsilcinin Id'si) sırasıyla.</returns>
    public static IReadOnlyList<AllocationUnit> ReceiptUnits(PersonExpectations p) =>
        UnitsOf(p.Allocation.Where(r => r.Session && !r.Expired && (r.Eligible || r.OnlySetChanged)));

    /// <summary>
    /// Kuralın satırlarını yazar ve jetonları artırır (Karar 8; kaydetmez): her satır <paramref name="paymentId"/>'nin
    /// <c>Payment</c> tahsisidir (<c>CreatedAt = now</c>); jetonların kayıtları izlenerek yüklenir, <c>Version</c>'ın özgün değeri
    /// okunan sürüme çekilir ve bir artırılır. Satır yoksa da jetonlar artar (kalanı 0 ya da altındaki küçülmemiş seçim yalnız
    /// kargo adımına girer, ama seçimin kapsamı yine yazılmıştır).
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="paymentId">Tahsisin ödemesi (banka satırı ya da dekont).</param>
    /// <param name="lines">Kuralın satırları (<see cref="PaymentExpectationMath.AllocateConfirm"/>,
    /// <see cref="PaymentExpectationMath.AllocateReceipt"/>).</param>
    /// <param name="tokens">Birimlerin jetonları (<see cref="PersonExpectations.Tokens"/>); aynı kayıt birden çok kez gelirse
    /// en küçük sürüm sayılır.</param>
    /// <param name="now">Yazım anı.</param>
    /// <param name="ct">İptal.</param>
    public async Task WriteAsync(
        Guid licenseId, Guid paymentId, IReadOnlyList<AllocationLine> lines, IEnumerable<RecordToken> tokens,
        DateTimeOffset now, CancellationToken ct)
    {
        foreach (var line in lines)
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, PaymentId = paymentId, ExpectationId = line.RecordId,
                Kind = PaymentAllocationKind.Payment, Amount = line.Amount, CreatedAt = now,
            });
        await BumpAsync(licenseId, tokens, ct);
    }

    /// <summary>
    /// Tahsisleri geri alır (Karar 13, 17; kaydetmez): <c>ReversedAt = now</c>; her tahsisin kaydının kapsam kümesi
    /// (<see cref="ScopeRecordsAsync"/>) izlenerek yüklenir, <c>Version + 1</c>. Tahsisin kendi jetonu
    /// <see cref="PaymentExpectationAllocation.ReversedAt"/>'tir: tahsis okunduktan sonra başka bir yol geri aldıysa kayıt düşer.
    /// </summary>
    /// <param name="tracked">İzlenen, geri alınmamış tahsisler.</param>
    /// <param name="now">Geri alma anı.</param>
    /// <param name="ct">İptal.</param>
    /// <exception cref="ArgumentException">Tahsislerden biri zaten geri alınmış: anını ezmek denetim izini bozardı.</exception>
    public async Task ReverseAsync(
        IReadOnlyList<PaymentExpectationAllocation> tracked, DateTimeOffset now, CancellationToken ct)
    {
        if (tracked.Any(a => a.ReversedAt is not null))
            throw new ArgumentException("Geri alınmış tahsis yeniden geri alınmaz.", nameof(tracked));

        foreach (var allocation in tracked) allocation.ReversedAt = now;
        foreach (var license in tracked.GroupBy(a => a.LicenseId))
            await BumpAsync(
                license.Key,
                await ScopeRecordsAsync(license.Key, license.Select(a => a.ExpectationId).Distinct().ToList(), ct),
                ct);
    }

    /// <summary>
    /// Kayıtların kapsam kümesi (Karar 17; okuyucunun kişi kuralı): her kaydın kapsamındaki (yayının Guid'iyle normalleştirilmiş)
    /// ve üyeleri kaydın kişisiyle kesişen vazgeçilmemiş kayıtlar, okunan sürümle. Kaydın kişisi okuyucunun kuralıyla kurulur:
    /// GUID'li üyeler asıl kayda, asıl kayıtlar gruplarına (<see cref="PaymentExpectationReader.PersonOfAsync"/>); kayıtlar üye
    /// kesişimiyle, kopyalarla bulunur. Böylece okuyucunun o kişi×kapsam için verdiği jetonların hepsi buradadır; kaydın kendisi
    /// vazgeçilmişse kümede yoktur. İki kişiye kesişen kayıtta (Ayır) iki kişinin kayıtları da gelir: fazlası yalnız fazladan
    /// çakışmadır. İzlemesiz okur, yazmaz.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="recordIds">Kayıtlar (tahsislerin <c>ExpectationId</c>'leri); bulunmayan Id küme üretmez.</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Jetonlar, istek anı (eşitlikte Id) sırasıyla, tekil.</returns>
    public async Task<IReadOnlyList<RecordToken>> ScopeRecordsAsync(
        Guid licenseId, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        var ids = recordIds.Distinct().ToList();
        if (ids.Count == 0) return [];

        var origins = await db.PaymentRequestRecords.AsNoTracking()
            .Where(r => r.LicenseId == licenseId && ids.Contains(r.Id))
            .Select(r => new { r.Id, r.ScopeKey })
            .ToListAsync(ct);
        var members = (await db.PaymentRequestMembers.AsNoTracking()
                .Where(m => m.LicenseId == licenseId && ids.Contains(m.RecordId))
                .Select(m => new { m.RecordId, m.WpfCustomerId })
                .ToListAsync(ct))
            .Select(m => (m.RecordId, Id: PaymentPersonKey.TryParseGuid(m.WpfCustomerId, out var id) ? id : (Guid?)null))
            .Where(m => m.Id is not null)
            .ToLookup(m => m.RecordId, m => m.Id!.Value);
        var customerIds = new CustomerIdResolver(db);
        var people = new PaymentPersonResolver(db, customerIds);
        var canonical = await customerIds.CanonicalOfAsync(licenseId, members.SelectMany(g => g), ct);
        var persons = new Dictionary<Guid, PersonRef>();

        var found = new Dictionary<Guid, (DateTimeOffset StartedAt, int Version)>();
        foreach (var origin in origins)
        {
            var person = new HashSet<Guid>();
            foreach (var root in members[origin.Id].Select(m => canonical[m]).Distinct())
            {
                if (!persons.TryGetValue(root, out var rootPerson))
                    persons[root] = rootPerson = await PaymentExpectationReader.ReadPersonAsync(db, licenseId, root, ct);
                person.UnionWith(rootPerson.Members);
            }
            if (person.Count == 0) continue;

            var candidates = await PaymentExpectationReader.MemberRecordIdsAsync(db, people, licenseId, person, ct);
            var scope = PaymentExpectationReader.ScopeOf(origin.ScopeKey);
            var scoped = (await db.PaymentRequestRecords.AsNoTracking()
                    .Where(r => r.LicenseId == licenseId && candidates.Contains(r.Id)
                                && r.State != PaymentRequestState.Abandoned)
                    .Select(r => new { r.Id, r.ScopeKey, r.StartedAt, r.Version })
                    .ToListAsync(ct))
                .Where(r => string.Equals(PaymentExpectationReader.ScopeOf(r.ScopeKey), scope, StringComparison.Ordinal));
            foreach (var record in scoped) found[record.Id] = (record.StartedAt, record.Version);
        }

        return found
            .OrderBy(kv => kv.Value.StartedAt)
            .ThenBy(kv => kv.Key)
            .Select(kv => new RecordToken(kv.Key, kv.Value.Version))
            .ToList();
    }

    /// <summary>Okuyucunun satırlarından birimler (sınıf özeti, "Birim"): birim başına temsilci istek anına (eşitlikte Id'ye)
    /// göre en yeni satır; küçülmüş = etkin tutar net tutardan küçük.</summary>
    private static IReadOnlyList<AllocationUnit> UnitsOf(IEnumerable<AllocationRow> rows) =>
        rows
            .GroupBy(r => r.UnitKey, StringComparer.Ordinal)
            .Select(g => g.OrderBy(r => r.RequestedAt).ThenBy(r => r.RecordId).Last())
            .Select(r => new AllocationUnit(
                r.UnitKey, r.RecordId, r.RequestedAt, r.Remaining, r.NetAmount, r.Paid, Shrunk: r.Effective < r.NetAmount))
            .OrderBy(u => u.RequestedAt)
            .ThenBy(u => u.Representative)
            .ToList();

    /// <summary>Jetonların kayıtlarını izleyerek yükler, <c>Version</c>'ın özgün değerini okunan sürüme çeker ve bir artırır
    /// (sınıf özeti, "Kayıt jetonu"). Bulunmayan kayıt jetonun tutmadığıdır.</summary>
    private async Task BumpAsync(Guid licenseId, IEnumerable<RecordToken> tokens, CancellationToken ct)
    {
        var seen = new Dictionary<Guid, int>();
        foreach (var token in tokens)
            seen[token.Id] = seen.TryGetValue(token.Id, out var other) ? Math.Min(other, token.Version) : token.Version;
        if (seen.Count == 0) return;

        var ids = seen.Keys.ToList();
        var records = await db.PaymentRequestRecords
            .Where(r => r.LicenseId == licenseId && ids.Contains(r.Id))
            .ToListAsync(ct);
        if (records.Count != ids.Count)
            throw new DbUpdateConcurrencyException("Okunan bir ödeme isteği kaydı yazımdan önce silindi; jeton tutmuyor.");

        foreach (var record in records)
        {
            var version = db.Entry(record).Property(r => r.Version);
            version.OriginalValue = seen[record.Id];
            version.CurrentValue = seen[record.Id] + 1;
        }
    }
}
