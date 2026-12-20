using System.ComponentModel.DataAnnotations;

namespace OrderDeck.LicenseServer.Domain;

public sealed class License
{
    public Guid Id { get; set; }
    public string LicenseKey { get; set; } = "";
    public Guid CustomerId { get; set; }
    public Customer Customer { get; set; } = null!;
    public string SkuCode { get; set; } = "";
    public Sku Sku { get; set; } = null!;
    public int ActivationSlots { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokeReason { get; set; }

    /// <summary>Bumped by ActivationManager on every activation lifecycle change so the
    /// adjacent RowVersion fires a concurrency conflict if two slot-claims race.</summary>
    public DateTimeOffset? LastActivationAt { get; set; }

    /// <summary>SQL Server rowversion — EF treats it as a concurrency token; UPDATE
    /// without matching version throws DbUpdateConcurrencyException.</summary>
    [Timestamp]
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<Activation> Activations { get; } = new List<Activation>();

    // Müşteri (shopper) app entegrasyonu — Faz 0a, 2026-05-20.
    // ShopperCode: yayıncının müşterilerine paylaştığı davet kodu (lowercase
    // case-insensitive unique). Düzenleme 7 gün cooldown'a tabi (Faz 0b'de).
    // PaymentIban / PaymentAccountHolder: WPF Settings sync sonucu — dekont
    // fraud kontrolünde RecipientIban karşılaştırması için.
    // ShopperAppEnabled: feature flag — public rollout başlamadan kapalı kalır.
    public string? ShopperCode { get; set; }
    public DateTimeOffset? ShopperCodeUpdatedAt { get; set; }
    public string? PaymentIban { get; set; }
    public string? PaymentAccountHolder { get; set; }
    public bool ShopperAppEnabled { get; set; }

    // Yayın ve etiket senkronu (spec 2026-10-13 §2, §3.1). Kolon DEFAULT 0:
    // S1 öncesi imaj bu kolonu tanımaz, açtığı lisans Off doğar.

    /// <summary>Satış senkronu kipi. Yalnız CLI değiştirir (§4.10).</summary>
    public SalesSyncMode SalesSyncMode { get; set; }
    public DateTimeOffset? SalesSyncModeChangedAt { get; set; }

    /// <summary>
    /// Ortak bakiye havuz kipi bayrağı (spec 2026-10-11 §3.1, §7.2): doluysa lisans havuz kipindedir. S1'de hiçbir
    /// kod okumaz ve yazmaz; S2 okur, yalnız <c>person-balance enable|disable</c> CLI'si yazar.
    /// </summary>
    public DateTimeOffset? PersonBalancePoolSince { get; set; }

    // Banka havalesi onayı (spec 2026-10-10 §2.7): üç alanı da yalnız `bank-questions` CLI'ı yazar. İki bayrak DEFAULT 0,
    // Since boş: S2a öncesi imaj bu kolonları tanımaz, açtığı lisans kapalı doğar.

    /// <summary>Havale soruları açık mı. Yalnız <c>bank-questions</c> CLI'ı yazar (spec §2.7).</summary>
    public bool BankQuestionsEnabled { get; set; }

    /// <summary>Otomatik onay açık mı; yalnız sorular açıkken etkili. Yalnız <c>bank-questions</c> CLI'ı yazar
    /// (spec §2.7; komutu S6).</summary>
    public bool BankAutoApproveEnabled { get; set; }

    /// <summary>Soruların İLK açılış anı: bundan eski hareketler gölgede kalır. Kapatıp açmak sıfırlamaz. Yalnız
    /// <c>bank-questions</c> CLI'ı yazar (spec §2.7).</summary>
    public DateTimeOffset? BankQuestionsSince { get; set; }

    /// <summary>
    /// Eleman bölüm kutucuklarının bu lisansta açıldığı an: sahibin davette veya düzenlemede ilk geçerli
    /// seçimi kaydettiği zaman. Doluysa lisansın bütün elemanları güncel panel ister. Göç maskeyi taşır ama bu
    /// alanı boş bırakır; bir kez dolunca değişmez.
    /// </summary>
    public DateTimeOffset? OperatorSectionsEnabledAt { get; set; }

    /// <summary>
    /// Yayın dışı satışın ("Ürün ekle") bu lisansta açıldığı an. Boşken satış komutu 409
    /// <c>off-broadcast-not-ready</c> alır; toplu iptal bu damgaya bakmaz. Yalnız
    /// <c>sales-sync off-broadcast enable</c> CLI'ı yazar; göç boş bırakır.
    /// </summary>
    public DateTimeOffset? OffBroadcastSalesEnabledAt { get; set; }

    /// <summary>
    /// İade, değişim ve iptalde stok kuralının bu lisansta açıldığı an (iade planı 2026-12-16 G10). Boşken mevcut iptal
    /// kuralı sürer ve iade paketi yazılmaz. Yalnız lisansın bütün etkin masaüstlerinin sürümü doğrulandıktan sonra
    /// etkinleştirme komutu (G38) yazar; göç boş bırakır.
    /// </summary>
    public DateTimeOffset? StockCancellationEnabledAt { get; set; }

    // Protokolsüz satış isteği izi bu satırda DEĞİL, SalesLegacyTrace'te:
    // her UPDATE RowVersion'ı ilerletir ve izlenen License'ı kaydeden yollar
    // (payment-account, shopper-code) o çakışmayı yakalamıyor.
}
