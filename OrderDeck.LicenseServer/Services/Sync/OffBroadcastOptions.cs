namespace OrderDeck.LicenseServer.Services.Sync;

/// <summary>
/// Yayın dışı satışın ("Ürün ekle") sunucu ayarları — <c>OffBroadcast</c> bölümü (plan 2026-12-18 D05, tasarım §6
/// "Eski masaüstü uyumu"). Prod'da compose ortamından gelir (<c>OffBroadcast__MinClientVersion</c>).
/// </summary>
public sealed class OffBroadcastOptions
{
    public const string Section = "OffBroadcast";

    /// <summary>
    /// Yayın dışı oturumu tanıyan ilk masaüstü sürümü; sürüm yayımlanıp bütün bilgisayarlar güncellenince sahip yazar.
    /// Boş = tanımsız: <c>add-sale</c> iki girişte de 409 <c>off-broadcast-not-ready</c> alır
    /// (<see cref="OffBroadcastGate"/>, kapalı-hata). Masaüstünden gelen <c>add-sale</c> ayrıca istemcinin
    /// <c>User-Agent</c>'taki sürümünün bu değeri karşılamasını ister (409 <c>client-update-required</c>).
    /// Ayrıştırılamayan değer de tanımsız sayılır; bkz. <see cref="ParseMinClientVersion"/>.
    /// </summary>
    public string? MinClientVersion { get; set; }

    /// <summary>Alt sınırın ayrıştırılmış hâli; boş ya da ayrıştırılamıyorsa null (kapı kapalı).</summary>
    public ClientVersion? ParseMinClientVersion() => ClientVersion.Parse(MinClientVersion);
}
