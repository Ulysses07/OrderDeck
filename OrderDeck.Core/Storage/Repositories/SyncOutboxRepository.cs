using Dapper;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;

namespace OrderDeck.Core.Storage.Repositories;

/// <summary>Durum satırının kalıcı uyarıları (D2): beş turda uygulanamayıp atlanan müşteri
/// akışı öğeleri (U10), uzlaştırma bekleyen anahtarlı açık miras ödeme işleri (U8), beş turda
/// uygulanamayıp atlanan satış akışı öğeleri (spec 2026-10-13 §5.7, U10) ve devredilemeyen kendi
/// yayınları (§5.7, §12 risk 4; satış akışı turunun ölçüsü, veritabanında değil).</summary>
public readonly record struct SyncAttention(int SkippedFeedItems, int OpenLegacyPaymentJobs, int SkippedSalesFeedItems = 0,
    int StuckHandovers = 0)
{
    public bool Any => SkippedFeedItems + OpenLegacyPaymentJobs + SkippedSalesFeedItems + StuckHandovers > 0;
}

/// <summary>
/// Henüz sunucuya gitmemiş kayıtların toplamı — kapanış uyarısı ve durum
/// satırı için. Her tablo kendi servisinin outbox ölçütüyle sayılır
/// (SyncedAt IS NULL; müşteri için SyncSeq > biçim-2 gönderim imleci; bekleyen ödeme kaydı
/// gönderilince silinir, kuyruktaki her satır sayılır: iki türü de iki kipte gider). Yeni bir
/// gönderilen tablo eklenince BURAYA da eklenmeli — ve gönderim servisi durum izleyicisine
/// kaydolup başarılı turlarını yazmalı (<c>SyncStatusTracker.RegisterPush</c>/<c>MarkPushOk</c>,
/// D2 incelemesi I-3), yoksa düşen gönderimi durum satırı göremez.
///
/// <para>Müşteri sayımı bir fark değil <c>COUNT(*)</c>'tır — SyncSeq ardışık değildir (C1).
/// Silinmiş (<c>PurgedAt</c> dolu) satır hiç gönderilmez (C6) ama gönderim turu onu geçene dek
/// imlecin üstünde kalır; sayılmaz.</para>
/// </summary>
public sealed class SyncOutboxRepository
{
    private readonly IDbConnectionFactory _factory;
    public SyncOutboxRepository(IDbConnectionFactory factory) => _factory = factory;

    public int CountPending(long customerPushCursor)
    {
        using var conn = _factory.Open();
        return conn.ExecuteScalar<int>(@"
            SELECT (SELECT COUNT(*) FROM StreamSession WHERE SyncedAt IS NULL)
                 + (SELECT COUNT(*) FROM Label         WHERE SyncedAt IS NULL)
                 + (SELECT COUNT(*) FROM Payment       WHERE SyncedAt IS NULL)
                 + (SELECT COUNT(*) FROM Shipment      WHERE SyncedAt IS NULL)
                 + (SELECT COUNT(*) FROM Customer      WHERE SyncSeq > @c AND PurgedAt IS NULL)
                 + (SELECT COUNT(*) FROM PendingPaymentRecord)",
            new { c = customerPushCursor });
    }

    /// <summary>
    /// İade açılışı (G38). Satış açılışında boşaltılan tüm kuyrukları canlı yayın dahil,
    /// çevrimdışı komutları, geri yükleme bildirimini ve iki geri doldurmayı tek SQLite görüntüsünde denetler.
    /// Sıradaki gönderim partisi boş olsa da sevk ya da iptal onayı bekleyen satır sayılır.
    /// </summary>
    public bool IsSalesSyncQueueEmpty(string licenseKey, string customerCursorName)
    {
        using var conn = _factory.Open();
        var row = conn.QuerySingle<(long Pending, string? Replica, string? Sales, string? Payments)>(
            """
            SELECT EXISTS (SELECT 1 FROM StreamSession WHERE SyncedAt IS NULL)
                OR EXISTS (SELECT 1 FROM Label WHERE SyncedAt IS NULL)
                OR EXISTS (SELECT 1 FROM Shipment WHERE SyncedAt IS NULL)
                OR EXISTS (SELECT 1 FROM PendingSalesCommand)
                OR EXISTS (SELECT 1 FROM Payment WHERE SyncedAt IS NULL)
                OR EXISTS (SELECT 1 FROM PendingPaymentRecord)
                OR EXISTS (SELECT 1 FROM Customer WHERE PurgedAt IS NULL AND SyncSeq > COALESCE(
                    (SELECT Seq FROM SyncCursor WHERE Name = @customerCursorName AND LicenseKey = @licenseKey), 0)),
                (SELECT ReplicaId FROM _meta WHERE Id = 1 AND PreviousReplicaId IS NULL),
                (SELECT LastId FROM SyncCursor WHERE Name = @sales AND LicenseKey = @licenseKey AND Seq = @salesDone),
                (SELECT LastId FROM SyncCursor WHERE Name = @payments AND LicenseKey = @licenseKey AND Seq = @paymentsDone)
            """,
            new
            {
                licenseKey, customerCursorName,
                sales = SalesBackfillCursor.Name, salesDone = SalesBackfillCursor.Completed.Encode(),
                payments = PaymentHistoryCursor.Name, paymentsDone = PaymentHistoryCursor.Completed.Encode(),
            });
        return row.Pending == 0 && Guid.TryParse(row.Replica, out var replica) && replica != Guid.Empty
            && Guid.TryParse(row.Sales, out var sales) && sales == replica
            && Guid.TryParse(row.Payments, out var payments) && payments == replica;
    }

    /// <summary>Operatörün bilmesi gereken kalıcı durumlar (bkz. <see cref="SyncAttention"/>).
    /// Anahtarlı açık miras iş ölçütü <see cref="CustomerSyncRepository.CountOpenKeyedLegacyJobs"/>
    /// ile aynı (ortak koşul); atlanan satış akışı öğesi <see cref="SalesFeedFailureRepository.CountSkipped"/>
    /// ile aynı.</summary>
    public SyncAttention CountAttention()
    {
        using var conn = _factory.Open();
        var (skipped, legacy, salesSkipped) = conn.QuerySingle<(long, long, long)>(@"
            SELECT (SELECT COUNT(*) FROM CustomerFeedFailure WHERE SkippedAt IS NOT NULL),
                   (SELECT COUNT(*) FROM PaymentJob WHERE " + CustomerSyncRepository.OpenKeyedLegacyJobCondition + @"),
                   (SELECT COUNT(*) FROM SalesFeedFailure WHERE SkippedAt IS NOT NULL)");
        return new SyncAttention((int)skipped, (int)legacy, (int)salesSkipped);
    }
}
