using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OrderDeck.App.Services;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Shell;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.App;

public class MainShellCatalogRefreshTests
{
    private CatalogProductPullItem[] _products = [];
    private CatalogSyncService _sync = null!;

    private MainShellTestHarness.Harness Build(IDrawerService? drawers = null,
        string? databasePath = null, Action? beforeLabelConnection = null) =>
        MainShellTestHarness.Build(drawers, licensed: false, databasePath: databasePath,
            beforeLabelConnection: beforeLabelConnection, catalogSync: (repo, photos) =>
        {
            var licenseKey = $"lisans-{Guid.NewGuid():N}";
            var provider = new Mock<ICurrentLicenseProvider>();
            provider.SetupGet(p => p.CurrentLicenseKey).Returns(licenseKey);
            provider.Setup(p => p.GetLicenseSelection()).Returns((licenseKey, 1L));
            var licenses = JsonSerializer.Serialize(new[] { new { id = Guid.NewGuid(), licenseKey } });
            var http = new HttpClient(new FakeHttpMessageHandler(request =>
            {
                var uri = request.RequestUri!;
                if (uri.AbsolutePath == "/api/v1/me/licenses")
                    return FakeHttpMessageHandler.Json(200, licenses);
                if (uri.AbsolutePath.EndsWith("/catalog/products"))
                    return FakeHttpMessageHandler.Json(200,
                        uri.Query.Contains("after=") ? "[]" : JsonSerializer.Serialize(_products));
                if (uri.AbsolutePath.EndsWith("/catalog/categories"))
                    return FakeHttpMessageHandler.Json(200, "[]");
                return FakeHttpMessageHandler.Empty(404);
            })) { BaseAddress = new Uri("https://test.local") };
            return _sync = new CatalogSyncService(
                new LicenseApiClient(http, new LicenseTokenStore()), repo, photos,
                Mock.Of<IHttpClientFactory>(f => f.CreateClient(CatalogSyncService.PhotoClientName) == http),
                provider.Object,
                NullLogger<CatalogSyncService>.Instance);
        });

    private async Task Pull(params CatalogProductPullItem[] products)
    {
        _products = products;
        (await _sync.SyncOnceAsync(CancellationToken.None)).Should().Be(products.Length);
    }

    private static CatalogProductPullItem Product(decimal price = 0m, string code = "A12") =>
        new(Guid.NewGuid(), null, $"SK-{Guid.NewGuid():N}", "Elbise", "ELBISE", price, null,
            "Renk", 1, "Beden", 2, DateTimeOffset.UtcNow, null, null,
            [new(Guid.NewGuid(), "Siyah", "M", null, true), new(Guid.NewGuid(), "Siyah", "L", null, true)],
            [new("Siyah", code, code, DateTimeOffset.UtcNow)]);

    private static ChatMessageViewModel Comment(string text = "A12 M") =>
        MainShellTestHarness.ChatVm($"izleyici-{Guid.NewGuid():N}", text);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KodSilinipBaskaHedefeDonunce_FiyatOnerisiYeniSatisOlmaz(bool harfHarf)
    {
        using var h = Build();
        var a = Product(150);
        var b = Product();
        await Pull(a);
        h.Vm.ActiveCode = "A12";
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.ActivePriceText = "180";
        h.Vm.CodePriceQuestion.Should().NotBeNull();

        h.Vm.ActiveCode = "";
        await Pull(b);
        if (harfHarf)
        {
            h.Vm.ActiveCode = "A";
            h.Vm.ActiveCode = "A1";
        }
        h.Vm.ActiveCode = "A12";
        await h.Vm.AddChatToQueueAsync(Comment());

        using var check = h.Db.Open();
        check.Query<decimal>("SELECT Price FROM Label").Should().Equal(150m);
        h.Vm.ActivePriceText.Should().Be("0");
        h.Vm.ZeroPricePrompt.Should().NotBeNull();
        await h.Vm.ConfirmZeroPriceCommand.ExecuteAsync(null);
        check.Query<decimal>("SELECT Price FROM Label ORDER BY rowid").Should().Equal(150m, 0m);
        h.Vm.PrintQueue.Last().Label.ProductId.Should().Be(b.Id.ToString("N"));
    }

    [Fact]
    public async Task FiyatsizBaskaKodaGecince_UyarilanElleGirilenTutarOnaysizYazilmaz()
    {
        using var h = Build();
        await Pull(Product(100), Product(0, "B12"));
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "180";
        h.Vm.ActiveCode = "B12";
        h.Vm.IsPriceCarriedOver.Should().BeTrue();

        var message = Comment("B12 M");
        await h.Vm.AddChatToQueueAsync(message);

        using var check = h.Db.Open();
        check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label").Should().Be(0);
        h.Vm.ActivePriceText.Should().Be("0");
        h.Vm.ActivePriceText = "120";
        await h.Vm.AddChatToQueueAsync(message);
        check.Query<decimal>("SELECT Price FROM Label").Should().Equal(120m);
    }

    [Fact]
    public async Task YazmaYetkisiGidipGelince_FiyatOnerisiDuser_YayinFiyatiylaDevamEder()
    {
        using var h = Build();
        await Pull(Product(100));
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "150";
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.ActivePriceText = "180";
        h.Vm.CodePriceQuestion.Should().NotBeNull();

        h.Vm.IsLicenseWritable = false;
        h.Vm.IsLicenseWritable = true;
        h.Vm.ConfirmCodePriceCommand.Execute(null);
        await h.Vm.AddChatToQueueAsync(Comment());

        using var check = h.Db.Open();
        check.Query<decimal>("SELECT Price FROM Label ORDER BY rowid").Should().Equal(150m, 150m);
        h.Vm.CodePriceQuestion.Should().BeNull();
        h.Vm.ActivePriceText.Should().Be("150");
        h.Vm.PriceSourceText.Should().Be("bu yayındaki fiyatı");
    }

