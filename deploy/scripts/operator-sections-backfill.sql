-- operator-sections-backfill.sql — eleman bölüm maskesinin (OperatorUsers.SectionMask) rolden ilk doldurması.
-- Plan: docs/superpowers/plans/2026-12-17-eleman-yetki-kutucuklari.md Y02 ve "Yayın ve geri dönüş sırası" 3.
--
-- NE YAPAR
--   OperatorSections göçünün Up'ı bu deyimi bir kez çalıştırır (aynı metin: Data/Migrations/*_OperatorSections.cs,
--   OperatorSections.BackfillSql; OperatorSectionsMigrationTestsScript.
--   OperatorSections_BetikYalnizEkler_TekrarDosyasiylaAyniDoldurur ikisini karşılaştırır). Bu dosya aynı
--   doldurmanın TEKRARIDIR: ilk kesim başarısız olup X imajına dönüldüyse, eski yazıcının sütunu tanımadan
--   eklediği null satırlar için. EF uygulanmış göçü yeniden çalıştırmaz.
--
-- KURALLAR
--   - Yalnız SectionMask'ı null olan satırlara yazar. Sıfır ya da sahibin seçtiği maske asla değişmez.
--   - Rol birebir eşleşir (büyük-küçük harf ve sondaki boşluk dahil, S05 ve ön kontrol gibi):
--     'staff' → 511 (dokuz bölüm), 'stock' → 12 (katalog + stok), diğer her değer → 0.
--   - Kutucukları açılmış lisansın (Licenses.OperatorSectionsEnabledAt dolu) satırını rolden doldurmaz: orada
--     seçim sahibindir, null satır erişimsiz kalır. Lisans okuması kilitli yapılır (RCSI açıkken eşzamanlı bir
--     açılış görülmeden geçilmesin). Tekrar yalnız yazımlar dururken koşulur.
--   - Rol, kimlik, lisans, iptal, parola özeti, yenileme kayıtları ve açılış zamanı değişmez.
--   - Tekrar koşmak güvenlidir: ikinci koşu 0 satır günceller.
--
-- NASIL KOŞULUR (prod, sahip koşar; yazım girişi gerekir)
--   docker cp operator-sections-backfill.sql orderdeck-sqlserver:/tmp/
--   docker exec -e SQLCMDPASSWORD orderdeck-sqlserver /opt/mssql-tools18/bin/sqlcmd -C -b -S localhost \
--     -U <yazım girişi> -d <veritabanı> -i /tmp/operator-sections-backfill.sql
--   Önce ve sonra operator-scope-preflight.sql koş; `gecerli-null-maske` ve `maske-esleme-hatasi` 0 olmalı.

UPDATE o
SET o.SectionMask = CASE
        WHEN o.Role COLLATE Latin1_General_BIN2 = N'staff' AND DATALENGTH(o.Role) = DATALENGTH(N'staff') THEN 511
        WHEN o.Role COLLATE Latin1_General_BIN2 = N'stock' AND DATALENGTH(o.Role) = DATALENGTH(N'stock') THEN 12
        ELSE 0
    END
FROM dbo.OperatorUsers AS o
JOIN dbo.Licenses AS l WITH (READCOMMITTEDLOCK) ON l.Id = o.LicenseId
WHERE o.SectionMask IS NULL
  AND l.OperatorSectionsEnabledAt IS NULL;
