using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;

namespace OrderDeck.LicenseServer.Services.Sync.Commands;

/// <summary>
/// Komutların işlem kapsamlı uygulama kilidi (<c>sp_getapplock</c>, spec 2026-10-13 §4.6 adım 5). Satır jetonunun
/// koruyamadığı yarışlar için: henüz var olmayan bir satırı iki komutun birden açması (aynı müşteriye eşzamanlı iki
/// <c>attach-shipment</c> → tek dosya, §10.1-6) ya da bir kümeyi seçip ona göre yazan iki komut. Kilit isteğin
/// işlemine aittir (<c>@LockOwner = 'Transaction'</c>): commit ya da geri alma onu bırakır; elle bırakma yok, istisnada
/// sızmaz.
///
/// <para><b>Zaman aşımı 409 <c>stale</c>.</b> Kilidi bekleyen komut <see cref="DefaultTimeout"/> içinde alamazsa (ya da
/// kilitlenme kurbanı seçilirse) hiçbir şey yazmadan reddedilir; istemci güncel satırları uygulayıp yeniden dener.
/// Sınırsız beklemek isteği ve bağlantıyı tutardı.</para>
///
/// <para>InMemory'de (testler) işlem ve kilit yok: yardımcı hiçbir şey yapmaz. Kilidin etkisi gerçek SQL Server'da
/// sınanır.</para>
/// </summary>
public static class SalesCommandLock
{
    /// <summary>Kilidi bekleme sınırı.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary><c>sp_getapplock</c>'un <c>@Resource</c> sınırı (nvarchar(255)).</summary>
    public const int MaxResourceLength = 255;

    /// <summary>Özel kip (varsayılan): aynı kaynağı başka hiçbir işlem tutamaz.</summary>
    public const string ExclusiveMode = "Exclusive";

    /// <summary>Paylaşımlı kip: paylaşımlı tutanlar birbirini beklemez, özel kip hepsini bekler (banka karar kilidi,
    /// <c>BankDecisionAppLock</c>).</summary>
    public const string SharedMode = "Shared";

    /// <summary>Kilit komutunun süresinde kilit bekleme süresinin üstüne bırakılan pay, saniye.</summary>
    private const int CommandTimeoutMarginSeconds = 5;

    /// <summary>
    /// Bir yayının kilit adı: o yayında bir kodun planını kurup ona göre fiyat yazan komutlar (<c>set-code-price</c>)
    /// bunu alır. Anahtar koda değil yayına bağlıdır: kod harf duyarsız eşleşir (<c>LabelRules.SameCode</c>) ve kod
    /// başına bir kilit adı ancak bir harf katlamasıyla kurulabilirdi — <c>sp_getapplock</c> adları ikili karşılaştırır,
    /// iki yazımı aynı ürün sayan katlama kilitte ayrı ad üretmemeli. Birden çok yayın kilidi alan komut sıralı alır
    /// (<see cref="Guid"/> sırası), iki komut birbirini kilitlenmeye sokmaz.
    /// </summary>
    public static string SessionResource(Guid licenseId, Guid sessionId) =>
        $"sales-session:{licenseId:N}:{sessionId:N}";

    /// <summary>
    /// Bir müşterinin kargo dosyalarının kilit adı (§4.6 <c>ship:{lisans}:{asıl müşteri}</c>): müşterinin havuzunu
    /// okuyup ona göre dosya açan ya da karar veren komutlar (<c>attach-shipment</c>, <c>shipment-decision</c>) ve banka
    /// havalesinin kargo adımını bağlayan ya da kararlayan yollar (koşucu, <c>decide</c>) bunu alır. Müşteri asıl kaydın
    /// Id'sidir (<c>CustomerIdResolver</c>).
    ///
    /// <para><b>Ad tek yerde normalleştirilir</b> (banka havalesi S3d planı Karar 11): GUID'li ("N" biçimli) Id küçük harf
    /// "N"ye çevrilir, GUID'siz yerel Id ham değeriyle girer (<c>Orders.CustomerId</c> en çok 64 karakter, ad sınırın altında
    /// kalır; tireli yazım GUID sayılmaz, <c>CustomerIdResolver.CanonicalHexOfAsync</c> gibi). Kargo adımının müşteri anahtarı
    /// küçük harftir, <c>CanonicalHexOfAsync</c> ise asıl kaydı saklandığı harfle döndürür ve <c>sp_getapplock</c> adları ikili
    /// karşılaştırır: aynı müşteriyi farklı harfle yazan iki yol iki ayrı kilit alıp birbirini beklemezdi. Bugünkü WPF Id'yi
    /// küçük harf gönderir: kilit adı değişmez.</para>
    /// </summary>
    public static string ShipmentResource(Guid licenseId, string customerId) =>
        $"ship:{licenseId:N}:{(Guid.TryParseExact(customerId, "N", out var id) ? id.ToString("N") : customerId)}";