    [Fact]
    public async Task YeniYayinIlkKezYazimdaFarkEdilirse_EskiFiyatlaYazmaz()
    {
        using var h = Build();
        await Pull(Product(100));
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "150";
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.ActivePriceText = "180";
        h.Vm.CodePriceQuestion.Should().NotBeNull();
        h.Sessions.End(h.Sessions.GetActive()!.Id);
        h.Sessions.Start("Yeni yayın", ["instagram"]);

        var message = Comment();
        await h.Vm.AddChatToQueueAsync(message);
        using var check = h.Db.Open();
        check.Query<decimal>("SELECT Price FROM Label").Should().Equal(150m);
        h.Vm.ActivePriceText.Should().Be("100");
        h.Vm.CodePriceQuestion.Should().BeNull();
        await h.Vm.AddChatToQueueAsync(message);
        check.Query<decimal>("SELECT Price FROM Label ORDER BY rowid").Should().Equal(150m, 100m);
    }

    [Fact]
    public async Task YazimBaslarkenFiyatSahibiDegisirse_EskiTutarKaydedilmez()
    {
        Action? next = null;
        using var h = Build(beforeLabelConnection: () => Interlocked.Exchange(ref next, null)?.Invoke());
        await Pull(Product(100), Product(200, "B12"));
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "180";
        next = () => h.Vm.ActiveCode = "B12";

        await h.Vm.AddChatToQueueAsync(Comment());

        using var check = h.Db.Open();
        check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label").Should().Be(0);
        h.Vm.PrintQueue.Should().BeEmpty();
        h.Vm.ActivePriceText.Should().Be("200");
        await h.Vm.AddChatToQueueAsync(Comment("B12 M"));
        check.Query<decimal>("SELECT Price FROM Label").Should().Equal(200m);
    }

    [Fact]
    public async Task SaticiEksenindeEtkinVaryantYoksa_UrunDuzeyindekiYayinFiyatiKorunur()
    {
        using var h = Build();
        var a = Product(100) with { Axis2Name = null, Axis2Role = null, Variants = [] };
        await Pull(a, Product(200, "B12"));
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "150";
        await h.Vm.AddChatToQueueAsync(Comment("A12"));
        var first = h.Vm.PrintQueue.Single().Label;
        first.ProductId.Should().Be(a.Id.ToString("N"));
        first.ProductVariantId.Should().BeNull();

        h.Vm.ActiveCode = "B12";
        h.Vm.ActiveCode = "A12";
        await h.Vm.AddChatToQueueAsync(Comment("A12"));

        using var check = h.Db.Open();
        check.Query<decimal>("SELECT Price FROM Label ORDER BY rowid").Should().Equal(150m, 150m);
        h.Vm.ActivePriceText.Should().Be("150");
        await Pull(a with { Variants = [new(Guid.NewGuid(), "Siyah", null, null, true)] });
        h.Vm.ActivePriceText.Should().Be("100", "artık kod tek bir varyanta çözülüyor");
    }

    [Fact]
    public void DispatcherBeklerkenAyniKodDuzenlenirse_KatalogFiyatiSonrakiEtiketeGecer()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var h = Build();
            var a = Product(100);
            Pull(a).GetAwaiter().GetResult();
            h.Vm.ActiveCode = "A12";
            h.Vm.ActivePriceText.Should().Be("100");
            Task.Run(() => Pull(a with { DefaultPrice = 200 }))
                .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            h.Vm.ProductCard.CatalogPriceText.Should().Contain("100");
            h.Vm.ActiveCode = "A12 ";
            ThemeTestHost.Pump();

