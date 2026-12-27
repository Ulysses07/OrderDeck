using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using OrderDeck.Licensing.Api;

namespace OrderDeck.Tests.TestHelpers;

/// <summary>
/// Sunucunun SMS reddi uçlarının (<c>LicensesSmsRevocationsController</c>) davranış kopyası: ret kaydı
/// istek kimliğiyle tekrar güvenli (ikinci gelişte <c>already-recorded</c>), durum ucu o lisansın kaydettiği
/// reddi döner. Bağlantı kopması, yanıt kaybı ve sunucu hatası tek tek kurulabilir.
///
/// <para>Lisans listesi (<c>/api/v1/me/licenses</c>) oturumdaki hesabın lisanslarını döner
/// (<see cref="AccountLicenses"/>); hesapta olmayan lisansın uçları 404 — gerçek sunucunun sahiplik denetimi.
/// Diğer bütün yollar 404.</para>
/// </summary>
public sealed class FakeSmsRevocationServer
{
    public FakeSmsRevocationServer()
    {
        AccountLicenses.Add((LicenseId, LicenseKey));
        _revoked[LicenseId] = Revoked;
    }

    public Guid LicenseId { get; } = Guid.NewGuid();
    public string LicenseKey { get; } = $"LDK-TEST-{Guid.NewGuid():N}";

    /// <summary>Oturumdaki hesabın lisansları. Başlangıçta yalnız <see cref="LicenseId"/>; hesap değişimi bu
    /// listeyi değiştirerek kurulur.</summary>
    public List<(Guid Id, string Key)> AccountLicenses { get; } = new();

    /// <summary>Hesaba bağlı olmayan ikinci bir lisans üretir (başka hesabın lisansı gibi).</summary>
    public (Guid Id, string Key) NewLicense()
    {
        var license = (Guid.NewGuid(), $"LDK-TEST-{Guid.NewGuid():N}");
        _revoked[license.Item1] = new Dictionary<string, DateTimeOffset>();
        return license;
    }

    /// <summary>Her istek <see cref="HttpRequestException"/> ile düşer (bağlantı yok).</summary>
    public bool Offline { get; set; }

    /// <summary>Sonraki ret kaydı İŞLENİR ama yanıtı istemciye ulaşmaz.</summary>
    public bool LoseNextRecordResponse { get; set; }

    /// <summary>Doluysa sonraki ret kaydı bu durum koduyla reddedilir (işlenmez).</summary>
    public int? FailNextRecordWith { get; set; }

    /// <summary>Gelen her ret kaydı denemesi (düşenler dahil), geliş sırasıyla.</summary>
    public List<JsonElement> RecordAttempts { get; } = new();

    /// <summary>İşlenmiş beyanlar: istek kimliği → (lisans, numara, an).</summary>
    public Dictionary<Guid, (Guid LicenseId, string Phone, DateTimeOffset RecordedAt)> Recorded { get; } = new();

    /// <summary><see cref="LicenseId"/>'nin sunucudaki ret durumu: numara → beyan anı. Testler başka kaynaktan
    /// gelmiş reddi (uygulamadaki geri çekme, başka bilgisayar) buraya doğrudan yazabilir.</summary>
    public Dictionary<string, DateTimeOffset> Revoked { get; } = new();

    private readonly Dictionary<Guid, Dictionary<string, DateTimeOffset>> _revoked = new();

    public int StatusCalls { get; private set; }

    public LicenseApiClient Client()
    {
        var http = new HttpClient(new FakeHttpMessageHandler(Handle)) { BaseAddress = new Uri("https://test.local") };
        return new LicenseApiClient(http, new LicenseTokenStore());
    }

    private static readonly Regex RevocationPath = new(
        @"^/api/v1/licenses/(?<id>[0-9a-fA-F-]{36})/sms-revocations(?<status>/status)?$", RegexOptions.CultureInvariant);

    private HttpResponseMessage Handle(HttpRequestMessage req)
    {
        if (Offline) throw new HttpRequestException("bağlantı yok");
        var path = req.RequestUri!.AbsolutePath;

        if (req.Method == HttpMethod.Get && path == "/api/v1/me/licenses")
            return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(
                AccountLicenses.Select(l => new { id = l.Id, licenseKey = l.Key })));

        var match = RevocationPath.Match(path);
        if (req.Method != HttpMethod.Post || !match.Success)
            return FakeHttpMessageHandler.Empty((int)HttpStatusCode.NotFound);
        var licenseId = Guid.Parse(match.Groups["id"].Value);
        if (!AccountLicenses.Any(l => l.Id == licenseId))
            return FakeHttpMessageHandler.Empty((int)HttpStatusCode.NotFound);

        using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        var revoked = _revoked[licenseId];

        if (match.Groups["status"].Success)
        {
            StatusCalls++;
            var asked = doc.RootElement.GetProperty("phone").GetString()!;
            return revoked.TryGetValue(asked, out var revokedAt)
                ? FakeHttpMessageHandler.Json(200, $$"""{"revoked":true,"revokedAt":"{{revokedAt:O}}"}""")
                : FakeHttpMessageHandler.Json(200, """{"revoked":false,"revokedAt":null}""");
        }

        var body = doc.RootElement.Clone();
        RecordAttempts.Add(body);
        if (FailNextRecordWith is { } status)
        {
            FailNextRecordWith = null;
            return FakeHttpMessageHandler.Problem(status, "revocation-conflict");
        }

        var requestId = body.GetProperty("requestId").GetGuid();
        var outcome = "already-recorded";
        if (!Recorded.ContainsKey(requestId))
        {
            var phone = body.GetProperty("phone").GetString()!;
            var at = body.GetProperty("recordedAt").GetDateTimeOffset();
            Recorded[requestId] = (licenseId, phone, at);
            revoked[phone] = at;
            outcome = "recorded";
        }
        if (LoseNextRecordResponse)
        {
            LoseNextRecordResponse = false;
            throw new HttpRequestException("yanıt yolda kayboldu");
        }
        return FakeHttpMessageHandler.Json(200, $$"""{"outcome":"{{outcome}}"}""");
    }
}
