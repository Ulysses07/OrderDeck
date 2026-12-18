using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Push device registration for OrderDeck Panel mobile app. The mobile
/// client registers its FCM (Android) or APNS (iOS) token here after
/// permission grant, and unregisters on logout / app uninstall feedback.
///
/// Fan-out (`new dekont`, `new order`) is owned by a dedicated push
/// service (PR #7); this controller only manages registrations.
///
/// <para><b>Cihaz bağı (Y18).</b> Kayıt, kullanıcıyı yalnız bu istekteki doğrulamanın yazdığı
/// <see cref="PanelAccess"/>'ten alır (sahip ya da eleman). Ortak Android cihazında önceki hesabın bağı yeni
/// oturuma taşınmasın diye: güncel Android paneli her kayıtta yeni ve rastgele bir <see cref="PushDevice.BindingId"/>
/// gönderir, çıkışta ve hesap değişiminde o bağı cihaz kimliği, bağ ve adresle kaldırır. Bağ göndermeyen eski
/// Android panelinin kaydı 204 alır ama pasif kalır; böylece eski uygulamada çıkış kaydı kaldırmasa ya da sonraki
/// elemanın kaydı eylemden önce reddedilse de o adrese önceki kullanıcının bildirimi gitmez. Bir adres en çok bir
/// etkin satıra bağlıdır (<see cref="PushDevice.BoundTokenIndex"/>). Bağ değeri, adres ve kimlik bilgileri yanıta
/// ve günlüğe yazılmaz.</para>
/// </summary>
[ApiController]
[Route("api/panel/devices")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelDevicesController : ControllerBase
{
    private const string Android = "android";

    /// <summary>Kayıt yarışında (bkz. <see cref="IsRegistrationRace"/>) toplam deneme sayısı.</summary>
    private const int MaxAttempts = 3;

    /// <summary>Adres kilidini bekleme sınırı (<see cref="LockTokenAsync"/>).</summary>
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);

    private readonly LicenseDbContext _db;

    public PanelDevicesController(LicenseDbContext db)
    {
        _db = db;
    }

    /// <summary>Android kaldırmasında kurulumun cihaz kimliği (Capacitor <c>Device.getId()</c>).</summary>
    public const string DeviceIdHeader = "X-OrderDeck-Device-Id";

    /// <summary>Android kaldırmasında kaldırılacak kaydın <see cref="PushDevice.BindingId"/> değeri.</summary>
    public const string BindingHeader = "X-OrderDeck-Push-Binding";

    public sealed record RegisterDeviceRequest(string DeviceId, string Platform, string PushToken, Guid? BindingId = null);

    /// <summary>
    /// Cihazı doğrulanmış oturuma bağlar. Android'de bağ yoksa (eski panel) satır pasif yazılır. Her iki durumda
    /// aynı kurulumun önceki bağı ve aynı adresin diğer hesaplardaki bağı aynı veritabanı işleminde pasifleşir.
    /// Reddedilen istek (sürüm 409, bölüm 403) bu eyleme ulaşmaz ve hiçbir satırı temizlemez.
    /// </summary>
    [HttpPost]
    [PanelAccess(PanelAudience.UsableSection)]
    public async Task<IActionResult> Register([FromBody] RegisterDeviceRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.DeviceId) ||
            string.IsNullOrWhiteSpace(req.Platform) ||
            string.IsNullOrWhiteSpace(req.PushToken))
            return Problem(title: "missing-fields", statusCode: 400);

        var platform = req.Platform.ToLowerInvariant();
        if (platform != "ios" && platform != Android)
            return Problem(title: "invalid-platform", detail: "Platform must be 'ios' or 'android'.", statusCode: 400);

        if (req.DeviceId.Length > 64) return Problem(title: "device-id-too-long", statusCode: 400);
        if (req.PushToken.Length > 512) return Problem(title: "push-token-too-long", statusCode: 400);
        if (req.BindingId == Guid.Empty) return Problem(title: "invalid-binding", statusCode: 400);

        // Kullanıcı yalnız doğrulamadan: eksik veya tutarsız istek verisinden sahip üretilmez.
        if (!TryPrincipal(out var access)) return Forbidden();

        // Android'de bağ değeri olmayan kayıt hiçbir oturuma bağlanmaz.
        var bound = platform != Android || req.BindingId is not null;
        var binding = new Binding(
            bound ? access.IsOwner : null,
            bound && !access.IsOwner ? access.OperatorId : null,
            bound ? req.BindingId : null);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await UpsertAsync(access.CustomerId, req.DeviceId, platform, req.PushToken, binding, ct);
                return NoContent();
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsRegistrationRace(ex))
            {
                // Aynı kurulum için eşzamanlı başka kayıt önce commit etti, okunan satır yazmadan önce silindi ya da bu
                // işlem kilit beklerken süre doldu / kilitlenme kurbanı oldu. İşlem geri alındı; temiz izleyiciyle
                // yeniden: o kaydın bağı da pasifleşir, adreste tek etkin bağ kalır.
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>
    /// Kendi cihaz bağını kaldırır; her zaman 204 (bulunmasa da). Android'de yalnız cihaz kimliği
    /// (<see cref="DeviceIdHeader"/>), bağ (<see cref="BindingHeader"/>) ve yoldaki adres birlikte tam eşleşen kayıt
    /// silinir — hesap değişmiş olsa da; eksik veya eski bağla hiçbir kayıt silinmez. Android dışında müşteri ve
    /// kullanıcı da eşleşmeli. Kaldırma okuma veya kayıt hakkı vermez.
    /// </summary>
    [HttpDelete("{token}")]
    [PanelAccess(PanelAudience.AnyOperator)]
    public async Task<IActionResult> Unregister(string token, CancellationToken ct)
    {
        if (!TryPrincipal(out var access)) return Forbidden();

        var deviceId = SingleHeader(DeviceIdHeader);
        Guid? binding = Guid.TryParse(SingleHeader(BindingHeader), out var parsed) && parsed != Guid.Empty
            ? parsed
            : null;
        // Android: üçü birlikte. Bağ rastgele ve her kayıtta yeni; önceki bağla gelen gecikmiş silme yeni bağa uymaz.
        if (deviceId is not null && binding is not null)
        {
            await DeleteAsync(_db.PushDevices.Where(d => d.Platform == Android && d.PushToken == token
                && d.DeviceId == deviceId && d.BindingId == binding), ct);
        }

        // Android dışı: aynı müşteri ve aynı kullanıcının kaydı.
        var customerId = access.CustomerId;
        var operatorId = access.OperatorId;
        var own = access.IsOwner
            ? _db.PushDevices.Where(d => d.RegisteredAsOwner == true)
            : _db.PushDevices.Where(d => d.RegisteredAsOwner == false && d.OperatorId == operatorId);
        await DeleteAsync(own.Where(d => d.Platform != Android && d.CustomerId == customerId && d.PushToken == token), ct);

        return NoContent();   // idempotent
    }

    [HttpGet]
    [PanelAccess(PanelAudience.OwnerOnly)]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var customerId = User.GetTenantCustomerId();
        var rows = await _db.PushDevices
            .Where(d => d.CustomerId == customerId)
            .OrderByDescending(d => d.LastSeenAt)
            .Select(d => new
            {
                id = d.Id,
                deviceId = d.DeviceId,
                platform = d.Platform,
                createdAt = d.CreatedAt,
                lastSeenAt = d.LastSeenAt
            })
            .ToListAsync(ct);
        return Ok(rows);
    }

    /// <summary>Satıra yazılacak bağ; üçü de null ise satır pasiftir.</summary>
    private sealed record Binding(bool? RegisteredAsOwner, Guid? OperatorId, Guid? BindingId);

    /// <summary>
    /// Önceki bağı kapatma ve yeni bağı kurma tek işlemde. Önce adresin kilidi (<see cref="LockTokenAsync"/>): aynı
    /// adrese eşzamanlı kayıtlar sıraya girer. Sonra aynı adresin diğer satırları pasifleşir (toplu güncelleme hedef
    /// satırları son commit'ten, kilitle okur), en son kurulumun satırı yazılır. Bir adrese etkin bağı yalnız o adresin
    /// kilidini tutan kayıt yazar; bu yüzden adres indeksinin ihlali normal yolda oluşmaz (ihlal iletisi anahtar
    /// değerini, yani adresi taşır ve EF onu SaveChangesFailed kaydına koyar). İndeks son savunma hattı olarak kalır.
    /// </summary>
    private async Task UpsertAsync(
        Guid customerId, string deviceId, string platform, string pushToken, Binding binding, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var relational = _db.Database.IsRelational();
        await using var transaction = relational ? await _db.Database.BeginTransactionAsync(ct) : null;
        if (transaction is not null) await LockTokenAsync(transaction, pushToken, ct);

        var others = _db.PushDevices.Where(d => d.PushToken == pushToken
            && !(d.CustomerId == customerId && d.DeviceId == deviceId)
            && d.RegisteredAsOwner != null);
        if (relational)
        {
            await others.ExecuteUpdateAsync(s => s
                .SetProperty(d => d.RegisteredAsOwner, (bool?)null)
                .SetProperty(d => d.OperatorId, (Guid?)null)
                .SetProperty(d => d.BindingId, (Guid?)null), ct);
        }
        else
        {
            // InMemory: toplu güncelleme yok; aynı kural izlenen varlıkla.
            foreach (var other in await others.ToListAsync(ct)) Apply(other, new Binding(null, null, null));
        }

        // Upsert by (CustomerId, DeviceId) — unique index covers this.
        var existing = await _db.PushDevices
            .FirstOrDefaultAsync(d => d.CustomerId == customerId && d.DeviceId == deviceId, ct);
        if (existing is null)
        {
            existing = new PushDevice
            {
                Id = Guid.NewGuid(),
                CustomerId = customerId,
                DeviceId = deviceId,
                CreatedAt = now,
            };
            _db.PushDevices.Add(existing);
        }
        existing.Platform = platform;
        existing.PushToken = pushToken;
        existing.LastSeenAt = now;
        Apply(existing, binding);
        if (_db.Entry(existing).State != EntityState.Added)
        {
            // RCSI'da okunan satır bayat olabilir: eşzamanlı başka kayıt bu satırı az önce pasifleştirmiş olabilir.
            // Bağ üç alanıyla bütün yazılır; yalnız değişen alanı yazmak pasif satıra yarım bağ bırakırdı. Adreste
            // ikinci etkin bağ oluşursa tekil indeks reddeder, kayıt yeniden denenir.
            foreach (var property in new[] { nameof(PushDevice.RegisteredAsOwner), nameof(PushDevice.OperatorId),
                         nameof(PushDevice.BindingId), nameof(PushDevice.PushToken) })
                _db.Entry(existing).Property(property).IsModified = true;
        }

        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Adres başına işlem sahipli uygulama kilidi (<c>sp_getapplock</c>; commit ya da geri alma bırakır). Kilit adı
    /// adresin SHA-256 özeti: adres SQL'e ve sunucunun kilit görünümlerine yalnız özet olarak gider. Özetten önce adres
    /// sütunun karşılaştırmasıyla eşit sayılan yazımları birleştirecek biçimde katlanır (sondaki boşluk atılır, büyük
    /// harfe çevrilir): harf duyarsız harmanlamada aynı indeks anahtarına düşen iki yazım aynı kilidi bekler. Fazladan
    /// katlama yalnız gereksiz bekleme doğurur, hatalı sonuç değil.
    /// </summary>
    private async Task LockTokenAsync(IDbContextTransaction transaction, string pushToken, CancellationToken ct)
    {
        var folded = pushToken.TrimEnd(' ').ToUpperInvariant();
        var resource = "orderdeck:push-token:"
            + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(folded)));

        await using var command = _db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = @resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = @timeout;
            SELECT @result;
            """;
        var resourceParameter = command.CreateParameter();
        resourceParameter.ParameterName = "@resource";
        resourceParameter.DbType = DbType.String;
        resourceParameter.Size = 255;
        resourceParameter.Value = resource;
        command.Parameters.Add(resourceParameter);
        var timeoutParameter = command.CreateParameter();
        timeoutParameter.ParameterName = "@timeout";
        timeoutParameter.DbType = DbType.Int32;
        timeoutParameter.Value = (int)LockTimeout.TotalMilliseconds;
        command.Parameters.Add(timeoutParameter);

        var raw = await command.ExecuteScalarAsync(ct);
        // 0: hemen, 1: bekledikten sonra. -1 zaman aşımı, -3 kilitlenme kurbanı: yarış, kayıt yeniden denenir.
        // -2 iptal. -999 çağrı hatası.
        switch (raw)
        {
            case int code when code >= 0:
                return;
            case -1 or -3:
                throw new RegistrationLockException();
            case -2:
                ct.ThrowIfCancellationRequested();
                throw new OperationCanceledException("Bildirim adresi kilidi iptal edildi.");
            default:
                throw new InvalidOperationException(
                    "Bildirim adresi kilidi alınamadı: " + Convert.ToString(raw, CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Adres kilidi süresinde alınamadı (ya da kilitlenme kurbanı): kayıt yarışı gibi yeniden denenir.</summary>
    private sealed class RegistrationLockException()
        : Exception("Bildirim adresi kilidi süresinde alınamadı.");

    private async Task DeleteAsync(IQueryable<PushDevice> target, CancellationToken ct)
    {
        if (_db.Database.IsRelational())
        {
            await target.ExecuteDeleteAsync(ct);
            return;
        }
        _db.PushDevices.RemoveRange(await target.ToListAsync(ct));
        await _db.SaveChangesAsync(ct);
    }

    private static void Apply(PushDevice device, Binding binding)
    {
        device.RegisteredAsOwner = binding.RegisteredAsOwner;
        device.OperatorId = binding.OperatorId;
        device.BindingId = binding.BindingId;
    }

    /// <summary>
    /// Doğrulamanın bu istekte yazdığı erişim; sahipte eleman kimliği yok, elemanda var. Tutarsızsa false: eksik
    /// eleman verisinden sahip, iptal edilmiş elemandan kayıt üretilmez.
    /// </summary>
    private bool TryPrincipal(out PanelAccess access)
    {
        access = PanelAccess.Current(HttpContext)!;
        return access is not null && access.IsOwner == (access.OperatorId is null);
    }

    private ObjectResult Forbidden() => Problem(
        title: PanelAccessFilter.SectionForbiddenTitle, detail: "Bu bölüme erişim yetkin yok.", statusCode: 403);

    /// <summary>Tek ve boş olmayan başlık değeri; eksik veya birden çok değer null.</summary>
    private string? SingleHeader(string name)
    {
        var values = Request.Headers[name];
        return values.Count == 1 && !string.IsNullOrWhiteSpace(values[0]) ? values[0] : null;
    }

    /// <summary>
    /// Kayıt yarışı mı: PushDevices'ın iki tekil indeksinden birinin ihlali (2601/2627), kilitlenme kurbanı (1205),
    /// süresinde alınamayan adres kilidi ya da okunduktan sonra silinmiş kurulum satırı (güncelleme 0 satır etkiler:
    /// önceki bağla gecikmiş Android silmesi ya da müşteri temizliği; yeni denemede satır bulunmaz, eklenir). Başka
    /// hatalar yeniden denenmez, olduğu gibi yükselir.
    /// </summary>
    private static bool IsRegistrationRace(Exception ex) =>
        ex is DbUpdateConcurrencyException or RegistrationLockException
        || (ex as Microsoft.Data.SqlClient.SqlException ?? ex.InnerException as Microsoft.Data.SqlClient.SqlException)
        is { } sql
        && (sql.Number == 1205
            || (sql.Number is 2601 or 2627
                && (sql.Message.Contains(PushDevice.BoundTokenIndex, StringComparison.Ordinal)
                    || sql.Message.Contains("IX_PushDevices_CustomerId_DeviceId", StringComparison.Ordinal))));
}
