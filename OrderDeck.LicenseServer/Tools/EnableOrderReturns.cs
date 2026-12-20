using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Tools;

/// <summary>
/// Konteyner içinde elle koşulur:
///   docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll enable-order-returns --license &lt;guid&gt;
/// İade, değişim ve iptalde stok kuralını bir lisansta açar (iade planı 2026-12-16 G38): boş
/// <see cref="License.StockCancellationEnabledAt"/> damgasını, lisansın bütün etkin masaüstlerinin sürümü sunucuda
/// doğrulandıysa ve satış kuyrukları boşsa sunucu saatiyle bir kez yazar. Koşul tutmazsa hiçbir şey yazmaz ve nedenini sayılarla
/// raporlar; tutarsa açar. Damga dolu ise dokunmaz.
///
/// <para><b>Ön koşul (işletim).</b> Geri dönüş hedefi kuralı tanıyan ilk iade sunucusu (A) olmalı ve lisansın bütün
/// masaüstleri <c>OrderReturns:MinClientVersion</c> sürümüne güncellenmeli. A kurulduktan sonra her cihaz satış
/// kuyruklarını boşaltıp aynı bildirimde hem sürümünü hem kuyruklarının boş olduğunu doğrulamalı.
/// Açıldıktan sonra kuralı tanımayan sunucuya dönülmez: o sunucu kargodan sonraki iptali +1 sayar.</para>
///
/// <para><b>Sıra.</b> Tek SQL işlemi (<c>Serializable</c>). İlk kilit lisansın iade kaynağı
/// (<see cref="SalesCommandLock.OrderReturnsResource"/>) <see cref="SalesCommandLock.ExclusiveMode"/>'dur: damgayı
/// paylaşımlı kilit altında okumuş yazıcıların işlemi bitene dek bekler, alındıktan sonra yazıcılar damgayı ancak bu işlem
/// bitince okur (G17). Damga kilitten sonra veritabanından okunur. Ardından lisansın <c>DeactivatedAt</c> boş
/// <b>bütün</b> etkinleştirmeleri, son görülme tarihine bakmadan (14 günlük pencere yok; Mod Off ve kopyasız bilgisayarlar
/// dahil) okunur; aralık kilidi damga yazılana dek eşzamanlı bir etkinleştirme eklemesini ya da cihaz satırının
/// değişmesini bekletir. Kilitlenme kurbanı olursa işlem geri alınır ve baştan doğrulanır.</para>
///
/// <para><b>Cihaz kanıtı.</b> Bir cihaz ancak <see cref="Activation.OrderReturnsVersionAt"/> dolu ve aynı satırın
/// <see cref="Activation.LastSeenAt"/>'ine eşitse (son bildirim sürümlüydü ve başarıyla kaydedildi) doğrulanmıştır; o zaman
/// <see cref="Activation.AppVersion"/> <see cref="ClientVersion.Parse"/> ile okunur ve G15'in ortak alt sınırıyla
/// (<see cref="OrderReturnsClientGate.Accepts"/>) karşılaştırılır. Aynı bildirimin <see cref="Activation.SalesSyncQueueEmpty"/>
/// değeri yalnızca <c>true</c> ise kuyruk boş sayılır. Kanıtı eksik ya da önceki bildirime ait, sürümü
/// ayrıştırılamayan cihaz doğrulanamaz; tek bir cihaz bile eski ya da doğrulanamazsa, ya da alt sınır tanımsız veya
/// bozuksa açılmaz.</para>
///
/// <para>Çıkış: 0 açıldı ya da zaten açık; 1 koşul tutmadı ya da kilit zamanında alınamadı, hiçbir şey yazılmadı; 2
/// kullanım, bağlantı dizesi yok ya da bilinmeyen lisans. Çıktıda yalnız lisans Id'si, alt sınır, cihaz sayıları ve zaman
/// vardır; makine adı, parmak izi ve kişisel veri yazılmaz. Bağlantı dizesi ve alt sınır web host'unkiyle aynı
/// kaynaktan (<c>ConnectionStrings:LicenseDb</c>, <c>OrderReturns:MinClientVersion</c>; compose ortamı
/// <c>OrderReturns__MinClientVersion</c>).</para>
/// </summary>
public static class EnableOrderReturns
{
    public const string Command = "enable-order-returns";

    /// <summary>Özel kilidi bekleme sınırı: yazıcıların işlemleri kısadır, ama yoğun anda bir iki saniye sürebilir.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Kilitlenme kurbanı olunca baştan doğrulama sayısı.</summary>
    private const int MaxDeadlockRetries = 3;

    private const string Usage = "Kullanım:\n  " + Command + " --license <guid>";

    public static async Task<int> RunAsync(string[] args)
    {
        if (!TryParseArgs(args, out var licenseId))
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
        return await RunAsync(db, licenseId, config[$"{OrderReturnsOptions.Section}:MinClientVersion"], Console.Out,
            CancellationToken.None);
    }

