using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;

namespace OrderDeck.LicenseServer.Services.Push;

/// <summary>
/// Gerçek FCM gönderici (Push Faz 2, 2026-05-15). Firebase Admin SDK üzerinden
/// service account JSON ile auth eder, ilgili customer'ın tüm PushDevice
/// kayıtlarına paralel gönderim yapar.
///
/// FCM hata kodları:
///   - <see cref="MessagingErrorCode.Unregistered"/> → token artık geçersiz
///     (uygulamadan silinmiş ya da yeniden kurulum), o PushDevice DB'den
///     temizlenir.
///   - <see cref="MessagingErrorCode.InvalidArgument"/> + "registration token"
///     → token format bozuk; aynı şekilde temizlenir.
///   - Diğer hatalar (Internal, Unavailable, QuotaExceeded) → transient,
///     log + skip. Bir sonraki notify retry doğal olarak.
///
/// FirebaseApp init bir kez yapılır (singleton), DI üzerinden FirebaseMessaging
/// instance'ı paylaşılır. Program.cs sırasında FCM provider seçilirse init
/// çalıştırılır; service account JSON path'i bulunamazsa boot başarısız olur.
///
/// <para><b>Panel alıcıları (Y19).</b> Yayıncı bildiriminin cihazları her gönderimde
/// <see cref="PanelPushAudience.For"/> ile o anki veritabanından seçilir: etkin bağ, hesap, elemanın geçerli bağı,
/// olayın iş lisansı ve olayın gerektirdiği bölüm. İleti ancak bu seçimden sonra hazırlanır; seçilmeyen adrese
/// başlık, gövde veya veri içeren ileti oluşmaz. Her iletinin verisine alıcı, olay verisinden değil cihaz bağından
/// yazılır (<see cref="PanelPushAudience.RecipientCustomerKey"/>, elemanda
/// <see cref="PanelPushAudience.RecipientOperatorKey"/>). Dış çağrı <see cref="IFcmBatchTransport"/>'tadır.</para>
/// </summary>
public sealed class FcmNotificationSender : INotificationSender
{
    private const string AppName = "orderdeck-fcm";

    private readonly LicenseDbContext _db;
    private readonly IFcmBatchTransport _transport;
    private readonly ILogger<FcmNotificationSender> _log;

    public FcmNotificationSender(
        LicenseDbContext db,
        IFcmBatchTransport transport,
        ILogger<FcmNotificationSender> log)
    {
        _db = db;
        _transport = transport;
        _log = log;
    }

    public async Task SendToCustomerAsync(
        Guid customerId,
        string title,
        string body,
        IReadOnlyDictionary<string, string>? data = null,
        CancellationToken ct = default)
    {
        // Bağ alanları da okunur: eski adres temizliği yalnız bu bağla tam eşleşen satırı siler.
        var devices = await PanelPushAudience.For(_db, customerId, data, DateTimeOffset.UtcNow)
            .AsNoTracking()
            .Select(d => new Recipient(
                d.Id, d.CustomerId, d.PushToken, d.RegisteredAsOwner, d.OperatorId, d.BindingId))
            .ToListAsync(ct);

        if (devices.Count == 0)
        {
            _log.LogDebug("Push[FCM] no devices for customer={CustomerId}", customerId);
            return;
        }

        var messages = devices.Select(d => new Message
        {
            Token = d.PushToken,
            Notification = new Notification
            {
                Title = title,
                Body = body
            },
            Data = RecipientData(data, d),
            Android = new AndroidConfig
            {
                Priority = Priority.High,
                Notification = new AndroidNotification
                {
                    ChannelId = "orderdeck-default",
                    DefaultSound = true
                }
            },
            Apns = new ApnsConfig
            {
                Aps = new Aps
                {
                    Sound = "default",
                    ContentAvailable = true
                }
            }
        }).ToList();

        IReadOnlyList<PushSendResult> results;
        try
        {
            results = await _transport.SendEachAsync(messages, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex,
                "Push[FCM] batch send threw for customer={CustomerId} count={Count}",
                customerId, messages.Count);
            return;
        }

        // Token-level result handling. Stale ones get removed.
        var stale = new List<Recipient>();
        var success = 0;
        for (var i = 0; i < Math.Min(results.Count, devices.Count); i++)
        {
            var r = results[i];
            if (r.IsSuccess)
            {
                success++;
                continue;
            }

            if (IsStaleTokenError(r.Code, r.Error))
            {
                stale.Add(devices[i]);
            }
            else
            {
                _log.LogWarning(
                    "Push[FCM] transient error for device={DeviceId} code={Code} msg={Msg}",
                    devices[i].Id, r.Code, r.Error);
            }
        }

        foreach (var d in stale)
        {
            // Yalnız gönderimdeki bağla tam eşleşen satır: o arada aynı kurulum yeniden kaydolduysa (yeni adres ya da
            // yeni bağ) yeni kayıt silinmez.
            await _db.PushDevices
                .Where(x => x.Id == d.Id && x.PushToken == d.PushToken && x.RegisteredAsOwner == d.RegisteredAsOwner
                    && x.OperatorId == d.OperatorId && x.BindingId == d.BindingId)
                .ExecuteDeleteAsync(ct);
        }
        if (stale.Count > 0)
        {
            _log.LogInformation(
                "Push[FCM] removed {Count} stale tokens for customer={CustomerId}",
                stale.Count, customerId);
        }

        _log.LogInformation(
            "Push[FCM] customer={CustomerId} success={Success} failure={Failure} stale={Stale}",
            customerId, success, results.Count - success, stale.Count);
    }

    /// <summary>Seçilen cihazın gönderim anındaki bağı.</summary>
    private sealed record Recipient(
        Guid Id, Guid CustomerId, string PushToken, bool? RegisteredAsOwner, Guid? OperatorId, Guid? BindingId);

