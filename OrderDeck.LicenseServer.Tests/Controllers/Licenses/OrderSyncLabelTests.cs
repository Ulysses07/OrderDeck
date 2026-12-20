using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

public class OrderSyncLabelTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public OrderSyncLabelTests(ApiFactory f) => _factory = f;

    private sealed record Seeded(HttpClient Client, Guid LicenseId, Guid ConversationId, Guid WpfCustomerId);

    private async Task<Seeded> SeedAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-ORDL-" + Guid.NewGuid().ToString("N"),
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);

        var wpfCustomerId = Guid.NewGuid();
        var phone = TestPhone.NewE164();
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = wpfCustomerId,
            LicenseId = license.Id,
            Platform = "youtube",
            Username = "ayse",
            Phone = phone,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        var convo = new WaConversation
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            CustomerPhone = phone[1..], // WhatsApp biçimi: başında + yok
            PhoneNumberId = "PNID_1",
            Status = "open",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.WaConversations.Add(convo);

        var label = new WaLabel
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            Name = "Yeni sipariş",
            Color = "#eab308",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.WaLabels.Add(label);
        db.WaLabelRules.Add(new WaLabelRule
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            EventKey = WaLabelEvent.OrderReceived,
            WaLabelId = label.Id,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await db.SaveChangesAsync();
        return new Seeded(client, license.Id, convo.Id, wpfCustomerId);
    }

    private async Task<int> LabelCountAsync(Guid conversationId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.WaConversationLabels.CountAsync(x => x.ConversationId == conversationId);
    }

    private static object Body(Guid wpfCustomerId, DateTimeOffset? printedAt, bool isShippingFee = false) => new
    {
        catalogAware = false,
        orders = new[]
        {
            new
            {
                id = Guid.NewGuid(),
                sessionId = (Guid?)null,
                customerId = wpfCustomerId.ToString("N"),
                platform = "youtube",
                username = "ayse",
                displayName = "Ayşe K.",
                messageText = "A12",
                code = "A12",
                price = 250m,
                addedAt = DateTimeOffset.UtcNow,
                printedAt,
                cancelledAt = (DateTimeOffset?)null,
                cancelReason = (string?)null,
                isShippingFee,
                isBackupPromoted = false,
                isTentativeBackup = false,
                productId = (Guid?)null,
                productVariantId = (Guid?)null,
            }
        }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IlkBasilmisSatis_GeriAlmaAraGonderimi_BildirimVeEtiketUretmez(bool replayUndo)
    {
        var s = await SeedAsync();
        var shopper = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var username = shopper.ToString("N")[..10];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Shoppers.Add(new OrderDeck.LicenseServer.Domain.Shopper
        {
            Id = shopper, Phone = TestPhone.NewE164(), NotificationsEnabledOrders = true,
            CreatedAt = now, UpdatedAt = now,
        });
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper, LicenseId = s.LicenseId, WpfCustomerId = s.WpfCustomerId,
            Platform = "youtube", Username = username, JoinedAt = now,
        });
        await db.SaveChangesAsync();
        _factory.Push.Clear();

        var replicaId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var shipmentId = Guid.NewGuid();
        var customerId = s.WpfCustomerId.ToString("N");
        var url = $"/api/v1/licenses/{s.LicenseId}";
        async Task SendAsync(bool undo, DateTimeOffset? cancelledAt)
        {
            using var response = await s.Client.PostAsJsonAsync($"{url}/orders/sync", new
            {
                replicaId, protocol = 2, seenMode = 0, format = 2, catalogAware = true,
                orders = new[] { new
                {
                    id, customerId, platform = "youtube", username, messageText = "", price = 100m,
                    shipmentId, addedAt = now, printedAt = now, replayUndo = undo,
                    cancelledAt, cancelReason = cancelledAt is null ? null : "customer",
                    cancelledAfterShipment = cancelledAt is not null,
                } },
            });
            response.EnsureSuccessStatusCode();
        }

        await SendAsync(replayUndo, null);
        await SendAsync(replayUndo, null);
        if (replayUndo)
        {
            using var response = await s.Client.PostAsJsonAsync($"{url}/shipments/sync", new
            {
                replicaId, protocol = 2, seenMode = 0,
                shipments = new[] { new { id = shipmentId, customerId, status = "shipped",
                    cumulativeAmount = 100m, createdAt = now, shippedAt = now.AddSeconds(1) } },
            });
            response.EnsureSuccessStatusCode();
            await SendAsync(false, now.AddSeconds(2));
        }
        var saved = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id);
        saved.ShipmentId.Should().Be(shipmentId);
        saved.PrintedAt.Should().NotBeNull();
        saved.CancelledAt.HasValue.Should().Be(replayUndo);
        var expected = replayUndo ? 0 : 1;
        using var checks = new FluentAssertions.Execution.AssertionScope();
        _factory.Push.Sent.Should().HaveCount(expected);
        _factory.Push.SentToShoppers.Should().HaveCount(expected);
        (await LabelCountAsync(s.ConversationId)).Should().Be(expected);
    }

    [Fact]
    public async Task A_new_printed_order_labels_the_conversation()
    {
        var s = await SeedAsync();

        var resp = await s.Client.PostAsJsonAsync(
            $"/api/v1/licenses/{s.LicenseId}/orders/sync",
            Body(s.WpfCustomerId, printedAt: DateTimeOffset.UtcNow));
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await LabelCountAsync(s.ConversationId)).Should().Be(1);
    }

    /// <summary>
    /// Kargo ücreti satırı sipariş değildir — push bildirimi de onu saymıyor.
    /// Etiket ikinci bir "gerçek satış" tanımı üretmemeli.
    /// </summary>
    [Fact]
    public async Task A_shipping_fee_row_is_not_an_order()
    {
        var s = await SeedAsync();

        var resp = await s.Client.PostAsJsonAsync(
            $"/api/v1/licenses/{s.LicenseId}/orders/sync",
            Body(s.WpfCustomerId, printedAt: DateTimeOffset.UtcNow, isShippingFee: true));

        // Sync'in GERÇEKTEN çalıştığını da doğrula: 0 etiket, istek reddedilmiş
        // olsaydı da çıkardı — o zaman test filtreyi değil hatayı ölçerdi.
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await LabelCountAsync(s.ConversationId)).Should().Be(0);
    }

    /// <summary>
    /// A5b: eski sürüm birleştirmeden sonra da kopyanın Id'siyle gönderir; kopyanın
    /// telefonu yok. Etiket kuralı çözülmüş (asıl kayıt) Id'yle telefona ulaşmalı —
    /// yoksa birleşmiş her kişinin siparişi sessizce etiketsiz kalırdı.
    /// </summary>
    [Fact]
    public async Task Kopya_Idsiyle_gelen_siparis_asil_kaydin_sohbetini_etiketler()
    {
        var s = await SeedAsync();
        var aliasId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = aliasId,
                LicenseId = s.LicenseId,
                Platform = "youtube",
                Username = "Ayse",
                MergedIntoId = s.WpfCustomerId,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var resp = await s.Client.PostAsJsonAsync(
            $"/api/v1/licenses/{s.LicenseId}/orders/sync",
            Body(aliasId, printedAt: DateTimeOffset.UtcNow));

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await LabelCountAsync(s.ConversationId)).Should().Be(1);
    }

    [Fact]
    public async Task An_unprinted_order_is_not_an_event_yet()
    {
        var s = await SeedAsync();

        var resp = await s.Client.PostAsJsonAsync(
            $"/api/v1/licenses/{s.LicenseId}/orders/sync",
            Body(s.WpfCustomerId, printedAt: null));

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await LabelCountAsync(s.ConversationId)).Should().Be(0);
    }
}
