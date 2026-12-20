using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using OrderDeck.App.Services;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.Fakes;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Services;

public partial class PaymentRequestServiceTests : IDisposable
{
    private readonly string _settingsPath;
    private readonly SettingsStore _store;
    private readonly FakeUrlLauncher _launcher;
    private readonly InMemoryPaymentJobStore _jobs = new();
    private static readonly string Telefon = TestPhone.NewE164();

    public PaymentRequestServiceTests()
    {
        _settingsPath = Path.Combine(Path.GetTempPath(), $"orderdeck-pr-{Guid.NewGuid():N}.json");
        _store = new SettingsStore(_settingsPath);
        _launcher = new FakeUrlLauncher();
    }

    /// <summary>Tüm balance HTTP istekleri 404 — testler eski sync OpenWhatsApp
    /// pattern'iyle çalışıyor, async path E3b'ye özel.</summary>
    private PaymentRequestService MakeSut(SettingsStore store, FakeUrlLauncher launcher)
    {
        var http = new HttpClient(new StubHandler()) { BaseAddress = new Uri("https://stub") };
        var api = new LicenseApiClient(http, new LicenseTokenStore());
        var licProv = new StubLicenseProvider();
        return new PaymentRequestService(store, new WhatsAppMessageBuilder(), launcher,
            api, licProv, _jobs, LocalShipping.Of(store));
    }

    private sealed class StubLicenseProvider : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey => null;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            return System.Threading.Tasks.Task.FromResult(
                new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    /// <summary>Cloud API yolunu sürebilmek için uçlara cevap veren handler:
    /// /api/v1/me/licenses (lisans id çözümü), .../whatsapp/send (gönderim) ve
    /// .../customer-balance/{preview,apply,transactions/{id}/reverse} (bakiye işlemleri).
    /// Diğer her şey 404.</summary>
    private sealed class WhatsAppStubHandler : HttpMessageHandler
    {
        public static readonly Guid LicenseId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        public const string LicenseKey = "LDK-TEST-KEY";

        // A9 paralel testi SentBodies/AppliedBalanceBodies/ReverseCalls'u eşzamanlı
        // yazar; ham List<T> thread-safe değil — tüm yazımlar bu kilit altında.
        private readonly object _sync = new();

        public List<string> SentBodies { get; } = new();

        /// <summary>Bakiye düşüm ucuna gelen gövdeler (idempotency anahtarı burada).</summary>
        public List<string> AppliedBalanceBodies { get; } = new();

        /// <summary>Preview ucunun döneceği bakiye. 0 → apply hiç çağrılmaz.</summary>
        public decimal PreviewBalance { get; set; }

        /// <summary>Gönderim ucunun döneceği gövde. Varsayılan: başarılı.</summary>
        public string SendResponseJson { get; set; } =
            """{"ok":true,"errorCode":null,"errorMessage":null,"messageId":"66666666-7777-8888-9999-000000000000"}""";

        /// <summary>Gönderim ucunun HTTP durum kodu. Varsayılan: 200.</summary>
        public HttpStatusCode SendStatusCode { get; set; } = HttpStatusCode.OK;

        /// <summary>true ise gönderim ucu, iptal edilmemiş bir token'la gelen
        /// zaman aşımını taklit eder: OperationCanceledException fırlatır.
        /// (HttpClient kendi timeout'unda TaskCanceledException fırlatır, o da
        /// bu tipten türer — ama LicenseApiClient TaskCanceledException'ı
        /// LicenseApiNetworkException'a çeviriyor. Servis katmanındaki filtreyi
        /// sınamak için türetilmemiş temel tipi kullanıyoruz.)</summary>
        public bool ThrowTimeoutOnSend { get; set; }

        /// <summary>Apply çağrısı bu problem title'ı ile 409 dönsün (null = normal).</summary>
        public string? ApplyProblemTitle { get; set; }
        /// <summary>Apply çağrısı ağ hatası fırlatsın (gövde YİNE kaydedilir — istek tele çıktı).</summary>
        public bool ThrowTimeoutOnApply { get; set; }
        /// <summary>R4-03: kapsam ucuna gelen sorgu dizgileri.</summary>
        public List<string> ScopeQueries { get; } = new();
        /// <summary>R4-03: kapsam ucunun döneceği gövde. null → 204 (kayıt yok).</summary>
        public string? ScopeResponseJson { get; set; }
        /// <summary>R4-03: kapsam ucu ağ hatası fırlatsın.</summary>
        public bool ThrowOnScope { get; set; }

        /// <summary>R6-02: durum ucuna sorulan transactionId'ler.</summary>
        public List<Guid> TxStatusQueries { get; } = new();
        /// <summary>R6-02: durum ucunun döneceği gövde. null → türetilmiş
        /// gerçek (uygulanan anahtarlar + reverse kayıtları) kullanılır.</summary>
        public string? TxStatusResponseJson { get; set; }
        /// <summary>R6-02: durum ucu ağ hatası fırlatsın.</summary>
        public bool ThrowOnTxStatus { get; set; }
        /// <summary>R9-F03: durum ucu ROTAYI TANIMAYAN eski sunucu gibi çıplak
        /// (gövdesiz, başlıksız) 404 dönsün. Yeni sözleşmede istemci bunu
        /// "işlem yok" DEĞİL uç hatası saymalı.</summary>
        public bool TxStatusBare404 { get; set; }
        /// <summary>R9-F02: durum ucu cevabı yolda bekletilir — doğrulama
        /// await'i sırasında araya giren akış senaryosunu kurmak için.</summary>
        public Func<Task>? OnTxStatusAsync { get; set; }

        /// <summary>R8-D01 dersi — taklit, gerçek sunucuyu aynalamalı: gerçek
        /// sunucuda işlem kimliği istemcinin idempotency anahtarıdır. Apply'a
        /// çıkan her anahtar buraya işlenir; durum ucu varsayılan cevabını bu
        /// defterden türetir (bilinen anahtar → 200, bilinmeyen → 404).</summary>
        private readonly Dictionary<Guid, decimal> _appliedByKey = new();

        /// <summary>Reverse çağrılarında yakalanan transactionId'ler.</summary>
        public List<Guid> ReverseCalls { get; } = new();
        public string? ReverseProblemTitle { get; set; }
        public bool ThrowTimeoutOnReverse { get; set; }

        /// <summary>R4-02: geri alma isteği "sunucuya ulaştığı" anda çalışır —
        /// niyetin istekten ÖNCE diske indiğini doğrulamak için. Parametre
        /// geri alınan transactionId.</summary>
        public Action<Guid>? OnReverse { get; set; }

        /// <summary>A9: preview cevabından önce beklenir (yarış rendezvous'u).</summary>
        public Func<Task>? OnPreviewAsync { get; set; }

        /// <summary>W-havuz (spec 2026-10-11 §6.1-b): önizlemenin çağrı başına cevabı (parametre kaçıncı önizleme olduğu, 1'den;
        /// sayaç <c>_sync</c> altında). Dolu dönerse o cevap gider (ör. 409 <c>customer-not-synced</c>, havuz kipinin
        /// <c>personPool</c>'lu 200'ü); null → normal yol (<see cref="PreviewBalance"/> / <see cref="RowBalances"/>). Fonksiyon
        /// fırlatırsa istek ağ hatasıyla düşer.</summary>
        public Func<int, HttpResponseMessage?>? PreviewResponse { get; set; }
        private int _previewCount;

        /// <summary>R4-01: apply cevabından önce beklenir. Parametre kaçıncı
        /// apply çağrısı olduğudur (1'den başlar) — tek bir cevabı yolda
        /// bekletip gecikmiş cevap senaryosunu kurmak için.</summary>
        public Func<int, Task>? OnApplyAsync { get; set; }
        private int _applyCount;

        /// <summary>W3-11: apply'ın çağrı başına cevabı (parametre kaçıncı apply olduğu, 1'den). Dolu dönerse o cevap
        /// gider ve hiçbir deftere işlenmez (sunucu reddetti); null → normal yol. Bkz. <see cref="ApplyStale"/>,
        /// <see cref="ScopeHasDeduction"/>.</summary>
        public Func<int, HttpResponseMessage?>? ApplyResponse { get; set; }

        /// <summary>§6.6: kapsam kilidi 5 sn'de alınamadı — 409 <c>stale</c>, hiçbir şey yazılmadı.</summary>
        public static HttpResponseMessage ApplyStale() => Problem("stale");

        /// <summary>§6.6: kapsamda geri alınmamış düşüm var — 409 <c>scope-has-deduction</c> ek üyeleriyle (gerçek
        /// sunucunun ProblemDetails uzantıları).</summary>
        public static HttpResponseMessage ScopeHasDeduction(Guid transactionId, decimal appliedAmount, decimal productTotal)
            => new((HttpStatusCode)409)
            {
                Content = new StringContent(
                    $$"""
                    {"title":"scope-has-deduction","status":409,"transactionId":"{{transactionId}}",
                     "appliedAmount":{{appliedAmount.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                     "productTotal":{{productTotal.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}
                    """,
                    Encoding.UTF8, "application/problem+json"),
            };

        /// <summary>true ise apply cevabındaki appliedAmount = min(istenen
        /// tutar, PreviewBalance) — gerçek sunucu gibi. Varsayılan false:
        /// eski testler appliedAmount olarak doğrudan PreviewBalance bekliyor
        /// (hepsinde bakiye satış tutarından küçük, yani fark etmiyor).</summary>
        public bool CapAppliedToRequest { get; set; }

        /// <summary>true ise lisans listesi ucu ağ hatası fırlatır: anahtar VAR
        /// ama sunucuya ulaşılamıyor (VPS kapalı / internet yok). Anahtarın hiç
        /// olmadığı durumdan farklıdır — ayrımı A10 testleri sınar.</summary>
        public bool ThrowTimeoutOnLicenses { get; set; }

        /// <summary>Gelen her isteğin yolu, geliş sırasıyla (W3-06: mod Off'ta kira ucuna istek gitmediği).</summary>
        public List<string> RequestPaths { get { lock (_sync) return _requestPaths.ToList(); } }
        private readonly List<string> _requestPaths = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (_sync) _requestPaths.Add(path);

            if (path == "/api/v1/me/licenses")
            {
                if (ThrowTimeoutOnLicenses) throw new TaskCanceledException("stub timeout");
                return Json($$"""
                    [{"licenseKey":"{{LicenseKey}}","skuCode":"STD",
                      "expiresAt":"2030-01-01T00:00:00+00:00","revokedAt":null,
                      "id":"{{LicenseId}}"}]
                    """);
            }

            if (path.EndsWith("/whatsapp/send", StringComparison.Ordinal))
            {
                if (ThrowTimeoutOnSend) throw new OperationCanceledException("timeout");
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (_sync) SentBodies.Add(body);
                return Json(SendResponseJson, SendStatusCode);
            }

            if (path.EndsWith("/customer-balance/scope", StringComparison.Ordinal))
            {
                lock (_sync) ScopeQueries.Add(request.RequestUri!.Query);
                if (ThrowOnScope) throw new TaskCanceledException("stub timeout");
                var scopeJson = ScopeResponseFor is { } perCustomer
                    ? perCustomer(WpfCustomerIdOf(request))
                    : ScopeResponseJson;
                return scopeJson is null
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : Json(scopeJson);
            }

            if (path.EndsWith("/customer-balance/preview", StringComparison.Ordinal))
            {
                var previewed = WpfCustomerIdOf(request);
                // W-havuz: tekrarlı parametre GetValues ile okunur — indeksleyici (["memberIds"]) değerleri virgülle birleştirir.
                var memberIds = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query).GetValues("memberIds");
                lock (_sync)
                {
                    PreviewCustomerIds.Add(previewed);
                    _previewMemberIds.Add(memberIds?.Select(v => Guid.Parse(v)).ToList() ?? new List<Guid>());
                }
                if (OnPreviewAsync is not null) await OnPreviewAsync();
                int onizlemeSira;
                lock (_sync) onizlemeSira = ++_previewCount;
                // W-havuz: senaryolu cevap (409 customer-not-synced, client-update-required, havuzun 200'ü, ağ hatası).
                if (PreviewResponse?.Invoke(onizlemeSira) is { } scriptedPreview) return scriptedPreview;
                decimal balance;
                lock (_sync)
                    balance = RowBalances is { } rows ? rows.GetValueOrDefault(CanonicalOf(previewed)) : PreviewBalance;
                return Json($$"""
                    {"wpfCustomerId":"{{Guid.Empty}}","balance":{{balance.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                     "updatedAt":"2030-01-01T00:00:00+00:00"}
                    """);
            }

            if (path.EndsWith("/customer-balance/apply", StringComparison.Ordinal))
            {
                // Gövde ÖNCE kaydedilir — zaman aşımı simülasyonunda bile istek tele çıktı sayılır.
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                int sira;
                lock (_sync)
                {
                    AppliedBalanceBodies.Add(body);
                    sira = ++_applyCount;
                }
                if (OnApplyAsync is not null) await OnApplyAsync(sira);
                // W3-11: senaryolu ret (stale, scope-has-deduction) — sunucu hiçbir şey yazmadı, defterlere işlenmez.
                if (ApplyResponse?.Invoke(sira) is { } scripted) return scripted;
                decimal applied;
                if (RowBalances is { } rowBalances && ApplyProblemTitle is null)
                {
                    // Satır başına defter (gerçek sunucu): anahtar biliniyorsa tarihsel sonuç (replay —
                    // ikinci düşüm yok), yoksa asıl kaydın bakiyesinden min(istenen, bakiye).
                    var rowKey = IdempotencyKeyOf(body)!.Value;
                    lock (_sync)
                    {
                        if (_rowLedger.TryGetValue(rowKey, out var prior)) applied = prior.Amount;
                        else
                        {
                            var row = CanonicalOf(WpfCustomerIdOf(body));
                            var balance = rowBalances.GetValueOrDefault(row);
                            if (balance <= 0m) return Problem("no-balance");
                            applied = Math.Min(balance, AppliedAmountRequested(body));
                            rowBalances[row] = balance - applied;
                            _rowLedger[rowKey] = (row, applied, false);
                        }
                    }
                }
                else
                {
                    applied = CapAppliedToRequest
                        ? Math.Min(PreviewBalance, AppliedAmountRequested(body))
                        : PreviewBalance;
                }
                // Zaman aşımında bile deftere işlenir — istek tele çıktı, sunucu
                // işlemiş olabilir. 409 (problem) ise sunucu REDDETTİ: işlenmez.
                if (ApplyProblemTitle is null && IdempotencyKeyOf(body) is { } key)
                    lock (_sync) _appliedByKey[key] = applied;
                if (ThrowTimeoutOnApply) throw new TaskCanceledException("stub timeout");
                if (ApplyProblemTitle is not null) return Problem(ApplyProblemTitle);
                // Gerçek sunucu paritesi: dönen işlem kimliği = idempotency anahtarı.
                return Json($$"""
                    {"transactionId":"{{IdempotencyKeyOf(body) ?? Guid.NewGuid()}}","appliedAmount":{{applied.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                     "remainingBalance":0}
                    """);
            }

            // R6-02: GET /customer-balance/transactions/{id} — durum ucu
            if (request.Method == HttpMethod.Get
                && path.Contains("/customer-balance/transactions/", StringComparison.Ordinal)
                && !path.EndsWith("/reverse", StringComparison.Ordinal))
            {
                var transactionId = Guid.Parse(path.Split('/')[^1]);
                lock (_sync) TxStatusQueries.Add(transactionId);
                if (OnTxStatusAsync is not null) await OnTxStatusAsync();
                if (ThrowOnTxStatus) throw new TaskCanceledException("stub timeout");
                if (TxStatusBare404) return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (TxStatusResponseJson is not null) return Json(TxStatusResponseJson);
                lock (_sync)
                {
                    if (!_appliedByKey.TryGetValue(transactionId, out var appliedAmount))
                        // Gerçek sunucu paritesi (R9-F03): "işlem yok" 404'ü
                        // problem+json + transaction-not-found başlığı taşır.
                        return Problem("transaction-not-found", HttpStatusCode.NotFound);
                    var reversed = ReverseCalls.Contains(transactionId) ? "true" : "false";
                    return Json($$"""
                        {"transactionId":"{{transactionId}}","appliedAmount":{{appliedAmount.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                         "reversed":{{reversed}}}
                        """);
                }
            }

            // /customer-balance/transactions/{id}/reverse
            if (path.Contains("/customer-balance/transactions/", StringComparison.Ordinal)
                && path.EndsWith("/reverse", StringComparison.Ordinal))
            {
                // URL'den Guid'i ayıkla: .../transactions/{guid}/reverse
                var segments = path.Split('/');
                var guidSegment = segments[^2]; // "reverse"'den önceki segment
                var transactionId = Guid.Parse(guidSegment);
                lock (_sync) ReverseCalls.Add(transactionId);
                OnReverse?.Invoke(transactionId);
                if (ThrowTimeoutOnReverse) throw new TaskCanceledException("stub timeout");
                if (ReverseProblemTitle is not null) return Problem(ReverseProblemTitle);
                // Satır başına defter: iade düşümün YAPILDIĞI asıl kayda döner (bir kez).
                lock (_sync)
                    if (RowBalances is { } rowBalances
                        && _rowLedger.TryGetValue(transactionId, out var entry) && !entry.Reversed)
                    {
                        rowBalances[entry.Row] = rowBalances.GetValueOrDefault(entry.Row) + entry.Amount;
                        _rowLedger[transactionId] = entry with { Reversed = true };
                    }
                return Json("{}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        /// <summary>Kişi düzeyindeki R4-03: kapsam ucunun müşteri başına cevabı (WpfCustomerId →
        /// gövde; null → 204). Doluysa <see cref="ScopeResponseJson"/>'ın yerine geçer.</summary>
        public Func<Guid, string?>? ScopeResponseFor { get; set; }

        /// <summary>Satır başına bakiye (asıl kayıt → bakiye) — gerçek sunucu gibi (controller:84-88,
        /// 271-273). Doluysa önizleme, düşüm ve geri alma bu defterle çalışır ve
        /// <see cref="PreviewBalance"/>/<see cref="CapAppliedToRequest"/> kullanılmaz: düşüm asıl
        /// kaydın bakiyesinden min(istenen, bakiye), replay tarihsel sonucu döner, iade düşümün yapıldığı
        /// asıl kayda gider. Tek genel bakiye satırlar arası iadeyi göremezdi.</summary>
        public Dictionary<Guid, decimal>? RowBalances { get; set; }

        /// <summary>Sunucunun kopya → asıl kayıt çözümü (A5b). Varsayılan: her Id kendi asıl kaydı.</summary>
        public Func<Guid, Guid> CanonicalOf { get; set; } = id => id;

        private readonly Dictionary<Guid, (Guid Row, decimal Amount, bool Reversed)> _rowLedger = new();

        /// <summary>Önizleme ucuna sorulan WpfCustomerId'ler (sahip anahtarı testleri).</summary>
        public List<Guid> PreviewCustomerIds { get; } = new();

        /// <summary>W-havuz: her önizlemenin tekrarlı memberIds değerleri, geliş sırasıyla (parametre yoksa boş liste) —
        /// kilit altında alınmış anlık görüntü (<see cref="AppliedMemberIds"/> gibi).</summary>
        public IReadOnlyList<IReadOnlyList<Guid>> PreviewMemberIds { get { lock (_sync) return _previewMemberIds.ToList(); } }
        private readonly List<IReadOnlyList<Guid>> _previewMemberIds = new();

        /// <summary>Apply gövdelerinin WpfCustomerId'leri, gönderim sırasıyla.</summary>
        public IReadOnlyList<Guid> AppliedCustomerIds
        {
            get { lock (_sync) return AppliedBalanceBodies.Select(WpfCustomerIdOf).ToList(); }
        }

        /// <summary>W-havuz: apply gövdelerinin memberIds alanı, gönderim sırasıyla (alan yok ya da null → null).</summary>
        public IReadOnlyList<IReadOnlyList<Guid>?> AppliedMemberIds
        {
            get { lock (_sync) return AppliedBalanceBodies.Select(MemberIdsOfBody).ToList(); }
        }

        private static Guid WpfCustomerIdOf(HttpRequestMessage request)
            => Guid.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["wpfCustomerId"]!);

        public static Guid WpfCustomerIdOf(string applyBody)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(applyBody);
            return doc.RootElement.GetProperty("wpfCustomerId").GetGuid();
        }

        /// <summary>W-havuz: apply gövdesinin <c>memberIds</c> alanı — ham JSON adı, sunucunun bağladığı ad
        /// (<c>LicensesCustomerBalanceApplyController.ApplyRequest.MemberIds</c>). Alan yoksa ya da null ise null.</summary>
        public static IReadOnlyList<Guid>? MemberIdsOfBody(string applyBody)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(applyBody);
            return doc.RootElement.TryGetProperty("memberIds", out var el)
                   && el.ValueKind == System.Text.Json.JsonValueKind.Array
                ? el.EnumerateArray().Select(e => e.GetGuid()).ToList()
                : null;
        }

