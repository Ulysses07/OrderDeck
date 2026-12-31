using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using OrderDeck.Core.Customers;

namespace OrderDeck.Core.Storage.Repositories;

/// <summary>Gönderimin gördüğü müşteri satırı.</summary>
public sealed record CustomerSyncRow(
    string Id, string Platform, string Username, long LastSeenAt, long SyncSeq, CustomerSyncState Fields);

/// <summary>Değişiklik akışından gelen asıl kayıt (kopya satırları ve geçici olmayan silmeler
/// akış servisinde ayrı yoldan işlenir). <c>Fields</c> sunucu birimleri: damgalar unix ms,
/// BlacklistedAt unix s. Geçiciyse (<c>CreatedByShopper</c>) <c>Fields</c> Shopper'ın beyanıdır.</summary>
public sealed record ServerCustomer(
    string Id, string Platform, string Username, bool CreatedByShopper, CustomerSyncState Fields);

public enum FeedApplyResult
{
    /// <summary>Yapılacak bir şey yok: kopya yerelde yok, ya da hedef henüz yerelde değil — yönlendirme bekletildi
    /// (göç 055), hedef açılınca uygulanır.</summary>
    Ignored,
    Inserted,
    Updated,
    Unchanged,
    /// <summary>Yerel kopya(lar) asıl kayda taşındı.</summary>
    Rekeyed,
    /// <summary>KVKK silmesi uygulandı (akış servisi sayar).</summary>
    Purged,
    /// <summary>Geçici sunucu satırı: yerelde açılmadı, hiçbir şey yazılmadı (kural 7).</summary>
    SkippedProvisional,
    /// <summary>Geçici Id'li miras satırı yeni yerel Id'ye dönüştürüldü (U9).</summary>
    Converted,
    /// <summary>Yerel kopya gönderilmemiş ya da ödeme akışında — gönderimi yönlendirmeyi
    /// döndürecek (U5, U13). Hedef yerelde silinmişse kopya aynı işlemde boşalır ve gönderilmez (W8D madde 32); ödeme akışında
    /// değilse aynı işlemde taşınır ve sonuç <see cref="Rekeyed"/> olur (W9D madde 19).</summary>
    Deferred,
    /// <summary>Yerel kimlik sahibi gönderilmemiş — akış bu öğede durur, gönderim koşar (U5).</summary>
    Stalled,
    /// <summary>Taşınacak/dönüştürülecek müşteri ödeme akışında — akış bu öğede kalır,
    /// sonraki turda yeniden (U13).</summary>
    Busy,
    /// <summary>Beş turda uygulanamayan öğe atlandı (U10; akış servisi verir).</summary>
    Skipped,
}

/// <summary><see cref="CustomerSyncRepository.EnsureSalesDraft"/>'ın sonucu.</summary>
internal enum SalesDraftOutcome
{
    /// <summary>Müşteri (yönlendirmeden çözülerek) yerelde var.</summary>
    Exists,
    /// <summary>Taslak eklendi.</summary>
    Inserted,
    /// <summary>Aynı kimlik başka Id'de: hiçbir şey yazılmadı.</summary>
    PendingCustomer,
}

public enum RekeyResult
{
    SourceMissing,
    /// <summary>Hedef yerelde yok (ya da yerelde kopyanın kendisine çözülüyor): taşınmadı. Hedef yoksa yönlendirme bekletildi ve
    /// kopyanın yerel kimliği emekliye ayrıldı (göç 055, bütün dal düzeltmesi madde 73); asıl kayıt yerelde açılınca kopya bekleyen
    /// satırıyla taşınır.</summary>
    TargetMissing,
    Rekeyed,
    /// <summary>Kaynak ya da hedef ödeme akışında (U13): taşınmadı, kaynak aynı işlemde yeniden
    /// gönderime kondu — sonraki gönderimin yanıtı yönlendirmeyi yeniden getirir (S7). Hedef yerelde
    /// silinmişse kopya aynı işlemde boşalır ve gönderilmez (W8D madde 32). Silinmiş kopyayı yanıt taşıyamaz: taşımayı yerel bakım
    /// yapar (<see cref="CustomerSyncRepository.ApplyStrandedPending"/>; kira o an sürüyorsa hedef sonraki turlarda yalnız kendisi
    /// için yeniden denenir, W9D madde 19). Kalan takılma: bakım bu süreçte bittikten sonra bağlanan kopyanın birleşmesi bir sonraki
    /// süreç açılışına kalır (kopya boş ve gönderilmez).</summary>
    Busy,
    /// <summary>Kaynak, gönderilen partinin okunmasından SONRA değişti (M-7): taşınmadı. Zaten
    /// gönderim imlecinin üstünde — sonraki gönderim yeni hâlini götürür, sunucu yönlendirmeyi
    /// yeniden söyler. Hedef yerelde olsun olmasın yönlendirme bekletildi ve kopyanın yerel kimliği
    /// emekliye ayrıldı (göç 055, madde 73; W7I inceleme S1); hedef yerelde kopyanın kendisine
    /// çözülüyorsa yazım yok. Hedef yerelde silinmişse kopya aynı işlemde boşalır ve gönderilmez (W8D madde 32); ödeme akışında
    /// değilse aynı işlemde taşınır ve sonuç <see cref="Rekeyed"/> olur (W9D madde 19).</summary>
    Deferred,
}

/// <summary><see cref="CustomerSyncRepository.ApplyStrandedPending"/>'ın sonucu (göç 055; bütün dal düzeltmesi W8D madde 31, W9D madde
/// 19–21).</summary>
/// <param name="Moved">Taşınan kopya sayısı.</param>
/// <param name="CopiesScrubbed">Silinmiş hedefin silinmemiş kopyası: tutma kararından önce silme kuralıyla boşalan (W9D madde 20) ya
/// da taşınırken kişisel verisi düşen (W8D madde 34) kopya sayısı.</param>
/// <param name="LabelTextsScrubbed">Aynı boşaltmalarda metni boşalan etiket sayısı (ayar kapalıyken 0).</param>
/// <param name="HeldBusy">Kaynağı ödeme akışında (U13) kaldığı için tutulan hedefler, güncel Id'leriyle: çağıran sonraki turlarda
/// yalnız onları yeniden dener (W9D madde 19).</param>
/// <param name="Skipped">Uygulaması fırlatıp geri alınan ve atlanan hedef sayısı (W9D madde 21).</param>
/// <param name="FirstError">Atlanan hedeflerin ilk hatası; atlanan yoksa null. Çağıran türünü her atlama uyarısına, yığın izini atlama
/// serisinin ilk uyarısına yazar (W10D madde 8).</param>
public sealed record StrandedPendingResult(
    int Moved, int CopiesScrubbed, int LabelTextsScrubbed, IReadOnlyList<string> HeldBusy, int Skipped, Exception? FirstError);

/// <summary>
/// Çoklu bilgisayar senkronunun müşteri tarafı (Bölüm C). CustomerRepository ekran ve
/// iş akışlarının; bu sınıf yalnız senkronun ihtiyaçları: tam satır okuma, sunucu
/// satırını uygulama, Id taşıma, miras satırı dönüştürme. Her yazım
/// <see cref="SyncApplyScope"/> altındadır: sunucudan inen veri ve taşıma düzenleme
/// DEĞİLDİR — damga basılmaz, SyncSeq yankı üretmez (bkz. göç 045). Taşıma ve
/// dönüştürmede asıl kaydın SyncSeq'i AÇIKÇA ilerletilir (<see cref="CustomerSyncSeq.Bump"/>)
/// ve <c>CustomerRedirect</c> aynı işlemde yazılır (U12). Her işlem <see cref="CustomerBusySet"/>
/// kilidi altında koşar; Id değiştiren yollar ödeme akışındaki müşteriye dokunmaz (U13).
///
/// <para><b>Kilit sırası (U17):</b> önce <see cref="CustomerBusySet"/> kilidi, sonra
/// <see cref="SyncApplyScope"/> (SQLite yazma kilidi). Kapsam açıkken bütün okuma ve yazımlar
/// kapsamın bağlantısı ve işlemiyle; ikinci bağlantı açılmaz. Kendi bağlantısını açan bakım
/// metotları hiçbir kapsamın içinden çağrılmaz.</para>
/// </summary>
public sealed class CustomerSyncRepository
{
    /// <summary>
    /// Customer.Id'ye başvuran HER yerel tablo (göç 001–045 şemasından): Label, GiveawayParticipant
    /// (FK), Shipment, PaymentJob (FK yok). Taşıma bunların HEPSİNİ yeni Id'ye geçirir
    /// (<see cref="MoveReferences"/> bu listeyle koşar). Şema koruma testi göç edilmiş şemadaki
    /// Customer FK'larını ve CustomerId kolonlarını bu listeyle karşılaştırır: yeni bir tablo eklenip
    /// buraya yazılmazsa test düşer — yazılmasaydı satırları silinen Id'de öksüz kalırdı.
    /// <c>CustomerPendingRedirect</c> (göç 055) bilerek dışarıda: kaynağı başvuru değil bekleyen kararın
    /// kendisidir, taşınmaz; kaynak taşınınca satırı <see cref="RekeyCore"/> siler.
    /// </summary>
    public static IReadOnlyList<string> CustomerReferenceTables { get; } =
        ["Label", "GiveawayParticipant", "Shipment", "PaymentJob"];

    private readonly IDbConnectionFactory _factory;
    private readonly CustomerBusySet? _busy;

    /// <param name="busy">Ödeme akışındaki müşteriler (U13). DI tekil örneği verir;
    /// null yalnız testlerde (hiçbir müşteri meşgul sayılmaz).</param>
    public CustomerSyncRepository(IDbConnectionFactory factory, CustomerBusySet? busy = null)
    {
        _factory = factory;
        _busy = busy;
    }

    /// <summary>Senkron okumasının kolonları. Fatura bloğunun dokuzu (göç 056) da burada: yeniden anahtarlama
    /// (<see cref="RekeyCore"/>) ve kopyadan taşınan küme (<see cref="Carried"/>) bloğu bu listeden kendiliğinden taşır.</summary>
    private const string Columns = @"
        Id, Platform, Username, FirstSeenAt, LastSeenAt, SyncSeq, PurgedAt,
        TotalLabelsPrinted, TotalAmount, AvatarUrl,
        FullName, FullNameChangedAt, DisplayName, DisplayNameChangedAt,
        GroupId, GroupIdChangedAt,
        Address, City, District, AddressChangedAt,
        RecipientPaysActive, RecipientPaysChangedAt,
        Phone, PhoneChangedAt, Email, EmailChangedAt, Tckn, TcknChangedAt,
        WhatsAppConsent, WhatsAppConsentChangedAt, SmsConsent, SmsConsentChangedAt,
        IsBlacklisted, BlacklistReason, BlacklistedAt, BlacklistChangedAt,
        Notes, NotesChangedAt,
        InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared, InvoiceAddressSameAsShipping,
        InvoiceCity, InvoiceDistrict, InvoiceAddress, InvoiceChangedAt";

    /// <summary>Gönderim partisi: <c>SyncSeq &gt; since</c>, artan (036 sözleşmesi).
    /// <para>N03-g: imleç iş zamanı (<c>LastSeenAt</c>) değil, tablo geneli kesin artan
    /// <c>SyncSeq</c> — ileri zamanlı tek satır imleci öne taşıyıp başka satırın güncellemesini
    /// kaybettiremez, saat geri alınsa da güncelleme seçilir; değer benzersiz olduğu için sayfa
    /// sınırında satır atlanmaz (F07). Numaralar ardışık değildir (göç 045'in silinmeye dayanıklı
    /// sayacı). Eski <c>CustomerRepository.GetUpdatedSince</c>'in yerine (C7 incelemesi M-9).</para>
    /// <para><b>Emekli ad tele çıkmaz</b> (göç 055, bütün dal düzeltmesi madde 30; W7D inceleme K3): bekleyen yönlendirmeli
    /// kopyanın yerel adı (<see cref="RetireIdentity"/>) yalnız yerel bir işarettir, satır özgün adıyla gider
    /// (<see cref="CustomerIdentity.UnretiredUsernameOf"/>). Sunucu var olan Id'nin adını yok sayar; Id'yi bilmeyen sunucu (lisans
    /// değişince ya da sunucu yedekten dönünce imleç baştan alınır) emekli adla yeni bir asıl kayıt açıp bütün bilgisayarlara
    /// yaymaz. Özgün ad sunucu sınırına sığmak için kırpıldıysa (95 karakterden uzun) kırpılmış önek gider.</para></summary>
    public IReadOnlyList<CustomerSyncRow> GetForPush(long sinceSeq, int max)
    {
        using var conn = _factory.Open();
        return conn.Query<Row>(
                $"SELECT {Columns} FROM Customer WHERE SyncSeq > @since ORDER BY SyncSeq ASC LIMIT @max",
                new { since = sinceSeq, max })
            .Select(r =>
            {
                r.Username = CustomerIdentity.UnretiredUsernameOf(r.Username, r.Id);
                return new CustomerSyncRow(r.Id, r.Platform, r.Username, r.LastSeenAt, r.SyncSeq, r.ToState());
            })
            .ToList();
    }

