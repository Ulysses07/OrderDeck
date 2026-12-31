using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Ürün barkodunun panel HTTP davranışı, bayrak açık (tasarım §5.3–§5.6): numara ne zaman verilir, satırlar ne zaman
/// silinir. InMemory; yarış, kilit ve harmanlama iddiaları <c>AutoBarcodeRelationalTests</c>'tedir. Her test kendi
/// dükkânını açar (<see cref="PanelProductCompleteTests.OpenShopAsync"/>): sayaç lisans başına, numaralar 1'den başlar.
/// </summary>
public sealed class PanelProductBarcodesTests(ProductBarcodesApiFactory factory) : IClassFixture<ProductBarcodesApiFactory>
{
    private const string Products = "/api/panel/products";

    [Fact]
    public async Task UrunKaydi_SaticiEkseniYoksaTekNumara_SaticiEksenliVaryantsizAlmaz()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var plain = await CreateAsync(shop.Owner, "Örnek Şal");
        var sized = await CreateAsync(shop.Owner, "Örnek Elbise", "Beden", 2);
        var colored = await CreateAsync(shop.Owner, "Örnek Etek", "Renk", 1);
        plain.GetProperty("variants")[0].GetProperty("barcode").GetString().Should().Be(BarcodeAllocator.Format(1));   // otomatik satır ürün barkodu değil
        (await RowsAsync(Id(plain))).Should().Equal(("", (string?)null, BarcodeAllocator.Format(2)));
        (await RowsAsync(Id(sized))).Should().Equal(("", (string?)null, BarcodeAllocator.Format(3)));
        (await RowsAsync(Id(colored))).Should().BeEmpty();
        (await NextAsync(shop.LicenseId)).Should().Be(4);
    }

    [Fact]
    public async Task Guncelleme_EksikBosHedefiTamamlar_SonrakiGuncellemeAyirmaz()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var old = await SeedProductAsync(shop.LicenseId, "ESKI-ELBISE", "Örnek Elbise", "Beden", AxisRole.Viewer);   // özellikten önce açılmış kart
        var card = await GetAsync(shop.Owner, old);
        (await PutAxesAsync(shop.Owner, card, "Beden", 2)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAxesAsync(shop.Owner, card, "Beden", 2)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync(old)).Should().Equal(("", (string?)null, BarcodeAllocator.Format(1)));
        (await NextAsync(shop.LicenseId)).Should().Be(2);
    }

    [Fact]
    public async Task EksenKapatma_OtomatikSatirVeBosHedef_TekAyirma()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var colored = await CreateAsync(shop.Owner, "Örnek Etek", "Renk", 1);
        var closed = await PutAxesAsync(shop.Owner, colored, null, null);
        closed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await closed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("variants")[0].GetProperty("barcode").GetString()
            .Should().Be(BarcodeAllocator.Format(1));
        (await RowsAsync(Id(colored))).Should().Equal(("", (string?)null, BarcodeAllocator.Format(2)));
    }

    [Fact]
    public async Task ArsivdenCikarma_NumaraVermez_UrunSilme_SatirlariSiler()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var archived = await SeedProductAsync(shop.LicenseId, "ESKI-SAL", "Örnek Şal", archived: true);
        (await shop.Owner.PostAsync($"/api/panel/products/{archived}/unarchive", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync(archived)).Should().BeEmpty();
        (await NextAsync(shop.LicenseId)).Should().BeNull();
        var plain = await CreateAsync(shop.Owner, "Örnek Etek");
        (await RowsAsync(Id(plain))).Should().ContainSingle();                            // silme iddiası boş tabloda geçmesin
        (await shop.Owner.DeleteAsync($"/api/panel/products/{Id(plain)}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RowsAsync(Id(plain))).Should().BeEmpty();
    }

    [Fact]
    public async Task TopluEkleme_YeniRenkBasinaBirNumara_AyniNormTekNumara_IlkYazim()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var card = await CreateAsync(shop.Owner, "Örnek Elbise", "Renk", 1, "Beden", 2);
        var resp = await BulkAsync(shop.Owner, Id(card), ("Kırmızı", "S", null), ("kırmızı", "M", null), ("Mavi", "S", null));
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("barcode").GetString())
            .Should().Equal(BarcodeAllocator.Format(1), BarcodeAllocator.Format(2), BarcodeAllocator.Format(3));
        (await RowsAsync(Id(card))).Should().Equal(("Renk", "Kırmızı", BarcodeAllocator.Format(4)), ("Renk", "Mavi", BarcodeAllocator.Format(5)));
        (await NextAsync(shop.LicenseId)).Should().Be(6);
    }

    [Fact]
    public async Task TopluEkleme_SaticiIkinciEksende_HedefSatirlariIkinciEksenDegeriyle()
    {
        // Satıcı ekseni 2'de: hedefler bedenin (eksen 1) değil rengin değerleriyle doğar.
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var card = await CreateAsync(shop.Owner, "Örnek Elbise", "Beden", 2, "Renk", 1);
        var resp = await BulkAsync(shop.Owner, Id(card), ("S", "Siyah", null), ("M", "siyah", null), ("S", "Mavi", null));
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("barcode").GetString())
            .Should().Equal(BarcodeAllocator.Format(1), BarcodeAllocator.Format(2), BarcodeAllocator.Format(3));
        (await RowsAsync(Id(card))).Should().Equal(("Renk", "Siyah", BarcodeAllocator.Format(4)), ("Renk", "Mavi", BarcodeAllocator.Format(5)));
        (await NextAsync(shop.LicenseId)).Should().Be(6);
    }

    [Fact]
    public async Task TekliEkleme_YeniRenkNumaraAlir_AyniNormdakiYazimAlmaz()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var card = await CreateAsync(shop.Owner, "Örnek Elbise", "Renk", 1, "Beden", 2);
        foreach (var (color, size) in new[] { ("Siyah", "S"), ("siyah", "M"), ("Beyaz", "S") })
            (await AddAsync(shop.Owner, Id(card), color, size)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await RowsAsync(Id(card))).Should().Equal(("Renk", "Siyah", BarcodeAllocator.Format(2)), ("Renk", "Beyaz", BarcodeAllocator.Format(5)));
        (await NextAsync(shop.LicenseId)).Should().Be(6);
    }

    [Fact]
    public async Task TekliEkleme_SaticiIkinciEksende_HedefSatirlariIkinciEksenDegeriyle()
    {
        // Satıcı ekseni 2'de: hedefler bedenin (eksen 1) değil rengin değerleriyle doğar.
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var card = await CreateAsync(shop.Owner, "Örnek Elbise", "Beden", 2, "Renk", 1);
        foreach (var (size, color) in new[] { ("S", "Siyah"), ("M", "Siyah"), ("S", "Beyaz") })
            (await AddAsync(shop.Owner, Id(card), size, color)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await RowsAsync(Id(card))).Should().Equal(("Renk", "Siyah", BarcodeAllocator.Format(2)), ("Renk", "Beyaz", BarcodeAllocator.Format(5)));
        (await NextAsync(shop.LicenseId)).Should().Be(6);
    }

    [Fact]
    public async Task ElleBedenBarkodu_UrunBarkodunaEsitse409_TekliVeToplu()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        await CreateAsync(shop.Owner, "Örnek Şal");                                     // '' hedefi Format(2)
        var colored = await CreateAsync(shop.Owner, "Örnek Etek", "Renk", 1);
        var taken = BarcodeAllocator.Format(2);
        var detail = $"'{taken}' bir ürünün barkodu; varyanta verilemez. Başka bir barkod yaz ya da boş bırak.";
        await ExpectAsync(await AddAsync(shop.Owner, Id(colored), "Siyah", barcode: taken), 409, "barcode-is-product-barcode", detail);
        await ExpectAsync(await BulkAsync(shop.Owner, Id(colored), ("Siyah", null, null), ("Mavi", null, taken)), 409, "barcode-is-product-barcode", detail);
        (await GetAsync(shop.Owner, Id(colored))).GetProperty("variants").GetArrayLength().Should().Be(0);
        (await RowsAsync(Id(colored))).Should().BeEmpty();
        (await NextAsync(shop.LicenseId)).Should().Be(3);
    }

    [Fact]
    public async Task TekliVeTopluEkleme_ElleOnHaneliBarkod_HedefNumarasiOnuAtlar()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var first = await CreateAsync(shop.Owner, "Örnek Etek", "Renk", 1);
        (await AddAsync(shop.Owner, Id(first), "Siyah", barcode: BarcodeAllocator.Format(1))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await RowsAsync(Id(first))).Should().Equal(("Renk", "Siyah", BarcodeAllocator.Format(2)));
        var second = await CreateAsync(shop.Owner, "Örnek Bluz", "Renk", 1);
        var bulk = await BulkAsync(shop.Owner, Id(second), ("Mavi", null, BarcodeAllocator.Format(4)), ("Yeşil", null, null));
        bulk.StatusCode.Should().Be(HttpStatusCode.OK);
        (await bulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("barcode").GetString())
            .Should().Equal(BarcodeAllocator.Format(4), BarcodeAllocator.Format(3));
        (await RowsAsync(Id(second))).Should().Equal(("Renk", "Mavi", BarcodeAllocator.Format(5)), ("Renk", "Yeşil", BarcodeAllocator.Format(6)));
        (await NextAsync(shop.LicenseId)).Should().Be(7);
    }

    [Fact]
    public async Task AdDegisimi_SatiriTasir_VarOlanaTasimaz_EskiDegerKullanimdaysaYeniNumara()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var card = await CreateAsync(shop.Owner, "Örnek Elbise", "Renk", 1, "Beden", 2);
        var made = await (await BulkAsync(shop.Owner, Id(card), ("Kırmızı", "S", null), ("Kırmızı", "M", null), ("Mavi", "S", null)))
            .Content.ReadFromJsonAsync<JsonElement>();                                         // bedenler 1–3; Kırmızı 4, Mavi 5
        Guid V(int i) => made.GetProperty("variants")[i].GetProperty("id").GetGuid();
        string B(int i) => made.GetProperty("variants")[i].GetProperty("barcode").GetString()!;
        (await PutVariantAsync(shop.Owner, Id(card), V(2), "Lacivert", "S", true, B(2))).StatusCode.Should().Be(HttpStatusCode.OK); // taşınır
        (await PutVariantAsync(shop.Owner, Id(card), V(0), "Yeşil", "S", true, B(0))).StatusCode.Should().Be(HttpStatusCode.OK);    // Kırmızı M'de: yeni
        (await PutVariantAsync(shop.Owner, Id(card), V(0), "Lacivert", "M", true, B(0))).StatusCode.Should().Be(HttpStatusCode.OK); // var olana: yetim
        (await RowsAsync(Id(card))).Should().Equal(("Renk", "Kırmızı", BarcodeAllocator.Format(4)), ("Renk", "Lacivert", BarcodeAllocator.Format(5)),
            ("Renk", "Yeşil", BarcodeAllocator.Format(6)));
        (await NextAsync(shop.LicenseId)).Should().Be(7);
    }

    // Satıcı değeri değişir, eski değer başka bedende yok ama hedef satırı da yok (özellikten önce açılmış kart ya da geri
    // alma penceresinde yazılmamış satır): taşınacak satır olmadığından yeni değer numara alır. Dal "eski satır varsa taşı,
    // yoksa bir şey yapma"ya daralırsa yeni renk onarım işine kadar satırsız kalır.
    [Fact]
    public async Task AdDegisimi_EskiDegerinSatiriYoksa_YeniDegerNumaraAlir()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var old = await SeedProductAsync(shop.LicenseId, "ESKI-ETEK", "Örnek Etek", "Renk", AxisRole.Seller);   // özellikten önce açılmış kart
        var typed = $"EL-{Guid.NewGuid():N}"[..14];                                          // sayaç biçiminde değil: dokunuş yok
        var size = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.ProductVariants.Add(new ProductVariant
            {
                Id = size, LicenseId = shop.LicenseId, ProductId = old, Axis1Value = "Siyah", Barcode = typed,
                IsActive = true, CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }
        (await RowsAsync(old)).Should().BeEmpty();
        (await PutVariantAsync(shop.Owner, old, size, "Beyaz", null, true, typed)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync(old)).Should().Equal(("Renk", "Beyaz", BarcodeAllocator.Format(1)));
        (await NextAsync(shop.LicenseId)).Should().Be(2);
    }

    // Aynı güncellemede satıcı değeri değişir (eski değer başka bedende sürer: yeni numara ayrılır) ve bedene sayaç
    // biçiminde, sayaçta sıradaki elle değer yazılır. Ayırma o değeri atlar; iki tabloda aynı numara doğmaz. Elle değer
    // ayırmaya verilmeseydi yeni rengin numarası bedeninkine eşit çıkardı; InMemory'de iki tablolu indeks yok, kayıt
    // yine geçerdi. Satıcı ekseni ikinci eksendeyken aynısı.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdDegisimiVeElleOnHaneliBarkod_AyniIstekte_HedefNumarasiOnuAtlar(bool sellerOnAxis2)
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var card = sellerOnAxis2
            ? await CreateAsync(shop.Owner, "Örnek Elbise", "Beden", 2, "Renk", 1)
            : await CreateAsync(shop.Owner, "Örnek Elbise", "Renk", 1, "Beden", 2);
        (string, string?, string?) Item(string color, string size) => sellerOnAxis2 ? (size, color, null) : (color, size, null);
        var bulk = await BulkAsync(shop.Owner, Id(card), Item("Siyah", "S"), Item("Siyah", "M"));
        bulk.StatusCode.Should().Be(HttpStatusCode.OK);
        var small = (await bulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("variants")[0];   // bedenler 1–2; Siyah 3
        (await NextAsync(shop.LicenseId)).Should().Be(4);
        var manual = BarcodeAllocator.Format(4);
        var (axis1, axis2) = sellerOnAxis2 ? ("S", "Beyaz") : ("Beyaz", "S");
        var resp = await PutVariantAsync(shop.Owner, Id(card), Id(small), axis1, axis2, true, manual);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        JsonSerializer.Deserialize<JsonElement>(raw).GetProperty("barcode").GetString().Should().Be(manual);
        (await GetAsync(shop.Owner, Id(card))).GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("barcode").GetString())
            .Should().BeEquivalentTo(BarcodeAllocator.Format(2), manual);
        (await RowsAsync(Id(card))).Should().Equal(("Renk", "Siyah", BarcodeAllocator.Format(3)), ("Renk", "Beyaz", BarcodeAllocator.Format(5)));
        (await NextAsync(shop.LicenseId)).Should().Be(6);
    }

    [Fact]
    public async Task Guncelleme_ElleBarkodUrunBarkodunaEsitse409()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        await CreateAsync(shop.Owner, "Örnek Şal");                                       // '' hedefi Format(2)
        var colored = await CreateAsync(shop.Owner, "Örnek Etek", "Renk", 1);
        var size = await (await AddAsync(shop.Owner, Id(colored), "Siyah")).Content.ReadFromJsonAsync<JsonElement>();   // beden 3, hedef 4
        var taken = BarcodeAllocator.Format(2);
        await ExpectAsync(await PutVariantAsync(shop.Owner, Id(colored), Id(size), "Siyah", null, true, taken), 409, "barcode-is-product-barcode",
            $"'{taken}' bir ürünün barkodu; varyanta verilemez. Başka bir barkod yaz ya da boş bırak.");
        (await GetAsync(shop.Owner, Id(colored))).GetProperty("variants")[0].GetProperty("barcode").GetString().Should().Be(BarcodeAllocator.Format(3));
    }

    [Fact]
    public async Task Pasiflestirme_DegismeyenBarkodla_SayacaYazmaz_YeniElleOnHaneliDokunur()
    {
        await using var watched = new CounterWatchFactory();
        var shop = await PanelProductCompleteTests.OpenShopAsync(watched);
        var colored = await CreateAsync(shop.Owner, "Örnek Etek", "Renk", 1);
        var size = await (await AddAsync(shop.Owner, Id(colored), "Siyah")).Content.ReadFromJsonAsync<JsonElement>();
        var states = new List<EntityState>();
        Task Capture(DbContext ctx) { states.AddRange(ctx.ChangeTracker.Entries<BarcodeCounter>().Select(e => e.State)); return Task.CompletedTask; }
        watched.Hook.Once(Capture);
        (await PutVariantAsync(shop.Owner, Id(colored), Id(size), "Siyah", null, false, size.GetProperty("barcode").GetString()))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        states.Should().BeEmpty("beden pasife alınırken aynı barkod sayaca dokunmaz");
        watched.Hook.Once(Capture);
        (await PutVariantAsync(shop.Owner, Id(colored), Id(size), "Siyah", null, false, BarcodeAllocator.Format(9))).StatusCode.Should().Be(HttpStatusCode.OK);
        states.Should().Equal(EntityState.Modified);
    }

    [Fact]
    public async Task Arama_SifirlariDusmusNumara_UrunBarkoduSayilmaz()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var plain = await SeedProductAsync(shop.LicenseId, "ESKI-SAL", "Örnek Şal");
        await SeedRowsAsync(shop.LicenseId, plain, ("", null, 57));
        var blouse = await CreateAsync(shop.Owner, "Örnek Bluz", "Beden", 2);
        (await AddAsync(shop.Owner, Id(blouse), "S", barcode: "57")).StatusCode.Should().Be(HttpStatusCode.Created);
        async Task<Guid[]> ListAsync(string q) => (await shop.Owner.GetFromJsonAsync<JsonElement>($"/api/panel/products?q={Uri.EscapeDataString(q)}"))
            .GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToArray();
        (await ListAsync("57")).Should().Equal(Id(blouse));
        (await ListAsync(BarcodeAllocator.Format(57))).Should().Equal(plain);
    }

    [Fact]
    public async Task KatalogYaniti_YalnizCanliHedefler_NormSirasi_HamYazim()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var card = await CreateAsync(shop.Owner, "Örnek Elbise", "Renk", 1, "Beden", 2);
        (await BulkAsync(shop.Owner, Id(card), ("kırmızı", "S", null), ("Mavi", "S", null), ("Çivit", "M", null))).EnsureSuccessStatusCode();
        await SeedRowsAsync(shop.LicenseId, Id(card), ("Model", "Kırmızı", 90), ("Renk", "Yeşil", 91), ("", null, 92));   // uyuyan, yetim, uyuyan
        var got = await GetAsync(shop.Owner, Id(card));
        got.EnumerateObject().Last().Name.Should().Be("productBarcodes");
        got.GetProperty("productBarcodes").EnumerateArray().Should().OnlyContain(b => b.EnumerateObject().Select(p => p.Name).SequenceEqual(new[] { "sellerAxisValue", "barcode" }));
        BarcodesOf(got).Should().Equal(("Çivit", BarcodeAllocator.Format(6)), ("kırmızı", BarcodeAllocator.Format(4)), ("Mavi", BarcodeAllocator.Format(5)));
    }

    [Fact]
    public async Task KatalogYaniti_SaticiEkseniYoksaTekSatir_VaryantsizSaticiEksenliBosDizi_TekEkranKaydiDahil()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        BarcodesOf(await CreateAsync(shop.Owner, "Örnek Şal")).Should().Equal(((string?)null, BarcodeAllocator.Format(2)));
        BarcodesOf(await CreateAsync(shop.Owner, "Örnek Etek", "Renk", 1)).Should().BeEmpty();
        var complete = await shop.Owner.PostAsJsonAsync(PanelProductCompleteTests.Complete, PanelProductCompleteTests.Bedenli(Guid.NewGuid(), ("S", null), ("M", null)));
        complete.StatusCode.Should().Be(HttpStatusCode.Created);
        BarcodesOf(await complete.Content.ReadFromJsonAsync<JsonElement>()).Should().Equal(((string?)null, BarcodeAllocator.Format(5)));
    }

    [Fact]
    public async Task YasamDongusu_ArsivGeriCikarmaDuzenlemeYeniKod_NumaraAyniKalir()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var card = await CreateAsync(shop.Owner, "Örnek Şal");
        var id = Id(card);
        (string?, string)[] same = [(null, BarcodeAllocator.Format(2))];
        async Task<JsonElement> BodyAsync(Task<HttpResponseMessage> call) => await (await call).Content.ReadFromJsonAsync<JsonElement>();
        BarcodesOf(await BodyAsync(shop.Owner.PostAsync($"/api/panel/products/{id}/archive", null))).Should().Equal(same);    // arşivde de görünür
        BarcodesOf(await BodyAsync(shop.Owner.PostAsync($"/api/panel/products/{id}/unarchive", null))).Should().Equal(same);
        BarcodesOf(await BodyAsync(PutAxesAsync(shop.Owner, card, null, null))).Should().Equal(same);
        (await shop.Owner.PutAsJsonAsync($"/api/panel/products/{id}/broadcast-codes", new { sellerAxisValue = (string?)null, code = "NAR" })).EnsureSuccessStatusCode();
        BarcodesOf(await GetAsync(shop.Owner, id)).Should().Equal(same);
        (await NextAsync(shop.LicenseId)).Should().Be(3);
    }

    [Fact]
    public async Task EksenDegisimi_SatirSilinmez_UyurVeAyniNumaraylaCanlanir()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var id = Id(await CreateAsync(shop.Owner, "Örnek Elbise", "Beden", 2));                 // '' 1
        async Task<JsonElement> AxisAsync(string axis, int role)
        {
            var put = await PutAxesAsync(shop.Owner, await GetAsync(shop.Owner, id), axis, role);
            put.StatusCode.Should().Be(HttpStatusCode.OK);
            return await put.Content.ReadFromJsonAsync<JsonElement>();
        }
        async Task RedAsync((string?, string) expected)
        {
            var red = Id(await (await AddAsync(shop.Owner, id, "Kırmızı")).Content.ReadFromJsonAsync<JsonElement>());
            BarcodesOf(await GetAsync(shop.Owner, id)).Should().Equal(expected);
            (await shop.Owner.DeleteAsync($"/api/panel/products/{id}/variants/{red}")).EnsureSuccessStatusCode();
        }
        BarcodesOf(await AxisAsync("Renk", 1)).Should().BeEmpty();                                // '' uyur
        await RedAsync(("Kırmızı", BarcodeAllocator.Format(3)));                                // beden 2, Renk/Kırmızı 3
        await AxisAsync("Model", 1);
        await RedAsync(("Kırmızı", BarcodeAllocator.Format(5)));                                // aynı değer yeni ad altında yeni numara
        await AxisAsync("Renk", 1);
        await RedAsync(("Kırmızı", BarcodeAllocator.Format(3)));                                // aynı ad geri geldi: canlandı
        BarcodesOf(await AxisAsync("Beden", 2)).Should().Equal(((string?)null, BarcodeAllocator.Format(1)));
        (await RowsAsync(id)).Should().HaveCount(3);
        (await NextAsync(shop.LicenseId)).Should().Be(7);
    }

    [Fact]
    public async Task StokGorunumu_BayrakAcikkenDe_UrunBarkoduTasimaz()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var card = await CreateAsync(shop.Owner, "Örnek Şal");
        using var resp = await shop.Owner.GetAsync($"/api/panel/products/{Id(card)}?view=stock");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        JsonSerializer.Deserialize<JsonElement>(raw).EnumerateObject().Select(p => p.Name)
            .Should().Equal("id", "code", "name", "isArchived", "axis1Name", "axis1Role", "axis2Name", "axis2Role", "variants");
        raw.Should().NotContain("productBarcodes").And.NotContain("\"barcode\"");
    }

    // ---- dosyaya özel yardımcılar (HTTP olanlar sahip istemcisiyle; beden ekleme isActive = true) ----

    /// <summary>Yanıt gövdesinin <c>id</c> alanı (kart ya da beden).</summary>
    private static Guid Id(JsonElement body) => body.GetProperty("id").GetGuid();

    /// <summary>Kart gövdesinin <c>productBarcodes</c> dizisi, teldeki sırayla: (satıcı ekseni değeri, numara).</summary>
    private static (string? Value, string Barcode)[] BarcodesOf(JsonElement card) =>
        card.GetProperty("productBarcodes").EnumerateArray()
            .Select(b => (b.GetProperty("sellerAxisValue").GetString(), b.GetProperty("barcode").GetString()!))
            .ToArray();

    /// <summary>Kart açar ve 201 bekler; gövdeyi döner. Rol sayıyla: 1 satıcı, 2 izleyici.</summary>
    private static async Task<JsonElement> CreateAsync(
        HttpClient owner, string name, string? axis1 = null, int? role1 = null, string? axis2 = null, int? role2 = null)
    {
        using var resp = await owner.PostAsJsonAsync(Products, new
        {
            name, categoryId = (Guid?)null, defaultPrice = 100m,
            axis1Name = axis1, axis1Role = role1, axis2Name = axis2, axis2Role = role2,
        });
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw);
    }

    /// <summary>Tekli beden ekleme; barkod boşsa sunucu verir.</summary>
    private static Task<HttpResponseMessage> AddAsync(
        HttpClient owner, Guid productId, string axis1, string? axis2 = null, string? barcode = null) =>
        owner.PostAsJsonAsync($"{Products}/{productId}/variants",
            new { axis1Value = axis1, axis2Value = axis2, isActive = true, barcode });

    /// <summary>Toplu beden ekleme, satırlar verilen sırayla.</summary>
    private static Task<HttpResponseMessage> BulkAsync(
        HttpClient owner, Guid productId, params (string Axis1, string? Axis2, string? Barcode)[] items) =>
        owner.PostAsJsonAsync($"{Products}/{productId}/variants/bulk", new
        {
            items = items.Select(i => new { axis1Value = i.Axis1, axis2Value = i.Axis2, isActive = true, barcode = i.Barcode }).ToArray(),
        });

    /// <summary>Beden güncelleme; gövde bütün alanları taşır.</summary>
    private static Task<HttpResponseMessage> PutVariantAsync(
        HttpClient owner, Guid productId, Guid variantId, string? axis1, string? axis2, bool isActive, string? barcode) =>
        owner.PutAsJsonAsync($"{Products}/{productId}/variants/{variantId}",
            new { axis1Value = axis1, axis2Value = axis2, isActive, barcode });

    /// <summary>Kart güncelleme: ad, kategori ve fiyat karttan, eksenler verilenle.</summary>
    private static Task<HttpResponseMessage> PutAxesAsync(
        HttpClient owner, JsonElement card, string? axis1, int? role1, string? axis2 = null, int? role2 = null) =>
        owner.PutAsJsonAsync($"{Products}/{Id(card)}", new
        {
            name = card.GetProperty("name").GetString(),
            categoryId = card.GetProperty("categoryId").Deserialize<Guid?>(),
            defaultPrice = card.GetProperty("defaultPrice").GetDecimal(),
            axis1Name = axis1, axis1Role = role1, axis2Name = axis2, axis2Role = role2,
        });

    /// <summary>Kartın katalog görünümü; 200 bekler.</summary>
    private static async Task<JsonElement> GetAsync(HttpClient owner, Guid productId)
    {
        using var resp = await owner.GetAsync($"{Products}/{productId}");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw);
    }

    /// <summary>Durum, <c>title</c> ve <c>detail</c> birebir.</summary>
    private static async Task ExpectAsync(HttpResponseMessage resp, int status, string title, string detail)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var value) ? value.GetString() : null;
            ((int)resp.StatusCode, Text("title"), Text("detail")).Should().Be((status, title, detail), raw);
        }
    }

    /// <summary>Ürünün hedef satırları veritabanından, numaraya göre: (eksen adı, ham değer, numara).</summary>
    private async Task<(string Name, string? Value, string Barcode)[]> RowsAsync(Guid productId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var rows = await db.ProductTargetBarcodes.AsNoTracking()
            .Where(t => t.ProductId == productId)
            .Select(t => new { t.SellerAxisName, t.SellerAxisValue, t.Barcode })
            .ToListAsync();
        return rows
            .OrderBy(r => r.Barcode, StringComparer.Ordinal)
            .Select(r => (r.SellerAxisName, r.SellerAxisValue, r.Barcode))
            .ToArray();
    }

    /// <summary>Lisans sayacının sıradaki numarası; sayaç satırı yoksa <c>null</c>.</summary>
    private async Task<long?> NextAsync(Guid licenseId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.BarcodeCounters.AsNoTracking()
            .Where(c => c.LicenseId == licenseId)
            .Select(c => (long?)c.Next)
            .SingleOrDefaultAsync();
    }

    /// <summary>
    /// Veritabanına doğrudan, varyantsız ve hedef satırsız kart: özellikten önce açılmış kart gibi. Kod rakamsız
    /// verilir (ör. "ESKI-SAL"), aramaya karışmasın.
    /// </summary>
    private async Task<Guid> SeedProductAsync(
        Guid licenseId, string code, string name, string? axis1 = null, AxisRole? role1 = null, bool archived = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = code, Name = name, DefaultPrice = 100m,
            Axis1Name = axis1, Axis1Role = role1,
            IsArchived = archived, ArchivedAt = archived ? now : null, CreatedAt = now, UpdatedAt = now,
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product.Id;
    }

    /// <summary>Hedef satırları doğrudan: verilen eksen adı ve ham değerle, numara <see cref="BarcodeAllocator.Format"/>(N).</summary>
    private async Task SeedRowsAsync(Guid licenseId, Guid productId, params (string Name, string? Value, int N)[] rows)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.ProductTargetBarcodes.AddRange(rows.Select(r => new ProductTargetBarcode
        {
            LicenseId = licenseId, ProductId = productId, SellerAxisName = r.Name, SellerAxisValue = r.Value,
            Barcode = BarcodeAllocator.Format(r.N), CreatedAt = now,
        }));
        await db.SaveChangesAsync();
    }

    /// <summary>Kayıt kancalı fabrika: <see cref="RaceSaveHook.Once(Func{DbContext, Task})"/> kaydedilmekte olan
    /// bağlamın sayaç satırını görür (dokunuş var mı, yok mu).</summary>
    private sealed class CounterWatchFactory : ApiFactory
    {
        public RaceSaveHook Hook { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }
}
