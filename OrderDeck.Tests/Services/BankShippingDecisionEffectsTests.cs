using Dapper;
using Microsoft.Extensions.Logging;
using Moq;
using OrderDeck.App.Services;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.Fakes;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.Services;

public sealed class BankShippingDecisionEffectsTests : IDisposable
{
    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _customers;
    private readonly IBankStateSource _state;
    private readonly BankStateObservation _scope = new(
        Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(),
        new BankCountDto(true, false, false, 0, 0, null, 0, 1, false, WpfScopeVerified: true),
        SupportsShipmentSubset: true, ObservedAt: DateTimeOffset.UtcNow, LicenseGeneration: 1);
    private BankStateObservation? _currentScope;
    private readonly List<(string CustomerId, decimal Pool)> _opened = [];

    public BankShippingDecisionEffectsTests()
    {
        new MigrationRunner(_db).Run();
        _customers = new CustomerRepository(_db);
        _currentScope = _scope;
        var state = new Mock<IBankStateSource>();
        state.Setup(s => s.IsBankPostIdentityCurrent(It.IsAny<BankStateObservation>(), It.IsAny<DbWrite?>()))
            .Returns((BankStateObservation expected, DbWrite? _) =>
                BankShippingStepsViewModel.IsScopeCurrent(expected, _currentScope));
        _state = state.Object;
    }

    [Fact]
    public void Tekrar_cevap_kazandin_mesajini_ikinci_kez_acmaz()
    {
        var sut = CreateEffects();
        var requestId = Guid.NewGuid();
        var customer = AddCustomer();
        var response = Result(customer.Id);

        Assert.Null(sut.Apply(_scope, requestId, response));
        _currentScope = _scope with { ObservedAt = _scope.ObservedAt.AddSeconds(30) };
        Assert.Null(sut.Apply(_scope, requestId, response with { CustomerKey = AddCustomer().Id, ShippedPool = 790m }));

        Assert.Equal((customer.Id, response.ShippedPool!.Value), Assert.Single(_opened));
    }

    [Theory]
    [InlineData(24875)]
    [InlineData(0)]
    public void Uygulanan_karar_cevaptaki_musteri_ve_havuzu_kullanir(int poolInCents)
    {
        AddCustomer();
        var customer = AddCustomer();
        var pool = poolInCents / 100m;
        var response = Result(customer.Id) with { ShippedPool = pool };

        Assert.Null(CreateEffects().Apply(_scope, Guid.NewGuid(), response));

        Assert.Equal((customer.Id, pool), Assert.Single(_opened));
    }

