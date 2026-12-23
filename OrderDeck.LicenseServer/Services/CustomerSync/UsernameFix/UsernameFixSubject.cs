using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin öznesi (spec 2026-12-22 §6, §8): aynı lisansta T (yanlış yazım) ile R (gerçek hesap) ve ikisinin kişisi.
/// Kişi satırın kendisi ve, satır asıl ve grupluysa, grubunun canlı asıl üyeleridir: silinmiş üye ve kopya girmez; grupsuz ya
/// da kopya satırın kişisi kendisidir. T ile R aynı gruptaysa iki kişi aynı kümedir. Projeksiyonlar okumanın <c>hold</c>'una
/// göre izlenir: kilit altında okunan özne yazılacak satırları taşır.
/// </summary>
/// <param name="LicenseId">İki satırın lisansı.</param>
/// <param name="Wrong">T.</param>
/// <param name="Real">R; T ile aynı hesap seçildiyse aynı örnek.</param>
/// <param name="WrongPerson">T'nin kişisi, T dahil.</param>
/// <param name="RealPerson">R'nin kişisi, R dahil.</param>
public sealed record UsernameFixSubject(
    Guid LicenseId,
    WpfCustomerProjection Wrong,
    WpfCustomerProjection Real,
    IReadOnlyList<WpfCustomerProjection> WrongPerson,
    IReadOnlyList<WpfCustomerProjection> RealPerson);

/// <summary>Öznenin hedefsiz hâli (aday arama): T ve kişisi, <see cref="UsernameFixSubject"/>'in kuralıyla, kilitsiz.</summary>
public sealed record UsernameFixWrong(Guid LicenseId, WpfCustomerProjection Wrong, IReadOnlyList<WpfCustomerProjection> Person);

/// <summary>
/// Öznenin okunuşu (<see cref="UsernameFixSubjectReader.ReadAsync"/>): <see cref="NotFound"/>, <see cref="DifferentLicense"/> ya
/// da <see cref="Found"/>. T'nin kopya olması burada ayrılmaz; onu çağıran özneden görür (409 <c>already-merged-elsewhere</c>).
/// </summary>
public abstract record UsernameFixSubjectResult
{
    private UsernameFixSubjectResult()
    {
    }

    /// <summary>T ya da R bu kiracının değil ya da sunucuda projeksiyonu yok: kodsuz 404. "Sunucuda yok" ile "başka kiracının"
    /// ayırt edilmez.</summary>
    public sealed record NotFound : UsernameFixSubjectResult;

    /// <summary>T ile R kiracının farklı lisanslarında: 409 <c>different-license</c>.</summary>
    public sealed record DifferentLicense : UsernameFixSubjectResult;

    /// <summary>İki satır da kiracının aynı lisansında.</summary>
    public sealed record Found(UsernameFixSubject Subject) : UsernameFixSubjectResult;
}

