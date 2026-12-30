using System.Net.Http;
using FluentAssertions;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Tests.Sync;
using Xunit;
using static OrderDeck.Tests.Sync.SalesEditTestBed;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// Müşteri kartının "Ürün ekle" çekmecesi (plan 2026-12-18 W06; tasarım §6 "Masaüstü ekranları"): yerel katalog
/// kopyasında SK kodu, ad ve tam barkodla arama; satır başına katalog fiyatı (değiştirilebilir, 0 TL açık onayla, boş
/// fiyat gönderilmez), eksenli üründe beden seçimi; satırlar tek <c>add-sale</c> niyetiyle gider, kayıt sürerken ikinci
/// tıklama yeni niyet açmaz, başarıda kartın etiket listesi yenilenir. Sonucu bilinmeyen niyet satır içinde
/// "Tekrar dene" ile aynen yinelenir. Gerçek yönlendirici ve sahte sunucu (<see cref="SalesEditTestBed"/>).
/// </summary>
public sealed class OffBroadcastSaleViewModelTests : IDisposable
{
    private readonly SalesEditTestBed _bed = new();

    public void Dispose() => _bed.Dispose();

    private sealed record Catalog(Guid Customer, Guid Shirt, Guid M, Guid Xl, Guid Mug);

    /// <summary>Mod On ve hazır lisans; sunucuda ve yerel katalog kopyasında aynı iki ürün: eksenli gömlek (M, XL
    /// etkin, S pasif) ve eksensiz kupa. <paramref name="inactiveS"/> pasif S bedeninin kimliğini ve barkodunu
    /// değiştirir; <paramref name="shirtProductBarcode"/> doluysa gömleğin ürün barkodu olur (satıcı ekseni yok: ''
    /// hedefi).</summary>
    private Catalog Seed((Guid Id, string Barcode)? inactiveS = null, string? shirtProductBarcode = null)
    {
        _bed.ModeOn();
        _bed.Server.OffBroadcastReady = true;
        var customer = _bed.SaleCustomer();
        var shirt = Guid.NewGuid();
        var m = Guid.NewGuid();
        var xl = Guid.NewGuid();
        var mug = Guid.NewGuid();
        _bed.Server.SeedSaleProduct(shirt, "SK00101", "Kışlık Gömlek",
            new Dictionary<Guid, string> { [m] = "M", [xl] = "XL" });
        _bed.Server.SeedSaleProduct(mug, "SK00202", "Kupa");
        new CatalogReplicaRepository(_bed.Db).Replace(
            [
                new CatalogProduct(N(shirt), null, "SK00101", "SK00101", "Kışlık Gömlek", 450m, null,
                    "Beden", 2, null, null, null, 0),
                new CatalogProduct(N(mug), null, "SK00202", "SK00202", "Kupa", 120m, null,
                    null, null, null, null, null, 0),
            ],
            [
                new CatalogVariant(N(m), N(shirt), "M", null, "8690000000101", true, 0),
                new CatalogVariant(N(xl), N(shirt), "XL", null, "8690000000118", true, 1),
                new CatalogVariant(N(inactiveS?.Id ?? Guid.NewGuid()), N(shirt), "S", null,
                    inactiveS?.Barcode ?? "8690000000125", false, 2),
                new CatalogVariant(N(Guid.NewGuid()), N(mug), null, null, null, true, 0),
            ],
            [], [],
            shirtProductBarcode is null ? null : [new CatalogProductBarcode(N(shirt), null, shirtProductBarcode)]);
        return new Catalog(customer, shirt, m, xl, mug);
    }

    private OffBroadcastSaleViewModel Sale(Guid customer) =>
        new(N(customer), new CatalogReplicaRepository(_bed.Db), _bed.Router);

    /// <summary>Çekmeceyi açmaz (WPF yok): testin verdiği işi çekmece açıkken yapar, sonucunu döner.</summary>
    private sealed class ScriptedDrawers : IDrawerService
    {
        public Func<Task<bool>>? OnShow { get; set; }
        public List<string> Titles { get; } = new();

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent)
        {
            Titles.Add(title);
            return OnShow?.Invoke() ?? Task.FromResult(false);
        }

        public bool CloseTop() => false;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    private sealed class FixedClock : IClock
    {
        public long UnixNow() => 1_791_000_000L;
    }

    /// <summary>Gerçek yönlendirici ve yerel katalogla müşteri kartı; bakiye isteği ayrı, sessiz istemciye gider.</summary>
    private CustomerDetailViewModel Card(IDrawerService drawers)
    {
        var balanceApi = new LicenseApiClient(
            new HttpClient(new StubHandler()) { BaseAddress = new Uri("https://stub") }, new LicenseTokenStore());
        return new CustomerDetailViewModel(_bed.Customers, _bed.LabelRepo, _bed.Labels, new GiveawayRepository(_bed.Db),
            new StreamSessionService(_bed.Sessions, new FixedClock()), balanceApi, drawers,
            editor: _bed.Router, catalog: new CatalogReplicaRepository(_bed.Db));
    }

