using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Tools;

/// <summary>
/// Konteyner içinde elle koşulur:
///   docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll product-barcode-readiness --min-version &lt;sürüm&gt;
/// Ürün barkodunun görünürlük bayrağı (<c>ProductBarcodes:Enabled</c>, tasarım 2026-12-28 §5.5) açılmadan önceki cihaz
/// sürümü kanıtı. <b>Salt okunurdur:</b> işlem açmaz, hiçbir şey yazmaz, bayrağı da açmaz; açmak sahibin üretim ayarıdır
/// (deploy/README.md "Ürün barkodu bayrağı").
///
/// <para><b>Kapsam.</b> Bütün lisansların <c>DeactivatedAt</c> boş <b>bütün</b> etkinleştirmeleri, son görülme tarihine
/// bakmadan (pencere yok). Bayrak bütün lisanslar için tektir; sayım lisans başınadır.</para>
///
/// <para><b>Cihaz kanıtı</b> (<see cref="EnableOrderReturns"/>'ün kuralı, elle SQL yok). Bir cihaz ancak
/// <see cref="Activation.OrderReturnsVersionAt"/> dolu ve aynı satırın <see cref="Activation.LastSeenAt"/>'ine eşitse (son
/// bildirim sürümlüydü ve başarıyla kaydedildi) doğrulanmıştır; o zaman <see cref="Activation.AppVersion"/>
/// <see cref="ClientVersion.Parse"/> ile okunur ve <see cref="ClientVersion.IsAtLeast"/> ile alt sınırla karşılaştırılır.
/// Kanıtı eksik ya da önceki bildirime ait, sürümü ayrıştırılamayan cihaz doğrulanamaz. Tek bir cihaz bile eski ya da
/// doğrulanamazsa hazır değildir.</para>
///
/// <para><b>Alt sınır</b> bağımsız değişkendir (<c>--min-version</c>), yapılandırma değildir: eşik yalnız bu denetimde
/// gerekir, hiçbir istek kapısı okumaz.</para>
///
/// <para>Çıkış: 0 hazır; 1 eski ya da sürümü kanıtlanamayan etkin cihaz var; 2 kullanım, alt sınır tanımsız ya da bozuk,
/// ya da bağlantı dizesi yok. Çıktıda yalnız lisans Id'si, alt sınır, cihaz sayıları ve zaman vardır; makine adı ve
/// parmak izi okunmaz. Bağlantı dizesi web host'unkiyle aynı kaynaktan (<c>ConnectionStrings:LicenseDb</c>).</para>
/// </summary>
public static class ProductBarcodeReadiness
{
    public const string Command = "product-barcode-readiness";

    private const string Usage = "Kullanım:\n  " + Command + " --min-version <sürüm>";

    public static async Task<int> RunAsync(string[] args)
    {
        if (!TryParseArgs(args, out var minVersion))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var conn = config.GetConnectionString("LicenseDb");
        if (string.IsNullOrWhiteSpace(conn))
        {
            Console.Error.WriteLine("ConnectionStrings:LicenseDb bulunamadı.");
            return 2;
        }

        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(conn).Options;
        await using var db = new LicenseDbContext(options);
        return await RunAsync(db, minVersion, Console.Out, CancellationToken.None);
    }

    /// <summary>Komutun gövdesi; testler buradan girer. <paramref name="minVersion"/> <c>--min-version</c>'ın ham
    /// değeridir.</summary>
    public static async Task<int> RunAsync(LicenseDbContext db, string? minVersion, TextWriter output, CancellationToken ct)
    {
        var min = ClientVersion.Parse(minVersion);
        output.WriteLine($"{Command} — sunucu saati {Time(DateTimeOffset.UtcNow)}, alt sınır " + (min is not null
            ? minVersion!.Trim()
            : string.IsNullOrWhiteSpace(minVersion) ? "TANIMSIZ" : "AYRIŞTIRILAMIYOR"));
        if (min is null)
        {
            output.WriteLine("Sonuç: alt sınır tanımsız ya da bozuk (--min-version <sürüm>); hiçbir şey okunmadı.");
            return 2;
        }

        // Makine adı ve parmak izi okunmaz.
        var devices = await db.Activations.AsNoTracking()
            .Where(a => a.DeactivatedAt == null)
            .Select(a => new { a.LicenseId, a.AppVersion, a.LastSeenAt, a.OrderReturnsVersionAt })
            .ToListAsync(ct);

        var licenses = 0;
        var failingLicenses = 0;
        var totalOld = 0;
        var totalUnverified = 0;
        foreach (var license in devices.GroupBy(d => d.LicenseId).OrderBy(g => g.Key))
        {
            licenses++;
            var old = 0;
            var unverified = 0;
            foreach (var device in license)
            {
                var proven = device.OrderReturnsVersionAt is { } at && at == device.LastSeenAt;
                var version = proven ? ClientVersion.Parse(device.AppVersion) : null;
                if (version is null) unverified++;
                else if (!ClientVersion.IsAtLeast(version, min)) old++;
            }

            totalOld += old;
            totalUnverified += unverified;
            if (old == 0 && unverified == 0) continue;
            failingLicenses++;
            output.WriteLine($"Lisans {license.Key}: etkin cihaz {license.Count()}; eski {old}; doğrulanamayan {unverified}");
        }

        output.WriteLine($"Toplam: lisans {licenses}; etkin cihaz {devices.Count}; eski {totalOld}; "
            + $"doğrulanamayan {totalUnverified}; eksiği olan lisans {failingLicenses}");
        if (failingLicenses > 0)
        {
            output.WriteLine("Sonuç: HAZIR DEĞİL — eski ya da sürümü kanıtlanamayan cihaz var; bayrak açılmaz.");
            return 1;
        }

        output.WriteLine("Sonuç: HAZIR — ProductBarcodes__Enabled=true yapılabilir.");
        return 0;
    }

    private static string Time(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Katı ayrıştırma: <c>product-barcode-readiness --min-version &lt;sürüm&gt;</c>, başka argüman yok.</summary>
    private static bool TryParseArgs(string[] args, out string? minVersion)
    {
        minVersion = null;
        if (args.Length != 3 || args[0] != Command || args[1] != "--min-version") return false;
        minVersion = args[2];
        return true;
    }
}
