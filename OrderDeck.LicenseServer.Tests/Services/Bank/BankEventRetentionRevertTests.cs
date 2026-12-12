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
/// Olay saklaması ile geri almanın uçtan ucu (S4 planı Görev 11, Karar 14; tasarım §11.2, §12 494), InMemory. Karar olayları 24 ay
/// sonra silinir; bankadan onaylanmış ödemenin (banka satırı ya da "Evet" dekontu) <c>SameAsBankPayment</c> ve <c>Confirmed</c>
/// olayları ödeme onaylı kaldıkça kişi alanı boşaltılarak kalır. Böylece 24 aydan eski bir onayın sahip tarafından geri alınması
/// "Aynı ödeme" dekontlarını yine açar (<c>ReopenSameAsBankReceiptsAsync</c> olaydan okur) ve hareketi silinmiş onayda IBAN özetini
/// <c>Confirmed</c> olayının <c>memoryId</c>'sinden <c>Disputed</c> yapar. Onaylar gerçek uçlardan ("Evet", dekont onayı) kurulur;
/// olayların anı (ve "Aynı ödeme" kapanışının ret anı, olayın anıyla eşit kalsın diye) 25 ay geriye çekilir, saklama işi üretimin
/// DI'ından koşar (bütün lisanslarda: sınıfın paylaşılan veritabanında öbür testin eskitilmiş verisine de dokunabilir; iddialar
/// lisansla süzülür). <see cref="BankRevertTests"/>'in yardımcıları kopyalanmıştır.
/// Tohumlar üretilir (kimlik, kullanıcı adı, telefon, özet).
/// </summary>
public sealed class BankEventRetentionRevertTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers";
    private const string Platform = "instagram";

    private readonly BankTransfersApiFactory _factory;

    public BankEventRetentionRevertTests(BankTransfersApiFactory factory) => _factory = factory;

    [Fact]
    public async Task _24_aydan_eski_onayin_geri_almasi_Ayni_odeme_dekontunu_yine_acar()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-6), 450m, row: m => Propose(m, customer));
        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1));
        var bank = (await BankPaymentsAsync(tx.Id)).Should().ContainSingle().Subject;
        var same = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-4), 450m, customer, shopper);
        (await ApproveReceiptRawAsync(tenant.Client, same.Id, "same", bank.Id)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PaymentAsync(same.Id)).Status.Should().Be(PaymentStatus.Rejected, "ön koşul: Aynı ödeme ile kapandı");
        // Satır doğrudan tohumlandığı için uçlar değerlendirme olayı yazmadı: istisna dışı bir olay tohumlanır, yoksa "öbürleri 24
        // ayda gider" iddiası boş kalırdı.
        await WithDbAsync(async db =>
        {
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = license, CreatedAt = now.AddHours(-6), TxId = tx.Id,
                ActorKind = BankDecisionActorKind.System, Surface = BankDecisionSurface.Sink, Action = BankDecisionActions.Evaluated,
                RuleVersion = BankAutoApproveRule.Version, WpfCustomerId = customer,
            });
            await db.SaveChangesAsync();
        });
        (await LicenseEventsAsync(license)).Select(e => e.Action).Should().Contain(BankDecisionActions.Evaluated, "ön koşul");

        await AgeEventsAndRunRetentionAsync(license, same.Id);

        var events = await LicenseEventsAsync(license);
        events.Select(e => e.Action).Should().BeEquivalentTo(
            new[] { BankDecisionActions.Confirmed, BankDecisionActions.SameAsBankPayment },
            "canlı banka ödemesinin iki durum olayı kalır, öbürleri 24 ayda gider");
        events.Should().OnlyContain(e => e.WpfCustomerId == null, "istisnadaki olay kimlik taşımaz");
        (await PaymentAsync(bank.Id)).Status.Should().Be(PaymentStatus.Approved, "ön koşul: ödeme onaylı");

        (await RevertOkAsync(tenant.Client, tx.Id, RevertBody("not-customer-payment", 2)))
            .Should().Be(new BankRevertResultDto("unmatched", 3, "rejected", false, false, false));

        (await PaymentAsync(same.Id)).Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Pending, RejectedAt = (DateTimeOffset?)null, RejectReason = (string?)null,
        }, "24 aydan eski onayın geri alınması Aynı ödeme dekontunu yine açar");
    }

    [Fact]
    public async Task _24_aydan_eski_Evet_dekontu_onayinin_geri_almasi_dekontu_acar_Disputed_yazar()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var shopper = await AddShopperLinkAsync(license, customer);
        var hash = NewHash();
        // Gölgede öğrenilmiş çift (başka havaleden): "Evet" onu tazeler, Confirmed olayının memoryId'si olur; bu hareketin öğrettiği
        // çift yoktur, Disputed yalnız olaydan bulunur.
        var older = await AddTransferAsync(license, PaymentMatchDecision.None, now.AddDays(-20),
            row: m => DecideManually(m, customer, now.AddDays(-20)), shape: Iban(hash));
        var bond = await AddBondAsync(license, customer, hash, IbanMemorySource.HumanApproval, older.Id, older.OccurredAt,
            older.OccurredAt);
        var tx = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), 200m, row: m => Propose(m, customer),
            shape: Iban(hash));
        var receipt = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-3.5), 200m, customer, shopper);
        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, receipt: receipt.Id, receiptStatus: "pending"));
        (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(new
        {
            Source = PaymentSource.Receipt, Status = PaymentStatus.Approved,
            ApprovalSource = (PaymentApprovalSource?)PaymentApprovalSource.BankHuman, BankTransactionId = (Guid?)tx.Id,
        }, "ön koşul: Bu dekontu onayla");
        MemoryIdOf((await EventsAsync(tx.Id)).Single(e => e.Action == BankDecisionActions.Confirmed))
            .Should().Be(bond, "ön koşul: olayın memoryId'si tazelenen çift");
        var same = await AddReceiptAsync(license, PaymentStatus.Pending, now.AddHours(-2), 200m, customer, shopper);
        (await ApproveReceiptRawAsync(tenant.Client, same.Id, "same", receipt.Id)).StatusCode
            .Should().Be(HttpStatusCode.NoContent, "ön koşul: Aynı ödeme Evet dekontuna");
        (await PaymentAsync(same.Id)).Status.Should().Be(PaymentStatus.Rejected, "ön koşul");
        (await IbanStateAsync(license, hash))!.Disputed.Should().BeFalse("ön koşul");

        await AgeEventsAndRunRetentionAsync(license, same.Id, deleteTransaction: tx.Id);

        (await WithDbAsync(db => db.BankTransactions.AsNoTracking().AnyAsync(t => t.Id == tx.Id)))
            .Should().BeFalse("ön koşul: hareket 180. günde silindi");
        (await BondsAsync(license, hash)).Should().ContainSingle("ön koşul: tazelenen çift kalır").Which.Id.Should().Be(bond);
        var events = await LicenseEventsAsync(license);
        events.Where(e => e.PaymentId == receipt.Id || e.RelatedPaymentId == receipt.Id).Select(e => e.Action)
            .Should().BeEquivalentTo(new[] { BankDecisionActions.Confirmed, BankDecisionActions.SameAsBankPayment },
                "Evet dekontu bankadan onaylıdır: Source süzülmez");
        events.Should().OnlyContain(e => e.WpfCustomerId == null, "istisnadaki olay kimlik taşımaz");

        (await RevertOkAsync(tenant.Client, tx.Id, MissingRevertBody("other")))
            .Should().Be(new BankRevertResultDto(null, null, "pending", false, false, false));

        (await PaymentAsync(receipt.Id)).Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Pending, BankTransactionId = (Guid?)null, ApprovalSource = (PaymentApprovalSource?)null,
        }, "Evet dekontu incelemeye döner");
        (await PaymentAsync(same.Id)).Should().BeEquivalentTo(new
        {
            Status = PaymentStatus.Pending, RejectedAt = (DateTimeOffset?)null, RejectReason = (string?)null,
        }, "Aynı ödeme dekontu açılır");
        (await IbanStateAsync(license, hash))!.Disputed.Should().BeTrue("özet Confirmed olayının memoryId'sinden Disputed");
    }

    /// <summary>Lisansın olaylarının anını ve "Aynı ödeme" dekontunun ret anını 25 ay geriye çeker (ikisi eşit kalır: geri alma
    /// kapanışı olayın anıyla tanır); <paramref name="deleteTransaction"/> verilirse hareketin işlem ve çekim anı 181 gün geriye
    /// çekilir. Sonra saklama işi üretimin DI'ından koşar.</summary>
    private async Task AgeEventsAndRunRetentionAsync(Guid license, Guid sameReceipt, Guid? deleteTransaction = null)
    {
        await WithDbAsync(async db =>
        {
            foreach (var e in await db.BankDecisionEvents.Where(e => e.LicenseId == license).ToListAsync())
                e.CreatedAt = e.CreatedAt.AddMonths(-25);
            var same = await db.Payments.SingleAsync(p => p.Id == sameReceipt);
            same.RejectedAt = same.RejectedAt!.Value.AddMonths(-25);
            if (deleteTransaction is { } txId)
            {
                var tx = await db.BankTransactions.SingleAsync(t => t.Id == txId);
                var expired = DateTimeOffset.UtcNow.AddDays(-181);
                (tx.OccurredAt, tx.FetchedAt) = (expired, expired);
            }
            await db.SaveChangesAsync();
        });
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BankDataRetentionJob>().RunAsync(CancellationToken.None);
    }

    private Task<List<BankDecisionEvent>> LicenseEventsAsync(Guid license) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking().Where(e => e.LicenseId == license).ToListAsync());

    // --- BankRevertTests'in yardımcılarının kopyası ---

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

    /// <summary>Kiracının banka lisansı (kaydeder), <c>enabled</c>: geçerli, soru bayrağı açık, <c>Since</c> üç gün önce,
    /// eşleştirmeye açık bağlantı.</summary>
    private async Task<Guid> AddLicenseAsync(Guid customerId)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"LDK-OLAY-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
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

    /// <summary>Gelen hareket ve eşleşme satırı (kaydeder): karar, revizyon 1, öneri yok, kişi düzeyi sürüm; <paramref name="row"/>
    /// satırı, <paramref name="shape"/> hareketi biçimler.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, PaymentMatchDecision decision, DateTimeOffset occurredAt,
        decimal amount = 100m, Action<PaymentMatch>? row = null, Action<BankTransaction>? shape = null)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = $"EFT {NewLetters(6)}", TransactionCode = "FT", FetchedAt = occurredAt,
        };
        shape?.Invoke(tx);
        var match = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Layer = PaymentMatchLayer.None, Decision = decision, DecisionRevision = decision == PaymentMatchDecision.None ? 0 : 1,
            DecidedVia = decision == PaymentMatchDecision.None ? null : BankDecisionSurface.Sink,
            MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = occurredAt, UpdatedAt = occurredAt,
        };
        row?.Invoke(match);
        await WithDbAsync(async db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(match);
            await db.SaveChangesAsync();
        });
        return tx;
    }

    /// <summary>Satırın kullanıcı adı önerisi (eşleştiricinin yazdığı biçimde).</summary>
    private static void Propose(PaymentMatch m, Guid customer)
    {
        m.ProposedWpfCustomerId = customer;
        m.Status = PaymentMatchStatus.Proposed;
        m.Layer = PaymentMatchLayer.UsernameInDescription;
        m.Confidence = PaymentMatcher.UsernameConfidence;
        m.Evidence = "username";
    }

    /// <summary>Yönetici elle kararı (dekontsuz): gerçek müşteri, karar anı ve IBAN doğrulama işareti (havalenin işlem anı).</summary>
    private static void DecideManually(PaymentMatch m, Guid customer, DateTimeOffset occurredAt)
    {
        m.ActualWpfCustomerId = customer;
        m.DecidedAt = occurredAt.AddMinutes(20);
        m.IbanConfirmedAt = occurredAt;
        m.Status = PaymentMatchStatus.ManualOnly;
    }

    /// <summary>Üretilmiş IBAN özeti (64 hex).</summary>
    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Hareketin karşı IBAN'ı: özet ve maskeli biçim (üretilir), özet geçerli IBAN'dan.</summary>
    private static Action<BankTransaction> Iban(string hash) => t =>
    {
        t.CounterpartyIbanHash = hash;
        t.CounterpartyIbanHashValid = true;
        t.CounterpartyIbanMasked = $"TR{Random.Shared.Next(10, 99)} **** **** **** {Random.Shared.Next(1000, 9999)}";
    };

    /// <summary>IBAN bağı (kaydeder); Id'si döner.</summary>
    private async Task<Guid> AddBondAsync(Guid license, Guid customer, string hash, IbanMemorySource source, Guid? sourceTx,
        DateTimeOffset createdAt, DateTimeOffset? lastConfirmedAt)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = id, LicenseId = license, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..", LearnedFrom = source,
                SourceBankTransactionId = sourceTx, CreatedAt = createdAt, LastConfirmedAt = lastConfirmedAt,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private Task<BankIbanState?> IbanStateAsync(Guid license, string hash) =>
        WithDbAsync(db => db.BankIbanStates.AsNoTracking().SingleOrDefaultAsync(s => s.LicenseId == license && s.IbanHash == hash));

    private Task<List<CustomerIbanMemory>> BondsAsync(Guid license, string hash) =>
        WithDbAsync(db => db.CustomerIbanMemories.AsNoTracking()
            .Where(m => m.LicenseId == license && m.IbanHash == hash).ToListAsync());

    /// <summary>Dekont (kaydeder): durum, ödeme anı ve tutar.</summary>
    private async Task<Payment> AddReceiptAsync(Guid license, PaymentStatus status, DateTimeOffset paidAt, decimal amount,
        Guid customer, Guid shopper)
    {
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
            Status = status, WpfCustomerId = customer, ShopperId = shopper, PayerName = "", CreatedAt = paidAt,
            UpdatedAt = paidAt.AddMinutes(30),
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        });
        return receipt;
    }

    /// <summary>Karar olayının <c>DetailsJson</c>'ındaki <c>memoryId</c> ("Evet"in <c>Confirmed</c>'ı).</summary>
    private static Guid? MemoryIdOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var memoryId = document.RootElement.GetProperty("memoryId");
        return memoryId.ValueKind == JsonValueKind.Null ? null : memoryId.GetGuid();
    }

    private Task<Payment> PaymentAsync(Guid paymentId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId));

    /// <summary>Müşterinin shopper'ı ve lisanstaki bağlantısı (kaydeder). Telefon üretilir. Shopper'ın Id'si döner.</summary>
    private async Task<Guid> AddShopperLinkAsync(Guid license, Guid customer)
    {
        var now = DateTimeOffset.UtcNow;
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = $"Alici {NewLetters(6)}", Phone = TestPhone.NewE164(), Address = "-",
            CreatedAt = now, UpdatedAt = now,
        };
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

    /// <summary>Hareketin olayları, an (eşitlikte Id) sırasıyla.</summary>
    private Task<List<BankDecisionEvent>> EventsAsync(Guid txId) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.TxId == txId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync());

    /// <summary>Hareketi onaylatan banka satırları (<c>Source = Bank</c>).</summary>
    private Task<List<Payment>> BankPaymentsAsync(Guid txId) =>
        WithDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == txId && p.Source == PaymentSource.Bank).ToListAsync());

    /// <summary>"Evet"in gövdesi: müşteri seçicinin hex'iyle, istek kimliği üretilir; <paramref name="receipt"/> dekont kolu,
    /// <paramref name="receiptStatus"/> dekontun ekranda görülen hâli.</summary>
    private static object ConfirmBody(Guid customer, int revision, Guid? receipt = null, string? receiptStatus = null) =>
        new
        {
            wpfCustomerId = customer.ToString("N"),
            decisionRevision = revision,
            requestId = Guid.NewGuid(),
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

    /// <summary>Dekont onayı "Aynı ödeme" seçimiyle (<c>POST /api/panel/payments/{id}/approve</c>).</summary>
    private static Task<HttpResponseMessage> ApproveReceiptRawAsync(HttpClient client, Guid receiptId, string choice,
        Guid bankPaymentId) =>
        client.PostAsJsonAsync($"/api/panel/payments/{receiptId}/approve",
            new { bankChoice = choice, bankPaymentIds = new[] { bankPaymentId } });

    /// <summary>Geri almanın gövdesi: gerekçe telde kebab, istek kimliği üretilir.</summary>
    private static object RevertBody(string reason, int revision) =>
        new { reason, decisionRevision = revision, requestId = Guid.NewGuid() };

    /// <summary>Hareketi silinmiş onayın geri almasının gövdesi (<c>decisionRevision</c> yok).</summary>
    private static object MissingRevertBody(string reason) => new { reason, requestId = Guid.NewGuid() };

    private static async Task<BankRevertResultDto> RevertOkAsync(HttpClient client, Guid txId, object body)
    {
        var resp = await client.PostAsJsonAsync($"{Route}/{txId}/revert", body);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankRevertResultDto>())!;
    }
}
