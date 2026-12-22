using System.Data.SqlTypes;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// G27: bekleyen değişim notlarının listesi ve iki kapatma kararı (iade planı 2026-12-16 G27). Liste yalnız çözülen
/// lisansın açık notlarıdır; müşteri seçilince asıl kayıt ve birleşmiş kopyaları taranır. Sıra <c>(CreatedAt, Id)</c>
/// artandır, imleç son dönen satırın iki değeridir: arada kapanan not sonraki sayfada kayıt atlatmaz. Kapatma yalnız
/// <c>Dispatched</c> ya da <c>Cancelled</c> kabul eder: başarı ve aynı karar 204, farklı karar 409, geçersiz durum 400,
/// başka lisans 404. Karar yalnız notu kapatır: stok, ilk sipariş, alacak ve mesaj değişmez.
///
/// <para>Neden gerçek SQL Server: imleç SQL Server'ın <c>uniqueidentifier</c> sırasıyla karşılaştırılır (sayfa sınırı
/// aynı anda açılmış notlar arasından geçer) ve kapatma koşullu güncellemedir; ikisi de InMemory'de görünmez. Sıralı yarış
/// <see cref="RaceSaveHook"/> ile, gerçek eşzamanlılık iki bağlantıyla kurulur. Kişisel veri yok: ad, telefon ve
/// kimlikler koşumda üretilir.</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PendingExchangeRelationalTests(SqlServerContainerFixture sql)
{
    private const string ListPath = "/api/panel/returns/pending-exchanges";
    private const string SourceSize = "M";
    private const string TargetSize = "L";
    private const string Color = "Lacivert";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Tel biçimi: panelin okuduğu alanlar (<c>PendingExchangeDto</c>).</summary>
    private sealed record ExchangeRow(
        Guid Id, Guid CustomerId, string Name, string? Code, Guid ProductVariantId, string? Size, string? Color,
        DateTimeOffset CreatedAt);

    /// <summary>Bir sayfa; imleç sunucudan geldiği gibi (ham metin) saklanır ve aynen geri gönderilir.</summary>
    private sealed record Page(List<ExchangeRow> Items, string? NextAt, string? NextId);

    [Fact]
    public async Task Bekleyenler_Sayfa_TekZaman_IkiLisans()
    {
        await using var f = new Factory(await sql.CreateDatabaseAsync());
        var w = await SeedWorldAsync(f);

        // Aynı anda açılmış notlar: X'in 40'ı ve birleşmiş kopyası X''nün 11'i (kişi başına 51), Y'nin 1'i. Sahibin
        // diğer lisansında (B) Z'nin 2'si. Daha önce açılıp kapanan iki not listeye girmez.
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var x = await OpenNotesAsync(f, w.A, w.X.Id, w.CatalogA, at, 40);
        var viaCopy = await OpenNotesAsync(f, w.A, w.XCopy.Id, w.CatalogA, at, 11);
        var y = await OpenNotesAsync(f, w.A, w.Y.Id, w.CatalogA, at, 1);
        var z = await OpenNotesAsync(f, w.B, w.Z.Id, w.CatalogB, at, 2);
        var closed = await OpenNotesAsync(f, w.A, w.X.Id, w.CatalogA, at.AddMinutes(-5), 2);
        await ExpectNoContentAsync(await CloseAsync(w.Owner, closed[0].Id, "Dispatched"));
        await ExpectNoContentAsync(await CloseAsync(w.Owner, closed[1].Id, "Cancelled"));

        var person = x.Concat(viaCopy).ToList();
        person.Should().HaveCount(51);
        var codes = x.Concat(viaCopy).Concat(y).Concat(z).ToDictionary(n => n.Id, n => n.Code);

        // Tel biçimi: telefon, tutar ve kaynak satış kimliği yok. Sayfa 50, devamı ikili imleçle.
        using (var resp = await w.Owner.GetAsync(ListPath))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            resp.Headers.CacheControl?.NoStore.Should().BeTrue();
            using var json = JsonDocument.Parse(raw);
            json.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("items", "nextAt", "nextId");
            json.RootElement.GetProperty("items").EnumerateArray().First().EnumerateObject().Select(p => p.Name)
                .Should().Equal("id", "customerId", "name", "code", "productVariantId", "size", "color", "createdAt",
                    "platform", "handle");
            foreach (var item in json.RootElement.GetProperty("items").EnumerateArray())
            {
                var customer = item.GetProperty("customerId").GetGuid() == w.X.Id ? w.X : w.Y;
                item.GetProperty("platform").GetString().Should().Be(customer.Platform);
                item.GetProperty("handle").GetString().Should().Be(customer.Username);
            }
            raw.Should().NotContain(w.X.Phone!.TrimStart('+')).And.NotContain(w.Y.Phone!.TrimStart('+'));
            foreach (var note in person.Concat(y))
                raw.Should().NotContain(note.SourceOrderId.ToString()).And.NotContain(note.SourceOrderId.ToString("N"));
        }

        // Müşterisiz: lisansın bütün açık notları, (CreatedAt, Id) artan; aynı anlı 52 not 50 + 2 olarak gelir.
        var first = await PageAsync(w.Owner, null, null);
        first.Items.Should().HaveCount(50);
        first.NextId.Should().Be(first.Items[^1].Id.ToString());
        DateTimeOffset.Parse(first.NextAt!, CultureInfo.InvariantCulture).Should().Be(at);
        var second = await PageAsync(w.Owner, null, first);
        second.Items.Should().HaveCount(2);
        second.NextAt.Should().BeNull();
        second.NextId.Should().BeNull();
        first.Items.Concat(second.Items).Select(i => i.Id).Should().Equal(Sorted(person.Concat(y)));

        // Satırlar: asıl müşteri ve adı (kopyanın notu da asıla), kaynak satırın kodu, istenen varyant, kayıt anındaki
        // beden ve renk, notun anı.
        foreach (var row in first.Items.Concat(second.Items))
        {
            var isY = y.Any(n => n.Id == row.Id);
            row.CustomerId.Should().Be(isY ? w.Y.Id : w.X.Id);
            row.Name.Should().Be(isY ? w.Y.FullName : w.X.FullName);
            row.Code.Should().Be(codes[row.Id]);
            row.ProductVariantId.Should().Be(w.CatalogA.Target);
            row.Size.Should().Be(TargetSize);
            row.Color.Should().Be(Color);
            row.CreatedAt.Should().Be(at);
        }

        // Müşteri seçili: asıl kayıt ve birleşmiş kopyası; 51 not 50 + 1. Arada ilk sayfanın son notu kapanır: imleç
        // kayıt değil değerdir, sonraki not atlanmaz.
        var p1 = await PageAsync(w.Owner, w.X.Id.ToString(), null);
        p1.Items.Should().HaveCount(50);
        var lastOfFirst = p1.Items[^1].Id;
        await ExpectNoContentAsync(await CloseAsync(w.Owner, lastOfFirst, "Dispatched"));
        var p2 = await PageAsync(w.Owner, w.X.Id.ToString(), p1);
        p2.Items.Should().ContainSingle();
        p2.NextAt.Should().BeNull();
        p1.Items.Concat(p2.Items).Select(i => i.Id).Should().Equal(Sorted(person));
        p1.Items.Concat(p2.Items).Should().OnlyContain(i => i.CustomerId == w.X.Id && i.Name == w.X.FullName);

        // Kapanan not açık listeden düşer; kopyanın tiresiz kimliği de aynı kişiyi seçer.
        var open = person.Where(n => n.Id != lastOfFirst).ToList();
        (await AllAsync(w.Owner, w.XCopy.Id.ToString("N"))).Select(i => i.Id).Should().Equal(Sorted(open));
        (await AllAsync(w.Owner, null)).Select(i => i.Id).Should().Equal(Sorted(open.Concat(y)));
        (await AllAsync(w.Owner, w.Y.Id.ToString())).Should().ContainSingle()
            .Which.Should().Match<ExchangeRow>(r => r.Id == y[0].Id && r.CustomerId == w.Y.Id);
        var unknown = await PageAsync(w.Owner, Guid.NewGuid().ToString(), null);
        unknown.Items.Should().BeEmpty();
        unknown.NextAt.Should().BeNull();

        // Sayfa boyutu 1–100; tek satırlık sayfa da imleç verir.
        var one = await PageAsync(w.Owner, w.Y.Id.ToString(), null, take: 1);
        one.Items.Should().ContainSingle();
        var single = await PageAsync(w.Owner, null, null, take: 1);
        single.Items.Should().ContainSingle();
        single.NextId.Should().Be(single.Items[0].Id.ToString());
        (await PageAsync(w.Owner, null, null, take: 100)).Items.Should().HaveCount(open.Count + 1);
        foreach (var take in new[] { 0, -1, 101 })
            await ExpectStatusAsync(await w.Owner.GetAsync($"{ListPath}?take={take}"), HttpStatusCode.BadRequest,
                $"take={take}");

        // Yarım imleç reddedilir.
        var cursorAt = Uri.EscapeDataString(first.NextAt!);
        await ExpectStatusAsync(await w.Owner.GetAsync($"{ListPath}?afterAt={cursorAt}"), HttpStatusCode.BadRequest,
            "yalnız afterAt");
        await ExpectStatusAsync(await w.Owner.GetAsync($"{ListPath}?afterId={first.NextId}"), HttpStatusCode.BadRequest,
            "yalnız afterId");

        // Eleman yalnız bağlı lisansı B'yi görür; A'nın müşterisiyle süzgeç boş döner.
        using var staff = await LoginAsync(f, w.Staff);
        var bRows = await AllAsync(staff, null);
        bRows.Select(i => i.Id).Should().Equal(Sorted(z));
        bRows.Should().OnlyContain(r => r.CustomerId == w.Z.Id && r.Name == w.Z.FullName
                                        && r.ProductVariantId == w.CatalogB.Target);
        (await AllAsync(staff, w.X.Id.ToString())).Should().BeEmpty();

        // Başka lisansın notu kapanmaz: iki yönde de 404, not açık. A'dan seçilen not yukarıda sahibin kapattığı
        // olmamalı: aynı anlı notlar rastgele kimlikle sıralandığından x[0] ~1/51 olasılıkla lastOfFirst'tü ve test
        // ara sıra düşüyordu.
        var openOfA = x.First(n => n.Id != lastOfFirst);
        await ExpectStatusAsync(await CloseAsync(staff, openOfA.Id, "Dispatched"), HttpStatusCode.NotFound, "eleman → A");
        await ExpectStatusAsync(await CloseAsync(w.Owner, z[0].Id, "Cancelled"), HttpStatusCode.NotFound, "sahip → B");
        (await NoteAsync(f, w.A, openOfA.Id)).Status.Should().Be(PendingExchangeStatus.Open);
        (await NoteAsync(f, w.B, z[0].Id)).Status.Should().Be(PendingExchangeStatus.Open);

        // Hedef sonradan pasif olur ve adı değişir: listede kayıt anındaki beden ve renk okunur.
        await WithDbAsync(f, async db =>
        {
            var target = await db.ProductVariants.AsTracking()
                .SingleAsync(v => v.LicenseId == w.A && v.Id == w.CatalogA.Target);
            target.IsActive = false;
            target.Axis1Value = "XL";
        });
        (await AllAsync(w.Owner, w.Y.Id.ToString())).Should().ContainSingle()
            .Which.Should().Match<ExchangeRow>(r => r.Size == TargetSize && r.Color == Color
                                                    && r.ProductVariantId == w.CatalogA.Target);
    }

    [Fact]
    public async Task NotKapat_Yetki_IkiDurum()
    {
        await using var f = new Factory(await sql.CreateDatabaseAsync());
        var w = await SeedWorldAsync(f);

        // Sahibin lisansında (A) hedefte panelin mal kabulüyle 5 adet. B'de Z için beş, A'da X için iki açık not.
        using (var entry = await w.Owner.PostAsJsonAsync("/api/panel/stock/entries",
                   new { productId = w.CatalogA.Product, productVariantId = w.CatalogA.Target, quantity = 5, note = (string?)null }))
            entry.StatusCode.Should().Be(HttpStatusCode.Created, await entry.Content.ReadAsStringAsync());
        (await BalanceAsync(w)).Should().Be(5);
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        var b = await OpenNotesAsync(f, w.B, w.Z.Id, w.CatalogB, at, 5);
        var a = await OpenNotesAsync(f, w.A, w.X.Id, w.CatalogA, at, 2);
        var before = await LedgerAsync(f);
        before.Open.Should().Be(7);

        using var staff = await LoginAsync(f, w.Staff);
        using var rival = await LoginAsync(f, w.Rival);

        // Yalnız iade ile liste açılır. Ardından sahip iade iznini kaldırır: aynı oturumun kapatması ve listesi 403,
        // not açık kalır, hiçbir şey yazılmaz.
        (await AllAsync(staff, null)).Select(i => i.Id).Should().Equal(Sorted(b));
        await PutPermissionsAsync(w.Owner, w.Staff.Id, ["stock"], ["returns"]);
        await ExpectProblemAsync(await CloseAsync(staff, b[0].Id, "Dispatched"), HttpStatusCode.Forbidden,
            PanelAccessFilter.SectionForbiddenTitle, "izin kalktıktan sonra kapatma");
        await ExpectProblemAsync(await staff.GetAsync(ListPath), HttpStatusCode.Forbidden,
            PanelAccessFilter.SectionForbiddenTitle, "izin kalktıktan sonra liste");
        (await NoteAsync(f, w.B, b[0].Id)).Status.Should().Be(PendingExchangeStatus.Open);
        (await LedgerAsync(f)).Should().BeEquivalentTo(before);
        await PutPermissionsAsync(w.Owner, w.Staff.Id, ["returns"], ["stock"]);

        // "Gönderildi": 204, kapatan eleman ve anı yazılır. Aynı kararın tekrarı 204 ve ilk zamanı korur; farklı karar
        // 409 ve yazmaz.
        await ExpectNoContentAsync(await CloseAsync(staff, b[0].Id, "Dispatched"));
        var dispatched = await NoteAsync(f, w.B, b[0].Id);
        dispatched.Status.Should().Be(PendingExchangeStatus.Dispatched);
        dispatched.ClosedAt.Should().NotBeNull();
        dispatched.ClosedByOperatorId.Should().Be(w.Staff.Id);
        await ExpectNoContentAsync(await CloseAsync(staff, b[0].Id, "Dispatched"));
        await ExpectNoContentAsync(await CloseAsync(rival, b[0].Id, "Dispatched"));
        (await NoteAsync(f, w.B, b[0].Id)).Should().BeEquivalentTo(dispatched);
        await ExpectStatusAsync(await CloseAsync(staff, b[0].Id, "Cancelled"), HttpStatusCode.Conflict, "farklı karar");
        (await NoteAsync(f, w.B, b[0].Id)).Should().BeEquivalentTo(dispatched);

        // "İptal": aynı kurallar.
        await ExpectNoContentAsync(await CloseAsync(staff, b[1].Id, "Cancelled"));
        var cancelled = await NoteAsync(f, w.B, b[1].Id);
        cancelled.Status.Should().Be(PendingExchangeStatus.Cancelled);
        cancelled.ClosedByOperatorId.Should().Be(w.Staff.Id);
        await ExpectNoContentAsync(await CloseAsync(staff, b[1].Id, "Cancelled"));
        await ExpectStatusAsync(await CloseAsync(staff, b[1].Id, "Dispatched"), HttpStatusCode.Conflict, "farklı karar");
        (await NoteAsync(f, w.B, b[1].Id)).Should().BeEquivalentTo(cancelled);

        // Sahip kendi lisansında karar verir; kapatan boş kalır. Başka lisansın notu iki yönde de 404.
        await ExpectNoContentAsync(await CloseAsync(w.Owner, a[0].Id, "Cancelled"));
        var byOwner = await NoteAsync(f, w.A, a[0].Id);
        byOwner.Status.Should().Be(PendingExchangeStatus.Cancelled);
        byOwner.ClosedByOperatorId.Should().BeNull();
        await ExpectStatusAsync(await CloseAsync(w.Owner, b[2].Id, "Dispatched"), HttpStatusCode.NotFound, "sahip → B");
        await ExpectStatusAsync(await CloseAsync(staff, a[1].Id, "Dispatched"), HttpStatusCode.NotFound, "eleman → A");
        await ExpectStatusAsync(await CloseAsync(staff, Guid.NewGuid(), "Dispatched"), HttpStatusCode.NotFound, "bilinmeyen");

        // Yalnız iki son karar metni: açık durum, bilinmeyen ad, farklı yazım, sayı ve eksik alan 400; not açık kalır.
        foreach (var body in new[]
                 {
                     """{"status":"Open"}""", """{"status":"Foo"}""", """{"status":"dispatched"}""",
                     """{"status":1}""", """{"status":null}""", "{}",
                 })
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            await ExpectStatusAsync(await staff.PostAsync(ClosePath(b[2].Id), content), HttpStatusCode.BadRequest, body);
        }
        (await NoteAsync(f, w.B, b[2].Id)).Status.Should().Be(PendingExchangeStatus.Open);

        // Sıralı yarış: elemanın kaydından hemen önce ikinci elemanın "İptal"i kesinleşir. Kaybeden yazmaz, kazananın
        // kararını okur: farklı karar, 409.
        HttpResponseMessage? rivalResp = null;
        f.Hook.Once(async () => rivalResp = await CloseAsync(rival, b[2].Id, "Cancelled"));
        var lost = await CloseAsync(staff, b[2].Id, "Dispatched");
        await ExpectNoContentAsync(rivalResp!);
        await ExpectStatusAsync(lost, HttpStatusCode.Conflict, "yarışı kaybeden");
        f.Hook.ConcurrencyFailures.Should().Be(1, "kaybedenin koşullu güncellemesi açık notu bulamadı");
        var raced = await NoteAsync(f, w.B, b[2].Id);
        raced.Status.Should().Be(PendingExchangeStatus.Cancelled);
        raced.ClosedByOperatorId.Should().Be(w.Rival.Id);

        // Gerçek eşzamanlılık: iki karar iki bağlantıdan aynı anda. Biri 204, öbürü 409; notta yalnız kazanan.
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatch = Task.Run(async () =>
        {
            await start.Task;
            return await CloseAsync(staff, b[3].Id, "Dispatched");
        });
        var cancel = Task.Run(async () =>
        {
            await start.Task;
            return await CloseAsync(rival, b[3].Id, "Cancelled");
        });
        start.SetResult();
        var both = await Task.WhenAll(dispatch, cancel);
        both.Select(r => r.StatusCode).Should().BeEquivalentTo(new[] { HttpStatusCode.NoContent, HttpStatusCode.Conflict });
        var decided = await NoteAsync(f, w.B, b[3].Id);
        var dispatchWon = both[0].StatusCode == HttpStatusCode.NoContent;
        decided.Status.Should().Be(dispatchWon ? PendingExchangeStatus.Dispatched : PendingExchangeStatus.Cancelled);
        decided.ClosedByOperatorId.Should().Be(dispatchWon ? w.Staff.Id : w.Rival.Id, "kararı yalnız kazanan yazar");
        foreach (var r in both) r.Dispose();

        // İki karardan sonra kapanan notlar açık listeden düşer; diğer not açık kalır.
        (await AllAsync(staff, null)).Select(i => i.Id).Should().Equal(b[4].Id);
        (await AllAsync(w.Owner, null)).Select(i => i.Id).Should().Equal(a[1].Id);

        // Açık sayı dışında stok, ilk siparişler, alacak ve mesaj aynı; hedef hâlâ 5.
        var after = await LedgerAsync(f);
        after.Open.Should().Be(2);
        after.Should().BeEquivalentTo(before, o => o.Excluding(l => l.Open));
        (await BalanceAsync(w)).Should().Be(5);
    }

    // ── Kurulum ──────────────────────────────────────────────────────────────

    /// <summary>Eleman girişi; ikinci alan girişte üretilen değerdir.</summary>
    private sealed record Member(Guid Id, string Email, string Phrase);

    private sealed record Catalog(Guid Product, Guid Source, Guid Target);

    private sealed record World(
        HttpClient Owner, Guid A, Guid B, Catalog CatalogA, Catalog CatalogB,
        WpfCustomerProjection X, WpfCustomerProjection XCopy, WpfCustomerProjection Y, WpfCustomerProjection Z,
        Member Staff, Member Rival);

    /// <summary>Açılan bir not ve kaynak satırı.</summary>
    private sealed record Opened(Guid Id, Guid SourceOrderId, string Code);

    /// <summary>
    /// Sahibin iki lisansı: ilk etkin lisans A (sahibin panel kapsamı) ve B (kutucukları açık; iki eleman yalnız
    /// iadeyle bağlı). A'da asıl müşteri X, X'e birleşmiş kopya X' ve ayrı müşteri Y; B'de Z. Her lisansta "Beden"
    /// (izleyici) ve "Renk" (satıcı) eksenli ürün, M kaynak ve L hedef varyantı.
    /// </summary>
    private static async Task<World> SeedWorldAsync(Factory f)
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(f);
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTimeOffset.UtcNow;
        var a = NewLicense(customerId, now.AddDays(-2), sectionsEnabled: false);
        var b = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: true);
        var x = Projection(a.Id, $"x{tag}", $"Ad {tag}", TestPhone.NewE164());
        var copy = Projection(a.Id, $"x{tag}", mergedInto: x.Id);
        var y = Projection(a.Id, $"y{tag}", $"Bd {tag}", TestPhone.NewE164());
        var z = Projection(b.Id, $"z{tag}", $"Cd {tag}", TestPhone.NewE164());
        var staff = NewMember();
        var rival = NewMember();

        Catalog catalogA, catalogB;
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Database.IsSqlServer().Should().BeTrue("imleç sırası ve koşullu kapatma gerçek SQL Server ister");
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.Licenses.AddRange(a, b);
            db.WpfCustomerProjections.AddRange(x, copy, y, z);
            catalogA = AddCatalog(db, a.Id);
            catalogB = AddCatalog(db, b.Id);
            foreach (var member in new[] { staff, rival })
                db.OperatorUsers.Add(new OperatorUser
                {
                    Id = member.Id, LicenseId = b.Id, Email = member.Email, Name = Guid.NewGuid().ToString("N"),
                    PasswordHash = hasher.Hash(member.Phrase), Role = OperatorRoles.Staff,
                    SectionMask = (int)PanelSection.Returns, CreatedAt = now,
                });
            await db.SaveChangesAsync();
        }

        return new World(owner, a.Id, b.Id, catalogA, catalogB, x, copy, y, z, staff, rival);
    }

    private static Member NewMember() =>
        new(Guid.NewGuid(), $"{Guid.NewGuid():N}@example.test", $"giris-{Guid.NewGuid():N}");

    private static Catalog AddCatalog(LicenseDbContext db, Guid licenseId)
    {
        var now = DateTimeOffset.UtcNow;
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = $"SK{Guid.NewGuid():N}"[..12], Name = $"urun {Guid.NewGuid():N}",
            Axis1Name = "Beden", Axis1Role = AxisRole.Viewer, Axis2Name = "Renk", Axis2Role = AxisRole.Seller,
            CreatedAt = now, UpdatedAt = now,
        };
        ProductVariant Variant(string size) => new()
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = product.Id, Axis1Value = size, Axis2Value = Color,
            Barcode = Guid.NewGuid().ToString("N"), CreatedAt = now, UpdatedAt = now,
        };
        var source = Variant(SourceSize);
        var target = Variant(TargetSize);
        db.Products.Add(product);
        db.ProductVariants.AddRange(source, target);
        return new Catalog(product.Id, source.Id, target.Id);
    }

    /// <summary>
    /// G28'in tek SQL işlemini canlandırır: paket (alacak ve mesajıyla), değişim olarak işaretli kaynak satırlar ve her
    /// kaynak için <see cref="PendingExchangeService.Create"/>; tek kayıt ve commit. Bütün notlar paketin anını taşır.
    /// </summary>
    private static async Task<List<Opened>> OpenNotesAsync(
        Factory f, Guid licenseId, Guid customer, Catalog catalog, DateTimeOffset at, int count)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var service = ActivatorUtilities.CreateInstance<PendingExchangeService>(scope.ServiceProvider);
        var tag = Guid.NewGuid().ToString("N")[..8];

        await using var tx = await db.Database.BeginTransactionAsync();
        var batch = new ReturnBatch
        {
            LicenseId = licenseId, Id = Guid.NewGuid(), WpfCustomerId = customer, CreatedAt = at, OurFault = false,
            ShippingFee = 150m, Original = 1000m * count, ReturnFee = 150m, Credit = 1000m * count - 150m,
            MessageText = $"metin {tag}", MessageStatus = ReturnMessageStatus.CopyOnly,
        };
        db.ReturnBatches.Add(batch);
        var sources = Enumerable.Range(0, count).Select(i => new Order
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customer.ToString("N"), Platform = "instagram",
            Username = $"u{tag}", MessageText = "kazak", Code = $"K{i}-{tag}", Price = 1000m,
            ProductId = catalog.Product, ProductVariantId = catalog.Source,
            ReturnBatchId = batch.Id, ReturnedAs = ReturnKind.Exchange,
            AddedAt = at.AddDays(-3), UpdatedAt = at, SyncVersion = 3,
        }).ToList();
        db.Orders.AddRange(sources);
        var target = await db.ProductVariants.AsTracking().Include(v => v.Product)
            .SingleAsync(v => v.LicenseId == licenseId && v.Id == catalog.Target);
        var notes = sources.Select(source => (Note: service.Create(batch, source, target), Source: source)).ToList();
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return notes.Select(n => new Opened(n.Note.Id, n.Source.Id, n.Source.Code!)).ToList();
    }

    private static License NewLicense(Guid customerId, DateTimeOffset issued, bool sectionsEnabled) => new()
    {
        Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
        ActivationSlots = 1, IssuedAt = issued, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        OperatorSectionsEnabledAt = sectionsEnabled ? DateTimeOffset.UtcNow : null,
    };

    private static WpfCustomerProjection Projection(
        Guid licenseId, string username, string? fullName = null, string? phone = null, Guid? mergedInto = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "instagram", Username = username, FullName = fullName,
        Phone = phone, MergedIntoId = mergedInto, UpdatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>SQL Server'ın <c>uniqueidentifier</c> sırası (<see cref="SqlGuid"/>); bütün notlar aynı anda açıldı.</summary>
    private static List<Guid> Sorted(IEnumerable<Opened> notes) =>
        notes.Select(n => n.Id).OrderBy(id => new SqlGuid(id)).ToList();

    // ── HTTP ─────────────────────────────────────────────────────────────────

    private static string ClosePath(Guid id) => $"{ListPath}/{id}/close";

    private static Task<HttpResponseMessage> CloseAsync(HttpClient client, Guid id, string status) =>
        client.PostAsJsonAsync(ClosePath(id), new { status });

    /// <summary>Bir sayfa; <paramref name="after"/> verilirse önceki sayfanın imleci ham metin olarak gider.</summary>
    private static async Task<Page> PageAsync(HttpClient client, string? customerId, Page? after, int? take = null)
    {
        var query = new List<string>();
        if (customerId is not null) query.Add($"customerId={Uri.EscapeDataString(customerId)}");
        if (after is not null)
        {
            query.Add($"afterAt={Uri.EscapeDataString(after.NextAt!)}");
            query.Add($"afterId={Uri.EscapeDataString(after.NextId!)}");
        }
        if (take is not null) query.Add($"take={take}");
        using var resp = await client.GetAsync(query.Count == 0 ? ListPath : $"{ListPath}?{string.Join('&', query)}");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        using var json = JsonDocument.Parse(raw);
        var items = JsonSerializer.Deserialize<List<ExchangeRow>>(json.RootElement.GetProperty("items").GetRawText(), Web)!;
        var nextAt = json.RootElement.GetProperty("nextAt");
        var nextId = json.RootElement.GetProperty("nextId");
        (nextAt.ValueKind == JsonValueKind.Null).Should().Be(nextId.ValueKind == JsonValueKind.Null, "imleç ikili gelir");
        return new Page(
            items,
            nextAt.ValueKind == JsonValueKind.Null ? null : nextAt.GetString(),
            nextId.ValueKind == JsonValueKind.Null ? null : nextId.GetString());
    }

    /// <summary>İmleci izleyerek bütün sayfalar.</summary>
    private static async Task<List<ExchangeRow>> AllAsync(HttpClient client, string? customerId)
    {
        var rows = new List<ExchangeRow>();
        Page? page = null;
        do
        {
            page = await PageAsync(client, customerId, page);
            rows.AddRange(page.Items);
        } while (page.NextAt is not null);
        rows.Select(r => r.Id).Should().OnlyHaveUniqueItems();
        return rows;
    }

    private static async Task ExpectNoContentAsync(HttpResponseMessage resp)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, raw);
            raw.Should().BeEmpty();
        }
    }

    private static async Task ExpectStatusAsync(HttpResponseMessage resp, HttpStatusCode status, string because)
    {
        using (resp)
            resp.StatusCode.Should().Be(status, $"{because}: {await resp.Content.ReadAsStringAsync()}");
    }

    private static async Task ExpectProblemAsync(HttpResponseMessage resp, HttpStatusCode status, string title, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(status, $"{because}: {raw}");
            JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be(title, because);
        }
    }

    private static async Task<HttpClient> LoginAsync(Factory f, Member who)
    {
        var client = f.CreateClient().WithCurrentPanel();
        using var resp = await client.PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email = who.Email, password = who.Phrase });
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        using var json = JsonDocument.Parse(raw);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", json.RootElement.GetProperty("token").GetString());
        return client;
    }

    /// <summary>Y09: sahibin seçim kaydı; aynı elemanın sonraki isteği yeni seçimle denetlenir.</summary>
    private static async Task PutPermissionsAsync(HttpClient owner, Guid id, string[] permissions, string[] expected)
    {
        using var resp = await owner.PutAsJsonAsync($"/api/panel/operators/{id}/permissions",
            new { permissions, expectedPermissions = expected });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    private sealed record BalanceRow(Guid ProductId, Guid? ProductVariantId, int Quantity);

    /// <summary>A'daki hedef varyantın panelde görünen bakiyesi.</summary>
    private static async Task<int> BalanceAsync(World w)
    {
        var rows = await w.Owner.GetFromJsonAsync<List<BalanceRow>>(
            $"/api/panel/stock/balances?productId={w.CatalogA.Product}");
        return rows!.Where(r => r.ProductVariantId == w.CatalogA.Target).Sum(r => r.Quantity);
    }

    // ── Veritabanı ───────────────────────────────────────────────────────────

    /// <summary>Kapatmanın dokunmaması gerekenler: hareketler, bakiye hareketleri, siparişler, paketler; ve açık sayı.</summary>
    private sealed record Ledger(int Movements, int BalanceRows, string Orders, string Batches, int Open);

    private static async Task<Ledger> LedgerAsync(Factory f)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var orders = await db.Orders.AsNoTracking().OrderBy(o => o.Id)
            .Select(o => new { o.Id, o.SyncVersion, o.UpdatedAt, o.CancelledAt, o.CancelReason, o.ReturnBatchId,
                o.ReturnedAs, o.Price, o.ProductId, o.ProductVariantId })
            .ToListAsync();
        var batches = await db.ReturnBatches.AsNoTracking().OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.Credit, r.CreditTransactionId, r.MessageText, r.MessageStatus, r.MessageVersion,
                r.StockDelta })
            .ToListAsync();
        return new Ledger(
            await db.StockMovements.CountAsync(),
            await db.CustomerBalanceTransactions.CountAsync(),
            string.Join('\n', orders),
            string.Join('\n', batches),
            await db.PendingExchanges.CountAsync(p => p.Status == PendingExchangeStatus.Open));
    }

    private static async Task<PendingExchange> NoteAsync(Factory f, Guid licenseId, Guid id)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.PendingExchanges.AsNoTracking().SingleAsync(p => p.LicenseId == licenseId && p.Id == id);
    }

    private static async Task WithDbAsync(Factory f, Func<LicenseDbContext, Task> change)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        await change(db);
        await db.SaveChangesAsync();
    }

    /// <summary>Gerçek SQL Server; kutucuklu lisansın panel eşiği bağlı, kayıtların önüne sıralı yarış kancası takılı.</summary>
    private sealed class Factory(string connection) : RelationalApiFactory(connection)
    {
        public RaceSaveHook Hook { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }
}
