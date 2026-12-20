using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using FluentAssertions.Equivalency;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tools;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Tools;

/// <summary>
/// <c>sales-sync adopt-orders</c> (spec 2026-10-13 §4.10, §4.6 <c>attach-shipment</c>, M22, §15-44) gerçek SQL
/// Server'da. Kargo bağı bilinmeyen sipariş (<c>OriginReplicaId</c> boş) <c>attach-shipment</c> adayı olmaz; Burak
/// gerçekten gönderilmediğini doğruladıktan sonra onu verilen kopyaya benimsetir. Kuru koşu hiçbir şey yazmaz ve üç
/// kümeyi Id'leriyle basar (benimsenecek, zaten bilinen, lisansta yok); <c>--apply</c> yalnız boş olanı yazar —
/// birimlere ve <c>SyncVersion</c>'a dokunmaz, <c>ChangeSeq</c> ilerler (akış siparişi yeniden taşır). Başka lisansın
/// siparişine dokunulmaz; kopya o lisansın kopyası olmalı. Okuma ile yazma arasında küme değişirse hiçbir şey yazılmaz,
/// 1 döner. Benimsenen sipariş S2'nin <c>attach-shipment</c>'ında aday olur (§10.1-27'yi tamamlar).
/// </summary>
public sealed partial class SalesSyncRelationalTests
{
    [Fact]
    public async Task AdoptOrders_kuru_kosu_hicbir_seye_yazmaz_kumeleri_Id_ile_gosterir()
    {
        var seed = await SeedAdoptAsync();
        var before = await TableFingerprintsAsync();
        var missing = Guid.NewGuid();

        var (exit, output, error) = await AdoptAsync(new SalesSync.AdoptOrdersArgs(
            seed.Kit.LicenseId, [seed.Unknown1.Id, seed.Known.Id, seed.Foreign.Id, seed.Unknown2.Id, missing],
            seed.Kit.OwnerReplicaId, Apply: false));

        exit.Should().Be(0, error);
        error.Should().BeEmpty();
        (await TableFingerprintsAsync()).Should().Equal(before, "kuru koşu hiçbir satırı, rowversion dahil, değiştirmez");
        output.Should().Contain("KURU ÇALIŞTIRMA").And.Contain($"lisans {seed.Kit.LicenseId}")
            .And.Contain($"kopya {seed.Kit.OwnerReplicaId}");
        Section(output, "Kargo bağı bilinmeyen (OriginReplicaId boş), benimsenecek: 2")
            .Should().Contain(seed.Unknown1.Id.ToString()).And.Contain(seed.Unknown2.Id.ToString());
        Section(output, "Kargo bağı zaten bilinen, dokunulmayacak: 1").Should().Contain(seed.Known.Id.ToString());
        Section(output, "Bu lisansta bulunamayan: 2")
            .Should().Contain(seed.Foreign.Id.ToString()).And.Contain(missing.ToString());
        output.Should().Contain("hiçbir şey yazılmadı");
        output.Should().NotContain(seed.Unknown1.CustomerId).And.NotContain(seed.Unknown1.Username)
            .And.NotContain("PC-A", "çıktıda müşteri ve makine yok");
    }

    /// <summary>Bilinmeyen lisans, bu lisansta olmayan kopya (başka lisansın kopyası dahil): 2, hiçbir şey
    /// yazılmaz.</summary>
    [Fact]
    public async Task AdoptOrders_bilinmeyen_lisans_ya_da_kopya_2_doner_hicbir_sey_yazmaz()
    {
        var seed = await SeedAdoptAsync();
        var otherReplica = Guid.NewGuid();
        await seed.ForeignKit.SeedReplicaAsync(otherReplica, DateTimeOffset.UtcNow);
        var before = await TableFingerprintsAsync();

        foreach (var (license, replica, message) in new[]
                 {
                     (Guid.NewGuid(), seed.Kit.OwnerReplicaId, "Lisans bulunamadı"),
                     (seed.Kit.LicenseId, Guid.NewGuid(), "Kopya bu lisansta yok"),
                     (seed.Kit.LicenseId, otherReplica, "Kopya bu lisansta yok"),
                 })
        {
            var (exit, output, error) = await AdoptAsync(
                new SalesSync.AdoptOrdersArgs(license, [seed.Unknown1.Id], replica, Apply: true));

            exit.Should().Be(2);
            error.Should().Contain(message);
            output.Should().BeEmpty();
        }
        (await TableFingerprintsAsync()).Should().Equal(before);
    }

