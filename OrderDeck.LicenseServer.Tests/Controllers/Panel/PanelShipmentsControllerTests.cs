using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// PR-D (2026-05-13): Mobile Panel Shipment read endpoint integration tests.
/// Read-only — kararlar WPF tarafında, Panel sadece listeler.
/// </summary>
public class PanelShipmentsControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public PanelShipmentsControllerTests(ApiFactory factory) => _factory = factory;

    private sealed record ShipmentDto(
        Guid Id, Guid LicenseId, string CustomerId, string Status,
        decimal CumulativeAmount,
        DateTimeOffset CreatedAt, DateTimeOffset? HeldAt, DateTimeOffset? ShippedAt,
        DateTimeOffset UpdatedAt,
        string? CustomerUsername = null, string? CustomerDisplayName = null,
        string? CustomerPlatform = null, string? CustomerHandle = null,
        IReadOnlyList<PersonFileDto>? PersonFiles = null, bool? PersonAddressDiffers = null);

    private sealed record PersonFileDto(Guid ShipmentId, string? Handle, int LabelCount);

    private async Task<(HttpClient client, Guid licenseId)> SeedFixtureAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        Guid licenseId;
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var license = new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "LDK-PANEL-" + Guid.NewGuid().ToString("N"),
                CustomerId = customerId,
                SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = now,
                ExpiresAt = now.AddDays(30)
            };
            db.Licenses.Add(license);

            db.Shipments.AddRange(
                new Shipment { Id = Guid.NewGuid(), LicenseId = license.Id, CustomerId = "ca",
                    Status = ShipmentStatus.Held, CumulativeAmount = 3000m,
                    CreatedAt = now.AddHours(-2), HeldAt = now.AddHours(-1), UpdatedAt = now.AddMinutes(-30) },
                new Shipment { Id = Guid.NewGuid(), LicenseId = license.Id, CustomerId = "cb",
                    Status = ShipmentStatus.RecipientPays, CumulativeAmount = 800m,
                    CreatedAt = now.AddHours(-3), UpdatedAt = now.AddMinutes(-20) },
                new Shipment { Id = Guid.NewGuid(), LicenseId = license.Id, CustomerId = "ca",
                    Status = ShipmentStatus.Shipped, CumulativeAmount = 7500m,
                    CreatedAt = now.AddDays(-1), ShippedAt = now.AddHours(-5), UpdatedAt = now.AddHours(-5) });

            await db.SaveChangesAsync();
            licenseId = license.Id;
        }
        return (client, licenseId);
    }

    [Fact]
    public async Task List_returns_all_shipments_for_caller()
    {
        var (client, _) = await SeedFixtureAsync();
        var resp = await client.GetAsync("/api/panel/shipments");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<List<ShipmentDto>>();
        body.Should().HaveCount(3);
    }

    [Fact]
    public async Task List_filters_by_status_held()
    {
        var (client, _) = await SeedFixtureAsync();
        var resp = await client.GetAsync("/api/panel/shipments?status=held");
        var body = await resp.Content.ReadFromJsonAsync<List<ShipmentDto>>();

        body.Should().HaveCount(1);
        body![0].Status.Should().Be("held");
    }

    [Fact]
    public async Task List_filters_by_status_recipientpays()
    {
        var (client, _) = await SeedFixtureAsync();
        var resp = await client.GetAsync("/api/panel/shipments?status=recipientpays");
        var body = await resp.Content.ReadFromJsonAsync<List<ShipmentDto>>();

        body.Should().HaveCount(1);
        body![0].Status.Should().Be("recipientpays");
    }

    [Fact]
    public async Task List_filters_by_customerId()
    {
        var (client, _) = await SeedFixtureAsync();
        var resp = await client.GetAsync("/api/panel/shipments?customerId=ca");
        var body = await resp.Content.ReadFromJsonAsync<List<ShipmentDto>>();

        body.Should().HaveCount(2);
        body!.Should().OnlyContain(s => s.CustomerId == "ca");
    }

    [Fact]
    public async Task List_invalid_status_returns_400()
    {
        var (client, _) = await SeedFixtureAsync();
        var resp = await client.GetAsync("/api/panel/shipments?status=garbage");
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task List_isolates_tenants_other_users_shipments_hidden()
    {
        // Bizim shipment'larımızı seed et
        var (client, myLicense) = await SeedFixtureAsync();

        // Başka bir customer'ın lisansı ve shipment'ı
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var otherCustomer = new Customer
            {
                Id = Guid.NewGuid(),
                Email = $"other-{Guid.NewGuid():N}@example.com",
                EmailConfirmedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow
            };
            var otherLicense = new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "LDK-OTHER-" + Guid.NewGuid().ToString("N"),
                CustomerId = otherCustomer.Id,
                SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            };
            db.Customers.Add(otherCustomer);
            db.Licenses.Add(otherLicense);
            db.Shipments.Add(new Shipment
            {
                Id = Guid.NewGuid(),
                LicenseId = otherLicense.Id,
                CustomerId = "stranger",
                Status = ShipmentStatus.Held,
                CumulativeAmount = 9999m,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/panel/shipments");
        var body = await resp.Content.ReadFromJsonAsync<List<ShipmentDto>>();
        body!.Should().OnlyContain(s => s.LicenseId == myLicense);
    }

    // ── Müşteri adı (Gelen Ödemeler, #528): panelin "Bekleyen Kargolar" /
    //    "Alıcı Ödemeli" listeleri artık kargo dosyalarından okunuyor ve
    //    müşteriyi Id yerine adıyla göstermeli.

    /// <summary>Her satır kendi müşterisinin projeksiyonundan kullanıcı adı +
    /// görünen ad + platform alır. Form adı yoksa görünen ad takma addır; ikisi
    /// de yoksa null (panel kullanıcı adına düşer). Yalnız ad gider: telefon ve
    /// adres yanıtta yok.</summary>
    [Fact]
    public async Task List_returns_customer_name_fields_from_projection()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var namedId = Guid.NewGuid();
        var plainId = Guid.NewGuid();
        var named = Projection(licenseId, namedId, "@alici", "Alıcı Takma");
        var plain = Projection(licenseId, plainId, "@sade", displayName: null, platform: "tiktok");
        await AddAsync(named, plain,
            HeldShipment(licenseId, namedId.ToString("N")),
            HeldShipment(licenseId, plainId.ToString("N")));

        var raw = await client.GetStringAsync("/api/panel/shipments");
        var rows = JsonSerializer.Deserialize<List<ShipmentDto>>(raw, JsonSerializerOptions.Web)!;

        rows.Should().HaveCount(2);
        var namedRow = rows.Single(r => r.CustomerId == namedId.ToString("N"));
        namedRow.CustomerUsername.Should().Be("@alici");
        namedRow.CustomerDisplayName.Should().Be("Alıcı Takma");
        namedRow.CustomerPlatform.Should().Be("instagram");
        var plainRow = rows.Single(r => r.CustomerId == plainId.ToString("N"));
        plainRow.CustomerUsername.Should().Be("@sade");
        plainRow.CustomerDisplayName.Should().BeNull();
        plainRow.CustomerPlatform.Should().Be("tiktok");

        raw.Should().Contain("\"customerUsername\"", "sözleşme camelCase");
        raw.Should().NotContain(named.Phone!).And.NotContain(plain.Phone!)
            .And.NotContain(named.Address!);
    }

    /// <summary>Tanıtıcı (<c>customerHandle</c>; ortak sözleşme 2026-12-19): YouTube kanal kimliğiyle kayıtlı müşteride
    /// takma ad (<c>@</c> eklenmez, silinmez), o boşsa form adı, o da yoksa <c>YouTube …XXXX</c>. Görünen ad form adına
    /// düştüğü için panel handle'ı ondan türetemez: ayrı alan. Başka platformun müşterisinde ve kanal kimliğiyle kayıtlı
    /// olmayan YouTube müşterisinde kullanıcı adının kendisi. <c>customerUsername</c> saklanan kimlik olarak aynen kalır.</summary>
    [Fact]
    public async Task List_customer_handle_is_display_name_for_youtube_channel_id_username_otherwise()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var handle = $"@kanal{Guid.NewGuid():N}"[..18];
        var formName = $"Form {Guid.NewGuid():N}";
        var namelessChannel = NewChannelId();
        var cases = new (string Username, string Platform, string? DisplayName, string? FullName, string Expected)[]
        {
            (NewChannelId(), "youtube", handle, formName, handle),
            (NewChannelId(), "youtube", "Takma Ad", null, "Takma Ad"),
            (NewChannelId(), "youtube", null, formName, formName),
            (namelessChannel, "youtube", null, null, $"YouTube …{namelessChannel[^4..]}"),
            (NewChannelId(), "instagram", handle, formName, ""),
            ($"@yt{Guid.NewGuid():N}", "youtube", formName, formName, ""),
        };
        var ids = new List<Guid>();
        foreach (var (username, platform, displayName, fullName, _) in cases)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            await AddAsync(Projection(licenseId, id, username, displayName, platform, fullName),
                HeldShipment(licenseId, id.ToString("N")));
        }

        var raw = await client.GetStringAsync("/api/panel/shipments");
        var rows = JsonSerializer.Deserialize<List<ShipmentDto>>(raw, JsonSerializerOptions.Web)!;

        rows.Should().HaveCount(cases.Length);
        for (var i = 0; i < cases.Length; i++)
        {
            var row = rows.Single(r => r.CustomerId == ids[i].ToString("N"));
            var expected = cases[i].Expected.Length == 0 ? cases[i].Username : cases[i].Expected;
            row.CustomerHandle.Should().Be(expected, "vaka {0}", i);
            row.CustomerUsername.Should().Be(cases[i].Username, "kullanıcı adı kimliktir, değişmez (vaka {0})", i);
        }
        rows.Single(r => r.CustomerId == ids[0].ToString("N")).CustomerDisplayName.Should().Be(formName,
            "görünen ad form adına düşer; handle ondan okunamaz");
        raw.Should().Contain("\"customerHandle\"", "sözleşme camelCase");
    }

    /// <summary>Üretilmiş YouTube kanal kimliği: <c>UC</c> + 22 karakter.</summary>
    private static string NewChannelId() => "UC" + $"{Guid.NewGuid():N}"[..22];

    /// <summary>Görünen ad müşteri detayıyla aynı kuraldan gelir: form adı
    /// (FullName) doluysa o, takma ad değil — depo personeli paketi form
    /// adıyla tanır ve panel bu adı müşteri detayında zaten gösteriyor.</summary>
    [Fact]
    public async Task List_display_name_prefers_full_name_like_customer_detail()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var id = Guid.NewGuid();
        await AddAsync(
            Projection(licenseId, id, "@formlu", "Formlu Takma", fullName: "Örnek Form Adı"),
            HeldShipment(licenseId, id.ToString("N")));

        var row = await GetSingleAsync(client, id.ToString("N"));

        row.CustomerDisplayName.Should().Be("Örnek Form Adı");
        row.CustomerUsername.Should().Be("@formlu");
        row.CustomerPlatform.Should().Be("instagram");
    }

    /// <summary>Projeksiyonu sunucuya hiç gelmemiş müşteri ve GUID olmayan eski
    /// yerel Id: hata değil, üç alan da null (panel Id'ye düşer).</summary>
    [Fact]
    public async Task List_customer_fields_null_when_projection_missing_or_id_not_guid()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        await AddAsync(
            HeldShipment(licenseId, Guid.NewGuid().ToString("N")),
            HeldShipment(licenseId, "eski-yerel-id"));

        var rows = await client.GetFromJsonAsync<List<ShipmentDto>>("/api/panel/shipments");

        rows.Should().HaveCount(2);
        rows!.Should().OnlyContain(r => HasNoCustomerFields(r));
    }

    /// <summary>KVKK ile silinmiş müşteri: kullanıcı adı kimlik olarak
    /// projeksiyonda KALIR, ama panele hiçbiri gitmez.</summary>
    [Fact]
    public async Task List_customer_fields_null_when_projection_purged()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var id = Guid.NewGuid();
        var purged = Projection(licenseId, id, "@silinen", "Silinen Takma", fullName: "Silinen Form Adı");
        purged.MarkPurged(DateTimeOffset.UtcNow);
        purged.Username.Should().Be("@silinen", "ön koşul: kimlik silmede kalır");
        await AddAsync(purged, HeldShipment(licenseId, id.ToString("N")));

        var row = await GetSingleAsync(client, id.ToString("N"));

        HasNoCustomerFields(row).Should().BeTrue();
    }

    /// <summary>Aynı Id'li projeksiyon başka bir lisansa aitse (başka yayıncının
    /// ya da aynı yayıncının öbür lisansının) kullanılmaz: kargo dosyasının
    /// müşterisi yalnız kendi lisansında aranır.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task List_ignores_projection_of_another_license(bool sameTenant)
    {
        var (client, tenantId, licenseId) = await SeedLicenseAsync();
        var otherLicenseId = await AddLicenseAsync(sameTenant ? tenantId : await AddOtherTenantAsync());
        var id = Guid.NewGuid();
        await AddAsync(
            Projection(otherLicenseId, id, "@yabanci", "Yabancı Takma"),
            HeldShipment(licenseId, id.ToString("N")));

        var row = await GetSingleAsync(client, id.ToString("N"));

        row.LicenseId.Should().Be(licenseId);
        HasNoCustomerFields(row).Should().BeTrue();
    }

    /// <summary>Birleştirmeden sonra eski bir bilgisayar kargo dosyasını
    /// kopyanın Id'siyle göndermiş olabilir: ad asıl kayıttan gelir (kopyanın
    /// kişisel alanları boş). Satırın CustomerId'si değişmez.</summary>
    [Fact]
    public async Task List_merged_copy_id_resolves_to_canonical_name()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var canonicalId = Guid.NewGuid();
        var copyId = Guid.NewGuid();
        var copy = new WpfCustomerProjection
        {
            Id = copyId,
            LicenseId = licenseId,
            Platform = "instagram",
            Username = "@Asil",
            MergedIntoId = canonicalId,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await AddAsync(
            Projection(licenseId, canonicalId, "@asil", "Asıl Takma"), copy,
            HeldShipment(licenseId, copyId.ToString("N")));

        var row = await GetSingleAsync(client, copyId.ToString("N"));

        row.CustomerId.Should().Be(copyId.ToString("N"));
        row.CustomerUsername.Should().Be("@asil");
        row.CustomerDisplayName.Should().Be("Asıl Takma");
        row.CustomerPlatform.Should().Be("instagram");
    }

    // ── Kişinin öbür dosyaları (birleşik müşteri spec'i 2026-12-21 §6 "Panel kargo dosyası kartları", plan Görev 7):
    //    aynı GroupId'li hesapların etiketi olan açık dosyaları birden fazlaysa her açık satıra personFiles eklenir.

    /// <summary>A'nın 1, B'nin 2 siparişli açık dosyası: iki satırda da iki dosya, sayılar 1 ve 2. İptal edilen sipariş
    /// ve kargo ücreti satırı sayılmaz; tanıtıcı her dosyanın kendi hesabınınki.</summary>
    [Fact]
    public async Task List_iki_hesapli_kisinin_dosyalarina_personFiles_ekler()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var group = Guid.NewGuid().ToString("N");
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var aUser = $"@a{Guid.NewGuid():N}"[..16];
        var bUser = $"@b{Guid.NewGuid():N}"[..16];
        var aFile = HeldShipment(licenseId, a.ToString("N"));
        var bFile = HeldShipment(licenseId, b.ToString("N"));
        bFile.Status = ShipmentStatus.Pending;
        bFile.HeldAt = null;
        await AddAsync(
            Projection(licenseId, a, aUser, "A Takma", groupId: group),
            Projection(licenseId, b, bUser, "B Takma", platform: "tiktok", groupId: group),
            aFile, bFile,
            LabelOrder(licenseId, a, aFile.Id),
            LabelOrder(licenseId, b, bFile.Id), LabelOrder(licenseId, b, bFile.Id),
            LabelOrder(licenseId, b, bFile.Id, cancelled: true),
            LabelOrder(licenseId, b, bFile.Id, shippingFee: true));

        var rows = await ListAsync(client);

        rows.Should().HaveCount(2);
        foreach (var row in rows)
        {
            row.PersonFiles.Should().NotBeNull().And.HaveCount(2, "satır {0}", row.CustomerId);
            row.PersonFiles!.Single(f => f.ShipmentId == aFile.Id).Should().Be(new PersonFileDto(aFile.Id, aUser, 1));
            row.PersonFiles!.Single(f => f.ShipmentId == bFile.Id).Should().Be(new PersonFileDto(bFile.Id, bUser, 2));
        }
    }

    /// <summary>Kişinin tek açık dosyası: alan yok (JSON'a hiç yazılmaz).</summary>
    [Fact]
    public async Task Tek_dosyada_personFiles_yok()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var group = Guid.NewGuid().ToString("N");
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var aFile = HeldShipment(licenseId, a.ToString("N"));
        await AddAsync(
            Projection(licenseId, a, $"@a{Guid.NewGuid():N}"[..16], "A Takma", groupId: group),
            Projection(licenseId, b, $"@b{Guid.NewGuid():N}"[..16], "B Takma", groupId: group),
            aFile, LabelOrder(licenseId, a, aFile.Id), LabelOrder(licenseId, b, shipmentId: null));

        var raw = await client.GetStringAsync("/api/panel/shipments");
        var rows = JsonSerializer.Deserialize<List<ShipmentDto>>(raw, JsonSerializerOptions.Web)!;

        rows.Should().ContainSingle().Which.PersonFiles.Should().BeNull();
        raw.Should().NotContain("personFiles");
    }

    /// <summary>Olayın kendisi: A'nın 0 siparişli açık dosyası + B'nin 2 siparişlisi. Boş dosya listeye girmez; geriye
    /// tek dosya kalır, iki satırda da alan yok.</summary>
    [Fact]
    public async Task Bos_dosya_personFiles_e_girmez()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var group = Guid.NewGuid().ToString("N");
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var aFile = HeldShipment(licenseId, a.ToString("N"));
        var bFile = HeldShipment(licenseId, b.ToString("N"));
        await AddAsync(
            Projection(licenseId, a, $"@a{Guid.NewGuid():N}"[..16], "A Takma", groupId: group),
            Projection(licenseId, b, $"@b{Guid.NewGuid():N}"[..16], "B Takma", groupId: group),
            aFile, bFile,
            LabelOrder(licenseId, a, aFile.Id, cancelled: true),
            LabelOrder(licenseId, b, bFile.Id), LabelOrder(licenseId, b, bFile.Id));

        var rows = await ListAsync(client);

        rows.Should().HaveCount(2).And.OnlyContain(r => r.PersonFiles == null);
    }

    /// <summary>Spec §9.2: döküm yalnız etiketler birden çok hesaptan geldiğinde. Gruplanmamış tek hesabın bekleyen ve
    /// bekletilen iki dosyası, birinin kopyanın Id'siyle açılmış olması ya da gruplu kişide etiketli dosyaların hepsinin
    /// aynı hesapta olması dökümü açmaz.</summary>
    [Fact]
    public async Task Tek_hesabin_iki_dosyasinda_personFiles_yok()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();

        // Gruplanmamış tek hesap: Pending + Held, ikisi de etiketli.
        var solo = Guid.NewGuid();
        var soloPending = HeldShipment(licenseId, solo.ToString("N"));
        soloPending.Status = ShipmentStatus.Pending;
        soloPending.HeldAt = null;
        var soloHeld = HeldShipment(licenseId, solo.ToString("N"));

        // Gruplanmamış hesap, ikinci dosyası kopyasının Id'siyle açılmış.
        var (owner, copy) = (Guid.NewGuid(), Guid.NewGuid());
        var ownerUser = $"@o{Guid.NewGuid():N}"[..16];
        var ownerFile = HeldShipment(licenseId, owner.ToString("N"));
        var copyFile = HeldShipment(licenseId, copy.ToString("N"));
        copyFile.Status = ShipmentStatus.Pending;
        copyFile.HeldAt = null;

        // Gruplu kişi: A'nın iki etiketli dosyası, B'nin etiketi dosyasız.
        var group = Guid.NewGuid().ToString("N");
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var aHeld = HeldShipment(licenseId, a.ToString("N"));
        var aPending = HeldShipment(licenseId, a.ToString("N"));
        aPending.Status = ShipmentStatus.Pending;
        aPending.HeldAt = null;

        await AddAsync(
            Projection(licenseId, solo, $"@s{Guid.NewGuid():N}"[..16], "Solo Takma"),
            soloPending, soloHeld,
            LabelOrder(licenseId, solo, soloPending.Id), LabelOrder(licenseId, solo, soloHeld.Id),
            Projection(licenseId, owner, ownerUser, "Sahip Takma"),
            new WpfCustomerProjection
            {
                Id = copy, LicenseId = licenseId, Platform = "instagram", Username = ownerUser, MergedIntoId = owner,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            ownerFile, copyFile,
            LabelOrder(licenseId, owner, ownerFile.Id), LabelOrder(licenseId, copy, copyFile.Id),
            Projection(licenseId, a, $"@a{Guid.NewGuid():N}"[..16], "A Takma", groupId: group),
            Projection(licenseId, b, $"@b{Guid.NewGuid():N}"[..16], "B Takma", groupId: group),
            aHeld, aPending,
            LabelOrder(licenseId, a, aHeld.Id), LabelOrder(licenseId, a, aPending.Id),
            LabelOrder(licenseId, b, shipmentId: null));

        var raw = await client.GetStringAsync("/api/panel/shipments?take=200");
        var rows = JsonSerializer.Deserialize<List<ShipmentDto>>(raw, JsonSerializerOptions.Web)!;

        rows.Should().HaveCount(6).And.OnlyContain(r => r.PersonFiles == null && r.PersonAddressDiffers == null);
        raw.Should().NotContain("personFiles");
    }

    /// <summary>Gruplu kişide A'nın iki, B'nin bir etiketli dosyası: etiketler iki hesaptan geliyor, döküm üç dosyanın
    /// hepsini taşır.</summary>
    [Fact]
    public async Task Iki_hesapta_ayni_hesabin_iki_dosyasi_da_dokume_girer()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var group = Guid.NewGuid().ToString("N");
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var aUser = $"@a{Guid.NewGuid():N}"[..16];
        var bUser = $"@b{Guid.NewGuid():N}"[..16];
        var aHeld = HeldShipment(licenseId, a.ToString("N"));
        var aPending = HeldShipment(licenseId, a.ToString("N"));
        aPending.Status = ShipmentStatus.Pending;
        aPending.HeldAt = null;
        var bFile = HeldShipment(licenseId, b.ToString("N"));
        await AddAsync(
            Projection(licenseId, a, aUser, "A Takma", groupId: group),
            Projection(licenseId, b, bUser, "B Takma", groupId: group),
            aHeld, aPending, bFile,
            LabelOrder(licenseId, a, aHeld.Id), LabelOrder(licenseId, a, aPending.Id),
            LabelOrder(licenseId, b, bFile.Id));

        var rows = await ListAsync(client);

        rows.Should().HaveCount(3).And.OnlyContain(r => r.PersonFiles != null && r.PersonFiles.Count == 3);
        rows[0].PersonFiles!.Select(f => f.Handle).Should().BeEquivalentTo([aUser, aUser, bUser]);
    }

    /// <summary>A3: gruplu kişinin silinmiş üyesinin dosyası listeye girer, tanıtıcısı "(silinmiş hesap)"; silinmiş
    /// üyenin kullanıcı adı yanıtın hiçbir yerinde yok (kullanıcı adı silmede projeksiyonda ve siparişte kalır).</summary>
    [Fact]
    public async Task Silinmis_uyenin_dosyasi_silinmis_hesap_diye_girer()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var group = Guid.NewGuid().ToString("N");
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var aUser = $"@a{Guid.NewGuid():N}"[..16];
        var bUser = $"@silinen{Guid.NewGuid():N}"[..20];
        var purged = Projection(licenseId, b, bUser, "Silinen Takma", groupId: group, fullName: "Silinen Form Adı");
        purged.MarkPurged(DateTimeOffset.UtcNow);
        purged.Username.Should().Be(bUser, "ön koşul: kimlik silmede kalır");
        var aFile = HeldShipment(licenseId, a.ToString("N"));
        var bFile = HeldShipment(licenseId, b.ToString("N"));
        await AddAsync(
            Projection(licenseId, a, aUser, "A Takma", groupId: group), purged,
            aFile, bFile,
            LabelOrder(licenseId, a, aFile.Id),
            LabelOrder(licenseId, b, bFile.Id, username: bUser), LabelOrder(licenseId, b, bFile.Id, username: bUser));

        var raw = await client.GetStringAsync("/api/panel/shipments");
        var rows = JsonSerializer.Deserialize<List<ShipmentDto>>(raw, JsonSerializerOptions.Web)!;

        var aRow = rows.Single(r => r.Id == aFile.Id);
        aRow.PersonFiles.Should().NotBeNull().And.HaveCount(2);
        aRow.PersonFiles!.Single(f => f.ShipmentId == bFile.Id).Should()
            .Be(new PersonFileDto(bFile.Id, "(silinmiş hesap)", 2));
        aRow.PersonFiles!.Single(f => f.ShipmentId == aFile.Id).Handle.Should().Be(aUser);
        rows.Single(r => r.Id == bFile.Id).PersonFiles.Should().BeEquivalentTo(aRow.PersonFiles);
        raw.Should().NotContain(bUser.TrimStart('@')).And.NotContain("Silinen");
    }

    /// <summary>B'nin dosyası kopyanın kopyasının Id'siyle açılmış (c2 → c1 → B; kişi kapsamı zinciri en çok üç adım
    /// izler). Yalnız A'nın bekletilen dosyası sayfada olsa da B'nin dosyası kişinin dökümüne girer, tanıtıcısı B'nin.</summary>
    [Fact]
    public async Task Kopyanin_kopyasiyla_acilan_dosya_personFiles_e_girer()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();
        var group = Guid.NewGuid().ToString("N");
        var (a, b, c1, c2) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var aUser = $"@a{Guid.NewGuid():N}"[..16];
        var bUser = $"@b{Guid.NewGuid():N}"[..16];
        WpfCustomerProjection Copy(Guid id, Guid target) => new()
        {
            Id = id, LicenseId = licenseId, Platform = "instagram", Username = bUser, MergedIntoId = target,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var aFile = HeldShipment(licenseId, a.ToString("N"));
        var bFile = HeldShipment(licenseId, c2.ToString("N"));
        bFile.Status = ShipmentStatus.Pending;
        bFile.HeldAt = null;
        await AddAsync(
            Projection(licenseId, a, aUser, "A Takma", groupId: group),
            Projection(licenseId, b, bUser, "B Takma", groupId: group),
            Copy(c1, b), Copy(c2, c1),
            aFile, bFile,
            LabelOrder(licenseId, a, aFile.Id),
            LabelOrder(licenseId, c2, bFile.Id), LabelOrder(licenseId, c2, bFile.Id));

        var held = await client.GetFromJsonAsync<List<ShipmentDto>>("/api/panel/shipments?status=held");
        var aRow = held.Should().ContainSingle().Subject;
        aRow.PersonFiles.Should().NotBeNull().And.HaveCount(2);
        aRow.PersonFiles!.Single(f => f.ShipmentId == bFile.Id).Should().Be(new PersonFileDto(bFile.Id, bUser, 2));

        var rows = await ListAsync(client);
        rows.Should().HaveCount(2).And.OnlyContain(r => r.PersonFiles != null && r.PersonFiles.Count == 2);
    }

    // ─── Kırmızı adres satırı (spec 2026-12-21 §9.2, A5; plan Görev 20): personFiles doluyken ve dosyası olan
    //    hesapların adresleri §9.1 kuralıyla farklıyken personAddressDiffers = true; yoksa alan JSON'a hiç yazılmaz.

    private static WpfCustomerProjection WithAddress(WpfCustomerProjection p, string? address, string? district,
        string? city)
    {
        p.Address = address;
        p.District = district;
        p.City = city;
        return p;
    }

    /// <summary>Aynı kişinin iki dosyası: adresler farklıysa true, yazım farkında alan yok; tek dosyada alan yok;
    /// silinmiş üyenin adresi karşılaştırmaya girmez.</summary>
    [Fact]
    public async Task PersonAddressDiffers_yalniz_farkli_adreste_true()
    {
        var (client, _, licenseId) = await SeedLicenseAsync();

        async Task<(Shipment A, Shipment B)> PersonAsync(
            (string? Address, string? District, string? City) aAddress,
            (string? Address, string? District, string? City) bAddress, bool purgeB = false, bool bHasFile = true)
        {
            var group = Guid.NewGuid().ToString("N");
            var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
            var aFile = HeldShipment(licenseId, a.ToString("N"));
            var bFile = HeldShipment(licenseId, b.ToString("N"));
            var bProjection = WithAddress(Projection(licenseId, b, $"@b{Guid.NewGuid():N}"[..16], "B Takma", groupId: group),
                bAddress.Address, bAddress.District, bAddress.City);
            if (purgeB)
            {
                bProjection.MarkPurged(DateTimeOffset.UtcNow);
                WithAddress(bProjection, bAddress.Address, bAddress.District, bAddress.City);
            }
            var entities = new List<object>
            {
                WithAddress(Projection(licenseId, a, $"@a{Guid.NewGuid():N}"[..16], "A Takma", groupId: group),
                    aAddress.Address, aAddress.District, aAddress.City),
                bProjection, aFile, LabelOrder(licenseId, a, aFile.Id),
            };
            if (bHasFile) entities.AddRange([bFile, LabelOrder(licenseId, b, bFile.Id)]);
            else entities.Add(LabelOrder(licenseId, b, shipmentId: null));
            await AddAsync(entities.ToArray());
            return (aFile, bFile);
        }

        var differ = await PersonAsync(("Atatürk Cad.", "Kadıköy", "İstanbul"), ("İnönü Sok.", "Çankaya", "Ankara"));
        var same = await PersonAsync(("ATATÜRK  CAD.", "KADIKÖY", "İSTANBUL"), ("atatürk cad.", "kadıköy", "istanbul"));
        var oneFilled = await PersonAsync(("Atatürk Cad.", "Kadıköy", "İstanbul"), (null, null, null));
        var purged = await PersonAsync(("Atatürk Cad.", "Kadıköy", "İstanbul"), ("İnönü Sok.", "Çankaya", "Ankara"),
            purgeB: true);
        var single = await PersonAsync(("Atatürk Cad.", "Kadıköy", "İstanbul"), ("İnönü Sok.", "Çankaya", "Ankara"),
            bHasFile: false);

        var raw = await client.GetStringAsync("/api/panel/shipments?take=200");
        var rows = JsonSerializer.Deserialize<List<ShipmentDto>>(raw, JsonSerializerOptions.Web)!;
        ShipmentDto Row(Shipment s) => rows.Single(r => r.Id == s.Id);

        Row(differ.A).PersonAddressDiffers.Should().BeTrue();
        Row(differ.B).PersonAddressDiffers.Should().BeTrue();
        Row(same.A).PersonFiles.Should().NotBeNull();
        Row(same.A).PersonAddressDiffers.Should().BeNull("yazım farkı aynı adres");
        Row(oneFilled.A).PersonAddressDiffers.Should().BeNull("adreslerden yalnız biri dolu");
        Row(purged.A).PersonFiles.Should().NotBeNull();
        Row(purged.A).PersonAddressDiffers.Should().BeNull("silinmiş üyenin adresi karşılaştırmaya girmez");
        Row(single.A).PersonFiles.Should().BeNull();
        Row(single.A).PersonAddressDiffers.Should().BeNull("tek dosya: döküm yok, satır yok");
        raw.Should().NotContain("İnönü").And.NotContain("Atatürk", "adresin kendisi yanıta taşınmaz");
    }

    private static async Task<List<ShipmentDto>> ListAsync(HttpClient client)
    {
        var raw = await client.GetStringAsync("/api/panel/shipments");
        return JsonSerializer.Deserialize<List<ShipmentDto>>(raw, JsonSerializerOptions.Web)!;
    }

    /// <summary>Kargo dosyasına bağlı (ya da <paramref name="shipmentId"/> null ise bağsız) bir etiket.</summary>
    private static Order LabelOrder(Guid licenseId, Guid customerId, Guid? shipmentId, bool cancelled = false,
        bool shippingFee = false, string? username = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new Order
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            CustomerId = customerId.ToString("N"),
            Platform = "instagram",
            Username = username ?? $"@u{Guid.NewGuid():N}"[..16],
            DisplayName = "Takma",
            MessageText = "test",
            Price = 100m,
            AddedAt = now,
            PrintedAt = now,
            CancelledAt = cancelled ? now : null,
            IsShippingFee = shippingFee,
            ShipmentId = shipmentId,
            UpdatedAt = now,
        };
    }

    private static bool HasNoCustomerFields(ShipmentDto row) =>
        row.CustomerUsername is null && row.CustomerDisplayName is null && row.CustomerPlatform is null
        && row.CustomerHandle is null;

    private async Task<ShipmentDto> GetSingleAsync(HttpClient client, string customerId)
    {
        var rows = await client.GetFromJsonAsync<List<ShipmentDto>>(
            $"/api/panel/shipments?customerId={customerId}");
        return rows.Should().ContainSingle().Subject;
    }

    /// <summary>Kimliği doğrulanmış yayıncı + kargosuz bir lisansı.</summary>
    private async Task<(HttpClient client, Guid tenantId, Guid licenseId)> SeedLicenseAsync()
    {
        var (client, tenantId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        return (client, tenantId, await AddLicenseAsync(tenantId));
    }

    private async Task<Guid> AddLicenseAsync(Guid tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = $"LDK-PANEL-{Guid.NewGuid():N}",
            CustomerId = tenantId,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = now,
            ExpiresAt = now.AddDays(30)
        };
        await AddAsync(license);
        return license.Id;
    }

    private async Task<Guid> AddOtherTenantAsync()
    {
        var other = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"other-{Guid.NewGuid():N}@example.com",
            EmailConfirmedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow
        };
        await AddAsync(other);
        return other.Id;
    }

    private async Task AddAsync(params object[] entities)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.AddRange(entities);
        await db.SaveChangesAsync();
    }

    private static Shipment HeldShipment(Guid licenseId, string customerId)
    {
        var now = DateTimeOffset.UtcNow;
        return new Shipment
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            CustomerId = customerId,
            Status = ShipmentStatus.Held,
            CumulativeAmount = 500m,
            CreatedAt = now,
            HeldAt = now,
            UpdatedAt = now
        };
    }

    /// <summary>Kişisel alanları dolu bir asıl kayıt — yanıta yalnız adın
    /// gittiğini doğrulamak için telefon ve adres de taşır.</summary>
    private static WpfCustomerProjection Projection(Guid licenseId, Guid id, string username,
        string? displayName, string platform = "instagram", string? fullName = null, string? groupId = null) => new()
    {
        Id = id,
        LicenseId = licenseId,
        Platform = platform,
        Username = username,
        DisplayName = displayName,
        FullName = fullName,
        GroupId = groupId,
        Phone = TestPhone.NewE164(),
        Address = $"Örnek Sokak {Guid.NewGuid():N}",
        UpdatedAt = DateTimeOffset.UtcNow,
    };
}
