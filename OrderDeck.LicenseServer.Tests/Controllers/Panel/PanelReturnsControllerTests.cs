using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// G22: iade ekranının müşteri araması. Kapsam istekte çözülen tek lisanstır: sahipte ilk etkin lisans, elemanda
/// doğrulanmış bağlı lisans. Yanıt yalnız asıl müşteri kimliğini ve gösterim alanlarını taşır. Bölüm kuralının
/// gerçek SQL üzerindeki seçim matrisi <c>ReturnsAccessTests</c>'te.
///
/// <para>G23: müşterinin iade edilebilir satırları. Liste ve kayıt aynı uygunluk kuralını (<c>ReturnEligibility</c>)
/// kullanır; aslı doğrulanmamış kesin yedek listelenmez, okuma hiçbir şey yazmaz.</para>
/// </summary>
public sealed class PanelReturnsControllerTests : IClassFixture<OperatorPanelApiFactory>
{
    private const string SearchPath = "/api/panel/returns/search";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly OperatorPanelApiFactory _factory;

    public PanelReturnsControllerTests(OperatorPanelApiFactory factory) => _factory = factory;

    private sealed record ReturnCustomer(Guid CustomerId, string Name, string? Username);
    private sealed record LoginBody(string Token, string RefreshToken, Guid OperatorId);

    private sealed record VariantOption(Guid Id, string? Size, string? Color);

    private sealed record ReturnOrder(
        Guid OrderId, int Version, string? Code, decimal Price, DateTimeOffset? ShippedAt, string? PhotoUrl, string? Size,
        string? Color, string? Barcode, bool Cancelled, decimal EligibleAmount, VariantOption[] Variants);

    private sealed record ReturnOptions(decimal? Fee, int SettingsVersion, ReturnOrder[] Orders, Guid? CustomerId);

