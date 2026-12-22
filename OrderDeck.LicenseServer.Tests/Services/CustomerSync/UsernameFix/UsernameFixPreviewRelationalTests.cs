using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltme önizlemesi gerçek SQL Server'da (spec 2026-12-22 §16-2, §18 "Önizleme ve ön koşul sorgularının EF
/// çevirisi"; plan Görev 4 dilim B): özne, ret kodları, hesap başına sayılar, sohbet siparişi, açık dosyalar, takma ad sahibi,
/// form eşleşmesi ve temsil satırı sorguları çevrilir; sürüm belirteci gerçek rowversion'dır. Kimlikler ve metinler üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixPreviewRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private RelationalApiFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixPreviewRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Kopyalı, gruplu, siparişli, dosyalı ve istekli tohum. T'nin grubunda canlı Y var; R'nin grubunda telefonsuz Z. T'nin
    /// kopyası C'nin siparişi ve bakiye hareketi T'nin sütununa sayılır. Y'nin açık isteği var (Y R'nin grubuna taşınır) ve T'nin
    /// yazımı daha önce başka bir hesaba bağlanmış: iki ret, gövde yine tam. R'nin ad soyadı boş: T'nin adı R'ye geçer, kartın
    /// adı seçimden bağımsızdır; R T'nin telefonunu alır ve temsil satırı olur.
    /// </summary>
    [Fact]
    public async Task Butun_onizleme_sorgulari_SQLe_cevrilir_ve_sayilar_dogrudur()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var (wrongGroup, realGroup) = ($"g-{Guid.NewGuid():N}", $"g-{Guid.NewGuid():N}");
        var wrongPhone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, wrongPhone, wrongGroup, shape: r =>
        {
            r.FullName = $"ad-{Guid.NewGuid():N}";
            r.Email = $"e{Guid.NewGuid():N}@example.com";
            r.Notes = $"not-{Guid.NewGuid():N}";
        });
        var moved = await kit.RowAsync(group: wrongGroup, platform: "youtube");
        var copy = await kit.RowAsync(shape: r => r.MergedIntoId = wrong.Id);
        var real = await kit.RowAsync(realName, group: realGroup, shape: r => r.Email = $"e{Guid.NewGuid():N}@example.com");
        await kit.RowAsync(group: realGroup, platform: "tiktok");

        var chat = await kit.OrderAsync(wrong);
        var offBroadcast = await kit.OrderAsync(wrong, await kit.SessionAsync(DateOnly.FromDateTime(DateTime.UtcNow)));
        var cancelled = await kit.OrderAsync(wrong, shape: o => o.CancelledAt = DateTimeOffset.UtcNow);
        await kit.FileAsync(wrong, ShipmentStatus.Pending, chat, cancelled);
        await kit.OrderAsync(copy);
        await kit.BalanceTransactionAsync(copy, 10m);
        await kit.BalanceTransactionAsync(wrong, 110.50m);
        await kit.BalanceAsync(wrong, 120.50m);
        await kit.ReturnAsync(wrong, offBroadcast);
        await kit.ShopperLinkAsync(wrong);
        await kit.IbanMemoryAsync(wrong);
        await kit.PaymentAsync(wrong);
        await kit.WaConversationAsync(wrong);
        await kit.FileAsync(real, ShipmentStatus.Held, await kit.OrderAsync(real));
        await kit.OrderAsync(real);

        await kit.OpenRequestAsync(moved);
        var earlierReal = await kit.RowAsync();
        var earlierWrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = earlierReal.Id);
        await kit.AliasAsync(earlierWrong, earlierReal.Id);
        await kit.FormAsync(wrongPhone, f => f.InstagramUsername = wrongName);
        await kit.FormAsync(NewPhone(wrongPhone), f => f.InstagramUsername = wrongName);

        var preview = await kit.PreviewAsync(wrong, real);

        preview.Eligible.Should().BeFalse();
        preview.Reasons.Should().Equal("alias-exists", "person-key-change-open-request");
        preview.AliasOwner.Should().Be(new UsernameFixAccountDto(Hex(earlierReal), earlierReal.Username));
        preview.Wrong.Should().BeEquivalentTo(new
        {
            CustomerId = Hex(wrong), Handle = wrongName, OrderCount = 4, LiveOrderCount = 3, ShipmentFileCount = 1,
            OpenShipmentFileCount = 1, OpenFileLabelCount = 1, Balance = 120.50m, ReturnBatchCount = 1,
            PendingExchangeCount = 1, PhoneMasked = "*** ** " + wrongPhone[^2..],
        }, "kopyanın siparişi T'nin sayısına girer; iptal edilmiş sipariş canlı ve etiket sayılmaz");
        preview.Real.Should().BeEquivalentTo(new
        {
            CustomerId = Hex(real), Handle = realName, OrderCount = 2, LiveOrderCount = 2, ShipmentFileCount = 1,
            OpenShipmentFileCount = 1, OpenFileLabelCount = 1, Balance = 0m, ReturnBatchCount = 0, PendingExchangeCount = 0,
        });
        preview.Moves.Should().Be(new UsernameFixMovesDto(
            Orders: 4, Shipments: 1, Balance: 1, BalanceTransactions: 2, ReturnBatches: 1, PendingExchanges: 1,
            ShopperLinks: 1, IbanMemories: 1, Payments: 1, WaConversations: 1));
        preview.DirectionWarning.Should().BeTrue("T'nin 3 canlı siparişi R'nin 2'sinden çok");
        preview.WrongHasChatOrders.Should().BeTrue();
        preview.OpenShipmentFilesAfter.Should().Be(2);
        preview.Conflicts.Select(c => c.Unit).Should().Equal("email");
        preview.GroupChanges.Should().Equal(new UsernameFixAccountDto(Hex(moved), moved.Username));
        preview.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(Hex(real), realName, wrong.FullName));
        preview.TitleChanges.Should().BeTrue("kartın tanıtıcısı T'ninkinden R'ninkine geçer");
        preview.LostNotes.Should().BeTrue();
        preview.OtherPhoneForms.Should().Be(1);
    }

    /// <summary>
    /// Sürüm belirteci (spec §16-2) satırın ChangeSeq rowversion'ının 8 baytıdır, base64; satır yazılınca değişir, öbür satırınki
    /// değişmez.
    /// </summary>
    [Fact]
    public async Task Surum_belirteci_ChangeSeqin_base64udur_ve_yazimda_degisir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);

        var first = await kit.PreviewAsync(wrong, real);

        first.WrongVersion.Should().Be(await RowVersionAsync(wrong));
        first.RealVersion.Should().Be(await RowVersionAsync(real)).And.NotBe(first.WrongVersion);

        await kit.UpdateAsync(real, r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var second = await kit.PreviewAsync(wrong, real);

        second.RealVersion.Should().NotBe(first.RealVersion).And.Be(await RowVersionAsync(real));
        second.WrongVersion.Should().Be(first.WrongVersion);
    }

    /// <summary>Satırın rowversion'ı veritabanından ham baytlarıyla, base64.</summary>
    private Task<string> RowVersionAsync(WpfCustomerProjection row) =>
        _kit.Sales.ReadDbAsync(async db => Convert.ToBase64String((await db.Database
                .SqlQuery<byte[]>($"SELECT [ChangeSeq] AS [Value] FROM [WpfCustomerProjections] WHERE [Id] = {row.Id}")
                .ToListAsync())
            .Single()));
}
