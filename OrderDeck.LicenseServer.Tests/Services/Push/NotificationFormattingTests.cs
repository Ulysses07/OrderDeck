using FluentAssertions;
using OrderDeck.LicenseServer.Controllers.Licenses;
using OrderDeck.LicenseServer.Services.Push;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Push;

/// <summary>
/// Push notification title/body formatlama saf unit testleri — controller'a
/// hit etmeden helper'ları direkt çağırır.
/// </summary>
public class NotificationFormattingTests
{
    // KVKK karar 9 (banka havalesi spec'i 2026-10-10 §6): yayıncının "Yeni dekont" bildirimi kilit ekranına ve FCM'ye
    // ödeyen adı ve tutar taşımaz; gövde yalnız sayıdır, ayrıntı uygulamada.
    [Fact]
    public void Tek_dekont_govdesi_1_yeni_dekont()
    {
        var (title, body) = LicensesPaymentsSyncController.BuildPaymentNotification(1);

        title.Should().Be("Yeni dekont");
        // Sahip kararı (S3c PR'ı, soru 1 = 2): tek dekontta gövde başlığı tekrarlamaz, çoklu biçimle aynı.
        body.Should().Be("1 yeni dekont");
    }

    [Fact]
    public void Cok_dekont_yalniz_sayi()
    {
        var (title, body) = LicensesPaymentsSyncController.BuildPaymentNotification(3);

        title.Should().Be("Yeni dekont");
        body.Should().Be("3 yeni dekont");

        var zero = () => BroadcasterPushTexts.NewReceiptBody(0);
        zero.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Order_batch_always_renders_count_and_total()
    {
        var (title, body) = LicensesSessionsSyncController.BuildOrderNotification(
            new[] { 50m, 100m, 75.25m });

        title.Should().Be("Yeni sipariş");
        body.Should().Contain("3 yeni sipariş").And.Contain("225,25");
    }
}
