using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public class PanelPaymentsControllerTests : IClassFixture<OperatorPanelApiFactory>
{
    private readonly ApiFactory _factory;

    public PanelPaymentsControllerTests(OperatorPanelApiFactory factory) => _factory = factory;

    private async Task<(HttpClient client, Guid customerId, Guid licenseId)> CreateAuthedCustomerWithLicenseAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        Guid licenseId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var license = new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "LDK-PMT-" + Guid.NewGuid().ToString("N"),
                CustomerId = customerId,
                SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            };
            db.Licenses.Add(license);
            await db.SaveChangesAsync();
            licenseId = license.Id;
        }

        return (client, customerId, licenseId);
    }

    private async Task<Guid> SeedPaymentAsync(Guid licenseId, PaymentStatus status, string? refNo = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.Payments.Add(new Payment
        {
            Id = id,
            LicenseId = licenseId,
            PayerName = "Test Payer",
            Amount = 250.50m,
            PaidAt = now.AddHours(-1),
            ReferansNo = refNo ?? Guid.NewGuid().ToString("N"),
            Status = status,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
        return id;
    }

    private sealed record PaymentDto(
        Guid Id, Guid LicenseId, string PayerName, decimal Amount,
        DateTimeOffset PaidAt, string ReferansNo, string Status,
        DateTimeOffset CreatedAt, DateTimeOffset? ApprovedAt,
        DateTimeOffset? RejectedAt, string? RejectReason);

    [Fact]
    public async Task List_returns_only_own_pending_payments_by_default()
    {
        var (client, _, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        await SeedPaymentAsync(licenseId, PaymentStatus.Pending);
        await SeedPaymentAsync(licenseId, PaymentStatus.Pending);
        await SeedPaymentAsync(licenseId, PaymentStatus.Approved);

        var resp = await client.GetAsync("/api/panel/payments?status=pending");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await resp.Content.ReadFromJsonAsync<List<PaymentDto>>();
        body.Should().NotBeNull();
        body!.Should().HaveCount(2);
        body.Should().OnlyContain(p => p.Status == "pending");
    }

    [Fact]
    public async Task List_isolates_by_customer_license()
    {
        // Customer A
        var (clientA, _, licenseA) = await CreateAuthedCustomerWithLicenseAsync();
        await SeedPaymentAsync(licenseA, PaymentStatus.Pending);

        // Customer B with different license
        var (clientB, _, licenseB) = await CreateAuthedCustomerWithLicenseAsync();
        await SeedPaymentAsync(licenseB, PaymentStatus.Pending);
        await SeedPaymentAsync(licenseB, PaymentStatus.Pending);

        var respA = await clientA.GetAsync("/api/panel/payments?status=pending");
        var bodyA = await respA.Content.ReadFromJsonAsync<List<PaymentDto>>();
        bodyA!.Should().HaveCount(1, "A only sees own pending");

        var respB = await clientB.GetAsync("/api/panel/payments?status=pending");
        var bodyB = await respB.Content.ReadFromJsonAsync<List<PaymentDto>>();
        bodyB!.Should().HaveCount(2, "B only sees own pending");
    }

    [Fact]
    public async Task List_returns_400_for_invalid_status()
    {
        var (client, _, _) = await CreateAuthedCustomerWithLicenseAsync();
        var resp = await client.GetAsync("/api/panel/payments?status=garbage");
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task List_without_auth_returns_401()
    {
        var client = _factory.CreateClient();
        var resp = await client.GetAsync("/api/panel/payments");
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Approve_transitions_pending_to_approved()
    {
        var (client, customerId, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentId = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);

        var resp = await client.PostAsync($"/api/panel/payments/{paymentId}/approve", null);
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var payment = await db.Payments.FirstAsync(p => p.Id == paymentId);
        payment.Status.Should().Be(PaymentStatus.Approved);
        payment.ApprovedAt.Should().NotBeNull();
        payment.ApprovedByCustomerId.Should().Be(customerId);
    }

    /// <summary>Merge'le canlı yüzey (S3b planı Görev 10, Karar 11 g-h, Review Focus 5): panelin bugünkü isteği (axios, veri yok:
    /// gövdesiz, Content-Type'sız) bankasız lisansta, adaysız banka lisansında (bayrak kapalı: prod'daki banka lisansı) ve
    /// <c>enabled</c> lisansta bugünkü gibi 204 döner. Düz dekont onayı <c>ApprovalSource = ReceiptHuman</c> yazar (tasarım §2.3,
    /// §11.1); onaylayan kiracı ikisinde de, <c>ApprovedByOperatorId</c> personelde personelin Id'si, sahipte boş.</summary>
    [Theory]
    [InlineData("bankasiz")]
    [InlineData("kapali-banka")]
    [InlineData("enabled")]
    public async Task Govdesiz_onay_bugunku_gibi_204_ReceiptHuman_ve_personelde_operator(string lisans)
    {
        var (owner, customerId, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        await ShapeBankAsync(licenseId, lisans);
        var staff = await PanelOperatorHelper.StaffClientAsync(_factory, owner);
        var operatorId = await OperatorIdAsync(licenseId);
        var byOwner = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);
        var byStaff = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);

        var ownerResp = await owner.PostAsync($"/api/panel/payments/{byOwner}/approve", null);
        var staffResp = await staff.PostAsync($"/api/panel/payments/{byStaff}/approve", null);

        foreach (var resp in new[] { ownerResp, staffResp })
        {
            resp.RequestMessage!.Content.Should().BeNull("panelin isteği gövdesiz ve Content-Type'sız");
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
        }
        var approvedByOwner = await ReadPaymentAsync(byOwner);
        (approvedByOwner.Status, approvedByOwner.ApprovalSource, approvedByOwner.ApprovedByCustomerId,
                approvedByOwner.ApprovedByOperatorId)
            .Should().Be((PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman, (Guid?)customerId,
                (Guid?)null), "sahipte personel boş");
        var approvedByStaff = await ReadPaymentAsync(byStaff);
        (approvedByStaff.Status, approvedByStaff.ApprovalSource, approvedByStaff.ApprovedByCustomerId,
                approvedByStaff.ApprovedByOperatorId)
            .Should().Be((PaymentStatus.Approved, (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman, (Guid?)customerId,
                (Guid?)operatorId), "personelde personelin Id'si");
    }

    [Fact]
    public async Task Approve_returns_409_for_already_decided_payment()
    {
        var (client, _, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentId = await SeedPaymentAsync(licenseId, PaymentStatus.Approved);

        var resp = await client.PostAsync($"/api/panel/payments/{paymentId}/approve", null);
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Approve_other_customer_payment_returns_404()
    {
        var (_, _, licenseA) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentA = await SeedPaymentAsync(licenseA, PaymentStatus.Pending);

        // Customer B tries to approve A's payment
        var (clientB, _, _) = await CreateAuthedCustomerWithLicenseAsync();
        var resp = await clientB.PostAsync($"/api/panel/payments/{paymentA}/approve", null);
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Reject_with_reason_persists_status_and_reason()
    {
        var (client, customerId, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentId = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);

        var resp = await client.PostAsJsonAsync($"/api/panel/payments/{paymentId}/reject",
            new { reason = "tutar uyusmuyor" });
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var payment = await db.Payments.FirstAsync(p => p.Id == paymentId);
        payment.Status.Should().Be(PaymentStatus.Rejected);
        payment.RejectedAt.Should().NotBeNull();
        payment.RejectedByCustomerId.Should().Be(customerId);
        payment.RejectReason.Should().Be("tutar uyusmuyor");
    }

    [Fact]
    public async Task Reject_with_empty_reason_persists_null()
    {
        var (client, _, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentId = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);

        var resp = await client.PostAsJsonAsync($"/api/panel/payments/{paymentId}/reject",
            new { reason = "" });
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var payment = await db.Payments.FirstAsync(p => p.Id == paymentId);
        payment.RejectReason.Should().BeNull();
    }

    // ─── Decision contract (approve + reject) ────────────────────────────────

    private static Task<HttpResponseMessage> DecideAsync(HttpClient client, Guid paymentId, string action) =>
        action == "approve"
            ? client.PostAsync($"/api/panel/payments/{paymentId}/approve", null)
            : client.PostAsJsonAsync($"/api/panel/payments/{paymentId}/reject", new { reason = "tutar uyusmuyor" });

    private async Task<Payment> ReadPaymentAsync(Guid paymentId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId);
    }

    [Theory]
    [InlineData("approve", PaymentStatus.Approved)]
    [InlineData("approve", PaymentStatus.Rejected)]
    [InlineData("reject", PaymentStatus.Approved)]
    [InlineData("reject", PaymentStatus.Rejected)]
    public async Task Deciding_a_decided_payment_returns_409_not_pending_and_leaves_the_row(
        string action, PaymentStatus decided)
    {
        var (client, _, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentId = await SeedPaymentAsync(licenseId, decided);
        var before = await ReadPaymentAsync(paymentId);

        var resp = await DecideAsync(client, paymentId, action);

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        resp.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("title").GetString().Should().Be("not-pending");
        problem.RootElement.GetProperty("detail").GetString().Should().Be("Bu ödeme zaten karara bağlanmış.");
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(409);
        (await ReadPaymentAsync(paymentId)).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task Deciding_another_customers_payment_returns_404_and_leaves_it_pending(string action)
    {
        var (_, _, licenseA) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentA = await SeedPaymentAsync(licenseA, PaymentStatus.Pending);
        var before = await ReadPaymentAsync(paymentA);

        var (clientB, _, _) = await CreateAuthedCustomerWithLicenseAsync();
        var resp = await DecideAsync(clientB, paymentA, action);

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadPaymentAsync(paymentA)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Approve_stamps_only_approval_fields_with_one_instant()
    {
        var (client, customerId, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentId = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);
        var before = await ReadPaymentAsync(paymentId);

        (await DecideAsync(client, paymentId, "approve")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var after = await ReadPaymentAsync(paymentId);
        after.UpdatedAt.Should().BeAfter(before.UpdatedAt, "WPF'in payments/since imleci bu damgayla ilerler");
        before.Status = PaymentStatus.Approved;
        before.ApprovedAt = after.UpdatedAt;
        before.ApprovedByCustomerId = customerId;
        // Düz dekont onayının kaynağı (S3b planı Karar 11 h); sahipte personel boş kalır.
        before.ApprovalSource = PaymentApprovalSource.ReceiptHuman;
        before.UpdatedAt = after.UpdatedAt;
        after.Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Reject_stamps_only_rejection_fields_with_one_instant()
    {
        var (client, customerId, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentId = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);
        var before = await ReadPaymentAsync(paymentId);

        (await DecideAsync(client, paymentId, "reject")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var after = await ReadPaymentAsync(paymentId);
        after.UpdatedAt.Should().BeAfter(before.UpdatedAt, "WPF'in payments/since imleci bu damgayla ilerler");
        before.Status = PaymentStatus.Rejected;
        before.RejectedAt = after.UpdatedAt;
        before.RejectedByCustomerId = customerId;
        before.RejectReason = "tutar uyusmuyor";
        before.UpdatedAt = after.UpdatedAt;
        after.Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Reject_trims_the_reason_then_cuts_it_at_500_characters()
    {
        var (client, _, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentId = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);

        var resp = await client.PostAsJsonAsync($"/api/panel/payments/{paymentId}/reject",
            new { reason = "  " + new string('a', 499) + "bc  " });

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReadPaymentAsync(paymentId)).RejectReason.Should().Be(new string('a', 499) + "b");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Reject_without_a_usable_reason_persists_null(string? reason)
    {
        var (client, _, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var paymentId = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);

        var resp = await client.PostAsJsonAsync($"/api/panel/payments/{paymentId}/reject", new { reason });

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReadPaymentAsync(paymentId)).RejectReason.Should().BeNull();
    }

    [Fact]
    public async Task Staff_decisions_are_stamped_with_the_tenant_customer_id()
    {
        var (owner, customerId, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var approved = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);
        var rejected = await SeedPaymentAsync(licenseId, PaymentStatus.Pending);
        var staff = await PanelOperatorHelper.StaffClientAsync(_factory, owner);

        (await DecideAsync(staff, approved, "approve")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await DecideAsync(staff, rejected, "reject")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ReadPaymentAsync(approved)).ApprovedByCustomerId.Should().Be(customerId);
        (await ReadPaymentAsync(rejected)).RejectedByCustomerId.Should().Be(customerId);
        // Personelin onayı personelin Id'sini de taşır (tasarım §2.3, §11.1; S3b planı Karar 11 h).
        (await ReadPaymentAsync(approved)).ApprovedByOperatorId.Should().Be(await OperatorIdAsync(licenseId));
    }

    /// <summary>Lisansın tek personel operatörünün Id'si (<see cref="PanelOperatorHelper.StaffClientAsync"/> açar).</summary>
    private async Task<Guid> OperatorIdAsync(Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorUsers.AsNoTracking().Where(o => o.LicenseId == licenseId).Select(o => o.Id).SingleAsync();
    }

    /// <summary>Lisansın banka hâli (kaydeder): <c>bankasiz</c> dokunulmaz (bağlantısız, <c>Since</c>'siz); <c>kapali-banka</c>
    /// bağlantılı ve <c>Since</c>'li, bayrak kapalı (prod'daki banka lisansı); <c>enabled</c> ayrıca bayrak açık.</summary>
    private async Task ShapeBankAsync(Guid licenseId, string lisans)
    {
        if (lisans == "bankasiz") return;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = await db.Licenses.SingleAsync(l => l.Id == licenseId);
        license.BankQuestionsSince = now.AddDays(-3);
        license.BankQuestionsEnabled = lisans == "enabled";
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
            Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    // ─── Banka satırı (S2b; tasarım §2.3): banka satırını "Evet" yazar (karar servisi) ────

    /// <summary>Banka onayının ödemesi, tasarım §2.3'ün biçiminde (adsız, PDF'siz, referansı <c>bank:</c>). Değerler üretilir.</summary>
    private async Task<Guid> SeedBankPaymentAsync(Guid licenseId, PaymentStatus status)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var txId = Guid.NewGuid();
        var p = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Source = PaymentSource.Bank, PayerName = "", Amount = 250.50m,
            PaidAt = now.AddHours(-1), ReferansNo = $"bank:{txId:N}:1", BankTransactionId = txId, Status = status,
            ApprovalSource = PaymentApprovalSource.BankHuman, ApprovedAt = status == PaymentStatus.Approved ? now : null,
            RejectedAt = status == PaymentStatus.Rejected ? now : null, CreatedAt = now, UpdatedAt = now,
        };
        db.Payments.Add(p);
        await db.SaveChangesAsync();
        return p.Id;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("approved")]
    [InlineData("rejected")]
    public async Task Liste_banka_satirini_dondurmez(string? status)
    {
        // Banka onayları yalnız havale listesinde görünür (tasarım §2.3, §7): dekont listesine düşseydi adsız satırlar dekontları
        // sayfadan iter, personelin süzgecini aşardı. Geri alınan banka onayı Rejected kalır (§2.3); durumsuz istek hepsini ister.
        var (client, _, licenseId) = await CreateAuthedCustomerWithLicenseAsync();
        var state = status is null ? PaymentStatus.Approved : Enum.Parse<PaymentStatus>(status, ignoreCase: true);
        var receipt = await SeedPaymentAsync(licenseId, state);
        var bank = await SeedBankPaymentAsync(licenseId, state);

        var resp = await client.GetAsync(status is null ? "/api/panel/payments" : $"/api/panel/payments?status={status}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<List<PaymentDto>>())!.Select(p => p.Id)
            .Should().Contain(receipt).And.NotContain(bank, "banka satırı dekont listesinde yok");
    }

    // NOTE: Duplicate referansNo protection (unique index on LicenseId+ReferansNo)
    // configured in LicenseDbContext.OnModelCreating but cannot be verified against
    // the EF Core InMemory provider, which ignores unique constraints. The migration
    // generates a real unique index for SQL Server in production. Integration coverage
    // would require a real DB fixture (out of scope for this PR).
}
