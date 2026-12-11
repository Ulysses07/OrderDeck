using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>Kargo dosyasının kargo kararının dokunduğu hâli (S3d planı Karar 17 a): durum, bekletme anı ve komut damgası.</summary>
/// <param name="Status">Dosyanın durumu.</param>
/// <param name="HeldAt">Bekletme anı (<see cref="Shipment.HeldAt"/>); ölçüt değildir, yalnız geri yazılır.</param>
/// <param name="CommandedAt">Sunucu komutunun damgası (<see cref="Shipment.CommandedAt"/>): yalnız iki kargo çekirdeği basar.</param>
public sealed record ShipmentFileState(ShipmentStatus Status, DateTimeOffset? HeldAt, DateTimeOffset? CommandedAt);

/// <summary>
/// Kargo kararının bir dosyadaki etkisi (S3d planı Karar 17 a): kararın (ya da koşucunun saklı kararı uygulamasının) yazımından
/// önceki ve sonraki hâl. Kapsamın üç alandan birini değiştirdiği her dosya için bir etki; kapsamın açtığı dosyada önceki hâl
/// <c>Pending</c>/boş/boş.
/// </summary>
/// <param name="ShipmentId">Dosya.</param>
/// <param name="Before">Yazımdan önceki hâl.</param>
/// <param name="After">Yazımdan sonraki hâl: kararın bıraktığı hâl.</param>
public sealed record ShipmentEffect(Guid ShipmentId, ShipmentFileState Before, ShipmentFileState After)
{
    /// <summary>Etki dosyanın durumunu değiştirdi: geri çevirmenin sonucu (<see cref="DecisionUndo.Outcome"/>) yalnız böyle bir
    /// etkisi olan dosyada vardır.</summary>
    public bool ChangesStatus => Before.Status != After.Status;
}

/// <summary>Geri alınan onayın kargo kararının bir dosyadaki sonucu (S3d planı Karar 17 c-d; olayın <c>outcome</c>'u küçük
/// harf).</summary>
public enum DecisionUndoOutcome
{
    /// <summary>Dosya kararın bıraktığı hâldeydi, önceki hâline döndü.</summary>
    Restored,

    /// <summary>Karar dosyada kaldı: sonradan dokunulmuş ya da dosya bulunamadı.</summary>
    Kept,

    /// <summary>Dosya kargoya verilmiş: karar ve bağ kalır (Karar 16).</summary>
    Shipped,
}

/// <summary>Bir dosyanın geri çevirme planı (<see cref="ShipmentDecisionEffects.Plan"/>).</summary>
/// <param name="ShipmentId">Dosya.</param>
/// <param name="Outcome">Sonuç; yalnız bir etkinin durumunu değiştirdiği dosyada dolu.</param>
/// <param name="Write">Dosyaya yazılacak son hâl; boşsa dosyaya dokunulmaz.</param>
public sealed record DecisionUndo(Guid ShipmentId, DecisionUndoOutcome? Outcome, ShipmentFileState? Write);

