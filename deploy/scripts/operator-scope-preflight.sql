-- operator-scope-preflight.sql — eleman başına bölüm yetkisi göçünden ÖNCE (ve genişletmeden sonra
-- tekrar) koşulan SALT OKUNUR ön kontrol. Plan: docs/superpowers/plans/2026-12-17-eleman-yetki-kutucuklari.md
-- Y00, "Lisans kapsamı ve geçiş ön kontrolü" ve "Yayın ve geri dönüş sırası" 1–2.
--
-- NE ÖLÇER
--   Rol tabanlı sürümde (X) her geçerli elemanın her panel işini hangi lisanslarda yapabildiğini çıkarır ve
--   aynı kesitte yeni sürümün (A) vereceği kümeyle iki yönlü karşılaştırır. Karşılaştırma anahtarı
--   (eleman, işlem, iş lisansı) üçlüsüdür: rol ya da satır sayısı eşit olsa da yanlış lisansa kayan iş fark
--   üretir. A kümesinin maskesi şemaya göre seçilir (`a-kaynagi`):
--     0 — OperatorUsers.SectionMask sütunu YOK (göç öncesi X şeması). Maske rolden izdüşürülür
--         (staff → 511, stock → 12, diğer → 0). Bu izdüşüm X'in rol kapısıyla birebir aynı olduğundan
--         eksilen/eklenen gerçek veride YAPISAL OLARAK SIFIRDIR; bu koşu bir geçiş denetimi değil, bağ ve
--         lisans dağılımının (bozuk-bag, ilk-etkin-esit-tarih, ...) ölçümü ve betiğin kendi kodlamasının
--         sınamasıdır.
--     1 — Sütun VAR (genişletme ve ilk doldurmadan sonra). A kümesi kayıtlı maskeden kurulur; null 0 sayılır
--         (eski sütunlarla eklenen null satır erişim vermez). Doldurma hatası, unutulan satır ya da sonradan
--         daraltılan maske burada fark üretir. Yazımları açmadan önceki geçiş denetimi BU koşudur.
--   Lisanslarda kutucuklar açıldıktan sonra (sahip seçim yaptıktan sonra) sahibin bilerek değiştirdiği
--   maskeler de fark ve `maske-esleme-hatasi` üretir; o koşuda farklar sahibin seçimiyle tek tek açıklanır.
--
-- KURALLAR
--   - Yalnız okur. Kalıcı tabloya, şemaya ya da ayara yazmaz; ara sonuçlar oturumun geçici tablolarındadır
--     ve bağlantı kapanınca silinir. Kimlikler dışarı çıkmaz, çıktı yalnız (Olcu, Adet) satırlarıdır.
--   - X şemasında da ayrıştırılır: yeni sütun yalnız varsa ve dinamik SQL ile okunur.
--   - Kaynak satırlar TEK deyimle yakalanır: RCSI açıkken (prod) tek deyim tek anlık görüntüdür, iki küme aynı
--     veri ve zaman kesitinden türer. `rcsi-acik` 0 ise kesit garantisi yoktur; ölçümü yazımlar dururken koş.
--   - Geçerli eleman S05 (Program.ValidateOperatorAsync) ile aynı: satır iptal edilmemiş, bağlı lisans iptal
--     edilmemiş ve süresi geçmemiş, rol tam olarak 'staff' ya da 'stock' (büyük-küçük harf ve sondaki boşluk
--     dahil birebir, C# `is Staff or Stock` gibi). Diğerleri ayrı sayılır ve hiçbir kümeye girmez.
--   - Lisans kuralları X'in bugünkü sorgularıdır (planın "Lisans kapsamı" tablosu):
--       bound        — elemanın bağlı lisansı (katalog, stok; PanelLicenseScope).
--       account      — hesabın BÜTÜN lisansları, iptal/süre süzgeci yok (sipariş, dekont, müşteri, rapor,
--                      mevcut duyurular).
--       bank         — BankTransferReader.BankLicenses içinden IssuedAt, Id sırasıyla ilk (süre/iptal süzgeci yok).
--       first-active — iptal edilmemiş ve süresi geçmemiş ilk lisans, IssuedAt sırası (WhatsApp, yeni duyuru).
--                      Uygulama eşit tarihte sırayı belirlemez; betik Id ile bağlar ve eşitliği ayrıca sayar.
--   - Yalnız bölüme bağlı panel işleri karşılaştırılır. Yalnız sahibe ait işler ve Ekip listesi (A'da en az
--     bir bölümü olan elemana bilerek açılır) bu kümeye girmez.
--
-- NASIL KOŞULUR (prod, sahip koşar)
--   docker cp operator-scope-preflight.sql orderdeck-sqlserver:/tmp/
--   docker exec -e SQLCMDPASSWORD orderdeck-sqlserver /opt/mssql-tools18/bin/sqlcmd -C -b -S localhost \
--     -U <okuma girişi> -d <veritabanı> -i /tmp/operator-scope-preflight.sql
--   Parola komut satırına değil, SQLCMDPASSWORD ortam değişkenine. Betik GO ile iki toplu iştir; aynı
--   oturumda koşmalıdır (sqlcmd -i öyle koşar).
--
-- SONUÇ
--   `durdur` 1 ise yazımları açma: eksilen, eklenen, etkin olmayan bağdan erişim, yabancı lisans, geçerli
--   elemanda null maske (`gecerli-null-maske`) ya da staff ≠ 511 / stock ≠ 12 (`maske-esleme-hatasi`) var.
--   Son ikisi yalnız `a-kaynagi` 1 iken sıfırdan farklı olabilir. Eşleme sayacı, işlem kataloğunda karşılığı
--   olmayan bitleri (iade) de yakalar; o bit küme farkı üretmez.
--   `bozuk-bag`, `bilinmeyen-rol`, `iptal-eleman`, `ilk-etkin-esit-tarih` durdurmaz; tek tek açıklanır.
--
-- İKİ TOPLU İŞ (GO): 1) yakalama ve kümeler, 2) karşılaştırma. Testler (OperatorScopeParityTests) hem A
-- kümesini ikisinin arasında değiştirerek hem de kayıtlı maskeyi bozarak farkın yakalandığını sınar.

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

