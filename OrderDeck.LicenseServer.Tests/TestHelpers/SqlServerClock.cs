using Microsoft.Data.SqlClient;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// SQL Server'ın kendi saati (<c>SYSUTCDATETIME()</c>), gerçek SQL Server testleri için. Uygulama kilidinin bekleme süresini
/// (<c>sp_getapplock</c>) sunucu sayar; konteynerin saati sınayıcının saatinden kayabilir (Docker VM: 2 sn'lik bütçe sınayıcının
/// saatiyle 1,5 sn görüldü). Kilit süresine dayanan ölçüm iki ucu da bu saatle okur: kayma iki okumada aynıdır, farkta düşer.
/// </summary>
public static class SqlServerClock
{
    /// <summary>Sunucunun şimdiki UTC anı.</summary>
    public static async Task<DateTime> NowAsync(string connectionString)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT SYSUTCDATETIME()";
        return (DateTime)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Sunucunun saatiyle <paramref name="since"/>'dan beri <paramref name="span"/> geçene dek bekler (kısa aralıklarla okur):
    /// testin tuttuğu kilit, bekleyenin bütçesine göre sunucunun saatiyle tutulur.
    /// </summary>
    public static async Task WaitUntilElapsedAsync(string connectionString, DateTime since, TimeSpan span)
    {
        while (await NowAsync(connectionString) - since < span)
            await Task.Delay(TimeSpan.FromMilliseconds(100));
    }
}
