using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Banka satırı korumaları GERÇEK banka satırıyla (banka havalesi spec'i 2026-10-10 §2.3, §4.4, §4.5, §8; S3b planı Görev 17, Karar 7,
/// 22), InMemory. S2b'nin okuyucuları yazıcıdan önce geldi ve tasarım §2.3'ün biçiminde tohumlanmış satırla sınandı
/// (<c>PaymentMatchReconcilerTests.Banka_odemesi_gap_e_donmez_dekont_ve_baglanmamis_Id_doner</c>,
/// <c>BankConnectionTerminatorTests.Hesap_reddi_banka_odemeli_eslesmeye_gap_acmaz</c>,
/// <c>PanelPaymentsControllerTests.Liste_banka_satirini_dondurmez</c>,
/// <c>PanelSearchControllerTests.Arama_banka_referansiyla_dekontu_listeden_dusurmez</c>,
/// <c>LicensesPaymentsSyncControllerTests.Sync_banka_satirinin_alanlarini_ezmez</c>,
/// <c>PaymentMatchMetricsTests.Banka_odemesine_bagli_satir_dekont_onayli_sayilmaz</c>); "Evet" dekontunun gap kuralı da S3b Görev 4'te
/// tohumlu damgayla (<c>PaymentMatchReconcilerTests.Evetle_onaylanan_dekont_gape_donmez</c>). Burada aynı okuyucular "Evet"in uçtan yazdığı
/// satırla (<c>BankPaymentDecisionService.ConfirmAsync</c>: düz "Evet"in banka satırı, "Bu dekontu onayla"nın <c>BankHuman</c> dekontu,
/// geri alınmış banka satırı) koşar: yazıcının alanları okuyucuların süzgeçlerinden kaçarsa (ör. <c>Source</c>, <c>BankTransactionId</c>,
/// karar katmanındaki satır) bu sınıf yakalar. (1) Gap yalnız dekont içindir: onay işi ve kaldırma kuralı banka satırına ve "Evet"
/// dekontuna gap açmaz, düz dekontun gap'i açılır. (2) Panelin dekont listesi ve araması banka satırını göstermez, "Evet" dekontu dekont
/// olarak kalır. (3) <c>payments/sync</c> banka satırının dört alanını ezmez (onaylıda da geri alınmışta da). (4) Gölge ölçümü "Evet"in
/// satırını saymaz. (5) <c>payments/since</c> banka satırını süzmez (§8: genişlemez) ve yalnız durum alanlarını taşır: WPF durumu yerel
/// satıra Id'yle uygular, yerelde olmayan banka satırı iz bırakmaz. Tohumlar üretilir; "enabled" hâli ön koşul olarak iddia edilir.
/// </summary>
public sealed class BankRowProtectionTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers";

    private readonly BankTransfersApiFactory _factory;

    public BankRowProtectionTests(BankTransfersApiFactory factory) => _factory = factory;

    /// <summary>(1) Tasarım §4.4: gap yalnız dekont içindir. Gerçek banka satırı ve "Bu dekontu onayla"nın dekontu bir harekete bağlıdır
    /// (<c>BankTransactionId</c>): dekont onayının gecikmeli işi (onlar için zamanlanmaz, koşsa da) müşterilerini çözse de onlara gap
    /// yazmaz; adaysız düz dekonta yazar (kontrol). Kaldırmanın ve hesap reddinin ortak kuralı
    /// (<see cref="PaymentMatchReconciler.ReturnPaymentsToGapsAsync"/>) ikisini atlar, düz dekontun gap'ini açık tutar.</summary>
    [Fact]
    public async Task Gercek_banka_satiriyla_gap_yalniz_dekont()
    {
        var t = await SeedAsync();
        var bank = await ConfirmPlainAsync(t, 450m);
        var confirmedReceipt = await ConfirmReceiptAsync(t, 470m);
        var receipt = await AddApprovedReceiptAsync(t, 490m);
        bank.ShopperId.Should().Be(t.Shopper, "ön koşul: banka satırının müşterisi shopper'ından da çözülür");

        foreach (var payment in new[] { bank, confirmedReceipt, receipt })
        {
            using var scope = _factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<PaymentMatchReconcileJob>().RunAsync(payment.Id, CancellationToken.None);
        }
        int returned;
        using (var scope = _factory.Services.CreateScope())
        {
            var reconciler = scope.ServiceProvider.GetRequiredService<PaymentMatchReconciler>();
            returned = await reconciler.ReturnPaymentsToGapsAsync(t.License, [bank.Id, confirmedReceipt.Id, receipt.Id],
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().SaveChangesAsync();
        }

        returned.Should().Be(1, "yalnız düz dekont gap'e döner");
        (await WithDbAsync(db => db.PaymentMatchGaps.AsNoTracking().Where(g => g.LicenseId == t.License).ToListAsync()))
            .Select(g => (g.PaymentId, g.Reason, g.ResolvedAt)).Should().Equal(
                new[] { (receipt.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null) },
                "banka satırına ve Evet dekontuna gap açılmaz; adaysız düz dekontun gap'i açık");
    }

    /// <summary>(2) Tasarım §2.3 (S2b): panelin dekont listesi ve araması yalnız dekonttur, banka onayları havale listesinde görünür.
    /// Gerçek banka satırı (onaylı ve geri alınmış, <c>bank:{tx:N}:{n}</c> referansıyla) hiçbir durum süzgecinde ve referansının parçasıyla
    /// yapılan aramada dönmez; "Bu dekontu onayla"nın dekontu (<c>Source = Receipt</c>) dekont olarak listede ve aramada kalır.</summary>
    [Fact]
    public async Task Panel_listesi_ve_arama_banka_satirini_gostermez()
    {
        var t = await SeedAsync();
        var bank = await ConfirmPlainAsync(t, 450m);
        var reverted = await ConfirmPlainAsync(t, 460m);
        await RevertAsync(t, reverted.BankTransactionId!.Value);
        var confirmedReceipt = await ConfirmReceiptAsync(t, 470m);
        (await PaymentAsync(reverted.Id)).Status.Should().Be(PaymentStatus.Rejected, "ön koşul: banka onayı geri alındı");

        foreach (var status in new[] { "", "approved", "rejected", "pending" })
        {
            var listed = (await t.Client.GetFromJsonAsync<List<PanelPaymentsController.PaymentDto>>(
                $"/api/panel/payments?status={status}&take=200"))!.Select(p => p.Id).ToList();
            listed.Should().NotContain(new[] { bank.Id, reverted.Id }, $"'{status}': banka satırı dekont listesinde yok");
            if (status is "" or "approved")
                listed.Should().Contain(confirmedReceipt.Id, $"'{status}': Evet'le onaylanan dekont dekont listesinde");
        }
        foreach (var term in new[] { "bank:", $"{bank.BankTransactionId:N}"[..8], $"{reverted.BankTransactionId:N}"[..8] })
            (await SearchPaymentsAsync(t, term)).Should().NotContain(new[] { bank.Id, reverted.Id },
                $"'{term}': arama banka satırını döndürmez");
        (await SearchPaymentsAsync(t, confirmedReceipt.ReferansNo[..10])).Should().Contain(confirmedReceipt.Id,
            "Evet dekontu aramada");
    }

    /// <summary>(3) Tasarım §2.3 (S2b): <c>payments/sync</c> onaylı ya da <c>Source = Bank</c> satırda gönderen adını, tutarı, ödeme
    /// anını ve PDF özetini ezmez. Gerçek banka satırı (onaylı ve geri alınmış: <c>Rejected</c>, onu durum değil kaynak korur) WPF'ten
    /// başka değerlerle yeniden gönderilirse dört alan "Evet"in yazdığı gibi kalır; kargo yönergesi bugünkü gibi yazılır.</summary>
    [Fact]
    public async Task Payments_sync_banka_satirinin_dort_alanini_ezmez()
    {
        var t = await SeedAsync();
        var bank = await ConfirmPlainAsync(t, 450m);
        var reverted = await ConfirmPlainAsync(t, 460m);
        await RevertAsync(t, reverted.BankTransactionId!.Value);
        var before = new[] { bank, await PaymentAsync(reverted.Id) };
        before[1].Status.Should().Be(PaymentStatus.Rejected, "ön koşul: banka onayı geri alındı");

        var response = await t.Client.PostAsJsonAsync($"/api/v1/licenses/{t.License}/payments/sync", new
        {
            payments = before.Select(p => new
            {
                id = p.Id, payerName = $"n-{Guid.NewGuid():N}", amount = p.Amount + 1m, paidAt = p.PaidAt.AddMinutes(-7),
                referansNo = p.ReferansNo, pdfHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", shipmentDirective = "hold",
            }).ToArray(),
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        foreach (var p in before)
        {
            var stored = await PaymentAsync(p.Id);
            (stored.PayerName, stored.Amount, stored.PaidAt, stored.PdfHash).Should().Be((p.PayerName, p.Amount, p.PaidAt, p.PdfHash),
                $"{p.Status} banka satırının dört alanı ezilmez");
            (stored.PayerName, stored.PdfHash).Should().Be(("", (string?)null), "Evet gönderen adı ve PDF yazmaz (§2.3)");
            stored.ShipmentDirective.Should().Be(ShipmentDirective.Hold, "yönerge bugünkü gibi");
        }
    }

    /// <summary>(4) Tasarım §4.5 (S2b süzgeci): gölge ölçümü yalnız karar katmanına girmemiş ya da dekontla kapanmış satırları sayar.
    /// "Evet"in satırı (<c>Approved</c>, durum <c>ConfirmedByHuman</c>) sayılmaz: banka satırına bağlı olanı da, "Bu dekontu onayla"nın
    /// dekontuna (<c>Source = Receipt</c>) bağlı olanı da; sayılsaydı ikincisi dekont onaylı karar görünür, Faz 2 eşiği karar katmanının
    /// kendi kararlarıyla dolardı. Kontrol: dekontla bağlanmış gölge satır dekont onaylı karar sayılır. Gelen hareketler (hareket
    /// düzeyi) hepsini sayar.</summary>
    [Fact]
    public async Task Golge_olcum_Evet_satirini_saymaz()
    {
        var t = await SeedAsync();
        await AddShadowReceiptDecisionAsync(t, 430m);
        var bank = await ConfirmPlainAsync(t, 450m);
        var confirmedReceipt = await ConfirmReceiptAsync(t, 470m);
        foreach (var paymentId in new[] { bank.Id, confirmedReceipt.Id })
            (await WithDbAsync(db => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.PaymentId == paymentId)))
                .Should().BeEquivalentTo(new { Decision = PaymentMatchDecision.Approved, Status = PaymentMatchStatus.ConfirmedByHuman },
                    "ön koşul: Evet'in satırı insan onaylı");

        PaymentMatchSummary m;
        using (var scope = _factory.Services.CreateScope())
            m = await scope.ServiceProvider.GetRequiredService<PaymentMatchMetrics>()
                .ComputeAsync(t.License, days: 30, PaymentMatcher.PersonLevelVersion, CancellationToken.None);

        (m.Confirmed, m.ReceiptConfirmed, m.Contradicted, m.ManualOnly, m.PendingProposals, m.NoProposal)
            .Should().Be((1, 1, 0, 0, 0, 0), "yalnız gölge satırın dekont kararı sayılır, Evet'in satırları sayılmaz");
        m.Incoming.Should().Be(3, "karar katmanındaki havale yine gelen harekettir");
    }

    /// <summary>(5) Tasarım §8: <c>payments/since</c> genişlemez, banka satırını süzmez; WPF'in yerel <c>Payment</c> tablosuna banka satırı
    /// inmez. Gerçek banka satırı (onaylı ve geri alınmış) imleç ufkunun altına inince listede yalnız durum alanlarıyla döner (Id, durum,
    /// onay ve ret anı, ret metni, güncelleme anı, kargo yönergesi): tutar, gönderen, referans, hareket, müşteri ve shopper yok. WPF durumu
    /// yerel satıra Id'yle uygular (<c>PaymentRepository.ApplyServerStatus</c>: <c>UPDATE … WHERE Id</c>); yerelde olmayan banka satırı
    /// iz bırakmaz, imleç ilerler.</summary>
    [Fact]
    public async Task Payments_since_banka_satirini_WPFte_iz_birakmadan_indirir()
    {
        var t = await SeedAsync();
        var bank = await ConfirmPlainAsync(t, 450m);
        var reverted = await ConfirmPlainAsync(t, 460m);
        await RevertAsync(t, reverted.BankTransactionId!.Value);
        // İmleç ufkunun (ReverseSyncCursor.StabilityHorizon) altına: bir sonraki çekim gibi.
        await WithDbAsync(async db =>
        {
            foreach (var p in await db.Payments.Where(p => p.Id == bank.Id || p.Id == reverted.Id).ToListAsync())
                p.UpdatedAt = p.UpdatedAt.AddMinutes(-1);
            await db.SaveChangesAsync();
            return 0;
        });
        var since = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));

        var json = await t.Client.GetStringAsync($"/api/v1/licenses/{t.License}/payments/since?since={since}&take=500");

        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("id").GetGuid(), e => e.Clone());
        items.Keys.Should().Contain(new[] { bank.Id, reverted.Id }, "banka satırı süzülmez (§8: genişlemez)");
        foreach (var id in new[] { bank.Id, reverted.Id })
            items[id].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                new[] { "id", "status", "approvedAt", "rejectedAt", "rejectReason", "updatedAt", "shipmentDirective" },
                "yalnız durum alanları: WPF onları yerel satıra Id'yle uygular, banka satırından iz kalmaz");
        (items[bank.Id].GetProperty("status").GetString(), items[bank.Id].GetProperty("rejectReason").ValueKind)
            .Should().Be(("approved", JsonValueKind.Null));
        (items[reverted.Id].GetProperty("status").GetString(), items[reverted.Id].GetProperty("rejectReason").GetString())
            .Should().Be(("rejected", BankPaymentTexts.RevertRejectReason), "geri alınan onay tek sabit metinle");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Tenant(HttpClient Client, Guid CustomerId, Guid License, Guid Customer, Guid Shopper);

    /// <summary>Kiracı (oturumu açık istemci), <c>enabled</c> lisansı (bayrak, <c>Since</c> üç gün önce, eşleştirmeye açık bağlantı), bir
    /// müşteri ve onun shopper bağlantısı; kapının gerçek hâli ön koşul olarak iddia edilir. Kimlik alanları ve telefon üretilir.</summary>
    private async Task<Tenant> SeedAsync()
    {
        var (client, tenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var license = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var shopper = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Shoppers.Add(new Shopper
            {
                Id = shopper, FullName = $"Alici {Guid.NewGuid():N}"[..14], Phone = TestPhone.NewE164(), Address = "-", CreatedAt = now,
                UpdatedAt = now,
            });
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper, LicenseId = license, Platform = "instagram", Username = $"u_{shopper:N}",
                WpfCustomerId = customer, JoinedAt = now.AddDays(-2),
            });
            db.Licenses.Add(new License
            {
                Id = license, CustomerId = tenant, LicenseKey = $"LDK-BRP-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-3),
            });
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = license, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = customer, LicenseId = license, Platform = "instagram", Username = $"alici_{Guid.NewGuid():N}"[..20], UpdatedAt = now,
            });
            await db.SaveChangesAsync();
            return 0;
        });
        using (var scope = _factory.Services.CreateScope())
            (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license,
                    scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value, CancellationToken.None)).State
                .Should().Be(BankQuestionState.Enabled, "ön koşul: Evet yalnız enabled'da yazar");
        return new Tenant(client, tenant, license, customer, shopper);
    }

    /// <summary>Müşteriye önerili soru (kaydeder): gelen hareket ve satırı, <c>Awaiting</c>, revizyon 1.</summary>
    private async Task<BankTransaction> AddQuestionAsync(Tenant t, decimal amount, DateTimeOffset at)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = t.License, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
            Description = "EFT GELEN", TransactionCode = "FT", FetchedAt = at,
        };
        await WithDbAsync(async db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = t.License, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
                ProposedWpfCustomerId = t.Customer, Layer = PaymentMatchLayer.NameAmount, Confidence = PaymentMatcher.NameConfidence,
                Evidence = "name:2", MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting,
                DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink, CreatedAt = at, UpdatedAt = at,
            });
            await db.SaveChangesAsync();
            return 0;
        });
        return tx;
    }

    /// <summary>Düz "Evet" uçtan (öneri kabul, seçim yok); hareketin banka satırı döner.</summary>
    private async Task<Payment> ConfirmPlainAsync(Tenant t, decimal amount)
    {
        var tx = await AddQuestionAsync(t, amount, DateTimeOffset.UtcNow.AddHours(-3));
        await ConfirmOkAsync(t, tx.Id, receipt: null);
        return await WithDbAsync(db => db.Payments.AsNoTracking()
            .SingleAsync(p => p.BankTransactionId == tx.Id && p.Source == PaymentSource.Bank));
    }

    /// <summary>"Bu dekontu onayla" uçtan: müşterinin aynı tutarlı bekleyen dekontu havaleyle onaylanır; dekont döner
    /// (<c>BankHuman</c>, harekete bağlı).</summary>
    private async Task<Payment> ConfirmReceiptAsync(Tenant t, decimal amount)
    {
        var now = DateTimeOffset.UtcNow;
        var tx = await AddQuestionAsync(t, amount, now.AddHours(-3));
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = t.License, ShopperId = t.Shopper, WpfCustomerId = t.Customer, PayerName = "",
            Amount = amount, PaidAt = now.AddHours(-2), ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Pending,
            CreatedAt = now.AddHours(-2), UpdatedAt = now.AddHours(-2),
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
            return 0;
        });
        await ConfirmOkAsync(t, tx.Id, receipt.Id);
        var approved = await PaymentAsync(receipt.Id);
        (approved.Status, approved.ApprovalSource, approved.BankTransactionId).Should().Be(
            (PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.BankHuman, (Guid?)tx.Id), "ön koşul: Bu dekontu onayla");
        return approved;
    }

    private static async Task ConfirmOkAsync(Tenant t, Guid txId, Guid? receipt)
    {
        var response = await t.Client.PostAsJsonAsync<object>($"{Route}/{txId}/confirm", new
        {
            wpfCustomerId = t.Customer.ToString("N"), decisionRevision = 1, requestId = Guid.NewGuid(),
            receiptPaymentId = receipt, receiptStatus = receipt is null ? null : "pending",
            paymentRequests = Array.Empty<object>(),
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Onayın geri alınması uçtan (yanlış müşteri, revizyon 2).</summary>
    private static async Task RevertAsync(Tenant t, Guid txId)
    {
        var response = await t.Client.PostAsJsonAsync<object>($"{Route}/{txId}/revert",
            new { reason = "wrong-customer", decisionRevision = 2, requestId = Guid.NewGuid() });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Panelden onaylanmış düz dekont (kaydeder; bugünkü damgayla, harekete bağlı değil).</summary>
    private async Task<Payment> AddApprovedReceiptAsync(Tenant t, decimal amount)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = t.License, ShopperId = t.Shopper, WpfCustomerId = t.Customer, PayerName = "",
            Amount = amount, PaidAt = at, ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.ReceiptHuman, ApprovedAt = at, ApprovedByCustomerId = t.CustomerId, CreatedAt = at,
            UpdatedAt = at,
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
            return 0;
        });
        return receipt;
    }

    /// <summary>Gölge yolun dekont kararı (kaydeder): karar katmanına girmemiş satır müşteriye önerili, panelden onaylanmış dekontla
    /// bağlı (<c>ConfirmedByHuman</c>).</summary>
    private async Task AddShadowReceiptDecisionAsync(Tenant t, decimal amount)
    {
        var receipt = await AddApprovedReceiptAsync(t, amount);
        var at = DateTimeOffset.UtcNow.AddHours(-5);
        await WithDbAsync(async db =>
        {
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = t.License, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
                Description = "EFT GELEN", TransactionCode = "FT", FetchedAt = at,
            };
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = t.License, BankTransactionId = tx.Id, Status = PaymentMatchStatus.ConfirmedByHuman,
                ProposedWpfCustomerId = t.Customer, ActualWpfCustomerId = t.Customer, PaymentId = receipt.Id,
                Layer = PaymentMatchLayer.NameAmount, Confidence = PaymentMatcher.NameConfidence, Evidence = "name:2",
                MatcherVersion = PaymentMatcher.PersonLevelVersion, DecidedAt = at.AddHours(1), CreatedAt = at, UpdatedAt = at,
            });
            await db.SaveChangesAsync();
            return 0;
        });
    }

    private async Task<List<Guid>> SearchPaymentsAsync(Tenant t, string term)
    {
        using var doc = JsonDocument.Parse(await t.Client.GetStringAsync($"/api/panel/search?q={Uri.EscapeDataString(term)}"));
        return doc.RootElement.GetProperty("payments").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).ToList();
    }

    private Task<Payment> PaymentAsync(Guid paymentId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId));

    private async Task<T> WithDbAsync<T>(Func<LicenseDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }
}
