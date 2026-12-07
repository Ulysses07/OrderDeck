namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Elle eşlemenin IBAN hafızasına etkisi (<see cref="PaymentMatchReconciler.ManualMatchAsync"/>). Karar her durumda
/// yazılır; bu yalnız hareketin karşı IBAN'ının öğrenilip öğrenilmediğini ve nedenini söyler (Banka Eşleştirme sayfasının
/// bildirimi).</summary>
public enum ManualMatchIbanOutcome
{
    /// <summary>Yeni bağ bu müşterinin satırına yazıldı (özetin sayılan bağı yoktu ya da yalnız bu kişideydi: aynı kişinin öbür
    /// satırının bağı çelişki değildir, S3b planı Karar 1); aynı IBAN'ın kararsız satırları yeniden değerlendirildi.</summary>
    Learned,
    /// <summary>Bağ zaten bu müşteriye kayıtlıydı; süresi tazelendi (KVKK K-6). Bağ değişmez: yalnız bağdan önce hesaplanmış
    /// kararsız satırlar yeniden değerlendirildi.</summary>
    Refreshed,
    /// <summary>Hareketin IBAN özeti yok: banka karşı IBAN'ı boş ya da maskeli gönderdi.</summary>
    NoValidIban,
    /// <summary>Özet KVKK Ö-7 kesme anından (22.10.2026) önce çekilmiş: maskeli değerden üretilmiş olabilir, öğretmez.</summary>
    LegacyHash,
    /// <summary>Eşleştiricinin dışladığı hareket (<see cref="PaymentMatcher.IsExcluded"/>): dışlanan işlem kodu (POS tahsilatı vb.;
    /// karşı IBAN genellikle üye iş yeri havuz hesabıdır) ya da TL/TRY dışı para birimi. Müşteri havalesi sayılmaz, IBAN'ı
    /// öğretilmez.</summary>
    Excluded,
    /// <summary>IBAN'ın sayılan bağı başka bir kişide (<see cref="IbanBondPersons"/>; S3b planı Karar 1): gölge ikinci kişiye bağ
    /// öğretmez, bağ ezilmez. Aynı kişinin öbür satırının bağı buraya düşmez (<see cref="Learned"/>).</summary>
    ConflictOtherCustomer,
}

/// <param name="Iban">Hareketin IBAN'ının öğrenilip öğrenilmediği.</param>
/// <param name="Reevaluated">Yeniden değerlendirilen kararsız satır (aynı lisans ve IBAN özeti,
/// <see cref="PaymentMatchReconciler.ReevaluationSince"/> penceresi).</param>
/// <param name="ProposedToCustomer">Bunlardan şimdi bu müşteriye ya da (kişi düzeyi satırda) aynı kişinin öbür kaydına öneri
/// alan.</param>
/// <param name="More">Tetik başına sınıra (<see cref="PaymentMatchReconciler.MaxReevaluationsPerTrigger"/>) takıldı; kalanını
/// telafi taraması (<see cref="BankMatchSweepJob"/>) yapar.</param>
/// <param name="ReevaluationFailed">Karar ve bağ kaydedildi, yeniden değerlendirme düştü; telafi taraması tamamlar.</param>
public sealed record ManualMatchResult(ManualMatchIbanOutcome Iban, int Reevaluated = 0, int ProposedToCustomer = 0, bool More = false,
    bool ReevaluationFailed = false);
