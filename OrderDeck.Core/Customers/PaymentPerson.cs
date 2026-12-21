using System;
using System.Collections.Generic;
using System.Linq;

namespace OrderDeck.Core.Customers;

/// <summary>Ödeme kişisinin bir üyesi (Customer satırı) — sahip kuralının ve kişi düzeyindeki
/// iletişim/kargo kararlarının girdisi. Yalnız senkronlanan ve yakınsayan alanlar: liste sırası,
/// <c>LastSeenAt</c> gibi bilgisayara özgü veriler bilerek YOK (iki bilgisayar aynı sahibi seçsin).
/// <see cref="Platform"/> ve <see cref="Username"/> sahip kuralının girdisidir: gönderilebilirlik
/// (<see cref="ServerCustomerRule.IsServerAcceptable"/>, ortak bakiye §6.1-a). İkisi de senkronlanan,
/// yakınsayan alanlar. Sona varsayılanlı eklendiler; alan taşımayan üye sahip adayı olmaz.
/// <see cref="TotalAmount"/> yalnız kartın kümülatif tutarı içindir, sahip kuralına girmez.</summary>
public sealed record PaymentPersonMember(
    string Id,
    string? Phone,
    bool Purged,
    bool RecipientPaysActive = false,
    decimal TotalAmount = 0m,
    string? Platform = null,
    string? Username = null,
    long? RecipientPaysChangedAt = null);

/// <summary>
/// "Ödeme iste"nin kişisi: tıklanan (kiralanan) satır + aynı kişinin bütün satırları
/// (<see cref="CustomerGroup"/>). Ödeme işinin mantıksal kimliği (kişi, kapsam)'tır; işin
/// <c>CustomerId</c>'si yalnız sahip satırdır (para anahtarı). Birincil kart satırı ne sebeple
/// değişirse değişsin (telefon, arama sırası, birleştirme) kişi aynı kaldıkça aynı iş bulunur.
///
/// <para>Üye kümesi çağrı anının anlık görüntüsüdür; <see cref="MemberKey"/> ödeme işinin
/// bulunduğu/açıldığı yazma işleminin İÇİNDE yeniden doğrulanır (uyuşmazsa akış yeniden okur).</para>
/// </summary>
public sealed class PaymentPerson
{
    public PaymentPerson(string leasedId, IReadOnlyCollection<PaymentPersonMember> members)
    {
        LeasedId = leasedId;
        Members = PaymentOwnerRule.Order(members);
        MemberIds = Members.Select(m => m.Id).ToList();
        MemberKey = KeyOf(MemberIds);
        OwnerId = PaymentOwnerRule.PickOwner(Members);
        IsGrouped = Members.Count > 1;
        ActionMemberIds = IsGrouped ? MemberIds : new[] { LeasedId };
        ServerMemberIds = ServerMembersOf(LeasedId, Members, ActionMemberIds);
    }

    /// <summary>Kişide birden çok satır var mı (<see cref="CustomerGroup"/> ile bağlı üyeler).</summary>
    public bool IsGrouped { get; }

    /// <summary>Kargo bağlama, eşik ve karar havuzu, Elle gir, iade ve iptalin üyeleri (spec 2026-12-21 §8).
    /// Tek üyeli kişide açılan satır (silinmiş olsa da, bugünkü davranış); gruplu kişide bütün üyeler, silinmişler
    /// dahil (A3), sahip sırasıyla. A3'ten sonra her durumda <see cref="MemberIds"/> ile aynı küme; ad, kuralın tek
    /// yeri olarak kalır (kural değişirse yalnız bu yüklem değişir). Satış hesabı bu kümeyi değil canlı üyeleri
    /// kullanır (<see cref="SaleAccountRule"/>).</summary>
    public IReadOnlyList<string> ActionMemberIds { get; }

    /// <summary>Mod On'da sunucuya gönderilen aday kümesinin üyeleri: açılan satır GUID değilse yalnız o; değilse
    /// <see cref="ActionMemberIds"/> içinden <see cref="PaymentOwnerRule.IsOwnerCandidate"/> olanlar (gruplu kişinin
    /// silinmiş GUID üyeleri dahil, A3); hiçbiri değilse açılan satır. Gönderilemeyen yerel üyenin <c>GroupId</c>'si
    /// sunucuya hiç ulaşmaz; onun etiketleri gönderilseydi kişinin her Elle gir'i <c>stale</c> dönerdi.
    /// <para>Bilinen sınır (spec §8): yerelde ilk itişten önce silinmiş üye sunucuya hiç ulaşmaz ve burada ayırt
    /// edilemez (itiş işareti yok); onun etiketleri mod On'da <c>stale</c> + tek yeniden denemeyle düşer.</para></summary>
    public IReadOnlyList<string> ServerMemberIds { get; }

