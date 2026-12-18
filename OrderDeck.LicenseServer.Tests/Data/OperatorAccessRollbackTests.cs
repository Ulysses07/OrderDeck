using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>
/// Y32 · İlk yetki kesiminde ekip ve cihaz yazımlarının uygulamaya ulaşmadan durduğunu ve iki geri dönüşü prova eder.
/// Ön yüz, izlenen <c>deploy/Caddyfile</c>'ın compose'taki Caddy imajında koşan hâlidir (<see cref="CaddyWriteGate"/>);
/// arkasında aynı Testcontainers SQL Server'a bağlı gerçek sunucular sırayla çalışır: X (yetki öncesi master) ve A (ilk
/// kesim) ayrı süreçlerde, <c>OperatorAccessHosts.proj</c> ile git'ten derlenmiş; B güncel ağaçtır ve süreç içinde koşar.
/// Hiçbir aşamada iki sunucu aynı anda istek almaz. Durum bağımsız SQL bağlantısıyla okunur.
/// <para><see cref="X_A_HazirlikHatasi_X"/>: X → A (istek kabul eder, sağlık kontrolü düşer) → X → A → A yeniden başlatma
/// → Caddy reload ve yeniden yaratma boyunca kabul işareti yokken davet, yetki PUT'u, eleman silme, cihaz bağlama, yeniden
/// bağlama ve kaldırma 503 alır, aktarıcıya hiç ulaşmaz; giriş, izinli okuma ve yenileme sürer. Operatör, cihaz ve lisans
/// satırları yalnız Y02 ve Y18'in genişletmesiyle değişir. İşaret konunca (lisans açmadan) yazımlar geçer.</para>
/// <para><see cref="AyniSema_B_A_B"/>: B'de 511, 12, 0, özel ve ödemesi kapatılmış maskeler hazırlanır (sağlık kontrolü
/// düşen B), A'ya dönülür, B'ye ilerlenir. Her durakta maskeler, lisans açılış zamanı, sürüm reddi ve kapalı bölümün 403'ü
/// aynıdır.</para>
/// <para>Karşı örnekler ayrı veritabanlarında, Caddy olmadan: A'da boş seçimle davet edilen eleman X'te geniş erişim alır;
/// B'de kapatılan ödeme X'te yeniden açılır. Bu kopyalar yeşil provada kullanılmaz.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OperatorAccessRollbackTests(SqlServerContainerFixture sql, ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Android = "android";
    private const string Current = OperatorAccessHostFactory.MinPanel;
    private const string Maintenance = "maintenance";

    private const string HostsProj = "OrderDeck.LicenseServer.Tests/TestHelpers/OperatorAccessHosts.proj";
    private const string BuildCommand = $"dotnet build {HostsProj} -m:1";

    /// <summary>X ve A'nın sabit commit'leri; tek kaynak <c>OperatorAccessHosts.proj</c>'taki <c>Version</c> satırları.</summary>
    private static IReadOnlyDictionary<string, string> Shas => PinnedShas.Value;

    private static readonly Lazy<IReadOnlyDictionary<string, string>> PinnedShas = new(() =>
        System.Xml.Linq.XDocument.Load(OperatorScopePreflight.FindRepoFile(HostsProj)).Descendants("Version")
            .ToDictionary(v => (string)v.Attribute("Include")!, v => (string)v.Attribute("Sha")!));

    /// <summary>
    /// Sürüm imajına giren yollar (<c>OperatorAccessHosts.proj</c>'taki <c>Files</c>): sunucu ağaçları ve Dockerfile'ın
    /// <c>COPY . .</c> ile kullandığı kök derleme dosyaları. Paket ya da SDK sürümü değişse de fark sayılır.
    /// </summary>
    private static readonly string[] ImagePaths =
    [
        "OrderDeck.LicenseServer", "OrderDeck.PdfParsing", "OrderDeck.Shared",
        "Directory.Build.targets", "Directory.Packages.props", "global.json",
    ];

    /// <summary>
    /// Sabitler ya da derlenmiş sürümler bayatsa prova yeşil kalmasın; fark atlama değil başarısızlıktır, ileti
    /// düzeltmeyi söyler. Önce koşacak ikili (<see cref="AssertBuiltFromPins"/>), sonra kaynak
    /// (<see cref="AssertSourcePins"/>). Y32 son sunucu commit'inden sonra, yayın penceresinden önce yeniden koşulur.
    /// </summary>
    private static void AssertPinsCurrent()
    {
        AssertBuiltFromPins();
        AssertSourcePins();
    }

    /// <summary>
    /// <c>obj/Y32/{sürüm}</c> altındaki sunucu DLL'inin ürün sürümünde '+'dan sonraki commit sabit Sha olmalı; Sha
    /// değişip derleme yinelenmediyse eski kod koşmaz.
    /// </summary>
    private static void AssertBuiltFromPins()
    {
        foreach (var image in new[] { "A", "X" })
        {
            var dll = Path.Combine(Path.GetDirectoryName(Executable(image))!, "OrderDeck.LicenseServer.dll");
            var product = FileVersionInfo.GetVersionInfo(dll).ProductVersion ?? "";
            var plus = product.IndexOf('+');
            (plus < 0 ? "" : product[(plus + 1)..]).Should().Be(Shas[image],
                $"{image} ikilisi ({dll}, ürün sürümü '{product}') {HostsProj} içindeki sabit commit'ten derlenmiş " +
                $"olmalı. Sabit değişti ama derleme yinelenmedi: {BuildCommand}");
        }
    }

    /// <summary>
    /// Her sabit temsil ettiği commit'le karşılaştırılır; hareketli bir dalla değil. Hangisi olduğu A'nın
    /// <c>origin/master</c>'a girip girmediğine bağlıdır (A, origin/master'ın atası mı; depo squash ile birleştirir,
    /// birleşmeden sonra A birleşmiş master commit'ine taşınır). İmaj yolları <c>git rev-parse</c> ile karşılaştırılır:
    /// dizinde ağacı, dosyada blob'u verir.
    /// <list type="bullet">
    /// <item>Birleşmeden önce (ilk kesim): A'nın imaj yolları HEAD'inkilerle (dağıtılacak kod), X'inkiler
    /// origin/master'ınkilerle (prodda koşan, ilk kesimin geri dönüş hedefi) aynı olmalı.</item>
    /// <item>Birleşmeden sonra origin/master A'yı içerir; X'i onunla karşılaştırmak X'i A'ya eşitlemeyi ister ve
    /// X → A → X artık geri dönüş sınamaz. X ilk kesimin hedefi olarak sabit kalır: A'nın atasıdır, A'yı içermez. A
    /// prodda koşan geri dönüş hedefidir (plan "Sonraki geri dönüş"): imaj yolları origin/master'ınkilerle aynı olmalı;
    /// B güncel ağaçtır.</item>
    /// </list>
    /// </summary>
    private static void AssertSourcePins()
    {
        string a = Shas["A"], x = Shas["X"];
        if (!IsAncestor(a, "origin/master"))
        {
            SamePaths("A", "HEAD",
                $"A bayat: {HostsProj} içindeki A Sha'sını HEAD commit'ine sabitleyin, sonra {BuildCommand}");
            SamePaths("X", "origin/master",
                "X, ilk kesimden önce prodda koşan sürüm olmalı. origin/master A'yı henüz içermiyorsa " +
                $"{HostsProj} içindeki X Sha'sını origin/master'a sabitleyin, sonra {BuildCommand}. A birleştiyse " +
                "X'e dokunmayın, A'yı birleşmiş master commit'ine taşıyın: A'yı içeren commit'e sabitlenen X ile " +
                "X → A → X geri dönüş sınamaz");
            return;
        }

        (IsAncestor(x, a) && !IsAncestor(a, x)).Should().BeTrue(
            $"birleşmeden sonra X ({x}) ilk kesimin geri dönüş hedefi olarak kalır: A'nın ({a}) atası olmalı, A'yı " +
            "içermemeli. X'i origin/master'a ya da A'yı içeren başka bir commit'e taşımayın; A birleşmeden önce prodda " +
            $"koşan master commit'ine sabitleyin, sonra {BuildCommand}");
        SamePaths("A", "origin/master",
            "birleşmeden sonra A prodda koşan geri dönüş hedefidir, B güncel ağaçtır. " +
            $"{HostsProj} içindeki A Sha'sını origin/master'daki dağıtılmış commit'e sabitleyin, sonra {BuildCommand}");
    }

    private static void SamePaths(string image, string against, string fix)
    {
        foreach (var path in ImagePaths)
            Git($"rev-parse {Shas[image]}:{path}").Should().Be(Git($"rev-parse {against}:{path}"),
                $"{image} ({Shas[image]}) {path} {against} ile aynı olmalı. {fix}");
    }

    /// <summary><c>git merge-base --is-ancestor</c>: çıkış 0 evet, 1 hayır; başka kod (bilinmeyen commit) hata.</summary>
    private static bool IsAncestor(string ancestor, string descendant)
    {
        var (exit, _, stderr) = RunGit($"merge-base --is-ancestor {ancestor} {descendant}");
        exit.Should().BeOneOf([0, 1], $"git merge-base --is-ancestor {ancestor} {descendant}: {stderr}");
        return exit == 0;
    }

    private static string Git(string args)
    {
        var (exit, stdout, stderr) = RunGit(args);
        exit.Should().Be(0, $"git {args}: {stderr}");
        return stdout;
    }

    private static (int Exit, string Stdout, string Stderr) RunGit(string args)
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(
            OperatorScopePreflight.FindRepoFile(HostsProj))))!;
        using var git = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        var stdout = git.StandardOutput.ReadToEnd();
        var stderr = git.StandardError.ReadToEnd();
        git.WaitForExit();
        return (git.ExitCode, stdout.Trim(), stderr.Trim());
    }

    // Prodda sürümler aynı JWT anahtarını paylaşır: bir imajın verdiği oturum sonrakinde geçerlidir.
    private readonly string _signingKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    // ================================================================================================================
    // Caddy kuralı (sürüm gerektirmez; CI'da da koşar)
    // ================================================================================================================

    [Fact]
    public async Task YazmaEngeli_GercekCaddyde_UygulamayaUlasmaz()
    {
        var caddyfile = File.ReadAllText(OperatorScopePreflight.FindRepoFile("deploy/Caddyfile"));
        var block = CaddyWriteGate.LicenseBlock(caddyfile);
        var import = block.IndexOf($"import {CaddyWriteGate.Snippet}", StringComparison.Ordinal);
        import.Should().BeGreaterThan(0, "kural lisans sunucusunun bloğunda olmalı");
        import.Should().BeLessThan(block.IndexOf($"reverse_proxy {CaddyWriteGate.Upstream}", StringComparison.Ordinal),
            "kural ters vekilden önce tanımlı olmalı");

        var connection = await sql.CreateDatabaseAsync();
        await using var gate = await CaddyWriteGate.StartAsync();
        output.WriteLine($"Caddy {gate.Image}");
        await using (var b = await StartAsync("B", connection))
        {
            var seed = await SeedAsync(connection);
            await using (var conn = new SqlConnection(connection))
            {
                // Göçün ilk doldurması (eski satırlar boş maskeyle yazıldı): staff 511, stock 12.
                await conn.OpenAsync();
                await ExecAsync(conn, OrderDeck.LicenseServer.Data.Migrations.OperatorSections.BackfillSql);
            }
            gate.Target = b.Address;
            var sessions = await HealthyAsync(gate, seed, "B");
            await BlockedAsync(gate, seed, sessions, "B");
            await CorsAsync(gate, seed, sessions, "B");
            await gate.ReloadAsync();
            await BlockedAsync(gate, seed, sessions, "B reload");
            await gate.RecreateAsync();
            await BlockedAsync(gate, seed, sessions, "B yeni konteyner");

            await gate.SetMarkerAsync(true);
            await gate.RecreateAsync();   // işaret kalıcı birimde: konteyner değişse de engel kalkık kalır
            var hits = gate.Hits.Count;
            var invited = await gate.RawAsync("POST", "/API/Panel/Operators/", sessions.Owner.Token, Invite(["orders"]));
            invited.Status.Should().Be(201, "karma harf ve son eğik çizgi uygulamanın kabul ettiği biçim");
            var registered = await gate.RawAsync("POST", "/api/panel/Devices/", sessions.Owner.Token,
                new { deviceId = $"d-{Guid.NewGuid():N}", platform = Android, pushToken = $"t-{Guid.NewGuid():N}", bindingId = Guid.NewGuid() },
                [(OperatorPanelVersion.Header, Current)]);
            registered.Status.Should().Be(204);
            gate.Hits.Count.Should().Be(hits + 2);

            await gate.SetMarkerAsync(false);
            await BlockedAsync(gate, seed, sessions, "B işaret silindi");
        }
    }

    // ================================================================================================================
    // X → A → sağlık hatası → X, sonra başarılı X → A
    // ================================================================================================================

    [OperatorAccessVersionsFact("X", "A")]
    public async Task X_A_HazirlikHatasi_X()
    {
        AssertPinsCurrent();
        var connection = await sql.CreateDatabaseAsync();
        await using var gate = await CaddyWriteGate.StartAsync();
        Seed seed;
        DbState s0;

        // X: kural X üzerinde etkin (işaret yok).
        await using (var x = await StartAsync("X", connection))
        {
            seed = await SeedAsync(connection);
            s0 = await ReadStateAsync(connection);
            s0.Migrations.Should().NotContain(m => m.EndsWith("_OperatorSections", StringComparison.Ordinal));
            gate.Target = x.Address;
            var sessions = await HealthyAsync(gate, seed, "X");
            await BlockedAsync(gate, seed, sessions, "X");
            AssertOnlyExpansion(s0, await ReadStateAsync(connection), "X");
        }

        // A: gerçek genişletme; istek kabul eder ama hazırlık kontrolü düşer → dağıtım X'e döner.
        await using (var a = await StartAsync("A", connection, failReady: true))
        {
            gate.Target = a.Address;
            using var client = gate.CreateClient();
            var hits = gate.Hits.Count;
            using (var ready = await client.GetAsync("/ready"))
            {
                ready.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "A'nın sağlık kontrolü bilerek düşük");
                (await ready.Content.ReadAsStringAsync()).Should().NotContain(Maintenance);
            }
            gate.Hits.Count.Should().Be(hits + 1, "/ready engellenmez, A'ya ulaşır");
            var sessions = await SessionsAsync(client, seed, "A sağlıksız");
            await BlockedAsync(gate, seed, sessions, "A sağlıksız");
            var afterA = await ReadStateAsync(connection);
            afterA.Migrations.Should().Contain(m => m.EndsWith("_OperatorSections", StringComparison.Ordinal))
                .And.Contain(m => m.EndsWith("_PanelDevicePrincipal", StringComparison.Ordinal));
            AssertOnlyExpansion(s0, afterA, "A sağlıksız");
        }

        // Geri dönüş: önceki imaj (X) aynı veritabanında; göçler yerinde kalır.
        string[] migrations;
        await using (var x = await StartAsync("X", connection))
        {
            gate.Target = x.Address;
            var sessions = await HealthyAsync(gate, seed, "X geri");
            await BlockedAsync(gate, seed, sessions, "X geri");
            var back = await ReadStateAsync(connection);
            back.Migrations.Should().Contain(m => m.EndsWith("_OperatorSections", StringComparison.Ordinal))
                .And.Contain(m => m.EndsWith("_PanelDevicePrincipal", StringComparison.Ordinal));
            AssertOnlyExpansion(s0, back, "X geri");
            migrations = back.Migrations;
        }

        // Başarılı ikinci deneme: A sağlıklı, yeniden başlatma, Caddy reload ve yeni konteyner boyunca engel sürer.
        await using (var a = await StartAsync("A", connection))
        {
            gate.Target = a.Address;
            var sessions = await HealthyAsync(gate, seed, "A");
            await BlockedAsync(gate, seed, sessions, "A");
        }
        await using (var a = await StartAsync("A", connection))
        {
            gate.Target = a.Address;
            var sessions = await HealthyAsync(gate, seed, "A yeniden başladı");
            await BlockedAsync(gate, seed, sessions, "A yeniden başladı");
            await gate.ReloadAsync();
            await BlockedAsync(gate, seed, sessions, "A Caddy reload");
            await gate.RecreateAsync();
            await BlockedAsync(gate, seed, sessions, "A Caddy yeni konteyner");
            var accepted = await ReadStateAsync(connection);
            AssertOnlyExpansion(s0, accepted, "A kabul öncesi");
            accepted.Migrations.Should().Equal(migrations, "aynı göçler; tekrar uygulanmaz");

            // Kabul: X dönüş listesinden çıktı, yayın tarafı işareti koyar. İşaret lisans açmaz.
            await gate.SetMarkerAsync(true);
            (await LicensesOpenedAsync(connection)).Should().Be(0, "işaret yalnız engeli kaldırır");
            await AcceptedWritesAsync(gate, seed, sessions, connection);
        }

        // Karşı örnek: engel olmasaydı A'da boş seçimle davet edilen eleman X'e dönünce rolüyle geniş erişim alırdı.
        await RedInviteThenXAsync();
    }

    /// <summary>İşaretten sonra yazımlar geçer; ilk seçim lisansı açar ve eski sürümlü eleman 409 alır.</summary>
    private async Task AcceptedWritesAsync(CaddyWriteGate gate, Seed seed, Sessions sessions, string connection)
    {
        using var client = gate.CreateClient();
        var hits = gate.Hits.Count;
        var invited = await gate.RawAsync("POST", "/api/panel/operators", sessions.Owner.Token, Invite(["orders"]));
        invited.Status.Should().Be(201, "seçimli davet");
        (await LicensesOpenedAsync(connection)).Should().Be(1, "ilk seçim bağlı lisansı açar");

        var all = PanelSections.Keys(PanelSection.All);
        var noPayments = PanelSections.Keys(PanelSection.All & ~PanelSection.Payments);
        var put = await gate.RawAsync("PUT", $"/api/panel/operators/{seed.Staff}/permissions", sessions.Owner.Token,
            new { permissions = noPayments, expectedPermissions = all });
        put.Status.Should().Be(200, "yetki PUT");

        var registered = await gate.RawAsync("POST", "/api/panel/devices", sessions.Owner.Token,
            new { deviceId = $"d-{Guid.NewGuid():N}", platform = Android, pushToken = $"t-{Guid.NewGuid():N}", bindingId = Guid.NewGuid() });
        registered.Status.Should().Be(204, "geçerli cihaz kaydı");
        gate.Hits.Count.Should().Be(hits + 3, "üç yazım da uygulamaya ulaştı");

        await ExpectUpdateRequiredAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", sessions.Staff.Token, null),
            "ilk seçimden sonra başlıksız eleman");
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", sessions.Staff.Token, "3.3.9"),
            HttpStatusCode.Conflict, "eşik altı eleman");
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", sessions.Staff.Token, Current),
            HttpStatusCode.Forbidden, "güncel panelde kapatılan ödeme");
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/sessions?view=orders&take=1", sessions.Staff.Token, Current),
            HttpStatusCode.OK, "güncel panelde açık sipariş");
    }

    private async Task RedInviteThenXAsync()
    {
        var connection = await sql.CreateDatabaseAsync();
        Seed seed;
        await using (await StartAsync("X", connection))
            seed = await SeedAsync(connection);

        string email, password = $"pwd-{Guid.NewGuid():N}";
        await using (var a = await StartAsync("A", connection))
        {
            using var client = a.CreateDirectClient();
            var owner = await OwnerLoginAsync(client, seed);
            email = $"{Guid.NewGuid():N}@example.test";
            await ExpectStatusAsync(Send(client, HttpMethod.Post, "/api/panel/operators", owner.Token, null,
                new { email, name = "Y32 karşı örnek", password, role = OperatorRoles.Staff, permissions = Array.Empty<string>() }),
                HttpStatusCode.Created, "A'da boş seçimli davet (engel yok)");
            var member = await OperatorLoginAsync(client, email, password, Current);
            await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", member.Token, Current),
                HttpStatusCode.Forbidden, "A'da boş seçim hiçbir bölüm açmaz");
        }

        await using (var x = await StartAsync("X", connection))
        {
            using var client = x.CreateDirectClient();
            var member = await OperatorLoginAsync(client, email, password, null);
            using var payments = await Send(client, HttpMethod.Get, "/api/panel/payments?take=1", member.Token, null);
            payments.StatusCode.Should().Be(HttpStatusCode.OK,
                "karşı örnek: X maskeyi tanımaz, boş seçimli yeni eleman rolüyle ödemelere girer");
            output.WriteLine("Karşı örnek (engelsiz): A'da boş seçimli davet 201, X'e dönünce aynı eleman ödemelerde 200.");
        }
    }

    // ================================================================================================================
    // B → A → B (aynı şema, lisans açıldıktan sonra)
    // ================================================================================================================

    [OperatorAccessVersionsFact("X", "A")]
    public async Task AyniSema_B_A_B()
    {
        AssertPinsCurrent();
        var connection = await sql.CreateDatabaseAsync();
        await using var gate = await CaddyWriteGate.StartAsync();
        await gate.SetMarkerAsync(true);   // ilk kesim kabul edildi; engel kalktı

        Masks masks;
        DbState reference;
        DateTimeOffset opened;

        // B dağıtıldı, istek kabul ediyor ama hazırlık kontrolü düşük. Seçimler B'de kaydedilir.
        await using (var b = await StartAsync("B", connection, failReady: true))
        {
            gate.Target = b.Address;
            masks = await SeedMasksAsync(connection);
            using var client = gate.CreateClient();
            using (var ready = await client.GetAsync("/ready"))
                ready.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            await CloseOwnerPaymentsAsync(client, masks);
            opened = (await OpenedAtAsync(connection, masks.Seed.License))
                ?? throw new InvalidOperationException("B'deki seçim lisansı açmalıydı.");
            var bound = await RegisterOwnerDeviceAsync(client, masks);
            bound.Should().Be(HttpStatusCode.NoContent);
            reference = await ReadStateAsync(connection);
            await StopChecksAsync(gate, masks, reference, opened, "B sağlıksız", ready: false);
        }

        // Geri dönüş hedefi A (uyumlu), sonra B yeniden.
        foreach (var image in new[] { "A", "B" })
        {
            await using var server = await StartAsync(image, connection);
            gate.Target = server.Address;
            await StopChecksAsync(gate, masks, reference, opened, image == "A" ? "A geri" : "B yeniden", ready: true);
        }

        // Karşı örnek: lisans açıldıktan sonra X uyumlu dönüş hedefi değildir; kapatılan ödeme yeniden açılır.
        await RedClosedPaymentsThenXAsync();
    }

    private async Task StopChecksAsync(CaddyWriteGate gate, Masks masks, DbState reference, DateTimeOffset opened,
        string stage, bool ready)
    {
        using var client = gate.CreateClient();
        using (var r = await client.GetAsync("/ready"))
            r.StatusCode.Should().Be(ready ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, stage);

        var state = await ReadStateAsync(connection: masks.Connection);
        AssertSame(reference, state, stage);
        (await OpenedAtAsync(masks.Connection, masks.Seed.License)).Should().Be(opened, $"{stage}: lisans zamanı değişmez");
        (await MasksAsync(masks.Connection, masks.All, masks.Stock, masks.Zero, masks.Custom, masks.Pay))
            .Should().Equal([511, 12, 0, Masks.CustomMask, Masks.PayMask], stage);

        // Sürüm reddi: başlıksız ve eşik altı eleman girişte ve okumada 409.
        await ExpectUpdateRequiredAsync(Send(client, HttpMethod.Post, "/api/v1/auth/operator-login", null, null,
            new { email = masks.AllEmail, password = masks.Seed.Credential }), $"{stage}: başlıksız giriş");
        await ExpectUpdateRequiredAsync(Send(client, HttpMethod.Post, "/api/v1/auth/operator-login", null, "3.3.9",
            new { email = masks.AllEmail, password = masks.Seed.Credential }), $"{stage}: eşik altı giriş");

        var all = await OperatorLoginAsync(client, masks.AllEmail, masks.Seed.Credential, Current);
        await ExpectUpdateRequiredAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", all.Token, null),
            $"{stage}: başlıksız okuma");
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", all.Token, Current),
            HttpStatusCode.OK, $"{stage}: 511 ödemeleri okur");
        await ExpectStatusAsync(Send(client, HttpMethod.Post, "/api/v1/auth/operator-refresh", null, Current,
            new { refreshToken = all.Refresh }), HttpStatusCode.OK, $"{stage}: güncel panel yenilemesi");

        var pay = await OperatorLoginAsync(client, masks.PayEmail, masks.Seed.Credential, Current);
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", pay.Token, Current),
            HttpStatusCode.Forbidden, $"{stage}: kapatılmış ödeme");
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/sessions?view=orders&take=1", pay.Token, Current),
            HttpStatusCode.OK, $"{stage}: açık siparişler");

        var zero = await OperatorLoginAsync(client, masks.ZeroEmail, masks.Seed.Credential, Current);
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", zero.Token, Current),
            HttpStatusCode.Forbidden, $"{stage}: boş seçim");

        var stock = await OperatorLoginAsync(client, masks.Seed.StockEmail, masks.Seed.Credential, Current);
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/products?view=stock&pageSize=1", stock.Token, Current),
            HttpStatusCode.OK, $"{stage}: 12 stoğu okur");
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", stock.Token, Current),
            HttpStatusCode.Forbidden, $"{stage}: 12 ödemeyi okumaz");

        var custom = await OperatorLoginAsync(client, masks.CustomEmail, masks.Seed.Credential, Current);
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/sessions?view=reports&take=1", custom.Token, Current),
            HttpStatusCode.OK, $"{stage}: özel seçimde rapor açık");
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/products?view=catalog&pageSize=1", custom.Token, Current),
            HttpStatusCode.Forbidden, $"{stage}: özel seçimde katalog kapalı");

        // Sahip sürüm şartına girmez; ekip ve yenileme sürer.
        var owner = await OwnerLoginAsync(client, masks.Seed);
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/operators", owner.Token, null),
            HttpStatusCode.OK, $"{stage}: sahip ekip listesi");
        await ExpectStatusAsync(Send(client, HttpMethod.Post, "/api/v1/auth/refresh", null, null,
            new { refreshToken = owner.Refresh }), HttpStatusCode.OK, $"{stage}: sahip yenilemesi");

        output.WriteLine($"{stage}: göç {state.Migrations.Length}, maskeler 511/12/0/{Masks.CustomMask}/{Masks.PayMask}, " +
                         $"açılış {opened:O}, sürüm reddi 409, kapalı ödeme 403.");
    }

    private async Task RedClosedPaymentsThenXAsync()
    {
        var connection = await sql.CreateDatabaseAsync();
        Masks masks;
        await using (var b = await StartAsync("B", connection))
        {
            masks = await SeedMasksAsync(connection);
            using var client = b.CreateDirectClient();
            await CloseOwnerPaymentsAsync(client, masks);
            var pay = await OperatorLoginAsync(client, masks.PayEmail, masks.Seed.Credential, Current);
            await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", pay.Token, Current),
                HttpStatusCode.Forbidden, "B'de kapatılmış ödeme");
        }

        await using (var x = await StartAsync("X", connection))
        {
            using var client = x.CreateDirectClient();
            foreach (var email in new[] { masks.PayEmail, masks.ZeroEmail })
            {
                var member = await OperatorLoginAsync(client, email, masks.Seed.Credential, null);
                using var payments = await Send(client, HttpMethod.Get, "/api/panel/payments?take=1", member.Token, null);
                payments.StatusCode.Should().Be(HttpStatusCode.OK,
                    "karşı örnek: X maskeyi tanımaz, kapatılan ödeme rolle yeniden açılır");
            }
            output.WriteLine("Karşı örnek: B → X ile kapatılmış ödeme ve boş seçim ödemelerde 200 aldı.");
        }
    }

    private async Task CloseOwnerPaymentsAsync(HttpClient client, Masks masks)
    {
        var owner = await OwnerLoginAsync(client, masks.Seed);
        await ExpectStatusAsync(Send(client, HttpMethod.Put, $"/api/panel/operators/{masks.Pay}/permissions", owner.Token, null,
            new
            {
                permissions = PanelSections.Keys((PanelSection)Masks.PayMask),
                expectedPermissions = PanelSections.Keys(PanelSection.All),
            }), HttpStatusCode.OK, "sahip ödemeyi kapatır (ilk seçim lisansı açar)");
    }

    private static async Task<HttpStatusCode> RegisterOwnerDeviceAsync(HttpClient client, Masks masks)
    {
        var owner = await OwnerLoginAsync(client, masks.Seed);
        using var resp = await Send(client, HttpMethod.Post, "/api/panel/devices", owner.Token, null,
            new { deviceId = $"d-{Guid.NewGuid():N}", platform = Android, pushToken = $"t-{Guid.NewGuid():N}", bindingId = Guid.NewGuid() });
        return resp.StatusCode;
    }

    // ================================================================================================================
    // Aşama sınamaları
    // ================================================================================================================

    private sealed record Session(string Token, string Refresh);

    private sealed record Sessions(Session Owner, Session Staff);

    /// <summary>Sağlıklı aşama: hazırlık, giriş, izinli okuma ve yenileme Caddy'den geçer.</summary>
    private async Task<Sessions> HealthyAsync(CaddyWriteGate gate, Seed seed, string stage)
    {
        using var client = gate.CreateClient();
        foreach (var probe in new[] { "/ready", "/healthz" })
        {
            using var resp = await client.GetAsync(probe);
            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{stage}: {probe} açık kalmalı");
        }
        return await SessionsAsync(client, seed, stage);
    }

    private static async Task<Sessions> SessionsAsync(HttpClient client, Seed seed, string stage)
    {
        var owner = await OwnerLoginAsync(client, seed);
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/operators", owner.Token, null),
            HttpStatusCode.OK, $"{stage}: sahip ekip okuması");
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/API/Panel/Devices/", owner.Token, null),
            HttpStatusCode.OK, $"{stage}: sahip cihaz okuması (okuma engellenmez)");
        var ownerRefresh = await ReadSessionAsync(await Send(client, HttpMethod.Post, "/api/v1/auth/refresh", null, null,
            new { refreshToken = owner.Refresh }), $"{stage}: sahip yenilemesi");

        var staff = await OperatorLoginAsync(client, seed.StaffEmail, seed.Credential, Current);
        await ExpectStatusAsync(Send(client, HttpMethod.Get, "/api/panel/payments?take=1", staff.Token, Current),
            HttpStatusCode.OK, $"{stage}: eleman izinli okuma");
        var staffRefresh = await ReadSessionAsync(await Send(client, HttpMethod.Post, "/api/v1/auth/operator-refresh", null,
            Current, new { refreshToken = staff.Refresh }), $"{stage}: eleman yenilemesi");
        return new Sessions(ownerRefresh, staffRefresh);
    }

    /// <summary>
    /// Kabul işareti yokken bütün ekip ve cihaz yazımları Caddy'de 503 alır ve aktarıcıya (uygulamaya) hiç ulaşmaz. Ana
    /// sitenin ters vekili üzerinden yol oyunları da uygulamaya ulaşmaz.
    /// </summary>
    private async Task BlockedAsync(CaddyWriteGate gate, Seed seed, Sessions sessions, string stage)
    {
        var owner = sessions.Owner.Token;
        var staff = sessions.Staff.Token;
        var all = PanelSections.Keys(PanelSection.All);
        var put = new { permissions = Array.Empty<string>(), expectedPermissions = all };
        (string Name, string Value)[] version = [(OperatorPanelVersion.Header, Current)];
        (string Name, string Value)[] unbind =
        [
            (OperatorPanelVersion.Header, Current),
            (PanelDevicesController.DeviceIdHeader, seed.DeviceId),
            (PanelDevicesController.BindingHeader, Guid.NewGuid().ToString()),
        ];
        object Bind(string deviceId, string token) =>
            new { deviceId, platform = Android, pushToken = token, bindingId = Guid.NewGuid() };

        var probes = new (string Method, string Target, string Bearer, object? Body, (string, string)[] Headers)[]
        {
            ("POST", "/api/panel/operators", owner, Invite([]), version),
            ("PUT", $"/api/panel/operators/{seed.Staff}/permissions", owner, put, version),
            ("DELETE", $"/api/panel/operators/{seed.Stock}", owner, null, version),
            ("POST", "/api/panel/devices", owner, Bind($"d-{Guid.NewGuid():N}", $"t-{Guid.NewGuid():N}"), version),
            ("POST", "/api/panel/devices", staff, Bind(seed.DeviceId, seed.DeviceToken), version),
            ("DELETE", $"/api/panel/devices/{seed.DeviceToken}", owner, null, unbind),
            // Uygulamanın kabul ettiği harf ve eğik çizgi biçimleri.
            ("POST", "/API/Panel/Operators", owner, Invite([]), version),
            ("POST", "/api/panel/operators/", owner, Invite([]), version),
            ("PUT", $"/Api/Panel/Operators/{seed.Staff}/Permissions/", owner, put, version),
            ("DELETE", $"/api/panel/OPERATORS/{seed.Stock}/", owner, null, version),
            ("POST", "/api/panel/Devices/", staff, Bind(seed.DeviceId, seed.DeviceToken), version),
            ("DELETE", $"/API/PANEL/DEVICES/{seed.DeviceToken}/", owner, null, unbind),
            // Küçük harfli yöntem ve yol oyunları.
            ("post", "/api/panel/operators", owner, Invite([]), version),
            ("delete", $"/api/panel/operators/{seed.Stock}", owner, null, version),
            ("PATCH", $"/api/panel/operators/{seed.Staff}", owner, put, version),
            ("POST", "/api//panel/operators", owner, Invite([]), version),
            ("POST", "/api/panel/x/../devices", owner, Bind($"d-{Guid.NewGuid():N}", $"t-{Guid.NewGuid():N}"), version),
            ("POST", "/api/panel/%6Fperators", owner, Invite([]), version),
            ("POST", "/api/panel/operators;x=1", owner, Invite([]), version),
        };

        var before = gate.Hits.Count;
        foreach (var (method, target, bearer, body, headers) in probes)
        {
            var resp = await gate.RawAsync(method, target, bearer, body, headers);
            resp.Status.Should().Be(503, $"{stage}: {method} {target} uygulamaya ulaşmadan durmalı");
            resp.Title.Should().Be(Maintenance, $"{stage}: {method} {target} Caddy'nin bakım yanıtı");
            gate.Hits.Count.Should().Be(before, $"{stage}: {method} {target} aktarıcıya ulaşmamalı");
        }

        // Ana alan adının ters vekili (/r/*) üzerinden yol oyunu da uygulamaya varmaz.
        foreach (var target in new[] { "/r/../api/panel/operators", "/r/%2e%2e/api/panel/operators", "/r/..%2fapi/panel/operators" })
        {
            var resp = await gate.RawAsync("POST", target, owner, Invite([]), version, CaddyWriteGate.SiteHost);
            resp.Status.Should().NotBeInRange(200, 299, $"{stage}: {target}");
            gate.Hits.Count.Should().Be(before, $"{stage}: {target} aktarıcıya ulaşmamalı");
        }
        output.WriteLine($"{stage}: {probes.Length} yazım + 3 yol oyunu 503/ret, aktarıcıya ulaşan 0.");
    }

    /// <summary>
    /// Panel lisans sunucusunu çapraz kökenden çağırır (web <c>panel.orderdeckapp.com</c>, Capacitor Android
    /// <c>https://localhost</c>). Caddy'nin 503'ü CORS başlığı taşımazsa tarayıcı gövdeyi gizler, sahip bakım iletisi
    /// yerine genel bağlantı hatası görür. Yalnız bu iki kökene kendi değeriyle izin verilir; başka köken (benzer ad,
    /// <c>null</c>, kökensiz) başlık almaz, gelen köken yansıtılmaz. Her yanıt <c>Vary: Origin</c> taşır.
    /// </summary>
    private async Task CorsAsync(CaddyWriteGate gate, Seed seed, Sessions sessions, string stage)
    {
        var owner = sessions.Owner.Token;
        (string, string)[] Headers(string? origin) => origin is null
            ? [(OperatorPanelVersion.Header, Current)]
            : [(OperatorPanelVersion.Header, Current), ("Origin", origin)];
        var probes = new (string Method, string Target, object? Body)[]
        {
            ("POST", "/api/panel/operators", Invite(["orders"])),
            ("PUT", $"/api/panel/operators/{seed.Staff}/permissions",
                new { permissions = Array.Empty<string>(), expectedPermissions = PanelSections.Keys(PanelSection.All) }),
            ("POST", "/api/panel/devices",
                new { deviceId = $"d-{Guid.NewGuid():N}", platform = Android, pushToken = $"t-{Guid.NewGuid():N}", bindingId = Guid.NewGuid() }),
        };
        var before = gate.Hits.Count;
        foreach (var (method, target, body) in probes)
        {
            foreach (var origin in new[] { "https://panel.orderdeckapp.com", "https://localhost" })
            {
                var resp = await gate.RawAsync(method, target, owner, body, Headers(origin));
                resp.Status.Should().Be(503, $"{stage}: {method} {target} {origin}");
                resp.Title.Should().Be(Maintenance, $"{stage}: {origin} gövdeyi okuyabilmeli");
                resp.Headers.Should().ContainKey("access-control-allow-origin")
                    .WhoseValue.Should().Be(origin, $"{stage}: {method} {target} izinli köken");
                resp.Headers.Should().ContainKey("vary").WhoseValue.Should().Contain("Origin");
            }
            foreach (var origin in new string?[]
                     {
                         "https://evil.example", "https://panel.orderdeckapp.com.evil.example", "http://panel.orderdeckapp.com",
                         "https://localhost:8443", "capacitor://localhost", "null", null,
                     })
            {
                var resp = await gate.RawAsync(method, target, owner, body, Headers(origin));
                resp.Status.Should().Be(503, $"{stage}: {method} {target} {origin ?? "kökensiz"}");
                resp.Headers.Should().NotContainKey("access-control-allow-origin",
                    $"{stage}: {method} {target} {origin ?? "kökensiz"} izinsiz; köken yansıtılmaz");
                resp.Headers.Should().ContainKey("vary").WhoseValue.Should().Contain("Origin");
            }
        }
        gate.Hits.Count.Should().Be(before, $"{stage}: CORS denemeleri aktarıcıya ulaşmamalı");
    }

    private static object Invite(string[] permissions) => new
    {
        email = $"{Guid.NewGuid():N}@example.test",
        name = "Y32 davet",
        password = $"pwd-{Guid.NewGuid():N}",
        role = OperatorRoles.Staff,
        permissions,
    };

    // ================================================================================================================
    // Tohum
    // ================================================================================================================

    private sealed record Seed(
        Guid Owner, string OwnerEmail, Guid License, Guid Staff, string StaffEmail, Guid Stock, string StockEmail,
        string Credential, string DeviceId, string DeviceToken);

    /// <summary>
    /// Sahip, etkin lisans, eski <c>staff</c> ve <c>stock</c> elemanları ve sahibin bir Android cihazı. Yalnız X şemasının
    /// sütunları yazılır; A şemasında yeni sütunlar boş kalır. Giriş bilgisi her koşumda üretilir.
    /// </summary>
    private static async Task<Seed> SeedAsync(string connection)
    {
        var now = DateTimeOffset.UtcNow;
        var credential = $"pwd-{Guid.NewGuid():N}";
        var hash = new PasswordHasher().Hash(credential);
        var deviceId = $"d-{Guid.NewGuid():N}";
        var token = $"t-{Guid.NewGuid():N}";
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        var owner = await OperatorScopeSeed.CustomerAsync(conn, now);
        var license = await OperatorScopeSeed.LicenseAsync(conn, owner, now.AddDays(-1), now.AddYears(1), bank: false);
        var staff = await OperatorScopeSeed.OperatorAsync(conn, license, OperatorRoles.Staff, now, revoked: false);
        var stock = await OperatorScopeSeed.OperatorAsync(conn, license, OperatorRoles.Stock, now, revoked: false);
        await ExecAsync(conn, "UPDATE dbo.OperatorUsers SET PasswordHash = @hash", ("@hash", hash));
        await ExecAsync(conn, "UPDATE dbo.Customers SET PasswordHash = @hash, EmailConfirmedAt = @now", ("@hash", hash), ("@now", now));
        await ExecAsync(conn,
            """
            INSERT INTO dbo.PushDevices (Id, CustomerId, DeviceId, Platform, PushToken, CreatedAt, LastSeenAt)
            VALUES (@id, @customer, @device, @platform, @token, @now, @now)
            """,
            ("@id", Guid.NewGuid()), ("@customer", owner), ("@device", deviceId), ("@platform", Android), ("@token", token),
            ("@now", now));
        return new Seed(owner, await ScalarAsync<string>(conn, "SELECT Email FROM dbo.Customers WHERE Id = @id", owner),
            license, staff, await ScalarAsync<string>(conn, "SELECT Email FROM dbo.OperatorUsers WHERE Id = @id", staff),
            stock, await ScalarAsync<string>(conn, "SELECT Email FROM dbo.OperatorUsers WHERE Id = @id", stock),
            credential, deviceId, token);
    }

    private sealed record Masks(
        string Connection, Seed Seed, Guid All, string AllEmail, Guid Stock, Guid Zero, string ZeroEmail,
        Guid Custom, string CustomEmail, Guid Pay, string PayEmail)
    {
        public const int CustomMask = (int)(PanelSection.Orders | PanelSection.Customers | PanelSection.Reports);
        public const int PayMask = (int)(PanelSection.All & ~PanelSection.Payments);
    }

    /// <summary>A şemasında 511, 12, 0, özel ve (sonra kapatılacak) 511 maskeli elemanlar; lisans kapalı başlar.</summary>
    private static async Task<Masks> SeedMasksAsync(string connection)
    {
        var seed = await SeedAsync(connection);
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        var now = DateTimeOffset.UtcNow;
        var hash = await ScalarAsync<string>(conn, "SELECT PasswordHash FROM dbo.OperatorUsers WHERE Id = @id", seed.Staff);
        async Task<Guid> Add(int mask)
        {
            var id = await OperatorScopeSeed.OperatorAsync(conn, seed.License, OperatorRoles.Staff, now, revoked: false);
            await ExecAsync(conn, "UPDATE dbo.OperatorUsers SET PasswordHash = @hash, SectionMask = @mask WHERE Id = @id",
                ("@hash", hash), ("@mask", mask), ("@id", id));
            return id;
        }
        await ExecAsync(conn, "UPDATE dbo.OperatorUsers SET SectionMask = 511 WHERE Id = @id", ("@id", seed.Staff));
        await ExecAsync(conn, "UPDATE dbo.OperatorUsers SET SectionMask = 12 WHERE Id = @id", ("@id", seed.Stock));
        var zero = await Add(0);
        var custom = await Add(Masks.CustomMask);
        var pay = await Add(511);
        Task<string> Email(Guid id) => ScalarAsync<string>(conn, "SELECT Email FROM dbo.OperatorUsers WHERE Id = @id", id);
        return new Masks(connection, seed, seed.Staff, seed.StaffEmail, seed.Stock, zero, await Email(zero),
            custom, await Email(custom), pay, await Email(pay));
    }

    // ================================================================================================================
    // Bağımsız SQL durumu
    // ================================================================================================================

    private sealed record DbState(
        IReadOnlyDictionary<string, Dictionary<Guid, Dictionary<string, string>>> Rows, int TeamAudits, string[] Migrations);

    private static readonly string[] StateTables = ["OperatorUsers", "PushDevices", "Licenses"];

    /// <summary>Girişin yazdığı tek sütun; sağlıklı aşamalarda değişmesi beklenir.</summary>
    private static readonly HashSet<string> Volatile = ["OperatorUsers.LastLoginAt"];

    /// <summary>Y02 ve Y18'in eklediği sütunlar ve ilk doldurmadan sonra beklenen değer (rol ancak eski satırda).</summary>
    private static string? Expanded(string table, string column, IReadOnlyDictionary<string, string> row) =>
        (table, column) switch
        {
            ("OperatorUsers", "SectionMask") => row["Role"] switch { "staff" => "511", "stock" => "12", _ => "0" },
            ("PushDevices", "BindingId" or "OperatorId" or "RegisteredAsOwner") => "∅",
            ("Licenses", "OperatorSectionsEnabledAt") => "∅",
            _ => null,
        };

    private static async Task<DbState> ReadStateAsync(string connection)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        var rows = new Dictionary<string, Dictionary<Guid, Dictionary<string, string>>>();
        foreach (var table in StateTables)
        {
            var byId = new Dictionary<Guid, Dictionary<string, string>>();
            await using var cmd = new SqlCommand($"SELECT * FROM dbo.[{table}]", conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var row = Enumerable.Range(0, reader.FieldCount)
                    .Where(i => reader.GetDataTypeName(i) is not ("timestamp" or "rowversion"))
                    .ToDictionary(reader.GetName, i => Format(reader.GetValue(i)));
                byId[Guid.Parse(row["Id"])] = row;
            }
            rows[table] = byId;
        }
        var audits = await ScalarAsync<int>(conn,
            "SELECT COUNT(*) FROM dbo.AuditLogs WHERE EventType IN (N'operator.invited', N'operator.deleted')");
        var migrations = new List<string>();
        await using (var cmd = new SqlCommand("SELECT MigrationId FROM dbo.__EFMigrationsHistory ORDER BY MigrationId", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync()) migrations.Add(reader.GetString(0));
        return new DbState(rows, audits, migrations.ToArray());
    }

    /// <summary>
    /// Önceki durumdan farkı yalnız göçün genişletmesi olabilir: aynı satırlar, aynı değerler (son giriş hariç), yeni
    /// sütunlarda yalnız ilk doldurma. Yeni eleman, değişmiş izin, açılmış lisans, yeni cihaz bağı ve davet kaydı yok.
    /// </summary>
    private void AssertOnlyExpansion(DbState before, DbState after, string stage)
    {
        foreach (var table in StateTables)
        {
            after.Rows[table].Keys.Should().BeEquivalentTo(before.Rows[table].Keys, $"{stage}: {table} satırları aynı");
            foreach (var (id, old) in before.Rows[table])
            {
                var now = after.Rows[table][id];
                foreach (var (column, value) in old)
                {
                    if (Volatile.Contains($"{table}.{column}")) continue;
                    now[column].Should().Be(value, $"{stage}: {table}.{column} ({id}) değişmemeli");
                }
                foreach (var column in now.Keys.Except(old.Keys))
                {
                    var expected = Expanded(table, column, now);
                    expected.Should().NotBeNull($"{stage}: {table}.{column} beklenmeyen yeni sütun");
                    now[column].Should().Be(expected, $"{stage}: {table}.{column} ({id}) yalnız ilk doldurma");
                }
            }
        }
        after.TeamAudits.Should().Be(before.TeamAudits, $"{stage}: davet ya da silme kaydı yazılmamalı");
        output.WriteLine($"{stage}: operatör {after.Rows["OperatorUsers"].Count}, cihaz {after.Rows["PushDevices"].Count}, " +
                         $"lisans {after.Rows["Licenses"].Count}, göç {after.Migrations.Length}; fark yalnız genişletme.");
    }

    /// <summary>Aynı şemada iki durak arasında hiçbir satır değişmez (son giriş hariç); göçler aynı.</summary>
    private static void AssertSame(DbState reference, DbState state, string stage)
    {
        state.Migrations.Should().Equal(reference.Migrations, $"{stage}: aynı şema, aynı göçler");
        foreach (var table in StateTables)
        {
            state.Rows[table].Keys.Should().BeEquivalentTo(reference.Rows[table].Keys, $"{stage}: {table} satırları");
            foreach (var (id, row) in reference.Rows[table])
                foreach (var (column, value) in row)
                    if (!Volatile.Contains($"{table}.{column}"))
                        state.Rows[table][id][column].Should().Be(value, $"{stage}: {table}.{column} ({id})");
        }
        state.TeamAudits.Should().Be(reference.TeamAudits, stage);
    }

    private static string Format(object value) => value switch
    {
        DBNull => "∅",
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        byte[] b => Convert.ToHexString(b),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private static async Task<int> LicensesOpenedAsync(string connection)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        return await ScalarAsync<int>(conn,
            "SELECT COUNT(*) FROM dbo.Licenses WHERE OperatorSectionsEnabledAt IS NOT NULL");
    }

    private static async Task<DateTimeOffset?> OpenedAtAsync(string connection, Guid license)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT OperatorSectionsEnabledAt FROM dbo.Licenses WHERE Id = @id", conn);
        cmd.Parameters.AddWithValue("@id", license);
        return await cmd.ExecuteScalarAsync() is DateTimeOffset at ? at : null;
    }

    private static async Task<int?[]> MasksAsync(string connection, params Guid[] operators)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        var masks = new List<int?>();
        foreach (var id in operators)
        {
            await using var cmd = new SqlCommand("SELECT SectionMask FROM dbo.OperatorUsers WHERE Id = @id", conn);
            cmd.Parameters.AddWithValue("@id", id);
            masks.Add(await cmd.ExecuteScalarAsync() is int mask ? mask : null);
        }
        return masks.ToArray();
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection conn, string text, Guid? id = null)
    {
        await using var cmd = new SqlCommand(text, conn);
        if (id is { } value) cmd.Parameters.AddWithValue("@id", value);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecAsync(SqlConnection conn, string text, params (string Name, object Value)[] args)
    {
        await using var cmd = new SqlCommand(text, conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    // ================================================================================================================
    // HTTP
    // ================================================================================================================

    private sealed record LoginBody(string Token, string RefreshToken);

    private static async Task<HttpResponseMessage> Send(
        HttpClient client, HttpMethod method, string path, string? token, string? version, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (version is not null) request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, version);
        return await client.SendAsync(request);
    }

    private static async Task<Session> ReadSessionAsync(HttpResponseMessage resp, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            // Hata iletisine gövde yazılmaz: başarılı giriş belirteç taşır.
            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{because} (başlık: {Title(raw)})");
            var body = JsonSerializer.Deserialize<LoginBody>(raw, Web)!;
            return new Session(body.Token, body.RefreshToken);
        }
    }

    private static async Task<Session> OwnerLoginAsync(HttpClient client, Seed seed) =>
        await ReadSessionAsync(await Send(client, HttpMethod.Post, "/api/v1/auth/login", null, null,
            new { email = seed.OwnerEmail, password = seed.Credential }), "sahip girişi");

    private static async Task<Session> OperatorLoginAsync(HttpClient client, string email, string password, string? version) =>
        await ReadSessionAsync(await Send(client, HttpMethod.Post, "/api/v1/auth/operator-login", null, version,
            new { email, password }), "eleman girişi");

    private static async Task ExpectStatusAsync(Task<HttpResponseMessage> send, HttpStatusCode status, string because)
    {
        using var resp = await send;
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(status, $"{because} (başlık: {Title(raw)})");
    }

    private static async Task ExpectUpdateRequiredAsync(Task<HttpResponseMessage> send, string because)
    {
        using var resp = await send;
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{because} (başlık: {Title(raw)})");
        Title(raw).Should().Be(OperatorPanelVersion.ProblemTitle, because);
    }

    private static string? Title(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.TrimStart()[0] != '{') return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }

    // ================================================================================================================
    // Sunucular
    // ================================================================================================================

    /// <summary>Çalışan sunucu: X ve A ayrı süreç, B (güncel ağaç) süreç içi. Kapanınca bir sonraki aynı veritabanını alır.</summary>
    private sealed class Server(string image, string version, Uri address, Process? process,
        OperatorAccessHostFactory? factory, HttpClient? client) : IAsyncDisposable
    {
        public string Image { get; } = image;
        public string Version { get; } = version;
        public Uri Address { get; } = address;

        /// <summary>Caddy'siz doğrudan istemci (yalnız karşı örnekler).</summary>
        public HttpClient CreateDirectClient() => new() { BaseAddress = Address };

        public async ValueTask DisposeAsync()
        {
            client?.Dispose();
            if (factory is not null) await factory.DisposeAsync();
            if (process is null) return;
            using (process)
            {
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                process.ExitCode.Should().Be(0, $"{Image} temiz kapanmalı");
            }
        }
    }

    private async Task<Server> StartAsync(string image, string connection, bool failReady = false)
    {
        var database = new SqlConnectionStringBuilder(connection).InitialCatalog;
        if (image == "B")
        {
            var factory = new OperatorAccessHostFactory(connection, _signingKey, failReady);
            factory.UseKestrel(0);
            var client = factory.CreateClient();
            var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
                .InformationalVersion;
            output.WriteLine($"B (güncel ağaç) {version}, süreç içi, SQL Server {database}{(failReady ? ", hazırlık düşük" : "")}.");
            return new Server(image, version, client.BaseAddress!, null, factory, client);
        }

        var file = Executable(image);
        var process = Process.Start(new ProcessStartInfo(file)
        {
            WorkingDirectory = Path.GetDirectoryName(file)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;
        try
        {
            await process.StandardInput.WriteLineAsync(connection);
            await process.StandardInput.WriteLineAsync(_signingKey);
            await process.StandardInput.WriteLineAsync(failReady ? OperatorAccessHostFactory.FailReadyMode : OperatorAccessHostFactory.ReadyMode);
            await process.StandardInput.FlushAsync();
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(120));
            var parts = (line ?? "").Split(' ');
            parts.Should().HaveCount(3, $"{image} açılış satırı");
            parts[0].Should().Contain("+" + Shas[image][..8], $"{image} doğru sürümden derlenmiş olmalı");
            parts[1].Should().Be(database);
            var address = new Uri(parts[2]);
            address.IsLoopback.Should().BeTrue();
            output.WriteLine($"{image} {parts[0]}, süreç {process.Id}, SQL Server {parts[1]}{(failReady ? ", hazırlık düşük" : "")}.");
            return new Server(image, parts[0], address, process, null, null);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }

    private static string Executable(string version) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../obj/Y32", version, "OrderDeck.LicenseServer.Tests/bin/Debug/net10.0",
        OperatingSystem.IsWindows() ? "OrderDeck.LicenseServer.Tests.exe" : "OrderDeck.LicenseServer.Tests"));

    /// <summary>
    /// Sürüm hazırlığı yoksa ya da yarıda kaldıysa yalnız o sürümü kullanan prova atlanır (CI'da her zaman). Atlama
    /// nedeni eksik sürümü, sabit commit'ini, commit'in bu depoda bulunup bulunmadığını ve düzeltme komutunu söyler:
    /// birleşmeden sonra dal silinince sabit commit kaybolur ve prova sessizce yeniden üretilemez hâle gelmesin.
    /// </summary>
    internal sealed class OperatorAccessVersionsFactAttribute : FactAttribute
    {
        public OperatorAccessVersionsFactAttribute(params string[] required)
        {
            var missing = required.Where(version => !File.Exists(Executable(version))).ToArray();
            if (missing.Length > 0)
                Skip = "Y32 PROVASI KOŞMADI. " + string.Join(" ", missing.Select(Describe)) +
                       $" Düzeltme: {BuildCommand} (git archive sabit commit'i ister).";
        }

        private static string Describe(string version)
        {
            string sha;
            try { sha = Shas[version]; }
            catch (Exception e) { return $"Eksik sürüm {version}: {HostsProj} okunamadı ({e.Message})."; }

            bool? exists;
            try
            {
                using var git = Process.Start(new ProcessStartInfo("git", $"cat-file -e {sha}^{{commit}}")
                {
                    WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true,
                })!;
                git.StandardError.ReadToEnd();
                git.WaitForExit();
                exists = git.ExitCode == 0;
            }
            catch (Exception)
            {
                exists = null;
            }
            return exists switch
            {
                true => $"Eksik sürüm {version}: commit {sha} derlenmemiş ({Executable(version)} yok).",
                false => $"Eksik sürüm {version}: commit {sha} bu depoda YOK (dal silinmiş ya da squash ile " +
                         $"birleşmiş olabilir); {HostsProj} içindeki {version} Sha'sını var olan commit'e yeniden sabitleyin.",
                null => $"Eksik sürüm {version}: commit {sha} derlenmemiş; git çalıştırılamadı.",
            };
        }
    }
}
