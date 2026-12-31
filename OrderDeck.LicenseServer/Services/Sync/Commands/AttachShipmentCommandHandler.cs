using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;

namespace OrderDeck.LicenseServer.Services.Sync.Commands;

/// <summary>
/// <c>attach-shipment</c> komutu — spec 2026-10-13 §4.6 tablosu, §7.1, §7.2, DM7, M22, §15-44, §15-53. Yük
/// <c>{customerId, proposedShipmentId, subset?}</c>; <c>expected</c> istemcinin gördüğü bağlanmamış aday kümesidir (Id ve
/// sürüm), işaretli yükte (<c>subset: true</c>) onun bağlanacak alt kümesi (spec 2026-10-10 §4.6.7; S3d planı Karar 2).
/// Yerel ayna <c>ShipmentService.GetOrCreateOpenShipment</c> + <c>AttachLabels</c>, adaylar
/// <c>LabelRepository.GetUnattachedByCustomer</c>. Mod On'da dekont ekranının kargo adımı budur; kargo bağı her oturum
/// hâlinde sunucunundur (K4), bu yüzden siparişlerin yayın görünürlüğü yerine aday süzgeci uygulanır (§4.6 adım 3).
/// <list type="number">
///   <item><b>Kişi</b> (birleşik müşteri spec'i 2026-12-21 §7.1, §8): anahtarın kişi kapsamı okunur
///   (<see cref="PersonScopeReader"/>; kopya asıl kayda çözülür, GUID olmayan ya da sunucunun tanımadığı anahtar tek
///   üyelidir). Kişi kapsamı yalnız istemci sürümü <c>CustomerPersonScope:DesktopMinClientVersion</c>'ı karşılıyorsa;
///   aksi bugünkü satır kapsamı (<see cref="PersonScope.IsRowScope"/>: adaylar yalnız asıl kaydın anahtarıyla). Eylem üyelerinin ve açılan anahtarın asıl kaydının
///   <c>ship:{lisans}:{müşteri}</c> kilitleri tek çağrıda, sıralı alınır (<see cref="SalesCommandLock.AcquireShipmentsAsync"/>):
///   aynı kişiye eşzamanlı iki komut tek dosya açar (§10.1-6). Kilit altında kişi yeniden okunur; üye kümesi ya da
///   sipariş anahtarları değiştiyse 409 <c>stale</c>.</item>
///   <item><b>Dosyalar önce</b>: kişinin açık (Pending/Held) dosyaları izlenerek yüklenir — adaylardan ve türetmenin
///   okuduğu bağlı siparişlerden ÖNCE (<see cref="ShipmentAmountDeriver"/>'ın sıra ve jeton gerekçesi).</item>
///   <item><b>Adaylar</b> (<see cref="SalesCommandScope.LoadAttachCandidatesAsync"/>): bağsız, iptal edilmemiş, geçici
///   yedek olmayan, kargo bağı bilinen (<c>OriginReplicaId</c> dolu, M22) siparişler; yayını devredilmiş ya da
///   çağıranın kendisinin. Kargo ücreti satırı dahil. Aday kümesi (Id ve sürüm) <c>expected</c>'den farklıysa 409
///   <c>stale</c> ve güncel küme; hiçbir şey yazılmaz. Küme <see cref="SalesCommandService.MaxSetOrders"/>'ı aşarsa
///   (istemci onu eksiksiz gönderemez) kalıcı 409 <c>too-many-candidates</c>. Aday yoksa (ve <c>expected</c> boşsa)
///   komut etkisizdir: dosya açılmaz.</item>
///   <item><b>İşaretli yük</b> (<c>subset: true</c>, B-W1'in "Elle gir" seçim listesi): boş olmayan <c>expected</c>
///   adayların alt kümesi olmalıdır; her Id aday ve sürümü güncelse yalnız onlar bağlanır, aday olup seçilmeyen sipariş
///   <c>stale</c> nedeni değildir. Aday olmayan ya da sürümü tutmayan Id aynı 409 <c>stale</c>'dir (güncel küme ve
///   satırlarla). Boş <c>expected</c> işaretli yükte de eşitlik kuralına düşer. İşaretsiz yük bugünkü eşitlikte kalır:
///   bugünkü WPF <c>expected</c>'ı yerel bağsızlardan kurar ve <c>stale</c>'de sunucunun kümesiyle bir kez yeniden
///   gönderir; ona alt küme kabul edilseydi yerel kümesi sunucununkinin öz alt kümesiyken (başka PC'nin yeni devredilen
///   yayını henüz inmemiş) yalnız o kısım bağlanır, kalan sessizce bağsız kalırdı.</item>
///   <item><b>Hedef</b>, siparişi olan her üye için ayrı (dosya satırda kalır): üyenin en yeni
///   (<see cref="SalesCommandScope.NewestFirst"/>) türetilmiş (<c>AmountDerivedAt</c> dolu) Pending/Held dosyası.
///   <c>--accept-shipment</c> ile kabul edilmiş (türetilmemiş) dosya hiç seçilmez (§4.10-6). Yoksa üyeye dosya açılır:
///   Pending, sunucu saatiyle <c>CreatedAt</c> ve <c>AmountDerivedAt</c>, <c>OriginReplicaId</c> = çağıran, üyenin asıl
///   kaydı. <c>proposedShipmentId</c> bu komutun açtığı ilk dosyaya verilir (açılan üyeye dosya açılıyorsa ona, değilse
///   üye sırasındaki ilk yeni dosyaya); öbür yeni dosyaların Id'sini sunucu üretir. Siparişi olmayan üyeye dosya
///   açılmaz. Id sunucuda (herhangi bir lisansta) varsa 409 <c>content-conflict</c>; eşzamanlı çakışmayı servis aynı
///   rete çevirir (500 olmaz).</item>
///   <item><b>Bağlama</b>: bağlanacaklara (eşitlikte bütün adaylar, işaretli yükte seçilenler) <c>ShipmentId</c>, birim
///   damgası <c>ShipmentSetAt</c> (sunucu saati), sürüm bir artar. Tutar türetilir (DM7;
///   <see cref="SalesCommandScope.DeriveShipmentsAsync"/>), dosyanın sürümü bir artar, <c>CommandedAt</c> basılır.</item>
/// </list>
/// Sonuç: bağlananlar (<c>changed</c>), <c>shipmentId</c> (açılan üyenin dosyası; ona bağlanan yoksa komutun bağladığı en
/// yeni dosya; hiçbir şey bağlanmadıysa yok) ve havuz — kişinin bütün Pending/Held dosyalarının toplamı (kabul edilmiş
/// dosya saklanan tutarıyla), açılan üyenin dosyaları başta; yanıtın <c>shipments</c>'ı havuzun dosyalarıdır. Yanıttaki havuzu servis
/// commit'ten sonra bu güncel dosyalardan yeniden hesaplar (<see cref="SalesCommandResult.Pool"/>): hedef dışındaki açık
/// dosya ship kilidi almayan bir yazıcıyla (<c>cancel</c>, sahibin push'u; K7) eşzamanlı türetilebilir. Bildirim yok
/// (durum değişmez).
/// </summary>
public sealed class AttachShipmentCommandHandler : ISalesCommandHandler
{
    public const string KindName = "attach-shipment";

