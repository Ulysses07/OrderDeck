# OrderDeck License Server — VPS Deployment

## Architecture
- **SQL Server 2022 Express** (Docker) — DB, internal port 1433
- **OrderDeck.LicenseServer** (.NET 10 ASP.NET Core, Docker) — `ghcr.io/ulysses07/orderdeck-license-server:<tag>` image, internal port 8080
- **Caddy 2** (Docker) — reverse proxy, ports 80/443, automatic Let's Encrypt TLS
- All on a private Docker network `web`

License-server build artık CI tarafından (`.github/workflows/`) ghcr.io'a push'lanıyor; VPS `docker compose pull` ile yeni image'i alıp restart eder. Local source tree (`app/`) artık VPS'te gerekmiyor.

> **Sunucu adresi:** Bu belgedeki `<VPS_ADRESI>` prod VPS'in adresidir. Gerçek
> değer depo sahibinin yerel notlarında durur; depo herkese açık olduğu için
> buraya yazılmaz.

### docker-compose.yml'ın sahibi CI (2026-08-22'den beri)

`deploy/docker-compose.yml` her deploy'da VPS'e kopyalanır ve `/opt/orderdeck/docker-compose.yml` dosyasını **ezer**. VPS'te elle yapılan düzenlemeler bir sonraki master merge'inde kaybolur — değişiklik repo'da yapılmalı.

Bu kuraldan önce dosya hiç kopyalanmıyordu ve iki kopya sessizce ayrışmıştı:
canlı dosyada `Jwt__SecretKey`'in `:?` koruması yoktu, sağlayıcılar
`:-log`/`:-stub`'a düşüyordu ve repo'da yapılan yükleme tavanı değişikliği hiç
uygulanmamıştı. Aşağıdaki "compose bunlar olmadan başlamaz" cümlesi o dönemde
**canlı için doğru değildi**.

`.env` senkronize **edilmez** — sırları taşır, yalnız VPS'te durur. Bu yüzden
yeni bir `:?` zorunlu değişkeni eklerken önce `.env`'e satırı koy: eksikse CI'ın
`docker compose config -q` doğrulaması deploy'u durdurur (canlı dosyaya
dokunmadan).

## Layout on VPS

```
/opt/orderdeck/
├── docker-compose.yml
├── Caddyfile
├── .env                  # secrets (gitignored, file mode 600)
├── web-out/              # marketing site static export (Caddy bind-mount /srv/web)
│   └── downloads/        # OrderDeck-X.Y.Z-setup.exe public download
├── keys/                 # ASP.NET Core DataProtection keys (Docker volume mount)
├── tmp/                  # license-server /tmp (yedek zarfı açma alanı)
├── sql-data/             # SQL Server data files (Docker volume mount)
├── backups/              # encrypted customer backup blobs (per-customer dir)
└── caddy_data            # Docker named volume — Let's Encrypt certs
```

## Konteyner root koşmuyor — mount'lar uid 1654'e ait OLMALI (denetim O-11)

License-server imajı `USER $APP_UID` ile, yani **uid/gid 1654 (`app`)** olarak
koşuyor ve kök dosya sistemi `read_only: true`. Yazılabilir tek yerler bind
mount edilen üç dizin. Docker bind mount'ları host sahipliğini aynen aktarır ve
bu dizinler bugün `root:root` — **chown yapılmadan konteyner açılmaz veya daha
kötüsü sessizce bozulur.**

Bu adımlar **deploy'dan ÖNCE** çalıştırılmalıdır. Güvenlidir: hâlâ root koşan
mevcut konteyner dosya sahipliğini yok sayar, yani çalışan sisteme dokunmaz.

```bash
cd /opt/orderdeck
mkdir -p tmp
chown -R 1654:1654 keys backups tmp
# FCM servis hesabı anahtarı 0600 — sahibi değişmezse konteyner okuyamaz ve
# push bildirimleri sessizce ölür.
chown 1654:1654 /etc/orderdeck/firebase-service-account.json
```

Doğrulama (deploy sonrası):

```bash
docker exec orderdeck-license id                     # uid=1654(app)
docker exec orderdeck-license ls -la /app/keys       # key-*.xml, sahibi 1654
docker exec orderdeck-license touch /app/probe       # Read-only file system
```

## Uygulamanın SQL login'i `sa` değil (denetim O-11 Faz 3a)

`deploy/setup-app-sql-login.sh` `orderdeck_app` login'ini kurar: yalnız
`OrderDeckLicense` üzerinde `db_owner`, sunucu düzeyinde sıfır yetki. Script
idempotent, `.env`'deki parolayı korur ve sonunda **yeni login'le bağlanıp**
doğrular.

`db_owner` (datareader/writer değil) çünkü uygulama açılışta `Migrate()` ve
Hangfire `PrepareSchemaIfNecessary` çalıştırıyor — ikisi de DDL istiyor. Bunları
deploy zamanına taşımak (raporun önerdiği iki-kimlik kurgusu) her migration'ı bir
önceki uygulama sürümüyle geriye dönük uyumlu olmaya mecbur bırakırdı; kazancı
"uygulama kendi tablosunu düşüremesin" ile sınırlıyken bedeli her PR'a yayılıyordu.
Bilinçli olarak yapılmadı.

`sa` kaldırılmadı: healthcheck, `scripts/backup-sql-to-r2.sh`, `bootstrap-admin.sh`
ve `smoke-jwt-refresh.sh` host tarafında root koşan operatör aletleri ve `sa`'da
kalıyorlar. Değişen tek şey internete bakan process.

**Parola rotasyonu:** script'i yeniden çalıştırmadan önce `.env`'den
`APP_SQL_PASSWORD` satırını sil; script yeni parola üretip login'i `ALTER LOGIN`
ile günceller, sonra `docker compose up -d license-server`.

### `.bak` restore'undan sonra login'i MUTLAKA onar

Restore veritabanı **kullanıcısını** getirir ama **login'i getirmez** — login
`master`'da yaşar. Yeni instance'ta kullanıcının SID'i hiçbir login'e uymaz,
uygulama `Login failed` ile açılmaz ve hata yanıltıcıdır (parola doğrudur).
`setup-app-sql-login.sh` bu durumu `ALTER USER ... WITH LOGIN` ile onarır — restore
sonrası çalıştırmak zorunludur. Bkz. HA-PLAYBOOK.md cutover adım 1b.

### DataProtection anahtar yolu neden `.env`/compose'da açıkça yazılı

`DataProtection__KeysPath: "/app/keys"` compose'da **zorunlu**. Yoksa ASP.NET
Core anahtarları `$HOME/.aspnet/DataProtection-Keys` altında arar; root iken bu
`/root/...` idi ve compose oraya mount ediyordu. Kullanıcı değişince `$HOME`
`/home/app` olur — o dizin imajda yoktur, uygulama **yeni bir anahtar üretir ve
açılış başarılı olur**. `WhatsAppAccounts` satırındaki erişim token'ı ve iki
adımlı doğrulama PIN'i o anahtarla şifreli; çözülemez hâle gelirler ve
`WhatsAppAccountService.TryUnprotect` istisnayı yuttuğu için **hiçbir yerde hata
görünmez**. Kurtarma yolu yayıncının Embedded Signup'ı baştan yapmasıdır.

Host tarafındaki `./keys` dizini DEĞİŞMEDİ; yalnız konteyner içindeki hedefi
`/root/.aspnet/DataProtection-Keys` → `/app/keys` oldu. Aynı dosyalar, aynı
anahtarlar. `WORKDIR /app` de değişmemeli: DataProtection'ın uygulama ayracı
`ContentRootPath`'tir ve amaç zincirinin parçasıdır.

## Initial deploy

