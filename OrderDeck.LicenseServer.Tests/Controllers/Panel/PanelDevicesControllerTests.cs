using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public class PanelDevicesControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public PanelDevicesControllerTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Register_creates_new_push_device()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        var resp = await client.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "test-device-1",
            platform = "ios",
            pushToken = "fixture-apns-tok"
        });

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var device = await db.PushDevices.FirstOrDefaultAsync(d => d.CustomerId == customerId);
        device.Should().NotBeNull();
        device!.DeviceId.Should().Be("test-device-1");
        device.Platform.Should().Be("ios");
        device.PushToken.Should().Be("fixture-apns-tok");
        device.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10));
        device.LastSeenAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10));
        // Android dışı kayıt doğrulanmış sahibe bağlanır.
        device.RegisteredAsOwner.Should().BeTrue();
        device.OperatorId.Should().BeNull();
        device.BindingId.Should().BeNull();
    }

    [Fact]
    public async Task Register_upserts_existing_device_by_deviceId()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        // First registration
        await client.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "test-device-2",
            platform = "android",
            pushToken = "fixture-fcm-tok-before"
        });

        // Same deviceId, different token (token rotation scenario)
        var resp = await client.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "test-device-2",
            platform = "android",
            pushToken = "fixture-fcm-tok-after"
        });
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var devices = await db.PushDevices.Where(d => d.CustomerId == customerId).ToListAsync();
        devices.Should().HaveCount(1, "same deviceId should upsert, not insert");
        devices[0].PushToken.Should().Be("fixture-fcm-tok-after");
        // Bağ göndermeyen (eski) Android paneli 204 alır ama kaydı hiçbir oturuma bağlanmaz.
        devices[0].RegisteredAsOwner.Should().BeNull();
        devices[0].OperatorId.Should().BeNull();
        devices[0].BindingId.Should().BeNull();
    }

    [Fact]
    public async Task Register_rejects_invalid_platform()
    {
        var (client, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        var resp = await client.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "test-device-3",
            platform = "windows",  // not allowed
            pushToken = "winrt-token"
        });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Register_rejects_missing_fields()
    {
        var (client, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        var resp = await client.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "",
            platform = "ios",
            pushToken = ""
        });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Register_without_auth_returns_401()
    {
        var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "test",
            platform = "ios",
            pushToken = "tok"
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unregister_removes_device_by_token()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        await client.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "test-device-4",
            platform = "ios",
            pushToken = "fixture-tok-to-delete"
        });

        var resp = await client.DeleteAsync("/api/panel/devices/fixture-tok-to-delete");
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var count = await db.PushDevices.CountAsync(d => d.CustomerId == customerId);
        count.Should().Be(0);
    }

    [Fact]
    public async Task Unregister_is_idempotent_for_unknown_token()
    {
        var (client, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        var resp = await client.DeleteAsync("/api/panel/devices/never-existed");
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Unregister_only_affects_own_devices()
    {
        // Customer A registers a device
        var (clientA, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        await clientA.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "device-a",
            platform = "ios",
            pushToken = "fixture-cross-customer-tok"
        });

        // Customer B tries to unregister A's token — should be no-op
        var (clientB, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var resp = await clientB.DeleteAsync("/api/panel/devices/fixture-cross-customer-tok");
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // A's device must still exist
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var still = await db.PushDevices.AnyAsync(d => d.PushToken == "fixture-cross-customer-tok");
        still.Should().BeTrue();
    }

    [Fact]
    public async Task List_returns_own_devices_without_token()
    {
        var (client, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        await client.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "list-d-1",
            platform = "ios",
            pushToken = "fixture-list-tok-1"
        });
        await client.PostAsJsonAsync("/api/panel/devices", new
        {
            deviceId = "list-d-2",
            platform = "android",
            pushToken = "fixture-list-tok-2"
        });

        var resp = await client.GetAsync("/api/panel/devices");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("list-d-1");
        body.Should().Contain("list-d-2");
        // pushToken must NOT leak through the List response
        body.Should().NotContain("fixture-list-tok-1");
        body.Should().NotContain("fixture-list-tok-2");
    }

    /// <summary>
    /// Y18 · Ortak Android cihazında bildirim bağı. Kayıt kullanıcıyı yalnız bu istekteki doğrulamadan alır; bağ
    /// göndermeyen eski panelin kaydı 204 alır ama pasif kalır. Android'de kaldırma cihaz kimliği, bağ ve adresin
    /// üçüyle yapılır, hesap değişse de yalnız tam eşleşeni siler ve okuma ya da kayıt hakkı vermez. Reddedilen kayıt
    /// hiçbir satıra dokunmaz. Filtreli tekil indeks, toplu güncelleme ve eşzamanlı kayıt InMemory'de yok: gerçek
    /// SQL Server, her senaryo ayrı veritabanında.
    /// </summary>
    [Collection(SqlServerCollection.Name)]
    [Trait("Category", "Testcontainers")]
    public sealed class Sql(SqlServerContainerFixture sql)
    {
        private const string Android = "android";
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        private sealed record Install(string DeviceId, string Token);
        private sealed record Member(Guid Id, string Email, string Password);

        private sealed record Row(Guid Id, Guid CustomerId, string DeviceId, string Platform, string PushToken,
            DateTimeOffset LastSeenAt, bool? RegisteredAsOwner, Guid? OperatorId, Guid? BindingId)
        {
            /// <summary>Y19'un teslim edeceği satır: bağlı kullanıcı var, Android'de bağ değeri de var.</summary>
            public bool Active => RegisteredAsOwner != null && (Platform != Android || BindingId != null);
        }

        /// <summary>
        /// Sahip önce güncel panelle kaydolur, sonra aynı cihaz eski sürüme döner: eski kayıt 204 alır ve kurulumun
        /// bağını pasifleştirir. Eski uygulamada çıkış kaydı kaldırmaz (yapay DELETE yok). Aynı cihazda kutucukları
        /// açık lisansın elemanı başlıksız kaydolunca 409, güncel panelde 0 seçimli eleman 403 alır. Hiçbirinde etkin
        /// bağ oluşmaz, reddedilen istek satırlara dokunmaz; sahibin başka cihazındaki bağ kalır. Yalnız iade seçimli
        /// eleman (G29'dan beri kullanılabilir bölüm) aynı cihazda kaydolur ve bağ ona yazılır.
        /// </summary>
        [Fact]
        public async Task OrtakAndroid_SahipKaydiHesapDegisinceKullanilmaz()
        {
            await using var factory = new DevicesFactory(await sql.CreateDatabaseAsync());
            AssertSqlServer(factory);
            var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
            await AddLicenseAsync(factory, customerId);
            // Seçim dizisiyle davet lisansın kutucuklarını açar: elemanın her panel isteği güncel sürüm ister.
            var payments = await InviteAsync(owner, ["payments"]);
            var zero = await InviteAsync(owner, []);

            var shared = NewInstall();
            var other = NewInstall();
            var otherBinding = Guid.NewGuid();
            await ExpectNoContentAsync(PostAsync(owner, other, otherBinding), "sahibin diğer cihazı");
            await ExpectNoContentAsync(PostAsync(owner, shared, Guid.NewGuid()), "ortak cihaz, güncel panel");
            (await RowsAsync(factory)).Where(r => r.Active).Should().HaveCount(2, "iki sahip cihazı bağlı");

            // Uygulamanın önceki sürümüne dönüş: bağsız kayıt normal 204, kurulumun önceki bağı pasif.
            await ExpectNoContentAsync(PostAsync(owner, shared, binding: null), "eski panelde sahip kaydı");
            var afterLegacy = await RowsAsync(factory);
            var legacyRow = afterLegacy.Should().ContainSingle(r => r.DeviceId == shared.DeviceId).Which;
            legacyRow.CustomerId.Should().Be(customerId);
            legacyRow.PushToken.Should().Be(shared.Token);
            ExpectPassive(legacyRow, "eski panelin kaydı hiçbir oturuma bağlanmaz");

            // Normal çıkış (eski uygulama cihazı kaldırmaz), aynı cihazda eleman açılır.
            using var legacyPanel = Client(factory, await LoginAsync(factory, payments), currentPanel: false);
            await ExpectProblemAsync(PostAsync(legacyPanel, shared, binding: null), HttpStatusCode.Conflict,
                OperatorPanelVersion.ProblemTitle, "başlıksız eleman kaydı");
            await ExpectProblemAsync(PostAsync(legacyPanel, shared, Guid.NewGuid()), HttpStatusCode.Conflict,
                OperatorPanelVersion.ProblemTitle, "başlıksız eleman kaydı, bağlı");

            foreach (var (member, because) in new[] { (zero, "0 seçim") })
            {
                using var current = Client(factory, await LoginAsync(factory, member), currentPanel: true);
                await ExpectProblemAsync(PostAsync(current, shared, Guid.NewGuid()), HttpStatusCode.Forbidden,
                    PanelAccessFilter.SectionForbiddenTitle, because);
                await ExpectProblemAsync(PostAsync(current, shared, binding: null), HttpStatusCode.Forbidden,
                    PanelAccessFilter.SectionForbiddenTitle, $"{because}, bağsız");
            }

            var rows = await RowsAsync(factory);
            rows.Should().BeEquivalentTo(afterLegacy, "reddedilen kayıt satır eklemez, değiştirmez, temizlemez");
            rows.Where(r => r.PushToken == shared.Token || r.DeviceId == shared.DeviceId)
                .Should().ContainSingle().Which.Active.Should().BeFalse("ortak adreste etkin bağ yok");
            var kept = rows.Where(r => r.Active).Should().ContainSingle("yalnız diğer sahip cihazı bağlı").Which;
            kept.DeviceId.Should().Be(other.DeviceId);
            kept.PushToken.Should().Be(other.Token);
            kept.RegisteredAsOwner.Should().BeTrue();
            kept.OperatorId.Should().BeNull();
            kept.BindingId.Should().Be(otherBinding);

            // Yalnız iade seçimli eleman (G29'dan beri kullanılabilir bölüm) aynı cihazda güncel panelle kaydolur.
            var returnsOnly = await InviteAsync(owner, PanelSections.Keys(PanelSection.Returns));
            using var returnsPanel = Client(factory, await LoginAsync(factory, returnsOnly), currentPanel: true);
            var returnsBinding = Guid.NewGuid();
            await ExpectNoContentAsync(PostAsync(returnsPanel, shared, returnsBinding), "yalnız 256");
            var bound = (await ActiveAsync(factory, shared)).Should().ContainSingle("yalnız 256").Which;
            bound.RegisteredAsOwner.Should().BeFalse();
            bound.OperatorId.Should().Be(returnsOnly.Id);
            bound.BindingId.Should().Be(returnsBinding);
        }

        /// <summary>
        /// Sahipten 0'a geçiş (yalnız iade G29'dan beri kayıt hakkı verir): önceki bağı yeni oturum cihaz kimliği, bağ
        /// ve adresle kaldırır (204). Eksik veya yanlış üçlü hiçbir kaydı silmez; kaldırma kayıt ya da liste hakkı vermez. Sonraki izinli eleman
        /// kaydolur; önceki bağla gelen gecikmiş silme yeni bağı etkilemez. Başka hesaba geçişte yalnız tam üçlü
        /// eski kaydı kaldırır; aynı adresin yeni hesaptaki kaydı öncekini pasifleştirir. Sahibin diğer cihazı ve
        /// yanıtlar değişmez.
        /// </summary>
        [Theory]
        [InlineData(0)]
        public async Task CihazBaginiKaldirmak_KayitYetkisiVermez(int mask)
        {
            await using var factory = new DevicesFactory(await sql.CreateDatabaseAsync());
            AssertSqlServer(factory);
            var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
            await AddLicenseAsync(factory, customerId);
            var empty = await InviteAsync(owner, PanelSections.Keys((PanelSection)mask));
            var permitted = await InviteAsync(owner, ["orders"]);

            var shared = NewInstall();
            var other = NewInstall();
            await ExpectNoContentAsync(PostAsync(owner, other, Guid.NewGuid()), "sahibin diğer cihazı");
            var otherRow = (await RowsAsync(factory)).Single();
            var first = Guid.NewGuid();
            await ExpectNoContentAsync(PostAsync(owner, shared, first), "ortak cihazda sahip");

            // Sahip çıkar, aynı cihazda seçimsiz eleman açılır; önceki bağ bu oturumla kaldırılır.
            using var e = Client(factory, await LoginAsync(factory, empty), currentPanel: true);
            var other2 = NewInstall();
            foreach (var (token, device, binding, because) in new (string, string?, Guid?, string)[]
                     {
                         (shared.Token, null, null, "yalnız adres"),
                         (shared.Token, shared.DeviceId, null, "adres ve cihaz"),
                         (shared.Token, null, first, "adres ve bağ"),
                         (shared.Token, shared.DeviceId, Guid.NewGuid(), "yanlış bağ"),
                         (shared.Token, other2.DeviceId, first, "yanlış cihaz"),
                         (other2.Token, shared.DeviceId, first, "yanlış adres"),
                     })
            {
                await ExpectNoContentAsync(DeleteAsync(e, token, device, binding), because);
                await ExpectNoContentAsync(DeleteAsync(owner, token, device, binding), $"sahipten {because}");
                (await ActiveAsync(factory, shared)).Should().ContainSingle(because)
                    .Which.BindingId.Should().Be(first, because);
            }

            await ExpectNoContentAsync(DeleteAsync(e, shared.Token, shared.DeviceId, first), "tam üçlü");
            (await RowsAsync(factory)).Where(r => r.PushToken == shared.Token).Should().BeEmpty("bağ kaldırıldı");

            // Kaldırma hak vermez: kayıt ve başkalarının cihaz listesi kapalı.
            await ExpectProblemAsync(PostAsync(e, shared, Guid.NewGuid()), HttpStatusCode.Forbidden,
                PanelAccessFilter.SectionForbiddenTitle, "kaldırmadan sonra kayıt");
            await ExpectProblemAsync(e.GetAsync("/api/panel/devices"), HttpStatusCode.Forbidden,
                PanelAccessFilter.OwnerOnlyTitle, "seçimsiz elemanın listesi");
            (await RowsAsync(factory)).Where(r => r.PushToken == shared.Token).Should().BeEmpty();

            // Sonraki izinli eleman kaydolur ve bağ ona yazılır.
            using var p = Client(factory, await LoginAsync(factory, permitted), currentPanel: true);
            var second = Guid.NewGuid();
            await ExpectNoContentAsync(PostAsync(p, shared, second), "izinli eleman");
            var bound = (await ActiveAsync(factory, shared)).Should().ContainSingle().Which;
            bound.CustomerId.Should().Be(customerId);
            bound.RegisteredAsOwner.Should().BeFalse();
            bound.OperatorId.Should().Be(permitted.Id);
            bound.BindingId.Should().Be(second);

            // Önceki bağla gecikmiş silme, kimden gelirse gelsin, yeni bağı etkilemez; tekrarlı çıkış da.
            foreach (var client in new[] { e, owner, p, e })
                await ExpectNoContentAsync(DeleteAsync(client, shared.Token, shared.DeviceId, first), "gecikmiş silme");
            (await ActiveAsync(factory, shared)).Should().ContainSingle().Which.Should().BeEquivalentTo(bound);
            await ExpectProblemAsync(p.GetAsync("/api/panel/devices"), HttpStatusCode.Forbidden,
                PanelAccessFilter.OwnerOnlyTitle, "izinli eleman başkalarının cihazlarını listeleyemez");

            // Başka hesaba geçiş: eksik üçlü kaldıramaz, tam üçlü kaldırır, tekrarı etkisiz.
            var (foreign, foreignId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
            await ExpectNoContentAsync(DeleteAsync(foreign, shared.Token, null, null), "yabancı, yalnız adres");
            await ExpectNoContentAsync(DeleteAsync(foreign, shared.Token, shared.DeviceId, null), "yabancı, bağsız");
            (await ActiveAsync(factory, shared)).Should().ContainSingle().Which.BindingId.Should().Be(second);
            await ExpectNoContentAsync(DeleteAsync(foreign, shared.Token, shared.DeviceId, second), "yabancı, tam üçlü");
            await ExpectNoContentAsync(DeleteAsync(foreign, shared.Token, shared.DeviceId, second), "tekrarlı çıkış");
            (await RowsAsync(factory)).Where(r => r.PushToken == shared.Token).Should().BeEmpty();

            // Kaldırılmadan hesap değişse de adres tek alıcıya bağlı kalır: yeni hesabın kaydı öncekini pasifleştirir.
            var third = Guid.NewGuid();
            await ExpectNoContentAsync(PostAsync(p, shared, third), "izinli eleman yeniden");
            var fourth = Guid.NewGuid();
            await ExpectNoContentAsync(PostAsync(foreign, shared, fourth), "yabancı sahip aynı adreste");
            await ExpectNoContentAsync(DeleteAsync(p, shared.Token, shared.DeviceId, third), "eski hesabın gecikmiş silmesi");
            var moved = (await ActiveAsync(factory, shared)).Should().ContainSingle().Which;
            moved.CustomerId.Should().Be(foreignId);
            moved.RegisteredAsOwner.Should().BeTrue();
            moved.OperatorId.Should().BeNull();
            moved.BindingId.Should().Be(fourth);

            var rows = await RowsAsync(factory);
            rows.Where(r => r.PushToken == shared.Token && !r.Active).Should().ContainSingle()
                .Which.Should().Match<Row>(r => r.CustomerId == customerId && r.RegisteredAsOwner == null
                    && r.OperatorId == null && r.BindingId == null, "önceki hesabın kaydı pasif");
            rows.Single(r => r.Id == otherRow.Id).Should().BeEquivalentTo(otherRow, "sahibin diğer cihazı değişmez");

            // Liste yalnız sahipte; adres ve bağ yanıtta yok.
            using var list = await owner.GetAsync("/api/panel/devices");
            list.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await list.Content.ReadAsStringAsync();
            body.Should().Contain(other.DeviceId).And.Contain(shared.DeviceId);
            foreach (var secret in new[] { other.Token, shared.Token, first.ToString(), second.ToString(),
                         third.ToString(), fourth.ToString(), otherRow.BindingId!.Value.ToString() })
                body.Should().NotContainEquivalentOf(secret);
        }

        /// <summary>
        /// Aynı adrese iki hesaptan ve aynı hesaptan eşzamanlı kayıt: hepsi 204, adreste tek etkin bağ. Tekil indeks
        /// yarışı ayırır, kayıt temiz izleyiciyle yeniden denenir; 500 dönmez.
        /// </summary>
        [Fact]
        public async Task AyniAdres_EszamanliKayit_TekEtkinBag()
        {
            await using var factory = new DevicesFactory(await sql.CreateDatabaseAsync());
            AssertSqlServer(factory);
            var (a, aId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
            var (b, bId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);

            for (var round = 0; round < 6; round++)
            {
                var install = NewInstall();
                var sends = new[] { a, b, a, b }.Select(c => PostAsync(c, install, Guid.NewGuid())).ToArray();
                foreach (var send in sends) await ExpectNoContentAsync(send, $"tur {round}");

                var rows = (await RowsAsync(factory)).Where(r => r.PushToken == install.Token).ToList();
                rows.Select(r => r.CustomerId).Should().BeEquivalentTo([aId, bId], "hesap başına tek kurulum satırı");
                rows.Where(r => r.Active).Should().ContainSingle($"tur {round}: adreste tek etkin bağ");
            }
        }

        /// <summary>
        /// Aynı adresin iki hesaptan ilk kaydı aynı anda yazmaya varır (ortak cihaz). Adres başına kilit ikinciyi
        /// bekletir: tekil indeks ihlali olmaz, EF'in komut ve kayıt hatası günlükleri adresi (ihlal iletisindeki
        /// anahtar değeri) hiçbir düzeyde yazmaz. İkisi de 204, adreste tek etkin bağ (sonra gelenin).
        /// </summary>
        [Fact]
        public async Task AyniAdres_EszamanliIlkKayit_AdresGunlugeYazilmaz()
        {
            await using var factory = new DevicesFactory(await sql.CreateDatabaseAsync());
            AssertSqlServer(factory);
            var (a, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
            var (b, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
            var install = NewInstall();

            // İlk varan ekleme ikincisini (en çok 3 sn) bekler: kilit yoksa iki ekleme aynı anda indekse varır.
            var arrived = 0;
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            factory.OnCommand = async (sqlText, ct) =>
            {
                if (!sqlText.Contains("INSERT INTO [PushDevices]", StringComparison.Ordinal)) return;
                if (Interlocked.Increment(ref arrived) >= 2) second.TrySetResult();
                else await Task.WhenAny(second.Task, Task.Delay(TimeSpan.FromSeconds(3), ct));
            };

            var sends = new[] { a, b }.Select(c => PostAsync(c, install, Guid.NewGuid())).ToArray();
            foreach (var send in sends) await ExpectNoContentAsync(send, "eşzamanlı ilk kayıt");
            factory.OnCommand = (_, _) => Task.CompletedTask;

            arrived.Should().BeGreaterThanOrEqualTo(2, "iki kayıt da eklemeye vardı");
            (await RowsAsync(factory)).Where(r => r.PushToken == install.Token && r.Active)
                .Should().ContainSingle("adreste tek etkin bağ");
            // Debug dahil: SaveChangesFailed (Debug) ihlal istisnasını, dolayısıyla anahtar değerini taşır.
            factory.Log.Entries
                .Where(e => $"{e.Message}\n{e.Exception}".Contains(install.Token, StringComparison.OrdinalIgnoreCase))
                .Select(e => $"{e.Category} {e.Level}")
                .Should().BeEmpty("adres günlüğe yazılmaz");
            factory.Log.Entries
                .Where(e => e.Level >= LogLevel.Error && e.Category.StartsWith("Microsoft.EntityFrameworkCore"))
                .Select(e => $"{e.Category} {e.Message}")
                .Should().BeEmpty("normal yarış tekil indekse varmaz");
        }

        /// <summary>
        /// Kayıt kurulum satırını okuduktan sonra, yazmadan önce satır silinir (önceki bağla gecikmiş Android silmesi
        /// ya da müşteri temizliği). Güncelleme 0 satır etkiler; kayıt bunu yarış sayar, yeniden dener ve yeni bağı
        /// ekler: 204, 500 değil.
        /// </summary>
        [Fact]
        public async Task KayitOkumaIleYazmaArasindaSatirSilinirse_YenidenEklenir()
        {
            await using var factory = new DevicesFactory(await sql.CreateDatabaseAsync());
            AssertSqlServer(factory);
            var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
            var install = NewInstall();
            await ExpectNoContentAsync(PostAsync(owner, install, Guid.NewGuid()), "ilk kayıt");

            var deleted = 0;
            factory.OnCommand = async (sqlText, ct) =>
            {
                if (!sqlText.Contains("UPDATE [PushDevices] SET", StringComparison.Ordinal)
                    || Interlocked.Exchange(ref deleted, 1) == 1) return;
                await using var connection = new SqlConnection(factory.ConnectionString);
                await connection.OpenAsync(ct);
                await using var delete = connection.CreateCommand();
                delete.CommandText = "DELETE FROM [PushDevices] WHERE [CustomerId] = @c AND [DeviceId] = @d";
                delete.Parameters.AddWithValue("@c", customerId);
                delete.Parameters.AddWithValue("@d", install.DeviceId);
                (await delete.ExecuteNonQueryAsync(ct)).Should().Be(1, "satır okumadan sonra silindi");
            };

            var binding = Guid.NewGuid();
            await ExpectNoContentAsync(PostAsync(owner, install, binding), "silinen satıra yeniden kayıt");
            factory.OnCommand = (_, _) => Task.CompletedTask;

            deleted.Should().Be(1, "silme yazmadan önce çalıştı");
            var row = (await ActiveAsync(factory, install)).Should().ContainSingle().Which;
            row.CustomerId.Should().Be(customerId);
            row.RegisteredAsOwner.Should().BeTrue();
            row.BindingId.Should().Be(binding);
        }

        /// <summary>
        /// Android dışı kaldırma müşteriyle birlikte kullanıcıyı da eşleştirir: aynı lisansta sahip elemanın, eleman
        /// sahibin, bir eleman ötekinin iOS kaydını silemez (204, satır yerinde). Kendi kaydını silen kaldırır.
        /// </summary>
        [Fact]
        public async Task AndroidDisi_Kaldirma_SahipVeElemanBirbirininKaydiniSilmez()
        {
            await using var factory = new DevicesFactory(await sql.CreateDatabaseAsync());
            AssertSqlServer(factory);
            var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
            await AddLicenseAsync(factory, customerId);
            using var staff = Client(factory, await LoginAsync(factory, await InviteAsync(owner, ["orders"])), true);
            using var peer = Client(factory, await LoginAsync(factory, await InviteAsync(owner, ["payments"])), true);

            var ownerIos = NewInstall();
            var staffIos = NewInstall();
            await ExpectNoContentAsync(PostIosAsync(owner, ownerIos), "sahibin iOS kaydı");
            await ExpectNoContentAsync(PostIosAsync(staff, staffIos), "elemanın iOS kaydı");
            var before = await RowsAsync(factory);
            before.Should().HaveCount(2);

            foreach (var (client, install, because) in new[]
                     {
                         (staff, ownerIos, "eleman sahibin kaydını"),
                         (peer, ownerIos, "diğer eleman sahibin kaydını"),
                         (owner, staffIos, "sahip elemanın kaydını"),
                         (peer, staffIos, "diğer eleman elemanın kaydını"),
                     })
            {
                await ExpectNoContentAsync(DeleteAsync(client, install.Token, null, null), because);
                (await RowsAsync(factory)).Should().BeEquivalentTo(before, $"{because} silemez");
            }

            await ExpectNoContentAsync(DeleteAsync(owner, ownerIos.Token, null, null), "sahip kendi kaydını");
            await ExpectNoContentAsync(DeleteAsync(staff, staffIos.Token, null, null), "eleman kendi kaydını");
            (await RowsAsync(factory)).Should().BeEmpty("herkes yalnız kendi kaydını kaldırır");
        }

        // ---- istek ----

        private static Install NewInstall() => new($"dev-{Guid.NewGuid():N}", $"fcm-{Guid.NewGuid():N}");

        /// <summary>Bağ verilmezse alan hiç gönderilmez (eski panel).</summary>
        private static Task<HttpResponseMessage> PostAsync(HttpClient client, Install install, Guid? binding) =>
            binding is { } value
                ? client.PostAsJsonAsync("/api/panel/devices", new
                {
                    deviceId = install.DeviceId, platform = Android, pushToken = install.Token, bindingId = value,
                })
                : client.PostAsJsonAsync("/api/panel/devices", new
                {
                    deviceId = install.DeviceId, platform = Android, pushToken = install.Token,
                });

        private static Task<HttpResponseMessage> PostIosAsync(HttpClient client, Install install) =>
            client.PostAsJsonAsync("/api/panel/devices",
                new { deviceId = install.DeviceId, platform = "ios", pushToken = install.Token });

        private static async Task<HttpResponseMessage> DeleteAsync(
            HttpClient client, string token, string? deviceId, Guid? binding)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Delete, $"/api/panel/devices/{Uri.EscapeDataString(token)}");
            if (deviceId is not null)
                request.Headers.TryAddWithoutValidation(PanelDevicesController.DeviceIdHeader, deviceId);
            if (binding is not null)
                request.Headers.TryAddWithoutValidation(PanelDevicesController.BindingHeader, binding.Value.ToString());
            return await client.SendAsync(request);
        }

        private static async Task ExpectNoContentAsync(Task<HttpResponseMessage> send, string because)
        {
            using var resp = await send;
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, $"{because}: {raw}");
            raw.Should().BeEmpty(because);
        }

        private static async Task ExpectProblemAsync(
            Task<HttpResponseMessage> send, HttpStatusCode status, string title, string because)
        {
            using var resp = await send;
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(status, $"{because}: {raw}");
            JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be(title, because);
        }

        private static void ExpectPassive(Row row, string because)
        {
            row.RegisteredAsOwner.Should().BeNull(because);
            row.OperatorId.Should().BeNull(because);
            row.BindingId.Should().BeNull(because);
            row.Active.Should().BeFalse(because);
        }

        private static async Task<Member> InviteAsync(HttpClient owner, string[] permissions)
        {
            var email = $"{Guid.NewGuid():N}@example.test";
            var password = $"pwd-{Guid.NewGuid():N}";
            using var resp = await owner.PostAsJsonAsync("/api/panel/operators",
                new { email, name = "Ekip", password, permissions });
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Created, raw);
            using var doc = JsonDocument.Parse(raw);
            return new Member(doc.RootElement.GetProperty("id").GetGuid(), email, password);
        }

        private static async Task<string> LoginAsync(ApiFactory factory, Member who)
        {
            using var client = factory.CreateClient().WithCurrentPanel();
            using var resp = await client.PostAsJsonAsync("/api/v1/auth/operator-login",
                new { email = who.Email, password = who.Password });
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.GetProperty("token").GetString()!;
        }

        /// <summary>Aynı oturumun güncel ya da eski (başlıksız) paneli.</summary>
        private static HttpClient Client(ApiFactory factory, string token, bool currentPanel)
        {
            var client = factory.CreateClient();
            if (currentPanel) client.WithCurrentPanel();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        // ---- veritabanı ----

        private static void AssertSqlServer(ApiFactory factory)
        {
            using var scope = factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
        }

        private static async Task AddLicenseAsync(ApiFactory factory, Guid customerId)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Licenses.Add(new License
            {
                Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
                SkuCode = "STD", ActivationSlots = 1, IssuedAt = DateTimeOffset.UtcNow.AddDays(-1),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            });
            await db.SaveChangesAsync();
        }

        private static async Task<List<Row>> RowsAsync(ApiFactory factory)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            return await db.PushDevices.AsNoTracking()
                .OrderBy(d => d.DeviceId).ThenBy(d => d.CustomerId)
                .Select(d => new Row(d.Id, d.CustomerId, d.DeviceId, d.Platform, d.PushToken, d.LastSeenAt,
                    d.RegisteredAsOwner, d.OperatorId, d.BindingId))
                .ToListAsync();
        }

        private static async Task<List<Row>> ActiveAsync(ApiFactory factory, Install install) =>
            (await RowsAsync(factory)).Where(r => r.PushToken == install.Token && r.Active).ToList();

        /// <summary>
        /// Güncel panel sürümü, uygulamanın günlük satırları (<see cref="Log"/>) ve her SQL komutundan hemen önce
        /// çağrılan kanca (<see cref="OnCommand"/>; yarışları belirli bir sıraya sokmak için).
        /// </summary>
        private sealed class DevicesFactory(string connection) : RelationalApiFactory(connection)
        {
            public string ConnectionString { get; } = connection;

            /// <summary>
            /// Debug ve üstü günlük satırları (prod Information'da; Debug, EF'in SaveChangesFailed kaydını da kapsar).
            /// Trace dışarıda: MVC orada eylem bağımsız değişkenlerini yazar, uygulamanın açtığı bir düzey değil.
            /// </summary>
            public LogRecorderProvider Log { get; } = new(LogLevel.Debug);

            public Func<string, CancellationToken, Task> OnCommand { get; set; } = (_, _) => Task.CompletedTask;

            protected override IDictionary<string, string?> ExtraConfig =>
                new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };

            protected override void ConfigureWebHost(IWebHostBuilder builder)
            {
                base.ConfigureWebHost(builder);
                builder.ConfigureLogging(l => l
                    .AddProvider(Log)
                    .AddFilter<LogRecorderProvider>(null, LogLevel.Debug));
            }

            protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) =>
                opt.AddInterceptors(new Hook(this));

            private sealed class Hook(DevicesFactory owner) : DbCommandInterceptor
            {
                public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                    DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
                    CancellationToken ct = default)
                {
                    await owner.OnCommand(command.CommandText, ct);
                    return result;
                }

                public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
                    DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
                    CancellationToken ct = default)
                {
                    await owner.OnCommand(command.CommandText, ct);
                    return result;
                }
            }
        }
    }
}
