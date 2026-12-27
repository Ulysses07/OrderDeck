using System.Text.Json;
using Dapper;

namespace OrderDeck.Core.Storage.Repositories;

/// <summary>Masaüstünde girilmiş, sunucuya henüz ulaşmamış bir SMS reddi.</summary>
/// <param name="RequestId">Sunucunun tekrarı tanıdığı anahtar; yeniden denemede değişmez.</param>
/// <param name="LicenseKey">Reddin girildiği lisans — ret o lisansın markasına aittir ve yalnız o lisans seçiliyken
/// gönderilir.</param>
/// <param name="Phone">E.164 — kayıt anında karttaki numara.</param>
/// <param name="RecordedAt">Yayıncının reddi girdiği an (unix saniye).</param>
/// <param name="NextAttemptAt">Boşsa hemen; doluysa o andan (unix saniye) önce denenmez.</param>
public sealed record PendingSmsRevocation(
    Guid RequestId, string LicenseKey, string Phone, long RecordedAt, int Attempts, long? NextAttemptAt, string? LastError);

/// <summary>
/// Yayıncının müşteri kartından girdiği SMS reddinin gönderim kuyruğu. Ret sunucuya ulaşana kadar burada
/// yaşar — bağlantı yokken ya da yanıt kaybolurken kaybolmasın: hizmet sağlayıcıya iletilen ret üç iş günü
/// içinde İYS'ye aktarılmalı.
///
/// <para><b>Kalem başına bir <c>Settings</c> satırı</b> (<see cref="KeyPrefix"/> + istek kimliği, değer JSON) —
/// <c>LabelRepository.RememberAttempts</c>'in <c>push-attempt:</c> emsali. Yeni tablo yok: göç numaraları açık
/// dallarla çakışmaz ve göç çalıştırıcısı atlanan numarayı sessizce geçtiği için bu önemli.</para>
///
/// <para><b>Satır yalnız sunucu kabul edene kadar yaşar</b>; kabulde silinir. Reddin kalıcı kaynağı sunucudur
/// (kart durumu oradan okur, her bilgisayar aynısını görür), yani yerelde telefon birikmez — KVKK silmesi de
/// bu yüzden ayrıca bu tabloya inmek zorunda değil. Bekleyen ret silinmiş bir kişiye ait olsa da gider:
/// reddi iletmek hukuki yükümlülük.</para>
///
/// <para><b>Kalem girildiği lisansa bağlı</b>: yerel veritabanı lisans değişiminde korunur. Okumalar yalnız verilen
/// lisansın kalemlerini döner; A'da girilen ret B seçiliyken ne gönderilir ne kartta görünür (sync imleçlerinin
/// lisans anahtarına bağlanmasıyla aynı gerekçe, R6-04).</para>
/// </summary>
public sealed class SmsRevocationQueueRepository
{
    public const string KeyPrefix = "sms-revocation:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IDbConnectionFactory _factory;

    public SmsRevocationQueueRepository(IDbConnectionFactory factory) => _factory = factory;

    /// <summary>Değer satırının biçimi. Anahtar istek kimliğini taşır; değerde tekrarlanmaz.</summary>
    private sealed record StoredValue(
        string LicenseKey, string Phone, long RecordedAt, int Attempts, long? NextAttemptAt, string? LastError);

    private sealed record Row(string Key, string Value);

