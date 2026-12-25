using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Returns;

/// <summary>
/// G28: iade paketi, teslim, fiziksel dönüş ve fire, tek alacak, değişim notu, stok özeti ve bildirim niyeti tek SQL
/// işleminde kesinleşir (iade planı 2026-12-16 G28; değişim v1 = iade + not). HTTP'den bağımsız: servis kendi kapsamında
/// çağrılır, sonuç ayrı bağlamdan okunur. Örnek ürün 1000 ₺, dönüş ücreti 150 ₺; hedef bedende panelin mal kabulüyle 5
/// adet. Lisansın iade kuralı açıktır (damga dolu).
///
/// <para>Neden gerçek SQL Server: paylaşımlı ve özel ürün yapısı kilitleri (<c>sp_getapplock</c>), koşullu sipariş
/// güncellemesi ve işlemin bütünüyle geri alınması InMemory'de görünmez. Yarışlar sırayla kurulur (kaydın hemen öncesinde
/// ya da kilit başka bağlantıda tutulurken), zamanlamayla değil. Kişisel veri yok: müşteri, kullanıcı adı, hat ve eleman
/// kimlikleri üretilir.</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ReturnServiceTests : IAsyncLifetime
{
    private const decimal Price = 1000m;
    private const decimal Fee = 150m;
    private const string TargetSize = "L";

    private readonly SqlServerContainerFixture _sql;
    private ReturnFactory _factory = null!;

    public ReturnServiceTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync() => _factory = new ReturnFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _factory.LockedRead.Disarm();
        _factory.Faults.Disarm();
        _factory.Locks.Active = false;
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Kaydet_HepYaDaHic()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var a = await SaleAsync(s);
        var b = await SaleAsync(s);
        var c = await SaleAsync(s);

        // Geçerli + bayat satır: hiçbir şey yazılmaz.
        await RefusedAsync(s, Request(s, Line(a, ReturnKind.Exchange, target: s.Target), Line(b, ReturnKind.Refund, version: 0)),
            ReturnService.CodeStale);
        // Ayar sürümü bayat.
        await RefusedAsync(s, Request(s, Line(a, ReturnKind.Refund)) with { SettingsVersion = s.SettingsVersion + 1 },
            ReturnService.CodeStale);
        // Biçim: satır tekrarı ve eksik hata yanıtı işlem açılmadan reddedilir.
        await InvalidAsync(s, Request(s, Line(a, ReturnKind.Refund), Line(a, ReturnKind.Refund)), ReturnService.CodeDuplicateLine);
        await InvalidAsync(s, Request(s, Line(a, ReturnKind.Refund)) with { OurFault = null }, ReturnService.CodeInvalidRequest);
        await InvalidAsync(s, Request(s, Line(a, ReturnKind.Refund, target: s.Target)), ReturnService.CodeInvalidRequest);
        await InvalidAsync(s, Request(s, Line(a, ReturnKind.Damaged)), ReturnPricing.CodeInvalidDamageAnswer);

        // İade kuralı kapalı lisansta yeni paket yazılmaz.
        await SetStampAsync(s, null);
        await RefusedAsync(s, Request(s, Line(a, ReturnKind.Refund)), ReturnService.CodeReturnsDisabled);
        await SetStampAsync(s, DateTimeOffset.UtcNow.AddHours(-1));

        // Notun, hareketin ya da son yazımın hatası: tamamı geri alınır, kilit sızmaz.
        var request = Request(s, Line(a, ReturnKind.Exchange, target: s.Target), Line(b, ReturnKind.Damaged, refund: true));
        foreach (var fault in new[] { "PendingExchanges", "StockMovements", null })
        {
            var before = await SnapshotAsync(s);
            if (fault is null) _factory.Faults.Save.Armed = true;
            else _factory.Faults.FailWriteOf(fault);
            var act = () => SaveAsync(s, request);
            (await act.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("Test:", "enjekte edilen hata");
            _factory.Faults.Disarm();
            (await SnapshotAsync(s)).Should().BeEquivalentTo(before, $"{fault ?? "son yazım"} hatasında hiçbiri kalmaz");
            await ProductsFreeAsync(s, s.Product);
        }

        // Aynı paket kimliği hatasız yeniden denenir: bir kez kesinleşir.
        var saved = await SaveAsync(s, request);
        saved.BatchId.Should().Be(request.BatchId);
        saved.Totals.Should().Be(new ReturnTotals(2 * Price, Fee, 2 * Price - Fee));
        saved.StockSummary.Should().Be(new ReturnStockSummary(1, 1, 0));
        saved.ExchangeNoteIds.Should().ContainSingle();
        (await ReservedAsync(s)).Should().Be(1);

        // Aynı paketin ikinci kaydı ve işlenmiş satırı içeren başka paket: 409, yazım yok.
        await RefusedAsync(s, request, ReturnService.CodeBatchExists);
        await RefusedAsync(s, Request(s, Line(c, ReturnKind.Refund), Line(a, ReturnKind.Refund, version: 2)),
            ReturnService.CodeAlreadyReturned);
        (await StoredBatchAsync(s, request.BatchId)).Should().BeEquivalentTo(new
        {
            Original = 2 * Price, ReturnFee = Fee, Credit = 2 * Price - Fee, StockDelta = 1, WasteZeroCount = 1,
            WasteMinusOneCount = 0, ShippingFee = (decimal?)Fee,
        });
    }

    [Fact]
    public async Task KayitOncesiBirlesme_EskiMusteriyeAlacakYazilmaz()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var other = Guid.NewGuid();
        await s.Kit.SeedProjectionAsync(other);
        var order = await SaleAsync(s);
        // Birleşme kargo kilitlerinden sonra, kişinin kilit altındaki okumasından önce (birleşik müşteri spec'i
        // 2026-12-21 §7.3). Kilitli okumadan sonra birleşme işlemin sonunu bekler: HOLDLOCK projeksiyonu tutar.
        _factory.LockedRead.Once(_ => s.Kit.WithDbAsync(async db =>
        {
            (await db.WpfCustomerProjections.SingleAsync(p => p.Id == s.Customer)).MergedIntoId = other;
            await new CustomerIdentityMerger(db).RepointReferencesAsync(s.Kit.LicenseId, s.Customer, other, default);
        }));
        await RefusedAsync(s, Request(s, Line(order, ReturnKind.Refund)), ReturnService.CodeStale);
        _factory.LockedRead.Fired.Should().BeTrue();
        (await s.Kit.OrderAsync(order.Id)).CustomerId.Should().Be(other.ToString("N"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KayitSirasindaFiyatDegisti_PaketGeriAlinir(bool versioned)
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var order = await SaleAsync(s);
        var request = Request(s, Line(order, ReturnKind.Refund));
        _factory.Hook.Once(() => s.Kit.WithDbAsync(async db =>
        {
            var sale = await db.Orders.SingleAsync(o => o.Id == order.Id);
            sale.PaidPrice = sale.Price;
            sale.Price = 1200m;
            sale.PriceCorrectedAt = DateTimeOffset.UtcNow;
            if (versioned) sale.SyncVersion++;
        }));

        var act = () => SaveAsync(s, request);
        (await act.Should().ThrowAsync<ReturnConflictException>()).Which.Code.Should().Be(ReturnService.CodeStale);
        var current = await s.Kit.OrderAsync(order.Id);
        current.Price.Should().Be(1200m);
        current.ReturnBatchId.Should().BeNull();
        var rejected = await SnapshotAsync(s);
        (rejected.Batches, rejected.Transactions).Should().Be((0, 0));
        rejected.Balances.Should().BeEmpty();
        (await s.Kit.MovementsAsync(order.Id)).Should().ContainSingle();

        var saved = await SaveAsync(s, request with { Lines = [Line(current, ReturnKind.Refund)] });
        saved.Totals.Should().Be(new ReturnTotals(1200m, Fee, 1200m - Fee));
        (await s.Kit.OrderAsync(order.Id)).ReturnEligibleAmount.Should().Be(1200m);
    }

    [Fact]
    public async Task KayitOncesiOdemeGeriAlindi_MatrahDegismez()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var (order, payment) = await PaidSaleAsync(s);
        _factory.Hook.Once(() => RevokeAsync(s, payment));
        var saved = await SaveAsync(s, Request(s, Line(order, ReturnKind.Refund)));
        saved.Totals.Should().Be(new ReturnTotals(Price, Fee, Price - Fee));
        (await s.Kit.OrderAsync(order.Id)).ReturnEligibleAmount.Should().Be(Price);
    }

    private static async Task<(Order Order, Guid Payment)> PaidSaleAsync(Setup s)
    {
        var at = Kit.StartedAt.AddHours(1);
        var order = await SaleAsync(s, o => o.ShipmentSetAt = at);
        var payment = Guid.NewGuid();
        await s.Kit.WithDbAsync(db =>
        {
            db.Payments.Add(new Payment
            {
                Id = payment, LicenseId = s.Kit.LicenseId, WpfCustomerId = s.Customer, Amount = Price,
                ReferansNo = Guid.NewGuid().ToString("N"), PaidAt = at, ApprovedAt = at, CreatedAt = at, UpdatedAt = at,
                Status = PaymentStatus.Approved, ApprovalSource = PaymentApprovalSource.BankHuman,
            });
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = Guid.NewGuid(), PaymentId = payment, LicenseId = s.Kit.LicenseId, CustomerKey = order.CustomerId,
                State = PaymentShipmentStepState.Bound, Version = 1, CreatedAt = at, StateChangedAt = at,
                Orders = [new PaymentShipmentStepOrder
                {
                    OrderId = order.Id, LicenseId = s.Kit.LicenseId, PriceAtApproval = Price,
                    BoundShipmentId = order.ShipmentId, BoundSetAt = at,
                }],
            });
            return Task.CompletedTask;
        });
        return (order, payment);
    }

    private static Task RevokeAsync(Setup s, Guid payment) => s.Kit.WithDbAsync(async db =>
    {
        var row = await db.Payments.SingleAsync(p => p.Id == payment);
        row.Status = PaymentStatus.Pending;
        row.ApprovedAt = null;
        row.ApprovalSource = null;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HavuzKapali_AlacaksizDegisimdeBakiyeDegisirsePaketGeriAlinir(bool existing)
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var order = await SaleAsync(s, o => o.Price = 0m);
        Task IncreaseAsync(decimal amount) => s.Kit.WithDbAsync(async db =>
        {
            var row = await db.CustomerBalances.SingleOrDefaultAsync(b => b.WpfCustomerId == s.Customer);
            if (row is null)
            {
                row = new CustomerBalance { Id = Guid.NewGuid(), LicenseId = s.Kit.LicenseId, WpfCustomerId = s.Customer };
                db.CustomerBalances.Add(row);
            }
            row.Balance += amount;
            row.UpdatedAt = DateTimeOffset.UtcNow;
        });
        if (existing) await IncreaseAsync(200m);
        var before = await SnapshotAsync(s);
        _factory.Hook.Once(() => IncreaseAsync(100m));
        var request = Request(s, Line(order, ReturnKind.Exchange, target: s.Target));
        var act = () => SaveAsync(s, request);
        (await act.Should().ThrowAsync<ReturnConflictException>()).Which.Code.Should().Be(ReturnService.CodeStale);
        (await SnapshotAsync(s)).Should().BeEquivalentTo(before with { Balances = [existing ? 300m : 100m] });

        var retried = await SaveAsync(s, request);
        retried.Totals.Credit.Should().Be(0m);
        retried.Message.Should().Be(ReturnMessage.ExchangeBody.Replace("{{1}}", existing ? "300" : "100"));
    }

    [Fact]
    public async Task AyniHavuz_IkinciIadeIlkYazimdanOnceSiralanir()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var other = Guid.NewGuid();
        await s.Kit.SeedProjectionAsync(other);
        var (product, variant) = await s.Kit.SeedVariantAsync();
        var file = await s.Kit.SeedShipmentAsync(other.ToString("N"), ShipmentStatus.Shipped, Price, false);
        var second = s with { Customer = other, Shipment = file.Id, Product = product, Source = variant };
        var firstRequest = Request(s, Line(await SaleAsync(s), ReturnKind.Exchange, target: s.Target));
        var secondRequest = Request(second, Line(await SaleAsync(second), ReturnKind.Refund));
        await s.Kit.WithDbAsync(async db =>
        {
            var group = Guid.NewGuid().ToString("N");
            (await db.Licenses.SingleAsync(l => l.Id == s.Kit.LicenseId)).PersonBalancePoolSince = Kit.StartedAt;
            foreach (var row in await db.WpfCustomerProjections.Where(p => p.Id == s.Customer || p.Id == other).ToListAsync())
            {
                row.GroupId = group;
                db.CustomerBalances.Add(new CustomerBalance
                {
                    Id = Guid.NewGuid(), LicenseId = s.Kit.LicenseId, WpfCustomerId = row.Id,
                    Balance = 200m, UpdatedAt = Kit.StartedAt,
                });
            }
        });

        // RCSI'da ilk iade kayda geldiğinde ikinci bağlantı henüz bakiyeye yazamamalı. Birleşik müşteri (spec 2026-12-21
        // §7.3): iki paket aynı kişinindir, kişinin kargo kilitleri tek çağrıda alınır; ikinci paket bakiyeye varmadan
        // kargo kilidinde bekler ve 409 stale alır. İki paketin çapası da kişinin temsil satırıdır (A4).
        _factory.Hook.Once(async () =>
        {
            var attempt = () => SaveAsync(second, secondRequest);
            (await attempt.Should().ThrowAsync<ReturnConflictException>()).Which.Code
                .Should().Be(SalesCommandRejection.CodeStale);
        });
        (await SaveAsync(s, firstRequest)).Message.Should().Be(ReturnMessage.ExchangeBody.Replace("{{1}}", "1250"));
        (await SaveAsync(second, secondRequest)).Totals.Credit.Should().Be(850m);
        var final = await SnapshotAsync(s);
        final.Balances.Should().BeEquivalentTo([200m + 850m + 850m, 200m], "iki alacak da temsil satırına");
        final.Batches.Should().Be(2);
        final.Transactions.Should().Be(2);
    }

    [Fact]
    public async Task KayitSonrasiKilitlenme_409BayatVeTamGeriAlma()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var request = Request(s, Line(await SaleAsync(s), ReturnKind.Exchange, target: s.Target));
        _factory.Faults.Save.Deadlock = true;
        await RefusedAsync(s, request, ReturnService.CodeStale);
        (await SaveAsync(s, request)).Totals.Credit.Should().Be(850m);
    }

    [Fact]
    public async Task SonOkumadanSonraHavuzDegisti_MesajSabitlenmez()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var other = Guid.NewGuid();
        await s.Kit.SeedProjectionAsync(other);
        var order = await SaleAsync(s);
        await s.Kit.WithDbAsync(async db =>
        {
            var group = Guid.NewGuid().ToString("N");
            foreach (var member in await db.WpfCustomerProjections.Where(p => p.Id == s.Customer || p.Id == other).ToListAsync())
                member.GroupId = group;
            (await db.Licenses.SingleAsync(l => l.Id == s.Kit.LicenseId)).PersonBalancePoolSince = Kit.StartedAt;
            db.CustomerBalances.Add(new CustomerBalance
            {
                Id = Guid.NewGuid(), LicenseId = s.Kit.LicenseId, WpfCustomerId = other, Balance = 200m, UpdatedAt = Kit.StartedAt,
            });
        });
        var before = await SnapshotAsync(s);
        _factory.Hook.Once(() => s.Kit.WithDbAsync(async db =>
        {
            var row = await db.CustomerBalances.SingleAsync(b => b.WpfCustomerId == other);
            row.Balance += 100m;
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }));
        var request = Request(s, Line(order, ReturnKind.Exchange, target: s.Target));
        var act = () => SaveAsync(s, request);
        (await act.Should().ThrowAsync<ReturnConflictException>()).Which.Code.Should().Be(ReturnService.CodeStale);
        (await SnapshotAsync(s)).Should().BeEquivalentTo(before with { Balances = [300m] });
    }

    /// <summary>
    /// Müşterinin bakiye satırı yokken paket alacağı yeni satırla yazar. Kayıttan hemen önce başka bağlantı aynı satırı
    /// açarsa tekil <c>(LicenseId, WpfCustomerId)</c> indeksi paketi reddeder: var olan satırın jeton yarışı gibi 409
    /// <c>return-stale</c>; paket, alacak, hareket ve not yazılmaz, kilit sızmaz. Aynı paket yeniden denenince alacak
    /// açılan satıra eklenir.
    /// </summary>
    [Fact]
    public async Task IlkBakiyeSatiriYarisi_409Bayat()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var a = await SaleAsync(s);
        var request = Request(s, Line(a, ReturnKind.Refund));
        var before = await SnapshotAsync(s);
        before.Balances.Should().BeEmpty("ön koşul: müşterinin bakiye satırı yok");

        _factory.Hook.Once(() => s.Kit.WithDbAsync(db =>
        {
            db.CustomerBalances.Add(new CustomerBalance
            {
                Id = Guid.NewGuid(), LicenseId = s.Kit.LicenseId, WpfCustomerId = s.Customer, Balance = 0m,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        }));
        var act = () => SaveAsync(s, request);
        (await act.Should().ThrowAsync<ReturnConflictException>()).Which.Code.Should().Be(ReturnService.CodeStale);
        (await SnapshotAsync(s)).Should().BeEquivalentTo(before with { Balances = [0m] },
            "yalnız öbür bağlantının açtığı satır kalır");
        await ProductsFreeAsync(s, s.Product);

        var saved = await SaveAsync(s, request);
        saved.Totals.Should().Be(new ReturnTotals(Price, Fee, Price - Fee));
        (await SnapshotAsync(s)).Balances.Should().Equal(Price - Fee);
    }

    [Fact]
    public async Task Iade_SatildiKalir()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var line = await SeedWhatsAppAsync(s);
        var refund = await SaleAsync(s);
        var paidDamage = await SaleAsync(s);
        var keptDamage = await SaleAsync(s);
        var cancelled = await SaleAsync(s, Cancelled(StockCancellation.AfterShipment));
        var cancelledOnly = await SaleAsync(s, Cancelled(StockCancellation.AfterShipment));
        var before = await SnapshotAsync(s);
        var sales = await SaleCountAsync(s);

        // Bir normal iade, iki hasar yanıtı ve iptalli teslim: 1000 + 1000 − 150 = 1850, tek hareket.
        var mixed = await SaveAsync(s, Request(s,
            Line(refund, ReturnKind.Refund),
            Line(paidDamage, ReturnKind.Damaged, refund: true),
            Line(keptDamage, ReturnKind.Damaged, refund: false),
            Line(cancelled, ReturnKind.Refund)));
        mixed.Totals.Should().Be(new ReturnTotals(2 * Price, Fee, 1850m));
        mixed.StockSummary.Should().Be(new ReturnStockSummary(2, 2, 0), "iki +1 iade ve satış düşümü kalan iki 0 fire");
        mixed.ExchangeNoteIds.Should().BeEmpty();
        mixed.Message.Should().Be(ReturnMessage.RefundBody.Replace("{{1}}", "1850"));
        mixed.MessageStatus.Should().Be("Pending", "lisansın hattı bağlı");
        (await StoredBatchAsync(s, mixed.BatchId)).Should().BeEquivalentTo(new
        {
            SenderAccountId = (Guid?)line.Id, SenderWabaId = line.WabaId, SenderPhoneNumberId = line.PhoneNumberId,
            MessageStatus = (ReturnMessageStatus?)ReturnMessageStatus.Pending, TemplateName = ReturnMessage.RefundTemplate,
            TemplateParams = new[] { "1850" }, MessageText = mixed.Message,
        });

        // Satış iptal edilmez: iptal alanları, fiyat ve satış düşümleri aynı; yeni satış, yayın, kargo ya da ödeme yok.
        var after = await SnapshotAsync(s);
        after.Orders.Select(o => (o.Id, o.CancelledAt, o.Price))
            .Should().BeEquivalentTo(before.Orders.Select(o => (o.Id, o.CancelledAt, o.Price)));
        (after.Sessions, after.Shipments, after.Requests, after.Payments, after.Orders.Count)
            .Should().Be((before.Sessions, before.Shipments, before.Requests, before.Payments, before.Orders.Count));
        (await SaleCountAsync(s)).Should().Be(sales);
        (await TransactionsAsync(s)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Amount = 1850m, OriginalAmount = (decimal?)(2 * Price), ShippingDeducted = (decimal?)Fee, Kind = "refund-net",
            CreatedByCustomerId = s.Kit.CustomerId,
        });
        var returned = await s.Kit.OrderAsync(refund.Id);
        returned.Should().BeEquivalentTo(new
        {
            ReturnBatchId = (Guid?)mixed.BatchId, ReturnedAs = (ReturnKind?)ReturnKind.Refund, SyncVersion = 2,
            CancelledAt = (DateTimeOffset?)null, ReturnEligibleAmount = (decimal?)Price,
        });
        (await s.Kit.OrderAsync(keptDamage.Id)).RefundDamaged.Should().BeFalse();

        // İptal nedeniyle alacaksız teslim: hat bağlı olsa da mesaj ve niyet yok, bakiye hareketi yok.
        var silent = await SaveAsync(s, Request(s, Line(cancelledOnly, ReturnKind.Refund)));
        silent.Totals.Should().Be(new ReturnTotals(0m, 0m, 0m));
        silent.StockSummary.Should().Be(new ReturnStockSummary(1, 0, 0));
        silent.Message.Should().BeNull();
        silent.MessageStatus.Should().BeNull();
        (await StoredBatchAsync(s, silent.BatchId)).Should().BeEquivalentTo(new
        {
            MessageText = (string?)null, TemplateName = (string?)null, SenderAccountId = (Guid?)null,
            MessageStatus = (ReturnMessageStatus?)null, CreditTransactionId = (Guid?)null, ShippingFee = (decimal?)null,
        });
        (await TransactionsAsync(s)).Should().ContainSingle();
        (await s.Kit.OrderAsync(cancelledOnly.Id)).CancelledAt.Should().Be(cancelledOnly.CancelledAt);
    }

    [Theory]
    [InlineData(SalesSyncMode.On)]
    [InlineData(SalesSyncMode.Off)]
    public async Task Degisim_YalnizNot_KipBagimsiz(SalesSyncMode mode)
    {
        var s = await SeedAsync(mode);
        var first = await SaleAsync(s);
        var second = await SaleAsync(s);
        var third = await SaleAsync(s);
        var targetMoves = await MovementCountAsync(s, s.Target);
        var before = await SnapshotAsync(s);
        (await ReservedAsync(s)).Should().Be(0);

        // 1000 ₺ değişim: kaynak +1, hedef 5 sabit, tek +850 ₺, tek açık not.
        var one = await SaveAsync(s, Request(s, Line(first, ReturnKind.Exchange, target: s.Target)));
        one.Totals.Should().Be(new ReturnTotals(Price, Fee, 850m));
        one.StockSummary.Should().Be(new ReturnStockSummary(1, 0, 0));
        one.ExchangeNoteIds.Should().ContainSingle();
        one.Message.Should().Be(ReturnMessage.ExchangeBody.Replace("{{1}}", "850"));
        one.MessageStatus.Should().Be("CopyOnly", "lisansın hattı yok");
        (await QuantityAsync(s, s.Source)).Should().Be(-2, "üç satış, bir dönüş");
        (await QuantityAsync(s, s.Target)).Should().Be(5);
        (await MovementCountAsync(s, s.Target)).Should().Be(targetMoves, "not hedefte hareket yazmaz");
        (await ReservedAsync(s)).Should().Be(1);
        (await TransactionsAsync(s)).Should().ContainSingle().Which.Amount.Should().Be(850m);
        var note = (await NotesAsync(s)).Should().ContainSingle().Subject;
        note.Should().BeEquivalentTo(new
        {
            Id = one.ExchangeNoteIds[0], BatchId = one.BatchId, SourceOrderId = first.Id, WpfCustomerId = s.Customer,
            ProductId = s.Product, ProductVariantId = s.Target, Size = TargetSize, Status = PendingExchangeStatus.Open,
        });

        // İki değişim: iki not, tek 1850 ₺ alacak; kart toplamı 2700.
        var two = await SaveAsync(s, Request(s,
            Line(second, ReturnKind.Exchange, target: s.Target), Line(third, ReturnKind.Exchange, target: s.Target)));
        two.Totals.Should().Be(new ReturnTotals(2 * Price, Fee, 1850m));
        two.StockSummary.Should().Be(new ReturnStockSummary(2, 0, 0));
        two.ExchangeNoteIds.Should().HaveCount(2);
        two.Message.Should().Be(ReturnMessage.ExchangeBody.Replace("{{1}}", "2700"));
        (await TransactionsAsync(s)).Select(t => t.Amount).Should().BeEquivalentTo(new[] { 850m, 1850m });
        (await QuantityAsync(s, s.Target)).Should().Be(5);
        (await MovementCountAsync(s, s.Target)).Should().Be(targetMoves);
        (await ReservedAsync(s)).Should().Be(3);

        // Yeni satış, yayın, kargo ya da ödeme yok; iptal yok.
        var after = await SnapshotAsync(s);
        (after.Sessions, after.Shipments, after.Requests, after.Payments, after.Orders.Count)
            .Should().Be((before.Sessions, before.Shipments, before.Requests, before.Payments, before.Orders.Count));
        after.Orders.Should().OnlyContain(o => o.CancelledAt == null);

        // Notun sonradan kapanması ilk siparişi iptal etmez, defteri değiştirmez.
        var moves = await MovementCountAsync(s, null);
        using (var scope = _factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<PendingExchangeService>()
                .CloseAsync(s.Kit.LicenseId, note.Id, PendingExchangeStatus.Dispatched, null, CancellationToken.None))
                .Should().Be(PendingExchangeStatus.Dispatched);
        (await s.Kit.OrderAsync(first.Id)).Should().BeEquivalentTo(new
        {
            CancelledAt = (DateTimeOffset?)null, StockCancellation = (StockCancellation?)null,
            ReturnBatchId = (Guid?)one.BatchId, SyncVersion = 2,
        });
        (await MovementCountAsync(s, null)).Should().Be(moves);
        (await ReservedAsync(s)).Should().Be(2);
    }

    [Fact]
    public async Task Iade_IkiUrun_TersSira_YapiCakismasi()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var (second, secondVariant) = await s.Kit.SeedVariantAsync();
        var (third, thirdVariant) = await s.Kit.SeedVariantAsync();
        var expected = new[] { s.Product, second, third }.Order()
            .Select(id => $"orderdeck:product-structure:{s.Kit.LicenseId:N}:{id:N}")
            .ToArray();

        // Eski hareketi üçüncü ürüne bağlı sipariş: bu ürün de aynı kilit kümesine girer.
        async Task<(Order Own, Order Moved)> PairAsync()
        {
            var own = await SaleAsync(s);
            var moved = await SaleAsync(s, o =>
            {
                o.ProductId = second;
                o.ProductVariantId = secondVariant;
            }, sale: false);
            await MovementAsync(s, moved, third, thirdVariant, -1, StockMovementReason.Sale);
            return (own, moved);
        }

        // İki giriş sırası, aynı sıralı kilitler; katalog okuması bütün kilitlerden sonra. Başka bağlantıdaki satış aynı
        // ürünü paylaşımlı tutarken iade de alır.
        var (a, b) = await PairAsync();
        await using (var sale = await HoldAsync(s, s.Product, ProductLockMode.Shared))
        {
            sale.Should().NotBeNull("satış paylaşımlı kilidi aldı");
            var forward = await RecordedSaveAsync(s, Request(s,
                Line(a, ReturnKind.Exchange, target: s.Target), Line(b, ReturnKind.Refund)));
            forward.Locks.Should().Equal(expected);
            forward.Result.StockSummary.Should().Be(new ReturnStockSummary(2, 0, 0));
        }
        (await QuantityAsync(s, thirdVariant, third)).Should().Be(0, "eski bağın düşümü iadeyle kapanır");

        var (c, d) = await PairAsync();
        var hookRan = false;
        _factory.Hook.Once(async () =>
        {
            _factory.Locks.Active = false;
            // İade kilitleri tutarken: özel kilit alınamaz, paylaşımlı alınır, hedefi pasifleştirme 409.
            await using (var exclusive = await HoldAsync(s, s.Product, ProductLockMode.Exclusive))
                exclusive.Should().BeNull();
            await using (var shared = await HoldAsync(s, second, ProductLockMode.Shared))
                shared.Should().NotBeNull();
            using var put = await DeactivateTargetAsync(s);
            put.StatusCode.Should().Be(HttpStatusCode.Conflict, await put.Content.ReadAsStringAsync());
            hookRan = true;
        });
        var reverse = await RecordedSaveAsync(s, Request(s,
            Line(d, ReturnKind.Refund), Line(c, ReturnKind.Exchange, target: s.Target)));
        hookRan.Should().BeTrue();
        reverse.Locks.Should().Equal(expected, "giriş sırası kilit sırasını değiştirmez");
        (await TargetActiveAsync(s)).Should().BeTrue();

        // Katalog özel kilidi tutarken iade 409; paket, alacak, not, hareket ve bildirim yok, kilit sızmaz.
        var (e, f) = await PairAsync();
        foreach (var busy in new[] { s.Product, second, third })
        {
            var before = await SnapshotAsync(s);
            await using (var catalog = await HoldAsync(s, busy, ProductLockMode.Exclusive))
            {
                catalog.Should().NotBeNull();
                var act = () => SaveAsync(s, Request(s,
                    Line(f, ReturnKind.Refund), Line(e, ReturnKind.Exchange, target: s.Target)));
                (await act.Should().ThrowAsync<ReturnConflictException>()).Which.Code
                    .Should().Be(SalesCommandRejection.CodeStale);
            }
            (await SnapshotAsync(s)).Should().BeEquivalentTo(before);
            await ProductsFreeAsync(s, s.Product, second, third);
        }

        // İade bitince pasifleştirme geçer.
        using (var put = await DeactivateTargetAsync(s))
            put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PaketOzeti_GercekHareketler()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var staff = await SeedOperatorAsync(s);
        var compensatedDamage = await CompensatedAsync(s);
        var plainDamage = await SaleAsync(s);
        var compensatedRefund = await CompensatedAsync(s);
        var plainRefund = await SaleAsync(s);
        var mixedRefund = await SaleAsync(s);
        var mixedZero = await SaleAsync(s);
        var mixedMinus = await CompensatedAsync(s);

        // Alacaksız iki hasarlı teslim, ayrı paketlerde: eski telafi varsa (−1, 0, 1), yoksa (0, 1, 0).
        await SummaryAsync(s, new ReturnStockSummary(-1, 0, 1), null,
            Line(compensatedDamage, ReturnKind.Damaged, refund: false));
        var zero = await SummaryAsync(s, new ReturnStockSummary(0, 1, 0), null,
            Line(plainDamage, ReturnKind.Damaged, refund: false));
        zero.Totals.Credit.Should().Be(0m);
        zero.Message.Should().Be(ReturnMessage.DamagedBody);

        // Eski telafili sağlam teslim (0, 0, 0): hareket yok. Normal sağlam iade (+1, 0, 0).
        await SummaryAsync(s, new ReturnStockSummary(0, 0, 0), null, Line(compensatedRefund, ReturnKind.Refund));
        await SummaryAsync(s, new ReturnStockSummary(1, 0, 0), null, Line(plainRefund, ReturnKind.Refund));

        // Bir +1 iade ve iki farklı fire (0, 1, 1); eleman hareketlere yazılır.
        await SummaryAsync(s, new ReturnStockSummary(0, 1, 1), staff,
            Line(mixedRefund, ReturnKind.Refund),
            Line(mixedZero, ReturnKind.Damaged, refund: false),
            Line(mixedMinus, ReturnKind.Damaged, refund: false));
    }

    [Fact]
    public async Task Hasar_KesinYedek_AsilDogrulanmadi()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var valid = await SaleAsync(s);
        var parent = await SaleAsync(s);
        var otherSession = await s.Kit.SeedSessionAsync(Kit.Phase.Released);
        var otherSessionParent = await SaleAsync(s, o => o.SessionId = otherSession);
        var (otherProduct, otherVariant) = await s.Kit.SeedVariantAsync();
        var wrongVariantParent = await SaleAsync(s, o => o.ProductVariantId = otherVariant, sale: false);
        var other = await s.Kit.SecondLicenseAsync(SalesSyncMode.Off);
        var foreignParent = await other.SeedOrderAsync(null, o => o.ProductId = otherProduct);

        // Bağı doğrulanamayan kesin yedek: tüm paket 409, geçerli satır da yazılmaz.
        var cases = new (string Name, Action<Order> Shape)[]
        {
            ("ebeveyn boş", o => o.ParentOrderId = null),
            ("ebeveyn kendisi", o => o.ParentOrderId = o.Id),
            ("asıl eksik", o => o.ParentOrderId = Guid.NewGuid()),
            ("asıl başka lisansta", o => o.ParentOrderId = foreignParent.Id),
            ("asıl başka yayında", o => o.ParentOrderId = otherSessionParent.Id),
            ("varyant geçersiz", o => o.ParentOrderId = wrongVariantParent.Id),
            ("ürün boş, varyant dolu", o =>
            {
                o.ParentOrderId = parent.Id;
                o.ProductVariantId = s.Source;
            }),
        };
        foreach (var (name, shape) in cases)
        {
            var backup = await BackupAsync(s, parent.Id, shape);
            await RefusedAsync(s, Request(s, Line(valid, ReturnKind.Refund), Line(backup, ReturnKind.Damaged, refund: false)),
                ReturnService.CodeBackupUnresolved, name);
            var unchanged = await s.Kit.OrderAsync(backup.Id);
            (unchanged.ReturnBatchId, unchanged.ProductId, unchanged.SyncVersion)
                .Should().Be((null, null, backup.SyncVersion), name);
            (await s.Kit.MovementsAsync(backup.Id)).Should().BeEmpty(name);
        }

        // Geçerli asıl kayıtlı, yedek bağsız ve defteri boş: bağ paket içinde kurulur, tek −1 fire, (−1, 0, 1).
        var linked = await BackupAsync(s, parent.Id, o => o.Price = 750m);
        var recorded = await RecordedSaveAsync(s, Request(s, Line(linked, ReturnKind.Damaged, refund: false)));
        recorded.Result.StockSummary.Should().Be(new ReturnStockSummary(-1, 0, 1));
        recorded.Locks.Should().Equal(new[] { $"orderdeck:product-structure:{s.Kit.LicenseId:N}:{s.Product:N}" },
            "tek hazırlık: asılın ürünü bir kez kilitlenir");
        await LinkedAsync(s, linked, parent, recorded.Result);

        // Asıl geç gelir: ilk denemede iade bağı ve fire yok; asıl geldikten sonra aynı satır kaydedilir.
        var lateParentId = Guid.NewGuid();
        var late = await BackupAsync(s, lateParentId);
        await RefusedAsync(s, Request(s, Line(late, ReturnKind.Damaged, refund: false)), ReturnService.CodeBackupUnresolved);
        var lateParent = await SaleAsync(s, o => o.Id = lateParentId);
        var afterParent = await SaveAsync(s, Request(s, Line(late, ReturnKind.Damaged, refund: false)));
        afterParent.StockSummary.Should().Be(new ReturnStockSummary(-1, 0, 1));
        await LinkedAsync(s, late, lateParent, afterParent);
    }

    // ── Yardımcılar ──────────────────────────────────────────────────────────

    private sealed record Setup(
        Kit Kit, Guid Session, Guid Customer, Guid Product, Guid Source, Guid Target, Guid Shipment, int SettingsVersion);

    private sealed record OrderRow(
        Guid Id, int SyncVersion, Guid? ReturnBatchId, ReturnKind? ReturnedAs, Guid? ProductId, Guid? ProductVariantId,
        DateTimeOffset? CancelledAt, decimal Price);

    private sealed record Snapshot(
        int Batches, int Notes, int Movements, int Transactions, List<decimal> Balances, int Sessions, int Shipments,
        int Requests, int Payments, List<OrderRow> Orders);

    private sealed record Recorded(ReturnResultDto Result, string[] Locks);

    /// <summary>
    /// Lisans (iade kuralı açık), "Beden" (izleyici) eksenli ürün, M (kaynak) ve L (hedef) varyantları, kargo ayarı
    /// (ücret 150, sürüm 1), devredilmiş yayın, müşterinin kargolanmış dosyası ve panelin mal kabulüyle L'de 5 adet.
    /// </summary>
    private async Task<Setup> SeedAsync(SalesSyncMode mode)
    {
        var kit = await Kit.CreateAsync(_factory, mode);
        var (product, source) = await kit.SeedVariantAsync();
        var target = Guid.NewGuid();
        var version = 0;
        await kit.WithDbAsync(async db =>
        {
            db.ProductVariants.Add(new ProductVariant
            {
                Id = target, LicenseId = kit.LicenseId, ProductId = product, Axis1Value = TargetSize,
                Barcode = Guid.NewGuid().ToString("N"), CreatedAt = Kit.StartedAt, UpdatedAt = Kit.StartedAt,
            });
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt =
                DateTimeOffset.UtcNow.AddHours(-1);
        });
        await kit.WithDbAsync(async db =>
        {
            var written = await LicenseShippingSettingsStore.WriteAsync(db, kit.LicenseId, 0, 2000m, Fee,
                LicenseShippingSettings.UpdatedByCli, DateTimeOffset.UtcNow, CancellationToken.None);
            version = written.Current.Version;
        });

        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = Guid.NewGuid();
        await kit.SeedProjectionAsync(customer);
        var shipment = await kit.SeedShipmentAsync(customer.ToString("N"), ShipmentStatus.Shipped, 5000m, false);

        using (var entry = await kit.Client.PostAsJsonAsync("/api/panel/stock/entries",
                   new { productId = product, productVariantId = target, quantity = 5, note = (string?)null }))
            entry.IsSuccessStatusCode.Should().BeTrue(await entry.Content.ReadAsStringAsync());

        var setup = new Setup(kit, session, customer, product, source, target, shipment.Id, version);
        (await QuantityAsync(setup, target)).Should().Be(5);
        return setup;
    }

    /// <summary>Müşterinin kargolanmış dosyasında 1000 ₺'lik satış ve (istenirse) satış düşümü.</summary>
    private static async Task<Order> SaleAsync(Setup s, Action<Order>? shape = null, bool sale = true)
    {
        var order = await s.Kit.SeedOrderAsync(s.Session, o =>
        {
            o.CustomerId = s.Customer.ToString("N");
            o.ProductId = s.Product;
            o.ProductVariantId = s.Source;
            o.ShipmentId = s.Shipment;
            o.Price = Price;
            shape?.Invoke(o);
        });
        if (sale && order.ProductId is not null) await s.Kit.SeedSaleMovementAsync(order);
        return order;
    }

    private static Action<Order> Cancelled(StockCancellation? decision) => o =>
    {
        o.CancelledAt = Kit.StartedAt.AddHours(5);
        o.CancelReason = "vazgeçti";
        o.StockCancellation = decision;
    };

    /// <summary>Damga öncesi kargolu iptal: satış −1 ve eski kuraldaki +1 telafi (net 0), sınıf boş.</summary>
    private static async Task<Order> CompensatedAsync(Setup s)
    {
        var order = await SaleAsync(s, Cancelled(null));
        await MovementAsync(s, order, s.Product, s.Source, 1, StockMovementReason.CancelReturn);
        return order;
    }

    /// <summary>Ürün bağı boş kesin yedek: kayıtlı ebeveyn, aynı yayın ve kargolanmış dosya; defteri boş.</summary>
    private static Task<Order> BackupAsync(Setup s, Guid parentId, Action<Order>? shape = null) =>
        SaleAsync(s, o =>
        {
            o.ProductId = null;
            o.ProductVariantId = null;
            o.IsBackupPromoted = true;
            o.ParentOrderId = parentId;
            shape?.Invoke(o);
        }, sale: false);

    private static Task MovementAsync(
        Setup s, Order order, Guid product, Guid? variant, int quantity, StockMovementReason reason) =>
        s.Kit.WithDbAsync(db =>
        {
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = s.Kit.LicenseId, ProductId = product, ProductVariantId = variant,
                Quantity = quantity, Reason = reason, OrderId = order.Id, OccurredAt = order.AddedAt,
                CreatedAt = order.AddedAt,
            });
            return Task.CompletedTask;
        });

    private static async Task<Guid> SeedOperatorAsync(Setup s)
    {
        var id = Guid.NewGuid();
        await s.Kit.WithDbAsync(db =>
        {
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = id, LicenseId = s.Kit.LicenseId, Email = $"op-{Guid.NewGuid():N}@example.test",
                Name = Guid.NewGuid().ToString("N"), PasswordHash = Guid.NewGuid().ToString("N"), Role = "staff",
                SectionMask = (int)OrderDeck.LicenseServer.Services.Auth.PanelSection.Returns,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private sealed record WaLine(Guid Id, string WabaId, string PhoneNumberId);

    /// <summary>Lisansın bağlı, etkin hattı; kimlikler üretilir.</summary>
    private static async Task<WaLine> SeedWhatsAppAsync(Setup s)
    {
        var line = new WaLine(Guid.NewGuid(), $"waba-{Guid.NewGuid():N}", $"pn-{Guid.NewGuid():N}");
        await s.Kit.WithDbAsync(db =>
        {
            db.WhatsAppAccounts.Add(new WhatsAppAccount
            {
                Id = line.Id, LicenseId = s.Kit.LicenseId, WabaId = line.WabaId, PhoneNumberId = line.PhoneNumberId,
                AccessTokenProtected = $"enc-{Guid.NewGuid():N}", Status = "active", ConnectedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });
        return line;
    }

    private static Task SetStampAsync(Setup s, DateTimeOffset? stamp) =>
        s.Kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == s.Kit.LicenseId)).StockCancellationEnabledAt = stamp);

    private static ReturnLineRequest Line(
        Order order, ReturnKind kind, bool? refund = null, Guid? target = null, int? version = null) =>
        new(order.Id, version ?? order.SyncVersion, kind, refund, target);

    private static SaveReturnRequest Request(Setup s, params ReturnLineRequest[] lines) =>
        new(Guid.NewGuid(), s.Customer, lines, OurFault: false, ShippingFee: Fee, s.SettingsVersion);

    /// <summary>Servis kendi kapsamında, yani ayrı bağlantıda.</summary>
    private async Task<ReturnResultDto> SaveAsync(Setup s, SaveReturnRequest request, Guid? operatorId = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue("kilitler, koşullu güncelleme ve geri alma gerçek SQL Server ister");
        var service = scope.ServiceProvider.GetRequiredService<ReturnService>();
        return await service.SaveAsync(s.Kit.LicenseId, s.Kit.CustomerId, operatorId, request, CancellationToken.None);
    }

    /// <summary>Kaydı ürün yapısı kilitlerini ve katalog okumalarını sırasıyla kaydederek yapar.</summary>
    private async Task<Recorded> RecordedSaveAsync(Setup s, SaveReturnRequest request)
    {
        _factory.Locks.Clear();
        _factory.Locks.Active = true;
        ReturnResultDto result;
        try
        {
            result = await SaveAsync(s, request);
        }
        finally
        {
            _factory.Locks.Active = false;
        }

        // Komut kilitleri (lisans, kargo, yedek bağı) EF dışı komutla alınır, burada görünmez; ürün yapısı kilitleri
        // görünür: her ürün bir kez (ikinci hazırlık yok), sıralı ve paylaşımlı.
        var events = _factory.Locks.Events.ToList();
        var locks = events
            .Where(e => e.StartsWith("lock:orderdeck:product-structure:", StringComparison.Ordinal))
            .ToList();
        locks.Should().OnlyContain(e => e.EndsWith(":Shared", StringComparison.Ordinal));
        var lastLock = events.FindLastIndex(e => e.StartsWith("lock:", StringComparison.Ordinal));
        var firstCatalog = events.IndexOf("catalog");
        firstCatalog.Should().BeGreaterThan(lastLock, "katalog ancak bütün kilitler alındıktan sonra okunur");
        return new Recorded(result, locks.Select(e => e["lock:".Length..e.LastIndexOf(':')]).ToArray());
    }

    private async Task RefusedAsync(Setup s, SaveReturnRequest request, string code, string? because = null)
    {
        var before = await SnapshotAsync(s);
        var act = () => SaveAsync(s, request);
        (await act.Should().ThrowAsync<ReturnConflictException>(because ?? "")).Which.Code.Should().Be(code, because ?? "");
        (await SnapshotAsync(s)).Should().BeEquivalentTo(before, because ?? "ret hiçbir şey yazmaz");
    }

    private async Task InvalidAsync(Setup s, SaveReturnRequest request, string code)
    {
        var before = await SnapshotAsync(s);
        var act = () => SaveAsync(s, request);
        (await act.Should().ThrowAsync<InvalidReturnException>()).Which.Code.Should().Be(code);
        (await SnapshotAsync(s)).Should().BeEquivalentTo(before);
    }

    /// <summary>Paketi kaydeder; özeti saklı satırla ve bu yazımın gerçek hareketleriyle karşılaştırır.</summary>
    private async Task<ReturnResultDto> SummaryAsync(
        Setup s, ReturnStockSummary expected, Guid? operatorId, params ReturnLineRequest[] lines)
    {
        var ids = lines.Select(l => l.OrderId).ToList();
        var before = await s.Kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == s.Kit.LicenseId).Select(m => m.Id).ToListAsync());
        var result = await SaveAsync(s, Request(s, lines), operatorId);
        result.StockSummary.Should().Be(expected);

        var stored = await StoredBatchAsync(s, result.BatchId);
        new ReturnStockSummary(stored.StockDelta, stored.WasteZeroCount, stored.WasteMinusOneCount)
            .Should().Be(expected, "özet aynı işlemde pakette sabitlenir");

        var added = await s.Kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == s.Kit.LicenseId && !before.Contains(m.Id))
            .ToListAsync());
        added.Where(m => !(m.OrderId != null && ids.Contains(m.OrderId.Value) && m.RequestId == null
                           && m.OccurredAt == stored.CreatedAt && m.CreatedByOperatorId == operatorId
                           && (m.Reason == StockMovementReason.Return || m.Reason == StockMovementReason.Waste)))
            .Should().BeEmpty("yalnız bu paketin dönüş ve fire hareketleri, paket anında ve kaydedenin adına");
        new ReturnStockSummary(
                added.Sum(m => m.Quantity),
                added.Count(m => m.Reason == StockMovementReason.Waste && m.Quantity == 0),
                added.Count(m => m.Reason == StockMovementReason.Waste && m.Quantity == -1))
            .Should().Be(expected, "özet gerçek hareketlerden");
        return result;
    }

    /// <summary>Yedeğin bağı asılınkine kuruldu, tek −1 fire, satış yok, sürüm bir kez arttı.</summary>
    private static async Task LinkedAsync(Setup s, Order backup, Order parent, ReturnResultDto result)
    {
        var row = await s.Kit.OrderAsync(backup.Id);
        row.Should().BeEquivalentTo(new
        {
            ProductId = parent.ProductId, ProductVariantId = parent.ProductVariantId,
            ReturnBatchId = (Guid?)result.BatchId, SyncVersion = backup.SyncVersion + 1,
            ReturnEligibleAmount = (decimal?)backup.Price,
        });
        (await s.Kit.MovementsAsync(backup.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Quantity = -1, Reason = StockMovementReason.Waste, ProductId = parent.ProductId!.Value,
            ProductVariantId = parent.ProductVariantId,
        });
    }

    /// <summary>Başka bağlantıda ürün yapısı kilidini alıp işlemi açık tutar; alınamazsa null.</summary>
    private async Task<HeldLock?> HoldAsync(Setup s, Guid product, ProductLockMode mode)
    {
        var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var tx = await db.Database.BeginTransactionAsync();
        if (await new ProductStructureLock(db).AcquireAsync(s.Kit.LicenseId, product, mode, default))
            return new HeldLock(scope, tx);
        await tx.RollbackAsync();
        await tx.DisposeAsync();
        scope.Dispose();
        return null;
    }

    private sealed class HeldLock(IServiceScope scope, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await tx.RollbackAsync();
            await tx.DisposeAsync();
            scope.Dispose();
        }
    }

    /// <summary>Ürünlerin özel kilidi alınabiliyor: başarısız ya da biten iade kilit bırakmadı.</summary>
    private async Task ProductsFreeAsync(Setup s, params Guid[] products)
    {
        foreach (var product in products)
            await using (var held = await HoldAsync(s, product, ProductLockMode.Exclusive))
                held.Should().NotBeNull("iade işlemi kilidini bıraktı");
    }

    private static Task<HttpResponseMessage> DeactivateTargetAsync(Setup s) =>
        s.Kit.Client.PutAsJsonAsync($"/api/panel/products/{s.Product}/variants/{s.Target}",
            new { axis1Value = TargetSize, axis2Value = (string?)null, isActive = false });

    private static Task<bool> TargetActiveAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.ProductVariants.AsNoTracking()
            .Where(v => v.LicenseId == s.Kit.LicenseId && v.Id == s.Target).Select(v => v.IsActive).SingleAsync());

    private static Task<Snapshot> SnapshotAsync(Setup s) =>
        s.Kit.ReadDbAsync(async db =>
        {
            var id = s.Kit.LicenseId;
            return new Snapshot(
                await db.ReturnBatches.CountAsync(b => b.LicenseId == id),
                await db.PendingExchanges.CountAsync(p => p.LicenseId == id),
                await db.StockMovements.CountAsync(m => m.LicenseId == id),
                await db.CustomerBalanceTransactions.CountAsync(t => t.LicenseId == id),
                await db.CustomerBalances.Where(b => b.LicenseId == id).OrderBy(b => b.Id).Select(b => b.Balance)
                    .ToListAsync(),
                await db.StreamSessions.CountAsync(x => x.LicenseId == id),
                await db.Shipments.CountAsync(x => x.LicenseId == id),
                await db.PaymentRequestRecords.CountAsync(x => x.LicenseId == id),
                await db.Payments.CountAsync(x => x.LicenseId == id),
                await db.Orders.AsNoTracking().Where(o => o.LicenseId == id).OrderBy(o => o.Id)
                    .Select(o => new OrderRow(o.Id, o.SyncVersion, o.ReturnBatchId, o.ReturnedAs, o.ProductId,
                        o.ProductVariantId, o.CancelledAt, o.Price))
                    .ToListAsync());
        });

    private static Task<ReturnBatch> StoredBatchAsync(Setup s, Guid id) =>
        s.Kit.ReadDbAsync(db => db.ReturnBatches.AsNoTracking()
            .SingleAsync(b => b.LicenseId == s.Kit.LicenseId && b.Id == id));

    private static Task<List<CustomerBalanceTransaction>> TransactionsAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.CustomerBalanceTransactions.AsNoTracking()
            .Where(t => t.LicenseId == s.Kit.LicenseId && t.WpfCustomerId == s.Customer)
            .OrderBy(t => t.Amount)
            .ToListAsync());

    private static Task<List<PendingExchange>> NotesAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.PendingExchanges.AsNoTracking()
            .Where(p => p.LicenseId == s.Kit.LicenseId).ToListAsync());

    private static Task<int> SaleCountAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.StockMovements.CountAsync(m =>
            m.LicenseId == s.Kit.LicenseId && m.Reason == StockMovementReason.Sale));

    /// <summary>Varyantın defter toplamı (ürün verilmezse kurulumun ürünü).</summary>
    private static Task<int> QuantityAsync(Setup s, Guid variant, Guid? product = null) =>
        s.Kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == s.Kit.LicenseId && m.ProductId == (product ?? s.Product)
                        && m.ProductVariantId == variant)
            .SumAsync(m => m.Quantity));

    /// <summary>Varyantın (null: lisansın bütün) hareket sayısı.</summary>
    private static Task<int> MovementCountAsync(Setup s, Guid? variant) =>
        s.Kit.ReadDbAsync(db => db.StockMovements.CountAsync(m =>
            m.LicenseId == s.Kit.LicenseId && (variant == null || m.ProductVariantId == variant)));

    private sealed record BalanceRow(Guid ProductId, Guid? ProductVariantId, int Quantity, int? ReservedCount);

    /// <summary>Hedef varyantın panelde sahibe görünen açık not sayısı (G26); satır yoksa 0.</summary>
    private static async Task<int> ReservedAsync(Setup s)
    {
        var rows = await s.Kit.Client.GetFromJsonAsync<List<BalanceRow>>(
            $"/api/panel/stock/balances?productId={s.Product}");
        return rows!.SingleOrDefault(r => r.ProductVariantId == s.Target)?.ReservedCount ?? 0;
    }

    private sealed class ReturnFactory(string connection) : RelationalApiFactory(connection)
    {
        public RaceSaveHook Hook { get; } = new();
        public FaultHook Faults { get; } = new();
        public LockRecorder Locks { get; } = new();

        /// <summary>Kargo kilitleri alındıktan sonra, kişinin kilit altındaki okumasından hemen önce.</summary>
        public HoldLockReadHook LockedRead { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) =>
            opt.AddInterceptors(Hook, Faults, Faults.Save, Locks, LockedRead);
    }

    /// <summary>Verilen tablonun yazımında (INSERT ya da MERGE) ya da kaydın tamamından sonra bir kez hata.</summary>
    private sealed class FaultHook : DbCommandInterceptor
    {
        private string? _table;

        public SaveFault Save { get; } = new();

        public void FailWriteOf(string table) => Volatile.Write(ref _table, table);

        public void Disarm()
        {
            Volatile.Write(ref _table, null);
            Save.Armed = false;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken ct = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken ct = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        private void Check(DbCommand command)
        {
            if (Volatile.Read(ref _table) is not { } table) return;
            var text = command.CommandText;
            if (!text.Contains($"INSERT INTO [{table}]", StringComparison.Ordinal)
                && !text.Contains($"MERGE [{table}]", StringComparison.Ordinal)) return;
            if (Interlocked.CompareExchange(ref _table, null, table) == table)
                throw new InvalidOperationException($"Test: {table} yazımı başarısız.");
        }
    }

    private sealed class SaveFault : SaveChangesInterceptor
    {
        private int _armed;
        public bool Deadlock { get; set; }

        public bool Armed
        {
            get => Volatile.Read(ref _armed) == 1;
            set => Volatile.Write(ref _armed, value ? 1 : 0);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
            if (Deadlock)
            {
                Deadlock = false;
                throw new InvalidOperationException("Geçici hata",
                    new DbUpdateException("Kayıt", SqlExceptionFactory.Create(1205, "Kilitlenme")));
            }
            if (Interlocked.Exchange(ref _armed, 0) == 1)
                throw new InvalidOperationException("Test: son yazımdan sonra, commit'ten önce hata.");
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Etkinken <c>sp_getapplock</c> kaynaklarını ve kiplerini, katalog okumalarını sırasıyla kaydeder.</summary>
    private sealed class LockRecorder : DbCommandInterceptor
    {
        private int _active;

        public bool Active
        {
            get => Volatile.Read(ref _active) == 1;
            set => Volatile.Write(ref _active, value ? 1 : 0);
        }

        public ConcurrentQueue<string> Events { get; private set; } = new();

        public void Clear() => Events = new ConcurrentQueue<string>();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken ct = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken ct = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            if (!Active) return;
            var text = command.CommandText;
            if (text.Contains("sp_getapplock", StringComparison.Ordinal))
            {
                var values = command.Parameters.Cast<DbParameter>().Select(p => p.Value).OfType<string>().ToList();
                var resource = values.First(v => v.Contains(':', StringComparison.Ordinal));
                var mode = values.First(v => v is "Shared" or "Exclusive");
                Events.Enqueue($"lock:{resource}:{mode}");
            }
            else if (text.Contains("FROM [Products]", StringComparison.Ordinal)
                     || text.Contains("FROM [ProductVariants]", StringComparison.Ordinal)
                     || text.Contains("JOIN [Products]", StringComparison.Ordinal))
            {
                Events.Enqueue("catalog");
            }
        }
    }
}
