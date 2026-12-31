using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using OrderDeck.Core.Customers;

namespace OrderDeck.Core.Storage.Repositories;

/// <summary>Form yazımlarının kipi (Bölüm C kural 3, U14).</summary>
public enum IntakeApplyMode
{
    /// <summary>Kural 3: birim, formun SubmittedAt'i yerel damgadan yeniyse ya da yerel birim
    /// damgasızsa yazılır, damga = SubmittedAt.</summary>
    Stamped,
    /// <summary>U14 — taze bilgisayarın ilk tam oynatması: yalnız BOŞ ve damgasız birim, damga
    /// yazılmaz, her şey SyncApplyGuard altında; LastSeenAt ilerlemez.</summary>
    FillOnly,
}

/// <summary>Operatörün elle yazdığı tanıtıcının çözümü (<see cref="CustomerRepository.FindByTypedHandle"/>).</summary>
/// <param name="Customer">Bulunan müşteri; bulunamadıysa ya da aday belirsizse null.</param>
/// <param name="Ambiguous">Yazılan ad birden çok müşteriyle eşleşti: hiçbiri seçilmedi, işlem yapılmamalı.</param>
public readonly record struct TypedHandleMatch(Customer? Customer, bool Ambiguous);

/// <summary>Bir kişinin "Basılanlar" arama terimleri (<see cref="CustomerRepository.GetPersonSearchTerms"/>).</summary>
/// <param name="Texts">Canlı üyelerin kullanıcı adı, ad soyadı ve görünen adı (boşlar hariç).</param>
/// <param name="Phones">Canlı üyelerin <see cref="PhoneNormalizer.NormalizeTr"/> telefonları (geçersizler hariç).</param>
public sealed record PersonSearchTerms(IReadOnlyList<string> Texts, IReadOnlyList<string> Phones);

public sealed class CustomerRepository
{
    private readonly IDbConnectionFactory _factory;
    public CustomerRepository(IDbConnectionFactory factory) => _factory = factory;

    /// <summary>
    /// KVKK boşaltma atamaları. Tek metinde tutuluyor çünkü iki yerden
    /// kullanılıyor (<see cref="ScrubPersonalData"/> ve
    /// <see cref="ScrubIfTombstonedSql"/>); ikisinin ayrışması, bir yoldan
    /// açılan satırın öbüründen temizlenmemesi demek olurdu.
    ///
    /// Neyin KALDIĞI ve gerekçesi <see cref="ScrubPersonalData"/>'da yazılı.
    ///
    /// <para>Şirket adına fatura bloğu (göç 056; spec 2026-12-23 §9, §10: kişisel veri gibi işlenir) sekiz parçasıyla
    /// boşalır; damgası (<c>InvoiceChangedAt</c>) öbür birimlerin damgaları gibi kalır.</para>
    /// </summary>
    private const string ScrubAssignments = @"
        DisplayName     = '[Silindi]',
        FullName        = NULL,
        Address         = NULL,
        City            = NULL,
        District        = NULL,
        Phone           = NULL,
        Email           = NULL,
        Tckn            = NULL,
        AvatarUrl       = NULL,
        WhatsAppConsent = 0,
        SmsConsent      = 0,
        InvoiceTitle                 = NULL,
        InvoiceTaxNumber             = NULL,
        InvoiceTaxOffice             = NULL,
        InvoiceEInvoiceDeclared      = NULL,
        InvoiceAddressSameAsShipping = NULL,
        InvoiceCity                  = NULL,
        InvoiceDistrict              = NULL,
        InvoiceAddress               = NULL";

    /// <summary>Boş ya da yalnız boşluk → null; değilse kırpılmış değer. Formdan gelen
    /// boş alan bir birim DEĞİLDİR, yazılmaz (bağlayıcı kural 3).</summary>
    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>
    /// R11-D01: "bu satırın kimliği silinmişse temizle." Satır AÇAN her yol,
    /// açtığı satır için bunu AYNI işlemde koşar.
    ///
    /// <para>Karar öncesinde "if purged" okuyup dallanmıyoruz: okuma ile yazma
    /// arasındaki pencerede inen bir tombstone kaçardı. Karar burada, uygulanan
    /// yazının <c>WHERE</c>'inde. <c>PurgedAt</c> tombstone'un tarihinden
    /// alınır — satır yeni açıldığı için silme anı "şimdi" değil, sunucunun
    /// bildirdiği andır.</para>
    ///
    /// <para><b>U16 — kimlik anahtarıyla da eşler.</b> <c>t.Username</c>
    /// kolonunun NOCASE harmanı yalnız ASCII katlar ("ŞEYMA" ≠ "şeyma"); kimlik
    /// anahtarı ASCII dışı harf farkını da yakalar. Önceki sürümün açtığı satırda
    /// <c>Customer.IdentityKey</c> NULL olabilir: o zaman yalnız ad eşleşmesi
    /// (bugünkü davranış). <c>MIN</c>: iki yazım da eşleşirse ilk silme tarihi
    /// (adli kayıt).</para>
    ///
    /// <para><c>internal</c>: senkron deposu sunucudan eklediği satırda da koşar.</para>
    /// </summary>
    internal const string ScrubIfTombstonedSql = @"
        UPDATE Customer
        SET " + ScrubAssignments + @",
            PurgedAt = COALESCE(PurgedAt, (
                SELECT MIN(t.PurgedAt) FROM CustomerPurgeTombstone t
                WHERE t.Platform = Customer.Platform
                  AND (t.Username = Customer.Username OR t.IdentityKey = Customer.IdentityKey)))
        WHERE Id = @id
          AND EXISTS (
                SELECT 1 FROM CustomerPurgeTombstone t
                WHERE t.Platform = Customer.Platform
                  AND (t.Username = Customer.Username OR t.IdentityKey = Customer.IdentityKey))";

    /// <summary>
    /// Sunucunun "bu asıl kayıt silindi" dediği satırı (satış akışının müşteri taslağı, spec 2026-10-13 §4.4, §9)
    /// boşaltır: <see cref="ScrubIfTombstonedSql"/> ile aynı atamalar, <c>PurgedAt</c> sunucunun silme anı (ilk tarih
    /// korunur). Mezar taşı yazmaz — kimlik düzeyindeki kararı müşteri akışının silme öğesi getirir; bu yalnız
    /// açılan satırın kişisel alanlarının o ana kadar boş ve kapılı kalmasıdır (yazımlar <c>PurgedAt IS NULL</c>'a
    /// bağlı). Parametreler <c>@id</c>, <c>@purgedAt</c>.
    /// </summary>
    internal const string ScrubAsPurgedSql = @"
        UPDATE Customer
        SET " + ScrubAssignments + @",
            PurgedAt = COALESCE(PurgedAt, @purgedAt)
        WHERE Id = @id";

    /// <summary>
    /// Kimlik başına tek silme kararı. <c>MIN</c>: tekrarlanan bildirim İLK
    /// silme tarihini korur (tarih adli kayıt). Tek metinde, çünkü
    /// <see cref="RecordPurge"/> kanonik kimlik ve (R12-D01) YouTube alias'ı
    /// için aynı ifadeyi koşar. Kimlik anahtarı (U16) da yazılır; satır zaten
    /// varsa dolu anahtar korunur.
    /// </summary>
    private const string TombstoneUpsertSql = @"
        INSERT INTO CustomerPurgeTombstone (Platform, Username, PurgedAt, IdentityKey)
        VALUES (@platform, @username, @purgedAtUnix, @key)
        ON CONFLICT(Platform, Username) DO UPDATE SET
            PurgedAt    = MIN(CustomerPurgeTombstone.PurgedAt, excluded.PurgedAt),
            IdentityKey = COALESCE(CustomerPurgeTombstone.IdentityKey, excluded.IdentityKey)";

    /// <param name="write">Doluysa çağıranın paketinde (U12: <c>LabelService.Add</c> müşteriyi ve
    /// etiketi tek işlemde yazar). Boşsa kendi işlemi — davranış değişmez.</param>
    public void Insert(Customer c, DbWrite? write = null)
    {
        if (write is not null)
        {
            InsertCore(write.Connection, write.Transaction, c);
            return;
        }
        using var conn = _factory.Open();
        using var tx = conn.BeginTransaction();
        InsertCore(conn, tx, c);
        tx.Commit();
    }

    private static void InsertCore(System.Data.IDbConnection conn, System.Data.IDbTransaction tx, Customer c)
    {
        conn.Execute(
            @"INSERT INTO Customer
              (Id, Platform, Username, IdentityKey, DisplayName, AvatarUrl, FirstSeenAt, LastSeenAt,
               IsBlacklisted, BlacklistReason, Notes,
               TotalLabelsPrinted, TotalAmount, BlacklistedAt, Address, Phone,
               RecipientPaysActive, GroupId, Email, Tckn, WhatsAppConsent, SmsConsent, FullName,
               City, District)
              VALUES
              (@Id, @Platform, @Username, @IdentityKey, @DisplayName, @AvatarUrl, @FirstSeenAt, @LastSeenAt,
               @IsBlacklisted, @BlacklistReason, @Notes,
               @TotalLabelsPrinted, @TotalAmount, @BlacklistedAt, @Address, @Phone,
               @RecipientPaysActive, @GroupId, @Email, @Tckn, @WhatsAppConsent, @SmsConsent, @FullName,
               @City, @District)",
            new
            {
                c.Id, c.Platform, c.Username,
                // U6: kimlik anahtarını C# yazar (tetikleyici değil — bkz. göç 045). Birim
                // damgalarını INSERT tetikleyicisi basar: dolu birim = şimdi.
                IdentityKey = CustomerIdentity.KeyOrNull(c.Username),
                c.DisplayName, c.AvatarUrl,
                c.FirstSeenAt, c.LastSeenAt,
                IsBlacklisted = c.IsBlacklisted ? 1 : 0,
                c.BlacklistReason, c.Notes,
                c.TotalLabelsPrinted, c.TotalAmount, c.BlacklistedAt, c.Address, c.Phone,
                RecipientPaysActive = c.RecipientPaysActive ? 1 : 0,
                c.GroupId, c.Email, c.Tckn,
                WhatsAppConsent = c.WhatsAppConsent ? 1 : 0,
                SmsConsent = c.SmsConsent ? 1 : 0,
                c.FullName, c.City, c.District
            }, tx);

        // R11-D01: chat akışı/ingest bu yoldan satır açar. Kimlik KVKK ile
        // silinmişse satır boş DOĞAR — silinen kişi yayına tek yorum yazdığı
        // anda takma adı ve avatarıyla geri gelmesin diye. Satırın kendisi
        // açılıyor çünkü etiket/sipariş ona bağlanacak; bariyer de o satır
        // (PurgedAt dolu → tüm güncelleme yolları kapalı).
        conn.Execute(ScrubIfTombstonedSql, new { id = c.Id }, tx);
    }

    /// <summary>Kargo PR F: vendor "Alıcı Ödemeli" seçince true,
    /// sevkıyat tamamlanınca (gelecek future PR) false.</summary>
    public void SetRecipientPaysActive(string customerId, bool active, DbWrite? write = null)
    {
        _factory.Execute(write,
            "UPDATE Customer SET RecipientPaysActive=@active WHERE Id = " + CustomerIdSql.Resolve("@customerId"),
            new { customerId, active = active ? 1 : 0 });
    }

    /// <summary>Yazma kilidi altında kapsamı denetler. Kapsamın yerel okumaları verilen işlemle yapılır.
    /// Beklenen asıl kayıt ve silinmemişlik aynı UPDATE içinde sınanır.</summary>
    public bool TrySetRecipientPaysActiveIfPresent(string customerId, string expectedResolvedId, bool active,
        Func<DbWrite, bool> isScopeCurrent)
    {
        using var write = DbWrite.Begin(_factory);
        if (!isScopeCurrent(write)) return false;

        var updated = write.Connection.Execute(
            "UPDATE Customer SET RecipientPaysActive = @active WHERE PurgedAt IS NULL AND Id = @expectedResolvedId AND Id = "
            + CustomerIdSql.Resolve("@customerId"),
            new { customerId, expectedResolvedId, active = active ? 1 : 0 }, write.Transaction);
        if (updated == 0) return false;

        write.Commit();
        return true;
    }

    /// <summary>Onaylanan üyeler, alıcı ödemeli tercihleri ve varsa banka kapsamı yazma kilidi altında
    /// hâlâ geçerliyse kişinin silinmemiş üyelerindeki açık işaretleri temizler.</summary>
    public bool TryClearRecipientPaysForPerson(string customerId, IReadOnlyCollection<PaymentPersonMember> expectedMembers,
        Func<DbWrite, bool>? isScopeCurrent = null)
    {
        // Aynı işaret daha yeni bir karar olabilir. Telefon gibi ilgisiz alanlar ve üye sırası onayı bozmaz.
        static (string Id, bool Purged, bool Active, long? ChangedAt) Snapshot(PaymentPersonMember member) =>
            (member.Id, member.Purged, member.RecipientPaysActive, member.RecipientPaysChangedAt);

        using var write = DbWrite.Begin(_factory);
        var person = ReadPaymentPerson(write.Connection, write.Transaction, customerId);
        if (isScopeCurrent?.Invoke(write) == false || person.Members.Count == 0 ||
            person.Members.Count != expectedMembers.Count ||
            !person.Members.Select(Snapshot).ToHashSet().SetEquals(expectedMembers.Select(Snapshot)))
            return false;

        // Tekil yazım gibi yalnız bayrak kolonunu değiştirir. 045'in tetikleyicileri
        // değişen üyeye damga ve yeni SyncSeq verir.
        write.Connection.Execute(
            "UPDATE Customer SET RecipientPaysActive = 0 WHERE Id = @Id AND PurgedAt IS NULL AND RecipientPaysActive <> 0",
            person.Members.Where(m => !m.Purged && m.RecipientPaysActive).Select(m => new { m.Id }),
            write.Transaction);
        write.Commit();
        return true;
    }

    /// <summary>
    /// "Şirket faturasını kaldır" (spec 2026-12-23 §8): onaylanan kişinin bütün canlı (silinmemiş) satırlarında fatura
    /// bloğunu damgalı boş yapar. Sekiz parça <see cref="InvoiceBlock.ColumnsOf"/>'un boş bloğuyla (sekizi NULL; yazar
    /// sözleşmesi), damga açık: <c>MAX(nowMs, eski damga + 1)</c>. Açık damgayı göç 056'nın damga tetikleyicisi ezmez;
    /// SyncSeq ilerler, satırlar gönderilir, kaldırma bütün bilgisayarlara yayılır. Damgalı boş blok bir değerdir
    /// (kaldırılmış): kaldırmadan önce gönderilmiş, geç işlenen form bloğu geri getirmez; sonra gönderilen getirir.
    /// <para>Yazma kilidi altında: üyelik <see cref="ReadPaymentPerson"/>'la, canlı üyelerin (Id, blok damgası) kümesi aynı
    /// işlemde okunur (<see cref="PaymentPersonMember"/> değişmez: ödeme sahibi kuralına dokunulmaz). Kapsam düştüyse,
    /// kişinin canlı üyesi yoksa ya da küme <paramref name="expected"/>'e (kartın gösterdiği) eşit değilse hiçbir şey
    /// yazılmaz, false: araya giren üyelik ya da blok değişikliği yeni onay ister. Silinmiş üyeye dokunulmaz.</para>
    /// </summary>
    public bool TryClearInvoiceForPerson(string customerId, IReadOnlyCollection<(string Id, long? InvoiceChangedAt)> expected,
        long nowMs, Func<DbWrite, bool>? isScopeCurrent = null)
    {
        using var write = DbWrite.Begin(_factory);
        var person = ReadPaymentPerson(write.Connection, write.Transaction, customerId);
        if (isScopeCurrent?.Invoke(write) == false) return false;

        var live = write.Connection.Query<(string Id, long? InvoiceChangedAt)>(
            "SELECT Id, InvoiceChangedAt FROM Customer WHERE Id IN @ids AND PurgedAt IS NULL",
            new { ids = person.MemberIds }, write.Transaction).ToList();
        if (live.Count == 0 || live.Count != expected.Count || !live.ToHashSet().SetEquals(expected))
            return false;

        var empty = InvoiceBlock.ColumnsOf(null);
        foreach (var (id, _) in live)
            write.Connection.Execute(ClearInvoiceSql, WithInvoice(new { id, nowMs }, empty), write.Transaction);
        write.Commit();
        return true;
    }

    /// <summary><see cref="TryClearInvoiceForPerson"/>'ın satır yazımı: sekiz parça <see cref="WithInvoice"/>'ın boş blok
    /// değerleriyle, damga açık ve ileri (eşit ya da ileri saatli damgayı da geçer).</summary>
    private const string ClearInvoiceSql = @"
        UPDATE Customer SET
            InvoiceTitle                 = @invoiceTitle,
            InvoiceTaxNumber             = @invoiceTaxNumber,
            InvoiceTaxOffice             = @invoiceTaxOffice,
            InvoiceEInvoiceDeclared      = @invoiceEInvoiceDeclared,
            InvoiceAddressSameAsShipping = @invoiceAddressSameAsShipping,
            InvoiceCity                  = @invoiceCity,
            InvoiceDistrict              = @invoiceDistrict,
            InvoiceAddress               = @invoiceAddress,
            InvoiceChangedAt             = MAX(@nowMs, COALESCE(InvoiceChangedAt, 0) + 1)
        WHERE Id = @id AND PurgedAt IS NULL";

    /// <summary>
    /// Önce birebir (Platform, Username) — tekil indeks, sıcak yol. Yoksa sunucunun
    /// kimlik anahtarıyla (U7): yeniden anahtarlama harf-farklı yerel kopyayı sildikten
    /// sonra sohbet aynı kişiyi birebir adla bulamayıp her gönderim aralığında yeni
    /// satır açardı (sunucuda yeni kopya → yerel taşıma → döngü) ve kara liste
    /// denetimi kişiyi kaçırırdı. İkinci sorgu da indeksli (IX_Customer_Identity).
    /// </summary>
    /// <param name="write">Doluysa arama çağıranın paketinde (U12, U17 — sohbet yolunun tek işlemi).</param>
    public Customer? FindByPlatformAndUsername(string platform, string username, DbWrite? write = null)
    {
        if (write is not null)
        {
            var inScope = FindRow(write.Connection, write.Transaction, platform, username);
            return inScope is null ? null : Map(inScope);
        }
        using var conn = _factory.Open();
        var row = FindRow(conn, null, platform, username);
        return row is null ? null : Map(row);
    }

