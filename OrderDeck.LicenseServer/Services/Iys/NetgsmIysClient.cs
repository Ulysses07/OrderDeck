using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;

namespace OrderDeck.LicenseServer.Services.Iys;

/// <summary>
/// Netgsm İYS istemcisi. <c>POST {BaseUrl}/iys/add</c> ve <c>/iys/search</c>.
///
/// <para><b>Kimlik gövdede</b>, HTTP header'da değil — SMS ucundaki Basic auth
/// deseni burada geçerli DEĞİL (2026-09-17'de canlı çağrıyla doğrulandı).</para>
///
/// <para>Ham yanıt log'a değil çağırana döner; olay tablosuna orada yazılır.
/// Log'a yalnız maskeli telefon çıkar (KVKK).</para>
///
/// <para><b>Kimlik global DEĞİL.</b> Her çağrı bir
/// <see cref="IysAccountContext"/> alır; <c>_opt</c>'tan yalnız
/// <see cref="NetgsmOptions.BaseUrl"/> okunur, çünkü Netgsm'in API adresi
/// tüm yayıncılar için aynıdır.</para>
/// </summary>
public sealed class NetgsmIysClient : IIysClient
{
    // TR yerel saat: İYS onay tarihini bu ofsette bekliyor.
    private static readonly TimeSpan TrOffset = TimeSpan.FromHours(3);

    private readonly HttpClient _http;
    private readonly NetgsmOptions _opt;
    private readonly ILogger<NetgsmIysClient> _log;

    public NetgsmIysClient(HttpClient http, IOptions<NetgsmOptions> opt, ILogger<NetgsmIysClient> log)
    {
        _http = http;
        _opt = opt.Value;
        _log = log;
    }

    public async Task<IysAddResult> AddAsync(
        IysAccountContext account, IReadOnlyList<IysConsentRecord> items,
        CancellationToken ct = default)
    {
        var data = items.Select(i => new Dictionary<string, object?>
        {
            ["type"] = i.ChannelType,
            ["source"] = i.SourceCode,
            ["recipient"] = i.Recipient,
            ["recipientType"] = i.RecipientType,
            ["status"] = i.Status == IysConsentStatus.Onay ? "ONAY" : "RET",
            ["consentDate"] = i.ConsentDate.ToOffset(TrOffset)
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            // refid mükerrer push'u zararsız kılar: aynı kaydı iki kez
            // itersek İYS ikinci satırı yeni bir olay saymaz.
            ["refid"] = i.RefId,
        }).ToArray();

        var (code, body) = await PostAsync(account, "add", data, ct);
        var (rejected, unmatched) = ReadErrorItems(body, items);
        if (rejected.Count > 0 || unmatched > 0)
            _log.LogWarning(
                "İYS add: code={Code} yanıtında {Rejected}/{Count} kalem reddedildi (erroritem), "
                + "{Unmatched} girdi eşlenemedi", code, rejected.Count, items.Count, unmatched);
        return new IysAddResult(code, Diagnostic(body), Queued: code == "0", rejected, unmatched);
    }

    /// <summary>
    /// <c>erroritem</c> listesini gönderilen kalemlere eşler. Netgsm alıcıyı
    /// kendi biçiminde yansıtıyor (prod 2026-12-12: <c>" +905…"</c>, başta
    /// boşluk) — karşılaştırma son 10 hane üzerinden yapılır. Telefon log'a
    /// yazılmaz (KVKK); yalnız sayılar.
    /// </summary>
    private static (IReadOnlyCollection<string> Rejected, int Unmatched) ReadErrorItems(
        string body, IReadOnlyList<IysConsentRecord> items)
    {
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var unmatched = 0;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("erroritem", out var list))
                return (rejected, 0);

            IEnumerable<JsonElement> entries = list.ValueKind switch
            {
                JsonValueKind.Array => list.EnumerateArray().ToArray(),
                JsonValueKind.Object => new[] { list },
                JsonValueKind.Null => Array.Empty<JsonElement>(),
                _ => new[] { list },
            };

