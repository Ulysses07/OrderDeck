using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Hangfire;
using Hangfire.SqlServer;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Backup;
using OrderDeck.LicenseServer.Services.Configuration;
using OrderDeck.LicenseServer.Services.Email;
using OrderDeck.LicenseServer.Services.IntakeForm;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OrderDeck.LicenseServer.Services.Observability;

namespace OrderDeck.LicenseServer;

public class Program
{
    public static async Task Main(string[] args)
    {
        // CLI tool dispatch — short-circuit before the web host is built.
        // Lets us invoke maintenance commands inside the running container
        // (e.g. `docker compose exec license-server dotnet OrderDeck.LicenseServer.dll
        // restore-verify <blob>`) without spinning up Kestrel + SQL + Hangfire.
        if (args.Length > 0 && args[0] == "restore-verify")
        {
            var exit = await OrderDeck.LicenseServer.Tools.RestoreVerify.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == "merge-customer-identities")
        {
            var exit = await OrderDeck.LicenseServer.Tools.MergeCustomerIdentities.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == "group-customers")
        {
            var exit = await OrderDeck.LicenseServer.Tools.GroupCustomers.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == "sales-audit")
        {
            var exit = await OrderDeck.LicenseServer.Tools.SalesAudit.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == "repair-auto-barcodes")
        {
            var exit = await OrderDeck.LicenseServer.Tools.RepairAutoBarcodes.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == "sales-sync")
        {
            var exit = await OrderDeck.LicenseServer.Tools.SalesSync.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == "bank-data-cleanup")
        {
            var exit = await OrderDeck.LicenseServer.Tools.BankDataCleanup.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == "person-balance")
        {
            var exit = await OrderDeck.LicenseServer.Tools.PersonBalanceCommand.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == "bank-questions")
        {
            var exit = await OrderDeck.LicenseServer.Tools.BankQuestionsCommand.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == "iys-reverify")
        {
            var exit = await OrderDeck.LicenseServer.Tools.IysReverify.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == OrderDeck.LicenseServer.Tools.EnableOrderReturns.Command)
        {
            var exit = await OrderDeck.LicenseServer.Tools.EnableOrderReturns.RunAsync(args);
            Environment.Exit(exit);
            return;
        }
        if (args.Length > 0 && args[0] == OrderDeck.LicenseServer.Tools.ProductBarcodeReadiness.Command)
        {
            var exit = await OrderDeck.LicenseServer.Tools.ProductBarcodeReadiness.RunAsync(args);
            Environment.Exit(exit);
            return;
        }

        var builder = WebApplication.CreateBuilder(args);

        // Options binding
        //
        // JWT ayrı duruyor çünkü tek doğrulanan o: yanlış imzalama anahtarıyla
        // açılan sunucu hiçbir belirti vermez, /healthz anonim olduğu için
        // yeşil yanar ve hata ancak sömürüldüğünde görünür. ValidateOnStart
        // konteyneri hiç ayağa kaldırmıyor — kurallar için JwtOptionsValidator.
        builder.Services.AddOptions<JwtOptions>()
            .Bind(builder.Configuration.GetSection("Jwt"))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<JwtOptions>, JwtOptionsValidator>();
        builder.Services.Configure<SmtpOptions>(builder.Configuration.GetSection("Smtp"));
        builder.Services.Configure<OrderDeck.LicenseServer.Services.Sms.NetgsmOptions>(
            builder.Configuration.GetSection("Netgsm"));
        builder.Services.Configure<OrderDeck.LicenseServer.Services.Bank.ObifinOptions>(
            builder.Configuration.GetSection("Obifin"));
        builder.Services.Configure<OrderDeck.LicenseServer.Services.Bank.BankOptions>(
            builder.Configuration.GetSection("OrderDeck:Bank"));
        builder.Services.Configure<BackupOptions>(builder.Configuration.GetSection("Backup"));
        builder.Services.Configure<OrderDeck.LicenseServer.Services.Audit.AuditRetentionOptions>(
            builder.Configuration.GetSection("Audit:Retention"));
        // 90 gün — gizlilik politikasındaki "Güvenlik kayıtları: 90 gün" ile
        // bağlı. Bu değeri değiştiren web/app/(tr)/gizlilik-politikasi ve
        // (en)/privacy-policy metinlerini de, kayıt formundaki kopyayı
        // (Pages/Public/_GizlilikPolitikasi.cshtml) da değiştirmek zorunda;
        // form kopyası değişince KvkkNotice.TextVersion da artar.
        builder.Services.Configure<OrderDeck.LicenseServer.Services.Audit.SecurityDataRetentionOptions>(
            builder.Configuration.GetSection("Audit:SecurityRetention"));

        // DataProtection anahtar halkasının yeri — AÇIKÇA sabitleniyor.
        //
        // Bu çağrı olmadan ASP.NET Core anahtarları `$HOME/.aspnet/DataProtection-Keys`
        // altında tutar. Yani anahtarların yeri, process'in HANGİ KULLANICI olarak
        // koştuğuna bağlıdır. Konteyner root iken bu `/root/...` oluyordu ve compose
        // oraya mount ediyordu; `USER` eklendiği an `$HOME` değişir, uygulama BOŞ bir
        // dizin görür, kendine yeni bir anahtar üretir ve AÇILIŞ BAŞARILI OLUR.
        //
        // Sessiz kaybın bedeli: `WhatsAppAccounts` satırlarındaki erişim token'ı ve
        // iki adımlı doğrulama PIN'i IDataProtector ile şifreli. Anahtar değişince
        // çözülemezler ve `WhatsAppAccountService.TryUnprotect` CryptographicException'ı
        // yutup `null` döndüğü için hiçbir yerde hata görünmez — entegrasyon susar.
        // Yayıncının Embedded Signup'ı baştan yapması gerekir.
        //
        // SetApplicationName ÇAĞIRMA. Uygulama ayracı varsayılan olarak
        // ContentRootPath'tir (konteynerde `/app`) ve amaç zincirinin parçasıdır;
        // değiştirmek yukarıdaki payload'ları aynı şekilde çözülemez hâle getirir.
        //
        // Boş bırakılırsa (dev/test) varsayılan davranış korunur.
        var keysPath = builder.Configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(keysPath))
        {
            Directory.CreateDirectory(keysPath);
            EnsureKeyRingUsable(keysPath);
            builder.Services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        }

        // DbContext (primary — used for all writes + reads when no replica configured).
        builder.Services.AddDbContext<LicenseDbContext>(opt =>
            opt.UseSqlServer(builder.Configuration.GetConnectionString("LicenseDb")));

        // Read-only DbContext for HA-aware deployments. Routes to a SQL Server
        // AlwaysOn read replica when ConnectionStrings:LicenseDbReadOnly is set,
        // else falls back to the primary connection string. Read paths
        // (admin list/detail, customer export) can opt in by injecting
        // LicenseReadOnlyDbContext instead of LicenseDbContext.
        var readOnlyConn = builder.Configuration.GetConnectionString("LicenseDbReadOnly")
                           ?? builder.Configuration.GetConnectionString("LicenseDb");
        builder.Services.AddDbContext<LicenseReadOnlyDbContext>(opt =>
            opt.UseSqlServer(readOnlyConn));

        // Services
        builder.Services.AddSingleton<PasswordHasher>();
        builder.Services.AddScoped<AdminLoginService>();
        builder.Services.AddScoped<ShopperRefreshTokenService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.ShopperCode.IShopperCodeValidator,
            OrderDeck.LicenseServer.Services.ShopperCode.ShopperCodeValidator>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.ShopperPayments.IShopperPaymentRateLimiter,
            OrderDeck.LicenseServer.Services.ShopperPayments.ShopperPaymentRateLimiter>();
        builder.Services.AddSingleton<OrderDeck.PdfParsing.IPdfDekontParser,
            OrderDeck.PdfParsing.PdfDekontParser>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.ShopperPayments.ShopperPaymentSubmissionService>();
        // Dekont kararının (onay/ret) tek çekirdeği: karar kaydı ve yan etkileri.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Payments.PaymentApprovalService>();
        // Ödeme kararının commit sonrası etkileri (etiket, shopper push'u): dekont kararı ve havale onayı ("Evet", S3b) aynı yerden.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Payments.PaymentDecisionEffects>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Shoppers.ShopperPurgeService>();
        builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.Privacy.TcknProtector>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.CustomerIdentityMerger>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.CustomerIdResolver>();
        // Birleşik müşterinin kişi kapsamı (spec 2026-12-21 §8): kill switch (CustomerPersonScope__Enabled, varsayılan
        // true) ve masaüstü komut yollarının sürüm kapısı (CustomerPersonScope__DesktopMinClientVersion, varsayılan
        // 0.9.16). Okuyucu kapsamlı: anahtarı her çağrıda yapılandırmadan okur.
        builder.Services.Configure<OrderDeck.LicenseServer.Services.CustomerSync.CustomerPersonScopeOptions>(
            builder.Configuration.GetSection(OrderDeck.LicenseServer.Services.CustomerSync.CustomerPersonScopeOptions.Section));
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.PersonScopeReader>();
        // Yanlış yazılmış adı düzelt (spec 2026-12-22 §17): kapatma anahtarı (CustomerUsernameFix__Enabled, varsayılan
        // false) yalnız aday arama, önizleme ve uygulamayı açar; okuyanlar her istekte IOptionsMonitor ile okur. Takma ad
        // okuyucusu anahtardan bağımsızdır (§9). Aynı bölümün iki kilit bütçesi açılışta doğrulanır (0 < bütçe <= 30 sn):
        // çıplak sayı gün demektir ("2" = 2 gün, bekleyen istek bağlantıyı günlerce tutardı), 0 ya da eksi bütçe, kilit
        // tutuluyken beklemeden busy verirdi; sunucu açılmaz, deploy geri alınır. Anahtarın okunuşu değişmez.
        builder.Services.AddOptions<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.CustomerUsernameFixOptions>()
            .Bind(builder.Configuration.GetSection(
                OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.CustomerUsernameFixOptions.Section))
            .Validate(o => OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.CustomerUsernameFixOptions
                    .IsValidLockTimeout(o.LockTimeout),
                "CustomerUsernameFix:LockTimeout 0'dan büyük ve en çok 30 sn olmalı (biçim hh:mm:ss; çıplak sayı gün demektir).")
            .Validate(o => OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.CustomerUsernameFixOptions
                    .IsValidLockTimeout(o.PaymentRequestLockTimeout),
                "CustomerUsernameFix:PaymentRequestLockTimeout 0'dan büyük ve en çok 30 sn olmalı (biçim hh:mm:ss; çıplak sayı gün demektir).")
            .ValidateOnStart();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameAliasReader>();
        // Kimlik kuralı (spec 2026-12-22 §7): panel listesi, kartı ve genel arama, takma ada eşleşen taşınan siparişin
        // kimliği yerine asıl kaydınkini gösterir; takma ad okuyucusu gibi anahtardan bağımsızdır.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameIdentityRule>();
        // Senkron itişinin müşteri kilidi (spec 2026-12-22 §10): güncellenen asıl kayıtlar paylaşımlı kilitli. Anahtar değil,
        // hep açık; kapalı örneği yalnız yük ölçümünün tabanı kurar.
        builder.Services.AddSingleton(new OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.CustomerSyncLockPolicy());
        // Ortak bakiye (spec 2026-10-11): kişi, çekim grubu okuyucuları, grup geri alması, toplanmış liste.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.PersonBalance>();
        // Ortak bakiye denetimi (§7.3, §8.1): CLI person-balance verify kendi örneğini kurar, günlük iş DI'dan.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.PersonBalanceVerifier>();
        // Günlük ortak bakiye denetimi (§8.1); takvim SchedulePersonBalanceJobs'ta.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.PersonBalanceVerifyJob>();
        // Eleman başına bölüm yetkisi (spec 2026-12-17): kutucukları açılmış lisansın elemanından istenen panel
        // sürümü; compose ortamından OperatorPanel__MinClientVersion. Boş veya bozuk değerde sunucu açılır, yalnız
        // açılmış lisansın elemanı 409 panel-update-required alır (kapalı-hata). Sahip ve açılmamış lisans etkilenmez.
        builder.Services.AddOptions<OperatorPanelOptions>()
            .Bind(builder.Configuration.GetSection(OperatorPanelOptions.Section));
        builder.Services.AddSingleton<OperatorPanelVersion>();
        // Yayın ve etiket senkronu (spec 2026-10-13): kopya kaydı ve protokolsüz istek izi; ayarlar compose
        // ortamından (SalesSync__MinClientVersion, SalesSync__ScrubOrderTextOnPurge,
        // SalesSync__ForceEndSilenceMinutes). Sessizlik eşiği açılışta doğrulanır: 0 ya da eksi değer başka
        // makinedeki kopyaya canlı yayını beklemeden devrettirirdi (Y7, Y8); sunucu açılmaz, deploy geri alınır.
        builder.Services.AddOptions<OrderDeck.LicenseServer.Services.Sync.SalesSyncOptions>()
            .Bind(builder.Configuration.GetSection(OrderDeck.LicenseServer.Services.Sync.SalesSyncOptions.Section))
            .Validate(o => o.ForceEndSilenceMinutes > 0, "SalesSync:ForceEndSilenceMinutes 0'dan büyük olmalı.")
            .ValidateOnStart();
        // Yayın dışı satış (plan 2026-12-18 D05): "Ürün ekle"nin masaüstü alt sürümü; compose ortamından
        // OffBroadcast__MinClientVersion. Boş ya da bozuk değerde sunucu açılır, add-sale 409 off-broadcast-not-ready alır
        // (kapalı-hata); toplu iptal etkilenmez.
        builder.Services.AddOptions<OrderDeck.LicenseServer.Services.Sync.OffBroadcastOptions>()
            .Bind(builder.Configuration.GetSection(OrderDeck.LicenseServer.Services.Sync.OffBroadcastOptions.Section));
        // İade kuralı (iade planı 2026-12-16 G15): kuralı açılmış lisansın beş satış yolunda istenen masaüstü sürümü;
        // compose ortamından OrderReturns__MinClientVersion. Boş ya da bozuk değerde sunucu açılır, yalnız açılmış
        // lisansın satış yazımları 409 client-update-required alır (kapalı-hata). Açılmamış lisans etkilenmez.
        builder.Services.AddOptions<OrderDeck.LicenseServer.Services.Sync.OrderReturnsOptions>()
            .Bind(builder.Configuration.GetSection(OrderDeck.LicenseServer.Services.Sync.OrderReturnsOptions.Section));
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.OrderReturnsClientGate>();
        // Ürün barkodunun görünürlük bayrağı (ürün barkodu tasarımı §5.5): ProductBarcodes__Enabled, varsayılan false.
        // Kapalıyken numaralar verilir ve aranır, yalnız üç tel alanı yok. Bağlama hoşgörülü (#615 kalıbı): bağlayıcı
        // true/false dışı bir değerde her okumada atar, bayrak her ürün yanıtında okunduğu için katalog 500'e düşerdi.
        // Değer yalnız bool.TryParse tutarsa kullanılır, okunamayan değer kapalı sayılır; uyarı açılışta tek sefer
        // (Build'den sonra). Ortam değişkeni olduğu için IOptions yeter; değişim kapsayıcı yeniden başlatılınca okunur.
        builder.Services.AddOptions<OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeOptions>()
            .Configure<IConfiguration>((o, config) => o.Enabled =
                OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeOptions.ReadEnabled(
                    config[OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeOptions.EnabledKey]));
        // Ortak bakiye (spec 2026-10-11 §7.2, M1): havuz kipinin istemci alt sınırı (Wh) ve enable'ın etkin PC
        // penceresi. Compose ortamından yalnız PersonBalance__MinClientVersion gelir; pencere kod varsayılanı 14
        // (satış senkronu kapısıyla aynı ölçüt). 0 ya da eksi pencere hiçbir PC'yi etkin saymaz ve enable'ın 1.
        // koşulunu boşuna geçirirdi; sunucu açılmaz, deploy geri alınır.
        builder.Services.AddOptions<OrderDeck.LicenseServer.Services.CustomerSync.PersonBalanceOptions>()
            .Bind(builder.Configuration.GetSection(OrderDeck.LicenseServer.Services.CustomerSync.PersonBalanceOptions.Section))
            .Validate(o => o.ActivePcWindowDays > 0, "PersonBalance:ActivePcWindowDays 0'dan büyük olmalı.")
            .ValidateOnStart();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.SalesReplicaService>();
        // Yayının devri (§4.1): sessions/sync, sales/backfill ve onarım işi aynı yazıcıyı kullanır.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.SessionReleaser>();
        // Satış değişiklik akışı (§4.4, GET sales/changes).
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.SalesChangesFeed>();
        // Türetilmiş kargo dosyası (K7, DM7): orders/sync, sales/backfill ve komutlar aynı türetmeyi kullanır.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.ShipmentAmountDeriver>();
        // Satış komutları (§4.6, POST sales/commands): işleme hattı ve tür başına bir işleyici. Kayıtlı olmayan tür
        // 400 unknown-kind alır.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.SalesCommandService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.CancelCommandHandler>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.UncancelCommandHandler>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.SetCodePriceCommandHandler>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.ConfirmBackupCommandHandler>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.AddBackupCommandHandler>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.MarkPrintedCommandHandler>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.ReprintCommandHandler>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.AttachShipmentCommandHandler>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.ShipmentDecisionCommandHandler>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.ForceEndCommandHandler>();
        // Yayın dışı satış (plan 2026-12-18 D04–D06): panelin ve masaüstünün "Ürün ekle"si; açılış kapısı servisin.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.AddSaleCommandHandler>();
        // Kargoya çıkmamış satırların toplu iptali (plan 2026-12-18 D11): müşterinin ship kilidi altında, hepsi ya da
        // hiçbiri.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.Commands.ISalesCommandHandler,
            OrderDeck.LicenseServer.Services.Sync.Commands.CancelUnshippedCommandHandler>();
        // Ödeme isteği kirası (§6.4, POST payment-requests/begin): kişi×kapsamda bilgisayarlar arası tek istek.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.PaymentRequests.PaymentPersonResolver>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.PaymentRequests.PaymentRequestLeaseService>();
        // Kiranın sonu, kayıtların okunması ve ödeme geçmişi (§6.4: finish, GET payment-requests, backfill); iki kipte.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.PaymentRequests.PaymentRequestRecordService>();
        // Devrin ve türetilmiş dosyanın kaçırdığı satırlar (§4.9); takvim ScheduleSalesSyncJobs'ta.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.SalesReleaseRepairJob>();
        // Komut günlüğünün 90 günlük saklaması (§4.9); takvim ScheduleSalesSyncJobs'ta.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sync.SalesCommandLogRetentionJob>();
        // Birleştirme çekirdeği (yazım düzeltme spec 2026-12-22 §7): kimlik birleştirme işi kendi örneğini kendi bağlamı
        // ve birleştiricisinden kurar; bu kayıt yazım düzeltmenin servisleri için.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.CustomerMergeCore>();
        // Kimlik anahtarı onarımının B1 çakışma politikası çağırır (CLI
        // merge-customer-identities kendi örneğini kurar).
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.CustomerIdentityMergeJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Shoppers.OrphanedMediaCleanupJob>();
        // Yayıncı silmesinde lisansın dekont, WhatsApp, yayın paylaşımı ve ürün fotoğrafı nesneleri (KVKK karar 5/6, 23.10.2026).
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Privacy.LicenseMediaPurge>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Privacy.LicenseMediaPurgeJob>();
        builder.Services.AddSingleton<JwtTokenService>();
        builder.Services.AddScoped<RefreshTokenService>();
        builder.Services.AddScoped<OperatorRefreshTokenService>();
        builder.Services.AddScoped<EmailConfirmationService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Licensing.LicenseIssuer>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Licensing.LicenseValidator>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Licensing.ActivationManager>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Audit.AuditRetentionJobs>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Audit.SecurityDataRetentionJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Backup.BackupRestoreDrillJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Backup.BackupOrphanCleanupJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.BroadcastPosts.BroadcastPostCleanupJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Catalog.ProductPhotoOrphanCleanupJob>();
        // Eksik ürün barkodlarını tamamlayan iş (ürün barkodu tasarımı §5.7); takvim ScheduleProductBarcodeJobs'ta.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeRepairJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Catalog.BarcodeAllocator>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Audit.IAuditService,
                                    OrderDeck.LicenseServer.Services.Audit.AuditService>();

