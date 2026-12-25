namespace OrderDeck.Licensing.Api.Models;

/// <summary>
/// Yayıncının müşteri kartından girdiği SMS reddi. Alanlar sunucudaki
/// <c>LicensesSmsRevocationsController.RevocationRequest</c> ile birebir. Onay alanı yok ve olmayacak:
/// masaüstü yalnız geri çekme yönünde çalışır.
/// </summary>
/// <param name="RequestId">Kuyruk kaleminin kimliği; yeniden denemede aynı kalır, sunucu tekrarı tanır.</param>
/// <param name="Phone">E.164.</param>
/// <param name="RecordedAt">Yayıncının reddi girdiği an (çevrimdışı kuyrukta beklemiş olabilir).</param>
public sealed record SmsRevocationRequest(Guid RequestId, string Phone, DateTimeOffset RecordedAt);

/// <param name="Outcome"><c>recorded</c>, <c>already-recorded</c>, <c>no-brand</c> (SMS hesabı doğrulanınca
/// uygulanır) ya da <c>invalid-phone</c>. Dördü de kesin sonuçtur — yeniden gönderilmez.</param>
public sealed record SmsRevocationResponse(string Outcome);

/// <summary>Müşteri kartının durum sorusu. Telefon adreste değil gövdede (istek günlükleri adresi yazar).</summary>
public sealed record SmsRevocationStatusRequest(string Phone);

/// <param name="Revoked">Lisansın markasında bu numara için geçerli bir ret var mı (kaynağı ne olursa olsun).</param>
/// <param name="RevokedAt">Reddin beyan anı.</param>
public sealed record SmsRevocationStatusResponse(bool Revoked, DateTimeOffset? RevokedAt);
