using System.Security.Claims;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Havale uçlarını çağıran (banka havalesi spec'i 2026-10-10 §2.6, §11.1; S3a planı Görev 15, 17): olay satırının aktörü, personel
/// Id'si ve yüzeyi. Okuma denetimi (<c>ListViewed</c>, Karar 18) ve karar olayları (decline, dismiss, restore) aynı kuralla yazar;
/// kararın yüzeyi satırın <c>DecidedVia</c>'sı da olur.
/// </summary>
/// <param name="Kind">Personel <see cref="BankDecisionActorKind.Staff"/>, sahip <see cref="BankDecisionActorKind.Owner"/> (WPF tenant
/// jetonuyla çağırır, kararı sahibindir).</param>
/// <param name="OperatorId">Personelin Id'si (<see cref="TenantClaims.GetOperatorId"/>); sahipte boş.</param>
/// <param name="Surface">Personel hep <see cref="BankDecisionSurface.Panel"/>; sahip User-Agent'ında WPF sürümü varsa
/// <see cref="BankDecisionSurface.Wpf"/>, yoksa <see cref="BankDecisionSurface.Panel"/>.</param>
public sealed record BankActor(BankDecisionActorKind Kind, Guid? OperatorId, BankDecisionSurface Surface)
{
    /// <summary>İsteğin aktörü: operatör jetonu personeldir (stok personeli uçlara hiç giremez), değilse sahiptir; sahibin yüzeyi
    /// User-Agent'taki WPF sürümünden (<see cref="ClientVersion.RawFromUserAgent"/>, etkinleştirmenin ayrıştırıcısı).</summary>
    public static BankActor From(ClaimsPrincipal user, string? userAgent) =>
        user.IsOperator()
            ? new BankActor(BankDecisionActorKind.Staff, user.GetOperatorId(), BankDecisionSurface.Panel)
            : new BankActor(BankDecisionActorKind.Owner, null,
                ClientVersion.RawFromUserAgent(userAgent) is null ? BankDecisionSurface.Panel : BankDecisionSurface.Wpf);
}

/// <summary>Karar ucunun sonucunun türü (banka havalesi spec'i 2026-10-10 §3 "Jeton, requestId ve 409"; S3a planı Görev 17, Karar 3,
/// 6, 16): uç onu HTTP yanıtına çevirir.</summary>
public enum BankDecisionReplyKind
{
    /// <summary>Karar yazıldı ya da aynı <c>requestId</c>'nin ilk yanıtı (200; yinelenen istek hiçbir şey yazmaz).</summary>
    Ok,

    /// <summary>Gönderilen revizyon güncel değil ve satır <c>Awaiting</c> değil: karar başka yerde verildi (409
    /// <c>already-decided</c>; uzantılar kararın ne olduğu, revizyonu, nerede ve ne zaman verildiği).</summary>
    AlreadyDecided,

    /// <summary>Revizyon güncel değil ve satır <c>Awaiting</c> (revizyonu sistem artırdı), geçersiz geçiş, karar katmanına girmemiş
    /// satır ya da iki denemede de eşzamanlı yazı (409 <c>stale</c>): liste yenilenir, "başka yerde yanıtlandı" denmez.</summary>
    Stale,

    /// <summary>Lisans <c>stopped</c> (409 <c>matching-stopped</c>; KVKK K-6).</summary>
    MatchingStopped,

    /// <summary>Lisans <c>off</c> (409 <c>questions-off</c>).</summary>
    QuestionsOff,

    /// <summary>Hareket yok ya da banka lisansında değil (404, Karar 16).</summary>
    NotFound,
}

/// <summary>Karar ucunun sonucu (<c>BankPaymentDecisionService.DeclineAsync</c>, <c>DismissAsync</c>, <c>RestoreAsync</c>).</summary>
/// <param name="Kind">Sonucun türü.</param>
/// <param name="Decision"><see cref="BankDecisionReplyKind.Ok"/>'ta yazılan karar (yinelenen istekte ilk yanıtınki),
/// <see cref="BankDecisionReplyKind.AlreadyDecided"/>'da satırın kararı; öbürlerinde boş.</param>
/// <param name="DecisionRevision">Kararla aynı kuralla: yeni ya da satırın revizyonu.</param>
/// <param name="DecidedVia">Kararın verildiği yer (satırın <c>DecidedVia</c>'sı ya da ilk yanıtın olayının yüzeyi).</param>
/// <param name="DecidedAt">Kararın anı: hareketin son karar olayından (Karar 5; satırın <c>DecidedAt</c>'i dekont ya da elle bağın
/// anıdır, insan kararları onu yazmaz).</param>
public sealed record BankDecisionReply(BankDecisionReplyKind Kind, PaymentMatchDecision? Decision, int? DecisionRevision,
    BankDecisionSurface? DecidedVia, DateTimeOffset? DecidedAt);
