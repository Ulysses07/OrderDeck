using FluentAssertions;
using OrderDeck.Core.Sales;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Sales;

/// <summary>
/// Kişi birleştirme kuralı: aynı kişinin farklı platform hesapları tek satırda
/// toplanmalı, yoksa muhasebe aynı kişiye iki fatura keser.
/// </summary>
public class PeriodReportBuilderTests
{
    private static PeriodAccountRow Row(
        string customerId, string platform, string username,
        string? groupId = null, string? fullName = null, string? phone = null,
        string? address = null, string? email = null, string? tckn = null,
        string? displayName = null, long lastSeenAt = 100,
        string day = "2026-07-01", long lastPrintedAt = 1_782_000_000,
        int orderCount = 1, decimal totalAmount = 100m,
        string? city = null, string? district = null) =>
        new(customerId, groupId, platform, username, displayName, fullName, tckn,
            phone, address, city, district, email, lastSeenAt, day, lastPrintedAt,
            orderCount, totalAmount);

    [Fact]
    public void Accounts_sharing_a_group_collapse_into_one_person()
    {
        var result = PeriodReportBuilder.Build(new[]
        {
            Row("c1", "instagram", "ayse", groupId: "g1", orderCount: 3, totalAmount: 300m),
            Row("c2", "youtube", "UCxx", groupId: "g1", orderCount: 2, totalAmount: 200m),
        });

        result.Should().ContainSingle();
        result[0].AccountCount.Should().Be(2);
        result[0].OrderCount.Should().Be(5);
        result[0].TotalAmount.Should().Be(500m);
        result[0].Accounts.Should().Be("instagram/ayse, youtube/UCxx");
    }

    [Fact]
    public void Accounts_without_a_group_stay_separate_people()
    {
        var result = PeriodReportBuilder.Build(new[]
        {
            Row("c1", "instagram", "ayse", groupId: null),
            Row("c2", "instagram", "mehmet", groupId: "   "),
        });

        result.Should().HaveCount(2);
        result.Should().OnlyContain(p => p.AccountCount == 1);
    }

    [Fact]
    public void Identity_fields_come_from_the_most_recently_seen_account()
    {
        var result = PeriodReportBuilder.Build(new[]
        {
            Row("c1", "instagram", "ayse", groupId: "g1",
                fullName: "Örnek M.", address: "Eski Adres", lastSeenAt: 100),
            Row("c2", "youtube", "UCxx", groupId: "g1",
                fullName: "Örnek Müşteri", address: "Yeni Adres", lastSeenAt: 900),
        });

        result[0].FullName.Should().Be("Örnek Müşteri");
        result[0].Address.Should().Be("Yeni Adres");
    }

    [Fact]
    public void Empty_fields_fall_back_to_the_other_account_in_the_group()
    {
        // En güncel hesapta adres boş, eski hesapta dolu → boş bırakılmamalı.
        var telefon = TestPhone.NewE164();
        var result = PeriodReportBuilder.Build(new[]
        {
            Row("c1", "instagram", "ayse", groupId: "g1",
                fullName: "Ayşe", address: "Moda Cad. 5", phone: telefon, lastSeenAt: 100),
            Row("c2", "youtube", "UCxx", groupId: "g1",
                fullName: null, address: "  ", phone: null, lastSeenAt: 900),
        });

        result[0].FullName.Should().Be("Ayşe");
        result[0].Address.Should().Be("Moda Cad. 5");
        result[0].Phone.Should().Be(telefon);
    }

    [Fact]
    public void HasInvoiceInfo_only_requires_a_name()
    {
        // e-Arşiv şablonunda adres/telefon sütunları boş bırakılıyor, TCKN de
        // dummy'leniyor — fatura kesmeye engel olan tek eksik isim.
        var nameOnly = PeriodReportBuilder.Build(new[]
        {
            Row("c1", "instagram", "a", fullName: "Örnek Müşteri")
        })[0];
        var chatOnly = PeriodReportBuilder.Build(new[] { Row("c3", "instagram", "c") })[0];

        nameOnly.HasInvoiceInfo.Should().BeTrue();
        nameOnly.InvoiceStatusLabel.Should().Be("Tam");
        chatOnly.HasInvoiceInfo.Should().BeFalse();
        chatOnly.InvoiceStatusLabel.Should().Be("Eksik");
    }

