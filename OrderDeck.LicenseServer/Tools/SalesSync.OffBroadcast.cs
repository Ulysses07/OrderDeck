using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Tools;

/// <summary>
/// <c>sales-sync off-broadcast status --license &lt;guid&gt;</c> ve
/// <c>sales-sync off-broadcast enable --license &lt;guid&gt; [--apply]</c> — yayın dışı satışın ("Ürün ekle") lisans
/// başına açılışı (plan 2026-12-18 D15, tasarım §6 "Eski masaüstü uyumu").
///
/// <para>Sunucu ve panel masaüstünden önce çıkar. "Ürün ekle" açılış damgası
/// (<see cref="License.OffBroadcastSalesEnabledAt"/>) dolana kadar kapalıdır (<see cref="OffBroadcastGate"/>), böylece
/// eski masaüstü yayın dışı oturumu hiç görmez. Tek masaüstü sürümü çıkıp bütün bilgisayarlar güncellenince sahip
/// <c>OffBroadcast__MinClientVersion</c>'ı o sürüme ayarlar ve bu komutla damgayı yazar.</para>
///
/// <para><b>Açılış koşulları</b> (<c>enable</c>): satış senkronu On; <c>OffBroadcast:MinClientVersion</c>
/// ayrıştırılabilir (boş ya da bozuk değer tanımsızdır); son 14 günde görülmüş her <c>WpfReplicas</c> satırının
/// <c>ClientVersion</c>'ı <see cref="ClientVersion.IsAtLeast"/> ile alt sınırı karşılıyor. Sürümü boş ya da
/// ayrıştırılamayan kopya eski sayılır (kapalı-hata). 14 günden önce görülmüş kopyalar yalnız sayılır, engel değildir:
/// geç uyanan eski bilgisayar oturumu sıradan bir uzak yayın gibi görür, kalan risk budur ve buradaki sayıyla izlenir.
/// Bilgisayarının etkinleştirmesi iptal edildiği (yönetim paneli ya da bilgisayarın kendi kaldırma isteği) kesin
/// bilinen kopya da koşulda sayılmaz; kural <see cref="ReplicaVersions"/>'ta: klon izi yok, aynı parmak iziyle etkin
/// etkinleştirme yok ve kopya iptalden sonra görülmedi. Hüküm her çalıştırmada yeniden hesaplanır: bilgisayar yeniden
/// etkinleşir ya da kopya yeniden görülürse kendiliğinden yeniden sayılır.</para>
///
/// <para><b>Çıktı.</b> Mod, alt sınır, damga, kapının hâli ("Ürün ekle: açık/kapalı") ve son 14 günde görülmüş,
/// koşulda sayılan her kopyanın kimliği, sürümü ve hükmü (güncel ya da eski, neden); bilgisayarı iptal edilmiş
/// kopyaların ve pencere dışındakilerin yalnız sayısı. Makine adı veritabanından hiç okunmaz. Parmak izi yalnız
/// veritabanındaki karşılaştırmada (iptal edilmiş bilgisayar kuralı) kullanılır; seçilmez, basılmaz.</para>
///
/// <para><b><c>status</c></b> salt okunurdur, hiç yazmaz; <c>--apply</c> kullanım hatasıdır. <b><c>enable</c></b> kuru
/// koşu varsayılan: koşulları basar, hiçbir şey yazmaz, 0. <c>--apply</c> koşulları yeniden değerlendirir; biri tutmazsa
/// hiçbir şey yazmadan 1 döner. Tutarsa damgayı koşullu yazar: <c>UPDATE … WHERE OffBroadcastSalesEnabledAt IS NULL AND
/// SalesSyncMode = On</c>. Satır bulunmazsa (değerlendirme ile yazım arasında başka bir yazım damgayı doldurdu ya da mod
/// kapandı) hiçbir şey yazılmaz, 1 — yeniden çalıştır. Damga zaten doluysa mesaj, hiçbir şey yazılmaz, 0: ikinci
/// çalıştırma ilk damgayı korur. Kalan dar yarış: kopyaların okunmasından sonra ama yazımdan önce eski sürümle ilk kez
/// görünen bilgisayar sayılmaz; iptal edilmiş bilgisayarın aynı aralıkta yeniden etkinleşmesi ya da kopyasının yeniden
/// görülmesi de aynı dar pencerede kaçar. <c>off-broadcast status</c> onu sonradan gösterir (<c>sales-sync status</c>
/// kopyaların sürümünü bu alt sınırla karşılaştırmaz).</para>
/// </summary>
public static partial class SalesSync
{
    /// <summary><c>off-broadcast</c>'ın ayrıştırılmış argümanları.</summary>
    /// <param name="Enable">false = <c>status</c> (salt okunur), true = <c>enable</c>.</param>
    /// <param name="Apply">Yalnız <c>enable</c>'da; false = kuru koşu.</param>
    public sealed record OffBroadcastArgs(Guid License, bool Enable, bool Apply) : SalesSyncArgs;

