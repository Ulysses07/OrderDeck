-- 056 — Şirket adına fatura bloğu (spec 2026-12-23-sirket-adina-fatura §8, §9; plan Görev 6).
--
-- AMAÇ. Kayıt formunun "Fatura türü: Kurumsal" tarafı (firma adı, VKN/TCKN, vergi dairesi, "E-fatura mükellefiyim"
-- beyanı, "Fatura adresi kargo adresiyle aynı" ve ayrı fatura il/ilçe/adresi) müşteri satırında saklanır; müşteri kartı
-- ve Dönem Raporu kişi düzeyinde okur (InvoiceBlockRule). Vergi no düz metindir (Tckn gibi): baştaki sıfır korunur.
-- Tür ayrı kolon değildir: vergi nosunun uzunluğundan (10 hane şirket, 11 hane şahıs şirketi).
--
-- BLOK TEK DAMGA. Sekiz parça tek birimdir (045'in adres bloğu gibi): InvoiceChangedAt bloğun son düzenleme anı (unix MS).
-- Blok her yolda BÜTÜN yazılır; iki formun parçaları karışmaz. Blok vergi nosu doluysa vardır; vergi nosu boş blok boştur.
-- Damgalı boş blok bir değerdir: kaldırılmış ("Şirket faturasını kaldır").
--   * Ekleme: yalnız vergi nosu dolu blok damgalanır (açık damga varsa o kalır).
--   * Güncelleme: bir parça DEĞİŞTİ ve damga aynı UPDATE'te açıkça yazılMADIYSA damga = MAX(şimdi, eski damga + 1) (045'in
--     kuralı). Metin parçaları boşa göre (NULL, '' ve yalnız boşluk aynı boş), bayraklar masaüstünün okuduğu doğruluk
--     değeriyle karşılaştırılır (CustomerRepository.Flag: value != 0; NULL InvoiceBlock.FromColumns'un varsayılanı, beyan
--     0, "aynı adres" 1): 0 yanlış, sıfırdan farklı her sayı doğru, ham yazımın 2'si 1 ile aynı bayrak. Ölçüt okumadan
--     ayrılsaydı aynı okunan bloğa taze damga basılırdı; o damga son yazan kazanır kuralıyla öbür bilgisayarın gerçek
--     düzenlemesini yenebilirdi.
--     Masaüstü yazarları değerleri InvoiceBlock.ColumnsOf'tan alır (yazar sözleşmesi): ölçüt ile okuma aynı bloğu görür.
--     Vergi nosu iki yanda da boşsa blok boştur: boş bloğun parçasını doldurmak ya da boşu boşla değiştirmek düzenleme
--     değildir (damgalansaydı taze damgalı boş blok kaldırma olarak öbür bilgisayarlara yayılırdı).
--   * Kilit altında (SyncApplyGuard: sunucudan inen satır, taze bilgisayarın form oynatması) damga basılmaz; güncellemede
--     SyncSeq ilerlemez, eklemede numara yine verilir (045: Customer_syncseq_ai kilide uymaz).
--
-- MEVCUT SATIRLAR DAMGALANMAZ, hiçbir kolon geri doldurulmaz: bugün hiçbir satırda fatura bilgisi yok; TCKN ve kargo
-- adresi bloğa kopyalanmaz.
--
-- TETİKLEYİCİLER. Customer_stamp_ai ve Customer_syncseq_au 045'in son gövdesiyle yeniden kurulur (055 Customer
-- tetikleyicilerine dokunmadı): ekleme tetikleyicisi blok damgasını da basar; gönderim sayacının "UPDATE OF" listesi
-- sekiz parçayı ve damgayı da izler (yoksa yalnız bloğu değişen satır sunucuya hiç gitmez). Customer_stamp_invoice_au
-- yeni. Tetikleyicilerde YALNIZ yerleşik SQL: uygulama fonksiyonu çağıran tetikleyici, uygulama fonksiyonlarını
-- kaydetmeyen önceki sürüme geri dönüşte Customer'a bütün yazımları düşürürdü. Önceki sürüm şema 56'da çalışır, yeni
-- kolonları yok sayar.
-- GERİ DÖNÜŞ KVKK SAVUNMASI (Customer_purge_invoice_au, yeni): o sürümün silmesi (PurgedAt yazımı) bloğu da boşaltır.

