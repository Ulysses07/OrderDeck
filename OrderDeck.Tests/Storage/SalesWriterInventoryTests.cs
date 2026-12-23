using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Dapper;
using FluentAssertions;
using OrderDeck.Core.Storage;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Şema koruma testi (spec 2026-10-13 §3.2, §10.3): Label, Shipment ve StreamSession'a yazan HER SQL
/// burada listelidir; her satırın notu yazımın 049 tetikleyicileri karşısındaki anlamını söyler
/// (kuyruğa alma, ABORT, kilit). Liste dışı bir yazım test düşürür — desen
/// <c>CustomerSyncRepositoryTests.Customera_baslanan_her_tablo_tasimada_ele_alinir</c>.
///
/// <para><b>Neden:</b> kuyruğa alma tetikleyicisi unutulan <c>SyncedAt = NULL</c>'u telafi eder, ABORT
/// tetikleyicileri unutulmuş bir yolu görünür hataya çevirir; ama yeni bir yazımın mod On'da hangi
/// tetikleyiciye takılacağını ve canlı yolu kırıp kırmayacağını yazan düşünmeli. W1'in sonraki her
/// görevi (v2 yanıtı, geri doldurma, Y5'in yerel yolu …) bu listeyi günceller.</para>
///
/// <para>W2-07: bekleyen satış komutu tabloları (<c>PendingSalesCommand</c>, <c>PendingSalesCommandLabel</c>) da
/// listededir. Tetikleyicileri yok, ama satırları örtüyü (kuyruk ve kalıntı teklifi) ve görülen kipi
/// (<c>GetSeenMode</c>) belirler: mod Off'ta satır doğuran ya da örtüyü komut sonuçlanmadan kaldıran yeni bir yazım
/// burada görünmeli.</para>
///
/// <para>Tarama OrderDeck.Core ve OrderDeck.App'teki .cs dosyalarında BÜYÜK harfli SQL fiillerini arar
/// (depodaki SQL büyük harfle yazılır; küçük harfli düzyazı yorumlar eşleşmez). Yalnız yorum
/// satırları atlanır. Dinamik tablo adı (<c>UPDATE {table}</c>) hangi tabloya yazdığı bilinmediği
/// için her zaman listelenir.</para>
/// </summary>
public sealed class SalesWriterInventoryTests
{
    private sealed record Writer(string File, string Member, string Statement, int Count, string[] Triggers, string Note);

    private const string LabelRepo = "OrderDeck.Core/Storage/Repositories/LabelRepository.cs";
    private const string SessionRepo = "OrderDeck.Core/Storage/Repositories/SessionRepository.cs";
    private const string ShipmentRepo = "OrderDeck.Core/Storage/Repositories/ShipmentRepository.cs";
    private const string CustomerSyncRepo = "OrderDeck.Core/Storage/Repositories/CustomerSyncRepository.cs";
    private const string AdjusterFile = "OrderDeck.Core/Sales/ShipmentAmountAdjuster.cs";
    private const string DerivationFile = "OrderDeck.Core/Sales/ShipmentAmountDerivation.cs";
    private const string PushApplyFile = "OrderDeck.Core/Sales/SalesPushApply.cs";
    private const string BackfillRepo = "OrderDeck.Core/Storage/Repositories/SalesBackfillRepository.cs";
    private const string FeedRepo = "OrderDeck.Core/Storage/Repositories/SalesFeedRepository.cs";
    private const string CustomerRepo = "OrderDeck.Core/Storage/Repositories/CustomerRepository.cs";
    private const string PendingRepo = "OrderDeck.Core/Storage/Repositories/PendingSalesCommandRepository.cs";
    private const string StateRepo = "OrderDeck.Core/Storage/Repositories/SalesSyncStateRepository.cs";

    private static readonly string[] LabelUnit = ["TR_Label_Enqueue", "TR_Label_ServerAuthority_U"];

