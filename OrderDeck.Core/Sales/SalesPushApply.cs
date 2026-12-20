using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Shared.Sales;

namespace OrderDeck.Core.Sales;

/// <summary>Etiket birimlerinin teldeki adları (spec 2026-10-13 §2, §4.2 <c>ignoredUnits</c>; sunucuda
/// <c>OrderUnitMapping.WireName</c>).</summary>
public static class SalesPushUnits
{
    /// <summary>Fiyat {Price, PriceCorrectedAt, PaidPrice}.</summary>
    public const string Price = "price";
    /// <summary>İptal {CancelledAt, CancelReason}.</summary>
    public const string Cancel = "cancel";
    /// <summary>Yedek {IsTentativeBackup}.</summary>
    public const string Backup = "backup";
    /// <summary>Kargo bağı {ShipmentId}.</summary>
    public const string Shipment = "shipment";
    /// <summary>Baskı {PrintedAt, PrintBatchId, PrintSeq}.</summary>
    public const string Print = "print";

    /// <summary>Karşılaştırılan beş birim.</summary>
    public static IReadOnlyList<string> All { get; } = [Price, Cancel, Backup, Shipment, Print];
}

/// <summary>Sunucunun gönderilen satır için bildirdiği sonuç.</summary>
public enum LabelPushVerdictKind
{
    Applied,
    Ignored,
    Rejected,
}

/// <summary>
/// Sunucunun güncel satırının (<c>current</c>, akış öğesi biçimi) birim alanları, yerel biçimde: unix saniye,
/// "N" biçimli kimlik. Çakışma kaydı için komut ve baskı damgaları tam hassasiyetle taşınır.
/// Oluşum alanları ve CustomerId bilerek YOK: yanıt uygulaması onları hiç yazmaz (DM4).
/// </summary>
/// <param name="Version">Satırın sunucudaki sürümü — yerelde <c>ServerVersion</c> olur, sonraki gönderimin
/// <c>baseVersion</c>'ı.</param>
public sealed record LabelServerState(
    int Version,
    decimal Price,
    long? PriceCorrectedAt,
    decimal? PaidPrice,
    long? CancelledAt,
    string? CancelReason,
    bool IsTentativeBackup,
    string? ShipmentId,
    long? PrintedAt,
    string? PrintBatchId,
    long? PrintSeq,
    long? CancelSubsecondTicks = null,
    DateTimeOffset? PriceSetAt = null, DateTimeOffset? CancelSetAt = null,
    DateTimeOffset? BackupSetAt = null, DateTimeOffset? ShipmentSetAt = null,
    DateTimeOffset? SessionReleasedAt = null, DateTimeOffset? PrintStamp = null);

/// <summary>Tek yanıt ve ona ait değişmez gönderim. Deneme dışı yerel uygulamalarda
/// <c>Revision</c> karşılaştırması geçerlidir. Reddedilen eklemede Current boştur.</summary>
public sealed record LabelPushVerdict(
    string LabelId,
    long Revision,
    LabelPushVerdictKind Kind,
    IReadOnlyList<string> IgnoredUnits,
    string? Reason,
    LabelServerState? Current,
    LabelPushRow? Attempt = null,
    int? AppliedVersion = null,
    string? ServerShipmentId = null);

/// <summary><see cref="SalesPushApply.Apply"/>'ın sonucu.</summary>
public enum LabelPushApplyStatus
{
    /// <summary>Yanıt uygulandı. Sunucudan farklı kalan yerel birimler sonraki turda gider.</summary>
    Applied,

    /// <summary><c>current</c> yok (reddedilen ekleme): iz yazıldı ve satır onaylandı — son durum, yeniden
    /// gönderilmez.</summary>
    Terminal,

    /// <summary>Deneme dışındaki doğrudan uygulamanın revizyonu artık geçerli değil.</summary>
    Stale,

    /// <summary>Satır zaten onaylanmış (aynı yanıt ikinci kez): hiçbir şey yazılmadı.</summary>
    AlreadyAcknowledged,

    /// <summary>Etiket yerelde yok: hiçbir şey yazılmadı.</summary>
    Missing,
}