        // Sağlayıcı seçimleri (email / SMS / WhatsApp / push / medya) tek kapıdan:
        // ProviderName.Resolve tanınmayan adı açılışta patlatır. Eskiden bunların
        // bir kısmı sessizce yedeğe düşüyordu ve SMS/WhatsApp'ın yedeği hiçbir şey
        // göndermeyen "log" sağlayıcısıydı — bkz. ProviderName sınıf yorumu.
        //
        // Varsayılanı sahte olanlar ResolveLive'dan geçer: üretimde o varsayılana
        // düşmek yasak. E-posta listede yok çünkü onun varsayılanı ("smtp") zaten
        // gerçek sağlayıcı — yanlış yapılandırılırsa gönderim hata verir, sessiz
        // kalmaz.
        var isProduction = builder.Environment.IsProduction();

        var emailProvider = ProviderName.Resolve(
            builder.Configuration, "Email:Provider", "smtp", "smtp", "disk");
        if (emailProvider == "disk")
            builder.Services.AddSingleton<IEmailSender, DiskEmailSender>();
        else
            builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();

        // SMS sender selection (email pattern'iyle aynı). Dev/test → log,
        // prod → Netgsm. Netgsm HttpClient ile typed-client olarak bağlanır.
        var smsProvider = ProviderName.ResolveLive(
            builder.Configuration, isProduction, "Sms:Provider", "log", "log", "netgsm");
        if (smsProvider == "netgsm")
        {
            // Timeout: Netgsm asılı kalırsa forgot-password isteğini default
            // 100sn boyunca bloklamasın (SMS inline await ediliyor).
            var smsTimeout = builder.Configuration.GetValue("Netgsm:TimeoutSeconds", 10);
            builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.Sms.ISmsSender,
                    OrderDeck.LicenseServer.Services.Sms.NetgsmSmsSender>(
                    c => c.Timeout = TimeSpan.FromSeconds(smsTimeout <= 0 ? 10 : smsTimeout));
            // Kiracı kimlikli ticari yol (§1.2) — kimlikler çağrı parametresinden,
            // timeout/BaseUrl merkezî ayardan.
            builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.Sms.ITenantSmsSender,
                    OrderDeck.LicenseServer.Services.Sms.NetgsmTenantSmsSender>(
                    c => c.Timeout = TimeSpan.FromSeconds(smsTimeout <= 0 ? 10 : smsTimeout));
        }
        else
        {
            builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.Sms.ISmsSender,
                OrderDeck.LicenseServer.Services.Sms.LogSmsSender>();
            builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.Sms.ITenantSmsSender,
                OrderDeck.LicenseServer.Services.Sms.LogTenantSmsSender>();
        }
        builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.Sms.SmsOptOutLinks>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sms.SmsCampaignSendJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sms.SmsCampaignRecoveryJob>();

        // İYS onay boru hattı. İstemci, SMS sağlayıcısıyla AYNI koşula bağlı:
        // Netgsm yoksa İYS de yok, çünkü İYS'ye erişim Netgsm aracılığıyla.
        // Dev/test'te kayıt yine toplanır ve Pending'de bekler — işler
        // doğrulanmış NetgsmAccount satırı olmadığı için hiçbir şey göndermez.
        if (smsProvider == "netgsm")
        {
            var iysTimeout = builder.Configuration.GetValue("Netgsm:TimeoutSeconds", 10);
            builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.Iys.IIysClient,
                    OrderDeck.LicenseServer.Services.Iys.NetgsmIysClient>(
                    c => c.Timeout = TimeSpan.FromSeconds(iysTimeout <= 0 ? 10 : iysTimeout));
        }
        else
        {
            builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.Iys.IIysClient,
                OrderDeck.LicenseServer.Services.Iys.NullIysClient>();
        }
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sms.NetgsmAccountService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sms.NetgsmAccountVerifier>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Sms.NetgsmAccountVerifyJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Privacy.TcknBackfillJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.IdentityKeyRepairJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Iys.IysConsentCollector>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Iys.IysConsentPushJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Iys.IysConsentVerifyJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Iys.IysConsentRecoveryJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Iys.IysDepartureRetentionJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Iys.IysMirrorImportJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Iys.IysMirrorSyncJob>();