/// <summary>
/// Kargo kararının dosyalardaki etkisi (S3d planı Karar 17; soru 8 = 2, sahip kararı 05.12.2026): onay geri alınınca onayın
/// adımda uyguladığı kargo kararı (<c>hold</c>, <c>recipient-pays</c>, eşikte <c>hold</c>; aynı kararla müşterinin değişen öbür açık
/// dosyaları dahil) dosya kargolanmamış ve kararın bıraktığı hâldeyse geri çevrilir. Şema yok: kayıt olaydadır (<c>decide</c>'ın
/// <c>ShipmentDecided</c>'ı, koşucunun <c>ShipmentDecisionApplied</c>'ı). Veritabanını sorgulamaz, yazmaz: kaydı
/// <see cref="Collect"/> bağlamın izleyicisinden (EF özgün değerleri) toplar, olayı çağıran yazar ve okur, planı koşucu uygular
/// (Görev 8).
///
/// <para><b>Kararın bıraktığı hâl (Karar 17 b).</b> Dosyanın <c>Status</c>'ü ve <c>CommandedAt</c>'i etkinin <c>after</c>'ına
/// eşit. Adımın o dosyadaki etkileri yeniden eskiye çözülür: çözülen etki dosyanın hâlini <c>before</c>'una çeker, sonraki (daha
/// eski) etki o hâlle sınanır; durumu değiştirmeyen etki (aynı adımın sonraki <c>normal</c> kararının kendi bekletilmiş dosyasına
/// bağı) zinciri koparmaz. <c>CommandedAt</c>'i yalnız iki kargo çekirdeği basar (bağlama ve karar: <c>attach-shipment</c>,
/// <c>shipment-decision</c>, koşucu, <c>decide</c>); tutar türetmesi, birleştirici, <c>disable</c>/<c>enable</c>, akış ve mod Off
/// push'u basmaz (push'un durum değişimi durumla yakalanır). Sonuç: sonraki her insan kararı (aynı türden yeniden "Beklet" dahil)
/// ve başkasının her yeni bağı kararı durdurur; araya giren fiyat, iptal ve PC'lerin çekmesi durdurmaz. Temkinli bedel:
/// "Beklet"ten sonra aynı dosyaya kurulan bağ da durdurur (aynı türden kararla ayırt edilemez).</para>
///
/// <para><b><c>HeldAt</c> ve <c>Version</c> ölçüt değildir.</b> Mod Off push'u WPF'in saniyelik <c>HeldAt</c>'ini her gönderimde
/// geri yazar (mod On'da yalnız damgalı kararla değişir); ölçüt olsaydı dokunulmamış dosya dokunulmuş sayılır, karar geri
/// dönmezdi. <c>Version</c>'ı her türetme ve komut artırır.</para>
///
/// <para><b>Plan (Karar 17 c).</b> Dosya başına: kargolanmış dosyaya yazılmaz (<see cref="DecisionUndoOutcome.Shipped"/>); hâli
/// olmayan dosyaya da (bulunamadı ya da müşterisi kilidin asıl kaydına çözülmedi) yazılmaz, karar kalır
/// (<see cref="DecisionUndoOutcome.Kept"/>). Çözülen zincirde dosya en eski çözülen etkinin <c>before</c>'una döner:
/// <c>Status</c>, <c>HeldAt</c> ve önceki <c>CommandedAt</c>, o boşsa geri çevirmenin anı (damga düşmez, açılış penceresi
/// korunur). Zincir ortada koparsa yalnız çözülen kısım yazılır, kalan karar <c>Kept</c>. Sonuç yalnız bir etkinin durumunu
/// değiştirdiği dosyada vardır: durumu değiştiren her etki çözüldüyse <see cref="DecisionUndoOutcome.Restored"/>, biri kaldıysa
/// <c>Kept</c>; yalnız damga etkisi olan dosyada sonuç yoktur ama çözülen damga geri yazılır.</para>
///
/// <para><b>Kayıt biçimi.</b> Olay ayrıntısının <c>effects</c> alanı (<see cref="ToDetails"/>; Web seçenekleri):
/// <c>[{id, before{status, heldAt, commandedAt}, after{…}}]</c>, durum küçük harf kod (<see cref="StatusCode"/>), anlar tam
/// hassasiyetle (100 ns ve ofset). Yalnız Id, kod ve an (§2.6). Boş liste kayıttır (dosya değiştirmeyen karar); anahtarı olmayan
/// olay kayıtsızdır (<see cref="TryRead"/> yanlış).</para>
/// </summary>
public static class ShipmentDecisionEffects
{
    /// <summary>Olay ayrıntısının seçenekleri (karar servisinin <c>DetailsJson</c>'ıyla aynı).</summary>
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Küçük harf kod → durum, ordinal.</summary>
    private static readonly IReadOnlyDictionary<string, ShipmentStatus> Statuses =
        Enum.GetValues<ShipmentStatus>().ToDictionary(StatusCode, StringComparer.Ordinal);