    /// <summary>
    /// Akıştaki asıl kaydı uygular.
    /// <list type="bullet">
    /// <item>Geçiciyse: <see cref="ApplyProvisional"/> (kural 7 — yerelde açılmaz).</item>
    /// <item>Yerelde aynı Id varsa: birim kuralları (<see cref="CustomerUnitMerge"/>; eşit damgada
    /// farklı değer sunucunun değeridir — U11).</item>
    /// <item>Yoksa ve yerelde aynı kimlikte (platform + <see cref="CustomerIdentity.KeyOrNull"/>)
    /// başka Id'li satır yoksa: sunucu verisiyle eklenir — boş satıra aynı kural (takma ad
    /// gerçek ad sayılmaz).</item>
    /// <item>Kimlik sahipleri varsa: biri gönderilmemişse (SyncSeq &gt; <paramref name="pushWatermark"/>)
    /// DURUR (U5); biri ödeme akışındaysa <see cref="FeedApplyResult.Busy"/> (U13). Değilse sahipler
    /// silinir, asıl kayıt sunucu verisiyle eklenir, sahiplerin taşınan kümesi (<see cref="Carried"/>)
    /// birleştirilir, referanslar taşınır, yönlendirmeler yazılır (U4, U12). Bekleyen yönlendirmeli kopya
    /// hiçbir asıl kaydın kimlik sahibi değildir (<see cref="ReadHolders"/>, bütün dal düzeltmesi madde 30).</item>
    /// <item>Eklenen asıl kaydı bekleyen yönlendirmeler (göç 055: kopyanın yönlendirmesi asıl kayıttan önce
    /// indi) aynı işlemde uygulanır (<see cref="ApplyPending"/>); kopya taşındıysa
    /// <see cref="FeedApplyResult.Rekeyed"/>.</item>
    /// </list>
    /// </summary>
    public FeedApplyResult ApplyServerCustomer(ServerCustomer c, long pushWatermark, long nowUnix)
    {
        // Geçici satır ApplyProvisional'a gider. SİLİNMİŞ geçici satırı C7 doğrudan
        // ApplyProvisional(id, claims: null) ile uygular; buraya yine de boşaltılmış alanlarla gelirse
        // WithoutShopperClaims bütünüyle boş beyanı "bilinmiyor" sayar (C3 incelemesi M-2).
        if (c.CreatedByShopper) return ApplyProvisional(c.Id, c.Fields, nowUnix);

        return Locked(isBusy =>
        {
            using var scope = SyncApplyScope.Begin(_factory);
            var conn = scope.Connection;
            var tx = scope.Transaction;

            var local = ReadById(conn, tx, c.Id);
            if (local is not null)
            {
                var state = local.ToState();
                // incomingWinsTie (C2 kalite incelemesi): eşit damgada farklı değer → sunucunun değeri;
                // sunucu ilk geleni tuttuğu için bütün bilgisayarlar ona yakınsar.
                if (!CustomerUnitMerge.Apply(state, c.Fields, incomingWinsTie: true))
                    return FeedApplyResult.Unchanged;                 // Dispose: işlem geri alınır
                WriteFields(conn, tx, c.Id, state);
                scope.Commit();
                return FeedApplyResult.Updated;
            }

            var holders = ReadHolders(conn, tx, c.Platform, c.Username, excludeId: c.Id);
            if (holders.Count == 0)
            {
                InsertFromServer(conn, tx, c, firstSeenAt: nowUnix, lastSeenAt: nowUnix);
                // Boşaltma sayıları atılır: asıl kayıt ancak eklenirken mezar taşıyla boşaldıysa (silinmiş kimlik dirilmez) bekleyen
                // kopya tutma kararından önce silme kuralıyla boşalır (W9D madde 20), taşıma da kişisel veriyi düşürür; bu yolun sayımı
                // yok (W7I inceleme S2, "gerekirse": dar durum).
                var moved = ApplyPending(conn, tx, c.Id, isBusy, pushWatermark, nowUnix, out _, out _, out _);
                scope.Commit();
                return moved > 0 ? FeedApplyResult.Rekeyed : FeedApplyResult.Inserted;
            }

            if (holders.Any(h => h.SyncSeq > pushWatermark)) return FeedApplyResult.Stalled;
            if (holders.Any(h => isBusy(h.Id))) return FeedApplyResult.Busy;

            // Sahiplerin kullanıcı adı asıl kaydınkiyle BİREBİR aynı olabilir (tekil indeks):
            // önce sahipler silinir, sonra asıl kayıt eklenir. Arada etiketler henüz var
            // olmayan Id'yi gösterir → FK denetimi işlem sonuna ertelenir (commit'te biter).
            conn.Execute("PRAGMA defer_foreign_keys = ON", transaction: tx);
            foreach (var h in holders) MoveReferences(conn, tx, h.Id, c.Id, nowUnix);
            foreach (var h in holders) conn.Execute("DELETE FROM Customer WHERE Id = @id", new { id = h.Id }, tx);
            InsertFromServer(conn, tx, c,
                firstSeenAt: holders.Min(h => h.FirstSeenAt), lastSeenAt: holders.Max(h => h.LastSeenAt));

            var target = ReadById(conn, tx, c.Id)!;                    // mezar taşı boşaltması sonrası gerçek hâl
            var merged = target.ToState();
            // Kopya→asıl: eşit damga yankıdır (incomingWinsTie YOK — sunucunun birleştirmesiyle aynı).
            foreach (var h in holders.OrderBy(h => h.SyncSeq))
                CustomerUnitMerge.Apply(merged, Carried(h));
            WriteFields(conn, tx, c.Id, merged);
            AddAggregates(conn, tx, c.Id, holders, includeSeen: false);
            BumpSyncSeq(conn, tx, c.Id);
            foreach (var h in holders) RecordRedirect(conn, tx, h.Id, c.Id, nowUnix);
            // Sahipler taşındıktan SONRA: asıl kaydı bekleyen kopyalar (hiçbiri kimlik sahibi değil, madde 30) taşınır.
            ApplyPending(conn, tx, c.Id, isBusy, pushWatermark, nowUnix, out _, out _, out _);
            scope.Commit();
            return FeedApplyResult.Rekeyed;
        });
    }

    /// <summary>
    /// Geçici (CreatedByShopper) sunucu satırı — silinmiş ya da değil (kural 7, U9). Yerelde
    /// ASLA açılmaz, hiçbir satır ona taşınmaz. Yerelde aynı Id'li satır varsa eski
    /// <c>since</c> ingest'inin miras satırıdır: tek kilitli işlemde yeni yerel Id'ye
    /// dönüştürülür, beyana eşit damgasız birimleri düşer
    /// (<see cref="CustomerSyncState.WithoutShopperClaims"/>), referansları taşınır, SyncSeq
    /// ilerler, <c>CustomerRedirect</c> yazılır. Sonraki gönderim yeni Id'yi götürür → sunucu
    /// devralır (S8). Mezar taşı ve <c>PurgedAt</c> YAZILMAZ: geçici satırın silinmesi kimliğe
    /// yayılmaz.
    /// </summary>
    /// <param name="claims">Hâlâ geçici satırın beyanı; null = bilinmiyor (silinmiş geçici satır —
    /// beyan sunucuda boşaltıldı): beyan olabilen damgasız birimlerin hepsi düşer.</param>
    public FeedApplyResult ApplyProvisional(string id, CustomerSyncState? claims, long nowUnix)
        => Locked(isBusy =>
        {
            using var scope = SyncApplyScope.Begin(_factory);
            var conn = scope.Connection;
            var tx = scope.Transaction;

            var legacy = ReadById(conn, tx, id);
            if (legacy is null) return FeedApplyResult.SkippedProvisional;   // Dispose: yazım yok
            if (isBusy(id)) return FeedApplyResult.Busy;

            var newId = Guid.NewGuid().ToString("N");
            // Id kolonu değişince etiket/çekiliş FK'si işlem içinde geçici kırılır; referanslar
            // hemen taşınır, denetim commit'te. rowid aynı kalır → arama indeksi (035, rowid'e
            // bağlı) etkilenmez; Id hiçbir tetikleyicinin UPDATE OF listesinde değil.
            conn.Execute("PRAGMA defer_foreign_keys = ON", transaction: tx);
            conn.Execute("UPDATE Customer SET Id = @newId WHERE Id = @id", new { newId, id }, tx);
            MoveReferences(conn, tx, id, newId, nowUnix);
            WriteFields(conn, tx, newId, legacy.ToState().WithoutShopperClaims(claims));
            BumpSyncSeq(conn, tx, newId);
            RecordRedirect(conn, tx, id, newId, nowUnix);
            scope.Commit();
            return FeedApplyResult.Converted;
        });

    /// <summary>
    /// Akıştaki kopya satırı <c>{Id → MergedIntoId}</c>. Hedef yönlendirme tablosundan güncel Id'ye
    /// çözülür (U12). Kopya bu işlemde taşınmıyorsa yönlendirme yerelde bekletilir (göç 055) ve satır kopya
    /// taşınana kadar kalır: asıl kaydın arada inen silme kararı kopyayı ondan bulur
    /// (<see cref="CustomerRepository.RecordPurge(string, string, long, out bool, out int, string)"/>; ad ve anahtar
    /// eşlemesi farklı anahtarlı kopyayı bulmaz). Taşıyan yol satırı siler (<see cref="RekeyCore"/>). Bekletilen kopyanın
    /// yerel kimliği aynı işlemde emekliye ayrılır; hedef, silme kararı daha önce inmiş ve yerelde açılmamış bir asıl kayıtsa
    /// ya da yerelde silinmiş bir asıl kayıtsa kopya aynı işlemde boşalır (<see cref="UpsertPending"/>, bütün dal düzeltmesi madde
    /// 30, 31; W8D madde 32).
    /// <list type="bullet">
    /// <item>Yerel kopya gönderilmemişse ertelenir (gönderimi yönlendirmeyi zaten döndürür — S7); hedef yerelde
    /// olsun olmasın bekletilir: gönderimin yanıtı hedefi bulamazsa (<see cref="RekeyResult.TargetMissing"/>)
    /// karar kaybolmasın, bulursa taşır. Hedef yerelde silinmişse kopya boşalır ve ertelemenin gerekçesi kalkar (silinmiş kopya
    /// gönderilmez, C6: yanıt gelmez): boşalan kopya aynı işlemde taşınır, ödeme akışında değilse (<see cref="FeedApplyResult.Rekeyed"/>,
    /// W9D madde 19).</item>
    /// <item>Hedef yerelde yoksa bekletilir ve akış durmaz. Asıl kayıt sunucu Id'siyle yerelde açılınca (akıştan
    /// ekleme, kimlik sahibi taşıma, silinmiş asıl kaydın açılması) bekleyen yönlendirme aynı işlemde olağan yolla
    /// uygulanır (<see cref="ApplyPending"/>); kopya o an da gönderilmemiş ya da ödeme akışındaysa satır kalır ve
    /// taşımayı gönderimin yanıtı yapar. Satış akışının taslağı gönderim filigranını bilmez: silinmemiş kopyayı
    /// yeniden gönderime koyar (yanıt taşır), silinmişi hemen taşır (<see cref="EnsureSalesDraft"/>). Kopyanın
    /// anahtarı asılınkiyle aynı da olsa farklı da (yazım düzeltmesi, "@" ikizi) yol budur: bekleyen kopya kimlik
    /// sahibi değildir (madde 30).</item>
    /// <item>Kopya yerelde yoksa ama başka bir yerel kopya onu bekliyorsa (zincir T → R, R → S; R hiç inmedi)
    /// bekleyenler yeni hedefe yönelir; o yerelde varsa hemen uygulanır, silme kararı daha önce inmiş ve yerelde
    /// açılmamışsa bekleyenler aynı işlemde boşalır (madde 31).</item>
    /// <item>Kopya ya da hedef ödeme akışındaysa kopya kararla AYNI işlemde yeniden gönderime konur ve
    /// ertelenir (U13) — akış durmaz; yönlendirme bekletilir.</item>
    /// </list>
    /// </summary>
    public FeedApplyResult ApplyFeedRedirect(string aliasId, string targetId, long pushWatermark, long nowUnix)
        => ApplyFeedRedirect(aliasId, targetId, pushWatermark, nowUnix, out _, out _);

