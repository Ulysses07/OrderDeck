using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.ShopperLinking;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// <c>POST api/panel/customers/{wrongId}/username-fixes</c> gövdesi (spec 2026-12-22 §16-3). Alanlar panelin önizlemesinden
/// gelir; biçim hataları her şeyden önce denetlenir (<see cref="UsernameFixService.ApplyAsync"/>).
/// </summary>
/// <param name="RequestId">Panelin istemcide ürettiği istek kimliği; aynı istek ilk sonucu alır. Yok ya da boş GUID: 400
/// <c>invalid-request</c>.</param>
/// <param name="Into">R'nin Id'si; GUID değilse 404 (önizlemeyle aynı).</param>
/// <param name="WrongVersion">T'nin önizlemedeki sürüm belirteci (<see cref="UsernameFixPreviewDto.WrongVersion"/>): 8 baytlık
/// base64; değilse 400 <c>invalid-request</c>.</param>
/// <param name="RealVersion">R'nin sürüm belirteci, aynı biçimde.</param>
/// <param name="Choices">Çakışan birimlerin seçimleri (<see cref="UsernameFixFieldRules.ConflictsOf"/>); çakışma yoksa boş
/// olabilir. Çakışan birimin seçimi eksik ya da geçersizse 400 <c>invalid-request</c>. Telefon seçimi yoktur.</param>
public sealed record UsernameFixRequest(
    Guid? RequestId, string? Into, string? WrongVersion, string? RealVersion, UsernameFixChoices? Choices);

/// <summary>Uygulamanın 200 gövdesi (spec §16-3); tekrar da aynı gövdeyi alır.</summary>
/// <param name="RequestId">İstekteki kimlik, aynen.</param>
/// <param name="CanonicalId">Düzeltmeden sonra açılacak kart: T'nin zincirinin güncel ucu ("N" hex).</param>
/// <param name="AliasId">T'nin takma adı (kaldırılmış da olsa); T bu uçtan önce takma adsız R'ye kopya olmuşsa boş.</param>
public sealed record UsernameFixResult(Guid RequestId, string CanonicalId, Guid? AliasId);

/// <summary>Düzeltmeyi yapan (spec §13 denetim): kiracı, onun e-postası, eleman (sahipte boş) ve istemci adresi.</summary>
public sealed record UsernameFixActor(Guid CustomerId, string Email, Guid? OperatorId, string? Ip);

/// <summary>
/// Uygulamanın sonucu: <see cref="Result"/> ya da <see cref="Error"/>'dan biri doludur. <see cref="Error"/> bir
/// <see cref="UsernameFixReasons"/> kodudur: <c>not-found</c> 404; <c>invalid-request</c> 400; <c>busy</c>, <c>stale</c>,
/// <c>not-eligible</c> (+ <see cref="Reasons"/>), <c>different-license</c>, <c>already-merged-elsewhere</c>
/// (+ <see cref="CanonicalId"/>, T'nin güncel asıl kaydı) 409.
/// </summary>
public sealed record UsernameFixOutcome(
    UsernameFixResult? Result, string? Error, IReadOnlyList<string>? Reasons = null, Guid? CanonicalId = null);

