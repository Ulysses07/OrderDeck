using System.ComponentModel.DataAnnotations;

namespace OrderDeck.LicenseServer.Domain;

public sealed class Activation
{
    public Guid Id { get; set; }
    public Guid LicenseId { get; set; }
    public License License { get; set; } = null!;
    public string HardwareFingerprint { get; set; } = "";
    public string? MachineName { get; set; }
    public DateTimeOffset ActivatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? DeactivatedAt { get; set; }

    /// <summary>Bu cihazda son görülen uygulama sürümü (User-Agent
    /// "OrderDeck-WPF/x.y.z"den). Saha sürüm dağılımı için — R8 §23-8
    /// telemetri boşluğu. Null = sürüm raporlamayan eski istemci.</summary>
    [MaxLength(32)]
    public string? AppVersion { get; set; }

    /// <summary>
    /// Bu cihazın son bildiriminde sürümünün doğrulandığı sunucu zamanı (iade planı 2026-12-16 G10, G38). İade kuralını
    /// açan komut her etkin cihazda bunu dolu ve <see cref="LastSeenAt"/> ile aynı ister. Boş = kanıt yok: göç doldurmaz,
    /// <see cref="AppVersion"/> ve <see cref="LastSeenAt"/>'ten geçmişe kanıt üretilmez.
    /// </summary>
    public DateTimeOffset? OrderReturnsVersionAt { get; set; }

    /// <summary>Son bildirimin satış eşitleme kuyruğu boştu. Null ise cihaz bunu doğrulamadı.</summary>
    public bool? SalesSyncQueueEmpty { get; set; }

    /// <summary>Concurrency token — protects LastSeenAt / DeactivatedAt from lost
    /// updates when Heartbeat and Deactivate race.</summary>
    [Timestamp]
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}
