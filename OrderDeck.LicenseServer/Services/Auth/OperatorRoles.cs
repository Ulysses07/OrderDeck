namespace OrderDeck.LicenseServer.Services.Auth;

/// <summary>
/// <c>OperatorUser.Role</c> sütununun kabul ettiği değerler. Y08'den beri bölüm izninin kaynağı rol değil
/// <c>OperatorUser.SectionMask</c>'tır (<see cref="PanelAccessFilter"/>); rol kimlik doğrulamada ve geriye uyumda kalır.
/// <c>owner</c> davetle verilemez — lisans sahibi zaten Customer token'ı taşır,
/// sütunda yalnız tarihsel kayıtlar için durur.
/// </summary>
public static class OperatorRoles
{
    public const string Owner = "owner";
    public const string Staff = "staff";
    public const string Stock = "stock";

    /// <summary>Davetle atanabilir roller.</summary>
    public static bool IsAssignable(string? role) => role is Staff or Stock;
}
