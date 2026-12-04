using System.Linq.Expressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Privacy;

namespace OrderDeck.LicenseServer.Services.Bank;

public sealed record ObifinVerifyResult(bool Ok, string? Error, int AccountCount);

/// <summary><see cref="ObifinConnectionService.UpsertWithResultAsync"/> sonucu. <see cref="ShadowDataReset"/>: kimlik
/// değişti ve lisansın gölge satırları silindi (audit ve admin bildirimi için — silme kararı yine servisin).</summary>
public sealed record ObifinUpsertResult(ObifinConnection Connection, bool ShadowDataReset);

/// <summary>Servisin admin'e olduğu gibi gösterilebilen Türkçe doğrulama/durum mesajı: ASCII/https/uzunluk sınırları, eksik ya
/// da çözülemeyen bağlantı, sonucu belirsiz banka eklemesi (<see cref="ObifinBankAddUncertainException"/>). Admin sayfası
/// YALNIZ bunu (ve sınıflandırılmış istemci hatalarını,
/// <see cref="ObifinConnectionService.DescribeClientFailure"/>) bildirime çevirir; başka her
/// <see cref="InvalidOperationException"/>/<see cref="ArgumentException"/> (JSON, EF, DI…) programlama hatasıdır, yukarı
/// gider ve tam iziyle günlüğe düşer. Mesajda kimlik yer almaz.</summary>
public class ObifinValidationException : InvalidOperationException
{
    public ObifinValidationException(string message) : base(message) { }
}

/// <summary>Banka bağlantısı eklemenin sonucu yerelde kesinleşmedi: ya ekleme çağrısı ağ/vekil/zaman aşımıyla düştü (istek
/// Obifin'e ulaşıp kaydı açmış olabilir) ya da ekleme geçti ama ardından gelen liste alınamadı ya da listede etiket
/// bulunamadı (kayıt büyük olasılıkla Obifin'de açık, <c>BankaApiId</c> bilinmiyor). Yerel satır yazılmamıştır. Mesaj
/// Obifin'deki etiketi ve tekrar eklememe uyarısını taşır;
/// admin'e önek eklenmeden gösterilir: "eklenemedi" demek admin'i tekrar eklemeye, Obifin'de banka kimliği taşıyan ikinci
/// bir kayıt açmaya iterdi. Mesajda kimlik yer almaz.</summary>
public sealed class ObifinBankAddUncertainException : ObifinValidationException
{
    public ObifinBankAddUncertainException(string message) : base(message) { }
}

/// <summary>Kimlik (kullanıcı kodu ya da adres) değişimi lisansın gölge verisini silecekti ve çağıran buna izin vermedi
/// (<c>allowShadowReset</c>). Hiçbir şey değiştirilmemiş, hiçbir şey kaydedilmemiştir.</summary>
public sealed class ShadowResetConfirmationRequiredException : ObifinValidationException
{
    public ShadowResetConfirmationRequiredException() : base(ObifinConnectionService.ResetConfirmMessage) { }
}

/// <summary>Kimlik (kullanıcı kodu ya da adres) değişimi reddedildi: lisansta banka kararı var, karar katmanına girmiş bir eşleşme satırı
/// ya da banka onaylı bir ödeme (tasarım §13; S2b). İzin (<c>allowShadowReset</c>) bunu açmaz; onay isteyen
/// <see cref="ShadowResetConfirmationRequiredException"/>'dan türemez, sayfa "kutuyu işaretleyin" demez (S2b planı Karar 13). Hiçbir
/// şey değiştirilmemiş, hiçbir şey kaydedilmemiştir.</summary>
public sealed class ShadowResetRefusedException : ObifinValidationException
{
    public ShadowResetRefusedException() : base(ObifinConnectionService.ShadowResetRefusedMessage) { }
}

/// <summary>
/// Lisans başına Obifin bağlantısı: kimlikleri şifreli saklar (DataProtection, Netgsm kalıbı),
/// doğrular (`hesaplistesi`), banka bağlantısı ekler (banka kimliği SAKLANMAZ — spec §3) ve
/// hesap listesini yeniler. Çekim işi (<c>ObifinPollJob</c>) kimliği buradan çözer.
///
/// <para><b>Eşzamanlılık jetonu BİLEREK yok:</b> EF yalnız değişen sütunları yazar; çekim işinin imleç
/// güncellemesi ile admin'in kimlik kaydı birbirini ezmez.</para>
/// </summary>
public sealed class ObifinConnectionService
{
    /// <summary>Korunan her alanın KENDİ purpose'u olur (bkz. <c>NetgsmAccountService</c>): ortak purpose'la
    /// bir sütunun şifreli metni öbür sütuna taşınıp okutulabilirdi. Değiştirilirse mevcut kayıtlar çözülemez.</summary>
    private const string PasswordPurpose = "OrderDeck.Obifin.Password.v1";
    private const string ApiKeyPurpose = "OrderDeck.Obifin.ApiKey.v1";

    public const string UndecryptableMessage = "Saklı Obifin kimliği çözülemedi. Kimlik bilgilerini yeniden girin.";
    public const string NonAsciiMessage = "Obifin kimlik bilgileri yalnız ASCII karakter içerebilir.";
    public const string BaseUrlMessage = "BaseUrl mutlak bir https adresi olmalı.";
    public const string ResetConfirmMessage =
        "Kimlik değişikliği bu lisansın banka verisini siler (hareketler, eşleşmeler, IBAN hafızası, hesaplar, banka bağlantıları). Onaylamak için kutuyu işaretleyip tekrar kaydedin.";
    /// <summary>Banka kararı olan lisansta kimlik değişimi (<see cref="ShadowResetRefusedException"/>; tasarım §13). Onay metni
    /// değildir: kutu bu reddi açmaz.</summary>
    public const string ShadowResetRefusedMessage = "Bu lisansta banka kararları var; kimlik değişikliği banka verisini sıfırlayamaz. Kimlik değişimi ayrı bir yeniden anahtarlama işlemidir.";
    /// <summary>Onaylı sıfırlamanın eşleşme silmesi yeniden denemede de eşzamanlı bir eşleştirme yazısına takıldı ya da kimlik
    /// değişimi lisansın banka karar kilidini <see cref="ResetLockTimeout"/> içinde alamadı (uçuştaki karar yazımları bitmedi; S3a
    /// planı Karar 2); hiçbir şey kaydedilmedi.</summary>
    public const string ConcurrentMatchWriteMessage =
        "Eşzamanlı bir eşleştirme yazımı nedeniyle işlem tamamlanamadı; yeniden deneyin.";
    /// <summary>Kimlik değişiminin özel karar kilidini bekleme sınırı (<see cref="UpsertAsync"/> özeti; S3a planı Karar 2): uçuştaki
    /// karar yazımları kısa işlemlerdir, sıfırlama nadir bir yönetici işlemidir ve bekleyebilir. Karar yazarlarının sınırı
    /// <c>SalesCommandLock.DefaultTimeout</c>'tur: sıfırlama kilidi tutarken gelen yazım onu bekler, alamazsa bir kez yeniden
    /// dener.</summary>
    public static readonly TimeSpan ResetLockTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Lisansı biten bağlantının <c>LastError</c> metni (admin ekranında görünür).</summary>
    public const string LicenseEndedMessage = "Lisans sona erdi ya da iptal edildi; banka çekimi durduruldu.";
    /// <summary>KVKK K-3 öneri 3: banka modülü yayıncının veri sorumlusu bilgileri toplanmadan açılmaz
    /// (<see cref="EnsureDataControllerAsync"/>).</summary>
    public const string DataControllerMissingMessage =
        "Önce yayıncının veri sorumlusu bilgilerini girin (Müşteriler → müşteri → Veri sorumlusu bilgileri; KVKK m. 10/1-a).";
    /// <summary>Lisansı yenilenen, kendiliğinden (lisans bitişiyle) durdurulmuş bağlantının <c>LastError</c> metni
    /// (<see cref="ReviveRenewedLicensesAsync"/>).</summary>
    public const string LicenseRenewedMessage = "Lisans yenilendi; çekimi sürdürmek için Doğrula'ya basın.";
    /// <summary>Durdurulmuş (<see cref="ObifinConnectionStatus.Disabled"/>) bağlantıda Doğrula ya da Banka ekle (KVKK K-6).</summary>
    public const string StoppedConnectionMessage = "Bağlantı durdurulmuş; önce Etkinleştir.";
    /// <summary>Doğrula sürerken (Obifin yanıtı beklenirken) bağlantı başka bir istekte durduruldu: durdurma korunur, bağlantı
    /// doğrulanmış sayılmaz (<see cref="SyncServiceEndAsync"/>).</summary>
    public const string StoppedDuringCallMessage =
        "Bağlantı doğrulama sürerken durduruldu; durdurma korundu. Açmak için Etkinleştir, sonra Doğrula.";
    /// <summary>Yerel banka verisi hizmet sonunda silinmiş (<see cref="ObifinConnection.BankDataPurgedAt"/> dolu) bağlantıda kimlik
    /// değişimi (karar 21(a)). Hiçbir şey değiştirilmemiştir.</summary>
    public const string PurgedCredentialChangeMessage =
        "Bu bağlantının banka verisi hizmet sonunda silindi; Obifin tarafı 'Kaldır ve sil' bekliyor. Kullanıcı ya da adres değiştirilemez: önce 'Kaldır ve sil'.";
    /// <summary>Kimlik değişiminin onay kutusunda ve sonuç bildiriminde: değişim yalnız yerel gölge veriyi siler
    /// (<see cref="ResetShadowData"/>), eski Obifin kullanıcısında "Banka ekle" ile açılmış bağlantılar çekmeyi sürdürür. Aynı
    /// firmanın yeni (ör. salt okuma) kullanıcısında bu istenen durumdur (bağlantılar onun da veri kaynağı); başka bir Obifin
    /// hesabına geçişte onları yalnız yönetici Obifin panelinden kaldırabilir (plan karar 31).</summary>
    public const string CredentialChangeObifinSideNote =
        "Eski Obifin kullanıcısındaki banka bağlantılarına dokunulmaz; başka bir Obifin hesabına (başka firmaya) geçiliyorsa onları Obifin panelinden kaldırın.";

