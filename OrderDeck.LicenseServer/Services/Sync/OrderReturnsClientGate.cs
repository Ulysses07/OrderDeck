using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Sync;

/// <summary>
/// İade kuralının masaüstü alt sınırı — <c>OrderReturns</c> bölümü (iade planı 2026-12-16 G15, G38). Prod'da compose
/// ortamından gelir (<c>OrderReturns__MinClientVersion</c>); <c>EnableOrderReturns</c> komutu (G38) aynı değeri okur.
/// </summary>
public sealed class OrderReturnsOptions
{
    public const string Section = "OrderReturns";

    /// <summary>
    /// Stok düzeltmelerini içeren ve iade kuralını tanıyan ilk yayımlanmış WPF sürümü. Boş ya da ayrıştırılamıyorsa
    /// tanımsızdır: iade kuralı açılmış lisansın beş satış yolu 409 <c>client-update-required</c> alır (kapalı-hata),
    /// açılış komutu da açmaz. Kural açılmamış lisans etkilenmez.
    /// </summary>
    public string? MinClientVersion { get; set; }

    /// <summary>Alt sınırın ayrıştırılmış hâli; boş ya da ayrıştırılamıyorsa null (kapı kapalı).</summary>
    public ClientVersion? ParseMinClientVersion() => ClientVersion.Parse(MinClientVersion);
}

/// <summary>
/// İade kuralı açık lisansta beş satış yazım yolunun masaüstü sürüm kapısı (iade planı 2026-12-16 G15):
/// <c>sessions/sync</c>, <c>orders/sync</c>, <c>shipments/sync</c>, <c>sales/backfill</c> ve <c>sales/commands</c>.
/// Lisansın <see cref="License.StockCancellationEnabledAt"/> damgası doluysa <b>bu isteğin</b> <c>User-Agent</c>
/// sürümü <see cref="OrderReturnsOptions.MinClientVersion"/>'ı karşılamalıdır; v1 ya da v2 biçimi, kopya kaydı ve
/// cihazın önceki bildirimi bunu karşılamaz. Kuralı tanımayan masaüstü iptali kargodan sonra da +1 sayar ve yayını iptal
/// onaylanmadan devreder; yazması stoku bozar.
///
/// <para><b>Katalog beyanı.</b> <c>orders/sync</c> ve <c>sales/backfill</c> ayrıca <c>CatalogAware=true</c> ister (eksik
/// alan <c>false</c> sayılır). Komut zarfında alan yoktur: yoksa sürüm eşiği yeter, açıkça <c>false</c> reddedilir. Alan
/// <c>true</c> olsa da sürüm koşulu sürer. Oturum ve kargo zarfında alan yoktur, yalnız sürüm.</para>
///
/// <para><b>Sıra.</b> Uçlar kapıyı sahiplik ve geçerli zarf denetiminden sonra, kalp atışından
/// (<see cref="SalesReplicaService.AcceptAsync"/>), boş başarı yanıtından, komut tekrarından ve ilk yazımdan ÖNCE çağırır:
/// ret hiçbir şey yazmaz, kopya kaydı ve protokolsüz istek izi de dahil. Uyumlu istekte kip, satış sürümü, tekrar ve banka
/// denetimleri kendi sırasıyla sürer. Damga boşsa ek denetim yoktur. Panelin komut girişi masaüstü değildir, bu kapıdan
/// geçmez.</para>
///
/// <para>Kapalı-hata (<see cref="ClientVersion.IsAtLeast"/>): istek sürümü yok, bozuk ya da eski, ya da alt sınır
/// tanımsız veya bozuksa ret. Damga düz okunur: bir kez yazılır, silinmez.</para>
/// </summary>
public sealed class OrderReturnsClientGate
{
    /// <summary>Retin <c>ProblemDetails.detail</c>'i; satış kapısının sabiti, iki ret aynı metni taşır (WPF ikisini aynı
    /// tanır).</summary>
    public const string Detail = Commands.SalesCommandService.ClientUpdateRequiredDetail;

