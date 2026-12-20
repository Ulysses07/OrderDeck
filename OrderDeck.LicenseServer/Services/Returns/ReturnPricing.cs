using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// Paket başına tek iade alacağı (iade planı 2026-12-16 G07, tasarım §3.3 ve 16.12 akşam revizyonu). Saf hesaptır:
/// veritabanı okumaz, kayıt gerektirmez.
/// </summary>
public static class ReturnPricing
{
    /// <summary>G23’ü geçen satırın liste ve kayıttaki matrahı (20.12 sahip kararı).
    /// Düzeltme varsa siparişin son fiyatı geçerlidir. İptal borcu zaten düşürmüştür.</summary>
    public static decimal EligibleAmount(Order order) => order.CancelledAt is null ? order.Price : 0m;

    /// <summary>Satır tutarı ya da toplam <see cref="PaymentRequestRules.IsMoney"/> sınırının dışında.</summary>
    public const string CodeInvalidAmount = "invalid-amount";

    /// <summary>Dönüş ücreti eksik, tutar biçiminde değil ya da matraha eşit veya ondan yüksek.</summary>
    public const string CodeInvalidFee = "invalid-fee";

    /// <summary>Hasarlı satırda "Para iade edilsin mi?" yanıtı eksik ya da hasarlı olmayan satırda dolu.</summary>
    public const string CodeInvalidDamageAnswer = "invalid-damage-answer";

    /// <summary>
    /// Matrah, iptal edilmemiş satırların hak edilen tutarlarının toplamıdır; hasarlı satır yalnız para yanıtı Evet ise
    /// katılır. İptal her iki yanıta da üstün gelir. Hata bizdeyse ya da matrah 0 ise kesinti yoktur; aksi halde
    /// <paramref name="fee"/> zorunludur, paket başına bir kez düşer ve matrahtan küçük olmalıdır. Tutarlar
    /// yuvarlanmaz: kuruş altı ya da decimal(18,2) dışı girdi ve toplam <see cref="InvalidReturnException"/> verir.
    /// </summary>
    public static ReturnTotals Calculate(IReadOnlyList<PricedReturnLine> lines, bool ourFault, decimal? fee)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (fee is not null && !PaymentRequestRules.IsMoney(fee))
            throw new InvalidReturnException(CodeInvalidFee);

        var original = 0m;
        foreach (var line in lines)
        {
            ArgumentNullException.ThrowIfNull(line, nameof(lines));
            if (!PaymentRequestRules.IsMoney(line.EligibleAmount))
                throw new InvalidReturnException(CodeInvalidAmount);

            var earnsCredit = line.Kind switch
            {
                ReturnKind.Refund or ReturnKind.Exchange => line.RefundDamaged is null
                    ? true
                    : throw new InvalidReturnException(CodeInvalidDamageAnswer),
                ReturnKind.Damaged => line.RefundDamaged
                    ?? throw new InvalidReturnException(CodeInvalidDamageAnswer),
                _ => throw new ArgumentOutOfRangeException(nameof(lines), line.Kind, "Tanımsız iade türü."),
            };
            if (line.Cancelled || !earnsCredit)
                continue;

            original += line.EligibleAmount;
            if (original > PaymentRequestRules.MaxAmount)
                throw new InvalidReturnException(CodeInvalidAmount);
        }

        if (ourFault || original == 0m)
            return new ReturnTotals(original, 0m, original);

        if (fee is not { } returnFee || returnFee >= original)
            throw new InvalidReturnException(CodeInvalidFee);

        return new ReturnTotals(original, returnFee, original - returnFee);
    }
}