DROP TABLE IF EXISTS #Ctx;
DROP TABLE IF EXISTS #Src;
DROP TABLE IF EXISTS #Lic;
DROP TABLE IF EXISTS #Opr;
DROP TABLE IF EXISTS #Ops;
DROP TABLE IF EXISTS #FirstActive;
DROP TABLE IF EXISTS #FirstBank;
DROP TABLE IF EXISTS #Reach;
DROP TABLE IF EXISTS #XScope;
DROP TABLE IF EXISTS #AScope;

-- StoredMask: OperatorUsers.SectionMask sütunu varsa 1 (A kümesi kayıtlı maskeden), yoksa 0 (rol izdüşümü).
CREATE TABLE #Ctx (CapturedAt datetimeoffset NOT NULL, Rcsi bit NOT NULL, StoredMask bit NOT NULL);
INSERT INTO #Ctx (CapturedAt, Rcsi, StoredMask)
SELECT SYSDATETIMEOFFSET(), d.is_read_committed_snapshot_on,
       CASE WHEN COL_LENGTH('dbo.OperatorUsers', 'SectionMask') IS NULL THEN 0 ELSE 1 END
FROM sys.databases d
WHERE d.database_id = DB_ID();

CREATE TABLE #Src
(
    Kind char(1) NOT NULL,              -- 'L' lisans, 'O' eleman
    Id uniqueidentifier NOT NULL,
    LicenseId uniqueidentifier NULL,
    CustomerId uniqueidentifier NULL,
    Role nvarchar(16) NULL,
    IssuedAt datetimeoffset NULL,
    ExpiresAt datetimeoffset NULL,
    RevokedAt datetimeoffset NULL,
    IsBank bit NULL,
    SectionMask int NULL
);

