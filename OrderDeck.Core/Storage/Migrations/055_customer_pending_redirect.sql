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
-- SQL: önceki sürüme dönüşte tablo okunmaz, zararsızdır.

CREATE TABLE CustomerPendingRedirect (
    FromId TEXT    NOT NULL PRIMARY KEY,
    ToId   TEXT    NOT NULL,
    At     INTEGER NOT NULL
);
CREATE INDEX IX_CustomerPendingRedirect_ToId ON CustomerPendingRedirect(ToId);

UPDATE _meta SET SchemaVersion = 55 WHERE Id = 1;