    /// <summary>Küme seçimi: depoların kişi metotları ham Id listesi değil kişi + küme alır (spec §8, §10).</summary>
    public IReadOnlyList<string> IdsOf(PersonSet set) => set switch
    {
        PersonSet.History => MemberIds,
        PersonSet.Action => ActionMemberIds,
        PersonSet.Server => ServerMemberIds,
        _ => throw new ArgumentOutOfRangeException(nameof(set), set, "bilinmeyen kişi kümesi"),
    };

    private static IReadOnlyList<string> ServerMembersOf(
        string leasedId, IReadOnlyList<PaymentPersonMember> members, IReadOnlyList<string> actionMemberIds)
    {
        if (!PaymentOwnerRule.IsOwnerCapable(leasedId)) return new[] { leasedId };
        var candidates = actionMemberIds
            .Where(id => members.Any(m => string.Equals(m.Id, id, StringComparison.Ordinal)
                && PaymentOwnerRule.IsOwnerCandidate(m)))
            .ToList();
        return candidates.Count > 0 ? candidates : new[] { leasedId };
    }

    /// <summary>Tıklanan ve kiralanan satırın güncel Id'si (iletişim satırı).</summary>
    public string LeasedId { get; }

    /// <summary>Üyeler, sahip kuralı sırasıyla (<see cref="PaymentOwnerRule.Order"/>).</summary>
    public IReadOnlyList<PaymentPersonMember> Members { get; }

    public IReadOnlyList<string> MemberIds { get; }

    /// <summary>Üye kümesinin sıradan bağımsız anahtarı — işlem içi doğrulama bununla yapılır.</summary>
    public string MemberKey { get; }

    /// <summary>Yeni bir iş açılacaksa sahibi (<see cref="PaymentOwnerRule.PickOwner"/>); GUID'li ve
    /// sunucunun kabul edeceği (Platform/Username, <see cref="ServerCustomerRule.IsServerAcceptable"/>) üye
    /// yoksa null — o kişide bakiye işi açılmaz (sunucu GUID olmayan Id'ye düşüm yazamaz; gönderilemeyen
    /// satır sunucuya hiç ulaşmaz).</summary>
    public string? OwnerId { get; }

    /// <summary>Kargo kararı kişi düzeyinde: silinmemiş üyelerden birinde "alıcı ödemeli" açıksa kişi
    /// alıcı ödemelidir (sahip kararı, 2026-10-10). Kiralanan satırdan okunsaydı kart ile rapor farklı
    /// satırları kiraladığında toplam iki giriş arasında gidip gelir, aynı iş her tıklamada revize
    /// edilirdi.</summary>
    public bool RecipientPaysActive => Members.Any(m => !m.Purged && m.RecipientPaysActive);

    /// <summary>Mesajın gideceği numara: tıklanan satırın geçerli telefonu; yoksa sahip kuralı
    /// sırasındaki ilk silinmemiş üyenin geçerli telefonu. Tıklanan satır KVKK ile silinmişse
    /// null — silinmiş kaydın tıklamasıyla başka satırın numarasına mesaj gitmez (bugünkü davranış:
    /// <c>PhoneRequired</c>).</summary>
    public string? ContactPhone
    {
        get
        {
            var leased = Members.FirstOrDefault(m => string.Equals(m.Id, LeasedId, StringComparison.Ordinal));
            if (leased is not null)
            {
                if (PhoneNormalizer.IsValidTr(leased.Phone)) return leased.Phone;
                if (leased.Purged) return null;
            }
            return Members.FirstOrDefault(m => !m.Purged && PhoneNormalizer.IsValidTr(m.Phone))?.Phone;
        }
    }

    /// <summary>Tek satırlık kişi (grup okunamadığında ya da test kurulumunda).</summary>
    public static PaymentPerson Single(Customer customer)
        => new(customer.Id, new[]
        {
            new PaymentPersonMember(customer.Id, customer.Phone, Purged: false,
                customer.RecipientPaysActive, customer.TotalAmount, customer.Platform, customer.Username),
        });

    /// <summary>Üye Id'lerinin sıradan bağımsız anahtarı.</summary>
    public static string KeyOf(IEnumerable<string> memberIds)
        => string.Join("|", memberIds.Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal));
}

/// <summary>Kişinin hangi üye kümesi (<see cref="PaymentPerson.IdsOf"/>): <see cref="History"/> = bütün üyeler
/// (<see cref="PaymentPerson.MemberIds"/>), <see cref="Action"/> = <see cref="PaymentPerson.ActionMemberIds"/>,
/// <see cref="Server"/> = <see cref="PaymentPerson.ServerMemberIds"/>.</summary>
public enum PersonSet
{
    History,
    Action,
    Server,
}

