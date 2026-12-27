using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Privacy;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// Gönderici kimliği tablosu ve kampanyanın kopya sütunları (spec 2026-12-25 §6.2, §6.3). Kimlik Netgsm hesabına
/// bağlı yaşar ve onunla silinir: ayrılış temizliği de KVKK silmesi de (lisans → hesap) kimliği götürür, amaç bitince
/// kişisel veri kalmaz.
/// </summary>
public sealed class SmsSenderIdentitySchemaTests
{
    /// <summary>SQL Server sağlayıcısının tasarım modeli; bağlantı açmaz (kalıp: <see cref="SmsOptOutSchemaTests"/>).
    /// CHECK kısıtı ilişkisel üst veri: çalışma zamanı modelinde okunamaz.</summary>
    private static IModel SqlServerDesignModel()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer("Server=model-okuma;Database=yok").Options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    [Fact]
    public void Kimlik_hesaba_bagli_ve_hesapla_silinir()
    {
        var identity = SqlServerDesignModel().FindEntityType(typeof(SmsSenderIdentity))!;

        identity.FindPrimaryKey()!.Properties.Select(p => p.Name)
            .Should().Equal([nameof(SmsSenderIdentity.NetgsmAccountId)], "hesap başına bir satır");
        var fk = identity.GetForeignKeys().Should().ContainSingle("tek yabancı anahtar: Netgsm hesabı").Subject;
        fk.PrincipalEntityType.ClrType.Should().Be(typeof(NetgsmAccount));
        fk.DeleteBehavior.Should().Be(DeleteBehavior.Cascade, "hesap silinince kimlik de gider");
        fk.Properties.Select(p => p.Name).Should().Equal(nameof(SmsSenderIdentity.NetgsmAccountId));
    }

    [Fact]
    public void Kimlik_sutunlari()
    {
        var identity = SqlServerDesignModel().FindEntityType(typeof(SmsSenderIdentity))!;

        var kind = identity.FindProperty(nameof(SmsSenderIdentity.Kind))!;
        kind.GetProviderClrType().Should().Be(typeof(string), "admin SQL'inde Tacir okunur, 1 değil");
        kind.GetMaxLength().Should().Be(16);

        var columns = identity.GetProperties()
            .Where(p => p.Name is not (nameof(SmsSenderIdentity.NetgsmAccountId) or nameof(SmsSenderIdentity.Kind)
                or nameof(SmsSenderIdentity.UpdatedAt)))
            .ToDictionary(p => p.Name, p => (p.GetMaxLength(), p.IsNullable));
        columns.Should().BeEquivalentTo(new Dictionary<string, (int?, bool)>
        {
            [nameof(SmsSenderIdentity.MersisNo)] = (16, true),
            [nameof(SmsSenderIdentity.FullName)] = (50, true),
            [nameof(SmsSenderIdentity.Vkn)] = (10, true),
            // Depodaki her TCKN şifreli metni sütunuyla aynı sınır.
            [nameof(SmsSenderIdentity.TcknProtected)] = (TcknProtector.ProtectedMaxLength, true),
            [nameof(SmsSenderIdentity.ContactPhone)] = (16, false),
            [nameof(SmsSenderIdentity.BrandCode)] = (16, false),
        });
    }

    [Fact]
    public void Ture_gore_zorunlu_alanlar_kisitta()
    {
        SqlServerDesignModel().FindEntityType(typeof(SmsSenderIdentity))!.GetCheckConstraints()
            .Should().ContainSingle(c => c.Name == "CK_SmsSenderIdentities_Kind")
            .Which.Sql.Should().Be(
                "([Kind] = N'Tacir' AND [MersisNo] IS NOT NULL)"
                + " OR ([Kind] = N'Esnaf' AND [FullName] IS NOT NULL AND ([Vkn] IS NOT NULL OR [TcknProtected] IS NOT NULL))",
                "tacir MERSİS'le, esnaf ad soyad ve VKN ya da TCKN ile tanıtılır (m.8/3)");
    }

    [Fact]
    public void Kampanya_kopya_sutunlari()
    {
        var model = SqlServerDesignModel();
        var campaign = model.FindEntityType(typeof(SmsCampaign))!;

        var label = campaign.FindProperty(nameof(SmsCampaign.NatureLabel))!;
        label.IsNullable.Should().BeTrue("bu sütundan önce açılmış kampanyada kopya yok");
        label.GetMaxLength().Should().Be(16);

        var line = campaign.FindProperty(nameof(SmsCampaign.SenderIdentityLine))!;
        line.IsNullable.Should().BeTrue("bu sütundan önce açılmış kampanyada kopya yok");
        line.GetMaxLength().Should().Be(120);

        var brand = campaign.FindProperty(nameof(SmsCampaign.SenderBrandCode))!;
        brand.IsNullable.Should().BeTrue("bu sütundan önce açılmış kampanyada kopya yok");
        brand.GetMaxLength().Should().Be(16).And.Be(
            model.FindEntityType(typeof(NetgsmAccount))!.FindProperty(nameof(NetgsmAccount.BrandCode))!.GetMaxLength(),
            "değer hesabın markasından kopyalanıyor");
    }
}
