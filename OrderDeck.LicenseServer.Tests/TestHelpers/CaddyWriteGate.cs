using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Volumes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Y32 · İzlenen <c>deploy/Caddyfile</c>'ı compose'taki Caddy imajında çalıştıran yalıtılmış ön yüz. Dosyadan snippet'ler
/// ve iki site bloğu (<c>license.orderdeckapp.com</c>, ters vekilli <c>orderdeckapp.com</c>) olduğu gibi alınır; yalnız
/// adresler düz HTTP'ye ve <c>license-server:8080</c> sınama aktarıcısının kapısına çevrilir. Kabul işareti compose'taki gibi
/// ayrı, kalıcı bir <c>/data</c> biriminde durur: konteyner yeniden yaratılsa da kalır.
/// <para>Aktarıcı (<see cref="Hits"/>) Caddy ile sunucu arasında durur ve uygulamaya ulaşan her isteği kaydeder; hedefi
/// değiştirmek imaj değişimini (X ↔ A ↔ B) Caddy yapılandırmasına dokunmadan canlandırır.</para>
/// </summary>
public sealed class CaddyWriteGate : IAsyncDisposable
{
    public const string LicenseHost = "license.orderdeckapp.com";
    public const string SiteHost = "orderdeckapp.com";
    public const string Snippet = "eleman_yetki_yazma_engeli";
    public const string MarkerDirectory = "/data/orderdeck";
    public const string Marker = MarkerDirectory + "/eleman-yetki-gecisi-kabul";
    public const string Upstream = "license-server:8080";

    private readonly Relay _relay;
    private readonly IVolume _data;
    private readonly string _image;
    private readonly byte[] _config;
    private IContainer _caddy = null!;
    private bool _dataCreated;

    private CaddyWriteGate(Relay relay, IVolume data, string image, byte[] config)
    {
        _relay = relay;
        _data = data;
        _image = image;
        _config = config;
    }

    /// <summary>Caddy'ye verilen yapılandırma (teşhis için).</summary>
    public string Config => Encoding.UTF8.GetString(_config);

    /// <summary>Compose'taki Caddy imajı.</summary>
    public string Image => _image;

    /// <summary>Aktarıcıya, yani uygulamaya ulaşan istekler (yöntem, ham hedef).</summary>
    public IReadOnlyList<RelayHit> Hits => _relay.Hits;

    /// <summary>Caddy'nin arkasındaki sunucu; null iken aktarıcı 502 döner.</summary>
    public Uri? Target
    {
        get => _relay.Target;
        set => _relay.Target = value;
    }