/// <param name="ChangedUnits">Yerel değeri değişen birimler (teldeki adlarıyla).</param>
/// <param name="PrintDiscard">Basılmış kâğıt sunucuda alınmadı çünkü sipariş başka bilgisayarda komutla iptal
/// edilmişti (K3 <c>cancelled-elsewhere</c>): operatöre "kâğıdı imha et" denmeli.</param>
/// <param name="Shipments">Y5 dosya bloğunun sonucu (§7.4); blok çalışmadıysa boş.</param>
public sealed record LabelPushApplyResult(
    LabelPushApplyStatus Status,
    IReadOnlyList<string> ChangedUnits,
    bool PrintDiscard,
    ShipmentAdjustResult Shipments)
{
    public bool HasConflict { get; init; }

    internal static LabelPushApplyResult Of(LabelPushApplyStatus status) =>
        new(status, Array.Empty<string>(), false, ShipmentAdjustResult.None);
}

/// <summary>
/// orders/sync yanıtını deneme ile karşılaştırır. Uygulanan yazımda sunucu durumu gönderilen
/// görüntüdür. Yok sayılan veya reddedilen yazımda durum ve sürüm birlikte Current'tan gelir.
/// Sunucuda denemeden farklı olan birimler yerelde de değiştirilir. Diğer birimlerde uçuşta
/// yapılmış düzenlemeler kalır. Oluşum alanları ve CustomerId yazılmaz (DM4).
///
/// <para><b>Aynı işlemde</b> (kilit sırası U17: tek bağlantı, kapsamın işlemi):</para>
/// <list type="bullet">
/// <item>Etiket kilit altında (<see cref="SyncApplyScope"/>) yazılır: 049 tetikleyicileri susar — mod 1'deki kargo
/// bağı ve <c>Authority = 'server'</c> oturumun etiketi de yazılır, kuyruğa alma tetikleyicisi Revision'ı artırmaz.
/// Satır yalnız bütün birimler uzlaştığında onaylanır. Revision değişmez (DM8).</item>
/// <item>Y5 dosya bloğu (<see cref="ShipmentAmountAdjuster"/>, §7.4): etiketin dosyadaki payı (bağlı ∧ iptal
/// edilmemiş ∧ geçici yedek değil → fiyat; <c>LabelRules.DerivedShipmentAmount</c>) önce ve sonra hesaplanır, fark
/// dosyaya yazılır; bağ değiştiyse eski dosyadan düşülür, yenisine eklenir. Mod 1'de, kargolanmış ve yerelde olmayan
/// dosyada blok yazmaz (adjuster'ın kuralları). Fark okunan satırla <c>current</c> arasındadır: aynı yanıtı ikinci
/// kez uygulamak sıfır fark üretir.</item>
/// <item>Müşteri toplamı etiketlerden türetilir (<see cref="CustomerAggregateSql"/>, §6.1). CustomerId yazılmadığı
/// için eski ve yeni müşteri aynıdır.</item>
/// <item>Çakışmada tek <c>SalesConflictLog</c> satırı, yalnız neden ve birimler (§9).</item>
/// </list>
///
/// <para>Deneme kimliği aynı işlemde tüketilir. Tekrarlanan bir yanıt daha yeni denemeyi
/// onaylayamaz. Bir hata bütün yazımları ve denemenin silinmesini birlikte geri alır.</para>
///
/// <para><b>Reddedilen ekleme</b> (<c>current</c> yok, ör. <c>session-owned-elsewhere</c>): iz ve onay; son durum —
/// satır yeniden gönderilmez, birimlerine dokunulmaz.</para>
///
/// <para><b>Kâğıt imhası (K3).</b> Baskı birimi yok sayıldıysa ve yerelde basılmış satırın <c>current</c>'ında
/// <c>PrintedAt</c> boşsa sipariş başka bilgisayarda komutla iptal edilmiştir (<c>cancelled-elsewhere</c>; sunucuda
/// PrintedAt boşken baskının yok sayılmasının tek nedeni budur). Satırın nedeni ret nedeni olsa bile
/// (<c>session-released</c>) bu böyle anlaşılır.</para>
/// </summary>
public sealed class SalesPushApply
{
    private readonly IDbConnectionFactory _factory;
    private readonly StockBalanceProvider? _stock;

    public SalesPushApply(IDbConnectionFactory factory, StockBalanceProvider? stock = null)
    {
        _factory = factory;
        _stock = stock;
    }

    public LabelPushApplyResult Apply(LabelPushVerdict verdict, long now, Guid licenseId) =>
        ApplyBatch([verdict], now, licenseId)[0];

