using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Licenses;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Shoppers;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

// Kanca (HookedApiFactory) boşken fabrika ApiFactory'nin aynısı; yalnız yeniden yazımın yalıtım testi doldurur.
public class LicensesWpfCustomersSyncControllerTests : IClassFixture<HookedApiFactory>
{
    private readonly HookedApiFactory _factory;

    public LicensesWpfCustomersSyncControllerTests(HookedApiFactory factory) => _factory = factory;

    private async Task<(HttpClient client, Guid customerId, Guid licenseId)> SetupAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        Guid licenseId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var license = new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "LDK-WCS-" + Guid.NewGuid().ToString("N"),
                CustomerId = customerId,
                SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            };
            db.Licenses.Add(license);
            await db.SaveChangesAsync();
            licenseId = license.Id;
        }
        return (client, customerId, licenseId);
    }

    private sealed record SyncResponse(int Synced, int RetroactiveMatches);

    private static object MakeSyncItem(Guid id, string platform = "youtube", string username = "testuser",
        string? fullName = null, string? phone = null, string? address = null)
        => new
        {
            id,
            platform,
            username,
            fullName,
            phone,
            address,
            updatedAt = DateTimeOffset.UtcNow
        };

    [Fact]
    public async Task Happy_path_inserts_new_projection_rows()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        var phone = NewPhone();

        var resp = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new
            {
                customers = new[]
                {
                    MakeSyncItem(id1, "youtube", "user1", "Ali Veli", phone),
                    MakeSyncItem(id2, "instagram", "user2"),
                    MakeSyncItem(id3, "tiktok", "user3"),
                }
            });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponse>();
        body!.Synced.Should().Be(3);
        body.RetroactiveMatches.Should().Be(0);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var count = await db.WpfCustomerProjections.CountAsync(p => p.LicenseId == licenseId);
        count.Should().Be(3);

        var proj1 = await db.WpfCustomerProjections.FirstAsync(p => p.Id == id1);
        proj1.FullName.Should().Be("Ali Veli");
        proj1.Phone.Should().Be(phone);
        proj1.Platform.Should().Be("youtube");
    }

    [Fact]
    public async Task Upsert_updates_existing_rows()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();

        // Initial sync
        await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new
            {
                customers = new[]
                {
                    MakeSyncItem(id1, "youtube", "olduser1", "Old Name"),
                    MakeSyncItem(id2, "instagram", "olduser2"),
                }
            });

        // Update sync — same IDs, different data. Eski istemci (format 1,
        // damgasız) kuralı: mevcut Id'nin kullanıcı adı GÜNCELLENMEZ (WPF bir
        // satırın kullanıcı adını hiç değiştirmiyor; değişseydi kimlik anahtarı
        // başka bir asıl kaydın üstüne kayabilirdi); ad yalnız boşsa doldurulur
        // (eski sürüm gerçek ad yoksa takma adı gönderiyor); dolu telefon/adres
        // son gönderimle yazılır, boş değer silmez.
        var phone = NewPhone();
        var resp = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new
            {
                customers = new[]
                {
                    new { id = id1, platform = "youtube", username = "newuser1", fullName = "New Name",
                          phone, address = "New Address", updatedAt = DateTimeOffset.UtcNow },
                    new { id = id2, platform = "instagram", username = "newuser2", fullName = (string?)null,
                          phone = (string?)null, address = (string?)null, updatedAt = DateTimeOffset.UtcNow },
                }
            });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponse>();
        body!.Synced.Should().Be(2);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var proj1 = await db.WpfCustomerProjections.FirstAsync(p => p.Id == id1);
        proj1.Username.Should().Be("olduser1"); // mevcut Id'de kullanıcı adı değişmez
        proj1.FullName.Should().Be("Old Name"); // damgasız ad yalnız boşu doldurur
        // Telefon boştu: dolu değer yazılır.
        proj1.Phone.Should().Be(phone);

        // No duplicate rows
        var totalCount = await db.WpfCustomerProjections.CountAsync(p => p.LicenseId == licenseId);
        totalCount.Should().Be(2);
    }

    [Fact]
    public async Task Empty_batch_returns_200_with_zero()
    {
        var (client, _, licenseId) = await SetupAsync();

        var resp = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = Array.Empty<object>() });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponse>();
        body!.Synced.Should().Be(0);
        body.RetroactiveMatches.Should().Be(0);
    }

    [Fact]
    public async Task Batch_too_large_returns_400()
    {
        var (client, _, licenseId) = await SetupAsync();

        var huge = Enumerable.Range(0, 501)
            .Select(i => MakeSyncItem(Guid.NewGuid(), "youtube", $"user{i}"))
            .ToArray();

        var resp = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = huge });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// Bozuk öğe partiyi 400'le REDDETMEZ: reddetseydi istemci aynı partiyi
    /// sonsuza kadar yeniden gönderir, arkasındaki müşteriler rehin kalırdı
    /// (2026-08-14 olayı). Öğe yazılmadan sayılır ki istemcinin imleci ilerlesin.
    /// </summary>
    [Fact]
    public async Task Invalid_platform_item_is_counted_but_not_stored()
    {
        var (client, _, licenseId) = await SetupAsync();

        var resp = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new
            {
                customers = new[]
                {
                    new { id = Guid.NewGuid(), platform = "", username = "testuser",
                          fullName = (string?)null, phone = (string?)null, address = (string?)null,
                          updatedAt = DateTimeOffset.UtcNow }
                }
            });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<SyncResponse>())!.Synced.Should().Be(1);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.WpfCustomerProjections.IgnoreQueryFilters().CountAsync(p => p.LicenseId == licenseId))
            .Should().Be(0);
    }

    [Fact]
    public async Task Different_customer_returns_404()
    {
        var (clientA, _, _) = await SetupAsync();
        var (_, _, licenseB) = await SetupAsync();

        var resp = await clientA.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseB}/wpf-customers/sync",
            new { customers = new[] { MakeSyncItem(Guid.NewGuid()) } });

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Retroactive_match_links_existing_ShopperBroadcasterLink()
    {
        var (client, _, licenseId) = await SetupAsync();

        // Pre-seed a Shopper and a ShopperBroadcasterLink with WpfCustomerId = null.
        // Geriye dönük eşleştirme artık telefon kanıtı istiyor (bkz.
        // WpfCustomerLinkMatcher), o yüzden aşağıdaki sync payload'ı aynı
        // numarayı taşıyor.
        var phone = "+90500" + Random.Shared.Next(1_000_000, 9_999_999);
        Guid shopperId;
        Guid linkId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var shopper = new OrderDeck.LicenseServer.Domain.Shopper
            {
                Id = Guid.NewGuid(),
                FullName = "Test Shopper",
                Phone = phone,
                PhoneVerifiedAt = DateTimeOffset.UtcNow,
                PasswordHash = $"hash-{Guid.NewGuid():N}",
                Address = "Some address",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.Shoppers.Add(shopper);
            shopperId = shopper.Id;

            var link = new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(),
                ShopperId = shopperId,
                LicenseId = licenseId,
                Platform = "youtube",
                Username = "matchme",
                WpfCustomerId = null,
                JoinedAt = DateTimeOffset.UtcNow
            };
            db.ShopperBroadcasterLinks.Add(link);
            linkId = link.Id;
            await db.SaveChangesAsync();
        }

        var wpfCustomerId = Guid.NewGuid();
        var resp = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new
            {
                customers = new[]
                {
                    new { id = wpfCustomerId, platform = "youtube", username = "matchme",
                          fullName = (string?)null, phone = (string?)phone, address = (string?)null,
                          updatedAt = DateTimeOffset.UtcNow }
                }
            });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponse>();
        body!.Synced.Should().Be(1);
        body.RetroactiveMatches.Should().Be(1);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var link2 = await verifyDb.ShopperBroadcasterLinks.FirstAsync(l => l.Id == linkId);
        link2.WpfCustomerId.Should().Be(wpfCustomerId);
    }

    [Fact]
    public async Task Already_matched_link_not_touched()
    {
        var (client, _, licenseId) = await SetupAsync();

        var existingWpfId = Guid.NewGuid();
        Guid linkId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var shopper = new OrderDeck.LicenseServer.Domain.Shopper
            {
                Id = Guid.NewGuid(),
                FullName = "Already Matched Shopper",
                Phone = "+90500" + Guid.NewGuid().ToString("N")[..7],
                PasswordHash = "hash",
                Address = "Some address",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.Shoppers.Add(shopper);

            var link = new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(),
                ShopperId = shopper.Id,
                LicenseId = licenseId,
                Platform = "youtube",
                Username = "already-matched",
                WpfCustomerId = existingWpfId,   // already has a value
                JoinedAt = DateTimeOffset.UtcNow
            };
            db.ShopperBroadcasterLinks.Add(link);
            linkId = link.Id;
            await db.SaveChangesAsync();
        }

        var newWpfCustomerId = Guid.NewGuid();
        var resp = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new
            {
                customers = new[]
                {
                    new { id = newWpfCustomerId, platform = "youtube", username = "already-matched",
                          fullName = (string?)null, phone = (string?)null, address = (string?)null,
                          updatedAt = DateTimeOffset.UtcNow }
                }
            });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponse>();
        body!.RetroactiveMatches.Should().Be(0);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var link2 = await verifyDb.ShopperBroadcasterLinks.FirstAsync(l => l.Id == linkId);
        link2.WpfCustomerId.Should().Be(existingWpfId, "pre-existing WpfCustomerId must not be overwritten");
    }

    /// <summary>
    /// KVKK silmesinin kalıcılığı bu teste bağlı. Yayıncının kendi
    /// bilgisayarındaki kopya silme sırasında temizlenmiyor (WPF ingest'i var
    /// olan satırı atlıyor), yani sahadaki uygulama silinen kişinin adını ve
    /// telefonunu hâlâ taşıyor ve her push'ta buraya yolluyor. Kalkan
    /// olmasaydı, kişi yayında bir yorum yazdığı anda LastSeenAt ilerler,
    /// satır yeniden push edilir ve az önce silinen veri geri gelirdi.
    /// </summary>
    [Fact]
    public async Task Silinmis_projeksiyona_kisisel_veri_geri_yazilmaz()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var phone = NewPhone();

        await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { MakeSyncItem(id, "youtube", "silinen", "Örnek Müşteri", phone, "Kadıköy") } });

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var proj = await db.WpfCustomerProjections.FirstAsync(p => p.Id == id);
            proj.FullName = null;
            proj.Phone = null;
            proj.Address = null;
            proj.PurgedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var resp = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { MakeSyncItem(id, "youtube", "silinen", "Örnek Müşteri", phone, "Kadıköy") } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        // Sayılıyor: istemcinin watermark'ı ilerlemezse aynı parti sonsuza
        // kadar yeniden gönderilir ve arkasındaki müşteriler rehin kalır.
        (await resp.Content.ReadFromJsonAsync<SyncResponse>())!.Synced.Should().Be(1);

        using var verify = _factory.Services.CreateScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var after = await verifyDb.WpfCustomerProjections.FirstAsync(p => p.Id == id);
        after.FullName.Should().BeNull();
        after.Phone.Should().BeNull();
        after.Address.Should().BeNull();
    }

    [Fact]
    public async Task Silinmis_projeksiyon_ham_payload_ile_pending_linke_baglanmaz()
    {
        var (client, _, licenseId) = await SetupAsync();
        var projectionId = Guid.NewGuid();
        var linkId = Guid.NewGuid();
        var phone = "+9055" + Random.Shared.Next(10_000_000, 99_999_999);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var shopper = new OrderDeck.LicenseServer.Domain.Shopper
            {
                Id = Guid.NewGuid(),
                FullName = "Doğrulanmış shopper",
                Phone = phone,
                PhoneVerifiedAt = DateTimeOffset.UtcNow,
                PasswordHash = $"hash-{Guid.NewGuid():N}",
                Address = "Adres",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            db.Shoppers.Add(shopper);
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = projectionId,
                LicenseId = licenseId,
                Platform = "youtube",
                Username = "silinmis-link",
                FullName = null,
                Phone = null,
                Address = null,
                PurgedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = linkId,
                ShopperId = shopper.Id,
                LicenseId = licenseId,
                Platform = "youtube",
                Username = "silinmis-link",
                WpfCustomerId = null,
                JoinedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var resp = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new
            {
                customers = new[]
                {
                    MakeSyncItem(
                        projectionId,
                        "youtube",
                        "silinmis-link",
                        "Bayat ad",
                        phone,
                        "Bayat adres"),
                }
            });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<SyncResponse>())!
            .RetroactiveMatches.Should().Be(0);

        using var verify = _factory.Services.CreateScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await verifyDb.ShopperBroadcasterLinks.FindAsync(linkId))!
            .WpfCustomerId.Should().BeNull();
        var projection = await verifyDb.WpfCustomerProjections.FindAsync(projectionId);
        projection!.FullName.Should().BeNull();
        projection.Phone.Should().BeNull();
        projection.Address.Should().BeNull();
    }

    [Fact]
    public async Task No_auth_returns_401()
    {
        var (_, _, licenseId) = await SetupAsync();
        var anon = _factory.CreateClient();

        var resp = await anon.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { MakeSyncItem(Guid.NewGuid()) } });

        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ── format 2: tam alanlar, kimlik araması, yönlendirme ──────────────────

    private sealed record Redirect(Guid Id, Guid CanonicalId);
    private sealed record SyncResponseV2(int Synced, int RetroactiveMatches, List<Redirect> Redirects);

    private static object V2Item(Guid id, string username, string? fullName = null,
        string? city = null, DateTimeOffset? addressAt = null, bool blacklisted = false,
        DateTimeOffset? blacklistAt = null, DateTimeOffset? fullNameAt = null)
        => new
        {
            id, platform = "tiktok", username, fullName, phone = (string?)null, address = (string?)null,
            updatedAt = DateTimeOffset.UtcNow, format = 2,
            fullNameChangedAt = fullNameAt,
            city, addressChangedAt = addressAt,
            isBlacklisted = blacklisted, blacklistChangedAt = blacklistAt,
        };

    [Fact]
    public async Task V2_gonderim_il_ve_kara_listeyi_tasir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;
        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { V2Item(id, "ayse", city: "İzmir", addressAt: t, blacklisted: true, blacklistAt: t) } });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var p = await db.WpfCustomerProjections.SingleAsync(x => x.Id == id);
        p.City.Should().Be("İzmir");
        p.IsBlacklisted.Should().BeTrue();
    }

    [Fact]
    public async Task Ayni_kimlik_farkli_Id_ile_gelirse_yonlendirme_doner_ve_kopya_baglanir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { V2Item(a, "ayse", fullName: "Örnek Müşteri", fullNameAt: t) } });

        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { V2Item(b, "AYSE", fullName: null, city: "İzmir", addressAt: t.AddSeconds(5)) } });
        var body = await resp.Content.ReadFromJsonAsync<SyncResponseV2>();

        body!.Redirects.Should().ContainSingle(r => r.Id == b && r.CanonicalId == a);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var canonical = await db.WpfCustomerProjections.SingleAsync(x => x.Id == a);
        canonical.FullName.Should().Be("Örnek Müşteri"); // kopyanın boş adı damgasız → dokunmaz
        canonical.City.Should().Be("İzmir");          // kopyanın damgalı adres birimi yazıldı
        // Kopya varsayılan sorgulardan gizli (A5b) — burada açıkça istenir.
        var alias = await db.WpfCustomerProjections.IgnoreQueryFilters().SingleAsync(x => x.Id == b);
        alias.MergedIntoId.Should().Be(a);
        alias.City.Should().BeNull();
    }

    [Fact]
    public async Task Kopyanin_daha_once_gonderilmis_siparisi_asil_kayda_tasinir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { V2Item(a, "mehmet") } });
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(new Order { Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = b.ToString("N"), Platform = "tiktok", Username = "mehmet", MessageText = "A1", Price = 10, AddedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { V2Item(b, "mehmet") } });

        using var check = _factory.Services.CreateScope();
        var db2 = check.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db2.Orders.SingleAsync(o => o.LicenseId == licenseId)).CustomerId.Should().Be(a.ToString("N"));
    }

    [Fact]
    public async Task Eski_istemci_yeni_surumun_damgali_adresini_ezemez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { new { id, platform = "tiktok", username = "zeynep", fullName = (string?)null, phone = (string?)null, address = "yeni adres", updatedAt = DateTimeOffset.UtcNow, format = 2, addressChangedAt = DateTimeOffset.UtcNow } } });

        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { MakeSyncItem(id, "tiktok", "zeynep", address: "eski adres") } });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.WpfCustomerProjections.SingleAsync(x => x.Id == id)).Address.Should().Be("yeni adres");
    }

    // ── TCKN: her zaman şifreli, asla kırpılmaz (PR-0 kuralı) ────────────────

    [Fact]
    public async Task Senkronlanan_TCKN_veritabaninda_sifreli_ve_cozulebilir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var tc = TestTckn.NewValid();
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { new { id, platform = "tiktok", username = "tckn-sifreli", updatedAt = DateTimeOffset.UtcNow, format = 2, tckn = tc, tcknChangedAt = DateTimeOffset.UtcNow } } });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var stored = (await db.WpfCustomerProjections.SingleAsync(x => x.Id == id)).TcknProtected!;
        stored.Should().StartWith("CfDJ8").And.NotContain(tc);
        stored.Length.Should().BeGreaterThan(11); // kırpılmadı
        scope.ServiceProvider.GetRequiredService<TcknProtector>().Unprotect(stored).Should().Be(tc);
    }

    [Fact]
    public async Task On_bir_karakteri_asan_TCKN_mevcut_degeri_silmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var tc = TestTckn.NewValid();
        var t = DateTimeOffset.UtcNow;
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { new { id, platform = "tiktok", username = "tckn-koru", updatedAt = t, format = 2, tckn = tc, tcknChangedAt = t } } });
        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { new { id, platform = "tiktok", username = "tckn-koru", updatedAt = t, format = 2, tckn = tc + tc, tcknChangedAt = t.AddMinutes(1) } } });
        resp.StatusCode.Should().Be(HttpStatusCode.OK); // parti reddedilmez

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var row = await db.WpfCustomerProjections.SingleAsync(x => x.Id == id);
        scope.ServiceProvider.GetRequiredService<TcknProtector>().Unprotect(row.TcknProtected).Should().Be(tc);
        // Bozuk değer birimi HİÇ gelmemiş sayılır: damga da ilerlemez. İlerleseydi
        // sunucu ile istemci aynı damgada farklı değerde kalır, hiç eşitlenmezdi.
        row.TcknChangedAt.Should().BeCloseTo(t, TimeSpan.FromMilliseconds(1));
    }

    // ── fatura bloğu: tek damgalı birim, vergi no TCKN gibi şifreli (şirket adına fatura, spec 2026-12-23 §9) ──

    private const string InvoiceTitle = "Örnek Tekstil Ltd. Şti.";

    /// <summary>Biçim 2 öğe: beyanı işaretli tam blok, fatura il/ilçe/adresi dolu (varsayılan ayrı fatura adresli);
    /// <paramref name="taxNumber"/> düz (sunucu şifreler). İsteğe bağlı not birimi aynı öğede başka bir birimin yazıldığını
    /// gösterir. <paramref name="stamped"/> false ise blok damgasız gelir (geçmiş veri).</summary>
    private static object InvoiceItem(Guid id, string username, string? taxNumber, DateTimeOffset at,
        string title = InvoiceTitle, string? notes = null, DateTimeOffset? notesAt = null,
        bool? sameAsShipping = false, bool stamped = true) => new
    {
        id, platform = "instagram", username, updatedAt = at, format = 2,
        invoiceTitle = title, invoiceTaxNumber = taxNumber, invoiceTaxOffice = "Kadıköy",
        invoiceEInvoiceDeclared = true, invoiceAddressSameAsShipping = sameAsShipping,
        invoiceCity = "İzmir", invoiceDistrict = "Bornova", invoiceAddress = "Fatura Mah. 2. Sk. No 3",
        invoiceChangedAt = stamped ? at : (DateTimeOffset?)null, notes, notesChangedAt = notesAt,
    };

    /// <summary>Satırın fatura bloğu: sekiz değer ve damga, sabit sırayla.</summary>
    private static object?[] InvoiceColumnsOf(WpfCustomerProjection p) =>
    [
        p.InvoiceTitle, p.InvoiceTaxNumberProtected, p.InvoiceTaxOffice, p.InvoiceEInvoiceDeclared,
        p.InvoiceAddressSameAsShipping, p.InvoiceCity, p.InvoiceDistrict, p.InvoiceAddress, p.InvoiceChangedAt,
    ];

    [Fact]
    public async Task Senkronlanan_tam_blok_dokuz_kolonuyla_yazilir_vergi_nosu_sifreli()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var vkn = TestVkn.NewValid();
        var t = DateTimeOffset.UtcNow;

        await PostAsync(client, licenseId, InvoiceItem(id, "fatura-tam", vkn, t));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var row = await db.WpfCustomerProjections.SingleAsync(x => x.Id == id);
        (row.InvoiceTitle, row.InvoiceTaxOffice).Should().Be((InvoiceTitle, "Kadıköy"));
        row.InvoiceEInvoiceDeclared.Should().BeTrue();
        row.InvoiceAddressSameAsShipping.Should().BeFalse();
        (row.InvoiceCity, row.InvoiceDistrict, row.InvoiceAddress)
            .Should().Be(("İzmir", "Bornova", "Fatura Mah. 2. Sk. No 3"));
        row.InvoiceChangedAt.Should().BeCloseTo(t, TimeSpan.FromMilliseconds(1));
        row.InvoiceTaxNumberProtected.Should().StartWith("CfDJ8").And.NotContain(vkn);
        scope.ServiceProvider.GetRequiredService<TcknProtector>().Unprotect(row.InvoiceTaxNumberProtected)
            .Should().Be(vkn);
    }

    /// <summary>
    /// <see cref="LicensesWpfCustomersSyncController.SyncItem.ToFields"/> dokuz fatura alanını aynı adla taşır; vergi nosunun
    /// yerine çağıranın şifrelediği değer girer, düz vergi no hiçbir alana girmez (TCKN gibi). Yansıma: unutulan ya da
    /// başka alana bağlanan bir eşleme burada düşer.
    /// </summary>
    [Fact]
    public void ToFields_dokuz_fatura_alanini_tasir_duz_vergi_no_girmez()
    {
        var at = DateTimeOffset.UtcNow;
        var vkn = TestVkn.NewValid();
        var item = new LicensesWpfCustomersSyncController.SyncItem(
            Guid.NewGuid(), "instagram", "ornek_hesap", null, null, null, at, Format: 2,
            InvoiceTitle: InvoiceTitle, InvoiceTaxNumber: vkn, InvoiceTaxOffice: "Kadıköy",
            InvoiceEInvoiceDeclared: true, InvoiceAddressSameAsShipping: false,
            InvoiceCity: "İzmir", InvoiceDistrict: "Bornova", InvoiceAddress: "Fatura Mah. 2. Sk. No 3",
            InvoiceChangedAt: at);
        var cipher = $"CfDJ8{Guid.NewGuid():N}";

        var fields = item.ToFields(tcknProtected: null, invoiceTaxNumberProtected: cipher);

        var invoice = typeof(CustomerSyncFields).GetProperties()
            .Where(p => p.Name.StartsWith("Invoice", StringComparison.Ordinal)).ToList();
        invoice.Should().HaveCount(9, "blok sekiz parça ve damga");
        foreach (var property in invoice)
        {
            var expected = property.Name == nameof(CustomerSyncFields.InvoiceTaxNumberProtected)
                ? cipher
                : typeof(LicensesWpfCustomersSyncController.SyncItem).GetProperty(property.Name)!.GetValue(item);
            property.GetValue(fields).Should().NotBeNull($"{property.Name} taşınır").And.Be(expected, property.Name);
        }
        typeof(CustomerSyncFields).GetProperties().Select(p => p.GetValue(fields)).OfType<string>()
            .Should().NotContain(v => v.Contains(vkn), "düz vergi no alanlara asla girmez");
    }

    /// <summary>
    /// Bozuk vergi no (yalnız rakam ve 10/11 hane değil, <c>VknValidator.IsWellFormed</c>) bloğu HİÇ gelmemiş sayar: değer
    /// de damga da düşer (TCKN'nin 11 karakter kuralı). Damga taşınıp değer tutulsaydı sunucu ile istemci aynı damgada
    /// farklı blokta kalırdı. Parti reddedilmez, aynı öğenin öbür birimleri yazılır, geçerli blok silinmez.
    /// </summary>
    [Theory]
    [InlineData("12345")]
    [InlineData("on-iki-hane")]
    [InlineData("12a4567890")]
    public async Task Bozuk_vergi_no_blogun_degerini_ve_damgasini_dusurur_mevcut_blok_kalir(string label)
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var vkn = TestVkn.NewValid();
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        await PostAsync(client, licenseId, InvoiceItem(id, "fatura-bozuk", vkn, t));
        var before = InvoiceColumnsOf((await RowsAsync(licenseId)).Single());

        var later = t.AddMinutes(1);
        await PostAsync(client, licenseId,
            InvoiceItem(id, "fatura-bozuk", MalformedTaxNumberOf(label), later, title: "Başka Unvan",
                notes: "kapıda teslim", notesAt: later));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var row = await db.WpfCustomerProjections.AsNoTracking().SingleAsync(x => x.Id == id);
        InvoiceColumnsOf(row).Should().Equal(before, "bozuk blok hiç gelmemiş sayılır: damga da ilerlemez");
        scope.ServiceProvider.GetRequiredService<TcknProtector>().Unprotect(row.InvoiceTaxNumberProtected)
            .Should().Be(vkn);
        row.Notes.Should().Be("kapıda teslim", "öğenin öbür birimleri yazılır");
    }

    /// <summary>Teori satırının bozuk vergi nosu. Satır üretilen değeri değil etiketini taşır: xUnit satırın değerini testin
    /// görünen adına koyar. Sabit satırlar olduğu gibi geçer; bilinmeyen etiket atar.</summary>
    private static string MalformedTaxNumberOf(string label) => label switch
    {
        "on-iki-hane" => TestPhone.Digits(12),
        "12345" or "12a4567890" => label,
        _ => throw new ArgumentOutOfRangeException(nameof(label), label, "bilinmeyen satır etiketi"),
    };

    /// <summary>
    /// Bu özellikten önceki biçim 2 istemcisi fatura alanlarını hiç yazmaz (değer ve damga yok): sunucudaki blok — başka
    /// bir bilgisayarın formdan yazdığı — dokuz kolonuyla aynen kalır; öbür birimler daha yeni damgalarıyla yazılır
    /// (spec §9: eski masaüstü bloğu göndermez ve hiçbir şeyi ezmez).
    /// </summary>
    [Fact]
    public async Task Eski_istemci_fatura_alanlarini_gondermezse_blok_degismez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        await PostAsync(client, licenseId, InvoiceItem(id, "eski-istemci", TestVkn.NewValid(), t));
        var before = InvoiceColumnsOf((await RowsAsync(licenseId)).Single());

        var later = t.AddMinutes(1);
        await PostAsync(client, licenseId, new
        {
            id, platform = "instagram", username = "eski-istemci", fullName = "Örnek Müşteri",
            updatedAt = later, format = 2, fullNameChangedAt = later, notes = "kapıda teslim", notesChangedAt = later,
        });

        var row = (await RowsAsync(licenseId)).Single();
        InvoiceColumnsOf(row).Should().Equal(before);
        (row.FullName, row.Notes).Should().Be(("Örnek Müşteri", "kapıda teslim"), "öbür birimler yazıldı");
    }

    /// <summary>
    /// Biçim 1 (eski sürüm, <c>ApplyLegacy</c>) fatura bloğunu bilmez: gövdede fatura alanları daha yeni damgayla gelse de
    /// ne var olan bloğu değiştirir ne yeni satıra blok yazar.
    /// </summary>
    [Fact]
    public async Task Bicim_1_gonderimi_bloga_dokunmaz()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        await PostAsync(client, licenseId, InvoiceItem(id, "bicim-bir", TestVkn.NewValid(), t));
        var before = InvoiceColumnsOf((await RowsAsync(licenseId)).Single());
        var later = t.AddMinutes(1);
        object Legacy(Guid itemId, string username) => new
        {
            id = itemId, platform = "instagram", username, fullName = "Örnek Müşteri", phone = (string?)null,
            address = (string?)null, updatedAt = later, format = 1,
            invoiceTitle = "Başka Unvan", invoiceTaxNumber = TestVkn.NewValid(), invoiceTaxOffice = "Başka Daire",
            invoiceAddressSameAsShipping = true, invoiceChangedAt = later,
        };
        var fresh = Guid.NewGuid();

        await PostAsync(client, licenseId, Legacy(id, "bicim-bir"), Legacy(fresh, "bicim-bir-yeni"));

        var rows = await RowsAsync(licenseId);
        var existing = rows.Single(p => p.Id == id);
        InvoiceColumnsOf(existing).Should().Equal(before);
        existing.FullName.Should().Be("Örnek Müşteri", "biçim 1 öğe uygulandı (ApplyLegacy adı doldurdu)");
        InvoiceColumnsOf(rows.Single(p => p.Id == fresh)).Should().AllSatisfy(v => v.Should().BeNull());
    }

    /// <summary>
    /// Blok kuralının "kargo adresiyle aynı" parçası itiş ucunda da uygulanır (plan Global Constraints, "her katmanda
    /// aynı"): bayrak false değilse — null bayrağı masaüstü <c>InvoiceBlock.FromColumns</c> "aynı" okur — gelen fatura il,
    /// ilçe ve adresi yazılmaz. Masaüstü yazarları bloğu zaten <c>InvoiceBlock.ColumnsOf</c> ile gönderir; bu, sunucunun
    /// kendi garantisi: projeksiyona blok yalnız bu uçtan girer, birleştirme ve yazım düzeltme onu satırlar arasında olduğu
    /// gibi taşır. Bloğun öbür parçaları, bayrak ve damga aynen yazılır.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task Kargo_adresiyle_ayni_blokta_fatura_il_ilce_adresi_bos_yazilir(bool? sameAsShipping)
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;

        await PostAsync(client, licenseId, InvoiceItem(id, "fatura-ayni", TestVkn.NewValid(), t, sameAsShipping: sameAsShipping));

        var row = (await RowsAsync(licenseId)).Single();
        new[] { row.InvoiceCity, row.InvoiceDistrict, row.InvoiceAddress }
            .Should().AllSatisfy(v => v.Should().BeNull(), "kargo adresiyle aynı blokta fatura adresi boştur");
        row.InvoiceAddressSameAsShipping.Should().Be(sameAsShipping);
        (row.InvoiceTitle, row.InvoiceTaxOffice, row.InvoiceEInvoiceDeclared)
            .Should().Be((InvoiceTitle, "Kadıköy", (bool?)true), "bloğun öbür parçaları yazılır");
        row.InvoiceTaxNumberProtected.Should().NotBeNull();
        row.InvoiceChangedAt.Should().BeCloseTo(t, TimeSpan.FromMilliseconds(1));
    }

    /// <summary>
    /// Review Focus 4 — "Şirket faturasını kaldır" itişte: vergi nosu boş (null ya da yalnız boşluk) ve damgalı blok bozuk
    /// değil, kaldırmadır (<c>VknValidator.IsWellFormed</c> boşu iyi biçimli sayar; "bozuk" dalına girseydi kaldırma
    /// sunucuya hiç yazılmazdı). Sekiz kolon boşalır — öbür yedi parça gelse de yazılmaz — ve damga taşınır. Ardından aynı
    /// tam bloğun eski damgalı yankısı da damgasız hâli de bloğu geri getirmez.
    /// </summary>
    [Theory]
    [InlineData("null")]
    [InlineData("bosluk")]
    public async Task Vergi_nosuz_damgali_blok_kaldirmadir_eski_ya_da_damgasiz_blok_geri_getirmez(string label)
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var vkn = TestVkn.NewValid();
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        await PostAsync(client, licenseId, InvoiceItem(id, "fatura-kaldir", vkn, t));
        var removedAt = t.AddMinutes(1);
        var emptyTaxNumber = label switch
        {
            "null" => null,
            "bosluk" => "   ",
            _ => throw new ArgumentOutOfRangeException(nameof(label), label, "bilinmeyen satır etiketi"),
        };
        async Task ShouldBeRemovedAsync(string because)
        {
            var row = (await RowsAsync(licenseId)).Single();
            InvoiceColumnsOf(row).Take(8).Should().AllSatisfy(v => v.Should().BeNull(), because);
            row.InvoiceChangedAt.Should().BeCloseTo(removedAt, TimeSpan.FromMilliseconds(1), because);
        }

        await PostAsync(client, licenseId, InvoiceItem(id, "fatura-kaldir", emptyTaxNumber, removedAt));
        await ShouldBeRemovedAsync("vergi nosuz damgalı blok kaldırmadır, damgasıyla yazılır");

        // Aynı Id partide iki kez gelirse son giriş kazanır: iki gönderim ayrı partide.
        await PostAsync(client, licenseId, InvoiceItem(id, "fatura-kaldir", vkn, t));
        await ShouldBeRemovedAsync("kaldırmadan eski damgalı blok onu geri getirmez");
        await PostAsync(client, licenseId, InvoiceItem(id, "fatura-kaldir", vkn, t, stamped: false));
        await ShouldBeRemovedAsync("damgasız blok kaldırılmış (damgalı boş) bloğu doldurmaz");
    }

    /// <summary>
    /// Kopya yolundan (yeni ya da bilinen kopya) gelen birleştirme asıl kaydın
    /// UpdatedAt'ini İLERLETMEZ: eski istemcilerin <c>since</c> ingest'i kullanıcı
    /// adını harf duyarlı eşler — ilerleyen UpdatedAt asıl kaydı, yalnız harf
    /// farklı kopyayı tutan bilgisayara YENİ bir yerel müşteri olarak indirirdi.
    /// Kendi Id'siyle gönderim eskisi gibi istemcinin UpdatedAt'ini yazar.
    /// </summary>
    [Fact]
    public async Task Kopya_yolundan_gelen_birlestirme_asil_kaydin_UpdatedAtini_ilerletmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow.AddHours(-2);
        await PostAsync(client, licenseId, new
        {
            id = a, platform = "tiktok", username = "selim", fullName = (string?)null, phone = (string?)null,
            address = (string?)null, updatedAt = t, format = 2,
        });
        (await RowsAsync(licenseId)).Single(p => p.Id == a).UpdatedAt
            .Should().Be(t, "kendi Id'siyle gönderim istemcinin değerini yazar");

        // Yeni kopya (harf farkı) asıl kayda damgalı il yazar.
        await PostAsync(client, licenseId, V2Item(b, "SELIM", city: "İzmir", addressAt: DateTimeOffset.UtcNow));
        var canonical = (await RowsAsync(licenseId)).Single(p => p.Id == a);
        canonical.City.Should().Be("İzmir");
        canonical.UpdatedAt.Should().Be(t, "yeni kopya yolu");

        // Bilinen kopya daha yeni damgalı il yazar.
        await PostAsync(client, licenseId, V2Item(b, "SELIM", city: "Ankara", addressAt: DateTimeOffset.UtcNow.AddMinutes(1)));
        canonical = (await RowsAsync(licenseId)).Single(p => p.Id == a);
        canonical.City.Should().Be("Ankara");
        canonical.UpdatedAt.Should().Be(t, "bilinen kopya yolu");
    }

    // ── kopya ve eski sürüm kuralları (A3 kalite incelemesi) ────────────────

    [Fact]
    public async Task Bilinen_kopyanin_daha_yeni_damgali_degeri_asil_kayda_yazilir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;
        await client.PostAsJsonAsync(url, new { customers = new[] { V2Item(a, "ayse", city: "İzmir", addressAt: t) } });
        await client.PostAsJsonAsync(url, new { customers = new[] { V2Item(b, "Ayse") } }); // b kopya olur
        await client.PostAsJsonAsync(url, new { customers = new[] { V2Item(b, "Ayse", city: "Ankara", addressAt: t.AddMinutes(1)) } });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var canonical = await db.WpfCustomerProjections.SingleAsync(x => x.Id == a);
        canonical.City.Should().Be("Ankara"); // eski FillEmpty bunu yutup yalnız damgayı ilerletirdi
        canonical.AddressChangedAt.Should().BeCloseTo(t.AddMinutes(1), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Eski_surum_takma_ad_ve_bos_alanla_gercek_veriyi_ezmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var id = Guid.NewGuid();
        var tel = "+9055" + Random.Shared.Next(10_000_000, 99_999_999);
        await client.PostAsJsonAsync(url, new { customers = new[] { MakeSyncItem(id, "tiktok", "ayse_tt", "Örnek Müşteri", tel, "adres") } });
        // Eski sürüm gerçek ad yoksa takma adı gönderir; telefon/adres boş.
        await client.PostAsJsonAsync(url, new { customers = new[] { MakeSyncItem(id, "tiktok", "ayse_tt", "ayse_tt") } });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var p = await db.WpfCustomerProjections.SingleAsync(x => x.Id == id);
        p.FullName.Should().Be("Örnek Müşteri");
        p.Phone.Should().Be(tel);
        p.Address.Should().Be("adres");
    }

    [Fact]
    public async Task Iki_eski_surum_telefonu_gidip_getirmez_kopya_yalniz_doldurur()
    {
        var (client, _, licenseId) = await SetupAsync();
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        string Tel() => "+9055" + Random.Shared.Next(10_000_000, 99_999_999);
        var telA = Tel();
        await client.PostAsJsonAsync(url, new { customers = new[] { MakeSyncItem(a, "tiktok", "mehmet", null, telA) } });
        // B bilgisayarı aynı kişiyi kendi Id'siyle gönderir → b kopya olur; telefonu
        // asıl kaydı EZMEZ (yalnız boşu doldururdu).
        await client.PostAsJsonAsync(url, new { customers = new[] { MakeSyncItem(b, "tiktok", "Mehmet", null, Tel()) } });
        await client.PostAsJsonAsync(url, new { customers = new[] { MakeSyncItem(b, "tiktok", "Mehmet", null, Tel()) } });

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.WpfCustomerProjections.SingleAsync(x => x.Id == a)).Phone.Should().Be(telA);
        }

        // Asıl kaydın sahibi bilgisayarın yeni dolu telefonu eskisi gibi yazılır.
        var telA2 = Tel();
        await client.PostAsJsonAsync(url, new { customers = new[] { MakeSyncItem(a, "tiktok", "mehmet", null, telA2) } });
        using var check = _factory.Services.CreateScope();
        var db2 = check.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db2.WpfCustomerProjections.SingleAsync(x => x.Id == a)).Phone.Should().Be(telA2);
    }

    /// <summary>
    /// Savunma: bilinen bir kopyanın asıl kaydı bulunamıyorsa (silinmiş satır;
    /// ya da zincir CustomerIdResolver'ın adım sınırından uzun — olmamalı,
    /// CLI'nin son koşulu zinciri sayar) veri kopya satırına ASLA yazılmaz,
    /// yönlendirme de dönmez; öğe yine sayılır ki istemcinin imleci ilerlesin.
    /// Sınır içindeki zincir asıl kayda iner (bkz.
    /// Zincirli_kopyanin_gonderimi_asil_kayda_iner).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Asil_kaydi_bulunamayan_kopyaya_veri_yazilmaz(bool overlongChain)
    {
        var (client, _, licenseId) = await SetupAsync();
        var alias = Guid.NewGuid();
        var root = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            WpfCustomerProjection Row(Guid id, Guid? into) => new()
            {
                Id = id, LicenseId = licenseId, Platform = "tiktok", Username = "kayip-asil",
                MergedIntoId = into, UpdatedAt = DateTimeOffset.UtcNow,
            };
            if (overlongChain)
            {
                // root ← m1 ← m2 ← m3 ← alias: çözümleyici en çok 3 adım izler.
                var (m1, m2, m3) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                db.WpfCustomerProjections.AddRange(
                    Row(root, null), Row(m1, root), Row(m2, m1), Row(m3, m2), Row(alias, m3));
            }
            else
                db.WpfCustomerProjections.Add(Row(alias, Guid.NewGuid())); // hedef yok
            await db.SaveChangesAsync();
        }

        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { V2Item(alias, "kayip-asil", fullName: "Gerçek Ad", fullNameAt: DateTimeOffset.UtcNow,
                city: "İzmir", addressAt: DateTimeOffset.UtcNow) } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponseV2>();
        body!.Synced.Should().Be(1);
        body.Redirects.Should().BeEmpty();

        using var check = _factory.Services.CreateScope();
        var vdb = check.ServiceProvider.GetRequiredService<LicenseDbContext>();
        // Kopyalar varsayılan sorgulardan gizli (A5b): zincirin TÜM halkaları görünsün.
        var rows = await vdb.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.LicenseId == licenseId).ToListAsync();
        rows.Should().OnlyContain(p => p.FullName == null && p.City == null,
            "kopya satırına da, zincirin herhangi bir halkasına da veri yazılmadı");
        rows.Single(p => p.Id == alias).MergedIntoId.Should().NotBeNull("kopya kopya olarak kalır");
    }

    /// <summary>
    /// Bir yarışın bıraktığı zincir (kopya → kopya → asıl kayıt) sessizce
    /// düşmez: bilinen kopyanın asıl kaydı ÇOK ADIMDA çözülür (CustomerIdResolver,
    /// sınırlı), veri asıl kayda iner ve yönlendirme doğrudan asıl kaydı söyler.
    /// Koruma aynen: geçici kökenli kopyanın gönderimi hiçbir şey yazmaz.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Zincirli_kopyanin_gonderimi_asil_kayda_iner(bool provisionalOrigin)
    {
        var (client, _, licenseId) = await SetupAsync();
        var (root, middle, alias) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            WpfCustomerProjection Row(Guid id, Guid? into) => new()
            {
                Id = id, LicenseId = licenseId, Platform = "tiktok", Username = "zincirli",
                MergedIntoId = into, UpdatedAt = DateTimeOffset.UtcNow,
            };
            var last = Row(alias, middle);
            last.CreatedByShopper = provisionalOrigin;
            db.WpfCustomerProjections.AddRange(Row(root, null), Row(middle, root), last);
            await db.SaveChangesAsync();
        }

        var body = await PostAsync(client, licenseId,
            V2Item(alias, "Zincirli", city: "Bursa", addressAt: DateTimeOffset.UtcNow));

        body.Synced.Should().Be(1);
        body.Redirects.Should().ContainSingle().Which.Should().Be(new Redirect(alias, root));
        var rows = await RowsAsync(licenseId);
        rows.Single(p => p.Id == root).City.Should().Be(provisionalOrigin ? null : "Bursa");
        rows.Where(p => p.Id != root).Should().OnlyContain(p => p.City == null, "kopya satırlarına yazılmaz");
    }

    /// <summary>
    /// Kopya satırının UpdatedAt'i sunucu saatiyle İLERLETİLMEZ: yeni kopya
    /// istemcinin değerini taşır. PR-1 tarafında kopyanın UpdatedAt'ini okuyan
    /// yok; elle PR-1 öncesi bir imaja dönülürse eski <c>since</c> (kopya
    /// filtresi yok) yeni zamanlı kopyaları bütün bilgisayarlara ikinci müşteri
    /// olarak yeniden dağıtırdı (bkz. deploy/README "PR-1 geri dönüş tabanı").
    /// </summary>
    [Fact]
    public async Task Yeni_kopya_satiri_istemcinin_UpdatedAtini_tasir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await PostAsync(client, licenseId, V2Item(a, "yasemin"));
        var clientTime = DateTimeOffset.UtcNow.AddDays(-3);

        await PostAsync(client, licenseId, new { id = b, platform = "tiktok", username = "YASEMIN", updatedAt = clientTime, format = 2 });

        var alias = (await RowsAsync(licenseId)).Single(p => p.Id == b);
        alias.MergedIntoId.Should().Be(a);
        alias.UpdatedAt.Should().BeCloseTo(clientTime, TimeSpan.FromMilliseconds(1));
    }

    /// <summary>Devralmada kopyaya dönen satırların (geçici S ve ona yönlenmiş
    /// eski kopya) UpdatedAt'i korunur.</summary>
    [Fact]
    public async Task Devralmada_kopyaya_donen_satirlarin_UpdatedAti_korunur()
    {
        var (client, _, licenseId) = await SetupAsync();
        var provisionalTime = DateTimeOffset.UtcNow.AddDays(-5);
        var s = await SeedProvisionalAsync(licenseId, "korunan", updatedAt: provisionalTime);
        var olderAlias = Guid.NewGuid();
        var aliasTime = DateTimeOffset.UtcNow.AddDays(-4);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = olderAlias, LicenseId = licenseId, Platform = "tiktok", Username = "Korunan",
                MergedIntoId = s.ProjectionId, CreatedByShopper = true, UpdatedAt = aliasTime,
            });
            await db.SaveChangesAsync();
        }
        var w = Guid.NewGuid();

        await PostAsync(client, licenseId, BroadcasterItem(2, w, "korunan", "Yayıncının Kaydı", NewPhone()));

        var rows = await RowsAsync(licenseId);
        var provisional = rows.Single(p => p.Id == s.ProjectionId);
        provisional.MergedIntoId.Should().Be(w);
        provisional.UpdatedAt.Should().BeCloseTo(provisionalTime, TimeSpan.FromMilliseconds(1));
        var flattened = rows.Single(p => p.Id == olderAlias);
        flattened.MergedIntoId.Should().Be(w);
        flattened.UpdatedAt.Should().BeCloseTo(aliasTime, TimeSpan.FromMilliseconds(1));
    }

    // ── istemci kuyruğunu kalıcı kilitleyen yollar (A5 kalite incelemesi) ────
    // Her biri eskiden HER denemede aynı hatayı veriyordu: istemcinin imleci
    // ilerlemez, aynı parti sonsuza kadar yeniden gönderilir.

    private static string NewPhone() => "+9055" + Random.Shared.Next(10_000_000, 99_999_999);

    private async Task<List<WpfCustomerProjection>> RowsAsync(Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        // Kopyalar varsayılan sorgulardan gizli (A5b) — burada hepsi görünsün.
        return await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.LicenseId == licenseId).ToListAsync();
    }

    private async Task PurgeAsync(Guid projectionId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.WpfCustomerProjections.SingleAsync(p => p.Id == projectionId)).MarkPurged(DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Ayni_Id_partide_iki_kez_gelirse_son_giris_kazanir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();

        // Eskiden ikinci giriş aynı yeni satırı ikinci kez izlemeye ekliyordu →
        // izleme istisnası → 500.
        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[]
            {
                MakeSyncItem(id, "tiktok", "ciftgelen", "İlk Ad"),
                MakeSyncItem(id, "tiktok", "ciftgelen", "Son Ad"),
            } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<SyncResponseV2>())!.Synced.Should().Be(1, "tekilleştirilmiş öğe sayısı");
        (await RowsAsync(licenseId)).Should().ContainSingle()
            .Which.FullName.Should().Be("Son Ad", "payload sırası istemcinin niyet sırası — son giriş kazanır");
    }

    [Fact]
    public async Task Baska_lisansta_kayitli_Id_yazilmaz_ve_sayilir()
    {
        var (clientA, _, licenseA) = await SetupAsync();
        var (clientB, _, licenseB) = await SetupAsync();
        var id = Guid.NewGuid();
        var telA = NewPhone();
        (await clientA.PostAsJsonAsync($"/api/v1/licenses/{licenseA}/wpf-customers/sync",
            new { customers = new[] { MakeSyncItem(id, "tiktok", "a-musterisi", "A Müşterisi", telA) } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Ör. yeniden verilen bir lisansın bilgisayarı aynı yerel Id'leri yeniden
        // gönderir. Eskiden lisansa göre aranan Id "yeni" sanılıyor, INSERT
        // birincil anahtara çarpıp 500 veriyordu.
        var resp = await clientB.PostAsJsonAsync($"/api/v1/licenses/{licenseB}/wpf-customers/sync",
            new { customers = new[] { MakeSyncItem(id, "tiktok", "b-musterisi", "B Müşterisi") } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponseV2>();
        body!.Synced.Should().Be(1, "yazılmadan sayılır — istemcinin imleci ilerlemeli");
        body.Redirects.Should().BeEmpty();
        (await RowsAsync(licenseB)).Should().BeEmpty();
        var row = (await RowsAsync(licenseA)).Should().ContainSingle().Which;
        row.Id.Should().Be(id);
        row.Username.Should().Be("a-musterisi");
        row.FullName.Should().Be("A Müşterisi");
        row.Phone.Should().Be(telA);
    }

    [Fact]
    public async Task Gecersiz_kullanici_adi_partiyi_reddetmez_gecerli_oge_yazilir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var valid = Guid.NewGuid();
        var invalid = Guid.NewGuid();

        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[]
            {
                MakeSyncItem(invalid, "tiktok", new string('x', 129), "Uzun Adlı"),
                MakeSyncItem(valid, "tiktok", "gecerli", "Geçerli Müşteri"),
            } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<SyncResponseV2>())!.Synced.Should().Be(2,
            "bozuk öğe yazılmadan sayılır, geçerli öğe yazılır");
        (await RowsAsync(licenseId)).Should().ContainSingle()
            .Which.Should().Match<WpfCustomerProjection>(p => p.Id == valid && p.FullName == "Geçerli Müşteri");
    }

    /// <summary>
    /// Null platform/kullanıcı adı da yalnız kendi öğesini düşürür. Eskiden
    /// ASP.NET null olmayan referans tipini zorunlu sayıp TÜM partiyi model
    /// doğrulamasında 400'e düşürüyordu — IsAcceptable hiç çalışmıyor, kuyruk
    /// kilitleniyordu.
    /// </summary>
    [Theory]
    [InlineData("platform")]
    [InlineData("username")]
    public async Task Null_platform_ya_da_kullanici_adi_partiyi_reddetmez_gecerli_oge_yazilir(string nullField)
    {
        var (client, _, licenseId) = await SetupAsync();
        var valid = Guid.NewGuid();
        var broken = Guid.NewGuid();

        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new object[]
            {
                new
                {
                    id = broken,
                    platform = nullField == "platform" ? null : "tiktok",
                    username = nullField == "username" ? null : "nullalanli",
                    fullName = "Bozuk Öğe", updatedAt = DateTimeOffset.UtcNow,
                },
                MakeSyncItem(valid, "tiktok", "gecerli-komsu", "Geçerli Müşteri"),
            } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<SyncResponseV2>())!.Synced.Should().Be(2,
            "null alanlı öğe yazılmadan sayılır, geçerli öğe yazılır");
        (await RowsAsync(licenseId)).Should().ContainSingle()
            .Which.Should().Match<WpfCustomerProjection>(p => p.Id == valid && p.FullName == "Geçerli Müşteri");
    }

    /// <summary>Partide null öğe: eskiden tekilleştirmede NullReferenceException
    /// → 500 ve kilitli kuyruk. Şimdi ayıklanır; geçerli öğe yazılır.</summary>
    [Fact]
    public async Task Partideki_null_oge_partiyi_dusurmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var valid = Guid.NewGuid();

        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new object?[] { null, MakeSyncItem(valid, "tiktok", "null-komsusu", "Geçerli Müşteri") } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<SyncResponseV2>())!.Synced.Should().Be(2,
            "elenen öğe de yazılmadan sayılır");
        (await RowsAsync(licenseId)).Should().ContainSingle()
            .Which.Id.Should().Be(valid);
    }

    // ── silinmiş (KVKK) asıl kayda bağlanan kopya ───────────────────────────

    [Fact]
    public async Task Yeni_kopya_silinmis_asil_kayda_baglanir_asil_kayda_yazilmaz()
    {
        var (client, _, licenseId) = await SetupAsync();
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await client.PostAsJsonAsync(url, new { customers = new[] { MakeSyncItem(a, "tiktok", "silinen-kisi", "Silinen Kişi") } });
        await PurgeAsync(a);

        // Başka bilgisayar aynı kişiyi kendi Id'siyle, damgalı verisiyle gönderir.
        var t = DateTimeOffset.UtcNow;
        var resp = await client.PostAsJsonAsync(url, new { customers = new[]
        {
            new { id = b, platform = "tiktok", username = "Silinen-Kisi", fullName = "Geri Gelen Ad",
                  phone = NewPhone(), address = (string?)null, updatedAt = t, format = 2,
                  fullNameChangedAt = t, phoneChangedAt = t },
        } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<SyncResponseV2>())!.Redirects
            .Should().ContainSingle(r => r.Id == b && r.CanonicalId == a);
        var rows = await RowsAsync(licenseId);
        var canonical = rows.Single(p => p.Id == a);
        canonical.PurgedAt.Should().NotBeNull();
        canonical.FullName.Should().BeNull("silme bir başka bilgisayarın gönderimiyle geri alınmamalı");
        canonical.Phone.Should().BeNull();
        var alias = rows.Single(p => p.Id == b);
        alias.MergedIntoId.Should().Be(a);
        alias.FullName.Should().BeNull();
        alias.Phone.Should().BeNull();
    }

    [Fact]
    public async Task Bilinen_kopya_silinmis_asil_kayda_hicbir_sey_yazmaz()
    {
        var (client, _, licenseId) = await SetupAsync();
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await client.PostAsJsonAsync(url, new { customers = new[] { V2Item(a, "silinecek") } });
        await client.PostAsJsonAsync(url, new { customers = new[] { V2Item(b, "Silinecek") } }); // b kopya olur
        await PurgeAsync(a);

        var t = DateTimeOffset.UtcNow;
        var resp = await client.PostAsJsonAsync(url, new { customers = new[]
        {
            V2Item(b, "Silinecek", fullName: "Bayat Ad", fullNameAt: t, city: "İzmir", addressAt: t),
        } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponseV2>();
        body!.Synced.Should().Be(1);
        body.Redirects.Should().ContainSingle(r => r.Id == b && r.CanonicalId == a);
        (await RowsAsync(licenseId)).Should().OnlyContain(p => p.FullName == null && p.City == null,
            "silinmiş asıl kayda da kopya satırına da hiçbir şey yazılmadı");
    }

    // ── aynı kişinin tek partideki biçimleri ─────────────────────────────────

    [Fact]
    public async Task Ayni_partide_bilinen_kopya_ve_asil_kaydin_kendi_ogesi()
    {
        var (client, _, licenseId) = await SetupAsync();
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;
        await client.PostAsJsonAsync(url, new { customers = new[] { V2Item(a, "hatice") } });
        await client.PostAsJsonAsync(url, new { customers = new[] { V2Item(b, "Hatice") } }); // b kopya olur

        // Aynı partide asıl kaydın kendi öğesi (daha yeni damga) ÖNCE, kopyanınki
        // (daha eski damga) SONRA: sıra değil damga kazanır.
        var resp = await client.PostAsJsonAsync(url, new { customers = new[]
        {
            V2Item(a, "hatice", city: "İzmir", addressAt: t.AddMinutes(2)),
            V2Item(b, "Hatice", city: "Ankara", addressAt: t.AddMinutes(1)),
        } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponseV2>();
        body!.Synced.Should().Be(2);
        body.Redirects.Should().ContainSingle(r => r.Id == b && r.CanonicalId == a);
        var rows = await RowsAsync(licenseId);
        rows.Should().HaveCount(2);
        var canonical = rows.Single(p => p.Id == a);
        canonical.City.Should().Be("İzmir");
        canonical.AddressChangedAt.Should().BeCloseTo(t.AddMinutes(2), TimeSpan.FromMilliseconds(1));
        rows.Single(p => p.Id == b).City.Should().BeNull();
    }

    [Fact]
    public async Task Ayni_partide_ayni_kimligin_iki_yeni_Idsi_ikincisi_birincinin_kopyasi_olur()
    {
        var (client, _, licenseId) = await SetupAsync();
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;
        // y'nin bu bilgisayardan daha önce gönderilmiş bir siparişi var.
        var orderId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(new Order { Id = orderId, LicenseId = licenseId, CustomerId = y.ToString("N"), Platform = "tiktok", Username = "ZEHRA", MessageText = "B7", Price = 10, AddedAt = t, UpdatedAt = t });
            await db.SaveChangesAsync();
        }

        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { V2Item(x, "zehra"), V2Item(y, "ZEHRA", city: "Bursa", addressAt: t) } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponseV2>();
        body!.Synced.Should().Be(2);
        body.Redirects.Should().ContainSingle(r => r.Id == y && r.CanonicalId == x);
        var rows = await RowsAsync(licenseId);
        rows.Single(p => p.Id == x).Should().Match<WpfCustomerProjection>(p => p.MergedIntoId == null && p.City == "Bursa");
        rows.Single(p => p.Id == y).MergedIntoId.Should().Be(x);
        using var check = _factory.Services.CreateScope();
        (await check.ServiceProvider.GetRequiredService<LicenseDbContext>().Orders.SingleAsync(o => o.Id == orderId))
            .CustomerId.Should().Be(x.ToString("N"), "aynı partide açılan asıl kayda taşındı");
    }

    // ── geriye dönük eşleştirme yönlendirme hedefinde de çalışır ────────────

    [Fact]
    public async Task Kopya_gonderimi_asil_kaydin_telefonunu_doldurursa_bekleyen_baglanti_ayni_istekte_kurulur()
    {
        var (client, _, licenseId) = await SetupAsync();
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var phone = NewPhone();
        // Asıl kayıt telefonsuz → kanıt yok → bağlantı beklemede.
        await client.PostAsJsonAsync(url, new { customers = new[] { MakeSyncItem(a, "tiktok", "kemal") } });
        Guid linkId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var shopper = new OrderDeck.LicenseServer.Domain.Shopper
            {
                Id = Guid.NewGuid(),
                FullName = "Kemal Shopper",
                Phone = phone,
                PhoneVerifiedAt = DateTimeOffset.UtcNow,
                PasswordHash = $"hash-{Guid.NewGuid():N}",
                Address = "Adres",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            db.Shoppers.Add(shopper);
            var link = new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(),
                ShopperId = shopper.Id,
                LicenseId = licenseId,
                Platform = "tiktok",
                Username = "kemal",
                WpfCustomerId = null,
                JoinedAt = DateTimeOffset.UtcNow,
            };
            db.ShopperBroadcasterLinks.Add(link);
            linkId = link.Id;
            await db.SaveChangesAsync();
        }

        // B bilgisayarı aynı kişiyi kendi Id'siyle ve telefonuyla gönderir: b
        // kopya olur, telefon asıl kayda dolar. Eşleştirme asıl kaydın kendi
        // bilgisayarının gönderimini beklememeli.
        var resp = await client.PostAsJsonAsync(url, new { customers = new[] { MakeSyncItem(b, "tiktok", "Kemal", null, phone) } });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SyncResponseV2>();
        body!.Redirects.Should().ContainSingle(r => r.Id == b && r.CanonicalId == a);
        body.RetroactiveMatches.Should().Be(1);
        using var check = _factory.Services.CreateScope();
        var cdb = check.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await cdb.ShopperBroadcasterLinks.SingleAsync(l => l.Id == linkId)).WpfCustomerId.Should().Be(a);
    }

    // ── Bölüm B'deki tekil indeksten önce: birden çok asıl kayıt ─────────────

    [Fact]
    public async Task Ayni_kimligin_birden_cok_asil_kaydi_varsa_secim_belirleyici()
    {
        var (client, _, licenseId) = await SetupAsync();
        var sorted = new[] { Guid.NewGuid(), Guid.NewGuid() }.OrderBy(g => g).ToArray();
        var (small, large) = (sorted[0], sorted[1]);
        var t = DateTimeOffset.UtcNow;
        // Aynı UpdatedAt; BÜYÜK Id önce eklenir — seçim sorgu sırasına kalmasın.
        foreach (var id in new[] { large, small })
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = licenseId, Platform = "tiktok", Username = "ikiz", UpdatedAt = t,
            });
            await db.SaveChangesAsync();
        }

        var n = Guid.NewGuid();
        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { V2Item(n, "ikiz") } });

        (await resp.Content.ReadFromJsonAsync<SyncResponseV2>())!.Redirects
            .Should().ContainSingle(r => r.Id == n && r.CanonicalId == small,
                "eşit UpdatedAt'te küçük Id seçilir — her istek aynı asıl kaydı seçmeli");
    }

    // ── A5c: Shopper'ın açtığı geçici kayıt telefon kanıtını delemez ─────────
    // Shopper uygulaması kullanıcı adının hiç adayı yokken kendi projeksiyonunu
    // açar: ad/telefon/adres kişinin KENDİ beyanı, bağlantı kanıtsız bağlı.
    // Kullanıcı adı sohbette herkese açık; o adla ilk kaydolan saldırgan
    // olabilir. Yayıncı bu kişiyi KENDİ Id'siyle gönderince (devralma)
    // yayıncının satırı asıl kayıt olur, geçici satır onun kopyasına döner ve
    // bağlantılar yayıncının telefonuna karşı YENİDEN kanıt ister. Geçici
    // kökenli kopyanın gönderimi (eski ingest'in yankısı) asıl kayda yazılmaz.

    private sealed record ProvisionalSeed(Guid ProjectionId, Guid LinkId, string ShopperPhone, Guid ShopperId);

    private static OrderDeck.LicenseServer.Domain.Shopper VerifiedShopper(string phone) => new()
    {
        Id = Guid.NewGuid(),
        FullName = "Shopper Beyanı",
        Phone = phone,
        PhoneVerifiedAt = DateTimeOffset.UtcNow,
        PasswordHash = $"hash-{Guid.NewGuid():N}",
        Address = "Shopper adresi",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Shopper kaydının/katılmasının açtığı geçici projeksiyonu kurar
    /// (ShopperAuthController adım 8a ile aynı alanlar): telefonu doğrulanmış
    /// shopper'ın beyanı, bağlantı S'ye kanıtsız bağlı. <paramref name="left"/>:
    /// shopper yayıncıdan ayrılmış (bağlantı ayrılmış ama hâlâ S'ye bağlı).</summary>
    private async Task<ProvisionalSeed> SeedProvisionalAsync(
        Guid licenseId, string username, DateTimeOffset? updatedAt = null, bool left = false)
    {
        var phone = NewPhone();
        var projectionId = Guid.NewGuid();
        var linkId = Guid.NewGuid();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var shopper = VerifiedShopper(phone);
        db.Shoppers.Add(shopper);
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = projectionId, LicenseId = licenseId, Platform = "tiktok", Username = username,
            FullName = "Shopper Beyanı", Phone = phone, Address = "Shopper adresi",
            CreatedByShopper = true, UpdatedAt = updatedAt ?? DateTimeOffset.UtcNow,
        });
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = linkId, ShopperId = shopper.Id, LicenseId = licenseId, Platform = "tiktok",
            Username = username, WpfCustomerId = projectionId, JoinedAt = DateTimeOffset.UtcNow,
            LeftAt = left ? DateTimeOffset.UtcNow : null,
        });
        await db.SaveChangesAsync();
        return new ProvisionalSeed(projectionId, linkId, phone, shopper.Id);
    }

    private async Task<Guid?> LinkTargetAsync(Guid linkId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return (await db.ShopperBroadcasterLinks.AsNoTracking().SingleAsync(l => l.Id == linkId)).WpfCustomerId;
    }

    /// <summary>Yayıncı bilgisayarının gönderimi: format 2'de ad ve telefon
    /// damgalı (yayıncı WPF'te girdi), format 1'de damgasız eski sürüm.</summary>
    private static object BroadcasterItem(int format, Guid id, string username, string? fullName, string? phone)
    {
        var t = DateTimeOffset.UtcNow;
        return format >= 2
            ? new
            {
                id, platform = "tiktok", username, fullName, phone, address = (string?)null,
                updatedAt = t, format = 2,
                fullNameChangedAt = fullName is null ? (DateTimeOffset?)null : t,
                phoneChangedAt = phone is null ? (DateTimeOffset?)null : t,
            }
            : MakeSyncItem(id, "tiktok", username, fullName, phone);
    }

    private async Task<SyncResponseV2> PostAsync(HttpClient client, Guid licenseId, params object[] items)
    {
        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = items });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await resp.Content.ReadFromJsonAsync<SyncResponseV2>())!;
    }

    /// <summary>
    /// Devralma (saldırgan): yayıncı aynı kimliği KENDİ Id'siyle (W) gönderir.
    /// Eskiden W geçici kaydın kopyası olur, siparişleri oraya taşınır ve o adla
    /// ilk kaydolan gerçek müşterinin siparişlerini görürdü. Şimdi yayıncının
    /// satırı ASIL kayıt olur (yönlendirme yok); geçici S onun kopyasına döner,
    /// beyanı boşaltılır, bayrağı köken olarak kalır. S'nin bağlantısı W'ye
    /// taşınır ama yayıncının telefonunu kanıtlayamadığı için beklemeye düşer.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task Devralma_yayinci_satiri_asil_kayit_olur_gecici_satir_kopyaya_doner(int format)
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "devralinan");
        var w = Guid.NewGuid();
        var broadcasterPhone = NewPhone();

        var body = await PostAsync(client, licenseId,
            BroadcasterItem(format, w, "Devralinan", "Yayıncının Kaydı", broadcasterPhone));

        body.Synced.Should().Be(1);
        body.Redirects.Should().BeEmpty("W asıl kayıt — istemcinin taşıyacağı bir şey yok");
        var rows = await RowsAsync(licenseId);
        var canonical = rows.Single(p => p.Id == w);
        canonical.MergedIntoId.Should().BeNull();
        canonical.CreatedByShopper.Should().BeFalse();
        canonical.FullName.Should().Be("Yayıncının Kaydı");
        canonical.Phone.Should().Be(broadcasterPhone);
        canonical.Address.Should().BeNull("shopper'ın beyanı yayıncının kaydına geçmez");
        var provisional = rows.Single(p => p.Id == s.ProjectionId);
        provisional.MergedIntoId.Should().Be(w);
        provisional.CreatedByShopper.Should().BeTrue("bayrak köken olarak kalır");
        provisional.FullName.Should().BeNull();
        provisional.Phone.Should().BeNull();
        provisional.Address.Should().BeNull();
        (await LinkTargetAsync(s.LinkId)).Should().BeNull(
            "yayıncının telefonu shopper'ın doğrulanmış telefonu değil — kanıt yok");
    }

    /// <summary>Devralma (meşru erken kayıt): müşteri Shopper'a yayıncıdan önce
    /// kaydolmuş; yayıncının telefonu shopper'ın doğrulanmış telefonu → kanıt
    /// geçer, bağlantı yeni asıl kayda (W) taşınmış olarak bağlı kalır.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task Devralma_yayincinin_telefonu_shopperinki_ise_baglanti_W_ye_tasinir(int format)
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "erken-kayit");
        var w = Guid.NewGuid();

        await PostAsync(client, licenseId, BroadcasterItem(format, w, "erken-kayit", "Yayıncının Kaydı", s.ShopperPhone));

        (await LinkTargetAsync(s.LinkId)).Should().Be(w);
        var rows = await RowsAsync(licenseId);
        rows.Single(p => p.Id == w).Address.Should().BeNull("beyan yine geçmez — yalnız kanıt geçer");
        rows.Single(p => p.Id == s.ProjectionId).MergedIntoId.Should().Be(w);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task Devralma_yayinci_telefonu_bilmiyorsa_baglanti_beklemeye_duser(int format)
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "telefonsuz");
        var w = Guid.NewGuid();

        await PostAsync(client, licenseId, BroadcasterItem(format, w, "telefonsuz", "Yayıncının Kaydı", phone: null));

        var rows = await RowsAsync(licenseId);
        rows.Single(p => p.Id == w).Phone.Should().BeNull("shopper'ın beyan ettiği telefon yayıncının kaydına geçmez");
        rows.Single(p => p.Id == s.ProjectionId).MergedIntoId.Should().Be(w);
        (await LinkTargetAsync(s.LinkId)).Should().BeNull();
    }

    /// <summary>
    /// Devralmadan sonra gerçek müşterinin bekleyen bağlantısı (doğrulanmış
    /// telefonu yayıncının telefonu) AYNI istekte yeni asıl kayda (W) bağlanır.
    /// W'nin kullanıcı adı yayıncının bilgisayarındaki yazımla gelir, bağlantınınki
    /// shopper'ın yazdığıyla: eşleşme kimlik anahtarıyla.
    /// </summary>
    [Fact]
    public async Task Devralmadan_sonra_gercek_musterinin_bekleyen_baglantisi_ayni_istekte_W_ye_baglanir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "gercek-kisi");
        var realPhone = NewPhone();
        var realLinkId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var real = VerifiedShopper(realPhone);
            db.Shoppers.Add(real);
            // Aday (geçici S) vardı ama telefonu onunki değildi → beklemede.
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = realLinkId, ShopperId = real.Id, LicenseId = licenseId, Platform = "tiktok",
                Username = "gercek-kisi", WpfCustomerId = null, JoinedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var w = Guid.NewGuid();

        var body = await PostAsync(client, licenseId,
            BroadcasterItem(2, w, "Gercek-Kisi", "Gerçek Kişi", realPhone));

        body.RetroactiveMatches.Should().Be(1);
        (await LinkTargetAsync(realLinkId)).Should().Be(w);
        (await LinkTargetAsync(s.LinkId)).Should().BeNull("saldırganın bağlantısı kanıt veremedi");
    }

    /// <summary>
    /// Geriye dönük eşleştirme bağlantıyı projeksiyona KİMLİK ANAHTARIYLA eşler:
    /// shopper "İrem.K" yazdı, yayıncının kaydı "irem.k". Tam kullanıcı adı
    /// karşılaştırması (CI_AS'de bile N'İ' ≠ N'i') bekleyen bağlantıyı hiç
    /// bağlamazdı.
    /// </summary>
    [Fact]
    public async Task Geriye_donuk_eslestirme_kullanici_adini_kimlik_anahtariyla_eslestirir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var phone = NewPhone();
        var linkId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var shopper = VerifiedShopper(phone);
            db.Shoppers.Add(shopper);
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = linkId, ShopperId = shopper.Id, LicenseId = licenseId, Platform = "tiktok",
                Username = "İrem.K", WpfCustomerId = null, JoinedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var projectionId = Guid.NewGuid();

        var body = await PostAsync(client, licenseId, MakeSyncItem(projectionId, "tiktok", "irem.k", "İrem K.", phone));

        body.RetroactiveMatches.Should().Be(1);
        (await LinkTargetAsync(linkId)).Should().Be(projectionId);
    }

    /// <summary>
    /// KRİTİK (kalite incelemesi, gerçek SQL Server'da denendi): saldırgan önce
    /// kaydolur (geçici S), yayıncıdan AYRILIR; yayıncı gerçek müşteriyi W olarak
    /// gönderir. Birleştirici ayrılmış bağlantıyı da W'ye taşır ve
    /// ShopperPurgeService shopper'ın ayrılmış bağlantılarından ulaştığı
    /// projeksiyonu da siler: kanıtsız ayrılmış bağlantı W'ye bağlı kalsaydı
    /// saldırganın KVKK silme talebi gerçek müşterinin kaydını silerdi (mezar taşı
    /// tüm bilgisayarlara iner). Ayrılmış bağlantı da yeniden kanıt ister.
    /// </summary>
    [Fact]
    public async Task Devralmada_ayrilmis_kanitsiz_baglanti_da_bosalir_o_shopperin_silinmesi_W_ye_dokunmaz()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "ayrilan", left: true);
        var w = Guid.NewGuid();
        var broadcasterPhone = NewPhone();

        var body = await PostAsync(client, licenseId,
            BroadcasterItem(2, w, "ayrilan", "Gerçek Müşteri", broadcasterPhone));

        body.Redirects.Should().BeEmpty();
        (await LinkTargetAsync(s.LinkId)).Should().BeNull("ayrılmış bağlantı da telefon kanıtı ister");
        using (var scope = _factory.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<ShopperPurgeService>().PurgeAsync(s.ShopperId, default))
                .Should().NotBeNull();
        }
        var canonical = (await RowsAsync(licenseId)).Single(p => p.Id == w);
        canonical.PurgedAt.Should().BeNull("saldırganın KVKK silmesi gerçek müşterinin kaydını silmez");
        canonical.FullName.Should().Be("Gerçek Müşteri");
        canonical.Phone.Should().Be(broadcasterPhone);
    }

    /// <summary>Benimseme (kendi Id'siyle damgalı telefon) de ayrılmış
    /// bağlantıyı yeniden kanıtlar: kanıtsa kalır, değilse boşalır.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Benimsemede_ayrilmis_baglanti_kanita_gore_kalir_ya_da_bosalir(bool samePhone)
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "ayrilan-benimseme", left: true);
        var phone = samePhone ? s.ShopperPhone : NewPhone();

        await PostAsync(client, licenseId, BroadcasterItem(2, s.ProjectionId, "ayrilan-benimseme", null, phone));

        (await RowsAsync(licenseId)).Single(p => p.Id == s.ProjectionId).CreatedByShopper.Should().BeFalse();
        (await LinkTargetAsync(s.LinkId)).Should().Be(samePhone ? s.ProjectionId : null);
    }

    /// <summary>
    /// Devralmada geçici satırdaki DAMGALI kararlar (yayıncının, ör. kara liste ve
    /// not) W'ye taşınır — S boşaltılmadan önce; damgasız birimler kişinin kendi
    /// beyanıdır, taşınmaz.
    /// </summary>
    [Fact]
    public async Task Devralmada_gecici_satirin_damgali_kararlari_W_ye_gecer_beyani_gecmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "kara-listeli");
        var t = DateTimeOffset.UtcNow;
        // Yayıncı geçici satırı kendi Id'siyle kara listeye aldı ve not düştü;
        // telefon damgasız → benimseme değil, satır geçici kalır.
        await PostAsync(client, licenseId, new
        {
            id = s.ProjectionId, platform = "tiktok", username = "kara-listeli", updatedAt = t, format = 2,
            isBlacklisted = true, blacklistReason = "ödeme yapmadı", blacklistedAt = t, blacklistChangedAt = t,
            notes = "kapıda teslim", notesChangedAt = t,
        });
        (await RowsAsync(licenseId)).Single(p => p.Id == s.ProjectionId).CreatedByShopper.Should().BeTrue();
        var w = Guid.NewGuid();

        await PostAsync(client, licenseId, BroadcasterItem(2, w, "kara-listeli", "Yayıncının Kaydı", phone: null));

        var canonical = (await RowsAsync(licenseId)).Single(p => p.Id == w);
        canonical.IsBlacklisted.Should().BeTrue();
        canonical.BlacklistReason.Should().Be("ödeme yapmadı");
        canonical.Notes.Should().Be("kapıda teslim");
        canonical.Phone.Should().BeNull("shopper'ın damgasız telefonu beyandır, W'ye geçmez");
        canonical.Address.Should().BeNull();
        canonical.FullName.Should().Be("Yayıncının Kaydı");
    }

    /// <summary>Devralmada taşınan damgalı karar W'nin UpdatedAt'ini ilerletmez:
    /// W, yeni satır gibi kendi gönderim zamanıyla kalır (eski istemcinin
    /// <c>since</c> ingest'i harf duyarlı — bkz. kopya yolu testi).</summary>
    [Fact]
    public async Task Devralmada_tasinan_damgali_karar_W_nin_UpdatedAtini_ilerletmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "damgali-devralma");
        var t = DateTimeOffset.UtcNow;
        await PostAsync(client, licenseId, new
        {
            id = s.ProjectionId, platform = "tiktok", username = "damgali-devralma", updatedAt = t, format = 2,
            isBlacklisted = true, blacklistReason = "ödeme yapmadı", blacklistedAt = t, blacklistChangedAt = t,
        });
        var w = Guid.NewGuid();
        var wUpdatedAt = DateTimeOffset.UtcNow.AddHours(-1);

        await PostAsync(client, licenseId, new
        {
            id = w, platform = "tiktok", username = "damgali-devralma", fullName = "Yayıncının Kaydı",
            phone = (string?)null, address = (string?)null, updatedAt = wUpdatedAt, format = 2,
            fullNameChangedAt = wUpdatedAt,
        });

        var canonical = (await RowsAsync(licenseId)).Single(p => p.Id == w);
        canonical.MergedIntoId.Should().BeNull("devralma: W asıl kayıt");
        canonical.IsBlacklisted.Should().BeTrue("S'nin damgalı kararı W'ye taşındı");
        canonical.UpdatedAt.Should().Be(wUpdatedAt);
    }

    /// <summary>Silinmiş geçici satırın kişisel birimlerindeki "damgalı boş"
    /// bilinçli silme değildir: W'nin telefonunu silmez. Damgalı kararı (kara
    /// liste) yine geçer.</summary>
    [Fact]
    public async Task Devralmada_silinmis_gecici_satirin_damgali_bos_kisisel_birimi_W_yi_silmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "silinmis-damgali");
        var t = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var row = await db.WpfCustomerProjections.SingleAsync(p => p.Id == s.ProjectionId);
            // W'nin damgasından YENİ telefon damgası: süzülmeseydi boş değer W'yi silerdi.
            row.PhoneChangedAt = t.AddDays(1);
            row.IsBlacklisted = true;
            row.BlacklistReason = "sahte sipariş";
            row.BlacklistedAt = t;
            row.BlacklistChangedAt = t;
            row.MarkPurged(t);
            await db.SaveChangesAsync();
        }
        var w = Guid.NewGuid();
        var broadcasterPhone = NewPhone();

        await PostAsync(client, licenseId, BroadcasterItem(2, w, "silinmis-damgali", "Yayıncının Kaydı", broadcasterPhone));

        var canonical = (await RowsAsync(licenseId)).Single(p => p.Id == w);
        canonical.Phone.Should().Be(broadcasterPhone);
        canonical.IsBlacklisted.Should().BeTrue();
        canonical.BlacklistReason.Should().Be("sahte sipariş");
        canonical.PurgedAt.Should().BeNull();
    }

    /// <summary>
    /// Kaygı 1'in testi: devralmadan SONRA, S'yi eski <c>since</c> ingest'iyle
    /// indirmiş başka bir bilgisayar S'nin KENDİ Id'siyle shopper'ın beyanını
    /// geri yankılar. S artık geçici kökenli bir kopyadır: gönderimi güvenilmez,
    /// W'ye HİÇBİR şey yazılmaz (boş telefonu doldurmak da yok — doldursaydı
    /// geriye dönük eşleştirme saldırganı yeniden bağlardı) ve saldırganın
    /// bağlantısı beklemede kalır. Damgalı yankı da yazmaz: o bilgisayarda S'nin
    /// Id'siyle yapılan düzenleme PR-3 S'yi yerelde W'ye taşıyana kadar sunucuya
    /// ulaşmaz — kabul edilen bedel.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public async Task Devralmadan_sonra_eski_ingest_yankisi_W_ye_yazilmaz_saldirgan_beklemede_kalir(
        bool broadcasterKnowsPhone, int echoFormat)
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "yankilanan");
        var w = Guid.NewGuid();
        await PostAsync(client, licenseId, BroadcasterItem(2, w, "yankilanan", "Yayıncının Kaydı",
            broadcasterKnowsPhone ? NewPhone() : null));
        var before = (await RowsAsync(licenseId)).Single(p => p.Id == w);
        (await LinkTargetAsync(s.LinkId)).Should().BeNull();

        var echo = echoFormat == 1
            ? MakeSyncItem(s.ProjectionId, "tiktok", "yankilanan", "Shopper Beyanı", s.ShopperPhone, "Shopper adresi")
            : BroadcasterItem(2, s.ProjectionId, "yankilanan", "Shopper Beyanı", s.ShopperPhone);
        var body = await PostAsync(client, licenseId, echo);

        body.Synced.Should().Be(1);
        body.Redirects.Should().ContainSingle(r => r.Id == s.ProjectionId && r.CanonicalId == w);
        body.RetroactiveMatches.Should().Be(0);
        var rows = await RowsAsync(licenseId);
        var after = rows.Single(p => p.Id == w);
        after.FullName.Should().Be(before.FullName);
        after.Phone.Should().Be(before.Phone);
        after.PhoneChangedAt.Should().Be(before.PhoneChangedAt);
        after.Address.Should().Be(before.Address);
        rows.Single(p => p.Id == s.ProjectionId).Phone.Should().BeNull("kopya satırına da yazılmaz");
        (await LinkTargetAsync(s.LinkId)).Should().BeNull("saldırgan yeniden bağlanamaz");
    }

    /// <summary>Devralmada geçici satıra bağlı her şey yeni asıl kayda taşınır:
    /// S'nin Id'siyle gönderilmiş siparişler W'ye geçer; S'ye yönlenmiş kopyalar
    /// (birleştirme işinin yalnız geçici satırlardan oluşan bir grubu) W'ye
    /// yönlenir — kopyanın kopyası kalmaz.</summary>
    [Fact]
    public async Task Devralmada_gecici_satirin_siparisleri_ve_kopyalari_W_ye_tasinir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "siparisli-gecici");
        var orderId = Guid.NewGuid();
        var olderAlias = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(new Order
            {
                Id = orderId, LicenseId = licenseId, CustomerId = s.ProjectionId.ToString("N"),
                Platform = "tiktok", Username = "siparisli-gecici", MessageText = "A1", Price = 10,
                AddedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = olderAlias, LicenseId = licenseId, Platform = "tiktok", Username = "Siparisli-Gecici",
                MergedIntoId = s.ProjectionId, CreatedByShopper = true, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var w = Guid.NewGuid();

        await PostAsync(client, licenseId, BroadcasterItem(2, w, "siparisli-gecici", "Yayıncının Kaydı", NewPhone()));

        using var check = _factory.Services.CreateScope();
        var cdb = check.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await cdb.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId))
            .CustomerId.Should().Be(w.ToString("N"));
        var rows = await RowsAsync(licenseId);
        rows.Single(p => p.Id == s.ProjectionId).MergedIntoId.Should().Be(w);
        rows.Single(p => p.Id == olderAlias).MergedIntoId.Should().Be(w, "kopyanın kopyası kalmaz");
    }

    /// <summary>Aynı partide hem geçici S'nin kendi Id'si (eski ingest yankısı)
    /// hem yayıncının yeni Id'si: devralma sıradan bağımsızdır, yankı W'ye
    /// yazılmaz ve istemciye yalnız S → W yönlendirmesi döner.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ayni_partide_gecici_satirin_yankisi_ve_devralma_siradan_bagimsizdir(bool echoFirst)
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "ayni-parti");
        var w = Guid.NewGuid();
        var broadcasterPhone = NewPhone();
        var echo = MakeSyncItem(s.ProjectionId, "tiktok", "ayni-parti", "Shopper Beyanı", s.ShopperPhone, "Shopper adresi");
        var own = BroadcasterItem(2, w, "ayni-parti", "Yayıncının Kaydı", broadcasterPhone);

        var body = await PostAsync(client, licenseId, echoFirst ? [echo, own] : [own, echo]);

        body.Synced.Should().Be(2);
        body.Redirects.Should().ContainSingle().Which.Should().Be(new Redirect(s.ProjectionId, w));
        var rows = await RowsAsync(licenseId);
        var canonical = rows.Single(p => p.Id == w);
        canonical.Phone.Should().Be(broadcasterPhone);
        canonical.Address.Should().BeNull("yankı yazılmadı");
        rows.Single(p => p.Id == s.ProjectionId).MergedIntoId.Should().Be(w);
        (await LinkTargetAsync(s.LinkId)).Should().BeNull();
    }

    /// <summary>Eski ingest'in geri yankısı: geçici S'nin KENDİ Id'siyle, beyanın
    /// aynısı. Benimseme değildir (bayrak kalır), aynı telefon kanıtı değiştirmez.</summary>
    [Fact]
    public async Task Kendi_Id_yanki_bayragi_ve_baglantiyi_degistirmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "yanki");

        await PostAsync(client, licenseId,
            MakeSyncItem(s.ProjectionId, "tiktok", "yanki", "Shopper Beyanı", s.ShopperPhone, "Shopper adresi"));

        var row = (await RowsAsync(licenseId)).Single(p => p.Id == s.ProjectionId);
        row.CreatedByShopper.Should().BeTrue();
        row.Phone.Should().Be(s.ShopperPhone);
        (await LinkTargetAsync(s.LinkId)).Should().Be(s.ProjectionId);
    }

    /// <summary>Kendi Id'siyle farklı telefon: telefon değiştiyse bağlantı yeni
    /// telefona karşı kanıt ister. Format 1 damgasızdır — benimseme sayılmaz,
    /// bayrak kalır; format 2'de telefonu değiştiren ancak damgalı yazım olabilir
    /// (damgasız birim dolu telefonu ezmez), o da benimsemedir.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Kendi_Id_farkli_telefon_baglantiyi_beklemeye_dusurur(int format)
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "farkli-tel");
        var otherPhone = NewPhone();

        await PostAsync(client, licenseId, BroadcasterItem(format, s.ProjectionId, "farkli-tel", null, otherPhone));

        var row = (await RowsAsync(licenseId)).Single(p => p.Id == s.ProjectionId);
        row.Phone.Should().Be(otherPhone);
        row.CreatedByShopper.Should().Be(format == 1, "yalnız damgalı telefon benimsemedir");
        (await LinkTargetAsync(s.LinkId)).Should().BeNull();
    }

    /// <summary>Benimseme: yayıncıdan DAMGALI telefonla gelen yazım (format 2,
    /// PhoneChangedAt dolu) bayrağı kaldırır; bağlantı bu telefona karşı kanıtlanır.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kendi_Id_damgali_telefon_benimser_baglanti_kanita_gore(bool samePhone)
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "benimseme");
        var phone = samePhone ? s.ShopperPhone : NewPhone();

        await PostAsync(client, licenseId, BroadcasterItem(2, s.ProjectionId, "benimseme", null, phone));

        var row = (await RowsAsync(licenseId)).Single(p => p.Id == s.ProjectionId);
        row.CreatedByShopper.Should().BeFalse();
        row.PhoneChangedAt.Should().NotBeNull();
        (await LinkTargetAsync(s.LinkId)).Should().Be(samePhone ? s.ProjectionId : null);
    }

    /// <summary>B1'in tekil indeksinden önce aynı anahtarda hem yayıncı satırı
    /// hem geçici satır olabilir. Yeni Id yayıncı satırına kopya olur — daha
    /// eski olsa bile geçici satır asıl kayıt seçilmez.</summary>
    [Fact]
    public async Task Ayni_anahtarda_yayinci_satiri_varken_gecici_satir_asil_kayit_secilmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var t = DateTimeOffset.UtcNow;
        var s = await SeedProvisionalAsync(licenseId, "secim", updatedAt: t.AddDays(-1));
        var x = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = x, LicenseId = licenseId, Platform = "tiktok", Username = "Secim", UpdatedAt = t,
            });
            await db.SaveChangesAsync();
        }
        var w = Guid.NewGuid();

        var body = await PostAsync(client, licenseId, BroadcasterItem(2, w, "SECIM", "Yayıncının Kaydı", NewPhone()));

        body.Redirects.Should().ContainSingle(r => r.Id == w && r.CanonicalId == x);
        var provisional = (await RowsAsync(licenseId)).Single(p => p.Id == s.ProjectionId);
        provisional.CreatedByShopper.Should().BeTrue("geçici satıra dokunulmadı");
        provisional.FullName.Should().Be("Shopper Beyanı");
        (await LinkTargetAsync(s.LinkId)).Should().Be(s.ProjectionId);
    }

    /// <summary>
    /// Yayıncı kökenli bir kopya geçici asıl kayda yönlenmiş olabilir (yalnız
    /// birleştirme işinden sonra): gönderimi her zamanki birim kurallarıyla
    /// yazılır ve geçici satıra her yazımda olduğu gibi bağlantı yeniden kanıt
    /// ister; benimseme yalnız damgalı telefonla.
    /// </summary>
    [Fact]
    public async Task Gecici_asil_kayda_yonlenen_yayinci_kopyasi_yazar_ve_yeniden_kanit_ister()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "kopyali-gecici");
        var alias = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = alias, LicenseId = licenseId, Platform = "tiktok", Username = "Kopyali-Gecici",
                MergedIntoId = s.ProjectionId, CreatedByShopper = false, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var otherPhone = NewPhone();

        var body = await PostAsync(client, licenseId, MakeSyncItem(alias, "tiktok", "Kopyali-Gecici", null, otherPhone));

        body.Redirects.Should().ContainSingle(r => r.Id == alias && r.CanonicalId == s.ProjectionId);
        var row = (await RowsAsync(licenseId)).Single(p => p.Id == s.ProjectionId);
        row.Phone.Should().Be(s.ShopperPhone, "kopya üzerinden damgasız gönderim yalnız boşu doldurur");
        row.CreatedByShopper.Should().BeTrue("damgasız yazım benimseme değildir");
        (await LinkTargetAsync(s.LinkId)).Should().Be(s.ProjectionId, "telefon değişmedi, kanıt geçer");

        await PostAsync(client, licenseId, BroadcasterItem(2, alias, "Kopyali-Gecici", null, otherPhone));

        row = (await RowsAsync(licenseId)).Single(p => p.Id == s.ProjectionId);
        row.Phone.Should().Be(otherPhone);
        row.CreatedByShopper.Should().BeFalse("damgalı telefon benimsemedir");
        (await LinkTargetAsync(s.LinkId)).Should().BeNull("yeni telefon shopper'ınkini kanıtlamıyor");
    }

    /// <summary>
    /// Geçici kökenli kopyanın (Shopper'ın açtığı, sonra kopyaya dönmüş satır)
    /// gönderimi güvenilmez — eski ingest beyanı geri yankılıyor: asıl kayda
    /// hiçbir şey yazılmaz, bağlantıya dokunulmaz, yönlendirme yine döner.
    /// Burada asıl kayıt da geçici (birleştirme işinin yalnız geçici
    /// satırlardan oluşan bir grubu); damgalı telefon bile benimseme sayılmaz.
    /// </summary>
    [Fact]
    public async Task Gecici_kokenli_kopyanin_gonderimi_asil_kayda_hic_yazilmaz()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "gecici-grup");
        var alias = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = alias, LicenseId = licenseId, Platform = "tiktok", Username = "Gecici-Grup",
                MergedIntoId = s.ProjectionId, CreatedByShopper = true, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var body = await PostAsync(client, licenseId, BroadcasterItem(2, alias, "Gecici-Grup", "Başka Ad", NewPhone()));

        body.Synced.Should().Be(1);
        body.Redirects.Should().ContainSingle(r => r.Id == alias && r.CanonicalId == s.ProjectionId);
        var row = (await RowsAsync(licenseId)).Single(p => p.Id == s.ProjectionId);
        row.FullName.Should().Be("Shopper Beyanı");
        row.Phone.Should().Be(s.ShopperPhone);
        row.PhoneChangedAt.Should().BeNull();
        row.CreatedByShopper.Should().BeTrue();
        (await LinkTargetAsync(s.LinkId)).Should().Be(s.ProjectionId);
    }

    /// <summary>
    /// Silinmiş (KVKK) geçici kayıt da aynı şekilde devralınır: silinen,
    /// shopper'ın kendi beyanıdır, gerçek müşterinin kaydı değil. Yayıncının
    /// verisi W'ye — silinmemiş asıl kayda — iner; S silinmiş kopya olarak
    /// kalır. Eskiden W silinmiş S'nin kopyası olur, yayıncının verisi hiç
    /// yazılmazdı.
    /// </summary>
    [Fact]
    public async Task Silinmis_gecici_kayit_da_devralinir_yayinci_verisi_W_ye_iner()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "silinmis-gecici");
        await PurgeAsync(s.ProjectionId);
        var w = Guid.NewGuid();
        var broadcasterPhone = NewPhone();

        var body = await PostAsync(client, licenseId,
            BroadcasterItem(2, w, "silinmis-gecici", "Yayıncının Kaydı", broadcasterPhone));

        body.Redirects.Should().BeEmpty();
        var rows = await RowsAsync(licenseId);
        var canonical = rows.Single(p => p.Id == w);
        canonical.MergedIntoId.Should().BeNull();
        canonical.PurgedAt.Should().BeNull();
        canonical.FullName.Should().Be("Yayıncının Kaydı");
        canonical.Phone.Should().Be(broadcasterPhone);
        var provisional = rows.Single(p => p.Id == s.ProjectionId);
        provisional.MergedIntoId.Should().Be(w);
        provisional.PurgedAt.Should().NotBeNull("silme damgası kopyada kalır");
        provisional.CreatedByShopper.Should().BeTrue();
    }

    // ── Banka havalesi onayı S2a (spec 2026-10-10 §2.3, §12): kanıtı düşen bağlantının dekontu ─────────────
    // Dekontun müşterisi (Payment.WpfCustomerId) bağdan türetilir. Bağlantı kanıtı veremeyip beklemeye düşünce o shopper'ın
    // o kayda bağlı dekontu da müşterisiz kalır: kalsaydı kanıtsız kişinin dekontu birleştirmeyle gerçek müşteriye geçerdi.

    /// <summary>Shopper'ın dekontu; müşterisi S2a geri doldurmasının bağdan türettiği kayıt. ReferansNo lisansta tekil.</summary>
    private async Task<Guid> SeedPaymentAsync(Guid licenseId, Guid shopperId, Guid? wpfCustomerId, DateTimeOffset at,
        PaymentStatus status = PaymentStatus.Pending, PaymentSource source = PaymentSource.Receipt)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var id = Guid.NewGuid();
        db.Payments.Add(new Payment
        {
            Id = id, LicenseId = licenseId, ShopperId = shopperId, WpfCustomerId = wpfCustomerId,
            ReferansNo = $"r-{Guid.NewGuid():N}", Amount = 10m, PaidAt = at, CreatedAt = at, UpdatedAt = at,
            Status = status, Source = source,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Payment> PaymentAsync(Guid paymentId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId);
    }

    /// <summary>Telefonu doğrulanmış bir shopper ve <paramref name="boundTo"/>'ya bağlı bağlantısı; shopper'ın Id'sini
    /// döner.</summary>
    private async Task<Guid> SeedBoundShopperAsync(Guid licenseId, string username, Guid boundTo, string phone)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var shopper = VerifiedShopper(phone);
        db.Shoppers.Add(shopper);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = licenseId, Platform = "tiktok",
            Username = username, WpfCustomerId = boundTo, JoinedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return shopper.Id;
    }

    /// <summary>Devralma, yayıncının telefonu shopper'ınki değil: bağlantı beklemeye düşer, dekontu da müşterisiz kalır
    /// (birleştirici onu önce W'ye çevirmişti). Aynı geçici satıra bağlı, telefonu yayıncınınki olan öbür shopper'ın bağı
    /// W'de kanıtlanır, dekontu W'de kalır. UpdatedAt ilerlemez (payments/since imleci).</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task Devralmada_kanitsiz_baglantinin_dekontu_musterisiz_kalir(int format)
    {
        var (client, _, licenseId) = await SetupAsync();
        var (_, _, otherLicenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "dekontlu");
        var w = Guid.NewGuid();
        var broadcasterPhone = NewPhone();
        var provenShopper = await SeedBoundShopperAsync(licenseId, "dekontlu", s.ProjectionId, broadcasterPhone);
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        var unproven = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, at);
        var proven = await SeedPaymentAsync(licenseId, provenShopper, s.ProjectionId, at);
        // Aynı shopper'ın başka lisanstaki dekontu; müşteri Id'si yalnız test kurgusuyla W: lisans koşulu olmalı.
        var foreign = await SeedPaymentAsync(otherLicenseId, s.ShopperId, w, at);

        await PostAsync(client, licenseId, BroadcasterItem(format, w, "Dekontlu", "Yayıncının Kaydı", broadcasterPhone));

        (await LinkTargetAsync(s.LinkId)).Should().BeNull();
        var cut = await PaymentAsync(unproven);
        cut.WpfCustomerId.Should().BeNull("kanıtsız kişinin dekontu gerçek müşteriye geçmez");
        cut.UpdatedAt.Should().Be(at, "payments/since imleci UpdatedAt'tir: ilerlese dekont bilgisayarlara yeniden inerdi");
        (await PaymentAsync(proven)).WpfCustomerId.Should().Be(w, "W'ye kanıtla bağlı başka shopper'ın dekontu");
        (await PaymentAsync(foreign)).WpfCustomerId.Should().Be(w, "başka lisansın dekontu");
    }

    [Fact]
    public async Task Devralmada_kanitli_baglantinin_dekontu_W_ye_gecer()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "dekontlu-erken");
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        var paymentId = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, at);
        var w = Guid.NewGuid();

        await PostAsync(client, licenseId, BroadcasterItem(2, w, "dekontlu-erken", "Yayıncının Kaydı", s.ShopperPhone));

        (await LinkTargetAsync(s.LinkId)).Should().Be(w);
        var payment = await PaymentAsync(paymentId);
        payment.WpfCustomerId.Should().Be(w);
        payment.UpdatedAt.Should().Be(at);
    }

    /// <summary>Banka havalesi S4 planı Karar 9: devralma taşımayı aynı birleştiriciye bırakır (denetleyicide ayrı dal yok).
    /// Geçici satırın (S) IBAN bağı ve karar satırı S'de kalır, kararsız gölge satırı yayıncının satırına (W) geçer. Devralma
    /// kanıtlı (yayıncının telefonu shopper'ınki): bağlantının W'ye taşınması bağı taşımaz.</summary>
    [Fact]
    public async Task Devralmada_gecici_kopyanin_bagi_kopyada_kalir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var username = $"u-{Guid.NewGuid():N}";
        var s = await SeedProvisionalAsync(licenseId, username);
        var bondId = Guid.NewGuid();
        var (decisionId, shadowId) = (Guid.NewGuid(), Guid.NewGuid());
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            BankTransaction Tx() => new()
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
                ObifinAccountId = 1, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 10m,
                Currency = "TL", OccurredAt = now, FetchedAt = now,
            };
            var (decisionTx, shadowTx) = (Tx(), Tx());
            db.BankTransactions.AddRange(decisionTx, shadowTx);
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = bondId, LicenseId = licenseId, WpfCustomerId = s.ProjectionId,
                IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = now, LastConfirmedAt = now,
            });
            db.PaymentMatches.AddRange(
                new PaymentMatch
                {
                    Id = decisionId, LicenseId = licenseId, BankTransactionId = decisionTx.Id, ProposedWpfCustomerId = s.ProjectionId,
                    Layer = PaymentMatchLayer.UsernameInDescription, Confidence = 0.9m, Status = PaymentMatchStatus.Proposed,
                    Decision = PaymentMatchDecision.Awaiting, CreatedAt = now, UpdatedAt = now,
                },
                new PaymentMatch
                {
                    Id = shadowId, LicenseId = licenseId, BankTransactionId = shadowTx.Id, ActualWpfCustomerId = s.ProjectionId,
                    Layer = PaymentMatchLayer.None, Status = PaymentMatchStatus.ConfirmedByHuman, CreatedAt = now, UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        }
        var w = Guid.NewGuid();

        await PostAsync(client, licenseId, BroadcasterItem(2, w, username, "Yayıncının Kaydı", s.ShopperPhone));

        (await LinkTargetAsync(s.LinkId)).Should().Be(w, "ön koşul: kanıtlı devralma, bağlantı W'ye taşındı");
        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await vdb.CustomerIbanMemories.AsNoTracking().SingleAsync(m => m.Id == bondId)).WpfCustomerId
            .Should().Be(s.ProjectionId, "geçici satırın bağı asıl kayda geçmez");
        (await vdb.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == decisionId)).ProposedWpfCustomerId
            .Should().Be(s.ProjectionId, "karar satırı geçici satırda kalır");
        (await vdb.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == shadowId)).ActualWpfCustomerId
            .Should().Be(w, "kararsız gölge satırı bugünkü gibi taşınır");
    }

    /// <summary>Banka havalesi S4 planı Karar 8 ve 9: kanıtlı devralmadan sonra bağlantı yayıncının satırını (W) gösterir,
    /// geçici satır (K1) W'ye birleşmiştir ve bağ ile karar satırı K1'de kalmıştır (Görev 5). Shopper silmesi K1'i geçici kopya
    /// sınırının kullanıcı adı ölçütüyle bulur: K1'in (Platform, IdentityKey)'i shopper'ın bağlantısınınki (devralma ikisinin de
    /// kullanıcı adını değiştirmez) ve lisansta başka shopper'ın aynı anahtarlı bağlantısı yok. Bağ silinir, kararın müşterisi
    /// boşalır. Sınır bağlantının Id'siyle kurulsaydı K1 hiçbir bağlantının hedefi olmadığı için bulunmazdı.</summary>
    [Fact]
    public async Task Gecici_kopyada_kalan_bag_devralmadan_sonra_silinir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var username = $"u-{Guid.NewGuid():N}";
        var s = await SeedProvisionalAsync(licenseId, username);
        var bondId = Guid.NewGuid();
        var decisionId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
                ObifinAccountId = 1, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 10m,
                Currency = "TL", OccurredAt = now, FetchedAt = now,
            };
            db.BankTransactions.Add(tx);
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = bondId, LicenseId = licenseId, WpfCustomerId = s.ProjectionId,
                IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = now, LastConfirmedAt = now,
            });
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = decisionId, LicenseId = licenseId, BankTransactionId = tx.Id, ActualWpfCustomerId = s.ProjectionId,
                Layer = PaymentMatchLayer.None, Status = PaymentMatchStatus.ManualOnly, Decision = PaymentMatchDecision.Approved,
                DecidedAt = now, CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }
        var w = Guid.NewGuid();
        await PostAsync(client, licenseId, BroadcasterItem(2, w, username, "Yayıncının Kaydı", s.ShopperPhone));
        (await LinkTargetAsync(s.LinkId)).Should().Be(w, "ön koşul: kanıtlı devralma, bağlantı W'ye taşındı");
        using (var check = _factory.Services.CreateScope())
        {
            var cdb = check.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await cdb.CustomerIbanMemories.AsNoTracking().SingleAsync(m => m.Id == bondId)).WpfCustomerId
                .Should().Be(s.ProjectionId, "ön koşul: bağ geçici satırda kaldı (Görev 5)");
        }

        using (var purge = _factory.Services.CreateScope())
            await purge.ServiceProvider.GetRequiredService<ShopperPurgeService>().PurgeAsync(s.ShopperId, CancellationToken.None);

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await vdb.CustomerIbanMemories.AsNoTracking().AnyAsync(m => m.Id == bondId))
            .Should().BeFalse("geçici satırda kalan bağ silinen shopper'ındır");
        (await vdb.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == decisionId)).ActualWpfCustomerId
            .Should().BeNull("geçici satırı gösteren kararın müşterisi boşalır");
    }

    [Fact]
    public async Task Kendi_Id_farkli_telefonda_dekont_musterisiz_kalir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "dekontlu-tel");
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        var paymentId = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, at);

        await PostAsync(client, licenseId, BroadcasterItem(2, s.ProjectionId, "dekontlu-tel", null, NewPhone()));

        (await LinkTargetAsync(s.LinkId)).Should().BeNull();
        var payment = await PaymentAsync(paymentId);
        payment.WpfCustomerId.Should().BeNull("bağ S'den düştü");
        payment.UpdatedAt.Should().Be(at);
    }

    /// <summary>Aynı shopper'ın ayrılmış bağlantısı geçici satırda, sonra başka adla açtığı etkin bağlantısı yayıncının başka
    /// bir kaydında (telefonu shopper'ınki: kanıtlı). Devralmada ayrılmış bağ da kanıt ister ve düşer; o kayda bağlı dekont
    /// boşalır, öbür kayda bağlı dekont kalır.</summary>
    [Fact]
    public async Task Devralmada_ayrilmis_baglantinin_dekontu_bosalir_etkin_baglantinin_baska_kayittaki_dekontu_kalir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var s = await SeedProvisionalAsync(licenseId, "ilk-ad", left: true);
        var other = Guid.NewGuid();
        var activeLinkId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = other, LicenseId = licenseId, Platform = "tiktok", Username = "ikinci-ad", Phone = s.ShopperPhone,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = activeLinkId, ShopperId = s.ShopperId, LicenseId = licenseId, Platform = "tiktok", Username = "ikinci-ad",
                WpfCustomerId = other, JoinedAt = DateTimeOffset.UtcNow.AddMinutes(1),
            });
            await db.SaveChangesAsync();
        }
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        var viaLeft = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, at);
        var viaActive = await SeedPaymentAsync(licenseId, s.ShopperId, other, at);
        var w = Guid.NewGuid();

        await PostAsync(client, licenseId, BroadcasterItem(2, w, "ilk-ad", "Yayıncının Kaydı", NewPhone()));

        (await LinkTargetAsync(s.LinkId)).Should().BeNull("ayrılmış bağlantı da kanıt ister");
        (await LinkTargetAsync(activeLinkId)).Should().Be(other);
        (await PaymentAsync(viaLeft)).WpfCustomerId.Should().BeNull();
        (await PaymentAsync(viaActive)).WpfCustomerId.Should().Be(other, "başka kayda bağlı dekont");
    }

    /// <summary>Banka havalesi onayı S3b planı Karar 22: kanıt kaybı yalnız dekontu boşaltır. Shopper'ın geçici satıra bağlı
    /// dekontu ve onaylı banka satırı (Source = Bank: havaleye verilen "Evet"in müşterisi) var; bağlantı yayıncının telefonunu
    /// kanıtlayamayıp düşünce dekont müşterisiz kalır, banka satırının müşterisi insan kararınındır, kalır: kendi Id'siyle yazımda
    /// S'de, devralmada birleştiricinin çevirdiği W'de. UpdatedAt (payments/since imleci) ve Status değişmez. InMemory izlenen
    /// boşaltmayı sınar; kayıttan sonraki küme UPDATE'i gerçek SQL Server'da (<see cref="WpfCustomerSyncRetryTests"/>).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kanit_kaybi_yalniz_dekontu_bosaltir_banka_satiri_kalir(bool takeover)
    {
        var (client, _, licenseId) = await SetupAsync();
        var username = $"u-{Guid.NewGuid():N}";
        var s = await SeedProvisionalAsync(licenseId, username);
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        var receipt = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, at);
        var bank = await SeedPaymentAsync(licenseId, s.ShopperId, s.ProjectionId, at, PaymentStatus.Approved, PaymentSource.Bank);
        var target = takeover ? Guid.NewGuid() : s.ProjectionId;

        await PostAsync(client, licenseId, BroadcasterItem(2, target, username, "Yayıncının Kaydı", NewPhone()));

        (await LinkTargetAsync(s.LinkId)).Should().BeNull("bağlantı yayıncının telefonunu kanıtlamıyor");
        var cut = await PaymentAsync(receipt);
        cut.WpfCustomerId.Should().BeNull("dekontun müşterisi kanıtı düşen bağdan geldi");
        var kept = await PaymentAsync(bank);
        kept.WpfCustomerId.Should().Be(target, "banka satırının müşterisi insan kararınındır, kanıt kaybı dokunmaz");
        (cut.Status, kept.Status).Should().Be((PaymentStatus.Pending, PaymentStatus.Approved), "Status jetondur, dokunulmaz");
        (cut.UpdatedAt, kept.UpdatedAt).Should().Be((at, at), "payments/since imleci UpdatedAt'tir");
    }

    /// <summary>SQL Server'ın kilitlenme kurbanı hatası (1205), varsayılan yürütme stratejisinin sardığı biçimde:
    /// EnableRetryOnFailure yokken geçici hata DbUpdateException olarak değil, InvalidOperationException'a sarılı gelir.</summary>
    private static InvalidOperationException DeadlockVictim() => new("geçici hata",
        new DbUpdateException("kayıt düştü", SqlExceptionFactory.Create(1205, "kilitlenme kurbanı")));

    /// <summary>Plan dışı (S3b Görev 16, kontrolcü notu: kilitlenme). Kesme olan partide kayıt ve küme UPDATE'i tek işlemdedir;
    /// işlem bağlantının X kilidini tutarken Payments'ta U kilidi ister, gönderimin denetimi ters sırayla kilitler: kurban olursa
    /// (1205) parti taze okumayla BİR kez yeniden uygulanır, yeniden deneme de düşerse 409 sync-conflict ve izleyici boş. Kesme
    /// olmayan parti bugünkü gibidir: kilitlenmeyi yeniden denemez, hata yukarı çıkar. InMemory'de işlem ve küme UPDATE'i yok;
    /// kurban yapay (kayıt kancası).</summary>
    [Fact]
    public async Task Kesmeli_partide_kilitlenme_bir_kez_yeniden_denenir_ikincide_409_kesmesizde_denenmez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var accessor = _factory.Services.GetRequiredService<IHttpContextAccessor>();
        var saves = 0;
        var deadlocks = 0;
        int? trackedAtResponse = null;
        _factory.Hook.BeforeSave = () =>
        {
            if (++saves > deadlocks) return Task.CompletedTask;
            var http = accessor.HttpContext!;
            var requestDb = http.RequestServices.GetRequiredService<LicenseDbContext>();
            http.Response.OnStarting(() =>
            {
                trackedAtResponse = requestDb.ChangeTracker.Entries().Count();
                return Task.CompletedTask;
            });
            throw DeadlockVictim();
        };
        // Geçici satırın kendi Id'siyle, başka telefonla yazım: bağlantı kanıt veremez, kesilir.
        var retriedName = $"u-{Guid.NewGuid():N}";
        var retried = await SeedProvisionalAsync(licenseId, retriedName);
        var retriedReceipt = await SeedPaymentAsync(licenseId, retried.ShopperId, retried.ProjectionId, DateTimeOffset.UtcNow);
        var rejectedName = $"u-{Guid.NewGuid():N}";
        var rejected = await SeedProvisionalAsync(licenseId, rejectedName);
        var rejectedReceipt = await SeedPaymentAsync(licenseId, rejected.ShopperId, rejected.ProjectionId, DateTimeOffset.UtcNow);
        try
        {
            // İlk kayıt kurban: parti taze okumayla bir kez daha uygulanır ve iner.
            saves = 0;
            deadlocks = 1;
            var ok = await client.PostAsJsonAsync(url,
                new { customers = new[] { BroadcasterItem(2, retried.ProjectionId, retriedName, null, NewPhone()) } });
            ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
            saves.Should().Be(2, "ilk kayıt kurban oldu, tek yeniden deneme indi");

            // Yeniden deneme de kurban: 409, üçüncü deneme yok, izleyici boş.
            saves = 0;
            deadlocks = 2;
            trackedAtResponse = null;
            var conflict = await client.PostAsJsonAsync(url,
                new { customers = new[] { BroadcasterItem(2, rejected.ProjectionId, rejectedName, null, NewPhone()) } });
            conflict.StatusCode.Should().Be(HttpStatusCode.Conflict, await conflict.Content.ReadAsStringAsync());
            (await conflict.Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be("sync-conflict");
            saves.Should().Be(2, "tek yeniden deneme hakkı");
            trackedAtResponse.Should().Be(0, "yarım uygulanmış parti izleyicide bırakılmaz");

            // Kesme olmayan parti: kol devreye girmez, kilitlenme bugünkü gibi yukarı çıkar.
            saves = 0;
            deadlocks = 1;
            HttpResponseMessage? plain = null;
            try
            {
                plain = await client.PostAsJsonAsync(url,
                    new { customers = new[] { MakeSyncItem(Guid.NewGuid(), "tiktok", $"u-{Guid.NewGuid():N}") } });
            }
            catch (InvalidOperationException ex) when (PersonBalance.IsDeadlock(ex))
            {
                // TestServer yakalanmayan hatayı çağırana iletebilir: yanıt yok.
            }
            if (plain is not null) plain.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            saves.Should().Be(1, "kesmesiz parti kilitlenmeyi yeniden denemez");
        }
        finally
        {
            _factory.Hook.Reset();
        }

        (await LinkTargetAsync(retried.LinkId)).Should().BeNull();
        (await PaymentAsync(retriedReceipt)).WpfCustomerId.Should().BeNull("yeniden deneme kesmeyi kaydetti");
        (await LinkTargetAsync(rejected.LinkId)).Should().Be(rejected.ProjectionId, "reddedilen parti hiçbir şey yazmadı");
        (await PaymentAsync(rejectedReceipt)).WpfCustomerId.Should().Be(rejected.ProjectionId);
    }

    // ── S2b (spec 2026-10-10 §2.3, S2b planı Karar 10): yeniden bağlamada dekontun yeniden yazımı ────────────────────────
    // Geriye dönük eşleştirme bağı kaydettikten SONRA shopper'ın o lisanstaki dekontlarını türetme kuralıyla yeniden yazar:
    // bağsız gönderilmiş ya da bağı düşüp boşalmış dekont müşterisini alır.

    /// <summary>Telefonu doğrulanmış shopper ve bekleyen (müşterisiz) bağlantısı.</summary>
    private async Task<(Guid ShopperId, Guid LinkId)> SeedPendingLinkAsync(Guid licenseId, string username, string phone)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var shopper = VerifiedShopper(phone);
        var linkId = Guid.NewGuid();
        db.Shoppers.Add(shopper);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = linkId, ShopperId = shopper.Id, LicenseId = licenseId, Platform = "tiktok",
            Username = username, JoinedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return (shopper.Id, linkId);
    }

    /// <summary>Senkron bekleyen bağlantıyı telefonla P'ye bağlar; shopper'ın bu lisanstaki iki dekontu (biri onaylı) P'yi
    /// alır, Status ve UpdatedAt (payments/since imleci) değişmez. Başka lisanstaki dekontu, banka satırı ve başka shopper'ın
    /// dekontu değişmez.</summary>
    [Fact]
    public async Task Geriye_donuk_eslestirme_shopperin_o_lisanstaki_dekontlarini_yeniden_turetir()
    {
        var (client, _, licenseId) = await SetupAsync();
        var (_, _, otherLicenseId) = await SetupAsync();
        var phone = NewPhone();
        var username = $"u-{Guid.NewGuid():N}";
        var (shopperId, linkId) = await SeedPendingLinkAsync(licenseId, username, phone);
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        var pending = await SeedPaymentAsync(licenseId, shopperId, null, at);
        var approved = await SeedPaymentAsync(licenseId, shopperId, null, at, PaymentStatus.Approved);
        var foreign = await SeedPaymentAsync(otherLicenseId, shopperId, null, at);
        var bank = await SeedPaymentAsync(licenseId, shopperId, null, at, PaymentStatus.Approved, PaymentSource.Bank);
        var otherShoppers = await SeedPaymentAsync(licenseId, Guid.NewGuid(), null, at);
        var p = Guid.NewGuid();

        var body = await PostAsync(client, licenseId, BroadcasterItem(2, p, username, "Yayıncının Kaydı", phone));

        body.RetroactiveMatches.Should().Be(1);
        (await LinkTargetAsync(linkId)).Should().Be(p);
        foreach (var (id, status) in new[] { (pending, PaymentStatus.Pending), (approved, PaymentStatus.Approved) })
        {
            var row = await PaymentAsync(id);
            row.WpfCustomerId.Should().Be(p, "bağ kaydedildikten sonra dekont türetme kuralıyla yazılır");
            row.Status.Should().Be(status, "yazım Status'a bakmaz, onu yazmaz");
            row.UpdatedAt.Should().Be(at, "payments/since imleci UpdatedAt'tir: ilerlese dekont bilgisayarlara yeniden inerdi");
        }
        (await PaymentAsync(foreign)).WpfCustomerId.Should().BeNull("başka lisansın dekontu");
        (await PaymentAsync(bank)).WpfCustomerId.Should().BeNull("banka satırı dekont değildir");
        (await PaymentAsync(otherShoppers)).WpfCustomerId.Should().BeNull("başka shopper'ın dekontu");
    }

    /// <summary>Yeniden yazım (InMemory yolu) partiden ve bağlamadan SONRAKİ kayıtta düşer: yanıt yine 200, bağ kayıtlı,
    /// dekont boş kalır. Yalıtımsız çağrı 500 dönerdi; istemci kaydedilmiş partiyi boşuna yeniden gönderirdi.</summary>
    [Fact]
    public async Task Yeniden_yazim_duserse_senkron_yaniti_degismez()
    {
        var (client, _, licenseId) = await SetupAsync();
        var phone = NewPhone();
        var username = $"u-{Guid.NewGuid():N}";
        var (shopperId, linkId) = await SeedPendingLinkAsync(licenseId, username, phone);
        var paymentId = await SeedPaymentAsync(licenseId, shopperId, null, DateTimeOffset.UtcNow.AddDays(-3));
        var failed = false;
        _factory.Hook.BeforeSave = async () =>
        {
            if (await LinkTargetAsync(linkId) is null) return;   // parti ve bağlama kayıtları geçer
            failed = true;
            throw new InvalidOperationException("yeniden yazımın kaydı düştü");
        };

        SyncResponseV2 body;
        try
        {
            body = await PostAsync(client, licenseId, BroadcasterItem(2, Guid.NewGuid(), username, "Yayıncının Kaydı", phone));
        }
        finally
        {
            _factory.Hook.Reset();
        }

        failed.Should().BeTrue("kanca yeniden yazımın kaydında tetiklenmeli");
        body.RetroactiveMatches.Should().Be(1);
        (await LinkTargetAsync(linkId)).Should().NotBeNull("bağ kayıtlı");
        (await PaymentAsync(paymentId)).WpfCustomerId.Should().BeNull("yeniden yazım düştü");
    }

    // ── S3b (spec 2026-10-10 §9, S3b planı Karar 21): IBAN tekiline çarpan kayıt ────────────────────────────────────────
    // Dar IBAN tekili düştü; tekil olan geniş (LicenseId, IbanHash, WpfCustomerId). Birleştirici kopyanın bağını asıl kayda
    // taşırken ikizi okumada arar; okumadan sonra aynı özeti asıl kayda öğreten bir yazım kaydı bu indekse çarptırır.

    /// <summary>SQL Server'ın tekil indeks iletisi (2601), indeks <see cref="CustomerIbanIndex.Name"/>; anahtar değerleri
    /// üretilmiş.</summary>
    private static DbUpdateException IbanIndexViolation() => new("kayıt düştü", SqlExceptionFactory.Create(2601,
        $"Cannot insert duplicate key row in object 'dbo.CustomerIbanMemories' with unique index '{CustomerIbanIndex.Name}'. "
        + $"The duplicate key value is ({Guid.NewGuid()}, {Guid.NewGuid():N}{Guid.NewGuid():N}, {Guid.NewGuid()})."));

    /// <summary>Kayıt IBAN tekiline (<see cref="CustomerIbanIndex"/>) çarparsa parti kimlik indeksindeki gibi taze okumayla
    /// BİR kez yeniden uygulanır (Karar 21): ilk kayıt çarpınca 200; yeniden deneme de çarpınca 409 sync-conflict ve izleyici
    /// boş (yarım uygulanmış parti bu istekteki sonraki bir kayıtla diske inmesin). Bugünkü akışlarda bu hataya yalnız
    /// birleştirme işi çarpar; senkron için savunmadır, çarpma yapay (InMemory tekil indeksi uygulamaz). S4 planı Karar 9'dan
    /// beri devralma yolu yok (geçici satırın bağı taşınmaz); yeni kopya yolu gerçek indeksle (yapay yetim bağla)
    /// <see cref="WpfCustomerSyncRetryTests"/>'te. Yakalanmasa 500 dönerdi, istemci aynı partiyi sonsuza dek yeniden
    /// gönderirdi.</summary>
    [Fact]
    public async Task Iban_tekiline_carpan_parti_bir_kez_yeniden_uygulanir_ikincide_409()
    {
        var (client, _, licenseId) = await SetupAsync();
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var accessor = _factory.Services.GetRequiredService<IHttpContextAccessor>();
        var saves = 0;
        var violations = 0;
        int? trackedAtResponse = null;
        _factory.Hook.BeforeSave = () =>
        {
            if (++saves > violations) return Task.CompletedTask;
            // Çarpmadan sonra uç ya yeniden dener ya da yanıt verir: uçtaki bağlamın izleyicisi yanıt başlarken okunur
            // (istek kapsamı henüz açık; kapsamlı bağlam uçtakiyle aynı örnek).
            var http = accessor.HttpContext!;
            var requestDb = http.RequestServices.GetRequiredService<LicenseDbContext>();
            http.Response.OnStarting(() =>
            {
                trackedAtResponse = requestDb.ChangeTracker.Entries().Count();
                return Task.CompletedTask;
            });
            throw IbanIndexViolation();
        };
        var retried = Guid.NewGuid();
        var rejected = Guid.NewGuid();
        try
        {
            // İlk kayıt çarpar: parti taze okumayla bir kez daha uygulanır ve iner.
            violations = 1;
            var ok = await client.PostAsJsonAsync(url,
                new { customers = new[] { MakeSyncItem(retried, "tiktok", $"u-{Guid.NewGuid():N}") } });
            ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
            (await ok.Content.ReadFromJsonAsync<SyncResponse>())!.Synced.Should().Be(1);
            saves.Should().Be(2, "ilk kayıt çarptı, tek yeniden deneme indi");

            // Yeniden deneme de çarpar: 409, üçüncü deneme yok, izleyici boş.
            saves = 0;
            violations = 2;
            trackedAtResponse = null;
            var conflict = await client.PostAsJsonAsync(url,
                new { customers = new[] { MakeSyncItem(rejected, "tiktok", $"u-{Guid.NewGuid():N}") } });
            conflict.StatusCode.Should().Be(HttpStatusCode.Conflict, await conflict.Content.ReadAsStringAsync());
            (await conflict.Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be("sync-conflict");
            saves.Should().Be(2, "tek yeniden deneme hakkı");
            trackedAtResponse.Should().Be(0, "yarım uygulanmış parti izleyicide bırakılmaz");
        }
        finally
        {
            _factory.Hook.Reset();
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.LicenseId == licenseId).Select(p => p.Id).ToListAsync())
            .Should().Equal(new[] { retried }, "yeniden denenen parti bir kez yazıldı, reddedilen hiç");
    }
}
