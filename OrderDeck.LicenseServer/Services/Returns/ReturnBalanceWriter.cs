using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// İade paketinin alacağını müşterinin mevcut bakiyesine ekler (iade planı 2026-12-16 G24, tasarım §3.3). Yalnız
/// <see cref="ReturnPricing.Calculate"/>'in alacağı yazılır; para gönderimi, düşüm ve bakiye kartı bugünkü gibi kalır.
///
/// <para><b>Biçim kartınkiyle aynı.</b> Pozitif alacak asıl müşterinin satırına tek <see cref="CustomerBalanceTransaction"/>
/// olarak yazılır; <c>Amount</c>, <c>OriginalAmount</c>, <c>ShippingDeducted</c>, <c>Kind</c> ve
/// <c>CreatedByCustomerId</c> panelin <c>refund-net</c> ve <c>refund-full</c> uçlarının yazdığıyla aynıdır (hata bizdeyse
/// tam iade, kesinti boş). Hareket <see cref="ReturnBatch.CreditTransactionId"/> ile pakete bağlanır. Alacak 0 ise hareket
/// ve yeni bakiye satırı yoktur. Gruptaki öbür üyelerin satırlarına havuz kipinde de yazılmaz: artı hareket kipe bakmaz.</para>
///
/// <para><b>Kaydetmez.</b> Yalnız izleyiciye yazar; paketin tek SQL işlemi (G28) siparişler, stok, notlar ve mesajla
/// birlikte kaydeder ya da hepsini geri alır. Kart yazıcısının "yeniden yükle, deltayı yeniden uygula" denemesi burada
/// yoktur: dış işlemde yeniden denemek önceki yazımları sessizce geri alırdı. Dönen toplamın bayatlığını dış işlem şu üç
/// yoldan görür ve bütün paketi geri alır: alacak var olan satıra yazıldıysa asıl müşterinin satırına araya giren yazım
/// <c>UpdatedAt</c> jetonunda, satır yokken eşzamanlı açılan satır tekil indekste
/// (<see cref="PersonBalance.IsDuplicateBalanceRow"/>), havuz kipinde iki okuma arasında değişen üyelik burada
/// <see cref="DbUpdateConcurrencyException"/> ile. Satır izlendikten sonra asıl müşterinin grubu değişirse grup kancası
/// onun jetonuna dokunur, kayıt yine jetonda çakışır; bu koruma yalnız asıl müşterinin satırı varken ve alacak ona
/// yazılırken geçerlidir.</para>
///
/// <para>ReturnService yazımdan sonra, kesinleştirmeden önce kartın son halini kilitli okuyarak
/// üyeliği ve tutarı doğrular. Öbür üyelere veya jetonlarına yazmak gerekmez.</para>
/// </summary>
public sealed class ReturnBalanceWriter(LicenseDbContext db, PersonBalance person)
{
    /// <summary>Hata bizde: tam tutar (kartta "Hatalı ürün iadesi").</summary>
    public const string KindRefundFull = "refund-full";

    /// <summary>Hata müşteride: tutar − dönüş ücreti (kartta "Müşteri iadesi (kargo düşülmüş)").</summary>
    public const string KindRefundNet = "refund-net";

