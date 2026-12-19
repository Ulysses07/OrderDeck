using System.Text.Json;
using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Returns;

/// <summary>
/// G07: paket başına tek iade alacağı (iade planı 2026-12-16 G07, tasarım §3.3 ve 16.12 akşam revizyonu). Örnek ürün
/// 1000 ₺, lisansın düzenlenebilir dönüş kargo ücreti 150 ₺.
/// </summary>
public class ReturnPricingTests
{
    private const decimal Fee = 150m;

    private static PricedReturnLine Refund(decimal amount, bool cancelled = false)
        => new(ReturnKind.Refund, cancelled, RefundDamaged: null, amount);

    private static void Invalid(Func<ReturnTotals> act, string code)
        => act.Should().Throw<InvalidReturnException>().Which.Code.Should().Be(code);

    [Theory]
    [InlineData(ReturnKind.Refund, null)]
    [InlineData(ReturnKind.Exchange, null)]
    [InlineData(ReturnKind.Damaged, true)]
    public void IadeVeNot_AyniAlacak_TekKargo(ReturnKind kind, bool? refundDamaged)
    {
        var line = new PricedReturnLine(kind, Cancelled: false, refundDamaged, 1000m);

        // "Hata bizden mi?" Hayır: tek dönüş ücreti düşer.
        ReturnPricing.Calculate([line], ourFault: false, Fee)
            .Should().Be(new ReturnTotals(1000m, 150m, 850m));

        // Evet: kesinti yok.
        ReturnPricing.Calculate([line], ourFault: true, Fee)
            .Should().Be(new ReturnTotals(1000m, 0m, 1000m));

        // İki hak sahibi satır: ücret paket başına bir kez, 2000 − 150 = 1850.
        ReturnPricing.Calculate([line, Refund(1000m)], ourFault: false, Fee)
            .Should().Be(new ReturnTotals(2000m, 150m, 1850m));
        ReturnPricing.Calculate([line, line], ourFault: false, Fee)
            .Should().Be(new ReturnTotals(2000m, 150m, 1850m));
    }

    [Fact]
    public void Hasar_ParaYaniti_IptalOncelikli()
    {
        // İptalli + normal pakette yalnız normal satır alacak doğurur.
        ReturnPricing.Calculate([Refund(1000m, cancelled: true), Refund(1000m)], ourFault: false, Fee)
            .Should().Be(new ReturnTotals(1000m, 150m, 850m));

        // Hasarlı Hayır yalnız fire: matraha katılmaz.
        ReturnPricing.Calculate(
                [new PricedReturnLine(ReturnKind.Damaged, false, RefundDamaged: false, 1000m), Refund(1000m)],
                ourFault: false, Fee)
            .Should().Be(new ReturnTotals(1000m, 150m, 850m));

        // Yalnız iptalli (her iki para yanıtıyla da) ya da yalnız Hasarlı Hayır: alacak ve kesinti 0.
        PricedReturnLine[] zeroCredit =
        [
            Refund(1000m, cancelled: true),
            new(ReturnKind.Exchange, Cancelled: true, RefundDamaged: null, 1000m),
            new(ReturnKind.Damaged, Cancelled: true, RefundDamaged: true, 1000m),
            new(ReturnKind.Damaged, Cancelled: true, RefundDamaged: false, 1000m),
            new(ReturnKind.Damaged, Cancelled: false, RefundDamaged: false, 1000m),
        ];
        foreach (var ourFault in new[] { false, true })
        {
            foreach (var line in zeroCredit)
            {
                ReturnPricing.Calculate([line], ourFault, Fee)
                    .Should().Be(new ReturnTotals(0m, 0m, 0m), "{0} hata bizde={1}", line, ourFault);
            }

            ReturnPricing.Calculate(zeroCredit, ourFault, Fee).Should().Be(new ReturnTotals(0m, 0m, 0m));
        }
    }

    [Fact]
    public void Sinirlar_KurusGecerli_KurusAltiVeTasmaGecersiz()
    {
        // 0,01 ₺ ürün ve sıfır ücret geçerli.
        ReturnPricing.Calculate([Refund(0.01m)], ourFault: false, fee: 0m)
            .Should().Be(new ReturnTotals(0.01m, 0m, 0.01m));

        // decimal(18,2)'ye sığan en büyük tek tutar geçerli.
        ReturnPricing.Calculate([Refund(PaymentRequestRules.MaxAmount)], ourFault: true, fee: null)
            .Should().Be(new ReturnTotals(PaymentRequestRules.MaxAmount, 0m, PaymentRequestRules.MaxAmount));

        // Negatif, kuruş altı ya da sınır dışı satır tutarı geçersiz; yuvarlanmaz. İptalli satır da denetlenir.
        foreach (var amount in new[] { -0.01m, 0.005m, PaymentRequestRules.MaxAmount + 0.01m })
        {
            Invalid(() => ReturnPricing.Calculate([Refund(amount)], ourFault: true, fee: null), "invalid-amount");
            Invalid(() => ReturnPricing.Calculate([Refund(amount, cancelled: true)], ourFault: true, fee: null),
                "invalid-amount");
        }

        // Tek tek sığan satırların toplamı taşarsa geçersiz.
        Invalid(() => ReturnPricing.Calculate(
                [Refund(PaymentRequestRules.MaxAmount), Refund(0.01m)], ourFault: true, fee: null),
            "invalid-amount");
    }