    /// <summary>
    /// Bir lisansın bir İstanbul günündeki yayın dışı oturumunun kilit adı (plan 2026-12-18 D03, tasarım §6): günün
    /// oturumunu bulan ya da açan komut (<see cref="OffBroadcastSessions.GetOrCreateAsync"/>) bunu alır. Henüz var olmayan
    /// satırı iki komutun birden açmasını önler; aynı günü isteyen ikinci komut satırı birincinin commit'inden sonra okur.
    /// Gün sunucunun komut anından gelir; ad kültürden bağımsızdır (<c>yyyyMMdd</c>).
    /// </summary>
    public static string OffBroadcastResource(Guid licenseId, DateOnly day) =>
        $"off-broadcast:{licenseId:N}:{day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Bir lisansın iade kuralı kaynağı (iade planı 2026-12-16 G17, G38): sipariş yazıcıları ve sayım SQL işlemini açar
    /// açmaz <b>ilk kilit</b> olarak bunu <see cref="SharedMode"/> alır, damgayı
    /// (<c>License.StockCancellationEnabledAt</c>) ancak ondan sonra okur; kuralı açan komut (G38) aynı kaynağı
    /// <see cref="ExclusiveMode"/> alıp damgayı yazar. Kilit işlemin sonuna dek tutulur: damga okunduktan sonra
    /// açılış araya giremez, açılış sürerken de yazıcı eski değeri okuyamaz.
    /// </summary>
    public static string OrderReturnsResource(Guid licenseId) => $"order-returns:{licenseId:N}";

    /// <summary>
    /// Bir müşteri satırının senkron kilidi (yazım düzeltmesi, spec 2026-12-22 §10): düzeltme yazacağı ya da telefonuna
    /// dayandığı satırları <see cref="ExclusiveMode"/>, geç yazım süpürmesi (<c>UsernameFixSweepJob</c>) T'nin güncel asıl kaydını
    /// <see cref="ExclusiveMode"/>, senkron itişi güncellediği asıl kayıtları ve ödeme isteğinin <c>begin</c>'i ile geri
    /// doldurması isteğin sahibinin ve üyelerinin asıl kayıtlarını <see cref="SharedMode"/> alır
    /// (<see cref="AcquireCustomersAsync"/>). Tanecik müşteri satırıdır, lisans düzeyinde kilit yoktur. Id'ler küçük harf "N"
    /// biçimindedir: <c>sp_getapplock</c> adları ikili karşılaştırır, aynı satırı farklı yazan iki yol birbirini beklemezdi.
    /// <para><b>Kilit sırası.</b> Düzeltme ve süpürme bu kilitten ÖNCE, işlemin ilk kilidi olarak lisansın banka karar kilidini
    /// (<c>BankDecisionAppLock</c>, <c>bank-decisions:</c>) <see cref="SharedMode"/> alır: KVKK silmesi (<c>ShopperPurgeService</c>)
    /// aynı kaynağı <see cref="ExclusiveMode"/> tutar, ikisi silmenin okuması ile kaydı arasına giremez (bütün dal düzeltmesi
    /// W8A madde 1). Karar kilidi onu alan her yolda kendi işleminin ilk kilididir (karar yazarları paylaşımlı; silme, durdurma,
    /// banka veri talebi ve gölge sıfırlaması özel, silme lisans sırasıyla): hiçbir yol başka bir uygulama kilidini tutarken onu
    /// istemez, onu tutan yollardan bu kilidi yalnız düzeltme ve süpürme ister. Bu kilidi alan öbür yollar onu ilk alır: <c>begin</c>
    /// sonra ödeme isteği kilitlerini (<c>payreq:</c>, <c>payreq-m:</c>) alır; itiş ve geri doldurma başka kilit almaz. Düzeltme
    /// bundan sonra kargo (<see cref="ShipmentResource"/>) ve takma ad anahtarı (<see cref="UsernameKeyResource"/>) kilitlerini
    /// alır; süpürme bundan sonra kilit almaz. Sonraki kilitlerden birini tutup bunu ya da karar kilidini isteyen yol yoktur:
    /// yeni bir kilitlenme döngüsü doğmaz.</para>
    /// </summary>
    public static string CustomerResource(Guid licenseId, Guid customerId) =>
        $"customer-sync:{licenseId:N}:{customerId:N}";