1. Provision .env (see template below)
2. `docker compose pull` (ghcr.io'dan image'leri çek)
3. `docker compose up -d`
4. EF migrations otomatik uygulanır (license-server `Database.Migrate()` startup'ta çalıştırır; eski deploy için bootstrap-migration-history.sql var — aşağıda)

## .env template

Copy to `/opt/orderdeck/.env` (file mode 600, do NOT commit):

```env
SQL_PASSWORD=ReplaceWithStrong32CharPassword!
# Uygulamanın SQL login'i — `sa` DEĞİL. setup-app-sql-login.sh üretir, elle yazma.
APP_SQL_PASSWORD=GenerateWith_setup-app-sql-login.sh
JWT_SECRET=ReplaceWith64CharRandomBase64String_GenerateWithOpenSSL
ADMIN_USERNAME=admin
ADMIN_PASSWORD_HASH=ReplaceWithBCryptHash

# Sağlayıcı seçimleri — ZORUNLU, compose bunlar olmadan başlamaz.
#
# Her birinin bir de "hiçbir iş yapmayan" karşılığı var (log / stub) ve o
# varsayılan olsaydı eksik bir satır üretimde sessiz arızaya dönüşürdü:
# sunucu açılır, sağlık kontrolü yeşil yanar, gönderimler "başarılı" döner
# ama SMS gitmez, WhatsApp gitmez, yüklenen dekont hiçbir yere yazılmaz.
# Bu yüzden hem compose hem sunucu eksik değerde açılışı durduruyor.
# Geliştirme makinesinde log/stub yazmak serbest — kural yalnız üretimde.
SMS_PROVIDER=netgsm
OrderDeck__WhatsApp__Provider=cloud
OrderDeck__BroadcastMedia__Provider=r2

# İsteğe bağlı: banka modülü (Obifin). IBAN/VKN hash'lerinin HMAC anahtarı,
# en az 32 bayt (aşağıdaki openssl komutuyla üret), yedeği Bitwarden'da.
# Boşsa sunucu açılır ama banka modülü KAPALI kalır. Bir kez yazıldıktan sonra
# DEĞİŞTİRME: var olan bütün hash'ler geçersiz olur. docker-compose.yml'de de
# listeli — orada olmayan anahtar container'a girmez.
OrderDeck__Bank__HashKey=
# Havale onayı: ödeme isteğinin ömrü (gün) ve banka verisinin bayatlık eşiği (dakika).
# OrderDeck__Bank__ExpectationTtlDays=14
# OrderDeck__Bank__StaleFeedAfterMinutes=120
# Havale soruları: B-W1'in (kargo kararı kartını ve "Elle gir" seçim listesini
# taşıyan ilk Velopack sürümü) numarası. Boşken `bank-questions enable --apply`
# reddeder (koşul 3). Havale soruları bir kez açılmış lisansta bundan eski WPF'in
# "Elle gir"i (attach-shipment) 409 client-update-required alır; satır sonradan
# boşaltılırsa o lisansta bütün "Elle gir"ler 409 döner (kapalı-hata, Error logu).
# B-W1 yayımlanıp üç PC güncellenince sürümü yaz ve `docker compose up -d license-server`.
# OrderDeck__Bank__MinClientVersion=
# Veri sorumlusu kapısı (KVKK K-3): yazılmazsa "true" (fail-closed). Yalnız pilot
# geçişinde, geçici olarak; aşağıda "Veri sorumlusu kapısı".
# Obifin__RequireDataControllerProfile=false

# Yayın ve etiket senkronu (spec 2026-10-13). Hepsi docker-compose.yml'de
# listeli.
# Ws'nin (spec'in WPF değişikliklerini taşıyan ilk Velopack sürümü) numarası.
# Ws yayımlanana kadar BOŞ kalır: boşken satış senkronu modu açılamaz, mod On'da
# komut ve kira uçları 409 client-update-required döner (kapalı-hata). Ws
# yayımlanınca sürümü yaz ve `docker compose up -d license-server` (§8.1 adım 5).
SalesSync__MinClientVersion=
# Silinen müşterinin sipariş metinlerini (görünen ad, yorum) sunucuda ve bütün
# bilgisayarlarda kalıcı olarak boşalt; kullanıcı adı kalır. Yazılmazsa "true"
# (sahip kararı 8, 2026-10-23). Geri dönüşsüz; `=false` yazmak (kapatmak) da
# sahip kararı. Kapalıyken de akış silinmiş müşterinin metnini okurken maskeler.
SalesSync__ScrubOrderTextOnPurge=true
# Canlı yayının sahibi kaç dakika susunca başka makinedeki (geri yüklenmiş) kopya
# yayını devralabilir (Y7, Y8; devrediliyor yayın hiç devralınmaz). 0'dan büyük
# olmalı; 0 ya da eksi değerle sunucu açılmaz.
SalesSync__ForceEndSilenceMinutes=15

# Yayın dışı satış (plan 2026-12-18 D05, D15). docker-compose.yml'de listeli.
# Yayın dışı oturumu tanıyan ilk masaüstü sürümünün numarası. O sürüm
# yayımlanıp bütün PC'ler güncellenene kadar BOŞ kalır: boş ya da bozukken
# "Ürün ekle" (add-sale) 409 off-broadcast-not-ready alır, toplu iptal
# etkilenmez. Sürümü yaz, `docker compose up -d license-server`; sonra lisans
# başına `sales-sync off-broadcast status --license <id>` ile kopyaları gör,
# `sales-sync off-broadcast enable --license <id>` kuru koşusundan sonra
# `--apply` ver. Geç uyanan eski PC'yi (kalan risk) `sales-sync status` değil
# `sales-sync off-broadcast status` gösterir (eski sürümlü kopya sayısı). Damga
# bir kez yazılır, silinmez: `sales-sync disable` ve yeniden `enable`'dan sonra
# kapı hemen açık döner, sürümler yeniden denetlenmez; "Ürün ekle"yi yeniden
# kullanmadan önce `sales-sync off-broadcast status --license <id>` koş.
# Artık kullanılmayan bir PC'nin eski sürümlü kopyası açılışı bekletiyorsa
# etkinleştirmesini iptal et: Admin → Müşteriler → müşteri → lisansın "Detay"ı →
# Aktivasyonlar bölümünde "Tümünü gör + yönet" → cihazın satırındaki "İptal Et"
# (bilgisayarın kendi kaldırma isteği de aynı sonucu verir; lisans detayındaki
# "İptal" bölümünün "İptal Et"i değil, o bütün lisansı iptal eder ve müşteriye
# e-posta gider). Etkinleştirmesi
# iptal edilmiş ve iptalden sonra bir daha görülmeyen PC'nin kopyası sürüm
# koşulunda sayılmaz ve listelenmez; çıktıda
# "İptal edilmiş bilgisayarın kopyası (son 14 gün): N (sayılmaz)" satırında
# görünür. PC yeniden açılıp etkinleşirse ya da kopyası iptalden sonra yine
# görülürse kendiliğinden yeniden sayılır. Veritabanı başka bir PC'ye
# kopyalanmış (klon izi olan) kopya iptalden sonra da sayılır; klon izi
# `sales-sync status` çıktısında görünür. İptalden önce
# PC'nin gerçekten kullanılmadığından emin ol: açılış damgası bir kez yazılır,
# geri alınmaz; sonradan eski sürümle geri dönen PC yayın dışı oturumu sıradan
# bir uzak yayın gibi görür.
OffBroadcast__MinClientVersion=

# İade kuralı (iade planı 2026-12-16 G15, G38). docker-compose.yml'de listeli.
# Stok düzeltmelerini içeren ve iade kuralını tanıyan ilk masaüstü sürümünün
# numarası. Kuralı açılmış lisansta beş satış yolu bundan eski, sürümsüz ya da
# katalog beyansız isteği 409 client-update-required ile reddeder. Boş ya da
# bozukken açılmış lisansın satış yazımları reddedilir; açılmamış lisans
# etkilenmez. Kural lisansta açılmadan önce yazılmalı.
OrderReturns__MinClientVersion=

# Yanlış yazılmış adı düzelt (spec 2026-12-22 §17). docker-compose.yml'de
# listeli; boş ya da yazılmazsa "false". Yalnız panelin aday arama, önizleme ve
# uygulama uçlarını açar: kapalıyken onlar 404 döner ve kartta düzeltme girişi
# çıkmaz. Takma adları kapatmaz: takma ad bakışı (form, senkron itişi, Shopper),
# kartın "eski yazım" satırı ve çakışma uyarısı, Kaldır ve kimlik kuralı her
# zaman çalışır; yapılmış düzeltmeler ve taşınan siparişler kalır.
# ÖN KOŞUL: anahtar genel bir anahtardır; BÜTÜN lisansların bütün masaüstleri
# 055'i taşıyan masaüstü sürümünde (ilk sürüm 0.9.16) olmadan true yapma. Eski
# sürümdeki bilgisayar, hedefi yerelde olmayan yönlendirmeyi kaybeder: yanlış
# yazılmış satır (T) orada öksüz kalır, gerçek hesabın (R) KVKK silmesi ona
# ulaşmaz, aynı yazımlı başka bir kayıt inerse T ona karışabilir. Açmadan önce
# her lisansta: (1) Admin → Müşteriler → müşteri → lisansın "Detay"ı →
# Aktivasyonlar bölümünde "Tümünü gör + yönet" (Sürüm ve Durum sütunları o
# sayfada): Durum'u Aktif olan her cihazın Sürüm'ü 0.9.16 ya da üstü (sürüm her
# lisans doğrulamasında güncellenir).
# (2) `sales-sync off-broadcast status --license <id>` son 14 günde görülmüş ve
# bilgisayarı iptal edilmemiş kopyaları sürümleriyle listeler, iptal edilenleri
# yalnız sayar; listede 0.9.16'dan eski kopya yok (satırlardaki "güncel"/"ESKİ"
# hükmü, "eski, boş ya da bozuk sürümlü" sayısı ve "Açılış koşulları tutuyor." /
# "Açılış koşulu tutmuyor: …" satırı OffBroadcast:MinClientVersion'a göredir,
# bu kararı VERMEZ: her kopyanın `sürüm=` değerine bak; `sürüm=boş` ya da
# ayrıştırılamayan sürüm eski sayılır).
# `sales-sync status` bütün kopyaları basar ama iptal edilmiş bilgisayarı
# ayırmaz, bu karar için tek başına yetmez. Şüphe kalırsa anahtar açılmaz.
# Geri dönüşte false güvenlidir. Açmak ya da geri dönüşte kapatmak için
# `true`/`false` yaz ve `docker compose up -d license-server`.
CustomerUsernameFix__Enabled=

# Şirket adına fatura (spec 2026-12-23 §7, §11). docker-compose.yml'de listeli;
# boş ya da yazılmazsa "false". Açıkken kayıt formu "Fatura türü: Bireysel |
# Kurumsal" bölümünü çizer ve Kurumsal gönderimin fatura bilgisini kayda yazar;
# kapalıyken bölüm çizilmez ve gelen fatura değerleri düşer. Fatura bloğunu
# tanıyan masaüstü sürümü yayımlanıp bütün bilgisayarlar güncellenmeden AÇILMAZ
# (eski masaüstü bloğu bilmez). Kapatmak kaydedilmiş fatura bilgisini silmez.
# Açmak ya da geri dönüşte kapatmak için `true`/`false` yaz ve
# `docker compose up -d license-server`. Yalnız true/false; başka değer (ör.
# "evet", "1") kapalı sayılır: form düşmez, açılışta tek uyarı yazılır.
IntakeForm__CompanyInvoiceEnabled=

# Ortak bakiye (spec 2026-10-11 §7.2). docker-compose.yml'de listeli.
# Wh'nin (ortak bakiyenin WPF değişikliklerini — W-havuz — taşıyan ilk Velopack
# sürümü) numarası. Wh yayımlanana kadar BOŞ kalır: boşken
# `person-balance enable --apply` reddeder; havuz kipindeki bir lisansta WPF'in
# preview'ı ve yeni apply'ı (kayıtlı anahtarın oynatması etkilenmez) 409
# client-update-required döner (kapalı-hata, açılışta uyarı); WPF reverse ve
# panel işlemleri etkilenmez. Wh yayımlanıp PC'ler güncellenince sürümü yaz ve
# `docker compose up -d license-server` (aşağıda "Ortak bakiye S2"). Değer
# SalesSync__MinClientVersion'dan küçük olamaz (Wh ⊇ Ws; enable'ın 4. koşulu).
# Etkin PC penceresi (PersonBalance:ActivePcWindowDays) burada YOK: kod
# varsayılanı 14 gün.
PersonBalance__MinClientVersion=

# Ürün barkodu (tasarım 2026-12-28 §5.5). docker-compose.yml'de listeli; boş ya da
# yazılmazsa "false". Görünürlük bayrağı, bütün lisanslar için tek: kapalıyken
# numaralar yine verilir, aramalar onları tanır ve onarım işi çalışır; yalnız üç
# alan (panel ürün yanıtı, masaüstü çekmesi, iade satırı) telde yoktur. Yalnız
# true/false okunur; başka değer (ör. "evet", "1") kapalı sayılır, açılışta tek
# uyarı yazılır. Açmadan önce aşağıdaki "Ürün barkodu bayrağı" adımları.
ProductBarcodes__Enabled=false

# Optional: SMTP (set to real values when email features needed)
SMTP_HOST=smtp.example.com
SMTP_PORT=587
SMTP_USESSL=true
SMTP_USERNAME=
SMTP_PASSWORD=
SMTP_FROM=noreply@orderdeckapp.com

# Phase 5a — Cloud backup (set via setup-backup-key.sh)
BACKUP_MASTER_KEY=GenerateWith_setup-backup-key.sh
```

Generate strong values:
```bash
SQL_PASSWORD: openssl rand -base64 24 | tr -d '/+=' | head -c 32
JWT_SECRET:   openssl rand -base64 48
OrderDeck__Bank__HashKey: openssl rand -base64 48
ADMIN_PASSWORD_HASH: see Phase 4a admin bootstrap docs (BCrypt-Net)
```

## Operations

- **Start**: `docker compose up -d`
- **Stop**: `docker compose down`
- **Update license-server** (after code merge to master, CI publishes new image):
  ```bash
  cd /opt/orderdeck && docker compose pull license-server && docker compose up -d license-server
  ```
- **Logs (live)**: `docker compose logs -f license-server`
- **DB backup**: `docker compose exec sqlserver /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$SQL_PASSWORD" -Q "BACKUP DATABASE OrderDeckLicense TO DISK = '/var/opt/mssql/backup/orderdeck-$(date +%F).bak'"`
  Bu **düz** bir kopyadır: işin bitince sil (KVKK Ö-12: sunucu diskinde yalnız şifreli
  kopya, en çok 1 gün). Unutulursa `backup-sql-to-r2.sh` ilk gece koşusunda siler
  (`sql-data/backup/` içindeki bütün `orderdeck-*.bak`/`.bak.gz`). Şifreli ve R2'ye de
  giden bir yedek için betiğin kendisini çalıştır; aynı UTC gününde sonra koşan gece
  yedeği o kopyayı yerelde ve R2'de ezer (ad tarihten).

### Veri sorumlusu kapısı

Banka modülü, lisansın müşterisinde veri sorumlusu bilgisi yoksa Obifin'e ilk
kaydı, **Doğrula**'yı ve **Banka ekle**'yi reddeder (KVKK K-3,
`Obifin:RequireDataControllerProfile`, varsayılan `true`). Mevcut doğrulanmış
bağlantının çekimi kapıya takılmaz. Yalnız pilot geçişinde, metin işi (form
paragrafı v2) yayımlanıp yayıncının bilgisi girilene kadar bir Doğrula gerekirse
kapı geçici olarak kapatılır:

```bash
cd /opt/orderdeck
echo 'Obifin__RequireDataControllerProfile=false' >> .env
docker compose up -d license-server
# Değerin container'a ulaştığını doğrula ("false" basmalı):
docker compose exec license-server printenv Obifin__RequireDataControllerProfile
```

Değer `.env`'den yalnız `docker-compose.yml`'deki
`Obifin__RequireDataControllerProfile: "${…:-true}"` satırı üzerinden geçer;
compose dosyası CI'ın olduğu için VPS'te elle eklenen satır sonraki deploy'da
silinir. Bilgi girilince `.env`'deki satırı sil, `docker compose up -d
license-server`, `printenv` yine çalıştır (`true` basmalı) ve admin/obifin'de bir
Doğrula'nın geçtiğini gör (kapı devrede, bilgi girildiği için engellemez).

### İYS yeniden doğrulama (tek seferlik)

2026-10-22'ye kadar sunucu tek alıcılı `/iys/search` yanıtını okuyamıyordu
(Netgsm orada `query`'yi dizi değil nesne döndürüyor): İYS'nin ONAY tuttuğu
onaylar /admin/iys'de **Düştü** / **Süresi Doldu**'ya düştü. **Ne zaman:** bu
düzeltmenin imajı deploy edildikten SONRA, bir kez; prod'a yazdığı için yayın
penceresinin (TR 20:00–01:00) dışında.

**Deploy'dan ÖNCE (salt okunur):** düzeltilmiş okuyucu alıcıyı Netgsm'in
yansıttığı biçimle birebir eşler. Saklı tek alıcılı yanıtlarda alıcının `+90`
ile başladığını gör — yalnız ilk 3 karakter basılır, telefon basılmaz:

```bash
docker exec -i orderdeck-sqlserver /opt/mssql-tools18/bin/sqlcmd \
  -S localhost -U sa -P "$SQL_PASSWORD" -d OrderDeckLicense -C -No -Q "
SELECT TOP 5 OccurredAt, ApiResponseCode,
       LEFT(JSON_VALUE(ApiResponseBody, '\$.query.recipient'), 3) AS OnEk
FROM IysConsentEvents
WHERE EventType = 'SearchResult' AND ISJSON(ApiResponseBody) = 1
  AND LEFT(JSON_QUERY(ApiResponseBody, '\$.query'), 1) = '{'
ORDER BY OccurredAt DESC;"
```

`OnEk` hep `+90` olmalı. Başka bir şeyse (ör. `905`) deploy etme: okuyucu o
biçimde de kimseyi eşlemez. Bu durumda doğrulama işi kayıtları artık takvimden
düşmez (cevapsız sayar, 5 dk'da bir yeniden sorar) ama hiçbirini de eşleyemez;
sunucu günlüğünde `ONAY/RET'i okunamadı` satırları görünür.

```bash
# 1) Kuru koşu: yalnız sayar (marka / durum / hata / son İYS cevabı dağılımı),
#    hiçbir şey yazmaz, kişisel veri basmaz. Çıktıyı tutanağa al.
docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll iys-reverify
# 2) Uygula (tek markaya daraltmak için: --brand <marka kodu>).
docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll iys-reverify --apply
```

`--apply` hedef kayıtları (yerel beyan Onay, Düştü/Süresi Doldu, hata
`push-deadline-passed` ya da `iys-not-confirmed…`, en az bir kez kuyruğa
alınmış, **son tarihi geçmiş**, **son İYS cevabı okunamamış**) **Bildirildi**'ye
döndürür ve doğrulama randevusunu şimdiye çeker. **İYS'ye yeniden itmez** — son
tarihi geçmiş onayı eski tarihle göndermek H467 riskidir; kayıt İYS'de zaten
var, yalnız yeniden sorulur. Dışarıda kalanlar:

- **Son tarihi geçmemiş Düştü:** kurtarma işinin. Düzeltilmiş okuyucuyla 20–35
  dk içinde kendiliğinden yeniden itilip doğrulanır.
- **Son İYS cevabı gerçek RET:** hata yalnız "okunamadı" üretti, RET üretmedi.
  Bu kayıtlar İYS'de gerçekten ONAY değildir.
- **RET beyanları:** kuru koşu `Bilgi: N RET beyanı …` satırında yalnız
  sayar. Aynı hata RET'lerin İYS'ye işlendiğinin doğrulanmasını da engellemiş
  olabilir; gönderim etkilenmez (kapı yerel RET'i okur) ama İYS'de hâlâ ONAY
  görünüyor olabilirler. Yeniden sorgulamak ayrı karar.

**Beklenen sonuç:** birkaç dakika içinde (doğrulama işi 5 dakikada bir)
/admin/iys'de **Süresi Doldu** / **Düştü** azalır, **İYS ile eşleşti** aynı
kadar artar; gönderim bu numaralara açılır. Birkaç dakika sonra kuru koşuyu
tekrarla: `Hedef: 0 kayıt.` beklenir (komut idempotent; sıfır değilse
`--apply`'ı yeniden çalıştır). Hâlâ **Bildirildi**'de bekleyenlere komut
dokunmaz; düzeltilmiş doğrulama işi onları sıradaki randevularında (en geç
24 sa) okur.

İYS'nin RET dediği kayıt takvimini (~31 sa) tamamlayıp Düştü → Süresi Doldu
olur; yeniden itilmez (son tarihi geçmiş — kurtarma onu Bekleyen'e çekmez).
Son İYS cevabı artık RET olduğu için komutun sonraki koşuları onu yeniden
seçmez; kişiden yeni onay gerekir. Yanıt okunamazsa kayıt **Bildirildi**'de
kalır ve 5 dk'da bir yeniden sorulur (takvim tüketilmez); sunucu günlüğündeki
`İYS doğrulama: … okunamadı` / `code=… döndü` hatalarına bak.

## SQL Server sürüm yükseltme (artık elle)

`sqlserver` imajı **digest'e pinli** (`2022-latest@sha256:2dca9ee5…`). Sebep:
kayan etiket, host yeniden kurulduğunda üretimdekinden başka bir derleme
getiriyordu ve yeni bir CU veri dosyalarını **geri alınamaz** biçimde yükseltir.

Bunun bedeli: CU güncellemeleri artık kendiliğinden gelmiyor. Yükseltmek
istendiğinde sıra şu:

```bash
# 1) Taze yedek al ve R2'ye gittiğini DOĞRULA (yükseltme geri alınamaz).
/opt/orderdeck/scripts/backup-sql-to-r2.sh

# 2) Etiketin bugün neye çözüldüğüne bak.
curl -sI -H 'Accept: application/vnd.docker.distribution.manifest.list.v2+json' \
  https://mcr.microsoft.com/v2/mssql/server/manifests/2022-latest | grep -i docker-content-digest

# 3) deploy/docker-compose.yml'daki digest'i güncelleyip PR aç (dosyanın sahibi CI).
```

Yükseltme deploy'u `sqlserver` konteynerini yeniden yaratır → veritabanı kısa
süre düşer → smoke testi düşerse #321'in geri alması tetiklenir ama **veri
dosyası yükseltmesini geri almaz**. Bu yüzden izlenen bir pencerede yapılmalı,
sıradan bir merge'ün yan etkisi olarak değil.

## Deploy geri alma (rollback)

**Normalde elle bir şey yapman gerekmez.** 2026-08-22'den beri deploy workflow'u
kendi geri alıyor: `.env`'e dokunmadan önce mevcut `LICENSE_SERVER_TAG` +
`.deployed_sha` VPS'te `/opt/orderdeck/.rollback` dosyasına yazılır; SSH deploy'u
kalıcı olarak düşerse **veya** smoke testi (`/ready`) 60 sn içinde 200 vermezse
önceki sürüme dönülür ve runner `/ready`'yi tekrar yoklar. Geri alma da tutmazsa
iş `ELLE MÜDAHALE` hatasıyla kırmızı kalır.

Script'i CI her deploy'da kopyalar (`deploy/scripts/rollback-license-server.sh` →
`/opt/orderdeck/scripts/`), yani elle kurulum yok ve dosya hep repo'daki sürümle
aynı.

Elle geri alma (CI dışında, gece 3'te):

```bash
cd /opt/orderdeck
scripts/rollback-license-server.sh --apply     # --run-id VERME: CI dışı çalıştırmada
                                               # koşu eşleşmesi aranmaz
```

`--apply` şunları yapar: `.env`'deki etiketi kayıtlı önceki `master-<sha>`'ya
sed'ler, compose bu deploy'da değiştiyse `docker-compose.yml.prev`'i geri koyar
(bozuk hâli `docker-compose.yml.failed` olarak saklar), `up -d` eder,
`.deployed_sha`'yı geri yazar ve konteynerin `running` olduğunu doğrular.

Kayıtlı durum yoksa (`.rollback` silinmişse — başarılı deploy sonrası silinir)
klasik yol: `.env`'de `LICENSE_SERVER_TAG`'i bir önceki `master-<short-sha>`'ya
çevir, `docker compose up -d license-server`. Tüm sha etiketleri değişmez;
eski imajlar GHCR'dan **HER ZAMAN** çekilebilir — yerelde tutulan 72 saatlik
imaj geçmişi yalnız bir prune ayrıntısı, bir güvenlik SINIRI değil.

> **UYARI — TCKN şifreleme tabanı.** `master-d38f710`'dan (PR-0a, #488) ESKİ
> bir etikete bu elle yoldan ASLA geçme. O PR'dan önceki her imaj
> `TcknProtector.Unprotect` çağırmaz: Shoppers.Tc / IntakeFormSubmissions.Tckn
> kolonlarında artık duran şifreli metni (TCKN şifreleme 2. adımdan beri her
> yazma şifreli; `TcknBackfillJob` eski düz metin satırları da arka planda
> şifreliyor) OLDUĞU GİBİ "TC" sayıp döner. O değer yayıncının WPF masaüstü
> uygulamasına senkronize edilip ORADA KALICI saklanır ve e-Fatura'ya o
> hâliyle yazılır — geri dönüşü yok. Otomatik geri alma (yukarıdaki workflow)
> her zaman BİR ÖNCEKİ imaja döndüğü için bu sınıra hiç çarpmaz; risk yalnız
> buradaki ELLE müdahalede, `master-d38f710`'dan daha eski bir etiket
> seçilirse oluşur.

> **UYARI — PR-1 geri dönüş tabanı (çok bilgisayarlı müşteri senkronu).**
> `OrderDeck.LicenseServer/Services/CustomerSync/CustomerIdResolver.cs`
> dosyasını İÇERMEYEN (PR-1 öncesi) bir imaja bu elle yoldan ASLA geçme
> (etiketin kaynağında `git cat-file -e <sha>:OrderDeck.LicenseServer/Services/CustomerSync/CustomerIdResolver.cs`
> başarısızsa o imaj PR-1 öncesidir). Kopya
> satırları (`WpfCustomerProjections.MergedIntoId` dolu) deploy'dan sonraki
> İLK müşteri senkronuyla oluşmaya başlar, tek seferlik birleştirmeden (E2,
> `merge-customer-identities --apply`) sonra kesin vardır. Ondan sonra PR-1
> öncesi her imaj müşterileri SESSİZCE yeniden böler:
> - `MergedIntoId` filtresi yok: kopyalar panelde ikinci ("hayalet") müşteri
>   olarak görünür, banka eşleştiricisi kopyalı ~466 kişiyi (2026-10 ölçümü)
>   "belirsiz" sayar;
> - eski `since` ucu kopya satırlarını bilgisayarlara yeni müşteri olarak
>   yeniden dağıtır;
> - eski `orders/sync` YENİ siparişlerde, eski `shipments/sync` HER durum
>   değişikliğinde kopyanın hex Id'sini yeniden yazar ve o referansları asıl
>   kayda geri taşıyan hiçbir şey yoktur;
> - eski sync ucu kişisel veriyi kopya satırlarına yazar — KVKK silmesi o
>   satırlara ulaşamaz.
>
> Otomatik geri alma (yukarıdaki workflow, deploy anında BİR ÖNCEKİ imaja)
> güvenli: göç şeması eski imajla uyumlu (doğrulandı) ve o anda kopya ya hiç
> yoktur ya da ilk dakikalarda oluşmuş birkaç tanedir. Risk asıl SONRAKİ elle
> müdahalede. Kopya satırlarının UpdatedAt'i bilerek ilerletilmez (eski `since`
> onları yeniden dağıtmasın) — bu yalnız hasarı küçültür, sınırı kaldırmaz:
> geri dönmek gerekirse ileri düzelt ya da yalnız `CustomerIdResolver.cs`'yi
> içeren imajlara dön.

> **UYARI — Satış senkronu S1 tabanı (yayın ve etiket senkronu, spec
> 2026-10-13 §8.6).** `OrderDeck.Shared/Sales/LabelRules.cs` dosyasını
> İÇERMEYEN (S1 öncesi) bir imaja (etiketin kaynağında
> `git cat-file -e <sha>:OrderDeck.Shared/Sales/LabelRules.cs` başarısızsa o
> imaj S1 öncesidir), satış senkronu modu açık bir lisans varken bu elle
> yoldan ASLA geçme. Kontrol: `SELECT COUNT(*) FROM Licenses WHERE SalesSyncMode = 1`
> sıfırdan büyükse yasak. S1 öncesi kod birim damgalarına uymaz:
> - bayat bir gönderim sunucu komutunun verdiği kararı (iptal, kod fiyatı,
>   yedek onayı, kargo bağı) sessizce geri alır;
> - eski masaüstünün sipariş güncellemesi `ProductId`'yi yine NULL'lar ve
>   stok defterini geri sarar;
> - yayın kapanışında devir yazılmaz (`ReleasedAt`, `SessionReleasedAt`):
>   bitmiş yayınlar öbür bilgisayarlara inmez;
> - kargolanmış dosya yeniden Held'e ya da başka tutara çevrilebilir.
>
> Otomatik geri alma (yukarıdaki workflow, deploy anında BİR ÖNCEKİ imaja)
> güvenli: S1 göçü yalnız ekleyici, eski imaj yeni şemada yazmayı sürdürür
> (`SalesSyncS1MigrationTests`), S1'in ilk deploy'unda hiçbir lisans mod On
> değildir (modu S3'ün `sales-sync enable`'ı açar) ve eski imajın pencerede
> kaçırdığı devir damgalarını sonradan `sales-release-repair` işi kapatır.
> Bir kalıntı daha var: eski imaj, v0.9.10'un bayat oturum gönderimiyle
> devredilmiş bir yayının `EndedAt`'ini NULL'layabilir (S1'in kapattığı hata).
> İstemci o oturumu bir daha göndermez; yayın panelde canlı görünür. Bunu da
> aynı iş kapatır: (d) adımı `EndedAt`'i devir anıyla doldurur. İş S1 imajı
> geri gelince açılışta bir kez ve her gün 04:50 UTC'de koşar. Eski imajda
> kalındıkça (mod Off'ta elle sabitleme dahil) kalıntı birikir, ilk S1 koşusu
> hepsini kapatır.
> S1 ve sonrası imajlar arasında dönüş bu açıdan güvenli: hepsi damgalara
> uyar. Mod On bir lisans varken S1 öncesine dönmek gerçekten gerekirse önce
> o lisansları `sales-sync disable` ile kapat ve bilgisayarların Off turunu
> bitirdiğini `sales-sync status`'ta gör; yoksa ileri düzelt.

> **UYARI — Ortak bakiye S1 tabanı (spec 2026-10-11 §7.4).**
> `OrderDeck.LicenseServer/Services/CustomerSync/PersonBalance.cs` dosyasını
> İÇERMEYEN bir imaja (etiketin kaynağında
> `git cat-file -e <sha>:OrderDeck.LicenseServer/Services/CustomerSync/PersonBalance.cs`
> başarısızsa o imaj S1 öncesidir), `DrawGroupId`'si dolu ve kendi `Id`'sinden
> farklı bir defter satırı (bir bacak) oluştuktan sonra bu elle yoldan ASLA
> geçme. Kontrol:
> `SELECT COUNT(*) FROM CustomerBalanceTransactions WHERE DrawGroupId IS NOT NULL AND DrawGroupId <> Id`
> sıfırdan büyükse yasak.
> Eski reverse yalnız çapayı (tutarı 0 olabilir) geri alır; müşterinin öbür
> hesaplarından düşülen para geri dönmez. Ayrıca `scope` ve `transactions/{id}`
> yalnız çapa tutarını döner. Havuz kipi (S2) açılmadan `DrawGroupId` hiç
> dolmaz; bu sorgu o zamana kadar 0 döner.
>
> Sorgu 0 dönse de, yani bacak yokken de S1 öncesine elle dönüş temiz
> değil. S1'in `GroupId` kancası (`PersonGroupSaveHook`) numarası boşalan
> gruptaki silinmiş üyeleri yeni numaraya taşır (§4.11). Bunu yalnız sunucu
> yapar; masaüstünde silinmiş satırın numarası değişmez. S1 öncesi
> `payment-requests/begin` silinmiş üyeyi de istemcinin üye kümesinde arar.
> Bu yüzden satış senkronu modu açık lisanslarda, kancanın taşıdığı silinmiş
> üyeli her kişinin ödeme isteği 409 `members-stale` alır (§15-7). Hiçbir
> müşteri akışı turu bunu kapatmaz: S1 öncesi imajda kalındıkça sürer, S1
> imajı geri gelince kalkar. Para etkisi yok, ödeme isteği engellenir.
> Yukarıdaki sorgu bu durumu görmez. Geri dönmek gerekirse ileri düzelt.
>
> Otomatik geri alma (yukarıdaki workflow, deploy anında BİR ÖNCEKİ imaja)
> güvenli. S1 göçü eski imajla uyumlu: kolon, indeks ve tablo ekler, bir de
> `GroupId` harmanını BIN2'ye çevirir. Eski kod `GroupId`'yi SQL'de yalnız ön
> süzer, eşitliği bellekte ordinal denetler; harman sonucu değiştirmez. S1
> öncesi imaj yeni şemada yazmayı sürdürür (`PersonBalanceS1MigrationTests`).
> Deploy anında kancanın taşıdığı silinmiş üye ya hiç yoktur ya da ilk
> dakikalarda oluşmuş birkaç tanedir; onların ödeme isteği de S1 imajı geri
> gelince açılır. S2 deploy'u düşerse imaj S1'e döner; S1
> kip bayrağını okumaz, bütün lisanslar satır kipine iner ve S1 çok bacaklı
> geçmişi okur ve grup olarak geri alır (panelde grup olarak geri
> alınamayan hedefi `not-reversible` ile reddeder; yarım geri alma yok).
>
> S1'den sonra (Burak; spec §7.1 adım 2–4). Komutlar `--apply` olmadan salt
> okunur ya da kurudur; `--apply` yalnız `PersonBalanceBaselines`'a yazar.
>
> 1. Ön kontrol raporu (salt okunur):
>    `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance verify`
> 2. Taban çizgisi. **Önce:** S1 planının
>    (`docs/superpowers/plans/2026-10-19-ortak-bakiye-s1.md`) fark 22'si
>    (tabandaki bir D1 satırının farkı değişince her gün tekrar eden uyarı)
>    karara bağlanmış olmalı. En geç sınır bu adımdır, çünkü ondan önce hiçbir
>    lisansın tabanı yoktur. Karar yoksa yakalamayı koşma. Önce kuru, sonra yazar:
>    `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance verify --capture-baseline`
>    `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance verify --capture-baseline --apply`
> 3. İnceleme, lisans lisans: ≥ 1 gün gözlemden (günlük `person-balance-verify`
>    sapma bildirmemeli) ve `--details` ile her satır için sahip kararından
>    (düzeltme ya da "olduğu gibi kalsın") sonra, **S2'den önce**:
>    `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance verify --license <id> --details`
>    `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance verify --license <id> --details --mark-reviewed`
>    `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance verify --license <id> --mark-reviewed --apply`
>    `--mark-reviewed --apply` lisansın incelenmemiş bütün taban satırlarını
>    tek seferde işaretler ve S2 `enable`'ının 3. ön koşulunu açar.

> **Ortak bakiye S2 — havuz kipi (spec 2026-10-11 §7.1 adım 5–9, §7.2, §7.4).**
> S2 göç eklemez. Deploy anında hiçbir lisans havuz kipinde değildir
> (`Licenses.PersonBalancePoolSince` boş; onu yalnız aşağıdaki `enable --apply`
> yazar) ve satır kipinin davranışı değişmez. Otomatik geri alma (yukarıdaki
> workflow) S1 imajına döner ve güvenlidir: S1 kip bayrağını okumaz, bütün
> lisanslar satır kipine iner; S1 çok bacaklı geçmişi okur ve grup olarak geri
> alır. Havuz verisi oluştuktan sonra elle S1'e dönmek de para kaybettirmez
> (S1 bacakları okur, grup olarak geri alır ya da `not-reversible` ile
> reddeder); S1 öncesine dönüş yukarıdaki S1 bloğunun kuralına tabidir.
>
> Havuz kipini YALNIZ CLI açar ve kapatır. Komutlar `--apply` olmadan kurudur:
> koşulları ve yapılacak değişikliği basar, hiçbir şey yazmaz. Çıkış kodu
> 0 = tamam, kuru ya da yapılacak bir şey yok; 1 = eşzamanlı değişiklik ya da
> `--apply`'da koşul tutmuyor (hiçbir şey yazılmadı); 2 = kullanım,
> yapılandırma ya da bilinmeyen lisans (`Tools/PersonBalanceCommand.cs`).
>
> Açılış (Burak; yayın penceresi dışında — Paz/Pzt/Çar/Per 20:00–01:00 TR
> değil; prod'a yazım Burak'ın onayıyla):
>
> 1. W-havuz'u taşıyan **Wh** Velopack sürümü yayımlandı ve lisansın PC'leri
>    güncellendi. Wh, satış senkronunun Ws değişikliklerini de taşır.
> 2. `.env`'e `PersonBalance__MinClientVersion=<Wh sürüm numarası>` yaz
>    (`SalesSync__MinClientVersion` dolu ve ondan küçük ya da eşit olmalı),
>    sonra `docker compose up -d license-server`.
> 3. Test lisansında karışık filo denemesi (spec §8.5, §7.5). Havuz kipi
>    AÇIKKEN yapılır: satır kipinde eski PC havuz kapısına hiç takılmaz.
>    (a) Test lisansının S1 adım 2–4'ü tamam (taban var, yukarıdaki S1
>    bloğunun 3. adımıyla `--mark-reviewed --apply` yapılmış).
>    (b) Bütün PC'leri Wh'deyken 4. maddedeki kuru → `--apply` `enable`
>    komutlarını `--license <test-id>` ile koş. Önce kip açılır, eski sürüm
>    ondan SONRA gelir: `enable`'ın 1. koşulu son 14 günde görülmüş eski bir
>    PC varken reddeder.
>    (c) Bir PC'yi Wh'den eski bir sürüme indir, bakiyeli bir müşteriye ödeme
>    iste. v0.9.9 ile beklenen: mesaj engellenir, iş `NoBalance` olmaz, apply
>    belirsiz kalır; sunucu günlüğünde ve metrikte `client-update-required`
>    görünür. Kapı sırası satış senkronu → havuz: lisansın satış senkronu modu
>    On ve sürüm `SalesSync__MinClientVersion`'dan küçükse (v0.9.9 öyle) 409
>    satış kapısından gelir (`gate="sales-sync"`). Havuz kapısını
>    (`gate="person-balance"`) görmek için denemeyi
>    `SalesSync__MinClientVersion`'dan küçük olmayan ama Wh'den eski bir
>    sürümle tekrarla (satış senkronu modu Off ise v0.9.9 da yeter).
>    (d) Yalnız #506 taşıyan bir sürümle: yerel plan sorusunda "Evet" sonrası
>    geri alma her bacağı kendi satırına döndürür (DB'de bak); sonra önizleme
>    409 alır ve mesaj gitmez.
>    (e) Bitince gerekiyorsa test lisansını kapat: önce kuru, sonra
>    `person-balance disable --license <test-id> --apply` (komutun tamamı
>    aşağıda, kill switch).
> 4. Pilot lisansta önce kuru — dört koşulu sayılarla, iki alt sınırı yan
>    yana basar:
>    `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance enable --license <id>`
>    Dördü de tutuyorsa:
>    `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance enable --license <id> --apply`
>    Koşullar: (1) son 14 günde görülmüş, devre dışı bırakılmamış her
>    etkinleştirmenin sürümü ≥ alt sınır; (2) `verify`'ın D4, D5, D6, yetim
>    bacak ve kırpma farkı 0; (3) taban var, bütün satırları incelenmiş
>    (`--mark-reviewed`) ve tabana göre yeni sapma yok; (4) alt sınır ≥
>    `SalesSync__MinClientVersion`.
> 5. Saha kontrolleri (spec §8.5; gerçek etkiden: DB satırı, yanıt, ekran).
> 6. Öbür lisanslar tek tek (spec §7.1 adım 9). Her biri için: tabanı
>    incelenmemişse önce yukarıdaki S1 bloğunun 3. adımı (inceleme, ardından
>    `--mark-reviewed --apply`; spec §7.1 adım 4), sonra 4 ve 5.
>
> **Havuz kipinde sorun — kill switch.** Önce kuru, sonra yazar:
> `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance disable --license <id>`
> `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll person-balance disable --license <id> --apply`
> Lisans satır kipine iner; veri işlemi gerekmez. Çok bacaklı geçmiş doğru
> okunmaya ve geri alınmaya devam eder; panelde bir çekim grubunun iptali
> satır kipinde de grubun herhangi bir satırından açılır.
> `PersonBalance__MinClientVersion`'ı boşaltmak kill switch DEĞİLDİR: havuz
> kipindeki lisansta yalnız WPF preview'ını ve yeni apply'ı 409
> `client-update-required`'a düşürür (kapalı-hata) ve açılışta uyarı yazar.
> Panelin eksi ayarı ve iptali havuzdan çekmeyi sürdürür. Kipten çıkmanın
> yolu `disable`.
> Elle S1'e dönüş havuz bayrağını SİLMEZ: S2'ye yeniden çıkınca bayraklı
> lisanslar kapı yeniden değerlendirilmeden havuz kipine döner (kip zaten
> açıkken `enable` koşulları basmaz). Bu yüzden dönüşten ÖNCE, S2 imajı
> ayaktayken bayraklı her lisansta `disable` koş (kuru, sonra `--apply`);
> S1 imajı komutu tanımaz (kullanım, çıkış 2). S2'ye yeniden çıkınca her
> lisansı yukarıdaki 4. adımla (kuru, dört koşul tutarsa `--apply`) yeniden aç.

> **UYARI — Banka Faz 2 S2a tabanı (banka havalesi onayının şeması, spec
> 2026-10-10 §14, §15).** S2a göçü (`BankDecisionsS2a`) yalnız genişletir;
> otomatik geri alma (yukarıdaki workflow) güvenli: eski imajın INSERT'i yeni
> NOT NULL sütunlarda DB varsayılanına düşer, dar IBAN tekili yerinde kalır.
> `OrderDeck.LicenseServer/Tools/BankQuestionsCommand.cs` dosyasını İÇERMEYEN
> bir imajda (etiketin kaynağında
> `git cat-file -e <sha>:OrderDeck.LicenseServer/Tools/BankQuestionsCommand.cs`
> başarısızsa o imaj S2a öncesidir) `bank-questions` KOŞMA: tanınmayan komut
> CLI'a gitmez, ikinci bir sunucu süreci başlatır.
>
> O imajdaki müşteri birleştirmesi, kanıtı düşen bağın kesilmesi ve shopper
> silmesi `Payments.WpfCustomerId`'yi bilmez; geri alma penceresi iki kalıntı
> bırakır:
> - Silinen kişinin dekontu eski müşterisine bağlı kalır. İleri dönünce o
>   pencerede silinenlerin silmesini yeniden uygula. Deploy geri alması
>   veritabanını geri yüklemez: pencerenin silmeleri imha kaydında eksiksizdir
>   (salt okunur):
>   `SELECT DISTINCT SubjectId FROM DataDestructionRecords WHERE [Trigger] = 'shopper-purge' AND OccurredAt >= '<geri alma anı>'`
>   ("Silmeleri yeniden uygula" 4. adımın özet e-postaları yedek kaynaktır; o
>   yol yedekten dönüş içindir, orada tablo da yedek anına sarılır). Eski talep
>   işlenmiş göründüğü için (`HandledAt` dolu, sayfa onu yeniden işlemez) her
>   ShopperId için `ShopperDeletionRequests`'te yeni talep satırı ekleyip
>   sayfadan işle.
> - Telefon kanıtı düşen bağlantının dekontu geçici kopyada kalır ve yanlış
>   müşteriye çözülür. Elle adımı yok.
>
> İkisini de S2b göçü bağdan yeniden türeterek kapatır; o zamana dek sütunu
> okuyan akış yoktur. Kalıntıyı sayan sorgular (salt okunur, Burak koşar):
> - Kopyaya bağlı dekont:
>   `SELECT COUNT(*) FROM Payments p JOIN WpfCustomerProjections c ON c.Id = p.WpfCustomerId WHERE c.MergedIntoId IS NOT NULL`
> - Müşterili bağlantısı kalmamış dolu dekont:
>   `SELECT COUNT(*) FROM Payments p WHERE p.WpfCustomerId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM ShopperBroadcasterLinks l WHERE l.ShopperId = p.ShopperId AND l.LicenseId = p.LicenseId AND l.WpfCustomerId IS NOT NULL)`
>
> İleri dönüşte (silmeler yeniden uygulandıktan sonra) biri 0'dan büyükse
> kalıntı S2b'yi bekler; S2b'den sonra ikisi de 0 olmalı.

> **UYARI — Banka Faz 2 S2b tabanı (kişi düzeyi eşleştirme, spec 2026-10-10
> §2.3, §2.5, §15).** S2b göçü (`BankPersonMatchingS2b`) yalnız veri yazar,
> şema aynı; otomatik geri alma (yukarıdaki workflow) güvenli, S2a imajı bu
> veriyle çalışır. Geri alma penceresinin dört kalıntısı var. Sayımlar salt
> okunurdur ve S2b yeniden yayınlanmadan önce koşulur:
> - (1) v2 satırı S2a kuralıyla işlenir. O imajın yeniden hesabı (IBAN
>   hafızası değişince, kaldırmada) satır düzeyi sonucu `MatcherVersion = 2`
>   ve bayat `SupportedByIbanMemory` ile bırakır (S3a okur). Bağdaştırması ve
>   elle eşlemesi v2 satırını satır düzeyinde sınıflar: aynı kişinin öbür
>   satırına giden dekont `Contradicted` yazılır, güncel bloğun çelişkisi
>   şişer. Sayım:
>   `SELECT Status, COUNT(*) FROM PaymentMatches WHERE MatcherVersion = 2 AND UpdatedAt >= '<geri alma anı>' GROUP BY Status`
>   Çelişki payı aynı sorgudur, WHERE'e
>   `AND Status IN ('Contradicted','ManualOnly') AND DecidedAt >= '<geri alma anı>'`
>   eklenir.
> - (2) Pencerede gönderilen dekont müşterisiz kalır (S2a imajı gönderimde
>   yazmaz, göç bir daha koşmaz): temkinli yön, S3a'da fazladan soru. Sayım:
>   `SELECT COUNT(*) FROM Payments WHERE ShopperId IS NOT NULL AND Source = 'Receipt' AND WpfCustomerId IS NULL AND CreatedAt >= '<geri alma anı>'`
> - (3) S2a imajının shopper silmesi bağı ve kararı bağlantının Id'siyle arar,
>   göçün asıl kayda taşıdığını bulmaz. İleri dönünce yeniden uygulamak da
>   bulmaz, çünkü silme bağlantıları siler. Bu yüzden pencerede shopper
>   silmesi ve IBAN talebi uygulanmaz: ikisi de yalnız yönetici eliyle
>   yapılır, talep bekler, S2b yeniden yayınlanınca işlenir. Uygulandıysa
>   pencerenin silmeleri şuradan listelenir:
>   `SELECT DISTINCT SubjectId FROM DataDestructionRecords WHERE [Trigger] = 'shopper-purge' AND OccurredAt >= '<geri alma anı>'`
>   Bunlardan merge öncesi listede (PR gövdesinin sorgu 3d'si; sonucu depo
>   dışında saklanır) olan her shopper'ın oradaki her satırı için, o lisansta
>   kopyayı (K, satırın `WpfCustomerId`'si) gösteren geçici bir bağlantı
>   satırı eklenir (`Platform`, `Username` yer tutucu). Silme, S2b yayındayken
>   yeni talep satırıyla yeniden uygulanır; S2b silmesi K'yı asıl kayda çözer
>   ve bağlantıyı yine siler.
>   Bu onarım yalnız merge öncesi listedeki kopyaları kapsar. S2b yayındayken
>   çözücü kararı ve yeni IBAN bağını iki durumda daha asıl kayda yazar:
>   bağlantı kanıtlı geçici kopyadaysa (liste geçici kopyayı içermez; S2a
>   silmesi telefonu boşalttığı için geçici kopyaya eklenen bağlantıyla
>   yeniden uygulamak kanıtı bulamaz) ve bağlantı listeden sonra bir yarışla
>   kopyada kaldıysa. Bunlarda tek koruma pencerede shopper silmesinin
>   uygulanmamasıdır. Uygulandıysa pencerenin silmelerinin dekontlarına
>   bağlanmış, hâlâ müşterili kararlar listelenir (S2a silmesi bağlantının
>   Id'sindeki kararı zaten boşalttı; kalan müşteri S2b'nin asıl kayda çözdüğü
>   ya da taşıdığı kayıttır):
>   `SELECT DISTINCT pm.LicenseId, pm.ActualWpfCustomerId FROM Payments p JOIN PaymentMatches pm ON pm.PaymentId = p.Id WHERE p.ShopperId IN (<pencerenin silmeleri>) AND pm.ActualWpfCustomerId IS NOT NULL`
>   Her satır için o lisansta o kaydı gösteren geçici bağlantı satırı aynı
>   yolla eklenir ve silme yeniden uygulanır; S2b silmesi kaydın bağını,
>   kararlarını ve projeksiyonunu bulur.
>   S2a imajının iki silmesi IBAN'dan türeyen öneri kuralını (S2b planı
>   Karar 7) da uygulamaz: silinen bağın özetinden gelen havalenin v2 önerisi
>   (kişinin öbür satırına ya da asıl kayda, IBAN destekli; müşterisi silinen
>   kararın ve silinmeyen müşteriye kararlı satırın önerisi de) kalır.
>   S2b'yle yeniden uygulanan shopper silmesi onu bulmaz (kural yalnız o
>   koşunun sildiği bağların özetlerine uygulanır, bağ çoktan silindi); IBAN
>   talebini yeni talep satırıyla yeniden uygulamak bulur. Sayım (açıklaması
>   pencerede saklamayla giden, bağı yaşam döngüsüyle silinmiş satırı da
>   sayar; kural gibi gerçek müşteriye bakmaz):
>   `SELECT COUNT(*) FROM PaymentMatches pm JOIN BankTransactions t ON t.Id = pm.BankTransactionId WHERE pm.ProposedWpfCustomerId IS NOT NULL AND (pm.Layer = 'IbanMemory' OR pm.SupportedByIbanMemory = 1) AND pm.Decision = 'None' AND t.DescriptionPurgedAt >= '<geri alma anı>' AND NOT EXISTS (SELECT 1 FROM CustomerIbanMemories m WHERE m.LicenseId = pm.LicenseId AND m.IbanHash = t.CounterpartyIbanHash)`
>   Sıfırdan büyükse S2b yeniden yayınlandıktan sonra aynı süzgeçle, kuralın
>   değerleriyle onarılır. Kararsız satırda (karar anı boş) öneri, katman,
>   güven, IBAN desteği ve kanıt boşalır, `Proposed` → `NoProposal`. Kararlı
>   satırda (karar anı dolu; gerçek müşteri dolu ya da boş) yalnız öneri,
>   IBAN desteği ve kanıt boşalır, `ManualOnly` → `Contradicted`; gerçek
>   müşteri, karar anı, dekont bağı ve `IbanConfirmedAt` kalır.
>   `MatcherVersion` iki kolda da kalır. UPDATE'le aynı işlemde
>   `PaymentMatches.WpfCustomerId+Evidence` imha kaydı yazılır. Onarım
>   sorgusu o gün yazılır, Burak koşar.
> - (4) O imajın bağdaştırması, bağlantısı kopyada kalmış kişide kararı (yeni
>   IBAN'da bağı da) kopyaya yazar. Sayım:
>   `SELECT (SELECT COUNT(*) FROM PaymentMatches pm JOIN WpfCustomerProjections c ON c.Id = pm.ActualWpfCustomerId AND c.LicenseId = pm.LicenseId WHERE c.MergedIntoId IS NOT NULL AND pm.DecidedAt >= '<geri alma anı>') AS Kararlar, (SELECT COUNT(*) FROM CustomerIbanMemories m JOIN WpfCustomerProjections c ON c.Id = m.WpfCustomerId AND c.LicenseId = m.LicenseId WHERE c.MergedIntoId IS NOT NULL AND m.CreatedAt >= '<geri alma anı>') AS Baglar`
>   Sıfırdan büyükse S2b yeniden yayınlandıktan sonra `MoveCopyBonds` metni
>   (göç dosyasındaki sabit) bir kez elle koşulur; kural okuyucununkiyle
>   aynıdır, tekil indekslere takılmaz. `RederivePaymentCustomers` elle
>   koşulmaz: kanıtlı geçici kopyanın değerini de NULL'a çeker.

> **UYARI — Banka Faz 2 S3a tabanı (değerlendirme, beklenti ve havale
> soruları, spec 2026-10-10 §4.6.1-2, §14, §15).** S3a göçü
> (`BankExpectationsS3a`) yalnız genişletir: dört NULL sütun
> (`PaymentRequestRecordOrders.PriceAtRequest`; `PaymentRequestRecords`'ta
> `ShippingThresholdAtRequest`, `ShippingFeeAtRequest`,
> `RecipientPaysAtRequest`) ve `PaymentShipmentStepOrders.RecordId` NULL'a
> izin verir. Otomatik geri alma (yukarıdaki workflow) güvenli: S2b imajı yeni
> sütunları vermez (NULL kalır) ve adım siparişini okumaz
> (`BankExpectationsS3aMigrationTests`). Göçün `Down`'u kullanılmaz.
>
> Geri alma penceresinde açılan kiraların (`Kind = 0`) `PriceAtRequest`'i ve
> kargo değerleri boş kalır: S2b imajının `begin`'i yazmaz, geri doldurma yok.
> S3a geri gelince bu kiralarda H1/H2 tutmaz, ücret doğmaz, etkin tutar
> istenen tutardır ve kira güvenilmez sayılır (kümesi değişmiş; temkinli yön,
> fazladan soru). Kalıntı beklentinin süresiyle (`ExpectationTtlDays`,
> varsayılan 14 gün) biter. Sayım (salt okunur, S3a yeniden yayınlanmadan
> önce koşulur):
> `SELECT COUNT(*) FROM PaymentRequestRecords WHERE Kind = 0 AND StartedAt >= '<geri alma anı>'`
>
> Prod'da karar satırı, karar olayı ve `BankIbanStates` satırı yoktur: karar
> katmanı bu sürümde kapalı (`DecisionLayerReady`), hiçbir lisans havale
> sorularına açılamaz; okuma denetimi yalnız satır dönen listede yazılır ve
> listeler boştur. Geri alınacak karar verisi yok.
>
> S2b imajının gölge sıfırlaması (Obifin kimlik değişimi) karar kilidini
> almaz: pencerede kimlik değişimi yapılmaz. Karar satırları doğduktan sonra
> (S4) S3a öncesi imaja (S2b imajı dahil) dönülmez. Karar satırını
> eşleştirici, bağdaştırıcı, iki yeniden değerlendirme ve tarama yeniden
> yazmaz (beş kilit); bu kilitler S2b'yle geldi. Satırın iki koruması ise
> S3a'yla geldi: Banka Eşleştirme sayfası karar satırında elle eşlemeyi ve
> kaldırmayı reddeder (S3a planı Karar 12); KVKK silmesi ve IBAN talebi
> karar satırındaki IBAN'dan türeyen öneriyi de boşaltır (Karar 11, spec §16
> madde 11). S2b imajında sayfa satırı `Decision`'a dokunmadan elle eşler ya
> da kaldırır (kaldırma dekontu gap'e döndürür, `ClosedByReceipt` satır
> dekontsuz kalır); silme ve talep o öneriyi bırakır.

> **UYARI — Banka Faz 2 S3b tabanı (onay, tahsis ve geri alma, spec
> 2026-10-10 §2.5, §14, §15).** S3b göçü (`BankSharedIbanS3b`) dar IBAN
> tekilini (`IX_CustomerIbanMemories_LicenseId_IbanHash`) düşürür: bir IBAN
> birden çok müşteriye bağlanabilir; aynı müşteriye ikinci bağ geniş tekilde
> yine 2601 alır. Genişletme değil gevşetme. Tahsise eşzamanlılık jetonu
> ekler (`PaymentExpectationAllocations.ReversedAt`; şema işlemi yok, yalnız
> model). Otomatik geri alma (yukarıdaki workflow) S3a imajını çalıştırır,
> göç kalır: S3a imajı çok bağa hazırdır (`BankSharedIbanS3bMigrationTests`).
> Göçün `Down`'u kullanılmaz.
>
> Pencerede S3a imajının kalıntıları (hiçbiri yanlış veri yazmaz):
> - IBAN öğretimi (`LearnIbanAsync`) özetin bağlarından sırasız tek satır
>   okur: çok bağlı özette başka müşterinin satırına denk gelirse tazelemesi
>   ya da öğretmesi gereken yerde çelişki döner. Bağ tazelenmez, erken
>   silinir (temkinli yön).
> - Eşzamanlı iki öğretim iki müşteriye bağ yazabilir (fazladan soru).
> - Müşteri senkronu IBAN 2601'inde 500 döner (S3b: bir kez yeniden dener,
>   ikincide 409 `sync-conflict`).
> - Kanıt kaybı (`UnbindPaymentsAsync`) banka satırını da boşaltır (prod'da
>   banka satırı yok).
> - Dekontun aday seçimi satır düzeyine döner (fazladan gap).
> - Pencerede onaylanan dekontun `ApprovalSource`'u boş kalır (S3b öncesi
>   dekont gibi sayılır, banka kaynaklı değil); personel onayında
>   `ApprovedByOperatorId` da boş kalır (onaylayan personel kayıtta yok).
>
> Pencere sayımı (salt okunur, S3b yeniden yayınlanmadan önce koşulur; birden
> çok müşteriye bağlı özet sayısı, sırasız okumanın etkilediği özetler):
> `SELECT COUNT(*) FROM (SELECT LicenseId, IbanHash FROM CustomerIbanMemories GROUP BY LicenseId, IbanHash HAVING COUNT(DISTINCT WpfCustomerId) > 1) x`
>
> Prod'da banka satırı, tahsis, kargo adımı, `BankConfirm` bağı ve karar
> olayı yoktur: karar katmanı bu sürümde kapalı (`DecisionLayerReady`),
> geri alınacak karar verisi yok. S2b öncesi imaja (#571'den eski) dönülmez:
> o imajın eşleştiricisi özetin tek bağını okur (`FirstOrDefault`), çok bağlı
> özette rastgele bir müşteriye IBAN önerisi yapar.

> **UYARI — Banka Faz 2 S3d tabanı (kargo adımı, koşucu, karar ve sipariş
> seçimi, spec 2026-10-10 §4.6, §14, §15).** S3d göçü
> (`BankShippingStepsS3d`) yalnız `PaymentShipmentStepOrders.Excluded`'ı
> (NOT NULL DEFAULT 0) ekler. Otomatik geri alma (yukarıdaki workflow) önceki
> imajı çalıştırır, göç kalır; göçün `Down`'u kullanılmaz.
>
> Pencerede önceki imaj:
> - `Excluded`'ı bilmez (INSERT'ini DEFAULT karşılar), boş `RecordId`'li
>   satırı okur.
> - Koşucusu yoktur: adımlar bekler, bağ ve çözme durur.
> - Kargo kararının geri çevrilmesi de durur (soru 8 = 2): `Reverting` adım
>   bekler, dosya kararın hâlinde kalır, geri alma yanıtı kargo alanlarını
>   S3b'nin yer tutucusuyla döner. S3d dönünce koşucu olaydaki kayıtlarla (göç
>   yok) dokunulmamış dosyanın kararını yine geri çevirir; pencerede verilen
>   insan kararı `CommandedAt` ile korunur, son söz
>   `ShipmentDecisionReverted`'ındır.
> - Doğum kuralı yoktur: yeni adım nedensiz `Waiting` doğar, S3d geri gelince
>   koşucu onu sorusuz bağlar.
> - `attach-shipment` işareti tanımaz: işaretli istek eşitlikle düşer (işareti
>   yalnız B-W1 gönderir).
> - `bank-questions enable` iki koşula döner.
> - `shipping-steps` uçları 404.
> - Hangfire `shipping-steps` ve `shipping-steps-alert` işlerinin tipini
>   yükleyemez, "can't be scheduled" logu yazar (ölümcül değil). S3d kalıcı
>   geri çekilirse ikisi panodan ya da `RemoveIfExists` ile silinir.
>
> Pencere sayımı (salt okunur, S3d yeniden yayınlanmadan önce koşulur):
> `SELECT State, Reason, COUNT(*) FROM PaymentShipmentSteps WHERE CreatedAt >= '<geri alma anı>' GROUP BY State, Reason`
>
> Pilottan sonra S3d öncesine dönülmez: geri alınmış ödemenin siparişi
> kargoda kalırdı.

> **UYARI — Banka Faz 2 S3c tabanı (bildirimler, bekçi ve ölçüm, spec
> 2026-10-10 §6, §10, §11.4, §14).** S3c göçü (`BankFeedAlertsS3c`) yalnız
> `BankFeedAlerts` tablosunu ekler. Otomatik geri alma (yukarıdaki workflow)
> önceki imajı çalıştırır, göç kalır; göçün `Down`'u kullanılmaz.
>
> Pencerede önceki imaj:
> - `BankFeedAlerts`'ı bilmez (okumaz, yazmaz).
> - Hangfire `bank-feed-watchdog` işinin tipini yükleyemez, "can't be
>   scheduled" logu yazar (ölümcül değil). Uzun pencerede Hangfire yinelenen
>   işi denemelerden sonra devre dışı bırakabilir ve kuyrukta kalmış tek bir
>   örnek Failed olur. S3c yeniden yayınlanınca açılıştaki `AddOrUpdate` işi
>   yeniden kaydeder; PR gövdesinin D2 ve D4b'si yeniden koşulur. S3c kalıcı
>   geri çekilirse iş panodan ya da `RemoveIfExists` ile silinir.
> - "Yeni dekont" bildirimleri yeniden ad, tutar ve uyarı kodu taşır (KVKK
>   karar 9 pencerede geri döner).
> - Havale bildirimleri ve banka onayının shopper push'u durur; shopper
>   listesi banka satırının referansını yeniden döndürür (prod'da sorular
>   açık lisans ve banka satırı yok).
> - Pencerede yazılan `Evaluated`/`Reevaluated` ve `Confirmed` olayları yeni
>   anahtarları (`decision`, `confirmsProposal`) taşımaz. Ölçüm kutusunda:
>   anahtarsız `Evaluated` sorulan yerine "bilinmiyor"da (`AskedUnknown`) görünür,
>   önerili hareketin kararları uyum ya da çelişkide değil `AgreementUnknown`'dadır;
>   anahtarsız `Confirmed` türüne göre (Evet, Başka müşteri, dekont) olağan
>   sayılır, yalnız uyum hükmü `AgreementUnknown`'a düşer; `Reevaluated`
>   anahtara bakılmadan "yeniden sorulan"da olağan sayılır.
>
> Pencere sayımı (salt okunur, S3c yeniden yayınlanmadan önce koşulur):
> `SELECT Action, COUNT(*) FROM BankDecisionEvents WHERE CreatedAt >= '<geri alma anı>' AND Action IN ('Evaluated', 'Reevaluated', 'Confirmed') GROUP BY Action`

> **UYARI — Banka Faz 2 S4 tabanı (saklama, silme ve karar kilidi, spec
> 2026-10-10 §2.5, §12, §15).** Göç yok. Otomatik geri alma (yukarıdaki
> workflow) S3c imajını çalıştırır.
>
> **Geri almadan önce:** bir lisansta sorular açıksa
> (`SELECT Id FROM Licenses WHERE BankQuestionsEnabled = 1`) önce her biri
> için:
> `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll bank-questions disable --license <id> --apply`
> S3c imajında silme kilidi ve kilit altı kapı yok; açık lisansta silme ile
> karar yazımı yeniden yarışır.
>
> Pencerede S3c imajı:
> - `DecisionLayerReady` false: yeni `enable --apply` reddedilir.
> - Saklama IBAN durumu ve olay silmez; S4 yeniden yayınlanınca ilk koşu
>   yakalar.
> - "Kaldır ve sil", hizmet sonu ve hesap reddi IBAN durumunu silmez.
> - Silme kilidi yok: shopper silmesi ve IBAN talebi kilitsiz koşar;
>   durdurma, "Kaldır ve sil" ve hesap reddinin ilk adımı da özel kilidi
>   almaz. Onayı kaldırılmış hesabın hareketi onay bağdaştırmasında (gölge
>   yolu, gap çözümü) yeniden aday olur (S4 kontrolcü kararı 24 yok); dekont
>   onayı onayı kaldırılmış hesabın sorusunu yeniden kapatabilir (karar 32
>   yok).
> - Shopper silmesi ve IBAN talebi eski dar aramayla koşar (kopyalar, kişinin
>   öbür satırı ve yalnız müşteri kaydıyla bulunan ödeme aranmaz); olayların
>   kişi alanını boşaltmaz, IBAN türevli önerinin olaylarına da dokunmaz
>   (karar 31 yok). Tek istisna elle eşleme denetimi (3c): S3c imajında
>   araması DAHA GENİŞTİR (sınırsız kopya araması; S4'te karar 27 sınırlar),
>   başka hesabın asıl kayda birleşmiş geçici kopyasının denetim ayrıntısı da
>   boşalır.
> - IBAN silme talebi pencerede kapatılmaz ("Sil ve kapat" yapılmaz): S3c
>   imajının talebi IBAN durumunu silmez ve olayların kişi alanını boşaltmaz,
>   kapanışta talebin özeti boşalır ve silme sonradan yeniden uygulanamaz.
>   Talep açık bekler; S4 yeniden yayınlanınca işlenir.
> - Pencerede yapılan shopper silmeleri S4 dönünce `SubjectId` ile yeniden
>   uygulanır (sayım aşağıda): S3c'nin dar araması S4 birleştiricisinin
>   geçici kopyada bıraktığı bağı ve satırları bulamaz.
> - Birleştirici geçici kopyanın bağını ve karar satırını yeniden asıl kayda
>   taşır. Pencerede taşınan bağ ve karar satırı S4 dönünce de asıl kayıtta
>   kalır (kalıcı; S4 yalnız sonraki birleşmelerde kopyada bırakır).
> - Yayıncı silmesi ödemesiz tahsisi silmez ve imha kaydına yazmaz;
>   `Licenses`'a FK yok, lisans silinince satır yetim kalır (bugün satır yok,
>   ilk yazan S5).
> - Olayların `proposed` anahtarını S3c imajının ölçümü okumaz; boşaltılmış
>   olayı önerisiz sayar. Pencerede yazılan `Evaluated` ve `Reevaluated`
>   olayları anahtarsızdır; S4 ölçümü onları eski kuralla (müşteri alanı)
>   okur.
>
> Pencere sayımı (salt okunur, S4 yeniden yayınlanmadan önce koşulur):
> - pencerede eski dar aramayla koşan silmelerin konuları (S4 dönünce bu
>   konular için silme yeniden uygulanır):
>   `SELECT DISTINCT [Trigger], SubjectId, RequestId FROM DataDestructionRecords WHERE OccurredAt >= '<geri alma anı>' AND [Trigger] IN ('shopper-purge','customer-purge','subject-request','admin-remove','service-end','account-rejected')`
> - yetim ödemesiz tahsis:
>   `SELECT COUNT(*) FROM PaymentExpectationAllocations a WHERE a.PaymentId IS NULL AND NOT EXISTS (SELECT 1 FROM Licenses l WHERE l.Id = a.LicenseId)`
> - süresi dolmuş, bağı kalmamış IBAN durumu (S4'ün ilk saklama koşusu
>   siler; bağı yaşayan özetin satırını S4 de silmez):
>   `SELECT COUNT(*) FROM BankIbanStates s WHERE s.LastTransferAt < DATEADD(month, -12, SYSUTCDATETIME()) AND NOT EXISTS (SELECT 1 FROM CustomerIbanMemories m WHERE m.LicenseId = s.LicenseId AND m.IbanHash = s.IbanHash)`
>
> S3a ve S3b bloklarındaki "karar katmanı bu sürümde kapalı" cümleleri yalnız
> o imajlar için geçerlidir; S4'ten o imajlara dönülürse açılmış lisans açık
> kalır.

> **UYARI — Ürün barkodu tabanı (tasarım 2026-12-28 §5.2–§5.7, §6).** Göç
> (`AddProductTargetBarcodes`) yalnız `ProductTargetBarcodes` tablosunu ve iki
> tekil indeksini ekler. Otomatik geri alma (yukarıdaki workflow) önceki imajı
> çalıştırır; göç kalır, `Down` kullanılmaz.
>
> Pencerede önceki imaj:
> - Tabloyu bilmez (okumaz, yazmaz); ürün silme satırları FK kaskadıyla yine
>   götürür.
> - Yeni ürün ve yeni renk numara almaz. Ayırıcısı tabloyu görmez ama sayaç
>   ortak olduğu için yeni beden numarası ürün numarasıyla çakışmaz; yeni imaj
>   dönünce açılışta kuyruğa alınan onarım işi eksikleri tamamlar.
> - Elle beden barkodu bekçisi ve sayaç dokunuşu yoktur: bir bedene ürün
>   barkoduna eşit değer yazılabilir (masaüstü beden barkodunu önce dener, o
>   bedenin kartı açılır).
> - Ad değişimi satırı taşımaz: eski etiket "katalogda yok" der, onarım işi
>   yeni değere yeni numara verir.
> - Eksen değişimi satır silmez; yeni imaj dönünce eksen adı tutmayan satırlar
>   uyur.
> - Bayrağı bilmez: açık olsa da üç alan telde olmaz; basılı ürün etiketleri
>   bir sonraki senkronda "katalogda yok" der, beden etiketleri çalışır.
> - Hangfire `product-barcode-repair` işinin tipini yükleyemez ve "can't be
>   scheduled" yazar (ölümcül değil). Kalıcı geri çekilirse iş panodan ya da
>   `RemoveIfExists` ile silinir.
>
> Pencere sayımı (salt okunur, sahibin onayıyla, yeni imaj yeniden
> yayınlanmadan önce), iki tabloda aynı numara:
> `SELECT COUNT(*) FROM ProductVariants v JOIN ProductTargetBarcodes t ON t.LicenseId = v.LicenseId AND t.Barcode = v.Barcode`

> **Ürün barkodu bayrağı (tasarım 2026-12-28 §5.5).** Bayrak
> (`ProductBarcodes__Enabled`) bütün lisanslar için tek, varsayılanı `false`.
> Açmak üretim ayarıdır: sahibin onayıyla, yayın penceresi dışında, bu işi
> taşıyan masaüstü sürümü yayımlandıktan sonra.
>
> Önce salt okunur denetim (sahibin onayıyla):
> `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll product-barcode-readiness --min-version <sürüm>`
> Çıkış kodu 0 = HAZIR; 1 = eski ya da sürümü kanıtlanamayan etkin cihaz var
> (lisans başına sayılır; cihaz güncellenip yeniden bildirmeli); 2 = kullanım
> ya da bağlantı. Kanıt `enable-order-returns`'ünkiyle aynı (son bildirim
> sürümlüydü).
>
> HAZIR ise `.env`'e `ProductBarcodes__Enabled=true`, ardından
> `docker compose up -d license-server`. Açıldıktan sonra kapatılırsa basılı
> ürün etiketleri bir sonraki senkronda çalışmaz (beden etiketleri çalışır).

> **Havale soruları (banka havalesi onayı, spec 2026-10-10 §2.7, §14).**
> Lisansın havale sorularını YALNIZ CLI açar ve kapatır
> (`Tools/BankQuestionsCommand.cs`); deploy anında hiçbir lisansta açık
> değildir. Komutlar `--apply` olmadan kurudur: koşulları ve yapılacak
> değişikliği basar, hiçbir şey yazmaz. Çıkış kodu 0 = tamam, kuru ya da
> yapılacak bir şey yok; 1 = `--apply`'da koşul tutmuyor ya da eşzamanlı
> değişiklik (hiçbir şey yazılmadı); 2 = kullanım, bağlantı dizesi ya da
> bilinmeyen lisans. Yayın penceresi dışında koş (Paz/Pzt/Çar/Per
> 20:00–01:00 TR değil; prod'a yazım Burak'ın onayıyla).
>
> Açılış, önce kuru:
> `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll bank-questions enable --license <id>`
> Üç koşul da tutuyorsa:
> `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll bank-questions enable --license <id> --apply`
> Koşullar: (1) lisansın satış senkronu kipi On; (2) karar katmanı bu sürümde
> (kod sabiti `DecisionLayerReady`). Koşul 2 kod sabitidir, S4'ten beri
> tutar; `--apply`'ı koşul 1 ve koşul 3 belirler.
> (3) `Bank:MinClientVersion` tanımlı (S3d): kuru koşu "Koşul 3 —
> Bank:MinClientVersion tanımlı" satırını değeriyle basar; boşsa ya da
> ayrıştırılamıyorsa `--apply` reddeder. Değer B-W1'in sürümüdür; CLI onu
> B-W1 ile karşılaştırmaz, doğru sürümü yazmak işletim adımıdır: `.env`'e
> `OrderDeck__Bank__MinClientVersion=<B-W1 sürümü>`, ardından
> `docker compose up -d license-server` (`docker exec` konteynerin ortamını
> okur).
> `BankQuestionsSince` ilk açılışta yazılır ve kapatıp açmakla sıfırlanmaz;
> ondan eski hareketler gölgede kalır.
>
> Pilottan önce kapılar (spec §14):
> - satış senkronu On (koşul 1);
> - karar katmanı bu sürümde (koşul 2; S4'ten beri tutar);
> - kargo hattı canlı: S3d sunucuda, B-W1'in "Kargo kararı bekleyenler" kartı
>   WPF'te, `Bank:MinClientVersion` B-W1 sürümüne ayarlı (koşul 3);
> - saklama ve silme (S4) bayraktan önce prod'da;
> - Faz 2 metni yayında (T1; avukat ve sahip onayı);
> - `bank-data-cleanup --reset-iban-memory` kuru, sonra `--apply` (gündüz);
> - yönetici 2FA'sı: pilotu mu yalnız otomatik onayı mı bekleteceği sahip
>   kararı;
> - pilot yayıncının veri sorumlusu profili dolu (banka modülü profilsiz
>   açılmaz);
> - `Admin__AlertEmail` dolu (bekçinin pilot kapısı: `bank-feed-watchdog`
>   uyarıyı teslimi şart yolda gönderir; boşken uyarı olursa iş Failed,
>   e-posta gitmez).
>
> Pilottan önce bilgi ölçümü (kapı değil, pilotu bekletmez; spec §14): kargo
> kümesi ölçümü, istek anı son 30 güne ve mod On'dan sonraya düşen isteklerin
> kiralı ve `session:` kapsamlı payı (salt okunur sorgu). Soru 6 cevaplandığı
> için sonuç kartın ne sıklıkla açılacağını gösterir.
>
> **Havale sorularında sorun — kill switch.** Önce kuru, sonra yazar:
> `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll bank-questions disable --license <id>`
> `docker exec orderdeck-license dotnet OrderDeck.LicenseServer.dll bank-questions disable --license <id> --apply`
> Koşul ve yapılandırma yok, veri işlemi yok: yalnız bayrak kapanır;
> `BankQuestionsSince` ve otomatik onay bayrağı korunur, verilmiş kararların
> geri alınması açık kalır.

## Masaüstü: satış senkronunu yerelde sıfırlama (≤0.9.10'a dönüş)

Spec 2026-10-13 §8.6. Masaüstü uygulamasını Velopack'le satış senkronundan
önceki bir sürüme (≤0.9.10, yerel şema 48) döndürmek **istisnai bir destek
eylemidir**. Göç 049 yerel veritabanında kalır; eski ikili onun
tetikleyicilerini bilmez ve `Mode = 1` ya da `Authority = 'server'`
durumundan çıkamaz: dekontun kargo adımı, kendi geçmiş yayınlarındaki iptal ve
fiyat düzeltmesi görünür hatayla düşer (dekont ekranı kargo hatasını sessizce
yutar).

**Mod On'da olağan yol Off turu.** Önce lisansı `sales-sync disable --license <id>
--apply` ile Off yap; Ws'nin her PC'de Off turunu bitirdiğini `sales-sync
status`'ta o kopyanın `SeenMode = 0`'ından gör, ancak sonra eski sürümü kur.
Off turu uzak satırları siler, dosya sahipliğini sunucudan alır ve bekleyen
komutları yerel yazıma çevirir; betik bunların yalnız bir kısmını yapabilir.

**Betik her dönüşte, eski sürümü kurmadan önce koşulur** — lisans hiç açılmadıysa
(mod Off) ya da Off turu bittiyse de. Eski ikili Y5'in yerel yolunu bilmez: onun
döneminde iptal edilen bağlı etiket dosya tutarında kalır. Betik Ws'nin türetme
damgalarını (`SalesSyncState.ShipmentsDerivedAt`, `AggregatesDerivedAt`) ve geri
doldurma imlecini (`SyncCursor` `sales-backfill-out`) siler; PC sonra yeniden
Ws'ye güncellenince dosya tutarları ve müşteri toplamları yeniden türetilir,
geçmiş baştan (idempotent) geri doldurulur. Betik koşulmazsa Ws dosyaları yeniden
türetmez; eski sürümde iptal edilip Ws'de geri alınan etiket dosyaya ikinci kez
eklenir (yanlış "ücretsiz kargo"). Mod Off'ta silinecek uzak satır ve bekleyen
komut yoktur.

**Ws açılamıyorsa** (dönüşün en olası nedeni) Off turu koşamaz; lisans sunucuda
zaten Off olmalı. Betik: `deploy/scripts/wpf-sales-sync-reset.sql`. §8.5 adım
2'nin SQL karşılığıdır (uzak etiket, oturum ve `RemoteLiveSession` silinir,
kendi oturumları `Authority = 'local'`, `SalesSyncState.Mode = 0`, müşteri
toplamları kalan etiketlerden yeniden türetilir); kargo dosyalarında sunucunun
`disable` kuralını yerel veriyle uygular. Yalnız yerleşik SQL, tek işlem,
idempotent.

1. **Uygulamayı kapat** (görev yöneticisinde `OrderDeck.App` kalmasın).
2. **Önce kopyala:** `%USERPROFILE%\Documents\OrderDeck\data\orderdeck.db` ve
   (varsa) `orderdeck.db-wal` dosyasını AYRI AYRI tarihli bir klasöre kopyala.
   `-wal` dosyası işlenmemiş son yazımları taşır; yalnız `.db`'yi kopyalamak
   yırtık bir yedek verir. Kopya kişisel veri taşır: işin bitince sil.
3. Betiği, bulunduğu klasörden koş (sqlite3 komut satırı; `-bail` ilk hatada
   durdurur):

   ```bat
   sqlite3 -bail "%USERPROFILE%\Documents\OrderDeck\data\orderdeck.db" ".read wpf-sales-sync-reset.sql"
   ```

   İlk liste **engeller**dir, ikincisi **plan** (yalnız Id ve sayı, ad yok).
   Engel varsa betik `CHECK constraint failed: bekleyen_satis_komutu_var_betik_durdu`
   ya da `…karisik_kargo_dosyasi_var_betik_durdu` ile durur ve **hiçbir satır
   değişmez**:
   - `bekleyen-satis-komutu`: devredilmiş yayından kalan etiketin iptali ya da
     ilk baskısı sunucuya hiç gitmedi. Ws açılabiliyorsa Off turu onu yerel
     yazıma çevirir; açılamıyorsa satırları Burak tek tek değerlendirir.
   - `karisik-kargo-dosyasi`: açık dosya hem bu PC'nin hem başka PC'nin
     etiketlerini taşıyor (iki PC'den yayın açılmış). Sunucu `disable`'da onu
     bağlı tutarı büyük olan kopyaya verir; yerelde karar verilmez. Kararı
     (kargola, alıcı ödesin) önce mod On'dayken ver ya da dosyayı Burak elle
     çözer.
4. Eski sürümü kur ve aç.
5. **Sonra kontrol:** betikte akış yok, yerel kargo aynası son mod On
   turundaki hâlinde kalır; eski ikilinin `shipments/sync`'i açık dosyaların
   tutarını ve durumunu sunucuya yazabilir (kargolanmış dosyayı sunucu yeniden
   açmaz, Shipped tek yönlü). `sales-audit --license <id>` ile o kopyanın açık
   dosyalarını kontrol et.

Betiği aynı veritabanında ikinci kez koşmak hiçbir şeyi değiştirmez. Prova
testi: `Migration049RehearsalTests` (eski sürümün SQL'i betikten önce görünür
biçimde düşer, sonra çalışır; Ws → eski sürüm → Ws gidiş dönüşünde dosya yeniden
türetilir).

## EF migration history bootstrap (one-time, before first Migrate() deploy)

The original deploy used `EnsureCreated()` so the DB has all the schema but no
`__EFMigrationsHistory` table. The app now calls `Database.Migrate()` on
startup; without the history table EF would try to re-apply every migration
and fail with "table already exists".

Apply once before the next deploy:

```bash
scp deploy/bootstrap-migration-history.sql root@<VPS_ADRESI>:/tmp/
ssh root@<VPS_ADRESI>
docker cp /tmp/bootstrap-migration-history.sql orderdeck-sqlserver:/tmp/
docker exec -i orderdeck-sqlserver /opt/mssql-tools18/bin/sqlcmd \
  -S localhost -U sa -P "$SQL_PASSWORD" -d OrderDeckLicense -C -No \
  -i /tmp/bootstrap-migration-history.sql
```

Idempotent — re-running is a no-op.

## Cloud backup setup (Phase 5a)

After initial deploy, bootstrap the AES master key:

```bash
ssh root@<VPS_ADRESI>
/opt/orderdeck/setup-backup-key.sh
```

This generates a 64-hex (32-byte) random key, writes it to `/opt/orderdeck/.env`,
and restarts the license-server. Backups are stored at `/opt/orderdeck/backups/{customerId}/`.

**Rotation (Phase 5b — versioned key ring):** Master keys are now a versioned
ring. Rotating no longer breaks history — old keys stay in the ring and decrypt
the blobs they originally wrote. To rotate:

1. Generate a fresh 64-hex key (`openssl rand -hex 32`).
2. Add it to `.env` at the next free version slot, keeping all existing keys
   in place. For example, going from active=v0 to active=v1:

   ```env
   # Existing legacy field — leave it; it's the v0 key the historical blobs
   # were encrypted with. Removing it would brick those blobs.
   BACKUP_MASTER_KEY=<existing 64-hex>

   # New ring entries
   BACKUP_MASTERKEYS_1=<new 64-hex>
   BACKUP_ACTIVEKEYVERSION=1
   ```
3. Restart the license-server. From now on every new upload writes a v1
   envelope; v0 blobs continue to decrypt with the v0 key.
4. Eventually (when no v0 blobs remain — check via SQL
   `SELECT KeyVersion, COUNT(*) FROM CustomerBackups GROUP BY KeyVersion;`),
   you can remove the v0 key from `.env`. Keep ALL versions referenced by
   any live row.

**Compromise scenario:** if a key version is suspected leaked, bump active
to a fresh version, then audit + delete affected blobs (they're encrypted
under the leaked key, retention can't help). Customers will upload fresh
backups under the new active version.

### Upload size + concurrency budget

`Backup__MaxBlobSizeMb` (64), `Backup__MaxConcurrentUploads` (2) and the
license-server `mem_limit` (1g) share one budget and must be changed together.
The upload path buffers rather than streams — AES-GCM's one-shot API needs the
plaintext and the envelope in memory at the same time — so a request holds
roughly **2 × blob**. Peak is therefore `MaxBlobSizeMb × 2 × MaxConcurrentUploads`
≈ 256 MB.

The per-customer rate limit (`backup-upload`, 6/hour) does **not** bound this:
it is partitioned by customer id, so it caps how often one customer uploads,
not how many upload at once. That is what `MaxConcurrentUploads` is for; when
the gate is full a request gets 503 + `Retry-After` after
`Backup__UploadQueueWaitSeconds`.

> Historical note: this value used to read 200 and had no effect whatsoever.
> The server's default request-body cap (30,000,000 bytes ≈ 28.6 MB) bound
> first, so the app's own 413 branch was unreachable and raising the setting
> changed nothing. The limit is now applied per request, which means the
> configured number is finally the real one.

Sizing reality check: a real installation's `orderdeck.db` was 4.9 MB, 1.6 MB
zipped. Product photos are **not** in the backup (the DB stores only the R2
object key; the bytes sit in a separate on-disk cache), and the stock/catalog
replica is rewritten each sync so it does not grow over time. The terms that
do grow are history: `Label`, `Customer`, `GiveawayParticipant`, `Payment`,
`Shipment`.

### Off-host replication (gecelik cron → R2)

Saha dışı kopyalama **uygulamada değil**, VPS'te cron ile yapılır. Hepsi tek
bucket'ta: `s3://orderdeck-prod-backups/`.

| İçerik | Script | Cron | Uzak nesne |
|---|---|---|---|
| SQL `.bak` | `backup-sql-to-r2.sh` | `0 3 * * *` | `sql-bak/orderdeck-<tarih>.bak.gz.gpg` |
| DataProtection anahtarları | `backup-keys-to-r2.sh` | `30 3 * * *` | `keys/keys-<tarih>.tar.gz.gpg` |
| `.env` | `backup-env-to-r2.sh` | `45 3 * * *` | `env/env-<tarih>.gpg` |
| Müşteri yedek blob'ları | `backup-blobs-to-r2.sh` | `0 4 * * *` | `customer-blobs/…` (AES-256-GCM) |

Dördü birlikte anlamlı: blob'lar şifreli, çözmek için `.env`'deki ana anahtar
gerekli, hangi blob'un hangi anahtar sürümüyle yazıldığı ise SQL'deki
`CustomerBackups.KeyVersion` satırında. Biri eksikse geri dönüş yapılamaz.

**HashKey yedeklenmez.** `.env` yedeği `OrderDeck__Bank__HashKey` satırı süzülerek
alınır: IBAN tanıma kodlarının anahtarı özetlerle aynı kovada ve aynı parolayla
durmasın (KVKK Ö-6). Asıl kopyası parola yöneticisinde; R2'deki eski `env/` yedekleri
30 günde budanınca tek dış kopya odur. Geri yüklemede `.env`'e elle eklenir. Anahtar
kaybolursa eski özetler hiçbir yerde eşleşmez: IBAN hafızası baştan öğrenilir, IBAN'la
açılan banka veri talebi (admin/banka-veri-talepleri) de eski hareketleri ve bağları
bulamaz. O veride (hareketler 180 günde, IBAN bağları en geç 12 ayda silinene kadar)
m. 11 erişim ve silme talepleri karşılanamaz.

Bu yüzden betiği VPS'e ilk kez kurmadan önce parola yöneticisindeki değerin VPS'tekiyle
aynı olduğunu doğrulayın. Değeri ekrana basmadan, iki tarafın özetini karşılaştırın; iki
çıktı aynı olmalı:

```bash
# VPS'te (boş dizenin özeti e3b0c442… çıkarsa satır bu biçimde bulunamadı):
sed -n 's/^OrderDeck__Bank__HashKey=//p' /opt/orderdeck/.env | tr -d '\r\n' | sha256sum
# Kendi makinende; değeri parola yöneticisinden yapıştır, ekrana ve geçmişe düşmez:
read -rs K && printf '%s' "$K" | sha256sum; unset K
```

Betik süzdüğü satır sayısını günlüğe yazar (`hashkey_lines_filtered=1` beklenir).

**Dördü de uzakta şifreli**, ilk üçü aynı GPG parolasıyla
(`/opt/orderdeck/.env-backup-pass`; asıl kopya parola yöneticisinde). Bir süre
`.bak` ve anahtarlar **düz** gidiyordu — o hâlde `.env`'i şifrelemek tiyatroydu:
R2'yi okuyabilen birinin `.env`'e ihtiyacı yok, müşteri verisi zaten `.bak`'ın
içinde, imzalama anahtarları da düz XML olarak yanında. 2026-08-22 restore
tatbikatı bunu somutlaştırdı: tek bir *salt-okunur* R2 token'ıyla tüm prod
veritabanı temiz bir makinede restore edilebildi.

Tehdit modeli: bu şifreleme VPS'i ele geçirene karşı hiçbir şey yapmaz (adam
zaten canlı DB'yi okuyor), **R2'nin veya bir token'ın sızmasına** karşı yapar.
Yereldeki SQL kopyası da şifreli (`orderdeck-<tarih>.bak.gz.gpg`) ve yalnız 1 gün
tutulur (KVKK ön inceleme Ö-12, 2026-10): betik her koşunun başında önceki günlerin
kopyasını siler, koşu düşse de diskte bir günden eski kopya kalmaz (R2'de durur). Düz `.bak`/`.bak.gz`
yalnız şifrelenene kadar yaşar, betik düşerse de silinir; bu klasörde elle
bırakılmış düz `orderdeck-*` kopyaları da ilk gece koşusunda gider. Başka adla
bırakılmış yedeği betik silmez, her gece günlüğe UYARI yazar. Aynı anda tek koşu:
elle başlatılan koşu gece koşusuna denk gelirse kilitte (`/run/orderdeck-sql-backup.lock`)
"başka bir koşu sürüyor" yazıp hiçbir şeye dokunmadan çıkar; bitince yeniden çalıştır.

Anahtarlar `aws s3 sync` yerine **tarihli tarball** olarak gidiyor: sync dosya
başına şifreleme yapamaz. Anahtarlar KB boyutunda ve nadiren değişiyor, her
gece tam anlık görüntü almak bedava — üstelik restore ederken yarı senkronize
bir dizin yerine tutarlı bir halka veriyor.

**Neden uygulama içi replikasyon yok:** eski `Backup:S3` yolu silindi. İki
sebeple: R2'de hiç çalışmazdı (`AuthenticationRegion` ve `DisablePayloadSigning`
eksikti) ve `Task.Run` ile ateşle-unut olduğu için hangi blob'un kopyalandığı
kayda geçmiyordu — süreç yeniden başlayınca (her deploy) uçuştaki iş sessizce
kayboluyordu. `aws s3 sync` yapı gereği artımlı ve tekrar güvenli: bir gece
kaçan dosya ertesi gece gider. Bedeli, kopyanın anlık değil en fazla ~24 saat
gecikmeli olması; blob o sürede zaten yerelde duruyor.

Blob senkronu `--delete` kullanır: retention ve KVKK silme talebi off-site
kopyada da uygulanmalı. R2'de nesne sürümleme **yok** (yalnız prefix bazlı
bucket lock var), o yüzden script'te toplu silme tel tuzağı var — yerel blob
sayısı uzaktakinin yarısının altına düşerse senkron çalışmaz. Kasıtlıysa
`ALLOW_MASS_DELETE=1` ile çalıştır.

#### GPG parolası — kurulum (bir kez, üç script için ortak)

Script'ler parolayı **üretmez**. Üretselerdi parola yalnız bu host'ta yaşayan
bir dosya olurdu ve host'u kaybettiğimizde R2'deki şifreli yedekler de
kullanılamaz hâle gelirdi — yani tam korumaya çalıştığımız senaryoda işe
yaramazdı.

```bash
# 1) Parolayı ÜRET ve ÖNCE parola yöneticine kaydet:
openssl rand -base64 48

# 2) Sonra VPS'e yaz (<VPS_ADRESI>: gerçek adres depo sahibinin yerel
#    notlarında, depoya yazılmaz):
ssh root@<VPS_ADRESI>
umask 077 && printf '%s' '<parola>' > /opt/orderdeck/.env-backup-pass

# 3) Elle bir kez çalıştır ve log'a bak:
/opt/orderdeck/scripts/backup-env-to-r2.sh
```

Script'ler yüklemeden **önce** şifre-çöz turu yapar (şifrele–çöz–`cmp`); tur
başarısızsa yükleme yapılmaz. Şifrelenmiş ama açılamayan bir yedek, hiç yedek
almamaktan kötüdür — felaket anına kadar yedeğin olduğunu sanırsın. Bozuk bir
parola dosyası böylece bozulduğu gece patlar, ihtiyaç duyulduğu gece değil.

**Parolayı döndürürsen eskisini parola yöneticisinden silme.** R2'deki geçmiş
`.gpg` nesneleri eski parolayla şifreli kalır; retention penceresi (30 gün)
dolana kadar iki parola da geçerlidir.

#### Geri yükleme

Parola yalnız parola yöneticisinde olduğu için hepsi elle çözülür:

```bash
gpg --decrypt env-YYYY-MM-DD.gpg          > .env
gpg --decrypt orderdeck-YYYY-MM-DD.bak.gz.gpg | gunzip > orderdeck.bak
gpg --decrypt keys-YYYY-MM-DD.tar.gz.gpg  | tar -xz -C /opt/orderdeck/keys
```

`OrderDeck__Bank__HashKey` satırını parola yöneticisindeki değerle `.env`'e ekleyin (gece
yedeği bu satırı bilerek içermez, KVKK Ö-6), ama uygulamanın **ilk açılışından sonra**:
ilk açılış bu satır olmadan yapılır, satır aşağıdaki "Silmeleri yeniden uygula"nın 2.
adımında eklenir. Satırsız açılışta banka modülü kapalıdır, banka çekimi zamanlanmaz.

