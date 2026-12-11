using System.Globalization;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Observability;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Besleme bekçisi (banka havalesi spec'i 2026-10-10 §14 "Gözlem", §2.7; S3c planı Karar 7-8): saatte bir, yalnız sorular açık
/// lisanslarda (<see cref="BankQuestionGate.EnabledLicenses"/>) banka beslemesinin sağlığına bakar ve sorunları yöneticiye
/// (<c>Admin:AlertEmail</c>) yazar. Lisans başına sayaç okuyucusunun kendi sayımıyla (<see cref="BankTransferReader.CountAsync"/>;
/// <c>enabled</c> dönmeyen lisans atlanır) üç neden, sabit sırayla:
/// <list type="bullet">
/// <item><c>stale</c>: son banka verisi (<c>lastBankDataAt</c>) yok ya da <see cref="BankOptions.StaleFeedAfter"/>'dan eski (sayacın
/// <c>feedStale</c>'inin bayatlık kolunun aynı eşiği). Eşik 0 ya da eksiyse her açık lisans günde bir <c>stale</c> alır.</item>
/// <item><c>stuck</c>: takılı hareket var (<c>stuckCount</c> &gt; 0).</item>
/// <item><c>connection</c>: <see cref="ObifinConnection.LastError"/> dolu VE bağlantı <see cref="ObifinConnectionStatus.Failed"/> ya
/// da <see cref="ObifinConnectionStatus.Unverified"/> (tasarımdan sapma, Karar 7: <c>Verified</c>'daki geçici hata sonraki başarılı
/// çekimde temizlenir; kalıcıysa bayatlık kolu yakalar).</item>
/// </list>
/// <para><b>Günde bir (Karar 8).</b> "Aynı durum" = lisans × neden. Son gönderimi <see cref="BankFeedAlert"/> tablosunda tutulur
/// (kalıcı: deploy ve yeniden başlatma sıfırlamaz); son gönderimden <see cref="RepeatAfter"/> eksi <see cref="RepeatSlack"/>
/// (23,5 saat) geçmeden aynı neden yeniden yazılmaz, yeni doğan neden hemen gider. Pay (kontrolcü kararı 15): işaret koşunun
/// başındaki an, Hangfire ertesi günün koşusunu birkaç saniye erken başlatabilir; pay olmasa uyarı bir saat kayar (25 saat) ve saat
/// sürekli ileri kayardı. Pay saatlik takvimin yarısı: 24. saatin koşusu gider, 23,5 saatten önce ikinci uyarı gitmez. Durum
/// düzelince satır kalır, "düzeldi" e-postası yok.</para>
/// <para><b>Teslimi şart</b> (<see cref="AdminJobAlerts.SendOrThrowAsync"/>; <c>DataDestructionDigestJob</c> deseni). Koşu başına tek
/// e-posta; işaretler gönderimden SONRA yazılır. Gönderim düşerse (SMTP hatası, <c>Admin:AlertEmail</c> boş) işaret yazılmaz, iş
/// Failed, sonraki saat yeniden dener: tek bir SMTP hatası uyarıyı 24 saat susturmaz. E-posta gidip işaret yazılamazsa sonraki koşu
/// bir kez daha gönderir: zararsız.</para>
/// <para><b>Kişisel veri yok.</b> Gövde yalnız neden kodu, lisans Id'si, sayılar, bağlantı durumu ve anlar (UTC, değişmez kültür);
/// <c>LastError</c> METNİ girmez (Obifin'in serbest metni; admin/obifin'de görünür).</para>
/// <para>Hangfire takvimi <c>Program.ScheduleBankJobs</c>'ta (anahtarlı dal); kendi kilidi var, yeniden denemez (kaçan koşu bir saat
/// sonra zaten koşar).</para>
/// </summary>
[DisableConcurrentExecution(LockResource, 300)]
[AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class BankFeedWatchdogJob(LicenseDbContext db, BankTransferReader reader, AdminJobAlerts alerts,
    IOptions<BankOptions> bank, ILogger<BankFeedWatchdogJob> log, TimeProvider? clock = null)
{
    public const string JobId = "bank-feed-watchdog";
    public const string LockResource = "bank-feed-watchdog";

    /// <summary>Saat başı +12 dk: :07 taramasından sonra; 5 dakikalık ızgara, :02-:05, :13 ve S3d'nin <c>1-59/5</c>'i dışında.</summary>
    public const string Cron = "12 * * * *";

    public const string Subject = "[OrderDeck] Banka beslemesi uyarısı";

    /// <summary>Aynı lisans ve neden için tekrar periyodu (günde bir); en kısa aralık bundan <see cref="RepeatSlack"/> kadar
    /// azdır.</summary>
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromHours(24);

    /// <summary>Tekrar eşiğinin payı: saatlik takvimin (<see cref="Cron"/>) yarısı. Ertesi günün birkaç saniye erken başlayan
    /// koşusu da uyarıyı gönderir; aynı durum için 23,5 saatten önce ikinci uyarı gitmez.</summary>
    private static readonly TimeSpan RepeatSlack = TimeSpan.FromMinutes(30);

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Vadesi gelen nedenleri tek e-postayla gönderir ve gönderimden sonra işaretler; e-postaya giren lisans satırı
    /// sayısını döner (e-posta gitmediyse 0).</summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        var options = bank.Value;
        var licenseIds = await BankQuestionGate.EnabledLicenses(db, options)
            .OrderBy(l => l.Id).Select(l => l.Id).ToListAsync(ct);
        if (licenseIds.Count == 0) return 0;

        var connections = (await db.ObifinConnections.AsNoTracking()
                .Where(c => licenseIds.Contains(c.LicenseId))
                .Select(c => new { c.LicenseId, c.Status, c.LastError })
                .ToListAsync(ct))
            .ToDictionary(c => c.LicenseId, c => (c.Status, c.LastError));
        // İzlenerek okunur: vadesi gelen nedenin satırı gönderimden sonra güncellenir.
        var marks = await db.BankFeedAlerts.Where(a => licenseIds.Contains(a.LicenseId)).ToListAsync(ct);
        var dueBefore = now - RepeatAfter + RepeatSlack;

        var lines = new List<string>();
        var sent = new List<(Guid LicenseId, BankFeedAlertReason Reason)>();
        foreach (var licenseId in licenseIds)
        {
            var count = await reader.CountAsync(licenseId, staff: false, now, ct);
            if (!count.Enabled) continue;
            var (status, lastError) = connections.TryGetValue(licenseId, out var c)
                ? ((ObifinConnectionStatus?)c.Status, c.LastError)
                : (null, null);

            var reasons = new List<BankFeedAlertReason>(3);
            if (count.LastBankDataAt is not { } last || last < now - options.StaleFeedAfter)
                reasons.Add(BankFeedAlertReason.Stale);
            if (count.StuckCount > 0) reasons.Add(BankFeedAlertReason.Stuck);
            if (!string.IsNullOrEmpty(lastError)
                && status is ObifinConnectionStatus.Failed or ObifinConnectionStatus.Unverified)
                reasons.Add(BankFeedAlertReason.Connection);

            var due = reasons
                .Where(r => marks.SingleOrDefault(m => m.LicenseId == licenseId && m.Reason == r) is not { } mark
                            || mark.LastSentAt <= dueBefore)
                .ToList();
            if (due.Count == 0) continue;

            var codes = string.Join(", ", due.Select(Code));
            var connection = status is { } s ? s.ToString().ToLowerInvariant() : "yok";
            log.LogWarning(
                "Bank feed watchdog alert (license={LicenseId}, reasons={Reasons}, stuck={Stuck}, connection={Connection})",
                licenseId, codes, count.StuckCount, connection);
            var lastData = count.LastBankDataAt is { } at
                ? $"son banka verisi {at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", Inv)} UTC"
                : "son banka verisi yok";
            lines.Add(string.Create(Inv,
                $"lisans {licenseId:D}: {codes} · {lastData} · takılı {count.StuckCount} · bağlantı {connection}"));
            sent.AddRange(due.Select(r => (licenseId, r)));
        }
        if (lines.Count == 0) return 0;

        // Satır sonu "\n" (S3d shipping-steps-alert deseni): gövde sunucunun işletim sisteminden bağımsız.
        var header = string.Create(Inv,
            $"Banka beslemesi bekçisi — {now.UtcDateTime.ToString("yyyy-MM-dd HH:mm", Inv)} UTC — eşik {options.StaleFeedAfterMinutes} dk; ayrıntı admin/obifin");
        var body = string.Join("\n", lines.Prepend(header));

        // Gönderim düşerse fırlar: işaret yazılmaz, iş Failed, sonraki koşu yeniden gönderir (sınıf özeti).
        await alerts.SendOrThrowAsync(Subject, body, CancellationToken.None);

        foreach (var (licenseId, reason) in sent)
        {
            var mark = marks.SingleOrDefault(m => m.LicenseId == licenseId && m.Reason == reason);
            if (mark is null)
                db.BankFeedAlerts.Add(new BankFeedAlert { LicenseId = licenseId, Reason = reason, LastSentAt = now });
            else
                mark.LastSentAt = now;
        }
        await db.SaveChangesAsync(CancellationToken.None);
        return lines.Count;
    }

    private static string Code(BankFeedAlertReason reason) => reason switch
    {
        BankFeedAlertReason.Stale => "stale",
        BankFeedAlertReason.Stuck => "stuck",
        BankFeedAlertReason.Connection => "connection",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };
}