    [Fact]
    public void YerelArama_KodAdBarkod()
    {
        var c = Seed();
        var vm = Sale(c.Customer);

        vm.SearchText = "sk00202";
        vm.Results.Select(r => r.ProductId).Should().Equal(N(c.Mug));

        vm.SearchText = "kışlık gömlek";
        var byName = vm.Results.Should().ContainSingle().Subject;
        byName.ProductId.Should().Be(N(c.Shirt));
        byName.MatchedVariantId.Should().BeNull();

        vm.SearchText = "8690000000118";
        var byBarcode = vm.Results.Should().ContainSingle().Subject;
        byBarcode.ProductId.Should().Be(N(c.Shirt));
        byBarcode.MatchedVariantId.Should().Be(N(c.Xl));

        vm.AddCommand.Execute(byBarcode);

        var line = vm.Lines.Should().ContainSingle().Subject;
        line.HasAxis.Should().BeTrue();
        line.Variants.Select(v => v.Text).Should().Equal(new[] { "M", "XL" }, "pasif beden sunulmaz");
        line.SelectedVariant!.Id.Should().Be(N(c.Xl), "barkodun bedeni seçili gelir");
        vm.SearchText.Should().BeEmpty("eklenen ürünün araması temizlenir");

        vm.AddCommand.Execute(byName);
        vm.Lines[1].SelectedVariant.Should().BeNull("adla bulunan eksenli üründe beden seçilir");
    }

    [Fact]
    public void YerelArama_UrunBarkodu_UrunuBulur_BedenSecilmez()
    {
        var urunBarkodu = 7601.ToString("D10");
        var c = Seed(shirtProductBarcode: urunBarkodu);
        var vm = Sale(c.Customer);

        vm.SearchText = $" {urunBarkodu} ";
        var result = vm.Results.Should().ContainSingle().Subject;
        result.ProductId.Should().Be(N(c.Shirt));
        result.MatchedVariantId.Should().BeNull("ürün barkodu bir bedeni göstermez");

        vm.AddCommand.Execute(result);
        var line = vm.Lines.Should().ContainSingle().Subject;
        line.Variants.Select(v => v.Text).Should().Equal(new[] { "M", "XL" }, "bütün etkin bedenler sunulur");
        line.SelectedVariant.Should().BeNull("beden elle seçilir");

        vm.SearchText = urunBarkodu[1..];
        vm.Results.Should().BeEmpty("numara parça eşleşmez");
        vm.SearchText = urunBarkodu[..^1];
        vm.Results.Should().BeEmpty("baş parçası da eşleşmez");
    }

    [Fact]
    public async Task UrunEkle_SifirFiyatOnayIster()
    {
        var c = Seed();
        var drawers = new ScriptedDrawers();
        var card = Card(drawers);
        card.Load(N(c.Customer)).Should().BeTrue();
        card.Labels.Should().BeEmpty();
        IReadOnlyList<string> added = [];

        drawers.OnShow = async () =>
        {
            var vm = card.OffBroadcastSale!;
            vm.SaveCommand.CanExecute(null).Should().BeFalse("satır yokken kaydedilmez");

            vm.SearchText = "SK00101";
            vm.AddCommand.Execute(vm.Results.Single());
            var shirt = vm.Lines[0];
            shirt.PriceText.Should().Be("450", "katalog fiyatı önerilir");
            vm.SaveCommand.CanExecute(null).Should().BeFalse("eksenli üründe beden seçilmeden kaydedilmez");
            shirt.SelectedVariant = shirt.Variants.Single(v => v.Text == "XL");
            vm.SaveCommand.CanExecute(null).Should().BeTrue();
            shirt.PriceText = "375,50";

            vm.SearchText = "kupa";
            vm.AddCommand.Execute(vm.Results.Single());
            var mug = vm.Lines[1];
            mug.HasAxis.Should().BeFalse("eksensiz üründe seçim istenmez");
            mug.PriceText.Should().Be("120");
            mug.PriceText = "";
            vm.SaveCommand.CanExecute(null).Should().BeFalse("boş fiyat kaydedilmez");
            mug.PriceText = "0";
            mug.IsZeroPrice.Should().BeTrue();
            vm.SaveCommand.CanExecute(null).Should().BeFalse("0 TL onaysız kaydedilmez");
            await vm.SaveCommand.ExecuteAsync(null);
            _bed.Server.CommandCalls.Should().BeEmpty("geçersiz satırla istek gitmez");
            mug.ZeroPriceConfirmed = true;
            vm.SaveCommand.CanExecute(null).Should().BeTrue();

            var hold = _bed.Server.Hold(FakeSalesServer.SalesCommands);
            var saving = vm.SaveCommand.ExecuteAsync(null);
            await hold.Arrived;
            vm.SaveCommand.CanExecute(null).Should().BeFalse("kayıt sürüyor");
            vm.CanEdit.Should().BeFalse("kayıt sürerken form kilitli");
            vm.SaveCommand.Execute(null);   // ikinci tıklama
            hold.Release();
            await saving;

            vm.Error.Should().BeNull();
            vm.IsSaved.Should().BeTrue();
            added = vm.Added.Select(l => l.Id).ToList();
            return true;
        };

        await card.AddOffBroadcastSaleCommand.ExecuteAsync(null);

        drawers.Titles.Should().Equal("Ürün ekle");
        var call = _bed.Server.CommandCalls.Should().ContainSingle("iki satır tek niyetle, ikinci tıklama yeni niyet açmadı")
            .Subject.Command;
        call.Kind.Should().Be("add-sale");
        var payload = call.Payload!.Value;
        payload.GetProperty("customerId").GetString().Should().Be(N(c.Customer));
        var items = payload.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("productId").GetGuid()).Should().Equal(c.Shirt, c.Mug);
        items[0].GetProperty("productVariantId").GetGuid().Should().Be(c.Xl);
        items[1].GetProperty("productVariantId").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        items.Select(i => i.GetProperty("price").GetDecimal()).Should().Equal(375.50m, 0m);
        items.Select(i => i.GetProperty("zeroPriceConfirmed").GetBoolean()).Should().Equal(false, true);
        _bed.Server.AllOrders().Where(o => o.Row.CustomerId == N(c.Customer)).Should().HaveCount(2, "tek satış");