R2 kimlik bilgileri **ölen host'ta** (`/root/.aws/credentials`) ve `.env`'in
içinde (`R2__SecretAccessKey`) — ama `.env` R2'nin içinde olduğu için ondan
bootstrap edilemez. Kurtarma **Cloudflare hesabına giriş** gerektirir: panelden
yeni bir *Object Read only* R2 token'ı üretilir. Parola yöneticisinde saklanması
gereken şey uzun ömürlü bir token değil (bayatlar, kimse fark etmez), Cloudflare
hesap erişimidir.

##### Silmeleri yeniden uygula (KVKK)

Yedek, alındığı andan sonra yapılan silmeleri geri getirir. `DataDestructionRecords`
tablosu da aynı veritabanında olduğu için yedek anına sarılır: yeniden uygulamanın
dayanağı tablo değil, saatlik **"[OrderDeck] İmha kaydı özeti"** e-postalarıdır
(`DataDestructionDigestJob`; `Admin__AlertEmail` kutusu). Uygulamayı geri yüklenen
veritabanıyla açtıktan sonra, kullanıcılara açmadan önce:

1. Yedeğin anını not edin (`orderdeck-<tarih>.bak.gz.gpg` → gece koşusunda o günün
   ~03:00 UTC'si; gün içinde elle alınıp aynı adı ezen kopyada R2 nesnesinin zamanı,
   `aws s3 ls`).