    [Fact]
    public void A_person_buying_on_two_days_gets_two_invoices()
    {
        // Fatura günlük kesiliyor: aynı kişinin farklı günlerdeki alımları
        // birleştirilmemeli, yoksa muhasebe tek fatura keser.
        var rows = new[]
        {
            Row("c1", "instagram", "ayse", fullName: "Örnek Müşteri",
                day: "2026-07-03", lastPrintedAt: 1_000, totalAmount: 300m, orderCount: 2),
            Row("c1", "instagram", "ayse", fullName: "Örnek Müşteri",
                day: "2026-07-09", lastPrintedAt: 9_000, totalAmount: 120m, orderCount: 1),
        };

        var invoices = PeriodReportBuilder.BuildInvoices(rows);

        invoices.Should().HaveCount(2);
        invoices.Select(i => i.Day).Should().ContainInOrder("2026-07-03", "2026-07-09");
        invoices[0].TotalAmount.Should().Be(300m);
        invoices[1].TotalAmount.Should().Be(120m);

        // Detay sayfası aynı kişiyi tek satırda toplamayı sürdürür.
        var people = PeriodReportBuilder.Build(rows);
        people.Should().ContainSingle();
        people[0].DayCount.Should().Be(2);
        people[0].TotalAmount.Should().Be(420m);
        people[0].Accounts.Should().Be("instagram/ayse");
    }