    /// <summary><c>Shipments.CustomerId</c> ve <c>Orders.CustomerId</c> kolonlarının uzunluğu.</summary>
    public const int MaxCustomerIdLength = 64;

    private readonly PersonScopeReader _people;

    public AttachShipmentCommandHandler(PersonScopeReader people) => _people = people;

    public string Kind => KindName;

    /// <summary><c>expected</c> aday kümesinin tamamı (işaretli yükte alt kümesi): tavan
    /// <see cref="SalesCommandService.MaxSetOrders"/>.</summary>
    public int MaxExpected => SalesCommandService.MaxSetOrders;

    /// <summary>
    /// Kanonik yük: müşteri Id'si verildiği gibi (asıl kayda uygulamada çözülür), önerilen dosya Id'si ve alt küme işareti.
    /// İşaret yalnız true iken yazılır (<see cref="JsonIgnoreCondition.WhenWritingDefault"/>): işaretsiz yükün özeti bugünkü
    /// istemcinin gönderdiği yükünkiyle aynı kalır; deploy sınırındaki yeniden gönderim yeniden oynatılır, WPF'in test ikizi
    /// değişmez.
    /// </summary>
    public sealed record Payload(
        string CustomerId,
        Guid ProposedShipmentId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Subset = false);

    private sealed record Body(string? CustomerId, Guid? ProposedShipmentId, bool? Subset);

