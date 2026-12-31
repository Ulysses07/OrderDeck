using FluentAssertions;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Licensing.Api.Models;
using Xunit;
using static OrderDeck.Tests.Sync.SalesEditTestBed;

namespace OrderDeck.Tests.Sync;

/// <summary>
/// Mod On'da Elle gir adayları ve dekont kargo adımı kişi kapsamında (spec 2026-12-21 §6, §8, §11; plan Görev 12): aday
/// kümesi kişinin sunucuya gönderilebilir üyelerinin (<see cref="PersonSet.Server"/>; gruplu kişide silinmiş GUID üye
/// dahil, A3) bağsız etiketleridir; dekont adımı aynı kümeyle <c>attach-shipment</c> gönderir. <c>stale</c>'in tek
/// yeniden denemesi sunucunun kümesini bağlar; eksik kalan etiketlerden biri canlı üyeninse "eşitlenmedi" uyarısı döner.
/// <see cref="FakeSalesServer"/> satır kapsamındadır: sunucunun kişiyi henüz tanımadığı durumu (§8) taklit eder.
/// </summary>
public sealed class SalesEditRouterPersonTests : IDisposable
{
    private readonly SalesEditTestBed _bed = new();
    private readonly SelectedManualShipmentTests.BankState _bankState = new();
    private readonly SalesEditRouter _router;

    public SalesEditRouterPersonTests()
    {
        _router = SelectedManualShipmentTests.CreateRouter(_bed, _bankState);
        _bed.ModeOn();
        _bankState.CurrentBankState = SelectedManualShipmentTests.Observe(_bed);
    }

    public void Dispose() => _bed.Dispose();

    private static string NewUsername() => $"test_{Guid.NewGuid():N}"[..20];

    private void Group(params Guid[] members)
    {
        var groupId = Guid.NewGuid().ToString("N");
        foreach (var member in members) _bed.Customers.SetGroupId(N(member), groupId);
    }

    private void Purge(string customerId) =>
        _bed.Exec("UPDATE Customer SET PurgedAt = 1 WHERE Id = @customerId", new { customerId });

    private Guid[] Orders(Guid session, Guid customer, int count) =>
        Enumerable.Range(0, count).Select(_ => _bed.RemoteOrder(session, customer)).ToArray();

    private static IEnumerable<Guid> Ids(ManualShipmentSelection selection) =>
        selection.Candidates.Select(c => Guid.Parse(c.Label.Id));

    [Fact]
    public async Task Elle_gir_adaylari_A_dan_acilinca_B_nin_etiketlerini_icerir()
    {
        var a = _bed.SaleCustomer(NewUsername());
        var b = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var bOrders = Orders(session, b, 3);
        await _bed.PullAsync();
        Group(a, b);

        var selection = _router.GetManualShipmentCandidates(N(a));

        selection.Warning.Should().BeNull();
        selection.ResolvedCustomerId.Should().Be(N(a), "kapsam açılan satırın asıl kaydıdır");
        Ids(selection).Should().BeEquivalentTo(bOrders);
        selection.Candidates.Should().OnlyContain(c => c.Label.CustomerId == N(b) && c.Expected != null);
    }

    [Fact]
    public async Task Elle_gir_mod_On_gonderilemeyen_yerel_uyenin_etiketini_gondermez()
    {
        // Review Focus 3: GUID'siz yerel üye sunucuya hiç ulaşmaz; etiketi gönderilseydi her Elle gir stale dönerdi.
        var a = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var aOrder = _bed.RemoteOrder(session, a);
        await _bed.PullAsync();
        var local = $"c{Guid.NewGuid():N}"[..20];
        var localLabel = _bed.LocalLabel(_bed.LocalSession(ended: true), local);
        var groupId = Guid.NewGuid().ToString("N");
        _bed.Customers.SetGroupId(N(a), groupId);
        _bed.Customers.SetGroupId(local, groupId);

        var fromA = _router.GetManualShipmentCandidates(N(a));
        var fromLocal = _router.GetManualShipmentCandidates(local);

        Ids(fromA).Should().Equal(aOrder);
        fromLocal.Candidates.Select(c => c.Label.Id).Should().Equal([localLabel],
            "açılan satır GUID değilse tek üyeli kapsam");
        fromLocal.ResolvedCustomerId.Should().Be(local);
    }

    [Fact]
    public async Task Elle_gir_adaylari_gruplu_kiside_silinmis_uyenin_etiketini_icerir()
    {
        // A3: gruplu kişide silinmiş üyenin açık etiketleri kişinin havuzuna katılır.
        var a = _bed.SaleCustomer(NewUsername());
        var b = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var aOrder = _bed.RemoteOrder(session, a);
        var bOrders = Orders(session, b, 2);
        await _bed.PullAsync();
        Group(a, b);
        Purge(N(b));

        var selection = _router.GetManualShipmentCandidates(N(a));

        Ids(selection).Should().BeEquivalentTo(bOrders.Append(aOrder));
    }

