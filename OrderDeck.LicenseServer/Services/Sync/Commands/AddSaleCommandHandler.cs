using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;

namespace OrderDeck.LicenseServer.Services.Sync.Commands;

/// <summary>
/// <c>add-sale</c> komutu — yayın dışı satış (plan 2026-12-18 D04–D06, tasarım §6). Yük
/// <c>{customerId, items: [{newOrderId, productId, productVariantId?, price, zeroPriceConfirmed}]}</c>.
/// <list type="bullet">
///   <item><b>Müşteri</b> istemcinin gönderdiği ham kimliktir (en çok <see cref="MaxCustomerIdLength"/> karakter); asıl
///   kayıt komut uygulanırken çözülür (<c>add-backup</c> emsali). Böylece iki deneme arasında müşteri birleştirilse de
///   tekrar aynı özeti üretir ve <c>content-conflict</c> almaz.</item>
///   <item><b>Satırlar</b> en az bir, en çok <see cref="MaxItems"/>. Her satırın <c>newOrderId</c>'si dolu ve komutta
///   tekil, ürünü dolu; varyant ya yok ya dolu bir GUID. Aynı ürün iki satırda olabilir (iki adet). Satırlar verildiği
///   sırada kalır: sıra yanıttaki sipariş sırasıdır.</item>
///   <item><b>Fiyat</b> zorunlu, 0 ya da daha büyük, en çok iki ondalık
///   (<see cref="SalesCommandPayload.TryReadPrice"/>, kanonik biçim iki ondalık). 0 TL yalnız <c>zeroPriceConfirmed</c>
///   ile geçer.</item>
///   <item><c>expected</c> boş olmalı: komut var olan bir satırı yazmaz.</item>
/// </list>
///
/// <para><b>Uygulama</b> (D06), servisin işleminde ve bu sırayla:</para>
/// <list type="number">
///   <item><b>Günün oturumu</b> gün kilidi altında bulunur ya da açılır (<see cref="OffBroadcastSessions"/>); gün komutun
///   sunucu anından gelir.</item>
///   <item><b>Sipariş kimlikleri</b> müşteriden ve katalogdan ÖNCE denetlenir: sunucuda herhangi bir lisansta varsa 409
///   <c>content-conflict</c>. Aynı isteğin tekrarı ilk isteği gün kilidinde bekledikten sonra burada durur; servis retten
///   sonra günlüğü yeniden okur ve ilk sonucu oynatır.</item>
///   <item><b>Müşteri</b> gün kilidi altında asıl kayda çözülür ve projeksiyonu okunur
///   (<see cref="SalesCommandScope.LoadCustomersAsync"/>). Projeksiyon yoksa (başka lisansın ya da hiç gelmemiş müşteri)
///   ya da asıl kayıt KVKK ile silinmişse 409 <c>customer-unavailable</c>; ret, açılmış olabilecek oturumu da geri alır.
///   Kilitten önce bakılsaydı ilk istek sürerken gelen tekrar, arada silinen müşteri için ilk isteği beklemeden
///   reddedilirdi.</item>
///   <item><b>Ürün kilitleri</b> (S10): ürünlerin yapı kilidi sıralı ve <c>Shared</c>, beklemesiz
///   (<see cref="ProductStructureLock.AcquireForSalesAsync"/>); yapı meşgulse 409 <c>stale</c>.</item>
///   <item><b>Katalog</b> ilk kez kilit altında okunur: ürün bu lisansta ve arşivsiz; varyant verildiyse bu lisansta, etkin
///   ve ürüne ait; eksenli üründe varyant zorunlu. Uymayan tek satır bütün satışı 409 <c>product-unavailable</c> ile
///   reddeder. Eksensiz karar <see cref="StockKeyPolicy"/>'dendir; eksensiz üründe varyant boş yazılır (S09).</item>
///   <item><b>Siparişler</b> verildiği sırayla eklenir (<see cref="SalesCommandScope.AddOrder"/>): kod ürünün SK kodu,
///   metin ürün adı ve varsa eksen değerleri, fiyat istenen, <c>AddedAt</c> komutun anı, <c>SessionReleasedAt</c>
///   oturumun devir anı (akışa hemen girer, DM3), <c>OriginReplicaId</c> çağıran kopya (panelde <see cref="Guid.Empty"/>;
///   kargo bağı bilinen sipariş, M22). Stok defterini servis aynı kaydetmede yazar.</item>
/// </list>
/// Bildirim yok (push, WhatsApp etiket kuralı, shopper).
/// </summary>
public sealed class AddSaleCommandHandler : ISalesCommandHandler
{
    public const string KindName = "add-sale";

