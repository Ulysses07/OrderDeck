using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Dapper;
using FluentAssertions;
using Moq;
using OrderDeck.App.Formatting;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Tests.App;
using OrderDeck.Tests.Sync;
using OrderDeck.Tests.TestHelpers;
using Xunit;
using static OrderDeck.Tests.Sync.SalesEditTestBed;
using Label = OrderDeck.Core.Sales.Label;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// Müşteri kartı kişi kapsamında (spec 2026-12-21 §6, plan Görev 13). Olay fikstürü: A kayıt formu satırı (telefonlu,
/// adresli, 0 etiket), B sohbet satırı (telefonsuz, 77 etiket); ikisi aynı <c>GroupId</c>'de. Kart A'dan da B'den de
/// açılsa aynı kişiyi gösterir: etiketler, toplamlar, çekilişler, açık kargo uyarısı; iletişim alanı açılan satırda
/// boşsa canlı üyeden gelir ve kaynağı yazılır; TCKN taşınmaz. Bakiye anahtarı temsil satırıdır (A2b).
/// </summary>
public sealed class CustomerDetailViewModelPersonTests : IDisposable
{
    private const string EslemeYokMetni = "Bu müşteri server eşlemesi olmadığı için bakiye gösterilemiyor.";
    private const string Sid = "s1";

    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _customers;
    private readonly LabelRepository _labels;
    private readonly ShipmentRepository _shipments;
    private readonly GiveawayRepository _giveaways;
    private readonly BalanceApiStub _stub = new();

    public CustomerDetailViewModelPersonTests()
    {
        new MigrationRunner(_db).Run();
        // Bitmiş yayın: kart "Tüm etiketler"i gösterir.
        new SessionRepository(_db).Insert(new StreamSession(Sid, null, 100, 150, new[] { "instagram" }, null));
        _customers = new CustomerRepository(_db);
        _labels = new LabelRepository(_db);
        _shipments = new ShipmentRepository(_db);
        _giveaways = new GiveawayRepository(_db);
    }

    public void Dispose() => _db.Dispose();

