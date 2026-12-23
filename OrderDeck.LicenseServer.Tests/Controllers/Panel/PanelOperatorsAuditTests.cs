using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// PR audit-log (2026-05-15): PanelOperatorsController.Invite/Delete'in
/// AuditLogEntry tablosuna OperatorInvited / OperatorDeleted event'leri
/// yazdığını doğrular. Owner attribution + targetId + details payload
/// kontrol edilir.
///
/// Fabrika panel eşiğini bağlar: eleman testi daveti bölüm seçimiyle yapar (<see cref="PanelOperatorHelper"/>).
/// Seçimsiz davet eden diğer testler eşikten etkilenmez.
/// </summary>
public class PanelOperatorsAuditTests : IClassFixture<OperatorPanelApiFactory>
{
    private readonly ApiFactory _factory;
    public PanelOperatorsAuditTests(OperatorPanelApiFactory factory) => _factory = factory;

    private static string DummyPassword() => "pwd-" + Guid.NewGuid().ToString("N");

    private sealed record OperatorDto(
        Guid Id, Guid LicenseId, string Email, string Name, string Role,
        DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, DateTimeOffset? RevokedAt);

    /// <summary>Girişle jeton alan sahip ve etkin lisansı; <c>ownerEmail</c> jetondaki <c>email</c> claim'idir.</summary>
    private async Task<(HttpClient client, Guid customerId, Guid licenseId, string ownerEmail)> SeedAsync(
        string? ownerEmail = null)
    {
        ownerEmail ??= $"owner-{Guid.NewGuid():N}@example.com";
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory, ownerEmail);
        Guid licenseId;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = "LDK-OPAUDIT-" + Guid.NewGuid().ToString("N"),
            CustomerId = customerId,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);
        licenseId = license.Id;
        await db.SaveChangesAsync();
        return (client, customerId, licenseId, ownerEmail);
    }

    [Fact]
    public async Task Invite_writes_OperatorInvited_audit_entry()
    {
        var (client, customerId, _, ownerEmail) = await SeedAsync();

        var resp = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "ali.audit@example.com",
            name = "Ali Audit",
            password = DummyPassword()
        });
        resp.EnsureSuccessStatusCode();
        var created = await resp.Content.ReadFromJsonAsync<OperatorDto>();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var entry = await db.AuditLogs
            .OrderByDescending(a => a.OccurredAt)
            .FirstOrDefaultAsync(a => a.EventType == AuditEvents.OperatorInvited
                && a.TargetId == created!.Id.ToString());

        entry.Should().NotBeNull("Invite endpoint must write an audit row");
        entry!.AdminId.Should().Be(customerId);   // owner attribution
        entry.AdminUsername.Should().Be(ownerEmail, "satır sahibi jetondaki e-postayla anılır");
        entry.TargetType.Should().Be(AuditTargets.Operator);
        entry.Details.Should().Contain("ali.audit@example.com");
        entry.Details.Should().Contain("Ali Audit");
        entry.Details.Should().Contain("staff");
    }

    /// <summary>
    /// Kayıt e-posta uzunluğunu sınırlamaz (Customer.Email 256), denetim sütunu daha dar: sığmayan değeri SQL Server
    /// yazmaz, hata verir, davet ise o noktada çoktan commit edilmiştir. Aktör sütun boyuna kırpılır. Boy modelden
    /// okunur; InMemory boy sınırı uygulamadığı için yazılan değer karşılaştırılır.
    /// </summary>
    [Fact]
    public async Task Invite_cuts_a_long_owner_email_to_the_audit_column()
    {
        var ownerEmail = $"owner-{Guid.NewGuid():N}@sub-{Guid.NewGuid():N}.example.com";
        var (client, _, _, _) = await SeedAsync(ownerEmail);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var column = db.Model.FindEntityType(typeof(AuditLogEntry))!
            .FindProperty(nameof(AuditLogEntry.AdminUsername))!.GetMaxLength()!.Value;
        ownerEmail.Length.Should().BeGreaterThan(column, "adres sütuna sığmamalı ki kırpma sınansın");

        var resp = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = $"staff-{Guid.NewGuid():N}@example.com",
            name = "Staff",
            password = DummyPassword()
        });
        resp.EnsureSuccessStatusCode();
        var created = await resp.Content.ReadFromJsonAsync<OperatorDto>();

        var entry = await db.AuditLogs.AsNoTracking()
            .SingleAsync(a => a.EventType == AuditEvents.OperatorInvited && a.TargetId == created!.Id.ToString());
        entry.AdminUsername.Should().Be(ownerEmail[..column]);
    }

    [Fact]
    public async Task Delete_writes_OperatorDeleted_audit_entry()
    {
        var (client, customerId, _, ownerEmail) = await SeedAsync();

        // Önce bir operator yarat.
        var createResp = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "del.audit@example.com",
            name = "Del Audit",
            password = DummyPassword()
        });
        var created = await createResp.Content.ReadFromJsonAsync<OperatorDto>();

        // Sonra sil.
        var delResp = await client.DeleteAsync($"/api/panel/operators/{created!.Id}");
        delResp.EnsureSuccessStatusCode();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var entry = await db.AuditLogs
            .OrderByDescending(a => a.OccurredAt)
            .FirstOrDefaultAsync(a => a.EventType == AuditEvents.OperatorDeleted
                && a.TargetId == created.Id.ToString());

        entry.Should().NotBeNull("Delete endpoint must write an audit row");
        entry!.AdminId.Should().Be(customerId);
        entry.AdminUsername.Should().Be(ownerEmail, "satır sahibi jetondaki e-postayla anılır");
        entry.TargetType.Should().Be(AuditTargets.Operator);
        entry.Details.Should().Contain("del.audit@example.com");
    }

    [Fact]
    public async Task Invite_409_duplicate_does_not_double_log()
    {
        var (client, _, _, _) = await SeedAsync();

        await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "dup.audit@example.com",
            name = "Dup",
            password = DummyPassword()
        });

        // İlk başarılı, ikinci 409 — sadece bir audit kaydı olmalı.
        await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "dup.audit@example.com",
            name = "Dup2",
            password = DummyPassword()
        });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var count = await db.AuditLogs
            .CountAsync(a => a.EventType == AuditEvents.OperatorInvited
                && a.Details!.Contains("dup.audit@example.com"));

        count.Should().Be(1, "duplicate email should reject without audit row");
    }

    [Fact]
    public async Task Delete_404_cross_tenant_does_not_log()
    {
        var (client1, _, _, _) = await SeedAsync();
        var (client2, _, _, _) = await SeedAsync();

        // Client1 bir operator yaratsın.
        var createResp = await client1.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "cross.audit@example.com",
            name = "X",
            password = DummyPassword()
        });
        var created = await createResp.Content.ReadFromJsonAsync<OperatorDto>();

        // Client2 silmeye çalışsın → 404, audit log yazılmamalı.
        await client2.DeleteAsync($"/api/panel/operators/{created!.Id}");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var deleteEntries = await db.AuditLogs
            .CountAsync(a => a.EventType == AuditEvents.OperatorDeleted
                && a.TargetId == created.Id.ToString());

        deleteEntries.Should().Be(0, "404 cross-tenant should not produce audit row");
    }

    /// <summary>
    /// Eleman bu denetleyicide denetim satırı yazan bir uca ulaşamaz (davet ve silme sahibe ayrılmış); aynı yardımcı
    /// eleman jetonunda da e-postayı bulmalı. Jeton gerçek girişten alınır ve Bearer-Customer şemasından geçirilir:
    /// claim adlarını şemanın handler'ı eşler, elle kurulmuş bir principal bunu kanıtlamaz.
    /// </summary>
    [Fact]
    public async Task Staff_token_names_the_staff_member_as_audit_actor()
    {
        var (owner, _, _, _) = await SeedAsync();
        var staffEmail = $"staff-{Guid.NewGuid():N}@example.com";
        var staff = await PanelOperatorHelper.StaffClientAsync(_factory, owner, staffEmail);

        using var scope = _factory.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Headers.Authorization = staff.DefaultRequestHeaders.Authorization!.ToString();
        var result = await http.AuthenticateAsync("Bearer-Customer");

        result.Failure.Should().BeNull();
        result.Succeeded.Should().BeTrue();
        result.Principal!.IsOperator().Should().BeTrue();
        result.Principal.GetAuditActorEmail().Should().Be(staffEmail);
    }
}