        added.Should().HaveCount(2);
        card.Labels.Select(l => l.Id).Should().BeEquivalentTo(added, "başarıdan sonra kartın etiket listesi yenilenir");
        card.LabelsMessage.Should().Be("Yayın dışı satış eklendi. Etiket sağ paneldeki \"Yayın dışı\" listesinden basılır.");
        card.OffBroadcastSale.Should().BeNull("çekmece kapandı");
    }

    /// <summary>
    /// m3 (PM kararı): canlı yayın sürerken de "Ürün ekle" açıktır. Kart yalnız bu yayının etiketlerini gösterir ve
    /// "Yayın dışı" listesi yayın bitene kadar açılmaz; başarı metni etiketin yayın bitince basılacağını söyler.
    /// </summary>
    [Fact]
    public async Task UrunEkle_YayinSurerken_EtiketYayinBitinceBasilir()
    {
        var c = Seed();
        _bed.LocalSession(ended: false);
        var drawers = new ScriptedDrawers();
        var card = Card(drawers);
        card.Load(N(c.Customer)).Should().BeTrue();
        card.LabelsSectionTitle.Should().Be("Bu yayındaki etiketler", "ön koşul: canlı yayın sürüyor");
        card.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeTrue("yayın sürerken de satış eklenebilir");
        drawers.OnShow = async () =>
        {
            var vm = card.OffBroadcastSale!;
            vm.SearchText = "kupa";
            vm.AddCommand.Execute(vm.Results.Single());
            await vm.SaveCommand.ExecuteAsync(null);
            vm.Error.Should().BeNull();
            vm.IsSaved.Should().BeTrue();
            return true;
        };

        await card.AddOffBroadcastSaleCommand.ExecuteAsync(null);

        _bed.Server.CommandCalls.Should().ContainSingle(call => call.Command.Kind == "add-sale");
        card.LabelsMessage.Should().Be(
            "Yayın dışı satış eklendi. Etiket yayın bitince sağ paneldeki \"Yayın dışı\" listesinden basılır.");
    }

    [Fact]
    public async Task SonucuBilinmeyen_SatirIcindeTekrarDene()
    {
        var c = Seed();
        var vm = Sale(c.Customer);
        var applied = 0;
        vm.LabelsAdded += (_, _) => applied++;
        vm.SearchText = "kupa";
        vm.AddCommand.Execute(vm.Results.Single());
        _bed.Server.LoseNextResponse(FakeSalesServer.Commands);

        await vm.SaveCommand.ExecuteAsync(null);

        vm.Error.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli");
        vm.IsSaved.Should().BeFalse();
        vm.RetryCommand.CanExecute(null).Should().BeTrue();
        vm.CanEdit.Should().BeFalse("sonucu bilinmeyen satış düzenlenmez: tekrar, gösterileni gönderir");
        vm.SaveCommand.CanExecute(null).Should().BeFalse();
        var first = _bed.Server.CommandCalls.Single().Command.CommandId;

        await vm.RetryCommand.ExecuteAsync(null);

        vm.Error.Should().BeNull();
        vm.IsSaved.Should().BeTrue();
        applied.Should().Be(1);
        vm.Added.Should().ContainSingle();
        _bed.Server.CommandCalls.Select(x => x.Command.CommandId).Should().Equal(first, first);
        var log = _bed.Server.CommandLog(first!.Value)!;
        log.Applications.Should().Be(1);
        log.Replays.Should().Be(1);
        _bed.Server.AllOrders().Where(o => o.Row.CustomerId == N(c.Customer)).Should().ContainSingle();
    }

    // W06 incelemesi: aynı müşterinin önceki satışının sonucu bilinmiyor (başka çekmecede yanıtı kayboldu). Bu
    // çekmecenin satırları gönderilmez ve düzenlenebilir kalır; "Tekrar dene" önceki satışı aynen kaydeder, sonra bu
    // çekmecenin satışı yeni niyetle gider.
    [Fact]
    public async Task OncekiSatisBilinmiyor_TekrarDeneOnuKaydeder_BuSatirlarSonraGider()
    {
        var c = Seed();
        var earlier = Sale(c.Customer);
        earlier.SearchText = "kupa";
        earlier.AddCommand.Execute(earlier.Results.Single());
        _bed.Server.LoseNextResponse(FakeSalesServer.Commands);
        await earlier.SaveCommand.ExecuteAsync(null);
        var lost = _bed.Server.CommandCalls.Single().Command.CommandId;
        _bed.StateReceivedAt = DateTimeOffset.UtcNow.AddSeconds(1);   // yeni sales/state: yeniden çevrimiçi

        var vm = Sale(c.Customer);
        var applied = 0;
        vm.LabelsAdded += (_, _) => applied++;
        vm.SearchText = "SK00101";
        vm.AddCommand.Execute(vm.Results.Single());
        vm.Lines[0].SelectedVariant = vm.Lines[0].Variants.Single(v => v.Text == "XL");

        await vm.SaveCommand.ExecuteAsync(null);

        vm.Error.Should().Be("Önceki satışın sonucu bilinmiyor; önce Tekrar dene ile onu gönder.");
        vm.CanEdit.Should().BeTrue("bu çekmecenin satırları gönderilmedi");
        vm.SaveCommand.CanExecute(null).Should().BeTrue();
        vm.RetryCommand.CanExecute(null).Should().BeTrue();
        _bed.Server.CommandCalls.Should().ContainSingle("yeni niyet açılmadı");

        await vm.RetryCommand.ExecuteAsync(null);

        vm.Error.Should().BeNull();
        vm.Info.Should().Be(OffBroadcastSaleViewModel.EarlierSaleSaved);
        vm.IsSaved.Should().BeFalse("bu çekmecenin satışı henüz gitmedi");
        vm.CanEdit.Should().BeTrue();
        vm.RetryCommand.CanExecute(null).Should().BeFalse();
        applied.Should().Be(1, "önceki satış yazıldı: kart listesi yenilenir");
        _bed.Server.CommandCalls.Select(x => x.Command.CommandId).Should().Equal(lost, lost);
        _bed.Server.AllOrders().Where(o => o.Row.CustomerId == N(c.Customer)).Should().ContainSingle("önceki satış bir kez");

        await vm.SaveCommand.ExecuteAsync(null);

        vm.Error.Should().BeNull();
        vm.IsSaved.Should().BeTrue();
        applied.Should().Be(2);
        _bed.Server.CommandCalls.Should().HaveCount(3);
        _bed.Server.CommandCalls[^1].Command.CommandId.Should().NotBe(lost!.Value, "bu çekmecenin satışı yeni niyetle");
        _bed.Server.AllOrders().Where(o => o.Row.CustomerId == N(c.Customer)).Should().HaveCount(2);
    }

    // W06 incelemesi: kopyada barkod dizini tekil değil; aynı barkod pasif ve etkin iki bedende olabilir. Ürün etkin
    // bedenin barkoduyla bulunur; seçili gelen beden de o etkin bedendir (pasif ikiz kimlik sırasında önde olsa da).
    [Fact]
    public void Barkod_PasifIkizdeDeVarsa_EtkinBedenSeciliGelir()
    {
        var c = Seed(inactiveS: (new Guid("00000000-0000-0000-0000-000000000001"), "8690000000118"));
        var vm = Sale(c.Customer);

        vm.SearchText = "8690000000118";

        var result = vm.Results.Should().ContainSingle().Subject;
        result.ProductId.Should().Be(N(c.Shirt));
        result.MatchedVariantId.Should().Be(N(c.Xl), "pasif beden satılamaz");
    }
}
