using System.Net;
using FluentAssertions;
using Hangfire;
using Hangfire.Storage.Monitoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Geç yazım süpürmesinin kalıcı yedeği önce (bütün dal düzeltmesi W8A madde 3, w8 incelemesi R1-2), InMemory: düzeltmenin
/// commit'inden hemen sonra süpürme Hangfire'a zamanlanır, Shopper dekontlarının yeniden türetilmesinden ÖNCE; sonra yeniden
/// türetme, sonra hemen süpürme. Yeniden türetme bir dekont kesmesinin satır kilidinde bekleyebilir; süreç o sırada ölse de iş
/// kuyruktadır. Zamanlama Hangfire'ın test deposundan okunur (<c>UsernameFixSweepJobTests</c>'in yolu). Kapatma anahtarı
/// açıktır. Kişisel veri yoktur: adlar kimliklerden üretilir, telefonlar <see cref="TestPhone"/>'dan.
/// </summary>
public sealed class UsernameFixSweepOrderTests : IClassFixture<UsernameFixSweepOrderTests.EnabledFactory>
{
    private readonly EnabledFactory _factory;

    public UsernameFixSweepOrderTests(EnabledFactory factory)
    {
        _factory = factory;
        _factory.Rederive.Disarm();
    }

    /// <summary>Kapatma anahtarı açık <see cref="ApiFactory"/>; yeniden türetme kancası yalnız kurulunca tetiklenir.</summary>
    public sealed class EnabledFactory : ApiFactory
    {
        public RederiveHook Rederive { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [EnabledKey] = "true" };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Rederive);
    }

    /// <summary>Kayıt kancası: verilen dekontu yazan ilk kaydın (InMemory'de dekontun yeniden türetilmesi izlenen yazımdır)
    /// hemen önünde bir kez koşar.</summary>
    public sealed class RederiveHook : SaveChangesInterceptor
    {
        private Guid? _payment;
        private Func<Task>? _action;

        public void Arm(Guid paymentId, Func<Task> action) => (_payment, _action) = (paymentId, action);

        public void Disarm() => (_payment, _action) = (null, null);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_payment is { } id && _action is { } action && eventData.Context!.ChangeTracker.Entries<Payment>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.Id == id))
            {
                Disarm();
                await action();
            }
            return result;
        }
    }

    /// <summary>
    /// Düzeltme R'yi kanıtlayan bekleyen bağı R'ye bağlar; Shopper'ın bağ beklerken gönderdiği dekont commit'ten sonra yeniden
    /// türetilir. Yeniden türetmenin kaydına gelindiğinde gecikmeli süpürme zaten kuyruktadır. Yeniden türetme atar (kanca):
    /// hatası yutulur, yanıt 200 kalır, dekont önceki müşterisinde (boş) kalır, süpürme yine tek kez kuyruktadır.
    /// </summary>
    [Fact]
    public async Task Supurme_dekontlarin_yeniden_turetilmesinden_once_zamanlanir_turetme_atsa_da_kuyrukta()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var shopper = await kit.ShopperAsync(phone);
        var pending = await kit.LinkAsync(shopper, real.Platform, realName, boundTo: null);
        var receipt = await kit.ShopperPaymentAsync(shopper, customerId: null);
        var body = await kit.FixBodyAsync(wrong, real);
        int? scheduledAtRederive = null;
        _factory.Rederive.Arm(receipt, () =>
        {
            scheduledAtRederive = SweepSchedules(wrong.Id).Count;
            return Task.FromException(new InvalidOperationException($"turetme-{Guid.NewGuid():N}"));
        });

        using var resp = await kit.PostFixAsync(wrong.Id, body);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await kit.LinkTargetsAsync(pending)).Should().BeEquivalentTo(new Dictionary<Guid, Guid?> { [pending] = real.Id },
            "ön koşul: bekleyen bağ R'ye bağlandı, Shopper'ın dekontu yeniden türetilir");
        scheduledAtRederive.Should().Be(1, "gecikmeli süpürme dekontların yeniden türetilmesinden önce kuyruğa alındı");
        (await kit.PaymentCustomersAsync(receipt)).Should().BeEquivalentTo(new Dictionary<Guid, Guid?> { [receipt] = null },
            "yeniden türetme düştü: dekont önceki müşterisinde, yanıt değişmedi");
        SweepSchedules(wrong.Id).Should().ContainSingle("yeniden türetme atsa da süpürme kuyrukta");
    }

    /// <summary>T için Hangfire'a zamanlanmış süpürmeler.</summary>
    private List<ScheduledJobDto> SweepSchedules(Guid wrongId) =>
        _factory.Services.GetRequiredService<JobStorage>().GetMonitoringApi().ScheduledJobs(0, 1000)
            .Where(j => j.Value.Job?.Type == typeof(UsernameFixSweepJob) && j.Value.Job.Args.Contains((object)wrongId))
            .Select(j => j.Value)
            .ToList();
}
