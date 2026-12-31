using System;
using FluentAssertions;
using OrderDeck.Core.Customers;
using Xunit;

namespace OrderDeck.Tests.Customers;

/// <summary>
/// Kişinin üye kümeleri (spec 2026-12-21 §8): <see cref="PaymentPerson.ActionMemberIds"/> kargo bağlama, havuz, Elle gir,
/// iade ve iptalin üyeleri; gruplu kişide silinmişler dahil bütün üyeler (A3). <see cref="PaymentPerson.ServerMemberIds"/>
/// mod On'da sunucuya giden aday kümesi: gönderilemeyen yerel üye girmez, açılan satır GUID değilse yalnız o.
/// </summary>
public sealed class PaymentPersonScopeTests
{
    private static string NewId() => Guid.NewGuid().ToString("N");

    private static PaymentPersonMember Member(string id, bool purged = false, string? username = null)
        => new(id, null, purged, Platform: "instagram", Username: username ?? $"u{Guid.NewGuid():N}"[..12]);

    [Fact]
    public void Tek_uyeli_silinmis_kisi_kendi_eylem_uyesidir()
    {
        var a = Member(NewId(), purged: true);
        var person = new PaymentPerson(a.Id, new[] { a });

        person.IsGrouped.Should().BeFalse();
        person.ActionMemberIds.Should().Equal(a.Id);
        person.ServerMemberIds.Should().Equal(new[] { a.Id }, "GUID'li ve gönderilebilir; silinmişlik kümeyi daraltmaz");
        person.IdsOf(PersonSet.Action).Should().Equal(a.Id);
    }

    [Fact]
    public void Gruplu_kiside_silinmis_uye_eylem_kumesindedir()
    {
        var a = Member(NewId());
        var b = Member(NewId(), purged: true);
        var person = new PaymentPerson(a.Id, new[] { a, b });

        person.IsGrouped.Should().BeTrue();
        person.ActionMemberIds.Should().Equal(person.MemberIds, "A3: gruplu kişide eylem kümesi bütün üyeler, sahip sırasıyla");
        person.ActionMemberIds.Should().Contain(b.Id);
        person.ServerMemberIds.Should().Contain(b.Id, "silinmiş üye de GUID'li ve gönderilebilir");
        person.ServerMemberIds.Should().Contain(a.Id);
        person.OwnerId.Should().Be(a.Id, "canlı üye temsil satırı");
    }

    [Fact]
    public void Butun_uyeleri_silinmis_grupta_eylem_kumesi_butun_uyelerdir()
    {
        var a = Member(NewId(), purged: true);
        var b = Member(NewId(), purged: true);
        var person = new PaymentPerson(b.Id, new[] { a, b });

        person.ActionMemberIds.Should().BeEquivalentTo(new[] { a.Id, b.Id });
        person.ActionMemberIds.Should().Equal(person.MemberIds);
        person.ServerMemberIds.Should().BeEquivalentTo(new[] { a.Id, b.Id });
        person.OwnerId.Should().BeOneOf(a.Id, b.Id);
    }

    [Fact]
    public void Gonderilemeyen_yerel_uye_sunucu_kumesinde_yok()
    {
        var a = Member(NewId());
        var local = Member("c" + NewId()[..10]);
        var unsendable = Member(NewId(), username: "");
        var person = new PaymentPerson(a.Id, new[] { a, local, unsendable });

        person.ActionMemberIds.Should().BeEquivalentTo(new[] { a.Id, local.Id, unsendable.Id });
        person.ServerMemberIds.Should().Equal(new[] { a.Id }, "GUID'siz ve gönderilemeyen üye sunucuya hiç ulaşmaz");
        person.IdsOf(PersonSet.Server).Should().Equal(person.ServerMemberIds);
        person.IdsOf(PersonSet.History).Should().Equal(person.MemberIds);
    }

    [Fact]
    public void Acilan_satir_GUID_degilse_sunucu_kumesi_tek_satir()
    {
        var a = Member(NewId());
        var local = Member("c" + NewId()[..10]);
        var person = new PaymentPerson(local.Id, new[] { a, local });

        person.IsGrouped.Should().BeTrue();
        person.ServerMemberIds.Should().Equal(local.Id);
    }

    [Fact]
    public void Sunucu_adayi_yoksa_sunucu_kumesi_acilan_satir()
    {
        var a = Member(NewId(), username: "");
        var b = Member(NewId(), username: "");
        var person = new PaymentPerson(a.Id, new[] { a, b });

        person.ServerMemberIds.Should().Equal(a.Id);
    }
}
