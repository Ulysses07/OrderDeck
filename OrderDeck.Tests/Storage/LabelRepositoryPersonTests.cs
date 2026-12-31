using System;
using System.Linq;
using Dapper;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Etiket deposunun kişi metotları (spec 2026-12-21 §8, plan Görev 10): ham Id listesi değil <see cref="PaymentPerson"/> +
/// <see cref="PersonSet"/> alır, <c>CustomerId IN @memberIds</c> ile okur. Kişi A'dan da B'den de açılınca aynı kümeyi
/// döner; gruplu kişide silinmiş üyenin etiketleri eylem kümesine girer (A3).
/// </summary>
public sealed class LabelRepositoryPersonTests : IDisposable
{
    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _customers;
    private readonly LabelRepository _labels;
    private readonly ShipmentRepository _shipments;

    public LabelRepositoryPersonTests()
    {
        new MigrationRunner(_db).Run();
        new SessionRepository(_db).Insert(new StreamSession("s1", null, 100, null, new[] { "instagram" }, null));
        new SessionRepository(_db).Insert(new StreamSession("s2", null, 200, null, new[] { "instagram" }, null));
        _customers = new CustomerRepository(_db);
        _labels = new LabelRepository(_db);
        _shipments = new ShipmentRepository(_db);
    }

    public void Dispose() => _db.Dispose();

    private static string NewId() => Guid.NewGuid().ToString("N");

    private string AddCustomer(string? id = null, string platform = "instagram", string? username = null,
        string? displayName = null, string? fullName = null)
    {
        id ??= NewId();
        _customers.Insert(new Customer(id, platform, username ?? $"u{NewId()[..10]}", displayName, null, 100, 100,
            false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null, FullName: fullName));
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

    private void AddLabel(string id, string customerId, long addedAt, string sessionId = "s1",
        bool tentative = false, bool shippingFee = false)
        => _labels.Insert(new Label(id, sessionId, customerId, "instagram", "@a", "Mavi XL aldım", "MAVI", 100m,
            AddedAt: addedAt, PrintedAt: null) with { IsTentativeBackup = tentative, IsShippingFee = shippingFee });

    private string AddShipment(string customerId, long createdAt = 1000, ShipmentStatus status = ShipmentStatus.Pending)
    {
        var id = NewId();
        _shipments.Insert(new Shipment(id, customerId, status, createdAt, HeldAt: null, ShippedAt: null,
            CumulativeAmount: 0m));
        return id;
    }

    [Fact]
    public void GetByPerson_iki_uyenin_etiketlerini_CustomerId_ile_doner()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        var other = AddCustomer();
        Group(a, b);
        AddLabel("a-1", a, addedAt: 300);
        AddLabel("b-1", b, addedAt: 200);
        AddLabel("b-2", b, addedAt: 400, sessionId: "s2");
        AddLabel("baska", other, addedAt: 500);

        foreach (var opened in new[] { a, b })
        {
            var person = _customers.GetPerson(opened);
            var rows = _labels.GetByPerson(person);

            rows.Select(r => r.Id).Should().Equal(new[] { "b-2", "a-1", "b-1" }, "AddedAt DESC, iki üye birlikte");
            rows.Select(r => r.CustomerId).Distinct().Should().BeEquivalentTo(new[] { a, b });
            rows.Single(r => r.Id == "a-1").CustomerId.Should().Be(a);

            var session = _labels.GetByPersonAndSession(person, "s1");
            session.Select(r => r.Id).Should().Equal(new[] { "b-1", "a-1" }, "yayın süzgeci, AddedAt sırası");
            session.Select(r => r.CustomerId).Should().Equal(b, a);
        }
    }

    [Fact]
    public void GetUnattachedByPerson_yalniz_bagsiz_iptalsiz_kesin_etiketler()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        Group(a, b);
        AddLabel("a-1", a, addedAt: 300);
        AddLabel("b-1", b, addedAt: 100);
        AddLabel("b-bagli", b, addedAt: 150);
        AddLabel("a-iptal", a, addedAt: 160);
        AddLabel("a-yedek", a, addedAt: 170, tentative: true);
        _shipments.AttachLabel(AddShipment(b), "b-bagli");
        _labels.MarkCancelled(new[] { "a-iptal" }, cancelledAt: 600, reason: "iptal");

        var rows = _labels.GetUnattachedByPerson(_customers.GetPerson(b), PersonSet.Action);

