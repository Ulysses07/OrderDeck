using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary><see cref="CustomerMergeCore.ApplyMergeAsync"/> seçenekleri (yazım düzeltme spec 2026-12-22 §7, §10).
/// Varsayılanlar kimlik birleştirme işinin bugünkü davranışıdır.</summary>
/// <param name="Exclude">Alan kuralından çıkarılan birimler (<see cref="CustomerSyncFields.Without"/>): kopyadan asıl
/// kayda damgası daha yeni olsa da yazılmaz; onları çağıran kendisi yazar. <see cref="CustomerFieldUnits.DisplayName"/>'i
/// <see cref="CustomerFieldUnits.FullName"/> olmadan çıkarmak, FullName doldurma kipinin takma ad tanımasını da kapatır
/// (kopyanın görünen adı takma ad sinyali olarak okunmaz).</param>
/// <param name="SaveCanonicalFirst">Kopya boşaltılıp yönlendirilmeden önce asıl kayıt ayrı bir <c>SaveChanges</c> ile
/// (çağıranın işleminde) yazılır: kopyanın ChangeSeq'i asıl kaydınkinden büyük olur, her bilgisayar asıl kaydı
/// kopyanın yönlendirmesinden önce alır (spec §10 adım 5). Kayıt o ana kadar izlenen her değişikliği yazar. Güvence
/// tek kopyalı çağrı içindir (yazım düzeltme): birden çok kopyada sonraki kopyanın kaydı öncekinin yönlendirmesini
/// asıl kayıtla birlikte yazardı, bu yüzden çekirdek öyle çağrıyı reddeder. İlişkisel sağlayıcıda çağıranın açık işlemi
/// şarttır: işlemsiz ilk kayıt hemen commit olur, kopyanın kaydı düşerse birleştirme yarım kalırdı.</param>
/// <param name="BeforeRetire">Kopya başına, alan aktarımından sonra; kopya boşaltılmadan, yönlendirilmeden ve
/// başvuruları taşınmadan önce çağrılır (ör. birleştirme işinin geçici bağ yüklemesi).</param>
public sealed record CustomerMergeOptions(
    CustomerFieldUnits Exclude = CustomerFieldUnits.None,
    bool SaveCanonicalFirst = false,
    Func<WpfCustomerProjection, CancellationToken, Task>? BeforeRetire = null);

/// <summary>
/// Kopyaları verilen asıl kayda birleştiren çekirdek: kimlik birleştirme işi
/// (<see cref="CustomerIdentityMergeJob"/>, asıl kaydı kendi seçer) ve yazım düzeltme (asıl kayıt operatörün seçtiği
/// R) ortak kullanır. Kopya başına: alanlar asıl kayda birim kuralıyla aktarılır, kopyanın kişisel alanları boşaltılır,
/// kopya asıl kayda yönlendirilir, kopyanın eski kopyaları düzleştirilir ve başvuruları
/// <see cref="CustomerIdentityMerger"/> ile taşınır.
/// <para>Silinmişliğin kişiye yayılması, grup birliği, bağların yeniden kanıtı, işlem ve son <c>SaveChanges</c>
/// çağıranındır: çekirdek çağıranın açık işleminde koşar, kendisi yalnız
/// <see cref="CustomerMergeOptions.SaveCanonicalFirst"/> istenince kaydeder.</para>
/// </summary>
public sealed class CustomerMergeCore
{
    private readonly LicenseDbContext _db;
    private readonly CustomerIdentityMerger _merger;

    public CustomerMergeCore(LicenseDbContext db, CustomerIdentityMerger merger)
    {
        _db = db;
        _merger = merger;
    }

