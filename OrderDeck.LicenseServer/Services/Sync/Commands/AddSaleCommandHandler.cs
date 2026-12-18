using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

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
/// Bu görevde (D04) yalnız ayrıştırma vardır: uygulama D06'da gelir, işleyici DI'ya D05'te kaydedilir.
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

    private sealed class Command(Payload payload) : ISalesCommand
    {
        public object CanonicalPayload => payload;

        public IReadOnlyList<Guid> OrderIds { get; } = payload.Items.Select(i => i.NewOrderId).ToList();

        public Task<SalesCommandOutcome> ExecuteAsync(SalesCommandScope scope, CancellationToken ct) =>
            throw new NotSupportedException("add-sale uygulaması henüz yok (plan D06).");
    }
}
