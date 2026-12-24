namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// <c>GET api/panel/customers/{wrongId}/username-fix/candidates?q=</c> yanıtı (spec 2026-12-22 §3 S1, §15 Adım 1, §16-1;
/// plan Görev 15; <see cref="UsernameFixCandidateReader.SearchAsync"/>): T'nin gerçek hesap adayları, sırayla, en çok
/// <see cref="UsernameFixCandidateReader.MaxCandidates"/>. ASP.NET alanları camelCase yazar; boş değerli alanlar da yazılır.
/// </summary>
/// <param name="Items">Adaylar: T'nin grubunun üyeleri önce, sonra son sipariş yeniden eskiye (satışı olmayan en sonda:
/// siparişsiz hesap da, yalnız satış dışı satırı olan hesap da), sonra Id.</param>
public sealed record UsernameFixCandidatesDto(IReadOnlyList<UsernameFixCandidateDto> Items);

/// <summary>
/// Aday aramanın bir satırı (spec §15 Adım 1): tanıtıcı, görünen ad, sipariş sayısı, son sipariş ve maskeli telefon. Sayılar
/// adayın asıl kaydı ve kopyaları üzerindendir. Telefon yalnız son 2 haneyle gelir.
/// </summary>
/// <param name="CustomerId">Adayın asıl kaydı, "N" hex: önizlemenin <c>into</c>'su olarak aynen gönderilir, önizleme sütununun
/// (<see cref="UsernameFixSideDto.CustomerId"/>) ve kartın <see cref="UsernameFixCardDto.WrongCandidateIds"/> biçimiyle
/// aynıdır.</param>
/// <param name="Platform">Adayın platformu (T'ninkiyle aynı).</param>
/// <param name="Handle">Gösterilecek tanıtıcı (<see cref="CustomerIdentity.HandleOf"/>); kullanıcı adı boş hesapta null.</param>
/// <param name="DisplayName">Görünen ad: ad soyad, boşsa platform takma adı (kartın kuralı); kanal kimliği biçimindeki ad
/// gösterilmez (<see cref="Domain.CustomerHandle.ReadableName"/>); yoksa null.</param>
/// <param name="OrderCount">Kartın satış tanımıyla sipariş sayısı (spec §16-1): basılmış, iptal edilmemiş, kargo ücreti ve
/// onaysız yedek olmayan satırlar, adayın ve kopyalarının. Tek hesaplı kişide kartın sayısıyla aynıdır; gruplu kişinin kartı
/// kişinin bütün üyelerini sayar.</param>
/// <param name="LastOrderAt">Bu satırların en yenisinin eklenme anı; böyle satırı olmayan hesapta null.</param>
/// <param name="PhoneMasked">Telefonun son 2 hanesi (<c>"*** ** 12"</c>); telefonsuz hesapta null.</param>
/// <param name="SameGroup">Aday T'nin grubunun üyesi (aynı kişinin öbür hesabı): panel bunları hızlı seçim olarak üstte
/// gösterir.</param>
public sealed record UsernameFixCandidateDto(
    string CustomerId,
    string Platform,
    string? Handle,
    string? DisplayName,
    int OrderCount,
    DateTimeOffset? LastOrderAt,
    string? PhoneMasked,
    bool SameGroup);

