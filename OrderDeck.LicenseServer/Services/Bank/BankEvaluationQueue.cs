using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// "Değerlendirilmeyi bekleyen" hareketler (banka havalesi spec'i 2026-10-10 §3; S3a planı Görev 10): <c>enabled</c> lisansın
/// (<see cref="BankQuestionGate.EnabledLicenses"/>) <c>BankQuestionsSince</c>'ten yeni, gelen, tutarı sıfır olmayan, çekimi
/// <see cref="BankMatchSweepJob.FetchGrace"/>'ten eski (sink'in sırasında değil) ve satırı olmayan ya da satırı karar katmanına
/// girmemiş (<see cref="PaymentMatchDecision.None"/>) hareketleri. <see cref="BankMatchSweepJob.LookbackDays"/> uygulanmaz: uzun
/// kapalı kalmış bayrağın gölgede yazılmış satırları da (bayrağı kapatıp açmak <c>Since</c>'i sıfırlamaz) ve düşen ya da
/// vazgeçilen değerlendirmenin satırsız hareketi de boşalsın. Birleştirilebilir sorgudur, sıralanmamıştır: taramanın 1b'si en
/// eskiden başlayıp koşu başına <see cref="BankMatchSweepJob.MaxPerRun"/> alır, sayaç (<c>stuckCount</c>) sayar.
/// </summary>
public static class BankEvaluationQueue
{
    /// <summary>Bekleyen hareketler (sınıf özeti); anahtar geçersizse boş.</summary>
    public static IQueryable<BankTransaction> Pending(LicenseDbContext db, BankOptions bank, DateTimeOffset now)
    {
        var settled = now - BankMatchSweepJob.FetchGrace;
        // Lisans tekildir: birleşim hareketi çoğaltmaz; sorgu (LicenseId, Direction, OccurredAt) indeksinde lisans başına arar.
        return from t in db.BankTransactions
               join l in BankQuestionGate.EnabledLicenses(db, bank) on t.LicenseId equals l.Id
               where l.BankQuestionsSince != null && t.OccurredAt >= l.BankQuestionsSince
                     && t.Direction == BankTransactionDirection.Incoming && t.Amount != 0 && t.FetchedAt < settled
                     && !db.PaymentMatches.Any(m => m.BankTransactionId == t.Id && m.Decision != PaymentMatchDecision.None)
               select t;
    }
}