    [Fact]
    public async Task AdoptOrders_apply_yalniz_bos_kaynakli_siparisi_yazar_birim_ve_surume_dokunmaz()
    {
        var seed = await SeedAdoptAsync();
        var replica = seed.Kit.OwnerReplicaId;
        var ids = new[] { seed.Unknown1.Id, seed.Unknown2.Id, seed.Known.Id, seed.Foreign.Id };
        var before = await OrdersAsync(ids);

        var (exit, output, error) = await AdoptAsync(
            new SalesSync.AdoptOrdersArgs(seed.Kit.LicenseId, ids, replica, Apply: true));

        exit.Should().Be(0, error);
        output.Should().Contain("UYGULAMA").And.Contain($"UYGULANDI: 2 sipariş benimsendi, OriginReplicaId = {replica}");
        var after = await OrdersAsync(ids);
        foreach (var adopted in new[] { seed.Unknown1.Id, seed.Unknown2.Id })
        {
            after[adopted].OriginReplicaId.Should().Be(replica);
            after[adopted].ChangeSeq.Should().BeGreaterThan(before[adopted].ChangeSeq, "akış siparişi yeniden taşır");
            after[adopted].Should().BeEquivalentTo(before[adopted], o => Columns(o)
                    .Excluding(x => x.OriginReplicaId)
                    .Excluding(x => x.ChangeSeq),
                "birimler, SyncVersion ve UpdatedAt değişmez");
        }
        after[seed.Known.Id].Should().BeEquivalentTo(before[seed.Known.Id], Columns,
            "kargo bağı zaten bilinen siparişe dokunulmaz (ChangeSeq dahil)");
        after[seed.Foreign.Id].Should().BeEquivalentTo(before[seed.Foreign.Id], Columns,
            "başka lisansın siparişine dokunulmaz (ChangeSeq dahil)");
        after[seed.Foreign.Id].OriginReplicaId.Should().BeNull();

        // Yeniden koşmak etkisiz: benimsenecek bir şey kalmadı.
        var again = await AdoptAsync(new SalesSync.AdoptOrdersArgs(seed.Kit.LicenseId, ids, replica, Apply: true));
        again.Exit.Should().Be(0, again.Error);
        again.Output.Should().Contain("Benimsenecek sipariş yok");
        var unchanged = await OrdersAsync(ids);
        foreach (var id in ids)
            unchanged[id].Should().BeEquivalentTo(after[id], Columns, "ikinci koşu hiçbir şey yazmaz");
    }

    /// <summary>Siparişin kolonları (gezinme özellikleri hariç).</summary>
    private static EquivalencyAssertionOptions<Order> Columns(EquivalencyAssertionOptions<Order> options) =>
        options.Excluding(x => x.License).Excluding(x => x.Session);

    /// <summary>Okuma ile yazma arasında bir geri doldurma siparişlerden birinin kaynağını yazarsa koşullu UPDATE daha
    /// az satır bulur: işlem geri alınır, 1 döner — öbür siparişler de boş kalır, yeniden çalıştırınca yalnız kalanı
    /// benimser.</summary>
    [Fact]
    public async Task AdoptOrders_okuma_ile_yazma_arasinda_kume_degisirse_hicbir_sey_yazmaz_1_doner()
    {
        var seed = await SeedAdoptAsync();
        var backfiller = Guid.NewGuid();
        var hook = new BeforeNonQueryHook(
            when: sql => sql.Contains("[OriginReplicaId]", StringComparison.Ordinal),
            before: async () =>
            {
                await using var scope = _factory.Services.CreateAsyncScope();
                var other = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
                await other.Orders.Where(o => o.Id == seed.Unknown1.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.OriginReplicaId, backfiller));
            });
        var args = new SalesSync.AdoptOrdersArgs(
            seed.Kit.LicenseId, [seed.Unknown1.Id, seed.Unknown2.Id], seed.Kit.OwnerReplicaId, Apply: true);
        int exit;
        var output = new StringWriter();
        var error = new StringWriter();
        await using (var db = HookedDb(hook))
            exit = await SalesSync.RunAsync(db, args, output, error, default);

