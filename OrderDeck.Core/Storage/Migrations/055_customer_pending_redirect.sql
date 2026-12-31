-- 055 — Bekleyen müşteri yönlendirmesi (yazım düzeltmesi spec 2026-12-22 §9 son paragraf, §11; plan Görev 19 ek birimi).
--
-- Akıştaki kopya satırı {Id → MergedIntoId} yerel kopyayı asıl kayda taşır (CustomerSyncRepository.ApplyFeedRedirect).
-- Asıl kayıt yerelde henüz yokken yönlendirme yok sayılıyordu; yedek, asıl kayıt inince aynı kimlik anahtarlı yerel satırı
-- kimlik sahibi olarak taşımaktı (U4). Yazım düzeltmesinde ve "@" ikizi birleştirmesinde kopyanın anahtarı asılınkinden
-- farklıdır: yedek işlemez, kopya yerelde öksüz kalır (etiket, dosya, çekiliş ve ödeme işi onda; kişi iki satır görünür) ve
-- asıl kaydın kimlikle eşleyen KVKK silme kararı ona ulaşmaz. Akış her satırın yalnız son hâlini verdiği için, asıl kaydın son
-- hâli yönlendirmeden sonraysa sunucunun yazım sırası bunu kapatmaz.
--
-- Bu tablo yönlendirmeyi kopya taşınana kadar saklar: asıl kayıt yerelde yokken, ya da yerelde ama kopya o an taşınamıyorken
-- (gönderilmemiş ya da ödeme akışında; taşımayı gönderimin yanıtı yapar). Asıl kayıt sunucu Id'siyle yerelde açılınca (akıştan
-- ekleme, kimlik sahibi taşıma, silinmiş asıl kaydın kopyası için açılması) bekleyen yönlendirme aynı işlemde olağan yolla
-- (RekeyCore) uygulanır ve satır silinir; kopya o an da gönderilmemiş ya da ödeme akışındaysa satır kalır, taşımayı gönderimin
-- yanıtı yapar. Satış akışının müşteri taslağı gönderim filigranını bilmez: silinmemiş kopyayı yeniden gönderime koyar (yanıt
-- taşır), silinmişi hemen taşır. Asıl kaydın silme kararı bekleyen kopyayı da boşaltır (CustomerRepository.RecordPurge).
--
-- Yalnız yerel: sunucuya gitmez, hiçbir tetikleyici okumaz ya da yazmaz; Customer tetikleyicileri (045) değişmez. FromId yerel
-- bir Customer.Id'dir ama yabancı anahtar YOK: taşıma listesine (CustomerSyncRepository.CustomerReferenceTables) girmez, satırı
-- kopyayı taşıyan yol siler. ToId sunucunun asıl kayıt Id'si: yerelde henüz yok ya da var ama kopya taşınamadı. Yalnız yerleşik
-- SQL. 0.9.16'dan (şema 55) eski sürüme dönüş desteklenmez: eski sürüm emekli adları ('<ad>#<Id>') olduğu gibi gösterir ve
-- gönderir, bekleyen kopyaları işlemez; dönüş süresince tüketilen silme ve yönlendirme öğeleri yeniden yükseltmede tekrar okunmaz.
--
-- Bekleyen kopya kimlik sahibi değildir (bütün dal düzeltmesi madde 30, KVKK). Kimlik sahibi sayılsaydı akışta asıl kayıttan önce
-- inen ve kopyanın yazımını taşıyan BAŞKA bir asıl kayda (ör. eski yazımla kayıtlı gerçek öbür hesap) taşınır, asıl kaydın kişisinin
-- verisi o kayda geçip sunucuya ve bütün bilgisayarlara yayılırdı. Bekleyen satır yazılırken kopyanın yerel kimliği emekliye ayrılır
-- (CustomerSyncRepository.UpsertPending): kullanıcı adı "<ad>#<Id>" olur (CustomerIdentity.RetiredUsernameOf), kimlik anahtarı aynı
-- ifadede ona göre yazılır. Tekil indekse (UX_Customer_Platform_Username) çarpmaz, gelen hiçbir adla, anahtarla ya da mezar taşıyla
-- eşleşmez; şema değişmez. Emekli ad yalnız yerel bir işarettir: gönderim özgün adı götürür (yalnız 055'li sürümde), gösterim
-- özgün adı basar, silme kararının YouTube tanıtıcı köprüsü aynı kimlikli emekli kopyayı özgün adıyla okur
-- (CustomerIdentity.UnretiredUsernameOf).
--
-- CustomerPurgedCanonical (madde 31): akıştan inen silinmiş asıl kayıt yerelde açılmadıysa (öğenin kullanıcı adı boş, onu bekleyen
-- kopya yok, kimlik sahibi yerelde, ya da bekleyen satırların kaynağı kalmamış) Id'si ve sunucunun silme anı. Silme öğesi kopyanın
-- ona bağlanmasından önce inebilir: silinmişliği ve zincirin yeniden yönlendirmesini tek kayıtta yazan sunucu işi rowversion sırasını
-- sabitlemez. Sonra o Id'ye (ya da çözüm zinciriyle ona) bağlanan her kopya aynı işlemde silme kuralıyla boşalır. Yalnız yerel,
-- tetikleyicisiz, önceki sürüm okumaz.
--
-- Bir kerelik yeniden okuma (madde 32): göç müşteri değişiklik akışının çekiş imlecini (her lisansın customer-changes-in'i) baştan
-- alır. 055'siz sürümün hedefi yerelde yok diye kalıcı olarak geçtiği yönlendirmeler ("@" ikizi birleştirmesinin eski öksüzleri
-- dahil) yeniden okunur ve uygulanır. Gönderim imleci (customer-projection-out-v2), form ve satış akışı imleçleri değişmez: yerel
-- değişiklikler yeniden gönderilmez. Tek seferlik bayrak göçün kendisidir (sürüm 55): ikinci açılışta koşmaz. Yeniden uygulama
-- damga kurallarıyla zararsızdır (CursorReset ile aynı); önceki sürüme dönüşte geri sarılmış imleç o sürümün akışını da baştan okutur.

CREATE TABLE CustomerPendingRedirect (
    FromId TEXT    NOT NULL PRIMARY KEY,
    ToId   TEXT    NOT NULL,
    At     INTEGER NOT NULL
);
CREATE INDEX IX_CustomerPendingRedirect_ToId ON CustomerPendingRedirect(ToId);

CREATE TABLE CustomerPurgedCanonical (
    Id       TEXT    NOT NULL PRIMARY KEY,
    PurgedAt INTEGER NOT NULL
);

UPDATE SyncCursor SET Seq = 0 WHERE Name = 'customer-changes-in';

UPDATE _meta SET SchemaVersion = 55 WHERE Id = 1;
