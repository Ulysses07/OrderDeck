using System.Text.Json;
using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Returns;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Returns;

/// <summary>
/// G09: paketin müşteri mesajı kayıt anındaki bakiyeyle hazırlanır (iade planı 2026-12-16 G09, sahip onaylı üç metin
/// 16.12). Örnek ürün 1000 ₺, dönüş kargo ücreti 150 ₺. Kart toplamı G24'teki gibi kayıttan önceki bakiye + alacaktır.
/// </summary>
public class ReturnMessageTests
{
    private const decimal Fee = 150m;

    private const string Exchange850 =
        "İadeniz alındı. Bakiyeniz 850 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.";

    private const string DamagedText =
        "İadeniz teslim alındı. Ürün hasarlı geldiği için iade tutarı yatırılmadı.";

    private static PricedReturnLine Line(
        ReturnKind kind, decimal amount = 1000m, bool cancelled = false, bool? refundDamaged = null)
        => new(kind, cancelled, refundDamaged, amount);

    private static PricedReturnLine Damaged(bool refund, bool cancelled = false)
        => Line(ReturnKind.Damaged, cancelled: cancelled, refundDamaged: refund);

    /// <summary>G28'in sırası: G07 toplamı, G24'ün alacak dahil kart toplamı, sonra G09.</summary>
    private static ReturnMessageDraft? Save(PricedReturnLine[] lines, bool ourFault, decimal balanceBefore)
    {
        var totals = ReturnPricing.Calculate(lines, ourFault, Fee);
        return ReturnMessage.Build(lines, totals, balanceBefore + totals.Credit);
    }

    /// <summary>Kopya ve şablon aynı içerikten çıkar: şablon gövdesine parametre konunca kopya metni elde edilir.</summary>
    private static ReturnMessageDraft Expect(ReturnMessageDraft? draft, string name, string text, params string[] bodyParams)
    {
        draft.Should().NotBeNull();
        draft!.Text.Should().Be(text);
        draft.Template.Name.Should().Be(name);
        draft.Template.LanguageCode.Should().Be("tr");
        draft.Template.BodyParams.Should().Equal(bodyParams);

        var body = name switch
        {
            "degisim_bekliyor" => ReturnMessage.ExchangeBody,
            "iade_alindi" => ReturnMessage.RefundBody,
            "iade_hasarli" => ReturnMessage.DamagedBody,
            _ => throw new InvalidOperationException(name),
        };
        (bodyParams.Length == 0 ? body : body.Replace("{{1}}", bodyParams[0], StringComparison.Ordinal))
            .Should().Be(draft.Text);
        return draft;
    }

    [Fact]
    public void Bakiye_Ekleme_Toplam()
    {
        // Başlangıç 0, 1000 − 150 = 850 alacak, değişim: kart toplamı 850.
        Expect(Save([Line(ReturnKind.Exchange)], ourFault: false, balanceBefore: 0m),
            "degisim_bekliyor", Exchange850, "850");

        // Önceki bakiye 200: değişim mesajı eklenen alacağı değil kart toplamını söyler.
        Expect(Save([Line(ReturnKind.Exchange)], ourFault: false, balanceBefore: 200m),
            "degisim_bekliyor",
            "İadeniz alındı. Bakiyeniz 1050 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.", "1050");

        // Bir iade ve bir değişim, başlangıç 0: 2000 − 150 = 1850.
        Expect(Save([Line(ReturnKind.Refund), Line(ReturnKind.Exchange)], ourFault: false, balanceBefore: 0m),
            "degisim_bekliyor",
            "İadeniz alındı. Bakiyeniz 1850 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.", "1850");

        // Hata bizde olan tek değişim: kesinti yok, 1000.
        Expect(Save([Line(ReturnKind.Exchange)], ourFault: true, balanceBefore: 0m),
            "degisim_bekliyor",
            "İadeniz alındı. Bakiyeniz 1000 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.", "1000");

        // Değişimsiz pozitif iadede kart toplamı değil eklenen alacak söylenir.
        Expect(Save([Line(ReturnKind.Refund)], ourFault: false, balanceBefore: 200m),
            "iade_alindi", "İadeniz alındı. Bakiyenize 850 ₺ eklendi.", "850");
    }

