using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// Ret kodunun sütunu. Kod base62: büyük ve küçük harf farklı kodlardır.
/// SQL Server'ın varsayılan karşılaştırması harf duyarsız olduğu için sütun
/// ikili karşılaştırma taşımazsa arama da tekillik de <c>abcdefgh</c> ile
/// <c>ABCDEFGH</c>'yi aynı sayar.
/// </summary>
public sealed class SmsOptOutSchemaTests
{
    /// <summary>SQL Server sağlayıcısının tasarım modeli; bağlantı açmaz
    /// (kalıp: <c>BankModelTests.SqlServerDesignModel</c>).</summary>
    private static IModel SqlServerDesignModel()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer("Server=model-okuma;Database=yok").Options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    [Fact]
    public void Kod_sutunu_harf_duyarli_tekil_ve_8_karakter()
    {
        var recipient = SqlServerDesignModel().FindEntityType(typeof(SmsCampaignRecipient))!;
        var code = recipient.FindProperty(nameof(SmsCampaignRecipient.OptOutCode))!;

        code.IsNullable.Should().BeTrue("kod gönderim işinde, talep anında atanır");
        code.GetMaxLength().Should().Be(8);
        code.GetCollation().Should().Be("Latin1_General_100_BIN2");

        var index = recipient.GetIndexes().Single(i =>
            i.Properties.Count == 1 && i.Properties[0].Name == nameof(SmsCampaignRecipient.OptOutCode));
        index.IsUnique.Should().BeTrue();
        index.GetFilter().Should().Be("[OptOutCode] IS NOT NULL");
    }

    [Fact]
    public void Ret_zamani_ve_gonderici_basligi_sutunlari()
    {
        var model = SqlServerDesignModel();

        model.FindEntityType(typeof(SmsCampaignRecipient))!
            .FindProperty(nameof(SmsCampaignRecipient.OptedOutAt))!.IsNullable.Should().BeTrue();

        var header = model.FindEntityType(typeof(SmsCampaign))!
            .FindProperty(nameof(SmsCampaign.SenderHeader))!;
        header.IsNullable.Should().BeTrue("eski kampanyalarda başlık yok");
        header.GetMaxLength().Should().Be(11, "NetgsmAccount.Header ile aynı sınır");
    }
}