        private static decimal AppliedAmountRequested(string body)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("amount").GetDecimal();
        }

        private static Guid? IdempotencyKeyOf(string body)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("idempotencyKey", out var el)
                   && el.ValueKind == System.Text.Json.JsonValueKind.String
                ? el.GetGuid()
                : null;
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };

        /// <summary>Sunucunun problem+json reddi (<c>title</c> = <c>ValidationException.Code</c>). Varsayılan 409.</summary>
        public static HttpResponseMessage Problem(
            string title, HttpStatusCode status = (HttpStatusCode)409) => new(status)
        {
            Content = new StringContent(
                $"{{\"title\":\"{title}\",\"status\":{(int)status}}}",
                Encoding.UTF8, "application/problem+json"),
        };
    }

    private sealed class FixedLicenseProvider : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey => WhatsAppStubHandler.LicenseKey;
    }

    /// <param name="jobs">Varsayılan fake depo yerine başka bir depo — A9
    /// yarışın hakemini GERÇEK <see cref="PaymentJobRepository"/> yapıyor.</param>
    /// <param name="customers">Bölüm C (U12): akış girişinde Id'yi çözen depo.</param>
    /// <param name="busy">Bölüm C (U13): senkron deposuyla paylaşılan meşgul müşteri kümesi.</param>
    private (PaymentRequestService Sut, WhatsAppStubHandler Handler) MakeCloudSut(
        SettingsStore store, FakeUrlLauncher launcher,
        ICurrentLicenseProvider? licenseProvider = null, IPaymentJobStore? jobs = null,
        CustomerRepository? customers = null, CustomerBusySet? busy = null)
    {
        var handler = new WhatsAppStubHandler();
        var sut = SutOn(handler, store, launcher, licenseProvider, jobs, customers, busy);
        return (sut, handler);
    }

    /// <summary>Verilen sahte sunucu üstünde bir servis örneği. Kişi kilidinin bekleme süresi
    /// kısaltılır: kilide takılan bir test 20 sn asılı kalmasın, hızla düşsün.</summary>
    /// <param name="shipping">Kargo ayarı sağlayıcısı; verilmezse ayar dosyası (mod Off).</param>
    /// <param name="offRecords">Mod Off'taki kirasız ödeme kaydı (W3-06); verilmezse kayıt yok.</param>
    /// <param name="log">Servisin günlüğü (W-havuz: "günlükte yalnız Id" denetimi); verilmezse günlük yok.</param>
    private PaymentRequestService SutOn(
        WhatsAppStubHandler handler, SettingsStore store, FakeUrlLauncher launcher,
        ICurrentLicenseProvider? licenseProvider = null, IPaymentJobStore? jobs = null,
        CustomerRepository? customers = null, CustomerBusySet? busy = null,
        IShippingSettingsProvider? shipping = null, PaymentOffRecordWriter? offRecords = null,
        Microsoft.Extensions.Logging.ILogger<PaymentRequestService>? log = null)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://stub") };
        var api = new LicenseApiClient(http, new LicenseTokenStore());
        return new PaymentRequestService(store, new WhatsAppMessageBuilder(), launcher,
            api, licenseProvider ?? new FixedLicenseProvider(), jobs ?? _jobs, shipping ?? LocalShipping.Of(store),
            log: log, customers: customers, busy: busy, offRecords: offRecords)
        {
            PersonGateTimeout = TimeSpan.FromSeconds(5),
        };
    }

    /// <summary>
    /// Aynı depo ve aynı sahte sunucu üstünde İKİNCİ bir servis örneği — kendi kişi kilidiyle.
    ///
    /// <para>Kişi kilidi (<see cref="PaymentPersonGate"/>) aynı örnekte aynı kişinin iki akışını
    /// sıraya sokar; o yüzden aynı kişinin iç içe geçen iki akışı tek örnekte artık kurulamaz.
    /// Yarış testleri kilidin ARKASINDAKİ katmanı sınar: deponun koşullu yazımları (R4-01, R6-03,
    /// R10-F01) kilitsiz iki akışta da tek düşüm ve doğru mesaj üretmeli — kilit ikinci bir güvence,
    /// tek güvence değil.</para>
    /// </summary>
    private PaymentRequestService IkinciSut(WhatsAppStubHandler handler, IPaymentJobStore jobs)
        => SutOn(handler, _store, _launcher, jobs: jobs);

    /// <summary>Operatörün her soruya (tekrar gönderme, birleştirme) "Evet" dediği istek — VM'lerin
    /// yolu (<see cref="PaymentResultPresenter.RequestConfirmedAsync"/>). Sorulan sorular
    /// <paramref name="dialogs"/>'ın <c>Confirmations</c> listesindedir.</summary>
    private static async Task<PaymentRequestResult> EvetAsync(
        PaymentRequestService sut, Customer customer, decimal productTotal, string scopeKey,
        FakeDialogService? dialogs = null)
    {
        dialogs ??= new FakeDialogService();
        dialogs.ConfirmResult = _ => true;
        return (await PaymentResultPresenter.RequestConfirmedAsync(dialogs, tokens =>
            sut.RequestPaymentAsync(customer, _ => productTotal, T, scopeKey, tokens))).Result;
    }

    /// <summary>Cloud API açık, sade şablonlu bir ayar dosyası yazar.
    /// (Dosya hiç yazılmazsa SettingsStore varsayılanı döner → UseCloudApi false.)</summary>
    /// <param name="configure">Şablon yolunu (IBAN/hesap sahibi/şablon adı)
    /// değiştiren testler için. Varsayılan ayarlarda IBAN boş olduğundan
    /// şablon gövdeye HİÇ eklenmez — eski testlerin beklentisi budur.</param>
    private void EnableCloudApi(Action<AppSettings>? configure = null)
    {
        var settings = new AppSettings();
        settings.Payment.WhatsAppMessageTemplate = "Ödeme: {tutar} TL";
        settings.Payment.UseCloudApi = true;
        configure?.Invoke(settings);
        _store.Save(settings);
    }

    /// <summary>Şablon yolunun açılması için gereken asgari ayar: ödeme
    /// bilgileri + yayıncının Ayarlar ekranında seçtiği şablon ve yuva
    /// eşlemesi. Eşleme artık kodda sabit değil, bu yüzden test de kurmak
    /// zorunda.</summary>
    private static void WithPaymentDetails(AppSettings s)
    {
        s.Payment.Iban = "TR12 0006 4000 0011";
        s.Payment.AccountHolder = "Burak S";
        s.Payment.CloudTemplateName = "odeme_hatirlatma";
        s.Payment.CloudTemplateLanguage = "tr";
        s.Payment.CloudTemplateParams = new List<string>
            { "ad", "tarih", "urun_toplami", "kargo", "tutar", "iban", "hesap_sahibi" };
    }

    public void Dispose()
    {
        if (File.Exists(_settingsPath)) File.Delete(_settingsPath);
    }

    /// <summary><paramref name="id"/> yalnızca bakiye yolu için anlamlı: servis
    /// Customer.Id'yi "N" formatında Guid olarak ayrıştırabilirse bakiye uçlarını
    /// çağırıyor, aksi halde (varsayılan "c1") o yolu tümden atlıyor.</summary>
    private static Customer MakeCustomer(
        string? phone, bool recipientPaysActive = false, string id = "c1") =>
        new(id, "twitch", "alice", "Alice", null, 100, 100,
            false, null, null, 0, 0m, null, null, phone,
            RecipientPaysActive: recipientPaysActive);

    [Fact]
    public void OpenWhatsApp_PhoneNull_ReturnsPhoneRequired()
    {
        var sut = MakeSut(_store, _launcher);
        var result = sut.OpenWhatsApp(MakeCustomer(null), 100m, new DateTime(2026, 4, 30));
        result.Should().Be(PaymentRequestResult.PhoneRequired);
        _launcher.LaunchedUrls.Should().BeEmpty();
    }

    [Fact]
    public void OpenWhatsApp_PhoneInvalid_ReturnsPhoneRequired()
    {
        var sut = MakeSut(_store, _launcher);
        var result = sut.OpenWhatsApp(MakeCustomer("not-a-phone"), 100m, new DateTime(2026, 4, 30));
        result.Should().Be(PaymentRequestResult.PhoneRequired);
        _launcher.LaunchedUrls.Should().BeEmpty();
    }

    [Fact]
    public void OpenWhatsApp_ValidPhone_LaunchesWaMeUrl()
    {
        var settings = new AppSettings();
        settings.Payment.WhatsAppMessageTemplate = "Pay {tutar}";
        settings.Payment.Iban = "TR12";
        _store.Save(settings);

        var sut = MakeSut(_store, _launcher);
        var result = sut.OpenWhatsApp(MakeCustomer(Telefon), 100m, new DateTime(2026, 4, 30));

        result.Should().Be(PaymentRequestResult.Opened);
        _launcher.LaunchedUrls.Should().HaveCount(1);
        _launcher.LaunchedUrls[0].Should().StartWith($"https://wa.me/{Telefon[1..]}?text=");
        _launcher.LaunchedUrls[0].Should().Contain("Pay%20100%2C00");
    }

    [Fact]
    public void OpenWhatsApp_LauncherThrows_ReturnsLaunchFailed()
    {
        _launcher.ThrowOnLaunch = new InvalidOperationException("no handler");
        var sut = MakeSut(_store, _launcher);
        var result = sut.OpenWhatsApp(MakeCustomer(Telefon), 100m, new DateTime(2026, 4, 30));
        result.Should().Be(PaymentRequestResult.LaunchFailed);
    }

    // ── Kargo entegrasyon (2026-05-12) ──────────────────────────────────

    [Fact]
    public void ComputeShipping_recipient_pays_active_overrides_threshold()
    {
        var settings = new AppSettings();
        settings.Shipping.FreeShippingThreshold = 5000m;
        settings.Shipping.ShippingFee = 150m;

        var customer = MakeCustomer(Telefon, recipientPaysActive: true);
        var (total, fee, note) = PaymentRequestService.ComputeShipping(customer, 3000m, settings.Shipping);

        total.Should().Be(3000m, "alıcı ödemeli — total değişmez");
        fee.Should().BeNull();
        note.Should().Be("Kargo: alıcı ödemeli");
    }

    [Fact]
    public void ComputeShipping_feature_off_returns_empty_note()
    {
        var settings = new AppSettings();   // Shipping defaults null

        var customer = MakeCustomer(Telefon);
        var (total, fee, note) = PaymentRequestService.ComputeShipping(customer, 3000m, settings.Shipping);

        total.Should().Be(3000m);
        fee.Should().BeNull();
        note.Should().BeEmpty();
    }

    [Fact]
    public void ComputeShipping_above_threshold_is_free()
    {
        var settings = new AppSettings();
        settings.Shipping.FreeShippingThreshold = 5000m;
        settings.Shipping.ShippingFee = 150m;

        var customer = MakeCustomer(Telefon);
        var (total, fee, note) = PaymentRequestService.ComputeShipping(customer, 6000m, settings.Shipping);

        total.Should().Be(6000m);
        fee.Should().BeNull();
        note.Should().Be("Ücretsiz kargo");
    }

    [Fact]
    public void ComputeShipping_below_threshold_adds_fee()
    {
        var settings = new AppSettings();
        settings.Shipping.FreeShippingThreshold = 5000m;
        settings.Shipping.ShippingFee = 150m;

        var customer = MakeCustomer(Telefon);
        var (total, fee, note) = PaymentRequestService.ComputeShipping(customer, 3000m, settings.Shipping);

        total.Should().Be(3150m);
        fee.Should().Be(150m);
        note.Should().Be("Kargo: 150,00 TL");
    }

    [Fact]
    public void ComputeShipping_exactly_at_threshold_is_free_one_kurus_below_adds_fee()
    {
        var shipping = new ShippingSettings { FreeShippingThreshold = 5000m, ShippingFee = 149.9m };
        var customer = MakeCustomer(Telefon);

        PaymentRequestService.ComputeShipping(customer, 5000m, shipping)
            .Should().Be((5000m, (decimal?)null, "Ücretsiz kargo"));
        PaymentRequestService.ComputeShipping(customer, 4999.99m, shipping)
            .Should().Be((5149.89m, (decimal?)149.9m, "Kargo: 149,90 TL"));
    }

    [Fact]
    public void ComputeShipping_recipient_pays_note_precedes_feature_off_and_free_shipping()
    {
        var customer = MakeCustomer(Telefon, recipientPaysActive: true);

        PaymentRequestService.ComputeShipping(customer, 3000m, new ShippingSettings())
            .Should().Be((3000m, (decimal?)null, "Kargo: alıcı ödemeli"));
        PaymentRequestService.ComputeShipping(
                customer, 6000m, new ShippingSettings { FreeShippingThreshold = 5000m, ShippingFee = 150m })
            .Should().Be((6000m, (decimal?)null, "Kargo: alıcı ödemeli"));
    }

    [Theory]
    [InlineData(5000, null)]
    [InlineData(null, 150)]
    [InlineData(0, 150)]
    [InlineData(5000, 0)]
    public void ComputeShipping_half_configured_is_feature_off(int? threshold, int? fee)
    {
        var shipping = new ShippingSettings { FreeShippingThreshold = threshold, ShippingFee = fee };

        PaymentRequestService.ComputeShipping(MakeCustomer(Telefon), 3000m, shipping)
            .Should().Be((3000m, (decimal?)null, ""));
    }

    /// <summary>
    /// Spec 2026-10-13 §6.2 (Y4): mesajın kargosu <see cref="IShippingSettingsProvider"/>'dan — mod On'da lisans geneli
    /// ayar, mod Off'ta yerel ayar. Aynı kurulum: yerel 500/60, lisans geneli 1000/80, ürün 600. İki yol da (yalın
    /// <c>OpenWhatsApp</c> ve kişi düzeyindeki istek akışı) aynı kaynağı okur.
    /// </summary>
    [Theory]
    [InlineData(0, "600")]   // yerel eşik 500: eşik üstü, ücretsiz kargo
    [InlineData(1, "680")]   // lisans geneli eşik 1000: 600 + 80
    public async Task Mesajin_kargosu_mod_On_da_lisans_geneli_ayardan_mod_Off_ta_yerel_ayardan(int mode, string total)
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var live = new AppSettings();
        live.Shipping.FreeShippingThreshold = 500m;
        live.Shipping.ShippingFee = 60m;
        live.Payment.WhatsAppMessageTemplate = "Toplam: {tutar}";
        _store.Save(live);
        var state = new SalesSyncStateRepository(db);
        state.SaveServerState(3, 1000m, 80m, scrubOrderText: false);
        using (var conn = db.Open())
            Dapper.SqlMapper.Execute(conn, "UPDATE SalesSyncState SET Mode = @mode WHERE Id = 1", new { mode });
        var http = new HttpClient(new StubHandler()) { BaseAddress = new Uri("https://stub") };
        var sut = new PaymentRequestService(_store, new WhatsAppMessageBuilder(), _launcher,
            new LicenseApiClient(http, new LicenseTokenStore()), new StubLicenseProvider(), _jobs,
            new ShippingSettingsProvider(state, live));

        sut.OpenWhatsApp(MakeCustomer(Telefon), 600m, new DateTime(2026, 10, 13))
            .Should().Be(PaymentRequestResult.Opened);
        (await sut.OpenWhatsAppAsync(MakeCustomer(Telefon), 600m, new DateTime(2026, 10, 13), "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        _launcher.LaunchedUrls.Should().HaveCount(2)
            .And.OnlyContain(url => url.Contains($"Toplam%3A%20{total}%2C00"));
    }

    [Fact]
    public void OpenWhatsApp_template_with_kargo_placeholders_renders_correctly()
    {
        var settings = new AppSettings();
        settings.Shipping.FreeShippingThreshold = 5000m;
        settings.Shipping.ShippingFee = 150m;
        settings.Payment.WhatsAppMessageTemplate =
            "Toplam: {tutar} Urun: {urun_toplami} {kargo}";
        _store.Save(settings);

        var sut = MakeSut(_store, _launcher);
        var result = sut.OpenWhatsApp(MakeCustomer(Telefon), 3000m, new DateTime(2026, 4, 30));

        result.Should().Be(PaymentRequestResult.Opened);
        _launcher.LaunchedUrls.Should().HaveCount(1);
        var url = _launcher.LaunchedUrls[0];
        url.Should().Contain("Toplam%3A%203.150%2C00");
        url.Should().Contain("Urun%3A%203.000%2C00");
        url.Should().Contain("Kargo%3A%20150%2C00%20TL");
    }

    // ── PR-E: ShippingWon kazandın WhatsApp ──────────────────────────────

    [Fact]
    public void OpenShippingWonWhatsApp_PhoneNull_ReturnsPhoneRequired()
    {
        var sut = MakeSut(_store, _launcher);
        var result = sut.OpenShippingWonWhatsApp(MakeCustomer(null), 5300m);
        result.Should().Be(PaymentRequestResult.PhoneRequired);
        _launcher.LaunchedUrls.Should().BeEmpty();
    }

    [Fact]
    public void OpenShippingWonWhatsApp_EmptyTemplate_ReturnsOpenedSilently()
    {
        // Template boş bırakılırsa mesaj atılmaz — sessiz çıkış.
        var settings = new AppSettings();
        settings.Payment.ShippingWonTemplate = "";
        _store.Save(settings);

        var sut = MakeSut(_store, _launcher);
        var result = sut.OpenShippingWonWhatsApp(MakeCustomer(Telefon), 5300m);
        result.Should().Be(PaymentRequestResult.Opened);
        _launcher.LaunchedUrls.Should().BeEmpty();
    }

    [Fact]
    public void OpenShippingWonWhatsApp_ValidPhone_LaunchesWaMeUrlWithCumulativeAmount()
    {
        var settings = new AppSettings();
        settings.Payment.ShippingWonTemplate = "Tebrikler {ad}, {kumulatif_tutar} TL aldın!";
        _store.Save(settings);

        var sut = MakeSut(_store, _launcher);
        var result = sut.OpenShippingWonWhatsApp(MakeCustomer(Telefon), 5300m);

        result.Should().Be(PaymentRequestResult.Opened);
        _launcher.LaunchedUrls.Should().HaveCount(1);
        _launcher.LaunchedUrls[0].Should().StartWith($"https://wa.me/{Telefon[1..]}?text=");
        _launcher.LaunchedUrls[0].Should().Contain("Tebrikler%20Alice");
        _launcher.LaunchedUrls[0].Should().Contain("5.300%2C00%20TL");
    }

    // ── Müşteriye giden ad: {ad} (ortak sözleşme 2026-12-19) ─────────────

    /// <summary>Kalıba uyan YouTube kanal kimliği: "UC" + 22 karakter (son dördü verilebilir).</summary>
    private static string ChannelId(string tail = "a1B2") => "UC" + new string('x', 22 - tail.Length) + tail;

    private static Customer YouTubeCustomer(string channelId, string? displayName, string? fullName, string? phone = null) =>
        MakeCustomer(phone) with { Platform = "youtube", Username = channelId, DisplayName = displayName, FullName = fullName };

    [Theory]
    [InlineData("instagram", "ornek.hesap", "Takma Ad", "Takma Ad")]   // görünen ad: Ad Soyad öne ALINMAZ
    [InlineData("tiktok", "ornek.hesap", "Takma Ad", "Takma Ad")]
    [InlineData("instagram", "ornek.hesap", null, "ornek.hesap")]      // görünen ad yoksa kullanıcı adı
    [InlineData("youtube", "ornekkanal", "Takma Ad", "Takma Ad")]      // kanal kimliğiyle kayıtlı olmayan YouTube
    public void MessageNameOf_is_unchanged_for_customers_without_a_channel_id(
        string platform, string username, string? displayName, string expected)
    {
        // Öbür platformların müşterisine giden ad bu işten önceki gibidir: "görünen ad, yoksa kullanıcı adı".
        // Kayıt formundaki Ad Soyad bilinse de sıra değişmez.
        var customer = MakeCustomer(null) with
        {
            Platform = platform, Username = username, DisplayName = displayName, FullName = "Örnek Müşteri",
        };

        PaymentRequestService.MessageNameOf(customer).Should().Be(customer.DisplayName ?? customer.Username).And.Be(expected);
    }

    [Fact]
    public void OpenShippingWonWhatsApp_sends_an_instagram_customer_the_same_text_as_before()
    {
        var settings = new AppSettings();
        settings.Payment.ShippingWonTemplate = "Tebrikler {ad}, {kumulatif_tutar} TL aldın!";
        _store.Save(settings);
        var customer = MakeCustomer(Telefon) with
        {
            Platform = "instagram", Username = "ornek.hesap", DisplayName = "Takma Ad", FullName = "Örnek Müşteri",
        };

        MakeSut(_store, _launcher).OpenShippingWonWhatsApp(customer, 5300m).Should().Be(PaymentRequestResult.Opened);

        _launcher.LaunchedUrls.Should().ContainSingle().Which.Should()
            .Be($"https://wa.me/{Telefon[1..]}?text="
                + Uri.EscapeDataString("Tebrikler Takma Ad, 5.300,00 TL aldın!"));
    }

    [Fact]
    public void MessageNameOf_sends_the_handle_of_a_channel_id_customer_even_when_the_full_name_is_known()
    {
        var id = ChannelId("Zq_7");

        PaymentRequestService.MessageNameOf(YouTubeCustomer(id, "@ornekkanal", "Örnek Müşteri")).Should().Be("@ornekkanal");
        PaymentRequestService.MessageNameOf(YouTubeCustomer(id, "@ornekkanal", null)).Should().Be("@ornekkanal");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]     // boş ad gitmez: "??" boş dizeyi kaçırıyordu
    [InlineData("  ")]
    public void MessageNameOf_never_sends_a_channel_id_or_an_empty_name(string? displayName)
    {
        var id = ChannelId("Zq_7");

        // Düşüş kanal kimliği olacaksa ortak kuralın basamakları: Ad Soyad, o da yoksa yer tutucu.
        PaymentRequestService.MessageNameOf(YouTubeCustomer(id, displayName, "Örnek Müşteri")).Should().Be("Örnek Müşteri");
        PaymentRequestService.MessageNameOf(YouTubeCustomer(id, displayName, null)).Should().Be("YouTube …Zq_7");
        // Görünen adı kanal kimliğinin kendisi olan satır da kimliği göndermez.
        PaymentRequestService.MessageNameOf(YouTubeCustomer(id, id, null)).Should().Be("YouTube …Zq_7");
        // Öbür platformda görünen ad boşsa kullanıcı adı gider, boş ad değil.
        PaymentRequestService.MessageNameOf(MakeCustomer(null) with { DisplayName = displayName }).Should().Be("alice");
    }

    [Fact]
    public void OpenShippingWonWhatsApp_never_puts_the_youtube_channel_id_into_the_message()
    {
        var settings = new AppSettings();
        settings.Payment.ShippingWonTemplate = "Tebrikler {ad}, {kumulatif_tutar} TL aldın!";
        _store.Save(settings);
        var id = ChannelId("Zq_7");

        var sut = MakeSut(_store, _launcher);
        sut.OpenShippingWonWhatsApp(YouTubeCustomer(id, displayName: "", fullName: null, Telefon), 5300m)
            .Should().Be(PaymentRequestResult.Opened);
        sut.OpenShippingWonWhatsApp(YouTubeCustomer(id, displayName: "", fullName: "Örnek Müşteri", Telefon), 5300m)
            .Should().Be(PaymentRequestResult.Opened);

        _launcher.LaunchedUrls.Should().HaveCount(2);
        _launcher.LaunchedUrls.Should().OnlyContain(url => !url.Contains(id));
        _launcher.LaunchedUrls[0].Should().Contain(Uri.EscapeDataString("Tebrikler YouTube …Zq_7,"));
        _launcher.LaunchedUrls[1].Should().Contain(Uri.EscapeDataString("Tebrikler Örnek Müşteri,"));
    }

    [Fact]
    public void OpenWhatsApp_greets_a_youtube_customer_by_handle_not_by_channel_id()
    {
        var settings = new AppSettings();
        settings.Payment.WhatsAppMessageTemplate = "Merhaba {ad}, {tutar} TL";
        _store.Save(settings);
        var id = ChannelId();

        var sut = MakeSut(_store, _launcher);
        sut.OpenWhatsApp(YouTubeCustomer(id, "@ornekkanal", null, Telefon), 100m, new DateTime(2026, 4, 30))
            .Should().Be(PaymentRequestResult.Opened);

        _launcher.LaunchedUrls.Should().ContainSingle().Which.Should()
            .Contain(Uri.EscapeDataString("Merhaba @ornekkanal,")).And.NotContain(id);
    }

    // ── WhatsApp Cloud API ile doğrudan gönderim (2026-07-28) ────────────

    [Fact]
    public async Task OpenWhatsAppAsync_CloudApiEnabled_SendsWithoutLaunchingWaMe()
    {
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);

        var result = await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        result.Should().Be(PaymentRequestResult.Sent);
        _launcher.LaunchedUrls.Should().BeEmpty();
        handler.SentBodies.Should().ContainSingle();
        handler.SentBodies[0].Should().Contain("\"origin\":\"wpf-payment\"");
        // "Ödeme: {tutar} TL" → tr-TR "N2" ile "Ödeme: 250,00 TL". System.Text.Json
        // varsayılan encoder'ı ASCII dışını kaçırır: "Ö" → \u00D6.
        handler.SentBodies[0].Should().Contain(@"\u00D6deme: 250,00 TL");
    }

    [Fact]
    public async Task OpenWhatsAppAsync_CloudApiReportsWindowClosed_FallsBackToWaMe()
    {
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.SendResponseJson =
            """{"ok":false,"errorCode":"window_closed","errorMessage":"kapalı","messageId":null}""";

        var result = await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        result.Should().Be(PaymentRequestResult.Opened);
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().StartWith("https://wa.me/");
    }

    [Fact]
    public async Task OpenWhatsAppAsync_CloudApiReturnsServerError_FallsBackToWaMe()
    {
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.SendStatusCode = HttpStatusCode.InternalServerError;

        var result = await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        result.Should().Be(PaymentRequestResult.Opened);
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().StartWith("https://wa.me/");
    }

    [Fact]
    public async Task OpenWhatsAppAsync_CloudApiTimesOut_FallsBackToWaMe()
    {
        // Sözleşme testi (canlı bir hata düzeltmesi DEĞİL): HttpClient zaman
        // aşımında TaskCanceledException fırlatır ve o da
        // OperationCanceledException'dan TÜRER — yani "ex is not
        // OperationCanceledException" filtresi bu tipi yakalamaz. Pratikte
        // LicenseApiClient zaman aşımını bir katman altta
        // LicenseApiNetworkException'a çevirdiği için wa.me geri düşüşü zaten
        // bozuk değildi; buradaki catch derinlemesine savunma. Test, çıplak bir
        // OperationCanceledException fırlatarak (LicenseApiClient'ın soğurmadığı
        // tek şekil) filtrenin token'a bakmasını garantiye alır. ct verilmiyor
        // (default) — prod'daki iki çağrı yeri de böyle, yani
        // ct.IsCancellationRequested false. İleride biri catch'i sadeleştirirse
        // bu test patlamalı.
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.ThrowTimeoutOnSend = true;

        var result = await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        result.Should().Be(PaymentRequestResult.Opened);
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().StartWith("https://wa.me/");
    }

    [Fact]
    public async Task OpenWhatsAppAsync_LicenseUnresolvable_FallsBackToWaMeWithoutSending()
    {
        EnableCloudApi();
        // CurrentLicenseKey null → ResolveLicenseIdAsync null döner, POST hiç atılmaz.
        var (sut, handler) = MakeCloudSut(_store, _launcher, new StubLicenseProvider());

        var result = await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        result.Should().Be(PaymentRequestResult.Opened);
        handler.SentBodies.Should().BeEmpty();
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().StartWith("https://wa.me/");
    }

    [Fact]
    public async Task OpenWhatsAppAsync_CloudApiEnabled_SendsIdempotencyKey()
    {
        // Dayanıklılık katmanı POST'u yeniden denerse gövde aynen tekrar gider;
        // anahtar sunucunun tekrarı elemesi için gövdede olmak zorunda.
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);

        await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        handler.SentBodies.Should().ContainSingle();
        using var body = JsonDocument.Parse(handler.SentBodies[0]);
        var raw = body.RootElement.GetProperty("idempotencyKey").GetString();
        Guid.TryParse(raw, out var key).Should().BeTrue();
        key.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task OpenWhatsAppAsync_BalanceApplied_SendsIdempotencyKey()
    {
        // Bakiye düşümü GERÇEK para: dayanıklılık katmanı bu POST'u da 5xx/ağ
        // hatasında yeniden deniyor. Anahtar gövdede olmazsa aynı tık müşterinin
        // bakiyesini iki kez düşürür ve ledger'a iki satır yazar.
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;

        await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N")),
            250m, new DateTime(2026, 7, 28), "cumulative");

        handler.AppliedBalanceBodies.Should().ContainSingle();
        using var body = JsonDocument.Parse(handler.AppliedBalanceBodies[0]);
        var raw = body.RootElement.GetProperty("idempotencyKey").GetString();
        Guid.TryParse(raw, out var key).Should().BeTrue();
        key.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public void InProgressErrorCode_LiteralIsPinned()
    {
        // Sunucudaki karşılığı LicensesWhatsAppSendController.ErrInProgress —
        // LicenseServer bu projeye referans vermediği için değer DUPLİKE duruyor.
        // İkisi sessizce ayrışırsa WPF in_progress'i tanımaz, wa.me açar ve
        // operatör uçuştaki gönderimin üstüne ikinci bir kopya yollar. Aynı
        // iddia sunucu tarafında da var (LicensesWhatsAppSendTests).
        WhatsAppSendErrorCodes.InProgress.Should().Be("in_progress");
    }

    [Fact]
    public async Task OpenWhatsAppAsync_CloudApiReportsInProgress_ReturnsSendPendingWithoutLaunching()
    {
        // in_progress "sonucu bilmiyorum" demek, "gönderildi" DEĞİL: ilk deneme
        // yarıda kesilmişse (deploy sırasında sunucu yeniden başladı, bağlantı
        // koptu, proxy 502) rezervasyon bilerek pending bırakılır ve müşteriye
        // hiçbir şey gitmemiştir — saniyeler sonraki yeniden-deneme yine de
        // in_progress alır. Burada Sent dönmek operatöre SESSİZ bir yalan söyler,
        // çünkü ViewModel'ler Sent için hiçbir şey göstermiyor. wa.me de
        // açılmıyor: gönderim gerçekten uçuştaysa ikinci faturalı kopya gider.
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.SendResponseJson =
            """{"ok":false,"errorCode":"in_progress","errorMessage":"işleniyor","messageId":null}""";

        var result = await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        result.Should().Be(PaymentRequestResult.SendPending);
        _launcher.LaunchedUrls.Should().BeEmpty();
    }

    // ── Pencere kapalıyken şablona düşme (2026-07-29) ───────────────────

    /// <summary>Gönderim gövdesindeki <c>template</c> alanı; yoksa null.</summary>
    private static JsonElement? SentTemplate(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("template", out var t) && t.ValueKind != JsonValueKind.Null
            ? t.Clone()
            : null;
    }

    [Fact]
    public async Task OpenWhatsAppAsync_PaymentDetailsPresent_SendsTemplateAlongsideText()
    {
        // Prodda 24s pencere çoğunlukla kapalı → gerçek gönderim yolu şablon.
        // Kararı sunucu veriyor, biz her iki gövdeyi de tek istekte yolluyoruz.
        EnableCloudApi(WithPaymentDetails);
        var (sut, handler) = MakeCloudSut(_store, _launcher);

        await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        handler.SentBodies.Should().ContainSingle();
        var template = SentTemplate(handler.SentBodies[0]);
        template.Should().NotBeNull();
        template!.Value.GetProperty("name").GetString().Should().Be("odeme_hatirlatma");
        template.Value.GetProperty("languageCode").GetString().Should().Be("tr");

        // 7 parametre: onaylı gövdedeki {{1}}..{{7}} ile birebir.
        var parameters = template.Value.GetProperty("bodyParams").EnumerateArray()
            .Select(p => p.GetString()).ToList();
        parameters.Should().HaveCount(7);
        parameters[0].Should().Be("Alice");
        parameters[5].Should().Be("TR12 0006 4000 0011");
        parameters[6].Should().Be("Burak S");
        parameters.Should().OnlyContain(
            p => !string.IsNullOrEmpty(p), "Meta boş parametreyi reddediyor");
    }

    [Fact]
    public async Task OpenWhatsAppAsync_MissingIban_OmitsTemplate()
    {
        // IBAN girilmemişse şablon parametrelerinden biri boş kalır; Meta bunu
        // her seferinde reddeder. Denemek yerine hiç göndermiyoruz → sunucu
        // window_closed döner, eski wa.me davranışı sürer.
        EnableCloudApi(s =>
        {
            WithPaymentDetails(s);
            s.Payment.Iban = "";
        });
        var (sut, handler) = MakeCloudSut(_store, _launcher);

        await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        handler.SentBodies.Should().ContainSingle();
        SentTemplate(handler.SentBodies[0]).Should().BeNull();
    }

    [Fact]
    public async Task OpenWhatsAppAsync_NoSlotMapping_OmitsTemplate()
    {
        // Şablon seçili ama hangi yuvaya ne yazılacağı kurulmamış. Tahminle
        // doldurmak yanlış sayıda/sırada parametre demek; Meta reddeder ve her
        // deneme faturalı. Şablonu hiç göndermeyip wa.me'ye düşmek doğru.
        EnableCloudApi(s =>
        {
            WithPaymentDetails(s);
            s.Payment.CloudTemplateParams = new List<string>();
        });
        var (sut, handler) = MakeCloudSut(_store, _launcher);

        await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        handler.SentBodies.Should().ContainSingle();
        SentTemplate(handler.SentBodies[0]).Should().BeNull();
    }

    [Fact]
    public async Task OpenWhatsAppAsync_BlankTemplateName_OmitsTemplate()
    {
        // Ayar boşaltılarak şablon yolu tümden kapatılabiliyor: şablon henüz
        // Meta'da onaylanmadıysa her gönderim hata alırdı.
        EnableCloudApi(s =>
        {
            WithPaymentDetails(s);
            s.Payment.CloudTemplateName = "";
        });
        var (sut, handler) = MakeCloudSut(_store, _launcher);

        await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        handler.SentBodies.Should().ContainSingle();
        SentTemplate(handler.SentBodies[0]).Should().BeNull();
    }

    [Fact]
    public async Task OpenWhatsAppAsync_CloudApiDisabled_LaunchesWaMeAsBefore()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);   // UseCloudApi varsayılan false

        var result = await sut.OpenWhatsAppAsync(
            MakeCustomer(Telefon), 250m, new DateTime(2026, 7, 28), "cumulative");

        result.Should().Be(PaymentRequestResult.Opened);
        handler.SentBodies.Should().BeEmpty();
        _launcher.LaunchedUrls.Should().ContainSingle();
    }

    // ── R2-01..04: ödeme işi yaşam döngüsü ──────────────────────────────────
    //
    // Anahtar diske iner (created→apply_uncertain), sunucu cevabı kesinleşince
    // applied/no_balance, mesaj müşteriye ulaşınca iş kapanır. Aynı kapsamda
    // (müşteri+oturum) tutar değişirse revizyon: eski düşüm geri alınır, yeni
    // toplamla taze düşüm. Belirsizlikte mesaj GÖNDERİLMEZ (BalanceUncertain).

    private static readonly DateTime T = new(2026, 9, 11);

    /// <summary>Apply gövdesindeki idempotency anahtarı.</summary>
    private static Guid AppliedKey(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return Guid.Parse(doc.RootElement.GetProperty("idempotencyKey").GetString()!);
    }

    [Fact] // A1
    public async Task OpenWhatsAppAsync_taze_satis_dusum_uygulanir_teslimatta_is_kapanir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().ContainSingle();
        var job = _jobs.Snapshot.Single();
        job.ScopeKey.Should().Be("session:s1");
        job.State.Should().Be(PaymentJobState.Applied);
        job.ApplyKey.Should().Be(AppliedKey(handler.AppliedBalanceBodies[0]));
        job.ClosedAt.Should().NotBeNull("mesaj müşteriye ulaştı");
    }

    [Fact] // A2 — eski N02 çekirdeği, iş anlambilimiyle
    public async Task OpenWhatsAppAsync_LaunchFailed_sonrasi_tekrar_ayni_anahtari_kullanir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        _launcher.ThrowOnLaunch = new InvalidOperationException("no handler");
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.LaunchFailed);
        _jobs.Snapshot.Single().ClosedAt.Should().BeNull("mesaj ulaşmadı — iş açık");

        _launcher.ThrowOnLaunch = null;
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Select(AppliedKey).Distinct().Should().HaveCount(1,
            "aynı iş = aynı anahtar; sunucu ilk sonucu oynatır, bakiye ikinci kez düşmez");
        _jobs.Snapshot.Single().ClosedAt.Should().NotBeNull();
    }

    [Fact] // A3
    public async Task OpenWhatsAppAsync_bakiye_yoksa_no_balance_kesinlesir_mesaj_dusussuz_gider()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 0m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().BeEmpty("önizleme 0 — anahtar hiç yazılmaz");
        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.NoBalance);
        job.AppliedAmount.Should().Be(0m);
        job.ClosedAt.Should().NotBeNull();
    }

    [Fact] // A4 — K3: belirsizlik mesajı BLOKLAR
    public async Task OpenWhatsAppAsync_apply_belirsiz_kalirsa_mesaj_gonderilmez_tekrar_ayni_anahtarla_cozulur()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        handler.ThrowTimeoutOnApply = true;
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        _launcher.LaunchedUrls.Should().BeEmpty("düşüm belirsizken mesaj gitmez");
        handler.SentBodies.Should().BeEmpty();
        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.ApplyUncertain);
        job.ClosedAt.Should().BeNull();

        handler.ThrowTimeoutOnApply = false;
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Select(AppliedKey).Distinct().Should().HaveCount(1,
            "çözüm aynı anahtarın replay'i — asla yeni anahtar üretilmez");
        _jobs.Snapshot.Single().State.Should().Be(PaymentJobState.Applied);
    }

    [Fact] // A5 — tekrar paylaşım: finansal çağrı YOK
    public async Task OpenWhatsAppAsync_ayni_kapsam_ayni_tutar_ikinci_cagri_finansal_cagri_yapmaz()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        // Sahip kararı 2: teslim edilmiş istek — ağ/para adımından ÖNCE sorulur, hiçbir şey değişmez.
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.AlreadyRequested);
        _launcher.LaunchedUrls.Should().ContainSingle("soru cevaplanmadan mesaj gitmez");

        var dialogs = new FakeDialogService();
        (await EvetAsync(sut, customer, 250m, "session:s1", dialogs))
            .Should().Be(PaymentRequestResult.Opened);
        dialogs.Confirmations.Should().ContainSingle()
            .Which.Message.Should().Contain("istendi, tekrar gönderilsin mi?");

        handler.AppliedBalanceBodies.Should().ContainSingle(
            "aynı satışın tekrar paylaşımı — düşüm sonucu diskten okunur");
        handler.ReverseCalls.Should().BeEmpty();
        _launcher.LaunchedUrls.Should().HaveCount(2);
    }

    [Fact] // A5' — farklı oturum = yeni iş (eski "sonraki satış yeni anahtar")
    public async Task OpenWhatsAppAsync_farkli_oturum_yeni_is_yeni_anahtar_uretir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s2"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().HaveCount(2);
        AppliedKey(handler.AppliedBalanceBodies[1]).Should().NotBe(
            AppliedKey(handler.AppliedBalanceBodies[0]),
            "ayrı oturum ayrı satış — ayrı iş, ayrı düşüm");
        _jobs.Snapshot.Should().HaveCount(2);
    }

    [Fact] // A6 — K2: revizyon = geri al + taze uygula
    public async Task OpenWhatsAppAsync_ayni_kapsamda_tutar_degisirse_eski_dusum_geri_alinir_yenisi_uygulanir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);
        var ilkKey = AppliedKey(handler.AppliedBalanceBodies[0]);

        // İlk istek teslim edildi: operatör "tekrar gönderilsin mi?"ye Evet der (sahip kararı 2).
        (await EvetAsync(sut, customer, 300m, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.ReverseCalls.Should().ContainSingle().Which.Should().Be(
            ilkKey, "geri alınan, ilk düşümün ledger satırı (tx id = apply anahtarı)");
        handler.AppliedBalanceBodies.Should().HaveCount(2);
        AppliedKey(handler.AppliedBalanceBodies[1]).Should().NotBe(ilkKey,
            "revizyon YENİ anahtarla taze düşümdür");
        var job = _jobs.Snapshot.Single();
        job.ProductTotal.Should().Be(300m);
        job.Revision.Should().Be(1);
        job.State.Should().Be(PaymentJobState.Applied);

        // Revizyonun asıl çıktısı müşterinin gördüğü rakam: 300 − 100 = 200.
        // İş satırı doğru olup mesajın eski tutarı taşıması sessiz bir para hatasıdır.
        _launcher.LaunchedUrls.Should().HaveCount(2);
        _launcher.LaunchedUrls[0].Should().Contain("150%2C00");
        _launcher.LaunchedUrls[1].Should().Contain("200%2C00");
    }

    [Fact] // A7 — geri alma belirsizse revizyon İLERLEMEZ
    public async Task OpenWhatsAppAsync_geri_alma_belirsizse_BalanceUncertain_yeni_dusum_yapilmaz()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);
        var oncekiSentSayisi = _launcher.LaunchedUrls.Count;

        handler.ThrowTimeoutOnReverse = true;
        (await EvetAsync(sut, customer, 300m, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        handler.AppliedBalanceBodies.Should().ContainSingle(
            "geri alma kesinleşmeden yeni düşüm çift tahsilat riskidir");
        _launcher.LaunchedUrls.Should().HaveCount(oncekiSentSayisi, "mesaj gitmedi");
        handler.ReverseCalls.Should().HaveCount(2, "bir deneme + bir anında tekrar (K3)");

        // R4-02: durum apply_uncertain DEĞİL. Bilinmeyen şey apply'ın sonucu
        // değil, geri almanın sonucu — ve ikisinin doğru davranışı zıt.
        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.ReversePending);
        job.PendingTotal.Should().Be(300m, "niyet, istek tele çıkmadan diske indi");
        job.ProductTotal.Should().Be(250m, "eski düşümün hangi tutara ait olduğu korunur");
    }

    [Fact] // A8 — already-reversed = idempotent başarı
    public async Task OpenWhatsAppAsync_geri_alma_already_reversed_donerse_basari_sayilir_revizyon_ilerler()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.ReverseProblemTitle = "already-reversed";
        (await EvetAsync(sut, customer, 300m, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().HaveCount(2);
        _jobs.Snapshot.Single().State.Should().Be(PaymentJobState.Applied);
    }

    [Fact] // Legacy (034 taşıması) — replay ile kesinleşir, sonucu satışa devrolur
    public async Task OpenWhatsAppAsync_acik_legacy_is_once_replay_ile_cozulur_sonuc_yeni_kapsama_devrolur()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        var legacyKey = Guid.NewGuid();
        _jobs.Seed(new PaymentJob(
            Guid.NewGuid().ToString("N"), customer.Id, "legacy", 250m, 0,
            legacyKey, null, PaymentJobState.ApplyUncertain, 1, 1, null));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().ContainSingle(
            "legacy replay'i aynı zamanda satışın düşümüdür — ikinci apply gerekmez");
        AppliedKey(handler.AppliedBalanceBodies[0]).Should().Be(legacyKey);
        _jobs.Snapshot.Single(j => j.ScopeKey == "legacy").ClosedAt.Should().NotBeNull();
        var hedef = _jobs.Snapshot.Single(j => j.ScopeKey == "session:s1");
        hedef.ApplyKey.Should().Be(legacyKey);
        hedef.State.Should().Be(PaymentJobState.Applied);
    }

    // R4-04: Göç artık her çözülmemiş 033 anahtarını ayrı bir miras işine
    // taşıyor, yani aynı müşteride birden fazla açık miras işi olabilir.
    // Sözleşme: HEPSİNİN sonucu öğrenilir; en yenisi satışa devrolur, kalanı
    // artık düşümdür → geri alınır ve kapatılır. Eskisini görmezden gelmek,
    // sunucuda durmaya devam eden fazla düşümü yerelde izsiz bırakırdı.
    [Fact]
    public async Task OpenWhatsAppAsync_birden_fazla_acik_miras_is_hepsi_cozulur_eskisi_geri_alinir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 1000m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        var eskiKey = Guid.NewGuid();
        var yeniKey = Guid.NewGuid();
        _jobs.Seed(new PaymentJob(
            Guid.NewGuid().ToString("N"), customer.Id, $"legacy:{eskiKey:N}", 100m, 0,
            eskiKey, null, PaymentJobState.ApplyUncertain, 100, 100, null));
        _jobs.Seed(new PaymentJob(
            Guid.NewGuid().ToString("N"), customer.Id, $"legacy:{yeniKey:N}", 250m, 0,
            yeniKey, null, PaymentJobState.ApplyUncertain, 200, 200, null));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        // İki miras anahtarı da replay edildi — hiçbiri "bilinmiyor" kalmadı.
        handler.AppliedBalanceBodies.Select(AppliedKey)
            .Should().BeEquivalentTo(new[] { eskiKey, yeniKey });

        // En yenisi satışa devroldu; eskisi geri alındı.
        handler.ReverseCalls.Should().ContainSingle().Which.Should().Be(eskiKey);

        _jobs.Snapshot.Where(j => j.ScopeKey.StartsWith("legacy:", StringComparison.Ordinal))
            .Should().OnlyContain(j => j.ClosedAt != null);
        var hedef = _jobs.Snapshot.Single(j => j.ScopeKey == "session:s1");
        hedef.ApplyKey.Should().Be(yeniKey);
        hedef.State.Should().Be(PaymentJobState.Applied);
    }

    [Fact] // A9 — R2-04: iki eşzamanlı tıklama TEK anahtar üretir
    public async Task OpenWhatsAppAsync_es_zamanli_iki_cagri_tek_is_tek_anahtar()
    {
        // Fake yerine GERÇEK depo: yarışın hakemi SQLite'taki koşullu UPDATE.
        // Paylaşımlı bellek-DB eşzamanlı yazımda SQLITE_LOCKED verebildiği için
        // geçici DOSYA tabanlı veritabanı kullanılır (WAL — prod ile aynı).
        var dbPath = Path.Combine(Path.GetTempPath(), $"odjob-{Guid.NewGuid():N}.db");
        var factory = new SqliteConnectionFactory(dbPath);
        try
        {
            new MigrationRunner(factory).Run();
            var repo = new PaymentJobRepository(factory);
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: repo);
            handler.PreviewBalance = 100m;
            var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

            // Rendezvous: iki istek de preview'a VARANA kadar ikisi de bekler —
            // ikisinin de FindOrCreate'i geçip BeginApply'a yarışarak girmesi garanti.
            var arrived = 0;
            var bothArrived = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            handler.OnPreviewAsync = async () =>
            {
                if (Interlocked.Increment(ref arrived) == 2) bothArrived.TrySetResult();
                await bothArrived.Task;
            };

            // İki ayrı örnek: aynı örnekte kişi kilidi ikinci akışı sıraya sokardı (bkz. IkinciSut) —
            // burada sınanan, kilidin arkasındaki koşullu BeginApply.
            var sut2 = IkinciSut(handler, repo);
            var t1 = Task.Run(() => sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"));
            var t2 = Task.Run(() => sut2.OpenWhatsAppAsync(customer, 250m, T, "session:s1"));
            var results = await Task.WhenAll(t1, t2);

            results.Should().AllBeEquivalentTo(PaymentRequestResult.Opened);
            handler.AppliedBalanceBodies.Should().NotBeEmpty();
            handler.AppliedBalanceBodies.Select(AppliedKey).Distinct().Should().HaveCount(1,
                "kaybeden kazananın anahtarını yeniden kullanır — sunucuda tek düşüm");

            using var conn = factory.Open();
            // Dapper zaten test projesinde: satır sayısı iddiası
            Dapper.SqlMapper.ExecuteScalar<long>(conn,
                "SELECT COUNT(*) FROM PaymentJob").Should().Be(1, "UNIQUE kapsam tek iş");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
                if (File.Exists(f)) File.Delete(f);
        }
    }

    // ── R4-02: yarım kalmış geri alma ───────────────────────────────────────
    //
    // Rapor §8 sırası: 250'lik düşümün 50'ye revizyonunda uzak geri alma
    // sunucuda GERÇEKLEŞTİ ama iki cevap da kayboldu; ardından aynı kapsam
    // yeniden ESKİ toplamla (250) istendi. Eskiden iş apply_uncertain'de
    // olduğu için ProductTotal == istenen toplam çıkıyor, revizyon dalı hiç
    // çalışmıyor ve geri alınmış anahtar replay ediliyordu: sunucu onun
    // tarihsel sonucunu (250) döndürüyor, servis bunu geçerli düşüm sayıyordu.
    // Gerçek net düşüm ise 0 — müşteriye düşmemiş bir bakiye düşmüş gibi
    // yazılıyordu.

    [Fact] // R4-02
    public async Task OpenWhatsAppAsync_kayip_geri_alma_eski_toplam_geri_gelse_bile_uzlastirilir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 1000m;
        handler.CapAppliedToRequest = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);
        var ilkKey = AppliedKey(handler.AppliedBalanceBodies[0]);

        // Revizyon: geri alma sunucuda GERÇEKLEŞTİ, iki cevap da kayboldu.
        handler.ThrowTimeoutOnReverse = true;
        (await EvetAsync(sut, customer, 50m, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);
        handler.ReverseCalls.Should().HaveCount(2).And.OnlyContain(k => k == ilkKey);

        // Ağ düzeldi; aynı kapsam ESKİ toplamla yeniden istendi.
        handler.ThrowTimeoutOnReverse = false;
        (await EvetAsync(sut, customer, 250m, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        // Toplam eski değere döndüğü için revizyon dalı çalışmaz; niyeti
        // yakalayan şey giriş noktasındaki uzlaştırmadır.
        handler.ReverseCalls.Should().HaveCount(3).And.OnlyContain(k => k == ilkKey,
            "yarım kalmış geri alma bir kez daha denendi ve kesinleşti");

        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.Applied);
        job.ApplyKey.Should().NotBe(ilkKey,
            "geri alınmış işlemin anahtarı bir daha replay edilemez");
        // 0 → 1 geri almanın kesinleşmesi, 1 → 2 hedefin 50'den 250'ye dönmesi.
        // Her artış uçuştaki eski bir cevabı R4-01 koşuluyla bayatlatır.
        job.Revision.Should().Be(2);
        job.AppliedAmount.Should().Be(250m);

        // Müşterinin gördüğü rakam: 250 − 250 = 0. Eskiden de 0 yazıyordu ama
        // TEK KURUŞ düşmemişti; artık gerçekten düşmüş bir 250 var.
        _launcher.LaunchedUrls[^1].Should().Contain("0%2C00");
        handler.AppliedBalanceBodies.Should().HaveCount(2);
        AppliedKey(handler.AppliedBalanceBodies[^1]).Should().Be(job.ApplyKey!.Value);
    }

    [Fact] // R4-02 — niyet diske inmeden istek tele çıkmaz
    public async Task OpenWhatsAppAsync_geri_alma_niyeti_istekten_ONCE_diske_iner()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 1000m;
        handler.CapAppliedToRequest = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        // İlk geri alma isteği sunucuya ulaştığı ANDA diskteki durumu oku:
        // niyet orada değilse, süreç tam bu noktada ölürse (kapak kapandı,
        // elektrik gitti) yarım geri almanın hiçbir izi kalmaz.
        PaymentJob? istekAninda = null;
        handler.OnReverse = _ => istekAninda ??= _jobs.Snapshot.Single();

        handler.ThrowTimeoutOnReverse = true;
        (await EvetAsync(sut, customer, 50m, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        istekAninda.Should().NotBeNull();
        istekAninda!.State.Should().Be(PaymentJobState.ReversePending);
        istekAninda.PendingTotal.Should().Be(50m);
    }

    [Fact] // R4-02 — geri alma sürerken YENİ bir toplam gelirse (§52)
    public async Task OpenWhatsAppAsync_geri_alma_yarim_kalmisken_ucuncu_toplam_gelirse_once_uzlastirir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 1000m;
        handler.CapAppliedToRequest = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);
        var ilkKey = AppliedKey(handler.AppliedBalanceBodies[0]);

        handler.ThrowTimeoutOnReverse = true;
        (await EvetAsync(sut, customer, 50m, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        // Operatör bu arada sepete bir ürün daha ekledi: hedef artık 80.
        handler.ThrowTimeoutOnReverse = false;
        (await EvetAsync(sut, customer, 80m, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        var job = _jobs.Snapshot.Single();
        job.ProductTotal.Should().Be(80m, "yarım kalan niyetin hedefi (50) değil, güncel istek");
        job.State.Should().Be(PaymentJobState.Applied);
        job.AppliedAmount.Should().Be(80m);
        job.ApplyKey.Should().NotBe(ilkKey);
        handler.ReverseCalls.Should().OnlyContain(k => k == ilkKey,
            "geri alınacak tek işlem ilk düşümdür; 80'lik düşüm hiç geri alınmadı");
        _launcher.LaunchedUrls[^1].Should().Contain("0%2C00");
    }

    // ── R4-01: gecikmiş apply cevabı ────────────────────────────────────────
    //
    // Rapor §7 sırası: 250'lik apply uzak deftere işlendi ama CEVABI yolda
    // takıldı; ikinci tıklama aynı anahtarla replay edip 250 sonucunu öğrendi;
    // üçüncü tıklama satışı 50'ye revize etti (250 geri alındı, 50 uygulandı);
    // SONRA ilk 250 cevabı serbest kaldı.
    //
    // Sözleşme: cevap, GÖNDERİLDİĞİ denemeye aittir. Bayat cevap yazılmaz —
    // yerel düşüm 50 kalır, yeniden paylaşım net 0 gösterir. (Koşul olmadan
    // 250 yazılıyor ve müşteriye −200,00 TL'lik bir mesaj gidiyordu.)
    [Fact]
    public async Task OpenWhatsAppAsync_gecikmis_apply_cevabi_revizyonun_dusumunu_ezmez()
    {
        // Yarış hakemi gerçek depo olmalı (A9 ile aynı gerekçe: dosya + WAL).
        var dbPath = Path.Combine(Path.GetTempPath(), $"odjob-{Guid.NewGuid():N}.db");
        var factory = new SqliteConnectionFactory(dbPath);
        try
        {
            new MigrationRunner(factory).Run();
            var repo = new PaymentJobRepository(factory);
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: repo);
            handler.PreviewBalance = 1000m;
            handler.CapAppliedToRequest = true; // sunucu istenen tutarı uygular
            var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

            var ilkApplyVardi = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var ilkCevapSerbest = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            handler.OnApplyAsync = async sira =>
            {
                if (sira != 1) return;
                ilkApplyVardi.TrySetResult();
                await ilkCevapSerbest.Task;
            };

            // İlk tıklama ayrı örnekte (bkz. IkinciSut): aynı örnekte kişi kilidi sonrakileri sıraya sokardı.
            var ilkTiklama = Task.Run(() => IkinciSut(handler, repo).OpenWhatsAppAsync(customer, 250m, T, "session:s1"));
            await ilkApplyVardi.Task; // 250 sunucuda işlendi, cevap yolda

            (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
                .Should().Be(PaymentRequestResult.Opened);      // replay: 250 öğrenildi
            (await EvetAsync(sut, customer, 50m, "session:s1"))
                .Should().Be(PaymentRequestResult.Opened);      // revizyon: 50 uygulandı

            var mesajSayisi = _launcher.LaunchedUrls.Count;
            ilkCevapSerbest.TrySetResult();                      // gecikmiş 250 cevabı

            // R6-03 kalanı: yeniden okunan sonuç (rev 1, 50) SONRAKİ revizyona
            // ait — bu çağrının 250'lik satışı için kesin değil. Eski çağrı
            // yeni bir mesaj/pencere açamaz; operatörün sıradaki tıklaması
            // güncel sonucu diskten okur.
            (await ilkTiklama).Should().Be(PaymentRequestResult.BalanceUncertain,
                "başka revizyonun terminal sonucu bu denemeye mal edilemez");
            _launcher.LaunchedUrls.Should().HaveCount(mesajSayisi,
                "eski çağrı yeni mesaj açamaz");

            var job = repo.FindOrCreate(customer.Id, "session:s1", 50m);
            job.Revision.Should().Be(1);
            job.ProductTotal.Should().Be(50m);
            job.AppliedAmount.Should().Be(50m, "gecikmiş 250'lik cevap bayattır");

            // Aynı satışın yeniden paylaşımı: 50 − 50 = 0. Finansal çağrı da yok.
            var applyAdedi = handler.AppliedBalanceBodies.Count;
            (await EvetAsync(sut, customer, 50m, "session:s1"))
                .Should().Be(PaymentRequestResult.Opened);
            handler.AppliedBalanceBodies.Should().HaveCount(applyAdedi);
            _launcher.LaunchedUrls[^1].Should().Contain("0%2C00").And.NotContain("-200");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
                if (File.Exists(f)) File.Delete(f);
        }
    }

    // ── R6-03 kalanı: geri alma beklerken serbest kalan geç apply cevabı ────
    //
    // R8 deneyi: 250'lik apply'ın cevabı yolda takılıyken satış 50'ye revize
    // edildi; geri alma niyeti diske indi ama sunucu cevabı kayboldu
    // (reverse_pending). SONRA ilk 250 cevabı serbest kaldı. Repository geç
    // yazımı reddediyor (ResultGuard: State<>reverse_pending) — fakat
    // SettleAsync yalnız ApplyUncertain'ı belirsiz saydığı için yeniden okunan
    // reverse_pending işi "kesin" sınıfına düşüyor ve eski AppliedAmount (250)
    // mesaja çıkıyordu; o anda uzak net düşüm 0. Sözleşme: yalnız açıkça kesin
    // durumlar (Applied/NoBalance) mesaj üretebilir; gerisi akışı durdurur (K3).
    [Fact]
    public async Task OpenWhatsAppAsync_geri_alma_beklerken_serbest_kalan_gec_apply_cevabi_mesaj_uretmez()
    {
        // Yarış hakemi gerçek depo olmalı (R4-01 gecikmiş cevap testiyle aynı
        // gerekçe): reddi veren şey ResultGuard'ın SQL koşulu.
        var dbPath = Path.Combine(Path.GetTempPath(), $"odjob-{Guid.NewGuid():N}.db");
        var factory = new SqliteConnectionFactory(dbPath);
        try
        {
            new MigrationRunner(factory).Run();
            var repo = new PaymentJobRepository(factory);
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: repo);
            handler.PreviewBalance = 1000m;
            handler.CapAppliedToRequest = true;
            var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

            var ilkApplyVardi = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var ilkCevapSerbest = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            handler.OnApplyAsync = async sira =>
            {
                if (sira != 1) return;
                ilkApplyVardi.TrySetResult();
                await ilkCevapSerbest.Task;
            };

            // İlk tıklama ayrı örnekte (bkz. IkinciSut): aynı örnekte kişi kilidi sonrakileri sıraya sokardı.
            var ilkTiklama = Task.Run(() => IkinciSut(handler, repo).OpenWhatsAppAsync(customer, 250m, T, "session:s1"));
            await ilkApplyVardi.Task; // 250 sunucuda işlendi, cevap yolda

            (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
                .Should().Be(PaymentRequestResult.Opened);      // replay: 250 öğrenildi

            // Revizyon 50'ye: niyet diske indi, geri alma cevabı kayboldu.
            handler.ThrowTimeoutOnReverse = true;
            (await EvetAsync(sut, customer, 50m, "session:s1"))
                .Should().Be(PaymentRequestResult.BalanceUncertain);
            var mesajSayisi = _launcher.LaunchedUrls.Count;

            ilkCevapSerbest.TrySetResult();                      // gecikmiş 250 cevabı
            (await ilkTiklama).Should().Be(PaymentRequestResult.BalanceUncertain,
                "reverse_pending kesin sonuç değildir — mesaj 250 gösterirken uzak net 0 olurdu");

            _launcher.LaunchedUrls.Should().HaveCount(mesajSayisi, "belirsizken mesaj gitmez");
            var job = repo.FindOrCreate(customer.Id, "session:s1", 50m);
            job.State.Should().Be(PaymentJobState.ReversePending,
                "niyet diskte kalır, sonraki tıklama iadeyi kaldığı yerden sürdürür");
            job.PendingTotal.Should().Be(50m);
            job.AppliedAmount.Should().Be(250m, "iade edilecek tutar korunmalı");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
                if (File.Exists(f)) File.Delete(f);
        }
    }

    // ── R10-F01: yarışı kaybeden çağrı kazananın sonucunu KENDİ toplamıyla
    // mesaja yazamaz ─────────────────────────────────────────────────────────
    //
    // Rapor senaryosu: A(250) önizleme await'inde askıdayken B(400) satışı
    // revize edip uyguladı (BeginRevision yeni anahtar yazar → A'nın BeginApply'ı
    // yarışı kaybeder). A kazananın satırını yeniden okur: Applied 400. Entry
    // key/revision denetimi bunu YAKALAYAMAZ — A satırı yeniden okuyup B'nin
    // kimliğiyle sınıflandırır, kimlik tutar ama bağlam tutmaz: A'nın mesajı
    // 250 − 400 = −150 olurdu (deftere karşı mesaj yanlış). Sözleşme: kesin
    // sonuç ancak BU çağrının istediği toplama aitse mesaja çıkar; değilse bu
    // tıklama durur, kazananın kendi çağrısı doğru mesajı üretir.
    [Fact]
    public async Task OpenWhatsAppAsync_yarisi_kaybeden_cagri_kazananin_farkli_toplamli_sonucunu_mesaja_yazmaz()
    {
        // Yarış hakemi gerçek depo (A9/R4-01 ile aynı gerekçe: dosya + WAL).
        var dbPath = Path.Combine(Path.GetTempPath(), $"odjob-{Guid.NewGuid():N}.db");
        var factory = new SqliteConnectionFactory(dbPath);
        try
        {
            new MigrationRunner(factory).Run();
            var repo = new PaymentJobRepository(factory);
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: repo);
            handler.PreviewBalance = 1000m;
            handler.CapAppliedToRequest = true;
            var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

            // A önizlemeye VARDI ama henüz anahtar yazmadı — burada askıda kalır.
            // (B önizlemeyi hiç çağırmaz: revizyon dalı BeginRevision→Settle gider.)
            var aOnizlemede = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var aSerbest = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            handler.OnPreviewAsync = async () =>
            {
                aOnizlemede.TrySetResult();
                await aSerbest.Task;
            };

            // İlk tıklama ayrı örnekte (bkz. IkinciSut): aynı örnekte kişi kilidi sonrakileri sıraya sokardı.
            var aTiklama = Task.Run(() => IkinciSut(handler, repo).OpenWhatsAppAsync(customer, 250m, T, "session:s1"));
            await aOnizlemede.Task;

            // B: operatör sepeti 400'e çıkardı — revizyon + taze uygulama.
            (await sut.OpenWhatsAppAsync(customer, 400m, T, "session:s1"))
                .Should().Be(PaymentRequestResult.Opened);
            _launcher.LaunchedUrls[^1].Should().Contain("0%2C00", "B'nin mesajı: 400 − 400");
            var mesajSayisi = _launcher.LaunchedUrls.Count;

            // A serbest: BeginApply yarışı kaybeder, satırda B'nin Applied 400'ü var.
            aSerbest.TrySetResult();
            (await aTiklama).Should().Be(PaymentRequestResult.BalanceUncertain,
                "kazananın 400'lük sonucu 250'lik çağrının mesajına yazılamaz — net −150 olurdu");

            _launcher.LaunchedUrls.Should().HaveCount(mesajSayisi, "kaybeden mesaj açamaz");
            _launcher.LaunchedUrls.Should().NotContain(u => u.Contains("-150"));

            // Kazananın satırı dokunulmamış: sıradaki tıklama 250'yi revizyonla yazar.
            var job = repo.FindOrCreate(customer.Id, "session:s1", 400m);
            job.State.Should().Be(PaymentJobState.Applied);
            job.ProductTotal.Should().Be(400m);
            job.AppliedAmount.Should().Be(400m);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
                if (File.Exists(f)) File.Delete(f);
        }
    }

    // ── A10: lisans çözülemediğinde blok KARARI yerel iş satırına bakar ──────
    //
    // Lisans id çözümü apply'dan ÖNCE patlar: o tıklamada para adına tek bir
    // istek bile gitmemiştir. Yani "belirsiz" olan sunucuya erişim, satışın
    // sonucu değil. Neyi bildiğimizi diskteki iş satırı söyler (ağ gerekmez):
    //   satır yok / created → bu satış için hiç hareket yok → düşümsüz devam
    //   applied / no_balance + aynı tutar → ne düştüğü yazılı → o tutarla devam
    //   apply_uncertain     → gerçekten bilmiyoruz → blokla (K3)
    //   applied + tutar değişti → revizyon geri-alma ister, o da ağsız olmaz → blokla
    //
    // Aksi hâlde tek bir VPS kesintisi, bakiyesi hiç olmayan müşteriler dahil
    // TÜM ödeme mesajlarını durdururdu — yayın ortasında tam iş durması.

    private PaymentJob SeedJob(
        string customerId, string state, decimal productTotal,
        decimal? appliedAmount, Guid? applyKey, string scopeKey = "session:s1")
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return _jobs.Seed(new PaymentJob(
            Guid.NewGuid().ToString("N"), customerId, scopeKey, productTotal,
            0, applyKey, appliedAmount, state, now, now, null));
    }

    [Fact] // A10a — iş yok: hiç para hareketi olmamış, mesaj düşümsüz gider
    public async Task OpenWhatsAppAsync_lisans_cozulemez_is_yoksa_dusumsuz_devam_eder()
    {
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.ThrowTimeoutOnLicenses = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().BeEmpty("apply'a hiç gidilmedi");
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().Contain("250%2C00", "düşüm yok — tam tutar");
    }

    [Fact] // A10b — iş applied ve tutar aynı: düşülen miktar diskte yazılı
    public async Task OpenWhatsAppAsync_lisans_cozulemez_applied_is_varsa_kayitli_dusumle_devam_eder()
    {
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.ThrowTimeoutOnLicenses = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        SeedJob(customer.Id, PaymentJobState.Applied, 250m, 100m, Guid.NewGuid());

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().BeEmpty("ikinci düşüm YOK — sonuç zaten kesin");
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().Contain("150%2C00", "250 − diskteki 100");
    }

    [Fact] // A10c — iş belirsiz: gerçekten bilmiyoruz, mesaj GİTMEZ
    public async Task OpenWhatsAppAsync_lisans_cozulemez_is_belirsizse_BalanceUncertain_doner()
    {
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.ThrowTimeoutOnLicenses = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        SeedJob(customer.Id, PaymentJobState.ApplyUncertain, 250m, null, Guid.NewGuid());

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        _launcher.LaunchedUrls.Should().BeEmpty();
        handler.SentBodies.Should().BeEmpty();
    }

    [Fact] // A10d — iş applied ama tutar değişti: revizyon ağsız yapılamaz
    public async Task OpenWhatsAppAsync_lisans_cozulemez_tutar_degistiyse_BalanceUncertain_doner()
    {
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.ThrowTimeoutOnLicenses = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        SeedJob(customer.Id, PaymentJobState.Applied, 250m, 100m, Guid.NewGuid());

        (await sut.OpenWhatsAppAsync(customer, 300m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        _launcher.LaunchedUrls.Should().BeEmpty();
        handler.ReverseCalls.Should().BeEmpty("geri alma ucu zaten erişilemez");
    }

    [Fact] // A10e — açık miras iş: anahtarı var, sonucu bilinmiyor → blokla
    public async Task OpenWhatsAppAsync_lisans_cozulemez_acik_miras_is_varsa_BalanceUncertain_doner()
    {
        EnableCloudApi();
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.ThrowTimeoutOnLicenses = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        SeedJob(customer.Id, PaymentJobState.ApplyUncertain, 250m, null, Guid.NewGuid(),
            scopeKey: "legacy");

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        _launcher.LaunchedUrls.Should().BeEmpty();
    }

    // ── R4-03: satışın kalıcı kimliği (SaleScope) ────────────────────────

    private static string ScopeJson(Guid tx, decimal applied, decimal total) => $$"""
        {"transactionId":"{{tx}}",
         "appliedAmount":{{applied.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
         "productTotal":{{total.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
         "createdAt":"2026-09-12T00:00:00+00:00"}
        """;

    [Fact] // R4-03 — düşüm gövdesi satışın kalıcı kimliğini taşır
    public async Task OpenWhatsAppAsync_apply_govdesi_kapsam_anahtarini_tasir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1");

        handler.AppliedBalanceBodies.Should().ContainSingle();
        using var body = JsonDocument.Parse(handler.AppliedBalanceBodies[0]);
        body.RootElement.GetProperty("saleScope").GetString().Should().Be("session:s1");
    }

    [Fact] // R4-03 — yedek geri yüklendi: yerel anahtar yok, sunucudaki düşüm benimsenir
    public async Task OpenWhatsAppAsync_sunucuda_kapsam_dusumu_varsa_benimsenir_ikinci_kez_dusmez()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var tx = Guid.NewGuid();
        handler.ScopeResponseJson = ScopeJson(tx, applied: 40m, total: 250m);
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().BeEmpty(
            "sunucu bu satışı zaten düşmüş — ikinci düşüm çifte tahsilat olurdu");
        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.Applied);
        job.ApplyKey.Should().Be(tx);
        job.AppliedAmount.Should().Be(40m);
    }

    [Fact] // R4-03 — kapsam sorgusu doğru müşteri + kapsamla gider
    public async Task OpenWhatsAppAsync_kapsam_sorgusu_musteri_ve_kapsami_tasir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1");

        handler.ScopeQueries.Should().ContainSingle();
        handler.ScopeQueries[0].Should().Contain("saleScope=session%3As1");
    }

    [Fact] // R6-01 — kapsam sorgusu düşerse anahtarsız pencerede mesaj BLOKLANIR
    public async Task OpenWhatsAppAsync_kapsam_sorgusu_basarisizsa_anahtarsiz_pencerede_bloklar()
    {
        // Anahtarsız created iş TAM da çifte düşüm penceresi: sunucuda düşüm
        // olup olmadığı sorulamadıysa "yok" saymak, yedek geri yüklenmiş
        // müşteride aynı satışı ikinci kez düşer (denetimin deneyi buydu).
        // "Sorulamadı" ≠ "yok" — mesaj gitmez, iş dokunulmamış kalır.
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        handler.ThrowOnScope = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        handler.AppliedBalanceBodies.Should().BeEmpty("uzlaşmadan düşüm yapılmaz");
        _launcher.LaunchedUrls.Should().BeEmpty();
        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.Created);
        job.ApplyKey.Should().BeNull("iş dokunulmadı — sonraki tıklama temiz dener");

        // Ağ düzelince ikinci tıklama takılmadan tamamlanır.
        handler.ThrowOnScope = false;
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);
        handler.AppliedBalanceBodies.Should().ContainSingle("tek düşüm — blok replay üretmedi");
    }

    [Fact] // R4-03 — anahtarı olan iş uzlaştırmaya girmez; R6-02 — durum ucundan doğrulanır
    public async Task OpenWhatsAppAsync_anahtarli_is_kapsam_ucunu_sormaz_durum_ucundan_dogrular()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var key = Guid.NewGuid();
        handler.TxStatusResponseJson = TxStatusJson(key, applied: 40m, reversed: false);
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        SeedJob(customer.Id, PaymentJobState.Applied, 250m, 40m, key);

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.ScopeQueries.Should().BeEmpty("kapsam ucu anahtarsız pencereye ait");
        handler.TxStatusQueries.Should().ContainSingle().Which.Should().Be(key);
        handler.AppliedBalanceBodies.Should().BeEmpty("düşüm hâlâ geçerli — yenisi yazılmaz");
        handler.ReverseCalls.Should().BeEmpty();
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().Contain("210%2C00", "250 − kayıtlı 40");
    }

    // ── R6-02: tekrar paylaşım öncesi düşüm doğrulaması ──────────────────

    private static string TxStatusJson(Guid tx, decimal applied, bool reversed) => $$"""
        {"transactionId":"{{tx}}",
         "appliedAmount":{{applied.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
         "reversed":{{(reversed ? "true" : "false")}}}
        """;

    [Fact] // R6-02 — panel iadesi düşümü geri almış: eski fiş paylaşılmaz, iş sıfırlanır
    public async Task OpenWhatsAppAsync_dis_iade_gorulunce_bloklar_sonraki_tiklama_yeniden_duser()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var key = Guid.NewGuid();
        handler.TxStatusResponseJson = TxStatusJson(key, applied: 40m, reversed: true);
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        SeedJob(customer.Id, PaymentJobState.Applied, 250m, 40m, key);

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        _launcher.LaunchedUrls.Should().BeEmpty("iade edilmiş 40'ı düşülmüş gibi paylaşmak yalan olur");
        handler.AppliedBalanceBodies.Should().BeEmpty(
            "aynı tıklamada sessizce yeniden düşülMEZ — R8-02: para hareketi operatör kararıdır");
        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.Created);
        job.ApplyKey.Should().BeNull();
        job.Revision.Should().Be(1, "eski denemenin geç cevabı bayatladı");
        job.ProductTotal.Should().Be(250m);

        // Operatörün İKİNCİ tıklaması bilinçli karar: taze düşümle devam.
        handler.TxStatusResponseJson = null;
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);
        handler.AppliedBalanceBodies.Should().ContainSingle("yeni düşüm bir kez");
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().Contain("150%2C00", "250 − taze 100");
    }

    [Fact] // R6-02 — sunucu düşümü hiç tanımıyor (404): fiş paylaşılmaz
    public async Task OpenWhatsAppAsync_sunucu_dusumu_tanimiyorsa_bloklar()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        // Anahtar stub defterinde yok → türetilmiş cevap 404 (gerçek sunucu
        // paritesi: bilinmeyen/yabancı/düşüm-olmayan kimlik).
        SeedJob(customer.Id, PaymentJobState.Applied, 250m, 40m, Guid.NewGuid());

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        _launcher.LaunchedUrls.Should().BeEmpty();
        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.Created);
        job.ApplyKey.Should().BeNull();
    }

    [Fact] // R6-02 — doğrulama sorgusu düşerse kayıtlı sonuçla paylaşım SÜRER (S3 korunur)
    public async Task OpenWhatsAppAsync_dogrulama_sorgusu_dusarse_kayitli_sonucla_devam_eder()
    {
        // Applied iş çevrimdışı bile paylaşılabiliyor (A10b); çevrimiçiyken
        // tek uç hatası daha katı davranamaz. Doğrulama fırsatçıdır: cevap
        // alınamadıysa diskteki kesin sonuç geçerli sayılır.
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        handler.ThrowOnTxStatus = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        SeedJob(customer.Id, PaymentJobState.Applied, 250m, 40m, Guid.NewGuid());

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().BeEmpty();
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().Contain("210%2C00", "250 − kayıtlı 40");
    }

    [Fact] // R6-02 — aynı tıklamada sunucudan benimsenen iş bir daha doğrulanmaz
    public async Task OpenWhatsAppAsync_ayni_tiklamada_benimsenen_is_durum_ucunu_sormaz()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var tx = Guid.NewGuid();
        handler.ScopeResponseJson = ScopeJson(tx, applied: 40m, total: 250m);
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.TxStatusQueries.Should().BeEmpty(
            "cevap az önce sunucudan geldi — aynı tıklamada ikinci GET gereksiz");
    }

    [Fact] // R6-02 — no_balance işinde düşüm yok: doğrulanacak bir şey de yok
    public async Task OpenWhatsAppAsync_no_balance_tekrar_paylasimi_durum_ucunu_sormaz()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        SeedJob(customer.Id, PaymentJobState.NoBalance, 250m, 0m, Guid.NewGuid());

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.TxStatusQueries.Should().BeEmpty("sunucudan hiç para düşülmedi");
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().Contain("250%2C00", "düşüm 0 — tam tutar");
    }

    [Fact] // R4-03 — benimsenen tutar, revizyon karşılaştırmasının girdisidir
    public async Task OpenWhatsAppAsync_benimsenen_isin_toplami_degistiyse_revizyona_girer()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var tx = Guid.NewGuid();
        handler.ScopeResponseJson = ScopeJson(tx, applied: 40m, total: 250m);
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        // Yerelde 250 değil 300 isteniyor: benimsenen düşüm geri alınıp
        // yeni tutarla yeniden uygulanmalı.
        (await sut.OpenWhatsAppAsync(customer, 300m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.ReverseCalls.Should().ContainSingle().Which.Should().Be(tx);
        handler.AppliedBalanceBodies.Should().ContainSingle();
        _jobs.Snapshot.Single().ProductTotal.Should().Be(300m);
    }

    // ── S5: sıfıra inen satış eski düşümü iade eder ──────────────────────

    [Fact] // S5 — satıştaki tüm ürünler kaldırıldı: düşüm müşteriye geri döner
    public async Task OpenWhatsAppAsync_toplam_sifira_indiginde_eski_dusum_iade_edilir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        var key = Guid.NewGuid();
        SeedJob(customer.Id, PaymentJobState.Applied, 250m, 40m, key);

        (await sut.OpenWhatsAppAsync(customer, 0m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.ReverseCalls.Should().ContainSingle().Which.Should().Be(key);
        var job = _jobs.Snapshot.Single();
        job.ProductTotal.Should().Be(0m);
        job.AppliedAmount.Should().Be(0m);
        job.State.Should().Be(PaymentJobState.NoBalance);
    }

    [Fact] // S5 — sıfır tutar için sunucuya apply GİTMEZ
    public async Task OpenWhatsAppAsync_sifir_toplamda_apply_cagrilmaz()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        (await sut.OpenWhatsAppAsync(customer, 0m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.AppliedBalanceBodies.Should().BeEmpty("düşülecek bir şey yok");
        _jobs.Snapshot.Single().State.Should().Be(PaymentJobState.NoBalance);
    }

    [Fact] // S5 — iade kesinleşmezse mesaj gitmez (K3)
    public async Task OpenWhatsAppAsync_sifir_toplamda_iade_kesinlesmezse_mesaj_gonderilmez()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        handler.ThrowTimeoutOnReverse = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        SeedJob(customer.Id, PaymentJobState.Applied, 250m, 40m, Guid.NewGuid());

        (await sut.OpenWhatsAppAsync(customer, 0m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        _launcher.LaunchedUrls.Should().BeEmpty();
        _jobs.Snapshot.Single().State.Should().Be(PaymentJobState.ReversePending,
            "niyet diskte kalır, sonraki tıklamada uzlaştırılır");
    }

    // ── R9-F01/F02/F03: kesinlik sözleşmesi sıkılaştırması ───────────────

    [Fact] // R9-F01 — replay TARİHSEL sonuçtur: dış iade doğrulamada yakalanır
    public async Task OpenWhatsAppAsync_belirsiz_replay_sonrasi_dis_iade_dogrulamada_yakalanir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));

        // 1. tıklama: apply cevabı yolda kaybolur — istek tele çıktı, sunucu
        // defterine işlendi ama iş yerelde belirsiz kaldı.
        handler.ThrowTimeoutOnApply = true;
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);
        var key = _jobs.Snapshot.Single().ApplyKey!.Value;

        // Araya panel iadesi girer: sunucudaki düşüm geri alınır.
        handler.ReverseCalls.Add(key); // türetilmiş durum cevabı artık reversed=true

        // 2. tıklama: replay idempotency kaydından "applied" der (tarihsel),
        // ama durum ucu güncel gerçeği söyler — mesaj GİTMEZ.
        handler.ThrowTimeoutOnApply = false;
        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        handler.TxStatusQueries.Should().ContainSingle().Which.Should().Be(key);
        _launcher.LaunchedUrls.Should().BeEmpty(
            "iade edilmiş düşümü 'bakiye düşüldü' diye paylaşmak yalan olur");
        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.Created);
        job.ApplyKey.Should().BeNull("iş sıfırlandı — sıradaki tıklama taze karar verir");
    }

    [Fact] // R9-F01 — mirastan devralınan replay sonucu da güncellik doğrulamasından geçer
    public async Task OpenWhatsAppAsync_miras_devri_sonrasi_dis_iade_dogrulamada_yakalanir()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        var key = Guid.NewGuid();
        SeedJob(customer.Id, PaymentJobState.ApplyUncertain, 250m, null, key,
            scopeKey: "legacy");
        // Miras düşümü dışarıdan iade edilmiş: replay yine "applied" diyecek.
        handler.ReverseCalls.Add(key);

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        handler.TxStatusQueries.Should().Contain(key,
            "devralınan sonuç tarihseldir — 6. adım güncelliği sormak zorunda");
        _launcher.LaunchedUrls.Should().BeEmpty();
    }

    [Fact] // R9-F02 — doğrulama await'i sırasında iş taşınırsa kesin mesaj verilmez
    public async Task OpenWhatsAppAsync_dogrulama_beklerken_is_tasinirsa_bloklar()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var key = Guid.NewGuid();
        handler.TxStatusResponseJson = TxStatusJson(key, applied: 40m, reversed: false);
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        var seeded = SeedJob(customer.Id, PaymentJobState.Applied, 250m, 40m, key);

        // Durum cevabı yoldayken eşzamanlı bir akış geri alma niyeti yazar:
        // sunucunun "geçerli" cevabı await ÖNCESİ duruma ait kalır.
        handler.OnTxStatusAsync = () =>
        {
            _jobs.BeginReversal(seeded.Id, seeded.Revision, key, 250m);
            return Task.CompletedTask;
        };

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        _launcher.LaunchedUrls.Should().BeEmpty("kesin mesaj await SONRASI satırdan verilmeli");
        _jobs.Snapshot.Single().State.Should().Be(PaymentJobState.ReversePending,
            "eşzamanlı akışın niyeti ezilmedi — sıradaki tıklama uzlaştırır");
    }

    [Fact] // R9-F03 — çıplak 404 (rota tanımayan eski sunucu) anahtar SİLDİRMEZ
    public async Task OpenWhatsAppAsync_ciplak_404_anahtari_silmez_kayitli_sonucla_devam_eder()
    {
        // Eski sunucuda durum rotası yok: framework gövdesiz 404 döner. Bunu
        // "işlem yok" saymak anahtarı sildirir, ikinci tıklama kapsam ucundan
        // da 204 alınca (kapsamsız eski satır) aynı satışı İKİNCİ kez düşerdi.
        // Yeni sözleşme: "işlem yok" yalnız transaction-not-found başlığıyla;
        // çıplak 404 = uç hatası → fırsatçı doğrulama diskteki sonuçla sürer.
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        handler.TxStatusBare404 = true;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        var key = Guid.NewGuid();
        SeedJob(customer.Id, PaymentJobState.Applied, 250m, 40m, key);

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.Opened);

        handler.TxStatusQueries.Should().ContainSingle();
        handler.AppliedBalanceBodies.Should().BeEmpty("ikinci düşüm yazılMAZ");
        _launcher.LaunchedUrls.Should().ContainSingle()
            .Which.Should().Contain("210%2C00", "250 − kayıtlı 40");
        var job = _jobs.Snapshot.Single();
        job.State.Should().Be(PaymentJobState.Applied);
        job.ApplyKey.Should().Be(key,
            "anahtar korunur — eski sunucuya karşı çifte düşüm kapısı açılmaz");
    }

    // ── Bölüm C: çoklu bilgisayar taşıması ve ödeme işi (U8, U12, U13) ──────
    //
    // Senkron, yerel bir kopyayı (harf farklı yazım) asıl kayda taşıyabilir: satır silinir,
    // ödeme işleri asıl kayda geçer, aynı kapsamdaki kopya işi miras kapsamına alınır (U8).
    // Ödeme akışı müşteriyi kiralar (U13) ve Id'yi girişte bir kez çözer (U12).

    private sealed record SyncedDb(string Path, SqliteConnectionFactory Factory, CustomerRepository Customers,
        CustomerSyncRepository Sync, PaymentJobRepository Jobs, CustomerBusySet Busy);

    private const long SyncNow = 1_791_000_000;

    /// <summary>A9 deseni: eşzamanlı yazım için geçici DOSYA (WAL). Senkron deposu ve ödeme
    /// servisi AYNI <see cref="CustomerBusySet"/>'i alır (DI'daki tekil örnek gibi).</summary>
    private static SyncedDb FileDb()
    {
        var path = Path.Combine(Path.GetTempPath(), $"odsync-{Guid.NewGuid():N}.db");
        var factory = new SqliteConnectionFactory(path);
        new MigrationRunner(factory).Run();
        var busy = new CustomerBusySet();
        return new SyncedDb(path, factory, new CustomerRepository(factory),
            new CustomerSyncRepository(factory, busy), new PaymentJobRepository(factory), busy);
    }

    private static void Drop(SyncedDb db)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { db.Path, db.Path + "-wal", db.Path + "-shm" })
            if (File.Exists(f)) File.Delete(f);
    }

    private static Customer SeedCustomer(SyncedDb db, string username)
    {
        var c = MakeCustomer(TestPhone.NewE164(), id: Guid.NewGuid().ToString("N")) with { Username = username };
        db.Customers.Insert(c);
        return c;
    }

    private static bool Leased(SyncedDb db, string customerId)
        => db.Busy.RunLocked(isBusy => isBusy(customerId));

    /// <summary>Girişin çözüm ↔ kiralama sırasını belirlenimci sınar (uyku yok): <see cref="HookAfterOpen"/>'ıncı
    /// bağlantı kapanınca (sorgusu bitti) <see cref="Hook"/> koşar; her açılışın başında <see cref="OnOpen"/>
    /// (açılış sırasıyla) koşar; <see cref="FailOnOpen"/>'ıncı açılış fırlatır.</summary>
    private sealed class ScriptedFactory(IDbConnectionFactory inner) : IDbConnectionFactory
    {
        private int _opens;
        public int HookAfterOpen { get; init; }
        public Action? Hook { get; init; }
        public Action<int>? OnOpen { get; init; }
        public int FailOnOpen { get; init; }

        public System.Data.IDbConnection Open()
        {
            var n = Interlocked.Increment(ref _opens);
            OnOpen?.Invoke(n);
            if (n == FailOnOpen) throw new InvalidOperationException("test: çözüm düştü");
            var conn = inner.Open();
            if (n == HookAfterOpen && Hook is { } hook)
                ((Microsoft.Data.Sqlite.SqliteConnection)conn).StateChange += (_, e) =>
                {
                    if (e.CurrentState == System.Data.ConnectionState.Closed) hook();
                };
            return conn;
        }
    }

    [Fact] // U8: taşımanın mirasa çevirdiği reverse_pending iş netleşir — çift düşüm yok
    public async Task Tasimanin_mirasa_cevirdigi_geri_alma_bekleyen_is_netlesir()
    {
        var db = FileDb();
        try
        {
            var copy = SeedCustomer(db, "ornek.musteri");
            var canonical = SeedCustomer(db, "Ornek.Musteri");
            var copyKey = Guid.NewGuid();
            // Kopyada bu satışın düşümü vardı ve geri alma niyeti diske inmişti (R4-02).
            var copyJob = db.Jobs.FindOrCreate(copy.Id, "session:s1", 250m);
            db.Jobs.BeginApply(copyJob.Id, copyKey).Should().BeTrue();
            db.Jobs.MarkApplied(copyJob.Id, copyKey, 0, 100m).Should().BeTrue();
            db.Jobs.BeginReversal(copyJob.Id, 0, copyKey, targetTotal: 250m).Should().BeTrue();
            db.Jobs.FindOrCreate(canonical.Id, "session:s1", 250m);           // hedefte aynı kapsam (created)

            db.Sync.RekeyToLocal(copy.Id, canonical.Id, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow)
                .Should().Be(RekeyResult.Rekeyed);
            var legacy = db.Jobs.GetOpenLegacies(canonical.Id).Should().ContainSingle().Subject;
            legacy.ScopeKey.Should().Be($"legacy:{copyKey:N}:{legacy.Id}");   // C4 incelemesi I-1: yapı gereği benzersiz
            legacy.State.Should().Be(PaymentJobState.ReversePending);

            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs, customers: db.Customers, busy: db.Busy);
            handler.PreviewBalance = 100m;

            (await sut.OpenWhatsAppAsync(canonical, 250m, T, "session:s1"))
                .Should().Be(PaymentRequestResult.Opened);

            handler.ReverseCalls.Should().ContainSingle().Which.Should().Be(copyKey,
                "kopyanın düşümü geri alınır");
            var keys = handler.AppliedBalanceBodies.Select(AppliedKey).ToList();
            keys.Should().HaveCount(2);
            keys[0].Should().Be(copyKey, "miras döngüsü önce eski anahtarı yeniden oynatır (ResultGuard sonucu reddeder)");
            keys[1].Should().NotBe(copyKey, "taze düşüm yeni anahtarla — sunucuda net tek düşüm");
            db.Jobs.GetOpenLegacies(canonical.Id).Should().BeEmpty();
            var hedef = db.Jobs.FindOrCreate(canonical.Id, "session:s1", 250m);
            hedef.State.Should().Be(PaymentJobState.Applied);
            hedef.ApplyKey.Should().Be(keys[1]);
            _launcher.LaunchedUrls.Should().ContainSingle().Which.Should().Contain("150%2C00", "250 − 100");
        }
        finally { Drop(db); }
    }

    [Fact] // U13: ödeme akışı sürerken taşıma bekler; iş kapatılıp yeniden adlandırılmaz
    public async Task Odeme_akisi_surerken_tasima_bekler()
    {
        var db = FileDb();
        try
        {
            var copy = SeedCustomer(db, "ornek.musteri");
            var canonical = SeedCustomer(db, "Ornek.Musteri");
            db.Jobs.FindOrCreate(canonical.Id, "session:s1", 250m);           // hedefte aynı kapsam
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs, customers: db.Customers, busy: db.Busy);
            handler.PreviewBalance = 100m;
            RekeyResult? duringFlow = null;
            handler.OnPreviewAsync = () =>
            {
                // Akış anahtarsız işi tutarken (FindOrCreate → … → BeginApply arası) push yanıtı geldi.
                duringFlow = db.Sync.RekeyToLocal(copy.Id, canonical.Id, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow);
                return Task.CompletedTask;
            };

            (await sut.OpenWhatsAppAsync(copy, 250m, T, "session:s1")).Should().Be(PaymentRequestResult.Opened);

            duringFlow.Should().Be(RekeyResult.Busy, "kiralı müşteri taşınmaz (U13)");
            var job = db.Jobs.FindOrCreate(copy.Id, "session:s1", 250m);
            job.ScopeKey.Should().Be("session:s1", "iş miras kapsamına alınıp kapatılmadı");
            job.State.Should().Be(PaymentJobState.Applied);
            Leased(db, copy.Id).Should().BeFalse("akış bitince kira bırakılır");

            // Kira bitti: sonraki tur taşır. Teslim edilmiş ama 100 düşülmüş iş AÇIK mirasa iner (ortak
            // DemoteToLegacy): hedefte aynı kapsamda iş var, sıradaki tıklama fazla düşümü geri alır.
            // Eskiden kapalı kalıyordu ve miras taraması onu hiç görmüyordu.
            db.Sync.RekeyToLocal(copy.Id, canonical.Id, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow)
                .Should().Be(RekeyResult.Rekeyed);
            db.Jobs.GetOpenLegacies(canonical.Id).Should().ContainSingle()
                .Which.PriorScopeKey.Should().Be("session:s1", "asıl kapsam göç 047 kolonunda");
        }
        finally { Drop(db); }
    }

    [Fact] // U12: pencere eski Id'yi tutuyordu — ödeme asıl kaydın işinde
    public async Task Tasinmis_Idyle_odeme_istegi_asil_kaydin_isinde_calisir()
    {
        var db = FileDb();
        try
        {
            var copy = SeedCustomer(db, "ornek.musteri");
            var canonical = SeedCustomer(db, "Ornek.Musteri");
            db.Sync.RekeyToLocal(copy.Id, canonical.Id, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow)
                .Should().Be(RekeyResult.Rekeyed);
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs, customers: db.Customers, busy: db.Busy);
            handler.PreviewBalance = 100m;

            (await sut.OpenWhatsAppAsync(copy, 250m, T, "session:s1")).Should().Be(PaymentRequestResult.Opened);

            using var conn = db.Factory.Open();
            Dapper.SqlMapper.ExecuteScalar<int>(conn, "SELECT COUNT(*) FROM PaymentJob WHERE CustomerId = @id", new { id = copy.Id })
                .Should().Be(0, "silinmiş Id'ye iş açılmaz");
            db.Jobs.FindOrCreate(canonical.Id, "session:s1", 250m).State.Should().Be(PaymentJobState.Applied);
        }
        finally { Drop(db); }
    }

    [Fact] // U12/U13: çözümle kiralama arasında taşınan müşteri — güncel Id kiralanır, tutar onun için okunur
    public async Task Cozumle_kiralama_arasinda_tasinan_musteri_guncel_Idyle_kiralanir_tutar_o_Id_icin_okunur()
    {
        var db = FileDb();
        try
        {
            var copy = SeedCustomer(db, "ornek.musteri");
            var canonical = SeedCustomer(db, "Ornek.Musteri");
            RekeyResult? betweenResolveAndLease = null;
            // Girişin İLK çözümü (kopya → kopya) bittiği an, kiralamadan ÖNCE push yanıtı taşır.
            var scripted = new ScriptedFactory(db.Factory)
            {
                HookAfterOpen = 1,
                Hook = () => betweenResolveAndLease = db.Sync.RekeyToLocal(
                    copy.Id, canonical.Id, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow),
            };
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs,
                customers: new CustomerRepository(scripted), busy: db.Busy);
            handler.PreviewBalance = 100m;
            var amountReads = new List<(string Id, bool Leased, bool CopyLeased)>();

            (await sut.OpenWhatsAppAsync(copy, person =>
                {
                    amountReads.Add((person.LeasedId, Leased(db, person.LeasedId), Leased(db, copy.Id)));
                    return 250m;
                }, T, "session:s1"))
                .Should().Be(PaymentRequestResult.Opened);

            betweenResolveAndLease.Should().Be(RekeyResult.Rekeyed, "kopya henüz kiralanmamıştı");
            amountReads.Should().ContainSingle().Which.Should().Be((canonical.Id, true, false),
                "tutar kiralanan GÜNCEL Id için, kira altında ve bir kez okunur; kopyanın kirası bırakıldı");
            var job = db.Jobs.FindOrCreate(canonical.Id, "session:s1", 0m);
            job.State.Should().Be(PaymentJobState.Applied);
            job.ProductTotal.Should().Be(250m);
            using var conn = db.Factory.Open();
            Dapper.SqlMapper.ExecuteScalar<int>(conn, "SELECT COUNT(*) FROM PaymentJob WHERE CustomerId = @id", new { id = copy.Id })
                .Should().Be(0, "silinmiş Id'ye iş açılmaz");
            Leased(db, canonical.Id).Should().BeFalse("akış bitince kira bırakılır");
        }
        finally { Drop(db); }
    }

    [Fact] // C4 incelemesi: kiralamadan sonraki hata kirayı sızdırmaz
    public async Task Kiralamadan_sonraki_cozum_hatasi_kirayi_birakir()
    {
        var db = FileDb();
        try
        {
            var customer = SeedCustomer(db, "ornek.musteri");
            // Girişin İKİNCİ çözümü (kiralamadan sonraki doğrulama) düşer. Açılış 1 = kiralamadan
            // önceki çözüm, açılış 2 = kiralamadan sonraki — düşen açılış anında kiranın gerçekten
            // alınmış olduğu ayrıca ölçülür (test kendiliğinden geçemesin).
            bool? leasedWhenFailing = null;
            var scripted = new ScriptedFactory(db.Factory)
            {
                FailOnOpen = 2,
                OnOpen = n => { if (n == 2) leasedWhenFailing = Leased(db, customer.Id); },
            };
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs,
                customers: new CustomerRepository(scripted), busy: db.Busy);
            handler.PreviewBalance = 100m;

            (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
                .Should().Be(PaymentRequestResult.BalanceUncertain, "M-1: giriş hatası mesajı engeller, uygulamayı düşürmez");

            leasedWhenFailing.Should().BeTrue("hata kiralamadan SONRA oldu");
            Leased(db, customer.Id).Should().BeFalse(
                "sızan kira müşteriyi yeniden başlatmaya dek meşgul tutardı — akış o öğede her turda Busy");
            handler.AppliedBalanceBodies.Should().BeEmpty();
            _launcher.LaunchedUrls.Should().BeEmpty();
        }
        finally { Drop(db); }
    }

    [Fact] // M-1: kiralamadan önceki çözüm düşerse genel hata kutusuna gidilmez
    public async Task Giris_cozumu_duserse_BalanceUncertain_doner_is_acilmaz()
    {
        var db = FileDb();
        try
        {
            var customer = SeedCustomer(db, "ornek.musteri");
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs,
                customers: new CustomerRepository(new ScriptedFactory(db.Factory) { FailOnOpen = 1 }),
                busy: db.Busy);
            handler.PreviewBalance = 100m;

            (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
                .Should().Be(PaymentRequestResult.BalanceUncertain);

            Leased(db, customer.Id).Should().BeFalse();
            _launcher.LaunchedUrls.Should().BeEmpty();
            using var conn = db.Factory.Open();
            Dapper.SqlMapper.ExecuteScalar<int>(conn, "SELECT COUNT(*) FROM PaymentJob").Should().Be(0);
        }
        finally { Drop(db); }
    }

    [Fact] // M-1: tutar okuması (çağıranın kodu) düşerse kira bırakılır, mesaj gitmez
    public async Task Tutar_okunamazsa_BalanceUncertain_doner_kira_birakilir()
    {
        var db = FileDb();
        try
        {
            var customer = SeedCustomer(db, "ornek.musteri");
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs, customers: db.Customers, busy: db.Busy);
            handler.PreviewBalance = 100m;

            (await sut.OpenWhatsAppAsync(customer,
                    _ => throw new InvalidOperationException("test: tutar okunamadı"), T, "session:s1"))
                .Should().Be(PaymentRequestResult.BalanceUncertain);

            Leased(db, customer.Id).Should().BeFalse();
            _launcher.LaunchedUrls.Should().BeEmpty();
            handler.AppliedBalanceBodies.Should().BeEmpty();
        }
        finally { Drop(db); }
    }

    [Fact] // I-3: çağıran (liste anlık görüntüsü bayat) tutarı reddederse hiçbir şey gönderilmez
    public async Task Cagiran_tutari_reddederse_ListStale_doner_istek_gitmez()
    {
        var db = FileDb();
        try
        {
            var customer = SeedCustomer(db, "ornek.musteri");
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs, customers: db.Customers, busy: db.Busy);
            handler.PreviewBalance = 100m;

            (await sut.OpenWhatsAppAsync(customer, _ => null, T, "session:s1"))
                .Should().Be(PaymentRequestResult.ListStale);

            Leased(db, customer.Id).Should().BeFalse();
            _launcher.LaunchedUrls.Should().BeEmpty();
            handler.AppliedBalanceBodies.Should().BeEmpty();
            using var conn = db.Factory.Open();
            Dapper.SqlMapper.ExecuteScalar<int>(conn, "SELECT COUNT(*) FROM PaymentJob").Should().Be(0);
        }
        finally { Drop(db); }
    }

    [Fact] // I-1: mesaj kiralanan satırın GÜNCEL telefonuna gider, kopyanın anlık görüntüsündekine değil
    public async Task Tasinmis_kopyayla_istek_asil_kaydin_guncel_telefonuna_gider()
    {
        var db = FileDb();
        try
        {
            var copy = SeedCustomer(db, "ornek.musteri");
            var canonical = SeedCustomer(db, "Ornek.Musteri");
            db.Sync.RekeyToLocal(copy.Id, canonical.Id, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow)
                .Should().Be(RekeyResult.Rekeyed);
            var current = db.Customers.GetById(canonical.Id)!;
            current.Phone.Should().NotBe(copy.Phone, "ön koşul: iki yazımın numarası farklı");
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs, customers: db.Customers, busy: db.Busy);
            handler.PreviewBalance = 100m;

            (await sut.OpenWhatsAppAsync(copy, 250m, T, "session:s1")).Should().Be(PaymentRequestResult.Opened);

            _launcher.LaunchedUrls.Single().Should().StartWith($"https://wa.me/{current.Phone![1..]}?text=",
                "mesaj asıl kaydın GÜNCEL telefonuna gitmeli");
        }
        finally { Drop(db); }
    }

    [Fact] // I-1: alıcı ödemeli bayrağı kiralanan satırdan — kopyanınkiyle kargo ücreti eklenmez
    public async Task Tasinmis_kopyayla_istek_alici_odemeyi_asil_kayittan_alir()
    {
        var settings = new AppSettings();
        settings.Shipping.FreeShippingThreshold = 5000m;
        settings.Shipping.ShippingFee = 150m;
        _store.Save(settings);
        var db = FileDb();
        try
        {
            var copy = MakeCustomer(TestPhone.NewE164(), id: Guid.NewGuid().ToString("N")) with { Username = "ornek.musteri" };
            db.Customers.Insert(copy);
            var canonical = MakeCustomer(TestPhone.NewE164(), recipientPaysActive: true, id: Guid.NewGuid().ToString("N"))
                with { Username = "Ornek.Musteri" };
            db.Customers.Insert(canonical);
            db.Sync.RekeyToLocal(copy.Id, canonical.Id, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow)
                .Should().Be(RekeyResult.Rekeyed);
            db.Customers.GetById(canonical.Id)!.RecipientPaysActive.Should().BeTrue("ön koşul");
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs, customers: db.Customers, busy: db.Busy);
            handler.PreviewBalance = 0m;

            (await sut.OpenWhatsAppAsync(copy, 250m, T, "session:s1")).Should().Be(PaymentRequestResult.Opened);

            db.Jobs.FindOrCreate(canonical.Id, "session:s1", 0m).ProductTotal.Should().Be(250m,
                "asıl kayıt alıcı ödemeli — kopyanın bayrağıyla 150 kargo eklenirdi");
        }
        finally { Drop(db); }
    }

    [Fact] // I-1 (KVKK): liste açıkken kişisel verisi silinen müşteriye eski telefonla mesaj gitmez
    public async Task Liste_acikken_kisisel_verisi_silinen_musteriye_mesaj_gitmez()
    {
        var db = FileDb();
        try
        {
            var snapshot = SeedCustomer(db, "ornek.musteri");          // pencere bu satırı (telefonuyla) tutuyor
            db.Customers.ScrubPersonalData(snapshot.Id).Should().Be(1);
            var (sut, handler) = MakeCloudSut(_store, _launcher, jobs: db.Jobs, customers: db.Customers, busy: db.Busy);
            handler.PreviewBalance = 0m;

            (await sut.OpenWhatsAppAsync(snapshot, 250m, T, "session:s1"))
                .Should().Be(PaymentRequestResult.PhoneRequired, "silinmiş kişinin eski telefonuna mesaj gitmemeli");

            _launcher.LaunchedUrls.Should().BeEmpty();
            handler.SentBodies.Should().BeEmpty();
            using var conn = db.Factory.Open();
            Dapper.SqlMapper.ExecuteScalar<int>(conn, "SELECT COUNT(*) FROM PaymentJob").Should().Be(0);
        }
        finally { Drop(db); }
    }

    [Fact] // U8 ikinci katman: kira olmasa da uçuştaki akış kapatılmış işe düşüm yazmaz
    public async Task Ucustaki_akisin_isi_kapatilirsa_dusum_yazilmaz_mesaj_gitmez()
    {
        var (sut, handler) = MakeCloudSut(_store, _launcher);
        handler.PreviewBalance = 100m;
        var customer = MakeCustomer(Telefon, id: Guid.NewGuid().ToString("N"));
        // Akış anahtarsız işi tutarken (FindOrCreate → … → BeginApply arası) iş kapatıldı —
        // taşımanın anahtarsız kopya işine yaptığı gibi (legacy:{Id}:{Id} + ClosedAt).
        handler.OnPreviewAsync = () =>
        {
            _jobs.Close(_jobs.Snapshot.Single().Id);
            return Task.CompletedTask;
        };

        (await sut.OpenWhatsAppAsync(customer, 250m, T, "session:s1"))
            .Should().Be(PaymentRequestResult.BalanceUncertain);

        handler.AppliedBalanceBodies.Should().BeEmpty("kapalı işe yazılan düşüm hiç uzlaşmaz, sonraki tıklama ikinci kez düşerdi");
        _launcher.LaunchedUrls.Should().BeEmpty();
        _jobs.Snapshot.Single().ApplyKey.Should().BeNull();
    }
}
