using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Hesap onayının açıkça kaldırılması (KVKK K-6; S4 planı Karar 3, S4 kontrolcü kararı 24): kuralın tek yeri. Karar
/// servisinin kilit altı kapısı (<see cref="BankPaymentDecisionService"/>, <c>RevokedAccountAsync</c>) ve onay bağdaştırmasının aday
/// seçimi (<see cref="PaymentMatchReconciler"/>, <c>CandidatesAsync</c>: gölge yolu, karar servisinin <c>enabled</c> dalının planı ve
/// gap çözümü) bunu okur; ikisi ayrışamaz.</summary>
internal static class BankAccountApproval
{
    /// <summary>Lisansın onayı açıkça kaldırılmış Obifin hesapları (<c>ObifinAccountId</c>): lisansın <see cref="BankAccount"/>
    /// satırı var ve <c>ApprovedAt</c> boş. Satır (<c>LicenseId</c>, <c>ObifinAccountId</c>) tekildir ve aynı Obifin kullanıcısı başka
    /// lisansta da kayıtlı olabilir: lisans süzgeçsiz kural başka lisanstaki reddin satırıyla bu lisansın hareketlerini durdururdu.
    /// Satırı olmayan hesap burada yoktur, görüş yok: çekim yalnız onaylı hesabın hareketini yazar, reddedilen hesabın satırı maske
    /// için kalır. Birleştirilebilir sorgu (SQL'e çevrilir); okur, yazmaz.</summary>
    public static IQueryable<long> RevokedAccountIds(this IQueryable<BankAccount> accounts, Guid licenseId) =>
        accounts.Where(a => a.LicenseId == licenseId && a.ApprovedAt == null).Select(a => a.ObifinAccountId);
}
