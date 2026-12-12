using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>`OrderDeck:Bank` bölümü. <see cref="HashKey"/> .env'den gelir (Bitwarden'da yedek);
/// IBAN özetleri bu anahtarla HMAC'lenir — anahtar değişirse eski özetler eşleşmez. VKN/TCKN özetlenmez (KVKK Ö-2).</summary>
public sealed class BankOptions
{
    public string HashKey { get; set; } = "";

    /// <summary>Eşleştirme dışı bırakılan işlem kodları (POS tahsilatı vb.). Varsayılan: CCP (QNB demo).
    /// <para>Yapılandırma bu listeye EKLER: .NET binder dizi varsayılanının üstüne yazmaz, sonuna ekler — varsayılan CCP
    /// yapılandırmayla çıkarılamaz (bilinçli). Bu yüzden appsettings.json'da liste YOK (orada CCP yazmak [CCP, CCP]
    /// üretirdi). Kod eklemek için ortam değişkeni, sıfırdan numaralı: <c>OrderDeck__Bank__ExcludedTransactionCodes__0=POS</c>
    /// → [CCP, POS] (prod'da docker-compose'un <c>environment</c> bölümüne de eklenmeli).</para></summary>
    public string[] ExcludedTransactionCodes { get; set; } = ["CCP"];

    // Saklama tablosu (KVKK K-6, Ö-14, not karar 5; süreler öneri, avukat onaylamalı) — BankDataRetentionJob. Hareketin
    // süreleri İŞLEM tarihinden işler; IBAN durumu (IbanStateRetentionMonths) son havaleden, karar olayı
    // (DecisionEventRetentionMonths) yazılışından. Değiştirirsen ya da süre eklersen gizlilik politikasının Bölüm 5'ini (iki
    // kopya) de değiştir: bu iki süre (S4) henüz metinde yok.

    /// <summary>Ham kayıt (beyaz listeli, <see cref="BankRawJsonRedactor"/>): 30 gün.</summary>
    public int RawJsonRetentionDays { get; set; } = 30;

    /// <summary>Bir müşteriyle eşleşmeyen havalenin açıklaması ve gönderen adı (eşleştirmenin gerekçe metniyle): 30 gün.</summary>
    public int UnmatchedDescriptionRetentionDays { get; set; } = 30;

    /// <summary>Hareketin tamamı, eşleştirme satırı ve gap (gap oluşturmadan): 180 gün.</summary>
    public int TransactionRetentionDays { get; set; } = 180;

    /// <summary>IBAN–müşteri bağı, son doğrulanmış havaleden (<c>CustomerIbanMemory.LastConfirmedAt</c>): 12 ay.</summary>
    public int IbanMemoryRetentionMonths { get; set; } = 12;

    /// <summary>IBAN durumu (<c>BankIbanState</c>), son havaleden (<c>LastTransferAt</c>): 12 ay (spec 2026-10-10 §2.5). Ölçüt
    /// son <i>doğrulanmış</i> havale değil, son havale: <see cref="IbanMemoryRetentionMonths"/> kullanılmaz. Harekete bağlı
    /// değil, çekim alt sınırı uygulanmaz. O IBAN'ın müşteri bağı (<c>CustomerIbanMemory</c>) lisansta yaşıyorsa satır kalır,
    /// bağla birlikte gider (S4 planı Karar 13).</summary>
    public int IbanStateRetentionMonths { get; set; } = 12;

    /// <summary>Karar olayı (<c>BankDecisionEvent</c>), yazılışından (<c>CreatedAt</c>): 24 ay (spec §2.6, §12; öneri,
    /// avukat).</summary>
    public int DecisionEventRetentionMonths { get; set; } = 24;

    /// <summary>Geç muhasebeleşen hareket çekildikten en az bu kadar gün kalır (eşleştirme ve dekont bağdaştırması yetişsin):
    /// her süre fiilen <c>max(işlem tarihi + süre, çekim + bu)</c>.</summary>
    public int MinDaysAfterFetch { get; set; } = 7;

    // Havale onayı (spec 2026-10-10 §2.1, §7). Okuyanı S3a ve S3c; S2a'da okunmaz. Açılışta doğrulanmaz (ValidateOnStart
    // yok): banka ayarı lisans sunucusunu düşürmesin. 0 ve eksi güvenli yöndedir. Prod'da docker-compose'un environment
    // bölümünden gelir; varsayılan orada SAYI olmalı (int binder'ı boş dizeyi ayrıştıramaz, bu sınıf açılışta okunur).

    /// <summary>Ödeme isteğinin ömrü, gün: süre istek anı + bu, sorgu anında türetilir; süresi geçen beklenti yalnız
    /// otomatik onaydan ve fazla hesabından düşer (spec §2.1). 0 ya da eksi: her beklentinin süresi geçmiştir, otomatik
    /// onay olmaz.</summary>
    public int ExpectationTtlDays { get; set; } = 14;

    /// <summary>Banka verisinin bayat sayıldığı eşik, dakika: son banka verisi bundan eskiyse "Banka verisi X'ten beri
    /// gelmiyor" şeridi çıkar (spec §7). Dakika cinsinden, çünkü TimeSpan bağlaması <c>=2</c>'yi 2 gün okur. 0 ya da
    /// eksi: şerit hep görünür.</summary>
    public int StaleFeedAfterMinutes { get; set; } = 120;

    /// <summary><see cref="StaleFeedAfterMinutes"/> süre olarak.</summary>
    public TimeSpan StaleFeedAfter => TimeSpan.FromMinutes(StaleFeedAfterMinutes);

    /// <summary>
    /// B-W1'in (kargo kararı kartını ve "Elle gir"in seçim listesini taşıyan ilk WPF sürümü) numarası — spec 2026-10-10
    /// §4.6.7, §2.7 (S3d planı Karar 3-4). Havale soruları bir kez açılmış lisansta (<c>BankQuestionsSince</c> dolu)
    /// <c>attach-shipment</c>, User-Agent sürümü bundan eski ya da okunamayan istemciye 409 <c>client-update-required</c>
    /// döner: eski WPF mod On'da "Elle gir"de bütün bağsızları gönderir. Boş ya da ayrıştırılamayan değer de kapıyı kapatır
    /// (kapalı-hata) ve <c>bank-questions enable --apply</c>'ı reddettirir (üçüncü koşul). Metin: compose'daki boş varsayılan
    /// güvenlidir. Prod'da compose ortamından (<c>OrderDeck__Bank__MinClientVersion</c>).
    /// </summary>
    public string? MinClientVersion { get; set; }

    /// <summary>Alt sınırın ayrıştırılmış hâli; boş ya da ayrıştırılamıyorsa null (kapı kapalı).</summary>
    public ClientVersion? ParseMinClientVersion() => ClientVersion.Parse(MinClientVersion);
}