    /// <summary><c>off-broadcast status|enable</c>'ın gövdesi: argümanlar ayrıştırılmış, bağlantı ve
    /// <c>OffBroadcast</c> ayarları verilmiş. Testler gerçek SQL Server'a buradan girer.</summary>
    public static async Task<int> RunAsync(
        LicenseDbContext db, OffBroadcastArgs args, OffBroadcastOptions options, TextWriter output, TextWriter error,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var license = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == args.License)
            .Select(l => new { l.SalesSyncMode, l.OffBroadcastSalesEnabledAt })
            .SingleOrDefaultAsync(ct);
        if (license is null)
        {
            error.WriteLine($"Lisans bulunamadı: {args.License}. Hiçbir şey yazılmadı.");
            return 2;
        }

        var min = options.ParseMinClientVersion();
        var since = now - RecentWindow;
        // Makine adı ve parmak izi seçilmez: çıktıya ancak okunursa sızabilir. Bilgisayarı iptal edilmiş kopya
        // (ReplicaVersions'taki kural) sürüm koşulunda sayılmaz ve listelenmez; yalnız sayısı basılır.
        var replicas = await ReplicaVersions.ListAsync(db, args.License, ct);
        var seen = replicas.Where(r => r.LastSeenAt >= since).ToList();
        var recent = seen
            .Where(r => !r.DeviceCancelled)
            .OrderBy(r => r.ReplicaId.ToString("N"), StringComparer.Ordinal)
            .Select(r => Judge(r.ReplicaId, r.ClientVersion, min))
            .ToList();
        var cancelled = seen.Count - recent.Count;
        var outside = replicas.Count - seen.Count;
        var old = recent.Count(r => !r.Current);
        var ready = await OffBroadcastGate.IsReadyAsync(db, args.License, options, ct);

        output.WriteLine(args.Enable
            ? $"{(args.Apply ? "UYGULAMA" : "KURU ÇALIŞTIRMA")} — sales-sync off-broadcast enable — lisans {args.License} — "
                + Time(now)
            : $"DURUM (salt okunur) — sales-sync off-broadcast status — lisans {args.License} — {Time(now)}");
        output.WriteLine($"Mod: {license.SalesSyncMode}");
        output.WriteLine($"OffBroadcast:MinClientVersion: {OffBroadcastMinText(options)}");
        output.WriteLine($"Açılış damgası (OffBroadcastSalesEnabledAt): {Time(license.OffBroadcastSalesEnabledAt)}");
        output.WriteLine($"Ürün ekle: {(ready ? "açık" : "kapalı")}");
        output.WriteLine($"Kopyalar (son {RecentWindow.Days} gün): {recent.Count}; eski, boş ya da bozuk sürümlü: "
            + (min is null ? "karşılaştırılmadı (alt sınır tanımsız)" : old.ToString()));
        foreach (var r in recent)
            output.WriteLine($"- Kopya {r.ReplicaId}: sürüm={VersionText(r.ClientVersion)}, {r.Verdict}");
        output.WriteLine($"İptal edilmiş bilgisayarın kopyası (son {RecentWindow.Days} gün): {cancelled} (sayılmaz)");
        output.WriteLine($"{RecentWindow.Days} günden eski kopya: {outside} (yalnız sayılır, karşılaştırılmaz)");

        if (license.OffBroadcastSalesEnabledAt is { } enabledAt)
        {
            if (args.Enable)
                output.WriteLine($"Damga zaten yazılı ({Time(enabledAt)}): yapılacak bir şey yok, hiçbir şey yazılmadı.");
            return 0;
        }

        var failing = new List<string>();
        if (license.SalesSyncMode != SalesSyncMode.On) failing.Add($"satış senkronu On değil (Mod: {license.SalesSyncMode})");
        if (min is null) failing.Add("OffBroadcast:MinClientVersion tanımsız");
        else if (old > 0) failing.Add($"son {RecentWindow.Days} günde görülmüş {old} kopyanın sürümü eski, boş ya da bozuk");
        output.WriteLine(failing.Count == 0
            ? "Açılış koşulları tutuyor."
            : $"Açılış koşulu tutmuyor: {string.Join("; ", failing)}.");