    /// <param name="licenseId">Asıl kaydın ve kopyaların lisansı; zincir düzleştirme ve başvuru taşıma onunla süzülür.</param>
    /// <param name="canonical">İzlenen asıl kayıt.</param>
    /// <param name="copies">İzlenen kopyalar, bu sırayla işlenir (alan doldurma ilk dolu değeri alır).</param>
    /// <returns>Kopyaların taşınan başvuru sayılarının toplamı.</returns>
    /// <exception cref="ArgumentException">Hiçbir şey değişmeden: <see cref="CustomerMergeOptions.SaveCanonicalFirst"/> birden
    /// çok kopyayla, kopyalardan biri asıl kaydın kendisi ya da asıl kayıt veya bir kopya <paramref name="licenseId"/>'nin
    /// dışında.</exception>
    /// <exception cref="InvalidOperationException">Hiçbir şey değişmeden:
    /// <see cref="CustomerMergeOptions.SaveCanonicalFirst"/> ilişkisel sağlayıcıda açık işlem olmadan.</exception>
    public async Task<CustomerIdentityMerger.RepointCounts> ApplyMergeAsync(
        Guid licenseId, WpfCustomerProjection canonical, IReadOnlyList<WpfCustomerProjection> copies,
        CustomerMergeOptions options, CancellationToken ct)
    {
        // Korumalar her şeyden önce: yanlış çağrı hiçbir satırı değiştirmeden ve veritabanına gitmeden atar.
        if (options.SaveCanonicalFirst && copies.Count > 1)
            throw new ArgumentException(
                "SaveCanonicalFirst yalnız tek kopyalı çağrıda geçerlidir: sonraki kopyanın kaydı öncekinin yönlendirmesini asıl kayıtla birlikte yazardı.",
                nameof(options));
        if (canonical.LicenseId != licenseId)
            throw new ArgumentException("Asıl kayıt verilen lisansta değil.", nameof(canonical));
        foreach (var copy in copies)
        {
            if (copy.Id == canonical.Id)
                throw new ArgumentException("Kopyalardan biri asıl kaydın kendisi.", nameof(copies));
            if (copy.LicenseId != licenseId)
                throw new ArgumentException("Kopyalardan biri verilen lisansta değil.", nameof(copies));
        }
        if (options.SaveCanonicalFirst && _db.Database.IsRelational() && _db.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "SaveCanonicalFirst çağıranın açık işlemini ister: işlemsiz ilk kayıt hemen commit olur, birleştirme yarım kalabilirdi.");

        var total = new CustomerIdentityMerger.RepointCounts(0, 0, 0, 0, 0, 0, 0, 0, 0);
        foreach (var copy in copies)
        {
            // Her kopya alan kaynağıdır, iki süzgeçle: Shopper'ın açtığı
            // geçici kopyadan yalnız DAMGALI birimler (yayıncının kararı;
            // damgasız birim kaydolanın kendi beyanı — boş telefonu doldursa
            // kanıt kendiliğinden geçerdi); silinmiş kopyanın boşaltılmış
            // kişisel birimleri hiç (oradaki "damgalı boş" bilinçli silme
            // değil). Kara liste ve not gibi yayıncı kararları böylece
            // ikisinden de kaybolmaz. Çıkarılan birimler en son düşer.
            var fields = CustomerSyncFields.From(copy);
            if (copy.CreatedByShopper) fields = fields.StampedOnly();
            if (copy.PurgedAt is not null) fields = fields.WithoutScrubbedUnits();
            CustomerFieldMerge.Apply(canonical, fields.Without(options.Exclude));
            if (options.BeforeRetire is { } beforeRetire) await beforeRetire(copy, ct);
            if (options.SaveCanonicalFirst) await _db.SaveChangesAsync(ct);
            // Kopyanın boşaltılması silme kararı DEĞİL: PurgedAt'e dokunulmaz
            // (eşzamanlılık jetonu — aç/kapa yapmak eşzamanlı bir purge'ü ezerdi).
            // Kopyaya dönen satırın UpdatedAt'i KORUNUR (zincirden düzleştirilenler
            // de): PR-1 tarafında okuyan yok; elle PR-1 öncesi bir imaja dönülürse
            // eski `since` (kopya filtresi yok) yeni zamanlı kopyaları bütün
            // bilgisayarlara ikinci müşteri olarak yeniden dağıtırdı (bkz.
            // deploy/README "PR-1 geri dönüş tabanı"). Satır yine yazılır:
            // rowversion ilerler, değişiklik akışı yönlendirmeyi taşır.
            copy.ScrubPersonal();
            copy.MergedIntoId = canonical.Id;

            var chained = await _db.WpfCustomerProjections.IgnoreQueryFilters()
                .Where(p => p.LicenseId == licenseId && p.MergedIntoId == copy.Id)
                .ToListAsync(ct);
            foreach (var alias in chained)
                alias.MergedIntoId = canonical.Id;

            total = Sum(total, await _merger.RepointReferencesAsync(licenseId, copy.Id, canonical.Id, ct));
        }
        return total;
    }

    private static CustomerIdentityMerger.RepointCounts Sum(
        CustomerIdentityMerger.RepointCounts a, CustomerIdentityMerger.RepointCounts b)
        => new(a.Orders + b.Orders, a.Shipments + b.Shipments, a.Links + b.Links,
            a.BalanceTransactions + b.BalanceTransactions, a.Balances + b.Balances, a.IbanMemories + b.IbanMemories,
            a.PaymentMatches + b.PaymentMatches, a.WaConversations + b.WaConversations, a.Payments + b.Payments);
}
