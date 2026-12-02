using System.Security.Claims;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Havale uçlarını çağıran (banka havalesi spec'i 2026-10-10 §2.6, §11.1; S3a planı Görev 15): olay satırının aktörü, personel Id'si
/// ve yüzeyi. Okuma denetimi (<c>ListViewed</c>, Karar 18) ve karar olayları (Görev 17) aynı kuralla yazar.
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