    public IReadOnlyList<LabelPushApplyResult> ApplyBatch(
        IReadOnlyList<LabelPushVerdict> verdicts, long now, Guid licenseId)
    {
        if (verdicts.Count == 0) return [];
        using var scope = SyncApplyScope.Begin(_factory);
        var modeOn = scope.Connection.ExecuteScalar<int>("SELECT Mode FROM SalesSyncState WHERE Id = 1",
            transaction: scope.Transaction) == 1;
        var results = new List<LabelPushApplyResult>(verdicts.Count);
        var stockChanged = false;
        foreach (var verdict in verdicts)
            results.Add(Apply(scope, verdict, now, licenseId, modeOn, ref stockChanged));
        scope.Commit();
        if (stockChanged) _stock?.RaiseBalancesChanged();
        return results;
    }

    private LabelPushApplyResult Apply(SyncApplyScope scope, LabelPushVerdict verdict, long now,
        Guid licenseId, bool modeOn, ref bool stockChanged)
    {
        var conn = scope.Connection;
        var tx = scope.Transaction;
        if (verdict.Attempt is { } attempt)
        {
            var consumed = conn.Execute("""
                DELETE FROM Settings WHERE Key = 'push-attempt:' || @id
                  AND json_extract(Value, '$.OperationId') = @operation
                """, new { id = verdict.LabelId, operation = attempt.OperationId.ToString("D") }, tx);
            if (consumed == 0) return LabelPushApplyResult.Of(LabelPushApplyStatus.AlreadyAcknowledged);
        }

        var row = conn.QuerySingleOrDefault<Row>(
            @"SELECT CustomerId, Price, PriceCorrectedAt, PaidPrice, CancelledAt, CancelReason, IsTentativeBackup,
                     ShipmentId, PrintedAt, PrintBatchId, PrintSeq, SyncedAt, Revision, ServerVersion,
                     ProductId, IsShippingFee, StockSyncedAt, StockWaitLicenseId, StockInReplica
              FROM Label WHERE Id = @id",
            new { id = verdict.LabelId }, tx);
        if (row is null) return LabelPushApplyResult.Of(LabelPushApplyStatus.Missing);
        if (verdict.Attempt is null && row.Revision != verdict.Revision)
            return LabelPushApplyResult.Of(LabelPushApplyStatus.Stale);
        if (row.SyncedAt is not null) return LabelPushApplyResult.Of(LabelPushApplyStatus.AlreadyAcknowledged);

        var kind = verdict.Kind == LabelPushVerdictKind.Rejected
            ? SalesConflictLog.PushRejected
            : SalesConflictLog.PushIgnored;
        var before = Units.Of(row);
        var sent = verdict.Attempt is { } pushed ? Units.Of(pushed) : before;
        var applied = verdict.Kind == LabelPushVerdictKind.Applied;
        if (!applied && verdict.Current is null)
        {
            var terminal = row.Confirm(now, licenseId, row.CancelledAt, row.IsTentativeBackup != 0,
                rejectedInsert: verdict.Kind == LabelPushVerdictKind.Rejected
                    && row.ServerVersion is null && row.StockSyncedAt is null);
            stockChanged |= WriteStock(conn, tx, verdict.LabelId, () =>
                WriteLabel(conn, tx, verdict.LabelId, row.Revision, before, [], now, terminal, serverVersion: null));
            SalesConflictLog.Insert(conn, tx, now, verdict.LabelId, kind,
                SalesConflictLog.PushReason(verdict.Reason, verdict.IgnoredUnits));
            return LabelPushApplyResult.Of(LabelPushApplyStatus.Terminal) with { HasConflict = true };
        }

        // K4: mod On'da kargo bağını sunucu belirler. Sürümsüz v1 yanıtı bağ taşımaz.
        var server = applied
            ? modeOn && verdict.AppliedVersion is not null ? sent with { ShipmentId = verdict.ServerShipmentId } : sent
            : Units.Of(verdict.Current!);
        var version = applied ? verdict.AppliedVersion : verdict.Current!.Version;
        var different = sent.ChangedUnits(server);
        var write = verdict.Attempt is null && verdict.Kind == LabelPushVerdictKind.Ignored
            ? verdict.IgnoredUnits : different;
        var after = before.Take(server, write);
        var changed = before.ChangedUnits(after);
        var remaining = after.ChangedUnits(server);
        var pending = verdict.Attempt is not null && remaining.Count > 0;
        var printDiscard = write.Contains(SalesPushUnits.Print)
                           && verdict.IgnoredUnits.Contains(SalesPushUnits.Print, StringComparer.Ordinal)
                           && before.PrintedAt is not null && server.PrintedAt is null;

        // Sevkten sonraki iptal tek başına kaldığında sıra dosyadadır. Henüz
        // gitmemiş bir fiyat veya geri alma varsa önce etkin hâli gönder.
        var pendingCancel = pending && remaining.Contains(SalesPushUnits.Cancel);
        var pendingActive = pendingCancel && (server.CancelledAt is not null || remaining.Count > 1);
        // Fiyat, baskı veya bağın beklemesi, sunucuyla uzlaşan stok kararını geciktirmez.
        var pendingStock = pendingCancel || (pending && remaining.Contains(SalesPushUnits.Backup));
        var stock = row.Confirm(now, licenseId, after.CancelledAt, after.IsTentativeBackup);
        void Save() => WriteLabel(conn, tx, verdict.LabelId, row.Revision, after, changed,
            now, stock, version, pending, pendingActive, pendingStock, verdict.Current?.CancelSubsecondTicks,
            serverCancelledAt: server.CancelledAt);
        // Eski bir ret tekrar okunurken güncel değerler denemeyle yeniden
        // eşleşebilir. Bu durumda karar kaybı ve operatöre uyarı yoktur.
        var conflict = !applied && (verdict.Attempt is null || different.Count > 0);
        if (conflict) stockChanged |= WriteStock(conn, tx, verdict.LabelId, Save);
        else Save();

        var shipments = ShipmentAdjustResult.None;
        if (conflict)
        {
            var deltas = ShipmentDeltas(before, after);
            if (deltas.Count > 0) shipments = ShipmentAmountAdjuster.Apply(deltas, scope);
            CustomerAggregateSql.Recompute(conn, tx, [row.CustomerId]);
            SalesConflictLog.Insert(conn, tx, now, verdict.LabelId, kind,
                ConflictReason(verdict, different));
        }
        return new LabelPushApplyResult(LabelPushApplyStatus.Applied, changed, printDiscard, shipments)
            { HasConflict = conflict };
    }

