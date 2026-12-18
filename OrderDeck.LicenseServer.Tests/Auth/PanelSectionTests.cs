using System.Globalization;
using FluentAssertions;
using OrderDeck.LicenseServer.Services.Auth;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>
/// Dokuz bölüm anahtarı ile maske arasındaki sözlük. Bitler ve sıra kalıcıdır:
/// veritabanındaki sayılar bu değerlere göre yazılır.
/// </summary>
public class PanelSectionTests
{
    private static readonly string[] Ordered =
    [
        "payments", "orders", "catalog", "stock", "customers",
        "whatsapp", "announcements", "reports", "returns",
    ];

    [Fact]
    public void DokuzAnahtar_512Kume_Kayipsiz()
    {
        // Bitler sabit — sonradan değişirse kayıtlı maskeler başka bölümü açar.
        ((int)PanelSection.Payments).Should().Be(1);
        ((int)PanelSection.Orders).Should().Be(2);
        ((int)PanelSection.Catalog).Should().Be(4);
        ((int)PanelSection.Stock).Should().Be(8);
        ((int)PanelSection.Customers).Should().Be(16);
        ((int)PanelSection.WhatsApp).Should().Be(32);
        ((int)PanelSection.Announcements).Should().Be(64);
        ((int)PanelSection.Reports).Should().Be(128);
        ((int)PanelSection.Returns).Should().Be(256);
        ((int)PanelSection.None).Should().Be(0);
        ((int)PanelSection.All).Should().Be(511);

        for (var mask = 0; mask <= 511; mask++)
        {
            var expected = Ordered.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
            var keys = PanelSections.Keys((PanelSection)mask);
            keys.Should().Equal(expected, $"maske {mask} sabit sırayla dönmeli");

            PanelSections.TryParse(keys, out var parsed).Should().BeTrue($"maske {mask}");
            ((int)parsed).Should().Be(mask);

            // Gelen dizinin sırası sonucu değiştirmez.
            PanelSections.TryParse(Enumerable.Reverse(keys).ToArray(), out var reversed).Should().BeTrue();
            ((int)reversed).Should().Be(mask);
        }

        PanelSections.Keys((PanelSection)12).Should().Equal("catalog", "stock");
        PanelSections.Keys(PanelSection.All).Should().Equal(Ordered);

        // Boş dizi geçerli bir seçimdir: hiçbir bölüm açık değil.
        PanelSections.TryParse([], out var empty).Should().BeTrue();
        empty.Should().Be(PanelSection.None);

        // Bilinmeyen bitler izin sayılmaz.
        PanelSections.Keys((PanelSection)512).Should().BeEmpty();
        PanelSections.Keys((PanelSection)(512 | 4)).Should().Equal("catalog");
    }

    /// <summary>
    /// Kayıtlı ham maske izin sözlüğüne yalnız <see cref="PanelAccess.FromMask"/> üzerinden girer: null, negatif ve
    /// 511'i aşan değer (eski yazıcı, CHECK öncesi satır, bellekteki bozuk değer) hiçbir bölüm açmaz; "hepsi" sayılmaz.
    /// </summary>
    [Fact]
    public void GecersizMaske_HicbirBolumAcmaz()
    {
        foreach (var mask in new int?[] { null, -1, int.MinValue, 512, 512 | 4, 1023, int.MaxValue })
        {
            var sections = PanelAccess.FromMask(mask);
            sections.Should().Be(PanelSection.None, $"maske {mask?.ToString() ?? "null"}");
            PanelSections.Keys(sections).Should().BeEmpty();
            new PanelAccess(false, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), sections, true)
                .Allows(PanelSection.All).Should().BeFalse($"maske {mask?.ToString() ?? "null"}");
        }

        for (var mask = 0; mask <= 511; mask++)
            ((int)PanelAccess.FromMask(mask)).Should().Be(mask);
    }

    public static TheoryData<string[]?> GecersizDiziler => new()
    {
        null,
        new[] { "orders", "orders" },
        new[] { "catalog", "stock", "catalog" },
        new[] { "" },
        new[] { " " },
        new[] { " orders" },
        new[] { "orders " },
        new[] { "Orders" },
        new[] { "WHATSAPP" },
        new[] { "WhatsApp" },
        new[] { "2" },
        new[] { "0" },
        new[] { "511" },
        new[] { "orders", "3" },
        new[] { "iade" },
        new[] { "none" },
        new[] { "all" },
        new[] { "None" },
        new[] { "All" },
        new[] { OperatorRoles.Owner },
        new[] { "payments", OperatorRoles.Owner },
        new[] { OperatorRoles.Staff },
        new[] { "payments", null! },
    };

    [Theory]
    [MemberData(nameof(GecersizDiziler))]
    public void GecersizDizi_Reddedilir(string[]? keys)
    {
        PanelSections.TryParse(keys, out var value).Should().BeFalse();
        value.Should().Be(PanelSection.None, "geçersiz dizi kısmi izin bırakmamalı");
    }

    [Fact]
    public void Anahtarlar_KulturdenBagimsiz()
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("tr-TR");

            PanelSections.Keys(PanelSection.All).Should().Equal(Ordered);
            PanelSections.TryParse(Ordered, out var all).Should().BeTrue();
            all.Should().Be(PanelSection.All);

            // Türkçe büyük/küçük harf dönüşümüyle eşleşen yazımlar kabul edilmez.
            PanelSections.TryParse(["CUSTOMERS"], out _).Should().BeFalse();
            PanelSections.TryParse(["paymentS"], out _).Should().BeFalse();
            PanelSections.TryParse(["whatsapp".ToUpper(CultureInfo.CurrentCulture)], out _).Should().BeFalse();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }
}