    /// <summary>
    /// Reddi kuyruğa yazar. Aynı lisansta aynı numara için bekleyen kalem varsa YENİSİ AÇILMAZ, o döner: çift
    /// tıklama ya da kartın yeniden açılması ikinci bir beyan değildir. Başka lisansın kalemi ayrıdır — ret marka
    /// başınadır. Denetim ve yazım aynı yazma işleminde (BEGIN IMMEDIATE) — iki pencere aynı anda giremez.
    /// </summary>
    /// <param name="phoneE164">Çağıran normalize eder (<see cref="Customers.PhoneNormalizer.NormalizeTr"/>).</param>
    public PendingSmsRevocation Enqueue(string licenseKey, string phoneE164, long recordedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(licenseKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(phoneE164);
        using var write = DbWrite.Begin(_factory);
        var existing = ReadAll(write).FirstOrDefault(i => i.LicenseKey == licenseKey && i.Phone == phoneE164);
        if (existing is not null)
        {
            write.Commit();
            return existing;
        }

        var item = new PendingSmsRevocation(Guid.NewGuid(), licenseKey, phoneE164, recordedAt, 0, null, null);
        write.Connection.Execute(
            "INSERT INTO Settings (Key, Value) VALUES (@key, @value)",
            new { key = KeyOf(item.RequestId), value = Serialize(item) }, write.Transaction);
        write.Commit();
        return item;
    }

    /// <summary>Bu lisansta bu numara için bekleyen kalem.</summary>
    public PendingSmsRevocation? FindByPhone(string licenseKey, string phoneE164)
        => ReadAll(write: null).FirstOrDefault(i => i.LicenseKey == licenseKey && i.Phone == phoneE164);

    /// <summary>Bu lisansın zamanı gelmiş kalemleri, en eski girilen önce (ret sırasıyla bildirilsin).</summary>
    public IReadOnlyList<PendingSmsRevocation> GetDue(string licenseKey, long now, int limit)
        => ReadAll(write: null)
            .Where(i => i.LicenseKey == licenseKey && (i.NextAttemptAt is null || i.NextAttemptAt <= now))
            .OrderBy(i => i.RecordedAt)
            .ThenBy(i => i.RequestId)
            .Take(limit)
            .ToList();

    /// <summary>Sunucu kabul etti: kalem (ve numara) yerelden silinir.</summary>
    public void Complete(Guid requestId)
    {
        using var conn = _factory.Open();
        conn.Execute("DELETE FROM Settings WHERE Key = @key", new { key = KeyOf(requestId) });
    }

    /// <summary>Gönderilemedi: aynı istek kimliğiyle <paramref name="nextAttemptAt"/>'te yeniden denenir.</summary>
    public void Defer(Guid requestId, long nextAttemptAt, string error)
    {
        using var write = DbWrite.Begin(_factory);
        var key = KeyOf(requestId);
        var raw = write.Connection.QueryFirstOrDefault<string>(
            "SELECT Value FROM Settings WHERE Key = @key", new { key }, write.Transaction);
        if (raw is not null && Parse(key, raw) is { } item)
        {
            var next = item with { Attempts = item.Attempts + 1, NextAttemptAt = nextAttemptAt, LastError = error };
            write.Connection.Execute(
                "UPDATE Settings SET Value = @value WHERE Key = @key",
                new { key, value = Serialize(next) }, write.Transaction);
        }
        write.Commit();
    }

    private IReadOnlyList<PendingSmsRevocation> ReadAll(DbWrite? write)
    {
        // LIKE'ta '_' joker; önek '_' taşımıyor. Kuyruk küçük (yalnız bekleyen retler): bellekte süzülür.
        const string sql = "SELECT Key, Value FROM Settings WHERE Key LIKE 'sms-revocation:%'";
        var rows = _factory.Query<Row>(write, sql);
        return rows.Select(r => Parse(r.Key, r.Value)).OfType<PendingSmsRevocation>().ToList();
    }

    private static string KeyOf(Guid requestId) => KeyPrefix + requestId.ToString("N");

    private static string Serialize(PendingSmsRevocation item)
        => JsonSerializer.Serialize(
            new StoredValue(item.LicenseKey, item.Phone, item.RecordedAt, item.Attempts, item.NextAttemptAt, item.LastError), Json);

    /// <summary>Anahtarı GUID olmayan ya da değeri çözülemeyen satır yok sayılır: bir bozuk satır kuyruğun
    /// geri kalanını rehin almasın.</summary>
    private static PendingSmsRevocation? Parse(string key, string raw)
    {
        if (!key.StartsWith(KeyPrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(key[KeyPrefix.Length..], "N", out var requestId))
            return null;
        try
        {
            var v = JsonSerializer.Deserialize<StoredValue>(raw, Json);
            return v is null || string.IsNullOrWhiteSpace(v.Phone) || string.IsNullOrWhiteSpace(v.LicenseKey)
                ? null
                : new PendingSmsRevocation(requestId, v.LicenseKey, v.Phone, v.RecordedAt, v.Attempts, v.NextAttemptAt, v.LastError);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