    private static string ConflictReason(LabelPushVerdict verdict, IReadOnlyList<string> different)
    {
        if (verdict.Attempt is not { } attempt || verdict.Current is not { } current)
            return SalesConflictLog.PushReason(verdict.Reason, verdict.IgnoredUnits);

        // K2 birimi damgalar ama tabanı satır düzeyinde denetler. Başka bir
        // birimdeki yeni komut da tabanı eskitebilir. Değer veya metin kaydetme.
        var stamps = new List<string>();
        void Add(string unit, DateTimeOffset? at)
        {
            if (at.HasValue) stamps.Add($"{unit}@{at.Value.UtcTicks}");
        }
        Add(SalesPushUnits.Price, current.PriceSetAt);
        Add(SalesPushUnits.Cancel, current.CancelSetAt);
        Add(SalesPushUnits.Backup, current.BackupSetAt);
        Add(SalesPushUnits.Shipment, current.ShipmentSetAt);
        if (verdict.Reason == "session-released") Add("session", current.SessionReleasedAt);
        if (different.Contains(SalesPushUnits.Print)) Add(SalesPushUnits.Print, current.PrintStamp);

        var reason = verdict.Reason;
        if (stamps.Count != 0)
            reason += $"; base={attempt.ServerVersion}; current={current.Version}; stamps={string.Join(",", stamps)}";
        return SalesConflictLog.PushReason(reason, different);
    }

    // Kart yalnız bekleyen düşümler değiştiyse yenilenir; okuma yazımla aynı işlemde.
    private bool WriteStock(IDbConnection conn, IDbTransaction tx, string labelId, Action write)
    {
        if (_stock is null)
        {
            write();
            return false;
        }
        return LabelRepository.ChangesPendingStock(conn, tx, [labelId], write);
    }

