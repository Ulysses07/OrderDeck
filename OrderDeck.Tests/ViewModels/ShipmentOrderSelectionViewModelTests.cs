using OrderDeck.App.ViewModels;

namespace OrderDeck.Tests.ViewModels;

public class ShipmentOrderSelectionViewModelTests
{
    private static readonly ShipmentSelectionDecision Normal = new("normal", "Normal");
    private static readonly ShipmentSelectionDecision RecipientPays = new("recipient-pays", "Alıcı öder");
    private static readonly ShipmentSelectionDecision Hold = new("hold", "Beklet");

    [Fact]
    public void Ucret_ve_odenmis_istek_secimi_urun_toplamini_degistirmez()
    {
        var stream = Stream();
        var first = Order(stream, 180m);
        var second = Order(stream, 100m);
        var paid = Order(stream, 100m) with { PaidRequest = true };
        var fee = Order(stream, 80m) with { IsShippingFee = true };
        var vm = new ShipmentOrderSelectionViewModel(
            new(4, 500m, new(400m, 80m, false), [stream], [fee, paid, first, second],
                new("single-stream", [first.Id, second.Id])), [Normal]);

        var group = Assert.Single(vm.Groups);
        Assert.Equal(280m, group.ProductTotal);
        Assert.Equal(2, group.ProductCount);
        Assert.Equal(fee, Assert.Single(group.ShippingFees).Order);
        Assert.Equal(paid, Assert.Single(group.PaidRequests).Order);
        CheckTotals(vm, 280m, 80m, 140m);

        vm.ToggleAll();
        CheckTotals(vm, 280m, 80m, 140m);
        Assert.True(Assert.Single(group.PaidRequests).IsSelected);
        Assert.True(Assert.Single(group.ShippingFees).IsSelected);

        foreach (var product in group.Products)
            product.IsSelected = false;
        CheckTotals(vm, 0m, 0m, 500m);
        Assert.True(vm.CanSubmit);
    }

    [Theory]
    [InlineData(false, 80)]
    [InlineData(true, 0)]
    public void Ucretsiz_esik_ve_alici_oder_acilis_ayarindan_hesaplanir(bool recipientPays, int belowThresholdFee)
    {
        var first = Stream();
        var second = first with { Id = Guid.NewGuid(), StartedAt = first.StartedAt.AddHours(1) };
        var vm = new ShipmentOrderSelectionViewModel(
            new(null, 500m, new(400m, 80m, recipientPays), [first, second], [Order(first, 399m), Order(second, 1m)]),
            [Normal]);

        vm.ToggleGroup(vm.Groups[1]);
        Assert.Equal((decimal)belowThresholdFee, vm.ShippingFee);
        vm.ToggleGroup(vm.Groups[0]);
        CheckTotals(vm, 400m, 0m, 100m);
    }

