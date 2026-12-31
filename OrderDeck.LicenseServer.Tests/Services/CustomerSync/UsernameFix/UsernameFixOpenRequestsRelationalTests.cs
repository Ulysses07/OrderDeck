using System.Collections.Concurrent;
using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.PaymentRequestTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin açık ödeme isteği soruları (<see cref="UsernameFixOpenRequests"/>; spec 2026-12-22 §6
/// <c>open-payment-request</c> ve <c>person-key-change-open-request</c>, §8; plan Görev 3), gerçek SQL Server'da. Açık istek beklenti
/// okuyucusunun tanımıdır (<see cref="PersonExpectations.OpenRecordIds"/>): canlı kira ya da kalanı olan (veya bilinmeyen),
/// siparişleri kargoya bağlanmamış, süresi geçmemiş istek. Kişi sorusu satırın kişisinin (grubunun) bütün açık isteklerine, satır
/// sorusu yalnız satırın ve kopyalarının üye olduğu açık isteklere bakar. Servisler DI'dan çözülür; kimlikler üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixOpenRequestsRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private CountingFactory _factory = null!;
    private Kit _kit = null!;

    public UsernameFixOpenRequestsRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new CountingFactory(await _sql.CreateDatabaseAsync());
        _kit = await Kit.CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Her durum kendi grupsuz satırında (kişi satırın kendisidir, iki soru aynı cevabı verir); anlar soru anına göre. Açık: canlı
    /// kira (<c>Sending</c>, kira sonu ileride), kalanı olan teslim edilmiş istek ve tutarı yazılmamış (kalanı bilinmeyen) sonucu
    /// bilinmeyen istek. Açık değil: ödenmiş (kalan 0), siparişleri kargoya bağlanmış ve süresi geçmiş (14 günden eski) istek.
    /// <see cref="PersonExpectations.OpenRecordIds"/> açık satırda tam o kayıttır, öbürlerinde boştur.
    /// </summary>
    [Fact]
    public async Task Acik_istek_canli_kirada_ve_kalanli_istekte_true_kapanmista_ve_suresi_gecende_false()
    {
        var now = DateTimeOffset.UtcNow;
        var session = await _kit.SeedReleasedSessionAsync();
        var scope = Kit.SessionScope(session);

        var leasing = await RowAsync();
        var lease = await _kit.SeedRecordAsync("c:" + leasing, [leasing], PaymentRequestKind.Lease,
            PaymentRequestState.Sending, now.AddSeconds(-30), scopeKey: scope);
        var owing = await RowAsync();
        var (owed, _) = await RequestAsync(owing, session, now.AddHours(-2));
        var unknown = await RowAsync();
        var unpriced = await _kit.SeedRecordAsync("c:" + unknown, [unknown], PaymentRequestKind.Lease,
            PaymentRequestState.Unconfirmed, now.AddHours(-2), now.AddHours(-2).AddMinutes(2), scopeKey: scope);

        var paid = await RowAsync();
        var (paidRecord, _) = await RequestAsync(paid, session, now.AddHours(-2));
        await RunnerSeed.AllocateAsync(_kit.Sales, await RunnerSeed.PaymentAsync(_kit.Sales, 100m), paidRecord, 100m,
            now.AddHours(-1));
        var shipped = await RowAsync();
        var (_, shippedOrder) = await RequestAsync(shipped, session, now.AddHours(-2));
        var file = await RunnerSeed.FileAsync(_kit.Sales, shipped, ShipmentStatus.Pending, now.AddHours(-1));
        await RunnerSeed.BindAsync(_kit.Sales, shippedOrder.Id, file, now.AddHours(-1));
        var stale = await RowAsync();
        await RequestAsync(stale, session, now.AddDays(-15));

        foreach (var (row, open, record, because) in new (string Row, bool Open, Guid? Record, string Because)[]
                 {
                     (leasing, true, lease.Id, "canlı kira"),
                     (owing, true, owed, "kalanı var"),
                     (unknown, true, unpriced.Id, "kalanı bilinmiyor"),
                     (paid, false, null, "ödendi: kalan 0"),
                     (shipped, false, null, "siparişleri kargoya bağlı"),
                     (stale, false, null, "süresi geçti"),
                 })
        {
            var asked = await AskAsync(row, now);
            (asked.Person, asked.Row).Should().Be((open, open), because);
            asked.Open.Should().Equal(record is { } id ? new[] { id } : Array.Empty<Guid>(), because);
        }
    }

    /// <summary>
    /// T ve X aynı grupta (tek kişi), açık istek yalnız X'e yazılmış: T için kişi sorusu evet (X'in isteği T'nin kişisinde), satır
    /// sorusu hayır (T'nin satırında istek yok); X için ikisi de evet. Sonra T'nin kopyasına (birleştirmeden önce yazılmış, başka
    /// yayında) açık istek eklenir: T'nin satır sorusu evet olur, çünkü kopyanın isteği satırın kendi isteğidir.
    /// </summary>
    [Fact]
    public async Task Satir_sorusu_yalniz_o_satirin_istegini_sayar()
    {
        var now = DateTimeOffset.UtcNow;
        var group = $"g-{Guid.NewGuid():N}";
        var wrong = await _kit.SeedProjectionAsync(group);
        var other = await _kit.SeedProjectionAsync(group);
        var (ofOther, _) = await RequestAsync(other, await _kit.SeedReleasedSessionAsync(), now.AddHours(-2));

        var onlyOther = await AskAsync(wrong, now);
        (onlyOther.Person, onlyOther.Row).Should().Be((true, false), "istek T'nin kişisinde, ama X'in satırında");
        onlyOther.Open.Should().Equal(ofOther);
        var asOther = await AskAsync(other, now);
        (asOther.Person, asOther.Row).Should().Be((true, true), "istek X'in satırında");

        var copy = await _kit.SeedProjectionAsync(groupId: null, mergedInto: Guid.ParseExact(wrong, "N"));
        var (ofCopy, _) = await RequestAsync(copy, await _kit.SeedReleasedSessionAsync(), now.AddHours(-1));

        var withCopy = await AskAsync(wrong, now);
        (withCopy.Person, withCopy.Row).Should().Be((true, true), "T'nin kopyasına yazılmış istek satırın kendi isteğidir");
        withCopy.Open.Should().Equal(ofOther, ofCopy);
    }

    /// <summary>
    /// Satır sorusunun kuralı tek yerdedir: ret denetimi (<see cref="UsernameFixSubjectReader.ReasonsAsync"/>) kişinin önceden
    /// okunmuş açık kayıtlarını aşırı yüklemeye verir, kendi kopyası yoktur. Kişinin okuması tembeldir: satırın kendi kaydı yoksa
    /// hiç istenmez; varsa bir kez istenir ve kesişim verilen kümeyle kurulur (soru veritabanında başka açık kayıt aramaz).
    /// </summary>
    [Fact]
    public async Task Satir_sorusu_verilen_kisi_okumasiyla_ayni_kurali_uygular()
    {
        var now = DateTimeOffset.UtcNow;
        var group = $"g-{Guid.NewGuid():N}";
        var wrong = Guid.ParseExact(await _kit.SeedProjectionAsync(group), "N");
        var other = await _kit.SeedProjectionAsync(group);
        var (ofOther, _) = await RequestAsync(other, await _kit.SeedReleasedSessionAsync(), now.AddHours(-2));
        using var di = _factory.Services.CreateScope();
        var questions = di.ServiceProvider.GetRequiredService<UsernameFixOpenRequests>();
        var reads = 0;
        Func<Task<IReadOnlyList<Guid>>> Open(params Guid[] open) => () =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<Guid>>(open);
        };

        (await questions.RowHasOpenAsync(_kit.LicenseId, wrong, Open(ofOther), CancellationToken.None))
            .Should().BeFalse("T'nin satırında kayıt yok");
        reads.Should().Be(0, "satırın kendi kaydı yokken kişinin okuması istenmez");

        var otherId = Guid.ParseExact(other, "N");
        (await questions.RowHasOpenAsync(_kit.LicenseId, otherId, Open(ofOther), CancellationToken.None))
            .Should().BeTrue("X'in kaydı kişinin açık kayıtlarında");
        (await questions.RowHasOpenAsync(_kit.LicenseId, otherId, Open(), CancellationToken.None))
            .Should().BeFalse("açık kayıtlar verilen kümedir: boşsa kesişim yok");
        reads.Should().Be(2, "kayıt varken kişinin okuması soru başına bir kez");
    }

    /// <summary>
    /// Ret denetiminde aynı kişi anahtarının açık kayıtları bir kez okunur (plan Görev 7 dilim E, madde 6), kilit altındaki
    /// yeniden okumayla: T'nin grubundaki M R'nin grubuna taşınır, M'nin kişisi T'ninkidir (aynı <c>g:</c> anahtarı). Satır
    /// sorusu (T'nin kendi isteği: <c>open-payment-request</c>) ve kişi sorusu (M'nin kişisi:
    /// <c>person-key-change-open-request</c>) aynı okumayı kullanır: ret denetiminin istek kaydı okumaları tek bir beklenti
    /// okumasınınki kadardır.
    /// </summary>
    [Fact]
    public async Task Ayni_kisi_anahtarinin_acik_kayitlari_ret_denetiminde_bir_kez_okunur()
    {
        var kit = await UsernameFixTestKit.CreateAsync(_factory);
        var (wrongName, realName) = UsernameFixTestKit.NewSpellings();
        var (wrongGroup, realGroup) = ($"g-{Guid.NewGuid():N}", $"g-{Guid.NewGuid():N}");
        var wrong = await kit.RowAsync(wrongName, UsernameFixTestKit.NewPhone(), wrongGroup);
        await kit.RowAsync(group: wrongGroup, platform: "youtube");
        var real = await kit.RowAsync(realName, group: realGroup);
        await kit.OpenRequestAsync(wrong);
        var now = DateTimeOffset.UtcNow;

        int single;
        using (var di = _factory.Services.CreateScope())
        {
            _factory.Commands.Start();
            await di.ServiceProvider.GetRequiredService<PaymentExpectationReader>()
                .ReadAsync(kit.LicenseId, wrong.Id, 0m, now, CancellationToken.None);
            single = RecordReads(_factory.Commands.Stop());
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var reader = scope.ServiceProvider.GetRequiredService<UsernameFixSubjectReader>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var read = await reader.ReadAsync(kit.TenantId, wrong.Id, real.Id, hold: true, CancellationToken.None);
        var subject = read.Should().BeOfType<UsernameFixSubjectResult.Found>().Which.Subject;
        _factory.Commands.Start();
        var reasons = await reader.ReasonsAsync(subject, now, CancellationToken.None);
        var counted = RecordReads(_factory.Commands.Stop());

        reasons.Should().Equal("open-payment-request", "person-key-change-open-request");
        single.Should().BePositive("beklenti okuması istek kayıtlarını okur");
        counted.Should().Be(single, "satır sorusu ve kişi sorusu T'nin kişisinin açık kayıtlarını bir kez okur");
    }

    // ── Kurulum ve okuma ─────────────────────────────────────────────────────

    /// <summary>Okuma komutlarından istek kaydı tablosuna gidenlerin sayısı.</summary>
    private static int RecordReads(IReadOnlyList<string> commands) =>
        commands.Count(c => c.Contains("[PaymentRequestRecords]", StringComparison.Ordinal));

    /// <summary><see cref="RelationalApiFactory"/> + kayıt açıkken atılan okuma komutlarının metnini toplayan kanca.</summary>
    private sealed class CountingFactory(string connectionString) : RelationalApiFactory(connectionString)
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

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        private void Note(DbCommand command)
        {
            if (_recording) _texts.Enqueue(command.CommandText);
        }
    }

    /// <summary>Grupsuz asıl kayıt ("N" hex).</summary>
    private Task<string> RowAsync() => _kit.SeedProjectionAsync(groupId: null);

    /// <summary>Satıra teslim edilmiş kira kaydı (<see cref="RunnerSeed.RequestAsync"/>): yayında 100'lük tek sipariş, kargo
    /// istenmemiş, net 100; verilen istek anıyla. Kayıt ve sipariş.</summary>
    private async Task<(Guid Record, Order Order)> RequestAsync(string row, Guid session, DateTimeOffset at)
    {
        var order = await _kit.SeedOrderAsync(row, 100m, session);
        return (await RunnerSeed.RequestAsync(_kit.Sales, row, session, [order], 0m, at), order);
    }

    /// <summary>İki soru ve okuyucunun açık kayıtları, aynı anla, fabrikanın yeni bir kapsamında.</summary>
    private async Task<(bool Person, bool Row, IReadOnlyList<Guid> Open)> AskAsync(string row, DateTimeOffset now)
    {
        using var di = _factory.Services.CreateScope();
        var questions = di.ServiceProvider.GetRequiredService<UsernameFixOpenRequests>();
        var id = Guid.ParseExact(row, "N");
        return (await questions.PersonHasOpenAsync(_kit.LicenseId, id, now, CancellationToken.None),
            await questions.RowHasOpenAsync(_kit.LicenseId, id, now, CancellationToken.None),
            (await di.ServiceProvider.GetRequiredService<PaymentExpectationReader>()
                .ReadAsync(_kit.LicenseId, id, 0m, now, CancellationToken.None)).OpenRecordIds);
    }
}
