-- Stok onayı yedek için de düşer. Sevk sırasında etkin satırın gerekip
-- gerekmediğini belirlerken iptal biriminin son onayını ayrı tut.
ALTER TABLE Label ADD COLUMN ServerCancelledAt INTEGER NULL;

-- Eski kuyrukta sonucu bilinmeyen bir iptale onay uydurma. Kesir, 053'te
-- yalnız sunucudan alınan iptal için saklanır (tam saniyede de sıfırdır).
UPDATE Label SET ServerCancelledAt = CancelledAt
 WHERE CancelledAt IS NOT NULL AND
       (SyncedAt IS NOT NULL OR StockSyncedAt IS NOT NULL OR CancelSubsecondTicks IS NOT NULL);

UPDATE _meta SET SchemaVersion = 54 WHERE Id = 1;
