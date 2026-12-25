using System;
using System.Collections.Generic;
using System.Linq;
using OrderDeck.Core.Customers;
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
    private readonly CustomerRepository _customers;
    private readonly IShippingSettingsProvider _shipping;
    private readonly Func<long> _nowUnix;

    /// <param name="shipping">Eşik ve ücretin kaynağı (spec 2026-10-13 §6.2): mod Off'ta yerel ayar, mod On'da lisans
    /// geneli ayar.</param>
    /// <param name="customers">Kişinin üyeleri (spec 2026-12-21 §7.1): bağlama, havuz ve karar kişinin eylem üyeleriyle
    /// (<see cref="PersonSet.Action"/>) çalışır.</param>
    public ShipmentService(
        ShipmentRepository shipments,
        LabelRepository labels,
        CustomerRepository customers,
        IShippingSettingsProvider shipping,
        Func<long>? nowUnix = null)
    {
        _shipments = shipments;
        _labels = labels;
        _customers = customers;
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
    /// Dekontun kargo adımı, yerel yol (mod Off; spec 2026-10-13 §5.3 "Dekont kargo adımı"), kişi kapsamında (spec
    /// 2026-12-21 §7.1): kişinin eylem üyelerinin bağlanmamış etiketleri her biri kendi satırının açık dosyasına bağlanır
    /// (<see cref="GetOrCreateOpenShipment"/>, <see cref="AttachLabels"/>), yönerge Hold ya da RecipientPays ise karar
    /// kişinin havuzuna uygulanır (eşik sorusu yok — operatör zaten karar verdi), Normal'de eşik değerlendirilir
    /// (<see cref="EvaluateAfterPayment"/>). Bağlama ve yönerge tek işlemdedir; hata çağırana fırlar.
    /// </summary>
    /// <returns>Normal yönergede eşik aşıldıysa eşik çekmecesinin bağlamı; yoksa null.</returns>
    public ShipmentDecisionContext? AttachAfterPayment(string customerId, ShipmentDirective directive)
    {
        using (var write = _shipments.BeginWrite())
        {
            AttachAndDecide(customerId, directive, write);
            write.Commit();
        }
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

    /// <summary>Kişi kapsamında bağlama ve yönerge (spec 2026-12-21 §7.1). Üyelik ve etiket okuması
    /// <paramref name="write"/>'ın işlemindedir.</summary>
    private bool AttachAndDecide(string customerId, ShipmentDirective directive, DbWrite write)
    {
        var person = _customers.GetPerson(customerId, write);

        // 1) Kişinin eylem üyelerinin bağsız etiketleri (A3: gruplu kişide silinmiş üyeninkiler dahil). Her etiket kendi
        //    satırının açık dosyasına bağlanır; dosya yalnız bağlanacak etiketi olan üyeye açılır (boş dosya kuralı).
        var unattached = _labels.GetUnattachedByPerson(person, PersonSet.Action, write);
        foreach (var member in unattached.GroupBy(l => l.CustomerId, StringComparer.Ordinal))
        {
            var memberShipment = GetOrCreateOpenShipment(member.Key, write);
            AttachLabels(memberShipment.Id, member.Select(l => l.Id), write);
        }

        // 2) Tek istisna (mod Off, bugünkü davranış): kişide hiç etiket ve açık dosya yoksa açılan satırın dosyası açılır.
        if (unattached.Count == 0 && _shipments.GetAllOpenByPerson(person, write).Count == 0)
            GetOrCreateOpenShipment(person.LeasedId, write);

        // 3) Yönergeyi varsa bağlamanın kendi işleminde uygula: açılan satırın açık dosyasına, o yoksa kişinin en yeni
        //    açık dosyasına; karar kişinin bütün açık dosyalarına gider (ApplyDecision).
        if (directive is ShipmentDirective.Hold or ShipmentDirective.RecipientPays)
        {
            var decision = directive == ShipmentDirective.Hold ? ShipmentDecision.Hold : ShipmentDecision.RecipientPays;
            var target = DirectiveTarget(person, _shipments.GetAllOpenByPerson(person, write));
            if (target is not null) ApplyDecision(target.Id, decision, write, out _);
        }
        return unattached.Count > 0;
    }

    /// <summary>Yönergenin ve eşik bağlamının dosyası: açılan satırın en yeni açık dosyası, yoksa kişinin en yeni açık
    /// dosyası (<paramref name="open"/> en yenisi başta).</summary>
    private static Shipment? DirectiveTarget(PaymentPerson person, IReadOnlyList<Shipment> open)
        => open.FirstOrDefault(s => string.Equals(s.CustomerId, person.LeasedId, StringComparison.Ordinal))
           ?? open.FirstOrDefault();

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
    /// <para>U12 ve kişi kapsamı (spec 2026-12-21 §7.1): eşik kişinin eylem üyelerinin
    /// BÜTÜN açık dosyalarının toplamından hesaplanır ve
    /// <see cref="ShipmentDecisionContext.PooledAmount"/>'ta taşınır (çekmece bu tutarı
    /// gösterir); dönen <c>Shipment</c> açılan satırın en yeni açık dosyası, o yoksa kişinin en
    /// yeni açık dosyasıdır (satırın aynası). <see cref="ShipmentDecisionContext.Accounts"/> havuzun
    /// hesap dökümüdür. Tek dosyada havuz dosyanın kendi tutarıdır — davranış değişmez.</para>
    /// </summary>
    public ShipmentDecisionContext EvaluateAfterPayment(string customerId, bool allLabelsPaid)
    {
        if (!allLabelsPaid)
            return ShipmentDecisionContext.Silent(customerId);

        var person = _customers.GetPerson(customerId);
        var open = _shipments.GetAllOpenByPerson(person);
        if (open.Count == 0)
            return ShipmentDecisionContext.Silent(customerId);
        return EvaluatePool(DirectiveTarget(person, open)!, open.Sum(s => s.CumulativeAmount),
            open.Select(s => s.Id).ToList());
    }

    /// <summary>
    /// Havuz dosyalarının hesap dökümü (spec 2026-12-21 §9.2): dosyalardaki etkin etiketler (iptal ve kargo ücreti
    /// hariç) müşteriye göre toplanır, etiket sayısına göre azalan (eşitlikte müşteri Id'si, ordinal). Etiketi 0 olan
    /// hesap dönmez; tek hesapta da döner, gösterim kararı ekranındır.
    /// </summary>
    public IReadOnlyList<PoolAccount> PoolAccounts(IReadOnlyCollection<string> shipmentIds)
        => Merge(CountFiles(shipmentIds));

    /// <summary>
    /// Dekont Ekle çekmecesinin önizlemesi (spec 2026-12-21 §9.2): kişinin eylem üyelerinin bağsız etiketleri (kargo
    /// ücreti hariç) ∪ açık dosyalarındaki etkin etiketler, hesaba göre (<see cref="PoolAccounts"/> ile aynı sıra ve
    /// süzgeç). Salt okuma: dosya açmaz, bağlamaz. Silinmiş üyenin ad alanları okunmaz.
    /// </summary>
    public IReadOnlyList<PoolAccount> PreviewAccounts(string customerId)
    {
        var person = _customers.GetPerson(customerId);
        var files = CountFiles(_shipments.GetAllOpenByPerson(person).Select(s => s.Id).ToList());
        var unattached = _labels.GetUnattachedByPerson(person, PersonSet.Action)
            .Where(l => !l.IsShippingFee)
            .GroupBy(l => l.CustomerId, StringComparer.Ordinal)
            .Select(g => AccountOf(person, g.Key, g.Count()));
        return Merge(files.Concat(unattached));
    }

    private IEnumerable<PoolAccount> CountFiles(IReadOnlyCollection<string> shipmentIds)
        => _labels.CountActiveByShipmentAndCustomer(shipmentIds)
            .Select(c => new PoolAccount(c.CustomerId, c.Platform, c.Username, c.DisplayName, c.FullName, c.Purged,
                c.LabelCount, c.Purged ? null : AddressKey.Of(c.Address, c.District, c.City)));

    /// <summary>Bağsız etiketlerin hesabı: <see cref="LabelRepository.CountActiveByShipmentAndCustomer"/> ile aynı alanlar
    /// (silinmişte yalnız platform; müşteri satırı yerelde yoksa hepsi boş).</summary>
    private PoolAccount AccountOf(PaymentPerson person, string customerId, int labelCount)
    {
        var member = person.Members.FirstOrDefault(m => string.Equals(m.Id, customerId, StringComparison.Ordinal));
        if (member is { Purged: true })
            return new PoolAccount(customerId, member.Platform, null, null, null, Purged: true, labelCount);
        var customer = _customers.GetById(customerId);
        return customer is null
            ? new PoolAccount(customerId, null, null, null, null, Purged: false, labelCount)
            : new PoolAccount(customerId, customer.Platform, customer.Username, customer.DisplayName, customer.FullName,
                Purged: false, labelCount, AddressKey.Of(customer.Address, customer.District, customer.City));
    }

    private static IReadOnlyList<PoolAccount> Merge(IEnumerable<PoolAccount> parts)
        => parts
            .GroupBy(a => a.CustomerId, StringComparer.Ordinal)
            .Select(g => g.First() with { LabelCount = g.Sum(a => a.LabelCount) })
            .Where(a => a.LabelCount > 0)
            .OrderByDescending(a => a.LabelCount)
            .ThenBy(a => a.CustomerId, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Eşik değerlendirmesi, havuz verilmiş olarak (<see cref="EvaluateAfterPayment"/>'ın kuralı). Mod On'da (spec
    /// 2026-10-13 §7.1) dosyalar sunucunundur ve havuz <c>attach-shipment</c> yanıtından gelir: kişinin bütün
    /// Pending/Held dosyalarının commit sonrası toplamı. Eşik <see cref="IShippingSettingsProvider"/>'dan okunur (§6.2):
    /// mod On'da lisans geneli ayar, mod Off'ta yerel <c>AppSettings.Shipping</c>.
    /// </summary>
    /// <param name="shipment">Kararın verileceği dosya (kişinin en yeni açık dosyası).</param>
    /// <param name="pooled">Eşiğin hesaplandığı tutar.</param>
    /// <param name="poolShipmentIds">Havuzun dosyaları; verilirse <see cref="ShipmentDecisionContext.Accounts"/>
    /// bunlardan dolar (<see cref="PoolAccounts"/>), verilmezse boş kalır.</param>
    public ShipmentDecisionContext EvaluatePool(Shipment shipment, decimal pooled,
        IReadOnlyCollection<string>? poolShipmentIds = null)
    {
        var ctx = EvaluateThreshold(shipment, pooled);
        return poolShipmentIds is null ? ctx : ctx with { Accounts = PoolAccounts(poolShipmentIds) };
    }

    private ShipmentDecisionContext EvaluateThreshold(Shipment shipment, decimal pooled)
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
    /// <para>U12 ve kişi kapsamı (spec 2026-12-21 §7.1): hedef dosya karardan ÖNCE açıksa (Pending/Held)
    /// karar dosya sahibinin kişisinin eylem üyelerinin öbür açık dosyalarına da aynen uygulanır (tek havuz —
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
            var others = _shipments.GetAllOpenByPerson(_customers.GetPerson(shipment.CustomerId, write), write)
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
    /// <summary>Havuzun hesap dökümü (spec 2026-12-21 §9.2, <see cref="ShipmentService.PoolAccounts"/>); havuz dosyaları
    /// verilmediyse boş.</summary>
    public IReadOnlyList<PoolAccount> Accounts { get; init; } = [];

    public static ShipmentDecisionContext Silent(string _customerId) =>
        new(Shipment: null, AllLabelsPaid: false, ThresholdReached: false,
            AmountToThreshold: 0m, ShouldPrompt: false);
}

/// <summary>
/// Kargo havuzunda bir hesabın etkin etiket sayısı (spec 2026-12-21 §9.2). Core ham alanları taşır; hesap metnini App
/// kurar (<c>CustomerIdentityText.AccountText</c>). <paramref name="Purged"/> ise (KVKK) ad alanları boştur; müşteri satırı
/// yerelde yoksa hesap alanlarının hepsi boştur. <paramref name="AddressKey"/> hesabın adres anahtarıdır
/// (<see cref="Customers.AddressKey.Of"/>; kırmızı adres satırı, §9.2, A5); silinmiş üyede, adresi boş ya da müşteri satırı
/// yerelde olmayan hesapta null.
/// </summary>
public sealed record PoolAccount(
    string CustomerId,
    string? Platform,
    string? Username,
    string? DisplayName,
    string? FullName,
    bool Purged,
    int LabelCount,
    string? AddressKey = null);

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