    /// <summary>
    /// Paketin alacağını hazırlar ve kayıt anındaki kart toplamını döner (bu paketin alacağı dahil): satır kipinde asıl
    /// müşterinin satırı, havuz kipinde kişinin bütün üyelerinin işaretli toplamı (silinmiş ve eksi üyeler dahil),
    /// panelin bakiye kartının gösterdiği gibi. Toplam aynı işlemde paket mesajına (<see cref="ReturnMessage.Build"/>)
    /// verilir. Paket başına bir kez çağrılır.
    /// </summary>
    /// <param name="batch">Kaydedilecek paket: lisans, asıl müşteri (<see cref="ReturnBatch.WpfCustomerId"/>, kopya
    /// değil), hata yanıtı ve kayıt anı okunur; pozitif alacakta <see cref="ReturnBatch.CreditTransactionId"/>
    /// doldurulur.</param>
    /// <param name="createdByCustomerId">Lisansın sahibi (yayıncı); kartın iade uçlarındaki gibi harekete yazılır.</param>
    /// <param name="totals">Paketin <see cref="ReturnPricing.Calculate"/> sonucu.</param>
    /// <exception cref="InvalidReturnException"><see cref="ReturnPricing.CodeInvalidAmount"/>: alacak satırın bakiyesini
    /// <c>decimal(18,2)</c> sınırının dışına taşırırdı; hiçbir şey hazırlanmadı, çağıran işlemi geri alır.</exception>
    /// <exception cref="DbUpdateConcurrencyException">Havuz kipinde kişinin üyeliği iki okuma arasında değişti; hiçbir
    /// şey hazırlanmadı, paket baştan kurulmalı.</exception>
    public async Task<decimal> StageAsync(
        ReturnBatch batch, Guid createdByCustomerId, ReturnTotals totals, CancellationToken ct) =>
        (await StageCardAsync(batch, createdByCustomerId, totals, ct)).Amount;

    internal sealed record Card(decimal Amount, PersonBalance.Person? Pool);

