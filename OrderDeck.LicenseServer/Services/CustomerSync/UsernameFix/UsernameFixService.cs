using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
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
/// <param name="AliasId">Düzeltmenin yazdığı takma ad; tekrarda T'nin takma adı (kaldırılmış da olsa). T bu uçtan önce
/// takma adsız R'ye kopya olmuşsa boş.</param>
public sealed record UsernameFixResult(Guid RequestId, string CanonicalId, Guid? AliasId);

/// <summary>Düzeltmeyi yapan (spec §13 denetim): kiracı, işlemi yapanın e-postası (jetonun talebi: sahipte kiracının,
/// elemanda elemanın; denetim sütununun boyuna kırpılmış), eleman (sahipte boş) ve istemci adresi.</summary>
public sealed record UsernameFixActor(Guid CustomerId, string Email, Guid? OperatorId, string? Ip);

/// <summary>
/// Uygulamanın sonucu: <see cref="Result"/> ya da <see cref="Error"/>'dan biri doludur. <see cref="Error"/> bir
/// <see cref="UsernameFixReasons"/> kodudur: <c>not-found</c> 404; <c>invalid-request</c> 400; <c>busy</c>, <c>stale</c>,
/// <c>not-eligible</c> (+ <see cref="Reasons"/>), <c>different-license</c>, <c>already-merged-elsewhere</c>
/// (+ <see cref="CanonicalId"/>, T'nin güncel asıl kaydı) 409.
/// </summary>
public sealed record UsernameFixOutcome(
    UsernameFixResult? Result, string? Error, IReadOnlyList<string>? Reasons = null, Guid? CanonicalId = null);

/// <summary>Takma adın Kaldır'ının sonucu (<see cref="UsernameFixService.RemoveAliasAsync"/>; spec §16-4).</summary>
public enum UsernameAliasRemoval
{
    /// <summary>Kaldırıldı ya da zaten kaldırılmıştı: 204.</summary>
    Removed,

    /// <summary>Hesap ya da takma ad bulunamadı, takma ad başka lisansta ya da rotadaki kişinin değil: kodsuz 404.</summary>
    NotFound,

    /// <summary>Yazımın anahtar kilidi süresinde alınamadı (aynı anahtarda bir düzeltme ya da form alınışı sürüyor): 409
    /// <c>busy</c>. Hiçbir şey yazılmadı; yeniden denemek güvenlidir.</summary>
    Busy,
}

