using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin açık ödeme isteği soruları (yazım hatası düzeltme spec'i 2026-12-22 §6, §8). Açık istek beklenti okuyucusunun
/// tanımıdır (<see cref="PersonExpectations.OpenRecordIds"/>): canlı kira ya da kalanı olan (veya bilinmeyen), siparişleri kargoya
/// bağlanmamış, süresi geçmemiş istek. İki soru da okuyucuyu kişi düzeyinde çağırır (havale 0, verilen anla); kayıtları
/// kişi anahtarıyla değil üye kesişimiyle, kopyalarla bulur. Salt okunur: yazmaz, kilit almaz.
/// </summary>
public sealed class UsernameFixOpenRequests(
    LicenseDbContext db, PaymentExpectationReader expectations, PaymentPersonResolver people)
{
    /// <summary>
    /// Kişide açık istek var mı (<c>person-key-change-open-request</c>): kişinin (asıl kaydın grubu, grupsuzsa kayıt) okumasında açık
    /// kayıt var.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="canonicalId">Kişinin bir asıl kaydı (kopya değil; çağıran ham okur).</param>
    /// <param name="now">Soru anı: canlı kira ve süre buna göre.</param>
    /// <param name="ct">İptal.</param>
    public async Task<bool> PersonHasOpenAsync(Guid licenseId, Guid canonicalId, DateTimeOffset now, CancellationToken ct) =>
        (await OpenRecordIdsAsync(licenseId, canonicalId, now, ct)).Count > 0;

    /// <summary>
    /// Satırın kendi açık isteği var mı (<c>open-payment-request</c>): kişinin açık kayıtları satırın kendi kayıtlarıyla (üyesi satır
    /// ya da kopyalarından biri; <see cref="PaymentExpectationReader.MemberRecordIdsAsync"/>) kesişiyor. Kayıt sahibini daima üye
    /// olarak taşır: ayrı sahip sorgusu gerekmez. Aynı grubun başka bir üyesine yazılmış istek satırın değildir. Önce satırın kendi
    /// kayıtlarına bakılır (hafif sorgular; yazım hatalı satırların çoğunun isteği yoktur), kişinin tam okuması yalnız kayıt varsa
    /// yapılır; kesişim sıradan bağımsızdır.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="rowId">Satır (asıl kayıt; kopya değil).</param>
    /// <param name="now">Soru anı: canlı kira ve süre buna göre.</param>
    /// <param name="ct">İptal.</param>
    public Task<bool> RowHasOpenAsync(Guid licenseId, Guid rowId, DateTimeOffset now, CancellationToken ct) =>
        RowHasOpenAsync(licenseId, rowId, () => OpenRecordIdsAsync(licenseId, rowId, now, ct), ct);

    /// <summary>
    /// <see cref="RowHasOpenAsync(Guid, Guid, DateTimeOffset, CancellationToken)"/>'in kuralı, kişinin açık kayıtları
    /// çağırandan: kuralın tek tanımı budur. Ret denetimi (<see cref="UsernameFixSubjectReader.ReasonsAsync"/>) kişi anahtarı
    /// başına bir kez okuduğu kümeyi verir. Okuma tembeldir: yalnız satırın kendi kaydı varsa ve soru başına bir kez istenir.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="rowId">Satır (asıl kayıt; kopya değil).</param>
    /// <param name="openOfPerson">Satırın kişisinin açık kayıtları (<see cref="OpenRecordIdsAsync"/>).</param>
    /// <param name="ct">İptal.</param>
    public async Task<bool> RowHasOpenAsync(
        Guid licenseId, Guid rowId, Func<Task<IReadOnlyList<Guid>>> openOfPerson, CancellationToken ct)
    {
        var own = await OwnRecordIdsAsync(licenseId, rowId, ct);
        if (own.Count == 0) return false;
        var open = await openOfPerson();
        return own.Any(open.Contains);
    }

    /// <summary>
    /// Kişinin açık kayıtları (<see cref="PersonExpectations.OpenRecordIds"/>): kişinin (asıl kaydın grubu, grupsuzsa kayıt)
    /// beklenti okuması, havale 0 ve verilen anla. İki sorunun ortak okumasıdır; aynı kişiyi birden çok kez soran çağıran sonucu
    /// kişi anahtarıyla saklayıp yeniden kullanabilir (<see cref="UsernameFixSubjectReader.ReasonsAsync"/>).
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="canonicalId">Kişinin bir asıl kaydı (kopya değil).</param>
    /// <param name="now">Soru anı: canlı kira ve süre buna göre.</param>
    /// <param name="ct">İptal.</param>
    public async Task<IReadOnlyList<Guid>> OpenRecordIdsAsync(
        Guid licenseId, Guid canonicalId, DateTimeOffset now, CancellationToken ct) =>
        (await expectations.ReadAsync(licenseId, canonicalId, 0m, now, ct)).OpenRecordIds;

    /// <summary><see cref="RowHasOpenAsync(Guid, Guid, Func{Task{IReadOnlyList{Guid}}}, CancellationToken)"/>'in iç adımı:
    /// satırın kendi kayıtları, üyesi satır ya da kopyalarından biri olan kayıtlar
    /// (<see cref="PaymentExpectationReader.MemberRecordIdsAsync"/>), açık olsun olmasın.</summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="rowId">Satır (asıl kayıt; kopya değil).</param>
    /// <param name="ct">İptal.</param>
    private async Task<IReadOnlyList<Guid>> OwnRecordIdsAsync(Guid licenseId, Guid rowId, CancellationToken ct) =>
        await PaymentExpectationReader.MemberRecordIdsAsync(db, people, licenseId, [rowId], ct);
}
