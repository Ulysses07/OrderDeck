using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Licenses;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.PersonBalanceTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Returns;

/// <summary>
/// G24: iade alacağı mevcut bakiyeye tek hareketle eklenir (iade planı 2026-12-16 G24, tasarım §3.3). Örnek ürün
/// 1000 ₺, dönüş ücreti 150 ₺. Yazıcı kaydetmez; testler G28'in tek SQL işlemini taklit eder: işlem açılır, paket
/// izleyiciye eklenir, <see cref="ReturnBalanceWriter.StageAsync"/> çağrılır, tek <c>SaveChanges</c> ve commit.
/// Dönen toplam panelin bakiye kartının (GET) gösterdiği toplamla karşılaştırılır; hareketin biçimi kartın kendi iade
/// uçlarının yazdığıyla.
///
/// <para>Neden gerçek SQL Server: jeton çakışması, tekil bakiye satırı yarışı ve işlemin bütünüyle geri alınması
/// InMemory'de görünmez. Yarışlar sırayla kurulur (kayıttan önce ya da belirli bir okumadan önce commit eden rakip),
/// zamanlamayla değil. Kişisel veri yok: kullanıcı adları, grup numaraları ve açıklamalar üretilir.</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ReturnBalanceWriterTests : IAsyncLifetime
{
    /// <summary>Hata müşteride: 1000 − 150 = 850.</summary>
    private static readonly ReturnTotals Net = new(1000m, 150m, 850m);

    /// <summary>Hata bizde: kesinti yok, 1000.</summary>
    private static readonly ReturnTotals Full = new(1000m, 0m, 1000m);

    /// <summary>Alacaksız paket (iptalli ya da parası verilmeyen hasarlı teslim).</summary>
    private static readonly ReturnTotals NoCredit = new(0m, 0m, 0m);

    private readonly SqlServerContainerFixture _sql;
    private PersonBalanceRelationalApiFactory _factory = null!;

    public ReturnBalanceWriterTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync() =>
        _factory = new PersonBalanceRelationalApiFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _factory.Queries.Disarm();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task IadeVeNot_TekAlacak_KartlaAyniToplam()
    {
        // ── Satır kipi ─────────────────────────────────────────────────────────
        var kit = await Kit.CreateAsync(_factory);
        var group = Kit.NewGroup();
        var a = await kit.MemberAsync(group, balanceRow: false);
        var b = await kit.MemberAsync(group, 300m);
        var bRow = await kit.BalanceRowAsync(b);

        // Kartın kendi uçları, aynı tutarlarla ayrı müşterilerde: hareketin biçimi bunlarla aynı olmalı.
        var netCard = await kit.MemberAsync(null, balanceRow: false);
        var fullCard = await kit.MemberAsync(null, balanceRow: false);
        (await kit.SendAsync(HttpMethod.Post, $"/api/panel/customers/{netCard}/balance/refund-net",
            new { originalAmount = 1000m, shippingDeducted = 150m, reason = (string?)null }, userAgent: null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await kit.PanelRefundAsync(fullCard, 1000m)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 1000 − 150: tek refund-net, +850; bakiye satırı yoksa açılır. Aynı gruptaki B satır kipinde sayılmaz.
        var net = await StageAsync(kit, a, ourFault: false, Net);
        net.Total.Should().Be(850m);
        (await CardTotalAsync(kit, a)).Should().Be(net.Total, "mesajdaki toplam kartın gösterdiğidir");
        var netTx = (await TransactionsAsync(kit, a)).Should().ContainSingle().Subject;
        netTx.Should().BeEquivalentTo(new
        {
            Amount = 850m, OriginalAmount = (decimal?)1000m, ShippingDeducted = (decimal?)150m, Kind = "refund-net",
            CreatedByCustomerId = kit.CustomerId,
        });
        CardShape(netTx).Should().BeEquivalentTo(CardShape((await TransactionsAsync(kit, netCard)).Single()));
        (await StoredBatchAsync(kit, net.Batch.Id)).CreditTransactionId.Should().Be(netTx.Id);
        (await kit.BalanceAsync(a)).Should().Be(850m);
        (await kit.LedgerHoldsAsync(a)).Should().BeTrue("D1: bakiye = defter toplamı");

        // B'nin satırına yazılmaz: bakiye, jeton ve defter aynı.
        (await kit.BalanceRowAsync(b)).Should().BeEquivalentTo(bRow);
        (await TransactionsAsync(kit, b)).Should().ContainSingle("yalnız kurulumun hareketi");

        // Hata bizde: tek refund-full, +1000, kesinti boş.
        var c = await kit.MemberAsync(null, balanceRow: false);
        var full = await StageAsync(kit, c, ourFault: true, Full);
        full.Total.Should().Be(1000m);
        (await CardTotalAsync(kit, c)).Should().Be(full.Total);
        var fullTx = (await TransactionsAsync(kit, c)).Should().ContainSingle().Subject;
        fullTx.Should().BeEquivalentTo(new
        {
            Amount = 1000m, OriginalAmount = (decimal?)1000m, ShippingDeducted = (decimal?)null, Kind = "refund-full",
            CreatedByCustomerId = kit.CustomerId,
        });
        CardShape(fullTx).Should().BeEquivalentTo(CardShape((await TransactionsAsync(kit, fullCard)).Single()));
        (await StoredBatchAsync(kit, full.Batch.Id)).CreditTransactionId.Should().Be(fullTx.Id);

        // Önceden 200: toplam 1050, tek yeni hareket.
        var d = await kit.MemberAsync(null, 200m);
        var topUp = await StageAsync(kit, d, ourFault: false, Net);
        topUp.Total.Should().Be(1050m);
        (await CardTotalAsync(kit, d)).Should().Be(topUp.Total);
        (await TransactionsAsync(kit, d)).Should().HaveCount(2);
        (await kit.LedgerHoldsAsync(d)).Should().BeTrue("D1");

        // Alacak 0: hareket ve yeni bakiye satırı yok, bağ boş; toplam kartınki.
        var e = await kit.MemberAsync(null, balanceRow: false);
        var none = await StageAsync(kit, e, ourFault: false, NoCredit);
        none.Total.Should().Be(0m);
        (await kit.BalanceRowAsync(e)).Should().BeNull();
        (await TransactionsAsync(kit, e)).Should().BeEmpty();
        (await StoredBatchAsync(kit, none.Batch.Id)).CreditTransactionId.Should().BeNull();

        var f = await kit.MemberAsync(null, 200m);
        var fRow = await kit.BalanceRowAsync(f);
        (await StageAsync(kit, f, ourFault: false, NoCredit)).Total.Should().Be(200m);
        (await CardTotalAsync(kit, f)).Should().Be(200m);
        (await kit.BalanceRowAsync(f)).Should().BeEquivalentTo(fRow, "alacaksız pakette satıra dokunulmaz");
        (await TransactionsAsync(kit, f)).Should().ContainSingle();

        // ── Havuz kipi: kişinin işaretli toplamı −200 iken sonuç 650 ──────────────
        var poolKit = await Kit.CreateAsync(_factory);
        var poolGroup = Kit.NewGroup();
        var pa = await poolKit.MemberAsync(poolGroup, 100m);
        var pb = await poolKit.MemberAsync(poolGroup, -300m);
        await poolKit.EnablePoolAsync();
        var pbRow = await poolKit.BalanceRowAsync(pb);

        var pooled = await StageAsync(poolKit, pa, ourFault: false, Net);
        pooled.Total.Should().Be(650m);
        (await CardTotalAsync(poolKit, pa)).Should().Be(650m);
        (await CardTotalAsync(poolKit, pb)).Should().Be(650m, "kişinin hangi üyesinden açılırsa açılsın aynı toplam");
        (await poolKit.BalanceAsync(pa)).Should().Be(950m, "alacak asıl müşterinin kendi satırına yazılır");
        (await TransactionsAsync(poolKit, pa)).Should().HaveCount(2);
        (await poolKit.BalanceRowAsync(pb)).Should().BeEquivalentTo(pbRow);
        (await TransactionsAsync(poolKit, pb)).Should().ContainSingle();
    }

    [Fact]
    public async Task Tasma_IslemGeriAlinir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var a = await kit.MemberAsync(null, PaymentRequestRules.MaxAmount - 100m);
        var before = await kit.BalanceRowAsync(a);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Database.IsSqlServer().Should().BeTrue();
            var writer = ActivatorUtilities.CreateInstance<ReturnBalanceWriter>(scope.ServiceProvider);
            var batch = NewBatch(kit, a, ourFault: false, Net);

            await using var tx = await db.Database.BeginTransactionAsync();
            // Paketin aynı işlemdeki önceki yazımı: taşmada o da geri alınmalı.
            db.ReturnBatches.Add(batch);
            await db.SaveChangesAsync();

            var act = () => writer.StageAsync(batch, kit.CustomerId, Net, CancellationToken.None);
            (await act.Should().ThrowAsync<InvalidReturnException>()).Which.Code
                .Should().Be(ReturnPricing.CodeInvalidAmount);
            batch.CreditTransactionId.Should().BeNull();
        } // İşlem commit edilmeden atılır: geri alınır.

        (await BatchesAsync(kit)).Should().BeEmpty();
        (await TransactionsAsync(kit, a)).Should().ContainSingle("yalnız kurulumun hareketi");
        (await kit.BalanceRowAsync(a)).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EsZamanliElleGiris_Kaybolmaz(bool pool)
    {
        var kit = await Kit.CreateAsync(_factory);
        var a = await kit.MemberAsync(null, 200m);
        if (pool) await kit.EnablePoolAsync();

        // Elle giriş, paket satırı izledikten sonra ve kayıttan önce commit eder: paketin UPDATE'i jetonda çakışır,
        // bütün işlem geri alınır; elle giriş kalır.
        var lost = () => StageAsync(kit, a, ourFault: false, Net, beforeSave: async () =>
            (await kit.PanelManualAdjustmentAsync(a, 100m, NewReason())).StatusCode.Should().Be(HttpStatusCode.OK));
        await lost.Should().ThrowAsync<DbUpdateConcurrencyException>();

        (await kit.BalanceAsync(a)).Should().Be(300m);
        (await kit.LedgerHoldsAsync(a)).Should().BeTrue("D1");
        (await TransactionsAsync(kit, a)).Should().NotContain(t => t.Kind == "refund-net");
        (await BatchesAsync(kit)).Should().BeEmpty();

        // Paket önce commit eder, elle giriş sonra: ikisi de kalır.
        var won = await StageAsync(kit, a, ourFault: false, Net);
        won.Total.Should().Be(1150m);
        (await kit.PanelManualAdjustmentAsync(a, 100m, NewReason())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await kit.BalanceAsync(a)).Should().Be(1250m);
        (await CardTotalAsync(kit, a)).Should().Be(1250m);
        (await kit.LedgerHoldsAsync(a)).Should().BeTrue("D1");
    }

    [Fact]
    public async Task YeniSatirYarisi_DisIslemGeriAlinir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var a = await kit.MemberAsync(null, balanceRow: false);

        // Paket yeni satır açmayı hazırladıktan sonra kartın iadesi satırı açar ve commit eder: tekil indeks paketi
        // reddeder, bütün işlem geri alınır; kartın hareketi kalır.
        var act = () => StageAsync(kit, a, ourFault: false, Net, beforeSave: async () =>
            (await kit.PanelRefundAsync(a, 100m)).StatusCode.Should().Be(HttpStatusCode.OK));
        var ex = (await act.Should().ThrowAsync<DbUpdateException>()).Which;
        PersonBalance.IsDuplicateBalanceRow(ex).Should().BeTrue();

        (await kit.BalanceAsync(a)).Should().Be(100m);
        (await TransactionsAsync(kit, a)).Should().ContainSingle().Which.Kind.Should().Be("refund-full");
        (await BatchesAsync(kit)).Should().BeEmpty();
    }

    [Fact]
    public async Task UyelikDegisir_DisIslemGeriAlinir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var group = Kit.NewGroup();
        var a = await kit.MemberAsync(group, 100m);
        var b = await kit.MemberAsync(group, -300m);
        await kit.EnablePoolAsync();
        var aRow = await kit.BalanceRowAsync(a);

        // Üyelik, kişinin ilk okumasından sonra değişir (B gruptan ayrılır): ikinci okuma farkı görür, paket baştan
        // kurulmalı; hiçbir şey yazılmaz.
        _factory.Queries.Arm(
            sql => sql.Contains("[CustomerBalances]", StringComparison.Ordinal),
            () => MoveAsync(kit, b, Kit.NewGroup()));
        var between = () => StageAsync(kit, a, ourFault: false, Net);
        await between.Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await BatchesAsync(kit)).Should().BeEmpty();
        (await kit.BalanceRowAsync(a)).Should().BeEquivalentTo(aRow);

        // Hazırlıktan sonra asıl müşterinin üyeliği değişir: grup kancası onun jetonuna dokunur, dış işlemin kaydı
        // çakışır.
        var after = () => StageAsync(kit, a, ourFault: false, Net, beforeSave: () => MoveAsync(kit, a, Kit.NewGroup()));
        await after.Should().ThrowAsync<DbUpdateConcurrencyException>();

        (await BatchesAsync(kit)).Should().BeEmpty();
        (await kit.BalanceAsync(a)).Should().Be(100m);
        (await TransactionsAsync(kit, a)).Should().ContainSingle("yalnız kurulumun hareketi");
        (await kit.BalanceAsync(b)).Should().Be(-300m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KartOdemeVeElleGeriAlma_AyniKalir(bool pool)
    {
        var kit = await Kit.CreateAsync(_factory);
        var a = await kit.MemberAsync(null, 200m);
        var c = await kit.MemberAsync(null, balanceRow: false);
        if (pool) await kit.EnablePoolAsync();

        // Elle geri alma: kartın iptali alacağı bütünüyle geri alır; paket bağı ilk hareketi göstermeye devam eder.
        var first = await StageAsync(kit, a, ourFault: false, Net);
        var creditId = first.Batch.CreditTransactionId!.Value;
        var reverse = await kit.PanelReverseAsync(a, creditId);
        reverse.StatusCode.Should().Be(HttpStatusCode.OK, await reverse.Content.ReadAsStringAsync());
        (await kit.BalanceAsync(a)).Should().Be(200m);
        (await CardTotalAsync(kit, a)).Should().Be(200m);
        (await kit.ReversalsOfAsync([creditId])).Should().ContainSingle().Which.Amount.Should().Be(-850m);
        (await kit.LedgerHoldsAsync(a)).Should().BeTrue("D1");
        (await StoredBatchAsync(kit, first.Batch.Id)).CreditTransactionId.Should().Be(creditId);

        // Ödeme: WPF düşümü alacağı bugünkü gibi kullanır.
        await StageAsync(kit, c, ourFault: false, Net);
        var key = Guid.NewGuid();
        var apply = pool
            ? await kit.ApplyAsync(c, 300m, 300m, key, null, [c])
            : await kit.ApplyAsync(c, 300m, 300m, key, null);
        apply.StatusCode.Should().Be(HttpStatusCode.OK, await apply.Content.ReadAsStringAsync());
        (await apply.Content.ReadFromJsonAsync<LicensesCustomerBalanceApplyController.ApplyResponse>())
            .Should().Be(new LicensesCustomerBalanceApplyController.ApplyResponse(key, 300m, 550m));
        (await kit.BalanceAsync(c)).Should().Be(550m);
        (await CardTotalAsync(kit, c)).Should().Be(550m);
        (await kit.LedgerHoldsAsync(c)).Should().BeTrue("D1");
    }

    // ── Yardımcılar ──────────────────────────────────────────────────────────

    private sealed record Staged(ReturnBatch Batch, decimal Total);

    /// <summary>
    /// G28'in tek SQL işlemi: işlem açılır, paket izleyiciye eklenir, alacak hazırlanır, <paramref name="beforeSave"/>
    /// (rakip yazım) koşar, tek kayıt ve commit. Kayıt başarısızsa işlem commit edilmeden atılır ve geri alınır.
    /// </summary>
    private async Task<Staged> StageAsync(
        Kit kit, Guid customer, bool ourFault, ReturnTotals totals, Func<Task>? beforeSave = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue("jeton, tekil indeks ve geri alma gerçek SQL Server ister");
        var writer = ActivatorUtilities.CreateInstance<ReturnBalanceWriter>(scope.ServiceProvider);
        var batch = NewBatch(kit, customer, ourFault, totals);

        await using var tx = await db.Database.BeginTransactionAsync();
        db.ReturnBatches.Add(batch);
        var total = await writer.StageAsync(batch, kit.CustomerId, totals, CancellationToken.None);
        if (beforeSave is not null) await beforeSave();
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return new Staged(batch, total);
    }

    private static ReturnBatch NewBatch(Kit kit, Guid customer, bool ourFault, ReturnTotals totals) => new()
    {
        LicenseId = kit.LicenseId,
        Id = Guid.NewGuid(),
        WpfCustomerId = customer,
        CreatedAt = DateTimeOffset.UtcNow,
        OurFault = ourFault,
        ShippingFee = ourFault ? null : totals.ReturnFee,
        Original = totals.Original,
        ReturnFee = totals.ReturnFee,
        Credit = totals.Credit,
    };

    /// <summary>Panelin bakiye kartının (GET) toplamı: satır kipinde satırın, havuz kipinde kişinin işaretli toplamı.</summary>
    private static async Task<decimal> CardTotalAsync(Kit kit, Guid row)
    {
        var response = await kit.PanelGetAsync(row);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("balance").GetProperty("balance").GetDecimal();
    }

    /// <summary>Kartın hareket biçimi: iade satırını kartın kendi ucunun yazdığından ayırt eden alanlar.</summary>
    private static object CardShape(CustomerBalanceTransaction t) => new
    {
        t.Amount, t.OriginalAmount, t.ShippingDeducted, t.Kind, t.CreatedByCustomerId, t.Reason,
        t.ReversesTransactionId, t.SaleScope, t.DrawGroupId,
    };

    private static Task<List<CustomerBalanceTransaction>> TransactionsAsync(Kit kit, Guid row) =>
        kit.Sales.ReadDbAsync(db => db.CustomerBalanceTransactions.AsNoTracking()
            .Where(t => t.LicenseId == kit.LicenseId && t.WpfCustomerId == row)
            .ToListAsync());

    private static Task<List<ReturnBatch>> BatchesAsync(Kit kit) =>
        kit.Sales.ReadDbAsync(db => db.ReturnBatches.AsNoTracking()
            .Where(r => r.LicenseId == kit.LicenseId)
            .ToListAsync());

    private static Task<ReturnBatch> StoredBatchAsync(Kit kit, Guid batchId) =>
        kit.Sales.ReadDbAsync(db => db.ReturnBatches.AsNoTracking()
            .SingleAsync(r => r.LicenseId == kit.LicenseId && r.Id == batchId));

    /// <summary>Üyenin grup numarasını izlenen nesneyle yazar (grup kancası bakiye jetonuna dokunur).</summary>
    private static Task MoveAsync(Kit kit, Guid member, string groupId) =>
        kit.Sales.WithDbAsync(async db =>
        {
            var projection = await db.WpfCustomerProjections
                .SingleAsync(p => p.LicenseId == kit.LicenseId && p.Id == member);
            projection.GroupId = groupId;
        });

    private static string NewReason() => $"test-{Guid.NewGuid():N}";
}