    public bool TryParse(
        JsonElement payload,
        IReadOnlyList<SalesCommandExpected> expected,
        [NotNullWhen(true)] out ISalesCommand? command,
        [NotNullWhen(false)] out string? error)
    {
        command = null;
        if (!SalesCommandPayload.TryRead<Body>(payload, out var body, out error)) return false;
        if (string.IsNullOrWhiteSpace(body.CustomerId) || body.CustomerId.Length > MaxCustomerIdLength)
        {
            error = $"customerId boş olamaz, en çok {MaxCustomerIdLength} karakter.";
            return false;
        }
        if (body.ProposedShipmentId is not { } proposed || proposed == Guid.Empty)
        {
            error = "proposedShipmentId boş olamaz.";
            return false;
        }

        // Yanıtın (ve yeniden oynatmanın) satırları: istemcinin gördüğü aday kümesi (işaretli yükte bağlanacak
        // seçilenler). Küme uyuşursa bağlananlar budur.
        var orderIds = expected.Select(e => e.OrderId).Order().ToList();
        command = new Command(new Payload(body.CustomerId, proposed, body.Subset ?? false), orderIds, _people);
        return true;
    }

    private sealed class Command(Payload payload, IReadOnlyList<Guid> orderIds, PersonScopeReader people)
        : ISalesCommand
    {
        public object CanonicalPayload => payload;

        public IReadOnlyList<Guid> OrderIds => orderIds;

        public async Task<SalesCommandOutcome> ExecuteAsync(SalesCommandScope scope, CancellationToken ct)
        {
            // Kişi kapsamı yalnız 0.9.16+ masaüstüne (spec 2026-12-21 §8): sürüm bilinmiyorsa satır kapsamı.
            var userAgent = scope.ClientUserAgent ?? "";
            var seen = await people.ReadAsync(scope.LicenseId, payload.CustomerId, ct, desktopUserAgent: userAgent);

            // Kilit kuralı (§7.1): eylem üyeleri ∪ açılan anahtarın asıl kaydı, tek çağrıda sıralı. Kilit altında kişi
            // yeniden okunur; üyelik ya da sipariş anahtarları (arada açılan kopya) değiştiyse stale. Bundan sonra yalnız
            // kilit altında okunan kapsam kullanılır.
            await SalesCommandLock.AcquireShipmentsAsync(
                scope.Db, scope.LicenseId, [.. seen.ActionMembers, seen.CanonicalKey], ct);
            var person = await people.ReadAsync(
                scope.LicenseId, payload.CustomerId, ct, hold: true, desktopUserAgent: userAgent);
            if (!string.Equals(person.MemberKey, seen.MemberKey, StringComparison.Ordinal)
                || !string.Equals(person.ScopeKey, seen.ScopeKey, StringComparison.Ordinal))
                throw SalesCommandRejection.Stale("Kişinin hesapları bu arada değişti.");

            // Dosyalar adaylardan ve bağlı siparişlerden ÖNCE (jeton sırası).
            var open = (await scope.LoadOpenShipmentsAsync(person, ct)).ToList();
            var candidates = await scope.LoadAttachCandidatesAsync(person, ct);
            if (candidates.Count > SalesCommandService.MaxSetOrders)
                throw SalesCommandRejection.TooManyCandidates(candidates.Count, SalesCommandService.MaxSetOrders);

            // İşaretli ve boş olmayan expected: adayların seçilenleri. Eşitlik denetimi alt kümeyi de sınar: beklenen her
            // Id aday ve sürümü güncel değilse sayılar tutmaz. Aksi hâlde bütün adaylar (bugünkü eşitlik).
            IReadOnlyList<Order> bound = candidates;
            if (payload.Subset && orderIds.Count > 0)
            {
                var selected = orderIds.ToHashSet();
                bound = candidates.Where(o => selected.Contains(o.Id)).ToList();
            }
            if (!scope.MatchesExpected(bound))
                throw SalesCommandRejection.CandidatesStale(
                    candidates.Select(o => new SalesCommandExpected(o.Id, o.SyncVersion)).ToList(),
                    candidates.Select(o => o.Id).Concat(orderIds).Distinct().ToList());

            // Boş dosya kuralı (§7.1): bağlanacak sipariş yoksa sunucu dosya açmaz; havuz kişinin açık dosyalarıdır.
            if (bound.Count == 0)
                return Pooled(new SalesCommandOutcome([], []), person, open);

            // Dosya satırda (§7.1): her sipariş kendi üyesinin (kopya anahtarı asıl kaydına) dosyasına; dosya yalnız
            // siparişi olan üyeye açılır. Önerilen Id bu komutun açtığı ilk dosyanın: açılan üyeye dosya açılıyorsa onun,
            // değilse üye sırasındaki ilk yeni dosyanın; öbür yeni dosyaların Id'sini sunucu üretir.
            var ordersOf = bound
                .GroupBy(o => OwnerOf(person, o.CustomerId), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<Order>)g.ToList(), StringComparer.Ordinal);
            var members = person.ActionMembers.Where(ordersOf.ContainsKey)
                .Concat(ordersOf.Keys.Except(person.ActionMembers, StringComparer.Ordinal))
                .ToList();
            var openOf = members.ToDictionary(
                m => m,
                m => open.Where(s => string.Equals(OwnerOf(person, s.CustomerId), m, StringComparison.Ordinal)).ToList(),
                StringComparer.Ordinal);
            var opening = members.Where(m => !openOf[m].Any(s => s.AmountDerivedAt is not null)).ToList();
            var proposedOwner = opening.Contains(person.CanonicalKey, StringComparer.Ordinal)
                ? person.CanonicalKey
                : opening.FirstOrDefault();

            var targets = new Dictionary<string, Shipment>(StringComparer.Ordinal);
            foreach (var member in members)
            {
                var proposed = string.Equals(member, proposedOwner, StringComparison.Ordinal)
                    ? payload.ProposedShipmentId
                    : Guid.NewGuid();
                var target = await ShipmentBindCore.BindAsync(
                    scope, member, openOf[member], ordersOf[member], proposed, scope.ReplicaId, ct);
                if (!open.Contains(target)) open.Add(target);
                targets[member] = target;
            }

            // Açılan üyenin dosyası; o üyeye bir şey bağlanmadıysa bu komutun bağladığı en yeni dosya.
            var shipmentId = targets.TryGetValue(person.CanonicalKey, out var own)
                ? own.Id
                : SalesCommandScope.NewestFirst(targets.Values)[0].Id;
            return Pooled(
                new SalesCommandOutcome(bound.Select(o => o.Id).ToList(), []) { ShipmentId = shipmentId },
                person, open);
        }

