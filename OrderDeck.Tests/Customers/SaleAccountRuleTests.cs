using System;
using System.Collections.Generic;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Customers;

/// <summary>
/// Yayın dışı satışın yazıldığı hesap (spec 2026-12-21 §7.2): bekleyen satışın üyesi önce; değilse canlı ve gönderilebilir
/// üyeler arasında son etiketi en yeni olan; eşitlikte sahip sırası; etiket yoksa açılan satır (aday ise), değilse sahip.
/// Silinmiş üye satış hesabı olmaz. Sunucu aynası (Görev 6) aynı vakaları sınar.
/// </summary>
public sealed class SaleAccountRuleTests
{
    private static string NewId() => Guid.NewGuid().ToString("N");

    private static PaymentPersonMember Member(string id, bool purged = false, string? phone = null)
        => new(id, phone, purged, Platform: "instagram", Username: $"u{Guid.NewGuid():N}"[..12]);

    private static readonly IReadOnlyDictionary<string, long> NoLabels = new Dictionary<string, long>();

    [Fact]
    public void Silinmis_uye_satis_hesabi_olmaz()
    {
        var a = Member(NewId());
        var b = Member(NewId(), purged: true);
        var person = new PaymentPerson(b.Id, new[] { a, b });

        SaleAccountRule.Pick(person, new Dictionary<string, long> { [a.Id] = 100, [b.Id] = 900 })
            .Should().Be(a.Id, "yeni etikete silinmiş hesabın adı basılmaz");
    }

    [Fact]
    public void Satis_hesabi_son_etiketi_en_yeni_gonderilebilir_uye()
    {
        var a = Member(NewId(), phone: TestPhone.NewE164()); // sahip sırasında önce
        var b = Member(NewId());
        var local = Member("c" + NewId()[..10]);
        var person = new PaymentPerson(a.Id, new[] { a, b, local });

        SaleAccountRule.Pick(person, new Dictionary<string, long> { [a.Id] = 100, [b.Id] = 200, [local.Id] = 900 })
            .Should().Be(b.Id, "gönderilemeyen yerel üyenin etiketi sayılmaz");
        SaleAccountRule.Pick(person, new Dictionary<string, long> { [a.Id] = 200, [b.Id] = 200 })
            .Should().Be(a.Id, "eşitlikte sahip sırası");
        SaleAccountRule.Pick(new PaymentPerson(b.Id, new[] { b, a }),
                new Dictionary<string, long> { [a.Id] = 200, [b.Id] = 200 })
            .Should().Be(a.Id, "eşitlik açılan satırdan bağımsız");
    }

    [Fact]
    public void Etiket_yoksa_satis_hesabi_acilan_satir()
    {
        var a = Member(NewId(), phone: TestPhone.NewE164());
        var b = Member(NewId());
        var local = Member("c" + NewId()[..10]);
        var purged = Member(NewId(), purged: true);
        var members = new[] { a, b, local, purged };

        SaleAccountRule.Pick(new PaymentPerson(b.Id, members), NoLabels).Should().Be(b.Id);
        SaleAccountRule.Pick(new PaymentPerson(local.Id, members), NoLabels)
            .Should().Be(a.Id, "açılan satır gönderilemiyorsa sahip");
        SaleAccountRule.Pick(new PaymentPerson(purged.Id, members), NoLabels)
            .Should().Be(a.Id, "açılan satır silinmişse sahip");
        SaleAccountRule.Pick(new PaymentPerson(b.Id, members), new Dictionary<string, long> { [purged.Id] = 900 })
            .Should().Be(b.Id, "yalnız silinmiş üyenin etiketi varsa adaylarda etiket yok sayılır");
    }

    [Fact]
    public void Etiket_ve_aday_yoksa_acilan_satir()
    {
        var local = Member("c" + NewId()[..10]);
        SaleAccountRule.Pick(new PaymentPerson(local.Id, new[] { local }), NoLabels).Should().Be(local.Id);
    }

    [Fact]
    public void Bekleyen_satisin_uyesi_son_etiketten_once_gelir()
    {
        var a = Member(NewId());
        var b = Member(NewId());
        var person = new PaymentPerson(a.Id, new[] { a, b });
        var labels = new Dictionary<string, long> { [a.Id] = 900, [b.Id] = 100 };

        SaleAccountRule.Pick(person, labels, pendingSaleCustomerId: b.Id).Should().Be(b.Id);
        SaleAccountRule.Pick(person, labels, pendingSaleCustomerId: NewId())
            .Should().Be(a.Id, "kişinin üyesi olmayan bekleyen satış kuralı değiştirmez");
    }

    [Fact]
    public void Iptal_ve_yedek_etiket_son_etiket_sayilmaz()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        new SessionRepository(db).Insert(new StreamSession("s1", null, 100, null, new[] { "instagram" }, null));
        var customers = new CustomerRepository(db);
        var labels = new LabelRepository(db);
        var a = NewId();
        var b = NewId();
        var other = NewId();
        foreach (var id in new[] { a, b, other })
            customers.Insert(new Customer(id, "instagram", $"u{Guid.NewGuid():N}"[..12], null, null, 100, 100,
                false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        var groupId = NewId();
        customers.SetGroupId(a, groupId);
        customers.SetGroupId(b, groupId);

        labels.Insert(MakeLabel("b-1", b, addedAt: 200));
        labels.Insert(MakeLabel("a-iptal", a, addedAt: 300));
        labels.Insert(MakeLabel("a-yedek", a, addedAt: 400) with { IsTentativeBackup = true });
        labels.Insert(MakeLabel("a-kargo", a, addedAt: 500) with { IsShippingFee = true });
        labels.Insert(MakeLabel("a-1", a, addedAt: 150));
        labels.Insert(MakeLabel("baska", other, addedAt: 999));
        labels.MarkCancelled(new[] { "a-iptal" }, cancelledAt: 600, reason: "iptal");

        var fromA = customers.GetPerson(a);
        var fromB = customers.GetPerson(b);
        fromA.MemberKey.Should().Be(fromB.MemberKey, "aynı kişi iki satırdan da");

        var last = labels.GetLastAddedAtByCustomer(fromA);
        last.Should().BeEquivalentTo(new Dictionary<string, long> { [a] = 150, [b] = 200 },
            "iptal, geçici yedek ve kargo ücreti sayılmaz; üye olmayanın etiketi girmez");
        SaleAccountRule.Pick(fromA, last).Should().Be(b);
        SaleAccountRule.Pick(fromB, labels.GetLastAddedAtByCustomer(fromB)).Should().Be(b);
    }

    private static Label MakeLabel(string id, string customerId, long addedAt)
        => new(id, "s1", customerId, "instagram", "@a", "Mavi XL aldım", "MAVI", 100m, AddedAt: addedAt, PrintedAt: null);
}
