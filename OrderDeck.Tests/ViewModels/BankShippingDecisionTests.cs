using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.ViewModels;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Tests.ViewModels;

public sealed class BankShippingDecisionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Secimli_karar_aday_jetonunu_secimsiz_karar_satir_ve_dosya_jetonunu_gonderir(bool selectable)
    {
        var fixture = new Fixture(selectable);
        var selected = fixture.Candidates.Orders[1];
        var token = new ShippingOrderTokenDto(selected.Id, selected.Version);
        fixture.Prompt = _ => Task.FromResult<BankShippingChoice?>(new("normal", [token]));

        await fixture.RunAsync();

        var post = Assert.Single(fixture.Posts);
        Assert.Equal(fixture.Step.Id, post.StepId);
        Assert.Equal("normal", post.Request.Decision);
        Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(post.Request.RequestId));
        if (selectable)
        {
            Assert.Equal(fixture.Step.Id, Assert.Single(fixture.CandidateReads));
            Assert.Same(fixture.Candidates, Assert.Single(fixture.Prompts));
            Assert.Equal(fixture.Candidates.StepVersion, post.Request.StepVersion);
            Assert.Null(post.Request.ShipmentVersion);
            Assert.Equal(token, Assert.Single(post.Request.OrderIds!));
        }
        else
        {
            Assert.Empty(fixture.CandidateReads);
            Assert.Null(Assert.Single(fixture.Prompts));
            Assert.Equal(fixture.Step.Version, post.Request.StepVersion);
            Assert.Equal(fixture.Step.Shipment!.Version, post.Request.ShipmentVersion);
            Assert.Null(post.Request.OrderIds);
        }
    }

    [Theory]
    [InlineData("normal", true, true)]
    [InlineData("normal", false, false)]
    [InlineData("hold", true, false)]
    public async Task Secimli_kartta_acik_bos_dizi_yalniz_normal_kararla_yollanir(
        string decision, bool explicitEmpty, bool shouldPost)
    {
        var fixture = new Fixture();
        fixture.Prompt = _ => Task.FromResult<BankShippingChoice?>(new(decision, explicitEmpty ? [] : null));

        await fixture.RunAsync();

        if (shouldPost)
        {
            var post = Assert.Single(fixture.Posts);
            Assert.NotNull(post.Request.OrderIds);
            Assert.Empty(post.Request.OrderIds);
            Assert.Null(post.Request.ShipmentVersion);
        }
        else
        {
            Assert.Empty(fixture.Posts);
            Assert.Empty(fixture.Effects);
        }
    }

    [Fact]
    public async Task Bayat_karar_bir_kez_gonderilir_ve_yeniden_acilista_on_isaret_kaldirilir()
    {
        var fixture = new Fixture();
        var originallyMarked = fixture.Candidates.Orders[0];
        fixture.Prompt = _ => Task.FromResult<BankShippingChoice?>(
            new("normal", [new(originallyMarked.Id, originallyMarked.Version)]));
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, 409, "stale"));

        await fixture.RunAsync();

        var firstPost = Assert.Single(fixture.Posts);
        Assert.Equal(fixture.Candidates.StepVersion, firstPost.Request.StepVersion);
        Assert.Equal(fixture.Step.Id, Assert.Single(fixture.StaleSelections));
        Assert.Equal(BankShippingDecisionFlow.Stale, Assert.Single(fixture.Notices));
        Assert.Equal(1, fixture.Refreshes);
        Assert.Empty(fixture.Effects);
        var firstPrompt = Assert.IsType<ShippingCandidatesDto>(Assert.Single(fixture.Prompts));
        Assert.Equal(originallyMarked.Id, Assert.Single(firstPrompt.PreMarked!.OrderIds));

        fixture.Candidates = fixture.Candidates with { StepVersion = fixture.Candidates.StepVersion + 1 };
        fixture.Prompt = _ => Task.FromResult<BankShippingChoice?>(null);
        await fixture.RunAsync();

        Assert.Equal(2, fixture.CandidateReads.Count);
        Assert.Equal(2, fixture.Prompts.Count);
        var reopened = Assert.IsType<ShippingCandidatesDto>(fixture.Prompts[1]);
        Assert.Equal(fixture.Candidates.StepVersion, reopened.StepVersion);
        Assert.Equal(fixture.Candidates.Orders, reopened.Orders);
        Assert.Null(reopened.PreMarked);
        Assert.NotNull(fixture.Candidates.PreMarked);
        Assert.Single(fixture.Posts);
        Assert.Empty(fixture.Effects);
    }

    [Theory]
    [InlineData("sessionlive", "Karar kaydedildi, yayın devri bekleniyor.")]
    [InlineData(null, "Karar kaydedildi, bağlama bekleniyor.")]
    public async Task Saklanan_karar_baglama_tamamlandi_bildirimi_gostermez(string? reason, string notice)
    {
        var fixture = new Fixture();
        var stored = Result() with { State = "waiting", Reason = reason, Stored = true };
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(stored, 200, null));

        await fixture.RunAsync();

        var post = Assert.Single(fixture.Posts);
        var effect = Assert.Single(fixture.Effects);
        Assert.Equal(post.Request.RequestId, effect.RequestId);
        Assert.Same(stored, effect.Result);
        Assert.Null(effect.Result.ShipmentId);
        Assert.Equal(notice, Assert.Single(fixture.Notices));
        Assert.Equal(1, fixture.Refreshes);
    }

    [Fact]
    public async Task Karar_acikken_kapsam_degismisse_onay_gonderilmez()
    {
        var fixture = new Fixture();
        var prompt = new TaskCompletionSource<BankShippingChoice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Prompt = _ => prompt.Task;
        var run = fixture.RunAsync();
        Assert.Single(fixture.Prompts);

        fixture.IsCurrent = false;
        prompt.SetResult(new BankShippingChoice("normal", []));
        await run;

        Assert.Empty(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Equal(0, fixture.Refreshes);
    }

    [Fact]
    public async Task Eski_kapsama_gelen_basarili_karar_yan_etki_veya_yenileme_uretmez()
    {
        var fixture = new Fixture();
        var reply = new TaskCompletionSource<BankApiResult<ShippingDecideResultDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.DecisionReply = reply.Task;
        var run = fixture.RunAsync();
        Assert.Single(fixture.Posts);

        fixture.IsCurrent = false;
        reply.SetResult(new BankApiResult<ShippingDecideResultDto>(Result(), 200, null));
        await run;

        Assert.Single(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Empty(fixture.StaleSelections);
        Assert.Equal(0, fixture.Refreshes);
    }

    private static ShippingDecideResultDto Result() => new(
        State: "bound", Reason: null, StepVersion: 10, Stored: false, Shipped: false,
        ShipmentId: null, ShipmentVersion: null, Pool: 0m, CustomerKey: Guid.NewGuid().ToString("N"),
        Decision: "normal", Difference: 0m);

    private sealed class Fixture
    {
        private readonly BankShippingDecisionFlow _flow;

        public Fixture(bool selectable = true)
        {
            var customer = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
            Step = new ShippingStepItemDto(
                Id: Guid.NewGuid(), Version: 3, State: "needsdecision",
                Reason: selectable ? "orderschanged" : "shortage", Decision: null, PaymentId: Guid.NewGuid(),
                Amount: 100m, Customer: customer, Shipment: new(Guid.NewGuid(), 5, "held", 100m), OrderCount: 2,
                Live: false, Selectable: selectable, AllowedDecisions: ["normal", "hold"], Debt: null, Pool: 100m,
                StateChangedAt: DateTimeOffset.UnixEpoch);
            var stream = new ShippingStreamDto(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false, 2, 100m);
            var first = new ShippingCandidateDto(Guid.NewGuid(), 12, customer.Id, "tiktok", null, 50m, stream.Id,
                false, true, false, false, false, false);
            var second = first with { Id = Guid.NewGuid(), Version = 14, InRequest = false };
            Candidates = new ShippingCandidatesDto(9, "orderschanged", 100m, new(null, null, false),
                [stream], [first, second], new("request", [first.Id]), null, null, null);

            _flow = new BankShippingDecisionFlow(
                isCurrent: () => IsCurrent,
                isSalesOn: () => true,
                getCandidates: (stepId, _) =>
                {
                    CandidateReads.Add(stepId);
                    return Task.FromResult(new BankApiResult<ShippingCandidatesDto>(Candidates, 200, null));
                },
                decide: (stepId, request, _) =>
                {
                    Posts.Add((stepId, request));
                    return DecisionReply;
                },
                prompt: (_, candidates) =>
                {
                    Prompts.Add(candidates);
                    return Prompt(candidates);
                },
                applyEffects: (requestId, result) =>
                {
                    Effects.Add((requestId, result));
                    return null;
                },
                refresh: () =>
                {
                    Refreshes++;
                    return Task.CompletedTask;
                },
                showNotice: Notices.Add,
                selectionIsStale: StaleSelections.Add,
                log: NullLogger.Instance);
        }

        public ShippingStepItemDto Step { get; }
        public ShippingCandidatesDto Candidates { get; set; }
        public bool IsCurrent { get; set; } = true;
        public Func<ShippingCandidatesDto?, Task<BankShippingChoice?>> Prompt { get; set; } =
            _ => Task.FromResult<BankShippingChoice?>(new("normal", []));
        public Task<BankApiResult<ShippingDecideResultDto>> DecisionReply { get; set; } =
            Task.FromResult(new BankApiResult<ShippingDecideResultDto>(Result(), 200, null));
        public List<Guid> CandidateReads { get; } = [];
        public List<ShippingCandidatesDto?> Prompts { get; } = [];
        public List<(Guid StepId, ShippingDecideRequest Request)> Posts { get; } = [];
        public List<(Guid RequestId, ShippingDecideResultDto Result)> Effects { get; } = [];
        public List<Guid> StaleSelections { get; } = [];
        public List<string> Notices { get; } = [];
        public int Refreshes { get; private set; }

        public Task RunAsync() =>
            _flow.RunAsync(Step, clearPreMark: StaleSelections.Contains(Step.Id), CancellationToken.None);
    }
}
