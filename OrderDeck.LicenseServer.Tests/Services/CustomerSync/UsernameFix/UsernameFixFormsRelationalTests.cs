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
/// akış sayfa başına sabit sayıda sorgu atar, sayfadaki gönderim sayısı onu büyütmez. Kaldır ile alınışın yarışı okuma
/// kancasıyla sıralı kurulur. Davranışın ayrıntısı <see cref="UsernameFixFormsTests"/>'te. Takma ad yolları anahtar
/// kapalıyken sınanır. Kimlikler ve metinler üretilir.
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
    /// Dört çift: olağan çift, R'si sonradan başka bir kayda (S) birleşmiş çift (akış güncel asıl kaydı birleşimle çözer),
    /// düzleşmemiş bir zincirin çifti (R → S → U; ad zincirin ucundan, baş kaydın adını okuyan yol) ve kiracının ikinci
    /// lisansındaki çift (alınış kiracının her lisansının takma adına bakar). Alınış SQL'de listeye ekler ve çakışmayı
    /// işaretler, ikinci lisansın takma adında da. Akış iki sayfada okunur: küçük sayfa ve listeli gönderimleri artmış büyük
    /// sayfa; ikisinde de gönderimler tek sorguda, yeniden yazımlar tek sorguda okunur ve isteğin bütün okumaları eşittir:
    /// zincirin çözümü de satır başına değil sayfa başınadır.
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
        var chained = await FixedAsync(kit, NewPhone(realPhone, merged.Real.Phone, survivorPhone));
        var endPhone = NewPhone(realPhone, merged.Real.Phone, survivorPhone, chained.Real.Phone);
        var middle = await kit.RowAsync($"ornek_m{Guid.NewGuid():N}");
        var end = await kit.RowAsync($"ornek_u{Guid.NewGuid():N}", endPhone);
        await kit.UpdateAsync(middle, r => r.MergedIntoId = end.Id);
        await kit.UpdateAsync(chained.Real, r => r.MergedIntoId = middle.Id);
        var second = await kit.SecondLicenseAsync();
        var secondPhone = NewPhone(realPhone, survivorPhone, endPhone);
        var elsewhere = await FixedAsync(second, secondPhone);

        var listedNow = await SubmitAsync(_factory, kit, realPhone, instagram: pair.Wrong.Username);
        var conflict = await SubmitAsync(_factory, kit, NewPhone(realPhone), instagram: pair.Wrong.Username);
        var viaSurvivor = await SubmitAsync(_factory, kit, survivorPhone, instagram: merged.Wrong.Username);
        var viaChain = await SubmitAsync(_factory, kit, endPhone, instagram: chained.Wrong.Username);
        var inSecond = await SubmitAsync(_factory, kit, secondPhone, instagram: elsewhere.Wrong.Username);
        var conflictInSecond = await SubmitAsync(_factory, kit, NewPhone(secondPhone), instagram: elsewhere.Wrong.Username);

        (await ListedAsync(kit, pair.RecordId)).Should().Equal(listedNow.Id);
        (await ListedAsync(kit, merged.RecordId)).Should().Equal(viaSurvivor.Id);
        (await ListedAsync(kit, chained.RecordId)).Should().Equal(new[] { viaChain.Id },
            "alınış zincirin ucunun (U) telefonuyla listeler");
        (await ListedAsync(kit, elsewhere.RecordId)).Should().Equal(inSecond.Id);
        var alias = await AliasRowAsync(kit, pair.Alias.Id);
        (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(Mark(conflict));
        var secondAlias = await AliasRowAsync(kit, elsewhere.Alias.Id);
        (secondAlias.ConflictSeenAt, secondAlias.ConflictSubmissionId).Should().Be(Mark(conflictInSecond),
            "alınış ikinci lisansın takma adına da bakar: farklı telefonlu gönderim L2'nin takma adını işaretler");

        await SettleAsync(kit, listedNow.Id, conflict.Id, viaSurvivor.Id, viaChain.Id, inSecond.Id, conflictInSecond.Id);
        var small = await CountedFlowAsync();

        var more = new List<Guid>();
        for (var i = 0; i < 3; i++)
            more.Add((await SettledFormAsync(kit, realPhone, f => f.InstagramUsername = pair.Wrong.Username)).Id);
        var moreMerged = await SettledFormAsync(kit, survivorPhone, f => f.InstagramUsername = merged.Wrong.Username);
        var moreChained = new List<Guid>();
        for (var i = 0; i < 2; i++)
            moreChained.Add((await SettledFormAsync(kit, endPhone, f => f.InstagramUsername = chained.Wrong.Username)).Id);
        await ListAsync(kit, pair.RecordId, more.ToArray());
        await ListAsync(kit, merged.RecordId, moreMerged.Id);
        await ListAsync(kit, chained.RecordId, moreChained.ToArray());
        var large = await CountedFlowAsync();

        small.Flow.Should().HaveCount(6);
        large.Flow.Should().HaveCount(12);
        (large.PageReads, large.RewriteReads).Should().Be((small.PageReads, small.RewriteReads),
            "akışın sorgu sayısı sayfadaki gönderim sayısıyla büyümez");
        (large.PageReads, large.RewriteReads).Should().Be((1, 1), "gönderimler ve yeniden yazımlar birer sorguda okunur");
        large.AllReads.Should().Be(small.AllReads,
            "isteğin bütün okumaları (kimlik doğrulama dahil) sayfayla büyümez: başka bir tabloya giden satır başı sorgu da yakalanır");

        var names = large.Flow.ToDictionary(i => i.Id, i => i.InstagramUsername);
        names[listedNow.Id].Should().Be(pair.Real.Username);
        more.Select(id => names[id]).Should().AllBe(pair.Real.Username);
        names[viaSurvivor.Id].Should().Be(survivor.Username, "R S'ye birleşti: ad güncel asıl kayıttan");
        names[moreMerged.Id].Should().Be(survivor.Username);
        moreChained.Append(viaChain.Id).Select(id => names[id]).Should().AllBe(end.Username,
            "düzleşmemiş zincirde (R → S → U) ad zincirin ucundan");
        names[inSecond.Id].Should().Be(elsewhere.Real.Username);
        names[conflict.Id].Should().Be(pair.Wrong.Username);
    }

    /// <summary>
    /// Kaldır ile alınış yarışı: alınış takma adı etkin okuduktan sonra, çakışma işaretini yüklemeden hemen önce Kaldır
    /// işlenir (okuma kancası; yarış zamanlamaya değil sıraya dayanır). İşaret yüklemesi Kaldır'ı yeniden denetler:
    /// kaldırılmış takma ada işaret yazılmaz (spec §9 #7: Kaldır'dan sonra alınan gönderim işaret almaz), gönderim yine
    /// kaydedilir. Kalan pencere yükleme ile kayıt arasıdır.
    /// </summary>
    [Fact]
    public async Task Isaretten_hemen_once_Kaldir_islenirse_takma_ad_isaret_almaz()
    {
        var kit = _kit;
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var removedBeforeMark = false;
        _factory.Queries.Arm(
            when: t => t.Contains("FROM [CustomerUsernameAliases]", StringComparison.Ordinal)
                && t.Contains("[ConflictSeenAt]", StringComparison.Ordinal),
            before: async () =>
            {
                await kit.RemoveAliasAsync(pair.Alias.Id);
                removedBeforeMark = true;
            });

        var other = await SubmitAsync(_factory, kit, NewPhone(realPhone), instagram: pair.Wrong.Username);
        _factory.Queries.Disarm();

        removedBeforeMark.Should().BeTrue("kanca Kaldır'ı alınışın işaret yüklemesinin önünde işledi");
        var alias = await AliasRowAsync(kit, pair.Alias.Id);
        alias.RemovedAt.Should().NotBeNull();
        (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(NoMark,
            "Kaldır'dan sonra yüklenen takma ad işaret almaz");
        (await kit.Sales.ReadDbAsync(db => db.IntakeFormSubmissions.AsNoTracking().AnyAsync(s => s.Id == other.Id)))
            .Should().BeTrue("gönderim yine kaydedilir");
    }

    /// <summary>Akışı okur; okuma süresince atılan, gönderim tablosundan okuyan ve yeniden yazım listesinden okuyan
    /// komutları ve bütün okuma komutlarını sayar.</summary>
    private async Task<(List<FlowItem> Flow, int PageReads, int RewriteReads, int AllReads)> CountedFlowAsync()
    {
        _factory.Commands.Start();
        var flow = await FlowAsync(_kit);
        var texts = _factory.Commands.Stop();
        return (flow,
            texts.Count(t => t.Contains("FROM [IntakeFormSubmissions]", StringComparison.Ordinal)),
            texts.Count(t => t.Contains("[CustomerUsernameFixSubmissions]", StringComparison.Ordinal)),
            texts.Count);
    }

    /// <summary><see cref="RelationalApiFactory"/> + okuma komutlarının metnini kaydeden kanca ve sıralı okuma kancası
    /// (<see cref="ReadQueryHook"/>).</summary>
    private sealed class CountingRelationalApiFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public CommandLog Commands { get; } = new();

        public ReadQueryHook Queries { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) =>
            opt.AddInterceptors(Commands, Queries);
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