    [Fact]
    public void Ucret_Duzenlenebilir_MatrahtanKucukOlmali()
    {
        // Ücret 100 ₺ yapılınca alacak 900 ₺.
        ReturnPricing.Calculate([Refund(1000m)], ourFault: false, fee: 100m)
            .Should().Be(new ReturnTotals(1000m, 100m, 900m));
        ReturnPricing.Calculate([Refund(1000m)], ourFault: false, fee: 999.99m)
            .Should().Be(new ReturnTotals(1000m, 999.99m, 0.01m));

        // Pozitif matraha eşit ya da yüksek kesinti, eksik ücret, negatif ya da kuruş altı ücret geçersiz.
        foreach (var fee in new decimal?[] { 1000m, 1000.01m, null, -0.01m, 0.005m, PaymentRequestRules.MaxAmount + 0.01m })
            Invalid(() => ReturnPricing.Calculate([Refund(1000m)], ourFault: false, fee), "invalid-fee");

        // Hata bizdeyse ya da matrah 0 ise ücret istenmez ve 0 kalır.
        ReturnPricing.Calculate([Refund(1000m)], ourFault: true, fee: null)
            .Should().Be(new ReturnTotals(1000m, 0m, 1000m));
        ReturnPricing.Calculate([Refund(0m)], ourFault: false, fee: null)
            .Should().Be(new ReturnTotals(0m, 0m, 0m));

        // Gönderilen ücret yine de tutar biçiminde olmalı.
        Invalid(() => ReturnPricing.Calculate([Refund(1000m)], ourFault: true, fee: -1m), "invalid-fee");
    }

    [Fact]
    public void HasarYaniti_YalnizHasarliSatirdaZorunlu()
    {
        // Eksik "Para iade edilsin mi?" yanıtı reddedilir; iptal yanıtın sorulmasını kaldırmaz.
        Invalid(() => ReturnPricing.Calculate(
                [new PricedReturnLine(ReturnKind.Damaged, false, RefundDamaged: null, 1000m)], ourFault: false, Fee),
            "invalid-damage-answer");
        Invalid(() => ReturnPricing.Calculate(
                [new PricedReturnLine(ReturnKind.Damaged, true, RefundDamaged: null, 1000m)], ourFault: false, Fee),
            "invalid-damage-answer");

        // Para yanıtı yalnız hasarlı satıra aittir.
        Invalid(() => ReturnPricing.Calculate(
                [new PricedReturnLine(ReturnKind.Refund, false, RefundDamaged: true, 1000m)], ourFault: false, Fee),
            "invalid-damage-answer");
        Invalid(() => ReturnPricing.Calculate(
                [new PricedReturnLine(ReturnKind.Exchange, false, RefundDamaged: false, 1000m)], ourFault: false, Fee),
            "invalid-damage-answer");
    }

    [Fact]
    public void Degisim_HedefBedenTutariDegistirmez()
    {
        // Değişim v1 = iade + not: istenen beden alacağı değiştirmez, iadeyle aynı tutar çıkar.
        foreach (var ourFault in new[] { false, true })
        {
            ReturnPricing.Calculate([new PricedReturnLine(ReturnKind.Exchange, false, null, 1000m)], ourFault, Fee)
                .Should().Be(ReturnPricing.Calculate([Refund(1000m)], ourFault, Fee));
        }
    }

    private sealed record KindProbe(ReturnKind? Kind);

    [Fact]
    public void ReturnKind_JsondaYalnizUcMetin()
    {
        var web = JsonSerializerOptions.Web;
        foreach (var (kind, text) in new[]
                 {
                     (ReturnKind.Refund, "Refund"), (ReturnKind.Exchange, "Exchange"), (ReturnKind.Damaged, "Damaged"),
                 })
        {
            JsonSerializer.Serialize(kind, web).Should().Be($"\"{text}\"");
            JsonSerializer.Deserialize<ReturnKind>($"\"{text}\"", web).Should().Be(kind);
        }

        JsonSerializer.Deserialize<KindProbe>("{\"kind\":\"Damaged\"}", web)!.Kind.Should().Be(ReturnKind.Damaged);
        JsonSerializer.Deserialize<KindProbe>("{\"kind\":null}", web)!.Kind.Should().BeNull();
        JsonSerializer.Serialize(new KindProbe(ReturnKind.Exchange), web).Should().Be("{\"kind\":\"Exchange\"}");

        foreach (var json in new[]
                 {
                     "0", "2", "null", "true", "\"\"", "\"refund\"", "\"DAMAGED\"", "\"1\"", "\" Refund\"",
                     "\"Refund, Exchange\"", "\"Iade\"",
                 })
        {
            FluentActions.Invoking(() => JsonSerializer.Deserialize<ReturnKind>(json, web))
                .Should().Throw<JsonException>("{0} kabul edilmemeli", json);
        }

        FluentActions.Invoking(() => JsonSerializer.Serialize((ReturnKind)7, web)).Should().Throw<JsonException>();
    }
}
