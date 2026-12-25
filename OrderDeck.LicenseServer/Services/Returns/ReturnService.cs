using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// İade paketini kaydeder (iade planı 2026-12-16 G28; değişim v1 = iade + not). Siparişlerin teslimi, fiziksel dönüş ve
/// fire hareketleri, tek iade alacağı, değişim notları, stok özeti ve varsa bildirim niyeti <b>tek SQL işleminde</b>
/// kesinleşir ya da hiçbiri yazılmaz. Satış, yayın, kargo, ödeme isteği ya da başka bakiye hareketi oluşmaz; iade hiçbir
/// siparişi iptal etmez, not hedef bedeni stoktan düşmez. Dış çağrı yapılmaz: mesajı G30'un işi gönderir.
///
/// <para><b>Kilit sırası</b> (G17, S02, S10): işlem açılır açılmaz lisansın iade kaynağı paylaşımlı; damga ve aktör onun
/// altında okunur. Sonra kişinin (eylem üyeleri; birleşik müşteri spec'i 2026-12-21 §7.3) ve dosyaların kargo kilitleri
/// tek çağrıda, gerekiyorsa yayın başına sıralı
/// <c>backup-link</c> kilitleri, en son paketin güncel, geçmiş ve doğrulanan asıllardan gelen bütün ürünleri için GUID
/// sıralı paylaşımlı yapı kilitleri (tek hazırlık). Katalog ve değişim hedefi ilk kez bu kilitler altında okunur. Ürün
/// yapısı meşgulse bekleme yoktur: paket geri alınır, 409 <c>stale</c>.</para>
///
/// <para><b>Tekillik.</b> Sipariş aynı lisans, boş iade bağı ve okunan <c>SyncVersion</c> ile koşullu güncellenir
/// (ikisi de eşzamanlılık jetonu); bir satır bile kaybederse bütün paket geri alınır. Aynı paket kimliği ikinci kez
/// kaydedilemez. Sayım sürümü, <c>RequestId</c> ve fiyat istemciden alınmaz.</para>
///
/// <para><b>Hatalar.</b> Biçim ve tutar kuralı <see cref="InvalidReturnException"/> (400), lisans, aktör, müşteri ya da
/// sipariş kapsam dışı <see cref="KeyNotFoundException"/> (404), güncel durumla çatışma
/// <see cref="ReturnConflictException"/> (409). Bunların dışındaki SQL hataları gizlenmez.</para>
/// </summary>
public sealed class ReturnService
{
    /// <summary>İstek biçimi geçersiz: boş paket ya da müşteri kimliği, satırsız paket, boş sipariş kimliği, eksik hata
    /// yanıtı, tanımsız tür ya da değişim dışı satırda yeni varyant / değişimde eksik varyant.</summary>
    public const string CodeInvalidRequest = "invalid-return";

    /// <summary>Aynı sipariş pakette birden çok kez geçiyor.</summary>
    public const string CodeDuplicateLine = "duplicate-line";

    /// <summary>Lisansın iade kuralı açılmamış (<see cref="License.StockCancellationEnabledAt"/> boş): yeni paket
    /// yazılmaz.</summary>
    public const string CodeReturnsDisabled = "order-returns-disabled";

    /// <summary>Bu paket kimliği bu lisansta zaten kayıtlı; sonuç GET ile okunur.</summary>
    public const string CodeBatchExists = "return-batch-exists";

    /// <summary>Satır daha önce bir paketle işlenmiş.</summary>
    public const string CodeAlreadyReturned = "order-already-returned";

    /// <summary>Satırın ya da kargo ayarının sürümü güncel değil, ya da eşzamanlı bir yazım araya girdi.</summary>
    public const string CodeStale = "return-stale";

    /// <summary>Satır artık iade edilebilir değil (<see cref="ReturnEligibility.Allows"/>).</summary>
    public const string CodeNotEligible = "order-not-returnable";

    /// <summary>Ürün bağı boş kesin yedeğin aslı doğrulanamadı (<see cref="ReturnEligibility.RequiresBackupProduct"/>).
    /// Yeniden denenebilir: asıl geldikten sonra güncel sürümle.</summary>
    public const string CodeBackupUnresolved = "backup-unresolved";

