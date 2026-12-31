using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using OrderDeck.App.Formatting;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Tests.App;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// Müşteri kartının şirket adına fatura satırı ve "Şirket faturasını kaldır" (spec 2026-12-23 §8; plan Görev 10). Satır
/// kişi düzeyindedir: kişinin silinmemiş üyelerinden <see cref="InvoiceBlockRule"/> ile, kart hangi hesaptan açılırsa
/// açılsın aynı. Kaldırma onaydan sonra kişinin bütün canlı satırlarında bloğu damgalı boş yapar ve satırlar gönderime
/// girer; hesaplar ya da blok kart gösterildikten sonra değiştiyse onay açılmaz. Blok kayıt formunun yazarıyla
/// (<see cref="CustomerRepository.UpsertPersonFromIntake"/>, Görev 7) yazılır. Düzenek
/// <see cref="CustomerDetailViewModelPersonTests"/>'inki; onay Moq <see cref="IDrawerService"/>. Damgalar unix ms.
/// </summary>
public sealed class CustomerDetailInvoiceTests : IDisposable
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";
    private const string OtherTitle = "Örnek Tekstil 2 Ltd. Şti.";
    private const string FullName = "Örnek Müşteri";
    private const string IgHandle = "ornek_hesap";
    private const string TtHandle = "ornekhesap";
    private const string RemoveTitle = "Şirket faturasını kaldır";
    private const string ConfirmText =
        "Bu kişinin şirket adına fatura bilgisi bütün hesaplarından kaldırılsın mı? "
        + "Bundan sonraki faturalar kişinin kendi bilgileriyle kesilir.";
    private const string ChangedMessage =
        "Bağlı hesaplar veya fatura bilgisi değişti. Bilgi görünüyorsa işlemi yeniden onaylayın.";
    private const string BankScopeMessage = "Banka kapsamı değişti. Müşteri kartını yeniden açın.";
    private const string UnverifiedMessage =
        "Fatura bilgisinin güncel durumu doğrulanamadı. Müşteri kartını yeniden açın.";

    /// <summary>Bloğun sekiz parçası (damga ayrı), göç 056'nın kolonları.</summary>
    private static readonly string[] BlockColumns =
    {
        "InvoiceTitle", "InvoiceTaxNumber", "InvoiceTaxOffice", "InvoiceEInvoiceDeclared",
        "InvoiceAddressSameAsShipping", "InvoiceCity", "InvoiceDistrict", "InvoiceAddress",
    };

    private static readonly (string Platform, string Username)[] Instagram = { ("instagram", IgHandle) };
    private static readonly (string Platform, string Username)[] Both = { ("instagram", IgHandle), ("tiktok", TtHandle) };

    // Form gönderim anları (unix ms). Yalnız sıra önemli; hepsi bugünden eski.
    private static readonly long T1 = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly long T2 = T1 + 3_600_000;
    private static readonly long T3 = T2 + 3_600_000;

    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _customers;
    private readonly LabelRepository _labels;
    private readonly GiveawayRepository _giveaways;

    // Bakiye okuması arka planda karta dokunmasın (çizim testleri).
    private readonly BalanceApiStub _stub = new() { PanelFails = true };

    public CustomerDetailInvoiceTests()
    {
        new MigrationRunner(_db).Run();
        _customers = new CustomerRepository(_db);
        _labels = new LabelRepository(_db);
        _giveaways = new GiveawayRepository(_db);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Yazma kilidi kancası (<see cref="CustomerDetailViewModelTests"/>'teki <c>WriteLockHookDb</c>'nin aynası,
    /// yalnız <see cref="AfterNextBegin"/>): kurulduktan sonra açılan ilk bağlantıda işlem başlarken
    /// (<see cref="DbWrite.Begin"/>) bir kez çalışır.</summary>
    private sealed class WriteLockHookDb(InMemorySqlite db) : IDbConnectionFactory
    {
        public Action? AfterNextBegin { get; set; }

        public IDbConnection Open()
        {
            var inner = db.Open();
            if (AfterNextBegin is not { } afterBegin) return inner;

            var connection = new Mock<IDbConnection>();
            connection.SetupGet(c => c.State).Returns(() => inner.State);
            connection.Setup(c => c.CreateCommand()).Returns(inner.CreateCommand);
            connection.Setup(c => c.Dispose()).Callback(inner.Dispose);
            connection.Setup(c => c.BeginTransaction()).Returns(() =>
            {
                var transaction = inner.BeginTransaction();
                AfterNextBegin = null;
                afterBegin();
                return transaction;
            });
            return connection.Object;
        }
    }

    /// <param name="customers">Kartın deposu; verilmezse testin deposu (ör. <see cref="WriteLockHookDb"/> üstünde bir
    /// depo verilir).</param>
    private CustomerDetailViewModel Card(IDrawerService? drawers = null, ILogger<CustomerDetailViewModel>? log = null,
        CustomerRepository? customers = null)
    {
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 2_000L);
        var sessions = new SessionRepository(_db);
        var customerSvc = new CustomerService(_customers, sessions, _labels, clock);
        var labelSvc = new LabelService(_labels, customerSvc, _db, clock);
        return new CustomerDetailViewModel(customers ?? _customers, _labels, labelSvc, _giveaways,
            new StreamSessionService(sessions, clock), _stub.Client(), drawers: drawers, log: log);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>İki Id, ordinal sırayla: eşit damgada ilki kazanır (<see cref="InvoiceBlockRule"/>).</summary>
    private static (string First, string Second) OrderedIds()
    {
        var (x, y) = (NewId(), NewId());
        return string.CompareOrdinal(x, y) < 0 ? (x, y) : (y, x);
    }

    /// <summary>Sohbetten açılmış gibi, bloksuz ve adsız satır.</summary>
    private string Row(string platform, string username, string? id = null)
    {
        id ??= NewId();
        _customers.Insert(new Customer(id, platform, username, DisplayName: null, AvatarUrl: null, FirstSeenAt: 100,
            LastSeenAt: 200, IsBlacklisted: false, BlacklistReason: null, Notes: null, TotalLabelsPrinted: 0,
            TotalAmount: 0m, BlacklistedAt: null, Address: null, Phone: null));
        return id;
    }

    /// <summary>Kargo adresiyle aynı fatura adresli şirket bloğu; vergi no her çağrıda üretilir.</summary>
    private static InvoiceBlock Company(string title = Title) => new(
        title, TestVkn.NewValid(), "Kadıköy", EInvoiceDeclared: false, AddressSameAsShipping: true,
        City: null, District: null, Address: null);

    /// <summary>Kayıt formu (Görev 7'nin yazarı): vergi no doluysa blok formdaki kimliklerin satırlarına formun
    /// damgasıyla BÜTÜN yazılır. Dönen: formun grubu.</summary>
    private string Form((string Platform, string Username)[] identities, long at, InvoiceBlock? invoice,
        string fullName = FullName, IntakeApplyMode mode = IntakeApplyMode.Stamped)
        => _customers.UpsertPersonFromIntake(
            identities.Select(i => (i.Platform, i.Username, (string?)null)).ToList(),
            fullName, "", phone: null, email: null, tckn: null, whatsAppConsent: false, smsConsent: false,
            nowUnix: 1000, formId: Guid.NewGuid(), submittedAtMs: at, mode: mode, invoice: invoice);

    private string IdOf(string platform, string username) => _customers.FindByPlatformAndUsername(platform, username)!.Id;

    /// <summary>İki kimliğin (instagram, tiktok) satırları.</summary>
    private string[] Rows() => new[] { IdOf("instagram", IgHandle), IdOf("tiktok", TtHandle) };

    private object?[] BlockValues(string id)
    {
        using var c = _db.Open();
        return BlockColumns
            .Select(col => c.ExecuteScalar<object?>($"SELECT {col} FROM Customer WHERE Id = @id", new { id }))
            .ToArray();
    }

    private long? Stamp(string id)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long?>("SELECT InvoiceChangedAt FROM Customer WHERE Id = @id", new { id });
    }

    /// <summary>Yalnız blok damgasını yazar (parçalar aynı: damga tetikleyicisi çalışmaz).</summary>
    private void SetStamp(string id, long? value)
    {
        using var c = _db.Open();
        c.Execute("UPDATE Customer SET InvoiceChangedAt = @value WHERE Id = @id", new { id, value });
    }

    private long Seq(string id)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long>("SELECT SyncSeq FROM Customer WHERE Id = @id", new { id });
    }

    private long MaxSeq()
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long>("SELECT COALESCE(MAX(SyncSeq), 0) FROM Customer");
    }

    /// <summary>Satırın blok parçaları, damgası ve gönderim sırası tek metinde (değişmedi denetimi).</summary>
    private string Snapshot(string id)
        => string.Join("|", BlockValues(id).Select(v => v?.ToString() ?? "NULL")) + $"|{Stamp(id)}|{Seq(id)}";

    private IEnumerable<string> Pushed(long sinceSeq)
        => new CustomerSyncRepository(_db).GetForPush(sinceSeq, 100).Select(r => r.Id);

    /// <summary>Onay çekmecesi, <paramref name="confirm"/> ile kapanır. Kurulan içerik <paramref name="built"/>'e.</summary>
    private static Mock<IDrawerService> Confirm(bool confirm, Action<Func<Drawer, object>>? built = null)
    {
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.Setup(d => d.ShowAsync(RemoveTitle, It.IsAny<Func<Drawer, object>>()))
            .Callback<string, Func<Drawer, object>>((_, build) => built?.Invoke(build))
            .ReturnsAsync(confirm);
        return drawers;
    }

    private static void VerifyConfirms(Mock<IDrawerService> drawers, int times)
        => drawers.Verify(d => d.ShowAsync(RemoveTitle, It.IsAny<Func<Drawer, object>>()), Times.Exactly(times));

    /// <summary>Onay çekmecesinin içeriğini kurar (STA): ileti metni ve onay düğmesinin yazısı.</summary>
    private static (string Message, string Button) ConfirmContent(Func<Drawer, object> build)
    {
        (string, string) content = default;
        ThemeTestHost.RunOnSta(() =>
        {
            var view = (MessageDrawer)build(new Drawer(RemoveTitle));
            content = (((TextBlock)view.FindName("MessageText")).Text,
                (string)((Button)view.FindName("ConfirmButton")).Content);
        }).Should().BeNull();
        return content;
    }

    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Tree(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    /// <summary>Kartı <paramref name="openFrom"/>'dan açıp çekmece görünümünde çizer (İletişim sekmesi seçili): görünen
    /// metinler, metin kutuları ve düğmeler (yazısı, etkin mi).</summary>
    private (List<string> Texts, List<string> Fields, List<(string Text, bool Enabled)> Buttons) Draw(string openFrom)
    {
        var drawn = (Texts: new List<string>(), Fields: new List<string>(), Buttons: new List<(string, bool)>());
        ThemeTestHost.RunOnSta(() =>
        {
            var vm = Card(Mock.Of<IDrawerService>());
            vm.Load(openFrom).Should().BeTrue();
            var window = WpfWait.OffScreenWindow(CustomerDetailDrawer.Create(vm), width: 400, height: 900);
            try
            {
                ThemeTestHost.Pump();
                var tree = Tree(window).ToList();
                drawn.Texts.AddRange(tree.OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text));
                drawn.Fields.AddRange(tree.OfType<TextBox>().Where(t => t.IsVisible).Select(t => t.Text));
                drawn.Buttons.AddRange(tree.OfType<Button>().Where(b => b.IsVisible)
                    .Select(b => (b.Content as string ?? "", b.IsEnabled)));
            }
            finally
            {
                window.Close();
            }
        }).Should().BeNull();
        return drawn;
    }

    // ─── satır ────────────────────────────────────────────────────────────────

    [Fact]
    public void Kart_kisinin_baska_hesabindaki_blogu_gosterir()
    {
        // Formu instagram'la doldurdu (Ad Soyad ve adres boş); alışveriş aynı kişinin tiktok hesabından.
        var block = Company();
        var group = Form(Instagram, T1, block, fullName: "");
        var instagram = IdOf("instagram", IgHandle);
        var tiktok = Row("tiktok", TtHandle);
        _customers.SetGroupId(tiktok, group);
        _customers.GetById(tiktok)!.Invoice.Should().BeNull("ön koşul: açılan satırda blok yok");
        var vm = Card(new Mock<IDrawerService>(MockBehavior.Strict).Object);

        vm.Load(tiktok).Should().BeTrue();

        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(block));
        vm.HasContactInfo.Should().BeTrue("İletişim sekmesini fatura satırı da açar: kişide başka iletişim alanı yok");
        vm.RemoveInvoiceCommand.CanExecute(null).Should().BeTrue();

        vm.Load(instagram).Should().BeTrue();
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(block), "kart hangi hesaptan açılırsa açılsın aynı kişi");
    }

    [Theory]
    [InlineData("S1")]   // eşit damga: Id sırasıyla silinmiş satır öne geçerdi
    [InlineData("S2")]   // daha yeni damga
    public void Silinmis_uyenin_kalan_damgasi_canli_blogu_gizlemez(string stamp)
    {
        var (purged, live) = OrderedIds();
        Row("instagram", IgHandle, live);
        Row("tiktok", TtHandle, purged);
        var block = Company();
        Form(Both, T1, block);                                            // iki satırda da blok, damga S1
        _customers.RecordPurge("tiktok", TtHandle, purgedAtUnix: 5000);   // KVKK: parçalar boşalır, damga kalır
        if (stamp == "S2") SetStamp(purged, T2);
        BlockValues(purged).Should().OnlyContain(v => v == null);
        Stamp(purged).Should().Be(stamp == "S1" ? T1 : T2);
        InvoiceBlockRule.PickForPerson(new[] { live, purged }.Select(id => _customers.GetById(id)!)
                .Select(c => new InvoiceBlockCandidate(c.Id, c.GroupId, c.Invoice, c.InvoiceChangedAt)))
            .Should().BeNull("ön koşul: silinmiş satır aday olsaydı kalan damgası kaldırma okunurdu");
        var vm = Card(new Mock<IDrawerService>(MockBehavior.Strict).Object);

        vm.Load(live).Should().BeTrue();

        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(block));
        vm.RemoveInvoiceCommand.CanExecute(null).Should().BeTrue();
        var drawn = Draw(live);
        drawn.Texts.Should().Contain("FATURA");
        drawn.Fields.Should().Contain(InvoiceText.CardLine(block));
        drawn.Buttons.Should().Contain((RemoveTitle, true), "\"Şirket faturasını kaldır\" görünür ve etkin");
    }

    [Fact]
    public void Blok_yoksa_satir_ve_kaldir_yok()
    {
        // Bireysel form (vergi no yok); aynı kişinin silinmiş ama blok değerleri duran eski satırı: kişinin canlı bloğu
        // yok, silinmiş üyeden alan alınmaz. Silme bloğu her sürümde boşaltır (bloğu bilmeyen önceki sürümünki de: göç
        // 056'nın Customer_purge_invoice_au'su); kartın süzgeci savunma derinliğidir, değerler silmeden sonra PurgedAt'e
        // dokunmadan geri yazılır.
        Form(Instagram, T1, invoice: null);
        var instagram = IdOf("instagram", IgHandle);
        var group = _customers.GetById(instagram)!.GroupId!;
        var oldBlock = Company();
        Form(new[] { ("tiktok", TtHandle) }, T1, oldBlock);
        var old = IdOf("tiktok", TtHandle);
        _customers.SetGroupId(old, group);
        var columns = InvoiceBlock.ColumnsOf(oldBlock);
        using (var c = _db.Open())
        {
            c.Execute("UPDATE Customer SET PurgedAt = 1 WHERE Id = @old", new { old });
            c.Execute(@"UPDATE Customer SET InvoiceTitle = @Title, InvoiceTaxNumber = @TaxNumber,
                               InvoiceTaxOffice = @TaxOffice, InvoiceEInvoiceDeclared = @EInvoiceDeclared,
                               InvoiceAddressSameAsShipping = @AddressSameAsShipping
                         WHERE Id = @old",
                new
                {
                    old, columns.Title, columns.TaxNumber, columns.TaxOffice, columns.EInvoiceDeclared,
                    columns.AddressSameAsShipping,
                });
        }
        _customers.GetById(old)!.Invoice.Should().NotBeNull("ön koşul: silinmiş satırda blok değerleri duruyor");
        var vm = Card(new Mock<IDrawerService>(MockBehavior.Strict).Object);

        vm.Load(instagram).Should().BeTrue();

        vm.InvoiceLine.Should().BeNull("\"Fatura: Bireysel\" yazılmaz, satır hiç yok");
        vm.RemoveInvoiceCommand.CanExecute(null).Should().BeFalse();
        vm.HasContactInfo.Should().BeTrue("ön koşul: İletişim sekmesi formun Ad Soyad'ıyla görünür");
        var drawn = Draw(instagram);
        drawn.Texts.Should().Contain("AD SOYAD", "İletişim sekmesi çizildi");
        drawn.Texts.Should().NotContain("FATURA");
        drawn.Buttons.Select(b => b.Text).Should().NotContain(RemoveTitle);
    }

    // ─── kaldırma ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Kaldir_onaylaninca_butun_canli_satirlar_damgali_bos_ve_gonderime_girer()
    {
        // Kişi: instagram (formdan bloklu), tiktok (bloksuz sohbet hesabı), facebook (silinmiş: blok boşaltılmış,
        // damgası kalmış). Kart bloksuz tiktok satırından açılır.
        var block = Company();
        var group = Form(new[] { ("instagram", IgHandle), ("facebook", IgHandle) }, T1, block);
        var instagram = IdOf("instagram", IgHandle);
        var facebook = IdOf("facebook", IgHandle);
        var tiktok = Row("tiktok", TtHandle);
        _customers.SetGroupId(tiktok, group);
        _customers.RecordPurge("facebook", IgHandle, purgedAtUnix: 5000);
        var purgedBefore = Snapshot(facebook);
        var watermark = MaxSeq();
        var log = new CapturingLogger<CustomerDetailViewModel>();
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Drawer, object>? built = null;
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.Setup(d => d.ShowAsync(RemoveTitle, It.IsAny<Func<Drawer, object>>()))
            .Callback<string, Func<Drawer, object>>((_, build) => built = build)
            .Returns(confirmation.Task);
        var vm = Card(drawers.Object, log);
        vm.Load(tiktok).Should().BeTrue();
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(block));
        var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var pending = vm.RemoveInvoiceCommand.ExecuteAsync(null);
        VerifyConfirms(drawers, 1);
        vm.RefreshRecipientPays();   // çekmecenin 2 sn'lik tazelemesi onay açıkken de koşar: onayı düşürmez
        confirmation.SetResult(true);
        await pending;

        foreach (var id in new[] { instagram, tiktok })
        {
            BlockValues(id).Should().OnlyContain(v => v == null, "sekiz parça boş");
            Stamp(id).Should().BeGreaterThanOrEqualTo(startedAt, "açık damga: kaldırma anı (damgalı boş blok)");
            _customers.GetById(id)!.Invoice.Should().BeNull();
        }
        Stamp(instagram).Should().BeGreaterThan(T1);
        Pushed(watermark).Should().Contain(new[] { instagram, tiktok }).And.NotContain(facebook);
        Snapshot(facebook).Should().Be(purgedBefore, "silinmiş üyeye dokunulmaz");
        vm.InvoiceLine.Should().BeNull();
        vm.InvoiceMessage.Should().BeNull();
        vm.RemoveInvoiceCommand.CanExecute(null).Should().BeFalse();
        foreach (var entry in log.Entries)
            entry.Full.Should().NotContain(block.TaxNumber).And.NotContain(Title);
        ConfirmContent(built!).Should().Be((ConfirmText, "Kaldır"));
    }

    [Fact]
    public async Task Vazgecilince_hicbir_sey_yazilmaz()
    {
        var block = Company();
        Form(Both, T1, block);
        var ids = Rows();
        var before = ids.Select(Snapshot).ToList();
        var drawers = Confirm(false);
        var vm = Card(drawers.Object);
        vm.Load(ids[0]).Should().BeTrue();

        await vm.RemoveInvoiceCommand.ExecuteAsync(null);

        VerifyConfirms(drawers, 1);
        ids.Select(Snapshot).Should().Equal(before);
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(block));
        vm.InvoiceMessage.Should().BeNull();
        vm.RemoveInvoiceCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Uyeler_ya_da_blok_degistiyse_onay_acilmaz_ileti_gosterilir()
    {
        var first = Company();
        var group = Form(Both, T1, first);
        var ids = Rows();
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        var vm = Card(drawers.Object);
        vm.Load(ids[0]).Should().BeTrue();
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(first));

        // Blok değişti: kart gösterildikten sonra daha yeni bir Kurumsal form indi.
        var second = Company(OtherTitle);
        Form(Both, T2, second);
        var afterForm = ids.Select(Snapshot).ToList();
        await vm.RemoveInvoiceCommand.ExecuteAsync(null);

        VerifyConfirms(drawers, 0);
        vm.InvoiceMessage.Should().Be(ChangedMessage);
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(second), "kart güncel hâliyle gösterilir");
        ids.Select(Snapshot).Should().Equal(afterForm, "tıklama hiçbir şey yazmadı");

        // Üyeler değişti: kişiye yeni bir hesap katıldı.
        var joined = Row("facebook", IgHandle);
        _customers.SetGroupId(joined, group);
        var joinedBefore = Snapshot(joined);
        await vm.RemoveInvoiceCommand.ExecuteAsync(null);

        VerifyConfirms(drawers, 0);
        vm.InvoiceMessage.Should().Be(ChangedMessage);
        vm.Identities.Should().HaveCount(3, "kart güncel hesaplarla gösterilir");
        ids.Select(Snapshot).Should().Equal(afterForm);
        Snapshot(joined).Should().Be(joinedBefore);

        // Onay açıkken blok yine değişirse kaldırma yazılmaz: yazma kilidi altında küme yeniden doğrulanır.
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        drawers.Setup(d => d.ShowAsync(RemoveTitle, It.IsAny<Func<Drawer, object>>())).Returns(confirmation.Task);
        var pending = vm.RemoveInvoiceCommand.ExecuteAsync(null);
        VerifyConfirms(drawers, 1);
        var third = Company();
        Form(Both, T3, third);
        confirmation.SetResult(true);
        await pending;

        vm.InvoiceMessage.Should().Be(ChangedMessage);
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(third));
        foreach (var id in ids) Stamp(id).Should().Be(T3, "onay açıkken inen blok kalır");
        _customers.GetById(ids[0])!.Invoice.Should().Be(third);

        // Bilgi görünüyor: yeniden onaylanınca kaldırılır.
        drawers.Setup(d => d.ShowAsync(RemoveTitle, It.IsAny<Func<Drawer, object>>())).ReturnsAsync(true);
        await vm.RemoveInvoiceCommand.ExecuteAsync(null);

        VerifyConfirms(drawers, 2);
        vm.InvoiceMessage.Should().BeNull();
        vm.InvoiceLine.Should().BeNull();
        foreach (var id in ids.Append(joined))
        {
            BlockValues(id).Should().OnlyContain(v => v == null);
            Stamp(id).Should().NotBeNull("bütün canlı satırlarda damgalı boş");
        }
    }

    [Fact]
    public async Task Kaldirdan_sonra_eski_tarihli_form_blogu_geri_getirmez_yeni_form_getirir()
    {
        // Review Focus 4: kaldırmadan önce gönderilmiş ama geç işlenen form (geç bilgisayarın damgalı oynatması ya da
        // taze bilgisayarın doldurması) bloğu geri getirmez; kaldırmadan sonra gönderilen Kurumsal form getirir.
        Form(Both, T1, Company());
        var ids = Rows();
        var drawers = Confirm(true);
        var vm = Card(drawers.Object);
        vm.Load(ids[1]).Should().BeTrue();
        await vm.RemoveInvoiceCommand.ExecuteAsync(null);
        VerifyConfirms(drawers, 1);
        ids.Should().OnlyContain(id => Stamp(id) > T2, "ön koşul: kaldırma, eski formun gönderiminden sonra");

        Form(Both, T2, Company(OtherTitle));
        Form(Both, T2, Company(OtherTitle), mode: IntakeApplyMode.FillOnly);

        foreach (var id in ids) BlockValues(id).Should().OnlyContain(v => v == null);
        vm.Load(ids[1]).Should().BeTrue();
        vm.InvoiceLine.Should().BeNull("kaldırılmış blok eski tarihli formla geri gelmez");

        var removedAt = ids.Max(id => Stamp(id)!.Value);
        var fresh = Company(OtherTitle);
        Form(Both, removedAt + 1, fresh);

        vm.Load(ids[1]).Should().BeTrue();
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(fresh), "kaldırmadan sonra gönderilen form bloğu getirir");
        foreach (var id in ids) Stamp(id).Should().Be(removedAt + 1);
    }

    // ─── banka kapsamı ve hata (alıcı ödemeli işaretinin kardeş testlerinin aynası: CustomerDetailViewModelTests) ───
    // Kapsam düşünce ileti "Şirket faturasını kaldır" düğmesinin yanında görünür (InvoiceMessage): düğme İletişim
    // sekmesinde, alıcı ödemeli iletisi özet alanının sonunda.

    [Fact]
    public async Task Bankadan_acilan_kart_onay_beklerken_kapsam_degistiyse_blogu_kaldirmaz()
    {
        var block = Company();
        Form(Both, T1, block);
        var ids = Rows();
        var before = ids.Select(Snapshot).ToList();
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.Setup(d => d.ShowAsync(RemoveTitle, It.IsAny<Func<Drawer, object>>())).Returns(confirmation.Task);
        var scopeCurrent = true;
        var vm = Card(drawers.Object);
        vm.Load(ids[0], isBankScopeCurrent: () => scopeCurrent).Should().BeTrue();

        var pending = vm.RemoveInvoiceCommand.ExecuteAsync(null);
        VerifyConfirms(drawers, 1);
        scopeCurrent = false;
        confirmation.SetResult(true);
        await pending;

        ids.Select(Snapshot).Should().Equal(before, "sekiz parça, damga ve SyncSeq değişmez");
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(block));
        vm.InvoiceMessage.Should().Be(BankScopeMessage, "ileti \"Şirket faturasını kaldır\" düğmesinin yanında");
    }

    [Fact]
    public async Task Bankadan_acilan_kart_yazma_kilidi_alinirken_kapsam_degistiyse_blogu_kaldirmaz()
    {
        var block = Company();
        Form(Both, T1, block);
        var ids = Rows();
        var before = ids.Select(Snapshot).ToList();
        var hook = new WriteLockHookDb(_db);
        var scopeCurrent = true;
        var checkedInsideWrite = false;
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.Setup(d => d.ShowAsync(RemoveTitle, It.IsAny<Func<Drawer, object>>()))
            .Callback(() => hook.AfterNextBegin = () => scopeCurrent = false)
            .ReturnsAsync(true);
        var vm = Card(drawers.Object, customers: new CustomerRepository(hook));
        vm.Load(ids[0], isBankScopeCurrent: () => scopeCurrent, isBankScopeCurrentOnWrite: _ =>
        {
            checkedInsideWrite = WriteScopeGuard.ActiveScope == nameof(DbWrite);
            return scopeCurrent;
        }).Should().BeTrue();

        await vm.RemoveInvoiceCommand.ExecuteAsync(null);

        VerifyConfirms(drawers, 1);
        scopeCurrent.Should().BeFalse("ön koşul: kapsam yazma kilidi alınırken düştü");
        checkedInsideWrite.Should().BeTrue("kapsam yazma kilidinin içinde yeniden denetlenir");
        ids.Select(Snapshot).Should().Equal(before, "sekiz parça, damga ve SyncSeq değişmez");
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(block));
        vm.InvoiceMessage.Should().Be(BankScopeMessage, "ileti \"Şirket faturasını kaldır\" düğmesinin yanında");
    }

    [Fact]
    public async Task Kaldirirken_baglanti_hata_verirse_ileti_gosterilir_hicbir_sey_yazilmaz()
    {
        var block = Company();
        Form(Both, T1, block);
        var ids = Rows();
        var before = ids.Select(Snapshot).ToList();
        var hook = new WriteLockHookDb(_db);
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.Setup(d => d.ShowAsync(RemoveTitle, It.IsAny<Func<Drawer, object>>()))
            .Callback(() => hook.AfterNextBegin = () => throw new InvalidOperationException("deneme: bağlantı koptu"))
            .ReturnsAsync(true);
        var vm = Card(drawers.Object, customers: new CustomerRepository(hook));
        vm.Load(ids[0]).Should().BeTrue();

        await vm.RemoveInvoiceCommand.ExecuteAsync(null);

        VerifyConfirms(drawers, 1);
        ids.Select(Snapshot).Should().Equal(before, "hiçbir şey yazılmaz");
        vm.InvoiceLine.Should().Be(InvoiceText.CardLine(block));
        vm.InvoiceMessage.Should().Be(UnverifiedMessage);
    }
}
