using System.Globalization;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Lisans sayacından barkod numarası ayırır.
///
/// <para><b>KAYDETMEZ.</b> İzlenen <see cref="BarcodeCounter"/> satırını
/// değiştirir ve biter; <c>SaveChanges</c> çağırmak ÇAĞIRANIN işi. Sebep:
/// sayaç ile varyant tek iş biriminde işlenmeli. Ayırıcı kendi kaydını
/// yapsaydı, ondan sonra gelen bir doğrulama hatası ya da benzersizlik
/// çakışması sayacı ilerlemiş, varyantı yazılmamış bırakırdı — numaralar
/// sessizce delinirdi. Bu kural teste bağlandı:
/// <c>Ayirma_kaydetmez_sayaci_cagiran_isler</c>.</para>
///
/// <para><b>Atlama:</b> panelden elle yazılmış bir barkod, sayacın sırada
/// olduğu değeri kapmış olabilir. Numaralar tek tek değil, tek sorguda
/// aralık olarak sorulur; çakışanlar atlanır. Döngü sonlanır çünkü her
/// turda <c>Next</c> en az 1 ilerler.</para>
///
/// <para><b>DİKKAT — görülmeyen satırlar:</b> "alınmış" sorgusu iki tabloya
/// bakar, beden barkodlarına (<see cref="ProductVariant"/>) ve ürün
/// barkodlarına (<see cref="ProductTargetBarcode"/>), ama yalnız KAYDEDİLMİŞ
/// satırları görür. Aynı istekte elle yazılan, henüz kaydedilmemiş beden
/// barkodlarını çağıran <c>reserved</c> ile verir; ayırıcı onları aday saymaz.
/// Aynı istekte sayaçtan çıkmış numaralar bu sorguya muhtaç değil: sayaç satırı
/// <c>FindAsync</c> ile izleyiciden alınır, aynı istekteki ikinci bir çağrı
/// ilerlemiş <c>Next</c>'ten devam eder. Yine de her istek tek ayırma yapar
/// (tasarım §5.3): beden ve hedef numaraları toplanıp tek çağrıda alınır,
/// istekteki elle değerler o çağrıya <c>reserved</c> olarak gider.</para>
///
/// <para><b>Sayaç, yineleme denetiminden önce okunur:</b> istekte elle yazılan
/// barkodun alınmış olup olmadığına bakan sorgudan ÖNCE sayaç satırı bu iş
/// birimine yüklenmiş olmalı: <see cref="TouchAsync"/> ya da ayırma ile,
/// hangisi önce gelirse. Sonra yüklenirse (RCSI), denetimle yükleme arasında
/// kaydedilen bir ayırmayı denetim görmemiş, satır ise onun
/// <c>RowVersion</c>'ını almış olur: kayıt çakışmadan geçer ve aynı numara iki
/// tabloda kalır. Dokunuşun ayırmaya göre sırası serbesttir: ikisi de satırı
/// <c>FindAsync</c> ile alır, izleyicideki eklenmiş satırı görür; yeni
/// lisansta ikinci sayaç eklenmez.</para>
/// </summary>
public sealed class BarcodeAllocator
{
    private readonly LicenseDbContext _db;

    public BarcodeAllocator(LicenseDbContext db) => _db = db;

    /// <summary>
    /// Barkod numarasının hane sayısı. Sabit burada duruyor çünkü numara
    /// uzayını TANIMLAYAN yer burası: aynı sayıyı bilen ikinci bir yer daha
    /// var (<c>PanelBroadcastCodesController</c>, "10 haneli saf sayı yayın
    /// kodu olamaz" bekçisi). Ayrı ayrı yazılsalardı hane genişliği
    /// değiştiğinde bekçi sessizce yanlış uzayı korurdu.
    /// </summary>
    public const int Digits = 10;

    private static readonly string PadFormat =
        "D" + Digits.ToString(CultureInfo.InvariantCulture);