        // Banka hareketi çekimi (Obifin) — spec docs/superpowers/specs/2026-09-25-obifin-*.md.
        // Obifin'e yalnız beyaz listedeki VPS IP'sinden ulaşılır; Testing ortamı NullObifinClient ile
        // "obifin-not-configured" görür, sessizce boş dönmez. İstemci sertleştirmesi: AddObifinHttpClient.
        if (builder.Environment.IsEnvironment("Testing"))
        {
            builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.Bank.IObifinClient,
                OrderDeck.LicenseServer.Services.Bank.NullObifinClient>();
        }
        else
        {
            AddObifinHttpClient(builder.Services);
        }
        // HashKey yoksa/kısaysa kurucu BankHasher.DisabledMessage ile düşer; sunucu yine açılır (bkz. açılıştaki
        // bankEnabled). Kapsamlılar ortak kapsamlı LicenseDbContext'i paylaşır; işler ChangeTracker.Clear() kullanır.
        builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.Bank.BankHasher>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.ObifinConnectionService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.PaymentMatcher>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.PaymentMatchReconciler>();
        // Dekontun müşterisi ve çift ödeme izleri (spec 2026-10-10 §5-6; S3a): salt okunur, BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankPaymentTraces>();
        // Kişinin istek kayıtlarından beklenti, kalan ve "Evet" listesi (spec 2026-10-10 §2.1, §4.2; S3a): salt okunur.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Expectations.PaymentExpectationReader>();
        // Yazım düzeltmenin açık ödeme isteği soruları (spec 2026-12-22 §6, §8): beklenti okuyucusunun açık kayıtlarından; salt okunur.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameFixOpenRequests>();
        // Yazım düzeltmenin öznesi ve ön koşulları (spec 2026-12-22 §6, §8): T ile R'nin ham okuması, kişileri ve ret kodları.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameFixSubjectReader>();
        // Yazım düzeltme önizlemesi (spec 2026-12-22 §16-2): eski yazıma eşleşen form gönderimleri ve önizleme gövdesi; salt okunur.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameFixForms>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameFixPreviewService>();
        // Yazım düzeltmede gerçek hesap araması (spec 2026-12-22 §16-1): adaylar, sipariş sayıları ve maskeli telefon; salt okunur.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameFixCandidateReader>();
        // Yazım düzeltmede Shopper bağları (spec 2026-12-22 §12): taşınan bağın R'ye karşı yeniden kanıtı ve R'yi kanıtlayan
        // bekleyen bağların bağlanması; kaydetmez, uygulamanın işleminde koşar.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameFixLinks>();
        // Yazım düzeltmenin uygulaması (spec 2026-12-22 §7, §8, §10, §16-3): müşteri ve kargo kilitleri altında tek işlem.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameFixService>();
        // Yazım düzeltmenin geç yazım süpürmesi (spec 2026-12-22 §10): uygulama commit'ten sonra bir kez hemen çağırır, bir kez
        // de 5 dk sonrasına Hangfire'a zamanlar (iş kendi DI kapsamında koşar).
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix.UsernameFixSweepJob>();
        // Tahsisin tek yazıcısı (spec 2026-10-10 §4.2, §5.3; S3b): tahsis satırları ve tahsis yazan ya da geri alan yolların
        // kayıt jetonu artışı yalnız buradandır (finish ve kiranın süre dolumu jetonu kendi yazımlarında artırır); kaydetmez,
        // çağıranın tek SaveChanges'i kaydeder. BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Expectations.PaymentAllocationWriter>();
        // Havalenin değerlendirmesi (spec 2026-10-10 §3 "İlk değerlendirme"; S3a) ve insan kararları ("Evet" dahil, S3b): sink ve
        // tarama çağırır; gölge yol ya da tek kayıtta karar. Tahsis yazıcısını, ödeme kararı etkilerini (etiket, dekont push'u) ve
        // "Evet"in dekont adayları için havale okuyucusunu (BankTransferReader; okuyucu servise bağımlı değil) kullanır.
        // BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankPaymentDecisionService>();
        // Kargo adımının koşucusu (spec 2026-10-10 §4.6.1-4/5; S3d): onaylanan ödemenin siparişlerini commit'ten sonra kargo
        // dosyasına bağlar; satış senkronunun ortak çekirdeklerini (ShipmentBindCore, ShipmentDecisionCore) komut hattı dışında
        // kullanır. Soruların bayrağına, banka anahtarına ve bağlantıya bakmaz: BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Shipping.PaymentShipmentStepRunner>();
        // Shortage kargo sorusu isteğin kalanını izler (spec 2026-10-10 §4.6.1-3; S3d Karar 19): tahsiste ("Evet", bayrak açıkken dekont
        // onayı) kalkar, geri almada yeniden sorulur, koşucu saklı kararı uygulamadan önce ve 5 dakikalık iş kalanı yeniden okur. Karar
        // servisi, koşucu ve iş kullanır; kaydetmez. BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Shipping.ShortageTracker>();
        // Banka kargo adımının eşik sorusu kişi havuzundan (birleşik müşteri spec'i 2026-12-21 §7.1): koşucu, karar servisi ve Shortage
        // izleyicisi okur; salt okuma, kilit almaz. Karar satırda kalır.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Shipping.PersonThresholdPool>();
        // Kargo adımının 5 dakikalık işi ve günlük uyarısı (spec 2026-10-10 §4.6.1-3/4/5, §14; S3d): vadesi gelen adımları koşucuya
        // verir, kapanmış dosyada karar sorusunu ve kalanı kapanan Shortage sorusunu (Karar 19) kaldırır, bir günü geçen adımı
        // yöneticiye yazar; takvim ScheduleShippingStepJobs'ta.
        // Commit sonrası tetik (S3d Karar 7) adımları Hangfire kuyruğuna alır; alamazsa log, iş telafi eder. BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Shipping.PaymentShipmentStepJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Shipping.ShippingStepTrigger>();
        // Kargo adımı listesi ve sipariş seçme kartının adayları (spec 2026-10-10 §6 shipping-steps, §4.6.2; S3d Görev 10): panel ve
        // WPF okur; salt okunur, kilit almaz. Aday kümesinin kodu decide'ın (Görev 11) kilit altındaki doğrulamasıyla tektir (H4).
        // Soruların hâline bakmaz (üç hâlde açık): BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Shipping.ShippingStepReader>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Shipping.ShippingStepCandidates>();
        // Masaüstünün kargo kararı ve sipariş seçimi (spec 2026-10-10 §4.6.2, §6 decide; S3d Görev 11): adımın satırının ship kilidi
        // altında kümeyi bağlar ve kararı uygular (koşucunun çekirdekleriyle, komut hattı dışında), commit sonrası tetik ve etiket.
        // Soruların hâline bakmaz (üç hâlde açık): BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.Shipping.ShippingStepDecisionService>();
        // Havale listesi ve sayacı (spec 2026-10-10 §6, §8; S3a): panel ucu ve sales/state okur, liste okuma denetimini yazar.
        // BankHasher İSTEMEZ: anahtarsız modülde sayaç durdurulmuş ya da kapalı döner, sales/state düşmez.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankTransferReader>();
        // Durdur/Etkinleştir/Kaldır ve sil, hizmet sonu yerel silmesi, hesap reddi (KVKK K-6, Ö-9, Ö-10). BankHasher İSTEMEZ
        // (bağdaştırıcı da istemez): anahtarsız modülde de durdurma ve silme çalışır.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankConnectionTerminator>();
        // IBAN ile banka verisi talebi (KVKK K-7). BankHasher yalnız talep açarken (çağıran verir): anahtarsız modülde de açık
        // talepler kapatılıp silinebilir.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankSubjectRequestService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.PaymentMatchMetrics>();
        // Karar katmanının ölçümü (spec 2026-10-10 §4.5, §11.4; S3c): salt okur, yalnız bağlam. BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankDecisionMetrics>();
        // Dekont onayı bu işi ApprovalDelay sonrasına zamanlar (PaymentApprovalService.ApproveAsync); tekrarlayan iş değil.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.PaymentMatchReconcileJob>();
        // İstisna: sink çekim işinin bağlamını PAYLAŞMAZ — koşu başına kendi alt kapsamını açar (bkz. sınıf özeti).
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.IBankTransactionSink,
            OrderDeck.LicenseServer.Services.Bank.MatchingBankTransactionSink>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.ObifinPollJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.ObifinAccountRefreshJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Observability.AdminJobAlerts>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Privacy.DataDestructionDigestJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankDataRetentionJob>();
        // Yayıncıya havale bildirimi (spec 2026-10-10 §6 "Yayıncıya push"; S3c planı Karar 4): taramanın koşuda yeni doğan
        // sorularını lisans başına tek bildirimle gönderir; gönderim anında hâli yeniden okur, hiç fırlatmaz. BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankTransferNotifier>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankMatchSweepJob>();
        // Besleme bekçisi (spec 2026-10-10 §14 "Gözlem"; S3c planı Karar 7-8): sorular açık lisansın bayat beslemesini, takılı
        // hareketini ve kalıcı bağlantı hatasını lisans × neden başına günde bir yöneticiye yazar; takvim ScheduleBankJobs'ta.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankFeedWatchdogJob>();
        // Hizmet sonu + 30 gün yerel silme ve Obifin tarafının hatırlatması (KVKK K-6, Ö-9). BankHasher İSTEMEZ.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Bank.BankServiceEndPurgeJob>();
        builder.Services.AddScoped<PasswordResetCodeService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Auth.PasswordResetCodeCleanupJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.WhatsApp.WaSendAttemptCleanupJob>();

        builder.Services.AddSingleton<UnsubscribeTokenSigner>();
        builder.Services.AddScoped<EmailSendCoordinator>();
        builder.Services.AddScoped<ReminderJobs>();
        builder.Services.AddScoped<PasswordResetService>();
        builder.Services.AddScoped<AdminActionEmailService>();
        builder.Services.AddScoped<IntakeFormService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Stock.StockLedgerWriter>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Stock.StockBalanceService>();
        // İade ekranının okumaları (iade planı G22): lisans çağıranda çözülür.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Returns.ReturnQueries>();
        // Bekleyen değişim notunun elle kapatılması (G25); G27 kapatma ucu kullanır.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Returns.PendingExchangeService>();
        // İade paketinin tek işlemli kaydı (G28) ve alacak yazıcısı (G24); G29 kayıt ucu kullanır.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Returns.ReturnBalanceWriter>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Returns.ReturnService>();
        // Kesinleşmiş iade bildirimini lisansın hattından gönderen iş (G30); takvim ScheduleReturnJobs'ta.
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Returns.ReturnNotificationJob>();
        builder.Services.AddSingleton<WhatsAppLinkBuilder>();
        // Tekil: bağımlılıkları (IHttpClientFactory/IMemoryCache/IConfiguration) tekil.
        // Cache'in paylaşılması önemli — istemcinin canlı doğrulaması ile gönderimdeki
        // sunucu doğrulaması aynı 1 saatlik girdiyi kullansın.
        builder.Services.AddSingleton<IYouTubeChannelResolver, YouTubeChannelResolver>();

        // WhatsApp Cloud API — SMS/Push pattern'iyle aynı. Dev/test → log
        // (gerçek çağrı yok), prod → cloud (Graph API, typed HttpClient).
        // Tenant-aware: gönderim kimlikleri çağrı başına WhatsAppSendContext'ten.
        builder.Services.Configure<OrderDeck.LicenseServer.Services.WhatsApp.WhatsAppOptions>(
            builder.Configuration.GetSection("OrderDeck:WhatsApp"));
        var waProvider = ProviderName.ResolveLive(
            builder.Configuration, isProduction, "OrderDeck:WhatsApp:Provider", "log", "log", "cloud");
        if (waProvider == "cloud")
        {
            var waTimeout = builder.Configuration.GetValue("OrderDeck:WhatsApp:TimeoutSeconds", 15);
            builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.WhatsApp.IWhatsAppSender,
                    OrderDeck.LicenseServer.Services.WhatsApp.CloudApiWhatsAppSender>(
                    c => c.Timeout = TimeSpan.FromSeconds(waTimeout <= 0 ? 15 : waTimeout));
        }
        else
            builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.WhatsApp.IWhatsAppSender,
                OrderDeck.LicenseServer.Services.WhatsApp.LogWhatsAppSender>();

        // Embedded Signup Graph istemcisi — gönderenden AYRI kayıtlı: sağlayıcı
        // "log" olsa da (dev) onboarding uçları derlenebilir/test edilebilir olmalı.
        var waOnboardTimeout = builder.Configuration.GetValue("OrderDeck:WhatsApp:TimeoutSeconds", 15);
        builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.WhatsApp.IWhatsAppOnboardingClient,
                OrderDeck.LicenseServer.Services.WhatsApp.WhatsAppOnboardingClient>(
                c => c.Timeout = TimeSpan.FromSeconds(waOnboardTimeout <= 0 ? 15 : waOnboardTimeout));

        // Şablon kataloğu da sağlayıcıdan bağımsız: onboarding istemcisiyle aynı
        // gerekçe. Bağlı hesabı olmayan lisans zaten uçta 503 alıyor, yani "log"
        // modunda Graph'a hiç çıkılmıyor.
        builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.WhatsApp.IWhatsAppTemplateCatalog,
                OrderDeck.LicenseServer.Services.WhatsApp.WhatsAppTemplateCatalog>(
                c => c.Timeout = TimeSpan.FromSeconds(waOnboardTimeout <= 0 ? 15 : waOnboardTimeout));

        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.WhatsApp.WhatsAppAccountService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.WhatsApp.WhatsAppMessagingService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.WhatsApp.WhatsAppInboundJob>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.WhatsApp.LabelRuleApplier>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.WhatsApp.WaDekontExtractor>();

        // Medya indirici sağlayıcıdan bağımsız kayıtlı: log modunda da inbound
        // job onu ister, gerçek token olmadığı için Graph çağrısı uyarı loglayıp
        // boş döner (mesaj yine kaydedilir). Timeout sender'la aynı.
        var waMediaTimeout = builder.Configuration.GetValue("OrderDeck:WhatsApp:TimeoutSeconds", 15);
        builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.WhatsApp.WhatsAppMediaDownloader>(
            c => c.Timeout = TimeSpan.FromSeconds(waMediaTimeout <= 0 ? 15 : waMediaTimeout));

        // Facebook OAuth (masaüstü sohbet/moderasyon app'i — WhatsApp app'inden
        // AYRI). Yapılandırma yoksa uçlar 503 döner, o yüzden istemci koşulsuz
        // kayıtlı: "log modu" gibi bir alternatif yol yok, takas ya sunucuda
        // yapılır ya hiç yapılmaz.
        builder.Services.Configure<OrderDeck.LicenseServer.Services.Facebook.FacebookOptions>(
            builder.Configuration.GetSection("OrderDeck:Facebook"));
        var fbTimeout = builder.Configuration.GetValue("OrderDeck:Facebook:TimeoutSeconds", 15);
        builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.Facebook.IFacebookOAuthExchanger,
                OrderDeck.LicenseServer.Services.Facebook.FacebookOAuthExchanger>(
                c => c.Timeout = TimeSpan.FromSeconds(fbTimeout <= 0 ? 15 : fbTimeout));

        // Kayıt formunun ayarları (spec 2026-12-23 §7): şirket adına fatura anahtarı (IntakeForm__CompanyInvoiceEnabled,
        // varsayılan false). Form sayfası her GET ve POST'ta IOptionsMonitor ile okur. Bağlama hoşgörülü (F1 incelemesi):
        // bağlayıcı true/false dışı bir değerde her okumada atar, form (müşterinin tek kayıt yolu) 500 dönerdi. Değer yalnız
        // bool.TryParse tutarsa kullanılır, okunamayan değer kapalı sayılır; uyarı açılışta tek sefer (Build'den sonra).
        // Değişim izlemesi Configure(section)'daki gibi sürer: yapılandırma yeniden yüklenince IOptionsMonitor yeniden okur.
        builder.Services.AddOptions<OrderDeck.LicenseServer.Services.IntakeForm.IntakeFormOptions>()
            .Configure<IConfiguration>((o, config) => o.CompanyInvoiceEnabled =
                OrderDeck.LicenseServer.Services.IntakeForm.IntakeFormOptions.ReadEnabled(
                    config[OrderDeck.LicenseServer.Services.IntakeForm.IntakeFormOptions.CompanyInvoiceEnabledKey]));
        builder.Services.AddSingleton<IOptionsChangeTokenSource<OrderDeck.LicenseServer.Services.IntakeForm.IntakeFormOptions>>(
            sp => new ConfigurationChangeTokenSource<OrderDeck.LicenseServer.Services.IntakeForm.IntakeFormOptions>(
                sp.GetRequiredService<IConfiguration>()));
        // Kayıt formu "hesabını bağla" girişleri (Faz 2). Store singleton: state ve
        // bağlı kimlik süreç içi IMemoryCache'te yaşıyor — YouTubeChannelResolver'la
        // aynı gerekçe, tek konteyner var, dağıtık cache gerekmez.
        builder.Services.Configure<OrderDeck.LicenseServer.Services.IntakeForm.Login.IntakeLoginOptions>(
            builder.Configuration.GetSection(
                OrderDeck.LicenseServer.Services.IntakeForm.Login.IntakeLoginOptions.SectionName));
        builder.Services.Configure<OrderDeck.LicenseServer.Services.Instagram.InstagramDmOptions>(
            builder.Configuration.GetSection(
                OrderDeck.LicenseServer.Services.Instagram.InstagramDmOptions.SectionName));
        builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.Instagram.IntakeIgTokenService>();
        builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.IntakeForm.Login.IntakeLinkStore>();
        builder.Services.AddHttpClient<
            OrderDeck.LicenseServer.Services.IntakeForm.Login.IGoogleChannelClient,
            OrderDeck.LicenseServer.Services.IntakeForm.Login.GoogleChannelClient>();
        builder.Services.AddHttpClient<
            OrderDeck.LicenseServer.Services.IntakeForm.Login.IFacebookNameClient,
            OrderDeck.LicenseServer.Services.IntakeForm.Login.FacebookNameClient>();
        builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.Instagram.InstagramPrivateReplyClient>();
        builder.Services.AddHttpClient<OrderDeck.LicenseServer.Services.Instagram.InstagramAccountService>();
        builder.Services.AddScoped<OrderDeck.LicenseServer.Services.Instagram.InstagramLiveCommentJob>();

        builder.Services.AddSingleton<BackupStorageService>();
        // Singleton ŞART: süreç başına tek sayaç olmasının bütün amacı bu.
        builder.Services.AddSingleton<BackupUploadThrottle>();
        builder.Services.AddScoped<BackupRetentionService>();
        builder.Services.AddScoped<BackupMonthlyRetentionJob>();
        builder.Services.AddScoped<BackupViewerService>();