    /// <summary>DB sütunu 500 (<c>LicenseDbContext</c>).</summary>
    private const int LastErrorMaxLength = 500;
    /// <summary><c>BankConnection.Label</c> sütunu 80, <c>BankaKodu</c> 32 (<c>LicenseDbContext</c>). Obifin çağrısından
    /// ÖNCE denetlenir: SQL Server'da INSERT "truncated" ile patlasaydı Obifin'de banka kimliğiyle açılmış, yerelde
    /// bilinmeyen bir yetim kayıt kalır, admin'in tekrarı ikincisini açardı.</summary>
    private const int LabelMaxLength = 80;
    private const int BankaKoduMaxLength = 32;
    /// <summary><c>ObifinConnection.BaseUrl</c> ve <c>UserCode</c> sütunları 200 (<c>LicenseDbContext</c>). Kayıtta
    /// denetlenir: SQL Server "truncated" hatası admin formuna anlaşılmaz düşerdi.</summary>
    private const int BaseUrlMaxLength = 200;
    private const int UserCodeMaxLength = 200;
    /// <summary><c>BankAccount</c> sütunları (<c>LicenseDbContext</c>): Obifin'den gelen değer kırpılarak yazılır —
    /// uzun bir bildirim notu başarılı doğrulamayı DbUpdateException'a çevirmesin.</summary>
    private const int NotificationNoteMaxLength = 500;
    private const int CurrencyMaxLength = 3;
    private const int IbanMaskedMaxLength = 40;

