using System.Collections.Concurrent;
using FluentAssertions;
using Hangfire;
using Hangfire.MemoryStorage;
using Hangfire.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Returns;

/// <summary>
/// G30: kesinleşmiş iade bildirimi (iade planı 2026-12-16 G30). Paket kayıtta metni, şablonu, parametreleri ve beklenen
/// hattı sabitler (G28); iş yalnız bu saklı içeriği, lisansın kayıttaki hattı hâlâ etkinse ve şablon Meta'da sahip onaylı
/// gövdeyle onaylıysa bir kez gönderir. Sahiplenme <c>Pending → Claimed → Sending</c> geçişleri koşullu güncellemedir
/// (<see cref="ReturnBatch.MessageVersion"/> jetonu); iki çalışanın yarışı InMemory'de görünmez, bu yüzden gerçek SQL
/// Server. Sıralı yarış <see cref="RaceSaveHook"/> ile kurulur (sahiplenme kaydının hemen öncesinde rakip çalışan baştan
/// sona koşar), ayrıca iki çalışan gerçekten aynı anda da başlatılır. Sağlayıcı ve Meta kataloğu sahtedir; saat
/// <see cref="TestClock"/> ile ilerletilir. Kişisel veri yok: telefon ve kimlikler koşumda üretilir.
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ReturnNotificationJobTests : IAsyncLifetime
{
    /// <summary>Duran çalışanı bekleme sınırı: beklenen adım gelmezse test asılı kalmaz, düşer.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _connection = null!;
    private RaceRelationalApiFactory _factory = null!;

    public ReturnNotificationJobTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connection = await _sql.CreateDatabaseAsync();
        _factory = new RaceRelationalApiFactory(_connection);
    }

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task HatYok_MetinHazir_SifirGonderim()
    {
        (await ReadCommittedSnapshot.IsOnAsync(_connection)).Should()
            .BeTrue("açık işlemdeki paket okunmadan atlanır, iş beklemez");

        // G07 + G09: 1000 ₺ değişim, 150 ₺ dönüş ücreti, başlangıç kartı 0 → +850 ₺ ve kart 850 ₺.
        var draft = ExchangeDraft();
        draft.Text.Should().Be("İadeniz alındı. Bakiyeniz 850 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.");
        draft.Template.Name.Should().Be(ReturnMessage.ExchangeTemplate);
        draft.Template.LanguageCode.Should().Be(ReturnMessage.LanguageCode);
        draft.Template.BodyParams.Should().Equal("850");

        var s = await SeedAsync(withLine: false);
        var sender = new FakeSender();
        var catalog = ApprovedCatalog();
        var clock = new TestClock();

        // Hat yokken kayıt kopyayı hazırlar (CopyOnly, beklenen hat boş). Tutarsız Pending'in de hattı yok. Üçüncüde
        // kayıtta hat vardı, gönderimden önce kaldırıldı.
        var copy = await SeedBatchAsync(s, ReturnMessageStatus.CopyOnly, draft, sender: null);
        var orphan = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, sender: null);
        var removedLine = await ConnectLineAsync(s.Kit.LicenseId);
        var removed = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, removedLine);
        await s.Kit.WithDbAsync(async db => db.WhatsAppAccounts.Remove(
            await db.WhatsAppAccounts.SingleAsync(a => a.Id == removedLine.AccountId)));

        await RunAsync(sender, catalog, clock);
        clock.Advance(ReturnNotificationJob.ClaimDuration + ReturnNotificationJob.SendTimeout);
        await RunAsync(sender, catalog, clock);

        sender.Templates.Should().BeEmpty("hat yok: sağlayıcıya çağrı yok");
        catalog.Calls.Should().Be(0, "hat doğrulanmadan Meta'ya da sorulmaz");
        foreach (var id in new[] { copy, orphan, removed })
        {
            var batch = await BatchAsync(s, id);
            batch.MessageStatus.Should().Be(ReturnMessageStatus.CopyOnly);
            batch.MessageText.Should().Be(draft.Text, "kopyalanacak metin kayıttaki metindir");
            batch.TemplateParams.Should().Equal("850");
            batch.ProviderMessageId.Should().BeNull();
        }
        (await WaMessageCountAsync(s)).Should().Be(0);

        // Hat bağlanır, şablon Meta'da sahip onaylı gövdeyle onaylı: aynı saklı içerik tek çağrıyla gider. Gönderilen
        // gövde ile kopya birebir aynıdır.
        var line = await ConnectLineAsync(s.Kit.LicenseId);
        var pending = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, line);
        await RunAsync(sender, catalog, clock);

        var sent = sender.Templates.Should().ContainSingle().Subject;
        sent.To.Should().Be(s.Recipient, "müşterinin güncel telefonu wa_id biçiminde");
        sent.PhoneNumberId.Should().Be(line.PhoneNumberId, "kayıttaki hattan");
        sent.Template.Name.Should().Be(draft.Template.Name);
        sent.Template.LanguageCode.Should().Be(draft.Template.LanguageCode);
        sent.Template.BodyParams.Should().Equal("850");
        var approved = catalog.Approved.Single(t => t.Name == sent.Template.Name);
        Render(approved.BodyText, sent.Template.BodyParams).Should().Be(draft.Text, "kopya ile giden metin aynı");
        var delivered = await BatchAsync(s, pending);
        delivered.MessageStatus.Should().Be(ReturnMessageStatus.Sent);
        delivered.ProviderMessageId.Should().Be(sender.Accepted.Single());
        delivered.MessageText.Should().Be(draft.Text);
        (await WaMessageCountAsync(s)).Should().Be(1);

        // Ret: sağlayıcı kesin reddeder → kopya; kendiliğinden ikinci deneme yok.
        var refusing = new FakeSender
        {
            Respond = () => Task.FromResult(WhatsAppSendResult.Failure("131026", "Mesaj teslim edilemedi.")),
        };
        var rejected = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, line);
        await RunAsync(refusing, catalog, clock);
        clock.Advance(ReturnNotificationJob.ClaimDuration + ReturnNotificationJob.SendTimeout);
        await RunAsync(refusing, catalog, clock);
        refusing.Templates.Should().ContainSingle();
        var refused = await BatchAsync(s, rejected);
        refused.MessageStatus.Should().Be(ReturnMessageStatus.CopyOnly);
        refused.MessageText.Should().Be(draft.Text);
        refused.ProviderMessageId.Should().BeNull();

        // Kaydın işlemi geri alınır: açıkken de geri alındıktan sonra da paket görünmez, çağrı yok.
        var silent = new FakeSender();
        var rolledBack = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Database.IsSqlServer().Should().BeTrue();
            await using var tx = await db.Database.BeginTransactionAsync();
            db.ReturnBatches.Add(NewBatch(s, ReturnMessageStatus.Pending, draft, line, rolledBack));
            await db.SaveChangesAsync();
            await RunAsync(silent, catalog, clock);
            await tx.RollbackAsync();
        }
        await RunAsync(silent, catalog, clock);
        silent.Templates.Should().BeEmpty("kesinleşmemiş paketin bildirimi yok");
        (await s.Kit.ReadDbAsync(db => db.ReturnBatches.AnyAsync(b => b.LicenseId == s.Kit.LicenseId && b.Id == rolledBack)))
            .Should().BeFalse();
    }

    [Fact]
    public async Task OnayliSablon_IkiCalisan_TekGonderim()
    {
        var s = await SeedAsync();
        var draft = ExchangeDraft();
        var sender = new FakeSender();
        var catalog = ApprovedCatalog();
        var clock = new TestClock();

        // Gerçek eşzamanlılık: iki çalışan ayrı bağlantılarda aynı anda başlar. Yalnız biri sahiplenir ve gönderir.
        var together = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            await RunAsync(sender, catalog, clock);
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(workers).WaitAsync(Wait);

        sender.Templates.Should().ContainSingle("ikinci çalışan aynı paketi gönderemez");
        var first = await BatchAsync(s, together);
        first.MessageStatus.Should().Be(ReturnMessageStatus.Sent);
        first.ProviderMessageId.Should().Be(sender.Accepted.Single());

        // Sıralı yarış: A'nın sahiplenme kaydından hemen önce B ayrı bağlantıda baştan sona koşar. A'nın koşullu
        // güncellemesi bayat sürümü bulamaz; A ne sahiplenir ne gönderir.
        var raced = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        var failures = _factory.Hook.ConcurrencyFailures;
        _factory.Hook.Once(() => RunAsync(sender, catalog, clock));
        await RunAsync(sender, catalog, clock);

        (_factory.Hook.ConcurrencyFailures - failures).Should().Be(1, "kaybedenin sahiplenmesi jetona takıldı");
        sender.Templates.Should().HaveCount(2, "her paket bir kez");
        (await BatchAsync(s, raced)).MessageStatus.Should().Be(ReturnMessageStatus.Sent);

        // Sonraki koşular kesinleşmiş gönderimi tekrarlamaz.
        clock.Advance(ReturnNotificationJob.ClaimDuration + ReturnNotificationJob.SendTimeout);
        await RunAsync(sender, catalog, clock);
        await RunAsync(sender, catalog, clock);
        sender.Templates.Should().HaveCount(2);
        sender.Templates.Should().OnlyContain(c => c.To == s.Recipient && c.PhoneNumberId == s.Line!.PhoneNumberId);
        (await WaMessageCountAsync(s)).Should().Be(2);
    }

    [Fact]
    public async Task SuresiDolanSahip_YeniKimlikle_EskiCalisanGondermez()
    {
        var s = await SeedAsync();
        var draft = ExchangeDraft();
        var sender = new FakeSender();
        var catalog = ApprovedCatalog();
        var clock = new TestClock();

        // 1) A sahiplenir ve Meta'yı sorarken durur. Süresi dolmamış sahiplenmeye başka çalışan dokunmaz.
        var expired = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        var (stalledA, resumeA, slowA) = StallingCatalog();
        var a = Task.Run(() => RunAsync(sender, slowA, clock));
        await stalledA.Task.WaitAsync(Wait);
        var claimA = await BatchAsync(s, expired);
        claimA.MessageStatus.Should().Be(ReturnMessageStatus.Claimed);
        claimA.MessageClaimId.Should().NotBeNull();
        claimA.MessageClaimExpiresAt.Should().Be(clock.GetUtcNow() + ReturnNotificationJob.ClaimDuration);

        await RunAsync(sender, catalog, clock);
        sender.Templates.Should().BeEmpty();
        (await BatchAsync(s, expired)).Should().BeEquivalentTo(claimA, "geçerli sahiplenme geri alınmaz");

        // Süre dolar, A geri gelir: süresi dolmuş sahiplikle Sending'e geçemez, göndermez.
        clock.Advance(ReturnNotificationJob.ClaimDuration + TimeSpan.FromSeconds(1));
        resumeA.SetResult();
        await a.WaitAsync(Wait);
        sender.Templates.Should().BeEmpty("süresi dolan sahip gönderemez");
        (await BatchAsync(s, expired)).Should().BeEquivalentTo(claimA);

        // Sonraki çalışan süresi dolmuş kaydı yeni sahiplik kimliğiyle alır ve bir kez gönderir.
        await RunAsync(sender, catalog, clock);
        sender.Templates.Should().ContainSingle();
        var reclaimed = await BatchAsync(s, expired);
        reclaimed.MessageStatus.Should().Be(ReturnMessageStatus.Sent);
        reclaimed.MessageClaimId.Should().NotBe(claimA.MessageClaimId!.Value);

        // 2) A durur, süre dolar, B yeni kimlikle sahiplenip gönderir; A geri gelince ikinci kez göndermez.
        var overtaken = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        var (stalledB, resumeB, slowB) = StallingCatalog();
        var b = Task.Run(() => RunAsync(sender, slowB, clock));
        await stalledB.Task.WaitAsync(Wait);
        var oldClaim = (await BatchAsync(s, overtaken)).MessageClaimId;
        clock.Advance(ReturnNotificationJob.ClaimDuration + TimeSpan.FromSeconds(1));
        await RunAsync(sender, catalog, clock);
        sender.Templates.Should().HaveCount(2);
        var won = await BatchAsync(s, overtaken);
        won.MessageStatus.Should().Be(ReturnMessageStatus.Sent);
        won.MessageClaimId.Should().NotBe(oldClaim!.Value);

        resumeB.SetResult();
        await b.WaitAsync(Wait);
        sender.Templates.Should().HaveCount(2, "eski çalışanın geri gelişi ikinci gönderim yapmaz");
        (await BatchAsync(s, overtaken)).Should().BeEquivalentTo(won);

        // 3) A dış çağrının içinde takılır; gönderim süresi aşılınca başka çalışan Unknown gösterir. A'nın geç gelen
        // kabulü bu sonucu değiştirmez; kimse yeniden göndermez.
        var stuck = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        var inSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowSender = new FakeSender
        {
            Respond = async () =>
            {
                inSend.TrySetResult();
                await release.Task.WaitAsync(Wait);
                return WhatsAppSendResult.Success($"wamid.{Guid.NewGuid():N}");
            },
        };
        var c = Task.Run(() => RunAsync(slowSender, catalog, clock));
        await inSend.Task.WaitAsync(Wait);
        var sending = await BatchAsync(s, stuck);
        sending.MessageStatus.Should().Be(ReturnMessageStatus.Sending);
        sending.MessageSendStartedAt.Should().Be(clock.GetUtcNow());

        await RunAsync(sender, catalog, clock);
        (await BatchAsync(s, stuck)).MessageStatus.Should().Be(ReturnMessageStatus.Sending, "süresi dolmadı");
        clock.Advance(ReturnNotificationJob.SendTimeout + TimeSpan.FromSeconds(1));
        await RunAsync(sender, catalog, clock);
        (await BatchAsync(s, stuck)).MessageStatus.Should().Be(ReturnMessageStatus.Unknown);

        release.SetResult();
        await c.WaitAsync(Wait);
        var unknown = await BatchAsync(s, stuck);
        unknown.MessageStatus.Should().Be(ReturnMessageStatus.Unknown, "geç gelen kabul sonucu değiştirmez");
        unknown.ProviderMessageId.Should().BeNull();
        await RunAsync(sender, catalog, clock);
        slowSender.Templates.Should().ContainSingle();
        sender.Templates.Should().HaveCount(2, "Unknown kendiliğinden tekrar yollanmaz");
    }

    [Fact]
    public async Task GonderimSonucuBelirsiz_TekrarYollamaz()
    {
        var s = await SeedAsync();
        var draft = ExchangeDraft();
        var catalog = ApprovedCatalog();
        var clock = new TestClock();

        // Ağ hatası, sağlayıcının çöken çağrısı ve gövdesiz 5xx: sonuç bilinmiyor.
        var outcomes = new Func<Task<WhatsAppSendResult>>[]
        {
            () => Task.FromResult(WhatsAppSendResult.Failure("network", "Bağlantı koptu.")),
            () => throw new HttpRequestException("Bağlantı koptu."),
            () => Task.FromResult(WhatsAppSendResult.Failure("unconfirmed", null)),
            () => Task.FromResult(WhatsAppSendResult.Failure("502", "<html>Bad Gateway</html>")),
        };
        foreach (var respond in outcomes)
        {
            var sender = new FakeSender { Respond = respond };
            var batch = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
            await RunAsync(sender, catalog, clock);

            sender.Templates.Should().ContainSingle();
            var unknown = await BatchAsync(s, batch);
            unknown.MessageStatus.Should().Be(ReturnMessageStatus.Unknown);
            unknown.ProviderMessageId.Should().BeNull();
            unknown.MessageText.Should().Be(draft.Text);

            clock.Advance(ReturnNotificationJob.ClaimDuration + ReturnNotificationJob.SendTimeout);
            await RunAsync(sender, catalog, clock);
            await RunAsync(new FakeSender(), catalog, clock);
            sender.Templates.Should().ContainSingle("sonucu bilinmeyen gönderim kendiliğinden tekrar yollanmaz");
            (await BatchAsync(s, batch)).MessageStatus.Should().Be(ReturnMessageStatus.Unknown);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData(null)]
    public async Task SaglayiciYanitiniIsle_HamAyrintiGunlugeGirmez(string? body)
    {
        var s = await SeedAsync();
        var batch = await SeedBatchAsync(s, ReturnMessageStatus.Pending, ExchangeDraft(), s.Line);
        var marker = Guid.NewGuid().ToString("N");
        var lines = new List<string>();
        var handler = new Reply(body ?? System.Text.Json.JsonSerializer.Serialize(
            new { error = new { code = 131047, message = marker, error_data = new { details = marker } } }));
        using var http = new HttpClient(handler);
        var sender = new CloudApiWhatsAppSender(http, Options.Create(new WhatsAppOptions
        {
            GraphBaseUrl = "https://graph.test", GraphApiVersion = "v25.0",
        }), new Capture<CloudApiWhatsAppSender>(lines));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<WhatsAppAccountService>();
        var messaging = new WhatsAppMessagingService(db, sender, accounts, new Capture<WhatsAppMessagingService>(lines));
        var job = ActivatorUtilities.CreateInstance<ReturnNotificationJob>(scope.ServiceProvider,
            accounts, (IWhatsAppTemplateCatalog)ApprovedCatalog(), messaging,
            new Capture<ReturnNotificationJob>(lines), (TimeProvider)new TestClock());

        await job.RunAsync(default);
        await job.RunAsync(default);

        handler.Calls.Should().Be(1);
        (await BatchAsync(s, batch)).MessageStatus.Should().Be(
            body is null ? ReturnMessageStatus.CopyOnly : ReturnMessageStatus.Unknown);
        if (body is null) lines.Should().Contain(line => line.Contains("131047"));
        lines.Should().NotContain(line => line.Contains(marker));
    }

    private sealed class Reply(string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class Capture<T>(List<string> lines) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Add(formatter(state, exception) + exception);
    }

    [Fact]
    public async Task SaglayiciKabulu_SonraSqlHatasi_TekrarYollamaz()
    {
        var s = await SeedAsync();
        var draft = ExchangeDraft();
        var catalog = ApprovedCatalog();
        var clock = new TestClock();

        // 1) Sağlayıcı kabul eder, ardından ilk SQL yazımı düşer: Unknown yazılır, tekrar yok.
        var once = new FakeSender
        {
            Respond = () =>
            {
                _factory.Hook.Once(() => Task.FromException(SaveFailure()));
                return Task.FromResult(WhatsAppSendResult.Success($"wamid.{Guid.NewGuid():N}"));
            },
        };
        var first = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        await RunAsync(once, catalog, clock);
        once.Templates.Should().ContainSingle();
        (await BatchAsync(s, first)).MessageStatus.Should().Be(ReturnMessageStatus.Unknown);

        // 2) Kabulden sonra hiçbir yazım geçmez: kayıt Sending'de kalır. Süre dolmadan dokunulmaz, dolunca Unknown olur;
        // iki durumda da sağlayıcı yeniden çağrılmaz.
        var always = new FakeSender
        {
            Respond = () =>
            {
                _factory.Hook.Always(() => Task.FromException(SaveFailure()));
                return Task.FromResult(WhatsAppSendResult.Success($"wamid.{Guid.NewGuid():N}"));
            },
        };
        var second = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        await RunAsync(always, catalog, clock);
        _factory.Hook.Disarm();
        always.Templates.Should().ContainSingle();
        (await BatchAsync(s, second)).MessageStatus.Should().Be(ReturnMessageStatus.Sending);

        await RunAsync(always, catalog, clock);
        (await BatchAsync(s, second)).MessageStatus.Should().Be(ReturnMessageStatus.Sending);
        clock.Advance(ReturnNotificationJob.SendTimeout + TimeSpan.FromSeconds(1));
        await RunAsync(always, catalog, clock);
        (await BatchAsync(s, second)).MessageStatus.Should().Be(ReturnMessageStatus.Unknown);
        await RunAsync(always, catalog, clock);

        always.Templates.Should().ContainSingle("kabul edilmiş gönderim yinelenmez");
        once.Templates.Should().ContainSingle();
        (await BatchAsync(s, first)).MessageStatus.Should().Be(ReturnMessageStatus.Unknown);
        (await BatchAsync(s, second)).MessageText.Should().Be(draft.Text);
    }

    [Theory]
    [InlineData("izin")]
    [InlineData("silme")]
    [InlineData("telefon")]
    public async Task KatalogSirasindaAliciDegisti_Gondermez(string change)
    {
        var s = await SeedAsync();
        var draft = ExchangeDraft();
        var sender = new FakeSender();
        var batch = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        var catalog = ApprovedCatalog();
        catalog.OnList = () => s.Kit.WithDbAsync(async db =>
        {
            var row = await db.WpfCustomerProjections.SingleAsync(p => p.Id == s.Customer);
            if (change == "izin") row.WhatsAppConsent = false;
            if (change == "silme") row.PurgedAt = DateTimeOffset.UtcNow;
            if (change == "telefon") row.Phone = "0" + TestPhone.NewNational();
        });
        await RunAsync(sender, catalog, new TestClock());
        catalog.Calls.Should().Be(1);
        sender.Templates.Should().BeEmpty();
        await AssertCopyOnlyAsync(s, batch, draft);
    }

    [Fact]
    public async Task AyniWaba_YeniNumara_Kopyala()
    {
        var s = await SeedAsync();
        var draft = ExchangeDraft();
        var sender = new FakeSender();
        var clock = new TestClock();

        // 1) Aynı hesap ve WABA, yeni numara: kayıttaki hat değil → kopya, çağrı yok.
        var renumbered = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        var moved = await ConnectLineAsync(s.Kit.LicenseId, s.Line!.WabaId);
        moved.AccountId.Should().Be(s.Line.AccountId);
        moved.WabaId.Should().Be(s.Line.WabaId);
        moved.PhoneNumberId.Should().NotBe(s.Line.PhoneNumberId);
        var catalog = ApprovedCatalog();
        await RunAsync(sender, catalog, clock);
        await AssertCopyOnlyAsync(s, renumbered, draft);
        catalog.Calls.Should().Be(0);

        // 2) Hesap yeniden kurulur: aynı WABA ve numara, yeni hesap kimliği → kopya.
        var rebuilt = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, moved);
        var reconnected = await ReplaceAccountAsync(s, moved);
        reconnected.AccountId.Should().NotBe(moved.AccountId);
        await RunAsync(sender, catalog, clock);
        await AssertCopyOnlyAsync(s, rebuilt, draft);

        // 3) Doğrulamadan sonra, dış çağrıdan hemen önce numara değişir: gönderen üçlüyü yeniden doğrular, HTTP yok.
        var late = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, reconnected);
        var lateCatalog = ApprovedCatalog();
        lateCatalog.OnList = () => ConnectLineAsync(s.Kit.LicenseId, reconnected.WabaId);
        await RunAsync(sender, lateCatalog, clock);
        lateCatalog.Calls.Should().Be(1, "doğrulama Meta'ya kadar geçti");
        await AssertCopyOnlyAsync(s, late, draft);

        // 4) Lisansın hattı yok, yapılandırmada genel hesap var: genel hesaba düşülmez.
        var current = await CurrentLineAsync(s);
        var general = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, current);
        await s.Kit.WithDbAsync(async db => db.WhatsAppAccounts.Remove(
            await db.WhatsAppAccounts.SingleAsync(a => a.LicenseId == s.Kit.LicenseId)));
        var fallback = new WhatsAppOptions
        {
            DefaultPhoneNumberId = Generated("pn"),
            DefaultAccessToken = Generated("fb"),
        };
        await RunAsync(sender, catalog, clock, fallback);
        await AssertCopyOnlyAsync(s, general, draft);

        using (var scope = _factory.Services.CreateScope())
        {
            var (_, messaging) = Messaging(scope, sender, fallback);
            var outcome = await messaging.SendTemplateAsync(
                s.Kit.LicenseId, s.Recipient, draft.Template, ReturnNotificationJob.Origin,
                new ReturnSender(current.AccountId, current.WabaId, current.PhoneNumberId), CancellationToken.None);
            outcome.Ok.Should().BeFalse();
            outcome.ErrorCode.Should().Be(WhatsAppMessagingService.ErrSenderChanged);
        }

        sender.Templates.Should().BeEmpty("hat değişince sağlayıcıya hiç gidilmez");
        (await WaMessageCountAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task Mesaj_KayitAnindaSabit()
    {
        var s = await SeedAsync();
        var draft = ExchangeDraft();
        var catalog = ApprovedCatalog();
        var clock = new TestClock();
        var sender = new FakeSender();
        await SetCardAsync(s, 850m);

        // Önce: not gönderimden önce "Gönderildi" ile kapanır, kart değişir.
        var (before, beforeNote) = await SeedBatchWithNoteAsync(s, draft);
        (await CloseAsync(s, beforeNote, PendingExchangeStatus.Dispatched)).Should().Be(PendingExchangeStatus.Dispatched);
        await SetCardAsync(s, 1200m);
        await RunAsync(sender, catalog, clock);

        // Sırasında: dış çağrı sürerken not "İptal" ile kapanır, kart değişir.
        var (during, duringNote) = await SeedBatchWithNoteAsync(s, draft);
        var duringSender = new FakeSender
        {
            Respond = async () =>
            {
                (await CloseAsync(s, duringNote, PendingExchangeStatus.Cancelled))
                    .Should().Be(PendingExchangeStatus.Cancelled);
                await SetCardAsync(s, 300m);
                return WhatsAppSendResult.Success($"wamid.{Guid.NewGuid():N}");
            },
        };
        await RunAsync(duringSender, catalog, clock);

        // Sonra: gönderildikten sonra not kapanır, kart değişir, iş yeniden koşar.
        var (after, afterNote) = await SeedBatchWithNoteAsync(s, draft);
        await RunAsync(sender, catalog, clock);
        (await CloseAsync(s, afterNote, PendingExchangeStatus.Dispatched)).Should().Be(PendingExchangeStatus.Dispatched);
        await SetCardAsync(s, 0m);
        clock.Advance(ReturnNotificationJob.ClaimDuration + ReturnNotificationJob.SendTimeout);
        await RunAsync(sender, catalog, clock);
        await RunAsync(duringSender, catalog, clock);

        // Her paket bir kez, kayıttaki 850 ₺ parametresiyle gitti; saklı metin ve kopya değişmedi.
        var calls = sender.Templates.Concat(duringSender.Templates).ToList();
        calls.Should().HaveCount(3, "son karar ve kart değişimi bildirimi tetiklemez");
        calls.Should().OnlyContain(c => c.Template.Name == ReturnMessage.ExchangeTemplate
                                        && c.Template.BodyParams.SequenceEqual(new[] { "850" }));
        foreach (var id in new[] { before, during, after })
        {
            var batch = await BatchAsync(s, id);
            batch.MessageStatus.Should().Be(ReturnMessageStatus.Sent);
            batch.MessageText.Should().Be(draft.Text);
            batch.TemplateName.Should().Be(ReturnMessage.ExchangeTemplate);
            batch.TemplateParams.Should().Equal("850");
            batch.Credit.Should().Be(850m);
        }
        (await s.Kit.ReadDbAsync(db => db.ReturnBatches.CountAsync(b => b.LicenseId == s.Kit.LicenseId)))
            .Should().Be(3, "kendiliğinden ikinci bildirim yok");
        (await WaMessageCountAsync(s)).Should().Be(3);
        (await NoteStatusAsync(s, beforeNote)).Should().Be(PendingExchangeStatus.Dispatched);
        (await NoteStatusAsync(s, duringNote)).Should().Be(PendingExchangeStatus.Cancelled);
        (await NoteStatusAsync(s, afterNote)).Should().Be(PendingExchangeStatus.Dispatched);

        // Kargodan sonra iptal edilmiş, alacaksız dönüş: hat bağlı olsa da taslak, Pending, kopya ve çağrı yok.
        PricedReturnLine[] cancelled =
        [
            new(ReturnKind.Damaged, Cancelled: true, RefundDamaged: false, EligibleAmount: 0m),
            new(ReturnKind.Refund, Cancelled: true, RefundDamaged: null, EligibleAmount: 0m),
        ];
        ReturnMessage.Build(cancelled, ReturnPricing.Calculate(cancelled, ourFault: false, fee: null), cardBalance: 0m)
            .Should().BeNull();
        var quiet = await SeedBatchAsync(s, status: null, draft: null, sender: null);
        var silent = new FakeSender();
        await RunAsync(silent, catalog, clock);
        silent.Templates.Should().BeEmpty();
        var unsent = await BatchAsync(s, quiet);
        unsent.MessageStatus.Should().BeNull();
        unsent.MessageText.Should().BeNull();
        unsent.TemplateName.Should().BeNull();
    }

    /// <summary>
    /// Gönderim kapıları tek tek: saklı içerik G09'un onaylı gövdesine karşılık gelmiyor ya da eksikse, müşterinin izni,
    /// silinmesi ya da telefonu engelliyorsa, Meta'daki şablonun adı, durumu, dili, gövdesi, parametre sayısı ya da biçimi
    /// tutmuyorsa ve şablon listesi alınamıyorsa paket sağlayıcı çağrısı ve <see cref="WaMessage"/> olmadan kopyaya düşer.
    /// Birleşmiş kopyanın paketi asıl kayda çözülür: izin ve telefon asılınkidir. Değişimsiz iade şablonu ve parametresiz
    /// hasar şablonu da gönderilir; parametresiz şablonda kayıt boş dizi saklar (G28), boş parametre eksik içeriktir.
    /// </summary>
    [Fact]
    public async Task Kapilar_TekTek_KopyayaDuser_SifirCagri()
    {
        var s = await SeedAsync();
        var clock = new TestClock();
        var sender = new FakeSender();
        var exchange = ExchangeDraft();
        var refund = RefundDraft();
        var damaged = DamagedDraft();
        damaged.Template.BodyParams.Should().BeEmpty("hasar şablonu parametresizdir");

        async Task<Guid> Seed(ReturnMessageDraft draft, Action<ReturnBatch>? change = null)
        {
            var batch = NewBatch(s, ReturnMessageStatus.Pending, draft, s.Line);
            change?.Invoke(batch);
            await s.Kit.WithDbAsync(db =>
            {
                db.ReturnBatches.Add(batch);
                return Task.CompletedTask;
            });
            return batch.Id;
        }

        async Task<Guid> Customer(Action<WpfCustomerProjection> change)
        {
            var customer = new WpfCustomerProjection
            {
                Id = Guid.NewGuid(),
                LicenseId = s.Kit.LicenseId,
                Platform = "youtube",
                Username = Generated("u"),
                Phone = TestPhone.NewE164(),
                WhatsAppConsent = true,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            change(customer);
            await s.Kit.WithDbAsync(db =>
            {
                db.WpfCustomerProjections.Add(customer);
                return Task.CompletedTask;
            });
            return customer.Id;
        }

        // Saklı içerik: metin gövdeyle doldurulmuş hâl değil, dil, parametre sayısı, bilinmeyen şablon, boş parametre.
        var content = new[]
        {
            await Seed(exchange, b => b.MessageText += " "),
            await Seed(exchange, b => b.TemplateLanguageCode = "en"),
            await Seed(exchange, b => b.TemplateParams = ["850", "1"]),
            await Seed(exchange, b => b.TemplateName = "bilinmeyen_sablon"),
            await Seed(damaged, b => b.TemplateParams = null),
        };

        // Müşteri: izin kapalı, silinmiş (KVKK), kısa ya da yurt dışı ya da boş telefon; kopyanın kendi izni ve telefonu
        // geçerli ama asıl kaydın izni kapalı.
        var noConsent = await Customer(c => c.WhatsAppConsent = false);
        var customers = new[]
        {
            noConsent,
            await Customer(c => c.PurgedAt = DateTimeOffset.UtcNow),
            await Customer(c => c.Phone = TestPhone.Digits(6)),
            await Customer(c => c.Phone = "+1" + TestPhone.Digits(10)),
            await Customer(c => c.Phone = null),
            await Customer(c => c.MergedIntoId = noConsent),
        };
        var blocked = new List<Guid>();
        foreach (var customer in customers)
            blocked.Add(await Seed(exchange, b => b.WpfCustomerId = customer));

        // Gönderilecekler: izni ve telefonu olmayan kopya izinli asıl kayda çözülür; iade ve parametresiz hasar şablonu.
        var copy = await Customer(c =>
        {
            c.MergedIntoId = s.Customer;
            c.WhatsAppConsent = false;
            c.Phone = null;
        });
        var sent = new[]
        {
            await Seed(exchange, b => b.WpfCustomerId = copy),
            await Seed(refund),
            await Seed(damaged),
        };

        await RunAsync(sender, ApprovedCatalog(), clock);

        foreach (var id in content.Concat(blocked))
        {
            var batch = await BatchAsync(s, id);
            batch.MessageStatus.Should().Be(ReturnMessageStatus.CopyOnly);
            batch.ProviderMessageId.Should().BeNull();
        }
        foreach (var id in sent)
            (await BatchAsync(s, id)).MessageStatus.Should().Be(ReturnMessageStatus.Sent);
        (await BatchAsync(s, sent[2])).TemplateParams.Should().NotBeNull().And.BeEmpty("parametresiz şablonda boş dizi");
        sender.Templates.Should().OnlyContain(c => c.To == s.Recipient && c.PhoneNumberId == s.Line!.PhoneNumberId);
        sender.Templates.Select(c => (c.Template.Name, string.Join("|", c.Template.BodyParams))).Should().BeEquivalentTo(
            new[]
            {
                (ReturnMessage.ExchangeTemplate, "850"),
                (ReturnMessage.RefundTemplate, "850"),
                (ReturnMessage.DamagedTemplate, ""),
            });

        // Meta: şablon yok, onay bekliyor, gövde, dil, parametre sayısı ya da biçim farklı, liste alınamadı. Liste
        // hatası geçici olsa da kopyaya düşer (yeniden denenmez).
        var exchangeTemplate = Approved(ReturnMessage.ExchangeTemplate, ReturnMessage.ExchangeBody);
        var gates = new (string Why, FakeCatalog Catalog)[]
        {
            ("şablon yok", CatalogWithExchange(exchange: null)),
            ("onay bekliyor", CatalogWithExchange(exchangeTemplate with { Status = "PENDING" })),
            ("gövde farklı", CatalogWithExchange(exchangeTemplate with { BodyText = ReturnMessage.ExchangeBody + " " })),
            ("dil farklı", CatalogWithExchange(exchangeTemplate with { Language = "en" })),
            ("parametre sayısı farklı", CatalogWithExchange(exchangeTemplate with { ParameterCount = 2 })),
            ("desteklenmeyen biçim", CatalogWithExchange(exchangeTemplate with { UnsupportedReason = "header" })),
            ("liste alınamadı", new FakeCatalog
            {
                Failure = GraphResult<IReadOnlyList<WabaTemplate>>.Failure("500", null),
            }),
        };
        foreach (var (why, gate) in gates)
        {
            var id = await Seed(exchange);
            await RunAsync(sender, gate, clock);
            gate.Calls.Should().Be(1, why);
            var batch = await BatchAsync(s, id);
            batch.MessageStatus.Should().Be(ReturnMessageStatus.CopyOnly, why);
            batch.MessageText.Should().Be(exchange.Text, why);
        }

        sender.Templates.Should().HaveCount(3, "kapılardan biri eksikken sağlayıcıya çağrı yok");
        (await WaMessageCountAsync(s)).Should().Be(3);
    }

    [Fact]
    public async Task Is_DakikadaBirKaydolur_VeKapsamdanCozulur()
    {
        var storage = new MemoryStorage();
        Program.ScheduleReturnJobs(new RecurringJobManager(storage));

        using (var connection = storage.GetConnection())
        {
            var job = connection.GetRecurringJobs().Should()
                .ContainSingle(j => j.Id == ReturnNotificationJob.JobId).Subject;
            (job.Cron, job.TimeZoneId).Should().Be(("* * * * *", "UTC"));
            job.Job.Type.Should().Be(typeof(ReturnNotificationJob));
            job.Job.Method.Name.Should().Be(nameof(ReturnNotificationJob.RunAsync));
        }

        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
        scope.ServiceProvider.GetRequiredService<ReturnNotificationJob>().Should().NotBeNull();

        // Hat ve onay olsa da günlük göndericisi gerçek sağlayıcı değildir: paket kopyaya düşer, hiçbir şey gitmez.
        var s = await SeedAsync();
        var draft = ExchangeDraft();
        var batch = await SeedBatchAsync(s, ReturnMessageStatus.Pending, draft, s.Line);
        await scope.ServiceProvider.GetRequiredService<ReturnNotificationJob>().RunAsync(CancellationToken.None);
        await AssertCopyOnlyAsync(s, batch, draft);
        (await WaMessageCountAsync(s)).Should().Be(0);
    }

    /// <summary>
    /// Birleşik müşteri (spec 2026-12-21 §7.3): paketin çapası (temsil satırı) telefonsuzsa mesaj kişinin canlı
    /// üyelerinden temsil sırasıyla ilk geçerli ve WhatsApp izinli telefona gider.
    /// </summary>
    [Fact]
    public async Task Capa_telefonsuzsa_kisinin_izinli_telefonuna_gider()
    {
        var s = await SeedAsync();
        var anchor = await GroupWithAsync(s, purgeCustomer: false);
        var draft = RefundDraft();
        var batch = NewBatch(s, ReturnMessageStatus.Pending, draft, s.Line);
        batch.WpfCustomerId = anchor;
        await s.Kit.WithDbAsync(db =>
        {
            db.ReturnBatches.Add(batch);
            return Task.CompletedTask;
        });

        var sender = new FakeSender();
        await RunAsync(sender, ApprovedCatalog(), new TestClock());

        sender.Templates.Should().ContainSingle().Which.To.Should().Be(s.Recipient, "çapa telefonsuz, kişinin izinli telefonu");
        (await BatchAsync(s, batch.Id)).MessageStatus.Should().Be(ReturnMessageStatus.Sent);
    }

    /// <summary>Kişinin telefonu yalnız silinmiş (KVKK) üyedeyse mesaj gitmez: kopyaya düşer.</summary>
    [Fact]
    public async Task Silinmis_uyenin_telefonu_kullanilmaz()
    {
        var s = await SeedAsync();
        var anchor = await GroupWithAsync(s, purgeCustomer: true);
        var draft = RefundDraft();
        var batch = NewBatch(s, ReturnMessageStatus.Pending, draft, s.Line);
        batch.WpfCustomerId = anchor;
        await s.Kit.WithDbAsync(db =>
        {
            db.ReturnBatches.Add(batch);
            return Task.CompletedTask;
        });

        var sender = new FakeSender();
        await RunAsync(sender, ApprovedCatalog(), new TestClock());

        sender.Templates.Should().BeEmpty("silinmiş üyeden telefon alınmaz");
        await AssertCopyOnlyAsync(s, batch.Id, draft);
    }

    // ── Yardımcılar ──────────────────────────────────────────────────────────

    /// <summary>
    /// <see cref="Setup.Customer"/>'ı (izinli telefonlu) yeni bir grupta telefonsuz, izinli ve canlı bir çapa satırıyla
    /// birleştirir; istenirse müşteriyi silinmiş işaretler (telefonu ve izni yerinde kalır). Çapanın Id'si döner.
    /// </summary>
    private static async Task<Guid> GroupWithAsync(Setup s, bool purgeCustomer)
    {
        var group = $"g{Guid.NewGuid():N}";
        var anchor = Guid.NewGuid();
        await s.Kit.WithDbAsync(async db =>
        {
            var customer = await db.WpfCustomerProjections.SingleAsync(p => p.LicenseId == s.Kit.LicenseId && p.Id == s.Customer);
            customer.GroupId = group;
            if (purgeCustomer) customer.PurgedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = anchor,
                LicenseId = s.Kit.LicenseId,
                Platform = "youtube",
                Username = Generated("u"),
                GroupId = group,
                WhatsAppConsent = true,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        });
        return anchor;
    }

    private sealed record Line(Guid AccountId, string WabaId, string PhoneNumberId);

    private sealed record Setup(Kit Kit, Guid Customer, string Recipient, Line? Line);

    private static string Generated(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    /// <summary>G07 ve G09: 1000 ₺ değişim, hata müşteride, 150 ₺ dönüş ücreti; kart kayıttan önce 0 ₺.</summary>
    private static ReturnMessageDraft ExchangeDraft()
    {
        PricedReturnLine[] lines = [new(ReturnKind.Exchange, Cancelled: false, RefundDamaged: null, EligibleAmount: 1000m)];
        var totals = ReturnPricing.Calculate(lines, ourFault: false, fee: 150m);
        totals.Should().Be(new ReturnTotals(1000m, 150m, 850m));
        return ReturnMessage.Build(lines, totals, cardBalance: totals.Credit)!;
    }

    /// <summary>G07 ve G09: değişimsiz 1000 ₺ iade, hata müşteride, 150 ₺ dönüş ücreti → +850 ₺.</summary>
    private static ReturnMessageDraft RefundDraft()
    {
        PricedReturnLine[] lines = [new(ReturnKind.Refund, Cancelled: false, RefundDamaged: null, EligibleAmount: 1000m)];
        var totals = ReturnPricing.Calculate(lines, ourFault: false, fee: 150m);
        var draft = ReturnMessage.Build(lines, totals, cardBalance: totals.Credit)!;
        draft.Template.Name.Should().Be(ReturnMessage.RefundTemplate);
        return draft;
    }

    /// <summary>G07 ve G09: parası verilmeyen hasarlı satır, alacaksız paket → parametresiz hasar şablonu.</summary>
    private static ReturnMessageDraft DamagedDraft()
    {
        PricedReturnLine[] lines = [new(ReturnKind.Damaged, Cancelled: false, RefundDamaged: false, EligibleAmount: 1000m)];
        var totals = ReturnPricing.Calculate(lines, ourFault: false, fee: 150m);
        totals.Credit.Should().Be(0m);
        var draft = ReturnMessage.Build(lines, totals, cardBalance: 0m)!;
        draft.Template.Name.Should().Be(ReturnMessage.DamagedTemplate);
        return draft;
    }

    /// <summary>Lisans (Mod Off), WhatsApp izni olan müşteri (telefon yerel yazımla) ve istenirse etkin hat.</summary>
    private async Task<Setup> SeedAsync(bool withLine = true)
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        var national = TestPhone.NewNational();
        var customer = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = customer,
                LicenseId = kit.LicenseId,
                Platform = "youtube",
                Username = Generated("u"),
                Phone = "0" + national,
                WhatsAppConsent = true,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });
        var line = withLine ? await ConnectLineAsync(kit.LicenseId) : null;
        return new Setup(kit, customer, "90" + national, line);
    }

    /// <summary>Lisansın hattını bağlar ya da aynı satırı günceller (<see cref="WhatsAppAccountService.UpsertAsync"/>).</summary>
    private async Task<Line> ConnectLineAsync(Guid licenseId, string? wabaId = null)
    {
        using var scope = _factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<WhatsAppAccountService>();
        var result = await accounts.UpsertAsync(
            licenseId,
            new WhatsAppAccountUpsert(
                wabaId ?? Generated("waba"), Generated("pn"), TestPhone.NewE164(), Generated("wa"), null, null),
            CancellationToken.None);
        result.Ok.Should().BeTrue();
        return new Line(result.Account!.Id, result.Account.WabaId, result.Account.PhoneNumberId);
    }

    /// <summary>Hesabı siler, aynı WABA ve numarayla yeni kimlikli hesap açar.</summary>
    private async Task<Line> ReplaceAccountAsync(Setup s, Line current)
    {
        await s.Kit.WithDbAsync(async db => db.WhatsAppAccounts.Remove(
            await db.WhatsAppAccounts.SingleAsync(a => a.Id == current.AccountId)));
        var fresh = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<WhatsAppAccountService>();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WhatsAppAccounts.Add(new WhatsAppAccount
            {
                Id = fresh,
                LicenseId = s.Kit.LicenseId,
                WabaId = current.WabaId,
                PhoneNumberId = current.PhoneNumberId,
                DisplayPhoneNumber = TestPhone.NewE164(),
                AccessTokenProtected = accounts.ProtectToken(Generated("wa")),
                Status = "active",
                ConnectedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        return current with { AccountId = fresh };
    }

    private Task<Line> CurrentLineAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.WhatsAppAccounts.AsNoTracking()
            .Where(a => a.LicenseId == s.Kit.LicenseId)
            .Select(a => new Line(a.Id, a.WabaId, a.PhoneNumberId))
            .SingleAsync());

    /// <summary>G28'in sakladığı biçimde paket: tutarlar, sabit metin, şablon ve beklenen hat.</summary>
    private static ReturnBatch NewBatch(
        Setup s, ReturnMessageStatus? status, ReturnMessageDraft? draft, Line? sender, Guid? id = null) => new()
    {
        LicenseId = s.Kit.LicenseId,
        Id = id ?? Guid.NewGuid(),
        WpfCustomerId = s.Customer,
        CreatedAt = DateTimeOffset.UtcNow,
        OurFault = false,
        ShippingFee = 150m,
        SettingsVersion = 1,
        Original = 1000m,
        ReturnFee = 150m,
        Credit = 850m,
        StockDelta = 1,
        MessageText = draft?.Text,
        TemplateName = draft?.Template.Name,
        TemplateLanguageCode = draft?.Template.LanguageCode,
        TemplateParams = draft?.Template.BodyParams.ToArray(),
        SenderAccountId = sender?.AccountId,
        SenderWabaId = sender?.WabaId,
        SenderPhoneNumberId = sender?.PhoneNumberId,
        MessageStatus = status,
    };

    private static async Task<Guid> SeedBatchAsync(
        Setup s, ReturnMessageStatus? status, ReturnMessageDraft? draft, Line? sender)
    {
        var batch = NewBatch(s, status, draft, sender);
        await s.Kit.WithDbAsync(db =>
        {
            db.ReturnBatches.Add(batch);
            return Task.CompletedTask;
        });
        return batch.Id;
    }

    /// <summary>Değişim paketi ve kaynak siparişin açık notu; paket kaydın hattıyla Pending.</summary>
    private static async Task<(Guid Batch, Guid Note)> SeedBatchWithNoteAsync(Setup s, ReturnMessageDraft draft)
    {
        var source = await s.Kit.SeedOrderAsync(null, o =>
        {
            o.CustomerId = s.Customer.ToString("N");
            o.Price = 1000m;
        });
        var batch = NewBatch(s, ReturnMessageStatus.Pending, draft, s.Line);
        var note = new PendingExchange
        {
            LicenseId = s.Kit.LicenseId,
            Id = Guid.NewGuid(),
            BatchId = batch.Id,
            SourceOrderId = source.Id,
            WpfCustomerId = s.Customer,
            ProductId = Guid.NewGuid(),
            ProductVariantId = Guid.NewGuid(),
            Size = "L",
            CreatedAt = batch.CreatedAt,
            Status = PendingExchangeStatus.Open,
        };
        await s.Kit.WithDbAsync(db =>
        {
            db.ReturnBatches.Add(batch);
            db.PendingExchanges.Add(note);
            return Task.CompletedTask;
        });
        return (batch.Id, note.Id);
    }

    private async Task<PendingExchangeStatus> CloseAsync(Setup s, Guid note, PendingExchangeStatus status)
    {
        using var scope = _factory.Services.CreateScope();
        var service = ActivatorUtilities.CreateInstance<PendingExchangeService>(scope.ServiceProvider);
        return await service.CloseAsync(s.Kit.LicenseId, note, status, null, CancellationToken.None);
    }

    private static Task<PendingExchangeStatus> NoteStatusAsync(Setup s, Guid note) =>
        s.Kit.ReadDbAsync(db => db.PendingExchanges.AsNoTracking()
            .Where(p => p.LicenseId == s.Kit.LicenseId && p.Id == note)
            .Select(p => p.Status)
            .SingleAsync());

    /// <summary>Müşterinin bakiye kartını verilen tutara getirir.</summary>
    private static Task SetCardAsync(Setup s, decimal balance) =>
        s.Kit.WithDbAsync(async db =>
        {
            var card = await db.CustomerBalances
                .SingleOrDefaultAsync(c => c.LicenseId == s.Kit.LicenseId && c.WpfCustomerId == s.Customer);
            if (card is null)
            {
                db.CustomerBalances.Add(new CustomerBalance
                {
                    Id = Guid.NewGuid(),
                    LicenseId = s.Kit.LicenseId,
                    WpfCustomerId = s.Customer,
                    Balance = balance,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
                return;
            }
            card.Balance = balance;
            card.UpdatedAt = DateTimeOffset.UtcNow;
        });

    private static Task<ReturnBatch> BatchAsync(Setup s, Guid id) =>
        s.Kit.ReadDbAsync(db => db.ReturnBatches.AsNoTracking()
            .SingleAsync(b => b.LicenseId == s.Kit.LicenseId && b.Id == id));

    private static Task<int> WaMessageCountAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.WaMessages.CountAsync(m => m.LicenseId == s.Kit.LicenseId));

    private static async Task AssertCopyOnlyAsync(Setup s, Guid id, ReturnMessageDraft draft)
    {
        var batch = await BatchAsync(s, id);
        batch.MessageStatus.Should().Be(ReturnMessageStatus.CopyOnly);
        batch.MessageText.Should().Be(draft.Text);
        batch.TemplateParams.Should().Equal(draft.Template.BodyParams);
        batch.ProviderMessageId.Should().BeNull();
    }

    /// <summary>
    /// Kapsamın bağlamı ve sahte göndericiyle mesajlaşma servisi. Hesap servisi DI'ın veri korumasını kullanır: hattın
    /// erişim değeri <see cref="ConnectLineAsync"/>'te aynı korumayla saklandı.
    /// </summary>
    private static (WhatsAppAccountService Accounts, WhatsAppMessagingService Messaging) Messaging(
        IServiceScope scope, IWhatsAppSender sender, WhatsAppOptions? options = null)
    {
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue("sahiplenme koşullu güncellemedir; yarış gerçek SQL Server ister");
        var accounts = new WhatsAppAccountService(
            db, scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>(),
            Options.Create(options ?? new WhatsAppOptions()));
        return (accounts, new WhatsAppMessagingService(
            db, sender, accounts, NullLogger<WhatsAppMessagingService>.Instance));
    }

    /// <summary>Bir çalışan: kendi kapsamı, yani kendi bağlamı ve bağlantısı.</summary>
    private async Task RunAsync(
        FakeSender sender, FakeCatalog catalog, TestClock clock, WhatsAppOptions? options = null)
    {
        using var scope = _factory.Services.CreateScope();
        var (accounts, messaging) = Messaging(scope, sender, options);
        var job = ActivatorUtilities.CreateInstance<ReturnNotificationJob>(
            scope.ServiceProvider, accounts, (IWhatsAppTemplateCatalog)catalog, messaging, (TimeProvider)clock);
        await job.RunAsync(CancellationToken.None);
    }

    private static string Render(string body, IReadOnlyList<string> parameters)
    {
        var text = body;
        for (var i = 0; i < parameters.Count; i++)
            text = text.Replace("{{" + (i + 1) + "}}", parameters[i], StringComparison.Ordinal);
        return text;
    }

    private static WabaTemplate Approved(string name, string body) => new(
        Id: Guid.NewGuid().ToString("N"),
        Name: name,
        Language: ReturnMessage.LanguageCode,
        Category: "UTILITY",
        Status: "APPROVED",
        HeaderText: null,
        BodyText: body,
        FooterText: null,
        Buttons: [],
        ParameterCount: WhatsAppTemplateShape.CountBodyParams(body).Count,
        ParameterExamples: [],
        UnsupportedReason: null,
        RejectedReason: null);

    /// <summary>G09'un sahip onaylı üç şablonu Meta'da onaylı.</summary>
    private static FakeCatalog ApprovedCatalog()
    {
        var catalog = new FakeCatalog();
        catalog.Approved.Add(Approved(ReturnMessage.ExchangeTemplate, ReturnMessage.ExchangeBody));
        catalog.Approved.Add(Approved(ReturnMessage.RefundTemplate, ReturnMessage.RefundBody));
        catalog.Approved.Add(Approved(ReturnMessage.DamagedTemplate, ReturnMessage.DamagedBody));
        return catalog;
    }

    /// <summary>İade ve hasar şablonları onaylı; değişim şablonu verilen hâliyle ya da hiç yok.</summary>
    private static FakeCatalog CatalogWithExchange(WabaTemplate? exchange)
    {
        var catalog = new FakeCatalog();
        catalog.Approved.Add(Approved(ReturnMessage.RefundTemplate, ReturnMessage.RefundBody));
        catalog.Approved.Add(Approved(ReturnMessage.DamagedTemplate, ReturnMessage.DamagedBody));
        if (exchange is not null) catalog.Approved.Add(exchange);
        return catalog;
    }

    /// <summary>Meta'yı sorarken duran katalog: <c>Stalled</c> çalışan sahiplendikten sonra tamamlanır.</summary>
    private static (TaskCompletionSource Stalled, TaskCompletionSource Resume, FakeCatalog Catalog) StallingCatalog()
    {
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = ApprovedCatalog();
        catalog.OnList = async () =>
        {
            stalled.TrySetResult();
            await resume.Task.WaitAsync(Wait);
        };
        return (stalled, resume, catalog);
    }

    private static DbUpdateException SaveFailure() =>
        new("kayıt düştü", SqlExceptionFactory.Create(1205, "Transaction was deadlocked."));

    private sealed record SentTemplate(string PhoneNumberId, string To, WhatsAppTemplate Template);

    /// <summary>Graph'a gitmeyen sağlayıcı: şablon çağrılarını ve kabul edilen ileti kimliklerini kaydeder.</summary>
    private sealed class FakeSender : IWhatsAppSender
    {
        private readonly ConcurrentQueue<SentTemplate> _templates = new();
        private readonly ConcurrentQueue<string> _accepted = new();

        public Func<Task<WhatsAppSendResult>>? Respond { get; init; }

        public IReadOnlyList<SentTemplate> Templates => _templates.ToArray();

        public IReadOnlyList<string> Accepted => _accepted.ToArray();

        public Task<WhatsAppSendResult> SendTextAsync(
            WhatsAppSendContext ctx, string toPhoneE164, string text, CancellationToken ct = default) =>
            throw new InvalidOperationException("İade bildirimi serbest metin göndermez.");

        public async Task<WhatsAppSendResult> SendTemplateAsync(
            WhatsAppSendContext ctx, string toPhoneE164, WhatsAppTemplate template, CancellationToken ct = default)
        {
            _templates.Enqueue(new SentTemplate(ctx.PhoneNumberId, toPhoneE164, template));
            var result = Respond is null
                ? WhatsAppSendResult.Success($"wamid.{Guid.NewGuid():N}")
                : await Respond();
            if (result.Ok) _accepted.Enqueue(result.MessageId!);
            return result;
        }
    }

    /// <summary>Meta'nın onaylı şablon listesi; çağrıları sayar, istenirse çağrının içinde bekler.</summary>
    private sealed class FakeCatalog : IWhatsAppTemplateCatalog
    {
        private int _calls;

        public List<WabaTemplate> Approved { get; } = new();

        public Func<Task>? OnList { get; set; }

        /// <summary>Doluysa liste alınamaz (Graph hatası); onaylı şablonlar dönmez.</summary>
        public GraphResult<IReadOnlyList<WabaTemplate>>? Failure { get; init; }

        public int Calls => Volatile.Read(ref _calls);

        public async Task<GraphResult<IReadOnlyList<WabaTemplate>>> ListApprovedAsync(
            string wabaId, string access, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (OnList is { } hook) await hook();
            return Failure ?? GraphResult<IReadOnlyList<WabaTemplate>>.Success(Approved.ToList());
        }

        public Task<GraphResult<IReadOnlyList<WabaTemplate>>> ListAllAsync(
            string wabaId, string access, CancellationToken ct) => throw new NotSupportedException();

        public Task<GraphResult<WhatsAppTemplateCreated>> CreateAsync(
            string wabaId, string access, string name, string category, string language,
            WhatsAppTemplateDraft draft, CancellationToken ct) => throw new NotSupportedException();

        public Task<GraphResult<bool>> UpdateAsync(
            string templateId, string access, WhatsAppTemplateDraft draft, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<GraphResult<bool>> DeleteAsync(
            string wabaId, string access, string templateId, string name, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>Elle ilerletilen saat; iş yalnız <see cref="TimeProvider.GetUtcNow"/>'u okur.</summary>
    private sealed class TestClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