    /// <summary>Değişen birimlerin alanları ve onay. Değişmeyen birim yazılmaz (REAL kolonun değeri decimal'den
    /// geri dönüşte oynamasın). F05 koşulu yazımda da (okumayla aynı işlemde zaten tutar).</summary>
    private static void WriteLabel(
        IDbConnection conn, IDbTransaction tx, string id, long revision, Units u, IReadOnlyCollection<string> changed,
        long now, StockConfirmation stock, int? serverVersion, bool pending = false, bool pendingActive = false,
        bool pendingStock = false, long? cancelSubsecondTicks = null, long? serverCancelledAt = null)
    {
        var written = conn.Execute(
            @"UPDATE Label SET
                     Price            = CASE WHEN @wPrice = 1 THEN @Price ELSE Price END,
                     PriceCorrectedAt = CASE WHEN @wPrice = 1 THEN @PriceCorrectedAt ELSE PriceCorrectedAt END,
                     PaidPrice        = CASE WHEN @wPrice = 1 THEN @PaidPrice ELSE PaidPrice END,
                     CancelledAt      = CASE WHEN @wCancel = 1 THEN @CancelledAt ELSE CancelledAt END,
                     CancelReason     = CASE WHEN @wCancel = 1 THEN @CancelReason ELSE CancelReason END,
                     IsTentativeBackup = CASE WHEN @wBackup = 1 THEN @IsTentativeBackup ELSE IsTentativeBackup END,
                     ShipmentId       = CASE WHEN @wShipment = 1 THEN @ShipmentId ELSE ShipmentId END,
                     PrintedAt        = CASE WHEN @wPrint = 1 THEN @PrintedAt ELSE PrintedAt END,
                     PrintBatchId     = CASE WHEN @wPrint = 1 THEN @PrintBatchId ELSE PrintBatchId END,
                     PrintSeq         = CASE WHEN @wPrint = 1 THEN @PrintSeq ELSE PrintSeq END,
                     SyncedAt = CASE WHEN @pending THEN NULL ELSE @now END,
                     ServerCancelledAt = @serverCancelledAt,
                     PendingActive = CASE WHEN @pending THEN @pendingActive END,
                     CancelSubsecondTicks = CASE WHEN @CancelledAt IS NULL THEN NULL
                         WHEN @wCancel THEN @cancelSubsecondTicks ELSE CancelSubsecondTicks END,
                     CancelShipmentId = CASE WHEN NOT @pending THEN NULL WHEN @wCancel THEN @ShipmentId ELSE CancelShipmentId END,
                     CancelledAfterShipment = CASE WHEN NOT @pending OR @wCancel THEN NULL ELSE CancelledAfterShipment END,
                     StockSyncedAt = CASE WHEN @pendingStock THEN StockSyncedAt ELSE @StockSyncedAt END,
                     StockWaitLicenseId = CASE WHEN @pendingStock THEN StockWaitLicenseId ELSE @StockWaitLicenseId END,
                     StockInReplica = CASE WHEN @pendingStock THEN StockInReplica ELSE @StockInReplica END,
                     ServerVersion = COALESCE(@serverVersion, ServerVersion)
              WHERE Id = @id AND Revision = @revision",
            new
            {
                id, revision, now, serverVersion, pending, pendingActive, pendingStock, cancelSubsecondTicks, serverCancelledAt,
                stock.StockSyncedAt, stock.StockWaitLicenseId, stock.StockInReplica,
                wPrice = changed.Contains(SalesPushUnits.Price) ? 1 : 0,
                wCancel = changed.Contains(SalesPushUnits.Cancel) ? 1 : 0,
                wBackup = changed.Contains(SalesPushUnits.Backup) ? 1 : 0,
                wShipment = changed.Contains(SalesPushUnits.Shipment) ? 1 : 0,
                wPrint = changed.Contains(SalesPushUnits.Print) ? 1 : 0,
                Price = (double)u.Price,
                u.PriceCorrectedAt,
                PaidPrice = (double?)u.PaidPrice,
                u.CancelledAt,
                u.CancelReason,
                IsTentativeBackup = u.IsTentativeBackup ? 1 : 0,
                u.ShipmentId,
                u.PrintedAt,
                u.PrintBatchId,
                u.PrintSeq,
            }, tx);
        if (written != 1)
            throw new InvalidOperationException("Etiket aynı işlemde okunduğu hâlde bulunamadı; yanıt uygulanmadı.");
    }

    /// <summary>Etiketin dosyadaki payının farkı: önceki dosyadan önceki pay düşülür, sonraki dosyaya sonraki pay
    /// eklenir (aynı dosyaysa net fark). Sıfır farklar atılır.</summary>
    private static Dictionary<string, decimal> ShipmentDeltas(Units before, Units after)
    {
        var deltas = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (before.ShipmentShare() is { } b) deltas[b.Id] = deltas.GetValueOrDefault(b.Id) - b.Amount;
        if (after.ShipmentShare() is { } a) deltas[a.Id] = deltas.GetValueOrDefault(a.Id) + a.Amount;
        foreach (var id in deltas.Where(kv => kv.Value == 0m).Select(kv => kv.Key).ToList()) deltas.Remove(id);
        return deltas;
    }

