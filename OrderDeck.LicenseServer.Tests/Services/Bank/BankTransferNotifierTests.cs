using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Yayıncıya havale bildirimi (banka havalesi spec'i 2026-10-10 §6 "Yayıncıya push"; S3c planı Görev 4, Karar 4-5):
/// <see cref="BankTransferNotifier"/> lisans başına tek bildirim gönderir, gövde yalnız sayı, başlık sabit, data
/// <c>{type=bank-transfer, licenseId}</c>; gönderimden hemen önce hâli yeniden okur, <c>enabled</c> değilse göndermez; okuma ya da
/// gönderim düşerse fırlatmaz, sıradaki lisans yine gider, günlüğe istisnanın yalnız tür adı girer. Her test taze InMemory deposu;
/// banka anahtarı, kimlikler ve işaretler üretilir.
/// </summary>
public sealed class BankTransferNotifierTests
{
    /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
    private static readonly BankOptions Bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    [Fact]
    public async Task Enabled_lisansta_tek_bildirim_sayi_govdede_baslik_sabit_data_iki_anahtar()
    {
        await using var db = NewDb();
        var (license, customer) = await AddLicenseAsync(db);
        var push = new RecordingNotificationSender();

        await Notifier(db, push).NotifyNewAwaitingAsync(new Dictionary<Guid, int> { [license] = 3 }, CancellationToken.None);

        var sent = push.Sent.Should().ContainSingle().Subject;
        sent.CustomerId.Should().Be(customer, "alıcı lisansın kiracısı: bütün cihazları");
        sent.Title.Should().Be("Banka havalesi").And.Be(BroadcasterPushTexts.BankTransferTitle);
        sent.Body.Should().Be("3 havale onay bekliyor", "gövde yalnız sayı: ad ve tutar yok");
        sent.Data.Should().NotBeNull();
        sent.Data!.Keys.Should().BeEquivalentTo(new[] { "type", "licenseId" }, "data tam küme: sayı anahtarı yok");
        sent.Data["type"].Should().Be("bank-transfer").And.Be(BroadcasterPushTexts.BankTransferType);
        sent.Data["licenseId"].Should().Be(license.ToString());
        push.SentToShoppers.Should().BeEmpty();
    }

    [Fact]
    public async Task Iki_lisans_iki_bildirim_sifir_sayi_bildirim_yok()
    {
        await using var db = NewDb();
        var (first, firstCustomer) = await AddLicenseAsync(db);
        var (second, secondCustomer) = await AddLicenseAsync(db);
        var (zero, _) = await AddLicenseAsync(db);
        var push = new RecordingNotificationSender();

        await Notifier(db, push).NotifyNewAwaitingAsync(new Dictionary<Guid, int> { [first] = 1, [second] = 2, [zero] = 0 },
            CancellationToken.None);
        await Notifier(db, push).NotifyNewAwaitingAsync(new Dictionary<Guid, int>(), CancellationToken.None);

        push.Sent.Select(n => (n.CustomerId, n.Body, n.Data!["licenseId"])).Should().BeEquivalentTo(new[]
        {
            (firstCustomer, "1 havale onay bekliyor", first.ToString()),
            (secondCustomer, "2 havale onay bekliyor", second.ToString()),
        }, "lisans başına tek bildirim; sayısı sıfır olan lisansa ve boş sayıma bildirim yok");
        var body = () => BroadcasterPushTexts.BankTransferBody(0);
        body.Should().Throw<ArgumentOutOfRangeException>("bildirilecek soru yokken metin kurulmaz");
    }

    [Theory]
    [InlineData("off")]
    [InlineData("stopped")]
    public async Task Gonderim_aninda_enabled_degilse_gitmez(string hal)
    {
        // Sorular sayıldıktan sonra kapanabilir (kill switch, bağlantının durdurulması): kapanan lisansa bildirim gitmez.
        await using var db = NewDb();
        var (license, _) = await AddLicenseAsync(db, flag: hal != "off",
            connection: hal == "stopped" ? ObifinConnectionStatus.Disabled : ObifinConnectionStatus.Verified);
        var push = new RecordingNotificationSender();
        var log = new LogRecorder();

        await Notifier(db, push, log).NotifyNewAwaitingAsync(new Dictionary<Guid, int> { [license] = 2 }, CancellationToken.None);

        push.Sent.Should().BeEmpty();
        var state = hal == "off" ? BankQuestionState.Off : BankQuestionState.Stopped;
        var entry = log.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Information);
        entry.Message.Should().Be($"Bank transfer push skipped (license={license}, count=2, state={state})");
        entry.Exception.Should().BeNull();
    }

    [Fact]
    public async Task Gonderici_ya_da_okuma_duserse_firlatmaz_sonraki_lisans_yine_gider()
    {
        await using var db = NewDb();
        var (failing, failingCustomer) = await AddLicenseAsync(db);
        var (next, nextCustomer) = await AddLicenseAsync(db);

        // Gönderici kolu: FCM'in serbest metni (işaret) günlüğe girmez, istisna nesnesi logger'a geçirilmez.
        var marker = $"fcm-{Guid.NewGuid():N}";
        var push = new FailingSender(failingCustomer, marker);
        var log = new LogRecorder();

        var send = () => Notifier(db, push, log).NotifyNewAwaitingAsync(
            new Dictionary<Guid, int> { [failing] = 1, [next] = 2 }, CancellationToken.None);

        await send.Should().NotThrowAsync("bildirim hatası işi düşürmez");
        push.Sent.Should().ContainSingle("sıradaki lisans yine gider").Which.CustomerId.Should().Be(nextCustomer);
        var warning = log.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle().Subject;
        warning.Message.Should().Be($"Bank transfer push failed (license={failing}, count=1, error={nameof(HttpRequestException)})")
            .And.NotContain(marker);
        warning.Exception.Should().BeNull("istisnanın iletisi sağlayıcının serbest metnidir");

        // Okuma kolu: iptal edilmiş jetonla her lisansın kapı okuması düşer; yöntem fırlatmaz, gönderim yok, lisans başına uyarı.
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var readPush = new RecordingNotificationSender();
        var readLog = new LogRecorder();

        var read = () => Notifier(db, readPush, readLog).NotifyNewAwaitingAsync(
            new Dictionary<Guid, int> { [failing] = 1, [next] = 2 }, cancelled.Token);

        await read.Should().NotThrowAsync();
        readPush.Sent.Should().BeEmpty();
        var warnings = readLog.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        warnings.Select(w => w.Message).Should().SatisfyRespectively(
            m => m.Should().StartWith($"Bank transfer push failed (license={failing}, count=1, error="),
            m => m.Should().StartWith($"Bank transfer push failed (license={next}, count=2, error="));
        warnings.Should().OnlyContain(w => w.Exception == null);
    }

    private static LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"bank-notifier-{Guid.NewGuid():N}").Options);

    private static BankTransferNotifier Notifier(LicenseDbContext db, INotificationSender push, LogRecorder? log = null) =>
        new(db, push, Options.Create(Bank), log ?? new LogRecorder());

    /// <summary>Lisans (bayrak, 60 gün önceki <c>Since</c>, üretilmiş kiracı) ve Obifin bağlantısı (kaydeder); varsayılanlarla
    /// <c>enabled</c>. Lisans ve kiracı Id'sini döner.</summary>
    private static async Task<(Guid License, Guid Customer)> AddLicenseAsync(LicenseDbContext db, bool flag = true,
        ObifinConnectionStatus connection = ObifinConnectionStatus.Verified)
    {
        var now = DateTimeOffset.UtcNow;
        var license = Guid.NewGuid();
        var customer = Guid.NewGuid();
        db.Licenses.Add(new License
        {
            Id = license, CustomerId = customer, LicenseKey = $"bn-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = flag, BankQuestionsSince = now.AddDays(-60),
        });
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = license, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
            Status = connection, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (license, customer);
    }

    /// <summary>Günlük kayıtlarını toplar: düzey, biçimlenmiş ileti ve logger'a geçirilen istisna
    /// (<c>BankPaymentDecisionServiceTests.StateRecorder</c> deseni).</summary>
    private sealed class LogRecorder : ILogger<BankTransferNotifier>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    /// <summary>Verilen kiracıya gönderimde, iletisinde işaret taşıyan istisna fırlatır (FCM'in serbest metninin yerine); öbür
    /// kiracılara gönderilenleri kaydeder.</summary>
    private sealed class FailingSender(Guid failFor, string marker) : INotificationSender
    {
        private readonly RecordingNotificationSender _recorder = new();

        public IReadOnlyList<RecordingNotificationSender.Notification> Sent => _recorder.Sent;

        public Task SendToCustomerAsync(Guid customerId, string title, string body,
            IReadOnlyDictionary<string, string>? data = null, CancellationToken ct = default)
            => customerId == failFor
                ? throw new HttpRequestException($"FCM gönderimi reddedildi: {marker}")
                : _recorder.SendToCustomerAsync(customerId, title, body, data, ct);

        public Task SendToShoppersAsync(IReadOnlyCollection<Guid> shopperIds, string title, string body,
            IReadOnlyDictionary<string, string>? data = null, CancellationToken ct = default)
            => _recorder.SendToShoppersAsync(shopperIds, title, body, data, ct);
    }
}
