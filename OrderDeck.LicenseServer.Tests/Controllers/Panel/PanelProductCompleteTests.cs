using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Tek ekrandan ürün girişinin iki ucu (tasarım §6.1): <c>POST /api/panel/products/complete</c> ve kart doğmadan
/// fotoğraf yükleme adresi <c>POST /api/panel/products/complete/photo-upload-url</c>. InMemory HTTP testleri; yarış,
/// kilit ve işlem iddiaları <c>PanelProductCompleteRelationalTests</c>'tedir. Ortak yardımcılar (dükkân açma, ret
/// beklentisi, doğrudan kart) burada durur, ilişkisel testler de kullanır.
/// </summary>
public sealed class PanelProductCompleteTests(OperatorPanelApiFactory factory) : IClassFixture<OperatorPanelApiFactory>
{
    internal const string Complete = "/api/panel/products/complete";
    internal const string UploadUrl = Complete + "/photo-upload-url";

    internal static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Etkin lisanslı sahip: istemcisi, müşteri kimliği ve lisansı.</summary>
    internal sealed record Shop(HttpClient Owner, Guid CustomerId, Guid LicenseId);

    /// <summary>Beklenen ProblemDetails: durum, <c>title</c>, uzantı <c>field</c> (null: alan yok) ve <c>detail</c>.</summary>
    internal sealed record Expected(HttpStatusCode Status, string Title, string? Field, string Detail);

    /// <summary>Stok alanı (adet ya da yayın kodu) Stok'suz elemandan geldi (Görev 6 metni).</summary>
    internal static readonly Expected Stok =
        new(HttpStatusCode.Forbidden, "stock-forbidden", null, "Adet ve yayın kodunu yalnız Stok yetkisi olan girebilir.");

    /// <summary>Maliyet alanı Raporlar'sız elemandan geldi (bugünkü metin).</summary>
    internal static readonly Expected Maliyet =
        new(HttpStatusCode.Forbidden, "cost-forbidden", "cost", "Ürün maliyetini yalnız Raporlar yetkisi olan görebilir ve değiştirebilir.");

