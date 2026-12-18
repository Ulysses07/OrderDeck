-- Yayın dışı satış (plan 2026-12-18 W01): sunucunun her lisans ve İstanbul günü için açtığı
-- "Yayın dışı satışlar — GG.AA" oturumu satış akışından iner. Günü (yyyy-MM-dd) burada saklanır;
-- "son yayın" okuyucuları onu bununla ayırır. Yayın oturumunda ve yerel oturumda boş kalır.
-- Yalnız sütun eklenir; eski satırlara gün tahmin edilmez.
ALTER TABLE StreamSession ADD COLUMN OffBroadcastDay TEXT NULL;

UPDATE _meta SET SchemaVersion = 52 WHERE Id = 1;
