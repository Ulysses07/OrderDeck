using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sales;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Sync;

/// <summary>
/// D03 (plan 2026-12-18, tasarım §6): günün yayın dışı oturumu gerçek SQL Server'da. Oturumu
/// <see cref="OffBroadcastSessions.GetOrCreateAsync"/> komutun işleminde, gün kilidi altında bulur ya da açar; gün
/// <see cref="SalesCommandService"/>'in saatinden (<see cref="TimeProvider"/>) gelir, istemciden hiç gelmez. Kilit, tekil
/// indeks ve eşzamanlı ekleme InMemory'de kanıtlanamaz.
///
/// <para>Kapsamın kurucusu <c>internal</c> ve sunucu projesinde <c>InternalsVisibleTo</c> yok: açıcı, test fabrikasına
/// kaydedilen bir sınama komutuyla (<see cref="OpenDayHandler"/>) <c>sales/commands</c> hattından çağrılır. Her istek
/// kendi bağlamında ve servisin açtığı kendi işleminde koşar; komutun anı fabrikanın sabit saatidir.</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OffBroadcastSessionsRelationalTests : IAsyncLifetime
{
    /// <summary>İstanbul'da 18.12 12:30.</summary>
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 30, 0, TimeSpan.Zero);

    private readonly SqlServerContainerFixture _sql;
    private OffBroadcastFactory _factory = null!;
    private Kit _kit = null!;

    public OffBroadcastSessionsRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new OffBroadcastFactory(await _sql.CreateDatabaseAsync());
        _kit = await Kit.CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Barrier.Disarm();
        _kit.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Aynı İstanbul gününde iki komut, iki ayrı bağlam ve işlemde aynı anda açıcıyı çağırır. Engel, kaydetmesine gelen
    /// isteği öbürü de gelene kadar (en çok 1,5 sn, gün kilidinin bekleme sınırının altında) bekletir. Gün kilidi ikinciyi
    /// kilitte tutar: o, günü birincinin commit'inden SONRA okur ve aynı oturumu döner. Kilit olmasaydı ikisi de boş
    /// okuyup ekler, süzgeçli tekil indeks birini 500'e düşürürdü.
    /// </summary>
    [Fact]
    public async Task IkiIstek_AyniGun_TekOturum()
    {
        await AssertSqlServerAsync();
        _factory.Clock.UtcNow = T0;
        _factory.Barrier.Arm(db => db.ChangeTracker.Entries<SalesCommandLog>().Any(), TimeSpan.FromSeconds(1.5));

        var responses = await Task.WhenAll(OpenAsync(), OpenAsync());

        var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadAsStringAsync()));
        responses.Select(r => r.StatusCode).Should()
            .Equal([HttpStatusCode.OK, HttpStatusCode.OK], string.Join(" | ", bodies));
        var ids = await Task.WhenAll(responses.Select(SessionIdAsync));
        ids[1].Should().Be(ids[0], "iki çağrı aynı oturumu döner");
        var row = (await OffBroadcastRowsAsync()).Should().ContainSingle("lisans ve gün başına tek oturum").Subject;
        row.Id.Should().Be(ids[0]);
        row.OffBroadcastDay.Should().Be(new DateOnly(2026, 12, 18));
    }

    /// <summary>
    /// Gün dönümü sunucunun saatiyle: İstanbul'da 23:59:59 (20:59:59Z) ve 00:00 (21:00:00Z) iki ayrı günün iki ayrı
    /// oturumunu verir; dünün bitişi bugünün başlangıcıdır. Ertesi günün hiçbir anı dünkü (kapanmış) oturumu seçmez.
    /// </summary>
    [Fact]
    public async Task GunDonumu_SunucuSaatiyleYeniGuneYazar()
    {
        await AssertSqlServerAsync();
        var lastInstant = new DateTimeOffset(2026, 12, 18, 20, 59, 59, TimeSpan.Zero);
        var midnight = new DateTimeOffset(2026, 12, 18, 21, 0, 0, TimeSpan.Zero);

        var yesterday = await OpenAtAsync(lastInstant);
        var today = await OpenAtAsync(midnight);

        today.Id.Should().NotBe(yesterday.Id);
        yesterday.OffBroadcastDay.Should().Be(new DateOnly(2026, 12, 18));
        today.OffBroadcastDay.Should().Be(new DateOnly(2026, 12, 19));
        yesterday.EndedAt.Should().Be(today.StartedAt);
        today.StartedAt.Should().Be(midnight);

        foreach (var instant in new[]
                 {
                     midnight.AddTicks(1),
                     new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero),
                     new DateTimeOffset(2026, 12, 19, 20, 59, 59, TimeSpan.Zero),
                 })
            (await OpenAtAsync(instant)).Id.Should().Be(today.Id, $"{instant:O} İstanbul'da 19.12'dir");

        (await OffBroadcastRowsAsync()).Select(s => s.Id).Should().BeEquivalentTo([yesterday.Id, today.Id]);
    }

    /// <summary>
    /// Açılan oturum hiçbir hâlde canlı ya da devrediliyor değildir: sahipsiz, açılış anında devredilmiş, penceresi ve
    /// başlığı günden. <c>sales/state</c>'in canlı listesine girmez; <c>force-end</c> yazmadan <c>alreadyReleased</c>
    /// döner; onarım işi ve aynı Id'yle gelen v2 <c>sessions/sync</c> satıra dokunmaz.
    /// </summary>
    [Fact]
    public async Task GunlukOturum_CanliDegil_DevirYok()
    {
        await AssertSqlServerAsync();
        var day = new DateOnly(2026, 12, 18);
        var live = await _kit.SeedSessionAsync(Kit.Phase.Live);

        var opened = await OpenAtAsync(T0);

        var (start, end) = OffBroadcastCalendar.Window(day);
        opened.Should().BeEquivalentTo(new
        {
            LicenseId = _kit.LicenseId,
            OffBroadcastDay = (DateOnly?)day,
            Title = OffBroadcastCalendar.Title(day),
            StartedAt = start,
            EndedAt = (DateTimeOffset?)end,
            Platforms = "",
            Notes = (string?)null,
            OwnerReplicaId = (Guid?)null,
            OwnerMachineName = (string?)null,
            ForceEndedBy = (string?)null,
            ReleasedAt = (DateTimeOffset?)T0,
            UnsentLabelCount = (int?)null,
            UpdatedAt = T0,
        });

        // sales/state: canlı liste ReleasedAt IS NULL ister.
        var liveIds = (await StateAsync()).GetProperty("liveSessions").EnumerateArray()
            .Select(s => s.GetProperty("id").GetGuid()).ToList();
        liveIds.Should().Contain(live, "ön koşul: canlı liste dolu");
        liveIds.Should().NotContain(opened.Id);

        // force-end: devredilmiş oturuma etkisiz başarı, satır yazılmaz.
        var forceEnd = await _kit.SendAsync(_kit.ForceEnd(Guid.NewGuid(), opened.Id, replicaId: Guid.NewGuid()));
        forceEnd.StatusCode.Should().Be(HttpStatusCode.OK, await forceEnd.Content.ReadAsStringAsync());
        var reply = await Kit.ReadAsync(forceEnd);
        reply.Status.Should().Be(SalesCommandLog.StatusUnchanged);
        reply.Result.GetProperty("alreadyReleased").GetBoolean().Should().BeTrue();
        (await _kit.SessionAsync(opened.Id)).Should().BeEquivalentTo(opened);

        // Onarım işi: miras devir, devir damgası ve boş EndedAt dolumu oturuma dokunmaz.
        using (var scope = _factory.Services.CreateScope())
        {
            var report = await scope.ServiceProvider.GetRequiredService<SalesReleaseRepairJob>().RunAsync(default);
            report.SessionsReleased.Should().Be(0);
            report.ReleasedEndedAtFilled.Should().Be(0);
        }
        (await _kit.SessionAsync(opened.Id)).Should().BeEquivalentTo(opened);

        // v2 sessions/sync aynı Id'yle: başlık, platform, not, bitiş ve devir isteği yok sayılır.
        var sync = await _kit.SendToAsync(_kit.SessionsUrl, new
        {
            sessions = new[]
            {
                new
                {
                    id = opened.Id, title = $"baslik-{Guid.NewGuid():N}", startedAt = T0,
                    endedAt = (DateTimeOffset?)T0.AddHours(1), platforms = "youtube", notes = (string?)"not",
                    release = true, machineName = "PC-B", unsentLabelCount = (int?)null,
                },
            },
            replicaId = Guid.NewGuid(),
            protocol = 2,
            seenMode = 1,
        });
        sync.StatusCode.Should().Be(HttpStatusCode.OK, await sync.Content.ReadAsStringAsync());
        var item = (await JsonAsync(sync)).EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("status").GetString().Should().Be("ignored");
        item.GetProperty("reason").GetString().Should().Be("session-released");
        (await _kit.SessionAsync(opened.Id)).Should().BeEquivalentTo(opened);
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private async Task AssertSqlServerAsync() =>
        (await _kit.ReadDbAsync(db => Task.FromResult(db.Database.IsSqlServer()))).Should().BeTrue();

    /// <summary>Açıcıyı çağıran sınama komutu; her istek kendi kopyasıyla (kalp atışları yarışmasın).</summary>
    private Task<HttpResponseMessage> OpenAsync() =>
        _kit.SendAsync(_kit.Body(Guid.NewGuid(), OpenDayHandler.KindName, new { }, [], replicaId: Guid.NewGuid()));

    /// <summary>Sunucunun saati <paramref name="instant"/>'ken açıcıyı çağırır, dönen oturumun satırını okur.</summary>
    private async Task<StreamSession> OpenAtAsync(DateTimeOffset instant)
    {
        _factory.Clock.UtcNow = instant;
        var response = await OpenAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await _kit.SessionAsync(await SessionIdAsync(response));
    }

    private static async Task<Guid> SessionIdAsync(HttpResponseMessage response) =>
        (await Kit.ReadAsync(response)).Sessions.Should().ContainSingle().Subject.Id;

    private async Task<List<StreamSession>> OffBroadcastRowsAsync() =>
        await _kit.ReadDbAsync(db => db.StreamSessions.AsNoTracking()
            .Where(s => s.LicenseId == _kit.LicenseId && s.OffBroadcastDay != null)
            .ToListAsync());

    private async Task<JsonElement> StateAsync()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/licenses/{_kit.LicenseId}/sales/state");
        request.Headers.UserAgent.ParseAdd(Kit.WpfUserAgent);
        var response = await _kit.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await JsonAsync(response);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    /// <summary>Sabit saat (<c>BankFeedWatchdogJobTests</c> deseni); yalnız komut servisine verilir.</summary>
    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    /// <summary>
    /// Sınama komutu: yükü yok, yalnız <see cref="OffBroadcastSessions.GetOrCreateAsync"/>'i komutun kapsamında çağırır;
    /// dönen oturum yanıtın <c>sessions</c> listesinde güncel hâliyle gelir.
    /// </summary>
    private sealed class OpenDayHandler : ISalesCommandHandler
    {
        public const string KindName = "test-open-off-broadcast-day";

        public string Kind => KindName;

        public bool TryParse(
            JsonElement payload,
            IReadOnlyList<SalesCommandExpected> expected,
            [NotNullWhen(true)] out ISalesCommand? command,
            [NotNullWhen(false)] out string? error)
        {
            command = null;
            error = null;
            if (expected.Count > 0)
            {
                error = "expected boş olmalı.";
                return false;
            }
            command = new Command();
            return true;
        }

        private sealed class Command : ISalesCommand
        {
            private Guid? _opened;

            public object CanonicalPayload => KindName;

            public IReadOnlyList<Guid> OrderIds => [];

            public IReadOnlyList<Guid> SessionIds => _opened is { } id ? [id] : [];

            public async Task<SalesCommandOutcome> ExecuteAsync(SalesCommandScope scope, CancellationToken ct)
            {
                _opened = (await OffBroadcastSessions.GetOrCreateAsync(scope, ct)).Id;
                return new SalesCommandOutcome([], []);
            }
        }
    }

    /// <summary>
    /// İki taraflı engel (<c>SalesCommandsRelationalTests</c> deseni): <c>When</c>'i tutan kaydetme, ikinci bir kaydetme
    /// de gelene ya da süre dolana kadar bekler. Süre dolması "öbür istek gelmedi" demektir (kilitte bekliyor).
    /// </summary>
    private sealed class BarrierSaveHook : SaveChangesInterceptor
    {
        private Func<DbContext, bool>? _when;
        private TimeSpan _timeout;
        private int _arrived;
        private TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm(Func<DbContext, bool> when, TimeSpan timeout)
        {
            _arrived = 0;
            _timeout = timeout;
            _both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _when = when;
        }

        public void Disarm() => _when = null;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_when is { } when && when(eventData.Context!))
            {
                if (Interlocked.Increment(ref _arrived) >= 2) _both.TrySetResult();
                await Task.WhenAny(_both.Task, Task.Delay(_timeout, cancellationToken));
            }
            return result;
        }
    }

    /// <summary>Gerçek SQL Server, satış senkronu alt sürümü dolu; komut servisi sabit saatle, sınama komutu kayıtlı.</summary>
    private sealed class OffBroadcastFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public FixedClock Clock { get; } = new(T0);

        public BarrierSaveHook Barrier { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Barrier);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddScoped<ISalesCommandHandler, OpenDayHandler>();
                services.RemoveAll<SalesCommandService>();
                services.AddScoped(sp => ActivatorUtilities.CreateInstance<SalesCommandService>(sp, (TimeProvider)Clock));
            });
        }
    }
}
