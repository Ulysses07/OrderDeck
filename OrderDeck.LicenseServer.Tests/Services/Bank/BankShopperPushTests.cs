using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Banka onayının shopper push'u (banka havalesi spec'i 2026-10-10 §10; S3c planı Görev 2, Karar 3): "Evet"in banka satırı
/// shopper'ına <see cref="PaymentPushTexts.BankPaymentApprovedPushBody"/> gövdesiyle, başlık yayıncı adı, data tam küme
/// <c>{type=payment-approved, source=bank, paymentId, licenseId}</c>; metin ödemenin kaynağından
/// (<see cref="PaymentDecisionEffects.NotifyShopperAsync"/>). Tercihi kapalı, silinmiş ya da çözülemeyen shopper'a push yok;
/// yinelenen istek ikinci push göndermez; "Bu dekontu onayla"nın push'u dekont metniyle kalır; banka satırının reddi push üretmez;
/// gönderici düşse de çağırana istisna çıkmaz. InMemory; iddialar ödeme ya da shopper Id'siyle süzülür (fikstürün kaydedicisi
/// sınıf boyunca birikir). Yardımcılar <see cref="BankConfirmTests"/>'ten kopyadır (S3c planı İşletim: dev sınıflara yığılmaz).
/// Tohumlar üretilir (kimlik, kullanıcı adı, ad, telefon, tutar); "enabled" hâlini sınayan her test önce kapının gerçek hâlini
/// iddia eder.
/// </summary>
public sealed class BankShopperPushTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers";
    private const string Platform = "instagram";

    private readonly BankTransfersApiFactory _factory;

    public BankShopperPushTests(BankTransfersApiFactory factory) => _factory = factory;

    /// <summary>"Evet"in banka satırı (§10; Karar 3): shopper'ına tek push; gövde banka onayının sabiti (dekont sabiti değil, tutar
    /// yok), başlık lisansın yayıncı adı, data tam olarak dört anahtar (<c>ShopperOrderPaymentPushTests.PaymentApprove_pushes_shopper</c>
    /// kalıbı).</summary>
    [Fact]
    public async Task Evet_banka_satirinin_shopperina_sabit_metin_baslik_yayinci_adi_data_dort_anahtar()
    {
        var tenant = await TenantAsync();
        // CustomerAuthHelper her kiracıyı aynı adla kaydeder: başlığın başka lisansın ya da müşterinin adından okunması ayırt
        // edilsin diye bu kiracının adı üretilir. Tam eşitlik başlığa tutar ya da başka bir şey eklenmediğini de gösterir.
        var broadcasterName = $"yayinci-{Guid.NewGuid():N}";
        await WithDbAsync(async db =>
        {
            (await db.Customers.SingleAsync(c => c.Id == tenant.CustomerId)).Name = broadcasterName;
            await db.SaveChangesAsync();
        });
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var amount = (decimal)Random.Shared.Next(1_000, 9_999);
        var amountText = amount.ToString(CultureInfo.InvariantCulture);
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1), amount);

        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));

        var payment = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject;
        (payment.Source, payment.ShopperId).Should().Be((PaymentSource.Bank, (Guid?)shopper), "ön koşul: shopper'lı banka satırı");

        var push = PushesFor(payment.Id).Should().ContainSingle("Evet'in banka satırının onay push'u").Subject;
        push.ShopperIds.Should().BeEquivalentTo(new[] { shopper });
        push.Body.Should().Be(PaymentPushTexts.BankPaymentApprovedPushBody);
        push.Body.Should().NotContain("Dekont", "dekont yüklememiş müşteriye dekont metni gitmez (§10)")
            .And.NotContain(amountText, "tutar FCM'ye gitmez (KVKK K-5)");
        push.Title.Should().Be(broadcasterName, "başlık yalnız bu lisansın yayıncı adı");
        // data yükü de Google'a gider: tam küme, yalnız tür, kaynak ve takma kimlikler (§10).
        push.Data!.Keys.Should().BeEquivalentTo(new[] { "type", "source", "paymentId", "licenseId" });
        push.Data!["type"].Should().Be("payment-approved", "eski sürümler doğru ekrana gitsin");
        push.Data!["source"].Should().Be("bank");
        push.Data!["paymentId"].Should().Be(payment.Id.ToString());
        push.Data!["licenseId"].Should().Be(license.ToString());
    }

    /// <summary>Koruma (bugün banka satırına hiç push gitmez): süzgeç dekontunkiyle aynı (Karar 3). Ödeme bildirimi tercihi kapalı
    /// shopper, silinmiş shopper ve iki kanıtlı shopper'ı olan müşteri (banka satırının <c>ShopperId</c>'si boş): üç "Evet", üç ödemede
    /// push yok.</summary>
    [Fact]
    public async Task Tercih_kapali_silinmis_ya_da_shoppersiz_banka_satirina_push_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var optedOut = await AddCustomerAsync(license);
        var optedOutShopper = await AddShopperLinkAsync(license, optedOut, s => s.NotificationsEnabledPayments = false);
        var deleted = await AddCustomerAsync(license);
        var deletedShopper = await AddShopperLinkAsync(license, deleted, s => s.DeletedAt = now.AddDays(-1));
        var twoShoppers = await AddCustomerAsync(license);
        var firstOfTwo = await AddShopperLinkAsync(license, twoShoppers);
        var secondOfTwo = await AddShopperLinkAsync(license, twoShoppers);

        var payments = new List<Payment>();
        foreach (var (customer, hoursAgo) in new[] { (optedOut, 3), (deleted, 2), (twoShoppers, 1) })
        {
            var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-hoursAgo));
            await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));
            payments.Add((await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject);
        }

        payments.Select(p => p.ShopperId).Should().Equal(new Guid?[] { optedOutShopper, deletedShopper, null },
            "ön koşul: tercihi kapalı ve silinmiş shopper satırda, iki shopper'da boş");
        foreach (var payment in payments)
            PushesFor(payment.Id).Should().BeEmpty();
        var shoppers = new[] { optedOutShopper, deletedShopper, firstOfTwo, secondOfTwo };
        _factory.Push.SentToShoppers.Should().NotContain(n => n.ShopperIds.Any(shoppers.Contains),
            "tercihi kapalı, silinmiş ve çözülemeyen shopper'a hiçbir push gitmez");
    }

    /// <summary>Yinelenen istek (Karar 3; tasarım §3): aynı <c>requestId</c>'nin tekrarı ilk yanıtı alır, commit sonrası etki koşmaz:
    /// banka satırının push'u tek kalır.</summary>
    [Fact]
    public async Task Yinelenen_Evet_ikinci_push_gondermez()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1));
        var body = ConfirmBody(customer, 1, Guid.NewGuid());

        var first = await ConfirmOkAsync(tenant.Client, tx.Id, body);
        var payment = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject;
        payment.ShopperId.Should().Be(shopper, "ön koşul");
        PushesFor(payment.Id).Should().ContainSingle("ilk Evet'in push'u");

        (await ConfirmOkAsync(tenant.Client, tx.Id, body)).Should().Be(first, "yinelenen istek ilk yanıtı alır");

        PushesFor(payment.Id).Should().ContainSingle("tekrar push göndermez");
        (await BankPaymentsAsync(tx.Id)).Should().ContainSingle("tekrar ödeme yazmaz");
    }

    /// <summary>Koruma: "Bu dekontu onayla" (bekleyen dekontun "Evet"le onayı, S3b planı Karar 10) dekont onayıdır: push dekontun
    /// bugünkü metniyle (<see cref="PaymentPushTexts.PaymentApprovedPushBody"/>), data <c>{type, paymentId, licenseId}</c>
    /// (<c>source</c> yok); kaynağı dekont olduğu için banka kolu seçilmez.</summary>
    [Fact]
    public async Task Bu_dekontu_onayla_push_u_dekont_metniyle_kalir_source_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-2), customer: customer, shopper: shopper);

        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, receipt: receipt.Id, receiptStatus: "pending"));

        (await BankPaymentsAsync(tx.Id)).Select(p => (p.Id, p.Source, p.Status))
            .Should().Equal(new[] { (receipt.Id, PaymentSource.Receipt, PaymentStatus.Approved) },
                "ön koşul: yeni satır yok, dekont onaylandı");
        var push = PushesFor(receipt.Id).Should().ContainSingle("dekont onayının push'u").Subject;
        push.ShopperIds.Should().BeEquivalentTo(new[] { shopper });
        push.Body.Should().Be(PaymentPushTexts.PaymentApprovedPushBody);
        push.Data!.Keys.Should().BeEquivalentTo(new[] { "type", "paymentId", "licenseId" });
        push.Data!["type"].Should().Be("payment-approved");
    }

    /// <summary>Koruma (Görev 1'den sonra geçer; §10): "Evet"le doğan banka satırı, shopper'ın uygulamasının ödeme listesinde
    /// (<c>GET /api/v1/shopper/broadcasters/{licenseId}/payments</c>, parolasız giriş) adsız, referanssız ve <c>source = bank</c> ile
    /// döner; DB'deki iç referans <c>bank:{tx:N}:1</c> aynen kalır ve yanıtta görünmez.</summary>
    [Fact]
    public async Task Evet_ile_dogan_banka_satiri_shopper_listesinde_adsiz_referanssiz_source_bank()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1));

        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));

        var payment = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject;
        (payment.ShopperId, payment.ReferansNo).Should().Be(((Guid?)shopper, $"bank:{tx.Id:N}:1"), "ön koşul: DB'de iç referans");
        var phone = await WithDbAsync(db => db.Shoppers.AsNoTracking()
            .Where(s => s.Id == shopper).Select(s => s.Phone).SingleAsync());
        string accessToken;
        using (var scope = _factory.Services.CreateScope())
            (accessToken, _) = scope.ServiceProvider.GetRequiredService<JwtTokenService>().IssueShopperToken(shopper, phone, 0);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var resp = await client.GetAsync($"/api/v1/shopper/broadcasters/{license}/payments");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);

        using var doc = JsonDocument.Parse(raw);
        var item = doc.RootElement.GetProperty("items").EnumerateArray()
            .Should().ContainSingle(i => i.GetProperty("id").GetGuid() == payment.Id).Subject;
        item.GetProperty("payerName").GetString().Should().Be("");
        item.GetProperty("referansNo").ValueKind.Should().Be(JsonValueKind.Null);
        item.GetProperty("source").GetString().Should().Be("bank");
        raw.Should().NotContain(payment.ReferansNo, "iç referans shopper'a dönmez");
        (await WithDbAsync(db => db.Payments.AsNoTracking().Where(p => p.Id == payment.Id).Select(p => p.ReferansNo).SingleAsync()))
            .Should().Be($"bank:{tx.Id:N}:1", "DB değişmez");
    }

    /// <summary>Koruma (try/catch bugün de var): banka satırında gönderici düşerse <see cref="PaymentDecisionEffects.NotifyShopperAsync"/>
    /// çağırana istisna çıkarmaz (karar commit edilmiştir), Warning yazar. Taze InMemory bağlam, test içi fırlatan gönderici.</summary>
    [Fact]
    public async Task NotifyShopperAsync_banka_satirinda_gonderici_dusse_de_firlatmaz()
    {
        await using var db = FreshDb();
        var (license, shopper) = await SeedLicenseAndShopperAsync(db);
        var sender = new ThrowingNotificationSender();
        var log = new LogRecorder<PaymentDecisionEffects>();
        var effects = new PaymentDecisionEffects(db, sender, new LabelRuleApplier(db, NullLogger<LabelRuleApplier>.Instance), log);
        var payment = BankRow(license, shopper);

        var act = () => effects.NotifyShopperAsync(payment, approved: true, CancellationToken.None);

        await act.Should().NotThrowAsync();
        sender.Attempts.Should().Be(1, "ön koşul: gönderim denendi");
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains(payment.Id.ToString()));
    }

    /// <summary>Banka satırının reddi push üretmez (Karar 3: <c>Bank ∧ ¬approved</c>, savunma; geri alma çağırmaz, §10). Aynı
    /// shopper'ın dekont reddi push'lar (kontrol: süzgeç geçer, susan yalnız banka kolu).</summary>
    [Fact]
    public async Task Reddedilen_banka_satirina_NotifyShopperAsync_push_gondermez()
    {
        await using var db = FreshDb();
        var (license, shopper) = await SeedLicenseAndShopperAsync(db);
        var sender = new RecordingNotificationSender();
        var effects = new PaymentDecisionEffects(db, sender, new LabelRuleApplier(db, NullLogger<LabelRuleApplier>.Instance),
            NullLogger<PaymentDecisionEffects>.Instance);
        var bankRow = BankRow(license, shopper);
        bankRow.Status = PaymentStatus.Rejected;

        await effects.NotifyShopperAsync(bankRow, approved: false, CancellationToken.None);

        sender.SentToShoppers.Should().BeEmpty("banka satırının reddi push üretmez");

        var receipt = BankRow(license, shopper);
        receipt.Source = PaymentSource.Receipt;
        receipt.Status = PaymentStatus.Rejected;
        await effects.NotifyShopperAsync(receipt, approved: false, CancellationToken.None);
        sender.SentToShoppers.Should().ContainSingle("kontrol: dekontun reddi push'lar")
            .Which.Data!["type"].Should().Be("payment-rejected");
    }

    // ── Yardımcılar (BankConfirmTests'ten kopya) ──────────────────────────────

    private sealed record Tenant(HttpClient Client, Guid CustomerId);

    private async Task<Tenant> TenantAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        return new Tenant(client, customerId);
    }

    private async Task WithDbAsync(Func<LicenseDbContext, Task> action)
    {
        using var scope = _factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    private async Task<T> WithDbAsync<T>(Func<LicenseDbContext, Task<T>> read)
    {
        using var scope = _factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    /// <summary>Lisansın gerçek soru hâli, fabrikanın banka ayarıyla.</summary>
    private async Task<BankQuestionState> GateAsync(Guid license)
    {
        using var scope = _factory.Services.CreateScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), license, bank,
            CancellationToken.None)).State;
    }

    /// <summary>Kiracının <c>enabled</c> lisansı (kaydeder): geçerli, soru bayrağı açık, <c>Since</c> üç gün önce, eşleştirmeye açık
    /// bağlantı.</summary>
    private async Task<Guid> AddLicenseAsync(Guid customerId)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"LDK-PUSH-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-3),
            });
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = id, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private static string NewLetters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Müşteri kaydı (kaydeder): üretilmiş kullanıcı adı.</summary>
    private async Task<Guid> AddCustomerAsync(Guid license)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = Platform, Username = $"alici_{NewLetters(10)}",
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gelen hareket ve eşleşme satırı (kaydeder): karar, revizyon 1, öneri yok, kişi düzeyi sürüm.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, PaymentMatchDecision decision, DateTimeOffset occurredAt,
        decimal amount = 100m)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = $"EFT {NewLetters(6)}", TransactionCode = "FT", FetchedAt = occurredAt,
        };
        var match = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Layer = PaymentMatchLayer.None, Decision = decision, DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink,
            MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = occurredAt, UpdatedAt = occurredAt,
        };
        await WithDbAsync(async db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(match);
            await db.SaveChangesAsync();
        });
        return tx;
    }

    /// <summary>Müşterinin shopper'ı ve lisanstaki etkin bağlantısı (kaydeder); <paramref name="shape"/> shopper'ı biçimler (tercih,
    /// silinme). Ad ve telefon üretilir, doğrulanmamış. Shopper'ın Id'si döner.</summary>
    private async Task<Guid> AddShopperLinkAsync(Guid license, Guid customer, Action<OrderDeck.LicenseServer.Domain.Shopper>? shape = null)
    {
        var now = DateTimeOffset.UtcNow;
        var shopper = new OrderDeck.LicenseServer.Domain.Shopper
        {
            Id = Guid.NewGuid(), FullName = $"Alici {NewLetters(6)}", Phone = TestPhone.NewE164(), Address = "-",
            CreatedAt = now, UpdatedAt = now,
        };
        shape?.Invoke(shopper);
        await WithDbAsync(async db =>
        {
            db.Shoppers.Add(shopper);
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license, Platform = Platform,
                Username = $"u_{shopper.Id:N}", WpfCustomerId = customer, JoinedAt = now.AddDays(-2),
            });
            await db.SaveChangesAsync();
        });
        return shopper.Id;
    }

    /// <summary>Dekont (kaydeder): durum, ödeme anı ve tutar; müşteri ve shopper verilmezse bilinmeyen.</summary>
    private async Task<Payment> AddReceiptAsync(Guid license, PaymentStatus status, DateTimeOffset paidAt, decimal amount = 100m,
        Guid? customer = null, Guid? shopper = null)
    {
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
            Status = status, WpfCustomerId = customer, ShopperId = shopper,
            ApprovedAt = status == PaymentStatus.Approved ? paidAt.AddMinutes(30) : null,
            RejectedAt = status == PaymentStatus.Rejected ? paidAt.AddMinutes(30) : null,
            CreatedAt = paidAt, UpdatedAt = paidAt.AddMinutes(30),
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>Ödemenin shopper push'ları (<c>data.paymentId</c>).</summary>
    private List<RecordingNotificationSender.ShopperNotification> PushesFor(Guid paymentId) =>
        _factory.Push.SentToShoppers
            .Where(n => n.Data is { } data && data.TryGetValue("paymentId", out var id) && id == paymentId.ToString())
            .ToList();

    /// <summary>Hareketi onaylatan ödemeler (<c>BankTransactionId</c>).</summary>
    private Task<List<Payment>> BankPaymentsAsync(Guid txId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().Where(p => p.BankTransactionId == txId).ToListAsync());

    /// <summary>"Evet"in gövdesi: müşteri seçicinin hex'iyle, istek kimliği verilmezse üretilir; <paramref name="receipt"/> dekont kolu,
    /// <paramref name="receiptStatus"/> dekontun ekranda görülen hâli; düz "Evet"te ikisi de boş, seçilen istek yok.</summary>
    private static object ConfirmBody(Guid customer, int revision, Guid? requestId = null, Guid? receipt = null,
        string? receiptStatus = null) =>
        new
        {
            wpfCustomerId = customer.ToString("N"),
            decisionRevision = revision,
            requestId = requestId ?? Guid.NewGuid(),
            receiptPaymentId = receipt,
            receiptStatus,
            paymentRequests = Array.Empty<object>(),
        };

    private static async Task<BankDecisionResultDto> ConfirmOkAsync(HttpClient client, Guid txId, object body)
    {
        var resp = await client.PostAsJsonAsync($"{Route}/{txId}/confirm", body);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankDecisionResultDto>())!;
    }

    // ── Taze InMemory (NotifyShopperAsync doğrudan) ───────────────────────────

    private static LicenseDbContext FreshDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"bank-shopper-push-{Guid.NewGuid():N}").Options);

    /// <summary>Yayıncı, lisansı ve ödeme bildirimi açık shopper (kaydeder); ad, e-posta, özet ve telefon üretilir.</summary>
    private static async Task<(Guid License, Guid Shopper)> SeedLicenseAndShopperAsync(LicenseDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"ops-{Guid.NewGuid():N}@example.test", Name = $"yayinci-{Guid.NewGuid():N}",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, LicenseKey = $"LDK-PUSH-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        var shopper = new OrderDeck.LicenseServer.Domain.Shopper
        {
            Id = Guid.NewGuid(), FullName = $"shopper-{Guid.NewGuid():N}", Phone = TestPhone.NewE164(), Address = "-",
            CreatedAt = now, UpdatedAt = now,
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);
        db.Shoppers.Add(shopper);
        await db.SaveChangesAsync();
        return (license.Id, shopper.Id);
    }

    /// <summary>Onaylı banka satırı (kaydedilmez: <see cref="PaymentDecisionEffects.NotifyShopperAsync"/> yalnız shopper'ı ve lisansı
    /// okur); tutar üretilir.</summary>
    private static Payment BankRow(Guid license, Guid shopper)
    {
        var now = DateTimeOffset.UtcNow;
        var txId = Guid.NewGuid();
        return new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.BankHuman, Amount = Random.Shared.Next(100, 999), PaidAt = now.AddHours(-1),
            PayerName = "", ReferansNo = $"bank:{txId:N}:1", BankTransactionId = txId, ShopperId = shopper,
            ApprovedAt = now, CreatedAt = now, UpdatedAt = now,
        };
    }

    /// <summary>Her gönderimde fırlatan gönderici (FCM ya da DB hatası yerine); denemeleri sayar.</summary>
    private sealed class ThrowingNotificationSender : INotificationSender
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public Task SendToCustomerAsync(Guid customerId, string title, string body,
            IReadOnlyDictionary<string, string>? data = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("test: gönderici düştü");

        public Task SendToShoppersAsync(IReadOnlyCollection<Guid> shopperIds, string title, string body,
            IReadOnlyDictionary<string, string>? data = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException("test: gönderici düştü");
        }
    }
}
