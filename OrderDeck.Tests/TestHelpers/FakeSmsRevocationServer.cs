using System.Net;
using System.Text.Json;
using OrderDeck.Licensing.Api;

namespace OrderDeck.Tests.TestHelpers;

/// <summary>
/// Sunucunun SMS reddi uçlarının (<c>LicensesSmsRevocationsController</c>) davranış kopyası: ret kaydı
/// istek kimliğiyle tekrar güvenli (ikinci gelişte <c>already-recorded</c>), durum ucu kaydedilen
/// reddi döner. Bağlantı kopması, yanıt kaybı ve sunucu hatası tek tek kurulabilir. Lisans listesi
/// (<c>/api/v1/me/licenses</c>) tek lisans döner; diğer bütün yollar 404.
/// </summary>
public sealed class FakeSmsRevocationServer
{
    public Guid LicenseId { get; } = Guid.NewGuid();
    public string LicenseKey { get; } = $"LDK-TEST-{Guid.NewGuid():N}";

    /// <summary>Her istek <see cref="HttpRequestException"/> ile düşer (bağlantı yok).</summary>
    public bool Offline { get; set; }

    /// <summary>Sonraki ret kaydı İŞLENİR ama yanıtı istemciye ulaşmaz.</summary>
    public bool LoseNextRecordResponse { get; set; }

    /// <summary>Doluysa sonraki ret kaydı bu durum koduyla reddedilir (işlenmez).</summary>
    public int? FailNextRecordWith { get; set; }

    /// <summary>Gelen her ret kaydı denemesi (düşenler dahil), geliş sırasıyla.</summary>
    public List<JsonElement> RecordAttempts { get; } = new();

    /// <summary>İşlenmiş beyanlar: istek kimliği → (numara, an).</summary>
    public Dictionary<Guid, (string Phone, DateTimeOffset RecordedAt)> Recorded { get; } = new();

    /// <summary>Sunucudaki ret durumu: numara → beyan anı. Testler başka kaynaktan gelmiş reddi
    /// (uygulamadaki geri çekme, başka bilgisayar) buraya doğrudan yazabilir.</summary>
    public Dictionary<string, DateTimeOffset> Revoked { get; } = new();

    public int StatusCalls { get; private set; }

    public LicenseApiClient Client()
    {
        var http = new HttpClient(new FakeHttpMessageHandler(Handle)) { BaseAddress = new Uri("https://test.local") };
        return new LicenseApiClient(http, new LicenseTokenStore());
    }

    private HttpResponseMessage Handle(HttpRequestMessage req)
    {
        if (Offline) throw new HttpRequestException("bağlantı yok");
        var path = req.RequestUri!.AbsolutePath;

        if (req.Method == HttpMethod.Get && path == "/api/v1/me/licenses")
            return FakeHttpMessageHandler.Json(200, $$"""[{"id":"{{LicenseId}}","licenseKey":"{{LicenseKey}}"}]""");

        var revocations = $"/api/v1/licenses/{LicenseId}/sms-revocations";
        if (req.Method == HttpMethod.Post && path == revocations)
        {
            using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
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
                Recorded[requestId] = (phone, at);
                Revoked[phone] = at;
                outcome = "recorded";
            }
            if (LoseNextRecordResponse)
            {
                LoseNextRecordResponse = false;
                throw new HttpRequestException("yanıt yolda kayboldu");
            }
            return FakeHttpMessageHandler.Json(200, $$"""{"outcome":"{{outcome}}"}""");
        }

        if (req.Method == HttpMethod.Post && path == revocations + "/status")
        {
            StatusCalls++;
            using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var phone = doc.RootElement.GetProperty("phone").GetString()!;
            return Revoked.TryGetValue(phone, out var at)
                ? FakeHttpMessageHandler.Json(200, $$"""{"revoked":true,"revokedAt":"{{at:O}}"}""")
                : FakeHttpMessageHandler.Json(200, """{"revoked":false,"revokedAt":null}""");
        }

        return FakeHttpMessageHandler.Empty((int)HttpStatusCode.NotFound);
    }
}
