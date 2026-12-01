using System.Globalization;
using FluentAssertions;
using OrderDeck.LicenseServer.Domain.Bank;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Domain;

/// <summary>
/// Sorma nedenlerinin metinleri (banka havalesi spec'i 2026-10-10 §5.2; S3a planı Karar 7, Görev 8). Beklenen metinler tasarımın
/// tablosundan harfi harfine kopyalandı: metni sunucu üretir, panel ve WPF aynısını gösterir. Tek istisna X'siz
/// <c>AmountMismatch</c> metni (<see cref="AmountMismatch_tutarlari_tr_TR_iki_ondalikla"/>): tabloda ve planda yok.
/// </summary>
public sealed class BankAskReasonTextsTests
{
    /// <summary>§5.2'nin tablosu, sırasıyla. Değişkenli iki satır: istenen 380, gelen 280, dekontun müşterisi <c>ornek_hesap</c>.</summary>
    private static readonly Dictionary<BankAskReason, string> Section52 = new()
    {
        [BankAskReason.UsernameOnly] = "Öneri yalnız açıklamadaki kullanıcı adına dayanıyor",
        [BankAskReason.NameOnly] = "Öneri yalnız ad benzerliğine dayanıyor",
        [BankAskReason.IbanNotConfirmed] = "Bu IBAN bu müşteri için havale onayıyla henüz onaylanmadı",
        [BankAskReason.IbanShared] = "Bu IBAN'dan birden çok müşteri ödeme yaptı",
        [BankAskReason.IbanOtherCustomer] = "Bu IBAN başka bir müşteriye kayıtlı, açıklamadaki kullanıcı adı farklı",
        [BankAskReason.IbanDisputed] = "Bu IBAN için daha önce \"Hayır\" ya da geri alma var",
        [BankAskReason.IbanHashUnverified] = "Gönderen IBAN'ı tam gelmedi; bu havaleden öğrenilemez",
        [BankAskReason.CustomerNotCanonical] = "Önerilen müşteri birleştirilmiş ya da silinmiş",
        [BankAskReason.NoExpectation] = "Açık istek yok ya da istenen tutar bilinmiyor",
        [BankAskReason.AmountMismatch] = "İstenen 380,00 ₺, gelen 280,00 ₺",
        [BankAskReason.AmbiguousExpectations] = "Açık isteklerden hangisinin ödendiği belirsiz",
        [BankAskReason.ExpectationUnreliable] = "İstek kaydı güvenilir değil (sonucu bilinmeyen gönderim, genel toplam isteği, sonradan "
            + "değişen sipariş ya da bir kısmı ödenmiş görünen istek)",
        [BankAskReason.RequestInProgress] = "Bu kişiye şu anda ödeme isteği gönderiliyor",
        [BankAskReason.SalesSyncNotReady] = "Satış senkronu kapalı ya da bir bilgisayar güncel değil",
        [BankAskReason.PendingReceipt] = "Aynı tutarda bekleyen dekont var",
        [BankAskReason.UnlinkedApprovedPayment] = "Bu müşteride (ya da müşterisi bilinmeyen) havaleye ya da isteğe bağlanmamış onaylı ödeme var",
        [BankAskReason.ReceiptOtherCustomer] = "ornek_hesap adlı müşterinin dekontuyla aynı tutar",
        [BankAskReason.TooOld] = "Havale 3 günden eski",
    };

    /// <summary>Kapalı kümenin her kodunun metni var ve §5.2 ile birebir; değişkenler yalnız kendi satırlarına girer.</summary>
    [Fact]
    public void Her_kodun_metni_tasarimin_5_2_tablosuyla_birebir()
    {
        Section52.Keys.Should().BeEquivalentTo(Enum.GetValues<BankAskReason>(), "§5.2 kapalı küme: her kodun metni var");

        foreach (var (reason, text) in Section52)
            BankAskReasonTexts.Text(reason, requested: 380m, amount: 280m, receiptUsername: "ornek_hesap")
                .Should().Be(text, $"{reason} metni §5.2'dekiyle aynı olmalı");
    }

    /// <summary><c>AmountMismatch</c> "İstenen {X} ₺, gelen {Y} ₺": X tek uygun beklentinin kalanı (olayın <c>requested</c>'ı), Y
    /// havalenin tutarı; tr-TR, iki ondalık, iş parçacığının kültüründen bağımsız. X bilinmiyorsa (olayda yoksa) metin X'siz; o
    /// metin §5.2'de ve planda yok, planın iddialarına ektir (yalnız savunma, <see cref="BankAskReasonTexts"/> özeti).</summary>
    [Fact]
    public void AmountMismatch_tutarlari_tr_TR_iki_ondalikla()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            BankAskReasonTexts.Text(BankAskReason.AmountMismatch, requested: 380m, amount: 280m, receiptUsername: null)
                .Should().Be("İstenen 380,00 ₺, gelen 280,00 ₺");
            BankAskReasonTexts.Text(BankAskReason.AmountMismatch, requested: null, amount: 280m, receiptUsername: null)
                .Should().Be("İstenen tutar ile gelen tutar farklı");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>Karar 7: <c>ReceiptOtherCustomer</c> dekontun müşterisinin kullanıcı adını ek getirmeden yazar (sabit <c>'nin</c> eki
    /// ünsüzle biten adda ses uyumunu bozardı); kullanıcı adı yoksa "Başka bir müşterinin dekontuyla aynı tutar".</summary>
    [Fact]
    public void ReceiptOtherCustomer_kullanici_adi_eksiz_yoksa_baska_bir_musteri()
    {
        BankAskReasonTexts.Text(BankAskReason.ReceiptOtherCustomer, requested: null, amount: 280m, receiptUsername: "ornek_hesap")
            .Should().Be("ornek_hesap adlı müşterinin dekontuyla aynı tutar");

        foreach (var unknown in new string?[] { null, "", "  " })
            BankAskReasonTexts.Text(BankAskReason.ReceiptOtherCustomer, requested: null, amount: 280m, receiptUsername: unknown)
                .Should().Be("Başka bir müşterinin dekontuyla aynı tutar", $"kullanıcı adı '{unknown}' bilinmiyor sayılır");
    }
}