2. **Banka çekimi açılmadan önce.** İlk açılış `.env`'de `OrderDeck__Bank__HashKey` satırı
   OLMADAN yapılır: banka modülü kapalı açılır, `obifin-poll`, `obifin-accounts`,
   `bank-match-sweep` ve `bank-feed-watchdog` zamanlanmaz (kayıtlıysa kaldırılır). Aşağıdaki admin/obifin eylemleri
   modül kapalıyken de çalışır.
   - **Yöneticinin durdurduğu bağlantıları yeniden durdurun.** "Durdur"un veritabanı
     dışında izi yoktur: imha kaydına girmez, e-posta gitmez, yalnız aynı veritabanındaki
     `obifin.connection.stop` denetim satırı vardır. Yedek anından sonra durdurulan
     bağlantı geri yüklemede Verified döner, hizmet sonu sayacı da kaybolur. Çekim açılınca
     5 dakika içinde durdurulmuş yayıncının yeni hareketleri yazılır; bu, durdurulan
     bağlantıdan yeni hareket alınmayacağı sözüne aykırıdır. Eski veritabanına erişiliyorsa
     `SELECT LicenseId, DisabledAt FROM ObifinConnections WHERE DisabledByAdmin = 1`
     çıktısını alın; geri yüklenen sistemde bu lisanslardan durumu `Disabled` olmayanlarda
     admin/obifin → "Durdur". Erişilemiyorsa lisansları tutanaktan ya da yayıncı
     yazışmalarından bulun; bulunamazsa tutanağa yazın. Yeniden durdurma `DisabledAt`'i
     bugüne çeker: hizmet sonu silmesi en çok yedeğin yaşı kadar gecikir, bu da tutanağa
     girer. Lisans bitişiyle durmuş bağlantılar için bir şey gerekmez: çekim işi her turdan
     önce onları yeniden durdurur (sayaçları da bugünden başlar). Ters yön güvenlidir:
     yedek anından sonra "Etkinleştir"ilen bağlantı durmuş döner, gerekiyorsa yeniden açın.
   - 4. adımdaki `admin-remove` ve `account-rejected` satırlarını da şimdi uygulayın:
     geri yükleme bağlantıyı ya da hesap onayını geri getirdiyse çekim onların hareketini
     yeniden yazar.
   - Sonra `OrderDeck__Bank__HashKey` satırını parola yöneticisindeki değerle `.env`'e
     ekleyip `docker compose up -d license-server`: banka işleri açılışta yeniden zamanlanır.
