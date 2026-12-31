-- Ürün barkodu replikası (tasarım 2026-12-28-urun-barkodu §5.8). Satır = hedef: ürün + satıcı ekseni
-- değerinin ham yazımı; satıcı ekseni yoksa SellerAxisValue NULL. Sunucu yalnız canlı satırları gönderir,
-- her senkron turu tabloyu silip yeniden yazar. UNIQUE ve FK bilerek YOK (gerekçe 031): tek bir çakışma
-- bütün anlık görüntü yazımını geri alır ve senkron sessizce bayatlar.
CREATE TABLE CatalogProductBarcode (
    ProductId       TEXT NOT NULL,
    SellerAxisValue TEXT,
    Barcode         TEXT NOT NULL
);

CREATE INDEX IX_CatalogProductBarcode_Barcode ON CatalogProductBarcode(Barcode);
CREATE INDEX IX_CatalogProductBarcode_ProductId ON CatalogProductBarcode(ProductId);

UPDATE _meta SET SchemaVersion = 57 WHERE Id = 1;
