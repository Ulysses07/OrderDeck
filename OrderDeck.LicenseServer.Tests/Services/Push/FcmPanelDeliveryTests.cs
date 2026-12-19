using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FirebaseAdmin.Messaging;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Push;

/// <summary>
/// Y19 · Gerçek <see cref="FcmNotificationSender"/>'ın hazırladığı ileti listesi. <see cref="ApiFactory"/>'nin
/// kayıtçısı (<see cref="RecordingNotificationSender"/>) alıcı seçmez; burada üretimdeki gönderici kurulur ve yalnız
/// dış FCM aktarımı (<see cref="IFcmBatchTransport"/>) kayıtçıyla değiştirilir, ağa çıkılmaz. Beş yayıncı olayının
/// her birinde iletilerin adresi, sayısı, başlığı, gövdesi ve verisi birebir karşılaştırılır. İzin, iptal ve bağ
/// değişiklikleri başka SQL bağlantısından ya da gerçek uçlardan yapılır; cihaz yeniden kaydolmaz. Gerçek SQL Server,
/// her senaryo ayrı veritabanında.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class FcmPanelDeliveryTests(SqlServerContainerFixture sql)
{
    private const string Android = "android";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Sahip, farklı seçimli iki eleman, yalnız iade seçimli eleman, iptal edilmiş eleman, eski bağsız cihaz ve başka
    /// hesap. Her olay yalnız sahibe ve o olayın bölümü açık elemana gider; yalnız iade seçimli eleman kaydolur (G29) ama
    /// beş olayın hiçbirini almaz. İki gönderim arasında izin başka bağlantıdan kalkınca, cihaz
    /// yeniden kaydolmadan, ikinci gönderimde o adres yoktur; diğer geçerli alıcılar korunur. Son alıcı da gidince
    /// aktarım hiç çağrılmaz.
    /// </summary>
    [Fact]
    public async Task KayitliCihaz_SonrakiGonderimdeGuncelYetki()
    {
        await using var factory = new DeliveryFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseId = await AddLicenseAsync(factory, customerId);
        var pay = await InviteAsync(owner, ["payments"]);
        var ord = await InviteAsync(owner, ["orders"]);
        var ret = await InviteAsync(owner, PanelSections.Keys(PanelSection.Returns));
        var revoked = await InviteAsync(owner, ["payments", "orders"]);
        var foreign = await ForeignOwnerAsync(factory);

        var ownerDev = NewInstall();
        var ownerBinding = Guid.NewGuid();
        await ExpectNoContentAsync(PostAsync(owner, ownerDev, ownerBinding), "sahip");
        await ExpectNoContentAsync(PostAsync(owner, NewInstall(), binding: null), "eski bağsız sahip cihazı");
        using var payClient = Client(factory, await LoginAsync(factory, pay));
        using var ordClient = Client(factory, await LoginAsync(factory, ord));
        using var retClient = Client(factory, await LoginAsync(factory, ret));
        using var revokedClient = Client(factory, await LoginAsync(factory, revoked));
        var payDev = NewInstall();
        var ordDev = NewInstall();
        var retDev = NewInstall();
        var revokedDev = NewInstall();
        await ExpectNoContentAsync(PostAsync(payClient, payDev, Guid.NewGuid()), "ödeme elemanı");
        await ExpectNoContentAsync(PostAsync(ordClient, ordDev, Guid.NewGuid()), "sipariş elemanı");
        await ExpectNoContentAsync(PostAsync(retClient, retDev, Guid.NewGuid()), "yalnız iade elemanı");
        await ExpectNoContentAsync(PostAsync(revokedClient, revokedDev, Guid.NewGuid()), "sonra iptal edilen eleman");
        await ExecAsync(factory, "UPDATE OperatorUsers SET RevokedAt = SYSDATETIMEOFFSET() WHERE Id = @id",
            revoked.Id);

        var ownerTarget = new Target(ownerDev.Token, null, PanelSection.All);
        var payTarget = new Target(payDev.Token, pay.Id, PanelSection.Payments);
        var ordTarget = new Target(ordDev.Token, ord.Id, PanelSection.Orders);
        // Yalnız iade seçimli kayıt hedefler arasında: beş olaydan hiçbirinin bölümü açık değil, ileti hazırlanmamalı.
        var retTarget = new Target(retDev.Token, ret.Id, PanelSection.Returns);
        await ExpectDeliveryAsync(factory, customerId, licenseId, [ownerTarget, payTarget, ordTarget, retTarget],
            "ilk gönderim");
        await ExpectDeliveryAsync(factory, foreign.CustomerId, foreign.LicenseId,
            [new Target(foreign.Token, null, PanelSection.All)], "başka hesap yalnız kendi sahibine");

        // İzin başka bağlantıdan kalkar; cihaz kaydı olduğu gibi durur, sonraki gönderim onu seçmez.
        await ExecAsync(factory, "UPDATE OperatorUsers SET SectionMask = 0 WHERE Id = @id", pay.Id);
        (await ActiveTokensAsync(factory)).Should().Contain(payDev.Token, "yeniden kayıt ya da silme yok");
        await ExpectDeliveryAsync(factory, customerId, licenseId, [ownerTarget, ordTarget], "ödeme izni kalktı");

        // Sahip kendi bağını kaldırır, son elemanın izni de kalkar: alıcı yok, aktarım çağrılmaz.
        await ExpectNoContentAsync(DeleteAsync(owner, ownerDev.Token, ownerDev.DeviceId, ownerBinding), "sahip çıkışı");
        await ExecAsync(factory, "UPDATE OperatorUsers SET SectionMask = 0 WHERE Id = @id", ord.Id);
        (await ActiveTokensAsync(factory)).Should().Contain([payDev.Token, ordDev.Token, revokedDev.Token]);
        await ExpectDeliveryAsync(factory, customerId, licenseId, [], "son izin de kalktı");
    }

    /// <summary>
    /// Kayıttan sonra eleman sahip tarafından silinir, başka eleman iptal edilir, üçüncüsünün bağlı lisansı iptal
    /// edilir. Cihaz satırları durur; gerçek göndericinin hazırladığı listede yalnız geçerli alıcılar kalır. Sahip
    /// ve bağsız eski cihaz kuralı değişmez.
    /// </summary>
    [Fact]
    public async Task GercekGonderici_IptaldenSonraHazirlananAlicilar()
    {
        await using var factory = new DeliveryFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseId = await AddLicenseAsync(factory, customerId);
        var deleted = await InviteAsync(owner, ["payments", "orders"]);
        var revoked = await InviteAsync(owner, OperatorPanelTestKit.MigratedPermissions(OperatorRoles.Staff));
        var stock = await InviteAsync(owner, OperatorPanelTestKit.MigratedPermissions(OperatorRoles.Stock));
        var kept = await InviteAsync(owner, ["orders", "reports"]);
        var foreign = await ForeignOwnerAsync(factory);

        var ownerDev = NewInstall();
        await ExpectNoContentAsync(PostAsync(owner, ownerDev, Guid.NewGuid()), "sahip");
        await ExpectNoContentAsync(PostAsync(owner, NewInstall(), binding: null), "eski bağsız sahip cihazı");
        var devices = new Dictionary<Guid, Install>();
        foreach (var member in new[] { deleted, revoked, stock, kept })
        {
            using var client = Client(factory, await LoginAsync(factory, member));
            var install = NewInstall();
            await ExpectNoContentAsync(PostAsync(client, install, Guid.NewGuid()), "eleman kaydı");
            devices[member.Id] = install;
        }

        var ownerTarget = new Target(ownerDev.Token, null, PanelSection.All);
        var keptTarget = new Target(devices[kept.Id].Token, kept.Id, PanelSection.Orders | PanelSection.Reports);
        await ExpectDeliveryAsync(factory, customerId, licenseId,
        [
            ownerTarget, keptTarget,
            new Target(devices[deleted.Id].Token, deleted.Id, PanelSection.Payments | PanelSection.Orders),
            new Target(devices[revoked.Id].Token, revoked.Id, PanelSection.All),
            // Göçteki stok elemanı (katalog + stok) hiçbir yayıncı olayını almaz.
        ], "iptalden önce");

        using (var resp = await owner.DeleteAsync($"/api/panel/operators/{deleted.Id}"))
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, "sahip elemanı siler");
        await ExecAsync(factory, "UPDATE OperatorUsers SET RevokedAt = SYSDATETIMEOFFSET() WHERE Id = @id",
            revoked.Id);
        (await ActiveTokensAsync(factory)).Should().Contain(devices.Values.Select(d => d.Token),
            "cihaz satırları durur; seçim gönderim anında yapılır");
        await ExpectDeliveryAsync(factory, customerId, licenseId, [ownerTarget, keptTarget], "silme ve iptalden sonra");

        // Bağlı lisans iptal edilince eleman alıcı değildir; sahip lisanstan bağımsız alır.
        await ExecAsync(factory, "UPDATE Licenses SET RevokedAt = SYSDATETIMEOFFSET() WHERE Id = @id", licenseId);
        await ExpectDeliveryAsync(factory, customerId, licenseId, [ownerTarget], "bağlı lisans iptal");
        await ExpectDeliveryAsync(factory, foreign.CustomerId, foreign.LicenseId,
            [new Target(foreign.Token, null, PanelSection.All)], "başka hesap etkilenmez");
    }

    /// <summary>
    /// Y18'in ortak Android senaryosu gerçek göndericide: sahip güncel panelle kaydolur, sonra eski sürüme döner
    /// (bağsız kayıt) ve normal çıkış yapar, yapay DELETE yok. Aynı cihazda başlıksız eleman 409, güncel panelde 0
    /// seçimli eleman 403 alır (yalnız iade G29'dan beri kullanılabilir bölümdür). Her adımdan sonra beş olayda bu
    /// adrese tek ileti hazırlanmaz; sahibin diğer cihazı kendi bildirimini alır. Sonra güncel uygulamanın hesap değişimindeki gerçek kaldırması: yeni
    /// geçerli kayıttan sonra yalnız yeni kullanıcının izinli olayları bu adrese ulaşır.
    /// </summary>
    [Fact]
    public async Task OrtakAndroid_SahiptenBosSecime_IletiHazirlanmaz()
    {
        await using var factory = new DeliveryFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseId = await AddLicenseAsync(factory, customerId);
        var payments = await InviteAsync(owner, ["payments"]);
        var zero = await InviteAsync(owner, []);

        var shared = NewInstall();
        var other = NewInstall();
        await ExpectNoContentAsync(PostAsync(owner, other, Guid.NewGuid()), "sahibin diğer cihazı");
        await ExpectNoContentAsync(PostAsync(owner, shared, Guid.NewGuid()), "ortak cihaz, güncel panel");
        var otherTarget = new Target(other.Token, null, PanelSection.All);
        await ExpectDeliveryAsync(factory, customerId, licenseId,
            [otherTarget, new Target(shared.Token, null, PanelSection.All)], "ilk kayıt anında");

        // Uygulamanın önceki sürümüne dönüş: bağsız kayıt kurulumun bağını pasifleştirir; çıkış kaldırmaz.
        await ExpectNoContentAsync(PostAsync(owner, shared, binding: null), "eski panelde sahip kaydı");
        await ExpectDeliveryAsync(factory, customerId, licenseId, [otherTarget], "eski panel kaydından sonra");

        using var legacyPanel = Client(factory, await LoginAsync(factory, payments), currentPanel: false);
        await ExpectProblemAsync(PostAsync(legacyPanel, shared, binding: null), HttpStatusCode.Conflict,
            OperatorPanelVersion.ProblemTitle, "başlıksız eleman kaydı");
        await ExpectDeliveryAsync(factory, customerId, licenseId, [otherTarget], "başlıksız elemanın 409'undan sonra");

        foreach (var (member, because) in new[] { (zero, "0 seçim") })
        {
            using var current = Client(factory, await LoginAsync(factory, member));
            await ExpectProblemAsync(PostAsync(current, shared, Guid.NewGuid()), HttpStatusCode.Forbidden,
                PanelAccessFilter.SectionForbiddenTitle, because);
            await ExpectDeliveryAsync(factory, customerId, licenseId, [otherTarget], $"{because} kayıt denemesinden sonra");
        }

        // Güncel uygulama: sahip yeniden bağlanır, hesap değişiminde bağ cihaz kimliği, bağ ve adresle kaldırılır.
        var ownerBinding = Guid.NewGuid();
        await ExpectNoContentAsync(PostAsync(owner, shared, ownerBinding), "güncel sahip kaydı");
        await ExpectDeliveryAsync(factory, customerId, licenseId,
            [otherTarget, new Target(shared.Token, null, PanelSection.All)], "güncel sahip bağı");
        using var zeroClient = Client(factory, await LoginAsync(factory, zero));
        await ExpectNoContentAsync(DeleteAsync(zeroClient, shared.Token, shared.DeviceId, ownerBinding),
            "hesap değişiminde gerçek kaldırma");
        await ExpectDeliveryAsync(factory, customerId, licenseId, [otherTarget], "kaldırmadan sonra");

        // Yeni geçerli kayıt: yalnız yeni kullanıcının izinli olayları ve onun kimliğiyle.
        using var paymentsClient = Client(factory, await LoginAsync(factory, payments));
        await ExpectNoContentAsync(PostAsync(paymentsClient, shared, Guid.NewGuid()), "izinli eleman");
        await ExpectDeliveryAsync(factory, customerId, licenseId,
            [otherTarget, new Target(shared.Token, payments.Id, PanelSection.Payments)], "yeni geçerli kayıt");
    }

    /// <summary>
    /// Y31 · Geçiş provasının cihaz adımı. Sahibin eski Android uygulaması bildirimi göç öncesi (X) şemaya kaydetmiştir;
    /// gerçek göçten sonra satır pasiftir ve lisans açılana kadar X'teki gibi her olayı alır. Sahip eski uygulamadan
    /// normal çıkış yapar, yapay DELETE yok. Lisansın
    /// kutucukları davetle açılınca aynı cihazda başlıksız eleman 409, güncel panelde 0 seçimli eleman 403 alır (yalnız
    /// iade G29'dan beri kullanılabilir bölümdür); her adımdan sonra gerçek gönderici beş olayda bu adrese ileti
    /// hazırlamaz, sahibin güncel cihazı kendi bildirimini alır. Güncel sahip aynı cihazda kaydolup hesap değişiminde Y29'un gerçek kaldırmasıyla bağı bırakır;
    /// sonraki izinli kayıtta yalnız yeni kullanıcının izinli olayları bu adrese hazırlanır.
    /// </summary>
    [Fact]
    public async Task Gecis_EskiSahipCihazi_AcilistanSonraIletiHazirlanmaz()
    {
        var connection = await sql.CreateDatabaseAsync();
        var now = DateTimeOffset.UtcNow;
        var shared = NewInstall();
        Guid customerId, licenseId;
        var credential = $"pwd-{Guid.NewGuid():N}";
        await using (var db = new LicenseDbContext(
                         new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connection).Options))
        {
            db.Database.IsSqlServer().Should().BeTrue();
            await db.GetService<IMigrator>().MigrateAsync(
                OrderDeck.LicenseServer.Tests.Data.OperatorSectionsUpgrade.Migrations(db).Previous);
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync();
            customerId = await OrderDeck.LicenseServer.Tests.Data.OperatorScopeSeed.CustomerAsync(conn, now);
            licenseId = await OrderDeck.LicenseServer.Tests.Data.OperatorScopeSeed.LicenseAsync(
                conn, customerId, now.AddDays(-1), now.AddYears(1), bank: false);
            await using (var cmd = new SqlCommand(
                             """
                             INSERT INTO [PushDevices] ([Id], [CustomerId], [DeviceId], [Platform], [PushToken], [CreatedAt], [LastSeenAt])
                             VALUES (@id, @customer, @device, @platform, @token, @now, @now);
                             UPDATE [Customers] SET [PasswordHash] = @hash, [EmailConfirmedAt] = @now WHERE [Id] = @customer;
                             """, conn))
            {
                cmd.Parameters.AddWithValue("@id", Guid.NewGuid());
                cmd.Parameters.AddWithValue("@customer", customerId);
                cmd.Parameters.AddWithValue("@device", shared.DeviceId);
                cmd.Parameters.AddWithValue("@platform", Android);
                cmd.Parameters.AddWithValue("@token", shared.Token);
                cmd.Parameters.AddWithValue("@now", now);
                cmd.Parameters.AddWithValue("@hash", new PasswordHasher().Hash(credential));
                (await cmd.ExecuteNonQueryAsync()).Should().Be(2);
            }
            await db.Database.MigrateAsync();
        }

        await using var factory = new DeliveryFactory(connection);
        AssertSqlServer(factory);
        (await ActiveTokensAsync(factory)).Should().BeEmpty("göç öncesi cihaz kaydı pasif kalır");
        // Lisans açılana kadar pasif satır X'teki gibi her olayı alır: ilk dağıtım sahibin bildirimini kesmez.
        var legacyTarget = new Target(shared.Token, null, PanelSection.All);
        string email;
        using (var scope = factory.Services.CreateScope())
            email = await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Customers.AsNoTracking()
                .Where(c => c.Id == customerId).Select(c => c.Email).SingleAsync();
        using var owner = factory.CreateClient();
        using (var login = await owner.PostAsJsonAsync("/api/v1/auth/login", new { email, password = credential }))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
            owner.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", doc.RootElement.GetProperty("token").GetString());
        }
        await ExpectDeliveryAsync(factory, customerId, licenseId, [legacyTarget], "göçten hemen sonra, açılış öncesi");

        // Sahibin güncel uygulamalı diğer cihazı; eski uygulamadan normal çıkış hiçbir istek göndermez.
        var other = NewInstall();
        await ExpectNoContentAsync(PostAsync(owner, other, Guid.NewGuid()), "sahibin güncel cihazı");
        var otherTarget = new Target(other.Token, null, PanelSection.All);
        await ExpectDeliveryAsync(factory, customerId, licenseId, [otherTarget, legacyTarget],
            "eski uygulamadan çıkıştan sonra, açılış öncesi (X'te de alırdı)");

        // Kutucuklar davetle açılır.
        var payments = await InviteAsync(owner, ["payments"]);
        var zero = await InviteAsync(owner, []);
        using (var scope = factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Licenses.AsNoTracking()
                .Where(l => l.Id == licenseId).Select(l => l.OperatorSectionsEnabledAt).SingleAsync())
                .Should().NotBeNull("seçimli davet lisansı açar");

        using (var legacyPanel = Client(factory, await LoginAsync(factory, payments), currentPanel: false))
            await ExpectProblemAsync(PostAsync(legacyPanel, shared, binding: null), HttpStatusCode.Conflict,
                OperatorPanelVersion.ProblemTitle, "eski Android'de başlıksız eleman kaydı");
        await ExpectDeliveryAsync(factory, customerId, licenseId, [otherTarget], "başlıksız elemanın 409'undan sonra");

        foreach (var (member, because) in new[] { (zero, "0 seçim") })
        {
            using var current = Client(factory, await LoginAsync(factory, member));
            await ExpectProblemAsync(PostAsync(current, shared, Guid.NewGuid()), HttpStatusCode.Forbidden,
                PanelAccessFilter.SectionForbiddenTitle, because);
            await ExpectDeliveryAsync(factory, customerId, licenseId, [otherTarget], $"{because} kayıt denemesinden sonra");
        }
        (await ActiveTokensAsync(factory)).Should().BeEquivalentTo([other.Token], "reddedilen kayıt bağ kurmaz");

        // Güncel sahip aynı cihazda kaydolur; hesap değişiminde gerçek kaldırma bağı bırakır.
        var ownerBinding = Guid.NewGuid();
        await ExpectNoContentAsync(PostAsync(owner, shared, ownerBinding), "güncel sahip kaydı");
        await ExpectDeliveryAsync(factory, customerId, licenseId,
            [otherTarget, new Target(shared.Token, null, PanelSection.All)], "güncel sahip bağı");
        using (var zeroClient = Client(factory, await LoginAsync(factory, zero)))
            await ExpectNoContentAsync(DeleteAsync(zeroClient, shared.Token, shared.DeviceId, ownerBinding),
                "hesap değişiminde gerçek kaldırma");
        await ExpectDeliveryAsync(factory, customerId, licenseId, [otherTarget], "kaldırmadan sonra");

        // Sonraki izinli kayıt: yalnız yeni kullanıcının izinli olayları.
        using var paymentsClient = Client(factory, await LoginAsync(factory, payments));
        await ExpectNoContentAsync(PostAsync(paymentsClient, shared, Guid.NewGuid()), "izinli eleman");
        await ExpectDeliveryAsync(factory, customerId, licenseId,
            [otherTarget, new Target(shared.Token, payments.Id, PanelSection.Payments)], "yeni geçerli kayıt");
    }

    /// <summary>
    /// Açılmamış hesabın X istisnası başka hesaba etkin bağlanmış adresi kapsamaz. A'nın sahibi ortak Android
    /// cihazında güncel panelle bağ kurar; çıkıştaki DELETE sunucuya hiç ulaşmaz. B'nin sahibi aynı cihazda bağla
    /// kaydolur: A'nın satırı pasifleşir ve A'nın kutucukları hiç açılmasa da A'nın hiçbir olayı (sipariş tutarı,
    /// ödeme, havale, destek talebindeki müşteri adı) bu adrese hazırlanmaz. A'nın göçten kalma pasif satırı da adresi
    /// B'ye bağlanınca kesilir. B aynı cihazda eski panelle (bağsız) kaydolursa adreste etkin bağ kalmaz; X'teki gibi
    /// A'nın olayları yine gider.
    /// </summary>
    [Fact]
    public async Task AcilmamisHesap_BaskaHesabaBaglananAdreseGitmez()
    {
        await using var factory = new DeliveryFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (ownerA, customerA, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseA = await AddLicenseAsync(factory, customerA);
        var (ownerB, customerB, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseB = await AddLicenseAsync(factory, customerB);

        var otherA = NewInstall();
        var shared = NewInstall();
        var legacy = NewInstall();
        await ExpectNoContentAsync(PostAsync(ownerA, otherA, Guid.NewGuid()), "A'nın diğer cihazı");
        await ExpectNoContentAsync(PostAsync(ownerA, shared, Guid.NewGuid()), "A ortak cihazda, güncel panel");
        await AddPassiveAsync(factory, customerA, legacy);
        var otherTarget = new Target(otherA.Token, null, PanelSection.All);
        var sharedTarget = new Target(shared.Token, null, PanelSection.All);
        var legacyTarget = new Target(legacy.Token, null, PanelSection.All);
        await ExpectDeliveryAsync(factory, customerA, licenseA, [otherTarget, sharedTarget, legacyTarget],
            "B'den önce: A'nın bağı ve göçten kalma pasif satırı");

        // A'nın çıkış DELETE'i ulaşmadı; B'nin sahibi iki cihazda da güncel panelle bağ kurar.
        await ExpectNoContentAsync(PostAsync(ownerB, shared, Guid.NewGuid()), "B ortak cihazda, güncel panel");
        await ExpectNoContentAsync(PostAsync(ownerB, legacy, Guid.NewGuid()), "B eski cihazda, güncel panel");
        (await OpenedLicensesAsync(factory, customerA)).Should().Be(0, "A'nın kutucukları hiç açılmadı");
        await ExpectDeliveryAsync(factory, customerA, licenseA, [otherTarget], "adresler B'ye etkin bağlı");
        await ExpectDeliveryAsync(factory, customerB, licenseB, [sharedTarget, legacyTarget], "B kendi bağıyla alır");

        // X eşdeğeri: B ortak cihazda eski panelle kaydolur; adreste etkin bağ kalmaz, iki hesap da X'teki gibi alır.
        await ExpectNoContentAsync(PostAsync(ownerB, shared, binding: null), "B ortak cihazda, eski panel");
        await ExpectDeliveryAsync(factory, customerA, licenseA, [otherTarget, sharedTarget], "ortak adreste etkin bağ yok");
        await ExpectDeliveryAsync(factory, customerB, licenseB, [sharedTarget, legacyTarget],
            "B açılmamış: pasif satırı X gibi, eski cihazı bağıyla");
    }

    /// <summary>
    /// FCM bir adres için "kayıtsız" dönerken aynı kurulum o arada yeni bağla (ya da yeni adresle) kaydolduysa
    /// temizlik yeni kaydı silmez. Bağ değişmeden gelen kayıtsız yanıt satırı siler; diğer cihaz kalır.
    /// </summary>
    [Fact]
    public async Task BasarisizAdresTemizligi_YeniBagiSilmez()
    {
        await using var factory = new DeliveryFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseId = await AddLicenseAsync(factory, customerId);
        var shared = NewInstall();
        var other = NewInstall();
        await ExpectNoContentAsync(PostAsync(owner, other, Guid.NewGuid()), "diğer cihaz");
        await ExpectNoContentAsync(PostAsync(owner, shared, Guid.NewGuid()), "ilk bağ");

        // Gönderim sürerken kurulum yeni bağla kaydolur; FCM eski iletiye "kayıtsız" döner.
        var rebound = Guid.NewGuid();
        factory.Transport.Respond = async messages =>
        {
            await ExpectNoContentAsync(PostAsync(owner, shared, rebound), "gönderim sırasında yeniden kayıt");
            return messages.Select(m => m.Token == shared.Token
                ? new PushSendResult(false, MessagingErrorCode.Unregistered, null)
                : new PushSendResult(true, null, null)).ToList();
        };
        await SendAsync(factory, customerId, Events(licenseId)[0]);
        (await BindingAsync(factory, shared)).Should().Be(rebound, "yeni bağ silinmez");

        // Aynı kurulum yeni adresle kaydolur; eski adresin kayıtsız yanıtı yeni adresi silmez.
        var moved = shared with { Token = $"fcm-{Guid.NewGuid():N}" };
        var movedBinding = Guid.NewGuid();
        factory.Transport.Respond = async messages =>
        {
            await ExpectNoContentAsync(PostAsync(owner, moved, movedBinding), "gönderim sırasında yeni adres");
            return messages.Select(m => m.Token == shared.Token
                ? new PushSendResult(false, MessagingErrorCode.Unregistered, null)
                : new PushSendResult(true, null, null)).ToList();
        };
        await SendAsync(factory, customerId, Events(licenseId)[0]);
        (await BindingAsync(factory, moved)).Should().Be(movedBinding, "yeni adresin bağı silinmez");

        // Bağ değişmeden kayıtsız: satır silinir, diğer cihaz kalır.
        factory.Transport.Respond = messages => Task.FromResult<IReadOnlyList<PushSendResult>>(messages
            .Select(m => m.Token == moved.Token
                ? new PushSendResult(false, MessagingErrorCode.Unregistered, null)
                : new PushSendResult(true, null, null)).ToList());
        await SendAsync(factory, customerId, Events(licenseId)[0]);
        (await BindingAsync(factory, moved)).Should().BeNull("bayat adres temizlendi");
        (await ActiveTokensAsync(factory)).Should().BeEquivalentTo([other.Token]);
    }

    /// <summary>Alışveriş uygulamasının alıcı seçimi değişmez: yalnız istenen müşterilerin cihazları, veri aynen.</summary>
    [Fact]
    public async Task Alisveris_AliciSecimiDegismez()
    {
        await using var factory = new DeliveryFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var shoppers = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var tokens = new Dictionary<Guid, string>();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            foreach (var id in shoppers)
            {
                db.Shoppers.Add(new Shopper
                {
                    Id = id, FullName = "Alıcı " + id.ToString("N")[..6],
                    Phone = "+9055" + Random.Shared.Next(10_000_000, 99_999_999),
                    PasswordHash = $"ph-{Guid.NewGuid():N}", Address = "Adres", CreatedAt = now, UpdatedAt = now,
                });
                tokens[id] = $"fcm-{Guid.NewGuid():N}";
                db.ShopperPushDevices.Add(new ShopperPushDevice
                {
                    Id = Guid.NewGuid(), ShopperId = id, DeviceId = $"dev-{Guid.NewGuid():N}", Platform = Android,
                    PushToken = tokens[id], UpdatedAt = now,
                });
            }
            await db.SaveChangesAsync();
        }

        var data = new Dictionary<string, string> { ["type"] = "order", ["licenseId"] = Guid.NewGuid().ToString() };
        var before = factory.Transport.Batches.Count;
        using (var scope = factory.Services.CreateScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<INotificationSender>();
            sender.Should().BeOfType<FcmNotificationSender>();
            await sender.SendToShoppersAsync([shoppers[0], shoppers[1]], "Başlık", "Gövde", data);
        }
        var messages = factory.Transport.Batches.Skip(before).SelectMany(b => b).ToList();
        messages.Select(m => m.Token).Should().BeEquivalentTo([tokens[shoppers[0]], tokens[shoppers[1]]]);
        messages.Should().AllSatisfy(m => m.Data.Should().BeEquivalentTo(data));
    }

    // ---- olaylar ----

    private sealed record Event(string Name, string Title, string Body, Dictionary<string, string> Data,
        PanelSection? Section);

    /// <summary>Panel bildirimini alacak cihaz: sahipte eleman yok, bölümler tam.</summary>
    private sealed record Target(string Token, Guid? OperatorId, PanelSection Sections);

    /// <summary>
    /// Beş yayıncı olayı, kaynaklarındaki başlık ve veriyle: dekont (WPF senkronu ve uygulamadan yükleme), havale
    /// sorusu (<c>BankTransferNotifier</c>), basılan sipariş ve yayın başlangıcı (<c>LicensesSessionsSyncController</c>),
    /// parola sıfırlama talebi (<c>ShopperAuthController</c>).
    /// </summary>
    private static Event[] Events(Guid licenseId) =>
    [
        new("payment", BroadcasterPushTexts.NewReceiptTitle, BroadcasterPushTexts.NewReceiptBody(1),
            new() { ["type"] = "payment", ["licenseId"] = licenseId.ToString(), ["count"] = "1" },
            PanelSection.Payments),
        new("bank-transfer", BroadcasterPushTexts.BankTransferTitle, BroadcasterPushTexts.BankTransferBody(1),
            new() { ["type"] = BroadcasterPushTexts.BankTransferType, ["licenseId"] = licenseId.ToString() },
            PanelSection.Payments),
        new("orders", "Yeni sipariş", "1 yeni sipariş",
            new() { ["type"] = "orders", ["licenseId"] = licenseId.ToString(), ["count"] = "1" },
            PanelSection.Orders),
        new("session-started", "Yayın başladı", "Platform: YouTube",
            new() { ["type"] = "session-started", ["licenseId"] = licenseId.ToString() },
            PanelSection.Orders),
        new("support-request", "Destek talebi", "Bir müşteri parolasını sıfırlamak istiyor",
            new() { ["type"] = "support-request", ["kind"] = "forgot-password" },
            null),
    ];

    /// <summary>
    /// Beş olayı gerçek göndericiyle gönderir; her olayda hazırlanan iletiler hedeflerle birebir eşleşmeli. Hedef
    /// yoksa aktarım hiç çağrılmamalı. Olay verisindeki sahte alıcı anahtarı iletiye geçmemeli.
    /// </summary>
    private static async Task ExpectDeliveryAsync(
        DeliveryFactory factory, Guid customerId, Guid licenseId, IReadOnlyCollection<Target> targets, string because)
    {
        foreach (var evt in Events(licenseId))
        {
            var expected = targets.Where(t => t.OperatorId is null
                || (evt.Section is { } section && (t.Sections & section) != 0)).ToList();
            var forged = new Dictionary<string, string>(evt.Data)
            {
                [PanelPushAudience.RecipientCustomerKey] = Guid.NewGuid().ToString(),
                [PanelPushAudience.RecipientOperatorKey] = Guid.NewGuid().ToString(),
            };
            var calls = factory.Transport.Batches.Count;
            var messages = await SendAsync(factory, customerId, evt with { Data = forged });
            var at = $"{because} · {evt.Name}";

            if (expected.Count == 0)
            {
                factory.Transport.Batches.Count.Should().Be(calls, $"{at}: alıcı yoksa aktarım çağrılmaz");
                continue;
            }
            messages.Select(m => m.Token).Should().BeEquivalentTo(expected.Select(t => t.Token), at);
            foreach (var target in expected)
            {
                var message = messages.Single(m => m.Token == target.Token);
                message.Notification.Title.Should().Be(evt.Title, at);
                message.Notification.Body.Should().Be(evt.Body, at);
                var data = new Dictionary<string, string>(evt.Data)
                {
                    [PanelPushAudience.RecipientCustomerKey] = customerId.ToString(),
                };
                if (target.OperatorId is { } operatorId)
                    data[PanelPushAudience.RecipientOperatorKey] = operatorId.ToString();
                message.Data.Should().BeEquivalentTo(data, $"{at}: alıcı cihaz bağından");
            }
        }
    }

    private static async Task<List<Message>> SendAsync(DeliveryFactory factory, Guid customerId, Event evt)
    {
        var before = factory.Transport.Batches.Count;
        using var scope = factory.Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<INotificationSender>();
        sender.Should().BeOfType<FcmNotificationSender>("üretimdeki gönderici");
        await sender.SendToCustomerAsync(customerId, evt.Title, evt.Body, evt.Data);
        var batches = factory.Transport.Batches.Skip(before).ToList();
        batches.Count.Should().BeLessThanOrEqualTo(1, "olay başına tek toplu gönderim");
        return batches.SelectMany(b => b).ToList();
    }

    // ---- istek ----

    private sealed record Install(string DeviceId, string Token);
    private sealed record Member(Guid Id, string Email, string Password);
    private sealed record Foreign(Guid CustomerId, Guid LicenseId, string Token);

    private static Install NewInstall() => new($"dev-{Guid.NewGuid():N}", $"fcm-{Guid.NewGuid():N}");

    private static async Task<Foreign> ForeignOwnerAsync(DeliveryFactory factory)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseId = await AddLicenseAsync(factory, customerId);
        var install = NewInstall();
        await ExpectNoContentAsync(PostAsync(client, install, Guid.NewGuid()), "başka hesabın sahibi");
        client.Dispose();
        return new Foreign(customerId, licenseId, install.Token);
    }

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

    private static async Task<HttpResponseMessage> DeleteAsync(
        HttpClient client, string token, string deviceId, Guid binding)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete, $"/api/panel/devices/{Uri.EscapeDataString(token)}");
        request.Headers.TryAddWithoutValidation(PanelDevicesController.DeviceIdHeader, deviceId);
        request.Headers.TryAddWithoutValidation(PanelDevicesController.BindingHeader, binding.ToString());
        return await client.SendAsync(request);
    }

    private static async Task ExpectNoContentAsync(Task<HttpResponseMessage> send, string because)
    {
        using var resp = await send;
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent, $"{because}: {raw}");
    }

    private static async Task ExpectProblemAsync(
        Task<HttpResponseMessage> send, HttpStatusCode status, string title, string because)
    {
        using var resp = await send;
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(status, $"{because}: {raw}");
        JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be(title, because);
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
    private static HttpClient Client(ApiFactory factory, string token, bool currentPanel = true)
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

    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = DateTimeOffset.UtcNow.AddDays(-1),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>Göçten kalma pasif satır: bağ alanlarının üçü de boş.</summary>
    private static async Task AddPassiveAsync(ApiFactory factory, Guid customerId, Install install)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.PushDevices.Add(new PushDevice
        {
            Id = Guid.NewGuid(), CustomerId = customerId, DeviceId = install.DeviceId, Platform = Android,
            PushToken = install.Token, CreatedAt = now, LastSeenAt = now,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<int> OpenedLicensesAsync(ApiFactory factory, Guid customerId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Licenses.AsNoTracking()
            .CountAsync(l => l.CustomerId == customerId && l.OperatorSectionsEnabledAt != null);
    }

    /// <summary>Uygulamanın bağlamından bağımsız SQL bağlantısıyla tek komut.</summary>
    private static async Task ExecAsync(DeliveryFactory factory, string command, Guid id)
    {
        await using var conn = new SqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(command, conn);
        cmd.Parameters.AddWithValue("@id", id);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1, command);
    }

    /// <summary>Etkin (bağlı) satırların adresleri.</summary>
    private static async Task<List<string>> ActiveTokensAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.PushDevices.AsNoTracking()
            .Where(d => d.RegisteredAsOwner != null && (d.Platform != Android || d.BindingId != null))
            .Select(d => d.PushToken).ToListAsync();
    }

    private static async Task<Guid?> BindingAsync(ApiFactory factory, Install install)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.PushDevices.AsNoTracking()
            .Where(d => d.DeviceId == install.DeviceId && d.PushToken == install.Token)
            .Select(d => d.BindingId).SingleOrDefaultAsync();
    }

    // ---- fabrika ----

    /// <summary>Hazırlanan iletileri kaydeden dış aktarım; varsayılan yanıt hepsi başarılı.</summary>
    private sealed class RecordingFcmTransport : IFcmBatchTransport
    {
        private readonly List<IReadOnlyList<Message>> _batches = [];
        private readonly Lock _lock = new();

        public Func<IReadOnlyList<Message>, Task<IReadOnlyList<PushSendResult>>>? Respond { get; set; }

        public IReadOnlyList<IReadOnlyList<Message>> Batches
        {
            get { lock (_lock) return _batches.ToList(); }
        }

        public async Task<IReadOnlyList<PushSendResult>> SendEachAsync(
            IReadOnlyList<Message> messages, CancellationToken ct)
        {
            lock (_lock) _batches.Add(messages.ToList());
            if (Respond is { } respond) return await respond(messages);
            return messages.Select(_ => new PushSendResult(true, null, null)).ToList();
        }
    }

    /// <summary>
    /// Gerçek SQL Server, kutucuklu lisansın panel eşiği ve üretimdeki <see cref="FcmNotificationSender"/>; yalnız
    /// dış aktarım kayıtçı.
    /// </summary>
    private sealed class DeliveryFactory(string connection) : RelationalApiFactory(connection)
    {
        public string ConnectionString { get; } = connection;

        public RecordingFcmTransport Transport { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<INotificationSender>();
                services.AddScoped<INotificationSender, FcmNotificationSender>();
                services.RemoveAll<IFcmBatchTransport>();
                services.AddSingleton<IFcmBatchTransport>(Transport);
            });
        }
    }
}
