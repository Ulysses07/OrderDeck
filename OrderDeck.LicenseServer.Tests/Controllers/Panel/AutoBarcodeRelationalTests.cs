using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class AutoBarcodeRelationalTests(SqlServerContainerFixture sql, ITestOutputHelper output)
    : IAsyncLifetime
{
    private const string Products = "/api/panel/products";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private BarcodeFactory _factory = null!;
    private HttpClient _client = null!;
    private Guid _licenseId;

    public async Task InitializeAsync()
    {
        _factory = new BarcodeFactory(await sql.CreateDatabaseAsync());
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        _client = client;
        _licenseId = Guid.NewGuid();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var now = DateTimeOffset.UtcNow;
        db.Licenses.Add(new License
        {
            Id = _licenseId, CustomerId = customerId, LicenseKey = $"test-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task IkiEksensizVeEksenKapatma_UcAyriBarkod()
    {
        var first = await CreateAsync("Birinci");
        output.WriteLine($"İlk otomatik barkod '{first.Variants.Single().Barcode}'");
        var second = await CreateAsync("İkinci");
        first.Variants.Single().Barcode.Should().Be(BarcodeAllocator.Format(1));
        second.Variants.Single().Barcode.Should().Be(BarcodeAllocator.Format(3));

        var third = await CreateAsync("Üçüncü", withAxis: true);
        third.Variants.Should().BeEmpty();
        var closed = await UpdateAsync(third.Id, "Üçüncü");
        closed.StatusCode.Should().Be(HttpStatusCode.OK);
        var variant = (await closed.Content.ReadFromJsonAsync<ProductRow>())!.Variants.Single();
        variant.Barcode.Should().Be(BarcodeAllocator.Format(5));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var before = await CounterAsync(db);
        before.Next.Should().Be(7);
        var renamed = await UpdateAsync(third.Id, "Yeni ad");
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await renamed.Content.ReadFromJsonAsync<ProductRow>())!.Variants.Single().Should().Be(variant);
        var after = await CounterAsync(db);
        after.Next.Should().Be(before.Next);
        after.RowVersion.Should().Equal(before.RowVersion);
        (await db.ProductVariants.Where(v => v.LicenseId == _licenseId).Select(v => v.Barcode)
            .ToListAsync()).Should().BeEquivalentTo(new[] { 1, 3, 5 }.Select(n => BarcodeAllocator.Format(n)));
        (await db.ProductTargetBarcodes.Where(t => t.LicenseId == _licenseId).Select(t => t.Barcode)
            .ToListAsync()).Should().BeEquivalentTo(new[] { 2, 4, 6 }.Select(n => BarcodeAllocator.Format(n)));
    }

    [Fact]
    public async Task KodYarisi_Sayacsiz()
    {
        var results = await RaceAsync(
            () => PostAsync("Birinci", withAxis: true),
            () => PostAsync("İkinci", withAxis: true),
            (a, b) =>
            {
                a.Code.Should().Be("SK00001");
                b.Code.Should().Be(a.Code);
                a.CounterState.Should().BeNull();
                b.CounterState.Should().BeNull();
            });

        await AssertRaceAsync(results, HttpStatusCode.Created, "code-race");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.Products.CountAsync(p => p.LicenseId == _licenseId)).Should().Be(1);
        (await db.BarcodeCounters.AnyAsync(c => c.LicenseId == _licenseId)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SayacYarisi_KodlarFarkli(bool existingCounter)
    {
        var first = await CreateAsync("Birinci", withAxis: true);
        var second = await CreateAsync("İkinci", withAxis: true);
        first.Code.Should().NotBe(second.Code);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var start = existingCounter ? 7L : 1L;
        if (existingCounter)
        {
            db.BarcodeCounters.Add(new BarcodeCounter { LicenseId = _licenseId, Next = start });
            await db.SaveChangesAsync();
        }
        var original = await db.BarcodeCounters.AsNoTracking()
            .SingleOrDefaultAsync(c => c.LicenseId == _licenseId);
        if (existingCounter) original!.RowVersion.Should().NotBeEmpty();
        else original.Should().BeNull();

        var results = await RaceAsync(
            () => UpdateAsync(first.Id, "Birinci"),
            () => UpdateAsync(second.Id, "İkinci"),
            (a, b) =>
            {
                a.Code.Should().NotBe(b.Code);
                foreach (var write in new[] { a, b })
                {
                    write.CounterState.Should().Be(existingCounter ? EntityState.Modified : EntityState.Added);
                    if (existingCounter) write.OriginalNext.Should().Be(start);
                    write.RowVersion.Should().Equal(original?.RowVersion ?? []);
                    write.Next.Should().Be(start + 2);
                    write.Barcodes.Should().Equal($"{start:D10}");
                }
            });

        await AssertRaceAsync(results, HttpStatusCode.OK, "barcode-counter-busy");
        (await CounterAsync(db)).Next.Should().Be(start + 2);
        var loser = results[0].StatusCode == HttpStatusCode.Conflict ? first : second;
        (await db.Products.SingleAsync(p => p.Id == loser.Id)).Axis1Name.Should().Be("Renk");
        var saved = await db.ProductVariants.SingleAsync(v => v.LicenseId == _licenseId);
        saved.ProductId.Should().NotBe(loser.Id);
        saved.Barcode.Should().Be($"{start:D10}");

        var retry = await UpdateAsync(loser.Id, "Tekrar");
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await retry.Content.ReadFromJsonAsync<ProductRow>())!.Variants.Single().Barcode
            .Should().Be($"{start + 2:D10}");
        (await CounterAsync(db)).Next.Should().Be(start + 4);
    }

    [Fact]
    public async Task UrunVeVaryantYarisi_KaybedenIslemGeriAlinir()
    {
        var other = await CreateAsync("Renkli", withAxis: true);
        // Mevcut ürüne eklenen varyant ve yeni eksensiz kart aynı numarayı istiyor.
        var results = await RaceAsync(
            () => PostAsync("Eksensiz", withAxis: false),
            () => _client.PostAsJsonAsync($"{Products}/{other.Id}/variants",
                new { axis1Value = "Mavi", isActive = true }),
            (a, b) =>
            {
                a.Code.Should().NotBe(b.Code);
                a.Barcodes.Should().Equal("0000000001");
                b.Barcodes.Should().Equal(a.Barcodes);
            });

        await AssertRaceAsync(results, HttpStatusCode.Created, "barcode-counter-busy");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var newProductWon = results[0].StatusCode == HttpStatusCode.Created;
        (await CounterAsync(db)).Next.Should().Be(3);
        var saved = await db.ProductVariants.SingleAsync(v => v.LicenseId == _licenseId);
        var winnerId = newProductWon
            ? (await results[0].Content.ReadFromJsonAsync<ProductRow>())!.Id
            : other.Id;
        saved.ProductId.Should().Be(winnerId);
        saved.Barcode.Should().Be("0000000001");
        (await db.Products.CountAsync(p => p.LicenseId == _licenseId))
            .Should().Be(newProductWon ? 2 : 1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task VaryantYarisi_OtomatikVeElleGirilenBarkodAyrilir(bool bulk, bool manual)
    {
        // İzleyici eksenli kartlar: '' hedefleri 1 ve 2'yi aldı, sayaç var; beden eklemek hedef doğurmaz.
        var first = await CreateAsync("Örnek Birinci", withAxis: true, viewer: true);
        var second = await CreateAsync("Örnek İkinci", withAxis: true, viewer: true);
        // Elle değer 10 haneli değil (sayaca dokunmaz) ve iki kartta aynı.
        var typed = $"EL-{Guid.NewGuid():N}"[..14];

        Task<HttpResponseMessage> SendAsync(Guid productId)
        {
            var path = $"{Products}/{productId}/variants";
            var item = new { axis1Value = "S", isActive = true, barcode = manual ? typed : null };
            if (!bulk) return _client.PostAsJsonAsync(path, item);

            // Aynı partide diğer satırın elle girilmiş barkodu iki üründe farklı.
            var other = new { axis1Value = "M", isActive = true, barcode = (string?)$"M-{productId:N}" };
            return _client.PostAsJsonAsync($"{path}/bulk", new { items = new[] { other, item } });
        }

        var results = await RaceAsync(() => SendAsync(first.Id), () => SendAsync(second.Id),
            (a, b) =>
            {
                foreach (var write in new[] { a, b })
                {
                    if (manual)
                    {
                        write.CounterState.Should().BeNull();
                        write.Barcodes.Should().Contain(typed);
                    }
                    else
                    {
                        write.CounterState.Should().Be(EntityState.Modified);
                        write.Barcodes.Should().Contain(BarcodeAllocator.Format(3));
                    }
                }
            });

        await AssertRaceAsync(results, bulk ? HttpStatusCode.OK : HttpStatusCode.Created,
            manual ? "duplicate-barcode" : "barcode-counter-busy");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.ProductVariants.CountAsync(v => v.LicenseId == _licenseId)).Should().Be(bulk ? 2 : 1);
        if (manual)
        {
            (await CounterAsync(db)).Next.Should().Be(3);                                 // sayaç dokunulmadı
            return;
        }

        (await CounterAsync(db)).Next.Should().Be(4);
        var loser = results[0].StatusCode == HttpStatusCode.Conflict ? first : second;
        var retry = await SendAsync(loser.Id);
        retry.StatusCode.Should().Be(bulk ? HttpStatusCode.OK : HttpStatusCode.Created);
        (await CounterAsync(db)).Next.Should().Be(5);
        (await db.ProductVariants.AnyAsync(v => v.ProductId == loser.Id && v.Barcode == BarcodeAllocator.Format(4)))
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YeniLisans_VaryantVeRenkNumarasi_TekAyirma(bool bulk)
    {
        var card = await CreateAsync("Örnek Etek", withAxis: true);                          // Renk satıcı, sayaç satırı yok
        var item = new { axis1Value = "Siyah", isActive = true };
        var resp = bulk ? await _client.PostAsJsonAsync($"{Products}/{card.Id}/variants/bulk", new { items = new[] { item } })
                        : await _client.PostAsJsonAsync($"{Products}/{card.Id}/variants", item);
        resp.StatusCode.Should().Be(bulk ? HttpStatusCode.OK : HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.ProductVariants.SingleAsync(v => v.ProductId == card.Id)).Barcode.Should().Be(BarcodeAllocator.Format(1));
        (await db.ProductTargetBarcodes.SingleAsync(t => t.ProductId == card.Id)).Barcode.Should().Be(BarcodeAllocator.Format(2));
        (await CounterAsync(db)).Next.Should().Be(3);
    }

    [Fact]
    public async Task EksenAdiYalnizHarfBuyuklugundeDegisince_YeniNumara_409Degil()
    {
        var card = await CreateAsync("Örnek Etek", withAxis: true);                          // "Renk"
        var red = (await (await _client.PostAsJsonAsync($"{Products}/{card.Id}/variants", new { axis1Value = "Kırmızı", isActive = true }))
            .Content.ReadFromJsonAsync<VariantRow>())!;                                       // beden 1, hedef 2
        (await _client.DeleteAsync($"{Products}/{card.Id}/variants/{red.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PutAxisAsync(card.Id, "Örnek Etek", "renk", 1)).StatusCode.Should().Be(HttpStatusCode.OK);
        var again = await _client.PostAsJsonAsync($"{Products}/{card.Id}/variants", new { axis1Value = "Kırmızı", isActive = true });
        again.StatusCode.Should().Be(HttpStatusCode.Created, await again.Content.ReadAsStringAsync());
        using var scope = _factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().ProductTargetBarcodes.AsNoTracking().Where(t => t.ProductId == card.Id)
            .OrderBy(t => t.Barcode).Select(t => new { t.SellerAxisName, t.Barcode }).ToListAsync())
            .Should().Equal(new { SellerAxisName = "Renk", Barcode = BarcodeAllocator.Format(2) }, new { SellerAxisName = "renk", Barcode = BarcodeAllocator.Format(4) });
    }

    // Elle yazılan 10 haneli beden barkodu yineleme denetimini geçer; kaydından önce aynı numara başka kartın yeni
    // rengine verilir. Sayaç satırı denetimden ÖNCE okunduğu için elle değerli kayıt sayaçta çakışır, numara iki
    // tabloda doğmaz (tasarım §5.13). Sıra zorlanır, kaybeden hep dokunan taraftır: dokunuş silinse ya da denetimden
    // sonraya kaysa elle değerli kayıt geçer; yakalama otomatik yola daralsa 500 olur.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ElleOnHaneliBedenBarkodu_DenetimdenSonraHedefeVerilir_SayacMesgul(bool bulk)
    {
        var colored = await CreateAsync("Örnek Etek", withAxis: true);                      // Renk satıcı, numara almaz
        var sized = await CreateAsync("Örnek Elbise", withAxis: true, viewer: true);       // '' hedefi 1; sıradaki 2
        var contested = BarcodeAllocator.Format(2);

        Task<HttpResponseMessage> SendAsync(Guid productId, string axis1Value, string barcode)
        {
            var path = $"{Products}/{productId}/variants";
            var item = new { axis1Value, isActive = true, barcode };
            return bulk ? _client.PostAsJsonAsync($"{path}/bulk", new { items = new[] { item } })
                        : _client.PostAsJsonAsync(path, item);
        }

        var writes = new ConcurrentQueue<PendingWrite>();
        var checkedValue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.Probe.BeforeWrite = write => { writes.Enqueue(write); return Task.CompletedTask; };
        _factory.Probe.AfterRead = async command =>
        {
            // Elle değerin ürün barkodu denetimi: bu istekte o değerle ProductTargetBarcodes'a giden tek sorgu.
            if (!command.CommandText.Contains("[ProductTargetBarcodes]", StringComparison.Ordinal)
                || !command.Parameters.Cast<DbParameter>().Any(p => contested.Equals(p.Value)))
                return;
            _factory.Probe.AfterRead = null;
            checkedValue.SetResult();
            await release.Task.WaitAsync(Limit);
        };

        var manual = SendAsync(sized.Id, "S", contested);
        try
        {
            await checkedValue.Task.WaitAsync(Limit);
            // Denetim geçti, kayıt bekliyor: yeni renk sayaçtan sıradaki numarayı alır ve kaydedilir.
            var color = await SendAsync(colored.Id, "Siyah", $"EL-{Guid.NewGuid():N}"[..14]);
            color.StatusCode.Should().Be(bulk ? HttpStatusCode.OK : HttpStatusCode.Created, await color.Content.ReadAsStringAsync());
        }
        finally
        {
            _factory.Probe.AfterRead = null;
            release.TrySetResult();
        }

        var resp = await manual.WaitAsync(Limit);
        _factory.Probe.BeforeWrite = null;
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        (await resp.Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be("barcode-counter-busy");
        writes.Select(w => w.ProductId).Should().Equal(colored.Id, sized.Id);
        writes.Select(w => w.CounterState).Should().Equal(EntityState.Modified, EntityState.Modified);
        writes.Select(w => w.Next).Should().Equal(3, 2);                                     // elle değerli kayıt ayırmadı, dokundu
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.ProductTargetBarcodes.SingleAsync(t => t.ProductId == colored.Id)).Barcode.Should().Be(contested);
        (await db.ProductVariants.AnyAsync(v => v.ProductId == sized.Id)).Should().BeFalse();
        var all = (await db.ProductVariants.Where(v => v.LicenseId == _licenseId).Select(v => v.Barcode).ToListAsync())
            .Concat(await db.ProductTargetBarcodes.Where(t => t.LicenseId == _licenseId).Select(t => t.Barcode).ToListAsync()).ToList();
        all.Should().OnlyHaveUniqueItems().And.ContainSingle(b => b == contested);
        (await CounterAsync(db)).Next.Should().Be(3);
    }

    [Fact]
    public async Task HedefNumarasiVeElleBedenBarkodu_AyniAnda_IkiTablodaTekNumara()
    {
        var colored = await CreateAsync("Örnek Etek", withAxis: true);
        var sized = await CreateAsync("Örnek Elbise", withAxis: true, viewer: true);           // '' hedefi 1
        var size = (await (await _client.PostAsJsonAsync($"{Products}/{sized.Id}/variants", new { axis1Value = "S", isActive = true }))
            .Content.ReadFromJsonAsync<VariantRow>())!;                                         // 2; sayaçta sıradaki 3
        var contested = BarcodeAllocator.Format(3);
        var results = await RaceAsync(
            () => _client.PostAsJsonAsync($"{Products}/{colored.Id}/variants", new { axis1Value = "Siyah", isActive = true, barcode = $"EL-{Guid.NewGuid():N}"[..14] }),
            () => _client.PutAsJsonAsync($"{Products}/{sized.Id}/variants/{size.Id}", new { axis1Value = "S", isActive = true, barcode = contested }),
            (a, b) => (a.CounterState, b.CounterState).Should().Be((EntityState.Modified, EntityState.Modified)));
        results.Select(r => r.StatusCode).Should().ContainSingle(s => s == HttpStatusCode.Conflict)
            .And.Contain(s => s == HttpStatusCode.Created || s == HttpStatusCode.OK);
        (await results.Single(r => r.StatusCode == HttpStatusCode.Conflict).Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be("barcode-counter-busy");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var all = (await db.ProductVariants.Where(v => v.LicenseId == _licenseId).Select(v => v.Barcode).ToListAsync())
            .Concat(await db.ProductTargetBarcodes.Where(t => t.LicenseId == _licenseId).Select(t => t.Barcode).ToListAsync()).ToList();
        all.Should().OnlyHaveUniqueItems().And.ContainSingle(b => b == contested);
    }

    // Güncellemede elle yazılan 10 haneli beden barkodu yineleme denetimini geçer; kaydından önce aynı numara başka
    // kartın yeni rengine verilir. Sayaç satırı denetimden ÖNCE okunduğu için güncelleme sayaçta çakışır, numara iki
    // tabloda doğmaz (tasarım §5.13). Güncelleme numara ayırmaz (bedenin satıcı değeri aynı), sayaca tek yazımı
    // dokunuştur. Satıcı ekseni ikinci eksendeyken izleyici değeri de değişir: satıcı değeri yanlış eksenden okunsaydı
    // güncelleme numara ayırırdı. Dokunuş silinse ya da denetimden sonraya kaysa güncelleme geçer ve numara iki tabloda
    // kalır; yakalama ayırmaya daralsa hata 500 olur.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ElleOnHaneliBarkodGuncellemesi_DenetimdenSonraHedefeVerilir_SayacMesgul(bool sellerOnAxis2)
    {
        var colored = await CreateAsync("Örnek Etek", withAxis: true);                      // Renk satıcı, numara almaz
        Guid cardId;
        VariantRow size;
        if (sellerOnAxis2)
        {
            // Beden izleyici (1), Renk satıcı (2): kart numara almaz; beden 1, Siyah hedefi 2.
            var created = await _client.PostAsJsonAsync(Products, new
            {
                name = "Örnek Elbise", defaultPrice = 1m, axis1Name = "Beden", axis1Role = 2, axis2Name = "Renk", axis2Role = 1,
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created);
            cardId = (await created.Content.ReadFromJsonAsync<ProductRow>())!.Id;
            size = (await (await _client.PostAsJsonAsync($"{Products}/{cardId}/variants",
                new { axis1Value = "S", axis2Value = "Siyah", isActive = true })).Content.ReadFromJsonAsync<VariantRow>())!;
        }
        else
        {
            cardId = (await CreateAsync("Örnek Elbise", withAxis: true, viewer: true)).Id;    // '' hedefi 1
            size = (await (await _client.PostAsJsonAsync($"{Products}/{cardId}/variants",
                new { axis1Value = "S", isActive = true })).Content.ReadFromJsonAsync<VariantRow>())!;   // 2
        }
        var contested = BarcodeAllocator.Format(3);                                             // iki kurulumda da sayaçta sıradaki

        var writes = new ConcurrentQueue<PendingWrite>();
        var checkedValue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.Probe.BeforeWrite = write => { writes.Enqueue(write); return Task.CompletedTask; };
        _factory.Probe.AfterRead = async command =>
        {
            // Elle değerin ürün barkodu denetimi: bu istekte o değerle ProductTargetBarcodes'a giden tek sorgu.
            if (!command.CommandText.Contains("[ProductTargetBarcodes]", StringComparison.Ordinal)
                || !command.Parameters.Cast<DbParameter>().Any(p => contested.Equals(p.Value)))
                return;
            _factory.Probe.AfterRead = null;
            checkedValue.SetResult();
            await release.Task.WaitAsync(Limit);
        };

        var update = _client.PutAsJsonAsync($"{Products}/{cardId}/variants/{size.Id}", sellerOnAxis2
            ? new { axis1Value = "M", axis2Value = (string?)"Siyah", isActive = true, barcode = contested }
            : new { axis1Value = "S", axis2Value = (string?)null, isActive = true, barcode = contested });
        try
        {
            await checkedValue.Task.WaitAsync(Limit);
            // Denetim geçti, kayıt bekliyor: yeni renk sayaçtan sıradaki numarayı alır ve kaydedilir.
            var color = await _client.PostAsJsonAsync($"{Products}/{colored.Id}/variants",
                new { axis1Value = "Siyah", isActive = true, barcode = $"EL-{Guid.NewGuid():N}"[..14] });
            color.StatusCode.Should().Be(HttpStatusCode.Created, await color.Content.ReadAsStringAsync());
        }
        finally
        {
            _factory.Probe.AfterRead = null;
            release.TrySetResult();
        }

        var resp = await update.WaitAsync(Limit);
        _factory.Probe.BeforeWrite = null;
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        (await resp.Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be("barcode-counter-busy");
        writes.Select(w => w.ProductId).Should().Equal(colored.Id, cardId);
        writes.Select(w => w.CounterState).Should().Equal(EntityState.Modified, EntityState.Modified);
        writes.Select(w => w.Next).Should().Equal(4, 3);                                     // güncelleme ayırmadı, dokundu
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.ProductTargetBarcodes.SingleAsync(t => t.ProductId == colored.Id)).Barcode.Should().Be(contested);
        (await db.ProductTargetBarcodes.Where(t => t.ProductId == cardId).Select(t => t.Barcode).ToListAsync())
            .Should().Equal(BarcodeAllocator.Format(sellerOnAxis2 ? 2 : 1));
        (await db.ProductVariants.SingleAsync(v => v.Id == size.Id)).Barcode.Should().Be(size.Barcode);
        var all = (await db.ProductVariants.Where(v => v.LicenseId == _licenseId).Select(v => v.Barcode).ToListAsync())
            .Concat(await db.ProductTargetBarcodes.Where(t => t.LicenseId == _licenseId).Select(t => t.Barcode).ToListAsync()).ToList();
        all.Should().OnlyHaveUniqueItems().And.ContainSingle(b => b == contested);
        (await CounterAsync(db)).Next.Should().Be(4);
    }

    private sealed record VariantRow(Guid Id, string Barcode);
    private sealed record ProductRow(Guid Id, string Code, VariantRow[] Variants);

    private Task<BarcodeCounter> CounterAsync(LicenseDbContext db) =>
        db.BarcodeCounters.AsNoTracking().SingleAsync(c => c.LicenseId == _licenseId);

    /// <summary>Kart açar. <paramref name="withAxis"/>: tek eksen, satıcı "Renk" (rol 1); <paramref name="viewer"/> ise izleyici "Beden" (rol 2).</summary>
    private Task<HttpResponseMessage> PostAsync(string name, bool withAxis, bool viewer = false) =>
        _client.PostAsJsonAsync(Products, new
        {
            name, defaultPrice = 1m,
            axis1Name = withAxis ? (viewer ? "Beden" : "Renk") : null,
            axis1Role = withAxis ? (int?)(viewer ? 2 : 1) : null,
        });

    private async Task<ProductRow> CreateAsync(string name, bool withAxis = false, bool viewer = false)
    {
        var response = await PostAsync(name, withAxis, viewer);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<ProductRow>())!;
    }

    private Task<HttpResponseMessage> UpdateAsync(Guid id, string name) =>
        _client.PutAsJsonAsync($"{Products}/{id}", new { name, defaultPrice = 1m });

    /// <summary>Kart güncelleme: ad ve tek eksen (ad, rol); fiyat 1.</summary>
    private Task<HttpResponseMessage> PutAxisAsync(Guid id, string name, string axis1Name, int axis1Role) =>
        _client.PutAsJsonAsync($"{Products}/{id}", new { name, defaultPrice = 1m, axis1Name, axis1Role });

    private static async Task AssertRaceAsync(HttpResponseMessage[] results, HttpStatusCode success, string title)
    {
        results.Select(r => r.StatusCode).Should().BeEquivalentTo(new[] { success, HttpStatusCode.Conflict });
        var loser = results.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        (await loser.Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be(title);
    }

    private sealed record PendingWrite(int Session, Guid ProductId, string Code, EntityState? CounterState,
        long? OriginalNext, long? Next, byte[] RowVersion, string[] Barcodes);

    // İki bağlantı da okumaları ve tahsisi tamamlayıp ilk yazma komutuna gelmeden SQL'e geçmez.
    private async Task<HttpResponseMessage[]> RaceAsync(
        Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second,
        Action<PendingWrite, PendingWrite> check)
    {
        var firstReady = new TaskCompletionSource<PendingWrite>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource<PendingWrite>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signals = 0;
        _factory.Probe.BeforeWrite = async write =>
        {
            var ready = Interlocked.Increment(ref signals) == 1 ? firstReady : secondReady;
            ready.SetResult(write);
            await release.Task.WaitAsync(Limit);
        };

        var requests = Task.WhenAll(first(), second());
        try
        {
            var a = await firstReady.Task.WaitAsync(Limit);
            var b = await secondReady.Task.WaitAsync(Limit);
            output.WriteLine($"İlk yazma sinyali {signals}, SQL oturumları {a.Session} ve {b.Session}");
            signals.Should().Be(2);
            a.Session.Should().NotBe(b.Session);
            a.ProductId.Should().NotBe(b.ProductId);
            check(a, b);
        }
        finally
        {
            _factory.Probe.BeforeWrite = null;
            release.TrySetResult();
            await requests.WaitAsync(Limit);
        }
        return await requests;
    }

    private sealed class BarcodeFactory(string connection) : RelationalApiFactory(connection)
    {
        public WriteProbe Probe { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Probe);
    }

    private sealed class WriteProbe : DbCommandInterceptor
    {
        public Func<PendingWrite, Task>? BeforeWrite;

        /// <summary>Kayıt dışındaki bir sorgu SQL'de çalıştıktan sonra, sonucu okunmadan önce.</summary>
        public Func<DbCommand, Task>? AfterRead;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken ct = default)
        {
            if (eventData.CommandSource != CommandSource.SaveChanges && AfterRead is { } after)
                await after(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken ct = default)
        {
            if (eventData.CommandSource != CommandSource.SaveChanges || eventData.Context is not LicenseDbContext db)
                return result;

            db.Database.IsSqlServer().Should().BeTrue();
            if (BeforeWrite is not { } before) return result;
            var product = db.ChangeTracker.Entries<Product>()
                .SingleOrDefault(e => e.State is EntityState.Added or EntityState.Modified)?.Entity;
            if (product is null) return result;

            var counter = db.ChangeTracker.Entries<BarcodeCounter>().SingleOrDefault();
            var barcodes = db.ChangeTracker.Entries<ProductVariant>()
                .Where(e => e.State == EntityState.Added).Select(e => e.Entity.Barcode).ToArray();
            await before(new PendingWrite(((SqlConnection)command.Connection!).ServerProcessId,
                product.Id, product.Code, counter?.State, counter?.Property(c => c.Next).OriginalValue,
                counter?.Entity.Next, counter?.Entity.RowVersion ?? [], barcodes));
            return result;
        }
    }
}