            foreach (var entry in entries)
            {
                var raw = entry.ValueKind == JsonValueKind.Object
                          && entry.TryGetProperty("recipient", out var r)
                          && r.ValueKind == JsonValueKind.String
                    ? r.GetString()
                    : null;
                var key = Last10Digits(raw);
                var match = key is null
                    ? null
                    : items.FirstOrDefault(i => Last10Digits(i.Recipient) == key);
                if (match is null) unmatched++;
                else rejected.Add(match.Recipient);
            }
        }
        catch (JsonException)
        {
            // Gövde ayrıştırılamadı: code da okunamamıştır (ReadCode aynı gövde),
            // çağıran zaten "0" görmeyecek. erroritem yok sayılır.
        }
        return (rejected, unmatched);
    }

    private static string? Last10Digits(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var digits = new string(s.Where(char.IsAsciiDigit).ToArray());
        return digits.Length >= 10 ? digits[^10..] : null;
    }

    public async Task<IysSearchResult> SearchAsync(
        IysAccountContext account, IReadOnlyList<string> recipients,
        CancellationToken ct = default)
    {
        var data = recipients.Select(r => new Dictionary<string, object?>
        {
            ["type"] = "MESAJ",
            ["recipient"] = r,
            ["recipientType"] = "BIREYSEL",
        }).ToArray();

        var (code, body) = await PostAsync(account, "search", data, ct);

        var statuses = new Dictionary<string, IysConsentStatus>(StringComparer.Ordinal);
        var queryKind = "yok";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("query", out var query))
            {
                queryKind = query.ValueKind.ToString();
                switch (query.ValueKind)
                {
                    case JsonValueKind.Array:
                        foreach (var row in query.EnumerateArray())
                            ReadRow(row, statuses);
                        break;

                    // Netgsm TEK alıcılı sorguda satırı diziye SARMIYOR, nesne
                    // olarak döndürüyor (2026-10-22 prod ölçümü). Yalnız diziyi
                    // okuduğumuz için İYS'nin ONAY olarak tuttuğu kayıt Unknown
                    // sayıldı: tek başına sorulan her onay doğrulama takvimini
                    // tüketti, kurtarma son tarih geçince Expired yazdı (24 kayıt).
                    // Tek okuyucu, iki biçim.
                    case JsonValueKind.Object:
                        ReadRow(query, statuses);
                        break;

                    // Tanınmayan biçim (null, metin, sayı): boş sonuç — kimse
                    // ONAY sayılmaz (fail-closed). Sessiz değil: aşağıdaki
                    // sonuç denetimi uyarır.
                }
            }
        }
        catch (JsonException ex)
        {
            _log.LogWarning(ex, "İYS search yanıtı ayrıştırılamadı (code={Code})", code);
            // Tam gövde ayrıştırılamadıysa "0" güvenilir DEĞİL: "0 + boş Statuses"
            // çağıranda herkes okunamamış olur ve kapı sessizce kapanır (2026-09-22
            // olayı). Bugün erişilemez (ReadCode aynı gövdeyi aynı ayrıştırıcıyla
            // okuyor) ama bu eşitlik yapısal değil, rastlantısal — burada çivilenir.
            // Doğrulama işi "0" dışı her kodu cevapsız sayar (takvim tüketilmez).
            if (code == "0") code = "parse-error";
        }

        // Uyarı TÜRE göre değil SONUCA göre: "query" doğru türde olsa da içeriği
        // okunamayabilir (boş dizi/nesne, recipient'sız satır, alıcının başka
        // biçimde yansıması, tanınmayan status). Hepsinin sonucu aynı sessiz
        // kayıp — tek alıcılı nesne biçimi de böyle sessizce boş dönüyordu ve
        // fark edilmesi 24 onayın son tarihine mal oldu. Hata kodunda satır
        // beklenmez, denetim yalnız "0"da. Yalnız sayılar; telefon yazılmaz (KVKK).
        if (code == "0")
        {
            var asked = recipients.Distinct(StringComparer.Ordinal).ToArray();
            var unread = asked.Count(r =>
                !statuses.TryGetValue(r, out var s) || s == IysConsentStatus.Unknown);
            if (unread > 0)
                _log.LogWarning(
                    "İYS search: code=0 yanıtında {Unread}/{Asked} alıcının ONAY/RET'i okunamadı "
                    + "(query={Kind}, okunan satır {Read})",
                    unread, asked.Length, queryKind, statuses.Count);
        }

        return new IysSearchResult(code, Diagnostic(body), statuses);
    }

    /// <summary>/iys/search yanıtının TEK satırını okur — dizi ve nesne biçimi
    /// aynı okuyucudan geçer, iki biçimin kuralları ayrışamaz. Beklenmeyen JSON
    /// türünde FIRLATMAZ (nesne olmayan eleman atlanır, metin olmayan alan yok
    /// sayılır): çağıranlardan <c>NetgsmAccountVerifier</c> yalnız HTTP/iptal/
    /// JSON hatalarını yakalıyor; fırlayan <c>InvalidOperationException</c>
    /// oradan kaçar.</summary>
    private static void ReadRow(JsonElement row, Dictionary<string, IysConsentStatus> statuses)
    {
        if (row.ValueKind != JsonValueKind.Object) return;
        var recipient = row.TryGetProperty("recipient", out var r) && r.ValueKind == JsonValueKind.String
            ? r.GetString() : null;
        var status = row.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString() : null;
        if (string.IsNullOrWhiteSpace(recipient)) return;

        // "Kayıt yok" ile "reddetti" ayırt EDİLEMEZ: İYS ikisine de
        // RET diyor (2026-09-17'de kayıtsız numarayla doğrulandı) ve
        // transactionId sorgu kimliği olduğu için ayırt edici değil.
        // Fail-closed: ONAY olmayan her şey gönderimi keser.
        statuses[recipient] = status switch
        {
            "ONAY" => IysConsentStatus.Onay,
            "RET" => IysConsentStatus.Ret,
            _ => IysConsentStatus.Unknown,
        };
    }

    private async Task<(string Code, string Body)> PostAsync(
        IysAccountContext account, string path, object data, CancellationToken ct)
    {
        var payload = new
        {
            header = new
            {
                username = account.UserCode,
                password = account.Password,
                brandCode = account.BrandCode,
            },
            body = new { data },
        };

        using var req = new HttpRequestMessage(
            HttpMethod.Post, $"{_opt.BaseUrl.TrimEnd('/')}/iys/{path}")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };

        var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        var code = ReadCode(body);

        // Kalıcı YAPILANDIRMA hatası: her kayıt aynı hatayla düşer, sırayla
        // denemek yalnız zaman harcar. Hangi markanın düştüğü mesaja yazılır:
        // çok kiracıda "İYS ayarı bozuk" tek başına eyleme geçirilebilir değil.
        if (code is "30" or "60")
            throw new IysConfigurationException(code,
                $"İYS yapılandırma hatası (code={code}, brand={account.BrandCode}). "
                + "Marka kodu/kimlik kontrol edilmeli.");

        // Gövde TAM döner; kesme yalnız tanı kopyasına (Diagnostic) uygulanır.
        // 2026-09-22: burada 2000 karakterde kesilen gövde SearchAsync'te
        // ayrıştırılamadı (20'lik parti yanıtı sınırı aşıyor), her alıcı Unknown
        // sayıldı — ayna 614 numarada 0 ONAY yazdı; doğrulama işi de aynı
        // partiyle hiçbir onayı doğrulayamazdı.
        return (code, body);
    }

    /// <summary>Log/tanı için kısaltılmış gövde kopyası (RawBody). Ayrıştırma
    /// ASLA bu kopyadan yapılmaz; İYS 20'lik parti yanıtı 2000 karakteri aşar.</summary>
    private static string Diagnostic(string body)
        => body.Length > 2000 ? body[..2000] : body;

    // code alanı bazen string ("0"), bazen sayı dönebiliyor; ikisini de kabul et.
    private static string ReadCode(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            // Düz metin kod ("30", "\"60\"") geçerli JSON ama nesne değil; kökte
            // alan aramak InvalidOperationException fırlatırdı — aşağıdaki düz
            // metin yoluna düşmeli.
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("code", out var el))
                return el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.ToString();
        }
        catch (JsonException) { /* düz metin yanıt */ }
        return body.Trim().Trim('"');
    }
}