    /// <summary>
    /// Bir yazımın takma ad anahtarı kilidi (yazım düzeltmesi, spec 2026-12-22 §9 #7, §13): lisans, platform (küçük harf) ve
    /// kimlik anahtarı. Düzeltme T'nin anahtarını <see cref="ExclusiveMode"/>, müşteri ve kargo kilitlerinden sonra alır; form
    /// alınışı gönderimin her üçlüsünü <see cref="SharedMode"/>, takma ad okumasından commit'e dek tutar; takma adın Kaldır'ı
    /// takma adın anahtarını <see cref="ExclusiveMode"/>, tek kilit olarak alır. Böylece biri öbürünün commit'inden sonra okur:
    /// alınış düzeltmenin takma adını ve Kaldır'ını, düzeltmenin form taraması alınışın gönderimini görür. Anahtar
    /// eşleşmenin kendi değeridir (ordinal, ham): ad ikili karşılaştırılır, eşleşen iki yazım aynı kilidi ister. Platform
    /// kırpılıp küçük harfe çevrilir: form taraması platformu harf duyarsız tanır.
    /// </summary>
    public static string UsernameKeyResource(Guid licenseId, string platform, string identityKey) =>
        $"username-key:{licenseId:N}:{platform.Trim().ToLowerInvariant()}:{identityKey}";

    /// <summary>
    /// Yazıcının ilk kilidi (G17): <see cref="OrderReturnsResource"/> üzerinde <see cref="SharedMode"/>. Paylaşımlı
    /// tutanlar birbirini beklemez; yalnız açılış komutunun özel kilidini bekler.
    /// </summary>
    /// <exception cref="SalesCommandRejection">Açılış <see cref="DefaultTimeout"/> içinde bitmedi: 409 <c>stale</c>.</exception>
    public static Task AcquireOrderReturnsSharedAsync(LicenseDbContext db, Guid licenseId, CancellationToken ct) =>
        AcquireAsync(db, OrderReturnsResource(licenseId), DefaultTimeout, ct, SharedMode);

    /// <summary>
    /// Kuralı açan komutun ilk kilidi (G38): <see cref="OrderReturnsResource"/> üzerinde <see cref="ExclusiveMode"/>.
    /// Damgayı okuyan yazıcıların işlemleri bitene dek bekler; alındıktan sonra yeni yazıcı damgayı ancak komutun commit ya
    /// da geri almasından sonra okur.
    /// </summary>
    /// <exception cref="SalesCommandRejection"><paramref name="timeout"/> içinde alınamadı: 409 <c>stale</c>.</exception>
    public static Task AcquireOrderReturnsExclusiveAsync(
        LicenseDbContext db, Guid licenseId, TimeSpan timeout, CancellationToken ct) =>
        AcquireAsync(db, OrderReturnsResource(licenseId), timeout, ct, ExclusiveMode);

    /// <summary>
    /// Müşterilerin kargo kilitlerini (<see cref="ShipmentResource"/>) tekil ve adlarının ordinal sırasıyla alır (G17): iptal,
    /// banka adımları ve kargo komutları aynı adı ister, iki yazıcı birbirini kilitlenmeye sokmaz. Müşteriler çağıranın çözdüğü
    /// asıl kayıtlardır.
    /// </summary>
    public static async Task AcquireShipmentsAsync(
        LicenseDbContext db, Guid licenseId, IReadOnlyCollection<string> canonicalCustomers, CancellationToken ct)
    {
        var resources = canonicalCustomers
            .Where(c => !string.IsNullOrEmpty(c))
            .Select(c => ShipmentResource(licenseId, c))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        foreach (var resource in resources)
            await AcquireAsync(db, resource, DefaultTimeout, ct);
    }