    public static async Task<CaddyWriteGate> StartAsync()
    {
        var caddyfile = File.ReadAllText(FindRepoFile("deploy/Caddyfile"));
        var compose = File.ReadAllText(FindRepoFile("deploy/docker-compose.yml"));
        var image = Regex.Match(compose, @"^\s+image:\s*(caddy:\S+)\s*$", RegexOptions.Multiline).Groups[1].Value;
        if (image.Length == 0) throw new InvalidOperationException("Compose'ta Caddy imajı bulunamadı.");
        if (!Regex.IsMatch(compose, @"^\s+-\s*caddy_data:/data\s*$", RegexOptions.Multiline))
            throw new InvalidOperationException("Compose'ta caddy_data:/data birimi bulunamadı; işaret kalıcı olmaz.");

        var relay = await Relay.StartAsync();
        var data = new VolumeBuilder().WithName($"y32-caddy-data-{Guid.NewGuid():N}").Build();
        var gate = new CaddyWriteGate(relay, data, image, Encoding.UTF8.GetBytes(BuildConfig(caddyfile, relay.Port)));
        try
        {
            await data.CreateAsync();
            gate._dataCreated = true;
            gate._caddy = await gate.StartContainerAsync();
            return gate;
        }
        catch
        {
            await gate.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Gerçek dosyadan yalıtılmış yapılandırma: bütün snippet'ler ve iki site bloğu metin olarak aynen; global blok yerine
    /// yalnız <c>auto_https off</c> (sertifika yok). Değişen tek şey adres ve ters vekilin kapısı.
    /// </summary>
    public static string BuildConfig(string caddyfile, int relayPort)
    {
        var text = caddyfile.Replace("\r\n", "\n");
        var config = new StringBuilder("{\n\tauto_https off\n}\n\n");
        var snippets = Regex.Matches(text, @"^\([\w-]+\) \{\n.*?^\}\n", RegexOptions.Multiline | RegexOptions.Singleline);
        // DİKKAT (Y33): geçici snippet Caddyfile'dan silinirken bu şart gevşetilmeli; sınıf SİLİNMEZ, çünkü kalıcı
        // EmailLinkRoutingTests de izlenen Caddyfile'ı bu ön yüzle çalıştırıyor.
        if (!snippets.Any(m => m.Value.StartsWith($"({Snippet}) {{", StringComparison.Ordinal)))
            throw new InvalidOperationException($"Caddyfile'da ({Snippet}) snippet'i yok.");
        foreach (Match snippet in snippets) config.Append(snippet.Value).Append('\n');
        foreach (var host in new[] { LicenseHost, SiteHost })
        {
            var block = Regex.Match(text, $@"^{Regex.Escape(host)} \{{\n(?<body>.*?)^\}}\n",
                RegexOptions.Multiline | RegexOptions.Singleline);
            if (!block.Success) throw new InvalidOperationException($"Caddyfile'da {host} bloğu yok.");
            var body = block.Groups["body"].Value;
            if (!body.Contains($"reverse_proxy {Upstream}", StringComparison.Ordinal))
                throw new InvalidOperationException($"{host} bloğunda {Upstream} ters vekili yok.");
            config.Append($"http://{host}:80 {{\n")
                .Append(body.Replace(Upstream, $"license-server:{relayPort}", StringComparison.Ordinal))
                .Append("}\n\n");
        }
        return config.ToString();
    }

    /// <summary><c>license.orderdeckapp.com</c> bloğunun gövdesi (import sırası denetimi için).</summary>
    public static string LicenseBlock(string caddyfile) =>
        Regex.Match(caddyfile.Replace("\r\n", "\n"), $@"^{Regex.Escape(LicenseHost)} \{{\n(?<body>.*?)^\}}\n",
            RegexOptions.Multiline | RegexOptions.Singleline).Groups["body"].Value;

    private async Task<IContainer> StartContainerAsync()
    {
        var container = new ContainerBuilder(_image)
            .WithExtraHost("license-server", "host-gateway")
            .WithPortBinding(80, true)
            .WithResourceMapping(_config, "/etc/caddy/Caddyfile")
            .WithVolumeMount(_data, "/data")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("serving initial configuration"))
            .Build();
        try
        {
            await container.StartAsync();
            return container;
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    /// <summary>Caddy'yi aynı yapılandırmayla yeniden yükler (CI'ın Caddyfile senkronundaki <c>caddy reload</c>).</summary>
    public async Task ReloadAsync()
    {
        var result = await _caddy.ExecAsync(["caddy", "reload", "--config", "/etc/caddy/Caddyfile",
            "--adapter", "caddyfile", "--force"]);
        if (result.ExitCode != 0) throw new InvalidOperationException($"caddy reload başarısız: {result.Stderr}");
    }

    /// <summary>Konteyneri siler ve aynı birimle yeniden yaratır (imaj ya da konteyner değişimi).</summary>
    public async Task RecreateAsync()
    {
        await _caddy.DisposeAsync();
        _caddy = await StartContainerAsync();
    }

    /// <summary>Kabul işaretini yayın tarafının komutuyla koyar ya da siler.</summary>
    public async Task SetMarkerAsync(bool present)
    {
        var command = present ? $"mkdir -p {MarkerDirectory} && touch {Marker}" : $"rm -f {Marker}";
        var result = await _caddy.ExecAsync(["sh", "-c", command]);
        if (result.ExitCode != 0) throw new InvalidOperationException($"İşaret komutu başarısız: {result.Stderr}");
    }

    /// <summary>Konteynerdeki bir dosya (ör. <c>/var/log/caddy/web-access.log</c>); yoksa Testcontainers hata atar.</summary>
    public async Task<string> ReadFileAsync(string path) => Encoding.UTF8.GetString(await _caddy.ReadFileAsync(path));

    /// <summary>Caddy üzerinden giden, <c>Host</c> başlığı lisans sunucusu olan istemci.</summary>
    public HttpClient CreateClient(string host = LicenseHost)
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri($"http://{_caddy.Hostname}:{_caddy.GetMappedPublicPort(80)}"),
        };
        client.DefaultRequestHeaders.Host = host;
        return client;
    }

    /// <summary>
    /// Hedefi olduğu gibi (harf, çift eğik çizgi, nokta bölümü, yüzde kodu) gönderen ham HTTP/1.1 isteği. .NET'in
    /// <see cref="Uri"/>'si bu biçimlerin bir kısmını düzelteceği için soket kullanılır.
    /// </summary>
    public async Task<RawResponse> RawAsync(string method, string target, string? bearer = null, object? body = null,
        IEnumerable<(string Name, string Value)>? headers = null, string host = LicenseHost)
    {
        var payload = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var head = new StringBuilder($"{method} {target} HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n");
        if (bearer is not null) head.Append($"Authorization: Bearer {bearer}\r\n");
        foreach (var (name, value) in headers ?? []) head.Append($"{name}: {value}\r\n");
        if (body is not null) head.Append("Content-Type: application/json\r\n");
        head.Append($"Content-Length: {payload.Length}\r\n\r\n");

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(_caddy.Hostname, _caddy.GetMappedPublicPort(80));
        await using var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
        await stream.WriteAsync(payload);
        using var buffer = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await stream.CopyToAsync(buffer, timeout.Token);
        return RawResponse.Parse(buffer.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        if (_caddy is not null) await _caddy.DisposeAsync();
        // Birim yalnız oluşturulduysa silinir; kalırsa Testcontainers'ın temizleyicisi (Ryuk) etiketinden kaldırır.
        if (_dataCreated) await _data.DeleteAsync();
        await _relay.DisposeAsync();
    }

    private static string FindRepoFile(string relativePath)
    {
        var parts = relativePath.Split('/');
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, Path.Combine(parts));
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"{relativePath} bulunamadı ({AppContext.BaseDirectory} klasöründen yukarı arandı).");
    }

