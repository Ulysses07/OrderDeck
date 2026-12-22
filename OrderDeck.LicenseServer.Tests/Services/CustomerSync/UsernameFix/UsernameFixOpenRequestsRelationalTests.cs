using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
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
    private RelationalApiFactory _factory = null!;
    private Kit _kit = null!;

    public UsernameFixOpenRequestsRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());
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

    // ── Kurulum ve okuma ─────────────────────────────────────────────────────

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
