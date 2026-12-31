using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Banka kargo adımının eşik sorusunun havuzu (birleşik müşteri spec'i 2026-12-21 §7.1; koşucunun (d)'si, karar servisi ve
/// <c>Shortage</c> izleyicisinin kalkma dalı): adımın satırının açık dosyaları ve dosya ∪ kişinin eylem üyelerinin
/// (<see cref="PersonScope.ActionMembers"/>; gruplu kişide silinmişler dahil, A3 — masaüstüyle aynı küme) açık dosyaları. Masaüstü ve
/// Elle gir kişi havuzunu kullanır; banka adımı satır havuzundan sorsaydı aynı kişi için biri "eşik doldu", öbürü "dolmadı" derdi.
/// Yalnız soru ve onun gösterimi içindir (<see cref="ShowsPerson"/>): banka <b>kararı</b> satırda kalır (<c>PoolScope.Rows</c>).
///
/// <para>Salt okuma: kilit eklenmez, öbür üyelerin dosyaları izlenmeden okunur. Kişi kapsamı sürümden bağımsızdır (panel yolu, yalnız
/// <see cref="CustomerPersonScopeOptions.Enabled"/>); kapalıyken bugünkü satır havuzu (asıl kaydın açık dosyaları).</para>
/// </summary>
public sealed class PersonThresholdPool(
    LicenseDbContext db, PersonScopeReader people, IOptionsMonitor<CustomerPersonScopeOptions> options)
{
    /// <summary>
    /// Eşik havuzunun toplamı (<see cref="Shipment.CumulativeAmount"/>). <paramref name="known"/> çağıranın bellekteki dosyalarıdır
    /// (satırın izlenen açık dosyaları; bu koşunun açtığı ya da türettiği dahil): aynı Id'de veritabanındaki satırın yerine onlar
    /// sayılır. Yalnız açık (Pending/Held) dosyalar toplanır.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="customer">Adımın satırının asıl kaydı.</param>
    /// <param name="known">Çağıranın bellekteki dosyaları (satırın açık dosyaları ve adımın dosyası).</param>
    /// <param name="ct">İptal.</param>
    public async Task<decimal> SumAsync(Guid licenseId, string customer, IEnumerable<Shipment> known, CancellationToken ct) =>
        Sum(known, await MemberFilesAsync(licenseId, customer, ct));

    /// <summary>
    /// <see cref="SumAsync"/>'in veritabanı yarısı: kişinin üyelerinin (kapalı anahtarda yalnız asıl kaydın) veritabanındaki açık
    /// dosyaları, izlenmeden. Müşteriye bağlıdır, adıma değil: birden çok adımı okuyan çağıran (kargo adımı listesi) bunu müşteri başına
    /// bir kez okur ve her adımı <see cref="Sum"/> ile toplar; sonuç <see cref="SumAsync"/>'in aynısıdır.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="customer">Adımın satırının asıl kaydı.</param>
    /// <param name="ct">İptal.</param>
    public async Task<IReadOnlyList<Shipment>> MemberFilesAsync(Guid licenseId, string customer, CancellationToken ct)
    {
        var person = await people.ReadAsync(licenseId, customer, ct);
        var members = person.IsRowScope ? [person.CanonicalKey] : person.ActionMembers;

        var files = new List<Shipment>();
        foreach (var chunk in members.Chunk(PersonScopeReader.LoadChunk).Select(c => c.ToList()))
            files.AddRange(await db.Shipments.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && chunk.Contains(s.CustomerId)
                            && (s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held))
                .ToListAsync(ct));
        return files;
    }

    /// <summary>
    /// <see cref="SumAsync"/>'in bellek yarısı: <paramref name="known"/> (aynı Id'de önce gelen) ve <paramref name="members"/>'tan
    /// (<see cref="MemberFilesAsync"/>) Id'si görülmemiş olanlar; yalnız açık (Pending/Held) dosyaların tutarı.
    /// </summary>
    /// <param name="known">Çağıranın bellekteki dosyaları.</param>
    /// <param name="members">Kişinin üyelerinin veritabanındaki açık dosyaları.</param>
    public static decimal Sum(IEnumerable<Shipment> known, IReadOnlyList<Shipment> members)
    {
        var files = known.DistinctBy(s => s.Id).ToList();
        var seen = files.Select(s => s.Id).ToHashSet();
        foreach (var file in members)
            if (seen.Add(file.Id)) files.Add(file);

        return files.Where(s => s.Status is ShipmentStatus.Pending or ShipmentStatus.Held).Sum(s => s.CumulativeAmount);
    }

    /// <summary>
    /// Gösterilen havuzun kapsamı (kargo adımı listesinin <c>pool</c>'u, kararın <c>Pool</c>'u; WPF'in banka eşik çekmecesi bunu
    /// gösterir): istemci kişi kapsamındaysa (<see cref="CustomerPersonScopeOptions.AllowsDesktop"/>: anahtar açık ve masaüstü
    /// 0.9.16+) true, gösterilen havuz eşik sorusunun havuzudur (<see cref="SumAsync"/>); değilse false, çağıran bugünkü satır
    /// havuzunu gösterir. Eski masaüstünün hesap dökümü yok; sürümsüz ya da masaüstü olmayan istemci (panel) de satır kapsamıdır.
    ///
    /// <para>Yalnız ayardan ve <c>User-Agent</c>'tan çıkar, müşteriye bağlı değildir (<see cref="PersonScopeReader.ReadAsync"/>'in
    /// <c>IsRowScope</c>'u da aynı kuraldır): veritabanına dokunmaz, istek başına bir kez hesaplanır. Satır kapsamının yolu bu yüzden
    /// bugünkü gibi kişi okuması yapmaz.</para>
    /// </summary>
    /// <param name="userAgent">İstemcinin <c>User-Agent</c>'ı; null ya da boş: sürüm bilinmiyor, satır kapsamı.</param>
    public bool ShowsPerson(string? userAgent) => options.CurrentValue.AllowsDesktop(userAgent ?? string.Empty);
}
