using System;
using System.Collections.Generic;
using System.Linq;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Shared.Sales;

namespace OrderDeck.Core.Sales;

/// <summary>
/// Kümülatif kargo eşik tetikleyici servisi (PR-C).
/// Spec: docs/superpowers/specs/2026-05-12-cumulative-shipping-trigger-design.md
///
/// Shipment yaşam döngüsünü yönetir, Label'ları aktif Shipment'a attach eder,
/// payment onaylanınca threshold check ile vendor'a sunulacak modal context'i
/// hesaplar. Pure business logic — UI dialog gösterimi caller sorumluluğunda
/// (PR-C/2'de WPF integration).
///
/// "AllLabelsPaid" hesabı caller tarafından sağlanır (Payment-Customer
/// linkage runtime'da PaymentMatcher üzerinden yapılıyor, service buna
/// bağımlı olmasın diye dışsallaştırıldı).
/// </summary>
public sealed class ShipmentService
{
    private readonly ShipmentRepository _shipments;
    private readonly LabelRepository _labels;
    private readonly IShippingSettingsProvider _shipping;
    private readonly Func<long> _nowUnix;

    /// <param name="shipping">Eşik ve ücretin kaynağı (spec 2026-10-13 §6.2): mod Off'ta yerel ayar, mod On'da lisans
    /// geneli ayar.</param>
    public ShipmentService(
        ShipmentRepository shipments,
        LabelRepository labels,
        IShippingSettingsProvider shipping,
        Func<long>? nowUnix = null)
    {
        _shipments = shipments;
        _labels = labels;
        _shipping = shipping;
        _nowUnix = nowUnix ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    /// <summary>
    /// Müşterinin açık (Pending veya Held) Shipment'ını döndürür; yoksa yeni
    /// Pending Shipment oluşturup persist eder. Müşteri başına en fazla 1
    /// açık Shipment invariant'ı bu method tarafından korunur — yerel taşıma
    /// (U12) iki dosyayı aynı kişide bırakabilir; o zaman en yenisi seçilir
    /// (<see cref="ShipmentRepository.GetOpenByCustomerForRow"/>), eşik ve karar ise
    /// hepsini tek havuz sayar (<see cref="EvaluateAfterPayment"/>,
    /// <see cref="ApplyDecision"/>).
    /// </summary>
    public Shipment GetOrCreateOpenShipment(string customerId, DbWrite? write = null)
    {
        var existing = _shipments.GetOpenByCustomerForRow(customerId, write);
        if (existing is not null) return existing;

        var fresh = new Shipment(
            Id: Guid.NewGuid().ToString("N"),
            CustomerId: customerId,
            Status: ShipmentStatus.Pending,
            CreatedAt: _nowUnix(),
            HeldAt: null,
            ShippedAt: null,
            CumulativeAmount: 0m);
        _shipments.Insert(fresh, write);
        return fresh;
    }

    /// <summary>
    /// Verilen Label id'lerini Shipment'a bağlar ve CumulativeAmount'u
    /// günceller. Label.IsTentativeBackup veya Label.IsShippingFee olanlar
    /// dahil — caller filtreleme sorumluluğundadır (kümülatif kapsam = açık
    /// Label'ların hepsi, ürün/kargo ayrımı yapılmaz; spec brainstorm kararı).
    /// </summary>
    public Shipment AttachLabels(string shipmentId, IEnumerable<string> labelIds, DbWrite? write = null)
    {
        var ids = labelIds.ToList();
        var shipment = _shipments.GetById(shipmentId, write)
            ?? throw new InvalidOperationException($"Shipment {shipmentId} not found.");

        if (shipment.Status is ShipmentStatus.Shipped)
            throw new InvalidOperationException(
                $"Cannot attach labels to a Shipped Shipment ({shipmentId}).");

        decimal added = 0m;
        foreach (var labelId in ids)
        {
            var label = _labels.GetById(labelId, write)
                ?? throw new InvalidOperationException($"Label {labelId} not found.");
            if (label.ShipmentId == shipmentId) continue; // idempotent
            if (label.ShipmentId is not null)
                throw new InvalidOperationException(
                    $"Label {labelId} already attached to Shipment {label.ShipmentId}.");

            _shipments.AttachLabel(shipmentId, labelId, write);
            added += label.Price;
        }

        if (added == 0m) return shipment;

        var updated = shipment with { CumulativeAmount = shipment.CumulativeAmount + added };
        _shipments.Update(updated, write);
        return updated;
    }

    /// <summary>
    /// Dekontun kargo adımı, yerel yol (mod Off; spec 2026-10-13 §5.3 "Dekont kargo adımı"): müşterinin açık dosyası
    /// bulunur ya da açılır (<see cref="GetOrCreateOpenShipment"/>), henüz bağlanmamış etiketleri bağlanır
    /// (<see cref="AttachLabels"/>), yönerge Hold ya da RecipientPays ise karar uygulanır (eşik sorusu yok — operatör
    /// zaten karar verdi), Normal'de eşik değerlendirilir (<see cref="EvaluateAfterPayment"/>). Dekont ekranının
    /// bugünkü sırası (<c>DekontEkleViewModel</c>'den taşındı); hata çağırana fırlar.
    /// </summary>
    /// <returns>Normal yönergede eşik aşıldıysa eşik çekmecesinin bağlamı; yoksa null.</returns>
    public ShipmentDecisionContext? AttachAfterPayment(string customerId, ShipmentDirective directive)
    {
        AttachAndDecide(customerId, directive, null);
        return ThresholdAfterAttachment(customerId, directive);
    }

    /// <summary>Elle gir'de kip denetimi ve müşteri işareti, bağlama ve yönergeyle aynı yazma
    /// kilidindedir. Hazırlık reddedilirse hiçbir değişiklik kalmaz. <paramref name="onCommitted"/>
    /// işlem kalıcı olunca, ayrı bağlantıdaki eşik okumasından önce çağrılır. Parametresi
    /// bu işlemde en az bir etiket bağlanıp bağlanmadığını gösterir.</summary>
    public bool TryAttachAfterPayment(string customerId, ShipmentDirective directive,
        Func<DbWrite, bool> prepare, out ShipmentDecisionContext? threshold, Action<bool>? onCommitted = null)
    {
        threshold = null;
        using (var write = _shipments.BeginWrite())
        {
            if (!prepare(write)) return false;
            var labelsAttached = AttachAndDecide(customerId, directive, write);
            write.Commit();
            onCommitted?.Invoke(labelsAttached);
        }
        // Eşik okuması kendi bağlantısını açar, bu yüzden işlem tamamlandıktan sonra yapılır.
        threshold = ThresholdAfterAttachment(customerId, directive);
        return true;
    }

    private bool AttachAndDecide(string customerId, ShipmentDirective directive, DbWrite? write)
    {
        // 1) Açık (Pending/Held) Shipment bul veya oluştur
        var shipment = GetOrCreateOpenShipment(customerId, write);

        // 2) Müşterinin henüz Shipment'a bağlanmamış aktif Label'larını attach et
        var unattached = _labels.GetUnattachedByCustomer(customerId, write);
        if (unattached.Count > 0)
        {
            var ids = new List<string>(unattached.Count);
            foreach (var l in unattached) ids.Add(l.Id);
            shipment = AttachLabels(shipment.Id, ids, write);
        }

        // 3) Yönergeyi varsa bağlamanın kendi işleminde uygula.
        if (directive is ShipmentDirective.Hold or ShipmentDirective.RecipientPays)
        {
            var decision = directive == ShipmentDirective.Hold ? ShipmentDecision.Hold : ShipmentDecision.RecipientPays;
            if (write is null) ApplyDecision(shipment.Id, decision);
            else ApplyDecision(shipment.Id, decision, write, out _);
        }
        return unattached.Count > 0;
    }

    private ShipmentDecisionContext? ThresholdAfterAttachment(string customerId, ShipmentDirective directive)
    {
        if (directive != ShipmentDirective.Normal) return null;
        // PR-C/3+: allLabelsPaid hesabı buraya entegre edilecek. Şu an
        // her zaman true varsayılıyor — operatör onaylama akışında tipik
        // davranış (payment gerçekleşti, customer total covered demek).
        var ctx = EvaluateAfterPayment(customerId, allLabelsPaid: true);
        return ctx.ShouldPrompt && ctx.ThresholdReached ? ctx : null;
    }

    /// <summary>
    /// Payment.Confirmed sonrası vendor'a hangi modal gösterilmeli karar
    /// verir. Caller önce müşterinin TÜM Label'larının ödenmiş olduğunu
    /// (<paramref name="allLabelsPaid"/>) tespit etmeli — eğer false ise
    /// modal gösterilmez (sessiz, kargolama tetiklenmez).
    ///
    /// allLabelsPaid=true ise: açık Shipment'a yeni Label'lar zaten attach
    /// edilmiş olmalı (caller AttachLabels çağırdı). Threshold check
    /// yapılır → ThresholdReached field'ı UI hangi modal varyantını
    /// göstermeli belirler.
    ///
    /// <para>U12: yerel taşıma kişide birden çok açık dosya bırakabilir. Eşik kişinin
    /// BÜTÜN açık dosyalarının toplamından hesaplanır ve
    /// <see cref="ShipmentDecisionContext.PooledAmount"/>'ta taşınır (çekmece bu tutarı
    /// gösterir); dönen <c>Shipment</c> kararın verileceği en yeni dosyadır, satırın aynası.
    /// Tek dosyada havuz dosyanın kendi tutarıdır — davranış değişmez.</para>
    /// </summary>
    public ShipmentDecisionContext EvaluateAfterPayment(string customerId, bool allLabelsPaid)
    {
        if (!allLabelsPaid)
            return ShipmentDecisionContext.Silent(customerId);

        var open = _shipments.GetAllOpenByCustomer(customerId);
        if (open.Count == 0)
            return ShipmentDecisionContext.Silent(customerId);
        return EvaluatePool(open[0], open.Sum(s => s.CumulativeAmount));
    }

    /// <summary>
    /// Eşik değerlendirmesi, havuz verilmiş olarak (<see cref="EvaluateAfterPayment"/>'ın kuralı). Mod On'da (spec
    /// 2026-10-13 §7.1) dosyalar sunucunundur ve havuz <c>attach-shipment</c> yanıtından gelir: kişinin bütün
    /// Pending/Held dosyalarının commit sonrası toplamı. Eşik <see cref="IShippingSettingsProvider"/>'dan okunur (§6.2):
    /// mod On'da lisans geneli ayar, mod Off'ta yerel <c>AppSettings.Shipping</c>.
    /// </summary>
    /// <param name="shipment">Kararın verileceği dosya (kişinin en yeni açık dosyası).</param>
    /// <param name="pooled">Eşiğin hesaplandığı tutar.</param>
    public ShipmentDecisionContext EvaluatePool(Shipment shipment, decimal pooled)
    {
        var shipping = _shipping.Current().Settings;
        if (!shipping.IsEnabled)
            return new ShipmentDecisionContext(
                Shipment: shipment,
                AllLabelsPaid: true,
                ThresholdReached: false,
                AmountToThreshold: 0m,
                ShouldPrompt: false,
                PooledAmount: pooled);

        var threshold = shipping.FreeShippingThreshold!.Value;
        var reached = ShippingRules.ReachesThreshold(pooled, threshold);
        var remaining = reached ? 0m : threshold - pooled;

        return new ShipmentDecisionContext(
            Shipment: shipment,
            AllLabelsPaid: true,
            ThresholdReached: reached,
            AmountToThreshold: remaining,
            ShouldPrompt: true,
            PooledAmount: pooled);
    }

    /// <summary>
    /// Vendor'un modal'da verdiği kararı Shipment state machine'ine uygular.
    /// Geçişler spec'te tanımlı; geçersiz transition InvalidOperationException
    /// fırlatır.
    ///
    /// <para>U12: hedef dosya karardan ÖNCE açıksa (Pending/Held) karar kişinin yerel
    /// taşımadan kalan öbür açık dosyalarına da aynen uygulanır (tek havuz —
    /// <see cref="EvaluateAfterPayment"/>): fazla dosya gönder / alıcı öder kararında kapanır
    /// ve durum kendiliğinden düzelir; bekletmede hepsi bekler, sonraki etiketler en yeni
    /// dosyaya gider, eşik yine toplamdan. Aksi hâlde en yeni dosya kapandıktan sonra eski
    /// dosya eski toplamıyla sonraki etiketleri alır ve eşik kararı (ve "kazandın" mesajı)
    /// yanlış olurdu. Zaten kapalı bir dosyaya (alıcı öder) verilen karar havuza dokunmaz.
    /// Hepsi TEK işlemde: yarım uygulanmış karar havuzu bölerdi. Tek dosyada davranış
    /// değişmez.</para>
    /// </summary>
    /// <returns>Kararın uygulandığı dosya — satırın aynası.</returns>
    public Shipment ApplyDecision(string shipmentId, ShipmentDecision decision)
        => ApplyDecision(shipmentId, decision, out _);

    /// <inheritdoc cref="ApplyDecision(string, ShipmentDecision)"/>
    /// <param name="pooledAmount">Kararın kapsadığı dosyaların toplam tutarı ("kazandın"
    /// mesajı bunu söyler); tek dosyada dosyanın kendi tutarı.</param>
    public Shipment ApplyDecision(string shipmentId, ShipmentDecision decision, out decimal pooledAmount)
    {
        using var write = _shipments.BeginWrite();
        var stored = ApplyDecision(shipmentId, decision, write, out pooledAmount);
        write.Commit();
        return stored;
    }

    private Shipment ApplyDecision(string shipmentId, ShipmentDecision decision, DbWrite write, out decimal pooledAmount)
    {
        var shipment = _shipments.GetById(shipmentId, write)
            ?? throw new InvalidOperationException($"Shipment {shipmentId} not found.");

        if (shipment.Status is ShipmentStatus.Shipped)
            throw new InvalidOperationException(
                $"Shipment {shipmentId} is already Shipped (terminal).");

        var now = _nowUnix();
        var updated = Decide(shipment, decision, now);
        _shipments.Update(updated, write);
        pooledAmount = updated.CumulativeAmount;

        if (shipment.Status is ShipmentStatus.Pending or ShipmentStatus.Held)
        {
            var others = _shipments.GetAllOpenByCustomer(shipment.CustomerId, write)
                .Where(s => !string.Equals(s.Id, shipment.Id, StringComparison.Ordinal));
            foreach (var other in others)
            {
                _shipments.Update(Decide(other, decision, now), write);
                pooledAmount += other.CumulativeAmount;
            }
        }

        // Satırın kendisi (Update Revision'ı artırır, SyncedAt'i düşürür) — bellekteki kopya değil.
        return _shipments.GetById(shipmentId, write)!;
    }

    private static Shipment Decide(Shipment shipment, ShipmentDecision decision, long now)
    {
        Shipment updated = decision switch
        {
            ShipmentDecision.ShipNow => shipment with
            {
                Status = ShipmentStatus.Shipped,
                ShippedAt = now
            },
            ShipmentDecision.Hold => shipment with
            {
                Status = ShipmentStatus.Held,
                // HeldAt sadece ilk Held'e geçişte set edilir; idempotent kalsın.
                HeldAt = shipment.HeldAt ?? now
            },
            ShipmentDecision.RecipientPays => shipment with
            {
                Status = ShipmentStatus.RecipientPays
            },
            _ => throw new ArgumentOutOfRangeException(nameof(decision), decision, null)
        };
        return updated;
    }
}

/// <summary>
/// Vendor'a sunulacak modal'ın input'u. ShouldPrompt=false ise modal
/// açılmaz (sessiz akış: müşterinin henüz ödemediği Label'ları var, veya
/// kargo özelliği kapalı). ShouldPrompt=true ise UI ThresholdReached'a
/// göre hangi modal varyantını göstereceğine karar verir.
/// </summary>
/// <param name="Shipment">Kararın verileceği dosya (kişinin en yeni açık dosyası) — satırın aynası.</param>
/// <param name="PooledAmount">U12: eşiğin hesaplandığı tutar — kişinin bütün açık dosyalarının
/// toplamı (yerel taşımadan kalan fazla dosya dahil); tek dosyada dosyanın kendi tutarı.
/// Çekmece bunu gösterir. Sessiz bağlamda 0.</param>
public sealed record ShipmentDecisionContext(
    Shipment? Shipment,
    bool AllLabelsPaid,
    bool ThresholdReached,
    decimal AmountToThreshold,
    bool ShouldPrompt,
    decimal PooledAmount = 0m)
{
    public static ShipmentDecisionContext Silent(string _customerId) =>
        new(Shipment: null, AllLabelsPaid: false, ThresholdReached: false,
            AmountToThreshold: 0m, ShouldPrompt: false);
}

/// <summary>
/// Modal'da vendor'un seçtiği karar. UI sadece ilgili butonları gösterir
/// (ThresholdReached=true → ShipNow + Hold; false → Hold + RecipientPays + ShipNow).
/// </summary>
public enum ShipmentDecision
{
    /// <summary>"Evet, kargolansın" — Shipment kapanır, Label'lar kargoya gider.</summary>
    ShipNow,
    /// <summary>"Beklemeye al" — kümülatif eşik aşılması beklenir.</summary>
    Hold,
    /// <summary>"Alıcı ödemeli" — sticky; etiketler kırmızı yazılı basılır.</summary>
    RecipientPays
}
