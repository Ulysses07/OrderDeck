using System.Buffers.Binary;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Observability;
using OrderDeck.LicenseServer.Services.Privacy;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltme önizlemesinin gövdesi (spec 2026-12-22 §6, §7, §8, §16-2): iki sütun, ret kodları, çakışan ve otomatik
/// birimler, taşınacak satır sayıları, uyarılar, grubu değişecek hesaplar ve düzeltmeden sonraki kart. Salt okunurdur ve
/// kilitsiz özneyle çalışır; uygulama ucu aynı kuralları kilit altında yeniden denetler. 404 ve 409'ları (kopya T, farklı
/// lisans, kapalı anahtar) denetleyici verir; ret kodu varken gövde yine tam kurulur.
///
/// <para><b>Sayılar</b> satırın kendisi ve kopyaları (<see cref="CustomerIdResolver.CopiesOfAsync"/>) üzerindendir; öbür
/// taraf, kopya olsa da, bir tarafın kopyası sayılmaz. Canlı sipariş: iptal edilmemiş, kargo ücreti ve onaysız yedek olmayan;
/// basılmamış da sayılır (yön sorusu satıştır, baskı değil). Açık dosya Pending ya da Held'dir.</para>
///
/// <para><b>Düzeltmeden sonraki kart</b> kartın kendi kuralıyla hesaplanır (<c>PanelCustomersController.Get</c>): kişi
/// birden çok üyeliyse temsil satırının tanıtıcısı ve kişinin adı (<see cref="PanelCustomersController.PersonName"/>); tek
/// hesapta T'nin taşınan siparişi varsa ya da R'nin hiç siparişi yoksa R'nin projeksiyonu (taşınan sipariş tanıtıcıyı
/// belirlemez, spec §7 kimlik kuralı), yoksa R'nin en son siparişi. R'nin telefonu ve ad soyadı birleşme sonrası değeriyle
/// girer; ad soyad çakışmasında ad seçime bağlıysa boştur.</para>
/// </summary>
public sealed class UsernameFixPreviewService(
    LicenseDbContext db,
    UsernameFixSubjectReader subjects,
    UsernameAliasReader aliases,
    UsernameFixForms forms,
    TcknProtector tckn,
    IOptionsMonitor<CustomerPersonScopeOptions> personOptions)
{
    /// <summary>T → R önizlemesi.</summary>
    /// <param name="s">Özne (<see cref="UsernameFixSubjectReader.ReadAsync"/>, kilitsiz).</param>
    /// <param name="now">Soru anı: açık ödeme isteği buna göre (<see cref="UsernameFixSubjectReader.ReasonsAsync"/>).</param>
    /// <param name="ct">İptal.</param>
    public async Task<UsernameFixPreviewDto> BuildAsync(UsernameFixSubject s, DateTimeOffset now, CancellationToken ct)
    {
        var (wrong, real) = (s.Wrong, s.Real);
        var reasons = await subjects.ReasonsAsync(s, now, ct);

        var wrongRows = await RowAndCopiesAsync(s.LicenseId, wrong.Id, real.Id, ct);
        var wrongCounts = await CountsAsync(s.LicenseId, wrongRows, ct);
        var realCounts = wrong.Id == real.Id
            ? wrongCounts
            : await CountsAsync(s.LicenseId, await RowAndCopiesAsync(s.LicenseId, real.Id, wrong.Id, ct), ct);
        var moves = await MovesAsync(s.LicenseId, wrongRows, wrongCounts, ct);

        var conflicts = UsernameFixFieldRules.ConflictsOf(wrong, real, tckn);
        var (target, moving) = UsernameFixGroupRule.TargetOf(s);
        var (representative, titleChanges) =
            await RepresentativeAfterAsync(s, target, moving, conflicts, wrongCounts, realCounts, ct);
        var matches = await forms.MatchingAsync(
            s.LicenseId, wrong.Platform, WpfCustomerProjection.IdentityKeyOf(wrong.Username), ct);
        var aliasOwner = await AliasOwnerAsync(s, ct);

        return new UsernameFixPreviewDto(
            Eligible: reasons.Count == 0,
            Reasons: reasons,
            Wrong: SideOf(wrong, wrongCounts),
            Real: SideOf(real, realCounts),
            WrongVersion: VersionOf(wrong.ChangeSeq),
            RealVersion: VersionOf(real.ChangeSeq),
            Conflicts: ConflictDtosOf(wrong, real, conflicts),
            Automatic: AutomaticOf(wrong, real),
            Moves: moves,
            DirectionWarning: wrongCounts.LiveOrders > realCounts.LiveOrders,
            WrongHasChatOrders: wrongCounts.ChatOrders,
            OpenShipmentFilesAfter: wrong.Id == real.Id ? realCounts.OpenFiles : wrongCounts.OpenFiles + realCounts.OpenFiles,
            GroupChanges: moving.Select(m => new UsernameFixAccountDto(N(m.Id), HandleOf(m))).ToList(),
            RepresentativeAfter: representative,
            TitleChanges: titleChanges,
            LostNotes: !string.IsNullOrWhiteSpace(wrong.Notes),
            OtherPhoneForms: UsernameFixForms.Classify(matches, wrong.Phone, real.Phone).Conflicting.Count,
            AliasOwner: aliasOwner);
    }

    /// <summary>Sürüm belirteci: <c>ChangeSeq</c>'in 8 baytlık büyük uçlu hâli (rowversion'ın kendi baytları), base64.</summary>
    internal static string VersionOf(long changeSeq)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, changeSeq);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>
    /// <see cref="VersionOf"/>'un tersi: uygulama ucu önizlemenin belirtecini bununla çözer, biçimin tek tanımı bu ikilidir.
    /// Yalnız tam 8 bayta çözülen base64 kabul edilir; boş, base64 olmayan ya da başka uzunluktaki değer false (400
    /// <c>invalid-request</c>).
    /// </summary>
    internal static bool TryParseVersion(string? version, out long changeSeq)
    {
        changeSeq = 0;
        if (string.IsNullOrEmpty(version)) return false;
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        if (!Convert.TryFromBase64String(version, bytes, out var written) || written != sizeof(long)) return false;
        changeSeq = BinaryPrimitives.ReadInt64BigEndian(bytes);
        return true;
    }

    // ── Sayılar ───────────────────────────────────────────────────────────────

    /// <summary>Bir tarafın sayıları ve kimliğin okunacağı en son siparişi (kartın kuralı: <c>UpdatedAt</c> en yeni).</summary>
    private sealed record SideCounts(
        int Orders, int LiveOrders, bool ChatOrders, int Files, int OpenFiles, int OpenFileLabels, decimal Balance,
        int ReturnBatches, int PendingExchanges, OrderIdentity? Latest);

    /// <summary>Siparişin kimlik alanları (kartın başlığı tek hesaplı siparişli kişide bunlardan okunur).</summary>
    private sealed record OrderIdentity(string Platform, string Username, string? DisplayName);

    /// <summary>Satır ve kopyaları; öbür taraf (kopya olsa da) dışarıda.</summary>
    private async Task<IReadOnlyList<Guid>> RowAndCopiesAsync(Guid licenseId, Guid rowId, Guid otherId, CancellationToken ct)
    {
        var copies = await new CustomerIdResolver(db).CopiesOfAsync(licenseId, [rowId], ct);
        return [rowId, .. copies.Where(c => c != otherId)];
    }

    /// <summary>Verilen üyelerin ya da kopyalarının siparişi var mı (kartın siparişsiz dalının ölçütü, kişinin sipariş
    /// anahtarları üzerinden). Üye yoksa false.</summary>
    private async Task<bool> AnyOrdersAsync(Guid licenseId, IEnumerable<Guid> members, CancellationToken ct)
    {
        var ids = members.Distinct().ToList();
        if (ids.Count == 0) return false;
        var copies = await new CustomerIdResolver(db).CopiesOfAsync(licenseId, ids, ct);
        var hexes = ids.Concat(copies).Select(N).Distinct().ToList();
        return await db.Orders.AsNoTracking().AnyAsync(o => o.LicenseId == licenseId && hexes.Contains(o.CustomerId), ct);
    }

    private async Task<SideCounts> CountsAsync(Guid licenseId, IReadOnlyList<Guid> rows, CancellationToken ct)
    {
        var ids = rows.ToList();
        var hexes = rows.Select(N).ToList();
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && hexes.Contains(o.CustomerId))
            .Select(o => new
            {
                o.CancelledAt, o.IsShippingFee, o.IsTentativeBackup, o.UpdatedAt, o.Platform, o.Username, o.DisplayName,
                InBroadcast = o.Session != null && o.Session.OffBroadcastDay == null,
            })
            .ToListAsync(ct);
        var files = await db.Shipments.AsNoTracking()
            .Where(f => f.LicenseId == licenseId && hexes.Contains(f.CustomerId))
            .Select(f => new { f.Id, f.Status })
            .ToListAsync(ct);
        var open = files.Where(f => f.Status is ShipmentStatus.Pending or ShipmentStatus.Held).Select(f => f.Id).ToList();
        var openLabels = open.Count == 0
            ? 0
            : await db.Orders.CountAsync(o => o.LicenseId == licenseId && o.ShipmentId != null
                && open.Contains(o.ShipmentId.Value) && o.CancelledAt == null, ct);
        var balance = await db.CustomerBalances
            .Where(b => b.LicenseId == licenseId && ids.Contains(b.WpfCustomerId))
            .SumAsync(b => b.Balance, ct);
        var returnBatches = await db.ReturnBatches.CountAsync(r => r.LicenseId == licenseId && ids.Contains(r.WpfCustomerId), ct);
        var exchanges = await db.PendingExchanges.CountAsync(p => p.LicenseId == licenseId && ids.Contains(p.WpfCustomerId), ct);
        var latest = orders.MaxBy(o => o.UpdatedAt);

        return new SideCounts(
            Orders: orders.Count,
            LiveOrders: orders.Count(o => o.CancelledAt is null && !o.IsShippingFee && !o.IsTentativeBackup),
            ChatOrders: orders.Any(o => o.InBroadcast),
            Files: files.Count,
            OpenFiles: open.Count,
            OpenFileLabels: openLabels,
            Balance: balance,
            ReturnBatches: returnBatches,
            PendingExchanges: exchanges,
            Latest: latest is null ? null : new OrderIdentity(latest.Platform, latest.Username, latest.DisplayName));
    }

    /// <summary>T'nin (satır ve kopyaları) taşınacak satırları; bakiye satır sayısıdır (tutar sütunda).</summary>
    private async Task<UsernameFixMovesDto> MovesAsync(
        Guid licenseId, IReadOnlyList<Guid> rows, SideCounts counts, CancellationToken ct)
    {
        var ids = rows.ToList();
        var transactions = await db.CustomerBalanceTransactions
            .CountAsync(t => t.LicenseId == licenseId && ids.Contains(t.WpfCustomerId), ct);
        var links = await db.ShopperBroadcasterLinks
            .CountAsync(l => l.LicenseId == licenseId && l.WpfCustomerId != null && ids.Contains(l.WpfCustomerId.Value), ct);
        var ibanMemories = await db.CustomerIbanMemories
            .CountAsync(m => m.LicenseId == licenseId && ids.Contains(m.WpfCustomerId), ct);
        var payments = await db.Payments
            .CountAsync(p => p.LicenseId == licenseId && p.WpfCustomerId != null && ids.Contains(p.WpfCustomerId.Value), ct);
        var conversations = await db.WaConversations
            .CountAsync(c => c.LicenseId == licenseId && c.WpfCustomerId != null && ids.Contains(c.WpfCustomerId.Value), ct);

        return new UsernameFixMovesDto(
            Orders: counts.Orders,
            Shipments: counts.Files,
            Balance: counts.Balance != 0m ? 1 : 0,
            BalanceTransactions: transactions,
            ReturnBatches: counts.ReturnBatches,
            PendingExchanges: counts.PendingExchanges,
            ShopperLinks: links,
            IbanMemories: ibanMemories,
            Payments: payments,
            WaConversations: conversations);
    }

    // ── Sütunlar ve birimler ──────────────────────────────────────────────────

    private UsernameFixSideDto SideOf(WpfCustomerProjection row, SideCounts c) => new(
        CustomerId: N(row.Id),
        Platform: row.Platform,
        Handle: HandleOf(row),
        DisplayName: row.DisplayName,
        FullName: row.FullName,
        PhoneMasked: PiiMasker.PhoneLast2(row.Phone),
        EmailMasked: PiiMasker.EmailLast2(row.Email),
        TcknMasked: PiiMasker.TcknLast2(tckn.Unprotect(row.TcknProtected)),
        City: row.City,
        District: row.District,
        AddressLinePresent: !string.IsNullOrWhiteSpace(row.Address),
        OrderCount: c.Orders,
        LiveOrderCount: c.LiveOrders,
        ShipmentFileCount: c.Files,
        OpenShipmentFileCount: c.OpenFiles,
        OpenFileLabelCount: c.OpenFileLabels,
        Balance: c.Balance,
        WhatsAppConsent: row.WhatsAppConsent,
        SmsConsent: row.SmsConsent,
        Blacklisted: row.IsBlacklisted,
        ReturnBatchCount: c.ReturnBatches,
        PendingExchangeCount: c.PendingExchanges);

    /// <summary>
    /// Çakışan birimlerin ekran metinleri ve ön seçimleri (spec §7): ad soyad aynen ve formun (T) değeri seçili; adres
    /// "İlçe / İl", R'nin damgası daha yeniyse R seçili, değilse T; e-posta ve TCKN maskeli, damgası daha yeni olan seçili,
    /// eşitse R.
    /// </summary>
    private IReadOnlyList<UsernameFixConflictDto> ConflictDtosOf(
        WpfCustomerProjection wrong, WpfCustomerProjection real, IReadOnlyList<string> units) =>
        units.Select(unit => unit switch
        {
            UsernameFixFieldRules.FullName => new UsernameFixConflictDto(
                unit, wrong.FullName ?? "", real.FullName ?? "", UsernameFixFieldRules.WrongChoice),
            UsernameFixFieldRules.Address => new UsernameFixConflictDto(
                unit, PlaceOf(wrong), PlaceOf(real), ChoiceOf(wrongWins: !Newer(real.AddressChangedAt, wrong.AddressChangedAt))),
            UsernameFixFieldRules.Email => new UsernameFixConflictDto(
                unit, PiiMasker.EmailLast2(wrong.Email) ?? "", PiiMasker.EmailLast2(real.Email) ?? "",
                ChoiceOf(wrongWins: Newer(wrong.EmailChangedAt, real.EmailChangedAt))),
            UsernameFixFieldRules.Tckn => new UsernameFixConflictDto(
                unit, PiiMasker.TcknLast2(tckn.Unprotect(wrong.TcknProtected)) ?? "",
                PiiMasker.TcknLast2(tckn.Unprotect(real.TcknProtected)) ?? "",
                ChoiceOf(wrongWins: Newer(wrong.TcknChangedAt, real.TcknChangedAt))),
            _ => throw new InvalidOperationException($"Bilinmeyen seçim birimi: {unit}"),
        }).ToList();

    /// <summary>
    /// Seçimsiz sonuçlar, yalnız iki taraf farklıyken (spec §7): izinler ve alıcı öder birleştirme çekirdeğinin damga
    /// kuralıyla (<see cref="CustomerFieldMerge.Apply"/>, çekirdeğin kaynak süzgeçleri dahil, uygulamanın çıkardığı birimler
    /// <see cref="UsernameFixFieldRules.ExcludedUnits"/> dışarıda) R'nin bir kopyası üzerinde hesaplanır; kara liste iki
    /// tarafın VEYA'sıdır.
    /// </summary>
    private static IReadOnlyList<UsernameFixAutomaticDto> AutomaticOf(WpfCustomerProjection wrong, WpfCustomerProjection real)
    {
        var after = new WpfCustomerProjection
        {
            PurgedAt = real.PurgedAt,
            WhatsAppConsent = real.WhatsAppConsent,
            WhatsAppConsentChangedAt = real.WhatsAppConsentChangedAt,
            SmsConsent = real.SmsConsent,
            SmsConsentChangedAt = real.SmsConsentChangedAt,
            RecipientPaysActive = real.RecipientPaysActive,
            RecipientPaysChangedAt = real.RecipientPaysChangedAt,
        };
        var fields = CustomerSyncFields.From(wrong);
        if (wrong.CreatedByShopper) fields = fields.StampedOnly();
        if (wrong.PurgedAt is not null) fields = fields.WithoutScrubbedUnits();
        CustomerFieldMerge.Apply(after, fields.Without(UsernameFixFieldRules.ExcludedUnits));

        var results = new List<UsernameFixAutomaticDto>();
        void Add(string unit, bool wrongValue, bool realValue, bool result)
        {
            if (wrongValue != realValue)
                results.Add(new UsernameFixAutomaticDto(unit, result ? UsernameFixAutomaticDto.Yes : UsernameFixAutomaticDto.No));
        }
        Add(UsernameFixAutomaticDto.WhatsAppConsent, wrong.WhatsAppConsent, real.WhatsAppConsent, after.WhatsAppConsent);
        Add(UsernameFixAutomaticDto.SmsConsent, wrong.SmsConsent, real.SmsConsent, after.SmsConsent);
        Add(UsernameFixAutomaticDto.RecipientPays, wrong.RecipientPaysActive, real.RecipientPaysActive, after.RecipientPaysActive);
        Add(UsernameFixAutomaticDto.Blacklist, wrong.IsBlacklisted, real.IsBlacklisted, wrong.IsBlacklisted || real.IsBlacklisted);
        return results;
    }

    // ── Düzeltmeden sonraki kart ──────────────────────────────────────────────

    /// <summary>
    /// Düzeltmeden sonraki temsil satırı ve kart adı, başlık değişiyor mu. Kişi kipinde (<c>CustomerPersonScope:Enabled</c>)
    /// hedef gruptaki üyeler eksi T (taşınanlar dahil) temsil kuralıyla (<see cref="PersonRepresentativeRule"/>), satır
    /// kipinde ya da hedef grup yoksa R. Önceki başlık T'nin açık kartınınkidir. Kişinin üyeliği kartın okuduğu gibi
    /// silinmişler dahil okunur (silinmiş üye ad vermez, temsil satırı olmaz ama kişiyi gruplu yapar).
    /// </summary>
    private async Task<(UsernameFixRepresentativeDto After, bool TitleChanges)> RepresentativeAfterAsync(
        UsernameFixSubject s, string? target, IReadOnlyList<WpfCustomerProjection> moving, IReadOnlyList<string> conflicts,
        SideCounts wrongCounts, SideCounts realCounts, CancellationToken ct)
    {
        var (wrong, real) = (s.Wrong, s.Real);
        var personMode = personOptions.CurrentValue.Enabled;
        var known = s.WrongPerson.Concat(s.RealPerson).Concat(moving).Append(wrong).Append(real)
            .DistinctBy(p => p.Id)
            .ToDictionary(p => p.Id);
        var groups = new Dictionary<string, IReadOnlyList<PersonMembership.MemberRow>>(StringComparer.Ordinal);
        async Task<IReadOnlyList<PersonMembership.MemberRow>> MembersOfAsync(string group)
        {
            if (!groups.TryGetValue(group, out var members))
                groups[group] = members = await PersonMembership.GroupMembersAsync(db, s.LicenseId, group, ct);
            return members;
        }

        IReadOnlyList<PersonMembership.MemberRow> before =
            personMode && wrong.MergedIntoId is null && PersonMembership.IsGrouped(wrong.GroupId)
                ? await MembersOfAsync(wrong.GroupId!)
                : [MemberOf(wrong, wrong.Phone)];
        if (before.All(m => m.Id != wrong.Id)) before = [.. before, MemberOf(wrong, wrong.Phone)];
        var beforeHasOrders = before.Count > 1 && await AnyOrdersAsync(s.LicenseId, before.Select(m => m.Id), ct);
        var (beforeName, beforeHandle) =
            TitleOf(before, id => known.GetValueOrDefault(id), wrong, wrongCounts.Latest, beforeHasOrders);

        var preselected = RealAfter(wrong, real, conflicts, UsernameFixFieldRules.WrongChoice);
        var unselected = RealAfter(wrong, real, conflicts, UsernameFixFieldRules.RealChoice);
        IReadOnlyList<PersonMembership.MemberRow> after = !personMode || target is null
            ? [MemberOf(real, preselected.Phone)]
            : (await MembersOfAsync(target))
                .Where(m => m.Id != wrong.Id && m.Id != real.Id)
                .Concat(moving.Where(m => m.Id != real.Id).Select(m => MemberOf(m, m.Phone)))
                .Append(MemberOf(real, preselected.Phone))
                .DistinctBy(m => m.Id)
                .ToList();
        // Tek hesapta: T'nin taşınan siparişleri en yenidir ama tanıtıcıyı belirlemez, R'nin projeksiyonu okunur; R'nin hiç
        // siparişi yoksa kart projeksiyondan kurulur; yoksa R'nin en son siparişinden.
        var latest = wrongCounts.Orders > 0 || realCounts.Orders == 0 ? null : realCounts.Latest;
        // Gruplu kişinin siparişleri: T'ninkiler R'ye taşınır, R'ninkiler sayıldı; kalan üyelere (ve kopyalarına) yalnız
        // ikisi de siparişsizse bakılır.
        var afterHasOrders = after.Count > 1 && (wrongCounts.Orders > 0 || realCounts.Orders > 0
            || await AnyOrdersAsync(s.LicenseId, after.Where(m => m.Id != real.Id).Select(m => m.Id), ct));
        var (name, handle) = TitleOf(
            after, id => id == real.Id ? preselected : known.GetValueOrDefault(id), preselected, latest, afterHasOrders);
        var (otherName, _) = TitleOf(
            after, id => id == real.Id ? unselected : known.GetValueOrDefault(id), unselected, latest, afterHasOrders);
        if (!string.Equals(name, otherName, StringComparison.Ordinal)) name = null;

        var titleChanges = name is null
            || !string.Equals(beforeName, name, StringComparison.Ordinal)
            || !string.Equals(beforeHandle, handle, StringComparison.Ordinal);
        return (new UsernameFixRepresentativeDto(N(PersonRepresentativeRule.Pick(after)), handle, name), titleChanges);
    }

    /// <summary>
    /// Kartın başlığı (<c>PanelCustomersController.Get</c>'in kuralı): kişi birden çok üyeliyse kişinin adı ve temsil satırının
    /// tanıtıcısı; tek hesapta <paramref name="latestOrder"/> verilmişse onun adı ve tanıtıcısı, değilse satırın projeksiyonu.
    /// Gruplu kişinin tanıtıcısı kartın iki dalı gibidir: siparişli kişide gösterilen ad olarak kişinin adı verilir, siparişsiz
    /// kişide hiç verilmez (<paramref name="personHasOrders"/>). Fark yalnız okunabilir adı olmayan kanal kimlikli temsil
    /// satırında görünür: siparişsiz kartta <c>YouTube …XXXX</c>, siparişlide kişinin adı.
    /// <para>O satırda tanıtıcı ada ya da ad soyada düştüğü için ad soyad seçimine bağlı olabilir. Çağıran
    /// (<see cref="RepresentativeAfterAsync"/>) iki seçimi yalnız ad için karşılaştırır, tanıtıcıyı ön seçimle verir: bilinen
    /// fark, sözleşme değişmez (<see cref="UsernameFixRepresentativeDto"/>).</para>
    /// </summary>
    private static (string? Name, string? Handle) TitleOf(
        IReadOnlyList<PersonMembership.MemberRow> members, Func<Guid, WpfCustomerProjection?> rowOf,
        WpfCustomerProjection single, OrderIdentity? latestOrder, bool personHasOrders)
    {
        if (members.Count > 1)
        {
            var ordered = PersonRepresentativeRule.Order(members);
            var name = PanelCustomersController.PersonName(ordered.Select(NamesOf));
            var representative = rowOf(ordered[0].Id);
            return (name, representative is null
                ? null
                : CustomerIdentity.HandleOf(representative.Platform, representative.Username, personHasOrders ? name : null,
                    representative.DisplayName, representative.FullName));
        }
        if (latestOrder is { } order)
            return (order.DisplayName,
                CustomerIdentity.HandleOf(order.Platform, order.Username, order.DisplayName, single.DisplayName, single.FullName));
        var own = PanelCustomersController.PersonName([NamesOf(MemberOf(single, single.Phone))]);
        return (own, CustomerIdentity.HandleOf(single.Platform, single.Username, own, single.DisplayName, single.FullName));

        // Bilinmeyen üye ad vermez (silinmiş gibi atlanır).
        (bool Purged, string? FullName, string? DisplayName) NamesOf(PersonMembership.MemberRow m) =>
            m.Id == single.Id
                ? (single.PurgedAt is not null, single.FullName, single.DisplayName)
                : rowOf(m.Id) is { } p ? (m.Purged, p.FullName, p.DisplayName) : (true, null, null);
    }

    /// <summary>
    /// R'nin birleşme sonrası kimlik ve ad alanları (spec §7): ad soyad çakışıyorsa <paramref name="fullNameChoice"/>'ın
    /// değeri, değilse biri boşsa dolu olan (iki dolu ve uyumluysa R'ninki); telefon alan yazımının tek kuralıyla
    /// (<see cref="UsernameFixFieldRules.PhoneAfter"/>: rakamsız telefon boştur). Görünen ad R'nin kalır. Kaydedilmeyen bir
    /// kopyadır.
    /// </summary>
    private static WpfCustomerProjection RealAfter(
        WpfCustomerProjection wrong, WpfCustomerProjection real, IReadOnlyList<string> conflicts, string fullNameChoice) => new()
    {
        Id = real.Id,
        LicenseId = real.LicenseId,
        Platform = real.Platform,
        Username = real.Username,
        DisplayName = real.DisplayName,
        GroupId = real.GroupId,
        PurgedAt = real.PurgedAt,
        MergedIntoId = real.MergedIntoId,
        FullName = conflicts.Contains(UsernameFixFieldRules.FullName)
            ? (fullNameChoice == UsernameFixFieldRules.WrongChoice ? wrong.FullName : real.FullName)
            : (string.IsNullOrWhiteSpace(real.FullName) ? wrong.FullName : real.FullName),
        Phone = UsernameFixFieldRules.PhoneAfter(wrong, real),
    };

    /// <summary>T'nin anahtarındaki kaldırılmamış takma adın güncel hedefi (<c>alias-exists</c> metnindeki hesap).</summary>
    private async Task<UsernameFixAccountDto?> AliasOwnerAsync(UsernameFixSubject s, CancellationToken ct)
    {
        (string Platform, string IdentityKey) key = (s.Wrong.Platform, WpfCustomerProjection.IdentityKeyOf(s.Wrong.Username));
        var hits = await aliases.FindActiveAsync(s.LicenseId, [key], ct);
        if (!hits.TryGetValue(key, out var hit)) return null;
        var owner = await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(p => p.LicenseId == s.LicenseId && p.Id == hit.TargetCustomerId, ct);
        return new UsernameFixAccountDto(N(hit.TargetCustomerId), owner is null ? null : HandleOf(owner));
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string N(Guid id) => id.ToString("N");

    /// <summary>Satırın tanıtıcısı; KVKK ile silinmiş satırda "(silinmiş hesap)" (kişi satırlarının kuralı).</summary>
    private static string? HandleOf(WpfCustomerProjection p) =>
        CustomerIdentity.HandleOrPurged(p.PurgedAt is not null, p.Platform, p.Username, p.DisplayName, p.DisplayName, p.FullName);

    private static PersonMembership.MemberRow MemberOf(WpfCustomerProjection p, string? phone) =>
        new(p.Id, p.PurgedAt is not null, phone);

    /// <summary>Adres bloğunun gösterilen hâli: "İlçe / İl" (boş parça atlanır).</summary>
    private static string PlaceOf(WpfCustomerProjection row) =>
        string.Join(" / ", new[] { row.District, row.City }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    /// <summary><paramref name="a"/>'nın damgası <paramref name="b"/>'ninkinden yeni mi (damgasız en eskidir).</summary>
    private static bool Newer(DateTimeOffset? a, DateTimeOffset? b) => (a ?? DateTimeOffset.MinValue) > (b ?? DateTimeOffset.MinValue);

    private static string ChoiceOf(bool wrongWins) =>
        wrongWins ? UsernameFixFieldRules.WrongChoice : UsernameFixFieldRules.RealChoice;
}