    /// <inheritdoc cref="ApplyFeedRedirect(string, string, long, long)"/>
    /// <param name="copiesScrubbed">Kopya (ya da zinciri), silme kararı daha önce inmiş ve yerelde açılmamış bir asıl kayda
    /// bağlandıysa bu çağrıyla silme kuralıyla boşalan kopya sayısı (madde 31); tekrarda 0. Taşıma ertelenip yerelde silinmiş asıl
    /// kayda bağlanan da (W8D madde 32), yerelde silinmiş asıl kayda taşınan silinmemiş kopya da (kişisel verisi düşer, W8D madde
    /// 34). Bütün dal düzeltmesi madde 72: çağıran (akış servisi) turun günlüğüne yazar (silme kararı sayısından ayrı satırda, W7I
    /// inceleme K3).</param>
    /// <param name="labelTextsScrubbed">Aynı boşaltmada metni boşalan etiket sayısı; kopya (ya da zinciri) yerelde VAR OLAN silinmiş
    /// asıl kayda taşındıysa taşımadaki boşaltma da (<see cref="RekeyCore"/>, W7I inceleme S2, K4). Ayar kapalıyken ve tekrarda 0.</param>
    public FeedApplyResult ApplyFeedRedirect(string aliasId, string targetId, long pushWatermark, long nowUnix,
        out int copiesScrubbed, out int labelTextsScrubbed)
    {
        var scrubbed = (Rows: 0, Labels: 0);
        var result = Locked(isBusy =>
        {
            using var scope = SyncApplyScope.Begin(_factory);
            var conn = scope.Connection;
            var tx = scope.Transaction;
            var from = ReadById(conn, tx, aliasId);
            if (from is null)
            {
                if (conn.Execute("UPDATE CustomerPendingRedirect SET ToId = @targetId WHERE ToId = @aliasId",
                        new { aliasId, targetId }, tx) == 0)
                    return FeedApplyResult.Ignored;                       // Dispose: yazım yok
                // Madde 31: yeni hedefin silme kararı daha önce indiyse (yerelde açılmadı) bekleyenler şimdi boşalır.
                scrubbed = ScrubIfPurgedTarget(conn, tx, targetId);
                var moved = 0;
                if (ReadResolved(conn, tx, targetId) is { } next)
                {
                    // W7I inceleme S2, W8D madde 34: yerelde silinmiş hedefe taşımanın KVKK etkisi de sayılır.
                    moved = ApplyPending(conn, tx, next.Id, isBusy, pushWatermark, nowUnix, out _, out var movedRows,
                        out var movedLabels);
                    scrubbed.Rows += movedRows;
                    scrubbed.Labels += movedLabels;
                }
                scope.Commit();
                return moved > 0 ? FeedApplyResult.Rekeyed : FeedApplyResult.Ignored;
            }
            var to = ReadResolved(conn, tx, targetId);
            if (from.SyncSeq > pushWatermark)
            {
                // Hedef yerelde kopyanın KENDİSİNE çözülüyorsa (aşağıda) bekletilecek bir taşıma yok.
                if (to is null || to.Id != from.Id)
                {
                    scrubbed = UpsertPending(conn, tx, from, targetId, nowUnix);
                    // W9D madde 19 (W8D inceleme K1): hedef yerelde silinmişse kopya az önce boşaldı; ertelemenin gerekçesi (gönderimi
                    // yönlendirmeyi getirir, S7) kalmadı: silinmiş kopya gönderilmez (C6). Silinmiş kaynak filigrana bakılmadan aynı işlemde
                    // taşınır; ödeme akışındaysa bekler.
                    var fromMoved = false;
                    if (to is { PurgedAt: not null })
                    {
                        ApplyPending(conn, tx, to.Id, isBusy, pushWatermark, nowUnix, out _, out var movedRows,
                            out var movedLabels);
                        scrubbed.Rows += movedRows;
                        scrubbed.Labels += movedLabels;
                        // W10D madde 7 (W9D inceleme S2, K6): sonuç öğenin kendi kopyasına bağlı; aynı hedefi bekleyen başka bir kopyanın
                        // taşınması tutulan kopyayı taşınmış saydırmaz.
                        fromMoved = ReadById(conn, tx, from.Id) is null;
                    }
                    scope.Commit();
                    if (fromMoved) return FeedApplyResult.Rekeyed;
                }
                return FeedApplyResult.Deferred;
            }
            if (to is null)
            {
                scrubbed = UpsertPending(conn, tx, from, targetId, nowUnix);
                scope.Commit();
                return FeedApplyResult.Ignored;
            }
            // Hedef yerelde kopyanın KENDİSİNE çözülüyor (hedef Id burada dönüştürülüp bu satır olmuştu, aynı ad):
            // asıl kayıt akışta gelince kimlik sahibi yolu taşır (U4).
            if (to.Id == from.Id) return FeedApplyResult.Ignored;
            if (isBusy(from.Id) || isBusy(to.Id))
            {
                scrubbed = UpsertPending(conn, tx, from, targetId, nowUnix);
                RequeueInScope(scope, from.Id);
                return FeedApplyResult.Deferred;
            }
            scrubbed = RekeyCore(conn, tx, from, to, nowUnix);
            scope.Commit();
            return FeedApplyResult.Rekeyed;
        });
        (copiesScrubbed, labelTextsScrubbed) = scrubbed;
        return result;
    }

    /// <summary>
    /// Push yanıtındaki yönlendirme (S6/S7): <paramref name="fromId"/> az önce gönderildi
    /// (damgasız verisi sunucuda birleşti), asıl kayıt yerelde ise taşınır. Hedef
    /// yönlendirme tablosundan çözülür (U12).
    /// <para><b>Hedef yerelde değilse</b> yönlendirme aynı işlemde bekletilir (göç 055) ve kopyanın yerel kimliği emekliye ayrılır
    /// (<see cref="UpsertPending"/>, bütün dal düzeltmesi madde 30, 73); sonuç <see cref="RekeyResult.TargetMissing"/>. Kopya parti
    /// okunduktan sonra değiştiyse sonuç <see cref="RekeyResult.Deferred"/>, yönlendirme yine bekletilir (akıştaki ertelenen dalla
    /// aynı, W7I inceleme S1): sonraki gönderim yeni hâlini götürür, yanıt yönlendirmeyi yeniden getirir. İstemci satırın kopya
    /// olduğunu öğrendi; kopya olduğu bilinen satır hiçbir asıl kaydın kimlik sahibi sayılmaz: akış asıl kayıttan önce aynı yazımı
    /// taşıyan başka bir asıl kaydı (eski yazımla kayıtlı gerçek öbür hesap, spec §11) getirse de kopya ona taşınmaz, o kayıt ayrı
    /// satır olarak eklenir, o kaydın silme kararı kopyayı boşaltmaz. Asıl kayıt yerelde açılınca kopya, anahtarı asılınkiyle aynı da
    /// olsa farklı da, bekleyen satırıyla taşınır (<see cref="ApplyPending"/>). Hedef, silme kararı daha önce inmiş ve yerelde
    /// açılmamış bir asıl kayıtsa kopya aynı işlemde boşalır (madde 31). Hedef yerelde kopyanın kendisine çözülüyorsa (Id burada
    /// dönüştürülüp bu satır olmuştu) yazım yok; sonuç <see cref="RekeyResult.TargetMissing"/> (ya da <see cref="RekeyResult.Deferred"/>).</para>
    /// <para><b>Kabul edilen pencere (madde 73; W7I inceleme K1, K2 — karar yöneticide).</b> İstemci, asıl kayıt yerelde değilken
    /// kopyanın anahtarının asılınkiyle aynı olup olmadığını bilemez: aynı anahtarlı olağan kopya da emekliye ayrılır. Yanıttan asıl
    /// kaydın yerelde açılışına kadar aynı kişinin sohbet ya da form girişi emekli satırla eşleşmez, yeni bir yerel satır açar; o
    /// satır da gönderilip aynı asıl kayda katlanır. Pencere, yanıt müşteri akışının kendi turundan geldiyse o turun akış sayfasına
    /// kadardır; satış turunun ya da ödeme kirasının ön gönderiminden, gönderim zamanlayıcısından ya da kapanış gönderiminden
    /// geldiyse müşteri akışının bir sonraki turuna (≤30 sn) kadar. Lisansa katılan ya da lisansı değişen bilgisayarda ilk tam
    /// gönderim akışın ilk sayfasından önce koşar: öbür bilgisayarda da olan bütün müşteriler bu pencereye girer ve pencere yetişme
    /// boyunca açık kalır. Bekleyen tablo bu yüzden büyüyebilir; okuyan yollar onu taramaz
    /// (<see cref="CustomerIdSql.PendingResolvingTo"/>).</para>
    /// Ödeme akışındaysa <see cref="RekeyResult.Busy"/>: kaynak kararla AYNI işlemde yeniden
    /// gönderime konur, sonraki turun yanıtı yönlendirmeyi yeniden getirir (S7).
    /// <para>Hedef yerelde ama kopya taşınamıyorsa (<see cref="RekeyResult.Busy"/>, <see cref="RekeyResult.Deferred"/>)
    /// yönlendirme aynı işlemde bekletilir (göç 055): asıl kaydın sonraki yanıttan önce inen silme kararı kopyayı
    /// bekleyen satırından bulur; kopyanın yerel kimliği emekliye ayrılır (<see cref="UpsertPending"/>, madde 30). Hedef yerelde
    /// zaten silinmişse kopya aynı işlemde silme kuralıyla boşalır ve gönderilmez (W8D madde 32); partiden sonra değişmiş (ödeme
    /// akışında olmayan) kopya boşalınca ertelemenin gerekçesi kalkar, aynı işlemde taşınır: sonuç <see cref="RekeyResult.Rekeyed"/>
    /// (W9D madde 19). Taşıyan yol satırı siler (<see cref="RekeyCore"/>).</para>
    /// </summary>
    /// <param name="pushedThroughSeq">Yanıtı gelen gönderim partisinin en büyük SyncSeq'i (M-7).
    /// Kaynağın SyncSeq'i bundan büyükse satır parti okunduktan SONRA değişti — yeni hâli sunucuya
    /// gitmedi; şimdi taşınsaydı (ör. damgasız bir doldurma, C10) taşınmayan birimleri kaybolurdu.
    /// <see cref="RekeyResult.Deferred"/> döner: satır zaten imlecin üstünde, sonraki gönderim onu
    /// götürür ve sunucu yönlendirmeyi yeniden söyler.</param>
    public RekeyResult RekeyToLocal(string fromId, string toId, long pushedThroughSeq, long nowUnix)
        => RekeyToLocal(fromId, toId, pushedThroughSeq, nowUnix, out _, out _);

    /// <inheritdoc cref="RekeyToLocal(string, string, long, long)"/>
    /// <param name="copiesScrubbed">Kopya, silme kararı daha önce inmiş ve yerelde açılmamış bir asıl kayda bağlandıysa bu çağrıyla
    /// silme kuralıyla boşalan kopya sayısı (madde 31); tekrarda 0. Taşıma ertelenip yerelde silinmiş asıl kayda bağlanan da (W8D
    /// madde 32), yerelde silinmiş asıl kayda taşınan silinmemiş kopya da (kişisel verisi düşer, W8D madde 34). Bütün dal düzeltmesi
    /// madde 72: çağıran (gönderim servisi) günlüğe yalnız sayıyı yazar.</param>
    /// <param name="labelTextsScrubbed">Aynı boşaltmada metni boşalan etiket sayısı; kopya yerelde VAR OLAN silinmiş asıl kayda
    /// taşındıysa taşımadaki boşaltma da (<see cref="RekeyCore"/>, W7I inceleme S2, K4). Ayar kapalıyken ve tekrarda 0.</param>
    public RekeyResult RekeyToLocal(string fromId, string toId, long pushedThroughSeq, long nowUnix,
        out int copiesScrubbed, out int labelTextsScrubbed)
    {
        (copiesScrubbed, labelTextsScrubbed) = (0, 0);
        if (string.Equals(fromId, toId, StringComparison.Ordinal)) return RekeyResult.SourceMissing;
        var scrubbed = (Rows: 0, Labels: 0);
        var result = Locked(isBusy =>
        {
            using var scope = SyncApplyScope.Begin(_factory);
            var conn = scope.Connection;
            var tx = scope.Transaction;
            var from = ReadById(conn, tx, fromId);
            if (from is null) return RekeyResult.SourceMissing;
            var to = ReadResolved(conn, tx, toId);
            if (from.SyncSeq > pushedThroughSeq)
            {
                // W7I inceleme S1: akıştaki ertelenen dalla simetrik — hedef yerelde olsun olmasın bekletilir (madde 73). Hedef yerelde
                // kopyanın KENDİSİNE çözülüyorsa (aşağıda) bekletilecek bir taşıma yok.
                if (to is null || to.Id != from.Id)
                {
                    scrubbed = UpsertPending(conn, tx, from, toId, nowUnix);
                    // W9D madde 19 (W8D inceleme K1): hedef yerelde silinmişse kopya az önce boşaldı; ertelemenin gerekçesi (M-7: yeni hâli
                    // gitmeden taşınırsa birimleri kaybolurdu) kalmadı: silinmiş kopya gönderilmez (C6), silinmiş hedefe birim yazılmaz.
                    // Silinmiş kaynak filigrana bakılmadan aynı işlemde taşınır; ödeme akışındaysa bekler.
                    var fromMoved = false;
                    if (to is { PurgedAt: not null })
                    {
                        ApplyPending(conn, tx, to.Id, isBusy, pushedThroughSeq, nowUnix, out _, out var movedRows,
                            out var movedLabels);
                        scrubbed.Rows += movedRows;
                        scrubbed.Labels += movedLabels;
                        // W10D madde 7 (W9D inceleme S2, K6): sonuç öğenin kendi kopyasına bağlı (akıştaki ertelenen dalla aynı).
                        fromMoved = ReadById(conn, tx, from.Id) is null;
                    }
                    scope.Commit();
                    if (fromMoved) return RekeyResult.Rekeyed;
                }
                return RekeyResult.Deferred;
            }
            if (to is null)
            {
                // Madde 73: istemci kopya olduğunu öğrendi — bekleyen satır yazılır, yerel kimlik emekliye ayrılır.
                scrubbed = UpsertPending(conn, tx, from, toId, nowUnix);
                scope.Commit();
                return RekeyResult.TargetMissing;
            }
            if (to.Id == from.Id) return RekeyResult.TargetMissing;
            if (isBusy(from.Id) || isBusy(to.Id))
            {
                scrubbed = UpsertPending(conn, tx, from, toId, nowUnix);
                RequeueInScope(scope, from.Id);
                return RekeyResult.Busy;
            }
            scrubbed = RekeyCore(conn, tx, from, to, nowUnix);
            scope.Commit();
            return RekeyResult.Rekeyed;
        });
        (copiesScrubbed, labelTextsScrubbed) = scrubbed;
        return result;
    }