    /// <summary>Değişim hedefi aynı üründe farklı, etkin bir varyant değil ya da ürün arşivli veya eksensiz.</summary>
    public const string CodeTargetUnavailable = "exchange-target-unavailable";

    /// <summary>Lisansın bağlı WhatsApp hesabının etkin durumu (<see cref="WhatsAppAccount.Status"/>).</summary>
    private const string ActiveAccountStatus = "active";

    private const string BatchPrimaryKey = "PK_ReturnBatches";

    /// <summary>Kaynak sipariş başına tek değişim notu: kesişen eşzamanlı paketin bilinen benzersizliği.</summary>
    private const string ExchangeSourceIndex = "IX_PendingExchanges_LicenseId_SourceOrderId";

    private readonly LicenseDbContext _db;
    private readonly PersonScopeReader _people;
    private readonly ReturnBalanceWriter _balance;
    private readonly PendingExchangeService _exchanges;
    private readonly StockLedgerWriter _ledger;

    public ReturnService(
        LicenseDbContext db,
        PersonScopeReader people,
        ReturnBalanceWriter balance,
        PendingExchangeService exchanges,
        StockLedgerWriter ledger)
    {
        _db = db;
        _people = people;
        _balance = balance;
        _exchanges = exchanges;
        _ledger = ledger;
    }