    [Fact]
    public void YalnizIptalliTeslim_TaslakYok()
    {
        // İptalli satır alacaksızdır (G07); yalnız iptalli teslimde metin, şablon ve dolayısıyla gönderim yok.
        PricedReturnLine[] cancelled =
        [
            Line(ReturnKind.Refund, cancelled: true),
            Line(ReturnKind.Exchange, cancelled: true),
            Damaged(refund: true, cancelled: true),
            Damaged(refund: false, cancelled: true),
        ];
        foreach (var ourFault in new[] { false, true })
        {
            foreach (var before in new[] { 0m, 200m, -200m })
            {
                foreach (var line in cancelled)
                    Save([line], ourFault, before).Should().BeNull("{0} hata bizde={1}", line, ourFault);

                Save(cancelled, ourFault, before).Should().BeNull();
            }
        }

        ReturnMessage.Build([], new ReturnTotals(0m, 0m, 0m), 0m).Should().BeNull();
    }

    [Fact]
    public void SifirFiyatliIadeVeParaVerilenHasar_AlacaksizTaslakYok()
    {
        // Fiyatı sıfır olan iptalsiz iade ya da parası verilen hasar alacak doğurmaz; parası verilmeyen hasar da
        // yoksa metin seçilmez: "Bakiyenize 0 ₺ eklendi" gönderilmez.
        PricedReturnLine[] zeroPrice =
        [
            Line(ReturnKind.Refund, 0m),
            Line(ReturnKind.Damaged, 0m, refundDamaged: true),
        ];
        foreach (var ourFault in new[] { false, true })
        {
            foreach (var before in new[] { 0m, 200m, -200m })
            {
                foreach (var line in zeroPrice)
                    Save([line], ourFault, before).Should().BeNull("{0} hata bizde={1}", line, ourFault);

                Save(zeroPrice, ourFault, before).Should().BeNull();
            }
        }
    }

    [Fact]
    public void KarisikPaket_BildirilecekSatirlardanTekMetin()
    {
        // İptalli değişim seçimden çıkar: kalan iade için eklenen alacak söylenir, değişim metni seçilmez.
        Expect(Save([Line(ReturnKind.Exchange, cancelled: true), Line(ReturnKind.Refund)], false, 200m),
            "iade_alindi", "İadeniz alındı. Bakiyenize 850 ₺ eklendi.", "850");

        // İade + para verilmeyen hasar + iptalli iade: alacak doğduğu için tek iade metni.
        Expect(Save([Line(ReturnKind.Refund), Damaged(refund: false), Line(ReturnKind.Refund, cancelled: true)],
                false, 0m),
            "iade_alindi", "İadeniz alındı. Bakiyenize 850 ₺ eklendi.", "850");

        // Değişim + para verilmeyen hasar + iptalli hasar: değişim metni, kart toplamıyla.
        Expect(Save([Line(ReturnKind.Exchange), Damaged(refund: false), Damaged(refund: true, cancelled: true)],
                false, 0m),
            "degisim_bekliyor", Exchange850, "850");

        // İptalli iade + para verilmeyen hasar: bildirilecek tek satır hasarlı, alacak yok.
        Expect(Save([Line(ReturnKind.Refund, cancelled: true), Damaged(refund: false)], false, 200m),
            "iade_hasarli", DamagedText);
    }

    [Fact]
    public void Hasar_ParaYanitinaGoreMetin()
    {
        // Para verilmeyen hasar: onaylı hasar metni, parametresiz; hata yanıtı ve bakiye metni değiştirmez.
        foreach (var ourFault in new[] { false, true })
        {
            Expect(Save([Damaged(refund: false)], ourFault, 0m), "iade_hasarli", DamagedText);
            Expect(Save([Damaged(refund: false), Damaged(refund: false)], ourFault, -200m), "iade_hasarli", DamagedText);
        }

        // Para iade edilen hasar normal iade kuralıdır.
        Expect(Save([Damaged(refund: true)], ourFault: false, 0m),
            "iade_alindi", "İadeniz alındı. Bakiyenize 850 ₺ eklendi.", "850");
        Expect(Save([Damaged(refund: true)], ourFault: true, 0m),
            "iade_alindi", "İadeniz alındı. Bakiyenize 1000 ₺ eklendi.", "1000");
    }

