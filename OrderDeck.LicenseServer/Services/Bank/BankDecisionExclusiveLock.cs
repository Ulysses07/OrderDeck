using OrderDeck.LicenseServer.Data;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Silme, durdurma ve hesap reddinin lisans karar kilidini <b>özel</b> alması (S4 planı Karar 2, Seçenek A; tasarım §15 S4 satırı
/// "en yalını"). Karar yazarlarının hepsi aynı kaynağı paylaşımlı alır (<see cref="BankDecisionAppLock"/>): özel kilit uçuştaki karar
/// yazımlarının işlemlerini bekler, tutulurken yeni karar yazılmaz. Böylece ya yazar önce commit eder ve kilidi alan onun satırını
/// görür, ya kilidi alan önce commit eder ve yazar kilitten sonraki okumasında (karar iskeleti, Karar 3) onun sonucunu görür.
/// <para>Birden çok lisans tekilleştirilip <see cref="Guid"/> sırasıyla (<c>OrderBy(id =&gt; id)</c>) ve tek tek alınır: iki silme
/// birbirini kilitlenmeye sokmaz. Kilit işlem sahiplidir (commit ya da geri alma bırakır); yalnız açık ilişkisel işlemde çağrılır,
/// çağıran <c>IsRelational()</c>'ı sınar (<see cref="ObifinConnectionService"/>'in kimlik değişimi deseni). InMemory'de hiçbir şey
/// yapmaz.</para>
/// <para>Zaman aşımı, iptal ya da kilitlenme kurbanı <see cref="BankDecisionExclusiveBusyException"/>'dır
/// (<see cref="BusyMessage"/>): hiçbir şey yazılmamıştır, çağıran işlemi geri alır ve iletiyi gösterir (500 değil).</para>
/// </summary>
public static class BankDecisionExclusiveLock
{
    /// <summary>Özel kilidi bekleme sınırı (<see cref="ObifinConnectionService.ResetLockTimeout"/> emsali).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Kilit süresinde alınamadı: yöneticiye gösterilen ileti (kimlik yok).</summary>
    public const string BusyMessage = "Bu lisansta bir banka kararı yazılıyor; işlem yapılmadı. Birkaç saniye sonra yeniden deneyin.";

    /// <summary>Lisansların karar kilidini sırayla özel alır (açık işlemde).</summary>
    /// <exception cref="BankDecisionExclusiveBusyException">Bir kilit <paramref name="timeout"/> içinde alınamadı.</exception>
    public static async Task AcquireOrderedAsync(LicenseDbContext db, IEnumerable<Guid> licenseIds, TimeSpan timeout,
        CancellationToken ct)
    {
        foreach (var licenseId in licenseIds.Distinct().OrderBy(id => id))
        {
            try
            {
                await BankDecisionAppLock.AcquireExclusiveAsync(db, licenseId, timeout, ct);
            }
            catch (BankDecisionBusyException)
            {
                throw new BankDecisionExclusiveBusyException(BusyMessage);
            }
        }
    }
}

/// <summary>Karar kilidi özel alınamadı (<see cref="BankDecisionExclusiveLock"/>): iletisi <see cref="BankDecisionExclusiveLock.BusyMessage"/>.
/// Hiçbir şey yazılmamıştır.</summary>
public sealed class BankDecisionExclusiveBusyException(string message) : Exception(message);