/// <summary>
/// Yazım düzeltmenin uygulaması (spec 2026-12-22 §7, §8, §10): T, operatörün seçtiği R'nin kopyası olur. Tek işlemde, sırası
/// kesin:
/// <list type="number">
///   <item>Tekrar, kilitsiz (<see cref="RepeatAsync"/>): (T, R) düzeltme kaydı varsa ya da T zaten R'nin kopyasıysa ilk sonuç
///   döner.</item>
///   <item>Özne kilitsiz okunur (bilinmeyen satır 404, farklı lisans 409 <c>different-license</c>; ancak ondan sonra T başka
///   bir hedefe kopyaysa 409 <c>already-merged-elsewhere</c>). İşlem açılır; kilit kümesi (<see cref="LockSetOf"/>) müşteri
///   kilidinde özel kipte, tek bütçeyle (<see cref="CustomerLockTimeout"/>), sonra T ve R kargo kilidinde alınır. İkisinin de
///   zaman aşımı 409 <c>busy</c>.</item>
///   <item>İzleyici temizlenir, özne kilit altında yeniden okunur (<c>hold: true</c>) ve 1. adım yinelenir: eşzamanlı eş istek
///   burada ilk sonucu alır. Kilit kümesi değiştiyse ya da sürüm belirteçleri T'nin ve R'nin <c>ChangeSeq</c>'ini tutmuyorsa
///   409 <c>stale</c>; ret kodu varsa (<see cref="UsernameFixSubjectReader.ReasonsAsync"/>) 409 <c>not-eligible</c>.</item>
///   <item>Çakışan birimin seçimi eksik ya da geçersizse 400 <c>invalid-request</c>.</item>
///   <item>R'ye önce alanlar (<see cref="UsernameFixFieldRules.Write"/>), sonra grup (<see cref="UsernameFixGroupRule.WriteAsync"/>;
///   VEYA'lanan kara liste gruba da yayılır) yazılır. Birleştirme çekirdeği (<see cref="CustomerMergeCore.ApplyMergeAsync"/>)
///   önizlemenin otomatik sonuçlarıyla aynı seçenekle (<see cref="UsernameFixFieldRules.ExcludedUnits"/> dışarıda) kalan
///   birimleri damga kuralıyla aktarır, R'yi İLK kayıtla yazar, T'yi boşaltıp yönlendirir ve başvurularını (siparişler ve kargo
///   dosyaları dahil) taşır.</item>
///   <item>Sırası kesin. Önce Shopper bağları, veritabanında hâlâ T'deyken ve R'nin yeni telefonuna karşı
///   (<see cref="UsernameFixLinks.ReproveAsync"/>): taşınan bağ yeniden kanıtlanır, kanıtlamayan beklemeye düşer ve dekontu
///   kesilir; R'yi kanıtlayan bekleyen bağ R'ye bağlanır. İkinci kayıt T'yi ve taşınanları yazar: T'nin ChangeSeq'i R'ninkinden
///   büyük olur. Kayıttan sonra, aynı işlemde, kesilen bağların küme UPDATE'i
///   (<see cref="CustomerIdentityMerger.ClearUnboundPaymentsAsync"/>): okumadan sonra commit olmuş dekontu da boşaltır. Commit.
///   Commit'ten sonra bağlanan Shopper'ların dekontları türetme kuralıyla yeniden yazılır
///   (<see cref="ShopperCustomerResolver.TryRederivePaymentsAsync"/>; yazım koşulludur, düşerse yanıt değişmez).</item>
/// </list>
/// Gövde denetimi her şeyden önce gelir: <c>into</c> GUID değilse 404 (önizlemeyle aynı), <c>requestId</c> yok ya da boşsa ya
/// da sürüm belirteçleri 8 baytlık base64 değilse 400. Kapatma anahtarını ve T'nin Id'sini denetleyici denetler. Hiçbir ret bir
/// şey yazmaz: kilitli bölümdeki ret kayıttan önce, commit etmeden döner ve işlem geri alınır. Günlükte yalnız Id ve sayı.
/// </summary>
public sealed class UsernameFixService(
    LicenseDbContext db,
    UsernameFixSubjectReader subjects,
    CustomerMergeCore mergeCore,
    CustomerIdentityMerger merger,
    UsernameFixLinks links,
    CustomerIdResolver customerIds,
    TcknProtector tckn,
    ILogger<UsernameFixService> logger)
{
    /// <summary>Müşteri kilitlerinin bütün küme için bekleme süresi (spec §10 adım 1, §20): kısa, dolarsa 409 <c>busy</c> ve
    /// yeniden denemek güvenlidir. Kargo kilidi kendi sınırını (<see cref="SalesCommandLock.DefaultTimeout"/>) kullanır.</summary>
    public static readonly TimeSpan CustomerLockTimeout = TimeSpan.FromSeconds(2);

    private static readonly UsernameFixChoices NoChoices = new(null, null, null, null);

    /// <summary>T → R düzeltmesi; sıra sınıf özetinde.</summary>
    /// <param name="actor">Düzeltmeyi yapan; okumalar onun kiracısıyla süzülür.</param>
    /// <param name="wrongId">T.</param>
    /// <param name="request">Gövde.</param>
    /// <param name="ct">İptal.</param>
    public async Task<UsernameFixOutcome> ApplyAsync(
        UsernameFixActor actor, Guid wrongId, UsernameFixRequest request, CancellationToken ct)
    {
        if (!Guid.TryParse(request.Into, out var realId)) return Failed(UsernameFixReasons.NotFound);
        if (request.RequestId is not { } requestId || requestId == Guid.Empty
            || !UsernameFixPreviewService.TryParseVersion(request.WrongVersion, out var wrongVersion)
            || !UsernameFixPreviewService.TryParseVersion(request.RealVersion, out var realVersion))
            return Failed(UsernameFixReasons.InvalidRequest);
        var tenant = actor.CustomerId;

        // 1. Tekrar, kilitsiz.
        if (await RepeatAsync(tenant, wrongId, realId, requestId, ct) is { } repeated) return Succeeded(repeated);

        // 2. Özne kilitsiz; okunamayan özne kopya denetiminden önce.
        var read = await subjects.ReadAsync(tenant, wrongId, realId, hold: false, ct);
        if (read is UsernameFixSubjectResult.DifferentLicense) return Failed(UsernameFixReasons.DifferentLicense);
        if (read is not UsernameFixSubjectResult.Found { Subject: var subject }) return Failed(UsernameFixReasons.NotFound);
        if (subject.Wrong.MergedIntoId is not null) return await CopiedAsync(tenant, subject, requestId, ct);

        var locked = LockSetOf(subject);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            await SalesCommandLock.AcquireCustomersAsync(
                db, subject.LicenseId, locked, CustomerLockTimeout, ct, SalesCommandLock.ExclusiveMode);
            await SalesCommandLock.AcquireShipmentsAsync(db, subject.LicenseId, [N(wrongId), N(realId)], ct);
        }
        catch (SalesCommandRejection)
        {
            logger.LogInformation(
                "Yazım düzeltmesi müşteri ya da kargo kilidini süresinde alamadı (lisans {LicenseId}, T {WrongId}, {Count} müşteri); 409 busy",
                subject.LicenseId, wrongId, locked.Count);
            return Failed(UsernameFixReasons.Busy);
        }

        // 3. Kilit altında taze okuma: izlenen bayat örnek kimlik çözümüyle geri dönmesin.
        db.ChangeTracker.Clear();
        var heldRead = await subjects.ReadAsync(tenant, wrongId, realId, hold: true, ct);
        if (heldRead is UsernameFixSubjectResult.DifferentLicense) return Failed(UsernameFixReasons.DifferentLicense);
        if (heldRead is not UsernameFixSubjectResult.Found { Subject: var held }) return Failed(UsernameFixReasons.NotFound);
        if (held.Wrong.MergedIntoId is not null) return await CopiedAsync(tenant, held, requestId, ct);
        if (!LockSetOf(held).SetEquals(locked) || held.Wrong.ChangeSeq != wrongVersion || held.Real.ChangeSeq != realVersion)
            return Failed(UsernameFixReasons.Stale);
        var now = DateTimeOffset.UtcNow;
        var reasons = await subjects.ReasonsAsync(held, now, ct);
        if (reasons.Count > 0) return new UsernameFixOutcome(null, UsernameFixReasons.NotEligible, reasons);

        // 4. Seçimler.
        var choices = request.Choices ?? NoChoices;
        if (UsernameFixFieldRules.MissingChoices(held.Wrong, held.Real, choices, tckn).Count > 0)
            return Failed(UsernameFixReasons.InvalidRequest);

        // 5. R'ye alanlar, sonra grup; çekirdek R'yi ilk kayıtla yazar, T'nin yazımları izleyicide bekler.
        UsernameFixFieldRules.Write(held.Wrong, held.Real, choices, tckn, now);
        await UsernameFixGroupRule.WriteAsync(db, held, now, ct);
        var counts = await mergeCore.ApplyMergeAsync(held.LicenseId, held.Real, [held.Wrong],
            new CustomerMergeOptions(Exclude: UsernameFixFieldRules.ExcludedUnits, SaveCanonicalFirst: true), ct);

        // 6. Bağlar, veritabanında hâlâ T'deyken; ikinci kayıt; kayıttan sonra kesilen bağların küme UPDATE'i; commit; bağlanan
        //    Shopper'ların dekontları.
        var linked = await links.ReproveAsync(
            held.LicenseId, wrongId, held.Real, WpfCustomerProjection.IdentityKeyOf(held.Wrong.Username), ct);
        await db.SaveChangesAsync(ct);
        await merger.ClearUnboundPaymentsAsync(linked.UnboundLinks, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        foreach (var shopperId in linked.BoundShopperIds)
            await ShopperCustomerResolver.TryRederivePaymentsAsync(db, shopperId, [held.LicenseId], logger, ct);

        logger.LogInformation(
            "Yazım düzeltmesi uygulandı (lisans {LicenseId}, T {WrongId} → R {RealId}): {Orders} sipariş, {Shipments} kargo dosyası, {Links} uygulama bağı, {Balances} bakiye taşındı; {Unbound} bağ R'yi kanıtlamadı, {Bound} bekleyen Shopper R'ye bağlandı",
            held.LicenseId, wrongId, realId, counts.Orders, counts.Shipments, counts.Links, counts.Balances,
            linked.UnboundLinks.Count, linked.BoundShopperIds.Count);
        return Succeeded(new UsernameFixResult(requestId, N(held.Real.Id), AliasId: null));
    }

    /// <summary>
    /// İstek tekrarı (spec §10): (T, R) düzeltme kaydı varsa ya da T zaten R'nin kopyasıysa ilk sonuç; <c>canonicalId</c> T'nin
    /// zincirinin güncel ucu (R sonradan birleşmişse onun asıl kaydı), <c>aliasId</c> T'nin takma adı (kaldırılmış da olsa),
    /// <c>requestId</c> istekteki. Kayıt, zincir düzleşip T doğrudan R'nin asıl kaydına yönlendiğinde de tekrarı tanır. T
    /// kiracının değilse ya da istek tekrar değilse null.
    /// </summary>
    private async Task<UsernameFixResult?> RepeatAsync(
        Guid tenant, Guid wrongId, Guid realId, Guid requestId, CancellationToken ct)
    {
        var wrong = await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.Id == wrongId && p.License.CustomerId == tenant)
            .Select(p => new { p.LicenseId, p.MergedIntoId })
            .FirstOrDefaultAsync(ct);
        if (wrong is null) return null;
        if (wrong.MergedIntoId != realId
            && !await db.CustomerUsernameFixRecords.AsNoTracking().AnyAsync(
                r => r.LicenseId == wrong.LicenseId && r.WrongCustomerId == wrongId && r.RealCustomerId == realId, ct))
            return null;

        var canonical = await customerIds.CanonicalOfAsync(wrong.LicenseId, wrongId, ct);
        var aliasId = await db.CustomerUsernameAliases.AsNoTracking()
            .Where(a => a.LicenseId == wrong.LicenseId && a.SourceCustomerId == wrongId)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);
        return new UsernameFixResult(requestId, N(canonical), aliasId);
    }

    /// <summary>T kopya: istek tekrarıysa ilk sonuç, değilse 409 <c>already-merged-elsewhere</c> ve T'nin güncel asıl kaydı.</summary>
    private async Task<UsernameFixOutcome> CopiedAsync(
        Guid tenant, UsernameFixSubject s, Guid requestId, CancellationToken ct) =>
        await RepeatAsync(tenant, s.Wrong.Id, s.Real.Id, requestId, ct) is { } repeated
            ? Succeeded(repeated)
            : new UsernameFixOutcome(null, UsernameFixReasons.AlreadyMergedElsewhere,
                CanonicalId: await customerIds.CanonicalOfAsync(s.LicenseId, s.Wrong.Id, ct));

    /// <summary>
    /// Düzeltmenin yazacağı ya da telefonuna dayandığı satırlar (spec §10 adım 1): T, R, iki kişinin canlı asıl üyeleri (S3'ün
    /// kişi düzeyi denetimi telefonlarını okur; kara liste onlara yayılır) ve grubu taşınacak üyeler.
    /// </summary>
    private static HashSet<Guid> LockSetOf(UsernameFixSubject s) =>
        s.WrongPerson.Concat(s.RealPerson).Concat(UsernameFixGroupRule.TargetOf(s).Moving)
            .Select(p => p.Id)
            .Append(s.Wrong.Id)
            .Append(s.Real.Id)
            .ToHashSet();

    private static UsernameFixOutcome Succeeded(UsernameFixResult result) => new(result, null);

    private static UsernameFixOutcome Failed(string error) => new(null, error);

    private static string N(Guid id) => id.ToString("N");
}