    [Fact]
    public void Kazandin_mesaji_acik_havuz_yerine_kargolanan_dosyalarin_tutarini_kullanir()
    {
        var customer = AddCustomer();
        var response = Result(customer.Id) with { Pool = 0m, ShippedPool = 1100m };

        Assert.Null(CreateEffects().Apply(_scope, Guid.NewGuid(), response));

        Assert.Equal((customer.Id, 1100m), Assert.Single(_opened));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Kargolanan_tutar_dogrulanmazsa_whatsapp_acilmaz_ve_nedeni_gosterilir(bool negative)
    {
        var customer = AddCustomer();
        var response = Result(customer.Id) with { Pool = 0m, ShippedPool = negative ? -1m : null };

        var notice = CreateEffects().Apply(_scope, Guid.NewGuid(), response);

        Assert.Empty(_opened);
        Assert.Contains("tutar", notice);
    }

    [Theory]
    [InlineData("recipient-pays")]
    [InlineData("ship-now")]
    public void Musteri_cozulurken_hesap_degismisse_yan_etki_uygulanmaz(string decision)
    {
        var customer = AddCustomer();
        Mock.Get(_state).SetupSequence(s => s.IsBankPostIdentityCurrent(_scope, null))
            .Returns(true)
            .Returns(false);

        var response = Result(customer.Id) with { Decision = decision };

        Assert.Null(CreateEffects().Apply(_scope, Guid.NewGuid(), response));
        Assert.False(_customers.GetById(customer.Id)!.RecipientPaysActive);
        Assert.Empty(_opened);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("auth-generation")]
    [InlineData("replica")]
    public void WhatsApp_ayar_okumasindan_sonra_acilis_aninda_kapsami_dogrular(string? scopeChange)
    {
        var customer = AddCustomer(TestPhone.NewE164());
        var launcher = new FakeUrlLauncher();
        var settings = new AppSettings();
        settings.Payment.ShippingWonTemplate = "Tebrikler {ad}, {kumulatif_tutar} TL!";
        var path = Path.Combine(Path.GetTempPath(), $"orderdeck-bank-shipping-{Guid.NewGuid():N}.json");
        var settingsRead = false;
        try
        {
            File.WriteAllText(path, "{");
            new SettingsStore(path + ".bak").Save(settings);
            var store = new SettingsStore(path, new SettingsReadLogger(() =>
            {
                settingsRead = true;
                _currentScope = scopeChange switch
                {
                    "auth-generation" => _scope with { AuthGeneration = _scope.AuthGeneration + 1 },
                    "replica" => _scope with { ReplicaId = Guid.NewGuid() },
                    _ => _scope,
                };
            }));
            using var http = new HttpClient(new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Empty(404)));
            var payments = new PaymentRequestService(store, new WhatsAppMessageBuilder(), launcher,
                new LicenseApiClient(http, new LicenseTokenStore()), Mock.Of<ICurrentLicenseProvider>(),
                new InMemoryPaymentJobStore(), LocalShipping.Of(settings));
            var effects = new BankShippingDecisionEffects(_state, _customers, payments);

            var notice = effects.Apply(_scope, Guid.NewGuid(), Result(customer.Id));

            Assert.True(settingsRead);
            Assert.Null(notice);
            Assert.Equal(scopeChange is null ? 1 : 0, launcher.LaunchedUrls.Count);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }

    private sealed class SettingsReadLogger(Action afterBackupRead) : ILogger<SettingsStore>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) afterBackupRead();
        }
    }

    [Theory]
    [InlineData("account")]
    [InlineData("auth")]
    [InlineData("license")]
    [InlineData("license-generation")]
    [InlineData("replica")]
    [InlineData("unverified")]
    [InlineData("missing")]
    public void Diger_hesaba_gelen_gec_cevap_yan_etki_uretmez(string change)
    {
        var sut = CreateEffects();
        var customer = AddCustomer();
        var requestId = Guid.NewGuid();
        _currentScope = change switch
        {
            "account" => _scope with { AccountId = Guid.NewGuid() },
            "auth" => _scope with { AuthGeneration = _scope.AuthGeneration + 1 },
            "license" => _scope with { LicenseId = Guid.NewGuid() },
            "license-generation" => _scope with { LicenseGeneration = _scope.LicenseGeneration + 1 },
            "replica" => _scope with { ReplicaId = Guid.NewGuid() },
            "unverified" => _scope with { Bank = _scope.Bank! with { WpfScopeVerified = false } },
            "missing" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };

        Assert.Null(sut.Apply(_scope, requestId, Result(customer.Id)));
        Assert.Null(sut.Apply(_scope, Guid.NewGuid(), Result(customer.Id) with { Decision = "recipient-pays" }));
        Assert.Empty(_opened);
        Assert.False(_customers.GetById(customer.Id)!.RecipientPaysActive);

        if (_currentScope is { Bank.WpfScopeVerified: true } current)
        {
            Assert.Null(sut.Apply(current, requestId, Result(customer.Id)));
            Assert.Single(_opened);
        }
    }

    [Fact]
    public void Yeni_oturumda_ayni_istek_kimligi_yeni_kapsama_aittir()
    {
        var sut = CreateEffects();
        var requestId = Guid.NewGuid();
        var first = AddCustomer();
        var second = AddCustomer();
        var nextScope = _scope with { AuthGeneration = _scope.AuthGeneration + 1 };

        Assert.Null(sut.Apply(_scope, requestId, Result(first.Id)));
        _currentScope = nextScope;
        Assert.Null(sut.Apply(nextScope, requestId, Result(second.Id)));

        Assert.Collection(_opened, item => Assert.Equal(first.Id, item.CustomerId),
            item => Assert.Equal(second.Id, item.CustomerId));
    }

    [Fact]
    public void Zaten_kargolanmis_cevap_bayrak_yazmaz()
    {
        var sut = CreateEffects();
        var customer = AddCustomer();
        var response = Result(customer.Id) with { Shipped = true, Decision = "recipient-pays" };

        Assert.Null(sut.Apply(_scope, Guid.NewGuid(), response));
        Assert.Null(sut.Apply(_scope, Guid.NewGuid(), response with { Decision = "ship-now" }));

        Assert.False(_customers.GetById(customer.Id)!.RecipientPaysActive);
        Assert.Empty(_opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Alici_odemeli_cevap_guncel_musteri_bayragini_bir_kez_kurar(bool stored)
    {
        var sut = CreateEffects();
        var requestId = Guid.NewGuid();
        var customer = AddCustomer();
        var alias = Guid.NewGuid().ToString("N");
        using (var connection = _db.Open())
            connection.Execute("INSERT INTO CustomerRedirect (FromId, ToId, At) VALUES (@alias, @id, 1)",
                new { alias, id = customer.Id });
        var response = Result(alias) with
        {
            Decision = "recipient-pays", Stored = stored, ShipmentId = null, ShipmentVersion = null, Pool = null,
        };

        Assert.Null(sut.Apply(_scope, requestId, response));
        Assert.True(_customers.GetById(customer.Id)!.RecipientPaysActive);
        Assert.Empty(_opened);

        _customers.SetRecipientPaysActive(customer.Id, false);
        Assert.Null(sut.Apply(_scope, requestId, response));
        Assert.False(_customers.GetById(customer.Id)!.RecipientPaysActive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Eksik_veya_silinmis_musteri_bayrak_yerine_bilgi_uretir(bool purged)
    {
        var sut = CreateEffects();
        var customer = AddCustomer();
        var key = purged ? customer.Id : Guid.NewGuid().ToString("N");
        if (purged)
            _customers.ScrubPersonalData(key);
        var response = Result(key) with { Decision = "recipient-pays", Stored = true };

        Assert.Contains("işaret", sut.Apply(_scope, Guid.NewGuid(), response));
        Assert.False(_customers.GetById(customer.Id)!.RecipientPaysActive);
        if (!purged)
            Assert.Null(_customers.GetById(key));
        Assert.Empty(_opened);
    }

    [Fact]
    public void Bekletme_sakli_karar_ve_eksik_kargo_verisi_mesaj_acmaz()
    {
        var sut = CreateEffects();
        var customer = AddCustomer();
        var response = Result(customer.Id);
        ShippingDecideResultDto[] noEffect =
        [
            response with { Decision = "hold" },
            response with { Decision = null },
            response with { Stored = true, Reason = "sessionlive" },
            response with { ShipmentId = null },
            response with { ShipmentId = Guid.Empty },
            response with { CustomerKey = "" },
        ];

        foreach (var ignored in noEffect)
            Assert.Null(sut.Apply(_scope, Guid.NewGuid(), ignored));

        Assert.Empty(_opened);
        Assert.False(_customers.GetById(customer.Id)!.RecipientPaysActive);
    }

    [Theory]
    [InlineData(PaymentRequestResult.LaunchFailed)]
    [InlineData(PaymentRequestResult.PhoneRequired)]
    [InlineData(null)]
    public void WhatsApp_hatasi_bilgi_uretir_ve_acilis_tekrarlanmaz(PaymentRequestResult? outcome)
    {
        var attempts = 0;
        var sut = CreateEffects((_, _, _) =>
        {
            attempts++;
            return outcome ?? throw new InvalidOperationException();
        });
        var requestId = Guid.NewGuid();
        var response = Result(AddCustomer().Id);

        Assert.Contains("WhatsApp", sut.Apply(_scope, requestId, response));
        Assert.Null(sut.Apply(_scope, requestId, response));
        Assert.Equal(1, attempts);
    }

    private BankShippingDecisionEffects CreateEffects(Func<Customer, decimal, Func<bool>, PaymentRequestResult>? open = null) =>
        new(_state, _customers, open ?? ((customer, pool, canLaunch) =>
        {
            if (!canLaunch()) return PaymentRequestResult.Blocked;
            _opened.Add((customer.Id, pool));
            return PaymentRequestResult.Opened;
        }));

    private Customer AddCustomer(string? phone = null)
    {
        var customer = new Customer(Guid.NewGuid().ToString("N"), "instagram", $"test_{Guid.NewGuid():N}",
            DisplayName: null, AvatarUrl: null, FirstSeenAt: 1, LastSeenAt: 1, IsBlacklisted: false,
            BlacklistReason: null, Notes: null, TotalLabelsPrinted: 0, TotalAmount: 0m, BlacklistedAt: null,
            Address: null, Phone: phone);
        _customers.Insert(customer);
        return customer;
    }

    private static ShippingDecideResultDto Result(string customerKey) =>
        new("bound", null, 2, Stored: false, Shipped: false, ShipmentId: Guid.NewGuid(), ShipmentVersion: 2,
            Pool: 0m, CustomerKey: customerKey, Decision: "ship-now", Difference: null, ShippedPool: 125m);

    public void Dispose() => _db.Dispose();
}
