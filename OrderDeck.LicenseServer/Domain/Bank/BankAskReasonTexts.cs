using System.Globalization;

namespace OrderDeck.LicenseServer.Domain.Bank;

/// <summary>
/// Sorma nedenlerinin metinleri (banka havalesi spec'i 2026-10-10 §5.2, birebir; S3a planı Karar 7). Metni sunucu üretir; panel
/// ve WPF aynı metni gösterir. Bayrak durumu hiçbir zaman neden değildir, metni yoktur.
/// <para><b>Değişkenler.</b> <c>AmountMismatch</c>'te X istenen (tek uygun beklentinin kalanı, değerlendirme olayının
/// <c>DetailsJson.requested</c>'ı), Y gelen (havalenin tutarı); tutarlar tr-TR, iki ondalık ("380,00 ₺"), iş parçacığının
/// kültüründen bağımsız. X bilinmiyorsa (olayda <c>requested</c> yoksa) metin X'siz, enum özetindeki tanım; bu metin §5.2'de ve
/// planda yok: değerlendirme X'i olaya yazar (Karar 7), X'siz metin liste düşmesin diye yalnız savunmadır.
/// <c>ReceiptOtherCustomer</c>'da dekontun müşterisinin gösterilen tanıtıcısı (<see cref="CustomerHandle.For"/>: kullanıcı adı,
/// YouTube kanal kimlikli müşteride <c>@handle</c>; kanal kimliği metne girmez); metin ada ek getirmez (sabit <c>'nin</c> eki ünsüzle
/// biten adda ses uyumunu bozardı), ad bilinmiyorsa "Başka bir müşterinin dekontuyla aynı tutar". Öbür kodlar değişken okumaz.</para>
/// <para><c>TooOld</c>'un "3 gün"ü kuralın <c>BankAutoApproveRule.MaxAge</c>'idir; biri değişirse öbürü de değişir.</para>
/// </summary>
public static class BankAskReasonTexts
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>Kodun §5.2 metni (X'siz <c>AmountMismatch</c> dışında: o §5.2'de yok, sınıf özeti). Tanımsız kod (kapalı kümenin
    /// dışı) <see cref="ArgumentOutOfRangeException"/> atar; <see cref="BankAskReasons.Parse"/> böyle kod döndürmez.</summary>
    /// <param name="reason">Sorma nedeni.</param>
    /// <param name="requested">Yalnız <c>AmountMismatch</c>: istenen tutar (X).</param>
    /// <param name="amount">Yalnız <c>AmountMismatch</c>: havalenin tutarı (Y).</param>
    /// <param name="receiptUsername">Yalnız <c>ReceiptOtherCustomer</c>: dekontun müşterisinin gösterilen tanıtıcısı (çağıran
    /// <see cref="CustomerHandle.For"/>'dan verir; saklanan kullanıcı adı değil).</param>
    public static string Text(BankAskReason reason, decimal? requested, decimal amount, string? receiptUsername) => reason switch
    {
        BankAskReason.UsernameOnly => "Öneri yalnız açıklamadaki kullanıcı adına dayanıyor",
        BankAskReason.NameOnly => "Öneri yalnız ad benzerliğine dayanıyor",
        BankAskReason.IbanNotConfirmed => "Bu IBAN bu müşteri için havale onayıyla henüz onaylanmadı",
        BankAskReason.IbanShared => "Bu IBAN'dan birden çok müşteri ödeme yaptı",
        BankAskReason.IbanOtherCustomer => "Bu IBAN başka bir müşteriye kayıtlı, açıklamadaki kullanıcı adı farklı",
        BankAskReason.IbanDisputed => "Bu IBAN için daha önce \"Hayır\" ya da geri alma var",
        BankAskReason.IbanHashUnverified => "Gönderen IBAN'ı tam gelmedi; bu havaleden öğrenilemez",
        BankAskReason.CustomerNotCanonical => "Önerilen müşteri birleştirilmiş ya da silinmiş",
        BankAskReason.NoExpectation => "Açık istek yok ya da istenen tutar bilinmiyor",
        BankAskReason.AmountMismatch => requested is { } x
            ? $"İstenen {Money(x)} ₺, gelen {Money(amount)} ₺"
            : "İstenen tutar ile gelen tutar farklı",
        BankAskReason.AmbiguousExpectations => "Açık isteklerden hangisinin ödendiği belirsiz",
        BankAskReason.ExpectationUnreliable => "İstek kaydı güvenilir değil (sonucu bilinmeyen gönderim, genel toplam isteği, sonradan "
            + "değişen sipariş ya da bir kısmı ödenmiş görünen istek)",
        BankAskReason.RequestInProgress => "Bu kişiye şu anda ödeme isteği gönderiliyor",
        BankAskReason.SalesSyncNotReady => "Satış senkronu kapalı ya da bir bilgisayar güncel değil",
        BankAskReason.PendingReceipt => "Aynı tutarda bekleyen dekont var",
        BankAskReason.UnlinkedApprovedPayment =>
            "Bu müşteride (ya da müşterisi bilinmeyen) havaleye ya da isteğe bağlanmamış onaylı ödeme var",
        BankAskReason.ReceiptOtherCustomer => string.IsNullOrWhiteSpace(receiptUsername)
            ? "Başka bir müşterinin dekontuyla aynı tutar"
            : $"{receiptUsername} adlı müşterinin dekontuyla aynı tutar",
        BankAskReason.TooOld => "Havale 3 günden eski",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    private static string Money(decimal value) => value.ToString("N2", Tr);
}
