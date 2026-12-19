using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Sync;

/// <summary>
/// Lisansın kopyaları, açılış komutlarının sürüm koşulu için (bugün <c>sales-sync off-broadcast status|enable</c>):
/// kimlik, bildirilen sürüm, son görülme ve "bilgisayarı iptal edilmiş" hükmü. Sürüm koşulu son 14 günde görülmüş her
/// kopyaya bakar; etkinleştirmesi iptal edilmiş (<see cref="Activation.DeactivatedAt"/>: yönetim panelinde
/// Aktivasyonlar, "İptal Et"; yönetici API'si; ya da bilgisayarın kendi kaldırma isteği,
/// <c>POST /api/v1/licenses/deactivate</c>) ve o andan beri hiç görülmeyen bilgisayarın kopyası pencere dolana kadar
/// açılışı bekletmesin diye sayılmaz.
///
/// <para><b>Kural</b> (tek tanımı buradadır; kapalı-hata). Kopya, bilgisayarı iptal edilmiş sayılır ancak ve ancak:
/// <list type="number">
///   <item><see cref="WpfReplica.HardwareFingerprint"/> dolu;</item>
///   <item>kopya ikinci bir parmak iziyle hiç görülmemiş (<see cref="WpfReplica.HardwareFingerprintConflictAt"/> boş).
///   Parmak izinde ilk yazan kazanır; klon izi varsa satırı (son görülmeyi ve sürümü) birden çok makine ilerletir ve
///   iptal edilenin hangisi olduğu bilinemez;</item>
///   <item>aynı lisansta o parmak iziyle iptal edilmemiş bir etkinleştirme yok;</item>
///   <item>aynı lisansta o parmak iziyle, iptal anı kopyanın son görülmesinden önce olmayan
///   (<c>DeactivatedAt &gt;= LastSeenAt</c>) bir etkinleştirme var: kopya iptalden sonra bir daha görülmedi.</item>
/// </list>
/// Öbür her durumda kopya eskisi gibi sayılır: parmak izi boş, klon izi var, hiçbir etkinleştirmeyle eşleşmiyor, aynı
/// parmak iziyle yeniden etkinleştirilmiş, iptalden sonra yine görülmüş, iptal başka lisansta. Hüküm her okumada
/// yeniden hesaplanır, hiçbir yere yazılmaz: bilgisayar yeniden etkinleşir ya da kopya yeniden görülürse kendiliğinden
/// yeniden sayılır.</para>
///
/// <para>Parmak izi yalnız veritabanındaki bu karşılaştırmada kullanılır; seçilmez, belleğe alınmaz. Makine adı hiç
/// okunmaz. Eşitlik veritabanınındır: etkinleştirmelerin (lisans, parmak izi) benzersiz diziniyle aynı karşılaştırma.</para>
/// </summary>
public static class ReplicaVersions
{
    /// <param name="ClientVersion">User-Agent'tan okunan ham sürüm; boş ya da bozuk olabilir.</param>
    /// <param name="DeviceCancelled">Bilgisayarı iptal edilmiş ve kopya iptalden beri görülmemiş (sınıf dokümanındaki
    /// kural). Pencereden bağımsızdır: son görülmeye çağıran ayrıca bakar.</param>
    public sealed record Row(Guid ReplicaId, string? ClientVersion, DateTimeOffset LastSeenAt, bool DeviceCancelled);

    /// <summary>Lisansın bütün kopyaları (pencereye göre süzülmez, sırasız). Salt okunur.</summary>
    public static async Task<IReadOnlyList<Row>> ListAsync(LicenseDbContext db, Guid licenseId, CancellationToken ct)
        => await db.WpfReplicas.AsNoTracking()
            .Where(r => r.LicenseId == licenseId)
            .Select(r => new Row(
                r.ReplicaId,
                r.ClientVersion,
                r.LastSeenAt,
                r.HardwareFingerprint != null && r.HardwareFingerprint != ""
                    && r.HardwareFingerprintConflictAt == null
                    && !db.Activations.Any(a => a.LicenseId == r.LicenseId
                        && a.HardwareFingerprint == r.HardwareFingerprint
                        && a.DeactivatedAt == null)
                    && db.Activations.Any(a => a.LicenseId == r.LicenseId
                        && a.HardwareFingerprint == r.HardwareFingerprint
                        && a.DeactivatedAt >= r.LastSeenAt)))
            .ToListAsync(ct);
}