    public sealed record RelayHit(string Method, string Target);

    /// <summary>Ham yanıt: durum, başlıklar (küçük harf ad) ve gövde.</summary>
    public sealed record RawResponse(int Status, IReadOnlyDictionary<string, string> Headers, string Body)
    {
        /// <summary>Problem gövdesinin <c>title</c> alanı; gövde JSON değilse null.</summary>
        public string? Title
        {
            get
            {
                if (!Body.TrimStart().StartsWith('{')) return null;
                using var doc = JsonDocument.Parse(Body);
                return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
            }
        }

        public static RawResponse Parse(byte[] raw)
        {
            var split = IndexOf(raw, "\r\n\r\n"u8);
            if (split < 0) throw new InvalidOperationException("Yanıt başlığı tamamlanmadı.");
            var lines = Encoding.ASCII.GetString(raw, 0, split).Split("\r\n");
            var status = int.Parse(lines[0].Split(' ')[1]);
            var headers = lines.Skip(1).Select(l => l.Split(':', 2))
                .GroupBy(p => p[0].Trim().ToLowerInvariant())
                .ToDictionary(g => g.Key, g => string.Join(",", g.Select(p => p[1].Trim())));
            var body = raw.AsSpan(split + 4).ToArray();
            if (headers.TryGetValue("transfer-encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                body = Dechunk(body);
            return new RawResponse(status, headers, Encoding.UTF8.GetString(body));
        }

        private static byte[] Dechunk(byte[] body)
        {
            using var output = new MemoryStream();
            var position = 0;
            while (true)
            {
                var end = IndexOf(body.AsSpan(position), "\r\n"u8);
                var size = Convert.ToInt32(Encoding.ASCII.GetString(body, position, end).Split(';')[0].Trim(), 16);
                position += end + 2;
                if (size == 0) return output.ToArray();
                output.Write(body, position, size);
                position += size + 2;
            }
        }

        private static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) => haystack.IndexOf(needle);
    }

    /// <summary>Caddy ile sunucu arasındaki kaydedici aktarıcı. Bütün arayüzlerde dinler: konteyner ana makineye
    /// <c>host-gateway</c> ile ulaşır.</summary>
    private sealed class Relay : IAsyncDisposable
    {
        private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade", "TE", "Trailer",
            "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization",
        };

        private readonly ConcurrentQueue<RelayHit> _hits = new();
        private readonly HttpClient _forward = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
        });
        private WebApplication _app = null!;
        private volatile Uri? _target;

        public int Port { get; private set; }

        public Uri? Target
        {
            get => _target;
            set => _target = value;
        }

        public IReadOnlyList<RelayHit> Hits => _hits.ToArray();

        public static async Task<Relay> StartAsync()
        {
            var relay = new Relay();
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ApplicationName = "y32-relay", ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Any, 0));
            relay._app = builder.Build();
            relay._app.Run(relay.ForwardAsync);
            await relay._app.StartAsync();
            var address = relay._app.Services.GetRequiredService<IServer>().Features
                .GetRequiredFeature<IServerAddressesFeature>().Addresses.Single();
            relay.Port = new Uri(address.Replace("0.0.0.0", "localhost", StringComparison.Ordinal)).Port;
            return relay;
        }

        private async Task ForwardAsync(HttpContext context)
        {
            var raw = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
            _hits.Enqueue(new RelayHit(context.Request.Method, raw));
            if (_target is not { } target)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method),
                new Uri(target.GetLeftPart(UriPartial.Authority) + raw));
            if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
                request.Content = new StreamContent(context.Request.Body);
            foreach (var (name, values) in context.Request.Headers)
            {
                if (HopHeaders.Contains(name)) continue;
                if (name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                    request.Content?.Headers.TryAddWithoutValidation(name, values.ToArray());
                else
                    request.Headers.TryAddWithoutValidation(name, values.ToArray());
            }

            using var response = await _forward.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (HopHeaders.Contains(name)) continue;
                context.Response.Headers[name] = values.ToArray();
            }
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null)
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }
            _forward.Dispose();
        }
    }
}