    [Fact]
    public void Kurus_VeEksiBakiye_SablonVeKopyaAyniBicim()
    {
        // Kuruşlu tutar iki haneyle ve virgülle, tam tutar kuruşsuz yazılır; şablon parametresi kopyayla aynıdır.
        Expect(Save([Line(ReturnKind.Refund, 850.5m)], ourFault: true, 0m),
            "iade_alindi", "İadeniz alındı. Bakiyenize 850,50 ₺ eklendi.", "850,50");
        Expect(Save([Line(ReturnKind.Refund, 1000.75m)], ourFault: false, 0m),
            "iade_alindi", "İadeniz alındı. Bakiyenize 850,75 ₺ eklendi.", "850,75");
        Expect(Save([Line(ReturnKind.Refund, 0.01m)], ourFault: true, 0m),
            "iade_alindi", "İadeniz alındı. Bakiyenize 0,01 ₺ eklendi.", "0,01");
        Expect(Save([Line(ReturnKind.Exchange)], ourFault: false, 0.25m),
            "degisim_bekliyor",
            "İadeniz alındı. Bakiyeniz 850,25 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.", "850,25");

        // Eksi kart toplamı olduğu gibi söylenir; alacak eklenmiş bakiye sıfıra ya da eksiye düşebilir.
        Expect(Save([Line(ReturnKind.Exchange)], ourFault: false, -1000m),
            "degisim_bekliyor",
            "İadeniz alındı. Bakiyeniz -150 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.", "-150");
        Expect(Save([Line(ReturnKind.Exchange)], ourFault: true, -1000.5m),
            "degisim_bekliyor",
            "İadeniz alındı. Bakiyeniz -0,50 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.", "-0,50");
        Expect(Save([Line(ReturnKind.Exchange)], ourFault: false, -850m),
            "degisim_bekliyor",
            "İadeniz alındı. Bakiyeniz 0 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.", "0");

        // Kuruş altı tutar yuvarlanmaz, reddedilir.
        var totals = new ReturnTotals(1000m, Fee, 850m);
        FluentActions.Invoking(() => ReturnMessage.Build([Line(ReturnKind.Exchange)], totals, 850.005m))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => ReturnMessage.Build(
                [Line(ReturnKind.Refund, 1000.005m)], new ReturnTotals(1000.005m, 0m, 1000.005m), 0m))
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void BirdenCokNot_TekMetin()
    {
        // İki değişim = iki not, tek mesaj: 2000 − 150 = 1850 kart toplamı.
        Expect(Save([Line(ReturnKind.Exchange), Line(ReturnKind.Exchange)], ourFault: false, 0m),
            "degisim_bekliyor",
            "İadeniz alındı. Bakiyeniz 1850 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.", "1850");

        // Üç değişimden biri iptalli: kalan iki not yine tek metin; iptalli satır alacağa katılmaz.
        Expect(Save(
                [Line(ReturnKind.Exchange), Line(ReturnKind.Exchange, cancelled: true), Line(ReturnKind.Exchange)],
                ourFault: true, 100m),
            "degisim_bekliyor",
            "İadeniz alındı. Bakiyeniz 2100 ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.", "2100");
    }

    private sealed record StatusProbe(ReturnMessageStatus? Status);

    [Fact]
    public void ReturnMessageStatus_JsondaYalnizAltiMetin()
    {
        var web = JsonSerializerOptions.Web;
        var names = new[] { "CopyOnly", "Pending", "Claimed", "Sending", "Sent", "Unknown" };
        Enum.GetNames<ReturnMessageStatus>().Should().Equal(names);
        foreach (var name in names)
        {
            var status = Enum.Parse<ReturnMessageStatus>(name);
            JsonSerializer.Serialize(status, web).Should().Be($"\"{name}\"");
            JsonSerializer.Deserialize<ReturnMessageStatus>($"\"{name}\"", web).Should().Be(status);
        }

        JsonSerializer.Serialize(new StatusProbe(ReturnMessageStatus.CopyOnly), web)
            .Should().Be("{\"status\":\"CopyOnly\"}");
        JsonSerializer.Deserialize<StatusProbe>("{\"status\":null}", web)!.Status.Should().BeNull();

        foreach (var json in new[] { "0", "4", "null", "\"\"", "\"sent\"", "\"COPYONLY\"", "\"Copy Only\"" })
        {
            FluentActions.Invoking(() => JsonSerializer.Deserialize<ReturnMessageStatus>(json, web))
                .Should().Throw<JsonException>("{0} kabul edilmemeli", json);
        }
    }
}