    [Fact]
    public async Task YalnizIade_AdVeTelefon_KendiLisansinda()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..10];
        var national = TestPhone.NewNational();
        var phone = "+90" + national;

        // Sahibin ilk lisansı L1; eleman ikinci lisans L2'ye bağlı ve yalnız iade açık.
        var l1 = NewLicense(customerId, now.AddDays(-2), sectionsEnabled: false);
        var l2 = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: true);
        var canonical = Projection(l2.Id, $"u{tag}", fullName: $"Ad {tag}", phone: phone);
        // Birleştirmede kopyaya dönmüş eski kayıt: kişisel alanları boş, eski sipariş onun kimliğiyle duruyor.
        var copy = Projection(l2.Id, $"u{tag}", mergedInto: canonical.Id);
        // KVKK ile silinmiş müşteri: kullanıcı adı ve siparişi kalır, aramada görünmez.
        var purged = Projection(l2.Id, $"u{tag}sil", purgedAt: now);
        // Aynı terimler ve aynı telefon sahibin diğer lisansında: elemana sızmamalı.
        var other = Projection(l1.Id, $"u{tag}diger", fullName: $"Ad {tag} diger", phone: phone);
        // On sınırı için aynı adı paylaşan on bir asıl müşteri.
        var many = Enumerable.Range(0, 11).Select(i => Projection(l2.Id, $"k{tag}{i}", fullName: $"Cok {tag} {i}")).ToList();

        var member = Member.New();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.Licenses.AddRange(l1, l2);
            db.WpfCustomerProjections.AddRange(new[] { canonical, copy, purged, other }.Concat(many));
            db.Orders.AddRange(
                NewOrder(l2.Id, canonical, now.AddDays(-3)),
                // Kopyanın siparişi yeniden adlandırmadan önceki kullanıcı adıyla: yalnız kopya kimliğinden asıla varılır.
                NewOrder(l2.Id, copy, now.AddDays(-20), username: $"eski{tag}"),
                NewOrder(l2.Id, purged, now.AddDays(-5)),
                NewOrder(l1.Id, other, now.AddDays(-1)));
            db.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(), LicenseId = l2.Id, PayerName = $"Ad {tag}", Amount = 100m, PaidAt = now,
                ReferansNo = $"ref-{tag}", Status = PaymentStatus.Pending, CreatedAt = now, UpdatedAt = now,
            });
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = member.Id, LicenseId = l2.Id, Email = member.Email, Name = Guid.NewGuid().ToString("N"),
                PasswordHash = hasher.Hash(member.Phrase), Role = OperatorRoles.Staff,
                SectionMask = (int)PanelSection.Returns, CreatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var expected = new ReturnCustomer(canonical.Id, canonical.FullName!, canonical.Username);

        // Giriş: ad, kullanıcı adı (kopyanın siparişi dahil) ve telefon aynı asıl müşteriyi bir kez bulur.
        using var client = _factory.CreateClient().WithCurrentPanel();
        var login = await LoginAsync(client, member);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        await ExpectOnlyAsync(client, expected, national, $"Ad {tag}", $"u{tag}", $"eski{tag}", "0" + national, phone);

        // Sonuç gövdesinde telefon, ödeme veya bakiye yok.
        using (var resp = await PostSearchAsync(client, "0" + national))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            raw.Should().NotContain(national);
            using var json = JsonDocument.Parse(raw);
            var hit = json.RootElement.EnumerateArray().Single();
            hit.EnumerateObject().Select(p => p.Name).Should().Equal("customerId", "name", "username", "handle", "platform");
            hit.GetProperty("platform").GetString().Should().Be(canonical.Platform);
            hit.GetProperty("handle").GetString().Should().Be(canonical.Username);
        }

        // En az iki karakter, en çok on eşleşme.
        (await SearchAsync(client, "u")).Should().BeEmpty();
        (await SearchAsync(client, $"Cok {tag}")).Should().HaveCount(10)
            .And.OnlyContain(c => many.Any(m => m.Id == c.CustomerId));

        // Genel arama müşteri bölümü ister: yalnız iade açık eleman 403.
        using (var resp = await client.GetAsync($"/api/panel/search?q=u{tag}"))
        {
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await resp.Content.ReadFromJsonAsync<ProblemDetails>(Web))!.Title
                .Should().Be(PanelAccessFilter.SectionForbiddenTitle);
        }

        // S05 yenilemesinden sonra yeni jeton aynı bağlı lisansta kalır.
        var renewed = await RefreshAsync(member, login);
        using var renewedClient = _factory.CreateClient().WithCurrentPanel();
        renewedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", renewed.Token);
        await ExpectOnlyAsync(renewedClient, expected, national, $"Ad {tag}", $"u{tag}", "0" + national);

        // Sahibin kapsamı ilk etkin lisansı: aynı terimler yalnız L1'in müşterisini bulur.
        var ownerHits = await SearchAsync(owner, $"Ad {tag}");
        ownerHits.Should().ContainSingle().Which.CustomerId.Should().Be(other.Id);
        (await SearchAsync(owner, "0" + national)).Should().ContainSingle().Which.CustomerId.Should().Be(other.Id);

        // İptal edilen eleman aynı jetonla 401 alır.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var row = await db.OperatorUsers.SingleAsync(o => o.Id == member.Id);
            row.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        (await PostSearchAsync(renewedClient, $"Ad {tag}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// G23: yalnız aynı lisansın Shipped dosyasına bağlı, iadesi işlenmemiş satırlar; kişinin bütün hesapları (aynı
    /// <c>GroupId</c>, birleşik müşteri spec'i 2026-12-21 §6) ve birleşmiş kopyaları birlikte. Kargodan sonra iptal 0 ₺
    /// alacakla görünür; kargo öncesi iptal, açık dosya, ücret, aday yedek ve başka lisans görünmez. Eksensiz üründe
    /// otomatik varyantın barkodu gelir, seçenek yoktur; tek etkin varyantı kalan eksenli ürün eksenli kalır.
    /// </summary>
    [Fact]
    public async Task Shipped_IptalliDahil_IslenmisHaric()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..10];
        var group = $"g{tag}";

        // Sahibin ilk lisansı L; aynı müşteri kimliği ikinci lisansın siparişinde de geçiyor. A telefonlu: kişinin
        // temsil satırı.
        var license = NewLicense(customerId, now.AddDays(-2), sectionsEnabled: true);
        var second = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: false);
        var a = Projection(license.Id, $"a{tag}", fullName: $"A {tag}", phone: TestPhone.NewE164(), groupId: group);
        var copy = Projection(license.Id, $"a{tag}", mergedInto: a.Id);
        // Aynı kişi grubundaki öbür hesap: A seçilince B'nin satırı da görünür.
        var b = Projection(license.Id, $"b{tag}", fullName: $"B {tag}", groupId: group);

        var shipped = NewShipment(license.Id, a, ShipmentStatus.Shipped, now.AddDays(-2));
        var pending = NewShipment(license.Id, a, ShipmentStatus.Pending, now.AddDays(-2));
        var held = NewShipment(license.Id, a, ShipmentStatus.Held, now.AddDays(-2));
        var recipientPays = NewShipment(license.Id, a, ShipmentStatus.RecipientPays, now.AddDays(-2));
        var shippedB = NewShipment(license.Id, b, ShipmentStatus.Shipped, now.AddDays(-2));
        var foreign = NewShipment(second.Id, a, ShipmentStatus.Shipped, now.AddDays(-2));

        // Eksenli ürün: kapak en küçük sıradaki fotoğraf; pasif varyant seçenek olmaz.
        var sweater = NewProduct(license.Id, "Beden", AxisRole.Viewer, "Renk", AxisRole.Seller);
        var m = NewVariant(sweater, "M", "Siyah");
        var l = NewVariant(sweater, "L", "Siyah");
        var passive = NewVariant(sweater, "S", "Beyaz", active: false);
        var coverKey = $"{license.Id:N}/products/{sweater.Id:N}/{Guid.NewGuid():N}.img";
        var laterKey = $"{license.Id:N}/products/{sweater.Id:N}/{Guid.NewGuid():N}.img";
        // Eksensiz ürün ve otomatik varyantı (S07/S08 barkodu).
        var bag = NewProduct(license.Id);
        var auto = NewVariant(bag);
        // Eksenli ama tek etkin varyantı kalmış ürün.
        var skirt = NewProduct(license.Id, "Beden", AxisRole.Viewer);
        var skirtS = NewVariant(skirt, "S");
        var skirtM = NewVariant(skirt, "M", active: false);

        var batch = new ReturnBatch { LicenseId = license.Id, Id = Guid.NewGuid(), WpfCustomerId = a.Id, CreatedAt = now };

        var at = now.AddDays(-3);
        var normal = Sale(license.Id, a, shipped, at, m);
        var viaCopy = Sale(license.Id, copy, shipped, at.AddMinutes(1), product: sweater);
        var cancelledAfter = With(Sale(license.Id, a, shipped, at.AddMinutes(2), l), o =>
        {
            o.CancelledAt = now.AddDays(-1);
            o.StockCancellation = StockCancellation.AfterShipment;
        });
        var cancelledUnclassified = With(Sale(license.Id, a, shipped, at.AddMinutes(3), m), o => o.CancelledAt = now.AddDays(-1));
        var bagGeneral = Sale(license.Id, a, shipped, at.AddMinutes(4), product: bag);
        var bagAuto = Sale(license.Id, a, shipped, at.AddMinutes(5), auto);
        var skirtActive = Sale(license.Id, a, shipped, at.AddMinutes(6), skirtS);
        var skirtPassive = Sale(license.Id, a, shipped, at.AddMinutes(7), skirtM);
        var bOrder = Sale(license.Id, b, shippedB, at, m);
        Order[] hidden =
        [
            With(Sale(license.Id, a, shipped, at, m), o =>
            {
                o.CancelledAt = now.AddDays(-1);
                o.StockCancellation = StockCancellation.BeforeShipment;
            }),
            Sale(license.Id, a, pending, at, m),
            Sale(license.Id, a, held, at, m),
            Sale(license.Id, a, recipientPays, at, m),
            With(Sale(license.Id, a, shipped, at, price: 50m), o => o.IsShippingFee = true),
            With(Sale(license.Id, a, shipped, at, m), o =>
            {
                o.IsBackupPromoted = true;
                o.IsTentativeBackup = true;
            }),
            With(Sale(license.Id, a, shipped, at, m), o =>
            {
                o.ReturnBatchId = batch.Id;
                o.ReturnedAs = ReturnKind.Refund;
            }),
            Sale(license.Id, a, null, at, m),
            Sale(license.Id, a, foreign, at, m),
            Sale(second.Id, a, foreign, at),
        ];
        Order[] visible =
            [normal, viaCopy, cancelledAfter, cancelledUnclassified, bagGeneral, bagAuto, skirtActive, skirtPassive, bOrder];

        var member = Member.New();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.Licenses.AddRange(license, second);
            db.WpfCustomerProjections.AddRange(a, copy, b);
            db.Shipments.AddRange(shipped, pending, held, recipientPays, shippedB, foreign);
            db.Products.AddRange(sweater, bag, skirt);
            db.ProductVariants.AddRange(m, l, passive, auto, skirtS, skirtM);
            db.ProductPhotos.AddRange(Photo(sweater, laterKey, 1), Photo(sweater, coverKey, 0));
            db.ReturnBatches.Add(batch);
            db.Orders.AddRange(visible.Concat(hidden));
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = member.Id, LicenseId = license.Id, Email = member.Email, Name = Guid.NewGuid().ToString("N"),
                PasswordHash = hasher.Hash(member.Phrase), Role = OperatorRoles.Staff,
                SectionMask = (int)PanelSection.Returns, CreatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        // Tel biçimi: panelin okuduğu camelCase alanlar; adres tiresiz 32 haneli kimliği de kabul eder.
        using (var resp = await owner.GetAsync(OrdersPath(a.Id.ToString("N"))))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            using var json = JsonDocument.Parse(raw);
            json.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("fee", "settingsVersion", "orders", "customerId");
            json.RootElement.GetProperty("customerId").GetGuid().Should().Be(a.Id);
            var row = json.RootElement.GetProperty("orders").EnumerateArray()
                .Single(o => o.GetProperty("orderId").GetGuid() == normal.Id);
            // Kişinin iki hesabı var: satır, sahibi hesabın tanıtıcısını sonda taşır.
            row.EnumerateObject().Select(p => p.Name).Should().Equal(
                "orderId", "version", "code", "price", "shippedAt", "photoUrl", "size", "color", "barcode", "cancelled",
                "eligibleAmount", "variants", "handle");
            row.GetProperty("handle").GetString().Should().Be(a.Username);
            row.GetProperty("variants").EnumerateArray().Single().EnumerateObject().Select(p => p.Name)
                .Should().Equal("id", "size", "color");
        }

        var options = await OptionsAsync(owner, a.Id);
        options.Fee.Should().BeNull("lisansın kargo ayarı yok");
        options.SettingsVersion.Should().Be(0);
        options.Orders.Select(o => o.OrderId).Should().BeEquivalentTo(visible.Select(o => o.Id));

        var cover = await _factory.BroadcastMedia.CreateDownloadUrlAsync(coverKey);
        var byId = options.Orders.ToDictionary(o => o.OrderId);
        byId[normal.Id].Should().BeEquivalentTo(new ReturnOrder(
            normal.Id, normal.SyncVersion, normal.Code, 1000m, shipped.ShippedAt, cover, "M", "Siyah", m.Barcode,
            Cancelled: false, EligibleAmount: 1000m, [new VariantOption(l.Id, "L", "Siyah")]));
        // Kopyanın ürün geneli satırı: eksenli üründe bağ tahmin edilmez, bütün etkin seçenekler sunulur.
        byId[viaCopy.Id].Should().BeEquivalentTo(new ReturnOrder(
            viaCopy.Id, viaCopy.SyncVersion, viaCopy.Code, 1000m, shipped.ShippedAt, cover, null, null, null,
            Cancelled: false, EligibleAmount: 1000m,
            [new VariantOption(l.Id, "L", "Siyah"), new VariantOption(m.Id, "M", "Siyah")]));
        byId[cancelledAfter.Id].Should().BeEquivalentTo(new ReturnOrder(
            cancelledAfter.Id, cancelledAfter.SyncVersion, cancelledAfter.Code, 1000m, shipped.ShippedAt, cover, "L",
            "Siyah", l.Barcode, Cancelled: true, EligibleAmount: 0m, [new VariantOption(m.Id, "M", "Siyah")]));
        byId[cancelledUnclassified.Id].Cancelled.Should().BeTrue("önceden iptal edilmiş kargolu satır sınıfsız da görünür");
        byId[cancelledUnclassified.Id].EligibleAmount.Should().Be(0m);
        foreach (var order in new[] { bagGeneral, bagAuto })
            byId[order.Id].Should().BeEquivalentTo(new ReturnOrder(
                order.Id, order.SyncVersion, order.Code, 1000m, shipped.ShippedAt, null, null, null, auto.Barcode,
                Cancelled: false, EligibleAmount: 1000m, []));
        byId[skirtActive.Id].Should().BeEquivalentTo(new ReturnOrder(
            skirtActive.Id, skirtActive.SyncVersion, skirtActive.Code, 1000m, shipped.ShippedAt, null, "S", null,
            skirtS.Barcode, Cancelled: false, EligibleAmount: 1000m, []));
        // Pasif varyantın beden ve barkodu okunur; seçenek yalnız etkin olan.
        byId[skirtPassive.Id].Should().BeEquivalentTo(new ReturnOrder(
            skirtPassive.Id, skirtPassive.SyncVersion, skirtPassive.Code, 1000m, shipped.ShippedAt, null, "M", null,
            skirtM.Barcode, Cancelled: false, EligibleAmount: 1000m, [new VariantOption(skirtS.Id, "S", null)]));

        // Kopyanın kimliği asıl müşteriye çözülür; B seçilince de aynı kişi (temsil satırı A).
        (await OptionsAsync(owner, copy.Id)).Should().BeEquivalentTo(options);
        (await OptionsAsync(owner, b.Id)).Should().BeEquivalentTo(options);

        // Yalnız iade açık eleman aynı seçenekleri alır; genel sipariş, katalog ve müşteri uçları kapalı kalır.
        using var client = _factory.CreateClient().WithCurrentPanel();
        var login = await LoginAsync(client, member);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        (await OptionsAsync(client, a.Id)).Should().BeEquivalentTo(options);
        foreach (var path in new[] { "/api/panel/sessions?view=orders", "/api/panel/products", "/api/panel/customers" })
        {
            using var resp = await client.GetAsync(path);
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
            (await resp.Content.ReadFromJsonAsync<ProblemDetails>(Web))!.Title
                .Should().Be(PanelAccessFilter.SectionForbiddenTitle, path);
        }
    }

    [Theory]
    [InlineData(1200, false)]
    [InlineData(800, true)]
    public async Task OdemeKaydiOlmadan_SonFiyatlaListeVeKayit_AyniMatrah(int correctedPrice, bool ourFault)
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var license = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: false);
        license.StockCancellationEnabledAt = now;
        var customer = Projection(license.Id, Guid.NewGuid().ToString("N"));
        var shipment = NewShipment(license.Id, customer, ShipmentStatus.Shipped, now);
        var normal = Sale(license.Id, customer, shipment, now, price: 500m);
        var corrected = Sale(license.Id, customer, shipment, now);
        var cancelled = Sale(license.Id, customer, shipment, now);
        cancelled.CancelledAt = now.AddMinutes(1);
        cancelled.StockCancellation = StockCancellation.AfterShipment;
        await ChangeAsync(db =>
        {
            db.Licenses.Add(license);
            db.WpfCustomerProjections.Add(customer);
            db.Shipments.Add(shipment);
            db.Orders.AddRange(normal, corrected, cancelled);
        });

        object Body(ReturnOptions options) => new
        {
            batchId = Guid.NewGuid(), customerId = customer.Id, ourFault,
            shippingFee = ourFault ? (decimal?)null : 150m, options.SettingsVersion,
            lines = options.Orders.Select(o => new { o.OrderId, o.Version, kind = "Refund" }),
        };

        var old = await OptionsAsync(owner, customer.Id);
        old.Orders.Should().HaveCount(3);
        await ChangeAsync(db =>
        {
            var sale = db.Orders.Single(o => o.Id == corrected.Id);
            sale.PaidPrice = sale.Price;
            sale.Price = correctedPrice;
            sale.PriceCorrectedAt = now.AddMinutes(2);
            sale.SyncVersion++;
        });
        using var stale = await owner.PostAsJsonAsync("/api/panel/returns", Body(old));
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be("return-stale");

        var listed = await OptionsAsync(owner, customer.Id);
        var amounts = listed.Orders.ToDictionary(o => o.OrderId, o => o.EligibleAmount);
        amounts[normal.Id].Should().Be(500m);
        amounts[cancelled.Id].Should().Be(0m);
        amounts[corrected.Id].Should().Be(correctedPrice);
        using var saved = await owner.PostAsJsonAsync("/api/panel/returns", Body(listed));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var totals = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("totals");
        totals.GetProperty("original").GetDecimal().Should().Be(amounts.Values.Sum());
        totals.GetProperty("credit").GetDecimal().Should().Be(500m + correctedPrice - (ourFault ? 0m : 150m));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var rows = await db.Orders.Where(o => o.LicenseId == license.Id).ToListAsync();
        rows.Should().HaveCount(3);
        foreach (var row in rows) row.ReturnEligibleAmount.Should().Be(amounts[row.Id]);
    }

    [Fact]
    public async Task Kopya_SatirKalmayincaDa_AsilKimlik()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var license = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: false);
        var original = Projection(license.Id, Guid.NewGuid().ToString("N"));
        var copy = Projection(license.Id, original.Username, mergedInto: original.Id);
        var shipment = NewShipment(license.Id, original, ShipmentStatus.Shipped, now);
        var sale = Sale(license.Id, copy, shipment, now);
        await ChangeAsync(db =>
        {
            db.Licenses.Add(license);
            db.WpfCustomerProjections.AddRange(original, copy);
            db.Shipments.Add(shipment);
            db.Orders.Add(sale);
        });

        var listed = await OptionsAsync(owner, copy.Id);
        listed.CustomerId.Should().Be(original.Id);
        listed.Orders.Select(row => row.OrderId).Should().Equal(sale.Id);
        await ChangeAsync(db =>
        {
            var batch = new ReturnBatch { LicenseId = license.Id, Id = Guid.NewGuid(), WpfCustomerId = original.Id, CreatedAt = now };
            db.ReturnBatches.Add(batch);
            var row = db.Orders.Single(o => o.Id == sale.Id);
            row.ReturnBatchId = batch.Id;
            row.ReturnedAs = ReturnKind.Refund;
        });
        foreach (var id in new[] { copy.Id, original.Id })
        {
            var empty = await OptionsAsync(owner, id);
            empty.Orders.Should().BeEmpty();
            empty.CustomerId.Should().Be(original.Id);
        }
        (await OptionsAsync(owner, Guid.NewGuid())).CustomerId.Should().BeNull();
        await ChangeAsync(db => db.WpfCustomerProjections.Single(p => p.Id == original.Id).PurgedAt = now);
        (await OptionsAsync(owner, copy.Id)).CustomerId.Should().BeNull();
    }

    [Fact]
    public async Task YouTube_GuncelHandleVeSilinenMusteri()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var license = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: false);
        var channel = "UC" + Guid.NewGuid().ToString("N")[..22];
        var display = Guid.NewGuid().ToString("N")[..12];
        var customer = Projection(license.Id, channel);
        customer.Platform = " YouTube ";
        customer.DisplayName = display;
        var shipment = NewShipment(license.Id, customer, ShipmentStatus.Shipped, now);
        var sale = Sale(license.Id, customer, shipment, now);
        var note = new PendingExchange
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = customer.Id,
            SourceOrderId = sale.Id, CreatedAt = now, Status = PendingExchangeStatus.Open,
        };
        await ChangeAsync(db =>
        {
            db.Licenses.Add(license);
            db.WpfCustomerProjections.Add(customer);
            db.Shipments.Add(shipment);
            db.Orders.Add(sale);
            db.PendingExchanges.Add(note);
        });

        using var response = await PostSearchAsync(owner, "@" + display);
        var hit = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single();
        hit.GetProperty("name").GetString().Should().Be(display);
        hit.GetProperty("username").GetString().Should().Be(channel);
        hit.GetProperty("handle").GetString().Should().Be(display);
        hit.GetProperty("platform").GetString().Should().Be(customer.Platform);
        const string path = "/api/panel/returns/pending-exchanges";
        async Task<JsonElement> Note() => (await owner.GetFromJsonAsync<JsonElement>(path)).GetProperty("items")[0];
        async Task<string?> NoteName() => (await Note()).GetProperty("name").GetString();

        (await NoteName()).Should().Be(display);
        var fullName = Guid.NewGuid().ToString("N")[..12];
        await ChangeAsync(db => db.WpfCustomerProjections.Single(p => p.Id == customer.Id).FullName = fullName);
        var named = await Note();
        named.GetProperty("name").GetString().Should().Be(fullName);
        named.GetProperty("handle").GetString().Should().Be(display);
        named.GetProperty("platform").GetString().Should().Be(customer.Platform);
        await ChangeAsync(db =>
        {
            var row = db.WpfCustomerProjections.Single(p => p.Id == customer.Id);
            row.DisplayName = " ";
            row.FullName = display;
        });
        (await NoteName()).Should().Be(display);
        await ChangeAsync(db =>
        {
            var row = db.WpfCustomerProjections.Single(p => p.Id == customer.Id);
            row.DisplayName = row.FullName = " " + channel + " ";
        });
        (await NoteName()).Should().Be("YouTube …" + channel[^4..]);
        (await OptionsAsync(owner, customer.Id)).Orders.Should().ContainSingle();

        await ChangeAsync(db =>
        {
            var row = db.WpfCustomerProjections.Single(p => p.Id == customer.Id);
            row.Platform = "instagram";
            row.DisplayName = row.FullName = null;
        });
        using var other = await PostSearchAsync(owner, channel);
        var account = (await other.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single();
        foreach (var shown in new[] { account, await Note() })
        {
            shown.GetProperty("platform").GetString().Should().Be("instagram");
            shown.GetProperty("name").GetString().Should().Be(channel);
            shown.GetProperty("handle").GetString().Should().Be(channel);
        }

        await ChangeAsync(db => db.WpfCustomerProjections.Single(p => p.Id == customer.Id).PurgedAt = now);
        (await NoteName()).Should().Be("Silinmiş müşteri");
        var anonymous = await Note();
        anonymous.TryGetProperty("handle", out _).Should().BeFalse();
        anonymous.TryGetProperty("platform", out _).Should().BeFalse();
        anonymous.GetRawText().Should().NotContain(channel);
        (await OptionsAsync(owner, customer.Id)).Orders.Should().BeEmpty();
        using var closed = await owner.PostAsJsonAsync($"{path}/{note.Id}/close", new { status = "Cancelled" });
        closed.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// G23: Mod On ve Mod Off'ta, devredilmemiş yayında da aynı satır aynı seçeneklerle gelir: iade ve hasar her
    /// listelenen satırda, değişim seçeneği varsa seçilebilir. Dönüş ücreti lisansın düzenlenebilir kargo ücretidir;
    /// ayar yoksa boş, sürüm 0.
    /// </summary>
    [Fact]
    public async Task IkiKip_AyniNot()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..10];
        var license = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: false);
        var a = Projection(license.Id, $"a{tag}", fullName: $"A {tag}");
        var broadcast = NewSession(license.Id, now.AddDays(-5));
        var offBroadcast = With(NewSession(license.Id, now.AddDays(-4)),
            s => s.OffBroadcastDay = DateOnly.FromDateTime(now.AddDays(-4).UtcDateTime));
        var shipped = NewShipment(license.Id, a, ShipmentStatus.Shipped, now.AddDays(-2));
        var sweater = NewProduct(license.Id, "Beden", AxisRole.Viewer);
        var m = NewVariant(sweater, "M");
        var l = NewVariant(sweater, "L");
        var xl = NewVariant(sweater, "XL");
        var live = With(Sale(license.Id, a, shipped, now.AddDays(-5), m), o =>
        {
            o.SessionId = broadcast.Id;
            o.SessionReleasedAt = broadcast.ReleasedAt;
        });
        var offSale = With(Sale(license.Id, a, shipped, now.AddDays(-4), l), o =>
        {
            o.SessionId = offBroadcast.Id;
            o.SessionReleasedAt = offBroadcast.ReleasedAt;
        });

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Licenses.Add(license);
            db.WpfCustomerProjections.Add(a);
            db.StreamSessions.AddRange(broadcast, offBroadcast);
            db.Shipments.Add(shipped);
            db.Products.Add(sweater);
            db.ProductVariants.AddRange(m, l, xl);
            db.Orders.AddRange(live, offSale);
            await db.SaveChangesAsync();
        }

        var off = await OptionsAsync(owner, a.Id);
        off.Fee.Should().BeNull("ayar eksik");
        off.SettingsVersion.Should().Be(0);
        off.Orders.Select(o => o.OrderId).Should().BeEquivalentTo([live.Id, offSale.Id]);
        off.Orders.Should().OnlyContain(o => o.Variants.Length == 2, "değişim için diğer iki beden seçilebilir");

        await ChangeAsync(db => db.LicenseShippingSettings.Add(new LicenseShippingSettings
        {
            LicenseId = license.Id, FreeShippingThreshold = 2000m, ShippingFee = 150m, Version = 1, UpdatedAt = now,
            UpdatedBy = LicenseShippingSettings.UpdatedByCli,
        }));
        var withFee = await OptionsAsync(owner, a.Id);
        withFee.Fee.Should().Be(150m);
        withFee.SettingsVersion.Should().Be(1);
        withFee.Orders.Should().BeEquivalentTo(off.Orders, o => o.WithStrictOrdering());

        await ChangeAsync(db => db.Licenses.Single(x => x.Id == license.Id).SalesSyncMode = SalesSyncMode.On);
        (await OptionsAsync(owner, a.Id)).Should().BeEquivalentTo(withFee, o => o.WithStrictOrdering(), "Mod On");

        // Devredilmemiş (canlı) yayın.
        await ChangeAsync(db =>
        {
            var session = db.StreamSessions.Single(s => s.Id == broadcast.Id);
            session.EndedAt = null;
            session.ReleasedAt = null;
            db.Orders.Single(o => o.Id == live.Id).SessionReleasedAt = null;
        });
        (await OptionsAsync(owner, a.Id)).Should().BeEquivalentTo(withFee, o => o.WithStrictOrdering(), "devredilmemiş yayın");

        await ChangeAsync(db => db.Licenses.Single(x => x.Id == license.Id).SalesSyncMode = SalesSyncMode.Off);
        (await OptionsAsync(owner, a.Id)).Should().BeEquivalentTo(withFee, o => o.WithStrictOrdering(), "Mod Off");
    }

    [Fact]
    public async Task DegisimSecenekleri_BedenSirasinda()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var license = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: false);
        var buyer = Projection(license.Id, $"ornekhesap{Guid.NewGuid():N}"[..20]);
        var session = NewSession(license.Id, now.AddDays(-5));
        var shipped = NewShipment(license.Id, buyer, ShipmentStatus.Shipped, now.AddDays(-2));
        var sweater = With(NewProduct(license.Id, "Beden", AxisRole.Viewer), p => p.Name = "Örnek Kazak");
        var sizes = new[] { "XL", "L", "S", "M" }.Select(v => NewVariant(sweater, v)).ToArray();
        var sale = With(Sale(license.Id, buyer, shipped, now.AddDays(-5), sizes[3]), o =>
        {
            o.SessionId = session.Id;
            o.SessionReleasedAt = session.ReleasedAt;
        });
        await ChangeAsync(db =>
        {
            db.Licenses.Add(license); db.WpfCustomerProjections.Add(buyer); db.StreamSessions.Add(session);
            db.Shipments.Add(shipped); db.Products.Add(sweater); db.ProductVariants.AddRange(sizes); db.Orders.Add(sale);
        });

        (await OptionsAsync(owner, buyer.Id)).Orders.Single().Variants.Select(v => v.Size).Should().Equal("S", "L", "XL");
    }

    /// <summary>
    /// G23: Shipped dosyada, güvenilir <c>ParentOrderId</c> taşıyan ve ürün bağı boş kesin yedek, asıl gelmeden
    /// listelenmez. Aynı lisans ve yayındaki ürünü ve varyantı geçerli asıl gelince listelenir (asıl iptalli olsa da).
    /// Çelişkili bağ (başka yayın, başka lisans, başka ürünün varyantı, kendine işaret, ürünsüz varyant) listelenmez. İki
    /// GET de siparişe, sürüme ve deftere yazmaz.
    /// </summary>
    [Fact]
    public async Task KesinYedek_AsilBekleniyor()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..10];
        var license = NewLicense(customerId, now.AddDays(-2), sectionsEnabled: false);
        var second = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: false);
        var a = Projection(license.Id, $"a{tag}", fullName: $"A {tag}");
        var first = Projection(license.Id, $"p{tag}", fullName: $"P {tag}");
        var session = NewSession(license.Id, now.AddDays(-5));
        var otherSession = NewSession(license.Id, now.AddDays(-6));
        var foreignSession = NewSession(second.Id, now.AddDays(-5));
        var shipped = NewShipment(license.Id, a, ShipmentStatus.Shipped, now.AddDays(-2));
        var sweater = NewProduct(license.Id, "Beden", AxisRole.Viewer);
        var m = NewVariant(sweater, "M");
        var l = NewVariant(sweater, "L");
        var hat = NewProduct(license.Id, "Beden", AxisRole.Viewer);
        var hatS = NewVariant(hat, "S");
        var foreignProduct = NewProduct(second.Id, "Beden", AxisRole.Viewer);
        var foreignM = NewVariant(foreignProduct, "M");

        var at = now.AddDays(-5);
        var parentId = Guid.NewGuid();
        var backup = Backup(license.Id, a, shipped, session, parentId, at);
        backup.Price = 750m; // Yedek yalnız ürün bağını asıldan alır.
        var control = Sale(license.Id, a, shipped, at, m);

        var inOtherSession = Parent(license.Id, first, otherSession, m, at);
        var crossedVariant = With(Parent(license.Id, first, session, l, at), o => o.ProductVariantId = hatS.Id);
        var inOtherLicense = Parent(second.Id, first, foreignSession, foreignM, at);
        Order[] conflicting =
        [
            Backup(license.Id, a, shipped, session, inOtherSession.Id, at),
            Backup(license.Id, a, shipped, session, crossedVariant.Id, at),
            Backup(license.Id, a, shipped, session, inOtherLicense.Id, at),
            With(Backup(license.Id, a, shipped, session, parentId, at), o => o.ParentOrderId = o.Id),
            With(Backup(license.Id, a, shipped, session, parentId, at), o => o.ProductVariantId = m.Id),
        ];

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Licenses.AddRange(license, second);
            db.WpfCustomerProjections.AddRange(a, first);
            db.StreamSessions.AddRange(session, otherSession, foreignSession);
            db.Shipments.Add(shipped);
            db.Products.AddRange(sweater, hat, foreignProduct);
            db.ProductVariants.AddRange(m, l, hatS, foreignM);
            db.Orders.AddRange(new[] { backup, control, inOtherSession, crossedVariant, inOtherLicense }.Concat(conflicting));
            await db.SaveChangesAsync();
        }
        var before = await OrderStateAsync(license.Id);

        (await OptionsAsync(owner, a.Id)).Orders.Select(o => o.OrderId)
            .Should().Equal([control.Id], "doğrulanabilir asıl yokken kesin yedek seçilemez");
        (await OrderStateAsync(license.Id)).Should().BeEquivalentTo(before, "liste yazmaz");

        // Asıl gelir: aynı lisans ve yayında, ürünü ve varyantı geçerli. İptalli de olsa yedeğin ürününü kanıtlar.
        var parent = With(Parent(license.Id, first, session, m, at), o =>
        {
            o.Id = parentId;
            o.CancelledAt = now.AddDays(-4);
        });
        await ChangeAsync(db => db.Orders.Add(parent));
        before = await OrderStateAsync(license.Id);

        var options = await OptionsAsync(owner, a.Id);
        options.Orders.Select(o => o.OrderId).Should().BeEquivalentTo([control.Id, backup.Id]);
        options.Orders.Single(o => o.OrderId == backup.Id).Should().BeEquivalentTo(new ReturnOrder(
            backup.Id, backup.SyncVersion, backup.Code, backup.Price, shipped.ShippedAt, null, "M", null, m.Barcode,
            Cancelled: false, EligibleAmount: backup.Price, [new VariantOption(l.Id, "L", null)]));
        (await OrderStateAsync(license.Id)).Should().BeEquivalentTo(before, "liste yazmaz");
        var stored = (await OrderStateAsync(license.Id)).Orders.Single(o => o.Id == backup.Id);
        stored.ProductId.Should().BeNull("liste yedeğin bağını kurmaz");
        stored.ProductVariantId.Should().BeNull();
        stored.SyncVersion.Should().Be(backup.SyncVersion);
    }

    /// <summary>
    /// G23: katalog bilen, ebeveynsiz ve ürünsüz kesin v1 yedeği yalnız Shipped dosyasına bağlı olsa da listelenmez; asıl
    /// ve ebeveyn kimliği doğrulanınca listelenir. Ürün geneline bağlı yedek ve yedek olmayan ürünsüz satış kendi
    /// kuralıyla (bağ beklemeden) listelenir.
    /// </summary>
    [Fact]
    public async Task KesinV1Yedek_EbeveynsizListelenmez()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..10];
        var license = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: false);
        var a = Projection(license.Id, $"a{tag}", fullName: $"A {tag}");
        var first = Projection(license.Id, $"p{tag}", fullName: $"P {tag}");
        var session = NewSession(license.Id, now.AddDays(-5));
        var shipped = NewShipment(license.Id, a, ShipmentStatus.Shipped, now.AddDays(-2));
        var sweater = NewProduct(license.Id, "Beden", AxisRole.Viewer);
        var m = NewVariant(sweater, "M");
        var l = NewVariant(sweater, "L");

        var at = now.AddDays(-5);
        var v1 = Backup(license.Id, a, shipped, session, parentId: null, at);
        var productLevel = With(Backup(license.Id, a, shipped, session, parentId: null, at), o => o.ProductId = sweater.Id);
        var productless = Sale(license.Id, a, shipped, at);
        var control = Sale(license.Id, a, shipped, at, m);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Licenses.Add(license);
            db.WpfCustomerProjections.AddRange(a, first);
            db.StreamSessions.Add(session);
            db.Shipments.Add(shipped);
            db.Products.Add(sweater);
            db.ProductVariants.AddRange(m, l);
            db.Orders.AddRange(v1, productLevel, productless, control);
            await db.SaveChangesAsync();
        }
        var before = await OrderStateAsync(license.Id);

        var options = await OptionsAsync(owner, a.Id);
        options.Orders.Select(o => o.OrderId).Should().BeEquivalentTo(
            [productLevel.Id, productless.Id, control.Id], "ebeveynsiz kesin v1 yedeği Shipped bağıyla listelenmez");
        options.Orders.Single(o => o.OrderId == productLevel.Id).Should().BeEquivalentTo(new ReturnOrder(
            productLevel.Id, productLevel.SyncVersion, productLevel.Code, 1000m, shipped.ShippedAt, null, null, null, null,
            Cancelled: false, EligibleAmount: 1000m, [new VariantOption(l.Id, "L", null), new VariantOption(m.Id, "M", null)]));
        options.Orders.Single(o => o.OrderId == productless.Id).Should().BeEquivalentTo(new ReturnOrder(
            productless.Id, productless.SyncVersion, productless.Code, 1000m, shipped.ShippedAt, null, null, null, null,
            Cancelled: false, EligibleAmount: 1000m, []));
        (await OrderStateAsync(license.Id)).Should().BeEquivalentTo(before, "liste yazmaz");

        // Asıl ve ebeveyn kimliği doğrulanır: aynı lisans ve yayında, ürünü ve varyantı geçerli.
        var parent = Parent(license.Id, first, session, l, at);
        await ChangeAsync(db =>
        {
            db.Orders.Add(parent);
            db.Orders.Single(o => o.Id == v1.Id).ParentOrderId = parent.Id;
        });
        before = await OrderStateAsync(license.Id);

        var linked = await OptionsAsync(owner, a.Id);
        linked.Orders.Select(o => o.OrderId).Should().BeEquivalentTo([v1.Id, productLevel.Id, productless.Id, control.Id]);
        linked.Orders.Single(o => o.OrderId == v1.Id).Should().BeEquivalentTo(new ReturnOrder(
            v1.Id, v1.SyncVersion, v1.Code, 1000m, shipped.ShippedAt, null, "L", null, l.Barcode,
            Cancelled: false, EligibleAmount: 1000m, [new VariantOption(m.Id, "M", null)]));
        (await OrderStateAsync(license.Id)).Should().BeEquivalentTo(before, "liste yazmaz");
    }

    /// <summary>
    /// G29 HTTP biçimi: kayıt gövdesinde eksik paket kimliği, sayı ya da farklı yazımlı tür, tanımsız tür ve satır tekrarı
    /// işlem açılmadan 400; türler telde yalnız tanımlı adlarıyla metin. Bilinmeyen paketin sonucu 404
    /// <c>return-not-found</c>. Lisansı olmayan sahip 400 <c>no-active-license</c>. Hiçbiri satır yazmaz. Kilit, yarış
    /// ve tekillik gerçek SQL Server'da <c>PanelReturnsConcurrencyTests</c>'te.
    /// </summary>
    [Fact]
    public async Task Kaydet_Bicim400_Sonuc404()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var license = NewLicense(customerId, DateTimeOffset.UtcNow.AddDays(-1), sectionsEnabled: false);
        await ChangeAsync(db => db.Licenses.Add(license));
        var before = await OrderStateAsync(license.Id);
        var order = Guid.NewGuid();

        object Body(Guid batchId, params object[] lines) => new
        {
            batchId, customerId = Guid.NewGuid(), lines, ourFault = true, shippingFee = (decimal?)null, settingsVersion = 0,
        };
        object Line(object kind, Guid? id = null) => new
        {
            orderId = id ?? order, version = 1, kind, refundDamaged = (bool?)null, newVariantId = (Guid?)null,
        };

        var cases = new (string Why, object Body, string? Title)[]
        {
            ("boş gövde", new { }, null),
            ("boş paket kimliği", Body(Guid.Empty, Line("Refund")), "invalid-return"),
            ("satırsız", Body(Guid.NewGuid()), "invalid-return"),
            ("eksik tür", Body(Guid.NewGuid(), new { orderId = order, version = 1 }), null),
            ("sayı tür", Body(Guid.NewGuid(), Line(0)), null),
            ("küçük harf tür", Body(Guid.NewGuid(), Line("refund")), null),
            ("tanımsız tür", Body(Guid.NewGuid(), Line("Lost")), null),
            ("satır tekrarı", Body(Guid.NewGuid(), Line("Refund"), Line("Refund")), "duplicate-line"),
        };
        foreach (var (why, body, title) in cases)
        {
            using var resp = await owner.PostAsJsonAsync("/api/panel/returns", body);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{why}: {raw}");
            if (title is not null)
                JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be(title, why);
        }

        using (var resp = await owner.GetAsync($"/api/panel/returns/{Guid.NewGuid()}"))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound, raw);
            JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be("return-not-found");
            resp.Headers.CacheControl?.NoStore.Should().BeTrue();
        }

        // Lisansı olmayan sahip: kapsam çözülmez.
        var (lonely, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        foreach (var resp in new[]
                 {
                     await lonely.PostAsJsonAsync("/api/panel/returns", Body(Guid.NewGuid(), Line("Refund"))),
                     await lonely.GetAsync($"/api/panel/returns/{Guid.NewGuid()}"),
                 })
        {
            using (resp)
            {
                var raw = await resp.Content.ReadAsStringAsync();
                resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, raw);
                JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be("no-active-license");
            }
        }

        (await OrderStateAsync(license.Id)).Should().BeEquivalentTo(before, "biçim reddi yazmaz");
    }

    /// <summary>
    /// Ürün barkodu tasarımı §5.5: bayrak kapalıyken iade satırında <c>productBarcode</c> hiç yoktur; ürünün canlı hedef
    /// satırı olsa da tel bugünkü gibi kalır.
    /// </summary>
    [Fact]
    public async Task UrunBarkodu_BayrakKapaliyken_SatirdaAlanYok()
    {
        // _factory (bayrak kapalı): izleyici eksenli "Örnek Kazak" M, ("",null,13) satırı, M'nin satışı
        var scene = await BarcodeSceneAsync(_factory);
        var (owner, buyer, licenseId) = (scene.Owner, scene.Buyer, scene.License.Id);
        var kazak = With(NewProduct(licenseId, "Beden", AxisRole.Viewer), p => p.Name = "Örnek Kazak");
        var kazakM = With(NewVariant(kazak, "M"), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        await SeedAsync(_factory, scene, [kazak], [kazakM], [TargetRow(kazak, null, 13)],
            [Sale(licenseId, buyer, scene.Shipped, scene.At, kazakM)]);

        var raw = await owner.GetStringAsync(OrdersPath(buyer.Id.ToString()));
        // Yokluk gerçek bir satırda ölçülsün: boş liste de "alan yok" derdi.
        JsonSerializer.Deserialize<JsonElement>(raw, Web).GetProperty("orders").EnumerateArray().Should().ContainSingle();
        raw.Should().NotContain("productBarcode");
    }

    /// <summary>
    /// Ürün barkodu tasarımı §5.6: bayrak açıkken satır siparişin ürününün ve varyantının satıcı değerinin canlı
    /// hedefinin numarasını taşır. Satıcı ekseni yoksa ürünün <c>''</c> hedefi: eksensiz üründe de, varyant bağı olmayan
    /// satışta da; eksensiz ürünün otomatik varyantının barkodu ürün barkodu yapılmaz (iki numara). Satıcı eksenli üründe
    /// varyant bağı yoksa alan yok. Doğrulanmış kesin yedeğin bağı asıl satıştan gelir. Alan satırın son alanıdır.
    /// </summary>
    [Fact]
    public async Task UrunBarkodu_SiparisinHedefininNumarasi_SaticiEkseniYoksaUrununki_BagYoksaYok()
    {
        await using var on = new ProductBarcodesApiFactory();
        // etek (Renk satıcı + Beden izleyici): Kırmızı/M, Mavi/M; satırlar (Renk,Kırmızı,11), (Renk,Mavi,12)
        // kazak (Beden izleyici): M; satır ("",null,13). Satışlar: red = Kırmızı/M, sweater = kazak M, unlinked = yalnız etek (varyantsız),
        // backup = ürün bağı boş kesin yedek (Backup), asıl satışı aynı oturumda başka alıcının Kırmızı/M satışı (Parent)
        var scene = await BarcodeSceneAsync(on);
        var (owner, buyer, licenseId) = (scene.Owner, scene.Buyer, scene.License.Id);
        var etek = With(NewProduct(licenseId, "Renk", AxisRole.Seller, "Beden", AxisRole.Viewer), p => p.Name = "Örnek Etek");
        var kirmiziM = With(NewVariant(etek, "Kırmızı", "M"), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        var maviM = With(NewVariant(etek, "Mavi", "M"), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        var kazak = With(NewProduct(licenseId, "Beden", AxisRole.Viewer), p => p.Name = "Örnek Kazak");
        var kazakM = With(NewVariant(kazak, "M"), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        // Hedefleri ayırt etmek için: Mavi canlı listede Kırmızı'dan sonra gelir (ilk satır değil). Gömlekte satıcı
        // ekseni 2. eksen ve sipariş yine ilk olmayan hedefte (SARI < YESIL): numara 1. eksenden ya da ilk satırdan okunamaz.
        var blue = Sale(licenseId, buyer, scene.Shipped, scene.At, maviM);
        var gomlek = With(NewProduct(licenseId, "Beden", AxisRole.Viewer, "Renk", AxisRole.Seller), p => p.Name = "Örnek Gömlek");
        var sariL = With(NewVariant(gomlek, "L", "Sarı"), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        var yesilL = With(NewVariant(gomlek, "L", "Yeşil"), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        var green = Sale(licenseId, buyer, scene.Shipped, scene.At, yesilL);
        // Satıcı ekseni olmayan üründe numara varyant bağına bakmaz: eksensiz şal (otomatik varyantı ve ürün geneli satışı;
        // eksensiz dal ayrı) ve kazağın varyantsız satışı da ürünün '' hedefini taşır.
        var sal = With(NewProduct(licenseId), p => p.Name = "Örnek Şal");
        var salAuto = With(NewVariant(sal), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        var shawl = Sale(licenseId, buyer, scene.Shipped, scene.At, salAuto);
        var shawlProduct = Sale(licenseId, buyer, scene.Shipped, scene.At, product: sal);
        var sweaterProduct = Sale(licenseId, buyer, scene.Shipped, scene.At, product: kazak);
        var other = Projection(licenseId, $"ornekhesap{Guid.NewGuid():N}"[..20]);
        var parent = Parent(licenseId, other, scene.Session, kirmiziM, scene.At);
        var red = Sale(licenseId, buyer, scene.Shipped, scene.At, kirmiziM);
        var sweater = Sale(licenseId, buyer, scene.Shipped, scene.At, kazakM);
        var unlinked = Sale(licenseId, buyer, scene.Shipped, scene.At, product: etek);
        var backup = Backup(licenseId, buyer, scene.Shipped, scene.Session, parent.Id, scene.At);
        await SeedAsync(on, scene, [etek, kazak, gomlek, sal], [kirmiziM, maviM, kazakM, sariL, yesilL, salAuto],
            [
                TargetRow(etek, "Kırmızı", 11), TargetRow(etek, "Mavi", 12), TargetRow(kazak, null, 13),
                TargetRow(gomlek, "Sarı", 14), TargetRow(gomlek, "Yeşil", 15), TargetRow(sal, null, 16),
            ],
            [red, sweater, unlinked, backup, parent, blue, green, shawl, shawlProduct, sweaterProduct], other);

        var orders = (await (await owner.GetAsync(OrdersPath(buyer.Id.ToString()))).Content.ReadFromJsonAsync<JsonElement>(Web))
            .GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("orderId").GetGuid());
        orders[red.Id].GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(11));
        orders[sweater.Id].GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(13));
        orders[backup.Id].GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(11), "bağ asıl satıştan gelir");
        orders[unlinked.Id].TryGetProperty("productBarcode", out _).Should().BeFalse("satıcı eksenli üründe varyant bağı yok");
        orders[red.Id].EnumerateObject().Last().Name.Should().Be("productBarcode");
        orders[blue.Id].GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(12), "siparişin kendi hedefi");
        orders[green.Id].GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(15), "satıcı ekseni 2. eksen");
        orders[shawl.Id].GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(16), "eksensiz ürünün '' hedefi");
        orders[shawl.Id].GetProperty("barcode").GetString().Should().Be(salAuto.Barcode, "otomatik varyantın numarası ürün barkodu değil");
        orders[shawlProduct.Id].GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(16), "ürün geneli satış");
        orders[sweaterProduct.Id].GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(13), "satıcı ekseni yoksa bağ gerekmez");
    }

    /// <summary>
    /// Ürün barkodu tasarımı §5.4 ve §5.6 (inceleme odağı 3): arşivlenmiş ürünün pasif bedeninin satırı da numarayı
    /// taşır; canlı satır kuralı pasif varyantları da sayar. Arşivdeki üründe değişim seçeneği bugünkü gibi yoktur.
    /// </summary>
    [Fact]
    public async Task UrunBarkodu_ArsivliUrunVePasifBedenSatirindaDaGelir()
    {
        await using var on = new ProductBarcodesApiFactory();
        // etek arşivde (IsArchived = true), Siyah/S pasif (active: false), satır (Renk,Siyah,21), Siyah/S'nin satışı
        var scene = await BarcodeSceneAsync(on);
        var (owner, buyer, licenseId) = (scene.Owner, scene.Buyer, scene.License.Id);
        var etek = With(NewProduct(licenseId, "Renk", AxisRole.Seller, "Beden", AxisRole.Viewer), p =>
        {
            p.Name = "Örnek Etek";
            p.IsArchived = true;
        });
        var siyahS = With(NewVariant(etek, "Siyah", "S", active: false), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        // Etkin başka renk: arşiv olmasa değişim seçeneği olurdu; Siyah'ı canlı kılan yalnız pasif beden.
        var beyazS = With(NewVariant(etek, "Beyaz", "S"), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        await SeedAsync(on, scene, [etek], [siyahS, beyazS], [TargetRow(etek, "Siyah", 21)],
            [Sale(licenseId, buyer, scene.Shipped, scene.At, siyahS)]);

        var order = (await (await owner.GetAsync(OrdersPath(buyer.Id.ToString()))).Content.ReadFromJsonAsync<JsonElement>(Web))
            .GetProperty("orders").EnumerateArray().Should().ContainSingle().Subject;
        order.GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(21));
        order.GetProperty("variants").GetArrayLength().Should().Be(0, "arşivdeki üründe değişim seçeneği yok");
    }

    /// <summary>
    /// Ürün barkodu tasarımı §5.4 ve Claude'un kararı 16: iade numarayı yalnız canlı satırla tanır. Satır doğduğu satıcı
    /// ekseni adına bağlıdır; ürünün bugünkü satıcı ekseni adından başka adla doğmuş (uyuyan) satır siparişin değerini
    /// taşısa da sayılmaz. Ad yalnız harf büyüklüğünde değişince (inceleme odağı 5) aynı değerin uyuyan ve canlı satırı
    /// birlikte durur; satır canlı olanın numarasını taşır.
    /// </summary>
    [Fact]
    public async Task UrunBarkodu_UyuyanSatirSayilmaz_YalnizCanliSatirinNumarasi()
    {
        await using var on = new ProductBarcodesApiFactory();
        // ceket (Renk satıcı + Beden izleyici): Siyah/M, Lacivert/M; satırlar (Model,Siyah,17) ve (renk,Lacivert,18) uyuyan,
        // (Renk,Lacivert,19) canlı; uyuyan Lacivert satırı canlıdan önce yazılır. Satışlar: black = Siyah/M, navy = Lacivert/M
        var scene = await BarcodeSceneAsync(on);
        var (owner, buyer, licenseId) = (scene.Owner, scene.Buyer, scene.License.Id);
        var ceket = With(NewProduct(licenseId, "Renk", AxisRole.Seller, "Beden", AxisRole.Viewer), p => p.Name = "Örnek Ceket");
        var siyahM = With(NewVariant(ceket, "Siyah", "M"), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        var lacivertM = With(NewVariant(ceket, "Lacivert", "M"), v => v.Barcode = $"v-{Guid.NewGuid():N}");
        var black = Sale(licenseId, buyer, scene.Shipped, scene.At, siyahM);
        var navy = Sale(licenseId, buyer, scene.Shipped, scene.At, lacivertM);
        // Uyuyan satırlar, satıcı ekseni başka adla anılırken doğmuş gibi: ad satırda kalır, ürünle değişmez.
        await SeedAsync(on, scene, [ceket], [siyahM, lacivertM],
            [
                With(TargetRow(ceket, "Siyah", 17), r => r.SellerAxisName = "Model"),
                With(TargetRow(ceket, "Lacivert", 18), r => r.SellerAxisName = "renk"),
                TargetRow(ceket, "Lacivert", 19),
            ],
            [black, navy]);

        var orders = (await (await owner.GetAsync(OrdersPath(buyer.Id.ToString()))).Content.ReadFromJsonAsync<JsonElement>(Web))
            .GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("orderId").GetGuid());
        orders[black.Id].TryGetProperty("productBarcode", out _).Should().BeFalse("Siyah'ın tek satırı uyuyor");
        orders[navy.Id].GetProperty("productBarcode").GetString().Should().Be(BarcodeAllocator.Format(19), "Lacivert'in canlı satırı");
    }

    // ---- HTTP ----

    private static Task<HttpResponseMessage> PostSearchAsync(HttpClient client, string query) =>
        client.PostAsJsonAsync(SearchPath, new { query });

    private static async Task<List<ReturnCustomer>> SearchAsync(HttpClient client, string query)
    {
        using var resp = await PostSearchAsync(client, query);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<List<ReturnCustomer>>(raw, Web)!;
    }

    private static string OrdersPath(string customerId) => $"/api/panel/returns/customers/{customerId}/orders";

    private static async Task<ReturnOptions> OptionsAsync(HttpClient client, Guid customerId)
    {
        using var resp = await client.GetAsync(OrdersPath(customerId.ToString()));
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<ReturnOptions>(raw, Web)!;
    }

    private static async Task ExpectOnlyAsync(HttpClient client, ReturnCustomer expected, string national, params string[] queries)
    {
        foreach (var query in queries)
        {
            var hits = await SearchAsync(client, query);
            hits.Should().Equal([expected], $"'{(query.Contains(national) ? "telefon" : query)}' tek asıl müşteriyi bulmalı");
        }
    }

    private static async Task<LoginBody> LoginAsync(HttpClient client, Member who)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email = who.Email, password = who.Phrase });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<LoginBody>(Web))!;
    }

    private async Task<LoginBody> RefreshAsync(Member who, LoginBody login)
    {
        using var anon = _factory.CreateClient().WithCurrentPanel();
        var resp = await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { login.RefreshToken });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var next = (await resp.Content.ReadFromJsonAsync<LoginBody>(Web))!;
        next.OperatorId.Should().Be(who.Id);
        next.RefreshToken.Should().NotBe(login.RefreshToken);
        return next;
    }

    // ---- veri ----

    /// <summary>Elemanın giriş bilgileri; ikisi de koşumda üretilir.</summary>
    private sealed record Member(Guid Id, string Email, string Phrase)
    {
        public static Member New() =>
            new(Guid.NewGuid(), $"{Guid.NewGuid():N}@example.test", $"t-{Guid.NewGuid():N}");
    }

    private static License NewLicense(Guid customerId, DateTimeOffset issued, bool sectionsEnabled) => new()
    {
        Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
        ActivationSlots = 1, IssuedAt = issued, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        OperatorSectionsEnabledAt = sectionsEnabled ? DateTimeOffset.UtcNow : null,
    };

    private static WpfCustomerProjection Projection(
        Guid licenseId, string username, string? fullName = null, string? phone = null,
        Guid? mergedInto = null, DateTimeOffset? purgedAt = null, string? groupId = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "instagram", Username = username,
        FullName = fullName, Phone = phone, MergedIntoId = mergedInto, PurgedAt = purgedAt, GroupId = groupId,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static T With<T>(T value, Action<T> change)
    {
        change(value);
        return value;
    }

    private static StreamSession NewSession(Guid licenseId, DateTimeOffset at) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, Title = "yayin", StartedAt = at, EndedAt = at.AddHours(2),
        ReleasedAt = at.AddHours(3), Platforms = "instagram", UpdatedAt = at,
    };

    private static Shipment NewShipment(Guid licenseId, WpfCustomerProjection customer, ShipmentStatus status, DateTimeOffset at) =>
        new()
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customer.Id.ToString("N"), Status = status,
            CreatedAt = at.AddDays(-1), ShippedAt = status == ShipmentStatus.Shipped ? at : null, UpdatedAt = at,
        };

    private static Product NewProduct(
        Guid licenseId, string? axis1 = null, AxisRole? role1 = null, string? axis2 = null, AxisRole? role2 = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, Code = $"SK{Guid.NewGuid():N}"[..12], Name = $"urun {Guid.NewGuid():N}",
        Axis1Name = axis1, Axis1Role = role1, Axis2Name = axis2, Axis2Role = role2,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static ProductVariant NewVariant(Product product, string? axis1 = null, string? axis2 = null, bool active = true) =>
        new()
        {
            Id = Guid.NewGuid(), LicenseId = product.LicenseId, ProductId = product.Id, Axis1Value = axis1, Axis2Value = axis2,
            Barcode = Random.Shared.NextInt64(1_000_000_000L, 10_000_000_000L).ToString(CultureInfo.InvariantCulture),
            IsActive = active, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static ProductPhoto Photo(Product product, string key, int sortOrder) => new()
    {
        Id = Guid.NewGuid(), LicenseId = product.LicenseId, ProductId = product.Id, ObjectKey = key,
        ContentType = "image/jpeg", SizeBytes = 10, SortOrder = sortOrder, CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Kargo dosyasına bağlı satış; varyant verilirse ürünü varyantın ürünüdür.</summary>
    private static Order Sale(
        Guid licenseId, WpfCustomerProjection customer, Shipment? shipment, DateTimeOffset at,
        ProductVariant? variant = null, Product? product = null, decimal price = 1000m) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customer.Id.ToString("N"), Platform = customer.Platform,
        Username = customer.Username, MessageText = "kazak", Code = $"K-{Guid.NewGuid():N}"[..10], Price = price,
        ProductId = variant?.ProductId ?? product?.Id, ProductVariantId = variant?.Id,
        ShipmentId = shipment?.Id, ShipmentSetAt = shipment is null ? null : at,
        AddedAt = at, UpdatedAt = at, SyncVersion = 2,
    };

    /// <summary>Shipped dosyasındaki kesin yedek: ürün bağı boş, ebeveyni verilen kimlik.</summary>
    private static Order Backup(
        Guid licenseId, WpfCustomerProjection customer, Shipment shipment, StreamSession session, Guid? parentId,
        DateTimeOffset at) => With(Sale(licenseId, customer, shipment, at), o =>
    {
        o.SessionId = session.Id;
        o.IsBackupPromoted = true;
        o.ParentOrderId = parentId;
        o.SyncVersion = 3;
    });

    /// <summary>Yayının asıl satışı (başka müşteri); kargo dosyası yok.</summary>
    private static Order Parent(
        Guid licenseId, WpfCustomerProjection customer, StreamSession session, ProductVariant variant, DateTimeOffset at) =>
        With(Sale(licenseId, customer, null, at, variant), o => o.SessionId = session.Id);

    /// <summary>
    /// Ürün barkodu testlerinin kurgusu (<see cref="IkiKip_AyniNot"/> kalıbı): sahip istemcisi, lisansı, alıcı, devredilmiş
    /// oturum ve Shipped dosya; satışların anı <paramref name="At"/>. Henüz kaydedilmemiş: <see cref="SeedAsync"/> yazar.
    /// </summary>
    private sealed record BarcodeScene(
        HttpClient Owner, License License, WpfCustomerProjection Buyer, StreamSession Session, Shipment Shipped,
        DateTimeOffset At);

    private static async Task<BarcodeScene> BarcodeSceneAsync(ApiFactory factory)
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var now = DateTimeOffset.UtcNow;
        var license = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: false);
        var buyer = Projection(license.Id, $"ornekhesap{Guid.NewGuid():N}"[..20]);
        return new BarcodeScene(
            owner, license, buyer, NewSession(license.Id, now.AddDays(-5)),
            NewShipment(license.Id, buyer, ShipmentStatus.Shipped, now.AddDays(-2)), now.AddDays(-5));
    }

    /// <summary>
    /// Kurgunun lisansı, alıcısı, oturumu ve dosyası ile verilen ürünler, varyantlar, hedef satırları, satışlar ve başka
    /// alıcılar: tek kayıtta.
    /// </summary>
    private static async Task SeedAsync(
        ApiFactory factory, BarcodeScene scene, Product[] products, ProductVariant[] variants,
        ProductTargetBarcode[] targets, Order[] sales, params WpfCustomerProjection[] others)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Licenses.Add(scene.License);
        db.WpfCustomerProjections.Add(scene.Buyer);
        db.WpfCustomerProjections.AddRange(others);
        db.StreamSessions.Add(scene.Session);
        db.Shipments.Add(scene.Shipped);
        db.Products.AddRange(products);
        db.ProductVariants.AddRange(variants);
        db.ProductTargetBarcodes.AddRange(targets);
        db.Orders.AddRange(sales);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Ürünün bugünkü satıcı ekseni adıyla hedef satırı (<see cref="ProductBarcodeRules.NewRow"/>); numara
    /// <see cref="BarcodeAllocator.Format"/>(<paramref name="n"/>).
    /// </summary>
    private static ProductTargetBarcode TargetRow(Product product, string? sellerAxisValue, long n) =>
        ProductBarcodeRules.NewRow(product, sellerAxisValue, BarcodeAllocator.Format(n), DateTimeOffset.UtcNow);

    private async Task ChangeAsync(Action<LicenseDbContext> change)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    private sealed record OrderState(
        Guid Id, Guid? ProductId, Guid? ProductVariantId, Guid? ParentOrderId, Guid? ReturnBatchId, int SyncVersion,
        DateTimeOffset UpdatedAt);

    private sealed record LedgerState(List<OrderState> Orders, int Movements, int Batches);

    /// <summary>Lisansın siparişleri, hareket ve paket sayısı: listenin yazmadığını gösterir.</summary>
    private async Task<LedgerState> OrderStateAsync(Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId)
            .OrderBy(o => o.Id)
            .Select(o => new OrderState(
                o.Id, o.ProductId, o.ProductVariantId, o.ParentOrderId, o.ReturnBatchId, o.SyncVersion, o.UpdatedAt))
            .ToListAsync();
        return new LedgerState(
            orders,
            await db.StockMovements.CountAsync(m => m.LicenseId == licenseId),
            await db.ReturnBatches.CountAsync(b => b.LicenseId == licenseId));
    }

    private static Order NewOrder(
        Guid licenseId, WpfCustomerProjection customer, DateTimeOffset at, string? username = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customer.Id.ToString("N"), Platform = customer.Platform,
        Username = username ?? customer.Username, MessageText = "kazak", Code = $"K-{Guid.NewGuid():N}"[..10], Price = 100m,
        AddedAt = at, UpdatedAt = at,
    };
}