    /// <summary>
    /// Operatörün ELLE yazdığı tanıtıcıdan müşteri ("Elle gir", kara liste "Manuel Ekle"). Kimlik araması
    /// (<see cref="FindByPlatformAndUsername"/>) DEĞİŞMEZ; bu yalnız girişin çözümüdür: operatör ekranda handle'ı
    /// görür ve onu yazar, YouTube'un sohbet satırında ise kullanıcı adı kanal kimliğidir (ortak sözleşme
    /// 2026-12-19).
    /// <list type="number">
    ///   <item>Birebir (Platform, Username) — bu çözümden önceki davranış, her platformda ve her satırda.</item>
    ///   <item>YouTube, yalnız KANAL KİMLİKLİ ve görünen adı (kırpılmış) "@" ile başlayan satırlar: görünen adı
    ///   ("@"sız, harf duyarsız) yazılanla aynı olan satır. Yazılan ad "@"lı da "@"sız da olabilir. Silinmiş (KVKK)
    ///   satır aday değildir.</item>
    /// </list>
    /// "@"sız görünen ad bir handle değildir (kanal başlığı ya da Ad Soyad) ve tekil olmaz: tek başına ADAY DEĞİLDİR,
    /// yazılan ad eskisi gibi "bulunamadı" sonucunu alır — "Elle gir" yanlış kişinin siparişini ödenmiş sayabilir.
    /// Ama belirsizlik yaratır: operatör "@"sız yazdıysa ve aynı metni taşıyan "@"sız görünen adlı bir kanal kimlikli
    /// satır da varsa, ekranda gördüğü o satır olabilir; "@"lı handle'ın sahibi sessizce seçilmez
    /// (<see cref="TypedHandleMatch.Ambiguous"/>). "@" ile yazan handle'ı kastetmiştir: yalnız "@"lı adaylara bakılır.
    /// Kanal kimliği olmayan satırlar (öbür platformlar, formdan açılan YouTube satırı) eskisi gibi yalnız birebir
    /// kullanıcı adıyla bulunur. Birden çok "@"lı aday varsa da hiçbiri seçilmez: yanlış kişiye ödeme bağlamak ya da
    /// yanlış kişiyi kara listeye almak, işlemi yapmamaktan kötüdür.
    /// </summary>
    public TypedHandleMatch FindByTypedHandle(string platform, string typed)
    {
        var exact = FindByPlatformAndUsername(platform, typed);
        if (exact is not null) return new TypedHandleMatch(exact, Ambiguous: false);
        if (!string.Equals(platform.Trim(), "youtube", StringComparison.OrdinalIgnoreCase)) return default;

        var handle = CustomerIdentity.IntakeHandleOf(typed);
        if (handle.Length == 0) return default;
        var typedWithAt = typed.TrimStart().StartsWith('@');

        // Kalıbın ucuz ön süzgeci SQL'de (uzunluk + "UC" öneki), kesin denetim C#'ta (IsYouTubeChannelId). "@"
        // süzgeci bellekte: "@"sız görünen ad aday değildir ama belirsizliği belirler. "@"lı satırlar önce gelir ki
        // sınır onları kesmesin.
        using var conn = _factory.Open();
        var sameText = conn.Query<Row>(
            @"SELECT * FROM Customer
              WHERE Platform = 'youtube' COLLATE NOCASE
                AND PurgedAt IS NULL
                AND LENGTH(Username) = @idLength AND SUBSTR(Username, 1, 2) = 'UC'
                AND LTRIM(TRIM(DisplayName), '@') = @handle COLLATE NOCASE
              ORDER BY (SUBSTR(TRIM(DisplayName), 1, 1) = '@') DESC, LastSeenAt DESC, Id
              LIMIT 16",
            new { handle, idLength = CustomerIdentity.YouTubeChannelIdLength })
            .Where(r => CustomerIdentity.IsYouTubeChannelId(r.Platform, r.Username))
            .ToList();
        var handles = sameText.Where(r => r.DisplayName!.TrimStart().StartsWith('@')).ToList();
        var titles = sameText.Count - handles.Count;

        if (handles.Count == 0) return default;
        if (handles.Count > 1 || (!typedWithAt && titles > 0)) return new TypedHandleMatch(null, Ambiguous: true);
        return new TypedHandleMatch(Map(handles[0]), Ambiguous: false);
    }

    /// <summary>Birebir (Platform, Username), yoksa kimlik anahtarı (U7); ikisi de tutmazsa aynı
    /// tanıtıcının öbür "@" yazımı (<see cref="CustomerIdentity.AlternateAtSpellingOf"/>) — tek arama
    /// kuralı: <see cref="FindByPlatformAndUsername"/> ve eski form yolu (<see cref="UpsertFromIntakeForm"/>,
    /// yazma işleminin içinde) aynısını kullanır.</summary>
    private static Row? FindRow(
        System.Data.IDbConnection conn, System.Data.IDbTransaction? tx, string platform, string username)
        => FindSpelling(conn, tx, platform, username)
           ?? (CustomerIdentity.AlternateAtSpellingOf(platform, username) is { } alt
               ? FindSpelling(conn, tx, platform, alt)
               : null);

    /// <summary>
    /// Sohbet vurgusu ve çekiliş süzgeci için: kişi, tanıtıcısının HERHANGİ bir yazımında ("ad" ya da
    /// "@ad", <see cref="CustomerIdentity.AlternateAtSpellingOf"/>) kara listedeyse kara listede sayılır.
    /// 2026-08-05 → 2026-10 arasında Instagram adı "@ad" yazıldı; o dönemde sohbetten kara listeye
    /// alınan kişi "@ad" satırında işaretli, aynı kişinin formlu "ad" satırı değil. Yorumlar artık
    /// "@"sız geldiği için <see cref="FindByPlatformAndUsername"/> "ad" satırını bulur — tek satıra
    /// bakan denetim bu kişiyi kaçırırdı. İkizler sunucuda birleştirilene dek iki yazım da sorulur.
    /// </summary>
    public bool IsBlacklistedAnySpelling(string platform, string username)
    {
        using var conn = _factory.Open();
        if (FindSpelling(conn, null, platform, username)?.IsBlacklisted == 1) return true;
        return CustomerIdentity.AlternateAtSpellingOf(platform, username) is { } alt
               && FindSpelling(conn, null, platform, alt)?.IsBlacklisted == 1;
    }

    /// <summary>
    /// Sohbet satırının iki işareti tek bağlantıda: kara liste vurgusu ve "Kayıtlı" rozeti. Kara liste
    /// <see cref="IsBlacklistedAnySpelling"/> ile aynı kuraldır (iki yazım). Kayıtlı, müşteri arama
    /// çekmecesindeki rozetle aynı kuraldır (telefon dolu, <see cref="CountRegistered"/>) ama KİŞİ
    /// düzeyinde: operatör için "kaydı var mı" sorusunun cevabı, kişi formu hangi hesabıyla doldurmuş
    /// olursa olsun aynıdır. Bu yüzden telefon yazan hesabın satırında yoksa öbür "@" yazımındaki ikize
    /// ve aynı kişinin bağlı hesaplarına da bakılır.
    /// </summary>
    public ChatSenderMarks GetChatSenderMarks(string platform, string username)
    {
        using var conn = _factory.Open();
        var row = FindSpelling(conn, null, platform, username);
        var twin = CustomerIdentity.AlternateAtSpellingOf(platform, username) is { } alt
            ? FindSpelling(conn, null, platform, alt)
            : null;
        return new ChatSenderMarks(
            IsBlacklisted: row?.IsBlacklisted == 1 || twin?.IsBlacklisted == 1,
            IsRegistered: IsRegisteredPerson(conn, row) || IsRegisteredPerson(conn, twin));
    }