    /// <summary>Bir komuttaki en çok satış satırı.</summary>
    public const int MaxItems = 50;

    /// <summary><c>Orders.CustomerId</c> kolonunun uzunluğu.</summary>
    public const int MaxCustomerIdLength = 64;

    public string Kind => KindName;

    /// <summary>Kanonik yük: ham müşteri kimliği ve satırlar, verildiği sırada.</summary>
    public sealed record Payload(string CustomerId, IReadOnlyList<Item> Items);

    /// <summary>Bir satış satırı; fiyat iki ondalıklı.</summary>
    public sealed record Item(
        Guid NewOrderId, Guid ProductId, Guid? ProductVariantId, decimal Price, bool ZeroPriceConfirmed);

    private sealed record ItemBody(
        Guid? NewOrderId, Guid? ProductId, Guid? ProductVariantId, decimal? Price, bool? ZeroPriceConfirmed);

    private sealed record Body(string? CustomerId, List<ItemBody?>? Items);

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
        if (body.Items is not { Count: > 0 } lines)
        {
            error = "items en az bir satır taşımalı.";
            return false;
        }
        if (lines.Count > MaxItems)
        {
            error = $"items en çok {MaxItems} satır taşır.";
            return false;
        }

        var items = new List<Item>(lines.Count);
        var newOrderIds = new HashSet<Guid>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!TryReadItem(lines[i], $"items[{i}]", out var item, out error)) return false;
            if (!newOrderIds.Add(item.NewOrderId))
            {
                error = $"items[{i}].newOrderId komutta tekrar ediyor.";
                return false;
            }
            items.Add(item);
        }
        if (expected.Count > 0)
        {
            error = "add-sale var olan bir satırı yazmaz; expected boş olmalı.";
            return false;
        }

        command = new Command(new Payload(body.CustomerId, items));
        return true;
    }

    private static bool TryReadItem(
        ItemBody? line, string name, [NotNullWhen(true)] out Item? item, [NotNullWhen(false)] out string? error)
    {
        item = null;
        error = null;
        if (line is null)
        {
            error = $"{name} boş olamaz.";
            return false;
        }
        if (line.NewOrderId is not { } newOrderId || newOrderId == Guid.Empty)
        {
            error = $"{name}.newOrderId boş olamaz.";
            return false;
        }
        if (line.ProductId is not { } productId || productId == Guid.Empty)
        {
            error = $"{name}.productId boş olamaz.";
            return false;
        }
        if (line.ProductVariantId == Guid.Empty)
        {
            error = $"{name}.productVariantId boş GUID olamaz; varyantsız satırda alan boş kalır.";
            return false;
        }
        if (line.Price is not { } raw)
        {
            error = $"{name}.price zorunlu.";
            return false;
        }
        if (!SalesCommandPayload.TryReadPrice(raw, $"{name}.price", out var price, out error)) return false;

        var zeroPriceConfirmed = line.ZeroPriceConfirmed ?? false;
        if (price == 0m && !zeroPriceConfirmed)
        {
            error = $"{name}.price 0 TL ancak zeroPriceConfirmed ile geçer.";
            return false;
        }

        item = new Item(newOrderId, productId, line.ProductVariantId, price, zeroPriceConfirmed);
        return true;
    }

    /// <summary>Katalogdan satışın okuduğu ürün alanları.</summary>
    private sealed record SaleProduct(
        Guid Id, string Code, string Name, bool IsArchived, string? Axis1Name, string? Axis2Name);

    /// <summary>Katalogdan satışın okuduğu varyant alanları.</summary>
    private sealed record SaleVariant(
        Guid Id, Guid ProductId, bool IsActive, string? Axis1Value, string? Axis2Value);

    private sealed class Command(Payload payload) : ISalesCommand
    {
        public object CanonicalPayload => payload;

        public IReadOnlyList<Guid> OrderIds { get; } = payload.Items.Select(i => i.NewOrderId).ToList();

        public async Task<SalesCommandOutcome> ExecuteAsync(SalesCommandScope scope, CancellationToken ct)
        {
            var session = await OffBroadcastSessions.GetOrCreateAsync(scope, ct);

            // Müşteriden ve katalogdan önce: ilk isteği gün kilidinde bekleyen tekrar, müşteri ya da katalog arada
            // değişse de burada durur.
            foreach (var item in payload.Items)
                if (await scope.OrderIdTakenAsync(item.NewOrderId, ct))
                    throw SalesCommandRejection.ContentConflict(item.NewOrderId);

            // Gün kilidi altında: kilitten önce bakılsaydı ilk istek sürerken gelen tekrar, arada silinen müşteri için
            // ilk isteği beklemeden reddedilirdi.
            var customer = (await scope.LoadCustomersAsync([payload.CustomerId], ct))
                .Resolve(payload.CustomerId).Canonical;
            if (customer is not { PurgedAt: null, MergedIntoId: null })
                throw SalesCommandRejection.CustomerUnavailable();

            var db = scope.Db;
            var licenseId = scope.LicenseId;
            var productIds = payload.Items.Select(i => i.ProductId).Distinct().Order().ToList();
            await new ProductStructureLock(db).AcquireForSalesAsync(licenseId, productIds, ct);

            // Katalog ilk kez kilit altında (S10).
            var inLicense = db.Products.AsNoTracking()
                .Where(p => p.LicenseId == licenseId && productIds.Contains(p.Id));
            var products = await inLicense
                .Select(p => new SaleProduct(p.Id, p.Code, p.Name, p.IsArchived, p.Axis1Name, p.Axis2Name))
                .ToDictionaryAsync(p => p.Id, ct);
            var policies = await StockKeyPolicy.ForProducts(inLicense).ToDictionaryAsync(p => p.ProductId, ct);
            var variantIds = payload.Items
                .Where(i => i.ProductVariantId is not null)
                .Select(i => i.ProductVariantId!.Value)
                .Distinct()
                .ToList();
            var variants = variantIds.Count == 0
                ? new Dictionary<Guid, SaleVariant>()
                : await db.ProductVariants.AsNoTracking()
                    .Where(v => v.LicenseId == licenseId && variantIds.Contains(v.Id))
                    .Select(v => new SaleVariant(v.Id, v.ProductId, v.IsActive, v.Axis1Value, v.Axis2Value))
                    .ToDictionaryAsync(v => v.Id, ct);

            bool Sellable(Item item)
            {
                if (!products.TryGetValue(item.ProductId, out var product) || product.IsArchived
                    || !policies.TryGetValue(item.ProductId, out var policy))
                    return false;
                if (item.ProductVariantId is not { } variantId) return policy.Axisless;
                return variants.TryGetValue(variantId, out var variant)
                       && variant.ProductId == item.ProductId && variant.IsActive;
            }

            var unavailable = payload.Items.Where(i => !Sellable(i)).Select(i => i.ProductId).Distinct().ToList();
            if (unavailable.Count > 0) throw SalesCommandRejection.ProductUnavailable(unavailable);

            foreach (var item in payload.Items)
            {
                var product = products[item.ProductId];
                var policy = policies[item.ProductId];
                var variant = item.ProductVariantId is { } variantId && !policy.Axisless ? variants[variantId] : null;
                scope.AddOrder(new Order
                {
                    Id = item.NewOrderId,
                    LicenseId = licenseId,
                    SessionId = session.Id,
                    CustomerId = customer.Id.ToString("N"),
                    Platform = customer.Platform,
                    Username = customer.Username,
                    DisplayName = customer.DisplayName,
                    MessageText = MessageOf(product, variant),
                    Code = product.Code,
                    Price = item.Price,
                    AddedAt = scope.Now,
                    ProductId = item.ProductId,
                    ProductVariantId = policy.KeyFor(item.ProductVariantId).ProductVariantId,
                    OriginReplicaId = scope.ReplicaId,
                    SessionReleasedAt = session.ReleasedAt,
                });
            }
            return new SalesCommandOutcome(OrderIds, []);
        }

        /// <summary>Etiketin metni: ürün adı ve varsa ürünün eksenlerindeki değerler (ör. "Kazak — M / Lacivert").</summary>
        private static string MessageOf(SaleProduct product, SaleVariant? variant)
        {
            if (variant is null) return product.Name;
            var values = new List<string>(2);
            if (product.Axis1Name is not null && !string.IsNullOrWhiteSpace(variant.Axis1Value))
                values.Add(variant.Axis1Value.Trim());
            if (product.Axis2Name is not null && !string.IsNullOrWhiteSpace(variant.Axis2Value))
                values.Add(variant.Axis2Value.Trim());
            return values.Count == 0 ? product.Name : $"{product.Name} — {string.Join(" / ", values)}";
        }
    }
}