3. Hangfire panosundan (`/admin/hangfire`) `bank-data-retention`, `security-data-retention`,
   `backup-monthly-retention` ve `audit-retention`'ı elle tetikleyin: süreye bağlı silmeler
   kendiliğinden yeniden uygulanır (`bank-service-end-purge` ertesi 05:17'de kendisi koşar).
4. Yedek anından sonraki özet e-postalarını açın; her satırı **tetikleyicisine** göre
   yeniden uygulayın (`konu` = ShopperId/CustomerId, `talep` = talep kimliği):
   - `shopper-purge`: admin/shoppers/deletion-requests'te o ShopperId'nin talebi geri
     yüklenmişse yeniden "Sil"; talep yedekten sonra geldiyse satır yoktur — aynı
     ShopperId için `ShopperDeletionRequests`'e talep satırı ekleyip sayfadan işleyin.
   - `customer-purge`: `POST /api/v1/admin/customers/{konu}/purge` (onay e-postası geri
     yüklenen satırdaki adres). Obifin bağlantısı varsa önce admin/obifin → "Kaldır ve sil".
   - `subject-request`: talep satırı geri yüklenmiş ve açıksa admin/banka-veri-talepleri'nde
     yeniden "Sil ve kapat"; yoksa başvurunun aslındaki (yazılı başvuru / e-posta) IBAN'la
     yeni talep açıp silin — talep kapanınca IBAN özeti boşaldığı için kayıt IBAN taşımaz.
     Talebin kayıtlarında yalnız `BankSubjectRequests.IbanHash` hedefi varsa talep silinmemiş,
     kapatılmıştır: geri yüklenen açık talebi ölçütteki sonuçla (`talep kapandı, amaç bitti
     (<sonuç>)`) yeniden kapatın.
   - Hedefi `BankSubjectRequests.IbanHash` olan `admin-remove`, `service-end` ve
     `customer-purge` satırları: lisansın açık banka veri talebini o silme kapatmıştı; aynı
     eylemin yeniden uygulanması onu yeniden kapatır.
   - `admin-remove`: 2. adımda, çekim açılmadan, admin/obifin'de o lisans için yeniden
     "Kaldır ve sil" (Obifin tarafı zaten kaldırıldıysa liste boş döner).
   - `account-rejected`: ölçütteki `#N` reddedilen hesabın Obifin numarasıdır
     (`reddedilen hesap #N (Ö-10)`). admin/obifin'de o lisansın `#N` hesabında yeniden
     "Reddet ve verisini sil" (geri yükleme onayı da geri getirdiyse düğme "Onayı geri al ve
     verisini sil" der; yazılı onay yine hesap numarası). Bunu 2. adımda, çekim açılmadan
     yapın: onay geri geldiyse çekim o hesabın hareketini yeniden yazar.
   - `processor-confirmation`: admin/obifin → "Obifin silme teyidi bekleyenler"de o lisansın
     kaydında yeniden "Teyit alındı" (teyit yazısı KVKK klasöründe). Kayıt yedekten sonra
     açıldıysa önce aynı lisansın `admin-remove` satırı onu yeniden açar.
   - `credential-change`: admin/obifin'de o lisansın Obifin kimliğini yeniden kaydedin.
   - `cleanup`: `bank-data-cleanup --apply` (ve yedekten sonra koşulduysa
     `--reset-iban-memory --apply`) yeniden.
   - `retention`, `service-end`: 3. adım yeterli. Eylemi `run-completed` olan satırlar
     yalnız periyodik işin koştuğunu gösterir, uygulanacak bir şey yoktur. İstisna:
     ölçütünde `kaldırma` geçen `retention` satırı (hedef `CustomerIbanMemories`, yapan
     yöneticinin kimliği) admin/banka-eslestirme'deki bir eşleşme kaldırmasından gelir;
     geri yükleme kaldırılan kararı da geri getirmiştir. Kayıt havaleyi göstermez: o
     lisansta yedek anından sonra kaldırılan kararları yeniden "Kaldır"ın, bilinemiyorsa
     tutanağa yazın (bağ, geri gelen kararın doğrulamasından 12 ay sonra saklama işiyle
     gider).
   Aynı satır birden çok e-postada görünebilir (gönderilip işaretlenemeyen kayıt, geri
   yüklemeden sonra yedekte gönderilmemiş kayıt yeniden gider): yeniden uygulama
   idempotenttir, ikincisi bir şey değiştirmez.
5. Son başarılı özetten sonraki kayıtlar e-postaya girmemiştir: olağan durumda saat
   başı +13'te önceki saatler gider, yani en çok ~1 saat 13 dakika; Hangfire'da
   `data-destruction-digest` Failed görünüyorduysa (SMTP, boş adres) daha fazlası. Yedek
   anından sonra gelmiş ama henüz işlenmemiş başvurular ise hiç imha kaydı bırakmaz, e-posta
   da göndermez; geri yüklemede iz bırakmadan kaybolurlar, oysa m. 13'ün 30 günlük cevap
   süresi işliyor. Aynı aralıkta girilen veri sorumlusu bilgileri (yayıncının adı, adresi,
   KVKK e-postası) de geri sarılır. Eski veritabanına hâlâ erişiliyorsa şu çıktıları alın:
   - `SELECT * FROM DataDestructionRecords WHERE DigestedAt IS NULL OR OccurredAt > '<yedek anı>'`:
     satırları 4. adımdaki gibi uygulayın.
   - `SELECT * FROM ShopperDeletionRequests WHERE RequestedAt > '<yedek anı>' OR HandledAt > '<yedek anı>'`:
     geri yüklenen veritabanında aynı ShopperId için bekleyen ya da 4. adımda eklenmiş talep
     yoksa satırı aynen ekleyin (`Id`, `ShopperId`, `PhoneAtRequest`, `RequestedAt`: süre talebin
     gerçek anından işler) ve hesabı talepteki gibi kapatın:
     `UPDATE Shoppers SET DeletedAt = '<RequestedAt>' WHERE Id = '<ShopperId>' AND DeletedAt IS NULL`.
     İşlenmiş olanları 4. adımdaki `shopper-purge` satırı yeniden işler.
   - `SELECT * FROM BankSubjectRequests WHERE CreatedAt > '<yedek anı>' OR ClosedAt > '<yedek anı>'`
     (`ReceivedAt`'e değil `CreatedAt`'e bakılır: başvuru yedekten önce ulaşıp kaydı sonra
     açılmış olabilir). Geri yüklenen veritabanında olmayan satırı, 4. adımda yeni talep
     olarak yeniden açılanlar hariç, aynen ekleyin: son tarih `DueAt` korunur, kapanmışsa
     kapanışıyla. Geri yüklenmiş ama yedek anından sonra kapanmış talebin kapanışını 4. adım
     yeniden uygular (kapanış imha kaydı yazar); kaydı e-postaya girmediyse ilk sorgunun
     çıktısından.
   - `SELECT * FROM DataControllerProfileVersions WHERE CreatedAt > '<yedek anı>'`: her
     yayıncının en son sürümünü admin'de müşterinin sayfasında (`/admin/customers/<id>`,
     "Veri sorumlusu bilgileri") yeniden girin; yeni bir sürüm numarası alır.

   Bu çıktılar kişisel veri içerir (telefon, kısaltılmış IBAN, şahıs yayıncının adı ve
   adresi): iş bitince silin. Eski veritabanına erişilemiyorsa admin/shoppers/deletion-requests,
   admin/banka-veri-talepleri ve günlükleri o aralık için elle gözden geçirin; o aralıktaki
   başvuruların ve veri sorumlusu düzenlemelerinin kaybolmuş olabileceğini tutanağa yazın.
6. Yeniden uygulanan her silme yeni bir imha kaydı yazar; bitince bir tutanak (tarih,
   yedek anı, uygulanan satır sayısı; 2. adımda yeniden durdurulan bağlantılar ve
   gecikmeleri) KVKK klasörüne eklenir.

##### Masaüstlerinde müşteri senkronunu baştan al

Sunucu veritabanı geri yüklendiyse, silmeler yeniden uygulandıktan sonra her masaüstünde
**Diğer → "Müşteri senkronunu baştan al…"** eylemini koşun (yayın sürerken kapalıdır). Hiçbir kayıt
silinmez: bilgisayar bütün müşterilerini yeniden gönderir, öbür bilgisayarların değişikliklerini
baştan indirir. Bilgisayar geri yüklemeyi çoğu zaman kendisi anlar: sunucu onun akış imlecini geçersiz
bulur (`CursorReset`) ve bilgisayar gönderimini de baştan alır. 055'li bir sürümle (ilk sürüm 0.9.16)
ilk açılışta ise göç akış imlecini SQL'de sıfırladığı için bu işaret görülmez: geri yüklenen sunucuya
eski sürümle hiç bağlanmamış ve 055'li sürüme geçtikten sonra sunucuyla ilk teması geri yüklenen
sunucuyla olan bilgisayar (geri yükleme sırasında kapalı olan da, açıkken sunucuya ulaşamayıp bu arada
indirilmiş güncellemeyle yeniden başlayan da), sunucunun kaybettiği müşteri satırlarını
kendiliğinden yeniden göndermez (yazım düzeltmesi spec 2026-12-22 §11; olasılık çok düşük, kabul
edilen sınır).

#### Bir kereye mahsus: eski şifresiz nesneleri sil

Şifrelemeye geçmeden önce R2'ye **düz** yüklenmiş nesneler retention penceresi
boyunca orada durmaya devam eder ve otomatik temizlik onlara dokunmaz (tarih
eşleşmesi yalnız yeni adlandırmayı tanır — tanımadığı bir şeyi silmesini
istemiyoruz). Şifreli ilk tur başarılı olduktan **sonra** elle:

```bash
aws s3 rm s3://orderdeck-prod-backups/sql-bak/ --recursive --exclude '*' --include '*.bak.gz' --profile r2
aws s3 rm s3://orderdeck-prod-backups/keys/    --recursive --exclude '*' --include '*.xml'    --profile r2
```

## DNS

A record: `license.orderdeckapp.com` → VPS IP (`<VPS_ADRESI>`), TTL 300, NOT proxied.
Caddy will automatically obtain the Let's Encrypt cert on first request once DNS resolves.