/// <summary>
/// <c>GET api/panel/customers/{wrongId}/username-fix?into={realId}</c> yanıtı (spec 2026-12-22 §16-2;
/// <see cref="UsernameFixPreviewService.BuildAsync"/>). ASP.NET alanları camelCase yazar; boş değerli alanlar da yazılır
/// (<see cref="AliasOwner"/> yanıtta her zaman bulunur). Id'ler "N" hex. Ret varken gövde yine tamdır,
/// <see cref="Eligible"/> false'tur. Panelde kişisel veri yalnız maskeli (son 2 karakter) ya da il/ilçe olarak gelir; ad soyad
/// maskelenmez (kart onu bugün de gösterir).
/// </summary>
/// <param name="Eligible">Ret kodu yok.</param>
/// <param name="Reasons">Spec §6 tablosunun ret kodları (<see cref="UsernameFixReasons"/>), tablo sırasıyla; uygunsa boş.</param>
/// <param name="Wrong">T'nin sütunu.</param>
/// <param name="Real">R'nin sütunu.</param>
/// <param name="WrongVersion">T'nin sürüm belirteci: <c>ChangeSeq</c> rowversion'ının 8 baytlık büyük uçlu hâli, base64;
/// uygulama isteği aynen geri gönderir.</param>
/// <param name="RealVersion">R'nin sürüm belirteci, aynı biçimde.</param>
/// <param name="Conflicts">İki tarafı dolu ve farklı birimler (<see cref="UsernameFixFieldRules.ConflictsOf"/>); telefon
/// hiçbir zaman gelmez.</param>
/// <param name="Automatic">Seçimsiz, kuralla belirlenen sonuçlar; yalnız iki taraf farklıyken.</param>
/// <param name="Moves">T'den (satır ve kopyaları) R'ye geçecek ya da R'den okunacak satır sayıları.</param>
/// <param name="DirectionWarning">T'nin canlı siparişi R'ninkinden çok (S6): uyarıdır, <see cref="Eligible"/>'ı etkilemez.</param>
/// <param name="WrongHasChatOrders">T'nin yayın dışı olmayan bir oturumda siparişi var (spec §6 sohbet siparişi notu).</param>
/// <param name="OpenShipmentFilesAfter">Düzeltmeden sonra R'nin açık (Pending/Held) kargo dosyası sayısı.</param>
/// <param name="GroupChanges">Grubu (kişi anahtarı) değişecek hesaplar (spec §8; <see cref="UsernameFixGroupRule.TargetOf"/>).</param>
/// <param name="RepresentativeAfter">Düzeltmeden sonra kartın ana hesabı ve adı.</param>
/// <param name="TitleChanges">T'nin açık kartının başlığı (ad ya da tanıtıcı) değişiyor ya da yeni ad seçime bağlı.</param>
/// <param name="LostNotes">T'de dolu not var; R'nin notu kalır, T'ninki kaybolur (spec §7).</param>
/// <param name="OtherPhoneForms">Eski yazımla, dolu ve ne T'ninkine ne R'ninkine eşit telefonla gelmiş gönderim sayısı (S5);
/// T'si aynı platformda olan başka bir düzeltme kaydının listesindeki gönderim sayılmaz
/// (<see cref="UsernameFixForms.MatchingAsync"/>).</param>
/// <param name="AliasOwner">T'nin anahtarındaki kaldırılmamış takma adın bağlı olduğu hesap (<c>alias-exists</c> metni:
/// "@… hesabına"); yoksa null. Spec §16'ya ek.</param>
public sealed record UsernameFixPreviewDto(
    bool Eligible,
    IReadOnlyList<string> Reasons,
    UsernameFixSideDto Wrong,
    UsernameFixSideDto Real,
    string WrongVersion,
    string RealVersion,
    IReadOnlyList<UsernameFixConflictDto> Conflicts,
    IReadOnlyList<UsernameFixAutomaticDto> Automatic,
    UsernameFixMovesDto Moves,
    bool DirectionWarning,
    bool WrongHasChatOrders,
    int OpenShipmentFilesAfter,
    IReadOnlyList<UsernameFixAccountDto> GroupChanges,
    UsernameFixRepresentativeDto RepresentativeAfter,
    bool TitleChanges,
    bool LostNotes,
    int OtherPhoneForms,
    UsernameFixAccountDto? AliasOwner);

