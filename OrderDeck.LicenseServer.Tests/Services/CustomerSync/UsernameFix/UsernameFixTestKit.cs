using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltme testlerinin tohumu (InMemory ve gerçek SQL Server; spec 2026-12-22, plan Görev 4). Kimliği doğrulanmış
/// kiracı, lisansı ve istemcisi <see cref="PaymentRequestTestKit"/>'ten (o da <see cref="SalesCommandTestKit"/>'ten); satırlar,
/// takma adlar, ödeme istekleri, banka kararları, siparişler, kargo dosyaları, bakiye, bağlar ve form gönderimleri doğrudan
/// veritabanına yazılır, okumalar uygulamanın DI'ından alınan servislerle yapılır. Kişisel veri yoktur: kullanıcı adları
/// örnek yazımlardan, adlar ve metinler kimliklerden üretilir, telefonlar <see cref="TestPhone"/>'dan, TCKN
/// <see cref="TestTckn"/>'den.
/// </summary>
public sealed class UsernameFixTestKit
{
    public const string Instagram = "instagram";

    /// <summary>Kapatma anahtarının yapılandırma anahtarı (ortamda <c>CustomerUsernameFix__Enabled</c>): anahtarı açan test
    /// fabrikaları ve kopya host'lar bunu kullanır (tek tanım).</summary>
    public const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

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

    /// <summary>Üretilmiş bir grup numarası (<c>GroupId</c>).</summary>
    public static string NewGroup() => $"g-{Guid.NewGuid():N}";

    /// <summary>Bir telefon, verilenlerin hepsinden farklı (üretilmiş numaralar nadiren de olsa çakışabilir).</summary>
    public static string NewPhone(params string?[] others)
    {
        while (true)
        {
            var phone = TestPhone.NewE164();
            if (!others.Any(other => UsernameFixPhone.Same(phone, other))) return phone;
        }
    }

    /// <summary>
    /// Bekleyip başarması gereken gerçek SQL yarış testlerinin kilit bütçesi: düzeltmenin, Kaldır'ın, süpürmenin ve ödeme
    /// isteğinin müşteri kilidi beklemesi (<see cref="CustomerUsernameFixOptions"/>). Üretim bütçesi (2 sn) yük altında bekleyen
    /// tarafa yanlış nedenle <c>busy</c> döndürebilir; zaman aşımını sınayan testler üretim bütçesinde kalır.
    /// </summary>
    public static readonly TimeSpan WideLockTimeout = TimeSpan.FromSeconds(15);