    /// <summary>
    /// Paketi tek işlemde kaydeder ve kayıt anındaki sonucu döner.
    /// </summary>
    /// <param name="licenseId">Çağıranın çözdüğü lisans.</param>
    /// <param name="ownerId">Lisansın sahibi (yayıncı); alacak hareketinin <c>CreatedByCustomerId</c>'si.</param>
    /// <param name="operatorId">Paketi kaydeden eleman; sahipte boş. Dönüş ve fire hareketlerine yazılır.</param>
    /// <param name="request">Paket.</param>
    /// <param name="ct">İptal.</param>
    public async Task<ReturnResultDto> SaveAsync(
        Guid licenseId, Guid ownerId, Guid? operatorId, SaveReturnRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var lines = Validate(request);

        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;
        try
        {
            var staged = await StageAsync(licenseId, ownerId, operatorId, request, lines, ct);
            await _db.SaveChangesAsync(ct);
            if (transaction is not null)
            {
                await VerifyAsync(staged, ct);
                await transaction.CommitAsync(ct);
            }
            return staged.Result;
        }
        catch (SalesCommandRejection rejection)
        {
            // Lisans kaynağı, kargo, yedek ya da ürün yapısı kilidi alınamadı (G17 gibi 409): hiçbir şey yazılmadı.
            _db.ChangeTracker.Clear();
            throw new ReturnConflictException(rejection.Code, rejection.Message);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || PersonBalance.IsDeadlock(ex))
        {
            // Koşullu güncelleme çatışmasında ve SQL kilitlenmesinde tüm paket baştan kurulmalı.
            _db.ChangeTracker.Clear();
            throw new ReturnConflictException(CodeStale, "Satırlar bu arada değişti; listeyi yenileyip yeniden deneyin.");
        }
        catch (DbUpdateException e) when (IsBatchKeyViolation(e))
        {
            _db.ChangeTracker.Clear();
            throw new ReturnConflictException(CodeBatchExists, "Bu paket zaten kaydedildi.");
        }
        catch (DbUpdateException e) when (PersonBalance.IsDuplicateBalanceRow(e))
        {
            // Satır yokken alacak INSERT ile yazılırken başka yazım aynı müşterinin bakiye satırını açtı: var olan satırın
            // UpdatedAt jetonu yarışı gibi bütün paket geri alınır, yeniden denenebilir.
            _db.ChangeTracker.Clear();
            throw new ReturnConflictException(CodeStale, "Satırlar bu arada değişti; listeyi yenileyip yeniden deneyin.");
        }
        catch (DbUpdateException e) when (IsExchangeSourceViolation(e))
        {
            // Kesişen paket aynı satırın notunu önce yazdı: koşullu güncelleme gibi bütün paket geri alınır. Savunma dalı:
            // kesişen paketler müşteri ve kargo kilidinde sıralandığından kaybeden önce order-already-returned ya da
            // eşzamanlılık hatası alır; bu indeks ihlali yalnız o sıralama bir gün delinirse görülür.
            _db.ChangeTracker.Clear();
            throw new ReturnConflictException(CodeStale, "Satırlar bu arada değişti; listeyi yenileyip yeniden deneyin.");
        }
        catch
        {
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    private sealed record Staged(ReturnResultDto Result, ReturnBatch Batch, List<Order> Rows,
        ReturnBalanceWriter.Card Card);

    // Müşteri birleşmesi sürümü artırmayabilir. Yazımdan sonra satır kilitleri
    // bizdeyken müşteriyi ve hesapta kullanılan fiyatı son kez doğrula.
    private async Task VerifyAsync(Staged staged, CancellationToken ct)
    {
        var batch = staged.Batch;
        var license = batch.LicenseId;
        if (!await _db.WpfCustomerProjections.WithRepeatableRead().AsNoTracking()
                .AnyAsync(p => p.LicenseId == license && p.Id == batch.WpfCustomerId
                    && p.MergedIntoId == null && p.PurgedAt == null, ct))
            throw new DbUpdateConcurrencyException();

        var ids = staged.Rows.Select(o => o.Id).ToList();
        var saved = await _db.Orders.AsNoTracking().Where(o => o.LicenseId == license && ids.Contains(o.Id))
            .Select(o => new { o.Id, o.CustomerId, o.Price })
            .ToDictionaryAsync(o => o.Id, ct);
        if (staged.Rows.Any(o => !saved.TryGetValue(o.Id, out var row)
                || row.CustomerId != o.CustomerId || row.Price != o.Price))
            throw new DbUpdateConcurrencyException();

        await _balance.VerifyAsync(batch, staged.Card, ct);
    }

    /// <summary>Kaydetmeden önceki bütün okuma, kilit ve hazırlık; yalnız izleyiciye yazar.</summary>
    private async Task<Staged> StageAsync(
        Guid licenseId, Guid ownerId, Guid? operatorId, SaveReturnRequest request,
        IReadOnlyList<ReturnLineRequest> lines, CancellationToken ct)
    {
        // 1. Lisansın iade kaynağı ilk kilittir (G17); damga ve aktör ancak onun altında okunur.
        await SalesCommandLock.AcquireOrderReturnsSharedAsync(_db, licenseId, ct);
        var license = await _db.Licenses.AsNoTracking()
                          .Where(l => l.Id == licenseId)
                          .Select(l => new { l.CustomerId, l.StockCancellationEnabledAt })
                          .SingleOrDefaultAsync(ct)
                      ?? throw new KeyNotFoundException("Lisans bulunamadı.");
        if (license.CustomerId != ownerId) throw new KeyNotFoundException("Lisans bu sahibin değil.");
        if (operatorId is { } staff
            && !await _db.OperatorUsers.AsNoTracking()
                .AnyAsync(o => o.Id == staff && o.LicenseId == licenseId && o.RevokedAt == null, ct))
            throw new KeyNotFoundException("Eleman bu lisansa bağlı değil.");
        if (license.StockCancellationEnabledAt is null)
            throw new ReturnConflictException(CodeReturnsDisabled, "Bu lisansta iade kaydı henüz açılmadı.");

        if (await _db.ReturnBatches.AsNoTracking().AnyAsync(b => b.LicenseId == licenseId && b.Id == request.BatchId, ct))
            throw new ReturnConflictException(CodeBatchExists, "Bu paket zaten kaydedildi.");

        // 2. Kişi ve dosyalar (G17 sırası; birleşik müşteri spec'i 2026-12-21 §7.1, §7.3): kargo kilitleri ön okumayla
        //    belirlenir ve TEK çağrıda alınır — ön okumanın müşterileri ∪ kişinin eylem üyeleri ∪ açılan anahtarın asıl
        //    kaydı (temsil satırı eylem üyelerinin içindedir). İkinci bir kilit çağrısı aynı kilitleri kargo bağlamanın
        //    ters sırasıyla alırdı. Kilit altında kişi ve siparişler yeniden okunur.
        var ids = lines.Select(l => l.OrderId).ToList();
        var preview = await _db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && ids.Contains(o.Id))
            .Select(o => new { o.CustomerId, o.ShipmentId })
            .ToListAsync(ct);
        var opened = request.CustomerId.ToString("N");
        var seen = await _people.ReadAsync(licenseId, opened, ct);
        await StockCancellationPolicy.LockCustomersAsync(_db, licenseId,
            preview.Select(o => o.CustomerId).Concat(seen.ActionMembers).Append(seen.CanonicalKey),
            preview.Select(o => o.ShipmentId).OfType<Guid>().Distinct().ToList(), ct);

        // Kilit altında: üyelik, sipariş anahtarları (arada açılan kopya) ya da temsil satırı değiştiyse bayat. Asıl
        // kaydın arada kopyaya dönmesi (birleşme, çözümle kilitli okuma arasında) projeksiyonu görünmez kılar: o da bayat.
        // Bundan sonra yalnız bu okuma kullanılır.
        var person = await _people.ReadAsync(licenseId, opened, ct, hold: true);
        if (!string.Equals(person.CanonicalKey, seen.CanonicalKey, StringComparison.Ordinal)
            || !string.Equals(person.MemberKey, seen.MemberKey, StringComparison.Ordinal)
            || !string.Equals(person.ScopeKey, seen.ScopeKey, StringComparison.Ordinal)
            || !string.Equals(person.Representative, seen.Representative, StringComparison.Ordinal)
            || person.RepresentativeHasProjection != seen.RepresentativeHasProjection)
            throw new ReturnConflictException(CodeStale, "Müşteri kaydı bu arada değişti; yeniden deneyin.");

        // Çapa = temsil satırı (A4): alacak, değişim notları ve paket buraya yazılır. Arama gibi yalnız bu lisansta
        // silinmemiş kayıt kabul edilir; temsil satırı canlı üye varken canlıdır, silinmişse kişide canlı üye yoktur.
        var anchor = Guid.TryParseExact(person.Representative, "N", out var representative)
            ? representative
            : throw new KeyNotFoundException("Müşteri bu lisansta bulunamadı.");
        if (!await _db.WpfCustomerProjections.AsNoTracking()
                .AnyAsync(p => p.LicenseId == licenseId && p.Id == anchor && p.PurgedAt == null, ct))
            throw new KeyNotFoundException("Müşteri bu lisansta bulunamadı.");
        var members = person.ActionMembers.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var orders = await _db.Orders.AsTracking()
            .Where(o => o.LicenseId == licenseId && ids.Contains(o.Id))
            .ToDictionaryAsync(o => o.Id, ct);
        foreach (var line in lines)
        {
            // Satırın sahibi kişinin bir eylem üyesi (asıl kayıt ya da kopyası; gruplu kişide silinmiş üye dahil, A3).
            // Satırlar farklı üyelerin olabilir: karışık hesaplı paket tek kayıttır (A4).
            if (!orders.TryGetValue(line.OrderId, out var order)
                || !Guid.TryParseExact(order.CustomerId, "N", out _)
                || person.MemberOf(order.CustomerId) is not { } owner || !members.Contains(owner))
                throw new KeyNotFoundException("Sipariş bu müşterinin değil.");
            if (order.ReturnBatchId is not null)
                throw new ReturnConflictException(CodeAlreadyReturned, "Satır daha önce iade alındı.");
            if (order.SyncVersion != line.Version)
                throw new ReturnConflictException(CodeStale, "Satır bu arada değişti; listeyi yenileyin.");
        }

        var shipmentIds = orders.Values.Select(o => o.ShipmentId).OfType<Guid>().Distinct().ToList();
        var shipments = await _db.Shipments.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && shipmentIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);
        var rows = lines.Select(l => orders[l.OrderId]).ToList();
        foreach (var order in rows)
            if (!ReturnEligibility.Allows(order, order.ShipmentId is { } sid ? shipments.GetValueOrDefault(sid) : null))
                throw new ReturnConflictException(CodeNotEligible, "Satır artık iade edilebilir değil.");

        // 3. Ürünsüz kesin yedekler: süzmeden önce hepsinin kayıtlı ebeveyni olmalı (S02 CanFill bu satırları atlar).
        var backups = rows.Where(ReturnEligibility.RequiresBackupProduct).ToList();
        if (backups.Any(b => ReturnEligibility.RecordedParentOf(b) is null))
            throw BackupUnresolved();

        // 4. Tek hazırlık: yedek varsa S02 (backup-link kilitleri + bütün ürünlerin sıralı Shared kilidi), yoksa doğrudan.
        StockLedgerWriter.Batch ledgerBatch;
        IReadOnlyList<Order> filled = [];
        if (backups.Count > 0)
        {
            (filled, ledgerBatch) = await new BackupProductLink(_db).PrepareAsync(
                _ledger, licenseId, rows, backups, insertedParents: [], ct);
            var filledIds = filled.Select(o => o.Id).ToHashSet();
            if (backups.Any(b => !filledIds.Contains(b.Id)))
                throw BackupUnresolved();
        }
        else
        {
            ledgerBatch = await _ledger.PrepareAsync(licenseId, rows.Select(o => o.Id), rows.Select(o => o.ProductId), ct);
        }

        // 5. Kilitler altında: ayar sürümü, değişim hedefleri ve siparişin güncel fiyatı (G08).
        var settings = await LicenseShippingSettingsStore.ReadAsync(_db, licenseId, ct);
        if (settings.Version != request.SettingsVersion)
            throw new ReturnConflictException(CodeStale, "Kargo ayarı bu arada değişti; listeyi yenileyin.");

        var targets = await TargetsAsync(licenseId, lines, orders, ct);
        var priced = lines
            .Select(l => new PricedReturnLine(
                l.Kind, orders[l.OrderId].CancelledAt is not null, l.RefundDamaged, ReturnPricing.EligibleAmount(orders[l.OrderId])))
            .ToList();
        var totals = ReturnPricing.Calculate(priced, request.OurFault!.Value, request.ShippingFee);

        // 6. Paket ve teslim: kaynak siparişin sürümü bir kez artar; iptal, kargo ve katalog bağı (doğrulanan boş yedek
        //    bağı dışında) değişmez.
        var now = DateTimeOffset.UtcNow;
        var batch = new ReturnBatch
        {
            LicenseId = licenseId,
            Id = request.BatchId,
            WpfCustomerId = anchor,
            OperatorId = operatorId,
            CreatedAt = now,
            OurFault = request.OurFault.Value,
            ShippingFee = totals.ReturnFee > 0m ? request.ShippingFee : null,
            SettingsVersion = settings.Version,
            Original = totals.Original,
            ReturnFee = totals.ReturnFee,
            Credit = totals.Credit,
        };
        _db.ReturnBatches.Add(batch);
        foreach (var line in lines)
        {
            var order = orders[line.OrderId];
            order.ReturnBatchId = batch.Id;
            order.ReturnedAs = line.Kind;
            order.RefundDamaged = line.RefundDamaged;
            order.ReturnEligibleAmount = ReturnPricing.EligibleAmount(order);
            order.SyncVersion++;
            order.UpdatedAt = now;
        }

        // 7. Aynı hazırlıkla fiziksel dönüş ve fire (G12); özet yalnız bu yazımın bu paket için eklediklerinden.
        var inputs = BackupProductLink.LedgerRows(rows, filled)
            .Select(i => i with { ReturnedAt = now, OperatorId = operatorId })
            .ToList();
        var written = await _ledger.ApplyAsync(ledgerBatch, inputs, now, ct);
        var summary = Summarize(written, orders.Keys.ToHashSet());
        batch.StockDelta = summary.StockDelta;
        batch.WasteZeroCount = summary.WasteZeroCount;
        batch.WasteMinusOneCount = summary.WasteMinusOneCount;

        // 8. Tek alacak (G24) ve değişim notları (G25).
        var card = await _balance.StageCardAsync(batch, ownerId, totals, ct);
        var notes = lines
            .Where(l => l.Kind == ReturnKind.Exchange)
            .Select(l => _exchanges.Create(batch, orders[l.OrderId], targets[l.OrderId]).Id)
            .ToArray();

        // 9. Mesaj kayıt anında sabitlenir (G09); iptal nedeniyle alacaksız teslimde niyet yok.
        var draft = ReturnMessage.Build(priced, totals, card.Amount);
        if (draft is not null)
        {
            batch.MessageText = draft.Text;
            batch.TemplateName = draft.Template.Name;
            batch.TemplateLanguageCode = draft.Template.LanguageCode;
            batch.TemplateParams = draft.Template.BodyParams.ToArray();
            var sender = await _db.WhatsAppAccounts.AsNoTracking()
                .Where(a => a.LicenseId == licenseId && a.Status == ActiveAccountStatus)
                .OrderBy(a => a.ConnectedAt).ThenBy(a => a.Id)
                .Select(a => new { a.Id, a.WabaId, a.PhoneNumberId })
                .FirstOrDefaultAsync(ct);
            if (sender is not null && !string.IsNullOrWhiteSpace(sender.WabaId)
                && !string.IsNullOrWhiteSpace(sender.PhoneNumberId))
            {
                batch.SenderAccountId = sender.Id;
                batch.SenderWabaId = sender.WabaId;
                batch.SenderPhoneNumberId = sender.PhoneNumberId;
                batch.MessageStatus = ReturnMessageStatus.Pending;
            }
            else
            {
                batch.MessageStatus = ReturnMessageStatus.CopyOnly;
            }
        }

        var result = new ReturnResultDto(
            batch.Id, totals, summary, SortedNotes(notes), batch.MessageText, batch.MessageStatus?.ToString());
        return new Staged(result, batch, rows, card);
    }