/// <summary>
/// Önizlemenin bir sütunu (spec §16-2 <c>Side</c>). Sayılar satırın kendisi ve kopyaları üzerindendir. Telefon, e-posta ve
/// TCKN yalnız son 2 karakteriyle (<see cref="Observability.PiiMasker"/>), adres yalnız il/ilçe ve satırın varlığıyla gelir.
/// </summary>
/// <param name="Handle">Gösterilecek tanıtıcı; KVKK ile silinmiş satırda "(silinmiş hesap)".</param>
/// <param name="LiveOrderCount">İptal edilmemiş, kargo ücreti ve onaysız yedek olmayan siparişler; basılmamış da sayılır.</param>
/// <param name="OpenShipmentFileCount">Açık (Pending/Held) dosyalar.</param>
/// <param name="OpenFileLabelCount">Açık dosyalara bağlı, iptal edilmemiş siparişler.</param>
/// <param name="Balance">Bakiye tutarı (satır ve kopyalarının bakiye satırları toplamı).</param>
/// <param name="ReturnBatchCount">İade paketleri (spec §15'e ek); T'de kalır, okuyucular kopyayı çözer.</param>
/// <param name="PendingExchangeCount">Değişim notları, kapanmışlar dahil (spec §15'e ek).</param>
public sealed record UsernameFixSideDto(
    string CustomerId,
    string Platform,
    string? Handle,
    string? DisplayName,
    string? FullName,
    string? PhoneMasked,
    string? EmailMasked,
    string? TcknMasked,
    string? City,
    string? District,
    bool AddressLinePresent,
    int OrderCount,
    int LiveOrderCount,
    int ShipmentFileCount,
    int OpenShipmentFileCount,
    int OpenFileLabelCount,
    decimal Balance,
    bool WhatsAppConsent,
    bool SmsConsent,
    bool Blacklisted,
    int ReturnBatchCount,
    int PendingExchangeCount);

/// <summary>
/// İki tarafı dolu ve farklı birim (spec §7): operatör seçer. <see cref="Unit"/> <c>fullName|address|email|tckn</c>
/// (<see cref="UsernameFixFieldRules"/>); değerler ekran metnidir: ad soyad aynen, adres <c>"İlçe / İl"</c>, e-posta ve TCKN
/// maskeli. <see cref="Preselect"/> <c>wrong|real</c>.
/// </summary>
public sealed record UsernameFixConflictDto(string Unit, string Wrong, string Real, string Preselect);

/// <summary>
/// Seçimsiz sonuç (spec §7), yalnız iki taraf farklıyken: izinler ve alıcı öder damga kuralıyla (en yeni cevap), kara liste
/// iki tarafın VEYA'sıyla.
/// </summary>
/// <param name="Unit"><see cref="WhatsAppConsent"/>, <see cref="SmsConsent"/>, <see cref="RecipientPays"/> ya da
/// <see cref="Blacklist"/>.</param>
/// <param name="Result"><see cref="Yes"/> ya da <see cref="No"/>: düzeltmeden sonra R'deki değer.</param>
public sealed record UsernameFixAutomaticDto(string Unit, string Result)
{
    public const string WhatsAppConsent = "whatsAppConsent";
    public const string SmsConsent = "smsConsent";
    public const string RecipientPays = "recipientPays";
    public const string Blacklist = "blacklist";
    public const string Yes = "yes";
    public const string No = "no";
}

/// <summary>
/// T'nin (satır ve kopyaları) satır sayıları (spec §16-2 <c>moves</c>; plan Görev 4). Siparişler, dosyalar, bakiye hareketleri,
/// bağlar, IBAN bağları, ödemeler ve WhatsApp sohbetleri R'ye taşınır; iade paketi ve değişim notu T'de kalır ve kopya
/// zinciriyle R'den okunur.
/// </summary>
/// <param name="Balance">Bakiye SATIRI sayısı, tutar değil: T tarafının bakiyesi sıfır değilse 1, yoksa 0
/// (<see cref="CustomerIdentityMerger.RepointCounts.Balances"/> gibi). Tutar <see cref="UsernameFixSideDto.Balance"/>'tadır
/// (<c>wrong.balance</c>, <c>real.balance</c>); R'ye toplanır.</param>
public sealed record UsernameFixMovesDto(
    int Orders,
    int Shipments,
    int Balance,
    int BalanceTransactions,
    int ReturnBatches,
    int PendingExchanges,
    int ShopperLinks,
    int IbanMemories,
    int Payments,
    int WaConversations);

/// <summary>Bir hesap: "N" hex Id ve tanıtıcı (KVKK ile silinmiş hesapta "(silinmiş hesap)").</summary>
public sealed record UsernameFixAccountDto(string CustomerId, string? Handle);

