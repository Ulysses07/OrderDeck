using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sync;

/// <summary>
/// D04 (plan 2026-12-18, tasarım §6): <c>add-sale</c> yükünün ayrıştırılması. Yük
/// <c>{customerId, items: [{newOrderId, productId, productVariantId, price, zeroPriceConfirmed}]}</c>; müşteri ham kimliktir
/// (asıl kayıt uygulamada çözülür), satırlar en çok <see cref="AddSaleCommandHandler.MaxItems"/>, fiyat zorunlu ve en çok
/// iki ondalık, 0 TL yalnız açık onayla. Komut var olan satırı yazmaz: <c>expected</c> boş olmalı. Kanonik yük satırları
/// verildiği sırada taşır (yanıttaki sipariş sırası).
/// </summary>
public sealed class AddSaleCommandParseTests
{
    /// <summary>Müşterinin ham kimliği (GUID "N" biçimi, panelin gönderdiği gibi).</summary>
    private static readonly string CustomerId = Guid.NewGuid().ToString("N");

    public static TheoryData<string, string, bool> Reddedilenler()
    {
        var data = new TheoryData<string, string, bool>();
        void Add(string durum, JsonNode body, bool expectedDolu = false) =>
            data.Add(durum, body.ToJsonString(), expectedDolu);

        Add("0 TL onaysız", Body(Line(price: 0m, zeroPriceConfirmed: false)));
        Add("0 TL, onay alanı yok", Body(Without(Line(price: 0m), "zeroPriceConfirmed")));
        Add("fiyat yok", Body(Without(Line(), "price")));
        Add("fiyat null", Body(With(Line(), "price", null)));
        Add("negatif fiyat", Body(Line(price: -1m)));
        Add("üç ondalıklı fiyat", Body(Line(price: 10.005m)));
        Add("boş liste", Body());
        Add("liste yok", Without(Body(Line()), "items"));
        Add("51 satır", Body(Enumerable.Range(0, AddSaleCommandHandler.MaxItems + 1).Select(_ => Line()).ToArray()));

        var repeated = Guid.NewGuid();
        Add("tekrarlı newOrderId", Body(Line(newOrderId: repeated), Line(newOrderId: repeated)));
        Add("boş newOrderId", Body(Line(newOrderId: Guid.Empty)));
        Add("newOrderId yok", Body(Without(Line(), "newOrderId")));
        Add("boş ürün", Body(Line(productId: Guid.Empty)));
        Add("ürün yok", Body(Without(Line(), "productId")));
        Add("boş varyant GUID'i", Body(Line(productVariantId: Guid.Empty)));
        Add("satır null", With(Body(), "items", new JsonArray((JsonNode?)null)));

        Add("64 karakteri aşan müşteri", With(Body(Line()), "customerId", new string('a', 65)));
        Add("boş müşteri", With(Body(Line()), "customerId", "  "));
        Add("müşteri yok", Without(Body(Line()), "customerId"));

        Add("dolu expected", Body(Line()), expectedDolu: true);
        Add("payload nesne değil", new JsonArray());
        return data;
    }

    [Theory]
    [MemberData(nameof(Reddedilenler))]
    public void Yuk_FiyatSifirOnaysizReddedilir(string durum, string json, bool expectedDolu)
    {
        IReadOnlyList<SalesCommandExpected> expected =
            expectedDolu ? [new SalesCommandExpected(Guid.NewGuid(), 1)] : [];

        var ok = Parse(json, expected, out var command, out var error);

        ok.Should().BeFalse(durum);
        command.Should().BeNull(durum);
        error.Should().NotBeNullOrWhiteSpace(durum);
    }

    /// <summary>
    /// 0 TL açık onayla, iki ondalıklı fiyat ve en çok <see cref="AddSaleCommandHandler.MaxItems"/> satır geçer. Kanonik
    /// yük satırları verildiği sırada taşır: <c>newOrderId</c>'ler bilerek azalan sırada, ayrıştırıcı sıralasaydı sıra
    /// değişirdi. Komutun sipariş listesi de aynı sıradadır.
    /// </summary>
    [Fact]
    public void Yuk_SifirOnayliVeIkiOndalikliFiyatGecer_SatirSirasiKorunur()
    {
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).OrderDescending().ToArray();
        var products = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var variant = Guid.NewGuid();
        var json = Body(
                Line(newOrderId: ids[0], productId: products[0], price: 0m, zeroPriceConfirmed: true),
                Line(newOrderId: ids[1], productId: products[1], productVariantId: variant, price: 149.90m),
                Line(newOrderId: ids[2], productId: products[2], price: 120m))
            .ToJsonString();

        var ok = Parse(json, [], out var command, out var error);

        ok.Should().BeTrue(error);
        var payload = command!.CanonicalPayload.Should().BeOfType<AddSaleCommandHandler.Payload>().Subject;
        payload.CustomerId.Should().Be(CustomerId);
        payload.Items.Should().Equal(
            new AddSaleCommandHandler.Item(ids[0], products[0], null, 0m, true),
            new AddSaleCommandHandler.Item(ids[1], products[1], variant, 149.90m, false),
            new AddSaleCommandHandler.Item(ids[2], products[2], null, 120m, false));
        command.OrderIds.Should().Equal(ids);

        var full = Body(Enumerable.Range(0, AddSaleCommandHandler.MaxItems).Select(_ => Line()).ToArray()).ToJsonString();
        Parse(full, [], out _, out error).Should().BeTrue(error);
    }

    private static bool Parse(
        string json, IReadOnlyList<SalesCommandExpected> expected, out ISalesCommand? command, out string? error)
    {
        using var document = JsonDocument.Parse(json);
        return new AddSaleCommandHandler().TryParse(document.RootElement, expected, out command, out error);
    }

    private static JsonObject Line(
        Guid? newOrderId = null,
        Guid? productId = null,
        Guid? productVariantId = null,
        decimal price = 120m,
        bool zeroPriceConfirmed = false) => new()
    {
        ["newOrderId"] = newOrderId ?? Guid.NewGuid(),
        ["productId"] = productId ?? Guid.NewGuid(),
        ["productVariantId"] = productVariantId,
        ["price"] = price,
        ["zeroPriceConfirmed"] = zeroPriceConfirmed,
    };

    private static JsonObject Body(params JsonObject[] lines) => new()
    {
        ["customerId"] = CustomerId,
        ["items"] = new JsonArray(lines.Select(l => (JsonNode?)l).ToArray()),
    };

    private static JsonObject Without(JsonObject node, string property)
    {
        node.Remove(property);
        return node;
    }

    private static JsonObject With(JsonObject node, string property, JsonNode? value)
    {
        node[property] = value;
        return node;
    }
}
