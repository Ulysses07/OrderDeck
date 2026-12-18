using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Y07: kutucuklar, sahibin davette ilk seçim dizisini kaydettiği lisansta açılır (<c>[]</c> dahil). Açılış zamanı
/// davetle aynı veritabanı işleminde, yalnız boşken yazılır: başarısız davet hiçbir lisansı açmaz, sonraki davet ve
/// yarışta önce yazan işlem zamanı değiştirmez. Gerçek SQL Server; her senaryo ayrı veritabanında.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OperatorInviteActivationTests(SqlServerContainerFixture sql)
{
    private const string PanelMin = "3.4.0";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record OperatorDto(Guid Id, Guid LicenseId, string Email, string Role, string[] Permissions);

    private sealed record Invitee(string Email, string Password);

    [Fact]
    public async Task IlkDavet_YalnizBagliLisanstaKutucuklariAcar()
    {
        var hook = new SectionsWriteHook();
        await using var factory = new ActivationFactory(await sql.CreateDatabaseAsync(), hook);
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var now = DateTimeOffset.UtcNow;
        // Davet bugünkü kuralla ilk etkin lisansa bağlanır; ikinci lisans ve başka müşterinin lisansı tanıktır.
        var bound = await AddLicenseAsync(factory, customerId, now.AddDays(-2));
        var other = await AddLicenseAsync(factory, customerId, now.AddDays(-1));
        var (_, foreignCustomerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreign = await AddLicenseAsync(factory, foreignCustomerId, now.AddDays(-3));
        Guid[] licenses = [bound, other, foreign];

        // Başarısız davet (geçersiz seçim, eksik alan) hiçbir lisansı açmaz.
        (await PostAsync(owner, Body(NewInvitee(), ["admin"]))).Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync(owner, new { email = NewInvitee().Email, name = "", password = $"pwd-{Guid.NewGuid():N}",
            permissions = Array.Empty<string>() })).Should().Be(HttpStatusCode.BadRequest);
        (await EnabledAtAsync(factory, licenses)).Should().OnlyContain(t => t == null);

        // Dizi verilmeden oluşturulan sıfır maskeli hesap zamanı değiştirmez.
        var plain = NewInvitee();
        var plainDto = await InviteOkAsync(owner, new { email = plain.Email, name = "Ekip", password = plain.Password });
        plainDto.LicenseId.Should().Be(bound);
        (await MaskAsync(factory, plainDto.Id)).Should().Be(0);
        (await EnabledAtAsync(factory, licenses)).Should().OnlyContain(t => t == null);

        // Çakışma (409) seçim dizisi taşısa da açmaz.
        (await PostAsync(owner, Body(plain, []))).Should().Be(HttpStatusCode.Conflict);
        (await EnabledAtAsync(factory, licenses)).Should().OnlyContain(t => t == null);
        hook.Writes.Should().Be(0, "başarısız veya seçimsiz davette açılış yazımı denenmez");

        // İlk başarılı seçim kaydı — boş dizi de seçimdir — yalnız bağlı lisansın zamanını UTC olarak doldurur.
        var first = NewInvitee();
        var before = DateTimeOffset.UtcNow;
        var firstDto = await InviteOkAsync(owner, Body(first, []));
        var after = DateTimeOffset.UtcNow;
        firstDto.LicenseId.Should().Be(bound);
        firstDto.Permissions.Should().BeEmpty();
        (await MaskAsync(factory, firstDto.Id)).Should().Be(0);
        var opened = (await EnabledAtAsync(factory, [bound])).Single();
        opened.Should().NotBeNull();
        opened!.Value.Offset.Should().Be(TimeSpan.Zero);
        opened.Value.Should().BeOnOrAfter(before.AddSeconds(-1)).And.BeOnOrBefore(after.AddSeconds(1));
        (await EnabledAtAsync(factory, [other, foreign])).Should().OnlyContain(t => t == null);
        hook.Writes.Should().Be(1);
        hook.OutsideTransaction.Should().Be(0, "açılış zamanı davetle aynı veritabanı işleminde yazılır");

        // Sonraki davet zamanı değiştirmez; seçim yine yalnız kendi hesabına yazılır.
        var second = NewInvitee();
        var secondDto = await InviteOkAsync(owner, Body(second, ["stock", "orders"]));
        secondDto.Permissions.Should().Equal("orders", "stock");
        (await MaskAsync(factory, secondDto.Id)).Should().Be((int)(PanelSection.Orders | PanelSection.Stock));
        (await EnabledAtAsync(factory, [bound])).Single().Should().Be(opened);
        (await EnabledAtAsync(factory, [other, foreign])).Should().OnlyContain(t => t == null);
        (await MaskAsync(factory, plainDto.Id)).Should().Be(0, "sonraki davet önceki hesabın seçimine dokunmaz");

        // Kutucuklar bu lisansta açıldı: elemanı güncel panelle girer, başlıksız giriş 409 alır.
        (await LoginAsync(factory, first, PanelMin)).Should().Be(HttpStatusCode.OK);
        (await LoginAsync(factory, first, null)).Should().Be(HttpStatusCode.Conflict);
        (await LoginAsync(factory, plain, null)).Should().Be(HttpStatusCode.Conflict,
            "açılış lisansın bütün elemanları için geçerli");
    }

    /// <summary>
    /// Açılış yazımı düşerse aynı işlemdeki hesap da geri alınır: yarım davet (hesap var, lisans kapalı) kalmaz.
    /// Ardından aynı e-postayla davet temiz başlar.
    /// </summary>
    [Fact]
    public async Task Davet_AcilisYazimiDuserse_HesapDaGeriAlinir()
    {
        var hook = new SectionsWriteHook();
        await using var factory = new ActivationFactory(await sql.CreateDatabaseAsync(), hook);
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var bound = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-1));

        var invitee = NewInvitee();
        hook.Before = (_, _) => throw new InvalidOperationException("test: açılış yazımı düştü");
        HttpStatusCode? status = null;
        try
        {
            status = await PostAsync(owner, Body(invitee, ["orders"]));
        }
        catch (InvalidOperationException)
        {
            // TestServer işlenmemiş hatayı istemciye taşıyabilir; sonuç aynı: davet başarısız.
        }
        status.Should().NotBe(HttpStatusCode.Created);
        hook.Writes.Should().Be(1);
        (await OperatorCountAsync(factory, invitee.Email)).Should().Be(0, "hesap açılış yazımıyla birlikte geri alınır");
        (await EnabledAtAsync(factory, [bound])).Should().OnlyContain(t => t == null);

        hook.Before = null;
        var dto = await InviteOkAsync(owner, Body(invitee, ["orders"]));
        (await MaskAsync(factory, dto.Id)).Should().Be((int)PanelSection.Orders);
        (await EnabledAtAsync(factory, [bound])).Single().Should().NotBeNull();
    }

    /// <summary>
    /// Yarış: davetin işlemi açılışı yazmadan hemen önce başka bir işlem aynı lisansı açıp commit eder. Davet başarılı
    /// olur ama önce yazılmış zamanı ezmez (okunup yazılan değil, yalnız boşsa yazan koşullu güncelleme).
    /// </summary>
    [Fact]
    public async Task IlkDavet_YaristaDoluTarihiEzmez()
    {
        var hook = new SectionsWriteHook();
        var connection = await sql.CreateDatabaseAsync();
        await using var factory = new ActivationFactory(connection, hook);
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var bound = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-1));
        var concurrent = new DateTimeOffset(DateTimeOffset.UtcNow.AddHours(-1).Ticks, TimeSpan.Zero);

        hook.Before = async (_, ct) =>
        {
            hook.Before = null;
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE [Licenses] SET [OperatorSectionsEnabledAt] = @at "
                + "WHERE [Id] = @id AND [OperatorSectionsEnabledAt] IS NULL";
            cmd.Parameters.AddWithValue("@at", concurrent);
            cmd.Parameters.AddWithValue("@id", bound);
            (await cmd.ExecuteNonQueryAsync(ct)).Should().Be(1, "yarışan işlem lisansı önce açar");
        };

        var dto = await InviteOkAsync(owner, Body(NewInvitee(), ["payments"]));

        hook.Writes.Should().Be(1);
        (await MaskAsync(factory, dto.Id)).Should().Be((int)PanelSection.Payments);
        (await EnabledAtAsync(factory, [bound])).Single().Should().Be(concurrent, "dolu tarih ezilmez");
    }

    // ---- yardımcılar ----

    private static void AssertSqlServer(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    private static Invitee NewInvitee() => new($"{Guid.NewGuid():N}@example.test", $"pwd-{Guid.NewGuid():N}");

    private static object Body(Invitee who, string[] permissions) =>
        new { email = who.Email, name = "Ekip", password = who.Password, permissions };

    private static async Task<HttpStatusCode> PostAsync(HttpClient owner, object body) =>
        (await owner.PostAsJsonAsync("/api/panel/operators", body)).StatusCode;

    private static async Task<OperatorDto> InviteOkAsync(HttpClient owner, object body)
    {
        var resp = await owner.PostAsJsonAsync("/api/panel/operators", body);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        return JsonSerializer.Deserialize<OperatorDto>(raw, Web)!;
    }

    private static async Task<HttpStatusCode> LoginAsync(ApiFactory factory, Invitee who, string? panelVersion)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/operator-login")
        {
            Content = JsonContent.Create(new { email = who.Email, password = who.Password }),
        };
        if (panelVersion is not null)
            request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, panelVersion).Should().BeTrue();
        using var client = factory.CreateClient();
        return (await client.SendAsync(request)).StatusCode;
    }

    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId, DateTimeOffset issuedAt)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = issuedAt, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    private static async Task<List<DateTimeOffset?>> EnabledAtAsync(ApiFactory factory, Guid[] licenseIds)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var rows = await db.Licenses.AsNoTracking().Where(l => licenseIds.Contains(l.Id))
            .Select(l => new { l.Id, l.OperatorSectionsEnabledAt }).ToListAsync();
        rows.Should().HaveCount(licenseIds.Length);
        return licenseIds.Select(id => rows.Single(r => r.Id == id).OperatorSectionsEnabledAt).ToList();
    }

    private static async Task<int?> MaskAsync(ApiFactory factory, Guid operatorId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorUsers.AsNoTracking().Where(o => o.Id == operatorId).Select(o => o.SectionMask).SingleAsync();
    }

    private static async Task<int> OperatorCountAsync(ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorUsers.CountAsync(o => o.Email == email);
    }

    private sealed class ActivationFactory(string connection, SectionsWriteHook hook) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { ["OperatorPanel:MinClientVersion"] = PanelMin };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(hook);
    }

    /// <summary>
    /// Lisansın açılış zamanını yazan komutu yakalar: kaç kez denendiğini, işlem dışında çalışıp çalışmadığını sayar ve
    /// istenirse komuttan hemen önce bir eylem (hata veya yarışan yazım) çalıştırır.
    /// </summary>
    private sealed class SectionsWriteHook : DbCommandInterceptor
    {
        public Func<DbCommand, CancellationToken, Task>? Before;
        public int Writes;
        public int OutsideTransaction;

        private static bool IsSectionsWrite(DbCommand command) =>
            command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
            && command.CommandText.Contains("[OperatorSectionsEnabledAt]", StringComparison.Ordinal);

        private async Task OnWriteAsync(DbCommand command, CancellationToken ct)
        {
            if (!IsSectionsWrite(command)) return;
            Interlocked.Increment(ref Writes);
            if (command.Transaction is null) Interlocked.Increment(ref OutsideTransaction);
            if (Before is { } before) await before(command, ct);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await OnWriteAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await OnWriteAsync(command, cancellationToken);
            return result;
        }
    }
}