    /// <summary>
    /// Kaydedilmiş paketin sonucu (iade planı G29; yanıtı kaybolan istemci aynı paket kimliğiyle okur). Yalnız paketin
    /// kayıtta sabitlenen değerleri: tutarlar, stok özeti, bu paketin açtığı notların kimlikleri (kapanmış olsalar da),
    /// sabit metin ve gönderimin güncel durumu. Açık not listesinden, güncel bakiyeden ya da hareket geçmişinden sonuç
    /// türetilmez; hiçbir şey yazılmaz. Sonuç aynı lisansın sahibine (<paramref name="operatorId"/> boş) ya da paketi
    /// kaydeden elemana açıktır; başka elemanın, başka lisansın ya da kaydedilmemiş paket null döner (uçta 404).
    /// </summary>
    /// <param name="licenseId">Çağıranın çözdüğü lisans.</param>
    /// <param name="batchId">İstemcinin paket kimliği.</param>
    /// <param name="operatorId">İsteyen eleman; sahipte boş.</param>
    /// <param name="ct">İptal.</param>
    public async Task<ReturnResultDto?> ResultAsync(
        Guid licenseId, Guid batchId, Guid? operatorId, CancellationToken ct)
    {
        var batch = await _db.ReturnBatches.AsNoTracking()
            .Where(b => b.LicenseId == licenseId && b.Id == batchId
                        && (operatorId == null || b.OperatorId == operatorId))
            .Select(b => new
            {
                b.Id, b.Original, b.ReturnFee, b.Credit, b.StockDelta, b.WasteZeroCount, b.WasteMinusOneCount,
                b.MessageText, b.MessageStatus,
            })
            .SingleOrDefaultAsync(ct);
        if (batch is null) return null;

        var notes = await _db.PendingExchanges.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.BatchId == batchId)
            .Select(p => p.Id)
            .ToListAsync(ct);
        return new ReturnResultDto(
            batch.Id,
            new ReturnTotals(batch.Original, batch.ReturnFee, batch.Credit),
            new ReturnStockSummary(batch.StockDelta, batch.WasteZeroCount, batch.WasteMinusOneCount),
            SortedNotes(notes),
            batch.MessageText,
            batch.MessageStatus?.ToString());
    }

    /// <summary>Not kimlikleri kayıtta ve okumada aynı sırada (.NET GUID sırası): iki yanıt birebir aynıdır.</summary>
    private static Guid[] SortedNotes(IEnumerable<Guid> ids) => ids.Order().ToArray();

    /// <summary>
    /// Değişim satırlarının hedefleri, ürünleriyle (izlenen; not beden ve rengi eksen rolünden okur). S10 kilitleri
    /// altında, G23 listesinin kuralıyla (<see cref="ReturnQueries.IsExchangeTarget"/>): aynı lisansta, satırın (yedekte
    /// doğrulanan) ürünüyle aynı üründe, etkin ve satırın varyantından farklı; ürün arşivlenmemiş ve eksenli.
    /// </summary>
    private async Task<Dictionary<Guid, ProductVariant>> TargetsAsync(
        Guid licenseId, IReadOnlyList<ReturnLineRequest> lines, IReadOnlyDictionary<Guid, Order> orders,
        CancellationToken ct)
    {
        var exchanges = lines.Where(l => l.Kind == ReturnKind.Exchange).ToList();
        if (exchanges.Count == 0) return [];

        var variantIds = exchanges.Select(l => l.NewVariantId!.Value).Distinct().ToList();
        var variants = await _db.ProductVariants.AsTracking().Include(v => v.Product)
            .Where(v => v.LicenseId == licenseId && variantIds.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, ct);

        var result = new Dictionary<Guid, ProductVariant>();
        foreach (var line in exchanges)
        {
            var order = orders[line.OrderId];
            if (!variants.TryGetValue(line.NewVariantId!.Value, out var target)
                || target.Product is not { } product
                || product.LicenseId != licenseId
                || order.ProductId is not { } productId || target.ProductId != productId
                || !ReturnQueries.IsExchangeTarget(product.IsArchived,
                    axisless: product.Axis1Name is null && product.Axis2Name is null,
                    target.IsActive, target.Id, order.ProductVariantId))
                throw new ReturnConflictException(CodeTargetUnavailable, "İstenen varyant artık seçilemiyor.");
            result[line.OrderId] = target;
        }
        return result;
    }

    /// <summary>Yalnız bu paketin siparişleri için bu yazımda eklenen hareketler: net fark ve iki fire türünün adedi.</summary>
    private static ReturnStockSummary Summarize(IReadOnlyList<LedgerWrite> written, IReadOnlySet<Guid> orderIds)
    {
        var own = written.Where(w => orderIds.Contains(w.OrderId)).ToList();
        return new ReturnStockSummary(
            own.Sum(w => w.Quantity),
            own.Count(w => w.Reason == StockMovementReason.Waste && w.Quantity == 0),
            own.Count(w => w.Reason == StockMovementReason.Waste && w.Quantity == -1));
    }

    /// <summary>Biçim denetimi, işlem açılmadan; satırları istek sırasıyla döner.</summary>
    private static IReadOnlyList<ReturnLineRequest> Validate(SaveReturnRequest request)
    {
        if (request.BatchId == Guid.Empty || request.CustomerId == Guid.Empty || request.OurFault is null
            || request.Lines is not { Length: > 0 } lines)
            throw new InvalidReturnException(CodeInvalidRequest);

        var seen = new HashSet<Guid>();
        foreach (var line in lines)
        {
            if (line is null || line.OrderId == Guid.Empty || !Enum.IsDefined(line.Kind))
                throw new InvalidReturnException(CodeInvalidRequest);
            if (!seen.Add(line.OrderId))
                throw new InvalidReturnException(CodeDuplicateLine);
            if ((line.Kind == ReturnKind.Exchange) != (line.NewVariantId is { } target && target != Guid.Empty))
                throw new InvalidReturnException(CodeInvalidRequest);
            if ((line.Kind == ReturnKind.Damaged) != line.RefundDamaged.HasValue)
                throw new InvalidReturnException(ReturnPricing.CodeInvalidDamageAnswer);
        }
        return lines;
    }

    private static ReturnConflictException BackupUnresolved() =>
        new(CodeBackupUnresolved,
            "Yedek satırın asıl satışı henüz doğrulanamadı; asıl geldikten sonra listeyi yenileyip yeniden deneyin.");

    /// <summary>Aynı paket kimliğinin eşzamanlı ikinci kaydı (birincil anahtar).</summary>
    private static bool IsBatchKeyViolation(DbUpdateException e) =>
        e.InnerException is SqlException { Number: 2627 or 2601 } sql
        && sql.Message.Contains(BatchPrimaryKey, StringComparison.Ordinal);

    /// <summary>Aynı kaynak siparişin notunu eşzamanlı başka paket yazdı (kaynak başına tek not). Mal kabulünün
    /// <c>RequestId</c> indeksi gibi başka benzersizlikler iade tekrarı sayılmaz, gizlenmez.</summary>
    private static bool IsExchangeSourceViolation(DbUpdateException e) =>
        e.InnerException is SqlException { Number: 2627 or 2601 } sql
        && sql.Message.Contains(ExchangeSourceIndex, StringComparison.Ordinal);
}
