using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Settings;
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

    // ---- Şirket adına fatura (spec 2026-12-23 §8; plan Görev 11) ----
    // Blok kişi düzeyinde (InvoicesByPerson, InvoiceBlockRule): kişinin satırları arasında en yeni damgalıdan BÜTÜN. Şirket
    // (10 hane) satırında 24 vergi no (varsayılan TCKN asla), 25 unvanın tamamı, 26 boş, 35 vergi dairesi; şahıs şirketinde
    // (11 hane) 25/26 kişinin Ad Soyad'ı. Bloğu olmayan kişide çıktı bugünkü gibi.

    private const string Title = "Örnek Tekstil Ltd. Şti.";

    /// <summary>TCKN'si bilinmeyen alıcının yer tutucusu: ayarın varsayılanı (testte düz yazılmaz).</summary>
    private static readonly string DefaultTckn = new EInvoiceSettings().DefaultTckn;

    /// <summary>0 ile başlamayan geçerli VKN (24'te sayı yazılır).</summary>
    private static string Vkn() => TestVkn.FromFirstNine(
        [Random.Shared.Next(1, 10), .. Enumerable.Range(0, 8).Select(_ => Random.Shared.Next(0, 10))]);

    /// <summary>Fatura adresi kargo adresiyle aynı, tam blok. Vergi no verilmezse şirket (<see cref="Vkn"/>); 11 haneli
    /// vergi no şahıs şirketidir.</summary>
    private static InvoiceBlock Company(string? taxNumber = null, string title = Title, string taxOffice = "Kadıköy") => new(
        title, taxNumber ?? Vkn(), taxOffice, EInvoiceDeclared: false, AddressSameAsShipping: true,
        City: null, District: null, Address: null);

    private const string Email = "ornek@example.com";

    /// <summary>Aday; <paramref name="fullName"/>, adres parçaları ve <paramref name="email"/> adayın satırının (bloğu yazan
    /// formun satırı) değerleri.</summary>
    private static InvoiceBlockCandidate Candidate(string customerId, string? groupId, InvoiceBlock? block,
        long? changedAt = 1_000, string? fullName = null, string? address = null, string? city = null,
        string? district = null, string? email = null)
        => new(customerId, groupId, block, changedAt, fullName, address, city, district, email);

    private static IReadOnlyDictionary<string, PersonInvoice> Invoices(params InvoiceBlockCandidate[] candidates)
        => PeriodReportBuilder.InvoicesByPerson(candidates);

    [Fact]
    public void Sirket_satirinda_unvan_butun_soyad_bos_vergi_no_ve_daire()
    {
        var vkn = Vkn();
        var block = Company(vkn);
        // Kişinin kendi TCKN'si de kayıtlı: şirket satırında 24 yine vergi nodur.
        var rows = new[] { Row("c1", "instagram", "ornek_hesap", fullName: "Örnek Müşteri", tckn: TestTckn.NewValid()) };

        var invoice = PeriodReportBuilder.BuildInvoices(rows, Invoices(Candidate("c1", null, block)))
            .Should().ContainSingle().Subject;

        invoice.Invoice.Should().Be(block);
        invoice.BuyerFirstName.Should().Be(Title, "şirkette 25 unvanın tamamıdır, ad/soyad diye bölünmez");
        invoice.BuyerLastName.Should().BeEmpty();
        invoice.BuyerTaxIdCell(DefaultTckn).Should().Be((vkn, false));
        invoice.BuyerTaxOffice.Should().Be("Kadıköy");
    }

    [Fact]
    public void Sahis_sirketinde_ad_soyad_kisinin_ad_soyadindan_bolunur()
    {
        // 11 hane: vergi no sahibinin TC kimlik nosu. Unvanın şablondaki yeri muhasebeciye sorulana dek 25/26'ya yazılmaz
        // (spec §8, §12).
        var ownerTckn = TestTckn.NewValid();
        var rows = new[] { Row("c1", "instagram", "ornek_hesap", fullName: "Örnek Ara Sahip") };

        var invoice = PeriodReportBuilder.BuildInvoices(rows, Invoices(Candidate("c1", null, Company(ownerTckn))))
            .Should().ContainSingle().Subject;

        invoice.BuyerFirstName.Should().Be("Örnek Ara");
        invoice.BuyerLastName.Should().Be("Sahip");
        invoice.BuyerTaxIdCell(DefaultTckn).Should().Be((ownerTckn, false));
        invoice.BuyerTaxOffice.Should().Be("Kadıköy");
    }

    [Fact]
    public void Ayri_fatura_adresi_28_30a_gider_degilse_kargo_adresi()
    {
        var separate = new InvoiceBlock(Title, Vkn(), "Konak", EInvoiceDeclared: false, AddressSameAsShipping: false,
            City: "İzmir", District: "Bornova", Address: "Atatürk Cd. No 1");
        var rows = new[]
        {
            Row("c1", "instagram", "ornek_hesap", fullName: "Örnek Müşteri",
                address: "Moda Cad. 5", city: "İstanbul", district: "Kadıköy"),
            Row("c2", "instagram", "ornekhesap", fullName: "Deneme Kişi",
                address: "Bağdat Cad. 9", city: "İstanbul", district: "Maltepe"),
        };

        var invoices = PeriodReportBuilder.BuildInvoices(rows,
            Invoices(Candidate("c1", null, separate), Candidate("c2", null, Company())));

        var ayri = invoices.Single(i => i.PersonKey == "c1");
        (ayri.BuyerCity, ayri.BuyerDistrict, ayri.BuyerStreet).Should().Be(("İzmir", "Bornova", "Atatürk Cd. No 1"));
        var ayni = invoices.Single(i => i.PersonKey == "c2");
        (ayni.BuyerCity, ayni.BuyerDistrict, ayni.BuyerStreet).Should().Be(("İstanbul", "Maltepe", "Bağdat Cad. 9"));
    }

    [Fact]
    public void Sirket_satirina_varsayilan_TCKN_yazilmaz()
    {
        // TCKN'si olmayan alıcıya bugün varsayılan yazılır; şirket ve şahıs şirketi satırına hiçbir zaman.
        var vkn = Vkn();
        var ownerTckn = TestTckn.NewValid();
        var rows = new[]
        {
            Row("c1", "instagram", "ornek_hesap", fullName: "Örnek Müşteri", tckn: null),
            Row("c2", "instagram", "ornekhesap", fullName: "Örnek Sahip", tckn: null),
            Row("c3", "instagram", "deneme_hesap", fullName: "Deneme Kişi", tckn: null),
        };

        var invoices = PeriodReportBuilder.BuildInvoices(rows,
            Invoices(Candidate("c1", null, Company(vkn)), Candidate("c2", null, Company(ownerTckn))));

        invoices.Should().HaveCount(3);
        invoices.Single(i => i.PersonKey == "c1").BuyerTaxIdCell(DefaultTckn).Value.Should().Be(vkn);
        invoices.Single(i => i.PersonKey == "c2").BuyerTaxIdCell(DefaultTckn).Value.Should().Be(ownerTckn);
        invoices.Where(i => i.Invoice is not null)
            .Should().OnlyContain(i => i.BuyerTaxIdCell(DefaultTckn).Value != DefaultTckn);
        // Bloğu olmayan kişide bugünkü gibi.
        invoices.Single(i => i.PersonKey == "c3").BuyerTaxIdCell(DefaultTckn).Should().Be((DefaultTckn, false));
    }

    [Fact]
    public void Sifirla_baslayan_VKN_metin_hucre_isaretlenir()
    {
        var zero = TestVkn.StartingWithZero();
        var plain = Vkn();
        var rows = new[]
        {
            Row("c1", "instagram", "ornek_hesap", fullName: "Örnek Müşteri"),
            Row("c2", "instagram", "ornekhesap", fullName: "Deneme Kişi"),
        };

        var invoices = PeriodReportBuilder.BuildInvoices(rows,
            Invoices(Candidate("c1", null, Company(zero)), Candidate("c2", null, Company(plain))));

        invoices.Single(i => i.PersonKey == "c1").BuyerTaxIdCell(DefaultTckn)
            .Should().Be((zero, true), "sayıya çevrilseydi baştaki sıfır düşerdi");
        invoices.Single(i => i.PersonKey == "c2").BuyerTaxIdCell(DefaultTckn).Should().Be((plain, false));
    }

    [Fact]
    public void Blok_kisinin_butun_satirlarindan_en_yeni_damgaliyla_butun_secilir()
    {
        // Eski blok ayrı adresli ve beyanlı, yenisi kargo adresiyle aynı: alan alan seçim yenisinin boş il/ilçe/adresini
        // ve beyanını eskisinden doldururdu.
        var older = new InvoiceBlock("Örnek Tekstil 2 Ltd. Şti.", Vkn(), "Konak", EInvoiceDeclared: true,
            AddressSameAsShipping: false, City: "İzmir", District: "Bornova", Address: "Atatürk Cd. No 1");
        var newer = Company();

        var invoices = PeriodReportBuilder.InvoicesByPerson(new[]
        {
            Candidate("ig", "g1", older, changedAt: 1_000, fullName: "Deneme Kişi"),
            Candidate("tt", "g1", newer, changedAt: 2_000, fullName: "Örnek Müşteri"),
            Candidate("yt", "g1", null, changedAt: null),           // bloğu hiç olmamış satır aday değil
            // Öbür kişide en yeni damgalı blok boş: kaldırılmış, eski dolu bloğa düşülmez, kişi sözlükte yok.
            Candidate("k1", "g2", Company(), changedAt: 1_000),
            Candidate("k2", "g2", null, changedAt: 2_000),
        });

        invoices.Keys.Should().BeEquivalentTo(new[] { "g1" });
        invoices["g1"].Should().Be(new PersonInvoice(newer, "Örnek Müşteri"));
        PeriodReportBuilder.Build(new[] { Row("ig", "instagram", "ornek_hesap", groupId: "g1", fullName: "Örnek Müşteri") },
            invoices).Single().Invoice.Should().Be(newer);
    }

    [Fact]
    public void Eksik_bloklu_kisi_Eksik_ve_faturaya_girmez()
    {
        // Kişi adlı olsa da eksik blok ne eksik şirket faturasına ne bireysel faturaya (varsayılan TCKN) düşer.
        var rows = new[]
        {
            Row("c1", "instagram", "ornek_hesap", fullName: "Örnek Müşteri"),
            Row("c2", "instagram", "ornekhesap", fullName: "Deneme Kişi"),
            Row("c3", "instagram", "deneme_hesap"),                                  // adsız
        };
        var invoices = Invoices(
            Candidate("c1", null, Company(taxOffice: "")),                           // vergi dairesi yok
            Candidate("c2", null, new InvoiceBlock(Title, Vkn(), "Konak", EInvoiceDeclared: false,
                AddressSameAsShipping: false, City: "İzmir", District: null, Address: "Atatürk Cd. No 1")), // ilçe yok
            Candidate("c3", null, Company(TestTckn.NewValid())));                    // şahıs şirketi tam, ad yok

        var people = PeriodReportBuilder.Build(rows, invoices);

        people.Should().HaveCount(3)
            .And.OnlyContain(p => p.Invoice != null && !p.HasInvoiceInfo && p.InvoiceStatusLabel == "Eksik");
        PeriodReportBuilder.BuildInvoices(rows, invoices).Should().BeEmpty();
    }

    [Fact]
    public void Blogu_olmayan_kiside_cikti_bugunku_gibi()
    {
        var tckn = TestTckn.NewValid();
        var rows = new[]
        {
            // Bloksuz kişi: kimlik alanları alan alan (en yeni hesapta yalnız adres, il/ilçe eskisinden).
            Row("a1", "instagram", "ornek_hesap", groupId: "g1", fullName: "Örnek Müşteri", tckn: tckn,
                address: "Eski Adres", city: "İstanbul", district: "Kadıköy", lastSeenAt: 100),
            Row("a2", "tiktok", "ornekhesap", groupId: "g1", address: "Moda Cad. 5", lastSeenAt: 900),
            Row("b1", "instagram", "deneme_hesap", fullName: "Deneme Kişi"),          // TCKN'siz: varsayılan
            Row("c1", "instagram", "deneme_iki", fullName: "Deneme Ad"),               // bloklu başka kişi
            Row("d1", "instagram", "deneme_uc", fullName: "Deneme Soyad"),             // bloğu kaldırılmış (damgalı boş)
        };
        var invoices = Invoices(Candidate("c1", null, Company()), Candidate("d1", null, null, changedAt: 2_000));

        var people = PeriodReportBuilder.Build(rows, invoices);

        people.Where(p => p.PersonKey != "c1")
            .Should().Equal(PeriodReportBuilder.Build(rows).Where(p => p.PersonKey != "c1"));
        var g1 = people.Single(p => p.PersonKey == "g1");
        g1.Invoice.Should().BeNull();
        (g1.Address, g1.City, g1.District).Should().Be(("Moda Cad. 5", "İstanbul", "Kadıköy"));
        g1.InvoiceStatusLabel.Should().Be("Tam");
        people.Single(p => p.PersonKey == "d1").Invoice.Should().BeNull("kaldırılmış blok bloksuz sayılır");

        var invoiceRows = PeriodReportBuilder.BuildInvoices(rows, invoices);

        invoiceRows.Where(i => i.PersonKey != "c1")
            .Should().Equal(PeriodReportBuilder.BuildInvoices(rows).Where(i => i.PersonKey != "c1"));
        var inv = invoiceRows.Single(i => i.PersonKey == "g1");
        (inv.BuyerFirstName, inv.BuyerLastName).Should().Be(("Örnek", "Müşteri"));
        inv.BuyerTaxIdCell(DefaultTckn).Should().Be((tckn, false));
        (inv.BuyerCity, inv.BuyerDistrict, inv.BuyerStreet).Should().Be(("İstanbul", "Kadıköy", "Moda Cad. 5"));
        inv.BuyerTaxOffice.Should().BeEmpty();
        invoiceRows.Single(i => i.PersonKey == "b1").BuyerTaxIdCell(DefaultTckn).Should().Be((DefaultTckn, false));
    }

    [Fact]
    public void Sirket_satiri_donem_satirinda_ad_yokken_de_uretilir()
    {
        // Spec §8 örneği: form Instagram'dan (blok, kargo adresi ve e-posta o satırda), alışveriş telefonla aynı gruba
        // düşmüş, formu hiç görmemiş TikTok hesabından: dönem satırında ad, adres ve e-posta yok.
        var rows = new[] { Row("tt", "tiktok", "ornekhesap", groupId: "g1") };
        var invoices = Invoices(
            Candidate("ig", "g1", Company(), address: "Moda Cad. 5", city: "İstanbul", district: "Kadıköy", email: Email),
            Candidate("tt", "g1", null, changedAt: null));

        var person = PeriodReportBuilder.Build(rows, invoices).Should().ContainSingle().Subject;
        person.HasInvoiceInfo.Should().BeTrue("şirkette ad aranmaz");
        person.InvoiceStatusLabel.Should().Be("Tam");
        (person.Address, person.City, person.District, person.Email)
            .Should().Be(("Moda Cad. 5", "İstanbul", "Kadıköy", Email), "dönem satırında yok: bloğu yazan formun satırından");

        var invoice = PeriodReportBuilder.BuildInvoices(rows, invoices).Should().ContainSingle().Subject;
        invoice.BuyerFirstName.Should().Be(Title);
        invoice.BuyerLastName.Should().BeEmpty();
        invoice.FullName.Should().BeEmpty();
        // 28–30 ve 33: şirket faturası adressiz ve e-postasız çıkmaz; adres BÜTÜN, tek satırdan.
        (invoice.BuyerCity, invoice.BuyerDistrict, invoice.BuyerStreet).Should().Be(("İstanbul", "Kadıköy", "Moda Cad. 5"));
        invoice.Email.Should().Be(Email);
    }

    [Fact]
    public void Sahis_sirketinde_donem_satirinda_ad_yoksa_ad_blogun_satirindan_gelir()
    {
        var block = Company(TestTckn.NewValid());
        var rows = new[] { Row("tt", "tiktok", "ornekhesap", groupId: "g1") };

        // Bloğu yazan formun satırının Ad Soyad'ı, kargo adresi ve e-postası, kırpılmış.
        var named = Invoices(
            Candidate("ig", "g1", block, fullName: " Örnek Sahip ", address: " Moda Cad. 5 ", city: "İstanbul",
                district: "Kadıköy", email: $" {Email} "),
            Candidate("tt", "g1", null, changedAt: null));
        var person = PeriodReportBuilder.Build(rows, named).Single();
        person.FullName.Should().Be("Örnek Sahip");
        person.InvoiceStatusLabel.Should().Be("Tam");
        (person.Address, person.City, person.District, person.Email)
            .Should().Be(("Moda Cad. 5", "İstanbul", "Kadıköy", Email));
        var invoice = PeriodReportBuilder.BuildInvoices(rows, named).Should().ContainSingle().Subject;
        (invoice.BuyerFirstName, invoice.BuyerLastName).Should().Be(("Örnek", "Sahip"));
        (invoice.BuyerCity, invoice.BuyerDistrict, invoice.BuyerStreet).Should().Be(("İstanbul", "Kadıköy", "Moda Cad. 5"));
        invoice.Email.Should().Be(Email);

        // Dönem satırında ad, adres ve e-posta varsa onlar kazanır (bugünkü kural; adres yine tek satırdan BÜTÜN).
        var withName = new[]
        {
            Row("tt", "tiktok", "ornekhesap", groupId: "g1", fullName: "Deneme Kişi", address: "Bağdat Cad. 9",
                email: "deneme@example.com"),
        };
        var own = PeriodReportBuilder.BuildInvoices(withName, named).Should().ContainSingle().Subject;
        (own.BuyerFirstName, own.BuyerLastName).Should().Be(("Deneme", "Kişi"));
        (own.BuyerCity, own.BuyerDistrict, own.BuyerStreet).Should().Be(("", "", "Bağdat Cad. 9"));
        own.Email.Should().Be("deneme@example.com");

        // Adayda da ad yoksa Eksik, satır yok.
        var nameless = Invoices(Candidate("ig", "g1", block));
        PeriodReportBuilder.Build(rows, nameless).Single().InvoiceStatusLabel.Should().Be("Eksik");
        PeriodReportBuilder.BuildInvoices(rows, nameless).Should().BeEmpty();
    }

    [Fact]
    public void Ayni_adresli_blokta_kargo_adresi_tek_hesaptan_butun_gelir()
    {
        var rows = new[]
        {
            Row("ig", "instagram", "ornek_hesap", groupId: "g1", fullName: "Örnek Müşteri",
                address: "Eski Adres", city: "İzmir", district: "Bornova", lastSeenAt: 100),
            Row("tt", "tiktok", "ornekhesap", groupId: "g1", address: "Moda Cad. 5", lastSeenAt: 900),
            // En yeni hesap ama adresin hiçbir parçası yok: atlanır.
            Row("yt", "youtube", "ornekkanal", groupId: "g1", address: " ", lastSeenAt: 2_000),
        };
        // Bloğu yazan satırın (ig) kendi adresi yalnız hiçbir dönem satırı adres taşımıyorken alınır.
        var invoices = Invoices(Candidate("ig", "g1", Company(), address: "Eski Adres", city: "İzmir", district: "Bornova"));

        var person = PeriodReportBuilder.Build(rows, invoices).Single();
        (person.Address, person.City, person.District).Should().Be(("Moda Cad. 5", (string?)null, (string?)null));

        var invoice = PeriodReportBuilder.BuildInvoices(rows, invoices).Should().ContainSingle().Subject;
        (invoice.Address, invoice.City, invoice.District).Should().Be(("Moda Cad. 5", (string?)null, (string?)null));
        (invoice.BuyerCity, invoice.BuyerDistrict, invoice.BuyerStreet).Should().Be(("", "", "Moda Cad. 5"));
    }

    [Fact]
    public void InvoicesByPerson_raporun_kisi_anahtarini_kullanir()
    {
        // Raporun kişisi bugünkü anahtarla (GroupId kırpılır): "g" ile " g" aynı kişi. Kartın CustomerGroup'u (ham GroupId)
        // bu kenar durumda ayrışır; bilinçli sınır, hiçbir yazım yolu kenarında boşluklu GroupId üretmez.
        var older = Company();
        var newer = Company(title: "Örnek Tekstil 2 Ltd. Şti.");

        var invoices = PeriodReportBuilder.InvoicesByPerson(new[]
        {
            Candidate("a", "g", older, changedAt: 1_000),
            Candidate("b", " g", newer, changedAt: 2_000),
            Candidate("c", "  ", Company(), changedAt: 3_000),     // yalnız boşluk: grupsuz, kendi kişisi
        });

        invoices.Keys.Should().BeEquivalentTo(new[] { "g", "c" });
        invoices["g"].Block.Should().Be(newer);
        PeriodReportBuilder.PersonKeyOf("b", " g").Should().Be("g");
        PeriodReportBuilder.PersonKeyOf("c", "  ").Should().Be("c");
        PeriodReportBuilder.Build(new[] { Row("a", "instagram", "ornek_hesap", groupId: "g", fullName: "Örnek Müşteri") },
            invoices).Single().Invoice.Should().Be(newer);
    }

    [Fact]
    public void Gun_grubunda_adres_ve_e_posta_yoksa_fatura_kisinin_donem_secimini_alir()
    {
        // F3 incelemesi (T11 N1): blok Instagram'da (bloğu yazan formun adresi A, e-postası a); sonra X hesabından Bireysel form
        // (adres B, e-posta b; X'in dönem satırı 02.07); 01.07'de adsız, adressiz TikTok alışverişi. 01.07'nin gün grubunda adres
        // ve e-posta yok: fatura kişinin bütün dönem satırlarından yapılan seçimi (Detay) alır, bloğu yazan formun eski adresini
        // değil. Aynı dışa aktarmada aynı şirkete iki ayrı fatura adresi çıkmaz.
        const string oldEmail = "a@example.com";
        const string newEmail = "b@example.com";
        var rows = new[]
        {
            Row("tt", "tiktok", "ornekhesap", groupId: "g1", day: "2026-07-01", lastSeenAt: 300),
            Row("x", "facebook", "ornek.fb", groupId: "g1", fullName: "Örnek Müşteri", address: "Yeni Adres B",
                city: "Ankara", district: "Çankaya", email: newEmail, day: "2026-07-02", lastSeenAt: 200),
        };
        var invoices = Invoices(
            Candidate("ig", "g1", Company(), changedAt: 1_000, fullName: "Örnek Müşteri", address: "Eski Adres A",
                city: "İstanbul", district: "Kadıköy", email: oldEmail),
            Candidate("tt", "g1", null, changedAt: null),
            Candidate("x", "g1", null, changedAt: null, fullName: "Örnek Müşteri", address: "Yeni Adres B", city: "Ankara",
                district: "Çankaya", email: newEmail));

        var person = PeriodReportBuilder.Build(rows, invoices).Should().ContainSingle().Subject;
        (person.Address, person.City, person.District, person.Email)
            .Should().Be(("Yeni Adres B", "Ankara", "Çankaya", newEmail), "ön koşul: Detay dönem satırlarından seçer");

        var byDay = PeriodReportBuilder.BuildInvoices(rows, invoices).ToDictionary(i => i.Day);

        byDay.Keys.Should().BeEquivalentTo(new[] { "2026-07-01", "2026-07-02" });
        // 28–30 ve 33. sütunlar (EInvoiceTemplate.BuyerCity, BuyerDistrict, BuyerStreet, BuyerEmail).
        foreach (var (day, invoice) in byDay)
            (invoice.BuyerCity, invoice.BuyerDistrict, invoice.BuyerStreet, invoice.Email)
                .Should().Be((person.City, person.District, person.Address, person.Email), $"{day}: Detay'la aynı");

        // Hiçbir dönem satırı adres ve e-posta taşımıyorsa bloğu yazan formun satırınınki (bugünkü yedek).
        var bare = new[] { Row("tt", "tiktok", "ornekhesap", groupId: "g1", day: "2026-07-01", lastSeenAt: 300) };
        var only = PeriodReportBuilder.BuildInvoices(bare, invoices).Should().ContainSingle().Subject;
        (only.BuyerCity, only.BuyerDistrict, only.BuyerStreet, only.Email)
            .Should().Be(("İstanbul", "Kadıköy", "Eski Adres A", oldEmail));
    }
}
