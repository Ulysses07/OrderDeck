using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Havale sorularının lisanstaki hâli (spec 2026-10-10 §2.7).</summary>
public enum BankQuestionState
{
    /// <summary>Bayrak kapalı (kill switch) ya da lisans satırı yok.</summary>
    Off,

    /// <summary>Bayrak açık, ama bağlantı eşleştirmeye kapalı (yok, durdurulmuş ya da yerel verisi silinmiş) ya da banka
    /// anahtarı geçersiz.</summary>
    Stopped,

    /// <summary>Bayrak açık, bağlantı eşleştirmeye açık ve banka anahtarı geçerli.</summary>
    Enabled,
}

/// <summary>Lisansın soru hâli ve soruların ilk açılış anı (<see cref="License.BankQuestionsSince"/>; hâlden bağımsız, lisans
/// satırı yoksa boş).</summary>
public sealed record BankQuestionStatus(BankQuestionState State, DateTimeOffset? Since);

/// <summary>
/// Havale sorularının üç hâli, tek yerde (spec 2026-10-10 §2.7): <see cref="BankQuestionState.Enabled"/> = bayrak
/// (<see cref="License.BankQuestionsEnabled"/>) ve eşleştirmeye açık bağlantı
/// (<see cref="ObifinConnectionService.MatchingStateAsync"/> doğru; bağlantısız lisansın <c>null</c>'ı da durdurur) ve geçerli
/// banka anahtarı (<see cref="BankHasher.IsValidKey"/>); <see cref="BankQuestionState.Stopped"/> = bayrak açık, öbür ikisinden
/// biri yok; <see cref="BankQuestionState.Off"/> = bayrak kapalı ya da lisans satırı yok (lisanssız çağıranlar, ör. lisans
/// tohumlamayan sink ve tarama testleri, gölge yolda kalır). Soru listeleri, karar uçları (seçici ve <c>requests</c> dahil),
/// otomatik onay, tarama ve besleme bekçisi yalnız <see cref="BankQuestionState.Enabled"/>'da çalışır; karar ucu
/// <see cref="BankQuestionState.Stopped"/>'ta 409 <c>matching-stopped</c> (KVKK K-6: durdurulan bağlantının verisi işlenmez),
/// <see cref="BankQuestionState.Off"/>'ta 409 <c>questions-off</c> döner. Lisans başına okuma <see cref="ReadAsync"/>, küme
/// <see cref="EnabledLicenses"/>; ikisi aynı kuralı uygular.
/// <para><b>Düz okuma (S3a planı Karar 1).</b> Hâl kilitsiz okunur; RCSI'da uçuştaki bir <c>bank-questions disable</c> commit
/// olana dek görülmez ve birkaç <c>Awaiting</c> daha yazdırabilir: zararsız, soru onay değildir. Kill switch'in kilitli okuması
/// (<c>WithReadCommittedLock</c>) otomatik onayla gelir (S6).</para>
/// </summary>
public static class BankQuestionGate
{
    /// <summary>Lisansın hâli ve <c>Since</c>'i. Bağlantı yalnız bayrak açıkken okunur.</summary>
    public static async Task<BankQuestionStatus> ReadAsync(LicenseDbContext db, Guid licenseId, BankOptions bank,
        CancellationToken ct)
    {
        var license = await db.Licenses.AsNoTracking().Where(l => l.Id == licenseId)
            .Select(l => new { l.BankQuestionsEnabled, l.BankQuestionsSince })
            .SingleOrDefaultAsync(ct);
        if (license is null) return new BankQuestionStatus(BankQuestionState.Off, null);
        if (!license.BankQuestionsEnabled) return new BankQuestionStatus(BankQuestionState.Off, license.BankQuestionsSince);

        var enabled = BankHasher.IsValidKey(bank.HashKey)
            && await ObifinConnectionService.MatchingStateAsync(db, licenseId, ct) == true;
        return new BankQuestionStatus(enabled ? BankQuestionState.Enabled : BankQuestionState.Stopped, license.BankQuestionsSince);
    }

    /// <summary><see cref="BankQuestionState.Enabled"/> lisanslar, birleştirilebilir sorgu olarak (tarama, kuyruk, sayaç).
    /// Anahtar geçersizse boş küme.</summary>
    public static IQueryable<License> EnabledLicenses(LicenseDbContext db, BankOptions bank)
    {
        if (!BankHasher.IsValidKey(bank.HashKey)) return db.Licenses.Where(_ => false);
        // Alt sorgu yerel değişkende (BankMatchSweepJob kalıbı): ifade özelliği lambda'nın içinde çağrılsaydı EF onu
        // çeviremeyebilirdi.
        var matchingLicenses = db.ObifinConnections.Where(ObifinConnectionService.MatchingActive).Select(c => c.LicenseId);
        return db.Licenses.Where(l => l.BankQuestionsEnabled && matchingLicenses.Contains(l.Id));
    }
}