        // Push notifications. Provider: "stub" (default) veya "fcm".
        // PR #51 (2026-05-14) — stub log-only fan-out.
        // PR Push Faz 2 (2026-05-15) — gerçek FCM (FirebaseAdmin SDK).
        var pushProvider = ProviderName.ResolveLive(
            builder.Configuration, isProduction, "OrderDeck:Push:Provider", "stub", "stub", "fcm");
        if (pushProvider == "stub")
        {
            builder.Services.AddScoped<
                OrderDeck.LicenseServer.Services.Push.INotificationSender,
                OrderDeck.LicenseServer.Services.Push.StubNotificationSender>();
        }
        else
        {
            // Bind options + initialize FirebaseApp singleton fail-fast.
            var fcmOptions = new OrderDeck.LicenseServer.Services.Push.FcmOptions();
            builder.Configuration.GetSection("OrderDeck:Push:Fcm").Bind(fcmOptions);
            builder.Services.AddSingleton(fcmOptions);

            var messaging = OrderDeck.LicenseServer.Services.Push
                .FcmNotificationSender.InitializeMessaging(fcmOptions);
            builder.Services.AddSingleton(messaging);
            // Dış FCM çağrısı; alıcı seçimi ve ileti hazırlığı göndericide (Y19).
            builder.Services.AddSingleton<
                OrderDeck.LicenseServer.Services.Push.IFcmBatchTransport,
                OrderDeck.LicenseServer.Services.Push.FcmBatchTransport>();

            builder.Services.AddScoped<
                OrderDeck.LicenseServer.Services.Push.INotificationSender,
                OrderDeck.LicenseServer.Services.Push.FcmNotificationSender>();
        }

        // Broadcast media storage — provider seçimi (stub | r2)
        // Provider: appsettings.json "OrderDeck:BroadcastMedia:Provider" = "stub" | "r2"
        var bmProvider = ProviderName.ResolveLive(
            builder.Configuration, isProduction, "OrderDeck:BroadcastMedia:Provider", "stub", "stub", "r2");
        if (bmProvider == "stub")
        {
            builder.Services.AddSingleton<
                OrderDeck.LicenseServer.Services.BroadcastPosts.IBroadcastMediaStorage,
                OrderDeck.LicenseServer.Services.BroadcastPosts.StubBroadcastMediaStorage>();
        }
        else
        {
            var r2Opt = new OrderDeck.LicenseServer.Services.BroadcastPosts.R2Options();
            builder.Configuration.GetSection("R2").Bind(r2Opt);
            builder.Services.AddSingleton(r2Opt);
            builder.Services.AddSingleton<
                OrderDeck.LicenseServer.Services.BroadcastPosts.IBroadcastMediaStorage,
                OrderDeck.LicenseServer.Services.BroadcastPosts.R2BroadcastMediaStorage>();
        }

        // Shopper payment storage — same provider selection as broadcast media (stub | r2)
        // R2Options already registered as singleton above when bmProvider == "r2".
        if (bmProvider == "stub")
        {
            builder.Services.AddSingleton<
                OrderDeck.LicenseServer.Services.ShopperPayments.IShopperPaymentStorage,
                OrderDeck.LicenseServer.Services.ShopperPayments.StubShopperPaymentStorage>();
        }
        else
        {
            builder.Services.AddSingleton<
                OrderDeck.LicenseServer.Services.ShopperPayments.IShopperPaymentStorage,
                OrderDeck.LicenseServer.Services.ShopperPayments.R2ShopperPaymentStorage>();
        }

        // WhatsApp medyası aynı bucket'ı paylaşır ("wa/" öneki) → aynı provider seçimi.
        if (bmProvider == "stub")
        {
            builder.Services.AddSingleton<
                OrderDeck.LicenseServer.Services.WhatsApp.IWhatsAppMediaStore,
                OrderDeck.LicenseServer.Services.WhatsApp.InMemoryWhatsAppMediaStore>();
        }
        else
        {
            builder.Services.AddSingleton<
                OrderDeck.LicenseServer.Services.WhatsApp.IWhatsAppMediaStore,
                OrderDeck.LicenseServer.Services.WhatsApp.R2WhatsAppMediaStore>();
        }

        // JWT auth — two schemes (use IOptions so tests can override Jwt:SecretKey via config)
        builder.Services.AddAuthentication()
            .AddJwtBearer("Bearer-Customer", _ => { })
            .AddJwtBearer("Bearer-Admin", _ => { })
            .AddJwtBearer("Bearer-Shopper", _ => { })
            .AddCookie("AdminCookie", o =>
            {
                o.LoginPath = "/admin/login";
                o.AccessDeniedPath = "/admin/login";
                o.LogoutPath = "/admin/logout";
                o.ExpireTimeSpan = TimeSpan.FromHours(8);
                o.SlidingExpiration = true;
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                // Always, SameAsRequest DEĞİL. SameAsRequest çerezin Secure
                // bayrağını Request.Scheme'e bağlar; scheme ise ters vekil
                // arkasında yalnız UseForwardedHeaders varsa doğrudur. Yani
                // oturum çerezinin korunması, pipeline'ın en başındaki başka
                // bir middleware'in varlığına bağlı kalıyordu — o middleware
                // bugüne kadar yoktu ve çerez üretimden Secure'suz çıkıyordu.
                // Always bu bağı tamamen koparır: kimse Secure'u kazara
                // düşüremez.
                o.Cookie.SecurePolicy = AdminCookieSecurePolicy(builder.Environment);
                o.Cookie.Name = "OrderDeckAdmin";
            });

        // CSRF çerezi de aynı kurala tabi. Varsayılanı CookieSecurePolicy.None,
        // yani hiç ayarlanmazsa Secure bayrağı HİÇ çıkmaz — üretimde bugün
        // durum buydu.
        builder.Services.AddAntiforgery(o =>
        {
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = AdminCookieSecurePolicy(builder.Environment);
        });

