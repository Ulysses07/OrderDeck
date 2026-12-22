using System.Collections.Concurrent;
using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixFormsSeed;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin form yolları gerçek SQL Server'da (spec 2026-12-22 §9 #6–#7, §20 "gönderim listesinin kuruluş
/// sorgusu"; plan Görev 11): alınışın takma ad, düzeltme kaydı ve liste sorguları ile akışın yeniden yazım okuması çevrilir;
/// akış sayfa başına sabit sayıda sorgu atar, sayfadaki gönderim sayısı onu büyütmez. Davranışın ayrıntısı
/// <see cref="UsernameFixFormsTests"/>'te. Takma ad yolları anahtar kapalıyken sınanır. Kimlikler ve metinler üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixFormsRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private CountingRelationalApiFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixFormsRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new CountingRelationalApiFactory(await _sql.CreateDatabaseAsync());
        _factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("form yolları kapatma anahtarından bağımsızdır; testler anahtar kapalıyken koşar");
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Üç çift: olağan çift, R'si sonradan başka bir kayda (S) birleşmiş çift (akış güncel asıl kaydı birleşimle çözer) ve
    /// kiracının ikinci lisansındaki çift (alınış kiracının her lisansının takma adına bakar). Alınış SQL'de listeye ekler
    /// ve çakışmayı işaretler. Akış iki sayfada okunur: küçük sayfa ve listeli gönderimleri artmış büyük sayfa; ikisinde de
    /// gönderimler tek sorguda, yeniden yazımlar tek sorguda okunur.
    /// </summary>
    [Fact]
    public async Task Akis_ve_alinis_sorgulari_SQLe_cevrilir_sayfa_basina_sabit_sorgu()
    {
        var kit = _kit;
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var merged = await FixedAsync(kit, NewPhone(realPhone));
        var survivorPhone = NewPhone(realPhone, merged.Real.Phone);
        var survivor = await kit.RowAsync($"ornek_s{Guid.NewGuid():N}", survivorPhone);
        await kit.UpdateAsync(merged.Real, r => r.MergedIntoId = survivor.Id);
        await kit.UpdateAsync(merged.Wrong, r => r.MergedIntoId = survivor.Id);
        var second = await kit.SecondLicenseAsync();
        var secondPhone = NewPhone(realPhone, survivorPhone);
        var elsewhere = await FixedAsync(second, secondPhone);

        var listedNow = await SubmitAsync(_factory, kit, realPhone, instagram: pair.Wrong.Username);
        var conflict = await SubmitAsync(_factory, kit, NewPhone(realPhone), instagram: pair.Wrong.Username);
        var viaSurvivor = await SubmitAsync(_factory, kit, survivorPhone, instagram: merged.Wrong.Username);
        var inSecond = await SubmitAsync(_factory, kit, secondPhone, instagram: elsewhere.Wrong.Username);

        (await ListedAsync(kit, pair.RecordId)).Should().Equal(listedNow.Id);
        (await ListedAsync(kit, merged.RecordId)).Should().Equal(viaSurvivor.Id);
        (await ListedAsync(kit, elsewhere.RecordId)).Should().Equal(inSecond.Id);
        var alias = await AliasRowAsync(kit, pair.Alias.Id);
        (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(Mark(conflict));

        await SettleAsync(kit, listedNow.Id, conflict.Id, viaSurvivor.Id, inSecond.Id);
        var small = await CountedFlowAsync();

        var more = new List<Guid>();
        for (var i = 0; i < 3; i++)
            more.Add((await SettledFormAsync(kit, realPhone, f => f.InstagramUsername = pair.Wrong.Username)).Id);
        var moreMerged = await SettledFormAsync(kit, survivorPhone, f => f.InstagramUsername = merged.Wrong.Username);
        await ListAsync(kit, pair.RecordId, more.ToArray());
        await ListAsync(kit, merged.RecordId, moreMerged.Id);
        var large = await CountedFlowAsync();

        small.Flow.Should().HaveCount(4);
        large.Flow.Should().HaveCount(8);
        (large.PageReads, large.RewriteReads).Should().Be((small.PageReads, small.RewriteReads),
            "akışın sorgu sayısı sayfadaki gönderim sayısıyla büyümez");
        (large.PageReads, large.RewriteReads).Should().Be((1, 1), "gönderimler ve yeniden yazımlar birer sorguda okunur");

        var names = large.Flow.ToDictionary(i => i.Id, i => i.InstagramUsername);
        names[listedNow.Id].Should().Be(pair.Real.Username);
        more.Select(id => names[id]).Should().AllBe(pair.Real.Username);
        names[viaSurvivor.Id].Should().Be(survivor.Username, "R S'ye birleşti: ad güncel asıl kayıttan");
        names[moreMerged.Id].Should().Be(survivor.Username);
        names[inSecond.Id].Should().Be(elsewhere.Real.Username);
        names[conflict.Id].Should().Be(pair.Wrong.Username);
    }

    /// <summary>Akışı okur; okuma süresince atılan, gönderim tablosundan okuyan ve yeniden yazım listesinden okuyan
    /// komutları sayar.</summary>
    private async Task<(List<FlowItem> Flow, int PageReads, int RewriteReads)> CountedFlowAsync()
    {
        _factory.Commands.Start();
        var flow = await FlowAsync(_kit);
        var texts = _factory.Commands.Stop();
        return (flow,
            texts.Count(t => t.Contains("FROM [IntakeFormSubmissions]", StringComparison.Ordinal)),
            texts.Count(t => t.Contains("[CustomerUsernameFixSubmissions]", StringComparison.Ordinal)));
    }

    /// <summary><see cref="RelationalApiFactory"/> + okuma komutlarının metnini kaydeden kanca.</summary>
    private sealed class CountingRelationalApiFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public CommandLog Commands { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Commands);
    }

    /// <summary>Kayıt açıkken atılan okuma komutlarının metni.</summary>
    private sealed class CommandLog : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _texts = new();
        private volatile bool _recording;

        public void Start()
        {
            _texts.Clear();
            _recording = true;
        }

        public IReadOnlyList<string> Stop()
        {
            _recording = false;
            return _texts.ToList();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Note(command);
            return result;
        }

        private void Note(DbCommand command)
        {
            if (_recording) _texts.Enqueue(command.CommandText);
        }
    }
}