    /// <summary>
    /// Akıştaki silinmiş asıl kaydın bekleyen kopyaları (göç 055). Silme kararından
    /// (<see cref="CustomerRepository.RecordPurge(string, string, long, out bool, out int, string)"/>, kopyaları da
    /// boşaltır) SONRA çağrılır. Silinmiş asıl kayıt yerelde açılmaz (karar mezar taşında kalır); TEK istisna: yerelde
    /// onu bekleyen bir kopya varsa (farklı anahtarlı kopya, yönlendirmesi asıl kayıttan önce indi) asıl kayıt silinmiş,
    /// boşaltılmış satır olarak açılır (satış taslağının silinmiş taslak deseni, <see cref="EnsureSalesDraft"/>) ve bekleyen
    /// kopyalar aynı işlemde ona taşınır — asıl kayıt silinmeden önce inmiş olsaydı varılacak hâl. Asıl kayıt yerelde
    /// zaten varsa (kopya yönlendirmesi indiğinde gönderilmemiş ya da ödeme akışındaydı) yalnız bekleyenler uygulanır.
    /// Yerelde asıl kaydın kimlik sahibi varsa satır açılmaz (o sahip silme kararıyla zaten boşaldı); hiçbir kopya
    /// taşınamıyorsa açılan satır geri alınır.
    /// <para>Silinmiş kopya gönderilmez (C6): taşımayı gönderimin yanıtı yapamaz, yalnız bu yol yapar. Bu yüzden ödeme
    /// akışındaki (U13) bir kopya yüzünden taşınamayan varsa sonuç <see cref="FeedApplyResult.Busy"/>: akış öğede kalır,
    /// sonraki turda yeniden dener (kimlik sahibi yolunun sözleşmesi; kararın tekrarı zararsız).</para>
    /// <para><b>Silinmiş asıl kayıtlar (göç 055, bütün dal düzeltmesi madde 31):</b> asıl kayıt yerelde açılmadıysa (öğenin
    /// kullanıcı adı boş, onu bekleyen kopya yok, kimlik sahibi yerelde, ya da açıldı ama bekleyen satırların kaynağı kalmamış:
    /// açılan satır kaldırılır, kaynaksız bekleyen satırlar silinir) Id'si silme anıyla aynı işlemde hatırlanır
    /// (<c>CustomerPurgedCanonical</c>) ve işlem kalıcıdır. Silme öğesi kopyanın bu kayda bağlanmasından önce inebilir (sunucu
    /// sırasına güvenilmez): sonra bu Id'ye ya da çözüm zinciriyle ona bağlanan her kopya bağlandığı işlemde boşalır
    /// (<see cref="ScrubIfPurgedTarget"/>). Ödeme akışı yüzünden geri alınan açılışta hatırlanmaz: öğe sonraki turda yeniden
    /// uygulanır.</para>
    /// </summary>
    /// <returns><see cref="FeedApplyResult.Busy"/>: bir kopya ödeme akışında kaldı (taşınabilenler taşındı);
    /// <see cref="FeedApplyResult.Rekeyed"/>: en az bir kopya taşındı; değilse <see cref="FeedApplyResult.Unchanged"/>.</returns>
    public FeedApplyResult ApplyPurgedCanonical(string id, string platform, string username, long purgedAtUnix,
        long pushWatermark, long nowUnix)
        => ApplyPurgedCanonical(id, platform, username, purgedAtUnix, pushWatermark, nowUnix, out _);

