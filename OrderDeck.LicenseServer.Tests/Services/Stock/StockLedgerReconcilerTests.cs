using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Stock;

public class StockLedgerReconcilerTests
{
    private static readonly Guid P = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid V1 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid V2 = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static LedgerOrderState Order(
        Guid? productId = null,
        Guid? variantId = null,
        bool shippingFee = false,
        bool cancelled = false,
        bool tentative = false)
        => new(Guid.NewGuid(), productId ?? P, variantId, shippingFee, cancelled, tentative);

    private static Dictionary<StockKey, int> None() => new();

    [Fact]
    public void New_sale_emits_minus_one_at_variant_level()
    {
        var deltas = StockLedgerReconciler.Reconcile(Order(variantId: V1), None());

        deltas.Should().BeEquivalentTo(new[]
        {
            new LedgerDelta(new StockKey(P, V1), -1),
        });
    }

    [Fact]
    public void New_sale_without_variant_deducts_at_product_level()
    {
        var deltas = StockLedgerReconciler.Reconcile(Order(), None());

        deltas.Should().BeEquivalentTo(new[]
        {
            new LedgerDelta(new StockKey(P, null), -1),
        });
    }

    [Fact]
    public void Repush_of_already_recorded_sale_emits_nothing()
    {
        var existing = new Dictionary<StockKey, int> { [new StockKey(P, V1)] = -1 };

        var deltas = StockLedgerReconciler.Reconcile(Order(variantId: V1), existing);

        deltas.Should().BeEmpty();
    }

    [Fact]
    public void Cancelling_a_recorded_sale_emits_plus_one()
    {
        var existing = new Dictionary<StockKey, int> { [new StockKey(P, V1)] = -1 };

        var deltas = StockLedgerReconciler.Reconcile(
            Order(variantId: V1, cancelled: true), existing);

        deltas.Should().BeEquivalentTo(new[]
        {
            new LedgerDelta(new StockKey(P, V1), 1),
        });
    }

    [Fact]
    public void Uncancelling_emits_minus_one_again()
    {
        // İptal sonrası defter: -1 (satış) + 1 (iptal) = 0
        var existing = new Dictionary<StockKey, int> { [new StockKey(P, V1)] = 0 };

        var deltas = StockLedgerReconciler.Reconcile(Order(variantId: V1), existing);

        deltas.Should().BeEquivalentTo(new[]
        {
            new LedgerDelta(new StockKey(P, V1), -1),
        });
    }

    [Fact]
    public void Shipping_fee_row_never_touches_stock()
    {
        StockLedgerReconciler.Reconcile(Order(shippingFee: true), None())
            .Should().BeEmpty();
    }

    [Fact]
    public void Tentative_backup_writes_no_movement()
    {
        StockLedgerReconciler.Reconcile(Order(variantId: V1, tentative: true), None())
            .Should().BeEmpty();
    }

    [Fact]
    public void Promoting_a_tentative_backup_emits_the_sale()
    {
        // Yedek onaylandı: artık tentative değil, ilk kez düşülüyor.
        var deltas = StockLedgerReconciler.Reconcile(Order(variantId: V1), None());

        deltas.Should().BeEquivalentTo(new[]
        {
            new LedgerDelta(new StockKey(P, V1), -1),
        });
    }

    [Fact]
    public void Order_without_product_emits_nothing()
    {
        var order = new LedgerOrderState(Guid.NewGuid(), null, null, false, false, false);

        StockLedgerReconciler.Reconcile(order, None()).Should().BeEmpty();
    }

    [Fact]
    public void Rebinding_to_another_variant_returns_the_old_and_takes_the_new()
    {
        var existing = new Dictionary<StockKey, int> { [new StockKey(P, V1)] = -1 };

        var deltas = StockLedgerReconciler.Reconcile(Order(variantId: V2), existing);

        deltas.Should().BeEquivalentTo(new[]
        {
            new LedgerDelta(new StockKey(P, V2), -1),
            new LedgerDelta(new StockKey(P, V1), 1),
        });
    }

    [Fact]
    public void Binding_a_variant_to_a_product_level_sale_moves_the_deduction_down()
    {
        var existing = new Dictionary<StockKey, int> { [new StockKey(P, null)] = -1 };

        var deltas = StockLedgerReconciler.Reconcile(Order(variantId: V1), existing);

        deltas.Should().BeEquivalentTo(new[]
        {
            new LedgerDelta(new StockKey(P, V1), -1),
            new LedgerDelta(new StockKey(P, null), 1),
        });
    }

