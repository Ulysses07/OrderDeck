using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Müşteri aramasının bir sonucu (<see cref="BankCustomerSearch"/>): "kullanıcı adı · ad · platform" ve seçim için kimlik
/// (asıl kayıt). Yöneticinin arama yanıtı bunu olduğu gibi yazar (Id tireli); panelin seçicisi Id'yi hex'e çevirir
/// (<c>BankCustomerHitDto</c>).</summary>
/// <param name="Name">Ad soyad; boşsa görünen ad.</param>
public sealed record BankCustomerHit(Guid Id, string Username, string? Name, string Platform);

/// <summary>
/// Havalenin müşteri araması, iki yüzeyin ortak gövdesi (banka havalesi spec'i 2026-10-10 §6 <c>POST customers</c>; S3a planı
/// Görev 16): yöneticinin elle eşle kutusu (<c>BankaEslestirme</c> sayfası; lisansı hareketten türetir) ve panelin "Başka müşteri"
/// seçicisi (<c>PanelBankTransfersController</c>; panel lisansı). Lisansı ve en çok sonucu çağıran verir.
/// <para>Yalnız lisansın silinmemiş asıl kayıtları aranır (birleştirilmiş kopyalar sorgu süzgeciyle dışarıda). Eşleme
/// <see cref="BankTextNormalizer"/>'la (eşleştiricinin normalleştirmesi: Türkçe karakter, büyük/küçük harf, ayraç farkı yok):
/// sorgunun her parçası kullanıcı adında, ad soyadda ya da görünen adda geçmeli. Kural Türkçe katlama istediği için SQL'de değil
/// bellekte koşar — <see cref="PaymentMatcher"/> da lisansın müşterilerini böyle okur. Sıra: kullanıcı adı sorguyla başlayanlar,
/// sonra kullanıcı adında geçenler, sonra adda geçenler; her grupta kullanıcı adına, platforma ve Id'ye göre. Normalleşmiş sorgu
/// <see cref="MinQueryLength"/> karakterden kısaysa boş.</para>
/// <para>Salt okunur ve izlemesizdir. Sorgu da sonuç da günlüğe yazılmaz; iki yüzey de POST'tur, ad parçası URL'ye (dolayısıyla
/// erişim günlüğüne) girmez.</para>
/// </summary>
public static class BankCustomerSearch
{
    /// <summary>En kısa sorgu, normalleştirilmiş harf/rakam sayısıyla (<see cref="BankTextNormalizer"/>): "@a" ya da "z." tek
    /// harftir, lisansın yarısını getirirdi.</summary>
    public const int MinQueryLength = 2;

    /// <summary>Lisansın müşterilerinde arama (sınıf özeti), en çok <paramref name="max"/> sonuç.</summary>
    public static async Task<IReadOnlyList<BankCustomerHit>> SearchAsync(LicenseDbContext db, Guid licenseId, string? q,
        int max, CancellationToken ct)
    {
        var query = BankTextNormalizer.Tokenize(q);
        if (query.Joined.Length < MinQueryLength) return [];

        var rows = await db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.LicenseId == licenseId && c.PurgedAt == null)
            .Select(c => new { c.Id, c.Username, c.FullName, c.DisplayName, c.Platform }).ToListAsync(ct);
        var hits = new List<(int Rank, BankCustomerHit Hit)>();
        foreach (var r in rows)
        {
            var username = BankTextNormalizer.Tokenize(r.Username).Joined;
            int rank;
            if (username.StartsWith(query.Joined, StringComparison.Ordinal)) rank = 0;
            else if (query.Tokens.All(t => username.Contains(t, StringComparison.Ordinal))) rank = 1;
            else
            {
                var fullName = BankTextNormalizer.Tokenize(r.FullName).Joined;
                var displayName = BankTextNormalizer.Tokenize(r.DisplayName).Joined;
                if (!query.Tokens.All(t => username.Contains(t, StringComparison.Ordinal)
                        || fullName.Contains(t, StringComparison.Ordinal) || displayName.Contains(t, StringComparison.Ordinal)))
                    continue;
                rank = 2;
            }
            hits.Add((rank, new BankCustomerHit(r.Id, r.Username,
                string.IsNullOrWhiteSpace(r.FullName) ? r.DisplayName : r.FullName, r.Platform)));
        }
        return hits
            .OrderBy(h => h.Rank).ThenBy(h => h.Hit.Username, StringComparer.Ordinal)
            .ThenBy(h => h.Hit.Platform, StringComparer.Ordinal).ThenBy(h => h.Hit.Id)
            .Take(max).Select(h => h.Hit).ToList();
    }
}