/// <summary>
/// Yazım düzeltmenin uygulaması (spec 2026-12-22 §7, §8, §9, §10, §13): T, operatörün seçtiği R'nin kopyası olur. Tek işlemde,
/// sırası kesin:
/// <list type="number">
///   <item>Tekrar, kilitsiz (<see cref="RepeatAsync"/>): (T, R) düzeltme kaydı varsa ya da T zaten R'nin kopyasıysa ilk sonuç
///   döner.</item>
///   <item>Özne kilitsiz okunur (bilinmeyen satır 404, farklı lisans 409 <c>different-license</c>; ancak ondan sonra T başka
///   bir hedefe kopyaysa 409 <c>already-merged-elsewhere</c>). İşlem açılır; önce lisansın banka karar kilidi
///   (<see cref="BankDecisionAppLock.Resource"/>) paylaşımlı kipte, sonra kilit kümesi (<see cref="LockSetOf"/>) müşteri
///   kilidinde özel kipte, tek bütçeyle (<see cref="CustomerLockTimeout"/>; karar kilidi de aynı uzunlukta ayrı bir
///   bekleme), sonra T ve R kargo kilidinde, en son T'nin yazımının anahtar kilidinde
///   (<see cref="SalesCommandLock.UsernameKeyResource"/>, özel kipte, aynı bütçe) alınır. Karar kilidi KVKK silmesiyle
///   (<c>ShopperPurgeService</c>, aynı kaynağı özel tutar) serileşir: düzeltme
///   silmenin okuması ile kaydı arasına giremez; silme önce commit ettiyse düzeltme R'yi kilit altında silinmiş ve değişmiş
///   okur (409), düzeltme önce commit ettiyse silme R'ye yazılanları ve T'den taşınanları kilitten sonra okur (bütün dal
///   düzeltmesi W8A madde 1; sıra <see cref="SalesCommandLock.CustomerResource"/>'ta). Müşteri kilidi ödeme isteğinin
///   <c>begin</c>'i ve geri doldurmasıyla (paylaşımlı, isteğin üyeleri) serileşir: açık istek denetimi ile commit arasında
///   T'ye istek yazılamaz. Anahtar kilidi form alınışıyla (paylaşımlı) serileşir: gönderim listesinin taraması
///   (<see cref="UsernameFixForms.MatchingAsync"/>) eşzamanlı alınan formu kaçırmaz, alınış da takma adı görür. Dördünün de
///   zaman aşımı 409 <c>busy</c>.</item>
///   <item>İzleyici temizlenir, özne kilit altında yeniden okunur (<c>hold: true</c>) ve 1. adım yinelenir: eşzamanlı eş istek
///   burada ilk sonucu alır. Kilit kümesi değiştiyse ya da sürüm belirteçleri T'nin ve R'nin <c>ChangeSeq</c>'ini tutmuyorsa
///   409 <c>stale</c>; ret kodu varsa (<see cref="UsernameFixSubjectReader.ReasonsAsync"/>) 409 <c>not-eligible</c>.</item>
///   <item>Çakışan birimin seçimi eksik ya da geçersizse 400 <c>invalid-request</c>.</item>
///   <item>T ile R'nin telefonları saklanır: gönderim listesi onlarla ayrılır, oysa alan yazımı R'ninkini doldurabilir ve
///   birleştirme T'ninkini boşaltır. R'ye önce alanlar (<see cref="UsernameFixFieldRules.Write"/>), sonra grup
///   (<see cref="UsernameFixGroupRule.WriteAsync"/>; VEYA'lanan kara liste gruba da yayılır) yazılır. Birleştirme çekirdeği
///   (<see cref="CustomerMergeCore.ApplyMergeAsync"/>) önizlemenin otomatik sonuçlarıyla aynı seçenekle
///   (<see cref="UsernameFixFieldRules.ExcludedUnits"/> dışarıda) kalan birimleri damga kuralıyla aktarır, R'yi İLK kayıtla
///   yazar, T'yi boşaltıp yönlendirir ve başvurularını (siparişler ve kargo dosyaları dahil) taşır.</item>
///   <item>Sırası kesin. Önce Shopper bağları, veritabanında hâlâ T'deyken ve R'nin yeni telefonuna karşı
///   (<see cref="UsernameFixLinks.ReproveAsync"/>): taşınan bağ yeniden kanıtlanır, kanıtlamayan beklemeye düşer ve dekontu
///   kesilir; R'yi kanıtlayan bekleyen bağ R'ye bağlanır. Sonra takma ad, kalıcı kayıt ve gönderim listesi izleyiciye eklenir
///   (<see cref="AddFixRecordAsync"/>). İkinci kayıt denetim satırının kendi kaydıdır
///   (<see cref="IAuditService.LogCustomerEventAsync"/>; servis ayrıca kaydetmez): T'yi, taşınanları, takma adı, kaydı,
///   listeyi ve denetim satırını birlikte yazar; T'nin ChangeSeq'i R'ninkinden büyük olur. Denetim servisi kaydetmediyse
///   (izleyicide değişiklik kaldıysa) <see cref="InvalidOperationException"/>: işlem geri alınır, yarım yazım olmaz (500).
///   Kayıttan sonra, aynı işlemde, kesilen bağların küme UPDATE'i
///   (<see cref="CustomerIdentityMerger.ClearUnboundPaymentsAsync"/>): okumadan sonra commit olmuş dekontu da boşaltır. Commit.
///   Commit'ten sonra bağlanan Shopper'ların dekontları türetme kuralıyla yeniden yazılır
///   (<see cref="ShopperCustomerResolver.TryRederivePaymentsAsync"/>; yazım koşulludur, düşerse yanıt değişmez).</item>
///   <item>3–6'nın yazımı commit'ten önce düşerse 409. Jeton çakışması (<see cref="DbUpdateConcurrencyException"/>) <c>stale</c>:
///   T'nin siparişine (<c>SyncVersion</c>) ya da kargo dosyasına (<c>Version</c>) aynı anda yazan, kilit almayan
///   <c>orders/sync</c>, <c>shipments/sync</c> ya da satış komutu; satırların kendi jetonları da. Kilitlenme kurbanı (1205,
///   <see cref="PersonBalance.IsDeadlock"/>; kesilen bağların küme UPDATE'i dekont gönderimiyle kilitlenebilir) <c>stale</c>.
///   Bakiye satırı açma yarışı (<see cref="PersonBalance.IsDuplicateBalanceRow"/>: R'nin bakiye satırı yokken birleştirme onu
///   izleyicide açar; kilit almayan bir yazıcı, panelin Bakiye Ekle'si gibi, arada açmışsa tekil indeks) <c>stale</c>.
///   IBAN bağının tekil indeksinin ihlali (<see cref="CustomerIbanIndex.IsViolation"/>: birleştirici R'nin aynı özetli ikiz
///   bağını okuduktan sonra banka yolu, müşteri kilidi almadan, R'ye aynı IBAN'ı öğretmişse T'nin bağını R'ye çeviren
///   güncelleme tekile çarpar) <c>stale</c>: bilgi değişti, yeniden deneme ikizi görür ve bağları tek satıra indirir.
///   Takma ad indeksinin ihlali (<see cref="CustomerUsernameAliasIndex.IsViolation(DbUpdateException)"/>: ön koşulun okumasından
///   sonra aynı anahtara yazılmış etkin takma ad) <c>not-eligible</c> + <c>alias-exists</c>. Hepsinde, ilişkisel sağlayıcıda,
///   işlem geri alınır ve hiçbir şey yazılmaz (R'nin ilk kaydı da); yeniden denemek güvenlidir. InMemory'de (testler) işlem
///   de atomik kayıt da yoktur: yanıt yine 409'dur, ama çakışmadan önce yazılanlar (R'nin ilk kaydı, ikinci kaydın çakışan
///   satırdan önceki satırları) kalır. Kişi kapsamlı satış komutları 2. adımın kargo kilidinde bekler, bu
///   yarışa girmez.</item>
///   <item>Commit'ten sonra geç yazım süpürmesi (<see cref="UsernameFixSweepJob"/>, spec §10): kilit almayan bir yazıcının
///   (panelin Bakiye Ekle'si gibi) T'yi commit'ten önce çözüp taşımanın okumasından sonra yazdığı kayıt kopyada kalmasın diye
///   önce, commit'in hemen ardından ve Shopper dekontlarının yeniden türetilmesinden önce (6. madde; satır kilidinde
///   bekleyebilir), <see cref="UsernameFixSweepJob.Delay"/> sonrasına zamanlanmış (Hangfire), yeniden türetmeden sonra bir kez
///   hemen. Düzeltme commit edilmiştir: ikisinin hatası günlüğe yazılır, yanıt 200 kalır (<see cref="ScheduleSweep"/>,
///   <see cref="SweepNowAsync"/>).</item>
/// </list>
/// Gövde denetimi her şeyden önce gelir: <c>into</c> GUID değilse 404 (önizlemeyle aynı), <c>requestId</c> yok ya da boşsa ya
/// da sürüm belirteçleri 8 baytlık base64 değilse 400. Kapatma anahtarını ve T'nin Id'sini denetleyici denetler. Hiçbir ret bir
/// şey yazmaz: kilitli bölümdeki ret kayıttan önce, düşen yazım commit'ten önce döner ve işlem geri alınır (ilişkisel
/// sağlayıcıda; 7. madde). Günlükte ve denetimde yalnız Id ve sayı.
///
/// <para>Takma adın "Kaldır"ı da buradadır (<see cref="RemoveAliasAsync"/>): denetleyici yalnız çağırır, takma ad tablosunu
/// yalnız bu klasör okur. Kaldır da yazımın anahtar kilidini özel kipte alır: düzeltmeyle ve form alınışıyla serileşir.</para>
/// </summary>
public sealed class UsernameFixService(
    LicenseDbContext db,
    UsernameFixSubjectReader subjects,
    CustomerMergeCore mergeCore,
    CustomerIdentityMerger merger,
    UsernameFixLinks links,
    UsernameFixForms forms,
    IAuditService audit,
    CustomerIdResolver customerIds,
    PersonScopeReader persons,
    TcknProtector tckn,
    UsernameFixSweepJob sweep,
    IBackgroundJobClient jobs,
    IOptionsMonitor<CustomerUsernameFixOptions> options,
    ILogger<UsernameFixService> logger)
{
    /// <summary>Müşteri kilitlerinin bütün küme için bekleme süresinin üretim varsayılanı (spec §10 adım 1, §20): kısa, dolarsa
    /// 409 <c>busy</c> ve yeniden denemek güvenlidir. Takma ad anahtarı kilidi de bunu kullanır, düzeltmede ve Kaldır'da
    /// (alınışın işlemi kısadır); kargo kilidi kendi sınırını (<see cref="SalesCommandLock.DefaultTimeout"/>) kullanır. Bütçe
    /// seçenekten okunur (<see cref="CustomerUsernameFixOptions.LockTimeout"/>, varsayılanı bu değer).</summary>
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
        var lockTimeout = options.CurrentValue.LockTimeout;
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            // Karar kilidi işlemin ilk kilidi (KVKK silmesiyle serileşme; sınıf özeti 2. madde): paylaşımlı, silme özel tutar.
            await SalesCommandLock.AcquireAsync(db, BankDecisionAppLock.Resource(subject.LicenseId), lockTimeout, ct,
                SalesCommandLock.SharedMode);
            await SalesCommandLock.AcquireCustomersAsync(
                db, subject.LicenseId, locked, lockTimeout, ct, SalesCommandLock.ExclusiveMode);
            await SalesCommandLock.AcquireShipmentsAsync(db, subject.LicenseId, [N(wrongId), N(realId)], ct);
            // T'nin yazımı hiçbir yerde yeniden yazılmaz: kilitsiz okumanın anahtarı kilitli okumanınkiyle aynıdır.
            await SalesCommandLock.AcquireAsync(db,
                SalesCommandLock.UsernameKeyResource(
                    subject.LicenseId, subject.Wrong.Platform, WpfCustomerProjection.IdentityKeyOf(subject.Wrong.Username)),
                lockTimeout, ct, SalesCommandLock.ExclusiveMode);
        }
        catch (SalesCommandRejection)
        {
            logger.LogInformation(
                "Yazım düzeltmesi karar, müşteri, kargo ya da takma ad anahtarı kilidini süresinde alamadı (lisans {LicenseId}, T {WrongId}, {Count} müşteri); 409 busy",
                subject.LicenseId, wrongId, locked.Count);
            return Failed(UsernameFixReasons.Busy);
        }

        // 3–6 kilit altında, tek işlemde. 7: commit'ten önce düşen yazım 409'dur (WriteRejected): jeton çakışması ve kilitlenme
        //    kurbanı stale, takma ad indeksinin ihlali not-eligible + alias-exists. İşlem geri alınır, hiçbir şey yazılmaz
        //    (ilişkisel sağlayıcıda).
        UsernameFixSubject held;
        CustomerIdentityMerger.RepointCounts counts;
        UsernameFixLinkResult linked;
        (CustomerUsernameAlias Alias, int Listed, int Conflicting) fix;
        try
        {
            // 3. Kilit altında taze okuma: izlenen bayat örnek kimlik çözümüyle geri dönmesin.
            db.ChangeTracker.Clear();
            var heldRead = await subjects.ReadAsync(tenant, wrongId, realId, hold: true, ct);
            if (heldRead is UsernameFixSubjectResult.DifferentLicense) return Failed(UsernameFixReasons.DifferentLicense);
            if (heldRead is not UsernameFixSubjectResult.Found { Subject: var fresh }) return Failed(UsernameFixReasons.NotFound);
            held = fresh;
            if (held.Wrong.MergedIntoId is not null) return await CopiedAsync(tenant, held, requestId, ct);
            if (!LockSetOf(held).SetEquals(locked) || held.Wrong.ChangeSeq != wrongVersion
                || held.Real.ChangeSeq != realVersion)
                return Failed(UsernameFixReasons.Stale);
            var now = DateTimeOffset.UtcNow;
            var reasons = await subjects.ReasonsAsync(held, now, ct);
            if (reasons.Count > 0) return new UsernameFixOutcome(null, UsernameFixReasons.NotEligible, reasons);

            // 4. Seçimler.
            var choices = request.Choices ?? NoChoices;
            if (UsernameFixFieldRules.MissingChoices(held.Wrong, held.Real, choices, tckn).Count > 0)
                return Failed(UsernameFixReasons.InvalidRequest);

            // 5. Telefonlar saklanır (gönderim listesi); R'ye alanlar, sonra grup; çekirdek R'yi ilk kayıtla yazar, T'nin
            //    yazımları izleyicide bekler.
            var (wrongPhone, realPhone) = (held.Wrong.Phone, held.Real.Phone);
            UsernameFixFieldRules.Write(held.Wrong, held.Real, choices, tckn, now);
            await UsernameFixGroupRule.WriteAsync(db, held, now, ct);
            counts = await mergeCore.ApplyMergeAsync(held.LicenseId, held.Real, [held.Wrong],
                new CustomerMergeOptions(Exclude: UsernameFixFieldRules.ExcludedUnits, SaveCanonicalFirst: true), ct);

            // 6. Bağlar, veritabanında hâlâ T'deyken; takma ad, kayıt ve liste; denetim satırı ikinci kaydı yapar; kayıttan
            //    sonra kesilen bağların küme UPDATE'i; commit. Bağlanan Shopper'ların dekontları commit'ten sonra.
            var aliasKey = WpfCustomerProjection.IdentityKeyOf(held.Wrong.Username);
            linked = await links.ReproveAsync(held.LicenseId, wrongId, held.Real, aliasKey, ct);
            fix = await AddFixRecordAsync(actor, held, aliasKey, counts, wrongPhone, realPhone, ct);
            await audit.LogCustomerEventAsync(
                actor.CustomerId, actor.Email, AuditEvents.CustomerUsernameFix, AuditTargets.Customer,
                actor.CustomerId.ToString(), AuditDetails(actor, held, counts, fix.Listed), actor.Ip, ct);
            // İkinci kaydı denetim satırının kaydı yapar (IAuditService: çağıranın işleminde kaydeder, istisnayı yutmaz).
            // Kaydetmediyse T'nin yönlendirmesi ve izler izleyicide kalmıştır, commit yalnız R'nin ilk kaydını yazardı:
            // istisna işlemi geri alır.
            if (db.ChangeTracker.HasChanges())
                throw new InvalidOperationException(
                    "Yazım düzeltmesinin ikinci kaydı yapılmadı: denetim servisi kaydetmedi; işlem geri alınır.");
            await merger.ClearUnboundPaymentsAsync(linked.UnboundLinks, ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        // Sıra önemli: DbUpdateConcurrencyException, DbUpdateException'dan türer.
        catch (DbUpdateConcurrencyException ex)
        {
            return WriteRejected(subject.LicenseId, wrongId, realId,
                $"eşzamanlı bir yazımla çakıştı ({ConcurrencyConflicts.EntityNamesOf(ex)})",
                Failed(UsernameFixReasons.Stale));
        }
        catch (DbUpdateException ex) when (CustomerUsernameAliasIndex.IsViolation(ex))
        {
            return WriteRejected(subject.LicenseId, wrongId, realId, "aynı anahtara arada yazılmış etkin takma ada çarptı",
                new UsernameFixOutcome(null, UsernameFixReasons.NotEligible, [UsernameFixReasons.AliasExists]));
        }
        catch (DbUpdateException ex) when (PersonBalance.IsDuplicateBalanceRow(ex))
        {
            return WriteRejected(subject.LicenseId, wrongId, realId, "R'nin arada açılan bakiye satırına çarptı",
                Failed(UsernameFixReasons.Stale));
        }
        catch (DbUpdateException ex) when (CustomerIbanIndex.IsViolation(ex))
        {
            return WriteRejected(subject.LicenseId, wrongId, realId, "R'ye arada öğretilen IBAN bağına çarptı",
                Failed(UsernameFixReasons.Stale));
        }
        catch (Exception ex) when (PersonBalance.IsDeadlock(ex))
        {
            return WriteRejected(subject.LicenseId, wrongId, realId,
                $"kilitlenme kurbanı oldu (SQL 1205, {ex.GetType().Name})", Failed(UsernameFixReasons.Stale));
        }

        // 8. Geç yazımların kalıcı yedeği commit'in hemen ardından, dekontların yeniden türetilmesinden ÖNCE: türetme bir dekont
        //    kesmesinin satır kilidinde bekleyebilir, süreç o sırada ölse de (deploy, bellek) süpürme kuyruktadır.
        var scheduled = ScheduleSweep(held.LicenseId, wrongId);

        foreach (var shopperId in linked.BoundShopperIds)
            await ShopperCustomerResolver.TryRederivePaymentsAsync(db, shopperId, [held.LicenseId], logger, ct);

        logger.LogInformation(
            "Yazım düzeltmesi uygulandı (lisans {LicenseId}, T {WrongId} → R {RealId}, takma ad {AliasId}): {Orders} sipariş, {Shipments} kargo dosyası, {Links} uygulama bağı, {Balances} bakiye taşındı; {Unbound} bağ R'yi kanıtlamadı, {Bound} bekleyen Shopper R'ye bağlandı; {Listed} form gönderimi listeye girdi, {Conflicting} farklı telefonlu",
            held.LicenseId, wrongId, realId, fix.Alias.Id, counts.Orders, counts.Shipments, counts.Links, counts.Balances,
            linked.UnboundLinks.Count, linked.BoundShopperIds.Count, fix.Listed, fix.Conflicting);

        // Ardından bir kez hemen süpürme; zamanlama gibi hatası yanıtı değiştirmez.
        await SweepNowAsync(held.LicenseId, wrongId, scheduled);
        return Succeeded(new UsernameFixResult(requestId, N(held.Real.Id), fix.Alias.Id));
    }

    /// <summary>
    /// Takma adın "Kaldır"ı (spec 2026-12-22 §9, §15, §16-4; S4, S5 kural 7): bundan sonra eski yazımla gelen yeni kaynaklar
    /// (form alınışında liste ve çakışma işareti, senkron itişinin yedeği, Shopper kaydı, katılması ve OTP sonrası bağ,
    /// geriye dönük bağ eşleştirmesi) hedefe bağlanmaz. Birleştirmeyi geri almaz: geçmiş bağlar, düzeltme kaydının gönderim
    /// listesi (form akışının yeniden yazımı ve KVKK 3b kanıtı) ve kimlik kuralı kaldırılmış takma adla da sürer. Kapatma
    /// anahtarından bağımsızdır.
    /// <list type="bullet">
    ///   <item>Rotadaki hesap kiracının bir projeksiyonudur ve kartın herhangi bir hesabı olabilir (kopya ya da grup üyesi):
    ///   asıl kaydına çözülür, kişisi kartınki gibi okunur (<see cref="PersonScopeReader.ReadAsync"/>).</item>
    ///   <item>Takma ad aynı lisanstadır ve güncel hedefi (kopya zinciriyle, en çok <see cref="CustomerIdResolver.MaxHops"/>
    ///   adımda çözülmüş asıl kayıt) o kişinin bir üyesidir; değilse <see cref="UsernameAliasRemoval.NotFound"/>: başka kişinin
    ///   ve başka kiracının takma adı kaldırılamaz. Bu, kartın gösterdiği hesaptır yalnız düz zincirde: kart takma adı tek
    ///   adımla bağlar (düz zincir varsayımı ve kalan pencere <see cref="UsernameAliasReader.OfTargetsAsync"/>'te). Zaten
    ///   kaldırılmışsa hiçbir şey yazılmaz, kilit de alınmaz.</item>
    ///   <item><b>Serileşme.</b> İşlem açılır (InMemory'de işlem ve kilit yok), takma adın yazımının anahtar kilidi
    ///   (<see cref="SalesCommandLock.UsernameKeyResource"/>) özel kipte alınır (<see cref="CustomerLockTimeout"/>; tek kilit,
    ///   başka kilit istemez). Düzeltme aynı kaynağı özel, form alınışı paylaşımlı kipte tutar: takma adı okumuş bir alınış
    ///   commit edene dek Kaldır bekler, Kaldır'dan sonra gelen alınış takma adı kaldırılmış okur (spec §9 #7). Zaman aşımı
    ///   <see cref="UsernameAliasRemoval.Busy"/> (409 <c>busy</c>), hiçbir şey yazılmaz.</item>
    ///   <item>Takma ad kilit altında taze ve izlenerek okunur (ilk okuma izlemez): eşzamanlı ikinci Kaldır birincinin
    ///   commit'inden sonra okur, kaldırılmış bulur ve yine <see cref="UsernameAliasRemoval.Removed"/> döner; ikinci denetim
    ///   satırı yok, an ezilmez. Değilse an ve kaldıran eleman (sahipte boş) yazılır; denetim satırının kaydı
    ///   (<see cref="IAuditService.LogCustomerEventAsync"/>) ikisini aynı kayıtta yazar, sonra commit. Denetimin hedefi kiracı
    ///   hesabıdır, ayrıntısı yalnız Id: takma ad, kaynağı (T), güncel hedefi ve eleman. Denetim servisi kaydetmediyse
    ///   (izleyicide değişiklik kaldıysa) <see cref="InvalidOperationException"/>: işlem geri alınır, hiçbir şey yazılmaz
    ///   (500; düzeltmedeki koruma).</item>
    /// </list>
    /// </summary>
    /// <param name="actor">Kaldıran; okumalar onun kiracısıyla süzülür.</param>
    /// <param name="customerId">Rotadaki hesap; GUID değilse <see cref="UsernameAliasRemoval.NotFound"/>.</param>
    /// <param name="aliasId">Takma ad.</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Kaldırıldı ya da zaten kaldırılmıştı: <see cref="UsernameAliasRemoval.Removed"/> (204). Hesap ya da takma ad
    /// bulunamadı, takma ad rotadaki kişinin değil: <see cref="UsernameAliasRemoval.NotFound"/> (404). Anahtar kilidi
    /// süresinde alınamadı: <see cref="UsernameAliasRemoval.Busy"/> (409 <c>busy</c>).</returns>
    public async Task<UsernameAliasRemoval> RemoveAliasAsync(
        UsernameFixActor actor, string customerId, Guid aliasId, CancellationToken ct)
    {
        if (!Guid.TryParse(customerId, out var requestedId)) return UsernameAliasRemoval.NotFound;
        if (await customerIds.LocateForTenantAsync(actor.CustomerId, requestedId, ct) is not { } located)
            return UsernameAliasRemoval.NotFound;

        var alias = await db.CustomerUsernameAliases.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == aliasId && a.LicenseId == located.LicenseId, ct);
        if (alias is null) return UsernameAliasRemoval.NotFound;
        var target = await customerIds.CanonicalOfAsync(located.LicenseId, alias.TargetCustomerId, ct);
        var person = await persons.ReadAsync(located.LicenseId, N(located.CanonicalId), ct);
        if (person.Members.All(m => m.Id != target)) return UsernameAliasRemoval.NotFound;
        if (alias.RemovedAt is not null) return UsernameAliasRemoval.Removed;

        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            await SalesCommandLock.AcquireAsync(db,
                SalesCommandLock.UsernameKeyResource(alias.LicenseId, alias.Platform, alias.IdentityKey),
                options.CurrentValue.LockTimeout, ct, SalesCommandLock.ExclusiveMode);
        }
        catch (SalesCommandRejection)
        {
            logger.LogInformation(
                "Takma adın Kaldır'ı yazımın anahtar kilidini süresinde alamadı (lisans {LicenseId}, takma ad {AliasId}); 409 busy",
                located.LicenseId, alias.Id);
            return UsernameAliasRemoval.Busy;
        }

        var held = await db.CustomerUsernameAliases.SingleAsync(a => a.Id == alias.Id, ct);
        if (held.RemovedAt is not null) return UsernameAliasRemoval.Removed;

        held.RemovedAt = DateTimeOffset.UtcNow;
        held.RemovedByOperatorId = actor.OperatorId;
        await audit.LogCustomerEventAsync(
            actor.CustomerId, actor.Email, AuditEvents.CustomerUsernameAliasRemoved, AuditTargets.Customer,
            actor.CustomerId.ToString(),
            new { aliasId = held.Id, sourceId = held.SourceCustomerId, targetId = target, operatorId = actor.OperatorId },
            actor.Ip, ct);
        // Kaydı denetim satırının kaydı yapar (IAuditService: çağıranın işleminde kaydeder, istisnayı yutmaz; Apply'daki
        // koruma). Kaydetmediyse an ve kaldıran izleyicide kalmıştır, commit hiçbir şey yazmadan 204 döndürürdü: istisna
        // işlemi geri alır.
        if (db.ChangeTracker.HasChanges())
            throw new InvalidOperationException(
                "Takma adın Kaldır'ının kaydı yapılmadı: denetim servisi kaydetmedi; işlem geri alınır.");
        if (transaction is not null) await transaction.CommitAsync(ct);
        logger.LogInformation(
            "Yazım düzeltmesinin takma adı kaldırıldı (lisans {LicenseId}, takma ad {AliasId}, T {SourceId} → {TargetId})",
            located.LicenseId, held.Id, held.SourceCustomerId, target);
        return UsernameAliasRemoval.Removed;
    }

    /// <summary>
    /// Geç yazım süpürmesinin kalıcı yedeği (spec §10 "Geç yazım süpürmesi", plan Görev 8): commit'in hemen ardından,
    /// Shopper dekontlarının yeniden türetilmesinden ÖNCE <see cref="UsernameFixSweepJob.Delay"/> sonrasına Hangfire'a
    /// zamanlanır; hemen süpürme (<see cref="SweepNowAsync"/>) yeniden türetmeden sonra gelir. Sıra kalıcı yedeği öne alır:
    /// yeniden türetme bir dekont kesmesinin satır kilidinde, hemen süpürme satır ve uygulama kilitlerinde beklerken süreç ölse
    /// de (deploy, bellek) iş kuyruktadır (bütün dal düzeltmesi W8A madde 3). Düzeltme geri alınmaz: hata yutulur ve günlüğe
    /// yazılır (<c>ShippingStepTrigger</c> deseni); zamanlama düşse de hemen süpürme koşar. Günlük yalnız Id, hatanın türünü ve
    /// SQL numarasını yazar: istisnanın iletisi değer taşıyabilir. Tür ve numara Hangfire istemcisinin sarmalayıcısından
    /// (<see cref="BackgroundJobClientException"/>) değil, sarılan nedenden okunur.
    /// </summary>
    /// <param name="licenseId">T'nin lisansı.</param>
    /// <param name="wrongId">Düzeltilen satır (T).</param>
    /// <returns>İş kuyruğa alındı mı (hemen süpürmenin günlüğü için).</returns>
    private bool ScheduleSweep(Guid licenseId, Guid wrongId)
    {
        try
        {
            jobs.Schedule<UsernameFixSweepJob>(
                j => j.RunAsync(licenseId, wrongId, CancellationToken.None), UsernameFixSweepJob.Delay);
            return true;
        }
        catch (Exception ex)
        {
            var cause = ex is BackgroundJobClientException { InnerException: { } inner } ? inner : ex;
            logger.LogWarning(
                "Yazım düzeltmesinin zamanlanmış süpürmesi kuyruğa alınamadı (lisans {LicenseId}, T {WrongId}; {Error}, sql={SqlNumber}); düzeltme kalıcı, hemen süpürme yine koşar",
                licenseId, wrongId, cause.GetType().Name, BankPaymentDecisionService.SqlNumberOf(cause));
            return false;
        }
    }

    /// <summary>
    /// Geç yazımların hemen süpürmesi (spec §10): zamanlamadan (<see cref="ScheduleSweep"/>) ve dekontların yeniden
    /// türetilmesinden sonra bir kez (<see cref="UsernameFixSweepJob.RunAsync"/>, isteğin bağlamında; izleyiciyi kendisi
    /// temizler). İsteğin iptal jetonunu almaz (<see cref="CancellationToken.None"/>): düzeltme commit edilmiştir ve iş kısadır,
    /// istemcinin kopması onu kesmez. Hatası yutulur ve günlüğe yazılır; iptali (<see cref="OperationCanceledException"/>) uyarı
    /// değil, ayrı ve düşük seviyeli (Information) bir satırdır: zamanlanmış iş taşımayı tekrarlar. Günlük yalnız Id, hatanın
    /// türünü, SQL numarasını ve işin kuyrukta olup olmadığını yazar.
    /// </summary>
    /// <param name="licenseId">T'nin lisansı.</param>
    /// <param name="wrongId">Düzeltilen satır (T).</param>
    /// <param name="scheduled">Zamanlanmış iş kuyrukta mı.</param>
    private async Task SweepNowAsync(Guid licenseId, Guid wrongId, bool scheduled)
    {
        try
        {
            await sweep.RunAsync(licenseId, wrongId, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation(
                "Yazım düzeltmesinin hemen süpürmesi iptal edildi (lisans {LicenseId}, T {WrongId}); düzeltme kalıcı, zamanlanmış süpürme kuyrukta: {Scheduled}",
                licenseId, wrongId, scheduled);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Yazım düzeltmesinin hemen süpürmesi düştü (lisans {LicenseId}, T {WrongId}; {Error}, sql={SqlNumber}); düzeltme kalıcı, zamanlanmış süpürme kuyrukta: {Scheduled}",
                licenseId, wrongId, ex.GetType().Name, BankPaymentDecisionService.SqlNumberOf(ex), scheduled);
        }
    }

    /// <summary>
    /// Düzeltmenin kalıcı izleri (spec §9, §13), izleyiciye; kaydetmez, düzeltmenin ikinci kaydı (denetim satırının kaydı)
    /// yazar.
    /// <list type="bullet">
    ///   <item><b>Takma ad:</b> T'nin yazımı R'ye bağlanır. Yalnız <see cref="CustomerUsernameAlias.Username"/> verilir, anahtar
    ///   ondan türer (<paramref name="aliasKey"/> ile aynı değer).</item>
    ///   <item><b>Kalıcı kayıt:</b> T, R, işlemi yapan (kiracı ve sahipte boş eleman), an ve taşınan referans sayıları
    ///   (<paramref name="counts"/>, kişisel veri yok).</item>
    ///   <item><b>Gönderim listesi:</b> lisansın kiracısının, T'nin platform alanı T'nin anahtarına eşleşen gönderimleri
    ///   (<see cref="UsernameFixForms.MatchingAsync"/>), düzeltmeden önceki telefonlarla ayrılır
    ///   (<see cref="UsernameFixForms.Classify"/>): telefonu boş ya da T'ninkine ya da R'ninkine eşit olanlar listeye girer.
    ///   Telefonu dolu ve ikisine de eşit olmayanlar girmez; gönderim anı en yeni olanı takma adın çakışma işaretidir, yalnız
    ///   alınış anı ve gönderim Id'si (S5 kural 3). Tarama T'nin yazımının anahtar kilidi altındadır: eşzamanlı alınan form ya
    ///   burada görünür ya da alınış bu takma adı commit'ten sonra görür (<see cref="UsernameFixForms.OnSubmissionAsync"/>).</item>
    /// </list>
    /// Takma ad ve kayıt aynı anı taşır: gönderim taramasından sonra, ikinci kayıttan hemen önce alınan taze an. KVKK 3b
    /// silmesi kaydın anını "anahtar o ana dek yalnız T'deydi" sınırı sayar, yalnız anahtar lisansta silme kümesi dışında da
    /// taşınıyorsa (<c>ShopperPurgeService</c>, HeldElsewhere); anahtarı yalnız silinen kişinin kayıtları taşıyorsa sınır yoktur
    /// (bütün dal düzeltmesi W8A madde 4). Düzeltmenin başındaki an alınsaydı, eşleştiricinin düzeltme koşarken T'nin anahtarıyla
    /// yazdığı satır sınırın dışında kalırdı. Sınırı geç almak güvenli yöndür: commit'ten önce o anahtarda başka asıl kayıt
    /// doğamaz. Kalan pencere (kabul, w8 incelemesi R1-3): an ikinci kayıttan ve commit'ten önce alınır, eşleştiricinin aday
    /// önbelleği de kapsamı boyunca yaşar (banka çekiminin koşusu tek kapsam açar); commit'ten önce adayları yüklemiş bir koşu
    /// T'yi T'nin anahtarıyla commit'ten sonra da aday sayar. Anahtar başkasında da varken o önerisiz satırların CreatedAt'i
    /// anın ardındadır ve R silinince kanıtları boşalmaz; tetikleyici çok seyrektir, kalıntı saklama işleriyle gider.
    /// </summary>
    /// <param name="actor">İşlemi yapan.</param>
    /// <param name="s">Kilit altında okunan özne.</param>
    /// <param name="aliasKey">Eski yazımın kimlik anahtarı: <c>IdentityKeyOf(T.Username)</c>.</param>
    /// <param name="counts">Birleştirmenin taşıdığı referansların sayıları.</param>
    /// <param name="wrongPhone">T'nin düzeltmeden önceki telefonu (birleştirme onu boşaltır).</param>
    /// <param name="realPhone">R'nin düzeltmeden önceki telefonu (alan yazımı onu T'ninkiyle doldurabilir).</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Takma ad; listeye giren ve farklı telefonlu gönderim sayıları.</returns>
    private async Task<(CustomerUsernameAlias Alias, int Listed, int Conflicting)> AddFixRecordAsync(
        UsernameFixActor actor, UsernameFixSubject s, string aliasKey, CustomerIdentityMerger.RepointCounts counts,
        string? wrongPhone, string? realPhone, CancellationToken ct)
    {
        var matches = await forms.MatchingAsync(s.LicenseId, s.Wrong.Platform, aliasKey, ct);
        var (listed, conflicting) = UsernameFixForms.Classify(matches, wrongPhone, realPhone);
        var latestConflict = conflicting.MaxBy(m => m.SubmittedAt);
        var at = DateTimeOffset.UtcNow;

        var alias = new CustomerUsernameAlias
        {
            Id = Guid.NewGuid(),
            LicenseId = s.LicenseId,
            Platform = s.Wrong.Platform,
            Username = s.Wrong.Username,
            SourceCustomerId = s.Wrong.Id,
            TargetCustomerId = s.Real.Id,
            CreatedAt = at,
            CreatedByCustomerId = actor.CustomerId,
            CreatedByOperatorId = actor.OperatorId,
            ConflictSeenAt = latestConflict?.SubmittedAt,
            ConflictSubmissionId = latestConflict?.Id,
        };
        var record = new CustomerUsernameFixRecord
        {
            Id = Guid.NewGuid(),
            LicenseId = s.LicenseId,
            WrongCustomerId = s.Wrong.Id,
            RealCustomerId = s.Real.Id,
            ActorCustomerId = actor.CustomerId,
            ActorOperatorId = actor.OperatorId,
            At = at,
            Orders = counts.Orders,
            Shipments = counts.Shipments,
            Links = counts.Links,
            BalanceTransactions = counts.BalanceTransactions,
            Balances = counts.Balances,
            IbanMemories = counts.IbanMemories,
            PaymentMatches = counts.PaymentMatches,
            WaConversations = counts.WaConversations,
            Payments = counts.Payments,
        };
        db.CustomerUsernameAliases.Add(alias);
        db.CustomerUsernameFixRecords.Add(record);
        foreach (var submissionId in listed)
            db.CustomerUsernameFixSubmissions.Add(new CustomerUsernameFixSubmission
            {
                FixRecordId = record.Id, IntakeFormSubmissionId = submissionId,
            });
        return (alias, listed.Count, conflicting.Count);
    }

    /// <summary>
    /// Denetim satırının ayrıntısı (spec §13): T, R, işlemi yapan eleman (sahipte boş), listeye giren gönderim sayısı ve
    /// kalıcı kaydın sayıları. Yalnız Id ve sayı: tanıtıcı, anahtar ve telefon girmez.
    /// </summary>
    private static object AuditDetails(
        UsernameFixActor actor, UsernameFixSubject s, CustomerIdentityMerger.RepointCounts counts, int submissions) =>
        new
        {
            wrongId = s.Wrong.Id,
            realId = s.Real.Id,
            operatorId = actor.OperatorId,
            submissions,
            counts.Orders,
            counts.Shipments,
            counts.Links,
            counts.BalanceTransactions,
            counts.Balances,
            counts.IbanMemories,
            counts.PaymentMatches,
            counts.WaConversations,
            counts.Payments,
        };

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

    /// <summary>
    /// Kilitli bölümün yazımı commit'ten önce düştü (plan Görev 7 adım 7): ilişkisel sağlayıcıda işlem geri alınır (çağıranın
    /// <c>await using</c>'i; kilitlenme kurbanında sunucu zaten geri almıştır). InMemory'de (testler) işlem de atomik kayıt da
    /// yoktur: yanıt yine 409'dur, ama çakışmadan önce yazılanlar (R'nin ilk kaydı, ikinci kaydın çakışan satırdan önceki
    /// satırları) kalır.
    /// İzleyici boşaltılır: yarım uygulanmış düzeltme bu istekteki sonraki bir kayıtla diske inmesin. Günlüğe yalnız Id, neden
    /// ve varlık türü; istisnanın iletisi yazılmaz (indeks ihlalinde anahtarın değerini, yani kullanıcı adını taşır).
    /// </summary>
    private UsernameFixOutcome WriteRejected(
        Guid licenseId, Guid wrongId, Guid realId, string cause, UsernameFixOutcome outcome)
    {
        db.ChangeTracker.Clear();
        logger.LogInformation(
            "Yazım düzeltmesinin yazımı {Cause} (lisans {LicenseId}, T {WrongId} → R {RealId}); ilişkisel sağlayıcıda işlem geri alındı, 409 {Error}",
            cause, licenseId, wrongId, realId, outcome.Error);
        return outcome;
    }

    private static UsernameFixOutcome Succeeded(UsernameFixResult result) => new(result, null);

    private static UsernameFixOutcome Failed(string error) => new(null, error);

    private static string N(Guid id) => id.ToString("N");
}