    /// <summary>
    /// Komutun gövdesi; testler buradan girer. <paramref name="minClientVersion"/> yapılandırmanın
    /// <c>OrderReturns:MinClientVersion</c>'ının ham değeridir (G15'in istek kapısıyla aynı değer).
    /// </summary>
    public static async Task<int> RunAsync(
        LicenseDbContext db, Guid licenseId, string? minClientVersion, TextWriter output, CancellationToken ct)
    {
        output.WriteLine($"{Command} — lisans {licenseId}, sunucu saati {Time(DateTimeOffset.UtcNow)}");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await RunOnceAsync(db, licenseId, minClientVersion, output, ct);
            }
            catch (Exception e) when (attempt < MaxDeadlockRetries && IsDeadlock(e))
            {
                output.WriteLine("Eşzamanlı bir yazımla kilitlenme: işlem geri alındı, baştan doğrulanıyor.");
            }
        }
    }

    private static async Task<int> RunOnceAsync(
        LicenseDbContext db, Guid licenseId, string? minClientVersion, TextWriter output, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            await SalesCommandLock.AcquireOrderReturnsExclusiveAsync(db, licenseId, LockTimeout, ct);
        }
        catch (SalesCommandRejection)
        {
            output.WriteLine($"Sonuç: AÇILMADI — lisansın iade kilidi {LockTimeout.TotalSeconds:0} sn içinde alınamadı "
                + "(süren satış yazımları); hiçbir şey yazılmadı, yeniden çalıştır.");
            return 1;
        }

        var license = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => new { l.StockCancellationEnabledAt })
            .SingleOrDefaultAsync(ct);
        if (license is null)
        {
            output.WriteLine("Sonuç: lisans bulunamadı; hiçbir şey yazılmadı.");
            return 2;
        }
        if (license.StockCancellationEnabledAt is { } enabledAt)
        {
            output.WriteLine($"Sonuç: iade kuralı zaten açık ({Time(enabledAt)}); hiçbir şey yazılmadı.");
            return 0;
        }

        // Makine adı ve parmak izi okunmaz.
        var devices = await db.Activations.AsNoTracking()
            .Where(a => a.LicenseId == licenseId && a.DeactivatedAt == null)
            .OrderBy(a => a.Id)
            .Select(a => new { a.AppVersion, a.LastSeenAt, a.OrderReturnsVersionAt, a.SalesSyncQueueEmpty })
            .ToListAsync(ct);

        var min = ClientVersion.Parse(minClientVersion);
        var unverified = 0;
        var old = 0;
        var notDrained = 0;
        foreach (var device in devices)
        {
            if (device.SalesSyncQueueEmpty != true) notDrained++;
            var proven = device.OrderReturnsVersionAt is { } at && at == device.LastSeenAt;
            var version = proven ? ClientVersion.Parse(device.AppVersion) : null;
            if (version is null) unverified++;
            else if (!OrderReturnsClientGate.Accepts(version, minClientVersion)) old++;
        }

        output.WriteLine("Alt sınır (OrderReturns:MinClientVersion): " + (min is not null
            ? minClientVersion!.Trim()
            : string.IsNullOrWhiteSpace(minClientVersion) ? "TANIMSIZ" : "AYRIŞTIRILAMIYOR"));
        output.WriteLine($"Denetlenen etkin cihaz: {devices.Count}; eski: {old}; doğrulanamayan: {unverified}; "
            + $"kuyruğu boşalmamış cihaz: {notDrained}");
        if (devices.Count == 0)
            output.WriteLine("Uyarı: lisansta etkin cihaz yok; cihaz denetimi hiçbir cihaza bakmadan geçer. Sonradan "
                + "etkinleşen eski masaüstü beş satış yolunda 409 alır.");

        var failing = new List<string>(4);
        if (min is null) failing.Add("alt sınır tanımsız ya da bozuk");
        if (old > 0) failing.Add($"{old} cihaz alt sınırın altında");
        if (unverified > 0)
            failing.Add($"{unverified} cihazın son bildirimi sürümü kanıtlamıyor (güncel sürümle yeniden doğrulanmalı)");
        if (notDrained > 0)
            failing.Add($"{notDrained} cihaz satış kuyruğunun boş olduğunu bildirmedi");
        if (failing.Count > 0)
        {
            output.WriteLine($"Sonuç: AÇILMADI — {string.Join("; ", failing)}. Hiçbir şey yazılmadı.");
            return 1;
        }

        var now = DateTimeOffset.UtcNow;
        var updated = await db.Licenses
            .Where(l => l.Id == licenseId && l.StockCancellationEnabledAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.StockCancellationEnabledAt, (DateTimeOffset?)now), ct);
        if (updated != 1)
        {
            await transaction.RollbackAsync(ct);
            output.WriteLine("Sonuç: AÇILMADI — lisans bu arada değişti; hiçbir şey yazılmadı, yeniden çalıştır.");
            return 1;
        }

        await transaction.CommitAsync(ct);
        output.WriteLine($"Sonuç: AÇILDI — StockCancellationEnabledAt={Time(now)}");
        return 0;
    }

    private static bool IsDeadlock(Exception e)
    {
        for (var current = e; current is not null; current = current.InnerException)
            if (current is SqlException { Number: 1205 }) return true;
        return false;
    }

    private static string Time(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Katı ayrıştırma: <c>enable-order-returns --license &lt;guid&gt;</c>, başka argüman yok.</summary>
    public static bool TryParseArgs(string[] args, out Guid licenseId)
    {
        licenseId = Guid.Empty;
        return args.Length == 3 && args[0] == Command && args[1] == "--license" && Guid.TryParse(args[2], out licenseId);
    }
}