/// <summary>
/// Yazım düzeltmenin öznesinin ve ön koşullarının okuyucusu (spec 2026-12-22 §6, §8, §10). T ve R ham okunur
/// (<c>IgnoreQueryFilters</c>); <see cref="CustomerIdResolver.LocateForTenantAsync"/> kullanılmaz, çünkü kopyayı sessizce asıl
/// kayda çözer ve kopya T "R'yi R'ye birleştir"e dönerdi. Kiracı süzgeci lisansın sahibidir. Önizleme kilitsiz okur; uygulama
/// ucu müşteri kilitlerinden sonra <c>hold: true</c> ile yeniden okur ve ön koşulları yeniden denetler. Müşteri sorguları panel
/// denetleyicisinde değil burada durur (<c>PersonScopeConventionTests</c>).
/// </summary>
public sealed class UsernameFixSubjectReader(
    LicenseDbContext db, UsernameFixOpenRequests openRequests, UsernameAliasReader aliases)
{
    /// <summary>
    /// T ile R'nin öznesi. İki okumayla kurulur: kişilerin üyeleri <see cref="PersonMembership.GroupMembersAsync"/>'ten (yalnız
    /// Id, silinmişlik ve telefon), projeksiyonlar bu Id'lerle ayrıca. <paramref name="hold"/> ise satırlar ve üyeler
    /// <c>HOLDLOCK</c> ile okunur ve izlenir, değilse izlenmez.
    /// <para><b>Kilitli yeniden okumanın (<paramref name="hold"/>) iki ön koşulu</b> vardır; tutmazsa
    /// <see cref="InvalidOperationException"/> atar. (1) İlişkisel sağlayıcıda açık bir işlem: işlemsiz <c>HOLDLOCK</c> okuduğu
    /// kilidi ifadenin sonunda bırakır, kilit altındaki denetimi korumazdı. (2) İzleyicide projeksiyon yok (çağıran önce
    /// <c>ChangeTracker.Clear()</c> der): EF kimlik çözümü izlenen bayat örneği döndürürdü, sürüm denetimi hiç <c>stale</c>
    /// vermez ve kurallar bayat değerlere uygulanırdı.</para>
    /// </summary>
    /// <param name="tenantCustomerId">Kiracı (yayıncı hesabı).</param>
    /// <param name="wrongId">T.</param>
    /// <param name="realId">R; T'ye eşitse özne tek satırdır (<c>same-account</c>).</param>
    /// <param name="hold">Kilit altındaki yeniden okuma.</param>
    /// <param name="ct">İptal.</param>
    /// <exception cref="InvalidOperationException"><paramref name="hold"/> ve ön koşullardan biri tutmuyor.</exception>
    public async Task<UsernameFixSubjectResult> ReadAsync(
        Guid tenantCustomerId, Guid wrongId, Guid realId, bool hold, CancellationToken ct)
    {
        if (hold) EnsureHeldReadable();
        var rows = await RowsOfTenantAsync(tenantCustomerId, [wrongId, realId], hold, ct);
        if (!rows.TryGetValue(wrongId, out var wrong) || !rows.TryGetValue(realId, out var real))
            return new UsernameFixSubjectResult.NotFound();
        if (wrong.LicenseId != real.LicenseId) return new UsernameFixSubjectResult.DifferentLicense();

        var persons = await PersonsAsync(wrong.LicenseId, [wrong, real], hold, ct);
        return new UsernameFixSubjectResult.Found(
            new UsernameFixSubject(wrong.LicenseId, wrong, real, persons[wrong.Id], persons[real.Id]));
    }

    /// <summary>T'nin hedefsiz öznesi, <see cref="ReadAsync"/>'in aynı ham okumasıyla, kilitsiz; null = 404.</summary>
    public async Task<UsernameFixWrong?> ReadWrongAsync(Guid tenantCustomerId, Guid wrongId, CancellationToken ct)
    {
        var rows = await RowsOfTenantAsync(tenantCustomerId, [wrongId], hold: false, ct);
        if (!rows.TryGetValue(wrongId, out var wrong)) return null;
        var persons = await PersonsAsync(wrong.LicenseId, [wrong], hold: false, ct);
        return new UsernameFixWrong(wrong.LicenseId, wrong, persons[wrong.Id]);
    }

    /// <summary>
    /// Spec §6 tablosunun ret kodları (<see cref="UsernameFixReasons"/>), tablo sırasıyla, bulunanların hepsi; boşsa düzeltme
    /// uygundur. <c>same-account</c> tek başına döner. Üyeler ve telefonlar özneden gelir (kilit altında <c>hold: true</c> ile
    /// okunmuş); takma ad okuması kilitsizdir, yarışını takma ad indeksi tutar. Yalnız asıl T için sorulur: T kopyaysa
    /// <see cref="InvalidOperationException"/> atar, kopya sessizce yeniden birleştirilmesin (çağıran
    /// <c>already-merged-elsewhere</c>'i ya da tekrarı önce verir).
    /// <list type="bullet">
    ///   <item>Platform harf duyarsız karşılaştırılır (kimlik indeksinin SQL harmanı gibi; projeksiyonda zaten küçük harf).</item>
    ///   <item><c>phones-differ</c>: satır kuralı bağlayıcıdır, kişi kuralı yalnız ret ekler (S3). Telefon
    ///   <see cref="UsernameFixPhone.IsFilled"/> ile dolu sayılır: rakamı olmayan değer telefon değildir.</item>
    ///   <item><c>alias-exists</c>: T'nin anahtarında (<c>IdentityKeyOf(T.Username)</c>) kaldırılmamış takma ad.</item>
    ///   <item><c>open-payment-request</c>: T ile R aynı grupta değilken T'nin kendi satırının (ve kopyalarının) açık isteği;
    ///   grubun başka üyesinin isteği sayılmaz. R kopyaysa numarası sayılmaz (<see cref="UsernameFixGroupRule.RealGroupOf"/>):
    ///   bayat numarası T'ninkiyle aynı olsa da aynı grup değildir.</item>
    ///   <item><c>person-key-change-open-request</c>: <see cref="UsernameFixGroupRule.TargetOf"/>'un taşıdığı üyelerden birinin
    ///   bugünkü kişisinde açık istek.</item>
    /// </list>
    /// Açık istek okuması kilitsizdir; yarışını customer-sync kilidi tutar: ödeme isteğinin <c>begin</c>'i ve geri doldurması
    /// isteğin üyelerinin asıl kayıtlarını paylaşımlı kipte alır, uygulama ucu T, R, iki kişi ve taşınanları özel kipte tutarken
    /// bu soruyu sorar (<see cref="SalesCommandLock.CustomerResource"/>). Aynı kişi anahtarının açık kayıtları bir kez okunur:
    /// satır sorusu ve kişi sorusu aynı okumayı kullanır (taşınan üyenin kişisi çoğunlukla T'ninkidir).
    /// <para>Bilinçli kabul edilen kenar: ödeme isteğinin <c>finish</c>'i bu kilidi almaz (yeni kayıt açmaz, kaydın kişisini ve
    /// üyelerini değiştirmez), ama var olan kaydın durumunu ve tutarını yazar. Unconfirmed ve NetAmount'ı yazılmış, kalanı
    /// olmadığı için kapalı bir kayıt daha büyük NetAmount'lu ikinci bir <c>finish</c> ile yeniden açık olabilir; bu, soru ile
    /// commit arasına düşerse T'nin kaydı düzeltmeden sonra açık kalır. Pencere dar ve durum yapaydır: kapalıdan açığa geçiş
    /// yalnız Unconfirmed kaydın yeniden bitirilmesinde olur (<c>PaymentRequestRecordService.BackfillAsync</c> özeti).</para>
    /// </summary>
    /// <param name="s">Özne; T asıl kayıt.</param>
    /// <param name="now">Soru anı: açık isteğin canlı kirası ve süresi buna göre.</param>
    /// <param name="ct">İptal.</param>
    /// <exception cref="InvalidOperationException">T kopya.</exception>
    public async Task<IReadOnlyList<string>> ReasonsAsync(UsernameFixSubject s, DateTimeOffset now, CancellationToken ct)
    {
        var (wrong, real) = (s.Wrong, s.Real);
        if (wrong.MergedIntoId is not null)
            throw new InvalidOperationException(
                "Yazım düzeltmenin ret kodları yalnız asıl T için sorulur; kopya T'ye çağıran already-merged-elsewhere verir.");
        if (wrong.Id == real.Id) return [UsernameFixReasons.SameAccount];

        var reasons = new List<string>();
        if (!string.Equals(wrong.Platform, real.Platform, StringComparison.OrdinalIgnoreCase))
            reasons.Add(UsernameFixReasons.DifferentPlatform);
        if (real.MergedIntoId is not null) reasons.Add(UsernameFixReasons.RealNotCanonical);
        if (wrong.PurgedAt is not null) reasons.Add(UsernameFixReasons.WrongPurged);
        if (real.PurgedAt is not null) reasons.Add(UsernameFixReasons.RealPurged);
        if (wrong.CreatedByShopper) reasons.Add(UsernameFixReasons.WrongShopperCreated);
        if (real.CreatedByShopper) reasons.Add(UsernameFixReasons.RealShopperCreated);
        if (PhonesDiffer(s)) reasons.Add(UsernameFixReasons.PhonesDiffer);
        if (await AliasExistsAsync(s, ct)) reasons.Add(UsernameFixReasons.AliasExists);

        // Kişi anahtarı başına tek okuma: satır sorusu ve kişi sorusu aynı sonucu kullanır.
        var openOf = new Dictionary<string, IReadOnlyList<Guid>>(StringComparer.Ordinal);
        async Task<IReadOnlyList<Guid>> OpenOfAsync(WpfCustomerProjection canonical)
        {
            var key = PaymentPersonKey.ForCanonical(canonical.Id, canonical.GroupId);
            if (!openOf.TryGetValue(key, out var open))
                openOf[key] = open = await openRequests.OpenRecordIdsAsync(s.LicenseId, canonical.Id, now, ct);
            return open;
        }

        if (!UsernameFixGroupRule.SameGroup(wrong.GroupId, UsernameFixGroupRule.RealGroupOf(real))
            && await RowHasOpenAsync(s, OpenOfAsync, ct))
            reasons.Add(UsernameFixReasons.OpenPaymentRequest);
        if (await MovingPersonHasOpenAsync(s, OpenOfAsync)) reasons.Add(UsernameFixReasons.PersonKeyChangeOpenRequest);
        return reasons;
    }

    /// <summary>T'nin kendi satırının (ve kopyalarının) açık isteği (<see cref="UsernameFixOpenRequests.RowHasOpenAsync"/>'in
    /// kuralı): önce satırın kendi kayıtları, kişinin açık kayıtları yalnız kayıt varsa okunur.</summary>
    private async Task<bool> RowHasOpenAsync(
        UsernameFixSubject s, Func<WpfCustomerProjection, Task<IReadOnlyList<Guid>>> openOf, CancellationToken ct)
    {
        var own = await openRequests.OwnRecordIdsAsync(s.LicenseId, s.Wrong.Id, ct);
        if (own.Count == 0) return false;
        var open = await openOf(s.Wrong);
        return own.Any(open.Contains);
    }

    /// <summary>
    /// S3. Satır kuralı: T'nin ve R'nin telefonu dolu ve eşit değil. Kişi kuralı: iki kişinin canlı asıl üyelerinin telefon
    /// kümeleri ikisi de dolu ve ortak telefonu yok. T ile R aynı gruptaysa kümeler aynıdır, kişi kuralı ret eklemez; bir küme
    /// boşsa da eklemez.
    /// </summary>
    private static bool PhonesDiffer(UsernameFixSubject s)
    {
        if (UsernameFixPhone.IsFilled(s.Wrong.Phone) && UsernameFixPhone.IsFilled(s.Real.Phone)
            && !UsernameFixPhone.Same(s.Wrong.Phone, s.Real.Phone))
            return true;
        var wrongPhones = PhoneKeysOf(s.WrongPerson);
        var realPhones = PhoneKeysOf(s.RealPerson);
        return wrongPhones.Count > 0 && realPhones.Count > 0 && !wrongPhones.Overlaps(realPhones);
    }

    /// <summary>Kişinin canlı asıl üyelerinin boş olmayan telefon anahtarları; silinmiş üye ve kopya sayılmaz.</summary>
    private static HashSet<string> PhoneKeysOf(IEnumerable<WpfCustomerProjection> person) =>
        person
            .Where(m => m.PurgedAt is null && m.MergedIntoId is null)
            .Select(m => UsernameFixPhone.KeyOf(m.Phone))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

    private async Task<bool> AliasExistsAsync(UsernameFixSubject s, CancellationToken ct)
    {
        (string Platform, string IdentityKey) key = (s.Wrong.Platform, WpfCustomerProjection.IdentityKeyOf(s.Wrong.Username));
        return (await aliases.FindActiveAsync(s.LicenseId, [key], ct)).Count > 0;
    }

    /// <summary>Taşınan üyelerin bugünkü kişilerinden birinde açık istek var mı; aynı kişiye (aynı kişi anahtarı) bir kez
    /// sorulur.</summary>
    private static async Task<bool> MovingPersonHasOpenAsync(
        UsernameFixSubject s, Func<WpfCustomerProjection, Task<IReadOnlyList<Guid>>> openOf)
    {
        var (_, moving) = UsernameFixGroupRule.TargetOf(s);
        foreach (var member in moving.DistinctBy(m => PaymentPersonKey.ForCanonical(m.Id, m.GroupId)))
            if ((await openOf(member)).Count > 0)
                return true;
        return false;
    }

    /// <summary>Kilitli yeniden okumanın iki ön koşulu (<see cref="ReadAsync"/>): ilişkisel sağlayıcıda açık işlem, izleyicide
    /// projeksiyon yok.</summary>
    private void EnsureHeldReadable()
    {
        if (db.Database.IsRelational() && db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Kilitli yeniden okuma yalnız açık bir işlemin içinde yapılır.");
        if (db.ChangeTracker.Entries<WpfCustomerProjection>().Any())
            throw new InvalidOperationException(
                "Kilitli yeniden okumadan önce izleyici temizlenmelidir (ChangeTracker.Clear): izlenen satır bayat döner.");
    }

    /// <summary>Projeksiyonlar, kopyalar dahil; <paramref name="hold"/> ise <c>HOLDLOCK</c> ile ve izlenerek.</summary>
    private IQueryable<WpfCustomerProjection> Projections(bool hold)
    {
        var rows = db.WpfCustomerProjections.WithHoldLock(hold).IgnoreQueryFilters();
        return hold ? rows : rows.AsNoTracking();
    }

    /// <summary>Verilen Id'lerin kiracıya ait satırları (lisansın sahibi kiracı), Id'ye göre.</summary>
    private async Task<Dictionary<Guid, WpfCustomerProjection>> RowsOfTenantAsync(
        Guid tenantCustomerId, IReadOnlyCollection<Guid> ids, bool hold, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        return await Projections(hold)
            .Where(p => wanted.Contains(p.Id) && p.License.CustomerId == tenantCustomerId)
            .ToDictionaryAsync(p => p.Id, ct);
    }

    /// <summary>Verilen satırların kişileri (satır → satır ve grubunun canlı asıl üyeleri); aynı grup bir kez okunur, okunmuş
    /// satırlar yeniden okunmaz.</summary>
    private async Task<Dictionary<Guid, IReadOnlyList<WpfCustomerProjection>>> PersonsAsync(
        Guid licenseId, IReadOnlyList<WpfCustomerProjection> rows, bool hold, CancellationToken ct)
    {
        var membersOfGroup = new Dictionary<string, IReadOnlyList<PersonMembership.MemberRow>>(StringComparer.Ordinal);
        var memberIdsOf = new Dictionary<Guid, List<Guid>>();
        foreach (var row in rows)
        {
            if (memberIdsOf.ContainsKey(row.Id)) continue;
            var ids = new List<Guid> { row.Id };
            if (row.MergedIntoId is null && PersonMembership.IsGrouped(row.GroupId))
            {
                if (!membersOfGroup.TryGetValue(row.GroupId!, out var members))
                    membersOfGroup[row.GroupId!] = members =
                        await PersonMembership.GroupMembersAsync(db, licenseId, row.GroupId!, ct, hold);
                ids.AddRange(members.Where(m => !m.Purged && m.Id != row.Id).Select(m => m.Id));
            }
            memberIdsOf[row.Id] = ids;
        }

        var byId = rows.DistinctBy(r => r.Id).ToDictionary(r => r.Id);
        var missing = memberIdsOf.Values.SelectMany(ids => ids).Where(id => !byId.ContainsKey(id)).Distinct().ToList();
        if (missing.Count > 0)
            foreach (var member in await Projections(hold)
                         .Where(p => p.LicenseId == licenseId && missing.Contains(p.Id))
                         .ToListAsync(ct))
                byId[member.Id] = member;

        return memberIdsOf.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<WpfCustomerProjection>)kv.Value.Where(byId.ContainsKey).Select(id => byId[id]).ToList());
    }
}