    /// <summary>Olay ayrıntısının <c>effects</c> öğesi (kayıt biçimi): dosya, önceki ve sonraki hâl.</summary>
    public sealed record EffectDetails(Guid Id, FileStateDetails Before, FileStateDetails After);

    /// <summary><see cref="EffectDetails"/>'in hâli: durum küçük harf kod.</summary>
    public sealed record FileStateDetails(string Status, DateTimeOffset? HeldAt, DateTimeOffset? CommandedAt);

    /// <summary>Durumun olaydaki küçük harf kodu (<c>pending</c>, <c>held</c>, <c>recipientpays</c>, <c>shipped</c>).</summary>
    public static string StatusCode(ShipmentStatus status) => status.ToString().ToLowerInvariant();

    /// <summary>Etkilerin olay ayrıntısındaki biçimi (sınıf özeti, "Kayıt biçimi"), aynı sırayla: ayrıntı kaydının
    /// <c>Effects</c> alanına yazılır.</summary>
    public static IReadOnlyList<EffectDetails> ToDetails(IEnumerable<ShipmentEffect> effects) =>
        effects.Select(e => new EffectDetails(e.ShipmentId, DetailsOf(e.Before), DetailsOf(e.After))).ToList();

    /// <summary>
    /// Kapsamın değiştirdiği dosyaların etkileri (Karar 17 a), verilen sırayla: izlenen her dosyanın <c>Status</c>, <c>HeldAt</c> ve
    /// <c>CommandedAt</c>'i EF'in özgün değeriyle karşılaştırılır, biri farklıysa bir etki (yalnız damgası değişen bağ hedefi dahil:
    /// aynı adımın sonraki kararı zinciri koparmasın); kapsamın açtığı (<c>Added</c>) dosyada önceki hâl <c>Pending</c>/boş/boş.
    /// Sorgu yok, yalnız izleyici okunur. Aynı denemede SaveChanges'ten ÖNCE çağrılır: kayıt özgün değerleri şimdikilere eşitler, sonra
    /// çağrılırsa etki görünmez (yeniden denemede izleyici temizlenir). Koşucu ve <c>decide</c> kapsamın izlediği dosyalarla çağırır
    /// (<c>SalesCommandScope.TrackedShipments</c>).
    /// </summary>
    /// <param name="db">Dosyaları izleyen bağlam.</param>
    /// <param name="tracked">Bağlamın izlediği dosyalar.</param>
    /// <exception cref="ArgumentException">Dosyalardan biri bağlamda izlenmiyor (ya da silinmek üzere).</exception>
    public static IReadOnlyList<ShipmentEffect> Collect(LicenseDbContext db, IEnumerable<Shipment> tracked)
    {
        var effects = new List<ShipmentEffect>();
        foreach (var shipment in tracked)
        {
            var entry = db.Entry(shipment);
            var before = entry.State switch
            {
                EntityState.Added => new ShipmentFileState(ShipmentStatus.Pending, null, null),
                EntityState.Unchanged or EntityState.Modified => new ShipmentFileState(
                    entry.Property(s => s.Status).OriginalValue,
                    entry.Property(s => s.HeldAt).OriginalValue,
                    entry.Property(s => s.CommandedAt).OriginalValue),
                _ => throw new ArgumentException("Etki yalnız bağlamın izlediği dosyadan toplanır.", nameof(tracked)),
            };
            var after = new ShipmentFileState(shipment.Status, shipment.HeldAt, shipment.CommandedAt);
            if (before != after) effects.Add(new ShipmentEffect(shipment.Id, before, after));
        }

        return effects;
    }

