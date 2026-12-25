using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Payments;
using Xunit;
using static OrderDeck.Tests.Sync.SalesEditTestBed;

namespace OrderDeck.Tests.Sync;

/// <summary>
/// Elle gir seçim listesi kişi kapsamında (spec 2026-12-21 §6, §9.2; plan Görev 12): her satır hesabını taşır, iki ve
/// daha çok hesapta başlıkta döküm görünür; "başka üyede sipariş var" diye ön işaret artık kapanmaz.
/// </summary>
public sealed class DekontEkleManualShipmentPersonTests : IDisposable
{
    private readonly SalesEditTestBed _bed = new();
    private readonly SelectedManualShipmentTests.BankState _bankState;
    private readonly SalesEditRouter _router;

    public DekontEkleManualShipmentPersonTests()
    {
        _bankState = new SelectedManualShipmentTests.BankState
        {
            CurrentBankState = SelectedManualShipmentTests.Observe(_bed) with { SupportsManualShipmentCandidateProof = true },
        };
        _router = SelectedManualShipmentTests.CreateRouter(_bed, _bankState);
    }

    public void Dispose() => _bed.Dispose();

    private static string NewUsername() => $"test_{Guid.NewGuid():N}"[..20];

    private DekontEkleViewModel Vm(string amount, string username, DekontShipmentCommandTests.Drawers drawers) =>
        new(_bed.Customers, _bed.Sessions, new PaymentMatcherService(_bed.LabelRepo, _bed.Shipping), _bed.Shipments,
            _bed.Shipping, NullLogger<DekontEkleViewModel>.Instance, drawers: drawers, editor: _router)
        {
            AmountText = amount, CustomerPlatform = "tiktok", CustomerUsername = username,
        };

    private void Group(params Guid[] members)
    {
        var groupId = Guid.NewGuid().ToString("N");
        foreach (var member in members) _bed.Customers.SetGroupId(N(member), groupId);
    }

    private void Proof(Guid session, bool canSuggestSelection, params Guid[] orders) =>
        _bed.Server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
        {
            canSuggestSelection,
            orders = orders.Select(o => new
            {
                orderId = o, version = _bed.Server.Order(o)!.Version, sessionId = session, paidRequest = false,
            }),
        }));

    [Fact]
    public async Task Elle_gir_secim_listesi_silinmis_uyenin_hesabini_ve_dokumu_gosterir()
    {
        var aName = NewUsername();
        var a = _bed.SaleCustomer(aName);
        var b = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var aOrder = _bed.RemoteOrder(session, a, username: aName);
        var bOrders = new[] { _bed.RemoteOrder(session, b), _bed.RemoteOrder(session, b) };
        await _bed.PullAsync();
        _bed.ModeOn();
        Group(a, b);
        _bed.Exec("UPDATE Customer SET PurgedAt = 1 WHERE Id = @id", new { id = N(b) });
        Proof(session, canSuggestSelection: false, bOrders.Append(aOrder).ToArray());
        var drawers = new DekontShipmentCommandTests.Drawers { SelectOrders = _ => false };

        (await Vm("150", aName, drawers).SaveAsync()).Should().BeFalse();

        var selection = drawers.Selections.Should().ContainSingle().Subject;
        var rows = selection.Groups.SelectMany(g => g.Products).ToList();
        rows.Should().HaveCount(3);
        rows.Single(r => r.Order.Id == aOrder).AccountText.Should().Be($"TikTok @{aName}");
        rows.Where(r => r.Order.Id != aOrder).Should().OnlyContain(r => r.AccountText == "(silinmiş hesap)");
        rows.Single(r => r.Order.Id == aOrder).Order.CustomerId.Should().Be(N(a));
        selection.AccountBreakdown.Should().Be($"Bu kolide 2 hesabın etiketi var: (silinmiş hesap) 2 · TikTok @{aName} 1.");
        _bed.Server.CommandCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task On_isaret_baska_uyede_siparis_var_diye_kapanmaz()
    {
        _bed.LicenseShipping(threshold: 1000m, fee: 0m);
        var aName = NewUsername();
        var a = _bed.SaleCustomer(aName);
        var b = _bed.SaleCustomer(NewUsername());
        var session = _bed.RemoteSession();
        var aOrder = _bed.RemoteOrder(session, a, price: 150m, username: aName);
        var bOrder = _bed.RemoteOrder(session, b, price: 60m);
        await _bed.PullAsync();
        _bed.ModeOn();
        Group(a, b);
        Proof(session, canSuggestSelection: true, aOrder, bOrder);
        var drawers = new DekontShipmentCommandTests.Drawers { SelectOrders = _ => false };

        (await Vm("210", aName, drawers).SaveAsync()).Should().BeFalse();

        var selection = drawers.Selections.Should().ContainSingle().Subject;
        selection.PreMarkNotice.Should().Be("Ödenmemişlerin hepsi bu yayında");
        selection.Groups.SelectMany(g => g.Products).Should().HaveCount(2).And.OnlyContain(r => r.IsSelected);
    }
}