    /// <summary><see cref="WideLockTimeout"/>'un yapılandırma girdileri; fabrikanın <c>ExtraConfig</c>'ine eklenir.</summary>
    public static IEnumerable<KeyValuePair<string, string?>> WideLockConfig =>
    [
        new($"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.LockTimeout)}",
            WideLockTimeout.ToString("c")),
        new($"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.PaymentRequestLockTimeout)}",
            WideLockTimeout.ToString("c")),
    ];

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
    /// geçmemiş. Üye satırın kendisidir; saklı kişi anahtarı üretimdeki gibidir (<see cref="PaymentPersonKey.ForCanonical"/>:
    /// gruplu satırda <c>g:</c> grup, grupsuzda <c>c:</c> satır). Açık istek soruları kaydı kişi anahtarıyla değil üye
    /// kesişimiyle bulur; anahtar yine de üretimin sakladığı değerdir, tespit anahtara kayarsa testler doğru nedenle düşer.
    /// Kayıt.
    /// </summary>
    public async Task<Guid> OpenRequestAsync(WpfCustomerProjection row)
    {
        var hex = row.Id.ToString("N");
        var session = await Requests.SeedReleasedSessionAsync();
        var order = await Requests.SeedOrderAsync(hex, 100m, session);
        return await RunnerSeed.RequestAsync(Sales, hex, session, [order], 0m, DateTimeOffset.UtcNow.AddHours(-2),
            row.GroupId);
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

    // ── Önizleme tohumu ───────────────────────────────────────────────────────

    /// <summary>Satırın sipariş ve dosya anahtarı: "N" hex (masaüstünün gönderdiği küçük harf).</summary>
    public static string Hex(WpfCustomerProjection row) => row.Id.ToString("N");

    /// <summary>Devredilmiş bir yayın; <paramref name="offBroadcastDay"/> verilirse o günün yayın dışı satış oturumu.</summary>
    public async Task<Guid> SessionAsync(DateOnly? offBroadcastDay = null)
    {
        var id = await Sales.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        if (offBroadcastDay is { } day)
            await Sales.WithDbAsync(async db => (await db.StreamSessions.SingleAsync(s => s.Id == id)).OffBroadcastDay = day);
        return id;
    }

    /// <summary>Satıra basılmış 100'lük bir sipariş, satırın platformu ve adıyla; yayın verilmezse yeni, devredilmiş bir
    /// yayında. <paramref name="shape"/> onu iptale, kargo ücretine, yedeğe ya da oturumsuz satıra çevirebilir.</summary>
    public Task<Order> OrderAsync(WpfCustomerProjection row, Guid? session = null, Action<Order>? shape = null) =>
        Requests.SeedOrderAsync(Hex(row), 100m, session, o =>
        {
            o.Platform = row.Platform;
            o.Username = row.Username;
            shape?.Invoke(o);
        });

    /// <summary>Satırın kargo dosyası; verilen siparişler ona bağlanır.</summary>
    public async Task<Shipment> FileAsync(WpfCustomerProjection row, ShipmentStatus status, params Order[] orders)
    {
        var file = await Sales.SeedShipmentAsync(Hex(row), status, orders.Sum(o => o.Price), derived: false);
        if (orders.Length > 0)
        {
            var ids = orders.Select(o => o.Id).ToList();
            await Sales.WithDbAsync(async db =>
            {
                foreach (var order in await db.Orders.Where(o => ids.Contains(o.Id)).ToListAsync())
                {
                    order.ShipmentId = file.Id;
                    order.ShipmentSetAt = file.CreatedAt;
                }
            });
        }
        return file;
    }

    /// <summary>Satırın bakiye satırı.</summary>
    public Task BalanceAsync(WpfCustomerProjection row, decimal amount) =>
        Sales.WithDbAsync(db =>
        {
            db.CustomerBalances.Add(new CustomerBalance
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = row.Id, Balance = amount,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });

    /// <summary>Satırın bir bakiye hareketi (iade alacağı).</summary>
    public Task BalanceTransactionAsync(WpfCustomerProjection row, decimal amount) =>
        Sales.WithDbAsync(db =>
        {
            db.CustomerBalanceTransactions.Add(new CustomerBalanceTransaction
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = row.Id, Amount = amount, Kind = "refund-full",
                OriginalAmount = amount, CreatedByCustomerId = TenantId, CreatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });

    /// <summary>Satırın iade paketi ve <paramref name="source"/> siparişinden açık değişim notu.</summary>
    public Task ReturnAsync(WpfCustomerProjection row, Order source) =>
        Sales.WithDbAsync(db =>
        {
            var now = DateTimeOffset.UtcNow;
            var batch = new ReturnBatch { LicenseId = LicenseId, Id = Guid.NewGuid(), WpfCustomerId = row.Id, CreatedAt = now };
            db.ReturnBatches.Add(batch);
            db.PendingExchanges.Add(new PendingExchange
            {
                LicenseId = LicenseId, Id = Guid.NewGuid(), BatchId = batch.Id, SourceOrderId = source.Id,
                WpfCustomerId = row.Id, ProductId = Guid.NewGuid(), ProductVariantId = Guid.NewGuid(), CreatedAt = now,
                Status = PendingExchangeStatus.Open,
            });
            return Task.CompletedTask;
        });

    /// <summary>Satıra bağlı bir uygulama (Shopper) bağı, Shopper'ıyla.</summary>
    public Task ShopperLinkAsync(WpfCustomerProjection row) =>
        Sales.WithDbAsync(db =>
        {
            var now = DateTimeOffset.UtcNow;
            var shopper = new Shopper
            {
                Id = Guid.NewGuid(), FullName = $"ad-{Guid.NewGuid():N}", Phone = TestPhone.NewE164(), PhoneVerifiedAt = now,
                PasswordHash = $"h-{Guid.NewGuid():N}", Address = "-", CreatedAt = now, UpdatedAt = now,
            };
            db.Shoppers.Add(shopper);
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = LicenseId, Platform = row.Platform,
                Username = row.Username, WpfCustomerId = row.Id, JoinedAt = now,
            });
            return Task.CompletedTask;
        });

    /// <summary>Satırın bir IBAN bağı (özeti üretilir, 64 küçük onaltılık hane).</summary>
    public Task IbanMemoryAsync(WpfCustomerProjection row) =>
        Sales.WithDbAsync(db =>
        {
            db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = row.Id,
                IbanHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), IbanMasked = "TR**",
                LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });

    /// <summary>Satırın onaylanmış bir ödemesi.</summary>
    public Task PaymentAsync(WpfCustomerProjection row) =>
        Sales.WithDbAsync(db =>
        {
            var at = DateTimeOffset.UtcNow.AddHours(-3);
            db.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, Amount = 50m, PaidAt = at, ReferansNo = $"r-{Guid.NewGuid():N}",
                Status = PaymentStatus.Approved, ApprovedAt = at, CreatedAt = at, UpdatedAt = at, WpfCustomerId = row.Id,
            });
            return Task.CompletedTask;
        });

    /// <summary>Satıra bağlı bir WhatsApp sohbeti.</summary>
    public Task WaConversationAsync(WpfCustomerProjection row) =>
        Sales.WithDbAsync(db =>
        {
            db.WaConversations.Add(new WaConversation
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, CustomerPhone = TestPhone.NewE164(),
                PhoneNumberId = $"p{Guid.NewGuid():N}", WpfCustomerId = row.Id, CreatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });

    /// <summary>
    /// Kiracının formuna bir gönderim; <paramref name="fields"/> platform alanlarını doldurur. Kiracının form ayarı yoksa
    /// açılır (kiracı başına tek ayar). Ad, adres ve kimlik üretilir.
    /// </summary>
    public async Task<IntakeFormSubmission> FormAsync(string? phone, Action<IntakeFormSubmission> fields)
    {
        var now = DateTimeOffset.UtcNow;
        var submission = new IntakeFormSubmission
        {
            Id = Guid.NewGuid(), FullName = $"ad-{Guid.NewGuid():N}", Address = "-", Phone = phone, SubmittedAt = now,
        };
        fields(submission);
        await Sales.WithDbAsync(async db =>
        {
            var configId = await db.IntakeFormConfigs.Where(c => c.CustomerId == TenantId)
                .Select(c => (Guid?)c.Id).FirstOrDefaultAsync();
            if (configId is null)
            {
                var config = new IntakeFormConfig
                {
                    Id = Guid.NewGuid(), CustomerId = TenantId, Slug = $"f-{Guid.NewGuid():N}"[..12],
                    WhatsAppPhone = TestPhone.NewE164(), IsActive = true, CreatedAt = now, UpdatedAt = now,
                };
                db.IntakeFormConfigs.Add(config);
                configId = config.Id;
            }
            submission.IntakeFormConfigId = configId.Value;
            db.IntakeFormSubmissions.Add(submission);
        });
        return submission;
    }

    /// <summary>TCKN'nin şifreli hâli (uygulamanın <see cref="TcknProtector"/>'ü; her çağrıda farklı şifre).</summary>
    public string Protect(string plain) => _factory.Services.GetRequiredService<TcknProtector>().Protect(plain)!;

    /// <summary>Satırın kaydedilmiş hâli, değiştirilerek (önizlemeden sonra gelen yazım gibi).</summary>
    public Task UpdateAsync(WpfCustomerProjection row, Action<WpfCustomerProjection> change) =>
        Sales.WithDbAsync(async db =>
            change(await db.WpfCustomerProjections.IgnoreQueryFilters().SingleAsync(p => p.Id == row.Id)));

    /// <summary>Satırın kaydedilmiş hâli, izlenmeden (kopyalar dahil).</summary>
    public Task<WpfCustomerProjection> ReloadAsync(WpfCustomerProjection row) =>
        Sales.ReadDbAsync(db =>
            db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == row.Id));

    // ── Shopper bağları ───────────────────────────────────────────────────────

    /// <summary>Telefonu OTP ile doğrulanmış bir Shopper; Id'si. Ad ve parola özeti üretilir.</summary>
    public async Task<Guid> ShopperAsync(string phone)
    {
        var now = DateTimeOffset.UtcNow;
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = $"ad-{Guid.NewGuid():N}", Phone = phone, PhoneVerifiedAt = now,
            PasswordHash = $"h-{Guid.NewGuid():N}", Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        await Sales.WithDbAsync(db =>
        {
            db.Shoppers.Add(shopper);
            return Task.CompletedTask;
        });
        return shopper.Id;
    }

    /// <summary>Shopper'ın bu lisanstaki bir bağı, verilen platform ve adla: <paramref name="boundTo"/> boşsa bekliyor,
    /// <paramref name="leftAt"/> doluysa ayrılmış. Bağın Id'si.</summary>
    public async Task<Guid> LinkAsync(
        Guid shopperId, string platform, string username, Guid? boundTo, DateTimeOffset? leftAt = null)
    {
        var link = new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopperId, LicenseId = LicenseId, Platform = platform, Username = username,
            WpfCustomerId = boundTo, JoinedAt = (leftAt ?? DateTimeOffset.UtcNow).AddDays(-1), LeftAt = leftAt,
        };
        await Sales.WithDbAsync(db =>
        {
            db.ShopperBroadcasterLinks.Add(link);
            return Task.CompletedTask;
        });
        return link.Id;
    }

    /// <summary>Shopper'ın bu lisanstaki bir ödemesi, müşterisi <paramref name="customerId"/> (boş: müşterisiz): bekleyen
    /// dekont ya da "Evet"le onaylanmış banka satırı. Zaman damgaları geçmişte, referansı üretilir. Ödemenin Id'si.</summary>
    public async Task<Guid> ShopperPaymentAsync(
        Guid shopperId, Guid? customerId, PaymentSource source = PaymentSource.Receipt)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-2);
        var bank = source == PaymentSource.Bank;
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = LicenseId, ShopperId = shopperId, WpfCustomerId = customerId, Amount = 10m,
            PaidAt = at, ReferansNo = bank ? $"bank:{Guid.NewGuid():N}:1" : $"r-{Guid.NewGuid():N}",
            Status = bank ? PaymentStatus.Approved : PaymentStatus.Pending, ApprovedAt = bank ? at : null, Source = source,
            ApprovalSource = bank ? PaymentApprovalSource.BankHuman : null, BankTransactionId = bank ? Guid.NewGuid() : null,
            CreatedAt = at, UpdatedAt = at,
        };
        await Sales.WithDbAsync(db =>
        {
            db.Payments.Add(payment);
            return Task.CompletedTask;
        });
        return payment.Id;
    }

    /// <summary>Verilen bağların kaydedilmiş müşterileri, bağ Id'sine göre (boş: bekliyor).</summary>
    public Task<Dictionary<Guid, Guid?>> LinkTargetsAsync(params Guid[] linkIds) =>
        Sales.ReadDbAsync(db => db.ShopperBroadcasterLinks.AsNoTracking()
            .Where(l => linkIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.WpfCustomerId));

    /// <summary>Verilen ödemelerin kaydedilmiş müşterileri, ödeme Id'sine göre (boş: müşterisiz).</summary>
    public Task<Dictionary<Guid, Guid?>> PaymentCustomersAsync(params Guid[] paymentIds) =>
        Sales.ReadDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => paymentIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.WpfCustomerId));

    // ── Uygulama ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Uygulama ucunun (<c>POST {wrongId}/username-fixes</c>, spec §16-3) telde giden gövdesi; alanlar camelCase yazılır.
    /// <see cref="Choices"/> birim → <c>wrong|real</c> eşlemesidir (ör. <c>new { fullName = "wrong" }</c>).
    /// </summary>
    public sealed record UsernameFixBody(
        Guid? RequestId, string? Into, string? WrongVersion, string? RealVersion, object? Choices);

    /// <summary>Uygulama ucunun yolu.</summary>
    public static string FixPath(Guid wrongId) => $"/api/panel/customers/{wrongId:N}/username-fixes";

    /// <summary>
    /// T → R gövdesi, panelin akışıyla: sürüm belirteçleri şimdi okunan önizlemeden (<see cref="PreviewAsync"/>), istek
    /// kimliği üretilir, seçim verilmezse boş.
    /// </summary>
    public async Task<UsernameFixBody> FixBodyAsync(
        WpfCustomerProjection wrong, WpfCustomerProjection real, object? choices = null)
    {
        var preview = await PreviewAsync(wrong, real);
        return new UsernameFixBody(Guid.NewGuid(), Hex(real), preview.WrongVersion, preview.RealVersion, choices ?? new { });
    }

    /// <summary>Uygulama ucuna kiracının (ya da verilen) istemcisiyle gönderir.</summary>
    public Task<HttpResponseMessage> PostFixAsync(Guid wrongId, UsernameFixBody body, HttpClient? client = null) =>
        (client ?? Sales.Client).PostAsJsonAsync(FixPath(wrongId), body);

    // ── Panel uçları ──────────────────────────────────────────────────────────
    // Statik, ilk parametre kit: test sınıfları kiti using static ile alır, çağrı biçimi FixAsync(kit, …) değişmez.

    /// <summary>
    /// T → R düzeltmesi, panelin akışıyla (önizlemenin sürüm belirteçleri, sonra kiracının istemcisiyle gönderim); yazılan
    /// takma adın Id'si. 200 dönmezse gövdeyle atar.
    /// </summary>
    public static async Task<Guid> FixAsync(UsernameFixTestKit kit, WpfCustomerProjection wrong, WpfCustomerProjection real)
    {
        using var resp = await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real));
        var raw = await resp.Content.ReadAsStringAsync();
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"Yazım düzeltmesi {(int)resp.StatusCode} döndü: {raw}");
        return JsonSerializer.Deserialize<JsonElement>(raw).GetProperty("aliasId").GetGuid();
    }

    /// <summary>Takma adın Kaldır'ının yolu (<c>DELETE {customerId}/username-aliases/{aliasId}</c>): kartın hesabı ("N" hex) ve
    /// takma adın Id'si (kart alanındaki biçimiyle).</summary>
    public static string AliasPath(Guid customerId, Guid aliasId) =>
        $"/api/panel/customers/{customerId:N}/username-aliases/{aliasId}";

    /// <summary>Kiracının müşteri kartı (<c>GET api/panel/customers/{customerId}</c>): ham gövde ve ayrıştırılmış hâli. 200
    /// dönmezse gövdeyle atar.</summary>
    public static async Task<(string Raw, JsonElement Card)> CardRawAsync(UsernameFixTestKit kit, Guid customerId)
    {
        using var resp = await kit.Sales.Client.GetAsync($"/api/panel/customers/{customerId:N}");
        var raw = await resp.Content.ReadAsStringAsync();
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"Müşteri kartı {(int)resp.StatusCode} döndü: {raw}");
        return (raw, JsonSerializer.Deserialize<JsonElement>(raw));
    }

    /// <summary>Kiracının müşteri kartı, ayrıştırılmış (<see cref="CardRawAsync"/>).</summary>
    public static async Task<JsonElement> CardAsync(UsernameFixTestKit kit, Guid customerId) =>
        (await CardRawAsync(kit, customerId)).Card;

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
        var subject = await SubjectAsync(scope.ServiceProvider, wrong, real);
        return await scope.ServiceProvider.GetRequiredService<UsernameFixSubjectReader>()
            .ReasonsAsync(subject, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    /// <summary>
    /// T → R önizlemesi (<see cref="UsernameFixPreviewService.BuildAsync"/>), kilitsiz özneyle ve şimdiki anla; özne
    /// bulunmazsa test düşer. <paramref name="personScope"/> verilirse servis kişi kapsamı ayarını ondan okur (satır kipi).
    /// </summary>
    public async Task<UsernameFixPreviewDto> PreviewAsync(
        WpfCustomerProjection wrong, WpfCustomerProjection real, CustomerPersonScopeOptions? personScope = null)
    {
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var subject = await SubjectAsync(services, wrong, real);
        var preview = personScope is null
            ? services.GetRequiredService<UsernameFixPreviewService>()
            : new UsernameFixPreviewService(
                services.GetRequiredService<LicenseDbContext>(), services.GetRequiredService<UsernameFixSubjectReader>(),
                services.GetRequiredService<UsernameAliasReader>(), services.GetRequiredService<UsernameFixForms>(),
                services.GetRequiredService<TcknProtector>(), new FixedOptionsMonitor(personScope));
        return await preview.BuildAsync(subject, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    /// <summary>T'nin gerçek hesap adayları (<see cref="UsernameFixCandidateReader.SearchAsync"/>) doğrudan; kiracı verilmezse
    /// kitinki. Null: uç 404 verir.</summary>
    public async Task<UsernameFixCandidatesDto?> CandidatesAsync(Guid wrongId, string? q, Guid? tenantId = null)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<UsernameFixCandidateReader>()
            .SearchAsync(tenantId ?? TenantId, wrongId, q, CancellationToken.None);
    }

    /// <summary>Satırın platformunda ve kimlik anahtarında eşleşen form gönderimleri
    /// (<see cref="UsernameFixForms.MatchingAsync"/>): uygulamanın gönderim listesini kurduğu okuma.</summary>
    public async Task<IReadOnlyList<FormMatch>> MatchingFormsAsync(WpfCustomerProjection row)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<UsernameFixForms>().MatchingAsync(
            LicenseId, row.Platform, WpfCustomerProjection.IdentityKeyOf(row.Username), CancellationToken.None);
    }

    // ── Panel elemanı ─────────────────────────────────────────────────────────

    /// <summary>Kitin lisansında eleman kutucuklarını açar: kutucuklu lisansın elemanı güncel panelle girer.</summary>
    public Task EnableSectionsAsync() =>
        Sales.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == LicenseId)).OperatorSectionsEnabledAt = DateTimeOffset.UtcNow);

    /// <summary>
    /// Kitin lisansına bağlı, verilen kutucuklu bir eleman: güncel panelle giriş yapmış istemcisi ve Id'si. Kitin fabrikası
    /// kutucuklu lisansın panel eşiğini bağlamalı (<see cref="OperatorPanelApiFactory"/>). Giriş sözcüğü her çağrıda üretilir;
    /// e-posta verilmezse o da (verilen küçük harfli olmalı: giriş e-postayı küçük harfe çevirip arar).
    /// </summary>
    public async Task<(HttpClient Client, Guid OperatorId)> StaffAsync(PanelSection sections, string? email = null)
    {
        email ??= $"{Guid.NewGuid():N}@example.test";
        var phrase = $"t-{Guid.NewGuid():N}";
        var operatorId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = operatorId, LicenseId = LicenseId, Email = email, Name = Guid.NewGuid().ToString("N"),
                PasswordHash = hasher.Hash(phrase), Role = OperatorRoles.Staff, SectionMask = (int)sections,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var client = _factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = phrase });
        var raw = await login.Content.ReadAsStringAsync();
        if (login.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"Eleman girişi {(int)login.StatusCode} döndü: {raw}");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", JsonSerializer.Deserialize<JsonElement>(raw).GetProperty("token").GetString());
        return (client, operatorId);
    }

    private async Task<UsernameFixSubject> SubjectAsync(
        IServiceProvider services, WpfCustomerProjection wrong, WpfCustomerProjection real)
    {
        var read = await services.GetRequiredService<UsernameFixSubjectReader>()
            .ReadAsync(TenantId, wrong.Id, real.Id, hold: false, CancellationToken.None);
        return read is UsernameFixSubjectResult.Found found
            ? found.Subject
            : throw new InvalidOperationException($"Özne okunamadı: {read}");
    }

    /// <summary>Sabit kişi kapsamı ayarı (satır kipini sınamak için).</summary>
    private sealed class FixedOptionsMonitor(CustomerPersonScopeOptions value) : IOptionsMonitor<CustomerPersonScopeOptions>
    {
        public CustomerPersonScopeOptions CurrentValue => value;
        public CustomerPersonScopeOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<CustomerPersonScopeOptions, string?> listener) => null;
    }
}