        builder.Services.AddOptions<JwtBearerOptions>("Bearer-Customer")
            .Configure<IOptions<JwtOptions>>((o, jwtOpts) =>
            {
                var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOpts.Value.SecretKey));
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true, ValidIssuer = jwtOpts.Value.Issuer,
                    ValidateAudience = true, ValidAudience = JwtOptions.CustomerAudience,
                    ValidateIssuerSigningKey = true, IssuerSigningKey = key,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30)
                };
                o.Events = new JwtBearerEvents { OnTokenValidated = ValidateOperatorAsync };
            });

        builder.Services.AddOptions<JwtBearerOptions>("Bearer-Admin")
            .Configure<IOptions<JwtOptions>>((o, jwtOpts) =>
            {
                var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOpts.Value.SecretKey));
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true, ValidIssuer = jwtOpts.Value.Issuer,
                    ValidateAudience = true, ValidAudience = JwtOptions.AdminAudience,
                    ValidateIssuerSigningKey = true, IssuerSigningKey = key,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30)
                };
            });

        builder.Services.AddOptions<JwtBearerOptions>("Bearer-Shopper")
            .Configure<IOptions<JwtOptions>>((o, jwtOpts) =>
            {
                var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOpts.Value.SecretKey));
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true, ValidIssuer = jwtOpts.Value.Issuer,
                    ValidateAudience = true, ValidAudience = JwtOptions.ShopperAudience,
                    ValidateIssuerSigningKey = true, IssuerSigningKey = key,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30)
                };
                o.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async context =>
                    {
                        var shopperId = context.Principal?.GetShopperId();
                        if (shopperId is null)
                        {
                            context.Fail("shopper-id-missing");
                            return;
                        }

                        var claim = context.Principal!
                            .FindFirst(TenantClaims.ShopperAuthVersion)?.Value;
                        var tokenVersion = int.TryParse(claim, out var parsed)
                            ? parsed
                            : 0;
                        var db = context.HttpContext.RequestServices
                            .GetRequiredService<LicenseDbContext>();
                        var currentVersion = await db.Shoppers
                            .AsNoTracking()
                            .Where(s => s.Id == shopperId && s.DeletedAt == null)
                            .Select(s => (int?)s.AuthVersion)
                            .SingleOrDefaultAsync(context.HttpContext.RequestAborted);
                        if (currentVersion is null || currentVersion.Value != tokenVersion)
                            context.Fail("shopper-token-revoked");
                    }
                };
            });

        builder.Services.AddAuthorization(opt =>
        {
            opt.AddPolicy("AdminOnly", p => p
                .AddAuthenticationSchemes("AdminCookie")
                .RequireAuthenticatedUser());
        });

        // Rate limiting
        builder.Services.AddRateLimiter(opt =>
        {
            opt.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            opt.AddPolicy("auth-login", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromMinutes(1)
                    }));
            // Razor /admin/login. Kendi politikası var çünkü Razor Pages'te sayfa
            // TEK uç: aynı politika GET'i de sayardı ve giriş formunu birkaç kez
            // yenileyen operatör kendi giriş sayfasından 429 yerdi. Bu yüzden
            // yalnız POST bölümleniyor, GET limitsiz geçiyor.
            //
            // Asıl koruma bu değil, hesap kilidi (AdminLoginService): IP başına
            // sınır IP döndüren saldırganı durdurmuyor. Buradaki yalnız sel kapağı.
            opt.AddPolicy("admin-login", ctx =>
                HttpMethods.IsPost(ctx.Request.Method)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 5,
                            Window = TimeSpan.FromMinutes(1)
                        })
                    : RateLimitPartition.GetNoLimiter<string>("admin-login-get"));
            opt.AddPolicy("auth-register", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 3,
                        Window = TimeSpan.FromMinutes(1)
                    }));
            opt.AddPolicy("auth-refresh", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromMinutes(1)
                    }));
            // Shopper parola akışları (unut / sıfırla / değiştir). auth-login
            // kovasını PAYLAŞMIYOR: parolasını unutan kullanıcı önce birkaç kez
            // yanlış girip sonra "parolamı unuttum"a basıyor — aynı kovada
            // olsalardı tam da yardıma ihtiyacı olan kişi 429 yerdi.
            // Asıl korumalar serviste (OTP deneme sayacı, SMS maliyet tavanı);
            // buradaki yalnız sel kapağı, o yüzden cömert.
            opt.AddPolicy("shopper-password", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(1)
                    }));
            // Shopper "SMS gelmedi" tırmandırma ucu. Anonim ve her çağrı bağlı
            // her yayıncıya bir destek talebi satırı + bir push demek: tek bir
            // telefon numarası bilinerek döngüye sokulursa yayıncının telefonu
            // bildirime boğulur, tablo şişer. SMS akışının aksine burada servis
            // içinde bir tavan yok, tek koruma bu. Limit dar tutuldu; gerçek
            // kullanımda kişi başı günde bir-iki denemeden fazlası anlamsız.
            opt.AddPolicy("shopper-support-escalate", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 3,
                        Window = TimeSpan.FromHours(1)
                    }));
            // Kayıt formu gönderimi. Politika YALNIZ POST'u sınırlar: öznitelik
            // Razor Pages'te sayfa TİPİNE konmak zorunda (handler metoduna konan
            // öznitelik uç nokta üstverisine hiç girmiyor, sessizce etkisiz kalıyor),
            // o yüzden sayfayı açan GET'ler de bu politikadan geçiyor. Formu birkaç
            // kez yenileyen gerçek müşteri 429 yememeli; sınır gönderime ait.
            opt.AddPolicy("intake-form-submit", ctx =>
                HttpMethods.IsPost(ctx.Request.Method)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = int.TryParse(
                                Environment.GetEnvironmentVariable("ORDERDECK_INTAKE_RATELIMIT_PER_HOUR")
                                ?? Environment.GetEnvironmentVariable("LIVEDECK_INTAKE_RATELIMIT_PER_HOUR"),
                                out var n) ? n : 5,
                            Window = TimeSpan.FromHours(1)
                        })
                    : RateLimitPartition.GetNoLimiter<string>("intake-form-get"));
            // Public YouTube handle doğrulama (intake formu) — IP başına dakikada 30.
            opt.AddPolicy("youtube-verify", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromMinutes(1)
                    }));
            // SMS ret bağlantısının sayfası (/ret/{kod}) — anonim. Sınır kod
            // tahminini yavaşlatır; bağlantıya dokunan gerçek kişi sayfayı bir
            // iki kez açıp bir kez basar. GET ve POST birlikte sayılır.
            opt.AddPolicy("sms-ret", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromMinutes(1)
                    }));
            // Kayıt formu OAuth bağlama uçları (başlat + dönüş) — anonim ve state
            // üretiyorlar; sınırsız bırakmak cache'i state ile doldurtur. Gerçek müşteri
            // bir kayıtta 1-2 kez bağlanır; 10/10dk bol bol yeter.
            opt.AddPolicy("intake-link", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(10)
                    }));
            opt.AddPolicy("backup-upload", httpContext =>
                System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier)
                                 ?? httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon",
                    factory: _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 6,
                        Window = TimeSpan.FromHours(1),
                        QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    }));
            opt.AddPolicy("backup-delete", httpContext =>
                System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier) ?? "anon",
                    factory: _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromHours(1),
                        QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    }));
            // WhatsApp gönderimi — her istek Meta'da faturalanabilir bir mesaj
            // demek, yani buradaki kaçak doğrudan para kaybı. Bölüm anahtarı IP
            // DEĞİL çağıran müşteri: yayıncılar NAT arkasından aynı IP'yi
            // paylaşabilir ve birinin döngüsü diğerini kilitlememeli.
            // Limit bilerek cömert — operatör yayın sonrası onlarca müşteriye
            // elle hatırlatma gönderiyor; amaç normal kullanımı kesmek değil,
            // kontrolden çıkmış bir döngüyü sınırlamak.
            opt.AddPolicy("whatsapp-send", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)
                                  ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 300,
                        Window = TimeSpan.FromHours(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    }));
            // Facebook code takası — bu uç bizim App Secret'ımızı kullanıyor,
            // yani kötüye kullanımı doğrudan Meta app'imizin itibarına yazılır.
            // Bölüm anahtarı çağıran müşteri (NAT arkasındaki yayıncılar aynı
            // IP'yi paylaşabilir). Normal kullanım günde bir-iki bağlanma;
            // limit elle deneme-yanılmaya yer bırakacak kadar geniş.
            opt.AddPolicy("facebook-oauth", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)
                                  ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 20,
                        Window = TimeSpan.FromHours(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    }));
            // Panel CSP ihlal bildirimi — anonim telemetri. Asıl sınırlama
            // İSTEMCİDE: panel sayfa yüklemesi başına en çok birkaç benzersiz
            // ihlal yolluyor. Buradaki limit ona güvenmemek için, çünkü uç
            // anonim. Bilerek düşük tutuldu: aynı ihlali yüz kez görmek sıfır
            // ek bilgi veriyor, ilk birkaçı zaten her şeyi söylüyor.
            //
            // Not: adlandırılmış politika global limiter'ın YERİNE geçmiyor,
            // ona EK olarak işliyor — yani bir ihlal fırtınası kullanıcının
            // kendi 100/dk bütçesini de yerdi. İstemci tarafındaki tavan bu
            // yüzden isteğe bağlı bir iyileştirme değil, gereklilik.
            opt.AddPolicy("csp-report", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 60,
                        Window = TimeSpan.FromHours(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    }));
            opt.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 100,
                        Window = TimeSpan.FromMinutes(1)
                    }));
        });

        // CORS — closed by default. Desktop app + Razor admin + public intake form are
        // all same-origin / server-to-server, so no browser cross-origin client exists today.
        // To allow a partner domain later, set Cors:AllowedOrigins (comma-separated) in env.
        var corsOrigins = (builder.Configuration["Cors:AllowedOrigins"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        builder.Services.AddCors(opt =>
            opt.AddDefaultPolicy(p =>
            {
                if (corsOrigins.Length == 0)
                {
                    // No origins configured → deny all cross-origin (don't call WithOrigins("")).
                    p.SetIsOriginAllowed(_ => false).DisallowCredentials();
                }
                else
                {
                    p.WithOrigins(corsOrigins).AllowAnyMethod().AllowAnyHeader().AllowCredentials();
                }
            }));

        builder.Services.AddHangfire(cfg => cfg
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UseSqlServerStorage(builder.Configuration.GetConnectionString("LicenseDb"),
                new SqlServerStorageOptions
                {
                    CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
                    SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5),
                    QueuePollInterval = TimeSpan.Zero,
                    UseRecommendedIsolationLevel = true,
                    DisableGlobalLocks = true
                }));
        // Background server üretimde job'ları işler. Testte (ApiFactory MemoryStorage)
        // server'ı kaldırıyoruz ki enqueue edilen job'lar otomatik koşmasın —
        // testler job'ı doğrudan RunAsync ile deterministik çalıştırır.
        if (!builder.Environment.IsEnvironment("Testing"))
            builder.Services.AddHangfireServer();

        // Saha dışı yedek replikasyonu artık uygulamada DEĞİL: VPS'te gecelik
        // cron (`deploy/scripts/backup-blobs-to-r2.sh`) yapıyor. Buradaki
        // `Backup:S3` yolu silindi — açılabilir görünüyordu ama R2'de
        // çalışmazdı (AuthenticationRegion + DisablePayloadSigning eksikti) ve
        // `Task.Run` ile ateşle-unut olduğu için hangi blob'un kopyalandığı
        // hiç kayda geçmiyordu; her deploy'un yeniden başlattığı süreçte
        // uçuştaki kopyalama sessizce kayboluyordu. Ayrıntı: HA-PLAYBOOK G6.

        // OpenTelemetry: tracing + metrics. Custom OrderDeckMetrics meter is
        // registered as a singleton so domain code can inject it. AspNetCore +
        // Http + Runtime instrumentations cover request latency, GC, threadpool,
        // outbound HTTP for free. Prometheus exporter exposes /metrics; OTLP
        // exporter pushes to whatever endpoint OTEL_EXPORTER_OTLP_ENDPOINT
        // points at (env var; absent → no push, /metrics still works).
        builder.Services.AddSingleton<OrderDeck.LicenseServer.Services.Observability.OrderDeckMetrics>();
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(
                serviceName: "orderdeck-license-server",
                serviceVersion: typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.0"))
            .WithTracing(t => t
                .AddAspNetCoreInstrumentation(opt =>
                {
                    // Don't trace the noisy probes — they 200 in <1ms and would
                    // dominate the trace volume.
                    // /ret: SMS ret bağlantısının kodu yolda bir sır; iz
                    // aktarımı açılırsa iz deposuna gitmesin (url.path).
                    opt.Filter = ctx =>
                        !ctx.Request.Path.StartsWithSegments("/healthz") &&
                        !ctx.Request.Path.StartsWithSegments("/ready") &&
                        !ctx.Request.Path.StartsWithSegments("/metrics") &&
                        !ctx.Request.Path.StartsWithSegments("/ret");
                })
                .AddHttpClientInstrumentation()
                .AddOtlpExporterIfConfigured(builder.Configuration))
            .WithMetrics(m => m
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter(OrderDeck.LicenseServer.Services.Observability.OrderDeckMetrics.MeterName)
                .AddPrometheusExporter()
                .AddOtlpExporterIfConfigured(builder.Configuration));

        // Health checks: /healthz (liveness, no DB) and /ready (readiness with DB ping).
        // Caddy / monitoring polls /healthz every few seconds; deeper checks on /ready.
        builder.Services.AddHealthChecks()
            .AddDbContextCheck<LicenseDbContext>(
                name: "licensedb",
                tags: new[] { "ready", "db" });

        // Varsayılan-kapalı panel kapısı (Y08): operatör yalnız tek ve açık PanelAccess kuralı taşıyan eyleme girer.
        // Yetki filtresi olduğu için model bağlamadan ve kaynak filtrelerinden (banka lisans filtresi) önce çalışır.
        builder.Services.AddControllers(opt =>
            opt.Filters.Add<OrderDeck.LicenseServer.Services.Auth.PanelAccessFilter>());
        builder.Services.AddMemoryCache(); // YouTube handle doğrulama cache'i için
        builder.Services.AddHttpClient();  // YouTubeVerifyController için IHttpClientFactory

        // Türkçe karakterlerin (ç, ğ, ı, ö, ş, ü, İ…) HTML'de &#xNN; olarak
        // kaçırılmasını önle: sunucu kaynaklı metinler (banner, OAuth'tan gelen
        // görünen ad) testlerde ve tarayıcıda ham okunmalı.
        builder.Services.AddWebEncoders(o =>
            o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(
                System.Text.Unicode.UnicodeRanges.All));

        builder.Services.AddRazorPages(opt =>
        {
            opt.Conventions.AuthorizeFolder("/Admin", "AdminOnly");
            opt.Conventions.AllowAnonymousToPage("/Admin/Login");
            opt.Conventions.AllowAnonymousToPage("/Admin/Logout");
            opt.Conventions.AllowAnonymousToFolder("/Public");
            // Eski /r/{slug} linkleri çalışmaya devam etsin (yeni URL /musteri-kayit/{slug}).
            opt.Conventions.AddPageRoute("/Public/IntakeForm", "/r/{slug}");
        });
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen();

        var app = builder.Build();

        // Bootstrap: apply EF migrations on relational stores (prod SQL Server) or
        // EnsureCreated on in-memory test stores (UseInMemoryDatabase doesn't support
        // Migrate). Production must have __EFMigrationsHistory seeded — see
        // deploy/bootstrap-migration-history.sql for the one-time prod backfill.
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            if (db.Database.IsRelational())
                db.Database.Migrate();
            else
                db.Database.EnsureCreated();
            await SeedAdminAsync(db, app.Configuration);
            // Ortak bakiye (spec 2026-10-11 §7.2): alt sınır boş/bozukken havuz kipinde lisans varsa tek uyarı — o
            // lisanslarda preview ve yeni yazım 409 client-update-required döner (kapalı-hata). Göçten SONRA: sayım
            // bayrak sütununu okur. .Value doğrulamayı ValidateOnStart'tan önce tetikler; bozuk pencere burada atar.
            await OrderDeck.LicenseServer.Services.CustomerSync.PersonBalanceStartup.WarnIfPoolWithoutMinimumAsync(
                db,
                scope.ServiceProvider
                    .GetRequiredService<IOptions<OrderDeck.LicenseServer.Services.CustomerSync.PersonBalanceOptions>>().Value,
                app.Logger,
                CancellationToken.None);
        }

        // Banka modülü anahtarsız KAPALI açılır: master merge = otomatik prod deploy, .env'de eksik bir
        // OrderDeck__Bank__HashKey lisans sunucusunu düşürmemeli. Karar tüm yapılandırma kaynakları yüklendikten sonra
        // (IOptions) verilir; uyarı açılışta tek sefer. Obifin çekimi, hesap yenileme, eşleştirme taraması ve besleme bekçisi
        // zamanlanmaz; saklama ve hizmet sonu işleri BankHasher istemez, zaten saklanmış satırlar için yine koşar (ScheduleBankJobs).
        var bankEnabled = OrderDeck.LicenseServer.Services.Bank.BankHasher.IsValidKey(
            app.Services.GetRequiredService<IOptions<OrderDeck.LicenseServer.Services.Bank.BankOptions>>().Value.HashKey);
        if (!bankEnabled)
            app.Logger.LogWarning(
                "{Reason} — obifin-poll, obifin-accounts, bank-match-sweep ve bank-feed-watchdog zamanlanmadı; saklama işleri (bank-data-retention, bank-service-end-purge) yine koşar",
                OrderDeck.LicenseServer.Services.Bank.BankHasher.DisabledMessage);

        // KVKK karar 8 (2026-10-23): silinen müşterinin sipariş metni boşaltması varsayılan açık. .env'de eski örnekten kalmış
        // `SalesSync__ScrubOrderTextOnPurge=false` satırı compose varsayılanını ezer: ayar görünmeden kapalı kalmasın, açılışta
        // tek uyarı. Kapatmak bilinçli sahip kararıysa uyarı beklenir.
        if (!app.Services.GetRequiredService<IOptions<OrderDeck.LicenseServer.Services.Sync.SalesSyncOptions>>().Value
                .ScrubOrderTextOnPurge)
            app.Logger.LogWarning(
                "SalesSync:ScrubOrderTextOnPurge kapalı — silinen müşterinin sipariş metni (takma ad, yorum) boşaltılmıyor, yalnız okurken maskeleniyor. Varsayılan açık (KVKK sahip kararı 8, 2026-10-23); kapatma bilinçli değilse .env'deki SalesSync__ScrubOrderTextOnPurge=false satırını silin ya da true yapın");

        // Şirket adına fatura anahtarı (spec 2026-12-23 §7) true/false dışı bir değerle yazıldıysa kapalı sayılır, form
        // bölümsüz açılır (F1 incelemesi). Ayar görünmeden kapalı kalmasın: açılışta tek uyarı, anahtarın adıyla.
        if (OrderDeck.LicenseServer.Services.IntakeForm.IntakeFormOptions.IsUnreadable(
                app.Configuration[OrderDeck.LicenseServer.Services.IntakeForm.IntakeFormOptions.CompanyInvoiceEnabledKey]))
            app.Logger.LogWarning(
                "{Key} okunamadı (yalnız true ya da false) — şirket adına fatura kapalı sayılıyor, kayıt formu Fatura türü bölümü olmadan açılır. .env'deki IntakeForm__CompanyInvoiceEnabled satırını true ya da false yapın",
                OrderDeck.LicenseServer.Services.IntakeForm.IntakeFormOptions.CompanyInvoiceEnabledKey);

        // Ürün barkodu bayrağı (ürün barkodu tasarımı §5.5) true/false dışı bir değerle yazıldıysa kapalı sayılır, üç tel
        // alanı gönderilmez. Ayar görünmeden kapalı kalmasın: açılışta tek uyarı, anahtarın adıyla.
        if (OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeOptions.IsUnreadable(
                app.Configuration[OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeOptions.EnabledKey]))
            app.Logger.LogWarning(
                "{Key} okunamadı (yalnız true ya da false) — ürün barkodu alanları kapalı sayılıyor. .env'deki ProductBarcodes__Enabled satırını true ya da false yapın",
                OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeOptions.EnabledKey);

        // Hangfire recurring jobs — production only (testte ApiFactory MemoryStorage kullanır, recurring tetiklenmesin)
        if (!app.Environment.IsEnvironment("Testing"))
        {
            using var scope = app.Services.CreateScope();
            var manager = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();
            var cron = builder.Configuration["EmailReminder:DailyJobCron"] ?? "0 9 * * *";
            manager.AddOrUpdate<ReminderJobs>("renewal-14d", j => j.SendRenewal14dAsync(CancellationToken.None), cron);
            manager.AddOrUpdate<ReminderJobs>("renewal-7d",  j => j.SendRenewal7dAsync(CancellationToken.None), cron);
            manager.AddOrUpdate<ReminderJobs>("renewal-3d",  j => j.SendRenewal3dAsync(CancellationToken.None), cron);
            manager.AddOrUpdate<ReminderJobs>("renewal-0d",  j => j.SendRenewal0dAsync(CancellationToken.None), cron);
            manager.AddOrUpdate<ReminderJobs>("expired-1d",  j => j.SendExpired1dAsync(CancellationToken.None), cron);

            // Audit log retention — prune rows older than the configured window
            // once a day. Cron different from email reminders to spread DB load.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Audit.AuditRetentionJobs>(
                OrderDeck.LicenseServer.Services.Audit.AuditRetentionJobs.JobId,
                j => j.PruneAsync(CancellationToken.None),
                "30 3 * * *");  // 03:30 UTC daily

            // Güvenlik kaydı anonimleştirme — 90 günden eski IP/User-Agent
            // alanlarını satırı silmeden boşaltır. Gizlilik politikasındaki
            // "Güvenlik kayıtları: 90 gün" taahhüdünü fiilen uygulayan iş bu.
            // audit-retention'dan SONRA çalışır: o zaten 24 aydan eski satırları
            // sildiği için burada işlenecek satır sayısı azalmış olur.
            // Silme talebinin telefonunu ve kapanmış banka veri talebinin kısaltılmış IBAN'ını da 30 günde boşaltır (KVKK D-5,
            // Ö-11); her boşaltma imha kaydı, başarılı koşu koşu kaydı bırakır (Ö-13).
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Audit.SecurityDataRetentionJob>(
                OrderDeck.LicenseServer.Services.Audit.SecurityDataRetentionJob.JobId,
                j => j.AnonymiseAsync(CancellationToken.None),
                "40 3 * * *");  // 03:40 UTC daily

            // İmha kayıtlarının veritabanı dışındaki kopyası (KVKK Ö-12/Ö-13): saatlik, :13. Yedekten geri yüklemeden sonra
            // silmeler bu e-postalardan yeniden uygulanır (deploy/README.md, Geri yükleme).
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Privacy.DataDestructionDigestJob>(
                OrderDeck.LicenseServer.Services.Privacy.DataDestructionDigestJob.JobId,
                j => j.RunAsync(CancellationToken.None),
                OrderDeck.LicenseServer.Services.Privacy.DataDestructionDigestJob.Cron);

            // Weekly backup-restore drill — proves an actual production blob
            // round-trips through decrypt + ZIP + SQLite integrity. Failures
            // email the Admin:AlertEmail address. See
            // OrderDeck.LicenseServer/Services/Backup/BackupRestoreDrillJob.cs
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Backup.BackupRestoreDrillJob>(
                "backup-restore-drill",
                j => j.RunAsync(CancellationToken.None),
                "30 4 * * MON");  // 04:30 UTC every Monday (~07:30 Türkiye)

            // Broadcast posts cleanup — soft-delete 30-day-expired non-pinned posts
            // and best-effort remove their R2 media. Pinned posts have ExpiresAt
            // sentinel of 9999-12-31 so they're filtered out by the job's query.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.BroadcastPosts.BroadcastPostCleanupJob>(
                "broadcast-posts-cleanup",
                j => j.RunAsync(CancellationToken.None),
                "0 3 * * *");  // 03:00 UTC daily (before audit-retention at 03:30)

            // Parola sıfırlama OTP satırları temizliği — kodlar 10dk'da expire
            // olur; eski satırlar tablo şişmesin diye günlük purge edilir.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Auth.PasswordResetCodeCleanupJob>(
                "otp-code-cleanup",
                j => j.PruneAsync(CancellationToken.None),
                "45 3 * * *");  // 03:45 UTC daily

            // KVKK silmesinde depodan silinemeyen dekontlar. Kuyruk satırı tek
            // başına yetmez: yalnız aynı müşteri için ELLE ikinci bir purge
            // tetiklenirse okunurdu. Kişisel veri silinene kadar denenmeli.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Shoppers.OrphanedMediaCleanupJob>(
                "orphaned-media-cleanup",
                j => j.RunAsync(CancellationToken.None),
                "50 3 * * *");  // 03:50 UTC daily

            // Yayıncı silmesinin lisans medyası görevleri (KVKK karar 5/6, 23.10.2026): silme
            // niyeti lisans satırlarıyla aynı kayıtta kalıcı; istekteki ilk turdan sonra geç
            // yazım penceresi (30 dk) doğrulaması ve yeniden denemeler burada. İstek ilk turu
            // koşamadıysa (iptal, deploy, DB hatası) bütün işi bu yapar. Açık görev yoksa tek sorgu.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Privacy.LicenseMediaPurgeJob>(
                OrderDeck.LicenseServer.Services.Privacy.LicenseMediaPurgeJob.JobId,
                j => j.RunAsync(CancellationToken.None),
                "25 * * * *");  // saatte bir, :25

            // WhatsApp gönderim rezervasyonları — idempotency penceresi dakikalarla
            // ölçülüyor, satırlar yalnız teşhis için saklanıyor. Süresi dolanlar
            // günlük temizlenmezse tablo sınırsız büyür.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.WhatsApp.WaSendAttemptCleanupJob>(
                "wa-send-attempt-cleanup",
                j => j.PruneAsync(CancellationToken.None),
                "0 4 * * *");  // 04:00 UTC daily

            // F08/F09: takılı SMS kampanyası kurtarma — "sending"de bayat
            // claim'le kalanları ve hiç enqueue edilememiş "pending"leri
            // yeniden kuyruğa alır. Sık koşar; çifte enqueue zararsız
            // (gönderim job'ı claim CAS'ı ile idempotent).
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Sms.SmsCampaignRecoveryJob>(
                "sms-campaign-recovery",
                j => j.RunAsync(CancellationToken.None),
                "*/5 * * * *");  // 5 dakikada bir

            // İYS onay push — bekleyen kayıtları süpürür. Onay yazan uçlar
            // ayrıca Enqueue ETMİYOR (spec adım 2'den bilinçli sapma, Task 13):
            // kaçırılan Enqueue kaydı sessizce kaybeder, süpürme kaybetmez ve
            // 3 iş günlük pencerede 5 dakikalık gecikme ölçülemez.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Iys.IysConsentPushJob>(
                "iys-consent-push",
                j => j.RunAsync(CancellationToken.None),
                "*/5 * * * *");  // 5 dakikada bir

            // İYS doğrulama — randevusu gelen kayıtları /iys/search ile sorar.
            // Randevu takvimi kayıt bazında (15dk → 1sa → 6sa → 24sa); bu
            // periyot yalnız "randevusu geçmiş var mı" taraması.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Iys.IysConsentVerifyJob>(
                "iys-consent-verify",
                j => j.RunAsync(CancellationToken.None),
                "*/5 * * * *");  // 5 dakikada bir

            // İYS kurtarma — düşen kayıtları geri alır, son tarihi yaklaşanı
            // günlüğe yazar. Push'tan seyrek koşar: işi bekleme süresi dolmuş
            // kayıtları toplamak, aceleye gerek yok.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Iys.IysConsentRecoveryJob>(
                "iys-consent-recovery",
                j => j.RunAsync(CancellationToken.None),
                "*/15 * * * *");  // 15 dakikada bir

            // Netgsm kurulum yeniden doğrulama — günde bir. Kimlik bilgileri
            // ya da marka kaydı yayıncı tarafında iptal edilirse gönderim
            // kapısı FAIL-CLOSED hâle gelsin. Günlük yeterli: İYS marka
            // kaydının bir gün içinde iptal olup aynı gün SMS gönderilmesi
            // senaryosunda bile kapı /iys/search sonucuna bakmaya devam eder.
            // Saat 04:35 UTC — yayın penceresinin (TR 20:00-01:00) dışında.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Sms.NetgsmAccountVerifyJob>(
                "netgsm-account-verify",
                j => j.RunAsync(CancellationToken.None),
                "35 4 * * *");  // günde bir, 04:35 UTC

            // TCKN şifreleme geçişi + bekçi — günde bir, 04:40 UTC (yayın
            // penceresinin dışında). Ayrıca açılışta bir kez kuyruğa alınır:
            // deploy sonrası eski düz metin satırlar bir gün beklemesin.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Privacy.TcknBackfillJob>(
                "tckn-backfill",
                j => j.RunAsync(CancellationToken.None),
                "40 4 * * *");
            scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>()
                .Enqueue<OrderDeck.LicenseServer.Services.Privacy.TcknBackfillJob>(j => j.RunAsync(CancellationToken.None));

            // IdentityKey onarımı + bekçi — günde bir, 04:45 UTC (yayın
            // penceresinin dışında). Ayrıca açılışta bir kez kuyruğa alınır:
            // deploy sonrası (ör. CustomerProjectionFullSync göçünün SQL
            // backfill'inin .NET'le ayrıştığı satırlar, ya da bir geri alma
            // penceresinde NEWID ile açılmış satırlar) bir gün beklemesin —
            // PR-1'in birleştirme işi IdentityKey'e göre gruplayacağı için
            // yanlış-anahtarlı satırlar o işten ÖNCE düzelmeli. B1'in göçü NEWID
            // anahtarı için kapı koymaz; o satırları (tekil indeksle çakışırsa
            // lisansı birleştirerek) bu açılış koşusu düzeltir.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.CustomerSync.IdentityKeyRepairJob>(
                "identity-key-repair",
                j => j.RunAsync(CancellationToken.None),
                "45 4 * * *");
            scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>()
                .Enqueue<OrderDeck.LicenseServer.Services.CustomerSync.IdentityKeyRepairJob>(
                    j => j.RunAsync(CancellationToken.None));

            // Yayın ve etiket senkronu onarımı (04:50 UTC + açılışta bir kez): takvim ve gerekçe
            // ScheduleSalesSyncJobs'ta.
            ScheduleSalesSyncJobs(manager, scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>());

            // Kargo adımının 5 dakikalık işi (1-59/5) ve günlük uyarısı (05:23 UTC): banka anahtarından ve soru bayrağından bağımsız
            // kaydolur; takvim ve gerekçe ScheduleShippingStepJobs'ta.
            ScheduleShippingStepJobs(manager);

            // Ortak bakiye denetimi (04:58 UTC): takvim ve gerekçe SchedulePersonBalanceJobs'ta.
            SchedulePersonBalanceJobs(manager);

            // İade bildirimi (dakikada bir): takvim ve gerekçe ScheduleReturnJobs'ta.
            ScheduleReturnJobs(manager);

            // Ürün barkodu onarımı (05:28 UTC + açılışta bir kez): takvim ve gerekçe ScheduleProductBarcodeJobs'ta.
            ScheduleProductBarcodeJobs(manager, scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>());

            // Ürün fotoğrafı mutabakatı — R2'de kalmış yetim nesneleri süpürür.
            // Ürün silme ucundaki inline silme yetmiyor: Attach edilmeden yüklenen
            // dosyalar DB'ye hiç yazılmıyor, lisans cascade'i o uçtan geçmiyor.
            // Yetim ancak kova listelenerek bulunabilir. 24 saatlik ödemsiz süre
            // henüz iliştirilmemiş yüklemeleri koruyor.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Catalog.ProductPhotoOrphanCleanupJob>(
                "product-photo-orphan-cleanup",
                j => j.RunAsync(CancellationToken.None),
                "15 4 * * *");  // 04:15 UTC daily

            // Aylık masaüstü yedeği saklaması (karar 7: 12 ay) — yükleme sonrası tur
            // yalnız yükleyen müşteride koşar; yüklemeyi bırakan müşterinin süresi
            // dolan aylık yedeklerini bu iş siler (en yeni yedek kalır). Yetim
            // süpürmesinden (04:20) ÖNCE: dosyası silinemeyen yedek aynı gece toplanır.
            manager.AddOrUpdate<BackupMonthlyRetentionJob>(
                BackupMonthlyRetentionJob.JobId,
                j => j.RunAsync(CancellationToken.None),
                "17 4 * * *");  // 04:17 UTC daily

            // Yedek blob mutabakatı — depolama kökünde kalmış yetim dosyaları
            // süpürür. Silme yollarındaki sıra artık "önce satır, sonra dosya";
            // bedeli, satır gittikten sonra dosya silinemezse (ya da yükleme
            // ortasında süreç ölürse) geriye yetim dosya kalması. Onu ancak
            // diskle veritabanını karşılaştıran bu iş bulabilir. 24 saatlik
            // ödemsiz süre, sürmekte olan bir yüklemenin blob'unu silmesini
            // engelliyor. Geri yükleme provasından (04:30 MON) ÖNCE çalışır:
            // prova diskteki en yeni blob'u seçiyor, yetime takılmasın.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Backup.BackupOrphanCleanupJob>(
                "backup-orphan-cleanup",
                j => j.RunAsync(CancellationToken.None),
                "20 4 * * *");  // 04:20 UTC daily

            // §6 — ayrılış saklama takvimi: 30. günde onay satırları + hesap,
            // 3. yılda (m.13) dönem ispatı ve kampanya kayıtları. 04:47 UTC —
            // yayın penceresi (TR 20:00-01:00) dışında ve 5 dakikalık ızgaranın
            // DIŞINDA: push/verify/recovery işleri (*/5, */15) IysConsents'i
            // aynı saniyede süpürmesin (yetim marka silme ↔ süpürme yarışı).
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Iys.IysDepartureRetentionJob>(
                "iys-departure-retention",
                j => j.RunAsync(CancellationToken.None),
                "47 4 * * *");  // 04:47 UTC daily

            // Günlük İYS eşitlemesi: doğrulanmış her hesap için ayna işini kuyruğa
            // atar. Ayna yalnız ONAY satırı yazar; İYS satırı (yerel beyanı da)
            // olmayan numaralar her gece yeniden sorulur — maliyet artımlı DEĞİL.
            // 04:52 UTC: 5 dakikalık ızgara dışı, yeniden doğrulama (04:35) ve
            // saklama (04:47) işlerinden sonra, liste o gecenin son hâli.
            manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Iys.IysMirrorSyncJob>(
                "iys-mirror-sync",
                j => j.RunAsync(CancellationToken.None),
                "52 4 * * *");  // 04:52 UTC daily

            // Banka (Obifin): obifin-poll */5, obifin-accounts :02 saatlik, bank-match-sweep :07 saatlik, bank-feed-watchdog
            // :12 saatlik, bank-data-retention 04:57 UTC, bank-service-end-purge 05:17 UTC. Anahtar yoksa Obifin işleri, tarama ve
            // bekçi kayıtlanmaz, eskileri silinir; saklama ve hizmet sonu işleri yine kaydolur — takvim ve gerekçeler ScheduleBankJobs'ta.
            ScheduleBankJobs(manager, bankEnabled);
        }

        // Ters vekil farkındalığı — pipeline'ın EN BAŞI, çünkü aşağıdaki her
        // şey Request.Scheme ve RemoteIpAddress'i doğru kabul ediyor.
        // Gerekçe ve ayarların tek tek anlamı: CreateForwardedHeadersOptions.
        app.UseForwardedHeaders(CreateForwardedHeadersOptions());

        if (app.Environment.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }

        app.UseHttpsRedirection();
        app.UseStaticFiles();

        // Pin admin UI + API formatting to tr-TR. Razor pages render currency
        // via ToString("N2") which uses the ambient thread culture; on Linux
        // containers and en-US CI runners that produces "150.00" instead of
        // the expected Turkish "150,00". Forcing the request culture here
        // makes admin output deterministic across hosts.
        var trTr = new CultureInfo("tr-TR");
        app.UseRequestLocalization(new RequestLocalizationOptions
        {
            DefaultRequestCulture = new RequestCulture(trTr),
            SupportedCultures = new[] { trTr },
            SupportedUICultures = new[] { trTr },
        });

        app.UseCors();
        app.UseAuthentication();
        app.UseAuthorization();
        // Rate limiter kimlik doğrulamadan SONRA. Politikaların üçü
        // (backup-upload, backup-delete, whatsapp-send) bölüm anahtarı olarak
        // ctx.User'daki müşteri kimliğini kullanıyor; daha önce burası
        // UseAuthentication'dan önce geldiği için o kimlik her zaman boştu ve
        // anahtar sessizce yedeğe düşüyordu. backup-delete'in yedeği yok
        // ("anon" sabiti), yani limit müşteri başına 30/saat değil TÜM
        // platformda 30/saat olarak işliyordu — bir müşterinin temizliği
        // diğerlerini kilitliyordu. Hata mesajı üretmediği için de yıllarca
        // fark edilmeden durabilirdi; ApiFactory.OnRateLimitPartition kancası
        // ve RateLimiterIdentityTests bunu artık teste bağlıyor.
        //
        // UseAuthorization'dan da sonra olmasının nedeni AddAuthentication()'ın
        // varsayılan şemasının olmaması: UseAuthentication tek başına ctx.User'ı
        // doldurmuyor, doldurma işi politikadaki AddAuthenticationSchemes ile
        // yetkilendirme middleware'inde oluyor.
        //
        // Bedeli: yetkilendirmeden 401/403 ile dönen istekler artık limiter'a
        // hiç uğramıyor, yani geçersiz token'la yapılan seli global limit
        // saymıyor. Kabul edilebilir, çünkü asıl saldırı yüzeyi olan uçların
        // tamamı ([AllowAnonymous] giriş/kayıt/parola/kod-arama) yetkilendirmeden
        // zaten geçiyor ve hem global hem kendi limitine tabi kalıyor.
        app.UseRateLimiter();
        // Dashboard /admin/hangfire altında — Caddy zaten /admin/* proxy'liyor
        // (admin paneli orada) ve AdminCookie path=/ olduğu için burada da geçerli.
        app.UseHangfireDashboard("/admin/hangfire", new DashboardOptions
        {
            Authorization = new[] { new HangfireDashboardAuthFilter() }
        });
        // Gövdeden lisans anahtarı alan işlemler de masaüstü kapsamındadır.
        // Operatörü rolünden bağımsız olarak gövde okunmadan reddet.
        var desktopOwner = new AuthorizationPolicyBuilder("Bearer-Customer")
            .RequireAuthenticatedUser()
            .RequireAssertion(context => !context.User.IsOperator())
            .Build();
        app.MapControllers().Add(endpoint =>
        {
            if (endpoint is RouteEndpointBuilder route && route.RoutePattern.RawText is { } template
                && new PathString("/" + template.TrimStart('/')).StartsWithSegments("/api/v1/licenses"))
                endpoint.Metadata.Add(desktopOwner);
        });
        app.MapRazorPages();

        // Prometheus scrape endpoint at /metrics. Always-on signal regardless of
        // OTLP push state. Restrict via Caddy if exposing to public internet —
        // the exporter itself is unauthenticated by design.
        app.MapPrometheusScrapingEndpoint();

        // Liveness — process up + dispatcher responsive. No deps. Used by orchestrators.
        app.MapHealthChecks("/healthz", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
        {
            Predicate = _ => false  // run zero checks → instant 200 if process is alive
        });
        // Readiness — DB reachable. Caddy / load balancers can use this to gate traffic.
        app.MapHealthChecks("/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready")
        });

        app.Run();
    }

    /// <summary>
    /// Caddy'nin arkasında gerçek istemciyi görebilmek için gereken
    /// <see cref="ForwardedHeadersOptions"/>.
    ///
    /// <para>Üretimde Kestrel'e doğrudan kimse ulaşamıyor: compose'ta 8080
    /// <c>expose</c> ediliyor, <c>ports</c> ile yayınlanmıyor; tek giriş Caddy.
    /// Bu middleware olmadan <c>RemoteIpAddress</c> her istekte Caddy
    /// konteynerinin adresi (172.18.0.3) oluyordu ve bunun iki bedeli vardı:</para>
    /// <list type="number">
    /// <item>Rate limit politikalarının tamamı IP'ye göre bölünüyor (auth-login
    /// 5/dk, intake-form-submit 5/saat...). Tek IP = tek kova demek: limitler
    /// kullanıcı başına değil TÜM İNTERNET için geçerliydi. Bir bot herkesi
    /// kilitleyebilir, saldırgan 5 denemesini kendi kotasından değil ortak
    /// kotadan harcardı.</item>
    /// <item>Denetim kayıtlarındaki IP alanı sabit bir konteyner adresiydi,
    /// yani hiçbir şey söylemiyordu.</item>
    /// </list>
    ///
    /// <para><b>Sahtecilik neden mümkün değil:</b> <c>ForwardLimit</c>
    /// varsayılanı 1, yani <c>X-Forwarded-For</c>'un EN SAĞDAKİ girdisi okunur —
    /// o da Caddy'nin kendi eklediği gerçek istemci adresidir. İstemci başlığı
    /// kendi uydurursa Caddy onun SAĞINA ekler, uydurma değer soldaki
    /// girdilerde kalır ve hiç okunmaz. <c>KnownIPNetworks</c>'ün Docker köprü
    /// aralığına daraltılması da başlığın yalnız vekilden geldiğinde dikkate
    /// alınmasını garantiliyor: listedeki ağlardan gelmeyen bir istekte başlık
    /// tamamen yok sayılır.</para>
    ///
    /// <para><b>XForwardedProto neden dahil:</b> Caddy TLS'i sonlandırıp http
    /// olarak proxy'liyor, bu yüzden <c>Request.Scheme</c> "http" görünüyordu ve
    /// admin çerezindeki <see cref="CookieSecurePolicy.SameAsRequest"/> çerezi
    /// <c>Secure</c> bayrağı OLMADAN yazıyordu. <c>UseHttpsRedirection</c>
    /// burada döngü yaratmaz: yapılandırılmış bir HTTPS portu yok, üstelik
    /// scheme artık zaten https.</para>
    /// </summary>
    /// <summary>
    /// Üretimde <see cref="CookieSecurePolicy.Always"/>, başka her yerde
    /// <see cref="CookieSecurePolicy.SameAsRequest"/>.
    ///
    /// Koşul gevşeklik değil zorunluluk: yerel geliştirme ve test sunucusu düz
    /// HTTP konuşuyor. Always orada da geçerli olsaydı tarayıcı/TestServer
    /// çerezi hiç saklamaz, admin paneline giriş yapılamaz ve bunu bir hata
    /// mesajı değil yalnız sonu gelmeyen giriş yönlendirmesi olarak görürdük.
    /// Üretimde ise HTTPS dışında bir şey yok, dolayısıyla Always'in maliyeti
    /// sıfır.
    /// </summary>
    public static CookieSecurePolicy AdminCookieSecurePolicy(IHostEnvironment env) =>
        env.IsProduction() ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;

    public static ForwardedHeadersOptions CreateForwardedHeadersOptions()
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        };
        // Varsayılan liste yalnız loopback'i tanır; konteynerde vekil loopback'te
        // olmadığı için başlık sessizce yok sayılırdı. Listeyi sıfırlayıp
        // bilerek dolduruyoruz.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        // Docker'ın varsayılan köprü havuzu. Ağ yeniden yaratıldığında somut alt
        // ağ kayabildiği için (172.18 → 172.19...) tek adres değil havuzun
        // tamamı güveniliyor; oraya erişebilen zaten compose ağının içinde.
        options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("172.16.0.0"), 12));
        // Yerel geliştirme ve konteyner içi çağrılar.
        options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("127.0.0.0"), 8));
        options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.IPv6Loopback, 128));
        return options;
    }

    /// <summary>
    /// Yayın ve etiket senkronunun Hangfire takvimi (spec 2026-10-13 §4.9; saatler UTC).
    /// <c>sales-release-repair</c> günde bir, 04:50'de: yayın penceresi (TR 20:00–01:00) dışında, 04:45 kimlik
    /// anahtarı onarımından sonra ve 5 dakikalık ızgaranın DIŞINDA (04:47 ve 04:52 İYS işleri, 04:57 banka saklama).
    /// Ayrıca açılışta bir kez kuyruğa alınır (<c>identity-key-repair</c> emsali): deploy'dan sonra S1 öncesinde
    /// bitmiş yayınlar ve geri alma penceresinin satırları bir gün beklemesin. Kuyruğa almak yalnız bir kayıttır;
    /// iş arka planda koşar, açılışı ve <c>/ready</c>'yi bekletmez.
    /// <c>sales-command-log-retention</c> günde bir, 04:54'te: yine ızgara dışında ve o dakikada başka iş yok (04:52
    /// İYS, 04:55 ızgara işleri). Açılışta kuyruğa alınmaz: 90 günlük sınır bir günlük gecikmeye duyarsız.
    /// </summary>
    public static void ScheduleSalesSyncJobs(IRecurringJobManager manager, IBackgroundJobClient jobs)
    {
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Sync.SalesReleaseRepairJob>(
            OrderDeck.LicenseServer.Services.Sync.SalesReleaseRepairJob.JobId,
            j => j.RunAsync(CancellationToken.None),
            OrderDeck.LicenseServer.Services.Sync.SalesReleaseRepairJob.Cron);
        jobs.Enqueue<OrderDeck.LicenseServer.Services.Sync.SalesReleaseRepairJob>(j => j.RunAsync(CancellationToken.None));
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Sync.SalesCommandLogRetentionJob>(
            OrderDeck.LicenseServer.Services.Sync.SalesCommandLogRetentionJob.JobId,
            j => j.RunAsync(CancellationToken.None),
            OrderDeck.LicenseServer.Services.Sync.SalesCommandLogRetentionJob.Cron);
    }

    /// <summary>
    /// Kargo adımının Hangfire takvimi (banka havalesi spec'i 2026-10-10 §4.6.1-3/4/5, §14 "Gözlem", §2.7; S3d planı Görev 7, 9,
    /// Karar 19, 25, 26; saatler UTC).
    /// <para><c>shipping-steps</c> 5 dakikada bir, dakika 1, 6, 11, … 56'da (<c>1-59/5</c>): 5 dakikalık ızgaranın (obifin-poll,
    /// SMS ve İYS işleri) ve saatlik :02, :07, :13, :25 işlerinin dışında; günlük işlerin dakikalarına da (03:00–03:50, 04:xx, 05:17)
    /// denk gelmez. Commit sonrası tetiğin kaçırdığı, yayın devrini bekleyen (sıradaki deneme +4 dk: bir sonraki tıkta vadeli, S3d Karar
    /// 8), mod Off'ta bekleyen, deneme sınırı aşılmış ve geri alınan adımları, kapanmış dosyadaki karar sorusunu ve kalanı kapanan
    /// <c>Shortage</c> sorusunu (Karar 19; kalkıp <c>Waiting</c>'e dönen adım aynı tıkın vadeli taramasına girer) işler.</para>
    /// <para><c>shipping-steps-alert</c> günde bir, 05:23'te: yayın penceresi (TR 20:00–01:00) dışında, 05:17 hizmet sonu silmesinden
    /// sonra; 05:20/05:25 ızgarasına ve 05:21/05:26 kargo tıklarına denk gelmez. Bir günü geçen adımı yöneticiye yazar (Karar 25).</para>
    /// <para>Kayıt banka anahtarından ve soru bayrağından bağımsızdır (<see cref="ScheduleBankJobs"/>'ın anahtar dalının dışında; §2.7):
    /// koşucu onaylanmış ya da geri alınmış ödemenin adımını her durumda bitirir, süresi dolmuş lisansın adımı da işlenir. Açılışta
    /// kuyruğa alınmaz: vadesi gelen adımı ilk tık alır. Adım yokken iş boş tabloyu filtreli indeksle tarar, uyarı e-posta göndermez.</para>
    /// </summary>
    public static void ScheduleShippingStepJobs(IRecurringJobManager manager)
    {
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Bank.Shipping.PaymentShipmentStepJob>(
            OrderDeck.LicenseServer.Services.Bank.Shipping.PaymentShipmentStepJob.JobId,
            j => j.RunAsync(CancellationToken.None),
            OrderDeck.LicenseServer.Services.Bank.Shipping.PaymentShipmentStepJob.Cron);
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Bank.Shipping.PaymentShipmentStepJob>(
            OrderDeck.LicenseServer.Services.Bank.Shipping.PaymentShipmentStepJob.AlertJobId,
            j => j.AlertAsync(CancellationToken.None),
            OrderDeck.LicenseServer.Services.Bank.Shipping.PaymentShipmentStepJob.AlertCron);
    }

    /// <summary>
    /// Ortak bakiye denetiminin Hangfire takvimi (spec 2026-10-11 §8.1; saatler UTC). <c>person-balance-verify</c>
    /// günde bir, 04:58'de: yayın penceresi (TR 20:00–01:00) dışında, 04:57 banka saklamasından sonra; 5 dakikalık
    /// ızgaranın (04:55, 05:00) ve saatlik :02/:07 işlerinin dışında, o dakikada başka iş yok. Açılışta kuyruğa
    /// alınmaz: S1 deploy'u ile taban yakalama arasındaki günlerde zaten yalnız sayı basar.
    /// </summary>
    public static void SchedulePersonBalanceJobs(IRecurringJobManager manager) =>
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.CustomerSync.PersonBalanceVerifyJob>(
            OrderDeck.LicenseServer.Services.CustomerSync.PersonBalanceVerifyJob.JobId,
            j => j.RunAsync(CancellationToken.None),
            OrderDeck.LicenseServer.Services.CustomerSync.PersonBalanceVerifyJob.Cron);

    /// <summary>
    /// İade bildiriminin Hangfire takvimi (iade planı 2026-12-16 G30; UTC). <c>return-notifications</c> dakikada bir:
    /// paket kaydı (G28) dış çağrı yapmaz, kesinleşmiş <c>Pending</c> mesajı yalnız bu süpürme gönderir, gecikme en çok
    /// bir dakikadır. Boşta iki koşullu sorgu çalışır (bekleyen ya da süresi dolmuş sahiplenme, süresi aşılmış gönderim);
    /// <c>MessageStatus</c> üzerinde indeks yok, ikisi de paket tablosunu tarar. Tablo büyürse süzgeçli indeks ayrı bir
    /// eklemeli göçle eklenir. Sahiplenme ve süre aşımı işin içinde, üst üste binen iki koşu aynı mesajı iki kez
    /// göndermez. Açılışta kuyruğa alınmaz: ilk tık bir dakika içinde gelir.
    /// </summary>
    public static void ScheduleReturnJobs(IRecurringJobManager manager) =>
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Returns.ReturnNotificationJob>(
            OrderDeck.LicenseServer.Services.Returns.ReturnNotificationJob.JobId,
            j => j.RunAsync(CancellationToken.None),
            OrderDeck.LicenseServer.Services.Returns.ReturnNotificationJob.Cron);

    /// <summary>
    /// Ürün barkodu onarımının Hangfire takvimi (ürün barkodu tasarımı §5.7; UTC). <c>product-barcode-repair</c> günde bir,
    /// 05:28'de: yayın penceresi (TR 20:00–01:00) dışında; mevcut günlük işlerin, 5 dakikalık ızgaranın, kargo tıklarının
    /// (<c>1-59/5</c>) ve saatlik :02/:07/:12/:13/:25 işlerinin dakikalarına denk gelmez. Eksik hedef yalnız geri alma
    /// penceresinde ya da özellikten önce doğar; günlük sıklık yeter. Ayrıca açılışta bir kez kuyruğa alınır
    /// (<see cref="ScheduleSalesSyncJobs"/> emsali): deploy'dan önce açılmış kartlar bir gün beklemesin. Kuyruğa almak
    /// yalnız bir kayıttır; iş arka planda koşar, açılışı bekletmez.
    /// </summary>
    public static void ScheduleProductBarcodeJobs(IRecurringJobManager manager, IBackgroundJobClient jobs)
    {
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeRepairJob>(
            OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeRepairJob.JobId,
            j => j.RunAsync(CancellationToken.None),
            OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeRepairJob.Cron);
        jobs.Enqueue<OrderDeck.LicenseServer.Services.Catalog.ProductBarcodeRepairJob>(j => j.RunAsync(CancellationToken.None));
    }

    /// <summary>
    /// Banka işlerinin Hangfire takvimi (saatler UTC — Hangfire varsayılanı, bu repo saat dilimi vermiyor).
    ///
    /// <para><paramref name="enabled"/> = <see cref="OrderDeck.LicenseServer.Services.Bank.BankHasher.IsValidKey"/>
    /// (<c>OrderDeck:Bank:HashKey</c>). Anahtar yoksa <c>obifin-poll</c>, <c>obifin-accounts</c>, <c>bank-match-sweep</c> ve
    /// <c>bank-feed-watchdog</c> KAYDOLMAZ, önceki bir açılıştan kalan kayıtları silinir: Hangfire kaydı depoda kalıcıdır, anahtar
    /// kalkınca bile Obifin işleri her 5 dakikada bir BankHasher hatasıyla düşerlerdi; çekim yokken taranacak yeni hareket de
    /// gelmez, anahtarsız hiçbir lisansta sorular açık olmadığı için bekçinin bakacağı lisans da yoktur.
    /// <c>bank-data-retention</c> ve <c>bank-service-end-purge</c> ise anahtardan bağımsız HEP kaydolur: BankHasher istemezler ve
    /// saklama tablosundaki ve hizmet sonundaki silme KVKK yükümlülüğüdür — anahtar kalksa da zaten saklanmış satırlar için
    /// koşmalı.</para>
    ///
    /// <para><c>obifin-accounts</c> dakika 2'de: çekimle ORTAK kilit tutar
    /// (<see cref="OrderDeck.LicenseServer.Services.Bank.ObifinPollJob.LockResource"/>); 5 dakikalık ızgarada olsaydı
    /// her seferinde çekimin bitmesini beklerdi.</para>
    ///
    /// <para><c>bank-match-sweep</c> dakika 7'de, saatlik: 5 dakikalık ızgara (çekim, SMS/İYS işleri) ve :02 dışında; günlük
    /// işlerin hiçbiri de :07'de koşmaz. Kendi kilidi var (<see cref="OrderDeck.LicenseServer.Services.Bank.BankMatchSweepJob.LockResource"/>);
    /// çekimle eşzamanlılığı eşleştiricinin tek öneri indeksi çözer.</para>
    ///
    /// <para><c>bank-feed-watchdog</c> dakika 12'de, saatlik (S3c planı Karar 7): :07 taramasından sonra, taramanın boşalttığı takılı
    /// hareketi uyarmasın; 5 dakikalık ızgara, :02-:05, :13 (imha özeti) ve S3d kargo tıklarının <c>1-59/5</c>'i dışında, hiçbir
    /// günlük iş de :12'de koşmaz. Kendi kilidi var
    /// (<see cref="OrderDeck.LicenseServer.Services.Bank.BankFeedWatchdogJob.LockResource"/>); yalnız sorular açık lisanslara bakar.</para>
    ///
    /// <para><c>bank-data-retention</c> 04:57'de: 04:52 İYS eşitlemesinden sonra ve yine ızgara DIŞINDA. 04:55'te
    /// obifin-poll aynı BankTransactions tablosuna yazar, sms-campaign-recovery / iys-consent-push / iys-consent-verify
    /// da koşar; */15 04:45 ve 05:00'te. 04:57'de başka hiçbir iş tetiklenmez.</para>
    ///
    /// <para><c>bank-service-end-purge</c> 05:17'de, anahtardan bağımsız: hizmet sonu + 30 gün silmesi KVKK yükümlülüğü (K-6),
    /// BankHasher istemez. Yalnız yerel siler; Obifin'e gitmez. Çekimle ortak kilit tutar; 05:15 ve 05:20 ızgarasının arasında,
    /// başka hiçbir günlük iş 05:17'de koşmaz.</para>
    /// </summary>
    public static void ScheduleBankJobs(IRecurringJobManager manager, bool enabled)
    {
        // Saklama tablosu: BankDataRetentionJob özeti (KVKK karar 5). 04:57 UTC: 04:52 eşitlemeden sonra, ızgara dışı (bkz. özet).
        // Anahtarsız da kaydolur (bkz. özet): BankHasher istemez, KVKK silmesi durmamalı.
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Bank.BankDataRetentionJob>(
            OrderDeck.LicenseServer.Services.Bank.BankDataRetentionJob.JobId,
            j => j.RunAsync(CancellationToken.None),
            "57 4 * * *");
        // Hizmet sonu + 30 gün silme (KVKK K-6): BankHasher istemez, anahtarsız da kaydolur. 05:17 UTC, ızgara dışı.
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Bank.BankServiceEndPurgeJob>(
            OrderDeck.LicenseServer.Services.Bank.BankServiceEndPurgeJob.JobId,
            j => j.RunAsync(CancellationToken.None),
            OrderDeck.LicenseServer.Services.Bank.BankServiceEndPurgeJob.Cron);

        if (!enabled)
        {
            manager.RemoveIfExists("obifin-poll");
            manager.RemoveIfExists("obifin-accounts");
            manager.RemoveIfExists("bank-match-sweep");
            manager.RemoveIfExists(OrderDeck.LicenseServer.Services.Bank.BankFeedWatchdogJob.JobId);
            return;
        }

        // Obifin banka hareketi çekimi: 5 dakikada bir, bağlantı başına imleçli (spec §5).
        // Webhook yok; gecikme = 5 dk + Obifin'in bankadan çekme aralığı (hesap listesinde ölçülür).
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Bank.ObifinPollJob>(
            "obifin-poll",
            j => j.RunAsync(CancellationToken.None),
            "*/5 * * * *");
        // Hesap listesi (Durum/BildirimNotu/GuncellemeTarihi) saatte bir, :02 — ızgara dışı (bkz. özet).
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Bank.ObifinAccountRefreshJob>(
            "obifin-accounts",
            j => j.RunAsync(CancellationToken.None),
            "2 * * * *");
        // Sink'in kaçırdığı gelen hareketler (sink bir hareketi yalnız bir kez görür) ve IBAN hafızası değiştikten sonra hâlâ
        // eski hafızayla hesaplanmış kararsız satırlar (2. aşama): saatte bir, :07 (bkz. özet).
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Bank.BankMatchSweepJob>(
            "bank-match-sweep",
            j => j.RunAsync(CancellationToken.None),
            "7 * * * *");
        // Besleme bekçisi: saatte bir, :12 — taramadan sonra, ızgara dışı (bkz. özet).
        manager.AddOrUpdate<OrderDeck.LicenseServer.Services.Bank.BankFeedWatchdogJob>(
            OrderDeck.LicenseServer.Services.Bank.BankFeedWatchdogJob.JobId,
            j => j.RunAsync(CancellationToken.None),
            OrderDeck.LicenseServer.Services.Bank.BankFeedWatchdogJob.Cron);
    }

    /// <summary>
    /// Obifin tipli istemcisi (Testing dışı; Testing <see cref="OrderDeck.LicenseServer.Services.Bank.NullObifinClient"/>).
    /// <list type="bullet">
    /// <item>Zaman aşımı <see cref="OrderDeck.LicenseServer.Services.Bank.ObifinOptions.TimeoutSeconds"/> (≤ 0 → 40 sn).</item>
    /// <item>Yönlendirme İZLENMEZ: kimlik (KullaniciAdi/Sifre/APIKey) özel başlıkta gider; .NET yönlendirmede yalnız
    /// Authorization'ı düşürür, bunları yönlendirme hedefine taşırdı. 3xx gövdesi JSON değildir → protokol hatası,
    /// bağlantının LastError'unda görünür.</item>
    /// <item>Aynı başlıklar HttpClient günlüğünde maskelenir.</item>
    /// <item>Çerez TUTULMAZ: birincil işleyici havuzlanır (~2 dk) ve onunla tek bir CookieContainer tüm kiracıların
    /// istemcilerince paylaşılırdı; Obifin bir oturum çerezi (ör. PHPSESSID) verirse A kiracısının oturumu aynı
    /// çekim turunda B kiracısının isteğine taşınırdı. Obifin her isteği başlıklarla doğrular, çereze ihtiyaç yok.</item>
    /// </list>
    /// </summary>
    public static IHttpClientBuilder AddObifinHttpClient(IServiceCollection services) => services
        .AddHttpClient<OrderDeck.LicenseServer.Services.Bank.IObifinClient,
            OrderDeck.LicenseServer.Services.Bank.ObifinClient>((sp, c) =>
        {
            var seconds = sp.GetRequiredService<IOptions<OrderDeck.LicenseServer.Services.Bank.ObifinOptions>>()
                .Value.TimeoutSeconds;
            c.Timeout = TimeSpan.FromSeconds(seconds <= 0 ? 40 : seconds);
        })
        // Havuzlanan işleyici = paylaşılan CookieContainer = kiracılar arası oturum sızıntısı → çerez kapalı.
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        .RedactLoggedHeaders(new[] { "KullaniciAdi", "Sifre", "APIKey" });

    /// <summary>
    /// Anahtar halkası dizininin gerçekten okunup yazılabildiğini AÇILIŞTA doğrular.
    ///
    /// <para><c>Directory.CreateDirectory</c> bunu kanıtlamaz: dizin zaten varsa
    /// hiçbir şey yapmaz. Konteyner uid 1654 olarak koştuğu için asıl arıza şudur —
    /// host'taki <c>/opt/orderdeck/keys</c> chown'lanmayı unutulursa içindeki
    /// <c>key-*.xml</c> dosyaları <c>0600 root</c> kalır. O zaman dizin listelenir,
    /// açılış sorunsuz görünür, ama ilk <c>Protect/Unprotect</c> çağrısında —
    /// yani ilk WhatsApp gönderiminde — patlar. Deploy çoktan bitmiş, smoke test
    /// yeşil yanmıştır.</para>
    ///
    /// <para>Burada patlamak bunu <b>deploy zamanı</b> arızasına çevirir: konteyner
    /// açılmaz, workflow geri alır. Yanlış alarm riski yok — bu iznler olmadan
    /// uygulama zaten işini yapamaz.</para>
    /// </summary>
    private static void EnsureKeyRingUsable(string keysPath)
    {
        var probe = Path.Combine(keysPath, $".write-probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);

            // Var olan anahtarlar da okunabilmeli; yazılabilir dizin + okunamayan
            // dosya tam olarak "chown unutuldu" senaryosu.
            foreach (var key in Directory.EnumerateFiles(keysPath, "key-*.xml"))
                File.OpenRead(key).Dispose();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException(
                $"DataProtection anahtar halkası '{keysPath}' kullanılamıyor: {ex.Message}. " +
                "Konteyner uid 1654 (app) olarak koşuyor — host'ta " +
                "`chown -R 1654:1654 /opt/orderdeck/keys` çalıştırılmalı " +
                "(bkz. deploy/README.md, denetim O-11).", ex);
        }
    }

    private static async Task ValidateOperatorAsync(TokenValidatedContext context)
    {
        var user = context.Principal!;
        var op = user.FindFirstValue(TenantClaims.OperatorId);
        var role = user.GetOperatorRole();
        var sub = user.FindFirstValue(TenantClaims.Sub) ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!user.IsOperator())
        {
            // Eksik veya tutarsız operatör kimliği sahip yoluna düşmesin.
            if (op is not null || role is not null)
            {
                context.Fail("invalid-operator");
                return;
            }
            // Sahip erişimi yalnız tutarlı müşteri jetonundan üretilir; eksik veriyle panel erişimi yazılmaz.
            if (user.FindFirstValue(TenantClaims.PrincipalType) == "customer"
                && Guid.TryParse(sub, out var owner)
                && Guid.TryParse(user.FindFirstValue(TenantClaims.TenantCustomerId), out var tenant)
                && owner == tenant)
                PanelAccess.Set(context.HttpContext,
                    new PanelAccess(true, owner, null, null, PanelSection.All, SectionsEnabled: false));
            return;
        }

        if (!Guid.TryParse(op, out var operatorId)
            || !Guid.TryParse(sub, out var subject) || subject != operatorId
            || !Guid.TryParse(user.FindFirstValue(TenantClaims.TenantCustomerId), out var customerId)
            || user.FindFirst(TenantClaims.ValidatedOperatorLicenseId) is not null)
        {
            context.Fail("invalid-operator");
            return;
        }

        var db = context.HttpContext.RequestServices.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var current = await db.OperatorUsers
            .Where(o => o.Id == operatorId && o.RevokedAt == null
                && o.License.CustomerId == customerId && o.License.RevokedAt == null
                && o.License.ExpiresAt > now)
            .Select(o => new { o.LicenseId, o.Role, o.SectionMask, o.License.OperatorSectionsEnabledAt })
            .SingleOrDefaultAsync(context.HttpContext.RequestAborted);

        // Rolsüz eski erişim yalnız hâlâ staff olan operatör için geçerli.
        if (current is null || !OperatorRoles.IsAssignable(current.Role)
            || current.Role != (role ?? OperatorRoles.Staff))
        {
            context.Fail("operator-token-revoked");
            return;
        }

        var identity = (ClaimsIdentity)user.Identity!;
        identity.AddClaim(new Claim(TenantClaims.ValidatedOperatorLicenseId, current.LicenseId.ToString()));
        // Bölümler ve sürüm şartı bu okumadan gelir, jetona yazılmaz. Sürüm kararı panel filtresinde (409) verilir:
        // burada reddetmek 401'e dönüşür ve panel oturumu düşürür.
        PanelAccess.Set(context.HttpContext, new PanelAccess(
            false, customerId, operatorId, current.LicenseId, PanelAccess.FromMask(current.SectionMask),
            current.OperatorSectionsEnabledAt != null));
    }

    private static async Task SeedAdminAsync(LicenseDbContext db, IConfiguration cfg)
    {
        var username = cfg["Admin:InitialUsername"];
        var hash = cfg["Admin:InitialPasswordHash"];
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(hash)) return;

        var existing = await db.AdminUsers.FirstOrDefaultAsync(a => a.Username == username);
        if (existing is not null) return;

        db.AdminUsers.Add(new Domain.AdminUser
        {
            Id = Guid.NewGuid(),
            Username = username,
            PasswordHash = hash,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }
}
