using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Bir IBAN özetinin sayılan bağı (<see cref="IbanBondPersons.ReadAsync(LicenseDbContext, Guid, string, CancellationToken)"/>).</summary>
/// <param name="MemoryId">Bağ satırı (<see cref="CustomerIbanMemory.Id"/>).</param>
/// <param name="WpfCustomerId">Bağın kayıtlı olduğu kayıt; birleştirilmiş kopya olabilir.</param>
/// <param name="Canonical">Zincirin vardığı kayıt: lisansın silinmemiş asıl kaydı.</param>
/// <param name="PersonKey">Asıl kaydın kişisi (<see cref="PaymentPersonKey.ForCanonical"/>; tasarım §2 "Kişi").</param>
/// <param name="LearnedFrom">Bağı neyin öğrettiği.</param>
/// <param name="Confirmed">Son doğrulaması: <c>LastConfirmedAt ?? CreatedAt</c> (saklama işinin ifadesi).</param>
public sealed record BondPerson(Guid MemoryId, Guid WpfCustomerId, Guid Canonical, string PersonKey, IbanMemorySource LearnedFrom,
    DateTimeOffset Confirmed);

/// <summary>
/// Bir IBAN özetinin sayılan bağları ve kişileri (tasarım §2.4, §2.5; S3b planı Karar 3). Kural eşleştiricinin IBAN kümesidir
/// (<see cref="PaymentMatcher"/>, sınıf özeti "IBAN kümesi"): (lisans, özet)'in bütün bağları
/// <see cref="CustomerIdResolver.ChainOfAsync"/> ile asıl kayda çözülür; zinciri geçici ya da silinmiş kopyadan geçen ya da lisansın
/// silinmemiş asıl kaydına varmayan bağ (silinmiş asıl kayıt, başka lisansın kaydı, adım sınırında kalan kopya) sayılmaz. Kişi asıl
/// kaydın <see cref="PaymentPersonKey.ForCanonical"/>'ıdır. Kural tek yerdedir: eşleştiricinin kümesi, gölge öğrenmenin çelişkisi
/// (<see cref="PaymentMatchReconciler"/>, Karar 1) ve "Evet"in kişi sayımı (<c>Shared</c>, Karar 2) onu kullanır. Ayrışsaydı
/// eşleştiricinin tek kişi saydığı özete gölge ikinci kişinin çiftini yazar ya da "Evet" yanlış <c>Shared</c> yazardı.
/// <para>Okuma izlemez ve veritabanınındır: izleyicide bekleyen eklenmiş bağ görünmez ("Evet"in yeni çifti okumada yoktur).
/// İzleyicide silinmek üzere işaretli (Deleted) bağ sayılmaz: aynı denemede sarılan elle kararın çifti (Karar 2) kayıttan sonra
/// yoktur (<see cref="BankSubjectScrub.IbanDerivedProposalsAsync"/>'in silinenleri kimlikle dışlama deseni).</para>
/// <para>Sıra verilmez, sıralama çağıranındır. Bağ başına bir öğe döner, kişiye toplamak çağıranındır. Günlüğe yazmaz.</para>
/// </summary>
public static class IbanBondPersons
{
    public static Task<IReadOnlyList<BondPerson>> ReadAsync(LicenseDbContext db, Guid licenseId, string ibanHash, CancellationToken ct)
        => ReadAsync(db, licenseId, ibanHash, personOf: null, ct);

    /// <param name="personOf">Varış kaydının kişisi; kayıt lisansın silinmemiş asıl kaydı değilse null. Eşleştirici aday listesini
    /// verir (aynı geçiş: kullanıcı adı ve IBAN katmanı aynı listeyle sayar); boşsa varışlar veritabanından okunur.</param>
    internal static async Task<IReadOnlyList<BondPerson>> ReadAsync(LicenseDbContext db, Guid licenseId, string ibanHash,
        Func<Guid, string?>? personOf, CancellationToken ct)
    {
        var unwound = db.ChangeTracker.Entries<CustomerIbanMemory>().Where(e => e.State == EntityState.Deleted)
            .Select(e => e.Entity.Id).ToHashSet();
        var bonds = (await db.CustomerIbanMemories.AsNoTracking()
                .Where(m => m.LicenseId == licenseId && m.IbanHash == ibanHash)
                .Select(m => new { m.Id, m.WpfCustomerId, m.LearnedFrom, Confirmed = m.LastConfirmedAt ?? m.CreatedAt })
                .ToListAsync(ct))
            .Where(b => !unwound.Contains(b.Id))
            .ToList();
        if (bonds.Count == 0) return [];
        // Zincir kuralı tek yerde (CustomerIdResolver): geçici ya da silinmiş kopyadan geçen bağ sayılmaz.
        var chains = await new CustomerIdResolver(db).ChainOfAsync(licenseId, bonds.Select(b => b.WpfCustomerId), ct);
        var live = bonds.Where(b => chains[b.WpfCustomerId] is { ViaProvisionalCopy: false, ViaPurgedCopy: false }).ToList();
        if (live.Count == 0) return [];
        personOf ??= await PersonsOfAsync(db, licenseId, live.Select(b => chains[b.WpfCustomerId].Canonical), ct);
        var counted = new List<BondPerson>(live.Count);
        foreach (var bond in live)
        {
            var canonical = chains[bond.WpfCustomerId].Canonical;
            if (personOf(canonical) is { } person)
                counted.Add(new BondPerson(bond.Id, bond.WpfCustomerId, canonical, person, bond.LearnedFrom, bond.Confirmed));
        }
        return counted;
    }

    /// <summary>Kaydın kişisi: lisansın silinmemiş asıl kaydıysa <see cref="PaymentPersonKey.ForCanonical"/> (grubuyla), değilse
    /// yalnız kendisi (grupsuz anahtar: sayılan bir bağın kişisiyle eşleşmez; <see cref="PaymentMatcher.SamePersonAsync"/>'in aday
    /// olmayan Id kuralı). İzlemez.</summary>
    internal static async Task<string> PersonOfAsync(LicenseDbContext db, Guid licenseId, Guid customer, CancellationToken ct)
    {
        var row = await db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.LicenseId == licenseId && c.PurgedAt == null && c.Id == customer)
            .Select(c => new { c.GroupId })
            .FirstOrDefaultAsync(ct);
        return PaymentPersonKey.ForCanonical(customer, row?.GroupId);
    }

    /// <summary>Varışların kişileri: lisansın silinmemiş asıl kayıtları (varsayılan sorgu süzgeci kopyayı dışlar), yoksa null.</summary>
    private static async Task<Func<Guid, string?>> PersonsOfAsync(LicenseDbContext db, Guid licenseId, IEnumerable<Guid> canonicals,
        CancellationToken ct)
    {
        var ids = canonicals.Distinct().ToList();
        var persons = (await db.WpfCustomerProjections.AsNoTracking()
                .Where(c => c.LicenseId == licenseId && c.PurgedAt == null && ids.Contains(c.Id))
                .Select(c => new { c.Id, c.GroupId })
                .ToListAsync(ct))
            .ToDictionary(c => c.Id, c => PaymentPersonKey.ForCanonical(c.Id, c.GroupId));
        return id => persons.GetValueOrDefault(id);
    }
}
