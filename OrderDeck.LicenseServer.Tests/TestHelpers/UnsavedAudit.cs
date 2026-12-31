using OrderDeck.LicenseServer.Services.Audit;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Kaydetmeyen denetim servisi: istisnayı yutan ya da kaydı sonraya bırakan bir sürümün eşi. Hiçbir şey yazmaz, izleyiciye de
/// eklemez. Yazım düzeltmesinin ikinci kaydı ve takma adın Kaldır'ının tek kaydı denetim satırının kaydıdır
/// (<see cref="IAuditService"/>); bu eş, onların korumasını sınayan testlerde aynı veritabanını kullanan kopya host'a konur.
/// </summary>
internal sealed class UnsavedAudit : IAuditService
{
    public Task LogAsync(
        string eventType, string targetType, string? targetId, object? details = null, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task LogLoginAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task LogLogoutAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task LogCustomerEventAsync(
        Guid customerId, string customerEmail, string eventType, string targetType, string? targetId, object? details,
        string? ipAddress, CancellationToken ct = default) =>
        Task.CompletedTask;
}