        /// <summary>Müşteri anahtarının kişideki üyesi (kopya → asıl kayıt, harf duyarsız). Kişide bulunmayan anahtar
        /// (SQL eşitliğinin yuttuğu sondaki boşluk) bugünkü gibi açılan kaydın asıl kaydına düşer.</summary>
        private static string OwnerOf(PersonScope person, string customerId) =>
            person.MemberOf(customerId) ?? person.CanonicalKey;

        /// <summary>Havuz (§7.1): kişinin bütün Pending/Held dosyaları, komuttan sonraki tutarlarıyla. Sıra: açılan
        /// üyenin açık dosyaları başta, sonra en yenisinden eskiye (WPF'in <c>pool[0]</c> yedeği yönergeyi böylece açılan
        /// satırın dosyasına, o yoksa kişinin en yeni açık dosyasına verir).</summary>
        private static SalesCommandOutcome Pooled(
            SalesCommandOutcome outcome, PersonScope person, IReadOnlyList<Shipment> open)
        {
            var newest = SalesCommandScope.NewestFirst(open);
            bool Own(Shipment s) => string.Equals(OwnerOf(person, s.CustomerId), person.CanonicalKey, StringComparison.Ordinal);
            var pool = newest.Where(Own).Concat(newest.Where(s => !Own(s))).ToList();
            return outcome with
            {
                Pool = pool.Sum(s => s.CumulativeAmount),
                PoolShipmentIds = pool.Select(s => s.Id).ToList(),
            };
        }
    }
}