            h.Vm.ProductCard.CatalogPriceText.Should().Contain("200");
            h.Vm.AddChatToQueueAsync(Comment()).GetAwaiter().GetResult();
            using var check = h.Db.Open();
            check.Query<decimal>("SELECT Price FROM Label").Should().Equal(200m);
            h.Vm.ActivePriceText.Should().Be("200");
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public async Task AyniKoddaVaryantKimligiDegisirse_EskiElleGirilenFiyatKullanilmaz()
    {
        using var h = Build();
        var a = Product(100);
        await Pull(a);
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "180";
        var replacement = a.Variants[0] with { Id = Guid.NewGuid() };
        await Pull(a with { Variants = [replacement, a.Variants[1]] });
        await h.Vm.AddChatToQueueAsync(Comment());
        var label = h.Vm.PrintQueue.Single().Label;
        label.ProductVariantId.Should().Be(replacement.Id.ToString("N"));
        label.Price.Should().Be(100m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wal_KoddanBarkodaGecenSifirOnayi_GuncelKodDegisirseYazmaz(bool geriDon)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        try
        {
            Action? next = null;
            using var h = Build(databasePath: path, beforeLabelConnection: () => Interlocked.Exchange(ref next, null)?.Invoke());
            using var check = h.Db.Open();
            check.QuerySingle<string>("PRAGMA journal_mode").Should().Be("wal");
            var a = Product();
            var barcode = Guid.NewGuid().ToString("N");
            a.Variants[0] = a.Variants[0] with { Barcode = barcode };
            await Pull(a);
            h.Vm.ActiveCode = "A12";
            await h.Vm.AddChatToQueueAsync(Comment());
            h.Vm.ActiveCode = barcode;
            h.Vm.ProductCard.Code.Should().Be("A12");
            h.Vm.ZeroPricePrompt.Should().NotBeNull();

            // Doğrudan A12 hâlâ geçerli. Yalnız barkodun seçtiği güncel kod değişiyor.
            var b = a with { BroadcastCodes = [new("Siyah", "B12", "B12", DateTimeOffset.UtcNow), .. a.BroadcastCodes] };
            next = () =>
            {
                Task.Run(() => Pull(b)).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                check.Query<string>("SELECT Code FROM CatalogBroadcastCode ORDER BY SortOrder").Should().Equal("B12", "A12");
                if (geriDon) Task.Run(() => Pull(a)).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            };
            await h.Vm.ConfirmZeroPriceCommand.ExecuteAsync(null);

            next.Should().BeNull("katalog yazma bağlantısı açılırken değişti");
            check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label").Should().Be(0);
            h.Vm.PrintQueue.Should().BeEmpty();
            h.Dialogs.Shown.Should().Contain(d => d.Message.Contains("yazılmadı"));
            var code = geriDon ? "A12" : "B12";
            h.Vm.ProductCard.Code.Should().Be(code);
            await h.Vm.AddChatToQueueAsync(Comment($"{code} M"));
            h.Vm.ZeroPricePrompt.Should().NotBeNull();
            await h.Vm.ConfirmZeroPriceCommand.ExecuteAsync(null);
            check.QuerySingle<string>("SELECT Code FROM Label").Should().Be(code);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wal_SonKontrolleYazimArasindaVaryantDegisirse_EtiketVeFiyatYazilmaz(bool correction)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        try
        {
            Action? next = null;
            using var h = Build(databasePath: path, beforeLabelConnection: () => Interlocked.Exchange(ref next, null)?.Invoke());
            using var check = h.Db.Open();
            check.QuerySingle<string>("PRAGMA journal_mode").Should().Be("wal");
            var a = Product(150);
            await Pull(a);
            h.Vm.ActiveCode = "A12";
            if (correction)
            {
                await h.Vm.AddChatToQueueAsync(Comment());
                h.Vm.ActivePriceText = "180";
                h.Vm.CodePriceQuestion.Should().NotBeNull();
            }

            // Son kullanıcı denetimi geçti. Etiket işlemi bağlantısını açmadan diğer bağlantı commit eder.
            var replacement = a.Variants[0] with { Id = Guid.NewGuid() };
            next = () => Task.Run(() => Pull(a with { Variants = [replacement, a.Variants[1]] }))
                .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (correction) h.Vm.ConfirmCodePriceCommand.Execute(null);
            else await h.Vm.AddChatToQueueAsync(Comment());

            check.ExecuteScalar<int>("SELECT COUNT(*) FROM CatalogVariant WHERE Id=@id",
                new { id = replacement.Id.ToString("N") }).Should().Be(1);
            check.Query<decimal>("SELECT Price FROM Label").Should().Equal(correction ? new[] { 150m } : Array.Empty<decimal>());
            h.Vm.PrintQueue.Should().HaveCount(correction ? 1 : 0);
            h.Vm.CodePriceQuestion.Should().BeNull();
            h.Vm.ProductCard.Variants[0].VariantId.Should().Be(replacement.Id.ToString("N"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CokluSecim_IlkKuyrukBildirimindenOnceTumEtiketlerKayitli()
    {
        var picker = new Picker();
        using var h = Build(picker);
        var a = Product(100);
        await Pull(a);
        h.Vm.ActiveCode = "A12";
        var add = h.Vm.AddChatToQueueAsync(Comment("A12 M L"));
        using var check = h.Db.Open();
        string[]? atChange = null;
        h.Vm.PrintQueue.CollectionChanged += (_, _) =>
        {
            if (atChange is not null) return;
            atChange = check.Query<string>("SELECT Id FROM Label ORDER BY rowid").ToArray();
            Pull(Product(200)).GetAwaiter().GetResult();
        };
        picker.Result.SetResult(true);
        await add;

        atChange.Should().HaveCount(2);
        check.Query<string>("SELECT Id FROM Label ORDER BY rowid").Should().Equal(atChange!);
        check.Query<string>("SELECT ProductVariantId FROM Label ORDER BY rowid")
            .Should().Equal(a.Variants.Select(v => v.Id.ToString("N")));
        h.Vm.PrintQueue.Select(row => row.Id).Should().Equal(atChange!);
    }

    [Fact]
    public async Task CokluSecim_IkinciEklemeHatasinda_IlkEtiketVeKuyrukDaBos()
    {
        var picker = new Picker();
        using var h = Build(picker);
        await Pull(Product(100));
        h.Vm.ActiveCode = "A12";
        using var check = h.Db.Open();
        check.Execute("""
            CREATE TRIGGER FailSecond BEFORE INSERT ON Label WHEN EXISTS (SELECT 1 FROM Label)
            BEGIN SELECT RAISE(ABORT, 'ikinci satır'); END;
            """);
        var add = h.Vm.AddChatToQueueAsync(Comment("A12 M L"));
        picker.Result.SetResult(true);
        await add;

        check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label").Should().Be(0);
        h.Vm.PrintQueue.Should().BeEmpty();
        h.Vm.ActiveVariantPicker.Should().BeNull();
        h.Dialogs.Shown.Should().Contain(d => d.Message.Contains("yazılmadı"));
    }

    [Theory]
    [InlineData("orta")]
    [InlineData("XL")]
    public async Task SifirSorusu_YorumunEslesmesiDegisirse_EskiOnaylaYazmaz(string value)
    {
        using var h = Build();
        var product = Product();
        await Pull(product);
        h.Vm.ActiveCode = "A12";
        var comment = Comment($"A12 {value}");
        await h.Vm.AddChatToQueueAsync(comment);
        h.Vm.ZeroPricePrompt.Should().NotBeNull();
        var added = product.Variants[0] with { Axis2Value = value, Id = Guid.NewGuid() };
        await Pull(product with { Variants = [.. product.Variants, added] });
        await h.Vm.ConfirmZeroPriceCommand.ExecuteAsync(null);

        h.Vm.PrintQueue.Should().BeEmpty();
        h.Vm.ZeroPriceDropped.Should().Contain(comment.Display);
        await h.Vm.AddChatToQueueAsync(comment);
        h.Vm.ZeroPricePrompt.Should().NotBeNull();
        await h.Vm.ConfirmZeroPriceCommand.ExecuteAsync(null);
        h.Vm.PrintQueue.Single().Label.ProductVariantId.Should().Be(added.Id.ToString("N"));
    }

    [Theory]
    [InlineData("ürün")]
    [InlineData("varyant")]
    [InlineData("fiyat")]
    [InlineData("eşleşme")]
    [InlineData("başka kod")]
    public void DispatcherBeklerkenIkiKayit_YalnizDegisenHedefinSecimiDuser(string change)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var picker = new Picker();
            using var h = Build(picker);
            var a = Product(100);
            Pull(a).GetAwaiter().GetResult();
            h.Vm.ActiveCode = "A12";
            var add = h.Vm.AddChatToQueueAsync(Comment(change == "eşleşme" ? "A12 XL" : "A12"));
            h.Vm.ActiveVariantPicker!.Items[0].IsChecked = true;
            var refreshes = 0;
            h.Vm.ProductCard.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ProductCardViewModel.HasProduct)) refreshes++;
            };
            Task.Run(async () =>
            {
                switch (change)
                {
                    case "ürün": await Pull(Product(200)); break;
                    case "varyant": await Pull(a with { Variants = [a.Variants[0] with { Id = Guid.NewGuid() }, a.Variants[1]] }); break;
                    case "fiyat": await Pull(a with { DefaultPrice = 200 }); break;
                    case "eşleşme":
                        var xl = a.Variants[0] with { Axis2Value = "XL", Id = Guid.NewGuid() };
                        await Pull(a with { Variants = [.. a.Variants, xl] });
                        break;
                    default: await Pull(a, Product(200, "B12")); break;
                }
                await Pull(a);
            }).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            refreshes.Should().Be(0);
            picker.Result.SetResult(true);
            ThemeTestHost.Pump();
            add.IsCompletedSuccessfully.Should().BeTrue();
            using var check = h.Db.Open();
            check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label").Should().Be(change == "başka kod" ? 1 : 0);
            refreshes.Should().Be(1);
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public async Task SonKontroldenSonraYayinDegisirse_EskiOturumaYazmaz()
    {
        Action? next = null;
        using var h = Build(beforeLabelConnection: () => Interlocked.Exchange(ref next, null)?.Invoke());
        await Pull(Product(150));
        h.Vm.ActiveCode = "A12";
        next = () =>
        {
            h.Sessions.End(h.Sessions.GetActive()!.Id);
            h.Sessions.Start("Yeni yayın", ["instagram"]);
        };
        await h.Vm.AddChatToQueueAsync(Comment());
        using var check = h.Db.Open();
        check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label").Should().Be(0);
        h.Vm.PrintQueue.Should().BeEmpty();
    }

    [Fact]
    public async Task SecicideYazmaYetkisiGidipGelirse_EskiOnayYazmaz()
    {
        var picker = new Picker();
        using var h = Build(picker);
        await Pull(Product(100));
        h.Vm.ActiveCode = "A12";
        var add = h.Vm.AddChatToQueueAsync(Comment("A12"));
        h.Vm.ActiveVariantPicker!.Items[0].IsChecked = true;
        h.Vm.IsLicenseWritable = false;
        h.Vm.IsLicenseWritable = true;
        picker.Result.SetResult(true);
        await add;
        using var check = h.Db.Open();
        check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label").Should().Be(0);
        h.Vm.ActiveVariantPicker.Should().BeNull();
        await h.Vm.AddChatToQueueAsync(Comment());
        check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label").Should().Be(1);
    }

    [Fact]
    public async Task FiyatSorusu_KargodakiYeniUrunYerine_DuzeltilecekEskiEtiketinTutariniGosterir()
    {
        using var h = Build();
        var a = Product(150);
        var b = Product(200);
        await Pull(b);
        var session = h.Sessions.GetActive()!.Id;
        var old = h.Labels.Add(session, Comment().Message, 150, "A12", productId: a.Id.ToString("N"));
        var current = h.Labels.Add(session, Comment().Message, 200, "A12", productId: b.Id.ToString("N"),
            productVariantId: b.Variants[0].Id.ToString("N"));
        h.Labels.MarkPrintedAndRecord([current.Id]);
        var labels = new LabelRepository(h.Db);
        var shipments = new OrderDeck.Core.Sales.ShipmentService(new ShipmentRepository(h.Db), labels, new CustomerRepository(h.Db), LocalShipping.Off());
        var file = shipments.GetOrCreateOpenShipment(current.CustomerId);
        shipments.AttachLabels(file.Id, [current.Id]);
        shipments.ApplyDecision(file.Id, OrderDeck.Core.Sales.ShipmentDecision.ShipNow);

        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText.Should().Be("200");
        h.Vm.ActivePriceText = "180";
        h.Vm.CodePriceQuestion.Should().Contain("1 etiketi 150,00 TL").And.Contain("180,00 TL").And.NotContain("200,00 TL");
        h.Vm.ActivePriceText = "150";
        h.Vm.CodePriceQuestion.Should().BeNull();
        h.Vm.ActivePriceText = "180";
        h.Vm.ConfirmCodePriceCommand.Execute(null);
        labels.GetById(old.Id)!.Price.Should().Be(180m);
        labels.GetById(current.Id)!.Price.Should().Be(200m);
    }

    [Fact]
    public async Task FiyatSorusu_SorudanSonraEklenenGrubuEskiOnaylaDegistirmez()
    {
        using var h = Build();
        await Pull(Product(150));
        h.Vm.ActiveCode = "A12";
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.ActivePriceText = "180";
        h.Vm.CodePriceQuestion.Should().Contain("150,00 TL");
        h.Labels.Add(h.Sessions.GetActive()!.Id, Comment().Message, 160, "A12");
        h.Vm.ConfirmCodePriceCommand.Execute(null);
        using var check = h.Db.Open();
        check.Query<decimal>("SELECT Price FROM Label ORDER BY rowid").Should().Equal(150m, 160m);
        h.Vm.CodePriceQuestion.Should().Contain("160,00 TL");
    }

    [Fact]
    public async Task FiyatSorusu_KatalogFiyatiDegisince_KapanirVeYenidenOnayIster()
    {
        using var h = Build();
        var product = Product(150);
        await Pull(product);
        h.Vm.ActiveCode = "A12";
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.ActivePriceText = "180";
        h.Vm.CodePriceQuestion.Should().NotBeNull();
        await Pull(product with { DefaultPrice = 200 });
        h.Vm.CodePriceQuestion.Should().BeNull();
        h.Vm.ActivePriceText.Should().Be("150");
        h.Vm.PriceError.Should().Contain("yeniden");
        h.Vm.ConfirmCodePriceCommand.Execute(null);
        using var check = h.Db.Open();
        check.ExecuteScalar<decimal>("SELECT Price FROM Label").Should().Be(150m);
        h.Vm.ActivePriceText = "180";
        h.Vm.CodePriceQuestion.Should().Contain("150,00 TL");
        h.Vm.PriceError.Should().BeNull();
    }

    [Fact]
    public async Task YayinFiyatiOkunamazsa_KatalogFiyatiniGecerliGostermez_YenilemedeToparlanir()
    {
        using var h = Build();
        var a = Product(100);
        await Pull(a);
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "150";
        await h.Vm.AddChatToQueueAsync(Comment());
        await Pull();
        using var check = h.Db.Open();
        check.Execute("ALTER TABLE Label RENAME COLUMN IsFreeSale TO Unavailable");
        await Pull(a);
        check.Execute("ALTER TABLE Label RENAME COLUMN Unavailable TO IsFreeSale");

        h.Vm.PriceError.Should().Contain("okunamadı");
        h.Vm.PriceSourceText.Should().BeNull();
        h.Vm.ActivePriceText.Should().BeEmpty();
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.PrintQueue.Should().ContainSingle();
        await Pull(a);
        h.Vm.ActivePriceText.Should().Be("150");
        h.Vm.PriceError.Should().BeNull();
    }

    [Fact]
    public async Task BosKatalogdanSonraAyniHedefGelince_YayinFiyatiSonrakiEtiketeGecer()
    {
        using var h = Build();
        var a = Product(100);
        await Pull(a);
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "150";
        await h.Vm.AddChatToQueueAsync(Comment());
        await Pull();
        h.Vm.ProductCard.IsUnknown.Should().BeTrue();
        await Pull(a);
        h.Vm.ActivePriceText.Should().Be("150");
        await h.Vm.AddChatToQueueAsync(Comment());
        using var check = h.Db.Open();
        check.Query<decimal>("SELECT Price FROM Label").Should().Equal(150m, 150m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YayinaDevam_SerbestSatisiAyirir_EskiSurumEtiketiniKorur(bool legacy)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        try
        {
            string session;
            using (var h = Build(databasePath: path))
            {
                session = h.Sessions.GetActive()!.Id;
                h.Vm.ActiveCode = "A12";
                h.Vm.ActivePriceText = "80";
                await h.Vm.AddChatToQueueAsync(Comment());
                await h.Vm.AddChatToQueueAsync(Comment());
                if (legacy) h.Labels.Add(session, Comment().Message, 90, "A12");
                await Pull(Product(100));
            }

            using var resumed = Build(databasePath: path);
            resumed.Sessions.GetActive()!.Id.Should().Be(session);
            resumed.Vm.ActiveCode = "A12";
            resumed.Vm.ActivePriceText.Should().Be(legacy ? "90" : "100");
            using var check = resumed.Db.Open();
            check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label WHERE ProductId IS NULL AND ProductVariantId IS NULL")
                .Should().Be(legacy ? 3 : 2);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void KarttaYenilemeIkiDurumdaDaVar_StokUyarisiYalnizBilinmeyenKodda()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var h = Build();
            h.Vm.ActiveCode = "A12";
            var view = new ProductCard { DataContext = h.Vm };
            const string warning = "Bu satış stoktan düşmeyecek";

            void CheckCard(bool unknown)
            {
                view.Measure(new Size(320, 640));
                view.Arrange(new Rect(0, 0, 320, 640));
                ThemeTestHost.Pump();
                view.UpdateLayout();
                var elements = Visible(view).ToList();
                elements.OfType<TextBlock>().Any(t => t.Text.Contains(warning)).Should().Be(unknown);
                var refresh = elements.OfType<Button>().Single(b => Equals(b.Content, "Kataloğu şimdi yenile"));
                refresh.Command.Should().BeSameAs(h.Vm.RefreshCatalogCommand);
            }

            CheckCard(true);
            _products = [Product(100)];
            h.Vm.RefreshCatalogCommand.Execute(null);
            ThemeTestHost.Pump();
            CheckCard(false);
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void UrunBarkoduKodsuzOkutulur_KodGelinceKartKendiligindenAcilir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var h = Build();
            var numara = 7702.ToString("D10");
            var a = Product(150, "A12") with { Name = "Örnek Elbise", ProductBarcodes = [new("Siyah", numara)] };
            a.Variants[0] = a.Variants[0] with { Barcode = 7703.ToString("D10") };
            _products = [a with { BroadcastCodes = [] }];
            h.Vm.RefreshCatalogCommand.Execute(null);
            ThemeTestHost.Pump();
            h.Vm.ActiveCode = numara;
            h.Vm.ProductCard.HasProduct.Should().BeFalse();
            h.Vm.ProductCard.UnknownTitle.Should().Be($"{numara}: Siyah için yayın kodu yok");

            _products = [a];
            h.Vm.RefreshCatalogCommand.Execute(null);
            ThemeTestHost.Pump();

            h.Vm.ActiveCode.Should().Be(numara, "operatör yeniden okutmadı");
            h.Vm.ProductCard.Code.Should().Be("A12");
            var print = new BarcodeLabelViewModel();
            print.Load(h.Vm.ProductCard.Resolution);
            print.Rows.Should().HaveCount(2);
            print.Rows[0].Should().BeEquivalentTo(new { Barcode = numara, Display = "Ürün etiketi · Siyah", IsSelected = true, BroadcastCode = "A12" });
            print.Rows[1].IsSelected.Should().BeFalse();
        });
        Assert.True(error is null, error);
    }

    private static IEnumerable<DependencyObject> Visible(DependencyObject root)
    {
        if (root is UIElement { Visibility: not Visibility.Visible }) yield break;
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Visible(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    [Fact]
    public void ArkaPlanCekmesi_DispatcherdaGuncelBarkodunKodunuSuzgeciVeSayaciYeniler()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var h = Build();
            var vm = h.Vm;
            var barcode = Guid.NewGuid().ToString("N");
            var b = Product(200, "B12");
            b.Variants[0] = b.Variants[0] with { Barcode = barcode };
            var comment = Comment("B12 M");
            vm.ChatMessages.Add(comment);
            vm.ChatMessages.Add(Comment());
            vm.OnlyActiveCode = true;
            h.Labels.Add(h.Sessions.GetActive()!.Id, comment.Message, 200m, "B12", productId: b.Id.ToString("N"));
            vm.ActiveCode = "A12";
            Task.Run(() => Pull(Product(100), b)).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            vm.ProductCard.IsUnknown.Should().BeTrue("bildirim UI kuyruğunda");
            vm.ActiveCode = barcode;
            ThemeTestHost.Pump();
            vm.ProductCard.Code.Should().Be("B12");
            vm.ProductOrderCount.Should().Be(1);
            vm.ChatView.Cast<ChatMessageViewModel>().Should().Equal(comment);

            b.BroadcastCodes[0] = b.BroadcastCodes[0] with { Code = "C12", CodeNormalized = "C12" };
            Task.Run(() => Pull(b)).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            ThemeTestHost.Pump();
            vm.ActiveCode.Should().Be(barcode);
            vm.ProductCard.Code.Should().Be("C12");
            vm.ProductOrderCount.Should().Be(0);
            vm.ChatView.Cast<ChatMessageViewModel>().Should().BeEmpty();
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public async Task AyniKod_KatalogGelinceSonrakiEtiketBaglanir()
    {
        using var h = Build();
        var vm = h.Vm;
        vm.ActiveCode = " a12 ";
        vm.ActivePriceText = "80";
        vm.ProductCard.IsUnknown.Should().BeTrue();
        await vm.AddChatToQueueAsync(Comment());
        var first = vm.PrintQueue.Single().Label;
        var product = Product(100);

        await Pull(product);

        vm.ActiveCode.Should().Be(" a12 ");
        vm.ProductCard.HasProduct.Should().BeTrue();
        vm.ProductCard.Variants.Should().HaveCount(2);
        vm.ActivePriceText.Should().Be("100");
        await vm.AddChatToQueueAsync(Comment());
        var repo = new LabelRepository(h.Db);
        repo.GetById(first.Id)!.ProductId.Should().BeNull();
        var next = repo.GetById(vm.PrintQueue[1].Label.Id)!;
        next.ProductId.Should().Be(product.Id.ToString("N"));
        next.ProductVariantId.Should().Be(product.Variants[0].Id.ToString("N"));
        next.Price.Should().Be(100m);
        vm.ProductCard.Variants[0].Quantity.Should().Be(-1);

        product.Variants[1] = product.Variants[1] with { IsActive = false };
        await Pull(product);
        vm.ProductCard.Variants.Should().ContainSingle().Which.VariantId.Should().Be(next.ProductVariantId);
        _products = [];
        await vm.RefreshCatalogCommand.ExecuteAsync(null);
        vm.ProductCard.IsUnknown.Should().BeTrue();
        vm.ProductCard.Variants.Should().BeEmpty();
    }

    [Theory]
    [InlineData("bilinmeyen", false)]
    [InlineData("ürün", false)]
    [InlineData("varyant", false)]
    [InlineData("bilinmeyen", true)]
    [InlineData("ürün", true)]
    [InlineData("varyant", true)]
    public async Task AyniHamKod_YeniHedef_EskiSifirOnayiGecmez(string change, bool alreadyConfirmed)
    {
        using var h = Build();
        var vm = h.Vm;
        var before = Product();
        if (change != "bilinmeyen") await Pull(before);
        vm.ActiveCode = "A12";
        var comment = Comment();
        await vm.AddChatToQueueAsync(comment);
        vm.ZeroPricePrompt.Should().NotBeNull();
        if (alreadyConfirmed) await vm.ConfirmZeroPriceCommand.ExecuteAsync(null);
        var expected = alreadyConfirmed ? 1 : 0;
        vm.PrintQueue.Should().HaveCount(expected);
        var after = change == "varyant"
            ? before with { Variants = [before.Variants[0] with { Id = Guid.NewGuid() }, before.Variants[1]] }
            : Product();

        await Pull(after);
        await vm.ConfirmZeroPriceCommand.ExecuteAsync(null);
        await vm.AddChatToQueueAsync(Comment());

        vm.PrintQueue.Should().HaveCount(expected, "önceki onay yeni hedefe taşınmamalı");
        vm.ZeroPricePrompt.Should().NotBeNull();
        if (!alreadyConfirmed) vm.ZeroPriceDropped.Should().Contain(comment.Display);
        await vm.ConfirmZeroPriceCommand.ExecuteAsync(null);
        vm.PrintQueue.Last().Label.ProductId.Should().Be(after.Id.ToString("N"));
        vm.PrintQueue.Last().Label.ProductVariantId.Should().Be(after.Variants[0].Id.ToString("N"));
    }

    [Fact]
    public async Task SerbestSatistanSonraKodBaglaninca_GeriDonusteEskiFiyatGelmez()
    {
        using var h = Build();
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "80";
        await h.Vm.AddChatToQueueAsync(Comment());
        await Pull(Product(100));
        h.Vm.ActiveCode = "";
        h.Vm.ActiveCode = "A12";

        h.Vm.ActivePriceText.Should().Be("100");
        h.Vm.ActivePriceText = "120";
        h.Vm.CodePriceQuestion.Should().BeNull("serbest etiket yeni ürünün etiketi sayılmamalı");
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.PrintQueue.Select(l => l.Price).Should().Equal(80m, 120m);
    }

    [Fact]
    public async Task KodBaskaUruneGecti_EskiFiyatSorusuKapanir_YeniFiyatGosterilir()
    {
        using var h = Build();
        await Pull(Product(150));
        h.Vm.ActiveCode = "A12";
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.ActivePriceText = "120";
        h.Vm.CodePriceQuestion.Should().NotBeNull();

        await Pull(Product(200));
        h.Vm.ConfirmCodePriceCommand.Execute(null);

        h.Vm.CodePriceQuestion.Should().BeNull();
        h.Vm.PrintQueue.Single().Price.Should().Be(150m);
        h.Vm.ActivePriceText.Should().Be("200");
        h.Vm.PriceSourceText.Should().Be("katalog fiyatı");
        h.Vm.ActiveCode = "";
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText.Should().Be("200", "eski ürünün etiketi bu kodun yeni fiyatı olamaz");
    }

    [Fact]
    public async Task YeniUrunFiyatsiz_EskiUrununFiyatiniKullanmaz()
    {
        using var h = Build();
        await Pull(Product(150));
        h.Vm.ActiveCode = "A12";
        await h.Vm.AddChatToQueueAsync(Comment());

        await Pull(Product());
        await h.Vm.AddChatToQueueAsync(Comment());

        h.Vm.PrintQueue.Should().ContainSingle();
        h.Vm.ZeroPricePrompt.Should().NotBeNull();
        h.Vm.ActivePriceText.Should().Be("0");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task AyniHedef_KatalogdanDolanFiyatYenilenir(int initialPrice)
    {
        using var h = Build();
        var product = Product(initialPrice);
        await Pull(product);
        h.Vm.ActiveCode = "A12";
        await Pull(product with { DefaultPrice = 200 });

        h.Vm.ActivePriceText.Should().Be("200");
        h.Vm.PriceSourceText.Should().Be("katalog fiyatı");
    }

    [Fact]
    public async Task SifirSorusu_YeniYayindaYanitlanamaz()
    {
        using var h = Build();
        await Pull(Product());
        h.Vm.ActiveCode = "A12";
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Sessions.End(h.Sessions.GetActive()!.Id);
        h.Sessions.Start("Yeni yayın", ["instagram"]);

        await h.Vm.ConfirmZeroPriceCommand.ExecuteAsync(null);
        await h.Vm.AddChatToQueueAsync(Comment());

        h.Vm.PrintQueue.Should().BeEmpty();
        h.Vm.ZeroPricePrompt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false, "120")]
    [InlineData(true, "150")]
    public async Task AyniHedef_ElleGirilenVeyaYayindakiFiyatKorunur(bool sold, string price)
    {
        using var h = Build();
        var product = Product(100);
        await Pull(product);
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = price;
        if (sold) await h.Vm.AddChatToQueueAsync(Comment());

        await Pull(product with { DefaultPrice = 200, Name = "Yeni ad" });

        h.Vm.ProductCard.Name.Should().Be("Yeni ad");
        h.Vm.ProductCard.CatalogPriceText.Should().Contain("200");
        h.Vm.ActivePriceText.Should().Be(price);
        h.Vm.PriceSourceText.Should().Be(sold ? "bu yayındaki fiyatı" : null);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(0, true)]
    public async Task BeyazMPasiflesince_SiyahKodunElleGirilenFiyatiKorunur(int catalogPrice, bool secondAxis)
    {
        using var h = Build();
        var a = Product(catalogPrice);
        a.Variants.Insert(0, new(Guid.NewGuid(), "Beyaz", "M", null, true));
        if (secondAxis)
            a = a with
            {
                Axis1Name = "Beden", Axis1Role = 2, Axis2Name = "Renk", Axis2Role = 1,
                Variants = a.Variants.Select(v => v with { Axis1Value = v.Axis2Value, Axis2Value = v.Axis1Value }).ToList()
            };
        await Pull(a);
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "180";
        a.Variants[0] = a.Variants[0] with { IsActive = false };
        await Pull(a);
        await h.Vm.AddChatToQueueAsync(Comment());

        using var check = h.Db.Open();
        check.Query<decimal>("SELECT Price FROM Label").Should().Equal(180m);
        h.Vm.PrintQueue.Single().Label.ProductVariantId.Should().Be(a.Variants[1].Id.ToString("N"));
        h.Vm.ActivePriceText = "190";
        a.Variants[1] = a.Variants[1] with { Id = Guid.NewGuid() };
        await Pull(a);
        h.Vm.ActivePriceText.Should().Be(catalogPrice.ToString());
        h.Vm.CodePriceQuestion.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeyazMPasiflesince_SiyahKodunSifirOnayiKorunur(bool confirmed)
    {
        using var h = Build();
        var a = Product();
        a.Variants.Insert(0, new(Guid.NewGuid(), "Beyaz", "M", null, true));
        await Pull(a);
        h.Vm.ActiveCode = "A12";
        await h.Vm.AddChatToQueueAsync(Comment());
        if (confirmed) await h.Vm.ConfirmZeroPriceCommand.ExecuteAsync(null);

        a.Variants[0] = a.Variants[0] with { IsActive = false };
        await Pull(a);
        if (!confirmed) await h.Vm.ConfirmZeroPriceCommand.ExecuteAsync(null);
        await h.Vm.AddChatToQueueAsync(Comment());

        using var check = h.Db.Open();
        check.Query<decimal>("SELECT Price FROM Label").Should().Equal(0m, 0m);
        h.Vm.ZeroPricePrompt.Should().BeNull();
        a.Variants[2] = a.Variants[2] with { IsActive = false };
        await Pull(a);
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.ZeroPricePrompt.Should().NotBeNull("siyah kodun seçenekleri değişti");
        check.ExecuteScalar<int>("SELECT COUNT(*) FROM Label").Should().Be(2);
    }

    [Theory]
    [InlineData("varyant")]
    [InlineData("kod")]
    public async Task BeyazSatiriOneEklenince_SiyahBarkodunSifirOnayiKorunur(string row)
    {
        using var h = Build();
        var a = Product();
        var barcode = Guid.NewGuid().ToString("N");
        a.Variants[0] = a.Variants[0] with { Barcode = barcode };
        a.BroadcastCodes[0] = a.BroadcastCodes[0] with { SellerAxisValue = "SİYAH" };
        await Pull(a);
        h.Vm.ActiveCode = barcode;
        await h.Vm.AddChatToQueueAsync(Comment());
        h.Vm.ZeroPricePrompt.Should().NotBeNull();

        if (row == "varyant") a.Variants.Insert(0, new(Guid.NewGuid(), "Beyaz", "M", null, true));
        else a.BroadcastCodes.Insert(0, new("Beyaz", "B12", "B12", DateTimeOffset.UtcNow));
        await Pull(a);
        await h.Vm.ConfirmZeroPriceCommand.ExecuteAsync(null);

        h.Vm.PrintQueue.Should().ContainSingle().Which.Label.Code.Should().Be("A12");
    }

    private sealed class Picker : IDrawerService
    {
        public TaskCompletionSource<bool> Result { get; } = new();
        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent) => Result.Task;
        public bool CloseTop() => false;
    }

    [Fact]
    public async Task SecimSurerken_UrunDegisipGeriGelseDe_EskiOnayGecersiz()
    {
        var picker = new Picker();
        using var h = Build(picker);
        var a = Product(100);
        await Pull(a);
        h.Vm.ActiveCode = "A12";
        var add = h.Vm.AddChatToQueueAsync(Comment("A12"));
        h.Vm.ActiveVariantPicker!.Items[0].IsChecked = true;
        await Pull(Product(200));
        await Pull(a);
        picker.Result.SetResult(true);
        await add;

        h.Vm.PrintQueue.Should().BeEmpty();
        h.Vm.ProductCard.Resolution!.Product.Id.Should().Be(a.Id.ToString("N"));
    }

    [Fact]
    public async Task SecilmeyenBedenPasiflesirse_AcikSecimGecerliKalir()
    {
        var picker = new Picker();
        using var h = Build(picker);
        var a = Product(100);
        await Pull(a);
        h.Vm.ActiveCode = "A12";
        h.Vm.ActivePriceText = "120";
        await h.Vm.AddChatToQueueAsync(Comment("A12 L"));
        var add = h.Vm.AddChatToQueueAsync(Comment("A12"));
        h.Vm.ActiveVariantPicker!.Items[0].IsChecked = true;
        a.Variants[1] = a.Variants[1] with { IsActive = false };
        await Pull(a);
        picker.Result.SetResult(true);
        await add;

        h.Vm.PrintQueue.Should().HaveCount(2, "önceki satışın bedeni bu seçimin parçası değil");
        var label = h.Vm.PrintQueue[1].Label;
        label.ProductVariantId.Should().Be(a.Variants[0].Id.ToString("N"));
        label.Price.Should().Be(120m);
        h.Vm.ProductCard.Variants.Should().ContainSingle();
    }

    [Fact]
    public void SecimOnayi_DispatcherdakiBildirimiGecerse_EskiKimligiYazmaz_TekKezYeniler()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var picker = new Picker();
            using var h = Build(picker);
            var vm = h.Vm;
            var a = Product(100);
            _products = [a];
            vm.RefreshCatalogCommand.Execute(null);
            vm.ActiveCode = "A12";
            var add = vm.AddChatToQueueAsync(Comment("A12"));
            vm.ActiveVariantPicker!.Items[0].IsChecked = true;
            var refreshes = 0;
            vm.ProductCard.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ProductCardViewModel.HasProduct)) refreshes++;
            };

            var replacement = a.Variants[0] with { Id = Guid.NewGuid() };
            a.Variants[0] = replacement;
            Task.Run(() => Pull(a)).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            refreshes.Should().Be(0);
            picker.Result.SetResult(true);
            ThemeTestHost.Pump();

            add.IsCompletedSuccessfully.Should().BeTrue();
            vm.PrintQueue.Should().BeEmpty();
            refreshes.Should().Be(1);
            vm.ProductCard.Variants[0].VariantId.Should().Be(replacement.Id.ToString("N"));
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public async Task SeciciAcikken_IkinciBedenPasiflesirse_IlkSatirDaYazilmaz_KartBirKezYenilenir()
    {
        var picker = new Picker();
        using var h = Build(picker);
        var vm = h.Vm;
        var product = Product(100);
        await Pull(product);
        vm.ActiveCode = "A12";
        var refreshes = 0;
        vm.ProductCard.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProductCardViewModel.HasProduct)) refreshes++;
        };
        var add = vm.AddChatToQueueAsync(Comment("A12 M L"));
        vm.ActiveVariantPicker!.SelectedValues.Should().Equal("M", "L");

