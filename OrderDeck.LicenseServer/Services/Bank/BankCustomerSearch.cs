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

/// <summary>Müşterinin arama anahtarları (<see cref="BankCustomerSearch.KeysOf"/>): gösterilen tanıtıcı, okunabilir ad soyad ve
/// görünen ad ile eşleşmede kullanılan normalleşmiş, bitişik biçimleri (<see cref="BankTextNormalizer"/>).</summary>
/// <param name="ChannelId">Kullanıcı adı YouTube kanal kimliği (<see cref="CustomerHandle.IsYouTubeChannelId"/>).</param>
/// <param name="Handle">Gösterilen tanıtıcı (<see cref="CustomerHandle.For"/>).</param>
/// <param name="FullName">Ad soyad; kanal kimlikli satırda kimlik biçimindeyse boş.</param>
/// <param name="DisplayName">Görünen ad; kanal kimlikli satırda kimlik biçimindeyse boş.</param>
/// <param name="HandleKey">Tanıtıcının anahtarı; adsız kanal kimliğinde yalnız son dört karakterin.</param>
/// <param name="FullNameKey">Ad soyadın anahtarı.</param>
/// <param name="DisplayNameKey">Görünen adın anahtarı.</param>
internal sealed record CustomerSearchKeys(bool ChannelId, string Handle, string? FullName, string? DisplayName,
    string HandleKey, string FullNameKey, string DisplayNameKey)
{
    /// <summary>Sorgunun bir parçası anahtarlardan birinde geçiyor mu (Ordinal).</summary>
    public bool Contains(string token) =>
        HandleKey.Contains(token, StringComparison.Ordinal) || FullNameKey.Contains(token, StringComparison.Ordinal)
        || DisplayNameKey.Contains(token, StringComparison.Ordinal);
}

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
            var keys = KeysOf(r.Platform, r.Username, r.DisplayName, r.FullName);
            // Sıra anahtarı (sınıf özeti, "Sıra"): öbür platformlarda ham kullanıcı adı (işten önceki sıra aynen), kanal kimlikli
            // satırda @'siz handle.
            var sortKey = keys.ChannelId ? Bare(keys.Handle) : r.Username;
            int rank;
            if (keys.HandleKey.StartsWith(query.Joined, StringComparison.Ordinal)) rank = 0;
            else if (query.Tokens.All(t => keys.HandleKey.Contains(t, StringComparison.Ordinal))) rank = 1;
            else
            {
                // Kanal kimliği yalnız tamamıyla bulunur; parçası eşleşme değildir.
                var wholeChannelId = keys.ChannelId
                    && string.Equals(BankTextNormalizer.Tokenize(r.Username).Joined, query.Joined, StringComparison.Ordinal);
                if (!query.Tokens.All(keys.Contains) && !wholeChannelId) continue;
                rank = 2;
            }
            var name = string.IsNullOrWhiteSpace(keys.FullName) ? keys.DisplayName : keys.FullName;
            // Kanal kimlikli satırda tanıtıcı zaten görünen addır: aynı metin iki alanda yinelenmez (sınıf özeti, "Ad").
            if (keys.ChannelId && SameText(name, keys.Handle)) name = null;
            hits.Add((rank, sortKey, new BankCustomerHit(r.Id, keys.Handle, name, r.Platform)));
        }
        return hits
            .OrderBy(h => h.Rank).ThenBy(h => h.SortKey, StringComparer.Ordinal)
            .ThenBy(h => h.Hit.Username, StringComparer.Ordinal)
            .ThenBy(h => h.Hit.Platform, StringComparer.Ordinal).ThenBy(h => h.Hit.Id)
            .Take(max).Select(h => h.Hit).ToList();
    }

    /// <summary>Müşterinin eşleşme anahtarları (sınıf özeti, "Tanıtıcı", "Kimlik biçimindeki ad"): seçici ve havale araması
    /// (<see cref="BankTransferReader.SearchAsync"/>) aynı kuraldan okur. Eşleşme gösterilen tanıtıcı üstündendir (kanal kimlikli
    /// satırda görünen ad); kanal kimlikli satırda kimlik biçimindeki ad boş sayılır (ne eşleşir ne tele çıkar); adsız kanal
    /// kimliğinin tanıtıcısı yer tutucudur ("YouTube …XXXX"): yalnız son dört karakteri eşleşir.</summary>
    internal static CustomerSearchKeys KeysOf(string platform, string username, string? displayName, string? fullName)
    {
        var channelId = CustomerHandle.IsYouTubeChannelId(platform, username);
        var readableDisplayName = channelId ? CustomerHandle.ReadableName(displayName) : displayName;
        var readableFullName = channelId ? CustomerHandle.ReadableName(fullName) : fullName;
        var handle = CustomerHandle.For(platform, username, displayName, fullName);
        var placeholder = channelId && readableDisplayName is null && readableFullName is null;
        var handleKey = placeholder
            ? BankTextNormalizer.Tokenize(username[^CustomerHandle.FallbackTailLength..]).Joined
            : BankTextNormalizer.Tokenize(handle).Joined;
        return new CustomerSearchKeys(channelId, handle, readableFullName, readableDisplayName, handleKey,
            BankTextNormalizer.Tokenize(readableFullName).Joined, BankTextNormalizer.Tokenize(readableDisplayName).Joined);
    }

    /// <summary>Ad tanıtıcıyla aynı metni mi taşıyor: ikisi de kırpılmış, baştaki <c>@</c> ve harf büyüklüğü yok sayılarak
    /// ("@Ornek" ile " ornek " aynıdır). Boş ad hiçbir şeyle aynı değildir.</summary>
    internal static bool SameText(string? name, string handle) =>
        !string.IsNullOrWhiteSpace(name) && string.Equals(Bare(name), Bare(handle), StringComparison.OrdinalIgnoreCase);

    private static string Bare(string text) => text.Trim().TrimStart('@').Trim();
}