    [Fact]
    public async Task Dekont_adimi_kisi_kumesiyle_attach_gonderir()
    {
        var a = _bed.SaleCustomer(NewUsername());
        var b = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var aOrder = _bed.RemoteOrder(session, a);
        var bOrders = Orders(session, b, 3);
        await _bed.PullAsync();
        Group(a, b);

        await _router.RunDekontShipmentStepAsync(N(a), ShipmentDirective.Normal);

        var first = _bed.Server.CommandCalls.Should().NotBeEmpty().And.Subject.First();
        first.Command.Kind.Should().Be(SalesCommandKinds.AttachShipment);
        first.Command.Payload!.Value.GetProperty("customerId").GetString().Should().Be(N(a));
        first.Command.Expected!.Select(e => e!.OrderId!.Value).Should().BeEquivalentTo(bOrders.Append(aOrder),
            "beklenen küme kişinin gönderilebilir üyelerinin bağsız etiketleri");
    }

    [Fact]
    public async Task Yeniden_deneme_kumesi_kucukse_esitlenmedi_uyarisi()
    {
        // Sunucu B'yi henüz A'nın kişisine bağlamadı: stale, aday kümesi boş; yerelde eksik kalan 3 etiket canlı B'nin.
        var a = _bed.SaleCustomer(NewUsername());
        var b = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var bOrders = Orders(session, b, 3);
        await _bed.PullAsync();
        Group(a, b);

        var step = await _router.RunDekontShipmentStepAsync(N(a), ShipmentDirective.Normal);

        step.Warning.Should().Be(
            "Kişinin bazı hesapları sunucuda henüz eşitlenmedi. Etiketlerin bir kısmı bağlanmadı; eşitleme bitince yeniden dene.");
        var calls = _bed.Server.CommandCalls;
        calls.Should().HaveCount(2, "stale + tek yeniden deneme; döngü yok");
        calls[1].Command.Expected.Should().BeEmpty("yeniden deneme sunucunun kümesiyle");
        bOrders.Should().OnlyContain(o => _bed.LabelRepo.GetById(N(o))!.ShipmentId == null);
    }

    [Fact]
    public async Task Grupsuz_musteride_siradan_stale_esitlenmedi_uyarisi_dogurmaz()
    {
        // Başka bilgisayar A'nın bir etiketini iptal etti, bu ayna henüz çekmedi: sunucunun kümesi bir eksik. A'nın tek
        // hesabı var ve sunucu onu tanıyor (komutun kendi customerId'si) — "eşitlenmedi" yanlış olurdu (spec §8, §11).
        var a = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var aOrders = Orders(session, a, 2);
        await _bed.PullAsync();
        _bed.Server.MutateOrder(aOrders[0], o => o with { CancelledAt = DateTimeOffset.UtcNow, CancelReason = "musteri" });

        var step = await _router.RunDekontShipmentStepAsync(N(a), ShipmentDirective.Normal);

        step.Warning.Should().BeNull();
        step.AttachApplied.Should().BeTrue();
        _bed.Server.CommandCalls.Should().HaveCount(2, "stale + tek yeniden deneme");
        _bed.LabelRepo.GetById(N(aOrders[1]))!.ShipmentId.Should().NotBeNull();
    }

    [Fact]
    public async Task Gruplu_kiside_acilan_satirin_eksigi_esitlenmedi_uyarisi_dogurmaz()
    {
        // Eksik kalan etiket açılan satırın (A) kendisinin (B'nin etiketi yok): sunucu A'yı tanıyor, eksik başka
        // bilgisayarın iptalinden.
        var a = _bed.SaleCustomer(NewUsername());
        var b = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var aOrders = Orders(session, a, 2);
        await _bed.PullAsync();
        Group(a, b);
        _bed.Server.MutateOrder(aOrders[0], o => o with { CancelledAt = DateTimeOffset.UtcNow, CancelReason = "musteri" });

        var step = await _router.RunDekontShipmentStepAsync(N(a), ShipmentDirective.Normal);

        step.Warning.Should().BeNull();
        _bed.Server.CommandCalls.Should().HaveCount(2, "stale + tek yeniden deneme");
        _bed.LabelRepo.GetById(N(aOrders[1]))!.ShipmentId.Should().NotBeNull();
    }

    [Fact]
    public async Task Hic_itilmemis_silinmis_uyenin_eksigi_uyari_dogurmaz()
    {
        // Review Focus 12: B GUID'li, yerelde ilk itişten önce silindi; sunucu onu tanımıyor.
        var a = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var aOrder = _bed.RemoteOrder(session, a);
        await _bed.PullAsync();
        var b = Guid.NewGuid().ToString("N");
        var localSession = _bed.LocalSession(ended: true);
        var bLabels = new[] { _bed.LocalLabel(localSession, b), _bed.LocalLabel(localSession, b) };
        var groupId = Guid.NewGuid().ToString("N");
        _bed.Customers.SetGroupId(N(a), groupId);
        _bed.Customers.SetGroupId(b, groupId);
        Purge(b);
        _bed.Customers.GetPerson(N(a)).ServerMemberIds.Should().Contain(b, "A3: silinmiş GUID üye sunucu kümesinde");

        var step = await _router.RunDekontShipmentStepAsync(N(a), ShipmentDirective.Normal);

        step.Warning.Should().BeNull("eksik yalnız silinmiş üyenin; uyarı her bağlamada kalıcı olurdu");
        step.AttachApplied.Should().BeTrue();
        _bed.LabelRepo.GetById(N(aOrder))!.ShipmentId.Should().NotBeNull("canlı üyenin etiketi bağlandı");
        bLabels.Should().OnlyContain(id => _bed.LabelRepo.GetById(id)!.ShipmentId == null);
        _bed.Server.CommandCalls.Should().HaveCount(2);
    }
}
