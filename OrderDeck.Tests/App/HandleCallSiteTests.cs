using System.Net;
using System.Net.Http;
using System.Windows;
using FluentAssertions;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Tests.TestHelpers;
using Label = OrderDeck.Core.Sales.Label;

namespace OrderDeck.Tests.App;

/// <summary>
/// Ad basan üç çağrı yerinin çiftleri (ortak sözleşme 2026-12-19): kanal kimlikli YouTube satırında handle (ya da
/// yer tutucu) görünür, kimlik görünmez; Instagram satırı bu işten önceki gibi kalır. Yerler: "Bakiye Ekle"
/// çekmecesinin müşteri etiketi, toplu iptalin yedek çekmecesindeki "… etiketinin yedeği" başlığı, basılmamış
/// yayın dışı etiketlerin müşteri adı.
/// </summary>
public class HandleCallSiteTests
{
    private static string ChannelId(string tail) => "UC" + new string('x', 22 - tail.Length) + tail;

    private static Label Lbl(string id, string platform, string username, string? displayName, bool backup = false) =>
        new(id, "s1", "c-" + id, platform, username, "ben de", "A12", 250m, 1000L, PrintedAt: null,
            IsBackupPromoted: backup, ParentLabelId: backup ? "p" : null, IsTentativeBackup: backup,
            DisplayName: displayName);

    // ── "Bakiye Ekle" çekmecesinin müşteri etiketi ──────────────────────

    /// <summary>İçeriği kurar, çekmecenin müşteri etiketini okur ve vazgeçer.</summary>
    private sealed class LabelReadingDrawers : IDrawerService
    {
        public string? CustomerLabel { get; private set; }

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent)
        {
            var context = ((FrameworkElement)buildContent(new Drawer(title))).DataContext!;
            CustomerLabel = (string?)context.GetType().GetProperty("CustomerLabel")!.GetValue(context);
            return Task.FromResult(false);
        }

        public bool CloseTop() => false;
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static string BalanceLabelOf(Customer customer)
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = new SystemClock();
        var customers = new CustomerRepository(db);
        var labels = new LabelRepository(db);
        var sessions = new SessionRepository(db);
        var labelService = new LabelService(labels, new CustomerService(customers, sessions, labels, clock), db, clock);
        var drawers = new LabelReadingDrawers();
        var api = new LicenseApiClient(
            new HttpClient(new NotFoundHandler()) { BaseAddress = new Uri("https://stub") }, new LicenseTokenStore());
        var vm = new CustomerDetailViewModel(customers, labels, labelService, new GiveawayRepository(db),
            new StreamSessionService(sessions, clock), api, drawers: drawers);
        customers.Insert(customer);
        vm.Load(customer.Id).Should().BeTrue();

        vm.AddBalanceCommand.ExecuteAsync(null).GetAwaiter().GetResult();

        return drawers.CustomerLabel!;
    }

    private static Customer Cust(string platform, string username, string? displayName, string? fullName = null) =>
        new(Guid.NewGuid().ToString("N"), platform, username, displayName, null, 100, 200, false, null, null, 0, 0m,
            null, null, null, FullName: fullName);

    [Fact]
    public void Bakiye_etiketi_kanal_kimliginde_handle_yoksa_Ad_Soyad_yoksa_yer_tutucu_instagramda_eskisi_gibi()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var id = ChannelId("Zq_7");

            BalanceLabelOf(Cust("youtube", id, "@ornekkanal")).Should().Be("@ornekkanal");
            BalanceLabelOf(Cust("youtube", id, null, "Örnek Müşteri")).Should().Be("Örnek Müşteri");
            BalanceLabelOf(Cust("youtube", id, null)).Should().Be("YouTube …Zq_7");
            // Instagram: bu işten önceki gibi "görünen ad, yoksa kullanıcı adı" (Ad Soyad bilinse de).
            BalanceLabelOf(Cust("instagram", "ornek.hesap", "Görünen Ad", "Örnek Müşteri")).Should().Be("Görünen Ad");
            BalanceLabelOf(Cust("instagram", "ornek.hesap", null, "Örnek Müşteri")).Should().Be("ornek.hesap");
        });
        Assert.True(error is null, error);
    }

    // ── Toplu iptalin yedek çekmecesi: "… etiketinin yedeği" başlığı ────

    [Fact]
    public void Yedek_basligi_kanal_kimliginde_handle_instagramda_eskisi_gibi()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var db = new InMemorySqlite();
            new MigrationRunner(db).Run();
            var clock = new SystemClock();
            var labels = new LabelRepository(db);
            var service = new LabelService(labels,
                new CustomerService(new CustomerRepository(db), new SessionRepository(db), labels, clock), db, clock);
            var (named, bare) = (ChannelId("Zq_7"), ChannelId("k9Lm"));
            var groups = new (Label Parent, IReadOnlyList<Label> Backups)[]
            {
                (Lbl("p1", "youtube", named, "@ornekkanal"), [Lbl("b1", "tiktok", "yedek.bir", null, backup: true)]),
                (Lbl("p2", "youtube", bare, ""), [Lbl("b2", "tiktok", "yedek.iki", null, backup: true)]),
                (Lbl("p3", "instagram", "ornek.hesap", "Görünen Ad"), [Lbl("b3", "tiktok", "yedek.uc", null, backup: true)]),
                (Lbl("p4", "instagram", "ornek.hesap", null), [Lbl("b4", "tiktok", "yedek.dort", null, backup: true)]),
            };

            var view = BackupTransferDrawer.Create(new Drawer("İptal edilen etiketlerin yedekleri (4)"), service, groups);

            var headers = view.Rows.Select(r => r.GroupHeader!).ToList();
            headers[0].Should().StartWith("'@ornekkanal' etiketinin yedeği");
            headers[1].Should().StartWith("'YouTube …k9Lm' etiketinin yedeği");
            headers[2].Should().StartWith("'Görünen Ad' etiketinin yedeği");   // eskisi gibi: görünen ad
            headers[3].Should().StartWith("'ornek.hesap' etiketinin yedeği");  // eskisi gibi: yoksa kullanıcı adı
            headers.Should().OnlyContain(h => !h.Contains(named) && !h.Contains(bare));
        });
        Assert.True(error is null, error);
    }

    // ── Basılmamış yayın dışı etiketler: müşteri adı ────────────────────

    [Fact]
    public void Yayin_disi_etiketlerde_musteri_adi_kanal_kimliginde_handle_instagramda_eskisi_gibi()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var (named, bare) = (ChannelId("Zq_7"), ChannelId("k9Lm"));
            var labels = new List<Label>
            {
                Lbl("a", "youtube", named, "@ornekkanal"),
                Lbl("b", "youtube", bare, null),
                Lbl("c", "instagram", "ornek.hesap", "Görünen Ad"),
                Lbl("d", "instagram", "baska.hesap", null),
            };
            var vm = new OffBroadcastLabelsViewModel(() => labels, _ => "2026-12-17", _ => false, ids => ids.Count);

            vm.Load();

            vm.Days.Should().ContainSingle().Which.Customers.Select(c => c.Name)
                .Should().Equal("@ornekkanal", "YouTube …k9Lm", "Görünen Ad", "baska.hesap");
        });
        Assert.True(error is null, error);
    }
}
