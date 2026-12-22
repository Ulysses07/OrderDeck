using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Banka kargo adımının eşik sorusunun havuzu (birleşik müşteri spec'i 2026-12-21 §7.1; koşucunun (d)'si, karar servisi ve
/// <c>Shortage</c> izleyicisinin kalkma dalı): adımın satırının açık dosyaları ve dosya ∪ kişinin eylem üyelerinin
/// (<see cref="PersonScope.ActionMembers"/>; gruplu kişide silinmişler dahil, A3 — masaüstüyle aynı küme) açık dosyaları. Masaüstü ve
/// Elle gir kişi havuzunu kullanır; banka adımı satır havuzundan sorsaydı aynı kişi için biri "eşik doldu", öbürü "dolmadı" derdi.
/// Yalnız soru ve onun gösterimi içindir (<see cref="ShowsPersonAsync"/>): banka <b>kararı</b> satırda kalır (<c>PoolScope.Rows</c>).
///
/// <para>Salt okuma: kilit eklenmez, öbür üyelerin dosyaları izlenmeden okunur. Kişi kapsamı sürümden bağımsızdır (panel yolu, yalnız
/// <see cref="CustomerPersonScopeOptions.Enabled"/>); kapalıyken bugünkü satır havuzu (asıl kaydın açık dosyaları).</para>
/// </summary>
public sealed class PersonThresholdPool(LicenseDbContext db, PersonScopeReader people)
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
    public async Task<decimal> SumAsync(Guid licenseId, string customer, IEnumerable<Shipment> known, CancellationToken ct)
    {
        var person = await people.ReadAsync(licenseId, customer, ct);
        var members = person.IsRowScope ? [person.CanonicalKey] : person.ActionMembers;

        var files = known.DistinctBy(s => s.Id).ToList();
        var seen = files.Select(s => s.Id).ToHashSet();
        foreach (var chunk in members.Chunk(PersonScopeReader.LoadChunk).Select(c => c.ToList()))
            foreach (var file in await db.Shipments.AsNoTracking()
                         .Where(s => s.LicenseId == licenseId && chunk.Contains(s.CustomerId)
                                     && (s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held))
                         .ToListAsync(ct))
                if (seen.Add(file.Id)) files.Add(file);

        return files.Where(s => s.Status is ShipmentStatus.Pending or ShipmentStatus.Held).Sum(s => s.CumulativeAmount);
    }

    /// <summary>
    /// Gösterilen havuzun kapsamı (kargo adımı listesinin <c>pool</c>'u, kararın <c>Pool</c>'u; WPF'in banka eşik çekmecesi bunu
    /// gösterir): istemci kişi kapsamındaysa (<see cref="CustomerPersonScopeOptions.AllowsDesktop"/>: anahtar açık ve masaüstü
    /// 0.9.16+) true, gösterilen havuz eşik sorusunun havuzudur (<see cref="SumAsync"/>); değilse false, çağıran bugünkü satır
    /// havuzunu gösterir. Eski masaüstünün hesap dökümü yok; sürümsüz ya da masaüstü olmayan istemci (panel) de satır kapsamıdır.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="customer">Adımın satırının asıl kaydı.</param>
    /// <param name="userAgent">İstemcinin <c>User-Agent</c>'ı; null ya da boş: sürüm bilinmiyor, satır kapsamı.</param>
    /// <param name="ct">İptal.</param>
    public async Task<bool> ShowsPersonAsync(Guid licenseId, string customer, string? userAgent, CancellationToken ct) =>
        !(await people.ReadAsync(licenseId, customer, ct, desktopUserAgent: userAgent ?? string.Empty)).IsRowScope;
}
