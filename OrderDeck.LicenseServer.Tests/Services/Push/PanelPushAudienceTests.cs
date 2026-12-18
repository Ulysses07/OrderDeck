using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Push;

/// <summary>
/// Y19 · Yayıncı bildiriminin alıcı seçimi (<see cref="PanelPushAudience.For"/>). Sahip cihazı her olayı alır,
/// destek ve bilinmeyen olay yalnız sahibe gider. Eleman cihazı ancak S05'in kabul edeceği geçerli bağla (iptal yok,
/// bağlı lisans hesabın, iptal edilmemiş ve süresi dolmamış, atanabilir rol), olayın iş lisansı hesabınsa ve maskede
/// olayın bölümü açıksa seçilir. Pasif satır ve bağsız Android hiçbir alıcıya sayılmaz. Bit işlemi ve alt sorgular
/// gerçek SQL Server çevirisinde sınanır.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelPushAudienceTests(SqlServerContainerFixture sql)
{
    private const string Android = "android";

    [Fact]
    public async Task Olay_BolumLisansVeBagBirlikteAranir()
    {
        await using var factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
        var (_, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var (_, foreignId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var now = DateTimeOffset.UtcNow;

        // Kutucukları açılmış iki hesap: pasif satırın X geçişi (AcilmamisHesap_...) burada kapalıdır.
        var l1 = AddLicense(db, customerId, now.AddDays(30), openedAt: now.AddDays(-1));
        var l2 = AddLicense(db, customerId, now.AddDays(30));
        var expired = AddLicense(db, customerId, now.AddMinutes(-1));
        var revokedLicense = AddLicense(db, customerId, now.AddDays(30), revokedAt: now.AddDays(-1));
        var foreignLicense = AddLicense(db, foreignId, now.AddDays(30), openedAt: now.AddDays(-1));

        var expected = new Dictionary<string, string>();   // adres → ad; yardımcılar adı döndürür
        var devices = new List<PushDevice>();

        string Owner(string name, string platform, Guid? binding)
        {
            var d = Device(customerId, platform, true, null, binding);
            devices.Add(d);
            return expected[d.PushToken] = name;
        }

        string Member(string name, Guid license, int? mask, string role = OperatorRoles.Staff,
            DateTimeOffset? revokedAt = null, Guid? deviceCustomer = null, Guid? binding = null, bool bound = true)
        {
            var op = new OperatorUser
            {
                Id = Guid.NewGuid(), LicenseId = license, Email = $"{Guid.NewGuid():N}@example.test", Name = "Ekip",
                PasswordHash = $"hash-{Guid.NewGuid():N}", Role = role, SectionMask = mask, CreatedAt = now,
                RevokedAt = revokedAt,
            };
            db.OperatorUsers.Add(op);
            var d = Device(deviceCustomer ?? customerId, Android, false, op.Id, bound ? binding ?? Guid.NewGuid() : null);
            devices.Add(d);
            return expected[d.PushToken] = name;
        }

        var ownerAndroid = Owner("sahip-android", Android, Guid.NewGuid());
        var ownerIos = Owner("sahip-ios", "ios", null);
        Owner("sahip-bagsiz-android", Android, null);
        var all = Member("eleman-511", l1, (int)PanelSection.All);
        var pay = Member("eleman-odeme", l1, (int)PanelSection.Payments);
        var ord = Member("eleman-siparis", l1, (int)PanelSection.Orders);
        var payOnL2 = Member("eleman-odeme-L2", l2, (int)PanelSection.Payments);
        Member("eleman-0", l1, 0);
        Member("eleman-iade", l1, (int)PanelSection.Returns);
        Member("eleman-katalog-stok", l1, (int)(PanelSection.Catalog | PanelSection.Stock));
        Member("eleman-maske-null", l1, null);
        Member("eleman-iptal", l1, (int)PanelSection.All, revokedAt: now.AddMinutes(-1));
        Member("eleman-suresi-dolmus-lisans", expired, (int)PanelSection.All);
        Member("eleman-iptal-lisans", revokedLicense, (int)PanelSection.All);
        Member("eleman-eski-sahip-rolu", l1, (int)PanelSection.All, role: OperatorRoles.Owner);
        Member("eleman-yabanci-lisans", foreignLicense, (int)PanelSection.All);
        Member("eleman-bagsiz-android", l1, (int)PanelSection.All, bound: false);
        Member("eleman-yabanci-hesap-satiri", l1, (int)PanelSection.All, deviceCustomer: foreignId);

        // Pasif satırlar (göç öncesi ya da eski Android) ve başka hesabın sahibi.
        var passive = Device(customerId, Android, null, null, null);
        devices.Add(passive);
        expected[passive.PushToken] = "pasif";
        var foreignOwner = Device(foreignId, Android, true, null, Guid.NewGuid());
        devices.Add(foreignOwner);
        expected[foreignOwner.PushToken] = "yabanci-sahip";

        db.PushDevices.AddRange(devices);
        await db.SaveChangesAsync();

        string[] owners = [ownerAndroid, ownerIos];
        string[] payments = [.. owners, all, pay, payOnL2];
        string[] orders = [.. owners, all, ord];

        var cases = new (string Because, Dictionary<string, string>? Data, string[] Expected)[]
        {
            ("payment", Event("payment", l1), payments),
            ("bank-transfer", Event(BroadcasterPushTexts.BankTransferType, l1), payments),
            ("orders", Event("orders", l1), orders),
            ("session-started", Event("session-started", l1), orders),
            ("diğer lisanstaki iş", Event("payment", l2), payments),
            ("support-request", new() { ["type"] = "support-request", ["kind"] = "forgot-password" }, owners),
            ("lisanslı destek", Event("support-request", l1), owners),
            ("bilinmeyen tür", Event("whatsapp", l1), owners),
            ("türsüz", new() { ["licenseId"] = l1.ToString() }, owners),
            ("verisiz", null, owners),
            ("lisanssız ödeme", new() { ["type"] = "payment" }, owners),
            ("bozuk lisans", new() { ["type"] = "payment", ["licenseId"] = "x" }, owners),
            ("yabancı lisansın işi", Event("payment", foreignLicense), owners),
            ("var olmayan lisans", Event("orders", Guid.NewGuid()), owners),
            ("büyük harfli tür", Event("Payment", l1), owners),
        };

        foreach (var (because, data, want) in cases)
        {
            var tokens = await PanelPushAudience.For(db, customerId, data, now)
                .Select(d => d.PushToken).ToListAsync();
            tokens.Select(t => expected[t]).Should().BeEquivalentTo(want, because);
        }

        // Yabancı hesapta yalnız kendi sahibi.
        (await PanelPushAudience.For(db, foreignId, Event("payment", foreignLicense), now)
                .Select(d => d.PushToken).ToListAsync())
            .Select(t => expected[t]).Should().BeEquivalentTo(["yabanci-sahip"]);
    }

    /// <summary>
    /// İlk dağıtım bildirimi kesmez. Göç bütün eski satırları pasif bırakır ve bağ göndermeyen eski Android
    /// uygulamasının kaydı da pasif yazılır. Hesabın hiçbir lisansında kutucuklar açılmamışken
    /// (<c>OperatorSectionsEnabledAt</c> boş) pasif satır X'teki gibi her olayı alır, sahip cihazı gibi. Etkin eleman
    /// cihazı yine bölümüyle seçilir. Hesabın herhangi bir lisansı açılınca pasif satır hiçbir olayda seçilmez. Başka
    /// hesabın açılışı bu hesabı, bu hesabın açılmamışlığı başka hesabı etkilemez.
    /// </summary>
    [Fact]
    public async Task AcilmamisHesap_PasifSatirXGibiAlir_AcilincaKesilir()
    {
        await using var factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
        var (_, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var (_, openedId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var now = DateTimeOffset.UtcNow;

        var l1 = AddLicense(db, customerId, now.AddDays(30));
        var l2 = AddLicense(db, customerId, now.AddDays(30));
        var openedLicense = AddLicense(db, openedId, now.AddDays(30), openedAt: now.AddDays(-1));

        var names = new Dictionary<string, string>();
        var devices = new List<PushDevice>();
        string Add(string name, PushDevice d)
        {
            devices.Add(d);
            return names[d.PushToken] = name;
        }

        var owner = Add("sahip", Device(customerId, Android, true, null, Guid.NewGuid()));
        var legacyAndroid = Add("pasif-android", Device(customerId, Android, null, null, null));
        var legacyIos = Add("pasif-ios", Device(customerId, "ios", null, null, null));
        var op = new OperatorUser
        {
            Id = Guid.NewGuid(), LicenseId = l1, Email = $"{Guid.NewGuid():N}@example.test", Name = "Ekip",
            PasswordHash = $"hash-{Guid.NewGuid():N}", Role = OperatorRoles.Staff,
            SectionMask = (int)PanelSection.Payments, CreatedAt = now,
        };
        db.OperatorUsers.Add(op);
        var pay = Add("eleman-odeme", Device(customerId, Android, false, op.Id, Guid.NewGuid()));
        var openedOwner = Add("acik-hesap-sahibi", Device(openedId, Android, true, null, Guid.NewGuid()));
        Add("acik-hesap-pasif", Device(openedId, Android, null, null, null));
        db.PushDevices.AddRange(devices);
        await db.SaveChangesAsync();

        async Task<IEnumerable<string>> Audience(Guid customer, Dictionary<string, string>? data) =>
            (await PanelPushAudience.For(db, customer, data, now).Select(d => d.PushToken).ToListAsync())
            .Select(t => names[t]);

        string[] x = [owner, legacyAndroid, legacyIos];
        var cases = new (string Because, Dictionary<string, string>? Data, string[] Expected)[]
        {
            ("payment", Event("payment", l1), [.. x, pay]),
            ("bank-transfer", Event(BroadcasterPushTexts.BankTransferType, l2), [.. x, pay]),
            ("orders", Event("orders", l1), x),
            ("session-started", Event("session-started", l2), x),
            ("support-request", new() { ["type"] = "support-request", ["kind"] = "forgot-password" }, x),
            ("verisiz", null, x),
        };
        foreach (var (because, data, want) in cases)
            (await Audience(customerId, data)).Should().BeEquivalentTo(want, $"açılmamış hesap, {because}");

        (await Audience(openedId, Event("payment", openedLicense))).Should().BeEquivalentTo([openedOwner],
            "kutucukları açılmış hesapta pasif satır seçilmez");

        // Hesabın lisanslarından biri açılır: pasif satır bütün olaylarda kesilir.
        await db.Licenses.Where(l => l.Id == l2)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.OperatorSectionsEnabledAt, now));
        foreach (var (because, data, want) in cases)
            (await Audience(customerId, data)).Should().BeEquivalentTo(
                want.Except([legacyAndroid, legacyIos]), $"lisans açıldı, {because}");
    }

    private static Dictionary<string, string> Event(string type, Guid licenseId) =>
        new() { ["type"] = type, ["licenseId"] = licenseId.ToString() };

    private static Guid AddLicense(LicenseDbContext db, Guid customerId, DateTimeOffset expiresAt,
        DateTimeOffset? revokedAt = null, DateTimeOffset? openedAt = null)
    {
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = DateTimeOffset.UtcNow.AddDays(-2), ExpiresAt = expiresAt,
            RevokedAt = revokedAt, OperatorSectionsEnabledAt = openedAt,
        };
        db.Licenses.Add(license);
        return license.Id;
    }

    private static PushDevice Device(Guid customerId, string platform, bool? owner, Guid? operatorId, Guid? binding) =>
        new()
        {
            Id = Guid.NewGuid(), CustomerId = customerId, DeviceId = $"dev-{Guid.NewGuid():N}", Platform = platform,
            PushToken = $"fcm-{Guid.NewGuid():N}", CreatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow, RegisteredAsOwner = owner, OperatorId = operatorId, BindingId = binding,
        };
}