    /// <summary>Etiketin birim alanları (yerel biçim).</summary>
    private sealed record Units(
        decimal Price, long? PriceCorrectedAt, decimal? PaidPrice,
        long? CancelledAt, string? CancelReason,
        bool IsTentativeBackup,
        string? ShipmentId,
        long? PrintedAt, string? PrintBatchId, long? PrintSeq)
    {
        public static Units Of(Row r) => new(
            r.Price, r.PriceCorrectedAt, r.PaidPrice, r.CancelledAt, r.CancelReason, r.IsTentativeBackup != 0,
            r.ShipmentId, r.PrintedAt, r.PrintBatchId, r.PrintSeq);

        public static Units Of(LabelPushRow r) => new(
            r.Price, r.PriceCorrectedAt, r.PaidPrice, r.CancelledAt, r.CancelReason, r.IsTentativeBackup,
            r.ShipmentId, r.PrintedAt, r.PrintBatchId, r.PrintSeq);

        public static Units Of(LabelServerState s) => new(
            s.Price, s.PriceCorrectedAt, s.PaidPrice, s.CancelledAt, s.CancelReason, s.IsTentativeBackup,
            s.ShipmentId, s.PrintedAt, s.PrintBatchId, s.PrintSeq);

        public Units Take(Units s, IReadOnlyList<string> units)
        {
            var u = this;
            if (units.Contains(SalesPushUnits.Price))
                u = u with { Price = s.Price, PriceCorrectedAt = s.PriceCorrectedAt, PaidPrice = s.PaidPrice };
            if (units.Contains(SalesPushUnits.Cancel))
                u = u with { CancelledAt = s.CancelledAt, CancelReason = s.CancelReason };
            if (units.Contains(SalesPushUnits.Backup))
                u = u with { IsTentativeBackup = s.IsTentativeBackup };
            if (units.Contains(SalesPushUnits.Shipment) && !SameShipment(ShipmentId, s.ShipmentId))
                u = u with { ShipmentId = s.ShipmentId };
            if (units.Contains(SalesPushUnits.Print))
                u = u with { PrintedAt = s.PrintedAt, PrintBatchId = s.PrintBatchId, PrintSeq = s.PrintSeq };
            return u;
        }

        public IReadOnlyList<string> ChangedUnits(Units after)
        {
            var changed = new List<string>();
            if (Price != after.Price || PriceCorrectedAt != after.PriceCorrectedAt || PaidPrice != after.PaidPrice)
                changed.Add(SalesPushUnits.Price);
            if (CancelledAt != after.CancelledAt || !string.Equals(CancelReason, after.CancelReason, StringComparison.Ordinal))
                changed.Add(SalesPushUnits.Cancel);
            if (IsTentativeBackup != after.IsTentativeBackup)
                changed.Add(SalesPushUnits.Backup);
            if (!SameShipment(ShipmentId, after.ShipmentId))
                changed.Add(SalesPushUnits.Shipment);
            if (PrintedAt != after.PrintedAt || !string.Equals(PrintBatchId, after.PrintBatchId, StringComparison.Ordinal)
                || PrintSeq != after.PrintSeq)
                changed.Add(SalesPushUnits.Print);
            return changed;
        }

        /// <summary>Dosyadaki pay (DM7): bağlı ∧ iptal edilmemiş ∧ geçici yedek değil → fiyat.</summary>
        public (string Id, decimal Amount)? ShipmentShare() =>
            ShipmentId is { } id && CancelledAt is null && !IsTentativeBackup ? (id, Price) : null;

        private static bool SameShipment(string? a, string? b) =>
            a is null || b is null
                ? a is null && b is null
                : string.Equals(a, b, StringComparison.Ordinal)
                  || (Guid.TryParse(a, out var ga) && Guid.TryParse(b, out var gb) && ga == gb);
    }

    private sealed class Row : LabelStockRow
    {
        public string CustomerId { get; set; } = "";
        public decimal Price { get; set; }
        public long? PriceCorrectedAt { get; set; }
        public decimal? PaidPrice { get; set; }
        public string? CancelReason { get; set; }
        public string? ShipmentId { get; set; }
        public long? PrintedAt { get; set; }
        public string? PrintBatchId { get; set; }
        public long? PrintSeq { get; set; }
        public long? ServerVersion { get; set; }
        public long Revision { get; set; }
    }
}
