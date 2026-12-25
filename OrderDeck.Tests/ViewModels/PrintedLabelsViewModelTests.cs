using System;
using System.Linq;
using Dapper;
using FluentAssertions;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// "Basılanlar" araması kişi kapsamında (spec 2026-12-21 §6, plan Görev 16): etiketin kişisindeki bütün canlı üyelerin
/// kullanıcı adı, ad soyadı, görünen adı ve normalize telefonu da arama terimidir. Liste kapsamı oturumdur, değişmez.
/// Silinmiş üyenin adı ve telefonu terim değildir.
/// </summary>
public sealed class PrintedLabelsViewModelTests : IDisposable
{
    private const string Sid = "s1";

    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _customers;
    private readonly LabelRepository _labels;

    public PrintedLabelsViewModelTests()
    {
        new MigrationRunner(_db).Run();
        new SessionRepository(_db).Insert(new StreamSession(Sid, null, 100, null, new[] { "instagram" }, null));
        _customers = new CustomerRepository(_db);
        _labels = new LabelRepository(_db);
    }

    public void Dispose() => _db.Dispose();

    private static string NewId() => Guid.NewGuid().ToString("N");

    private string AddCustomer(string platform, string username, string? fullName = null, string? phone = null)
    {
        var id = NewId();
        _customers.Insert(new Customer(id, platform, username, null, null, 100, 100,
            false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: phone, FullName: fullName));
        return id;
    }

    private void Group(params string[] ids)
    {
        var groupId = NewId();
        foreach (var id in ids) _customers.SetGroupId(id, groupId);
    }

    private void Purge(string id)
    {
        using var conn = _db.Open();
        conn.Execute("UPDATE Customer SET PurgedAt = 1 WHERE Id = @id", new { id });
    }

    private string AddPrintedLabel(string customerId, string username, string code)
    {
        var id = NewId();
        _labels.Insert(new Label(id, Sid, customerId, "instagram", username, "aldım", code, 100m,
            AddedAt: 200, PrintedAt: 300));
        return id;
    }

    private PrintedLabelsViewModel Load()
    {
        var vm = new PrintedLabelsViewModel(_labels, personTerms: _customers.GetPersonSearchTerms);
        vm.Load(Sid);
        return vm;
    }

    [Fact]
    public void Form_adiyla_arama_B_nin_etiketini_bulur()
    {
        // Olay: kayıt formu A'da ("incialikartal"), etiket B'de. Bugün arama yalnız etiketteki kullanıcı adında
        // arıyordu, B'nin etiketi form adıyla bulunmuyordu.
        var a = AddCustomer("form", "incialikartal", fullName: "Form Kişi");
        var b = AddCustomer("instagram", "b_hesap");
        Group(a, b);
        var bLabel = AddPrintedLabel(b, "b_hesap", "A12");
        var other = AddPrintedLabel(AddCustomer("instagram", "baska_kisi"), "baska_kisi", "A13");

        var vm = Load();
        vm.SearchText = "incialikartal";

        vm.VisibleRows.Select(r => r.Id).Should().Equal(bLabel);

        vm.SearchText = "form kişi";
        vm.VisibleRows.Select(r => r.Id).Should().Equal(new[] { bLabel }, "ad soyad da terim, harf duyarsız (tr-TR)");

        vm.SearchText = "";
        vm.VisibleRows.Select(r => r.Id).Should().BeEquivalentTo(new[] { bLabel, other }, "liste kapsamı oturum");
    }

    [Fact]
    public void Telefonla_arama_B_nin_etiketini_bulur()
    {
        var national = TestPhone.NewNational();
        var a = AddCustomer("form", "form_hesabi", phone: "+90" + national);
        var b = AddCustomer("instagram", "b_hesap");
        Group(a, b);
        var bLabel = AddPrintedLabel(b, "b_hesap", "A12");
        AddPrintedLabel(AddCustomer("instagram", "baska_kisi"), "baska_kisi", "A13");

        var vm = Load();
        vm.SearchText = "0" + national[..3] + " " + national[3..6] + " " + national[6..];

        vm.VisibleRows.Select(r => r.Id).Should().Equal(bLabel);
    }

    [Fact]
    public void Silinmis_uyenin_adi_arama_terimi_degil()
    {
        var national = TestPhone.NewNational();
        var a = AddCustomer("form", "silinen_form", fullName: "Silinen Kişi", phone: "+90" + national);
        var b = AddCustomer("instagram", "b_hesap");
        Group(a, b);
        Purge(a);
        AddPrintedLabel(b, "b_hesap", "A12");

        var vm = Load();

        vm.SearchText = "silinen_form";
        vm.VisibleRows.Should().BeEmpty();
        vm.SearchText = "Silinen Kişi";
        vm.VisibleRows.Should().BeEmpty();
        vm.SearchText = "0" + national;
        vm.VisibleRows.Should().BeEmpty();

        vm.SearchText = "b_hesap";
        vm.VisibleRows.Should().ContainSingle("canlı üyenin kendi adı terim olmaya devam eder");
    }

    [Fact]
    public void Kisi_terimleri_verilmezse_arama_bugunku_gibi()
    {
        var a = AddCustomer("form", "incialikartal");
        var b = AddCustomer("instagram", "b_hesap");
        Group(a, b);
        AddPrintedLabel(b, "b_hesap", "A12");

        var vm = new PrintedLabelsViewModel(_labels);
        vm.Load(Sid);
        vm.SearchText = "incialikartal";

        vm.VisibleRows.Should().BeEmpty();
        vm.SearchText = "A12";
        vm.VisibleRows.Should().ContainSingle();
    }
}