    private static readonly Writer[] Inventory =
    [
        new(LabelRepo, "Insert", "INSERT INTO Label", 1, ["TR_Label_ServerAuthority_I"],
            "Oluşum. SyncedAt NULL doğar (kuyrukta). Authority='server' oturuma yerel ekleme düşer; o oturuma ekleme komut ya da akışla, kilit altında gelir."),
        new(LabelRepo, "ConfirmTentativeBackups", "UPDATE Label", 1, LabelUnit,
            "Yedek birimi. Revision+1 ile gönderim ve stok damgalarını, bekleme lisansını sıfırlar; yerleşik düşümü StockInReplica'ya saklar. Kuyruğa alma tetikleyicisi etkisiz, çift artış yok. Sunucu otoritesinde düşer."),
        new(LabelRepo, "MarkCancelled", "UPDATE Label", 1, LabelUnit,
            "İptal birimi. Revision+1 ile StockSyncedAt ve StockWaitLicenseId alanlarını sıfırlar; yerleşik düşümü StockInReplica'ya saklar. Sunucu otoritesinde düşer."),
        new(LabelRepo, "Uncancel", "UPDATE Label", 1, LabelUnit,
            "İptal birimi (geri alma). Revision+1 ile StockSyncedAt ve StockWaitLicenseId alanlarını sıfırlar; yerleşik düşümü StockInReplica'ya saklar. Sunucu otoritesinde düşer."),
        new(LabelRepo, "MarkPrinted", "UPDATE Label", 1, LabelUnit,
            "Baskı birimi. Revision+1 kendisi yazar, StockSyncedAt'e dokunmaz. Ölü kod (S4 listesi)."),
        new(LabelRepo, "MarkPrintedBatch", "UPDATE Label", 1, LabelUnit,
            "Baskı birimi (048). Revision+1 kendisi yazar, StockSyncedAt'e dokunmaz. Sunucu otoritesinde düşer."),
        new(LabelRepo, "UpdatePriceForCorrection", "UPDATE Label", 1, LabelUnit,
            "Fiyat birimi, koşullu yazım. Revision+1 kendisi yazar. Sunucu otoritesinde düşer."),
        new(LabelRepo, "UpdatePrice", "UPDATE Label", 1, LabelUnit,
            "Fiyat birimi (yedek onayı). Revision+1 kendisi yazar. Sunucu otoritesinde düşer."),
        new(LabelRepo, "MarkSyncedSql", "UPDATE Label", 1, [],
            "Tekil ve toplu onay, kargo bağı dahil. F05 ile ilk stok onayının anı ve lisansı korunur. SyncedAt, StockSyncedAt ve StockWaitLicenseId tetikleyici listelerinde yok, Revision değişmez (DM8)."),
        new(LabelRepo, "MarkSyncedWithServerLinks", "UPDATE Label", 1, [],
            "Mod On'da applied satırın kargo bağı (§5.2, K4): sunucunun bağı yereldekinden farklıysa onayla aynı SyncApplyScope işleminde; TR_Label_ShipmentLink ABORT etmez, TR_Label_Enqueue kuyruğa almaz, Revision değişmez. F05: gönderilen Revision. Mod işlem içinde yeniden denetlenir (mod Off'ta yazmaz)."),
        new(LabelRepo, "CompleteStockWaitsSql", "UPDATE Label", 1, [],
            "Stok beklemesinin kapanışı (S23): yalnız aynı lisansın HasMore=false dönen son stok sayfasının işleminde (StockBalanceRepository.ApplyPage), turun başlangıcı StockSyncedAt + 120'yi geçmişse StockWaitLicenseId NULL. StockSyncedAt, StockInReplica, SyncedAt, Revision ve ürün bağı değişmez. StockWaitLicenseId hiçbir tetikleyici listesinde değil: kuyruğa almaz, Authority='server' oturumda ve her kipte geçer. Sayfa, imleç ve kapanış birlikte geri alınır."),
        new(PushApplyFile, "WriteLabel", "UPDATE Label", 1, [],
            "v2 yanıtının ignored/rejected uygulaması (W1-08, §5.2): current'ın birimleri (ignored'da yok sayılanlar, rejected'da hepsi) ve onay (SyncedAt, StockSyncedAt, StockWaitLicenseId, StockInReplica, ServerVersion), SyncApplyScope işleminde: 049 tetikleyicilerinin hepsi susar — kuyruğa almaz, Revision değişmez (DM8); Authority='server' oturumda ve mod 1'deki kargo bağında da yazar. F05: gönderilen Revision ve SyncedAt IS NULL aynı işlemde okunur; değişmiş satıra hiçbir şey yazılmaz. Oluşum alanları ve CustomerId yazılmaz."),
        new(BackfillRepo, "WriteServerVersions", "UPDATE Label", 1, [],
            "Geri doldurma yanıtının sürümü (W1-09, §4.3): yalnız ServerVersion, tek kısa işlemde; satır okunduğundan beri değişmediyse (Revision) ve sürüm geri gitmiyorsa. ServerVersion hiçbir tetikleyici listesinde değil: kuyruğa almaz, Revision değişmez, her kipte geçer."),
        new(BackfillRepo, "Requeue", "UPDATE Label", 1, [],
            "Birim ayrışmasının onarımı, yerel kazanır (W1-09, §8.2-4): onaylı satırda SyncedAt NULL ve Revision+1, iptal/yedek ayrıştıysa StockSyncedAt ve StockWaitLicenseId NULL, StockInReplica yerleşik düşümü (ayrışmış yerel iptalde 1) alır; bekleyen satırda Revision artmaz. SyncedAt, StockSyncedAt ve Revision hiçbir tetikleyici listesinde değil: ABORT'a varmaz. Yalnız mod Off'ta özgün kopyada (sunucunun localWins'i)."),
        new(BackfillRepo, "StoreReleasedAt", "UPDATE StreamSession", 1, [],
            "Geri doldurma yanıtının devir anı (W1-09, §5.2 mod Off): yalnız ReleasedAt, yerelde boşsa. Authority, SyncedAt ve Revision'a dokunmaz; ReleasedAt hiçbir tetikleyici listesinde değil."),
        new(BackfillRepo, "QueueSessionForHandover", "UPDATE StreamSession", 1, [],
            "Geri doldurmada devri gerçekleşmeyen kendi bitmiş oturumu olağan kuyruğa verir (W1-09, §5.2): yalnız SyncedAt NULL, Revision karşılaştırmalı, Revision artmaz. SyncedAt hiçbir tetikleyici listesinde değil; yalnız Authority='local' satırda."),
        new(SessionRepo, "Insert", "INSERT INTO StreamSession", 1, [],
            "Origin ve Authority varsayılanla 'local' doğar. Ekleme tetikleyicisi yok."),
        new(SessionRepo, "End", "UPDATE StreamSession", 1, ["TR_StreamSession_Enqueue", "TR_StreamSession_ServerAuthority"],
            "EndedAt. Revision+1 kendisi yazar: kuyruğa alma tetikleyicisi etkisiz. Authority='server' oturumda düşer."),
        new(SessionRepo, "MarkSynced", "UPDATE StreamSession", 1, [],
            "Gönderim onayı, F05 karşılaştır-ve-yaz. Tetikleyici dışı."),
        new(SessionRepo, "ApplyRelease", "UPDATE StreamSession", 1, [],
            "Devir yanıtı (W1-07, §5.2): ReleasedAt ve Authority, SyncApplyScope işleminde. İkisi de hiçbir tetikleyici listesinde değil: kuyruğa almaz, Authority='server' satırda da geçer. Authority='server' YALNIZ aynı işlemde okunan Mode = 1 ∧ EndedAt dolu iken; mod Off'ta Authority hiç değişmez, aktif oturumda yalnız ReleasedAt saklanır."),
        new(SessionRepo, "AckIfUnchanged", "UPDATE StreamSession", 1, [],
            "Devir yanıtının onayı (W1-07): MarkSynced'in F05 karşılaştır-ve-yaz koşulu, çağıranın işleminde (devir anıyla aynı SyncApplyScope ya da iz kaydıyla aynı DbWrite). Tetikleyici dışı."),
        new(StateRepo, "EnableSessionAuthoritySql", "UPDATE StreamSession", 1, [],
            "Mod On açılışı (W2-10, §8.4-2): devri yerelde bilinen kendi BİTMİŞ oturumları Authority='server', Mode = 1 ile aynı SyncApplyScope işleminde ve kargo/etiket kuyruğunun kilit altındaki yeniden denetiminden sonra. Authority hiçbir tetikleyici listesinde değil: kuyruğa almaz (SyncedAt, Revision değişmez). Açık (canlı) oturum yerel kalır."),
        new(ShipmentRepo, "Insert", "INSERT INTO Shipment", 1, ["TR_Shipment_ServerOwned_I"],
            "Dosya açılışı. Mod 1'de düşer. OriginReplicaId = _meta.ReplicaId aynı ifadede (W1-04): mod Off'ta dosyanın tek yazıcısı bu kopya. Eski ikilinin NULL'u da bu veritabanının dosyası sayılır (049 başlığı)."),
        new(AdjusterFile, "Apply", "UPDATE Shipment", 1, ["TR_Shipment_Enqueue", "TR_Shipment_ServerOwned_U"],
            "Y5 dosya bloğu (§7.4): CumulativeAmount fark kadar; Revision+1 ve SyncedAt NULL kendisi yazar — push yanıtının current'ı kilit altında uygulanır, kilit TR_Shipment_Enqueue'yu susturur, değişiklik yine gönderilmeli. Mod 1'de yazmaz (kipi aynı işlemde okuyup bloğu atlar): ABORT'a varmaz. Kargoya verilmiş ve yerelde olmayan dosyaya yazmaz."),
        new(DerivationFile, "DeriveOpenFiles", "UPDATE Shipment", 1, ["TR_Shipment_Enqueue", "TR_Shipment_ServerOwned_U"],
            "Y5'in fark tabanı, açılışta bir kez (§7.4, §8.2-8): kargoya verilmemiş dosyanın tutarı bağlardan. Kilit altında DEĞİL ve Revision'ı ARTIRMAZ: TR_Shipment_Enqueue değişen dosyayı kuyruğa alır (ClearStale'den sonra koşar). Yalnız mod 0'da çağrılır: ABORT'a varmaz."),
        new(ShipmentRepo, "Update", "UPDATE Shipment", 1, ["TR_Shipment_Enqueue", "TR_Shipment_ServerOwned_U"],
            "Karar ve tutar. Revision+1 kendisi yazar: kuyruğa alma tetikleyicisi etkisiz. Mod 1'de düşer."),
        new(ShipmentRepo, "MarkSynced", "UPDATE Shipment", 1, [],
            "Gönderim onayı, F05 karşılaştır-ve-yaz. Tetikleyici dışı."),
        new(ShipmentRepo, "ApplyPushResponse", "UPDATE Shipment", 1, [],
            "v2 kargo yanıtının onayı (W2-08, §7.1), sunucunun satırı yereldekiyle aynıyken: yalnız SyncedAt, F05 karşılaştır-ve-yaz, SyncApplyScope işleminde. Tetikleyici dışı."),
        new(ShipmentRepo, "MirrorPushResponseSql", "UPDATE Shipment", 1, [],
            "v2 kargo yanıtının sunucu satırı, mod Off (W2-08, §7.1): karar alanları, tutar, OriginReplicaId, ServerVersion ve onay; F05 (gönderilen Revision aynı işlemde okunur, değişmişse yazılmaz). SyncApplyScope işleminde: TR_Shipment_Enqueue kuyruğa almaz (Revision değişmez, yankı yok), TR_Shipment_ServerOwned_U ABORT etmez. Sunucunun tek yönlü Shipped'i bayat yerel kararı ezer. CustomerId'ye dokunmaz."),
        new(ShipmentRepo, "AttachLabel", "UPDATE Label", 1, ["TR_Label_Enqueue", "TR_Label_ShipmentLink", "TR_Label_ServerAuthority_U"],
            "Kargo bağı. Revision'ı ARTIRMAZ: TR_Label_Enqueue kuyruğa alır (049'un davranış değişikliği, fazladan bir gönderim). Mod 1'de ve sunucu otoritesinde düşer."),
        new(FeedRepo, "InsertRemoteSessionSql", "INSERT INTO StreamSession", 1, [],
            "Akış uygulaması (W2-01, §5.4): başka bilgisayarın devredilmiş yayını Origin='remote', Authority='server' ile, SyncApplyScope işleminde. Onaylı doğar (SyncedAt = now): gönderim kuyruğuna ve geri doldurmaya (Origin='local') girmez. Açık inmez (EndedAt boşsa devir anı): GetActive ve kurtarma ekranı yanılmaz. Ekleme tetikleyicisi yok."),
        new(FeedRepo, "RefreshRemoteSessionSql", "UPDATE StreamSession", 1, [],
            "Akış uygulaması (W2-01): uzak oturumun güncel hâli (başlık, kapanış, platformlar, not, makine adı, devir anı), yalnız Origin='remote' satırda, SyncApplyScope işleminde: TR_StreamSession_ServerAuthority ABORT etmez, TR_StreamSession_Enqueue kuyruğa almaz (Revision değişmez, DM8)."),
        new(FeedRepo, "StoreOwnReleaseSql", "UPDATE StreamSession", 1, [],
            "Akış uygulaması (W2-01, §5.4): kendi oturumuna devir anı ve Authority, yalnız Origin='local' satırda, SyncApplyScope işleminde (ikisi de tetikleyici listesi dışında). Authority='server' YALNIZ işlem içinde okunan Mode = 1 ∧ EndedAt dolu iken (ApplyRelease ile aynı kural); aktif kendi yayınında yalnız ReleasedAt (force-end, M18). EndedAt'e dokunmaz."),
        new(FeedRepo, "InsertLabelSql", "INSERT INTO Label", 1, [],
            "Akış uygulaması (W2-01, §5.4): yeni satır, SyncApplyScope işleminde — TR_Label_ServerAuthority_I susar (Authority='server' oturuma ekleme). CustomerId yönlendirmeden çözülür; SyncedAt = StockSyncedAt = now (kuyruğa girmez, stok ikinci kez düşmez), ServerVersion sunucunun sürümü. Yerel müşteri silinmişse metin boş."),
        new(FeedRepo, "WriteUnitsSql", "UPDATE Label", 1, [],
            "Akış uygulaması (W2-01, §5.4): onaylı (SyncedAt dolu, U5) satıra değişen birimler, ShipmentId ve ServerVersion; stok durumu değiştiğinde StockSyncedAt ile StockWaitLicenseId yanıtın anını ve lisansını alır, StockInReplica yerleşik düşümü saklar. SyncApplyScope işleminde: TR_Label_Enqueue kuyruğa almaz (SyncedAt, Revision değişmez, DM8), TR_Label_ServerAuthority_U ve TR_Label_ShipmentLink ABORT etmez. Oluşum alanları ve CustomerId yazılmaz (DM4)."),
        new(FeedRepo, "InsertShipmentSql", "INSERT INTO Shipment", 1, [],
            "Dosya aynası (W2-01, §7.1), yalnız ApplyShipments (mod On ve disable turu): SyncApplyScope işleminde — TR_Shipment_ServerOwned_I mod 1'de ABORT etmez. CustomerId yönlendirmeden çözülür, OriginReplicaId ve ServerVersion sunucudan, onaylı doğar."),
        new(FeedRepo, "RefreshShipmentSql", "UPDATE Shipment", 1, [],
            "Dosya aynası (W2-01, §7.1): karar alanları, tutar, OriginReplicaId, ServerVersion ve onay, SyncApplyScope işleminde — TR_Shipment_ServerOwned_U ABORT etmez, TR_Shipment_Enqueue kuyruğa almaz (Revision değişmez). Yereldeki sürümden eski öğe yazılmaz; yerel kip 0'da onaysız (SyncedAt NULL) yerel satıra hiç yazılmaz (Stalled, U5'in dosya karşılığı) ve başka kopyanın açık dosyası eklenmez."),
        new(FeedRepo, "DropForeignShipmentItemSql", "DELETE FROM Shipment", 1, [],
            "Dosya öğesi, yerel kip 0 (mod On dönemini görmemiş kopyanın disable turu, §8.5; W2 inceleme düzeltmesi): kargoya verilmemiş, kaynağı başka kopya olan ve onaylı (SyncedAt dolu; onaysızsa öğe Stalled) yerel dosya öğe anında kalkar — 2. adımın DropForeignShipmentsSql kuralı, dekont onu tur sürerken seçmesin. SyncApplyScope işleminde; silme tetikleyicisi yok."),
        new(FeedRepo, "DeleteRemoteLabelsSql", "DELETE FROM Label", 1, [],
            "Uzak satır temizliği (W2-03, §5.4 lisans değişimi; §8.5-2): akıştan inmiş (Origin='remote') oturumların etiketleri, SyncApplyScope işleminde, etkilenen müşterilerin toplamları aynı işlemde türetilir. Silme tetikleyicisi yok; Origin='local' oturumun etiketine dokunmaz. Müşterisi ödeme akışındaysa (U13) hiç koşmaz."),
        new(FeedRepo, "DeleteRemoteSessionsSql", "DELETE FROM StreamSession", 1, [],
            "Uzak satır temizliği (W2-03): yalnız Origin='remote' oturumlar, etiketlerinden sonra aynı işlemde. Silme tetikleyicisi yok; kendi oturumlarına dokunmaz."),
        new(FeedRepo, "DisableSessionAuthoritySql", "UPDATE StreamSession", 1, [],
            "disable turunun 2. adımı (W2-11, §8.5-2, ApplyModeOff): kendi (Origin='local') yayınları Authority='local', Mode = 0 ile aynı SyncApplyScope işleminde. Authority hiçbir tetikleyici listesinde değil: kuyruğa almaz (SyncedAt, Revision değişmez). Bundan sonra o yayınların etiketleri yerel yoldan yazılır ve push'la gider."),
        new(FeedRepo, "DropForeignShipmentsSql", "DELETE FROM Shipment", 1, [],
            "disable turunun 2. adımı (W2-11, §8.5-2, M19): kaynağı (son akışla tazelenmiş OriginReplicaId) bu kopya olmayan kargoya verilmemiş dosyalar, aynı SyncApplyScope işleminde. Silme tetikleyicisi yok. Kaynaksız (eski ikili, bu veritabanının) ve kargoya verilmiş dosya kalır; kalanlar mod 0'da yerel otoriteye döner."),
        new(CustomerRepo, "ScrubPurgedLabelTextSql", "UPDATE Label", 1, [],
            "KVKK metin boşaltması (W2-02, §9): müşteri akışından inen silme (RecordPurge) kimliğin bütün etiketlerinde DisplayName = NULL, MessageText = '' yazar — yalnız aynı işlemde okunan SalesSyncState.ScrubOrderText = 1 iken (varsayılan 0: bugünkü politika). Silmenin SyncApplyScope işleminde: TR_Label_ServerAuthority_U Authority='server' oturumda ABORT etmez. DisplayName ve MessageText TR_Label_Enqueue listesinde değil: SyncedAt, StockSyncedAt, Revision ve ServerVersion değişmez, gönderilmez (sunucu kendisi boşaltır). Kipten bağımsız."),
        new(CustomerRepo, "ScrubPurgedCopyLabelTextSql", "UPDATE Label", 1, [],
            "Aynı KVKK metin boşaltması, silinen asıl kaydın bekleyen kopyasının (göç 055, yazım düzeltmesi T19W; farklı anahtarlı, ad eşlemesinin bulmadığı) etiketlerinde, Id ile (ScrubPurgedCopyLabelText). Kural ve kip ScrubPurgedLabelTextSql ile aynı: yalnız ScrubOrderText = 1 iken, RecordPurge'ün SyncApplyScope işleminde; senkron deposu da silinmiş asıl kayda taşıdığı kopyanın etiketlerine taşımadan önce aynı kilitli işlemde uygular (CustomerSyncRepository.RekeyCore). Kuyruğa almaz, gönderilmez."),
        new(CustomerSyncRepo, "MoveReferences", "UPDATE {table}", 1, [],
            "Yeniden anahtarlama: CustomerId'yi Label ve Shipment dahil taşır. CustomerId hiçbir tetikleyici listesinde değil: her kipte ve her oturumda yazar, kuyruğa almaz (sunucu kopyayı kendisi taşır, S18)."),
        new(PendingRepo, "Enqueue", "INSERT INTO PendingSalesCommand", 1, [],
            "Bekleyen komut (W2-07, §5.5): yalnız aynı işlemde okunan SalesSyncState.Mode = 1 iken (mod Off'ta satır doğmaz); aynı CommandId ikinci kez yazılmaz. Etiket satırına dokunulmaz."),
        new(PendingRepo, "Enqueue", "INSERT INTO PendingSalesCommandLabel", 1, [],
            "Örtü bağları, komutla aynı işlemde: örtülen etiket kuyrukta, kalıntı teklifinde ve baskı okumasında görünmez."),
        new(PendingRepo, "RecordAttempt", "UPDATE PendingSalesCommand", 1, [],
            "Sonucu alınamayan gönderim: Attempts + 1, neden ve son gönderilen niyet (yanıtı kaybolan yeniden denemenin içeriği aynen yinelensin)."),
        new(LabelRepo, "CheckShippedOrWatch", "UPDATE PendingSalesCommand", 1, [],
            "Kargo bildirimi izi (iade): örtülü etiketlerin dosyası henüz Shipped değilse, aynı işlemde onları örten bekleyen iptal komutlarının PayloadJson'una ortak bir shipmentNotice seçim kimliği yazar. Yalnız Kind = 'cancel' ve geçerli JSON; satır doğurmaz, örtüyü kaldırmaz, Label'a dokunmaz. Tetikleyici yok."),
        new(PendingRepo, "Delete", "UPDATE PendingSalesCommand", 1, [],
            "Kargo bildirimi izinin tüketilmesi (iade): uygulanan iptal komutunun örttüğü etiketlerden biri Shipped dosyadaysa, aynı shipmentNotice seçim kimliğini taşıyan bekleyen iptal komutlarından bu iz kaldırılır (uyarı bir kez gösterilsin). Silmeyle aynı işlemde; satır doğurmaz, örtüyü kendisi kaldırmaz, Label'a dokunmaz. Tetikleyici yok."),
        new(PendingRepo, "Delete", "DELETE FROM PendingSalesCommandLabel", 1, [],
            "Örtünün kalkması: yalnız komut uygulanınca ya da kalıcı retle düşünce (gönderici), komutla aynı işlemde."),
        new(PendingRepo, "Delete", "DELETE FROM PendingSalesCommand", 1, [],
            "Komutun kuyruktan düşmesi; bağlarla aynı işlemde (şemadaki ON DELETE CASCADE'e ek olarak açıkça)."),
    ];