-- Tek deyim: lisanslar, elemanlar ve (varsa) kayıtlı maske aynı anlık görüntüden. Sütun X şemasında yok;
-- statik başvuru betiği orada derletmez, bu yüzden deyim dinamik kurulur. Deyim yine tektir.
DECLARE @maskExpr nvarchar(32) =
    CASE WHEN (SELECT StoredMask FROM #Ctx) = 1 THEN N'o.SectionMask' ELSE N'CAST(NULL AS int)' END;
DECLARE @capture nvarchar(max) = N'
INSERT INTO #Src (Kind, Id, LicenseId, CustomerId, Role, IssuedAt, ExpiresAt, RevokedAt, IsBank, SectionMask)
SELECT ''L'', l.Id, l.Id, l.CustomerId, NULL, l.IssuedAt, l.ExpiresAt, l.RevokedAt,
       CASE WHEN l.BankQuestionsSince IS NOT NULL
                 OR EXISTS (SELECT 1 FROM dbo.ObifinConnections c WHERE c.LicenseId = l.Id)
                 OR EXISTS (SELECT 1 FROM dbo.Payments p WHERE p.LicenseId = l.Id AND p.BankTransactionId IS NOT NULL)
            THEN 1 ELSE 0 END,
       NULL
FROM dbo.Licenses l
UNION ALL
SELECT ''O'', o.Id, o.LicenseId, NULL, o.Role, NULL, NULL, o.RevokedAt, NULL, ' + @maskExpr + N'
FROM dbo.OperatorUsers o;';
EXEC sys.sp_executesql @capture;

CREATE TABLE #Lic
(
    LicenseId uniqueidentifier NOT NULL PRIMARY KEY,
    AccountId uniqueidentifier NOT NULL,
    IssuedAt datetimeoffset NOT NULL,
    ExpiresAt datetimeoffset NOT NULL,
    RevokedAt datetimeoffset NULL,
    IsBank bit NOT NULL
);
INSERT INTO #Lic (LicenseId, AccountId, IssuedAt, ExpiresAt, RevokedAt, IsBank)
SELECT Id, CustomerId, IssuedAt, ExpiresAt, RevokedAt, IsBank FROM #Src WHERE Kind = 'L';

-- Eleman durumu S05 sırasıyla: önce satır iptali, sonra bağ, sonra rol.
CREATE TABLE #Opr
(
    OperatorId uniqueidentifier NOT NULL PRIMARY KEY,
    LicenseId uniqueidentifier NOT NULL,
    AccountId uniqueidentifier NULL,
    RoleKey varchar(8) NULL,            -- 'staff' | 'stock' | NULL (bilinmeyen)
    State varchar(16) NOT NULL,         -- 'valid' | 'inactive' | 'broken' | 'unknown-role'
    ProjectedMask int NOT NULL,         -- rolden izdüşüm: göçün yazması gereken maske (staff 511, stock 12, diğer 0)
    StoredMask int NULL,                -- kayıtlı SectionMask (yalnız sütun varken; null = hiç yazılmamış)
    AMask int NOT NULL                  -- A kümesinin kapısı: sütun varsa ISNULL(StoredMask, 0), yoksa ProjectedMask
);
INSERT INTO #Opr (OperatorId, LicenseId, AccountId, RoleKey, State, ProjectedMask, StoredMask, AMask)
SELECT o.Id, o.LicenseId, l.AccountId, r.RoleKey,
       CASE WHEN o.RevokedAt IS NOT NULL THEN 'inactive'
            WHEN l.LicenseId IS NULL OR l.RevokedAt IS NOT NULL OR l.ExpiresAt <= c.CapturedAt THEN 'broken'
            WHEN r.RoleKey IS NULL THEN 'unknown-role'
            ELSE 'valid' END,
       m.ProjectedMask,
       o.SectionMask,
       CASE WHEN c.StoredMask = 1 THEN ISNULL(o.SectionMask, 0) ELSE m.ProjectedMask END
FROM #Src o
CROSS JOIN #Ctx c
LEFT JOIN #Lic l ON l.LicenseId = o.LicenseId
CROSS APPLY (SELECT CASE
        WHEN o.Role COLLATE Latin1_General_BIN2 = N'staff' AND DATALENGTH(o.Role) = DATALENGTH(N'staff') THEN 'staff'
        WHEN o.Role COLLATE Latin1_General_BIN2 = N'stock' AND DATALENGTH(o.Role) = DATALENGTH(N'stock') THEN 'stock'
    END AS RoleKey) r
CROSS APPLY (SELECT CASE r.RoleKey WHEN 'staff' THEN 511 WHEN 'stock' THEN 12 ELSE 0 END AS ProjectedMask) m
WHERE o.Kind = 'O';

-- İşlem kataloğu. Section A'nın bitidir (PanelSection), StaffInX/StockInX X'in rol kapısıdır
-- (stok rolü yalnız [AllowStockStaff] uçlarına girer). İki kodlama bağımsızdır; uyuşmazlık fark üretir.
CREATE TABLE #Ops
(
    Operation varchar(32) NOT NULL PRIMARY KEY,
    Section int NOT NULL,
    Scope varchar(16) NOT NULL,
    StaffInX bit NOT NULL,
    StockInX bit NOT NULL
);
INSERT INTO #Ops (Operation, Section, Scope, StaffInX, StockInX) VALUES
    ('payments.receipts',      1,   'account',      1, 0),  -- dekont listesi ve kararı
    ('payments.bank',          1,   'bank',         1, 0),  -- havaleler, kargo adımları listesi
    ('orders',                 2,   'account',      1, 0),  -- yayınlar, siparişler, kargo
    ('catalog',                4,   'bound',        1, 1),
    ('stock',                  8,   'bound',        1, 1),
    ('customers',              16,  'account',      1, 0),  -- arama, müşteri, bakiye
    ('whatsapp',               32,  'first-active', 1, 0),
    ('announcements.new',      64,  'first-active', 1, 0),
    ('announcements.existing', 64,  'account',      1, 0),
    ('reports',                128, 'account',      1, 0);  -- istatistik, yayın raporu

CREATE TABLE #FirstActive (AccountId uniqueidentifier NOT NULL PRIMARY KEY, LicenseId uniqueidentifier NOT NULL, Tied bit NOT NULL);
INSERT INTO #FirstActive (AccountId, LicenseId, Tied)
SELECT AccountId, LicenseId, Tied
FROM (
    SELECT l.AccountId, l.LicenseId,
           ROW_NUMBER() OVER (PARTITION BY l.AccountId ORDER BY l.IssuedAt, l.LicenseId) AS Rn,
           CASE WHEN COUNT(*) OVER (PARTITION BY l.AccountId, l.IssuedAt) > 1 THEN 1 ELSE 0 END AS Tied
    FROM #Lic l CROSS JOIN #Ctx c
    WHERE l.RevokedAt IS NULL AND l.ExpiresAt > c.CapturedAt
) f
WHERE Rn = 1;

CREATE TABLE #FirstBank (AccountId uniqueidentifier NOT NULL PRIMARY KEY, LicenseId uniqueidentifier NOT NULL, Tied bit NOT NULL);
INSERT INTO #FirstBank (AccountId, LicenseId, Tied)
SELECT AccountId, LicenseId, Tied
FROM (
    SELECT l.AccountId, l.LicenseId,
           ROW_NUMBER() OVER (PARTITION BY l.AccountId ORDER BY l.IssuedAt, l.LicenseId) AS Rn,
           CASE WHEN COUNT(*) OVER (PARTITION BY l.AccountId, l.IssuedAt) > 1 THEN 1 ELSE 0 END AS Tied
    FROM #Lic l
    WHERE l.IsBank = 1
) b
WHERE Rn = 1;

-- Geçerli her elemanın her işlemde ulaştığı lisanslar (rol kapısından önce).
CREATE TABLE #Reach
(
    OperatorId uniqueidentifier NOT NULL,
    Operation varchar(32) NOT NULL,
    LicenseId uniqueidentifier NOT NULL,
    PRIMARY KEY (OperatorId, Operation, LicenseId)
);
INSERT INTO #Reach (OperatorId, Operation, LicenseId)
SELECT o.OperatorId, p.Operation, s.LicenseId
FROM #Opr o
CROSS JOIN #Ops p
CROSS APPLY (
    SELECT o.LicenseId AS LicenseId WHERE p.Scope = 'bound'
    UNION ALL
    SELECT l.LicenseId FROM #Lic l WHERE p.Scope = 'account' AND l.AccountId = o.AccountId
    UNION ALL
    SELECT f.LicenseId FROM #FirstActive f WHERE p.Scope = 'first-active' AND f.AccountId = o.AccountId
    UNION ALL
    SELECT b.LicenseId FROM #FirstBank b WHERE p.Scope = 'bank' AND b.AccountId = o.AccountId
) s
WHERE o.State = 'valid';

-- X: rol kapısı.
CREATE TABLE #XScope
(
    OperatorId uniqueidentifier NOT NULL,
    Operation varchar(32) NOT NULL,
    LicenseId uniqueidentifier NOT NULL,
    PRIMARY KEY (OperatorId, Operation, LicenseId)
);
INSERT INTO #XScope (OperatorId, Operation, LicenseId)
SELECT r.OperatorId, r.Operation, r.LicenseId
FROM #Reach r
JOIN #Opr o ON o.OperatorId = r.OperatorId
JOIN #Ops p ON p.Operation = r.Operation
WHERE (o.RoleKey = 'staff' AND p.StaffInX = 1) OR (o.RoleKey = 'stock' AND p.StockInX = 1);

-- A: bölüm kapısı. Sütun varken kayıtlı maske, yoksa rol izdüşümü (bkz. `a-kaynagi`).
CREATE TABLE #AScope
(
    OperatorId uniqueidentifier NOT NULL,
    Operation varchar(32) NOT NULL,
    LicenseId uniqueidentifier NOT NULL,
    PRIMARY KEY (OperatorId, Operation, LicenseId)
);
INSERT INTO #AScope (OperatorId, Operation, LicenseId)
SELECT r.OperatorId, r.Operation, r.LicenseId
FROM #Reach r
JOIN #Opr o ON o.OperatorId = r.OperatorId
JOIN #Ops p ON p.Operation = r.Operation
WHERE (o.AMask & p.Section) <> 0;
GO

-- Karşılaştırma. Yalnız adet döner.
SET NOCOUNT ON;

DECLARE @x int = (SELECT COUNT(*) FROM #XScope);
DECLARE @a int = (SELECT COUNT(*) FROM #AScope);

-- İki yönlü küme farkı (eleman, işlem, iş lisansı). Rol ya da satır sayısı karşılaştırması yetmez: aynı
-- sayıda lisansı yanlış lisansla değiştiren küme sayılarda eşit görünür.
DECLARE @missing int = (
    SELECT COUNT(*) FROM (
        SELECT OperatorId, Operation, LicenseId FROM #XScope
        EXCEPT
        SELECT OperatorId, Operation, LicenseId FROM #AScope) d);
DECLARE @extra int = (
    SELECT COUNT(*) FROM (
        SELECT OperatorId, Operation, LicenseId FROM #AScope
        EXCEPT
        SELECT OperatorId, Operation, LicenseId FROM #XScope) d);

-- Etkin olmayan (iptal, bozuk bağ, bilinmeyen rol ya da tanınmayan) elemana iki kümeden birinde iş.
DECLARE @inactive int = (
    SELECT COUNT(*) FROM (
        SELECT OperatorId, Operation, LicenseId FROM #XScope
        UNION
        SELECT OperatorId, Operation, LicenseId FROM #AScope) u
    WHERE NOT EXISTS (SELECT 1 FROM #Opr o WHERE o.OperatorId = u.OperatorId AND o.State = 'valid'));

-- Elemanın hesabına ait olmayan lisansta iş.
DECLARE @foreign int = (
    SELECT COUNT(*) FROM (
        SELECT OperatorId, Operation, LicenseId FROM #XScope
        UNION
        SELECT OperatorId, Operation, LicenseId FROM #AScope) u
    WHERE NOT EXISTS (SELECT 1 FROM #Opr o JOIN #Lic l ON l.AccountId = o.AccountId
                      WHERE o.OperatorId = u.OperatorId AND l.LicenseId = u.LicenseId));

-- Kayıtlı maske denetimi (yalnız sütun varken; yoksa StoredMask hep null ve ikisi de 0). Null erişim
-- vermez; eşleme sayacı işlem kataloğunda karşılığı olmayan bitleri (iade, 256) de yakalar.
DECLARE @nullMask int = (
    SELECT COUNT(*) FROM #Opr o CROSS JOIN #Ctx c
    WHERE c.StoredMask = 1 AND o.State = 'valid' AND o.StoredMask IS NULL);
DECLARE @maskMismatch int = (
    SELECT COUNT(*) FROM #Opr o
    WHERE o.State = 'valid' AND o.StoredMask IS NOT NULL AND o.StoredMask <> o.ProjectedMask);

SELECT Olcu, Adet
FROM (VALUES
    (1,  'rcsi-acik',              (SELECT CAST(Rcsi AS int) FROM #Ctx)),
    (2,  'a-kaynagi',              (SELECT CAST(StoredMask AS int) FROM #Ctx)),
    (3,  'hesap',                  (SELECT COUNT(DISTINCT AccountId) FROM #Lic)),
    (4,  'cok-lisansli-hesap',     (SELECT COUNT(*) FROM (SELECT AccountId FROM #Lic GROUP BY AccountId HAVING COUNT(*) > 1) m)),
    (5,  'eleman',                 (SELECT COUNT(*) FROM #Opr)),
    (6,  'gecerli-staff',          (SELECT COUNT(*) FROM #Opr WHERE State = 'valid' AND RoleKey = 'staff')),
    (7,  'gecerli-stock',          (SELECT COUNT(*) FROM #Opr WHERE State = 'valid' AND RoleKey = 'stock')),
    (8,  'iptal-eleman',           (SELECT COUNT(*) FROM #Opr WHERE State = 'inactive')),
    (9,  'bozuk-bag',              (SELECT COUNT(*) FROM #Opr WHERE State = 'broken')),
    (10, 'bilinmeyen-rol',         (SELECT COUNT(*) FROM #Opr WHERE State = 'unknown-role')),
    (11, 'cok-lisansli-gecerli',   (SELECT COUNT(*) FROM #Opr o WHERE o.State = 'valid'
                                        AND (SELECT COUNT(*) FROM #Lic l WHERE l.AccountId = o.AccountId) > 1)),
    (12, 'bagli-ilk-etkin-degil',  (SELECT COUNT(*) FROM #Opr o WHERE o.State = 'valid'
                                        AND NOT EXISTS (SELECT 1 FROM #FirstActive f
                                                        WHERE f.AccountId = o.AccountId AND f.LicenseId = o.LicenseId))),
    (13, 'ilk-etkin-esit-tarih',   (SELECT COUNT(*) FROM #FirstActive f WHERE f.Tied = 1
                                        AND EXISTS (SELECT 1 FROM #Opr o WHERE o.State = 'valid' AND o.AccountId = f.AccountId))),
    (14, 'ilk-banka-esit-tarih',   (SELECT COUNT(*) FROM #FirstBank b WHERE b.Tied = 1
                                        AND EXISTS (SELECT 1 FROM #Opr o WHERE o.State = 'valid' AND o.AccountId = b.AccountId))),
    (15, 'x-satir',                @x),
    (16, 'a-satir',                @a),
    (17, 'gecerli-null-maske',     @nullMask),
    (18, 'maske-esleme-hatasi',    @maskMismatch),
    (19, 'eksilen',                @missing),
    (20, 'eklenen',                @extra),
    (21, 'etkin-olmayan-erisim',   @inactive),
    (22, 'yabanci-erisim',         @foreign),
    (23, 'durdur',                 CASE WHEN @missing + @extra + @inactive + @foreign + @nullMask + @maskMismatch > 0
                                        THEN 1 ELSE 0 END)
) v (Sira, Olcu, Adet)
ORDER BY Sira;
GO
