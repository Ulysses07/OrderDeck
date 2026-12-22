using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltme testlerinin tohumu (InMemory ve gerçek SQL Server; spec 2026-12-22, plan Görev 4). Kimliği doğrulanmış
/// kiracı, lisansı ve istemcisi <see cref="PaymentRequestTestKit"/>'ten (o da <see cref="SalesCommandTestKit"/>'ten); satırlar,
/// takma adlar, ödeme istekleri ve banka kararları doğrudan veritabanına yazılır, okumalar uygulamanın DI'ından alınan
/// servislerle yapılır. Kişisel veri yoktur: kullanıcı adları örnek yazımlardan üretilir, telefonlar <see cref="TestPhone"/>'dan,
/// kimlikler her çağrıda.
/// </summary>
public sealed class UsernameFixTestKit
{
    public const string Instagram = "instagram";

    private readonly ApiFactory _factory;

    private UsernameFixTestKit(ApiFactory factory, PaymentRequestTestKit requests)
    {
        _factory = factory;
        Requests = requests;
    }

    /// <summary>Ödeme isteği tohumları ve lisansın satış kurulumu.</summary>
    public PaymentRequestTestKit Requests { get; }

    public SalesCommandTestKit Sales => Requests.Sales;

    public Guid LicenseId => Sales.LicenseId;

    /// <summary>Kiracı: lisansın sahibi yayıncı hesabı (panel uçlarının <c>customerId</c>'si).</summary>
    public Guid TenantId => Sales.CustomerId;

    /// <summary>Yeni bir kiracı ve onun lisansı.</summary>
    public static async Task<UsernameFixTestKit> CreateAsync(ApiFactory factory) =>
        new(factory, await PaymentRequestTestKit.CreateAsync(factory));

    /// <summary>Aynı kiracının ikinci lisansı (aynı istemciyle).</summary>
    public async Task<UsernameFixTestKit> SecondLicenseAsync() =>
        new(_factory, await Requests.SecondLicenseAsync(SalesSyncMode.On));