    /// <summary>Fiil + tablo; tablo adı tırnaklı olabilir (<c>"Label"</c>, <c>\"Label\"</c>, <c>[Label]</c>).
    /// Tablo adından sonra harf/rakam gelmez (LabelBackup, Labels eşleşmez).</summary>
    private static readonly Regex WriteSql = new(
        @"\b(?<verb>UPDATE|INSERT\s+(?:OR\s+[A-Z]+\s+)?INTO|REPLACE\s+INTO|DELETE\s+FROM)\s+[\\""\[`]*(?<table>Label|Shipment|StreamSession|PendingSalesCommandLabel|PendingSalesCommand|\{\w+\})[\\""\]`]*(?!\w)",
        RegexOptions.Compiled);

    private static readonly Regex MemberDeclaration = new(
        @"^\s*(?:public|private|internal|protected)\b", RegexOptions.Compiled);

    private static readonly Regex MemberName = new(
        @"(?<name>\w+)\s*(?:<[^<>]*>)?\s*\(|(?<name>\w+)\s*=", RegexOptions.Compiled);

    [Fact]
    public void Label_Shipment_ve_StreamSessiona_yazan_her_SQL_envanterde_ve_tetikleyici_anlami_semayla_tutarli()
    {
        // 1) Tarayıcının kendisi: bütün yazım biçimlerini görür, benzer adlı tabloları ve yorumları görmez.
        Scan("x.cs", @"
            public void A() { Execute(""UPDATE Label SET Price = 1""); }
            public void B() { Execute(""INSERT OR IGNORE INTO Shipment (Id) VALUES (1)""); }
            public void C() { Execute(""REPLACE INTO StreamSession (Id) VALUES (1)""); }
            public void D() { Execute(""DELETE FROM Label WHERE Id = 1""); }
            public void E() { Execute($""UPDATE {table} SET CustomerId = 1""); }
            public void F() { Execute(""INSERT INTO \""Label\"" (Id) VALUES (1)""); }
            public void G() { Execute(""UPDATE LabelBackup SET X = 1; INSERT INTO Labels (Id) VALUES (1)""); }
            public void H() { Execute(""INSERT INTO Customer (Id) VALUES (1) ON CONFLICT(Id) DO UPDATE SET X = 1""); }
            public void I() { Execute(""INSERT OR IGNORE INTO PendingSalesCommandLabel (LabelId) VALUES (1)""); }
            public void J() { Execute(""DELETE FROM PendingSalesCommand WHERE CommandId = 1""); }
            // UPDATE Label SET yorumdaki SQL sayılmaz
            ")
            .Select(w => $"{w.Member}:{w.Statement}")
            .Should().Equal("A:UPDATE Label", "B:INSERT INTO Shipment", "C:REPLACE INTO StreamSession",
                "D:DELETE FROM Label", "E:UPDATE {table}", "F:INSERT INTO Label",
                "I:INSERT INTO PendingSalesCommandLabel", "J:DELETE FROM PendingSalesCommand");

        // 2) Envanterin andığı her tetikleyici şemada var; 049'un bu üç tablodaki her tetikleyicisi en az
        //    bir yazımı yönetir (yoksa ya tetikleyici gereksiz ya envanter eksik).
        using (var db = new InMemorySqlite())
        {
            new MigrationRunner(db).Run();
            using var c = db.Open();
            var schema = c.Query<string>(@"SELECT name FROM sqlite_master WHERE type = 'trigger'
                                            AND tbl_name IN ('Label', 'Shipment', 'StreamSession')").ToHashSet(StringComparer.Ordinal);
            var named = Inventory.SelectMany(w => w.Triggers).ToHashSet(StringComparer.Ordinal);
            named.Should().BeSubsetOf(schema, "envanterin notları göç 049'un tetikleyicilerine dayanır");
            schema.Should().BeSubsetOf(named, "her tetikleyici en az bir yazımın notunda");
        }

        // 3) Depodaki yazımlar = envanter.
        var root = RepoRoot();
        var found = new[] { "OrderDeck.Core", "OrderDeck.App" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(root, project), "*.cs", SearchOption.AllDirectories))
            .Where(f => !IsBuildOutput(root, f))
            .SelectMany(f => Scan(Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText(f)))
            .GroupBy(w => Key(w.File, w.Member, w.Statement))
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        found.Should().NotBeEmpty("ön koşul: tarama depoyu buldu");

        var listed = Inventory.ToDictionary(w => Key(w.File, w.Member, w.Statement), w => w.Count, StringComparer.Ordinal);
        found.Where(kv => !listed.TryGetValue(kv.Key, out var n) || n != kv.Value)
            .Select(kv => $"{kv.Key} ×{kv.Value}")
            .Should().BeEmpty(
                "Label/Shipment/StreamSession'a yeni ya da değişmiş yazım: 049 tetikleyicileri karşısındaki anlamını " +
                "(Revision'ı kendisi mi artırıyor, mod 1'de ya da Authority='server'da düşer mi, kilit altında mı) " +
                "düşünüp SalesWriterInventoryTests.Inventory'ye ekle");
        listed.Keys.Except(found.Keys)
            .Should().BeEmpty("envanterde olup depoda olmayan yazım: satırı kaldır ya da yeni yerine taşı");
    }

    private static string Key(string file, string member, string statement) => $"{file} :: {member} :: {statement}";

    private static IEnumerable<(string File, string Member, string Statement)> Scan(string file, string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*')) continue;
            foreach (Match m in WriteSql.Matches(lines[i]))
            {
                var verb = Regex.Replace(m.Groups["verb"].Value, @"\s+", " ");
                verb = Regex.Replace(verb, @"^INSERT OR [A-Z]+ INTO$", "INSERT INTO");
                yield return (file, EnclosingMember(lines, i), $"{verb} {m.Groups["table"].Value}");
            }
        }
    }

    /// <summary>Yazımı içeren üye: geriye doğru ilk erişim belirleyicili bildirimin adı (metot, alan ya da
    /// sabit). Yerel fonksiyon ve lambda içindeki yazım çevreleyen metoda yazılır.</summary>
    private static string EnclosingMember(string[] lines, int index)
    {
        for (var i = index; i >= 0; i--)
        {
            if (!MemberDeclaration.IsMatch(lines[i])) continue;
            var m = MemberName.Match(lines[i]);
            if (m.Success) return m.Groups["name"].Value;
        }
        return "?";
    }

    private static bool IsBuildOutput(string root, string path)
    {
        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p => p is "bin" or "obj");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrderDeck.sln")))
            dir = dir.Parent;
        Assert.True(dir is not null, "OrderDeck.sln bulunamadı — depo kökü tespit edilemedi.");
        return dir!.FullName;
    }
}