    // Windows "Turkey Standard Time", Linux "Europe/Istanbul" (PanelStatsController kalıbı).
    public static readonly TimeZoneInfo TrZone = TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "Turkey Standard Time" : "Europe/Istanbul");

    private readonly LicenseDbContext _db;
    private readonly IObifinClient _client;
    private readonly IDataProtector _passwordProtector;
    private readonly IDataProtector _apiKeyProtector;
    private readonly IDataProtectionProvider _protection;
    private readonly BankHasher _hasher;
    private readonly ObifinOptions _opt;
    private readonly ILogger<ObifinConnectionService> _log;

    public ObifinConnectionService(LicenseDbContext db, IObifinClient client, IDataProtectionProvider protection,
        BankHasher hasher, IOptions<ObifinOptions> opt, ILogger<ObifinConnectionService> log)
    {
        _db = db; _client = client; _protection = protection;
        _passwordProtector = protection.CreateProtector(PasswordPurpose);
        _apiKeyProtector = protection.CreateProtector(ApiKeyPurpose);
        _hasher = hasher; _opt = opt.Value; _log = log;
    }

    public static DateTimeOffset TrToUtc(DateTime trLocal)
        => new DateTimeOffset(DateTime.SpecifyKind(trLocal, DateTimeKind.Unspecified), TrZone.GetUtcOffset(trLocal)).ToUniversalTime();

    /// <summary>Lisans <paramref name="now"/> anında geçerli mi: iptal edilmemiş ve süresi dolmamış (KVKK K-6). Banka modülünde
    /// lisans kuralının tek tanımı; EF sorgusuna çevrilir. <see cref="DisableEndedLicensesAsync"/> bunun değilini "bitmiş"
    /// sayar; lisans denetimleri (doğrulama, banka ekleme, kimlik değişimi ve etkinleştirme, <see cref="IsLicenseActiveAsync"/>;
    /// lisansın yenilenmesi, <see cref="ReviveRenewedLicensesAsync"/>; hizmet sonu silmesi, <c>BankServiceEndPurgeJob</c>) de
    /// bunu kullanır. Banka modülü dışında aynı yüklem lisans denetleyen controller'larda ayrıca yazılıdır; bu ifade onların
    /// yerine geçmez.</summary>
    public static Expression<Func<License, bool>> LicenseActiveAt(DateTimeOffset now)
        => l => l.RevokedAt == null && l.ExpiresAt > now;

    /// <summary>KVKK K-6: lisansı <see cref="LicenseActiveAt"/>'e göre geçerli olmayan (süresi dolmuş ya da iptal edilmiş)
    /// bağlantı <see cref="ObifinConnectionStatus.Disabled"/>'a çekilir, <see cref="ObifinConnection.DisabledAt"/> ve
    /// <see cref="LicenseEndedMessage"/> yazılır. Zaten Disabled olan atlanır (DisabledAt korunur: hizmet sonu sayacı baştan
    /// başlamaz). Süzgeç bilerek "Disabled değil", "Verified" değil: lisansı biten Failed/Unverified bağlantı da durur ve
    /// tarih alır, yoksa hizmet sonu silmesine hiç girmezdi. Statik: <see cref="BankHasher"/> istemez — çekim, "Şimdi çek" ve
    /// hesap yenileme ve hizmet sonu işi (<c>BankServiceEndPurgeJob</c>) aynı kuralı buradan kullanır.
    /// <para>Lisans uzatma (<c>AdminLicensesController.Extend</c>) bağlantıya dokunmaz; yenilenen lisansı
    /// <see cref="ReviveRenewedLicensesAsync"/> tanır.</para>
    /// <para>Çağıranın bağlamında izlenen bir bağlantı sorguya girerse aynı örnek döner (EF kimlik çözümü) ve o örnek
    /// Disabled'a çekilir: çağıran sonra durumuna bakarak çekimi bırakabilir. <c>UpdatedAt</c> ilerler: eşzamanlı bir çekim
    /// koşusu kimlik denetiminde bunu görür ve yazmadan biter. Değişen bağlantı sayısını döner.</para>
    /// <para><paramref name="onlyConnectionId"/> verilirse yalnız o bağlantı denetlenir (tek bağlantılık çekim, "Şimdi çek"):
    /// kiracı yalıtımı — başka bir lisansın satırındaki kayıt hatası bu bağlantının çekimini düşürmesin. Bütün kiracılar
    /// zamanlanmış çekim koşusunun ve hesap yenilemenin başında denetlenir.</para></summary>
    public static async Task<int> DisableEndedLicensesAsync(LicenseDbContext db, DateTimeOffset now, ILogger log,
        CancellationToken ct, Guid? onlyConnectionId = null)
    {
        var activeLicenseIds = db.Licenses.Where(LicenseActiveAt(now)).Select(l => l.Id);
        var query = db.ObifinConnections
            .Where(c => c.Status != ObifinConnectionStatus.Disabled && !activeLicenseIds.Contains(c.LicenseId));
        if (onlyConnectionId is { } connectionId) query = query.Where(c => c.Id == connectionId);
        var ended = await query.ToListAsync(ct);
        if (ended.Count == 0) return 0;
        foreach (var c in ended)
        {
            c.Status = ObifinConnectionStatus.Disabled;
            c.DisabledAt = now;
            c.LastError = LicenseEndedMessage;
            c.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        log.LogWarning("Obifin: lisansı biten {Count} bağlantı durduruldu (Disabled) — lisanslar={LicenseIds}",
            ended.Count, string.Join(",", ended.Select(c => c.LicenseId)));
        return ended.Count;
    }

    /// <summary>Lisans bugün geçerli mi (iptal edilmemiş, süresi dolmamış). Doğrulama, banka ekleme, kimlik değişimi,
    /// etkinleştirme ve hizmet sonu işi aynı kuralı kullanır: yüklem <see cref="LicenseActiveAt"/>, banka modülündeki tek
    /// tanım — burada yeniden yazılmaz. Lisans satırı yoksa false.</summary>
    public static Task<bool> IsLicenseActiveAsync(LicenseDbContext db, Guid licenseId, DateTimeOffset now, CancellationToken ct)
        => db.Licenses.Where(LicenseActiveAt(now)).AnyAsync(l => l.Id == licenseId, ct);

    /// <summary>KVKK K-3 öneri 3 (karar 23): lisansın müşterisinde veri sorumlusu bilgisi yoksa <see cref="DataControllerMissingMessage"/>
    /// fırlatır (<see cref="ObifinOptions.RequireDataControllerProfile"/> kapalıysa denetlemez). İlk bağlantı kaydı, Doğrula ve
    /// Banka ekle çağırır, Obifin'e gitmeden önce; mevcut Verified bağlantının çekimi ve saatlik hesap yenilemesi çağırmaz (veri
    /// kaybı olmasın). Lisans satırı yoksa da fırlatır (müşterisi bilinmez).</summary>
    private async Task EnsureDataControllerAsync(Guid licenseId, CancellationToken ct)
    {
        if (!_opt.RequireDataControllerProfile) return;
        var present = await _db.Licenses.Where(l => l.Id == licenseId)
            .AnyAsync(l => _db.DataControllerProfiles.Any(p => p.CustomerId == l.CustomerId), ct);
        if (!present) throw new ObifinValidationException(DataControllerMissingMessage);
    }

    /// <summary>Bağlantı Disabled'dan çıkarken hizmet sonu alanları boşalır (KVKK K-6): 30 günlük sayaç, yerel silme işareti,
    /// yönetici durdurması. Disabled'dan çıkan her yol bunu çağırır: Etkinleştir (<c>BankConnectionTerminator.ResumeAsync</c>),
    /// lisans geçerliyken kimlik değişimi (yerel verisi silinmiş bağlantıda kimlik değişimi reddedilir, karar 21(a)), başarılı
    /// doğrulama (Disabled olmayan bağlantıda bayat alanlar), lisansın yenilenmesi (<see cref="ReviveRenewedLicensesAsync"/>).
    /// Kaydetmez.</summary>
    public static void ClearServiceEnd(ObifinConnection conn)
    {
        conn.DisabledAt = null;
        conn.BankDataPurgedAt = null;
        conn.DisabledByAdmin = false;
    }

    /// <summary>KVKK K-6 + veri kaybı: kendiliğinden (lisans bitişiyle, <see cref="ObifinConnection.DisabledByAdmin"/> yanlış)
    /// Disabled'a çekilmiş bağlantının lisansı <paramref name="now"/> anında yeniden geçerliyse (<see cref="LicenseActiveAt"/>) —
    /// uzatma ya da iptalin geri alınması; ikisi de bağlantıya dokunmuyor — bağlantı Unverified'a döner, hizmet sonu alanları
    /// boşalır (<see cref="ClearServiceEnd"/>), <see cref="LicenseRenewedMessage"/> yazılır. Yoksa hizmet sonu işi 30. günde ödeme
    /// yapan yayıncının bütün banka verisini silerdi. Yerel verisi silinmiş bağlantının ilk çekim çapası açılış gününe çekilir
    /// (<see cref="ReanchorAfterLocalPurge"/>, karar 28; işareti boşaltmadan önce). Çekim yönetici Doğrula'ya basınca sürer.
    /// Yöneticinin durdurduğu bağlantı açılmaz (yönetici kararı; Etkinleştir ile açılır). Statik, <see cref="BankHasher"/>
    /// istemez (hizmet sonu işi anahtarsız da koşar). Kaydeder; açılan bağlantıların lisans kimliklerini döner.</summary>
    public static async Task<IReadOnlyList<Guid>> ReviveRenewedLicensesAsync(LicenseDbContext db, DateTimeOffset now, ILogger log,
        CancellationToken ct)
    {
        var activeLicenseIds = db.Licenses.Where(LicenseActiveAt(now)).Select(l => l.Id);
        var renewed = await db.ObifinConnections
            .Where(c => c.Status == ObifinConnectionStatus.Disabled && !c.DisabledByAdmin && activeLicenseIds.Contains(c.LicenseId))
            .ToListAsync(ct);
        if (renewed.Count == 0) return [];
        foreach (var c in renewed)
        {
            c.Status = ObifinConnectionStatus.Unverified;
            ReanchorAfterLocalPurge(c, now);   // ClearServiceEnd işareti boşaltmadan önce
            ClearServiceEnd(c);
            c.LastError = LicenseRenewedMessage;
            c.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        log.LogWarning("Obifin: lisansı yenilenen {Count} bağlantı Unverified'a çekildi, hizmet sonu silmesi iptal — lisanslar={LicenseIds}",
            renewed.Count, string.Join(",", renewed.Select(c => c.LicenseId)));
        return renewed.Select(c => c.LicenseId).ToList();
    }

    /// <summary>Plan karar 28 (KVKK Ö-5; karar 20'nin "(yeniden) bağlantıda en çok iki gün geriye" ilkesi): yerel banka verisi
    /// hizmet sonunda silinmiş (<see cref="ObifinConnection.BankDataPurgedAt"/> dolu, yani en az 30 gün durmuş) bağlantı yeniden
    /// açılırken ilk çekim çapası açılış anının TR günü − <see cref="ObifinPollJob.InitialGraceDays"/>'e çekilir
    /// (<see cref="BankDataCleanupJob.AnchorFor"/>; yalnız ileri). Yoksa Doğrula'dan sonraki ilk artımlı çekim imleçten sonraki
    /// 31 günü bir kerede çekerdi: hepsi durdurulmuş dönemin hareketleri, silinmiş verinin yerine geçerdi. İmleç kalır; çekim
    /// penceresi ve kayıt koruması çapayı zaten uygular. Yerel verisi silinmemiş (kısa) durdurmada çapa değişmez: aradaki
    /// havaleler gelir. Kaydetmez. Disabled'dan çıkış yollarında <see cref="ClearServiceEnd"/>'den ÖNCE çağrılır (işareti o
    /// boşaltır): Etkinleştir (<c>BankConnectionTerminator.ResumeAsync</c>) ve lisansın yenilenmesi
    /// (<see cref="ReviveRenewedLicensesAsync"/>).</summary>
    public static void ReanchorAfterLocalPurge(ObifinConnection conn, DateTimeOffset now)
    {
        if (conn.BankDataPurgedAt is null) return;
        var anchor = BankDataCleanupJob.AnchorFor(now);
        if (conn.InitialCollectFrom is null || conn.InitialCollectFrom < anchor) conn.InitialCollectFrom = anchor;
    }

    /// <summary>KVKK K-6: durdurulmuş (<see cref="ObifinConnectionStatus.Disabled"/>) bağlantı için Doğrula ve Banka ekle Obifin'e
    /// gitmez; durdurma çekimle birlikte işlemeyi de durdurur. Lisans bitişini önceki lisans denetimi keser, bu yönetici
    /// durdurmasını keser. Doğrula'nın hesap listesi yerel silmenin IBAN'sız bıraktığı onaylı hesabı (karar 21(a)) yeniden
    /// doldurur ve yeni hesap satırları eklerdi; hizmet sonu işi yerel verisi silinmiş bağlantıyı bir daha işlemediği için
    /// yeniden toplanan veri "Kaldır ve sil"e kadar dururdu. Banka ekle de durdurulmuş bağlantı için Obifin'de yeni bir banka
    /// çekimi başlatırdı. Yol: Etkinleştir (Unverified, hizmet sonu alanları boşalır; <c>BankConnectionTerminator.ResumeAsync</c>),
    /// sonra Doğrula.</summary>
    private static void EnsureNotStopped(ObifinConnection conn)
    {
        if (conn.Status == ObifinConnectionStatus.Disabled) throw new ObifinValidationException(StoppedConnectionMessage);
    }

    /// <summary>KVKK K-6: bağlantı eşleştirmeye açık mı — durdurulmamış (<see cref="ObifinConnectionStatus.Disabled"/> değil) ve
    /// yerel banka verisi hizmet sonunda silinmemiş. Durdurma ve lisans bitişi yalnız çekimi değil işlemeyi de durdurur: dekont
    /// bağdaştırma işi, telafi taraması, gap çözümü, onay bağdaştırması ve elle eşleme yalnız bunu tutan bağlantının lisansında
    /// koşar (talimat bittikten sonra işlemeyi sürdüren taraf kendi amacını belirleyen konuma düşer). Banka modülündeki tek tanım
    /// (<see cref="LicenseActiveAt"/> gibi); EF sorgusuna çevrilir. İki koşul ayrı ayrı sınanır: kod <c>BankDataPurgedAt</c>'i
    /// yalnız Disabled'da yazar (<c>BankConnectionTerminator.PurgeLocalDataAsync</c> durumu başta ve son adımda taze okur), elle
    /// (SQL) düzeltilmiş bir satırda da kapı tutsun.</summary>
    public static Expression<Func<ObifinConnection, bool>> MatchingActive
        => c => c.Status != ObifinConnectionStatus.Disabled && c.BankDataPurgedAt == null;

    /// <summary>Lisansın eşleştirme durumu: bağlantısı yoksa null, varsa <see cref="MatchingActive"/>. İşler (dekont
    /// bağdaştırma, telafi taraması) yalnız true'da koşar; bağdaştırıcının kendisi yalnız false'ta durur — bağlantısız lisansta
    /// banka hareketi yoktur, bugünkü davranış korunur. Lisansın tek bağlantısı vardır (tekil indeks).</summary>
    public static async Task<bool?> MatchingStateAsync(LicenseDbContext db, Guid licenseId, CancellationToken ct)
    {
        var states = await db.ObifinConnections.AsNoTracking().Where(c => c.LicenseId == licenseId)
            .Select(MatchingActive).ToListAsync(ct);
        return states.Count == 0 ? null : states[0];
    }

    /// <summary>Boş <paramref name="password"/>/<paramref name="apiKey"/> = mevcut değeri koru. Boş
    /// <paramref name="baseUrl"/> = varsayılan adres.
    /// <para>Kullanıcı kodu ya da (boş olmayan) adres değişirse eski hesabın imleci ve gölge verisi yeni hesap
    /// için anlamsızdır: imleç sıfırlanır, hareket/hesap/eşleşme/IBAN hafızası/boşluk satırları ve eski hesabın
    /// <c>BankaApiId</c>'lerini taşıyan banka bağlantıları silinir. Aynı hesaba yeni parola girmek hiçbir şeye
    /// dokunmaz.</para>
    /// <para><b>Silme kararının tek yeri burası.</b> Silinecek satır varsa ve <paramref name="allowShadowReset"/> verilmediyse
    /// (varsayılan — güvenli olan) HİÇBİR ŞEY değiştirilmeden <see cref="ShadowResetConfirmationRequiredException"/>
    /// fırlatılır; bu karar tablo başına "var mı" sorgularıyla verilir, satırlar (ham JSON dahil) yüklenmez. Satırlar
    /// yalnız izin varken yüklenir ve silinen, yüklenen kümedir. Silinecek satır yoksa onay gerekmez (imleç yine
    /// sıfırlanır). Gölge satırda iki yol da bir anlık görüntüye bakar: çekim, eşleştirici ve bağdaştırıcı karar kilidini almaz,
    /// denetimden sonra eklenen gölge satır için güvence yoktur (karar için vardır, aşağıda). Yüklenen bir eşleşmeye kayıttan önce
    /// eşzamanlı yazılırsa silme bir kez yeniden denenir (bkz. <see cref="SaveAsync"/>).</para>
    /// <para><b>Banka kararı olan lisansta kimlik değişimi reddedilir</b> (tasarım §13; S2b): karar katmanına girmiş bir eşleşme satırı
    /// ya da banka onaylı bir ödeme varsa <see cref="ShadowResetRefusedException"/> (<see cref="ShadowResetRefusedMessage"/>) izinden
    /// (<paramref name="allowShadowReset"/>) önce ve bağlantıya dokunmadan fırlatılır. O satırlar finansal karardır: yeniden doldurulan
    /// hareket yeni Obifin numarasıyla gelip yeniden sorulur ya da otomatik onaylanır, ikinci bir ödeme ve push doğardı. Kimlik değişimi
    /// ayrı bir yeniden anahtarlama işlemidir. Aynı kimliğe yeni parola reddedilmez; başka silme yolları (hesap reddi, "Kaldır ve sil",
    /// hizmet sonu, 180. gün, IBAN talebi) reddedilmez (§12).</para>
    /// <para><b>Ret düz bir okumaya dayanmaz: kimlik değişimi açık işlemde ve özel karar kilidiyle koşar</b> (tasarım §13; S3a planı
    /// Karar 2). İlişkisel sağlayıcıda işlem açılır ve lisansın banka karar kilidi ret denetiminden önce özel alınır
    /// (<see cref="BankDecisionAppLock.AcquireExclusiveAsync"/>, en çok <see cref="ResetLockTimeout"/>); ret denetimi, onay denetimi ya
    /// da yükleme, silme ve kimlik kaydı (<see cref="SaveAsync"/>'in yeniden denemesi dahil) aynı işlemde koşar, commit sonda. Karar
    /// yazarları aynı kaynağı paylaşımlı alarak yazar (<see cref="BankDecisionAppLock"/>): sıfırlama uçuştaki karar yazımının işlemi
    /// bitene dek bekler ve ret denetimi onun commit'ini görür (prod'da RCSI açık; düz okuma görmezdi). Kilit tutulurken karar
    /// yazılamaz: bekleyen yazım sıfırlamanın commit'inden sonra silinen hareketi bulamaz (547 ya da hareket yok), kaskad jetonsuz bir
    /// kararı silmez. Böylece S2b'nin üç deliği kapanır: denetimle yükleme arasında commit olan karar, yüklemeden sonra doğup kaskadla
    /// silinen satır, RCSI'da görünmeyen uçuştaki karar. Kilit süresinde alınamazsa <see cref="ConcurrentMatchWriteMessage"/>; ret, onay
    /// isteği ya da hata yolunda işlem geri alınır, hiçbir şey yazılmaz. Silmenin yeniden denemesi (kilidi almayan bir yazıyla jeton
    /// çakışması) ret denetimini kayıttan önce bir kez daha sorar. Aynı kimliğe yeni parola, ilk kayıt ve
    /// <see cref="PurgedCredentialChangeMessage"/> reddi işlem ve kilit almaz; InMemory'de işlem ve kilit yoktur.</para>
    /// <para>Yerel banka verisi hizmet sonunda silinmiş bağlantıda (<see cref="ObifinConnection.BankDataPurgedAt"/> dolu) kimlik
    /// değişimi reddedilir (<see cref="PurgedCredentialChangeMessage"/>; karar 21(a)): önce "Kaldır ve sil".</para>
    /// <para><paramref name="actor"/>: gölge veri silmesinin kalıcı imha kaydındaki yapan — yönetici sayfası
    /// <c>DataDestruction.ActorOf(User)</c> geçirir (KVKK Ö-14; kim yaptığı 24 ayda budanan denetim satırına kalmasın). Boşsa
    /// <see cref="DataDestruction.AdminActor"/>.</para>
    /// <para>İlk kayıt ve doğrulama yayıncının veri sorumlusu bilgisini ister (KVKK K-3,
    /// <see cref="ObifinOptions.RequireDataControllerProfile"/>; <see cref="DataControllerMissingMessage"/>).</para></summary>
    public async Task<ObifinConnection> UpsertAsync(Guid licenseId, string baseUrl, string userCode,
        string? password, string? apiKey, CancellationToken ct, bool allowShadowReset = false, string? actor = null)
        => (await UpsertWithResultAsync(licenseId, baseUrl, userCode, password, apiKey, ct, allowShadowReset, actor)).Connection;

    /// <summary><see cref="UpsertAsync"/>'in aynısı; gölge verinin silinip silinmediğini de döner (admin sayfasının audit
    /// kaydı ve bildirimi için — karar burada verilir, çağıran yalnız izni taşır). İlk kayıt yayıncının veri sorumlusu bilgisini
    /// ister (KVKK K-3, <see cref="ObifinOptions.RequireDataControllerProfile"/>).</summary>
    public async Task<ObifinUpsertResult> UpsertWithResultAsync(Guid licenseId, string baseUrl, string userCode,
        string? password, string? apiKey, CancellationToken ct, bool allowShadowReset = false, string? actor = null)
    {
        userCode = (userCode ?? "").Trim();
        if (userCode.Length == 0) throw new ObifinValidationException("Kullanıcı adı boş olamaz.");
        // Kimlik HTTP header'ında gider; SocketsHttpHandler ASCII dışı değeri gönderim anında anlaşılmaz bir ağ
        // hatasıyla reddeder. Kayıtta yakalanır, doğrulamada değil.
        if (!IsPrintableAscii(userCode)) throw new ObifinValidationException(NonAsciiMessage);
        if (userCode.Length > UserCodeMaxLength)
            throw new ObifinValidationException($"Kullanıcı adı en fazla {UserCodeMaxLength} karakter olabilir.");
        if (!string.IsNullOrWhiteSpace(password) && !IsPrintableAscii(password)) throw new ObifinValidationException(NonAsciiMessage);
        if (!string.IsNullOrWhiteSpace(apiKey) && !IsPrintableAscii(apiKey)) throw new ObifinValidationException(NonAsciiMessage);
        string? explicitBaseUrl = null;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            if (!(Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
                throw new ObifinValidationException(BaseUrlMessage);
            // Normalize saklanır ve karşılaştırılır: AbsoluteUri şema + ana makineyi küçük harfe çeker (DNS ve şema
            // harf duyarsız), boş yola eklediği '/' ile kullanıcının yazdığı sondaki '/' atılır (istemci zaten
            // TrimEnd('/') yapıyor). Aşağıdaki geri alınamaz gölge veri silmesi kozmetik bir farka bağlanamaz.
            explicitBaseUrl = uri.AbsoluteUri.TrimEnd('/');
            if (explicitBaseUrl.Length > BaseUrlMaxLength)
                throw new ObifinValidationException($"BaseUrl en fazla {BaseUrlMaxLength} karakter olabilir.");
        }

        var conn = await _db.ObifinConnections.FirstOrDefaultAsync(c => c.LicenseId == licenseId, ct);
        var now = DateTimeOffset.UtcNow;
        var credentialChanged = false;
        ShadowRows? shadow = null;
        if (conn is null)
        {
            if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(apiKey))
                throw new ObifinValidationException("İlk kayıtta şifre ve API anahtarı zorunlu.");
            // KVKK K-3 öneri 3 (karar 23): banka modülü yayıncının veri sorumlusu bilgileri olmadan açılmaz.
            await EnsureDataControllerAsync(licenseId, ct);
            conn = new ObifinConnection { Id = Guid.NewGuid(), LicenseId = licenseId, CreatedAt = now, Status = ObifinConnectionStatus.Unverified };
            _db.ObifinConnections.Add(conn);
        }
        else
        {
            // Boş adres "görüş yok"tur, değişiklik sayılmaz: varsayılan adres yapılandırmadan değişse de
            // aynı hesap kalır, veri silinmez.
            // Saklı adres de kırpılarak karşılaştırılır: yapılandırmadan gelen varsayılan adres '/' ile bitebilir.
            credentialChanged = !string.Equals(conn.UserCode, userCode, StringComparison.Ordinal)
                || (explicitBaseUrl is not null && !string.Equals(conn.BaseUrl.TrimEnd('/'), explicitBaseUrl, StringComparison.Ordinal));
            // Karar 21(a): yerel verisi hizmet sonunda silinmiş bağlantıda kalan Obifin kimliği, yerel banka bağlantıları ve
            // IBAN'sız onaylı hesaplar "Kaldır ve sil"in sahiplik kanıtıdır; BankDataPurgedAt sayfanın şeridini ve hizmet sonu işinin
            // hatırlatmasını tutar. Kimlik değişimi gölge veriyle kanıtı siler, lisans geçerliyse işareti de boşaltırdı: eski Obifin
            // kullanıcısındaki banka bağlantısı izlenmeden çekmeyi sürdürürdü. Lisans durumundan bağımsız reddedilir, hiçbir şey
            // değişmez; aynı kimliğe yeni parola/anahtar kimlik değişimi değildir, kaydedilir.
            if (credentialChanged && conn.BankDataPurgedAt is not null)
                throw new ObifinValidationException(PurgedCredentialChangeMessage);
        }
        // Tasarım §13, S3a planı Karar 2: kimlik değişimi ilişkisel sağlayıcıda açık işlemde ve lisansın karar kilidi özel alınarak
        // koşar (özet); kilit ret denetiminden önce. Denetimler, yükleme, silme ve kayıt bu işlemde, commit sonda; ret ya da hata
        // yolunda işlem kapanırken geri alınır. Aynı kimliğe yeni parola ve ilk kayıt işlem ve kilit almaz.
        await using var transaction = credentialChanged && _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;
        if (transaction is not null) await AcquireResetLockAsync(licenseId, ct);
        if (credentialChanged)
        {
            // Tasarım §13 (S2b): banka kararı olan lisansta sıfırlama reddedilir, izinden önce ve bağlantıya dokunmadan (özet). Kilit
            // tutuluyor: uçuştaki karar yazımı bitti (denetim commit'ini görür), yenisi sıfırlama bitene dek yazamaz.
            if (await HasBankDecisionsAsync(licenseId, ct))
                throw new ShadowResetRefusedException();
            // İzin yoksa yalnız "var mı" sorulur (satır yüklenmez): varsa onay istenir, yoksa silinecek bir şey yoktur
            // (boş küme; imleç yine sıfırlanır). İzin varsa satırlar yüklenir, silinen yüklenen kümedir. Bağlantıya
            // henüz dokunulmadı.
            if (!allowShadowReset && await HasShadowRowsAsync(licenseId, ct))
                throw new ShadowResetConfirmationRequiredException();
            shadow = allowShadowReset ? await LoadShadowRowsAsync(licenseId, ct) : ShadowRows.Empty;
        }
        conn.BaseUrl = explicitBaseUrl ?? _opt.DefaultBaseUrl;
        conn.UserCode = userCode;
        if (!string.IsNullOrWhiteSpace(password)) conn.PasswordProtected = _passwordProtector.Protect(password);
        if (!string.IsNullOrWhiteSpace(apiKey)) conn.ApiKeyProtected = _apiKeyProtector.Protect(apiKey);
        if (shadow is not null) ResetShadowData(conn, shadow, string.IsNullOrWhiteSpace(actor) ? DataDestruction.AdminActor : actor);
        // Disabled bağlantı kimlik değişince açılır — YALNIZ lisans geçerliyse (KVKK K-6: lisansı bitmiş bağlantının hizmet
        // sonu sayacı kimlik düzenlemesiyle sıfırlanmasın; açılsaydı çekim onu hemen yeni tarihle yeniden durdururdu). Açılan
        // bağlantının hizmet sonu alanları boşalır (yönetici durdurması dahil: kimliği değiştiren yönetici bağlantıyı açar).
        // BankDataPurgedAt dolu bağlantıda kimlik değişimi yukarıda reddedildi: buradan boşalan işaret yalnız bayat olabilir.
        // Karar taze durumla: okumadan beri başka bir istek bağlantıyı durdurmuş olabilir (SyncServiceEndAsync).
        await SyncServiceEndAsync(conn, ct);
        var stayDisabled = conn.Status == ObifinConnectionStatus.Disabled
            && (!credentialChanged || !await IsLicenseActiveAsync(_db, licenseId, now, ct));
        conn.Status = stayDisabled ? ObifinConnectionStatus.Disabled : ObifinConnectionStatus.Unverified;
        if (!stayDisabled) ClearServiceEnd(conn);
        conn.UpdatedAt = now;
        // Silme + kimlik yazımı tek SaveChanges (kimlik değişiminde açık işlemde, yeniden deneme dahil): yarım kalmış sıfırlama
        // olmaz.
        await SaveAsync(licenseId, shadow, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new ObifinUpsertResult(conn, shadow?.Any ?? false);
    }

    /// <summary>Kimlik değişiminin özel karar kilidi (<see cref="UpsertAsync"/> özeti; S3a planı Karar 2): açık işlemde alınır, uçuştaki
    /// karar yazımlarının işlemlerini en çok <see cref="ResetLockTimeout"/> bekler. Alınamazsa (zaman aşımı, iptal ya da kilitlenme
    /// kurbanı) <see cref="ConcurrentMatchWriteMessage"/>: hiçbir şey yazılmamıştır, çağıranın işlemi geri alınır.</summary>
    private async Task AcquireResetLockAsync(Guid licenseId, CancellationToken ct)
    {
        try
        {
            await BankDecisionAppLock.AcquireExclusiveAsync(_db, licenseId, ResetLockTimeout, ct);
        }
        catch (BankDecisionBusyException)
        {
            _log.LogWarning("Obifin kimliği değişti — lisans={LicenseId}: banka karar kilidi {Seconds} sn içinde alınamadı (uçuştaki "
                + "karar yazımı); hiçbir şey kaydedilmedi", licenseId, ResetLockTimeout.TotalSeconds);
            // Düşen sıfırlama izleyicide iz bırakmaz (SaveAsync'in kuralı). Kilit her değişiklikten önce alınır; kapsamın sonraki bir
            // kaydı yine de bir şey yazmasın.
            _db.ChangeTracker.Clear();
            throw new ObifinValidationException(ConcurrentMatchWriteMessage);
        }
    }

    /// <summary>Kimlik kaydını (ve varsa gölge veri silmesini) tek SaveChanges'te yazar. <see cref="PaymentMatch.UpdatedAt"/>
    /// eşzamanlılık jetonudur: yüklenen eşleşmenin DELETE'i <c>WHERE UpdatedAt = özgün</c> taşır. Yüklemeden sonra çekimin
    /// eşleştiricisi, telafi taraması, dekont bağdaştırması ya da admin satıra yazdıysa kayıt DbUpdateConcurrencyException'la
    /// düşer ve yazdıkları geri alınır (ilişkisel yolda EF'in kayıt noktasına; çağıranın işlemi açık kalır, aşağıda). Çakışan
    /// girdilerin HEPSİ eşleşmeyse eşleşmelerin jetonu DB'den tazelenir, banka kararı bir kez daha sorulur (varsa izleyici
    /// boşaltılır ve <see cref="ShadowResetRefusedException"/>; tasarım §13), silme BİR kez yeniden denenir; ikinci çakışma
    /// admin'e gösterilebilir <see cref="ConcurrentMatchWriteMessage"/> olur ve düşen sıfırlama izleyiciden atılır (kapsamın
    /// sonraki bir SaveChanges'i onu tamamlamasın). Başka bir varlığın çakışması eskisi gibi yukarı gider.
    /// <para>Kimlik değişiminde çağıranın açık işleminde, özel karar kilidi tutulurken koşar (<see cref="UpsertAsync"/> özeti; S3a planı
    /// Karar 2): jeton tazelemesi, ikinci ret denetimi ve yeniden deneme de bu işlemdedir. Düşen kayıt EF'in kayıt noktasına döner,
    /// yeniden deneme aynı işlemde yazar; commit'i çağıran yapar, ret ya da ikinci çakışmada işlem geri alınır. Jeton çakışması
    /// karar kilidini almayan yazılardan gelir (gölge eşleştirme ve tarama, dekont bağdaştırması, admin): karar yazarı kilit
    /// tutulurken yazamaz.</para></summary>
    private async Task SaveAsync(Guid licenseId, ShadowRows? shadow, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex) when (shadow is { Matches.Count: > 0 } && IsMatchConflict(ex))
        {
            _log.LogInformation("Obifin kimliği değişti — lisans={LicenseId}: eşleşme silinirken eşzamanlı bir yazıyla çakıştı; "
                + "jetonlar tazelenip bir kez yeniden deneniyor", licenseId);
            await RefreshMatchVersionsAsync(licenseId, shadow.Matches, ct);
            // Çakışan yazı bir karar ya da banka onayı olabilir (tasarım §13): yeniden silmeden önce bir kez daha sorulur. Düşen
            // sıfırlama izleyicide kalmaz (kapsamın sonraki bir kaydı onu tamamlamasın).
            if (await HasBankDecisionsAsync(licenseId, ct))
            {
                _db.ChangeTracker.Clear();
                throw new ShadowResetRefusedException();
            }
            RecountMatchDestruction(shadow.Matches);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException again) when (IsMatchConflict(again))
            {
                _db.ChangeTracker.Clear();
                throw new ObifinValidationException(ConcurrentMatchWriteMessage);
            }
        }
    }

    private static bool IsMatchConflict(DbUpdateConcurrencyException ex)
        => ex.Entries.Count > 0 && ex.Entries.All(e => e.Entity is PaymentMatch);

    /// <summary>Jeton tazelemesi arada başka bir yazıyla silinmiş eşleşmeyi izleyiciden ayırır: bu işlem onu silmez. İmha kaydı
    /// (<see cref="ResetShadowData"/>) yalnız bu işlemin sildiğini saysın; hiçbiri kalmadıysa kayıt düşer.</summary>
    private void RecountMatchDestruction(List<PaymentMatch> matches)
    {
        var record = _db.ChangeTracker.Entries<DataDestructionRecord>()
            .Where(e => e.State == EntityState.Added && e.Entity.Target == "PaymentMatches"
                && e.Entity.Trigger == DataDestruction.Triggers.CredentialChange)
            .Select(e => e.Entity)
            .SingleOrDefault();
        if (record is null) return;
        var deletedHere = matches.Count(m => _db.Entry(m).State == EntityState.Deleted);
        if (deletedHere == 0) _db.Entry(record).State = EntityState.Detached;
        else record.RowCount = deletedHere;
    }

    /// <summary>Silinmek üzere yüklenmiş eşleşmelerin jetonunu DB'deki değere çeker; arada silinmiş satır izleyiciden ayrılır.
    /// DELETE'in WHERE'ine yalnız anahtar ve jeton girer. Tek sorgu, satır başına Reload değil: lisansın eşleşmesi binlerce
    /// olabilir. Yalnız çakıştığı bildirilen girdi değil hepsi tazelenir: SQL Server'da EF ilk çakışan komutta durur,
    /// sonraki çakışan satırı bildirmez.</summary>
    private async Task RefreshMatchVersionsAsync(Guid licenseId, List<PaymentMatch> matches, CancellationToken ct)
    {
        var versions = await _db.PaymentMatches.AsNoTracking()
            .Where(m => m.LicenseId == licenseId)
            .Select(m => new { m.Id, m.UpdatedAt })
            .ToDictionaryAsync(m => m.Id, m => m.UpdatedAt, ct);
        foreach (var m in matches)
        {
            var entry = _db.Entry(m);
            if (versions.TryGetValue(m.Id, out var version)) entry.Property(p => p.UpdatedAt).OriginalValue = version;
            else entry.State = EntityState.Detached;
        }
    }

    /// <summary>Şifre çözülemezse null (anahtar halkası kaybı) — çağıran Failed'a çeker.</summary>
    public ObifinCredentials? TryResolveCredentials(ObifinConnection conn) => ResolveCredentials(_protection, conn);

    /// <summary>Örnek gerektirmeyen çözüm: <see cref="BankHasher"/> istemeyen yollar (<c>BankConnectionTerminator</c>) için.
    /// Amaçlar örnekle aynı (<see cref="PasswordPurpose"/>, <see cref="ApiKeyPurpose"/>); çözülemezse null.</summary>
    public static ObifinCredentials? ResolveCredentials(IDataProtectionProvider protection, ObifinConnection conn)
    {
        try
        {
            return new ObifinCredentials(conn.BaseUrl, conn.UserCode,
                protection.CreateProtector(PasswordPurpose).Unprotect(conn.PasswordProtected),
                protection.CreateProtector(ApiKeyPurpose).Unprotect(conn.ApiKeyProtected));
        }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    /// <summary>Obifin'den hesap listesini alır; başarıda bağlantı Verified, hesaplar yazılır. Lisans geçerli olmalı, bağlantı
    /// durdurulmamış olmalı. Doğrulama yayıncının veri sorumlusu bilgisini ister (KVKK K-3,
    /// <see cref="ObifinOptions.RequireDataControllerProfile"/>; <see cref="DataControllerMissingMessage"/>): bu denetimler
    /// Obifin'e gitmeden önce.</summary>
    public async Task<ObifinVerifyResult> VerifyAsync(Guid licenseId, CancellationToken ct)
    {
        var conn = await _db.ObifinConnections.FirstOrDefaultAsync(c => c.LicenseId == licenseId, ct)
            ?? throw new ObifinValidationException("Obifin bağlantısı yok.");
        // KVKK K-6: lisansı bitmiş yayıncının bankası için Obifin'e gidilmez (çekim ve hesap yenilemeyle aynı kural).
        if (!await IsLicenseActiveAsync(_db, licenseId, DateTimeOffset.UtcNow, ct))
            throw new ObifinValidationException(LicenseEndedMessage);
        await EnsureDataControllerAsync(licenseId, ct);
        EnsureNotStopped(conn);
        var creds = TryResolveCredentials(conn);
        var now = DateTimeOffset.UtcNow;
        if (creds is null)
        {
            MarkFailed(conn, UndecryptableMessage, now);
            await _db.SaveChangesAsync(ct);
            return new ObifinVerifyResult(false, UndecryptableMessage, 0);
        }
        try
        {
            var accounts = await _client.ListAccountsAsync(creds, ct);
            // Obifin yanıtı beklenirken bağlantı başka bir istekte durdurulmuş olabilir: durum kararı taze değerle.
            await SyncServiceEndAsync(conn, ct);
            MarkVerified(conn, now);
            // Durum + hesaplar tek SaveChanges'te (UpsertAccountsAsync'in sonunda): hesap yazımı patlarsa
            // Verified de kalıcı olmaz; çekim işi hesabı yazılmamış bir bağlantıyı çekmeye başlamaz.
            await UpsertAccountsAsync(conn, accounts, now, ct);
            return conn.Status == ObifinConnectionStatus.Disabled
                ? new ObifinVerifyResult(false, StoppedDuringCallMessage, accounts.Count)
                : new ObifinVerifyResult(true, null, accounts.Count);
        }
        // Çağıranın kendi iptali (sayfadan ayrıldı) Obifin'in suçu değil: Failed yazılmaz, istisna yukarı gider.
        // Zaman aşımı iptali (HttpClient.Timeout) ise geçici hata gibi ele alınır.
        catch (Exception ex) when (DescribeClientFailure(ex, ct) is { } msg)
        {
            await MarkFailedAsync(conn, ex, msg, "doğrulaması", now, ct);
            return new ObifinVerifyResult(false, msg, 0);
        }
    }

    /// <summary>Banka kimliklerini Obifin'e iletir, listeden etiketle `BankaApiId`'yi bulur; kimlikleri saklamaz.
    /// Ekle + liste başarısı doğrulamadaki gibi kaydedilir (bkz. <see cref="MarkVerified"/>). Dönüş tipi başarısızlık
    /// taşıyamadığından her istemci hatası önce bağlantıya yazılır, sonra istisnayla yukarı gider.
    /// <para><b>Bu yöntem durumu hiçbir hatada Failed'a çevirmez.</b> Çekim ve saatlik yenileme yalnız Verified bağlantıya bakar
    /// (bkz. <see cref="RefreshAccountsAsync"/>): tek bir bankanın hatası, bağlantıdaki çalışan her bankanın çekimini admin
    /// "Doğrula"ya basana dek durdururdu. Obifin kimliği gerçekten bozuksa sıradaki çekim ya da hesap yenileme Failed yazar.</para>
    /// <para><c>bankaapi/ekle</c> idempotent değil; iki çağrının hatası ve listede aranan etiket bu yüzden ayrı ele alınır:</para>
    /// <list type="bullet">
    /// <item>Obifin eklemeyi REDDETTİ (<see cref="ObifinApiException"/>, ör. yanlış web servis şifresi ya da Url): kayıt
    /// açılmadı, tekrar eklemek güvenli. Durum korunur, yalnız maskeli mesaj son hataya yazılır: red banka alanlarına
    /// dairdir, Obifin kimliğine değil — Obifin isteği header kimliğiyle doğrulamadan değerlendirip reddedemezdi.</item>
    /// <item>Ekleme çağrısı ağ/vekil/zaman aşımıyla düştü: istek Obifin'e ulaşıp kaydı açmış olabilir, sonuç belirsiz.</item>
    /// <item>Ekleme GEÇTİ ama ardından gelen liste alınamadı (Obifin reddi dahil her sınıf): kayıt Obifin'de açık,
    /// <c>BankaApiId</c> bilinmiyor.</item>
    /// <item>Ekleme ve liste GEÇTİ ama etiket listede yok (Obifin adı kırpar/normalize eder, satırı başka alanla döner ya da
    /// kaydı eşzamansız açar): kayıt büyük olasılıkla Obifin'de, <c>BankaApiId</c> bilinmiyor. İki çağrı da geçtiği için
    /// doğrulama kanıtı (<see cref="MarkVerified"/>) son hatayla birlikte kaydedilir.</item>
    /// </list>
    /// <para>Son üçünde "eklenemedi" demek admin'i tekrar eklemeye iterdi: Obifin'de banka kimliği taşıyan ikinci bir kayıt
    /// açılır, aynı hesap ve hareketler farklı Obifin Id'leriyle gelir, (LicenseId, ObifinId) tekilliği mükerreri
    /// yakalamaz. Bu yüzden <see cref="ObifinBankAddUncertainException"/> fırlatılır: mesajı Obifin'deki etiketi ve
    /// uyarıyı taşır, son hataya da o yazılır. Hatada durum korunur (geçici hata kimlik aleyhine kanıt değildir); etiket
    /// bulunamadıysa yukarıdaki doğrulama kanıtı yazılır. Yerel satır yazılmaz. Etiket sır değildir, günlüğe de düşer:
    /// Obifin'deki kayıt sonradan elle eşleştirilebilsin.</para>
    /// <para>Obifin ya da bankanın SOAP hatası gönderilen banka alanını (web servis kullanıcısı/şifresi) ham ya da HTML/XML/
    /// JSON kaçışlı yankılayabilir: <see cref="ObifinApiException"/> mesajları LastError'a, loga ve yukarıya gitmeden önce
    /// her banka alanının <see cref="ObifinRedaction.EchoForms"/> biçimleriyle maskelenir (istemcinin tanı günlüğüyle ortak
    /// kural) ve istisna maskeli mesajlarla YENİDEN kurulur — asıl istisna iç istisna olarak da taşınmaz; günlüğe istisna
    /// nesnesi değil, yalnız türü ve maskeli metin gider. Diğer sınıflar (ağ/vekil/zaman aşımı,
    /// <see cref="ObifinProtocolException"/>) banka form değeri taşımaz: istisna nesnesiyle, tam iziyle günlüğe düşer;
    /// kayda geçen metinleri zaten sabittir ("Obifin'e ulaşılamadı (Tür)").</para></summary>
    public async Task<BankConnection> AddBankConnectionAsync(Guid licenseId, string bankaKodu, string label,
        IReadOnlyDictionary<string, string> bankForm, CancellationToken ct)
    {
        // Yerel sınırlar ağ çağrısından önce (bkz. LabelMaxLength).
        label = (label ?? "").Trim();
        if (label.Length > LabelMaxLength)
            throw new ObifinValidationException($"Etiket en fazla {LabelMaxLength} karakter olabilir.");
        bankaKodu = (bankaKodu ?? "").Trim().ToLowerInvariant();
        if (bankaKodu.Length is 0 or > BankaKoduMaxLength)
            throw new ObifinValidationException($"Banka kodu 1–{BankaKoduMaxLength} karakter olmalı.");

        var conn = await _db.ObifinConnections.FirstOrDefaultAsync(c => c.LicenseId == licenseId, ct)
            ?? throw new ObifinValidationException("Önce Obifin bağlantısı kaydedilmeli.");
        // KVKK K-6: lisansı bitmiş yayıncının bankası için Obifin'e gidilmez (çekim ve hesap yenilemeyle aynı kural).
        if (!await IsLicenseActiveAsync(_db, licenseId, DateTimeOffset.UtcNow, ct))
            throw new ObifinValidationException(LicenseEndedMessage);
        // KVKK K-3 öneri 3 (karar 23): yeni banka yayıncının veri sorumlusu bilgileri olmadan eklenmez.
        await EnsureDataControllerAsync(licenseId, ct);
        EnsureNotStopped(conn);
        var creds = TryResolveCredentials(conn) ?? throw new ObifinValidationException(UndecryptableMessage);
        // Obifin tarafında tekil etiket: liste dönüşünde bunu ararız; sonucu belirsiz kalan bir denemede de admin'in
        // Obifin'de o kaydı bulacağı tek anahtar budur (mesaja ve günlüğe yazılır). Dakika damgası tek başına yetmez
        // (aynı dakikada iki ekleme — ör. iki QNB hesabı ya da belirsiz bir denemeden sonra kaydı Obifin'de bulamayan
        // admin'in tekrarı — aynı adı üretirdi; ikinci kayıt ilkinin BankaApiId'sini alır, tekil index patlar,
        // Obifin'deki kayıt yetim kalırdı) — rastgele son ek her denemeyi ayırır. Uzunluk: 18 + 1 + BankaKodu(≤32) + 1
        // + 12 + 1 + 8 ≤ 73 < 80 (Label sütunu; etiket verilmezse bu ad saklanır).
        var now = DateTimeOffset.UtcNow;
        var obifinLabel = $"OrderDeck-{licenseId.ToString("N")[..8]}-{bankaKodu}-{now:yyyyMMddHHmm}-{Guid.NewGuid().ToString("N")[..8]}";
        var form = new Dictionary<string, string>(bankForm) { ["BankaApiAdi"] = obifinLabel };
        // Maskelenecek yankılar: her banka alanının ham ve kaçışlı biçimleri (bkz. özet).
        var echoes = bankForm.Values.SelectMany(ObifinRedaction.EchoForms).ToList();
        try
        {
            await _client.AddBankConnectionAsync(creds, bankaKodu, form, ct);
        }
        catch (ObifinApiException api)
        {
            // Obifin'in açık reddi: kayıt açılmadı, tekrar eklemek güvenli. Red banka alanlarına dairdir, Obifin kimliğine
            // değil: durum korunur, yalnız maskeli son hata yazılır (bkz. özet).
            var redacted = RedactBankEcho(api, echoes);
            var msg = DescribeClientFailure(redacted, ct)!;
            _log.LogWarning("Obifin banka bağlantısı ekleme reddedildi ({ExceptionType}), durum korunuyor — lisans={LicenseId}: {Error}",
                api.GetType().Name, conn.LicenseId, msg);
            conn.LastError = msg; conn.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            throw redacted;
        }
        catch (Exception ex) when (DescribeClientFailure(ex, ct) is { } msg)
        {
            throw await RecordUncertainAddAsync(conn, ex, obifinLabel, added: false,
                "Banka bağlantısı ekleme sonucu belirsiz: Obifin kaydı açmış olabilir. Tekrar eklemeden önce Obifin listesinde " +
                $"'{obifinLabel}' etiketine bakın. Hata: {msg}", now, ct);
        }
        IReadOnlyList<ObifinBankConnectionDto> listed;
        try
        {
            listed = await _client.ListBankConnectionsAsync(creds, ct);
        }
        catch (Exception ex) when (DescribeClientFailure(ex, ct) is { } listMsg)
        {
            var msg = ex is ObifinApiException api ? DescribeClientFailure(RedactBankEcho(api, echoes), ct)! : listMsg;
            throw await RecordUncertainAddAsync(conn, ex, obifinLabel, added: true,
                $"Banka bağlantısı Obifin'e eklendi (etiket '{obifinLabel}') ama liste alınamadı; TEKRAR EKLEMEYİN. Hata: {msg}",
                now, ct);
        }
        // İki çağrı da geçti = kimlik çalışıyor; durum + satır aşağıdaki tek SaveChanges'te. Çağrılar sürerken bağlantı başka
        // bir istekte durdurulmuş olabilir: durum kararı taze değerle (durdurma korunur, yerel satır yine yazılır — Obifin'de
        // açılmış kaydın "Kaldır ve sil" için sahiplik kanıtı).
        await SyncServiceEndAsync(conn, ct);
        MarkVerified(conn, now);
        // Aynı etiket birden çok satırda görünürse (beklenmez) en büyük BankaApiId = en yeni kayıt.
        var match = listed.Where(x => string.Equals(x.Name, obifinLabel, StringComparison.Ordinal))
            .OrderByDescending(x => x.BankaApiId).FirstOrDefault();
        // Ekleme hatasız döndü: kayıt büyük olasılıkla Obifin'de, banka kimliğiyle — "eklenemedi" değil, sonucu belirsiz
        // (bkz. özet). Kaydetme, yukarıdaki doğrulama kanıtını da son hatayla birlikte yazar.
        if (match is null)
            throw await RecordUncertainAddAsync(conn, ex: null, obifinLabel, added: true,
                $"Banka bağlantısı Obifin'e eklendi (etiket '{obifinLabel}') ama listede bulunamadı; TEKRAR EKLEMEYİN. Obifin listesini kontrol edin.",
                now, ct);
        var bc = new BankConnection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ObifinConnectionId = conn.Id, BankaKodu = bankaKodu,
            BankaApiId = match.BankaApiId, Label = label.Length == 0 ? obifinLabel : label,
            Status = BankConnectionStatus.Active, CreatedAt = now,
        };
        _db.BankConnections.Add(bc);
        await _db.SaveChangesAsync(ct);
        return bc;
    }

    /// <summary>Obifin mesajlarından gönderilen banka alanlarının yankılarını (<paramref name="echoes"/>) maskeleyip istisnayı
    /// yeniden kurar; asıl istisna iç istisna olarak taşınmaz (metni banka kimliğini taşıyabilir).</summary>
    private static ObifinApiException RedactBankEcho(ObifinApiException api, IReadOnlyList<string> echoes)
        => new(api.Messages.Select(m => ObifinRedaction.Redact(m, echoes)).ToList());

    /// <summary>Banka eklemenin sonucu kesinleşmedi (bkz. <see cref="AddBankConnectionAsync"/>): durum Failed'a çevrilmez, son
    /// hata yazılır ve kaydedilir, Obifin etiketi günlüğe düşer. <see cref="ObifinApiException"/> günlüğe istisna nesnesiyle
    /// değil yalnız türü ve (maskeli) mesajla girer; diğer sınıflar banka form değeri taşımaz, istisna nesnesiyle girer.
    /// <paramref name="ex"/> null = iki çağrı da geçti ama etiket listede yok; çağıranın izlenen bağlantıya yazdığı doğrulama
    /// kanıtı bu kaydetmeyle birlikte gider. Fırlatılacak istisnayı döner.</summary>
    private async Task<ObifinBankAddUncertainException> RecordUncertainAddAsync(ObifinConnection conn, Exception? ex,
        string obifinLabel, bool added, string message, DateTimeOffset now, CancellationToken ct)
    {
        _log.LogWarning(ex is ObifinApiException ? null : ex,
            "Obifin banka bağlantısı ekleme sonucu kesinleşmedi ({ExceptionType}, ekleme geçti={Added}), durum korunuyor — " +
            "lisans={LicenseId}, Obifin etiketi={ObifinLabel}: {Error}",
            ex?.GetType().Name ?? "etiket bulunamadı", added, conn.LicenseId, obifinLabel, message);
        conn.LastError = Truncate(message, LastErrorMaxLength);
        conn.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return new ObifinBankAddUncertainException(message);
    }

    /// <summary>Hesap listesini yeniler. İstemci hatası doğrulamadaki gibi sınıflandırılıp bağlantıya yazılır;
    /// dönüş tipi başarısızlık taşıyamadığından istisna yine yukarı gider. Başarı da doğrulamadaki gibi
    /// kaydedilir — aynı uç (<c>hesaplistesi</c>), aynı kanıt (bkz. <see cref="MarkVerified"/>).
    /// <para>Yalnız Obifin'in reddi (<see cref="ObifinApiException"/>) durumu Failed'a çevirir; ağ/vekil/zaman aşımı
    /// kimlik aleyhine kanıt değildir, yalnız son hata yazılır (çekim işindeki ayrımın aynısı). Saatlik yenileme işi
    /// ve çekim yalnız Verified bağlantıya baktığından, geçici hatada Failed yazmak tek bir 502'yi admin "Doğrula"ya
    /// basana dek sessizce duran bir banka çekimine çevirirdi.</para></summary>
    public async Task<int> RefreshAccountsAsync(Guid licenseId, CancellationToken ct)
    {
        var conn = await _db.ObifinConnections.FirstOrDefaultAsync(c => c.LicenseId == licenseId, ct)
            ?? throw new ObifinValidationException("Obifin bağlantısı yok.");
        var creds = TryResolveCredentials(conn) ?? throw new ObifinValidationException(UndecryptableMessage);
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<ObifinAccountDto> accounts;
        try
        {
            accounts = await _client.ListAccountsAsync(creds, ct);
        }
        catch (Exception ex) when (DescribeClientFailure(ex, ct) is { } msg)
        {
            if (ex is ObifinApiException) await MarkFailedAsync(conn, ex, msg, "hesap yenileme", now, ct);
            else await RecordTransientFailureAsync(conn, ex, msg, "hesap yenileme", now, ct);
            throw;
        }
        await SyncServiceEndAsync(conn, ct);
        MarkVerified(conn, now);
        // Durum + hesaplar tek SaveChanges'te (doğrulamadaki gibi).
        await UpsertAccountsAsync(conn, accounts, now, ct);
        return accounts.Count;
    }

    /// <summary>Obifin kanıtını bağlantıya yazar (kaydetmez — çağıranın SaveChanges'i ile). Başarısızlık ile
    /// toparlanma kanıtı aynı uçtan gelir; yalnız başarısızlığı kaydetmek Obifin'in reddiyle Failed olmuş bir
    /// bağlantıyı, aynı uç yeniden başarı verdiğinde bile (ör. admin'in elle yenilemesi ya da banka eklemesi) insan
    /// "Doğrula"ya basana kadar yapışkan bir Failed'da bırakırdı. (Geçici hata hesap yenilemede zaten Failed yazmaz —
    /// bkz. <see cref="RefreshAccountsAsync"/>.)
    /// <para><see cref="ObifinConnectionStatus.Disabled"/>'ı kanıt (başarı ya da hata) çevirmez: aksi hâlde yenileme işi
    /// kapatılmış bağlantıyı sessizce yeniden açardı. Disabled'ı lisans bitişi (<see cref="DisableEndedLicensesAsync"/>) ve
    /// yönetici (<c>BankConnectionTerminator</c>) yazar; ondan Etkinleştir, lisans geçerliyken kimlik değişimi
    /// (<see cref="UpsertWithResultAsync"/>, Unverified'a) ve lisansın yenilenmesi (<see cref="ReviveRenewedLicensesAsync"/>)
    /// çıkarır. Doğrula ve Banka ekle Disabled bağlantıda Obifin'e hiç gitmez (<see cref="EnsureNotStopped"/>; önce
    /// Etkinleştir). Disabled bağlantıyla buraya yalnız bir yarışla gelinir: Doğrula, Banka ekle ya da saatlik hesap yenilemesi
    /// bağlantıyı okuyup Obifin'i beklerken yönetici (ya da lisans bitişi) onu durdurduysa. Çağıranlar durumu kararın hemen
    /// öncesinde tazeler (<see cref="SyncServiceEndAsync"/>): Disabled korunur, kanıt alanları (<c>LastVerifiedAt</c>,
    /// <c>LastError</c>) yazılır. Verified'a geçen bağlantının hizmet sonu alanları boşalır (<see cref="ClearServiceEnd"/>).</para></summary>
    private static void MarkVerified(ObifinConnection conn, DateTimeOffset now)
    {
        if (conn.Status != ObifinConnectionStatus.Disabled)
        {
            conn.Status = ObifinConnectionStatus.Verified;
            // DisabledAt/BankDataPurgedAt Disabled dışında anlamsız: durum hücresi ve hizmet sonu işi bayat tarih görmesin.
            ClearServiceEnd(conn);
        }
        conn.LastError = null; conn.LastVerifiedAt = now; conn.UpdatedAt = now;
    }

    /// <summary><see cref="MarkVerified"/>'ın hata yüzü: Disabled kalır, son hata yazılır.</summary>
    private static void MarkFailed(ObifinConnection conn, string msg, DateTimeOffset now)
    {
        if (conn.Status != ObifinConnectionStatus.Disabled) conn.Status = ObifinConnectionStatus.Failed;
        conn.LastError = msg; conn.UpdatedAt = now;
    }

    /// <summary>Sınıflandırılmış istemci hatasını bağlantıya yazar ve kaydeder. Kimlik bilgisi ne loga ne
    /// LastError'a girer; istisna mesajlarında kimlik yok.</summary>
    private async Task MarkFailedAsync(ObifinConnection conn, Exception ex, string msg, string operation,
        DateTimeOffset now, CancellationToken ct)
    {
        _log.LogWarning(ex, "Obifin {Operation} başarısız — lisans={LicenseId}: {Error}", operation, conn.LicenseId, msg);
        // Başarısız çağrı sürerken bağlantı durdurulmuş olabilir: Failed durdurmanın üstüne yazılmasın.
        await SyncServiceEndAsync(conn, ct);
        MarkFailed(conn, msg, now);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Durum kararından hemen önce bağlantının hizmet sonu alanlarını (<c>Status</c>, <c>DisabledAt</c>,
    /// <c>DisabledByAdmin</c>, <c>BankDataPurgedAt</c>) veritabanından tazeler: izlenen örneğin özgün VE güncel değeri taze
    /// değere çekilir, bekleyen başka değişikliklere (kimlik, kanıt alanları) dokunulmaz. Yeni (henüz kaydedilmemiş) bağlantıda
    /// bir şey yapmaz.
    /// <para>Neden: durdurma (yönetici "Durdur", "Kaldır ve sil"in ilk adımı, lisans bitişi) başka bir istekte kilitsiz commit
    /// edilir ve bağlantının eşzamanlılık jetonu yok. Doğrula, Banka ekle ve hesap yenilemesi bağlantıyı istek başında okur, sonra
    /// Obifin'i bekler (zaman aşımı 40 sn'ye kadar). Tazelemeden, başta Unverified/Failed okunmuş izlenen durum
    /// <see cref="MarkVerified"/>'da Verified'a (ya da <see cref="MarkFailed"/>'da Failed'a) çekilir ve EF, özgün değerden farklı
    /// olduğu için sütunu veritabanındaki Disabled'ın üstüne yazardı; <see cref="ClearServiceEnd"/>'in boşalttığı alanlar ise
    /// özgün değerlerine eşit kaldığından yazılmazdı (Status=Verified + DisabledByAdmin=1): çekim durdurulmuş yayıncının
    /// hareketlerini yeniden yazar, eşleştirme açılır, hizmet sonu silmesi hiç tetiklenmezdi. Taze değerle MarkVerified/MarkFailed
    /// Disabled'ı korur, alanlar değişmediği için hiç yazılmaz. Kalan pencere tazeleme ile kaydın arasıdır (aynı istek, ağ
    /// çağrısı yok).</para>
    /// </summary>
    private async Task SyncServiceEndAsync(ObifinConnection conn, CancellationToken ct)
    {
        var entry = _db.Entry(conn);
        if (entry.State is EntityState.Added or EntityState.Detached) return;
        var fresh = await _db.ObifinConnections.AsNoTracking().Where(c => c.Id == conn.Id)
            .Select(c => new { c.Status, c.DisabledAt, c.DisabledByAdmin, c.BankDataPurgedAt })
            .SingleOrDefaultAsync(ct);
        if (fresh is null) return; // arada silindi: kayıt zaten düşer
        void Sync<T>(Expression<Func<ObifinConnection, T>> property, T value)
        {
            var p = entry.Property(property);
            p.OriginalValue = value;
            p.CurrentValue = value;
            p.IsModified = false;
        }
        Sync(c => c.Status, fresh.Status);
        Sync(c => c.DisabledAt, fresh.DisabledAt);
        Sync(c => c.DisabledByAdmin, fresh.DisabledByAdmin);
        Sync(c => c.BankDataPurgedAt, fresh.BankDataPurgedAt);
    }

    /// <summary>Geçici istemci hatası (ağ/vekil/zaman aşımı): durum korunur, yalnız son hata yazılır ve kaydedilir.
    /// Kimlik ne loga ne LastError'a girer.</summary>
    private async Task RecordTransientFailureAsync(ObifinConnection conn, Exception ex, string msg, string operation,
        DateTimeOffset now, CancellationToken ct)
    {
        _log.LogWarning(ex, "Obifin {Operation} geçici hatayla düştü, durum korunuyor — lisans={LicenseId}: {Error}",
            operation, conn.LicenseId, msg);
        conn.LastError = msg; conn.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    private async Task UpsertAccountsAsync(ObifinConnection conn, IReadOnlyList<ObifinAccountDto> accounts,
        DateTimeOffset now, CancellationToken ct)
    {
        var existing = await _db.BankAccounts.Where(a => a.LicenseId == conn.LicenseId).ToListAsync(ct);
        var connections = await _db.BankConnections.Where(b => b.LicenseId == conn.LicenseId).ToListAsync(ct);
        foreach (var dto in accounts)
        {
            var row = existing.FirstOrDefault(a => a.ObifinAccountId == dto.Id);
            if (row is null)
            {
                row = new BankAccount { Id = Guid.NewGuid(), LicenseId = conn.LicenseId, ObifinAccountId = dto.Id };
                _db.BankAccounts.Add(row);
                existing.Add(row);
            }
            row.BankConnectionId = connections.FirstOrDefault(b => b.BankaApiId == dto.BankaApiId)?.Id;
            // Obifin kaynaklı metinler sütun sınırına kırpılır (bkz. NotificationNoteMaxLength). Hash 64 hex sabittir.
            row.BankaKodu = Truncate(dto.BankaKodu, BankaKoduMaxLength);
            row.IbanMasked = Truncate(BankHasher.MaskIban(dto.Iban), IbanMaskedMaxLength);
            row.Currency = Truncate(dto.Currency, CurrencyMaxLength);
            row.Active = dto.Active;
            row.LastBankSyncAt = dto.UpdatedAtTr is { } tr ? TrToUtc(tr) : null;
            // KVKK Ö-6, Ö-10: IBAN özeti ve Obifin bildirim notu yalnız onaylı (lisansa bağlanmış) hesapta yazılır. Onaysız ya da
            // reddedilmiş (EMAR dışı, ör. şahsi) hesabın onay kararı için maske yeter; ret anında ikisi imha kaydıyla boşalır
            // (BankConnectionTerminator.RejectAccountAsync). Onaysız hesapta eskiden yazılmış değer burada silinmez (kayıtsız imha
            // olurdu): ret ya da onaydan sonraki ilk yenileme onu işler.
            if (row.ApprovedAt is not null)
            {
                row.IbanHash = _hasher.HashIban(dto.Iban);
                row.NotificationNote = dto.NotificationNote is null ? null : Truncate(dto.NotificationNote, NotificationNoteMaxLength);
            }
            row.RefreshedAt = now;
        }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Kimlik değişiminde silinecek gölge satırlar (izin varken yüklenen küme; silinen de odur).</summary>
    private sealed record ShadowRows(List<PaymentMatch> Matches, List<BankTransaction> Transactions,
        List<BankAccount> Accounts, List<CustomerIbanMemory> Memories, List<PaymentMatchGap> Gaps,
        List<BankConnection> BankConnections)
    {
        /// <summary>Silinecek satır yok (izin verilmedi ve hiç satır yoktu): yalnız imleç sıfırlanır.</summary>
        public static ShadowRows Empty => new([], [], [], [], [], []);

        public bool Any => Matches.Count + Transactions.Count + Accounts.Count + Memories.Count + Gaps.Count
            + BankConnections.Count > 0;
    }

    /// <summary>Lisansta banka kararı var mı (tasarım §13; S2b): karar katmanına girmiş (Decision ≠ None) bir eşleşme satırı ya da
    /// banka onaylı (<see cref="PaymentSource.Bank"/>) bir ödeme. Varsa kimlik değişimi gölge veriyi sıfırlayamaz
    /// (<see cref="ShadowResetRefusedException"/>). Satır yüklemez.</summary>
    private async Task<bool> HasBankDecisionsAsync(Guid licenseId, CancellationToken ct)
        => await _db.PaymentMatches.AnyAsync(m => m.LicenseId == licenseId && m.Decision != PaymentMatchDecision.None, ct)
            || await _db.Payments.AnyAsync(p => p.LicenseId == licenseId && p.Source == PaymentSource.Bank, ct);

    /// <summary>Lisansın silinecek gölge satırı var mı — satır yüklemeden (onaysız yol; <see cref="LoadShadowRowsAsync"/> ile
    /// aynı tablolar).</summary>
    private async Task<bool> HasShadowRowsAsync(Guid licenseId, CancellationToken ct)
        => await _db.PaymentMatches.AnyAsync(m => m.LicenseId == licenseId, ct)
            || await _db.BankTransactions.AnyAsync(t => t.LicenseId == licenseId, ct)
            || await _db.BankAccounts.AnyAsync(a => a.LicenseId == licenseId, ct)
            || await _db.CustomerIbanMemories.AnyAsync(m => m.LicenseId == licenseId, ct)
            || await _db.PaymentMatchGaps.AnyAsync(g => g.LicenseId == licenseId, ct)
            || await _db.BankConnections.AnyAsync(b => b.LicenseId == licenseId, ct);

    /// <summary>Lisansın gölge satırlarını izlenen olarak yükler (yalnız izin varken); bir şeyi değiştirmez.</summary>
    private async Task<ShadowRows> LoadShadowRowsAsync(Guid licenseId, CancellationToken ct) => new(
        await _db.PaymentMatches.Where(m => m.LicenseId == licenseId).ToListAsync(ct),
        await _db.BankTransactions.Where(t => t.LicenseId == licenseId).ToListAsync(ct),
        await _db.BankAccounts.Where(a => a.LicenseId == licenseId).ToListAsync(ct),
        await _db.CustomerIbanMemories.Where(m => m.LicenseId == licenseId).ToListAsync(ct),
        await _db.PaymentMatchGaps.Where(g => g.LicenseId == licenseId).ToListAsync(ct),
        await _db.BankConnections.Where(b => b.LicenseId == licenseId).ToListAsync(ct));

    /// <summary>Kimlik değişti: imleç alanları null, yüklenmiş gölge satırlar silinmek üzere işaretlenir
    /// (kaydetmez — çağıranın SaveChanges'i ile tek işlem). İzlenen <c>RemoveRange</c>, <c>ExecuteDelete</c>
    /// değil: o hemen ve işlem dışı koşar, InMemory'de de yok. Nadir bir admin işlemi; satır sayısı küçük.
    /// <para>Banka bağlantıları da gider: <c>BankaApiId</c> eski Obifin hesabının kimliğidir — yeni hesapta ya
    /// yoktur ya da başkasının kaydıdır. Kalsalardı "kaldır" yeni kimlikle yabancı bir Id'ye <c>bankaapi/sil</c>
    /// atar, hesap tazeleme Id çakışmasında yanlış bağlantıya bağlardı ve yeni hesapta aynı Id ile eklenen
    /// kayıt tekil index'e (LicenseId, BankaApiId) takılırdı.</para>
    /// <para>Obifin'deki eski kayıtlara BİLEREK dokunulmaz (eski şifre ve anahtar bu çağrıya kadar <paramref name="conn"/>'da
    /// durur, kullanılmaz): olağan değişim aynı firmanın yeni kullanıcısıdır (not §5.2/1, ayrı salt okuma kullanıcı) ve eski
    /// bağlantılar onun da veri kaynağıdır; otomatik <c>bankaapi/sil</c> canlı veri akışını keser, <c>ObifinCopyDeletions</c>
    /// kaydı da bitmemiş hizmete hatırlatma ve gerçekte olmamış bir silmenin teyidini yazdırırdı. Başka firmaya geçiş için
    /// yönetici uyarılır (<see cref="CredentialChangeObifinSideNote"/>; plan karar 31).</para></summary>
    private void ResetShadowData(ObifinConnection conn, ShadowRows shadow, string actor)
    {
        var licenseId = conn.LicenseId;
        var (matches, transactions, accounts, memories, gaps, bankConnections) = shadow;
        _db.PaymentMatches.RemoveRange(matches);
        _db.BankTransactions.RemoveRange(transactions);
        _db.BankAccounts.RemoveRange(accounts);
        _db.CustomerIbanMemories.RemoveRange(memories);
        _db.PaymentMatchGaps.RemoveRange(gaps);
        _db.BankConnections.RemoveRange(bankConnections);

        // KVKK Ö-13: eski hesabın gölge verisi bu işlemde silinir; kişisel veri içermeyen imha kaydı aynı SaveChanges'te (SaveAsync
        // jeton çakışmasında yeniden dener — arada başkasının sildiği eşleşmeyi kayıttan düşer, RecountMatchDestruction —, ikinci
        // çakışmada izleyiciyi boşaltır: kayıt silmeyle birlikte düşer).
        const string criterion = "Obifin kimliği değişti";
        void Record(string target, int count) => DataDestruction.Record(_db, licenseId, target, DataDestruction.Actions.Deleted,
            count, criterion, DataDestruction.Triggers.CredentialChange, actor);
        Record("PaymentMatches", matches.Count);
        Record("BankTransactions", transactions.Count);
        Record("BankAccounts", accounts.Count);
        Record("CustomerIbanMemories", memories.Count);
        Record("PaymentMatchGaps", gaps.Count);
        Record("BankConnections", bankConnections.Count);

        var hadCursor = conn.LastObifinTransactionId is not null || conn.BackfillCompletedAt is not null || conn.LastPolledAt is not null;
        conn.LastObifinTransactionId = null;
        conn.BackfillCompletedAt = null;
        conn.InitialCollectFrom = null; // KVKK Ö-5: yeni hesap, yeni bağlantı anı
        conn.LastPolledAt = null;
        conn.LastError = null;

        // Kimlik bilgisi (kullanıcı kodu dahil) loga girmez; yalnız sayılar.
        _log.LogWarning(
            "Obifin kimliği değişti — lisans={LicenseId}: imleç sıfırlandı (vardı={HadCursor}), gölge veri silindi " +
            "(hareket={Transactions}, eşleşme={Matches}, hesap={Accounts}, IBAN hafızası={Memories}, boşluk={Gaps}, " +
            "banka bağlantısı={BankConnections})",
            licenseId, hadCursor, transactions.Count, matches.Count, accounts.Count, memories.Count, gaps.Count,
            bankConnections.Count);
    }

    /// <summary>İstemci hatasını admin ekranı için sınıflandırır; sınıf dışı istisna (ya da çağıranın kendi
    /// iptali) için null → yukarı gider. Obifin'in kendi mesajları aynen; ağ/vekil/zaman aşımı için İngilizce
    /// ağ metni ya da vekil HTML'i yerine kısa Türkçe metin + tür adı. Kimlik hiçbir dalda yer almaz.
    /// Çekim işi (<see cref="ObifinPollJob"/>) de aynı sınıflandırmayı kullanır — LastError metni tek yerden.</summary>
    public static string? DescribeClientFailure(Exception ex, CancellationToken callerToken)
    {
        var msg = ex switch
        {
            ObifinApiException api => string.Join(" | ", api.Messages),
            ObifinProtocolException or HttpRequestException => $"Obifin'e ulaşılamadı ({ex.GetType().Name})",
            OperationCanceledException when !callerToken.IsCancellationRequested => $"Obifin'e ulaşılamadı ({ex.GetType().Name})",
            _ => null,
        };
        return msg is { Length: > LastErrorMaxLength } ? msg[..LastErrorMaxLength] : msg;
    }

    private static bool IsPrintableAscii(string value) => value.All(c => c is >= ' ' and <= '~');

    private static string Truncate(string value, int max) => value.Length > max ? value[..max] : value;
}
