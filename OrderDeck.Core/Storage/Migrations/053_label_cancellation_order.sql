-- Aynı saniyedeki iptal ve sevkin sırası yerel düzenlemenin parçasıdır.
-- Boş alanlar 0.9.15 satırlarında yalnız kesin zaman sırasını kullanır.
ALTER TABLE Label ADD COLUMN CancelShipmentId TEXT NULL;
ALTER TABLE Label ADD COLUMN CancelledAfterShipment INTEGER NULL;

-- Etkin satır henüz gönderilmeden sevk edilip tekrar iptal edilebilir.
-- Önce etkin değerler, sonra dosya, en son iptal gider.
ALTER TABLE Label ADD COLUMN PendingActive INTEGER NULL;

-- Aynı yanıtın yanında bekleyen fiyat gönderilirken sunucu iptalinin
-- saniye altı kısmı kaybolmasın. Yerel iptal zamanları saniye cinsindedir.
ALTER TABLE Label ADD COLUMN CancelSubsecondTicks INTEGER NULL;

UPDATE _meta SET SchemaVersion = 53 WHERE Id = 1;
