using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// İade göçü (G10, <c>OrderReturns</c>) öncesi şemanın <c>Orders</c> ve <c>Activations</c> satırları. Güncel EF modeli
/// bu tablolara G10'un sütunlarını da taşır; o sütunların olmadığı eski şemaya güncel modelle yazmak ya da tam varlık
/// okumak kırılır. Burada yalnız G10 öncesinde var olan sütunlar yazılır ve okunur: eski imajın yazdığı ve okuduğu
/// satırla aynı. Sonradan gelen boş bırakılabilir sütunlar NULL kalır.
/// </summary>
internal static class PreOrderReturnsRows
{
    /// <summary>
    /// Siparişin G10 öncesi sütunları. EF bu projeksiyonu yalnız bu sütunların SELECT'ine çevirir; dönen nesnede G10
    /// alanları boştur.
    /// </summary>
    public static readonly Expression<Func<Order, Order>> OrderColumns = o => new Order
    {
        Id = o.Id, LicenseId = o.LicenseId, SessionId = o.SessionId, CustomerId = o.CustomerId, Platform = o.Platform,
        Username = o.Username, DisplayName = o.DisplayName, MessageText = o.MessageText, Code = o.Code, Price = o.Price,
        AddedAt = o.AddedAt, PrintedAt = o.PrintedAt, CancelledAt = o.CancelledAt, CancelReason = o.CancelReason,
        IsShippingFee = o.IsShippingFee, IsBackupPromoted = o.IsBackupPromoted, IsTentativeBackup = o.IsTentativeBackup,
        ProductId = o.ProductId, ProductVariantId = o.ProductVariantId, UpdatedAt = o.UpdatedAt,
        SyncVersion = o.SyncVersion, ParentOrderId = o.ParentOrderId, ShipmentId = o.ShipmentId,
        OriginReplicaId = o.OriginReplicaId, PrintBatchId = o.PrintBatchId, PrintSeq = o.PrintSeq,
        PriceCorrectedAt = o.PriceCorrectedAt, PaidPrice = o.PaidPrice, SessionReleasedAt = o.SessionReleasedAt,
        PriceSetAt = o.PriceSetAt, CancelSetAt = o.CancelSetAt, BackupSetAt = o.BackupSetAt,
        ShipmentSetAt = o.ShipmentSetAt, TextScrubbedAt = o.TextScrubbedAt, ChangeSeq = o.ChangeSeq,
    };

    /// <summary>Siparişi G10 öncesi sütunlarla ekler; <c>ChangeSeq</c> motorundur.</summary>
    public static Task<int> InsertOrderAsync(LicenseDbContext db, Order o) => db.Database.ExecuteSqlAsync($"""
        INSERT INTO [Orders] ([Id], [LicenseId], [SessionId], [CustomerId], [Platform], [Username], [DisplayName],
                              [MessageText], [Code], [Price], [AddedAt], [PrintedAt], [CancelledAt], [CancelReason],
                              [IsShippingFee], [IsBackupPromoted], [IsTentativeBackup], [ProductId], [ProductVariantId],
                              [UpdatedAt], [SyncVersion], [ParentOrderId], [ShipmentId], [OriginReplicaId],
                              [PrintBatchId], [PrintSeq], [PriceCorrectedAt], [PaidPrice], [SessionReleasedAt],
                              [PriceSetAt], [CancelSetAt], [BackupSetAt], [ShipmentSetAt], [TextScrubbedAt])
        VALUES ({o.Id}, {o.LicenseId}, {o.SessionId}, {o.CustomerId}, {o.Platform}, {o.Username}, {o.DisplayName},
                {o.MessageText}, {o.Code}, {o.Price}, {o.AddedAt}, {o.PrintedAt}, {o.CancelledAt}, {o.CancelReason},
                {o.IsShippingFee}, {o.IsBackupPromoted}, {o.IsTentativeBackup}, {o.ProductId}, {o.ProductVariantId},
                {o.UpdatedAt}, {o.SyncVersion}, {o.ParentOrderId}, {o.ShipmentId}, {o.OriginReplicaId},
                {o.PrintBatchId}, {o.PrintSeq}, {o.PriceCorrectedAt}, {o.PaidPrice}, {o.SessionReleasedAt},
                {o.PriceSetAt}, {o.CancelSetAt}, {o.BackupSetAt}, {o.ShipmentSetAt}, {o.TextScrubbedAt})
        """);

    /// <summary>Cihazı G10 öncesi sütunlarla ekler; <c>RowVersion</c> motorundur.</summary>
    public static Task<int> InsertActivationAsync(LicenseDbContext db, Guid id, Guid licenseId, string fingerprint,
        string? machineName, DateTimeOffset activatedAt, DateTimeOffset lastSeenAt, string? appVersion) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO [Activations] ([Id], [LicenseId], [HardwareFingerprint], [MachineName], [ActivatedAt],
                                       [LastSeenAt], [AppVersion])
            VALUES ({id}, {licenseId}, {fingerprint}, {machineName}, {activatedAt}, {lastSeenAt}, {appVersion})
            """);
}