    private CustomerDetailViewModel Card(IDrawerService? drawers = null)
    {
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 2_000L);
        var sessions = new SessionRepository(_db);
        var customerSvc = new CustomerService(_customers, sessions, _labels, clock);
        var labelSvc = new LabelService(_labels, customerSvc, _db, clock);
        var shipmentSvc = new ShipmentService(_shipments, _labels, _customers,
            new ShippingSettingsProvider(new SalesSyncStateRepository(_db), new AppSettings()), () => 2_000L);
        return new CustomerDetailViewModel(_customers, _labels, labelSvc, _giveaways,
            new StreamSessionService(sessions, clock), _stub.Client(), drawers: drawers, shipments: _shipments,
            shipmentService: shipmentSvc);
    }

    private static string GuidliId() => Guid.NewGuid().ToString("N");
    private static string YerelId() => $"yerel-{Guid.NewGuid():N}";

    private string Satir(string id, string username, string? phone = null, string? address = null,
        string? tckn = null, string? fullName = null, int totalLabels = 0, decimal totalAmount = 0m)
    {
        _customers.Insert(new Customer(id, "instagram", username, null, null, 100, 200, false, null, null,
            totalLabels, totalAmount, BlacklistedAt: null, Address: address, Phone: phone, Tckn: tckn,
            FullName: fullName));
        return id;
    }

    private void Grupla(params string[] ids)
    {
        var groupId = Guid.NewGuid().ToString("N");
        foreach (var id in ids) _customers.SetGroupId(id, groupId);
    }

    private void Sil(string id)
    {
        using var conn = _db.Open();
        conn.Execute("UPDATE Customer SET PurgedAt = 1, Phone = NULL, Address = NULL, FullName = NULL WHERE Id = @id",
            new { id });
    }

    private string[] Etiketler(string customerId, int count, string? shipmentId = null, long addedAt = 110)
        => Enumerable.Range(0, count).Select(i =>
        {
            var id = Guid.NewGuid().ToString("N");
            _labels.Insert(new Label(id, Sid, customerId, "instagram", "x", "aldım", "A1", 100m,
                AddedAt: addedAt + i, PrintedAt: 140) with { ShipmentId = shipmentId });
            return id;
        }).ToArray();

    private string Dosya(string customerId, long createdAt = 500)
    {
        var id = Guid.NewGuid().ToString("N");
        _shipments.Insert(new Shipment(id, customerId, ShipmentStatus.Pending, createdAt, HeldAt: null,
            ShippedAt: null, CumulativeAmount: 0m));
        return id;
    }

    /// <summary>Olay fikstürü: A form satırı (telefon, adres, TCKN; 0 etiket), B sohbet satırı (telefonsuz, 77 etiket).
    /// İkisi GUID'li ve gönderilebilir; telefonlu A temsil satırıdır.</summary>
    private (string A, string B) Olay(bool bEtiketleri = true)
    {
        var a = Satir(GuidliId(), "a", phone: TestPhone.NewE164(), address: "Deneme Mah. 1 Sok. No 2",
            tckn: TestPhone.Digits(11), fullName: "Ali Deneme", totalLabels: 0, totalAmount: 0m);
        var b = Satir(GuidliId(), "b", totalLabels: 77, totalAmount: 7_700m);
        Grupla(a, b);
        if (bEtiketleri) Etiketler(b, 77);
        return (a, b);
    }

    // ─── etiket, toplam, çekiliş ──────────────────────────────────────────────

    [Fact]
    public void A_dan_acilan_kart_77_etiketi_gosterir()
    {
        var (a, b) = Olay();
        var vm = Card();

        vm.Load(a).Should().BeTrue();

        vm.Labels.Should().HaveCount(77);
        vm.Labels.Select(l => l.CustomerId).Distinct().Should().Equal(b);
        vm.ShowLabelAccounts.Should().BeTrue("kişinin birden çok hesabı var: etiket satırında hesap görünür");
    }

    [Fact]
    public void A_dan_ve_B_den_acilan_kart_ayni_toplamlari_gosterir()
    {
        var (a, b) = Olay();
        var vm = Card();

        vm.Load(a).Should().BeTrue();
        var (labelsA, amountA) = (vm.TotalLabelsPrinted, vm.TotalAmount);
        vm.Load(b).Should().BeTrue();

        labelsA.Should().Be(77);
        amountA.Should().Be(7_700m);
        vm.TotalLabelsPrinted.Should().Be(labelsA);
        vm.TotalAmount.Should().Be(amountA);
    }

    [Fact]
    public void A_dan_acilan_kart_B_nin_cekilislerini_gosterir()
    {
        var (a, b) = Olay(bEtiketleri: false);
        foreach (var (g, at) in new[] { ("g1", 300L), ("g2", 400L) })
        {
            _giveaways.Insert(new Giveaway(g, Sid, "kelime", DurationSeconds: 60, WinnerCount: 1,
                PlatformFilter: null, PreventRewinning: true, RandomSeed: "tohum", StartedAt: 200, EndedAt: 500,
                CancelledAt: null, AnimationId: "wheel"));
            _giveaways.AddParticipant(new GiveawayParticipant($"p-{g}", g, b, "instagram", "b", at, IsWinner: false));
        }
        var vm = Card();

        vm.Load(a).Should().BeTrue();

        vm.Giveaways.Should().HaveCount(2);
    }

    // ─── iletişim alanları ────────────────────────────────────────────────────

    [Fact]
    public void Telefon_A_dan_gelir_B_den_acilinca_kaynak_notu_yazar()
    {
        var (a, b) = Olay(bEtiketleri: false);
        var aPhone = _customers.GetById(a)!.Phone;
        var vm = Card();

        vm.Load(b).Should().BeTrue();
        vm.Phone.Should().Be(aPhone);
        vm.PhoneSource.Should().Be("(@a kaydından)");
        vm.Address.Should().Be("Deneme Mah. 1 Sok. No 2");
        vm.AddressSource.Should().Be("(@a kaydından)");
        vm.FullName.Should().Be("Ali Deneme");
        vm.FullNameSource.Should().Be("(@a kaydından)");

        vm.Load(a).Should().BeTrue();
        vm.Phone.Should().Be(aPhone);
        vm.PhoneSource.Should().BeNull("değer açılan satırın kendisinden");
        vm.AddressSource.Should().BeNull();
    }

    [Fact]
    public void TCKN_baska_hesaptan_gosterilmez()
    {
        var (a, b) = Olay(bEtiketleri: false);
        var vm = Card();

        vm.Load(b).Should().BeTrue();
        vm.Tckn.Should().BeNullOrEmpty("TCKN KVKK'da hassas alan: yalnız açılan satırınki");

        vm.Load(a).Should().BeTrue();
        vm.Tckn.Should().Be(_customers.GetById(a)!.Tckn);
    }

    [Fact]
    public void Silinmis_uyenin_adresi_karta_tasinmaz()
    {
        var a = Satir(GuidliId(), "a");
        var b = Satir(GuidliId(), "b", phone: TestPhone.NewE164(), address: "Deneme Mah. 3");
        Grupla(a, b);
        // Silme kişisel alanları temizler; temizlenmemiş bir satır kalsa bile silinmiş üyeden alan okunmaz.
        using (var conn = _db.Open()) conn.Execute("UPDATE Customer SET PurgedAt = 1 WHERE Id = @b", new { b });
        var vm = Card();

        vm.Load(a).Should().BeTrue();

        vm.Address.Should().BeNull();
        vm.AddressSource.Should().BeNull();
        vm.Phone.Should().BeNull();
        vm.PhoneSource.Should().BeNull();
    }

    [Fact]
    public void Silinmis_uyenin_etiketi_silinmis_hesap_diye_gorunur()
    {
        var a = Satir(GuidliId(), "a");
        var b = Satir(GuidliId(), "b");
        Grupla(a, b);
        Etiketler(a, 1);
        Etiketler(b, 2);
        Sil(b);
        var vm = Card();

        vm.Load(a).Should().BeTrue();

        vm.Labels.Should().HaveCount(3, "geçmiş okuması silinmiş üyeyi de sayar (History, A3)");
        var silinmis = vm.Labels.Where(l => l.CustomerId == b).ToList();
        silinmis.Should().HaveCount(2).And.OnlyContain(l => l.Purged);
        silinmis.Select(CustomerIdentityText.AccountText).Should().AllBe("(silinmiş hesap)");
        vm.Labels.Where(l => l.CustomerId == a).Select(CustomerIdentityText.AccountText).Should().AllBe("Instagram @a");
    }

    // ─── açık kargo uyarısı ───────────────────────────────────────────────────

    [Fact]
    public void Iki_acik_dosyada_hesap_dokumlu_uyari()
    {
        var a = Satir(GuidliId(), "a");
        var b = Satir(GuidliId(), "b");
        Grupla(a, b);
        Etiketler(a, 1, Dosya(a, createdAt: 500));
        Etiketler(b, 3, Dosya(b, createdAt: 600));
        var vm = Card();

        vm.Load(a).Should().BeTrue();

        vm.OpenShipmentWarning.Should().Be(
            "Bu kişinin 2 açık kargo dosyası var (Instagram @b: 3 etiket, Instagram @a: 1 etiket). "
            + "Bir sonraki kargo kararı hepsine birden uygulanır.");
    }

    [Fact]
    public void Olayda_A_nin_bos_dosyasi_uyari_dogurmaz()
    {
        var (a, b) = Olay(bEtiketleri: false);
        Dosya(a, createdAt: 400);   // A'nın eski boş Pending dosyası
        Etiketler(b, 77, Dosya(b, createdAt: 600));
        var vm = Card();

        vm.Load(a).Should().BeTrue();

        vm.OpenShipmentWarning.Should().BeNull("etiketi 0 olan açık dosya sayılmaz");
    }

    // ─── bakiye (A2b) ─────────────────────────────────────────────────────────

    [Fact]
    public async Task B_den_acilan_kart_temsil_satiri_A_nin_bakiyesini_okur()
    {
        var (a, b) = Olay(bEtiketleri: false);
        _stub.PanelBalance = 50m;
        var vm = Card();

        vm.Load(b).Should().BeTrue();
        await vm.ReloadBalanceAsync();

        var beklenen = Guid.ParseExact(a, "N");
        _stub.PanelBalanceRequests.Should().NotBeEmpty().And.OnlyContain(id => id == beklenen,
            "kart hangi satırdan açılırsa açılsın bakiye anahtarı temsil satırı");
        vm.TryGetProjectionId(out var hedef).Should().BeTrue();
        hedef.Should().Be(beklenen);
        vm.BalanceLabel.Should().Be("50,00 TL");
    }

    [Fact]
    public async Task B_den_acilan_kartta_diger_bakiye_B_yi_listeler_A_yi_listelemez()
    {
        var (a, b) = Olay(bEtiketleri: false);
        _stub.PanelBalance = 50m;
        _stub.PanelPoolMode = false;
        _stub.PanelMembers.Add((Guid.ParseExact(a, "N"), 50m, false));
        _stub.PanelMembers.Add((Guid.ParseExact(b, "N"), 20m, false));
        var vm = Card();

        vm.Load(b).Should().BeTrue();
        await vm.ReloadBalanceAsync();

        vm.BalanceLabel.Should().Be("50,00 TL");
        vm.OtherMemberBalances.Should().Be("Diğer hesaplardaki bakiye: Instagram @b 20,00 TL");
    }

    [Fact]
    public async Task A_dan_acilan_kartta_ayni_tutar_ve_ayni_diger_bakiye()
    {
        var (a, b) = Olay(bEtiketleri: false);
        _stub.PanelBalance = 50m;
        _stub.PanelPoolMode = false;
        _stub.PanelMembers.Add((Guid.ParseExact(a, "N"), 50m, false));
        _stub.PanelMembers.Add((Guid.ParseExact(b, "N"), 20m, false));
        var vm = Card();

        vm.Load(a).Should().BeTrue();
        await vm.ReloadBalanceAsync();

        vm.BalanceLabel.Should().Be("50,00 TL");
        vm.OtherMemberBalances.Should().Be("Diğer hesaplardaki bakiye: Instagram @b 20,00 TL");
    }

    [Fact]
    public async Task Diger_bakiyede_sifir_atlanir_silinmis_uye_adsiz_yazilir()
    {
        var a = Satir(GuidliId(), "a", phone: TestPhone.NewE164());
        var b = Satir(GuidliId(), "b");
        var c = Satir(GuidliId(), "c");
        Grupla(a, b, c);
        Sil(c);
        _stub.PanelPoolMode = false;
        _stub.PanelMembers.Add((Guid.ParseExact(a, "N"), 10m, false));
        _stub.PanelMembers.Add((Guid.ParseExact(b, "N"), 0m, false));
        _stub.PanelMembers.Add((Guid.ParseExact(c, "N"), 7.5m, true));
        var vm = Card();

        vm.Load(b).Should().BeTrue();
        await vm.ReloadBalanceAsync();

        vm.OtherMemberBalances.Should().Be("Diğer hesaplardaki bakiye: (silinmiş hesap) 7,50 TL");
    }

    [Fact]
    public async Task Eski_sunucuda_PoolMode_yoksa_diger_bakiye_yok()
    {
        // Eski sunucu Members'ı iki kipte de döner ve kipi söylemez: havuz kipinde B'nin 20 TL'si gösterilen toplamın
        // içindedir; "Diğer hesaplardaki bakiye" onu toplamın üstüne eklenmiş gibi gösterirdi. Kip bilinmiyorsa bugünkü
        // kart (satır yok).
        var (a, b) = Olay(bEtiketleri: false);
        _stub.PanelBalance = 70m;
        _stub.PanelMembers.Add((Guid.ParseExact(a, "N"), 50m, false));
        _stub.PanelMembers.Add((Guid.ParseExact(b, "N"), 20m, false));
        var vm = Card();

        vm.Load(a).Should().BeTrue();
        await vm.ReloadBalanceAsync();

        vm.BalanceLabel.Should().Be("70,00 TL");
        vm.OtherMemberBalances.Should().BeNull();
    }

    [Fact]
    public async Task Havuz_kipinde_diger_bakiye_yok()
    {
        var (a, b) = Olay(bEtiketleri: false);
        _stub.PanelPoolMode = true;
        _stub.PanelMembers.Add((Guid.ParseExact(a, "N"), 50m, false));
        _stub.PanelMembers.Add((Guid.ParseExact(b, "N"), 20m, false));
        var vm = Card();

        vm.Load(b).Should().BeTrue();
        await vm.ReloadBalanceAsync();

        vm.OtherMemberBalances.Should().BeNull();
    }

    [Fact]
    public async Task Gruplu_kiside_hic_gonderilebilir_uye_yoksa_bugunku_metin()
    {
        var a = Satir(YerelId(), "a", phone: TestPhone.NewE164());
        var b = Satir(YerelId(), "b");
        Grupla(a, b);
        var vm = Card();

        vm.Load(b).Should().BeTrue();
        await vm.ReloadBalanceAsync();

        vm.BalanceError.Should().Be(EslemeYokMetni);
        vm.BalanceLoaded.Should().BeFalse();
        vm.OtherMemberBalances.Should().BeNull();
        _stub.PanelBalanceRequests.Should().BeEmpty();
        vm.TryGetProjectionId(out _).Should().BeFalse();
    }

    /// <summary>Çekmeceyi kurar ve testin verdiği işi yapar (gerçek AddBalanceDrawer, STA'da).</summary>
    private sealed class FormDrawers(Action<object> onShow) : IDrawerService
    {
        public List<string> Titles { get; } = new();

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent)
        {
            Titles.Add(title);
            var drawer = new Drawer(title);
            onShow(buildContent(drawer));
            return drawer.Completion;
        }

        public bool CloseTop() => false;
    }

    /// <summary>Kartı <paramref name="opened"/>'dan açar, Bakiye Ekle çekmecesine 25 TL yazıp kaydeder; refund-full
    /// isteklerinin Id'lerini döner.</summary>
    private IReadOnlyList<Guid> BakiyeEkle(string opened)
    {
        IReadOnlyList<Guid> requests = [];
        ThemeTestHost.RunOnSta(() =>
        {
            AddBalanceDrawer? form = null;
            var vm = Card(new FormDrawers(content => form = (AddBalanceDrawer)content));
            vm.Load(opened).Should().BeTrue();
            var dispatcher = Dispatcher.CurrentDispatcher;
            Task? adding = null;
            dispatcher.InvokeAsync(() => adding = vm.AddBalanceCommand.ExecuteAsync(null));
            WpfWait.Until(() => form is not null).Should().BeTrue("Bakiye Ekle çekmecesi açılır");
            ((TextBox)form!.FindName("TbAmount")).Text = "25";
            dispatcher.InvokeAsync(() =>
                ((Button)form.FindName("BtnSave")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
            WpfWait.Until(() => adding is { IsCompleted: true }).Should().BeTrue("kayıt biter, çekmece kapanır");
            form.Saved.Should().BeTrue();
            requests = _stub.RefundRequests;
        }).Should().BeNull();
        return requests;
    }

    [Fact]
    public void Bakiye_Ekle_B_den_acilan_kartta_temsil_satirina_yazar()
    {
        var (a, b) = Olay(bEtiketleri: false);

        var istekler = BakiyeEkle(b);

        istekler.Should().Equal(new[] { Guid.ParseExact(a, "N") }, "Bakiye Ekle temsil satırına yazar, B'ye istek yok");
    }

    [Fact]
    public void Canli_gonderilebilir_uye_yoksa_Bakiye_Ekle_silinmis_temsil_satirina_gider()
    {
        // Review Focus 4, spec §5 istisnası: A canlı ama GUID'siz, B silinmiş GUID → temsil satırı B.
        var a = Satir(YerelId(), "a", phone: TestPhone.NewE164());
        var b = Satir(GuidliId(), "b");
        Grupla(a, b);
        Sil(b);
        _customers.GetPerson(a).OwnerId.Should().Be(b, "ön koşul: kişinin tek gönderilebilir üyesi silinmiş B");

        var istekler = BakiyeEkle(a);

        istekler.Should().Equal(new[] { Guid.ParseExact(b, "N") });
    }

    // ─── çekmece ──────────────────────────────────────────────────────────────

    private static IEnumerable<DependencyObject> Agac(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Agac(System.Windows.Media.VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    private static IReadOnlyList<string> GorunenMetinler(DependencyObject root)
        => Agac(root).OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text).ToList();

    [Fact]
    public void Kart_cekmecesi_alan_kaynagini_ve_etiket_satirinda_hesabi_cizer()
    {
        var a = Satir(GuidliId(), "a", phone: TestPhone.NewE164());
        var b = Satir(GuidliId(), "b");
        Grupla(a, b);
        Etiketler(b, 1);
        _stub.PanelFails = true;   // bakiye okuması arka planda koleksiyona dokunmasın

        ThemeTestHost.RunOnSta(() =>
        {
            var vm = Card();
            vm.Load(b).Should().BeTrue();
            var window = WpfWait.OffScreenWindow(CustomerDetailDrawer.Create(vm), width: 400, height: 900);
            try
            {
                ThemeTestHost.Pump();
                GorunenMetinler(window).Should().Contain("(@a kaydından)", "telefon A'dan geldi, kaynağı yazılır");

                Agac(window).OfType<TabControl>().Single().SelectedIndex = 1;   // Etiketler
                window.UpdateLayout();
                ThemeTestHost.Pump();
                GorunenMetinler(window).Should().Contain("Instagram @b", "birden çok hesapta etiket satırı hesabı gösterir");
            }
            finally
            {
                window.Close();
            }
        }).Should().BeNull();
    }

    // ─── Ayır ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Ayir_sonrasi_kart_tek_satira_doner()
    {
        var (a, b) = Olay();
        Etiketler(a, 2);
        var vm = Card();
        vm.Load(a).Should().BeTrue();
        vm.Labels.Should().HaveCount(79);

        _customers.UnmergeGroup(_customers.GetById(a)!.GroupId!);
        vm.Load(a).Should().BeTrue();

        vm.Labels.Should().HaveCount(2);
        vm.Labels.Should().OnlyContain(l => l.CustomerId == a);
        vm.TotalLabelsPrinted.Should().Be(0, "başlık toplamı yalnız açılan satırın");
        vm.ShowLabelAccounts.Should().BeFalse();
        vm.Phone.Should().NotBeNull();

        vm.Load(b).Should().BeTrue();
        vm.Labels.Should().HaveCount(77);
        vm.Phone.Should().BeNull("Ayır'dan sonra telefon başka hesaptan gelmez");
        vm.PhoneSource.Should().BeNull();
    }
}

/// <summary>
/// Kartın yayın dışı satışı kişi kapsamında (spec 2026-12-21 §7.2, plan Görev 13): satış hesabı
/// <see cref="SaleAccountRule"/> ile seçilir ve çekmece hesabı yazar; kişinin bir üyesinde sonucu bilinmeyen satış
/// varsa satış o üyeye açılır, böylece yönlendiricinin tek bekleyen satış koruması kişi genelinde çalışır. Gerçek
/// yönlendirici ve sahte sunucu (<see cref="SalesEditTestBed"/>).
/// </summary>
public sealed class CustomerDetailViewModelPersonSaleTests : IDisposable
{
    private readonly SalesEditTestBed _bed = new();

    public void Dispose() => _bed.Dispose();

    private sealed class ScriptedDrawers : IDrawerService
    {
        public Func<Task<bool>>? OnShow { get; set; }

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent)
            => OnShow?.Invoke() ?? Task.FromResult(false);

        public bool CloseTop() => false;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            System.Threading.CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    private sealed class FixedClock : IClock
    {
        public long UnixNow() => 1_791_000_000L;
    }

    private CustomerDetailViewModel Card(IDrawerService drawers)
    {
        var balanceApi = new LicenseApiClient(
            new HttpClient(new StubHandler()) { BaseAddress = new Uri("https://stub") }, new LicenseTokenStore());
        return new CustomerDetailViewModel(_bed.Customers, _bed.LabelRepo, _bed.Labels, new GiveawayRepository(_bed.Db),
            new StreamSessionService(_bed.Sessions, new FixedClock()), balanceApi, drawers,
            editor: _bed.Router, catalog: new CatalogReplicaRepository(_bed.Db));
    }

    /// <summary>Mod On, hazır lisans, tek ürün (kupa); A ve B sunucuda ve yerelde, aynı kişide; B'nin etiketi daha
    /// yeni. Dönen: (A, B, yayın).</summary>
    private (string A, string B, string Session) Seed()
    {
        _bed.ModeOn();
        _bed.Server.OffBroadcastReady = true;
        var mug = Guid.NewGuid();
        _bed.Server.SeedSaleProduct(mug, "SK00202", "Kupa");
        new CatalogReplicaRepository(_bed.Db).Replace(
            [new CatalogProduct(N(mug), null, "SK00202", "SK00202", "Kupa", 120m, null, null, null, null, null, null, 0)],
            [new CatalogVariant(N(Guid.NewGuid()), N(mug), null, null, null, true, 0)],
            [], []);

        string Musteri(string username)
        {
            var id = Guid.NewGuid();
            _bed.Server.SeedCustomer(id, "instagram", username, null);
            _bed.Customers.Insert(new Customer(N(id), "instagram", username, null, null, 100, 200, false, null, null,
                0, 0m, null, null, null));
            return N(id);
        }

        var a = Musteri("a");
        var b = Musteri("b");
        var groupId = Guid.NewGuid().ToString("N");
        _bed.Customers.SetGroupId(a, groupId);
        _bed.Customers.SetGroupId(b, groupId);
        var session = _bed.LocalSession(ended: true);
        Etiket(session, a, addedAt: 600);
        Etiket(session, b, addedAt: 700);
        return (a, b, session);
    }

    private void Etiket(string session, string customerId, long addedAt)
        => _bed.LabelRepo.Insert(new Label(Guid.NewGuid().ToString("N"), session, customerId, "instagram", "x", "aldım",
            "A1", 100m, addedAt, 650));

    [Fact]
    public async Task Satis_hesabi_son_etiketin_hesabi()
    {
        var (a, b, _) = Seed();
        var drawers = new ScriptedDrawers();
        var card = Card(drawers);
        card.Load(a).Should().BeTrue();
        string? text = null;
        drawers.OnShow = () =>
        {
            text = card.OffBroadcastSale!.SaleAccountText;
            return Task.FromResult(false);
        };

        await card.AddOffBroadcastSaleCommand.ExecuteAsync(null);

        text.Should().Be("Satış Instagram @b hesabına yazılır.");
    }

    [Fact]
    public async Task B_de_bekleyen_satis_varken_A_ya_etiket_inse_de_yeni_satis_acilmaz()
    {
        var (a, b, session) = Seed();
        var drawers = new ScriptedDrawers();
        var card = Card(drawers);
        card.Load(a).Should().BeTrue();
        drawers.OnShow = async () =>
        {
            var vm = card.OffBroadcastSale!;
            vm.SearchText = "kupa";
            vm.AddCommand.Execute(vm.Results.Single());
            _bed.Server.LoseNextResponse(FakeSalesServer.Commands);
            await vm.SaveCommand.ExecuteAsync(null);
            vm.IsSaved.Should().BeFalse("yanıt kayboldu: sonucu bilinmiyor");
            return false;
        };
        await card.AddOffBroadcastSaleCommand.ExecuteAsync(null);
        var first = _bed.Server.CommandCalls.Should().ContainSingle().Subject.Command;
        first.Payload!.Value.GetProperty("customerId").GetString().Should().Be(b, "satış hesabı son etiketin hesabı B");
        _bed.StateReceivedAt = DateTimeOffset.UtcNow.AddSeconds(1);   // yeni sales/state: yeniden çevrimiçi

        Etiket(session, a, addedAt: 800);   // A'ya daha yeni etiket iner
        card.Load(a).Should().BeTrue();
        string? text = null;
        drawers.OnShow = async () =>
        {
            var vm = card.OffBroadcastSale!;
            text = vm.SaleAccountText;
            vm.SearchText = "kupa";
            vm.AddCommand.Execute(vm.Results.Single());
            vm.Lines[0].PriceText = "99";   // farklı satış
            await vm.SaveCommand.ExecuteAsync(null);
            vm.Error.Should().Be(SalesCommandMessages.OffBroadcastSalePending);
            return false;
        };

        await card.AddOffBroadcastSaleCommand.ExecuteAsync(null);

        text.Should().Be("Satış Instagram @b hesabına yazılır.", "bekleyen satışın üyesi son etiketten önce gelir");
        _bed.Server.CommandCalls.Should().ContainSingle("kişide bekleyen satış varken yeni niyet açılmaz");
    }
}