    // ── Kurulum ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Bir yazım çifti, aynı üretilmiş sonekle: yanlış "ornekhesap…" ve gerçek "ornek_hesap…". Kimlik anahtarı alt çizgiyi
    /// silmez, iki satır ayrı asıl kayıt olur.
    /// </summary>
    public static (string Wrong, string Real) NewSpellings()
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        return ($"ornekhesap{suffix}", $"ornek_hesap{suffix}");
    }

    /// <summary>Bir telefon, verilenlerin hepsinden farklı (üretilmiş numaralar nadiren de olsa çakışabilir).</summary>
    public static string NewPhone(params string?[] others)
    {
        while (true)
        {
            var phone = TestPhone.NewE164();
            if (!others.Any(other => UsernameFixPhone.Same(phone, other))) return phone;
        }
    }

    /// <summary>Lisansın bir müşteri satırı; <paramref name="shape"/> kaydetmeden önce uygulanır (kopya, silinmiş, geçici). Adı
    /// verilmezse üretilir.</summary>
    public async Task<WpfCustomerProjection> RowAsync(
        string? username = null, string? phone = null, string? group = null, string platform = Instagram,
        Action<WpfCustomerProjection>? shape = null)
    {
        var row = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(),
            LicenseId = LicenseId,
            Platform = platform,
            Username = username ?? $"ornek_{Guid.NewGuid():N}",
            Phone = phone,
            GroupId = group,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        shape?.Invoke(row);
        await Sales.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(row);
            return Task.CompletedTask;
        });
        return row;
    }

    /// <summary>Daha önce yapılmış bir düzeltmenin takma adı: <paramref name="source"/>'un yazımı <paramref name="targetId"/>'ye
    /// bağlı; <paramref name="removedAt"/> doluysa Kaldır'lanmış.</summary>
    public async Task<CustomerUsernameAlias> AliasAsync(
        WpfCustomerProjection source, Guid targetId, DateTimeOffset? removedAt = null)
    {
        var alias = new CustomerUsernameAlias
        {
            Id = Guid.NewGuid(),
            LicenseId = source.LicenseId,
            Platform = source.Platform,
            Username = source.Username,
            SourceCustomerId = source.Id,
            TargetCustomerId = targetId,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            CreatedByCustomerId = TenantId,
            RemovedAt = removedAt,
        };
        await Sales.WithDbAsync(db =>
        {
            db.CustomerUsernameAliases.Add(alias);
            return Task.CompletedTask;
        });
        return alias;
    }

    /// <summary>Takma adı Kaldır'ın yazdığı gibi işaretler.</summary>
    public Task RemoveAliasAsync(Guid aliasId) =>
        Sales.WithDbAsync(async db =>
            (await db.CustomerUsernameAliases.SingleAsync(a => a.Id == aliasId)).RemovedAt = DateTimeOffset.UtcNow);

    /// <summary>
    /// Satıra açık ödeme isteği: devredilmiş yayında satırın 100'lük tek siparişi, iki saat önce istenmiş (kira kaydı,
    /// <c>Delivered</c>, <see cref="RunnerSeed.RequestAsync"/>), ödenmemiş: kalanı var, siparişi kargoya bağlı değil, süresi
    /// geçmemiş. Üye satırın kendisidir; saklı kişi anahtarı RunnerSeed'inki (<c>c:</c> satır), açık istek soruları kaydı kişi
    /// anahtarıyla değil üye kesişimiyle bulur. Kayıt.
    /// </summary>
    public async Task<Guid> OpenRequestAsync(WpfCustomerProjection row)
    {
        var hex = row.Id.ToString("N");
        var session = await Requests.SeedReleasedSessionAsync();
        var order = await Requests.SeedOrderAsync(hex, 100m, session);
        return await RunnerSeed.RequestAsync(Sales, hex, session, [order], 0m, DateTimeOffset.UtcNow.AddHours(-2));
    }

    /// <summary>Kapanmış istek: <see cref="OpenRequestAsync"/> gibi istenmiş, tutarın tamamı bir saat önce ödenmiş (kalan 0).
    /// Kayıt.</summary>
    public async Task<Guid> ClosedRequestAsync(WpfCustomerProjection row)
    {
        var record = await OpenRequestAsync(row);
        await RunnerSeed.AllocateAsync(Sales, await RunnerSeed.PaymentAsync(Sales, 100m), record, 100m,
            DateTimeOffset.UtcNow.AddHours(-1));
        return record;
    }

    /// <summary>Satırın Id'siyle yazılmış bir banka kararı olayı (panelde "Evet").</summary>
    public Task BankDecisionAsync(WpfCustomerProjection row) =>
        Sales.WithDbAsync(db =>
        {
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(),
                LicenseId = LicenseId,
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
                ActorKind = BankDecisionActorKind.Owner,
                Surface = BankDecisionSurface.Panel,
                Action = BankDecisionActions.Confirmed,
                RequestId = Guid.NewGuid(),
                WpfCustomerId = row.Id,
            });
            return Task.CompletedTask;
        });

    // ── Okuma ─────────────────────────────────────────────────────────────────

    /// <summary>Öznenin ham okuması (<see cref="UsernameFixSubjectReader.ReadAsync"/>), kilitsiz; kiracı verilmezse kitinki.</summary>
    public async Task<UsernameFixSubjectResult> ReadAsync(Guid wrongId, Guid realId, Guid? tenantId = null)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<UsernameFixSubjectReader>()
            .ReadAsync(tenantId ?? TenantId, wrongId, realId, hold: false, CancellationToken.None);
    }

    /// <summary>T → R düzeltmesinin ret kodları (<see cref="UsernameFixSubjectReader.ReasonsAsync"/>), şimdiki anla; özne
    /// bulunmazsa test düşer.</summary>
    public async Task<IReadOnlyList<string>> ReasonsAsync(WpfCustomerProjection wrong, WpfCustomerProjection real)
    {
        using var scope = _factory.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<UsernameFixSubjectReader>();
        var read = await reader.ReadAsync(TenantId, wrong.Id, real.Id, hold: false, CancellationToken.None);
        var subject = read is UsernameFixSubjectResult.Found found
            ? found.Subject
            : throw new InvalidOperationException($"Özne okunamadı: {read}");
        return await reader.ReasonsAsync(subject, DateTimeOffset.UtcNow, CancellationToken.None);
    }
}