    [Theory]
    [InlineData("request", "Ödeme isteğindeki siparişler")]
    [InlineData("single-stream", "Ödenmemişlerin hepsi bu yayında")]
    public void On_isaret_yalniz_secilebilir_kumeyle_kesisir(string kind, string label)
    {
        var old = Stream();
        var recent = old with { Id = Guid.NewGuid(), StartedAt = old.StartedAt.AddHours(1) };
        var picked = Order(old, 50m) with { InRequest = true };
        var blocked = Order(recent, 70m) with { Blocked = true };
        var open = Order(recent, 60m) with { UnallocatedRequest = true };
        var vm = new ShipmentOrderSelectionViewModel(
            new(3, 150m, new(null, null, false), [old, recent], [picked, blocked, open, picked],
                new(kind, [picked.Id, blocked.Id, Guid.NewGuid()])), [Normal]);

        Assert.Equal(new[] { recent.Id, old.Id }, vm.Groups.Select(g => g.StreamId));
        Assert.Equal(label, vm.PreMarkNotice);
        var product = Assert.Single(vm.Groups[1].Products);
        Assert.True(product.IsSelected);
        Assert.Equal("İstekte", product.RequestLabel);
        var locked = Assert.Single(vm.Groups[0].BlockedOrders);
        Assert.False(locked.CanSelect);
        locked.IsSelected = true;
        Assert.False(locked.IsSelected);
        Assert.False(vm.HasUnallocatedRequest);

        vm.ToggleGroup(vm.Groups[0]);
        Assert.True(vm.HasUnallocatedRequest);
        Assert.True(vm.AreAllSelected);
        vm.ToggleAll();
        Assert.False(vm.HasUnallocatedRequest);
        Assert.False(vm.CanSubmit);
        Assert.False(locked.IsSelected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Esit_onek_ve_son_yayin_bilgidir_bayat_cekmece_on_isareti_temizler(bool stale)
    {
        var old = Stream();
        var recent = old with { Id = Guid.NewGuid(), StartedAt = old.StartedAt.AddHours(1) };
        var first = Order(old, 90m);
        var prefix = new ShipmentSelectionPrefix(1, 90m, 10m);
        var last = new ShipmentSelectionLastStream(recent.Id, 120m, 10m, -30m);
        var vm = new ShipmentOrderSelectionViewModel(
            new(8, 100m, new(500m, 10m, false), [old, recent], [first, Order(recent, 120m)],
                stale ? new("request", [first.Id]) : null, 30m, prefix, last), [Normal], stale: stale);

        Assert.False(vm.CanSubmit);
        Assert.Null(vm.PreMarkNotice);
        Assert.Equal(30m, vm.ShortBy);
        Assert.Equal(prefix, vm.OldestPrefix);
        Assert.Equal(last, vm.LastStream);
        Assert.Equal(stale, vm.IsStale);
        Assert.False(vm.TrySubmit(Normal));
        Assert.Null(vm.Result);
    }

    [Fact]
    public void Canli_yayin_ve_devir_uyarisi_kaynagin_kendi_yayinini_destekler()
    {
        var own = Stream() with { Live = true };
        var other = own with { Id = Guid.NewGuid() };
        var ownOrder = Order(own, 20m) with { WaitsForRelease = false };
        var otherOrder = Order(other, 10m);
        var vm = new ShipmentOrderSelectionViewModel(
            new(null, 30m, new(null, null, false), [own, other], [ownOrder, otherOrder]), [Normal]);

        Assert.All(vm.Groups, group => Assert.True(group.IsLive));
        vm.ToggleGroup(vm.Groups.Single(group => group.StreamId == own.Id));
        Assert.False(vm.HasReleasePending);
        vm.ToggleGroup(vm.Groups.Single(group => group.StreamId == other.Id));
        Assert.True(vm.HasReleasePending);
    }

    [Fact]
    public void Secim_acilistaki_jetonlari_tek_seferlik_sonucta_dondurur()
    {
        var stream = Stream();
        var first = Order(stream, 90m);
        var second = Order(stream, 25m);
        ShipmentSelectionOrder[] orders = [first, second];
        Guid[] marked = [first.Id];
        ShipmentSelectionDecision[] decisions = [Normal, RecipientPays, Hold];
        var vm = new ShipmentOrderSelectionViewModel(
            new(6, 100m, new(200m, 10m, false), [stream], orders, new("request", marked)), decisions);

        orders[0] = first with { Version = 40, Price = 190m };
        marked[0] = second.Id;
        decisions[1] = new("ship-now", "Gönder");
        Assert.False(vm.TrySubmit(decisions[1]));
        Assert.True(vm.TrySubmit(RecipientPays));
        vm.ToggleAll();
        Assert.False(vm.TrySubmit(Hold));

        var result = Assert.IsType<ShipmentSelectionResult>(vm.Result);
        Assert.Equal(RecipientPays.Value, result.Decision);
        Assert.False(result.CloseWithoutAttach);
        Assert.Equal(6, result.StepVersion);
        Assert.Equal(new ShipmentSelectionOrderToken(first.Id, first.Version), Assert.Single(result.Orders));
    }

    [Fact]
    public void Baglamadan_kapat_on_isaretli_ve_elle_secilen_siparisleri_atamaz()
    {
        var stream = Stream();
        var order = Order(stream, 100m);
        var paid = Order(stream, 50m) with { PaidRequest = true };
        var vm = new ShipmentOrderSelectionViewModel(
            new(7, 100m, new(null, null, false), [stream], [order, paid], new("request", [order.Id])),
            [Normal], Normal with { Label = "Normal (bağlamadan kapat)" });

        Assert.False(vm.TryCloseWithoutAttach());
        Assert.Null(vm.Result);
        var group = Assert.Single(vm.Groups);
        Assert.True(Assert.Single(group.Products).IsSelected);
        Assert.Single(group.PaidRequests).IsSelected = true;
        Assert.Single(group.Products).IsSelected = false;
        Assert.False(vm.TryCloseWithoutAttach());
        Assert.True(vm.TrySubmit(Normal));
        Assert.Equal(paid.Id, Assert.Single(vm.Result!.Orders).Id);
    }

    [Fact]
    public void Baglamadan_kapat_ayri_bos_sonuctur_ve_secenek_yokken_kapali()
    {
        var stream = Stream();
        var order = Order(stream, 100m) with { Blocked = true };
        var input = new ShipmentSelectionInput(18, 15m, new(null, null, false), [stream], [order]);
        var vm = new ShipmentOrderSelectionViewModel(input, [Hold], Normal with { Label = "Normal (bağlamadan kapat)" });
        var noClose = new ShipmentOrderSelectionViewModel(input, [Hold]);

        Assert.False(vm.CanToggleAll);
        Assert.False(Assert.Single(vm.Groups).CanToggle);
        Assert.False(vm.TrySubmit(Hold));
        Assert.False(noClose.TryCloseWithoutAttach());
        Assert.True(vm.TryCloseWithoutAttach());
        Assert.False(vm.TryCloseWithoutAttach());

        var result = Assert.IsType<ShipmentSelectionResult>(vm.Result);
        Assert.True(result.CloseWithoutAttach);
        Assert.Equal(Normal.Value, result.Decision);
        Assert.Equal(18, result.StepVersion);
        Assert.Empty(result.Orders);
    }

    [Fact]
    public void Secim_listesi_iki_hesapta_dokum_gosterir()
    {
        var stream = Stream();
        var a = Guid.NewGuid().ToString("N");
        var b = Guid.NewGuid().ToString("N");
        ShipmentSelectionOrder Of(string customer, string account) =>
            Order(stream, 100m) with { Account = account, CustomerId = customer };
        var orders = new[]
        {
            Of(a, "Instagram @a"), Of(b, "Instagram @b"), Of(b, "Instagram @b"), Of(b, "Instagram @b"),
            Of(b, "Instagram @b") with { IsShippingFee = true },
        };

        var vm = new ShipmentOrderSelectionViewModel(new(null, 400m, new(null, null, false), [stream], orders), [Normal]);

        Assert.Equal("Bu kolide 2 hesabın etiketi var: Instagram @b 3 · Instagram @a 1.", vm.AccountBreakdown);
        var group = Assert.Single(vm.Groups);
        Assert.Equal(["Instagram @a", "Instagram @b", "Instagram @b", "Instagram @b"],
            group.Products.Select(row => row.AccountText).Order(StringComparer.Ordinal));
        Assert.Equal(b, Assert.Single(group.ShippingFees).Order.CustomerId);
    }

    [Fact]
    public void Secim_listesi_tek_hesapta_ya_da_hesapsiz_dokum_gostermez()
    {
        var stream = Stream();
        var a = Guid.NewGuid().ToString("N");
        var single = new ShipmentOrderSelectionViewModel(new(null, 200m, new(null, null, false), [stream],
            [Order(stream, 100m) with { Account = "TikTok @a", CustomerId = a },
             Order(stream, 100m) with { Account = "TikTok @a", CustomerId = a }]), [Normal]);
        var none = new ShipmentOrderSelectionViewModel(new(null, 200m, new(null, null, false), [stream],
            [Order(stream, 100m), Order(stream, 100m)]), [Normal]);

        Assert.Null(single.AccountBreakdown);
        Assert.All(single.Groups.Single().Products, row => Assert.Equal("TikTok @a", row.AccountText));
        Assert.Null(none.AccountBreakdown);
        Assert.All(none.Groups.Single().Products, row => Assert.Null(row.AccountText));
    }

    // ── Kırmızı adres satırı (spec 2026-12-21 §9.2, A5; plan Görev 20) ─────────────────────────────────────────

    private const string AddressWarning = "Dikkat: hesapların adresleri farklı. Göndermeden önce adresi kontrol et.";

    [Fact]
    public void Secim_listesinde_farkli_adreste_kirmizi_satir()
    {
        var stream = Stream();
        var a = Guid.NewGuid().ToString("N");
        var b = Guid.NewGuid().ToString("N");
        var keys = new Dictionary<string, string?>
        {
            [a] = OrderDeck.Core.Customers.AddressKey.Of("Atatürk Cad.", "Kadıköy", "İstanbul"),
            [b] = OrderDeck.Core.Customers.AddressKey.Of("İnönü Sok.", "Çankaya", "Ankara"),
        };
        ShipmentSelectionOrder Of(string customer, string account) =>
            Order(stream, 100m) with { Account = account, CustomerId = customer };

        var vm = new ShipmentOrderSelectionViewModel(new(null, 300m, new(null, null, false), [stream],
                [Of(a, "Instagram @a"), Of(b, "Instagram @b"), Of(b, "Instagram @b")]), [Normal],
            localAddressKey: id => keys.GetValueOrDefault(id));

        Assert.NotNull(vm.AccountBreakdown);
        Assert.Equal(AddressWarning, vm.AddressWarning);

        var single = new ShipmentOrderSelectionViewModel(new(null, 300m, new(null, null, false), [stream],
                [Of(a, "Instagram @a"), Of(b, "Instagram @b") with { IsShippingFee = true }]), [Normal],
            localAddressKey: id => keys.GetValueOrDefault(id));
        Assert.Null(single.AccountBreakdown);
        Assert.Null(single.AddressWarning);
        var noLookup = new ShipmentOrderSelectionViewModel(new(null, 300m, new(null, null, false), [stream],
            [Of(a, "Instagram @a"), Of(b, "Instagram @b")]), [Normal]);
        Assert.Null(noLookup.AddressWarning);
    }

    [Fact]
    public void Secim_listesinde_silinmis_musteri_karsilastirmaya_girmez()
    {
        using var db = new OrderDeck.Tests.TestHelpers.InMemorySqlite();
        new OrderDeck.Core.Storage.MigrationRunner(db).Run();
        var customers = new OrderDeck.Core.Storage.Repositories.CustomerRepository(db);
        string Add(string address, string district, string city)
        {
            var id = Guid.NewGuid().ToString("N");
            customers.Insert(new OrderDeck.Core.Customers.Customer(id, "instagram", $"u{Guid.NewGuid():N}"[..12], null,
                null, 100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: address, Phone: null,
                City: city, District: district));
            return id;
        }
        var a = Add("Atatürk Cad.", "Kadıköy", "İstanbul");
        var b = Add("İnönü Sok.", "Çankaya", "Ankara");
        var stream = Stream();
        ShipmentOrderSelectionViewModel Vm() => new(new(null, 200m, new(null, null, false), [stream],
                [Order(stream, 100m) with { Account = "Instagram @a", CustomerId = a },
                 Order(stream, 100m) with { Account = "Instagram @b", CustomerId = b }]), [Normal],
            localAddressKey: id => OrderDeck.App.Formatting.AddressWarningText.LocalAddressKey(customers, id));

        Assert.Equal(AddressWarning, Vm().AddressWarning);

        using (var conn = db.Open())
            Dapper.SqlMapper.Execute(conn, "UPDATE Customer SET PurgedAt = 1 WHERE Id = @b", new { b });

        Assert.Null(Vm().AddressWarning);
    }

    private static ShipmentSelectionStream Stream() => new(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false);

    private static ShipmentSelectionOrder Order(ShipmentSelectionStream stream, decimal price) =>
        new(Guid.NewGuid(), Random.Shared.Next(1, 100), stream.Id, "instagram", null, price);

    private static void CheckTotals(ShipmentOrderSelectionViewModel vm, decimal products, decimal fee, decimal difference)
    {
        Assert.Equal(products, vm.ProductTotal);
        Assert.Equal(fee, vm.ShippingFee);
        Assert.Equal(difference, vm.Difference);
    }
}
