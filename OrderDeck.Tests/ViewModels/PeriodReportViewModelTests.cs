using FluentAssertions;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// Dönem Raporu ekranının yüklemesi (spec 2026-12-23 §8; plan Görev 11), gerçek veritabanıyla: fatura adayları dönem
/// satırlarıyla birlikte okunur ve kişilerin blokları iki yapıcıya da verilir. Blok yalnız birine verilseydi Detay
/// "Tam"/Kurumsal derken e-Fatura sayfası o kişiye satır yazmaz ya da varsayılan TCKN'li bireysel satır yazardı.
/// </summary>
public sealed class PeriodReportViewModelTests
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";
    private const string Email = "ornek@example.com";

    [Fact]
    public void Load_formu_baska_hesaptan_dolduran_sirket_kisisini_iki_gorunume_de_verir()
    {
        // Spec §8 örneği: form Instagram'dan (blok, Ad Soyad, kargo adresi ve e-posta o satırda, Görev 7'nin yazarı),
        // alışveriş aynı gruptaki adsız TikTok hesabından; Instagram satırının dönemde etiketi yok.
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        new SessionRepository(db).Insert(new StreamSession("s1", null, 100, null, new[] { "tiktok" }, null));
        var customers = new CustomerRepository(db);
        var labels = new LabelRepository(db);
        var block = new InvoiceBlock(Title, TestVkn.NewValid(), "Kadıköy", EInvoiceDeclared: false,
            AddressSameAsShipping: true, City: null, District: null, Address: null);
        var group = customers.UpsertPersonFromIntake(
            new[] { ("instagram", "ornek_hesap", (string?)null) }, "Örnek Müşteri", "Moda Cad. 5", phone: null,
            email: Email, tckn: null, whatsAppConsent: false, smsConsent: false, nowUnix: 1_000,
            formId: Guid.NewGuid(), submittedAtMs: 1_000_000, city: "İstanbul", district: "Kadıköy", invoice: block);
        customers.Insert(new Customer("tt", "tiktok", "ornekhesap", DisplayName: null, AvatarUrl: null,
            FirstSeenAt: 100, LastSeenAt: 100, IsBlacklisted: false, BlacklistReason: null, Notes: null,
            TotalLabelsPrinted: 0, TotalAmount: 0m, BlacklistedAt: null, Address: null, Phone: null, GroupId: group));
        var printedAt = new DateTimeOffset(new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
        labels.Insert(new Label("l1", "s1", "tt", "tiktok", "ornekhesap", "ürün", "KOD", 100m,
            AddedAt: printedAt - 60, PrintedAt: printedAt));
        var vm = new PeriodReportViewModel(labels, new AppSettings(), new SettingsStore(TempSettingsPath()))
        {
            FromDate = new DateTime(2026, 7, 1),
            ToDate = new DateTime(2026, 7, 31),
        };

        vm.LoadCommand.Execute(null);

        vm.PersonCount.Should().Be(1);
        vm.CompleteCount.Should().Be(1, "şirkette ad aranmaz; blok Detay yapıcısına verilir");
        vm.MissingCount.Should().Be(0);
        vm.InvoiceCount.Should().Be(1, "blok e-Fatura yapıcısına da verilir");
        var person = vm.People.Should().ContainSingle().Subject;
        person.Invoice.Should().Be(block);
        person.InvoiceStatusLabel.Should().Be("Tam");
        // Dönem satırında kargo adresi ve e-posta yok: bloğu yazan formun satırından, adres BÜTÜN.
        (person.Address, person.City, person.District, person.Email)
            .Should().Be(("Moda Cad. 5", "İstanbul", "Kadıköy", Email));
    }

    /// <summary>Ayar dosyası bu testte yazılmaz (yalnız dışa aktarma yazar); yine de her test kendi yolunu alır.</summary>
    private static string TempSettingsPath()
        => Path.Combine(Path.GetTempPath(), $"orderdeck-period-report-{Guid.NewGuid():N}.json");
}
