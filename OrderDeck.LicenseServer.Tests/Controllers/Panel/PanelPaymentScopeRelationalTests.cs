using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using DomainShopper = OrderDeck.LicenseServer.Domain.Shopper;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Y14: dekont işleri, elemanın kayıt lisansından bağımsız olarak hesabın bütün lisanslarında mevcut kapsamla kalır; her karar
/// dekontun kendi lisansında ve tek etkiyle yazılır. L1'e bağlı, yalnız <c>payments</c> açık eleman gerçek girişle L1 ve L2
/// dekontlarını listeler, L2'de onaylar ve reddeder; başka müşterinin dekontu görünmez ve iki karar 404 alır. Banka seçimi isteyen
/// L2 dekontunun adayları yalnız L2'nin banka ödemeleridir; yanlış eşleşme reddedilir, doğru seçimin tekrarı ikinci karar üretmez.
/// Sahip seçimi kapatınca aynı erişimle liste ve iki yazma 403 olur.
/// <para>Her adımdan sonra durum, uygulamanın bağlamından değil bağımsız bir SQL bağlantısından okunur: ödemeler (onaylayan ve
/// reddeden dahil), banka karar olayları, tahsisler, sohbet etiketleri ve bakiye hareketleri satır satır karşılaştırılır. Yalnız
/// beklenen satırlar değişir; L1'de hiçbir satır değişmez. Lisanslar arası kapsam ve sürüm geçişi InMemory'de kanıtlanamaz: gerçek
/// SQL Server, ayrı veritabanı.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelPaymentScopeRelationalTests(SqlServerContainerFixture sql)
{
    private const string Route = "/api/panel/payments";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Bağımsız bağlantıyla karşılaştırılan tablolar.</summary>
    private static readonly string[] Tables =
    [
        "Payments", "BankDecisionEvents", "PaymentExpectationAllocations", "WaConversationLabels", "CustomerBalanceTransactions",
    ];

    private sealed record LoginBody(string Token, Guid OperatorId);
    private sealed record PaymentRow(Guid Id, Guid LicenseId, string Status);

    /// <summary>Bir satır: lisansı ve bütün sütunlarının metni.</summary>
    private sealed record Row(string LicenseId, string Text);

    /// <summary>Tablo → Id → satır.</summary>
    private sealed class Snapshot : Dictionary<string, Dictionary<string, Row>>;

    [Fact]
    public async Task Dekont_KaydinLisansindaKararVeTekEtki()
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var factory = new ScopeFactory(connection);
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();

        var (owner, tenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var now = DateTimeOffset.UtcNow;
        var l1 = await AddLicenseAsync(factory, tenant, now.AddDays(-2), bank: false);
        var l2 = await AddLicenseAsync(factory, tenant, now.AddDays(-1), bank: true);
        var (_, foreignTenant, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreignLicense = await AddLicenseAsync(factory, foreignTenant, now.AddDays(-3), bank: false);

        // L1'in bekleyen dekontu yalnız listelenir; hiçbir adımda değişmemeli.
        var l1Customer = await AddCustomerAsync(factory, l1);
        var l1Receipt = await AddReceiptAsync(factory, l1, 120m, now.AddHours(-4), l1Customer, shopper: null);

        // L2: onaylanacak ve reddedilecek dekontlar, her biri kendi alıcısı ve sohbetiyle; iki karara ayrı etiket kuralı.
        var approvedLabel = await AddLabelRuleAsync(factory, l2, WaLabelEvent.PaymentApproved);
        var rejectedLabel = await AddLabelRuleAsync(factory, l2, WaLabelEvent.PaymentRejected);
        var approveCustomer = await AddCustomerAsync(factory, l2);
        var (approveShopper, approvePhone) = await AddShopperLinkAsync(factory, l2, approveCustomer);
        var approveConversation = await AddConversationAsync(factory, l2, approvePhone);
        var toApprove = await AddReceiptAsync(factory, l2, 250m, now.AddHours(-3), approveCustomer, approveShopper);
        var rejectCustomer = await AddCustomerAsync(factory, l2);
        var (rejectShopper, rejectPhone) = await AddShopperLinkAsync(factory, l2, rejectCustomer);
        var rejectConversation = await AddConversationAsync(factory, l2, rejectPhone);
        var toReject = await AddReceiptAsync(factory, l2, 260m, now.AddHours(-3), rejectCustomer, rejectShopper);

        // L2: banka seçimi isteyen dekont. Aday, aynı kişinin L2'deki onaylı banka ödemesidir. L1'deki aynı tutarlı, aynı anlı ve
        // aynı müşteri Id'li banka ödemesi aday değildir: eşleşme yalnız dekontun lisansında çalışır.
        var choiceCustomer = await AddCustomerAsync(factory, l2);
        var choicePaidAt = now.AddHours(-2);
        var choiceReceipt = await AddReceiptAsync(factory, l2, 450m, choicePaidAt, choiceCustomer, shopper: null);
        var bankL2 = await AddBankPaymentAsync(factory, l2, 450m, choicePaidAt.AddHours(-1), choiceCustomer);
        var decoyL1 = await AddBankPaymentAsync(factory, l1, 450m, choicePaidAt.AddHours(-1), choiceCustomer);

        // Yetki kapandıktan sonra denenecek bekleyen L2 dekontu.
        var afterRevoke = await AddReceiptAsync(factory, l2, 270m, now.AddHours(-1), choiceCustomer, shopper: null);

        // Başka müşterinin dekontu.
        var foreignReceipt = await AddReceiptAsync(factory, foreignLicense, 250m, now.AddHours(-3), customer: null, shopper: null);

        // Gerçek davet ve giriş: yalnız ödemeler açık eleman; davet ilk etkin lisansa (L1) bağlar ve yalnız onu açar.
        var (staff, staffId) = await InviteAndLoginAsync(factory, owner, ["payments"]);
        var binding = await WithDbAsync(factory, db => db.OperatorUsers.AsNoTracking().Where(o => o.Id == staffId)
            .Select(o => new { o.LicenseId, o.SectionMask }).SingleAsync());
        binding.LicenseId.Should().Be(l1);
        binding.SectionMask.Should().Be((int)PanelSection.Payments);
        var l1OpenedAt = await SectionsEnabledAtAsync(factory, l1);
        l1OpenedAt.Should().NotBeNull("açık seçimli davet bağlı lisansı açar");
        (await SectionsEnabledAtAsync(factory, l2)).Should().BeNull("L2 dekontunu işlemek sürüm kararını L2'ye taşımaz");

        var initial = await SnapshotAsync(connection);
        var state = initial;

        // 1) Liste: hesabın iki lisansının dekontları; başka müşterininki ve banka satırları yok.
        var listed = await ListAsync(staff);
        listed.Select(p => p.Id).Should().BeEquivalentTo(
            new[] { l1Receipt, toApprove, toReject, choiceReceipt, afterRevoke },
            "L1'e bağlı eleman hesabın L1 ve L2 dekontlarını görür, başka müşterinin ve banka satırlarını görmez");
        listed.Should().Contain(p => p.Id == l1Receipt && p.LicenseId == l1);
        listed.Where(p => p.Id != l1Receipt).Should().OnlyContain(p => p.LicenseId == l2);
        state = await ExpectChangesAsync(connection, state, "liste hiçbir şey yazmaz");

        // 2) Başka müşterinin dekontu: iki karar 404, etkisiz.
        (await ApproveAsync(staff, foreignReceipt)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await RejectAsync(staff, foreignReceipt)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        state = await ExpectChangesAsync(connection, state, "yabancı dekont kararı hiçbir şey yazmaz");
        factory.Push.SentToShoppers.Should().BeEmpty();

        // 3) L2'de onay: 204, onaylayan eleman ve kiracı; onay etiketi ve tek bildirim doğru alıcıya.
        (await ApproveAsync(staff, toApprove)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        state = await ExpectChangesAsync(connection, state, "onay",
            ("Payments", toApprove, l2), ("WaConversationLabels", null, l2));
        var approved = await PaymentAsync(factory, toApprove);
        (approved.Status, approved.ApprovedByCustomerId, approved.ApprovedByOperatorId, approved.ApprovalSource,
                approved.RejectedAt, approved.RejectedByCustomerId)
            .Should().Be((PaymentStatus.Approved, (Guid?)tenant, (Guid?)staffId,
                (PaymentApprovalSource?)PaymentApprovalSource.ReceiptHuman, (DateTimeOffset?)null, (Guid?)null));
        (await LabelsAsync(factory, approveConversation)).Should().Equal(approvedLabel);
        var approvePush = factory.Push.SentToShoppers.Should().ContainSingle().Which;
        approvePush.ShopperIds.Should().Equal(approveShopper);
        approvePush.Body.Should().Be(PaymentPushTexts.PaymentApprovedPushBody);
        approvePush.Data.Should().Contain("paymentId", toApprove.ToString()).And.Contain("licenseId", l2.ToString());

        // İkinci karar (yanıtı kaybolup yinelenen onay ve ardından gelen ret): 409, ek etki yok.
        await ExpectProblemAsync(await ApproveAsync(staff, toApprove), HttpStatusCode.Conflict, "not-pending");
        await ExpectProblemAsync(await RejectAsync(staff, toApprove), HttpStatusCode.Conflict, "not-pending");
        state = await ExpectChangesAsync(connection, state, "ikinci karar hiçbir şey yazmaz");
        factory.Push.SentToShoppers.Should().HaveCount(1);

        // 4) L2'de ret: 204, reddeden kiracı; ret etiketi ve tek bildirim doğru alıcıya.
        (await RejectAsync(staff, toReject)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        state = await ExpectChangesAsync(connection, state, "ret",
            ("Payments", toReject, l2), ("WaConversationLabels", null, l2));
        var rejected = await PaymentAsync(factory, toReject);
        (rejected.Status, rejected.RejectedByCustomerId, rejected.RejectReason, rejected.ApprovedAt,
                rejected.ApprovedByCustomerId, rejected.ApprovedByOperatorId)
            .Should().Be((PaymentStatus.Rejected, (Guid?)tenant, (string?)"okunmuyor", (DateTimeOffset?)null, (Guid?)null,
                (Guid?)null));
        rejected.RejectedAt.Should().NotBeNull();
        (await LabelsAsync(factory, rejectConversation)).Should().Equal(rejectedLabel);
        (await LabelsAsync(factory, approveConversation)).Should().Equal(approvedLabel);
        factory.Push.SentToShoppers.Should().HaveCount(2);
        var rejectPush = factory.Push.SentToShoppers[1];
        rejectPush.ShopperIds.Should().Equal(rejectShopper);
        rejectPush.Body.Should().Be(PaymentPushTexts.PaymentRejectedPushBody);
        rejectPush.Data.Should().Contain("paymentId", toReject.ToString()).And.Contain("licenseId", l2.ToString());

        await ExpectProblemAsync(await ApproveAsync(staff, toReject), HttpStatusCode.Conflict, "not-pending");
        await ExpectProblemAsync(await RejectAsync(staff, toReject), HttpStatusCode.Conflict, "not-pending");
        state = await ExpectChangesAsync(connection, state, "reddedilmiş dekonta ikinci karar hiçbir şey yazmaz");
        factory.Push.SentToShoppers.Should().HaveCount(2);

        // 5) Banka seçimi: seçimsiz onay 409, adaylar yalnız L2'nin banka ödemesi.
        var choice = await ExpectProblemAsync(await ApproveAsync(staff, choiceReceipt), HttpStatusCode.Conflict,
            "bank-payment-choice-required");
        var candidates = choice.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("paymentId").GetGuid())
            .ToList();
        candidates.Should().Equal(bankL2);
        (await WithDbAsync(factory, db => db.Payments.AsNoTracking().Where(p => candidates.Contains(p.Id))
            .Select(p => p.LicenseId).Distinct().ToListAsync())).Should().Equal(l2);
        state = await ExpectChangesAsync(connection, state, "seçim sorusu hiçbir şey yazmaz");

        // Yanlış eşleşme: L1'deki banka ödemesi "Aynı" olarak seçilemez (güncel aday değil): 409 stale, etkisiz.
        await ExpectProblemAsync(await ApproveAsync(staff, choiceReceipt, Same(decoyL1)), HttpStatusCode.Conflict, "stale");
        state = await ExpectChangesAsync(connection, state, "yanlış eşleşme hiçbir şey yazmaz");

        // Doğru seçim: 204, dekont sabit gerekçeyle kapanır, olay iki L2 ödemesini ve elemanı bağlar.
        (await ApproveAsync(staff, choiceReceipt, Same(bankL2))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        state = await ExpectChangesAsync(connection, state, "aynı ödeme",
            ("Payments", choiceReceipt, l2), ("BankDecisionEvents", null, l2));
        var closed = await PaymentAsync(factory, choiceReceipt);
        (closed.Status, closed.RejectReason, closed.RejectedByCustomerId, closed.ApprovedByOperatorId)
            .Should().Be((PaymentStatus.Rejected, (string?)BankPaymentTexts.SameAsBankRejectReason, (Guid?)tenant, (Guid?)null));
        var linked = (await WithDbAsync(factory, db => db.BankDecisionEvents.AsNoTracking().ToListAsync()))
            .Should().ContainSingle().Subject;
        (linked.LicenseId, linked.Action, linked.PaymentId, linked.RelatedPaymentId, linked.ActorKind, linked.OperatorId)
            .Should().Be((l2, BankDecisionActions.SameAsBankPayment, (Guid?)choiceReceipt, (Guid?)bankL2,
                BankDecisionActorKind.Staff, (Guid?)staffId));
        factory.Push.SentToShoppers.Should().HaveCount(2, "aynı ödeme bildirim göndermez");

        // Aynı isteğin tekrarı (yanıtı kaybolmuş istemci): ikinci karar ve ikinci olay yok.
        await ExpectProblemAsync(await ApproveAsync(staff, choiceReceipt, Same(bankL2)), HttpStatusCode.Conflict, "not-pending");
        state = await ExpectChangesAsync(connection, state, "doğru seçimin tekrarı hiçbir şey yazmaz");

        // 6) Sahip seçimi kapatır (gerçek PUT); aynı jetonla liste ve iki yazma 403, etkisiz.
        using (var put = await owner.PutAsJsonAsync($"/api/panel/operators/{staffId}/permissions",
                   new { permissions = Array.Empty<string>(), expectedPermissions = new[] { "payments" } }))
            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        await ExpectProblemAsync(await staff.GetAsync(Route), HttpStatusCode.Forbidden, PanelAccessFilter.SectionForbiddenTitle);
        await ExpectProblemAsync(await ApproveAsync(staff, afterRevoke), HttpStatusCode.Forbidden,
            PanelAccessFilter.SectionForbiddenTitle);
        await ExpectProblemAsync(await RejectAsync(staff, afterRevoke), HttpStatusCode.Forbidden,
            PanelAccessFilter.SectionForbiddenTitle);
        state = await ExpectChangesAsync(connection, state, "yetkisi kapanmış eleman hiçbir şey yazmaz");
        (await PaymentAsync(factory, afterRevoke)).Status.Should().Be(PaymentStatus.Pending);
        factory.Push.SentToShoppers.Should().HaveCount(2);

        // Baştan sona: L1'de hiçbir satır değişmedi; değişenler yalnız üç L2 dekontu, iki etiket ve bir olay.
        Changes(initial, state).Should().OnlyContain(c => c.LicenseId == l2.ToString(), "L1'de ve yabancı hesapta değişiklik yok");
        Changes(initial, state).Should().HaveCount(6);

        // Licenses anlık görüntüde yok: L2 dekontlarının onay ve reddi L2'nin kutucuklarını açmadı, L1'in açılışı
        // da değişmedi (sürüm kararı elemanın bağlı lisansında kalır).
        (await SectionsEnabledAtAsync(factory, l2)).Should().BeNull("L2 dekontunu işlemek sürüm kararını L2'ye taşımaz");
        (await SectionsEnabledAtAsync(factory, l1)).Should().Be(l1OpenedAt);
    }

    // ---- HTTP ----

    private static async Task<List<PaymentRow>> ListAsync(HttpClient client)
    {
        using var resp = await client.GetAsync(Route);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<List<PaymentRow>>(raw, Web)!;
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, Guid id, object? body = null) =>
        body is null
            ? client.PostAsync($"{Route}/{id}/approve", null)
            : client.PostAsJsonAsync($"{Route}/{id}/approve", body);

    private static Task<HttpResponseMessage> RejectAsync(HttpClient client, Guid id) =>
        client.PostAsJsonAsync($"{Route}/{id}/reject", new { reason = "okunmuyor" });

    private static object Same(Guid bankPaymentId) => new { bankChoice = "same", bankPaymentIds = new[] { bankPaymentId } };

    private static async Task<JsonElement> ExpectProblemAsync(HttpResponseMessage resp, HttpStatusCode status, string title)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(status, raw);
            using var doc = JsonDocument.Parse(raw);
            doc.RootElement.GetProperty("title").GetString().Should().Be(title, raw);
            return doc.RootElement.Clone();
        }
    }

    /// <summary>Sahip daveti seçimle gönderir; eleman güncel panel başlığıyla giriş yapar. Giriş bilgisi üretilir.</summary>
    private static async Task<(HttpClient Client, Guid OperatorId)> InviteAndLoginAsync(ApiFactory factory, HttpClient owner,
        string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var credential = $"pwd-{Guid.NewGuid():N}";
        using (var invite = await owner.PostAsJsonAsync("/api/panel/operators",
                   new { email, name = "Ekip", password = credential, permissions }))
            invite.StatusCode.Should().Be(HttpStatusCode.Created, await invite.Content.ReadAsStringAsync());
        var client = factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = credential });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var body = (await login.Content.ReadFromJsonAsync<LoginBody>(Web))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.Token);
        return (client, body.OperatorId);
    }

    // ---- bağımsız SQL ----

    /// <summary>Karşılaştırılan tabloların bütün satırları, uygulamanın bağlamından ayrı bir bağlantıyla.</summary>
    private static async Task<Snapshot> SnapshotAsync(string connection)
    {
        var snapshot = new Snapshot();
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        foreach (var table in Tables)
        {
            var rows = new Dictionary<string, Row>();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT * FROM [{table}]";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var columns = Enumerable.Range(0, reader.FieldCount)
                    .Select(i => $"{reader.GetName(i)}={Format(reader.GetValue(i))}");
                rows.Add(Format(reader["Id"]), new Row(Format(reader["LicenseId"]), string.Join(";", columns)));
            }
            snapshot[table] = rows;
        }
        return snapshot;
    }

    private static string Format(object value) => value switch
    {
        DBNull => "∅",
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        byte[] b => Convert.ToHexString(b),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private sealed record Change(string Table, string Id, string LicenseId);

    /// <summary>Eklenen, silinen ya da herhangi bir sütunu değişen satırlar.</summary>
    private static List<Change> Changes(Snapshot before, Snapshot after)
    {
        var changes = new List<Change>();
        foreach (var table in Tables)
        {
            var b = before[table];
            var a = after[table];
            foreach (var id in b.Keys.Union(a.Keys))
            {
                b.TryGetValue(id, out var was);
                a.TryGetValue(id, out var now);
                if (was != now) changes.Add(new Change(table, id, (now ?? was)!.LicenseId));
            }
        }
        return changes;
    }

    /// <summary>Durumu bağımsız bağlantıdan yeniden okur; yalnız beklenen satırlar değişmiş olmalı. Beklenen satırın Id'si boşsa
    /// o tabloya, verilen lisansta tek yeni satır eklenmiş olmalı.</summary>
    private static async Task<Snapshot> ExpectChangesAsync(string connection, Snapshot before, string because,
        params (string Table, Guid? Id, Guid LicenseId)[] expected)
    {
        var after = await SnapshotAsync(connection);
        var changes = Changes(before, after);
        changes.Select(c => (c.Table, c.LicenseId)).Should().BeEquivalentTo(
            expected.Select(e => (e.Table, e.LicenseId.ToString())), because);
        foreach (var e in expected)
        {
            var change = changes.Single(c => c.Table == e.Table);
            if (e.Id is { } id)
                change.Id.Should().Be(id.ToString(), $"{because}: {e.Table}");
            else
                before[e.Table].Should().NotContainKey(change.Id, $"{because}: {e.Table} yeni satırdır");
        }
        return after;
    }

    // ---- tohumlar ----

    private static async Task<T> WithDbAsync<T>(ApiFactory factory, Func<LicenseDbContext, Task<T>> read)
    {
        using var scope = factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    private static async Task WithDbAsync(ApiFactory factory, Func<LicenseDbContext, Task> write)
    {
        using var scope = factory.Services.CreateScope();
        await write(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    private static Task<DateTimeOffset?> SectionsEnabledAtAsync(ApiFactory factory, Guid license) =>
        WithDbAsync(factory, db => db.Licenses.AsNoTracking().Where(l => l.Id == license)
            .Select(l => l.OperatorSectionsEnabledAt).SingleAsync());

    private static Task<Payment> PaymentAsync(ApiFactory factory, Guid id) =>
        WithDbAsync(factory, db => db.Payments.AsNoTracking().SingleAsync(p => p.Id == id));

    private static Task<List<Guid>> LabelsAsync(ApiFactory factory, Guid conversation) =>
        WithDbAsync(factory, db => db.WaConversationLabels.AsNoTracking()
            .Where(x => x.ConversationId == conversation).Select(x => x.WaLabelId).ToListAsync());

    /// <summary>Lisans; <paramref name="bank"/> ise banka lisansı (bayrağı kapalı, <c>Since</c>'li, doğrulanmış bağlantı: prod'daki
    /// banka lisansının hâli).</summary>
    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId, DateTimeOffset issuedAt, bool bank)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await WithDbAsync(factory, async db =>
        {
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = issuedAt, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = false,
                BankQuestionsSince = bank ? now.AddDays(-3) : null,
            });
            if (bank)
                db.ObifinConnections.Add(new ObifinConnection
                {
                    Id = Guid.NewGuid(), LicenseId = id, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                    Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private static async Task<Guid> AddCustomerAsync(ApiFactory factory, Guid license)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, async db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = "instagram", Username = $"alici_{id:N}", UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Müşterinin shopper'ı ve lisanstaki bağlantısı; telefon üretilir.</summary>
    private static async Task<(Guid Shopper, string Phone)> AddShopperLinkAsync(ApiFactory factory, Guid license, Guid customer)
    {
        var now = DateTimeOffset.UtcNow;
        var shopper = new DomainShopper
        {
            Id = Guid.NewGuid(), FullName = "Alici", Phone = TestPhone.NewE164(), Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        await WithDbAsync(factory, async db =>
        {
            db.Shoppers.Add(shopper);
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license, Platform = "instagram",
                Username = $"u_{shopper.Id:N}", WpfCustomerId = customer, JoinedAt = now.AddDays(-2),
            });
            await db.SaveChangesAsync();
        });
        return (shopper.Id, shopper.Phone);
    }

    private static async Task<Guid> AddConversationAsync(ApiFactory factory, Guid license, string phone)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, async db =>
        {
            db.WaConversations.Add(new WaConversation
            {
                Id = id, LicenseId = license, CustomerPhone = LabelRuleApplier.ToConversationPhone(phone)!,
                PhoneNumberId = "PNID_1", Status = "open", CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private static async Task<Guid> AddLabelRuleAsync(ApiFactory factory, Guid license, WaLabelEvent eventKey)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await WithDbAsync(factory, async db =>
        {
            db.WaLabels.Add(new WaLabel
            {
                Id = id, LicenseId = license, Name = $"etiket-{id:N}", Color = WaLabelColors.Palette[0], CreatedAt = now,
            });
            db.WaLabelRules.Add(new WaLabelRule
            {
                Id = Guid.NewGuid(), LicenseId = license, EventKey = eventKey, WaLabelId = id, CreatedAt = now,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Bekleyen dekont.</summary>
    private static async Task<Guid> AddReceiptAsync(ApiFactory factory, Guid license, decimal amount, DateTimeOffset paidAt,
        Guid? customer, Guid? shopper)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, async db =>
        {
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = license, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
                PayerName = "Alici", Status = PaymentStatus.Pending, WpfCustomerId = customer, ShopperId = shopper,
                CreatedAt = paidAt, UpdatedAt = paidAt,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Harekete bağlı, insan onaylı banka satırı (<c>Source = Bank</c>).</summary>
    private static async Task<Guid> AddBankPaymentAsync(ApiFactory factory, Guid license, decimal amount, DateTimeOffset paidAt,
        Guid customer)
    {
        var id = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var at = paidAt.AddMinutes(30);
        await WithDbAsync(factory, async db =>
        {
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = license, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
                ApprovalSource = PaymentApprovalSource.BankHuman, Amount = amount, PaidAt = paidAt, PayerName = "",
                ReferansNo = $"bank:{txId:N}:1", WpfCustomerId = customer, BankTransactionId = txId, ApprovedAt = at,
                CreatedAt = at, UpdatedAt = at,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gerçek SQL Server; kutucuklu lisansın panel eşiği bağlı, başka varsayılan değişmez.</summary>
    private sealed class ScopeFactory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };
    }
}
