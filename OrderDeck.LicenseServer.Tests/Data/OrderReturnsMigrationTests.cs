using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>G10 göçünün (<c>OrderReturns</c>) ve bir öncekinin adı.</summary>
internal static class OrderReturnsUpgrade
{
    public static (string Previous, string Target) Migrations(LicenseDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_OrderReturns", StringComparison.Ordinal));
        return (all[all.IndexOf(target) - 1], target);
    }
}

// Motor gerekmez: not durumu telde yalnız üç metin. Sunucuda genel enum dönüştürücüsü olmadığından tür kendi
// özniteliğini taşır (kapatma isteği "Dispatched" ya da "Cancelled" metnini gönderir).
public sealed class OrderReturnsMigrationTestsJson
{
    private sealed record CloseProbe(PendingExchangeStatus Status);

    [Fact]
    public void PendingExchangeStatus_JsondaYalnizUcMetin()
    {
        var web = JsonSerializerOptions.Web;
        var names = new[] { "Open", "Dispatched", "Cancelled" };
        Enum.GetNames<PendingExchangeStatus>().Should().Equal(names);
        foreach (var name in names)
        {
            var status = Enum.Parse<PendingExchangeStatus>(name);
            JsonSerializer.Serialize(status, web).Should().Be($"\"{name}\"");
            JsonSerializer.Deserialize<PendingExchangeStatus>($"\"{name}\"", web).Should().Be(status);
        }

        JsonSerializer.Deserialize<CloseProbe>("{\"status\":\"Cancelled\"}", web)!.Status
            .Should().Be(PendingExchangeStatus.Cancelled);
        foreach (var json in new[] { "0", "1", "null", "\"\"", "\"dispatched\"", "\"CANCELLED\"", "\"Gönderildi\"" })
        {
            FluentActions.Invoking(() => JsonSerializer.Deserialize<PendingExchangeStatus>(json, web))
                .Should().Throw<JsonException>("{0} kabul edilmemeli", json);
        }
    }
}

public sealed class OrderReturnsMigrationTestsModel
{
    [Fact]
    public void GeriAlmaOnayi_LisansSiparisKopyaVeIslemleTekildir()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer().Options);
        var (previous, target) = OrderReturnsUpgrade.Migrations(db);
        var migrator = db.GetService<IMigrator>();
        migrator.GenerateScript(previous, target).Should()
            .Contain("CREATE TABLE [OrderUndoReceipts]")
            .And.Contain("PRIMARY KEY ([LicenseId], [OrderId], [ReplicaId], [OperationId])")
            .And.Contain("FOREIGN KEY ([LicenseId], [OrderId]) REFERENCES [Orders] ([LicenseId], [Id]) ON DELETE CASCADE");
        migrator.GenerateScript(target, previous).Should().Contain("DROP TABLE [OrderUndoReceipts]");
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public void SatisKuyrugu_GocVeModel_BosBirakilabilirBit()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer().Options);
        var (previous, target) = OrderReturnsUpgrade.Migrations(db);
        var migrator = db.GetService<IMigrator>();
        migrator.GenerateScript(previous, target).Should().Contain("ALTER TABLE [Activations] ADD [SalesSyncQueueEmpty] bit NULL");
        migrator.GenerateScript(target, previous).Should().Contain("ALTER TABLE [Activations] DROP COLUMN [SalesSyncQueueEmpty]");
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }
}