    /// <summary>
    /// Olay ayrıntısındaki etkileri okur (sınıf özeti, "Kayıt biçimi"), yazıldıkları sırayla.
    /// </summary>
    /// <param name="detailsJson">Olayın <c>DetailsJson</c>'ı.</param>
    /// <param name="effects">Etkiler; kayıtsızda boş.</param>
    /// <returns><c>effects</c> anahtarı varsa doğru (boş liste dahil); ayrıntı ya da anahtar yoksa yanlış (kayıtsız).</returns>
    /// <exception cref="JsonException">Bozuk JSON ya da bozuk kayıt (eksik Id ya da hâl, bilinmeyen durum kodu): kayıtsızdan
    /// ayrılır, çağıran olay ve adım Id'siyle loglar.</exception>
    public static bool TryRead(string? detailsJson, out IReadOnlyList<ShipmentEffect> effects)
    {
        effects = [];
        if (detailsJson is null
            || JsonSerializer.Deserialize<EffectsProbe>(detailsJson, DetailsJsonOptions)?.Effects is not { } recorded)
            return false;

        effects = recorded.Select(EffectOf).ToList();
        return true;
    }

    /// <summary>
    /// Bir dosyanın geri çevirme planı (Karar 17 b-c; sınıf özeti, "Plan"): adımın o dosyadaki etkileri yeniden eskiye çözülür,
    /// ölçüt <c>Status</c> + <c>CommandedAt</c>.
    /// </summary>
    /// <param name="shipmentId">Dosya.</param>
    /// <param name="current">Dosyanın bugünkü hâli; boş: dosya bulunamadı ya da müşterisi kilidin asıl kaydına çözülmedi.</param>
    /// <param name="newestFirst">Adımın bu dosyadaki etkileri, yeniden eskiye.</param>
    /// <param name="now">Geri çevirmenin anı: önceki <c>CommandedAt</c> boşsa yazılan damga.</param>
    /// <exception cref="ArgumentException">Etkilerden biri başka dosyanın.</exception>
    public static DecisionUndo Plan(
        Guid shipmentId, ShipmentFileState? current, IReadOnlyList<ShipmentEffect> newestFirst, DateTimeOffset now)
    {
        if (newestFirst.Any(e => e.ShipmentId != shipmentId))
            throw new ArgumentException("Etkilerin hepsi planlanan dosyanın olmalı.", nameof(newestFirst));

        var changesStatus = newestFirst.Any(e => e.ChangesStatus);
        if (current is null) return new DecisionUndo(shipmentId, changesStatus ? DecisionUndoOutcome.Kept : null, null);
        if (current.Status == ShipmentStatus.Shipped)
            return new DecisionUndo(shipmentId, changesStatus ? DecisionUndoOutcome.Shipped : null, null);

        var state = current;
        var resolved = 0;
        foreach (var effect in newestFirst)
        {
            if (state.Status != effect.After.Status || state.CommandedAt != effect.After.CommandedAt) break;
            state = effect.Before;
            resolved++;
        }

        DecisionUndoOutcome? outcome = !changesStatus ? null
            : newestFirst.Skip(resolved).Any(e => e.ChangesStatus) ? DecisionUndoOutcome.Kept
            : DecisionUndoOutcome.Restored;
        var write = resolved == 0 ? null : state with { CommandedAt = state.CommandedAt ?? now };
        return new DecisionUndo(shipmentId, outcome, write);
    }

    private static FileStateDetails DetailsOf(ShipmentFileState state) =>
        new(StatusCode(state.Status), state.HeldAt, state.CommandedAt);

    private static ShipmentEffect EffectOf(EffectDetails? recorded) =>
        recorded is { Before: { } before, After: { } after } && recorded.Id != Guid.Empty
            ? new ShipmentEffect(recorded.Id, StateOf(before), StateOf(after))
            : throw new JsonException("Kargo kararının etkisi eksik: id, before ve after zorunlu.");

    private static ShipmentFileState StateOf(FileStateDetails recorded) =>
        recorded.Status is { } code && Statuses.TryGetValue(code, out var status)
            ? new ShipmentFileState(status, recorded.HeldAt, recorded.CommandedAt)
            : throw new JsonException("Kargo kararının etkisinde bilinmeyen dosya durumu.");

    /// <summary>Olay ayrıntısından yalnız <c>effects</c>; öbür anahtarlar okunmaz. Anahtar yoksa ya da boşsa (null) kayıtsız.</summary>
    private sealed record EffectsProbe(IReadOnlyList<EffectDetails?>? Effects);
}
