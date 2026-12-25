using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Returns;

/// <summary>
/// İade kişi kapsamında (birleşik müşteri spec'i 2026-12-21 §6, §7.3; plan Görev 4). Kişi: aynı <c>GroupId</c>'yi taşıyan
/// asıl kayıtlar. Arama kişi başına tek satır (temsil satırı) döner; silinmiş aday indirgemeden önce elenir. Seçenekler
/// kişinin bütün hesaplarının kargolanmış siparişleridir (gruplu kişide silinmiş üyeninkiler dahil, A3). Kayıt karışık
/// hesaplı paketi kabul eder; paketin çapası, alacağı ve değişim notları temsil satırına yazılır (A4). Kişide canlı üye
/// yoksa iade yoktur.
///
/// <para>Vakalar iki kez koşar: InMemory (<see cref="ReturnPersonScopeTests"/>) ve gerçek SQL Server
/// (<see cref="ReturnPersonScopeRelationalTests"/>; sorguların çevirisi ve tek işlem). Kilit vakaları yalnız SQL'de.
/// Kişisel veri yok: kimlikler, kullanıcı adları ve telefonlar üretilir.</para>
/// </summary>
public abstract class ReturnPersonScopeCases
{
    protected const decimal Price = 1000m;
    protected const decimal Fee = 150m;

    protected abstract ApiFactory Factory { get; }

    protected static string N(Guid id) => id.ToString("N");

    // ── Arama ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Telefonla_arama_kisiyi_tek_satir_temsil_Id_siyle_doner()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var national = TestPhone.NewNational();
        var a = await MemberAsync(kit, g, phone: "+90" + national);
        var b = await MemberAsync(kit, g);
        await ShippedSaleAsync(kit, b);

