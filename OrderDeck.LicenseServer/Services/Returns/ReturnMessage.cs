using System.Globalization;
using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.WhatsApp;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// Paketin müşteri mesajı: kopyalanabilir <paramref name="Text"/> ve aynı içeriğin Meta şablonu. Kayıt anında bir kez
/// hazırlanır ve pakette sabitlenir; gönderim ve kopya bu içeriği kullanır, not kapanışı ya da bakiye değişimi onu
/// yeniden üretmez.
/// </summary>
public sealed record ReturnMessageDraft(string Text, WhatsAppTemplate Template);

/// <summary>
/// Mesajın gönderileceği beklenen lisans hattı: kayıt anındaki etkin <see cref="WhatsAppAccount"/> kaydının
/// <see cref="WhatsAppAccount.Id"/>, <see cref="WhatsAppAccount.WabaId"/> ve <see cref="WhatsAppAccount.PhoneNumberId"/>
/// değerleri. Gönderen iş üçlüyü gönderimden hemen önce yeniden doğrular; biri değiştiyse çağrı yapılmaz.
/// </summary>
public sealed record ReturnSender(Guid AccountId, string WabaId, string PhoneNumberId);

/// <summary>
/// Paket mesajının gönderim durumu. Telde yalnız tanımlı adlarıyla metin olarak geçer. Mesajsız pakette durum boş kalır.
/// Kolon <c>tinyint</c>; değerler kalıcıdır, değişmez.
/// </summary>
[JsonConverter(typeof(ReturnEnumJsonConverter<ReturnMessageStatus>))]
public enum ReturnMessageStatus : byte
{
    /// <summary>Hat yok, değişti ya da gönderim kesin reddedildi: sahip metni kopyalayıp kendisi gönderir.</summary>
    CopyOnly = 0,

    /// <summary>Hat var; kesinleşmiş mesaj gönderim işini bekliyor.</summary>
    Pending = 1,

    /// <summary>Bir çalışan mesajı süreli sahiplendi.</summary>
    Claimed = 2,

    /// <summary>Dış çağrı başlamak üzere ya da sürüyor.</summary>
    Sending = 3,

    /// <summary>Sağlayıcı mesajı kabul etti.</summary>
    Sent = 4,

    /// <summary>Gönderimin sonucu bilinmiyor; kendiliğinden tekrar yollanmaz.</summary>
    Unknown = 5,
}

/// <summary>
/// Paketin müşteri mesajı (iade planı 2026-12-16 G09). Saf hesaptır: veritabanı, not durumu ya da hat okumaz.
/// Üç metin sahip onaylıdır (16.12).
/// </summary>
public static class ReturnMessage
{
    /// <summary>Şablonların Meta dil kodu.</summary>
    public const string LanguageCode = "tr";

    /// <summary>Değişim içeren paket: kayıt anındaki kart toplamı.</summary>
    public const string ExchangeTemplate = "degisim_bekliyor";

    /// <summary>Değişimsiz, alacak doğuran paket: eklenen alacak.</summary>
    public const string RefundTemplate = "iade_alindi";

    /// <summary>Değişimsiz, alacaksız, parası verilmeyen hasarlı satır içeren paket.</summary>
    public const string DamagedTemplate = "iade_hasarli";

    /// <summary><see cref="ExchangeTemplate"/> gövdesi; <c>{{1}}</c> kart toplamıdır.</summary>
    public const string ExchangeBody =
        "İadeniz alındı. Bakiyeniz {{1}} ₺. Yeni bedeniniz bir sonraki gönderinizle gelecek.";

    /// <summary><see cref="RefundTemplate"/> gövdesi; <c>{{1}}</c> eklenen alacaktır.</summary>
    public const string RefundBody = "İadeniz alındı. Bakiyenize {{1}} ₺ eklendi.";

    /// <summary><see cref="DamagedTemplate"/> gövdesi; parametresizdir.</summary>
    public const string DamagedBody =
        "İadeniz teslim alındı. Ürün hasarlı geldiği için iade tutarı yatırılmadı.";

    private const string Placeholder = "{{1}}";

    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>
    /// Paketin tek mesajını seçer. İptalli satırlar alacaksızdır (<see cref="ReturnPricing.Calculate"/>) ve seçime
    /// girmez; bildirilecek satır kalmazsa taslak yoktur (metin, şablon ve gönderim durumu boş kalır). Kalan satırlarda
    /// değişim varsa <paramref name="cardBalance"/>, yoksa alacak pozitifse eklenen <see cref="ReturnTotals.Credit"/>
    /// söylenir; alacaksız pakette parası verilmeyen hasarlı satır onaylı hasar metnini seçer. Şablon parametresi ve
    /// kopya aynı tr-TR tutar biçimindendir: tam tutar kuruşsuz ("850"), kuruşlu tutar iki haneyle ("850,50"), eksi
    /// işaretiyle; kuruş altı tutar yuvarlanmaz, <see cref="ArgumentOutOfRangeException"/> verir.
    /// </summary>
    /// <param name="lines">Paketin satır kararları (<see cref="ReturnPricing.Calculate"/> girdisi).</param>
    /// <param name="totals">Aynı satırların <see cref="ReturnPricing.Calculate"/> sonucu.</param>
    /// <param name="cardBalance">Kayıt anındaki kart toplamı, bu paketin alacağı dahil.</param>
    public static ReturnMessageDraft? Build(
        IReadOnlyList<PricedReturnLine> lines, ReturnTotals totals, decimal cardBalance)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(totals);

        var notified = lines.Where(line => !line.Cancelled).ToList();
        if (notified.Count == 0)
            return null;

        if (notified.Any(line => line.Kind == ReturnKind.Exchange))
            return Draft(ExchangeTemplate, ExchangeBody, Lira(cardBalance));

        if (totals.Credit > 0m)
            return Draft(RefundTemplate, RefundBody, Lira(totals.Credit));

        if (notified.Any(line => line.Kind == ReturnKind.Damaged && line.RefundDamaged == false))
            return Draft(DamagedTemplate, DamagedBody, amount: null);

        return null;
    }

    private static ReturnMessageDraft Draft(string name, string body, string? amount)
        => amount is null
            ? new ReturnMessageDraft(body, new WhatsAppTemplate(name, LanguageCode, []))
            : new ReturnMessageDraft(
                body.Replace(Placeholder, amount, StringComparison.Ordinal),
                new WhatsAppTemplate(name, LanguageCode, [amount]));

    private static string Lira(decimal value)
    {
        if (decimal.Round(value, 2) != value)
            throw new ArgumentOutOfRangeException(nameof(value), value, "Tutar kuruş altı taşıyamaz.");

        return value == 0m ? "0" : value.ToString(value == decimal.Truncate(value) ? "0" : "0.00", Tr);
    }
}
