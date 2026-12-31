using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sms;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// Müşteri kartındaki "SMS istemiyor" eylemi: müşteri yayıncıya SMS istemediğini söyledi, yayıncı onaylayınca
/// ret kuyruğa yazılır ve hemen gönderilir; kart reddin durumunu sunucudan okur. Kartta izni geri açan bir
/// eylem yoktur — onay yalnız kişinin kendi eylemiyle (kayıt formu, uygulamaya kayıt) verilir.
/// </summary>
public sealed class CustomerDetailSmsRevocationTests : IDisposable
{
    private sealed class FakeLicense : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey { get; set; }
    }

    /// <summary>Onay çekmecesini açmadan cevaplar; kaç kez sorulduğunu sayar.</summary>
    private sealed class AnsweringDrawers(bool answer) : IDrawerService
    {
        public int Asked { get; private set; }

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent)
        {
            Asked++;
            return Task.FromResult(answer);
        }

        public bool CloseTop() => false;
    }

    private readonly InMemorySqlite _db = new();
    private readonly FakeSmsRevocationServer _server = new();
    private readonly SmsRevocationQueueRepository _queue;
    private readonly CustomerRepository _customers;

    public CustomerDetailSmsRevocationTests()
    {
        new MigrationRunner(_db).Run();
        _queue = new SmsRevocationQueueRepository(_db);
        _customers = new CustomerRepository(_db);
    }

    public void Dispose() => _db.Dispose();

    private CustomerDetailViewModel Build(IDrawerService drawers, bool withLicense = true)
    {
        var clock = new Mock<IClock>();
        clock.Setup(c => c.UnixNow()).Returns(1_800_000_000L);
        var sessions = new SessionRepository(_db);
        var labels = new LabelRepository(_db);
        var customerSvc = new CustomerService(_customers, sessions, labels, clock.Object);
        var labelSvc = new LabelService(labels, customerSvc, _db, clock.Object);
        var api = _server.Client();
        var revocations = new SmsRevocationService(api, _queue,
            new FakeLicense { CurrentLicenseKey = withLicense ? _server.LicenseKey : null }, clock.Object,
            NullLogger<SmsRevocationService>.Instance);
        return new CustomerDetailViewModel(_customers, labels, labelSvc, new GiveawayRepository(_db),
            new StreamSessionService(sessions, clock.Object), api, drawers: drawers,
            smsRevocations: revocations);
    }

    private string SeedCustomer(string? phone, string username = "ornek.musteri")
    {
        var id = Guid.NewGuid().ToString("N");
        _customers.Insert(new Customer(id, "instagram", username, "Örnek", null,
            100, 200, false, null, null, 0, 0m, null, null, phone));
        return id;
    }

    private static async Task<CustomerDetailViewModel> OpenAsync(CustomerDetailViewModel vm, string customerId)
    {
        vm.Load(customerId).Should().BeTrue();
        await vm.ReloadSmsRevocationAsync();
        return vm;
    }

    [Fact]
    public async Task Onaylanan_ret_sunucuya_gider_ve_kart_reddi_gosterir()
    {
        var phone = TestPhone.NewE164();
        var drawers = new AnsweringDrawers(answer: true);
        var vm = await OpenAsync(Build(drawers), SeedCustomer(phone));
        vm.SmsRevocation!.Status.Should().Be(SmsRevocationCardStatus.NotRevoked);
        vm.RevokeSmsCommand.CanExecute(null).Should().BeTrue();

        await vm.RevokeSmsCommand.ExecuteAsync(null);

        drawers.Asked.Should().Be(1, "ret geri alınamaz; önce onay sorulur");
        _server.Recorded.Values.Should().ContainSingle().Which.Phone.Should().Be(phone);
        vm.SmsRevocation!.Status.Should().Be(SmsRevocationCardStatus.Revoked);
        vm.RevokeSmsCommand.CanExecute(null).Should().BeFalse("aynı ret ikinci kez girilmez");
    }

    [Fact]
    public async Task Onaylanmayan_ret_hicbir_sey_yazmaz()
    {
        var phone = TestPhone.NewE164();
        var vm = await OpenAsync(Build(new AnsweringDrawers(answer: false)), SeedCustomer(phone));

        await vm.RevokeSmsCommand.ExecuteAsync(null);

        _server.RecordAttempts.Should().BeEmpty();
        _queue.FindByPhone(_server.LicenseKey, phone).Should().BeNull();
        vm.SmsRevocation!.Status.Should().Be(SmsRevocationCardStatus.NotRevoked);
    }

    [Fact]
    public async Task Cevrimdisi_girilen_ret_kuyrukta_bekler_ve_kart_bunu_gosterir()
    {
        var phone = TestPhone.NewE164();
        var vm = await OpenAsync(Build(new AnsweringDrawers(answer: true)), SeedCustomer(phone));
        _server.Offline = true;

        await vm.RevokeSmsCommand.ExecuteAsync(null);

        _queue.FindByPhone(_server.LicenseKey, phone).Should().NotBeNull("bağlantı yokken ret kaybolmaz");
        vm.SmsRevocation!.Status.Should().Be(SmsRevocationCardStatus.Pending);
        vm.RevokeSmsCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Baska_yerden_gelmis_reddi_gosterir_ve_eylemi_kapatir()
    {
        var phone = TestPhone.NewE164();
        _server.Revoked[phone] = DateTimeOffset.FromUnixTimeSeconds(1_799_000_000);

        var vm = await OpenAsync(Build(new AnsweringDrawers(answer: true)), SeedCustomer(phone));

        vm.SmsRevocation!.Status.Should().Be(SmsRevocationCardStatus.Revoked);
        vm.RevokeSmsCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Cep_olmayan_numarada_eylem_kapali()
    {
        var vm = await OpenAsync(Build(new AnsweringDrawers(answer: true)), SeedCustomer(TestPhone.Digits(7)));

        vm.SmsRevocation!.Status.Should().Be(SmsRevocationCardStatus.InvalidPhone);
        vm.RevokeSmsCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Lisans_secili_degilken_ret_kuyruga_girmez_ve_kart_numarayi_suclamaz()
    {
        var phone = TestPhone.NewE164();
        var vm = await OpenAsync(Build(new AnsweringDrawers(answer: true), withLicense: false), SeedCustomer(phone));
        vm.SmsRevocation!.Status.Should().Be(SmsRevocationCardStatus.Unknown);

        await vm.RevokeSmsCommand.ExecuteAsync(null);

        _queue.FindByPhone(_server.LicenseKey, phone).Should().BeNull();
        _server.RecordAttempts.Should().BeEmpty();
        vm.SmsRevocation!.Status.Should().Be(SmsRevocationCardStatus.Unknown,
            "kuyruğa alınamamasının nedeni numara değil seçili lisansın olmaması");
    }

    [Fact]
    public async Task Telefonsuz_kartta_sms_bolumu_yok()
    {
        var vm = await OpenAsync(Build(new AnsweringDrawers(answer: true)), SeedCustomer(phone: null));

        vm.IsSmsRevocationAvailable.Should().BeFalse();
        vm.RevokeSmsCommand.CanExecute(null).Should().BeFalse();
        _server.StatusCalls.Should().Be(0);
    }

    [Fact]
    public async Task Numarayi_veren_hesap_kart_acikken_kisiden_ayrildiysa_ret_yazilmaz_ve_kart_yenilenir()
    {
        // Açılan hesabın telefonu yok; kartın numarası kişinin öbür hesabından gelir (kişi kapsamı). O hesap kart
        // açıkken kişiden ayrılır (ör. başka bilgisayardaki Ayır senkronla iner); kart telefonu kendiliğinden
        // yeniden hesaplamaz.
        var phone = TestPhone.NewE164();
        var opened = SeedCustomer(phone: null, username: "a");
        var lender = SeedCustomer(phone, username: "b");
        var groupId = Guid.NewGuid().ToString("N");
        _customers.SetGroupId(opened, groupId);
        _customers.SetGroupId(lender, groupId);
        var drawers = new AnsweringDrawers(answer: true);
        var vm = await OpenAsync(Build(drawers), opened);
        vm.Phone.Should().Be(phone);
        vm.PhoneSource.Should().Be("(@b kaydından)");
        vm.RevokeSmsCommand.CanExecute(null).Should().BeTrue();

        _customers.UnmergeGroup(groupId);
        await vm.RevokeSmsCommand.ExecuteAsync(null);

        drawers.Asked.Should().Be(1);
        _queue.FindByPhone(_server.LicenseKey, phone).Should().BeNull("numara artık kartın kişisinin değil");
        _server.RecordAttempts.Should().BeEmpty();
        vm.Phone.Should().BeNull("kart güncel kişiyi gösterir: açılan hesabın telefonu yok");
        vm.PhoneSource.Should().BeNull();
        vm.IsSmsRevocationAvailable.Should().BeFalse();
        vm.SmsRevocation.Should().BeNull();
        vm.RevokeSmsCommand.CanExecute(null).Should().BeFalse();
        vm.Identities.Should().ContainSingle("ayrılan hesap kartta görünmez");
    }
}