/// <summary>
/// Yeni ödeme işinin sahip satırı — saf ve belirlenimli. Sıra:
/// <list type="number">
/// <item>GUID "N" biçimli Id VE sunucunun kabul edeceği Platform/Username
///   (<see cref="ServerCustomerRule.IsServerAcceptable"/>; ikisi birlikte <see cref="IsOwnerCandidate"/>):
///   sunucu yalnız böyle satıra düşüm yazar. Gönderilemeyen satır sahip olsaydı çapa hiç yazılamaz, kişide
///   kalıcı <c>customer-not-synced</c> olurdu. Gönderilemeyen satır başka bilgisayara da inmez — iki
///   bilgisayarın seçimi tutarlı kalır. GUID'siz ya da gönderilemeyen üye hiç sahip olmaz,</item>
/// <item>silinmemiş (<c>PurgedAt IS NULL</c>) önce,</item>
/// <item>geçerli TR telefonu olan önce (<see cref="PhoneNormalizer.IsValidTr"/> — <c>PhoneRequired</c>
///   kapısıyla aynı kural),</item>
/// <item>Id (küçük harfe indirilmiş, ordinal), eşitlikte ham Id (ordinal).</item>
/// </list>
/// <para><see cref="Order"/>'ın ilk anahtarı yalnız GUID'dir (<see cref="IsOwnerCapable"/>): GUID'li ama
/// gönderilemeyen üye listede yerinde kalır, <see cref="PickOwner"/> onu atlar. Adayların kendi aralarındaki
/// sıra 2–4 ile aynı olduğu için seçilen sahip yukarıdaki sıranın aynısıdır; <c>MemberIds</c> sırası ve
/// iletişim telefonu yedeği gönderilebilirlikten etkilenmez.</para>
/// <para>Liste sırası, <c>TotalAmount</c>, <c>LastSeenAt</c> KULLANILMAZ: senkron yakınsadıktan sonra
/// iki bilgisayar aynı kişi ve kapsam için aynı (WpfCustomerId, ScopeKey) çiftini seçer. Telefon
/// önceliği tek telefonlu grupta bugünkü kart birincilini korur.</para>
/// <para>Kural yalnız YENİ işin sahibini seçer: telefonu sonradan değişen bir üye var olan işin
/// sahibini değiştirmez (iş üye taramasıyla bulunur).</para>
/// </summary>
public static class PaymentOwnerRule
{
    /// <summary>Id sunucuya müşteri kimliği (WpfCustomerId) olarak gidebilir mi (GUID "N"). Sahip seçimine
    /// yetmez — <see cref="IsOwnerCandidate"/>. Id dizesiyle sorulan yerler (miras işler, kapsam adayları,
    /// <c>memberIds</c>) bunu kullanır.</summary>
    public static bool IsOwnerCapable(string id) => Guid.TryParseExact(id, "N", out _);

    /// <summary>Üye yeni işin sahibi olabilir mi: Id GUID ("N") VE satır sunucuya gönderilebilir
    /// (<see cref="ServerCustomerRule.IsServerAcceptable"/>, ortak bakiye §6.1-a, M14). Sınır: "gönderilebilir"
    /// silinmişliğe bakmaz, oysa müşteri senkronu <c>PurgedAt</c>'li satırı göndermez
    /// (<c>WpfCustomerProjectionSyncService</c>) — hiç gönderilmeden yerelde silinmiş GUID'li satır sunucuya hiç
    /// ulaşmaz; böyle bir sahip ancak kişinin canlı adayı yoksa seçilir (<see cref="Order"/>: silinmişler canlılardan
    /// sonra).</summary>
    public static bool IsOwnerCandidate(PaymentPersonMember member)
        => IsOwnerCapable(member.Id) && ServerCustomerRule.IsServerAcceptable(member.Platform, member.Username);

    /// <summary>Üyeleri sahip kuralı sırasına dizer (GUID'siz üyeler sona; iletişim için yine
    /// listede kalırlar).</summary>
    public static IReadOnlyList<PaymentPersonMember> Order(IEnumerable<PaymentPersonMember> members)
        => members
            .GroupBy(m => m.Id, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(m => IsOwnerCapable(m.Id) ? 0 : 1)
            .ThenBy(m => m.Purged ? 1 : 0)
            .ThenBy(m => PhoneNormalizer.IsValidTr(m.Phone) ? 0 : 1)
            .ThenBy(m => m.Id.ToLowerInvariant(), StringComparer.Ordinal)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToList();

    /// <summary>Sahip satırın Id'si: sahip kuralı sırasındaki ilk aday (<see cref="IsOwnerCandidate"/>);
    /// aday yoksa null.</summary>
    public static string? PickOwner(IEnumerable<PaymentPersonMember> members)
        => Order(members).FirstOrDefault(IsOwnerCandidate)?.Id;
}
