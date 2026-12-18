-- Bağsız eski etiketlere ürün tahmin edilmez. Yalnız yeni serbest satışlar işaretlenir.
ALTER TABLE Label ADD COLUMN IsFreeSale INTEGER NOT NULL DEFAULT 0;

-- Silinen hedefin nesli de kalır. Aynı kod/kimlik tekrar verilirse aradaki değişim kaybolmaz.
CREATE TABLE CatalogSaleGeneration (
    Target TEXT PRIMARY KEY,
    Generation INTEGER NOT NULL
);

UPDATE _meta SET SchemaVersion = 50 WHERE Id = 1;