    [Fact]
    public async Task FotografAdresi_KartDogmadanBuLisansinOnekindeYazmadan()
    {
        var shop = await OpenShopAsync(factory);
        var productId = Guid.NewGuid();
        var resp = await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId, contentType = "image/jpeg", sizeBytes = 1024 });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>(Web);
        var key = body.GetProperty("objectKey").GetString()!;
        key.Should().StartWith(BroadcastMediaKeys.ProductPhotoPrefix(shop.LicenseId, productId)).And.EndWith(".img");
        body.GetProperty("uploadUrl").GetString().Should().NotBeNullOrEmpty();
        factory.BroadcastMedia.UploadCalls.Should().Contain(new FakeBroadcastMediaStorage.UploadCall(key, "image/jpeg", 1024));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.Products.AnyAsync(p => p.Id == productId), await db.SalesCommandLogs.AnyAsync(c => c.CommandId == productId),
            await db.ProductPhotos.AnyAsync(p => p.ProductId == productId)).Should().Be((false, false, false));
    }

    [Fact]
    public async Task FotografAdresi_BuLisanstaKartVarsa409_BaskaLisansaBakilmaz()
    {
        var shop = await OpenShopAsync(factory);
        var other = await OpenShopAsync(factory);
        var mine = await SeedProductAsync(factory, shop.LicenseId, "Örnek Elbise");
        var theirs = await SeedProductAsync(factory, other.LicenseId, "Örnek Şal");
        var exists = new Expected(HttpStatusCode.Conflict, "product-exists", null, "Bu ürün zaten kaydedilmiş. Fotoğrafı ürün sayfasından ekle.");
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = mine, contentType = "image/jpeg", sizeBytes = 1024 }), exists);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = mine, contentType = "image/gif", sizeBytes = 1024 }), exists);   // kart türden önce
        var foreign = await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = theirs, contentType = "image/png", sizeBytes = 1024 });
        foreign.StatusCode.Should().Be(HttpStatusCode.OK);
        (await foreign.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("objectKey").GetString()
            .Should().StartWith(BroadcastMediaKeys.ProductPhotoPrefix(shop.LicenseId, theirs));
    }

    [Fact]
    public async Task FotografAdresi_KimlikLisansTurVeBoyutRetleri()
    {
        var shop = await OpenShopAsync(factory);
        var kimlik = new Expected(HttpStatusCode.BadRequest, "invalid-product-id", "productId", "Kayıt kimliği eksik; ürün kaydedilmedi. Sayfayı yenileyip yeniden dene.");
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { contentType = "image/jpeg", sizeBytes = 1024 }), kimlik);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = Guid.Empty, contentType = "image/jpeg", sizeBytes = 1024 }), kimlik);
        var tur = new Expected(HttpStatusCode.BadRequest, "unsupported-media-type", null, "Yalnız JPEG, PNG ve WebP kabul ediliyor.");
        var boyut = new Expected(HttpStatusCode.BadRequest, "file-too-large", null, "Fotoğraf en çok 5 MB olabilir.");
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = Guid.NewGuid(), contentType = "image/gif", sizeBytes = 1024 }), tur);
        foreach (var size in new[] { 0L, ProductPhotoRules.MaxSizeBytes + 1 })
            await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = Guid.NewGuid(), contentType = "image/webp", sizeBytes = size }), boyut);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = Guid.NewGuid(), sizeBytes = 1024 }), tur);   // tür yok
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = Guid.NewGuid(), contentType = "image/jpeg" }), boyut);   // boyut yok
        var (unlicensed, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var lisans = new Expected(HttpStatusCode.BadRequest, "no-active-license", null, "Etkin lisans bulunamadı; ürün kaydedilmedi.");
        await ExpectAsync(await unlicensed.PostAsJsonAsync(UploadUrl, new { productId = Guid.NewGuid(), contentType = "image/jpeg", sizeBytes = 1024 }), lisans);
        await ExpectAsync(await unlicensed.PostAsJsonAsync(UploadUrl, new { productId = Guid.Empty, contentType = "image/jpeg", sizeBytes = 1024 }), lisans);   // lisans kimlikten önce
    }

    [Fact]
    public async Task FotografAdresi_YalnizKatalogIster()
    {
        var shop = await OpenShopAsync(factory);
        var stock = await PanelMediaAccessTests.InviteAsync(factory, shop.Owner, PanelSection.Stock);
        var catalog = await PanelMediaAccessTests.InviteAsync(factory, shop.Owner, PanelSection.Catalog);
        var body = new { productId = Guid.NewGuid(), contentType = "image/jpeg", sizeBytes = 1024 };
        await ExpectAsync(await stock.Client.PostAsJsonAsync(UploadUrl, body),
            new(HttpStatusCode.Forbidden, "section-forbidden", null, "Bu bölüme erişim yetkin yok."));
        (await catalog.Client.PostAsJsonAsync(UploadUrl, body)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Kayit_BedenliKart_TekIslemdeYazilir()
    {
        var shop = await OpenShopAsync(factory);
        var productId = Guid.NewGuid();
        var body = Bedenli(productId, ("XL", 2), ("S", 3), ("M", 0), ("L", null));
        var categoryId = await CreateCategoryAsync(shop.Owner, "Örnek Kategori");
        body["cost"] = 120m; body["categoryId"] = categoryId;
        body["shelfLocation"] = " A-3 "; body["broadcastCode"] = "NAR";

        var resp = await shop.Owner.PostAsJsonAsync(Complete, body);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        resp.Headers.Location!.ToString().Should().Be($"/api/panel/products/{productId}");
        var card = await resp.Content.ReadFromJsonAsync<JsonElement>(Web);
        (card.GetProperty("id").GetGuid(), card.GetProperty("name").GetString(), card.GetProperty("code").GetString())
            .Should().Be((productId, "Örnek Elbise Zümrüt", "SK00001"));
        (card.GetProperty("defaultPrice").GetDecimal(), card.GetProperty("cost").GetDecimal(), card.GetProperty("shelfLocation").GetString())
            .Should().Be((450.5m, 120m, "A-3"));
        card.GetProperty("categoryId").GetGuid().Should().Be(categoryId);
        (card.GetProperty("axis1Name").GetString(), card.GetProperty("axis1Role").GetInt32()).Should().Be(("Beden", (int)AxisRole.Viewer));
        card.GetProperty("axis2Name").ValueKind.Should().Be(JsonValueKind.Null);
        var variants = card.GetProperty("variants").EnumerateArray().ToList();
        variants.Select(v => v.GetProperty("axis1Value").GetString()).Should().Equal("S", "M", "L", "XL");
        variants.Select(v => v.GetProperty("barcode").GetString()).Should().Equal(
            BarcodeAllocator.Format(2), BarcodeAllocator.Format(3), BarcodeAllocator.Format(4), BarcodeAllocator.Format(1));
        variants.Should().OnlyContain(v => v.GetProperty("isActive").GetBoolean());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var product = await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        (product.LicenseId, product.UpdatedAt).Should().Be((shop.LicenseId, product.CreatedAt));
        product.CategoryId.Should().Be(categoryId);
        (await db.ProductVariants.AsNoTracking().Where(v => v.ProductId == productId).ToListAsync())   // LicenseId'nin yabancı anahtarı yok
            .Should().OnlyContain(v => v.LicenseId == shop.LicenseId && v.CreatedAt == product.CreatedAt && v.UpdatedAt == product.CreatedAt);
        var ids = variants.ToDictionary(v => v.GetProperty("axis1Value").GetString()!, v => v.GetProperty("id").GetGuid());
        var moves = await db.StockMovements.AsNoTracking().Where(m => m.ProductId == productId).ToListAsync();
        moves.Select(m => (m.ProductVariantId, m.Quantity)).Should().BeEquivalentTo(new[] { ((Guid?)ids["XL"], 2), ((Guid?)ids["S"], 3) });
        moves.Should().OnlyContain(m => m.Reason == StockMovementReason.Entry && m.Note == null && m.RequestId == null
            && m.CreatedByOperatorId == null && m.OccurredAt == product.CreatedAt && m.CreatedAt == product.CreatedAt);
        var code = await db.ProductBroadcastCodes.AsNoTracking().SingleAsync(c => c.ProductId == productId);
        (code.SellerAxisValue, code.Code, code.CodeNormalized, code.LicenseId, code.CreatedAt)
            .Should().Be(((string?)null, "NAR", "NAR", shop.LicenseId, product.CreatedAt));
        var log = await db.SalesCommandLogs.AsNoTracking().SingleAsync(c => c.CommandId == productId);
        (log.LicenseId, log.ReplicaId, log.Kind, log.Status, log.CreatedAt)
            .Should().Be((shop.LicenseId, Guid.Empty, "product-create", "applied", product.CreatedAt));
        log.ResultJson.Should().Be($"{{\"productId\":\"{productId}\"}}");
        log.RequestHash.Should().Equal(ProductEntryRules.Digest(JsonSerializer.Deserialize<CompleteProductRequest>(body.ToJsonString(), Web)!));
        (await db.BarcodeCounters.AsNoTracking().SingleAsync(c => c.LicenseId == shop.LicenseId)).Next.Should().Be(6);
        (await db.ProductTargetBarcodes.AsNoTracking().SingleAsync(t => t.ProductId == productId)).Should().BeEquivalentTo(new
            { LicenseId = shop.LicenseId, SellerAxisName = "", SellerAxisValue = (string?)null, SellerAxisValueNorm = "", Barcode = BarcodeAllocator.Format(5), product.CreatedAt });
    }

    [Fact]
    public async Task Kayit_BedensizKart_OtomatikSatirVeUrunGeneliGiris()
    {
        var shop = await OpenShopAsync(factory);
        var (sayili, sifir) = (Guid.NewGuid(), Guid.NewGuid());
        (await shop.Owner.PostAsJsonAsync(Complete, With(Bedensiz(sayili, 6), "broadcastCode", "GECE"))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await shop.Owner.PostAsJsonAsync(Complete, Bedensiz(sifir, 0))).StatusCode.Should().Be(HttpStatusCode.Created);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.Products.AsNoTracking().SingleAsync(p => p.Id == sayili)).Axis1Name.Should().BeNull();
        (await db.ProductVariants.AsNoTracking().Where(v => v.ProductId == sayili || v.ProductId == sifir).OrderBy(v => v.Barcode)
            .Select(v => new { v.ProductId, v.Axis1Value, v.Barcode, v.IsActive }).ToListAsync()).Should().Equal(
            new { ProductId = sayili, Axis1Value = (string?)null, Barcode = BarcodeAllocator.Format(1), IsActive = true },
            new { ProductId = sifir, Axis1Value = (string?)null, Barcode = BarcodeAllocator.Format(3), IsActive = true });
        (await db.ProductTargetBarcodes.AsNoTracking().Where(t => t.ProductId == sayili || t.ProductId == sifir).OrderBy(t => t.Barcode)
            .Select(t => new { t.ProductId, t.Barcode }).ToListAsync())
            .Should().Equal(new { ProductId = sayili, Barcode = BarcodeAllocator.Format(2) }, new { ProductId = sifir, Barcode = BarcodeAllocator.Format(4) });
        (await db.StockMovements.AsNoTracking().Where(m => m.ProductId == sayili || m.ProductId == sifir).ToListAsync())
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new { ProductId = sayili, ProductVariantId = (Guid?)null, Quantity = 6, Reason = StockMovementReason.Entry });
    }

    [Fact]
    public async Task Kayit_EksenAlanlariYokSayilir()
    {
        var shop = await OpenShopAsync(factory);
        var (sized, plain) = (Guid.NewGuid(), Guid.NewGuid());
        var body = Bedenli(sized, ("S", null));                                             // satıcı ekseni ve ikinci bölüm denemesi
        body["axis1Name"] = "Renk"; body["axis1Role"] = 1; body["axis2Name"] = "Beden"; body["axis2Role"] = 2;
        var resp = await shop.Owner.PostAsJsonAsync(Complete, body);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var card = await resp.Content.ReadFromJsonAsync<JsonElement>(Web);
        (card.GetProperty("axis1Name").GetString(), card.GetProperty("axis1Role").GetInt32()).Should().Be(("Beden", (int)AxisRole.Viewer));
        (card.GetProperty("axis2Name").ValueKind, card.GetProperty("axis2Role").ValueKind).Should().Be((JsonValueKind.Null, JsonValueKind.Null));
        (await shop.Owner.PostAsJsonAsync(Complete, With(Bedensiz(plain, null), "axis1Name", "Renk"))).StatusCode.Should().Be(HttpStatusCode.Created);
        using var scope = factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Products.AsNoTracking()
            .Where(p => p.Id == sized || p.Id == plain).ToDictionaryAsync(p => p.Id);
        (rows[sized].Axis1Name, rows[sized].Axis1Role, rows[sized].Axis2Name, rows[sized].Axis2Role)
            .Should().Be(("Beden", (AxisRole?)AxisRole.Viewer, (string?)null, (AxisRole?)null));
        (rows[plain].Axis1Name, rows[plain].Axis1Role).Should().Be(((string?)null, (AxisRole?)null));
    }

    [Fact]
    public async Task Kayit_IzinlereGore()
    {
        var shop = await OpenShopAsync(factory);
        var catalog = await PanelMediaAccessTests.InviteAsync(factory, shop.Owner, PanelSection.Catalog);
        var both = await PanelMediaAccessTests.InviteAsync(factory, shop.Owner, PanelSection.Catalog | PanelSection.Stock);
        var stockOnly = await PanelMediaAccessTests.InviteAsync(factory, shop.Owner, PanelSection.Stock);
        var plain = Guid.NewGuid();
        (await catalog.Client.PostAsJsonAsync(Complete, Bedenli(plain, ("S", null), ("M", null)))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await CountsAsync(factory, plain)).Should().Be((1, 2, 0, 0, 0, 1));
        var (sifirAdet, bosKod, bosAdet, maliyetli) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExpectAsync(await catalog.Client.PostAsJsonAsync(Complete, Bedenli(sifirAdet, ("S", 0))), Stok);
        await ExpectAsync(await catalog.Client.PostAsJsonAsync(Complete, With(Bedenli(bosKod, ("S", null)), "broadcastCode", null)), Stok);
        await ExpectAsync(await catalog.Client.PostAsJsonAsync(Complete, With(Bedensiz(bosAdet, null), "quantity", null)), Stok);
        await ExpectAsync(await catalog.Client.PostAsJsonAsync(Complete, With(Bedenli(maliyetli, ("S", null)), "cost", null)), Maliyet);
        foreach (var id in new[] { sifirAdet, bosKod, bosAdet, maliyetli }) await NothingWrittenAsync(factory, id);
        var stocked = Guid.NewGuid();
        var resp = await both.Client.PostAsJsonAsync(Complete, Bedenli(stocked, ("S", 2)));
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        (await resp.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("cost").ValueKind.Should().Be(JsonValueKind.Null);
        using (var scope = factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().StockMovements.SingleAsync(m => m.ProductId == stocked))
                .CreatedByOperatorId.Should().Be(both.Id);
        await ExpectAsync(await stockOnly.Client.PostAsJsonAsync(Complete, Bedenli(Guid.NewGuid(), ("S", null))),
            new(HttpStatusCode.Forbidden, "section-forbidden", null, "Bu bölüme erişim yetkin yok."));
    }

    [Fact]
    public async Task Kayit_DenetimSirasi_YetkiAlandanOnce()
    {
        var shop = await OpenShopAsync(factory);
        var catalog = await PanelMediaAccessTests.InviteAsync(factory, shop.Owner, PanelSection.Catalog);
        var uzunAd = new string('Ö', 201);
        await ExpectAsync(await catalog.Client.PostAsJsonAsync(Complete, With(With(Bedenli(Guid.NewGuid(), ("S", 1)), "cost", 5m), "name", uzunAd)), Maliyet);
        await ExpectAsync(await catalog.Client.PostAsJsonAsync(Complete, With(Bedenli(Guid.NewGuid(), ("S", 1)), "name", uzunAd)), Stok);
        await ExpectAsync(await catalog.Client.PostAsJsonAsync(Complete, With(Bedenli(Guid.NewGuid(), ("S", null)), "name", uzunAd)),
            new(HttpStatusCode.BadRequest, "name-too-long", "name", "Ürün adı en fazla 200 harf olabilir."));
        await ExpectAsync(await catalog.Client.PostAsJsonAsync(Complete, With(Bedenli(Guid.Empty, ("S", 1)), "cost", 5m)),
            new(HttpStatusCode.BadRequest, "invalid-product-id", "productId", "Kayıt kimliği eksik; ürün kaydedilmedi. Sayfayı yenileyip yeniden dene."));
        var (unlicensed, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        await ExpectAsync(await unlicensed.PostAsJsonAsync(Complete, Bedenli(Guid.Empty, ("S", null))),
            new(HttpStatusCode.BadRequest, "no-active-license", null, "Etkin lisans bulunamadı; ürün kaydedilmedi."));
    }

    [Fact]
    public async Task Kayit_VeritabaniOnDenetimleri_HicbirSeyYazmaz()
    {
        var shop = await OpenShopAsync(factory);
        var old = await OldSellerCardAsync(shop.Owner, "Örnek Şal", "Siyah");
        var manual = $"KOD-{Guid.NewGuid():N}"[..12];                                   // eski kartın bedenine elle barkod
        var variantId = (await shop.Owner.GetFromJsonAsync<JsonElement>($"/api/panel/products/{old.Id}")).GetProperty("variants")[0].GetProperty("id").GetGuid();
        (await shop.Owner.PutAsJsonAsync($"/api/panel/products/{old.Id}/variants/{variantId}", new { axis1Value = "Siyah", isActive = true, barcode = manual }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var lila = await shop.Owner.PostAsJsonAsync(Complete, With(With(Bedenli(Guid.NewGuid(), ("S", null)), "name", "Örnek Elbise Lila"), "broadcastCode", "NAR"));
        var lilaCode = (await lila.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("code").GetString();
        var (kategori, golge, alinmis) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(kategori, ("S", null)), "categoryId", Guid.NewGuid())),
            new(HttpStatusCode.BadRequest, "category-not-found", "categoryId", "Seçtiğin kategori silinmiş. Başka bir kategori seç."));
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(golge, ("S", null)), "broadcastCode", manual.ToLowerInvariant())),
            new(HttpStatusCode.Conflict, "code-shadows-barcode", "broadcastCode", "Bu kod bir ürünün barkod numarasıyla aynı. Başka bir kod yaz."));
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(alinmis, ("S", null)), "broadcastCode", "NAR")),
            new(HttpStatusCode.Conflict, "broadcast-code-taken", "broadcastCode", $"“NAR” kodu daha önce “{lilaCode} Örnek Elbise Lila” ürününe verilmiş. Başka bir kod yaz."));
        foreach (var id in new[] { kategori, golge, alinmis }) await NothingWrittenAsync(factory, id);

        // Kategorinin tek kiracı bekçisi lisans süzgeci (Product.CategoryId'nin yabancı anahtarında lisans yok): başka
        // dükkânın var olan kategorisi bu lisansta yok sayılır. Süzgeç eski kayıt ucuyla ortak.
        var other = await OpenShopAsync(factory);
        var foreignCategory = await CreateCategoryAsync(other.Owner, "Örnek Kategori");
        var yabanci = Guid.NewGuid();
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(yabanci, ("S", null)), "categoryId", foreignCategory)),
            new(HttpStatusCode.BadRequest, "category-not-found", "categoryId", "Seçtiğin kategori silinmiş. Başka bir kategori seç."));
        await NothingWrittenAsync(factory, yabanci);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync("/api/panel/products", new { name = "Örnek Etek Yabancı", defaultPrice = 100m, categoryId = foreignCategory }),
            new(HttpStatusCode.BadRequest, "category-not-found", null, "Kategori bulunamadı."));
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Products.AsNoTracking()
            .CountAsync(p => p.CategoryId == foreignCategory)).Should().Be(0);
    }

    [Fact]
    public async Task Kayit_DenetimSirasi_DogrulamaSonraKategoriSonraKodSonraFotograf()
    {
        var shop = await OpenShopAsync(factory);
        var lila = await shop.Owner.PostAsJsonAsync(Complete, With(With(Bedenli(Guid.NewGuid(), ("S", null)), "name", "Örnek Elbise Lila"), "broadcastCode", "NAR"));
        lila.StatusCode.Should().Be(HttpStatusCode.Created);
        var lilaCode = (await lila.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("code").GetString();
        var kategori = new Expected(HttpStatusCode.BadRequest, "category-not-found", "categoryId", "Seçtiğin kategori silinmiş. Başka bir kategori seç.");
        var (adsiz, kategorisiz, fotografli) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // Saf denetim veritabanı ön denetiminden önce: ad boş ve kategori yok → ad.
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(With(Bedenli(adsiz, ("S", null)), "name", " "), "categoryId", Guid.NewGuid())),
            new(HttpStatusCode.BadRequest, "missing-name", "name", "Ürün adını yaz."));
        // Kategori koddan önce: kategori yok ve kod verilmiş → kategori.
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(With(Bedenli(kategorisiz, ("S", null)), "categoryId", Guid.NewGuid()), "broadcastCode", "NAR")), kategori);
        // Fotoğraf yoklaması ön denetimlerden sonra: kod verilmiş ve fotoğraf depoda yok → kod (yoklama yapılsaydı photo-missing).
        var key = $"{BroadcastMediaKeys.ProductPhotoPrefix(shop.LicenseId, fotografli)}{Guid.NewGuid():N}.img";
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(With(Bedenli(fotografli, ("S", null)), "broadcastCode", "NAR"), "photos", new JsonArray(Foto(key, null, null)))),
            new(HttpStatusCode.Conflict, "broadcast-code-taken", "broadcastCode", $"“NAR” kodu daha önce “{lilaCode} Örnek Elbise Lila” ürününe verilmiş. Başka bir kod yaz."));
        foreach (var id in new[] { adsiz, kategorisiz, fotografli }) await NothingWrittenAsync(factory, id);
    }

    [Fact]
    public async Task Kod_FarkliYazimVeRenk_SahibiniSoyler()
    {
        var shop = await OpenShopAsync(factory);
        var old = await OldSellerCardAsync(shop.Owner, "Örnek Elbise Lila", "Kırmızı");
        (await shop.Owner.PutAsJsonAsync($"/api/panel/products/{old.Id}/broadcast-codes", new { sellerAxisValue = "Kırmızı", code = "ATEŞ" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var productId = Guid.NewGuid();
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(productId, ("S", null)), "broadcastCode", "ATES")),
            new(HttpStatusCode.Conflict, "broadcast-code-taken", "broadcastCode",
                $"Yazdığın “ATES”, “ATEŞ” ile aynı sayılıyor; bu kod daha önce “{old.Code} Örnek Elbise Lila” (Kırmızı için) ürününe verilmiş. Başka bir kod yaz."));
        await NothingWrittenAsync(factory, productId);
    }

    [Fact]
    public async Task Kayit_Fotograflar_SiraylaYoklamadan_RetHicbirSeyYazmaz()
    {
        var shop = await OpenShopAsync(factory);
        string Anahtar(Guid id) => $"{BroadcastMediaKeys.ProductPhotoPrefix(shop.LicenseId, id)}{Guid.NewGuid():N}.img";
        var productId = Guid.NewGuid();
        var (k1, k2) = (Anahtar(productId), Anahtar(productId));
        factory.BroadcastMedia.Seed(k1, 2048, "image/webp");
        factory.BroadcastMedia.Seed(k2, 1024, "image/jpeg");
        var resp = await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(productId, ("S", null)), "photos", new JsonArray(Foto(k1, 800, 600), Foto(k2, null, null))));
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        (await resp.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("photos").EnumerateArray()
            .Select(p => p.GetProperty("objectKey").GetString()).Should().Equal(k1, k2);
        using (var scope = factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().ProductPhotos.AsNoTracking()
                .Where(p => p.ProductId == productId).OrderBy(p => p.SortOrder).ToListAsync())
                .Select(p => (p.ObjectKey, p.ContentType, p.SizeBytes, p.Width, p.Height, p.SortOrder, p.LicenseId))
                .Should().Equal((k1, "image/webp", 2048L, (int?)800, (int?)600, 0, shop.LicenseId), (k2, "image/jpeg", 1024L, (int?)null, (int?)null, 1, shop.LicenseId));
        async Task RetAsync(Guid id, JsonArray photos, Expected e)                         // her ret: durum, metin ve hiçbir satır yok
        {
            await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(id, ("S", null)), "photos", photos)), e);
            await NothingWrittenAsync(factory, id);
        }
        var (missing, foreign, five, stale, down) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await RetAsync(missing, new JsonArray(Foto(Anahtar(missing), null, null)),
            new(HttpStatusCode.BadRequest, "photo-missing", "photos[0]", "1. fotoğraf bulunamadı. Çıkarıp yeniden ekle."));
        await RetAsync(foreign, new JsonArray(Foto(Anahtar(Guid.NewGuid()), null, null)),
            new(HttpStatusCode.BadRequest, "invalid-photo-key", "photos[0]", "1. fotoğraf bu ürüne ait değil. Çıkarıp yeniden ekle."));
        await RetAsync(five, new JsonArray(Enumerable.Range(0, 5).Select(_ => (JsonNode?)Foto(Anahtar(five), null, null)).ToArray()),
            new(HttpStatusCode.BadRequest, "too-many-photos", "photos", "En fazla 4 fotoğraf eklenebilir."));
        var old = Anahtar(stale);
        factory.BroadcastMedia.Seed(old, 1024, "image/jpeg", DateTimeOffset.UtcNow.AddHours(-21));
        await RetAsync(stale, new JsonArray(Foto(old, null, null)),
            new(HttpStatusCode.BadRequest, "photo-expired", "photos[0]", "1. fotoğrafın yüklemesi eskidi. Çıkarıp yeniden ekle."));
        var unreachable = Anahtar(down);
        factory.BroadcastMedia.UnreachableKeys[unreachable] = 0;
        try
        {
            await RetAsync(down, new JsonArray(Foto(unreachable, null, null)), new(HttpStatusCode.ServiceUnavailable, "photo-storage-unavailable", null,
                "Fotoğraf deposuna şu an ulaşılamıyor; ürün kaydedilmedi. Biraz sonra yeniden dene ya da fotoğrafları çıkarıp kaydet."));
        }
        finally { factory.BroadcastMedia.UnreachableKeys.TryRemove(unreachable, out _); }
    }

    [Fact]
    public async Task Kayit_GunlukSatiri_AdVeKodYok()
    {
        await using var logged = new LogApiFactory();
        var shop = await OpenShopAsync(logged);
        var productId = Guid.NewGuid();
        (await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(productId, ("S", 3), ("M", null), ("L", 1), ("XL", 0)), "broadcastCode", "NAR")))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(Guid.NewGuid(), ("S", null)), "name", " "))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var lines = logged.Log.Entries.Where(e => e.Category == typeof(PanelProductsController).FullName && e.Message.StartsWith("products/complete:")).ToList();
        lines.Should().HaveCount(2).And.OnlyContain(e => e.Level == LogLevel.Information);
        lines[0].Message.Should().StartWith("products/complete: 201 (").And.Contain($"license={shop.LicenseId}").And.Contain($"product={productId}")
            .And.Contain("beden=4").And.Contain("hareket=2").And.Contain("kod=var").And.Contain("fotoğraf=0")
            .And.NotContain("Örnek").And.NotContain("NAR");
        lines[1].Message.Should().StartWith("products/complete: missing-name (");
    }

    [Fact]
    public async Task Kayit_BozukSekil_400()
    {
        await using var logged = new LogApiFactory();                                     // özet, alan yetkisi ve günlük satırı bozuk şekilde atmasın
        var shop = await OpenShopAsync(logged);
        var (diziYok, bosBeden, bosFoto) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var sekil = new Expected(HttpStatusCode.BadRequest, "invalid-size-shape", null, "Kayıt isteği eksik; ürün kaydedilmedi. Sayfayı yenileyip yeniden dene.");
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(diziYok), "sizes", null)), sekil);   // hasSizes: true, dizi yok
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(bosBeden), "sizes", new JsonArray((JsonNode?)null))), sekil);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(bosFoto, ("S", null)), "photos", new JsonArray((JsonNode?)null))),
            new(HttpStatusCode.BadRequest, "invalid-photo-key", "photos[0]", "1. fotoğraf bu ürüne ait değil. Çıkarıp yeniden ekle."));
        foreach (var id in new[] { diziYok, bosBeden, bosFoto }) await NothingWrittenAsync(logged, id);
        logged.Log.Entries.Where(e => e.Category == typeof(PanelProductsController).FullName && e.Message.StartsWith("products/complete:"))
            .Select(e => e.Message[..e.Message.IndexOf(" (", StringComparison.Ordinal)]).Should().Equal(
                "products/complete: invalid-size-shape", "products/complete: invalid-size-shape", "products/complete: invalid-photo-key");
    }

    [Fact]
    public async Task Tekrar_AyniGovde200_FarkliGovde409_SilinceGone()
    {
        var shop = await OpenShopAsync(factory);
        var productId = Guid.NewGuid();
        var body = With(Bedenli(productId, ("S", null), ("M", null)), "broadcastCode", "NAR");
        (await shop.Owner.PostAsJsonAsync(Complete, body)).StatusCode.Should().Be(HttpStatusCode.Created);
        var before = await CountsAsync(factory, productId);
        var again = await shop.Owner.PostAsJsonAsync(Complete, body);                  // kod kendisinde: arama doğrulamadan önce
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await again.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("id").GetGuid().Should().Be(productId);
        (await CountsAsync(factory, productId)).Should().Be(before);
        var changed = await shop.Owner.PostAsJsonAsync(Complete, With(body, "defaultPrice", 500m));
        await ExpectAsync(changed, new(HttpStatusCode.Conflict, "product-create-conflict", null,
            "Bu ürün daha önce kaydedilmiş. Son hâlini ürün sayfasında görüyorsun; değiştirmek istediğin bir şey varsa orada düzelt."));
        (await changed.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("productId").GetGuid().Should().Be(productId);
        (await shop.Owner.DeleteAsync($"/api/panel/products/{productId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, body), new(HttpStatusCode.Conflict, "product-create-gone", null,
            "Bu ürün kaydedilmiş, sonra silinmiş. Yeniden girmek istersen “Yeniden gir”e bas."));
    }

    [Fact]
    public async Task Tekrar_KimlikBaskaLisanstaYaDaBaskaTurde_409()
    {
        var shop = await OpenShopAsync(factory);
        var other = await OpenShopAsync(factory);
        var idConflict = new Expected(HttpStatusCode.Conflict, "product-id-conflict", null, "Bu kayıt yapılamadı. Kaydet'e yeniden bas.");
        var theirs = Guid.NewGuid();
        (await other.Owner.PostAsJsonAsync(Complete, With(Bedenli(theirs, ("S", null)), "name", "Örnek Gizli Ürün"))).StatusCode.Should().Be(HttpStatusCode.Created);
        var leak = await shop.Owner.PostAsJsonAsync(Complete, Bedenli(theirs, ("S", null)));
        await ExpectAsync(leak, idConflict);
        (await leak.Content.ReadAsStringAsync()).Should().NotContain("Örnek Gizli Ürün").And.NotContain("\"productId\"").And.NotContain("SK0");
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, Bedenli(await SeedProductAsync(factory, other.LicenseId, "Örnek Şal"), ("S", null))), idConflict);
        var salesId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.SalesCommandLogs.Add(new SalesCommandLog { CommandId = salesId, LicenseId = shop.LicenseId, ReplicaId = Guid.NewGuid(), Kind = "cancel",
                RequestHash = Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray(), Status = SalesCommandLog.StatusApplied,
                ResultJson = "{}", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, Bedenli(salesId, ("S", null))), idConflict);
        var orphan = await SeedProductAsync(factory, shop.LicenseId, "Örnek Etek");      // günlüğü 90 günde silinmiş kart
        var conflict = await shop.Owner.PostAsJsonAsync(Complete, Bedenli(orphan, ("S", null)));
        await ExpectAsync(conflict, new(HttpStatusCode.Conflict, "product-create-conflict", null,
            "Bu ürün daha önce kaydedilmiş. Son hâlini ürün sayfasında görüyorsun; değiştirmek istediğin bir şey varsa orada düzelt."));
        (await conflict.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("productId").GetGuid().Should().Be(orphan);
    }

    [Fact]
    public async Task Ret_HicbirSeyYazmaz_AyniKimlikleDuzeltilen201()
    {
        var shop = await OpenShopAsync(factory);
        var productId = Guid.NewGuid();
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(productId, ("S", null)), "name", " ")),
            new(HttpStatusCode.BadRequest, "missing-name", "name", "Ürün adını yaz."));
        await NothingWrittenAsync(factory, productId);
        (await shop.Owner.PostAsJsonAsync(Complete, Bedenli(productId, ("S", null)))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Tekrar_IzinKapandiktanSonra_200()
    {
        var shop = await OpenShopAsync(factory);
        var all = PanelSection.Catalog | PanelSection.Stock | PanelSection.Reports;
        var member = await PanelMediaAccessTests.InviteAsync(factory, shop.Owner, all);
        var productId = Guid.NewGuid();
        var body = With(With(Bedenli(productId, ("S", 2)), "cost", 120m), "broadcastCode", "NAR");
        (await member.Client.PostAsJsonAsync(Complete, body)).StatusCode.Should().Be(HttpStatusCode.Created);
        var before = await CountsAsync(factory, productId);
        await PanelMediaAccessTests.SetPermissionsAsync(shop.Owner, member.Id, all, PanelSection.Catalog);
        var again = await member.Client.PostAsJsonAsync(Complete, body);
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await again.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("cost").ValueKind.Should().Be(JsonValueKind.Null);
        (await CountsAsync(factory, productId)).Should().Be(before);
        await ExpectAsync(await member.Client.PostAsJsonAsync(Complete, With(body, "productId", Guid.NewGuid())), Maliyet);   // yazılmamış kayıtta izin geçerli
    }

    [Fact]
    public async Task Tekrar_FotografDeposuUlasilamazken_200()
    {
        var shop = await OpenShopAsync(factory);
        var productId = Guid.NewGuid();
        var key = $"{BroadcastMediaKeys.ProductPhotoPrefix(shop.LicenseId, productId)}{Guid.NewGuid():N}.img";
        factory.BroadcastMedia.Seed(key, 2048, "image/jpeg");
        var body = With(Bedenli(productId, ("S", null)), "photos", new JsonArray(Foto(key, 800, 600)));
        (await shop.Owner.PostAsJsonAsync(Complete, body)).StatusCode.Should().Be(HttpStatusCode.Created);
        factory.BroadcastMedia.UnreachableKeys[key] = 0;
        try { (await shop.Owner.PostAsJsonAsync(Complete, body)).StatusCode.Should().Be(HttpStatusCode.OK); }
        finally { factory.BroadcastMedia.UnreachableKeys.TryRemove(key, out _); }
    }

    private static DbUpdateException Ihlal(string index, int number = 2627) =>
        new("kayıt düştü", SqlExceptionFactory.Create(number, $"Cannot insert duplicate key row in object with unique index '{index}'."));
    private static Exception Kilitlenme(string bicim)
    {
        var sql = SqlExceptionFactory.Create(1205, "Transaction was deadlocked and has been chosen as the deadlock victim.");
        return bicim switch
        {
            "ioe-db" => new InvalidOperationException("geçici", new DbUpdateException("kayıt düştü", sql)),
            "db" => new DbUpdateException("kayıt düştü", sql),
            "ioe" => new InvalidOperationException("geçici", sql),
            _ => sql,
        };
    }

    public static TheoryData<string, Func<LicenseDbContext, Exception>, string> Denenenler => new()
    {
        { "sk", _ => Ihlal("IX_Products_LicenseId_Code"), "code-race" },
        { "sayaç pk", _ => Ihlal("PK_BarcodeCounters"), "barcode-counter-busy" },
#pragma warning disable EF1001 // DbUpdateConcurrencyException satırları yalnız IUpdateEntry olarak alır (iç API); yalnız testte
        { "sayaç damgası", db => new DbUpdateConcurrencyException("sayaç", db.ChangeTracker.Entries<BarcodeCounter>().Select(e => (IUpdateEntry)e.GetInfrastructure()).ToList()), "barcode-counter-busy" },
#pragma warning restore EF1001
        { "barkod", _ => Ihlal("IX_ProductVariants_LicenseId_Barcode", 2601), "barcode-counter-busy" },
        { "ürün barkodu", _ => Ihlal(ProductTargetBarcode.BarcodeIndex, 2601), "barcode-counter-busy" },
        { "ürün barkodu hedefi", _ => Ihlal(ProductTargetBarcode.TargetIndex, 2601), "barcode-counter-busy" },
        { "kilitlenme ioe-db", _ => Kilitlenme("ioe-db"), "product-create-busy" },
        { "kilitlenme db", _ => Kilitlenme("db"), "product-create-busy" },
        { "kilitlenme ioe", _ => Kilitlenme("ioe"), "product-create-busy" },
        { "kilitlenme çıplak", _ => Kilitlenme("sql"), "product-create-busy" },
    };

    [Theory, MemberData(nameof(Denenenler))]
    public async Task IcYenidenDeneme_BirKezCakisinca201_UcDenemedeRet(string durum, Func<LicenseDbContext, Exception> hata, string title)
    {
        await using var faulty = new FaultFactory();
        var shop = await OpenShopAsync(faulty);
        var once = Guid.NewGuid();
        faulty.Fault.Arm(hata, times: 1);
        (await shop.Owner.PostAsJsonAsync(Complete, Bedenli(once, ("S", 1), ("M", null)))).StatusCode.Should().Be(HttpStatusCode.Created, durum);
        faulty.Fault.Attempts.Should().Be(2);
        (await CountsAsync(faulty, once)).Should().Be((1, 2, 1, 0, 0, 1));
        var always = Guid.NewGuid();
        faulty.Fault.Arm(hata, times: int.MaxValue);
        var resp = await shop.Owner.PostAsJsonAsync(Complete, Bedenli(always, ("S", null)));
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await resp.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("title").GetString().Should().Be(title);
        faulty.Fault.Attempts.Should().Be(3);
        await NothingWrittenAsync(faulty, always);
    }

    [Fact]
    public async Task Siniflandirma_DenenmeyenIhlallerTekDenemede()
    {
        await using var faulty = new FaultFactory();
        var shop = await OpenShopAsync(faulty);
        var rival = await SeedProductAsync(faulty, shop.LicenseId, "Örnek Elbise Lila");
        var rivalCode = await ReadCodeAsync(faulty, rival);                                  // SeedProductAsync'in verdiği SK
        faulty.Fault.Arm(_ => Ihlal("IX_ProductBroadcastCodes_LicenseId_CodeNormalized", 2601), 1, before: () => SeedCodeAsync(faulty, shop.LicenseId, rival, "NAR"));
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(Guid.NewGuid(), ("S", null)), "broadcastCode", "NAR")),
            new(HttpStatusCode.Conflict, "broadcast-code-taken", "broadcastCode", $"“NAR” kodu daha önce “{rivalCode} Örnek Elbise Lila” ürününe verilmiş. Başka bir kod yaz."));
        faulty.Fault.Attempts.Should().Be(1);
        faulty.Fault.Arm(_ => Ihlal("IX_ProductVariants_ProductId_Axis1ValueNorm_Axis2ValueNorm", 2601), 1);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, Bedenli(Guid.NewGuid(), ("M", null), ("Ｍ", null))),
            new(HttpStatusCode.BadRequest, "duplicate-size", "sizes[1].value", "“M” ile “Ｍ” aynı beden sayılıyor. Birini çıkar."));
        faulty.Fault.Attempts.Should().Be(1);
        var photoProduct = Guid.NewGuid();
        var key = $"{BroadcastMediaKeys.ProductPhotoPrefix(shop.LicenseId, photoProduct)}{Guid.NewGuid():N}.img";
        faulty.BroadcastMedia.Seed(key, 1024, "image/png");
        faulty.Fault.Arm(_ => Ihlal("IX_ProductPhotos_ObjectKey", 2601), 1, before: () => SeedPhotoAsync(faulty, shop.LicenseId, rival, key));
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(photoProduct, ("S", null)), "photos", new JsonArray(Foto(key, null, null)))),
            new(HttpStatusCode.BadRequest, "invalid-photo-key", "photos[0]", "1. fotoğraf bu ürüne ait değil. Çıkarıp yeniden ekle."));
        faulty.Fault.Attempts.Should().Be(1);
        foreach (var anahtar in new[] { "PK_Products", "PK_SalesCommandLogs" })                // günlükte satır yok: kimlik başkasında
        {
            var id = Guid.NewGuid();
            faulty.Fault.Arm(_ => Ihlal(anahtar), 1);
            var resp = await shop.Owner.PostAsJsonAsync(Complete, Bedenli(id, ("S", null)));
            await ExpectAsync(resp, new(HttpStatusCode.Conflict, "product-id-conflict", null, "Bu kayıt yapılamadı. Kaydet'e yeniden bas."));
            (await resp.Content.ReadAsStringAsync()).Should().NotContain("\"productId\"", anahtar);
            faulty.Fault.Attempts.Should().Be(1, anahtar);
            await NothingWrittenAsync(faulty, id);
        }
        faulty.Fault.Arm(_ => new DbUpdateException("kayıt düştü", SqlExceptionFactory.Create(547, "Kayıt hatası")), 1);   // emsal PanelProductsControllerTests.SayacKaydindakiIlgisizHata_CakismaOlarakYutulmaz
        await FluentActions.Awaiting(() => shop.Owner.PostAsJsonAsync(Complete, Bedenli(Guid.NewGuid(), ("S", null)))).Should().ThrowAsync<DbUpdateException>();
    }

    /// <summary>
    /// Kod indeksi ihlal edildi ama sahibi okunamıyor (satırı yok): kod o arada serbest kalmış olabilir, deneme
    /// baştan yapılır; tükenirse <c>product-create-busy</c> (Görev 11, kurucunun kararı).
    /// </summary>
    [Fact]
    public async Task Siniflandirma_KodSahibiOkunamazsaBastanDenenir()
    {
        await using var faulty = new FaultFactory();
        var shop = await OpenShopAsync(faulty);
        Func<LicenseDbContext, Exception> kod = _ => Ihlal("IX_ProductBroadcastCodes_LicenseId_CodeNormalized", 2601);
        var once = Guid.NewGuid();
        faulty.Fault.Arm(kod, times: 1);
        (await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(once, ("S", null)), "broadcastCode", "NAR"))).StatusCode.Should().Be(HttpStatusCode.Created);
        faulty.Fault.Attempts.Should().Be(2);
        (await CountsAsync(faulty, once)).Should().Be((1, 1, 0, 1, 0, 1));
        var always = Guid.NewGuid();
        faulty.Fault.Arm(kod, times: int.MaxValue);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(Complete, With(Bedenli(always, ("S", null)), "broadcastCode", "GECE")),
            new(HttpStatusCode.Conflict, "product-create-busy", null, "Aynı anda başka bir işlem yapıldı; bu ürün kaydedilmedi. Kaydet'e yeniden bas."));
        faulty.Fault.Attempts.Should().Be(3);
        await NothingWrittenAsync(faulty, always);
    }

    // ---- ortak yardımcılar (ilişkisel testler de kullanır) ----

    /// <summary>
    /// Etkin lisanslı sahip. Sahip istemcisi panel sürüm başlığı göndermez: eşik yalnız elemana uygulanır
    /// (<c>PanelAccessFilter</c>).
    /// </summary>
    internal static async Task<Shop> OpenShopAsync(ApiFactory f)
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(f);
        var licenseId = await PanelMediaAccessTests.AddLicenseAsync(f, customerId, DateTimeOffset.UtcNow.AddDays(-1));
        return new Shop(owner, customerId, licenseId);
    }

    /// <summary>
    /// Durum, <c>title</c> ve <c>detail</c> eşit; <c>field</c> uzantısı verilmişse eşit, verilmemişse yok. Yanıt
    /// kapatılmaz: gövde arabelleğe alındı, çağıran ayrıca okuyabilir (ör. <c>productId</c> uzantısı).
    /// </summary>
    internal static async Task ExpectAsync(HttpResponseMessage resp, Expected e)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(e.Status, raw);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        root.GetProperty("title").GetString().Should().Be(e.Title, raw);
        root.GetProperty("detail").GetString().Should().Be(e.Detail, raw);
        if (e.Field is null)
            root.TryGetProperty("field", out _).Should().BeFalse(raw);
        else
            root.GetProperty("field").GetString().Should().Be(e.Field, raw);
    }

    /// <summary>
    /// Veritabanına doğrudan, varyantsız kart. Kod <c>StockCodeSequence</c> deseninin (<c>SK…</c>) dışında kalır:
    /// lisansın SK sırası kaymaz.
    /// </summary>
    internal static async Task<Guid> SeedProductAsync(ApiFactory f, Guid licenseId, string name)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = $"ORN-{Guid.NewGuid():N}"[..12], Name = name,
            DefaultPrice = 100m, CreatedAt = now, UpdatedAt = now,
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product.Id;
    }

    /// <summary>Kartın SK'sı (ayrı kapsamda, izlemesiz).</summary>
    private static async Task<string> ReadCodeAsync(ApiFactory f, Guid productId)
    {
        using var scope = f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Products.AsNoTracking()
            .Where(p => p.Id == productId).Select(p => p.Code).SingleAsync();
    }

    /// <summary>Karta doğrudan, <c>SellerAxisValue</c> boş yayın kodu satırı (ayrı kapsamda); normalize sütunu kayıtta dolar.</summary>
    private static async Task SeedCodeAsync(ApiFactory f, Guid licenseId, Guid productId, string code)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.ProductBroadcastCodes.Add(new ProductBroadcastCode
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId, SellerAxisValue = null, Code = code,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Karta doğrudan, verilen anahtarla fotoğraf satırı (ayrı kapsamda; ilişkisel testler de kullanır).</summary>
    internal static async Task SeedPhotoAsync(ApiFactory f, Guid licenseId, Guid productId, string key)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.ProductPhotos.Add(new ProductPhoto
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId, ObjectKey = key, ContentType = "image/png",
            SizeBytes = 1024, SortOrder = 0, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Bedenli kayıt gövdesi: ad " Örnek Elbise Zümrüt " (kırpılacak), fiyat 450,5, <c>hasSizes: true</c>, bedenler
    /// verilen sırayla. Adet <c>null</c> ise satırda <c>quantity</c> alanı yok (Stok istemez).
    /// </summary>
    internal static JsonObject Bedenli(Guid productId, params (string Value, int? Quantity)[] sizes)
    {
        var rows = new JsonArray();
        foreach (var (value, quantity) in sizes)
        {
            var row = new JsonObject { ["value"] = value };
            if (quantity is { } q) row["quantity"] = q;
            rows.Add(row);
        }
        var body = Base(productId, hasSizes: true);
        body["sizes"] = rows;
        return body;
    }

    /// <summary>Bedensiz kayıt gövdesi; adet <c>null</c> ise <c>quantity</c> alanı yok (Stok istemez).</summary>
    internal static JsonObject Bedensiz(Guid productId, int? quantity)
    {
        var body = Base(productId, hasSizes: false);
        if (quantity is { } q) body["quantity"] = q;
        return body;
    }

    /// <summary>Gövdenin kopyası, <paramref name="name"/> alanı <paramref name="value"/> ile (null: alan var, değeri null).</summary>
    internal static JsonObject With(JsonObject body, string name, JsonNode? value)
    {
        var copy = (JsonObject)body.DeepClone();
        copy[name] = value?.DeepClone();
        return copy;
    }

    /// <summary>Fotoğraf öğesi; ölçü <c>null</c> ise alan yok.</summary>
    internal static JsonObject Foto(string key, int? width, int? height)
    {
        var photo = new JsonObject { ["objectKey"] = key };
        if (width is { } w) photo["width"] = w;
        if (height is { } h) photo["height"] = h;
        return photo;
    }

    /// <summary>Bu kimlikle yazılmış satırlar: kart, bedenler, hareketler, kodlar, fotoğraflar ve istek günlüğü.</summary>
    internal static async Task<(int Products, int Variants, int Movements, int Codes, int Photos, int Logs)> CountsAsync(
        ApiFactory f, Guid productId)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return (await db.Products.CountAsync(p => p.Id == productId),
            await db.ProductVariants.CountAsync(v => v.ProductId == productId),
            await db.StockMovements.CountAsync(m => m.ProductId == productId),
            await db.ProductBroadcastCodes.CountAsync(c => c.ProductId == productId),
            await db.ProductPhotos.CountAsync(p => p.ProductId == productId),
            await db.SalesCommandLogs.CountAsync(c => c.CommandId == productId));
    }

    /// <summary>Ret hiçbir şey yazmadı: altı sayım da 0, ürün barkodu satırı da yok.</summary>
    internal static async Task NothingWrittenAsync(ApiFactory f, Guid productId)
    {
        (await CountsAsync(f, productId)).Should().Be((0, 0, 0, 0, 0, 0));
        using var scope = f.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().ProductTargetBarcodes
            .CountAsync(t => t.ProductId == productId)).Should().Be(0);
    }

    /// <summary>Sahibin kategori ucuyla kök kategori.</summary>
    internal static async Task<Guid> CreateCategoryAsync(HttpClient owner, string name)
    {
        using var resp = await owner.PostAsJsonAsync("/api/panel/categories", new { name, sortOrder = 0 });
        resp.StatusCode.Should().Be(HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("id").GetGuid();
    }

    /// <summary>
    /// Eski uçlarla kart: Renk satıcı ekseni ve tek varyant (<paramref name="sellerValue"/>). Bu ucun kuramadığı
    /// şekil; kod ve barkod çakışmalarının karşı tarafı.
    /// </summary>
    internal static async Task<(Guid Id, string Code)> OldSellerCardAsync(HttpClient owner, string name, string sellerValue)
    {
        using var created = await owner.PostAsJsonAsync("/api/panel/products",
            new { name, defaultPrice = 100m, axis1Name = "Renk", axis1Role = 1 });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var card = await created.Content.ReadFromJsonAsync<JsonElement>(Web);
        var id = card.GetProperty("id").GetGuid();
        using var variant = await owner.PostAsJsonAsync($"/api/panel/products/{id}/variants",
            new { axis1Value = sellerValue, isActive = true });
        variant.StatusCode.Should().Be(HttpStatusCode.Created, await variant.Content.ReadAsStringAsync());
        return (id, card.GetProperty("code").GetString()!);
    }

    private static JsonObject Base(Guid productId, bool hasSizes) => new()
    {
        ["productId"] = productId,
        ["name"] = " Örnek Elbise Zümrüt ",
        ["defaultPrice"] = 450.5m,
        ["hasSizes"] = hasSizes,
    };

    /// <summary>Kayıt ucunun InMemory fabrikası; bağlamın kayıtları <see cref="Fault"/>'tan geçer.</summary>
    private sealed class FaultFactory : OperatorPanelApiFactory
    {
        public CreateFault Fault { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Fault);
    }

    /// <summary>
    /// Kayıt denemesi kancası: yalnız <c>Added</c> bir <c>product-create</c> günlük satırı taşıyan kayıtta çalışır ve
    /// her birini <see cref="Attempts"/>'ta sayar. <see cref="Arm"/> sayacı sıfırlar; sonraki ilk
    /// <c>times</c> deneme kaydedilmeden <c>error</c>'ın istisnasıyla düşer, <c>before</c> bir kez, ilk hatadan hemen
    /// önce çalışır (emsal <c>PanelProductsControllerTests.CounterFault</c>).
    /// </summary>
    private sealed class CreateFault : SaveChangesInterceptor
    {
        private Func<LicenseDbContext, Exception>? _error;
        private Func<Task>? _before;
        private int _remaining;
        private int _attempts;

        /// <summary>Son <see cref="Arm"/>'dan beri sayılan kayıt denemeleri.</summary>
        public int Attempts => Volatile.Read(ref _attempts);

        public void Arm(Func<LicenseDbContext, Exception> error, int times, Func<Task>? before = null)
        {
            _error = error;
            _remaining = times;
            _before = before;
            Volatile.Write(ref _attempts, 0);
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (eventData.Context is not LicenseDbContext db
                || !db.ChangeTracker.Entries<SalesCommandLog>().Any(e => e.State == EntityState.Added && e.Entity.Kind == ProductEntryRules.LogKind))
                return result;

            Interlocked.Increment(ref _attempts);
            if (_error is not { } error || _remaining <= 0) return result;

            _remaining--;
            if (Interlocked.Exchange(ref _before, null) is { } before) await before();
            throw error(db);
        }
    }
}
