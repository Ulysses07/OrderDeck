using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Licenses;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>rowversion yalnız gerçek SQL Server'da üretilir; InMemory'de
/// ChangeSeq hep 0. Canlı yayın sırasında ÇALIŞTIRILMAZ.</summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class WpfCustomerChangesFeedTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private RelationalApiFactory _factory = null!;

    public WpfCustomerChangesFeedTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new RelationalApiFactory(_cs);
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private sealed record Item(Guid Id, string Platform, string Username, Guid? MergedIntoId,
        DateTimeOffset? PurgedAt, string? City, string? Tckn, long ChangeSeq, bool CreatedByShopper,
        string? Notes = null, DateTimeOffset? NotesChangedAt = null, bool IsBlacklisted = false,
        DateTimeOffset? BlacklistChangedAt = null, DateTimeOffset? PhoneChangedAt = null);
    private sealed record Page(List<Item> Items, long NextAfterSeq, bool CursorReset);

    private async Task<(HttpClient Client, Guid LicenseId)> SetupAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        return (client, await AddLicenseAsync(customerId));
    }

    private async Task<Guid> AddLicenseAsync(Guid customerId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), LicenseKey = $"LDK-CHG-{Guid.NewGuid():N}", CustomerId = customerId,
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    private static async Task PushAsync(HttpClient client, Guid licenseId, object item)
        => (await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
                new { customers = new[] { item } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

    private static async Task<Page> GetPageAsync(HttpClient client, Guid licenseId, long afterSeq, int take = 100)
        => (await client.GetFromJsonAsync<Page>(
               $"/api/v1/licenses/{licenseId}/wpf-customers/changes?afterSeq={afterSeq}&take={take}"))!;

    [Fact]
    public async Task Gec_gelen_eski_tarihli_satir_da_akista_gorunur()
    {
        var (client, licenseId) = await SetupAsync();
        var first = Guid.NewGuid();
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { new { id = first, platform = "tiktok", username = "ilk", updatedAt = DateTimeOffset.UtcNow, format = 2 } } });

        var page1 = await client.GetFromJsonAsync<Page>($"/api/v1/licenses/{licenseId}/wpf-customers/changes?afterSeq=0&take=100");
        page1!.Items.Select(i => i.Id).Should().Contain(first);

        // İstemci saatine göre çok ESKİ bir satır, imleç ilerledikten sonra geliyor.
        var late = Guid.NewGuid();
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { new { id = late, platform = "tiktok", username = "gec", updatedAt = DateTimeOffset.UtcNow.AddYears(-1), format = 2 } } });

        var page2 = await client.GetFromJsonAsync<Page>($"/api/v1/licenses/{licenseId}/wpf-customers/changes?afterSeq={page1.NextAfterSeq}&take=100");
        page2!.Items.Select(i => i.Id).Should().Equal(late);
    }

    [Fact]
    public async Task Akis_TCKN_yi_duz_dondurur()
    {
        var (client, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var tc = TestTckn.NewValid();
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { new { id, platform = "tiktok", username = "akis-tckn", updatedAt = DateTimeOffset.UtcNow, format = 2, tckn = tc, tcknChangedAt = DateTimeOffset.UtcNow } } });

        var page = await client.GetFromJsonAsync<Page>($"/api/v1/licenses/{licenseId}/wpf-customers/changes?afterSeq=0&take=100");
        page!.Items.Single(i => i.Id == id).Tckn.Should().Be(tc);
    }

    /// <summary>
    /// A5c devralması gerçek SQL Server'da tek kayıtta iner ve akış onu taşır.
    /// Yeni asıl kayıt (W) EKLENİRKEN geçici satırın bakiye hareketi zorunlu
    /// yabancı anahtarıyla W'ye taşınır ve W'ye bakiye satırı açılır: ekleme
    /// sırası yanlış kurulsa kayıt FK ihlaliyle düşer, istemci aynı partiyi
    /// sonsuza kadar yeniden gönderirdi (InMemory yabancı anahtar denetlemez).
    /// Akışta geçici satır W'ye yönlendirme olarak görünür — öbür bilgisayarlar
    /// yerel satırlarını böyle taşır.
    /// </summary>
    [Fact]
    public async Task Devralma_gercek_veritabaninda_iner_ve_akista_gecici_satir_yonlendirme_olur()
    {
        var (client, licenseId) = await SetupAsync();
        var provisionalId = Guid.NewGuid();
        var transactionId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = provisionalId, LicenseId = licenseId, Platform = "tiktok", Username = "devralinan",
                FullName = "Shopper Beyanı", Phone = "+9055" + Random.Shared.Next(10_000_000, 99_999_999),
                CreatedByShopper = true, UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.CustomerBalances.Add(new CustomerBalance
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, WpfCustomerId = provisionalId,
                Balance = 30m, UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.CustomerBalanceTransactions.Add(new CustomerBalanceTransaction
            {
                Id = transactionId, LicenseId = licenseId, WpfCustomerId = provisionalId, Amount = 30m,
                Kind = "manual-adjustment", CreatedByCustomerId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var w = Guid.NewGuid();

        await PushAsync(client, licenseId, new
        {
            id = w, platform = "tiktok", username = "Devralinan", fullName = "Yayıncının Kaydı",
            updatedAt = DateTimeOffset.UtcNow, format = 2, fullNameChangedAt = DateTimeOffset.UtcNow,
        });

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.CustomerBalanceTransactions.AsNoTracking().SingleAsync(t => t.Id == transactionId))
                .WpfCustomerId.Should().Be(w);
            (await db.CustomerBalances.AsNoTracking()
                    .SingleAsync(b => b.LicenseId == licenseId && b.WpfCustomerId == w))
                .Balance.Should().Be(30m);
        }
        var page = await GetPageAsync(client, licenseId, afterSeq: 0);
        page.Items.Should().Contain(i => i.Id == provisionalId && i.MergedIntoId == w && !i.CreatedByShopper,
            "kopya akışta yalnız yönlendirmedir — köken bayrağı bile taşımaz");
        page.Items.Should().Contain(i => i.Id == w && i.MergedIntoId == null && !i.CreatedByShopper);
    }

    /// <summary>
    /// Kopya satırı akışta YALNIZ yönlendirmedir: Id, platform, kullanıcı adı,
    /// MergedIntoId, ChangeSeq. Öbür her alan ve damga boş — PurgedAt ve
    /// CreatedByShopper dahil. Kopyanın damgalı boşlarını bir istemci asla
    /// uygulamasın; silinmiş (belki geçici kökenli) bir kopya da kimliğin
    /// tamamını silen bir mezar taşı sanılmasın.
    /// </summary>
    [Fact]
    public async Task Silinmis_gecici_kokenli_kopya_akista_yalniz_yonlendirmedir()
    {
        var (client, licenseId) = await SetupAsync();
        var canonicalId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow.AddDays(-1);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = canonicalId, LicenseId = licenseId, Platform = "tiktok", Username = "asil", UpdatedAt = t,
            });
            var alias = new WpfCustomerProjection
            {
                Id = aliasId, LicenseId = licenseId, Platform = "tiktok", Username = "Asil",
                MergedIntoId = canonicalId, CreatedByShopper = true, UpdatedAt = t,
                PhoneChangedAt = t, Notes = "kopyadaki not", NotesChangedAt = t,
                IsBlacklisted = true, BlacklistReason = "kopyadaki sebep", BlacklistChangedAt = t,
            };
            alias.MarkPurged(t);
            db.WpfCustomerProjections.Add(alias);
            await db.SaveChangesAsync();
        }

        var page = await GetPageAsync(client, licenseId, afterSeq: 0);

        var item = page.Items.Should().ContainSingle(i => i.Id == aliasId).Which;
        item.MergedIntoId.Should().Be(canonicalId);
        item.Username.Should().Be("Asil");
        item.ChangeSeq.Should().BeGreaterThan(0);
        item.PurgedAt.Should().BeNull("kopyanın silinmişliği kimliğin mezar taşı değildir");
        item.CreatedByShopper.Should().BeFalse();
        item.PhoneChangedAt.Should().BeNull("kopyanın damgalı boşu istemciye inmez");
        item.Notes.Should().BeNull();
        item.NotesChangedAt.Should().BeNull();
        item.IsBlacklisted.Should().BeFalse();
        item.BlacklistChangedAt.Should().BeNull();
        item.City.Should().BeNull();
        item.Tckn.Should().BeNull();
    }

    /// <summary>
    /// Akış geçici kökeni (CreatedByShopper) taşır: PR-3 istemcisi Shopper'ın
    /// açtığı kaydı yayıncının müşterisi gibi indirmesin, kendini koruyabilsin
    /// (eski ingest beyanı sıradan müşteri olarak indiriyordu). Alan sona eklendi.
    /// </summary>
    [Fact]
    public async Task Akis_gecici_kokeni_tasir()
    {
        var (client, licenseId) = await SetupAsync();
        var provisionalId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = provisionalId, LicenseId = licenseId, Platform = "tiktok", Username = "shopper-acti",
                CreatedByShopper = true, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var broadcasterId = Guid.NewGuid();
        await PushAsync(client, licenseId,
            new { id = broadcasterId, platform = "tiktok", username = "yayinci-acti", updatedAt = DateTimeOffset.UtcNow, format = 2 });

        var page = await GetPageAsync(client, licenseId, afterSeq: 0);

        page.Items.Single(i => i.Id == provisionalId).CreatedByShopper.Should().BeTrue();
        page.Items.Single(i => i.Id == broadcasterId).CreatedByShopper.Should().BeFalse();
    }

    [Fact]
    public async Task Kopya_yonlendirme_olarak_akista_gorunur()
    {
        var (client, licenseId) = await SetupAsync();
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { new { id = a, platform = "tiktok", username = "ayse", updatedAt = DateTimeOffset.UtcNow, format = 2 } } });
        await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = new[] { new { id = b, platform = "tiktok", username = "Ayse", updatedAt = DateTimeOffset.UtcNow, format = 2 } } });

        var page = await client.GetFromJsonAsync<Page>($"/api/v1/licenses/{licenseId}/wpf-customers/changes?afterSeq=0&take=100");
        page!.Items.Should().Contain(i => i.Id == b && i.MergedIntoId == a);
    }

    /// <summary>
    /// Akış kopyaları görmek için sorgu filtresini kaldırıyor
    /// (IgnoreQueryFilters); lisans sınırı yalnız açık LicenseId koşulunda.
    /// Aynı yayıncının İKİNCİ lisansı sahiplik denetiminden geçer — onun aynı
    /// kullanıcı adlı satırı bile bu lisansın akışına sızmamalı. Başka
    /// yayıncının lisansı 404.
    /// </summary>
    [Fact]
    public async Task Akis_baska_lisansin_satirlarini_dondurmez()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await AddLicenseAsync(customerId);
        var siblingLicenseId = await AddLicenseAsync(customerId);
        var (otherClient, otherLicenseId) = await SetupAsync();

        var mine = Guid.NewGuid(); var sibling = Guid.NewGuid(); var theirs = Guid.NewGuid();
        await PushAsync(client, licenseId,
            new { id = mine, platform = "tiktok", username = "ayni-kisi", updatedAt = DateTimeOffset.UtcNow, format = 2 });
        await PushAsync(client, siblingLicenseId,
            new { id = sibling, platform = "tiktok", username = "ayni-kisi", updatedAt = DateTimeOffset.UtcNow, format = 2 });
        await PushAsync(otherClient, otherLicenseId,
            new { id = theirs, platform = "tiktok", username = "ayni-kisi", updatedAt = DateTimeOffset.UtcNow, format = 2 });

        (await GetPageAsync(client, licenseId, afterSeq: 0)).Items.Select(i => i.Id).Should().Equal(mine);

        (await client.GetAsync($"/api/v1/licenses/{otherLicenseId}/wpf-customers/changes?afterSeq=0"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// KVKK: silme, satırı ZATEN çekmiş bilgisayarlara da inmeli. Silme bir
    /// yazımdır, rowversion'ı ilerletir; satır imlecin ilerisinde PurgedAt
    /// dolu, kişisel alanları boş olarak yeniden görünür. Akış silineni
    /// eleseydi silme yayıncının diskinde kalırdı (eski since ucuyla aynı
    /// sözleşme).
    /// </summary>
    [Fact]
    public async Task Silinen_satir_imlecin_ilerisinde_PurgedAt_ile_yeniden_iner()
    {
        var (client, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await PushAsync(client, licenseId, new
        {
            id, platform = "tiktok", username = "silinecek", updatedAt = now, format = 2,
            city = "İzmir", addressChangedAt = now, tckn = TestTckn.NewValid(), tcknChangedAt = now,
        });
        var page1 = await GetPageAsync(client, licenseId, afterSeq: 0);
        page1.Items.Single(i => i.Id == id).City.Should().Be("İzmir");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var row = await db.WpfCustomerProjections.SingleAsync(p => p.Id == id);
            row.MarkPurged(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }

        var page2 = await GetPageAsync(client, licenseId, page1.NextAfterSeq);
        var purged = page2.Items.Should().ContainSingle(i => i.Id == id).Which;
        purged.PurgedAt.Should().NotBeNull("yerel kopyayı temizletecek tek işaret bu");
        purged.City.Should().BeNull();
        purged.Tckn.Should().BeNull();
        purged.Username.Should().Be("silinecek", "WPF eşleşmeyi (platform, kullanıcı adı) ile yapıyor");
    }

    /// <summary>
    /// Sayfalar rowversion sırasıyla, kayıpsız iner; imleç sayfanın son
    /// satırı. Boş sayfa imleci olduğu yerde bırakır — geri alsa istemci her
    /// turda her şeyi yeniden indirirdi.
    /// </summary>
    [Fact]
    public async Task Sayfalar_yazim_sirasiyla_kayipsiz_iner_bos_sayfa_imleci_korur()
    {
        var (client, licenseId) = await SetupAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            await PushAsync(client, licenseId,
                new { id, platform = "tiktok", username = $"sira{i}", updatedAt = DateTimeOffset.UtcNow, format = 2 });
        }

        var seen = new List<Guid>();
        var after = 0L;
        for (var i = 0; i < ids.Count; i++)
        {
            var page = await GetPageAsync(client, licenseId, after, take: 1);
            var item = page.Items.Should().ContainSingle().Which;
            page.NextAfterSeq.Should().Be(item.ChangeSeq).And.BeGreaterThan(after);
            page.CursorReset.Should().BeFalse("geçerli imleç sıfırlanmaz");
            seen.Add(item.Id);
            after = page.NextAfterSeq;
        }
        seen.Should().Equal(ids, "her gönderim kendi işleminde daha büyük bir rowversion alır");

        var empty = await GetPageAsync(client, licenseId, after, take: 1);
        empty.Items.Should().BeEmpty();
        empty.NextAfterSeq.Should().Be(after);
        empty.CursorReset.Should().BeFalse("boş sayfa imleci olduğu yerde bırakır, sıfırlamaz");
    }

    /// <summary>
    /// Geçersiz imleç: eksi değer ya da ufkun üstü. Normal işleyişte ikisi de
    /// olmaz — dönen imleç hep ufkun altında ve ufuk hiç gerilemiyor. Eksi
    /// long'un büyük-endian baytları her rowversion'dan BÜYÜK karşılaştırılır;
    /// ufkun üstündeki imleç ise veritabanı değişince (.bak geri yüklemesi
    /// rowversion sayacını geri sarar, bacpac/kopya hepsini yeniden üretir)
    /// doğar. İkisinde de her sayfa boş döner ve o bilgisayar haftalarca
    /// sessizce değişiklik alamaz. Sunucu imleci sıfırlar, baştan verir ve
    /// bunu açıkça söyler (istemci push imlecini de geri sarabilsin). Baştan
    /// yeniden indirme güvenli: damga kuralları yeniden uygulamayı etkisiz kılar.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gecersiz_imlec_sifirlanir_bastan_verilir_ve_bildirilir(bool aboveHorizon)
    {
        var (client, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        await PushAsync(client, licenseId,
            new { id, platform = "tiktok", username = "sifirlanan", updatedAt = DateTimeOffset.UtcNow, format = 2 });
        var fromStart = await GetPageAsync(client, licenseId, afterSeq: 0);
        fromStart.CursorReset.Should().BeFalse();
        var seq = fromStart.Items.Single(i => i.Id == id).ChangeSeq;
        // Ufkun çok üstü: bu veritabanında on milyon yazım olmadı.
        var invalid = aboveHorizon ? seq + 10_000_000 : -1;

        var page = await GetPageAsync(client, licenseId, invalid);

        page.CursorReset.Should().BeTrue();
        page.Items.Select(i => i.Id).Should().Equal(fromStart.Items.Select(i => i.Id), "baştan verilir");
        page.NextAfterSeq.Should().Be(fromStart.NextAfterSeq);
    }

    /// <summary>
    /// Ufuk: commit olmamış bir yazım daha KÜÇÜK bir rowversion almış olabilir.
    /// Ondan büyük, commit olmuş satır o işlem bitene kadar verilmez — verilse
    /// imleç onu geçer, uçuştaki satır commit olunca imlecin gerisinde kalıp
    /// hiç inmezdi.
    ///
    /// <para>MIN_ACTIVE_ROWVERSION() veritabanı geneli: rowversion kolonu olan
    /// HERHANGİ bir tabloya açık yazım ufku tutar. Uçuştaki yazım bu yüzden
    /// BarcodeCounters'a yapılıyor — projeksiyon satırına yapılsaydı okuyucu
    /// (kilitli READ COMMITTED) o satırın kilidinde commit'i bekler, test
    /// ufku değil kilidi sınardı.</para>
    /// </summary>
    [Fact]
    public async Task Ucustaki_yazimdan_sonra_commit_olan_satir_islem_bitene_kadar_verilmez()
    {
        var (client, licenseId) = await SetupAsync();
        await PushAsync(client, licenseId,
            new { id = Guid.NewGuid(), platform = "tiktok", username = "once", updatedAt = DateTimeOffset.UtcNow, format = 2 });
        var cursor = (await GetPageAsync(client, licenseId, afterSeq: 0)).NextAfterSeq;

        await using var conn = new SqlConnection(_cs);
        await conn.OpenAsync();
        await using var inFlight = conn.BeginTransaction();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = inFlight;
            cmd.CommandText = "INSERT INTO BarcodeCounters (LicenseId, Next) VALUES (@id, 1)";
            cmd.Parameters.AddWithValue("@id", Guid.NewGuid());
            await cmd.ExecuteNonQueryAsync();
        }

        var later = Guid.NewGuid();
        await PushAsync(client, licenseId,
            new { id = later, platform = "tiktok", username = "sonra", updatedAt = DateTimeOffset.UtcNow, format = 2 });

        var held = await GetPageAsync(client, licenseId, cursor);
        held.Items.Should().BeEmpty("açık işlemin rowversion'ı daha küçük; ufuk onun altında kalır");
        held.NextAfterSeq.Should().Be(cursor);

        await inFlight.CommitAsync();

        (await GetPageAsync(client, licenseId, cursor)).Items.Select(i => i.Id).Should().Equal(later);
    }

    // ── fatura bloğu (şirket adına fatura, spec 2026-12-23 §9) ──────────────────────────────────────────

    /// <summary>Akış kaydının fatura bloğu alanları, sunucunun kaydındaki adlarla (yansıma).</summary>
    private static List<PropertyInfo> InvoiceProperties() =>
        typeof(LicensesWpfCustomersPullController.WpfCustomerChangeItem).GetProperties()
            .Where(p => p.Name.StartsWith("Invoice", StringComparison.Ordinal)).ToList();

    /// <summary>Akıştaki satır, sunucunun kendi kaydına okunmuş: bütün alanları tipleriyle.</summary>
    private static async Task<LicensesWpfCustomersPullController.WpfCustomerChangeItem> FeedItemAsync(
        HttpClient client, Guid licenseId, Guid id)
        => (await client.GetFromJsonAsync<LicensesWpfCustomersPullController.WpfCustomerChangesPage>(
               $"/api/v1/licenses/{licenseId}/wpf-customers/changes?afterSeq=0&take=100"))!
            .Items.Single(i => i.Id == id);

    /// <summary>Milisaniyeye yuvarlanmış an: SQL Server ve JSON gidiş dönüşünde birebir karşılaştırılır.</summary>
    private static DateTimeOffset MsNow(TimeSpan offset)
        => DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.Add(offset).ToUnixTimeMilliseconds());

    /// <summary>
    /// Akış tam bloğun dokuz alanını taşır, vergi no çözülmüş (düz) gider — TCKN gibi. Ayrı fatura adresli, beyanı
    /// işaretli projeksiyon; vergi no sıfırla başlar (baştaki sıfır kaybolmaz). Yansıma: kayıttaki her fatura alanı dolu ve
    /// gönderilenle birebir.
    /// </summary>
    [Fact]
    public async Task Akis_tam_blogun_dokuz_alanini_vergi_nosu_duz_doner()
    {
        var (client, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var vkn = TestVkn.StartingWithZero();
        var at = MsNow(TimeSpan.Zero);
        await PushAsync(client, licenseId, new
        {
            id, platform = "instagram", username = "akis-fatura", updatedAt = at, format = 2,
            invoiceTitle = "Örnek Tekstil Ltd. Şti.", invoiceTaxNumber = vkn, invoiceTaxOffice = "Kadıköy",
            invoiceEInvoiceDeclared = true, invoiceAddressSameAsShipping = false,
            invoiceCity = "İzmir", invoiceDistrict = "Bornova", invoiceAddress = "Fatura Mah. 2. Sk. No 3",
            invoiceChangedAt = at,
        });
        var expected = new Dictionary<string, object>
        {
            ["InvoiceTitle"] = "Örnek Tekstil Ltd. Şti.",
            ["InvoiceTaxNumber"] = vkn,
            ["InvoiceTaxOffice"] = "Kadıköy",
            ["InvoiceEInvoiceDeclared"] = true,
            ["InvoiceAddressSameAsShipping"] = false,
            ["InvoiceCity"] = "İzmir",
            ["InvoiceDistrict"] = "Bornova",
            ["InvoiceAddress"] = "Fatura Mah. 2. Sk. No 3",
            ["InvoiceChangedAt"] = at,
        };

        var item = await FeedItemAsync(client, licenseId, id);

        var invoice = InvoiceProperties();
        invoice.Select(p => p.Name).Should().BeEquivalentTo(expected.Keys, "akışın fatura bloğu dokuz alan");
        foreach (var property in invoice)
            property.GetValue(item).Should().NotBeNull(property.Name).And.Be(expected[property.Name], property.Name);
    }

    /// <summary>
    /// Kopya satırı yalnız yönlendirmedir (<see cref="LicensesWpfCustomersPullController.WpfCustomerChangeItem.Redirect"/>):
    /// kopyada kalmış bir blok da dokuz alanıyla boş gider — bir istemci onu kimliğin bloğu sanmasın.
    /// </summary>
    [Fact]
    public async Task Kopya_yonlendirmesinde_fatura_alanlari_bos()
    {
        var (client, licenseId) = await SetupAsync();
        var canonicalId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var t = MsNow(TimeSpan.FromDays(-1));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<TcknProtector>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = canonicalId, LicenseId = licenseId, Platform = "instagram", Username = "fatura-asil", UpdatedAt = t,
            });
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = aliasId, LicenseId = licenseId, Platform = "instagram", Username = "Fatura-Asil",
                MergedIntoId = canonicalId, UpdatedAt = t,
                InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumberProtected = protector.Protect(TestVkn.NewValid()),
                InvoiceTaxOffice = "Kadıköy", InvoiceEInvoiceDeclared = true, InvoiceAddressSameAsShipping = false,
                InvoiceCity = "İzmir", InvoiceDistrict = "Bornova", InvoiceAddress = "Fatura Mah. 2. Sk. No 3",
                InvoiceChangedAt = t,
            });
            await db.SaveChangesAsync();
        }

        var item = await FeedItemAsync(client, licenseId, aliasId);

        item.MergedIntoId.Should().Be(canonicalId);
        foreach (var property in InvoiceProperties())
            property.GetValue(item).Should().BeNull($"kopya yalnız yönlendirmedir ({property.Name})");
    }

    /// <summary>
    /// Review Focus 5 — sunucu vergi nosunu çözemez (anahtar kaybı): akış o satırın bloğunu HİÇ göndermez, dokuz alan null
    /// (damga dahil). TCKN'den farkı bilinçli: vergi nosuz damgalı blok kaldırmadır, damgası eski ya da bloğu olmayan
    /// bilgisayar onu silme diye uygulardı. Satırın öbür birimleri aynen gider.
    /// </summary>
    [Fact]
    public async Task Cozulemeyen_vergi_nolu_blok_hic_gitmez_dokuz_alan_null()
    {
        var (client, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var t = MsNow(TimeSpan.FromDays(-1));
        var tckn = TestTckn.NewValid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<TcknProtector>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = licenseId, Platform = "instagram", Username = "cozulemeyen", UpdatedAt = t,
                FullName = "Örnek Müşteri", FullNameChangedAt = t,
                TcknProtected = protector.Protect(tckn), TcknChangedAt = t,
                Notes = "kapıda teslim", NotesChangedAt = t,
                // Şifreli görünen (CfDJ8 önekli) ama çözülemeyen yük: anahtar kaybı.
                InvoiceTitle = "Örnek Tekstil Ltd. Şti.", InvoiceTaxNumberProtected = $"CfDJ8{Guid.NewGuid():N}",
                InvoiceTaxOffice = "Kadıköy", InvoiceEInvoiceDeclared = true, InvoiceAddressSameAsShipping = true,
                InvoiceChangedAt = t,
            });
            await db.SaveChangesAsync();
        }

        var item = await FeedItemAsync(client, licenseId, id);

        foreach (var property in InvoiceProperties())
            property.GetValue(item).Should().BeNull($"çözülemeyen blok hiç gelmemiş gibi gider ({property.Name})");
        (item.FullName, item.FullNameChangedAt).Should().Be(("Örnek Müşteri", (DateTimeOffset?)t));
        (item.Tckn, item.TcknChangedAt).Should().Be((tckn, (DateTimeOffset?)t));
        (item.Notes, item.NotesChangedAt).Should().Be(("kapıda teslim", (DateTimeOffset?)t));
    }

    /// <summary>
    /// Review Focus 4 — kaldırılmış blok ("Şirket faturasını kaldır": sekiz değer boş, damga dolu) akışta DAMGASIYLA gider;
    /// öbür bilgisayarlar kaldırmayı ancak böyle uygular. Çözülemeyen bloktan farkı: vergi no kolonu boştur, şifreli değil —
    /// boş vergi no "çözülemedi" sayılıp blok düşürülseydi kaldırma hiçbir bilgisayara inmezdi.
    /// </summary>
    [Fact]
    public async Task Kaldirilmis_blok_akista_damgasiyla_gider_sekiz_alan_null()
    {
        var (client, licenseId) = await SetupAsync();
        var id = Guid.NewGuid();
        var t = MsNow(TimeSpan.FromDays(-1));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = licenseId, Platform = "instagram", Username = "kaldirilmis-blok", UpdatedAt = t,
                InvoiceChangedAt = t,
            });
            await db.SaveChangesAsync();
        }

        var item = await FeedItemAsync(client, licenseId, id);

        item.InvoiceChangedAt.Should().Be(t, "kaldırma damgasıyla gider");
        foreach (var property in InvoiceProperties().Where(p => p.Name != nameof(item.InvoiceChangedAt)))
            property.GetValue(item).Should().BeNull($"kaldırılmış blok boştur ({property.Name})");
    }
}
