using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Y17 · Medya imzasının sınırı. Bölüm kapanınca LicenseServer yeni imzayı, mesajı, fotoğrafı ve gönderiyi ilk
/// istekte reddeder. R2'ye önceden verilmiş imza ise R2'de doğrulanır: kullanılmamış olsa da kendi süresi dolana dek
/// geçerlidir ve doğrudan teslim her istekte bölüm denetimi yapmaz. İmzalar gerçek R2 depolarıyla (yerel SigV4,
/// ağ yok) üretilir; doğrudan teslim sahte saatli bir kova çiftiyle sınanır.
/// </summary>
public class PanelMediaAccessTests
{
    private const string Photo = "image/jpeg";
    private const long PhotoSize = 200_000;

    private static readonly TimeSpan PutLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GetLifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Duyuru PUT/GET, sohbet GET ve katalog fotoğrafı PUT/GET imzaları alınır ama kullanılmaz. Sahip bölümleri
    /// kapatır (gerçek PUT). Aynı oturumun yeni adres, mesaj, fotoğraf ve gönderi istekleri 403 alır; yeni imza ve
    /// yeni satır yoktur. Stok görünümündeki kapak okuması izinli kalır ve ayrı sayılır. Eski imzaların ilk kullanımı
    /// iptalden sonradır: süre dolmadan R2 kabul eder, imza anından itibaren PUT için 10, GET için 5 dakika sonra
    /// reddeder. Eski PUT nesneyi kovaya koysa da kapalı bölümde iliştirme ve yayımlama 403 kalır.
    /// </summary>
    [Fact]
    public async Task KullanilmamisImza_YeniIstektenFarkliSonaErer()
    {
        await using var factory = new MediaFactory();
        var media = factory.Media;
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseId = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-1));
        const PanelSection granted =
            PanelSection.Announcements | PanelSection.WhatsApp | PanelSection.Catalog | PanelSection.Stock;
        var member = await InviteAsync(factory, owner, granted);
        var c = member.Client;

        // Önceki durum sahibin akışıyla: fotoğraflı duyuru, fotoğraflı ürün, medyalı sohbet mesajı.
        var postId = await OwnerPhotoPostAsync(owner, media);
        var (productId, photoKey) = await OwnerProductWithPhotoAsync(owner, media);
        var conversationId = await SeedChatAsync(factory, media, licenseId);

        // 1) Eleman beş imzayı alır, hiçbirini kullanmaz.
        var signedFrom = DateTimeOffset.UtcNow.AddSeconds(-1);
        var postUpload = await ReadAsync<UploadUrlBody>(await c.PostAsJsonAsync("/api/panel/posts/upload-url",
            new { type = "photo", sizeBytes = PhotoSize, contentType = Photo }));
        var postMedia = await ReadAsync<MediaUrlBody>(await c.GetAsync($"/api/panel/posts/{postId}/media-url"));
        var chat = await ReadAsync<List<MessageBody>>(
            await c.GetAsync($"/api/panel/whatsapp-conversations/{conversationId}/messages"));
        var photoUpload = await ReadAsync<PhotoUploadBody>(await c.PostAsJsonAsync(
            $"/api/panel/products/{productId}/photos/upload-url", new { contentType = Photo, sizeBytes = PhotoSize }));
        var photos = await ReadAsync<List<PhotoBody>>(await c.GetAsync($"/api/panel/products/{productId}/photos"));
        var signedTo = DateTimeOffset.UtcNow.AddSeconds(1);

        postUpload.ObjectKey.Should().StartWith(BroadcastMediaKeys.PostPrefix(licenseId));
        photoUpload.ObjectKey.Should().StartWith(BroadcastMediaKeys.ProductPhotoPrefix(licenseId, productId));
        var unused = new[]
        {
            new Unused("duyuru PUT", postUpload.UploadUrl, HttpMethod.Put, PutLifetime),
            new Unused("duyuru GET", postMedia.Url, HttpMethod.Get, GetLifetime),
            new Unused("sohbet GET", chat.Single().MediaUrl!, HttpMethod.Get, GetLifetime),
            new Unused("ürün PUT", photoUpload.UploadUrl, HttpMethod.Put, PutLifetime),
            new Unused("ürün GET", photos.Single().Url, HttpMethod.Get, GetLifetime),
        };
        foreach (var u in unused)
        {
            var sig = PresignedUrl.Parse(u.Url);
            sig.Algorithm.Should().Be("AWS4-HMAC-SHA256", u.Name);
            sig.Signature.Should().NotBeNullOrEmpty(u.Name);
            ExpectLifetime(sig, u.Lifetime, $"{u.Name} gerçek imzalama süresi");
            sig.SignedAt.Should().BeOnOrAfter(signedFrom.AddSeconds(-1)).And.BeOnOrBefore(signedTo, u.Name);
            media.Find(u.Url)!.Method.Should().Be(u.Method, u.Name);
        }
        postMedia.ExpiresAt.Should().BeCloseTo(PresignedUrl.Parse(postMedia.Url).ExpiresAt, TimeSpan.FromSeconds(2));

        // 2) Sahip duyuru, WhatsApp ve katalog bölümlerini kapatır; yalnız stok kalır.
        await SetPermissionsAsync(owner, member.Id, granted, PanelSection.Stock);
        var signedBefore = media.Signed.Count;
        var counts = await CountRowsAsync(factory);

        foreach (var (what, send) in new (string, Func<Task<HttpResponseMessage>>)[]
                 {
                     ("yeni duyuru adresi", () => c.PostAsJsonAsync("/api/panel/posts/upload-url",
                         new { type = "photo", sizeBytes = PhotoSize, contentType = Photo })),
                     ("duyuru medyası", () => c.GetAsync($"/api/panel/posts/{postId}/media-url")),
                     ("duyuru listesi", () => c.GetAsync("/api/panel/posts")),
                     ("duyuru yayımlama", () => c.PostAsJsonAsync("/api/panel/posts", PhotoPost(postUpload.ObjectKey))),
                     ("sohbet mesajları", () => c.GetAsync($"/api/panel/whatsapp-conversations/{conversationId}/messages")),
                     ("mesaj gönderimi", () => c.PostAsJsonAsync(
                         $"/api/panel/whatsapp-conversations/{conversationId}/send", new { text = "Merhaba" })),
                     ("yeni ürün fotoğrafı adresi", () => c.PostAsJsonAsync(
                         $"/api/panel/products/{productId}/photos/upload-url",
                         new { contentType = Photo, sizeBytes = PhotoSize })),
                     ("ürün fotoğrafları", () => c.GetAsync($"/api/panel/products/{productId}/photos")),
                     ("ürün fotoğrafı iliştirme", () => c.PostAsJsonAsync($"/api/panel/products/{productId}/photos",
                         new { objectKey = photoUpload.ObjectKey, width = 800, height = 800 })),
                     ("katalog ürünü", () => c.GetAsync($"/api/panel/products/{productId}?view=catalog")),
                 })
        {
            await ExpectSectionForbiddenAsync(await send(), what);
        }
        media.Signed.Count.Should().Be(signedBefore, "kapalı bölümde yeni imza üretilmez");
        (await CountRowsAsync(factory)).Should().Be(counts, "kapalı bölümde duyuru, fotoğraf ve mesaj eklenmez");

        // Stok görünümünün kapak okuması izinli kalır: tek yeni imza, o da kapak için kısa ömürlü GET.
        var stock = await ReadAsync<JsonElement>(await c.GetAsync("/api/panel/products?view=stock"));
        stock.GetProperty("items").EnumerateArray().Single().GetProperty("coverUrl").GetString()
            .Should().NotBeNullOrEmpty();
        var cover = media.Signed.Skip(signedBefore).Should().ContainSingle("yalnız stok kapağı imzalanır").Which;
        cover.Method.Should().Be(HttpMethod.Get);
        cover.Key.Should().Be(photoKey);
        ExpectLifetime(PresignedUrl.Parse(cover.Url), GetLifetime, "stok kapağı");
        signedBefore = media.Signed.Count;

        // 3) Eski imzaların İLK kullanımı iptalden sonra: R2 süre dolana dek kabul eder (bölüm sormaz).
        foreach (var u in unused)
        {
            var at = PresignedUrl.Parse(u.Url).SignedAt;
            media.Deliver(u.Url, u.Method, at.AddMinutes(1)).Should().Be(Delivery.Ok, $"{u.Name} ilk kullanım");
            media.Deliver(u.Url, u.Method, at + u.Lifetime - TimeSpan.FromSeconds(1))
                .Should().Be(Delivery.Ok, $"{u.Name} süre dolmadan");
            media.Deliver(u.Url, u.Method, at + u.Lifetime + TimeSpan.FromSeconds(1))
                .Should().Be(Delivery.Expired, $"{u.Name} imzadan {u.Lifetime.TotalMinutes} dakika sonra");
        }

        // Aynı anda (imzadan 6 dakika sonra) GET'ler ölü, PUT'lar hâlâ geçerli: ömürler ayrı.
        foreach (var u in unused)
        {
            var expected = u.Method == HttpMethod.Put ? Delivery.Ok : Delivery.Expired;
            media.Deliver(u.Url, u.Method, PresignedUrl.Parse(u.Url).SignedAt.AddMinutes(6))
                .Should().Be(expected, u.Name);
        }

        // 4) Eski PUT nesneyi kovaya koydu; kapalı bölümde iliştirme ve yayımlama yine 403, satır eklenmez.
        media.Contains(postUpload.ObjectKey).Should().BeTrue();
        media.Contains(photoUpload.ObjectKey).Should().BeTrue();
        await ExpectSectionForbiddenAsync(
            await c.PostAsJsonAsync("/api/panel/posts", PhotoPost(postUpload.ObjectKey)), "yayımlama");
        await ExpectSectionForbiddenAsync(await c.PostAsJsonAsync($"/api/panel/products/{productId}/photos",
            new { objectKey = photoUpload.ObjectKey, width = 800, height = 800 }), "iliştirme");
        (await CountRowsAsync(factory)).Should().Be(counts);
        media.Signed.Count.Should().Be(signedBefore);

        // Ret bölümden: sahibin aynı istekleri yeni imza alır.
        using (var ownerMedia = await owner.GetAsync($"/api/panel/posts/{postId}/media-url"))
            ownerMedia.StatusCode.Should().Be(HttpStatusCode.OK);
        media.Signed.Count.Should().Be(signedBefore + 1);
    }

    /// <summary>
    /// Sahte saatli kova çiftinin kendisi: süreyi imzalı adresten okur, kaydetmediği adresi ve yanlış fiili reddeder.
    /// Süreyi yok sayan bir çift, yukarıdaki testte süre sonrasını kabul ederdi. Sınır adresin kendi süresinden
    /// hesaplanır (bkz. <see cref="ExpectLifetime"/>).
    /// </summary>
    [Fact]
    public async Task SahteKova_SureyiImzadanOkur()
    {
        using var media = new SignedMediaStore();
        var key = BroadcastMediaKeys.PostKey(Guid.NewGuid(), Guid.NewGuid());
        var put = await media.CreateUploadUrlAsync(key, Photo, PhotoSize);
        var sig = PresignedUrl.Parse(put);
        ExpectLifetime(sig, PutLifetime, "duyuru PUT");
        var at = sig.SignedAt;

        media.Deliver(put, HttpMethod.Get, at).Should().Be(Delivery.Rejected, "PUT imzası okuma açmaz");
        media.Deliver(put + "0", HttpMethod.Put, at).Should().Be(Delivery.Rejected, "bozuk imza");
        media.Deliver(put, HttpMethod.Put, at + sig.Lifetime + TimeSpan.FromSeconds(1)).Should().Be(Delivery.Expired);
        media.Contains(key).Should().BeFalse("süresi dolmuş PUT nesne yazmaz");
        media.Deliver(put, HttpMethod.Put, at + sig.Lifetime).Should().Be(Delivery.Ok);
        (await media.HeadAsync(key)).Should().Be(new MediaObjectInfo(PhotoSize, Photo, at + sig.Lifetime));

        var wa = await ((IWhatsAppMediaStore)media).CreateDownloadUrlAsync(
            $"{WhatsAppMediaKeys.LicensePrefix(Guid.NewGuid())}x.jpg", TimeSpan.FromMinutes(5));
        media.Deliver(wa, HttpMethod.Get, PresignedUrl.Parse(wa).SignedAt).Should().Be(Delivery.NotFound);
    }

    // ---- ortak parçalar (Y17 duyuru testi de kullanır) ----

    internal static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    internal sealed record Member(Guid Id, HttpClient Client);
    private sealed record OperatorBody(Guid Id);
    private sealed record LoginBody(string Token);
    private sealed record UploadUrlBody(string UploadUrl, string ObjectKey, DateTimeOffset ExpiresAt);
    private sealed record MediaUrlBody(string Url, DateTimeOffset ExpiresAt);
    private sealed record MessageBody(Guid Id, string? MediaUrl);
    private sealed record PhotoUploadBody(string ObjectKey, string UploadUrl);
    private sealed record PhotoBody(Guid Id, string ObjectKey, string Url);
    private sealed record CreatedBody(Guid Id);
    private sealed record Unused(string Name, string Url, HttpMethod Method, TimeSpan Lifetime);
    private sealed record RowCounts(int Posts, int Photos, int Messages);

    /// <summary>İki medya deposunun yerine <see cref="SignedMediaStore"/> ve kutucuklu lisansın panel eşiği.</summary>
    private sealed class MediaFactory : OperatorPanelApiFactory
    {
        public SignedMediaStore Media { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<IBroadcastMediaStorage>(Media);
                s.AddSingleton<IWhatsAppMediaStore>(Media);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Media.Dispose();
        }
    }

    private static object PhotoPost(string objectKey) => new
    {
        type = "photo",
        textBody = (string?)null,
        media = new { objectKey, contentType = Photo, sizeBytes = PhotoSize, durationSec = (int?)null, width = 800, height = 800 },
    };

    private static async Task<Guid> OwnerPhotoPostAsync(HttpClient owner, SignedMediaStore media)
    {
        var upload = await ReadAsync<UploadUrlBody>(await owner.PostAsJsonAsync("/api/panel/posts/upload-url",
            new { type = "photo", sizeBytes = PhotoSize, contentType = Photo }));
        media.Deliver(upload.UploadUrl, HttpMethod.Put, DateTimeOffset.UtcNow).Should().Be(Delivery.Ok);
        return (await ReadAsync<CreatedBody>(
            await owner.PostAsJsonAsync("/api/panel/posts", PhotoPost(upload.ObjectKey)), HttpStatusCode.Created)).Id;
    }

    private static async Task<(Guid ProductId, string PhotoKey)> OwnerProductWithPhotoAsync(
        HttpClient owner, SignedMediaStore media)
    {
        var product = await ReadAsync<CreatedBody>(await owner.PostAsJsonAsync("/api/panel/products", new
        {
            name = "Fotoğraflı ürün", code = (string?)null, categoryId = (Guid?)null,
            defaultPrice = 100m, cost = (decimal?)null,
            axis1Name = (string?)null, axis1Role = (int?)null,
            axis2Name = (string?)null, axis2Role = (int?)null,
        }), HttpStatusCode.Created);
        var upload = await ReadAsync<PhotoUploadBody>(await owner.PostAsJsonAsync(
            $"/api/panel/products/{product.Id}/photos/upload-url", new { contentType = Photo, sizeBytes = PhotoSize }));
        media.Deliver(upload.UploadUrl, HttpMethod.Put, DateTimeOffset.UtcNow).Should().Be(Delivery.Ok);
        await ReadAsync<PhotoBody>(await owner.PostAsJsonAsync($"/api/panel/products/{product.Id}/photos",
            new { objectKey = upload.ObjectKey, width = 800, height = 800 }), HttpStatusCode.Created);
        return (product.Id, upload.ObjectKey);
    }

    /// <summary>Lisansın tek sohbeti ve kovada dosyası olan medyalı gelen mesajı.</summary>
    private static async Task<Guid> SeedChatAsync(ApiFactory factory, SignedMediaStore media, Guid licenseId)
    {
        var now = DateTimeOffset.UtcNow;
        var key = $"{WhatsAppMediaKeys.LicensePrefix(licenseId)}{now:yyyy}/{now:MM}/{Guid.NewGuid():N}.jpg";
        await ((IWhatsAppMediaStore)media).SaveAsync(key, [1, 2, 3], Photo);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var conversationId = Guid.NewGuid();
        db.WaConversations.Add(new WaConversation
        {
            Id = conversationId, LicenseId = licenseId, CustomerPhone = TestPhone.NewE164()[1..],
            PhoneNumberId = $"PNID_{Guid.NewGuid():N}"[..15], ProfileName = "Müşteri", Status = "open",
            LastMessageAt = now.AddMinutes(-5), LastInboundAt = now.AddMinutes(-5), CreatedAt = now.AddDays(-1),
        });
        db.WaMessages.Add(new WaMessage
        {
            Id = Guid.NewGuid(), ConversationId = conversationId, LicenseId = licenseId,
            WamId = $"wamid.{Guid.NewGuid():N}", Direction = "in", Type = "image", Status = "received",
            MediaR2Key = key, MediaMimeType = Photo, MediaSizeBytes = 3,
            Timestamp = now.AddMinutes(-5), CreatedAt = now.AddMinutes(-5),
        });
        await db.SaveChangesAsync();
        return conversationId;
    }

    private static async Task<RowCounts> CountRowsAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return new RowCounts(
            await db.BroadcastPosts.CountAsync(), await db.ProductPhotos.CountAsync(), await db.WaMessages.CountAsync());
    }

    internal static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId, DateTimeOffset issuedAt)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = issuedAt, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>Davetle açık seçim: bağlı lisansın kutucukları açılır, eleman güncel panel başlığıyla giriş yapar.</summary>
    internal static async Task<Member> InviteAsync(ApiFactory factory, HttpClient owner, PanelSection sections)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using var invite = await owner.PostAsJsonAsync("/api/panel/operators",
            new { email, name = "Ekip", password, role = OperatorRoles.Staff, permissions = PanelSections.Keys(sections) });
        var raw = await invite.Content.ReadAsStringAsync();
        invite.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        var id = JsonSerializer.Deserialize<OperatorBody>(raw, Web)!.Id;

        var client = factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var token = (await login.Content.ReadFromJsonAsync<LoginBody>(Web))!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Member(id, client);
    }

    /// <summary>Sahibin gerçek düzenleme isteği (Y09): beklenen seçim tutmazsa 409 olur, test düşer.</summary>
    internal static async Task SetPermissionsAsync(
        HttpClient owner, Guid operatorId, PanelSection expected, PanelSection permissions)
    {
        using var resp = await owner.PutAsJsonAsync($"/api/panel/operators/{operatorId}/permissions", new
        {
            permissions = PanelSections.Keys(permissions),
            expectedPermissions = PanelSections.Keys(expected),
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    internal static async Task<T> ReadAsync<T>(HttpResponseMessage resp, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(expected,
                $"{resp.RequestMessage?.Method} {resp.RequestMessage?.RequestUri}: {raw}");
            return JsonSerializer.Deserialize<T>(raw, Web)!;
        }
    }

    internal static async Task ExpectSectionForbiddenAsync(HttpResponseMessage resp, string what)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{what}: {raw}");
            JsonDocument.Parse(raw).RootElement.GetProperty("title").GetString()
                .Should().Be(PanelAccessFilter.SectionForbiddenTitle, what);
        }
    }

    /// <summary>
    /// İmzalı adresin süresi istenenden en çok bir saniye kısa olabilir. Depo bitişi kendi saatiyle verir
    /// (<c>Expires = UtcNow + süre</c>); SDK <c>X-Amz-Expires</c>'ı bu bitişten imzalarken okuduğu saati çıkarıp
    /// yuvarlayarak yazar. İki okuma arasındaki duraklama yarım saniyeyi aşarsa (yük altında) süre bir saniye kısalır;
    /// üretimde zararsız. Bu yüzden teslim sınırları adresin kendi süresinden hesaplanır, istenen süre yalnız bu aralıkla
    /// denetlenir. Bir buçuk saniyeyi aşan duraklama süreyi iki saniye kısaltır ve bu denetimi düşürür.
    /// </summary>
    private static void ExpectLifetime(PresignedUrl sig, TimeSpan requested, string because)
        => sig.Lifetime.Should().BeGreaterThanOrEqualTo(requested - TimeSpan.FromSeconds(1), because)
            .And.BeLessThanOrEqualTo(requested, because);

    /// <summary>SigV4 sorgu imzalı adresin R2'nin baktığı alanları.</summary>
    internal sealed record PresignedUrl(string Algorithm, string Signature, DateTimeOffset SignedAt, TimeSpan Lifetime)
    {
        public DateTimeOffset ExpiresAt => SignedAt + Lifetime;

        public static PresignedUrl Parse(string url)
        {
            var q = QueryHelpers.ParseQuery(new Uri(url).Query);
            return new PresignedUrl(
                q["X-Amz-Algorithm"].ToString(),
                q["X-Amz-Signature"].ToString(),
                DateTimeOffset.ParseExact(q["X-Amz-Date"].ToString(), "yyyyMMdd'T'HHmmss'Z'",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                TimeSpan.FromSeconds(int.Parse(q["X-Amz-Expires"].ToString(), CultureInfo.InvariantCulture)));
        }
    }

    internal enum Delivery { Ok, Expired, Rejected, NotFound }

    /// <summary>
    /// İki medya deposunun test çifti. İmzaları gerçek <see cref="R2BroadcastMediaStorage"/> ve
    /// <see cref="R2WhatsAppMediaStore"/> üretir: AWS SDK SigV4 imzasını yerelde hesaplar, ağa çıkmaz. Kimlik
    /// bilgileri her çiftte rastgele üretilir. Nesneler bellekte durur.
    /// <see cref="Deliver"/> panelin R2'ye doğrudan isteğini verilen saatte canlandırır: yalnız bu çiftin imzaladığı
    /// adresi, imzalandığı fiille ve adresin kendi <c>X-Amz-Date</c> + <c>X-Amz-Expires</c> penceresinde kabul eder.
    /// R2 gibi bölüm veya oturum sormaz. İmzalar yalnız test içinde tutulur.
    /// </summary>
    internal sealed class SignedMediaStore : IBroadcastMediaStorage, IWhatsAppMediaStore, IDisposable
    {
        public sealed record SignedRequest(string Url, HttpMethod Method, string Key, string? ContentType, long Size);

        private readonly R2BroadcastMediaStorage _broadcast;
        private readonly R2WhatsAppMediaStore _whatsApp;
        private readonly StubBroadcastMediaStorage _objects = new(NullLogger<StubBroadcastMediaStorage>.Instance);
        private readonly List<SignedRequest> _signed = [];

        public SignedMediaStore()
        {
            var options = new R2Options
            {
                AccountId = Guid.NewGuid().ToString("N"),
                AccessKeyId = $"ak-{Guid.NewGuid():N}",
                SecretAccessKey = $"sk-{Guid.NewGuid():N}{Guid.NewGuid():N}",
                BucketName = $"b-{Guid.NewGuid():N}",
            };
            _broadcast = new R2BroadcastMediaStorage(options, NullLogger<R2BroadcastMediaStorage>.Instance);
            _whatsApp = new R2WhatsAppMediaStore(options);
        }

        public IReadOnlyList<SignedRequest> Signed
        {
            get { lock (_signed) return _signed.ToList(); }
        }

        public SignedRequest? Find(string url)
        {
            lock (_signed) return _signed.LastOrDefault(s => s.Url == url);
        }

        public bool Contains(string key) => _objects.HeadAsync(key).GetAwaiter().GetResult() is not null;

        public Delivery Deliver(string url, HttpMethod method, DateTimeOffset at)
        {
            var signed = Find(url);
            if (signed is null || signed.Method != method) return Delivery.Rejected;
            if (at > PresignedUrl.Parse(url).ExpiresAt) return Delivery.Expired;
            if (method == HttpMethod.Put)
            {
                _objects.Seed(signed.Key, signed.Size, signed.ContentType!, at);
                return Delivery.Ok;
            }
            return Contains(signed.Key) ? Delivery.Ok : Delivery.NotFound;
        }

        private string Record(string url, HttpMethod method, string key, string? contentType = null, long size = 0)
        {
            lock (_signed) _signed.Add(new SignedRequest(url, method, key, contentType, size));
            return url;
        }

        public async Task<string> CreateUploadUrlAsync(
            string objectKey, string contentType, long sizeBytes, CancellationToken ct = default)
            => Record(await _broadcast.CreateUploadUrlAsync(objectKey, contentType, sizeBytes, ct),
                HttpMethod.Put, objectKey, contentType, sizeBytes);

        public async Task<string> CreateDownloadUrlAsync(string objectKey, CancellationToken ct = default)
            => Record(await _broadcast.CreateDownloadUrlAsync(objectKey, ct), HttpMethod.Get, objectKey);

        public async Task<string> CreateDownloadUrlAsync(
            string objectKey, TimeSpan? expiry = null, CancellationToken ct = default)
            => Record(await _whatsApp.CreateDownloadUrlAsync(objectKey, expiry, ct), HttpMethod.Get, objectKey);

        public Task<MediaObjectInfo?> HeadAsync(string objectKey, CancellationToken ct = default)
            => _objects.HeadAsync(objectKey, ct);

        public Task DeleteAsync(string objectKey, CancellationToken ct = default) => _objects.DeleteAsync(objectKey, ct);

        public Task<IReadOnlyList<MediaObjectListing>> ListAsync(string prefix, CancellationToken ct = default)
            => _objects.ListAsync(prefix, ct);

        public Task<IReadOnlyList<MediaDeleteFailure>> DeleteObjectsAsync(
            IReadOnlyList<string> keys, CancellationToken ct = default) => _objects.DeleteObjectsAsync(keys, ct);

        public Task<string> SaveAsync(string objectKey, byte[] bytes, string contentType, CancellationToken ct = default)
        {
            _objects.Seed(objectKey, bytes.Length, contentType);
            return Task.FromResult(objectKey);
        }

        public async Task<IReadOnlyList<string>> ListLicenseObjectsAsync(Guid licenseId, CancellationToken ct = default)
            => (await _objects.ListAsync(WhatsAppMediaKeys.LicensePrefix(licenseId), ct)).Select(o => o.Key).ToList();

        public void Dispose()
        {
            _broadcast.Dispose();
            _whatsApp.Dispose();
        }
    }
}