/// <summary>
/// Düzeltmeden sonra kartın ana hesabı (spec §7 "Birleştirme sonrası temsil satırı"): hesap, tanıtıcı ve kartın göstereceği
/// ad. <see cref="DisplayName"/> boş olabilir: ad operatörün ad soyad seçimine bağlıysa null'dır, panel seçilen adı yazar.
/// <see cref="Handle"/> ise her zaman ön seçimle (ad soyad çakışıyorsa T'ninki) hesaplanır ve kesin değer gibi gelir. Bilinen
/// fark, seyrek: temsil satırı okunabilir adı olmayan, kanal kimlikli bir YouTube satırıysa tanıtıcı ada ya da ad soyada düşer
/// (<see cref="CustomerIdentity.HandleOf"/>); operatör R'nin ad soyadını seçerse kart önizlemedekinden başka bir tanıtıcı
/// gösterebilir. Sözleşme bilerek değişmez (seçime bağlı tanıtıcı bu durumda null'a çevrilmez); kuralı
/// <c>UsernameFixPreviewService.TitleOf</c>.
/// </summary>
public sealed record UsernameFixRepresentativeDto(string CustomerId, string? Handle, string? DisplayName);

/// <summary>
/// Müşteri kartının <c>usernameFix</c> alanı (spec 2026-12-22 §15 "Giriş", §9 #9; plan Görev 13). Kapatma anahtarından
/// bağımsız döner: anahtar kapalıyken <see cref="FixEnabled"/> false ve <see cref="WrongCandidateIds"/> boştur, ama
/// <see cref="Aliases"/> kişinin etkin takma adlarıyla gelir; operatör onları Kaldır ile durdurabilir. Alanın kendisi yalnız
/// anahtar kapalı VE kişinin etkin takma adı yokken null'dır; eski panel alanı yok sayar.
/// </summary>
/// <param name="FixEnabled">Kapatma anahtarı açık: panel düzeltme girişlerini yalnız o zaman çizer.</param>
/// <param name="WrongCandidateIds">Düzeltmenin T'si olabilecek hesaplar ("N" hex): kişinin canlı, asıl,
/// <c>CreatedByShopper</c> olmayan üyeleri, temsil kuralı sırasında; anahtar kapalıyken boş. Kesin denetim önizlemededir.</param>
/// <param name="Aliases">Kişinin üyelerine (takma adın güncel asıl kaydı) hedeflenen kaldırılmamış takma adlar, düzeltme
/// anı sırasıyla.</param>
public sealed record UsernameFixCardDto(
    bool FixEnabled, IReadOnlyList<string> WrongCandidateIds, IReadOnlyList<UsernameAliasDto> Aliases);

/// <summary>
/// Kartın bir "eski yazım" satırı (spec §15). Çakışma uyarısı yalnız bir andır: eski yazımla kayıt olan öbür kişinin adı ya da
/// telefonu gelmez (S5 kural 3). KVKK ile silinmiş hedefte iki tanıtıcı da "(silinmiş hesap)"tır
/// (<see cref="CustomerIdentity.PurgedText"/>): silinmiş üyenin hesabı karta taşınmaz.
/// </summary>
/// <param name="AliasId">Takma ad: Kaldır'ın (<c>DELETE {customerId}/username-aliases/{aliasId}</c>) Id'si.</param>
/// <param name="Platform">Eski yazımın platformu.</param>
/// <param name="Handle">Eski yazımın tanıtıcısı (<see cref="Domain.CustomerHandle.For"/>; kartın tanıtıcı kuralı).</param>
/// <param name="CreatedAt">Düzeltmenin anı.</param>
/// <param name="ConflictSeenAt">Eski yazımla ve farklı telefonla gelen son formun alınış anı; yoksa null.</param>
/// <param name="TargetCustomerId">Takma adın güncel hedefi ("N" hex; spec §15'e ek): gruplu kartın başlığı temsil satırını
/// gösterir, Kaldır onayı ise takma adın bağlı olduğu hesabı söyler.</param>
/// <param name="TargetHandle">Hedefin tanıtıcısı; kullanıcı adı okunamayan hedefte null (panel Kaldır onayında hesap adı
/// yazmaz: "bu hesaba"; silinmiş hedefte de aynı).</param>
public sealed record UsernameAliasDto(
    Guid AliasId, string Platform, string Handle, DateTimeOffset CreatedAt, DateTimeOffset? ConflictSeenAt,
    string TargetCustomerId, string? TargetHandle);