    [Fact]
    public void Same_person_same_day_across_platforms_is_a_single_invoice()
    {
        var invoices = PeriodReportBuilder.BuildInvoices(new[]
        {
            Row("c1", "instagram", "ayse", groupId: "g1", fullName: "Örnek Müşteri",
                day: "2026-07-03", lastPrintedAt: 1_000, totalAmount: 300m),
            Row("c2", "youtube", "UCxx", groupId: "g1", fullName: "Örnek Müşteri",
                day: "2026-07-03", lastPrintedAt: 5_000, totalAmount: 200m),
        });

        invoices.Should().ContainSingle();
        invoices[0].TotalAmount.Should().Be(500m);
        // Fatura saati o günün SON etiketinden gelir.
        invoices[0].IssuedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(5_000).ToLocalTime());
    }

    /// <summary>Adres alanları e-Fatura şablonunun ayrı sütunlarına yazılıyor;
    /// en güncel hesaptan taşınmazlarsa fatura adressiz gider.</summary>
    [Fact]
    public void Invoice_carries_address_parts_from_the_most_recent_account()
    {
        var invoices = PeriodReportBuilder.BuildInvoices(new[]
        {
            // Eski hesap: adres yok, kimlik bilgisi eksik.
            Row("c1", "instagram", "ayse", groupId: "g1", fullName: "Örnek Müşteri",
                lastSeenAt: 100, day: "2026-07-03"),
            // Yeni hesap: kayıt formundan gelen tam adres.
            Row("c2", "youtube", "UCxx", groupId: "g1", fullName: "Örnek Müşteri",
                lastSeenAt: 900, day: "2026-07-03",
                address: "Moda Cad. 5", city: "İstanbul", district: "Kadıköy",
                email: "ayse@example.com"),
        });

        invoices.Should().ContainSingle();
        invoices[0].Address.Should().Be("Moda Cad. 5");
        invoices[0].City.Should().Be("İstanbul");
        invoices[0].District.Should().Be("Kadıköy");
        invoices[0].Email.Should().Be("ayse@example.com");
    }

    [Fact]
    public void Invoices_skip_people_without_a_name()
    {
        var invoices = PeriodReportBuilder.BuildInvoices(new[]
        {
            Row("c1", "instagram", "ayse", fullName: "Örnek Müşteri"),
            Row("c2", "instagram", "nickonly", displayName: "@nick"),
        });

        invoices.Should().ContainSingle();
        invoices[0].FullName.Should().Be("Örnek Müşteri");
    }

    [Theory]
    [InlineData("Örnek Müşteri", "Örnek", "Müşteri")]
    [InlineData("Örnek Ara Müşteri", "Örnek Ara", "Müşteri")]
    [InlineData("Cher", "Cher", "")]
    public void Name_splits_on_the_last_space(string full, string first, string last)
    {
        var invoice = PeriodReportBuilder.BuildInvoices(new[]
        {
            Row("c1", "instagram", "a", fullName: full)
        })[0];

        invoice.FirstName.Should().Be(first);
        invoice.LastName.Should().Be(last);
    }

    [Fact]
    public void DisplayLabel_prefers_full_name_then_display_name_then_username()
    {
        var named = PeriodReportBuilder.Build(new[] {
            Row("c1", "youtube", "UCxx", fullName: "Örnek Müşteri", displayName: "@ayse") })[0];
        var nickOnly = PeriodReportBuilder.Build(new[] {
            Row("c2", "youtube", "UCyy", displayName: "@mehmet") })[0];
        var raw = PeriodReportBuilder.Build(new[] { Row("c3", "youtube", "UCzz") })[0];

        named.DisplayLabel.Should().Be("Örnek Müşteri");
        nickOnly.DisplayLabel.Should().Be("@mehmet");
        raw.DisplayLabel.Should().Be("UCzz");
    }

    /// <summary>Kalıba uyan kanal kimliği: "UC" + 22 karakter (son dördü verilebilir).</summary>
    private static string ChannelId(string tail = "a1B2") => "UC" + new string('x', 22 - tail.Length) + tail;

    [Fact]
    public void DisplayLabel_never_falls_back_to_a_channel_id()
    {
        var channelId = ChannelId("Zq_7");

        var bare = PeriodReportBuilder.Build(new[] { Row("c1", "youtube", channelId) })[0];
        var nick = PeriodReportBuilder.Build(new[] { Row("c2", "youtube", channelId, displayName: "@ornekkanal") })[0];

        bare.DisplayLabel.Should().Be("YouTube …Zq_7");
        nick.DisplayLabel.Should().Be("@ornekkanal");

        // Görünen ad alanına kanal kimliği yazılmışsa o da basılmaz.
        var idAsName = PeriodReportBuilder.Build(new[] { Row("c3", "youtube", channelId, displayName: channelId) })[0];
        idAsName.DisplayLabel.Should().Be("YouTube …Zq_7");
        idAsName.Accounts.Should().Be("youtube/YouTube …Zq_7");
    }

    [Fact]
    public void Accounts_and_DisplayLabel_are_unchanged_for_accounts_without_a_channel_id()
    {
        // Öbür platformlar ve kanal kimliğiyle kayıtlı olmayan YouTube: bu işten önceki gibi "platform/kullanıcı adı".
        var result = PeriodReportBuilder.Build(new[]
        {
            Row("c1", "instagram", "ornek.hesap", groupId: "g1", displayName: "Görünen Ad", lastSeenAt: 200),
            Row("c2", "youtube", "ornekkanal", groupId: "g1", displayName: "Örnek Müşteri", lastSeenAt: 100),
        })[0];
        var raw = PeriodReportBuilder.Build(new[] { Row("c3", "tiktok", "ornek.tiktok") })[0];

        result.Accounts.Should().Be("instagram/ornek.hesap, youtube/ornekkanal");
        result.DisplayLabel.Should().Be("Görünen Ad");
        raw.Accounts.Should().Be("tiktok/ornek.tiktok");
        raw.DisplayLabel.Should().Be("ornek.tiktok");
    }

    [Fact]
    public void Accounts_show_the_handle_of_a_youtube_channel_id_never_the_id()
    {
        var channelId = ChannelId("Zq_7");

        var person = PeriodReportBuilder.Build(new[]
        {
            Row("c1", "instagram", "ornek.hesap", groupId: "g1"),
            Row("c2", "youtube", channelId, groupId: "g1", displayName: "@ornekkanal"),
        })[0];
        var named = PeriodReportBuilder.Build(new[] { Row("c3", "youtube", channelId, fullName: "Örnek Müşteri") })[0];
        var bare = PeriodReportBuilder.Build(new[] { Row("c4", "youtube", channelId) })[0];
        // Formdan açılan YouTube satırı: kullanıcı adı zaten handle, görünen ad Ad Soyad.
        var form = PeriodReportBuilder.Build(new[] { Row("c5", "youtube", "ornekkanal", displayName: "Örnek Müşteri") })[0];

        person.Accounts.Should().Be("instagram/ornek.hesap, youtube/@ornekkanal");
        named.Accounts.Should().Be("youtube/Örnek Müşteri");
        bare.Accounts.Should().Be("youtube/YouTube …Zq_7");
        form.Accounts.Should().Be("youtube/ornekkanal");
        new[] { person, named, bare }.Should().OnlyContain(p => !p.Accounts.Contains(channelId));
    }

    [Fact]
    public void People_are_ordered_by_total_amount_descending()
    {
        var result = PeriodReportBuilder.Build(new[]
        {
            Row("c1", "instagram", "kucuk", totalAmount: 50m),
            Row("c2", "instagram", "buyuk", totalAmount: 900m),
            Row("c3", "instagram", "orta", totalAmount: 300m),
        });

        result.Select(p => p.DisplayLabel).Should().ContainInOrder("buyuk", "orta", "kucuk");
    }

    [Fact]
    public void Empty_input_produces_an_empty_report()
    {
        PeriodReportBuilder.Build(Array.Empty<PeriodAccountRow>()).Should().BeEmpty();
    }
}