        if (!args.Enable) return 0;
        if (!args.Apply)
        {
            output.WriteLine("Kuru çalıştırma: hiçbir şey yazılmadı. Yazmak için --apply ekle.");
            return 0;
        }
        if (failing.Count > 0)
        {
            error.WriteLine($"Damga yazılmadı: {string.Join("; ", failing)}; hiçbir şey yazılmadı.");
            return 1;
        }

        // Koşullu: yalnız damga boşken ve mod hâlâ On iken.
        var updated = await db.Licenses
            .Where(l => l.Id == args.License
                && l.OffBroadcastSalesEnabledAt == null
                && l.SalesSyncMode == SalesSyncMode.On)
            .ExecuteUpdateAsync(u => u.SetProperty(l => l.OffBroadcastSalesEnabledAt, now), ct);
        if (updated == 0)
        {
            error.WriteLine("Damga ya da mod bu arada değişti (başka bir enable ya da disable?); hiçbir şey yazılmadı. "
                + "Komutu yeniden çalıştır.");
            return 1;
        }

        output.WriteLine($"UYGULANDI: açılış damgası {Time(now)}; \"Ürün ekle\" bu lisansta açık.");
        return 0;
    }

    /// <summary>Son 14 günde görülmüş kopyanın <c>off-broadcast</c>'ta basılan alanları — makine adı bilerek yok.</summary>
    /// <param name="Current">Alt sınırı karşılıyor; alt sınır tanımsızsa false.</param>
    /// <param name="Verdict">Çıktıdaki hüküm.</param>
    private sealed record OffBroadcastReplica(Guid ReplicaId, string? ClientVersion, bool Current, string Verdict);

    /// <summary>Kopyanın sürümüne hüküm: güncel ya da eski (alt sınırın altında, sürüm boş, ayrıştırılamıyor). Alt sınır
    /// tanımsızsa karşılaştırılmaz ve kopya güncel sayılmaz.</summary>
    private static OffBroadcastReplica Judge(Guid replicaId, string? raw, ClientVersion? min)
    {
        if (min is null) return new(replicaId, raw, false, "karşılaştırılmadı (alt sınır tanımsız)");
        if (string.IsNullOrWhiteSpace(raw)) return new(replicaId, raw, false, "ESKİ (sürüm boş)");
        var parsed = ClientVersion.Parse(raw);
        if (parsed is null) return new(replicaId, raw, false, "ESKİ (sürüm ayrıştırılamıyor)");
        return ClientVersion.IsAtLeast(parsed, min)
            ? new(replicaId, raw, true, "güncel")
            : new(replicaId, raw, false, "ESKİ (alt sınırın altında)");
    }

    private static string VersionText(string? raw) => string.IsNullOrWhiteSpace(raw) ? "boş" : raw.Trim();

    /// <summary>Kapının gördüğü alt sınır: ayrıştırılabiliyorsa yazıldığı gibi (kırpılmış); boşsa ya da
    /// ayrıştırılamıyorsa "tanımsız" — <see cref="OffBroadcastOptions.ParseMinClientVersion"/> null döner, kapı kapalı.</summary>
    private static string OffBroadcastMinText(OffBroadcastOptions options)
    {
        if (options.ParseMinClientVersion() is not null) return options.MinClientVersion!.Trim();
        return string.IsNullOrWhiteSpace(options.MinClientVersion)
            ? "tanımsız"
            : "tanımsız (yazılı değer ayrıştırılamıyor)";
    }

    /// <summary>
    /// <c>off-broadcast</c>'tan sonra ikinci kelime: <c>status</c> yalnız <c>--license</c> alır (salt okunur;
    /// <c>--apply</c> tanınmaz), <c>enable</c> <c>--license</c> ve <c>--apply</c> alır. Katı kural sınıf dokümanında.
    /// </summary>
    private static bool TryParseOffBroadcast(string[] args, int start, [NotNullWhen(true)] out SalesSyncArgs? parsed)
    {
        parsed = null;
        if (args.Length <= start) return false;
        var enable = args[start] switch
        {
            "status" => false,
            "enable" => true,
            _ => (bool?)null,
        };
        if (enable is null) return false;

        string[] flags = enable.Value ? ["--apply"] : [];
        if (!TryReadOptions(args, start + 1, ["--license"], flags, out var values, out var present)
            || !TryGuidOption(values, "--license", out var license))
            return false;

        parsed = new OffBroadcastArgs(license, enable.Value, present.Contains("--apply"));
        return true;
    }
}