    /// <summary>Satırın kendisinde ya da kişisinin (aynı ham <c>GroupId</c>) bir satırında telefon var mı.
    /// Boş <c>GroupId</c> grup DEĞİLDİR (<see cref="CustomerGroup.IsGrouped"/>): öyle sayılsaydı
    /// gruplanmamış bütün müşteriler tek kişi olur, birinin telefonu hepsine "Kayıtlı" derdi.</summary>
    private static bool IsRegisteredPerson(System.Data.IDbConnection conn, Row? row)
    {
        if (row is null) return false;
        if (!string.IsNullOrWhiteSpace(row.Phone)) return true;
        return CustomerGroup.IsGrouped(row.GroupId)
               && conn.ExecuteScalar<long>(
                   @"SELECT EXISTS(SELECT 1 FROM Customer
                                   WHERE GroupId = @groupId AND Phone IS NOT NULL AND TRIM(Phone) <> '')",
                   new { groupId = row.GroupId }) == 1;
    }

    private static Row? FindSpelling(
        System.Data.IDbConnection conn, System.Data.IDbTransaction? tx, string platform, string username)
        => conn.QueryFirstOrDefault<Row>(
               "SELECT * FROM Customer WHERE Platform=@platform AND Username=@username",
               new { platform, username }, tx)
           ?? FindByIdentity(conn, tx, platform, username);

    /// <summary>Sunucunun kimlik anahtarıyla (U6) arama — U7. Boş kullanıcı adının anahtarı
    /// NULL: hiçbir satırla eşleşmez. Birden çok aday varsa silinmemiş ve en son görülen
    /// kazanır.</summary>
    private static Row? FindByIdentity(
        System.Data.IDbConnection conn, System.Data.IDbTransaction? tx, string platform, string username)
        => conn.QueryFirstOrDefault<Row>(
            @"SELECT * FROM Customer
              WHERE Platform = @platform COLLATE NOCASE AND IdentityKey = @key
              ORDER BY (PurgedAt IS NOT NULL), LastSeenAt DESC, Id
              LIMIT 1",
            new { platform, key = CustomerIdentity.KeyOrNull(username) }, tx);

    /// <summary>Returns the top-N shoppers from a session via a single
    /// JOIN — replaces the previous N+1 pattern in CustomerService where
    /// each row's Platform/Username was re-queried via FindByPlatformAndUsername.
    /// On a 1000-customer session that was ~1000 round-trips; this is one.</summary>
    public IReadOnlyList<Customer> GetTopShoppersForSession(string sessionId, int limit)
    {
        using var conn = _factory.Open();
        var rows = conn.Query<Row>(
            @"SELECT c.*
              FROM Customer c
              JOIN Label l ON l.CustomerId = c.Id
              WHERE l.SessionId = @sessionId
                AND l.PrintedAt IS NOT NULL
                AND l.CancelledAt IS NULL
                AND l.IsTentativeBackup = 0
              GROUP BY c.Id
              ORDER BY SUM(l.Price) DESC
              LIMIT @limit",
            new { sessionId, limit });
        return rows.Select(Map).ToList();
    }

    /// <summary>U12: taşınmış (yerel yeniden anahtarlamayla silinmiş) Id'nin güncel karşılığı;
    /// taşınmamışsa — ya da hiç yoksa — kendisi. Önbellekte Id tutanlar (çekiliş önceki
    /// kazananları) ve ödeme akışının girişi (C9) kullanır.</summary>
    public string ResolveId(string customerId) => ResolveId(customerId, null);

    public string ResolveId(string customerId, DbWrite? write)
        => _factory.ExecuteScalar<string>(write, "SELECT " + CustomerIdSql.Resolve("@id"), new { id = customerId })!;

    /// <summary><see cref="ResolveIds"/>'in tek sorgudaki Id sayısı: SQLite'ın parametre sınırının
    /// (eski derlemelerde 999) altında.</summary>
    private const int ResolveChunkSize = 900;

    /// <summary>U12: <see cref="ResolveId"/>'nin toplu hâli — <see cref="ResolveChunkSize"/>'lık
    /// parça başına tek sorgu. Her girdi Id'si (tekrarlar bir kez) güncel Id'sine eşlenir;
    /// taşınmamış ya da hiç olmayan Id kendisine.</summary>
    public IReadOnlyDictionary<string, string> ResolveIds(IEnumerable<string> customerIds)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in customerIds) map[id] = id;
        if (map.Count == 0) return map;

        using var conn = _factory.Open();
        foreach (var chunk in map.Keys.ToList().Chunk(ResolveChunkSize))
            foreach (var (from, to) in conn.Query<(string From, string To)>(
                         CustomerIdSql.ResolveMany("@ids"), new { ids = chunk }))
                map[from] = to;
        return map;
    }

    /// <summary>U12: <paramref name="fromIds"/>'ten biri yerel taşımayla <paramref name="customerId"/>'ye
    /// taşındı mı — tek sorgu (çekilişin önceki kazanan denetimi, her sohbet mesajında). Zincir
    /// yazımda kısaltıldığı için canlı Id'ye taşınmış her eski Id'nin kaydı doğrudan ona yönlenir.</summary>
    public bool AnyRedirectedTo(string customerId, IReadOnlyCollection<string> fromIds)
    {
        if (fromIds.Count == 0) return false;
        using var conn = _factory.Open();
        return conn.ExecuteScalar<long>(
            "SELECT EXISTS(SELECT 1 FROM CustomerRedirect WHERE ToId = @customerId AND FromId IN @fromIds)",
            new { customerId, fromIds }) == 1;
    }

    /// <summary>Müşteri yazımlarını tek işleme bağlayan paket (U12) — <see cref="CustomerService"/>
    /// sohbet yolunun yazan dalı için.</summary>
    internal DbWrite BeginWrite() => DbWrite.Begin(_factory);

    /// <summary>U12: taşınmış Id de bulunur — satır GÜNCEL Id'siyle döner (Id saklayan çağıran
    /// dönen <c>Id</c>'yi saklamalı). Ham varlık denetimi gereken yer (senkron deposu, testler)
    /// kendi SQL'ini kullanır.</summary>
    public Customer? GetById(string id, DbWrite? write = null)
    {
        var row = _factory.QueryFirstOrDefault<Row>(write,
            "SELECT * FROM Customer WHERE Id = " + CustomerIdSql.Resolve("@id"), new { id });
        return row is null ? null : Map(row);
    }

    /// <summary>Sets or clears the blacklist flag, with optional reason and timestamp.</summary>
    /// <param name="write">Doluysa çağıranın paketinde (sohbet yolu, U12).</param>
    public void UpdateBlacklist(string id, bool isBlacklisted, string? reason, long? blacklistedAt, DbWrite? write = null)
        => _factory.Execute(write,
            @"UPDATE Customer
              SET IsBlacklisted   = @flag,
                  BlacklistReason = @reason,
                  BlacklistedAt   = @blacklistedAt
              WHERE Id = " + CustomerIdSql.Resolve("@id"),
            new
            {
                id,
                flag = isBlacklisted ? 1 : 0,
                reason,
                blacklistedAt
            });

    /// <summary>True if any customer in the group is blacklisted.</summary>
    public bool IsGroupBlacklisted(string groupId, DbWrite? write = null)
        => _factory.ExecuteScalar<long>(write,
            "SELECT COUNT(*) FROM Customer WHERE GroupId = @groupId AND IsBlacklisted = 1",
            new { groupId }) > 0;

    /// <summary>Sets/clears the blacklist flag for EVERY customer in the group.
    /// Used so blacklisting one identity blacklists the whole linked person.</summary>
    public void SetGroupBlacklist(string groupId, bool isBlacklisted, string? reason, long? blacklistedAt)
    {
        using var conn = _factory.Open();
        conn.Execute(
            @"UPDATE Customer
              SET IsBlacklisted = @flag, BlacklistReason = @reason, BlacklistedAt = @blacklistedAt
              WHERE GroupId = @groupId",
            new { groupId, flag = isBlacklisted ? 1 : 0, reason, blacklistedAt });
    }

    /// <summary>Toplam müşteri sayısı (tüm platformlar).</summary>
    public int CountAll()
    {
        using var conn = _factory.Open();
        return conn.ExecuteScalar<int>("SELECT COUNT(*) FROM Customer");
    }

    /// <summary>Kayıtlı müşteri sayısı = form doldurup telefon bırakanlar
    /// (chat-only müşterilerin telefonu yoktur).</summary>
    public int CountRegistered()
    {
        using var conn = _factory.Open();
        return conn.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM Customer WHERE Phone IS NOT NULL AND TRIM(Phone) <> ''");
    }

    /// <summary>Assigns a customer to a group (YouTube channelId adoption).</summary>
    public void SetGroupId(string customerId, string groupId, DbWrite? write = null)
        => _factory.Execute(write,
            "UPDATE Customer SET GroupId = @groupId WHERE Id = " + CustomerIdSql.Resolve("@id"),
            new { groupId, id = customerId });

    /// <summary>
    /// Manuel birleştirme: seçilen müşterileri tek bir gruba bağlar. Aralarında
    /// zaten gruplu biri varsa o grup id'si korunur (birden fazla grup varsa ilki
    /// baz alınır, hepsi ona toplanır); yoksa yeni grup id üretilir. Grubun
    /// üyelerinden herhangi biri kara listedeyse tüm birleşmiş grup kara listeye
    /// yayılır. Dönen değer nihai grup id'si.
    ///
    /// <para>U12: seçim listesi pencere açıkken taşınmış satırları gösterebilir — Id'ler
    /// yönlendirmeden çözülür; çözüm ve bütün yazımlar tek yazma işleminde (taşıma araya
    /// giremez). Çözümden sonra tek kişi kalırsa (seçilen kartlar birbirine taşınmış) hiçbir
    /// şey yazılmaz — tek üyeli grup açılıp gönderilmez — ve kişinin mevcut grubu (yoksa
    /// null) döner.</para>
    /// </summary>
    public string? MergeIntoGroup(IReadOnlyList<string> customerIds)
    {
        var ids = customerIds?.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList()
                  ?? new List<string>();
        if (ids.Count < 2)
            throw new ArgumentException("Birleştirmek için en az iki müşteri gerekli", nameof(customerIds));

        using var write = DbWrite.Begin(_factory);
        var conn = write.Connection;
        var tx = write.Transaction;

        // U12: arama listesindeki kartlar taşınmış satırları gösterebilir — güncel Id'ler.
        ids = ids.Select(i => conn.ExecuteScalar<string>("SELECT " + CustomerIdSql.Resolve("@id"), new { id = i }, tx)!)
                 .Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count < 2)
            return conn.ExecuteScalar<string?>(
                "SELECT GroupId FROM Customer WHERE Id = @id", new { id = ids[0] }, tx);

        // Mevcut grup id'lerini topla; varsa ilkini koru, yoksa yeni üret.
        var existingGroups = conn.Query<string>(
            "SELECT DISTINCT GroupId FROM Customer WHERE Id IN @ids AND GroupId IS NOT NULL AND TRIM(GroupId) <> ''",
            new { ids }, tx).Where(g => !string.IsNullOrWhiteSpace(g)).ToList();
        var groupId = existingGroups.FirstOrDefault() ?? Guid.NewGuid().ToString("N");

        // Güncellenecek tüm id'leri bellekte topla: seçilenler + mevcut grupların
        // tüm üyeleri (böylece iki farklı grubu birleştirince geride üye kalmaz).
        var targetIds = new HashSet<string>(ids, StringComparer.Ordinal);
        if (existingGroups.Count > 0)
        {
            var groupMemberIds = conn.Query<string>(
                "SELECT Id FROM Customer WHERE GroupId IN @groups",
                new { groups = existingGroups }, tx);
            foreach (var id in groupMemberIds) targetIds.Add(id);
        }

        conn.Execute("UPDATE Customer SET GroupId = @groupId WHERE Id IN @targetIds",
            new { groupId, targetIds = targetIds.ToList() }, tx);

        // Elle birleştirme yerel eylemdir: yayılımı tetikleyici "şimdi" damgalar.
        PropagateGroupBlacklist(conn, tx, groupId, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), formAt: null);

        write.Commit();
        return groupId;
    }

    /// <summary>
    /// Tek seferlik geriye-dönük düzeltme: verilen form kimliklerine karşılık gelen
    /// müşteri satırlarını bulur ve <b>yalnızca boş</b> FullName'lere gerçek Ad
    /// Soyad'ı yazar. Eşleşen satır grupluysa tüm grup üyelerine yayılır (aynı kişi).
    /// LastSeenAt / DisplayName / Phone gibi alanlara <b>dokunmaz</b> — sadece
    /// FullName. Dönen: güncellenen satır sayısı.
    ///
    /// <para>Damga = formun gönderim anı (<paramref name="submittedAtMs"/>, kural 3) ve
    /// yalnız yerel ad damgası daha eskiyse ya da yoksa: damgalı boş ad bilinçli
    /// silmedir, daha eski form onu doldurmaz. Arama ve yazımlar tek yazma işleminde
    /// (bkz. <see cref="UpsertPersonFromIntake"/>).</para>
    /// </summary>
    /// <param name="mode">U14: taze bilgisayarın ilk oynatmasında <see cref="IntakeApplyMode.FillOnly"/> —
    /// yalnız boş VE damgasız ad, damga yazılmaz (<see cref="FillFullNameForIdentities"/>).</param>
    public int BackfillFullNameForIdentities(
        IReadOnlyList<(string Platform, string Username)> identities, string fullName, long submittedAtMs,
        IntakeApplyMode mode = IntakeApplyMode.Stamped)
    {
        var value = string.IsNullOrWhiteSpace(fullName) ? null : fullName.Trim();
        if (value is null) return 0;
        // U14: doldurma kipi DbWrite'tan ÖNCE dallanır — bütünüyle kendi kilitli işleminde.
        if (mode == IntakeApplyMode.FillOnly) return FillFullNameForIdentities(identities, value);
        var at = submittedAtMs;

        using var write = DbWrite.Begin(_factory);
        var conn = write.Connection;
        var tx = write.Transaction;

        var (groupIds, soloIds) = BackfillTargets(conn, tx, identities);

        // R10-D02: "FullName boş" filtresi temizlenmiş satırları da yakalıyordu
        // (scrub FullName'i NULL'lar) — backfill KVKK silmesini geri dolduruyordu.
        // Tombstone'lu satırlar bariyerle dışarıda.
        int updated = 0;
        if (groupIds.Count > 0)
            updated += conn.Execute(
                @"UPDATE Customer SET FullName = @value, FullNameChangedAt = @at
                  WHERE GroupId IN @groups AND (FullName IS NULL OR TRIM(FullName) = '')
                    AND PurgedAt IS NULL
                    AND (FullNameChangedAt IS NULL OR FullNameChangedAt < @at)",
                new { value, groups = groupIds.ToList(), at }, tx);
        if (soloIds.Count > 0)
            updated += conn.Execute(
                @"UPDATE Customer SET FullName = @value, FullNameChangedAt = @at
                  WHERE Id IN @ids AND (FullName IS NULL OR TRIM(FullName) = '')
                    AND PurgedAt IS NULL
                    AND (FullNameChangedAt IS NULL OR FullNameChangedAt < @at)",
                new { value, ids = soloIds.ToList(), at }, tx);

        write.Commit();
        return updated;
    }

    /// <summary>Backfill'in hedefleri (iki kipte ortak, çağıranın işleminde — U17): eşleşen satır
    /// grupluysa bütün grubu, değilse yalnız kendisi.</summary>
    private static (HashSet<string> GroupIds, HashSet<string> SoloIds) BackfillTargets(
        System.Data.IDbConnection conn, System.Data.IDbTransaction tx,
        IReadOnlyList<(string Platform, string Username)> identities)
    {
        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        var soloIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (p, u) in identities)
        {
            var handle = CustomerIdentity.IntakeHandleOf(u);
            if (handle.Length == 0) continue;
            var row = FindExistingForIntake(conn, tx, p, handle);
            if (row is null) continue;
            if (!string.IsNullOrWhiteSpace(row.GroupId)) groupIds.Add(row.GroupId!);
            else soloIds.Add(row.Id);
        }
        return (groupIds, soloIds);
    }

    /// <summary>
    /// U14 — <see cref="BackfillFullNameForIdentities"/>'in doldurma kipi: yalnız boş VE damgasız ad,
    /// damga yazılmaz. Arama ve yazımlar TEK kilitli işlemde (<see cref="SyncApplyScope"/>; her okuma
    /// kapsamın bağlantısında — U17). Kilit SyncSeq tetikleyicisini de susturduğu için gerçekten
    /// doldurulan satırlar açıkça ilerletilir (gönderilsin — damgasız ad sunucuda da yalnız boşu
    /// doldurur). Dönen: doldurulan satır sayısı.
    /// </summary>
    private int FillFullNameForIdentities(IReadOnlyList<(string Platform, string Username)> identities, string value)
    {
        using var scope = SyncApplyScope.Begin(_factory);
        var conn = scope.Connection;
        var tx = scope.Transaction;

        var (groupIds, soloIds) = BackfillTargets(conn, tx, identities);

        var filled = new List<string>();
        if (groupIds.Count > 0)
            filled.AddRange(conn.Query<string>(
                @"UPDATE Customer SET FullName = @value
                  WHERE GroupId IN @groups AND (FullName IS NULL OR TRIM(FullName) = '')
                    AND FullNameChangedAt IS NULL AND PurgedAt IS NULL
                  RETURNING Id",
                new { value, groups = groupIds.ToList() }, tx));
        if (soloIds.Count > 0)
            filled.AddRange(conn.Query<string>(
                @"UPDATE Customer SET FullName = @value
                  WHERE Id IN @ids AND (FullName IS NULL OR TRIM(FullName) = '')
                    AND FullNameChangedAt IS NULL AND PurgedAt IS NULL
                  RETURNING Id",
                new { value, ids = soloIds.ToList() }, tx));

        var ids = filled.Distinct(StringComparer.Ordinal).ToList();
        foreach (var id in ids)
            CustomerSyncSeq.Bump(conn, tx, id);
        scope.Commit();
        return ids.Count;
    }

    /// <summary>
    /// Tek seferlik fatura yetişmesi (spec 2026-12-23 §8; plan Görev 9): bu özellikten önceki sürümün bloğu bilmeden
    /// uyguladığı formun şirket adına fatura bloğunu formun VAR OLAN kimlik satırlarına yazar. Her kimlik
    /// <see cref="CustomerIdentity.IntakeHandleOf"/> ile normalize edilir (boşsa atlanır) ve
    /// <see cref="FindExistingForIntake"/> ile bulunur (<see cref="BackfillTargets"/>'ın normalizasyonu); grup genişletmesi
    /// yok: kişinin formda olmayan satırlarını kişi düzeyi okuma (<see cref="InvoiceBlockRule"/>) kapsar. Satır açmaz,
    /// gruplamaz, kara liste yaymaz: formun öbür birimlerini form senkronu zaten uyguladı. Blok kuralı form yazımınınki
    /// (<see cref="UpsertPersonFromIntake"/>), sekiz parça <see cref="InvoiceBlock.ColumnsOf"/>'tan (yazar sözleşmesi),
    /// BÜTÜN:
    /// <list type="bullet">
    /// <item>Damgalı kip: yerel blok damgası daha eskiyse ya da yoksa sekiz parça ve <c>InvoiceChangedAt</c> =
    ///   <paramref name="submittedAtMs"/>; tek yazma işleminde. Eşit damga yankıdır; formdan yeni damgalı boş blok
    ///   (kaldırılmış) eski formla geri gelmez.</item>
    /// <item>Doldurma kipi (U14): yalnız boş (vergi nosu boş) ve damgasız blok, damga yazılmaz; kilitli işlemde
    ///   (<see cref="SyncApplyScope"/>), doldurulan satır gönderime açıkça konur (<see cref="CustomerSyncSeq.Bump"/>).</item>
    /// </list>
    /// <para>R10-D02 (<see cref="BackfillFullNameForIdentities"/> ile aynı gerekçe): yetişme bütün form kayıtlarını baştan
    /// okur, KVKK silmesini geri doldurmamalı. İki kipin UPDATE'i de <c>AND PurgedAt IS NULL</c> ile kapılı: silinmiş satıra
    /// (mezar taşlı kimlikle sonradan açılan satır dahil) blok yazılmaz.</para>
    /// </summary>
    /// <returns>Bloğu yazılan (doldurulan) satır sayısı; vergi nosu boş blokta 0.</returns>
    public int ApplyIntakeInvoiceBlock(
        IReadOnlyList<(string Platform, string Username)> identities, InvoiceBlock block, long submittedAtMs,
        IntakeApplyMode mode)
    {
        var columns = InvoiceBlock.ColumnsOf(block);
        if (columns.TaxNumber is null) return 0;        // vergi nosu boş blok yoktur: dokunulmaz

        if (mode == IntakeApplyMode.FillOnly)
        {
            using var scope = SyncApplyScope.Begin(_factory);
            var filled = 0;
            foreach (var id in IntakeRowIds(scope.Connection, scope.Transaction, identities))
            {
                if (scope.Connection.Execute(IntakeInvoiceFillSql, WithInvoice(new { id }, columns), scope.Transaction) == 0)
                    continue;
                CustomerSyncSeq.Bump(scope.Connection, scope.Transaction, id);   // kilit SyncSeq tetikleyicisini susturdu
                filled++;
            }
            scope.Commit();
            return filled;
        }

        using var write = DbWrite.Begin(_factory);
        var written = 0;
        foreach (var id in IntakeRowIds(write.Connection, write.Transaction, identities))
            written += write.Connection.Execute(IntakeInvoiceUpdateSql,
                WithInvoice(new { id, at = submittedAtMs }, columns), write.Transaction);
        write.Commit();
        return written;
    }

    /// <summary><see cref="ApplyIntakeInvoiceBlock"/>'un hedefleri, çağıranın işleminde: kimliklerin var olan satırları
    /// (her biri bir kez), grup genişletmesi yok.</summary>
    private static List<string> IntakeRowIds(
        System.Data.IDbConnection conn, System.Data.IDbTransaction tx,
        IReadOnlyList<(string Platform, string Username)> identities)
    {
        var ids = new List<string>();
        foreach (var (p, u) in identities)
        {
            var handle = CustomerIdentity.IntakeHandleOf(u);
            if (handle.Length == 0) continue;
            if (FindExistingForIntake(conn, tx, p, handle) is { } row && !ids.Contains(row.Id, StringComparer.Ordinal))
                ids.Add(row.Id);
        }
        return ids;
    }

    /// <summary><see cref="ApplyIntakeInvoiceBlock"/>'un damgalı kipi: <see cref="IntakeUpdateSql"/>'in blok kuralı. Damga
    /// açıkça yazıldığı için damga tetikleyicisi çalışmaz; SyncSeq ilerler (satır gönderilir).</summary>
    private const string IntakeInvoiceUpdateSql = @"
        UPDATE Customer SET
            InvoiceTitle                 = @invoiceTitle,
            InvoiceTaxNumber             = @invoiceTaxNumber,
            InvoiceTaxOffice             = @invoiceTaxOffice,
            InvoiceEInvoiceDeclared      = @invoiceEInvoiceDeclared,
            InvoiceAddressSameAsShipping = @invoiceAddressSameAsShipping,
            InvoiceCity                  = @invoiceCity,
            InvoiceDistrict              = @invoiceDistrict,
            InvoiceAddress               = @invoiceAddress,
            InvoiceChangedAt             = @at
        WHERE Id = @id
          AND PurgedAt IS NULL -- R10-D02: yetişme KVKK silmesini geri doldurmaz
          AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at)";

    /// <summary><see cref="ApplyIntakeInvoiceBlock"/>'un doldurma kipi: <see cref="IntakeFillSql"/>'in blok kuralı (yalnız
    /// boş ve damgasız blok, damga yazılmaz; damgalı boş blok kaldırılmıştır).</summary>
    private const string IntakeInvoiceFillSql = @"
        UPDATE Customer SET
            InvoiceTitle                 = @invoiceTitle,
            InvoiceTaxNumber             = @invoiceTaxNumber,
            InvoiceTaxOffice             = @invoiceTaxOffice,
            InvoiceEInvoiceDeclared      = @invoiceEInvoiceDeclared,
            InvoiceAddressSameAsShipping = @invoiceAddressSameAsShipping,
            InvoiceCity                  = @invoiceCity,
            InvoiceDistrict              = @invoiceDistrict,
            InvoiceAddress               = @invoiceAddress
        WHERE Id = @id
          AND PurgedAt IS NULL -- R10-D02: yetişme KVKK silmesini geri doldurmaz
          AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL";

    /// <summary>Bir grubun tüm üye satırlarını döner (platform bazında). Detay
    /// penceresinde kişinin bağlı tüm platform kimliklerini göstermek için.</summary>
    public IReadOnlyList<Customer> GetGroupMembers(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return System.Array.Empty<Customer>();
        using var conn = _factory.Open();
        var rows = conn.Query<Row>(
            "SELECT * FROM Customer WHERE GroupId = @groupId ORDER BY Platform",
            new { groupId }).ToList();
        return rows.Select(Map).ToList();
    }

    /// <summary>
    /// Verilen satırların ait olduğu grupların EKSİK üyelerini tamamlar; hiçbir
    /// satırı atmaz, yalnızca ekler.
    ///
    /// <para><b>R5-02 (2026-09-12) — neden gerekli.</b> <see cref="Search"/> ve
    /// <see cref="GetRecent"/> SATIR düzeyinde kesiyor, ekrandaki kart ise bir
    /// KİŞİ: <c>GroupId</c>'ye göre toplanmış satırların toplamı. Limit bir grubu
    /// ortasından böldüğünde sorun "eski kartların görünmemesi" değil —
    /// GÖRÜNEN kartın kendi toplamı eksiliyor (3 üyeli 300'lük kişi, 1 üye/100
    /// olarak çiziliyor). Ödeme komutu kart toplamını tükettiği için bu doğrudan
    /// yanlış tutarlı ödeme isteğine dönüşebiliyordu.</para>
    ///
    /// <para>Tamamlama <b>süzgeçlerden bağımsız</b>: platform/kayıtlı süzgeci
    /// hangi KİŞİLERİN listeleneceğini seçer, kartın İÇERİĞİNİ değil. Süzgeç
    /// tamamlamaya da uygulansaydı, telefonu yalnız bir platform satırında olan
    /// kişinin kartı telefonsuz kalır (birincil üye kaybolur) ve toplam yine
    /// eksik çıkardı.</para>
    /// </summary>
    public IReadOnlyList<Customer> CompleteGroups(IReadOnlyList<Customer> rows)
    {
        // Grup eşitliği TEK tanımdan (CustomerGroup): kart, ödeme kişisi ve rapor aynı kişiyi görür.
        var groupIds = rows
            .Where(c => CustomerGroup.IsGrouped(c.GroupId))
            .Select(c => c.GroupId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (groupIds.Count == 0) return rows;

        using var conn = _factory.Open();
        var members = conn.Query<Row>(
            "SELECT * FROM Customer WHERE GroupId IN @groupIds",
            new { groupIds }).ToList();

        var seen = rows.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var completed = rows.ToList();
        foreach (var m in members)
            if (seen.Add(m.Id)) completed.Add(Map(m));

        return completed;
    }

    /// <summary>
    /// Ödeme kişisi: <paramref name="customerId"/>'nin (güncel Id'ye çözülür) bütün üyeleri, sahip
    /// kuralı sırasıyla — tek okuma (<see cref="PaymentPersonSql"/>; işlem içi doğrulamayla aynı tanım).
    /// Satır yoksa üyesiz kişi döner; çağıran (ödeme akışı) bunu bilinen satıra düşürür.
    /// </summary>
    public PaymentPerson GetPaymentPerson(string customerId) => GetPaymentPerson(customerId, null);

    public PaymentPerson GetPaymentPerson(string customerId, DbWrite? write)
    {
        if (write is not null) return ReadPaymentPerson(write.Connection, write.Transaction, customerId);

        using var conn = _factory.Open();
        return ReadPaymentPerson(conn, null, customerId);
    }

    /// <summary>
    /// Kişinin tek girişi (spec 2026-12-21 §8): <paramref name="id"/>'nin (güncel Id'ye çözülür) kişisi —
    /// <see cref="GetPaymentPerson(string, DbWrite?)"/> ile aynı okuma (<see cref="PaymentPersonSql"/>), ödeme ve ekranlar
    /// aynı kişiyi görür. Depoların kişi metotları ham Id listesi değil bunun döndürdüğü <see cref="PaymentPerson"/> ile
    /// küme seçimini (<see cref="PersonSet"/>) alır. <c>new PaymentPerson(</c> üretimde yalnız bu dosyada kurulur (kural
    /// testi tarar). Yazma yolunda <paramref name="write"/> verilir: üyelik okuması ve sonraki etiket okuması aynı işlemde.
    /// </summary>
    public PaymentPerson GetPerson(string id, DbWrite? write = null) => GetPaymentPerson(id, write);

    /// <summary>Kartın gösterdiği hesaplar ve kaldırma onayının üyeleri aynı okuma işleminden gelir.
    /// Araya giren senkron, kartta görünmeyen bir üyeyi onaya ekleyemez.</summary>
    public (PaymentPerson Person, IReadOnlyList<Customer> Members) GetPaymentPersonForCard(string customerId)
    {
        using var conn = _factory.Open();
        // SQLite'ta salt okuma için yazma kilidi alma.
        using var tx = conn is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : conn.BeginTransaction();
        var person = ReadPaymentPerson(conn, tx, customerId);
        var members = conn.Query<Row>("SELECT * FROM Customer WHERE Id IN @ids ORDER BY Platform",
            new { ids = person.MemberIds }, tx).Select(Map).ToList();
        tx.Commit();
        return (person, members);
    }

    /// <summary>
    /// "Basılanlar" araması kişi kapsamında (spec 2026-12-21 §6, plan Görev 16): her müşteri Id'sinin (güncel Id'ye
    /// çözülür) kişisindeki CANLI üyelerin kullanıcı adı, ad soyadı, görünen adı ve normalize telefonu. Kişi eşitliği
    /// <see cref="CustomerGroup"/> kuralıyla (ham <c>GroupId</c>, ordinal). Silinmiş üyenin adı ve telefonu terim
    /// değildir. Bilinmeyen Id sözlükte yer almaz.
    ///
    /// <para>Toplu: <see cref="ResolveChunkSize"/>'lık parça başına sabit sayıda sorgu, kişi başına sorgu yok. Etiket
    /// okumaz (yalnız <c>Customer</c>); depoların kişi metodu kuralı etiket, kargo ve çekiliş depolarını kapsar.</para>
    /// </summary>
    /// <returns>Girdi Id'si (çözülmeden önceki hâliyle) → kişinin terimleri.</returns>
    public IReadOnlyDictionary<string, PersonSearchTerms> GetPersonSearchTerms(IReadOnlyCollection<string> customerIds)
    {
        var result = new Dictionary<string, PersonSearchTerms>(StringComparer.Ordinal);
        var inputs = customerIds.Distinct(StringComparer.Ordinal).ToList();
        if (inputs.Count == 0) return result;

        using var conn = _factory.Open();
        var resolved = inputs.ToDictionary(id => id, id => id, StringComparer.Ordinal);
        foreach (var chunk in inputs.Chunk(ResolveChunkSize))
            foreach (var (from, to) in conn.Query<(string From, string To)>(
                         CustomerIdSql.ResolveMany("@ids"), new { ids = chunk }))
                resolved[from] = to;

        var rows = new Dictionary<string, SearchTermRow>(StringComparer.Ordinal);
        foreach (var chunk in resolved.Values.Distinct(StringComparer.Ordinal).ToList().Chunk(ResolveChunkSize))
            foreach (var r in conn.Query<SearchTermRow>(SearchTermColumns + " WHERE Id IN @ids", new { ids = chunk }))
                rows[r.Id] = r;

        // Grup üyeleri: SQL daraltır, kesin eşitlik bellekte (ordinal anahtar).
        var groups = rows.Values
            .Where(r => CustomerGroup.IsGrouped(r.GroupId))
            .Select(r => r.GroupId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var byGroup = new Dictionary<string, List<SearchTermRow>>(StringComparer.Ordinal);
        foreach (var chunk in groups.Chunk(ResolveChunkSize))
            foreach (var r in conn.Query<SearchTermRow>(SearchTermColumns + " WHERE GroupId IN @groups",
                         new { groups = chunk }))
            {
                if (!byGroup.TryGetValue(r.GroupId!, out var list)) byGroup[r.GroupId!] = list = new();
                list.Add(r);
            }

        var byPerson = new Dictionary<string, PersonSearchTerms>(StringComparer.Ordinal);
        foreach (var (input, id) in resolved)
        {
            if (!rows.TryGetValue(id, out var row)) continue;
            var key = CustomerGroup.PersonKey(row.Id, row.GroupId);
            if (!byPerson.TryGetValue(key, out var terms))
            {
                IReadOnlyList<SearchTermRow> members =
                    CustomerGroup.IsGrouped(row.GroupId) && byGroup.TryGetValue(row.GroupId!, out var list)
                        ? list
                        : new[] { row };
                var live = members.Where(m => m.PurgedAt is null).ToList();
                byPerson[key] = terms = new PersonSearchTerms(
                    live.SelectMany(m => new[] { m.Username, m.FullName, m.DisplayName })
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .Select(t => t!)
                        .Distinct(StringComparer.Ordinal)
                        .ToList(),
                    live.Select(m => PhoneNormalizer.NormalizeTr(m.Phone))
                        .Where(p => p is not null)
                        .Select(p => p!)
                        .Distinct(StringComparer.Ordinal)
                        .ToList());
            }
            result[input] = terms;
        }
        return result;
    }

    private const string SearchTermColumns =
        "SELECT Id, GroupId, PurgedAt, Username, FullName, DisplayName, Phone FROM Customer";

    private sealed class SearchTermRow
    {
        public string Id { get; init; } = "";
        public string? GroupId { get; init; }
        public long? PurgedAt { get; init; }
        public string? Username { get; init; }
        public string? FullName { get; init; }
        public string? DisplayName { get; init; }
        public string? Phone { get; init; }
    }

    private static PaymentPerson ReadPaymentPerson(IDbConnection conn, IDbTransaction? tx, string customerId)
    {
        var id = conn.ExecuteScalar<string>("SELECT " + CustomerIdSql.Resolve("@id"), new { id = customerId }, tx)!;
        return new PaymentPerson(id, PaymentPersonSql.ReadMembers(conn, tx, id));
    }

    /// <summary>Bir grubun tüm üyelerini gruptan ayırır (GroupId = NULL). Yanlış
    /// birleştirmeyi geri almak için. Kara liste durumuna dokunmaz.</summary>
    public void UnmergeGroup(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return;
        using var conn = _factory.Open();
        conn.Execute("UPDATE Customer SET GroupId = NULL WHERE GroupId = @groupId",
            new { groupId });
    }

    /// <summary>
    /// Finds a grouped YouTube customer whose Username matches the given handle
    /// (case-insensitive). Used to adopt a chat channelId row into the person's
    /// group: the intake form stores a youtube row keyed by @handle, while chat
    /// messages arrive keyed by channelId — this bridges them via the handle
    /// (chat DisplayName). Returns null if no grouped handle row exists.
    /// </summary>
    public Customer? FindGroupedYouTubeByHandle(string handle, DbWrite? write = null)
    {
        var row = _factory.QueryFirstOrDefault<Row>(write,
            @"SELECT * FROM Customer
              WHERE Platform = 'youtube' AND GroupId IS NOT NULL
                AND LOWER(Username) = LOWER(@handle)
              LIMIT 1",
            new { handle });
        return row is null ? null : Map(row);
    }

    /// <summary>Returns all currently-blacklisted customers, newest first.</summary>
    public IReadOnlyList<Customer> GetBlacklisted()
    {
        using var conn = _factory.Open();
        var rows = conn.Query<Row>(
            @"SELECT * FROM Customer
              WHERE IsBlacklisted = 1
              ORDER BY COALESCE(BlacklistedAt, 0) DESC").ToList();
        return rows.Select(Map).ToList();
    }

    /// <summary>Updates only the Notes column. Whitespace input normalizes to NULL.</summary>
    public void UpdateNotes(string customerId, string? notes)
    {
        using var conn = _factory.Open();
        conn.Execute(
            "UPDATE Customer SET Notes=@notes WHERE Id = " + CustomerIdSql.Resolve("@id"),
            new { id = customerId, notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim() });
    }

    /// <summary>
    /// En son görülen <paramref name="limit"/> müşteri, LastSeenAt DESC sıralı.
    /// Arama kutusu boşken gösterilen varsayılan liste — operatörün henüz
    /// siparişi olmayan yeni kayıtları görebilmesi için (arama olmadan hiçbir
    /// yerde görünmezlerdi).
    ///
    /// <para><b>Neden sınırlı.</b> Bu metot eskiden <c>GetAll()</c>'dü ve TÜM
    /// tabloyu materialize ediyordu — <see cref="Search"/>'ün R3-04'te
    /// düzeltilen sorununun aynısı, sadece süzgeçsiz hâli. Sıralama zaten
    /// LastSeenAt DESC olduğu için sınır listenin AMACINI bozmuyor: aranan şey
    /// "en yeniler". Daha eskisine ulaşmak arama kutusunun işi; kesme UI'da
    /// açıkça yazılıyor, sessizce eksik liste göstermiyoruz.</para>
    ///
    /// <para>Süzgeçler (R3-03 ile aynı gerekçe) SQL'in içinde, limit'ten ÖNCE
    /// uygulanır — dışarıda süzülseydi süzgece uyan eski kayıt, ilk
    /// <paramref name="limit"/> genel satırın dışında kalınca kaybolurdu.</para>
    /// </summary>
    public IReadOnlyList<Customer> GetRecent(
        int limit, string? platform = null, bool registeredOnly = false)
    {
        var filters = new StringBuilder();
        if (!string.IsNullOrEmpty(platform)) filters.Append(" AND Platform = @platform");
        if (registeredOnly) filters.Append(" AND Phone IS NOT NULL AND TRIM(Phone) <> ''");

        using var conn = _factory.Open();
        var rows = conn.Query<Row>(
            $@"SELECT * FROM Customer
               WHERE 1 = 1{filters}
               ORDER BY LastSeenAt DESC
               LIMIT @limit",
            new { limit, platform }).ToList();
        return rows.Select(Map).ToList();
    }

    /// <summary>
    /// Taze pencere: ilk geçişin baktığı en yeni satır sayısı. Ölçümde (500.000
    /// satır) yoğun terimler pencereden 0,3-0,9 ms'de dönüyor; pencere dolmazsa
    /// ikinci geçiş devreye giriyor, yani doğruluk pencereye BAĞLI DEĞİL —
    /// pencere yalnızca hızlı yol.
    /// </summary>
    private const int FreshWindowSize = 5000;

    /// <summary>
    /// Kullanıcı adı VEYA isim araması (Username + DisplayName + FullName),
    /// LastSeenAt DESC sıralı. Eşleştirme kuralı yine
    /// <see cref="CustomerSearch.Matches"/>; buradaki SQL onun
    /// <see cref="CustomerSearchPlan"/> üzerinden üretilmiş birebir karşılığıdır
    /// (katlanmış SearchKey/PhoneKey kolonlarında <c>INSTR</c>).
    ///
    /// <para><b>R3-04 — neden iki geçiş.</b> Eskiden tüm tablo belleğe alınıp
    /// LINQ'te süzülüyordu (50.000 satırda 1.451 ms). Ölçüm, tek bir stratejinin
    /// yetmediğini gösterdi: <c>LastSeenAt</c> indeksinden geriye yürümek YOĞUN
    /// terimlerde çok hızlı (ilk 50 eşleşmede durur, 0,2-0,6 ms) ama NADİR
    /// terimde tüm tabloyu tarar (135-222 ms); FTS5 ise tam tersi — nadirde
    /// 0,9-3,3 ms, yoğunda bütün eşleşmeleri toplayıp sıralamak zorunda olduğu
    /// için 168-230 ms. Bu yüzden önce taze pencere denenir; pencere
    /// <paramref name="limit"/> kadar satır döndürdüyse sonuç KANITLANMIŞ
    /// doğrudur (sıralama LastSeenAt DESC olduğu için pencere dışındaki hiçbir
    /// satır ilk <paramref name="limit"/>'e giremez) ve ikinci geçişe hiç
    /// gidilmez.</para>
    ///
    /// <para>R3-03: Ek süzgeçler (<paramref name="platform"/>,
    /// <paramref name="registeredOnly"/>) SQL'in İÇİNDE, limit'ten ÖNCE
    /// uygulanır. Dışarıda süzülseydi, süzgece uyan ama ilk
    /// <paramref name="limit"/> genel eşleşmenin dışında kalan kayıt yanlış
    /// "boş sonuç" olarak kaybolurdu.</para>
    /// </summary>
    public IReadOnlyList<Customer> Search(
        string query, int limit = 50, string? platform = null, bool registeredOnly = false)
    {
        var plan = CustomerSearchPlan.Build(query);
        if (plan.MatchesNothing)
            return System.Array.Empty<Customer>();

        var parameters = new Dictionary<string, object?>
        {
            ["limit"] = limit,
            ["window"] = FreshWindowSize
        };
        var where = plan.BuildWhereClause("c", parameters);

        var filters = new StringBuilder();
        if (!string.IsNullOrEmpty(platform))
        {
            parameters["platform"] = platform;
            filters.Append(" AND c.Platform = @platform");
        }
        if (registeredOnly)
            filters.Append(" AND c.Phone IS NOT NULL AND TRIM(c.Phone) <> ''");

        using var conn = _factory.Open();

        // 1. geçiş — yalnız en yeni FreshWindowSize satır.
        var window = conn.Query<Row>(
            $@"SELECT c.* FROM (
                   SELECT * FROM Customer ORDER BY LastSeenAt DESC LIMIT @window
               ) c
               WHERE {where}{filters}
               ORDER BY c.LastSeenAt DESC
               LIMIT @limit", parameters).ToList();

        if (window.Count >= limit)
            return window.Select(Map).ToList();

        // 2. geçiş — tüm tablo. Trigram indeksi yalnız her terim 3 harften uzunsa
        // kullanılabilir; kısa terimde MATCH hata vermeden BOŞ dönerdi (R3-03'ün
        // yanlış-boş sınıfı), o yüzden tam tarama.
        var sql = plan.CanUseTrigram
            ? $@"SELECT c.* FROM CustomerFts f
                 JOIN Customer c ON c.rowid = f.rowid
                 WHERE CustomerFts MATCH @match AND {where}{filters}
                 ORDER BY c.LastSeenAt DESC
                 LIMIT @limit"
            : $@"SELECT c.* FROM Customer c
                 WHERE {where}{filters}
                 ORDER BY c.LastSeenAt DESC
                 LIMIT @limit";

        if (plan.CanUseTrigram)
            parameters["match"] = plan.BuildMatchExpression();

        return conn.Query<Row>(sql, parameters).Select(Map).ToList();
    }

    private static Customer Map(Row r) => new(
        r.Id, r.Platform, r.Username, r.DisplayName, r.AvatarUrl,
        r.FirstSeenAt, r.LastSeenAt,
        r.IsBlacklisted == 1, r.BlacklistReason, r.Notes,
        r.TotalLabelsPrinted, r.TotalAmount, r.BlacklistedAt, r.Address, r.Phone,
        RecipientPaysActive: r.RecipientPaysActive == 1,
        GroupId: r.GroupId,
        Email: r.Email,
        Tckn: r.Tckn,
        WhatsAppConsent: r.WhatsAppConsent == 1,
        SmsConsent: r.SmsConsent == 1,
        FullName: r.FullName,
        City: r.City,
        District: r.District,
        SyncSeq: r.SyncSeq,
        Invoice: InvoiceBlock.FromColumns(
            r.InvoiceTitle, r.InvoiceTaxNumber, r.InvoiceTaxOffice,
            Flag(r.InvoiceEInvoiceDeclared), Flag(r.InvoiceAddressSameAsShipping),
            r.InvoiceCity, r.InvoiceDistrict, r.InvoiceAddress),
        InvoiceChangedAt: r.InvoiceChangedAt);

    /// <summary>Fatura bloğu bayrağının okunuşu (göç 056'nın damga ölçütü buna göre: sıfırdan farklı her değer doğru;
    /// NULL <see cref="InvoiceBlock.FromColumns"/>'un varsayılanına kalır). Bloğu okuyan her sorgu bunu kullanır
    /// (<see cref="LabelRepository.GetPeriodInvoiceCandidates"/>).</summary>
    internal static bool? Flag(long? value) => value is null ? null : value != 0;

    private sealed class Row
    {
        public string Id { get; init; } = "";
        public string Platform { get; init; } = "";
        public string Username { get; init; } = "";
        public string? DisplayName { get; init; }
        public string? AvatarUrl { get; init; }
        public long FirstSeenAt { get; init; }
        public long LastSeenAt { get; init; }
        public int IsBlacklisted { get; init; }
        public string? BlacklistReason { get; init; }
        public string? Notes { get; init; }
        public int TotalLabelsPrinted { get; init; }
        public decimal TotalAmount { get; init; }
        public long? BlacklistedAt { get; init; }
        public string? Address { get; init; }
        public string? Phone { get; init; }
        public int RecipientPaysActive { get; init; }
        public string? GroupId { get; init; }
        public string? Email { get; init; }
        public string? Tckn { get; init; }
        public int WhatsAppConsent { get; init; }
        public int SmsConsent { get; init; }
        public string? FullName { get; init; }
        public string? City { get; init; }
        public string? District { get; init; }
        public long SyncSeq { get; init; }
        public string? InvoiceTitle { get; init; }
        public string? InvoiceTaxNumber { get; init; }
        public string? InvoiceTaxOffice { get; init; }
        public long? InvoiceEInvoiceDeclared { get; init; }
        public long? InvoiceAddressSameAsShipping { get; init; }
        public string? InvoiceCity { get; init; }
        public string? InvoiceDistrict { get; init; }
        public string? InvoiceAddress { get; init; }
        public long? InvoiceChangedAt { get; init; }
    }

    /// <summary>
    /// Upsert by (Platform, Username). Phase 4f intake form sync için.
    /// Mevcut müşteri varsa DisplayName, Address, Phone birim birim (form damgası
    /// yerel damgadan yeniyse ya da yerel birim damgasızsa; boş form alanı
    /// yazılmaz — kural 3) ve LastSeenAt güncellenir; yoksa yeni satır insert edilir.
    /// Dönen kayıt veritabanındaki hâldir. Arama <see cref="FindByPlatformAndUsername"/>
    /// ile aynı (birebir, yoksa kimlik anahtarı); arama ve yazım tek yazma işleminde
    /// (bkz. <see cref="UpsertPersonFromIntake"/>).
    /// </summary>
    /// <param name="mode">U14: taze bilgisayarın ilk oynatmasında <see cref="IntakeApplyMode.FillOnly"/>
    /// (<see cref="FillFromLegacyIntakeForm"/>).</param>
    public Customer UpsertFromIntakeForm(string username, string fullName, string address, string? phone, long nowUnix, long submittedAtMs,
        IntakeApplyMode mode = IntakeApplyMode.Stamped)
    {
        const string platform = "form";
        var fullNameValue = Clean(fullName);
        var addressValue = Clean(address);
        var phoneValue = Clean(phone);
        // U14: doldurma kipi DbWrite'tan ÖNCE dallanır — bütünüyle kendi kilitli işleminde. Açılan
        // satırın görülme anı formun gönderim anı (sn), işleme anı değil.
        if (mode == IntakeApplyMode.FillOnly)
            return FillFromLegacyIntakeForm(username, fullNameValue, addressValue, phoneValue,
                seenAt: submittedAtMs / 1000);
        // Damga = formun gönderim anı (kural 3).
        var at = submittedAtMs;

        using var write = DbWrite.Begin(_factory);
        var conn = write.Connection;
        var tx = write.Transaction;

        var existing = FindRow(conn, tx, platform, username);

        string id;
        if (existing is not null)
        {
            // Birim birim: değer doluysa VE yerel damga daha eski (ya da yoksa). Eski
            // form "adres" alanı tek satırdır, il/ilçe bilmez → blok bütün yazılır
            // (City/District = NULL); "form" satırlarında zaten hep boş.
            //
            // N03-k: LastSeenAt = @nowUnix düz yazımı, satır delta imlecinin
            // üzerinde/ötesindeyse güncellemeyi imlecin ARKASINDA bırakıyordu.
            // MAX(LastSeenAt+1, @nowUnix) satır başına kesin artan (bkz.
            // UpdatePhone'daki N03 düzeltmesi).
            conn.Execute(@"
                UPDATE Customer SET
                    DisplayName          = CASE WHEN @fullName IS NOT NULL AND (DisplayNameChangedAt IS NULL OR DisplayNameChangedAt < @at) THEN @fullName ELSE DisplayName END,
                    DisplayNameChangedAt = CASE WHEN @fullName IS NOT NULL AND (DisplayNameChangedAt IS NULL OR DisplayNameChangedAt < @at) THEN @at ELSE DisplayNameChangedAt END,
                    Address          = CASE WHEN @address IS NOT NULL AND (AddressChangedAt IS NULL OR AddressChangedAt < @at) THEN @address ELSE Address END,
                    City             = CASE WHEN @address IS NOT NULL AND (AddressChangedAt IS NULL OR AddressChangedAt < @at) THEN NULL ELSE City END,
                    District         = CASE WHEN @address IS NOT NULL AND (AddressChangedAt IS NULL OR AddressChangedAt < @at) THEN NULL ELSE District END,
                    AddressChangedAt = CASE WHEN @address IS NOT NULL AND (AddressChangedAt IS NULL OR AddressChangedAt < @at) THEN @at ELSE AddressChangedAt END,
                    Phone          = CASE WHEN @phone IS NOT NULL AND (PhoneChangedAt IS NULL OR PhoneChangedAt < @at) THEN @phone ELSE Phone END,
                    PhoneChangedAt = CASE WHEN @phone IS NOT NULL AND (PhoneChangedAt IS NULL OR PhoneChangedAt < @at) THEN @at ELSE PhoneChangedAt END,
                    LastSeenAt = MAX(LastSeenAt + 1, @nowUnix) -- N03-k
                WHERE Id = @id
                  AND PurgedAt IS NULL -- R10-D02: KVKK tombstone'u geç gelen form cevabına yenilmez",
                new { id = existing.Id, fullName = fullNameValue, address = addressValue, phone = phoneValue, at, nowUnix },
                tx);
            id = existing.Id;
        }
        else
        {
            id = Guid.NewGuid().ToString("N");
            conn.Execute(@"
                INSERT INTO Customer (Id, Platform, Username, IdentityKey, DisplayName, AvatarUrl, FirstSeenAt, LastSeenAt,
                                      IsBlacklisted, BlacklistReason, Notes, TotalLabelsPrinted, TotalAmount,
                                      BlacklistedAt, Address, Phone,
                                      DisplayNameChangedAt, AddressChangedAt, PhoneChangedAt)
                VALUES (@id, @platform, @username, @key, @fullName, NULL, @nowUnix, @nowUnix,
                        0, NULL, NULL, 0, 0, NULL, @address, @phone,
                        @displayAt, @addressAt, @phoneAt)",
                new
                {
                    id, platform, username, key = CustomerIdentity.KeyOrNull(username),
                    fullName = fullNameValue, nowUnix, address = addressValue, phone = phoneValue,
                    displayAt = fullNameValue is null ? (long?)null : at,
                    addressAt = addressValue is null ? (long?)null : at,
                    phoneAt = phoneValue is null ? (long?)null : at,
                }, tx);

            // R11-D01: yerelde satır YOKKEN inmiş bir KVKK tombstone'u varsa satır
            // boş doğar. Yukarıdaki UPDATE dalı zaten kapılıydı; açık olan tek
            // kapak buydu — silinen kişi, gecikmiş form cevabıyla sıfırdan
            // diriliyordu.
            conn.Execute(ScrubIfTombstonedSql, new { id }, tx);
        }

        // Yazılmak istenen değil, veritabanındaki hâl: damga kuralı birimleri
        // atlamış ya da silinmiş satıra hiç yazılmamış olabilir (R10-D02) —
        // iyimser kopya dönmek diriltilmiş veriyi çağırana (UI/sync) sızdırırdı.
        var stored = conn.QueryFirst<Row>("SELECT * FROM Customer WHERE Id = @id", new { id }, tx);
        write.Commit();
        return Map(stored);
    }

    /// <summary>
    /// U14 — platform alanı olmayan eski formun doldurma kipi. Arama ve yazım TEK kilitli işlemde
    /// (<see cref="SyncApplyScope"/>; arama <see cref="UpsertFromIntakeForm"/> ile aynı kural, kapsamın
    /// bağlantısında — U17). Birim yalnız BOŞ ve damgasızsa yazılır, damga yazılmaz; açılan satır
    /// damgasız doğar (kilit INSERT tetikleyicisini susturur, SyncSeq ekleme tetikleyicisi yine
    /// numaralar — U2). LastSeenAt ilerlemez; yalnız gerçekten doldurulan mevcut satır gönderime
    /// konur.
    /// </summary>
    /// <param name="seenAt">Açılan satırın ilk/son görülmesi: formun gönderim anı (unix s).</param>
    private Customer FillFromLegacyIntakeForm(string username, string? fullName, string? address, string? phone, long seenAt)
    {
        const string platform = "form";
        using var scope = SyncApplyScope.Begin(_factory);
        var conn = scope.Connection;
        var tx = scope.Transaction;

        var existing = FindRow(conn, tx, platform, username);
        string id;
        if (existing is not null)
        {
            id = existing.Id;
            if (conn.Execute(LegacyIntakeFillSql, new { id, fullName, address, phone }, tx) > 0)
                CustomerSyncSeq.Bump(conn, tx, id);      // kilit SyncSeq tetikleyicisini susturdu
        }
        else
        {
            id = Guid.NewGuid().ToString("N");
            conn.Execute(@"
                INSERT INTO Customer (Id, Platform, Username, IdentityKey, DisplayName, AvatarUrl, FirstSeenAt, LastSeenAt,
                                      IsBlacklisted, BlacklistReason, Notes, TotalLabelsPrinted, TotalAmount,
                                      BlacklistedAt, Address, Phone)
                VALUES (@id, @platform, @username, @key, @fullName, NULL, @seenAt, @seenAt,
                        0, NULL, NULL, 0, 0, NULL, @address, @phone)",
                new { id, platform, username, key = CustomerIdentity.KeyOrNull(username), fullName, seenAt, address, phone },
                tx);
            conn.Execute(ScrubIfTombstonedSql, new { id }, tx);   // R11-D01: kilit altında → damgasız
        }

        var stored = conn.QueryFirst<Row>("SELECT * FROM Customer WHERE Id = @id", new { id }, tx);
        scope.Commit();
        return Map(stored);
    }

    /// <summary>U14 eski form doldurması: takma ad, adres bloğu (yalnız üç parçası da boşsa), telefon —
    /// her biri yalnız BOŞ ve damgasızsa; damga kolonlarına ve LastSeenAt'e dokunulmaz. Doldurulacak
    /// birim yoksa satır eşleşmez (0 döner) — değişmeyen satır gönderime konmaz.</summary>
    private const string LegacyIntakeFillSql = @"
        UPDATE Customer SET
            DisplayName = CASE WHEN @fullName IS NOT NULL AND DisplayNameChangedAt IS NULL
                                AND NULLIF(TRIM(DisplayName), '') IS NULL THEN @fullName ELSE DisplayName END,
            Address     = CASE WHEN @address IS NOT NULL AND AddressChangedAt IS NULL
                                AND NULLIF(TRIM(Address), '') IS NULL AND NULLIF(TRIM(City), '') IS NULL
                                AND NULLIF(TRIM(District), '') IS NULL THEN @address ELSE Address END,
            Phone       = CASE WHEN @phone IS NOT NULL AND PhoneChangedAt IS NULL
                                AND NULLIF(TRIM(Phone), '') IS NULL THEN @phone ELSE Phone END
        WHERE Id = @id AND PurgedAt IS NULL
          AND (   (@fullName IS NOT NULL AND DisplayNameChangedAt IS NULL AND NULLIF(TRIM(DisplayName), '') IS NULL)
               OR (@address IS NOT NULL AND AddressChangedAt IS NULL AND NULLIF(TRIM(Address), '') IS NULL
                   AND NULLIF(TRIM(City), '') IS NULL AND NULLIF(TRIM(District), '') IS NULL)
               OR (@phone IS NOT NULL AND PhoneChangedAt IS NULL AND NULLIF(TRIM(Phone), '') IS NULL))";

    /// <summary>
    /// Intake form çoklu-platform upsert. Kişinin bildirdiği her platform kimliği
    /// için bir Customer satırı oluşturur/günceller ve hepsini tek bir
    /// <c>GroupId</c> ile bağlar. Kimliklerden biri zaten bir gruba aitse o grup
    /// yeniden kullanılır (kimlikler tek kişide birleşir), yoksa yeni grup formun
    /// kimliğinden (<paramref name="formId"/>) türer.
    /// Handle normalize: trim + baştaki '@' atılır. IG/TikTok/FB'de Username = chat
    /// handle olduğundan chat satırıyla doğal birleşir; YouTube form satırı @handle
    /// ile durur (channelId adopsiyonu Faz 3'te). İletişim/izin bilgisi tüm satırlara
    /// yazılır; DisplayName boşsa Ad Soyad'a set edilir. Grup id'yi döner.
    ///
    /// <para>Bölüm C kural 3: her birim formun gönderim anıyla
    /// (<paramref name="submittedAtMs"/>) damgalanır ve yalnız yerel birim damgası daha
    /// eskiyse ya da yoksa yazılır; boş form alanı yazılmaz. Form tek yazma işleminde
    /// uygulanır.</para>
    /// </summary>
    /// <param name="formId">Sunucudaki form gönderiminin kimliği (zorunlu, boş olamaz).</param>
    /// <param name="mode">U14: taze bilgisayarın ilk oynatmasında <see cref="IntakeApplyMode.FillOnly"/>
    /// (<see cref="FillPersonFromIntake"/>).</param>
    /// <param name="invoice">Formun şirket adına fatura bloğu (spec 2026-12-23 §8). Vergi nosu doluysa formdaki her kimlik
    /// satırına BÜTÜN yazılır (boş parça NULL; "boş form alanı yazılmaz" kuralı bloğun parçalarına uygulanmaz), damga =
    /// <paramref name="submittedAtMs"/>, yerel blok damgası daha eskiyse ya da yoksa. Null ya da vergi nosu boşsa bloğa
    /// dokunulmaz (Bireysel seçimi "değişiklik yok" demektir). Kolon değerleri <see cref="InvoiceBlock.ColumnsOf"/>'tan
    /// (yazar sözleşmesi). Blok yalnız formdaki satırlara yazılır; telefonla gruplanan öbür üyeleri kişi düzeyi okuma
    /// (<see cref="InvoiceBlockRule"/>) kapsar.</param>
    public string UpsertPersonFromIntake(
        IReadOnlyList<(string Platform, string Username, string? PreferredDisplayName)> identities,
        string fullName, string address, string? phone,
        string? email, string? tckn, bool whatsAppConsent, bool smsConsent,
        long nowUnix, Guid formId, long submittedAtMs, string? city = null, string? district = null,
        IntakeApplyMode mode = IntakeApplyMode.Stamped, InvoiceBlock? invoice = null)
    {
        // Normalize + boşları ele. PreferredDisplayName: YouTube'da channelId
        // Username olduğunda operatöre @handle gösterilsin diye taşınır (UI asla
        // channelId göstermez).
        var norm = new List<(string Platform, string Username, string? Display)>();
        foreach (var (p, u, disp) in identities)
        {
            var handle = CustomerIdentity.IntakeHandleOf(u);
            if (handle.Length > 0) norm.Add((p, handle, string.IsNullOrWhiteSpace(disp) ? null : disp!.Trim()));
        }
        if (norm.Count == 0) throw new ArgumentException("En az bir kimlik gerekli", nameof(identities));

        // Gerçek Ad Soyad'ı ayrı kolona yaz (boşsa null). DisplayName fallback'ı
        // aşağıda ayrıca korunur (chat takma adı ezilmesin diye).
        // Boş form alanı YAZILMAZ (kural 3). Adres bloğu tek birim: parçalarından biri
        // doluysa blok formun hâliyle yazılır (boş parça = NULL), hiçbiri doluysa yazılmaz.
        // İl/ilçe 2026-08-03'ten sonraki formlardan gelir; eski gönderimlerde boş.
        var fullNameValue = Clean(fullName);
        var phoneValue = Clean(phone);
        var addressValue = Clean(address);
        var cityValue = Clean(city);
        var districtValue = Clean(district);
        var emailValue = Clean(email);
        var tcknValue = Clean(tckn);
        var hasAddress = addressValue is not null || cityValue is not null || districtValue is not null;
        // Fatura bloğu tek birim, her yolda BÜTÜN (göç 056): vergi nosu boşsa sekizi null, blok yok.
        var invoiceColumns = InvoiceBlock.ColumnsOf(invoice);
        // Damga = formun gönderim anı, işleme anı DEĞİL: her bilgisayar formları kendi
        // imleciyle oynatır; geç açılan bilgisayar eski formu "şimdi" damgasıyla yazsaydı
        // sonradan yapılmış elle düzeltmeleri her yerde ezerdi.
        var at = submittedAtMs;
        if (formId == Guid.Empty)
            throw new ArgumentException(
                "Formun kimliği gerekli: yeni grup ondan türer — boş kimlik ilgisiz kişileri tek grupta toplardı",
                nameof(formId));

        // U14 — taze bilgisayarın ilk tam oynatması: doldurma kipi DbWrite'tan ÖNCE dallanır ve
        // bütünüyle kendi SyncApplyScope'unda koşar (eşleştirme ve grup çözümü dahil her okuma
        // kapsamın bağlantısında — U17).
        if (mode == IntakeApplyMode.FillOnly)
            return FillPersonFromIntake(norm, formId, submittedAtMs,
                fullNameValue, phoneValue, addressValue, cityValue, districtValue, emailValue, tcknValue,
                whatsAppConsent, smsConsent, invoice);

        // Bütün form TEK yazma işleminde (BEGIN IMMEDIATE — okumadan önce yazma kilidi):
        // arama → grup çözümü → güncelleme/ekleme → telefonla gruplama → kara liste
        // yayılımı. Ayrı ifadelerde kalsaydı arada bir yeniden anahtarlama (kendi
        // işleminde kopyayı siler, yönlendirme yazar) Id ile yazımı 0 satıra düşürür,
        // form imleci ilerlediği için de form o bilgisayarda sessizce kaybolurdu; geç bir
        // hata da yarım uygulanmış form bırakırdı. Her okuma ve yazma işlemin bağlantısıyla
        // (U17).
        using var write = DbWrite.Begin(_factory);
        var conn = write.Connection;
        var tx = write.Transaction;

        var groupId = ResolveIntakeGroup(conn, tx, norm, phoneValue, formId);

        foreach (var (p, u, disp) in norm)
        {
            // Gösterilecek ad: YouTube'da channelId Username olduğunda @handle (disp);
            // diğerlerinde Ad Soyad. UI asla channelId göstermesin diye önemli.
            //
            // Kabul edilen sınır: takma ad yalnız yerelde BOŞSA doldurulur ama formun
            // damgasını taşır. Eşzamanlı pencerede (bu bilgisayar satırı formdan açtı, başka
            // bilgisayarda aynı kimliğin sohbetten gelmiş dolu takma adı var ve sohbet anı
            // formdan eski) sunucu birim kuralıyla formun değerini seçer; öbür bilgisayardaki
            // takma ad Ad Soyad'la değişir. Kabul edildi.
            var displayForRow = disp ?? fullNameValue;
            var existing = FindExistingForIntake(conn, tx, p, u);
            if (existing is not null)
            {
                conn.Execute(IntakeUpdateSql, WithInvoice(new
                {
                    id = existing.Id, at, now = nowUnix, groupId,
                    hasAddress = hasAddress ? 1 : 0, address = addressValue, city = cityValue, district = districtValue,
                    phone = phoneValue, email = emailValue, tckn = tcknValue,
                    wa = whatsAppConsent ? 1 : 0, sms = smsConsent ? 1 : 0,
                    displayForRow, fullName = fullNameValue,
                }, invoiceColumns), tx);
            }
            else
            {
                var newId = Guid.NewGuid().ToString("N");
                conn.Execute(IntakeInsertSql, WithInvoice(new
                {
                    id = newId, p, u, key = CustomerIdentity.KeyOrNull(u), displayForRow, now = nowUnix,
                    address = addressValue, city = cityValue, district = districtValue,
                    phone = phoneValue, groupId, email = emailValue, tckn = tcknValue,
                    wa = whatsAppConsent ? 1 : 0, sms = smsConsent ? 1 : 0, fullName = fullNameValue,
                    // Yalnız DOLU birim damgalanır; izin her zaman formun cevabıdır.
                    displayAt = displayForRow is null ? (long?)null : at,
                    groupAt = at,
                    addressAt = hasAddress ? at : (long?)null,
                    phoneAt = phoneValue is null ? (long?)null : at,
                    emailAt = emailValue is null ? (long?)null : at,
                    tcknAt = tcknValue is null ? (long?)null : at,
                    consentAt = at,
                    fullNameAt = fullNameValue is null ? (long?)null : at,
                }, invoiceColumns, invoiceAt: invoiceColumns.TaxNumber is null ? null : at), tx);

                // R11-D01: yukarıdaki UPDATE dalı "AND PurgedAt IS NULL" ile
                // kapılıydı ama yerelde satırı hiç olmayan silinmiş kimlik bu
                // dala düşüyor ve formun TÜM kişisel verisini (ad, adres,
                // telefon, e-posta, TCKN) sıfırdan yazıyordu. Karar artık
                // kimliğin kendisinde duruyor; satır boş doğuyor.
                conn.Execute(ScrubIfTombstonedSql, new { id = newId }, tx);
            }
        }

        // Telefon-bazlı otomatik birleştirme: aynı telefona sahip mevcut TÜM
        // müşterileri (ve ait oldukları grupların kalan üyelerini) bu gruba çek.
        // Böylece aynı kişi farklı platformdan ayrı ayrı kaydolmuşsa tek kart olur.
        // BAŞKA satırların GroupId'si de formdan türeyen yazımdır → aynı damga, aynı
        // "yalnız daha yeniyse" kuralı (sonradan elle ayrılan satır geri bağlanmaz).
        if (phoneValue is not null)
        {
            var otherGroups = conn.Query<string>(
                @"SELECT DISTINCT GroupId FROM Customer
                  WHERE Phone = @phoneValue AND GroupId IS NOT NULL
                    AND TRIM(GroupId) <> '' AND GroupId <> @groupId",
                new { phoneValue, groupId }, tx)
                .Where(g => !string.IsNullOrWhiteSpace(g)).ToList();

            conn.Execute(
                @"UPDATE Customer SET GroupId = @groupId, GroupIdChangedAt = @at
                  WHERE Phone = @phoneValue AND (GroupId IS NULL OR GroupId <> @groupId)
                    AND (GroupIdChangedAt IS NULL OR GroupIdChangedAt < @at)",
                new { groupId, phoneValue, at }, tx);

            if (otherGroups.Count > 0)
                conn.Execute(
                    @"UPDATE Customer SET GroupId = @groupId, GroupIdChangedAt = @at
                      WHERE GroupId IN @otherGroups
                        AND (GroupIdChangedAt IS NULL OR GroupIdChangedAt < @at)",
                    new { groupId, otherGroups, at }, tx);
        }

        // Kara liste yayılımı HER formda (telefonla gruplamadan sonra): telefonsuz form
        // da kimlikleri gruba koyar (mevcut gruba katılım ya da yeni grup). Kara liste
        // satır bayrağından okunduğu için (sohbet, etiket kuyruğu, çekiliş) yayılım
        // yalnız telefon dalında koşunca telefonsuz formla gruba giren yeni kimlik
        // işaretsiz kalıyor, kişi o platformdan alışveriş yapabiliyordu.
        // Yayılım da formdan türer: formun damgası, aynı "yalnız daha yeniyse" kuralı.
        // Kaynak üyenin kara liste tarihi yoksa yayılan tarih de formdan (gönderim
        // anı, sn): işleme anı aynı formu işleyen bilgisayarlarda farklı olurdu.
        PropagateGroupBlacklist(conn, tx, groupId, fallbackAt: at / 1000, formAt: at);

        write.Commit();
        return groupId;
    }

    /// <summary>Formun grubu — iki kipte ortak, çağıranın işleminde (U17): kimliklerden biri zaten
    /// gruplanmışsa o grup; yoksa aynı telefonlu mevcut bir grup (aynı kişi başka platformdan tekrar
    /// kaydolduğunda); yoksa formun kimliğinden türeyen yeni grup.</summary>
    private static string ResolveIntakeGroup(
        System.Data.IDbConnection conn, System.Data.IDbTransaction tx,
        IReadOnlyList<(string Platform, string Username, string? Display)> norm, string? phoneValue, Guid formId)
    {
        // Kimliklerden biri zaten gruplanmışsa onu kullan.
        foreach (var (p, u, _) in norm)
        {
            var existing = FindExistingForIntake(conn, tx, p, u);
            if (existing?.GroupId is { Length: > 0 } g) return g;
        }
        // Telefon-bazlı: kimlikler eşleşmese bile aynı telefonlu mevcut bir grup
        // varsa onu kullan (aynı kişi başka platformdan tekrar kaydolduğunda). Birden çok
        // grup varsa en küçüğü: tarama (ekleme) sırası bilgisayardan bilgisayara değişir,
        // aynı veriye sahip iki bilgisayar formu farklı gruba bağlamasın.
        if (phoneValue is not null)
        {
            var byPhone = conn.QueryFirstOrDefault<string>(
                @"SELECT GroupId FROM Customer
                  WHERE Phone = @phoneValue AND GroupId IS NOT NULL AND TRIM(GroupId) <> ''
                  ORDER BY GroupId
                  LIMIT 1",
                new { phoneValue }, tx);
            if (!string.IsNullOrWhiteSpace(byPhone)) return byPhone;
        }
        // Yeni grup formun kimliğinden türer (bugünkü GroupId biçimi, "N"), rastgele DEĞİL:
        // grup birimi formun damgasını taşır; aynı formu birbirinin gönderimini görmeden
        // işleyen iki bilgisayar rastgele grupla eşit damgalı iki farklı değer yazardı —
        // sunucu da istemci de eşit damgayı yok saydığı için hiç yakınsamazlardı (kart
        // bölünür, toplam yanlış, grup kara listesi yanlış kümede). Doldurma kipinde de aynı
        // değer: taze bilgisayarın oynattığı form her yerde aynı grubu açar.
        return formId.ToString("N");
    }

    /// <summary>
    /// U14 — taze bilgisayarın ilk tam oynatması (<see cref="UpsertPersonFromIntake"/>'in doldurma
    /// kipi). Eşleştirme, grup çözümü ve yazımlar TEK kilitli işlemde (<see cref="SyncApplyScope"/>;
    /// her okuma kapsamın bağlantısında — U17). Birim yalnız BOŞ ve damgasızsa yazılır, damga
    /// yazılmaz; açılan satır damgasız doğar (kilit INSERT tetikleyicisini susturur, SyncSeq ekleme
    /// tetikleyicisi yine numaralar — U2). Telefonla gruplama yalnız boş ve damgasız GroupId'ye,
    /// başka grupları birleştirmez. Yalnız gerçekten doldurulan mevcut satırların SyncSeq'i açıkça
    /// ilerler (damgasız doldurma sunucuda da yalnız boşu doldurur); LastSeenAt ilerlemez (2. inceleme).
    ///
    /// <para>Kabul edilen sınır (geçiş penceresi): oynatma formları eskiden yeniye uyguladığı için
    /// sunucuda olmayan bir birimi oynatmanın başlangıcından (T0) önceki en ESKİ form doldurur; aynı
    /// birimi taşıyan daha yeni (yine T0 öncesi) form onu değiştirmez — T0'dan sonraki form damgalı
    /// uygulanır ve yazar.</para>
    /// </summary>
    /// <param name="submittedAtMs">Formun gönderim anı: açılan satırın ilk/son görülmesi (saniyeye
    /// çevrilir) ve kara liste yayılımının tarih yedeği.</param>
    /// <param name="invoice">Formun fatura bloğu: yalnız boş (vergi nosu boş) ve damgasız bloğu bütün doldurur, damga
    /// yazmaz; açılan satıra damgasız yazılır. Damgalı boş blok kaldırılmıştır, doldurulmaz.</param>
    private string FillPersonFromIntake(
        List<(string Platform, string Username, string? Display)> norm, Guid formId, long submittedAtMs,
        string? fullName, string? phone, string? address, string? city, string? district,
        string? email, string? tckn, bool whatsAppConsent, bool smsConsent, InvoiceBlock? invoice)
    {
        var hasAddress = address is not null || city is not null || district is not null;
        var invoiceColumns = InvoiceBlock.ColumnsOf(invoice);
        // Oynatmanın açtığı satırın görülme anı formun gönderim anı — "şimdi" değil.
        var seenAt = submittedAtMs / 1000;

        using var scope = SyncApplyScope.Begin(_factory);
        var conn = scope.Connection;
        var tx = scope.Transaction;

        var groupId = ResolveIntakeGroup(conn, tx, norm, phone, formId);
        var touched = new List<string>();

        foreach (var (p, u, disp) in norm)
        {
            var displayForRow = disp ?? fullName;
            var existing = FindExistingForIntake(conn, tx, p, u);
            if (existing is not null)
            {
                if (conn.Execute(IntakeFillSql, WithInvoice(new
                    {
                        id = existing.Id, groupId,
                        hasAddress = hasAddress ? 1 : 0, address, city, district,
                        phone, email, tckn, wa = whatsAppConsent ? 1 : 0, sms = smsConsent ? 1 : 0,
                        displayForRow, fullName,
                    }, invoiceColumns), tx) > 0)
                    touched.Add(existing.Id);          // yalnız en az bir birim doldurulduysa (UPDATE koşulu)
            }
            else
            {
                var newId = Guid.NewGuid().ToString("N");
                conn.Execute(IntakeInsertSql, WithInvoice(new
                {
                    id = newId, p, u, key = CustomerIdentity.KeyOrNull(u), displayForRow, now = seenAt,
                    address, city, district, phone, groupId, email, tckn,
                    wa = whatsAppConsent ? 1 : 0, sms = smsConsent ? 1 : 0, fullName,
                    displayAt = (long?)null, groupAt = (long?)null, addressAt = (long?)null, phoneAt = (long?)null,
                    emailAt = (long?)null, tcknAt = (long?)null, consentAt = (long?)null, fullNameAt = (long?)null,
                }, invoiceColumns, invoiceAt: null), tx);
                conn.Execute(ScrubIfTombstonedSql, new { id = newId }, tx);   // R11-D01: kilit altında → damgasız
            }
        }

        if (phone is not null)
            touched.AddRange(conn.Query<string>(
                @"UPDATE Customer SET GroupId = @groupId
                  WHERE Phone = @phone AND NULLIF(TRIM(GroupId), '') IS NULL AND GroupIdChangedAt IS NULL
                    AND PurgedAt IS NULL
                  RETURNING Id",
                new { groupId, phone }, tx));

        // Kara liste yayılımı HER formda (#495 — telefonsuz form da kimliği gruba koyar), doldurma
        // olarak: yalnız boş ve damgasız kara liste birimine, kilit altında damgasız. Yerel türetilmiş
        // eylemdir; o satırlar ayrıca gönderime konmaz — her bilgisayar aynı grup ve kara liste
        // verisinden aynı sonucu türetir. Tarih yedeği formdan (damgalı kiple aynı gerekçe).
        PropagateGroupBlacklist(conn, tx, groupId, fallbackAt: seenAt, formAt: null, fillOnly: true);

        // Kilit SyncSeq tetikleyicisini susturduğu için açıkça, tek tek (çağrı başına tek satır).
        foreach (var id in touched.Distinct(StringComparer.Ordinal))
            CustomerSyncSeq.Bump(conn, tx, id);
        scope.Commit();
        return groupId;
    }

    /// <summary>U14 doldurma: her birim yalnız yerel birim BOŞ ve damgasızsa; damga kolonlarına ve
    /// LastSeenAt'e dokunulmaz. Bayrak yalnız "evet" doldurur; adres bloğu yalnız üç parçası boşsa
    /// bütün; fatura bloğu (göç 056) yalnız vergi nosu boş ve damgasızsa, sekiz parçasıyla bütün (damgalı
    /// boş blok kaldırılmıştır). Doldurulacak birim yoksa satır eşleşmez (0 döner).</summary>
    private const string IntakeFillSql = @"
        UPDATE Customer SET
            GroupId  = CASE WHEN NULLIF(TRIM(GroupId), '') IS NULL AND GroupIdChangedAt IS NULL THEN @groupId ELSE GroupId END,
            Address  = CASE WHEN @hasAddress = 1 AND AddressChangedAt IS NULL
                             AND NULLIF(TRIM(Address), '') IS NULL AND NULLIF(TRIM(City), '') IS NULL
                             AND NULLIF(TRIM(District), '') IS NULL THEN @address ELSE Address END,
            City     = CASE WHEN @hasAddress = 1 AND AddressChangedAt IS NULL
                             AND NULLIF(TRIM(Address), '') IS NULL AND NULLIF(TRIM(City), '') IS NULL
                             AND NULLIF(TRIM(District), '') IS NULL THEN @city ELSE City END,
            District = CASE WHEN @hasAddress = 1 AND AddressChangedAt IS NULL
                             AND NULLIF(TRIM(Address), '') IS NULL AND NULLIF(TRIM(City), '') IS NULL
                             AND NULLIF(TRIM(District), '') IS NULL THEN @district ELSE District END,
            Phone    = CASE WHEN @phone IS NOT NULL AND PhoneChangedAt IS NULL AND NULLIF(TRIM(Phone), '') IS NULL THEN @phone ELSE Phone END,
            Email    = CASE WHEN @email IS NOT NULL AND EmailChangedAt IS NULL AND NULLIF(TRIM(Email), '') IS NULL THEN @email ELSE Email END,
            Tckn     = CASE WHEN @tckn IS NOT NULL AND TcknChangedAt IS NULL AND NULLIF(TRIM(Tckn), '') IS NULL THEN @tckn ELSE Tckn END,
            WhatsAppConsent = CASE WHEN @wa = 1 AND WhatsAppConsentChangedAt IS NULL THEN 1 ELSE WhatsAppConsent END,
            SmsConsent      = CASE WHEN @sms = 1 AND SmsConsentChangedAt IS NULL THEN 1 ELSE SmsConsent END,
            DisplayName = CASE WHEN @displayForRow IS NOT NULL AND DisplayNameChangedAt IS NULL
                                AND NULLIF(TRIM(DisplayName), '') IS NULL THEN @displayForRow ELSE DisplayName END,
            FullName    = CASE WHEN @fullName IS NOT NULL AND FullNameChangedAt IS NULL
                                AND NULLIF(TRIM(FullName), '') IS NULL THEN @fullName ELSE FullName END,
            InvoiceTitle                 = CASE WHEN @hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL THEN @invoiceTitle                 ELSE InvoiceTitle                 END,
            InvoiceTaxNumber             = CASE WHEN @hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL THEN @invoiceTaxNumber             ELSE InvoiceTaxNumber             END,
            InvoiceTaxOffice             = CASE WHEN @hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL THEN @invoiceTaxOffice             ELSE InvoiceTaxOffice             END,
            InvoiceEInvoiceDeclared      = CASE WHEN @hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL THEN @invoiceEInvoiceDeclared      ELSE InvoiceEInvoiceDeclared      END,
            InvoiceAddressSameAsShipping = CASE WHEN @hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL THEN @invoiceAddressSameAsShipping ELSE InvoiceAddressSameAsShipping END,
            InvoiceCity                  = CASE WHEN @hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL THEN @invoiceCity                  ELSE InvoiceCity                  END,
            InvoiceDistrict              = CASE WHEN @hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL THEN @invoiceDistrict              ELSE InvoiceDistrict              END,
            InvoiceAddress               = CASE WHEN @hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL THEN @invoiceAddress               ELSE InvoiceAddress               END
        WHERE Id = @id
          AND PurgedAt IS NULL
          -- LastSeenAt ilerlemediğinden UPDATE başka hiçbir şeyi değiştirmez: yalnız en az bir birim
          -- gerçekten doluyorsa eşleşsin — yoksa her eşleşen satır değişmiş sayılıp gönderime girerdi.
          AND (   (NULLIF(TRIM(GroupId), '') IS NULL AND GroupIdChangedAt IS NULL)
               OR (@hasAddress = 1 AND AddressChangedAt IS NULL AND NULLIF(TRIM(Address), '') IS NULL
                   AND NULLIF(TRIM(City), '') IS NULL AND NULLIF(TRIM(District), '') IS NULL)
               OR (@phone IS NOT NULL AND PhoneChangedAt IS NULL AND NULLIF(TRIM(Phone), '') IS NULL)
               OR (@email IS NOT NULL AND EmailChangedAt IS NULL AND NULLIF(TRIM(Email), '') IS NULL)
               OR (@tckn IS NOT NULL AND TcknChangedAt IS NULL AND NULLIF(TRIM(Tckn), '') IS NULL)
               OR (@wa = 1 AND WhatsAppConsentChangedAt IS NULL AND WhatsAppConsent = 0)
               OR (@sms = 1 AND SmsConsentChangedAt IS NULL AND SmsConsent = 0)
               OR (@displayForRow IS NOT NULL AND DisplayNameChangedAt IS NULL AND NULLIF(TRIM(DisplayName), '') IS NULL)
               OR (@fullName IS NOT NULL AND FullNameChangedAt IS NULL AND NULLIF(TRIM(FullName), '') IS NULL)
               OR (@hasInvoice = 1 AND InvoiceChangedAt IS NULL AND NULLIF(TRIM(InvoiceTaxNumber), '') IS NULL))";

    /// <summary>Form → mevcut satır. Her birim: form değeri doluysa VE yerel damga daha
    /// eski ya da yoksa yaz + damga = @at (kural 3). Eşit damga yankıdır. SET ifadeleri
    /// ESKİ satır değerlerine göre hesaplanır (SQL), yani değer ve damga CASE'leri aynı
    /// koşulu görür. Damga değiştiği için damga tetikleyicisi çalışmaz.
    ///
    /// <para>SyncSeq tetikleyicisi değere değil SET listesine bakar (<c>UPDATE OF</c>): bu
    /// ifade bütün birim kolonlarını SET'te taşıdığı için (silinmemiş) satırı HER koşuşta —
    /// hiçbir birim yazılmasa da, eşit damgalı yankıda bile — gönderime yeniden koyar.
    /// Zararsız (sunucu aynı damgaları yok sayar), yalnız fazladan bir gönderim.</para>
    ///
    /// <para>Fatura bloğu (göç 056) tek birim: formda vergi no varsa (<c>@hasInvoice</c>) sekiz parça
    /// formun değeriyle BÜTÜN yazılır, boş parça NULL — eski fatura adresi ya da eski unvan kalmaz.</para></summary>
    private const string IntakeUpdateSql = @"
        UPDATE Customer SET
            GroupId          = CASE WHEN GroupIdChangedAt IS NULL OR GroupIdChangedAt < @at THEN @groupId ELSE GroupId END,
            GroupIdChangedAt = CASE WHEN GroupIdChangedAt IS NULL OR GroupIdChangedAt < @at THEN @at ELSE GroupIdChangedAt END,
            Address  = CASE WHEN @hasAddress = 1 AND (AddressChangedAt IS NULL OR AddressChangedAt < @at) THEN @address  ELSE Address  END,
            City     = CASE WHEN @hasAddress = 1 AND (AddressChangedAt IS NULL OR AddressChangedAt < @at) THEN @city     ELSE City     END,
            District = CASE WHEN @hasAddress = 1 AND (AddressChangedAt IS NULL OR AddressChangedAt < @at) THEN @district ELSE District END,
            AddressChangedAt = CASE WHEN @hasAddress = 1 AND (AddressChangedAt IS NULL OR AddressChangedAt < @at) THEN @at ELSE AddressChangedAt END,
            Phone          = CASE WHEN @phone IS NOT NULL AND (PhoneChangedAt IS NULL OR PhoneChangedAt < @at) THEN @phone ELSE Phone END,
            PhoneChangedAt = CASE WHEN @phone IS NOT NULL AND (PhoneChangedAt IS NULL OR PhoneChangedAt < @at) THEN @at ELSE PhoneChangedAt END,
            Email          = CASE WHEN @email IS NOT NULL AND (EmailChangedAt IS NULL OR EmailChangedAt < @at) THEN @email ELSE Email END,
            EmailChangedAt = CASE WHEN @email IS NOT NULL AND (EmailChangedAt IS NULL OR EmailChangedAt < @at) THEN @at ELSE EmailChangedAt END,
            Tckn          = CASE WHEN @tckn IS NOT NULL AND (TcknChangedAt IS NULL OR TcknChangedAt < @at) THEN @tckn ELSE Tckn END,
            TcknChangedAt = CASE WHEN @tckn IS NOT NULL AND (TcknChangedAt IS NULL OR TcknChangedAt < @at) THEN @at ELSE TcknChangedAt END,
            WhatsAppConsent          = CASE WHEN WhatsAppConsentChangedAt IS NULL OR WhatsAppConsentChangedAt < @at THEN @wa ELSE WhatsAppConsent END,
            WhatsAppConsentChangedAt = CASE WHEN WhatsAppConsentChangedAt IS NULL OR WhatsAppConsentChangedAt < @at THEN @at ELSE WhatsAppConsentChangedAt END,
            SmsConsent          = CASE WHEN SmsConsentChangedAt IS NULL OR SmsConsentChangedAt < @at THEN @sms ELSE SmsConsent END,
            SmsConsentChangedAt = CASE WHEN SmsConsentChangedAt IS NULL OR SmsConsentChangedAt < @at THEN @at ELSE SmsConsentChangedAt END,
            DisplayName          = CASE WHEN NULLIF(TRIM(DisplayName), '') IS NULL AND @displayForRow IS NOT NULL
                                         AND (DisplayNameChangedAt IS NULL OR DisplayNameChangedAt < @at)
                                        THEN @displayForRow ELSE DisplayName END,
            DisplayNameChangedAt = CASE WHEN NULLIF(TRIM(DisplayName), '') IS NULL AND @displayForRow IS NOT NULL
                                         AND (DisplayNameChangedAt IS NULL OR DisplayNameChangedAt < @at)
                                        THEN @at ELSE DisplayNameChangedAt END,
            FullName          = CASE WHEN @fullName IS NOT NULL AND (FullNameChangedAt IS NULL OR FullNameChangedAt < @at) THEN @fullName ELSE FullName END,
            FullNameChangedAt = CASE WHEN @fullName IS NOT NULL AND (FullNameChangedAt IS NULL OR FullNameChangedAt < @at) THEN @at ELSE FullNameChangedAt END,
            InvoiceTitle                 = CASE WHEN @hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at) THEN @invoiceTitle                 ELSE InvoiceTitle                 END,
            InvoiceTaxNumber             = CASE WHEN @hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at) THEN @invoiceTaxNumber             ELSE InvoiceTaxNumber             END,
            InvoiceTaxOffice             = CASE WHEN @hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at) THEN @invoiceTaxOffice             ELSE InvoiceTaxOffice             END,
            InvoiceEInvoiceDeclared      = CASE WHEN @hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at) THEN @invoiceEInvoiceDeclared      ELSE InvoiceEInvoiceDeclared      END,
            InvoiceAddressSameAsShipping = CASE WHEN @hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at) THEN @invoiceAddressSameAsShipping ELSE InvoiceAddressSameAsShipping END,
            InvoiceCity                  = CASE WHEN @hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at) THEN @invoiceCity                  ELSE InvoiceCity                  END,
            InvoiceDistrict              = CASE WHEN @hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at) THEN @invoiceDistrict              ELSE InvoiceDistrict              END,
            InvoiceAddress               = CASE WHEN @hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at) THEN @invoiceAddress               ELSE InvoiceAddress               END,
            InvoiceChangedAt             = CASE WHEN @hasInvoice = 1 AND (InvoiceChangedAt IS NULL OR InvoiceChangedAt < @at) THEN @at                            ELSE InvoiceChangedAt             END,
            LastSeenAt = MAX(LastSeenAt + 1, @now) -- N03-k: delta imleci için kesin artan
        WHERE Id = @id
          AND PurgedAt IS NULL -- R10-D02: KVKK tombstone'u geç gelen form cevabına yenilmez";

    /// <summary>Form → yeni satır. Dolu birimler açık damga taşır; GroupId ve izinler
    /// (WhatsApp, SMS) HER ZAMAN damgalanır — grup formdan türer, izin formun cevabıdır
    /// ("hayır" da). Boş birimin damgası null: INSERT tetikleyicisi de damgalamaz, çünkü
    /// birim boştur. Fatura bloğu (göç 056) varsa bütün, damgası <c>@invoiceAt</c> (damgalı kipte
    /// formun anı, doldurma kipinde null); yoksa sekiz parça ve damga null.</summary>
    private const string IntakeInsertSql = @"
        INSERT INTO Customer
          (Id, Platform, Username, IdentityKey, DisplayName, AvatarUrl, FirstSeenAt, LastSeenAt,
           IsBlacklisted, BlacklistReason, Notes, TotalLabelsPrinted, TotalAmount,
           BlacklistedAt, Address, Phone, RecipientPaysActive,
           GroupId, Email, Tckn, WhatsAppConsent, SmsConsent, FullName, City, District,
           DisplayNameChangedAt, GroupIdChangedAt, AddressChangedAt, PhoneChangedAt, EmailChangedAt,
           TcknChangedAt, WhatsAppConsentChangedAt, SmsConsentChangedAt, FullNameChangedAt,
           InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared, InvoiceAddressSameAsShipping,
           InvoiceCity, InvoiceDistrict, InvoiceAddress, InvoiceChangedAt)
        VALUES
          (@id, @p, @u, @key, @displayForRow, NULL, @now, @now,
           0, NULL, NULL, 0, 0,
           NULL, @address, @phone, 0,
           @groupId, @email, @tckn, @wa, @sms, @fullName, @city, @district,
           @displayAt, @groupAt, @addressAt, @phoneAt, @emailAt,
           @tcknAt, @consentAt, @consentAt, @fullNameAt,
           @invoiceTitle, @invoiceTaxNumber, @invoiceTaxOffice, @invoiceEInvoiceDeclared, @invoiceAddressSameAsShipping,
           @invoiceCity, @invoiceDistrict, @invoiceAddress, @invoiceAt)";

    /// <summary>Bloğu yazan ifadelerin (form yazımı, <see cref="TryClearInvoiceForPerson"/>) parametrelerine fatura
    /// bloğununkileri ekler: <c>@hasInvoice</c> (blok var: vergi nosu dolu), sekiz parça
    /// (<see cref="InvoiceBlock.ColumnsOf"/>'un değerleri, yazar sözleşmesi; bayraklar 0/1) ve <c>@invoiceAt</c> (yalnız
    /// form ekleme ifadesinin damgası).</summary>
    private static DynamicParameters WithInvoice(object parameters, InvoiceColumns invoice, long? invoiceAt = null)
    {
        static int? Bit(bool? value) => value is { } v ? (v ? 1 : 0) : null;

        var p = new DynamicParameters(parameters);
        p.Add("hasInvoice", invoice.TaxNumber is null ? 0 : 1);
        p.Add("invoiceTitle", invoice.Title);
        p.Add("invoiceTaxNumber", invoice.TaxNumber);
        p.Add("invoiceTaxOffice", invoice.TaxOffice);
        p.Add("invoiceEInvoiceDeclared", Bit(invoice.EInvoiceDeclared));
        p.Add("invoiceAddressSameAsShipping", Bit(invoice.AddressSameAsShipping));
        p.Add("invoiceCity", invoice.City);
        p.Add("invoiceDistrict", invoice.District);
        p.Add("invoiceAddress", invoice.Address);
        p.Add("invoiceAt", invoiceAt);
        return p;
    }

    /// <summary>Grupta kara listede en az bir üye varsa, o üyenin sebep/tarihiyle
    /// tüm grubu kara listeye alır (birleştirme kara liste kaçışını kapatsın diye).
    /// Verilen açık bağlantıyı (ve varsa işlemi) kullanır.</summary>
    /// <param name="fallbackAt">Kaynak üyenin kara liste tarihi yoksa yazılacak tarih (sn).</param>
    /// <param name="formAt">Doluysa yayılım formdan türeyen yazımdır: kara liste damgası =
    /// formun gönderim anı ve yalnız yerel damga daha eskiyse ya da yoksa yazılır — eski
    /// formun geç oynatılması, başka bilgisayarda sonradan kara listeden çıkarılmış satırı
    /// yeniden kara listeye almaz. Boşsa (elle birleştirme) yerel eylemdir: tetikleyici
    /// "şimdi" damgalar.</param>
    /// <param name="fillOnly">U14 — taze bilgisayarın ilk oynatması: yalnız kara liste birimi BOŞ
    /// (kara listede değil) VE damgasız satırlar. Çağıran <see cref="SyncApplyScope"/> içinde: damga
    /// yazılmaz, SyncSeq ilerlemez. Başka bilgisayarda bilerek kara listeden çıkarılmış (damgalı) satır
    /// yeniden kara listeye alınmaz. <paramref name="formAt"/> yok sayılır. Yalnız yayılım alan satır
    /// gönderilmez; başka bir birimi de doldurulup gönderime giren satır kara listeyi damgasız taşır
    /// (sunucu yalnız boşsa doldurur). Kabul edilen sınır (önemsiz): kara listede olmayan damgasız
    /// satırda kalmış eski <c>BlacklistReason</c>/<c>BlacklistedAt</c> kaynağın değerleriyle ezilir —
    /// <c>CustomerUnitMerge.FillBlacklist</c> ise hedefin mevcut sebep/tarihini korur.</param>
    private static void PropagateGroupBlacklist(
        System.Data.IDbConnection conn, System.Data.IDbTransaction? tx, string groupId, long fallbackAt,
        long? formAt, bool fillOnly = false)
    {
        // Eşit tarihte Id bozar: tarama sırası (ekleme sırası) bilgisayardan bilgisayara
        // değişir; aynı veriye sahip iki bilgisayar farklı kaynak seçip eşit damgayla farklı
        // sebep yayardı.
        var b = conn.QueryFirstOrDefault<Row>(
            @"SELECT * FROM Customer
              WHERE GroupId = @groupId AND IsBlacklisted = 1
              ORDER BY COALESCE(BlacklistedAt, 0) DESC, Id LIMIT 1",
            new { groupId }, tx);
        if (b is null) return;

        var reason = b.BlacklistReason;
        var at = b.BlacklistedAt ?? fallbackAt;
        if (fillOnly)
            conn.Execute(
                @"UPDATE Customer SET IsBlacklisted = 1, BlacklistReason = @reason, BlacklistedAt = @at
                  WHERE GroupId = @groupId AND IsBlacklisted = 0 AND BlacklistChangedAt IS NULL",
                new { groupId, reason, at }, tx);
        else if (formAt is null)
            conn.Execute(
                @"UPDATE Customer SET IsBlacklisted = 1, BlacklistReason = @reason, BlacklistedAt = @at
                  WHERE GroupId = @groupId AND IsBlacklisted = 0",
                new { groupId, reason, at }, tx);
        else
            conn.Execute(
                @"UPDATE Customer SET IsBlacklisted = 1, BlacklistReason = @reason, BlacklistedAt = @at,
                                      BlacklistChangedAt = @formAt
                  WHERE GroupId = @groupId AND IsBlacklisted = 0
                    AND (BlacklistChangedAt IS NULL OR BlacklistChangedAt < @formAt)",
                new { groupId, reason, at, formAt }, tx);
    }

    /// <summary>
    /// Intake form kimliğini mevcut bir Customer satırıyla eşleştirir; böylece
    /// alışveriş geçmişi olan (numarasız otomatik kaydedilmiş) müşteri, formu
    /// doldurduğunda AYRI satır açmaz, mevcut satırı güncelleriz.
    /// <list type="number">
    ///   <item>Önce <c>(Platform, Username)</c> birebir — büyük/küçük harf
    ///   duyarsız (COLLATE NOCASE) → IG/TikTok/FB'de handle chat'le birebir aynı.</item>
    ///   <item>Kimlik anahtarı (U7): NOCASE yalnız ASCII katlar; "ŞEYMA" ile "şeyma"yı
    ///   anahtar eşler.</item>
    ///   <item>IG/TikTok/FB: eski "@ad" yazımı (<see cref="CustomerIdentity.AlternateAtSpellingOf"/>).</item>
    ///   <item>YouTube özel: chat satırının Username'i channelId (UCxxx), form ise
    ///   @handle verir → doğrudan tutmaz. Bu satırların <c>DisplayName</c>'i @handle
    ///   tuttuğu için handle'ı DisplayName ile eşleştirip channelId satırını buluruz
    ///   (Username=channelId korunur, gelecekteki chat de eşleşmeye devam eder).</item>
    /// </list>
    /// Eşleşme yoksa null döner → çağıran yeni satır açar (regresyon yok). Çağıranın
    /// yazma işleminin içinde koşar (<paramref name="tx"/>).
    /// </summary>
    private static Row? FindExistingForIntake(
        System.Data.IDbConnection conn, System.Data.IDbTransaction tx, string platform, string handle)
    {
        // 1) (Platform, Username) birebir — harf duyarsız.
        var exact = conn.QueryFirstOrDefault<Row>(
            "SELECT * FROM Customer WHERE Platform=@platform AND Username=@handle COLLATE NOCASE",
            new { platform, handle }, tx);
        if (exact is not null) return exact;

        // 2) Kimlik anahtarı: NOCASE yalnız ASCII katlar ("ŞEYMA" ≠ "şeyma").
        var byKey = FindByIdentity(conn, tx, platform, handle);
        if (byKey is not null) return byKey;

        // 2b) Eski "@ad" yazımı (Instagram API yolu 2026-08-05 → 2026-10 sürümü): o dönemde yalnız
        // sohbetten gelmiş müşterinin formu ayrı satır açmaz, sohbet satırına bağlanır.
        if (CustomerIdentity.AlternateAtSpellingOf(platform, handle) is { } alt)
        {
            var legacy = conn.QueryFirstOrDefault<Row>(
                "SELECT * FROM Customer WHERE Platform=@platform AND Username=@alt COLLATE NOCASE",
                new { platform, alt }, tx)
                ?? FindByIdentity(conn, tx, platform, alt);
            if (legacy is not null) return legacy;
        }

        // 3) YouTube: chat satırı channelId ile; @handle DisplayName'de saklı.
        if (string.Equals(platform, "youtube", StringComparison.OrdinalIgnoreCase))
        {
            return conn.QueryFirstOrDefault<Row>(
                @"SELECT * FROM Customer
                  WHERE Platform='youtube'
                    AND LTRIM(DisplayName, '@') = @handle COLLATE NOCASE
                  LIMIT 1",
                new { handle }, tx);
        }

        return null;
    }

    /// <summary>
    /// KVKK silme talebi: yayıncının kendi bilgisayarındaki kişisel alanları
    /// kalıcı olarak boşaltır. Sunucudaki <c>ShopperPurgeService</c>'in üçüncü
    /// katmanı — tetikleyici <c>CustomerChangesPullService</c>'in akışından gelen
    /// <c>PurgedAt</c> işareti.
    ///
    /// <para><b>Satır silinmiyor, boşaltılıyor.</b> Sunucudaki desenin aynısı:
    /// <c>Label</c> ve <c>Order</c> satırları <c>Customer.Id</c>'ye bağlı; satır
    /// gidince mali geçmiş sahipsiz kalır ve ciro raporları sessizce bozulur.</para>
    ///
    /// <para><b>Kalanlar ve gerekçesi:</b> <c>Platform</c>/<c>Username</c> kimlik
    /// anahtarı — silinirse aynı kişi yayında tek bir yorum yazdığı anda chat
    /// akışı satırı bulamaz ve TEMİZ bir kopyasını yeniden açar; kalınca mevcut
    /// boş satırla eşleşir, yalnız <c>LastSeenAt</c> ilerler.
    /// <c>TotalAmount</c>/<c>TotalLabelsPrinted</c> mali kayıt.
    /// <c>IsBlacklisted</c> sahtekârlık koruması (sunucuda ödeme hash'lerinin
    /// kalmasıyla aynı gerekçe) — temizlenseydi silme talebi kara listeden
    /// çıkmanın yolu olurdu. <c>Notes</c> yayıncının kendi yazdığı işletme
    /// notu; serbest metin olduğu için kişisel veri içerebilir ama silinmesi
    /// operatörün kendi kaydını yok etmek olur — bilerek dokunulmuyor.</para>
    ///
    /// <para><c>LastSeenAt</c>'e DOKUNULMUYOR: iş zamanıdır ("en son görülme"),
    /// silme bir görülme değildir. Gönderime düşme ona bağlı değil (imleç
    /// <c>SyncSeq</c> — N03-g); yerelde silinmiş satır zaten gönderilmez (C6).</para>
    ///
    /// <para><b>R10-D02 (2026-09-15):</b> boşaltma tek başına kalıcı bariyer
    /// değildi — silmeden önce çekilmiş ama sonra uygulanan bir form cevabı
    /// (<see cref="UpsertPersonFromIntake"/>) ya da
    /// <see cref="BackfillFullNameForIdentities"/> alanları geri dolduruyordu
    /// ve ingest imleci tombstone'un ötesinde olduğu için scrub bir daha
    /// koşmuyordu. Artık karar <c>PurgedAt</c> damgasıyla satırda yaşar ve
    /// intake/backfill yazıları <c>AND PurgedAt IS NULL</c> ile kapılıdır.
    /// <c>COALESCE</c>: tekrarlanan scrub (ör. eski yedek geri yüklenip
    /// tombstone yeniden okunduğunda) İLK silme tarihini korur.</para>
    /// </summary>
    /// <returns>Güncellenen satır sayısı; bilinmeyen id'de 0.</returns>
    public int ScrubPersonalData(string customerId)
    {
        using var conn = _factory.Open();
        return conn.Execute(
            "UPDATE Customer SET " + ScrubAssignments + @",
                  PurgedAt        = COALESCE(PurgedAt, @now)
              WHERE Id = " + CustomerIdSql.Resolve("@id"),
            new { id = customerId, now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
    }

    /// <summary>
    /// R11-D01: KVKK silme kararını kimlik düzeyinde kaydeder ve varsa yerel
    /// satırı boşaltır. <see cref="ScrubPersonalData"/>'nın yerini alır —
    /// çünkü <b>silme kararının yerel satırın varlığına bağlı olmaması</b>
    /// gerekiyor.
    ///
    /// <para>Eski davranış: yerelde eşleşen satır yoksa hiçbir şey yazılmıyor,
    /// ingest imleci ilerliyordu. Karar hiçbir yerde durmadığı için sonradan
    /// inen bir intake form cevabı (ya da kişinin yayına yazdığı tek bir
    /// yorum) aynı kimliği sıfırdan, tam kişisel veriyle açıyordu; tombstone
    /// bir daha inmediği için de ihlal kalıcılaşıyordu.</para>
    ///
    /// <para>Tombstone satırı hem varken hem yokken yazılır: satır varsa bile
    /// yedekten geri yükleme onu geri götürebilir, karar ise kimlik
    /// tablosunda kalır. <c>MIN</c>: tekrarlanan bildirim İLK silme tarihini
    /// korur (<see cref="ScrubPersonalData"/>'daki <c>COALESCE</c> ile aynı
    /// gerekçe — tarih adli kayıt).</para>
    ///
    /// <para>Boşaltma <c>Id</c> ile değil <c>(Platform, Username)</c> ile
    /// yapılıyor: aynı kimlikten birden fazla satır kalmışsa (eski
    /// birleştirmelerden) hepsi kapsanır. Harf duyarsız: NOCASE (ASCII) +
    /// kimlik anahtarı (U16 — ASCII dışı harf farkı); mezar taşı da anahtarı
    /// taşır.</para>
    ///
    /// <para>Bölüm C kural 2 + 8: akıştan inen silme kilit altında
    /// (<see cref="SyncApplyScope"/>) yazılır — düzenleme değildir.</para>
    ///
    /// <para><b>Etiket metni (spec 2026-10-13 §9 "Ayar açıkken yerelde", W2-02):</b>
    /// <c>SalesSyncState.ScrubOrderText = 1</c> iken (sunucunun
    /// <c>SalesSync:ScrubOrderTextOnPurge</c> ayarının yerel kopyası) aynı işlemde
    /// kimliğin bütün yerel etiketlerinde — bu satırlara bağlı (<c>CustomerId</c>),
    /// kendi ve başka bilgisayardan inmiş, her oturumda — takma ad ve yorum
    /// boşaltılır (<see cref="ScrubPurgedLabelTextSql"/>). Ayar işlem içinde,
    /// yazının <c>WHERE</c>'inde okunur. Yerel varsayılan 0 (sunucudan ilk
    /// <c>sales/state</c> gelene kadar etiketlere dokunulmaz); sunucunun
    /// varsayılanı açık (sahip kararı 8, 2026-10-23).</para>
    ///
    /// <para><b>Bekleyen kopyalar (göç 055, yazım düzeltmesi spec 2026-12-22 §9 son
    /// paragraf):</b> silinen asıl kaydın Id'si verilirse, yerelde ona bekleyen
    /// yönlendirmesi olan satırlar (farklı anahtarlı kopya; ayrıca yerel adı emekliye
    /// ayrılmış her bekleyen kopya, bütün dal düzeltmesi madde 30: ad/anahtar eşlemesi
    /// onları bulmaz) aynı kuralla boşaltılır — kişisel alanlar ve ayar açıkken etiket
    /// metni. Zincir <c>CustomerRedirect</c>'ten ve bekleyen tablodan okunur. Farklı
    /// anahtarlı kopyanın yazımına mezar taşı YAZILMAZ: o yazım başka bir gerçek hesabın
    /// adı olabilir (spec §11, S5); karar kimliğe değil o satıra uygulanır. YouTube
    /// tanıtıcı köprüsü (R12-D01) aynı kimlikli emekli kopyayı özgün adıyla okur.</para>
    /// </summary>
    /// <returns>Boşaltılan yerel satır sayısı; satır yoksa 0 — karar yine de yazılmıştır.</returns>
    public int RecordPurge(string platform, string username, long purgedAtUnix)
        => RecordPurge(platform, username, purgedAtUnix, out _);

    /// <inheritdoc cref="RecordPurge(string, string, long)"/>
    /// <param name="changed">Karar bu çağrıyla YENİ bir şey yaptı: yeni mezar taşı (kimlik ya da
    /// YouTube alias'ı) yazıldı ya da henüz silinmemiş (<c>PurgedAt</c> boş) bir satır boşaltıldı.
    /// Zaten uygulanmış silmenin tekrarı (akış CursorReset'le yeniden oynatıldı) false — akış
    /// servisinin "KVKK silme" günlüğü yinelenmez (C7 incelemesi M-4).</param>
    public int RecordPurge(string platform, string username, long purgedAtUnix, out bool changed)
        => RecordPurge(platform, username, purgedAtUnix, out changed, out _);

    /// <inheritdoc cref="RecordPurge(string, string, long, out bool)"/>
    /// <param name="labelTextsScrubbed">Metni bu çağrıyla boşaltılan etiket sayısı (ayar kapalıyken ve
    /// tekrarda 0). Sıfırdan büyükse <paramref name="changed"/> da true.</param>
    /// <param name="customerId">Silinen asıl kaydın sunucu Id'si (akışın silme öğesi); verilirse bekleyen
    /// kopyaları da boşaltılır (göç 055). Null: yalnız ad/anahtar eşlemesi.</param>
    public int RecordPurge(string platform, string username, long purgedAtUnix, out bool changed, out int labelTextsScrubbed,
        string? customerId = null)
    {
        // Akıştan inen KVKK kararı bir DÜZENLEME değildir (kural 2): kilit altında
        // yazılır — boşaltılan birimler "şimdi" damgalanmaz, SyncSeq ilerlemez (sunucu
        // satırı zaten silinmiş; geri göndermek boşuna tur).
        using var scope = SyncApplyScope.Begin(_factory);
        var conn = scope.Connection;
        var tx = scope.Transaction;

        var newTombstones = UpsertTombstone(conn, tx, platform, username, purgedAtUnix) ? 1 : 0;

        // R12-D01: YouTube'da kararın kapsamı, uygulamanın eşleştirmede
        // GÜVENDİĞİ bağın tamamı olmalı. Boşaltma DisplayName'i de siliyor;
        // onunla birlikte <see cref="FindExistingForIntake"/>'in handle
        // köprüsü de kopuyor. Silmeden ÖNCE kabul edilmiş ama SONRA uygulanan
        // handle-only bir form artık kanal satırını bulamayıp handle adına
        // YENİ satır açıyordu ve tombstone yalnız channelId'yi tanıdığı için
        // o satır temizlenmiyordu. Alias, köprü kopmadan ÖNCE okunur ve aynı
        // kararın ikinci kimliği olarak yazılır.
        //
        // Kapsam bilerek dar: yalnız handle-only girdi. Kanonik kanal kimliği
        // çözülebiliyorsa satır kendi Username'iyle açılır ve bu tombstone'a
        // takılmaz — yani handle'ı ileride alan BAŞKA biri kaydolabilir.
        // '[Silindi]' ve alias == Username elenir: tekrarlanan silme, kararı
        // boşaltma etiketine ya da kendi kimliğine genişletmesin.
        //
        // Emekli kopya (göç 055, bütün dal düzeltmesi madde 30; W7D inceleme K1):
        // bekleyen yönlendirmeli kopyanın yerel adı "<ad>#<Id>" olur
        // (CustomerIdentity.RetiredUsernameOf). Aynı kimlikli kopya (ör. iki
        // bilgisayarda açılmış aynı kanal; yönlendirmesi asıl kaydın silme
        // öğesinden önce indi) silinen kimliğin kendisidir: köprüsü özgün adıyla
        // okunur. Yalnız özgün adı silinen adla aynı olan emekli satır girer;
        // farklı anahtarlı kopyanın (başka yazım) adı ve köprüsü kararın kapsamı
        // değildir. YouTube adı (kanal kimliği 24, tanıtıcı en çok 30 karakter)
        // emeklilikte kırpılmaz: özgün ad birebir geri bulunur.
        if (string.Equals(platform, "youtube", StringComparison.OrdinalIgnoreCase))
        {
            var aliases = conn.Query<string>(
                @"SELECT DISTINCT LTRIM(TRIM(DisplayName), '@') AS Alias
                  FROM Customer
                  WHERE Platform = @platform
                    AND (Username = @username COLLATE NOCASE
                         OR Username = (@username || @retiredSeparator || Id) COLLATE NOCASE)
                    AND DisplayName IS NOT NULL
                    AND TRIM(DisplayName) <> '[Silindi]'
                    AND LENGTH(LTRIM(TRIM(DisplayName), '@')) > 0
                    AND LTRIM(TRIM(DisplayName), '@') <> @username COLLATE NOCASE",
                new { platform, username, retiredSeparator = CustomerIdentity.RetiredSeparator.ToString() }, tx);

            foreach (var alias in aliases)
                newTombstones += UpsertTombstone(conn, tx, platform, alias, purgedAtUnix) ? 1 : 0;
        }

        // IG/TikTok/FB: "ad" ile "@ad" aynı hesap ('@' adın parçası değil; 2026-08-05 → 2026-10
        // Instagram adı "@ad" yazıldı, aynı kişinin iki satırı olabilir). Karar iki yazımı da kapsar:
        // öbür yazımın mezar taşı, sonradan o yazımla açılan satırı da boşaltır (ScrubIfTombstonedSql).
        var spellings = new List<string> { username };
        if (CustomerIdentity.AlternateAtSpellingOf(platform, username) is { } alt)
        {
            spellings.Add(alt);
            newTombstones += UpsertTombstone(conn, tx, platform, alt, purgedAtUnix) ? 1 : 0;
        }

        // Harf duyarsız: NOCASE (ASCII) + kimlik anahtarı (ASCII dışı harf farkı).
        int newlyScrubbed = 0, scrubbed = 0, labels = 0;
        foreach (var spelling in spellings)
        {
            var key = CustomerIdentity.KeyOrNull(spelling);
            newlyScrubbed += conn.ExecuteScalar<int>(
                @"SELECT COUNT(*) FROM Customer
                  WHERE Platform = @platform
                    AND (Username = @spelling COLLATE NOCASE OR IdentityKey = @key)
                    AND PurgedAt IS NULL",
                new { platform, spelling, key }, tx);
            scrubbed += conn.Execute(
                "UPDATE Customer SET " + ScrubAssignments + @",
                      PurgedAt        = COALESCE(PurgedAt, @purgedAtUnix)
                  WHERE Platform = @platform
                    AND (Username = @spelling COLLATE NOCASE OR IdentityKey = @key)",
                new { platform, spelling, purgedAtUnix, key }, tx);
            var match = new { platform, spelling, key };
            labels += conn.Execute(ScrubPurgedLabelTextSql, match, tx);
            conn.Execute(ScrubPurgedAttemptTextSql, match, tx);
        }

        // Göç 055: bekleyen kopyalar Id kümesiyle. Yukarıda zaten boşalan satır (aynı anahtarlı kopya) yeniden sayılmaz.
        if (customerId is not null)
        {
            var (copyScrubbed, copyLabels) = ScrubPendingCopiesOf(conn, tx, customerId, purgedAtUnix);
            newlyScrubbed += copyScrubbed;
            scrubbed += copyScrubbed;
            labels += copyLabels;
        }

        scope.Commit();
        labelTextsScrubbed = labels;
        changed = newTombstones > 0 || newlyScrubbed > 0 || labels > 0;
        return scrubbed;
    }

    /// <summary>
    /// W2-02 (spec 2026-10-13 §9 "Ayar açıkken yerelde"): silinen kimliğin satırlarına bağlı bütün etiketlerde
    /// takma ad ve yorum boşaltılır — sunucunun <c>OrderTextScrub</c>'ıyla aynı değerler (<c>DisplayName = NULL</c>,
    /// <c>MessageText = ''</c>). Satır, CustomerId, kullanıcı adı, kod ve fiyat mali kayıt olarak kalır.
    ///
    /// <para><b>Ayar yazının <c>WHERE</c>'inde:</b> <c>SalesSyncState.ScrubOrderText</c> silmenin işleminde okunur
    /// (BEGIN IMMEDIATE — okuma ile yazma arasına başka yazıcı giremez). 0 iken (yerel varsayılan) hiçbir satır
    /// eşleşmez: etiketlere dokunulmaz.</para>
    ///
    /// <para><b>Kilit altında, gönderilmez:</b> <see cref="RecordPurge(string, string, long, out bool, out int, string)"/>'un
    /// <see cref="SyncApplyScope"/>'unda koşar — devredilmiş (<c>Authority = 'server'</c>) oturumun etiketinde
    /// <c>TR_Label_ServerAuthority_U</c> ABORT etmez. <c>DisplayName</c> ve <c>MessageText</c> kuyruğa alma
    /// tetikleyicisinin listesinde değil; <c>SyncedAt</c>, <c>StockSyncedAt</c>, <c>Revision</c> ve
    /// <c>ServerVersion</c> değişmez: boşaltma hiçbir yere gönderilmez, sunucu kendisi boşaltır.</para>
    ///
    /// <para>Zaten boş satır yeniden yazılmaz: tekrarlanan silme hiçbir şey değiştirmez ve sayılmaz.
    /// Parametreler <c>@platform</c>, <c>@spelling</c>, <c>@key</c> — müşteri boşaltmasının eşlemesiyle aynı.</para>
    /// </summary>
    private const string PurgedLabelFilter = @"
        EXISTS (SELECT 1 FROM SalesSyncState WHERE Id = 1 AND ScrubOrderText = 1)
        AND CustomerId IN (SELECT c.Id FROM Customer c
                           WHERE c.Platform = @platform
                             AND (c.Username = @spelling COLLATE NOCASE OR c.IdentityKey = @key))";

    private const string ScrubPurgedLabelTextSql = @"
        UPDATE Label SET DisplayName = NULL, MessageText = ''
         WHERE " + PurgedLabelFilter + @" AND (DisplayName IS NOT NULL OR MessageText <> '')";

    // Aynı işlemde belirsiz gönderimdeki metni de sil. İşlem kimliği, taban ve
    // karar birimleri değişmez. Sayaca yalnız Label satırları girer.
    private const string ScrubPurgedAttemptTextSql = $"""
        UPDATE Settings SET Value = json_set(Value, '$.DisplayName', NULL, '$.MessageText', '')
         WHERE Key IN (SELECT 'push-attempt:' || Id FROM Label WHERE {PurgedLabelFilter})
           AND (json_extract(Value, '$.DisplayName') IS NOT NULL OR json_extract(Value, '$.MessageText') <> '')
        """;

    /// <summary>Göç 055: <see cref="PurgedLabelFilter"/>'ın bekleyen kopya eşi — silinen asıl kaydın bekleyen kopyalarına
    /// (<c>@copies</c>, Id kümesi) bağlı etiketler. Ayar ve boşaltılan değerler aynı.</summary>
    private const string PurgedCopyLabelFilter = @"
        EXISTS (SELECT 1 FROM SalesSyncState WHERE Id = 1 AND ScrubOrderText = 1)
        AND CustomerId IN @copies";

    private const string ScrubPurgedCopyLabelTextSql = @"
        UPDATE Label SET DisplayName = NULL, MessageText = ''
         WHERE " + PurgedCopyLabelFilter + @" AND (DisplayName IS NOT NULL OR MessageText <> '')";

    private const string ScrubPurgedCopyAttemptTextSql = $"""
        UPDATE Settings SET Value = json_set(Value, '$.DisplayName', NULL, '$.MessageText', '')
         WHERE Key IN (SELECT 'push-attempt:' || Id FROM Label WHERE {PurgedCopyLabelFilter})
           AND (json_extract(Value, '$.DisplayName') IS NOT NULL OR json_extract(Value, '$.MessageText') <> '')
        """;

    /// <summary>
    /// Silinen kişinin Id ile bilinen satırlarının (<paramref name="copies"/>) etiket metni ve belirsiz gönderim metni, silme
    /// kararının kuralıyla (<see cref="PurgedCopyLabelFilter"/>: yalnız <c>ScrubOrderText = 1</c> iken). Çağıranın kilitli
    /// (<see cref="SyncApplyScope"/>) işleminde: <see cref="RecordPurge(string, string, long, out bool, out int, string)"/>'ün
    /// bekleyen kopyaları ve senkron deposunun silinmiş asıl kayda taşıdığı kopya (T19W inceleme K1: kopya kararın inişinde ona
    /// bağlı değildi — satış akışı var olan etiketin metnini yazmadığı için taşımada boşalmasa hiç boşalmazdı).
    /// </summary>
    /// <returns>Metni boşaltılan etiket sayısı.</returns>
    internal static int ScrubPurgedCopyLabelText(IDbConnection conn, IDbTransaction tx, IReadOnlyCollection<string> copies)
    {
        var labels = conn.Execute(ScrubPurgedCopyLabelTextSql, new { copies }, tx);
        conn.Execute(ScrubPurgedCopyAttemptTextSql, new { copies }, tx);
        return labels;
    }

    /// <summary>
    /// Göç 055: silinen asıl kaydın (<paramref name="canonicalId"/>) bekleyen kopyalarını (<see cref="PendingCopiesOf"/>) silme
    /// kararının kuralıyla boşaltır: kişisel alanlar (<see cref="ScrubAssignments"/>, <c>PurgedAt</c> ilk tarih korunur) ve ayar
    /// açıkken etiket metni (<see cref="ScrubPurgedCopyLabelText"/>). Kopyanın yazımına mezar taşı yazılmaz. Çağıranın kilitli
    /// (<see cref="SyncApplyScope"/>) işleminde: <see cref="RecordPurge(string, string, long, out bool, out int, string)"/> ve
    /// senkron deposunun, silme kararı daha önce inmiş (yerelde açılmamış) asıl kayda bağladığı kopya (bütün dal düzeltmesi
    /// madde 31).
    /// </summary>
    /// <returns>Bu çağrıyla boşalan satır sayısı (zaten silinmiş kopya sayılmaz) ve metni boşalan etiket sayısı.</returns>
    internal static (int Rows, int Labels) ScrubPendingCopiesOf(IDbConnection conn, IDbTransaction tx, string canonicalId,
        long purgedAtUnix)
    {
        var copies = PendingCopiesOf(conn, tx, canonicalId);
        if (copies.Count == 0) return (0, 0);
        var rows = conn.Execute(
            "UPDATE Customer SET " + ScrubAssignments + @",
                  PurgedAt        = COALESCE(PurgedAt, @purgedAtUnix)
              WHERE Id IN @copies AND PurgedAt IS NULL",
            new { copies, purgedAtUnix }, tx);
        return (rows, ScrubPurgedCopyLabelText(conn, tx, copies));
    }

    /// <summary>
    /// Göç 055: bekleyen yönlendirmesi <paramref name="canonicalId"/>'ye varan yerel satırlar. Her adım önce
    /// <c>CustomerRedirect</c>'ten (U12) çözülür; çözülen Id yerelde kendisi de bekleyen bir kaynaksa onun hedefinden sürer
    /// (T → R beklerken R de S'yi bekliyorsa T, S'nin kopyasıdır).
    /// <para><b>Tablo taranmaz (W7I inceleme K1):</b> asıl kayıttan geriye yürünür. Bir satır, hedefi ileri çözümle asıl kayda ya da
    /// bulunmuş bir kopyaya çözülüyorsa kopyadır; yürüyüş yeni kopya kalmayınca biter (döngü ve sonu asıl kayda varmayan zincir
    /// kendiliğinden dışarıda kalır). Her adımın adayları dizinle okunur (<see cref="CustomerIdSql.PendingResolvingTo"/>), kesin
    /// eşleşmeyi ileri çözüm süzer: küme eski tam taramayla (her satırdan ileri yürüyüş) aynıdır, iş yalnız kopyalar ve adaylar
    /// kadardır. Silme öğesi başına koşar; bekleyen tablo lisansa katılan bilgisayarın ilk tam gönderiminde binlerce satıra
    /// büyüyebilir.</para>
    /// </summary>
    private static List<string> PendingCopiesOf(IDbConnection conn, IDbTransaction tx, string canonicalId)
    {
        string Resolve(string id)
            => conn.ExecuteScalar<string>($"SELECT {CustomerIdSql.Resolve("@id")}", new { id }, tx) ?? id;
        var canonical = Resolve(canonicalId);
        var copies = new List<string>();
        var found = new HashSet<string>(StringComparer.Ordinal);
        var walked = new HashSet<string>(StringComparer.Ordinal) { canonical };
        var frontier = new Queue<string>();
        frontier.Enqueue(canonical);
        while (frontier.TryDequeue(out var at))
        {
            foreach (var (fromId, toId) in conn.Query<(string FromId, string ToId)>(
                         CustomerIdSql.PendingResolvingTo("@id"), new { id = at }, tx).ToList())
            {
                if (found.Contains(fromId) || !string.Equals(Resolve(toId), at, StringComparison.Ordinal)) continue;
                found.Add(fromId);
                copies.Add(fromId);
                if (walked.Add(fromId)) frontier.Enqueue(fromId);
            }
        }
        return copies;
    }

    /// <summary>Mezar taşını yazar (ilk tarih korunur); kimlik için ilk karar mıydı.</summary>
    private static bool UpsertTombstone(System.Data.IDbConnection conn, System.Data.IDbTransaction tx,
        string platform, string username, long purgedAtUnix)
    {
        // Birincil anahtarla aynı karşılaştırma: Platform birebir, Username NOCASE (kolon harmanı).
        var existed = conn.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM CustomerPurgeTombstone WHERE Platform = @platform AND Username = @username",
            new { platform, username }, tx) > 0;
        conn.Execute(TombstoneUpsertSql,
            new { platform, username, purgedAtUnix, key = CustomerIdentity.KeyOrNull(username) }, tx);
        return !existed;
    }

    /// <summary>Phase 4g: WhatsApp E.164 telefonu güncelle. Geçersiz id no-op.
    ///
    /// <para>N03 (2026-09-10 denetimi): <c>LastSeenAt</c> de ilerletilir — iş zamanı
    /// ("en son görülme"). Sunucuya gidiş artık ona bağlı DEĞİL (N03-g): gönderim imleci
    /// <c>SyncSeq</c>'tir; telefon değişince göç 036/045 tetikleyicileri SyncSeq'i ilerletir ve
    /// <c>PhoneChangedAt</c>'i damgalar (C6, <c>CustomerSyncRepository.GetForPush</c>).</para>
    ///
    /// <para><b>R12-D02 (2026-09-16 denetimi):</b> <c>AND PurgedAt IS NULL</c>
    /// — elle telefon girişi de silme kapısına tabi. Telefon çekmecesi
    /// açıldıktan SONRA inen bir tombstone'un ardından basılan Kaydet,
    /// boşaltılmış satıra numarayı geri yazıyordu; sonraki boş ingest de onu
    /// temizlemiyordu (kararın kendisi <c>PurgedAt</c> ile satırda duruyor,
    /// tombstone bir daha inmiyor). Kapıyı burada tutmak, "if purged" diye
    /// önden okuyup dallanmaktan üstün: okuma ile yazma arasındaki pencerede
    /// inen bir karar kaçardı — <see cref="ScrubIfTombstonedSql"/> ile aynı
    /// gerekçe.</para></summary>
    /// <returns>Güncellenen satır sayısı; bilinmeyen ya da silinmiş id'de 0.
    /// Çağıran 0'ı "kaydedildi" diye göstermemeli.</returns>
    public int UpdatePhone(string customerId, string e164Phone)
    {
        using var conn = _factory.Open();
        return conn.Execute(
            @"UPDATE Customer SET Phone=@phone, LastSeenAt=MAX(LastSeenAt+1, @now)
              WHERE Id = " + CustomerIdSql.Resolve("@id") + @" AND PurgedAt IS NULL",
            new
            {
                phone = e164Phone,
                id = customerId,
                now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
    }
}
