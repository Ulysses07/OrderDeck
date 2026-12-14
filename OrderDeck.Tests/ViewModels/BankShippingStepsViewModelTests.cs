using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Payments;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Tests.ViewModels;

public sealed class BankShippingStepsViewModelTests
{
    [Fact]
    public void Shortage_UcretsizKargoda_UrunEksiginiDogruAnlatir()
    {
        // 1.200 ₺ ürün borcuna 1.000 ₺ tahsis edilmiş. Sunucu kalan borcu döndürür.
        var step = Step() with { Amount = 1000m, Debt = 200m };
        var row = new BankShippingStepsViewModel.Row(step);
        var directive = new ShipmentDirectiveDialogViewModel(step);

        Assert.Equal("Ödeme eksik", row.Reason);
        Assert.Equal("Ödeme eksik", directive.Heading);
        Assert.Equal("Kalan borç", directive.ExpectedLabel);
        Assert.Equal($"{200m:N2} TL", directive.ExpectedAmountText);
        Assert.Equal($"{1000m:N2} TL", directive.DekontAmountText);
        Assert.Equal("—", new ShipmentDirectiveDialogViewModel(step with { Debt = null }).ExpectedAmountText);

        var manual = new ShipmentDirectiveDialogViewModel(new PaymentMatcherService.MatchResult(
            PaymentMatcherService.MatchOutcome.ShippingShortage, 200m, 260m, 200m, 60m));
        Assert.Equal("Müşteri kargo ücretini iletmemiş", manual.Heading);
        Assert.Equal("Beklenen toplam", manual.ExpectedLabel);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(201, true)]
    public async Task Sayac_sunucunun_dondurdugu_ilk_200_satirla_sinirlanmaz(int pending, bool truncated)
    {
        var fixture = new Fixture(pending);
        var steps = Enumerable.Range(0, 200).Select(_ => Step()).ToArray();
        fixture.Load = _ => Task.FromResult(Page(steps));

        await fixture.ViewModel.ActivateAsync();

        Assert.True(fixture.ViewModel.HasCard);
        Assert.Equal(pending, fixture.ViewModel.PendingCount);
        Assert.Equal(truncated, fixture.ViewModel.IsTruncated);
        Assert.Equal(steps, fixture.ViewModel.Rows.Select(row => row.Step));
        Assert.Single(fixture.Reads);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Off_ve_Stopped_durumunda_dogrulanmis_kapsamda_kargo_karti_acilir(bool enabled, bool stopped)
    {
        var fixture = new Fixture(1, enabled, stopped);
        var step = Step();
        fixture.Load = _ => Task.FromResult(Page(step));

        await fixture.ViewModel.ActivateAsync();

        Assert.True(fixture.ViewModel.HasCard);
        var read = Assert.Single(fixture.Reads);
        Assert.Same(fixture.Observation, read.Scope);
        var row = Assert.Single(fixture.ViewModel.Rows);
        Assert.Same(step, row.Step);
        Assert.True(row.CanDecide);
    }

    [Fact]
    public async Task Dogrulanmamis_kapsamda_pozitif_sayac_karti_acmaz()
    {
        var fixture = new Fixture(2, verified: false);

        await fixture.ViewModel.ActivateAsync();
        await fixture.ViewModel.RefreshAsync();

        Assert.Empty(fixture.Reads);
        Assert.False(fixture.ViewModel.HasCard);
        Assert.Empty(fixture.ViewModel.Rows);
    }

    [Fact]
    public async Task Sayac_sifira_dusunce_kart_ve_onceki_karar_eylemi_kapanir()
    {
        var fixture = new Fixture(1);
        fixture.Load = _ => Task.FromResult(Page(Step()));
        var opened = 0;
        fixture.ViewModel.ShowStepAsync = (_, _, _) =>
        {
            opened++;
            return Task.CompletedTask;
        };
        await fixture.ViewModel.ActivateAsync();
        var previousRow = Assert.Single(fixture.ViewModel.Rows);
        await fixture.ViewModel.OpenStepCommand.ExecuteAsync(previousRow);
        Assert.Equal(1, opened);
        fixture.Observation = fixture.Observation with
        {
            Bank = fixture.Observation.Bank! with { ShippingPending = 0 },
            ObservedAt = fixture.Observation.ObservedAt.AddSeconds(30)
        };

        await fixture.ViewModel.ActivateAsync();
        await fixture.ViewModel.RefreshAsync();
        await fixture.ViewModel.OpenStepCommand.ExecuteAsync(previousRow);

        Assert.Equal(0, fixture.ViewModel.PendingCount);
        Assert.False(fixture.ViewModel.HasCard);
        Assert.Empty(fixture.ViewModel.Rows);
        Assert.Single(fixture.Reads);
        Assert.Equal(1, opened);
    }

    [Theory]
    [InlineData("modeoff")]
    [InlineData("retryexhausted")]
    public async Task Takili_adim_gorunur_ve_karar_acmaz(string reason)
    {
        var fixture = new Fixture(1);
        fixture.Load = _ => Task.FromResult(Page(Step() with { Reason = reason }));
        fixture.ViewModel.ShowStepAsync = (_, _, _) => throw new InvalidOperationException("Karar açıldı.");
        await fixture.ViewModel.ActivateAsync();

        var row = Assert.Single(fixture.ViewModel.Rows);
        Assert.False(row.CanDecide);
        await fixture.ViewModel.OpenStepCommand.ExecuteAsync(row);
    }

    [Fact]
    public async Task Eski_lisans_yaniti_yeni_lisansin_satirlarina_yazilmaz()
    {
        var fixture = new Fixture(1);
        var oldLicense = fixture.Observation.LicenseId;
        var latePage = new TaskCompletionSource<BankApiResult<ShippingStepListDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var latestStep = Step();
        fixture.Load = read => read.Scope.LicenseId == oldLicense
            ? latePage.Task : Task.FromResult(Page(latestStep));
        var oldRead = fixture.ViewModel.ActivateAsync();
        var oldRequest = Assert.Single(fixture.Reads);
        Assert.True(fixture.ViewModel.IsLoading);

        fixture.Observation = fixture.Observation with
        {
            LicenseId = Guid.NewGuid(),
            LicenseGeneration = fixture.Observation.LicenseGeneration + 1
        };
        await fixture.ViewModel.ActivateAsync();
        Assert.True(oldRequest.Token.IsCancellationRequested);
        latePage.SetResult(Page(Step()));
        await oldRead;

        Assert.Equal(fixture.Observation.LicenseId, fixture.Reads[1].Scope.LicenseId);
        Assert.Same(latestStep, Assert.Single(fixture.ViewModel.Rows).Step);
        Assert.True(fixture.ViewModel.HasCard);
        Assert.False(fixture.ViewModel.IsLoading);
        Assert.Null(fixture.ViewModel.Error);
    }

    [Fact]
    public async Task Sekme_kapatilinca_gec_yanit_karti_geri_getirmez()
    {
        var fixture = new Fixture(1);
        var latePage = new TaskCompletionSource<BankApiResult<ShippingStepListDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Load = _ => latePage.Task;

        await fixture.ViewModel.RefreshAsync();
        Assert.Empty(fixture.Reads);
        var read = fixture.ViewModel.ActivateAsync();
        fixture.ViewModel.Deactivate();
        Assert.True(Assert.Single(fixture.Reads).Token.IsCancellationRequested);
        latePage.SetResult(Page(Step()));
        await read;

        Assert.Empty(fixture.ViewModel.Rows);
        Assert.False(fixture.ViewModel.HasCard);
        Assert.False(fixture.ViewModel.IsLoading);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kapali_sekmede_kapsam_degisiminden_sonra_eski_bayat_secim_uygulanmaz(bool changeLicense)
    {
        var fixture = new Fixture(1);
        var step = Step();
        fixture.Load = _ => Task.FromResult(Page(step));
        await fixture.ViewModel.ActivateAsync();
        fixture.ViewModel.MarkSelectionStale(step.Id);
        Assert.True(fixture.ViewModel.NeedsFreshSelection(step.Id));
        fixture.ViewModel.Deactivate();

        var oldScope = fixture.Observation;
        fixture.Observation = changeLicense
            ? oldScope with { LicenseId = Guid.NewGuid(), LicenseGeneration = oldScope.LicenseGeneration + 1 }
            : oldScope with { AuthGeneration = oldScope.AuthGeneration + 1 };
        await fixture.ViewModel.ActivateAsync();

        Assert.Equal(step.Id, Assert.Single(fixture.ViewModel.Rows).Step.Id);
        Assert.False(fixture.ViewModel.NeedsFreshSelection(step.Id));
    }

    private static ShippingStepItemDto Step() => new(
        Id: Guid.NewGuid(), Version: 1, State: "needsdecision", Reason: "shortage", Decision: null,
        PaymentId: Guid.NewGuid(), Amount: 100m, Customer: new(Guid.NewGuid().ToString("N"), null, null),
        Shipment: null, OrderCount: 1, Live: false, Selectable: false, AllowedDecisions: ["normal"],
        Debt: 40m, Pool: null, StateChangedAt: DateTimeOffset.UnixEpoch);

    private static BankApiResult<ShippingStepListDto> Page(params ShippingStepItemDto[] steps) =>
        new(new ShippingStepListDto(steps), 200, null);

    private sealed record Read(BankStateObservation Scope, CancellationToken Token);

    private sealed class Fixture
    {
        public BankStateObservation Observation { get; set; }
        public List<Read> Reads { get; } = [];
        public Func<Read, Task<BankApiResult<ShippingStepListDto>>> Load { get; set; } =
            _ => Task.FromResult(Page());
        public BankShippingStepsViewModel ViewModel { get; }

        public Fixture(int pending, bool enabled = true, bool stopped = false, bool verified = true)
        {
            Observation = new BankStateObservation(
                Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(),
                new BankCountDto(enabled, stopped, false, 0, 0, null, 0, pending, false, verified),
                SupportsShipmentSubset: true, ObservedAt: DateTimeOffset.UnixEpoch);
            ViewModel = new BankShippingStepsViewModel(() => Observation, (scope, ct) =>
            {
                var read = new Read(scope, ct);
                Reads.Add(read);
                return Load(read);
            });
        }
    }
}