ALTER TABLE Customer ADD COLUMN InvoiceTitle                 TEXT;
ALTER TABLE Customer ADD COLUMN InvoiceTaxNumber             TEXT;
ALTER TABLE Customer ADD COLUMN InvoiceTaxOffice             TEXT;
ALTER TABLE Customer ADD COLUMN InvoiceEInvoiceDeclared      INTEGER;
ALTER TABLE Customer ADD COLUMN InvoiceAddressSameAsShipping INTEGER;
ALTER TABLE Customer ADD COLUMN InvoiceCity                  TEXT;
ALTER TABLE Customer ADD COLUMN InvoiceDistrict              TEXT;
ALTER TABLE Customer ADD COLUMN InvoiceAddress               TEXT;
ALTER TABLE Customer ADD COLUMN InvoiceChangedAt             INTEGER;

-- 045'in gövdesi + blok damgası.
DROP TRIGGER Customer_stamp_ai;
CREATE TRIGGER Customer_stamp_ai AFTER INSERT ON Customer
WHEN NOT EXISTS (SELECT 1 FROM SyncApplyGuard)
BEGIN
    UPDATE Customer SET
        FullNameChangedAt = COALESCE(new.FullNameChangedAt,
            CASE WHEN NULLIF(TRIM(new.FullName), '') IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        DisplayNameChangedAt = COALESCE(new.DisplayNameChangedAt,
            CASE WHEN NULLIF(TRIM(new.DisplayName), '') IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        GroupIdChangedAt = COALESCE(new.GroupIdChangedAt,
            CASE WHEN NULLIF(TRIM(new.GroupId), '') IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        AddressChangedAt = COALESCE(new.AddressChangedAt,
            CASE WHEN NULLIF(TRIM(new.Address), '') IS NOT NULL
                   OR NULLIF(TRIM(new.City), '') IS NOT NULL
                   OR NULLIF(TRIM(new.District), '') IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        RecipientPaysChangedAt = COALESCE(new.RecipientPaysChangedAt,
            CASE WHEN new.RecipientPaysActive = 1
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        PhoneChangedAt = COALESCE(new.PhoneChangedAt,
            CASE WHEN NULLIF(TRIM(new.Phone), '') IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        EmailChangedAt = COALESCE(new.EmailChangedAt,
            CASE WHEN NULLIF(TRIM(new.Email), '') IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        TcknChangedAt = COALESCE(new.TcknChangedAt,
            CASE WHEN NULLIF(TRIM(new.Tckn), '') IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        WhatsAppConsentChangedAt = COALESCE(new.WhatsAppConsentChangedAt,
            CASE WHEN new.WhatsAppConsent = 1
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        SmsConsentChangedAt = COALESCE(new.SmsConsentChangedAt,
            CASE WHEN new.SmsConsent = 1
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        BlacklistChangedAt = COALESCE(new.BlacklistChangedAt,
            CASE WHEN new.IsBlacklisted = 1
                   OR NULLIF(TRIM(new.BlacklistReason), '') IS NOT NULL
                   OR new.BlacklistedAt IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        NotesChangedAt = COALESCE(new.NotesChangedAt,
            CASE WHEN NULLIF(TRIM(new.Notes), '') IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END),
        InvoiceChangedAt = COALESCE(new.InvoiceChangedAt,
            CASE WHEN NULLIF(TRIM(new.InvoiceTaxNumber), '') IS NOT NULL
                 THEN CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) END)
     WHERE rowid = new.rowid;
END;

-- Blok tek birim: sekiz parçadan biri değişince tek damga. Bayraklar masaüstünün okuduğu doğruluk değeriyle
-- (CustomerRepository.Flag: value != 0; NULL FromColumns'un varsayılanı); vergi nosu iki yanda da boşsa blok boştur
-- (bkz. başlık).
CREATE TRIGGER Customer_stamp_invoice_au
AFTER UPDATE OF InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared,
                InvoiceAddressSameAsShipping, InvoiceCity, InvoiceDistrict, InvoiceAddress
ON Customer
WHEN (NULLIF(TRIM(old.InvoiceTitle), '') IS NOT NULLIF(TRIM(new.InvoiceTitle), '')
      OR NULLIF(TRIM(old.InvoiceTaxNumber), '') IS NOT NULLIF(TRIM(new.InvoiceTaxNumber), '')
      OR NULLIF(TRIM(old.InvoiceTaxOffice), '') IS NOT NULLIF(TRIM(new.InvoiceTaxOffice), '')
      OR NULLIF(TRIM(old.InvoiceCity), '') IS NOT NULLIF(TRIM(new.InvoiceCity), '')
      OR NULLIF(TRIM(old.InvoiceDistrict), '') IS NOT NULLIF(TRIM(new.InvoiceDistrict), '')
      OR NULLIF(TRIM(old.InvoiceAddress), '') IS NOT NULLIF(TRIM(new.InvoiceAddress), '')
      OR (COALESCE(old.InvoiceEInvoiceDeclared, 0) <> 0) IS NOT (COALESCE(new.InvoiceEInvoiceDeclared, 0) <> 0)
      OR (COALESCE(old.InvoiceAddressSameAsShipping, 1) <> 0) IS NOT (COALESCE(new.InvoiceAddressSameAsShipping, 1) <> 0))
 AND (NULLIF(TRIM(old.InvoiceTaxNumber), '') IS NOT NULL OR NULLIF(TRIM(new.InvoiceTaxNumber), '') IS NOT NULL)
 AND new.InvoiceChangedAt IS old.InvoiceChangedAt
 AND NOT EXISTS (SELECT 1 FROM SyncApplyGuard)
BEGIN
    UPDATE Customer SET InvoiceChangedAt = MAX(
        CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER),
        COALESCE(old.InvoiceChangedAt, 0) + 1)
     WHERE rowid = new.rowid;
END;

-- 045'in gönderim sayacı + bloğun sekiz parçası ve damgası. WHEN ve gövde aynı: kilit altında çalışmaz, numara
-- silinmeye dayanıklı sayaçtan. Özyineleme yok: SyncSeq hiçbir tetikleyicinin "UPDATE OF" listesinde değil.
DROP TRIGGER Customer_syncseq_au;
CREATE TRIGGER Customer_syncseq_au
AFTER UPDATE OF Platform, Username, DisplayName, FullName, GroupId,
                Address, City, District, RecipientPaysActive,
                Phone, Email, Tckn, WhatsAppConsent, SmsConsent,
                IsBlacklisted, BlacklistReason, BlacklistedAt, Notes,
                FullNameChangedAt, DisplayNameChangedAt, GroupIdChangedAt, AddressChangedAt,
                RecipientPaysChangedAt, PhoneChangedAt, EmailChangedAt, TcknChangedAt,
                WhatsAppConsentChangedAt, SmsConsentChangedAt, BlacklistChangedAt, NotesChangedAt,
                InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared,
                InvoiceAddressSameAsShipping, InvoiceCity, InvoiceDistrict, InvoiceAddress, InvoiceChangedAt
ON Customer
WHEN NOT EXISTS (SELECT 1 FROM SyncApplyGuard)
BEGIN
    UPDATE SyncSeqCounter SET Value = Value + 1 WHERE Id = 1;
    UPDATE Customer SET SyncSeq = (SELECT Value FROM SyncSeqCounter WHERE Id = 1)
     WHERE rowid = new.rowid;
END;

-- Geri dönüş KVKK savunması (plan Görev 6 adım 4a). Önceki sürüm şema 56'da çalışır ve bloğu bilmez: KVKK silmesinin
-- boşaltma atamalarında blok yok, blok silinen satırda kalırdı. PurgedAt yazılınca aynı satırın sekiz değer kolonu
-- boşalır; gövde damgaya dokunmaz (öbür birimlerin damgaları gibi kalır). Kilitten bağımsız: akıştan inen silme de
-- kapsanır. Bu sürümün silme yolları bloğu aynı UPDATE'te zaten boşaltır: WHEN tutmaz, tetikleyici hiçbir şey yazmaz.
CREATE TRIGGER Customer_purge_invoice_au
AFTER UPDATE OF PurgedAt ON Customer
WHEN new.PurgedAt IS NOT NULL
 AND (new.InvoiceTitle IS NOT NULL OR new.InvoiceTaxNumber IS NOT NULL OR new.InvoiceTaxOffice IS NOT NULL
      OR new.InvoiceEInvoiceDeclared IS NOT NULL OR new.InvoiceAddressSameAsShipping IS NOT NULL
      OR new.InvoiceCity IS NOT NULL OR new.InvoiceDistrict IS NOT NULL OR new.InvoiceAddress IS NOT NULL)
BEGIN
    UPDATE Customer SET
        InvoiceTitle = NULL, InvoiceTaxNumber = NULL, InvoiceTaxOffice = NULL,
        InvoiceEInvoiceDeclared = NULL, InvoiceAddressSameAsShipping = NULL,
        InvoiceCity = NULL, InvoiceDistrict = NULL, InvoiceAddress = NULL
     WHERE rowid = new.rowid;
END;

UPDATE _meta SET SchemaVersion = 56 WHERE Id = 1;
