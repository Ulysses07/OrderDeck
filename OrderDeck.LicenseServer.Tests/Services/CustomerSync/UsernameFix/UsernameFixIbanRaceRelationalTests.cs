using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin ikinci kaydı IBAN bağının tekil indeksine çarpar (bütün dal düzeltmesi W8A madde 2, w8 incelemesi R1-1)
/// gerçek SQL Server'da: birleştirici R'nin ikiz bağını okuduktan sonra, ikinci kayıttan önce banka yolu R'ye aynı IBAN'ı
/// öğretir (operatörün "Evet"i ya da gölge öğrenme; o yol müşteri kilidi almaz). T'nin bağını R'ye çeviren güncelleme
/// <c>(LicenseId, IbanHash, WpfCustomerId)</c> tekiline çarpar: yanıt 500 değil 409 <c>stale</c>, işlem geri alınır, hiçbir şey
/// yazılmaz. Aynı istekle yeniden deneme birleştiricinin ikiz kuralıyla geçer, tek bağ kalır. Rakip yazım düzeltmenin ikinci
/// kaydından hemen önce ayrı bağlamda koşar (<see cref="RaceSaveHook"/>, kanca ilk kayıtta kendini yeniden kurar). Kapatma
/// anahtarı açıktır. Testcontainers kullandığı için canlı yayın sırasında ÇALIŞTIRILMAZ. Kimlikler ve özetler üretilir,
/// telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixIbanRaceRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private UsernameFixRaceFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixIbanRaceRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new UsernameFixRaceFactory(_cs);
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Arada_R_ye_ogretilen_IBAN_bagina_carpan_ikinci_kayit_409_stale_yeniden_deneme_tek_bag()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var hash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var wrongBond = Guid.NewGuid();
        await kit.Sales.WithDbAsync(db =>
        {
            db.CustomerIbanMemories.Add(Bond(wrongBond, wrong.Id, hash));
            return Task.CompletedTask;
        });
        var body = await kit.FixBodyAsync(wrong, real);
        var (firstWritesReal, secondMovesBond, taught) = (false, false, false);
        _factory.Hook.Once(first =>
        {
            firstWritesReal = Writes(first, real.Id) && !Writes(first, wrong.Id);
            _factory.Hook.Once(async second =>
            {
                secondMovesBond = second.ChangeTracker.Entries<CustomerIbanMemory>().Any(e =>
                    e.State == EntityState.Modified && e.Entity.Id == wrongBond && e.Entity.WpfCustomerId == real.Id);
                await using var bank = NewDb();
                bank.CustomerIbanMemories.Add(Bond(Guid.NewGuid(), real.Id, hash));
                await bank.SaveChangesAsync();
                taught = true;
            });
            return Task.CompletedTask;
        });

        HttpStatusCode status;
        string raw;
        try
        {
            using var resp = await kit.PostFixAsync(wrong.Id, body);
            (status, raw) = (resp.StatusCode, await resp.Content.ReadAsStringAsync());
        }
        catch (Exception e)
        {
            // TestServer işlenmemiş istisnayı istemciye fırlatır; prod'da 500.
            (status, raw) = (HttpStatusCode.InternalServerError, e.GetBaseException().GetType().Name);
        }

        (firstWritesReal, secondMovesBond, taught).Should().Be((true, true, true),
            "kanca R'yi yazan ilk kayıtta kuruldu; T'nin bağını R'ye çeviren ikinci kayıttan hemen önce R'ye aynı IBAN öğretildi");
        status.Should().Be(HttpStatusCode.Conflict, raw);
        JsonDocument.Parse(raw).RootElement.GetProperty("title").GetString()
            .Should().Be("stale", "R'ye arada öğretilen bağ: bilgi değişti (spec §16)");
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull("işlem geri alındı");
        (await kit.ReloadAsync(real)).Phone.Should().BeNull("R'nin ilk kaydı da geri alındı");
        (await BondOwnersAsync(hash)).Should().BeEquivalentTo(new[] { wrong.Id, real.Id },
            "T'nin bağı yerinde, öğretilen bağ R'de; düzeltme hiçbir şey yazmadı");
        var traces = await kit.Sales.ReadDbAsync(async db => new
        {
            Aliases = await db.CustomerUsernameAliases.CountAsync(a => a.LicenseId == kit.LicenseId),
            Records = await db.CustomerUsernameFixRecords.CountAsync(r => r.LicenseId == kit.LicenseId),
            Audits = await db.AuditLogs.CountAsync(a => a.AdminId == kit.TenantId
                && a.EventType == AuditEvents.CustomerUsernameFix),
        });
        traces.Should().BeEquivalentTo(new { Aliases = 0, Records = 0, Audits = 0 }, "409 hiçbir iz bırakmaz");

        using var retry = await kit.PostFixAsync(wrong.Id, body);

        retry.StatusCode.Should().Be(HttpStatusCode.OK, await retry.Content.ReadAsStringAsync());
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id);
        (await BondOwnersAsync(hash)).Should().Equal([real.Id], "yeniden denemede birleştirici ikizi görür: R'de tek bağ");
    }

    /// <summary>Kitin lisansında bir IBAN bağı (insan onayından öğrenilmiş).</summary>
    private CustomerIbanMemory Bond(Guid id, Guid customer, string hash) => new()
    {
        Id = id, LicenseId = _kit.LicenseId, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR**",
        LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
    };

    /// <summary>Kaydedilmekte olan bağlam bu satırı yazıyor mu (izlenen değişiklik).</summary>
    private static bool Writes(DbContext saving, Guid customerId) =>
        saving.ChangeTracker.Entries<WpfCustomerProjection>()
            .Any(e => e.State == EntityState.Modified && e.Entity.Id == customerId);

    /// <summary>Verilen özetin IBAN bağlarının müşterileri.</summary>
    private Task<List<Guid>> BondOwnersAsync(string hash) =>
        _kit.Sales.ReadDbAsync(db => db.CustomerIbanMemories.AsNoTracking()
            .Where(m => m.LicenseId == _kit.LicenseId && m.IbanHash == hash)
            .Select(m => m.WpfCustomerId)
            .ToListAsync());

    private LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_cs).Options);
}