/// <summary>
/// G10 (iade planı 2026-12-16): iade paketi, bekleyen değişim notu, iptal sınıfı, lisansın etkinleştirme damgası ve
/// cihazın sürüm kanıtı eklemeli göçle gelir. Önceki şema (S04 → S12 → Y02 → Y18 → D02) boş ve dolu sınanır: eski
/// satırlar, rowversion'lar, net stok, yenileme oturumu, bölüm seçimi, cihaz bağı ve süzgeçli giriş tekilliği aynen
/// kalır; yeni alanlar boştur, güncel sürüm taşıyan cihaz bile kanıtsızdır. Eski yazıcı ve eski okuyucu genişlemiş
/// şemada çalışır. Paket, not ve bağlar lisans sınırlı ve tekildir; not hareket üretmez.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OrderReturnsMigrationTests(SqlServerContainerFixture sql)
{
    /// <summary>Stok düzeltmelerini içeren masaüstü sürümü: göçten önce bildirilmiş olsa da kanıt sayılmaz.</summary>
    private const string CurrentAppVersion = "0.9.16";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EskiSemaYazari_GenisimdenSonraCalisir(bool dolu)
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var db = StockFixDatabase.Open(connection);
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = OrderReturnsUpgrade.Migrations(db);

        // Göç sırası: S04 → S12 → Y02 → Y18 → D02 → G10.
        var all = db.Database.GetMigrations().ToList();
        all.Skip(all.IndexOf(target) - 5).Take(6).Select(m => m[(m.IndexOf('_') + 1)..]).Should().Equal(
            "OperatorRefresh", "StockEntryRequestId", "OperatorSections", "PanelDevicePrincipal", "OffBroadcastSessions",
            "OrderReturns");

        // Göç yalnız ekler: satır doldurmaz, silmez, mevcut sütunu değiştirmez, varsayılan değer koymaz.
        var script = migrator.GenerateScript(previous, target);
        script.Should().NotContain("DROP ").And.NotContain("UPDATE ").And.NotContain("DELETE FROM")
            .And.NotContain("ALTER COLUMN").And.NotContainEquivalentOf("DEFAULT");
        db.Database.HasPendingModelChanges().Should().BeFalse();

        await migrator.MigrateAsync(previous);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(previous);
        var schemaBefore = await SchemaAsync(db);
        schemaBefore.Should().NotContain(line => line.StartsWith("ReturnBatches") || line.StartsWith("PendingExchanges")
            || line.StartsWith("OrderUndoReceipts"));

        // Önceki şemanın yazıcısı (yetki ve yayın dışı satış sürümü): dolu ise iptalli satış, satış, kimlikli ve
        // kimliksiz giriş, bölüm seçimli eleman, yenileme oturumu, bağlı cihaz ve güncel sürümlü masaüstü.
        var early = dolu ? await LegacyWrite.RunAsync(db) : null;
        var rowsBefore = await LegacyRows.ReadAsync(db);
        rowsBefore.Orders.Should().HaveCount(dolu ? 2 : 0);

        await migrator.MigrateAsync(target);
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        applied.Last().Should().Be(target);
        (await db.Database.GetPendingMigrationsAsync()).Should()
            .Equal(db.Database.GetMigrations().SkipWhile(m => m != target).Skip(1));
        // G10'un eklediği küme göçün KENDİSİNDEN, hedefte ölçülür: sonraki göçlerin eklemeleri (ör. SmsOptOutLink,
        // DesktopSmsRevocationIndex, CustomerUsernameFix) bu göçe yazılmasın, her yeni göç bu sınamayı kırmasın.
        var schemaAtTarget = await SchemaAsync(db);
        await migrator.MigrateAsync();
        applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        var schemaAfter = await SchemaAsync(db);

        // İkinci çalıştırma hiçbir şey değiştirmez.
        await migrator.MigrateAsync();
        (await db.Database.GetAppliedMigrationsAsync()).Should().Equal(applied);
        (await SchemaAsync(db)).Should().Equal(schemaAfter);

        // Mevcut sütun, indeks, kısıt ve yabancı anahtarlar aynen kalır; G10'un eklediği tam bu küme. Sonraki göçler
        // bu göçün şemasından hiçbir şey düşürmez (schemaAfter ⊇ schemaAtTarget ⊇ schemaBefore).
        schemaAtTarget.Should().Contain(schemaBefore);
        schemaAtTarget.Except(schemaBefore).Should().BeEquivalentTo(ExpectedAdditions);
        schemaAfter.Should().Contain(schemaAtTarget);

        // Eski satırlar, rowversion'ları, net stok ve süzgeçli tekillik aynen; yeni alanlar boş.
        (await LegacyRows.ReadAsync(db)).Should().BeEquivalentTo(rowsBefore, "göç satır yazmaz, rowversion bile değişmez");
        (await NewValuesAsync(db)).Should().Be(0, "göç doldurmaz; AppVersion ve LastSeenAt'ten kanıt üretmez");
        if (early is not null)
        {
            rowsBefore.Movements.Sum(m => m.Quantity).Should().Be(12);
            rowsBefore.Activations.Should().ContainSingle().Which.AppVersion.Should().Be(CurrentAppVersion);
            rowsBefore.Operators.Should().ContainSingle().Which.SectionMask.Should().Be(12);
            rowsBefore.Devices.Should().ContainSingle().Which.OperatorId.Should().Be(early.OperatorId);
            rowsBefore.Sessions.Should().ContainSingle().Which.Tokens.Should().Be(1);
            await DuplicateEntryRejectedAsync(db, early);
        }

        // Eski yazıcı genişlemiş şemaya eski sütunlarla yazar: yeni cihaz da güncel sürümüyle kanıtsız kalır. Eski
        // okuyucu bütün satırları okur.
        var late = await LegacyWrite.RunAsync(db);
        await DuplicateEntryRejectedAsync(db, late);
        var rowsLate = await LegacyRows.ReadAsync(db);
        rowsLate.Orders.Select(o => o.Id).Should().BeEquivalentTo(
            rowsBefore.Orders.Select(o => o.Id).Concat([late.CancelledOrderId, late.SaleId]));
        rowsLate.Activations.Should().HaveCount(dolu ? 2 : 1).And.OnlyContain(a => a.AppVersion == CurrentAppVersion);
        rowsLate.Movements.Where(m => m.LicenseId == late.LicenseId).Sum(m => m.Quantity).Should().Be(12);
        (await NewValuesAsync(db)).Should().Be(0);

        // Güncel uygulama: açılış göçü bir şey değiştirmez, eski satırların yeni alanları boş okunur.
        var now = DateTimeOffset.UtcNow;
        await using var factory = new RelationalApiFactory(connection);
        var batch = new ReturnBatch
        {
            LicenseId = late.LicenseId, Id = Guid.NewGuid(), WpfCustomerId = Guid.NewGuid(), OperatorId = late.OperatorId,
            CreatedAt = now, OurFault = false, ShippingFee = 150m, SettingsVersion = 3, Original = 1000m, ReturnFee = 150m,
            Credit = 850m, StockDelta = 1, WasteZeroCount = 0, WasteMinusOneCount = 0,
            MessageText = "İadeniz alındı. Bakiyeniz 850 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.",
            TemplateName = ReturnMessage.ExchangeTemplate, TemplateLanguageCode = ReturnMessage.LanguageCode,
            TemplateParams = ["850"], SenderAccountId = Guid.NewGuid(), SenderWabaId = $"waba-{Guid.NewGuid():N}",
            SenderPhoneNumberId = $"pn-{Guid.NewGuid():N}", MessageStatus = ReturnMessageStatus.Pending,
        };
        var note = new PendingExchange
        {
            LicenseId = late.LicenseId, Id = Guid.NewGuid(), BatchId = batch.Id, SourceOrderId = late.SaleId,
            WpfCustomerId = batch.WpfCustomerId, ProductId = late.ProductId, ProductVariantId = late.TargetId,
            Size = "L", CreatedAt = now,
        };
        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            (await app.Database.GetAppliedMigrationsAsync()).Should().Equal(applied);
            (await app.Orders.AsNoTracking().ToListAsync()).Should().HaveCount(dolu ? 4 : 2).And.OnlyContain(o =>
                o.StockCancellation == null && o.ReturnBatchId == null && o.ReturnedAs == null &&
                o.RefundDamaged == null && o.ReturnEligibleAmount == null);
            (await app.Licenses.AsNoTracking().ToListAsync()).Should().HaveCount(dolu ? 2 : 1)
                .And.OnlyContain(l => l.StockCancellationEnabledAt == null && l.OperatorSectionsEnabledAt != null);
            (await app.Activations.AsNoTracking().ToListAsync()).Should().HaveCount(dolu ? 2 : 1)
                .And.OnlyContain(a => a.AppVersion == CurrentAppVersion && a.OrderReturnsVersionAt == null
                    && a.SalesSyncQueueEmpty == null);
            (await app.OperatorUsers.AsNoTracking().Select(o => o.SectionMask).ToListAsync()).Should().OnlyContain(m => m == 12);

            // Yeni yazıcı: paket, not ve siparişin iade bağı aynı kayıtta.
            var sale = await app.Orders.SingleAsync(o => o.Id == late.SaleId);
            app.ReturnBatches.Add(batch);
            app.PendingExchanges.Add(note);
            sale.ReturnBatchId = batch.Id;
            sale.ReturnedAs = ReturnKind.Exchange;
            sale.ReturnEligibleAmount = 1000m;
            sale.SyncVersion++;
            sale.UpdatedAt = now;
            await app.SaveChangesAsync();
        }

        // Paketin stok özeti, tutarları ve sabit metni ayrı bağlamdan aynen okunur; not açık, hareket yok.
        ReturnBatch stale;
        using (var reader = factory.Services.CreateScope())
        {
            var app = SqlDb(reader);
            (await app.ReturnBatches.AsNoTracking().SingleAsync(r => r.LicenseId == late.LicenseId && r.Id == batch.Id))
                .Should().BeEquivalentTo(batch);
            note.Status.Should().Be(PendingExchangeStatus.Open);
            (await app.PendingExchanges.AsNoTracking().SingleAsync(p => p.Id == note.Id)).Should().BeEquivalentTo(note);
            var sale = await app.Orders.AsNoTracking().SingleAsync(o => o.Id == late.SaleId);
            (sale.ReturnBatchId, sale.ReturnedAs, sale.RefundDamaged, sale.ReturnEligibleAmount, sale.StockCancellation)
                .Should().Be((batch.Id, ReturnKind.Exchange, (bool?)null, 1000m, (StockCancellation?)null));
            stale = await app.ReturnBatches.SingleAsync(r => r.LicenseId == late.LicenseId && r.Id == batch.Id);
        }

        // Aynı yazıcı gönderim alanlarını jetonla günceller; bayat sürümle ikinci yazım reddedilir.
        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            var claimed = await app.ReturnBatches.SingleAsync(r => r.LicenseId == late.LicenseId && r.Id == batch.Id);
            claimed.MessageStatus = ReturnMessageStatus.Claimed;
            claimed.MessageClaimId = Guid.NewGuid();
            claimed.MessageClaimExpiresAt = now.AddMinutes(5);
            claimed.MessageVersion++;
            await app.SaveChangesAsync();
        }
        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            app.ReturnBatches.Attach(stale);
            stale.MessageStatus = ReturnMessageStatus.Claimed;
            stale.MessageClaimId = Guid.NewGuid();
            stale.MessageVersion++;
            await FluentActions.Invoking(() => app.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        }

        // Eski okuyucu yeni satırlar varken de okur: yalnız iade edilen siparişin sürümü ve rowversion'ı ilerledi; not
        // ve paket hareket üretmedi.
        var rowsReturned = await LegacyRows.ReadAsync(db);
        rowsReturned.Should().BeEquivalentTo(rowsLate, o => o.Excluding(r => r.Orders));
        rowsReturned.Orders.Where(o => o.Id != late.SaleId)
            .Should().BeEquivalentTo(rowsLate.Orders.Where(o => o.Id != late.SaleId));
        var returned = rowsReturned.Orders.Single(o => o.Id == late.SaleId);
        returned.Should().BeEquivalentTo(rowsLate.Orders.Single(o => o.Id == late.SaleId),
            o => o.Excluding(x => x.SyncVersion).Excluding(x => x.UpdatedAt).Excluding(x => x.ChangeSeq));
        (returned.SyncVersion, returned.UpdatedAt).Should().Be((2, now));
    }

    [Fact]
    public async Task Not_TekKaynak_AyniVaryantIkiSatir()
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var factory = new RelationalApiFactory(connection);
        Tenant a, b;
        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            a = await Tenant.SeedAsync(app);
            b = await Tenant.SeedAsync(app);
        }

        var replica = Guid.NewGuid();
        var operation = Guid.NewGuid();
        OrderUndoReceipt Receipt(Guid order) => new()
        {
            LicenseId = a.LicenseId, OrderId = order, ReplicaId = replica, OperationId = operation,
            SyncVersion = 1, CancelAccepted = true,
        };
        await SaveAsync(factory, app => app.OrderUndoReceipts.Add(Receipt(a.Orders[0])));
        await RejectedAsync(factory, app => app.OrderUndoReceipts.Add(Receipt(a.Orders[0])), 2627, "PK_OrderUndoReceipts");
        await RejectedAsync(factory, app => app.OrderUndoReceipts.Add(Receipt(b.Orders[0])), 547,
            "FK_OrderUndoReceipts_Orders_LicenseId_OrderId");

        var batchA = a.NewBatch(a.CreditId);
        await SaveAsync(factory, app => app.ReturnBatches.Add(batchA));

        // Aynı lisansta aynı paket ikinci kez yazılamaz; anahtar lisans başına olduğundan başka lisans aynı istemci
        // kimliğini kullanabilir.
        await RejectedAsync(factory, app => app.ReturnBatches.Add(a.NewBatch(null, batchA.Id)), 2627, "PK_ReturnBatches");
        await SaveAsync(factory, app => app.ReturnBatches.Add(b.NewBatch(null, batchA.Id)));
        var onlyB = b.NewBatch(b.CreditId);
        await SaveAsync(factory, app => app.ReturnBatches.Add(onlyB));

        // Alacak hareketi lisans içinde tek pakete bağlanır; başka lisansın hareketine bağlanamaz.
        await RejectedAsync(factory, app => app.ReturnBatches.Add(a.NewBatch(a.CreditId)), 2601,
            "IX_ReturnBatches_LicenseId_CreditTransactionId");
        await RejectedAsync(factory, app => app.ReturnBatches.Add(a.NewBatch(b.CreditId)), 547,
            "FK_ReturnBatches_CustomerBalanceTransactions_LicenseId_CreditTransactionId");

        // Ayrı iki siparişin aynı varyanta iki notu geçerli; aynı kaynak sipariş için ikinci not yazılamaz.
        var first = a.NewNote(batchA.Id, a.Orders[0], a.TargetId);
        var second = a.NewNote(batchA.Id, a.Orders[1], a.TargetId);
        await SaveAsync(factory, app => app.PendingExchanges.AddRange(first, second));
        await RejectedAsync(factory, app => app.PendingExchanges.Add(a.NewNote(batchA.Id, a.Orders[0], a.SoldId)), 2601,
            "IX_PendingExchanges_LicenseId_SourceOrderId");

        // Başka lisansın kaynağı, paketi ve paketi yoluyla notu bağlanamaz.
        await RejectedAsync(factory, app => app.PendingExchanges.Add(a.NewNote(batchA.Id, b.Orders[2], a.TargetId)), 547,
            "FK_PendingExchanges_Orders_LicenseId_SourceOrderId");
        await RejectedAsync(factory, app => app.PendingExchanges.Add(a.NewNote(onlyB.Id, a.Orders[2], a.TargetId)), 547,
            "FK_PendingExchanges_ReturnBatches_LicenseId_BatchId");
        await RejectedAsync(factory, app =>
        {
            var order = app.Orders.Single(o => o.Id == a.Orders[2]);
            order.ReturnBatchId = onlyB.Id;
            order.SyncVersion++;
        }, 547, "FK_Orders_ReturnBatches_LicenseId_ReturnBatchId");

        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            // Not tek başına hareket üretmez: defter tohumdaki girişte kalır; varyantta iki açık not sayılır.
            (await app.StockMovements.AsNoTracking().Where(m => m.LicenseId == a.LicenseId)
                    .Select(m => new { m.ProductVariantId, m.Quantity }).ToListAsync())
                .Should().BeEquivalentTo(new[] { new { ProductVariantId = (Guid?)a.TargetId, Quantity = 5 } });
            (await app.PendingExchanges.CountAsync(p => p.LicenseId == a.LicenseId && p.ProductId == a.ProductId
                && p.ProductVariantId == a.TargetId && p.Status == PendingExchangeStatus.Open)).Should().Be(2);
            (await app.PendingExchanges.CountAsync(p => p.LicenseId == b.LicenseId)).Should().Be(0);

            var order = app.Model.FindEntityType(typeof(Order))!;
            order.FindProperty(nameof(Order.ReturnBatchId))!.IsConcurrencyToken.Should().BeTrue();
            order.FindProperty(nameof(Order.SyncVersion))!.IsConcurrencyToken.Should().BeTrue();
            app.Model.FindEntityType(typeof(PendingExchange))!.FindProperty(nameof(PendingExchange.Status))!
                .IsConcurrencyToken.Should().BeTrue();
        }

        // Tek iade: aynı siparişi iki paket yazamaz; ikinci yazım okuduğu bağ ve sürümle reddedilir.
        var otherA = a.NewBatch(null);
        await SaveAsync(factory, app => app.ReturnBatches.Add(otherA));
        using (var winner = factory.Services.CreateScope())
        using (var loser = factory.Services.CreateScope())
        {
            var first1 = await SqlDb(winner).Orders.SingleAsync(o => o.Id == a.Orders[2]);
            var second1 = await SqlDb(loser).Orders.SingleAsync(o => o.Id == a.Orders[2]);
            first1.ReturnBatchId = batchA.Id;
            first1.SyncVersion++;
            await SqlDb(winner).SaveChangesAsync();
            second1.ReturnBatchId = otherA.Id;
            second1.SyncVersion++;
            await FluentActions.Invoking(() => SqlDb(loser).SaveChangesAsync())
                .Should().ThrowAsync<DbUpdateConcurrencyException>();
        }

        // Lisans silinince (KVKK) paket, not ve sipariş kaskadla gider; aradaki NoAction bağları silmeyi durdurmaz.
        using (var scope = factory.Services.CreateScope())
        {
            var app = SqlDb(scope);
            (await app.Database.ExecuteSqlAsync($"DELETE FROM [Licenses] WHERE [Id] = {a.LicenseId}")).Should().Be(1);
            (await app.ReturnBatches.CountAsync(r => r.LicenseId == a.LicenseId)).Should().Be(0);
            (await app.PendingExchanges.CountAsync(p => p.LicenseId == a.LicenseId)).Should().Be(0);
            (await app.Orders.CountAsync(o => o.LicenseId == a.LicenseId)).Should().Be(0);
            (await app.OrderUndoReceipts.CountAsync(r => r.LicenseId == a.LicenseId)).Should().Be(0);
            (await app.ReturnBatches.Select(r => r.Id).ToListAsync()).Should().BeEquivalentTo([batchA.Id, onlyB.Id]);
        }
    }

    // ────────────────────────────────────────────────────────────────────────────────────────────────────────────────
    // Beklenen şema eklentisi
    // ────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly string[] ExpectedAdditions =
    [
        "Activations.OrderReturnsVersionAt datetimeoffset NULL",
        "Activations.SalesSyncQueueEmpty bit NULL",
        "Licenses.StockCancellationEnabledAt datetimeoffset NULL",
        "Orders.StockCancellation tinyint NULL",
        "Orders.ReturnBatchId uniqueidentifier NULL",
        "Orders.ReturnedAs tinyint NULL",
        "Orders.RefundDamaged bit NULL",
        "Orders.ReturnEligibleAmount decimal(18,2) NULL",
        "OrderUndoReceipts.LicenseId uniqueidentifier NOT NULL",
        "OrderUndoReceipts.OrderId uniqueidentifier NOT NULL",
        "OrderUndoReceipts.ReplicaId uniqueidentifier NOT NULL",
        "OrderUndoReceipts.OperationId uniqueidentifier NOT NULL",
        "OrderUndoReceipts.SyncVersion int NOT NULL",
        "OrderUndoReceipts.CancelAccepted bit NOT NULL",
        "OrderUndoReceipts.IgnoredJson nvarchar(max) NULL",
        "OrderUndoReceipts index PK_OrderUndoReceipts UNIQUE (LicenseId,OrderId,ReplicaId,OperationId)",
        "OrderUndoReceipts fk (LicenseId,OrderId) -> Orders (LicenseId,Id) CASCADE",
        "ReturnBatches.LicenseId uniqueidentifier NOT NULL",
        "ReturnBatches.Id uniqueidentifier NOT NULL",
        "ReturnBatches.WpfCustomerId uniqueidentifier NOT NULL",
        "ReturnBatches.OperatorId uniqueidentifier NULL",
        "ReturnBatches.CreatedAt datetimeoffset NOT NULL",
        "ReturnBatches.OurFault bit NOT NULL",
        "ReturnBatches.ShippingFee decimal(18,2) NULL",
        "ReturnBatches.SettingsVersion int NOT NULL",
        "ReturnBatches.Original decimal(18,2) NOT NULL",
        "ReturnBatches.ReturnFee decimal(18,2) NOT NULL",
        "ReturnBatches.Credit decimal(18,2) NOT NULL",
        "ReturnBatches.StockDelta int NOT NULL",
        "ReturnBatches.WasteZeroCount int NOT NULL",
        "ReturnBatches.WasteMinusOneCount int NOT NULL",
        "ReturnBatches.CreditTransactionId uniqueidentifier NULL",
        "ReturnBatches.MessageText nvarchar(1000) NULL",
        "ReturnBatches.TemplateName nvarchar(200) NULL",
        "ReturnBatches.TemplateLanguageCode nvarchar(16) NULL",
        "ReturnBatches.TemplateParams nvarchar(max) NULL",
        "ReturnBatches.SenderAccountId uniqueidentifier NULL",
        "ReturnBatches.SenderWabaId nvarchar(64) NULL",
        "ReturnBatches.SenderPhoneNumberId nvarchar(64) NULL",
        "ReturnBatches.MessageStatus tinyint NULL",
        "ReturnBatches.MessageClaimId uniqueidentifier NULL",
        "ReturnBatches.MessageClaimExpiresAt datetimeoffset NULL",
        "ReturnBatches.MessageSendStartedAt datetimeoffset NULL",
        "ReturnBatches.ProviderMessageId nvarchar(128) NULL",
        "ReturnBatches.MessageVersion int NOT NULL",
        "PendingExchanges.LicenseId uniqueidentifier NOT NULL",
        "PendingExchanges.Id uniqueidentifier NOT NULL",
        "PendingExchanges.BatchId uniqueidentifier NOT NULL",
        "PendingExchanges.SourceOrderId uniqueidentifier NOT NULL",
        "PendingExchanges.WpfCustomerId uniqueidentifier NOT NULL",
        "PendingExchanges.ProductId uniqueidentifier NOT NULL",
        "PendingExchanges.ProductVariantId uniqueidentifier NOT NULL",
        $"PendingExchanges.Size nvarchar({CatalogLimits.AxisValue}) NULL",
        $"PendingExchanges.Color nvarchar({CatalogLimits.AxisValue}) NULL",
        "PendingExchanges.CreatedAt datetimeoffset NOT NULL",
        "PendingExchanges.Status tinyint NOT NULL",
        "PendingExchanges.ClosedAt datetimeoffset NULL",
        "PendingExchanges.ClosedByOperatorId uniqueidentifier NULL",
        "Orders index AK_Orders_LicenseId_Id UNIQUE (LicenseId,Id)",
        "Orders index IX_Orders_LicenseId_ReturnBatchId (LicenseId,ReturnBatchId) WHERE ([ReturnBatchId] IS NOT NULL)",
        "CustomerBalanceTransactions index AK_CustomerBalanceTransactions_LicenseId_Id UNIQUE (LicenseId,Id)",
        "ReturnBatches index PK_ReturnBatches UNIQUE (LicenseId,Id)",
        "ReturnBatches index IX_ReturnBatches_LicenseId_CreditTransactionId UNIQUE (LicenseId,CreditTransactionId) " +
        "WHERE ([CreditTransactionId] IS NOT NULL)",
        "PendingExchanges index PK_PendingExchanges UNIQUE (LicenseId,Id)",
        "PendingExchanges index IX_PendingExchanges_LicenseId_BatchId (LicenseId,BatchId)",
        "PendingExchanges index IX_PendingExchanges_LicenseId_SourceOrderId UNIQUE (LicenseId,SourceOrderId)",
        "PendingExchanges index IX_PendingExchanges_Open_LicenseId_CreatedAt_Id (LicenseId,CreatedAt,Id) " +
        "WHERE ([Status]=(0))",
        "PendingExchanges index IX_PendingExchanges_Open_LicenseId_ProductId_ProductVariantId " +
        "(LicenseId,ProductId,ProductVariantId) WHERE ([Status]=(0))",
        "Orders fk (LicenseId,ReturnBatchId) -> ReturnBatches (LicenseId,Id) NO_ACTION",
        "ReturnBatches fk (LicenseId) -> Licenses (Id) CASCADE",
        "ReturnBatches fk (LicenseId,CreditTransactionId) -> CustomerBalanceTransactions (LicenseId,Id) NO_ACTION",
        "PendingExchanges fk (LicenseId) -> Licenses (Id) CASCADE",
        "PendingExchanges fk (LicenseId,BatchId) -> ReturnBatches (LicenseId,Id) NO_ACTION",
        "PendingExchanges fk (LicenseId,SourceOrderId) -> Orders (LicenseId,Id) NO_ACTION",
    ];

    // ────────────────────────────────────────────────────────────────────────────────────────────────────────────────
    // Önceki şemanın yazıcısı ve okuyucusu (yalnız G10 öncesi sütunlar)
    // ────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// G10 öncesi imajın yazdığı kadar, açık sütun listeli SQL ile: hesap, lisans (bölüm ve yayın dışı damgalarıyla),
    /// bölüm seçimli eleman, yenileme oturumu, elemana bağlı cihaz, güncel sürümlü masaüstü, eksenli ürün, iptalli
    /// satış, satış, kimlikli ve kimliksiz giriş. Net stok 10 + 3 − 1 + 1 − 1 = 12. Metinler sentetiktir.
    /// </summary>
    private sealed record LegacyWrite(Guid LicenseId, Guid OperatorId, Guid ProductId, Guid SoldId, Guid TargetId,
        Guid CancelledOrderId, Guid SaleId, Guid RequestId)
    {
        public static async Task<LegacyWrite> RunAsync(LicenseDbContext db)
        {
            var now = DateTimeOffset.UtcNow.AddHours(-1);
            Guid account, license, op;
            await using (var conn = new SqlConnection(db.Database.GetConnectionString()))
            {
                await conn.OpenAsync();
                account = await OperatorScopeSeed.CustomerAsync(conn, now);
                license = await OperatorScopeSeed.LicenseAsync(conn, account, now.AddDays(-30), now.AddYears(1), bank: false);
                op = await OperatorScopeSeed.OperatorAsync(conn, license, OperatorRoles.Staff, now, revoked: false);
            }

            var session = Guid.NewGuid();
            var digest = Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()).PadRight(64, '0');
            var device = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE [Licenses] SET [OperatorSectionsEnabledAt] = {now}, [OffBroadcastSalesEnabledAt] = {now}
                WHERE [Id] = {license};
                UPDATE [OperatorUsers] SET [SectionMask] = {12} WHERE [Id] = {op};
                INSERT INTO [OperatorRefreshSessions] ([Id], [OperatorId], [LicenseId], [CustomerId])
                VALUES ({session}, {op}, {license}, {account});
                INSERT INTO [OperatorRefreshTokens] ([TokenHash], [SessionId], [CreatedAt], [ExpiresAt])
                VALUES ({digest}, {session}, {now}, {now.AddDays(1)});
                INSERT INTO [PushDevices] ([Id], [CustomerId], [DeviceId], [Platform], [PushToken], [CreatedAt],
                                           [LastSeenAt], [RegisteredAsOwner], [OperatorId], [BindingId])
                VALUES ({device}, {account}, {$"dev-{Guid.NewGuid():N}"}, {"android"}, {$"fcm-{Guid.NewGuid():N}"},
                        {now}, {now}, {false}, {op}, {Guid.NewGuid()});
                """);
            await PreOrderReturnsRows.InsertActivationAsync(db, Guid.NewGuid(), license, $"hw-{Guid.NewGuid():N}",
                $"pc-{Guid.NewGuid():N}"[..20], now.AddDays(-1), now, CurrentAppVersion);

            var product = Guid.NewGuid();
            var sold = Guid.NewGuid();
            var target = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO [Products] ([Id], [LicenseId], [Code], [Name], [NameSearch], [DefaultPrice], [IsArchived],
                                        [Axis1Name], [CreatedAt], [UpdatedAt])
                VALUES ({product}, {license}, {"A1"}, {"Kazak"}, {"kazak"}, {1000m}, {false}, {"Beden"}, {now}, {now});
                INSERT INTO [ProductVariants] ([Id], [ProductId], [LicenseId], [Barcode], [Axis1Value], [Axis1ValueNorm],
                                               [Axis2ValueNorm], [IsActive], [CreatedAt], [UpdatedAt])
                VALUES ({sold}, {product}, {license}, {Guid.NewGuid().ToString("N")[..12]}, {"M"}, {"m"}, {""}, {true},
                        {now}, {now}),
                       ({target}, {product}, {license}, {Guid.NewGuid().ToString("N")[..12]}, {"L"}, {"l"}, {""}, {true},
                        {now}, {now});
                """);

            var cancelled = NewOrder(license, product, sold, now);
            cancelled.CancelledAt = now.AddMinutes(10);
            cancelled.CancelReason = "iptal";
            cancelled.CancelSetAt = cancelled.CancelledAt;
            cancelled.SyncVersion = 2;
            var sale = NewOrder(license, product, sold, now);
            sale.PrintedAt = now.AddMinutes(5);
            await PreOrderReturnsRows.InsertOrderAsync(db, cancelled);
            await PreOrderReturnsRows.InsertOrderAsync(db, sale);

            var requestId = Guid.NewGuid();
            await InsertMovementAsync(db, license, product, sold, 10, StockMovementReason.Entry, null, requestId, now);
            await InsertMovementAsync(db, license, product, sold, 3, StockMovementReason.Entry, null, null, now);
            await InsertMovementAsync(db, license, product, sold, -1, StockMovementReason.Sale, cancelled.Id, null, now);
            await InsertMovementAsync(db, license, product, sold, 1, StockMovementReason.CancelReturn, cancelled.Id, null,
                now.AddMinutes(10));
            await InsertMovementAsync(db, license, product, sold, -1, StockMovementReason.Sale, sale.Id, null, now);
            return new LegacyWrite(license, op, product, sold, target, cancelled.Id, sale.Id, requestId);
        }

        public static Task<int> InsertMovementAsync(LicenseDbContext db, Guid license, Guid product, Guid variant,
            int quantity, StockMovementReason reason, Guid? order, Guid? requestId, DateTimeOffset at) =>
            db.Database.ExecuteSqlAsync($"""
                INSERT INTO [StockMovements] ([Id], [LicenseId], [ProductId], [ProductVariantId], [Quantity], [Reason],
                                              [OrderId], [OccurredAt], [CreatedAt], [RequestId])
                VALUES ({Guid.NewGuid()}, {license}, {product}, {variant}, {quantity}, {(int)reason}, {order}, {at},
                        {at.AddSeconds(1)}, {requestId})
                """);

        private static Order NewOrder(Guid license, Guid product, Guid variant, DateTimeOffset at) => new()
        {
            Id = Guid.NewGuid(), LicenseId = license, CustomerId = Guid.NewGuid().ToString("N"), Platform = "tiktok",
            Username = $"kullanici-{Guid.NewGuid():N}", MessageText = "A1", Code = "A1", Price = 1000m, AddedAt = at,
            ProductId = product, ProductVariantId = variant, UpdatedAt = at.AddMinutes(1), SyncVersion = 1,
        };
    }

    private static async Task DuplicateEntryRejectedAsync(LicenseDbContext db, LegacyWrite seed)
    {
        Func<Task> again = () => LegacyWrite.InsertMovementAsync(db, seed.LicenseId, seed.ProductId, seed.SoldId, 10,
            StockMovementReason.Entry, null, seed.RequestId, DateTimeOffset.UtcNow);
        var error = await again.Should().ThrowAsync<SqlException>();
        error.Which.Number.Should().Be(2601);
        error.Which.Message.Should().Contain("IX_StockMovements_LicenseId_RequestId");
    }

    private sealed record LegacyLicense(Guid Id, Guid CustomerId, string LicenseKey, DateTimeOffset IssuedAt,
        DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, byte SalesSyncMode, DateTimeOffset? OperatorSectionsEnabledAt,
        DateTimeOffset? OffBroadcastSalesEnabledAt, byte[] RowVersion);

    private sealed record LegacyActivation(Guid Id, Guid LicenseId, string HardwareFingerprint, string? MachineName,
        DateTimeOffset ActivatedAt, DateTimeOffset LastSeenAt, DateTimeOffset? DeactivatedAt, string? AppVersion,
        byte[] RowVersion);

    private sealed record LegacyOperator(Guid Id, Guid LicenseId, string Role, int? SectionMask, DateTimeOffset? RevokedAt);

    private sealed record LegacySession(Guid Id, Guid OperatorId, Guid LicenseId, Guid CustomerId,
        DateTimeOffset? RevokedAt, int Tokens);

    private sealed record LegacyDevice(Guid Id, Guid CustomerId, string Address, bool? RegisteredAsOwner,
        Guid? OperatorId, Guid? BindingId);

    private sealed record LegacyOrder(Guid Id, Guid LicenseId, string CustomerId, Guid? ProductId, Guid? ProductVariantId,
        decimal Price, DateTimeOffset AddedAt, DateTimeOffset? PrintedAt, DateTimeOffset? CancelledAt, string? CancelReason,
        DateTimeOffset? CancelSetAt, DateTimeOffset UpdatedAt, int SyncVersion, Guid? ShipmentId, Guid? OriginReplicaId,
        byte[] ChangeSeq);

    private sealed record LegacyMovement(Guid Id, Guid LicenseId, Guid ProductId, Guid? ProductVariantId, int Quantity,
        int Reason, Guid? OrderId, DateTimeOffset OccurredAt, DateTimeOffset CreatedAt, Guid? RequestId);

    /// <summary>G10 öncesi okuyucunun açık sütun listeleri.</summary>
    private sealed record LegacyRows(LegacyLicense[] Licenses, LegacyActivation[] Activations,
        LegacyOperator[] Operators, LegacySession[] Sessions, LegacyDevice[] Devices, LegacyOrder[] Orders,
        LegacyMovement[] Movements)
    {
        public static async Task<LegacyRows> ReadAsync(LicenseDbContext db) => new(
            await db.Database.SqlQuery<LegacyLicense>($"""
                SELECT [Id], [CustomerId], [LicenseKey], [IssuedAt], [ExpiresAt], [RevokedAt], [SalesSyncMode],
                       [OperatorSectionsEnabledAt], [OffBroadcastSalesEnabledAt], [RowVersion]
                FROM [Licenses]
                """).ToArrayAsync(),
            await db.Database.SqlQuery<LegacyActivation>($"""
                SELECT [Id], [LicenseId], [HardwareFingerprint], [MachineName], [ActivatedAt], [LastSeenAt],
                       [DeactivatedAt], [AppVersion], [RowVersion]
                FROM [Activations]
                """).ToArrayAsync(),
            await db.Database.SqlQuery<LegacyOperator>($"""
                SELECT [Id], [LicenseId], [Role], [SectionMask], [RevokedAt] FROM [OperatorUsers]
                """).ToArrayAsync(),
            await db.Database.SqlQuery<LegacySession>($"""
                SELECT s.[Id], s.[OperatorId], s.[LicenseId], s.[CustomerId], s.[RevokedAt],
                       (SELECT COUNT(*) FROM [OperatorRefreshTokens] t
                        WHERE t.[SessionId] = s.[Id] AND t.[ConsumedAt] IS NULL AND t.[RevokedAt] IS NULL) AS [Tokens]
                FROM [OperatorRefreshSessions] s
                """).ToArrayAsync(),
            await db.Database.SqlQuery<LegacyDevice>($"""
                SELECT [Id], [CustomerId], [PushToken] AS [Address], [RegisteredAsOwner], [OperatorId], [BindingId]
                FROM [PushDevices]
                """).ToArrayAsync(),
            await db.Database.SqlQuery<LegacyOrder>($"""
                SELECT [Id], [LicenseId], [CustomerId], [ProductId], [ProductVariantId], [Price], [AddedAt], [PrintedAt],
                       [CancelledAt], [CancelReason], [CancelSetAt], [UpdatedAt], [SyncVersion], [ShipmentId],
                       [OriginReplicaId], [ChangeSeq]
                FROM [Orders]
                """).ToArrayAsync(),
            await db.Database.SqlQuery<LegacyMovement>($"""
                SELECT [Id], [LicenseId], [ProductId], [ProductVariantId], [Quantity], [Reason], [OrderId], [OccurredAt],
                       [CreatedAt], [RequestId]
                FROM [StockMovements]
                """).ToArrayAsync());
    }

    /// <summary>Göçün eski kayıtlara yazdığı değerlerin ve ürettiği geri alma onaylarının sayısı.</summary>
    private static Task<int> NewValuesAsync(LicenseDbContext db) => db.Database.SqlQuery<int>($"""
        SELECT (SELECT COUNT(*) FROM [Orders]
                WHERE [StockCancellation] IS NOT NULL OR [ReturnBatchId] IS NOT NULL OR [ReturnedAs] IS NOT NULL
                   OR [RefundDamaged] IS NOT NULL OR [ReturnEligibleAmount] IS NOT NULL)
             + (SELECT COUNT(*) FROM [OrderUndoReceipts])
             + (SELECT COUNT(*) FROM [Licenses] WHERE [StockCancellationEnabledAt] IS NOT NULL)
             + (SELECT COUNT(*) FROM [Activations] WHERE [OrderReturnsVersionAt] IS NOT NULL OR [SalesSyncQueueEmpty] IS NOT NULL) AS [Value]
        """).SingleAsync();

    /// <summary>Şemanın karşılaştırılabilir dökümü: sütunlar, indeksler, kısıtlar ve yabancı anahtarlar.</summary>
    private static async Task<List<string>> SchemaAsync(LicenseDbContext db)
    {
        var columns = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(t.name, '.', c.name, ' ', TYPE_NAME(c.user_type_id),
                          CASE WHEN TYPE_NAME(c.user_type_id) = 'decimal' THEN CONCAT('(', c.precision, ',', c.scale, ')')
                               WHEN TYPE_NAME(c.user_type_id) = 'nvarchar'
                                    THEN CONCAT('(', IIF(c.max_length = -1, 'max', CAST(c.max_length / 2 AS varchar(10))), ')')
                               WHEN TYPE_NAME(c.user_type_id) IN ('varchar', 'varbinary', 'binary')
                                    THEN CONCAT('(', IIF(c.max_length = -1, 'max', CAST(c.max_length AS varchar(10))), ')')
                               ELSE '' END,
                          IIF(c.is_nullable = 1, ' NULL', ' NOT NULL'), IIF(c.default_object_id <> 0, ' DEFAULT', ''),
                          IIF(c.is_computed = 1, ' COMPUTED', '')) AS [Value]
            FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id
            """).ToListAsync();
        var indexes = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(t.name, ' index ', i.name, IIF(i.is_unique = 1, ' UNIQUE', ''), ' (',
                          STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal), ')',
                          IIF(i.has_filter = 1, CONCAT(' WHERE ', i.filter_definition), ''),
                          IIF(i.is_disabled = 1, ' DISABLED', '')) AS [Value]
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            GROUP BY t.name, i.name, i.is_unique, i.has_filter, i.filter_definition, i.is_disabled
            """).ToListAsync();
        var checks = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(OBJECT_NAME(parent_object_id), ' check ', name, ' ', definition,
                          IIF(is_disabled = 1 OR is_not_trusted = 1, ' UNTRUSTED', '')) AS [Value]
            FROM sys.check_constraints
            """).ToListAsync();
        var foreignKeys = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(OBJECT_NAME(f.parent_object_id), ' fk (',
                          STRING_AGG(COL_NAME(k.parent_object_id, k.parent_column_id), ',')
                              WITHIN GROUP (ORDER BY k.constraint_column_id), ') -> ',
                          OBJECT_NAME(f.referenced_object_id), ' (',
                          STRING_AGG(COL_NAME(k.referenced_object_id, k.referenced_column_id), ',')
                              WITHIN GROUP (ORDER BY k.constraint_column_id), ') ', f.delete_referential_action_desc,
                          IIF(f.is_disabled = 1 OR f.is_not_trusted = 1, ' UNTRUSTED', '')) AS [Value]
            FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id
            GROUP BY f.object_id, f.parent_object_id, f.referenced_object_id, f.delete_referential_action_desc,
                     f.is_disabled, f.is_not_trusted
            """).ToListAsync();
        return [.. columns.Concat(indexes).Concat(checks).Concat(foreignKeys).Order(StringComparer.Ordinal)];
    }

    // ────────────────────────────────────────────────────────────────────────────────────────────────────────────────
    // Güncel modelle iki lisans
    // ────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Bir lisans: asıl müşteri, eksenli ürünün iki varyantı, üç satış, bir iade alacağı ve hedefte +5 giriş.
    /// Metinler sentetiktir.</summary>
    private sealed record Tenant(Guid LicenseId, Guid CustomerId, Guid ProductId, Guid SoldId, Guid TargetId,
        Guid[] Orders, Guid CreditId)
    {
        public static async Task<Tenant> SeedAsync(LicenseDbContext app)
        {
            var now = DateTimeOffset.UtcNow;
            var account = new Customer
            {
                Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@example.test", Name = Guid.NewGuid().ToString("N"),
                PasswordHash = $"hash-{Guid.NewGuid():N}", CreatedAt = now,
            };
            var license = new License
            {
                Id = Guid.NewGuid(), LicenseKey = $"key-{Guid.NewGuid():N}", CustomerId = account.Id, SkuCode = "STD",
                ActivationSlots = 1, IssuedAt = now.AddDays(-1), ExpiresAt = now.AddYears(1),
            };
            var customer = new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "tiktok", Username = $"m{Guid.NewGuid():N}",
                UpdatedAt = now,
            };
            var product = new Product
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, Code = "A1", Name = "Kazak", Axis1Name = "Beden",
                CreatedAt = now, UpdatedAt = now,
            };
            ProductVariant Variant(string size) => new()
            {
                Id = Guid.NewGuid(), ProductId = product.Id, LicenseId = license.Id, Axis1Value = size,
                Barcode = Guid.NewGuid().ToString("N")[..12], CreatedAt = now, UpdatedAt = now,
            };
            var sold = Variant("M");
            var target = Variant("L");
            var orders = Enumerable.Range(0, 3).Select(_ => new Order
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, CustomerId = customer.Id.ToString("N"), Platform = "tiktok",
                Username = customer.Username, MessageText = "A1", Code = "A1", Price = 1000m, AddedAt = now,
                UpdatedAt = now, SyncVersion = 1, ProductId = product.Id, ProductVariantId = sold.Id,
            }).ToArray();
            var credit = new CustomerBalanceTransaction
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = customer.Id, Amount = 850m,
                OriginalAmount = 1000m, ShippingDeducted = 150m, Kind = "refund-net", CreatedByCustomerId = account.Id,
                CreatedAt = now,
            };
            app.Customers.Add(account);
            app.Licenses.Add(license);
            app.WpfCustomerProjections.Add(customer);
            app.Products.Add(product);
            app.ProductVariants.AddRange(sold, target);
            app.Orders.AddRange(orders);
            app.CustomerBalanceTransactions.Add(credit);
            app.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, ProductId = product.Id, ProductVariantId = target.Id,
                Quantity = 5, Reason = StockMovementReason.Entry, OccurredAt = now, CreatedAt = now,
            });
            await app.SaveChangesAsync();
            return new Tenant(license.Id, customer.Id, product.Id, sold.Id, target.Id, [.. orders.Select(o => o.Id)],
                credit.Id);
        }

        public ReturnBatch NewBatch(Guid? credit, Guid? id = null) => new()
        {
            LicenseId = LicenseId, Id = id ?? Guid.NewGuid(), WpfCustomerId = CustomerId, CreatedAt = DateTimeOffset.UtcNow,
            Original = 1000m, ReturnFee = 150m, Credit = credit is null ? 0m : 850m, CreditTransactionId = credit,
        };

        public PendingExchange NewNote(Guid batch, Guid source, Guid variant) => new()
        {
            LicenseId = LicenseId, Id = Guid.NewGuid(), BatchId = batch, SourceOrderId = source,
            WpfCustomerId = CustomerId, ProductId = ProductId, ProductVariantId = variant, Size = "L",
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    private static async Task SaveAsync(RelationalApiFactory factory, Action<LicenseDbContext> change)
    {
        using var scope = factory.Services.CreateScope();
        var app = SqlDb(scope);
        change(app);
        await app.SaveChangesAsync();
    }

    private static async Task RejectedAsync(RelationalApiFactory factory, Action<LicenseDbContext> change, int number,
        string constraint)
    {
        var error = await FluentActions.Invoking(() => SaveAsync(factory, change)).Should().ThrowAsync<DbUpdateException>();
        var sqlError = error.Which.InnerException.Should().BeOfType<SqlException>().Which;
        sqlError.Number.Should().Be(number, constraint);
        sqlError.Message.Should().Contain(constraint);
    }

    private static LicenseDbContext SqlDb(IServiceScope scope)
    {
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        return db;
    }
}
