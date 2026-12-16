using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Tests.ViewModels;

public sealed class BankShippingDecisionTests
{
    [Theory]
    [InlineData(409, "stale", "Bilgi değişti, yenilendi")]
    [InlineData(409, "mode-off", "Mod kapalı: 'Elle gir' kullanın")]
    [InlineData(400, "orders-not-allowed", "Karar gönderilemedi")]
    public async Task KargoHatalari_AdimTuruneUygunMesajVerir(int status, string code, string message)
    {
        var fixture = new Fixture(selectable: false)
        {
            Prompt = _ => Task.FromResult<BankShippingChoice?>(new("hold")),
            DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, status, code))
        };
        fixture.Step = fixture.Step with
        {
            State = "boundneedsdecision", Reason = "threshold", AllowedDecisions = ["hold", "ship-now"]
        };

        await fixture.RunAsync();

        Assert.Equal(message, Assert.Single(fixture.Notices));
        Assert.Empty(fixture.ShellNotices);
        Assert.Empty(fixture.CandidateReads);
        Assert.Single(fixture.Prompts);
        Assert.Null(Assert.Single(fixture.Posts).Request.OrderIds);
        Assert.Equal(status == 409 ? 1 : 0, fixture.Refreshes);
        Assert.Empty(fixture.Effects);
    }

    [Fact]
    public async Task BS1_Acik_banka_kargo_karari_bayat_gozlemle_gonderilmez()
    {
        var fixture = new Fixture();
        fixture.Prompt = async _ =>
        {
            fixture.Observation = fixture.Observation with { IsStale = true };
            await fixture.ViewModel.ActivateAsync();
            return new BankShippingChoice("normal", []);
        };

        await fixture.RunAsync();

        Assert.Empty(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Equal(fixture.Step, Assert.Single(fixture.ViewModel.Rows).Step);
        Assert.Contains("Bağlantı doğrulanıyor", Assert.Single(fixture.Notices.Concat(fixture.ShellNotices)));
    }

    [Fact]
    public async Task GecikenKargoAdayi_BaskaHavaleAcilinca_Gosterilmez()
    {
        var reply = new TaskCompletionSource<BankApiResult<ShippingCandidatesDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture { CandidateReply = reply.Task };
        var decision = fixture.RunAsync();
        Assert.Single(fixture.CandidateReads);

        // Kapsam ve kart aynı, fakat ödeme çekmecesinin üstünde başka bir havale açıldı.
        fixture.InFront = false;
        reply.SetResult(new(fixture.Candidates, 200, null));
        await decision;

        Assert.Empty(fixture.Prompts);
        Assert.Empty(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Empty(fixture.ShellNotices);
        Assert.False(fixture.ViewModel.IsDecisionActive);
    }

    [Theory]
    [InlineData("adım")]
    [InlineData("müşteri")]
    [InlineData("ödeme")]
    [InlineData("sürüm")]
    public async Task IlkKargoAdaylariBeklerken_KartDegisirse_SeciciAcilmaz(string change)
    {
        var pending = new TaskCompletionSource<BankApiResult<ShippingCandidatesDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture { CandidateReply = pending.Task };
        var run = fixture.RunAsync();
        Assert.Single(fixture.CandidateReads);

        fixture.Step = change switch
        {
            "adım" => fixture.Step with { Id = Guid.NewGuid() },
            "müşteri" => fixture.Step with { Customer = new(Guid.NewGuid().ToString("N"), null, null) },
            "sürüm" => fixture.Step with { Version = fixture.Candidates.StepVersion + 1, Reason = "nothingtobind" },
            _ => fixture.Step with { PaymentId = Guid.NewGuid() }
        };
        fixture.Observation = fixture.Observation with { ObservedAt = fixture.Observation.ObservedAt.AddSeconds(30) };
        await fixture.ViewModel.ActivateAsync();
        Assert.True(fixture.ViewModel.HasCard);
        Assert.Same(fixture.Step, Assert.Single(fixture.ViewModel.Rows).Step);
        pending.SetResult(new(fixture.Candidates, 200, null));
        await run;

        Assert.Empty(fixture.Prompts);
        Assert.Empty(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Empty(fixture.ShellNotices);
    }

    [Theory]
    [InlineData(0, "network")]
    [InlineData(408, null)]
    [InlineData(503, null)]
    [InlineData(200, "invalid-response")]
    public async Task KargoKarari_BelirsizSonucta_TekPostVeDogrulamaOkumasiYapar(int status, string? code)
    {
        var fixture = new Fixture
        {
            DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, status, code)),
        };
        await fixture.ViewModel.ActivateAsync();
        var original = Assert.Single(fixture.ViewModel.Rows);
        fixture.ListReply = new(null, 0, "network");

        await fixture.ViewModel.OpenStepCommand.ExecuteAsync(original);

        Assert.Equal(1, fixture.Refreshes);
        Assert.Empty(fixture.ViewModel.Rows);
        Assert.NotNull(fixture.ViewModel.Error);
        await fixture.ViewModel.OpenStepCommand.ExecuteAsync(original);
        Assert.Single(fixture.Posts);
        Assert.Single(fixture.Prompts);
        Assert.Empty(fixture.Effects);
        Assert.Equal("Kargo işleminin sonucu doğrulanamadı. Güncel durumu kontrol edin.", Assert.Single(fixture.Notices));
        Assert.Empty(fixture.ShellNotices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BelirsizKargoKarari_DogrulamaIptalEdilince_EskiKartiAcmaz(bool success)
    {
        var fixture = new Fixture(selectable: false)
        {
            DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, 0, "network"))
        };
        await fixture.ViewModel.ActivateAsync();
        var original = Assert.Single(fixture.ViewModel.Rows);
        var first = new TaskCompletionSource<BankApiResult<ShippingStepListDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = new TaskCompletionSource<BankApiResult<ShippingStepListDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstToken = default;
        fixture.ReadList = ct =>
        {
            firstToken = ct;
            return first.Task;
        };

        var run = fixture.ViewModel.OpenStepCommand.ExecuteAsync(original);
        Assert.Single(fixture.Posts);
        Assert.Equal(1, fixture.Refreshes);
        fixture.ReadList = _ => latest.Task;
        fixture.Observation = fixture.Observation with { ObservedAt = fixture.Observation.ObservedAt.AddSeconds(30) };
        var replacing = fixture.ViewModel.ActivateAsync();
        Assert.True(firstToken.IsCancellationRequested);
        first.SetCanceled(firstToken);
        await run;

        Assert.True(fixture.ViewModel.IsLoading);
        fixture.Prompt = _ => Task.FromResult<BankShippingChoice?>(null);
        await fixture.ViewModel.OpenStepCommand.ExecuteAsync(original);
        Assert.Single(fixture.Prompts);
        var updated = fixture.Step with { Version = fixture.Step.Version + 1 };
        latest.SetResult(success ? new(new([updated]), 200, null) : new(null, 0, "network"));
        await replacing;
        await fixture.ViewModel.OpenStepCommand.ExecuteAsync(original);
        Assert.Single(fixture.Prompts);
        if (success)
        {
            await fixture.ViewModel.OpenStepCommand.ExecuteAsync(Assert.Single(fixture.ViewModel.Rows));
            Assert.Equal(2, fixture.Prompts.Count);
        }
        else Assert.Empty(fixture.ViewModel.Rows);
        Assert.Single(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Equal("Kargo işleminin sonucu doğrulanamadı. Güncel durumu kontrol edin.", Assert.Single(fixture.Notices));
        Assert.Empty(fixture.ShellNotices);
    }

    [Theory]
    [InlineData("recipient-pays", 1, false, false, "bound")]
    [InlineData(null, 1, false, false, "bound")]
    [InlineData("hold", 0, false, false, "bound")]
    [InlineData("hold", -1, false, false, "bound")]
    [InlineData("hold", 2, false, false, "bound")]
    [InlineData("hold", 1, true, false, "bound")]
    [InlineData(null, 1, true, true, "bound")]
    [InlineData(null, 1, true, false, "waiting")]
    public async Task KargoKarari_CeliskiliBasarida_YanEtkiUygulamadanYenidenOkur(
        string? decision, int versionChange, bool shipped, bool stored, string state)
    {
        var fixture = new Fixture(selectable: false) { Prompt = _ => Task.FromResult<BankShippingChoice?>(new("hold")) };
        var result = Applied(fixture.Step, "hold") with
        {
            Decision = decision, StepVersion = fixture.Step.Version + versionChange,
            Shipped = shipped, Stored = stored, State = state
        };
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(result, 200, null));

        await fixture.RunAsync();

        Assert.Equal("hold", Assert.Single(fixture.Posts).Request.Decision);
        Assert.Equal(1, fixture.Refreshes);
        Assert.Empty(fixture.Effects);
        Assert.Equal("Kargo işleminin sonucu doğrulanamadı. Güncel durumu kontrol edin.", Assert.Single(fixture.Notices));
        Assert.Empty(fixture.ShellNotices);
    }

    [Fact]
    public async Task KargoKarari_GecerliEsikYaniti_DosyasiVeSurumuyleKabulEdilir()
    {
        var fixture = new Fixture(selectable: false);
        var result = Applied(fixture.Step, "normal") with { State = "boundneedsdecision", Reason = "threshold" };
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(result, 200, null));

        await fixture.RunAsync();

        Assert.Single(fixture.Posts);
        Assert.Same(result, Assert.Single(fixture.Effects).Result);
        Assert.Equal("Kargo kararı uygulandı.", Assert.Single(fixture.Notices));
    }

    [Theory]
    [InlineData(false, "dosyasız")]
    [InlineData(false, "kimlik yok")]
    [InlineData(false, "kimlik boş")]
    [InlineData(false, "sürüm yok")]
    [InlineData(false, "sürüm negatif")]
    [InlineData(true, "dosyasız")]
    [InlineData(true, "kimlik yok")]
    [InlineData(true, "kimlik boş")]
    [InlineData(true, "sürüm yok")]
    [InlineData(true, "sürüm negatif")]
    [InlineData(false, "saklanmadan bekliyor")]
    [InlineData(false, "bağlı ve saklı")]
    [InlineData(false, "dosyalı ve saklı")]
    [InlineData(false, "geçersiz durum")]
    [InlineData(false, "müşteri anahtarı yok")]
    public async Task SecimsizKargoKarari_TutarsizDosyaVeyaDurum_YanEtkiUretmez(bool shipped, string change)
    {
        var fixture = new Fixture(selectable: false)
        {
            Prompt = _ => Task.FromResult<BankShippingChoice?>(new("recipient-pays"))
        };
        var response = Applied(fixture.Step, "recipient-pays") with
        {
            Shipped = shipped, Decision = shipped ? null : "recipient-pays"
        };
        var invalid = change switch
        {
            "dosyasız" => response with { ShipmentId = null, ShipmentVersion = null },
            "kimlik yok" => response with { ShipmentId = null },
            "kimlik boş" => response with { ShipmentId = Guid.Empty },
            "sürüm yok" => response with { ShipmentVersion = null },
            "sürüm negatif" => response with { ShipmentVersion = -1 },
            "saklanmadan bekliyor" => response with { State = "waiting" },
            "bağlı ve saklı" => response with { Stored = true, ShipmentId = null, ShipmentVersion = null },
            "dosyalı ve saklı" => response with { State = "waiting", Stored = true },
            "geçersiz durum" => response with { State = "needsdecision" },
            "müşteri anahtarı yok" => response with { CustomerKey = "" },
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(invalid, 200, null));

        await fixture.RunAsync();

        Assert.Equal("recipient-pays", Assert.Single(fixture.Posts).Request.Decision);
        Assert.Equal(1, fixture.Refreshes);
        Assert.Empty(fixture.Effects);
        Assert.Equal("Kargo işleminin sonucu doğrulanamadı. Güncel durumu kontrol edin.", Assert.Single(fixture.Notices));
        Assert.Empty(fixture.ShellNotices);
    }

    [Theory]
    [InlineData(5, 4)]
    [InlineData(5, 6)]
    [InlineData(null, 5)]
    public async Task KargolanmisDosya_IstekSurumuEksikVeyaFarkliysa_SonucBelirsizKalir(
        int? requestVersion, int responseVersion)
    {
        var fixture = new Fixture(selectable: false) { Prompt = _ => Task.FromResult<BankShippingChoice?>(new("hold")) };
        var shipment = fixture.Step.Shipment!;
        var result = Applied(fixture.Step, "hold") with
        {
            Shipped = true, Decision = null, ShipmentVersion = responseVersion
        };
        fixture.Step = fixture.Step with
        {
            Shipment = requestVersion is { } version ? shipment with { Version = version } : null
        };
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(result, 200, null));

        await fixture.RunAsync();

        Assert.Equal(requestVersion, Assert.Single(fixture.Posts).Request.ShipmentVersion);
        Assert.Equal(1, fixture.Refreshes);
        Assert.Empty(fixture.Effects);
        Assert.Equal("Kargo işleminin sonucu doğrulanamadı. Güncel durumu kontrol edin.", Assert.Single(fixture.Notices));
        Assert.Empty(fixture.ShellNotices);
    }

    [Fact]
    public async Task DosyayiDegistirenKarar_ArtanDosyaSurumuyleKabulEdilir()
    {
        var fixture = new Fixture(selectable: false)
        {
            Prompt = _ => Task.FromResult<BankShippingChoice?>(new("recipient-pays"))
        };
        var version = fixture.Step.Shipment!.Version;
        var result = Applied(fixture.Step, "recipient-pays") with { ShipmentVersion = version + 1 };
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(result, 200, null));

        await fixture.RunAsync();

        Assert.Equal(version, Assert.Single(fixture.Posts).Request.ShipmentVersion);
        Assert.Same(result, Assert.Single(fixture.Effects).Result);
        Assert.Equal("Kargo kararı uygulandı.", Assert.Single(fixture.Notices));
    }

    [Fact]
    public async Task KargoKarari_ZatenKargolanmisDosyada_KararsizYanitiTanir()
    {
        var fixture = new Fixture(selectable: false) { Prompt = _ => Task.FromResult<BankShippingChoice?>(new("hold")) };
        var result = Result() with
        {
            Decision = null, Shipped = true, StepVersion = fixture.Step.Version + 1,
            ShipmentId = fixture.Step.Shipment!.Id, ShipmentVersion = fixture.Step.Shipment!.Version
        };
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(result, 200, null));
        await fixture.RunAsync();

        Assert.Single(fixture.Posts);
        Assert.Equal(1, fixture.Refreshes);
        Assert.Empty(fixture.Effects);
        Assert.Equal("Dosya zaten kargoya verilmiş.", Assert.Single(fixture.Notices));
        Assert.Empty(fixture.ShellNotices);
    }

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
            Assert.Equal("Kargo kararı uygulandı.", Assert.Single(fixture.Notices));
            Assert.Null(Assert.Single(fixture.Effects).Result.ShipmentId);
        }
        else
        {
            Assert.Empty(fixture.Posts);
            Assert.Empty(fixture.Effects);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bayat_kararda_ayni_islemde_yeni_adaylar_isaretsiz_gosterilir(bool closeTab)
    {
        var fixture = new Fixture();
        var first = fixture.Candidates;
        var originallyMarked = first.Orders[0];
        fixture.Prompt = _ =>
        {
            if (fixture.Prompts.Count > 1) return Task.FromResult<BankShippingChoice?>(null);
            fixture.Candidates = first with
            {
                StepVersion = first.StepVersion + 1,
                Orders = [originallyMarked with { Price = 60m, Version = originallyMarked.Version + 1 }],
            };
            return Task.FromResult<BankShippingChoice?>(
                new("normal", [new(originallyMarked.Id, originallyMarked.Version)]));
        };
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, 409, "stale"));

        await fixture.RunAsync();

        var firstPost = Assert.Single(fixture.Posts);
        Assert.Equal(first.StepVersion, firstPost.Request.StepVersion);
        Assert.Equal(fixture.Step.Id, Assert.Single(fixture.StaleSelections));
        Assert.Equal("Bilgi değişti, yenilendi", Assert.Single(fixture.Notices));
        Assert.Equal(1, fixture.Refreshes);
        Assert.Empty(fixture.Effects);
        Assert.Equal(new[] { fixture.Step.Id, fixture.Step.Id }, fixture.CandidateReads);
        Assert.Equal(2, fixture.Prompts.Count);
        var firstPrompt = Assert.IsType<ShippingCandidatesDto>(fixture.Prompts[0]);
        Assert.Equal(originallyMarked.Id, Assert.Single(firstPrompt.PreMarked!.OrderIds));
        var refreshed = Assert.IsType<ShippingCandidatesDto>(fixture.Prompts[1]);
        Assert.Equal(fixture.Candidates.StepVersion, refreshed.StepVersion);
        Assert.Equal(fixture.Candidates.Orders, refreshed.Orders);
        Assert.Null(refreshed.PreMarked);
        Assert.NotNull(fixture.Candidates.PreMarked);

        if (closeTab)
            fixture.ViewModel.Deactivate();
        fixture.Candidates = fixture.Candidates with { StepVersion = fixture.Candidates.StepVersion + 1 };
        fixture.Prompt = _ => Task.FromResult<BankShippingChoice?>(null);
        await fixture.RunAsync();

        Assert.Equal(3, fixture.CandidateReads.Count);
        Assert.Equal(3, fixture.Prompts.Count);
        var reopened = Assert.IsType<ShippingCandidatesDto>(fixture.Prompts[2]);
        Assert.Equal(fixture.Candidates.StepVersion, reopened.StepVersion);
        Assert.Equal(fixture.Candidates.Orders, reopened.Orders);
        Assert.Null(reopened.PreMarked);
        Assert.NotNull(fixture.Candidates.PreMarked);
        Assert.Single(fixture.Posts);
        Assert.Empty(fixture.Effects);
    }

    [Fact]
    public async Task Bayat_banka_seciminden_sonra_yeni_onay_yeni_jetonlarla_gider()
    {
        var fixture = new Fixture();
        var first = fixture.Candidates;
        var updated = first.Orders[1] with { Version = 20, Price = 65m };
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, 409, "stale"));
        fixture.Prompt = candidates =>
        {
            if (fixture.Prompts.Count == 1)
            {
                fixture.Candidates = first with { StepVersion = first.StepVersion + 1, Orders = [updated] };
                return Task.FromResult<BankShippingChoice?>(new("normal", [new(first.Orders[0].Id, first.Orders[0].Version)]));
            }

            Assert.Single(fixture.Posts);
            Assert.Empty(fixture.Effects);
            Assert.Null(candidates!.PreMarked);
            var selected = Assert.Single(candidates.Orders);
            var accepted = Result() with { Decision = "hold", StepVersion = candidates.StepVersion + 1 };
            fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(accepted, 200, null));
            return Task.FromResult<BankShippingChoice?>(new("hold", [new(selected.Id, selected.Version)]));
        };

        await fixture.RunAsync();

        Assert.Equal(2, fixture.Posts.Count);
        var second = fixture.Posts[1].Request;
        Assert.NotEqual(fixture.Posts[0].Request.RequestId, second.RequestId);
        Assert.Equal("hold", second.Decision);
        Assert.Equal(fixture.Candidates.StepVersion, second.StepVersion);
        Assert.Equal(new ShippingOrderTokenDto(updated.Id, updated.Version), Assert.Single(second.OrderIds!));
        Assert.Equal(second.RequestId, Assert.Single(fixture.Effects).RequestId);
        Assert.Equal(new[] { "Bilgi değişti, yenilendi", "Kargo kararı uygulandı." }, fixture.Notices);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bayat_kararda_musteri_veya_adim_degismisse_secici_yenilenmez(bool customerChanged)
    {
        var fixture = new Fixture();
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, 409, "stale"));
        fixture.Prompt = _ =>
        {
            Assert.Single(fixture.Prompts);
            fixture.Step = customerChanged
                ? fixture.Step with { Customer = new(Guid.NewGuid().ToString("N"), null, null) }
                : fixture.Step with { Selectable = false, Reason = "threshold", State = "boundneedsdecision" };
            return Task.FromResult<BankShippingChoice?>(new("normal", []));
        };

        await fixture.RunAsync();

        Assert.Single(fixture.CandidateReads);
        Assert.Single(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Equal(1, fixture.Refreshes);
        Assert.Empty(fixture.Notices);
        Assert.Equal("Bilgi değişti, yenilendi", Assert.Single(fixture.ShellNotices));
    }

    [Fact]
    public async Task Bayat_secimin_adaylari_beklenirken_musteri_degisirse_eski_liste_gosterilmez()
    {
        var fixture = new Fixture();
        var pending = new TaskCompletionSource<BankApiResult<ShippingCandidatesDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, 409, "stale"));
        fixture.Prompt = _ =>
        {
            Assert.Single(fixture.Prompts);
            fixture.CandidateReply = pending.Task;
            return Task.FromResult<BankShippingChoice?>(new("normal", []));
        };

        var run = fixture.RunAsync();
        Assert.Equal(2, fixture.CandidateReads.Count);
        fixture.Step = fixture.Step with { Customer = new(Guid.NewGuid().ToString("N"), null, null) };
        await fixture.ViewModel.RefreshAsync();
        pending.SetResult(new BankApiResult<ShippingCandidatesDto>(fixture.Candidates, 200, null));
        await run;

        Assert.Single(fixture.Prompts);
        Assert.Single(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Equal("Bilgi değişti, yenilendi", Assert.Single(fixture.ShellNotices));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bayat_karardan_sonra_dongu_girisinde_sayac_sifirlanirsa_sonuc_yalniz_ayni_kapsama_ulasir(
        bool accountChanged)
    {
        var fixture = new Fixture
        {
            DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, 409, "stale")),
        };
        var checks = 0;
        fixture.BeforePromptCheck = () =>
        {
            // Kalp atışı gözlemi değişti, sayaç olayı henüz UI kuyruğunda.
            if (fixture.Refreshes != 1 || ++checks != 2) return;
            var scope = fixture.Observation;
            fixture.Observation = scope with
            {
                Bank = scope.Bank! with { ShippingPending = 0 },
                AuthGeneration = accountChanged ? scope.AuthGeneration + 1 : scope.AuthGeneration,
            };
        };

        await fixture.RunAsync();

        Assert.Equal(2, checks);
        Assert.Equal(1, fixture.Refreshes);
        Assert.Single(fixture.Posts);
        Assert.Single(fixture.CandidateReads);
        Assert.Single(fixture.Prompts);
        Assert.Single(fixture.StaleSelections);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        if (accountChanged) Assert.Empty(fixture.ShellNotices);
        else Assert.Equal("Bilgi değişti, yenilendi", Assert.Single(fixture.ShellNotices));
        Assert.False(fixture.ViewModel.IsDecisionActive);
    }

    [Fact]
    public async Task Ilk_secimden_once_sayac_sifirlanirsa_bildirim_uretilmez()
    {
        var fixture = new Fixture();
        fixture.BeforePromptCheck = () => fixture.Observation = fixture.Observation with
        {
            Bank = fixture.Observation.Bank! with { ShippingPending = 0 },
        };

        await fixture.RunAsync();

        Assert.Empty(fixture.CandidateReads);
        Assert.Empty(fixture.Prompts);
        Assert.Empty(fixture.Posts);
        Assert.Equal(0, fixture.Refreshes);
        Assert.Empty(fixture.StaleSelections);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Empty(fixture.ShellNotices);
        Assert.False(fixture.ViewModel.IsDecisionActive);
    }

    [Fact]
    public async Task Bayat_kararin_aday_sorgusunu_sayac_iptal_ederse_sonuc_bir_kez_bildirilir()
    {
        var fixture = new Fixture();
        var pending = new TaskCompletionSource<BankApiResult<ShippingCandidatesDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, 409, "stale"));
        fixture.Prompt = _ =>
        {
            fixture.CandidateReply = pending.Task;
            return Task.FromResult<BankShippingChoice?>(new("normal", []));
        };

        var run = fixture.RunAsync();
        Assert.Equal(2, fixture.CandidateReads.Count);
        await fixture.ZeroPendingAsync();
        Assert.True(fixture.CandidateToken.IsCancellationRequested);
        pending.SetCanceled(fixture.CandidateToken);
        await run;

        Assert.Equal("Bilgi değişti, yenilendi", Assert.Single(fixture.Notices));
        Assert.Single(fixture.Prompts);
        Assert.Single(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.ViewModel.Rows);
        Assert.False(fixture.ViewModel.IsDecisionActive);
    }

    [Theory]
    [InlineData("sessionlive", "Karar kaydedildi, yayın devri bekleniyor.")]
    [InlineData(null, "Karar kaydedildi, bağlama bekleniyor.")]
    public async Task Saklanan_karar_baglama_tamamlandi_bildirimi_gostermez(string? reason, string notice)
    {
        var fixture = new Fixture(selectable: reason is not null);
        var order = fixture.Candidates.Orders[0];
        fixture.Prompt = _ => Task.FromResult<BankShippingChoice?>(new("normal", [new(order.Id, order.Version)]));
        var stored = Result() with
        {
            State = "waiting", Reason = reason, Stored = true,
            StepVersion = (fixture.Step.Selectable ? fixture.Candidates.StepVersion : fixture.Step.Version) + 1
        };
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

        fixture.Observation = fixture.Observation with { AuthGeneration = fixture.Observation.AuthGeneration + 1 };
        prompt.SetResult(new BankShippingChoice("normal", []));
        await run;

        Assert.Empty(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Empty(fixture.ShellNotices);
        Assert.Equal(0, fixture.Refreshes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eski_kapsama_gelen_basarili_karar_yan_etki_veya_yenileme_uretmez(bool changeLicense)
    {
        var fixture = new Fixture();
        var reply = new TaskCompletionSource<BankApiResult<ShippingDecideResultDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.DecisionReply = reply.Task;
        var run = fixture.RunAsync();
        Assert.Single(fixture.Posts);

        var oldScope = fixture.Observation;
        fixture.Observation = changeLicense
            ? oldScope with { LicenseId = Guid.NewGuid(), LicenseGeneration = oldScope.LicenseGeneration + 1 }
            : oldScope with { AuthGeneration = oldScope.AuthGeneration + 1 };
        await fixture.ViewModel.ActivateAsync();
        reply.SetResult(new BankApiResult<ShippingDecideResultDto>(Result(), 200, null));
        await run;

        Assert.Single(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Empty(fixture.ShellNotices);
        Assert.Empty(fixture.StaleSelections);
        Assert.Equal(0, fixture.Refreshes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Onayli_karar_sekme_kapaninca_ayni_kapsamda_yan_etki_uretir(bool reopenTab)
    {
        var fixture = new Fixture(selectable: false)
        {
            Prompt = _ => Task.FromResult<BankShippingChoice?>(new("recipient-pays"))
        };
        var reply = new TaskCompletionSource<BankApiResult<ShippingDecideResultDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.DecisionReply = reply.Task;
        var run = fixture.RunAsync();
        var post = Assert.Single(fixture.Posts);
        Assert.Equal("recipient-pays", post.Request.Decision);

        fixture.ViewModel.Deactivate();
        if (reopenTab)
            await fixture.ViewModel.ActivateAsync();
        var result = Applied(fixture.Step, "recipient-pays");
        reply.SetResult(new BankApiResult<ShippingDecideResultDto>(result, 200, null));
        await run;

        var effect = Assert.Single(fixture.Effects);
        Assert.Equal(post.Request.RequestId, effect.RequestId);
        Assert.Same(result, effect.Result);
        Assert.False(post.Token.IsCancellationRequested);
        Assert.Single(fixture.Posts);
        if (reopenTab)
        {
            Assert.Equal("Kargo kararı uygulandı.", Assert.Single(fixture.Notices));
            Assert.Empty(fixture.ShellNotices);
            Assert.Equal(1, fixture.Refreshes);
        }
        else
        {
            Assert.Empty(fixture.Notices);
            Assert.Equal("Kargo kararı uygulandı.", Assert.Single(fixture.ShellNotices));
            Assert.Equal(0, fixture.Refreshes);
        }
    }

    [Fact]
    public async Task Sayac_onayli_kararin_yaniti_gelmeden_sifirlanirsa_yan_etki_uygulanir()
    {
        var fixture = new Fixture(selectable: false)
        {
            Prompt = _ => Task.FromResult<BankShippingChoice?>(new("recipient-pays"))
        };
        var reply = new TaskCompletionSource<BankApiResult<ShippingDecideResultDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.DecisionReply = reply.Task;
        var run = fixture.RunAsync();
        var post = Assert.Single(fixture.Posts);

        await fixture.ZeroPendingAsync();
        var result = Applied(fixture.Step, "recipient-pays");
        reply.SetResult(new BankApiResult<ShippingDecideResultDto>(result, 200, null));
        await run;

        var effect = Assert.Single(fixture.Effects);
        Assert.Equal(post.Request.RequestId, effect.RequestId);
        Assert.Same(result, effect.Result);
        Assert.False(post.Token.IsCancellationRequested);
        Assert.Empty(fixture.ViewModel.Rows);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Kart_kaybolunca_gec_aday_veya_onay_karar_gondermez(bool waitingForCandidates, bool closeTab)
    {
        var fixture = new Fixture();
        var candidates = new TaskCompletionSource<BankApiResult<ShippingCandidatesDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt = new TaskCompletionSource<BankShippingChoice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (waitingForCandidates)
            fixture.CandidateReply = candidates.Task;
        fixture.Prompt = _ => prompt.Task;
        var run = fixture.RunAsync();
        Assert.Equal(fixture.Step.Id, Assert.Single(fixture.CandidateReads));
        Assert.Equal(waitingForCandidates ? 0 : 1, fixture.Prompts.Count);

        if (closeTab)
            fixture.ViewModel.Deactivate();
        else
            await fixture.ZeroPendingAsync();
        prompt.SetResult(new BankShippingChoice("normal", []));
        candidates.SetResult(new BankApiResult<ShippingCandidatesDto>(fixture.Candidates, 200, null));
        await run;

        if (waitingForCandidates)
            Assert.True(fixture.CandidateToken.IsCancellationRequested);
        Assert.Equal(waitingForCandidates ? 0 : 1, fixture.Prompts.Count);
        Assert.Empty(fixture.Posts);
        Assert.Empty(fixture.Effects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Onay_sirasinda_kartin_musterisi_degisirse_karar_gonderilmez_ve_kabuk_uyarilir(bool selectable)
    {
        var fixture = new Fixture(selectable);
        fixture.Prompt = async _ =>
        {
            fixture.Step = fixture.Step with { Customer = new(Guid.NewGuid().ToString("N"), null, null) };
            await fixture.ViewModel.RefreshAsync();
            return new BankShippingChoice("normal", []);
        };

        await fixture.RunAsync();

        Assert.Single(fixture.Prompts);
        Assert.Empty(fixture.Posts);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Equal("Kargo kararı gönderilmedi. Havaleler'de güncel durumu kontrol edin.",
            Assert.Single(fixture.ShellNotices));
    }

    [Fact]
    public async Task Bayat_karardan_sonraki_ag_hatasi_kararin_uygulanmadigini_gizlemez()
    {
        var fixture = new Fixture();
        fixture.DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(null, 409, "stale"));
        fixture.Prompt = _ =>
        {
            fixture.CandidateReply = Task.FromResult(new BankApiResult<ShippingCandidatesDto>(null, 0, "network"));
            return Task.FromResult<BankShippingChoice?>(new("normal", []));
        };

        await fixture.RunAsync();

        Assert.Single(fixture.Posts);
        Assert.Single(fixture.Prompts);
        Assert.Equal(2, fixture.CandidateReads.Count);
        Assert.Empty(fixture.Effects);
        Assert.Empty(fixture.Notices);
        Assert.Equal("Kargo kararı uygulanmadı. Siparişler okunamadı. Havaleler'de kargo kartını yeniden açın.",
            Assert.Single(fixture.ShellNotices));
    }

    private static ShippingDecideResultDto Result() => new(
        State: "bound", Reason: null, StepVersion: 10, Stored: false, Shipped: false,
        ShipmentId: null, ShipmentVersion: null, Pool: 0m, CustomerKey: Guid.NewGuid().ToString("N"),
        Decision: "normal", Difference: 0m);

    private static ShippingDecideResultDto Applied(ShippingStepItemDto step, string decision) => Result() with
    {
        StepVersion = step.Version + 1, Decision = decision, Difference = null,
        ShipmentId = step.Shipment!.Id, ShipmentVersion = step.Shipment!.Version
    };

    private sealed class Fixture
    {
        public Fixture(bool selectable = true)
        {
            var customer = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
            Step = new ShippingStepItemDto(
                Id: Guid.NewGuid(), Version: 3, State: "needsdecision",
                Reason: selectable ? "orderschanged" : "shortage", Decision: null, PaymentId: Guid.NewGuid(),
                Amount: 100m, Customer: customer, Shipment: new(Guid.NewGuid(), 5, "held", 100m), OrderCount: 2,
                Live: false, Selectable: selectable,
                AllowedDecisions: selectable ? ["normal", "hold"] : ["normal", "hold", "recipient-pays"],
                Debt: null, Pool: 100m,
                StateChangedAt: DateTimeOffset.UnixEpoch);
            var stream = new ShippingStreamDto(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false, 2, 100m);
            var first = new ShippingCandidateDto(Guid.NewGuid(), 12, customer.Id, "tiktok", null, 50m, stream.Id,
                false, true, false, false, false, false);
            var second = first with { Id = Guid.NewGuid(), Version = 14, InRequest = false };
            Candidates = new ShippingCandidatesDto(9, "orderschanged", 100m, new(null, null, false),
                [stream], [first, second], new("request", [first.Id]), null, null, null);
            var result = selectable ? Result() with { StepVersion = Candidates.StepVersion + 1 } : Applied(Step, "normal");
            DecisionReply = Task.FromResult(new BankApiResult<ShippingDecideResultDto>(result, 200, null));

            Observation = new BankStateObservation(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(),
                new BankCountDto(true, false, false, 0, 0, null, 0, 1, false, true),
                SupportsShipmentSubset: true, ObservedAt: DateTimeOffset.UnixEpoch);
            ViewModel = new BankShippingStepsViewModel(() => Observation,
                (_, ct) => ReadList?.Invoke(ct)
                    ?? Task.FromResult(ListReply ?? new BankApiResult<ShippingStepListDto>(new([Step]), 200, null)));
            ViewModel.ShowStepAsync = RunDecisionAsync;
        }

        private async Task RunDecisionAsync(ShippingStepItemDto step, BankStateObservation scope, Func<bool> isPromptCurrent)
        {
            using var uiLifetime = new CancellationTokenSource();
            ViewModel.DecisionUiInvalidated += uiLifetime.Cancel;
            var flow = new BankShippingDecisionFlow(
                isPromptCurrent: () =>
                {
                    BeforePromptCheck?.Invoke();
                    return isPromptCurrent();
                },
                isInFront: () => InFront,
                isScopeCurrent: () => BankShippingStepsViewModel.IsScopeCurrent(scope, Observation),
                isUiCurrent: () => ViewModel.IsUiCurrent(scope),
                isSalesOn: () => true,
                isObservationFresh: () => !Observation.IsStale,
                getCandidates: (stepId, ct) =>
                {
                    CandidateReads.Add(stepId);
                    CandidateToken = ct;
                    return CandidateReply ?? Task.FromResult(new BankApiResult<ShippingCandidatesDto>(Candidates, 200, null));
                },
                decide: (stepId, request, ct) =>
                {
                    Posts.Add((stepId, request, ct));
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
                    return ViewModel.RefreshAsync();
                },
                currentStep: id => ViewModel.Rows.FirstOrDefault(row => row.Step.Id == id && row.CanDecide)?.Step,
                showNotice: Notices.Add,
                showShellNotice: ShellNotices.Add,
                selectionIsStale: id =>
                {
                    StaleSelections.Add(id);
                    ViewModel.MarkSelectionStale(id);
                },
                invalidateUnconfirmedStep: ViewModel.InvalidateUnconfirmedStep,
                log: NullLogger.Instance);
            try
            {
                await flow.RunAsync(step, ViewModel.NeedsFreshSelection(step.Id), uiLifetime.Token);
            }
            finally
            {
                ViewModel.DecisionUiInvalidated -= uiLifetime.Cancel;
            }
        }

        public ShippingStepItemDto Step { get; set; }
        public ShippingCandidatesDto Candidates { get; set; }
        public BankStateObservation Observation { get; set; }
        public BankShippingStepsViewModel ViewModel { get; }
        public bool InFront { get; set; } = true;
        public BankApiResult<ShippingStepListDto>? ListReply { get; set; }
        public Func<CancellationToken, Task<BankApiResult<ShippingStepListDto>>>? ReadList { get; set; }
        public Action? BeforePromptCheck { get; set; }
        public Func<ShippingCandidatesDto?, Task<BankShippingChoice?>> Prompt { get; set; } =
            _ => Task.FromResult<BankShippingChoice?>(new("normal", []));
        public Task<BankApiResult<ShippingCandidatesDto>>? CandidateReply { get; set; }
        public Task<BankApiResult<ShippingDecideResultDto>> DecisionReply { get; set; }
        public List<Guid> CandidateReads { get; } = [];
        public CancellationToken CandidateToken { get; private set; }
        public List<ShippingCandidatesDto?> Prompts { get; } = [];
        public List<(Guid StepId, ShippingDecideRequest Request, CancellationToken Token)> Posts { get; } = [];
        public List<(Guid RequestId, ShippingDecideResultDto Result)> Effects { get; } = [];
        public List<Guid> StaleSelections { get; } = [];
        public List<string> Notices { get; } = [];
        public List<string> ShellNotices { get; } = [];
        public int Refreshes { get; private set; }

        public async Task RunAsync()
        {
            await ViewModel.ActivateAsync();
            await ViewModel.OpenStepCommand.ExecuteAsync(Assert.Single(ViewModel.Rows));
        }

        public Task ZeroPendingAsync()
        {
            Observation = Observation with
            {
                Bank = Observation.Bank! with { ShippingPending = 0 },
                ObservedAt = Observation.ObservedAt.AddSeconds(30)
            };
            return ViewModel.ActivateAsync();
        }
    }
}