    internal async Task<Card> StageCardAsync(
        ReturnBatch batch, Guid createdByCustomerId, ReturnTotals totals, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(totals);
        if (db.Database.IsRelational() && db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("İade alacağı yalnız paketin açık SQL işleminde hazırlanır.");
        if (batch.CreditTransactionId is not null)
            throw new InvalidOperationException("Paketin alacak hareketi zaten hazırlandı; alacak paket başına bir kez yazılır.");
        if (batch.CreatedAt == default)
            throw new ArgumentException("Paketin kayıt anı boş.", nameof(batch));
        if (!PaymentRequestRules.IsMoney(totals.Original)
            || !PaymentRequestRules.IsMoney(totals.ReturnFee)
            || !PaymentRequestRules.IsMoney(totals.Credit)
            || totals.Credit != totals.Original - totals.ReturnFee
            || (batch.OurFault && totals.ReturnFee != 0m))
            throw new ArgumentException("Toplamlar paketin ReturnPricing.Calculate sonucu değil.", nameof(totals));

        var licenseId = batch.LicenseId;
        var customerId = batch.WpfCustomerId;

        // Kip lisans başına, her istekte okunur (ortak bakiye spec 2026-10-11 §4.0).
        var pool = await person.IsPoolModeAsync(licenseId, ct);
        var before = pool ? await person.MembersAsync(licenseId, customerId, ct) : null;
        // İki üye önce kendi satırına yazıp sonra birbirinin satırını kilitli okursa
        // kilitlenebilir. Havuzdaki iadeleri ilk bakiye yazımından önce sırala.
        if (before?.GroupId is { } group && PersonMembership.IsGrouped(group))
        {
            var resource = $"return-pool:{licenseId:N}:{Convert.ToHexString(PaymentPersonKey.Hash(group))}";
            try
            {
                await SalesCommandLock.AcquireAsync(db, resource, SalesCommandLock.DefaultTimeout, ct);
            }
            catch (SalesCommandRejection e) when (e.Code == SalesCommandRejection.CodeStale)
            {
                throw new DbUpdateConcurrencyException("Havuzdaki diğer iade henüz tamamlanmadı.", e);
            }
        }

        // Asıl müşterinin satırı izlenir: yazılırsa UPDATE'i UpdatedAt jetonuyla korunur. AsTracking: bağlamın varsayılanı
        // ne olursa olsun.
        var row = await db.CustomerBalances.AsTracking()
            .FirstOrDefaultAsync(b => b.LicenseId == licenseId && b.WpfCustomerId == customerId, ct);
        var current = row?.Balance ?? 0m;

        // Havuz kipi: öbür üyelerin bakiyeleri üyeliğin ikinci okumasından (satır izlendikten SONRA). İlk okumadan beri
        // değiştiyse toplam hiçbir sıralı yürütmenin sonucu değildir.
        var others = 0m;
        if (before is not null)
        {
            var after = await person.MembersAsync(licenseId, customerId, ct);
            if (MembershipChanged(before, after))
                throw new DbUpdateConcurrencyException(
                    "İade alacağı hazırlanırken müşterinin kişi üyeliği değişti; paket baştan kurulmalı.");
            others = after.Members.Where(m => m.WpfCustomerId != customerId).Sum(m => m.Balance);
        }

        if (totals.Credit > 0m)
        {
            if (current + totals.Credit > PaymentRequestRules.MaxAmount)
                throw new InvalidReturnException(ReturnPricing.CodeInvalidAmount);

            var credit = new CustomerBalanceTransaction
            {
                Id = Guid.NewGuid(),
                LicenseId = licenseId,
                WpfCustomerId = customerId,
                Amount = totals.Credit,
                Kind = batch.OurFault ? KindRefundFull : KindRefundNet,
                OriginalAmount = totals.Original,
                ShippingDeducted = batch.OurFault ? null : totals.ReturnFee,
                CreatedByCustomerId = createdByCustomerId,
                CreatedAt = batch.CreatedAt,
            };
            db.CustomerBalanceTransactions.Add(credit);

            if (row is null)
                // Eşzamanlı ilk yazım tekil (LicenseId, WpfCustomerId) indeksine takılır; dış işlem geri alınır.
                db.CustomerBalances.Add(new CustomerBalance
                {
                    Id = Guid.NewGuid(),
                    LicenseId = licenseId,
                    WpfCustomerId = customerId,
                    Balance = totals.Credit,
                    UpdatedAt = batch.CreatedAt,
                });
            else
            {
                // Jetonun yeni değerini kayıtta StampCustomerBalanceVersions verir; WHERE özgün değerle karşılaştırır.
                row.Balance += totals.Credit;
                row.UpdatedAt = batch.CreatedAt;
            }

            batch.CreditTransactionId = credit.Id;
        }

        return new Card(current + totals.Credit + others, before);
    }

    internal async Task VerifyAsync(ReturnBatch batch, Card expected, CancellationToken ct)
    {
        var id = batch.WpfCustomerId;
        var license = batch.LicenseId;
        var pool = await db.Licenses.WithRepeatableRead().AsNoTracking()
            .Where(l => l.Id == license).Select(l => l.PersonBalancePoolSince != null).SingleAsync(ct);
        if (pool != (expected.Pool is not null)) throw new DbUpdateConcurrencyException();

        if (expected.Pool is { } before)
        {
            var after = await person.MembersAsync(license, id, ct, hold: true);
            if (MembershipChanged(before, after) || after.Members.Sum(m => m.Balance) != expected.Amount)
                throw new DbUpdateConcurrencyException();
        }
        else if (batch.Credit == 0m && batch.TemplateName == ReturnMessage.ExchangeTemplate)
        {
            // Sıfır alacakta UPDATE jetonu yok. Henüz açılmamış kartın aralığını da koru.
            var current = await db.CustomerBalances.WithHoldLock().AsNoTracking()
                .Where(b => b.LicenseId == license && b.WpfCustomerId == id)
                .Select(b => (decimal?)b.Balance).SingleOrDefaultAsync(ct) ?? 0m;
            if (current != expected.Amount) throw new DbUpdateConcurrencyException();
        }
    }

    /// <summary>
    /// Üyeliğin iki okuması farklı mı: asıl kaydın numarası (ordinal) ya da <c>(WpfCustomerId, Purged)</c> kümesi
    /// (<c>PersonBalance.DrawAsync</c>'in ölçütü).
    /// </summary>
    private static bool MembershipChanged(PersonBalance.Person before, PersonBalance.Person after) =>
        !string.Equals(before.GroupId, after.GroupId, StringComparison.Ordinal)
        || !before.Members.Select(m => (m.WpfCustomerId, m.Purged)).ToHashSet()
            .SetEquals(after.Members.Select(m => (m.WpfCustomerId, m.Purged)));
}
