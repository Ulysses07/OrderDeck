namespace OrderDeck.LicenseServer.Services.Audit;

public interface IAuditService
{
    /// <summary>Logs an event using HttpContext.User for admin identity. Used in handlers after auth.</summary>
    Task LogAsync(string eventType, string targetType, string? targetId, object? details = null, CancellationToken ct = default);

    /// <summary>Login flow — User claims not yet set; pass admin info explicitly.</summary>
    Task LogLoginAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default);

    /// <summary>Logout flow — log before SignOutAsync clears claims.</summary>
    Task LogLogoutAsync(Guid adminId, string username, string? ipAddress, CancellationToken ct = default);

    /// <summary>
    /// Log an event attributable to a customer (no admin context). Used for
    /// self-service flows like refresh-token rotation where the request is
    /// authenticated by the refresh token itself, not by admin claims.
    /// <para><b>Sözleşme:</b> çağıranın işleminde kaydeder, istisnayı yutmaz. Satır istek kapsamındaki bağlama eklenir ve o
    /// bağlamın <c>SaveChangesAsync</c>'i çağrılır: kayıt bağlamın o ana dek izlediği her değişikliği de yazar, çağıranın açık
    /// işlemine girer; kayıt düşerse istisna çağırana çıkar. Yazım düzeltmesi (<c>UsernameFixService</c>) ikinci kaydını, takma
    /// adın Kaldır'ı (<c>UsernameFixService.RemoveAliasAsync</c>) tek kaydını buna bırakır; ikisi de çağrıdan sonra izleyicide
    /// değişiklik kalmadığını denetler: bu yöntem "en iyi çaba"ya (yakala ve günlüğe yaz) çevrilirse düzeltme de Kaldır da 500
    /// ile geri alınır.</para>
    /// </summary>
    Task LogCustomerEventAsync(
        Guid customerId, string customerEmail,
        string eventType, string targetType, string? targetId,
        object? details, string? ipAddress, CancellationToken ct = default);
}