        await Pull(product with { Name = "Ara ad" });
        product.Variants[1] = product.Variants[1] with { IsActive = false };
        await Pull(product with { Name = "Son ad" });
        refreshes.Should().Be(0);
        picker.Result.SetResult(true);
        await add;

        vm.PrintQueue.Should().BeEmpty();
        h.Dialogs.Shown.Should().Contain(s => s.Severity == DialogSeverity.Warning && s.Message.Contains("yazılmadı"));
        refreshes.Should().Be(1);
        vm.ProductCard.Name.Should().Be("Son ad");
        vm.ProductCard.Variants.Should().ContainSingle();
    }

    [Fact]
    public async Task SifirOnayi_IlkYazimdanSonraKodDegisirse_SiradakiniAtlar()
    {
        using var h = Build();
        var a = Product();
        await Pull(a, Product(200, "B12"));
        var vm = h.Vm;
        vm.ActiveCode = "A12";
        await vm.AddChatToQueueAsync(Comment());
        var second = Comment();
        await vm.AddChatToQueueAsync(second);
        vm.PrintQueue.CollectionChanged += (_, _) => vm.ActiveCode = "B12";

        await vm.ConfirmZeroPriceCommand.ExecuteAsync(null);

        vm.PrintQueue.Should().ContainSingle().Which.Label.ProductId.Should().Be(a.Id.ToString("N"));
        vm.ZeroPriceDropped.Should().Contain(second.Display);
        vm.ProductCard.Code.Should().Be("B12");
        vm.ActivePriceText.Should().Be("200");
        vm.PriceSourceText.Should().Be("katalog fiyatı");
    }

    [Fact]
    public async Task SifirOnayi_IlkSecimdeHedefDegisirse_SiradakiYorumDaYazilmaz()
    {
        var picker = new Picker();
        using var h = Build(picker);
        await Pull(Product());
        var vm = h.Vm;
        vm.ActiveCode = "A12";
        await vm.AddChatToQueueAsync(Comment("A12"));
        var second = Comment();
        await vm.AddChatToQueueAsync(second);
        var confirm = vm.ConfirmZeroPriceCommand.ExecuteAsync(null);
        vm.ActiveVariantPicker!.Items[0].IsChecked = true;

        await Pull(Product(200));
        picker.Result.SetResult(true);
        await confirm;

        vm.PrintQueue.Should().BeEmpty();
        vm.ZeroPriceDropped.Should().Contain(second.Display);
        vm.ActivePriceText.Should().Be("200");
    }

    [Fact]
    public async Task SecimSurerkenB12yeGecis_EskiSecimYazilmaz_B12AcikKalir()
    {
        var picker = new Picker();
        using var h = Build(picker);
        var a = Product(100);
        var b = Product(200, "B12");
        await Pull(a, b);
        h.Vm.ActiveCode = "A12";
        var add = h.Vm.AddChatToQueueAsync(Comment("A12"));
        h.Vm.ActiveVariantPicker!.Items[0].IsChecked = true;
        await Pull(a, b);
        h.Vm.ActiveCode = "B12";
        picker.Result.SetResult(true);
        await add;

        h.Vm.PrintQueue.Should().BeEmpty();
        h.Vm.ProductCard.Code.Should().Be("B12");
        h.Vm.ProductCard.Resolution!.Product.Id.Should().Be(b.Id.ToString("N"));
        h.Vm.ActivePriceText.Should().Be("200");
    }
}
