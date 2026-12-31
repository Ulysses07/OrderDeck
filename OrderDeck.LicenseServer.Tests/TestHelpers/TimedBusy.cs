using FluentAssertions;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Kilit zaman aşımı testlerinin ölçümü (gerçek SQL Server testleri): istek testin tuttuğu kilitte bekler (SQL Server'dan
/// görülür, <see cref="AppLockWaiterProbe"/>) ve yanıt döner. Süre sınayıcının saatiyle ölçülmez: kilit süresini konteynerin saati
/// sayar, o saat kayabilir. İki uç da SQL Server'ın saatiyle okunur (<see cref="SqlServerClock"/>): istekten önceki okumadan
/// yanıta kadar en az bütçe (bütçe doldu); bekleyen görüldükten yanıta kadar 4,5 sn'den az (bütçe kısadır,
/// <see cref="SalesCommandLock.DefaultTimeout"/>'un 5 sn'si değil; kilit öncesi iş bu ölçüme girmez).
/// </summary>
public static class TimedBusy
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>Bütçenin alt sınırında sunucu saatinin okuma payı.</summary>
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMilliseconds(100);

    /// <summary>İsteği gönderir, kilitte beklediğini görür, yanıtı bekler ve süreyi iddia eder; yanıt döner (durumunu çağıran
    /// iddia eder).</summary>
    /// <param name="connectionString">Testin veritabanı.</param>
    /// <param name="send">İsteği başlatır.</param>
    /// <param name="budget">Yolun üretim bütçesi: bekleme en az bu kadar sürer.</param>
    /// <param name="waitsBecause">İsteğin kilitte beklediği iddiasının gerekçesi.</param>
    public static async Task<HttpResponseMessage> SendAsync(
        string connectionString, Func<Task<HttpResponseMessage>> send, TimeSpan budget, string waitsBecause)
    {
        budget.Should().BeLessThan(SalesCommandLock.DefaultTimeout - TimeSpan.FromMilliseconds(500),
            "TimedBusy yalnız kısa bütçeyi ölçer");
        var start = await SqlServerClock.NowAsync(connectionString);
        var request = send();
        var waited = await AppLockWaiterProbe.WaitsWhileRunningAsync(connectionString, request, WaitLimit);
        // Bekleyen görülmeden düşen istek: asıl istisna yüzeye çıkar, "kilitte bekler" iddiasında kaybolmaz.
        if (request.IsFaulted) await request;
        waited.Should().BeTrue(waitsBecause);
        var seen = await SqlServerClock.NowAsync(connectionString);
        var resp = await request.WaitAsync(WaitLimit);
        var end = await SqlServerClock.NowAsync(connectionString);
        (end - start).Should().BeGreaterThanOrEqualTo(budget - ClockSlack,
            "istek kilidi üretim bütçesi dolana dek bekledi (sunucunun saatiyle)");
        (end - seen).Should().BeLessThan(SalesCommandLock.DefaultTimeout - TimeSpan.FromMilliseconds(500),
            "bütçe kısadır: 5 sn'lik varsayılan değil");
        return resp;
    }
}