    /// <summary><see cref="Digits"/> hane, soldan sıfır dolgulu, kültürden bağımsız.</summary>
    public static string Format(long n) =>
        n.ToString(PadFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// <paramref name="count"/> adet benzersiz barkod ayırır ve geri döner;
    /// sayacı günceller ama <c>SaveChanges</c> çağırmaz — bu çağıranın işi.
    /// İstekte elle yazılan değer yoksa bu biçim; varsa <c>reserved</c> alan aşırı yükleme.
    /// </summary>
    public Task<IReadOnlyList<string>> AllocateAsync(
        Guid licenseId, int count, CancellationToken ct) =>
        AllocateAsync(licenseId, count, Array.Empty<string>(), ct);

    /// <summary>
    /// <paramref name="count"/> adet benzersiz barkod ayırır ve geri döner;
    /// sayacı günceller ama <c>SaveChanges</c> çağırmaz — bu çağıranın işi.
    /// <paramref name="reserved"/>: aynı istekte elle yazılan, henüz kaydedilmemiş
    /// beden barkodları; ordinal eşit aday atlanır.
    /// </summary>
    /// <remarks>
    /// <b>Görünmez satır uyarısı:</b> "alınmış numara" sorgusu yalnızca
    /// <i>kaydedilmiş</i> (<c>SaveChanges</c> çağrılmış) varyantları ve ürün
    /// barkodlarını görür. Aynı istekte elle yazılan, henüz kaydedilmemiş bir
    /// değer <paramref name="reserved"/> ile verilmezse aday sayılabilir — aynı
    /// numara iki satıra gider. Ayrıntı için sınıf düzeyindeki "DİKKAT —
    /// görülmeyen satırlar" paragrafına bakın.
    /// </remarks>
    public async Task<IReadOnlyList<string>> AllocateAsync(
        Guid licenseId, int count, IReadOnlyCollection<string> reserved, CancellationToken ct)
    {
        if (count <= 0) return Array.Empty<string>();

        var reservedSet = new HashSet<string>(reserved, StringComparer.Ordinal);

        // İzleyiciye önce bakar (eklenmiş satır dahil): bu istekte TouchAsync
        // önce çağrıldıysa onun açtığı ya da yüklediği satır kullanılır.
        var counter = await _db.BarcodeCounters.FindAsync([licenseId], ct);

        if (counter is null)
        {
            counter = new BarcodeCounter { LicenseId = licenseId, Next = 1 };
            _db.BarcodeCounters.Add(counter);
        }

        var result = new List<string>(count);
        while (result.Count < count)
        {
            var need = count - result.Count;
            var candidates = new List<string>(need);
            for (var i = 0; i < need; i++)
                candidates.Add(Format(counter.Next + i));

            // İki tablo tek gidiş-dönüşte (SQL'de UNION ALL): beden barkodları
            // ve ürün barkodları aynı numara uzayını paylaşıyor.
            var taken = await _db.ProductVariants
                .AsNoTracking()
                .Where(v => v.LicenseId == licenseId
                            && candidates.Contains(v.Barcode))
                .Select(v => v.Barcode)
                .Concat(_db.ProductTargetBarcodes
                    .AsNoTracking()
                    .Where(t => t.LicenseId == licenseId
                                && candidates.Contains(t.Barcode))
                    .Select(t => t.Barcode))
                .ToListAsync(ct);

            var takenSet = new HashSet<string>(taken, StringComparer.Ordinal);
            foreach (var candidate in candidates)
            {
                counter.Next++;
                if (!takenSet.Contains(candidate) && !reservedSet.Contains(candidate))
                    result.Add(candidate);
            }
        }

        return result;
    }

    /// <summary>
    /// Lisansın sayaç satırını <c>Next</c>'i değiştirmeden bu iş birimine
    /// yazdırır: satır yoksa <c>Next = 1</c> ile açar, kayıtlıysa değişmiş
    /// işaretler (SQL'de <c>RowVersion</c> ilerler); bu istekte zaten eklenmiş
    /// ya da değişmişse dokunmaz. <c>SaveChanges</c> çağırmaz.
    /// </summary>
    /// <remarks>
    /// Elle yazılan beden barkodu <see cref="IsCounterFormat"/> biçimindeyse
    /// kayıt bu dokunuşu da taşır: aynı anda koşan bir ayırmayla
    /// <c>RowVersion</c> ya da <c>PK_BarcodeCounters</c> üzerinden çakışır,
    /// kaybeden bugünkü sayaç 409'unu alır. Bu güvence yalnız sayaç satırı o
    /// elle değerin yineleme denetiminden <b>önce</b> okunduysa geçerlidir (bu
    /// çağrıyla ya da aynı istekteki ayırmayla): sonra okunan satır, arada
    /// kaydedilen ayırmanın <c>RowVersion</c>'ını taşır, kayıt çakışmadan geçer
    /// ve aynı numara iki tabloda kalır. Ayırmaya göre sırası serbesttir:
    /// ikisi de <c>FindAsync</c> ile izleyiciye önce bakar (eklenmiş satır
    /// dahil), yeni lisansta ikinci sayaç eklenmez.
    /// </remarks>
    public async Task TouchAsync(Guid licenseId, CancellationToken ct)
    {
        var counter = await _db.BarcodeCounters.FindAsync([licenseId], ct);
        if (counter is null)
        {
            _db.BarcodeCounters.Add(new BarcodeCounter { LicenseId = licenseId, Next = 1 });
            return;
        }

        var entry = _db.Entry(counter);
        if (entry.State == EntityState.Unchanged) entry.State = EntityState.Modified;
    }

    /// <summary>
    /// Sayacın biçimi: tam <see cref="Digits"/> hane, yalnız ASCII rakam.
    /// <c>PanelBroadcastCodesController</c>'ın yayın kodu bekçisiyle aynı kural.
    /// </summary>
    public static bool IsCounterFormat(string value) =>
        value.Length == Digits && value.All(char.IsAsciiDigit);
}
