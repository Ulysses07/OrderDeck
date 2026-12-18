using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sales;

namespace OrderDeck.LicenseServer.Services.Sync.Commands;

/// <summary>
/// Günün yayın dışı oturumu (plan 2026-12-18 D03, tasarım §6). Her lisans ve her İstanbul günü için en çok bir oturum
/// vardır; onu sunucu, ilk yayın dışı satış komutunun işleminde açar. Gün komutun sunucu anından
/// (<see cref="SalesCommandScope.Now"/>) gelir, istemciden hiç gelmez: gün dönümünden sonra uygulanan komut yeni günün
/// oturumuna yazar, kapanmış güne hiç yazmaz.
///
/// <para><b>Canlı değil, devredilmiş doğar.</b> Sahibi yoktur (<c>OwnerReplicaId</c>, <c>OwnerMachineName</c> boş) ve
/// <c>ReleasedAt</c> açılış anıdır. Bu yüzden devir, <c>force-end</c> ve sahibin <c>sessions/sync</c> kuralları ona hiç
/// uygulanmaz: <c>sales/state</c>'in canlı listesi <c>ReleasedAt IS NULL</c> ister, <c>force-end</c> devredilmiş oturuma
/// etkisiz başarı döner, <c>sessions/sync</c> devredilmiş oturumun başlık alanlarını yok sayar. Pencere İstanbul gününün
/// 00:00'ından ertesi 00:00'ına (UTC olarak): <c>EndedAt</c> dolu olduğu için onarım işi ve aktif yayın sayacı ona
/// dokunmaz, kapanış zamana bağlıdır.</para>
///
/// <para><b>Kilit.</b> Arama ve ekleme gün kilidi (<see cref="SalesCommandLock.OffBroadcastResource"/>) altında, komutun
/// işleminde: aynı günü isteyen iki komuttan ikincisi satırı birincinin commit'inden sonra okur ve aynı oturumu alır.
/// Kilit beklemesi zaman aşımına uğrarsa 409 <c>stale</c>. Süzgeçli tekil indeks (<c>LicenseId</c>,
/// <c>OffBroadcastDay</c>) son savunmadır.</para>
/// </summary>
public static class OffBroadcastSessions
{
    /// <summary>
    /// Kapsamın lisansında, kapsamın anının İstanbul günündeki yayın dışı oturumu bulur; yoksa açar ve kapsama ekler
    /// (<see cref="SalesCommandScope.AddSession"/>). Kaydetmez: servis komutun yazımlarıyla birlikte kaydeder.
    /// </summary>
    /// <exception cref="SalesCommandRejection">Gün kilidi zaman aşımı: 409 <c>stale</c>.</exception>
    public static async Task<StreamSession> GetOrCreateAsync(SalesCommandScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var now = scope.Now;
        var day = OffBroadcastCalendar.DayOf(now);
        await scope.AcquireLockAsync(SalesCommandLock.OffBroadcastResource(scope.LicenseId, day), ct);

        if (await scope.FindOffBroadcastSessionAsync(day, ct) is { } existing) return existing;

        var (start, end) = OffBroadcastCalendar.Window(day);
        var session = new StreamSession
        {
            Id = Guid.NewGuid(),
            LicenseId = scope.LicenseId,
            Title = OffBroadcastCalendar.Title(day),
            StartedAt = start,
            EndedAt = end,
            Platforms = "",
            UpdatedAt = now,
            OwnerReplicaId = null,
            OwnerMachineName = null,
            ReleasedAt = now,
            OffBroadcastDay = day,
        };
        scope.AddSession(session);
        return session;
    }
}