    private readonly LicenseDbContext _db;
    private readonly OrderReturnsOptions _options;
    private readonly ILogger<OrderReturnsClientGate> _log;

    public OrderReturnsClientGate(
        LicenseDbContext db, IOptions<OrderReturnsOptions> options, ILogger<OrderReturnsClientGate> log)
    {
        _db = db;
        _options = options.Value;
        _log = log;
    }

    /// <summary>
    /// Masaüstü sürümü iade kuralının alt sınırını karşılıyor mu. İstek kapısı ve açılış komutu (G38, cihazın kayıtlı
    /// sürümüyle) aynı karşılaştırmayı kullanır. Kapalı-hata: sürüm ya da alt sınır bilinmiyorsa false.
    /// </summary>
    public static bool Accepts(ClientVersion? client, string? minClientVersion) =>
        ClientVersion.IsAtLeast(client, ClientVersion.Parse(minClientVersion));

    /// <summary>
    /// İsteğin yazmasına izin var mı. Lisans sahipliği ve zarf çağıranda denetlenmiş olmalı. False ise uç 409
    /// <c>client-update-required</c> döner ve başka hiçbir şey yapmaz.
    /// </summary>
    /// <param name="endpoint">Günlük için ucun adı (<c>orders/sync</c>).</param>
    /// <param name="userAgent">İsteğin <c>User-Agent</c>'ı.</param>
    /// <param name="catalogDenied">İstek katalog beyanını karşılamıyor: sipariş ve geri doldurmada
    /// <c>CatalogAware</c> <c>true</c> değil, komutta açıkça <c>false</c>; oturum ve kargoda hep false.</param>
    /// <remarks>
    /// Damga ilk lisans kilidinin altında okunur (iade planı G17): kapı önce lisansın <c>order-returns</c> kaynağını
    /// paylaşımlı alır (<see cref="SalesCommandLock.AcquireOrderReturnsSharedAsync"/>), sonra damgayı veritabanından
    /// okur. Kilit çağıranın açık SQL işlemine aittir ve commit ya da geri almaya dek tutulur: kuralın açılışı (G38) kapı
    /// ile yazım arasına giremez, açılış sürerken de kapı eski değeri okuyamaz. Çağıran işlemi kapıdan ve kalp atışından
    /// önce açar.
    /// </remarks>
    /// <exception cref="Commands.SalesCommandRejection">Açılış kilidi zamanında bırakılmadı (409 <c>stale</c>).</exception>
    public async Task<bool> AllowsAsync(
        Guid licenseId, string endpoint, string? userAgent, bool catalogDenied, CancellationToken ct)
    {
        await Commands.SalesCommandLock.AcquireOrderReturnsSharedAsync(_db, licenseId, ct);
        var enabledAt = await _db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => l.StockCancellationEnabledAt)
            .SingleOrDefaultAsync(ct);
        if (enabledAt is null) return true;

        var min = _options.ParseMinClientVersion();
        var current = Accepts(ClientVersion.FromUserAgent(userAgent), _options.MinClientVersion);
        if (current && !catalogDenied) return true;

        if (min is null)
            _log.LogError(
                "{Endpoint}: iade kuralı açık lisansta OrderReturns:MinClientVersion tanımsız ya da ayrıştırılamıyor, 409 "
                + "client-update-required (license={LicenseId})",
                endpoint, licenseId);
        else
            _log.LogInformation(
                "{Endpoint}: iade kuralı açık lisansta istemci sürümü {Version} OrderReturns:MinClientVersion alt "
                + "sınırının altında ya da bilinmiyor, ya da katalog beyanı eksik (catalogDenied={CatalogDenied}), 409 "
                + "client-update-required (license={LicenseId})",
                endpoint, ClientVersion.RawFromUserAgent(userAgent) ?? "yok", catalogDenied, licenseId);
        return false;
    }
}