    /// <summary>
    /// Müşteri satırlarının senkron kilitlerini (<see cref="CustomerResource"/>) tekil ve Id'lerin "N" yazımının ordinal
    /// sırasıyla alır (spec 2026-12-22 §10): her çağıranın sırası aynıdır, düzeltmenin özel ve itişin paylaşımlı kilitleri
    /// birbirini kilitlenmeye sokmaz. Kilitler TEK komut gönderiminde, sunucuda sıralı <c>sp_getapplock</c> döngüsüyle alınır:
    /// 500 satırlık itiş 500 gidiş-dönüş yapmaz. <paramref name="timeout"/> bütün küme içindir: her çağrı sunucu saatiyle
    /// kalan süre kadar bekler. İlk reddedilen kilitte (zaman aşımı, iptal, kilitlenme kurbanı) döngü durur; o ana dek alınan
    /// kilitler işlemle birlikte bırakılır. İlişkisel olmayan sağlayıcıda hiçbir şey yapmaz; açık işlem yoksa atar
    /// (<see cref="AcquireAsync"/> gibi).
    /// </summary>
    /// <param name="lockMode">Yalnız <see cref="ExclusiveMode"/> ya da <see cref="SharedMode"/>.</param>
    /// <exception cref="SalesCommandRejection">Küme <paramref name="timeout"/> içinde alınamadı (zaman aşımı, iptal ya da
    /// kilitlenme kurbanı: -1, -2, -3): 409 <c>stale</c>.</exception>
    /// <exception cref="InvalidOperationException">Açık işlem yok ya da <c>sp_getapplock</c> çağrı hatası (-999):
    /// <see cref="AcquireAsync"/> gibi programlama hatasıdır, ret değildir.</exception>
    public static async Task AcquireCustomersAsync(
        LicenseDbContext db, Guid licenseId, IReadOnlyCollection<Guid> customerIds, TimeSpan timeout, CancellationToken ct,
        string lockMode)
    {
        ArgumentNullException.ThrowIfNull(customerIds);
        if (lockMode is not (ExclusiveMode or SharedMode))
            throw new ArgumentException($"Kilit kipi yalnız {ExclusiveMode} ya da {SharedMode}.", nameof(lockMode));
        if (!db.Database.IsRelational()) return;

        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Komut kilidi yalnız açık bir işlem içinde alınır.");
        var resources = customerIds
            .Distinct()
            .OrderBy(id => id.ToString("N"), StringComparer.Ordinal)
            .Select(id => CustomerResource(licenseId, id))
            .ToList();
        if (resources.Count == 0) return;

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        // Adlar JSON dizisi olarak tek parametrede gelir (OPENJSON, uyumluluk düzeyi 130+): metin sabit, plan önbellekte kalır.
        // Son tarih sunucu saatinden; her çağrı kalan süreyle bekler (0'da yalnız hemen verilebiliyorsa alır).
        command.CommandText = """
            DECLARE @deadline datetime2(7) = DATEADD(millisecond, @timeout, SYSUTCDATETIME());
            DECLARE @result int = 0, @i int = 0, @count int, @left int, @resource nvarchar(255);
            DECLARE @resources TABLE (i int NOT NULL PRIMARY KEY, resource nvarchar(255) NOT NULL);
            INSERT INTO @resources (i, resource) SELECT CAST([key] AS int), [value] FROM OPENJSON(@names);
            SET @count = @@ROWCOUNT;
            WHILE @i < @count
            BEGIN
                SELECT @resource = resource FROM @resources WHERE i = @i;
                SET @left = DATEDIFF(millisecond, SYSUTCDATETIME(), @deadline);
                IF @left < 0 SET @left = 0;
                EXEC @result = sys.sp_getapplock
                    @Resource = @resource,
                    @LockMode = @mode,
                    @LockOwner = 'Transaction',
                    @LockTimeout = @left;
                IF @result < 0 BREAK;
                SET @i += 1;
            END
            SELECT @result;
            """;
        var namesParameter = command.CreateParameter();
        namesParameter.ParameterName = "@names";
        namesParameter.DbType = DbType.String;
        namesParameter.Size = -1;
        namesParameter.Value = JsonSerializer.Serialize(resources);
        command.Parameters.Add(namesParameter);
        var modeParameter = command.CreateParameter();
        modeParameter.ParameterName = "@mode";
        modeParameter.DbType = DbType.AnsiString;
        modeParameter.Size = 32;
        modeParameter.Value = lockMode;
        command.Parameters.Add(modeParameter);
        var timeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);
        var timeoutParameter = command.CreateParameter();
        timeoutParameter.ParameterName = "@timeout";
        timeoutParameter.DbType = DbType.Int32;
        timeoutParameter.Value = timeoutMs;
        command.Parameters.Add(timeoutParameter);
        // Komut süresi bütün kümenin bekleme süresini aşar (AcquireAsync'teki gerekçe).
        command.CommandTimeout = Math.Max(
            command.CommandTimeout, (int)Math.Ceiling(timeoutMs / 1000d) + CommandTimeoutMarginSeconds);