        hook.Ran.Should().BeTrue("kanca yazımdan önce koşmalı");
        exit.Should().Be(1);
        error.ToString().Should().Contain("yeniden çalıştır");
        output.ToString().Should().NotContain("UYGULANDI");
        var rows = await OrdersAsync([seed.Unknown1.Id, seed.Unknown2.Id]);
        rows[seed.Unknown1.Id].OriginReplicaId.Should().Be(backfiller, "eşzamanlı yazım kalır");
        rows[seed.Unknown2.Id].OriginReplicaId.Should().BeNull("işlem geri alındı; hiçbir şey yazılmadı");

        var rerun = await AdoptAsync(args);
        rerun.Exit.Should().Be(0, rerun.Error);
        rerun.Output.Should().Contain("UYGULANDI: 1 sipariş benimsendi");
        rows = await OrdersAsync([seed.Unknown1.Id, seed.Unknown2.Id]);
        rows[seed.Unknown1.Id].OriginReplicaId.Should().Be(backfiller);
        rows[seed.Unknown2.Id].OriginReplicaId.Should().Be(seed.Kit.OwnerReplicaId);
    }

    /// <summary>
    /// M22, §15-44: kargo bağı bilinmeyen sipariş <c>attach-shipment</c> adayı değildir — istemci onu beklenen kümeye
    /// koyarsa 409 <c>stale</c> (sunucunun kümesi boş). Benimsendikten sonra aynı istek onu bağlar.
    /// </summary>
    [Fact]
    public async Task AdoptOrders_sonrasi_siparis_attach_shipment_adayi_olur()
    {
        var seed = await SeedAdoptAsync();
        var customer = seed.Unknown1.CustomerId;

        var refused = await seed.Kit.SendAsync(
            seed.Kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [seed.Unknown1]));
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        (await Kit.ProblemAsync(refused)).GetProperty("title").GetString().Should().Be("stale");
        (await seed.Kit.OrderAsync(seed.Unknown1.Id)).ShipmentId.Should().BeNull();

        var adopt = await AdoptAsync(new SalesSync.AdoptOrdersArgs(
            seed.Kit.LicenseId, [seed.Unknown1.Id], seed.Kit.OwnerReplicaId, Apply: true));
        adopt.Exit.Should().Be(0, adopt.Error);

        var shipmentId = Guid.NewGuid();
        var attach = await seed.Kit.SendAsync(
            seed.Kit.AttachShipment(Guid.NewGuid(), customer, shipmentId, [seed.Unknown1]));
        attach.StatusCode.Should().Be(HttpStatusCode.OK, await attach.Content.ReadAsStringAsync());
        (await seed.Kit.OrderAsync(seed.Unknown1.Id)).ShipmentId.Should().Be(shipmentId);
        (await seed.Kit.ShipmentAsync(shipmentId)).CumulativeAmount.Should().Be(seed.Unknown1.Price);
    }

    /// <summary>
    /// İade planı G14: geri doldurması tamamlanmış (yeni parti göndermeyen) güncel masaüstü, kopya kimliği olmadan
    /// katalog bilen v1 ile satışı ve iptali onaylatır: 5 → 4, iptal kargo bağını bekler
    /// (<see cref="StockCancellation.AwaitingLink"/>, kaynak boş). Yeni eşitleme olmadan kuru koşu hiçbir şey yazmaz.
    /// Ürün kilidi alınamadığında <c>--apply</c> 1 döner ve seçimin tamamı geri alınır. Doğrulanmış kopyayla ilk
    /// uygulama kaynağı yazar, kararı <see cref="StockCancellation.BeforeShipment"/> yapar, sürümü bir kez artırır ve
    /// tek +1 <see cref="StockMovementReason.CancelReturn"/> ile stok 5 olur. Bekleyen kararı olmayan siparişe kaynak
    /// atanırken sürüm değişmez. İkinci uygulama hiçbir şey yazmaz.
    /// </summary>
    [Fact]
    public async Task AdoptOrders_BekleyenIptal_TekFark()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        var replica = kit.OwnerReplicaId;
        await kit.SeedReplicaAsync(replica, DateTimeOffset.UtcNow.AddMinutes(-5));
        var product = await kit.SeedProductAsync();
        await kit.WithDbAsync(async db =>
        {
            (await db.WpfReplicas.SingleAsync(r => r.LicenseId == kit.LicenseId && r.ReplicaId == replica))
                .BackfillCompletedAt = DateTimeOffset.UtcNow.AddDays(-1);
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt =
                DateTimeOffset.UtcNow.AddHours(-1);
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ProductId = product, Quantity = 5,
                Reason = StockMovementReason.Entry, OccurredAt = Kit.StartedAt, CreatedAt = Kit.StartedAt,
            });
        });
        Task<int> BalanceAsync() => kit.ReadDbAsync(db => db.StockMovements
            .Where(m => m.LicenseId == kit.LicenseId && m.ProductId == product).SumAsync(m => m.Quantity));

        var sold = OrderSyncV2Tests.NewItem(null) with { ProductId = product, PrintedAt = Kit.StartedAt.AddMinutes(11) };
        var plain = OrderSyncV2Tests.NewItem(null) with { PrintedAt = Kit.StartedAt.AddMinutes(12) };
        await V1Async(kit, sold, plain);
        (await BalanceAsync()).Should().Be(4);
        await V1Async(kit, sold with { CancelledAt = Kit.StartedAt.AddHours(1), CancelReason = "customer" });
        var pending = await kit.OrderAsync(sold.Id);
        pending.StockCancellation.Should().Be(StockCancellation.AwaitingLink);
        pending.OriginReplicaId.Should().BeNull();
        (await BalanceAsync()).Should().Be(4, "kargo bağı bilinmeden +1 yok");
        var plainBefore = await kit.OrderAsync(plain.Id);
        plainBefore.OriginReplicaId.Should().BeNull();

        var fingerprint = await TableFingerprintsAsync();
        var dry = await AdoptAsync(new SalesSync.AdoptOrdersArgs(kit.LicenseId, [sold.Id, plain.Id], replica, Apply: false));
        dry.Exit.Should().Be(0, dry.Error);
        dry.Output.Should().Contain("Bunlardan kargo kararı bekleyen iptal (kargodan önce sayılır, ürünü stoka döner): 1");
        (await TableFingerprintsAsync()).Should().Equal(fingerprint, "kuru koşu yazmaz");

        // Ürün kilidi alınamazsa defter yazılamaz: seçimin tamamı geri alınır.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            (await new ProductStructureLock(db).AcquireAsync(kit.LicenseId, product, ProductLockMode.Exclusive, default))
                .Should().BeTrue();
            var blocked = await AdoptAsync(new SalesSync.AdoptOrdersArgs(
                kit.LicenseId, [sold.Id, plain.Id], replica, Apply: true));
            blocked.Exit.Should().Be(1);
            blocked.Error.Should().Contain("yeniden çalıştır");
            blocked.Output.Should().NotContain("UYGULANDI");
            await tx.RollbackAsync();
        }
        (await TableFingerprintsAsync()).Should().Equal(fingerprint, "kilit düşünce hiçbir satır yazılmaz");

        for (var round = 0; round < 2; round++)
        {
            var apply = await AdoptAsync(new SalesSync.AdoptOrdersArgs(
                kit.LicenseId, [sold.Id, plain.Id], replica, Apply: true));
            apply.Exit.Should().Be(0, apply.Error);
            apply.Output.Should().Contain(round == 0
                ? $"UYGULANDI: 2 sipariş benimsendi, OriginReplicaId = {replica}"
                : "Benimsenecek sipariş yok");

            var adopted = await kit.OrderAsync(sold.Id);
            adopted.OriginReplicaId.Should().Be(replica);
            adopted.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
            adopted.SyncVersion.Should().Be(pending.SyncVersion + 1, "sürüm yalnız ilk uygulamada bir kez artar");
            adopted.UpdatedAt.Should().BeAfter(pending.UpdatedAt);
            (await kit.MovementsAsync(sold.Id)).Select(m => (m.Quantity, m.Reason)).Should()
                .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
            (await BalanceAsync()).Should().Be(5);

            var plainAfter = await kit.OrderAsync(plain.Id);
            plainAfter.OriginReplicaId.Should().Be(replica);
            plainAfter.SyncVersion.Should().Be(plainBefore.SyncVersion, "bekleyen kararı olmayan satırın sürümü değişmez");
            plainAfter.UpdatedAt.Should().Be(plainBefore.UpdatedAt);
            plainAfter.StockCancellation.Should().BeNull();
        }
    }

    /// <summary>Kopya kimliği göndermeyen, katalog bilen v1 istemci (geri doldurması tamamlanmış güncel masaüstü; iade
    /// kuralının sürüm kapısını geçen başlıkla, G15).</summary>
    private static async Task V1Async(Kit kit, params OrderSyncV2Tests.Item[] orders)
    {
        using var response = await kit.SendToAsync(
            $"/api/v1/licenses/{kit.LicenseId}/orders/sync", new { orders, catalogAware = true });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    // ── Tohum ve yardımcılar ──────────────────────────────────────────────────

    private sealed record AdoptSeed(Kit Kit, Kit ForeignKit, Order Unknown1, Order Unknown2, Order Known, Order Foreign);

    /// <summary>Mod On lisansında devredilmiş bir yayın: kaynağı boş iki sipariş (ayrı müşteriler), kaynağı bilinen bir
    /// sipariş ve sahip kopya satırı; aynı yayıncının ikinci lisansında kaynağı boş bir sipariş.</summary>
    private async Task<AdoptSeed> SeedAdoptAsync()
    {
        var kit = await Kit.CreateAsync(_factory);
        await kit.SeedReplicaAsync(kit.OwnerReplicaId, DateTimeOffset.UtcNow.AddMinutes(-5));
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var unknown1 = await kit.SeedOrderAsync(session, o => o.OriginReplicaId = null);
        var unknown2 = await kit.SeedOrderAsync(session, o => o.OriginReplicaId = null);
        var known = await kit.SeedOrderAsync(session);

        var foreignKit = await kit.SecondLicenseAsync();
        var foreignSession = await foreignKit.SeedSessionAsync(Kit.Phase.Released);
        var foreign = await foreignKit.SeedOrderAsync(foreignSession, o => o.OriginReplicaId = null);
        return new AdoptSeed(kit, foreignKit, unknown1, unknown2, known, foreign);
    }

    private async Task<(int Exit, string Output, string Error)> AdoptAsync(SalesSync.AdoptOrdersArgs args)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await SalesSync.RunAsync(db, args, output, error, default);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<Dictionary<Guid, Order>> OrdersAsync(IReadOnlyCollection<Guid> ids)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.Orders.AsNoTracking().Where(o => ids.Contains(o.Id)).ToDictionaryAsync(o => o.Id);
    }

    /// <summary>Başlık satırından bir sonraki başlık (girintisiz satır) ya da metin sonuna kadarki bölüm.</summary>
    private static string Section(string output, string heading)
    {
        var start = output.IndexOf(heading + Environment.NewLine, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"\"{heading}\" satırı olmalı:{Environment.NewLine}{output}");
        var body = start + heading.Length + Environment.NewLine.Length;
        var lines = output[body..].Split(Environment.NewLine);
        return heading + Environment.NewLine
            + string.Join(Environment.NewLine, lines.TakeWhile(l => l.StartsWith(' ')));
    }
}