    [Fact]
    public void Cancelled_order_with_already_balanced_ledger_emits_nothing()
    {
        var existing = new Dictionary<StockKey, int> { [new StockKey(P, V1)] = 0 };

        StockLedgerReconciler.Reconcile(Order(variantId: V1, cancelled: true), existing)
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void Reconcile_is_idempotent_when_applied_repeatedly(int rounds)
    {
        var ledger = new Dictionary<StockKey, int>();
        var order = Order(variantId: V1);

        for (var i = 0; i < rounds; i++)
        {
            foreach (var d in StockLedgerReconciler.Reconcile(order, ledger))
            {
                ledger[d.Key] = ledger.TryGetValue(d.Key, out var cur)
                    ? cur + d.QuantityDelta
                    : d.QuantityDelta;
            }
        }

        ledger.Should().BeEquivalentTo(
            new Dictionary<StockKey, int> { [new StockKey(P, V1)] = -1 });
    }

    // ── İptal sınıfı, fiziksel dönüş ve fire (iade planı 2026-12-16 G11) ──────────────────────────────

    private static readonly Guid AutoVariant = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly StockKey Size = new(P, V1);
    private static readonly StockKey General = new(P, null);

    // S09: eksensiz üründe eski otomatik varyant genelde toplanır; eksenli tek varyantta beden ayrı kalır.
    private static readonly StockKeyPolicy AxislessProduct = new(P, Axisless: true);
    private static readonly StockKeyPolicy OneVariantProduct = new(P, Axisless: false);

    private static LedgerOrderState Line(StockKey key, bool cancelled = false,
        StockCancellation? cancellation = null, ReturnKind? returnedAs = null)
        => new(Guid.NewGuid(), key.ProductId, key.ProductVariantId, IsShippingFee: false, IsCancelled: cancelled,
            IsTentativeBackup: false, cancellation, returnedAs);

    private static Dictionary<StockKey, int> Net(params (StockKey Key, int Quantity)[] rows)
        => rows.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));

    // Yazıcı gibi: geçmiş satırlar S09 anahtarında toplanır (StockLedgerWriter.ApplyAsync).
    private static Dictionary<StockKey, int> Folded(StockKeyPolicy product, params (Guid? VariantId, int Quantity)[] rows)
        => rows.GroupBy(r => StockKeyPolicy.CanonicalKey(product.ProductId, r.VariantId, product.Axisless))
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));

    // Yazıcının gerekçe kuralı: açık gerekçe önce gelir; yoksa eksi satış, artı iptal telafisidir.
    private static (StockKey Key, int Quantity, StockMovementReason Reason) Written(LedgerDelta d)
        => (d.Key, d.QuantityDelta,
            d.Reason ?? (d.QuantityDelta < 0 ? StockMovementReason.Sale : StockMovementReason.CancelReturn));

    // Farkları deftere işler. Yazıcı siparişin fire satırını miktarına bakmadan tanır (HasWaste).
    private static (LedgerOrderState Order, Dictionary<StockKey, int> Ledger) Settle(
        LedgerOrderState order, IReadOnlyDictionary<StockKey, int> ledger, IReadOnlyList<LedgerDelta> deltas)
    {
        var next = new Dictionary<StockKey, int>(ledger);
        foreach (var d in deltas) next[d.Key] = next.GetValueOrDefault(d.Key) + d.QuantityDelta;
        return (order with { HasWaste = order.HasWaste || deltas.Any(d => d.Reason == StockMovementReason.Waste) },
            next);
    }

    private sealed record MatrixCase(
        LedgerOrderState Order,
        Dictionary<StockKey, int> Existing,
        (StockKey Key, int Quantity, StockMovementReason Reason)[] Expected);

    private static readonly Dictionary<string, MatrixCase> Matrix = new()
    {
        // İptal sınıfları, −1 satıştan.
        ["Bağsız ya da açık dosyada iptal: +1 CancelReturn"] = new(
            Line(Size, true, StockCancellation.BeforeShipment), Net((Size, -1)),
            [(Size, 1, StockMovementReason.CancelReturn)]),
        ["Shipped iken iptal: hareket yok"] = new(
            Line(Size, true, StockCancellation.AfterShipment), Net((Size, -1)), []),
        ["İlk kez gelen Shipped iptali: boş defterden −1"] = new(
            Line(Size, true, StockCancellation.AfterShipment), Net(),
            [(Size, -1, StockMovementReason.Sale)]),
        ["Bağ bilinmiyor (AwaitingLink): artış yok"] = new(
            Line(Size, true, StockCancellation.AwaitingLink), Net((Size, -1)), []),
        ["Bağlı dosya eksik (AwaitingShipment): artış yok"] = new(
            Line(Size, true, StockCancellation.AwaitingShipment), Net((Size, -1)), []),
        ["Sınıfsız eski iptal: fiziksel dönüşe dek hedef 0"] = new(
            Line(Size, true), Net((Size, -1)),
            [(Size, 1, StockMovementReason.CancelReturn)]),

        // İptali geri alma.
        ["Geri alma, önceki net 0: −1 Sale"] = new(
            Line(Size), Net((Size, -1), (Size, 1)),
            [(Size, -1, StockMovementReason.Sale)]),
        ["Geri alma, zaten −1: hareket yok"] = new(
            Line(Size), Net((Size, -1)), []),

        // Sağlam dönüş: hedef 0.
        ["Sağlam iade, önceki net −1: +1 Return"] = new(
            Line(Size, returnedAs: ReturnKind.Refund), Net((Size, -1)),
            [(Size, 1, StockMovementReason.Return)]),
        ["Değişimin dönen ürünü: +1 Return"] = new(
            Line(Size, returnedAs: ReturnKind.Exchange), Net((Size, -1)),
            [(Size, 1, StockMovementReason.Return)]),
        ["Shipped iptalinden sonra sağlam dönüş: +1 Return"] = new(
            Line(Size, true, StockCancellation.AfterShipment, ReturnKind.Refund), Net((Size, -1)),
            [(Size, 1, StockMovementReason.Return)]),
        ["Eski telafiyle net 0, sağlam dönüş: hareket yok"] = new(
            Line(Size, true, returnedAs: ReturnKind.Refund), Net((Size, -1), (Size, 1)), []),

        // Hasarlı dönüş: hedef −1, tek fire.
        ["Hasarlı, önceki net −1: bir 0 Waste"] = new(
            Line(Size, returnedAs: ReturnKind.Damaged), Net((Size, -1)),
            [(Size, 0, StockMovementReason.Waste)]),
        ["Shipped iptalinden sonra hasar: bir 0 Waste"] = new(
            Line(Size, true, StockCancellation.AfterShipment, ReturnKind.Damaged), Net((Size, -1)),
            [(Size, 0, StockMovementReason.Waste)]),
        ["Eski telafiyle net 0, hasar: bir −1 Waste"] = new(
            Line(Size, true, returnedAs: ReturnKind.Damaged), Net((Size, -1), (Size, 1)),
            [(Size, -1, StockMovementReason.Waste)]),

        // Sonraki yayında olağan satış ayrı siparişte.
        ["Sonraki yayında olağan satış: −1 Sale"] = new(
            Line(Size), Net(), [(Size, -1, StockMovementReason.Sale)]),

        // Stoğu ilgilendirmeyen satırlar.
        ["Ürün bağı olmayan hasar: hareket yok"] = new(
            new LedgerOrderState(Guid.NewGuid(), null, null, false, false, false, null, ReturnKind.Damaged), Net(), []),
        ["Ürün bağı olmayan Shipped iptali: hareket yok"] = new(
            new LedgerOrderState(Guid.NewGuid(), null, null, false, true, false, StockCancellation.AfterShipment),
            Net(), []),
        ["Kargo ücretinin hasarı: hareket yok"] = new(
            new LedgerOrderState(Guid.NewGuid(), P, null, true, false, false, null, ReturnKind.Damaged), Net(), []),
        ["Aday yedeğin hasarı: hareket yok"] = new(
            new LedgerOrderState(Guid.NewGuid(), P, V1, false, false, true, null, ReturnKind.Damaged), Net(), []),
        ["Aday yedeğin bekleyen iptali: hareket yok"] = new(
            new LedgerOrderState(Guid.NewGuid(), P, V1, false, true, true, StockCancellation.AwaitingLink), Net(), []),

        // S09: eksensiz eski otomatik −1 genel anahtarda.
        ["Eksensiz eski otomatik −1, sağlam dönüş: yalnız genel +1"] = new(
            Line(AxislessProduct.KeyFor(AutoVariant), returnedAs: ReturnKind.Refund),
            Folded(AxislessProduct, (AutoVariant, -1)),
            [(General, 1, StockMovementReason.Return)]),
        ["Eksensiz eski otomatik −1, hasar: yalnız genel 0 Waste"] = new(
            Line(AxislessProduct.KeyFor(AutoVariant), returnedAs: ReturnKind.Damaged),
            Folded(AxislessProduct, (AutoVariant, -1)),
            [(General, 0, StockMovementReason.Waste)]),

        // Eksenli tek varyant: genel ve beden ayrı kalır (genelden bedene taşınmış eski satış).
        ["Eksenli tek varyant, sağlam dönüş: yalnız beden +1"] = new(
            Line(OneVariantProduct.KeyFor(V1), returnedAs: ReturnKind.Refund),
            Folded(OneVariantProduct, (null, -1), (null, 1), (V1, -1)),
            [(Size, 1, StockMovementReason.Return)]),
        ["Eksenli tek varyant, hasar: yalnız beden 0 Waste"] = new(
            Line(OneVariantProduct.KeyFor(V1), returnedAs: ReturnKind.Damaged),
            Folded(OneVariantProduct, (null, -1), (null, 1), (V1, -1)),
            [(Size, 0, StockMovementReason.Waste)]),
    };

    public static IEnumerable<object[]> MatrixCases => Matrix.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(MatrixCases))]
    public void Desired_IptalIadeVeFireMatrisi(string name)
    {
        var (order, existing, expected) = Matrix[name];

        var deltas = StockLedgerReconciler.Reconcile(order, existing);

        deltas.Select(Written).Should().BeEquivalentTo(expected, name);

        // Tekrar: ürün bağı ve hareket sayısı değişmez, fire ikinci kez yazılmaz.
        var (settled, ledger) = Settle(order, existing, deltas);
        StockLedgerReconciler.Reconcile(settled, ledger).Should().BeEmpty(name);
    }

    [Fact]
    public void EskiIptal_NetSifir_TekFire()
    {
        // Kural açılmadan Shipped iken iptal: −1 Sale ve +1 CancelReturn, net 0, iptal sınıfı boş.
        var history = new List<(StockKey Key, int Quantity, StockMovementReason Reason)>
        {
            (Size, -1, StockMovementReason.Sale),
            (Size, 1, StockMovementReason.CancelReturn),
        };
        Dictionary<StockKey, int> Ledger() => Net(history.Select(m => (m.Key, m.Quantity)).ToArray());
        var cancelled = Line(Size, cancelled: true);

        // Fiziksel dönüşe dek hedef 0 kalır; sağlam dönüşte ikinci +1 yok.
        StockLedgerReconciler.Reconcile(cancelled, Ledger()).Should().BeEmpty();
        StockLedgerReconciler.Reconcile(cancelled with { ReturnedAs = ReturnKind.Refund }, Ledger())
            .Should().BeEmpty();
        StockLedgerReconciler.Reconcile(cancelled with { ReturnedAs = ReturnKind.Exchange }, Ledger())
            .Should().BeEmpty();

        // Hasarlı dönüş: telafi edilmiş adet satılamaz, tek −1 Waste.
        var damaged = cancelled with { ReturnedAs = ReturnKind.Damaged };
        var deltas = StockLedgerReconciler.Reconcile(damaged, Ledger());

        deltas.Select(Written).Should().Equal((Size, -1, StockMovementReason.Waste));
        history.AddRange(deltas.Select(Written));
        history.Should().HaveCount(3);
        history.Sum(m => m.Quantity).Should().Be(-1);
        history.Should().ContainSingle(m => m.Reason == StockMovementReason.Waste);

        // Sonraki senkron turları: yazıcı fireyi tanır, hareket sayısı üçte kalır.
        var settled = damaged with { HasWaste = true };
        StockLedgerReconciler.Reconcile(settled, Ledger()).Should().BeEmpty();
        StockLedgerReconciler.Reconcile(settled, Ledger()).Should().BeEmpty();
    }
}