    /// <inheritdoc cref="ApplyPurgedCanonical(string, string, string, long, long, long)"/>
    /// <param name="copiesMoved">Bu çağrıyla silinmiş asıl kayda taşınan (commit edilen) kopya sayısı. Bütün dal düzeltmesi W8D madde
    /// 33 (w8 inceleme R4-3): akış servisi bunu silme kararı sayısına eklemez, kendi satırında yazar — taşıma yeni bir karar değildir,
    /// kopyaları aynı öğenin kararı (ya da erken uygulanan tekrarı) boşalttı.</param>
    public FeedApplyResult ApplyPurgedCanonical(string id, string platform, string username, long purgedAtUnix,
        long pushWatermark, long nowUnix, out int copiesMoved)
    {
        var committedMoves = 0;
        var outcome = Locked(isBusy =>
        {
            using var scope = SyncApplyScope.Begin(_factory);
            var conn = scope.Connection;
            var tx = scope.Transaction;
            var target = ReadResolved(conn, tx, id);
            var opened = false;
            if (target is null)
            {
                if (string.IsNullOrWhiteSpace(username)
                    || !conn.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM CustomerPendingRedirect WHERE ToId = @id)",
                        new { id }, tx)
                    || ReadHolders(conn, tx, platform, username, excludeId: id).Count > 0)
                {
                    RememberPurgedCanonical(conn, tx, id, purgedAtUnix);     // madde 31: sonra bağlanan kopya boşalır
                    scope.Commit();
                    return FeedApplyResult.Unchanged;
                }
                InsertFromServer(conn, tx,
                    new ServerCustomer(id, platform, username, CreatedByShopper: false, new CustomerSyncState { Username = username }),
                    firstSeenAt: nowUnix, lastSeenAt: nowUnix);
                conn.Execute(CustomerRepository.ScrubAsPurgedSql, new { id, purgedAt = purgedAtUnix }, tx);
                target = ReadById(conn, tx, id)!;
                opened = true;
            }
            // Boşaltma sayıları atılır: aynı öğenin kararı (RecordPurge) bu kopyaları ve metinlerini az önce boşalttı ve saydı; taşıma
            // ancak arada bağlanmış bir kopyayı ya da eklenmiş bir etiketin metnini boşaltabilir. Taşınan kopyalar ayrı sayılır
            // (copiesMoved, W8D madde 33): aynı olay iki satırda sayılmaz.
            var moved = ApplyPending(conn, tx, target.Id, isBusy, pushWatermark, nowUnix, out var heldBusy, out _, out _);
            var result = heldBusy ? FeedApplyResult.Busy : moved > 0 ? FeedApplyResult.Rekeyed : FeedApplyResult.Unchanged;
            if (opened && moved == 0)
            {
                if (heldBusy) return result;                                  // Dispose: açılan satır geri alınır, öğe yeniden
                // Bekleyen satırların kaynağı kalmamış: açılan satır kaldırılır (başvurusu yok), Id'si hatırlanır (madde 31).
                conn.Execute("DELETE FROM Customer WHERE Id = @id", new { id }, tx);
                RememberPurgedCanonical(conn, tx, id, purgedAtUnix);
            }
            scope.Commit();
            committedMoves = moved;
            return result;
        });
        copiesMoved = committedMoves;
        return outcome;
    }

    /// <summary>
    /// Kimlik anahtarı eksik satırları ve mezar taşlarını onarır (eski sürüme dönüşte
    /// açılmış/yazılmış). Akış servisi süreç başına bir kez çağırır. Kilit gerekmez:
    /// IdentityKey hiçbir tetikleyici listesinde değil.
    /// </summary>
    public int HealIdentityKeys()
    {
        using var conn = _factory.Open();
        // Boş/boşluk kullanıcı adı kimlik değildir: od_identity_key NULL döner, satır NULL kalır
        // (C1 incelemesi M-1/N-1 — boş anahtar bütün boş adlı satırları tek kişi sayardı).
        const string heal = " SET IdentityKey = od_identity_key(Username) WHERE IdentityKey IS NULL AND od_identity_key(Username) IS NOT NULL";
        return conn.Execute("UPDATE Customer" + heal) + conn.Execute("UPDATE CustomerPurgeTombstone" + heal);
    }

    /// <summary>U15: kalmış kilit satırlarını siler (bkz. <see cref="SyncApplyScope.ClearStale"/>);
    /// akış servisi her turda çağırır.</summary>
    public int ClearStaleGuards() => SyncApplyScope.ClearStale(_factory);

    /// <summary>
    /// Göç 055, bütün dal düzeltmesi W8D madde 31 (w8 inceleme R4-1; T19W kaygı 2 (iii)): hedefi yerelde çözülen (U12) bekleyen
    /// yönlendirmeleri uygular (<see cref="ApplyPending"/>, asıl kaydı açan yollarla aynı kural). Asıl kaydı yerelde açan her yol
    /// bekleyenleri aynı işlemde uygular, tuttuğu kaynağı yeniden gönderime koyar ve taşımayı yanıt yapar; yerelde silinmiş hedefe
    /// ertelenip boşalan kopyayı ödeme akışında değilse aynı işlemde taşır (W9D madde 19). Akış servisi süreç başına bir kez, kalmış
    /// kilit satırı temizliğinden sonra çağırır; kendi bağlantısını açar, hiçbir kapsamın içinden çağrılmaz. Silinmiş hedefin silinmemiş
    /// kaynağı tutulmadan ya da taşınmadan önce silme kuralıyla boşalır (<see cref="ApplyPending"/>, W9D madde 20).
    /// <para><b>Ödeme akışı (W9D madde 19, W8D inceleme K1).</b> Kaynağı ödeme akışında kalan hedefler sonuçta döner
    /// (<see cref="StrandedPendingResult.HeldBusy"/>): çağıran sonraki turlarda yalnız onları yeniden dener
    /// (<paramref name="heldTargets"/>; aday taraması yinelenmez) ve süreç başına bakımı tutulan hedef kalmayınca bitmiş sayar.
    /// Silinmiş kaynak gönderilmez (C6), taşımayı yanıt yapamaz: yerelde silinmiş hedefe ödeme akışındayken bağlanıp boşalan kopyayı
    /// (W8D madde 32) kira bitince bu adım taşır. Kalan takılmalar (veri sızmaz, yalnız birleşme gecikir): bakım bu süreçte bittikten
    /// sonra ödeme akışındayken bağlanıp boşalan kopya ve uygulanamayıp atlanan hedef bir sonraki süreç açılışındaki bakıma kalır;
    /// önceki sürüme dönüşte o sürüm hedefi bekleyen satırı uygulamadan açmış olabilir (bu adım onu toparlar).</para>
    /// <para><b>Hedef başına yalıtım (W9D madde 21, W8D inceleme K3).</b> Her hedef kendi SAVEPOINT'inde uygulanır: uygulaması
    /// fırlatan hedef (ör. etiket metni boşaltmasının okuduğu bozuk bir belirsiz gönderim kaydı) geri alınır ve atlanır, öbürleri
    /// uygulanır; atlanan sayısı ve ilk hata sonuçta döner. SQLite işlemi kendiliğinden geri aldıysa (ör. disk dolu, G/Ç) SAVEPOINT'e
    /// dönülemez: adım bütünüyle fırlatır, çağıran sonraki turda yeniden dener.</para>
    /// <para>Adaylar kilitsiz okunur: bekleyen tablo lisansa katılan bilgisayarda binlerce satır olabilir ve hedefleri çoğunlukla
    /// yerelde değildir (asıl kayıt akışla gelince uygulanır); okuma yazma kilidini tutmaz. Uygulama tek işlemde ve kilit altında;
    /// her hedef yeniden çözülür (tutulan hedef arada taşınmış olabilir), <see cref="ApplyPending"/> her satırı yeniden okur, arada
    /// taşınan hedefe çözülmeyen satır kendiliğinden atlanır.</para>
    /// </summary>
    /// <param name="pushWatermark">Gönderim filigranı: gönderilmiş ya da silinmiş kaynak taşınır; gönderilmemiş ya da ödeme
    /// akışındaki silinmemiş kaynak tutulur ve yeniden gönderime konur (yanıtı taşır); ödeme akışındaki silinmiş kaynak Bump'sız
    /// tutulur.</param>
    /// <param name="heldTargets">Önceki bakımın tuttuğu hedefler (<see cref="StrandedPendingResult.HeldBusy"/>): yalnız bunlar
    /// uygulanır. Null: bütün adaylar taranır.</param>
    public StrandedPendingResult ApplyStrandedPending(long pushWatermark, long nowUnix, IReadOnlyCollection<string>? heldTargets = null)
    {
        var targets = new SortedSet<string>(StringComparer.Ordinal);
        if (heldTargets is not null)
            targets.UnionWith(heldTargets);
        else
            using (var conn = _factory.Open())
                foreach (var toId in conn.Query<string>("SELECT DISTINCT ToId FROM CustomerPendingRedirect").ToList())
                    if (conn.ExecuteScalar<string?>($"SELECT Id FROM Customer WHERE Id = {CustomerIdSql.Resolve("@id")}",
                            new { id = toId }) is { } local)
                        targets.Add(local);
        if (targets.Count == 0) return new StrandedPendingResult(0, 0, 0, [], 0, null);
        return Locked(isBusy =>
        {
            using var scope = SyncApplyScope.Begin(_factory);
            var conn = scope.Connection;
            var tx = scope.Transaction;
            int moved = 0, copies = 0, labels = 0, skipped = 0;
            var held = new List<string>();
            var applied = new HashSet<string>(StringComparer.Ordinal);
            Exception? firstError = null;
            foreach (var id in targets)
            {
                if (ReadResolved(conn, tx, id) is not { } target || !applied.Add(target.Id)) continue;
                conn.Execute("SAVEPOINT " + StrandedTargetSavepoint, transaction: tx);
                try
                {
                    var n = ApplyPending(conn, tx, target.Id, isBusy, pushWatermark, nowUnix, out var busy, out var rows,
                        out var texts);
                    conn.Execute("RELEASE " + StrandedTargetSavepoint, transaction: tx);
                    (moved, copies, labels) = (moved + n, copies + rows, labels + texts);
                    if (busy) held.Add(target.Id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (!RolledBackToSavepoint(conn, tx, StrandedTargetSavepoint)) throw;
                    skipped++;
                    firstError ??= ex;
                }
            }
            scope.Commit();
            return new StrandedPendingResult(moved, copies, labels, held, skipped, firstError);
        });
    }

    /// <summary><see cref="ApplyStrandedPending"/>'ın hedef başına SAVEPOINT'i (W9D madde 21). Sabit ad: her hedefte açılır ve
    /// bırakılır, iç içe girmez.</summary>
    private const string StrandedTargetSavepoint = "stranded_target";

    /// <summary>SAVEPOINT'e geri döner ve onu bırakır: yalnız o hedefin yazımları geri alınır, işlem sürer. SQLite işlemi
    /// kendiliğinden geri aldıysa (SAVEPOINT yok) false: çağıran asıl hatayı yeniden fırlatır.</summary>
    private static bool RolledBackToSavepoint(IDbConnection conn, IDbTransaction tx, string savepoint)
    {
        try
        {
            conn.Execute("ROLLBACK TO " + savepoint, transaction: tx);
            conn.Execute("RELEASE " + savepoint, transaction: tx);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>U8: anahtarlı açık miras ödeme işinin ölçütü (<c>PaymentJob</c> üzerinde WHERE
    /// koşulu). Tek kaynak: akış servisinin günlüğü ve durum satırının dikkat sayacı
    /// (<see cref="SyncOutboxRepository.CountAttention"/>) aynı işleri saymalı.</summary>
    internal const string OpenKeyedLegacyJobCondition =
        "ClosedAt IS NULL AND ApplyKey IS NOT NULL AND (ScopeKey = 'legacy' OR ScopeKey LIKE 'legacy:%')";

    /// <summary>U8: uzlaştırma bekleyen anahtarlı açık miras ödeme işleri (taşımanın ya da 034
    /// göçünün bıraktığı; D1 dikkat sayacıyla aynı ölçüt).</summary>
    public int CountOpenKeyedLegacyJobs()
    {
        using var conn = _factory.Open();
        return conn.ExecuteScalar<int>("SELECT COUNT(*) FROM PaymentJob WHERE " + OpenKeyedLegacyJobCondition);
    }

    // ── zehirli akış öğesi (U10) ────────────────────────────────────────

    /// <summary>Başarısız denemeyi kalıcı sayar, güncel deneme sayısını döner. Aynı Id'nin
    /// DAHA YENİ bir değişikliği başarısız olursa sayaç baştan başlar (içerik değişti) — ilk
    /// başarısızlık anı da o değişikliğinki olur (inceleme M-9).</summary>
    public int RecordFeedFailure(string itemId, long changeSeq, string error, long nowUnix)
    {
        using var conn = _factory.Open();
        // SET ifadelerinin hepsi satırın ESKİ değerlerini görür (SQLite): ChangeSeq karşılaştırması
        // atama sırasından bağımsız.
        return conn.ExecuteScalar<int>(@"
            INSERT INTO CustomerFeedFailure (ItemId, ChangeSeq, Attempts, LastError, FirstFailedAt)
            VALUES (@itemId, @changeSeq, 1, @error, @now)
            ON CONFLICT(ItemId) DO UPDATE SET
                Attempts  = CASE WHEN CustomerFeedFailure.ChangeSeq = excluded.ChangeSeq
                                 THEN CustomerFeedFailure.Attempts + 1 ELSE 1 END,
                FirstFailedAt = CASE WHEN CustomerFeedFailure.ChangeSeq = excluded.ChangeSeq
                                     THEN CustomerFeedFailure.FirstFailedAt ELSE excluded.FirstFailedAt END,
                ChangeSeq = excluded.ChangeSeq,
                LastError = excluded.LastError,
                SkippedAt = NULL
            RETURNING Attempts",
            new { itemId, changeSeq, error = error.Length > 500 ? error[..500] : error, now = nowUnix });
    }

    public void MarkFeedItemSkipped(string itemId, long nowUnix)
    {
        using var conn = _factory.Open();
        conn.Execute("UPDATE CustomerFeedFailure SET SkippedAt = @now WHERE ItemId = @itemId", new { itemId, now = nowUnix });
    }

    public IReadOnlySet<string> GetFeedFailureIds()
    {
        using var conn = _factory.Open();
        return conn.Query<string>("SELECT ItemId FROM CustomerFeedFailure").ToHashSet(StringComparer.Ordinal);
    }

    public void ClearFeedFailure(string itemId)
    {
        using var conn = _factory.Open();
        conn.Execute("DELETE FROM CustomerFeedFailure WHERE ItemId = @itemId", new { itemId });
    }

    /// <summary>Bütün akış hatası kayıtlarını siler, sayısını döner. Kayıtlar lisansa bağlı değil:
    /// akış servisi lisans değişince çağırır (C7 incelemesi M-3) — önceki lisansın atlanan öğeleri
    /// yeni lisansın durum satırında uyarı olarak kalmasın. D5b'nin tam yeniden eşitlemesi de.</summary>
    public int ClearFeedFailures()
    {
        using var conn = _factory.Open();
        return conn.Execute("DELETE FROM CustomerFeedFailure");
    }

    // ── satış akışının müşteri taslağı (spec 2026-10-13 §4.4, §5.4) ─────

    /// <summary>
    /// Satış akışının siparişindeki müşteriyi sağlar — <c>SalesFeedRepository.ApplyItem</c>'in işleminde (kilit
    /// sırası U17: çağıran <see cref="CustomerBusySet"/> kilidini ve <see cref="SyncApplyScope"/>'u zaten tutuyor;
    /// burada ikinci bağlantı açılmaz).
    /// <list type="bullet">
    /// <item>Id (yönlendirmeden çözülerek, U12) yerelde varsa: <see cref="SalesDraftOutcome.Exists"/>.</item>
    /// <item>Yoksa ve aynı kimlikte (platform + kimlik anahtarı ya da birebir ad, <see cref="ReadHolders"/>) başka
    /// Id'li satır varsa: <see cref="SalesDraftOutcome.PendingCustomer"/> — hiçbir şey yazılmaz; yönlendirmeyi müşteri
    /// akışı getirir (kopya asıl kayda taşınır).</item>
    /// <item>Değilse taslak müşteri akışının sunucudan ekleme yoluyla açılır (<see cref="InsertFromServer"/>): 0/0
    /// toplam, damgasız takma ad, KVKK mezar taşı boşaltması (silinmiş kimlik dirilmez) ve canlı Id'nin yönlendirme
    /// kaydının silinmesi. Taslak sunucuda silinmiş diyorsa (<paramref name="purgedAt"/>) satır aynı işlemde boşaltılır
    /// (<see cref="CustomerRepository.ScrubAsPurgedSql"/>). Taslağı bekleyen yönlendirmeler (göç 055) aynı işlemde ele
    /// alınır (<see cref="ApplyPending"/>); bu yol gönderim filigranını bilmez: silinmemiş kopya taşınmaz, yeniden
    /// gönderime konur — gönderimin yanıtı yönlendirmeyi getirir ve taşır (S7). Silinmiş kopya hemen taşınır; taslak silinmişse
    /// silinmemiş kopya önce silme kuralıyla boşalır, sonra o da hemen taşınır (W9D madde 20).</item>
    /// </list>
    /// Taslak yalnız kimlik ve takma ad taşır; kişisel alan yazılmaz.
    /// </summary>
    /// <param name="isBusy">Çağıranın <see cref="CustomerBusySet"/> kilidinin "kiralı mı" sorusu (U13).</param>
    internal static SalesDraftOutcome EnsureSalesDraft(IDbConnection conn, IDbTransaction tx,
        string id, string platform, string username, string? displayName, long? purgedAt, long nowUnix,
        Func<string, bool> isBusy)
    {
        if (ReadResolved(conn, tx, id) is not null) return SalesDraftOutcome.Exists;
        if (ReadHolders(conn, tx, platform, username, excludeId: id).Count > 0) return SalesDraftOutcome.PendingCustomer;

        var fields = new CustomerSyncState { Username = username, DisplayName = purgedAt is null ? displayName : null };
        InsertFromServer(conn, tx, new ServerCustomer(id, platform, username, CreatedByShopper: false, fields),
            firstSeenAt: nowUnix, lastSeenAt: nowUnix);
        if (purgedAt is { } at)
            conn.Execute(CustomerRepository.ScrubAsPurgedSql, new { id, purgedAt = at }, tx);
        ApplyPending(conn, tx, id, isBusy, pushWatermark: null, nowUnix, out _, out _, out _);
        return SalesDraftOutcome.Inserted;
    }

    // ── çekirdek ────────────────────────────────────────────────────────

    /// <summary>Gövdeyi <see cref="CustomerBusySet"/> kilidi altında koşar (U13, U17: küme →
    /// SQLite yazma kilidi). Küme yoksa (testler) hiçbir müşteri meşgul sayılmaz.</summary>
    private T Locked<T>(Func<Func<string, bool>, T> body)
        => _busy is null ? body(static _ => false) : _busy.RunLocked(body);

    /// <summary>Kopyayı asıl kayda taşır (birim kuralı, başvurular, toplamlar, kalıcı yönlendirme) ve kopyanın bekleyen
    /// yönlendirmesini kapatır (göç 055).
    /// <para><b>Silinmiş asıl kayda taşıma (KVKK, T19W inceleme K1):</b> kişisel birimler zaten yazılmaz
    /// (<see cref="WriteFields"/> <c>PurgedAt IS NULL</c>'a bağlı). Kopyanın etiket metni ve belirsiz gönderim metni aynı işlemde
    /// silme kararının kuralıyla boşalır (<see cref="CustomerRepository.ScrubPurgedCopyLabelText"/>, yalnız ayar açıkken):
    /// kopya karar indiğinde asıl kayda bağlı değildiyse (zincir sonradan bağladı, ya da taşıma karardan önce ertelenmişti)
    /// karar onun etiketine ulaşmadı; satış akışı var olan etiketin metnini yazmadığı için burada boşalmasa hiç boşalmazdı.
    /// Taşımadan önce: yalnız kopyanın etiketleri.</para></summary>
    /// <returns>Bu taşımanın KVKK etkisi. <c>Rows</c>: hedef silinmiş, kopya silinmemişse 1 — kopyanın kişisel verisi düşer (silinmiş
    /// kayda yazılmaz, kopya satırı silinir), silme kuralının bu kopyaya uygulanışıdır (bütün dal düzeltmesi W8D madde 34, w7b W7I
    /// R1); değilse 0. <c>Labels</c>: metni boşalan etiket sayısı (hedef silinmemişse, ayar kapalıyken ya da metin zaten boşsa 0).
    /// W7I inceleme S2, K4: atılmaz, public yollar çağırana verir — geç bağlanan kopyanın KVKK boşaltması görünür kalır.</returns>
    private static (int Rows, int Labels) RekeyCore(IDbConnection conn, IDbTransaction tx, Row from, Row to, long nowUnix)
    {
        var state = to.ToState();
        // Kopya→asıl: eşit damga yankıdır (incomingWinsTie YOK — sunucunun birleştirmesiyle aynı).
        CustomerUnitMerge.Apply(state, Carried(from));
        var purgedTarget = to.PurgedAt is not null;
        var labelTextsScrubbed = purgedTarget ? CustomerRepository.ScrubPurgedCopyLabelText(conn, tx, [from.Id]) : 0;
        MoveReferences(conn, tx, from.Id, to.Id, nowUnix);          // FK: önce çocuklar, sonra silme
        conn.Execute("DELETE FROM Customer WHERE Id = @id", new { id = from.Id }, tx);
        WriteFields(conn, tx, to.Id, state);
        AddAggregates(conn, tx, to.Id, new[] { from }, includeSeen: true);
        BumpSyncSeq(conn, tx, to.Id);
        RecordRedirect(conn, tx, from.Id, to.Id, nowUnix);
        conn.Execute(CustomerRepository.ScrubIfTombstonedSql, new { id = to.Id }, tx);
        DeletePending(conn, tx, from.Id);                           // göç 055: kaynak taşındı, bekleyen kararı kapandı
        return (purgedTarget && from.PurgedAt is null ? 1 : 0, labelTextsScrubbed);
    }

    /// <summary>
    /// Göç 055: hedefi (yönlendirme zinciriyle, U12) <paramref name="targetId"/>'deki satıra çözülen bekleyen
    /// yönlendirmeleri uygular — olağan yolun birebir aynısıyla (<see cref="RekeyCore"/>: etiket, dosya, çekiliş, ödeme işi,
    /// birim kuralı, kalıcı yönlendirme). Çağıran, asıl kaydı sunucu Id'siyle açan yoldur ya da zinciri yerel bir hedefe
    /// bağlayan akış yönlendirmesi; aynı işlemde koşar.
    /// <list type="bullet">
    /// <item>Kaynak yerelde yoksa ya da hedefin kendisiyse bekleyen satır sessizce silinir.</item>
    /// <item>Kaynaklar SyncSeq sırasıyla (kimlik sahibi yolundaki gibi) ve her biri hedefin TAZE hâline taşınır: damga kuralı
    /// hedefin taze damgalı birimlerini korur. Taşınan kaynağa yönelmiş başka bekleyenler zincirle sonraki geçişte gelir.</item>
    /// <item>Kaynak ya da hedef ödeme akışındaysa (U13) bugünkü Requeue sözleşmesi: kaynak aynı işlemde yeniden gönderime
    /// konur, satır kalır; gönderimin yanıtı yönlendirmeyi getirir (S7), <see cref="RekeyToLocal"/> taşır.</item>
    /// <item>Kaynak gönderilmemişse (SyncSeq &gt; <paramref name="pushWatermark"/>) Deferred kuralı: taşınmaz, satır kalır ve kaynak
    /// aynı işlemde yeniden gönderime konur; gönderimi yönlendirmeyi getirir (bütün dal düzeltmesi W8D madde 31, w8 inceleme R4-1).
    /// Filigran akış sayfasının başında bir kez okunur; kaynak o arada müşteri akışının tur kilidini almayan bir gönderimle
    /// (zamanlayıcı, satış ya da ödeme ön gönderimi) gitmiş ve yanıtı, hedef henüz yerelde değilken
    /// <see cref="RekeyResult.TargetMissing"/> almış olabilir. İlerletilmeseydi kaynak bir daha gönderilmez, akış da yönlendirmeyi
    /// yeniden vermezdi (bilinen kopyanın gönderimi sunucudaki kopya satırını değiştirmez): kopya o bilgisayarda kalıcı olarak ayrı
    /// satır kalırdı. Bedeli en çok bir fazladan gönderim; yanıt hedefi artık yerelde bulur ve taşır. Filigran bilinmiyorsa (null:
    /// satış akışının taslağı) da aynı.</item>
    /// <item>Silinmiş (PurgedAt) kaynak hiç gönderilmez (C6): filigrana bakılmadan taşınır; meşgulse satır kalır ve
    /// <paramref name="heldBusy"/> bunu söyler — taşımayı gönderimin yanıtı yapamayacağı için çağıran
    /// (<see cref="ApplyPurgedCanonical"/>) öğeyi sonraki tura bırakır.</item>
    /// <item>Hedef silinmişse (bütün dal düzeltmesi W9D madde 20, W8D inceleme K2; R4-2 bütün yollarda): hedefin silinmişliği bir kez
    /// okunur, silinmemiş kaynak tutma kararından ÖNCE silme kuralıyla boşalır (<see cref="CustomerRepository.ScrubPendingCopiesOf"/>:
    /// hedefin bekleyen kopyaları zinciriyle; kişisel alanlar, ayar açıkken etiket metni, <c>PurgedAt</c> hedefinki) ve sayılır.
    /// Tutulsaydı silinmiş kişinin kopyası kişisel verisiyle yeniden gönderilirdi: yerel bakımın hedefi, asıl kaydın eklenirken
    /// mezar taşıyla boşalması (<see cref="ApplyServerCustomer"/>), satış akışının silinmiş taslağı (<see cref="EnsureSalesDraft"/>).
    /// Kaynak böylece silinmiş sayılır: meşgul değilse filigrana bakılmadan taşınır, meşgulse Bump'sız tutulur.</item>
    /// </list>
    /// <para><b>Kalan dar durumlar (T19W kaygı 2, bütün dal düzeltmesi madde 33, 73).</b> (iii)'ün eski sürüme dönüş kolu ve sonuncusu
    /// dışında hepsi KVKK açısından güvenlidir: kopyanın kişisel verisi silme kuralıyla boşalır ya da asıl kaydın kişisinde kalır,
    /// yalnız birleşme eksik kalır.</para>
    /// <list type="bullet">
    /// <item>(i) Silme anında kopya ödeme akışındaysa (U13) artık kalan durum değildir: karar kopyayı boşaltır, silme öğesi meşgul
    /// döner ve akış öğede kalır; kira bitince aynı öğe kopyayı silinmiş asıl kayda taşır (<see cref="ApplyPurgedCanonical"/>).</item>
    /// <item>(ii) Silinen asıl kaydın yerelde aynı anahtarlı kimlik sahibi varsa asıl kayıt açılmaz: sahip ve bekleyen kopya
    /// boşaltılmış, ayrı satırlar olarak kalır, bekleyen satır da durur. Aynı biçimde, silme kararı daha önce inmiş (yerelde
    /// açılmamış) asıl kayda sonradan bağlanan kopya boşalır ama ona taşınmaz (madde 31).</item>
    /// <item>(iii) Bir önceki sürüme dönüp yeniden yükseltilirse eski sürüm hedefi, bekleyen satırı uygulamadan açmış olabilir: süreç
    /// başına bir kez koşan yerel bakım (<see cref="ApplyStrandedPending"/>, W8D madde 31) hedefi yerelde çözülen bekleyen satırları
    /// uygular; silinmiş hedefe taşıma kopyanın kişisel verisini düşürür. Yükseltmeden SONRA inen silme kararı kopyayı bekleyen
    /// satırından bulur. Eski sürümün dönüş süresince tükettiği silme kararı için güvence yok (KVKK): o sürüm kararı yalnız ad ve
    /// anahtarla eşler, emekli adlı farklı anahtarlı kopyaya ulaşmaz; asıl kayıt yerelde açılmadan silindiyse silinmiş asıl kayıt
    /// kaydı (<c>CustomerPurgedCanonical</c>) da yazılmadı, kopya boşalmaz. Göç 055'in bir kerelik yeniden okuması yalnız ilk
    /// yükseltmede koşar; 0.9.16'dan eski sürüme dönüş desteklenmez (göç 055 başlığı).</item>
    /// <item>Bekleyen satırı taşınmadan silinen kopya (hedefi kopyanın kendisine çözülür; sunucuda kopya birleştirme hedefi
    /// olamadığı için oluşmaz) emekli adıyla kalır.</item>
    /// <item>Kabul edilmiş dar pencere, KVKK açısından güvenli DEĞİL (madde 73, karar: yönetici). İstemci T'nin kopya olduğunu ister
    /// akıştan ister gönderimin yanıtından öğrensin (yanıt ertelense de, W7I inceleme S1) taşınamayan T emekliye ayrılır ve T'nin
    /// yazımını taşıyan başka bir asıl kaydın (C) kimlik sahibi sayılmaz (<see cref="RekeyToLocal(string, string, long, long)"/>).
    /// Tek istisna, hedefin yerelde T'nin kendisine çözülmesi (bekletilecek taşıma yok). Kalan: T bu bilgisayardan düzeltmeden sonra hiç
    /// gönderilmemişse (yanıt yönlendirmeyi hiç getirmedi) ve sunucudaki satırı C açıldıktan SONRA değiştiyse (bilgisayar düzeltme,
    /// Kaldır ve C'nin kaydı boyunca kapalıydı), akış C'yi T'nin yönlendirmesinden önce getirir; istemci T'yi olağan kopyadan
    /// ayıramaz ve T C'ye kimlik sahibi olarak taşınır. Bunun dışında akış sırası T'nin yönlendirmesini C'den önce getirir: T'nin
    /// satırı düzeltmede yazılır, aynı anahtarlı C ise ancak ondan sonra açılabilir (T asıl kayıtken o anahtarda ikinci asıl kayıt
    /// yoktur).</item>
    /// </list>
    /// </summary>
    /// <param name="heldBusy">Bir kaynak ödeme akışı yüzünden (U13) taşınamadı.</param>
    /// <param name="copiesScrubbed">Hedef silinmişse silme kuralıyla boşalan (tutma kararından önce, W9D madde 20) ya da taşınırken
    /// kişisel verisi düşen (<see cref="RekeyCore"/>, W8D madde 34) silinmemiş kaynak sayısı; aynı kaynak bir kez sayılır.</param>
    /// <param name="labelTextsScrubbed">Hedef silinmişse aynı boşaltmalarda ve taşımalarda metni boşalan etiket sayısı
    /// (<see cref="RekeyCore"/>, W7I inceleme S2, K4).</param>
    /// <returns>Taşınan kaynak sayısı.</returns>
    /// <remarks><b>Bekleyen tablo taranmaz (W7I inceleme K1):</b> her geçiş yalnız hedefi <paramref name="targetId"/>'ye
    /// çözülebilen satırları dizinle okur (<see cref="CustomerIdSql.PendingResolvingTo"/>), kesin eşleşmeyi ileri çözüm süzer: sonuç
    /// eski tam taramayla aynıdır. Tablo büyüyebilir (lisansa katılan bilgisayarın ilk tam gönderimi öbür bilgisayarda da olan her
    /// müşterinin kopyasını bekletir, <see cref="RekeyToLocal(string, string, long, long)"/>); asıl kayıt açan her yol buraya gelir
    /// ve kilit altındadır, tam tarama her eklemeyi bekleyen satır sayısıyla çarpardı. Taşınan kaynağı bekleyenler, taşımanın yazdığı
    /// kalıcı yönlendirmeyle sonraki geçişte gelir.</remarks>
    private static int ApplyPending(IDbConnection conn, IDbTransaction tx, string targetId, Func<string, bool> isBusy,
        long? pushWatermark, long nowUnix, out bool heldBusy, out int copiesScrubbed, out int labelTextsScrubbed)
    {
        var moved = 0;
        heldBusy = false;
        copiesScrubbed = 0;
        labelTextsScrubbed = 0;
        // W9D madde 20 (W8D inceleme K2): hedefin silinmişliği bir kez okunur. Taşıma yine her kaynakta hedefin taze hâlini okur
        // (RekeyCore, damga kuralı).
        var targetPurgedAt = ReadById(conn, tx, targetId)?.PurgedAt;
        var held = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var due = new List<Row>();
            foreach (var (fromId, toId) in conn.Query<(string FromId, string ToId)>(
                         CustomerIdSql.PendingResolvingTo("@id"), new { id = targetId }, tx).ToList())
            {
                if (held.Contains(fromId) || ReadResolved(conn, tx, toId)?.Id != targetId) continue;
                var from = ReadById(conn, tx, fromId);
                if (from is null || from.Id == targetId) DeletePending(conn, tx, fromId);
                else due.Add(from);
            }
            if (due.Count == 0) return moved;
            if (targetPurgedAt is { } purgedAt && due.Any(r => r.PurgedAt is null))
            {
                // W9D madde 20 (R4-2 bütün yollarda): silinmiş hedefin silinmemiş kaynağı tutma kararından ÖNCE silme kuralıyla boşalır
                // (ScrubIfPurgedTarget'ın yerel hedef kuralı, zinciriyle); tutulsaydı kişisel verisiyle yeniden gönderilirdi.
                var (scrubbedRows, scrubbedLabels) = CustomerRepository.ScrubPendingCopiesOf(conn, tx, targetId, purgedAt);
                copiesScrubbed += scrubbedRows;
                labelTextsScrubbed += scrubbedLabels;
                due = due.Select(r => ReadById(conn, tx, r.Id)!).ToList();
            }

            foreach (var from in due.OrderBy(r => r.SyncSeq).ThenBy(r => r.Id, StringComparer.Ordinal))
            {
                var purged = from.PurgedAt is not null;
                var busy = isBusy(from.Id) || isBusy(targetId);
                var unpushed = !purged && (pushWatermark is not { } watermark || from.SyncSeq > watermark);
                if (busy || unpushed)
                {
                    // W8D madde 31 (R4-1): tutulan silinmemiş kaynak her durumda yeniden gönderime konur — filigranın üstünde
                    // görünse de araya giren bir gönderim onu götürmüş, yanıtı hedefi bulamamış olabilir (özet).
                    if (!purged) CustomerSyncSeq.Bump(conn, tx, from.Id);
                    heldBusy |= busy;
                    held.Add(from.Id);
                    continue;
                }
                var (rows, labels) = RekeyCore(conn, tx, from, ReadById(conn, tx, targetId)!, nowUnix);
                copiesScrubbed += rows;
                labelTextsScrubbed += labels;
                moved++;
            }
        }
    }

    /// <summary>
    /// Göç 055: kaynağın bekleyen yönlendirmesi; aynı kaynağın yeni kararı eskisinin yerine geçer (akışın son hâli). Aynı işlemde:
    /// <list type="bullet">
    /// <item>Kaynağın yerel kimliği emekliye ayrılır (<see cref="RetireIdentity"/>, bütün dal düzeltmesi madde 30): kopya olduğu
    /// bilinen satır hiçbir asıl kaydın kimlik sahibi sayılmaz.</item>
    /// <item>Hedef, silme kararı daha önce inmiş ve yerelde açılmamış bir asıl kayıtsa ya da yerelde silinmiş bir asıl kayıtsa (taşıma
    /// ertelendi; W8D madde 32) kaynak (ve zinciri) silme kuralıyla boşalır (<see cref="ScrubIfPurgedTarget"/>, madde 31).</item>
    /// </list>
    /// </summary>
    /// <returns>Boşaltmanın sayıları (<see cref="ScrubIfPurgedTarget"/>); çağıran public yol dışarı verir (madde 72).</returns>
    private static (int Rows, int Labels) UpsertPending(IDbConnection conn, IDbTransaction tx, Row from, string toId, long nowUnix)
    {
        conn.Execute(@"INSERT INTO CustomerPendingRedirect (FromId, ToId, At) VALUES (@fromId, @toId, @now)
                       ON CONFLICT(FromId) DO UPDATE SET ToId = excluded.ToId, At = excluded.At",
            new { fromId = from.Id, toId, now = nowUnix }, tx);
        RetireIdentity(conn, tx, from);
        return ScrubIfPurgedTarget(conn, tx, toId);
    }

    private static void DeletePending(IDbConnection conn, IDbTransaction tx, string fromId)
        => conn.Execute("DELETE FROM CustomerPendingRedirect WHERE FromId = @fromId", new { fromId }, tx);

    /// <summary>
    /// Bütün dal düzeltmesi madde 30 (T19W inceleme K2, KVKK): bekleyen yönlendirmeli kopyanın yerel kimliği emekliye ayrılır. Kopya
    /// kendi yazımını korusaydı akışta asıl kaydından önce inen ve o yazımı taşıyan BAŞKA bir asıl kayıt (eski yazımla kayıtlı gerçek
    /// öbür hesap, spec §11) onu kimlik sahibi sayıp alırdı (<see cref="ReadHolders"/>): asıl kaydın kişisinin birimleri, etiketi,
    /// dosyası ve ödeme işi o kayda geçer, sunucuya ve bütün bilgisayarlara yayılırdı. Kullanıcı adı <c>"&lt;ad&gt;#&lt;Id&gt;"</c>
    /// olur (<see cref="CustomerIdentity.RetiredUsernameOf"/>), kimlik anahtarı aynı ifadede ondan yazılır (U6). Satırın Id'sini
    /// taşıdığı için tekil indekse (<c>UX_Customer_Platform_Username</c>) çarpmaz ve gelen hiçbir adla, anahtarla ya da mezar taşıyla
    /// eşleşmez: o asıl kayıt ayrı satır olarak eklenir, sohbet ve form eski yazımı ayrı müşteri sayar (yönlendirme uygulanmış gibi,
    /// S5). Önek (en çok sunucu sınırına sığan kadarı) operatörün araması için kalır. Kilit altında: damga ve SyncSeq yazılmaz.
    /// Silme kararı kopyayı bekleyen satırından bulur; kopya hedef inince bugünkü yolla taşınır (<see cref="RekeyCore"/>). Tekrarı
    /// zararsız: zaten emekli ad değişmez.
    /// <para><b>Emekli ad yalnız yerel bir işarettir</b> (<see cref="CustomerIdentity.UnretiredUsernameOf"/>): gönderim özgün adı
    /// götürür (<see cref="GetForPush"/>; sunucu var olan Id'nin adını zaten yok sayar, Id'yi bilmeyen sunucuya da doğru ad gider),
    /// gösterim (liste, kart, giden ödeme mesajı) özgün adı basar, silme kararının YouTube tanıtıcı köprüsü kopyayı özgün adıyla
    /// bulur (<see cref="CustomerRepository.RecordPurge(string, string, long, out bool, out int, string)"/>, R12-D01).</para>
    /// </summary>
    private static void RetireIdentity(IDbConnection conn, IDbTransaction tx, Row from)
    {
        var retired = CustomerIdentity.RetiredUsernameOf(from.Username, from.Id);
        if (string.Equals(retired, from.Username, StringComparison.Ordinal)) return;
        conn.Execute("UPDATE Customer SET Username = @retired, IdentityKey = @key WHERE Id = @id",
            new { retired, key = CustomerIdentity.KeyOrNull(retired), id = from.Id }, tx);
    }

    /// <summary>Göç 055, madde 31: yerelde açılmamış silinmiş asıl kaydın Id'si ve sunucunun silme anı (ilk tarih korunur).</summary>
    private static void RememberPurgedCanonical(IDbConnection conn, IDbTransaction tx, string id, long purgedAtUnix)
        => conn.Execute(@"INSERT INTO CustomerPurgedCanonical (Id, PurgedAt) VALUES (@id, @purgedAtUnix)
                          ON CONFLICT(Id) DO UPDATE SET PurgedAt = MIN(CustomerPurgedCanonical.PurgedAt, excluded.PurgedAt)",
            new { id, purgedAtUnix }, tx);

    /// <summary>
    /// Bütün dal düzeltmesi madde 31 (T19W inceleme K7, KVKK): kopya, silme kararı ondan ÖNCE inmiş ve yerelde açılmamış bir asıl
    /// kayda (<see cref="RememberPurgedCanonical"/>) bağlandıysa, bağlandığı işlemde onu ve zincirini silme kuralıyla boşaltır
    /// (<see cref="CustomerRepository.ScrubPendingCopiesOf"/>: kişisel alanlar, ayar açıkken etiket metni; kopyanın yazımına mezar
    /// taşı yazılmaz). Sunucu sırasına güvenilmez: karar bağlamadan önce de sonra da inse kopya boşalır.
    /// <para><b>Hedef yereldeyse (W8D madde 32, w8 inceleme R4-2):</b> silinmemişse bir şey yapmaz. Silinmişse (<c>PurgedAt</c>
    /// dolu) aynı kural, <c>PurgedAt</c> olarak hedefinki. Buraya taşıması ertelenen kopya gelir (gönderilmemiş, partiden sonra
    /// değişmiş ya da ödeme akışında; <see cref="UpsertPending"/>): taşımayı gönderimin yanıtı ya da kiranın bitişi yapacaktı, o arada
    /// silinmiş kişinin verisi yerelde durur, meşgul dalında her gönderimle yeniden tele çıkardı. Bekleyenleri yerel hedefe yönelten
    /// zincir yönlendirmesi de gelir (<see cref="ApplyFeedRedirect(string, string, long, long, out int, out int)"/>): hemen ardından
    /// taşınamayanlar da boş kalır. Boşalan kopya silinmiş sayılır, gönderilmez (C6); silinmiş kaynak filigrana bakılmadan taşınır
    /// (<see cref="ApplyPending"/>). Meşgul olmayan ertelenen dallar (gönderilmemiş, partiden sonra değişmiş) onu boşalttıkları
    /// işlemde taşır (W9D madde 19). Meşgul dalda bekleyen satırı kalır, taşımayı yerel bakım yapar (<see cref="ApplyStrandedPending"/>;
    /// kira bakım anında sürüyorsa hedef sonraki turlarda yalnız kendisi için yeniden denenir). Kalan takılma: bakım bu süreçte
    /// bittikten sonra meşgul dalda bağlanan kopyanın birleşmesi bir sonraki süreç açılışına kalır (kopya boş ve gönderilmez). Hemen
    /// taşınan kopya buraya gelmez: taşıma silinmiş asıl kayda kişisel veri taşımaz (<see cref="RekeyCore"/>).</para>
    /// </summary>
    /// <returns>Bu çağrıyla boşalan kopya sayısı (zaten silinmiş kopya sayılmaz) ve metni boşalan etiket sayısı; hiçbir şey
    /// yapmadıysa (0, 0). Bütün dal düzeltmesi madde 72: sayılar atılmaz, public yol çağırana verir — geç bağlanan kopyanın KVKK
    /// boşaltması çekiş turunun günlüğünde (kendi satırında, W7I inceleme K3) ya da gönderim servisinin günlüğünde görünür.</returns>
    private static (int Rows, int Labels) ScrubIfPurgedTarget(IDbConnection conn, IDbTransaction tx, string targetId)
    {
        if (ReadResolved(conn, tx, targetId) is { } local)
            return local.PurgedAt is { } localAt ? CustomerRepository.ScrubPendingCopiesOf(conn, tx, local.Id, localAt) : (0, 0);
        var purgedAt = conn.ExecuteScalar<long?>("SELECT PurgedAt FROM CustomerPurgedCanonical WHERE Id = @targetId",
            new { targetId }, tx);
        return purgedAt is { } at ? CustomerRepository.ScrubPendingCopiesOf(conn, tx, targetId, at) : (0, 0);
    }

    /// <summary>
    /// Kopyadan taşınan (kural 6, U3): damgalı birimler + beyan olamayan birimlerin damgasız
    /// değerleri (doldurma). Beyan olabilen damgasız birimler (takma ad, adres bloğu, telefon —
    /// istemcide FullName beyan değildir, C3) taşınmaz: kopyanın geçici kökenli olup olmadığı
    /// istemcide bilinemez (S19) ve sıradan kopyanınki sunucuda zaten birleşti (U3). Silinmiş
    /// kopyanın boşaltılmış kişisel birimleri hiç (S15). GUID olmayan Id'li satır hiç gönderilmedi
    /// ve geçici kökenli olamaz: hepsi (U3b).
    /// </summary>
    private static CustomerSyncState Carried(Row r)
    {
        var s = r.ToState();
        if (r.PurgedAt is not null) return s.WithoutShopperClaims(claims: null).WithoutScrubbedUnits();
        if (!Guid.TryParseExact(r.Id, "N", out _)) return s;
        return s.WithoutShopperClaims(claims: null);
    }

    /// <summary>U12: taşınan/dönüştürülen Id'nin yeni adresi — taşımayla aynı işlemde. Zincir
    /// kısaltılır (from'a yönlenenler to'ya); canlı Id hiçbir zaman yönlendirme kaynağı değildir.</summary>
    private static void RecordRedirect(IDbConnection conn, IDbTransaction tx, string fromId, string toId, long nowUnix)
    {
        var p = new { fromId, toId, now = nowUnix };
        conn.Execute(@"INSERT INTO CustomerRedirect (FromId, ToId, At) VALUES (@fromId, @toId, @now)
                       ON CONFLICT(FromId) DO UPDATE SET ToId = excluded.ToId, At = excluded.At", p, tx);
        conn.Execute("UPDATE CustomerRedirect SET ToId = @toId WHERE ToId = @fromId", p, tx);
        conn.Execute("DELETE FROM CustomerRedirect WHERE FromId = @toId", p, tx);
    }

    /// <summary>U13: ödeme akışı yüzünden ertelenen satırı yeniden gönderime koyar — gönderimin
    /// yanıtı yönlendirmeyi yeniden getirir (S7). "Meşgul" kararını veren AYNI işlemde, küme
    /// kilidi altında (inceleme M-2): ayrı bir işlem kararla arasında kaybolabilir (çökme) ya da
    /// o arada taşınmış bir satıra yazardı. SyncSeq hiçbir tetikleyici listesinde değil; kilit
    /// satırı bu açık ilerletmeyi engellemez.</summary>
    private static void RequeueInScope(SyncApplyScope scope, string id)
    {
        CustomerSyncSeq.Bump(scope.Connection, scope.Transaction, id);
        scope.Commit();
    }

    /// <summary>Kimlik sahipleri: aynı platform (harf duyarsız) + aynı kimlik anahtarı.
    /// Anahtarı eksik kalmış satır (U6) tekil indeksle çakışmasın diye birebir ad da aranır.
    /// <para>Sunucudaki kopyanın anahtarı her zaman asılınkiyle aynı değildir: yazım düzeltmesinde
    /// (sunucu spec'i 2026-12-22 §9) ve "@" ikizi birleştirmesinde kopya kendi yazımını korur. Böyle
    /// bir kopyanın yerel satırı asıl kaydın kimlik sahibi DEĞİLDİR: asıl kayıt inince kimlik yoluyla
    /// taşınmaz, satış taslağını bekletmez; yalnız kendi yönlendirmesiyle (<see cref="ApplyFeedRedirect"/>,
    /// <see cref="RekeyToLocal"/>) Id'den taşınır. U4'ün "asıl kayıt gelince kimlik sahibi olarak taşınır"
    /// yedeği bu satıra işlemediği için taşınamayan yönlendirme yerelde bekletilir (göç 055) ve asıl kayıt
    /// sunucu Id'siyle açılınca aynı işlemde uygulanır (kopya o an gönderilmemiş ya da ödeme akışındaysa
    /// taşımayı gönderimin yanıtı yapar); asıl kaydın silme kararı da bekleyen kopyaya ulaşır
    /// (<see cref="CustomerRepository.RecordPurge(string, string, long, out bool, out int, string)"/>,
    /// <see cref="ApplyPurgedCanonical"/>). Asıl kaydın akıştaki son hâli yönlendirmeden sonra
    /// gelse de (düzeltmeden sonra yeniden yazıldı ya da silindi) kopya yerelde öksüz kalmaz (plan Görev 19
    /// ek birimi).</para>
    /// <para><b>Bekleyen kopya kimlik sahibi değildir (bütün dal düzeltmesi madde 30, KVKK; T19W inceleme K2 kapandı):</b>
    /// bekleyen yönlendirmesi olan satır kopya olduğu bilinen satırdır, hangi asıl kayıt gelirse gelsin sahip sayılmaz. Sayılsaydı
    /// akışta R'den önce inen ve T'nin yazımını taşıyan BAŞKA bir asıl kayıt (ör. düzeltmeden sonra eski yazımla açılan gerçek
    /// öbür hesap, spec §11) T'yi alır: R'nin kişisinin birimleri, etiketi, dosyası ve ödeme işi o kayda geçer, sunucuya ve bütün
    /// bilgisayarlara yayılırdı. Bekleyen satır yazılırken T'nin yerel kimliği emekliye ayrıldığı için (<see cref="RetireIdentity"/>)
    /// adı ve anahtarı burada zaten eşleşmez, o asıl kayıt tekil indekse çarpmadan ayrı satır olarak eklenir. Sorgu ayrıca
    /// bekleyen kaynakları dışlar: kural adın emekliliğine bağlı kalmaz (emekli olmamış bekleyen bir kaynak sessizce taşınmaz,
    /// birebir aynı adda ekleme tekil indekse çarpar).</para></summary>
    private static List<Row> ReadHolders(IDbConnection conn, IDbTransaction tx, string platform, string username, string excludeId)
    {
        const string notPending = " AND Id NOT IN (SELECT FromId FROM CustomerPendingRedirect)";
        var byKey = conn.Query<Row>(
            $"SELECT {Columns} FROM Customer WHERE Platform = @platform COLLATE NOCASE AND IdentityKey = @key AND Id <> @excludeId"
            + notPending,
            new { platform, key = CustomerIdentity.KeyOrNull(username), excludeId }, tx);
        var exact = conn.Query<Row>(
            $"SELECT {Columns} FROM Customer WHERE Platform = @platform AND Username = @username AND Id <> @excludeId" + notPending,
            new { platform, username, excludeId }, tx);
        return byKey.Concat(exact).GroupBy(r => r.Id).Select(g => g.First()).ToList();
    }

    private static Row? ReadById(IDbConnection conn, IDbTransaction tx, string id)
        => conn.QuerySingleOrDefault<Row>($"SELECT {Columns} FROM Customer WHERE Id = @id", new { id }, tx);

    /// <summary>Hedef Id yerelde daha önce taşınmışsa güncel Id'si (U12).</summary>
    private static Row? ReadResolved(IDbConnection conn, IDbTransaction tx, string id)
        => conn.QuerySingleOrDefault<Row>(
            $"SELECT {Columns} FROM Customer WHERE Id = {CustomerIdSql.Resolve("@id")}", new { id }, tx);

    /// <summary>
    /// <see cref="CustomerReferenceTables"/>'ın bütün satırlarını yeni Id'ye geçirir (yeni bir tablo
    /// Customer'a bağlanırsa O LİSTEYE eklenir; şema koruma testi unutulanı yakalar). GroupId bir
    /// başvuru değildir; CustomerRedirect eski Id'leri tutar, RecordRedirect yazar.
    /// Etiket/kargo yeniden gönderilmez: sunucu kopyanın siparişlerini asıl kayda kendisi taşır
    /// ve kopya Id'sini her uçta çözer (S18).
    /// </summary>
    private static void MoveReferences(IDbConnection conn, IDbTransaction tx, string fromId, string toId, long nowUnix)
    {
        var p = new { fromId, toId, now = nowUnix };
        // U8: UX_PaymentJob_Scope(CustomerId, ScopeKey). Hedefte aynı kapsamda iş varsa
        // kopyanınki miras kapsamına alınır — kişi birleştirmesiyle ORTAK metin
        // (PaymentJobSql.DemoteToLegacy): para taşıyan iş açık kalır (KAPALI olsa bile açılır) ve
        // PaymentRequestService'in miras uzlaştırması kesinleştirir/geri alır; parasız iş
        // kapatılır; asıl kapsam PriorScopeKey'e yazılır (göç 047). Ödeme akışı süren müşteriye
        // buraya hiç gelinmez (U13).
        //
        // Yeni ad 'legacy:{ApplyKey ya da Id}:{Id}' — iş Id'si adı KENDİLİĞİNDEN benzersiz kılar
        // (inceleme I-1). Miras devralması (PaymentJobRepository.AdoptLegacyResult) kapalı
        // 'legacy:K' işini yerinde bırakıp K'yi kapsam işine taşır; o iş 'legacy:K' adını alsaydı
        // kopyanın kendi kapalı işine çarpar, taşıma her turda düşer ve kimlik kalıcı bölünürdü.
        // Sunucuya SaleScope olarak giderse 72 karakter (sunucu sınırı 128).
        conn.Execute(PaymentJobSql.DemoteToLegacy + @"
             WHERE CustomerId = @fromId
               AND EXISTS (SELECT 1 FROM PaymentJob t
                           WHERE t.CustomerId = @toId AND t.ScopeKey = PaymentJob.ScopeKey)", p, tx);
        // Tablo adları sabit listeden (kullanıcı girdisi değil).
        foreach (var table in CustomerReferenceTables)
            conn.Execute($"UPDATE {table} SET CustomerId = @toId WHERE CustomerId = @fromId", p, tx);
    }

    /// <summary>Yerel toplamlar (taşınmayan alanlar): ilk/son görülme genişler, avatar boşsa alınır —
    /// hedef SİLİNMEMİŞSE (inceleme M-1, KVKK): avatar kişisel veridir, silinmiş kayda geri gelmez.
    /// Etiket sayısı ve ciro iki sayacın toplamı DEĞİL: referanslar taşındıktan SONRA çağrılır ve
    /// hedefin toplamını taşınan etiketler dahil etiketlerden türetir (spec 2026-10-13 §6.1), kapsamın
    /// bağlantısında (U17). Toplamlar kişisel veri değildir; silinmiş kayıtta da türetilir.</summary>
    private static void AddAggregates(IDbConnection conn, IDbTransaction tx, string toId,
        IReadOnlyCollection<Row> sources, bool includeSeen)
    {
        conn.Execute(@"
            UPDATE Customer SET
                FirstSeenAt        = CASE WHEN @includeSeen = 1 THEN MIN(FirstSeenAt, @first) ELSE FirstSeenAt END,
                LastSeenAt         = CASE WHEN @includeSeen = 1 THEN MAX(LastSeenAt, @last) ELSE LastSeenAt END,
                AvatarUrl          = CASE WHEN PurgedAt IS NULL THEN COALESCE(AvatarUrl, @avatar) ELSE AvatarUrl END
            WHERE Id = @toId",
            new
            {
                toId,
                includeSeen = includeSeen ? 1 : 0,
                first = sources.Min(s => s.FirstSeenAt),
                last = sources.Max(s => s.LastSeenAt),
                avatar = sources.Select(s => s.AvatarUrl).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)),
            }, tx);
        CustomerAggregateSql.Recompute(conn, tx, new[] { toId });
    }

    /// <summary>Kilit SyncSeq tetikleyicisini susturduğu için taşımadan ve dönüştürmeden sonra
    /// açıkça: asıl kayda taşınan birimler (kopyanın son gönderimden sonraki düzenlemesi dahil)
    /// gönderilsin.</summary>
    private static void BumpSyncSeq(IDbConnection conn, IDbTransaction tx, string id)
        => CustomerSyncSeq.Bump(conn, tx, id);   // C1 incelemesi: silinmeye dayanıklı sayaç (MAX+1 değil)

    /// <summary>Sunucu satırını ekler: boş satıra <see cref="CustomerUnitMerge"/> uygulanmış
    /// hâli (damgalı birim damgasıyla, damgasız birim damgasız; takma ad gerçek ad sayılmaz).
    /// Ardından KVKK mezar taşı engeli (R11-D01 — satır açan her yol) ve canlı Id'nin
    /// yönlendirme kaydının silinmesi (U12).</summary>
    private static void InsertFromServer(IDbConnection conn, IDbTransaction tx, ServerCustomer c,
        long firstSeenAt, long lastSeenAt)
    {
        var s = new CustomerSyncState { Username = c.Username };
        CustomerUnitMerge.Apply(s, c.Fields);
        var p = new DynamicParameters(FieldParams(c.Id, s));
        p.Add("Platform", c.Platform);
        p.Add("Username", c.Username);
        // U6: Username'i yazan ifade kimlik anahtarını da yazar (boş ad → NULL).
        p.Add("IdentityKey", CustomerIdentity.KeyOrNull(c.Username));
        p.Add("FirstSeenAt", firstSeenAt);
        p.Add("LastSeenAt", lastSeenAt);
        conn.Execute(@"
            INSERT INTO Customer
              (Id, Platform, Username, IdentityKey, AvatarUrl, FirstSeenAt, LastSeenAt,
               TotalLabelsPrinted, TotalAmount,
               FullName, FullNameChangedAt, DisplayName, DisplayNameChangedAt,
               GroupId, GroupIdChangedAt,
               Address, City, District, AddressChangedAt,
               RecipientPaysActive, RecipientPaysChangedAt,
               Phone, PhoneChangedAt, Email, EmailChangedAt, Tckn, TcknChangedAt,
               WhatsAppConsent, WhatsAppConsentChangedAt, SmsConsent, SmsConsentChangedAt,
               IsBlacklisted, BlacklistReason, BlacklistedAt, BlacklistChangedAt,
               Notes, NotesChangedAt,
               InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared, InvoiceAddressSameAsShipping,
               InvoiceCity, InvoiceDistrict, InvoiceAddress, InvoiceChangedAt)
            VALUES
              (@Id, @Platform, @Username, @IdentityKey, NULL, @FirstSeenAt, @LastSeenAt,
               0, 0,
               @FullName, @FullNameChangedAt, @DisplayName, @DisplayNameChangedAt,
               @GroupId, @GroupIdChangedAt,
               @Address, @City, @District, @AddressChangedAt,
               @RecipientPaysActive, @RecipientPaysChangedAt,
               @Phone, @PhoneChangedAt, @Email, @EmailChangedAt, @Tckn, @TcknChangedAt,
               @WhatsAppConsent, @WhatsAppConsentChangedAt, @SmsConsent, @SmsConsentChangedAt,
               @IsBlacklisted, @BlacklistReason, @BlacklistedAt, @BlacklistChangedAt,
               @Notes, @NotesChangedAt,
               @InvoiceTitle, @InvoiceTaxNumber, @InvoiceTaxOffice, @InvoiceEInvoiceDeclared, @InvoiceAddressSameAsShipping,
               @InvoiceCity, @InvoiceDistrict, @InvoiceAddress, @InvoiceChangedAt)", p, tx);
        conn.Execute(CustomerRepository.ScrubIfTombstonedSql, new { id = c.Id }, tx);
        // U12: sunucu daha önce yerelde taşınmış bir Id'yi asıl kayıt olarak indirdi — Id yeniden
        // canlı; canlı Id yönlendirme kaynağı olamaz (yoksa çözüm onu başka satıra götürürdü).
        conn.Execute("DELETE FROM CustomerRedirect WHERE FromId = @id", new { id = c.Id }, tx);
    }

    /// <summary>Birimleri damgalarıyla AÇIKÇA yazar. Kilit altında olduğu için hiçbir
    /// damga tetikleyicisi çalışmaz; silinmiş satıra SQL düzeyinde de yazılmaz. Fatura bloğu
    /// birim kuralının sonucuyla olduğu gibi (sunucunun değeri; yerel kırpma ya da normalleştirme yok —
    /// <see cref="CustomerUnitMerge"/> sunucunun yazdığına yakınsar).</summary>
    private static void WriteFields(IDbConnection conn, IDbTransaction tx, string id, CustomerSyncState s)
        => conn.Execute(@"
            UPDATE Customer SET
                FullName = @FullName, FullNameChangedAt = @FullNameChangedAt,
                DisplayName = @DisplayName, DisplayNameChangedAt = @DisplayNameChangedAt,
                GroupId = @GroupId, GroupIdChangedAt = @GroupIdChangedAt,
                Address = @Address, City = @City, District = @District, AddressChangedAt = @AddressChangedAt,
                RecipientPaysActive = @RecipientPaysActive, RecipientPaysChangedAt = @RecipientPaysChangedAt,
                Phone = @Phone, PhoneChangedAt = @PhoneChangedAt,
                Email = @Email, EmailChangedAt = @EmailChangedAt,
                Tckn = @Tckn, TcknChangedAt = @TcknChangedAt,
                WhatsAppConsent = @WhatsAppConsent, WhatsAppConsentChangedAt = @WhatsAppConsentChangedAt,
                SmsConsent = @SmsConsent, SmsConsentChangedAt = @SmsConsentChangedAt,
                IsBlacklisted = @IsBlacklisted, BlacklistReason = @BlacklistReason,
                BlacklistedAt = @BlacklistedAt, BlacklistChangedAt = @BlacklistChangedAt,
                Notes = @Notes, NotesChangedAt = @NotesChangedAt,
                InvoiceTitle = @InvoiceTitle, InvoiceTaxNumber = @InvoiceTaxNumber, InvoiceTaxOffice = @InvoiceTaxOffice,
                InvoiceEInvoiceDeclared = @InvoiceEInvoiceDeclared,
                InvoiceAddressSameAsShipping = @InvoiceAddressSameAsShipping,
                InvoiceCity = @InvoiceCity, InvoiceDistrict = @InvoiceDistrict, InvoiceAddress = @InvoiceAddress,
                InvoiceChangedAt = @InvoiceChangedAt
            WHERE Id = @Id AND PurgedAt IS NULL", FieldParams(id, s), tx);

    private static object FieldParams(string id, CustomerSyncState s) => new
    {
        Id = id,
        s.FullName, s.FullNameChangedAt, s.DisplayName, s.DisplayNameChangedAt,
        s.GroupId, s.GroupIdChangedAt,
        s.Address, s.City, s.District, s.AddressChangedAt,
        RecipientPaysActive = s.RecipientPaysActive ? 1 : 0, s.RecipientPaysChangedAt,
        s.Phone, s.PhoneChangedAt, s.Email, s.EmailChangedAt, s.Tckn, s.TcknChangedAt,
        WhatsAppConsent = s.WhatsAppConsent ? 1 : 0, s.WhatsAppConsentChangedAt,
        SmsConsent = s.SmsConsent ? 1 : 0, s.SmsConsentChangedAt,
        IsBlacklisted = s.IsBlacklisted ? 1 : 0, s.BlacklistReason, s.BlacklistedAt, s.BlacklistChangedAt,
        s.Notes, s.NotesChangedAt,
        s.InvoiceTitle, s.InvoiceTaxNumber, s.InvoiceTaxOffice,
        InvoiceEInvoiceDeclared = Bit(s.InvoiceEInvoiceDeclared),
        InvoiceAddressSameAsShipping = Bit(s.InvoiceAddressSameAsShipping),
        s.InvoiceCity, s.InvoiceDistrict, s.InvoiceAddress, s.InvoiceChangedAt,
    };

    /// <summary>Fatura bloğu bayrağının kolon değeri: 0/1, boş bayrak NULL (okunuşu <see cref="CustomerRepository.Flag"/>).</summary>
    private static int? Bit(bool? value) => value is null ? null : value.Value ? 1 : 0;

    /// <summary>Dapper ara sınıfı: SQLite INTEGER → long (CustomerRepository.Row deseni).</summary>
    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Platform { get; set; } = "";
        public string Username { get; set; } = "";
        public long FirstSeenAt { get; set; }
        public long LastSeenAt { get; set; }
        public long SyncSeq { get; set; }
        public long? PurgedAt { get; set; }
        public long TotalLabelsPrinted { get; set; }
        public decimal TotalAmount { get; set; }
        public string? AvatarUrl { get; set; }
        public string? FullName { get; set; }
        public long? FullNameChangedAt { get; set; }
        public string? DisplayName { get; set; }
        public long? DisplayNameChangedAt { get; set; }
        public string? GroupId { get; set; }
        public long? GroupIdChangedAt { get; set; }
        public string? Address { get; set; }
        public string? City { get; set; }
        public string? District { get; set; }
        public long? AddressChangedAt { get; set; }
        public long RecipientPaysActive { get; set; }
        public long? RecipientPaysChangedAt { get; set; }
        public string? Phone { get; set; }
        public long? PhoneChangedAt { get; set; }
        public string? Email { get; set; }
        public long? EmailChangedAt { get; set; }
        public string? Tckn { get; set; }
        public long? TcknChangedAt { get; set; }
        public long WhatsAppConsent { get; set; }
        public long? WhatsAppConsentChangedAt { get; set; }
        public long SmsConsent { get; set; }
        public long? SmsConsentChangedAt { get; set; }
        public long IsBlacklisted { get; set; }
        public string? BlacklistReason { get; set; }
        public long? BlacklistedAt { get; set; }
        public long? BlacklistChangedAt { get; set; }
        public string? Notes { get; set; }
        public long? NotesChangedAt { get; set; }
        public string? InvoiceTitle { get; set; }
        public string? InvoiceTaxNumber { get; set; }
        public string? InvoiceTaxOffice { get; set; }
        public long? InvoiceEInvoiceDeclared { get; set; }
        public long? InvoiceAddressSameAsShipping { get; set; }
        public string? InvoiceCity { get; set; }
        public string? InvoiceDistrict { get; set; }
        public string? InvoiceAddress { get; set; }
        public long? InvoiceChangedAt { get; set; }

        public CustomerSyncState ToState() => new()
        {
            Username = Username, PurgedAt = PurgedAt,
            FullName = FullName, FullNameChangedAt = FullNameChangedAt,
            DisplayName = DisplayName, DisplayNameChangedAt = DisplayNameChangedAt,
            GroupId = GroupId, GroupIdChangedAt = GroupIdChangedAt,
            Address = Address, City = City, District = District, AddressChangedAt = AddressChangedAt,
            RecipientPaysActive = RecipientPaysActive == 1, RecipientPaysChangedAt = RecipientPaysChangedAt,
            Phone = Phone, PhoneChangedAt = PhoneChangedAt,
            Email = Email, EmailChangedAt = EmailChangedAt,
            Tckn = Tckn, TcknChangedAt = TcknChangedAt,
            WhatsAppConsent = WhatsAppConsent == 1, WhatsAppConsentChangedAt = WhatsAppConsentChangedAt,
            SmsConsent = SmsConsent == 1, SmsConsentChangedAt = SmsConsentChangedAt,
            IsBlacklisted = IsBlacklisted == 1, BlacklistReason = BlacklistReason,
            BlacklistedAt = BlacklistedAt, BlacklistChangedAt = BlacklistChangedAt,
            Notes = Notes, NotesChangedAt = NotesChangedAt,
            // Bayraklar masaüstünün tek okunuşuyla (göç 056'nın damga ölçütü buna bağlı).
            InvoiceTitle = InvoiceTitle, InvoiceTaxNumber = InvoiceTaxNumber, InvoiceTaxOffice = InvoiceTaxOffice,
            InvoiceEInvoiceDeclared = CustomerRepository.Flag(InvoiceEInvoiceDeclared),
            InvoiceAddressSameAsShipping = CustomerRepository.Flag(InvoiceAddressSameAsShipping),
            InvoiceCity = InvoiceCity, InvoiceDistrict = InvoiceDistrict, InvoiceAddress = InvoiceAddress,
            InvoiceChangedAt = InvoiceChangedAt,
        };
    }
}
