using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Kargo adımının doğumu "Evet"in SaveChanges'inde (banka havalesi spec'i 2026-10-10 §4.6.1-1/2/3, §2.6; S3d planı Görev 5, Karar 1,
/// 5, 6, 27), InMemory, uçtan (<c>POST /api/panel/bank-transfers/{id}/confirm</c>): neden tek saf kuraldan
/// (<c>PaymentShipmentStepRules.BirthReason</c>; sıra <c>OrderSetUnknown</c>, <c>OrdersChanged</c>, <c>Shortage</c>,
/// <c>RecipientPays</c>), girdisi okuyucunun seçilen kayıt olguları ve seçimin birimlerinin güncel borcu; ödemenin her adımı aynı
/// nedeni alır. Neden yoksa adım <c>Waiting</c> (sıradaki deneme onayın anı), varsa <c>NeedsDecision</c> + neden (sıradaki deneme
/// boş). Alıcı-öder sorusunun bayrağı kişi düzeyinde, ayarı lisansın bugünkü ayarı; ücret istekteki ayardan kalır. <c>Confirmed</c>
/// olayı nedeni (<c>shippingReason</c>, küçük harf), kendiliğinden bağlanan küçülmüş kayıtları (<c>shrunk[{id, amount, dropped}]</c>)
/// ve fazla ödemeli <c>OrdersChanged</c>'ın farkını (<c>difference</c>) taşır; <c>OrderSetReliable</c> sütunu seçilen kümenin değeri.
/// Seçim olaydan okunur (<c>PaymentShipmentSteps.SelectionOfAsync</c>). Varsayılan istek 3×100 + 80 (istekte eşik 500, ücret 80);
/// tutarlar <see cref="PaymentExpectationMath.Evaluate"/>'ten. Tohumlar üretilir (kimlik, kullanıcı adı); "enabled" hâlini sınayan her
/// test önce kapının gerçek hâlini iddia eder. S3b'nin iki adım testi yeni kuralla <see cref="BankConfirmTests"/>'te.
/// </summary>
public sealed class ShippingStepBirthTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers";
    private const string Platform = "instagram";

    private readonly BankTransfersApiFactory _factory;

    public ShippingStepBirthTests(BankTransfersApiFactory factory) => _factory = factory;

    /// <summary>
    /// Ödemenin her adımı aynı nedenle doğar (Karar 5; §4.6.1-2 "Ödeme ile güncel borç", §4.6.1-3): kişinin IG ve TT satırının
    /// siparişlerini taşıyan 3×100 + 80'lik istekte IG'nin bir siparişi iptal edildi (etkin 280, kurala uyarak küçülmüş). Kuruşu
    /// kuruşuna 280 ⇒ iki adım nedensiz <c>Waiting</c> (kendiliğinden bağlanır), olay küçülmeyi ve düşen sipariş sayısını yazar
    /// (<c>{shippingReason: null, shrunk: [{id, 100, 1}]}</c>); 200 ⇒ iki adım <c>NeedsDecision(Shortage)</c>; 380 ⇒ iki adım
    /// <c>NeedsDecision(OrdersChanged)</c>, olay farkı (100) yazar, fazla bakiyeye yazılmaz (bakiye satırı yok, §4.3). Donmuş satırlar
    /// üçünde de aynı: kalan siparişler, onay anındaki fiyatla, kaydın Id'siyle.
    /// </summary>
    [Theory]
    [InlineData("280")]
    [InlineData("200")]
    [InlineData("380")]
    public async Task Dogum_her_adima_ayni_neden(string vaka)
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;
        var (ig, tt) = await GroupedPersonAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-6));
        var igKept = await AddOrderAsync(license, ig, stream, 100m);
        var igCancelled = await AddOrderAsync(license, ig, stream, 100m);
        var ttKept = await AddOrderAsync(license, tt, stream, 100m);
        var record = await AddRequestAsync(license, ig, SessionScope(stream), [igKept, igCancelled, ttKept], now.AddHours(-5),
            fee: 80m, threshold: 500m, feeSetting: 80m, members: [ig, tt]);
        await CancelAsync(igCancelled, now.AddHours(-3));
        var tx = await AddTransferAsync(license, now.AddHours(-1), decimal.Parse(vaka, CultureInfo.InvariantCulture));
        (await RequestRowAsync(tenant.Client, tx.Id, ig, record)).Effective
            .Should().Be(280m, "ön koşul: bir iptal, etkin 280 (kurala uyarak küçülmüş)");

        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(ig, 1, [new RecordToken(record, 1)]));

        var confirmed = await ConfirmedAsync(tx.Id);
        var steps = await StepsAsync((await PaymentOfAsync(tx.Id)).Id);
        (PaymentShipmentStepState State, PaymentShipmentStepReason? Reason, DateTimeOffset? Next, string? Wire, decimal? Difference,
            bool Reliable) expected = vaka switch
        {
            "280" => (PaymentShipmentStepState.Waiting, null, confirmed.CreatedAt, null, null, true),
            "200" => (PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.Shortage, null, "shortage", null, true),
            "380" => (PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged, null, "orderschanged", 100m,
                false),
            _ => throw new ArgumentOutOfRangeException(nameof(vaka), vaka, null),
        };
        steps.Select(s => s.CustomerKey).Should().BeEquivalentTo(new[] { ig.ToString("N"), tt.ToString("N") },
            $"{vaka}: IG ve TT satırı iki adım");
        foreach (var step in steps)
            (step.State, step.Reason, step.NextAttemptAt)
                .Should().Be((expected.State, expected.Reason, expected.Next), $"{vaka}: her adım aynı neden ({step.CustomerKey})");
        steps.Single(s => s.CustomerKey == ig.ToString("N")).Orders.Select(o => (o.OrderId, o.RecordId, o.PriceAtApproval))
            .Should().Equal(new[] { (igKept, (Guid?)record, 100m) }, $"{vaka}: donmuş küme kalan sipariş");
        steps.Single(s => s.CustomerKey == tt.ToString("N")).Orders.Select(o => (o.OrderId, o.RecordId, o.PriceAtApproval))
            .Should().Equal(new[] { (ttKept, (Guid?)record, 100m) }, $"{vaka}: donmuş küme kalan sipariş");

        var details = ShippingDetailsOf(confirmed);
        (details.Reason, details.Difference, confirmed.OrderSetReliable)
            .Should().Be((expected.Wire, expected.Difference, (bool?)expected.Reliable), vaka);
        details.Shrunk.Should().Equal(vaka == "280" ? [new Shrink(record, 100m, 1)] : Array.Empty<Shrink>(),
            $"{vaka}: küçülmenin izi yalnız kendiliğinden bağlanan kümede");
        if (vaka == "380")
        {
            (await WithDbAsync(db => db.CustomerBalanceTransactions.AsNoTracking().CountAsync(t => t.LicenseId == license)))
                .Should().Be(0, "fazla hesaplanmaz, bakiyeye yazılmaz (§4.3)");
            (await WithDbAsync(db => db.CustomerBalances.AsNoTracking().CountAsync(b => b.LicenseId == license)))
                .Should().Be(0, "bakiye satırı yok");
        }
    }

    /// <summary>
    /// Ücretsiz istek iptalle eşiğin altına inince ücret istekteki ayardan doğar (§4.6.1-2; Karar 6): 3×400 ücretsiz (istekte eşik
    /// 1000, ücret 80), bir iptal ⇒ etkin 880 (800 + 80), kurala uyarak küçülmüş. 880 ödenince kalan 0; <c>Shortage</c> ve
    /// <c>OrdersChanged</c> yok. Lisansın bugünkü ayarı sonradan 2000/150 olsa ve kişi sonradan alıcı ödemeli olsa da ücret 80 kalır ve
    /// adım nedensiz doğar: doğmuş ücret "istenip ödenmiş" sayılır, "Alıcı öder" kargoyu iki kez almaz (tasarımın
    /// <c>TBB = PT</c> ölçütünden ayrılır).
    /// </summary>
    [Fact]
    public async Task Ucretsiz_istekte_esik_altina_dusen_kume_istekteki_ucretle_ayar_sonradan_degisse_de()
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-6));
        var first = await AddOrderAsync(license, customer, stream, 400m);
        var second = await AddOrderAsync(license, customer, stream, 400m);
        var cancelled = await AddOrderAsync(license, customer, stream, 400m);
        var record = await AddRequestAsync(license, customer, SessionScope(stream), [first, second, cancelled], now.AddHours(-5),
            threshold: 1000m, feeSetting: 80m);
        await CancelAsync(cancelled, now.AddHours(-3));
        await SetShippingAsync(license, 2000m, 150m);
        await SetRecipientPaysAsync(customer);
        var before = (await ReadAsync(license, customer, 880m)).Facts[record].Amounts;
        (before.Effective, before.Fee, before.H1, before.H2).Should().Be(((decimal?)880m, 80m, false, true),
            "ön koşul: etkin 880, ücret istekteki eşikten (80), kurala uyarak küçülmüş");
        var tx = await AddTransferAsync(license, now.AddHours(-1), 880m);

        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, [new RecordToken(record, 1)]));

        var confirmed = await ConfirmedAsync(tx.Id);
        var step = (await StepsAsync((await PaymentOfAsync(tx.Id)).Id)).Should().ContainSingle().Subject;
        (step.State, step.Reason, step.NextAttemptAt).Should().Be((PaymentShipmentStepState.Waiting,
            (PaymentShipmentStepReason?)null, (DateTimeOffset?)confirmed.CreatedAt), "nedensiz: doğmuş ücret ödendi");
        var details = ShippingDetailsOf(confirmed);
        (details.Reason, details.Difference).Should().Be(((string?)null, (decimal?)null));
        details.Shrunk.Should().Equal(new Shrink(record, 320m, 1));
        var after = await ReadAsync(license, customer, 880m);
        (after.Facts[record].Amounts.Effective, after.Facts[record].Amounts.Fee).Should().Be(((decimal?)880m, 80m),
            "ücret bugünkü ayardan ve bayraktan bağımsız, istektekinden");
        after.Allocation.Single(r => r.RecordId == record).Remaining.Should().Be(0m, "kalan 0");
    }

    /// <summary>
    /// Ücret istemiş istekte küçülen küme istekteki ücretle (§4.6.1-2): 2×100 + 80 (istekte eşik 500, ücret 80), bir iptal ⇒ etkin
    /// 180 (100 + istekteki 80; bugünkü 1000/150 ayarı okunmaz), kurala uyarak küçülmüş; 180 ödenince adım nedensiz doğar, olay
    /// küçülmeyi (100, bir sipariş) yazar.
    /// </summary>
    [Fact]
    public async Task Ucret_istemis_istekte_kucuk_kume_istekteki_ucretle()
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-6));
        var kept = await AddOrderAsync(license, customer, stream, 100m);
        var cancelled = await AddOrderAsync(license, customer, stream, 100m);
        var record = await AddRequestAsync(license, customer, SessionScope(stream), [kept, cancelled], now.AddHours(-5),
            fee: 80m, threshold: 500m, feeSetting: 80m);
        await CancelAsync(cancelled, now.AddHours(-3));
        await SetShippingAsync(license, 1000m, 150m);
        var before = (await ReadAsync(license, customer, 180m)).Facts[record].Amounts;
        (before.Effective, before.Fee, before.H2).Should().Be(((decimal?)180m, 80m, true),
            "ön koşul: etkin 180, ücret istektekinden");
        var tx = await AddTransferAsync(license, now.AddHours(-1), 180m);

        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, [new RecordToken(record, 1)]));

        var confirmed = await ConfirmedAsync(tx.Id);
        var step = (await StepsAsync((await PaymentOfAsync(tx.Id)).Id)).Should().ContainSingle().Subject;
        (step.State, step.Reason).Should().Be((PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null));
        step.Orders.Select(o => o.OrderId).Should().Equal(new[] { kept }, "donmuş küme kalan sipariş");
        var details = ShippingDetailsOf(confirmed);
        (details.Reason, details.Difference, confirmed.OrderSetReliable)
            .Should().Be(((string?)null, (decimal?)null, (bool?)true));
        details.Shrunk.Should().Equal(new Shrink(record, 100m, 1));

        // Onayın dondurduğu satırı gerçek koşucuyla bağla. İade, güncel ayardaki
        // 150 ₺ yerine talebin 80 ₺ ücretini ayırıp kalan ürünü tam ödenmiş bulmalı.
        await WithDbAsync(async db =>
        {
            (await db.Licenses.SingleAsync(l => l.Id == license)).SalesSyncMode = SalesSyncMode.On;
            var session = await db.StreamSessions.SingleAsync(s => s.Id == stream);
            session.EndedAt = now.AddHours(-2);
            session.ReleasedAt = now;
            var remaining = await db.Orders.SingleAsync(o => o.Id == kept);
            remaining.SessionReleasedAt = now;
            remaining.OriginReplicaId = Guid.NewGuid();
            await db.SaveChangesAsync();
        });
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(step.Id, default);
        await WithDbAsync(async db =>
        {
            var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == kept);
            order.ShipmentId.Should().NotBeNull();
            var evidence = new ReturnPaymentEvidence(db, new CustomerIdResolver(db));
            (await evidence.ReadAsync(license, [order], default))[kept].EligibleAmount.Should().Be(100m);

            // Sonradan geri alınan iptal de bankanın dondurduğu kümeyi büyütmez.
            var restored = await db.Orders.SingleAsync(o => o.Id == cancelled);
            restored.CancelledAt = null;
            restored.CancelSetAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            (await evidence.ReadAsync(license, [order], default))[kept].EligibleAmount.Should().Be(100m);
        });
    }

    /// <summary>
    /// İptalden sonra fazla ödeme her seferinde <c>OrdersChanged</c>'dır (§4.6.1-2, §16-4): 3×100 + 80'lik istekte bir iptal (etkin
    /// 280). 330 ödenince borç 280 ⇒ <c>OrdersChanged</c>, fark 50, küçülme payı kayda yazılır, kalan −50 ("fazla ödenmiş
    /// görünüyor"). Sonra 50 ödenince borç 0 (eksi kalan 0 sayılır) ⇒ yine <c>OrdersChanged</c>, fark 50, kalan −100: kendiliğinden
    /// bağ iade sinyalini yutardı.
    /// </summary>
    [Fact]
    public async Task Iptalden_sonra_330_ve_50_ikisi_de_OrdersChanged()
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;
        var customer = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-8));
        var orders = new List<Guid>();
        for (var i = 0; i < 3; i++) orders.Add(await AddOrderAsync(license, customer, stream, 100m));
        var record = await AddRequestAsync(license, customer, SessionScope(stream), orders, now.AddHours(-7),
            fee: 80m, threshold: 500m, feeSetting: 80m);
        await CancelAsync(orders[2], now.AddHours(-6));
        var first = await AddTransferAsync(license, now.AddHours(-2), 330m);
        var second = await AddTransferAsync(license, now.AddHours(-1), 50m);

        foreach (var (why, tx, remaining) in new[] { ("330", first, -50m), ("50", second, -100m) })
        {
            var row = await RequestRowAsync(tenant.Client, tx.Id, customer, record);
            await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, [new RecordToken(record, row.Version)]));

            var confirmed = await ConfirmedAsync(tx.Id);
            var step = (await StepsAsync((await PaymentOfAsync(tx.Id)).Id)).Should().ContainSingle(why).Subject;
            (step.State, step.Reason, step.NextAttemptAt).Should().Be((PaymentShipmentStepState.NeedsDecision,
                (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged, (DateTimeOffset?)null), why);
            var details = ShippingDetailsOf(confirmed);
            (details.Reason, details.Difference, confirmed.OrderSetReliable)
                .Should().Be(("orderschanged", (decimal?)50m, (bool?)false), why);
            details.Shrunk.Should().BeEmpty(why);
            (await ReadAsync(license, customer, 0m)).Allocation.Single(r => r.RecordId == record).Remaining
                .Should().Be(remaining, $"{why}: kalan");
        }
    }

    /// <summary>
    /// <c>RecipientPays</c> kişi düzeyindedir (Karar 6; §4.6.1-3): bayrak yalnız IG satırında açıkken kişinin ücretsiz isteği (IG ve
    /// TT siparişleri; lisansın bugünkü ayarı 500/80, ürün toplamı 200) ödenince IG ve TT adımı da <c>NeedsDecision(RecipientPays)</c>
    /// doğar; satırdan okunsaydı TT adımı sorulmadan bağlanırdı. Bayrak kişinin herhangi bir asıl kaydından okunur: istek TT'nin olup
    /// onay da TT'ye verilince (bayrak ne onaylanan satırda ne isteğin sahibinde) soru yine doğar. Kargosu istenmiş (TBB &gt; PT)
    /// istekte aynı bayrakla sorulmaz: ücret iki kez alınırdı.
    /// </summary>
    [Fact]
    public async Task RecipientPays_bayragi_yalniz_IG_satirinda_TT_adimi_da_sorulur_kargosu_istenmiste_sorulmaz()
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;
        await SetShippingAsync(license, 500m, 80m);

        foreach (var (why, onTt, fee, payment, state, reason, wire) in new (string, bool, decimal, decimal,
                     PaymentShipmentStepState, PaymentShipmentStepReason?, string?)[]
                 {
                     ("ücretsiz istek", false, 0m, 200m, PaymentShipmentStepState.NeedsDecision,
                         PaymentShipmentStepReason.RecipientPays, "recipientpays"),
                     ("ücretsiz istek, sahibi ve onaylanan TT", true, 0m, 200m, PaymentShipmentStepState.NeedsDecision,
                         PaymentShipmentStepReason.RecipientPays, "recipientpays"),
                     ("kargosu istenmiş istek", false, 80m, 280m, PaymentShipmentStepState.Waiting, null, null),
                 })
        {
            var (ig, tt) = await GroupedPersonAsync(license);
            await SetRecipientPaysAsync(ig);
            // İsteğin sahibi ve onaylanan satır. TT kolunda bayrak ikisinde de yok: soruyu yalnız kişi düzeyindeki okuma doğurur.
            var approved = onTt ? tt : ig;
            (await WithDbAsync(db => db.WpfCustomerProjections.AsNoTracking()
                    .Where(p => (p.Id == ig || p.Id == tt) && p.RecipientPaysActive).Select(p => p.Id).ToListAsync()))
                .Should().Equal(new[] { ig }, $"{why}: ön koşul: bayrak yalnız IG satırında");
            var stream = await AddStreamAsync(license, now.AddHours(-6));
            var igOrder = await AddOrderAsync(license, ig, stream, 100m);
            var ttOrder = await AddOrderAsync(license, tt, stream, 100m);
            var record = await AddRequestAsync(license, approved, SessionScope(stream), [igOrder, ttOrder], now.AddHours(-5),
                fee: fee, threshold: fee > 0m ? 500m : null, feeSetting: fee > 0m ? 80m : null, members: [ig, tt]);
            var tx = await AddTransferAsync(license, now.AddHours(-1), payment);

            await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(approved, 1, [new RecordToken(record, 1)]));

            var paid = await PaymentOfAsync(tx.Id);
            paid.WpfCustomerId.Should().Be(approved, $"{why}: ön koşul: onay bu satıra verildi");
            var steps = await StepsAsync(paid.Id);
            steps.Select(s => s.CustomerKey).Should().BeEquivalentTo(new[] { ig.ToString("N"), tt.ToString("N") }, why);
            foreach (var step in steps)
                (step.State, step.Reason).Should().Be((state, reason), $"{why}: {step.CustomerKey}");
            ShippingDetailsOf(await ConfirmedAsync(tx.Id)).Reason.Should().Be(wire, why);
        }
    }

    [Fact]
    public async Task RecipientPays_yalniz_silinmis_uyede_aciksa_soru_dogmaz()
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;
        await SetShippingAsync(license, 500m, 80m);
        var (live, purged) = await GroupedPersonAsync(license);
        await SetRecipientPaysAsync(purged);
        await WithDbAsync(async db =>
        {
            var projection = await db.WpfCustomerProjections.SingleAsync(p => p.Id == purged);
            projection.MarkPurged(now);
            await db.SaveChangesAsync();
        });
        var stream = await AddStreamAsync(license, now.AddHours(-6));
        var order = await AddOrderAsync(license, live, stream, 100m);
        var record = await AddRequestAsync(license, live, SessionScope(stream), [order], now.AddHours(-5),
            fee: 0m, members: [live, purged]);
        var tx = await AddTransferAsync(license, now.AddHours(-1), 100m);

        await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(live, 1, [new RecordToken(record, 1)]));

        var step = (await StepsAsync((await PaymentOfAsync(tx.Id)).Id)).Should().ContainSingle().Subject;
        (step.State, step.Reason).Should().Be((PaymentShipmentStepState.Waiting, null));
    }

    /// <summary>
    /// "Bu dekontu onayla" düz "Evet"in doğum kuralıyla, dekontun Id'siyle (§4.4, Karar 5): 3×100 + 80'lik istekte bir iptal (etkin
    /// 280); bekleyen aday dekont 280 ⇒ dekontun nedensiz <c>Waiting</c> adımı, olay küçülmeyi yazar; 200 ⇒ dekontun
    /// <c>NeedsDecision(Shortage)</c> adımı. Yeni ödeme satırı yazılmaz, olayın ödemesi dekont.
    /// </summary>
    [Fact]
    public async Task Bu_dekontu_onayla_ayni_dogum_kurali_dekontun_Idsiyle()
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;

        foreach (var (why, amount, state, reason, wire) in new (string, decimal, PaymentShipmentStepState,
                     PaymentShipmentStepReason?, string?)[]
                 {
                     ("280", 280m, PaymentShipmentStepState.Waiting, null, null),
                     ("200", 200m, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.Shortage, "shortage"),
                 })
        {
            var customer = await AddCustomerAsync(license);
            var stream = await AddStreamAsync(license, now.AddHours(-8));
            var kept = await AddOrderAsync(license, customer, stream, 100m);
            var keptToo = await AddOrderAsync(license, customer, stream, 100m);
            var cancelled = await AddOrderAsync(license, customer, stream, 100m);
            var record = await AddRequestAsync(license, customer, SessionScope(stream), [kept, keptToo, cancelled],
                now.AddHours(-7), fee: 80m, threshold: 500m, feeSetting: 80m);
            await CancelAsync(cancelled, now.AddHours(-6));
            var tx = await AddTransferAsync(license, now.AddHours(-1), amount);
            var receipt = await AddPendingReceiptAsync(license, customer, amount, now.AddHours(-2));
            (await RequestsAsync(tenant.Client, tx.Id, customer)).Receipts.Select(r => (r.PaymentId, r.Status))
                .Should().Contain((receipt, "pending"), $"{why}: ön koşul: bekleyen aday dekont");

            await ConfirmOkAsync(tenant.Client, tx.Id,
                ConfirmBody(customer, 1, [new RecordToken(record, 1)], receipt: receipt, receiptStatus: "pending"));

            var confirmed = await ConfirmedAsync(tx.Id);
            confirmed.PaymentId.Should().Be(receipt, why);
            (await WithDbAsync(db => db.Payments.AsNoTracking().CountAsync(p => p.WpfCustomerId == customer
                                                                                 || p.BankTransactionId == tx.Id)))
                .Should().Be(1, $"{why}: yeni ödeme satırı yok, ödeme dekont");
            var step = (await StepsAsync(receipt)).Should().ContainSingle($"{why}: adım dekontun Id'siyle").Subject;
            (step.State, step.Reason, step.CustomerKey).Should().Be((state, reason, customer.ToString("N")), why);
            step.Orders.Select(o => o.OrderId).Should().BeEquivalentTo(new[] { kept, keptToo }, why);
            var details = ShippingDetailsOf(confirmed);
            (details.Reason, details.Difference, confirmed.OrderSetReliable)
                .Should().Be((wire, (decimal?)null, (bool?)true), why);
            details.Shrunk.Should().Equal(reason is null ? [new Shrink(record, 100m, 1)] : Array.Empty<Shrink>(), why);
        }
    }

    /// <summary>
    /// <c>Confirmed</c> olayının <c>OrderSetReliable</c>'ı insanın seçtiği kümedendir (Karar 5; S3a Karar 9'un cevabı 2, <c>&lt;=</c>):
    /// A 200 (önce) ve B 300 (sonra), 400'lük havale. Yalnız B ⇒ true (değişmemiş küme, fazla ödeme H1'de neden değil); A+B ⇒ true
    /// (değişmemiş küme, eksik ödeme: küme istekten bilinir, <c>Shortage</c>). Varsayılan seçimin değeri yazılmaz: 300'lük havalede
    /// varsayılan seçim B'dir (değeri true olurdu), istek seçilmeden verilen "Evet"in değeri false (<c>OrderSetUnknown</c>).
    /// </summary>
    [Fact]
    public async Task Confirmed_olayinin_OrderSetReliable_degeri_secilen_kumeden()
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;

        foreach (var (why, payment, pickA, pickB, reliable, reason) in new (string, decimal, bool, bool, bool,
                     PaymentShipmentStepReason?)[]
                 {
                     ("yalnız B", 400m, false, true, true, null),
                     ("A+B", 400m, true, true, true, PaymentShipmentStepReason.Shortage),
                     ("istek seçilmedi", 300m, false, false, false, PaymentShipmentStepReason.OrderSetUnknown),
                 })
        {
            var customer = await AddCustomerAsync(license);
            var streamA = await AddStreamAsync(license, now.AddHours(-10));
            var a = await AddRequestAsync(license, customer, SessionScope(streamA),
                [await AddOrderAsync(license, customer, streamA, 200m)], now.AddHours(-9));
            var streamB = await AddStreamAsync(license, now.AddHours(-8));
            var b = await AddRequestAsync(license, customer, SessionScope(streamB),
                [await AddOrderAsync(license, customer, streamB, 300m)], now.AddHours(-7));
            var tx = await AddTransferAsync(license, now.AddHours(-1), payment);
            if (why == "istek seçilmedi")
                (await RequestsAsync(tenant.Client, tx.Id, customer)).Rows.Where(r => r.Selected).Select(r => r.RecordId)
                    .Should().Equal(new[] { b }, "ön koşul: varsayılan seçim B (değeri true olurdu)");
            var picked = new List<RecordToken>();
            if (pickA) picked.Add(new RecordToken(a, 1));
            if (pickB) picked.Add(new RecordToken(b, 1));

            await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, picked));

            (await ConfirmedAsync(tx.Id)).OrderSetReliable.Should().Be(reliable, why);
            (await StepsAsync((await PaymentOfAsync(tx.Id)).Id)).Should().ContainSingle(why).Which.Reason.Should().Be(reason, why);
        }
    }

    /// <summary>
    /// Seçim olaydan okunur (Karar 1; <c>PaymentShipmentSteps.SelectionOfAsync</c>): ödemenin en yeni <c>Confirmed</c> olayının
    /// <c>expectations[].id</c>'si, istek sırasıyla. Donmuş satırlar yalnız kira + <c>session:</c> kaydını taşır, <c>cumulative</c>
    /// seçimin tek izi olaydır. "Bu dekontu onayla" geri alınınca dekontun Id'sini taşıyan en yeni olay <c>Reverted</c>'dır (seçim
    /// taşımaz): seçim yine ilk onayınkidir. Aynı dekont başka istekle yeniden onaylanınca en yeni <c>Confirmed</c>'ın seçimi döner.
    /// Olayı olmayan ödemenin seçimi boş.
    /// </summary>
    [Fact]
    public async Task Secim_olaydan_okunur_cumulative_dahil_yeniden_onayda_en_yenisi()
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;

        var customer = await AddCustomerAsync(license);
        var stream = await AddStreamAsync(license, now.AddHours(-8));
        var leaseOrder = await AddOrderAsync(license, customer, stream, 100m);
        var lease = await AddRequestAsync(license, customer, SessionScope(stream), [leaseOrder], now.AddHours(-7));
        var cumulative = await AddRequestAsync(license, customer, PaymentRequestRules.CumulativeScope,
            [await AddOrderAsync(license, customer, stream, 100m)], now.AddHours(-6));
        var tx = await AddTransferAsync(license, now.AddHours(-1), 200m);

        await ConfirmOkAsync(tenant.Client, tx.Id,
            ConfirmBody(customer, 1, [new RecordToken(lease, 1), new RecordToken(cumulative, 1)]));

        var payment = await PaymentOfAsync(tx.Id);
        (await SelectionOfAsync(license, payment.Id)).Should().Equal(new[] { lease, cumulative }, "cumulative dahil, istek sırasıyla");
        var step = (await StepsAsync(payment.Id)).Should().ContainSingle().Subject;
        step.Reason.Should().Be(PaymentShipmentStepReason.OrderSetUnknown, "cumulative seçim: küme bilinmez");
        step.Orders.Select(o => (o.OrderId, o.RecordId)).Should().Equal(new[] { (leaseOrder, (Guid?)lease) },
            "donmuş satırlar yalnız kira + session: kaydını taşır; cumulative seçimin tek izi olay");

        // "Bu dekontu onayla", geri alma ve aynı dekontun başka istekle yeniden onayı: en yeni olayın seçimi.
        var other = await AddCustomerAsync(license);
        var firstStream = await AddStreamAsync(license, now.AddHours(-10));
        var firstRecord = await AddRequestAsync(license, other, SessionScope(firstStream),
            [await AddOrderAsync(license, other, firstStream, 100m)], now.AddHours(-9));
        var secondStream = await AddStreamAsync(license, now.AddHours(-8));
        var secondRecord = await AddRequestAsync(license, other, SessionScope(secondStream),
            [await AddOrderAsync(license, other, secondStream, 100m)], now.AddHours(-7));
        var receiptTx = await AddTransferAsync(license, now.AddHours(-1), 100m);
        var receipt = await AddPendingReceiptAsync(license, other, 100m, now.AddHours(-2));

        await ConfirmOkAsync(tenant.Client, receiptTx.Id,
            ConfirmBody(other, 1, [new RecordToken(firstRecord, 1)], receipt: receipt, receiptStatus: "pending"));
        (await SelectionOfAsync(license, receipt)).Should().Equal(new[] { firstRecord }, "ön koşul: ilk onayın seçimi");
        (await RevertOkAsync(tenant.Client, receiptTx.Id, 2)).Decision.Should().Be("unmatched", "ön koşul: onay geri alındı");
        (await WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
                .Where(e => e.PaymentId == receipt)
                .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                .Select(e => e.Action)
                .FirstAsync()))
            .Should().Be(BankDecisionActions.Reverted, "ön koşul: dekontun Id'sini taşıyan en yeni olay geri almanınki");
        (await SelectionOfAsync(license, receipt)).Should().Equal(new[] { firstRecord },
            "geri almanın olayı seçim taşımaz: seçim en yeni Confirmed olayından");
        var rows = (await RequestsAsync(tenant.Client, receiptTx.Id, other)).Rows;
        await ConfirmOkAsync(tenant.Client, receiptTx.Id,
            ConfirmBody(other, 3, [new RecordToken(secondRecord, rows.Single(r => r.RecordId == secondRecord).Version)],
                receipt: receipt, receiptStatus: "pending"));

        (await WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
                .CountAsync(e => e.PaymentId == receipt && e.Action == BankDecisionActions.Confirmed)))
            .Should().Be(2, "ön koşul: dekontun iki Confirmed olayı");
        (await SelectionOfAsync(license, receipt)).Should().Equal(new[] { secondRecord }, "yeniden onayda en yenisi");
        (await SelectionOfAsync(license, Guid.NewGuid())).Should().BeEmpty("olayı olmayan ödeme");
    }

    /// <summary>
    /// Güncel borç seçimin birimlerinin kalanlarından, çift sayım yok (Karar 5; <c>ConfirmUnits</c>, S3b Karar 8): aynı kapsamın
    /// <c>Delivered</c> 380'i ve ondan yeni <c>Unconfirmed</c> hatırlatması (380) birlikte seçilip 380 ödenince adım nedensiz (borç
    /// 760 değil). A 200 (önce) ve B 300 (sonra), 400: A+B ⇒ <c>Shortage</c> (borç 500), yalnız B ⇒ nedensiz. Alıcı-öder sorusunun
    /// ürün toplamı da birim başına (Karar 6): alıcı ödemeli kişide ücretsiz 300'lük istek ve ondan yeni hatırlatması, 300'lük
    /// havale, bugünkü eşik 500 ⇒ <c>RecipientPays</c> (kayıt başına toplam 600 eşiği geçip soruyu yutardı).
    /// </summary>
    [Fact]
    public async Task Guncel_borc_secimin_birimlerinden_cift_sayim_yok()
    {
        var (tenant, license) = await EnabledLicenseAsync();
        var now = DateTimeOffset.UtcNow;
        await SetShippingAsync(license, 500m, 80m);

        // Aynı kapsamın Delivered'ı ve ondan yeni Unconfirmed hatırlatması: tek birim.
        foreach (var (why, fee, flag, payment, reason) in new (string, decimal, bool, decimal, PaymentShipmentStepReason?)[]
                 {
                     ("Delivered 380 + ondan yeni Unconfirmed 380", 80m, false, 380m, null),
                     ("alıcı ödemeli, ücretsiz 300 + ondan yeni hatırlatması", 0m, true, 300m, PaymentShipmentStepReason.RecipientPays),
                 })
        {
            var customer = await AddCustomerAsync(license);
            if (flag) await SetRecipientPaysAsync(customer);
            var stream = await AddStreamAsync(license, now.AddHours(-8));
            var orders = new List<Guid>();
            for (var i = 0; i < 3; i++) orders.Add(await AddOrderAsync(license, customer, stream, 100m));
            var delivered = await AddRequestAsync(license, customer, SessionScope(stream), orders, now.AddHours(-7),
                fee: fee, threshold: fee > 0m ? 500m : null, feeSetting: fee > 0m ? 80m : null);
            var reminder = await AddRequestAsync(license, customer, SessionScope(stream), orders, now.AddHours(-6),
                fee: fee, threshold: fee > 0m ? 500m : null, feeSetting: fee > 0m ? 80m : null,
                state: PaymentRequestState.Unconfirmed);
            var tx = await AddTransferAsync(license, now.AddHours(-1), payment);
            (await RequestsAsync(tenant.Client, tx.Id, customer)).Rows.Select(r => r.RecordId)
                .Should().BeEquivalentTo(new[] { delivered, reminder }, $"{why}: ön koşul: ikisi de listede");

            await ConfirmOkAsync(tenant.Client, tx.Id,
                ConfirmBody(customer, 1, [new RecordToken(delivered, 1), new RecordToken(reminder, 1)]));

            (await StepsAsync((await PaymentOfAsync(tx.Id)).Id)).Should().ContainSingle(why).Which.Reason.Should().Be(reason, why);
        }

        // İki kapsam: borç birimlerin kalanlarının toplamı.
        foreach (var (why, pickA, reason) in new (string, bool, PaymentShipmentStepReason?)[]
                 {
                     ("A+B, borç 500", true, PaymentShipmentStepReason.Shortage),
                     ("yalnız B, borç 300", false, null),
                 })
        {
            var customer = await AddCustomerAsync(license);
            var streamA = await AddStreamAsync(license, now.AddHours(-10));
            var a = await AddRequestAsync(license, customer, SessionScope(streamA),
                [await AddOrderAsync(license, customer, streamA, 200m)], now.AddHours(-9));
            var streamB = await AddStreamAsync(license, now.AddHours(-8));
            var b = await AddRequestAsync(license, customer, SessionScope(streamB),
                [await AddOrderAsync(license, customer, streamB, 300m)], now.AddHours(-7));
            var tx = await AddTransferAsync(license, now.AddHours(-1), 400m);
            var picked = pickA ? new[] { new RecordToken(a, 1), new RecordToken(b, 1) } : new[] { new RecordToken(b, 1) };

            await ConfirmOkAsync(tenant.Client, tx.Id, ConfirmBody(customer, 1, picked));

            (await StepsAsync((await PaymentOfAsync(tx.Id)).Id)).Should().ContainSingle(why).Which.Reason.Should().Be(reason, why);
        }
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private sealed record Tenant(HttpClient Client, Guid CustomerId);

    /// <summary>Olayın küçülme izinin bir kaydı (<c>{id, amount, dropped}</c>).</summary>
    private sealed record Shrink(Guid Id, decimal Amount, int Dropped);

    /// <summary><c>Confirmed</c> olayının kargo alanları: doğum nedeni (küçük harf), küçülme izi, fark.</summary>
    private sealed record ShippingDetails(string? Reason, IReadOnlyList<Shrink>? Shrunk, decimal? Difference);

    /// <summary>Kiracı ve <c>enabled</c> lisansı; kapının gerçek hâli iddia edilir.</summary>
    private async Task<(Tenant Tenant, Guid License)> EnabledLicenseAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var license = await AddLicenseAsync(customerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        return (new Tenant(client, customerId), license);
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
                Id = id, CustomerId = customerId, LicenseKey = $"LDK-DOGUM-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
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

    /// <summary>Lisansın bugünkü kargo ayarı (kaydeder; satır yoksa sürüm 1).</summary>
    private Task SetShippingAsync(Guid license, decimal threshold, decimal fee) =>
        WithDbAsync(async db =>
        {
            var current = await LicenseShippingSettingsStore.ReadAsync(db, license, CancellationToken.None);
            (await LicenseShippingSettingsStore.WriteAsync(db, license, current.Version, threshold, fee,
                    LicenseShippingSettings.UpdatedByCli, DateTimeOffset.UtcNow, CancellationToken.None))
                .Should().BeOfType<LicenseShippingSettingsStore.Written>("ön koşul: bugünkü kargo ayarı yazıldı");
        });

    /// <summary>Müşteri kaydı (kaydeder): üretilmiş kullanıcı adı; <paramref name="shape"/> grup gibi alanları verir.</summary>
    private async Task<Guid> AddCustomerAsync(Guid license, string platform = Platform,
        Action<WpfCustomerProjection>? shape = null)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            var customer = new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = platform, Username = $"alici_{Guid.NewGuid():N}",
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            shape?.Invoke(customer);
            db.WpfCustomerProjections.Add(customer);
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Aynı kişinin IG ve TT satırı (aynı grup; kaydeder).</summary>
    private async Task<(Guid Ig, Guid Tt)> GroupedPersonAsync(Guid license)
    {
        var group = $"G-{Guid.NewGuid():N}";
        return (await AddCustomerAsync(license, "instagram", c => c.GroupId = group),
            await AddCustomerAsync(license, "tiktok", c => c.GroupId = group));
    }

    /// <summary>Müşterinin alıcı ödemeli bayrağı (masaüstünün yapışkan bayrağı, kendi damgasıyla; kaydeder).</summary>
    private Task SetRecipientPaysAsync(Guid customer) =>
        WithDbAsync(async db =>
        {
            var projection = await db.WpfCustomerProjections.SingleAsync(p => p.Id == customer);
            projection.RecipientPaysActive = true;
            projection.RecipientPaysChangedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });

    private async Task<Guid> AddStreamAsync(Guid license, DateTimeOffset startedAt)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = license, StartedAt = startedAt, UpdatedAt = startedAt });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Müşterinin yayındaki basılmış, iptal edilmemiş siparişi (kaydeder).</summary>
    private async Task<Guid> AddOrderAsync(Guid license, Guid customer, Guid stream, decimal price)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-9);
        await WithDbAsync(async db =>
        {
            db.Orders.Add(new Order
            {
                Id = id, LicenseId = license, SessionId = stream, CustomerId = customer.ToString("N"), Platform = Platform,
                Username = $"u_{id:N}", Price = price, AddedAt = at, PrintedAt = at, UpdatedAt = at,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>İstekten sonra iptal (kaydeder; iptal damgasıyla).</summary>
    private Task CancelAsync(Guid order, DateTimeOffset at) =>
        WithDbAsync(async db =>
        {
            var o = await db.Orders.SingleAsync(x => x.Id == order);
            o.CancelledAt = at;
            o.CancelSetAt = at;
            await db.SaveChangesAsync();
        });

    /// <summary>Yayının kira kapsamı (<c>session:</c> + "N" hex).</summary>
    private static string SessionScope(Guid stream) => $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";

    /// <summary>Kira kaydı (kaydeder; sürüm 1): ürün toplamı siparişlerin bugünkü fiyatlarının toplamı ve istekteki fiyatlar onlar
    /// (değişmemiş küme); <paramref name="fee"/> istekte istenen kargo ücreti (TBB = PT + ücret; 0: ücretsiz istek), net tutar TBB
    /// (bakiyeden düşülen yok); istekteki kargo ayarı <paramref name="threshold"/> ve <paramref name="feeSetting"/> (boş: istekte
    /// kargo kapalı), istekte alıcı-öder false. Üyeler verilmezse yalnız sahip.</summary>
    private async Task<Guid> AddRequestAsync(Guid license, Guid owner, string scope, IReadOnlyList<Guid> orders, DateTimeOffset at,
        decimal fee = 0m, decimal? threshold = null, decimal? feeSetting = null,
        PaymentRequestState state = PaymentRequestState.Delivered, IReadOnlyList<Guid>? members = null)
    {
        var id = Guid.NewGuid();
        var personKey = PaymentPersonKey.ForCanonical(owner, null);
        await WithDbAsync(async db =>
        {
            var prices = await db.Orders.Where(o => orders.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Price);
            var productTotal = prices.Values.Sum();
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = owner.ToString("N"), ReplicaId = Guid.NewGuid(),
                Kind = PaymentRequestKind.Lease, State = state, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at,
                Version = 1, ProductTotal = productTotal, TotalBeforeBalance = productTotal + fee, NetAmount = productTotal + fee,
                AppliedAmount = 0m, FullyFromBalance = false, ShippingThresholdAtRequest = threshold,
                ShippingFeeAtRequest = feeSetting, RecipientPaysAtRequest = false,
                LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration, FinishedAt = at.AddMinutes(1),
                Members = (members ?? [owner])
                    .Select(m => new PaymentRequestMember { LicenseId = license, WpfCustomerId = m.ToString("N"), ScopeKey = scope })
                    .ToList(),
                RecordOrders = orders
                    .Select(o => new PaymentRequestRecordOrder { LicenseId = license, OrderId = o, PriceAtRequest = prices[o] })
                    .ToList(),
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Gelen hareket ve <c>Awaiting</c> eşleşme satırı (kaydeder): revizyon 1, öneri yok, kişi düzeyi sürüm.</summary>
    private async Task<BankTransaction> AddTransferAsync(Guid license, DateTimeOffset occurredAt, decimal amount)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
            OccurredAt = occurredAt, Description = $"EFT {Guid.NewGuid():N}", TransactionCode = "FT", FetchedAt = occurredAt,
        };
        var match = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Layer = PaymentMatchLayer.None, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
            DecidedVia = BankDecisionSurface.Sink, MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = occurredAt,
            UpdatedAt = occurredAt,
        };
        await WithDbAsync(async db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(match);
            await db.SaveChangesAsync();
        });
        return tx;
    }

    /// <summary>Müşterinin bekleyen dekontu (kaydeder): havalenin aday dekontu (aynı tutar, ±2 gün). Id'si döner.</summary>
    private async Task<Guid> AddPendingReceiptAsync(Guid license, Guid customer, decimal amount, DateTimeOffset paidAt)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = license, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
                Status = PaymentStatus.Pending, WpfCustomerId = customer, CreatedAt = paidAt, UpdatedAt = paidAt,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    /// <summary>Hareketi onaylatan tek ödeme (<c>BankTransactionId</c>): banka satırı ya da "Bu dekontu onayla"nın dekontu.</summary>
    private Task<Payment> PaymentOfAsync(Guid txId) =>
        WithDbAsync(db => db.Payments.AsNoTracking().SingleAsync(p => p.BankTransactionId == txId));

    /// <summary>Hareketin en yeni <c>Confirmed</c> olayı.</summary>
    private Task<BankDecisionEvent> ConfirmedAsync(Guid txId) =>
        WithDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.TxId == txId && e.Action == BankDecisionActions.Confirmed)
            .OrderByDescending(e => e.CreatedAt)
            .FirstAsync());

    /// <summary>Ödemenin kargo adımları, donmuş siparişleriyle.</summary>
    private Task<List<PaymentShipmentStep>> StepsAsync(Guid paymentId) =>
        WithDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Include(s => s.Orders)
            .Where(s => s.PaymentId == paymentId).ToListAsync());

    /// <summary>Ödemenin onayda seçilen kayıtları, olaydan (<see cref="PaymentShipmentSteps.SelectionOfAsync"/>).</summary>
    private Task<IReadOnlyList<Guid>> SelectionOfAsync(Guid license, Guid paymentId) =>
        WithDbAsync(db => PaymentShipmentSteps.SelectionOfAsync(db, license, paymentId, CancellationToken.None));

    /// <summary>Kişinin beklentileri, okuyucudan (kayıt olguları ve tahsis görüntüsü).</summary>
    private async Task<PersonExpectations> ReadAsync(Guid license, Guid customer, decimal payment)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>()
            .ReadAsync(license, customer, payment, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    /// <summary><c>Confirmed</c> olayının kargo alanları; küçülme izinin anahtarları telin sırasıyla sabit (<c>id</c>,
    /// <c>amount</c>, <c>dropped</c>). Anahtarların varlığı ve sırası <see cref="BankConfirmTests"/>'te sabitlenir.</summary>
    private static ShippingDetails ShippingDetailsOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        var shrunk = root.GetProperty("shrunk");
        var difference = root.GetProperty("difference");
        return new ShippingDetails(
            root.GetProperty("shippingReason").GetString(),
            shrunk.ValueKind == JsonValueKind.Null
                ? null
                : shrunk.EnumerateArray()
                    .Select(x =>
                    {
                        x.EnumerateObject().Select(p => p.Name).Should().Equal("id", "amount", "dropped");
                        return new Shrink(x.GetProperty("id").GetGuid(), x.GetProperty("amount").GetDecimal(),
                            x.GetProperty("dropped").GetInt32());
                    })
                    .ToList(),
            difference.ValueKind == JsonValueKind.Null ? null : difference.GetDecimal());
    }

    /// <summary>"Evet"in gövdesi: müşteri seçicinin hex'iyle, istek kimliği üretilir; dekont kolu verilmezse düz "Evet".</summary>
    private static object ConfirmBody(Guid customer, int revision, IReadOnlyList<RecordToken> requests, Guid? receipt = null,
        string? receiptStatus = null) =>
        new
        {
            wpfCustomerId = customer.ToString("N"),
            decisionRevision = revision,
            requestId = Guid.NewGuid(),
            receiptPaymentId = receipt,
            receiptStatus,
            paymentRequests = requests.Select(r => new { id = r.Id, version = r.Version }).ToArray(),
        };

    private static async Task ConfirmOkAsync(HttpClient client, Guid txId, object body)
    {
        var resp = await client.PostAsJsonAsync($"{Route}/{txId}/confirm", body);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Onayın geri alınması (yanlış müşteri), ekranda görülen revizyonla; yanıtı döner.</summary>
    private static async Task<BankRevertResultDto> RevertOkAsync(HttpClient client, Guid txId, int revision)
    {
        var resp = await client.PostAsJsonAsync($"{Route}/{txId}/revert",
            new { reason = "wrong-customer", decisionRevision = revision, requestId = Guid.NewGuid() });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankRevertResultDto>())!;
    }

    /// <summary>Seçilen kişinin istekleri; müşteri Id'si seçicinin verdiği gibi hex ("N").</summary>
    private static async Task<BankRequestsDto> RequestsAsync(HttpClient client, Guid txId, Guid customer)
    {
        var resp = await client.GetAsync($"{Route}/{txId}/requests?wpfCustomerId={customer:N}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankRequestsDto>())!;
    }

    /// <summary>Kaydın "Evet" listesindeki satırı (sürüm, etkin tutar, kalan).</summary>
    private static async Task<BankRequestRowDto> RequestRowAsync(HttpClient client, Guid txId, Guid customer, Guid record) =>
        (await RequestsAsync(client, txId, customer)).Rows.Should().ContainSingle(r => r.RecordId == record, "ön koşul: kayıt listede")
        .Subject;
}
