using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Müşteri aramasının bir sonucu (<see cref="BankCustomerSearch"/>): "tanıtıcı · ad · platform" ve seçim için kimlik
/// (asıl kayıt). Yöneticinin arama yanıtı bunu olduğu gibi yazar (Id tireli); panelin seçicisi Id'yi hex'e çevirir
/// (<c>BankCustomerHitDto</c>).</summary>
/// <param name="Username">Gösterilen tanıtıcı (<see cref="CustomerHandle.For"/>), saklanan kullanıcı adı değil: YouTube kanal
/// kimliğiyle kayıtlı müşteride görünen ad (<c>@handle</c>), öbür müşterilerde kullanıcı adının kendisi. Yalnız ekrana basılır;
/// seçim <paramref name="Id"/> ile yapılır.</param>
/// <param name="Name">Ad soyad; boşsa görünen ad. YouTube kanal kimliğiyle kayıtlı müşteride tanıtıcının aynısıysa boş
/// (<see cref="BankCustomerSearch.SameText"/>): tanıtıcı zaten o addır, istemciler ikisini yan yana basar.</param>
public sealed record BankCustomerHit(Guid Id, string Username, string? Name, string Platform);

/// <summary>
/// Havalenin müşteri araması, iki yüzeyin ortak gövdesi (banka havalesi spec'i 2026-10-10 §6 <c>POST customers</c>; S3a planı
/// Görev 16): yöneticinin elle eşle kutusu (<c>BankaEslestirme</c> sayfası; lisansı hareketten türetir) ve panelin "Başka müşteri"
/// seçicisi (<c>PanelBankTransfersController</c>; panel lisansı). Lisansı ve en çok sonucu çağıran verir.
/// <para>Yalnız lisansın silinmemiş asıl kayıtları aranır (birleştirilmiş kopyalar sorgu süzgeciyle dışarıda). Eşleme
/// <see cref="BankTextNormalizer"/>'la (eşleştiricinin normalleştirmesi: Türkçe karakter, büyük/küçük harf, ayraç farkı yok):
/// sorgunun her parçası tanıtıcıda, ad soyadda ya da görünen adda geçmeli. Kural Türkçe katlama istediği için SQL'de değil
/// bellekte koşar — <see cref="PaymentMatcher"/> da lisansın müşterilerini böyle okur. Sıra: tanıtıcısı sorguyla başlayanlar,
/// sonra tanıtıcısında geçenler, sonra adda geçenler. <b>Sıra</b> her grupta Ordinal: kanal kimliği olmayan satırlar ham kullanıcı
/// adıyla (kendi aralarında bu işten önceki sıra aynen), kanal kimlikli satır kırpılmış, baştaki <c>@</c>'i atılmış handle'ıyla araya
/// girer (<c>@</c>'li handle'lar öbür platformların önüne geçmez); sonra tanıtıcıya, platforma ve Id'ye göre.
/// Normalleşmiş sorgu <see cref="MinQueryLength"/> karakterden kısaysa boş.</para>
/// <para><b>Tanıtıcı</b> gösterilen addır (<see cref="CustomerHandle.For"/>; ortak sözleşme 2026-12-19): kullanıcı adı, YouTube kanal
/// kimliğiyle (<c>UC…</c>) kayıtlı müşteride ise görünen ad (<c>@handle</c>). Kanal kimliği eşleşmeye ve sıraya parça olarak girmez:
/// "uc" yazan herkese lisansın bütün YouTube müşterilerini getirir, sahibin görmediği bir değere göre sıralardı. Tek istisna
/// kimliğin TAMAMIDIR (veritabanından kopyalanıp yapıştırılan kanal kimliği o müşteriyi bulur; ad eşleşmesi sayılır).</para>
/// <para><b>Kimlik biçimindeki ad</b> (sözleşmenin eki ve Ek 2): kanal kimlikli satırda görünen ad ya da ad soyad da kanal kimliği
/// biçimindeyse (<see cref="CustomerHandle.ReadableName"/>) boş sayılır: eşleşmeye girmez ("uc" onu getirmez) ve <c>name</c>
/// olarak tele çıkmaz. Hiçbir adı kalmayan satırın tanıtıcısı yer tutucudur (<c>YouTube …XXXX</c>): eşleşmeye yalnız son dört
/// karakteri girer ("you", "tube" adsız bütün YouTube müşterilerini getirmez); sırada yer tutucunun kendisi durur.</para>
/// <para><b>Ad</b> (<c>name</c>) ad soyaddır, boşsa görünen ad. Kanal kimlikli müşteride tanıtıcı da görünen addır: ad tanıtıcıyla
/// aynı metni taşıyorsa (<see cref="SameText"/>) boş döner, yoksa kurulu panel "@handle [YT] @handle", masaüstü "@handle · @handle ·
/// youtube" basardı. Farklıysa (ad soyad) aynen kalır. Yalnız kanal kimlikli YouTube satırında: öbür platformların çıktısı
/// değişmez (orada ad kullanıcı adının aynısı olsa da dolu döner).</para>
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
        var hits = new List<(int Rank, string SortKey, BankCustomerHit Hit)>();
        foreach (var r in rows)
        {
            // Eşleşme ve sıra gösterilen tanıtıcı üstünden (sınıf özeti, "Tanıtıcı"): kanal kimlikli satırda görünen ad.
            var channelId = CustomerHandle.IsYouTubeChannelId(r.Platform, r.Username);
            // Kanal kimlikli satırda kimlik biçimindeki ad boş sayılır (sınıf özeti, "Kimlik biçimindeki ad"): ne eşleşir ne tele çıkar.
            var rowDisplayName = channelId ? CustomerHandle.ReadableName(r.DisplayName) : r.DisplayName;
            var rowFullName = channelId ? CustomerHandle.ReadableName(r.FullName) : r.FullName;
            var handle = CustomerHandle.For(r.Platform, r.Username, r.DisplayName, r.FullName);
            // Sıra anahtarı (sınıf özeti, "Sıra"): öbür platformlarda ham kullanıcı adı (işten önceki sıra aynen), kanal kimlikli
            // satırda @'siz handle.
            var sortKey = channelId ? Bare(handle) : r.Username;
            // Adsız kanal kimliğinin tanıtıcısı yer tutucudur ("YouTube …XXXX"): yalnız son dört karakteri eşleşir.
            var placeholder = channelId && rowDisplayName is null && rowFullName is null;
            var username = placeholder
                ? BankTextNormalizer.Tokenize(r.Username[^CustomerHandle.FallbackTailLength..]).Joined
                : BankTextNormalizer.Tokenize(handle).Joined;
            int rank;
            if (username.StartsWith(query.Joined, StringComparison.Ordinal)) rank = 0;
            else if (query.Tokens.All(t => username.Contains(t, StringComparison.Ordinal))) rank = 1;
            else
            {
                var fullName = BankTextNormalizer.Tokenize(rowFullName).Joined;
                var displayName = BankTextNormalizer.Tokenize(rowDisplayName).Joined;
                var named = query.Tokens.All(t => username.Contains(t, StringComparison.Ordinal)
                    || fullName.Contains(t, StringComparison.Ordinal) || displayName.Contains(t, StringComparison.Ordinal));
                // Kanal kimliği yalnız tamamıyla bulunur; parçası eşleşme değildir.
                var wholeChannelId = channelId
                    && string.Equals(BankTextNormalizer.Tokenize(r.Username).Joined, query.Joined, StringComparison.Ordinal);
                if (!named && !wholeChannelId) continue;
                rank = 2;
            }
            var name = string.IsNullOrWhiteSpace(rowFullName) ? rowDisplayName : rowFullName;
            // Kanal kimlikli satırda tanıtıcı zaten görünen addır: aynı metin iki alanda yinelenmez (sınıf özeti, "Ad").
            if (channelId && SameText(name, handle)) name = null;
            hits.Add((rank, sortKey, new BankCustomerHit(r.Id, handle, name, r.Platform)));
        }
        return hits
            .OrderBy(h => h.Rank).ThenBy(h => h.SortKey, StringComparer.Ordinal)
            .ThenBy(h => h.Hit.Username, StringComparer.Ordinal)
            .ThenBy(h => h.Hit.Platform, StringComparer.Ordinal).ThenBy(h => h.Hit.Id)
            .Take(max).Select(h => h.Hit).ToList();
    }

    /// <summary>Ad tanıtıcıyla aynı metni mi taşıyor: ikisi de kırpılmış, baştaki <c>@</c> ve harf büyüklüğü yok sayılarak
    /// ("@Ornek" ile " ornek " aynıdır). Boş ad hiçbir şeyle aynı değildir.</summary>
    internal static bool SameText(string? name, string handle) =>
        !string.IsNullOrWhiteSpace(name) && string.Equals(Bare(name), Bare(handle), StringComparison.OrdinalIgnoreCase);

    private static string Bare(string text) => text.Trim().TrimStart('@').Trim();
}