        rows.Select(l => l.Id).Should().Equal(new[] { "b-1", "a-1" }, "bağsız, iptalsiz, kesin; AddedAt sırası");
        rows.Select(l => l.CustomerId).Should().Equal(b, a);
    }

    [Fact]
    public void GetUnattachedByPerson_gruplu_kiside_silinmis_uyenin_etiketini_doner()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        Group(a, b);
        AddLabel("b-1", b, addedAt: 100);
        AddLabel("b-2", b, addedAt: 200);
        Purge(b);

        var person = _customers.GetPerson(a);
        person.Members.Single(m => m.Id == b).Purged.Should().BeTrue("ön koşul");

        _labels.GetUnattachedByPerson(person, PersonSet.Action).Select(l => l.Id)
            .Should().Equal(new[] { "b-1", "b-2" }, "A3: gruplu kişide silinmiş üye eylem kümesinde");
        _labels.GetUnattachedByPerson(person, PersonSet.Server).Select(l => l.Id)
            .Should().Equal(new[] { "b-1", "b-2" }, "silinmiş GUID üye sunucu kümesinde de");
    }

    [Fact]
    public void GetUnattachedByPerson_sunucu_kumesi_gonderilemeyen_yerel_uyeyi_almaz()
    {
        var a = AddCustomer();
        var local = AddCustomer(id: "c" + NewId()[..10]);
        Group(a, local);
        AddLabel("a-1", a, addedAt: 100);
        AddLabel("yerel-1", local, addedAt: 200);

        var person = _customers.GetPerson(a);

        _labels.GetUnattachedByPerson(person, PersonSet.Action).Select(l => l.Id)
            .Should().Equal("a-1", "yerel-1");
        _labels.GetUnattachedByPerson(person, PersonSet.Server).Select(l => l.Id)
            .Should().Equal(new[] { "a-1" }, "GUID'siz üye sunucuya gönderilmez");
    }

    [Fact]
    public void CountActiveByShipmentAndCustomer_silinmis_uyeyi_Purged_isaretler()
    {
        var handleA = $"u{NewId()[..10]}";
        var a = AddCustomer(username: handleA);
        var b = AddCustomer(displayName: "Takma", fullName: "Ad Soyad");
        Group(a, b);
        var shA = AddShipment(a);
        var shB = AddShipment(b);
        AddLabel("a-1", a, addedAt: 100);
        AddLabel("b-1", b, addedAt: 200);
        AddLabel("b-2", b, addedAt: 300);
        _shipments.AttachLabel(shA, "a-1");
        _shipments.AttachLabel(shB, "b-1");
        _shipments.AttachLabel(shB, "b-2");
        Purge(b);

        var rows = _labels.CountActiveByShipmentAndCustomer(new[] { shA, shB });

        rows.Should().HaveCount(2);
        var ra = rows.Single(r => r.ShipmentId == shA);
        ra.CustomerId.Should().Be(a);
        ra.Platform.Should().Be("instagram");
        ra.Username.Should().Be(handleA);
        ra.Purged.Should().BeFalse();
        ra.LabelCount.Should().Be(1);
        var rb = rows.Single(r => r.ShipmentId == shB);
        rb.CustomerId.Should().Be(b);
        rb.Purged.Should().BeTrue();
        rb.LabelCount.Should().Be(2);
        rb.Username.Should().BeNull("silinmiş üyeden ad taşınmaz");
        rb.DisplayName.Should().BeNull();
        rb.FullName.Should().BeNull();
    }

    [Fact]
    public void CountActiveByShipmentAndCustomer_kargo_ucretini_ve_iptali_saymaz()
    {
        var a = AddCustomer();
        var sh = AddShipment(a);
        var other = AddShipment(AddCustomer());
        AddLabel("a-1", a, addedAt: 100);
        AddLabel("a-2", a, addedAt: 110);
        AddLabel("a-iptal", a, addedAt: 120);
        AddLabel("a-kargo", a, addedAt: 130, shippingFee: true);
        foreach (var id in new[] { "a-1", "a-2", "a-iptal", "a-kargo" }) _shipments.AttachLabel(sh, id);
        _labels.MarkCancelled(new[] { "a-iptal" }, cancelledAt: 600, reason: "iptal");

        var rows = _labels.CountActiveByShipmentAndCustomer(new[] { sh, other });

        rows.Should().ContainSingle().Which.LabelCount.Should().Be(2, "iptal ve kargo ücreti sayılmaz; etiketsiz dosya satır vermez");
        _labels.CountActiveByShipmentAndCustomer(Array.Empty<string>()).Should().BeEmpty();
    }

    [Fact]
    public void CountActiveByShipmentAndCustomer_yerelde_olmayan_musterinin_etiketini_dusurmez()
    {
        var missing = AddCustomer();
        var sh = AddShipment(missing);
        AddLabel("m-1", missing, addedAt: 100);
        AddLabel("m-2", missing, addedAt: 110);
        _shipments.AttachLabel(sh, "m-1");
        _shipments.AttachLabel(sh, "m-2");
        using (var conn = _db.Open())
        {
            // Mod On'da akış müşteri çekişinden önde olabilir: etiketin müşteri satırı yerelde yok.
            conn.Execute("PRAGMA foreign_keys = OFF");
            conn.Execute("DELETE FROM Customer WHERE Id = @missing", new { missing });
        }

        var row = _labels.CountActiveByShipmentAndCustomer(new[] { sh }).Should().ContainSingle().Subject;

        row.CustomerId.Should().Be(missing);
        row.LabelCount.Should().Be(2);
        row.Platform.Should().BeNull();
        row.Username.Should().BeNull();
        row.Purged.Should().BeFalse();
    }
}