    /// <summary>
    /// Olay verisi ve alıcı. Alıcı anahtarları olay verisinden alınmaz, cihaz bağından yazılır: hesap ve elemanda
    /// eleman kimliği. Sahibe giden iletide eleman anahtarı bulunmaz.
    /// </summary>
    private static Dictionary<string, string> RecipientData(IReadOnlyDictionary<string, string>? data, Recipient d)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (data is not null)
        {
            foreach (var (key, value) in data)
            {
                if (key is PanelPushAudience.RecipientCustomerKey or PanelPushAudience.RecipientOperatorKey) continue;
                result[key] = value;
            }
        }
        result[PanelPushAudience.RecipientCustomerKey] = d.CustomerId.ToString();
        if (d.RegisteredAsOwner == false && d.OperatorId is { } operatorId)
            result[PanelPushAudience.RecipientOperatorKey] = operatorId.ToString();
        return result;
    }

    public async Task SendToShoppersAsync(
        IReadOnlyCollection<Guid> shopperIds,
        string title,
        string body,
        IReadOnlyDictionary<string, string>? data = null,
        CancellationToken ct = default)
    {
        if (shopperIds.Count == 0) return;

        var devices = await _db.ShopperPushDevices
            .Where(d => shopperIds.Contains(d.ShopperId))
            .Select(d => new { d.Id, d.PushToken, d.Platform })
            .ToListAsync(ct);

        if (devices.Count == 0)
        {
            _log.LogDebug("Push[FCM] no devices for {Count} shoppers", shopperIds.Count);
            return;
        }

        var messages = devices.Select(d => new Message
        {
            Token = d.PushToken,
            Notification = new Notification { Title = title, Body = body },
            Data = data?.ToDictionary(kv => kv.Key, kv => kv.Value),
            Android = new AndroidConfig
            {
                Priority = Priority.High,
                Notification = new AndroidNotification
                {
                    ChannelId = "orderdeck-shopper",
                    DefaultSound = true
                }
            },
            Apns = new ApnsConfig
            {
                Aps = new Aps { Sound = "default", ContentAvailable = true }
            }
        }).ToList();

        IReadOnlyList<PushSendResult> results;
        try
        {
            results = await _transport.SendEachAsync(messages, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex,
                "Push[FCM] shopper batch send threw count={Count}", messages.Count);
            return;
        }

        var staleDeviceIds = new List<Guid>();
        var success = 0;
        for (var i = 0; i < Math.Min(results.Count, devices.Count); i++)
        {
            var r = results[i];
            if (r.IsSuccess)
            {
                success++;
                continue;
            }
            if (IsStaleTokenError(r.Code, r.Error))
                staleDeviceIds.Add(devices[i].Id);
            else
                _log.LogWarning(
                    "Push[FCM] shopper transient error device={DeviceId} code={Code} msg={Msg}",
                    devices[i].Id, r.Code, r.Error);
        }

        if (staleDeviceIds.Count > 0)
        {
            await _db.ShopperPushDevices
                .Where(d => staleDeviceIds.Contains(d.Id))
                .ExecuteDeleteAsync(ct);
            _log.LogInformation(
                "Push[FCM] removed {Count} stale shopper tokens", staleDeviceIds.Count);
        }

        _log.LogInformation(
            "Push[FCM] shoppers={ShopperCount} success={Success} failure={Failure} stale={Stale}",
            shopperIds.Count, success, results.Count - success, staleDeviceIds.Count);
    }

    /// <summary>
    /// FCM hata kodlarından "bu token artık geçersiz, sil" anlamına gelenleri
    /// ayırt eder. Unregistered + SenderIdMismatch açıkça stale; InvalidArgument
    /// için mesaj içeriği "registration token" geçiyorsa kabul edilir
    /// (bazen FCM yanlış formatlı token için bu kodu döner).
    /// </summary>
    public static bool IsStaleTokenError(MessagingErrorCode? code, string? message)
    {
        if (code == MessagingErrorCode.Unregistered) return true;
        if (code == MessagingErrorCode.SenderIdMismatch) return true;
        if (code == MessagingErrorCode.InvalidArgument &&
            message is not null &&
            message.Contains("registration token", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    /// <summary>
    /// FirebaseApp singleton init. Program.cs FCM provider seçildiğinde çağırır.
    /// JSON path bulunamazsa fırlatır → boot fails fast.
    /// </summary>
    public static FirebaseMessaging InitializeMessaging(FcmOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ServiceAccountJsonPath))
            throw new InvalidOperationException(
                "OrderDeck:Push:Fcm:ServiceAccountJsonPath boş — FCM provider için zorunlu.");

        if (!File.Exists(options.ServiceAccountJsonPath))
            throw new FileNotFoundException(
                $"FCM service account JSON bulunamadı: {options.ServiceAccountJsonPath}");

        // Already-initialized koruması: testler birden çok yaratabilir.
        var existing = FirebaseApp.GetInstance(AppName);
        if (existing is null)
        {
            // Google.Apis.Auth 1.7x'te GoogleCredential.FromFile deprecate edildi
            // (dosya içeriğine göre kör tip seçimi güvenlik riski sayılıyor);
            // beklediğimiz tipi açıkça yazıyoruz — FCM her zaman service account.
            FirebaseApp.Create(new AppOptions
            {
                Credential = CredentialFactory
                    .FromFile<ServiceAccountCredential>(options.ServiceAccountJsonPath)
                    .ToGoogleCredential()
            }, AppName);
        }

        return FirebaseMessaging.GetMessaging(FirebaseApp.GetInstance(AppName));
    }
}
