-- StockSyncedAt boşken son stok değişikliğinin onayı beklenir.
-- Onaydan sonra, aynı lisansın uygun stok turu bitene dek düşüm sürer.
-- Eski onaylara ve henüz gönderilmemiş satışlara lisans tahmin edilmez.
ALTER TABLE Label ADD COLUMN StockWaitLicenseId TEXT NULL;

-- Yerleşik (onaylı, beklemesi kapanmış) satırdan yeni bir stok değişikliğine
-- geçerken o anki düşüm kalıcı olarak saklanır: 1 ise etiketin −1'i replikada.
-- Böyle bir satışın iptali replikadan ikinci kez düşülmez. Eski satırlarda geri
-- doldurma gerekmez; değer ilk değişiklikte yerleşik durumdan okunur.
ALTER TABLE Label ADD COLUMN StockInReplica INTEGER NOT NULL DEFAULT 0;

UPDATE _meta SET SchemaVersion = 51 WHERE Id = 1;