        foreach (var query in new[] { "0" + national, await UsernameAsync(kit, b), await UsernameAsync(kit, a) })
        {
            var hits = await SearchAsync(kit, query);
            hits.Should().ContainSingle("kişi başına tek satır");
            hits[0].CustomerId.Should().Be(a, "satırın kimliği kişinin temsil satırı");
            hits[0].Username.Should().Be(await UsernameAsync(kit, a), "ad temsil satırından");
            hits[0].MemberCount.Should().Be(2);
        }
    }

    [Fact]
    public async Task Silinmis_uyenin_kullanici_adiyla_arama_kisiyi_dondurmez()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g);
        var b = await MemberAsync(kit, g, purged: true);
        await ShippedSaleAsync(kit, b);

        (await SearchAsync(kit, await UsernameAsync(kit, b))).Should().BeEmpty(
            "silinmiş hesabın tutulan kullanıcı adı canlı kişiyi bulmaz (KVKK)");
        (await SearchAsync(kit, await UsernameAsync(kit, a))).Should().ContainSingle()
            .Which.CustomerId.Should().Be(a);
    }

    [Fact]
    public async Task Tek_hesapli_kiside_uye_sayisi_ve_tanitici_yok()
    {
        var kit = await NewKitAsync();
        var a = await MemberAsync(kit, null);
        await ShippedSaleAsync(kit, a);

        var hit = (await SearchAsync(kit, await UsernameAsync(kit, a))).Should().ContainSingle().Subject;
        hit.CustomerId.Should().Be(a);
        hit.MemberCount.Should().BeNull("tel biçimi bugünkü gibi");
        var options = await OptionsAsync(kit, a);
        options.Orders.Should().ContainSingle().Which.Handle.Should().BeNull();
    }

    // ── Seçenekler ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_dan_acilan_secenekler_B_nin_kargolanmis_siparislerini_listeler()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g, phone: TestPhone.NewE164());
        var b = await MemberAsync(kit, g);
        var sales = new[] { await ShippedSaleAsync(kit, b), await ShippedSaleAsync(kit, b), await ShippedSaleAsync(kit, b) };
        var handleOfB = await HandleOf(kit, b);
        handleOfB.Should().Be(await UsernameAsync(kit, b));

        foreach (var opened in new[] { a, b })
        {
            var options = await OptionsAsync(kit, opened);
            options.CustomerId.Should().Be(a, "kişiyi temsil satırı tanıtır");
            options.Orders.Select(o => o.OrderId).Should().BeEquivalentTo(sales.Select(o => o.Id));
            options.Orders.Should().OnlyContain(o => o.Handle == handleOfB, "satır hesabın tanıtıcısını taşır");
        }
    }

    [Fact]
    public async Task Degisim_notlari_kisinin_butun_hesaplarindan_okunur()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g, phone: TestPhone.NewE164());
        var b = await MemberAsync(kit, g);
        var other = await MemberAsync(kit, null);
        var noteOfB = await NoteAsync(kit, b);
        await NoteAsync(kit, other);

        var page = await PendingExchangesAsync(kit, a);
        page.Items.Select(i => i.Id).Should().Equal(noteOfB);
    }

    // ── Kayıt ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Kayit_B_nin_siparisini_temsil_satiri_A_ya_capalar()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g, phone: TestPhone.NewE164());
        var b = await MemberAsync(kit, g);
        var sale = await ShippedSaleAsync(kit, b);

        var saved = await SaveAsync(kit, Request(kit, a, Line(sale, ReturnKind.Refund)));

        var batch = await BatchAsync(kit, saved.BatchId);
        batch.WpfCustomerId.Should().Be(a);
        (await CreditsAsync(kit, a)).Should().Equal(Price - Fee);
        (await CreditsAsync(kit, b)).Should().BeEmpty();
        (await BalanceAsync(kit, a)).Should().Be(Price - Fee);
        (await BalanceAsync(kit, b)).Should().Be(0m, "öbür üyeye para yazılmaz");
    }

    [Fact]
    public async Task Iki_hesabin_siparisi_tek_pakette_kabul_edilir_alacak_temsil_satirina()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g, phone: TestPhone.NewE164());
        var b = await MemberAsync(kit, g);
        var (product, source, target) = await CatalogAsync(kit);
        var ofA = await ShippedSaleAsync(kit, a, o =>
        {
            o.ProductId = product;
            o.ProductVariantId = source;
        });
        await kit.SeedSaleMovementAsync(ofA);
        var ofB = await ShippedSaleAsync(kit, b);

        var saved = await SaveAsync(kit, Request(kit, a,
            Line(ofA, ReturnKind.Exchange, target: target), Line(ofB, ReturnKind.Refund)));

        saved.Totals.Should().Be(new ReturnTotals(2 * Price, Fee, 2 * Price - Fee));
        (await kit.ReadDbAsync(db => db.ReturnBatches.CountAsync(x => x.LicenseId == kit.LicenseId)))
            .Should().Be(1, "karışık paket tek kayıt");
        (await BatchAsync(kit, saved.BatchId)).WpfCustomerId.Should().Be(a);
        (await CreditsAsync(kit, a)).Should().Equal(2 * Price - Fee);
        (await CreditsAsync(kit, b)).Should().BeEmpty();
        var notes = await kit.ReadDbAsync(db => db.PendingExchanges.AsNoTracking()
            .Where(p => p.LicenseId == kit.LicenseId).ToListAsync());
        notes.Should().ContainSingle().Which.WpfCustomerId.Should().Be(a);
        (await kit.OrderAsync(ofA.Id)).ReturnBatchId.Should().Be(saved.BatchId);
        (await kit.OrderAsync(ofB.Id)).ReturnBatchId.Should().Be(saved.BatchId);
    }

    [Fact]
    public async Task B_den_acilan_kayitta_da_capa_temsil_satiridir()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g, phone: TestPhone.NewE164());
        var b = await MemberAsync(kit, g);
        var ofA = await ShippedSaleAsync(kit, a);

        var saved = await SaveAsync(kit, Request(kit, b, Line(ofA, ReturnKind.Refund)));

        (await BatchAsync(kit, saved.BatchId)).WpfCustomerId.Should().Be(a);
        (await CreditsAsync(kit, b)).Should().BeEmpty();
    }

    [Fact]
    public async Task Ayir_sonrasi_alacak_temsil_satirinda_kalir()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g, phone: TestPhone.NewE164());
        var b = await MemberAsync(kit, g);
        var ofB = await ShippedSaleAsync(kit, b);

        await SaveAsync(kit, Request(kit, b, Line(ofB, ReturnKind.Refund)));
        (await BalanceAsync(kit, a)).Should().Be(Price - Fee);
        (await BalanceAsync(kit, b)).Should().Be(0m);

        await kit.WithDbAsync(async db =>
            (await db.WpfCustomerProjections.SingleAsync(p => p.LicenseId == kit.LicenseId && p.Id == b)).GroupId = null);

        (await BalanceAsync(kit, a)).Should().Be(Price - Fee, "A4: birleşikken yazılan alacak temsil satırında kalır");
        (await BalanceAsync(kit, b)).Should().Be(0m);
    }

    [Fact]
    public async Task Gruplu_kiside_silinmis_uyenin_kargolanmis_siparisi_secenektir_alacak_canli_temsile()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g);
        var b = await MemberAsync(kit, g, phone: TestPhone.NewE164(), purged: true);
        var ofB = await ShippedSaleAsync(kit, b);
        var ofA = await ShippedSaleAsync(kit, a);

        var options = await OptionsAsync(kit, a);
        options.CustomerId.Should().Be(a, "canlı üye varken temsil satırı canlıdır");
        options.Orders.Select(o => o.OrderId).Should().BeEquivalentTo([ofA.Id, ofB.Id]);
        options.Orders.Single(o => o.OrderId == ofB.Id).Handle.Should().Be(CustomerIdentity.PurgedText);
        options.Orders.Single(o => o.OrderId == ofA.Id).Handle.Should().Be(await HandleOf(kit, a));

        var saved = await SaveAsync(kit, Request(kit, a, Line(ofB, ReturnKind.Refund)));
        (await BatchAsync(kit, saved.BatchId)).WpfCustomerId.Should().Be(a);
        (await CreditsAsync(kit, b)).Should().BeEmpty("silinmiş satıra para yazılmaz");
        (await BalanceAsync(kit, a)).Should().Be(Price - Fee);
    }

    [Fact]
    public async Task Kiside_canli_uye_yoksa_secenekler_bos_kayit_reddedilir()
    {
        var kit = await NewKitAsync();

        // Tek üyeli silinmiş kişi: bugünkü gibi.
        var lone = await MemberAsync(kit, null, purged: true);
        var ofLone = await ShippedSaleAsync(kit, lone);
        // Bütün üyeleri silinmiş grup.
        var g = NewGroup();
        var x = await MemberAsync(kit, g, purged: true);
        var y = await MemberAsync(kit, g, purged: true);
        var ofY = await ShippedSaleAsync(kit, y);

        foreach (var (opened, sale) in new[] { (lone, ofLone), (x, ofY), (y, ofY) })
        {
            var options = await OptionsAsync(kit, opened);
            options.Orders.Should().BeEmpty();
            options.CustomerId.Should().BeNull();
            var act = () => SaveAsync(kit, Request(kit, opened, Line(sale, ReturnKind.Refund)));
            await act.Should().ThrowAsync<KeyNotFoundException>();
        }
        (await kit.ReadDbAsync(db => db.ReturnBatches.CountAsync(b => b.LicenseId == kit.LicenseId))).Should().Be(0);
    }

    [Fact]
    public async Task Kisinin_disindaki_siparis_reddedilir()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g, phone: TestPhone.NewE164());
        await MemberAsync(kit, g);
        var stranger = await MemberAsync(kit, NewGroup());
        var foreign = await ShippedSaleAsync(kit, stranger);

        var act = () => SaveAsync(kit, Request(kit, a, Line(foreign, ReturnKind.Refund)));
        (await act.Should().ThrowAsync<KeyNotFoundException>()).Which.Message.Should().Be("Sipariş bu müşterinin değil.");
    }

    // ── Kurulum ───────────────────────────────────────────────────────────────

    protected static string NewGroup() => $"g{Guid.NewGuid():N}";

    /// <summary>Lisans (Mod Off, iade kuralı açık) ve kimliği doğrulanmış sahibi.</summary>
    protected async Task<Kit> NewKitAsync()
    {
        var kit = await Kit.CreateAsync(Factory, SalesSyncMode.Off);
        await kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt =
            DateTimeOffset.UtcNow.AddHours(-1));
        return kit;
    }

    /// <summary>Bir müşteri satırı (asıl kayıt); kullanıcı adı üretilir.</summary>
    protected static async Task<Guid> MemberAsync(Kit kit, string? group, string? phone = null, bool purged = false)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = kit.LicenseId, Platform = "instagram", Username = $"u{Guid.NewGuid():N}",
                GroupId = group, Phone = phone, UpdatedAt = now, PurgedAt = purged ? now.AddMinutes(-5) : null,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    protected static Task<string> UsernameAsync(Kit kit, Guid member) =>
        kit.ReadDbAsync(db => db.WpfCustomerProjections.AsNoTracking()
            .Where(p => p.LicenseId == kit.LicenseId && p.Id == member).Select(p => p.Username).SingleAsync());

    /// <summary>Üyenin panelde gösterilen tanıtıcısı (<see cref="CustomerIdentity.HandleOf"/>).</summary>
    protected static Task<string?> HandleOf(Kit kit, Guid member) =>
        kit.ReadDbAsync(async db =>
        {
            var p = await db.WpfCustomerProjections.AsNoTracking()
                .SingleAsync(x => x.LicenseId == kit.LicenseId && x.Id == member);
            return CustomerIdentity.HandleOf(p.Platform, p.Username, null, p.DisplayName, p.FullName);
        });

    /// <summary>Üyenin kargolanmış dosyasında 1000 ₺'lik ürünsüz satış.</summary>
    protected static async Task<Order> ShippedSaleAsync(Kit kit, Guid member, Action<Order>? shape = null)
    {
        var shipment = await kit.SeedShipmentAsync(N(member), ShipmentStatus.Shipped, Price, false);
        return await kit.SeedOrderAsync(null, o =>
        {
            o.CustomerId = N(member);
            o.ShipmentId = shipment.Id;
            o.ShipmentSetAt = Kit.StartedAt.AddHours(3);
            o.Price = Price;
            shape?.Invoke(o);
        });
    }

    /// <summary>"Beden" (izleyici) eksenli ürün, M (kaynak) ve L (hedef) varyantları.</summary>
    protected static async Task<(Guid Product, Guid Source, Guid Target)> CatalogAsync(Kit kit)
    {
        var (product, source) = await kit.SeedVariantAsync();
        var target = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            db.ProductVariants.Add(new ProductVariant
            {
                Id = target, LicenseId = kit.LicenseId, ProductId = product, Axis1Value = "L",
                Barcode = Guid.NewGuid().ToString("N"), CreatedAt = Kit.StartedAt, UpdatedAt = Kit.StartedAt,
            });
            return Task.CompletedTask;
        });
        return (product, source, target);
    }

    /// <summary>Üyenin açık değişim notu (kaynak siparişiyle).</summary>
    protected static async Task<Guid> NoteAsync(Kit kit, Guid member)
    {
        var source = await ShippedSaleAsync(kit, member);
        var id = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            var batch = new ReturnBatch
            {
                LicenseId = kit.LicenseId, Id = Guid.NewGuid(), WpfCustomerId = member, CreatedAt = DateTimeOffset.UtcNow,
            };
            db.ReturnBatches.Add(batch);
            db.PendingExchanges.Add(new PendingExchange
            {
                LicenseId = kit.LicenseId, Id = id, BatchId = batch.Id, SourceOrderId = source.Id, WpfCustomerId = member,
                ProductId = Guid.NewGuid(), ProductVariantId = Guid.NewGuid(), Size = "L", CreatedAt = batch.CreatedAt,
                Status = PendingExchangeStatus.Open,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    protected static ReturnLineRequest Line(Order order, ReturnKind kind, Guid? target = null) =>
        new(order.Id, order.SyncVersion, kind, null, target);

    protected static SaveReturnRequest Request(Kit kit, Guid customer, params ReturnLineRequest[] lines) =>
        new(Guid.NewGuid(), customer, lines, OurFault: false, ShippingFee: Fee, SettingsVersion: 0);

    protected async Task<IReadOnlyList<ReturnCustomerDto>> SearchAsync(Kit kit, string query)
    {
        using var scope = Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReturnQueries>()
            .SearchCustomersAsync(kit.LicenseId, query, CancellationToken.None);
    }

    protected async Task<ReturnOptionsDto> OptionsAsync(Kit kit, Guid customer)
    {
        using var scope = Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReturnQueries>()
            .OptionsAsync(kit.LicenseId, customer, CancellationToken.None);
    }

    protected async Task<PendingExchangePage> PendingExchangesAsync(Kit kit, Guid customer)
    {
        using var scope = Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReturnQueries>()
            .PendingExchangesAsync(kit.LicenseId, customer, null, null, ReturnQueries.DefaultExchangePage,
                CancellationToken.None);
    }

    /// <summary>Servis kendi kapsamında (ayrı bağlam).</summary>
    protected async Task<ReturnResultDto> SaveAsync(Kit kit, SaveReturnRequest request)
    {
        using var scope = Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReturnService>()
            .SaveAsync(kit.LicenseId, kit.CustomerId, null, request, CancellationToken.None);
    }

    protected static Task<ReturnBatch> BatchAsync(Kit kit, Guid id) =>
        kit.ReadDbAsync(db => db.ReturnBatches.AsNoTracking().SingleAsync(b => b.LicenseId == kit.LicenseId && b.Id == id));

    /// <summary>Satırın alacak hareketlerinin tutarları.</summary>
    protected static Task<List<decimal>> CreditsAsync(Kit kit, Guid row) =>
        kit.ReadDbAsync(db => db.CustomerBalanceTransactions.AsNoTracking()
            .Where(t => t.LicenseId == kit.LicenseId && t.WpfCustomerId == row).Select(t => t.Amount).ToListAsync());

    /// <summary>Satırın bakiyesi; satır yoksa 0.</summary>
    protected static Task<decimal> BalanceAsync(Kit kit, Guid row) =>
        kit.ReadDbAsync(async db => (await db.CustomerBalances.AsNoTracking()
            .Where(b => b.LicenseId == kit.LicenseId && b.WpfCustomerId == row).Select(b => (decimal?)b.Balance)
            .SingleOrDefaultAsync()) ?? 0m);
}

/// <summary>Kişi kapsamlı iade, InMemory.</summary>
public sealed class ReturnPersonScopeTests : ReturnPersonScopeCases, IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public ReturnPersonScopeTests(ApiFactory factory) => _factory = factory;

    protected override ApiFactory Factory => _factory;
}

/// <summary>
/// Kişi kapsamlı iade, gerçek SQL Server: vakaların çevirisi ve tek işlem, artı kilit vakaları. Kilit kuralı (spec
/// §7.1, §7.3): kişinin kilitleri tek <c>LockCustomersAsync</c> çağrısında alınır (ön okumanın müşterileri ∪ eylem
/// üyeleri); kilit altında kişi yeniden okunur, üyelik ya da temsil satırı değiştiyse <c>return-stale</c>.
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ReturnPersonScopeRelationalTests : ReturnPersonScopeCases, IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private string _connection = null!;
    private LockedReadFactory _factory = null!;

    public ReturnPersonScopeRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    protected override ApiFactory Factory => _factory;

    public async Task InitializeAsync()
    {
        _connection = await _sql.CreateDatabaseAsync();
        _factory = new LockedReadFactory(_connection);
    }

    public Task DisposeAsync()
    {
        _factory.LockedRead.Disarm();
        _factory.Saves.Disarm();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Kilit_altinda_uyelik_degisirse_stale()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g, phone: TestPhone.NewE164());
        var b = await MemberAsync(kit, g);
        var ofB = await ShippedSaleAsync(kit, b);

        // Ön okuma ile kilitli okuma arasında Ayır: B gruptan çıkar.
        _factory.LockedRead.Once(_ => kit.WithDbAsync(async db =>
            (await db.WpfCustomerProjections.SingleAsync(p => p.LicenseId == kit.LicenseId && p.Id == b)).GroupId = null));

        var act = () => SaveAsync(kit, Request(kit, a, Line(ofB, ReturnKind.Refund)));
        (await act.Should().ThrowAsync<ReturnConflictException>()).Which.Code.Should().Be(ReturnService.CodeStale);
        _factory.LockedRead.Fired.Should().BeTrue("kanca kilitli okumada tetiklendi");
        (await kit.ReadDbAsync(db => db.ReturnBatches.CountAsync(x => x.LicenseId == kit.LicenseId))).Should().Be(0);
        (await kit.OrderAsync(ofB.Id)).ReturnBatchId.Should().BeNull();
    }

    [Fact]
    public async Task Kilitler_tek_cagride_alinir()
    {
        var kit = await NewKitAsync();
        var g = NewGroup();
        var a = await MemberAsync(kit, g, phone: TestPhone.NewE164());
        var b = await MemberAsync(kit, g);
        var c = await MemberAsync(kit, g, purged: true);
        var ofB = await ShippedSaleAsync(kit, b);
        var expected = new[] { a, b, c }
            .Select(m => SalesCommandLock.ShipmentResource(kit.LicenseId, N(m)))
            .ToList();

        // Kilitli okumada: kişinin bütün üyelerinin kargo kilitleri tutuluyor (başka bağlantı alamıyor) ve oturumun kargo
        // kilitleri sayılır. Kayıtta (SaveChanges) aynı sayım: kilitli okumadan sonra ikinci bir kilit çağrısı yok.
        ShipLocks? atLockedRead = null, atSave = null;
        var heldByOthers = new List<string>();
        _factory.LockedRead.Once(async command =>
        {
            atLockedRead = await ShipLocksAsync(((SqlConnection)command.Connection!).ServerProcessId);
            foreach (var resource in expected)
                if (!await CanAcquireAsync(resource)) heldByOthers.Add(resource);
        });
        _factory.Saves.Once(async context =>
            atSave = await ShipLocksAsync(((SqlConnection)context.Database.GetDbConnection()).ServerProcessId));

        var saved = await SaveAsync(kit, Request(kit, a, Line(ofB, ReturnKind.Refund)));

        saved.Totals.Credit.Should().Be(Price - Fee);
        heldByOthers.Should().BeEquivalentTo(expected, "eylem üyelerinin hepsi (silinmiş dahil) kilitli okumadan önce kilitli");
        atLockedRead.Should().NotBeNull();
        atLockedRead!.Count.Should().Be(expected.Count, "ön okumanın müşterisi (B) eylem üyelerinin içinde; başka kilit yok");
        atSave.Should().Be(atLockedRead, "kilitli okumadan sonra ikinci kargo kilidi çağrısı yok");
    }

    /// <summary>Oturumun tuttuğu kargo kilitleri (<c>ship:</c> önekli uygulama kilitleri): sayısı ve istek sayılarının
    /// toplamı (aynı kilidin yeniden istenmesi toplamı artırır).</summary>
    private sealed record ShipLocks(int Count, int References);

    private async Task<ShipLocks> ShipLocksAsync(int sessionId)
    {
        await using var connection = new SqlConnection(_connection);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), COALESCE(SUM(request_reference_count), 0)
            FROM sys.dm_tran_locks
            WHERE request_session_id = @session AND resource_type = 'APPLICATION'
              AND CHARINDEX('[ship:', resource_description) > 0;
            """;
        command.Parameters.AddWithValue("@session", sessionId);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new ShipLocks(reader.GetInt32(0), reader.GetInt32(1));
    }

    /// <summary>Kaynak başka bir bağlantıdan hemen (beklemeden) alınabiliyor mu; alınırsa geri bırakılır.</summary>
    private async Task<bool> CanAcquireAsync(string resource)
    {
        await using var connection = new SqlConnection(_connection);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @result;
            """;
        command.Parameters.AddWithValue("@resource", resource);
        var result = (int)(await command.ExecuteScalarAsync())!;
        await transaction.RollbackAsync();
        return result >= 0;
    }

    private sealed class LockedReadFactory(string connection) : RelationalApiFactory(connection)
    {
        /// <summary>Ön okuma ile kişinin kilit altındaki okuması arasındaki pencere.</summary>
        public HoldLockReadHook LockedRead { get; } = new();
        public SaveHook Saves { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) =>
            opt.AddInterceptors(LockedRead, Saves);
    }

    /// <summary>Bir sonraki <c>SaveChanges</c>'ten hemen önce bir kez eylem; kaydedilen bağlamı görür.</summary>
    private sealed class SaveHook : SaveChangesInterceptor
    {
        private Func<DbContext, Task>? _action;
        private int _running;

        public void Once(Func<DbContext, Task> action) => Volatile.Write(ref _action, action);

        public void Disarm() => Volatile.Write(ref _action, null);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return result;
            try
            {
                if (Interlocked.Exchange(ref _action, null) is { } action) await action(eventData.Context!);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
            return result;
        }
    }
}