        EnsureGranted(await command.ExecuteScalarAsync(ct));
    }

    /// <summary>
    /// Kilidi açık işlemde alır. İşlem yoksa (ilişkisel sağlayıcıda) programlama hatasıdır: kilit bir şeyi korumazdı.
    /// </summary>
    /// <param name="lockMode">Yalnız <see cref="ExclusiveMode"/> (varsayılan) ya da <see cref="SharedMode"/>.</param>
    /// <exception cref="SalesCommandRejection">Zaman aşımı, iptal ya da kilitlenme: 409 <c>stale</c>.</exception>
    public static async Task AcquireAsync(
        LicenseDbContext db, string resource, TimeSpan timeout, CancellationToken ct, string lockMode = ExclusiveMode)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        if (resource.Length > MaxResourceLength)
            throw new ArgumentException($"Kilit adı en çok {MaxResourceLength} karakter.", nameof(resource));
        if (lockMode is not (ExclusiveMode or SharedMode))
            throw new ArgumentException($"Kilit kipi yalnız {ExclusiveMode} ya da {SharedMode}.", nameof(lockMode));
        if (!db.Database.IsRelational()) return;

        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Komut kilidi yalnız açık bir işlem içinde alınır.");

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = @resource,
                @LockMode = @mode,
                @LockOwner = 'Transaction',
                @LockTimeout = @timeout;
            SELECT @result;
            """;
        var resourceParameter = command.CreateParameter();
        resourceParameter.ParameterName = "@resource";
        resourceParameter.DbType = DbType.String;
        resourceParameter.Size = MaxResourceLength;
        resourceParameter.Value = resource;
        command.Parameters.Add(resourceParameter);
        // sp_getapplock'un @LockMode'u varchar(32), @Resource gibi nvarchar değil.
        var modeParameter = command.CreateParameter();
        modeParameter.ParameterName = "@mode";
        modeParameter.DbType = DbType.AnsiString;
        modeParameter.Size = 32;
        modeParameter.Value = lockMode;
        command.Parameters.Add(modeParameter);
        var timeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);
        var timeoutParameter = command.CreateParameter();
        timeoutParameter.ParameterName = "@timeout";
        timeoutParameter.DbType = DbType.Int32;
        timeoutParameter.Value = timeoutMs;
        command.Parameters.Add(timeoutParameter);
        // ADO.NET'in komut süresi (varsayılan 30 sn ya da bağlantı dizesinin "Command Timeout"u) kilit beklemesinden kısaysa
        // beklemeyi SqlException'la keserdi: çağıranın tanıdığı ret (409 stale) yerine işlenmemiş bir hata. Süre kilit süresi
        // artı paya uzatılır, hiç kısaltılmaz (bugünkü 5 sn'lik çağıranlar 30 sn'de kalır); 0 (sınırsız) sınırlı olur, bekleme
        // zaten kilit süresiyle sınırlıdır.
        command.CommandTimeout = Math.Max(
            command.CommandTimeout, (int)Math.Ceiling(timeoutMs / 1000d) + CommandTimeoutMarginSeconds);

        EnsureGranted(await command.ExecuteScalarAsync(ct));
    }

    /// <summary><c>sp_getapplock</c>'un dönüş kodunu çağıranın tanıdığı sonuca çevirir (<see cref="AcquireAsync"/> ve
    /// <see cref="AcquireCustomersAsync"/> aynı kuralla).</summary>
    private static void EnsureGranted(object? raw)
    {
        if (raw is not int code)
            throw new InvalidOperationException(
                "sp_getapplock geçersiz bir değer döndü: " + Convert.ToString(raw, CultureInfo.InvariantCulture));

        // 0: hemen, 1: bekledikten sonra verildi. -1 zaman aşımı, -2 iptal, -3 kilitlenme kurbanı: yarış, yeniden
        // denenebilir. -999: parametre ya da çağrı hatası.
        switch (code)
        {
            case >= 0:
                return;
            case -1 or -2 or -3:
                throw SalesCommandRejection.Stale(
                    "Aynı kayıtlar üzerinde başka bir işlem sürüyor; güncel satırlarla yeniden deneyin.");
            default:
                throw new InvalidOperationException(
                    "sp_getapplock başarısız: " + code.ToString(CultureInfo.InvariantCulture));
        }
    }
}
